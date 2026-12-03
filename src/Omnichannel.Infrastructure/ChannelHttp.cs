using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Omnichannel.Application;
using Omnichannel.Domain;

namespace Omnichannel.Infrastructure;

internal sealed class ChannelHttp : IDisposable
{
    private const int MaxResponseBytes = 2 * 1024 * 1024;
    private readonly HttpClient _client;

    public ChannelHttp() : this(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        UseCookies = false,
        ActivityHeadersPropagator = null,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    })
    {
    }

    internal ChannelHttp(HttpMessageHandler handler) =>
        _client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };

    public async Task<T> ReceiveAsync<T>(Func<HttpRequestMessage> request,
        Func<HttpStatusCode, JsonElement, T> read, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await ExchangeAsync(request, (status, json, retryAfter) =>
                {
                    if ((int)status is < 200 or >= 300)
                        throw new ReceiveRejectedException(status, RetryDelay(json, retryAfter, 15));
                    return read(status, json);
                }, ct).ConfigureAwait(false);
            }
            catch (ReceiveRejectedException ex) when (ex.Status == HttpStatusCode.TooManyRequests)
            {
                throw new ChannelUnavailableException(ex.RetryAfter);
            }
            catch (ReceiveRejectedException ex) when (!IsTransient(ex.Status))
            {
                throw new ChannelUnavailableException();
            }
            catch (Exception ex) when (IsTransportError(ex, ct) || ex is ReceiveRejectedException)
            {
                if (attempt >= 3)
                    throw new ChannelUnavailableException();

                await Task.Delay(TimeSpan.FromSeconds(attempt), ct).ConfigureAwait(false);
            }
        }
    }

    public async Task<SendResult> SendAsync(Func<HttpRequestMessage> request,
        Func<JsonElement, string> receipt, int attempt, CancellationToken ct)
    {
        try
        {
            return await ExchangeAsync(request, (status, json, retryAfter) =>
            {
                if (status == HttpStatusCode.TooManyRequests)
                {
                    if (attempt >= 5)
                        return new SendResult(DeliveryOutcome.Failed);

                    return new SendResult(DeliveryOutcome.Retry, RetryAfter: RetryDelay(json, retryAfter, 1 << attempt));
                }

                return (int)status is >= 200 and < 300
                    ? new SendResult(DeliveryOutcome.Sent, receipt(json))
                    : new SendResult(DeliveryOutcome.Failed);
            }, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (IsOfflineBeforeSend(ex))
        {
            return new SendResult(DeliveryOutcome.Deferred, RetryAfter: TimeSpan.FromSeconds(15));
        }
        catch (Exception ex) when (IsTransportError(ex, ct))
        {
            // No automatic replay when the remote service may already have accepted the message.
            return new SendResult(DeliveryOutcome.Failed);
        }
    }

    private async Task<T> ExchangeAsync<T>(Func<HttpRequestMessage> requestFactory,
        Func<HttpStatusCode, JsonElement, TimeSpan?, T> read, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(40));
        using var request = requestFactory();
        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
            .ConfigureAwait(false);
        var retryAfter = response.Headers.RetryAfter;
        var delay = retryAfter?.Delta ?? retryAfter?.Date - DateTimeOffset.UtcNow;

        if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.TooManyRequests)
            return read(response.StatusCode, default, delay);

        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        var responseBytes = ArrayPool<byte>.Shared.Rent(MaxResponseBytes + 1);
        try
        {
            var length = 0;
            while (length <= MaxResponseBytes)
            {
                var count = await stream.ReadAsync(responseBytes.AsMemory(length, MaxResponseBytes + 1 - length),
                    timeout.Token).ConfigureAwait(false);
                if (count == 0)
                {
                    if (length == 0 && response.StatusCode == HttpStatusCode.TooManyRequests)
                        return read(response.StatusCode, default, delay);

                    JsonDocument document;
                    try
                    {
                        document = JsonDocument.Parse(responseBytes.AsMemory(0, length));
                    }
                    catch (JsonException) when (response.StatusCode == HttpStatusCode.TooManyRequests)
                    {
                        return read(response.StatusCode, default, delay);
                    }

                    using (document)
                        return read(response.StatusCode, document.RootElement, delay);
                }

                length += count;
            }

            throw new JsonException("The channel response is too large.");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(responseBytes, clearArray: true);
        }
    }

    public static Uri RequireHttps(Uri endpoint, string name)
    {
        if (!endpoint.IsAbsoluteUri || endpoint.Scheme != Uri.UriSchemeHttps || endpoint.UserInfo.Length != 0
            || endpoint.Fragment.Length != 0 || endpoint.Query.Length != 0)
            throw new ArgumentException("A clean HTTPS endpoint is required.", name);
        return endpoint;
    }

    private static bool IsTransient(HttpStatusCode status) =>
        status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int)status >= 500;

    private static bool IsOfflineBeforeSend(HttpRequestException error) =>
        error.HttpRequestError == HttpRequestError.NameResolutionError
        || error.HttpRequestError == HttpRequestError.ConnectionError
        && error.InnerException is SocketException
        {
            SocketErrorCode: SocketError.NetworkDown or SocketError.NetworkUnreachable
                or SocketError.HostUnreachable or SocketError.ConnectionRefused
        };

    private static TimeSpan RetryDelay(JsonElement json, TimeSpan? header, int fallbackSeconds)
    {
        var seconds = json.ValueKind == JsonValueKind.Object
            && json.TryGetProperty("parameters", out var parameters) && parameters.ValueKind == JsonValueKind.Object
            && parameters.TryGetProperty("retry_after", out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt32(out var retrySeconds) ? retrySeconds : 0;
        var delay = Math.Max(seconds, header?.TotalSeconds ?? 0);
        return TimeSpan.FromSeconds(Math.Clamp(delay > 0 ? delay : fallbackSeconds, 1, TimeSpan.FromDays(1).TotalSeconds));
    }

    private static bool IsTransportError(Exception ex, CancellationToken ct) =>
        ex is HttpRequestException or IOException or JsonException or InvalidOperationException or FormatException
        or KeyNotFoundException or ArgumentOutOfRangeException
        || ex is OperationCanceledException && !ct.IsCancellationRequested;

    public void Dispose() => _client.Dispose();

    private sealed class ReceiveRejectedException(HttpStatusCode status, TimeSpan retryAfter) : Exception
    {
        public HttpStatusCode Status { get; } = status;
        public TimeSpan RetryAfter { get; } = retryAfter;
    }
}

internal static class ChannelJson
{
    private static readonly JsonSerializerOptions Options = new()
    {
        Converters = { new SensitiveTextConverter() }
    };

    public static SensitiveBuffer Text(JsonElement element, string key)
    {
        if (element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String)
            return value.Deserialize<SensitiveBuffer>(Options)!;

        return SensitiveBuffer.TakeOwnership([]);
    }

    public static string RequiredString(JsonElement element, string key)
    {
        var value = element.GetProperty(key).GetString();
        return !string.IsNullOrWhiteSpace(value) && value.Length <= 256
            ? value : throw new JsonException("A channel identifier is invalid.");
    }

    private sealed class SensitiveTextConverter : JsonConverter<SensitiveBuffer>
    {
        public override SensitiveBuffer Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            var buffer = new byte[reader.ValueSpan.Length];
            try
            {
                var written = reader.CopyString(buffer);
                if (written == buffer.Length)
                    return SensitiveBuffer.TakeOwnership(buffer);

                var value = SensitiveBuffer.CopyFrom(buffer.AsSpan(0, written));
                CryptographicOperations.ZeroMemory(buffer);
                return value;
            }
            catch
            {
                CryptographicOperations.ZeroMemory(buffer);
                throw;
            }
        }

        public override void Write(Utf8JsonWriter writer, SensitiveBuffer value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.Bytes.Span);
    }
}

internal sealed class ChannelRequestBody : IDisposable
{
    private readonly ArrayBufferWriter<byte> _buffer;

    public ChannelRequestBody(int inputLength, Action<Utf8JsonWriter> write)
    {
        _buffer = new ArrayBufferWriter<byte>(inputLength * 6 + 512);
        try
        {
            using var writer = new Utf8JsonWriter(_buffer);
            write(writer);
        }
        catch
        {
            _buffer.Clear();
            throw;
        }
    }

    public HttpContent CreateContent()
    {
        var content = new ReadOnlyMemoryContent(_buffer.WrittenMemory);
        content.Headers.ContentType = new("application/json");
        return content;
    }

    public void Dispose() => _buffer.Clear();
}
