using Omnichannel.Domain;

namespace Omnichannel.Application;

public interface IChatRepository
{
    Task<Guid> EnqueueAsync(Guid conversationId, ReadOnlyMemory<byte> content, DateTimeOffset now, CancellationToken ct);
    Task ImportAsync(ChannelType channel, InboundBatch batch, CancellationToken ct);
    Task<string?> CheckpointAsync(ChannelType channel, CancellationToken ct);
    Task<DispatchMessage?> ClaimNextAsync(ChannelType channel, DateTimeOffset now, CancellationToken ct);
    Task FinishDispatchAsync(Guid id, SendResult result, DateTimeOffset now, CancellationToken ct);
    Task RequeueFailedAsync(Guid id, DateTimeOffset now, CancellationToken ct);
    Task SetConversationStateAsync(Guid id, bool? isFlagged, bool markRead, CancellationToken ct);
    Task<IReadOnlyList<ChatConversation>> ListConversationsAsync(InboxFilter filter, CancellationToken ct);
    Task<IReadOnlyList<InboxMessage>> ListInboxMessagesAsync(InboxFilter filter, CancellationToken ct);
    Task<IReadOnlyList<ChatMessage>> ListMessagesAsync(Guid conversationId, int limit, CancellationToken ct);
}

public interface ITemplateRepository
{
    Task SaveAsync(QuickTemplate template, CancellationToken ct);
    Task<IReadOnlyList<QuickTemplate>> ListAsync(CancellationToken ct);
    Task DeleteAsync(Guid id, CancellationToken ct);
}

public interface ICustomerNotesRepository
{
    Task<SensitiveBuffer?> ReadAsync(Guid conversationId, CancellationToken ct);
    Task SaveAsync(Guid conversationId, ReadOnlyMemory<byte> content, CancellationToken ct);
}

public interface IIncomingMessageSink
{
    void Notify(Guid conversationId, ChannelType channel);
}

public enum ChannelSecret { TelegramBotToken, InstagramAccessToken, InstagramRelayToken, BusinessIban }

public sealed record InstagramSettings(string ProfessionalAccountId, string GraphApiVersion, Uri RelayEndpoint);

public enum ThemePreference { System = 0, Light = 1, Dark = 2 }

public interface ISettingsService
{
    Task<InstagramSettings?> ReadInstagramAsync(CancellationToken ct = default);
    Task<ThemePreference> ReadThemeAsync(CancellationToken ct = default);
    Task SaveAsync(InstagramSettings? instagram, IReadOnlyDictionary<ChannelSecret, ReadOnlyMemory<byte>> secrets,
        CancellationToken ct = default);
    Task SaveAsync(InstagramSettings? instagram, IReadOnlyDictionary<ChannelSecret, ReadOnlyMemory<byte>> secrets,
        ThemePreference theme, CancellationToken ct = default);
}

public interface ISecurityVaultService
{
    Task StoreAsync(ChannelSecret secret, ReadOnlyMemory<byte> value, CancellationToken ct = default);
    Task<SensitiveBuffer?> ReadAsync(ChannelSecret secret, CancellationToken ct = default);
}

public interface IChannelClient
{
    ChannelType Channel { get; }
    Task<InboundBatch> ReceiveAsync(string? checkpoint, CancellationToken ct);
    Task<SendResult> SendAsync(DispatchMessage message, CancellationToken ct);
}

public interface IConnectivityService
{
    bool IsAvailable { get; }
    event EventHandler? Changed;
}

public interface IUnifiedInboxService
{
    IAsyncEnumerable<InboxSnapshot> ObserveAsync(InboxFilter filter, CancellationToken ct = default);
    IAsyncEnumerable<InboxMessageSnapshot> ObserveMessagesAsync(InboxFilter filter, CancellationToken ct = default);
}

public interface IInboxChanges
{
    IAsyncEnumerable<bool> ObserveAsync(CancellationToken ct);
    void Publish();
}

public interface IChannelQueueService
{
    void Wake();
}
