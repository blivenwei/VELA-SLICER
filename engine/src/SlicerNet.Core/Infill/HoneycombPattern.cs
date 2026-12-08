using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.SegmentVoronoi;
using SlicerNet.Core.Paths;

namespace SlicerNet.Core.Infill;

/// <summary>
/// honeycomb 稀疏填充，照原版逐句翻译〔Lix 3bd21e04 `Fill/FillHoneycomb.cpp` _fill_surface_single；`Fill/FillHoneycomb.hpp` _layer_angle〕：
/// 六边形参数与填充角 θ = float(α) + float(π/3)·(L mod 3) + float(π/2)（L 为层号 / 合层组号）全部按单精度求；块外环包围盒四角绕六边形中心转 θ 后取包围盒，
/// 左下角向下对齐到 (2d, 3a) 格，每两列 d 出一条蛇形折线，转回 −θ、Douglas–Peucker 5·s（s 为 mm 数值，约 2 nm），多线复制、裁剪到块（不去短段），
/// 按原版 chain_or_connect_infill 连接。坐标系：原版为物体坐标（原点为物体中心）；本引擎以实例锚点 P_I 为原点，生成前减、连接后加。
/// 圆角（<c>sparse_infill_smooth_factor</c>）照原版在简化后、裁剪前逐条施加（<see cref="CornerSmoother"/>）。
/// </summary>
internal static class HoneycombPattern
{
    private const double ScalingFactor = 0.000001;

    /// <summary>
    /// 一个连通块的 honeycomb 路径。<paramref name="rings"/> 为该块的裁剪区 C = A ⊖ s/2（外环在前，已简化）；<paramref name="spacingMm"/> 为原版单精度线距 s（mm）；
    /// <paramref name="spacingNm"/> 为连接用线距；<paramref name="density"/> 为单精度密度（0–1）；<paramref name="angleDeg"/> 为 <c>infill_direction</c>；
    /// <paramref name="layerIndex"/> 为方向交替用层号（合层时为组号）。返回连接后的开放折线（每条 ≥ 2 点）。
    /// </summary>
    internal static List<Point2[]> Generate(
        IReadOnlyList<Point2[]> rings, double spacingMm, long spacingNm, float density, double angleDeg, int layerIndex, Point2 anchor, long anchorNm, long anchorMaxNm, int lines, CancellationToken ct,
        double smoothFactor = 0, double smoothTolerance = 0)
    {
        lines = Math.Max(1, lines);
        var result = new List<Point2[]>();
        if (rings.Count == 0 || !(density > 0) || !(spacingMm > 0))
        {
            return result;
        }

        // 六边形参数〔FillHoneycomb.cpp〕。
        long minSpacing = (long)(spacingMm / ScalingFactor) * lines;
        long distance = (long)((float)minSpacing / density);
        long hexSide = (long)(distance / (Math.Sqrt(3) / 2));
        long hexWidth = distance * 2;
        long hexHeight = hexSide * 2;
        long patternHeight = hexHeight + hexSide;
        long yShort = (long)(distance * Math.Sqrt(3) / 3);
        long xOffset = minSpacing / 2;
        long yOffset = (long)(xOffset * Math.Sqrt(3) / 3);
        var hexCenter = new Point2(hexWidth / 2, hexSide);
        if (distance <= 0 || hexSide <= 0)
        {
            return result;
        }

        // 填充角〔FillBase.cpp _infill_direction；FillHoneycomb.hpp〕：全部单精度累加。
        float theta = (float)(angleDeg * Math.PI / 180.0);
        theta += (float)(Math.PI / 3.0) * (layerIndex % 3);
        theta += (float)(Math.PI / 2.0);

        var local = new List<Point2[]>(rings.Count);
        foreach (Point2[] r in rings)
        {
            var q = new Point2[r.Length];
            for (int i = 0; i < r.Length; i++)
            {
                q[i] = new Point2(r[i].X - anchor.X, r[i].Y - anchor.Y);
            }

            local.Add(q);
        }

        // 外环包围盒绕六边形中心旋转后取包围盒，再并入对齐到 (2d, 3a) 格的左下角〔FillHoneycomb.cpp〕。
        (long bx0, long by0, long bx1, long by1) = LixFillFrame.Box(local[0]);
        Point2[] bbPoly = RotateAbout([new Point2(bx0, by0), new Point2(bx1, by0), new Point2(bx1, by1), new Point2(bx0, by1)], theta, hexCenter);
        (long minX, long minY, long maxX, long maxY) = LixFillFrame.Box(bbPoly);
        minX = Math.Min(minX, LixFillFrame.AlignToGrid(minX, hexWidth, 0));
        minY = Math.Min(minY, LixFillFrame.AlignToGrid(minY, patternHeight, 0));

        double simplifyTolerance = 5 * spacingMm; // 原版 p.simplify(5 * spacing)：spacing 为 mm 数值，按缩放坐标用（约 2 nm）
        long yStep = yShort + hexSide + yShort + hexSide;
        var all = new List<Point2[]>();
        long x = minX;
        var p = new List<Point2>();
        while (x <= maxX)
        {
            ct.ThrowIfCancellationRequested();
            p.Clear();
            long ax0 = x + xOffset, ax1 = x + distance - xOffset;
            for (int i = 0; i < 2; ++i)
            {
                p.Reverse(); // 前半条倒过来
                for (long y = minY; y <= maxY; y += yStep)
                {
                    p.Add(new Point2(ax1, y + yOffset));
                    p.Add(new Point2(ax0, y + yShort - yOffset));
                    p.Add(new Point2(ax0, y + yShort + hexSide + yOffset));
                    p.Add(new Point2(ax1, y + yShort + hexSide + yShort - yOffset));
                    p.Add(new Point2(ax1, y + yShort + hexSide + yShort + hexSide + yOffset));
                }

                ax0 += distance;
                ax1 += distance;
                (ax0, ax1) = (ax1, ax0); // 对称图案
                x += distance;
            }

            Point2[] rotated = RotateAbout(p.ToArray(), -theta, hexCenter);
            // 六边形格的圆角，裁剪前施加，曲线与尖角一样被边界截断〔Lix 3bd21e04 `Fill/FillHoneycomb.cpp`〕。
            all.Add(CornerSmoother.SmoothPolyline(GyroidOptimized.DouglasPeucker(rotated, simplifyTolerance), smoothFactor, smoothTolerance));
        }

        all = MultilineFill.Apply(all, lines, spacingNm, ct);
        PolylineSet clipped = RegionOps.ClipPolylines(PolylineInput.FromLines(all), RingInput.FromRings(local), FillRule.NonZero, ClipKeep.Inside, new RegionOptions());
        var kept = new List<Point2[]>(clipped.Count);
        for (int i = 0; i < clipped.Count; i++)
        {
            Point2[] l = clipped[i].ToArray();
            if (l.Length >= 2)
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
        foreach (Point2[] l in connected)
        {
            var back = new Point2[l.Length];
            for (int i = 0; i < l.Length; i++)
            {
                back[i] = new Point2(l[i].X + anchor.X, l[i].Y + anchor.Y);
            }

            result.Add(back);
        }

        return result;
    }

    /// <summary>原版 <c>MultiPoint::rotate(angle, center)</c>〔MultiPoint.cpp〕：round(c_x + cos·v_x − sin·v_y)、round(c_y + cos·v_y +
    /// sin·v_x)，四舍五入远离 0。</summary>
    private static Point2[] RotateAbout(Point2[] pts, double angle, Point2 center)
    {
        double s = Math.Sin(angle), c = Math.Cos(angle);
        var r = new Point2[pts.Length];
        for (int i = 0; i < pts.Length; i++)
        {
            long vx = pts[i].X - center.X, vy = pts[i].Y - center.Y;
            r[i] = new Point2(
                MedialAxisGeometry.RoundHalfAway(center.X + (c * vx) - (s * vy)),
                MedialAxisGeometry.RoundHalfAway(center.Y + (c * vy) + (s * vx)));
        }

        return r;
    }
}
