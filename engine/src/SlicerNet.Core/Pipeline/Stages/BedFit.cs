using System;
using System.Collections.Generic;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.Pipeline.Stages;

internal enum BedFit
{
    /// <summary>凸包包含于床（闭集；边界接触视为在床内）。</summary>
    Inside,

    /// <summary>凸包与床（闭集）相交但不包含于床。</summary>
    PartlyOutside,

    /// <summary>凸包与床（闭集）不相交。</summary>
    CompletelyOutside,
}

/// <summary>
/// 精确整数判定：不按"顶点在床内的个数"推断。包含：凸包每条边按它与床边界的全部交点切成若干子段，每个端点与每个子段的中点（有理数，定宽 <see cref="Int256"/> 精确）
/// 都在闭床内；床为简单多边形（无孔），凸包边界在闭床内即凸包在闭床内，对凹床也精确。相交（闭集）：凸包某顶点在闭床内，或床某顶点在闭凸包内，或某对边相交。
/// <para>位宽：床须在允许域 |x|, |y| &lt; 2^31 内（<see cref="IsValidBed"/> 检查）；凸包顶点可为任意 long。整数点的判定只用 Int128 差（&lt; 2^64）与 Int256 积（&lt; 2^129）；
/// 子段中点的分子分母 &lt; 2^131，点在多边形内的判定式 &lt; 2^197，全在 Int256 内；越界时 <see cref="Int256"/> 抛出，不回绕。</para>
/// </summary>
internal static class BedGeometry
{
    public static BedFit Classify(ReadOnlySpan<Point2> hull, ReadOnlySpan<Point2> bed)
    {
        if (bed.Length < 3)
        {
            throw new ArgumentException("bed polygon needs at least 3 vertices", nameof(bed));
        }

        foreach (Point2 p in bed)
        {
            if (!InDomain(p))
            {
                throw new ArgumentOutOfRangeException(nameof(bed), "bed vertex outside the coordinate domain (S-GEO-001 3.1.2)");
            }
        }

        if (hull.IsEmpty)
        {
            return BedFit.Inside;
        }

        if (Contained(hull, bed))
        {
            return BedFit.Inside;
        }

        return Intersects(hull, bed) ? BedFit.PartlyOutside : BedFit.CompletelyOutside;
    }

    /// <summary>
    /// 床多边形可用：至少 3 个顶点、全部顶点在允许域内（几何判定只在域内保证精确）、面积非零、
    /// 简单（不相邻的边不相交，相邻的边只在公共顶点相接）。
    /// </summary>
    public static bool IsValidBed(ReadOnlySpan<Point2> bed)
    {
        int n = bed.Length;
        if (n < 3)
        {
            return false;
        }

        foreach (Point2 p in bed)
        {
            if (!InDomain(p))
            {
                return false;
            }
        }

        Int128 area2 = 0;
        for (int i = 0; i < n; i++)
        {
            Point2 a = bed[i];
            Point2 b = bed[(i + 1) % n];
            area2 += ((Int128)a.X * b.Y) - ((Int128)b.X * a.Y);
            if (a == b)
            {
                return false;
            }
        }

        if (area2 == 0)
        {
            return false;
        }

        for (int i = 0; i < n; i++)
        {
            Point2 a = bed[i];
            Point2 b = bed[(i + 1) % n];
            for (int j = i + 1; j < n; j++)
            {
                Point2 c = bed[j];
                Point2 d = bed[(j + 1) % n];
                bool adjacent = j == i + 1 || (i == 0 && j == n - 1);
                if (!adjacent)
                {
                    if (SegmentsIntersect(a, b, c, d))
                    {
                        return false;
                    }
                }
                else if (Cross(a, b, c) == 0 && Cross(a, b, d) == 0 && OverlapLength(a, b, c, d))
                {
                    return false; // 相邻边共线折返
                }
            }
        }

        return true;
    }

    /// <summary>点在多边形内或边界上（整数精确：边上判定 + 射线奇偶）。多边形可为凸或简单多边形，也可退化。</summary>
    internal static bool InsideOrOn(ReadOnlySpan<Point2> poly, Point2 p) =>
        InsideOrOn(poly, p, 0, 0, Int256.Zero, Int256.One);

    /// <summary>
    /// 有理点 P = a + (num/den)·(rx, ry)（den &gt; 0）在多边形内或边界上。对边 A→B 记 e = B − A，
    /// u = den·(P − A) = den·(a − A) + num·r（整数），叉积 e × u 与 den·(e × (P − A)) 同号。
    /// </summary>
    private static bool InsideOrOn(ReadOnlySpan<Point2> poly, Point2 a, Int128 rx, Int128 ry, Int256 num, Int256 den)
    {
        bool inside = false;
        for (int i = 0, j = poly.Length - 1; i < poly.Length; j = i++)
        {
            Point2 pa = poly[j];
            Point2 pb = poly[i];
            Int128 ex = (Int128)pb.X - pa.X;
            Int128 ey = (Int128)pb.Y - pa.Y;
            Int256 ux = Int256.Multiply(den, (Int128)a.X - pa.X) + Int256.Multiply(num, rx);
            Int256 uy = Int256.Multiply(den, (Int128)a.Y - pa.Y) + Int256.Multiply(num, ry);
            int cross = (Int256.Multiply(uy, ex) - Int256.Multiply(ux, ey)).Sign;

            // P − B 的分量乘以 den：u − den·e。
            Int256 vx = ux - Int256.Multiply(den, ex);
            Int256 vy = uy - Int256.Multiply(den, ey);
            if (cross == 0 && ux.Sign * vx.Sign <= 0 && uy.Sign * vy.Sign <= 0)
            {
                return true;
            }

            // (A.y > P.y) != (B.y > P.y)
            if ((uy.Sign < 0) != (vy.Sign < 0))
            {
                // P 在交点左侧 ⇔ cross 与 (B.y − A.y) 同号（原式 lhs &lt; rhs ⇔ cross &gt; 0，按 ey 的符号调整方向）。
                if (ey > 0 ? cross > 0 : cross < 0)
                {
                    inside = !inside;
                }
            }
        }

        return inside;
    }

    private static bool Contained(ReadOnlySpan<Point2> hull, ReadOnlySpan<Point2> bed)
    {
        foreach (Point2 p in hull)
        {
            if (!InsideOrOn(bed, p))
            {
                return false;
            }
        }

        int edges = hull.Length == 1 ? 0 : (hull.Length == 2 ? 1 : hull.Length);
        for (int i = 0; i < edges; i++)
        {
            if (!EdgeInside(hull[i], hull[(i + 1) % hull.Length], bed))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// 线段 a→c 全部在闭床内：按与床边界的交点参数切分，逐个子段中点判定。前置条件：a、c 与床都在允许域内
    /// （调用方已确认 a、c 在闭床内，床在域内），位宽见类型说明。
    /// </summary>
    private static bool EdgeInside(Point2 a, Point2 c, ReadOnlySpan<Point2> bed)
    {
        if (a == c)
        {
            return true;
        }

        if (!InDomain(a) || !InDomain(c))
        {
            throw new InvalidOperationException("hull edge outside the coordinate domain after the vertex test");
        }

        var events = new List<Rational> { new(0, 1), new(1, 1) };
        Int128 rx = c.X - a.X, ry = c.Y - a.Y;
        for (int i = 0; i < bed.Length; i++)
        {
            Point2 p = bed[i];
            Point2 q = bed[(i + 1) % bed.Length];
            Int128 sx = q.X - p.X, sy = q.Y - p.Y;
            Int128 apx = p.X - a.X, apy = p.Y - a.Y;
            Int128 den = (rx * sy) - (ry * sx);
            if (den != 0)
            {
                Int128 tNum = (apx * sy) - (apy * sx);
                Int128 uNum = (apx * ry) - (apy * rx);
                if (den < 0)
                {
                    den = -den;
                    tNum = -tNum;
                    uNum = -uNum;
                }

                if (tNum >= 0 && tNum <= den && uNum >= 0 && uNum <= den)
                {
                    events.Add(new Rational(tNum, den));
                }
            }
            else if ((apx * ry) - (apy * rx) == 0)
            {
                // 共线：床边两端在 a→c 上的参数（落在 [0, 1] 内者）。
                Int128 rr = (rx * rx) + (ry * ry);
                AddIfOnSegment(events, (apx * rx) + (apy * ry), rr);
                AddIfOnSegment(events, (((Int128)q.X - a.X) * rx) + (((Int128)q.Y - a.Y) * ry), rr);
            }
        }

        Rational[] sorted = [.. events];
        StableSort.Sort(sorted, Comparer<Rational>.Create(static (x, y) => Int256.CompareProducts(x.Num, y.Den, y.Num, x.Den)));
        for (int i = 0; i + 1 < sorted.Length; i++)
        {
            Rational t0 = sorted[i];
            Rational t1 = sorted[i + 1];
            if (Int256.CompareProducts(t0.Num, t1.Den, t1.Num, t0.Den) == 0)
            {
                continue; // 两事件重合
            }

            // 中点参数 = (n0·d1 + n1·d0) / (2·d0·d1)
            Int256 num = Int256.Multiply(t0.Num, t1.Den) + Int256.Multiply(t1.Num, t0.Den);
            Int256 mid = Int256.Multiply(t0.Den, 2 * t1.Den);
            if (!InsideOrOn(bed, a, rx, ry, num, mid))
            {
                return false;
            }
        }

        return true;
    }

    private static void AddIfOnSegment(List<Rational> events, Int128 num, Int128 den)
    {
        if (num >= 0 && num <= den)
        {
            events.Add(new Rational(num, den));
        }
    }

    private static bool Intersects(ReadOnlySpan<Point2> hull, ReadOnlySpan<Point2> bed)
    {
        foreach (Point2 p in hull)
        {
            if (InsideOrOn(bed, p))
            {
                return true;
            }
        }

        foreach (Point2 p in bed)
        {
            if (InsideOrOn(hull, p))
            {
                return true;
            }
        }

        int hullEdges = hull.Length == 1 ? 0 : (hull.Length == 2 ? 1 : hull.Length);
        for (int i = 0; i < hullEdges; i++)
        {
            Point2 a = hull[i];
            Point2 b = hull[(i + 1) % hull.Length];
            for (int j = 0; j < bed.Length; j++)
            {
                if (SegmentsIntersect(a, b, bed[j], bed[(j + 1) % bed.Length]))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>闭线段 ab 与 cd 相交（含端点接触与共线重叠）。</summary>
    internal static bool SegmentsIntersect(Point2 a, Point2 b, Point2 c, Point2 d)
    {
        int d1 = Cross(c, d, a);
        int d2 = Cross(c, d, b);
        int d3 = Cross(a, b, c);
        int d4 = Cross(a, b, d);
        if (d1 * d2 < 0 && d3 * d4 < 0)
        {
            return true;
        }

        return (d1 == 0 && OnSegment(c, d, a)) || (d2 == 0 && OnSegment(c, d, b))
            || (d3 == 0 && OnSegment(a, b, c)) || (d4 == 0 && OnSegment(a, b, d));
    }

    /// <summary>sign((a − o) × (b − o))；任意 long 坐标精确（差 &lt; 2^64，积用 Int256）。</summary>
    private static int Cross(Point2 o, Point2 a, Point2 b) =>
        Int256.CompareProducts((Int128)a.X - o.X, (Int128)b.Y - o.Y, (Int128)a.Y - o.Y, (Int128)b.X - o.X);

    internal static bool InDomain(Point2 p) => CoordinateDomain.Contains(p.X) && CoordinateDomain.Contains(p.Y);

    private static bool OnSegment(Point2 a, Point2 b, Point2 p) =>
        Math.Min(a.X, b.X) <= p.X && p.X <= Math.Max(a.X, b.X) && Math.Min(a.Y, b.Y) <= p.Y && p.Y <= Math.Max(a.Y, b.Y);

    /// <summary>两条共线线段的重叠长度大于 0（相邻边折返）。</summary>
    private static bool OverlapLength(Point2 a, Point2 b, Point2 c, Point2 d)
    {
        bool useX = a.X != b.X;
        long a0 = useX ? Math.Min(a.X, b.X) : Math.Min(a.Y, b.Y);
        long a1 = useX ? Math.Max(a.X, b.X) : Math.Max(a.Y, b.Y);
        long c0 = useX ? Math.Min(c.X, d.X) : Math.Min(c.Y, d.Y);
        long c1 = useX ? Math.Max(c.X, d.X) : Math.Max(c.Y, d.Y);
        return Math.Min(a1, c1) > Math.Max(a0, c0);
    }

    /// <summary>参数 t = Num/Den，0 ≤ Num ≤ Den &lt; 2^65（域内）。</summary>
    private readonly record struct Rational(Int128 Num, Int128 Den);
}
