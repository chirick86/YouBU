using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace YouBU;

public enum AppTheme { Auto, Light, Dark }

/// <summary>Swaps the colours used by the styles in App.xaml and the window title bars.</summary>
public static class Theme
{
    private static readonly (string Key, string Light, string Dark)[] Colors =
    [
        ("Page", "#F5F7FA", "#16181D"),
        ("Surface", "#FFFFFF", "#1F2229"),
        ("Header", "#F0F3F8", "#282C35"),
        ("Control", "#FFFFFF", "#2A2E37"),
        ("Hover", "#E9EEF7", "#363B47"),
        ("Line", "#D0D6E0", "#404653"),
        ("RowLine", "#EEF1F5", "#2B2F38"),
        ("Text", "#111827", "#E6E9EF"),
        ("Muted", "#5B6472", "#A0A8B6"),
        ("Accent", "#2563EB", "#2F6BEB"),
        ("Selection", "#DBE7FF", "#2A3F6B"),
        ("Track", "#E8EDF5", "#2F3440"),
        ("Fill", "#A9C4FB", "#31549C"),
        ("Thumb", "#C1C8D4", "#505868"),
        ("Good", "#15803D", "#4ADE80"),
        ("Bad", "#B91C1C", "#F88A8A"),
    ];

    private static AppTheme _current;
    private static bool _dark;

    public static void Start()
    {
        Apply(AppTheme.Auto);
        SystemEvents.UserPreferenceChanged += (_, _) =>
            Application.Current?.Dispatcher.BeginInvoke(() => { if (_current == AppTheme.Auto) Apply(AppTheme.Auto); });
    }

    public static void Apply(AppTheme theme)
    {
        _current = theme;
        _dark = theme == AppTheme.Dark || theme == AppTheme.Auto && WindowsUsesDark();
        foreach (var (key, light, dark) in Colors)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(_dark ? dark : light));
            brush.Freeze();
            Application.Current.Resources[key] = brush;
        }
        foreach (Window window in Application.Current.Windows) PaintTitleBar(window);
    }

    /// <summary>Call from a window constructor.</summary>
    public static void Attach(Window window) => window.SourceInitialized += (_, _) => PaintTitleBar(window);

    private static bool WindowsUsesDark() =>
        Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is 0;

    private static void PaintTitleBar(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        var dark = _dark ? 1 : 0;
        if (handle != 0) DwmSetWindowAttribute(handle, 20 /* DWMWA_USE_IMMERSIVE_DARK_MODE */, ref dark, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);
}
