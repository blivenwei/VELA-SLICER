using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Infill;
using C1 = SlicerNet.Core.Geo.Region.Clipper.Clipper1;

namespace SlicerNet.Core.Support;

/// <summary>
/// 支撑基体写法，照原版 <c>FillSupportBase::fill_surface</c> 的行为〔Lix 3bd21e04 Fill/FillRectilinear.cpp、Fill/FillBase.cpp〕：填充角 α = float(角)
/// + float(π/2)（不交替）；
/// 每个连通块绕线位原点（原版物体坐标原点：普通支撑为实例锚点 P_I，树为 (0,0)）旋转 −α，按原版整数规则内缩、取竖线、与边界求交，经 <see cref="BoundaryConnect.ConnectBaseSupport"/> 连接后转回
/// +α。
/// 单精度 / 向零截断处照原版。与原版的差异：原版旋转前先做 remove_sticks，本引擎的区域来自布尔管线的规范输出、不含零宽尖刺，故不做（结果相同）。
/// 照原版边界只 ⊖ s/2，不另裁到"块 ⊖ 半个线宽"。
/// </summary>
internal static class SupportBaseFill
{
    internal static List<Point2[]> Lines(SupportGeo g, PolygonSet area, double angleDeg, double spacingMm, double density, Point2 origin, bool pieceGrid = false)
    {
        var result = new List<Point2[]>();
        float d = (float)density;
        if (area.Count == 0 || !(d > 0))
        {
            return result;
        }

        float angle = LixFillFrame.Angle(angleDeg, alternate: false, 0);
        double spacingScaled = spacingMm / Walls.WallSpacing.ScalingFactor; // 原版 scale_(spacing)，spacing 为 double
        long lineSpacing = (long)(spacingScaled / d);
        long inset = (long)(float)((0.0 - (0.5 * spacingMm)) / Walls.WallSpacing.ScalingFactor); // 原版 ExPolygonWithOffset 的 coord_t aoffset1
        if (lineSpacing <= 0)
        {
            return result;
        }

        for (int q = 0; q < area.Count; q++)
        {
            g.Infill.Cancellation.ThrowIfCancellationRequested();
            List<Point2[]> rings = LixFillFrame.RotatedRings(area[q], -(double)angle, origin);
            (long minX, long minY, long maxX, long maxY) = LixFillFrame.Box(rings[0]);
            var holes = new List<List<C1.IntPoint>>(rings.Count - 1);
            for (int h = 1; h < rings.Count; h++)
            {
                holes.Add(Geo.Region.Clipper.Clipper1Ops.ToPath(rings[h]));
            }

            var paths = new List<List<C1.IntPoint>>();
            if (inset == 0)
            {
                paths.Add(Geo.Region.Clipper.Clipper1Ops.ToPath(rings[0]));
                paths.AddRange(holes);
            }
            else if (!Geo.Region.Clipper.Clipper1Ops.OffsetOneEx(Geo.Region.Clipper.Clipper1Ops.ToPath(rings[0]), holes, inset, C1.JoinType.jtMiter, 3.0, paths))
            {
                continue;
            }

            var c = new List<Point2[]>(paths.Count);
            var contours = new List<C1.IntPoint[]>(paths.Count);
            foreach (List<C1.IntPoint> path in paths)
            {
                var ring = new Point2[path.Count];
                for (int i = 0; i < ring.Length; i++)
                {
                    ring[i] = new Point2(path[i].X, path[i].Y);
                }

                c.Add(ring);
                contours.Add([.. path]);
            }

            // 交点不成对时该块不出线（原版 InfillFailedException 被上层捕获）。
            long gridBase = pieceGrid ? PieceGridBase(area[q], angle, origin) : 0;
            long x0 = Math.Min(minX, LixFillFrame.AlignToGrid(minX, lineSpacing, gridBase));
            long n = (maxX - x0 + lineSpacing - 1) / lineSpacing;
            if (n <= 0)
            {
                continue;
            }

            List<LixMultilines.Hit>[]? vlines = LixMultilines.Slice(contours, (int)n, x0, lineSpacing);
            if (vlines is null)
            {
                continue;
            }

            var segs = new List<Point2[]>();
            for (int i = 0; i < vlines.Length; i++)
            {
                long x = x0 + (i * lineSpacing);
                if (x < minX)
                {
                    continue;
                }

                if (x > maxX)
                {
                    break;
                }

                List<LixMultilines.Hit> hits = vlines[i];
                for (int k = 0; k < hits.Count;)
                {
                    LixMultilines.Hit low = hits[k++];
                    if (!low.Low || k >= hits.Count)
                    {
                        continue;
                    }

                    LixMultilines.Hit high = hits[k];
                    if (!high.Low)
                    {
                        segs.Add([new Point2(x, low.Pos()), new Point2(x, high.Pos())]);
                        k++;
                    }
                }
            }

            foreach (Point2[] pl in BoundaryConnect.ConnectBaseSupport(segs, c, spacingScaled, d))
            {
                result.Add(RotateBack(pl, angle, origin));
            }
        }

        return result;
    }

    /// <summary>原版转回：<c>cos(rotate_vector.first)</c> 的实参为 float，取 float 重载（单精度 cos / sin，再按 double 用），逐点 round（远离零）
    /// 〔Lix 3bd21e04 FillRectilinear.cpp〕。</summary>
    private static Point2[] RotateBack(Point2[] pts, float angle, Point2 origin)
    {
        double c = MathF.Cos(angle), s = MathF.Sin(angle);
        var r = new Point2[pts.Length];
        for (int i = 0; i < pts.Length; i++)
        {
            double x = pts[i].X, y = pts[i].Y;
            r[i] = new Point2(Geo.SegmentVoronoi.MedialAxisGeometry.RoundHalfAway((c * x) - (s * y)) + origin.X, Geo.SegmentVoronoi.MedialAxisGeometry.RoundHalfAway((c * y) + (s * x)) + origin.Y);
        }

        return r;
    }

    /// <summary>块自身的网格基准（<paramref name="pieceGrid"/>）：填充器未设包围盒时，原版 <c>_infill_direction</c> 取该块外轮廓包围盒中心（物体坐标，整数除法向零截断）转 −α 后作
    /// <c>align_to_grid</c> 的基准〔Lix 3bd21e04 Fill/FillBase.cpp〕。有机树尖端采样用。</summary>
    private static long PieceGridBase(Polygon piece, float angle, Point2 origin)
    {
        long minX = long.MaxValue, minY = long.MaxValue, maxX = long.MinValue, maxY = long.MinValue;
        foreach (Point2 p in piece.Outer)
        {
            minX = Math.Min(minX, p.X - origin.X);
            minY = Math.Min(minY, p.Y - origin.Y);
            maxX = Math.Max(maxX, p.X - origin.X);
            maxY = Math.Max(maxY, p.Y - origin.Y);
        }

        var center = new Point2(((minX + maxX) / 2) + origin.X, ((minY + maxY) / 2) + origin.Y);
        return LixFillFrame.Rotate([center], -(double)angle, origin)[0].X;
    }
}
