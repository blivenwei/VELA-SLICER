using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.SegmentVoronoi;
using SlicerNet.Core.Paths;

namespace SlicerNet.Core.Infill;

/// <summary>
/// 3dhoneycomb 稀疏填充（截角八面体密铺的水平切片），照原版逐句翻译〔Lix 3bd21e04 `Fill/Fill3DHoneycomb.cpp`〕：
/// 角度只用 <c>infill_direction</c>（单精度，不逐层交替、不加 π/2）；网格 g 与 z 缩放按原版两轮求（层高固定按 1 mm），包围盒外扩 5·s 并向下对齐到 4g 格；
/// 按 z′ 选竖线列或横线行，三角波 / 截角八面体波的临界点出折线，坐标截断取整；Douglas–Peucker 5·s（mm 数值），多线复制、裁剪、去掉短于 0.8·s 的段，
/// 按原版 chain_or_connect_infill 连接。圆角照原版在简化后逐条施加（<see cref="CornerSmoother"/>）。
/// </summary>
internal static class Honeycomb3DPattern
{
    private const double ScalingFactor = 0.000001;
    private const double AngleEpsilon = 1e-4;

    /// <summary>
    /// 一个连通块的 3dhoneycomb 路径。<paramref name="rings"/> 为该块的裁剪区 C = A ⊖ s/2（外环在前，已简化）；<paramref name="spacingMm"/> 为原版单精度线距 s（mm）；
    /// <paramref name="spacingNm"/> 为连接用线距；<paramref name="density"/> 为单精度密度（0–1）；<paramref name="zMm"/> 为层顶高度（mm）；
    /// <paramref name="angleDeg"/> 为 <c>infill_direction</c>。返回连接后的开放折线（每条 ≥ 2 点）。
    /// </summary>
    internal static List<Point2[]> Generate(
        IReadOnlyList<Point2[]> rings, double spacingMm, long spacingNm, float density, double zMm, double angleDeg, Point2 anchor, long anchorNm, long anchorMaxNm, int lines, CancellationToken ct,
        double smoothFactor = 0, double smoothTolerance = 0)
    {
        lines = Math.Max(1, lines);
        var result = new List<Point2[]>();
        if (rings.Count == 0 || !(density > 0) || !(spacingMm > 0))
        {
            return result;
        }

        // 原版角度为单精度（float(this->angle)）。
        float infillAngle = (float)(angleDeg * Math.PI / 180.0);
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

        (long minX, long minY, long maxX, long maxY) = LixFillFrame.Box(local[0]);
        long expand = (long)(5 * (spacingMm / ScalingFactor));
        minX -= expand;
        minY -= expand;
        maxX += expand;
        maxY += expand;

        // 网格与 z 缩放，运算次序照原版。
        double scaledSpacing = spacingMm / ScalingFactor;
        double zScale = Math.Sqrt(2);
        double gridSize = scaledSpacing * ((zScale + 1.0) / 2.0) * lines / density;
        double layerHeight = 1.0 / ScalingFactor; // 原版固定按 1 mm 层高
        double layersPerModule = Math.Floor((gridSize * 2) / (zScale * layerHeight) + 0.05);
        if (density > 0.42)
        {
            layersPerModule = 2;
            gridSize = scaledSpacing * 1.1 * lines / density;
            zScale = (gridSize * 2) / (layersPerModule * layerHeight);
        }
        else
        {
            if (layersPerModule < 2)
            {
                layersPerModule = 2;
            }

            zScale = (gridSize * 2) / (layersPerModule * layerHeight);
            gridSize = scaledSpacing * ((zScale + 1.0) / 2.0) * lines / density;
            layersPerModule = Math.Floor((gridSize * 2) / (zScale * layerHeight) + 0.05);
            if (layersPerModule < 2)
            {
                layersPerModule = 2;
            }

            zScale = (gridSize * 2) / (layersPerModule * layerHeight);
        }

        if (!(gridSize > 0) || !double.IsFinite(gridSize))
        {
            return result;
        }

        // 包围盒并入对齐到 4g 格的左下角（原版 Point(double, double) 四舍五入）。
        long grid4 = RoundAway(gridSize * 4);
        minX = Math.Min(minX, LixFillFrame.AlignToGrid(minX, grid4, 0));
        minY = Math.Min(minY, LixFillFrame.AlignToGrid(minY, grid4, 0));

        double simplifyTolerance = 5 * spacingMm; // 原版 pl.simplify(5 * spacing)：spacing 为 mm 数值，按缩放坐标用
        var polylines = new List<Point2[]>();
        foreach (Point2[] pl in MakeGrid((zMm / ScalingFactor) * zScale, gridSize, maxX - minX, maxY - minY))
        {
            ct.ThrowIfCancellationRequested();
            for (int i = 0; i < pl.Length; i++)
            {
                pl[i] = new Point2(pl[i].X + minX, pl[i].Y + minY);
            }

            // 八面体波的圆角（退化为直线的层无角可圆）〔Lix 3bd21e04 `Fill/Fill3DHoneycomb.cpp`〕。
            polylines.Add(CornerSmoother.SmoothPolyline(GyroidOptimized.DouglasPeucker(pl, simplifyTolerance), smoothFactor, smoothTolerance));
        }

        polylines = MultilineFill.Apply(polylines, lines, spacingNm, ct);
        PolylineSet clipped = RegionOps.ClipPolylines(PolylineInput.FromLines(polylines), RingInput.FromRings(local), FillRule.NonZero, ClipKeep.Inside, new RegionOptions());
        var kept = new List<Point2[]>(clipped.Count);
        double minLength = 0.8 * spacingMm / ScalingFactor; // 原版 scale_(0.8 * spacing)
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

        // 原版 chain_or_connect_infill：锚长上限 < 0.05 mm（dont_connect）时只串接不连接；否则锚长先截到上限再连接〔Lix FillBase.cpp〕。
        IEnumerable<Point2[]> connected = anchorMaxNm < 50_000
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

    /// <summary>原版 triWave：周期 2g、幅度 g/2；t 存为单精度后取小数。</summary>
    private static double TriWave(double pos, double gridSize)
    {
        float t = (float)((pos / (gridSize * 2.0)) + 0.25);
        t -= (int)t;
        return ((1.0 - Math.Abs((t * 8.0) - 4.0)) * (gridSize / 4.0)) + (gridSize / 4.0);
    }

    private static double TroctWave(double pos, double gridSize, double zPos)
    {
        double zCycle = TriWave(zPos, gridSize);
        double perpOffset = zCycle / 2;
        double y = TriWave(pos, gridSize);
        return Math.Abs(y) > Math.Abs(perpOffset) ? Sgn(y) * perpOffset : y * Sgn(perpOffset);
    }

    private static int Sgn(double v) => (v > 0 ? 1 : 0) - (v < 0 ? 1 : 0);

    private static double[] CriticalPoints(double zPos, double gridSize)
    {
        double perpOffset = Math.Abs(TriWave(zPos, gridSize) / 2.0);
        double normalisedOffset = perpOffset / gridSize;
        return normalisedOffset > 0
            ? [0.0, gridSize * (0.0 + normalisedOffset), gridSize * (1.0 - normalisedOffset), gridSize * (1.0 + normalisedOffset), gridSize * (2.0 - normalisedOffset)]
            : [0.0];
    }

    /// <summary>原版 colinearPoints（baseLocation 恒 0）。</summary>
    private static List<double> ColinearPoints(double gridSize, double[] critPoints, ulong gridLength)
    {
        var points = new List<double> { 0 };
        for (double cLoc = 0; cLoc < gridLength; cLoc += gridSize * 2)
        {
            for (int pi = 0; pi < critPoints.Length; pi++)
            {
                points.Add(0 + cLoc + critPoints[pi]);
            }
        }

        points.Add(gridLength);
        return points;
    }

    /// <summary>原版 perpendPoints（baseLocation 恒 0；offsetBase 为 size_t，截断）。</summary>
    private static List<double> PerpendPoints(double zPos, double gridSize, double[] critPoints, ulong gridLength, ulong offsetBase, double perpDir)
    {
        var points = new List<double> { offsetBase };
        for (double cLoc = 0; cLoc < gridLength; cLoc += gridSize * 2)
        {
            for (int pi = 0; pi < critPoints.Length; pi++)
            {
                double offset = TroctWave(critPoints[pi], gridSize, zPos);
                points.Add(offsetBase + (offset * perpDir));
            }
        }

        points.Add(offsetBase);
        return points;
    }

    /// <summary>原版 makeActualGrid + makeGrid：坐标 coord_t(·) 截断。</summary>
    private static List<Point2[]> MakeGrid(double zPos, double gridSize, long boundWidth, long boundHeight)
    {
        ulong boundsX = (ulong)Math.Max(0, boundWidth), boundsY = (ulong)Math.Max(0, boundHeight);
        var result = new List<Point2[]>();
        double[] critPoints = CriticalPoints(zPos, gridSize);
        double zCycle = ((zPos + (gridSize / 2)) % (gridSize * 2.0)) / (gridSize * 2.0); // fmod
        bool printVert = zCycle < 0.5;
        if (printVert)
        {
            int perpDir = -1;
            for (double x = 0; x <= boundsX; x += gridSize, perpDir *= -1)
            {
                Point2[] pl = Zip(PerpendPoints(zPos, gridSize, critPoints, boundsY, (ulong)x, perpDir), ColinearPoints(gridSize, critPoints, boundsY));
                if (perpDir == 1)
                {
                    Array.Reverse(pl);
                }

                result.Add(pl);
            }
        }
        else
        {
            int perpDir = 1;
            for (double y = gridSize; y <= boundsY; y += gridSize, perpDir *= -1)
            {
                Point2[] pl = Zip(ColinearPoints(gridSize, critPoints, boundsX), PerpendPoints(zPos, gridSize, critPoints, boundsX, (ulong)y, perpDir));
                if (perpDir == -1)
                {
                    Array.Reverse(pl);
                }

                result.Add(pl);
            }
        }

        return result;
    }

    private static Point2[] Zip(List<double> x, List<double> y)
    {
        var pl = new Point2[x.Count];
        for (int i = 0; i < pl.Length; i++)
        {
            pl[i] = new Point2((long)x[i], (long)y[i]);
        }

        return pl;
    }

    /// <summary>原版 <c>MultiPoint::rotate</c>（绕原点）：四舍五入（远离 0）。</summary>
    private static Point2 Rotate(Point2 p, double c, double s)
    {
        double x = p.X, y = p.Y;
        return new Point2(RoundAway((c * x) - (s * y)), RoundAway((c * y) + (s * x)));
    }

    private static long RoundAway(double v) => MedialAxisGeometry.RoundHalfAway(v); // 原版 std::round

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
