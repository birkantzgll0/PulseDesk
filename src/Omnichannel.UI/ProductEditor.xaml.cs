using System.ComponentModel;
using System.Globalization;
using System.Windows;
using MediatR;
using Omnichannel.Application;
using Omnichannel.Domain;

namespace Omnichannel.UI;

public partial class ProductEditor : Window
{
    private readonly ISender _sender;
    private readonly Product? _product;
    private bool _saving;

    public ProductEditor(ISender sender, Product? product)
    {
        _sender = sender;
        _product = product;
        InitializeComponent();
        Heading.Text = Title = product is null ? "Ürün ekle" : "Ürünü düzenle";
        Sku.Text = product?.SKU ?? "";
        ProductName.Text = product?.Name ?? "";
        Price.Text = product?.UnitPrice.ToString("0.00", SalesDisplay.Culture) ?? "0,00";
        Stock.Text = (product?.StockQuantity ?? 0).ToString(SalesDisplay.Culture);
        Threshold.Text = (product?.LowStockThreshold ?? 0).ToString(SalesDisplay.Culture);
    }

    private async void SaveProduct(object sender, RoutedEventArgs e)
    {
        if (_saving)
            return;
        if (!decimal.TryParse(Price.Text.Trim(), NumberStyles.AllowDecimalPoint, SalesDisplay.Culture, out var price)
            || !int.TryParse(Stock.Text.Trim(), NumberStyles.None, SalesDisplay.Culture, out var stock)
            || !int.TryParse(Threshold.Text.Trim(), NumberStyles.None, SalesDisplay.Culture, out var threshold))
        {
            Status.Text = "Stok ve eşik için tam sayı, fiyat için 0,00 biçimini kullanın.";
            return;
        }

        var saved = false;
        _saving = true;
        SaveButton.IsEnabled = false;
        try
        {
            await _sender.Send(new UpsertProductCommand(_product?.Id, Sku.Text, ProductName.Text,
                price, stock, threshold, _product?.StockQuantity));
            saved = true;
        }
        catch (SalesException error)
        {
            Status.Text = SalesDisplay.Error(error.Problem);
        }
        catch (LocalStorageException)
        {
            Status.Text = "Ürün şifreli depoya kaydedilemedi.";
        }
        finally
        {
            _saving = false;
            SaveButton.IsEnabled = true;
        }
        if (saved)
            DialogResult = true;
    }

    private void PreventCloseWhileSaving(object? sender, CancelEventArgs e) => e.Cancel = _saving;
}
