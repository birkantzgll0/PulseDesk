using System.IO;
#if EXTERNAL_SQLCIPHER
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
#endif
using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Omnichannel.Application;
using Omnichannel.Infrastructure;
using Omnichannel.Infrastructure.Windows;

namespace Omnichannel.UI;

public partial class App : System.Windows.Application
{
    private IHost? _host;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
#if EXTERNAL_SQLCIPHER
            InitializeSqlCipher();
#endif
            var builder = Host.CreateApplicationBuilder();
            builder.Logging.ClearProviders();
            var dataPath = Environment.GetEnvironmentVariable("OMNICHANNEL_DATA_DIRECTORY")
                ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Omnichannel");
            builder.Services.AddOmnichannel(new OmnichannelOptions(dataPath, Instagram: ReadInstagramOptions(),
                EnableStoredInstagram: true));
            builder.Services.AddSingleton<ToastNotificationService>();
            builder.Services.AddSingleton<IIncomingMessageSink>(services =>
                services.GetRequiredService<ToastNotificationService>());
            builder.Services.AddSingleton(_ => new ThemeManager(this));
            builder.Services.AddSingleton<MainWindow>();
            _host = builder.Build();
            var theme = _host.Services.GetRequiredService<ThemeManager>();
            try
            {
                var settings = _host.Services.GetRequiredService<ISettingsService>();
                theme.Apply(await settings.ReadThemeAsync());
            }
            catch (LocalStorageException)
            {
                theme.Apply(ThemePreference.System);
            }
            var window = _host.Services.GetRequiredService<MainWindow>();
            theme.Track(window);
            var toasts = _host.Services.GetRequiredService<ToastNotificationService>();
            toasts.Activated += activation =>
            {
                _ = Dispatcher.InvokeAsync(() => window.HandleToastAsync(activation)).Task.Unwrap();
            };
            var notificationsAvailable = toasts.Start();
            MainWindow = window;
            window.Show();
            if (!notificationsAvailable)
                window.Report("Windows bildirimleri başlatılamadı.");

            await _host.StartAsync();
        }
        catch (Exception)
        {
            MessageBox.Show("Uygulama başlatılamadı. Kanal ayarlarını ve yerel depolama erişimini kontrol edin.",
                "Omnichannel", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

#if EXTERNAL_SQLCIPHER
    private static void InitializeSqlCipher()
    {
        var expectedHash = typeof(App).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .SingleOrDefault(attribute => attribute.Key == "SqlCipherNativeSha256")?.Value;
        if (expectedHash is null)
            throw new LocalStorageException();

        var path = Path.Combine(AppContext.BaseDirectory, "sqlcipher.dll");
        using var binary = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (!Convert.ToHexString(SHA256.HashData(binary)).Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
            throw new LocalStorageException();

        var provider = typeof(SQLitePCL.SQLite3Provider_sqlcipher).Assembly;
        var handle = NativeLibrary.Load(path, provider, DllImportSearchPath.System32);
        NativeLibrary.SetDllImportResolver(provider, (name, _, _) => name == "sqlcipher" ? handle : IntPtr.Zero);
        SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_sqlcipher());
        SQLitePCL.raw.FreezeProvider();
    }
#endif

    private static InstagramChannelOptions? ReadInstagramOptions()
    {
        var account = Environment.GetEnvironmentVariable("OMNICHANNEL_INSTAGRAM_ACCOUNT");
        var version = Environment.GetEnvironmentVariable("OMNICHANNEL_INSTAGRAM_VERSION");
        var relay = Environment.GetEnvironmentVariable("OMNICHANNEL_INSTAGRAM_RELAY");
        if (account is null && version is null && relay is null)
            return null;
        if (account is null || version is null || !Uri.TryCreate(relay, UriKind.Absolute, out var endpoint))
            throw new InvalidOperationException("Instagram connection settings are incomplete.");

        return new InstagramChannelOptions(account, version, endpoint);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_host is not null)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                _host.StopAsync(timeout.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                _host.Dispose();
            }
        }
        base.OnExit(e);
    }
}
