using System;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.SegmentVoronoi;

namespace SlicerNet.Core.Walls.Arachne;

/// <summary>变线宽墙共用的整数几何小工具，数值口径照参照实现〔Lix `Point.hpp`、`Line.hpp`、`Arachne/utils/linearAlg2D.hpp`〕：整数向量长度 = ⌊√(x² + y²)⌋（64
/// 位平方和转双精度开方后截断）；投影点等"cast"处向零截断，rotate / round 处四舍五入远离零。</summary>
internal static class ArachneMath
{
    /// <summary>原版 SCALED_EPSILON（nm）。</summary>
    internal const long ScaledEpsilon = 100;

    internal static long Norm(long x, long y) => (long)Math.Sqrt((double)((x * x) + (y * y)));

    internal static long Norm(Point2 v) => Norm(v.X, v.Y);

    internal static long Dist(Point2 a, Point2 b) => Norm(a.X - b.X, a.Y - b.Y);

    internal static long SquaredNorm(Point2 v) => (v.X * v.X) + (v.Y * v.Y);

    internal static Point2 Sub(Point2 a, Point2 b) => new(a.X - b.X, a.Y - b.Y);

    internal static Point2 Add(Point2 a, Point2 b) => new(a.X + b.X, a.Y + b.Y);

    /// <summary>原版 shorter_then：|v| ≤ len（先按分量快速排除）。</summary>
    internal static bool ShorterThen(Point2 v, long len)
    {
        if (v.X > len || v.X < -len || v.Y > len || v.Y < -len)
        {
            return false;
        }

        return SquaredNorm(v) <= len * len;
    }

    /// <summary>点到无限长直线 ab 的垂足（向零截断）与距离平方（原版 line_alg::distance_to_infinite_squared）。</summary>
    internal static double ProjectInfinite(Point2 a, Point2 b, Point2 p, out Point2 foot)
    {
        double vx = b.X - (double)a.X, vy = b.Y - (double)a.Y;
        double ax = p.X - (double)a.X, ay = p.Y - (double)a.Y;
        double l2 = (vx * vx) + (vy * vy);
        if (l2 == 0)
        {
            foot = a;
            return (ax * ax) + (ay * ay);
        }

        double t = ((ax * vx) + (ay * vy)) / l2;
        foot = new Point2((long)(a.X + (t * vx)), (long)(a.Y + (t * vy)));
        double dx = (t * vx) - ax, dy = (t * vy) - ay;
        return (dx * dx) + (dy * dy);
    }

    /// <summary>点到线段 ab 的最近点（端点外取端点；向零截断）与距离平方（原版 line_alg::distance_to_squared）。</summary>
    internal static double ProjectSegment(Point2 a, Point2 b, Point2 p, out Point2 nearest)
    {
        double vx = b.X - (double)a.X, vy = b.Y - (double)a.Y;
        double ax = p.X - (double)a.X, ay = p.Y - (double)a.Y;
        double l2 = (vx * vx) + (vy * vy);
        if (l2 == 0)
        {
            nearest = a;
            return (ax * ax) + (ay * ay);
        }

        double t = ((ax * vx) + (ay * vy)) / l2;
        if (t <= 0)
        {
            nearest = a;
            return (ax * ax) + (ay * ay);
        }

        if (t >= 1)
        {
            nearest = b;
            double bx = p.X - (double)b.X, by = p.Y - (double)b.Y;
            return (bx * bx) + (by * by);
        }

        nearest = new Point2((long)(a.X + (t * vx)), (long)(a.Y + (t * vy)));
        double dx = (t * vx) - ax, dy = (t * vy) - ay;
        return (dx * dx) + (dy * dy);
    }

    /// <summary>点到直线 ab 的距离（原版 Line::distance_to_infinite）。</summary>
    internal static double DistanceToInfinite(Point2 p, Point2 a, Point2 b) => Math.Sqrt(ProjectInfinite(a, b, p, out _));

    /// <summary>两条无限长直线的交点（原版 Line::intersection_infinite：分母 |·| &lt; 1e-5 视为平行；结果向零截断）。</summary>
    internal static bool IntersectInfinite(Point2 a0, Point2 a1, Point2 b0, Point2 b1, out Point2 point)
    {
        double v12x = b0.X - (double)a0.X, v12y = b0.Y - (double)a0.Y;
        double v1x = a1.X - (double)a0.X, v1y = a1.Y - (double)a0.Y;
        double v2x = b1.X - (double)b0.X, v2y = b1.Y - (double)b0.Y;
        double denom = (v1x * v2y) - (v1y * v2x);
        if (Math.Abs(denom) < 1e-5)
        {
            point = default;
            return false;
        }

        double t1 = ((v12x * v2y) - (v12y * v2x)) / denom;
        double rx = a0.X + (t1 * v1x), ry = a0.Y + (t1 * v1y);
        if (rx > long.MaxValue || rx < long.MinValue || ry > long.MaxValue || ry < long.MinValue)
        {
            point = default;
            return false;
        }

        point = new Point2((long)rx, (long)ry);
        return true;
    }

    /// <summary>原版 Point::rotated(cos, sin)：逐分量 round（半数远离零）。</summary>
    internal static Point2 Rotated(long x, long y, double cos, double sin) =>
        new(MedialAxisGeometry.RoundHalfAway((cos * x) - (sin * y)), MedialAxisGeometry.RoundHalfAway((cos * y) + (sin * x)));

    /// <summary>原版 pointIsLeftOfLine：(b − a) × (p − a)。</summary>
    internal static long LeftOfLine(Point2 p, Point2 a, Point2 b) => ((b.X - a.X) * (p.Y - a.Y)) - ((b.Y - a.Y) * (p.X - a.X));

    /// <summary>原版 LinearAlg2D::getAngleLeft：b 处从 ba 逆时针量到 bc 的角，[0, 2π)，单精度。</summary>
    internal static float AngleLeft(Point2 a, Point2 b, Point2 c)
    {
        long bax = a.X - b.X, bay = a.Y - b.Y, bcx = c.X - b.X, bcy = c.Y - b.Y;
        long dot = (bax * bcx) + (bay * bcy);
        long det = (bax * bcy) - (bay * bcx);
        if (det == 0)
        {
            if ((bax != 0 && (bax > 0) == (bcx > 0)) || (bax == 0 && (bay > 0) == (bcy > 0)))
            {
                return 0;
            }

            return (float)Math.PI;
        }

        float angle = (float)-Math.Atan2(det, dot);
        return angle >= 0 ? angle : (float)((Math.PI * 2) + angle);
    }

    /// <summary>原版 normal(p, len)：沿 p 方向长 len 的向量（整数除法）；|p| &lt; 1 时为 (len, 0)。</summary>
    internal static Point2 Normal(Point2 p, long len)
    {
        long l = Norm(p);
        return l < 1 ? new Point2(len, 0) : new Point2(p.X * len / l, p.Y * len / l);
    }

    /// <summary>原版 Polygon::is_clockwise（有向面积 &lt; 0）。</summary>
    internal static bool IsClockwise(ReadOnlySpan<Point2> ring) => Area2(ring) < 0;

    internal static Int128 Area2(ReadOnlySpan<Point2> ring)
    {
        Int128 a = 0;
        int n = ring.Length;
        for (int i = 0, j = n - 1; i < n; j = i++)
        {
            a += ((Int128)ring[j].X * ring[i].Y) - ((Int128)ring[j].Y * ring[i].X);
        }

        return a;
    }
}
