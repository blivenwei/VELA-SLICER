using System.Globalization;
using System.Text.Json;
using Avalonia.Media;
using Vela.Contracts;
namespace Vela.Desktop;

/// <summary>The measured colours of the printed card (Assets/Data/palette_card_v2.json), 6 columns x 8 rows. A selectable cell is
/// one native mixed row; choosing it adds that row as a virtual filament through the ordinary upsert. Colours are measured on the
/// card's top face, not predicted.</summary>
internal static class MixedFilamentPalette
{
    internal const int Columns = 6, Rows = 8;
    internal enum CellKind { Virtual, Pure, Unavailable }
    internal sealed record Cell(string Coord, int Column, int Row, CellKind Kind, string Measured, string Label,
        string? Recipe, char Top, double TopMm, char Base, bool SameAsCard, char? Filament);

    private static IReadOnlyList<Cell>? cells;
    internal static IReadOnlyList<Cell> Cells => cells ??= Load();

    private static IReadOnlyList<Cell> Load()
    {
        using var stream = Avalonia.Platform.AssetLoader.Open(new Uri("avares://Vela.Desktop/Assets/Data/palette_card_v2.json"));
        return Parse(stream);
    }

    internal static IReadOnlyList<Cell> Parse(Stream json)
    {
        using var document = JsonDocument.Parse(json);
        var list = new List<Cell>();
        foreach (var e in document.RootElement.GetProperty("cells").EnumerateArray())
        {
            var kind = e.GetProperty("kind").GetString() switch { "virtual" => CellKind.Virtual, "pure" => CellKind.Pure, _ => CellKind.Unavailable };
            string Str(string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            var label = Str("label");
            var baseLetter = kind == CellKind.Virtual ? Str("A").FirstOrDefault() : '\0';
            list.Add(new Cell(Str("coord"), e.GetProperty("col").GetInt32(), e.GetProperty("row").GetInt32(), kind, Str("measured"), label,
                kind == CellKind.Virtual ? Str("recipe") : null, Str("top").FirstOrDefault(),
                e.TryGetProperty("top_mm", out var mm) ? mm.GetDouble() : 0, baseLetter,
                !e.TryGetProperty("same_as_card", out var same) || same.GetBoolean(),
                kind == CellKind.Pure ? Str("filament").FirstOrDefault() : null));
        }
        return list;
    }

    /// <summary>Maps a native row "a,b,enabled,custom,mix_b,pointillism,g..,w..,m<mode>,z<n>,xa..,xb..,d..,o.." (no u token) onto the
    /// recipe the dialog upserts. Only the colour fields are replaced: enabled / custom / origin flags stay those of the recipe being
    /// added or edited, so the card's generator flag o1 is deliberately not copied.</summary>
    internal static MixedFilamentRecipe Recipe(string row, MixedFilamentRecipe template)
    {
        var t = row.Split(',');
        if (t.Length < 14) throw new FormatException("Palette recipe has too few fields: " + row);
        int Int(string s) => int.Parse(s, NumberStyles.Integer, CultureInfo.InvariantCulture);
        string Tok(string prefix) => t.Skip(6).First(x => x.StartsWith(prefix, StringComparison.Ordinal))[prefix.Length..];
        int a = Int(t[0]), b = Int(t[1]), percent = Int(t[4]);
        if (a is < 1 or > 4 || b is < 1 or > 4 || a == b || percent is < 0 or > 100 || Tok("g").Length > 0 || Tok("w").Length > 0
            || t[2] != "1" || Tok("xa") != "0" || Tok("xb") != "0" || t[5] != "0" || Tok("d") != "0")
            throw new FormatException("Palette recipe is outside the v0 shape: " + row);
        var divisor = Gcd(100 - percent, percent);
        return template with
        {
            UiMode = 0, ComponentA = a, ComponentB = b, MixBPercent = percent, RatioA = (100 - percent) / divisor, RatioB = percent / divisor,
            PointillismAllFilaments = false,
            DistributionMode = Int(Tok("m")), LocalZMaxSublayers = Int(Tok("z")), GradientEnabled = false, ManualPattern = "",
            GradientComponentIds = "", GradientComponentWeights = "", ComponentASurfaceOffset = 0, ComponentBSurfaceOffset = 0,
        };
    }
    private static int Gcd(int a, int b) { while (b != 0) (a, b) = (b, a % b); return Math.Max(1, a); }

    internal static string ShortLabel(Cell cell)
    {
        string Name(char c) => LocalText.Get(c switch { 'K' => "Black", 'W' => "White", 'O' => "Orange", 'R' => "Red", _ => "Grey" }, "Colour name");
        return cell.Kind switch
        {
            CellKind.Pure when cell.Filament is { } f => Name(f),
            CellKind.Virtual => string.Format(CultureInfo.InvariantCulture, LocalText.Get("{0} {1:0.00} over {2}"), Name(cell.Top), cell.TopMm, Name(cell.Base)),
            _ => LocalText.Get("Not available as a virtual filament"),
        };
    }

    // ---- Hints (never blocking) ----

    internal static IReadOnlyList<string> ConditionGaps(string? configurationJson)
    {
        var gaps = new List<string>();
        if (string.IsNullOrEmpty(configurationJson)) return gaps;
        try
        {
            using var document = JsonDocument.Parse(configurationJson);
            var root = document.RootElement;
            string? Value(string key) => root.TryGetProperty(key, out var v) ? v.ValueKind switch
            { JsonValueKind.String => v.GetString(), JsonValueKind.Number => v.GetRawText(), JsonValueKind.True => "1", JsonValueKind.False => "0", _ => null } : null;
            if (Value("layer_height") is { } layer && (!double.TryParse(layer, NumberStyles.Float, CultureInfo.InvariantCulture, out var h) || Math.Abs(h - 0.2) > 1e-6))
                gaps.Add(LocalText.Get("Layer height is not 0.2 mm"));
            if (Value("dithering_local_z_mode") is { } mode && mode != "1") gaps.Add(LocalText.Get("Split mixed layers into two passes is off"));
            if (Value("dithering_local_z_whole_objects") is { } whole && whole != "1") gaps.Add(LocalText.Get("Two-pass mixing for whole objects is off"));
            if (Value("dithering_local_z_infill") is { } infill && infill != "1") gaps.Add(LocalText.Get("Two-pass mixing for infill is off"));
        }
        catch (JsonException) { }
        return gaps;
    }

    /// <summary>Loose check that slots 1-4 still look like the card's black / red / orange / white (colours are hand-set by eye):
    /// flags only a different lightness order or a slot 2/3 that is not warm.</summary>
    internal static bool SlotsLookDifferent(IReadOnlyList<string> physicalColors)
    {
        if (physicalColors.Count < 4) return true;
        var colours = new (double L, double Hue, double Chroma)[4];
        for (var i = 0; i < 4; i++)
        {
            if (!Color.TryParse(physicalColors[i], out var c)) return true;
            colours[i] = Lab(c);
        }
        var darkest = Enumerable.Range(0, 4).MinBy(i => colours[i].L);
        var lightest = Enumerable.Range(0, 4).MaxBy(i => colours[i].L);
        static bool Warm((double L, double Hue, double Chroma) c) => c.Chroma >= 15 && (c.Hue >= 330 || c.Hue <= 80);
        return darkest != 0 || lightest != 3 || !Warm(colours[1]) || !Warm(colours[2]);
    }

    private static (double L, double Hue, double Chroma) Lab(Color c)
    {
        static double Lin(byte v) { var s = v / 255.0; return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4); }
        double r = Lin(c.R), g = Lin(c.G), b = Lin(c.B);
        double x = (0.4124 * r + 0.3576 * g + 0.1805 * b) / 0.95047, y = 0.2126 * r + 0.7152 * g + 0.0722 * b, z = (0.0193 * r + 0.1192 * g + 0.9505 * b) / 1.08883;
        static double F(double t) => t > 0.008856 ? Math.Cbrt(t) : 7.787 * t + 16.0 / 116;
        double l = 116 * F(y) - 16, aa = 500 * (F(x) - F(y)), bb = 200 * (F(y) - F(z));
        var hue = Math.Atan2(bb, aa) * 180 / Math.PI; if (hue < 0) hue += 360;
        return (l, hue, Math.Sqrt(aa * aa + bb * bb));
    }
}
