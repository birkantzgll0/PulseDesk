using System.Runtime.Versioning;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Omnichannel.Application;
using Omnichannel.Domain;
using Omnichannel.Infrastructure;

namespace Omnichannel.Tests;

[Collection(SqlCipherCollection.Name)]
public sealed class SalesTests
{
    [Fact]
    public void SaleTotalUsesExactDecimalLineAmounts()
    {
        var order = Guid.NewGuid();
        Assert.Equal(31.05m, SaleOrder.CalculateTotal([
            new OrderItem(Guid.NewGuid(), order, Guid.NewGuid(), 3, 10.25m),
            new OrderItem(Guid.NewGuid(), order, Guid.NewGuid(), 1, 0.30m)
        ]));
    }

    [Fact]
    public async Task OrderHandlerCombinesRepeatedProductLinesBeforeUpdatingStock()
    {
        var product = Guid.NewGuid();
        var time = new Mock<TimeProvider>();
        time.Setup(source => source.GetUtcNow()).Returns(DateTimeOffset.UnixEpoch);
        var repository = new Mock<ISalesRepository>(MockBehavior.Strict);
        using var order = new SaleOrder(Guid.NewGuid(), "A1", ChannelType.Telegram, SensitiveBuffer.CopyFrom("Test"u8),
            5m, DateTimeOffset.UnixEpoch);
        repository.Setup(value => value.CreateOrderAsync(ChannelType.Telegram,
                It.IsAny<ReadOnlyMemory<byte>>(), "A1",
                It.Is<IReadOnlyList<SaleLine>>(lines => lines.Count == 1 && lines[0] == new SaleLine(product, 5)),
                DateTimeOffset.UnixEpoch, CancellationToken.None, null))
            .Returns((ChannelType _, ReadOnlyMemory<byte> name, string? _, IReadOnlyList<SaleLine> _,
                DateTimeOffset _, CancellationToken _, ChatOrderTarget? _) =>
            {
                Assert.True(name.Span.SequenceEqual("Test"u8));
                return Task.FromResult(order);
            });
        var handler = new SalesRequestHandler(repository.Object, time.Object);

        var result = await handler.Handle(new CreateSaleOrderCommand(ChannelType.Telegram, " Test "u8.ToArray(),
            [new SaleLine(product, 2), new SaleLine(product, 3)], " A1 "), CancellationToken.None);

        Assert.Same(order, result);
        repository.VerifyAll();
    }

    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public async Task OrdersDecreaseStockOnceAndDriveHistoricalRevenueAndProductRanking()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var directory = Directory.CreateTempSubdirectory("Omnichannel sales ");
        try
        {
            using var provider = CreateProvider(directory.FullName);
            var sender = provider.GetRequiredService<ISender>();
            var tea = await sender.Send(new UpsertProductCommand(null, " tea-01 ", "Çay", 10.25m, 6, 3), ct);
            var cup = await sender.Send(new UpsertProductCommand(null, "cup-01", "Fincan", 0.30m, 1, 0), ct);
            Assert.Equal("TEA-01", tea.SKU);
            var duplicate = await Assert.ThrowsAsync<SalesException>(() =>
                sender.Send(new UpsertProductCommand(null, "Tea-01", "Çay", 1m, 1, 0), ct));
            Assert.Equal(SalesProblem.DuplicateSku, duplicate.Problem);

            var command = new CreateSaleOrderCommand(ChannelType.Telegram, "Test müşteri"u8.ToArray(),
                [new SaleLine(tea.Id, 2), new SaleLine(tea.Id, 1), new SaleLine(cup.Id, 1)], "sale-1");
            using var first = await sender.Send(command, ct);
            Assert.Equal(31.05m, first.TotalAmount);
            using var replay = await sender.Send(command, ct);
            Assert.Equal(first.Id, replay.Id);
            var conflict = await Assert.ThrowsAsync<SalesException>(() => sender.Send(command with
            {
                Lines = [new SaleLine(tea.Id, 1)]
            }, ct));
            Assert.Equal(SalesProblem.ConflictingOrder, conflict.Problem);

            using var second = await sender.Send(new CreateSaleOrderCommand(ChannelType.Instagram, "Test müşteri"u8.ToArray(),
                [new SaleLine(tea.Id, 1)], "sale-1"), ct);
            Assert.Equal(10.25m, second.TotalAmount);

            var changedStock = await Assert.ThrowsAsync<SalesException>(() => sender.Send(
                new UpsertProductCommand(tea.Id, tea.SKU, tea.Name, 99m, 6, 3, ExpectedStockQuantity: 6), ct));
            Assert.Equal(SalesProblem.StockChanged, changedStock.Problem);
            await sender.Send(new UpsertProductCommand(tea.Id, tea.SKU, tea.Name, 99m, 2, 3, ExpectedStockQuantity: 2), ct);

            var report = await sender.Send(new GetSalesAnalyticsQuery(), ct);
            Assert.Equal(41.30m, report.Revenue);
            Assert.Equal(2L, report.OrderCount);
            Assert.Equal(5L, report.SoldQuantity);
            Assert.Equal(2, report.CriticalStockCount);
            Assert.Equal(2, report.Products.Single(product => product.Id == tea.Id).StockQuantity);
            Assert.Equal(0, report.Products.Single(product => product.Id == cup.Id).StockQuantity);
            Assert.Equal(41.30m, report.Channels.Sum(channel => channel.Revenue));
            Assert.Equal(75.2m, decimal.Round(report.Channels.Single(channel =>
                channel.ChannelType == ChannelType.Telegram).Percentage, 1));
            Assert.Collection(report.TopProducts,
                product => { Assert.Equal(tea.Id, product.ProductId); Assert.Equal(4L, product.Quantity); },
                product => { Assert.Equal(cup.Id, product.ProductId); Assert.Equal(1L, product.Quantity); });
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public async Task InsufficientStockRollsBackOrderAndEveryInventoryChange()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var directory = Directory.CreateTempSubdirectory("Omnichannel rollback ");
        try
        {
            using var provider = CreateProvider(directory.FullName);
            var sender = provider.GetRequiredService<ISender>();
            var catalog = await sender.Send(new UpsertProductCommand(null, "A", "İlk", 5m, 5, 1), ct);
            var empty = await sender.Send(new UpsertProductCommand(null, "B", "İkinci", 5m, 0, 0), ct);

            var error = await Assert.ThrowsAsync<SalesException>(() => sender.Send(new CreateSaleOrderCommand(
                ChannelType.Telegram, "Test müşteri"u8.ToArray(), [new SaleLine(catalog.Id, 2), new SaleLine(empty.Id, 1)]), ct));
            Assert.Equal(SalesProblem.InsufficientStock, error.Problem);

            var report = await provider.GetRequiredService<IAnalyticsService>().ReadAsync(ct);
            Assert.Equal(5, report.Products.Single(product => product.Id == catalog.Id).StockQuantity);
            Assert.Equal(0, report.OrderCount);
            Assert.Equal(0, report.SoldQuantity);
            Assert.Equal(0, report.Revenue);
            Assert.All(report.Channels, channel => Assert.Equal(0m, channel.Percentage));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [SupportedOSPlatform("windows")]
    private static ServiceProvider CreateProvider(string directory)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOmnichannel(new OmnichannelOptions(directory, EnableTelegram: false));
        return services.BuildServiceProvider();
    }
}
