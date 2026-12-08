using System.Globalization;
using Vela.Application.Device.Control;
using Vela.Application.FilamentSync;
using Vela.Contracts;

namespace Vela.Application.Device;

/// <summary>A filament preset the material settings dialog can pick: its name, the filament_vendor and filament_type it carries,
/// whether it is a user preset (its parent then), and the pressure advance it writes itself (null: not known).</summary>
public sealed record DeviceFilamentChoice(string Name, string Vendor, string Type, bool User, string Parent = "",
    double? PressureAdvance = null, bool? PressureAdvanceEnabled = null, int PressureAdvanceItems = 1);

/// <summary>What the dialog remembers per head: the preset and the vendor / type / sub type it wrote.</summary>
public sealed record DeviceFilamentMemory(string Preset, string Vendor, string Type, string SubType);

/// <summary>The presets compatible with a U1 head's nozzle, preset → SET_PRINT_FILAMENT_CONFIG fields, the K check and which
/// preset the dialog shows for a head. Pure functions.</summary>
public static class DeviceFilamentPresets
{
    public const string U1Model = "Snapmaker U1";
    public const string CatalogVendor = "Snapmaker";
    public const double MinimumK = 0, MaximumK = 2;

    /// <summary>The U1 printer preset for <paramref name="nozzle"/> mm; null when the nozzle is unknown or the catalog has none.</summary>
    public static string? NozzlePrinter(PresetCatalog? catalog, double? nozzle)
    {
        if (catalog is null || nozzle is not { } d) return null;
        return catalog.Printers.Where(p => string.Equals(p.PrinterModel?.Trim().Trim('"'), U1Model, StringComparison.Ordinal)
                && double.TryParse(p.PrinterVariant?.Trim().Trim('"'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && Math.Abs(v - d) < 0.005)
            .Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).FirstOrDefault();
    }

    /// <summary>System presets compatible with <paramref name="printer"/> (its compatibleFilaments minus user names) and user presets
    /// whose compatible_printers lists it, or (empty list) whose parent is such a system preset, or that are standalone.</summary>
    public static (IReadOnlyList<DeviceFilamentChoice> User, IReadOnlyList<DeviceFilamentChoice> System) Choices(PresetCatalog? catalog, UserPresetList? users, string? printer)
    {
        if (catalog is null || printer is null) return ([], []);
        var userEntries = users?.Filaments ?? [];
        var userNames = userEntries.Select(u => u.Name).ToHashSet(StringComparer.Ordinal);
        var compatible = (catalog.Printers.FirstOrDefault(p => p.Name == printer)?.CompatibleFilaments ?? []).ToHashSet(StringComparer.Ordinal);
        var entries = new Dictionary<string, PresetEntry>(StringComparer.Ordinal);
        foreach (var f in catalog.Filaments) entries.TryAdd(f.Name, f);
        var system = compatible.Where(n => !userNames.Contains(n) && entries.ContainsKey(n))
            .Select(n => { var (k, items) = ReadK(entries[n].PressureAdvance); return new DeviceFilamentChoice(n, Vendor(entries[n], n), Clean(entries[n].FilamentType), false, "", k, null, items); })
            .OrderBy(c => c.Name, StringComparer.Ordinal).ToArray();
        var user = new List<DeviceFilamentChoice>();
        foreach (var u in userEntries)
        {
            bool fits = u.CompatiblePrinters is { Length: > 0 } list ? list.Contains(printer)
                : u.Inherits.Length == 0 || compatible.Contains(u.Inherits);
            if (!fits) continue;
            var parent = u.Inherits.Length != 0 ? entries.GetValueOrDefault(u.Inherits) : null;
            string vendor = StringValue(u.Values, "filament_vendor") ?? (parent is null ? FirstWord(u.Name) : Vendor(parent, u.Inherits));
            string type = StringValue(u.Values, "filament_type") ?? Clean(parent?.FilamentType);
            // Its own K, else the parent's (a user preset that never set K prints with the parent's).
            var (k, items) = ReadK(u.Values.TryGetValue("pressure_advance", out var pa) ? pa : parent?.PressureAdvance);
            bool? enabled = u.Values.TryGetValue("enable_pressure_advance", out var on) ? ParameterValues.Items(on)[0].Trim() is "1" or "true" : null;
            user.Add(new(u.Name, vendor, type, true, u.Inherits, k, enabled, items));
        }
        return (user.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToArray(), system);
    }

    /// <summary>The printer's sub type for a preset: the base name (before "@") without the leading vendor word(s) and the first
    /// word equal to the type; "vendor Support For type" gives "Support". A sub type the series list spells differently takes the
    /// series' spelling; one the list does not know becomes "" when the list allows no series.</summary>
    public static string SubType(string presetName, string vendor, string type, IEnumerable<string>? series = null)
    {
        var words = FilamentSyncService.BaseName(presetName).Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        var vendorWords = vendor.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (vendorWords.Length > 0 && words.Count >= vendorWords.Length
            && words.Take(vendorWords.Length).SequenceEqual(vendorWords, StringComparer.OrdinalIgnoreCase)) words.RemoveRange(0, vendorWords.Length);
        if (words.Count >= 3 && string.Equals(words[0], "Support", StringComparison.OrdinalIgnoreCase) && string.Equals(words[1], "For", StringComparison.OrdinalIgnoreCase))
            return "Support";
        var at = words.FindIndex(w => string.Equals(w, type, StringComparison.OrdinalIgnoreCase));
        if (at >= 0) words.RemoveAt(at);
        var sub = string.Join(' ', words);
        if (series is null) return sub;
        var known = series.ToArray();
        // Snapmaker Orca offers only the series of its list: an unknown name falls back to "no series" where the list has it.
        return known.FirstOrDefault(s => string.Equals(s, sub, StringComparison.OrdinalIgnoreCase)) ?? (known.Contains("") ? "" : sub);
    }

    /// <summary>The four printer fields for <paramref name="choice"/> in <paramref name="colorRgba"/> (RRGGBBAA). A user preset with
    /// a parent takes the sub type from the parent's name.</summary>
    public static FilamentSetting Setting(DeviceFilamentChoice choice, string colorRgba, Func<string, string, IEnumerable<string>>? series = null) =>
        new(choice.Vendor, choice.Type, SubType(choice.User && choice.Parent.Length != 0 ? choice.Parent : choice.Name, choice.Vendor, choice.Type,
            series?.Invoke(choice.Vendor, choice.Type)), colorRgba);

    public static (bool Valid, double? Value) ParseK(string? text)
    {
        var t = (text ?? "").Trim();
        if (t.Length == 0) return (true, null);
        if (!double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) || !double.IsFinite(v) || v < MinimumK || v > MaximumK) return (false, null);
        return (true, v);
    }

    /// <summary>Whether the dialog's K must be written into the preset: a value is given and differs from the preset's own, or the
    /// preset does not switch pressure advance on (unknown counts as off).</summary>
    public static bool KNeedsSave(DeviceFilamentChoice choice, double? k) =>
        k is { } v && (choice.PressureAdvance is not { } old || old != v || choice.PressureAdvanceEnabled != true);

    /// <summary>A pressure_advance line: one K for every column, or null (absent or columns differ), and the column count.</summary>
    internal static (double? K, int Items) ReadK(string? line)
    {
        if (line is null) return (null, 1);
        var parts = ParameterValues.Items(line);
        var read = parts.Select(x => double.TryParse(x.Trim().Trim('"'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : (double?)null).ToArray();
        return (read.Length > 0 && read.All(x => x is not null) && read.Distinct().Count() == 1 ? read[0] : null, Math.Max(1, parts.Length));
    }

    /// <summary>The preset shown for a head: the remembered one while it is still listed and the printer still reports its vendor /
    /// type / sub type; else the one the filament sync picks; else null.</summary>
    public static DeviceFilamentChoice? Shown(IReadOnlyList<DeviceFilamentChoice> listed, DeviceFilamentMemory? remembered, HeadFilament? head,
        PresetCatalog? catalog, string? printer)
    {
        if (head is null) return null;
        bool Same(string? a, string? b) => string.Equals((a ?? "").Trim(), (b ?? "").Trim(), StringComparison.OrdinalIgnoreCase);
        if (remembered is not null && listed.FirstOrDefault(c => c.Name == remembered.Preset) is { } kept
            && Same(remembered.Vendor, head.Vendor) && Same(remembered.Type, head.Type) && Same(remembered.SubType, head.SubType))
            return kept;
        var entry = FilamentSyncService.MachineEntries(new PrinterStatusSnapshot(PrintJobState.Unknown, null, null, null, null, null, null, null, null, null, null, null, null,
            [], [], null, null) { Filaments = [head with { Head = 0 }] }).FirstOrDefault();
        if (entry is null || entry.IsNone) return null;
        return FilamentSyncService.ResolvePreset(catalog, printer, entry.Name, entry.Type) is { } name ? listed.FirstOrDefault(c => c.Name == name) : null;
    }

    public static string KValue(double k, int items) =>
        string.Join(',', Enumerable.Repeat(k.ToString("R", CultureInfo.InvariantCulture), Math.Max(1, items)));

    private static string Vendor(PresetEntry entry, string name) =>
        entry.FilamentVendor is { } v ? v.Trim().Trim('"') : FirstWord(name);
    private static string FirstWord(string name) { var space = name.IndexOf(' ', StringComparison.Ordinal); return space > 0 ? name[..space] : name; }
    private static string Clean(string? text) => (text ?? "").Trim().Trim('"');
    private static string? StringValue(IReadOnlyDictionary<string, string> values, string key) =>
        values.TryGetValue(key, out var raw) && ParameterValues.RawStringItems(raw) is { Length: > 0 } items && ParameterValues.StringValue(items[0]).Trim() is { Length: > 0 } text ? text : null;
}
