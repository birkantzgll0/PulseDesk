using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Shapes;
using MediatR;
using Omnichannel.Application;
using Omnichannel.Domain;
using Omnichannel.Infrastructure.Windows;

namespace Omnichannel.UI;

public partial class MainWindow : Window
{
    private readonly ISender _sender;
    private readonly IUnifiedInboxService _inbox;
    private readonly ICustomerNotesRepository _notes;
    private readonly ISecurityVaultService _vault;
    private readonly ISettingsService _settings;
    private readonly IChannelQueueService _queue;
    private readonly IConnectionStatusService _connection;
    private readonly ThemeManager _themes;
    private readonly IExportService _exports;
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _observation;
    private IReadOnlyList<ChatRow> _rows = [];
    private ChatRow? _active;
    private Guid? _openFromToast;
    private bool _ready;
    private bool _closing;
    private bool _selecting;
    private long _threadVersion;

    public MainWindow(ISender sender, IUnifiedInboxService inbox, ICustomerNotesRepository notes,
        ISecurityVaultService vault, ISettingsService settings, IChannelQueueService queue,
        IConnectionStatusService connection, ThemeManager themes, IExportService exports)
    {
        _sender = sender;
        _inbox = inbox;
        _notes = notes;
        _vault = vault;
        _settings = settings;
        _queue = queue;
        _connection = connection;
        _themes = themes;
        _exports = exports;
        InitializeComponent();
        Filters.DisplayMemberPath = nameof(FilterItem.Label);
        Filters.ItemsSource = new FilterItem[]
        {
            new("Tümü", InboxView.All), new("Instagram", InboxView.Instagram), new("Telegram", InboxView.Telegram),
            new("Okunmamış", InboxView.Unread), new("İşaretli", InboxView.Flagged),
            new("Yanıt Bekliyor", InboxView.AwaitingReply)
        };
        Filters.SelectedIndex = 0;
        RefreshConnectionStatus();
    }

    internal void Report(string status) => StatusLine.Text = status;

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_ready)
            return;

        _ready = true;
        _connection.Changed += OnConnectionChanged;
        RefreshConnectionStatus();
        var token = _lifetime.Token;
        await RunAsync(() => LoadTemplatesAsync(token));
        if (!token.IsCancellationRequested)
            StartInbox();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _closing = true;
        _connection.Changed -= OnConnectionChanged;
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    private void FilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_ready)
            StartInbox();
    }

    private void StartInbox()
    {
        _observation?.Cancel();
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _observation = cancellation;
        var item = Filters.SelectedItem as FilterItem;
        _ = ObserveAsync(InboxFilter.ForView(item?.View ?? InboxView.All, 1000), cancellation);
    }

    private async Task ObserveAsync(InboxFilter filter, CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        try
        {
            await foreach (var snapshot in _inbox.ObserveAsync(filter, token))
            {
                using (snapshot)
                {
                    token.ThrowIfCancellationRequested();
                    _rows = snapshot.Conversations.Select(ChatRow.From).ToArray();
                }
                if (StatusLine.Text == "Yerel depo hazırlanıyor")
                    Report("Yerel depo hazır.");
                await ShowVisibleChatsAsync(token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (LocalStorageException)
        {
            Report("Şifreli depoya erişilemedi.");
        }
        finally
        {
            if (ReferenceEquals(_observation, cancellation))
                _observation = null;
            cancellation.Dispose();
        }
    }

    private async void SearchChanged(object sender, TextChangedEventArgs e)
    {
        if (!_ready)
            return;
        SearchHint.Visibility = string.IsNullOrEmpty(SearchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        await RunAsync(() => ShowVisibleChatsAsync(_lifetime.Token));
    }

    private async Task ShowVisibleChatsAsync(CancellationToken token)
    {
        var term = SearchBox.Text.Trim();
        var visible = _rows.Where(row => term.Length == 0
            || row.Name.Contains(term, StringComparison.CurrentCultureIgnoreCase)
            || row.ExternalId.Contains(term, StringComparison.OrdinalIgnoreCase)).ToArray();
        var selectedId = _openFromToast ?? _active?.Id;

        _selecting = true;
        try
        {
            Chats.ItemsSource = visible;
            Chats.SelectedItem = visible.FirstOrDefault(row => row.Id == selectedId);
            ChatCount.Text = visible.Length.ToString();
            NoChats.Visibility = visible.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        finally
        {
            _selecting = false;
        }

        var selected = Chats.SelectedItem as ChatRow;
        if (selected is not null && selected.Id == _openFromToast)
        {
            _openFromToast = null;
            Chats.ScrollIntoView(selected);
        }
        await ShowChatAsync(selected, token);
    }

    private async void ChatChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_selecting && _ready)
            await RunAsync(() => ShowChatAsync(Chats.SelectedItem as ChatRow, _lifetime.Token));
    }

    private async Task ShowChatAsync(ChatRow? row, CancellationToken token)
    {
        var changed = _active?.Id != row?.Id;
        _active = row;
        var version = ++_threadVersion;
        ChatActions.IsEnabled = ComposePanel.IsEnabled = CustomerPanel.IsEnabled = row is not null;
        NoThread.Visibility = row is null ? Visibility.Visible : Visibility.Collapsed;
        ThreadTitle.Text = row?.Name ?? "Sohbet";
        FlagButton.Content = row?.Flagged == true ? "İşareti kaldır" : "İşaretle";
        DetailChannel.Text = row?.Channel.ToString() ?? "";
        DetailBadge.DataContext = row;
        DetailBadge.Visibility = row is null ? Visibility.Collapsed : Visibility.Visible;
        DetailId.Text = row?.ExternalId ?? "";
        if (changed)
        {
            CustomerNotes.Clear();
            SaveNotesButton.IsEnabled = false;
            CustomerNotes.IsEnabled = false;
            Messages.ItemsSource = null;
            Composer.Clear();
        }
        if (row is null)
            return;

        if (changed)
        {
            using var note = await _notes.ReadAsync(row.Id, _lifetime.Token);
            if (_active?.Id == row.Id && !CustomerNotes.IsEnabled)
            {
                CustomerNotes.Text = note is null ? "" : Encoding.UTF8.GetString(note.Bytes.Span);
                SaveNotesButton.IsEnabled = CustomerNotes.IsEnabled = true;
            }
        }

        var messages = await _sender.Send(new GetMessages(row.Id, 250), token);
        try
        {
            if (version != _threadVersion)
                return;
            var atBottom = ThreadScroll.ScrollableHeight - ThreadScroll.VerticalOffset < 24;
            Messages.ItemsSource = messages.Reverse().Select(message => MessageRow.From(message, row.Channel)).ToArray();
            if (changed || atBottom)
                ThreadScroll.ScrollToEnd();
        }
        finally
        {
            foreach (var message in messages)
                message.Dispose();
        }
    }

    private async void SendMessage(object sender, RoutedEventArgs e)
    {
        if (_active is not { } row || string.IsNullOrWhiteSpace(Composer.Text))
            return;
        var draft = Composer.Text;
        if (TemplateEngine.HasUnresolvedVariables(draft))
        {
            Report("Göndermeden önce boş şablon alanlarını doldurun.");
            return;
        }

        var button = (Button)sender;
        button.IsEnabled = false;
        try
        {
            await RunAsync(async () =>
            {
                await QueueAsync(row.Id, draft);
                if (_active?.Id == row.Id && Composer.Text == draft)
                    Composer.Clear();
                ThreadScroll.ScrollToEnd();
            });
        }
        finally
        {
            button.IsEnabled = true;
        }
    }

    private void ComposerTextChanged(object sender, TextChangedEventArgs e)
    {
        if (Composer is not null && Composer.Text.Length == 0 && !Composer.IsUndoEnabled)
            Composer.IsUndoEnabled = true;
    }

    private async Task QueueAsync(Guid id, string text)
    {
        using var payload = SensitiveBuffer.TakeOwnership(Encoding.UTF8.GetBytes(text));
        await _sender.Send(new QueueMessage(id, payload.Bytes), _lifetime.Token);
        Report("Mesaj gönderim kuyruğuna alındı.");
    }

    internal async Task HandleToastAsync(ToastActivation activation)
    {
        if (activation.IsReply && !string.IsNullOrWhiteSpace(activation.Reply))
        {
            await RunAsync(() => QueueAsync(activation.ConversationId, activation.Reply));
            return;
        }

        _openFromToast = activation.ConversationId;
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
        Filters.SelectedIndex = 0;
        SearchBox.Clear();
        if (_ready)
            await RunAsync(() => ShowVisibleChatsAsync(_lifetime.Token));
    }

    private async void SaveNotes(object sender, RoutedEventArgs e)
    {
        if (_active is not { } row)
            return;
        var draft = CustomerNotes.Text;
        await RunAsync(async () =>
        {
            using var content = SensitiveBuffer.TakeOwnership(Encoding.UTF8.GetBytes(draft));
            await _notes.SaveAsync(row.Id, content.Bytes, _lifetime.Token);
            Report("Müşteri notu kaydedildi.");
        });
    }

    private async void ToggleFlag(object sender, RoutedEventArgs e)
    {
        if (_active is { } row)
            await RunAsync(() => _sender.Send(new UpdateConversation(row.Id, !row.Flagged), _lifetime.Token));
    }

    private async void MarkRead(object sender, RoutedEventArgs e)
    {
        if (_active is { } row)
            await RunAsync(() => _sender.Send(new UpdateConversation(row.Id, MarkRead: true), _lifetime.Token));
    }

    private async void RetryMessage(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).DataContext is not MessageRow row)
            return;
        var confirmation = MessageBox.Show(this, "Önceki teslim belirsizse yeniden gönderim ikinci bir mesaj oluşturabilir. Devam edilsin mi?",
            "Mesajı tekrar gönder", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirmation == MessageBoxResult.Yes)
            await RunAsync(() => _sender.Send(new RetryFailedMessage(row.Id), _lifetime.Token));
    }

    private async void OpenTemplates(object sender, RoutedEventArgs e)
    {
        var window = new TemplatesWindow(_sender) { Owner = this };
        _themes.Track(window);
        window.ShowDialog();
        await RunAsync(() => LoadTemplatesAsync(_lifetime.Token));
    }

    private void OpenSettings(object sender, RoutedEventArgs e)
    {
        var window = new SettingsWindow(_settings, _queue, _themes) { Owner = this };
        _themes.Track(window);
        window.ShowDialog();
    }

    private void OpenAnalytics(object sender, RoutedEventArgs e)
    {
        var window = new AnalyticsView(_sender, _themes, _exports) { Owner = this };
        _themes.Track(window);
        window.ShowDialog();
    }

    private async void OpenQuickOrder(object sender, RoutedEventArgs e)
    {
        if (_active is not { } active)
            return;

        QuickOrderButton.IsEnabled = false;
        try
        {
            await RunAsync(async () =>
            {
                var catalog = await _sender.Send(new GetSalesCatalogQuery(), _lifetime.Token);
                if (_active?.Id != active.Id)
                    return;

                var available = catalog.Where(product => product.StockQuantity > 0).ToArray();
                if (available.Length == 0)
                {
                    Report("Sipariş için stokta ürün yok. Analiz ve Satış bölümünden ürün ekleyin.");
                    return;
                }

                var context = new ConversationSaleContext(new ChatOrderTarget(active.Id, Guid.NewGuid()),
                    active.Channel, active.CustomerName);
                var window = new SaleOrderEditor(_sender, available, context) { Owner = this };
                _themes.Track(window);
                if (window.ShowDialog() == true)
                {
                    Report("Sipariş kaydedildi. Sipariş onayı gönderim kuyruğuna alındı.");
                    if (_active?.Id == active.Id)
                        ThreadScroll.ScrollToEnd();
                }
            });
        }
        finally
        {
            QuickOrderButton.IsEnabled = true;
        }
    }

    private void OnConnectionChanged(object? sender, EventArgs e) =>
        _ = Dispatcher.InvokeAsync(RefreshConnectionStatus);

    private void RefreshConnectionStatus()
    {
        if (_closing)
            return;

        var state = _connection.Snapshot;
        var verified = state.Telegram == ChannelConnectionState.Reachable
            || state.Instagram == ChannelConnectionState.Reachable;
        var unavailable = state.Telegram == ChannelConnectionState.Unavailable
            || state.Instagram == ChannelConnectionState.Unavailable;
        var (label, dot) = !state.NetworkAvailable ? ("Offline", "StatusOffline")
            : state.IsSyncing ? ("Syncing", "StatusSyncing")
            : unavailable && !verified ? ("Offline", "StatusOffline")
            : ("Online", "StatusOnline");
        ConnectionLabel.Text = label;
        ConnectionDot.SetResourceReference(Shape.FillProperty, dot);
        ChannelHealth.Text = state.NetworkAvailable
            ? $"Telegram: {ChannelLabel(state.Telegram)} · Instagram: {ChannelLabel(state.Instagram)}"
            : "Ağ bağlantısı yok";
        ConnectionPanel.ToolTip = state.NetworkAvailable
            ? "Ağ etkin. Kanal durumları son gelen mesaj sorgusuna göre güncellenir."
            : "Ağ bağlantısı yok. Giden mesajlar yerel kuyrukta bekler.";
    }

    private static string ChannelLabel(ChannelConnectionState state) => state switch
    {
        ChannelConnectionState.Reachable => "Bağlı",
        ChannelConnectionState.NotConfigured => "Ayar gerekli",
        ChannelConnectionState.Unavailable => "Erişilemiyor",
        _ => "Bekleniyor"
    };

    private async Task LoadTemplatesAsync(CancellationToken token)
    {
        var templates = await _sender.Send(new GetQuickTemplates(), token);
        try
        {
            QuickReplies.ItemsSource = templates.Select(template => new TemplateItem(template.Id, template.Title)).ToArray();
        }
        finally
        {
            foreach (var template in templates)
                template.Dispose();
        }
    }

    private async void InsertTemplate(object sender, RoutedEventArgs e)
    {
        if (_active is not { } row || ((Button)sender).DataContext is not TemplateItem item)
            return;

        await RunAsync(async () =>
        {
            var templates = await _sender.Send(new GetQuickTemplates(), _lifetime.Token);
            try
            {
                var template = templates.FirstOrDefault(value => value.Id == item.Id);
                if (template is null)
                    return;
                var templateText = Encoding.UTF8.GetString(template.Content.Bytes.Span);
                using var iban = templateText.Contains("{IBAN}", StringComparison.Ordinal)
                    ? await _vault.ReadAsync(ChannelSecret.BusinessIban, _lifetime.Token) : null;
                if (_active?.Id != row.Id)
                    return;
                if (iban is not null)
                    Composer.IsUndoEnabled = false;
                var text = TemplateEngine.Expand(templateText, row.CustomerName,
                    DateTimeOffset.Now, iban is null ? null : Encoding.UTF8.GetString(iban.Bytes.Span));
                Composer.SelectedText = text;
                Composer.CaretIndex = Composer.SelectionStart + Composer.SelectionLength;
                Composer.SelectionLength = 0;
                Composer.Focus();
                if (TemplateEngine.HasUnresolvedVariables(text))
                    Report("Eksik şablon alanlarını düzenleyin. IBAN, Ayarlar bölümünden kaydedilebilir.");
            }
            finally
            {
                foreach (var template in templates)
                    template.Dispose();
            }
        });
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (_closing)
            return;
        try
        {
            await action();
        }
        catch (OperationCanceledException)
        {
        }
        catch (LocalStorageException)
        {
            Report("İşlem tamamlanamadı. Şifreli depoya erişilemedi.");
        }
        catch (ArgumentException)
        {
            Report("İşlem tamamlanamadı. Girdi uzunluğunu kontrol edin.");
        }
        catch (InvalidOperationException)
        {
            Report("İşlem tamamlanamadı. Sohbet artık erişilebilir olmayabilir.");
        }
    }

    private sealed record FilterItem(string Label, InboxView View);
    private sealed record TemplateItem(Guid Id, string Title);

    private sealed record ChatRow(Guid Id, string Name, string? CustomerName, string ExternalId, ChannelType Channel,
        string Date, string Indicators, bool Flagged)
    {
        public static ChatRow From(ChatConversation conversation)
        {
            var username = Encoding.UTF8.GetString(conversation.Username.Bytes.Span);
            var indicators = (conversation.IsUnread, conversation.IsFlagged) switch
            {
                (true, true) => "Yeni · İşaretli",
                (true, false) => "Yeni",
                (false, true) => "İşaretli",
                _ => ""
            };
            return new ChatRow(conversation.Id, string.IsNullOrWhiteSpace(username) ? conversation.ExternalUserId : username,
                username, conversation.ExternalUserId, conversation.Channel,
                conversation.LastMessageTimestamp.LocalDateTime.ToString("dd MMM HH:mm"), indicators, conversation.IsFlagged);
        }

    }

    private sealed record MessageRow(Guid Id, string Content, ChannelType Channel, bool Outgoing,
        string Detail, Visibility RetryVisibility)
    {
        public static MessageRow From(ChatMessage message, ChannelType channel)
        {
            var outgoing = message.MessageStatus is MessageStatus.Pending or MessageStatus.Sent or MessageStatus.Failed;
            var content = Encoding.UTF8.GetString(message.Content.Bytes.Span);
            if (content.Length == 0)
                content = message.ChannelMessageType switch
                {
                    ChannelMessageType.Photo => "Fotoğraf",
                    ChannelMessageType.Video => "Video",
                    ChannelMessageType.Audio => "Ses",
                    ChannelMessageType.Document => "Belge",
                    _ => "Kanal eki"
                };

            var status = message.MessageStatus switch
            {
                MessageStatus.Pending => "Kuyrukta",
                MessageStatus.Sent => "Gönderildi",
                MessageStatus.Failed => "Gönderilemedi",
                _ => null
            };
            var time = message.Timestamp.LocalDateTime.ToString("dd MMM HH:mm");
            return new MessageRow(message.Id, content, channel, outgoing, status is null ? time : time + " · " + status,
                message.MessageStatus == MessageStatus.Failed ? Visibility.Visible : Visibility.Collapsed);
        }
    }
}
