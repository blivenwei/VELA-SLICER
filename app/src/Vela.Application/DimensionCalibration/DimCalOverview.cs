namespace Vela.Application.DimensionCalibration;

public enum DimCalHeadState
{
    Applied,
    NotApplied,
    DiameterMissing,
    NotCalibrated,
    Unreadable,
    MappedWhenSlicing,
}

/// <summary>One row of the heads block: head, the slot really printed on it (null when decided only when slicing), its preset and
/// colour, the head's nozzle diameter, the state, the slot's <c>filament_shrink</c> in the configuration and whether it differs from
/// the preset's calibrated value (the project edited it), and the preset's result.</summary>
public sealed record DimCalHeadRow(int Head, int? Slot, string? Preset, bool User, string? Colour, string? Diameter, DimCalHeadState State,
    string? ProjectShrink, bool ShrinkEdited, DimCalPresetState? PresetState)
{
    public (double S, DimCalNozzleResult Nozzle)? Result => Diameter is { } d ? PresetState?.Valid(d) : null;
}

public static class DimCalOverview
{
    /// <summary>The rows of a plate configuration: every head with a slot, a slot per row; heads whose slots are decided only when
    /// slicing one row each.</summary>
    public static IReadOnlyList<DimCalHeadRow> HeadRows(IReadOnlyDictionary<string, string> config, DimCalCatalog catalog)
    {
        var (slots, heads) = DimCalConfig.Counts(config);
        var rows = new List<DimCalHeadRow>();
        var undetermined = DimCalPieceBuilder.MappingProblem(config) is not null;
        for (var h = 1; h <= heads; h++)
        {
            var d = DimCalConfig.NozzleDiameter(config, h);
            if (undetermined) { rows.Add(new(h, null, null, false, null, d, DimCalHeadState.MappedWhenSlicing, null, false, null)); continue; }
            foreach (var f in Enumerable.Range(1, slots).Where(f => DimCalConfig.EffectiveHead(config, f) == h))
            {
                var name = DimCalConfig.PresetName(config, f);
                var preset = catalog.Find(name);
                var colour = config.TryGetValue("filament_colour", out var colours) ? DimCalConfig.Item(PresetEdits.Items(colours, true), f - 1) is { } c ? DimCalConfig.Unquote(c) : null : null;
                var shrink = DimCalConfig.FilamentValue(config, "filament_shrink", f);
                var state = preset is null ? DimCalHeadState.NotCalibrated
                    : preset.Problem is not null ? DimCalHeadState.Unreadable
                    : preset.Record is null ? DimCalHeadState.NotCalibrated
                    : d is null || preset.Valid(d) is null ? DimCalHeadState.DiameterMissing
                    : preset.Apply ? DimCalHeadState.Applied : DimCalHeadState.NotApplied;
                var edited = preset?.Record is { Shrink.Length: > 0 } record && shrink is not null && !DimCalPresetFile.SameShrink(shrink, record.Shrink);
                rows.Add(new(h, f, name, preset is not null, colour, d, state, shrink, edited, preset));
            }
        }
        return rows;
    }
}
