using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Infill;

/// <summary>
/// `gyroid_optimized` = 1 的 gyroid 线，照原版行为〔Lix 3bd21e04 `Fill/FillGyroid.cpp`、`MarchingSquares.hpp`、`MultiPoint.cpp`（Douglas–Peucker）〕：
/// 在旋转后的局部坐标（相对 P_I，nm）中对隐式曲面 F = sin(f·x)cos(f·y) + sin(f·y)cos(f_z·z) + sin(f_z·z)cos(f·x) 取 F = 0 的等值线：
/// f = 2π / P，P = 2π·s / max(0.001, 2.44·ρ/n)（mm），f_z = ω·f，ρ′ = 2.44·ρ/n。
/// 采样：像素 4 µm，网格点每 100 像素一个；F &gt; 0 记"内"，行优先扫描逐格成环（环绕"内"点逆时针，二义格按进入方向选出口），
/// 环点在格边上按像素二分到首个 F ≥ 0 的像素（右、上两侧外移一像素）；首尾相接后按 0.04 mm 做 Douglas–Peucker。
/// 标量场按 binary32 计算（与原版同；数学库末位可能不同）。
/// </summary>
internal static class GyroidOptimized
{
    private const double DensityAdjust = 2.44;

    /// <summary>像素边长（nm）：原版 <c>scaled(0.004f)</c>，单精度相除后截断。</summary>
    internal static readonly long PixelNm = (long)(0.004f / (float)1e-6);

    private static readonly long Window = (long)Math.Floor((0.40f / 0.004f) + 0.5);

    private static readonly long CellNm = (long)(0.40f / (float)1e-6);

    private const double SimplifyToleranceNm = 0.04 / 1e-6;

    // 出边方向位：左 1、下 2、右 4、上 8（与格的四角 a 左上、b 左下、c 右下、d 右上对应）。
    private const byte Left = 1;
    private const byte Down = 2;
    private const byte Right = 4;
    private const byte Up = 8;

    /// <summary>
    /// 覆盖包围盒 [minX, maxX] × [minY, maxY]（已按 n·s 外扩；局部坐标 nm）的等值线，闭合折线（首尾相同）。
    /// <paramref name="spacingNm"/> 为 s，<paramref name="density"/> 为 ρ（0–1），<paramref name="lines"/> 为 n，<paramref name="zNm"/> 为层顶，
    /// <paramref name="layerHeightNm"/> 为层厚 h（≤ 0 时取 s）。
    /// </summary>
    internal static List<Point2[]> Waves(long minX, long minY, long maxX, long maxY, long spacingNm, double density, int lines, long zNm, long layerHeightNm, CancellationToken ct)
    {
        double s = spacingNm * 1e-6;
        double densityAdjusted = Math.Max(0.0, density * DensityAdjust / lines);
        double lh = layerHeightNm > 0 ? layerHeightNm * 1e-6 : s;
        double omega = Omega(densityAdjusted, s * lines, lh);
        float densityFactor = Math.Max(0.001f, (float)(density * DensityAdjust / lines));
        float period = (float)(2.0 * Math.PI) * (float)s / densityFactor;

        // 外扩一格，左下角向下对齐到格（原版 bb.offset(cell)、bb.merge(align_to_grid(bb.min, cell))）。
        minX -= CellNm;
        minY -= CellNm;
        maxX += CellNm;
        maxY += CellNm;
        minX = Math.Min(minX, AlignDown(minX, CellNm));
        minY = Math.Min(minY, AlignDown(minY, CellNm));

        var field = new Field(minX, minY, zNm * 1e-6, period, (float)omega);
        return Polylines(field, minX, minY, (maxY - minY) / PixelNm, (maxX - minX) / PixelNm, ct);
    }

    /// <summary>
    /// 原版 <c>get_polylines</c> / <c>get_gyroid_polylines</c>〔Lix `Fill/FillTpmsFK.cpp`、`Fill/FillGyroid.cpp`〕：对 <paramref
    /// name="rows"/> × <paramref name="cols"/>
    /// 像素的标量场成环，环点换回坐标（像素 × 4 µm + 原点），首尾相接，按 0.04 mm 做 Douglas–Peucker 简化。gyroid 与 tpmsfk 共用。
    /// </summary>
    internal static List<Point2[]> Polylines<TField>(TField field, long originX, long originY, long rows, long cols, CancellationToken ct)
        where TField : struct, IScalarField
    {
        var result = new List<Point2[]>();
        if (rows <= 0 || cols <= 0)
        {
            return result;
        }

        foreach (List<(long R, long C)> ring in Contours(field, rows, cols, ct))
        {
            var pts = new Point2[ring.Count + 1];
            for (int i = 0; i < ring.Count; i++)
            {
                pts[i] = new Point2((ring[i].C * PixelNm) + originX, (ring[i].R * PixelNm) + originY);
            }

            pts[^1] = pts[0];
            result.Add(DouglasPeucker(pts, SimplifyToleranceNm));
        }

        return result;
    }

    /// <summary>ω（原版 <c>compute_omega_factor</c>）：低密度时纵向压缩，[1, 2]。</summary>
    private static double Omega(double densityAdjusted, double lineSpacingMm, double layerHeightMm)
    {
        double ratio = lineSpacingMm > 0 ? layerHeightMm / lineSpacingMm : 0.5;
        double correction = 1.0 / Math.Sqrt(1.0 + ratio);
        double raw = Math.Sqrt(1.0 / Math.Max(densityAdjusted, 0.1)) * correction;
        return Math.Clamp(raw, 1.0, 2.0);
    }

    private static long AlignDown(long coord, long step) =>
        coord < 0 ? ((coord - step + 1) / step) * step : (coord / step) * step;

    /// <summary>标量场（binary32），像素 (r, c) 的中心取左下角 (c·px + x₀, r·px + y₀)。</summary>
    private readonly struct Field(long originX, long originY, double zMm, float period, float omega) : IScalarField
    {
        private readonly float _f = (float)(2.0 * Math.PI) / Math.Max(period, 1e-3f);
        private readonly float _fz = omega * ((float)(2.0 * Math.PI) / Math.Max(period, 1e-3f));

        public float At(long r, long c)
        {
            double x = ((c * PixelNm) + originX) * 1e-6;
            double y = ((r * PixelNm) + originY) * 1e-6;
            float a = _f * (float)x;
            float b = _f * (float)y;
            float cz = _fz * (float)zMm;
            return (MathF.Sin(a) * MathF.Cos(b)) + (MathF.Sin(b) * MathF.Cos(cz)) + (MathF.Sin(cz) * MathF.Cos(a));
        }
    }

    /// <summary>行优先扫描成环；环点为像素坐标。</summary>
    private static List<List<(long R, long C)>> Contours<TField>(TField field, long rows, long cols, CancellationToken ct)
        where TField : struct, IScalarField
    {
        // 网格多一圈空边：网格点 (g_r, g_c) 对应像素 ((g_r − 1)·W, (g_c − 1)·W)，落在像素范围外的点恒为"外"。
        long gridRows = 2 + (rows / Window);
        long gridCols = 2 + (cols / Window);
        long count = checked(gridRows * gridCols);
        var inside = new bool[count];
        for (long gr = 0; gr < gridRows; gr++)
        {
            ct.ThrowIfCancellationRequested();
            long pr = (gr - 1) * Window;
            for (long gc = 0; gc < gridCols; gc++)
            {
                long pc = (gc - 1) * Window;
                inside[(gr * gridCols) + gc] = pr >= 0 && pr < rows && pc >= 0 && pc < cols && field.At(pr, pc) > 0f;
            }
        }

        bool Tag(long gr, long gc) => gr < gridRows && gc < gridCols && inside[(gr * gridCols) + gc];

        // 每格的出边：左 = ¬a ∧ b，下 = ¬b ∧ c，右 = ¬c ∧ d，上 = ¬d ∧ a（环绕"内"点逆时针）。
        var dirs = new byte[count];
        for (long gr = 0; gr < gridRows; gr++)
        {
            for (long gc = 0; gc < gridCols; gc++)
            {
                bool a = Tag(gr, gc), b = Tag(gr + 1, gc), c = Tag(gr + 1, gc + 1), d = Tag(gr, gc + 1);
                int m = 0;
                if (!a && b)
                {
                    m |= Left;
                }

                if (!b && c)
                {
                    m |= Down;
                }

                if (!c && d)
                {
                    m |= Right;
                }

                if (!d && a)
                {
                    m |= Up;
                }

                dirs[(gr * gridCols) + gc] = (byte)m;
            }
        }

        var rings = new List<List<(long R, long C)>>();
        long start = 0;
        while (true)
        {
            while (start < count && dirs[start] == 0)
            {
                start++;
            }

            if (start >= count)
            {
                break;
            }

            ct.ThrowIfCancellationRequested();
            var ring = new List<(long Cell, byte Dir)>();
            long idx = start;
            byte next = NextDir(dirs[idx], 0);
            do
            {
                if (next == 0)
                {
                    break; // 不应出现（原版断言）；防止死循环
                }

                ring.Add((idx, next));
                dirs[idx] = (byte)(dirs[idx] & ~next);
                idx = next switch
                {
                    Left => idx - 1,
                    Down => idx + gridCols,
                    Right => idx + 1,
                    _ => idx - gridCols,
                };
                if (idx < 0 || idx >= count)
                {
                    break; // 空边保证不出界；防御
                }

                next = NextDir(dirs[idx], next);
            }
            while (idx != start);

            if (ring.Count > 1)
            {
                var pts = new List<(long R, long C)>(ring.Count);
                foreach ((long cell, byte dir) in ring)
                {
                    pts.Add(Interpolate(in field, rows, cols, cell / gridCols, cell % gridCols, dir));
                }

                rings.Add(pts);
            }
        }

        return rings;
    }

    /// <summary>二义格按进入方向选出口：左右并存时自上而来出左、否则出右；上下并存时自右而来出上、否则出下。<paramref name="prev"/> = 0 为新环起点。</summary>
    private static byte NextDir(byte d, byte prev) => d switch
    {
        Left | Right => prev == Up ? Left : Right,
        Up | Down => prev == Right ? Up : Down,
        _ => d,
    };

    /// <summary>
    /// 出边上的环点：沿该边从"外"角走向"内"角，在像素上二分到首个 F ≥ 0 的像素（起点夹到 [0, 像素数 − 1]、终点夹到 [0, 像素数]）；
    /// 沿上行（右边）或左行（上边）二分时结果外移一像素。
    /// </summary>
    private static (long R, long C) Interpolate<TField>(in TField field, long rows, long cols, long gr, long gc, byte exit)
        where TField : struct, IScalarField
    {
        long r0 = (gr - 1) * Window, c0 = (gc - 1) * Window; // 格左上角 a
        (long fr, long fc, int dr, int dc, long tr, long tc) = exit switch
        {
            Left => (r0, c0, 1, 0, r0 + Window, c0),                    // a → b，向下
            Down => (r0 + Window, c0, 0, 1, r0 + Window, c0 + Window),  // b → c，向右
            Right => (r0 + Window, c0 + Window, -1, 0, r0, c0 + Window), // c → d，向上
            _ => (r0, c0 + Window, 0, -1, r0, c0),                      // d → a，向左
        };
        tr += dr; // 终点为边的另一角再走一步（开区间）
        tc += dc;
        fr = Math.Clamp(fr, 0, rows - 1);
        fc = Math.Clamp(fc, 0, cols - 1);
        tr = Math.Clamp(tr, 0, rows);
        tc = Math.Clamp(tc, 0, cols);
        long n = dr != 0 ? (tr - fr) * dr : (tc - fc) * dc;
        long r = fr, c = fc;
        while (n > 0)
        {
            long half = n / 2;
            long mr = r + (half * dr), mc = c + (half * dc);
            if (field.At(mr, mc) < 0f)
            {
                r = mr + dr;
                c = mc + dc;
                n -= half + 1;
            }
            else
            {
                n = half;
            }
        }

        if (dr < 0)
        {
            r += 1;
        }
        else if (dc < 0)
        {
            c += 1;
        }

        return (r, c);
    }

    /// <summary>Douglas–Peucker（端点保留，点到线段距离平方 ≤ 容差平方即删去中间点）。</summary>
    internal static Point2[] DouglasPeucker(Point2[] pts, double tolerance)
    {
        if (pts.Length <= 2)
        {
            return pts;
        }

        double tol2 = tolerance * tolerance;
        var keep = new bool[pts.Length];
        keep[0] = true;
        keep[^1] = true;
        var stack = new Stack<(int A, int B)>();
        stack.Push((0, pts.Length - 1));
        while (stack.Count > 0)
        {
            (int a, int b) = stack.Pop();
            double max = 0;
            int far = a;
            for (int i = a + 1; i < b; i++)
            {
                double d = SegDist2(pts[i], pts[a], pts[b]);
                if (d > max)
                {
                    max = d;
                    far = i;
                }
            }

            if (max > tol2)
            {
                keep[far] = true;
                stack.Push((far, b));
                stack.Push((a, far));
            }
        }

        var result = new List<Point2>();
        for (int i = 0; i < pts.Length; i++)
        {
            if (keep[i])
            {
                result.Add(pts[i]);
            }
        }

        return [.. result];
    }

    private static double SegDist2(Point2 p, Point2 a, Point2 b)
    {
        double vx = b.X - (double)a.X, vy = b.Y - (double)a.Y;
        double px = p.X - (double)a.X, py = p.Y - (double)a.Y;
        double l2 = (vx * vx) + (vy * vy);
        if (l2 == 0)
        {
            return (px * px) + (py * py);
        }

        double t = ((px * vx) + (py * vy)) / l2;
        if (t < 0)
        {
            return (px * px) + (py * py);
        }

        if (t > 1)
        {
            double qx = p.X - (double)b.X, qy = p.Y - (double)b.Y;
            return (qx * qx) + (qy * qy);
        }

        double ex = (t * vx) - px, ey = (t * vy) - py;
        return (ex * ex) + (ey * ey);
    }
}

/// <summary>行进方块的标量场：像素 (r, c) 处的值（单精度，&gt; 0 为"内"）。</summary>
internal interface IScalarField
{
    public float At(long r, long c);
}
