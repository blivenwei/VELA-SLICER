using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Slicing;

/// <summary>
/// 布尔接缝的产品实现：直接调用 GEO 区域管线 <see cref="RegionOps"/>。结果简化容差取规格默认值（<see cref="RegionOptions.DefaultSimplifyTolerance"/>，2 nm）。
/// </summary>
public sealed class GeoRegionBoolean : IRegionBoolean
{
    public static GeoRegionBoolean Instance { get; } = new();

    /// <summary>显式参数：simplify_tolerance = 2 nm、min_area = 0、min_hole_area = 0（不做面积过滤）。</summary>
    internal static RegionOptions Options => new() { SimplifyTolerance = RegionOptions.DefaultSimplifyTolerance, MinArea = 0, MinHoleArea = 0 };

    public PolygonSet Combine(BooleanKind op, IReadOnlyList<Point2[]> subject, FillRule subjectFill, IReadOnlyList<Point2[]> clip, FillRule clipFill)
    {
        ArgumentNullException.ThrowIfNull(subject);
        ArgumentNullException.ThrowIfNull(clip);
        RegionOptions o = Options;
        if (clip.Count == 0)
        {
            // 单组：并集与差集都退化为按 subject 填充规则的规范化；交集为空。
            return op == BooleanKind.Intersection || subject.Count == 0 ? PolygonSet.Empty : RegionOps.Union(RingInput.FromRings(subject), subjectFill, o);
        }

        if (subject.Count == 0)
        {
            return op == BooleanKind.Union ? RegionOps.Union(RingInput.FromRings(clip), clipFill, o) : PolygonSet.Empty;
        }

        BooleanOp geo = op switch
        {
            BooleanKind.Union => BooleanOp.Union,
            BooleanKind.Difference => BooleanOp.Difference,
            BooleanKind.Intersection => BooleanOp.Intersection,
            _ => throw new ArgumentOutOfRangeException(nameof(op)),
        };
        return RegionOps.Boolean(geo, RingInput.FromRings(subject), subjectFill, RingInput.FromRings(clip), clipFill, o);
    }
}

/// <summary>
/// 偏置接缝的产品实现：<see cref="RegionOps.Offset"/>。闭运算为 round、圆弧容差固定 1 µm；象脚与 XY 补偿为 miter，miter 限制取默认 2。
/// </summary>
public sealed class GeoRegionOffset : IRegionOffset
{
    public static GeoRegionOffset Instance { get; } = new();

    public PolygonSet Offset(PolygonSet input, long delta, OffsetJoin join)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (delta == 0 || input.Count == 0)
        {
            return input;
        }

        var o = new OffsetOptions
        {
            Region = GeoRegionBoolean.Options with { AssumeCanonical = true },
            Join = join == OffsetJoin.Round ? JoinKind.Round : JoinKind.Miter,
            MiterLimit = join == OffsetJoin.Miter3 ? 3.0 : 2.0, // 默认 miter_limit 2；XY 补偿为 3
            ArcTolerance = 1000, // 1 µm，固定
        };
        return RegionOps.Offset(RingInput.FromSet(input), delta, o);
    }
}
