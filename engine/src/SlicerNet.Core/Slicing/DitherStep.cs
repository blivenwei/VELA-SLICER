using System;
using SlicerNet.Core.Config;

namespace SlicerNet.Core.Slicing;

/// <summary>
/// 抖动 Z 步长：<c>dithering_z_step_size</c> &gt; ε、<c>dithering_local_z_mode</c> 与 <c>mixed_filament_gradient_mode</c>
/// 都为假、<c>dithering_step_painted_zones_only</c> 为假时，整个物体 [0, 物体高度] 按步长求层。
/// 只限涂色区时混色范围来自虚拟混色涂色：不开混色时没有范围、不起作用；开混色时由 <see cref="MixedLayerHeights"/> 按虚拟涂色状态的 Z 区间求（<see cref="PaintedZonesStepMm"/>）
/// 〔照 Lix PrintObject.cpp <c>update_layer_height_profile</c>、<c>layer_ranges_with_dithering</c>〕。缺键取原版缺省（0、假、真、假）。P2 与 P3 用同一个读法。
/// </summary>
public static class DitherStep
{
    public const string StepKey = "dithering_z_step_size";
    public const string LocalZKey = "dithering_local_z_mode";
    public const string PaintedOnlyKey = "dithering_step_painted_zones_only";
    public const string GradientKey = "mixed_filament_gradient_mode";

    /// <summary>按文本读的三个开关键。</summary>
    public static readonly string[] SwitchKeys = [LocalZKey, PaintedOnlyKey, GradientKey];

    /// <summary>
    /// 起作用的步长（nm）；不起作用时为 0。写坏的键（开关不是 0 / 1 / true / false，步长读不出）记在 <paramref name="badKey"/>，此时返回 0。
    /// </summary>
    public static long Read(ConfigView view, out string? badKey)
    {
        ArgumentNullException.ThrowIfNull(view);
        badKey = null;
        ConfigRead<ConfigNumberValue> step = view.GetLengthMm(StepKey);
        bool? localZ = Switch(view, LocalZKey, false);
        bool? paintedOnly = Switch(view, PaintedOnlyKey, true);
        bool? gradient = Switch(view, GradientKey, false);
        if (step.Status is not (ReadStatus.Ok or ReadStatus.Missing) || (step.IsOk && (step.Value.IsPercent || !double.IsFinite(step.Value.Value))))
        {
            badKey = StepKey;
        }
        else if (localZ is null || paintedOnly is null || gradient is null)
        {
            badKey = localZ is null ? LocalZKey : paintedOnly is null ? PaintedOnlyKey : GradientKey;
        }

        // 原版：!height_weighted_mode && !local_z_mode && dithering_step > EPSILON，且混色范围非空（只限涂色区时为空）。
        if (badKey is not null || !step.IsOk || step.Value.Value <= ObjectLayering.EpsilonNm / 1e6 || localZ == true || gradient == true || paintedOnly == true)
        {
            return 0;
        }

        return view.GetLengthNm(StepKey).Value;
    }

    /// <summary>
    /// 只限涂色区时的步长（mm，配置原值，同原版 coordf_t）：步长 &gt; ε、Local-Z 与高度加权都为假、只限涂色区为真时为步长，
    /// 否则（含写坏的键，P2 已判）为 0。混色路径按虚拟涂色状态的 Z 区间用它。
    /// </summary>
    public static double PaintedZonesStepMm(ConfigView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        ConfigRead<ConfigNumberValue> step = view.GetLengthMm(StepKey);
        if (!step.IsOk || step.Value.IsPercent || !double.IsFinite(step.Value.Value) || step.Value.Value <= ObjectLayering.EpsilonNm / 1e6)
        {
            return 0;
        }

        return Switch(view, LocalZKey, false) == false && Switch(view, GradientKey, false) == false && Switch(view, PaintedOnlyKey, true) == true ? step.Value.Value : 0;
    }

    private static bool? Switch(ConfigView view, string key, bool missing)
    {
        ConfigRead<string> r = view.GetText(key);
        if (!r.IsOk)
        {
            return r.Status == ReadStatus.Missing ? missing : null;
        }

        return r.Value.Trim() switch
        {
            "1" or "true" => true,
            "0" or "false" => false,
            _ => null,
        };
    }
}
