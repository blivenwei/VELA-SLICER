using System.Collections.Generic;
using System.Globalization;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Support;

namespace SlicerNet.Core.Slicing;

/// <summary>
/// 涂色转移的 5ε 开运算删掉的细碎部分：原版同一步删掉同样的细刺〔Lix PrintObjectSlice.cpp〕，按合法让出处理、不出警告。
/// 全部用 Clipper1（<see cref="ClassicGeo"/>，与涂色代码同一内核）。
/// </summary>
internal static class PaintOpeningLoss
{
    private const double ArcTolerance = 5.0;

    /// <summary>
    /// 父区域 q 的开运算丢失 <paramref name="loss"/> 中细的部分 R_q：(1) 严格简单并集拆开捏点得 L；(2) T₀ = L − 圆角开运算(L, r_c)；(3) 逐块复核内缩 r_c 后为空才留下，得 T₁；
    /// (4) R_q = T₁ ∩ loss（以 loss 的原始环按 NonZero 裁剪）；(5) 检查 R_q − offset(loss, +1 nm, 斜接) 为空（越出部分内缩 1 nm 即空的按取整误差算空），不为空时本父区域不记任何部分。
    /// </summary>
    public static PolygonSet Thin(PolygonSet loss)
    {
        if (loss.Count == 0)
        {
            return PolygonSet.Empty;
        }

        float rc = Slicing.MultiMaterial.MultiMaterialRules.PaintOpeningThinRadiusNm;
        var lossRings = new List<Point2[]>();
        AddRings(lossRings, loss);
        PolygonSet l = ClassicGeo.SimplifyPolygonsUnionEx(lossRings);
        if (l.Count == 0)
        {
            return PolygonSet.Empty;
        }

        PolygonSet opened = ClassicGeo.Offset2Ex(l, -rc, rc, JoinKind.Round, ArcTolerance);
        PolygonSet t0 = opened.Count == 0 ? l : ClassicGeo.DifferenceEx(l, opened);
        var keep = new List<Polygon>();
        for (int k = 0; k < t0.Count; k++)
        {
            PolygonSet piece = PolygonSet.Create([t0[k]]);
            if (ClassicGeo.OffsetEx(piece, -rc, JoinKind.Round, ArcTolerance).Count == 0)
            {
                keep.Add(t0[k]);
            }
        }

        if (keep.Count == 0)
        {
            return PolygonSet.Empty;
        }

        PolygonSet r = ClassicGeo.IntersectEx(PolygonSet.Create(keep), lossRings);
        if (r.Count == 0)
        {
            return PolygonSet.Empty;
        }

        // 越出部分本身不足 1 nm 厚（内缩 1 nm 即空）时视为两次整数取整的误差、检查通过：实测刀与骷髅约半数父区域在 1 nm 外扩的边上留下这样的零宽细条
        // （面积可达 1.7 µm²，内缩 1 nm 即空），按字面检查会让这些父区域什么都不记、细刺照旧报漏缝。
        PolygonSet outside = ClassicGeo.DifferenceEx(r, ClassicGeo.OffsetEx(loss, 1f, JoinKind.Miter, 3.0));
        return outside.Count == 0 || ClassicGeo.OffsetEx(outside, -1f, JoinKind.Miter, 3.0).Count == 0 ? r : PolygonSet.Empty;
    }

    /// <summary>
    /// 让出之外仍漏的部分的最宽处：按 0.1、0.2、0.5、1、2、5、10、20、50、100 µm 逐级内缩，取最后一个内缩后非空的半径 × 2（µm 文本）；
    /// 0.1 µm 内缩即空时写 "&lt;0.2"。
    /// </summary>
    public static string WidthText(PolygonSet gap)
    {
        int[] radiiTenthUm = [1, 2, 5, 10, 20, 50, 100, 200, 500, 1000];
        int last = 0;
        foreach (int r in radiiTenthUm)
        {
            if (ClassicGeo.OffsetEx(gap, -r * 100f, JoinKind.Round, ArcTolerance).Count == 0)
            {
                break;
            }

            last = r;
        }

        if (last == 0)
        {
            return "<0.2";
        }

        int w = last * 2; // 0.1 µm 单位
        return w % 10 == 0
            ? (w / 10).ToString(CultureInfo.InvariantCulture)
            : (w / 10).ToString(CultureInfo.InvariantCulture) + "." + (w % 10).ToString(CultureInfo.InvariantCulture);
    }

    private static void AddRings(List<Point2[]> rings, PolygonSet set) => SlicingStages.AddRings(rings, set);
}
