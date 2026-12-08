using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Walls.Arachne;

namespace SlicerNet.Core.Walls.Fuzzy;

/// <summary>
/// 绒毛皮（原版 <c>Slic3r::Feature::FuzzySkin</c>）逐式移植〔Lix 3bd21e04 `Feature/FuzzySkin/FuzzySkin.cpp`〕。
/// 接入：配置与区域见 <see cref="FuzzyWalls"/>，经典墙 <c>WallGenerator.Compute</c>、细墙线、变线宽墙 <c>ArachneWalls.Traverse</c> 调用入口。
/// <para>
/// 数值口径：SCALING_FACTOR = 1e-6；<c>unscale_(v)</c> = v·1e-6、<c>scale_(v)</c> = v / 1e-6（原版宏，乘与除不可互换）；Eigen 的
/// <c>cast&lt;coord_t&gt;</c> 与隐式 double→coord_t 一律截断（C# <c>(long)</c>，.NET 9 起越界饱和，与 arm64 <c>fcvtzs</c> 相同）；
/// 二维范数 √(x² + y²)、点积 x₀y₀ + x₁y₁ 不融合；<c>std::max / std::min</c> 照其比较式（<see cref="StdMax"/>、<see cref="StdMin"/>）。
/// 原版乘积紧接加减的 10 处见 <see cref="FuzzyFloat"/>。
/// 正弦用 <see cref="Math.Sin"/>（.NET 在 macOS 上调用系统 libm，与 macOS 原版相同；Windows CRT 的末位可能不同）。
/// </para>
/// <para>
/// 原版未定义行为的位置给出确定结果：<see cref="FuzzyPolyline"/> 点数少于 2、<see cref="FuzzyExtrusionLine"/> 结点少于 2 时原版越界访问，此处原样返回。
/// </para>
/// </summary>
internal static class FuzzySkin
{
    internal const double ScalingFactor = 0.000001;

    private const double Epsilon = 1e-4;

    private const float ClipperSafetyOffset = 10f;

    internal static long ScaledCoord(double v) => (long)(v / ScalingFactor);

    private static double Unscale(double v) => v * ScalingFactor;

    private static double Scale(double v) => v / ScalingFactor;

    /// <summary><c>std::max(a, b)</c> = (a &lt; b) ? b : a。</summary>
    private static double StdMax(double a, double b) => a < b ? b : a;

    /// <summary><c>std::min(a, b)</c> = (b &lt; a) ? b : a。</summary>
    private static double StdMin(double a, double b) => b < a ? b : a;

    private static Point2 Add(Point2 p, long dx, long dy) => new(p.X + dx, p.Y + dy);

    /// <summary>Eigen <c>norm()</c>：√(x·x + y·y)。</summary>
    private static double Norm(double x, double y) => Math.Sqrt((x * x) + (y * y));

    /// <summary><c>perp(v).normalized()</c>：perp(x, y) = (−y, x)；平方和按 Eigen 的通道次序 (−y)² + x²；大于 0 时两分量各除以其平方根，否则原样。</summary>
    private static (double X, double Y) PerpNormalized(double x, double y)
    {
        double px = -y, py = x;
        double z = (px * px) + (py * py);
        if (z > 0.0)
        {
            double n = Math.Sqrt(z);
            return (px / n, py / n);
        }

        return (px, py);
    }

    // ---- 噪声模块 ----

    /// <summary>random_value()·2 − 1（fmuladd，r·2 精确故两种口径相同）。</summary>
    private sealed class UniformNoise(FuzzyRandom random) : NoiseModule
    {
        public override double GetValue(double x, double y, double z) => FuzzyFloat.MulAdd(random.NextDouble(), 2, -1);
    }

    /// <summary>
    /// 频率 1 / scale；Perlin、Billow 设八度与持续度，RidgedMulti 只设八度，Voronoi 位移 1.0；classic 与其他取均匀随机。
    /// 八度越界时 libnoise 抛出（配置范围 1–10 不会越界）。
    /// </summary>
    internal static NoiseModule GetNoiseModule(in FuzzySkinConfig cfg, FuzzyRandom random)
    {
        switch (cfg.NoiseType)
        {
            case FuzzyNoiseType.Perlin:
            {
                var perlin = new PerlinNoise { Frequency = 1 / cfg.NoiseScale };
                perlin.SetOctaveCount(cfg.NoiseOctaves);
                perlin.Persistence = cfg.NoisePersistence;
                return perlin;
            }

            case FuzzyNoiseType.Billow:
            {
                var billow = new BillowNoise { Frequency = 1 / cfg.NoiseScale };
                billow.SetOctaveCount(cfg.NoiseOctaves);
                billow.Persistence = cfg.NoisePersistence;
                return billow;
            }

            case FuzzyNoiseType.RidgedMulti:
            {
                var ridged = new RidgedMultiNoise { Frequency = 1 / cfg.NoiseScale };
                ridged.SetOctaveCount(cfg.NoiseOctaves);
                return ridged;
            }

            case FuzzyNoiseType.Voronoi:
                return new VoronoiNoise { Frequency = 1 / cfg.NoiseScale, Displacement = 1.0 };

            default:
                return new UniformNoise(random);
        }
    }

    // ---- 波纹 ----

    /// <summary>
    /// 偏移为 0 或间隔层数 ≤ 0 时为 0；否则 fmod(⌊max(层号, 0) / max(间隔, 1)⌋ · (偏移 / 100) · 2π, 2π)（整数除法，C# 的 double <c>%</c> 即 fmod）。
    /// </summary>
    private static double RipplePhaseShiftRad(in FuzzySkinConfig cfg)
    {
        if (cfg.RippleOffset == 0.0 || cfg.LayersBetweenRippleOffset <= 0)
        {
            return 0.0;
        }

        int effectiveLayer = Math.Max(cfg.LayerId, 0);
        int periodIndex = effectiveLayer / Math.Max(cfg.LayersBetweenRippleOffset, 1);
        double rawShift = periodIndex * (cfg.RippleOffset / 100) * (2.0 * Math.PI);
        return rawShift % (2.0 * Math.PI);
    }

    /// <summary>
    /// 锚点取多边形（按闭合环）与 y = 0 的最左交点，无交点时取 |y| 最小的顶点；返回环上离锚点最近处的弧长（mm）。
    /// 交点 x = unscale_(x₀) + t·(unscale_(x₁) − unscale_(x₀)) 照 clang 取法为 fmuladd(x₀, SF, t·fmuladd(x₁, SF, −(x₀·SF)))；弧长 accum + t·len
    /// 为 fmuladd(t, len, accum)。
    /// </summary>
    private static double RippleAnchorArcMm(List<Point2> poly)
    {
        int np = poly.Count;

        double anchorX = double.MaxValue, anchorY = double.MaxValue;
        bool foundCrossing = false;
        for (int i = 0; i < np; ++i)
        {
            Point2 a = poly[i], b = poly[(i + 1) % np];
            double ya = Unscale(a.Y);
            double yb = Unscale(b.Y);
            if ((ya <= 0.0 && yb >= 0.0) || (ya >= 0.0 && yb <= 0.0))
            {
                double t = Math.Abs(yb - ya) < 1e-9 ? 0.0 : ya / (ya - yb);
                double xa = a.X, xb = b.X;
                double xCross = FuzzyFloat.MulAdd(xa, ScalingFactor, StdMax(0.0, StdMin(1.0, t)) * FuzzyFloat.MulAdd(xb, ScalingFactor, -(xa * ScalingFactor)));
                if (!foundCrossing || xCross < anchorX)
                {
                    anchorX = xCross;
                    anchorY = 0.0;
                    foundCrossing = true;
                }
            }
        }

        if (!foundCrossing)
        {
            double bestAbsY = double.MaxValue;
            foreach (Point2 p in poly)
            {
                double ay = Math.Abs(Unscale(p.Y));
                if (ay < bestAbsY)
                {
                    bestAbsY = ay;
                    anchorX = Unscale(p.X);
                    anchorY = Unscale(p.Y);
                }
            }
        }

        double anchorArcMm = 0.0;
        double bestDistSq = double.MaxValue;
        double accumMm = 0.0;
        for (int i = 0; i < np; ++i)
        {
            Point2 a = poly[i], b = poly[(i + 1) % np];
            double pax = Unscale(a.X), pay = Unscale(a.Y);
            double pbx = Unscale(b.X), pby = Unscale(b.Y);
            double segX = pbx - pax, segY = pby - pay;
            double segLen = Norm(segX, segY);
            if (segLen > 1e-9)
            {
                double dot = ((anchorX - pax) * segX) + ((anchorY - pay) * segY);
                double t = StdMax(0.0, StdMin(1.0, dot / (segLen * segLen)));
                double dx = (pax + (segX * t)) - anchorX;
                double dy = (pay + (segY * t)) - anchorY;
                double distSq = (dx * dx) + (dy * dy);
                if (distSq < bestDistSq)
                {
                    bestDistSq = distSq;
                    anchorArcMm = FuzzyFloat.MulAdd(t, segLen, accumMm);
                }
            }

            accumMm += segLen;
        }

        return anchorArcMm;
    }

    /// <summary>
    /// 按闭合环每隔点距（mm 网格 ⌈accum / step⌉·step 起）取样，沿各边单位法向位移 sin(φ(s))·幅度，
    /// φ(s) = N·2π·(s − 锚点弧长) / 周长 + 2π + 相移。周长累加 fmuladd(|边|, SF, 周长)。
    /// 长度 &lt; EPSILON（按 nm 比较，照原版）的边跳过且不推进弧长。结果少于 3 点时补倒数第二个原顶点。
    /// </summary>
    private static void FuzzyPolylineRipple(List<Point2> poly, in FuzzySkinConfig cfg)
    {
        double amplitude = Unscale(cfg.Thickness);
        double n = (double)cfg.RipplesPerLayer;
        double fillStepMm = Unscale(cfg.PointDistance);

        if (n <= 0.0 || fillStepMm < 1e-6)
        {
            return;
        }

        int np = poly.Count;
        double perimeterMm = 0.0;
        for (int i = 0; i < np; ++i)
        {
            Point2 a = poly[i], b = poly[(i + 1) % np];
            perimeterMm = FuzzyFloat.MulAdd(Norm(b.X - a.X, b.Y - a.Y), ScalingFactor, perimeterMm);
        }

        if (perimeterMm < 1e-6)
        {
            return;
        }

        double anchorArcMm = RippleAnchorArcMm(poly);
        double phaseShiftRad = RipplePhaseShiftRad(cfg);
        double phaseAtAnchor = (Math.PI * 2.0) + phaseShiftRad;

        var output = new List<Point2>((int)(perimeterMm / fillStepMm) + (np * 2));

        double accumMm = 0.0;
        for (int i = 0; i < np; ++i)
        {
            Point2 p0 = poly[i];
            Point2 p1 = poly[(i + 1) % np];
            double segX = p1.X - p0.X, segY = p1.Y - p0.Y;
            double segLen = Norm(segX, segY);
            if (segLen < Epsilon)
            {
                continue;
            }

            double segLenMm = Unscale(segLen);
            double unitX = segX / segLen, unitY = segY / segLen;
            double perpX = -unitY, perpY = unitX;
            double segEndMm = accumMm + segLenMm;
            double firstS = Math.Ceiling(accumMm / fillStepMm) * fillStepMm;

            for (double s = firstS; s < segEndMm; s += fillStepMm)
            {
                double t = (s - accumMm) / segLenMm;
                double disp = Math.Sin((n * (2.0 * Math.PI) * (s - anchorArcMm) / perimeterMm) + phaseAtAnchor) * amplitude;
                Point2 pt = Add(p0, (long)(segX * t), (long)(segY * t));
                double scaledDisp = Scale(disp);
                output.Add(Add(pt, (long)(perpX * scaledDisp), (long)(perpY * scaledDisp)));
            }

            accumMm = segEndMm;
        }

        while (output.Count < 3)
        {
            output.Add(poly[^2]);
        }

        poly.Clear();
        poly.AddRange(output);
    }

    /// <summary>
    /// 同 <see cref="FuzzyPolylineRipple"/>，但按开放折线（不含末点回首点的边）求长度与取样，新结点取该边终点结点的线宽与圈号；锚点仍按闭合环求。
    /// </summary>
    private static void FuzzyExtrusionLineRipple(List<Junction> extLines, in FuzzySkinConfig cfg)
    {
        double amplitude = Unscale(cfg.Thickness);
        double n = (double)cfg.RipplesPerLayer;
        double fillStepMm = Unscale(cfg.PointDistance);

        if (n <= 0.0 || fillStepMm < 1e-6)
        {
            return;
        }

        var poly = new List<Point2>(extLines.Count);
        foreach (Junction j in extLines)
        {
            poly.Add(j.P);
        }

        int np = poly.Count;
        double perimeterMm = 0.0;
        for (int i = 0; i + 1 < np; ++i)
        {
            perimeterMm = FuzzyFloat.MulAdd(Norm(poly[i + 1].X - poly[i].X, poly[i + 1].Y - poly[i].Y), ScalingFactor, perimeterMm);
        }

        if (perimeterMm < 1e-6)
        {
            return;
        }

        double anchorArcMm = RippleAnchorArcMm(poly);
        double phaseShiftRad = RipplePhaseShiftRad(cfg);
        double phaseAtAnchor = (Math.PI * 2.0) + phaseShiftRad;

        var output = new List<Junction>((int)(perimeterMm / fillStepMm) + (np * 2));

        double accumMm = 0.0;
        for (int i = 0; i + 1 < np; ++i)
        {
            Junction j0 = extLines[i];
            Junction j1 = extLines[i + 1];
            double segX = j1.P.X - j0.P.X, segY = j1.P.Y - j0.P.Y;
            double segLen = Norm(segX, segY);
            if (segLen < Epsilon)
            {
                continue;
            }

            double segLenMm = Unscale(segLen);
            double unitX = segX / segLen, unitY = segY / segLen;
            double perpX = -unitY, perpY = unitX;
            double segEndMm = accumMm + segLenMm;
            double firstS = Math.Ceiling(accumMm / fillStepMm) * fillStepMm;

            for (double s = firstS; s < segEndMm; s += fillStepMm)
            {
                double t = (s - accumMm) / segLenMm;
                double disp = Math.Sin((n * (2.0 * Math.PI) * (s - anchorArcMm) / perimeterMm) + phaseAtAnchor) * amplitude;
                Point2 pt = Add(j0.P, (long)(segX * t), (long)(segY * t));
                double scaledDisp = Scale(disp);
                output.Add(new Junction(Add(pt, (long)(perpX * scaledDisp), (long)(perpY * scaledDisp)), j1.W, j1.Perimeter));
            }

            accumMm = segEndMm;
        }

        while (output.Count < 3)
        {
            int pointIdx = extLines.Count - 2;
            output.Add(new Junction(extLines[pointIdx].P, extLines[pointIdx].W, extLines[pointIdx].Perimeter));
            if (pointIdx == 0)
            {
                break;
            }
        }

        if (output.Count >= 3)
        {
            extLines.Clear();
            extLines.AddRange(output);
        }
    }

    // ---- 加绒毛 ----

    /// <summary>
    /// 就地改写 <paramref name="poly"/>。ripple：少于 3 点不处理，否则走波纹。
    /// 其余：先建噪声模块，首个新点距 random·(¾d / 2)；沿各边每走 ¾d + random·(d / 2)（fmuladd(random, d/2, ¾d)）取一点，
    /// 沿边法向位移 noise(x, y, z)·厚度。闭合环从末点到首点的边起算；开放路径跳过首点（只作起点）。
    /// 新点少于 3 个时补倒数第二个原点（原点仅 2 个时补首点一次）；新点 ≥ 3 才替换。
    /// 每次取随机数的次序与原版相同：均匀噪声在取样点上取一次，步进再取一次。
    /// </summary>
    public static void FuzzyPolyline(List<Point2> poly, bool closed, double sliceZ, in FuzzySkinConfig cfg, FuzzyRandom random)
    {
        ArgumentNullException.ThrowIfNull(poly);
        ArgumentNullException.ThrowIfNull(random);
        if (cfg.NoiseType == FuzzyNoiseType.Ripple)
        {
            if (poly.Count < 3)
            {
                return;
            }

            FuzzyPolylineRipple(poly, cfg);
            return;
        }

        if (poly.Count < 2)
        {
            return; // 原版此处越界（未定义），给确定结果：不改动
        }

        NoiseModule noise = GetNoiseModule(cfg, random);

        double minDistBetweenPoints = cfg.PointDistance * 3.0 / 4.0;
        double rangeRandomPointDist = cfg.PointDistance / 2.0;
        double distLeftOver = random.NextDouble() * (minDistBetweenPoints / 2.0);
        int p0 = poly.Count - 1;
        var output = new List<Point2>(poly.Count);
        for (int k = 0; k < poly.Count; k++)
        {
            Point2 p1 = poly[k];
            if (!closed)
            {
                closed = true;
                p0 = k;
                continue;
            }

            Point2 a = poly[p0];
            double p0p1X = p1.X - a.X, p0p1Y = p1.Y - a.Y;
            double p0p1Size = Norm(p0p1X, p0p1Y);
            double p0paDist = distLeftOver;
            for (; p0paDist < p0p1Size; p0paDist += FuzzyFloat.MulAdd(random.NextDouble(), rangeRandomPointDist, minDistBetweenPoints))
            {
                double f = p0paDist / p0p1Size;
                Point2 pa = Add(a, (long)(p0p1X * f), (long)(p0p1Y * f));
                double r = noise.GetValue(Unscale(pa.X), Unscale(pa.Y), sliceZ) * cfg.Thickness;
                (double nx, double ny) = PerpNormalized(p0p1X, p0p1Y);
                output.Add(Add(pa, (long)(nx * r), (long)(ny * r)));
            }

            distLeftOver = p0paDist - p0p1Size;
            p0 = k;
        }

        while (output.Count < 3)
        {
            int pointIdx = poly.Count - 2;
            output.Add(poly[pointIdx]);
            if (pointIdx == 0)
            {
                break;
            }
        }

        if (output.Count >= 3)
        {
            poly.Clear();
            poly.AddRange(output);
        }
    }

    /// <summary>
    /// 就地改写 <paramref name="extLines"/>。取点同 <see cref="FuzzyPolyline"/>，但从首结点起算：
    /// 闭合时与当前起点重合的结点照抄（首结点因此照抄，起点不前移）；开放时首结点只作起点（零长边不出点）。按方式：位移沿法向 r；
    /// 挤出只改线宽 max(w + r + w_min, w_min)；组合线宽同上、位移 (线宽 − w)/2。w_min = scaled(层高·(1 − π/4)·1.05)。
    /// 线宽 double→coord_t 截断。补点同 <see cref="FuzzyPolyline"/>；原线首末重合时新线首结点改为末结点的位置与线宽。
    /// </summary>
    public static void FuzzyExtrusionLine(List<Junction> extLines, double sliceZ, double layerHeight, in FuzzySkinConfig cfg, FuzzyRandom random, bool closed = true)
    {
        ArgumentNullException.ThrowIfNull(extLines);
        ArgumentNullException.ThrowIfNull(random);
        if (cfg.NoiseType == FuzzyNoiseType.Ripple)
        {
            if (extLines.Count < 3)
            {
                return;
            }

            FuzzyExtrusionLineRipple(extLines, cfg);
            return;
        }

        if (extLines.Count < 2)
        {
            return; // 原版此处越界（未定义），给确定结果：不改动
        }

        NoiseModule noise = GetNoiseModule(cfg, random);

        double minDistBetweenPoints = cfg.PointDistance * 3.0 / 4.0;
        double rangeRandomPointDist = cfg.PointDistance / 2.0;

        // 原版 scaled<double>(layer_height * (1. - 0.25 * M_PI) * 1.05)：常量 1 − π/4 编译期求得（0.25π 精确，融合与否相同）。
        double minExtrusionWidth = layerHeight * (1.0 - (0.25 * Math.PI)) * 1.05 / ScalingFactor;
        double distLeftOver = random.NextDouble() * (minDistBetweenPoints / 2.0);

        int p0 = 0;
        var output = new List<Junction>(extLines.Count);
        for (int k = 0; k < extLines.Count; k++)
        {
            Junction p1 = extLines[k];
            if (closed && extLines[p0].P == p1.P)
            {
                output.Add(new Junction(p1.P, p1.W, p1.Perimeter));
                continue;
            }

            Point2 a = extLines[p0].P;
            double p0p1X = p1.P.X - a.X, p0p1Y = p1.P.Y - a.Y;
            double p0p1Size = Norm(p0p1X, p0p1Y);
            double p0paDist = distLeftOver;
            for (; p0paDist < p0p1Size; p0paDist += FuzzyFloat.MulAdd(random.NextDouble(), rangeRandomPointDist, minDistBetweenPoints))
            {
                double f = p0paDist / p0p1Size;
                Point2 pa = Add(a, (long)(p0p1X * f), (long)(p0p1Y * f));
                double r = noise.GetValue(Unscale(pa.X), Unscale(pa.Y), sliceZ) * cfg.Thickness;
                switch (cfg.Mode)
                {
                    case FuzzySkinMode.Displacement:
                    {
                        (double nx, double ny) = PerpNormalized(p0p1X, p0p1Y);
                        output.Add(new Junction(Add(pa, (long)(nx * r), (long)(ny * r)), p1.W, p1.Perimeter));
                        break;
                    }

                    case FuzzySkinMode.Extrusion:
                        output.Add(new Junction(pa, (long)StdMax(p1.W + r + minExtrusionWidth, minExtrusionWidth), p1.Perimeter));
                        break;

                    case FuzzySkinMode.Combined:
                    {
                        double rad = StdMax(p1.W + r + minExtrusionWidth, minExtrusionWidth);
                        (double nx, double ny) = PerpNormalized(p0p1X, p0p1Y);
                        double d = (rad - p1.W) / 2;
                        output.Add(new Junction(Add(pa, (long)(nx * d), (long)(ny * d)), (long)rad, p1.Perimeter));
                        break;
                    }

                    default:
                        break;
                }
            }

            distLeftOver = p0paDist - p0p1Size;
            p0 = k;
        }

        while (output.Count < 3)
        {
            int pointIdx = extLines.Count - 2;
            output.Add(new Junction(extLines[pointIdx].P, extLines[pointIdx].W, extLines[pointIdx].Perimeter));
            if (pointIdx == 0)
            {
                break;
            }
        }

        if (extLines[^1].P == extLines[0].P)
        {
            output[0] = output[0] with { P = output[^1].P, W = output[^1].W };
        }

        if (output.Count >= 3)
        {
            extLines.Clear();
            extLines.AddRange(output);
        }
    }

    // ---- 区域归组与判定 ----

    /// <summary>
    /// 各兼容区域按配置（不计层号）归组，同组的切片面按次序合并；任一组在本层要给外轮廓 / 孔最外圈加绒毛即置
    /// <see cref="FuzzyPerimeterContext.HasFuzzySkin"/> / <see cref="FuzzyPerimeterContext.HasFuzzyHole"/>。
    /// 有绒毛且有下层时，可加范围 = offset_ex(下层, float(外墙线宽 + 有效组的最大厚度))（悬空墙保持光滑）。
    /// 只有一组时登记该组配置与空范围（全覆盖）；否则各组范围 = offset_ex(面, ClipperSafetyOffset)。
    /// </summary>
    public static void GroupRegionByFuzzify(FuzzyPerimeterContext g, IReadOnlyList<FuzzyRegionInput> compatibleRegions)
    {
        ArgumentNullException.ThrowIfNull(g);
        ArgumentNullException.ThrowIfNull(compatibleRegions);
        g.RegionsByFuzzify.Clear();
        g.HasFuzzySkin = false;
        g.HasFuzzyHole = false;

        var regions = new List<(FuzzySkinConfig Config, List<Polygon> Surfaces)>(compatibleRegions.Count);
        foreach (FuzzyRegionInput region in compatibleRegions)
        {
            FuzzySkinConfig cfg = FuzzySkinConfig.From(region.Settings, g.LayerId);

            int it = regions.FindIndex(item => item.Config == cfg);
            if (it < 0)
            {
                regions.Add((cfg, []));
                it = regions.Count - 1;
            }

            regions[it].Surfaces.AddRange(region.Surfaces);

            if (ShouldFuzzify(cfg, g.LayerId, 0, true))
            {
                g.HasFuzzySkin = true;
            }

            if (ShouldFuzzify(cfg, g.LayerId, 0, false))
            {
                g.HasFuzzyHole = true;
            }
        }

        g.FuzzySupportedArea = null;
        if ((g.HasFuzzySkin || g.HasFuzzyHole) && g.LowerSlices != null)
        {
            long maxThickness = 0;
            foreach ((FuzzySkinConfig config, _) in regions)
            {
                if (ShouldFuzzify(config, g.LayerId, 0, true) || ShouldFuzzify(config, g.LayerId, 0, false))
                {
                    maxThickness = Math.Max(maxThickness, config.Thickness);
                }
            }

            g.FuzzySupportedArea = g.Geometry.OffsetEx(g.LowerSlices, (float)(g.ExtPerimeterScaledWidth + maxThickness));
        }

        if (regions.Count == 1)
        {
            g.RegionsByFuzzify.Add(new FuzzyRegion(regions[0].Config, []));
            return;
        }

        foreach ((FuzzySkinConfig config, List<Polygon> surfaces) in regions)
        {
            g.RegionsByFuzzify.Add(new FuzzyRegion(config, g.Geometry.OffsetEx(surfaces, ClipperSafetyOffset)));
        }
    }

    /// <summary>
    /// none / disabled_fuzzy 否；首层（layer_id ≤ 0）且未开首层否；
    /// 外轮廓：(第 0 圈且类型不是 hole) 或 allwalls；孔：类型为 hole / all / allwalls 且 (第 0 圈或 allwalls)。
    /// </summary>
    public static bool ShouldFuzzify(in FuzzySkinConfig config, int layerId, int loopIdx, bool isContour)
    {
        FuzzySkinType fuzziyType = config.Type;

        if (fuzziyType == FuzzySkinType.None || fuzziyType == FuzzySkinType.DisabledFuzzy)
        {
            return false;
        }

        if (!config.FuzzyFirstLayer && layerId <= 0)
        {
            return false;
        }

        bool fuzzifyContours = (loopIdx == 0 && fuzziyType != FuzzySkinType.Hole) || fuzziyType == FuzzySkinType.AllWalls;
        bool fuzzifyHoles = (fuzziyType == FuzzySkinType.Hole || fuzziyType == FuzzySkinType.All || fuzziyType == FuzzySkinType.AllWalls)
                            && (loopIdx == 0 || fuzziyType == FuzzySkinType.AllWalls);

        return isContour ? fuzzifyContours : fuzzifyHoles;
    }

    private sealed class MergedFuzzyRegion(FuzzySkinConfig config, List<Polygon> expolygons)
    {
        public FuzzySkinConfig Config { get; } = config;

        public List<Polygon> ExPolygons { get; set; } = expolygons;
    }

    private static bool SameFuzzyEffect(in FuzzySkinConfig a, in FuzzySkinConfig b) =>
        a.Thickness == b.Thickness
        && a.PointDistance == b.PointDistance
        && a.NoiseType == b.NoiseType
        && a.NoiseScale == b.NoiseScale
        && a.NoiseOctaves == b.NoiseOctaves
        && a.NoisePersistence == b.NoisePersistence
        && a.Mode == b.Mode
        && a.RipplesPerLayer == b.RipplesPerLayer
        && a.RippleOffset == b.RippleOffset
        && a.LayersBetweenRippleOffset == b.LayersBetweenRippleOffset;

    /// <summary>
    /// 要给本圈加绒毛的组中，效果相同者合并（任一全覆盖则合并结果全覆盖，否则范围拼接），按首次出现次序；最后各非全覆盖的范围 union_ex 一次。
    /// </summary>
    private static List<MergedFuzzyRegion> CollectMergedFuzzyRegions(List<FuzzyRegion> regions, IFuzzyGeometry geometry, int layerId, int loopIdx, bool isContour)
    {
        var mergedRegions = new List<MergedFuzzyRegion>(regions.Count);
        foreach (FuzzyRegion region in regions)
        {
            if (!ShouldFuzzify(region.Config, layerId, loopIdx, isContour))
            {
                continue;
            }

            bool merged = false;
            foreach (MergedFuzzyRegion mergedRegion in mergedRegions)
            {
                if (SameFuzzyEffect(mergedRegion.Config, region.Config))
                {
                    if (mergedRegion.ExPolygons.Count == 0)
                    {
                        // 已全覆盖，无需再加。
                    }
                    else if (region.Area.Count == 0)
                    {
                        mergedRegion.ExPolygons.Clear();
                    }
                    else
                    {
                        mergedRegion.ExPolygons.AddRange(region.Area);
                    }

                    merged = true;
                    break;
                }
            }

            if (!merged)
            {
                mergedRegions.Add(new MergedFuzzyRegion(region.Config, [.. region.Area]));
            }
        }

        foreach (MergedFuzzyRegion mergedRegion in mergedRegions)
        {
            if (mergedRegion.ExPolygons.Count != 0)
            {
                mergedRegion.ExPolygons = geometry.UnionEx(mergedRegion.ExPolygons);
            }
        }

        return mergedRegions;
    }

    /// <summary>有可加范围时，全覆盖改为可加范围，其余与之求交；之后空表示无可加处。</summary>
    private static void RestrictToSupported(List<MergedFuzzyRegion> mergedRegions, List<Polygon>? supported, IFuzzyGeometry geometry)
    {
        if (supported == null)
        {
            return;
        }

        foreach (MergedFuzzyRegion mergedRegion in mergedRegions)
        {
            mergedRegion.ExPolygons = mergedRegion.ExPolygons.Count == 0 ? [.. supported] : geometry.IntersectionEx(mergedRegion.ExPolygons, supported);
        }
    }

    private static void MakeExclusive(List<MergedFuzzyRegion> mergedRegions, IFuzzyGeometry geometry)
    {
        for (int i = 0; i < mergedRegions.Count; ++i)
        {
            for (int j = i + 1; j < mergedRegions.Count; ++j)
            {
                if (mergedRegions[i].ExPolygons.Count != 0 && mergedRegions[j].ExPolygons.Count != 0)
                {
                    mergedRegions[i].ExPolygons = geometry.DiffEx(mergedRegions[i].ExPolygons, mergedRegions[j].ExPolygons);
                }
            }
        }
    }

    private static bool AllClipped(List<SplitLineJunction> splitted)
    {
        foreach (SplitLineJunction j in splitted)
        {
            if (!j.Clipped)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// 在原版物体坐标系中调用 <see cref="FuzzyPolyline"/>：点先减去 <see cref="FuzzyPerimeterContext.FrameOrigin"/>、加绒毛后再加回（整数平移，可逆）。
    /// 原版各层多边形在物体坐标系（原点为物体包围盒中心），波纹锚点（y = 0 交点）与噪声取样坐标都依赖它。
    /// </summary>
    private static void FuzzyPolylineInFrame(List<Point2> poly, bool closed, in FuzzySkinConfig cfg, FuzzyPerimeterContext g)
    {
        Point2 o = g.FrameOrigin;
        Shift(poly, -o.X, -o.Y);
        FuzzyPolyline(poly, closed, g.SliceZ, cfg, g.Random);
        Shift(poly, o.X, o.Y);
    }

    /// <summary>同 <see cref="FuzzyPolylineInFrame"/>，变线宽墙版。</summary>
    private static void FuzzyExtrusionLineInFrame(List<Junction> extLines, in FuzzySkinConfig cfg, FuzzyPerimeterContext g, bool closed)
    {
        Point2 o = g.FrameOrigin;
        Shift(extLines, -o.X, -o.Y);
        FuzzyExtrusionLine(extLines, g.SliceZ, g.LayerHeight, cfg, g.Random, closed);
        Shift(extLines, o.X, o.Y);
    }

    private static void Shift(List<Point2> poly, long dx, long dy)
    {
        if (dx == 0 && dy == 0)
        {
            return;
        }

        for (int i = 0; i < poly.Count; i++)
        {
            poly[i] = Add(poly[i], dx, dy);
        }
    }

    private static void Shift(List<Junction> js, long dx, long dy)
    {
        if (dx == 0 && dy == 0)
        {
            return;
        }

        for (int i = 0; i < js.Count; i++)
        {
            js[i] = js[i] with { P = Add(js[i].P, dx, dy) };
        }
    }

    // ---- 入口 ----

    /// <summary>
    /// 经典墙：只有一组且不限范围时整环加或不加；
    /// 否则合并同效果组，单组全覆盖且不限范围时整环加；其余各组互斥、限于可加范围后，按组 split_line（闭合）切分，全在区内则整环加，
    /// 否则从第一个区外结点起，把每段区内折线（含两端区外结点）按开放路径加绒毛、两端原点保留。返回新环（不改输入）。
    /// </summary>
    public static List<Point2> ApplyFuzzySkin(IReadOnlyList<Point2> polygon, FuzzyPerimeterContext perimeterGenerator, int loopIdx, bool isContour)
    {
        ArgumentNullException.ThrowIfNull(polygon);
        ArgumentNullException.ThrowIfNull(perimeterGenerator);
        FuzzyPerimeterContext g = perimeterGenerator;
        List<FuzzyRegion> regions = g.RegionsByFuzzify;
        List<Polygon>? supported = g.FuzzySupportedArea;
        List<Point2> fuzzified;
        if (regions.Count == 1 && supported == null)
        {
            FuzzySkinConfig config = regions[0].Config;
            bool fuzzify = ShouldFuzzify(config, g.LayerId, loopIdx, isContour);
            if (!fuzzify)
            {
                return [.. polygon];
            }

            fuzzified = [.. polygon];
            FuzzyPolylineInFrame(fuzzified, true, config, g);
            return fuzzified;
        }

        List<MergedFuzzyRegion> mergedRegions = CollectMergedFuzzyRegions(regions, g.Geometry, g.LayerId, loopIdx, isContour);
        if (mergedRegions.Count == 0)
        {
            return [.. polygon];
        }

        if (mergedRegions.Count == 1)
        {
            MergedFuzzyRegion mr = mergedRegions[0];
            if (mr.ExPolygons.Count == 0 && supported == null)
            {
                fuzzified = [.. polygon];
                FuzzyPolylineInFrame(fuzzified, true, mr.Config, g);
                return fuzzified;
            }
        }

        MakeExclusive(mergedRegions, g.Geometry);
        RestrictToSupported(mergedRegions, supported, g.Geometry);

        fuzzified = [.. polygon];
        foreach (MergedFuzzyRegion r in mergedRegions)
        {
            List<SplitLineJunction> splitted = g.Geometry.SplitLine(fuzzified, r.ExPolygons, true);
            if (splitted.Count == 0)
            {
                continue;
            }

            if (AllClipped(splitted))
            {
                FuzzyPolylineInFrame(fuzzified, true, r.Config, g);
            }
            else
            {
                // 从第一个区外结点起（std::rotate），使跨接缝的区内段不必人为接回。
                int firstNonClipped = splitted.FindIndex(j => !j.Clipped);
                if (firstNonClipped > 0)
                {
                    splitted = [.. splitted.GetRange(firstNonClipped, splitted.Count - firstNonClipped), .. splitted.GetRange(0, firstNonClipped)];
                }

                var segment = new List<Point2>(splitted.Count);
                fuzzified.Clear();

                void FuzzyCurrentSegment()
                {
                    fuzzified.Add(segment[0]);
                    Point2 back = segment[^1];
                    FuzzyPolylineInFrame(segment, false, r.Config, g);
                    fuzzified.AddRange(segment);
                    fuzzified.Add(back);
                    segment.Clear();
                }

                foreach (SplitLineJunction p in splitted)
                {
                    if (p.Clipped)
                    {
                        segment.Add(p.P);
                    }
                    else
                    {
                        if (segment.Count == 0)
                        {
                            fuzzified.Add(p.P);
                        }
                        else
                        {
                            segment.Add(p.P);
                            FuzzyCurrentSegment();
                        }
                    }
                }

                if (segment.Count != 0)
                {
                    segment.Add(splitted[0].P);
                    FuzzyCurrentSegment();
                }
            }
        }

        return fuzzified;
    }

    /// <summary>
    /// 变线宽墙，就地改写：圈号取 <see cref="ExtrusionLine.InsetIdx"/>。
    /// 单组不限范围、合并后单组全覆盖不限范围时整线加；开放线（薄壁中线）先把各组范围外扩 外墙线宽 / 10（整数除法）；各组互斥、限范围后按组
    /// split_line（开放）切分，全在区内整线加，否则区内段（带两端结点）按开放线加绒毛，段首结点仅当与当前首结点位置不同才加、段尾结点仅当
    /// 当前末结点与段首位置不同才加（照原版比较段首）；闭合线最后把末结点改为首结点的位置与线宽。
    /// </summary>
    public static void ApplyFuzzySkin(ExtrusionLine extrusion, FuzzyPerimeterContext perimeterGenerator, bool isContour, bool closed = true)
    {
        ArgumentNullException.ThrowIfNull(extrusion);
        ArgumentNullException.ThrowIfNull(perimeterGenerator);
        FuzzyPerimeterContext g = perimeterGenerator;
        List<FuzzyRegion> regions = g.RegionsByFuzzify;
        List<Polygon>? supported = g.FuzzySupportedArea;
        if (regions.Count == 1 && supported == null)
        {
            FuzzySkinConfig config = regions[0].Config;
            bool fuzzify = ShouldFuzzify(config, g.LayerId, extrusion.InsetIdx, isContour);
            if (fuzzify)
            {
                FuzzyExtrusionLineInFrame(extrusion.Junctions, config, g, closed);
            }

            return;
        }

        List<MergedFuzzyRegion> mergedRegions = CollectMergedFuzzyRegions(regions, g.Geometry, g.LayerId, extrusion.InsetIdx, isContour);
        if (mergedRegions.Count == 0)
        {
            return;
        }

        if (mergedRegions.Count == 1 && mergedRegions[0].ExPolygons.Count == 0 && supported == null)
        {
            FuzzyExtrusionLineInFrame(extrusion.Junctions, mergedRegions[0].Config, g, closed);
            return;
        }

        // 开放线是塌成一条粗线的薄壁，正好走在两侧中间；涂色分割（Voronoi）不越过中线，故把范围略外扩以盖住路径。
        if (!closed)
        {
            foreach (MergedFuzzyRegion r in mergedRegions)
            {
                r.ExPolygons = g.Geometry.OffsetEx(r.ExPolygons, (float)(g.ExtPerimeterScaledWidth / 10));
            }
        }

        MakeExclusive(mergedRegions, g.Geometry);
        RestrictToSupported(mergedRegions, supported, g.Geometry);

        foreach (MergedFuzzyRegion r in mergedRegions)
        {
            List<SplitLineJunction> splitted = g.Geometry.SplitLine(extrusion.Points(), r.ExPolygons, false);
            if (splitted.Count == 0)
            {
                continue;
            }

            if (AllClipped(splitted))
            {
                FuzzyExtrusionLineInFrame(extrusion.Junctions, r.Config, g, closed);
                continue;
            }

            List<Junction> currentExt = [.. extrusion.Junctions];
            var segment = new List<Junction>(currentExt.Count);
            List<Junction> junctions = extrusion.Junctions;
            junctions.Clear();

            void FuzzyCurrentSegment()
            {
                Junction front = segment[0];
                Junction back = segment[^1];

                FuzzyExtrusionLineInFrame(segment, r.Config, g, false);
                if (junctions.Count != 0 && junctions[0].P != front.P)
                {
                    junctions.Add(front);
                }

                junctions.AddRange(segment);
                if (junctions.Count != 0 && junctions[^1].P != front.P)
                {
                    junctions.Add(back);
                }

                segment.Clear();
            }

            Junction ToExJunction(SplitLineJunction j)
            {
                Junction res = currentExt[j.GetSrcIndex()];
                if (!j.IsSrc)
                {
                    res = res with { P = j.P };
                }

                return res;
            }

            foreach (SplitLineJunction p in splitted)
            {
                if (p.Clipped)
                {
                    segment.Add(ToExJunction(p));
                }
                else
                {
                    if (segment.Count == 0)
                    {
                        junctions.Add(ToExJunction(p));
                    }
                    else
                    {
                        segment.Add(ToExJunction(p));
                        FuzzyCurrentSegment();
                    }
                }
            }

            if (segment.Count != 0)
            {
                FuzzyCurrentSegment();
            }

            if (closed && junctions.Count != 0 && junctions[0].P != junctions[^1].P)
            {
                junctions[^1] = junctions[^1] with { P = junctions[0].P, W = junctions[0].W };
            }
        }
    }
}
