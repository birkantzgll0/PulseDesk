using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Omnichannel.Application;
using Omnichannel.Domain;

namespace Omnichannel.Infrastructure;

internal sealed class TelegramService(ISecurityVaultService vault, ChannelHttp http, TimeProvider time) : IChannelClient
{
    public ChannelType Channel => ChannelType.Telegram;

    public async Task<InboundBatch> ReceiveAsync(string? checkpoint, CancellationToken ct)
    {
        var token = await ReadTokenAsync(ct).ConfigureAwait(false);
        if (token is null)
            return new InboundBatch(checkpoint, [], IsConfigured: false);

        var now = time.GetUtcNow().ToUnixTimeSeconds();
        var botId = token[..token.IndexOf(':')];
        long? offset = null;
        if (checkpoint is not null)
        {
            var parts = checkpoint.Split(':');
            if (parts.Length == 3 && parts[0] == botId
                && long.TryParse(parts[1], out var next) && long.TryParse(parts[2], out var observed)
                && now - observed < TimeSpan.FromDays(6).TotalSeconds)
                offset = next;
        }

        return await http.ReceiveAsync(() => new HttpRequestMessage(HttpMethod.Post, Endpoint(token, "getUpdates"))
        {
            Content = JsonContent.Create(new TelegramGetUpdatesDto(offset))
        }, (_, json) => ReadUpdates(json, checkpoint, botId, now), ct).ConfigureAwait(false);
    }

    public async Task<SendResult> SendAsync(DispatchMessage message, CancellationToken ct)
    {
        var token = await ReadTokenAsync(ct).ConfigureAwait(false);
        if (token is null)
            return new SendResult(DeliveryOutcome.Deferred, RetryAfter: TimeSpan.FromSeconds(30));
        if (!long.TryParse(message.ExternalUserId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var chatId))
            return new SendResult(DeliveryOutcome.Failed);

        var payload = new TelegramSendMessageDto(chatId, message.Content.Bytes);
        using var body = new ChannelRequestBody(payload.Text.Length, payload.Write);
        return await http.SendAsync(() => new HttpRequestMessage(HttpMethod.Post, Endpoint(token, "sendMessage"))
        {
            Content = body.CreateContent()
        }, json => TelegramMessageReceiptDto.Read(TelegramResult(json)).MessageId.ToString(CultureInfo.InvariantCulture),
            message.Attempt, ct).ConfigureAwait(false);
    }

    private async Task<string?> ReadTokenAsync(CancellationToken ct)
    {
        using var token = await vault.ReadAsync(ChannelSecret.TelegramBotToken, ct).ConfigureAwait(false);
        if (token is null || !IsValidToken(token.Bytes.Span))
            return null;
        return Encoding.ASCII.GetString(token.Bytes.Span);
    }

    internal static bool IsValidToken(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is < 3 or > 256)
            return false;

        var separator = bytes.IndexOf((byte)':');
        if (separator <= 0 || separator == bytes.Length - 1)
            return false;

        foreach (var value in bytes[..separator])
        {
            if (value is < (byte)'0' or > (byte)'9')
                return false;
        }

        foreach (var value in bytes[(separator + 1)..])
        {
            if (value is not (>= (byte)'A' and <= (byte)'Z' or >= (byte)'a' and <= (byte)'z'
                or >= (byte)'0' and <= (byte)'9' or (byte)'_' or (byte)'-'))
                return false;
        }
        return true;
    }

    private static Uri Endpoint(string token, string method) => new($"https://api.telegram.org/bot{token}/{method}");

    private static JsonElement TelegramResult(JsonElement json)
    {
        if (!json.GetProperty("ok").GetBoolean())
            throw new JsonException("Telegram rejected the request.");

        return json.GetProperty("result");
    }

    private static InboundBatch ReadUpdates(JsonElement json, string? checkpoint, string botId, long now)
    {
        var messages = new List<InboundMessage>();
        long? highest = null;
        try
        {
            foreach (var element in TelegramResult(json).EnumerateArray())
            {
                var update = TelegramUpdateDto.Read(element);
                highest = highest.HasValue ? Math.Max(highest.Value, update.UpdateId) : update.UpdateId;
                if (update.Message is { } message)
                    messages.Add(ReadMessage(message));
            }

            var next = highest.HasValue
                ? FormattableString.Invariant($"{botId}:{highest.Value + 1}:{now}")
                : checkpoint;
            return new InboundBatch(next, messages);
        }
        catch
        {
            foreach (var message in messages)
                message.Dispose();
            throw;
        }
    }

    private static InboundMessage ReadMessage(JsonElement message)
    {
        var chat = message.GetProperty("chat");
        var chatId = chat.GetProperty("id").GetInt64().ToString(CultureInfo.InvariantCulture);
        var senderId = message.TryGetProperty("from", out var sender)
            ? sender.GetProperty("id").GetInt64().ToString(CultureInfo.InvariantCulture)
            : chatId;
        var messageId = message.GetProperty("message_id").GetInt64().ToString(CultureInfo.InvariantCulture);
        var timestamp = DateTimeOffset.FromUnixTimeSeconds(message.GetProperty("date").GetInt64());
        var type = message.TryGetProperty("text", out _) ? ChannelMessageType.Text
            : message.TryGetProperty("photo", out _) ? ChannelMessageType.Photo
            : message.TryGetProperty("video", out _) ? ChannelMessageType.Video
            : message.TryGetProperty("voice", out _) || message.TryGetProperty("audio", out _) ? ChannelMessageType.Audio
            : message.TryGetProperty("document", out _) ? ChannelMessageType.Document
            : ChannelMessageType.Other;

        var nameKey = chat.TryGetProperty("username", out _) ? "username"
            : chat.TryGetProperty("title", out _) ? "title" : "first_name";
        var username = ChannelJson.Text(chat, nameKey);
        try
        {
            var content = ChannelJson.Text(message, type == ChannelMessageType.Text ? "text" : "caption");
            return new InboundMessage(chatId, username, senderId, messageId, content, type, timestamp);
        }
        catch
        {
            username.Dispose();
            throw;
        }
    }
}
