using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Styling;

namespace Vela.Desktop;

/// <summary>
/// Line height of the app font (owner 12-08): every line of text in <see cref="ShellStyles.SourceFont"/> takes
/// <see cref="ShellStyles.LineHeightRatio"/> x its font size, as HarmonyOS Sans SC gave (Segoe UI alone gives 1.33), so rows sized for the old font keep their height.
/// <para>Avalonia keeps the baseline at the font's ascent below the line top when LineHeight is smaller than the font's own line, so all
/// of the cut comes off the bottom (descenders and the lower part of Chinese characters would hang out of the line and be clipped by
/// the TextBlock itself or a clipping parent). The text is therefore drawn moved up (TextBlock: padding, TextBox: render offset; layout unchanged) so its baseline lands at
/// <see cref="TargetBaseline"/> em below the line top: Chinese characters (ink 0.88 em above to 0.12 em below the baseline) then sit
/// centred in the line and Latin descenders stay inside it.</para>
/// Text in another font (Consolas, a decal font, ...) keeps its own line height; text that sets its own LineHeight is not moved.
/// </summary>
internal static class AppTextMetrics
{
    /// <summary>Ascent of Segoe UI (em, hhea).</summary>
    internal const double SegoeAscent = 2210 / 2048.0;

    private static double? latinAscent;
    /// <summary>Ascent (em) of the app font as Avalonia places its baseline: Segoe UI's on Windows; elsewhere measured from the font
    /// actually used (macOS: the system font, 1980 / 2048; owner 12-15: with Segoe UI's ascent assumed for it every line was drawn
    /// a sixth of its size too high).</summary>
    internal static double LatinAscent => latinAscent ?? (OperatingSystem.IsWindows() ? SegoeAscent
        : (latinAscent = MeasureAscent(ShellStyles.SourceFont)) ?? SegoeAscent);

    internal static double? MeasureAscent(FontFamily family)
    {
        try
        {
            // an unknown family is drawn in the default one
            if (!FontManager.Current.TryGetGlyphTypeface(new Typeface(family), out var glyphs)
                && !FontManager.Current.TryGetGlyphTypeface(new Typeface(FontManager.Current.DefaultFontFamily), out glyphs)) return null;
            var metrics = glyphs.Metrics;
            return metrics.DesignEmHeight > 0 && metrics.Ascent < 0 ? -metrics.Ascent / (double)metrics.DesignEmHeight : null;
        }
        catch (InvalidOperationException) { return null; }   // no font manager yet (before the platform is up)
    }

    private static double? cjkAscent;
    /// <summary>Where Avalonia places the baseline of a line with Chinese text (em below the line top), measured from such a line: the taller of the
    /// app font and the family the Chinese is drawn in (<see cref="SymbolFontFallback"/>). Windows: Segoe UI's (Microsoft YaHei UI and JhengHei UI
    /// have 1.016); macOS: PingFang SC's 1.06. Owner 12-28: with the 1.16 of Noto Sans SC, which the interface is not drawn in, all Chinese
    /// text sat a twelfth of its size too high.</summary>
    internal static double CjkAscent => cjkAscent ?? (cjkAscent = MeasureCjkLine()) ?? LatinAscent;

    private static double? MeasureCjkLine()
    {
        const double size = 100;
        try
        {
            using var layout = new TextLayout("中", new Typeface(ShellStyles.SourceFont), size, null, lineHeight: size * ShellStyles.LineHeightRatio);
            return layout.TextLines[0].Baseline / size;
        }
        catch (InvalidOperationException) { return null; }   // no font manager yet (before the platform is up)
    }

    /// <summary>Where the baseline is drawn, em below the line top: 0.95 centres Chinese characters; a line with Latin text uses 0.915, because
    /// Segoe UI's descenders (g, p, y: 0.22 em) under a 0.95 baseline ended exactly at the line bottom and were clipped (owner 12-10, "Sign out").</summary>
    internal const double TargetBaseline = 0.95, LatinBaseline = 0.915;

    // The instance, not the name: a view that names "Segoe UI" itself (the first-run guide, an Orca copy) keeps its own lines.
    internal static bool IsAppFont(object? family) => ReferenceEquals(family, ShellStyles.SourceFont);

    /// <summary>True when some character of the text is Chinese or Japanese (<see cref="SymbolFontFallback.Cjk"/>); text not known yet counts as such.</summary>
    internal static bool HasCjk(string? text)
    {
        if (text is null) return true;
        foreach (var rune in text.EnumerateRunes())
            if (SymbolFontFallback.Cjk.IsInRange(rune.Value)) return true;
        return false;
    }

    /// <summary>True when the text has a Latin letter (or is not known yet), whose descenders need room under the baseline.</summary>
    internal static bool HasLatin(string? text)
    {
        if (text is null) return true;
        foreach (var c in text)
            if (char.IsAsciiLetter(c) || (c >= (char)0x00C0 && c <= (char)0x024F)) return true;
        return false;
    }

    /// <summary>How far the text is drawn up (DIP) for a line of <paramref name="size"/> holding <paramref name="text"/>.</summary>
    internal static double Lift(string? text, double size) =>
        size * ((HasCjk(text) ? CjkAscent : LatinAscent) - BaselineOf(text));
    private static double BaselineOf(string? text) => HasLatin(text) ? LatinBaseline : TargetBaseline;

    /// <summary>Draws a unit inside a text box on the baseline of the box's text. Both are centred in the box, so the smaller unit would
    /// hang above it.</summary>
    internal static void ShareBaseline(TextBlock unit, TextBox box) => unit.Bind(Visual.RenderTransformProperty, new MultiBinding
    {
        Bindings = { new Binding("Text") { Source = box }, new Binding("FontSize") { Source = box }, new Binding("Text") { Source = unit }, new Binding("FontSize") { Source = unit } },
        Converter = SharedBaselineConverter.Instance
    });

    private sealed class SharedBaselineConverter : IMultiValueConverter
    {
        internal static readonly SharedBaselineConverter Instance = new();
        public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
        {
            if (values is not [var text, double size, var unit, double unitSize]) return null;
            static double BelowCentre(string? text, double size) => size * (BaselineOf(text) - ShellStyles.LineHeightRatio / 2);
            return new TranslateTransform(0, BelowCentre(text as string, size) - BelowCentre(unit as string, unitSize));
        }
    }

    internal static void AddStyles(Styles styles)
    {
        static Binding Self(string path) => new(path) { RelativeSource = new RelativeSource(RelativeSourceMode.Self) };
        MultiBinding Height() => new() { Bindings = { Self("FontSize"), Self("FontFamily") }, Converter = HeightConverter.Instance };
        MultiBinding Offset() => new() { Bindings = { Self("Text"), Self("FontSize"), Self("FontFamily"), Self("LineHeight") }, Converter = OffsetConverter.Instance };
        // A TextBlock clips its glyphs to its own box, and a render offset moves that clip with the text, so a TextBlock is moved with
        // padding instead (top -lift, bottom +lift: same height, text drawn higher inside the box). Owner 12-10: "Sign out" lost its g.
        MultiBinding Pad() => new() { Bindings = { Self("Text"), Self("FontSize"), Self("FontFamily"), Self("LineHeight") }, Converter = PaddingConverter.Instance };
        styles.Add(new Style(x => x.Is<TextBlock>()) { Setters = { new Setter(TextBlock.LineHeightProperty, Height()), new Setter(TextBlock.PaddingProperty, Pad()) } });
        styles.Add(new Style(x => x.Is<TextBox>()) { Setters = { new Setter(TextBox.LineHeightProperty, Height()) } });
        styles.Add(new Style(x => x.Is<TextPresenter>()) { Setters = { new Setter(Visual.RenderTransformProperty, Offset()) } });
    }

    private sealed class HeightConverter : IMultiValueConverter
    {
        internal static readonly HeightConverter Instance = new();
        public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture) =>
            values.Count == 2 && values[0] is double size && size > 0 && IsAppFont(values[1]) ? Math.Round(size * ShellStyles.LineHeightRatio, 3) : double.NaN;
    }

    /// <summary>The lift (DIP) for an app-font line of the old height, or null for text in another font or with its own line height.</summary>
    private static double? LiftOf(IList<object?> values) =>
        values.Count == 4 && values[1] is double size && size > 0 && IsAppFont(values[2]) && values[3] is double line
            && Math.Abs(line - Math.Round(size * ShellStyles.LineHeightRatio, 3)) < 0.01
            ? Math.Round(Lift(values[0] as string, size), 2) : null;

    private sealed class PaddingConverter : IMultiValueConverter
    {
        internal static readonly PaddingConverter Instance = new();
        public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture) =>
            (LiftOf(values) ?? OwnLineLift(values)) is { } lift ? new Thickness(0, -lift, 0, lift) : default(Thickness);
    }

    /// <summary>Descent (em) the ink needs under the baseline: Segoe UI g / p / y about 0.22, Chinese up to 0.145 (Microsoft YaHei UI); a little margin added.</summary>
    internal const double LatinDescent = 0.235, CjkDescent = 0.155;

    /// <summary>A TextBlock in the app font with its own line height shorter than the font's line (e.g. the preview legend's 16 at 13.3):
    /// Avalonia still puts the baseline at the ascent, so descenders fall below the box and the TextBlock clips them (owner 12-12,
    /// "34.14 g"). The text is moved up just enough for the descent to fit; never down.</summary>
    internal static double? OwnLineLift(IList<object?> values)
    {
        if (values.Count != 4 || values[1] is not double size || size <= 0 || !IsAppFont(values[2]) || values[3] is not double line || !(line > 0)) return null;
        var text = values[0] as string;
        var ascent = HasCjk(text) ? CjkAscent : LatinAscent;
        var descent = HasLatin(text) ? LatinDescent : CjkDescent;
        var lift = Math.Round(size * (ascent + descent) - line, 2);
        return lift > 0 ? lift : null;
    }

    private sealed class OffsetConverter : IMultiValueConverter
    {
        internal static readonly OffsetConverter Instance = new();
        public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture) =>
            LiftOf(values) is { } lift ? new TranslateTransform(0, -lift) : null;
    }
}
