using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
namespace Vela.Desktop;

/// <summary>Light / dark colours (as Bambu StateColor::darkModeColorFor): code names the light colour; dark comes from an explicit pair,
/// Bambu's dark table, or the lightness rule. Brushes are shared and mutable, so <see cref="Apply"/> recolours every open window at once.</summary>
internal static class ThemePalette
{
    private static readonly object gate = new();
    private static readonly Dictionary<(uint Light, uint Dark), SolidColorBrush> brushes = [];

    public static bool Dark { get; private set; }

    public static event Action? Changed;

    // Bambu's gDarkColors table.
    private static readonly Dictionary<uint, uint> BambuDark = new()
    {
        [0x00AE42] = 0x21A452, [0x1B8844] = 0x1C8A46, [0x3DCB73] = 0x37B865, [0xFF6F00] = 0xD15B00, [0xD01B1B] = 0xBB2A3A,
        [0x0078D4] = 0x479EF5, [0x262E30] = 0xEFEFF0, [0x2C2C2E] = 0xB3B3B4, [0xE5E7EB] = 0x374151, [0x6B6B6B] = 0x818183,
        [0xACACAC] = 0x54545A, [0xEEEEEE] = 0x4C4C55, [0xE8E8E8] = 0x3E3E45, [0x323A3D] = 0xE5E5E4, [0x909090] = 0x5A5A5A,
        [0xFFFFFF] = 0x2D2D31, [0xF8F8F8] = 0x36363C, [0xF1F1F1] = 0x36363B, [0x3B4446] = 0x2D2D30, [0xCECECE] = 0x54545B,
        [0xDBFDD5] = 0x3B3B40, [0x000000] = 0xFFFFFE, [0xF4F4F4] = 0x36363D, [0xF7F7F7] = 0x333337, [0xDBDBDB] = 0x4A4A51,
        [0xEDFAF2] = 0x283232, [0x323A3C] = 0xE5E5E6, [0x6B6B6A] = 0xB3B3B5, [0x303A3C] = 0xE5E5E5, [0xFEFFFF] = 0x242428,
        [0xA6A9AA] = 0x2D2D29, [0x363636] = 0xB2B3B5, [0xF0F0F1] = 0x404040, [0x9E9E9E] = 0x53545A, [0xD7E8DE] = 0x1F2B27,
        [0x2B3436] = 0x808080, [0xABABAB] = 0xABABAB, [0xD9D9D9] = 0x2D2D32, [0xEBF9F0] = 0x293F34, [0xDBFDE7] = 0x1F3529,
        [0xADADAD] = 0xD2D2D2,
    };

    // Our own pairs, checked before Bambu's table. The brand orange steps down as Bambu's orange does (x0.82 per channel): the light
    // orange is too bright on dark.
    private static readonly Dictionary<uint, uint> OwnDark = new() { [0xFF6B1C] = 0xD15817, [0xFF7A14] = 0xD16410 };

    /// <summary>A brush showing <paramref name="light"/> in light mode and its dark counterpart (<paramref name="dark"/>, else
    /// <see cref="DarkOf"/>) in dark mode; one shared instance per pair.</summary>
    public static IBrush Brush(string light, string? dark = null)
    {
        var l = Parse(light);
        var d = dark is null ? DarkOf(l) : Parse(dark);
        if (!Dispatcher.UIThread.CheckAccess()) return new ImmutableSolidColorBrush(Avalonia.Media.Color.FromUInt32(Dark ? d : l));
        lock (gate)
        {
            if (!brushes.TryGetValue((l, d), out var brush)) brushes[(l, d)] = brush = new SolidColorBrush(Avalonia.Media.Color.FromUInt32(Dark ? d : l));
            return brush;
        }
    }

    public static Color Color(string light, string? dark = null)
    {
        var l = Parse(light);
        return Avalonia.Media.Color.FromUInt32(Dark ? dark is null ? DarkOf(l) : Parse(dark) : l);
    }

    public static void Apply(bool dark)
    {
        Dispatcher.UIThread.VerifyAccess();
        var changed = dark != Dark;
        Dark = dark;
        if (Avalonia.Application.Current is { } app) app.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
        KeyValuePair<(uint Light, uint Dark), SolidColorBrush>[] all;
        lock (gate) all = brushes.ToArray();
        foreach (var (key, brush) in all) brush.Color = Avalonia.Media.Color.FromUInt32(dark ? key.Dark : key.Light);
        if (Avalonia.Application.Current is { } accentApp) accentApp.Resources["ThemeAccentColor"] = Color("#FF6B1C");
        Vela.Rendering.SceneViewport.SetDarkTheme(dark);
        if (!changed) return;
        if (Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            foreach (var window in desktop.Windows)
            {
                TitleBar(window);
                window.InvalidateVisual();
                foreach (var visual in window.GetVisualDescendants()) visual.InvalidateVisual();
            }
        Changed?.Invoke();
    }

    public static void FollowNewWindows() =>
        Window.WindowOpenedEvent.AddClassHandler<Window>((window, _) => { if (Dark) TitleBar(window); });

    /// <summary>The Windows title bar in the theme's colours (DWMWA_USE_IMMERSIVE_DARK_MODE). Windows with their own title bar are not
    /// affected.</summary>
    private static void TitleBar(Window window)
    {
        if (!OperatingSystem.IsWindows() || window.TryGetPlatformHandle() is not { } handle || handle.Handle == IntPtr.Zero) return;
        var on = Dark ? 1 : 0;
        try { _ = DwmSetWindowAttribute(handle.Handle, 20, ref on, sizeof(int)); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
    }

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    internal static void ResetForTests() { if (Dispatcher.UIThread.CheckAccess()) Apply(false); else Dark = false; }

    private static uint Parse(string hex)
    {
        var s = hex.TrimStart('#');
        var v = uint.Parse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return s.Length <= 6 ? 0xFF000000 | v : v;
    }

    /// <summary>The dark colour of an ARGB light colour: Bambu's table, else the lightness rule. Translucent colours stay as they are.</summary>
    internal static uint DarkOf(uint argb)
    {
        if (argb >> 24 != 0xFF) return argb;
        if (OwnDark.TryGetValue(argb & 0xFFFFFF, out var own)) return 0xFF000000 | own;
        if (BambuDark.TryGetValue(argb & 0xFFFFFF, out var mapped)) return 0xFF000000 | mapped;
        double r = (argb >> 16 & 255) / 255.0, g = (argb >> 8 & 255) / 255.0, b = (argb & 255) / 255.0;
        var (h, s, l) = ToHsl(r, g, b);
        if (s < .2 || l > .97) l = Neutral(l);
        else if (l >= .85) { l = .22; s = Math.Min(s, .4); }
        else if (l < .42) l = .64;
        else return argb;
        var (r2, g2, b2) = FromHsl(h, s, l);
        return 0xFF000000 | (uint)Math.Round(r2 * 255) << 16 | (uint)Math.Round(g2 * 255) << 8 | (uint)Math.Round(b2 * 255);
    }

    // Light-mode lightness to dark-mode lightness: white surfaces ~18 %, light borders 25-33 %, mid greys (secondary text) ~60 %,
    // dark text ~90 %.
    private static readonly (double From, double To)[] NeutralSteps =
        [(0, .94), (.15, .89), (.3, .80), (.45, .66), (.55, .58), (.7, .40), (.8, .33), (.88, .29), (.94, .25), (.97, .21), (1, .176)];

    private static double Neutral(double l)
    {
        for (var i = 1; i < NeutralSteps.Length; i++)
            if (l <= NeutralSteps[i].From)
            {
                var (a, b) = (NeutralSteps[i - 1], NeutralSteps[i]);
                return a.To + (b.To - a.To) * (l - a.From) / (b.From - a.From);
            }
        return NeutralSteps[^1].To;
    }

    private static (double H, double S, double L) ToHsl(double r, double g, double b)
    {
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), l = (max + min) / 2, d = max - min;
        if (d < 1e-9) return (0, 0, l);
        var s = l > .5 ? d / (2 - max - min) : d / (max + min);
        var h = max == r ? (g - b) / d + (g < b ? 6 : 0) : max == g ? (b - r) / d + 2 : (r - g) / d + 4;
        return (h / 6, s, l);
    }

    private static (double R, double G, double B) FromHsl(double h, double s, double l)
    {
        if (s < 1e-9) return (l, l, l);
        var q = l < .5 ? l * (1 + s) : l + s - l * s; var p = 2 * l - q;
        static double Hue(double p, double q, double t)
        {
            if (t < 0) t += 1; if (t > 1) t -= 1;
            return t < 1 / 6.0 ? p + (q - p) * 6 * t : t < .5 ? q : t < 2 / 3.0 ? p + (q - p) * (2 / 3.0 - t) * 6 : p;
        }
        return (Hue(p, q, h + 1 / 3.0), Hue(p, q, h), Hue(p, q, h - 1 / 3.0));
    }
}
