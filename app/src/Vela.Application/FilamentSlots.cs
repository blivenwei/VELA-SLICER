using System.Globalization;
using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

/// <summary>A project filament list change: the preset selection to compose and, per new slot, its previous 0-based slot
/// (-1 = new). Colours always travel as projectOverrides filament_colour. <paramref name="Remap"/> (filament sync): 1-based old
/// slot -> new slot for object and part settings when several old slots fold onto one; null = they follow
/// <paramref name="Origins"/>.</summary>
public sealed record FilamentSlotEdit(PresetSelection Selection, int[] Origins, IReadOnlyList<int>? Remap = null);

public sealed record FilamentReassignment(int ObjectIndex, int VolumeIndex, int Filament, bool FromRemovedSlot);

public sealed record FilamentUser(int ObjectIndex, int VolumeIndex, string Name);

/// <summary>Project filament list on top of native preset composition: add / remove slots, change a slot's preset or colour,
/// choose a printer. Pure functions; <see cref="EditorSession.ChangeFilamentSlotsAsync"/> applies the result.</summary>
public static class FilamentSlots
{
    public static IReadOnlyList<string> Palette { get; } =
        ["#F2754E", "#40A0E0", "#FFFFFF", "#3C3C3C", "#F4D03F", "#8E5AC8", "#2EAD5B", "#E8467C", "#9B6B43", "#9AA0A6", "#00B1B0", "#FF9E1B"];

    public static int Count(string configurationJson)
    {
        using var config = JsonDocument.Parse(configurationJson);
        var diameters = Value(config.RootElement, "filament_diameter");
        return diameters.Length == 0 ? Math.Max(1, Colours(configurationJson).Length) : diameters.Split(',').Length;
    }

    /// <summary>The slots' colours as #RRGGBB (see <see cref="SplitColours"/>).</summary>
    public static string[] Colours(string configurationJson)
    {
        using var config = JsonDocument.Parse(configurationJson);
        return SplitColours(Value(config.RootElement, "filament_colour"));
    }

    /// <summary>A filament_colour list split into its items, each as #RRGGBB (<see cref="Rgb"/>); an item that is no colour stays as
    /// written, so the count is the list's.</summary>
    public static string[] SplitColours(string? list) =>
        (list ?? "").Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(x => Rgb(x) ?? x).ToArray();

    /// <summary>A filament colour as upper-case #RRGGBB, null when it is none. As the original's decode_color (libslic3r Color.cpp):
    /// "#RRGGBB" or "#RRGGBBAA" with the alpha last (Snapmaker Space and Bambu projects write the 8-digit form); the alpha is not
    /// shown. A missing '#' is accepted as before.</summary>
    public static string? Rgb(string? text)
    {
        var hex = (text ?? "").Trim();
        if (hex.StartsWith('#')) hex = hex[1..];
        if (hex.Length is not (6 or 8) || !hex.All(char.IsAsciiHexDigit)) return null;
        return "#" + hex[..6].ToUpperInvariant();
    }

    public static int Heads(string configurationJson)
    {
        using var config = JsonDocument.Parse(configurationJson);
        var value = Value(config.RootElement, "nozzle_diameter");
        return value.Length == 0 ? 1 : value.Split(',').Length;
    }

    public static int Maximum(PresetCatalog? catalog, string? printer, string configurationJson) =>
        Math.Max(1, catalog?.Printers.FirstOrDefault(p => p.Name == printer)?.MaxFilaments ?? Heads(configurationJson));

    /// <summary>Fewest slots: one per nozzle (native tops fewer up).</summary>
    public static int Minimum(PresetCatalog? catalog, string? printer, string configurationJson) =>
        Math.Max(1, catalog?.Printers.FirstOrDefault(p => p.Name == printer)?.NozzleCount ?? Heads(configurationJson));

    /// <summary>A project on an engine without user filament presets in projects lists only system presets and the slots' current
    /// presets, so a user preset that the engine would refuse is not offered.</summary>
    public static IReadOnlyList<string> WithoutUserFilaments(IReadOnlyList<string> compatible, IEnumerable<string>? userFilaments, IEnumerable<string> current)
    {
        var user = (userFilaments ?? []).ToHashSet(StringComparer.Ordinal);
        if (user.Count == 0) return compatible;
        var keep = current.ToHashSet(StringComparer.Ordinal);
        return compatible.Where(x => !user.Contains(x) || keep.Contains(x)).ToArray();
    }

    public static IReadOnlyList<string> CompatibleFilaments(PresetCatalog? catalog, string? printer, IEnumerable<string> keep)
    {
        var compatible = catalog?.Printers.FirstOrDefault(p => p.Name == printer)?.CompatibleFilaments ?? [];
        return compatible.Concat(keep).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static string NextColour(IEnumerable<string> used)
    {
        var taken = used.Select(x => x.ToUpperInvariant()).ToHashSet();
        return Palette.FirstOrDefault(x => !taken.Contains(x)) ?? Palette[taken.Count % Palette.Count];
    }

    public static FilamentSlotEdit Add(PresetSelection current, string configurationJson, string? preset = null)
    {
        var count = current.Filaments.Length;
        var origins = Enumerable.Range(0, count).Append(-1).ToArray();
        var colours = SlotColours(current, configurationJson);
        return Build(current, configurationJson, origins, current.Filaments.Append(preset ?? current.Filaments[^1]).ToArray(),
            colours.Append(NextColour(colours)).ToArray());
    }

    public static FilamentSlotEdit Remove(PresetSelection current, string configurationJson, int slot)
    {
        if (current.Filaments.Length <= 1) throw new ArgumentException("The last filament cannot be removed.", nameof(slot));
        if (slot < 0 || slot >= current.Filaments.Length) throw new ArgumentOutOfRangeException(nameof(slot));
        var origins = Enumerable.Range(0, current.Filaments.Length).Where(i => i != slot).ToArray();
        var colours = SlotColours(current, configurationJson);
        return Build(current, configurationJson, origins, origins.Select(i => current.Filaments[i]).ToArray(), origins.Select(i => colours[i]).ToArray());
    }

    public static FilamentSlotEdit SetPreset(PresetSelection current, string configurationJson, int slot, string preset)
    {
        if (slot < 0 || slot >= current.Filaments.Length) throw new ArgumentOutOfRangeException(nameof(slot));
        var filaments = current.Filaments.ToArray(); filaments[slot] = preset;
        return Build(current, configurationJson, Identity(filaments.Length), filaments, SlotColours(current, configurationJson));
    }

    public static FilamentSlotEdit SetColour(PresetSelection current, string configurationJson, int slot, string colour)
    {
        if (slot < 0 || slot >= current.Filaments.Length) throw new ArgumentOutOfRangeException(nameof(slot));
        if (!IsColour(colour)) throw new ArgumentException("Colour must be #RRGGBB.", nameof(colour));
        var colours = SlotColours(current, configurationJson); colours[slot] = colour.ToUpperInvariant();
        return Build(current, configurationJson, Identity(colours.Length), current.Filaments, colours);
    }

    /// <summary>Every slot's preset and colour at once (filament sync, one undo step); see <see cref="FilamentSlotEdit"/> for
    /// <paramref name="origins"/> and <paramref name="remap"/>.</summary>
    public static FilamentSlotEdit Replace(PresetSelection current, string configurationJson, int[] origins, string[] filaments, string[] colours, IReadOnlyList<int>? remap = null)
    {
        if (origins.Length != filaments.Length || colours.Length != filaments.Length || filaments.Length == 0) throw new ArgumentException("One origin, preset and colour per slot is required.", nameof(origins));
        if (colours.Any(c => !IsColour(c))) throw new ArgumentException("Colour must be #RRGGBB.", nameof(colours));
        return Build(current, configurationJson, origins, filaments, colours.Select(c => c.ToUpperInvariant()).ToArray()) with { Remap = remap };
    }

    /// <summary>Selection for choosing <paramref name="printer"/>: without a filament list the machine default slots, otherwise the
    /// current slots (at most the new maximum) with presets the printer is not compatible with replaced by its default. Process:
    /// the printer's default when compatible.</summary>
    /// <summary>The stored selection follows its readback: a slot the nozzle rule moved to the version of its nozzle size keeps that
    /// version. Native tops fewer slots than the printer has nozzles up with the last filament: the added slots repeat the last
    /// filament and take native's tool/volume mapping. Origins are transient and dropped.</summary>
    public static PresetSelection AdoptNativeSlots(PresetSelection request, JsonElement resolved)
    {
        if (!resolved.TryGetProperty("filaments", out var names) || names.ValueKind != JsonValueKind.Array) return request;
        var count = names.GetArrayLength();
        if (count < request.Filaments.Length || request.Filaments.Length == 0) return request;
        if (names.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(x.GetString()))) return request;
        var resolvedNames = names.EnumerateArray().Select(x => x.GetString()!).ToArray();
        if (count == request.Filaments.Length)
            return resolvedNames.SequenceEqual(request.Filaments, StringComparer.Ordinal) ? request : request with { Filaments = resolvedNames, FilamentSlotOrigins = null };
        int[] Mapping(string name, int[] requested, int fill) =>
            resolved.TryGetProperty(name, out var values) && values.ValueKind == JsonValueKind.Array && values.GetArrayLength() == count
                ? values.EnumerateArray().Select(v => v.GetInt32()).ToArray()
                : requested.Concat(Enumerable.Repeat(fill, Math.Max(0, count - requested.Length))).Take(count).ToArray();
        return request with
        {
            Filaments = resolvedNames,
            FilamentMaps = Mapping("filamentMaps", request.FilamentMaps, 1),
            FilamentVolumeMaps = Mapping("filamentVolumeMaps", request.FilamentVolumeMaps, 0),
            FilamentSlotOrigins = null,
        };
    }

    public static int[] AdoptNativeOrigins(int[] origins, int count) =>
        origins.Length >= count ? origins : origins.Concat(Enumerable.Repeat(-1, count - origins.Length)).ToArray();

    public static FilamentSlotEdit ForPrinter(PresetCatalog catalog, string printer, PresetSelection? current, string configurationJson,
        IReadOnlyList<string>? userProcesses = null)
    {
        var entry = catalog.Printers.FirstOrDefault(p => p.Name == printer) ?? throw new ArgumentException("Printer is not in the catalog.", nameof(printer));
        var compatible = entry.CompatibleFilaments ?? [];
        var defaults = entry.DefaultFilaments is { Length: > 0 } d ? d : compatible.Take(1).ToArray();
        if (defaults.Length == 0) throw new ArgumentException("The printer has no compatible filament preset.", nameof(printer));
        var maximum = Math.Max(1, entry.MaxFilaments ?? entry.NozzleCount ?? 1);
        string[] filaments, colours;
        int[] origins;
        if (current is null)
        {
            filaments = defaults.Take(maximum).ToArray();
            var existing = Colours(configurationJson);
            var old = Count(configurationJson);
            origins = Enumerable.Range(0, filaments.Length).Select(i => i < old ? i : -1).ToArray();
            var list = new List<string>();
            for (var i = 0; i < filaments.Length; i++) list.Add(i < existing.Length && IsColour(existing[i]) ? existing[i].ToUpperInvariant() : NextColour(list));
            colours = list.ToArray();
        }
        else
        {
            var count = Math.Min(current.Filaments.Length, maximum);
            origins = Identity(count);
            filaments = current.Filaments.Take(count).Select((f, i) => compatible.Contains(f) ? f : defaults[Math.Min(i, defaults.Length - 1)]).ToArray();
            colours = SlotColours(current, configurationJson).Take(count).ToArray();
        }
        var processes = catalog.Processes.Where(p => p.CompatibleWith(printer)).Select(p => p.Name).Concat(userProcesses ?? []).ToArray();
        var process = entry.DefaultProcess is { } preferred && processes.Contains(preferred) ? preferred
            : current?.Process is { } kept && processes.Contains(kept) ? kept : processes.FirstOrDefault()
            ?? throw new ArgumentException("The printer has no compatible process preset.", nameof(printer));
        var heads = Math.Max(1, entry.NozzleCount ?? 1);
        var selection = new PresetSelection(catalog.Vendor, printer, process, filaments,
            Enumerable.Range(0, filaments.Length).Select(i => Math.Min(i + 1, heads)).ToArray(), new int[filaments.Length],
            current?.ProcessFollowsNozzle ?? true, current?.NozzleFilamentEnabled ?? true,   // defaults; EditorSession.NozzleRules decides
            ProjectOverrides: new(StringComparer.Ordinal) { ["filament_colour"] = string.Join(";", colours) });
        return new(selection, origins);
    }

    public static IReadOnlyList<FilamentUser> UsersOf(JsonElement? summary, int slot)
    {
        var users = new List<FilamentUser>();
        foreach (var (o, v, name, value) in Settings(summary)) if (value == slot) users.Add(new(o, v, name));
        return users;
    }

    /// <summary>The object and part settings to write when the slots become <paramref name="origins"/>: a number on a kept slot
    /// follows the slot; on a removed slot an object goes to filament 1 and a part follows its object (0). Every part that holds a
    /// number of its own is listed, whatever its type, as the original renumbers every volume
    /// (GUI_ObjectList.cpp update_filament_values_for_items_when_delete_filament). An object's command may clear the own numbers
    /// of its parts (the engine's rule, not kept here), so after it every part of that object that keeps a number is set again,
    /// also when its number did not change. Objects come before their parts.</summary>
    public static IReadOnlyList<FilamentReassignment> Reassign(JsonElement? summary, IReadOnlyList<int> origins) =>
        Reassign(summary, value => IndexOf(origins, value - 1) + 1);

    /// <summary>Settings to rewrite after a sync that folds slots (<see cref="FilamentSlotEdit.Remap"/>): a value k goes to
    /// remap[k]; a value outside the remap (or mapped to 0) as on a removed slot.</summary>
    public static IReadOnlyList<FilamentReassignment> Reassign(JsonElement? summary, IReadOnlyList<int> origins, IReadOnlyList<int>? remap) =>
        remap is null ? Reassign(summary, origins) : Reassign(summary, value => value < remap.Count ? remap[value] : 0);

    /// <param name="moved">The new number of a 1-based old number; 0 or less when its slot is gone.</param>
    private static IReadOnlyList<FilamentReassignment> Reassign(JsonElement? summary, Func<int, int> moved)
    {
        var result = new List<FilamentReassignment>();
        var objectSet = false;
        foreach (var (o, v, _, value) in Settings(summary))
        {
            if (v < 0) objectSet = false;
            if (value <= 0) continue;
            var target = moved(value);
            var next = target > 0 ? target : v < 0 ? 1 : 0;
            if (next != value || v >= 0 && objectSet && next > 0) result.Add(new(o, v, next, target <= 0));
            if (v < 0) objectSet = next != value;
        }
        return result;
    }

    /// <summary>User parameter edits (previous configuration vs its preset baseline) carried onto the recomposed
    /// configuration. Per-filament vectors whose length changed with the slots follow the slot origins (only the
    /// items the user edited); a vector that cannot be matched is left at the new preset value.</summary>
    private static bool Numeric(string[] items) => items.All(x =>
        double.TryParse(x.EndsWith('%') ? x[..^1] : x, NumberStyles.Float, CultureInfo.InvariantCulture, out _));

    public static IReadOnlyDictionary<string, string> CarryEdits(string previousBaselineJson, string previousJson, string recomposedJson, IReadOnlyList<int> origins,
        ICollection<string>? dropped = null)
    {
        using var baseline = JsonDocument.Parse(previousBaselineJson);
        using var previous = JsonDocument.Parse(previousJson);
        using var recomposed = JsonDocument.Parse(recomposedJson);
        var edits = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var heads = Heads(recomposedJson);
        foreach (var property in previous.RootElement.EnumerateObject())
        {
            var key = property.Name;
            if (key.StartsWith("u1tco_", StringComparison.Ordinal) || property.Value.ValueKind != JsonValueKind.String || IsSlotKey(key)) continue;
            var user = property.Value.GetString()!;
            // Native mixed definitions and output parameters are one opaque value, including their commas and
            // semicolons. They belong to the document even when they matched the opened preset baseline.
            if (key.StartsWith("mixed_filament", StringComparison.Ordinal))
            {
                if (recomposed.RootElement.TryGetProperty(key, out var mixedTarget) && mixedTarget.ValueKind == JsonValueKind.String)
                { if (mixedTarget.GetString() != user) edits[key] = user; }
                else if (user.Length != 0) dropped?.Add(key);
                continue;
            }
            if (!baseline.RootElement.TryGetProperty(key, out var presetValue) || presetValue.ValueKind != JsonValueKind.String || presetValue.GetString() == user) continue;
            if (!recomposed.RootElement.TryGetProperty(key, out var next) || next.ValueKind != JsonValueKind.String) continue;
            var target = next.GetString()!;
            var preset = presetValue.GetString()!;
            string merged;
            // Quoted strings: counted quote-aware (a ';' inside quotes is no separator); an edit that has no place in the new layout is
            // reported, never replaced silently. Per-filament strings are ';' vectors with or without quotes (PLA;PETG): split as strings
            // too.
            if (user.Contains('"') || target.Contains('"') || PerFilamentString(key) && (user.Contains(';') || target.Contains(';')))
            {
                var u = PresetEdits.Items(user, strings: true);
                var t = PresetEdits.Items(target, strings: true);
                if (u.Length != t.Length) { dropped?.Add(key); continue; }
                // A per-filament string vector (G-code, notes, type) takes the edited items only, so a slot the user did not edit gets the new
                // composition. Other quoted texts (printer / process G-code) stay whole: their ';' parts are no slots.
                var p = PresetEdits.Items(preset, strings: true);
                // One baseline value stands for every slot: spread it before comparing.
                if (p.Length == 1 && u.Length > 1) p = Enumerable.Repeat(p[0], u.Length).ToArray();
                if (PerFilamentString(key) && p.Length == u.Length)
                {
                    for (var i = 0; i < t.Length; i++) if (u[i] != p[i]) t[i] = u[i];
                    merged = string.Join(";", t);
                }
                else merged = user;
            }
            else
            {
                var p = ParameterValues.Items(preset); var u = ParameterValues.Items(user); var t = ParameterValues.Items(target);
                // Native writes a vector whose heads all hold one value as that value: a single baseline under a per-head value is that value
                // on every head. Layout changes concern the per-head numeric values of the process only; any other text with commas (G-code)
                // is no vector.
                var numeric = Numeric(p) && Numeric(u) && Numeric(t);
                if (numeric && p.Length == 1 && u.Length > 1 && u.Length == heads) p = Enumerable.Repeat(p[0], u.Length).ToArray();
                if (numeric && u.Length == 1 && p.Length != 1) { for (var i = 0; i < t.Length; i++) t[i] = u[0]; merged = string.Join(",", t); if (merged != target) edits[key] = merged; continue; }
                if (p.Length != u.Length) { dropped?.Add(key); continue; }
                if (u.Length == t.Length) { for (var i = 0; i < t.Length; i++) if (u[i] != p[i]) t[i] = u[i]; }
                else if (t.Length == origins.Count && origins.All(o => o < u.Length)) { for (var i = 0; i < t.Length; i++) if (origins[i] >= 0 && origins[i] < u.Length && u[origins[i]] != p[origins[i]]) t[i] = u[origins[i]]; }
                // A per-head layout that appears or goes (the process nozzle rule turned on or off): one value goes to every head; a single
                // new value becomes one per head and takes the edited heads' values (native validates the vector). Unedited heads keep the
                // new value.
                else if (numeric && u.Length == 1) { for (var i = 0; i < t.Length; i++) t[i] = u[0]; }
                else if (numeric && t.Length == 1 && u.Length == heads) { t = Enumerable.Repeat(t[0], u.Length).ToArray(); for (var i = 0; i < t.Length; i++) if (u[i] != p[i]) t[i] = u[i]; }
                else { dropped?.Add(key); continue; }
                merged = string.Join(",", t);
            }
            if (merged != target) edits[key] = merged;
        }
        return edits;
    }

    public static bool IsColour(string text) => text.Length == 7 && text[0] == '#' && uint.TryParse(text.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _);

    // Keys the slot change itself sets (presets, maps, colours, flush data): never carried as user edits.
    /// <summary>String options laid out per filament: every filament_* string vector and the two filament strings named
    /// otherwise.</summary>
    private static bool PerFilamentString(string key) => key.StartsWith("filament_", StringComparison.Ordinal)
        || key is "adaptive_pressure_advance_model" or "default_filament_colour";

    private static bool IsSlotKey(string key) => key is "filament_colour" or "filament_settings_id" or "filament_map" or "filament_volume_map" or "filament_ids"
        or "flush_volumes_matrix" or "flush_volumes_vector" or "flush_multiplier" or "filament_self_index" or "inherits_group" or "different_settings_to_system";

    private static FilamentSlotEdit Build(PresetSelection current, string configurationJson, int[] origins, string[] filaments, string[] colours)
    {
        var heads = Heads(configurationJson);
        int Mapped(int[] values, int i, int fallback) => origins[i] >= 0 && origins[i] < values.Length ? values[origins[i]] : fallback;
        var maps = Enumerable.Range(0, filaments.Length).Select(i => Mapped(current.FilamentMaps, i, Math.Min(i + 1, heads))).ToArray();
        var volumes = Enumerable.Range(0, filaments.Length).Select(i => Mapped(current.FilamentVolumeMaps, i, 0)).ToArray();
        var overrides = current.ProjectOverrides is null ? new Dictionary<string, string>(StringComparer.Ordinal) : new Dictionary<string, string>(current.ProjectOverrides, StringComparer.Ordinal);
        overrides["filament_colour"] = string.Join(";", colours);
        return new(current with { Filaments = filaments, FilamentMaps = maps, FilamentVolumeMaps = volumes, ProjectOverrides = overrides, FilamentSlotOrigins = null }, origins);
    }

    private static string[] SlotColours(PresetSelection current, string configurationJson)
    {
        var source = current.ProjectOverrides is { } o && o.TryGetValue("filament_colour", out var listed)
            ? listed.Split(';').Select(x => Rgb(x) ?? x.Trim()).ToArray() : Colours(configurationJson);
        var colours = new List<string>();
        for (var i = 0; i < current.Filaments.Length; i++)
            colours.Add(i < source.Length && IsColour(source[i]) ? source[i].ToUpperInvariant() : NextColour(colours));
        return colours.ToArray();
    }

    private static int[] Identity(int count) => Enumerable.Range(0, count).ToArray();
    private static int IndexOf(IReadOnlyList<int> values, int value) { for (var i = 0; i < values.Count; i++) if (values[i] == value) return i; return -1; }

    private static string Value(JsonElement config, string key) =>
        config.ValueKind == JsonValueKind.Object && config.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";

    private static IEnumerable<(int Object, int Volume, string Name, int Value)> Settings(JsonElement? summary)
    {
        if (summary is not { ValueKind: JsonValueKind.Object } scene || !scene.TryGetProperty("objects", out var objects) || objects.ValueKind != JsonValueKind.Array) yield break;
        for (var o = 0; o < objects.GetArrayLength(); o++)
        {
            var obj = objects[o];
            var name = obj.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()! : $"对象 {o + 1}";
            yield return (o, -1, name, obj.TryGetProperty("extruder", out var e) && e.TryGetInt32(out var value) ? Math.Max(1, value) : Math.Max(1, ConfigExtruder(obj)));
            if (!obj.TryGetProperty("volumes", out var volumes) || volumes.ValueKind != JsonValueKind.Array) continue;
            for (var v = 0; v < volumes.GetArrayLength(); v++)
            {
                var volume = volumes[v];
                var part = volume.TryGetProperty("name", out var pn) && pn.ValueKind == JsonValueKind.String ? pn.GetString()! : $"零件 {v + 1}";
                yield return (o, v, name + " / " + part, volume.TryGetProperty("extruder_override", out var x) && x.TryGetInt32(out var own) ? own : ConfigExtruder(volume));
            }
        }
        static int ConfigExtruder(JsonElement e) =>
            e.TryGetProperty("config", out var config) && config.ValueKind == JsonValueKind.Object && config.TryGetProperty("extruder", out var value)
            && value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : 0;
    }
}
