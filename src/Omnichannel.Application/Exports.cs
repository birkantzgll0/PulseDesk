namespace Omnichannel.Application;

public sealed record ExportResult(int SalesRows, int StockRows);

public interface IExportService
{
    Task<ExportResult> ExportAsync(string path, DateOnly from, DateOnly through, CancellationToken ct = default);
}
