using System;
using System.Collections.Generic;
using System.IO;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Macro;

namespace SlicerNet.Core.Config;

/// <summary>Why a vendor's presets cannot be served; <see cref="Code"/> is the message code.</summary>
public sealed class PresetLibraryException(string code, string message, Exception? inner = null) : Exception(message, inner)
{
    public const string InvalidVendor = "E-PRS-VENDOR";
    public const string VendorMissing = "E-PRS-VENDOR-MISSING";
    public const string VendorInvalid = "E-PRS-VENDOR-INVALID";

    public string Code { get; } = code;
}

/// <summary>
/// The Worker's preset library: a stateless service over a profiles root that loads one vendor's system presets with the CLI's loader and resolver
/// and caches them for the process lifetime, as the original bridge does. It holds no selection; that lives in the document session.
/// </summary>
public sealed class PresetLibrary(string profilesRoot)
{
    private readonly object gate = new();
    private readonly Dictionary<string, VendorPresets> vendors = new(StringComparer.Ordinal);

    public string ProfilesRoot { get; } = profilesRoot ?? throw new ArgumentNullException(nameof(profilesRoot));

    /// <summary>
    /// The vendor's presets. Throws <see cref="PresetLibraryException"/> when the name is not a plain file stem, the index is missing,
    /// or any listed preset fails to load (a vendor with a broken profile fails whole, as in the original).
    /// </summary>
    public VendorPresets Vendor(string vendor)
    {
        ArgumentNullException.ThrowIfNull(vendor);
        if (vendor.Length == 0 || vendor is "." or ".." || vendor.IndexOfAny(['/', '\\', ':']) >= 0)
        {
            throw new PresetLibraryException(PresetLibraryException.InvalidVendor, "Invalid vendor identity");
        }

        lock (gate)
        {
            if (vendors.TryGetValue(vendor, out VendorPresets? cached))
            {
                return cached;
            }
        }

        VendorFiles files;
        try
        {
            files = PresetFiles.LoadVendor(ProfilesRoot, vendor)
                ?? throw new PresetLibraryException(PresetLibraryException.VendorMissing, "Bundled vendor manifest not found");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new PresetLibraryException(PresetLibraryException.VendorInvalid, "Vendor preset tree contains invalid profiles", e);
        }

        PresetTree tree = PresetResolver.Resolve(files.Sources);
        if (tree.Unavailable.Count != 0)
        {
            UnavailablePreset u = tree.Unavailable[0];
            throw new PresetLibraryException(PresetLibraryException.VendorInvalid, "Vendor preset tree contains invalid profiles (" + u.Name + ": " + u.Code + ")");
        }

        // 读不出的文件（坏 JSON、缺名字）不进 Unavailable，只记错误诊断并跳过；同样整包失败，不缓存残缺目录。
        foreach (ConfigDiagnostic d in tree.Diagnostics)
        {
            if (d.IsError)
            {
                throw new PresetLibraryException(PresetLibraryException.VendorInvalid, "Vendor preset tree contains invalid profiles (" + d.Scope + ": " + d.Code + ")");
            }
        }

        var loaded = new VendorPresets(vendor, tree, files.Models);
        lock (gate)
        {
            // 两个请求同时首次加载时取先放进去的那份，结果相同。
            return vendors.TryAdd(vendor, loaded) ? loaded : vendors[vendor];
        }
    }
}

/// <summary>One vendor's system presets: instantiable presets per category in UTF-8 byte order, their compatibility with each printer
/// and each printer's default filament slots; computed once, immutable.</summary>
public sealed class VendorPresets
{
    private readonly Dictionary<string, string[]> compatiblePrinters = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string[]> compatibleFilaments = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string[]> defaultFilaments = new(StringComparer.Ordinal);
    private readonly HashSet<string> userKeys;

    internal VendorPresets(string vendor, PresetTree tree, IReadOnlyList<VendorModel> models, HashSet<string>? userKeys = null)
    {
        this.userKeys = userKeys ?? [];
        Vendor = vendor;
        Tree = tree;
        Models = models;
        Printers = Instantiable(tree, PresetCategory.Machine);
        Processes = Instantiable(tree, PresetCategory.Process);
        Filaments = Instantiable(tree, PresetCategory.Filament);

        var diagnostics = new ConfigDiagnostics();
        var processPrinters = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var filamentPrinters = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (ResolvedPreset printer in Printers)
        {
            compatiblePrinters[Key(printer)] = [printer.Name];
            foreach (ResolvedPreset process in Processes)
            {
                if (CompatibleWith(process, printer, diagnostics))
                {
                    Add(processPrinters, process.Name, printer.Name);
                }
            }

            var filaments = new List<string>();
            foreach (ResolvedPreset filament in Filaments)
            {
                if (CompatibleWith(filament, printer, diagnostics))
                {
                    filaments.Add(filament.Name);
                    Add(filamentPrinters, filament.Name, printer.Name);
                }
            }

            compatibleFilaments[printer.Name] = [.. filaments];
            defaultFilaments[printer.Name] = DefaultSlots(printer, filaments);
        }

        foreach (ResolvedPreset p in Processes)
        {
            compatiblePrinters[Key(p)] = ExplicitOrder(p, processPrinters.TryGetValue(p.Name, out List<string>? l) ? l : []);
        }

        foreach (ResolvedPreset f in Filaments)
        {
            compatiblePrinters[Key(f)] = ExplicitOrder(f, filamentPrinters.TryGetValue(f.Name, out List<string>? l) ? l : []);
        }
    }

    /// <summary>有显式 <c>compatible_printers</c> 的预设按该列表的次序排（原版目录放 opt->values 原样）；不在列表里的排在后面（保持原次序）。</summary>
    private static string[] ExplicitOrder(ResolvedPreset preset, List<string> printers)
    {
        if (preset.Document.Get(PresetCompatibility.CompatiblePrinters) is not { Shape: ValueShape.Vector, Elements.Count: > 0 } list)
        {
            return [.. printers];
        }

        var rank = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < list.Elements.Count; i++)
        {
            rank.TryAdd(list.Elements[i], i);
        }

        string[] ordered = [.. printers];
        Collections.StableSort.Sort(ordered.AsSpan(), Comparer<string>.Create((a, b) =>
            (rank.TryGetValue(a, out int x) ? x : int.MaxValue).CompareTo(rank.TryGetValue(b, out int y) ? y : int.MaxValue)));
        return ordered;
    }

    public string Vendor { get; }

    /// <summary>
    /// These presets with the user printer and filament presets of <paramref name="directory"/> added, compatibility and default slots
    /// recomputed. User processes are not added.
    /// A preset needing per-variant column matching (<see cref="UserPreset.NeedsColumnMapping"/>, not done here) is left out and added
    /// to <paramref name="needsColumnMapping"/>.
    /// </summary>
    public VendorPresets WithUserPresets(string directory, ICollection<(PresetCategory Category, string Name)>? needsColumnMapping = null) =>
        With(UserPresetOverlay(directory, needsColumnMapping));

    /// <summary>The user printer and filament presets <see cref="WithUserPresets"/> adds (before the name check of <see cref="PresetTree.With"/>).</summary>
    public IReadOnlyList<ResolvedPreset> UserPresetOverlay(string directory, ICollection<(PresetCategory Category, string Name)>? needsColumnMapping = null)
    {
        ArgumentNullException.ThrowIfNull(directory);
        UserPresetSet set = UserPresets.Load(this, directory);
        var extra = new List<ResolvedPreset>();
        foreach (UserPreset u in (IEnumerable<UserPreset>)[.. set.Printers, .. set.Filaments])
        {
            if (u.NeedsColumnMapping)
            {
                needsColumnMapping?.Add((u.Preset.Category, u.Preset.Name));
            }
            else
            {
                extra.Add(u.Preset);
            }
        }

        return extra;
    }

    /// <summary>These presets with <paramref name="extra"/> added where the tree does not resolve the name already (<see cref="PresetTree.With"/>); the same instance when nothing is given.</summary>
    internal VendorPresets With(IReadOnlyCollection<ResolvedPreset> extra)
    {
        var added = new List<ResolvedPreset>();
        var keys = new HashSet<string>(userKeys, StringComparer.Ordinal);
        foreach (ResolvedPreset p in extra)
        {
            if (Tree.Find(p.Category, p.Name) is null && keys.Add(Key(p)))
            {
                added.Add(p);
            }
        }

        return added.Count == 0 ? this : new VendorPresets(Vendor, Tree.With(added), Models, keys);
    }

    public PresetTree Tree { get; }

    public IReadOnlyList<VendorModel> Models { get; }

    public IReadOnlyList<ResolvedPreset> Printers { get; }

    public IReadOnlyList<ResolvedPreset> Processes { get; }

    public IReadOnlyList<ResolvedPreset> Filaments { get; }

    /// <summary>The printers a preset is compatible with (explicit list or condition, never the raw list); a printer lists itself.
    /// Printer order.</summary>
    public IReadOnlyList<string> CompatiblePrinters(ResolvedPreset preset) => compatiblePrinters.GetValueOrDefault(Key(preset), []);

    /// <summary>The filaments compatible with a printer, in filament order.</summary>
    public IReadOnlyList<string> CompatibleFilaments(ResolvedPreset printer) => compatibleFilaments.GetValueOrDefault(printer.Name, []);

    /// <summary>
    /// A printer's default filament slots, as the original bridge's catalog computes them: the compatible presets its
    /// <c>default_filament_profile</c> names; when none, the first compatible of its model's <c>default_materials</c>; when none, the first
    /// compatible filament; then topped up to the nozzle count with the last one. Empty when no filament is compatible.
    /// </summary>
    public IReadOnlyList<string> DefaultFilaments(ResolvedPreset printer) => defaultFilaments.GetValueOrDefault(printer.Name, []);

    /// <summary>The value's single-line text (the original's <c>serialize()</c>); the original default when the preset leaves the key out; null for unknown keys.</summary>
    public static string? Text(ResolvedPreset preset, string key)
    {
        ArgumentNullException.ThrowIfNull(preset);
        if (preset.Document.TryGet(key, out ConfigValue? v))
        {
            return ConfigLineFormat.ToLineText(key, v);
        }

        return LixDefaults.TryGet(key, out LixDefaults.Entry e) ? e.Default : null;
    }

    /// <summary>A string key's raw value (no config-text escaping; the original's <c>opt_string</c> / <c>ConfigOptionString::value</c>); empty when absent.</summary>
    public static string RawString(ResolvedPreset preset, string key)
    {
        ArgumentNullException.ThrowIfNull(preset);
        return preset.Document.TryGet(key, out ConfigValue? v) && v.Shape != ValueShape.Vector ? v.Text : string.Empty;
    }

    /// <summary>A vector key's element count (the default's when the preset leaves the key out); 0 when unknown.</summary>
    public static int Count(ResolvedPreset preset, string key)
    {
        if (preset.Document.TryGet(key, out ConfigValue? v))
        {
            return v.Count;
        }

        return LixDefaults.TryGet(key, out LixDefaults.Entry e) ? e.Default.Split(',').Length : 0;
    }

    /// <summary>A string-vector key's elements (none when absent from the preset and its default is empty).</summary>
    public static IReadOnlyList<string> Strings(ResolvedPreset preset, string key) =>
        preset.Document.TryGet(key, out ConfigValue? v) ? (v.Shape == ValueShape.Vector ? v.Elements : [v.Text]) : [];

    private string[] DefaultSlots(ResolvedPreset printer, List<string> compatible)
    {
        var allowed = new HashSet<string>(compatible, StringComparer.Ordinal);
        var defaults = new List<string>();
        void Take(string name)
        {
            if (Tree.Find(PresetCategory.Filament, name) is { } found && allowed.Contains(found.Name))
            {
                defaults.Add(found.Name);
            }
        }

        foreach (string name in Strings(printer, "default_filament_profile"))
        {
            Take(name);
        }

        if (defaults.Count == 0 && RawString(printer, "printer_model") is { Length: > 0 } model)
        {
            foreach (VendorModel m in Models)
            {
                if (m.ModelId == model || m.Name == model)
                {
                    foreach (string material in m.DefaultMaterials)
                    {
                        Take(material);
                        if (defaults.Count != 0)
                        {
                            break;
                        }
                    }
                }
            }
        }

        if (defaults.Count == 0 && compatible.Count != 0)
        {
            defaults.Add(compatible[0]);
        }

        int nozzles = Math.Max(1, Count(printer, "nozzle_diameter"));
        while (defaults.Count != 0 && defaults.Count < nozzles)
        {
            defaults.Add(defaults[^1]);
        }

        return [.. defaults];
    }

    private static string Key(ResolvedPreset p) => ((int)p.Category).ToString(System.Globalization.CultureInfo.InvariantCulture) + "\0" + p.Name;

    /// <summary>Whether <paramref name="preset"/> was added from a user directory (<see cref="With"/>), not a system preset of the vendor.</summary>
    public bool IsUserPreset(ResolvedPreset preset) => userKeys.Contains(Key(preset));

    /// <summary>Compatibility with <paramref name="printer"/>; a user printer with a system parent also matches through the parent
    /// (original is_compatible_with_printer).</summary>
    public bool CompatibleWith(ResolvedPreset subject, ResolvedPreset printer, ConfigDiagnostics diagnostics) =>
        PresetCompatibility.WithPrinter(subject, printer, printerIsSystem: !IsUserPreset(printer), PresetConditions.Evaluator, diagnostics).Compatible;

    private static void Add(Dictionary<string, List<string>> map, string key, string value)
    {
        if (!map.TryGetValue(key, out List<string>? list))
        {
            map[key] = list = [];
        }

        list.Add(value);
    }

    private static ResolvedPreset[] Instantiable(PresetTree tree, PresetCategory category)
    {
        var list = new List<ResolvedPreset>();
        foreach (ResolvedPreset p in tree.Presets)
        {
            if (p.Category == category && p.Instantiable)
            {
                list.Add(p);
            }
        }

        ResolvedPreset[] sorted = [.. list];
        StableSort.Sort(sorted, Comparer<ResolvedPreset>.Create((a, b) => Utf8Order.Instance.Compare(a.Name, b.Name)));
        return sorted;
    }
}
