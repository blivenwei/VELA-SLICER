using System.Globalization;
using System.Text.Json;
namespace Vela.Application.Decals;

/// <summary>The minimum thickness a new decal is created with: the outer wall line width of the group's head, resolved
/// as the engine does (outer_wall_line_width; 0 → line_width; a percentage of the head's nozzle; not a percentage and
/// ≤ 0 → 1.125 × nozzle), clamped to 0.1–2 mm.</summary>
public static class DecalLineWidth
{
    public const double Minimum = 0.1, Maximum = 2, AutoFactor = 1.125;

    public static double MinWall(JsonElement config, int filament)
    {
        var head = Head(config, filament);
        var nozzle = Number(Value(config, "nozzle_diameter", head)) ?? 0.4;
        var text = Value(config, "outer_wall_line_width", head);
        if (Number(text) is 0 || text is null) text = Value(config, "line_width", head);
        double width;
        if (text is { } t && t.EndsWith('%') && Number(t[..^1]) is { } pct) width = pct / 100 * nozzle;
        else if (Number(text) is { } mm && mm > 0) width = mm;
        else width = AutoFactor * nozzle;
        return Math.Clamp(Math.Round(width, 4), Minimum, Maximum);
    }

    // 0-based head of a 1-based filament: filament_map (1-based nozzle per filament) when set, else the filament's own index.
    private static int Head(JsonElement config, int filament)
    {
        var map = Value(config, "filament_map", filament - 1);
        return map is not null && int.TryParse(map, NumberStyles.Integer, CultureInfo.InvariantCulture, out var nozzle) && nozzle > 0 ? nozzle - 1 : Math.Max(0, filament - 1);
    }

    // Entry <paramref name="index"/> of a per-head list ("0.4,0.6" / JSON array / single value); the last one when shorter.
    private static string? Value(JsonElement config, string key, int index)
    {
        if (config.ValueKind != JsonValueKind.Object || !config.TryGetProperty(key, out var v)) return null;
        string[] items = v.ValueKind switch
        {
            JsonValueKind.Array => v.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString()! : x.GetRawText()).ToArray(),
            JsonValueKind.String => v.GetString()!.Split([',', ';'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries),
            JsonValueKind.Number => [v.GetRawText()],
            _ => [],
        };
        return items.Length == 0 ? null : items[Math.Clamp(index, 0, items.Length - 1)].Trim('"');
    }

    private static double? Number(string? text) =>
        text is not null && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) ? v : null;
}
