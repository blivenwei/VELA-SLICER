using System.Globalization;

namespace Vela.Desktop;

/// <summary>Parameters Bambu keeps in one unit (coFloat/coFloats: the absolute unit, coPercent: %) show that unit only; a value
/// stored in the other form is converted over its base (Orca ratio_over) for display.</summary>
internal static class ParameterUnits
{
    internal sealed record FixedUnit(bool Percent, string BaseKey);

    internal const string Nozzle = "nozzle_diameter";
    private static readonly Dictionary<string, FixedUnit> Fixed = new(StringComparer.Ordinal)
    {
        ["line_width"] = new(false, Nozzle), ["initial_layer_line_width"] = new(false, Nozzle), ["outer_wall_line_width"] = new(false, Nozzle),
        ["inner_wall_line_width"] = new(false, Nozzle), ["top_surface_line_width"] = new(false, Nozzle), ["sparse_infill_line_width"] = new(false, Nozzle),
        ["internal_solid_infill_line_width"] = new(false, Nozzle), ["support_line_width"] = new(false, Nozzle), ["skin_infill_line_width"] = new(false, Nozzle),
        ["skeleton_infill_line_width"] = new(false, Nozzle),
        ["bridge_line_width"] = new(false, Nozzle),
        ["overhang_1_4_speed"] = new(false, "outer_wall_speed"), ["overhang_2_4_speed"] = new(false, "outer_wall_speed"),
        ["overhang_3_4_speed"] = new(false, "outer_wall_speed"), ["overhang_4_4_speed"] = new(false, "outer_wall_speed"),
        ["initial_layer_travel_acceleration"] = new(false, "travel_acceleration"),
        ["seam_gap"] = new(true, Nozzle), ["wipe_speed"] = new(true, "travel_speed"),
    };

    internal static FixedUnit? For(string key) => Fixed.GetValueOrDefault(key);

    internal static double? Base(string baseValue, int? item)
    {
        var items = baseValue.Split(',', StringSplitOptions.TrimEntries);
        static double? Number(string s) => double.TryParse(s.Trim('"'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v > 0 ? v : null;
        if (item is { } i && i >= 0 && i < items.Length) return Number(items[i]);
        var numbers = items.Select(Number).Distinct().ToArray();
        return numbers is [{ } one] ? one : null;
    }

    private static string Format(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    internal static string Display(string stored, FixedUnit unit, double baseValue) => string.Join(",", stored.Split(',').Select(raw =>
    {
        var t = raw.Trim();
        var percent = t.EndsWith('%');
        if (!double.TryParse(percent ? t[..^1] : t, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) return t;
        return unit.Percent ? (percent ? t[..^1] : Format(v / baseValue * 100)) : (percent ? Format(v * baseValue / 100) : t);
    }));

    internal static string Stored(string text, FixedUnit unit, string absoluteUnit) => string.Join(",", text.Split(',').Select(raw =>
    {
        var t = raw.Trim();
        if (absoluteUnit.Length != 0 && t.EndsWith(absoluteUnit, StringComparison.OrdinalIgnoreCase)) t = t[..^absoluteUnit.Length].TrimEnd();
        if (!unit.Percent || t.EndsWith('%')) return t;
        return double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out _) ? t + "%" : t;
    }));
}
