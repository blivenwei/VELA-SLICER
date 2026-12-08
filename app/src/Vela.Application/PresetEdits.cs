using System.Text.Json;

namespace Vela.Application;

/// <summary>Which selected presets the configuration changed against its baseline presets (shown as modified). A key belongs
/// to the preset type the native option schema names (<see cref="OptionDefinition.Preset"/>); project keys (colours, flushing
/// volumes, plate type) belong to none and mark nothing.</summary>
public sealed record PresetEdits(bool Printer, bool Process, IReadOnlySet<int> Slots)
{
    public static PresetEdits None { get; } = new(false, false, new HashSet<int>());
    public bool Any => Printer || Process || Slots.Count != 0;

    /// <summary>The keys whose value differs from the baseline (preset identities excluded). A key the baseline lacks counts when
    /// <paramref name="layer"/> holds it: a complete project's baseline leaves out the keys its global layer still sets.</summary>
    public static IReadOnlyList<string> ChangedKeys(string configurationJson, string? baselineJson, IReadOnlySet<string>? layer = null)
    {
        if (baselineJson is null || baselineJson == configurationJson && (layer is null || layer.Count == 0)) return [];
        using var current = JsonDocument.Parse(configurationJson);
        using var baseline = JsonDocument.Parse(baselineJson);
        return Changed(current.RootElement, Values(baseline.RootElement), layer).Select(x => x.Key).ToArray();
    }

    /// <param name="owners">key -> "print" / "filament" / "printer" / null (a key missing here marks nothing).</param>
    /// <param name="slots">The filament slot count.</param>
    /// <param name="layer">A complete project's global layer keys (see <see cref="ChangedKeys"/>).</param>
    /// <param name="stringVectors">The keys the schema types as string vectors (';'-separated, items quoted only when
    /// they need it); null: guessed from the text.</param>
    /// <param name="slotEdits">A complete project's native per-slot answer: which slots its global layer edits. Used for a layer
    /// key the baseline lacks; without it every slot counts.</param>
    public static PresetEdits Of(string configurationJson, string? baselineJson, IReadOnlyDictionary<string, string?> owners, int slots,
        IReadOnlySet<string>? layer = null, IReadOnlySet<string>? stringVectors = null, IReadOnlyList<bool>? slotEdits = null)
    {
        if (baselineJson is null || baselineJson == configurationJson && (layer is null || layer.Count == 0)) return None;
        using var current = JsonDocument.Parse(configurationJson);
        using var baseline = JsonDocument.Parse(baselineJson);
        var opened = Values(baseline.RootElement);
        string? Map(JsonElement root, string key) => root.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        string? currentMap = Map(current.RootElement, "filament_self_index"), baselineMap = Map(baseline.RootElement, "filament_self_index");
        bool printer = false, process = false;
        var dirtySlots = new HashSet<int>();
        foreach (var (key, now, before) in Changed(current.RootElement, opened, layer))
        {
            if (!owners.TryGetValue(key, out var owner)) continue;
            switch (owner)
            {
                case "printer": printer = true; break;
                case "print": process = true; break;
                case "filament":
                    if (before is null)   // nothing to compare with: native knows, else every slot
                    { for (var i = 0; i < slots; i++) if (slotEdits is null || i < slotEdits.Count && slotEdits[i]) dirtySlots.Add(i); break; }
                    var strings = stringVectors?.Contains(key) ?? (now.StartsWith('"') || now.Contains(';'));
                    for (var slot = 0; slot < slots; slot++)
                        if (!SlotItems(now, strings, currentMap, slot, slots).SequenceEqual(SlotItems(before, strings, baselineMap, slot, slots), StringComparer.Ordinal)) dirtySlots.Add(slot);
                    break;
            }
        }
        return new(printer, process, dirtySlots);
    }

    private static Dictionary<string, string> Values(JsonElement root)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (root.ValueKind == JsonValueKind.Object)
            foreach (var property in root.EnumerateObject()) values[property.Name] = Text(property.Value);
        return values;
    }

    private static IEnumerable<(string Key, string Now, string? Before)> Changed(JsonElement current, Dictionary<string, string> baseline, IReadOnlySet<string>? layer)
    {
        if (current.ValueKind != JsonValueKind.Object) yield break;
        foreach (var property in current.EnumerateObject())
        {
            if (property.Name.EndsWith("_settings_id", StringComparison.Ordinal) || property.Name == "inherits") continue;
            var now = Text(property.Value);
            if (baseline.TryGetValue(property.Name, out var before)) { if (before != now) yield return (property.Name, now, before); }
            else if (layer?.Contains(property.Name) == true) yield return (property.Name, now, null);
        }
    }

    private static string Text(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();

    /// <summary>The items of a native serialized vector: strings are ';'-separated and quoted when they need it, their own ';' / ',' and
    /// escaped quotes included ("a;b";"c\"d"); other vectors are ','-separated.</summary>
    internal static string[] Items(string text, bool strings)
    {
        if (!strings) return text.Split(',');
        var items = new List<string>();
        var item = new System.Text.StringBuilder();
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted && c == '\\' && i + 1 < text.Length) { item.Append(c).Append(text[++i]); continue; }
            if (c == '"') { quoted = !quoted; item.Append(c); continue; }
            if (!quoted && c == ';') { items.Add(item.ToString()); item.Clear(); continue; }
            item.Append(c);
        }
        items.Add(item.ToString());
        return items.ToArray();
    }

    // The items of one slot: per filament variant when filament_self_index maps the items, else one per slot; one value stands for every slot.
    private static string[] SlotItems(string text, bool strings, string? selfIndex, int slot, int slots)
    {
        var items = Items(text, strings);
        if (items.Length == 1) return items;
        if (items.Length == slots && selfIndex is null) return [items[slot]];
        return ParameterValues.FilamentItemIndices(selfIndex, slot, items.Length).Select(i => items[i]).ToArray();
    }
}
