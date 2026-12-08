using System.Numerics;
using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application.Preview;

/// <summary>The player's toolhead marker settings: the "show nozzle" check box shows the head model (nozzle cone and the 56 x 103 mm body,
/// not the collision box) semi-transparent, grey, red on a collision move; the opacity slider shows only while ticked. Kept for the
/// session.</summary>
public sealed class ToolheadMarkerOptions
{
    public const double MinimumOpacity = 0.1, MaximumOpacity = 1, DefaultOpacity = 0.4;
    public static readonly Vector3 Grey = new(.62f, .64f, .68f), Red = new(.95f, .12f, .1f);
    public static ToolheadMarkerOptions Session { get; } = new();
    /// <summary>The live print view's own settings, kept apart from the preview player's so neither bar shows a stale state of the other.</summary>
    public static ToolheadMarkerOptions LiveSession { get; } = new();

    private double opacity = DefaultOpacity;
    public bool Visible { get; set; } = true;
    /// <summary>Opacity in [<see cref="MinimumOpacity"/>, <see cref="MaximumOpacity"/>]; a non-finite value resets the default.</summary>
    public double Opacity
    {
        get => opacity;
        set => opacity = double.IsFinite(value) ? Math.Clamp(value, MinimumOpacity, MaximumOpacity) : DefaultOpacity;
    }
    public bool OpacitySliderVisible => Visible;
    public static Vector3 ColorFor(bool hit) => hit ? Red : Grey;
}

/// <summary>The colour libvgcode gives a record in the current view, read from the native renderer's summary, for the in-progress move the
/// GLES fallback draws itself. The colour-range views (speed, height, ...) need the record's value and range: null there. The WebGPU preview
/// draws the in-progress move in its own pipeline and does not use this.</summary>
public static class ToolheadBeadColor
{
    public static readonly Vector3 Neutral = new(.93f, .80f, .62f);

    public static Vector3? From(JsonElement summary, PreviewMoveType type, PreviewRole role, byte extruder, byte colorId)
    {
        try
        {
            var view = summary.TryGetProperty("viewType", out var v) && v.ValueKind == JsonValueKind.Number ? v.GetUInt32() : 1u;
            bool speedView = view is 3 or 4 or 14 or 15;
            if (type == PreviewMoveType.Wipe && !speedView) return Entry(summary, "optionEntries", "option", 1);
            if (type == PreviewMoveType.Travel && view is not (3 or 4 or 14 or 15 or 16 or 0 or 2)) return Entry(summary, "optionEntries", "option", 0);
            return view switch
            {
                1 => type == PreviewMoveType.Travel ? Entry(summary, "optionEntries", "option", 0) : Entry(summary, "roleEntries", "nativeRole", (uint)role),
                16 => Palette(summary, "toolsRgb", extruder),
                0 or 2 => Palette(summary, "colorPrintRgb", colorId, modulo: true),
                _ => null
            };
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException) { return null; }
    }

    private static Vector3? Rgb(JsonElement rgb) =>
        rgb.ValueKind == JsonValueKind.Array && rgb.GetArrayLength() >= 3
            ? new Vector3(rgb[0].GetInt32(), rgb[1].GetInt32(), rgb[2].GetInt32()) / 255f : null;

    private static Vector3? Entry(JsonElement summary, string list, string key, uint id)
    {
        if (!summary.TryGetProperty(list, out var entries) || entries.ValueKind != JsonValueKind.Array) return null;
        foreach (var e in entries.EnumerateArray())
            if (e.TryGetProperty(key, out var k) && k.ValueKind == JsonValueKind.Number && k.GetUInt32() == id && e.TryGetProperty("rgb", out var rgb)) return Rgb(rgb);
        return null;
    }

    private static Vector3? Palette(JsonElement summary, string name, int index, bool modulo = false)
    {
        if (!summary.TryGetProperty(name, out var colors) || colors.ValueKind != JsonValueKind.Array || colors.GetArrayLength() == 0) return null;
        var n = colors.GetArrayLength();
        if (modulo) index %= n;
        return index < n ? Rgb(colors[index]) : null;
    }
}
