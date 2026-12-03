using System.Runtime.Versioning;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Omnichannel.Application;
using Omnichannel.Domain;
using Omnichannel.Infrastructure;

namespace Omnichannel.Tests;

[Collection(SqlCipherCollection.Name)]
public sealed class UnifiedInboxServiceTests
{
    [Theory]
    [InlineData(InboxView.All, null, false, false, false)]
    [InlineData(InboxView.Instagram, ChannelType.Instagram, false, false, false)]
    [InlineData(InboxView.Telegram, ChannelType.Telegram, false, false, false)]
    [InlineData(InboxView.Unread, null, true, false, false)]
    [InlineData(InboxView.Flagged, null, false, true, false)]
    [InlineData(InboxView.AwaitingReply, null, false, false, true)]
    public async Task StreamAppliesRequestedFilterToInitialAndUpdatedSnapshots(
        InboxView view, ChannelType? channel, bool unread, bool flagged, bool awaitingReply)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var filter = new InboxFilter(channel, unread, flagged, awaitingReply, Limit: 12);
        var repository = new Mock<IChatRepository>(MockBehavior.Strict);
        repository.SetupSequence(x => x.ListInboxMessagesAsync(filter, timeout.Token))
            .ReturnsAsync(Array.Empty<InboxMessage>())
            .ReturnsAsync(() => new InboxMessage[] { new(channel ?? ChannelType.Telegram,
                new ChatMessage(Guid.NewGuid(), Guid.NewGuid(), "42", SensitiveBuffer.CopyFrom("fixture"u8),
                    MessageStatus.Received, ChannelMessageType.Text, DateTimeOffset.UnixEpoch, SyncState.Synced)) });
        var changes = new InboxChanges();
        var inbox = new UnifiedInboxService(repository.Object, changes);
        await using var stream = inbox.ObserveMessagesAsync(InboxFilter.ForView(view, 12), timeout.Token)
            .GetAsyncEnumerator();

        Assert.True(await stream.MoveNextAsync());
        using (var initial = stream.Current)
            Assert.Empty(initial.Messages);

        changes.Publish();
        Assert.True(await stream.MoveNextAsync());
        using (var updated = stream.Current)
            Assert.Single(updated.Messages);
        repository.Verify(x => x.ListInboxMessagesAsync(filter, timeout.Token), Times.Exactly(2));
    }

    [WindowsTheory]
    [InlineData(InboxView.All, 2, 3)]
    [InlineData(InboxView.Instagram, 1, 2)]
    [InlineData(InboxView.Telegram, 1, 1)]
    [InlineData(InboxView.Unread, 1, 1)]
    [InlineData(InboxView.Flagged, 1, 1)]
    [InlineData(InboxView.AwaitingReply, 1, 1)]
    [SupportedOSPlatform("windows")]
    public async Task FilterSelectsExpectedRowsFromEncryptedRepository(InboxView view, int conversations, int messages)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var directory = Directory.CreateTempSubdirectory("Omnichannel inbox ");
        try
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddOmnichannel(new OmnichannelOptions(directory.FullName, EnableTelegram: false));
            using var provider = services.BuildServiceProvider();
            var repository = provider.GetRequiredService<IChatRepository>();
            var inbox = provider.GetRequiredService<IUnifiedInboxService>();

            using var telegram = new InboundBatch(null, [Fixture("42", "1", 1)]);
            using var instagram = new InboundBatch(null, [Fixture("73", "2", 2), Fixture("73", "3", 3, true)]);
            await repository.ImportAsync(ChannelType.Telegram, telegram, ct);
            await repository.ImportAsync(ChannelType.Instagram, instagram, ct);
            var initial = await repository.ListConversationsAsync(new InboxFilter(), ct);
            using var all = new InboxSnapshot(initial);
            await repository.SetConversationStateAsync(initial.Single(x => x.Channel == ChannelType.Telegram).Id,
                isFlagged: true, markRead: false, ct);
            await repository.SetConversationStateAsync(initial.Single(x => x.Channel == ChannelType.Instagram).Id,
                isFlagged: false, markRead: true, ct);

            var filter = InboxFilter.ForView(view);
            await using var conversationStream = inbox.ObserveAsync(filter, ct).GetAsyncEnumerator();
            Assert.True(await conversationStream.MoveNextAsync());
            using var conversationSnapshot = conversationStream.Current;
            Assert.Equal(conversations, conversationSnapshot.Conversations.Count);

            await using var messageStream = inbox.ObserveMessagesAsync(filter, ct).GetAsyncEnumerator();
            Assert.True(await messageStream.MoveNextAsync());
            using var snapshot = messageStream.Current;
            Assert.Equal(messages, snapshot.Messages.Count);
            if (view != InboxView.All)
            {
                var expected = view == InboxView.Instagram ? ChannelType.Instagram : ChannelType.Telegram;
                Assert.All(snapshot.Messages, message => Assert.Equal(expected, message.Channel));
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static InboundMessage Fixture(string user, string externalId, int seconds, bool outgoing = false) => new(
        user, SensitiveBuffer.CopyFrom("fixture name"u8), user, externalId,
        SensitiveBuffer.CopyFrom("fixture message"u8), ChannelMessageType.Text,
        DateTimeOffset.UnixEpoch.AddSeconds(seconds), outgoing);
}

public sealed class WindowsTheoryAttribute : TheoryAttribute
{
    public WindowsTheoryAttribute()
    {
        if (!OperatingSystem.IsWindows())
            Skip = "SQLCipher integration tests use Windows DPAPI.";
    }
}
