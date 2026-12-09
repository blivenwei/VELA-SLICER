using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Avalonia.Styling;

namespace Vela.Desktop;

/// <summary>
/// Line height of the app font (owner 12-08): every line of text in <see cref="ShellStyles.SourceFont"/> takes
/// <see cref="ShellStyles.LineHeightRatio"/> x its font size, as HarmonyOS Sans SC gave (Segoe UI alone gives 1.33, a line with Noto Sans SC
/// 1.448), so rows sized for the old font keep their height.
/// <para>Avalonia keeps the baseline at the font's ascent below the line top when LineHeight is smaller than the font's own line, so all
/// of the cut comes off the bottom (descenders and the lower part of Chinese characters would hang out of the line and be clipped by
/// a trimming or clipping parent). The text is therefore drawn moved up (a render offset, layout unchanged) so its baseline lands at
/// <see cref="TargetBaseline"/> em below the line top: Chinese characters (ink 0.88 em above to 0.12 em below the baseline) then sit
/// centred in the line and Latin descenders stay inside it.</para>
/// Text in another font (Consolas, a decal font, ...) keeps its own line height; text that sets its own LineHeight is not moved.
/// </summary>
internal static class AppTextMetrics
{
    /// <summary>Ascent of the line's tallest font (em): Segoe UI 2210 / 2048, Noto Sans SC 1160 / 1000 (hhea).</summary>
    internal const double SegoeAscent = 2210 / 2048.0, NotoAscent = 1.16;
    /// <summary>Where the baseline is drawn, em below the line top.</summary>
    internal const double TargetBaseline = 0.95;

    // The instance, not the name: a view that names "Segoe UI" itself (the first-run guide, an Orca copy) keeps its own lines.
    internal static bool IsAppFont(object? family) => ReferenceEquals(family, ShellStyles.SourceFont);

    /// <summary>True when some character of the text comes from Noto Sans SC (the CJK fallback); text not known yet counts as such.</summary>
    internal static bool UsesNoto(string? text)
    {
        if (text is null) return true;
        foreach (var rune in text.EnumerateRunes())
            if (SymbolFontFallback.Cjk.IsInRange(rune.Value)) return true;
        return false;
    }

    /// <summary>How far the text is drawn up (DIP) for a line of <paramref name="size"/> holding <paramref name="text"/>.</summary>
    internal static double Lift(string? text, double size) => size * ((UsesNoto(text) ? NotoAscent : SegoeAscent) - TargetBaseline);

    internal static void AddStyles(Styles styles)
    {
        static Binding Self(string path) => new(path) { RelativeSource = new RelativeSource(RelativeSourceMode.Self) };
        MultiBinding Height() => new() { Bindings = { Self("FontSize"), Self("FontFamily") }, Converter = HeightConverter.Instance };
        MultiBinding Offset() => new() { Bindings = { Self("Text"), Self("FontSize"), Self("FontFamily"), Self("LineHeight") }, Converter = OffsetConverter.Instance };
        styles.Add(new Style(x => x.Is<TextBlock>()) { Setters = { new Setter(TextBlock.LineHeightProperty, Height()), new Setter(Visual.RenderTransformProperty, Offset()) } });
        styles.Add(new Style(x => x.Is<TextBox>()) { Setters = { new Setter(TextBox.LineHeightProperty, Height()) } });
        styles.Add(new Style(x => x.Is<TextPresenter>()) { Setters = { new Setter(Visual.RenderTransformProperty, Offset()) } });
    }

    private sealed class HeightConverter : IMultiValueConverter
    {
        internal static readonly HeightConverter Instance = new();
        public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture) =>
            values.Count == 2 && values[0] is double size && size > 0 && IsAppFont(values[1]) ? Math.Round(size * ShellStyles.LineHeightRatio, 3) : double.NaN;
    }

    private sealed class OffsetConverter : IMultiValueConverter
    {
        internal static readonly OffsetConverter Instance = new();
        public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture) =>
            values.Count == 4 && values[1] is double size && size > 0 && IsAppFont(values[2]) && values[3] is double line
                && Math.Abs(line - Math.Round(size * ShellStyles.LineHeightRatio, 3)) < 0.01
                ? new TranslateTransform(0, -Math.Round(Lift(values[0] as string, size), 2)) : null;
    }
}
