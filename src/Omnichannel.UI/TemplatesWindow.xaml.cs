using System.Text;
using System.Windows;
using System.Windows.Controls;
using MediatR;
using Omnichannel.Application;
using Omnichannel.Domain;

namespace Omnichannel.UI;

public partial class TemplatesWindow : Window
{
    private readonly ISender _sender;
    private readonly CancellationTokenSource _lifetime = new();
    private Guid? _id;

    public TemplatesWindow(ISender sender)
    {
        _sender = sender;
        InitializeComponent();
    }

    private async void LoadTemplates(object sender, RoutedEventArgs e) => await RunAsync(() => ReloadAsync(null));

    private void CloseTemplates(object? sender, EventArgs e)
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    private async Task ReloadAsync(Guid? id)
    {
        var templates = await _sender.Send(new GetQuickTemplates(), _lifetime.Token);
        try
        {
            var entries = templates.Select(template => new Entry(template.Id, template.Title, template.Category,
                Encoding.UTF8.GetString(template.Content.Bytes.Span))).ToArray();
            List.ItemsSource = entries;
            List.SelectedItem = entries.FirstOrDefault(entry => entry.Id == id);
        }
        finally
        {
            foreach (var template in templates)
                template.Dispose();
        }
    }

    private void SelectTemplate(object sender, SelectionChangedEventArgs e)
    {
        var entry = List.SelectedItem as Entry;
        _id = entry?.Id;
        TitleInput.Text = entry?.Title ?? "";
        CategoryInput.Text = entry?.Category ?? "";
        BodyInput.Text = entry?.Body ?? "";
        DeleteButton.IsEnabled = entry is not null;
    }

    private void NewTemplate(object sender, RoutedEventArgs e)
    {
        List.SelectedIndex = -1;
        TitleInput.Clear();
        CategoryInput.Clear();
        BodyInput.Clear();
        TitleInput.Focus();
    }

    private void AddVariable(object sender, RoutedEventArgs e)
    {
        BodyInput.SelectedText = "{" + ((Button)sender).Tag + "}";
        BodyInput.CaretIndex = BodyInput.SelectionStart + BodyInput.SelectionLength;
        BodyInput.SelectionLength = 0;
        BodyInput.Focus();
    }

    private async void SaveTemplate(object sender, RoutedEventArgs e)
    {
        var title = TitleInput.Text.Trim();
        if (title.Length == 0 || string.IsNullOrWhiteSpace(BodyInput.Text))
        {
            Status.Text = "Başlık ve mesaj metni gerekli.";
            return;
        }

        var id = _id ?? Guid.NewGuid();
        await RunAsync(async () =>
        {
            using var template = new QuickTemplate(id, title,
                SensitiveBuffer.TakeOwnership(Encoding.UTF8.GetBytes(BodyInput.Text)), CategoryInput.Text.Trim());
            await _sender.Send(new SaveQuickTemplate(template), _lifetime.Token);
            await ReloadAsync(id);
            Status.Text = "Şablon kaydedildi.";
        });
    }

    private async void DeleteTemplate(object sender, RoutedEventArgs e)
    {
        if (_id is not { } id || MessageBox.Show(this, "Seçili şablon silinsin mi?", "Şablonu sil",
            MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        await RunAsync(async () =>
        {
            await _sender.Send(new DeleteQuickTemplate(id), _lifetime.Token);
            await ReloadAsync(null);
            Status.Text = "Şablon silindi.";
        });
    }

    private async Task RunAsync(Func<Task> action)
    {
        SaveButton.IsEnabled = DeleteButton.IsEnabled = false;
        try
        {
            await action();
        }
        catch (OperationCanceledException)
        {
        }
        catch (LocalStorageException)
        {
            Status.Text = "Şifreli şablon deposuna erişilemedi.";
        }
        finally
        {
            SaveButton.IsEnabled = true;
            DeleteButton.IsEnabled = _id is not null;
        }
    }

    private sealed record Entry(Guid Id, string Title, string Category, string Body);
}
