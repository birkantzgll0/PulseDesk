using System.Runtime.Versioning;
using System.Text;
using Dapper;
using Microsoft.Data.Sqlite;
using Omnichannel.Application;
using Omnichannel.Domain;

namespace Omnichannel.Infrastructure;

[SupportedOSPlatform("windows")]
internal sealed class ChatRepository(
    SqlCipherStore store, IInboxChanges changes, IEnumerable<IIncomingMessageSink> incoming) : IChatRepository
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public async Task<Guid> EnqueueAsync(Guid conversationId, ReadOnlyMemory<byte> content, DateTimeOffset now,
        CancellationToken ct)
    {
        if (content.IsEmpty || content.Length > 16384)
            throw new ArgumentException("The message length is invalid.", nameof(content));
        try
        {
            _ = StrictUtf8.GetCharCount(content.Span);
        }
        catch (DecoderFallbackException)
        {
            throw new ArgumentException("The message must be valid UTF-8.", nameof(content));
        }

        using var copy = SensitiveBuffer.CopyFrom(content.Span);
        var id = await store.RunAsync(connection =>
        {
            using var transaction = connection.BeginTransaction();
            var messageId = EnqueuePending(connection, transaction, conversationId, copy.Bytes, now);
            transaction.Commit();
            return messageId;
        }, ct).ConfigureAwait(false);
        changes.Publish();
        return id;
    }

    internal static Guid EnqueuePending(SqliteConnection connection, SqliteTransaction transaction,
        Guid conversationId, ReadOnlyMemory<byte> content, DateTimeOffset now)
    {
        var id = Guid.NewGuid();
        var timestamp = now.ToUnixTimeMilliseconds();
        var conversation = conversationId.ToString();
        var changed = connection.Execute("""
            UPDATE Conversations SET LastMessageTimestamp = MAX(LastMessageTimestamp, @Timestamp)
            WHERE Id = @Conversation;
            """, new { Conversation = conversation, Timestamp = timestamp }, transaction);
        if (changed == 0)
            throw new InvalidOperationException("The conversation does not exist.");

        connection.Execute("""
            INSERT INTO Messages (Id, ConversationId, SenderId, Content, Status, ChannelMessageType, Timestamp, SyncState)
            VALUES (@Id, @Conversation, 'local', @Content, @Pending, @Text, @Timestamp, @Upload);
            """, new
        {
            Id = id.ToString(), Conversation = conversation, Content = Parameters.Bytes(content),
            Pending = MessageStatus.Pending, Text = ChannelMessageType.Text, Timestamp = timestamp,
            Upload = SyncState.PendingUpload
        }, transaction);
        return id;
    }

    public async Task ImportAsync(ChannelType channel, InboundBatch batch, CancellationToken ct)
    {
        var notifications = await store.RunAsync(connection =>
        {
            using var transaction = connection.BeginTransaction();
            var received = new HashSet<Guid>();
            foreach (var message in batch.Messages)
            {
                ct.ThrowIfCancellationRequested();
                var timestamp = message.Timestamp.ToUnixTimeMilliseconds();
                var conversation = connection.QuerySingle<string>("""
                    INSERT INTO Conversations (Id, ExternalUserId, Username, Channel, LastMessageTimestamp)
                    VALUES (@Id, @ExternalUserId, @Username, @Channel, @Timestamp)
                    ON CONFLICT(Channel, ExternalUserId) DO UPDATE SET
                        Username = CASE WHEN length(excluded.Username) > 0 THEN excluded.Username ELSE Username END
                    RETURNING Id;
                    """, new
                {
                    Id = Guid.NewGuid().ToString(), message.ExternalUserId, Username = Parameters.Bytes(message.Username.Bytes),
                    Channel = channel, Timestamp = timestamp
                }, transaction);

                var inserted = connection.Execute("""
                    INSERT INTO Messages (Id, ConversationId, SenderId, Content, Status, ChannelMessageType,
                        Timestamp, SyncState, ExternalMessageId)
                    VALUES (@Id, @Conversation, @SenderId, @Content, @Status, @Type, @Timestamp, @Synced, @ExternalMessageId)
                    ON CONFLICT(ConversationId, ExternalMessageId) DO NOTHING;
                    """, new
                {
                    Id = Guid.NewGuid().ToString(), Conversation = conversation, message.SenderId,
                    Content = Parameters.Bytes(message.Content.Bytes),
                    Status = message.IsOutgoing ? MessageStatus.Sent : MessageStatus.Received,
                    message.Type, Timestamp = timestamp, Synced = SyncState.Synced, message.ExternalMessageId
                }, transaction);

                if (inserted == 0)
                    continue;

                if (!message.IsOutgoing)
                    received.Add(Guid.Parse(conversation));
                connection.Execute("""
                    UPDATE Conversations
                    SET LastMessageTimestamp = MAX(LastMessageTimestamp, @Timestamp),
                        IsUnread = MAX(IsUnread, @Unread)
                    WHERE Id = @Conversation;
                    """, new { Conversation = conversation, Timestamp = timestamp, Unread = !message.IsOutgoing }, transaction);
            }

            if (batch.NextCheckpoint is not null)
            {
                connection.Execute("""
                    INSERT INTO Checkpoints (Channel, Value) VALUES (@Channel, @Value)
                    ON CONFLICT(Channel) DO UPDATE SET Value = excluded.Value;
                    """, new { Channel = channel, Value = batch.NextCheckpoint }, transaction);
            }

            transaction.Commit();
            return received;
        }, ct).ConfigureAwait(false);

        if (batch.Messages.Count > 0)
            changes.Publish();
        foreach (var conversation in notifications)
        {
            foreach (var sink in incoming)
                sink.Notify(conversation, channel);
        }
    }

    public Task<string?> CheckpointAsync(ChannelType channel, CancellationToken ct) =>
        store.RunAsync(connection => connection.QuerySingleOrDefault<string>(
            "SELECT Value FROM Checkpoints WHERE Channel = @Channel;", new { Channel = channel }), ct);

    public Task<DispatchMessage?> ClaimNextAsync(ChannelType channel, DateTimeOffset now, CancellationToken ct) =>
        store.RunAsync<DispatchMessage?>(connection =>
        {
            using var transaction = connection.BeginTransaction();
            var row = connection.QuerySingleOrDefault<DispatchRow>("""
                SELECT m.Id, c.ExternalUserId, m.Content, m.Attempts + 1 AS Attempt,
                    m.NextAttempt, m.DispatchStarted
                FROM Messages m JOIN Conversations c ON c.Id = m.ConversationId
                WHERE c.Channel = @Channel AND m.SyncState = @Upload AND m.Status = @Pending
                    AND m.SenderId = 'local' AND m.ChannelMessageType = @Text AND m.ExternalMessageId IS NULL
                ORDER BY m.Sequence LIMIT 1;
                """, new { Channel = channel, Upload = SyncState.PendingUpload, Pending = MessageStatus.Pending,
                    Text = ChannelMessageType.Text }, transaction);
            if (row is null)
                return null;

            var content = SensitiveBuffer.TakeOwnership(row.Content);
            try
            {
                if (row.DispatchStarted || row.NextAttempt > now.ToUnixTimeMilliseconds())
                {
                    content.Dispose();
                    return null;
                }

                connection.Execute("""
                    UPDATE Messages SET DispatchStarted = 1, Attempts = @Attempt WHERE Id = @Id;
                    """, new { row.Attempt, row.Id }, transaction);
                transaction.Commit();
                return new DispatchMessage(Guid.Parse(row.Id), row.ExternalUserId, content, row.Attempt);
            }
            catch
            {
                content.Dispose();
                throw;
            }
        }, ct);

    public async Task FinishDispatchAsync(Guid id, SendResult result, DateTimeOffset now, CancellationToken ct)
    {
        var changed = await store.RunAsync(connection =>
        {
            using var transaction = connection.BeginTransaction();
            var outcome = result.Outcome;
            var status = outcome switch
            {
                DeliveryOutcome.Sent => MessageStatus.Sent,
                DeliveryOutcome.Retry or DeliveryOutcome.Deferred => MessageStatus.Pending,
                _ => MessageStatus.Failed
            };

            if (outcome == DeliveryOutcome.Sent && result.ExternalMessageId is not null)
            {
                // A channel echo can arrive before the send response is committed.
                connection.Execute("""
                    DELETE FROM Messages WHERE Id != @Id AND Status = @Sent
                    AND ExternalMessageId = @External
                    AND ConversationId = (SELECT ConversationId FROM Messages WHERE Id = @Id AND DispatchStarted = 1
                        AND SenderId = 'local' AND Status = @Pending AND SyncState = @Upload AND ExternalMessageId IS NULL);
                    """, new { Id = id.ToString(), Sent = MessageStatus.Sent, External = result.ExternalMessageId,
                        Pending = MessageStatus.Pending, Upload = SyncState.PendingUpload }, transaction);
            }

            var updated = connection.Execute("""
                UPDATE Messages SET Status = @Status, SyncState = @Sync, ExternalMessageId = @External,
                    NextAttempt = @Next, DispatchStarted = 0, Attempts = Attempts - @UndoAttempt
                WHERE Id = @Id AND DispatchStarted = 1 AND SenderId = 'local'
                    AND Status = @Pending AND SyncState = @Upload AND ExternalMessageId IS NULL;
                """, new
            {
                Id = id.ToString(), Status = status,
                Pending = MessageStatus.Pending, Upload = SyncState.PendingUpload,
                Sync = status == MessageStatus.Pending ? SyncState.PendingUpload : SyncState.Synced,
                External = result.ExternalMessageId,
                Next = status == MessageStatus.Pending
                    ? now.Add(result.RetryAfter ?? TimeSpan.FromSeconds(5)).ToUnixTimeMilliseconds() : 0,
                UndoAttempt = outcome == DeliveryOutcome.Deferred ? 1 : 0
            }, transaction);
            transaction.Commit();
            return updated > 0;
        }, ct).ConfigureAwait(false);
        if (changed)
            changes.Publish();
    }

    public async Task RequeueFailedAsync(Guid id, DateTimeOffset now, CancellationToken ct)
    {
        var changed = await store.RunAsync(connection => connection.Execute("""
            UPDATE Messages SET Status = @Pending, SyncState = @Upload, NextAttempt = @Next, Attempts = 0
            WHERE Id = @Id AND Status = @Failed AND DispatchStarted = 0
                AND SenderId = 'local' AND ChannelMessageType = @Text AND ExternalMessageId IS NULL;
            """, new
        {
            Id = id.ToString(), Pending = MessageStatus.Pending, Upload = SyncState.PendingUpload,
            Next = now.ToUnixTimeMilliseconds(), Failed = MessageStatus.Failed, Text = ChannelMessageType.Text
        }), ct).ConfigureAwait(false);
        if (changed > 0)
            changes.Publish();
    }

    public async Task SetConversationStateAsync(Guid id, bool? isFlagged, bool markRead, CancellationToken ct)
    {
        var changed = await store.RunAsync(connection =>
        {
            using var transaction = connection.BeginTransaction();
            var updated = connection.Execute("""
                UPDATE Conversations SET IsFlagged = COALESCE(@Flagged, IsFlagged),
                    IsUnread = CASE WHEN @MarkRead THEN 0 ELSE IsUnread END
                WHERE Id = @Id;
                """, new { Id = id.ToString(), Flagged = isFlagged, MarkRead = markRead }, transaction);
            if (markRead)
            {
                connection.Execute("""
                    UPDATE Messages SET Status = @Read WHERE ConversationId = @Id AND Status = @Received;
                    """, new { Id = id.ToString(), Read = MessageStatus.Read, Received = MessageStatus.Received }, transaction);
            }

            transaction.Commit();
            return updated;
        }, ct).ConfigureAwait(false);
        if (changed > 0)
            changes.Publish();
    }

    public Task<IReadOnlyList<ChatConversation>> ListConversationsAsync(InboxFilter filter, CancellationToken ct) =>
        store.RunAsync<IReadOnlyList<ChatConversation>>(connection => connection.Query<ConversationRow>($"""
            SELECT c.Id, c.ExternalUserId, c.Username, c.Channel, c.LastMessageTimestamp, c.IsFlagged, c.IsUnread
            FROM Conversations c
            WHERE {InboxPredicate}
            ORDER BY c.LastMessageTimestamp DESC, c.Id LIMIT @Limit;
            """, InboxParameters(filter)).Select(row => new ChatConversation(
            Guid.Parse(row.Id), row.ExternalUserId, SensitiveBuffer.TakeOwnership(row.Username), row.Channel,
            DateTimeOffset.FromUnixTimeMilliseconds(row.LastMessageTimestamp), row.IsFlagged, row.IsUnread)).ToArray(), ct);

    public Task<IReadOnlyList<InboxMessage>> ListInboxMessagesAsync(InboxFilter filter, CancellationToken ct) =>
        store.RunAsync<IReadOnlyList<InboxMessage>>(connection => connection.Query<MessageRow>($"""
            SELECT m.Id, m.ConversationId, m.SenderId, m.Content, m.Status, m.ChannelMessageType,
                m.Timestamp, m.SyncState, m.ExternalMessageId, c.Channel
            FROM Messages m JOIN Conversations c ON c.Id = m.ConversationId
            WHERE {InboxPredicate}
            ORDER BY m.Timestamp DESC, m.Sequence DESC LIMIT @Limit;
            """, InboxParameters(filter)).Select(row => new InboxMessage(row.Channel, ToMessage(row))).ToArray(), ct);

    public Task<IReadOnlyList<ChatMessage>> ListMessagesAsync(Guid conversationId, int limit, CancellationToken ct) =>
        store.RunAsync<IReadOnlyList<ChatMessage>>(connection => connection.Query<MessageRow>("""
            SELECT Id, ConversationId, SenderId, Content, Status, ChannelMessageType, Timestamp, SyncState, ExternalMessageId
            FROM Messages WHERE ConversationId = @Conversation
            ORDER BY Timestamp DESC, Sequence DESC LIMIT @Limit;
            """, new { Conversation = conversationId.ToString(), Limit = Math.Clamp(limit, 1, 1000) })
            .Select(ToMessage).ToArray(), ct);

    private const string InboxPredicate = """
        (@Channel IS NULL OR c.Channel = @Channel)
        AND (NOT @UnreadOnly OR c.IsUnread)
        AND (NOT @FlaggedOnly OR c.IsFlagged)
        AND (NOT @AwaitingReplyOnly OR (
            SELECT Status FROM Messages
            WHERE ConversationId = c.Id AND Status IN (@Sent, @Received, @Read)
            ORDER BY Timestamp DESC, Sequence DESC LIMIT 1
        ) IN (@Received, @Read))
        """;

    private static object InboxParameters(InboxFilter filter) => new
    {
        filter.Channel, filter.UnreadOnly, filter.FlaggedOnly, filter.AwaitingReplyOnly,
        Sent = MessageStatus.Sent, Received = MessageStatus.Received, Read = MessageStatus.Read,
        Limit = Math.Clamp(filter.Limit, 1, 1000)
    };

    private static ChatMessage ToMessage(MessageRow row) => new(Guid.Parse(row.Id), Guid.Parse(row.ConversationId),
        row.SenderId, SensitiveBuffer.TakeOwnership(row.Content), row.Status, row.ChannelMessageType,
        DateTimeOffset.FromUnixTimeMilliseconds(row.Timestamp), row.SyncState, row.ExternalMessageId);

    private sealed class ConversationRow
    {
        public string Id { get; set; } = null!;
        public string ExternalUserId { get; set; } = null!;
        public byte[] Username { get; set; } = null!;
        public ChannelType Channel { get; set; }
        public long LastMessageTimestamp { get; set; }
        public bool IsFlagged { get; set; }
        public bool IsUnread { get; set; }
    }

    private sealed class MessageRow
    {
        public string Id { get; set; } = null!;
        public string ConversationId { get; set; } = null!;
        public ChannelType Channel { get; set; }
        public string SenderId { get; set; } = null!;
        public byte[] Content { get; set; } = null!;
        public MessageStatus Status { get; set; }
        public ChannelMessageType ChannelMessageType { get; set; }
        public long Timestamp { get; set; }
        public SyncState SyncState { get; set; }
        public string? ExternalMessageId { get; set; }
    }

    private sealed class DispatchRow
    {
        public string Id { get; set; } = null!;
        public string ExternalUserId { get; set; } = null!;
        public byte[] Content { get; set; } = null!;
        public int Attempt { get; set; }
        public long NextAttempt { get; set; }
        public bool DispatchStarted { get; set; }
    }
}
