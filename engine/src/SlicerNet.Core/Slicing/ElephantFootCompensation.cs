using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.Region.Clipper;
using Clipper1 = SlicerNet.Core.Geo.Region.Clipper.Clipper1;
using SlicerNet.Core.Geo.Simplification;
using SlicerNet.Core.Walls;

namespace SlicerNet.Core.Slicing;

/// <summary>
/// 象脚补偿，照原版行为自写〔Lix ElephantFootCompensation.cpp；ClipperUtils.cpp <c>variable_offset_inner_ex</c>〕：逐块按"可用宽度"变量内缩——宽度不足 w_min 处不缩、足够宽处缩
/// e、其间缩 (宽度 − w_min)/2，带状平滑后按点 miter 内缩；小块与结果分裂的块原样保留。
/// 数值口径同原版：在原版物体坐标系（原点 <c>frameOrigin</c>）里做，宽度、内缩量与带状平滑为单精度（乘加不融合，同比对基准官方 2.4.1 的 Windows MSVC x64 构建），偏移路径修正、去孔与各块合并走 Clipper1。
/// 差异：同环沿环距离用精确弧长；输入简化用 S-GEO-005 简化器（容差 100 nm）。
/// </summary>
internal static class ElephantFootCompensation
{
    private const double ScaledEpsilon = 100;
    private const double ResampleInterval = 500_000;
    private const double SmoothBand = 0.8 * ResampleInterval;
    private const float SmoothStrength = 0.3f;
    private const float SmoothBandF = (float)SmoothBand;
    private const int SmoothIterations = 3;
    private const double ShortestEdgeFactor = 0.005;

    /// <summary>对 <paramref name="input"/> 施加补偿量 <paramref name="compensationNm"/>（&gt; 0）；返回结果与原样保留的块数（小块与分裂块）。</summary>
    /// <remarks><paramref name="frameOrigin"/>：原版物体坐标系原点（<see cref="SlicePlan.FrameOrigin"/>）；补偿在平移后的坐标里做，结果平移回来。</remarks>
    internal static (PolygonSet Result, int Kept) Apply(PolygonSet input, double minWidthNm, double compensationNm, Point2 frameOrigin = default)
    {
        if (input.Count == 0 || !(compensationNm > 0))
        {
            return (input, 0);
        }

        PolygonSet simplified = Shift(Simplify(input), -frameOrigin.X, -frameOrigin.Y);
        var blocks = new List<Polygon>();
        int kept = 0;
        for (int p = 0; p < simplified.Count; p++)
        {
            Polygon block = simplified[p];
            PolygonSet? done = Block(block, minWidthNm, compensationNm);
            if (done is null)
            {
                kept++;
                blocks.Add(block);
            }
            else
            {
                blocks.Add(done[0]);
            }
        }

        // 原版 layerm->slices.set(union_ex(elephant_foot_compensation(...)))〔Lix PrintObjectSlice.cpp〕。
        PolygonSet result = blocks.Count == 0 ? PolygonSet.Empty : Clipper1Ops.UnionEx(PolygonSet.CreateTrusted([.. blocks], null));
        return (Shift(result, frameOrigin.X, frameOrigin.Y), kept);
    }

    private static PolygonSet Shift(PolygonSet s, long dx, long dy)
    {
        if (s.Count == 0 || (dx == 0 && dy == 0))
        {
            return s;
        }

        var polys = new List<(Point2[] Outer, Point2[][] Holes)>(s.Count);
        for (int i = 0; i < s.Count; i++)
        {
            Point2[] T(ReadOnlySpan<Point2> ring)
            {
                var o = new Point2[ring.Length];
                for (int k = 0; k < ring.Length; k++)
                {
                    o[k] = new Point2(ring[k].X + dx, ring[k].Y + dy);
                }

                return o;
            }

            var holes = new Point2[s[i].HoleCount][];
            for (int h = 0; h < holes.Length; h++)
            {
                holes[h] = T(s[i].Hole(h));
            }

            polys.Add((T(s[i].Outer), holes));
        }

        return PolygonSet.Create(polys);
    }

    private static PolygonSet Simplify(PolygonSet input)
    {
        // 精确后端的简化器要求规范输入；多区域时输入来自 Clipper1 闭运算（ClosingClipper1），先规范化。库直调后端照原版直接 Douglas–Peucker。
        if (!GeoBackendSelection.IsLibrary)
        {
            input = RegionOps.Union(RingInput.FromSet(input), FillRule.NonZero, new RegionOptions { AssumeCanonical = false });
        }

        var elements = new List<SimplifyElement>();
        for (int p = 0; p < input.Count; p++)
        {
            foreach (Point2[] r in input[p].Rings())
            {
                elements.Add(SimplifyElement.Ring(r));
            }
        }

        SimplifyResult res = PolylineSimplifier.Simplify(elements, (long)ScaledEpsilon, null, CancellationToken.None);
        return RegionOps.Union(RingInput.FromRings([.. res.Elements]), FillRule.NonZero, new RegionOptions());
    }

    /// <summary>一块的补偿结果；小块或结果不是恰好一块时返回 null（原样保留）。</summary>
    private static PolygonSet? Block(Polygon block, double wMin, double c)
    {
        double wComp = wMin + (2 * c);
        double searchRadius = wComp + (wMin * 0.5);
        ReadOnlySpan<Point2> outer = block.Outer;
        long minX = long.MaxValue, minY = long.MaxValue, maxX = long.MinValue, maxY = long.MinValue;
        foreach (Point2 q in outer)
        {
            minX = Math.Min(minX, q.X);
            minY = Math.Min(minY, q.Y);
            maxX = Math.Max(maxX, q.X);
            maxY = Math.Max(maxY, q.Y);
        }

        double area = (double)Predicates.SignedArea2(outer) / 2;
        for (int h = 0; h < block.HoleCount; h++)
        {
            area += (double)Predicates.SignedArea2(block.Hole(h)) / 2; // 孔为负
        }

        if (maxX - minX < wComp + ScaledEpsilon || maxY - minY < wComp + ScaledEpsilon || area < wComp * wComp * 5)
        {
            return null;
        }

        Point2[][] rings = [.. block.Rings()];
        var tree = new EdgeTree(rings);
        var edgeRing = new List<(int Ring, int Index)>();
        var arc = new double[rings.Length][];
        var perimeter = new double[rings.Length];
        for (int r = 0; r < rings.Length; r++)
        {
            Point2[] ring = rings[r];
            arc[r] = new double[ring.Length];
            double s = 0;
            for (int i = 0; i < ring.Length; i++)
            {
                edgeRing.Add((r, i));
                arc[r][i] = s;
                s += Dist(ring[i], ring[(i + 1) % ring.Length]);
            }

            perimeter[r] = s;
        }

        var contours = new List<Point2[]>();
        var holes = new List<Point2[]>();
        for (int r = 0; r < rings.Length; r++)
        {
            (Point2[] pts, double[] param) = Resample(rings[r], arc[r]);
            if (pts.Length < 3)
            {
                return null;
            }

            // 原版 contour_distance2 输出 float，换算内缩量也在 float 里做（与 double 的 w_min 比较）〔照原版 ElephantFootCompensation.cpp〕。
            var comp = new float[pts.Length];
            for (int k = 0; k < pts.Length; k++)
            {
                float d = (float)Width(tree, edgeRing, rings, arc, perimeter, r, pts, param, k, c, searchRadius);
                comp[k] = d < wMin ? 0f : d > wComp ? -(float)c : -(d - (float)wMin) / 2f;
            }

            SmoothBanded(pts, comp);
            var deltas = new double[pts.Length];
            for (int k = 0; k < pts.Length; k++)
            {
                deltas[k] = comp[k];
            }

            Point2[] path = MiteredOffset(pts, deltas);
            if (r == 0)
            {
                contours.Add(path);
            }
            else
            {
                holes.Add(path);
            }
        }

        return VariableOffsetInnerEx(contours[0], holes);
    }

    /// <summary>
    /// 原版 variable_offset_inner_ex 的布尔部分（Clipper1）〔照 Lix ClipperUtils.cpp〕：外轮廓偏移路径加外框求并（pftNegative、反向输出、去掉第一条即外框），
    /// 孔的偏移路径各自求并（pftNegative），有孔时求差取孔洞树。结果不是恰好一块时返回 null（原版不补偿，原样保留）。
    /// </summary>
    private static PolygonSet? VariableOffsetInnerEx(Point2[] contourPath, List<Point2[]> holePaths)
    {
        var contours = new List<List<Clipper1.IntPoint>>();
        if (contourPath.Length > 0)
        {
            var c = new Clipper1.Clipper();
            List<Clipper1.IntPoint> path = Clipper1Ops.ToPath(contourPath);
            c.AddPath(path, Clipper1.PolyType.ptSubject, true);
            Clipper1.IntRect b = Clipper1.ClipperBase.GetBounds([path]);
            long l = b.left - 10, t = b.top - 10, r = b.right + 10, bo = b.bottom + 10;
            c.AddPath([new(l, bo), new(r, bo), new(r, t), new(l, t)], Clipper1.PolyType.ptSubject, true);
            c.ReverseSolution = true;
            c.Execute(Clipper1.ClipType.ctUnion, contours, Clipper1.PolyFillType.pftNegative, Clipper1.PolyFillType.pftNegative);
            if (contours.Count > 0)
            {
                contours.RemoveAt(0);
            }
        }

        var holes = new List<List<Clipper1.IntPoint>>();
        foreach (Point2[] hp in holePaths)
        {
            if (hp.Length == 0)
            {
                continue;
            }

            var c = new Clipper1.Clipper();
            c.AddPath(Clipper1Ops.ToPath(hp), Clipper1.PolyType.ptSubject, true);
            var sol = new List<List<Clipper1.IntPoint>>();
            c.Execute(Clipper1.ClipType.ctUnion, sol, Clipper1.PolyFillType.pftNegative, Clipper1.PolyFillType.pftNegative);
            holes.AddRange(sol);
        }

        if (holes.Count == 0)
        {
            // 原版逐路径成块：恰好一条路径才算一块。
            return contours.Count == 1 && Clipper1Ops.FromPaths(contours) is { Count: 1 } one ? one : null;
        }

        var d = new Clipper1.Clipper();
        d.AddPaths(contours, Clipper1.PolyType.ptSubject, true);
        d.AddPaths(holes, Clipper1.PolyType.ptClip, true);
        var tree = new Clipper1.PolyTree();
        d.Execute(Clipper1.ClipType.ctDifference, tree, Clipper1.PolyFillType.pftNonZero, Clipper1.PolyFillType.pftNonZero);
        PolygonSet res = Clipper1Ops.FromTree(tree.Childs);
        return res.Count == 1 ? res : null;
    }

    /// <summary>原版 resample_polygon：从末顶点到首顶点的边开始，每边按 ⌈l/0.5 mm⌉ 等分，插值点坐标向零截断；返回点与它在原环上的弧长参数。</summary>
    private static (Point2[] Points, double[] Param) Resample(Point2[] ring, double[] arc)
    {
        int n = ring.Length;
        var pts = new List<Point2>(n);
        var param = new List<double>(n);
        for (int i = 0; i < n; i++)
        {
            int ip = i == 0 ? n - 1 : i - 1;
            Point2 a = ring[ip];
            Point2 b = ring[i];
            double vx = b.X - (double)a.X, vy = b.Y - (double)a.Y;
            double l = Math.Sqrt((vx * vx) + (vy * vy));
            int steps = (int)Math.Ceiling(l / ResampleInterval);
            for (int k = 1; k < steps; k++)
            {
                double f = (double)k / steps;
                pts.Add(new Point2((long)(a.X + (vx * f)), (long)(a.Y + (vy * f))));
                param.Add(arc[ip] + (f * l));
            }

            pts.Add(b);
            param.Add(arc[i]);
        }

        return ([.. pts], [.. param]);
    }

    /// <summary>原版 contour_distance2：内侧最近边界点的距离（不超过搜索半径）。</summary>
    private static double Width(EdgeTree tree, List<(int Ring, int Index)> edgeRing, Point2[][] rings, double[][] arc, double[] perimeter,
        int r, Point2[] pts, double[] param, int k, double c, double searchRadius)
    {
        Point2 p = pts[k];
        Point2 prev = pts[k == 0 ? pts.Length - 1 : k - 1];
        Point2 next = pts[k + 1 == pts.Length ? 0 : k + 1];
        double v1x = p.X - (double)prev.X, v1y = p.Y - (double)prev.Y;
        double v2x = next.X - (double)p.X, v2y = next.Y - (double)p.Y;
        double inX = -v1y - v2y, inY = v1x + v2x;
        double acceptAlong = 0.5 * c * Math.PI;
        bool found = false;
        double best = double.MaxValue;
        foreach (int e in tree.EdgesInBox(p.X - searchRadius, p.Y - searchRadius, p.X + searchRadius, p.Y + searchRadius))
        {
            (int er, int ei) = edgeRing[e];
            Point2[] ring = rings[er];
            Point2 a = ring[ei];
            Point2 b = ring[(ei + 1) % ring.Length];
            double vx = b.X - (double)a.X, vy = b.Y - (double)a.Y;
            double ax = p.X - (double)a.X, ay = p.Y - (double)a.Y;
            double l2 = (vx * vx) + (vy * vy);
            double t = l2 == 0 ? 0 : Math.Clamp(((ax * vx) + (ay * vy)) / l2, 0, 1);
            double fx = a.X + (t * vx), fy = a.Y + (t * vy);
            double bx = fx - p.X, by = fy - p.Y;
            double dist = Math.Sqrt((bx * bx) + (by * by));
            if ((found && dist >= best) || (inX * bx) + (inY * by) <= 0)
            {
                continue;
            }

            if (er == r)
            {
                double lo = param[k];
                double hi = arc[er][ei] + (t * Math.Sqrt(l2));
                double diff = Math.Abs(hi - lo);
                double along = Math.Min(diff, perimeter[er] - diff);
                if (along < acceptAlong)
                {
                    continue;
                }

                if (dist < searchRadius + ScaledEpsilon)
                {
                    bool inside = t == 0 ? InsideCorner(ring, ei, p) : t == 1 ? InsideCorner(ring, (ei + 1) % ring.Length, p) : LeftOf(a, b, p);
                    if (!(inside && along > 0.6 * Math.PI * dist))
                    {
                        continue;
                    }
                }
            }

            best = dist;
            found = true;
        }

        return found ? Math.Min(best, searchRadius) : searchRadius;
    }

    private static bool InsideCorner(Point2[] ring, int i, Point2 opposite)
    {
        int n = ring.Length;
        Point2 prev = ring[i == 0 ? n - 1 : i - 1];
        Point2 cur = ring[i];
        Point2 next = ring[(i + 1) % n];
        bool leftV1 = Cross(cur.X - (double)prev.X, cur.Y - (double)prev.Y, opposite.X - (double)prev.X, opposite.Y - (double)prev.Y) > 0;
        bool leftV2 = Cross(next.X - (double)cur.X, next.Y - (double)cur.Y, opposite.X - (double)cur.X, opposite.Y - (double)cur.Y) > 0;
        bool convex = Cross(cur.X - (double)prev.X, cur.Y - (double)prev.Y, next.X - (double)cur.X, next.Y - (double)cur.Y) > 0;
        return convex ? leftV1 && leftV2 : leftV1 || leftV2;
    }

    private static bool LeftOf(Point2 a, Point2 b, Point2 p) => Cross(b.X - (double)a.X, b.Y - (double)a.Y, p.X - (double)a.X, p.Y - (double)a.Y) > 0;

    private static double Cross(double ax, double ay, double bx, double by) => (ax * by) - (ay * bx);

    private static double Dist(Point2 a, Point2 b)
    {
        double dx = b.X - (double)a.X, dy = b.Y - (double)a.Y;
        return Math.Sqrt((dx * dx) + (dy * dy));
    }

    /// <summary>
    /// 原版 smooth_compensation_banded（单精度，坐标转 float）：前后各取沿环 band 处（插值）的值做拉普拉斯平均，只在使内缩变小时采用。
    /// 拉普拉斯 c·(1 − s) + 0.5s·(prev + next) 与 lerp (1 − t)·a + t·b 各乘积分别舍入（MSVC x64 不收缩乘加）。
    /// </summary>
    private static void SmoothBanded(Point2[] pts, float[] comp)
    {
        int n = comp.Length;
        var output = (float[])comp.Clone();
        float band2 = SmoothBandF * SmoothBandF;
        for (int iter = 0; iter < SmoothIterations; iter++)
        {
            for (int i = 0; i < n; i++)
            {
                float prev = Neighbour(pts, comp, i, -1, band2);
                float next = Neighbour(pts, comp, i, +1, band2);
                float lap = (comp[i] * (1f - SmoothStrength)) + (0.5f * SmoothStrength * (prev + next));
                output[i] = Math.Max(lap, comp[i]);
            }

            (output, comp) = (comp, output);
        }

        if (SmoothIterations % 2 == 1)
        {
            Array.Copy(comp, output, n); // 交换奇数次后结果在调用方数组之外，拷回
        }
    }

    private static float Neighbour(Point2[] pts, float[] comp, int i, int step, float band2)
    {
        int n = pts.Length;
        float px = pts[i].X, py = pts[i].Y;
        int j = ((i + step) % n + n) % n;
        float qx = pts[j].X, qy = pts[j].Y;
        float value = comp[j];
        float dx = qx - px, dy = qy - py;
        float l2 = (dx * dx) + (dy * dy);
        if (!(l2 < band2))
        {
            return value;
        }

        float l = MathF.Sqrt(l2);
        int jprev = j;
        j = ((j + step) % n + n) % n;
        while (j != i)
        {
            float ax = pts[j].X, ay = pts[j].Y;
            float ex = ax - qx, ey = ay - qy;
            float lthis = MathF.Sqrt((ex * ex) + (ey * ey));
            float lnext = l + lthis;
            if (lnext > SmoothBandF)
            {
                float t = (SmoothBandF - l) / lthis;
                return ((1f - t) * comp[jprev]) + (t * comp[j]);
            }

            value = comp[j];
            qx = ax;
            qy = ay;
            l = lnext;
            jprev = j;
            j = ((j + step) % n + n) % n;
        }

        return value;
    }

    /// <summary>
    /// 原版 mittered_offset_path_scaled（miter_limit 2）：按点 δ 沿右法向偏移，凹角三点、近平行单点、凸角斜接或四分之一角两点。
    /// 避免跨墙空驶的变量内缩同用。
    /// </summary>
    internal static Point2[] MiteredOffset(Point2[] contour, double[] deltas)
    {
        var output = new List<Point2>(contour.Length * 2);
        int n = contour.Length;
        if (n < 3)
        {
            return [];
        }

        const double MiterLimit = 0.5; // 2 / (2·2)
        double maxDelta = double.MinValue;
        foreach (double d in deltas)
        {
            maxDelta = Math.Max(maxDelta, d);
        }

        double lmin = maxDelta * ShortestEdgeFactor;
        double l2min = lmin * lmin;
        (double X, double Y) pt = (contour[0].X, contour[0].Y);
        int iprev = n - 1;
        (double X, double Y) ptprev = default;
        for (; iprev > 0; iprev--)
        {
            ptprev = (contour[iprev].X, contour[iprev].Y);
            if (Sq(ptprev.X - pt.X, ptprev.Y - pt.Y) > l2min)
            {
                break;
            }
        }

        if (iprev == 0)
        {
            return [];
        }

        int ilast = iprev;
        (double X, double Y) nprev = Normal(pt.X - ptprev.X, pt.Y - ptprev.Y);
        for (int i = 0; ;)
        {
            int j = i + 1;
            (double X, double Y) ptnext = default;
            for (; j <= ilast; j++)
            {
                ptnext = (contour[j].X, contour[j].Y);
                if (Sq(ptnext.X - pt.X, ptnext.Y - pt.Y) > l2min)
                {
                    break;
                }
            }

            if (j > ilast)
            {
                i = ilast;
                ptnext = (contour[0].X, contour[0].Y);
            }

            (double X, double Y) nnext = Normal(ptnext.X - pt.X, ptnext.Y - pt.Y);
            double delta = deltas[i];
            double sinA = Math.Clamp((nprev.X * nnext.Y) - (nprev.Y * nnext.X), -1, 1);
            double convex = sinA * delta;
            if (convex <= -1)
            {
                Add(output, pt.X + (nprev.X * delta), pt.Y + (nprev.Y * delta));
                Add(output, pt.X, pt.Y);
                Add(output, pt.X + (nnext.X * delta), pt.Y + (nnext.Y * delta));
            }
            else
            {
                double dot = (nprev.X * nnext.X) + (nprev.Y * nnext.Y);
                if (convex < 1 && dot > 0)
                {
                    Add(output, pt.X + (nprev.X * delta), pt.Y + (nprev.Y * delta));
                }
                else
                {
                    double rr = 1 + dot;
                    if (rr >= MiterLimit)
                    {
                        Add(output, pt.X + ((nprev.X + nnext.X) * (delta / rr)), pt.Y + ((nprev.Y + nnext.Y) * (delta / rr)));
                    }
                    else
                    {
                        double dx = Math.Tan(Math.Atan2(sinA, dot) / 4);
                        // perp(v) = (v.y, −v.x)
                        Add(output, pt.X + ((nprev.X - (nprev.Y * dx)) * delta), pt.Y + ((nprev.Y + (nprev.X * dx)) * delta));
                        Add(output, pt.X + ((nnext.X + (nnext.Y * dx)) * delta), pt.Y + ((nnext.Y - (nnext.X * dx)) * delta));
                    }
                }
            }

            if (i == ilast)
            {
                break;
            }

            ptprev = pt;
            nprev = nnext;
            pt = ptnext;
            i = j;
        }

        return [.. output];
    }

    private static double Sq(double x, double y) => (x * x) + (y * y);

    /// <summary>右法向 perp(v) = (v.y, −v.x)，单位化。</summary>
    private static (double X, double Y) Normal(double vx, double vy)
    {
        double l = Math.Sqrt((vx * vx) + (vy * vy));
        return l == 0 ? (0, 0) : (vy / l, -vx / l);
    }

    /// <summary>原版 add_offset_point：坐标加 ±0.5 后向零截断（四舍五入，远离零）。</summary>
    private static void Add(List<Point2> output, double x, double y)
    {
        x += x < 0 ? -0.5 : 0.5;
        y += y < 0 ? -0.5 : 0.5;
        output.Add(new Point2((long)x, (long)y));
    }
}
