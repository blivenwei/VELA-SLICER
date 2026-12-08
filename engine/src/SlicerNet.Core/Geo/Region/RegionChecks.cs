using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Geo;

/// <summary>
/// 多材料容差断言的共用判定函数。P4 的三条断言、P5a 的双检与各项核对都调用这一份，不得另写。
/// 这里的偏置、差集与交集一律取 <c>MinArea</c> = <c>MinHoleArea</c> = 0、<c>SimplifyTolerance</c> = 0；"非空"指结果含任何多边形。
/// 这些运算只用于判定，不产生交给路径生成的区域，不计入运算链 k。
/// </summary>
public static class RegionChecks
{
    private static RegionOptions Exact => new() { MinArea = 0, MinHoleArea = 0, SimplifyTolerance = 0 };

    /// <summary>
    /// 双向容差重叠：Inset(a, d) 与 b 的内部相交，或 a 与 Inset(b, d) 的内部相交时为真。Inset(X, d) = Offset(X, −d)，方接（结果 ⊆ 圆盘腐蚀）。
    /// 交集不实际求出，由 <see cref="Predicates.InteriorsIntersect"/> 判定（比构造交集更早判真，fail-closed）。
    /// 求值次序固定：先 Inset(b, d)，为真即返回；再 Inset(a, d)。Inset 为空（区域整体窄于 2d）时该项为假。
    /// </summary>
    public static bool OverlapsBeyondTolerance(PolygonSet a, PolygonSet b, long toleranceNm)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(toleranceNm);
        if (a.Count == 0 || b.Count == 0)
        {
            return false;
        }

        return OverlapsBeyondTolerance(a, b, InsetForOverlap(b, toleranceNm), toleranceNm);
    }

    /// <summary><see cref="OverlapsBeyondTolerance(PolygonSet, PolygonSet, long)"/> 用的 Inset(b, d)：同一 b 与多个 a 判定时先求一次。</summary>
    internal static PolygonSet InsetForOverlap(PolygonSet b, long toleranceNm)
    {
        ArgumentNullException.ThrowIfNull(b);
        return b.Count == 0 ? PolygonSet.Empty : Offset(b, -toleranceNm, JoinKind.Square);
    }

    internal static bool OverlapsBeyondTolerance(PolygonSet a, PolygonSet b, PolygonSet insetB, long toleranceNm)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        ArgumentNullException.ThrowIfNull(insetB);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(toleranceNm);
        if (a.Count == 0 || b.Count == 0)
        {
            return false;
        }

        if (Predicates.InteriorsIntersect(a, insetB))
        {
            return true;
        }

        PolygonSet insetA = Offset(a, -toleranceNm, JoinKind.Square);
        return Predicates.InteriorsIntersect(insetA, b);
    }

    /// <summary>不外长：a − offset(u0, d) 非空时为真（斜接外扩）。</summary>
    public static bool GrowsOutside(PolygonSet a, PolygonSet u0, long toleranceNm)
    {
        ArgumentNullException.ThrowIfNull(u0);
        return GrowsOutsideAny(a, [u0], toleranceNm);
    }

    /// <summary>a − (offset(b_1, d) ∪ … ∪ offset(b_n, d)) 非空时为真。各 offset 逐个作为减数，一次差集，不先求并；外扩口径与 <see cref="GrowsOutside"/> 相同。d = 0
    /// 时直接以 b_i 为减数。</summary>
    public static bool GrowsOutsideAny(PolygonSet a, ReadOnlySpan<PolygonSet> bounds, long toleranceNm)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentOutOfRangeException.ThrowIfNegative(toleranceNm);
        if (a.Count == 0)
        {
            return false;
        }

        var subtrahends = new PolygonSet[bounds.Length];
        for (int i = 0; i < bounds.Length; i++)
        {
            ArgumentNullException.ThrowIfNull(bounds[i]);
            subtrahends[i] = toleranceNm == 0 ? bounds[i] : Offset(bounds[i], toleranceNm, JoinKind.Miter);
        }

        return NonEmptyDifference(a, subtrahends);
    }

    /// <summary>不漏块（没有跨组让出时）：u0 − ⋃ offset(piece_i, w) 非空时为真。斜接外扩 ⊇ 圆盘膨胀，所以能盖住宽 ≤ 2w 的缝。</summary>
    public static bool LeavesGap(PolygonSet u0, ReadOnlySpan<PolygonSet> pieces, long gapNm)
    {
        ArgumentNullException.ThrowIfNull(u0);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(gapNm);
        var expanded = new PolygonSet[pieces.Length];
        for (int i = 0; i < pieces.Length; i++)
        {
            ArgumentNullException.ThrowIfNull(pieces[i]);
            expanded[i] = Offset(pieces[i], gapNm, JoinKind.Miter);
        }

        return LeavesGapExpanded(u0, expanded);
    }

    /// <summary>不漏块：u0 − ⋃ expandedSubtrahends_i 非空时为真，一次差集，各项逐个作为减数。调用方先求好 offset(·, w)（斜接）与 ∩ D(I)。</summary>
    public static bool LeavesGapExpanded(PolygonSet u0, ReadOnlySpan<PolygonSet> expandedSubtrahends)
    {
        ArgumentNullException.ThrowIfNull(u0);
        if (u0.Count == 0)
        {
            return false;
        }

        return NonEmptyDifference(u0, expandedSubtrahends);
    }

    /// <summary>断言用的扩张 offset(x, δ)（斜接 limit 2，<c>SimplifyTolerance</c> = 0，<c>MinArea</c> = <c>MinHoleArea</c> =
    /// 0）：只供断言的调用方预先求减数与上界，结果不交给路径生成，不计入运算链 k。</summary>
    public static PolygonSet Expand(PolygonSet x, long deltaNm)
    {
        ArgumentNullException.ThrowIfNull(x);
        ArgumentOutOfRangeException.ThrowIfNegative(deltaNm);
        return deltaNm == 0 ? x : Offset(x, deltaNm, JoinKind.Miter);
    }

    private static PolygonSet Offset(PolygonSet x, long delta, JoinKind join) =>
        x.Count == 0 ? PolygonSet.Empty : RegionOps.Offset(RingInput.FromSet(x), delta, new OffsetOptions { Region = Exact, Join = join, MiterLimit = 2.0 });

    private static bool NonEmptyDifference(PolygonSet x, ReadOnlySpan<PolygonSet> subtrahends)
    {
        var rings = new List<Point2[]>();
        foreach (PolygonSet s in subtrahends)
        {
            for (int i = 0; i < s.Count; i++)
            {
                rings.AddRange(s[i].Rings());
            }
        }

        if (rings.Count == 0)
        {
            return true;
        }

        PolygonSet rest = RegionOps.Difference(RingInput.FromSet(x), FillRule.NonZero, RingInput.FromRings(rings), FillRule.NonZero, Exact);
        return rest.Count > 0;
    }
}
