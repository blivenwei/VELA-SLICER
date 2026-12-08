using System;
using System.Collections.Generic;
using System.Linq;

namespace SlicerNet.Core.Pipeline;

/// <summary>R2 原因的提示：提示键、参数（键按字典序）与代入参数后的英文文本。</summary>
public sealed record SafetyHint(string Key, IReadOnlyList<KeyValuePair<string, string>> Params, string Text);

/// <summary>安全拒绝的提示：文本取消息文本表的提示条目。本库只出英文；参数写作 <c>{name}</c>，缺任何参数时改用条目的无参数句，不输出未替换的占位符。</summary>
public static class SafetyHints
{
    /// <summary>裙边越出可打印区或进入停靠区（<c>SKIRT_OUT_OF_BOUNDS</c>）：无参数。</summary>
    public const string SkirtOutOfBounds = "hint.safety_reject.skirt_out_of_bounds";

    /// <summary>支撑与同盘其他实例重叠（<c>SUPPORT_CROSS_INSTANCE_OVERLAP</c>）：无参数。</summary>
    public const string SupportCrossInstanceOverlap = "hint.safety_reject.support_cross_instance_overlap";

    /// <summary>
    /// 模板写的加速度高于固件上限或不能核实（<c>TEMPLATE_ACCEL_OVER_LIMIT</c>）：
    /// 参数 <c>template</c>（模板键）、<c>value</c>（<c>ACCEL</c> 原文）、<c>limit</c>（K_a，mm/s²）。
    /// </summary>
    public const string TemplateAccelOverLimit = "hint.safety_reject.template_accel_over_limit";

    /// <summary>逐件打印的物体间距或高度不够（<c>SEQ_PRINT_CLEARANCE</c>）：无参数。</summary>
    public const string SeqPrintClearance = "hint.safety_reject.seq_print_clearance";

    /// <summary>物体或擦拭塔碰缠绕检测禁区（<c>WRAPPING_AREA_CLEARANCE</c>）：无参数。</summary>
    public const string WrappingAreaClearance = "hint.safety_reject.wrapping_area_clearance";

    /// <summary>零件不在所分配的头够得到的范围内（<c>EXTRUDER_AREA_PART</c>）：无参数。</summary>
    public const string ExtruderAreaPart = "hint.safety_reject.extruder_area_part";

    /// <summary>写出的挤出越出所在头的范围或限高（<c>EXTRUDER_AREA_GCODE</c>）：无参数。</summary>
    public const string ExtruderAreaGcode = "hint.safety_reject.extruder_area_gcode";

    /// <summary>喷嘴簇使手动映射中所用耗材换头（<c>NOZZLE_COUNT_MANUAL_REMAP</c>）：无参数。</summary>
    public const string NozzleCountManualRemap = "hint.safety_reject.nozzle_count_manual_remap";

    /// <summary>混色槽作支撑界面 + 开子层 + 有筏（<c>RAFT_SUBLAYER_INTERFACE_SLOT</c>）：无参数。</summary>
    public const string RaftSublayerInterfaceSlot = "hint.safety_reject.raft_sublayer_interface_slot";

    /// <summary>经典树一层筏且筏间隙为 0（<c>RAFT_CLASSIC_ONE_LAYER_ZERO_GAP</c>）：无参数。</summary>
    public const string RaftClassicOneLayerZeroGap = "hint.safety_reject.raft_classic_one_layer_zero_gap";

    /// <summary>最远点延时摄影的行内拍照模板带 XY 运动或展开不出（<c>TIMELAPSE_INLINE_MOTION</c>）：无参数。</summary>
    public const string TimelapseInlineMotion = "hint.safety_reject.timelapse_inline_motion";

    /// <summary>单挤出机多材料（<c>SINGLE_EXTRUDER_MULTI_MATERIAL</c>）：无参数。</summary>
    public const string SingleExtruderMultiMaterial = "hint.safety_reject.single_extruder_multi_material";

    /// <summary>逐件打印、物体层网格不同且开防风墙（<c>SEQ_DRAFT_SHIELD_ENCLOSED</c>）：无参数。</summary>
    public const string SeqDraftShieldEnclosed = "hint.safety_reject.seq_draft_shield_enclosed";

    public static IReadOnlyList<string> Keys { get; } = [SkirtOutOfBounds, SupportCrossInstanceOverlap, TemplateAccelOverLimit, SeqPrintClearance, WrappingAreaClearance, ExtruderAreaPart, ExtruderAreaGcode, NozzleCountManualRemap, RaftSublayerInterfaceSlot, RaftClassicOneLayerZeroGap, SingleExtruderMultiMaterial, TimelapseInlineMotion, SeqDraftShieldEnclosed];

    public static SafetyHint Build(string key, IReadOnlyDictionary<string, string> parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        Messages.MessageEntry e = Messages.MessageTable.Entry(key);
        string text;
        if (e.Params.All(parameters.ContainsKey))
        {
            var args = new Messages.MessageArg[e.Params.Count];
            for (int i = 0; i < args.Length; i++)
            {
                args[i] = (e.Params[i], parameters[e.Params[i]]);
            }

            text = Messages.MessageTable.Format(key, args);
        }
        else
        {
            text = e.Fallback ?? throw new InvalidOperationException("internal error: hint " + key + " has no fallback sentence (S-CLI-001 3.2.9)");
        }

        KeyValuePair<string, string>[] ps = [.. parameters.OrderBy(p => p.Key, StringComparer.Ordinal)];
        return new SafetyHint(key, ps, text);
    }
}
