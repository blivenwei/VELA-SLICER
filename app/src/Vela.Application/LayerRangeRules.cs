using System.Globalization;
using System.Text.Json;

namespace Vela.Application;

/// <summary>One height range of an object: bounds in mm (object coordinates), the index of the session range it came from (-1
/// for a new one; both halves of a split name their origin) and its settings (key → serialized text).</summary>
public sealed record LayerRange(double Min, double Max, int From, IReadOnlyDictionary<string, string> Config);

/// <summary>
/// The height range editing rules of official Orca, applied to a whole table the app then sends with layer-ranges-edit. Official
/// keeps the ranges in a map ordered by (min, max), so "the next range" is the next one in that order and a range moved onto an
/// existing (min, max) replaces it. An object without ranges gets [0, 2] with the object's layer height and extruder 0; a start
/// edit ends at start + 0.5 when the start reaches the end; "add after" appends [end, end + 2] after the last range, splits a
/// next range that starts exactly at the end when it fits both minimum layer heights, fills a gap of at least the default
/// minimum, else does nothing.
/// </summary>
public static class LayerRangeRules
{
    public const double Epsilon = 1e-4;

    /// <summary>The object's ranges in session order (From = the index), or null when the engine did not parse them or the summary
    /// has no layerRanges.</summary>
    public static IReadOnlyList<LayerRange>? Read(JsonElement summary, int objectIndex)
    {
        if (summary.ValueKind != JsonValueKind.Object || !summary.TryGetProperty("objects", out var objects) || objects.ValueKind != JsonValueKind.Array
            || objectIndex < 0 || objectIndex >= objects.GetArrayLength() || !objects[objectIndex].TryGetProperty("layerRanges", out var list)
            || list.ValueKind != JsonValueKind.Array) return null;
        var ranges = new List<LayerRange>();
        foreach (var r in list.EnumerateArray())
        {
            var config = new Dictionary<string, string>(StringComparer.Ordinal);
            if (r.TryGetProperty("config", out var c) && c.ValueKind == JsonValueKind.Object)
                foreach (var p in c.EnumerateObject()) if (p.Value.ValueKind == JsonValueKind.String) config[p.Name] = p.Value.GetString()!;
            ranges.Add(new(r.GetProperty("min").GetDouble(), r.GetProperty("max").GetDouble(), ranges.Count, config));
        }
        return ranges;
    }

    /// <summary>Indices of <paramref name="ranges"/> ordered by (min, max), stable.</summary>
    public static int[] DisplayOrder(IReadOnlyList<LayerRange> ranges) =>
        Enumerable.Range(0, ranges.Count).OrderBy(i => ranges[i].Min).ThenBy(i => ranges[i].Max).ToArray();

    public static IReadOnlyDictionary<string, string> DefaultConfig(string layerHeight) =>
        new Dictionary<string, string>(StringComparer.Ordinal) { ["layer_height"] = layerHeight, ["extruder"] = "0" };

    public static IReadOnlyList<LayerRange> First(string layerHeight) => [new(0, 2, -1, DefaultConfig(layerHeight))];

    public static int Extruder(IReadOnlyDictionary<string, string> config) =>
        config.TryGetValue("extruder", out var text) && int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var e) ? e : 0;

    /// <summary>The printer's min_layer_height at max(0, extruder - 1); past the end the first value, 0 when there is none.</summary>
    public static double MinLayerHeight(string minLayerHeights, int extruder)
    {
        var values = minLayerHeights.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(v => double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0).ToArray();
        if (values.Length == 0) return 0;
        var i = Math.Max(0, extruder - 1);
        return i < values.Length ? values[i] : values[0];
    }

    public static IReadOnlyList<LayerRange>? EditMin(IReadOnlyList<LayerRange> ranges, int index, double min)
    {
        var r = ranges[index];
        if (Math.Abs(min - r.Min) < Epsilon) return null;
        return Replace(ranges, index, r with { Min = min, Max = min < r.Max ? r.Max : min + 0.5 });
    }

    /// <summary>End set to <paramref name="max"/>; null when nothing changes or it is below the start.</summary>
    public static IReadOnlyList<LayerRange>? EditMax(IReadOnlyList<LayerRange> ranges, int index, double max)
    {
        var r = ranges[index];
        if (Math.Abs(max - r.Max) < Epsilon || r.Min > max) return null;
        return Replace(ranges, index, r with { Max = max });
    }

    public static IReadOnlyList<LayerRange> Delete(IReadOnlyList<LayerRange> ranges, int index) => ranges.Where((_, i) => i != index).ToArray();

    public static IReadOnlyList<LayerRange> SetConfig(IReadOnlyList<LayerRange> ranges, int index, IReadOnlyDictionary<string, string?> patch)
    {
        var config = new Dictionary<string, string>(ranges[index].Config, StringComparer.Ordinal);
        foreach (var (key, value) in patch) { if (value is null) config.Remove(key); else config[key] = value; }
        return ranges.Select((r, i) => i == index ? r with { Config = config } : r).ToArray();
    }

    /// <summary>
    /// Adds a range after <paramref name="index"/>; null when official adds nothing. A split keeps the next range's settings on
    /// [middle, end] and gives [end of current, middle] the default settings; middle = end − new minimum when the new minimum is
    /// more than half the length, else start + max(old minimum, half the length).
    /// </summary>
    public static IReadOnlyList<LayerRange>? AddAfter(IReadOnlyList<LayerRange> ranges, int index, IReadOnlyDictionary<string, string> defaults, Func<int, double> minLayerHeight)
    {
        var order = DisplayOrder(ranges);
        var at = Array.IndexOf(order, index);
        var current = ranges[index];
        var list = ranges.ToList();
        if (at == order.Length - 1)
        {
            list.Add(new(current.Max, current.Max + 2.0, -1, defaults));
            return list;
        }
        var nextIndex = order[at + 1];
        var next = ranges[nextIndex];
        if (current.Max > next.Min) return null;
        if (current.Max == next.Min)
        {
            var delta = next.Max - next.Min;
            var oldMin = minLayerHeight(Extruder(next.Config));
            var newMin = minLayerHeight(0);
            if (delta < oldMin + newMin - Epsilon) return null;
            var middle = newMin > 0.5 * delta ? next.Max - newMin : next.Min + Math.Max(oldMin, 0.5 * delta);
            list[nextIndex] = next with { Min = middle };
            list.Add(new(current.Max, middle, next.From, defaults));
            return list;
        }
        if (next.Min - current.Max < minLayerHeight(0) - Epsilon) return null;
        list.Add(new(current.Max, next.Min, -1, defaults));
        return list;
    }

    /// <summary>The range moves to its new key; another range already at that (min, max) is replaced.</summary>
    private static IReadOnlyList<LayerRange> Replace(IReadOnlyList<LayerRange> ranges, int index, LayerRange moved)
    {
        var list = new List<LayerRange>();
        for (var i = 0; i < ranges.Count; i++)
        {
            if (i == index) list.Add(moved);
            else if (ranges[i].Min != moved.Min || ranges[i].Max != moved.Max) list.Add(ranges[i]);
        }
        return list;
    }

    public static string Label(LayerRange range, Func<string, string> translate) =>
        translate("Range") + string.Create(CultureInfo.InvariantCulture, $" {range.Min:0.00}-{range.Max:0.00} ") + "(" + translate("mm") + ")";
}
