using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

public sealed record U1ConversionSlot(int Slot, string From, string Type, string Colour, string To, bool TypeMatched);
/// <summary>What a cross-vendor conversion did. <paramref name="Placements"/>: where each plate went (one entry per U1 plate,
/// at most 36); null when the placement was not checked.</summary>
public sealed record U1ConversionReport(string FromPrinter, string ToPrinter, string FromProcess, string ToProcess,
    string LayerHeight, bool LayerHeightEdited, IReadOnlyList<U1ConversionSlot> Slots, int SourcePlates,
    IReadOnlyList<string>? ProcessCarried = null, IReadOnlyList<string>? ProcessSkipped = null, IReadOnlyList<U1PlatePlacement>? Placements = null,
    IReadOnlyList<U1FilamentMergeGroup>? Merges = null, IReadOnlyList<U1SolidShellAdjustment>? SolidShellAdjustments = null);
public sealed record U1SolidShellAdjustment(string ObjectName, string Key, string SourceValue, int Layers);
public sealed record U1ConversionOutcome(ErrorCode ErrorCode, U1ConversionReport? Report, string? Message);

// Cross-vendor 3MF to the U1. The project printer switch cannot carry it (a nozzle count change is refused), so a U1 scene is built:
// the plates are imported as geometry (filament numbers, parts and painting kept), then U1 presets are selected (printer by nozzle
// diameter, process by layer height, each slot the U1 filament of the source type) and the source colours set. All is decided
// before the scene is published, so a failed conversion fails the open and the current document stays. More filaments than U1 heads
// are merged first (U1FilamentMerge.cs).
public sealed partial class EditorSession
{
    public const string U1Vendor = "Snapmaker";
    private static readonly string[] U1Nozzles = ["0.4", "0.2", "0.6", "0.8"];

    /// <summary>The conversion run by the last successful open: null when the opened file needed none. A conversion that fails
    /// fails the open (see <see cref="LastU1ConversionFailure"/>).</summary>
    public U1ConversionOutcome? LastU1Conversion { get; private set; }

    /// <summary>The source project's settings a conversion reads (Metadata/project_settings.config).</summary>
    /// <param name="ProcessEdits">The process keys the project changed from its system process with their values: one item, or
    /// one per print_extruder_id column.</param>
    /// <param name="ExtruderIds">print_extruder_id: the 1-based nozzle of each process column.</param>
    /// <param name="ExtruderVariants">print_extruder_variant of each process column (Standard / High Flow).</param>
    /// <param name="FilamentNozzles">filament_map: the 1-based nozzle each filament printed with.</param>
    /// <param name="Bed">The source printer's printable_area bounds: its plate grid.</param>
    /// <param name="TowerX">wipe_tower_x: the tower corner of each source plate (plate coordinates).</param>
    /// <param name="TowerY">wipe_tower_y, as <paramref name="TowerX"/>.</param>
    /// <param name="SupportFlags">filament_is_support per filament ("1" = a support material).</param>
    /// <param name="FilamentIds">filament_ids per filament (Bambu support materials are "GFS..").</param>
    public sealed record ForeignProjectSettings(string Printer, string Process, string Nozzle, string LayerHeight,
        string[] Filaments, string[] Types, string[] Colours, int Plates,
        IReadOnlyDictionary<string, string[]>? ProcessEdits = null, string[]? ExtruderIds = null, string[]? ExtruderVariants = null,
        string[]? FilamentNozzles = null, BedRect? Bed = null, string[]? TowerX = null, string[]? TowerY = null,
        string[]? SupportFlags = null, string[]? FilamentIds = null)
    {
        /// <summary>Whether source filament <paramref name="index"/> (0-based) is a support material: its filament_is_support, else a
        /// Bambu support filament_id ("GFS.."), else a "Support" word in its preset name.</summary>
        public bool IsSupport(int index)
        {
            if (SupportFlags is { } flags && index < flags.Length && flags[index] is "1" or "0") return flags[index] == "1";
            if (FilamentIds is { } ids && index < ids.Length && ids[index].StartsWith("GFS", StringComparison.Ordinal)) return true;
            return index < Filaments.Length && NamesSupport(Filaments[index]);
        }

        /// <summary>The source value of <paramref name="key"/> for nozzle <paramref name="nozzle"/> (1-based): its Standard column
        /// when the value is laid out per print_extruder_id column, else the single value.</summary>
        public string? ProcessValue(string key, string nozzle)
        {
            if (ProcessEdits is null || !ProcessEdits.TryGetValue(key, out var items) || items.Length == 0) return null;
            if (ExtruderIds is not { } ids || items.Length != ids.Length) return items[0];
            var columns = Enumerable.Range(0, ids.Length).Where(i => ids[i] == nozzle).ToArray();
            if (columns.Length == 0) return items[0];
            var standard = columns.FirstOrDefault(i => ExtruderVariants is { } v && i < v.Length && v[i].Contains("Standard", StringComparison.Ordinal), columns[0]);
            return items[standard];
        }
    }

    public static ForeignProjectSettings? ReadForeignProjectSettings(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        var entry = zip.GetEntry("Metadata/project_settings.config");
        if (entry is null || entry.Length > 24 * 1024 * 1024) return null;
        using var stream = entry.Open();
        using var doc = JsonDocument.Parse(stream);
        var root = doc.RootElement;
        string S(string key) => root.TryGetProperty(key, out var v) ? v.ValueKind == JsonValueKind.String ? v.GetString()! :
            v.ValueKind == JsonValueKind.Array && v.GetArrayLength() > 0 && v[0].ValueKind == JsonValueKind.String ? v[0].GetString()! : "" : "";
        string[] A(string key) => root.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString()! : x.ToString()).ToArray() : [];
        var plates = 0;
        if (zip.GetEntry("Metadata/model_settings.config") is { Length: < 64 * 1024 * 1024 } settings)
        {
            using var reader = new StreamReader(settings.Open());
            var xml = reader.ReadToEnd();
            for (var i = xml.IndexOf("<plate>", StringComparison.Ordinal); i >= 0; i = xml.IndexOf("<plate>", i + 7, StringComparison.Ordinal)) plates++;
        }
        // The project's own process changes (the "different_settings_to_system" of the print preset).
        var edits = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var diffs = A("different_settings_to_system");
        if (diffs.Length > 0)
            foreach (var key in diffs[0].Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (root.TryGetProperty(key, out var value))
                    edits[key] = value.ValueKind == JsonValueKind.Array ? A(key) : [value.ValueKind == JsonValueKind.String ? value.GetString()! : value.ToString()];
        // Colour-layer geometry is meaningful even when it equals the source printer's defaults and is absent from its diff. U1
        // defaults must not change a layered picture's colour depths.
        foreach (var key in new[] { "initial_layer_print_height", "top_shell_layers", "bottom_shell_layers",
            "top_shell_thickness", "bottom_shell_thickness", "sparse_infill_density", "wall_loops" })
            if (root.TryGetProperty(key, out var value))
                edits[key] = value.ValueKind == JsonValueKind.Array ? A(key)
                    : [value.ValueKind == JsonValueKind.String ? value.GetString()! : value.ToString()];
        // printable_area: a point list ("0x0", "340x0", ...) in a project, one string in a session configuration.
        var area = root.TryGetProperty("printable_area", out var printable) && printable.ValueKind == JsonValueKind.String
            ? printable.GetString()! : string.Join(',', A("printable_area"));
        return new(S("printer_settings_id"), S("print_settings_id"), S("nozzle_diameter"), S("layer_height"),
            A("filament_settings_id"), A("filament_type"), A("filament_colour"), Math.Max(1, plates),
            edits, A("print_extruder_id"), A("print_extruder_variant"), A("filament_map"), AreaBounds(area), A("wipe_tower_x"), A("wipe_tower_y"),
            A("filament_is_support"), A("filament_ids"));
    }

    // WriteRemapped changes geometry material IDs, not the source project presets. Keep the reference identities in the same
    // merged head order as the selected conversion sources.
    internal static ProjectColourSource RemapColourSource(ProjectColourSource original,ForeignProjectSettings merged)
        =>original with{Filaments=merged.Filaments.Select((name,i)=>
        {
            var type=i<merged.Types.Length?merged.Types[i]:"";var colour=i<merged.Colours.Length?merged.Colours[i]:"";
            return new ColourSourceFilament(name,type,colour,original.Filaments.FirstOrDefault(f=>f.Name==name&&f.Type==type&&f.Colour==colour)?.Vendor??"");
        }).ToArray()};

    public static string U1PrinterFor(string? nozzle)
    {
        var n = double.TryParse(nozzle?.Split(',')[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
            ? U1Nozzles.FirstOrDefault(x => Math.Abs(double.Parse(x, CultureInfo.InvariantCulture) - d) < 1e-6) : null;
        return "Snapmaker U1 (" + (n ?? "0.4") + " nozzle)";
    }

    public static bool IsU1Printer(string? printer) => printer is not null && printer.StartsWith("Snapmaker U1", StringComparison.Ordinal);

    /// <summary>Automatic cross-machine conversion follows the declared machine, never the producer application. Third-party U1
    /// files can legitimately retain BambuStudio metadata after conversion.</summary>
    public static bool IsBambuPrinter(string? printer) => printer is not null
        && (printer.StartsWith("Bambu Lab ", StringComparison.OrdinalIgnoreCase)
            || printer.StartsWith("Bambu ", StringComparison.OrdinalIgnoreCase)
            || printer.StartsWith("BBL ", StringComparison.OrdinalIgnoreCase));

    public const string U1UncomposedProjectWarning = "This U1 project has inconsistent embedded presets. Its original settings and geometry were loaded without conversion. Select a valid U1 preset before slicing.";

    /// <summary>Shown after <see cref="U1FallbackSelection"/> replaced incomplete embedded presets.</summary>
    public const string U1FallbackPresetsWarning = "This U1 project's embedded presets are incomplete, so the closest Snapmaker U1 system presets were selected and the project's own settings kept on top of them. Check the printer, process and filament presets before printing.";

    /// <summary>A U1 project whose embedded presets cannot be rebuilt: like the original, which skips a project preset without a parent,
    /// select U1 system presets (the same name, else the closest cross-vendor pick); the project's own values are configured on top.
    /// Null when no U1 printer matches or there are more filaments than the printer takes.</summary>
    public static PresetSelection? U1FallbackSelection(PresetCatalog catalog, ForeignProjectSettings source)
    {
        var printer = IsU1Printer(source.Printer) && catalog.Printers.Any(p => p.Name == source.Printer) ? source.Printer : U1PrinterFor(source.Nozzle);
        var entry = catalog.Printers.FirstOrDefault(p => p.Name == printer);
        if (entry is null) return null;
        var count = Math.Max(1, Math.Max(source.Colours.Length, source.Filaments.Length));
        if (count > Math.Max(1, entry.MaxFilaments ?? 4)) return null;
        var heads = Math.Max(1, entry.NozzleCount ?? 1);
        var slotCount = Math.Max(count, heads);
        var allowed = (entry.CompatibleFilaments ?? []).ToHashSet(StringComparer.Ordinal);
        var fallbackFilament = entry.DefaultFilaments?.FirstOrDefault() ?? entry.CompatibleFilaments?.FirstOrDefault() ?? "";
        var filaments = new string[slotCount];
        var colours = new string[slotCount];
        var maps = new int[slotCount];
        for (int i = 0; i < slotCount; i++)
        {
            var from = i < source.Filaments.Length ? source.Filaments[i] : "";
            var type = i < source.Types.Length ? source.Types[i] : "";
            var colour = i < source.Colours.Length ? source.Colours[i] : "";
            filaments[i] = i >= count ? (i > 0 ? filaments[i - 1] : fallbackFilament)
                : allowed.Contains(from) ? from
                : (type.Length == 0 ? null : PickU1Filament(catalog, printer, type, from, source.IsSupport(i))) ?? fallbackFilament;
            colours[i] = colour.Length > 0 ? colour : FilamentSlots.NextColour(colours.Take(i).Where(x => x is not null)!);
            maps[i] = source.FilamentNozzles is { } map && i < map.Length && int.TryParse(map[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var head)
                && head >= 1 && head <= heads ? head : Math.Min(i + 1, heads);
        }
        if (filaments.Any(f => f.Length == 0)) return null;
        var process = catalog.Processes.FirstOrDefault(p => p.Name == source.Process && p.CompatibleWith(printer))?.Name
            ?? PickU1Process(catalog, printer, source.LayerHeight).Process;
        if (process.Length == 0) return null;
        return new PresetSelection(U1Vendor, printer, process, filaments, maps, new int[slotCount],
            ProjectOverrides: new(StringComparer.Ordinal) { ["filament_colour"] = string.Join(';', colours) });
    }

    /// <summary>The U1 filament for a slot: compatible with <paramref name="printer"/>, same filament type, and a support preset
    /// ("Support For PLA") only for a support source (<paramref name="sourceIsSupport"/>; a support source takes a support preset of the
    /// type when there is one). Among those, like the original when it switches printer (PresetBundle::update_compatible,
    /// PreferedFilamentsProfileMatch: an alias match always wins), the preset of the same name without its "@printer" part
    /// ("Generic PLA @0.2 nozzle" takes "Generic PLA @U1 0.2 nozzle"). Otherwise (own ranking, D-PRJ-015): the one naming the source's
    /// series words (e.g. "Matte", "Silk"; "Basic" counts as plain), then the one with fewest series words of its own, then the
    /// source's own vendor, Snapmaker, Generic, other vendors, then the shortest name. Null when no compatible filament has the type.</summary>
    public static string? PickU1Filament(PresetCatalog catalog, string printer, string type, string sourceName, bool sourceIsSupport = false)
    {
        var allowed = (catalog.Printers.FirstOrDefault(p => p.Name == printer)?.CompatibleFilaments ?? []).ToHashSet(StringComparer.Ordinal);
        var typed = catalog.Filaments.Where(f => allowed.Contains(f.Name) && string.Equals(f.FilamentType, type, StringComparison.OrdinalIgnoreCase)).ToArray();
        var support = typed.Where(f => NamesSupport(f.Name)).ToArray();
        var candidates = sourceIsSupport && support.Length > 0 ? support : typed.Except(support).ToArray();
        if (candidates.Length == 0) return null;
        var alias = Alias(sourceName);
        if (alias.Length > 0 && candidates.Where(f => Alias(f.Name).Equals(alias, StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f.Name.Length).ThenBy(f => f.Name, StringComparer.Ordinal).FirstOrDefault() is { } same)
            return same.Name;
        var words = SeriesWords(sourceName, type).Where(w => !w.Equals("Basic", StringComparison.OrdinalIgnoreCase)).ToArray();
        var sourceVendor = sourceName.Split(' ', 2)[0];
        int Vendor(string name) => sourceVendor.Length > 0 && name.StartsWith(sourceVendor + " ", StringComparison.OrdinalIgnoreCase) ? 0
            : name.StartsWith("Snapmaker ", StringComparison.Ordinal) ? 1 : name.StartsWith("Generic ", StringComparison.Ordinal) ? 2 : 3;
        int Missing(string name) { var own = SeriesWords(name, type); return words.Count(w => !own.Contains(w, StringComparer.OrdinalIgnoreCase)); }
        int Extra(string name) => SeriesWords(name, type).Count(w => !w.Equals("Basic", StringComparison.OrdinalIgnoreCase)
            && !words.Contains(w, StringComparer.OrdinalIgnoreCase));
        return candidates.OrderBy(f => Missing(f.Name)).ThenBy(f => Extra(f.Name)).ThenBy(f => Vendor(f.Name)).ThenBy(f => f.Name.Length)
            .ThenBy(f => f.Name, StringComparer.Ordinal).First().Name;
    }

    // The original's preset alias: the name before "@", trimmed (PresetBundle::load_vendor_configs_from_json).
    private static string Alias(string name) => name.Split('@')[0].Trim();

    // A support material preset by its name: "Generic Support For PLA @U1", "Bambu Support W @BBL X1C".
    private static bool NamesSupport(string name) => name.Split('@')[0].Split(' ', StringSplitOptions.RemoveEmptyEntries)
        .Any(w => w.Equals("Support", StringComparison.OrdinalIgnoreCase));

    /// <summary>The U1 process for a layer height: compatible with <paramref name="printer"/>, same layer height, a "Standard" one
    /// first; else the printer's default process. The bool tells whether the layer height matched.</summary>
    public static (string Process, bool Matched) PickU1Process(PresetCatalog catalog, string printer, string layerHeight)
    {
        var entry = catalog.Printers.FirstOrDefault(p => p.Name == printer);
        var fallback = entry?.DefaultProcess ?? catalog.Processes.FirstOrDefault(p => p.CompatibleWith(printer))?.Name ?? "";
        if (!double.TryParse(layerHeight, NumberStyles.Float, CultureInfo.InvariantCulture, out var wanted)) return (fallback, false);
        var same = catalog.Processes.Where(p => p.CompatibleWith(printer)
            && double.TryParse(p.LayerHeight, NumberStyles.Float, CultureInfo.InvariantCulture, out var h) && Math.Abs(h - wanted) < 1e-6).ToArray();
        if (same.Length == 0) return (fallback, false);
        return (same.OrderBy(p => p.Name.Contains("Standard", StringComparison.Ordinal) ? 0 : 1).ThenBy(p => p.Name, StringComparer.Ordinal).First().Name, true);
    }

    private static double? BedDepth(string configurationJson) => PrintableArea(configurationJson)?.Height;

    // "Bambu PLA Basic @BBL H2D" -> ["Basic"]: the words after the type, before the "@printer" part, without nozzle words.
    private static string[] SeriesWords(string name, string type)
    {
        var words = name.Split('@')[0].Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var at = Array.FindIndex(words, w => string.Equals(w, type, StringComparison.OrdinalIgnoreCase));
        return words.Skip(at < 0 ? 1 : at + 1).Select(w => w.Trim('+', '-', '(', ')')).Where(w => w.Length > 0
            && !w.Equals("nozzle", StringComparison.OrdinalIgnoreCase) && !double.TryParse(w, NumberStyles.Float, CultureInfo.InvariantCulture, out _)).ToArray();
    }

    public const string U1ConversionCancelled = "The conversion to the Snapmaker U1 was cancelled.";

    /// <summary>Asked during a conversion when the project uses more filaments than the U1 has tool heads: the 0-based head of
    /// each source filament (see <see cref="U1FilamentMerge.Validate"/>), or null to cancel the open. Null provider: the default
    /// mapping (<see cref="U1FilamentMerge.DefaultHeads"/>).</summary>
    public Func<U1FilamentMergeRequest, Task<int[]?>>? FilamentMergeProvider { get; set; }

    /// <summary>Why the last open's conversion failed (the open failed and the previous document stayed); null when the last open
    /// converted nothing or converted successfully.</summary>
    public U1ConversionOutcome? LastU1ConversionFailure { get; private set; }

    private sealed record U1ConversionPlan(ForeignProjectSettings Source, string Printer, string Process, bool LayerMatched,
        PresetSelection Selection, IReadOnlyList<U1ConversionSlot> Slots, int Count, IReadOnlyList<U1FilamentMergeGroup>? Merges,
        string? MergedInput, string? MergedSha);

    private async Task<KernelResult<PresetCatalog>> ReadPresetCatalogAsync(string vendor)
    {
        var response = await worker.RequestAsync("presets", new { vendor });
        if (response.ErrorCode != ErrorCode.Success || response.Data is null) return new(response.ErrorCode, null, response.Message);
        try
        {
            var catalog = response.Data.Value.Deserialize<PresetCatalog>(WorkerProtocol.JsonOptions);
            return catalog is { SchemaVersion: 1 } ? new(ErrorCode.Success, catalog) : new(ErrorCode.ProtocolMismatch, null, "Unsupported preset catalog.");
        }
        catch (JsonException ex) { return new(ErrorCode.ConfigurationInvalid, null, ex.Message); }
    }

    private async Task<PresetSelection?> U1FallbackRequestAsync(string projectPath)
    {
        ForeignProjectSettings? source;
        try { source = ReadForeignProjectSettings(projectPath); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException) { return null; }
        if (source is null) return null;
        var catalog = await ReadPresetCatalogAsync(U1Vendor);
        return catalog.ErrorCode == ErrorCode.Success && catalog.Value is { } u1 && U1FallbackSelection(u1, source) is { } selection
            ? WithNozzleRules(selection) : null;
    }

    /// <summary>Presets for the U1 project the engine holds whose embedded ones cannot be rebuilt, and the project's own values back on top
    /// of them as parameter edits, as the original does when it skips such a preset. <paramref name="readByHeadRules"/>: the engine then
    /// still names the presets of a project whose list of parents alone is damaged, and those are chosen. Else, or when they are refused,
    /// the closest U1 system presets stand in and the warning says so. Without presets the project stays as the engine read it.</summary>
    private async Task<(PresetState? Presets, string? BaselineJson, string? Warning)> PresetsForDamagedProjectAsync(string projectPath, bool readByHeadRules)
    {
        async Task<PresetState?> ChosenAsync(PresetSelection request)
        {
            var selected = await worker.RequestAsync("select-presets", request);
            var resolved = selected.ErrorCode == ErrorCode.Success ? await worker.RequestAsync("selection", new { }) : selected;
            if (resolved.ErrorCode == ErrorCode.Success && resolved.Data is { ValueKind: JsonValueKind.Object } selection)
                return new(FilamentSlots.AdoptNativeSlots(request, selection), selection);
            Diagnostics.AppLog.Warning("project-open", "presets of a damaged project refused (" + request.Process + "): " + resolved.ErrorCode + ": " + resolved.Message);
            return null;
        }

        var read = await worker.RequestAsync("configuration", new { });
        var own = read.ErrorCode == ErrorCode.Success && read.Data is { ValueKind: JsonValueKind.Object } values ? values.GetRawText() : null;
        PresetState? chosen = null;
        if (readByHeadRules && own is not null && (await HeldSelectionAsync(lifetime.Token)).Value is { } held)
        {
            PresetSelection? named = null;
            // Without the changes it lists: they are among its own values, which all follow below.
            try { named = ReopenedSelection(held, own) with { PrinterOverrides = null, ProcessOverrides = null }; }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or InvalidDataException)
            { Diagnostics.AppLog.Warning("project-open", "presets of a damaged project not readable: " + ex.Message); }
            if (named is not null) chosen = await ChosenAsync(named);
        }
        var warning = chosen is null ? U1FallbackPresetsWarning : null;
        if (chosen is null && await U1FallbackRequestAsync(projectPath) is { } closest) chosen = await ChosenAsync(closest);
        if (chosen is null) return (null, null, U1UncomposedProjectWarning);

        if (own is null) return (chosen, null, ImportWarning(RestoreSettingsWarning, read.ErrorCode == ErrorCode.Success ? ErrorCode.ProtocolMismatch : read.ErrorCode, read.Message));
        var baseline = await worker.RequestAsync("configuration", new { });
        var configuration = System.Text.Json.Nodes.JsonNode.Parse(own)!.AsObject();
        // The names stay those of the presets chosen, as in any other model: the file saved names what the user sees.
        foreach (var name in new[] { "print_settings_id", "filament_settings_id", "printer_settings_id", "inherits_group", "different_settings_to_system" })
            configuration.Remove(name);
        // Many projects hold filament_volume_map with a single entry, whatever the number of slots. The engine composes them with Standard
        // in every slot, as the original does when the length is not the number of slots (PresetBundle::full_fff_config), but keeps the
        // list as written and refuses it in each later request: what the presets were chosen with takes its place.
        var flows = chosen.Request.FilamentVolumeMaps;
        if (configuration["filament_volume_map"] is { } listed && listed.ToString().Split(',').Length != flows.Length)
            configuration["filament_volume_map"] = string.Join(',', flows);
        var restored = await worker.RequestAsync("configure", new { configuration });
        if (restored.ErrorCode != ErrorCode.Success) return (chosen, null, ImportWarning(RestoreSettingsWarning, restored.ErrorCode, restored.Message));
        return (chosen, baseline.ErrorCode == ErrorCode.Success && baseline.Data is { ValueKind: JsonValueKind.Object } presetValues ? presetValues.GetRawText() : null, warning);
    }

    /// <summary>Before the import (inside the scene gate): the U1 presets for the foreign project. More filaments than heads are merged
    /// first (<see cref="FilamentMergeProvider"/>) into an owned copy of <paramref name="input"/>. Nothing changes on failure; Cancelled
    /// with <see cref="U1ConversionCancelled"/> when the user cancelled.</summary>
    private async Task<(U1ConversionPlan? Plan, KernelResult Failure)> PlanU1ConversionAsync(ForeignProjectSettings source, string sourcePath, string input, CancellationToken ct)
    {
        var catalogResult = await ReadPresetCatalogAsync(U1Vendor);
        if (catalogResult.ErrorCode != ErrorCode.Success || catalogResult.Value is not { } catalog) return (null, new(catalogResult.ErrorCode, catalogResult.Message));
        var printer = U1PrinterFor(source.Nozzle);
        var entry = catalog.Printers.FirstOrDefault(p => p.Name == printer);
        if (entry is null) return (null, new(ErrorCode.ConfigurationInvalid, "The bundled profiles lack " + printer + "."));
        var count = Math.Max(1, Math.Max(source.Colours.Length, source.Filaments.Length));
        var maximum = Math.Max(1, entry.MaxFilaments ?? 4);
        IReadOnlyList<U1FilamentMergeGroup>? merges = null;
        string? mergedInput = null, mergedSha = null;
        if (count > maximum)
        {
            U1MergeSource[] sources;
            try { sources = await Task.Run(() => U1FilamentMerge.ReadSources(input, source, count), ct); }
            catch (Exception ex) when (ex is System.Xml.XmlException or InvalidDataException) { return (null, new(ErrorCode.ImportFailed, "Reading the project's filaments: " + ex.Message)); }
            var defaults = U1FilamentMerge.DefaultHeads(sources, maximum);
            int[]? heads = defaults;
            if (FilamentMergeProvider is { } ask)
            {
                heads = await ask(new(sourcePath, source.Printer, maximum, sources, defaults));
                ct.ThrowIfCancellationRequested();
                if (heads is null) return (null, new(ErrorCode.Cancelled, U1ConversionCancelled));
            }
            if (U1FilamentMerge.Validate(heads, count, maximum) is { } invalid) return (null, new(ErrorCode.InvalidArgument, invalid));
            var groups = U1FilamentMerge.Groups(sources, heads!);
            merges = groups.Where(g => g.Sources.Count > 1).ToArray();
            var slots = groups.Max(g => g.Head);
            string[] Column(Func<U1MergeSource, string> pick) => Enumerable.Range(1, slots)
                .Select(h => groups.FirstOrDefault(g => g.Head == h) is { } g ? pick(g.Sources[0]) : "").ToArray();
            string Nozzle(U1MergeSource s) => source.FilamentNozzles is { } map && s.Slot - 1 < map.Length ? map[s.Slot - 1] : "";
            var unmerged = source;
            source = source with { Filaments = Column(s => s.Preset), Types = Column(s => s.Type), Colours = Column(s => s.Colour),
                FilamentNozzles = source.FilamentNozzles is null ? null : Column(Nozzle),
                SupportFlags = Column(s => unmerged.IsSupport(s.Slot - 1) ? "1" : "0"), FilamentIds = null };
            count = slots;
            mergedInput = assets.ReserveInput(Path.GetFileName(input));
            try
            {
                // One pass: the filament numbers of every plate's objects and of the plates' own settings; the plate offsets follow after
                // the import.
                await Task.Run(() => U1FilamentMerge.WriteRemapped(input, mergedInput, heads!), ct);
                assets.CompleteOutput(mergedInput);
                await using var stream = new FileStream(mergedInput, FileMode.Open, FileAccess.Read, FileShare.Read);
                mergedSha = Convert.ToHexStringLower(await System.Security.Cryptography.SHA256.HashDataAsync(stream, ct));
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or OperationCanceledException or OutOfMemoryException)
            {
                try { assets.Release(mergedInput); } catch (IOException) { }
                if (ex is InvalidDataException) return (null, new(ErrorCode.ImportFailed, "Remapping the project's filaments: " + ex.Message));
                throw;
            }
        }
        else if (source.Plates > 1)
        {
            mergedInput = assets.ReserveInput(Path.GetFileName(input));
            try
            {
                await Task.Run(() => U1FilamentMerge.WriteRemapped(input, mergedInput, null), ct);
                assets.CompleteOutput(mergedInput);
                await using var stream = new FileStream(mergedInput, FileMode.Open, FileAccess.Read, FileShare.Read);
                mergedSha = Convert.ToHexStringLower(await System.Security.Cryptography.SHA256.HashDataAsync(stream, ct));
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or OperationCanceledException or OutOfMemoryException)
            {
                try { assets.Release(mergedInput); } catch (IOException) { }
                if (ex is InvalidDataException) return (null, new(ErrorCode.ImportFailed, "Carrying the project's plate settings: " + ex.Message));
                throw;
            }
        }
        var slotCount = Math.Max(count, entry.NozzleCount ?? 1);
        var fallbackFilament = entry.DefaultFilaments?.FirstOrDefault() ?? entry.CompatibleFilaments?.FirstOrDefault() ?? "";
        var report = new List<U1ConversionSlot>();
        var filaments = new string[slotCount];
        var colours = new string[slotCount];
        for (int i = 0; i < slotCount; i++)
        {
            var from = i < source.Filaments.Length ? source.Filaments[i] : "";
            var type = i < source.Types.Length ? source.Types[i] : "";
            var colour = i < source.Colours.Length ? source.Colours[i] : "";
            if (i < count && (merges is null || from.Length > 0 || type.Length > 0 || colour.Length > 0))
            {
                var pick = type.Length == 0 ? null : PickU1Filament(catalog, printer, type, from, source.IsSupport(i));
                filaments[i] = pick ?? fallbackFilament;
                colours[i] = colour.Length > 0 ? colour : FilamentSlots.NextColour(colours.Take(i).Where(x => x is not null)!);
                report.Add(new(i + 1, from, type, colours[i], filaments[i], pick is not null));
            }
            else
            {
                // Slots the U1 adds up to its head count, and a head a merge left empty: the previous slot's preset and a free palette
                // colour; nothing in the model uses them.
                filaments[i] = i > 0 ? filaments[i - 1] : fallbackFilament;
                colours[i] = FilamentSlots.NextColour(colours.Take(i).Where(x => x is not null)!);
            }
        }
        var (process, layerMatched) = PickU1Process(catalog, printer, source.LayerHeight);
        // Colours travel with the selection as projectOverrides filament_colour, so the meshes are coloured from them; a later
        // parameter edit would leave the meshes on the presets' default colours.
        var selection = new PresetSelection(U1Vendor, printer, process, filaments,
            Enumerable.Range(1, slotCount).Select(i => Math.Min(i, entry.NozzleCount ?? 1)).ToArray(), new int[slotCount],
            ProjectOverrides: new(StringComparer.Ordinal) { ["filament_colour"] = string.Join(';', colours) });
        return (new(source, printer, process, layerMatched, selection, report, count, merges, mergedInput, mergedSha), new(ErrorCode.Success));
    }

    /// <summary>After the converted scene was published: the tower position, layer height and the project's process changes, as ordinary
    /// parameter edits; a value native refuses is reported as not carried over.</summary>
    private async Task<U1ConversionOutcome> FinishU1ConversionAsync(U1ConversionPlan plan, IReadOnlyList<U1PlatePlacement>? placements, CancellationToken ct)
    {
        var source = plan.Source;
        var edits = new Dictionary<string, string>();
        if (BedDepth(Document.Snapshot().ConfigurationJson) is { } depth)
            (edits["wipe_tower_x"], edits["wipe_tower_y"]) = U1TowerPositions(source, placements, depth);
        var layerEdited = !plan.LayerMatched && source.LayerHeight.Length > 0;
        if (layerEdited) edits["layer_height"] = source.LayerHeight;
        var refused = new List<string>();
        if (edits.Count > 0 && !(await SetParametersAsync(edits, ct)).IsSuccess)
            foreach (var (key, value) in edits)
                if (!(await SetParametersAsync(new Dictionary<string, string> { [key] = value }, ct)).IsSuccess)
                { refused.Add(key); if (key == "layer_height") layerEdited = false; }
        var (carried, skipped) = await CarryProcessEditsAsync(source, plan.Count, ct);
        var solidShellAdjustments = await NormalizeConvertedSolidShellsAsync(source, ct);
        return new(ErrorCode.Success, new U1ConversionReport(source.Printer, plan.Printer, source.Process, plan.Process, source.LayerHeight,
            layerEdited, plan.Slots, source.Plates, carried, refused.Count == 0 ? skipped : skipped.Concat(refused).Distinct().Order(StringComparer.Ordinal).ToArray(),
            placements, plan.Merges, solidShellAdjustments), null);
    }

    /// <summary>The converted project's wipe_tower_x / wipe_tower_y, one value per U1 plate (D-TWC-008). Like the original after a
    /// machine change [Snapmaker-Orca v2.4.1 PartPlate.cpp update_all_plates_pos_and_size / set_default_wipe_tower_pos_for_plate;
    /// Plater.cpp keeps the file's wipe_tower_x/y on load], a plate with objects keeps the source plate's tower corner (plate
    /// coordinates), moved with the plate when the conversion moved its parts; an empty plate, or one without a readable source
    /// value, takes the default spot (x 13, y half the bed depth). The engine moves a tower outside the U1 tower area on its own.</summary>
    public static (string X, string Y) U1TowerPositions(ForeignProjectSettings source, IReadOnlyList<U1PlatePlacement>? placements, double bedDepth)
    {
        static double? At(string[]? items, int index) => items is { } a && index >= 0 && index < a.Length
            && double.TryParse(a[index], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) ? v : null;
        static string F(double v) => Math.Round(v, 3).ToString("0.###", CultureInfo.InvariantCulture);
        var plates = Math.Max(1, placements?.Count ?? 1);
        var xs = new string[plates];
        var ys = new string[plates];
        for (var i = 0; i < plates; i++)
        {
            var placement = placements is { } list ? list[i] : null;
            var plate = (placement?.Plate ?? i + 1) - 1;
            if (placement is not { HasObjects: false } && At(source.TowerX, plate) is { } x && At(source.TowerY, plate) is { } y)
            {
                var moved = placement?.Placement is { Kind: U1PlacementKind.Moved } m ? m : null;
                xs[i] = F(x + (moved?.Dx ?? 0));
                ys[i] = F(y + (moved?.Dy ?? 0));
            }
            else
            {
                xs[i] = "13";
                ys[i] = F(bedDepth * 0.5);
            }
        }
        return (string.Join(',', xs), string.Join(',', ys));
    }

    // U1 conversion compatibility, not an engine-validation exception: a shell count larger than the whole model means
    // all-solid in Bambu. Cap it per object at the exact layer count. Source settings and non-Bambu/U1 projects are untouched.
    private async Task<IReadOnlyList<U1SolidShellAdjustment>> NormalizeConvertedSolidShellsAsync(ForeignProjectSettings source, CancellationToken ct)
    {
        var adjustments = new List<U1SolidShellAdjustment>();
        if (source.ProcessEdits is not { } edits || !edits.Keys.Any(k => k is "top_shell_layers" or "bottom_shell_layers")) return adjustments;
        var seen = new HashSet<(int Object, string Key)>();
        var budget = Math.Min(512, (Document.Snapshot().Geometry?.Json.GetProperty("objects").GetArrayLength() ?? 0) * 2);
        for (var pass = 0; pass < budget; pass++)
        {
            var snapshot = Document.Snapshot();
            var validation = await ValidateSceneAsync(snapshot.Revision, ct);
            if (!validation.IsSuccess || validation.Value is not { } check || !check.TryGetProperty("errors", out var errors)) return adjustments;
            var changed = false;
            foreach (var error in errors.EnumerateArray())
            {
                if (!error.TryGetProperty("optKey", out var option) || option.GetString() is not ("top_shell_layers" or "bottom_shell_layers")
                    || !error.TryGetProperty("objectIndex", out var objectIndex) || !objectIndex.TryGetInt32(out var index)
                    || !error.TryGetProperty("shellLayerLimit", out var limit) || !limit.TryGetInt32(out var layers) || layers < 1) continue;
                var key = option.GetString()!;
                if (!edits.ContainsKey(key) || !seen.Add((index, key)) || ParameterTarget(snapshot, index, -1) is not { } target) return adjustments;
                var applied = await SetObjectParametersAsync(target, new Dictionary<string, string?> { [key] = layers.ToString(CultureInfo.InvariantCulture) }, ct);
                if (!applied.IsSuccess) return adjustments;
                adjustments.Add(new(error.TryGetProperty("objectName", out var name) ? name.GetString() ?? "" : "",
                    key, source.ProcessValue(key, "1") ?? "", layers));
                changed = true;
                break;
            }
            if (!changed) return adjustments;
        }
        return adjustments;
    }

    // A key the U1 sets per tool head takes, in every head's columns, the source value of the nozzle that head's filament printed with;
    // other keys take filament 1's nozzle. Keys the U1 does not have, and values native refuses, are skipped and reported.
    private async Task<(IReadOnlyList<string> Carried, IReadOnlyList<string> Skipped)> CarryProcessEditsAsync(ForeignProjectSettings source, int filamentCount, CancellationToken ct)
    {
        if (source.ProcessEdits is not { Count: > 0 } wanted) return ([], []);
        var schema = await GetOptionSchemaAsync(null, ct);
        // Some third-party projects list printer and filament fields in the process diff too. Only the native print category owns
        // process edits. Replaying a printer vector through ProcessValue would take its first item (one bed corner / one nozzle).
        var processKeys = schema.IsSuccess ? schema.Value!.Where(d => d.Preset == "print").Select(d => d.Key).ToHashSet(StringComparer.Ordinal) : [];
        var headEditable = schema.IsSuccess ? schema.Value!.Where(d => d.HeadEditable == true).Select(d => d.Key).ToHashSet(StringComparer.Ordinal) : [];
        using var config = JsonDocument.Parse(Document.Snapshot().ConfigurationJson);
        var root = config.RootElement;
        string? Current(string key) => root.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var owners = Current("print_extruder_id");
        string NozzleOf(int filament) => source.FilamentNozzles is { } map && filament < map.Length && map[filament].Length > 0 ? map[filament] : "1";
        var edits = new Dictionary<string, string>(StringComparer.Ordinal);
        var skipped = new List<string>();
        foreach (var key in wanted.Keys.Order(StringComparer.Ordinal))
        {
            // Placement keys belong to the source bed (the tower position is set above); the U1 lacks some keys.
            if (!processKeys.Contains(key) || key is "wipe_tower_x" or "wipe_tower_y" || Current(key) is not { } now) { skipped.Add(key); continue; }
            string? value;
            if (headEditable.Contains(key) && owners is not null)
            {
                var columns = ParameterValues.Items(owners);
                var items = new string[columns.Length];
                for (int c = 0; c < columns.Length; c++)
                {
                    var head = int.TryParse(columns[c], NumberStyles.Integer, CultureInfo.InvariantCulture, out var h) ? h - 1 : 0;
                    items[c] = source.ProcessValue(key, NozzleOf(head >= 0 && head < filamentCount ? head : 0)) ?? "";
                }
                value = items.Any(x => x.Length == 0) ? null : items.Distinct().Count() == 1 ? items[0] : string.Join(',', items);
            }
            else value = source.ProcessValue(key, NozzleOf(0));
            if (value is null) { skipped.Add(key); continue; }
            if (value != now) edits[key] = value;
        }
        if (edits.Count == 0) return (wanted.Keys.Except(skipped).Order(StringComparer.Ordinal).ToArray(), skipped);
        var all = await SetParametersAsync(edits, ct);
        if (!all.IsSuccess)
            foreach (var (key, value) in edits)
                if (!(await SetParametersAsync(new Dictionary<string, string> { [key] = value }, ct)).IsSuccess) skipped.Add(key);
        return (wanted.Keys.Except(skipped).Order(StringComparer.Ordinal).ToArray(), skipped.Order(StringComparer.Ordinal).ToArray());
    }
}
