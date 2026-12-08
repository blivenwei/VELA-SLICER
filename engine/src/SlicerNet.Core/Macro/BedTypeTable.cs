using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Macro;

/// <summary>
/// Bed-type table, completed to the original's bed types 〔Lix 3bd21e04 PrintConfig.hpp <c>get_bed_temp_key</c> / <c>get_bed_temp_1st_layer_key</c>〕:
/// the <c>curr_bed_type</c> values and their bed-temperature key pair. High Temp Plate and Graphic Effect Plate are in for the U1 start template's
/// <c>G28 Z Z_OFFSET -0.07</c>. Default Plate stays out: the original has no key of its own for it and the reference CLI crashes on it (exit 139).
/// The only copy of this data: the template bed-temperature variables and the engine's own bed-temperature lines both read it.
/// </summary>
public static class BedTypeTable
{
    /// <summary>The only supported <c>bed_temperature_formula</c>.</summary>
    public const string SupportedFormula = "by_highest_temp";

    private static readonly Dictionary<string, (string Temp, string InitialLayer)> Rows = new(StringComparer.Ordinal)
    {
        ["Cool Plate"] = ("cool_plate_temp", "cool_plate_temp_initial_layer"),
        ["Engineering Plate"] = ("eng_plate_temp", "eng_plate_temp_initial_layer"),
        ["Graphic Effect Plate"] = ("graphic_effect_plate_temp", "graphic_effect_plate_temp_initial_layer"),
        ["High Temp Plate"] = ("hot_plate_temp", "hot_plate_temp_initial_layer"),
        ["Supertack Plate"] = ("supertack_plate_temp", "supertack_plate_temp_initial_layer"),
        ["Textured Cool Plate"] = ("textured_cool_plate_temp", "textured_cool_plate_temp_initial_layer"),
        ["Textured PEI Plate"] = ("textured_plate_temp", "textured_plate_temp_initial_layer"), // to be checked on hardware
    };

    /// <summary>The bed types the table supports, in byte order (kept equal to the rows; checked by a test).</summary>
    public static IReadOnlyList<string> SupportedBedTypes { get; } =
    [
        "Cool Plate", "Engineering Plate", "Graphic Effect Plate", "High Temp Plate", "Supertack Plate", "Textured Cool Plate", "Textured PEI Plate",
    ];

    /// <summary>The key pair of <paramref name="bedType"/> (byte-exact match); false when the bed type is not supported.</summary>
    public static bool TryGetKeys(string bedType, out string temperatureKey, out string initialLayerKey)
    {
        ArgumentNullException.ThrowIfNull(bedType);
        if (Rows.TryGetValue(bedType, out (string Temp, string InitialLayer) row))
        {
            (temperatureKey, initialLayerKey) = row;
            return true;
        }

        temperatureKey = initialLayerKey = string.Empty;
        return false;
    }
}
