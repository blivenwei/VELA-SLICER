using System;
using System.Collections.Generic;
using System.Globalization;

namespace SlicerNet.Core.Config;

/// <summary>
/// Relaxation for cooling keys of unused filaments: an element that does not parse and belongs to a filament the job does not use is
/// carried as written
/// and recorded as <see cref="ConfigCodes.UnusedInvalid"/> instead of making the task unsupported.
/// Every element is checked (reasons merge by key, clause, slot, so relaxing on the first would erase an invalid element of a used
/// filament: fail-open).
/// A key is relaxed only when <b>all</b> its invalid elements belong to unused filaments; "used" counts printable parts only, so when
/// modifier parts or
/// feature filament keys become supported their filaments must join the used set. The expanded configuration is not modified.
/// </summary>
public static class UnusedFilamentCooling
{
    /// <summary>Clause of the expansion's reason for element texts that do not parse (<see cref="ConfigExpansion"/>).</summary>
    public const string ElementClause = "S-CFG-001 3.8.4(c)";

    private const string Clause = "Q-0119 Q119-8";

    /// <summary>The cooling keys: the fields of <c>FilamentCooling</c> read by the writer, plus <c>full_fan_speed_layer</c>.</summary>
    public static IReadOnlyList<string> Keys { get; } =
    [
        "additional_cooling_fan_speed",
        "close_fan_the_first_x_layers",
        "fan_cooling_layer_time",
        "fan_max_speed",
        "fan_min_speed",
        "full_fan_speed_layer",
        "slow_down_for_layer_cooling",
        "slow_down_layer_time",
        "slow_down_min_speed",
    ];

    /// <summary>
    /// Returns <paramref name="reasons"/> without the element reasons (<see cref="ElementClause"/>) of the cooling keys whose
    /// invalid elements all belong to filaments outside <paramref name="usedFilaments"/> (0-based), and records one
    /// <see cref="ConfigCodes.UnusedInvalid"/> per such element in <paramref name="info"/>, in key and element order.
    /// </summary>
    public static List<ConfigUnsupportedReason> Relax(ExpandedConfig config, IReadOnlyCollection<int> usedFilaments, IEnumerable<ConfigUnsupportedReason> reasons, ConfigDiagnostics info)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(usedFilaments);
        ArgumentNullException.ThrowIfNull(reasons);
        ArgumentNullException.ThrowIfNull(info);
        var used = new HashSet<int>(usedFilaments);
        var relaxed = new HashSet<string>(StringComparer.Ordinal);
        var invalid = new List<int>();
        foreach (string key in Keys)
        {
            EffectiveValue? v = config.Effective.Get(key);
            if (v is null || v.IsUnparsed || v.Definition is null)
            {
                continue;
            }

            invalid.Clear();
            bool inVector = v.Shape == ValueShape.Vector;
            for (int i = 0; i < v.Count; i++)
            {
                if (!ConfigTypes.TryParseElement(v.Definition, v.Texts[i], inVector, out _, out _))
                {
                    invalid.Add(i);
                }
            }

            if (invalid.Count == 0 || !AllUnused(config, key, invalid, used))
            {
                continue;
            }

            relaxed.Add(key);
            foreach (int i in invalid)
            {
                int f = config.FilamentOwnerOfElement(key, i);
                info.AddMessage(
                    "I-CFG-UNUSED-INVALID.unused_filament", Clause, key, SourceScope(config, v, i), i, v.Texts[i],
                    new Messages.MessageArg("filament", (f + 1).ToString(CultureInfo.InvariantCulture)), new Messages.MessageArg("text", v.Texts[i]));
            }
        }

        var kept = new List<ConfigUnsupportedReason>();
        foreach (ConfigUnsupportedReason r in reasons)
        {
            if (!(relaxed.Contains(r.Key) && string.Equals(r.Clause, ElementClause, StringComparison.Ordinal)))
            {
                kept.Add(r);
            }
        }

        return kept;
    }

    /// <summary>Scope of the layer the element comes from; "effective" when it has none.</summary>
    private static string SourceScope(ExpandedConfig config, EffectiveValue v, int index)
    {
        int layer = index < v.Sources.Count ? v.Sources[index].Layer : -1;
        return layer >= 0 && layer < config.Effective.Layers.Count ? config.Effective.Layers[layer].Scope : "effective";
    }

    private static bool AllUnused(ExpandedConfig config, string key, List<int> invalid, HashSet<int> used)
    {
        foreach (int i in invalid)
        {
            int f = config.FilamentOwnerOfElement(key, i);
            if (f < 0 || used.Contains(f))
            {
                return false; // serves every filament, cannot be attributed, or belongs to a used filament
            }
        }

        return true;
    }
}
