using System.Runtime.Versioning;
using System.Text;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Omnichannel.Application;
using Omnichannel.Domain;
using Omnichannel.Infrastructure;

namespace Omnichannel.Tests;

[Collection(SqlCipherCollection.Name)]
public sealed class ChatOrdersAndExportTests
{
    [WindowsTheory]
    [InlineData(ChannelType.Telegram)]
    [InlineData(ChannelType.Instagram)]
    [SupportedOSPlatform("windows")]
    public async Task ChatOrderReducesStockAndQueuesExactlyOneConfirmation(ChannelType channel)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var directory = Directory.CreateTempSubdirectory("Omnichannel chat order ");
        try
        {
            var services = Services(directory.FullName);
            var queue = new Mock<IChannelQueueService>(MockBehavior.Strict);
            queue.Setup(service => service.Wake());
            services.AddSingleton<IChannelQueueService>(queue.Object);
            using var provider = services.BuildServiceProvider();
            var sender = provider.GetRequiredService<ISender>();
            using var seed = new InboundBatch(null, [
                new InboundMessage("42", SensitiveBuffer.CopyFrom("Deneme müşteri"u8), "42", "msg",
                    SensitiveBuffer.CopyFrom("Sipariş vermek istiyorum"u8), ChannelMessageType.Text,
                    DateTimeOffset.UnixEpoch)
            ]);
            await sender.Send(new ImportMessages(channel, seed), ct);
            using var conversations = new InboxSnapshot(
                await sender.Send(new GetConversations(new InboxFilter(channel)), ct));
            var conversation = Assert.Single(conversations.Conversations);
            var product = await sender.Send(new UpsertProductCommand(null, "K-1", "Kalem", 12.50m, 5, 1), ct);
            var target = new ChatOrderTarget(conversation.Id, Guid.NewGuid());
            var command = new CreateSaleOrderCommand(channel, conversation.Username.Bytes,
                [new SaleLine(product.Id, 2)], Chat: target);

            await using var notifications = provider.GetRequiredService<IInboxChanges>()
                .ObserveAsync(ct).GetAsyncEnumerator();
            Assert.True(await notifications.MoveNextAsync());
            using var order = await sender.Send(command, ct);
            Assert.True(await notifications.MoveNextAsync());
            using var repeat = await sender.Send(command, ct);
            Assert.Equal(order.Id, repeat.Id);
            Assert.True(order.CustomerName.Bytes.Span.SequenceEqual("Deneme müşteri"u8));

            var wrongChannel = channel == ChannelType.Telegram ? ChannelType.Instagram : ChannelType.Telegram;
            var wrong = await Assert.ThrowsAsync<SalesException>(() => sender.Send(command with
            {
                ChannelType = wrongChannel, Chat = target with { OperationId = Guid.NewGuid() }
            }, ct));
            Assert.Equal(SalesProblem.ConversationUnavailable, wrong.Problem);
            var insufficient = await Assert.ThrowsAsync<SalesException>(() => sender.Send(command with
            {
                Lines = [new SaleLine(product.Id, 4)], Chat = target with { OperationId = Guid.NewGuid() }
            }, ct));
            Assert.Equal(SalesProblem.InsufficientStock, insufficient.Problem);
            queue.Verify(service => service.Wake(), Times.Exactly(2));

            var report = await sender.Send(new GetSalesAnalyticsQuery(), ct);
            Assert.Equal(3, Assert.Single(report.Products).StockQuantity);
            Assert.Equal(1, report.OrderCount);
            Assert.Equal(25m, report.Revenue);
            var messages = await sender.Send(new GetMessages(conversation.Id), ct);
            try
            {
                var receipt = Assert.Single(messages, message => message.MessageStatus == MessageStatus.Pending);
                Assert.Equal(SyncState.PendingUpload, receipt.SyncState);
                var content = Encoding.UTF8.GetString(receipt.Content.Bytes.Span);
                Assert.Contains("Sipariş Onay ve Detay", content);
                Assert.Contains("Kalem x 2: 25,00 TL", content);
                Assert.Contains("Toplam: 25,00 TL", content);
            }
            finally
            {
                foreach (var message in messages)
                    message.Dispose();
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void ConfirmationKeepsTotalAndSummarizesLongProductLists()
    {
        var lines = Enumerable.Repeat(new OrderConfirmationLine(new string('ş', 150), 1, 10m), 20).ToArray();
        var receipt = OrderConfirmation.Render(Guid.NewGuid(), 200m, lines);

        Assert.Contains("Diğer kalemler:", receipt);
        Assert.EndsWith("Toplam: 200,00 TL", receipt);
        Assert.InRange(Encoding.UTF8.GetByteCount(receipt), 1, 900);
    }

    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public async Task CsvIncludesAnonymousDailySalesWithinLocalDatesAndCurrentStock()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var directory = Directory.CreateTempSubdirectory("Omnichannel export ");
        try
        {
            var clock = new ReportClock();
            var services = Services(directory.FullName);
            services.AddSingleton<TimeProvider>(clock);
            using var provider = services.BuildServiceProvider();
            var sender = provider.GetRequiredService<ISender>();
            var product = await sender.Send(new UpsertProductCommand(null, "=1+1", "Kalem; \"Mavi\"", 3.25m, 10, 5), ct);
            async Task RecordAsync(DateTimeOffset when, string reference, int quantity)
            {
                clock.Now = when;
                using var order = await sender.Send(new CreateSaleOrderCommand(ChannelType.Telegram,
                    "Test müşteri gizli"u8.ToArray(), [new SaleLine(product.Id, quantity)], reference), ct);
            }

            await RecordAsync(new DateTimeOffset(2026, 1, 9, 20, 59, 59, TimeSpan.Zero), "PRIVATE-BEFORE", 1);
            await RecordAsync(new DateTimeOffset(2026, 1, 9, 21, 0, 0, TimeSpan.Zero), "PRIVATE-START", 2);
            await sender.Send(new UpsertProductCommand(product.Id, product.SKU, product.Name, 4.50m,
                7, 5, ExpectedStockQuantity: 7), ct);
            await RecordAsync(new DateTimeOffset(2026, 1, 10, 20, 59, 59, TimeSpan.Zero), "PRIVATE-END", 1);
            await RecordAsync(new DateTimeOffset(2026, 1, 10, 21, 0, 0, TimeSpan.Zero), "PRIVATE-AFTER", 1);

            var path = Path.Combine(directory.FullName, "stok-ve-satis.csv");
            var date = new DateOnly(2026, 1, 10);
            var service = provider.GetRequiredService<IExportService>();
            Assert.Equal(new ExportResult(1, 1), await service.ExportAsync(path, date, date, ct));
            var bytes = await File.ReadAllBytesAsync(path, ct);
            Assert.True(bytes.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }));
            var csv = await File.ReadAllLinesAsync(path, ct);
            Assert.Equal(3, csv.Length);
            Assert.Equal("SATIS;2026-01-10;Telegram;\"'=1+1\";\"Kalem; \"\"Mavi\"\"\";3;11,00;;;;", csv[1]);
            Assert.Equal("STOK;;;\"'=1+1\";\"Kalem; \"\"Mavi\"\"\";;;4,50;5;5;Evet", csv[2]);
            var all = string.Join('\n', csv);
            Assert.DoesNotContain("Test müşteri gizli", all, StringComparison.Ordinal);
            Assert.DoesNotContain("PRIVATE-", all, StringComparison.Ordinal);
            Assert.DoesNotContain(product.Id.ToString(), all, StringComparison.Ordinal);

            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ExportAsync(path, date, date, cancelled.Token));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(path, ct));
            Assert.Empty(Directory.GetFiles(directory.FullName, ".omnichannel-report-*.tmp"));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [SupportedOSPlatform("windows")]
    private static IServiceCollection Services(string path)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOmnichannel(new OmnichannelOptions(path, EnableTelegram: false));
        return services;
    }

    private sealed class ReportClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
        public override TimeZoneInfo LocalTimeZone { get; } =
            TimeZoneInfo.CreateCustomTimeZone("Report test time", TimeSpan.FromHours(3), "Report test time", "Report test time");
    }
}
