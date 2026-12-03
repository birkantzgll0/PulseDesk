using System.Net.Http.Headers;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Omnichannel.Application;
using Omnichannel.Domain;

namespace Omnichannel.Infrastructure;

[SupportedOSPlatform("windows")]
internal sealed class InstagramService(
    SettingsService settings, ChannelHttp http) : IChannelClient
{
    public ChannelType Channel => ChannelType.Instagram;

    public async Task<InboundBatch> ReceiveAsync(string? checkpoint, CancellationToken ct)
    {
        using var connection = await settings.OpenInstagramAsync(ChannelSecret.InstagramRelayToken, ct)
            .ConfigureAwait(false);
        var token = connection is null ? null : GetToken(connection.Token.Bytes.Span);
        if (token is null)
            return new InboundBatch(checkpoint, [], IsConfigured: false);

        var options = connection!.Settings;
        var cursorScope = RelayCursorScope(options);
        connection.Dispose();
        var cursor = checkpoint?.StartsWith(cursorScope, StringComparison.Ordinal) == true
            ? checkpoint[cursorScope.Length..] : null;
        var endpoint = new UriBuilder(options.RelayEndpoint)
        {
            Query = cursor is null ? string.Empty : $"cursor={Uri.EscapeDataString(cursor)}"
        }.Uri;
        return await http.ReceiveAsync(() => Request(HttpMethod.Get, endpoint, token),
            (_, json) => ReadBatch(json, cursor, options.ProfessionalAccountId, cursorScope, checkpoint), ct).ConfigureAwait(false);
    }

    public async Task<SendResult> SendAsync(DispatchMessage message, CancellationToken ct)
    {
        using var connection = await settings.OpenInstagramAsync(ChannelSecret.InstagramAccessToken, ct)
            .ConfigureAwait(false);
        var token = connection is null ? null : GetToken(connection.Token.Bytes.Span);
        if (token is null)
            return new SendResult(DeliveryOutcome.Deferred, RetryAfter: TimeSpan.FromSeconds(30));

        var options = connection!.Settings;
        connection.Dispose();
        var sendEndpoint = new Uri(
            $"https://graph.instagram.com/{options.GraphApiVersion}/{options.ProfessionalAccountId}/messages");
        using var body = new ChannelRequestBody(message.Content.Bytes.Length, writer =>
        {
            writer.WriteStartObject();
            writer.WriteStartObject("recipient");
            writer.WriteString("id", message.ExternalUserId);
            writer.WriteEndObject();
            writer.WriteStartObject("message");
            writer.WriteString("text", message.Content.Bytes.Span);
            writer.WriteEndObject();
            writer.WriteEndObject();
        });
        return await http.SendAsync(() =>
        {
            var request = Request(HttpMethod.Post, sendEndpoint, token);
            request.Content = body.CreateContent();
            return request;
        }, json => ChannelJson.RequiredString(json, "message_id"), message.Attempt, ct).ConfigureAwait(false);
    }

    private static string RelayCursorScope(InstagramSettings settings)
    {
        using var payload = SensitiveBuffer.TakeOwnership(
            Encoding.UTF8.GetBytes(settings.ProfessionalAccountId + "|" + settings.RelayEndpoint.AbsoluteUri));
        return "relay:" + Convert.ToHexString(SHA256.HashData(payload.Bytes.Span)) + ":";
    }

    private static string? GetToken(ReadOnlySpan<byte> bytes) =>
        IsValidToken(bytes) ? Encoding.ASCII.GetString(bytes) : null;

    internal static bool IsValidToken(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
            return false;
        foreach (var value in bytes)
        {
            if (value is < 33 or > 126)
                return false;
        }
        return true;
    }

    private static HttpRequestMessage Request(HttpMethod method, Uri endpoint, string token)
    {
        var request = new HttpRequestMessage(method, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    private static InboundBatch ReadBatch(JsonElement json, string? checkpoint, string accountId, string cursorScope,
        string? storedCheckpoint)
    {
        var messages = new List<InboundMessage>();
        try
        {
            var events = json.GetProperty("events");
            var returnedCursor = json.TryGetProperty("nextCursor", out var cursor) && cursor.ValueKind != JsonValueKind.Null
                ? cursor.GetString() : null;
            var next = string.IsNullOrEmpty(returnedCursor) ? checkpoint : returnedCursor;
            if (next?.Length > 2048 || (events.GetArrayLength() > 0 && (string.IsNullOrEmpty(next) || next == checkpoint)))
                throw new JsonException("The relay did not provide an advancing cursor.");

            foreach (var envelope in events.EnumerateArray())
            {
                if (ChannelJson.RequiredString(envelope, "object") != "instagram")
                    continue;

                foreach (var entry in envelope.GetProperty("entry").EnumerateArray())
                {
                    if (ChannelJson.RequiredString(entry, "id") != accountId
                        || !entry.TryGetProperty("messaging", out var entries))
                        continue;

                    foreach (var item in entries.EnumerateArray())
                    {
                        if (item.TryGetProperty("message", out var message)
                            && (!message.TryGetProperty("is_deleted", out var deleted) || deleted.ValueKind != JsonValueKind.True))
                        {
                            var parsed = ReadMessage(item, message, accountId);
                            if (parsed is not null)
                                messages.Add(parsed);
                        }
                    }
                }
            }
            return new InboundBatch(next is null ? storedCheckpoint : cursorScope + next, messages);
        }
        catch
        {
            foreach (var message in messages)
                message.Dispose();
            throw;
        }
    }

    private static InboundMessage? ReadMessage(JsonElement item, JsonElement message, string accountId)
    {
        var sender = item.GetProperty("sender");
        var recipient = item.GetProperty("recipient");
        var senderId = ChannelJson.RequiredString(sender, "id");
        var recipientId = ChannelJson.RequiredString(recipient, "id");
        var outgoing = senderId == accountId;
        var isEcho = message.TryGetProperty("is_echo", out var echo) && echo.ValueKind == JsonValueKind.True;
        if (outgoing == (recipientId == accountId) || isEcho && !outgoing)
            return null;
        var remote = outgoing ? recipient : sender;
        var remoteId = outgoing ? recipientId : senderId;
        var messageId = ChannelJson.RequiredString(message, "mid");
        var timestamp = DateTimeOffset.FromUnixTimeMilliseconds(item.GetProperty("timestamp").GetInt64());
        var type = ReadType(message);
        var username = ChannelJson.Text(remote, "username");
        try
        {
            return new InboundMessage(remoteId, username, senderId, messageId, ChannelJson.Text(message, "text"),
                type, timestamp, outgoing);
        }
        catch
        {
            username.Dispose();
            throw;
        }
    }

    private static ChannelMessageType ReadType(JsonElement message)
    {
        if (!message.TryGetProperty("attachments", out var attachments) || attachments.GetArrayLength() == 0)
            return message.TryGetProperty("text", out _) ? ChannelMessageType.Text : ChannelMessageType.Other;

        return ChannelJson.RequiredString(attachments[0], "type") switch
        {
            "image" => ChannelMessageType.Photo,
            "video" => ChannelMessageType.Video,
            "audio" => ChannelMessageType.Audio,
            "file" => ChannelMessageType.Document,
            _ => ChannelMessageType.Other
        };
    }
}
