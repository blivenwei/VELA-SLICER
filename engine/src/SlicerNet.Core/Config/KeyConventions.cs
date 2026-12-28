using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Config;

/// <summary>Kind of a support-range default for a key that no layer sets.</summary>
public enum KeyConventionKind
{
    /// <summary>A convention value text: the reading stage takes it and records W-CFG-ASSUMED.</summary>
    Value,

    /// <summary>(absent): a missing key is a legal state, read as "not present"; no value, no W-CFG-ASSUMED, no KEY_MISSING.</summary>
    Absent,
}

/// <summary>One row of the support-range convention table.</summary>
public readonly record struct KeyConvention(string Key, KeyConventionKind Kind, string Text);

/// <summary>The support-range default table for missing keys, transcribed from the spec and locked row by row by
/// <c>KeyConventionsTests</c> (any drift fails the build). Until the generator lands, this is the code side of
/// <c>default_convention</c>.</summary>
public static class KeyConventions
{
    /// <summary>The rows in spec order.</summary>
    public static IReadOnlyList<KeyConvention> Rows { get; } =
    [
        new("adaptive_layer_height", KeyConventionKind.Value, "0"),
        new("compatible_printers", KeyConventionKind.Value, string.Empty),
        new("compatible_printers_condition", KeyConventionKind.Value, string.Empty),
        new("compatible_prints", KeyConventionKind.Value, string.Empty),
        new("compatible_prints_condition", KeyConventionKind.Value, string.Empty),
        new("extruder", KeyConventionKind.Value, "0"),
        new("extruder_layer_height_planned", KeyConventionKind.Value, "0"),
        new("top_one_wall_type", KeyConventionKind.Value, "none"),
        new("seam_slope_gap", KeyConventionKind.Value, "0"),
        new("wall_filament", KeyConventionKind.Absent, string.Empty),
        new("perimeter_extruder", KeyConventionKind.Absent, string.Empty),
        new("outer_wall_filament", KeyConventionKind.Absent, string.Empty),
        new("inner_wall_filament", KeyConventionKind.Absent, string.Empty),
        new("sparse_infill_filament", KeyConventionKind.Absent, string.Empty),
        new("infill_extruder", KeyConventionKind.Absent, string.Empty),
        new("solid_infill_filament", KeyConventionKind.Absent, string.Empty),
        new("solid_infill_extruder", KeyConventionKind.Absent, string.Empty),
        new("top_solid_infill_filament", KeyConventionKind.Absent, string.Empty),
        new("bottom_solid_infill_filament", KeyConventionKind.Absent, string.Empty),
        new("enable_prime_tower", KeyConventionKind.Value, "0"),
        new("extruder_layer_height_exact", KeyConventionKind.Value, "0"),
        new("max_layer_height", KeyConventionKind.Value, "0"),
        new("ironing_type", KeyConventionKind.Value, "no ironing"),
        new("ironing_pattern", KeyConventionKind.Value, "rectilinear"),
        new("ironing_flow", KeyConventionKind.Value, "10%"),
        new("ironing_spacing", KeyConventionKind.Value, "0.1"),
        new("ironing_inset", KeyConventionKind.Value, "0"),
        new("ironing_speed", KeyConventionKind.Value, "20"),
        new("ironing_angle", KeyConventionKind.Value, "0"),
        new("ironing_angle_fixed", KeyConventionKind.Value, "0"),
        new("ironing_direction", KeyConventionKind.Absent, string.Empty),
        new("filament_ironing_flow", KeyConventionKind.Absent, string.Empty),
        new("filament_ironing_spacing", KeyConventionKind.Absent, string.Empty),
        new("filament_ironing_inset", KeyConventionKind.Absent, string.Empty),
        new("filament_ironing_speed", KeyConventionKind.Absent, string.Empty),
        new("extruder_printable_area", KeyConventionKind.Value, string.Empty),
        new("wrapping_exclude_area", KeyConventionKind.Value, string.Empty),
        new("filament_change_extrusion_role_gcode", KeyConventionKind.Value, string.Empty),
        new("file_start_gcode", KeyConventionKind.Value, string.Empty),
        new("process_change_extrusion_role_gcode", KeyConventionKind.Value, string.Empty),
        new("wrapping_detection_gcode", KeyConventionKind.Value, string.Empty),
        new("u1tco_top_infill_reorder", KeyConventionKind.Absent, string.Empty), // 退役开关（负责人 12-18），仍为已知键
        new("u1tco_calib", KeyConventionKind.Absent, string.Empty),
        new("u1tco_tower_object_avoid", KeyConventionKind.Absent, string.Empty),
        new("u1tco_tower_avoid_once", KeyConventionKind.Absent, string.Empty),
        new("u1tco_short_toolchange_retract", KeyConventionKind.Absent, string.Empty), // 退役开关（负责人 12-18），仍为已知键
        new(U1tcoSwitches.SkipTowerIroningKey, KeyConventionKind.Absent, string.Empty),
        new(U1tcoSwitches.BambuTreeSupportKey, KeyConventionKind.Absent, string.Empty), // 退役开关（负责人 12-28，恒开），仍为已知键
        new(U1tcoSwitches.TowerWideFastPurgeKey, KeyConventionKind.Absent, string.Empty),
        new(U1tcoSwitches.TowerOfficial241Key, KeyConventionKind.Absent, string.Empty), // 退役开关（负责人 12-28），仍为已知键
        new(U1tcoSwitches.TowerUnifiedWallFilamentKey, KeyConventionKind.Absent, string.Empty), // 退役开关（负责人 12-28），仍为已知键
        new("u1tco_tower_first_layer_fill", KeyConventionKind.Absent, string.Empty), // 退役开关（负责人 12-18），仍为已知键
        new("impact_strength_z", KeyConventionKind.Absent, string.Empty), // 缺键按 10
    ];

    private static readonly Dictionary<string, KeyConvention> ByKey = Build();

    /// <summary>The convention row of <paramref name="key"/>; false when the table gives none (a missing read key is then unsupported).</summary>
    public static bool TryGet(string key, out KeyConvention convention) => ByKey.TryGetValue(key, out convention);

    private static Dictionary<string, KeyConvention> Build()
    {
        var map = new Dictionary<string, KeyConvention>(StringComparer.Ordinal);
        foreach (KeyConvention r in Rows)
        {
            map.Add(r.Key, r);
        }

        return map;
    }
}

/// <summary>The configuration-level outlet for keys missing from the effective configuration: classifies each as convention value
/// (W-CFG-ASSUMED), (absent) (nothing) or no convention (returned; P2 judges <c>KEY_MISSING_NO_CONVENTION</c> unless a row already
/// reports the key).</summary>
public static class KeyMissing
{
    /// <summary>Reason code of a read key that is missing and has no convention default.</summary>
    public const string Code = "KEY_MISSING_NO_CONVENTION";

    /// <summary>Value field of the reason.</summary>
    public const string MissingValue = "(missing)";

    /// <summary>Clause of the reason and of the W-CFG-ASSUMED records.</summary>
    public const string Clause = "S-CFG-001 3.6.11";

    /// <summary>
    /// Missing read keys without a convention, in key byte order. Missing means no layer sets the key at all (the whole key); a slot
    /// missing inside a present key reads <see cref="ReadStatus.Missing"/> at the stage and stays with the stage's own required read.
    /// Convention-value keys add one W-CFG-ASSUMED each to <paramref name="diagnostics"/> (scope <paramref name="scope"/>).
    /// </summary>
    public static IReadOnlyList<string> Check(ExpandedConfig config, IEnumerable<string> readKeys, string scope, ConfigDiagnostics diagnostics)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(readKeys);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(diagnostics);
        var sorted = new SortedSet<string>(readKeys, Utf8Order.Instance);
        var missing = new List<string>();
        foreach (string key in sorted)
        {
            if (config.Effective.Get(key) is not null)
            {
                continue;
            }

            if (!KeyConventions.TryGet(key, out KeyConvention c))
            {
                missing.Add(key);
            }
            else if (c.Kind == KeyConventionKind.Value)
            {
                diagnostics.AddMessage("W-CFG-ASSUMED.convention_value", Clause, key, scope, -1, c.Text);
            }
        }

        return missing;
    }
}
