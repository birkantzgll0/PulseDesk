using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using MediatR;
using Omnichannel.Application;
using Omnichannel.Domain;

namespace Omnichannel.UI;

public partial class AnalyticsView : Window
{
    private readonly ISender _sender;
    private readonly ThemeManager _themes;
    private readonly IExportService _exports;
    private readonly CancellationTokenSource _lifetime = new();
    private IReadOnlyList<Product> _products = [];
    private ICollectionView? _productView;

    public AnalyticsView(ISender sender, ThemeManager themes, IExportService exports)
    {
        _sender = sender;
        _themes = themes;
        _exports = exports;
        InitializeComponent();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e) => await RefreshAsync();

    private void OnClosed(object? sender, EventArgs e)
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    private async Task RefreshAsync(string? message = null)
    {
        AddProductButton.IsEnabled = AddOrderButton.IsEnabled = EditButton.IsEnabled = false;
        try
        {
            var report = await _sender.Send(new GetSalesAnalyticsQuery(), _lifetime.Token);
            Kpis.ItemsSource = new Metric[]
            {
                new("Toplam ciro", SalesDisplay.Money(report.Revenue)),
                new("Toplam sipariş", SalesDisplay.Number(report.OrderCount)),
                new("Satılan ürün adedi", SalesDisplay.Number(report.SoldQuantity)),
                new("Kritik stok sayısı", SalesDisplay.Number(report.CriticalStockCount))
            };
            Channels.ItemsSource = report.Channels.Select(item => new ChannelMetric(item.ChannelType,
                item.Percentage, "%" + item.Percentage.ToString("0.#", SalesDisplay.Culture),
                SalesDisplay.Money(item.Revenue))).ToArray();
            TopProducts.ItemsSource = report.TopProducts.Select(item =>
                new ProductMetric(item.Name, SalesDisplay.Number(item.Quantity) + " adet")).ToArray();
            NoSales.Visibility = report.TopProducts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            _products = report.Products;
            var view = new ListCollectionView(report.Products.ToArray());
            using (view.DeferRefresh())
            {
                view.Filter = MatchesProduct;
                if (_productView is not null)
                {
                    foreach (var sort in _productView.SortDescriptions)
                        view.SortDescriptions.Add(sort);
                }
            }
            _productView = view;
            StockTable.ItemsSource = view;
            UpdateEmptyProducts();
            AddProductButton.IsEnabled = true;
            AddOrderButton.IsEnabled = _products.Any(product => product.StockQuantity > 0);
            Status.Text = message ?? "";
        }
        catch (OperationCanceledException)
        {
        }
        catch (LocalStorageException)
        {
            Status.Text = "Şifreli satış deposuna erişilemedi.";
        }
    }

    private bool MatchesProduct(object item)
    {
        var product = (Product)item;
        var query = ProductSearch.Text.Trim();
        var nameMatches = SalesDisplay.Culture.CompareInfo.IndexOf(product.Name, query, CompareOptions.IgnoreCase) >= 0;
        return (CriticalOnly.IsChecked != true || product.IsCriticalStock)
            && (query.Length == 0 || nameMatches || product.SKU.Contains(query, StringComparison.OrdinalIgnoreCase));
    }

    private void FilterProducts(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized)
            return;
        SearchHint.Visibility = ProductSearch.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        _productView?.Refresh();
        UpdateEmptyProducts();
    }

    private void UpdateEmptyProducts() => NoProducts.Visibility = _productView?.IsEmpty != false
        ? Visibility.Visible : Visibility.Collapsed;

    private void SelectProduct(object sender, System.Windows.Controls.SelectionChangedEventArgs e) =>
        EditButton.IsEnabled = StockTable.SelectedItem is Product;

    private async void AddProduct(object sender, RoutedEventArgs e) => await EditAsync(null);

    private async void EditProduct(object sender, RoutedEventArgs e)
    {
        if (StockTable.SelectedItem is Product product)
            await EditAsync(product);
    }

    private async Task EditAsync(Product? product)
    {
        var dialog = new ProductEditor(_sender, product) { Owner = this };
        _themes.Track(dialog);
        if (dialog.ShowDialog() == true)
            await RefreshAsync("Ürün kaydedildi.");
    }

    private async void AddOrder(object sender, RoutedEventArgs e)
    {
        var dialog = new SaleOrderEditor(_sender, _products.Where(product => product.StockQuantity > 0).ToArray())
        {
            Owner = this
        };
        _themes.Track(dialog);
        if (dialog.ShowDialog() == true)
            await RefreshAsync("Sipariş kaydedildi ve stok güncellendi.");
    }

    private void OpenExport(object sender, RoutedEventArgs e)
    {
        var dialog = new ReportExportWindow(_exports) { Owner = this };
        _themes.Track(dialog);
        if (dialog.ShowDialog() == true && dialog.Result is { } result)
            Status.Text = $"CSV kaydedildi. Satış satırı: {result.SalesRows}. Stok satırı: {result.StockRows}.";
    }

    private sealed record Metric(string Label, string Value);
    private sealed record ChannelMetric(ChannelType Channel, decimal Percentage, string Share, string Revenue);
    private sealed record ProductMetric(string Name, string QuantityLabel);
}

internal static class SalesDisplay
{
    public static CultureInfo Culture { get; } = CultureInfo.GetCultureInfo("tr-TR");

    public static string Number(long value) => value.ToString("N0", Culture);
    public static string Money(decimal value) => value.ToString("C2", Culture);

    public static string Error(SalesProblem problem) => problem switch
    {
        SalesProblem.InvalidProduct => "SKU, ad, fiyat ve stok değerlerini kontrol edin.",
        SalesProblem.DuplicateSku => "Bu SKU başka bir üründe kullanılıyor.",
        SalesProblem.ProductMissing => "Ürün artık katalogda bulunmuyor.",
        SalesProblem.StockChanged => "Stok güncellendi. Ürünü yeniden açarak güncel stoku görün.",
        SalesProblem.InsufficientStock => "Seçilen ürünlerden birinde yeterli stok yok.",
        SalesProblem.ConflictingOrder => "Bu harici sipariş kimliği aynı kanalda farklı bir siparişte kullanılıyor.",
        SalesProblem.AmountTooLarge => "Sipariş tutarı desteklenen aralığın dışında.",
        SalesProblem.ConversationUnavailable => "Bu sipariş için sohbet artık erişilebilir değil.",
        _ => "Müşteri adını, kanalı ve sipariş kalemlerini kontrol edin."
    };
}
