using System;

namespace SlicerNet.Core.Geo.SegmentVoronoi;

/// <summary>中轴线用的小几何函数。数值语义照参照实现的对应原语，以便取整、容差与之一致：双精度 → 整数有两种：<see cref="RoundHalfAway"/>（〔Lix Point.hpp〕<c>Point(double, double)</c>
/// 的 std::round，半数远离零）与 <see cref="Truncate"/>（Eigen <c>cast&lt;coord_t&gt;()</c>，向零截断）。</summary>
internal static class MedialAxisGeometry
{
    /// <summary>libslic3r EPSILON（1e-4）：直线求交的平行判据。</summary>
    public const double Epsilon = 1e-4;

    public const double ScaledEpsilon = 100.0;

    public static long RoundHalfAway(double v)
    {
        double t = Math.Truncate(v);
        double frac = v - t;
        if (frac >= 0.5)
        {
            t += 1.0;
        }
        else if (frac <= -0.5)
        {
            t -= 1.0;
        }

        return (long)t;
    }

    /// <summary>向零截断（Eigen cast&lt;coord_t&gt;）。</summary>
    public static long Truncate(double v) => (long)v;

    public static Point2 RoundPoint(double x, double y) => new(RoundHalfAway(x), RoundHalfAway(y));

    public static double Length(Point2 a, Point2 b)
    {
        double dx = b.X - a.X;
        double dy = b.Y - a.Y;
        return Math.Sqrt((dx * dx) + (dy * dy));
    }

    /// <summary>点到线段的距离（〔Lix Line.hpp〕distance_to：投影参数 t ≤ 0 取 a、t ≥ 1 取 b）。</summary>
    public static double DistanceToSegment(Point2 a, Point2 b, Point2 p)
    {
        double vx = b.X - a.X;
        double vy = b.Y - a.Y;
        double px = p.X - a.X;
        double py = p.Y - a.Y;
        double len2 = (vx * vx) + (vy * vy);
        if (len2 == 0.0)
        {
            return Math.Sqrt((px * px) + (py * py));
        }

        double t = ((px * vx) + (py * vy)) / len2;
        if (t <= 0.0)
        {
            return Math.Sqrt((px * px) + (py * py));
        }

        if (t >= 1.0)
        {
            double qx = p.X - b.X;
            double qy = p.Y - b.Y;
            return Math.Sqrt((qx * qx) + (qy * qy));
        }

        double rx = (t * vx) - px;
        double ry = (t * vy) - py;
        return Math.Sqrt((rx * rx) + (ry * ry));
    }

    /// <summary>线段方向角，取值 [0, 2π)（〔Lix Line.cpp〕orientation）。</summary>
    public static double Orientation(Point2 a, Point2 b)
    {
        double angle = Math.Atan2(b.Y - a.Y, b.X - a.X);
        return angle < 0 ? (2.0 * Math.PI) + angle : angle;
    }

    /// <summary>两线段求交（〔Lix Line.hpp〕line_alg::intersection）：叉积 |denom| &lt; EPSILON 视为平行不交；两参数都在 [0, 1] 内为交，交点 = 第一条线段上的点，向零截断为整数。</summary>
    public static bool TryIntersect(Point2 a1, Point2 b1, Point2 a2, Point2 b2, out Point2 hit)
    {
        double v1x = b1.X - a1.X;
        double v1y = b1.Y - a1.Y;
        double v2x = b2.X - a2.X;
        double v2y = b2.Y - a2.Y;
        double denom = (v1x * v2y) - (v1y * v2x);
        hit = default;
        if (Math.Abs(denom) < Epsilon)
        {
            return false;
        }

        double wx = a1.X - a2.X;
        double wy = a1.Y - a2.Y;
        double s1 = ((v2x * wy) - (v2y * wx)) / denom;
        double s2 = ((v1x * wy) - (v1y * wx)) / denom;
        if (s1 < 0 || s1 > 1.0 || s2 < 0 || s2 > 1.0)
        {
            return false;
        }

        hit = new Point2(Truncate(a1.X + (s1 * v1x)), Truncate(a1.Y + (s1 * v1y)));
        return true;
    }

    /// <summary>环与线段的第一个交点（〔Lix Polygon.cpp〕Polygon::intersection）：先查首尾闭合边（方向为首点 → 末点），再按顶点次序查各边，返回最先找到的交点。</summary>
    public static bool TryIntersectRing(ReadOnlySpan<Point2> ring, Point2 a, Point2 b, out Point2 hit)
    {
        hit = default;
        if (ring.Length < 2)
        {
            return false;
        }

        if (TryIntersect(ring[0], ring[^1], a, b, out hit))
        {
            return true;
        }

        for (int i = 1; i < ring.Length; i++)
        {
            if (TryIntersect(ring[i - 1], ring[i], a, b, out hit))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>点是否在环上（〔Lix Polygon.hpp on_boundary、Polygon.cpp point_projection〕）：取各顶点与边内垂足（垂足坐标 floor(x + 0.5)）中最近者作投影，投影与点的距离平方
    /// &lt; eps² 即在环上。</summary>
    public static bool OnRing(ReadOnlySpan<Point2> ring, Point2 p, double eps)
    {
        if (ring.Length == 0)
        {
            return false;
        }

        Point2 proj = p;
        double best = double.MaxValue;
        for (int i = 0; i < ring.Length; i++)
        {
            Point2 q0 = ring[i];
            Point2 q1 = ring[i + 1 == ring.Length ? 0 : i + 1];
            Consider(q0, ref best, ref proj, p);
            Consider(q1, ref best, ref proj, p);
            double vx = q1.X - q0.X;
            double vy = q1.Y - q0.Y;
            double div = (vx * vx) + (vy * vy);
            if (div > 0.0)
            {
                double t = (((double)(p.X - q0.X) * vx) + ((double)(p.Y - q0.Y) * vy)) / div;
                if (t > 0.0 && t < 1.0)
                {
                    var foot = new Point2((long)Math.Floor(q0.X + (t * vx) + 0.5), (long)Math.Floor(q0.Y + (t * vy) + 0.5));
                    Consider(foot, ref best, ref proj, p);
                }
            }
        }

        double ex = proj.X - p.X;
        double ey = proj.Y - p.Y;
        return (ex * ex) + (ey * ey) < eps * eps;
    }

    private static void Consider(Point2 candidate, ref double best, ref Point2 proj, Point2 p)
    {
        double d = Length(p, candidate);
        if (d < best)
        {
            best = d;
            proj = candidate;
        }
    }

    public static bool OnBoundary(Polygon polygon, Point2 p, double eps)
    {
        if (OnRing(polygon.Outer, p, eps))
        {
            return true;
        }

        for (int h = 0; h < polygon.HoleCount; h++)
        {
            if (OnRing(polygon.Hole(h), p, eps))
            {
                return true;
            }
        }

        return false;
    }
}
