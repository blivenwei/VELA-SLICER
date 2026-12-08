using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.Walls;

/// <summary>
/// 顶面单墙的部分顶面拆分。原版行为〔Lix PerimeterGenerator.cpp：split_top_surfaces；U1 `top_surface_expansion` = 0 走"只对非顶面区 onion"的分支〕只读理解，代码按我方结构自写。
/// 逐岛求：E₁ 为本岛的外墙中心线区域（窄岛不在其中，原版窄岛环不进 last）；B = (E₁ − U⁻) ⊕ (1.5·max(s₁, w_i) + b_m + s_i/2)（没有下一层时 B = ∅）；D = E₁ − B；T = D − (U⁺ ⊕ m)；
/// A = E₁ − (T ⊕ (o_t + m − s₁/2))，开间隙填充时 A ∪= T − (E₁ ⊖ s₁)；P = (E₁ ⊖ s₁) ∩ (T ⊕ (o_t + m − s₁/2))；顶面填充区 (P ⊕ s₁/2) ∩ K，K = E₁ ⊕
/// (s₁/2 − w_sp/2)。偏置一律 miter / 3。
/// 原版这五次差运算都带安全偏置（减去的一方先 miter 外扩 10 nm），照做（<see cref="CounterboreBridging.SafetyNm"/>）：E₁ − U⁻、E₁ − B、D − (U⁺ ⊕ m)、E₁ − (T ⊕ …)，
/// 以及 P = (E₁ ⊖ s₁) − A₀（A₀ 为并入间隙之前的 A）。第 2 圈起 E_k = A ⊖ (d_k − d₁)（<see cref="Inner"/>）；F₁ 不变，所以悬空岛判据 (ii) 的 S 与下方材料不受拆分影响。
/// </summary>
internal sealed class TopSplit
{
    private const long BridgeMarginNm = 1_000_000;

    private readonly WallGenerator.IslandOwner _islandOf;

    private readonly PolygonSet?[] _aOf;

    private TopSplit(WallGenerator.IslandOwner islandOf, bool[] split, PolygonSet a, PolygonSet?[] aOf, PolygonSet firstForGaps, PolygonSet[] topFill, PolygonSet[] topRegion)
    {
        _islandOf = islandOf;
        _aOf = aOf;
        Split = split;
        A = a;
        FirstForGaps = firstForGaps;
        TopFill = topFill;
        TopRegion = topRegion;
    }

    /// <summary>按岛（区域 R 的多边形下标）：本岛有露出的顶面 T，内墙改由 A 推出。</summary>
    public bool[] Split { get; }

    /// <summary>各拆分岛的非顶面区 A 之并。</summary>
    public PolygonSet A { get; }

    public PolygonSet AOf(int island) => _aOf[island] ?? PolygonSet.Empty;

    /// <summary>F₁ 中拆分岛的部分换为 A（第 2 圈的间隙从这里找；原版 last 在第 0 圈之后换为非顶面区）。</summary>
    public PolygonSet FirstForGaps { get; }

    /// <summary>按岛的顶面填充区 (P ⊕ s₁/2) ∩ K（未拆分的岛为空集）。</summary>
    public PolygonSet[] TopFill { get; }

    /// <summary>
    /// 按岛的顶面单墙区 O = E₁ − A（只在 P 非空的岛给出，其余为空集）〔Lix PerimeterGenerator.cpp one_wall_top_region〕：
    /// 顶面填充替代内墙时，越入它的内墙删去。
    /// </summary>
    public PolygonSet[] TopRegion { get; }

    public static TopSplit? Compute(PolygonSet r, WallGenerator.IslandOwner islandOf, PolygonSet f1, bool[] candidate, in AdjacentLayers window, in WallParameters p, in RegionOptions ro, CancellationToken ct, int[]? f1Owners = null)
    {
        if (f1.Count == 0 || !p.TopSplitEnabled || Array.IndexOf(candidate, true) < 0)
        {
            return null;
        }

        var miter = new OffsetOptions { Join = JoinKind.Miter, MiterLimit = 3.0, Region = ro };
        var merge = ro with { AssumeCanonical = false }; // 多集合求并不声明规范
        long w1 = p.OuterWidthNm;
        long wi = p.InnerWidthNm;
        long h = p.LayerHeightNm;
        int n = p.Loops;
        long s1 = WallSpacing.OuterSpacingNm(w1, h);             // ext_perimeter_spacing
        long si = WallSpacing.PerimeterSpacingNm(wi, h);         // perimeter_spacing
        long halfS1 = s1 / 2;

        // 第 1 步：近桥排除的外扩量 1.5·max(s₁, w_i) + b_m + s_i/2，b_m = min(1 mm, 1 mm × d_noz / 0.4 mm)。
        long bm = Math.Min(BridgeMarginNm, (long)Math.Floor((p.NozzleNm * 2.5) + 0.5));
        long bridgeGrow = (long)Rounding.HalfUp((3 * (Int128)Math.Max(s1, wi)) + si, 2) + bm;

        // m = max(s₁/2 + 10 nm, min_width_top_surface 的绝对值)。
        long m = Math.Max(halfS1 + 10, p.TopMinWidthNm);

        // 第 3 步：o₀ = 0.9·(w₁ + s_i·(N − 1))（向零取整，原版 coord_t），o₀ > 0.9·s_i·(N − 1) 时 o_t = o₀ − ⌊0.9·s_i·(N − 1)⌋，否则 0。
        Int128 inner = (Int128)si * (n - 1);
        Int128 o0 = 9 * ((Int128)w1 + inner) / 10;
        long ot = 10 * o0 > 9 * inner ? (long)(o0 - (9 * inner / 10)) : 0;
        long grow = ot + m - halfS1;

        // K = E₁ ⊕ (s₁/2 − w_sp/2)；w_sp 未读（直接构造的参数）时不裁（P ⊕ s₁/2 ⊆ E₁ ⊖ s₁/2，K 只在 w_sp > 2·s₁ 时起作用）。
        long kGrow = p.TopClipSparseWidthNm > 0 ? halfS1 - (long)Math.Floor((0.5 * p.TopClipSparseWidthNm) + 0.5) : halfS1;

        PolygonSet? lower = window.LowerCompensated;
        PolygonSet? upperGrown = null;

        var owner = new int[f1.Count];
        for (int j = 0; j < f1.Count; j++)
        {
            owner[j] = f1Owners is not null && f1Owners[j] >= 0 ? f1Owners[j] : islandOf.Of(f1[j].Outer[0]);
        }

        var split = new bool[r.Count];
        var aOf = new PolygonSet?[r.Count];
        var topFill = new PolygonSet[r.Count];
        Array.Fill(topFill, PolygonSet.Empty);
        var topRegion = new PolygonSet[r.Count];
        Array.Fill(topRegion, PolygonSet.Empty);
        bool any = false;
        for (int i = 0; i < r.Count; i++)
        {
            if (!candidate[i])
            {
                continue;
            }

            ct.ThrowIfCancellationRequested();
            var mine = new List<Polygon>();
            for (int j = 0; j < f1.Count; j++)
            {
                if (owner[j] == i)
                {
                    mine.Add(f1[j]);
                }
            }

            if (mine.Count == 0)
            {
                continue; // 窄岛或 F₁ 为空的岛：不拆分
            }

            PolygonSet e = PolygonSet.Create(mine);
            PolygonSet d = e;
            if (lower is not null)
            {
                PolygonSet unsupported = lower.Count == 0 ? e : DiffSafe(e, lower, miter, ro);
                if (unsupported.Count > 0)
                {
                    PolygonSet b = RegionOps.Offset(RingInput.FromSet(unsupported), bridgeGrow, miter);
                    d = DiffSafe(e, b, miter, ro);
                }
            }

            if (d.Count == 0)
            {
                continue;
            }

            upperGrown ??= window.UpperUnion.Count == 0 ? PolygonSet.Empty : RegionOps.Offset(RingInput.FromSet(window.UpperUnion), m, miter);
            PolygonSet t = upperGrown.Count == 0 ? d : DiffSafe(d, upperGrown, miter, ro);
            if (t.Count == 0)
            {
                continue; // 没有露出的顶面：A = E₁，与不拆分相同
            }

            PolygonSet tGrown = RegionOps.Offset(RingInput.FromSet(t), grow, miter);
            PolygonSet a = DiffSafe(e, tGrown, miter, ro);
            PolygonSet eIn = RegionOps.Offset(RingInput.FromSet(e), -s1, miter);
            PolygonSet pTop = eIn.Count == 0 ? PolygonSet.Empty : a.Count == 0 ? eIn : DiffSafe(eIn, a, miter, ro);
            if (p.GapFillEnabled)
            {
                PolygonSet tempGap = eIn.Count == 0 ? t
                    : RegionOps.Difference(RingInput.FromSet(t), FillRule.NonZero, RingInput.FromSet(eIn), FillRule.NonZero, ro);
                if (tempGap.Count > 0)
                {
                    a = a.Count == 0 ? tempGap
                        : RegionOps.Union(RingInput.FromRings([.. WallGenerator.RingsOf(a), .. WallGenerator.RingsOf(tempGap)]), FillRule.NonZero, merge);
                }
            }

            if (pTop.Count > 0)
            {
                PolygonSet grown = RegionOps.Offset(RingInput.FromSet(pTop), halfS1, miter);
                PolygonSet k = RegionOps.Offset(RingInput.FromSet(e), kGrow, miter);
                topFill[i] = k.Count == 0 ? PolygonSet.Empty
                    : RegionOps.Intersection(RingInput.FromSet(grown), FillRule.NonZero, RingInput.FromSet(k), FillRule.NonZero, ro);
                topRegion[i] = a.Count == 0 ? e : RegionOps.Difference(RingInput.FromSet(e), FillRule.NonZero, RingInput.FromSet(a), FillRule.NonZero, ro);
            }

            split[i] = true;
            aOf[i] = a;
            any = true;
        }

        if (!any)
        {
            return null;
        }

        var aRings = new List<Point2[]>();
        var gapRings = new List<Point2[]>();
        for (int i = 0; i < r.Count; i++)
        {
            if (aOf[i] is { } a)
            {
                aRings.AddRange(WallGenerator.RingsOf(a));
            }
        }

        for (int j = 0; j < f1.Count; j++)
        {
            if (!split[owner[j]])
            {
                gapRings.AddRange(f1[j].Rings());
            }
        }

        gapRings.AddRange(aRings);
        PolygonSet aAll = aRings.Count == 0 ? PolygonSet.Empty : RegionOps.Union(RingInput.FromRings(aRings), FillRule.NonZero, merge);
        PolygonSet firstForGaps = gapRings.Count == 0 ? PolygonSet.Empty : RegionOps.Union(RingInput.FromRings(gapRings), FillRule.NonZero, merge);
        return new TopSplit(islandOf, split, aAll, aOf, firstForGaps, topFill, topRegion);
    }

    /// <summary>a − (b ⊕ 10 nm)，miter（原版 diff_ex(…, ApplySafetyOffset::Yes)；b 为空时为 a）。</summary>
    private static PolygonSet DiffSafe(PolygonSet a, PolygonSet b, in OffsetOptions miter, in RegionOptions ro)
    {
        if (a.Count == 0 || b.Count == 0)
        {
            return a;
        }

        PolygonSet grown = RegionOps.Offset(RingInput.FromSet(b), CounterboreBridging.SafetyNm, miter);
        return RegionOps.Difference(RingInput.FromSet(a), FillRule.NonZero, RingInput.FromSet(grown), FillRule.NonZero, ro);
    }
}
