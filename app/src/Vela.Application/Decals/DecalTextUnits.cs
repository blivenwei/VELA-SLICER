using Vela.Contracts;
namespace Vela.Application.Decals;

/// <summary>Vertical metrics of a font as the engine lays text out: <see cref="LineHeight"/> = hhea ascender − descender + lineGap,
/// in font units.</summary>
public readonly record struct DecalFontMetrics(int UnitsPerEm, int LineHeight)
{
    public bool Usable => UnitsPerEm > 0 && LineHeight > 0;
}

/// <summary>The panel's units for the text layout gaps: character spacing in mm and line spacing in % of the line height. The
/// engine's charGap / lineGap stay integer font units; these only convert for display and back from what the user typed.</summary>
public static class DecalTextUnits
{
    public const int MmDecimals = 2;
    public const int PercentDecimals = 1;

    /// <summary>mm = charGap × size / unitsPerEm, rounded half away from zero to two decimals.</summary>
    public static double GapToMm(int charGap, double size, DecalFontMetrics m) =>
        Math.Round(charGap * size / m.UnitsPerEm, MmDecimals, MidpointRounding.AwayFromZero);

    /// <summary>charGap = round(mm × unitsPerEm / size), kept within the engine's range.</summary>
    public static int MmToGap(double mm, double size, DecalFontMetrics m) =>
        Clamp(Math.Round(mm * m.UnitsPerEm / size, MidpointRounding.AwayFromZero));

    /// <summary>% = (line height + lineGap) / line height × 100, one decimal.</summary>
    public static double LineGapToPercent(int lineGap, DecalFontMetrics m) =>
        Math.Round((m.LineHeight + lineGap) * 100.0 / m.LineHeight, PercentDecimals, MidpointRounding.AwayFromZero);

    /// <summary>lineGap = round((% / 100 − 1) × line height), kept within the engine's range.</summary>
    public static int PercentToLineGap(double percent, DecalFontMetrics m) =>
        Clamp(Math.Round((percent / 100 - 1) * m.LineHeight, MidpointRounding.AwayFromZero));

    /// <summary>The engine's font unit range (−20000..20000) as mm for this size, in the shown precision: the limits are the shown
    /// values of ±20000, so every value filled from a legal charGap passes the check, and a typed limit converts back to ±20000.</summary>
    public static (double Min, double Max) MmRange(double size, DecalFontMetrics m) =>
        (GapToMm(-DecalTextSource.GapLimit, size, m), GapToMm(DecalTextSource.GapLimit, size, m));

    /// <summary>The engine's font unit range as % of the line height, in the shown precision (as <see cref="MmRange"/>).</summary>
    public static (double Min, double Max) PercentRange(DecalFontMetrics m) =>
        (LineGapToPercent(-DecalTextSource.GapLimit, m), LineGapToPercent(DecalTextSource.GapLimit, m));

    /// <summary>A text number box's value (panel units) into the text source: the one conversion shared by the commit and the
    /// preview. Null metrics: the boxes show font units.</summary>
    public static DecalTextSource WithPanelValue(DecalTextSource text, string key, double value, DecalFontMetrics? metrics) => key switch
    {
        "size" => text with { Size = value },
        "charGap" => text with { CharGap = metrics is { } m ? MmToGap(value, text.Size, m) : (int)value },
        "lineGap" => text with { LineGap = metrics is { } m ? PercentToLineGap(value, m) : (int)value },
        "boldness" => text with { Boldness = value },
        "skew" => text with { Skew = value },
        "collection" => text with { Collection = (int)value },
        _ => text,
    };

    private static int Clamp(double value) => (int)Math.Clamp(value, -DecalTextSource.GapLimit, DecalTextSource.GapLimit);
}
