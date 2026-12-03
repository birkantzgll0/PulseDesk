using System.Collections.Concurrent;
using System.Runtime.Versioning;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Omnichannel.Application;
using Omnichannel.Domain;
using Omnichannel.Infrastructure;

namespace Omnichannel.Tests;

[Collection(SqlCipherCollection.Name)]
public sealed class SyncEngineTests
{
    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public async Task QueuedMessageKeepsPendingUploadStateAfterStorageReopens()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var directory = Directory.CreateTempSubdirectory("Omnichannel queue ");
        try
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddOmnichannel(new OmnichannelOptions(directory.FullName, EnableTelegram: false));
            Guid conversationId;
            Guid messageId;
            using (var provider = services.BuildServiceProvider())
            {
                var sender = provider.GetRequiredService<ISender>();
                using var batch = new InboundBatch(null, [new InboundMessage("42",
                    SensitiveBuffer.CopyFrom("fixture"u8), "42", "1", SensitiveBuffer.CopyFrom("fixture"u8),
                    ChannelMessageType.Text, DateTimeOffset.UnixEpoch)]);
                await sender.Send(new ImportMessages(ChannelType.Telegram, batch), ct);
                using var conversations = new InboxSnapshot(await sender.Send(new GetConversations(new InboxFilter()), ct));
                conversationId = Assert.Single(conversations.Conversations).Id;
                messageId = await sender.Send(new QueueMessage(conversationId, "fixture reply"u8.ToArray()), ct);
            }

            using var reopened = services.BuildServiceProvider();
            var repository = reopened.GetRequiredService<IChatRepository>();
            var messages = await repository.ListMessagesAsync(conversationId, 1, ct);
            using var pending = Assert.Single(messages);
            Assert.Equal(messageId, pending.Id);
            Assert.Equal(MessageStatus.Pending, pending.MessageStatus);
            Assert.Equal(SyncState.PendingUpload, pending.SyncState);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task OfflineCommandsDoNotClaimMessagesAndReconnectDispatchesInOrder()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        var repository = new Mock<IChatRepository>(MockBehavior.Strict);
        var client = new Mock<IChannelClient>(MockBehavior.Strict);
        var connectivity = new TestConnectivity();
        using var status = new ConnectionStatusService(connectivity);
        var queued = new ConcurrentQueue<Guid>();
        var completed = new ConcurrentQueue<Guid>();
        var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var receipt = new SendResult(DeliveryOutcome.Sent, "receipt");

        repository.Setup(x => x.EnqueueAsync(It.IsAny<Guid>(), It.IsAny<ReadOnlyMemory<byte>>(),
                It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                var id = Guid.NewGuid();
                queued.Enqueue(id);
                return Task.FromResult(id);
            });
        repository.Setup(x => x.ClaimNextAsync(ChannelType.Telegram, It.IsAny<DateTimeOffset>(),
                It.IsAny<CancellationToken>()))
            .Returns(() => Task.FromResult(queued.TryDequeue(out var id)
                ? new DispatchMessage(id, "42", SensitiveBuffer.CopyFrom("fixture message"u8), 1) : null));
        repository.Setup(x => x.FinishDispatchAsync(It.IsAny<Guid>(), receipt,
                It.IsAny<DateTimeOffset>(), CancellationToken.None))
            .Returns((Guid id, SendResult _, DateTimeOffset _, CancellationToken _) =>
            {
                completed.Enqueue(id);
                if (completed.Count == 2)
                    drained.TrySetResult();
                return Task.CompletedTask;
            });
        client.SetupGet(x => x.Channel).Returns(ChannelType.Telegram);
        client.Setup(x => x.SendAsync(It.IsAny<DispatchMessage>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                Assert.True(status.Snapshot.NetworkAvailable);
                Assert.True(status.Snapshot.IsSyncing);
                return Task.FromResult(receipt);
            });

        var engine = new SyncEngine(repository.Object, TimeProvider.System, NullLogger<SyncEngine>.Instance, status);
        using var queue = new ChannelQueueService([client.Object], engine, connectivity,
            NullLogger<ChannelQueueService>.Instance);
        var handler = new ChatRequestHandler(repository.Object, queue, TimeProvider.System);
        await queue.StartAsync(ct);
        try
        {
            var conversation = Guid.NewGuid();
            var first = await handler.Handle(new QueueMessage(conversation, new byte[] { 65 }), ct);
            var second = await handler.Handle(new QueueMessage(conversation, new byte[] { 66 }), ct);

            Assert.False(status.Snapshot.NetworkAvailable);
            Assert.False(status.Snapshot.IsSyncing);
            Assert.Equal(new[] { first, second }, queued.ToArray());
            repository.Verify(x => x.ClaimNextAsync(It.IsAny<ChannelType>(), It.IsAny<DateTimeOffset>(),
                It.IsAny<CancellationToken>()), Times.Never);
            client.Verify(x => x.SendAsync(It.IsAny<DispatchMessage>(), It.IsAny<CancellationToken>()), Times.Never);

            connectivity.Connect();
            await drained.Task.WaitAsync(ct);

            Assert.Equal(new[] { first, second }, completed.ToArray());
            client.Verify(x => x.SendAsync(It.IsAny<DispatchMessage>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        }
        finally
        {
            await queue.StopAsync(ct);
        }
        Assert.False(status.Snapshot.IsSyncing);
    }

    [Fact]
    public async Task CancellationAfterClaimFinalizesWithoutSchedulingAnAutomaticResend()
    {
        using var cancellation = new CancellationTokenSource();
        var repository = new Mock<IChatRepository>(MockBehavior.Strict);
        var client = new Mock<IChannelClient>(MockBehavior.Strict);
        var message = new DispatchMessage(Guid.NewGuid(), "42", SensitiveBuffer.CopyFrom("fixture"u8), 1);
        client.SetupGet(x => x.Channel).Returns(ChannelType.Telegram);
        repository.Setup(x => x.ClaimNextAsync(ChannelType.Telegram, It.IsAny<DateTimeOffset>(), cancellation.Token))
            .ReturnsAsync(message);
        client.Setup(x => x.SendAsync(message, cancellation.Token)).Returns(() =>
        {
            cancellation.Cancel();
            return Task.FromCanceled<SendResult>(cancellation.Token);
        });
        repository.Setup(x => x.FinishDispatchAsync(message.Id, new SendResult(DeliveryOutcome.Failed, null, null),
                It.IsAny<DateTimeOffset>(), CancellationToken.None))
            .Returns(Task.CompletedTask).Verifiable();

        var engine = new SyncEngine(repository.Object, TimeProvider.System, NullLogger<SyncEngine>.Instance);
        Assert.True(await engine.DispatchNextAsync(client.Object, cancellation.Token));
        repository.Verify();
    }

    private sealed class TestConnectivity : IConnectivityService
    {
        public bool IsAvailable { get; private set; }
        public event EventHandler? Changed;

        public void Connect()
        {
            IsAvailable = true;
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }
}

public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
            Skip = "SQLCipher integration tests use Windows DPAPI.";
    }
}
