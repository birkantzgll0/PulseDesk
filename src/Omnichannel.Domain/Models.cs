namespace Omnichannel.Domain;

public enum ChannelType { Instagram = 1, Telegram = 2 }

public enum MessageStatus { Pending = 0, Sent = 1, Received = 2, Read = 3, Failed = 4 }

public enum SyncState { Synced = 0, PendingUpload = 1, PendingDelete = 2 }

public enum ChannelMessageType { Text = 0, Photo = 1, Video = 2, Audio = 3, Document = 4, Other = 5 }

public sealed record ChatConversation(
    Guid Id, string ExternalUserId, SensitiveBuffer Username, ChannelType Channel,
    DateTimeOffset LastMessageTimestamp, bool IsFlagged, bool IsUnread) : IDisposable
{
    public void Dispose() => Username.Dispose();
}

public sealed record ChatMessage(
    Guid Id, Guid ConversationId, string SenderId, SensitiveBuffer Content, MessageStatus MessageStatus,
    ChannelMessageType ChannelMessageType, DateTimeOffset Timestamp, SyncState SyncState,
    string? ExternalMessageId = null) : IDisposable
{
    public void Dispose() => Content.Dispose();
}

public sealed record QuickTemplate(
    Guid Id, string Title, SensitiveBuffer Content, string Category) : IDisposable
{
    public void Dispose() => Content.Dispose();
}
