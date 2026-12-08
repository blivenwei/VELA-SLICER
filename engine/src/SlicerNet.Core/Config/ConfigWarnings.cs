using SlicerNet.Core.Pipeline;
using SlicerNet.Core.Pipeline.Warnings;

namespace SlicerNet.Core.Config;

/// <summary>Warning codes of the configuration module. P1 records them while composing; every reading stage (including P8 for the
/// macro module's diagnostics) may record them too.</summary>
public static class ConfigWarnings
{
    /// <summary>The stages that read the configuration after P1 (the M4 stage registry, P7–P9 included).</summary>
    private static readonly int[] ReadingStages =
    [
        StageIds.SupportAndPreSliceChecks, StageIds.Slice, StageIds.Regions, StageIds.Walls, StageIds.PostSliceChecks,
        StageIds.Infill, StageIds.Support, StageIds.PathOrder, StageIds.ToolChange, StageIds.Gcode, StageIds.Estimate, StageIds.Preview,
    ];

    /// <summary>A conservative default or an assumed reading was applied.</summary>
    public static readonly WarningCode Assumed = new("W-CFG-ASSUMED", StageIds.ConfigCompose, "S-CFG-001 3.9.3, 3.6.11", ReadingStages);

    /// <summary>A value text could not be parsed by its type and is kept as written; the key is unsupported.</summary>
    public static readonly WarningCode Unparsed = new("W-CFG-UNPARSED", StageIds.ConfigCompose, "S-CFG-001 3.9.3", ReadingStages);

    /// <summary>A setting this slicer does not apply has a non-default value (setting_ignored), a key not in the key catalog has one
    /// (uncatalogued_key, production only), or the file name template could not be evaluated (filename_format, P9). Never blocks
    /// printing.</summary>
    public static readonly WarningCode NotApplied = new("W-NOTAPPLIED", StageIds.ConfigCompose, "S-WRK-001 8.3; D-CFG-011 4, 8", [StageIds.Estimate]);

    /// <summary>All codes of this module (registration order).</summary>
    public static readonly WarningCode[] All = [Assumed, Unparsed, NotApplied];
}
