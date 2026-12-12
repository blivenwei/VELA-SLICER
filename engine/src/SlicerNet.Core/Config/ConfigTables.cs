using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Config;

/// <summary>M3 handling of a row of the variant table.</summary>
public enum VariantSupport
{
    Supported,

    /// <summary>"按本行取值，记 W-CFG-ASSUMED".</summary>
    Assumed,
    Unsupported,
}

/// <summary>One row of table 3-1: variant name / extruder type / flow type / flow column.</summary>
public sealed record VariantRow(string VariantName, string ExtruderType, string? FlowType, string? FlowColumn, VariantSupport Support);

/// <summary>A legacy-key rule. Rules are data; R3–R7 carry no action before verification.</summary>
public sealed record LegacyRule(string Id, string Category, string Description, bool HasAction);

/// <summary>Hand-maintained tables that are not columns of appendix A.</summary>
public static class ConfigTables
{
    /// <summary>Layout keys: they define slot identity and are not expanded themselves.</summary>
    public const string PrinterExtruderId = "printer_extruder_id";
    public const string PrinterExtruderVariant = "printer_extruder_variant";
    public const string PrintExtruderId = "print_extruder_id";
    public const string PrintExtruderVariant = "print_extruder_variant";
    public const string FilamentSelfIndex = "filament_self_index";
    public const string FilamentExtruderVariant = "filament_extruder_variant";
    public const string ExtruderVariantList = "extruder_variant_list";
    public const string PrinterFlowSupport = "printer_flow_support";
    public const string ProcessFlowSupport = "process_flow_support";
    public const string FilamentFlowSupport = "filament_flow_support";
    public const string NozzleDiameter = "nozzle_diameter";
    public const string NozzleVolumeType = "nozzle_volume_type";
    public const string DefaultNozzleVolumeType = "default_nozzle_volume_type";
    public const string FilamentMap = "filament_map";
    public const string PlateFilamentMaps = "filament_maps";

    /// <summary>读入改名的旧键 → 新键：照原版读入时的改名〔Lix：<c>PrintConfig.cpp</c> <c>handle_legacy</c>〕，值不变、按新键生效。只列已按原版实现的改名。</summary>
    internal static readonly IReadOnlyDictionary<string, string> LegacyRenames = new SortedDictionary<string, string>(StringComparer.Ordinal)
    {
        ["counterbole_hole_bridging"] = "counterbore_hole_bridging",

        // 附录 A 中原版 handle_legacy 只改名、不改值的旧键〔Lix：PrintConfig.cpp〕。
        ["chamber_temperatures"] = "chamber_temperature",
        ["extruder_clearance_max_radius"] = "extruder_clearance_radius",
        ["first_layer_travel_acceleration"] = "initial_layer_travel_acceleration", // Snapmaker Orca 2.4 的名字（R15，D-CFG-014）
        ["first_layer_travel_jerk"] = "initial_layer_travel_jerk",
        ["initial_layer_flow_ratio"] = "bottom_solid_infill_flow_ratio",
        ["ironing_direction"] = "ironing_angle",
        ["machine_switch_extruder_time"] = "machine_tool_change_time",
        ["prime_tower_extra_rib_length"] = "wipe_tower_extra_rib_length",
        ["prime_tower_fillet_wall"] = "wipe_tower_fillet_wall",
        ["prime_tower_rib_width"] = "wipe_tower_rib_width",
        ["sparse_infill_anchor"] = "infill_anchor",
        ["sparse_infill_anchor_max"] = "infill_anchor_max",
        ["thumbnail_size"] = "thumbnails",
    };

    /// <summary>原版 <c>scalar_when_uniform</c> 的键：原版每头一列（<c>print_options_with_variant</c>），各列相同时写成一个值〔Lix：PrintConfig.cpp、Config.cpp〕。</summary>
    internal static readonly IReadOnlySet<string> ScalarWhenUniformKeys = new SortedSet<string>(StringComparer.Ordinal)
    {
        "bridge_line_width", "initial_layer_line_width", "inner_wall_line_width", "internal_solid_infill_line_width", "line_width",
        "outer_wall_line_width", "sparse_infill_line_width", "support_line_width", "top_surface_line_width",
    };

    /// <summary>旧键改名后的新键；不是 <see cref="LegacyRenames"/> 中的旧键时为 null。</summary>
    internal static string? RenamedKey(string key) => LegacyRenames.TryGetValue(key, out string? n) ? n : null;

    /// <summary>
    /// 原版 handle_legacy 按值改写的旧键：新键与新值由旧值文本决定，或整键丢弃〔Lix：PrintConfig.cpp〕。
    /// 流量类型旧写法（Normal → Standard、Big Traffic → High Flow、DirectDrive → Direct Drive 等）为逐处子串替换，同原版〔Lix：PrintConfig.cpp ReplaceString〕。
    /// </summary>
    internal static readonly IReadOnlySet<string> LegacyValueRewrites = new SortedSet<string>(StringComparer.Ordinal)
    {
        "bottom_solid_infill_filament", "infill_extruder", "inner_wall_filament", "outer_wall_filament", "perimeter_extruder", "prime_tower_rib_wall",
        "solid_infill_extruder", "solid_infill_filament", "sparse_infill_filament", "top_one_wall_type", "top_solid_infill_filament", "wall_filament",
        "wall_filament_id", "wall_infill_order",
        "bottom_surface_pattern", "internal_solid_infill_pattern", "ironing_pattern", "sparse_infill_pattern", "support_ironing_pattern", "top_surface_pattern",
        "support_type",
        "nozzle_volume_type", "default_nozzle_volume_type", "printer_extruder_variant", "print_extruder_variant", "filament_extruder_variant", "extruder_variant_list",
        "extruder_type",
        "wall_direction", "ironing_angle",
        "rotate_solid_infill_direction",
    };

    internal static bool IsLegacyKey(string key) => LegacyRenames.ContainsKey(key) || LegacyValueRewrites.Contains(key);

    /// <summary>改写结果：新键与新值文本；原版丢弃时新键为空串；不是旧键时为 null。值的比较照原版按原文逐字。</summary>
    internal static (string Key, string Text)? RewriteLegacy(string key, string text)
    {
        if (RenamedKey(key) is { } renamed)
        {
            return (renamed, text);
        }

        return key switch
        {
            "infill_extruder" or "sparse_infill_filament" => ("sparse_infill_filament_id", text == "1" ? "0" : text),
            "solid_infill_extruder" or "solid_infill_filament" => ("internal_solid_filament_id", text == "1" ? "0" : text),
            "top_solid_infill_filament" => ("top_surface_filament_id", text == "1" ? "0" : text),
            "bottom_solid_infill_filament" => ("bottom_surface_filament_id", text == "1" ? "0" : text),
            "perimeter_extruder" or "wall_filament" or "wall_filament_id" or "outer_wall_filament" => ("outer_wall_filament_id", text == "1" ? "0" : text),
            "inner_wall_filament" => ("inner_wall_filament_id", text == "1" ? "0" : text),
            "prime_tower_rib_wall" => text == "1" ? ("wipe_tower_wall_type", "rib") : (string.Empty, text),
            "top_one_wall_type" => text != "none" ? ("only_one_wall_top", "1") : (string.Empty, text), // = none：改名后不在选项表中，原版丢弃
            "rotate_solid_infill_direction" => ("solid_infill_rotate_template", text switch { "1" => "0,90", "0" => "0", _ => text }),
            "sparse_infill_pattern" or "top_surface_pattern" or "bottom_surface_pattern" or "internal_solid_infill_pattern" or "ironing_pattern"
                or "support_ironing_pattern" => (key, text == "zig-zag" ? "rectilinear" : text),
            "support_type" => (key, text switch
            {
                "normal" => "normal(manual)",
                "tree" => "tree(manual)",
                "hybrid(auto)" => "tree(auto)",
                _ => text,
            }),
            "nozzle_volume_type" or "default_nozzle_volume_type" => (key, FlowSpelling(text).Replace("standard", "Standard", StringComparison.Ordinal)
                .Replace("high_flow", "High Flow", StringComparison.Ordinal)),
            "printer_extruder_variant" or "print_extruder_variant" or "filament_extruder_variant" or "extruder_variant_list" => (key, FlowSpelling(text)),
            "extruder_type" => (key, text.Replace("DirectDrive", "Direct Drive", StringComparison.Ordinal)),
            "wall_direction" => (key, text == "auto" ? "ccw" : text),
            "ironing_angle" => (key, text.StartsWith('-') ? "0" : text),

            "wall_infill_order" => ("wall_sequence", text switch
            {
                "inner wall/outer wall/infill" or "infill/inner wall/outer wall" => "inner wall/outer wall",
                "outer wall/inner wall/infill" or "infill/outer wall/inner wall" => "outer wall/inner wall",
                "inner-outer-inner wall/infill" => "inner-outer-inner wall",
                _ => text,
            }),
            _ => null,
        };
    }

    private static string FlowSpelling(string text) =>
        text.Replace("Normal", "Standard", StringComparison.Ordinal).Replace("Big Traffic", "High Flow", StringComparison.Ordinal);

    /// <summary>原版读 JSON 时 <c>wall_infill_order</c> 取这两个值则整份读完后补写 <c>is_infill_first</c> = 1（只在 JSON 读入路径）〔Lix：Config.cpp〕。</summary>
    internal static bool LegacyInfillFirst(string key, string text) =>
        key == "wall_infill_order" && text is "infill/outer wall/inner wall" or "infill/inner wall/outer wall";

    /// <summary>原版读 JSON 时 <c>support_type</c> 取 <c>hybrid(auto)</c>（改写前的原文、值为字符串）则整份读完后补写 <c>support_style</c> =
    /// <c>tree_hybrid</c>（只在 JSON 读入路径）〔Lix：Config.cpp〕。</summary>
    internal static bool LegacyTreeHybrid(string key, string text) => key == "support_type" && text == "hybrid(auto)";
    public const string MachineCalibration = "u1tco_machine_calibration";
    public const string U1tcoPrefix = "u1tco_";

    /// <summary>Default flow type when both flow-type keys are absent.</summary>
    public const string DefaultFlowType = "Standard";

    public const string ExtruderType = "extruder_type";

    /// <summary>`extruder_type` when the configuration does not give it. M3 has no support-range table, so the one value it needs is
    /// held here.</summary>
    public const string DefaultExtruderType = "Direct Drive";

    private static readonly SortedSet<string> LayoutKeySet = new(StringComparer.Ordinal)
    {
        PrinterExtruderId, PrinterExtruderVariant, PrintExtruderId, PrintExtruderVariant,
        FilamentSelfIndex, FilamentExtruderVariant, ExtruderVariantList,
        PrinterFlowSupport, ProcessFlowSupport, FilamentFlowSupport,
    };

    /// <summary>Layout keys plus nozzle_diameter; no override may change their count or values.</summary>
    private static readonly SortedSet<string> ProtectedKeySet = new(LayoutKeySet, StringComparer.Ordinal) { NozzleDiameter };

    /// <summary>Keys generated by combination (read-only in the schema).</summary>
    private static readonly SortedSet<string> GeneratedKeySet = new(StringComparer.Ordinal)
    {
        "print_settings_id", "printer_settings_id", "filament_settings_id", "print_compatible_printers",
        FilamentMap, "filament_map_mode", NozzleVolumeType, "different_settings_to_system",
    };

    /// <summary>Preset meta fields. Value = inherited along the chain.</summary>
    private static readonly SortedDictionary<string, bool> PresetMetaFields = new(StringComparer.Ordinal)
    {
        ["type"] = false,
        ["name"] = false,
        ["inherits"] = false,
        ["from"] = false,
        ["instantiation"] = false,
        ["setting_id"] = false,
        ["filament_id"] = true,
        ["renamed_from"] = false,
        ["description"] = false,
        ["version"] = false,
        ["is_custom_defined"] = false,
    };

    /// <summary>Meta fields of a 3MF project configuration. `project_schema_version` (the format version) is a meta field, never a
    /// configuration key.</summary>
    private static readonly SortedSet<string> ProjectMetaFields = new(StringComparer.Ordinal) { "from", "name", "version", ProjectSchemaVersion };

    /// <summary>Format-version meta field of a 3MF `project_settings.config`.</summary>
    public const string ProjectSchemaVersion = "project_schema_version";

    /// <summary>Meta fields that make a preset unsupported when present.</summary>
    private static readonly SortedSet<string> UnverifiedMetaFields = new(StringComparer.Ordinal) { "include", "includes" };

    /// <summary>
    /// The variant table; matched literally, never derived by splitting names. `high_flow` is the Snapmaker Orca 2.4 spelling the
    /// original reads [Lix SnapmakerFlowCompat.cpp]. TPU / E3D / Extra High Flow (Direct Drive) are supported as the original: the U1
    /// tables have no column for them, so every lookup reads the Standard column (layout B: the printer slot falls back to the
    /// head's Standard slot; process and filament misses read the first column).
    /// </summary>
    public static IReadOnlyList<VariantRow> VariantTable { get; } =
    [
        new("Direct Drive Standard", "Direct Drive", "Standard", "standard", VariantSupport.Supported),
        new("Direct Drive High Flow", "Direct Drive", "High Flow", "high_flow", VariantSupport.Supported),
        new("Direct Drive Extra High Flow", "Direct Drive", "Extra High Flow", "standard", VariantSupport.Supported),
        new("Direct Drive TPU High Flow", "Direct Drive", "TPU High Flow", "standard", VariantSupport.Supported),
        new("Direct Drive E3D High Flow", "Direct Drive", "E3D High Flow", "standard", VariantSupport.Supported),
        new("Bowden Standard", "Bowden", null, null, VariantSupport.Unsupported),
        new("Bowden High Flow", "Bowden", null, null, VariantSupport.Unsupported),
        new("Bowden Extra High Flow", "Bowden", null, null, VariantSupport.Unsupported),
    ];

    /// <summary>Legacy rules R1–R7. Only R1 (preset rename) and R2 (scalar to vector) act in M3.</summary>
    public static IReadOnlyList<LegacyRule> LegacyRules { get; } =
    [
        new("R1", "preset-rename", "renamed_from lists old preset names; lookup by an old name resolves to the new preset", true),
        new("R2", "scalar-to-vector", "a vector key written as a JSON string is read as a single-line vector (3.2.5(a))", true),
        new("R3", "split-candidate", "wall_infill_order <-> wall_sequence + is_infill_first; both accepted, not rewritten", false),
        new("R4", "rename-candidate", "role_based_wipe_speed <-> role_base_wipe_speed; both accepted, not rewritten", false),
        new("R5", "rename-candidate", "chamber_temperature <-> chamber_temperatures; both accepted, not rewritten", false),
        new("R6", "rename-or-map-candidate", "only_one_wall_top <-> top_one_wall_type; both accepted, not rewritten", false),
        new("R7", "discard-candidate", "gap_fill_enabled; accepted, not rewritten", false),
    ];

    public static bool IsLayoutKey(string key) => LayoutKeySet.Contains(key);

    public static bool IsProtectedKey(string key) => ProtectedKeySet.Contains(key);

    public static bool IsGeneratedKey(string key) => GeneratedKeySet.Contains(key);

    public static bool IsU1tco(string key) => key.StartsWith(U1tcoPrefix, StringComparison.Ordinal);

    /// <summary>Keys never written to the CONFIG_BLOCK whatever their value; the full rule is <see cref="ConfigBlockExclusion"/>.</summary>
    public static bool ExcludedFromConfigBlock(string key) => ConfigBlockExclusion.Classify(key) == ConfigBlockRule.Exclude;

    public static bool ExcludedFromSchema(string key) => IsU1tco(key);

    public static bool IsPresetMetaField(string field) => PresetMetaFields.ContainsKey(field);

    public static bool IsInheritedMetaField(string field) => PresetMetaFields.TryGetValue(field, out bool inherited) && inherited;

    public static bool IsProjectMetaField(string field) => ProjectMetaFields.Contains(field);

    /// <summary>The written text of a `project_schema_version` value, for messages.</summary>
    public static string ProjectSchemaVersionText(ConfigValue value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return value.Shape == ValueShape.Vector ? string.Join(",", value.Elements) : value.Text;
    }

    public static bool IsUnverifiedMetaField(string field) => UnverifiedMetaFields.Contains(field);

    /// <summary>Default of a u1tco_* switch.</summary>
    public static string? U1tcoDefault(string key) => key switch
    {
        "u1tco_prime_first_speed" => "40",
        MachineCalibration => string.Empty,
        "u1tco_calib" => string.Empty, // 校准件参数：空 = 不是校准件
        _ when IsU1tco(key) => "0",
        _ => null,
    };

    public static VariantRow? FindVariant(string variantName)
    {
        foreach (VariantRow r in VariantTable)
        {
            if (string.Equals(r.VariantName, variantName, StringComparison.Ordinal))
            {
                return r;
            }
        }

        return null;
    }

    /// <summary>The row with this extruder type and flow type; null when none.</summary>
    public static VariantRow? FindByExtruderAndFlowType(string extruderType, string flowType)
    {
        foreach (VariantRow r in VariantTable)
        {
            if (r.FlowType is not null && string.Equals(r.ExtruderType, extruderType, StringComparison.Ordinal)
                && string.Equals(r.FlowType, flowType, StringComparison.Ordinal))
            {
                return r;
            }
        }

        return null;
    }

    /// <summary>Rows whose flow type equals <paramref name="flowType"/>.</summary>
    public static VariantRow? FindByFlowType(string flowType)
    {
        foreach (VariantRow r in VariantTable)
        {
            if (r.FlowType is not null && string.Equals(r.FlowType, flowType, StringComparison.Ordinal))
            {
                return r;
            }
        }

        return null;
    }
}

/// <summary>
/// Dimensions confirmed by a functional spec's "keys read" table. Only confirmed keys may be declared for typed reads; the
/// production table is built from <see cref="ConfirmedDimensionRows"/>, which a test compares with the spec tables.
/// </summary>
public sealed class ConfirmedDimensions
{
    private readonly SortedDictionary<string, ConfirmedDimensionRow> rows;

    private ConfirmedDimensions(SortedDictionary<string, ConfirmedDimensionRow> rows) => this.rows = rows;

    /// <summary>The production table, built from the functional-spec rows. Stages register with this table only.</summary>
    public static ConfirmedDimensions Production { get; } = FromSpecRows(ConfirmedDimensionRows.All);

    public int Count => rows.Count;

    /// <summary>Confirmed rows in key byte order.</summary>
    public IEnumerable<ConfirmedDimensionRow> Rows => rows.Values;

    /// <summary>Builds a table from functional-spec rows. A key confirmed by several specs keeps one row when dimension, expansion and
    /// percentage base agree; any difference is a data error. Tests only.</summary>
    internal static ConfirmedDimensions FromSpecRows(IEnumerable<ConfirmedDimensionRow> specRows)
    {
        ArgumentNullException.ThrowIfNull(specRows);
        var merged = new SortedDictionary<string, ConfirmedDimensionRow>(StringComparer.Ordinal);
        foreach (ConfirmedDimensionRow r in specRows)
        {
            Validate(r);
            if (!merged.TryGetValue(r.Key, out ConfirmedDimensionRow row))
            {
                merged.Add(r.Key, r);
            }
            else if (row.Dimension != r.Dimension || row.Expansion != r.Expansion || !string.Equals(row.PercentBase, r.PercentBase, StringComparison.Ordinal) || row.PercentBaseChained != r.PercentBaseChained || row.PercentUnsupported != r.PercentUnsupported)
            {
                throw new InvalidOperationException("conflicting dimension confirmations for " + r.Key + ": " + row.Clause + " vs " + r.Clause + " (Q-0023 Q23-7)");
            }
            else
            {
                merged[r.Key] = row with { Clause = row.Clause + "; " + r.Clause };
            }
        }

        foreach (ConfirmedDimensionRow r in merged.Values)
        {
            if (r.PercentBase is not { } b)
            {
                continue;
            }

            if (!merged.TryGetValue(b, out ConfirmedDimensionRow baseRow))
            {
                throw new InvalidOperationException("percentage base " + b + " of " + r.Key + " is not confirmed (S-CFG-001 5.6)");
            }

            if (r.Dimension == KeyDimension.NonLengthOrPercent)
            {
                // C-31 (c): the base is an absolute non-length key; no chaining.
                if (baseRow.Dimension != KeyDimension.NonLength || r.PercentBaseChained)
                {
                    throw new InvalidOperationException("percentage base " + b + " of " + r.Key + " is not a confirmed absolute non-length key (S-CFG-001 5.6 item 1 (c))");
                }

                continue;
            }

            if (baseRow.Dimension == KeyDimension.Length)
            {
                continue;
            }

            // Chained base: only when the row says so; two levels at most, ending at a length.
            if (baseRow.Dimension != KeyDimension.LengthOrPercent || !r.PercentBaseChained)
            {
                throw new InvalidOperationException("percentage base " + b + " of " + r.Key + " is not a confirmed length" + (baseRow.Dimension == KeyDimension.LengthOrPercent ? " and the row is not marked chained" : string.Empty) + " (S-CFG-001 5.6)");
            }

            string terminal = baseRow.PercentBase!;
            if (string.Equals(terminal, r.Key, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("percentage bases of " + r.Key + " and " + b + " form a cycle (S-CFG-001 5.6)");
            }

            if (!merged.TryGetValue(terminal, out ConfirmedDimensionRow terminalRow) || terminalRow.Dimension != KeyDimension.Length)
            {
                throw new InvalidOperationException("percentage chain " + r.Key + " → " + b + " → " + terminal + " does not end at a confirmed length within two levels (S-CFG-001 5.6)");
            }
        }

        return new ConfirmedDimensions(merged);
    }

    public bool TryGet(string key, out KeyDimension dimension)
    {
        if (rows.TryGetValue(key, out ConfirmedDimensionRow row))
        {
            dimension = row.Dimension;
            return true;
        }

        dimension = KeyDimension.Undetermined;
        return false;
    }

    /// <summary>The base key of a "mm or a percentage" key (the base is read at the same head); null otherwise.</summary>
    public string? PercentBaseOf(string key) => rows.TryGetValue(key, out ConfirmedDimensionRow row) ? row.PercentBase : null;

    /// <summary>True when the confirming table rules the key's percentage form unsupported (<see cref="ConfirmedDimensionRow.PercentUnsupported"/>).</summary>
    public bool IsPercentUnsupported(string key) => rows.TryGetValue(key, out ConfirmedDimensionRow row) && row.PercentUnsupported;

    /// <summary>The confirming clause(s) of a key, for reports; null when unconfirmed.</summary>
    public string? ClauseOf(string key) => rows.TryGetValue(key, out ConfirmedDimensionRow row) ? row.Clause : null;

    private static void Validate(ConfirmedDimensionRow r)
    {
        if (!KeyRegistry.IsKnown(r.Key))
        {
            throw new ArgumentException("dimension confirmation for unknown key: " + r.Key);
        }

        if (string.IsNullOrEmpty(r.Clause))
        {
            throw new ArgumentException("dimension confirmation without a clause: " + r.Key);
        }

        if (r.Dimension == KeyDimension.Undetermined)
        {
            throw new ArgumentException("a confirmation cannot be 'undetermined': " + r.Key);
        }

        if ((r.Dimension is KeyDimension.LengthOrPercent or KeyDimension.NonLengthOrPercent) != (r.PercentBase is not null))
        {
            throw new ArgumentException("a percentage base is given exactly for 'mm or a percentage' keys: " + r.Key);
        }
    }
}
