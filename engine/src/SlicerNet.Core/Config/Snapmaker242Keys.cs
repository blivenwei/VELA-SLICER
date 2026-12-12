using System;
using System.Collections.Generic;
using SlicerNet.Core.Model;

namespace SlicerNet.Core.Config;

/// <summary>
/// 参与冷却降速的悬垂门槛（Snapmaker Orca 2.4.2 / Bambu Studio <c>overhang_threshold_participating_cooling</c>，D-CFG-015 2.2）：
/// 原版写出每条路径时，只有不是桥接类（桥接、内部桥接、悬垂墙）且悬垂程度不超过门槛的路径才带 <c>;_EXTRUDE_SET_SPEED</c>，
/// 冷却缓冲只对带它的路径降速，也只从本层第一条带它的路径起计时〔2.4.2 GCode.cpp 8356–8374〕。
/// </summary>
internal static class OverhangCoolingThreshold
{
    internal const string Key = "overhang_threshold_participating_cooling";

    /// <summary>读入认的写法：原版存盘写 "95%"，界面取值表写 "100%"，两者同为桥接档。</summary>
    internal static readonly string[] Values = ["0%", "10%", "25%", "50%", "75%", "95%", "100%"];

    /// <summary>缺省（桥接档）：所有非桥接类路径都参与。</summary>
    internal const int Default = 95;

    /// <summary>
    /// 路径是否参与层时间降速。<paramref name="percent"/> 为门槛字面量的百分数（0、10、25、50、75、95 / 100）；
    /// <paramref name="minOverlap"/> 为路径各点与下层的最小重叠率（1 = 全有支撑；没有逐点数据时 null，原版同样当作全部参与）。
    /// 档位与重叠率下限照原版：0% → &gt; 0.9，10% → &gt; 0.75，25% → &gt; 0.5，50% → &gt; 0.25，75% → &gt; 0.05，桥接档全参与。
    /// </summary>
    internal static bool Joins(ExtrusionRole role, int percent, double? minOverlap)
    {
        if (role is ExtrusionRole.Bridge or ExtrusionRole.InternalBridge or ExtrusionRole.OverhangWall)
        {
            return false; // is_bridge：桥接、内部桥接、悬垂墙
        }

        if (minOverlap is not double m)
        {
            return true;
        }

        return percent switch
        {
            0 => m > 0.9,
            10 => m > 0.75,
            25 => m > 0.5,
            50 => m > 0.25,
            75 => m > 0.05,
            _ => true,
        };
    }

    /// <summary>逐点数据的最小重叠率；空或 null 时 null。</summary>
    internal static double? MinOverlap(IReadOnlyList<GCode.OverhangQuality.Processed>? processed)
    {
        if (processed is null || processed.Count == 0)
        {
            return null;
        }

        double m = double.MaxValue;
        foreach (GCode.OverhangQuality.Processed p in processed)
        {
            m = Math.Min(m, p.Overlap);
        }

        return m;
    }
}

/// <summary>
/// 按每层面积切重叠（Snapmaker Orca 2.4.2 开发者开关 <c>enable_overlap_area_carving</c>，D-CFG-015 2.4）：
/// 关（原版缺省）时不同打印区域的零件重叠由排在后面的零件得（与 OrcaSlicer 2.5.2 相同）；开时照 2.4.1 / Lix 按本层面积小者得、面积比 &lt; 1.5 时区域号小者得
/// 〔2.4.2 PrintObjectSlice.cpp 432–478〕。缺键按原版缺省关。
/// </summary>
internal static class OverlapAreaCarving
{
    internal const string Key = "enable_overlap_area_carving";
}
