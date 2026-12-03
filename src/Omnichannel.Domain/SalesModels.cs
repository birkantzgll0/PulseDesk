namespace Omnichannel.Domain;

public sealed record Product(Guid Id, string SKU, string Name, decimal UnitPrice, int StockQuantity, int LowStockThreshold)
{
    public bool IsCriticalStock => StockQuantity <= LowStockThreshold;
}

public sealed record SaleOrder(Guid Id, string? ExternalOrderId, ChannelType ChannelType,
    SensitiveBuffer CustomerName, decimal TotalAmount, DateTimeOffset CreatedAt) : IDisposable
{
    public static decimal CalculateTotal(IEnumerable<OrderItem> items) =>
        items.Sum(item => item.Quantity * item.UnitPrice);

    public void Dispose() => CustomerName.Dispose();
}

public sealed record OrderItem(Guid Id, Guid SaleOrderId, Guid ProductId, int Quantity, decimal UnitPrice);

public static class SaleMoney
{
    public static bool IsValid(decimal amount) =>
        amount >= 0m && amount <= long.MaxValue / 100m && decimal.Round(amount, 2) == amount;

    public static long ToMinorUnits(decimal amount) => checked((long)(amount * 100m));

    public static decimal FromMinorUnits(long amount) => amount / 100m;
}
