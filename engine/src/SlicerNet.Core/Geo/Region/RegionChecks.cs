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
    /// 时直接以 b_i 为减数。d &gt; 0 时 b_i 本身也作减数：库后端的偏置照原版先抽稀短边（<c>LibraryBackend.AddDecimated</c>），
    /// 宽不到 d 的细三角岛抽稀后不足 3 点即被丢掉，offset(b_i, d) 因而不一定 ⊇ b_i；判定要的是"超出 b_i 的 d 邻域"，b_i 内的点一律不算外长
    /// （sm-31650：P3 截面里长 76 µm、宽约 12 nm 的细三角岛同时在 a 与 U_0 中，偏置后的 U_0 没有它，断言误报）。</summary>
    public static bool GrowsOutsideAny(PolygonSet a, ReadOnlySpan<PolygonSet> bounds, long toleranceNm)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentOutOfRangeException.ThrowIfNegative(toleranceNm);
        if (a.Count == 0)
        {
            return false;
        }

        var subtrahends = new PolygonSet[toleranceNm == 0 ? bounds.Length : 2 * bounds.Length];
        for (int i = 0; i < bounds.Length; i++)
        {
            ArgumentNullException.ThrowIfNull(bounds[i]);
            if (toleranceNm == 0)
            {
                subtrahends[i] = bounds[i];
            }
            else
            {
                subtrahends[2 * i] = Offset(bounds[i], toleranceNm, JoinKind.Miter);
                subtrahends[(2 * i) + 1] = bounds[i];
            }
        }

        return NonEmptyDifference(a, subtrahends, ignoreRoundingSlivers: toleranceNm > 0);
    }

    /// <summary>不漏块（没有跨组让出时）：u0 − ⋃ offset(piece_i, w) 非空时为真。斜接外扩 ⊇ 圆盘膨胀，所以能盖住宽 ≤ 2w 的缝。</summary>
    public static bool LeavesGap(PolygonSet u0, ReadOnlySpan<PolygonSet> pieces, long gapNm)
    {
        ArgumentNullException.ThrowIfNull(u0);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(gapNm);
        // 各块本身也作减数：理由同 GrowsOutsideAny（偏置抽稀会丢掉宽不到 w 的细岛，块内的点不算漏）。
        var expanded = new PolygonSet[2 * pieces.Length];
        for (int i = 0; i < pieces.Length; i++)
        {
            ArgumentNullException.ThrowIfNull(pieces[i]);
            expanded[2 * i] = Offset(pieces[i], gapNm, JoinKind.Miter);
            expanded[(2 * i) + 1] = pieces[i];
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

        return NonEmptyDifference(u0, expandedSubtrahends, ignoreRoundingSlivers: true);
    }

    /// <summary>断言用的扩张 offset(x, δ)（斜接 limit 2，<c>SimplifyTolerance</c> = 0，<c>MinArea</c> = <c>MinHoleArea</c> =
    /// 0）：只供断言的调用方预先求减数与上界，结果不交给路径生成，不计入运算链 k。</summary>
    /// <remarks>结果为 offset(x, δ) ∪ x：库后端的偏置抽稀会丢掉宽不到 δ 的细岛（见 <see cref="GrowsOutsideAny"/>），并上 x 才保证 ⊇ x。</remarks>
    public static PolygonSet Expand(PolygonSet x, long deltaNm)
    {
        ArgumentNullException.ThrowIfNull(x);
        ArgumentOutOfRangeException.ThrowIfNegative(deltaNm);
        if (deltaNm == 0 || x.Count == 0)
        {
            return x;
        }

        PolygonSet grown = Offset(x, deltaNm, JoinKind.Miter);
        var rings = new List<Point2[]>();
        foreach (PolygonSet s in (ReadOnlySpan<PolygonSet>)[grown, x])
        {
            for (int i = 0; i < s.Count; i++)
            {
                rings.AddRange(s[i].Rings());
            }
        }

        return RegionOps.Union(RingInput.FromRings(rings), FillRule.NonZero, Exact);
    }

    private static PolygonSet Offset(PolygonSet x, long delta, JoinKind join) =>
        x.Count == 0 ? PolygonSet.Empty : RegionOps.Offset(RingInput.FromSet(x), delta, new OffsetOptions { Region = Exact, Join = join, MiterLimit = 2.0 });

    /// <summary>取整细条的半宽上限（nm）：差集剩下的块整体窄于 2 × 此值（两个 1 nm 格）时，只是判定本身的偏置与差集在退化边处把交点取整到整数 nm 的痕迹
    /// （见 <see cref="NonEmptyDifference"/>）。取 1 nm 而不取 S-MT-002 3.6.4a 的 √2 · e_b：现行检查有意把宽 6 nm 的细刺算作漏块（<c>PaintOpeningLossTests</c>），不放宽到那里。</summary>
    internal const long RoundingSliverHalfWidthNm = 1;

    /// <summary>
    /// x − ⋃ subtrahends 是否非空。<paramref name="ignoreRoundingSlivers"/>（带容差的判定）时，剩下的块按 <see cref="RoundingSliverHalfWidthNm"/> 方接内缩后为空的不算（D-MT-004）：
    /// 近乎共线的退化边（零宽楔、孔顶点贴在外轮廓边上）处，偏置与差集各自把交点取整到整数 nm，x 在容差内时差集仍可能剩下宽不到 2 nm 的细条
    /// （60469 圣诞花瓶：x ⊆ u0 逐点成立，x − offset(u0, 5 µm) 剩下长 16 µm、宽约 0.2 nm 的平行四边形）。宽 ≥ 2 nm 的剩余照常判为真；这远小于容差 d、w（5 µm、10 µm）与任何线宽。
    /// </summary>
    private static bool NonEmptyDifference(PolygonSet x, ReadOnlySpan<PolygonSet> subtrahends, bool ignoreRoundingSlivers)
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
        if (rest.Count == 0)
        {
            return false;
        }

        return !ignoreRoundingSlivers || Offset(rest, -RoundingSliverHalfWidthNm, JoinKind.Square).Count > 0;
    }
}
