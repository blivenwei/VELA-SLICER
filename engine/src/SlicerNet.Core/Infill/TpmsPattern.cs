using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.SegmentVoronoi;
using SlicerNet.Core.Paths;

namespace SlicerNet.Core.Infill;

/// <summary>
/// 三周期极小曲面稀疏填充 <c>tpmsd</c>（Schwarz D）与 <c>tpmsfk</c>（Fischer–Koch S），照原版逐句翻译
/// 〔照 Lix FillTpmsD.cpp / .hpp（CorrectionAngle = −45°、DensityAdjust = 2.1、PatternTolerance = 0.1 mm）、FillTpmsFK.cpp、MarchingSquares.hpp〕：
/// 两者都逐连通块（C = A ⊖ s/2 的每个 ExPolygon），填充角 float(α + (−45°·2π/360))（α 为单精度 <c>infill_direction</c> 弧度，不逐层交替），
/// |角| ≥ 10⁻⁴ 时区域绕 P_I 转 −角，生成、多线复制、裁剪、去掉短于 0.8·s 的段、连接后转回。
/// tpmsd：sin x sin y sin z − cos x cos y cos z = 0 化为 a·cos(x − y) − b·cos(x + y) = 0（a = sin z − cos z，b = sin z + cos z），u = x − y、v = x + y，
/// 一周期按 acos 求、中点误差超过容差即二分插入，沿 u 重复、沿 v 每 2π 出正负两根；按 chain_or_connect（锚长上限 &lt; 0.05 mm 只串接）。
/// tpmsfk：标量场 cos 2x sin y cos z + cos 2y sin z cos x + cos 2z sin x cos y（单精度，周期 T = 4.18·s·n / min(0.9, ρ)），
/// 包围盒外扩 (n + 1)·s，用 gyroid_optimized 的行进方块（<see cref="GyroidOptimized"/>）取等值线；恒按 connect_infill 连接。
/// </summary>
internal static class TpmsPattern
{
    private const double ScalingFactor = 0.000001;
    private const double AngleEpsilon = 1e-4;
    private const float CorrectionAngle = -45f;
    private const double DensityAdjustD = 2.1;
    private const double PatternToleranceD = 0.1;
    private const double Pi = 3.141592653589793238;

    /// <summary>
    /// 一个连通块的 tpmsd / tpmsfk 路径。<paramref name="rings"/> 为该块的裁剪区 C = A ⊖ s/2（外环在前，已简化）；<paramref name="spacingMm"/> 为原版线距 s（mm）；
    /// <paramref name="spacingNm"/> 为多线与连接用线距；<paramref name="density"/> 为单精度密度（0–1）；<paramref name="zMm"/> 为层顶高度（mm）；
    /// <paramref name="angleDeg"/> 为 <c>infill_direction</c>。返回连接后的开放折线（每条 ≥ 2 点）。
    /// </summary>
    internal static List<Point2[]> Generate(
        bool fk, IReadOnlyList<Point2[]> rings, double spacingMm, long spacingNm, float density, double zMm, double angleDeg, Point2 anchor, long anchorNm, long anchorMaxNm,
        int lines, CancellationToken ct)
    {
        lines = Math.Max(1, lines);
        var result = new List<Point2[]>();
        if (rings.Count == 0 || !(density > 0) || !(spacingMm > 0))
        {
            return result;
        }

        // infill_angle = float(this->angle + (CorrectionAngle·2·M_PI) / 360.)：this->angle 为单精度，CorrectionAngle·2 在 float 中求。
        float baseAngle = (float)(angleDeg * Math.PI / 180.0);
        float infillAngle = (float)(baseAngle + ((CorrectionAngle * 2) * Math.PI / 360.0));
        bool rotate = Math.Abs(infillAngle) >= AngleEpsilon;
        double cosNeg = Math.Cos(-infillAngle), sinNeg = Math.Sin(-infillAngle);
        var local = new List<Point2[]>(rings.Count);
        foreach (Point2[] r in rings)
        {
            var q = new Point2[r.Length];
            for (int i = 0; i < r.Length; i++)
            {
                var d = new Point2(r[i].X - anchor.X, r[i].Y - anchor.Y);
                q[i] = rotate ? Rotate(d, cosNeg, sinNeg) : d;
            }

            local.Add(q);
        }

        // 包围盒只取外环（原版 expolygon.contour.bounding_box()）。
        (long minX, long minY, long maxX, long maxY) = LixFillFrame.Box(local[0]);
        List<Point2[]> polylines = fk
            ? FkLines(minX, minY, maxX, maxY, spacingMm, density, zMm, lines, ct)
            : DLines(minX, minY, maxX, maxY, spacingMm, density, zMm, lines);
        if (polylines.Count == 0)
        {
            return result;
        }

        polylines = MultilineFill.Apply(polylines, lines, spacingNm, ct);
        PolylineSet clipped = RegionOps.ClipPolylines(PolylineInput.FromLines(polylines), RingInput.FromRings(local), FillRule.NonZero, ClipKeep.Inside, new RegionOptions());
        var kept = new List<Point2[]>(clipped.Count);
        double minLength = 0.8 * spacingMm / ScalingFactor; // 原版 scale_(0.8 * this->spacing)
        for (int i = 0; i < clipped.Count; i++)
        {
            Point2[] l = clipped[i].ToArray();
            if (l.Length >= 2 && !(Length(l) < minLength))
            {
                kept.Add(l);
            }
        }

        if (kept.Count == 0)
        {
            return result;
        }

        // tpmsd：dont_connect（锚长上限 < 0.05 mm）时 chain_polylines，否则 connect_infill；
        // tpmsfk：恒 connect_infill（原版注释：内部"孤岛"多，不宜 chain）。锚长同其他图案先截到上限。
        IEnumerable<Point2[]> connected = !fk && anchorMaxNm < 50_000
            ? ShortestPath.ChainPolylines(kept)
            : BoundaryConnect.Connect(kept, local, spacingNm, Math.Min(anchorNm, anchorMaxNm), anchorMaxNm, lines);
        double cosPos = Math.Cos(infillAngle), sinPos = Math.Sin(infillAngle);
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

    /// <summary>tpmsd 的波线（已平移到对齐后的包围盒左下角）。</summary>
    private static List<Point2[]> DLines(long minX, long minY, long maxX, long maxY, double spacingMm, float density, double zMm, int lines)
    {
        // density_adjusted = max(0., params.density · DensityAdjust / params.multiline)；distance = coord_t(scale_(spacing) / density_adjusted)。
        double densityAdjusted = Math.Max(0.0, density * DensityAdjustD / lines);
        long distance = (long)((spacingMm / ScalingFactor) / densityAdjusted);
        if (distance <= 0)
        {
            return [];
        }

        // bb.merge(align_to_grid(bb.min, Point(2π·distance, 2π·distance)))：Point(double, double) 四舍五入。
        long grid = MedialAxisGeometry.RoundHalfAway(2 * Math.PI * distance);
        if (grid > 0)
        {
            minX = Math.Min(minX, LixFillFrame.AlignToGrid(minX, grid, 0));
            minY = Math.Min(minY, LixFillFrame.AlignToGrid(minY, grid, 0));
        }

        // width / height = ceil(bb.size() / distance) + 1：coord_t 整除后再 ceil。
        double width = ((maxX - minX) / distance) + 1.0;
        double height = ((maxY - minY) / distance) + 1.0;
        List<Point2[]> polylines = MakeWaves(zMm / ScalingFactor, densityAdjusted, spacingMm, width, height);
        foreach (Point2[] pl in polylines)
        {
            for (int i = 0; i < pl.Length; i++)
            {
                pl[i] = new Point2(pl[i].X + minX, pl[i].Y + minY);
            }
        }

        return polylines;
    }

    /// <summary>原版 make_waves，运算次序照原版。</summary>
    private static List<Point2[]> MakeWaves(double gridZ, double densityAdjusted, double lineSpacing, double width, double height)
    {
        double scaleFactor = (lineSpacing / ScalingFactor) / densityAdjusted;
        double tolerance = Math.Min(lineSpacing / 2, PatternToleranceD) / (scaleFactor * ScalingFactor);
        double z = gridZ / scaleFactor;
        double a = Math.Sin(z) - Math.Cos(z);
        double b = Math.Sin(z) + Math.Cos(z);
        double minU = 0 - height;
        double maxU = width - 0;
        double minV = 0 + 0;
        double maxV = width + height;

        // |a| > |b| 时交换 u、v，使 u ↦ acos(a/b·cos u) 连续。
        bool swapUV = Math.Abs(a) > Math.Abs(b);
        if (swapUV)
        {
            (a, b) = (b, a);
            (minU, minV) = (minV, minU);
            (maxU, maxV) = (maxV, maxU);
        }

        double ratio = a / b;
        var wave = new List<(double U, double V)>(64);
        const int InitialSegments = 16;
        for (int c = 0; c <= InitialSegments; ++c)
        {
            double u = minU + (2 * Math.PI * c / InitialSegments);
            wave.Add((u, Math.Acos(ratio * Math.Cos(u))));
        }

        // 细化：相邻两点中点处的 v 与弦中点差超过容差即插入，原地重查。
        int current = 0;
        while (current + 1 < wave.Count)
        {
            double u1 = wave[current].U;
            double u2 = wave[current + 1].U;
            double middleU = (u1 + u2) / 2;
            double v1 = wave[current].V;
            double v2 = wave[current + 1].V;
            double middleV = Math.Acos(ratio * Math.Cos((u1 + u2) / 2));
            if (Math.Abs(middleV - ((v1 + v2) / 2)) > tolerance)
            {
                wave.Insert(current + 1, (middleU, middleV));
            }
            else
            {
                ++current;
            }
        }

        // 沿 u 重复周期直到超过 maxU（从 1 起：第 0 点即上一周期的末点）。
        for (int c = 1; c < wave.Count && wave[^1].U < maxU; ++c)
        {
            wave.Add((wave[c].U + (2 * Math.PI), wave[c].V));
        }

        var result = new List<Point2[]>();
        double ySign = swapUV ? -1 : 1;
        for (double vShift = Math.Floor(minV / (2 * Math.PI)) * (2 * Math.PI); vShift < maxV + (2 * Math.PI); vShift += 2 * Math.PI)
        {
            for (int root = 0; root < 2; root++)
            {
                bool forwardRoot = root == 1;
                var pl = new Point2[wave.Count];
                for (int i = 0; i < pl.Length; i++)
                {
                    double u = wave[i].U;
                    double v = (forwardRoot ? wave[i].V : -wave[i].V) + vShift;
                    double x = (u + v) / 2;
                    double y = (v - u) / 2 * ySign;
                    pl[i] = new Point2(MedialAxisGeometry.RoundHalfAway(x * scaleFactor), MedialAxisGeometry.RoundHalfAway(y * scaleFactor)); // Point(double, double)
                }

                result.Add(pl);
            }
        }

        return result;
    }

    private static List<Point2[]> FkLines(long minX, long minY, long maxX, long maxY, double spacingMm, float density, double zMm, int lines, CancellationToken ct)
    {
        // density_factor = min(0.9f, params.density)；vari_T = 4.18f · spacing · multiline / density_factor（double 求，存 float）。
        float densityFactor = Math.Min(0.9f, density);
        float period = (float)((4.18f * spacingMm * lines) / densityFactor);

        // bbox.offset(scale_((multiline + 1)·spacing))：Point(delta, delta) 四舍五入。
        long delta = MedialAxisGeometry.RoundHalfAway((lines + 1) * spacingMm / ScalingFactor);
        minX -= delta;
        minY -= delta;
        maxX += delta;
        maxY += delta;
        var field = new FkField(minX, minY, zMm, (float)(2 * Pi) / period);
        return GyroidOptimized.Polylines(field, minX, minY, (maxY - minY) / GyroidOptimized.PixelNm, (maxX - minX) / GyroidOptimized.PixelNm, ct);
    }

    /// <summary>
    /// Fischer–Koch S 标量场：fx = float(freq·x)（freq 单精度、x 为 double mm，乘积在 double 中求后存 float），
    /// cos(2fx)·sin(fy)·cos(fz) + cos(2fy)·sin(fz)·cos(fx) + cos(2fz)·sin(fx)·cos(fy)，单精度三角函数（已知差异：数学库末位可能不同）。
    /// </summary>
    private readonly struct FkField(long originX, long originY, double zMm, float freq) : IScalarField
    {
        private readonly float _fz = (float)(freq * zMm);

        public float At(long r, long c)
        {
            double x = ((c * GyroidOptimized.PixelNm) + originX) * ScalingFactor;
            double y = ((r * GyroidOptimized.PixelNm) + originY) * ScalingFactor;
            float fx = (float)(freq * x);
            float fy = (float)(freq * y);
            float fz = _fz;
            return (MathF.Cos(2 * fx) * MathF.Sin(fy) * MathF.Cos(fz)) + (MathF.Cos(2 * fy) * MathF.Sin(fz) * MathF.Cos(fx)) + (MathF.Cos(2 * fz) * MathF.Sin(fx) * MathF.Cos(fy));
        }
    }

    private static Point2 Rotate(Point2 p, double c, double s)
    {
        double x = p.X, y = p.Y;
        return new Point2(MedialAxisGeometry.RoundHalfAway((c * x) - (s * y)), MedialAxisGeometry.RoundHalfAway((c * y) + (s * x)));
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
}
