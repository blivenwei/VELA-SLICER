using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Vela.Application.DimensionCalibration;

/// <summary>Number conventions of dimension calibration.</summary>
public static class DimCalNumbers
{
    public const double Tolerance = 1e-9;

    /// <summary>Shortest round-trip text of an unrounded value.</summary>
    public static string RoundTrip(double value) => (value == 0 ? 0d : value).ToString("R", CultureInfo.InvariantCulture);

    /// <summary>A parameter value rounded half away from zero to <paramref name="decimals"/> places, invariant, trailing zeros dropped,
    /// at least one integer digit, never "-0".</summary>
    public static string Parameter(double value, int decimals)
    {
        var rounded = Math.Round((decimal)value, decimals, MidpointRounding.AwayFromZero);
        return rounded == 0 ? "0" : rounded.ToString("0.############################", CultureInfo.InvariantCulture);
    }

    /// <summary>A configuration value normalised: trimmed, unquoted; a decimal number without trailing zeros; a percentage likewise with
    /// its %; booleans 1 / 0; anything else as written. A nozzle diameter "0.40" is "0.4".</summary>
    public static string Normalize(string? raw)
    {
        if (raw is null) return "";
        var text = raw.Trim().Trim('"').Trim();
        if (text.Equals("true", StringComparison.OrdinalIgnoreCase)) return "1";
        if (text.Equals("false", StringComparison.OrdinalIgnoreCase)) return "0";
        var percent = text.EndsWith('%');
        var body = percent ? text[..^1].Trim() : text;
        if (body.Length > 0 && decimal.TryParse(body, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
            return (number == 0 ? "0" : number.ToString("0.############################", CultureInfo.InvariantCulture)) + (percent ? "%" : "");
        return text;
    }

    public static double? Percent(string? text)
    {
        var t = (text ?? "").Trim().Trim('"').Trim();
        if (t.EndsWith('%')) t = t[..^1].Trim();
        return double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) ? v : null;
    }

    public static string Sha256Hex(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}

/// <summary>Reading the flat configuration the calibration needs: vector items per slot and head, and the head that really prints a slot.</summary>
public static class DimCalConfig
{
    public static Dictionary<string, string> Configuration(string configurationJson, JsonElement? objectConfig = null)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        using (var document = JsonDocument.Parse(configurationJson))
            if (document.RootElement.ValueKind == JsonValueKind.Object)
                foreach (var property in document.RootElement.EnumerateObject()) values[property.Name] = Text(property.Value);
        if (objectConfig is { ValueKind: JsonValueKind.Object } layer)
            foreach (var property in layer.EnumerateObject()) values[property.Name] = Text(property.Value);
        return values;
        static string Text(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();
    }

    public static (int Slots, int Heads) Counts(IReadOnlyDictionary<string, string> config) =>
        (config.TryGetValue("filament_diameter", out var f) && f.Trim().Length > 0 ? PresetEdits.Items(f, false).Length : 0,
         config.TryGetValue("nozzle_diameter", out var n) && n.Trim().Length > 0 ? Math.Min(4, PresetEdits.Items(n, false).Length) : 0);

    public static string? PresetName(IReadOnlyDictionary<string, string> config, int slot) =>
        config.TryGetValue("filament_settings_id", out var text) && Item(PresetEdits.Items(text, true), slot - 1) is { } item ? Unquote(item) : null;

    public static string? NozzleDiameter(IReadOnlyDictionary<string, string> config, int head) =>
        config.TryGetValue("nozzle_diameter", out var text) && Item(PresetEdits.Items(text, false), head - 1) is { } item && item.Trim().Length > 0
            ? DimCalNumbers.Normalize(item) : null;

    /// <summary>The value of a per-filament key for slot <paramref name="slot"/> (1-based): the slot's items
    /// (<c>filament_self_index</c> variants) when they agree; null when absent or the variants differ.</summary>
    public static string? FilamentValue(IReadOnlyDictionary<string, string> config, string key, int slot)
    {
        if (!config.TryGetValue(key, out var text)) return null;
        var items = PresetEdits.Items(text, false);
        var indices = ParameterValues.FilamentItemIndices(config.GetValueOrDefault("filament_self_index"), slot - 1, items.Length);
        var values = indices.Select(i => items[i].Trim()).Distinct(StringComparer.Ordinal).ToArray();
        if (values.Length == 1) return values[0];
        // One item stands for every slot (native scalar_when_uniform).
        return indices.Count == 0 && items.Length == 1 ? items[0].Trim() : null;
    }

    /// <summary>A process value of head <paramref name="head"/> (1-based): the head's items (<c>print_extruder_id</c> columns)
    /// when they agree; the single value of a scalar; null when absent or the columns differ.</summary>
    public static string? HeadValue(IReadOnlyDictionary<string, string> config, string key, int head)
    {
        if (!config.TryGetValue(key, out var text)) return null;
        var items = PresetEdits.Items(text, false);
        if (items.Length == 1) return items[0].Trim();
        var indices = ParameterValues.HeadItemIndices(config.GetValueOrDefault("print_extruder_id"), head - 1, items.Length);
        var values = indices.Select(i => items[i].Trim()).Distinct(StringComparer.Ordinal).ToArray();
        return values.Length == 1 ? values[0] : null;
    }

    /// <summary>The head that really prints slot <paramref name="slot"/> in the engine (as <c>M4Inputs.AutoIdentityMapText</c>):
    /// <c>Auto For Flush</c> / <c>Auto For Match</c> with no more filaments than heads puts slot F on head F; a manual map (or no mode)
    /// follows <c>filament_map</c> (else the slot's own number). Null when it is decided only when slicing: an automatic mode with more
    /// filaments than heads, or a nozzle cluster (<c>extruder_max_nozzle_count</c> above 1) that regroups a manual map.</summary>
    public static int? EffectiveHead(IReadOnlyDictionary<string, string> config, int slot)
    {
        var (_, heads) = Counts(config);
        var filaments = config.TryGetValue("filament_colour", out var colours) && colours.Trim().Length > 0 ? PresetEdits.Items(colours, true).Length : Counts(config).Slots;
        var mode = config.TryGetValue("filament_map_mode", out var m) ? m.Trim().Trim('"') : "";
        if (mode is "Auto For Flush" or "Auto For Match")
            return filaments <= heads ? slot : null;
        if (mode == "Manual" && config.TryGetValue("extruder_max_nozzle_count", out var cluster)
            && PresetEdits.Items(cluster, false).Any(c => !int.TryParse(c.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var count) || count > 1))
            return null;
        var map = config.TryGetValue("filament_map", out var mapText) ? PresetEdits.Items(mapText, false) : [];
        return slot - 1 < map.Length && int.TryParse(map[slot - 1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var mapped) && mapped > 0 ? mapped : slot;
    }

    internal static string? Item(string[] items, int index) => index >= 0 && index < items.Length ? items[index] : null;

    internal static string Unquote(string text)
    {
        var t = text.Trim();
        if (t.Length >= 2 && t[0] == '"' && t[^1] == '"') t = t[1..^1].Replace("\\\"", "\"", StringComparison.Ordinal).Replace("\\\\", "\\", StringComparison.Ordinal);
        return t;
    }
}
