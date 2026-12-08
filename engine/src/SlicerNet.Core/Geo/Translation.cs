using System;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.Geo;

/// <summary>任务级平移的选择结果。</summary>
public readonly record struct OffsetResult(Point3 Offset, int RejectedAxis, Int128 RejectedSpan)
{
    /// <summary>无轴被拒绝时为 −1。</summary>
    public bool IsOk => RejectedAxis < 0;
}

/// <summary>越界平移原语：只平移越域的轴。</summary>
public static class Translation
{
    /// <summary>跨度上限 2^32 − 2：超过即拒绝。</summary>
    public const long MaxSpan = (1L << 32) - 2;

    /// <summary>逐轴选择偏移；中心与跨度用 Int128 计算，坐标可达 ±2^63。纯函数。</summary>
    public static OffsetResult ChooseOffset(BoundingBox3 box)
    {
        if (box.IsEmpty)
        {
            return new OffsetResult(default, -1, 0);
        }

        long dx = AxisOffset(box.Min.X, box.Max.X, out Int128 sx);
        if (dx == long.MinValue)
        {
            return new OffsetResult(default, 0, sx);
        }

        long dy = AxisOffset(box.Min.Y, box.Max.Y, out Int128 sy);
        if (dy == long.MinValue)
        {
            return new OffsetResult(default, 1, sy);
        }

        long dz = AxisOffset(box.Min.Z, box.Max.Z, out Int128 sz);
        if (dz == long.MinValue)
        {
            return new OffsetResult(default, 2, sz);
        }

        return new OffsetResult(new Point3(dx, dy, dz), -1, 0);
    }

    /// <summary>逐点整数平移。前置条件：结果在允许域内（由 <see cref="ChooseOffset"/> 保证）。</summary>
    public static void Translate(Span<Point2> points, Point2 offset)
    {
        for (int i = 0; i < points.Length; i++)
        {
            points[i] = new Point2(points[i].X + offset.X, points[i].Y + offset.Y);
        }
    }

    /// <inheritdoc cref="Translate(Span{Point2}, Point2)"/>
    public static void Translate(Span<Point3> points, Point3 offset)
    {
        for (int i = 0; i < points.Length; i++)
        {
            points[i] = new Point3(points[i].X + offset.X, points[i].Y + offset.Y, points[i].Z + offset.Z);
        }
    }

    // 返回偏移；拒绝时返回 long.MinValue（偏移不可能取到该值）并给出跨度。
    private static long AxisOffset(long min, long max, out Int128 span)
    {
        span = (Int128)max - min;
        if (CoordinateDomain.Contains(min) && CoordinateDomain.Contains(max))
        {
            return 0;
        }

        if (span > MaxSpan)
        {
            return long.MinValue;
        }

        Int128 center = Rounding.FloorDiv((Int128)min + max, 2);
        return (long)(-center);
    }
}
