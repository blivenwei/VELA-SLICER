using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Vela.Application.Device;

namespace Vela.Desktop.Device;

/// <summary>Palette, card frame and text formatting shared by the device page parts.</summary>
internal static class DeviceVisuals
{
    public static readonly IBrush Page = ThemePalette.Brush("#EEF0F0"), CardBackground = ShellStyles.Surface, CardBorder = ThemePalette.Brush("#E2E4E4"),
        TitleStrip = ThemePalette.Brush("#F7F8F8"), Ink = ThemePalette.Brush("#262E30"), Muted = ThemePalette.Brush("#8A8F90"), Accent = ShellStyles.Accent,
        AccentSoft = ShellStyles.AccentSoft, GreenText = ShellStyles.SuccessText, AmberText = ThemePalette.Brush("#9A6700"), RedText = ThemePalette.Brush("#C62828"),
        AmberBackground = ThemePalette.Brush("#FFF4D6"), AmberBorder = ThemePalette.Brush("#E0A100"), Video = Brush.Parse("#1B1D1E"), Track = ThemePalette.Brush("#E6E8E8"),
        Selected = ShellStyles.AccentSoft;

    public static Border Card(string title, Control content, string name, params Control[] tools)
    {
        var strip = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Height = 34 };
        strip.Children.Add(new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, Foreground = Ink, FontSize = 13, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0) });
        var toolbar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        foreach (var tool in tools) toolbar.Children.Add(tool);
        Grid.SetColumn(toolbar, 1); strip.Children.Add(toolbar);
        var head = new Border { Background = TitleStrip, BorderBrush = CardBorder, BorderThickness = new Thickness(0, 0, 0, 1), CornerRadius = new CornerRadius(6, 6, 0, 0), Child = strip };
        DockPanel.SetDock(head, Dock.Top);
        return new Border
        {
            Name = name, Background = CardBackground, BorderBrush = CardBorder, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6),
            ClipToBounds = true, Child = new DockPanel { Children = { head, content } },
        };
    }

    public static Button IconButton(string name, string icon, string tip, double size = 18) => new()
    {
        Name = name, Content = ShellStyles.Icon(icon, size), Padding = new Thickness(5), Background = Brushes.Transparent, BorderThickness = new Thickness(0),
        MinWidth = 0, MinHeight = 0, [ToolTip.TipProperty] = tip, VerticalAlignment = VerticalAlignment.Center,
    };

    public static TextBlock Label(string text, IBrush? brush = null, double size = 12, FontWeight weight = FontWeight.Normal, string? name = null) =>
        new() { Text = text, Foreground = brush ?? Ink, FontSize = size, FontWeight = weight, Name = name, VerticalAlignment = VerticalAlignment.Center };

    public static Color? Rgba(string? hex)
    {
        if (hex is not { Length: 6 or 8 } || !uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value)) return null;
        if (hex.Length == 6) value = value << 8 | 0xFF;
        return Color.FromArgb((byte)(value & 0xFF), (byte)(value >> 24), (byte)(value >> 16 & 0xFF), (byte)(value >> 8 & 0xFF));
    }

    internal static string StateText(PrinterStatusSnapshot? status) => status?.State switch
    {
        null => "—",
        PrintJobState.Standby => LocalText.Get("Idle"),
        PrintJobState.Printing => LocalText.Get("Printing"),
        PrintJobState.Paused => LocalText.Get("Paused"),
        PrintJobState.Complete => LocalText.Get("Print finished"),
        PrintJobState.Cancelled => LocalText.Get("Print cancelled"),
        PrintJobState.Error => LocalText.Get("Printer error"),
        _ => status.RawState ?? "—",
    };

    internal static string HeadLabel(int head) => Format(LocalText.Get("Head {0}"), head + 1);

    internal static string HeaterLabel(string? name) => name == "heater_bed" ? LocalText.Get("Heated bed")
        : PrinterStatusSnapshot.HeadIndexOf(name) is >= 0 and var head ? HeadLabel(head) : name ?? "—";

    internal static string Duration(double seconds)
    {
        var total = (long)Math.Round(Math.Max(0, seconds));
        long hours = total / 3600, minutes = total % 3600 / 60;
        if (hours > 0) return Format(LocalText.Get("{0} h {1} min"), hours, minutes.ToString("00", CultureInfo.InvariantCulture));
        if (minutes > 0) return Format(LocalText.Get("{0} min"), minutes);
        return Format(LocalText.Get("{0} s"), total);
    }

    internal static string Degrees(double? value) => value is { } v ? v.ToString("0", CultureInfo.InvariantCulture) : "—";

    internal static string Bytes(long value) => value >= 1024 * 1024
        ? (value / 1024.0 / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + " MB"
        : (value / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + " KB";

    internal static string Percent(double? fraction) => fraction is { } f ? Math.Round(Math.Clamp(f, 0, 1) * 100).ToString("0", CultureInfo.InvariantCulture) + "%" : "—";

    /// <summary>A speed factor as a percentage, not capped at 100 % (1.25 -> "125%").</summary>
    internal static string SpeedPercent(double? factor) => factor is { } f && double.IsFinite(f) ? Math.Round(Math.Max(0, f) * 100).ToString("0", CultureInfo.InvariantCulture) + "%" : "—";

    internal static string Format(string format, params object[] args) => string.Format(CultureInfo.CurrentCulture, format, args);
}
