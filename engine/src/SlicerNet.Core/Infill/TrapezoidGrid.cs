using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Infill;

/// <summary>
/// 稀疏 grid 且 <c>fill_multiline</c> = n &gt; 1 的梯形不交叉格，照原版行为〔照 Lix FillRectilinear.cpp、FillBase.cpp _infill_direction、Point.hpp align_to_grid〕：
/// 每个连通块先平移到实例锚点 P_I，再绕 P_I 转 −β（β = fl32(fl32(α) + fl32(π/2)) + π/4，按原版单精度累加），坐标按 C 的 round 取整；
/// 按整数生成行：d₁ = n·s，周期 P = trunc(2√2·d₁/ρ)（ρ 为单精度密度分数），d₂ = trunc(P/2 − d₁)；每行一条折线，每个周期 5 点
/// (x, d₁/2)、(x + d₁/2, d₁/2)、(x + d₁/2 + d₂, d₁/2 + d₂)、(x + d₁/2 + d₂ + d₁, d₁/2 + d₂)、(x + P − d₁/2, d₁/2)，x 取 P 的整数倍；
/// 行距 P/2，行号为奇数的行上下翻转，行原点 y₀ = −⌈R/P⌉·P（R = trunc(√2·max(W/2, H/2))，W、H 为物体包围盒宽高）；奇数层把点转置；
/// 圆角（<c>sparse_infill_smooth_factor</c>）照原版在裁剪前逐行施加（<see cref="CornerSmoother"/>）；
/// 裁剪到 A ⊕ (d₁/2)（miter，斜接限 3），按 <see cref="MultilineFill"/> 偏移复制，闭合环的起点转到行方向最小的第一个点；
/// 裁剪到 C = A ⊖ (s/2)（miter；为空时用 A），删去长度 &lt; 0.8·s 的段，按原版 connect_infill 沿 C 连接（弧长 &lt; n·s 的连接跳过），<c>infill_anchor_max</c> &lt; 0.05 mm 时不连接；
/// 转回 +β、平移回原坐标。不做奇数层整体反向（原版只对单线 grid 反向）。
/// </summary>
internal static class TrapezoidGrid
{
    private const double AngleEpsilon = 1e-4;

    /// <summary>
    /// 一个连通块（<paramref name="area"/> 只含一个多边形）的路径（局部系生成、转回原坐标后的开放折线）。
    /// <paramref name="sf"/> 为稀疏线距 s；<paramref name="anchor"/> 为 P_I；<paramref name="extendedHalfNm"/> 为 R（见类注释）。
    /// </summary>
    internal static List<Point2[]> Component(InfillGeometry geo, PolygonSet area, in InfillParameters p, Point2 anchor, long sf, long extendedHalfNm)
    {
        var result = new List<Point2[]>();
        int n = p.Multiline;
        if (n <= 1 || sf <= 0 || area.Count == 0)
        {
            return result;
        }

        CancellationToken ct = geo.Cancellation;

        // 周期与梯形尺寸（原版整数口径：截断）。
        long d1 = checked(n * sf);
        float rho = (float)(0.01 * (double)(float)p.DensityPercent);
        if (!(rho > 0))
        {
            return result;
        }

        double periodD = (2.0 * d1 / rho) * Math.Sqrt(2.0);
        if (!(periodD >= 2) || periodD > long.MaxValue / 4)
        {
            return result;
        }

        long period = (long)periodD;
        long d2 = (long)((0.5 * period) - d1);
        long half = d1 / 2;
        long rowSpacing = period / 2;
        if (d2 < 0 || rowSpacing <= 0)
        {
            return result;
        }

        // 转角 β（原版单精度累加后再加 π/4，双精度）。
        float alpha = (float)(Math.PI * p.SparseAngleDeg / 180.0);
        float first = alpha + (float)(Math.PI / 2.0);
        double beta = first + (Math.PI / 4.0);
        bool rotate = Math.Abs(beta) >= AngleEpsilon;

        // 局部系：减 P_I，转 −β。
        List<Point2[]> worldRings = InfillGeometry.Rings(area);
        var localRings = new List<Point2[]>(worldRings.Count);
        foreach (Point2[] r in worldRings)
        {
            var q = new Point2[r.Length];
            for (int i = 0; i < r.Length; i++)
            {
                q[i] = ToLocal(r[i], anchor, rotate ? -beta : 0);
            }

            localRings.Add(q);
        }

        bool odd = p.LayerIndex % 2 == 1;
        List<Point2[]> rows = Rows(localRings[0], period, rowSpacing, half, d1, d2, extendedHalfNm, odd);

        // 梯形的圆角〔照 Lix FillRectilinear.cpp〕：裁剪前逐行圆角，系数 0 时不动。
        CornerSmoother.SmoothPolylines(rows, p.SmoothFactor, CornerSmoother.ScaledResolution(p.ResolutionNm));

        // 中心线裁剪到 A ⊕ (d₁/2)。
        List<Point2[]> centre = geo.ClipLinesInside(rows, geo.OffsetRingsMiter(localRings, half));
        if (centre.Count == 0)
        {
            return result;
        }

        List<Point2[]> all = MultilineFill.Apply(centre, n, sf, ct);
        for (int k = 0; k < all.Count; k++)
        {
            Point2[] pl = all[k];
            if (pl.Length > 3 && pl[0] == pl[^1])
            {
                all[k] = StartAtRowMin(pl, odd);
            }
        }

        // C = A ⊖ (s/2)（miter），为空时用 A。
        List<Point2[]> rings = InfillGenerator.SimplifiedRings(geo.OffsetRingsMiter(localRings, -(long)Numerics.Rounding.HalfUp(sf, 2)), p.ResolutionNm, ct);
        if (rings.Count == 0)
        {
            rings = InfillGeometry.Rings(geo.UnionRings(localRings)); // 回落到原区域时不简化（原版按原区域裁剪）
        }

        if (rings.Count == 0 || all.Count == 0)
        {
            return result;
        }

        PolylineSet clipped = RegionOps.ClipPolylines(PolylineInput.FromLines(all), RingInput.FromRings(rings), FillRule.NonZero, ClipKeep.Inside, new RegionOptions { CancellationToken = ct });
        var lines = new List<Point2[]>(clipped.Count);
        double minLength = 0.8 * sf;
        for (int i = 0; i < clipped.Count; i++)
        {
            Point2[] l = clipped[i].ToArray();
            if (l.Length >= 2 && Length(l) >= minLength)
            {
                lines.Add(l);
            }
        }

        if (lines.Count == 0)
        {
            return result;
        }

        List<Point2[]> connected = p.AnchorMaxNm < 50_000
            ? lines // 原版 dont_connect：不连接
            : BoundaryConnect.Connect(lines, rings, sf, p.SparseAnchorNm, p.AnchorMaxNm, n);
        foreach (Point2[] l in connected)
        {
            var back = new Point2[l.Length];
            for (int i = 0; i < l.Length; i++)
            {
                back[i] = ToWorld(l[i], anchor, rotate ? beta : 0);
            }

            result.Add(back);
        }

        return result;
    }

    /// <summary>
    /// 原版 <c>extended_object_bounding_box</c> 的半边长 R = trunc(√2·max(W/2, H/2))（W/2、H/2 向零截断），W、H 为物体包围盒宽高（nm）。
    /// </summary>
    internal static long ExtendedHalf(long widthNm, long heightNm)
    {
        long m = Math.Max(Math.Max(widthNm, 0) / 2, Math.Max(heightNm, 0) / 2);
        return (long)(m * Math.Sqrt(2.0));
    }

    /// <summary>
    /// 局部系（相对 P_I、已转 −β）中覆盖 <paramref name="contour"/> 的行（原版的覆盖范围：外环包围盒外扩 P，x 两侧各多一个周期，行两侧各多一行）。
    /// </summary>
    private static List<Point2[]> Rows(Point2[] contour, long period, long rowSpacing, long half, long d1, long d2, long extendedHalf, bool odd)
    {
        long minX = long.MaxValue, minY = long.MaxValue, maxX = long.MinValue, maxY = long.MinValue;
        foreach (Point2 q in contour)
        {
            // 奇数层：覆盖范围按转置后的坐标取（原版 cover 转置）。
            long x = odd ? q.Y : q.X;
            long y = odd ? q.X : q.Y;
            minX = Math.Min(minX, x);
            minY = Math.Min(minY, y);
            maxX = Math.Max(maxX, x);
            maxY = Math.Max(maxY, y);
        }

        minX -= period;
        minY -= period;
        maxX += period;
        maxY += period;

        // 行原点：align_to_grid(−R, P) = −⌈R/P⌉·P（R ≤ 0 时为 0）；x 方向的原点是 P 的整数倍，故 x 只与 P 有关。
        long y0 = extendedHalf > 0 ? -(long)Exact.CeilDiv(extendedHalf, period) * period : 0;
        long firstX = ((long)Exact.FloorDiv(minX, period) - 1) * period;
        long lastX = ((long)Exact.CeilDiv(maxX, period) + 1) * period;
        long firstRow = (long)Exact.FloorDiv(minY - y0, rowSpacing) - 1;
        long lastRow = (long)Exact.CeilDiv(maxY - y0, rowSpacing) + 1;

        var normal = new List<Point2>();
        for (long x = firstX; x < lastX; x += period)
        {
            normal.Add(new Point2(x, half));
            normal.Add(new Point2(x + half, half));
            normal.Add(new Point2(x + half + d2, half + d2));
            normal.Add(new Point2(x + half + d2 + d1, half + d2));
            normal.Add(new Point2(x + period - half, half));
        }

        var rows = new List<Point2[]>((int)Math.Max(0, lastRow - firstRow + 1));
        for (long row = firstRow; row <= lastRow; row++)
        {
            bool flip = row % 2 != 0;
            long y = y0 + (row * rowSpacing);
            var pl = new Point2[normal.Count];
            for (int i = 0; i < normal.Count; i++)
            {
                long u = normal[i].X;
                long v = (flip ? rowSpacing - normal[i].Y : normal[i].Y) + y;
                pl[i] = odd ? new Point2(v, u) : new Point2(u, v);
            }

            rows.Add(pl);
        }

        return rows;
    }

    private static Point2[] StartAtRowMin(Point2[] closed, bool odd)
    {
        int m = closed.Length - 1;
        int best = 0;
        for (int i = 1; i < m; i++)
        {
            long a = odd ? closed[i].Y : closed[i].X;
            long b = odd ? closed[best].Y : closed[best].X;
            if (a < b)
            {
                best = i;
            }
        }

        if (best == 0)
        {
            return closed;
        }

        var r = new Point2[closed.Length];
        for (int i = 0; i < m; i++)
        {
            r[i] = closed[(best + i) % m];
        }

        r[m] = r[0];
        return r;
    }

    private static Point2 ToLocal(Point2 p, Point2 anchor, double angle)
    {
        long x = p.X - anchor.X, y = p.Y - anchor.Y;
        if (angle == 0)
        {
            return new Point2(x, y);
        }

        double s = Math.Sin(angle), c = Math.Cos(angle);
        return new Point2(RoundC((c * x) - (s * y)), RoundC((c * y) + (s * x)));
    }

    private static Point2 ToWorld(Point2 p, Point2 anchor, double angle)
    {
        if (angle == 0)
        {
            return new Point2(p.X + anchor.X, p.Y + anchor.Y);
        }

        double s = Math.Sin(angle), c = Math.Cos(angle);
        return new Point2(RoundC((c * p.X) - (s * p.Y)) + anchor.X, RoundC((c * p.Y) + (s * p.X)) + anchor.Y);
    }

    /// <summary>C 的 round：四舍五入，半数远离零。</summary>
    private static long RoundC(double v)
    {
        double t = Math.Truncate(v);
        if (Math.Abs(v - t) >= 0.5)
        {
            t += Math.Sign(v);
        }

        return (long)t;
    }

    private static double Length(Point2[] l)
    {
        double sum = 0;
        for (int i = 1; i < l.Length; i++)
        {
            double dx = l[i].X - l[i - 1].X, dy = l[i].Y - l[i - 1].Y;
            sum += Math.Sqrt((dx * dx) + (dy * dy));
        }

        return sum;
    }
}
