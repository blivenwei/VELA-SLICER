using System;
using System.Runtime.CompilerServices;

namespace SlicerNet.Core.Geo.Spatial;

/// <summary>索引与简化共用的精确判定。前置条件：坐标在允许域内。</summary>
internal static class SpatialMath
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool BoxesOverlap(long aMinX, long aMinY, long aMaxX, long aMaxY, long bMinX, long bMinY, long bMaxX, long bMaxY) =>
        aMinX <= bMaxX && bMinX <= aMaxX && aMinY <= bMaxY && bMinY <= aMaxY;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool PointInBox(Point2 p, Point2 min, Point2 max) =>
        p.X >= min.X && p.X <= max.X && p.Y >= min.Y && p.Y <= max.Y;

    /// <summary>闭线段 ab 与闭盒是否有公共点。分离轴：x、y 与 ab 的法向（盒四角不全严格在同侧）。</summary>
    public static bool SegmentIntersectsBox(Point2 a, Point2 b, Point2 min, Point2 max)
    {
        if (!BoxesOverlap(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.X, b.X), Math.Max(a.Y, b.Y), min.X, min.Y, max.X, max.Y))
        {
            return false;
        }

        int s0 = Predicates.Orient(a, b, min);
        int s1 = Predicates.Orient(a, b, new Point2(max.X, min.Y));
        int s2 = Predicates.Orient(a, b, max);
        int s3 = Predicates.Orient(a, b, new Point2(min.X, max.Y));
        bool allPositive = s0 > 0 && s1 > 0 && s2 > 0 && s3 > 0;
        bool allNegative = s0 < 0 && s1 < 0 && s2 < 0 && s3 < 0;
        return !allPositive && !allNegative;
    }

    /// <summary>点 p 是否在闭线段 ab 上（a 可以等于 b）。</summary>
    public static bool PointOnSegment(Point2 p, Point2 a, Point2 b)
    {
        if (a == b)
        {
            return p == a;
        }

        return Predicates.Orient(a, b, p) == 0
            && p.X >= Math.Min(a.X, b.X) && p.X <= Math.Max(a.X, b.X)
            && p.Y >= Math.Min(a.Y, b.Y) && p.Y <= Math.Max(a.Y, b.Y);
    }

    /// <summary>两条闭线段是否有公共点（任一方可以零长）。</summary>
    public static bool SegmentsIntersect(Point2 a0, Point2 a1, Point2 b0, Point2 b1)
    {
        if (a0 == a1)
        {
            return PointOnSegment(a0, b0, b1);
        }

        if (b0 == b1)
        {
            return PointOnSegment(b0, a0, a1);
        }

        return Predicates.ClassifySegments(a0, a1, b0, b1) != SegmentRelation.Disjoint;
    }

    /// <summary>|p − q|²，精确（&lt; 2^65）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static UInt128 DistanceSquared(long px, long py, long qx, long qy)
    {
        long dx = px - qx;
        long dy = py - qy;
        return (UInt128)Math.BigMul(dx, dx) + (UInt128)Math.BigMul(dy, dy);
    }

    /// <summary>点到闭盒的距离平方；点在盒内或盒边上为 0。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static UInt128 BoxDistanceSquared(long qx, long qy, long minX, long minY, long maxX, long maxY)
    {
        long dx = qx < minX ? minX - qx : qx > maxX ? qx - maxX : 0;
        long dy = qy < minY ? minY - qy : qy > maxY ? qy - maxY : 0;
        return (UInt128)Math.BigMul(dx, dx) + (UInt128)Math.BigMul(dy, dy);
    }

    /// <summary>距离上限 r（≥ 0）的平方。r ≥ 2^33 时饱和（域内 d² &lt; 2^65 &lt; (2^33)²）。</summary>
    public static UInt128 RadiusSquared(long r)
    {
        long c = Math.Min(r, 1L << 33);
        return (UInt128)Math.BigMul(c, c);
    }
}
