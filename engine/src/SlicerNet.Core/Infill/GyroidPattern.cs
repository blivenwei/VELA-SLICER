using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Infill;

/// <summary>
/// Gyroid 稀疏填充的波线，照原版行为〔Lix 3bd21e04 `Fill/FillGyroid.cpp`、`FillGyroid.hpp`（`CorrectionAngle` = −45°、`DensityAdjust` =
/// 2.44、`PatternTolerance` = 0.2 mm）〕。
/// 坐标先平移到实例锚点 P_I，区域按 −(α − 45°) 旋转后生成、裁剪、连接，再转回。差异：binary64，竖向段判定的临界差 &lt; 10⁻¹² 时按竖向段。
/// </summary>
internal static class GyroidPattern
{
    private const double DensityAdjust = 2.44;
    private const double PatternToleranceMm = 0.2;

    /// <summary>
    /// 一个稀疏区域的 gyroid 路径。<paramref name="rings"/> 为裁剪区 C = A ⊖ s/2（已简化）；<paramref name="spacingNm"/> 为稀疏线距 s；
    /// <paramref name="density"/> 为密度（0–1）；<paramref name="zNm"/> 为层顶高度；<paramref name="angleDeg"/> 为 <c>infill_direction</c>。
    /// 返回连接后的开放折线（每条 ≥ 2 点）。
    /// </summary>
    internal static List<Point2[]> Generate(IReadOnlyList<Point2[]> rings, long spacingNm, double density, long zNm, double angleDeg, Point2 anchor, long anchorNm, long anchorMaxNm)
        => Generate(rings, spacingNm, density, zNm, angleDeg, anchor, anchorNm, anchorMaxNm, 1, false, 0, CancellationToken.None);

    /// <summary>
    /// 同上，另带多线数 <paramref name="lines"/>（<c>fill_multiline</c>，n ≥ 1）与 <paramref name="optimized"/>（<c>gyroid_optimized</c>）
    /// 〔Lix `Fill/FillGyroid.cpp`〕：ρ′ = 2.44·ρ/n（波距与相位原点随之放大 n 倍），包围盒外扩 n·s；<paramref name="optimized"/> 时改用
    /// <see cref="GyroidOptimized"/> 的等值线（<paramref name="layerHeightNm"/> 为层厚 h）；生成后按 <see cref="MultilineFill"/> 偏移复制，再裁剪、去短段、连接
    /// （n &gt; 1 时弧长 &lt; n·s 的边界连接跳过，见 <see cref="BoundaryConnect"/>）。
    /// </summary>
    internal static List<Point2[]> Generate(
        IReadOnlyList<Point2[]> rings, long spacingNm, double density, long zNm, double angleDeg, Point2 anchor, long anchorNm, long anchorMaxNm,
        int lines, bool optimized, long layerHeightNm, CancellationToken ct)
    {
        lines = Math.Max(1, lines);
        var result = new List<Point2[]>();
        if (rings.Count == 0 || !(density > 0) || spacingNm <= 0)
        {
            return result;
        }

        double rot = (angleDeg - 45.0) * Math.PI / 180.0;
        bool rotate = Math.Abs(rot) >= 1e-4;

        // 平移到 P_I，并按 −α′ 旋转。
        var local = new List<Point2[]>(rings.Count);
        foreach (Point2[] r in rings)
        {
            var q = new Point2[r.Length];
            for (int i = 0; i < r.Length; i++)
            {
                q[i] = Transform(r[i], anchor, rotate ? -rot : 0, toLocal: true);
            }

            local.Add(q);
        }

        double s = spacingNm / 1e6; // mm
        double densityAdjusted = density * DensityAdjust / lines;
        double scaleFactor = spacingNm / densityAdjusted; // nm 每图案单位
        long distance = (long)(spacingNm / densityAdjusted);
        double tolerance = Math.Min(s / 2, PatternToleranceMm) / (scaleFactor / 1e6);

        long minX = long.MaxValue, minY = long.MaxValue, maxX = long.MinValue, maxY = long.MinValue;
        foreach (Point2[] r in local)
        {
            foreach (Point2 p in r)
            {
                minX = Math.Min(minX, p.X);
                minY = Math.Min(minY, p.Y);
                maxX = Math.Max(maxX, p.X);
                maxY = Math.Max(maxY, p.Y);
            }
        }

        long period = (long)(2 * Math.PI * distance);
        long shift = 10 * spacingNm;
        var origin = new Point2(AlignToGrid(minX, period) - shift, AlignToGrid(minY, period) - shift);
        long margin = lines * spacingNm; // 原版 bb.offset(s·n)：波线两端与多线偏移环都落在轮廓之外
        minX -= margin;
        minY -= margin;
        maxX += margin;
        maxY += margin;

        List<Point2[]> waves = optimized
            ? GyroidOptimized.Waves(minX, minY, maxX, maxY, spacingNm, density, lines, zNm, layerHeightNm, ct)
            : Waves(zNm, scaleFactor, tolerance, minX, minY, maxX, maxY, origin);
        waves = MultilineFill.Apply(waves, lines, spacingNm, ct);
        PolylineSet clipped = RegionOps.ClipPolylines(PolylineInput.FromLines(waves), RingInput.FromRings(local), FillRule.NonZero, ClipKeep.Inside, new RegionOptions());
        var clippedLines = new List<Point2[]>(clipped.Count);
        double minLength = 0.8 * spacingNm;
        for (int i = 0; i < clipped.Count; i++)
        {
            Point2[] l = clipped[i].ToArray();
            if (l.Length >= 2 && Length(l) >= minLength)
            {
                clippedLines.Add(l);
            }
        }

        if (clippedLines.Count == 0)
        {
            return result;
        }

        foreach (Point2[] l in BoundaryConnect.Connect(clippedLines, local, spacingNm, anchorNm, anchorMaxNm, lines))
        {
            var back = new Point2[l.Length];
            for (int i = 0; i < l.Length; i++)
            {
                back[i] = Transform(l[i], anchor, rotate ? rot : 0, toLocal: false);
            }

            result.Add(back);
        }

        return result;
    }

    /// <summary>原版 <c>make_gyroid_waves</c>（坐标为相对 P_I 的旋转后坐标，nm）。</summary>
    private static List<Point2[]> Waves(long zNm, double scaleFactor, double tolerance, long minX, long minY, long maxX, long maxY, Point2 origin)
    {
        double z = zNm / scaleFactor;
        double zSin = Math.Sin(z), zCos = Math.Cos(z);
        double diff = Math.Abs(zSin) - Math.Abs(zCos);
        bool vertical = diff <= 0 || Math.Abs(diff) < 1e-12; // D-G1
        double loX = (minX - origin.X) / scaleFactor, loY = (minY - origin.Y) / scaleFactor;
        double hiX = (maxX - origin.X) / scaleFactor, hiY = (maxY - origin.Y) / scaleFactor;
        double lowerBound = 0;
        bool flip = true;
        if (vertical)
        {
            flip = false;
            lowerBound = -Math.PI;
            (loX, loY) = (loY, loX);
            (hiX, hiY) = (hiY, hiX);
        }

        List<(double X, double Y)> odd = OnePeriod(zCos, zSin, vertical, flip, tolerance);
        List<(double X, double Y)> even = OnePeriod(zCos, zSin, vertical, !flip, tolerance);
        double fMin = double.MaxValue, fMax = double.MinValue;
        foreach (List<(double X, double Y)> per in (List<(double X, double Y)>[])[odd, even])
        {
            foreach ((double _, double y) in per)
            {
                fMin = Math.Min(fMin, y);
                fMax = Math.Max(fMax, y);
            }
        }

        var result = new List<Point2[]>();
        for (int i = (int)Math.Ceiling((loY - fMax - lowerBound) / Math.PI); lowerBound + (i * Math.PI) + fMin <= hiY; i++)
        {
            Point2[] wave = MakeWave(i % 2 == 0 ? odd : even, loX, hiX, lowerBound + (i * Math.PI), scaleFactor, vertical);
            for (int k = 0; k < wave.Length; k++)
            {
                wave[k] = new Point2(wave[k].X + origin.X, wave[k].Y + origin.Y);
            }

            result.Add(wave);
        }

        return result;
    }

    /// <summary>原版 <c>make_wave</c>：重复单周期，坐标向零截断到 nm（原版 cast&lt;coord_t&gt;）。</summary>
    private static Point2[] MakeWave(List<(double X, double Y)> onePeriod, double xMin, double xMax, double offset, double scaleFactor, bool vertical)
    {
        double period = onePeriod[^1].X;
        int n = onePeriod.Count - 1;
        double x0 = Math.Floor(xMin / period) * period;
        int i = 0;
        while (i + 1 < n && x0 + onePeriod[i + 1].X <= xMin)
        {
            i++;
        }

        var pts = new List<Point2>();
        while (true)
        {
            double px = x0 + onePeriod[i].X, py = onePeriod[i].Y + offset;
            bool last = px >= xMax;
            if (vertical)
            {
                (px, py) = (py, px);
            }

            pts.Add(new Point2((long)(px * scaleFactor), (long)(py * scaleFactor)));
            if (last)
            {
                break;
            }

            if (++i == n)
            {
                i = 0;
                x0 += period;
            }
        }

        return [.. pts];
    }

    /// <summary>原版 <c>make_one_period</c>：先取 0、π/2、π、3π/2、2π，逐轮二分插入叉积超阈值的中点，直到不再插入。</summary>
    private static List<(double X, double Y)> OnePeriod(double zCos, double zSin, bool vertical, bool flip, double tolerance)
    {
        var pts = new List<(double X, double Y)>();
        const double Dx = Math.PI / 2;
        const double Limit = 2 * Math.PI;
        for (double x = 0; x < Limit - 1e-4; x += Dx)
        {
            pts.Add((x, F(x, zSin, zCos, vertical, flip)));
        }

        pts.Add((Limit, F(Limit, zSin, zCos, vertical, flip)));
        double tol2 = tolerance * tolerance;
        while (true)
        {
            int size = pts.Count;
            for (int i = 1; i < size; i++)
            {
                (double lx, double ly) = pts[i - 1];
                (double rx, double ry) = pts[i];
                double x = lx + ((rx - lx) / 2);
                double y = F(x, zSin, zCos, vertical, flip);
                double cross = ((x - lx) * (y - ry)) - ((y - ly) * (x - rx));
                if (Math.Abs(cross) > tol2)
                {
                    pts.Add((x, y));
                }
            }

            if (size == pts.Count)
            {
                break;
            }

            StableSort.Sort(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(pts), Comparer<(double X, double Y)>.Create((a, b) => a.X.CompareTo(b.X)));
        }

        return pts;
    }

    private static double F(double x, double zSin, double zCos, bool vertical, bool flip)
    {
        if (vertical)
        {
            double phase = (zCos < 0 ? Math.PI : 0) + Math.PI;
            double a = Math.Sin(x + phase);
            double b = -zCos;
            double res = zSin * Math.Cos(x + phase + (flip ? Math.PI : 0));
            double r = Math.Sqrt((a * a) + (b * b));
            return Math.Asin(a / r) + Math.Asin(res / r) + Math.PI;
        }
        else
        {
            double phase = zSin < 0 ? Math.PI : 0;
            double a = Math.Cos(x + phase);
            double b = -zSin;
            double res = zCos * Math.Sin(x + phase + (flip ? 0 : Math.PI));
            double r = Math.Sqrt((a * a) + (b * b));
            return Math.Asin(a / r) + Math.Asin(res / r) + (0.5 * Math.PI);
        }
    }

    private static long AlignToGrid(long coord, long spacing) =>
        spacing <= 0 ? coord : coord < 0 ? ((coord - spacing + 1) / spacing) * spacing : (coord / spacing) * spacing;

    private static Point2 Transform(Point2 p, Point2 anchor, double angle, bool toLocal)
    {
        if (toLocal)
        {
            double x = p.X - anchor.X, y = p.Y - anchor.Y;
            if (angle == 0)
            {
                return new Point2((long)x, (long)y);
            }

            double c = Math.Cos(angle), sn = Math.Sin(angle);
            return new Point2(Round((x * c) - (y * sn)), Round((x * sn) + (y * c)));
        }
        else
        {
            double x = p.X, y = p.Y;
            if (angle != 0)
            {
                double c = Math.Cos(angle), sn = Math.Sin(angle);
                (x, y) = ((x * c) - (y * sn), (x * sn) + (y * c));
            }

            return new Point2(Round(x) + anchor.X, Round(y) + anchor.Y);
        }
    }

    private static double Length(Point2[] l)
    {
        double sum = 0;
        for (int i = 1; i < l.Length; i++)
        {
            double dx = l[i].X - (double)l[i - 1].X, dy = l[i].Y - (double)l[i - 1].Y;
            sum += Math.Sqrt((dx * dx) + (dy * dy));
        }

        return sum;
    }

    private static long Round(double v) => (long)Math.Floor(v + 0.5);
}
