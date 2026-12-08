using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.Paths;

/// <summary>
/// 避免跨墙空驶的边界内缩〔照 Lix `GCode/AvoidCrossingPerimeters.cpp` inner_offset〕：逐块变量内缩，
/// 窄处少缩或不缩，块分裂时依次放宽可用宽度门槛，仍不成时取面积最大的一块或保留原块。各块独立求，结果可相交（调用方求并）。
/// 浮点口径照原版：弧长参数与逐点距离为 float，内缩量 float，偏移点按原版 add_offset_point 取整。
/// </summary>
internal static class CrossingInnerOffset
{
    private const long ScaledEpsilon = 100;                // SCALED_EPSILON（1e-4 mm）
    private const long HoleKeepShrinkNm = 100_000;         // 孔内缩 0.1 mm 后为空即去掉
    private const double MaxResampleNm = 500_000;          // 重采样最长 0.5 mm
    private const double MinBlockBoxNm = 100_000;          // 外包盒面积 < (0.1 mm)² 的块不处理

    /// <summary>
    /// 对 <paramref name="blocks"/> 的各块内缩 <paramref name="offsetNm"/>，返回各块结果的环（外轮廓逆时针、孔顺时针；顺序同输入）。
    /// 未处理的块（小块、各门槛都分裂而无结果）为重采样后的原环。各块结果可相交，调用方按非零规则求并。
    /// </summary>
    public static List<Point2[]> Apply(PolygonSet blocks, double offsetNm)
    {
        ArgumentNullException.ThrowIfNull(blocks);
        double[] widths = [offsetNm / 2.0, offsetNm, (2.0 * offsetNm) + ScaledEpsilon];
        var result = new List<Point2[]>(blocks.Count);
        for (int b = 0; b < blocks.Count; b++)
        {
            Polygon block = blocks[b];
            // 去掉内缩 0.1 mm 后为空的孔（太窄的孔）。
            var rings = new List<Point2[]> { Resample(block.Outer.ToArray(), offsetNm / 2.0) };
            for (int h = 0; h < block.HoleCount; h++)
            {
                Point2[] hole = block.Hole(h).ToArray();
                PolygonSet shrunk = RegionOps.Offset(RingInput.FromRings([Reversed(hole)]), -HoleKeepShrinkNm, new OffsetOptions { MiterLimit = 3.0 });
                if (shrunk.Count > 0)
                {
                    rings.Add(Resample(hole, offsetNm / 2.0));
                }
            }

            result.AddRange(Block(rings, offsetNm, widths));
        }

        return result;
    }

    private static List<Point2[]> Block(List<Point2[]> rings, double offsetNm, double[] widths)
    {
        List<Point2[]> original = rings;
        long minX = long.MaxValue, minY = long.MaxValue, maxX = long.MinValue, maxY = long.MinValue;
        foreach (Point2 p in rings[0])
        {
            minX = Math.Min(minX, p.X);
            minY = Math.Min(minY, p.Y);
            maxX = Math.Max(maxX, p.X);
            maxY = Math.Max(maxY, p.Y);
        }

        double sx = (double)(maxX - minX + (2 * ScaledEpsilon));
        double sy = (double)(maxY - minY + (2 * ScaledEpsilon));
        if (sx * sy < MinBlockBoxNm * MinBlockBoxNm)
        {
            return original;
        }

        Point2[][] ringArr = [.. rings];
        var grid = new CrossingEdgeGrid(ringArr);
        var param = new float[ringArr.Length][];
        for (int r = 0; r < ringArr.Length; r++)
        {
            param[r] = Params(ringArr[r]);
        }

        for (int wi = 0; wi < widths.Length; wi++)
        {
            double w = widths[wi];
            double searchRadius = 2.0 * (offsetNm + w);
            var contours = new List<Point2[]>();
            var holes = new List<Point2[]>();
            for (int r = 0; r < ringArr.Length; r++)
            {
                float[] dist = ContourDistance(grid, param[r], r, ringArr[r], offsetNm, searchRadius);
                var deltas = new double[dist.Length];
                for (int k = 0; k < dist.Length; k++)
                {
                    float d = dist[k];
                    float delta = d < w ? 0.0f : d > w + (2.0 * offsetNm) ? -(float)offsetNm : -(d - (float)w) / 2.0f;
                    deltas[k] = delta;
                }

                Point2[] path = ElephantFootCompensation.MiteredOffset(ringArr[r], deltas);
                if (path.Length >= 3)
                {
                    (r == 0 ? contours : holes).Add(path);
                }
            }

            List<Polygon> parts = VariableOffsetInner(contours, holes);
            if (parts.Count == 1 && parts[0].HoleCount == ringArr.Length - 1)
            {
                return [.. parts[0].Rings()];
            }

            if (wi + 1 < widths.Length)
            {
                continue;
            }

            if (parts.Count == 1)
            {
                return [.. parts[0].Rings()];
            }

            if (parts.Count > 1)
            {
                int best = 0;
                double bestArea = Area(parts[0]);
                for (int i = 1; i < parts.Count; i++)
                {
                    double a = Area(parts[i]);
                    if (bestArea < a)
                    {
                        bestArea = a;
                        best = i;
                    }
                }

                return [.. parts[best].Rings()];
            }
        }

        return original;
    }

    // 原版 variable_offset_inner_ex：外轮廓偏移路径取负绕数修正后的正部（fix_after_inner_offset），孔逐个取外偏修正（fix_after_outer_offset），再相减。
    private static List<Polygon> VariableOffsetInner(List<Point2[]> contours, List<Point2[]> holes)
    {
        PolygonSet contour = contours.Count == 0 ? PolygonSet.Empty : RegionOps.Union(RingInput.FromRings(contours), FillRule.Positive, new RegionOptions());
        PolygonSet result = contour;
        if (holes.Count > 0 && contour.Count > 0)
        {
            PolygonSet holeSet = RegionOps.Union(RingInput.FromRings(holes), FillRule.Negative, new RegionOptions());
            result = RegionOps.Difference(RingInput.FromSet(contour), FillRule.NonZero, RingInput.FromSet(holeSet), FillRule.NonZero, new RegionOptions());
        }

        var list = new List<Polygon>(result.Count);
        for (int i = 0; i < result.Count; i++)
        {
            list.Add(result[i]);
        }

        return list;
    }

    private static double Area(Polygon p)
    {
        double a = (double)Predicates.SignedArea2(p.Outer) / 2;
        for (int h = 0; h < p.HoleCount; h++)
        {
            a += (double)Predicates.SignedArea2(p.Hole(h)) / 2;
        }

        return a;
    }

    private static Point2[] Reversed(Point2[] ring)
    {
        var r = (Point2[])ring.Clone();
        Array.Reverse(r);
        return r;
    }

    /// <summary>原版 resample_polygon：每条边在距两端顶点 <paramref name="fromVertex"/> 处各加一点，中段长于 0.5 mm 时再等分；坐标向零截断。</summary>
    internal static Point2[] Resample(Point2[] ring, double fromVertex)
    {
        var output = new List<Point2>(ring.Length * 3);
        int n = ring.Length;
        for (int i = 0; i < n; i++)
        {
            Point2 p1 = ring[i];
            Point2 p2 = ring[i + 1 == n ? 0 : i + 1];
            output.Add(p1);
            double vx = p2.X - (double)p1.X;
            double vy = p2.Y - (double)p1.Y;
            double len = Math.Sqrt((vx * vx) + (vy * vy));
            if (len == 0)
            {
                continue;
            }

            long ox = (long)(vx / len * fromVertex);
            long oy = (long)(vy / len * fromVertex);
            if (len > 2 * fromVertex && (ox != 0 || oy != 0))
            {
                var first = new Point2(p1.X + ox, p1.Y + oy);
                output.Add(first);
                double nx = p2.X - p1.X - (2.0 * ox);
                double ny = p2.Y - p1.Y - (2.0 * oy);
                double nlen = Math.Sqrt((nx * nx) + (ny * ny));
                if (nlen > MaxResampleNm)
                {
                    long parts = (long)Math.Ceiling(nlen / MaxResampleNm);
                    for (long k = 1; k < parts; k++)
                    {
                        double t = (double)k / parts;
                        output.Add(new Point2((long)(first.X + (nx * t)), (long)(first.Y + (ny * t))));
                    }
                }

                output.Add(new Point2(p2.X - ox, p2.Y - oy));
            }
        }

        return [.. output];
    }

    /// <summary>原版 precompute_polygon_distances：各顶点的累计弧长（float），末元素为周长。</summary>
    internal static float[] Params(Point2[] ring)
    {
        int n = ring.Length;
        var d = new float[n + 1];
        for (int i = 1; i < n; i++)
        {
            d[i] = d[i - 1] + (float)Dist(ring[i], ring[i - 1]);
        }

        d[n] = d[n - 1] + (float)Dist(ring[n - 1], ring[0]);
        return d;
    }

    private static double Dist(Point2 a, Point2 b)
    {
        double dx = a.X - (double)b.X;
        double dy = a.Y - (double)b.Y;
        return Math.Sqrt((dx * dx) + (dy * dy));
    }

    // 原版 contour_distance（AvoidCrossingPerimeters 版）：每点向内到最近边界的距离，同一环上沿环太近的边不算，近处只在沿环明显绕远时才算；不超过搜索半径。
    private static float[] ContourDistance(CrossingEdgeGrid grid, float[] param, int ringIndex, Point2[] ring, double compensation, double searchRadius)
    {
        int n = ring.Length;
        if (n <= 2)
        {
            return new float[n];
        }

        double acceptAlong = 0.5 * compensation * Math.PI;
        double reject = searchRadius;
        long rv = (long)searchRadius;
        var output = new float[n];
        for (int k = 0; k < n; k++)
        {
            Point2 pt = ring[k];
            Point2 prev = ring[k == 0 ? n - 1 : k - 1];
            Point2 next = ring[k + 1 == n ? 0 : k + 1];
            double v1x = pt.X - (double)prev.X, v1y = pt.Y - (double)prev.Y;
            double v2x = next.X - (double)pt.X, v2y = next.Y - (double)pt.Y;
            double inX = -v1y - v2y, inY = v1x + v2x;
            bool found = false;
            double best = double.MaxValue;
            foreach (int e in grid.EdgesInBox(pt.X - rv, pt.Y - rv, pt.X + rv, pt.Y + rv))
            {
                (Point2 a, Point2 b) = grid.Segment(e);
                double vx = b.X - (double)a.X, vy = b.Y - (double)a.Y;
                double ax = pt.X - (double)a.X, ay = pt.Y - (double)a.Y;
                double l2 = (vx * vx) + (vy * vy);
                double t = l2 == 0.0 ? 0.0 : Math.Clamp(((ax * vx) + (ay * vy)) / l2, 0.0, 1.0);
                double footX = a.X + (t * vx), footY = a.Y + (t * vy);
                double bx = footX - pt.X, by = footY - pt.Y;
                double dist = Math.Sqrt((bx * bx) + (by * by));
                if ((found && dist >= best) || (inX * bx) + (inY * by) <= 0)
                {
                    continue;
                }

                bool accept = true;
                if (grid.RingOf(e) == ringIndex)
                {
                    int ipt = grid.LineOf(e);
                    double lo = param[k];
                    double hi = t * Math.Sqrt(l2);
                    double end = param[n];
                    if (ipt + 1 < n)
                    {
                        hi += param[ipt];
                    }

                    if (lo > hi)
                    {
                        (lo, hi) = (hi, lo);
                    }

                    double along = Math.Min(hi - lo, lo + end - hi);
                    if (along < acceptAlong)
                    {
                        accept = false;
                    }
                    else if (dist < reject + ScaledEpsilon)
                    {
                        bool inside = t == 0.0 ? InsideCorner(ring, ipt, pt)
                            : t == 1.0 ? InsideCorner(ring, ipt + 1 == n ? 0 : ipt + 1, pt)
                            : LeftOf(ring[ipt], ring[ipt + 1 == n ? 0 : ipt + 1], pt);
                        accept = inside && along > 0.6 * Math.PI * dist;
                    }
                }

                if (accept)
                {
                    best = dist;
                    found = true;
                }
            }

            output[k] = (float)(found ? Math.Min(best, searchRadius) : searchRadius);
        }

        return output;
    }

    private static bool InsideCorner(Point2[] ring, int i, Point2 opposite)
    {
        int n = ring.Length;
        Point2 prev = ring[i == 0 ? n - 1 : i - 1];
        Point2 cur = ring[i];
        Point2 next = ring[i + 1 == n ? 0 : i + 1];
        double v1x = cur.X - (double)prev.X, v1y = cur.Y - (double)prev.Y;
        double v2x = next.X - (double)cur.X, v2y = next.Y - (double)cur.Y;
        bool left1 = Cross(v1x, v1y, opposite.X - (double)prev.X, opposite.Y - (double)prev.Y) > 0;
        bool left2 = Cross(v2x, v2y, opposite.X - (double)cur.X, opposite.Y - (double)cur.Y) > 0;
        return Cross(v1x, v1y, v2x, v2y) > 0 ? left1 && left2 : left1 || left2;
    }

    private static bool LeftOf(Point2 a, Point2 b, Point2 p) => Cross(b.X - (double)a.X, b.Y - (double)a.Y, p.X - (double)a.X, p.Y - (double)a.Y) > 0;

    private static double Cross(double ax, double ay, double bx, double by) => (ax * by) - (ay * bx);
}
