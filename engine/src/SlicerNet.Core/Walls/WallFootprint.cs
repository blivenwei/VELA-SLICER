using System;
using System.Globalization;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Walls;

/// <summary>首圈外墙的足迹与相关小工具，供支撑落面（<see cref="Support.SupportStage"/>）、填充与支撑报告共用。</summary>
internal static class WallFootprint
{
    /// <summary>0.1w（HalfUp）：外墙线宽的十分之一，噪声下限〔Lix：sharp tail 条件之一，只作下限〕。</summary>
    public static long Noise(long outerWidthNm) => (long)Numerics.Rounding.HalfUp(outerWidthNm, 10);

    /// <summary>
    /// 模型区域作"下方材料"的一项 M_区域 = F₁ ⊕ 半线宽：F₁ 直接取墙线生成器的首圈两类可行区（<see cref="WallGenerator.FirstWallSplit"/>，不在此另算），覆盖带按各自实际出线的线宽取——
    /// 非窄岛 F₁ ⊕ d₁，窄岛 F₁ ⊕ r(w_s/2)（不得沿用 d₁：w_s &lt; w₁，沿用即多算材料）。F₁ 为空的岛不算支撑。
    /// <paramref name="compensated"/> 为墙线生成所用的区域（<see cref="LayerRegion.Compensated"/>，首层为象脚补偿之后）。结果 open(R, d₁) / open(R, r(w_s/2)) ⊆
    /// R，等于该圈墙线实际扫过的区域（圆端近似）。
    /// </summary>
    public static PolygonSet FirstWallFootprint(PolygonSet compensated, in WallParameters p, GeoWorkspace? workspace, System.Threading.CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(compensated);
        WallGenerator.FirstWallParts f1 = WallGenerator.FirstWallSplit(compensated, p, workspace, ct);
        if (f1.Normal.Count == 0 && f1.Narrow.Count == 0)
        {
            return PolygonSet.Empty;
        }

        ct.ThrowIfCancellationRequested(); // 两次大偏置之间（单次偏置内部不可中断）
        var ro = new RegionOptions { Workspace = workspace, CancellationToken = ct };
        var oo = new OffsetOptions { Join = JoinKind.Round, ArcTolerance = WallGenerator.ArcToleranceNm, Region = ro };
        PolygonSet normal = f1.Normal.Count == 0 ? PolygonSet.Empty : RegionOps.Offset(RingInput.FromSet(f1.Normal), RegionInsetNm(p), oo);
        if (f1.Narrow.Count == 0)
        {
            return normal;
        }

        PolygonSet narrow = RegionOps.Offset(RingInput.FromSet(f1.Narrow), (long)Numerics.Rounding.HalfUp(f1.NarrowWidthNm, 2), oo);
        return normal.Count == 0 ? narrow : AdjacentLayerUnion.UnionOf([normal, narrow], workspace, ct);
    }

    public static long RegionInsetNm(in WallParameters p) => WallSpacing.CenterDistanceNm(1, p.OuterWidthNm, p.InnerWidthNm, p.LayerHeightNm);

    /// <summary>盘面坐标的 mm 两位小数（decimal 远离零取整；坐标非负时与 HalfUp 相同）。</summary>
    internal static string Mm(long nm) => ((decimal)nm / 1_000_000m).ToString("0.00", CultureInfo.InvariantCulture);
}
