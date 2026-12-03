using System.Runtime.Versioning;
using Dapper;
using MediatR;
using Microsoft.Data.Sqlite;
using Omnichannel.Application;
using Omnichannel.Domain;

namespace Omnichannel.Infrastructure;

public interface IAnalyticsService
{
    Task<SalesAnalytics> ReadAsync(CancellationToken ct = default);
    Task<IReadOnlyList<Product>> ReadCatalogAsync(CancellationToken ct);
}

internal sealed class AnalyticsQueryHandler(IAnalyticsService analytics) :
    IRequestHandler<GetSalesAnalyticsQuery, SalesAnalytics>,
    IRequestHandler<GetSalesCatalogQuery, IReadOnlyList<Product>>
{
    public Task<SalesAnalytics> Handle(GetSalesAnalyticsQuery request, CancellationToken ct) =>
        analytics.ReadAsync(ct);

    public Task<IReadOnlyList<Product>> Handle(GetSalesCatalogQuery request, CancellationToken ct) =>
        analytics.ReadCatalogAsync(ct);
}

[SupportedOSPlatform("windows")]
internal sealed class AnalyticsService(SqlCipherStore store) : IAnalyticsService
{
    public Task<SalesAnalytics> ReadAsync(CancellationToken ct = default) => store.RunAsync(connection =>
    {
        using var transaction = connection.BeginTransaction(deferred: true);
        var orders = connection.Query<(ChannelType Channel, long AmountMinor)>(
            "SELECT ChannelType, TotalAmountMinor FROM SaleOrders;", transaction: transaction, buffered: false);
        var channelTotals = new Dictionary<ChannelType, decimal>();
        var orderCount = 0L;
        foreach (var order in orders)
        {
            ct.ThrowIfCancellationRequested();
            orderCount++;
            channelTotals[order.Channel] = channelTotals.GetValueOrDefault(order.Channel)
                + SaleMoney.FromMinorUnits(order.AmountMinor);
        }

        var revenue = channelTotals.Values.Sum();
        var channels = Enum.GetValues<ChannelType>().Select(channel =>
        {
            var amount = channelTotals.GetValueOrDefault(channel);
            return new ChannelRevenue(channel, amount, revenue == 0 ? 0 : amount / revenue * 100m);
        }).ToArray();

        var soldQuantity = connection.ExecuteScalar<long>("SELECT COALESCE(SUM(Quantity), 0) FROM OrderItems;",
            transaction: transaction);
        var topProducts = connection.Query<(string Id, string SKU, string Name, long Quantity)>("""
            SELECT p.Id, p.SKU, p.Name, SUM(i.Quantity) AS Quantity
            FROM OrderItems i JOIN Products p ON p.Id = i.ProductId
            GROUP BY p.Id, p.SKU, p.Name
            ORDER BY Quantity DESC, p.SKU
            LIMIT 5;
            """, transaction: transaction)
            .Select(row => new TopProduct(Guid.Parse(row.Id), row.SKU, row.Name, row.Quantity)).ToArray();
        var products = ReadProducts(connection, transaction);
        transaction.Commit();

        return new SalesAnalytics(revenue, orderCount, soldQuantity, channels, topProducts, products);
    }, ct);

    public Task<IReadOnlyList<Product>> ReadCatalogAsync(CancellationToken ct) =>
        store.RunAsync<IReadOnlyList<Product>>(connection => ReadProducts(connection), ct);

    internal static Product[] ReadProducts(SqliteConnection connection, SqliteTransaction? transaction = null) =>
        connection.Query<(string Id, string SKU, string Name, long Price, int Stock, int Threshold)>("""
            SELECT Id, SKU, Name, UnitPriceMinor, StockQuantity, LowStockThreshold
            FROM Products ORDER BY SKU;
            """, transaction: transaction)
            .Select(row => new Product(Guid.Parse(row.Id), row.SKU, row.Name, SaleMoney.FromMinorUnits(row.Price),
                row.Stock, row.Threshold)).ToArray();
}
