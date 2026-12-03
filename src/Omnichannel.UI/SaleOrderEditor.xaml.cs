using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using MediatR;
using Omnichannel.Application;
using Omnichannel.Domain;

namespace Omnichannel.UI;

internal sealed record ConversationSaleContext(ChatOrderTarget Target, ChannelType Channel, string? CustomerName);

public partial class SaleOrderEditor : Window
{
    private readonly ISender _sender;
    private readonly ProductOption[] _products;
    private readonly Dictionary<Guid, DraftLine> _lines = [];
    private readonly ConversationSaleContext? _chat;
    private bool _saving;

    internal SaleOrderEditor(ISender sender, IReadOnlyList<Product> products, ConversationSaleContext? chat = null)
    {
        _sender = sender;
        _chat = chat;
        _products = products.Select(product => new ProductOption(product, product.Name,
            product.SKU + " · " + SalesDisplay.Money(product.UnitPrice)
                + " · " + SalesDisplay.Number(product.StockQuantity) + " stokta")).ToArray();
        InitializeComponent();
        Channels.ItemsSource = Enum.GetValues<ChannelType>().Select(channel => new ChannelChoice(channel.ToString(), channel)).ToArray();
        if (chat is not null)
        {
            Heading.Text = Title = "Hızlı Sipariş Kes";
            SaveButton.Content = "Siparişi Onayla";
            CustomerName.Text = chat.CustomerName ?? "";
            Channels.Visibility = Visibility.Collapsed;
            ConversationChannelBadge.Visibility = Visibility.Visible;
            ConversationChannelLabel.Text = chat.Channel.ToString();
            var instagram = chat.Channel == ChannelType.Instagram;
            ConversationChannelBadge.SetResourceReference(Border.BackgroundProperty, instagram ? "InstagramBadge" : "TelegramBadge");
            ConversationChannelLabel.SetResourceReference(TextBlock.ForegroundProperty, instagram ? "InstagramText" : "TelegramText");
            ConfirmationHint.Visibility = Visibility.Visible;
        }
        else
        {
            Channels.SelectedIndex = 0;
        }
        Products.ItemsSource = _products;
        Total.Text = SalesDisplay.Money(0);
    }

    private void FilterProducts(object sender, TextChangedEventArgs e)
    {
        if (!IsInitialized)
            return;
        var term = Search.Text.Trim();
        var selected = (Products.SelectedItem as ProductOption)?.Product.Id;
        var matching = _products.Where(option => term.Length == 0
            || option.Product.SKU.Contains(term, StringComparison.OrdinalIgnoreCase)
            || SalesDisplay.Culture.CompareInfo.IndexOf(option.Name, term, CompareOptions.IgnoreCase) >= 0).ToArray();
        Products.ItemsSource = matching;
        Products.SelectedItem = matching.FirstOrDefault(option => option.Product.Id == selected);
    }

    private void AddLine(object sender, RoutedEventArgs e)
    {
        if (Products.SelectedItem is not ProductOption option
            || !int.TryParse(Quantity.Text.Trim(), NumberStyles.None, SalesDisplay.Culture, out var quantity) || quantity == 0)
        {
            Status.Text = "Ürün seçin ve pozitif adet girin.";
            return;
        }
        var product = option.Product;
        var existing = _lines.GetValueOrDefault(product.Id)?.Quantity ?? 0;
        if (quantity > product.StockQuantity - existing)
        {
            Status.Text = "Bu ürün için yeterli stok yok.";
            return;
        }

        _lines[product.Id] = new DraftLine(product, existing + quantity);
        RefreshLines();
    }

    private void RemoveLine(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).DataContext is DraftLine line)
        {
            _lines.Remove(line.Product.Id);
            RefreshLines();
        }
    }

    private void RefreshLines()
    {
        Lines.ItemsSource = _lines.Values.ToArray();
        NoLines.Visibility = _lines.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        decimal total;
        try
        {
            total = _lines.Values.Sum(line => line.Quantity * line.Product.UnitPrice);
        }
        catch (OverflowException)
        {
            total = decimal.MaxValue;
        }
        var valid = SaleMoney.IsValid(total);
        SaveButton.IsEnabled = _lines.Count > 0 && valid;
        Total.Text = valid ? SalesDisplay.Money(total) : "";
        Status.Text = valid ? "" : SalesDisplay.Error(SalesProblem.AmountTooLarge);
    }

    private async void SaveOrder(object sender, RoutedEventArgs e)
    {
        var channel = _chat?.Channel ?? (Channels.SelectedValue as ChannelType?);
        if (_saving || _lines.Count == 0 || channel is null)
            return;

        var lines = _lines.Values.Select(line => new SaleLine(line.Product.Id, line.Quantity)).ToArray();
        var saved = false;
        _saving = true;
        ContentPanel.IsEnabled = SaveButton.IsEnabled = false;
        try
        {
            using var customer = SensitiveBuffer.TakeOwnership(Encoding.UTF8.GetBytes(CustomerName.Text));
            using var order = await _sender.Send(new CreateSaleOrderCommand(channel.Value, customer.Bytes, lines,
                ExternalId.Text, _chat?.Target));
            CustomerName.Clear();
            saved = true;
        }
        catch (SalesException error)
        {
            Status.Text = SalesDisplay.Error(error.Problem);
        }
        catch (LocalStorageException)
        {
            Status.Text = "Sipariş şifreli depoya kaydedilemedi.";
        }
        finally
        {
            _saving = false;
            ContentPanel.IsEnabled = SaveButton.IsEnabled = true;
        }
        if (saved)
            DialogResult = true;
    }

    private void PreventCloseWhileSaving(object? sender, CancelEventArgs e) => e.Cancel = _saving;

    private sealed record ChannelChoice(string Label, ChannelType Channel);
    private sealed record ProductOption(Product Product, string Name, string Detail);
    private sealed record DraftLine(Product Product, int Quantity)
    {
        public string Name => Product.Name;
        public string Detail => SalesDisplay.Number(Quantity) + " adet · " + SalesDisplay.Money(Quantity * Product.UnitPrice);
    }
}
