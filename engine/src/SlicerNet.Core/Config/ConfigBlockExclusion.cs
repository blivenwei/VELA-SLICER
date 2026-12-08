using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Config;

/// <summary>How a key is treated when the G-code writer emits the CONFIG_BLOCK.</summary>
public enum ConfigBlockRule
{
    /// <summary>Written (the effective configuration is written in full except for the keys below).</summary>
    Write,

    /// <summary>Never written: (a) `u1tco_*`, (b) print-host connection and credential keys, (d) the other listed keys.</summary>
    Exclude,

    /// <summary>(c) filament override keys: not written when every element of the effective vector is `nil`, written otherwise.</summary>
    WriteUnlessAllNil,
}

/// <summary>
/// The CONFIG_BLOCK exclusion list and the redaction of credential values. The only place the list lives; the writer asks
/// <see cref="ShouldWrite"/> per key, and every diagnostic or unsupported reason of a credential key has its value text replaced
/// (<see cref="Redact"/>) so credentials never reach warnings.json, report files or logs.
/// </summary>
public static class ConfigBlockExclusion
{
    /// <summary>Replacement text for a credential value.</summary>
    public const string RedactedText = "<redacted>";

    // Print-host connection and credential keys: must be excluded.
    private static readonly SortedSet<string> Credentials = new(StringComparer.Ordinal)
    {
        "print_host", "print_host_webui", "printhost_apikey", "printhost_cafile", "printhost_password", "printhost_port", "printhost_user",
    };

    // Filament override keys: written when the effective vector has a non-nil element.
    private static readonly SortedSet<string> FilamentOverrides = new(StringComparer.Ordinal)
    {
        "filament_deretraction_speed", "filament_ironing_flow", "filament_ironing_inset", "filament_ironing_spacing", "filament_ironing_speed",
        "filament_long_retractions_when_cut", "filament_retract_after_wipe", "filament_retract_before_wipe",
        "filament_retract_length_nc", "filament_retract_lift_above", "filament_retract_lift_below",
        "filament_retract_lift_enforce", "filament_retract_restart_extra", "filament_retract_restart_extra_toolchange",
        "filament_retract_when_changing_layer", "filament_retraction_distances_when_cut", "filament_retraction_length",
        "filament_retraction_minimum_travel", "filament_retraction_speed", "filament_wipe", "filament_wipe_distance",
        "filament_z_hop", "filament_z_hop_types",
    };

    // Other keys. filament_colour_type, filament_extruder_compatibility and filament_flush_temp_fast are never nil and are written
    // 0/272 by the original.
    private static readonly SortedSet<string> Others = new(StringComparer.Ordinal)
    {
        "compatible_printers", "compatible_prints",
        "filament_colour_type", "filament_extruder_compatibility", "filament_flush_temp_fast",
        "deretract_speed_extruder_change", "extruder_layer_height_planned", "farthest_point_timelapse", "flush_multiplier_fast",
        "prime_volume_mode", "print_extruder_value_nozzle", "support_fast_purge_mode",
    };

    /// <summary>True for credential keys, whose values must never be written or reported.</summary>
    public static bool IsCredential(string key) => Credentials.Contains(key);

    public static ConfigBlockRule Classify(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (ConfigTables.IsU1tco(key) || Credentials.Contains(key) || Others.Contains(key))
        {
            return ConfigBlockRule.Exclude;
        }

        return FilamentOverrides.Contains(key) ? ConfigBlockRule.WriteUnlessAllNil : ConfigBlockRule.Write;
    }

    /// <summary>
    /// Whether <paramref name="key"/> is written to the CONFIG_BLOCK of <paramref name="config"/>. A key without an effective value is not written.
    /// Filament-override keys are judged on the per-filament view: filament i read on <paramref name="filamentHeads"/>[i] (default: the heads of
    /// `filament_map`; pass the mapping slicing decided under `Auto For Flush`); written when some filament's element is not nil
    /// (nil: `nil`, several `nil` joined by `,` (<see cref="ConfigTypes.IsAllNil"/>), or no source). A filament without an element counts as written
    /// (conservative). Keys that are not per filament, or when N is unknown, are judged on all their effective elements.
    /// </summary>
    public static bool ShouldWrite(ExpandedConfig config, string key, IReadOnlyList<int>? filamentHeads = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(key);
        EffectiveValue? v = config.Effective.Get(key);
        if (v is null)
        {
            return false;
        }

        switch (Classify(key))
        {
            case ConfigBlockRule.Exclude:
                return false;
            case ConfigBlockRule.WriteUnlessAllNil:
                IReadOnlyList<HeadEntry?>? view = v.IsUnparsed ? null : config.FilamentView(key, filamentHeads);
                if (view is not null)
                {
                    foreach (HeadEntry? e in view)
                    {
                        if (e is null || (!e.Value.Source.IsMissing && !ConfigTypes.IsAllNil(e.Value.Text)))
                        {
                            return true;
                        }
                    }

                    return false;
                }

                foreach (string t in v.Texts)
                {
                    if (!ConfigTypes.IsAllNil(t))
                    {
                        return true;
                    }
                }

                return false;
            default:
                return true;
        }
    }

    /// <summary>Returns <paramref name="text"/>, or <see cref="RedactedText"/> when <paramref name="key"/> is a credential key.</summary>
    public static string Redact(string key, string text) => IsCredential(key) ? RedactedText : text;

    /// <summary>Nullable variant of <see cref="Redact(string, string)"/>.</summary>
    public static string? RedactValue(string key, string? text) => text is not null && IsCredential(key) ? RedactedText : text;
}
