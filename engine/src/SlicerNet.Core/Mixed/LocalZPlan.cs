using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Mixed;

/// <summary>
/// Local-Z 设置〔Lix PrintConfig.cpp；PrintObjectSlice.cpp 读键与夹值〕。
/// 高度上下界照原版 <c>build_local_z_plan</c> 直接按配置的 double 读（不取管理器的 float），再夹 <c>max(0.01f, lo)</c>、<c>max(lo, hi)</c>；
/// 首选层高 a / b 夹到 ≥ 0。<see cref="Infill"/> 与 <see cref="WipeTowerPurgeLines"/> 只供 G-code 子 Z 输出与塔用。
/// </summary>
internal sealed record MixedLocalZSettings(
    bool Mode,
    bool WholeObjects,
    bool Infill,
    bool DirectMulticolor,
    float WipeTowerPurgeLines,
    double MixedLower,
    double MixedUpper,
    double PreferredA,
    double PreferredB);

/// <summary>一层的 Local-Z 区间〔Lix Print.hpp <c>LocalZInterval</c>〕。Z 与高度为 mm（double，同原版 coordf_t）。</summary>
internal sealed class LocalZInterval
{
    public int LayerId { get; init; }

    public double ZLo { get; init; }

    public double ZHi { get; init; }

    public double BaseHeight { get; init; }

    public double SublayerHeight { get; set; }

    public bool HasMixedPaint { get; set; }

    /// <summary>本层第一个子层在 <see cref="LocalZPlan.SubLayers"/> 中的下标。</summary>
    public int FirstSublayerIdx { get; init; }

    public int SublayerCount { get; set; }
}

/// <summary>
/// 一个子层遍〔Lix Print.hpp <c>SubLayerPlan</c>〕。Z 与高度为 mm（double）；掩码按物理耗材（0 起，下标 = 耗材号 − 1），坐标同分割（nm）。
/// 混色状态本遍解析到的物理耗材的区域在 <see cref="PaintedMasksByExtruder"/>；整物体模式下物理涂色按过渡规则分到本遍的区域在 <see cref="FixedPaintedMasksByExtruder"/>；
/// 本层不属混色的区域在 <see cref="BaseMasks"/>（只挂在本层最后一遍）。
/// </summary>
internal sealed class LocalZSubLayer
{
    public int LayerId { get; init; }

    public int PassIndex { get; set; }

    public bool SplitInterval { get; init; }

    public double ZLo { get; init; }

    public double ZHi { get; init; }

    public double PrintZ { get; init; }

    public double FlowHeight { get; init; }

    public int DependencyGroup { get; init; }

    public int DependencyOrder { get; init; }

    public PolygonSet[] PaintedMasksByExtruder { get; set; } = [];

    public PolygonSet[] FixedPaintedMasksByExtruder { get; set; } = [];

    public PolygonSet BaseMasks { get; set; } = PolygonSet.Empty;
}

/// <summary>
/// 一个物体实例的 Local-Z 计划〔Lix Print.hpp <c>local_z_intervals</c> / <c>local_z_sublayer_plan</c>〕：每层一个区间，子层按层、层内按遍序排列。
/// 原版按 PrintObject 存（各实例共用）；本库涂色按实例分割，计划随之按实例挂在 <c>PaintInstance.LocalZ</c> 上。
/// </summary>
internal sealed class LocalZPlan(IReadOnlyList<LocalZInterval> intervals, IReadOnlyList<LocalZSubLayer> subLayers)
{
    public IReadOnlyList<LocalZInterval> Intervals { get; } = intervals;

    public IReadOnlyList<LocalZSubLayer> SubLayers { get; } = subLayers;
}

/// <summary>Local-Z 计划的一层输入：层的上下边界（打印坐标 nm，同 <c>LayerSpec</c>）与本层全部区域之并（原版 <c>collect_layer_region_slices</c>）。</summary>
internal readonly record struct LocalZLayerInput(long BottomNm, long TopNm, PolygonSet Slices);

/// <summary>
/// 一个（实例，层）要拆子 Z 遍的部分：只在区间有混色、子层数 &gt; 1 且有拆分遍时给出。<see cref="Passes"/> 为本层 <c>split_interval</c> 为真的子层，按计划中的次序。
/// 由 P4 挂在本实例各组本层的单元结果上，P7 拆路径、P7t 排换刀、P8 写子 Z 用。
/// </summary>
internal sealed class LocalZLayerPlan(LocalZInterval interval, IReadOnlyList<LocalZSubLayer> passes, MixedLocalZSettings settings, int numPhysical)
{
    /// <summary>Local-Z 设置（整物体模式、填充是否拆遍）。</summary>
    public MixedLocalZSettings Settings { get; } = settings;

    /// <summary>物理耗材数 N（掩码下标上限）。</summary>
    public int NumPhysical { get; } = numPhysical;

    public LocalZInterval Interval { get; } = interval;

    public IReadOnlyList<LocalZSubLayer> Passes { get; } = passes;

    /// <summary>
    /// 计划第 <paramref name="layerId"/> 层的拆分部分；不拆时为 null〔GCode.cpp：区间存在、<c>has_mixed_paint</c>、<c>sublayer_count</c> &gt; 1、
    /// <c>first_sublayer_idx</c> 在表内；ToolOrdering.cpp：至少一个 <c>split_interval</c>〕。
    /// </summary>
    public static LocalZLayerPlan? Of(LocalZPlan? plan, int layerId, MixedLocalZSettings? settings, int numPhysical)
    {
        if (plan is null || settings is null)
        {
            return null;
        }

        LocalZInterval? interval = null;
        foreach (LocalZInterval it in plan.Intervals)
        {
            if (it.LayerId == layerId)
            {
                interval = it;
                break;
            }
        }

        if (interval is null || !interval.HasMixedPaint || interval.SublayerCount <= 1 || interval.FirstSublayerIdx >= plan.SubLayers.Count)
        {
            return null;
        }

        int end = Math.Min(plan.SubLayers.Count, interval.FirstSublayerIdx + interval.SublayerCount);
        var passes = new List<LocalZSubLayer>();
        for (int k = interval.FirstSublayerIdx; k < end; k++)
        {
            if (plan.SubLayers[k].SplitInterval)
            {
                passes.Add(plan.SubLayers[k]);
            }
        }

        return passes.Count == 0 ? null : new LocalZLayerPlan(interval, passes, settings, numPhysical);
    }
}
