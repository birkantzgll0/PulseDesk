using System.Globalization;
using System.Runtime.Versioning;
using System.Text;
using Dapper;
using Microsoft.Data.Sqlite;
using Omnichannel.Application;
using Omnichannel.Domain;

namespace Omnichannel.Infrastructure;

[SupportedOSPlatform("windows")]
internal sealed class ExportService(SqlCipherStore store, TimeProvider time) : IExportService
{
    private static readonly CultureInfo Culture = CultureInfo.GetCultureInfo("tr-TR");
    private static readonly Encoding CsvEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
    private const string Header =
        "KayitTuru;Tarih;Kanal;SKU;Urun;SatilanAdet;SatisTutariTL;GuncelBirimFiyatTL;MevcutStok;KritikEsik;KritikStok";

    public async Task<ExportResult> ExportAsync(string path, DateOnly from, DateOnly through, CancellationToken ct = default)
    {
        if (from > through || through == DateOnly.MaxValue)
            throw new ArgumentException("The report date range is invalid.");
        if (!string.Equals(Path.GetExtension(path), ".csv", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The report must use a CSV extension.");

        var zone = time.LocalTimeZone;
        var fromUtc = UtcStartOfDay(from, zone);
        var untilUtc = UtcStartOfDay(through.AddDays(1), zone);
        var report = await store.RunAsync(connection => LoadRows(connection, fromUtc, untilUtc, zone, ct), ct)
            .ConfigureAwait(false);

        var destination = Path.GetFullPath(path);
        var temporary = Path.Combine(Path.GetDirectoryName(destination)!, $".omnichannel-report-{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                4096, FileOptions.Asynchronous))
            await using (var writer = new StreamWriter(stream, CsvEncoding) { NewLine = "\r\n" })
            {
                await writer.WriteLineAsync(Header.AsMemory(), ct).ConfigureAwait(false);
                foreach (var sale in report.Sales)
                    await writer.WriteLineAsync(SaleRow(sale).AsMemory(), ct).ConfigureAwait(false);
                foreach (var product in report.Products)
                    await writer.WriteLineAsync(StockRow(product).AsMemory(), ct).ConfigureAwait(false);
                await writer.FlushAsync(ct).ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();
            await Task.Run(() => File.Move(temporary, destination, overwrite: true), CancellationToken.None)
                .ConfigureAwait(false);
            return new ExportResult(report.Sales.Length, report.Products.Length);
        }
        finally
        {
            await Task.Run(() => DeleteTemporary(temporary), CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static ReportRows LoadRows(SqliteConnection connection, long fromUtc, long untilUtc,
        TimeZoneInfo zone, CancellationToken ct)
    {
        using var transaction = connection.BeginTransaction(deferred: true);
        var lines = connection.Query<(long CreatedAt, ChannelType Channel, string SKU, string Name, long Quantity, long Price)>("""
            SELECT o.CreatedAt, o.ChannelType, p.SKU, p.Name, i.Quantity, i.UnitPriceMinor
            FROM SaleOrders o JOIN OrderItems i ON i.SaleOrderId = o.Id
            JOIN Products p ON p.Id = i.ProductId
            WHERE o.CreatedAt >= @FromUtc AND o.CreatedAt < @UntilUtc;
            """, new { FromUtc = fromUtc, UntilUtc = untilUtc }, transaction, buffered: false);
        var totals = new Dictionary<SaleKey, SaleTotals>();
        foreach (var line in lines)
        {
            ct.ThrowIfCancellationRequested();
            var local = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(line.CreatedAt), zone);
            var key = new SaleKey(DateOnly.FromDateTime(local.DateTime), line.Channel, line.SKU, line.Name);
            var current = totals.GetValueOrDefault(key);
            totals[key] = new SaleTotals(current.Quantity + line.Quantity,
                current.Revenue + line.Quantity * SaleMoney.FromMinorUnits(line.Price));
        }
        var products = AnalyticsService.ReadProducts(connection, transaction);
        transaction.Commit();

        var sales = totals.Select(pair => new DailySale(pair.Key, pair.Value))
            .OrderBy(sale => sale.Key.Date).ThenBy(sale => sale.Key.Channel)
            .ThenBy(sale => sale.Key.SKU, StringComparer.Ordinal).ToArray();
        return new ReportRows(sales, products);
    }

    private static long UtcStartOfDay(DateOnly date, TimeZoneInfo zone)
    {
        var midnight = date.ToDateTime(TimeOnly.MinValue);
        var utc = TimeZoneInfo.ConvertTimeToUtc(midnight, zone);
        return new DateTimeOffset(utc).ToUnixTimeMilliseconds();
    }

    private static string SaleRow(DailySale sale) => string.Join(';', "SATIS",
        sale.Key.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), sale.Key.Channel.ToString(),
        CsvText(sale.Key.SKU), CsvText(sale.Key.Name), sale.Totals.Quantity.ToString(Culture),
        sale.Totals.Revenue.ToString("0.00", Culture), "", "", "", "");

    private static string StockRow(Product product) => string.Join(';', "STOK", "", "",
        CsvText(product.SKU), CsvText(product.Name), "", "", product.UnitPrice.ToString("0.00", Culture),
        product.StockQuantity.ToString(Culture), product.LowStockThreshold.ToString(Culture),
        product.IsCriticalStock ? "Evet" : "Hayir");

    private static string CsvText(string value)
    {
        var first = 0;
        while (first < value.Length && (char.IsWhiteSpace(value[first]) || value[first] == '\uFEFF'))
            first++;
        if ((value.Length > 0 && value[0] is '\t' or '\r' or '\n')
            || (first < value.Length && value[first] is '=' or '+' or '-' or '@' or '＝' or '＋' or '－' or '＠'))
            value = "'" + value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }

    private static void DeleteTemporary(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Cleanup must preserve the original export result.
        }
    }

    private sealed record SaleKey(DateOnly Date, ChannelType Channel, string SKU, string Name);
    private readonly record struct SaleTotals(long Quantity, decimal Revenue);
    private sealed record DailySale(SaleKey Key, SaleTotals Totals);
    private sealed record ReportRows(DailySale[] Sales, Product[] Products);
}
