using System;
using System.Collections.Generic;
using SlicerNet.Core.Config;
using SlicerNet.Core.Pipeline;
using SlicerNet.Core.Pipeline.Stages;

namespace SlicerNet.Core.Macro;

/// <summary>
/// P2 rule module "MACRO": the static not-supported judgement of every template key, reported as configuration reasons on the template
/// key (vector keys with their element, e.g. <c>filament_start_gcode[2]</c>).
/// <para>Used filaments: <see cref="SupportInputs"/> carries the used physical heads only, so a logical filament counts as used when
/// its mapped head is used. This over-approximates the writer's
/// <c>is_extruder_used</c> when several filaments share a head: more templates are scanned, never fewer — the conservative side.</para>
/// </summary>
public sealed class MacroSupportRules : ISupportRules
{
    /// <summary>Module identifier.</summary>
    public const string Id = "MACRO";

    /// <inheritdoc/>
    public string ModuleId => Id;

    /// <summary>None: the scan reads values through the macro configuration scope, not through typed reads.</summary>
    public IReadOnlyList<string> TypedKeys { get; } = [];

    public IReadOnlyList<string> TextKeys { get; } =
    [
        "machine_start_gcode", "machine_end_gcode", "before_layer_change_gcode", "layer_change_gcode", "change_filament_gcode",
        "machine_pause_gcode", "template_custom_gcode", "time_lapse_gcode", "printing_by_object_gcode", "change_extrusion_role_gcode",
        "filament_start_gcode", "filament_end_gcode", "wrapping_detection_gcode", "file_start_gcode", "process_change_extrusion_role_gcode", "filament_change_extrusion_role_gcode",
    ];

    /// <inheritdoc/>
    public IEnumerable<SupportReason> Judge(SupportJudgeContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        ExpandedConfig config = context.View.ConfigForSupportScan();
        MacroScanContext scan = new(UsedFilaments(config, context.UsedHeads), context.Inputs.HasPauseEvents, context.Inputs.HasCustomGcodeEvents, context.Inputs.UsedFilamentsAll.Count);
        var reasons = new List<SupportReason>();
        foreach (MacroSupportReason r in MacroSupportScan.Scan(MacroConfigScope.ForTemplates(config), scan))
        {
            reasons.Add(SupportReason.Of("config", r.TemplateName, r.Name, r.MessageId, r.Args));
        }

        // 模板中字面写出的 SET_VELOCITY_LIMIT ACCEL 高于固件上限：安全拒绝。展开后才知道的值由 P8 判。
        GCode.TemplateAccelCheck.JudgeStatic(config, MacroSupportScan.WriterTemplateKeys, context.Inputs.MachineMaxAccel, reasons);
        return reasons;
    }

    /// <summary>Logical filament i is used when its head (filament_map) is a used head; an invalid mapping counts as used.</summary>
    internal static bool[] UsedFilaments(ExpandedConfig config, IReadOnlyList<int> usedHeads)
    {
        var used = new bool[config.FilamentCount];
        for (int i = 0; i < used.Length; i++)
        {
            int head = i < config.FilamentHeads.Count ? config.FilamentHeads[i] : -1;
            used[i] = head < 0 || Contains(usedHeads, head);
        }

        return used;
    }

    private static bool Contains(IReadOnlyList<int> heads, int head)
    {
        foreach (int h in heads)
        {
            if (h == head)
            {
                return true;
            }
        }

        return false;
    }
}
