using System;
using System.Collections.Generic;
using System.Globalization;
using SlicerNet.Core.Collections;

namespace SlicerNet.Core.Config;

/// <summary>
/// Preset combination as the original writes a project / CONFIG_BLOCK configuration 〔Lix `PresetBundle.cpp`
/// `full_fff_config(apply_extruder = false)`〕:
/// filament keys come from the filaments (scalars from the first, vectors joined); project-level keys are not taken from presets;
/// the FullPrintConfig defaults under it are filled later by <see cref="LixDefaults.FillMissing"/>.
/// </summary>
public static partial class PresetCombiner
{
    public const string Print = "print";
    public const string Filament = "filament";
    public const string Printer = "printer";

    private const string PrinterExtruderVariant = "printer_extruder_variant";
    private const string PrintExtruderVariant = "print_extruder_variant";
    private const string DirectDriveStandard = "Direct Drive Standard";

    private static readonly string[] Erased =
    [
        "compatible_prints", "compatible_prints_condition", "compatible_printers", "compatible_printers_condition", "inherits", "different_settings_to_system",
    ];

    private static readonly string[] ClampedFilaments = ["support_filament", "support_interface_filament", "wipe_tower_filament"];

    private static readonly string[] FeatureFilaments =
    [
        "outer_wall_filament_id", "inner_wall_filament_id", "sparse_infill_filament_id", "internal_solid_filament_id", "top_surface_filament_id", "bottom_surface_filament_id",
    ];

    /// <summary>Snapmaker flow markers the original drops from every loaded preset〔Lix `SnapmakerFlowCompat.cpp`〕.</summary>
    private static readonly string[] FlowKeys =
    [
        "filament_flow_support", "process_flow_support", "printer_flow_support", "filament_flow_step_size", "filament_volume_type", "filament_grouping_mode",
    ];

    /// <summary>
    /// Combines printer, process and the N filaments (slot order) into one configuration. Safety keys (<see cref="LixDefaults.IsSafetyKey"/>)
    /// are never filled from defaults: they stay missing when no preset sets them; a joined filament key missing in one filament is
    /// left out and recorded.
    /// </summary>
    public static ConfigDocument Combine(ResolvedPreset printer, ResolvedPreset process, IReadOnlyList<ResolvedPreset> filaments, ConfigDiagnostics diagnostics) =>
        Combine(printer, process, filaments, null, diagnostics);

    /// <summary>
    /// The selection path〔Lix `full_fff_config(apply_extruder = true)`〕: printer and process variant keys narrowed to one column per head,
    /// each filament narrowed to the column of its head (<paramref name="filamentMaps"/> 1-based, <paramref name="volumeMaps"/> nozzle volume types).
    /// The overrides replace keys of the loaded presets (keys a preset does not hold are the caller's to refuse). Values stay as composed (no
    /// <see cref="Written"/>). The CLI never takes this path.
    /// </summary>
    public static Dictionary<string, ConfigValue> CombineForPrint(ResolvedPreset printer, ResolvedPreset process, IReadOnlyList<ResolvedPreset> filaments,
        IReadOnlyList<int> filamentMaps, IReadOnlyList<int> volumeMaps, IReadOnlyDictionary<string, ConfigValue> project,
        IReadOnlyDictionary<string, ConfigValue>? printerOverrides, IReadOnlyDictionary<string, ConfigValue>? processOverrides, ConfigDiagnostics diagnostics)
    {
        ArgumentNullException.ThrowIfNull(filamentMaps);
        ArgumentNullException.ThrowIfNull(volumeMaps);
        ArgumentNullException.ThrowIfNull(project);
        var pass = new ExtruderPass(filamentMaps, volumeMaps, project) { PrinterOverrides = printerOverrides, ProcessOverrides = processOverrides };
        return CombineCore(printer, process, filaments, pass, diagnostics);
    }

    /// <summary>
    /// 同 <see cref="CombineForPrint"/>，另有各槽耗材的覆盖值 <paramref name="filamentOverrides"/>（工程里改过的耗材键；某槽为 null 时不改），
    /// 在列遍历之前替换载入的耗材预设的键〔Lix load_config_file_config〕。<paramref name="expand"/> 为 false 时同 <see cref="CombineForPrintUnexpanded"/>。
    /// </summary>
    internal static Dictionary<string, ConfigValue> CombineForPrintWith(ResolvedPreset printer, ResolvedPreset process, IReadOnlyList<ResolvedPreset> filaments,
        IReadOnlyList<int> filamentMaps, IReadOnlyList<int> volumeMaps, IReadOnlyDictionary<string, ConfigValue> project,
        IReadOnlyDictionary<string, ConfigValue>? printerOverrides, IReadOnlyDictionary<string, ConfigValue>? processOverrides,
        IReadOnlyList<IReadOnlyDictionary<string, ConfigValue>?>? filamentOverrides, bool expand, ConfigDiagnostics diagnostics)
    {
        ArgumentNullException.ThrowIfNull(filamentMaps);
        ArgumentNullException.ThrowIfNull(volumeMaps);
        ArgumentNullException.ThrowIfNull(project);
        var pass = new ExtruderPass(filamentMaps, volumeMaps, project)
        {
            PrinterOverrides = printerOverrides, ProcessOverrides = processOverrides, FilamentOverrides = filamentOverrides, Expand = expand,
        };
        return CombineCore(printer, process, filaments, pass, diagnostics);
    }

    /// <summary>
    /// 逐头工艺组合的底稿：同 <see cref="CombineForPrint"/>，但不做列遍历〔Lix `full_fff_config(false, maps, volumes, true)`〕：变体列保持未展开，
    /// 耗材按 apply_extruder = false 拼接，<c>filament_map</c> / <c>filament_volume_map</c> 取请求的映射。随后由 <see cref="PerHeadProcess.Compose"/> 改写工艺列。
    /// </summary>
    internal static Dictionary<string, ConfigValue> CombineForPrintUnexpanded(ResolvedPreset printer, ResolvedPreset process, IReadOnlyList<ResolvedPreset> filaments,
        IReadOnlyList<int> filamentMaps, IReadOnlyList<int> volumeMaps, IReadOnlyDictionary<string, ConfigValue> project,
        IReadOnlyDictionary<string, ConfigValue>? printerOverrides, IReadOnlyDictionary<string, ConfigValue>? processOverrides, ConfigDiagnostics diagnostics)
    {
        ArgumentNullException.ThrowIfNull(filamentMaps);
        ArgumentNullException.ThrowIfNull(volumeMaps);
        ArgumentNullException.ThrowIfNull(project);
        var pass = new ExtruderPass(filamentMaps, volumeMaps, project) { PrinterOverrides = printerOverrides, ProcessOverrides = processOverrides, Expand = false };
        return CombineCore(printer, process, filaments, pass, diagnostics);
    }

    /// <summary>〔Lix PrintConfig.cpp <c>get_index_for_extruder</c>〕：第 <paramref name="id"/> 头（从 1 起）该变体的列，没有时 -1（逐头组合用）。</summary>
    internal static int IndexForExtruder(Dictionary<string, ConfigValue> config, int id, string idName, string type, string volume, string variantName) =>
        ExtruderPass.IndexForExtruder(config, id, idName, type, volume, variantName);

    /// <summary>工程保存用的宽形式（原版 <c>full_config_secure</c>）：从 FullPrintConfig 缺省起、安全键照预设取，各变体列不收窄；工程级键为缺省。</summary>
    internal static Dictionary<string, ConfigValue> CombineProject(ResolvedPreset printer, ResolvedPreset process, IReadOnlyList<ResolvedPreset> filaments, ConfigDiagnostics diagnostics,
        IReadOnlyList<IReadOnlyDictionary<string, ConfigValue>?>? filamentOverrides = null) =>
        CombineCore(printer, process, filaments, null, diagnostics, wide: true, filamentOverrides);

    private static ConfigDocument Combine(ResolvedPreset printer, ResolvedPreset process, IReadOnlyList<ResolvedPreset> filaments, ExtruderPass? pass, ConfigDiagnostics diagnostics)
    {
        Dictionary<string, ConfigValue> out_ = CombineCore(printer, process, filaments, pass, diagnostics);
        ConfigDocument.Builder b = ConfigDocument.CreateBuilder();
        foreach (KeyValuePair<string, ConfigValue> kv in Sorted(out_))
        {
            b.Set(kv.Key, Written(kv.Key, kv.Value));
        }

        return b.Build();
    }

    private static Dictionary<string, ConfigValue> CombineCore(ResolvedPreset printer, ResolvedPreset process, IReadOnlyList<ResolvedPreset> filaments, ExtruderPass? pass, ConfigDiagnostics diagnostics,
        bool wide = false, IReadOnlyList<IReadOnlyDictionary<string, ConfigValue>?>? wideFilamentOverrides = null)
    {
        ArgumentNullException.ThrowIfNull(printer);
        ArgumentNullException.ThrowIfNull(process);
        ArgumentNullException.ThrowIfNull(filaments);
        ArgumentNullException.ThrowIfNull(diagnostics);
        if (filaments.Count == 0)
        {
            throw new ArgumentException("at least one filament is required", nameof(filaments));
        }

        var out_ = new Dictionary<string, ConfigValue>(StringComparer.Ordinal);
        if (pass is not null || wide)
        {
            // The selection composes over FullPrintConfig's defaults, safety keys included; the CLI's missing-key handling applies to
            // the project form only.
            foreach (string key in LixDefaults.AllKeys())
            {
                if (LixDefaults.TryGet(key, out LixDefaults.Entry e) && e.InFullPrintConfig && LixDefaults.DefaultValue(key) is { } fv)
                {
                    out_[key] = fv;
                }
            }
        }

        bool withSafety = pass is not null || wide;
        Apply(out_, Overridden(Loaded(process, Print, diagnostics, withSafety), pass?.ProcessOverrides));
        Apply(out_, TypeDefaults(Filament, withSafety));
        Apply(out_, Overridden(Loaded(printer, Printer, diagnostics, withSafety), pass?.PrinterOverrides));

        // 工程级键不取自预设（原版随后叠 project_config），由调用方再叠；安全键与结构键（KeepsMissing）不取缺省，交给缺键处理。
        foreach (string key in LixDefaults.ProjectOptionKeys)
        {
            if (pass is not null && pass.Project.TryGetValue(key, out ConfigValue? pv))
            {
                out_[key] = pv;
            }
            else if (!LixDefaults.KeepsMissing(key) && LixDefaults.DefaultValue(key) is { } dv)
            {
                out_[key] = dv;
            }
            else
            {
                out_.Remove(key);
            }
        }

        int n = filaments.Count;
        pass?.NarrowMachine(out_, n);
        var full = new List<Dictionary<string, ConfigValue>>(n);
        for (int i = 0; i < n; i++)
        {
            Dictionary<string, ConfigValue> fc = Overridden(Loaded(filaments[i], Filament, diagnostics, withSafety),
                (pass?.FilamentOverrides ?? wideFilamentOverrides) is { } fo && i < fo.Count ? fo[i] : null);
            RepairColumns(fc, filaments[i].Name, diagnostics);
            pass?.NarrowFilament(fc, out_, i);
            full.Add(fc);
        }

        if (n == 1)
        {
            Apply(out_, full[0]);
            out_[ConfigTables.FilamentSelfIndex] = ConfigValue.Vector(Repeat("1", Count(out_, ConfigTables.FilamentExtruderVariant)));
        }
        else if (pass is { Expand: true })
        {
            JoinFirstValues(out_, full, filaments, diagnostics);
        }
        else
        {
            JoinFilaments(out_, full, filaments, diagnostics);
        }

        foreach (string key in Erased)
        {
            out_.Remove(key);
        }

        foreach (string key in ClampedFilaments)
        {
            long v = IntOf(out_, key);
            out_[key] = ConfigValue.Scalar(Math.Clamp(v, 0, n).ToString(CultureInfo.InvariantCulture));
        }

        foreach (string key in FeatureFilaments)
        {
            long v = IntOf(out_, key);
            out_[key] = ConfigValue.Scalar((v < 0 || v > n ? 0 : v).ToString(CultureInfo.InvariantCulture));
        }

        Generate(out_, printer, process, filaments);
        if (pass is not null)
        {
            out_["filament_map"] = ConfigValue.Vector(pass.FilamentMaps(n));
        }

        return out_;
    }

    private static Dictionary<string, ConfigValue> Overridden(Dictionary<string, ConfigValue> loaded, IReadOnlyDictionary<string, ConfigValue>? overrides)
    {
        if (overrides is not null)
        {
            foreach (KeyValuePair<string, ConfigValue> kv in overrides)
            {
                loaded[kv.Key] = kv.Value;
            }
        }

        return loaded;
    }

    /// <summary>
    /// A preset as the original loads a system preset〔Lix `Preset.cpp`
    /// `extend_default_config_length`、`normalize`、`remove_invalid_keys`〕: the type's default
    /// preset, the preset's keys over it (flow markers dropped; undefined keys removed and recorded), variant keys padded, then
    /// normalized; once on the resolved preset.
    /// </summary>
    internal static Dictionary<string, ConfigValue> Loaded(ResolvedPreset preset, string type, ConfigDiagnostics diagnostics, bool withSafetyKeys = false)
    {
        Dictionary<string, ConfigValue> defaults = TypeDefaults(type, withSafetyKeys);
        var d = new Dictionary<string, ConfigValue>(defaults, StringComparer.Ordinal);
        foreach (KeyValuePair<string, ConfigValue> kv in preset.Document.Entries)
        {
            if (Array.IndexOf(FlowKeys, kv.Key) >= 0)
            {
                continue;
            }

            if (!Defines(kv.Key, type))
            {
                diagnostics.AddMessage("W-CFG-ASSUMED.not_an_option", "S-CFG-001 3.6.2", kv.Key, "preset:" + preset.Name, -1, null, new Messages.MessageArg("option", kv.Key), new Messages.MessageArg("type", type));
                continue;
            }

            d[kv.Key] = kv.Value;
        }

        ExtendLengths(d, defaults);
        Normalize(d);
        return d;
    }

    private static bool Defines(string key, string type) =>
        LixDefaults.TryGet(key, out LixDefaults.Entry e) ? Contains(e.PresetTypes, type) : KeyRegistry.Find(key) is { Section: AppendixSection.A6 };

    /// <summary>`extend_default_config_length(config, true, defaults)`: every per-variant key resized to its variant count; an all-nil
    /// value other than a filament override first replaced by the default.</summary>
    private static void ExtendLengths(Dictionary<string, ConfigValue> d, Dictionary<string, ConfigValue> defaults)
    {
        int machine = d.TryGetValue("nozzle_diameter", out ConfigValue? nd) ? Elements(nd).Count : 1;
        if (d.ContainsKey(PrinterExtruderVariant))
        {
            machine = Count(d, PrinterExtruderVariant);
        }

        int filament = Count(d, ConfigTables.FilamentExtruderVariant);
        int process = Count(d, PrintExtruderVariant);
        foreach (KeyValuePair<string, ConfigValue> kv in Sorted(d))
        {
            if (!LixDefaults.TryGet(kv.Key, out LixDefaults.Entry e) || !IsVector(e))
            {
                continue;
            }

            int length = e.Load.Variant switch
            {
                "print" => process,
                "filament" => filament,
                "printer" => machine,
                "printer2" => machine * 2,
                _ => -1,
            };
            if (length < 0)
            {
                continue;
            }

            IReadOnlyList<string> el = Elements(kv.Value);
            if (AllNil(el) && !e.Load.FilamentOverride && defaults.TryGetValue(kv.Key, out ConfigValue? dv))
            {
                d[kv.Key] = ConfigValue.Vector(Resize([], length, dv));
            }
            else if (el.Count > 0)
            {
                d[kv.Key] = ConfigValue.Vector(Resize(el, length, null));
            }
        }
    }

    /// <summary>`Preset::normalize`: filament and printer vectors resized to the filament / head count, missing type keys defaulted.</summary>
    private static void Normalize(Dictionary<string, ConfigValue> d)
    {
        bool singleMulti = !d.TryGetValue("single_extruder_multi_material", out ConfigValue? smm) || smm.Text == "1";
        if (singleMulti)
        {
            if (d.TryGetValue("filament_diameter", out ConfigValue? fd))
            {
                SetNumFilaments(d, Elements(fd).Count);
            }
        }
        else if (d.TryGetValue("nozzle_diameter", out ConfigValue? nd))
        {
            SetNumExtruders(d, Elements(nd).Count);
        }

        if (d.TryGetValue("filament_diameter", out ConfigValue? fdv))
        {
            int n = Elements(fdv).Count;
            foreach (string key in LixDefaults.KeysOfPresetType(Filament))
            {
                if (key is "compatible_prints" or "compatible_printers" || !LixDefaults.TryGet(key, out LixDefaults.Entry e) || e.Load.Variant == "filament" || e.Load.FilamentDev)
                {
                    continue;
                }

                if (!d.TryGetValue(key, out ConfigValue? v))
                {
                    if (DefaultOf(key) is not { } dv)
                    {
                        continue;
                    }

                    d[key] = v = dv;
                }

                if (IsVector(e) && Elements(v).Count < n)
                {
                    d[key] = ConfigValue.Vector(Resize(Elements(v), n, DefaultOf(key)));
                }
            }
        }
        else if (d.ContainsKey("layer_height") || d.ContainsKey("nozzle_diameter"))
        {
            foreach (string key in LixDefaults.KeysOfPresetType(d.ContainsKey("layer_height") ? Print : Printer))
            {
                if (!d.ContainsKey(key) && DefaultOf(key) is { } dv)
                {
                    d[key] = dv;
                }
            }
        }
    }

    /// <summary>`DynamicPrintConfig::set_num_filaments`.</summary>
    private static void SetNumFilaments(Dictionary<string, ConfigValue> d, int n)
    {
        foreach (KeyValuePair<string, ConfigValue> kv in Sorted(d))
        {
            if (kv.Key != "default_filament_profile" && LixDefaults.TryGet(kv.Key, out LixDefaults.Entry e) && e.Load.FilamentOption && IsVector(e))
            {
                d[kv.Key] = ConfigValue.Vector(Resize(Elements(kv.Value), n, DefaultOf(kv.Key)));
            }
        }
    }

    /// <summary>`DynamicPrintConfig::set_num_extruders`: <c>extruder_variant_list</c> sized to the head count (missing: all "Direct
    /// Drive Standard"); head keys rebuilt and resized.</summary>
    private static void SetNumExtruders(Dictionary<string, ConfigValue> d, int n)
    {
        List<string> list = d.TryGetValue("extruder_variant_list", out ConfigValue? evl) ? Resize(Elements(evl), n, null) : Repeat(DirectDriveStandard, n);
        d["extruder_variant_list"] = ConfigValue.Vector(list);
        var ids = new List<string>();
        var variants = new List<string>();
        for (int i = 0; i < list.Count; i++)
        {
            foreach (string v in list[i].Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                ids.Add((i + 1).ToString(CultureInfo.InvariantCulture));
                variants.Add(v);
            }
        }

        d["printer_extruder_id"] = ConfigValue.Vector(ids);
        d[PrinterExtruderVariant] = ConfigValue.Vector(variants);
        int machine = variants.Count;
        int filament = Count(d, ConfigTables.FilamentExtruderVariant);
        int process = Count(d, PrintExtruderVariant);
        foreach (KeyValuePair<string, ConfigValue> kv in Sorted(d))
        {
            if (kv.Key == "default_filament_profile" || !LixDefaults.TryGet(kv.Key, out LixDefaults.Entry e) || !e.Load.ExtruderOption || !IsVector(e))
            {
                continue;
            }

            int size = e.Load.Variant switch
            {
                "printer" => machine,
                "printer2" => machine * 2,
                "filament" => filament,
                "print" => process,
                _ => n,
            };
            d[kv.Key] = ConfigValue.Vector(Resize(Elements(kv.Value), size, DefaultOf(kv.Key)));
        }
    }

    /// <summary>Multi-filament join: a scalar takes the first filament's value, a vector joins the values in order;
    /// <c>filament_self_index</c> numbers each filament's variant slots.</summary>
    private static void JoinFilaments(Dictionary<string, ConfigValue> out_, List<Dictionary<string, ConfigValue>> full, IReadOnlyList<ResolvedPreset> filaments, ConfigDiagnostics diagnostics)
    {
        int n = full.Count;
        var variantCount = new int[n];
        Array.Fill(variantCount, 1);
        foreach (string key in LixDefaults.KeysOfPresetType(Filament))
        {
            if (key is "compatible_prints" or "compatible_printers" || !LixDefaults.TryGet(key, out LixDefaults.Entry e))
            {
                continue;
            }

            if (!IsVector(e))
            {
                if (full[0].TryGetValue(key, out ConfigValue? first))
                {
                    out_[key] = first;
                }

                continue;
            }

            var items = new List<string>();
            string? missingIn = null;
            for (int i = 0; i < n; i++)
            {
                if (!full[i].TryGetValue(key, out ConfigValue? v))
                {
                    missingIn = filaments[i].Name;
                    break;
                }

                IReadOnlyList<string> el = Elements(v);
                items.AddRange(el);
                if (string.Equals(key, ConfigTables.FilamentExtruderVariant, StringComparison.Ordinal))
                {
                    variantCount[i] = el.Count;
                }
            }

            if (missingIn is not null)
            {
                // 原版此处取该耗材的类型缺省；安全键不补缺省，整键交给缺键处理。
                out_.Remove(key);
                diagnostics.AddMessage("W-CFG-ASSUMED.filament_kept_missing", "S-CFG-001 3.6.2", key, "preset:" + missingIn, -1, null, new Messages.MessageArg("option", key), new Messages.MessageArg("filament_preset", missingIn));
                continue;
            }

            out_[key] = ConfigValue.Vector(items);
        }

        var self = new List<string>();
        for (int i = 0; i < n; i++)
        {
            for (int j = 0; j < variantCount[i]; j++)
            {
                self.Add((i + 1).ToString(CultureInfo.InvariantCulture));
            }
        }

        out_[ConfigTables.FilamentSelfIndex] = ConfigValue.Vector(self);
    }

    private static void Generate(Dictionary<string, ConfigValue> out_, ResolvedPreset printer, ResolvedPreset process, IReadOnlyList<ResolvedPreset> filaments)
    {
        int n = filaments.Count;
        var names = new List<string>(n);
        var ids = new List<string>(n);
        var machineConditions = new List<string> { Text(process.Document.Get(PresetCompatibility.CompatiblePrintersCondition)) };
        var processConditions = new List<string>(n);
        var inherits = new List<string> { string.Empty };
        foreach (ResolvedPreset f in filaments)
        {
            names.Add(f.Name);
            ids.Add(FilamentId(f));
            machineConditions.Add(Text(f.Document.Get(PresetCompatibility.CompatiblePrintersCondition)));
            processConditions.Add(Text(f.Document.Get(PresetCompatibility.CompatiblePrintsCondition)));
            inherits.Add(f.UserOrigin?.Inherits ?? string.Empty);
        }

        // 系统预设：原版系统预设的 inherits() 为空（继承已展开）。用户耗材预设照原版 full_fff_config 写其 inherits
        // （继承式为系统父预设名，独立预设为空）。inherits_group 全空即不写。
        inherits.Add(string.Empty);
        out_["print_settings_id"] = ConfigValue.Scalar(process.Name);
        out_["filament_settings_id"] = ConfigValue.Vector(names);
        out_["printer_settings_id"] = ConfigValue.Scalar(printer.Name);
        out_["filament_ids"] = ConfigValue.Vector(ids);
        AddIfSomeNonEmpty(out_, "compatible_machine_expression_group", machineConditions);
        AddIfSomeNonEmpty(out_, "compatible_process_expression_group", processConditions);
        AddIfSomeNonEmpty(out_, "inherits_group", inherits);
        if (process.Document.Get(PresetCompatibility.CompatiblePrinters) is { } list)
        {
            AddIfSomeNonEmpty(out_, "print_compatible_printers", [.. Elements(list)]);
        }

        out_["printer_technology"] = ConfigValue.Scalar("FFF");
    }

    /// <summary>
    /// The <c>filament_ids</c> item: a system preset's own; an inherited user preset takes its parent's (as the original); a detached
    /// user preset keeps the id its file wrote.
    /// </summary>
    internal static string FilamentId(ResolvedPreset filament) =>
        Text((filament.UserOrigin?.Parent ?? filament).Document.GetMeta("filament_id"));

    /// <summary>
    /// The original's default preset of <paramref name="type"/>〔Lix `add_default_preset`〕: every defined key at its definition
    /// default, filament overrides nil;
    /// safety keys left out unless <paramref name="withSafetyKeys"/> (the selection path).
    /// </summary>
    internal static Dictionary<string, ConfigValue> TypeDefaults(string type, bool withSafetyKeys = false)
    {
        var d = new Dictionary<string, ConfigValue>(StringComparer.Ordinal);
        foreach (string key in LixDefaults.KeysOfPresetType(type))
        {
            if (type == Filament && LixDefaults.TryGet(key, out LixDefaults.Entry e) && e.Load.FilamentOverride)
            {
                d[key] = ConfigValue.Vector(["nil"]);
            }
            else if ((withSafetyKeys ? LixDefaults.DefaultValue(key) : DefaultOf(key)) is { } v)
            {
                d[key] = v;
            }
        }

        return d;
    }

    /// <summary>The value text the original writes〔Lix `uniform_scalar_option`〕: a <c>scalar_when_uniform</c> vector with all elements
    /// equal and none nil is one value.</summary>
    internal static ConfigValue Written(string key, ConfigValue v)
    {
        if (v.Shape != ValueShape.Vector || v.Elements.Count == 0 || !LixDefaults.TryGet(key, out LixDefaults.Entry e) || !e.ScalarWhenUniform)
        {
            return v;
        }

        foreach (string s in v.Elements)
        {
            if (s == "nil" || s != v.Elements[0])
            {
                return v;
            }
        }

        return ConfigValue.Vector([v.Elements[0]]);
    }

    private static ConfigValue? DefaultOf(string key) => LixDefaults.IsSafetyKey(key) ? null : LixDefaults.DefaultValue(key);

    /// <summary>`filament_repair_columns`: a per-variant key whose count differs from <c>filament_extruder_variant</c> is truncated or
    /// extended by its first value; an empty one is left.</summary>
    private static void RepairColumns(Dictionary<string, ConfigValue> fc, string name, ConfigDiagnostics diagnostics)
    {
        int width = fc.TryGetValue(ConfigTables.FilamentExtruderVariant, out ConfigValue? variants) ? Elements(variants).Count : 0;
        if (width == 0)
        {
            return;
        }

        foreach (KeyValuePair<string, ConfigValue> kv in Sorted(fc))
        {
            if (!LixDefaults.TryGet(kv.Key, out LixDefaults.Entry e) || e.Load.Variant != "filament")
            {
                continue;
            }

            IReadOnlyList<string> el = Elements(kv.Value);
            if (el.Count == 0 || el.Count == width)
            {
                continue;
            }

            fc[kv.Key] = ConfigValue.Vector(Resize(el, width, null));
            diagnostics.AddMessage(
                "W-CFG-ASSUMED.variant_count_repaired", "S-CFG-001 3.6.2", kv.Key, "preset:" + name, -1, null,
                new Messages.MessageArg("option", kv.Key),
                new Messages.MessageArg("count", el.Count.ToString(CultureInfo.InvariantCulture)),
                new Messages.MessageArg("variants", width.ToString(CultureInfo.InvariantCulture)));
        }
    }

    /// <summary>`ConfigOptionVector::resize`: truncate, or extend by the first value; an empty vector takes the first value of
    /// <paramref name="fallback"/>.</summary>
    private static List<string> Resize(IReadOnlyList<string> el, int n, ConfigValue? fallback)
    {
        var r = new List<string>(n);
        if (el.Count == 0)
        {
            if (fallback is null || Elements(fallback).Count == 0)
            {
                return r;
            }

            el = [Elements(fallback)[0]];
        }

        for (int i = 0; i < n; i++)
        {
            r.Add(i < el.Count ? el[i] : el[0]);
        }

        return r;
    }

    private static bool AllNil(IReadOnlyList<string> el)
    {
        if (el.Count == 0)
        {
            return false;
        }

        foreach (string s in el)
        {
            if (s != "nil")
            {
                return false;
            }
        }

        return true;
    }

    private static void Apply(Dictionary<string, ConfigValue> to, Dictionary<string, ConfigValue> from)
    {
        foreach (KeyValuePair<string, ConfigValue> kv in from)
        {
            to[kv.Key] = kv.Value;
        }
    }

    /// <summary>Entries by key in byte order (dictionary order is undefined); a copy, so the caller may modify the dictionary.</summary>
    private static KeyValuePair<string, ConfigValue>[] Sorted(Dictionary<string, ConfigValue> d)
    {
        var a = new KeyValuePair<string, ConfigValue>[d.Count];
        ((ICollection<KeyValuePair<string, ConfigValue>>)d).CopyTo(a, 0);
        StableSort.Sort(a.AsSpan(), Comparer<KeyValuePair<string, ConfigValue>>.Create((x, y) => string.CompareOrdinal(x.Key, y.Key)));
        return a;
    }

    private static void AddIfSomeNonEmpty(Dictionary<string, ConfigValue> out_, string key, List<string> values)
    {
        if (values.Exists(v => v.Length > 0))
        {
            out_[key] = ConfigValue.Vector(values);
        }
    }

    /// <summary>Lix vector option types end in "s" (coFloats, coStrings, coPoints …); the scalar ones do not.</summary>
    private static bool IsVector(LixDefaults.Entry e) => e.Type.EndsWith('s');

    private static bool Contains(IReadOnlyList<string> list, string s)
    {
        foreach (string x in list)
        {
            if (string.Equals(x, s, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static IReadOnlyList<string> Elements(ConfigValue v) => v.Shape == ValueShape.Vector ? v.Elements : [v.Text];

    private static int Count(Dictionary<string, ConfigValue> d, string key) => d.TryGetValue(key, out ConfigValue? v) ? Elements(v).Count : 1;

    private static List<string> Repeat(string s, int n)
    {
        var l = new List<string>(n);
        for (int i = 0; i < n; i++)
        {
            l.Add(s);
        }

        return l;
    }

    private static long IntOf(Dictionary<string, ConfigValue> d, string key) =>
        d.TryGetValue(key, out ConfigValue? v) && long.TryParse(v.Text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long x) ? x : 0;

    private static string Text(ConfigValue? v) => v is null ? string.Empty : v.Shape == ValueShape.Vector ? string.Join(";", v.Elements) : v.Text;
}
