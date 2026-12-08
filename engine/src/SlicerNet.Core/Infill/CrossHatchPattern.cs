using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Paths;

namespace SlicerNet.Core.Infill;

/// <summary>
/// crosshatch 稀疏填充，照原版行为〔Lix 3bd21e04 `Fill/FillCrossHatch.cpp`〕：线距 g = ⌊s / (ρ / n)⌋，ρ &lt; 0.999 时 g ← ⌊1.08·g⌋；
/// 沿 z 每周期 P = 0.4·g + r·g 交替重复层（直线）与过渡层（锯齿折线由直线渐变到转 90° 后的直线），方向每两个周期翻转一次；
/// 区域按 −α（<c>infill_direction</c>，单精度）绕实例锚点 P_I 旋转，包围盒左下角向下对齐到 4g 格，生成后平移到该角，再多线复制、裁剪、
/// 去掉短于 0.8·s 的段，按原版 connect_infill 连接（<see cref="BoundaryConnect"/>），转回。圆角照原版在平移后、多线复制前施加（<see cref="CornerSmoother"/>）。
/// 坐标取整照原版：点构造与旋转都四舍五入（远离 0）。
/// </summary>
internal static class CrossHatchPattern
{
    private const double AngleEpsilon = 1e-4;

    /// <summary>
    /// 一个连通块的 crosshatch 路径。<paramref name="rings"/> 为该块的裁剪区 C = A ⊖ s/2（外环与孔，已简化）；<paramref name="spacingNm"/> 为稀疏线距 s；
    /// <paramref name="density"/> 为密度（0–1）；<paramref name="zNm"/> 为层顶高度；<paramref name="angleDeg"/> 为 <c>infill_direction</c>；<paramref name="lines"/> 为多线数。
    /// 返回连接后的开放折线（每条 ≥ 2 点）。
    /// </summary>
    internal static List<Point2[]> Generate(
        IReadOnlyList<Point2[]> rings, long spacingNm, double density, long zNm, double angleDeg, Point2 anchor, long anchorNm, long anchorMaxNm, int lines, CancellationToken ct,
        double smoothFactor = 0, double smoothTolerance = 0)
    {
        lines = Math.Max(1, lines);
        var result = new List<Point2[]>();
        if (rings.Count == 0 || !(density > 0) || spacingNm <= 0)
        {
            return result;
        }

        // 原版角度为单精度（FillBase::angle 为 float）。
        double angle = (float)(angleDeg * Math.PI / 180.0);
        bool rotate = Math.Abs(angle) >= AngleEpsilon;
        double cosNeg = Math.Cos(-angle), sinNeg = Math.Sin(-angle);
        var local = new List<Point2[]>(rings.Count);
        long minX = long.MaxValue, minY = long.MaxValue, maxX = long.MinValue, maxY = long.MinValue;
        foreach (Point2[] r in rings)
        {
            var q = new Point2[r.Length];
            for (int i = 0; i < r.Length; i++)
            {
                var d = new Point2(r[i].X - anchor.X, r[i].Y - anchor.Y);
                q[i] = rotate ? Rotate(d, cosNeg, sinNeg) : d;
                minX = Math.Min(minX, q[i].X);
                minY = Math.Min(minY, q[i].Y);
                maxX = Math.Max(maxX, q[i].X);
                maxY = Math.Max(maxY, q[i].Y);
            }

            local.Add(q);
        }

        double densityAdjusted = density / lines;
        long g = (long)(spacingNm / densityAdjusted);
        if (density < 0.999)
        {
            g = (long)(g * 1.08);
        }

        if (g <= 0)
        {
            return result;
        }

        // 包围盒并入对齐到 4g 格的左下角（原版 bb.merge(align_to_grid(bb.min, 4g))）。
        long ox = Math.Min(minX, AlignToGrid(minX, 4 * g));
        long oy = Math.Min(minY, AlignToGrid(minY, 4 * g));
        double width = maxX - ox, height = maxY - oy;
        double repeatRatio = density < 0.3 ? Math.Clamp(1.0 - Math.Exp(-5 * density), 0.2, 1.0) : 1.0;

        List<Point2[]> pattern = Layer(zNm, repeatRatio, g, width, height);
        for (int k = 0; k < pattern.Count; k++)
        {
            Point2[] pl = pattern[k];
            for (int i = 0; i < pl.Length; i++)
            {
                pl[i] = new Point2(pl[i].X + ox, pl[i].Y + oy);
            }
        }

        // 过渡层的圆角（重复层为直线，不动）〔Lix 3bd21e04 `Fill/FillCrossHatch.cpp`〕。
        CornerSmoother.SmoothPolylines(pattern, smoothFactor, smoothTolerance);
        pattern = MultilineFill.Apply(pattern, lines, spacingNm, ct);
        PolylineSet clipped = RegionOps.ClipPolylines(PolylineInput.FromLines(pattern), RingInput.FromRings(local), FillRule.NonZero, ClipKeep.Inside, new RegionOptions());
        var kept = new List<Point2[]>(clipped.Count);
        double minLength = 0.8 * spacingNm;
        for (int i = 0; i < clipped.Count; i++)
        {
            Point2[] l = clipped[i].ToArray();
            if (l.Length >= 2 && Length(l) >= minLength)
            {
                kept.Add(l);
            }
        }

        if (kept.Count == 0)
        {
            return result;
        }

        // 原版 chain_or_connect_infill：锚长上限 < 0.05 mm（dont_connect）时只串接不连接；否则锚长先截到上限再连接〔Lix Fill.cpp、FillBase.cpp〕。
        IEnumerable<Point2[]> connected = anchorMaxNm < 50_000
            ? ShortestPath.ChainPolylines(kept)
            : BoundaryConnect.Connect(kept, local, spacingNm, Math.Min(anchorNm, anchorMaxNm), anchorMaxNm, lines);
        double cosPos = Math.Cos(angle), sinPos = Math.Sin(angle);
        foreach (Point2[] l in connected)
        {
            var back = new Point2[l.Length];
            for (int i = 0; i < l.Length; i++)
            {
                Point2 p = rotate ? Rotate(l[i], cosPos, sinPos) : l[i];
                back[i] = new Point2(p.X + anchor.X, p.Y + anchor.Y);
            }

            result.Add(back);
        }

        return result;
    }

    /// <summary>
    /// 按层顶 z 选层（原版 <c>generate_infill_layers</c>）：重复层出直线，过渡层出锯齿折线；前半程正向、后半程反向（进度各加 0.1 的重叠）。
    /// 坐标相对对齐后的包围盒左下角。
    /// </summary>
    internal static List<Point2[]> Layer(long zNm, double repeatRatio, long g, double width, double height)
    {
        double transSize = g * 0.4;
        double repeatSize = g * repeatRatio;
        double z = zNm + (repeatSize / 2) + transSize; // 相位：加强起始几层、减轻翘曲
        double period = transSize + repeatSize;
        double remains = z - (Math.Floor(z / period) * period);
        double transZ = remains - repeatSize; // 重复层在前

        int phase = (int)((z % (period * 2)) - (period - 1)); // 原版取整（向零截断）
        int direction = phase <= 0 ? -1 : 1;
        if (transZ < 0)
        {
            return RepeatLines(direction, g, width, height);
        }

        double progress = (transZ % transSize) / transSize;
        return progress < 0.5
            ? TransformLines((progress + 0.1) * 2, direction, g, width, height)
            : TransformLines((1.1 - progress) * 2, -direction, g, width, height);
    }

    /// <summary>重复层（原版 <c>generate_repeat_pattern</c>）：间距 g 的平行直线，y = g·i（i = 0 … ⌊高/g⌋），竖向时交换 x、y。</summary>
    private static List<Point2[]> RepeatLines(int direction, long g, double inWidth, double inHeight)
    {
        (double width, double height) = direction < 0 ? (inHeight, inWidth) : (inWidth, inHeight);
        int count = (int)((height / g) + 1);
        var result = new List<Point2[]>(Math.Max(0, count));
        for (int i = 0; i < count; i++)
        {
            Point2 a = P(0, (double)g * i), b = P(width, (double)g * i);
            result.Add(direction < 0 ? [Swap(a), Swap(b)] : [a, b]);
        }

        return result;
    }

    /// <summary>过渡层（原版 <c>generate_transform_pattern</c>）：周期 G = 2g 的锯齿，每周期四点，o = 进度·G/8；奇行 y = G·i，偶行同一折线平移 (−G/2, (i + ½)·G)；竖向时交换 x、y。</summary>
    private static List<Point2[]> TransformLines(double progress, int direction, long g, double inWidth, double inHeight)
    {
        double grid = 2.0 * g;
        double offset = progress * 1.0 / 8.0 * grid;
        Point2[] cycle =
        [
            P((0.25 * grid) - offset, offset),
            P((0.25 * grid) + offset, offset),
            P((0.75 * grid) - offset, -offset),
            P((0.75 * grid) + offset, -offset),
        ];

        (double width, double height) = direction < 0 ? (inHeight, inWidth) : (inWidth, inHeight);
        int cycles = (int)((width / grid) + 2);
        var odd = new Point2[Math.Max(0, cycles) * cycle.Length];
        for (int i = 0; i < cycles; i++)
        {
            Point2 t = P(i * grid, 0.0);
            for (int k = 0; k < cycle.Length; k++)
            {
                odd[(i * cycle.Length) + k] = new Point2(cycle[k].X + t.X, cycle[k].Y + t.Y);
            }
        }

        int rows = (int)((height / grid) + 2);
        var result = new List<Point2[]>(2 * Math.Max(0, rows));
        for (int i = 0; i < rows; i++)
        {
            result.Add(Translate(odd, P(0.0, grid * i)));
        }

        for (int i = 0; i < rows; i++)
        {
            result.Add(Translate(odd, P(-0.5 * grid, (i + 0.5) * grid)));
        }

        if (direction < 0)
        {
            foreach (Point2[] pl in result)
            {
                for (int k = 0; k < pl.Length; k++)
                {
                    pl[k] = Swap(pl[k]);
                }
            }
        }

        return result;
    }

    private static Point2[] Translate(Point2[] src, Point2 t)
    {
        var dst = new Point2[src.Length];
        for (int k = 0; k < src.Length; k++)
        {
            dst[k] = new Point2(src[k].X + t.X, src[k].Y + t.Y);
        }

        return dst;
    }

    private static Point2 Swap(Point2 p) => new(p.Y, p.X);

    /// <summary>原版 <c>Point(double, double)</c>：四舍五入（远离 0）。</summary>
    private static Point2 P(double x, double y) => new(RoundAway(x), RoundAway(y));

    /// <summary>原版 <c>MultiPoint::rotate</c>（绕原点）：四舍五入（远离 0）。</summary>
    private static Point2 Rotate(Point2 p, double c, double s)
    {
        double x = p.X, y = p.Y;
        return new Point2(RoundAway((c * x) - (s * y)), RoundAway((c * y) + (s * x)));
    }

    private static long RoundAway(double v) => v >= 0 ? (long)Math.Floor(v + 0.5) : -(long)Math.Floor(-v + 0.5);

    private static long AlignToGrid(long coord, long spacing) =>
        spacing <= 0 ? coord : coord < 0 ? ((coord - spacing + 1) / spacing) * spacing : (coord / spacing) * spacing;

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
}
