using System.Text;
using MediatR;
using Omnichannel.Domain;

namespace Omnichannel.Application;

public sealed record SaleLine(Guid ProductId, int Quantity);
public sealed record ChatOrderTarget(Guid ConversationId, Guid OperationId);

public sealed record CreateSaleOrderCommand(ChannelType ChannelType, ReadOnlyMemory<byte> CustomerName,
    IReadOnlyList<SaleLine> Lines, string? ExternalOrderId = null, ChatOrderTarget? Chat = null) : IRequest<SaleOrder>;

public sealed record UpsertProductCommand(Guid? Id, string SKU, string Name, decimal UnitPrice,
    int StockQuantity, int LowStockThreshold, int? ExpectedStockQuantity = null) : IRequest<Product>;

public interface ISalesRepository
{
    Task<Product> UpsertProductAsync(Product product, bool create, int? expectedStockQuantity, CancellationToken ct);
    Task<SaleOrder> CreateOrderAsync(ChannelType channel, ReadOnlyMemory<byte> customerName, string? externalOrderId,
        IReadOnlyList<SaleLine> lines, DateTimeOffset createdAt, CancellationToken ct, ChatOrderTarget? chat = null);
}

public sealed record GetSalesAnalyticsQuery : IRequest<SalesAnalytics>;
public sealed record GetSalesCatalogQuery : IRequest<IReadOnlyList<Product>>;

public sealed record ChannelRevenue(ChannelType ChannelType, decimal Revenue, decimal Percentage);
public sealed record TopProduct(Guid ProductId, string SKU, string Name, long Quantity);

public sealed record SalesAnalytics(decimal Revenue, long OrderCount, long SoldQuantity,
    IReadOnlyList<ChannelRevenue> Channels, IReadOnlyList<TopProduct> TopProducts, IReadOnlyList<Product> Products)
{
    public int CriticalStockCount => Products.Count(product => product.IsCriticalStock);
}

public enum SalesProblem { InvalidProduct, DuplicateSku, ProductMissing, StockChanged, InvalidOrder,
    InsufficientStock, ConflictingOrder, AmountTooLarge, ConversationUnavailable }

public sealed class SalesException(SalesProblem problem) : Exception("The sales operation could not be completed.")
{
    public SalesProblem Problem { get; } = problem;
}

public sealed class SalesRequestHandler(ISalesRepository repository, TimeProvider time, IChannelQueueService? queue = null) :
    IRequestHandler<UpsertProductCommand, Product>, IRequestHandler<CreateSaleOrderCommand, SaleOrder>
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public Task<Product> Handle(UpsertProductCommand request, CancellationToken ct)
    {
        var sku = request.SKU?.Trim().ToUpperInvariant();
        var name = request.Name?.Trim();
        if (string.IsNullOrEmpty(sku) || sku.Length > 64 || string.IsNullOrEmpty(name) || name.Length > 160
            || !SaleMoney.IsValid(request.UnitPrice) || request.StockQuantity < 0 || request.LowStockThreshold < 0
            || request.ExpectedStockQuantity < 0 || request.Id == Guid.Empty)
            throw new SalesException(SalesProblem.InvalidProduct);

        var product = new Product(request.Id ?? Guid.NewGuid(), sku, name, request.UnitPrice,
            request.StockQuantity, request.LowStockThreshold);
        return repository.UpsertProductAsync(product, request.Id is null, request.ExpectedStockQuantity, ct);
    }

    public async Task<SaleOrder> Handle(CreateSaleOrderCommand request, CancellationToken ct)
    {
        var externalOrderId = request.ExternalOrderId?.Trim();
        if (!Enum.IsDefined(request.ChannelType) || externalOrderId?.Length > 128
            || request.Lines is null || request.Lines.Count == 0
            || (request.Chat is { } target && (target.ConversationId == Guid.Empty || target.OperationId == Guid.Empty)))
            throw new SalesException(SalesProblem.InvalidOrder);

        var quantities = new Dictionary<Guid, int>();
        foreach (var line in request.Lines)
        {
            if (line is null || line.ProductId == Guid.Empty || line.Quantity <= 0)
                throw new SalesException(SalesProblem.InvalidOrder);
            var existing = quantities.GetValueOrDefault(line.ProductId);
            if (existing > int.MaxValue - line.Quantity)
                throw new SalesException(SalesProblem.InvalidOrder);
            quantities[line.ProductId] = existing + line.Quantity;
        }
        var lines = quantities.Select(pair => new SaleLine(pair.Key, pair.Value)).ToArray();
        using var customer = NormalizeCustomerName(request.CustomerName.Span);
        var order = await repository.CreateOrderAsync(request.ChannelType, customer.Bytes,
            string.IsNullOrEmpty(externalOrderId) ? null : externalOrderId, lines, time.GetUtcNow(), ct, request.Chat)
            .ConfigureAwait(false);
        if (request.Chat is not null)
            queue?.Wake();
        return order;
    }

    private static SensitiveBuffer NormalizeCustomerName(ReadOnlySpan<byte> value)
    {
        if (value.IsEmpty || value.Length > 800)
            throw new SalesException(SalesProblem.InvalidOrder);

        var characters = new char[value.Length];
        try
        {
            var count = StrictUtf8.GetChars(value, characters);
            var name = ((ReadOnlySpan<char>)characters.AsSpan(0, count)).Trim();
            if (name.IsEmpty || name.Length > 200)
                throw new SalesException(SalesProblem.InvalidOrder);

            var buffer = new byte[StrictUtf8.GetByteCount(name)];
            StrictUtf8.GetBytes(name, buffer);
            return SensitiveBuffer.TakeOwnership(buffer);
        }
        catch (DecoderFallbackException)
        {
            throw new SalesException(SalesProblem.InvalidOrder);
        }
        finally
        {
            Array.Clear(characters);
        }
    }
}
