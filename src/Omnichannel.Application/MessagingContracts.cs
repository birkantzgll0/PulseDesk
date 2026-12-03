using Omnichannel.Domain;

namespace Omnichannel.Application;

public enum InboxView { All, Instagram, Telegram, Unread, Flagged, AwaitingReply }

public sealed record InboxFilter(
    ChannelType? Channel = null, bool UnreadOnly = false, bool FlaggedOnly = false,
    bool AwaitingReplyOnly = false, int Limit = 100)
{
    public static InboxFilter ForView(InboxView view, int limit = 100) => view switch
    {
        InboxView.All => new(Limit: limit),
        InboxView.Instagram => new(Channel: ChannelType.Instagram, Limit: limit),
        InboxView.Telegram => new(Channel: ChannelType.Telegram, Limit: limit),
        InboxView.Unread => new(UnreadOnly: true, Limit: limit),
        InboxView.Flagged => new(FlaggedOnly: true, Limit: limit),
        InboxView.AwaitingReply => new(AwaitingReplyOnly: true, Limit: limit),
        _ => throw new ArgumentOutOfRangeException(nameof(view))
    };
}

public sealed record InboxSnapshot(IReadOnlyList<ChatConversation> Conversations) : IDisposable
{
    public void Dispose()
    {
        foreach (var conversation in Conversations)
            conversation.Dispose();
    }
}

public sealed record InboxMessage(ChannelType Channel, ChatMessage Message) : IDisposable
{
    public void Dispose() => Message.Dispose();
}

public sealed record InboxMessageSnapshot(IReadOnlyList<InboxMessage> Messages) : IDisposable
{
    public void Dispose()
    {
        foreach (var message in Messages)
            message.Dispose();
    }
}

public sealed record InboundMessage(
    string ExternalUserId, SensitiveBuffer Username, string SenderId, string ExternalMessageId,
    SensitiveBuffer Content, ChannelMessageType Type, DateTimeOffset Timestamp,
    bool IsOutgoing = false) : IDisposable
{
    public void Dispose()
    {
        Username.Dispose();
        Content.Dispose();
    }
}

public sealed record InboundBatch(string? NextCheckpoint, IReadOnlyList<InboundMessage> Messages,
    bool IsConfigured = true) : IDisposable
{
    public void Dispose()
    {
        foreach (var message in Messages)
            message.Dispose();
    }
}

public sealed record DispatchMessage(
    Guid Id, string ExternalUserId, SensitiveBuffer Content, int Attempt) : IDisposable
{
    public void Dispose() => Content.Dispose();
}

public enum DeliveryOutcome { Sent, Retry, Failed, Deferred }

public sealed record SendResult(
    DeliveryOutcome Outcome, string? ExternalMessageId = null, TimeSpan? RetryAfter = null);

public sealed class LocalStorageException() : Exception("Local encrypted storage is unavailable.");

public sealed class ChannelUnavailableException(TimeSpan? retryAfter = null)
    : Exception("The messaging channel is temporarily unavailable.")
{
    public TimeSpan? RetryAfter { get; } = retryAfter;
}
