using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.ToolChange;

internal enum TowerWallType
{
    Rectangle = 0,
    Rib = 1,
    Cone = 2,
}

internal readonly record struct TowerOutlineSettings(TowerWallType WallType, long RibWidthNm, long ExtraRibLengthNm, bool Fillet, double ConeAngleDeg = 0);

/// <summary>塔外形生成器。纯函数：输入塔主体矩形 R 的边长、墙型参数、塔高与本层层顶，输出局部坐标（R 左下角为原点）中的逆时针外环。顶点在 binary64 中求出，每个坐标一次 HalfUp 取整到 nm。</summary>
internal static class TowerOutline
{
    private const int FilletSegments = 20;
    private const double FilletMaxNm = 2_000_000;
    private static readonly double Cos30 = Math.Sqrt(3.0) / 2.0;

    internal static double MinDepthMm(double heightMm)
    {
        ReadOnlySpan<double> h = [5, 100, 250, 350];
        ReadOnlySpan<double> d = [5, 20, 40, 60];
        if (heightMm <= h[0])
        {
            return d[0];
        }

        for (int i = 1; i < h.Length; i++)
        {
            if (heightMm <= h[i])
            {
                return d[i - 1] + ((d[i] - d[i - 1]) * (heightMm - h[i - 1]) / (h[i] - h[i - 1]));
            }
        }

        return d[^1];
    }

    internal static double RibExtensionBase(long wONm, long dONm, long extraRibNm, long heightNm)
    {
        double d = Math.Sqrt(((double)wONm * wONm) + ((double)dONm * dONm));
        double dMin = MinDepthMm(heightNm / 1e6) * 1e6;
        double ls = dONm < dMin ? Math.Sqrt(2.0) * dMin : 0.0;
        double lRib = Math.Max(d, Math.Max(d, ls) + extraRibNm);
        return (lRib - d) / 2.0;
    }

    /// <summary>
    /// 本层外形（逆时针外环，起点为 y 最小、再 x 最小的顶点）。<paramref name="zNm"/> 为本层层顶，<paramref name="heightNm"/> 为塔高 H；
    /// e(z) = e_0·(H − z) ÷ H。矩形墙型返回 R。
    /// </summary>
    public static Point2[] Build(long wONm, long dONm, in TowerOutlineSettings s, long heightNm, long zNm) =>
        Build(wONm, dONm, s, heightNm, zNm, 0, dONm);

    /// <summary>
    /// 逐层外形：肋的对角线、d、L_rib 与 e(z) 按全塔 R 求，矩形部分取本层 R_j〔Lix：肋按全塔宽深，矩形按本层深〕。
    /// <para><paramref name="ribDepthNm"/> &gt; 0（官方 2.4.1 生成器）：肋与锥按该深的全塔 R 求，本层矩形可高出它；缺省 0 时同 <paramref name="dONm"/>。</para>
    /// </summary>
    public static Point2[] Build(long wONm, long dONm, in TowerOutlineSettings s, long heightNm, long zNm, long rectY0Nm, long rectDepthNm, long ribDepthNm = 0)
    {
        if (wONm <= 0 || dONm <= 0 || heightNm <= 0 || rectDepthNm <= 0 || rectY0Nm < 0 || rectY0Nm + rectDepthNm > dONm)
        {
            throw new ArgumentOutOfRangeException(nameof(wONm), "tower body and height must be positive and the layer rectangle inside the tower");
        }

        if (ribDepthNm > 0)
        {
            dONm = ribDepthNm;
        }

        Point2[] r = [new(0, rectY0Nm), new(wONm, rectY0Nm), new(wONm, rectY0Nm + rectDepthNm), new(0, rectY0Nm + rectDepthNm)];
        if (s.WallType == TowerWallType.Rectangle)
        {
            return r;
        }

        if (s.WallType == TowerWallType.Cone)
        {
            return Cone(wONm, dONm, s.ConeAngleDeg, heightNm, zNm, r);
        }

        double rw = Math.Min(s.RibWidthNm, Math.Min(wONm, dONm) / 2.0);
        double e0 = RibExtensionBase(wONm, dONm, s.ExtraRibLengthNm, heightNm);
        double e = e0 * Math.Max(0, heightNm - zNm) / heightNm;
        Point2[] rib1 = Strip(0, 0, wONm, dONm, rw, e);
        Point2[] rib2 = Strip(wONm, 0, 0, dONm, rw, e);
        Point2[] shape = UnionOuter([r, rib1, rib2]);
        if (s.Fillet)
        {
            shape = UnionOuter([Fillet(shape), r]);
        }

        return Canonical(shape);
    }

    /// <summary>稳定锥底半径 R 与 X 向压缩比〔Lix WipeTower2.cpp `get_wipe_tower_cone_base`〕：R = tan(α/2)·H；W′ = 0.66·W 等。长度 nm。</summary>
    internal static (double RadiusNm, double Scale) ConeBase(double wNm, double hNm, double dNm, double angleDeg)
    {
        double radius = Math.Tan(angleDeg / 2.0 * Math.PI / 180.0) * hNm;
        double fake = 0.66 * wNm;
        double diag = Math.Sqrt((fake / 2.0 * (fake / 2.0)) + (dNm / 2.0 * (dNm / 2.0)));
        double scale = 1.0;
        if (radius > diag)
        {
            double sin = 0.5 * dNm / diag, tan = dNm / fake, t = (radius - diag) * sin;
            scale = ((fake / 2.0) + (t / tan) + (t * tan)) / (fake / 2.0);
        }

        return (radius, scale);
    }

    /// <summary>锥形墙本层外形〔Lix `generate_support_cone_wall`〕：r = tan(α/2)·(H − z)；次序：右上角 → 上弧 → 左上角 → 左下角 → 下弧 → 右下角，逆时针；不求并、不规范起点（原版直接用这一点列）。</summary>
    private static Point2[] Cone(long wONm, long dONm, double angleDeg, long heightNm, long zNm, Point2[] rect)
    {
        (_, double scale) = ConeBase(wONm, heightNm, dONm, angleDeg);
        double r = Math.Tan(angleDeg / 2.0 * Math.PI / 180.0) * (heightNm - zNm);
        Point2 ld = rect[0], rd = rect[1], ru = rect[2], lu = rect[3];
        double cx = (lu.X + rd.X) / 2.0, cy = (lu.Y + rd.Y) / 2.0;
        double w = lu.Y - ld.Y;
        var arc = new List<(double X, double Y)>();
        double a0 = Math.Asin(0.5 * w / r);
        if (!double.IsNaN(a0) && r > (0.5 * w) + 10_000)
        {
            double step = (Math.PI - (2 * a0)) / 40.0;
            for (double a = a0; a < Math.PI - a0 + 0.001; a += step)
            {
                arc.Add((cx + (r * Math.Cos(a) / scale), cy + (r * Math.Sin(a))));
            }
        }

        var pts = new List<Point2>((2 * arc.Count) + 4) { ru };
        foreach ((double x, double y) in arc)
        {
            pts.Add(P(x, y));
        }

        pts.Add(lu);
        pts.Add(ld);
        for (int i = arc.Count - 1; i >= 0; i--)
        {
            pts.Add(P(arc[i].X, (2 * cy) - arc[i].Y));
        }

        pts.Add(rd);
        return [.. pts];
    }

    /// <summary>以 (x0, y0)–(x1, y1) 为中线、宽 w、两端各延长 e 的矩形条带（逆时针）。</summary>
    private static Point2[] Strip(double x0, double y0, double x1, double y1, double w, double e)
    {
        double dx = x1 - x0, dy = y1 - y0;
        double len = Math.Sqrt((dx * dx) + (dy * dy));
        double ux = dx / len, uy = dy / len;
        double nx = -uy * (w / 2.0), ny = ux * (w / 2.0);
        double sx = x0 - (ux * e), sy = y0 - (uy * e);
        double ex = x1 + (ux * e), ey = y1 + (uy * e);
        Point2[] p = [P(sx - nx, sy - ny), P(ex - nx, ey - ny), P(ex + nx, ey + ny), P(sx + nx, sy + ny)];
        return SignedArea(p) < 0 ? [p[0], p[3], p[2], p[1]] : p;
    }

    /// <summary>圆角：相邻两边方向夹角 θ 满足 |cos θ| &lt; cos 30° 的转角，在两边上距转角 t = min(2 mm, 较短邻边 ÷ 2.1) 处取切点，换成与两边相切的圆弧（20 段折线）。</summary>
    private static Point2[] Fillet(Point2[] ring)
    {
        int n = ring.Length;
        var outPts = new List<Point2>(n * (FilletSegments + 1));
        for (int i = 0; i < n; i++)
        {
            Point2 p = ring[(i + n - 1) % n], v = ring[i], q = ring[(i + 1) % n];
            double ax = v.X - p.X, ay = v.Y - p.Y, bx = q.X - v.X, by = q.Y - v.Y;
            double la = Math.Sqrt((ax * ax) + (ay * ay)), lb = Math.Sqrt((bx * bx) + (by * by));
            if (la == 0 || lb == 0)
            {
                continue;
            }

            double d1x = ax / la, d1y = ay / la, d2x = bx / lb, d2y = by / lb;
            double cos = (d1x * d2x) + (d1y * d2y);
            if (Math.Abs(cos) >= Cos30)
            {
                outPts.Add(v);
                continue;
            }

            double t = Math.Min(FilletMaxNm, Math.Min(la, lb) / 2.1);
            double phi = Math.Acos(Math.Clamp(cos, -1.0, 1.0));       // 转角（方向变化量）
            double radius = t / Math.Tan(phi / 2.0);
            double cross = (d1x * d2y) - (d1y * d2x);
            double side = cross > 0 ? 1.0 : -1.0;                     // 左转：圆心在 d1 左侧
            double tax = v.X - (d1x * t), tay = v.Y - (d1y * t);
            double cx = tax + (-d1y * side * radius), cy = tay + (d1x * side * radius);
            double a0 = Math.Atan2(tay - cy, tax - cx);
            for (int k = 0; k <= FilletSegments; k++)
            {
                double a = a0 + (side * phi * k / FilletSegments);
                outPts.Add(P(cx + (radius * Math.Cos(a)), cy + (radius * Math.Sin(a))));
            }
        }

        return [.. outPts];
    }

    private static Point2[] UnionOuter(IReadOnlyList<Point2[]> rings)
    {
        PolygonSet u = RegionOps.Union(RingInput.FromRings(rings), FillRule.NonZero, new RegionOptions());
        if (u.Count != 1 || u[0].HoleCount != 0)
        {
            throw new InvalidOperationException("tower outline must be a single polygon without holes");
        }

        return u[0].Outer.ToArray();
    }

    /// <summary>逆时针，起点为 y 最小、再 x 最小的顶点（只用于规范字节）。</summary>
    private static Point2[] Canonical(Point2[] ring)
    {
        Point2[] r = SignedArea(ring) < 0 ? [.. ring.AsEnumerableReversed()] : ring;
        int best = 0;
        for (int i = 1; i < r.Length; i++)
        {
            if (r[i].Y < r[best].Y || (r[i].Y == r[best].Y && r[i].X < r[best].X))
            {
                best = i;
            }
        }

        var o = new Point2[r.Length];
        for (int i = 0; i < r.Length; i++)
        {
            o[i] = r[(best + i) % r.Length];
        }

        return o;
    }

    private static IEnumerable<Point2> AsEnumerableReversed(this Point2[] a)
    {
        for (int i = a.Length - 1; i >= 0; i--)
        {
            yield return a[i];
        }
    }

    private static double SignedArea(ReadOnlySpan<Point2> p)
    {
        double s = 0;
        for (int i = 0; i < p.Length; i++)
        {
            Point2 a = p[i], b = p[(i + 1) % p.Length];
            s += ((double)a.X * b.Y) - ((double)b.X * a.Y);
        }

        return s / 2.0;
    }

    private static Point2 P(double x, double y) => new(Round(x), Round(y));

    private static long Round(double v) => (long)Math.Floor(v + 0.5);

    /// <summary>外环的包围盒。</summary>
    public static RectNm Bounds(ReadOnlySpan<Point2> ring)
    {
        long x0 = long.MaxValue, y0 = long.MaxValue, x1 = long.MinValue, y1 = long.MinValue;
        foreach (Point2 p in ring)
        {
            x0 = Math.Min(x0, p.X);
            y0 = Math.Min(y0, p.Y);
            x1 = Math.Max(x1, p.X);
            y1 = Math.Max(y1, p.Y);
        }

        return new RectNm(x0, y0, x1, y1);
    }
}
