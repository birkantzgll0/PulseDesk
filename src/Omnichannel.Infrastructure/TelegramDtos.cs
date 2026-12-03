using System.Text.Json;
using System.Text.Json.Serialization;

namespace Omnichannel.Infrastructure;

internal sealed record TelegramGetUpdatesDto(
    [property: JsonPropertyName("offset")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? Offset)
{
    [JsonPropertyName("timeout")]
    public int Timeout => 20;

    [JsonPropertyName("allowed_updates")]
    public IReadOnlyList<string> AllowedUpdates { get; } = ["message"];
}

internal readonly record struct TelegramUpdateDto(long UpdateId, JsonElement? Message)
{
    public static TelegramUpdateDto Read(JsonElement update) => new(
        update.GetProperty("update_id").GetInt64(),
        update.TryGetProperty("message", out var message) ? message : null);
}

internal readonly record struct TelegramMessageReceiptDto(long MessageId)
{
    public static TelegramMessageReceiptDto Read(JsonElement result) =>
        new(result.GetProperty("message_id").GetInt64());
}

internal readonly record struct TelegramSendMessageDto(long ChatId, ReadOnlyMemory<byte> Text)
{
    public void Write(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteNumber("chat_id", ChatId);
        writer.WriteString("text", Text.Span);
        writer.WriteEndObject();
    }
}
