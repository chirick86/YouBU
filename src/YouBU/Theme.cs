using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace YouBU;

public enum AppTheme { Auto, Light, Dark }

/// <summary>Supplies the colours used by the styles in App.xaml: neutral ones per theme, the rest from the Windows accent.</summary>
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
        ("Track", "#E8EDF5", "#2F3440"),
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
            Application.Current?.Dispatcher.BeginInvoke(() => Apply(_current)); // The Windows theme or accent may have changed.
    }

    public static void Apply(AppTheme theme)
    {
        _current = theme;
        _dark = theme == AppTheme.Dark || theme == AppTheme.Auto && WindowsUsesDark();
        foreach (var (key, light, dark) in Colors) SetBrush(key, Parse(_dark ? dark : light));

        var page = Parse(_dark ? "#16181D" : "#F5F7FA");
        var accent = Readable(WindowsAccent(), page);
        SetBrush("Accent", accent);
        SetBrush("OnAccent", Contrast(accent, System.Windows.Media.Colors.White) >= 3 ? System.Windows.Media.Colors.White : System.Windows.Media.Colors.Black);
        SetBrush("Selection", Mix(page, accent, _dark ? 0.35 : 0.18));
        SetBrush("Fill", Mix(page, accent, 0.4));
        foreach (Window window in Application.Current.Windows) PaintTitleBar(window);
    }

    /// <summary>Call from a window constructor.</summary>
    public static void Attach(Window window) => window.SourceInitialized += (_, _) => PaintTitleBar(window);

    private static void SetBrush(string key, Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        Application.Current.Resources[key] = brush;
    }

    private static Color Parse(string hex) => (Color)ColorConverter.ConvertFromString(hex);

    /// <summary>The accent chosen in Windows Settings; the registry keeps it as 0xAABBGGRR.</summary>
    private static Color WindowsAccent() =>
        Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\DWM", "AccentColor", null) is int value
            ? Color.FromRgb((byte)value, (byte)(value >> 8), (byte)(value >> 16))
            : Parse("#0078D4");

    /// <summary>Shifts a colour towards black or white only as far as needed to stand out from the background.</summary>
    public static Color Readable(Color color, Color background)
    {
        var target = Luminance(background) > 0.5 ? System.Windows.Media.Colors.Black : System.Windows.Media.Colors.White;
        var result = color;
        for (var share = 0.05; Contrast(result, background) < 3 && share <= 1; share += 0.05) result = Mix(color, target, share);
        return result;
    }

    /// <summary>WCAG contrast ratio, from 1 to 21.</summary>
    public static double Contrast(Color a, Color b)
    {
        var (x, y) = (Luminance(a), Luminance(b));
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    private static double Luminance(Color c)
    {
        static double Linear(byte v) => v / 255.0 is var s && s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        return 0.2126 * Linear(c.R) + 0.7152 * Linear(c.G) + 0.0722 * Linear(c.B);
    }

    private static Color Mix(Color from, Color to, double share)
    {
        byte Part(byte a, byte b) => (byte)Math.Round(a + (b - a) * share);
        return Color.FromRgb(Part(from.R, to.R), Part(from.G, to.G), Part(from.B, to.B));
    }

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
