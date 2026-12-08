using System.Text.Json;

namespace Vela.Application;

/// <summary>One filament slot's values as a filament preset holds them: the slot's columns of every per-filament option, for
/// saving the slot as a user filament preset.</summary>
public static class FilamentPresetValues
{
    public static readonly IReadOnlyList<string> CompatibilityKeys =
        ["compatible_printers", "compatible_printers_condition", "compatible_prints", "compatible_prints_condition"];

    /// <summary>Options never taken from the slot: project options and preset identities (EditorSession.SlotProjectKeys),
    /// the column layout, inherits and the compatibility options.</summary>
    public static bool Excluded(string key) => EditorSession.SlotProjectKeys.Contains(key) || key is "filament_self_index" or "inherits"
        || CompatibilityKeys.Contains(key) || key.StartsWith("u1tco_", StringComparison.Ordinal);

    /// <summary>The column count a single value standing for every slot is spread to: filament_self_index's length when the
    /// configuration lays per-filament options out per variant, the slot count otherwise.</summary>
    public static int SpreadCount(string configurationJson)
    {
        using var config = JsonDocument.Parse(configurationJson);
        return config.RootElement.TryGetProperty("filament_self_index", out var map) && map.ValueKind == JsonValueKind.String && map.GetString() is { Length: > 0 } text
            ? ParameterValues.Items(text).Length : FilamentSlots.Count(configurationJson);
    }

    /// <summary>The slot's value of every per-filament vector option in <paramref name="schema"/> that the configuration holds,
    /// <see cref="Excluded"/> left out: its columns in order, a string item written as native writes it.</summary>
    public static Dictionary<string, string> SlotConfiguration(string configurationJson, int slot, IEnumerable<OptionDefinition> schema)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var spread = SpreadCount(configurationJson);
        using var config = JsonDocument.Parse(configurationJson);
        var root = config.RootElement;
        var selfIndex = root.TryGetProperty("filament_self_index", out var map) && map.ValueKind == JsonValueKind.String ? map.GetString() : null;
        foreach (var definition in schema)
        {
            if (definition.Preset != "filament" || !definition.IsVector || Excluded(definition.Key)) continue;
            if (!root.TryGetProperty(definition.Key, out var value) || value.ValueKind != JsonValueKind.String) continue;
            var strings = definition.Type == "string";
            var items = ParameterValues.SlotItems(value.GetString()!, strings, spread);
            var indices = ParameterValues.FilamentItemIndices(selfIndex, slot, items.Length);
            if (indices.Count == 0) continue;
            values[definition.Key] = strings
                ? string.Join(';', indices.Select(i => ParameterValues.StringItemText(ParameterValues.StringValue(items[i]), indices.Count == 1)))
                : string.Join(',', indices.Select(i => items[i].Trim()));
        }
        return values;
    }
}
