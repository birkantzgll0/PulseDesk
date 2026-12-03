using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using Omnichannel.Application;
using Omnichannel.Domain;

namespace Omnichannel.UI;

public partial class SettingsWindow : Window
{
    private readonly ISettingsService _settings;
    private readonly IChannelQueueService _queue;
    private readonly ThemeManager _themes;
    private readonly CancellationTokenSource _lifetime = new();

    public SettingsWindow(ISettingsService settings, IChannelQueueService queue, ThemeManager themes)
    {
        _settings = settings;
        _queue = queue;
        _themes = themes;
        InitializeComponent();
        ThemeChoices.ItemsSource = new ThemeChoice[]
        {
            new("Açık", ThemePreference.Light),
            new("Koyu", ThemePreference.Dark),
            new("Sistem Varsayılanı", ThemePreference.System)
        };
        ThemeChoices.SelectedValue = themes.Preference;
    }

    private async void LoadSettings(object sender, RoutedEventArgs e)
    {
        try
        {
            var settings = await _settings.ReadInstagramAsync(_lifetime.Token);
            InstagramAccount.Text = settings?.ProfessionalAccountId ?? "";
            GraphVersion.Text = settings?.GraphApiVersion ?? "";
            RelayUrl.Text = settings?.RelayEndpoint.AbsoluteUri ?? "";
            Form.IsEnabled = SaveButton.IsEnabled = true;
        }
        catch (OperationCanceledException)
        {
        }
        catch (LocalStorageException)
        {
            Status.Text = "Şifreli ayar deposu açılamadı.";
        }
    }

    private async void SaveSettings(object sender, RoutedEventArgs e)
    {
        var account = InstagramAccount.Text.Trim();
        var version = GraphVersion.Text.Trim();
        var url = RelayUrl.Text.Trim();
        InstagramSettings? instagram = null;
        if (account.Length > 0 || version.Length > 0 || url.Length > 0)
        {
            if (account.Length == 0 || version.Length == 0 || !Uri.TryCreate(url, UriKind.Absolute, out var relay)
                || relay.Scheme != Uri.UriSchemeHttps)
            {
                Status.Text = "Instagram için hesap kimliği, API sürümü ve HTTPS relay URL’si gerekli.";
                return;
            }
            instagram = new InstagramSettings(account, version, relay);
        }

        Form.IsEnabled = SaveButton.IsEnabled = false;
        try
        {
            using var telegram = ReadPassword(TelegramToken);
            using var relay = ReadPassword(RelaySecret);
            using var access = ReadPassword(InstagramToken);
            using var iban = ReadPassword(BusinessIban);
            var secrets = new Dictionary<ChannelSecret, ReadOnlyMemory<byte>>();
            AddSecret(secrets, ChannelSecret.TelegramBotToken, telegram);
            AddSecret(secrets, ChannelSecret.InstagramRelayToken, relay);
            AddSecret(secrets, ChannelSecret.InstagramAccessToken, access);
            AddSecret(secrets, ChannelSecret.BusinessIban, iban);
            var theme = ThemeChoices.SelectedValue is ThemePreference selected ? selected : _themes.Preference;
            await _settings.SaveAsync(instagram, secrets, theme, _lifetime.Token);
            _themes.Apply(theme);
            TelegramToken.Clear();
            RelaySecret.Clear();
            InstagramToken.Clear();
            BusinessIban.Clear();
            _queue.Wake();
            Status.Text = "Ayarlar kaydedildi. Sonraki kanal çağrısında uygulanacak.";
        }
        catch (OperationCanceledException)
        {
        }
        catch (LocalStorageException)
        {
            Status.Text = "Şifreli ayar deposuna erişilemedi.";
        }
        catch (ArgumentException exception)
        {
            Status.Text = exception.ParamName switch
            {
                "instagram" => "Relay URL’si değiştiğinde yeni hedef için relay secret girin.",
                "channelAccount" => "Farklı bir kanal hesabı için ayrı bir veri klasörü kullanın.",
                "instagramConnection" => "Instagram bağlantı bilgilerini token ile birlikte kaydedin.",
                "secrets" => "Token biçimini ve alan uzunluklarını kontrol edin.",
                _ => "Instagram kimliğini, API sürümünü ve HTTPS URL’sini kontrol edin."
            };
        }
        finally
        {
            Form.IsEnabled = SaveButton.IsEnabled = true;
        }
    }

    private static void AddSecret(Dictionary<ChannelSecret, ReadOnlyMemory<byte>> destination,
        ChannelSecret name, SensitiveBuffer buffer)
    {
        if (!buffer.Bytes.IsEmpty)
            destination.Add(name, buffer.Bytes);
    }

    private static SensitiveBuffer ReadPassword(PasswordBox field)
    {
        using var secret = field.SecurePassword;
        if (secret.Length == 0)
            return SensitiveBuffer.TakeOwnership([]);

        var characters = new char[secret.Length];
        var pointer = Marshal.SecureStringToGlobalAllocUnicode(secret);
        try
        {
            Marshal.Copy(pointer, characters, 0, characters.Length);
            return SensitiveBuffer.TakeOwnership(Encoding.UTF8.GetBytes(characters));
        }
        finally
        {
            Array.Clear(characters);
            Marshal.ZeroFreeGlobalAllocUnicode(pointer);
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        TelegramToken.Clear();
        RelaySecret.Clear();
        InstagramToken.Clear();
        BusinessIban.Clear();
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    private sealed record ThemeChoice(string Label, ThemePreference Value);
}
