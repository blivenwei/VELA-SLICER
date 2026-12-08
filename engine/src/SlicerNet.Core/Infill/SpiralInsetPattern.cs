using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.Region.Clipper;
using C1 = SlicerNet.Core.Geo.Region.Clipper.Clipper1;
using ThickPolyline = SlicerNet.Core.Geo.SegmentVoronoi.ThickPolyline;

namespace SlicerNet.Core.Infill;

/// <summary>
/// 顶 / 底面螺旋内收 <c>spiralinset</c>，照原版直译〔照 Lix FillSpiralInset.cpp / .hpp、Fill.cpp、FillBase.cpp〕：
/// 填充区按 −s/2 内缩（Clipper1 offset_ex）后逐块出线，块的次序即原版 offset_ex 的次序。
/// 面密度 ≤ 99.99%（float）走经典偏置环：last = (last ⊖ (d + ⌊s/2⌋)) ⊕ ⌊s/2⌋（斜接 3，d = ⌊s / density⌋），全部环奇偶求并后先外后内、深度优先；线宽一律取线距。
/// 满密度走 Arachne 变宽墙：块外扩 s/2，参数同同心满密度（过渡长 1.0d）；闭合墙按包含关系嵌套、深度优先排序；开放墙照 OrcaSlicer 归到最近螺旋的中心端（<see cref="PlaceOpenWalls"/>，旧分支接在最后，<see
/// cref="OpenWallsBySpiral"/>）。
/// 链接（generate_spiral_insets）：每个螺旋的第一环从"最接近直角的凸角"（否则最宽的凸角）切开，之后各环从上一环末点的最近点切开；
/// 下一环在当前最内环之内且可达（≤ 1.5s 直接、≤ 4s 须整段在块内）时接续，否则另起一条；环尾剪去 d / sin α（45° &lt; α &lt; 120°，否则 d），最后一环只剪一半；
/// 经典环在收尾时可补一个走向最内环形心的点（堵中心针孔）。填充次序非 inward（含 default）时每条螺旋反向、整体逆序（由内向外）。集合不排序（原版 no_sort）。
/// 原版经典一支在满密度且 dont_adjust 为假时调整线距，顶 / 底面满密度一律走 Arachne 一支，这一支不会走到，不实现。
/// </summary>
internal static class SpiralInsetPattern
{
    /// <summary>
    /// 满密度一支开放墙的放法：真 = 照 OrcaSlicer（归到最近螺旋的中心端，<see cref="PlaceOpenWalls"/>）；假 = 旧分支照 Lix（整体接在最后）。
    /// 旧分支保留到统一打印验证通过再删。
    /// </summary>
    internal const bool OpenWallsBySpiral = true;

    /// <summary>
    /// 一个连通块的螺旋内收线（按 variable_width 分段定宽）。<paramref name="inward"/> 对应 <c>*_surface_fill_order</c> = inward；
    /// <paramref name="openWallsBySpiral"/> 缺省取 <see cref="OpenWallsBySpiral"/>。
    /// </summary>
    internal static List<GapFillLine> Surface(InfillGeometry geo, PolygonSet area, long spacingNm, double densityPercent, long layerHeightNm, long arachneHeightNm, long minNozzleNm, bool inward,
        bool openWallsBySpiral = OpenWallsBySpiral)
    {
        var thick = new List<ThickPolyline>();
        if (area.Count == 0 || spacingNm <= 0)
        {
            return [];
        }

        float density = (float)(0.01 * (float)densityPercent); // 原版 params.density = float(0.01 * float(面密度))
        // 原版 fill_surface_arachne：offset_ex(面, scale_(overlap − 0.5·spacing))，实心面的 overlap 已计入填充区。
        PolygonSet shrunk = Support.ClassicGeo.OffsetEx(area, -(float)(0.5 * spacingNm));
        for (int q = 0; q < shrunk.Count; q++)
        {
            geo.Cancellation.ThrowIfCancellationRequested();
            PolygonSet piece = InfillGeometry.Island(shrunk, q);
            if (density <= 0.9999f)
            {
                Classic(piece, spacingNm, density, inward, thick);
            }
            else
            {
                Arachne(geo, piece, spacingNm, arachneHeightNm, minNozzleNm, inward, thick, openWallsBySpiral);
            }
        }

        return GapFill.VariableWidth(thick, layerHeightNm, gapFill: false);
    }

    /// <summary>
    /// 支撑的螺旋内收写法（界面 spiralinset）〔照 Lix SupportParameters.hpp、SupportCommon.cpp：
    /// fill_surface（不走 Arachne），dont_adjust，填充次序缺省〕：填充区按 −s/2 内缩后逐块走经典一支（任何密度），返回折线点列。
    /// </summary>
    internal static List<Point2[]> SupportPaths(InfillGeometry geo, PolygonSet area, long spacingNm, double density)
    {
        var result = new List<Point2[]>();
        float d = (float)density;
        if (area.Count == 0 || spacingNm <= 0 || !(d > 0))
        {
            return result;
        }

        var thick = new List<ThickPolyline>();
        PolygonSet shrunk = Support.ClassicGeo.OffsetEx(area, -(float)(0.5 * spacingNm));
        for (int q = 0; q < shrunk.Count; q++)
        {
            geo.Cancellation.ThrowIfCancellationRequested();
            Classic(InfillGeometry.Island(shrunk, q), spacingNm, d, inward: false, thick);
        }

        foreach (ThickPolyline tp in thick)
        {
            result.Add(tp.Points);
        }

        return result;
    }

    // 经典一支〔照 Lix FillSpiralInset.cpp _fill_surface_single(Polylines)；Fill.cpp to_thick_polylines(spacing)〕。
    private static void Classic(PolygonSet piece, long spacingNm, float density, bool inward, List<ThickPolyline> output)
    {
        long minSpacing = spacingNm;
        long distance = (long)(minSpacing / density); // coord_t(min_spacing / params.density)，float 精度

        // Polygons loops = to_polygons(expolygon); 之后 last = offset2_ex(last, −(distance + min_spacing/2), +min_spacing/2) 直到为空。
        var rings = new List<List<C1.IntPoint>>();
        foreach (Point2[] r in piece[0].Rings())
        {
            rings.Add(Clipper1Ops.ToPath(r));
        }

        PolygonSet last = piece;
        while (last.Count > 0)
        {
            last = Support.ClassicGeo.Offset2Ex(last, -(float)(distance + (minSpacing / 2)), (float)(minSpacing / 2));
            for (int i = 0; i < last.Count; i++)
            {
                foreach (Point2[] r in last[i].Rings())
                {
                    rings.Add(Clipper1Ops.ToPath(r));
                }
            }
        }

        // union_pt_chained_outside_in：奇偶求并成孔洞树，先外后内、深度优先（孔翻成逆时针）。
        var loops = new List<Point2[]>();
        NarrowSolid.OutsideIn(Clipper1Ops.UnionTree(rings, C1.PolyFillType.pftEvenOdd).Childs, loops);
        var sources = new List<Loop>(loops.Count);
        foreach (Point2[] l in loops)
        {
            sources.Add(new Loop(l, null));
        }

        foreach (Chained c in Chain(sources, loops, distance, piece[0], inward))
        {
            // to_thick_polylines(polylines, scaled(spacing))：每段两端宽都取线距。
            var ws = new double[2 * Math.Max(c.Points.Count - 1, 0)];
            Array.Fill(ws, spacingNm);
            output.Add(new ThickPolyline([.. c.Points], ws, false, false));
        }
    }

    // Arachne 一支〔照 Lix FillSpiralInset.cpp _fill_surface_single(ThickPolylines)〕。
    private static void Arachne(InfillGeometry geo, PolygonSet piece, long spacingNm, long layerHeightNm, long minNozzleNm, bool inward, List<ThickPolyline> output, bool openWallsBySpiral)
    {
        long minSpacing = spacingNm;
        long minX = long.MaxValue, minY = long.MaxValue, maxX = long.MinValue, maxY = long.MinValue;
        foreach (Point2 p in piece[0].Outer)
        {
            minX = Math.Min(minX, p.X);
            minY = Math.Min(minY, p.Y);
            maxX = Math.Max(maxX, p.X);
            maxY = Math.Max(maxY, p.Y);
        }

        int loopsCount = (int)((Math.Max(maxX - minX, maxY - minY) / minSpacing) + 1);
        PolygonSet polygons = Clipper1Ops.OffsetEx(piece, (float)minSpacing / 2f, JoinKind.Miter, Clipper1Ops.DefaultMiterLimit, Clipper1Ops.DefaultMiterLimit); // offset(expolygon, float(min_spacing) / 2.f)

        double d = minNozzleNm / 1e6;
        var prm = new Walls.Arachne.ArachneParams(
            (float)(0.85 * d), (float)(0.25 * d), 0.5f, (float)(1.0 * d), 10f, (float)(0.25 * d), 1, false, 500_000, 25_000);
        var wtp = new Walls.Arachne.WallToolPaths(polygons, minSpacing, minSpacing, loopsCount, 0, layerHeightNm, prm, geo.Options);

        // 开放墙是闭合墙之间的细条，接不进螺旋，原样输出。
        var walls = new List<Walls.Arachne.ExtrusionLine>();
        var wallOutlines = new List<Point2[]>();
        var openWalls = new List<ThickPolyline>();
        foreach (List<Walls.Arachne.ExtrusionLine> inset in wtp.GetToolPaths())
        {
            foreach (Walls.Arachne.ExtrusionLine wall in inset)
            {
                if (wall.Junctions.Count == 0)
                {
                    continue;
                }

                if (wall.IsClosed)
                {
                    walls.Add(wall);
                    var outline = new Point2[wall.Junctions.Count]; // ExtrusionLine::toPolygon：全部结点
                    for (int k = 0; k < outline.Length; k++)
                    {
                        outline[k] = wall.Junctions[k].P;
                    }

                    wallOutlines.Add(outline);
                }
                else if (wall.Junctions.Count >= 2)
                {
                    openWalls.Add(NarrowSolid.ToThick(wall));
                }
            }
        }

        // 按包含关系嵌套（Arachne 按圈号分组，不是嵌套次序）：包含本墙首结点的墙中最深者为父，深度优先排出。
        int n = walls.Count;
        var depth = new int[n];
        var parent = new int[n];
        Array.Fill(parent, -1);
        var inside = new bool[n * n];
        var outlinePaths = new List<List<C1.IntPoint>>(n);
        foreach (Point2[] o in wallOutlines)
        {
            outlinePaths.Add(Clipper1Ops.ToPath(o));
        }

        for (int i = 0; i < n; i++)
        {
            Point2 p = walls[i].Junctions[0].P;
            for (int j = 0; j < n; j++)
            {
                if (i != j && C1.Clipper.PointInPolygon(new C1.IntPoint(p.X, p.Y), outlinePaths[j]) != 0)
                {
                    inside[(i * n) + j] = true;
                    ++depth[i];
                }
            }
        }

        for (int i = 0; i < n; i++)
        {
            for (int j = 0; j < n; j++)
            {
                if (inside[(i * n) + j] && (parent[i] < 0 || depth[parent[i]] < depth[j]))
                {
                    parent[i] = j;
                }
            }
        }

        var ordered = new List<Loop>(n);
        var outlines = new List<Point2[]>(n);
        void Descend(int idx)
        {
            ordered.Add(new Loop(wallOutlines[idx], walls[idx]));
            outlines.Add(wallOutlines[idx]);
            for (int k = 0; k < n; k++)
            {
                if (parent[k] == idx)
                {
                    Descend(k);
                }
            }
        }

        for (int i = 0; i < n; i++)
        {
            if (parent[i] < 0)
            {
                Descend(i);
            }
        }

        var spirals = new List<ThickPolyline>();
        foreach (Chained c in Chain(ordered, outlines, minSpacing, piece[0], inward))
        {
            spirals.Add(new ThickPolyline([.. c.Points], [.. c.Widths!], false, false));
        }

        if (!openWallsBySpiral)
        {
            // 旧分支（照 Lix FillSpiralInset.cpp）：开放墙整体接在全部螺旋之后。
            output.AddRange(spirals);
            output.AddRange(openWalls);
            return;
        }

        PlaceOpenWalls(spirals, openWalls, !inward, output);
    }

    /// <summary>
    /// 开放墙的位置（照 OrcaSlicer FillSpiralInset.cpp；Lix 没有）：没有螺旋时只出开放墙；否则每条开放墙归到"中心端"
    /// （由内向外时为螺旋首点，inward 时为末点）离它最近的螺旋（首、末端取较近者，严格更近才换），各组从中心端起按最近端点贪心串接（可翻转，严格更近才换）；
    /// 由内向外时整组逆序、逐条反向后放在该螺旋之前，inward 时放在该螺旋之后。距离为 binary64 平方距离。
    /// </summary>
    internal static void PlaceOpenWalls(List<ThickPolyline> spirals, List<ThickPolyline> openWalls, bool outward, List<ThickPolyline> output)
    {
        if (spirals.Count == 0)
        {
            output.AddRange(openWalls);
            return;
        }

        Point2 Centre(ThickPolyline s) => outward ? s.Points[0] : s.Points[^1];
        static double Dist2(Point2 a, Point2 b)
        {
            double dx = (double)a.X - b.X, dy = (double)a.Y - b.Y;
            return (dx * dx) + (dy * dy);
        }

        var beside = new List<ThickPolyline>[spirals.Count];
        for (int k = 0; k < spirals.Count; k++)
        {
            beside[k] = [];
        }

        foreach (ThickPolyline wall in openWalls)
        {
            int nearest = 0;
            double best = double.MaxValue;
            for (int k = 0; k < spirals.Count; k++)
            {
                Point2 c = Centre(spirals[k]);
                double d = Math.Min(Dist2(wall.Points[0], c), Dist2(wall.Points[^1], c));
                if (d < best)
                {
                    best = d;
                    nearest = k;
                }
            }

            beside[nearest].Add(wall);
        }

        for (int k = 0; k < spirals.Count; k++)
        {
            List<ThickPolyline> walls = beside[k];
            Point2 pos = Centre(spirals[k]);
            for (int i = 0; i < walls.Count; i++)
            {
                int next = i;
                bool flip = false;
                double best = double.MaxValue;
                for (int j = i; j < walls.Count; j++)
                {
                    foreach (bool f in (ReadOnlySpan<bool>)[false, true])
                    {
                        double d = Dist2(f ? walls[j].Points[^1] : walls[j].Points[0], pos);
                        if (d < best)
                        {
                            best = d;
                            next = j;
                            flip = f;
                        }
                    }
                }

                (walls[i], walls[next]) = (walls[next], walls[i]);
                if (flip)
                {
                    walls[i] = Reversed(walls[i]);
                }

                pos = walls[i].Points[^1];
            }

            if (outward)
            {
                // 反着打：串接链的终点落在中心端，即螺旋的起点。
                walls.Reverse();
                for (int i = 0; i < walls.Count; i++)
                {
                    walls[i] = Reversed(walls[i]);
                }

                output.AddRange(walls);
                output.Add(spirals[k]);
            }
            else
            {
                output.Add(spirals[k]);
                output.AddRange(walls);
            }
        }
    }

    private static ThickPolyline Reversed(ThickPolyline t)
    {
        Point2[] p = (Point2[])t.Points.Clone();
        Array.Reverse(p);
        double[] w = (double[])t.Widths.Clone();
        Array.Reverse(w);
        return new ThickPolyline(p, w, t.EndIsEndpoint, t.StartIsEndpoint);
    }

    private readonly record struct Loop(Point2[] Ring, Walls.Arachne.ExtrusionLine? Wall);

    /// <summary>链接中的路径：点列，Arachne 时另带线宽表（每段两项）。</summary>
    private sealed class Chained(bool thick)
    {
        public List<Point2> Points { get; } = [];

        public List<double>? Widths { get; } = thick ? [] : null;

        public int Count => Points.Count;
    }

    /// <summary>
    /// 原版 generate_spiral_insets〔照 Lix FillSpiralInset.cpp〕：环按嵌套先外后内、深度优先给出，各项判断都在轮廓 <paramref name="outlines"/> 上做，
    /// 两种环走同一路线。
    /// </summary>
    private static List<Chained> Chain(List<Loop> loops, List<Point2[]> outlines, long distance, Polygon expoly, bool inward)
    {
        bool thick = loops.Count > 0 && loops[0].Wall is not null;
        var output = new List<Chained>();
        var spiral = new Chained(thick);
        Point2 currentPos = default;
        int innermost = -1;

        // 可达：≤ 1.5 倍线距不查；超过时须整段在面内；超过 4 倍线距一律不接。
        double freeHop = 1.5 * distance;
        double maxHop = 4.0 * distance;
        bool Reachable(Point2 from, Point2 to)
        {
            double hop = Dist(from, to);
            if (hop > maxHop)
            {
                return false;
            }

            return hop <= freeHop || ContainsLine(expoly, from, to);
        }

        // 中心点只在最内环已缩到约一圈时补。
        double maxCenterStub = 2.0 * distance;

        void Flush()
        {
            if (spiral.Count == 0)
            {
                return;
            }

            // 经典环的最内环仍围着空隙时（内缩半线距不为空），补一点走到其形心〔leaves_a_centre_hole〕；Arachne 环不补。
            if (innermost >= 0 && !thick)
            {
                Point2[] inner = outlines[innermost];
                Point2 centroid = Support.ClassicGeo.RingCentroid(inner);
                Point2 lastPt = spiral.Points[^1];
                if (Clipper1Ops.RawOffset([Clipper1Ops.ToPath(inner)], -(float)(0.5 * distance), C1.JoinType.jtMiter, Clipper1Ops.DefaultMiterLimit).Count > 0
                    && centroid != lastPt && Dist(lastPt, centroid) <= maxCenterStub && Contains(inner, centroid) && Reachable(lastPt, centroid))
                {
                    spiral.Points.Add(centroid);
                }
            }

            output.Add(spiral);
            spiral = new Chained(thick);
            innermost = -1;
            currentPos = default;
        }

        for (int i = 0; i < loops.Count; i++)
        {
            Point2[] outline = outlines[i];
            if (outline.Length == 0)
            {
                continue;
            }

            // 环切开成首尾重复的路径，可用者至少 3 点；两种环共用轮廓的下标。
            Chained loopPath = Open(loops[i], spiral.Count == 0 ? StartCorner(outline) : NearestIndex(currentPos, outline), thick);
            if (loopPath.Count < 3)
            {
                continue;
            }

            // 换岛：下一环落在刚铺下的最内环之内才接续（不用距离判，尖角处下一圈沿角平分线退 s/sin 角）。
            bool sameIsland = innermost >= 0 && Contains(outlines[innermost], loopPath.Points[0]);
            if (spiral.Count > 0 && (!sameIsland || !Reachable(spiral.Points[^1], loopPath.Points[0])))
            {
                Flush();
                loopPath = Open(loops[i], StartCorner(outline), thick);
                if (loopPath.Count < 3)
                {
                    continue;
                }
            }

            // 环尾剪去接到下一环的长度；最后一环没有后继，只剪一半。
            ClipEnd(loopPath, ClipLength(loopPath.Points, (i + 1 == loops.Count ? 0.5 : 1.0) * distance));
            if (loopPath.Count < 2)
            {
                continue;
            }

            Append(spiral, loopPath);
            innermost = i;
            currentPos = spiral.Points[^1];
        }

        Flush();

        // 非 inward 时每条螺旋由中心走向外缘，最内的岛先出。
        if (!inward)
        {
            foreach (Chained c in output)
            {
                c.Points.Reverse();
                c.Widths?.Reverse();
            }

            output.Reverse();
        }

        return output;
    }

    /// <summary>原版 find_spiral_start_corner：凸角中取最接近直角者（85°–95° 内），没有则取最宽者（排除近乎平直的点），都没有取 0。</summary>
    private static int StartCorner(Point2[] loop)
    {
        int n = loop.Length;
        if (n < 3)
        {
            return 0;
        }

        const double RightAngleCos = 0.08716; // cos 85°
        const double StraightCos = -0.99985; // cos 179°
        double convexTurn = C1.Clipper.Orientation(Clipper1Ops.ToPath(loop)) ? 1.0 : -1.0; // Polygon::is_counter_clockwise

        double bestRightCos = RightAngleCos;
        int bestRight = -1;
        double bestWideCos = 1.0;
        int bestWide = -1;
        for (int i = 0; i < n; i++)
        {
            Point2 pPrev = loop[(i - 1 + n) % n];
            Point2 p = loop[i];
            Point2 pNext = loop[(i + 1) % n];
            double inX = p.X - pPrev.X, inY = p.Y - pPrev.Y;
            double outX = pNext.X - p.X, outY = pNext.Y - p.Y;
            double len1 = Math.Sqrt((inX * inX) + (inY * inY));
            double len2 = Math.Sqrt((outX * outX) + (outY * outY));
            if (len1 < 1e-6 || len2 < 1e-6)
            {
                continue;
            }

            if (convexTurn * ((inX * outY) - (inY * outX)) <= 0.0)
            {
                continue;
            }

            double cosVal = -((inX * outX) + (inY * outY)) / (len1 * len2);
            if (Math.Abs(cosVal) < bestRightCos)
            {
                bestRightCos = Math.Abs(cosVal);
                bestRight = i;
            }

            if (cosVal > StraightCos && cosVal < bestWideCos)
            {
                bestWideCos = cosVal;
                bestWide = i;
            }
        }

        if (bestRight >= 0)
        {
            return bestRight;
        }

        return bestWide < 0 ? 0 : bestWide;
    }

    /// <summary>原版 loop_clip_length：gap / sin α（45° &lt; α &lt; 120°），否则 gap。</summary>
    private static double ClipLength(List<Point2> path, double gap)
    {
        Point2 pPrev = path[^2];
        Point2 pLast = path[^1];
        Point2 pNext = path[1];
        double v1x = pLast.X - pPrev.X, v1y = pLast.Y - pPrev.Y;
        double v2x = pNext.X - pLast.X, v2y = pNext.Y - pLast.Y;
        if (Math.Sqrt((v1x * v1x) + (v1y * v1y)) < 1e-6 || Math.Sqrt((v2x * v2x) + (v2y * v2y)) < 1e-6)
        {
            return gap;
        }

        double alpha = Math.Atan2(Math.Abs((v1x * v2y) - (v1y * v2x)), (v1x * v2x) + (v1y * v2y));
        return alpha > Math.PI / 4 && alpha < 2 * Math.PI / 3 ? gap / Math.Sin(alpha) : gap;
    }

    /// <summary>
    /// 原版 open_loop：经典环 split_at_index（从下标起绕一圈、首点重复在末尾）；Arachne 环转带宽折线，未闭合时补首点（宽取末、首），
    /// 再 ThickPolyline::start_at_index（下标非 0 且非末点、首末点与宽相同时旋转）。
    /// </summary>
    private static Chained Open(Loop loop, int start, bool thick)
    {
        var path = new Chained(thick);
        if (loop.Wall is null)
        {
            Point2[] ring = loop.Ring;
            for (int i = start; i < ring.Length; i++)
            {
                path.Points.Add(ring[i]);
            }

            for (int i = 0; i <= start; i++)
            {
                path.Points.Add(ring[i]);
            }

            return path;
        }

        ThickPolyline tp = NarrowSolid.ToThick(loop.Wall);
        path.Points.AddRange(tp.Points);
        List<double> w = path.Widths!;
        w.AddRange(tp.Widths);
        if (path.Points[0] != path.Points[^1])
        {
            double wFirst = w[0], wLast = w[^1];
            path.Points.Add(path.Points[0]);
            w.Add(wLast);
            w.Add(wFirst);
        }

        if (start != 0 && start + 1 != path.Points.Count && path.Points[0] == path.Points[^1] && w[0] == w[^1])
        {
            path.Points.RemoveAt(path.Points.Count - 1);
            Rotate(path.Points, start);
            Rotate(w, 2 * start);
            path.Points.Add(path.Points[0]);
        }

        return path;
    }

    private static void Rotate<T>(List<T> list, int by)
    {
        if (by <= 0 || by >= list.Count)
        {
            return;
        }

        var head = list.GetRange(0, by);
        list.RemoveRange(0, by);
        list.AddRange(head);
    }

    /// <summary>
    /// 原版 clip_path_end：经典环 Polyline::clip_end；Arachne 环连同线宽一起往回剪，剪点处线宽线性插值，剪完（含恰好剪到结点）则清空。
    /// </summary>
    private static void ClipEnd(Chained path, double distance)
    {
        List<Point2> pts = path.Points;
        if (path.Widths is not { } w)
        {
            while (distance > 0)
            {
                Point2 last = pts[^1];
                pts.RemoveAt(pts.Count - 1);
                if (pts.Count == 0)
                {
                    return;
                }

                double vx = (double)pts[^1].X - last.X, vy = (double)pts[^1].Y - last.Y;
                double lsqr = (vx * vx) + (vy * vy);
                if (lsqr > distance * distance)
                {
                    double t = distance / Math.Sqrt(lsqr);
                    pts.Add(new Point2((long)(last.X + (vx * t)), (long)(last.Y + (vy * t)))); // cast<coord_t> 截断
                    return;
                }

                distance -= Math.Sqrt(lsqr);
            }

            return;
        }

        while (distance > 0 && pts.Count >= 2)
        {
            Point2 last = pts[^1];
            double wEnd = w[^1];
            pts.RemoveAt(pts.Count - 1);
            w.RemoveAt(w.Count - 1);
            double wStart = w[^1];
            w.RemoveAt(w.Count - 1);

            double vx = (double)pts[^1].X - last.X, vy = (double)pts[^1].Y - last.Y;
            double len = Math.Sqrt((vx * vx) + (vy * vy));
            if (len > distance)
            {
                double t = distance / len;
                pts.Add(new Point2((long)(last.X + (vx * t)), (long)(last.Y + (vy * t))));
                w.Add(wStart);
                w.Add(wStart + ((wEnd - wStart) * (1.0 - t)));
                return;
            }

            distance -= len;
        }

        pts.Clear();
        w.Clear();
    }

    /// <summary>
    /// 原版 append_path：经典环 Polyline::append（目标非空时首点与末点相同则不重复）；Arachne 环同点续接时去掉首点及其一段线宽，
    /// 否则过渡段两端宽取前后两端。
    /// </summary>
    private static void Append(Chained dst, Chained src)
    {
        if (dst.Widths is not { } dw)
        {
            if (dst.Points.Count == 0)
            {
                dst.Points.AddRange(src.Points);
                return;
            }

            if (dst.Points[^1] != src.Points[0])
            {
                dst.Points.Add(src.Points[0]);
            }

            for (int i = 1; i < src.Points.Count; i++)
            {
                dst.Points.Add(src.Points[i]);
            }

            return;
        }

        List<double> sw = src.Widths!;
        if (dst.Points.Count == 0)
        {
            dst.Points.AddRange(src.Points);
            dw.AddRange(sw);
            return;
        }

        // 端点重合时原版去掉首点并删去前两个宽度，剩下的段比宽度多一段（宽度数组少两项，原版越界读）；
        // 这里只去首点、宽度全留：src 的每段宽度仍对应 src 的每段，与原版在有定义的情形下相同。
        int skip = 0;
        if (dst.Points[^1] == src.Points[0])
        {
            skip = 1;
        }
        else
        {
            double wFrom = dw[^1], wTo = sw[0];
            dw.Add(wFrom);
            dw.Add(wTo);
        }

        for (int i = skip; i < src.Points.Count; i++)
        {
            dst.Points.Add(src.Points[i]);
        }

        dw.AddRange(sw);
    }

    private static int NearestIndex(Point2 from, Point2[] points)
    {
        int idx = -1;
        double best = -1;
        for (int i = 0; i < points.Length; i++)
        {
            double dx = (double)from.X - points[i].X;
            double d = dx * dx;
            if (best != -1 && d > best)
            {
                continue;
            }

            double dy = (double)from.Y - points[i].Y;
            d += dy * dy;
            if (best != -1 && d > best)
            {
                continue;
            }

            idx = i;
            best = d;
            if (best < 1e-4)
            {
                break;
            }
        }

        return idx;
    }

    private static bool Contains(Point2[] ring, Point2 p) => C1.Clipper.PointInPolygon(new C1.IntPoint(p.X, p.Y), Clipper1Ops.ToPath(ring)) != 0;

    /// <summary>原版 ExPolygon::contains(Line)：包围盒不交为假，否则 diff_pl(线段, 面) 为空（Clipper1 开放路径差集，NonZero）。</summary>
    private static bool ContainsLine(Polygon expoly, Point2 a, Point2 b)
    {
        long x0 = long.MaxValue, y0 = long.MaxValue, x1 = long.MinValue, y1 = long.MinValue;
        foreach (Point2 p in expoly.Outer)
        {
            x0 = Math.Min(x0, p.X);
            y0 = Math.Min(y0, p.Y);
            x1 = Math.Max(x1, p.X);
            y1 = Math.Max(y1, p.Y);
        }

        // 原版 bbox2.inflated(1) 的返回值被丢弃，线段包围盒不外扩。
        if (Math.Max(a.X, b.X) < x0 || Math.Min(a.X, b.X) > x1 || Math.Max(a.Y, b.Y) < y0 || Math.Min(a.Y, b.Y) > y1)
        {
            return false;
        }

        var c = new C1.Clipper();
        c.AddPath([new C1.IntPoint(a.X, a.Y), new C1.IntPoint(b.X, b.Y)], C1.PolyType.ptSubject, false);
        foreach (Point2[] r in expoly.Rings())
        {
            c.AddPath(Clipper1Ops.ToPath(r), C1.PolyType.ptClip, true);
        }

        var tree = new C1.PolyTree();
        c.Execute(C1.ClipType.ctDifference, tree, C1.PolyFillType.pftNonZero, C1.PolyFillType.pftNonZero);
        return C1.Clipper.OpenPathsFromPolyTree(tree).Count == 0;
    }

    private static double Dist(Point2 a, Point2 b)
    {
        double dx = (double)b.X - a.X, dy = (double)b.Y - a.Y;
        return Math.Sqrt((dx * dx) + (dy * dy));
    }
}
