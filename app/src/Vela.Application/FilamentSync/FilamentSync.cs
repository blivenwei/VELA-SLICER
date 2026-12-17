using System.Text.Json;
using Vela.Application.Device;
using Vela.Contracts;
namespace Vela.Application.FilamentSync;

/// <summary>A project filament slot ("design") or a printer head ("machine"), as Lix FilamentData. <see cref="Index"/> is 0-based
/// (slot or head); <see cref="Colour"/> "#RRGGBB".</summary>
public sealed record FilamentSyncEntry(int Index, string Name, string Type, string Colour)
{
    public bool IsNone => string.IsNullOrEmpty(Type) || Type == "NONE";
}

/// <summary>匹配映射 (Lix "Match Mapping") or 直接覆盖 ("Direct Override").</summary>
public enum FilamentSyncMode { Mapping, Overwrite }

/// <summary>What a sync writes: one entry per resulting project slot and, for 直接覆盖, the 1-based old slot -> new slot remap of
/// object / part / paint filament settings.</summary>
public sealed record FilamentSyncPlan(IReadOnlyList<FilamentSyncEntry> Slots, IReadOnlyList<int>? Remap);

/// <summary>Snapmaker Orca "Sync Filament Information" without the dialog (as Lix Plater and SyncFilamentColorDialog): the printer's
/// heads from the device monitor, the project slots, the initial mapping of each mode, the list the sync writes, and the U1 preset
/// for a head's filament.</summary>
public static class FilamentSyncService
{
    /// <summary>The placeholder below a box with no machine filament (as Lix).</summary>
    public const string PlaceholderColour = "#CCCCCC";

    /// <summary>The heads the U1 reports, in head order. Name as Lix builds it from vendor / type / sub type ("vendor Support For type"
    /// for a support sub type, else "vendor type[ sub_type]"); colour the reported RGB; a head the printer reports empty or without a
    /// type is NONE. Empty when the status has no filament data.</summary>
    public static IReadOnlyList<FilamentSyncEntry> MachineEntries(PrinterStatusSnapshot? status)
    {
        if (status is null || status.Filaments.IsDefaultOrEmpty) return [];
        var list = new List<FilamentSyncEntry>();
        for (var head = 0; head < PrinterStatusSnapshot.MaximumHeads; head++)
        {
            var f = status.Filament(head);
            var vendor = (f?.Vendor ?? "").Trim();
            var type = (f?.Type ?? "").Trim();
            var sub = (f?.SubType ?? "").Trim();
            var name = sub == "Support" ? vendor + " Support For " + type : vendor + " " + type + (sub is not ("NONE" or "") ? " " + sub : "");
            var colour = f?.ColorRgba is { Length: 6 or 8 } rgba ? "#" + rgba[..6].ToUpperInvariant() : "#FFFFFF";
            if (f is null || f.Present == false || type.Length == 0) type = "NONE";
            list.Add(new(head, name.Trim(), type, colour));
        }
        return list;
    }

    public static bool HasFilament(IReadOnlyList<FilamentSyncEntry> machine) => machine.Any(m => !m.IsNone);

    /// <summary>The project slots: preset name, filament_type and filament_colour of each slot of the configuration.</summary>
    public static IReadOnlyList<FilamentSyncEntry> DesignEntries(string configurationJson)
    {
        var count = FilamentSlots.Count(configurationJson);
        var colours = FilamentSlots.Colours(configurationJson);
        using var config = JsonDocument.Parse(configurationJson);
        string[] Items(string key) => config.RootElement.ValueKind == JsonValueKind.Object && config.RootElement.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()!.Split(';', StringSplitOptions.TrimEntries).Select(x => x.Trim('"')).ToArray() : [];
        var names = Items("filament_settings_id");
        var types = Items("filament_type");
        return Enumerable.Range(0, count).Select(i => new FilamentSyncEntry(i, i < names.Length ? names[i] : "", i < types.Length ? types[i] : "",
            i < colours.Length && FilamentSlots.IsColour(colours[i]) ? colours[i].ToUpperInvariant() : FilamentSyncAlgorithm.DefaultColour)).ToArray();
    }

    /// <summary>The box of a slot no machine filament was chosen for.</summary>
    public static FilamentSyncEntry Placeholder(int designIndex) => new(designIndex, "NONE", "NONE", PlaceholderColour);

    /// <summary>匹配映射's initial boxes: the machine filament <see cref="FilamentSyncAlgorithm.ComputeColorMatch"/> picks for each
    /// slot, the placeholder when it picks none.</summary>
    public static IReadOnlyList<FilamentSyncEntry> AutoMatch(IReadOnlyList<FilamentSyncEntry> design, IReadOnlyList<FilamentSyncEntry> machine)
    {
        var mapping = FilamentSyncAlgorithm.ComputeColorMatch(design, machine);
        return design.Select((d, i) => mapping[i] >= 0 && mapping[i] < machine.Count ? machine[mapping[i]] : Placeholder(d.Index)).ToArray();
    }

    /// <summary>直接覆盖's boxes as shown: slot i shows head i mod heads (empty heads included); only the first min(slots, heads) boxes
    /// are visible.</summary>
    public static IReadOnlyList<FilamentSyncEntry> CoverDisplay(int designCount, IReadOnlyList<FilamentSyncEntry> machine) =>
        machine.Count == 0 ? [] : Enumerable.Range(0, designCount).Select(i => machine[i % machine.Count]).ToArray();

    /// <summary>The project slots 直接覆盖 writes: the non-empty heads among the first min(slots, heads), in head order.</summary>
    public static IReadOnlyList<FilamentSyncEntry> OverwriteSlots(int designCount, IReadOnlyList<FilamentSyncEntry> machine) =>
        machine.Take(Math.Min(designCount, machine.Count)).Where(m => !m.IsNone).ToArray();

    /// <summary>直接覆盖's 1-based old slot -> new slot remap: old slot k goes to the slot of the ((k-1) mod valid)-th non-empty visible
    /// head. Index 0 unused. Null when no visible head has filament.</summary>
    public static int[]? OverwriteRemap(int designCount, IReadOnlyList<FilamentSyncEntry> machine)
    {
        var visible = Math.Min(designCount, machine.Count);
        var valid = Enumerable.Range(0, visible).Where(j => !machine[j].IsNone).ToArray();
        if (valid.Length == 0) return null;
        var newId = new int[machine.Count];
        var running = 0;
        for (var j = 0; j < visible; j++) if (!machine[j].IsNone) newId[j] = ++running;
        var remap = new int[designCount + 1];
        for (var old = 1; old <= designCount; old++) remap[old] = newId[valid[(old - 1) % valid.Length]];
        return remap;
    }

    /// <summary>The list a sync writes. 匹配映射: the chosen machine filament of every slot, plus, with <paramref name="addUnused"/>,
    /// every non-empty head no slot uses, in head order. 直接覆盖: <see cref="OverwriteSlots"/> (the check box does not apply).</summary>
    public static FilamentSyncPlan Plan(FilamentSyncMode mode, IReadOnlyList<FilamentSyncEntry> design, IReadOnlyList<FilamentSyncEntry> machine,
        IReadOnlyList<FilamentSyncEntry> chosen, bool addUnused)
    {
        if (mode == FilamentSyncMode.Overwrite)
            return new(OverwriteSlots(design.Count, machine), OverwriteRemap(design.Count, machine));
        if (chosen.Count != design.Count) throw new ArgumentException("One chosen machine filament per project slot is required.", nameof(chosen));
        if (chosen.Any(c => c.IsNone)) throw new ArgumentException("Every project slot must have an assigned filament before syncing.", nameof(chosen));
        var list = chosen.ToList();
        if (addUnused)
        {
            var used = chosen.Select(c => c.Index).ToHashSet();
            list.AddRange(machine.Where(m => !used.Contains(m.Index) && !m.IsNone));
        }
        return new(list, null);
    }

    /// <summary>As Lix resolve_filament_preset: among the filament presets compatible with the printer (system presets, name order), the
    /// one whose name before "@" equals the head's filament name (ignoring case), else "Generic &lt;type&gt;" of that type; null when
    /// neither exists (the slot keeps its preset, only its colour changes).</summary>
    public static string? ResolvePreset(PresetCatalog? catalog, string? printer, string name, string type)
    {
        if (catalog is null || string.IsNullOrEmpty(name)) return null;
        var allowed = (catalog.Printers.FirstOrDefault(p => p.Name == printer)?.CompatibleFilaments ?? []).ToHashSet(StringComparer.Ordinal);
        var presets = catalog.Filaments.Where(f => allowed.Contains(f.Name)).OrderBy(f => f.Name, StringComparer.Ordinal).ToArray();
        foreach (var preset in presets)
            if (string.Equals(BaseName(preset.Name), name, StringComparison.OrdinalIgnoreCase)) return preset.Name;
        var generic = "Generic " + type;
        foreach (var preset in presets)
            if (string.Equals(preset.FilamentType, type, StringComparison.OrdinalIgnoreCase) && string.Equals(BaseName(preset.Name), generic, StringComparison.OrdinalIgnoreCase))
                return preset.Name;
        return null;
    }

    /// <summary>The device library recipes the project does not hold. A mapping sync writes the library's definitions into
    /// the project (EditorSession.SynchronizeMixedFilamentLibraryAsync), so afterwards the project's own recipe list shows
    /// the same recipes; a recipe the project holds (the project's four physical colours are the library's sources and
    /// it has an equal recipe) is left to that list. Deleted and disabled rows are never listed.</summary>
    public static IReadOnlyList<MixedFilamentRecipe> DeviceOnlyRecipes(MixedFilamentState? project, IReadOnlyList<FilamentSyncEntry> sources, MixedFilamentState library)
    {
        var active = library.Recipes.Where(r => r.Enabled && !r.Deleted);
        if (project is not { PhysicalCount: 4 } || project.PhysicalColors.Length != sources.Count
            || !project.PhysicalColors.Zip(sources, (colour, source) => SameRgb(colour, source.Colour)).All(same => same)) return active.ToArray();
        var held = project.Recipes.Where(r => r.Enabled && !r.Deleted).ToHashSet();
        return active.Where(r => !held.Contains(r)).ToArray();
    }
    /// <summary>The project's active recipes the device library does not hold (the reverse of <see cref="DeviceOnlyRecipes"/>): a
    /// device-library sync writes the library's definitions, so these would lose their rows. Empty when the project has no recipes.</summary>
    public static IReadOnlyList<MixedFilamentRecipe> ProjectOnlyRecipes(MixedFilamentState? project, IReadOnlyList<FilamentSyncEntry> sources, MixedFilamentState library)
    {
        if (project is null) return [];
        var own = project.Recipes.Where(r => r.Enabled && !r.Deleted).ToArray();
        if (own.Length == 0) return [];
        if (project.PhysicalCount != 4 || project.PhysicalColors.Length != sources.Count
            || !project.PhysicalColors.Zip(sources, (colour, source) => SameRgb(colour, source.Colour)).All(same => same)) return own;
        var held = library.Recipes.Where(r => r.Enabled && !r.Deleted).ToHashSet();
        return own.Where(r => !held.Contains(r)).ToArray();
    }

    /// <summary>The 1-based source -> target map of a device-library sync: physical slot i + 1 to its device recipe
    /// (<paramref name="recipeAssignments"/>, keyed by slot + 1) or to its chosen nozzle (head + 1), and every kept project recipe
    /// onto its own number, so all references move at once. Null when a slot has neither.</summary>
    public static Dictionary<int, int>? DeviceSyncAssignments(int physicalSlots, IReadOnlyList<FilamentSyncEntry> chosen,
        IReadOnlyDictionary<int, int>? recipeAssignments, IEnumerable<int> keptVirtualIds)
    {
        var map = new Dictionary<int, int>();
        for (var i = 0; i < physicalSlots; i++)
        {
            if (recipeAssignments?.TryGetValue(i + 1, out var virtualId) == true) map[i + 1] = virtualId;
            else if (i < chosen.Count && !chosen[i].IsNone) map[i + 1] = chosen[i].Index + 1;
            else return null;
        }
        foreach (var id in keptVirtualIds) map.TryAdd(id, id);
        return map;
    }

    private static bool SameRgb(string a, string b) => string.Equals(Rgb(a), Rgb(b), StringComparison.OrdinalIgnoreCase);
    private static string Rgb(string colour) => colour.Length > 7 ? colour[..7] : colour;

    public static string BaseName(string presetName)
    {
        var at = presetName.IndexOf('@');
        return (at < 0 ? presetName : presetName[..at]).Trim();
    }

    /// <summary>The slots a sync may end with: none is nothing to write (null); more than the printer allows keeps the current count
    /// (the added heads are dropped).</summary>
    public static IReadOnlyList<FilamentSyncEntry>? Effective(FilamentSyncPlan plan, int currentCount, int maximum)
    {
        if (plan.Slots.Count == 0) return null;
        return plan.Slots.Count > currentCount && plan.Slots.Count > maximum ? plan.Slots.Take(currentCount).ToArray() : plan.Slots;
    }

    /// <summary>Model mode: the filament list change of a sync: every resulting slot takes the head's preset when
    /// <see cref="ResolvePreset"/> finds one (else keeps its own; an added slot the last slot's) and the head's colour. Slots keep their
    /// origin; added slots are new; 直接覆盖 carries its remap. One undo step.</summary>
    public static FilamentSlotEdit ModelEdit(PresetSelection current, string configurationJson, PresetCatalog? catalog, FilamentSyncPlan plan, int maximum)
    {
        var slots = Effective(plan, current.Filaments.Length, maximum) ?? throw new ArgumentException("Nothing to sync.", nameof(plan));
        var filaments = new string[slots.Count];
        var colours = new string[slots.Count];
        for (var i = 0; i < slots.Count; i++)
        {
            var own = i < current.Filaments.Length ? current.Filaments[i] : current.Filaments[^1];
            filaments[i] = ResolvePreset(catalog, current.Printer, slots[i].Name, slots[i].Type) ?? own;
            colours[i] = FilamentSyncAlgorithm.MainColour(slots[i].Colour) is var (r, g, b) ? "#" + r.ToString("X2") + g.ToString("X2") + b.ToString("X2") : FilamentSyncAlgorithm.DefaultColour;
        }
        var origins = Enumerable.Range(0, slots.Count).Select(i => i < current.Filaments.Length ? i : -1).ToArray();
        return FilamentSlots.Replace(current, configurationJson, origins, filaments, colours, plan.Remap);
    }
}
