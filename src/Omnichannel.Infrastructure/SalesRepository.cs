using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using Microsoft.Data.Sqlite;
using Omnichannel.Application;
using Omnichannel.Domain;

namespace Omnichannel.Infrastructure;

[SupportedOSPlatform("windows")]
internal sealed class SalesRepository(SqlCipherStore store, IInboxChanges changes) : ISalesRepository
{
    public Task<Product> UpsertProductAsync(Product product, bool create, int? expectedStockQuantity,
        CancellationToken ct) => store.RunAsync(connection =>
    {
        using var transaction = connection.BeginTransaction();
        var id = product.Id.ToString();
        if (connection.ExecuteScalar<int>("SELECT EXISTS(SELECT 1 FROM Products WHERE SKU = @SKU AND Id != @Id);",
            new { product.SKU, Id = id }, transaction) != 0)
            throw new SalesException(SalesProblem.DuplicateSku);

        var values = new
        {
            Id = id, product.SKU, product.Name, UnitPriceMinor = SaleMoney.ToMinorUnits(product.UnitPrice),
            product.StockQuantity, product.LowStockThreshold, ExpectedStock = expectedStockQuantity
        };
        if (create)
        {
            connection.Execute("""
                INSERT INTO Products (Id, SKU, Name, UnitPriceMinor, StockQuantity, LowStockThreshold)
                VALUES (@Id, @SKU, @Name, @UnitPriceMinor, @StockQuantity, @LowStockThreshold);
                """, values, transaction);
        }
        else if (connection.Execute("""
            UPDATE Products SET SKU = @SKU, Name = @Name, UnitPriceMinor = @UnitPriceMinor,
                StockQuantity = @StockQuantity, LowStockThreshold = @LowStockThreshold
            WHERE Id = @Id AND (@ExpectedStock IS NULL OR StockQuantity = @ExpectedStock);
            """, values, transaction) != 1)
        {
            var exists = connection.ExecuteScalar<int>("SELECT EXISTS(SELECT 1 FROM Products WHERE Id = @Id);",
                new { Id = id }, transaction);
            throw new SalesException(exists == 0 ? SalesProblem.ProductMissing : SalesProblem.StockChanged);
        }

        ct.ThrowIfCancellationRequested();
        transaction.Commit();
        return product;
    }, ct);

    public async Task<SaleOrder> CreateOrderAsync(ChannelType channel, ReadOnlyMemory<byte> customerName,
        string? externalOrderId, IReadOnlyList<SaleLine> lines, DateTimeOffset createdAt, CancellationToken ct,
        ChatOrderTarget? chat = null)
    {
        var result = await store.RunAsync(connection => SaveOrder(connection, channel, customerName,
            externalOrderId, lines, createdAt, ct, chat), ct).ConfigureAwait(false);
        if (result.ConfirmationQueued)
            changes.Publish();
        return result.Order;
    }

    private static (SaleOrder Order, bool ConfirmationQueued) SaveOrder(SqliteConnection connection,
        ChannelType channel, ReadOnlyMemory<byte> customerName, string? externalOrderId, IReadOnlyList<SaleLine> lines,
        DateTimeOffset createdAt, CancellationToken ct, ChatOrderTarget? chat)
    {
        using var transaction = connection.BeginTransaction();
        if (chat is not null)
        {
            var storedChannel = connection.QuerySingleOrDefault<int?>(
                "SELECT Channel FROM Conversations WHERE Id = @Id;",
                new { Id = chat.ConversationId.ToString() }, transaction);
            if (storedChannel != (int)channel)
                throw new SalesException(SalesProblem.ConversationUnavailable);
        }
        if (externalOrderId is not null || chat is not null)
        {
            var existing = FindReplay(connection, transaction, channel, externalOrderId, customerName, lines, chat);
            if (existing is not null)
                return (existing, false);
        }

        var orderId = chat?.OperationId ?? Guid.NewGuid();
        var items = new List<OrderItem>(lines.Count);
        var confirmationLines = chat is null ? null : new List<OrderConfirmationLine>(lines.Count);
        foreach (var line in lines)
        {
            ct.ThrowIfCancellationRequested();
            var productId = line.ProductId.ToString();
            var product = connection.QuerySingleOrDefault<OrderProductRow>(
                "SELECT Name, UnitPriceMinor FROM Products WHERE Id = @Id;", new { Id = productId }, transaction);
            if (product is null)
                throw new SalesException(SalesProblem.ProductMissing);

            if (connection.Execute("""
                UPDATE Products SET StockQuantity = StockQuantity - @Quantity
                WHERE Id = @Id AND StockQuantity >= @Quantity;
                """, new { Id = productId, line.Quantity }, transaction) != 1)
                throw new SalesException(SalesProblem.InsufficientStock);

            var price = SaleMoney.FromMinorUnits(product.UnitPriceMinor);
            items.Add(new OrderItem(Guid.NewGuid(), orderId, line.ProductId, line.Quantity, price));
            confirmationLines?.Add(new OrderConfirmationLine(product.Name, line.Quantity, price));
        }

        decimal total;
        try
        {
            total = SaleOrder.CalculateTotal(items);
        }
        catch (OverflowException)
        {
            throw new SalesException(SalesProblem.AmountTooLarge);
        }
        if (!SaleMoney.IsValid(total))
            throw new SalesException(SalesProblem.AmountTooLarge);

        var timestamp = createdAt.ToUnixTimeMilliseconds();
        connection.Execute("""
            INSERT INTO SaleOrders (Id, ExternalOrderId, ChannelType, CustomerName, TotalAmountMinor, CreatedAt, ConversationId)
            VALUES (@Id, @ExternalOrderId, @ChannelType, @CustomerName, @TotalAmountMinor, @CreatedAt, @ConversationId);
            """, new
        {
            Id = orderId.ToString(), ExternalOrderId = externalOrderId, ChannelType = channel,
            CustomerName = Parameters.Bytes(customerName), TotalAmountMinor = SaleMoney.ToMinorUnits(total),
            CreatedAt = timestamp, ConversationId = chat?.ConversationId.ToString()
        }, transaction);
        connection.Execute("""
            INSERT INTO OrderItems (Id, SaleOrderId, ProductId, Quantity, UnitPriceMinor)
            VALUES (@Id, @SaleOrderId, @ProductId, @Quantity, @UnitPriceMinor);
            """, items.Select(item => new
        {
            Id = item.Id.ToString(), SaleOrderId = item.SaleOrderId.ToString(), ProductId = item.ProductId.ToString(),
            item.Quantity, UnitPriceMinor = SaleMoney.ToMinorUnits(item.UnitPrice)
        }), transaction);

        if (chat is not null)
        {
            var confirmation = OrderConfirmation.Render(orderId, total, confirmationLines!);
            using var payload = SensitiveBuffer.TakeOwnership(Encoding.UTF8.GetBytes(confirmation));
            ChatRepository.EnqueuePending(connection, transaction, chat.ConversationId, payload.Bytes, createdAt);
        }

        ct.ThrowIfCancellationRequested();
        transaction.Commit();
        return (new SaleOrder(orderId, externalOrderId, channel, SensitiveBuffer.CopyFrom(customerName.Span), total,
            DateTimeOffset.FromUnixTimeMilliseconds(timestamp)), chat is not null);
    }

    private static SaleOrder? FindReplay(SqliteConnection connection, SqliteTransaction transaction, ChannelType channel,
        string? externalOrderId, ReadOnlyMemory<byte> customerName, IReadOnlyList<SaleLine> lines, ChatOrderTarget? chat)
    {
        var orders = connection.Query<OrderRow>("""
            SELECT Id, ExternalOrderId, ChannelType, ConversationId, CAST(CustomerName AS BLOB) AS CustomerName,
                TotalAmountMinor, CreatedAt
            FROM SaleOrders
            WHERE Id = @OperationId OR (ChannelType = @Channel AND ExternalOrderId = @ExternalOrderId);
            """, new { OperationId = chat?.OperationId.ToString(), Channel = channel, ExternalOrderId = externalOrderId },
            transaction).AsList();
        if (orders.Count == 0)
            return null;
        if (orders.Count > 1)
        {
            foreach (var duplicate in orders)
                CryptographicOperations.ZeroMemory(duplicate.CustomerName);
            throw new SalesException(SalesProblem.ConflictingOrder);
        }

        var order = orders[0];
        using var savedCustomer = SensitiveBuffer.TakeOwnership(order.CustomerName);
        var existing = connection.Query<(string ProductId, int Quantity)>(
            "SELECT ProductId, Quantity FROM OrderItems WHERE SaleOrderId = @Id;", new { order.Id }, transaction)
            .ToDictionary(item => Guid.Parse(item.ProductId), item => item.Quantity);
        if (order.ChannelType != channel || order.ConversationId != chat?.ConversationId.ToString()
            || order.ExternalOrderId != externalOrderId
            || !savedCustomer.Bytes.Span.SequenceEqual(customerName.Span) || existing.Count != lines.Count
            || lines.Any(line => existing.GetValueOrDefault(line.ProductId) != line.Quantity))
            throw new SalesException(SalesProblem.ConflictingOrder);

        return new SaleOrder(Guid.Parse(order.Id), externalOrderId, channel, SensitiveBuffer.CopyFrom(savedCustomer.Bytes.Span),
            SaleMoney.FromMinorUnits(order.TotalAmountMinor), DateTimeOffset.FromUnixTimeMilliseconds(order.CreatedAt));
    }

    private sealed class OrderRow
    {
        public string Id { get; set; } = null!;
        public string? ExternalOrderId { get; set; }
        public ChannelType ChannelType { get; set; }
        public string? ConversationId { get; set; }
        public byte[] CustomerName { get; set; } = null!;
        public long TotalAmountMinor { get; set; }
        public long CreatedAt { get; set; }
    }

    private sealed class OrderProductRow
    {
        public string Name { get; set; } = null!;
        public long UnitPriceMinor { get; set; }
    }
}
