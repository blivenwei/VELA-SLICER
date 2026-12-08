using System.Globalization;
using Vela.Contracts;
namespace Vela.Application;

public static class HeadSettings
{
    public static string HeadValue(string serialized, string? printExtruderId, int head)
    {
        var length = ParameterValues.Items(serialized).Length;
        var indices = ParameterValues.HeadItemIndices(printExtruderId, head, length);
        return ParameterValues.VectorItem(serialized, indices.Count == 0 ? 0 : indices[0]);
    }

    public static bool HeadsDiffer(string serialized, string? printExtruderId, int head, int other)
    {
        var length = ParameterValues.Items(serialized).Length;
        string Values(int h) => string.Join(",", ParameterValues.HeadItemIndices(printExtruderId, h, length).Select(i => ParameterValues.VectorItem(serialized, i)));
        return Values(head) != Values(other);
    }

    public static string? SyncToAllHeads(string serialized, string? printExtruderId, int head)
    {
        var length = ParameterValues.Items(serialized).Length;
        var synced = ParameterValues.WithItems(serialized, Enumerable.Range(0, length).ToArray(), HeadValue(serialized, printExtruderId, head));
        return synced == serialized ? null : synced;
    }

    /// <summary>The preset selection with head <paramref name="head"/>'s nozzle diameter (printerOverrides) or flow type
    /// (projectOverrides nozzle_volume_type) replaced. Native recomposes the configuration from it (per-head process follows the
    /// nozzle); configure never writes these keys.</summary>
    public static PresetSelection WithHeadValue(PresetSelection selection, string key, string currentSerialized, int heads, int head, string value)
    {
        if (head < 0 || head >= heads) throw new ArgumentOutOfRangeException(nameof(head));
        if (value.Contains(',')) throw new ArgumentException("A head value cannot contain a comma.", nameof(value));
        var fallback = key == "nozzle_volume_type" ? "Standard" : null;
        var items = currentSerialized.Length == 0 ? [] : ParameterValues.Items(currentSerialized).Select(x => x.Trim()).ToList();
        if (items.Count != heads)
        {
            if (fallback is null || items.Count > heads) throw new ArgumentException($"{key} has {items.Count} values for {heads} heads.");
            while (items.Count < heads) items.Add(fallback);
        }
        items[head] = value;
        var joined = string.Join(",", items);
        static Dictionary<string, string> Merge(Dictionary<string, string>? source, string key, string value)
        { var result = source is null ? new Dictionary<string, string>(StringComparer.Ordinal) : new(source, StringComparer.Ordinal); result[key] = value; return result; }
        return key switch
        {
            "nozzle_diameter" => selection with { PrinterOverrides = Merge(selection.PrinterOverrides, key, joined) },
            "nozzle_volume_type" => selection with { ProjectOverrides = Merge(selection.ProjectOverrides, key, joined) },
            _ => throw new ArgumentException("Only nozzle_diameter and nozzle_volume_type are head preset values.", nameof(key))
        };
    }

    public static IReadOnlyList<string> FlowOptions(string printerExtruderVariant, string extruderType) =>
        FlowSuffixes(printerExtruderVariant.Split(';'), extruderType);

    /// <summary>Flow types one head offers: its extruder_variant_list entry as Orca's nozzle settings read it. The composed
    /// printer_extruder_variant is narrowed to the chosen variant per head, so that alone would offer only the current flow. Falls
    /// back to printer_extruder_variant when the list has no entry for the head.</summary>
    public static IReadOnlyList<string> FlowOptions(string extruderVariantList, int head, string printerExtruderVariant, string extruderType)
    {
        var heads = extruderVariantList.Split(';', StringSplitOptions.RemoveEmptyEntries);
        var own = head >= 0 && head < heads.Length ? FlowSuffixes(heads[head].Trim().Trim('"').Split(','), extruderType) : [];
        return own.Count > 0 ? own : FlowOptions(printerExtruderVariant, extruderType);
    }

    private static IReadOnlyList<string> FlowSuffixes(IEnumerable<string> variants, string extruderType)
    {
        var prefix = extruderType.Trim() + " ";
        return variants.Select(x => x.Trim().Trim('"'))
            .Where(x => x.StartsWith(prefix, StringComparison.Ordinal)).Select(x => x[prefix.Length..]).Distinct(StringComparer.Ordinal).ToArray();
    }

    public static IReadOnlyList<string> NozzleDiameters(PresetCatalog catalog, string printerModel) => catalog.Printers
        .Where(p => p.PrinterModel == printerModel && !string.IsNullOrWhiteSpace(p.PrinterVariant)).Select(p => p.PrinterVariant!.Trim())
        .Distinct(StringComparer.Ordinal)
        .OrderBy(v => double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : double.MaxValue).ToArray();
}
