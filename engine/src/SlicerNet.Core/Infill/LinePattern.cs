using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Paths;

namespace SlicerNet.Core.Infill;

/// <summary>
/// 稀疏 <c>line</c>，照参照实现自行实现〔照 Lix FillLine.cpp、FillLine.hpp〕：
/// 旋转系中最小线距 m = s_f，线距 L = ⌊m ÷ 密度⌋，摆幅 o = L − m，对角阈 2L；自左向右每隔 L 一条竖线，奇数号线斜 ±o；
/// 裁剪到块 ⊕ 0.02 mm（miter），每段两端延 ⌊0.3·m + 0.5⌋（float）；chain_polylines 串接，末点与首点 |Δx| ∈ [L − o − 1 µm, L + o + 1 µm]、|Δy| ≤ 2L 且连线在块 ⊕ m/2 内时并成一条。
/// 密度 &gt; 99.99%（float）时照原版调整线距（_adjust_solid_spacing，最多放大 20%），不并对齐格栅；摆幅与对角阈仍按调整前线距。
/// 稀疏密度 100% 本引擎判不支持（INFILL_DENSITY_FULL）。
/// </summary>
internal static class LinePattern
{
    private const long ScaledEpsilon = 100;

    internal static List<Point2[]> Generate(InfillGeometry geo, PolygonSet area, in InfillParameters p, Point2 anchor, long sf)
    {
        var result = new List<Point2[]>();
        float density = (float)(0.01 * p.DensityPercent); // 原版 FillParams::density 为 float
        if (!(density > 0.0001f))
        {
            return result;
        }

        float angle = LixFillFrame.Angle(p.SparseAngleDeg, alternate: !p.SparseFixedAngle, p.AngleLayer); // 模板非空不交替
        PolygonSet shrunk = geo.OffsetMiter(area, -(long)Numerics.Rounding.HalfUp(sf, 2));
        long minSpacing = sf;
        long lineSpacing = (long)(minSpacing / (double)density);
        long diagonal = lineSpacing * 2;
        long osc = lineSpacing - minSpacing;
        long extra = (long)MathF.Floor((minSpacing * 0.3f) + 0.5f);
        for (int q = 0; q < shrunk.Count; q++)
        {
            geo.Cancellation.ThrowIfCancellationRequested();
            List<Point2[]> rings = LixFillFrame.RotatedRings(shrunk[q], -(double)angle, anchor);
            (long minX, long minY, long maxX, long maxY) = LixFillFrame.Box(rings[0]);
            long step = lineSpacing;
            if (density > 0.9999f)
            {
                step = AdjustSolidSpacing(maxX - minX, lineSpacing);
            }
            else
            {
                minX = Math.Min(minX, LixFillFrame.AlignToGrid(minX, lineSpacing, 0)); // 参考点为物体中心（本坐标系原点），旋转后仍为原点
                minY = Math.Min(minY, LixFillFrame.AlignToGrid(minY, lineSpacing, 0));
            }

            var lines = new List<Point2[]>();
            long xMax = maxX + ScaledEpsilon;
            for (long x = minX; x <= xMax; x += step)
            {
                long o = (lines.Count & 1) == 1 ? osc : 0;
                lines.Add([new Point2(x - o, minY), new Point2(x + o, maxY)]);
            }

            List<Point2[]> pieces = geo.ClipLinesInside(lines, geo.OffsetRingsMiter(rings, 20_000));
            foreach (Point2[] pl in pieces)
            {
                int a = 0, b = pl.Length - 1;
                if (pl[a].Y > pl[b].Y)
                {
                    (a, b) = (b, a);
                }

                pl[a] = new Point2(pl[a].X, pl[a].Y - extra);
                pl[b] = new Point2(pl[b].X, pl[b].Y + extra);
            }

            if (pieces.Count == 0)
            {
                continue;
            }

            PolygonSet off = geo.OffsetRingsMiter(rings, minSpacing / 2);
            PolygonSet offFirst = off.Count > 0 ? PolygonSet.Create([off[0]]) : PolygonSet.Empty;
            var outLines = new List<List<Point2>>();
            bool first = true;
            foreach (Point2[] pl in ShortestPath.ChainPolylines(pieces))
            {
                if (!first)
                {
                    List<Point2> end = outLines[^1];
                    Point2 last = end[^1], head = pl[0];
                    long dx = Math.Abs(last.X - head.X), dy = Math.Abs(last.Y - head.Y);
                    if (CanConnect(dx, dy, lineSpacing, osc, diagonal) && geo.ContainsSegment(offFirst, last, head))
                    {
                        end.AddRange(pl);
                        continue;
                    }
                }

                outLines.Add([.. pl]);
                first = false;
            }

            foreach (List<Point2> l in outLines)
            {
                result.Add(LixFillFrame.RotateBack(l, angle, anchor));
            }
        }

        return result;
    }

    internal static long AdjustSolidSpacing(long width, long distance)
    {
        const double Epsilon = 1e-4;
        long intervals = (long)((width - Epsilon) / distance);
        long adjusted = intervals == 0 ? distance : (long)((width - Epsilon) / intervals);
        if (adjusted / (double)distance > 1.2)
        {
            adjusted = (long)Math.Floor((distance * 1.2) + 0.5);
        }

        return adjusted;
    }

    private static bool CanConnect(long dx, long dy, long lineSpacing, long osc, long diagonal)
    {
        const long Tolerance = 10 * ScaledEpsilon;
        return dx >= lineSpacing - osc - Tolerance && dx <= lineSpacing + osc + Tolerance && dy <= diagonal;
    }
}
