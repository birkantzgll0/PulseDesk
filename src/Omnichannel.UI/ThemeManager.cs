using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;
using Omnichannel.Application;

namespace Omnichannel.UI;

public sealed class ThemeManager : IDisposable
{
    private const string WindowsThemeKey = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private readonly System.Windows.Application _application;
    private readonly IList<ResourceDictionary> _dictionaries;
    private readonly ResourceDictionary _light;
    private readonly ResourceDictionary _dark;
    private readonly int _themeIndex;
    private bool _usingDark;

    public ThemeManager(System.Windows.Application application)
    {
        _application = application;
        _dictionaries = application.Resources.MergedDictionaries;
        _light = _dictionaries.Single(dictionary =>
            dictionary.Source?.OriginalString.EndsWith("/LightTheme.xaml", StringComparison.Ordinal) == true);
        _dark = new ResourceDictionary { Source = new Uri("/Omnichannel.UI;component/Resources/Themes/DarkTheme.xaml", UriKind.Relative) };
        _themeIndex = _dictionaries.IndexOf(_light);
        SystemEvents.UserPreferenceChanged += OnSystemPreferenceChanged;
    }

    public ThemePreference Preference { get; private set; } = ThemePreference.System;

    public void Apply(ThemePreference preference)
    {
        _application.Dispatcher.VerifyAccess();
        Preference = preference;
        var dark = preference == ThemePreference.Dark || (preference == ThemePreference.System && IsWindowsDark());
        if (_usingDark != dark)
        {
            _dictionaries[_themeIndex] = dark ? _dark : _light;
            _usingDark = dark;
        }

        foreach (Window window in _application.Windows)
            ApplyFrame(window);
    }

    public void Track(Window window) =>
        window.SourceInitialized += (_, _) => ApplyFrame(window);

    private void OnSystemPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        _ = _application.Dispatcher.InvokeAsync(() =>
        {
            if (Preference == ThemePreference.System)
                Apply(Preference);
        });
    }

    private static bool IsWindowsDark()
    {
        try
        {
            return Registry.GetValue(WindowsThemeKey, "AppsUseLightTheme", 1) is 0;
        }
        catch (Exception exception) when (exception is SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    private void ApplyFrame(Window window)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            return;

        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero)
            return;

        const uint systemColor = 0xFFFFFFFF;
        var dark = _usingDark && !SystemParameters.HighContrast;
        _ = DwmSetWindowAttribute(handle, 20, dark ? 1u : 0u, sizeof(uint));
        _ = DwmSetWindowAttribute(handle, 35, dark ? ToColorRef("Surface") : systemColor, sizeof(uint));
        _ = DwmSetWindowAttribute(handle, 36, dark ? ToColorRef("TextPrimary") : systemColor, sizeof(uint));
    }

    private uint ToColorRef(string resource)
    {
        var color = ((SolidColorBrush)_application.FindResource(resource)).Color;
        return (uint)(color.R | color.G << 8 | color.B << 16);
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr handle, uint attribute, in uint value, int size);

    public void Dispose() => SystemEvents.UserPreferenceChanged -= OnSystemPreferenceChanged;
}
