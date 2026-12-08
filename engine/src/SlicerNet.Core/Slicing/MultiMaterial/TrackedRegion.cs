using System;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Slicing.MultiMaterial;

/// <summary>P3 之后成为区域边界的运算种类（设计不变式 (b)）。只在 P4 单元内使用，不进 <c>LayerRegion</c> 与规范字节。</summary>
[Flags]
public enum RegionLineage : byte
{
    None = 0,
    Boolean = 1,
    Offset = 2,
    Simplify = 4,
}

/// <summary>P4 单元内带运算计数 k 与血统的区域。每调用一次 S-GEO-002 的布尔、偏置或简化入口、且其输出成为区域边界的，k 加 1；多输入运算取各输入 k 的最大值加 1。起点为 P3 截面已经过的运算次数 k_P3。
/// 断言自身的偏置与求交不经本类型，不计入 k。</summary>
public readonly record struct TrackedRegion(PolygonSet Region, int OpCount, RegionLineage Lineage)
{
    /// <summary>P3 截面作为起点：k = k_P3，血统为空（P3 之前的运算不计入血统）。</summary>
    public static TrackedRegion FromP3(PolygonSet section, int opCountP3)
    {
        ArgumentNullException.ThrowIfNull(section);
        ArgumentOutOfRangeException.ThrowIfNegative(opCountP3);
        return new(section, opCountP3, RegionLineage.None);
    }

    /// <summary>带余量减除：k(X′) = max(k_X, k_Y + 1) + 1；对 Y 的偏置只进减数，X′ 的血统只加"布尔"。Y 为多块时调用方先求并（计 1 次）。</summary>
    public static TrackedRegion SubtractWithMargin(TrackedRegion x, TrackedRegion y, in RegionOptions options, out Int128 conflictArea2)
    {
        (PolygonSet result, Int128 conflict) = RegionOps.SubtractWithMargin(x.Region, y.Region, options);
        conflictArea2 = conflict;
        return new(result, Math.Max(x.OpCount, y.OpCount + 1) + 1, x.Lineage | RegionLineage.Boolean);
    }

    /// <summary>一次多输入求并：k = max k_i + 1（一次计 1 次，分次求并由调用方按实际次数累加）。</summary>
    public static TrackedRegion Union(ReadOnlySpan<TrackedRegion> parts, in RegionOptions options)
    {
        if (parts.Length == 1)
        {
            return parts[0]; // 单块不做运算，不计数
        }

        var rings = new System.Collections.Generic.List<Point2[]>();
        int k = 0;
        RegionLineage lineage = RegionLineage.Boolean;
        foreach (TrackedRegion p in parts)
        {
            for (int i = 0; i < p.Region.Count; i++)
            {
                rings.AddRange(p.Region[i].Rings());
            }

            k = Math.Max(k, p.OpCount);
            lineage |= p.Lineage;
        }

        return new(RegionOps.Union(RingInput.FromRings(rings), FillRule.NonZero, options), k + 1, lineage);
    }

    /// <summary>求交（修饰体切分 C ∩ M 等）：k = max(k_x, k_y) + 1；两方的边界都可能成为结果边界，血统取并。</summary>
    public static TrackedRegion Intersect(TrackedRegion x, TrackedRegion y, in RegionOptions options) =>
        Binary(BooleanOp.Intersection, x, y, options);

    /// <summary>不带余量的差（修饰体切分 C − M 等）：k = max(k_x, k_y) + 1，血统取并。</summary>
    public static TrackedRegion Subtract(TrackedRegion x, TrackedRegion y, in RegionOptions options) =>
        Binary(BooleanOp.Difference, x, y, options);

    private static TrackedRegion Binary(BooleanOp op, TrackedRegion x, TrackedRegion y, in RegionOptions options) =>
        new(RegionOps.Boolean(op, RingInput.FromSet(x.Region), FillRule.NonZero, RingInput.FromSet(y.Region), FillRule.NonZero, options),
            Math.Max(x.OpCount, y.OpCount) + 1, x.Lineage | y.Lineage | RegionLineage.Boolean);
}
