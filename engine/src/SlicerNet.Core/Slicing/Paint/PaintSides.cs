using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Support;

namespace SlicerNet.Core.Slicing.Paint;

/// <summary>一层的侧面分割结果：预处理后的层轮廓与各状态的区域（本层没有涂色线时 <see cref="Regions"/> 为 null）。</summary>
internal sealed record PaintSideLayer(PolygonSet Input, PolygonSet[]? Regions);

/// <summary>
/// 多色涂色的侧面分割〔Lix MultiMaterialSegmentation.cpp <c>segmentation_by_painting</c> 的前半〕：
/// 层轮廓预处理 → 叶三角形与各层切片高度求交、投到轮廓边上 → 整理涂色线、轮廓着色 → 全层一色时整层取该色，否则建分区图取各色区域。
/// 只读行为，结构自写。后续（分段切割、顶底、合并、施加）在别处。
/// </summary>
internal static class PaintSides
{
    private const long Eps = 100;                   // SCALED_EPSILON（1e-4 mm）
    private const double MinArea = 1e10;            // sqr(scale_(0.1))，即 0.01 mm²：小块与小孔
    private const double ZEqual = 1000;             // is_equal / is_less 的 1e-3（mm）
    private const double ZSearch = 100;             // 找层时的 EPSILON（1e-4 mm）
    private const long GridCell = 10_000_000;       // 边网格格宽 10 mm
    private const double SnapDist = 50 * Eps;       // 涂色线与轮廓边端点距离阈值
    private static readonly double Cos30Sq = Math.Cos(Math.PI * 30.0 / 180.0) * Math.Cos(Math.PI * 30.0 / 180.0);

    /// <summary>侧面分割。<paramref name="sliceZ"/> 为各层切片高度（内部坐标 nm，升序），<paramref name="slices"/> 为各层全部区域的截面，
    /// <paramref name="triangles"/> 为物体全部可打印零件的涂色叶三角形，<paramref name="states"/> 为状态数（耗材数 + 1），
    /// <paramref name="voronoiFailures"/> 为分区图构造失败、按未分割处理的层数。</summary>
    public static PaintSideLayer[] Compute(IReadOnlyList<long> sliceZ, IReadOnlyList<PolygonSet> slices, IReadOnlyList<PaintTriangle> triangles, int states, int maxParallel, CancellationToken ct, out int voronoiFailures, Point2 frameOrigin = default) =>
        Compute(sliceZ, slices, Prepare(slices, maxParallel, ct), triangles, states, maxParallel, ct, out voronoiFailures, frameOrigin);

    /// <summary>层轮廓预处理，各层彼此独立；结果交给 <see cref="Compute(IReadOnlyList{long}, IReadOnlyList{PolygonSet}, PolygonSet[],
    /// IReadOnlyList{PaintTriangle}, int, int, CancellationToken, out int, Point2)"/>（可与别的计算同时做）。</summary>
    public static PolygonSet[] Prepare(IReadOnlyList<PolygonSet> slices, int maxParallel, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(slices);
        var options = new ParallelOptions { MaxDegreeOfParallelism = maxParallel, CancellationToken = ct };
        var input = new PolygonSet[slices.Count];
        Parallel.For(0, slices.Count, options, i => input[i] = Preprocess(slices[i], ct));
        return input;
    }

    /// <summary>侧面分割，层轮廓预处理已由 <see cref="Prepare"/> 做好（<paramref name="input"/>，与 <paramref name="slices"/> 逐层对应）。</summary>
    /// <param name="layerBand">逐层着色与分区的进度区间（只用于显示）：以总权重（各层 1 + 涂色线数）调用一次；null 不报。</param>
    public static PaintSideLayer[] Compute(IReadOnlyList<long> sliceZ, IReadOnlyList<PolygonSet> slices, PolygonSet[] input, IReadOnlyList<PaintTriangle> triangles, int states, int maxParallel, CancellationToken ct, out int voronoiFailures, Point2 frameOrigin = default,
        Func<long, Pipeline.SliceProgress.Band?>? layerBand = null)
    {
        ArgumentNullException.ThrowIfNull(sliceZ);
        ArgumentNullException.ThrowIfNull(slices);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(triangles);
        int n = sliceZ.Count;
        var options = new ParallelOptions { MaxDegreeOfParallelism = maxParallel, CancellationToken = ct };

        // 各层的边网格：包围盒取本层区域与预处理结果，并上下层（原版下层条件为 i > 1），外扩 20ε。网格在本层的逐层工作里建、用完即放（D-PERF-009）。
        var boxes = new Box[n];
        for (int i = 0; i < n; i++)
        {
            boxes[i] = Box.Of(slices[i]).Union(Box.Of(input[i]));
        }

        var contours = new Point2[n][][];
        for (int i = 0; i < n; i++)
        {
            contours[i] = Contours(input[i]);
        }

        // 叶三角形投影：先按层归类（保持三角形次序），再逐层求交、找轮廓边。归类为紧凑的按层下标表（先数后填，两遍按三角形次序，层内次序同逐个追加）。
        var layerStart = new int[n + 1];
        ForEachLayerSpan(triangles, sliceZ, states, (t, first, last) =>
        {
            for (int i = first; i <= last; i++)
            {
                layerStart[i + 1]++;
            }
        });

        for (int i = 0; i < n; i++)
        {
            layerStart[i + 1] = checked(layerStart[i + 1] + layerStart[i]);
        }

        var layerTriangles = new int[layerStart[n]];
        var fill = (int[])layerStart.Clone();
        ForEachLayerSpan(triangles, sliceZ, states, (t, first, last) =>
        {
            for (int i = first; i <= last; i++)
            {
                layerTriangles[fill[i]++] = t;
            }
        });

        fill = [];

        // 逐层：投影、着色与分区一并做（各层彼此独立，与先投影全部层再逐层分区结果相同），同时在用的只有正在做的几层的涂色线。
        // 逐项动态取：投影与分区的大层不排到同一线程上。进度按各层归类到的三角形数计（只作进度）。
        var output = new PaintSideLayer[n];
        int failures = 0;
        long progressTotal = n;
        for (int i = 0; layerBand is not null && i < n; i++)
        {
            progressTotal += layerStart[i + 1] - layerStart[i];
        }

        Pipeline.SliceProgress.Band? band = layerBand?.Invoke(progressTotal);
        PaintParallel.For(n, options, i =>
        {
            long progressWeight = 1 + (layerStart[i + 1] - layerStart[i]);
            var painted = new List<PaintedLine>();
            if (input[i].Count != 0)
            {
                Box b = boxes[i];
                if (i > 1)
                {
                    b = b.Union(boxes[i - 1]);
                }

                if (i < n - 1)
                {
                    b = b.Union(boxes[i + 1]);
                }

                var grid = new EdgeGrid(contours[i], b.Grow(20 * Eps));
                for (int k = layerStart[i]; k < layerStart[i + 1]; k++)
                {
                    ct.ThrowIfCancellationRequested();
                    ProjectTriangle(triangles[layerTriangles[k]], sliceZ[i], grid, painted);
                }
            }

            if (painted.Count == 0)
            {
                output[i] = new PaintSideLayer(input[i], null);
                band?.Advance(progressWeight);
                return;
            }

            List<PaintedLine>[] byContour = PaintLines.PostProcess(contours[i], painted);
            painted.Clear(); // 本层涂色线已整理，原表用完即放
            painted.TrimExcess();
            List<ColoredLine>[] colored = PaintLines.Colorize(contours[i], byContour);
            var regions = new PolygonSet[states];
            Array.Fill(regions, PolygonSet.Empty);
            if (PaintLines.SingleColor(colored, out int color))
            {
                regions[color] = input[i];
            }
            else if (PaintGraph.Segment(colored, states, ct, frameOrigin) is { } segmented)
            {
                regions = segmented;
            }
            else
            {
                regions[0] = input[i]; // 分区图构造失败：本层按未分割
                Interlocked.Increment(ref failures);
            }

            output[i] = new PaintSideLayer(input[i], regions);
            band?.Advance(progressWeight);
        });

        voronoiFailures = failures;
        return output;
    }

    /// <summary>层轮廓预处理：外扩 10ε（miter）求并 → 去掉面积 &lt; 0.01 mm²（0.1 mm 的平方）的块与孔 → 内缩 10ε → 按 5ε 简化 → 去近重点（0.01 mm、30°）。</summary>
    internal static PolygonSet Preprocess(PolygonSet slices, CancellationToken ct)
    {
        if (slices.Count == 0)
        {
            return PolygonSet.Empty;
        }

        PolygonSet merged = RemoveSmall(ClassicGeo.UnionEx(ClassicGeo.OffsetEx(slices, 10 * Eps)), MinArea);
        PolygonSet simple = ClassicGeo.SimplifyEach(ClassicGeo.OffsetEx(merged, -10 * Eps), 5 * Eps, ct);
        return RemoveDuplicates(simple, 10_000, Math.PI / 6);
    }

    /// <summary>〔<c>remove_small_and_small_holes</c>〕：净面积（外轮廓减孔）&lt; 下限的块去掉；留下的块去掉面积 &lt; 下限的孔。</summary>
    private static PolygonSet RemoveSmall(PolygonSet set, double minArea)
    {
        var kept = new List<Polygon>(set.Count);
        bool changed = false;
        for (int i = 0; i < set.Count; i++)
        {
            Polygon p = set[i];
            double area = ClassicGeo.RingArea(p.Outer);
            var holes = new List<Point2[]>(p.HoleCount);
            for (int h = 0; h < p.HoleCount; h++)
            {
                double ha = ClassicGeo.RingArea(p.Hole(h));
                area += ha;
                if (Math.Abs(ha) >= minArea)
                {
                    holes.Add(p.Hole(h).ToArray());
                }
            }

            if (Math.Abs(area) >= minArea)
            {
                changed |= holes.Count != p.HoleCount;
                kept.Add(holes.Count == p.HoleCount ? p : Polygon.CreateLight(p.Outer, holes));
            }
            else
            {
                changed = true;
            }
        }

        return changed ? PolygonSet.Create(kept) : set;
    }

    /// <summary>去近重点〔Lix <c>remove_duplicates</c>〕：各环自第 2 点起，与前一点距离 &lt; eps 且与"前一点→后一点"夹角小于 <paramref name="maxAngle"/> 的点删去；
    /// 环剩不到 3 点时整环去掉（外轮廓去掉则整块去掉）。</summary>
    private static PolygonSet RemoveDuplicates(PolygonSet set, long eps, double maxAngle)
    {
        var kept = new List<Polygon>(set.Count);
        bool changed = false;
        for (int i = 0; i < set.Count; i++)
        {
            Polygon p = set[i];
            Point2[] outer = Dedupe(p.Outer, eps, maxAngle, ref changed);
            if (outer.Length == 0)
            {
                changed = true;
                continue;
            }

            var holes = new List<Point2[]>(p.HoleCount);
            for (int h = 0; h < p.HoleCount; h++)
            {
                Point2[] ring = Dedupe(p.Hole(h), eps, maxAngle, ref changed);
                if (ring.Length > 0)
                {
                    holes.Add(ring);
                }
            }

            kept.Add(Polygon.CreateLight(outer, holes));
        }

        return changed ? PolygonSet.Create(kept) : set;
    }

    private static Point2[] Dedupe(ReadOnlySpan<Point2> ring, long eps, double maxAngle, ref bool changed)
    {
        if (ring.Length < 3)
        {
            changed = true;
            return [];
        }

        var pts = new List<Point2>(ring.ToArray());
        double cos2 = Math.Cos(maxAngle) * Math.Cos(maxAngle);
        double eps2 = (double)eps * eps;
        int k = 1;
        while (k < pts.Count)
        {
            Point2 prev = pts[k - 1], cur = pts[k], next = pts[(k + 1) % pts.Count];
            double v1x = cur.X - prev.X, v1y = cur.Y - prev.Y;
            double n1 = (v1x * v1x) + (v1y * v1y);
            if (n1 < eps2)
            {
                double v2x = next.X - prev.X, v2y = next.Y - prev.Y;
                double dot = (v1x * v2x) + (v1y * v2y);
                if (dot * dot > cos2 * n1 * ((v2x * v2x) + (v2y * v2y)))
                {
                    pts.RemoveAt(k);
                    changed = true;
                    continue;
                }
            }

            k++;
        }

        if (pts.Count < 3)
        {
            changed = true;
            return [];
        }

        return [.. pts];
    }

    /// <summary>边网格的轮廓：各块外轮廓、再各孔（原版 <c>EdgeGrid::create(ExPolygons)</c> 的次序）。</summary>
    private static Point2[][] Contours(PolygonSet set)
    {
        var rings = new List<Point2[]>();
        for (int i = 0; i < set.Count; i++)
        {
            rings.Add(set[i].Outer.ToArray());
            for (int h = 0; h < set[i].HoleCount; h++)
            {
                rings.Add(set[i].Hole(h).ToArray());
            }
        }

        return [.. rings];
    }

    /// <summary>第一个切片高度 &gt; <paramref name="z"/> 的层（<c>std::upper_bound</c>）。</summary>
    /// <summary>按三角形次序给出每个参与投影的涂色三角形（状态 1 .. states−1、非水平）所跨的层号区间 [first, last]（可为空区间）。</summary>
    private static void ForEachLayerSpan(IReadOnlyList<PaintTriangle> triangles, IReadOnlyList<long> sliceZ, int states, Action<int, int, int> span)
    {
        for (int t = 0; t < triangles.Count; t++)
        {
            PaintTriangle tri = triangles[t];
            if (tri.State < 1 || tri.State >= states)
            {
                continue;
            }

            double minZ = Math.Min(tri.A.Z, Math.Min(tri.B.Z, tri.C.Z)), maxZ = Math.Max(tri.A.Z, Math.Max(tri.B.Z, tri.C.Z));
            if (Math.Abs(minZ - maxZ) <= ZEqual)
            {
                continue; // 水平三角形
            }

            span(t, UpperBound(sliceZ, minZ - ZSearch), UpperBound(sliceZ, maxZ + ZSearch) - 1);
        }
    }

    private static int UpperBound(IReadOnlyList<long> sliceZ, double z)
    {
        int lo = 0, hi = sliceZ.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >>> 1;
            if (z < sliceZ[mid])
            {
                hi = mid;
            }
            else
            {
                lo = mid + 1;
            }
        }

        return lo;
    }

    /// <summary>
    /// 一个叶三角形在一层的投影：顶点按 z 排序，求与切片平面的交线（一条边与平面重合时取中间顶点）；交线一端在网格包围盒
    /// （外扩 10·EPSILON）外时先裁剪，完全在外则不要；再交给网格找方向相近（&lt; 30°）、端点相距 &lt; 50ε 的轮廓边。
    /// </summary>
    private static void ProjectTriangle(PaintTriangle tri, long sliceZ, EdgeGrid grid, List<PaintedLine> output)
    {
        PaintVertex f0 = tri.A, f1 = tri.B, f2 = tri.C;
        if (f1.Z < f0.Z)
        {
            (f0, f1) = (f1, f0);
        }

        if (f2.Z < f1.Z)
        {
            (f1, f2) = (f2, f1);
            if (f1.Z < f0.Z)
            {
                (f0, f1) = (f1, f0);
            }
        }

        double z = sliceZ;
        if (z + ZEqual < f0.Z || f2.Z + ZEqual < z)
        {
            return;
        }

        double t = (z - f0.Z) / (f2.Z - f0.Z);
        double sx = f0.X + (t * (f2.X - f0.X)), sy = f0.Y + (t * (f2.Y - f0.Y));
        double ex, ey;
        if ((Math.Abs(f0.Z - f1.Z) <= ZEqual && Math.Abs(f1.Z - z) <= ZEqual) || (Math.Abs(f1.Z - f2.Z) <= ZEqual && Math.Abs(f1.Z - z) <= ZEqual))
        {
            ex = f1.X;
            ey = f1.Y;
        }
        else if (f1.Z > z)
        {
            if (f1.Z == f0.Z)
            {
                return; // 原版此处除以零
            }

            double t1 = (z - f0.Z) / (f1.Z - f0.Z);
            ex = f0.X + (t1 * (f1.X - f0.X));
            ey = f0.Y + (t1 * (f1.Y - f0.Y));
        }
        else
        {
            if (f2.Z == f1.Z)
            {
                return;
            }

            double t2 = (z - f1.Z) / (f2.Z - f1.Z);
            ex = f1.X + (t2 * (f2.X - f1.X));
            ey = f1.Y + (t2 * (f2.Y - f1.Y));
        }

        var a = new Point2(PaintGraph.RoundAway(sx), PaintGraph.RoundAway(sy));
        var b = new Point2(PaintGraph.RoundAway(ex), PaintGraph.RoundAway(ey));
        Box clip = grid.Bounds.Grow(10 * Eps);
        if (!clip.Contains(a) || !clip.Contains(b))
        {
            if (!clip.Overlaps(Box.Of(a, b)) || !clip.ClipSegment(ref a, ref b))
            {
                return;
            }
        }

        grid.Visit(a, b, tri.State, output);
    }

    /// <summary>
    /// 轮廓边网格（原版 <c>EdgeGrid::Grid</c> 的用法）：包围盒 = 给定盒并全部轮廓点、各边外扩 16；格宽 10 mm；每条边登记在它经过的格里。
    /// 找边时取涂色线经过的格内登记的边（同一条涂色线对同一条边只取一次）。
    /// </summary>
    private sealed class EdgeGrid
    {
        private readonly Point2[][] contours;
        private readonly Dictionary<long, List<(int Contour, int Line)>> cells = [];
        private readonly long cols;
        private readonly long rows;

        public EdgeGrid(Point2[][] contours, Box box)
        {
            this.contours = contours;
            foreach (Point2[] ring in contours)
            {
                foreach (Point2 p in ring)
                {
                    box = box.Union(Box.Of(p, p));
                }
            }

            Bounds = box.Grow(16);
            cols = (Bounds.MaxX - Bounds.MinX + GridCell - 1) / GridCell;
            rows = (Bounds.MaxY - Bounds.MinY + GridCell - 1) / GridCell;
            for (int c = 0; c < contours.Length; c++)
            {
                Point2[] ring = contours[c];
                for (int j = 0; j < ring.Length; j++)
                {
                    foreach (long cell in Cells(ring[j], ring[(j + 1) % ring.Length]))
                    {
                        if (!cells.TryGetValue(cell, out List<(int, int)>? list))
                        {
                            list = [];
                            cells[cell] = list;
                        }

                        list.Add((c, j));
                    }
                }
            }
        }

        public Box Bounds { get; }

        /// <summary>线段经过的格（含只接触格边的格），按行、列次序。</summary>
        private List<long> Cells(Point2 a, Point2 b)
        {
            var result = new List<long>();
            long x0 = Math.Clamp((Math.Min(a.X, b.X) - Bounds.MinX) / GridCell, 0, cols - 1), x1 = Math.Clamp((Math.Max(a.X, b.X) - Bounds.MinX) / GridCell, 0, cols - 1);
            long y0 = Math.Clamp((Math.Min(a.Y, b.Y) - Bounds.MinY) / GridCell, 0, rows - 1), y1 = Math.Clamp((Math.Max(a.Y, b.Y) - Bounds.MinY) / GridCell, 0, rows - 1);
            for (long iy = y0; iy <= y1; iy++)
            {
                for (long ix = x0; ix <= x1; ix++)
                {
                    var cell = new Box(Bounds.MinX + (ix * GridCell), Bounds.MinY + (iy * GridCell), Bounds.MinX + ((ix + 1) * GridCell), Bounds.MinY + ((iy + 1) * GridCell));
                    Point2 ca = a, cb = b;
                    if ((x0 == x1 && y0 == y1) || cell.ClipSegment(ref ca, ref cb))
                    {
                        result.Add((iy * cols) + ix);
                    }
                }
            }

            return result;
        }

        public void Visit(Point2 a, Point2 b, int color, List<PaintedLine> output)
        {
            double vx = (double)b.X - a.X, vy = (double)b.Y - a.Y;
            double vn2 = (vx * vx) + (vy * vy);
            double reach = Math.Sqrt(vn2) + SnapDist;
            var seen = new HashSet<(int, int)>();
            foreach (long cell in Cells(a, b))
            {
                if (!cells.TryGetValue(cell, out List<(int Contour, int Line)>? list))
                {
                    continue;
                }

                foreach ((int c, int j) in list)
                {
                    Point2[] ring = contours[c];
                    Point2 ga = ring[j], gb = ring[(j + 1) % ring.Length];
                    double wx = (double)gb.X - ga.X, wy = (double)gb.Y - ga.Y;
                    double limit = reach + Math.Sqrt((wx * wx) + (wy * wy));
                    double limit2 = limit * limit;
                    if (Seg.Dist2(ga, a) > limit2 || Seg.Dist2(gb, a) > limit2 || Seg.Dist2(ga, b) > limit2 || Seg.Dist2(gb, b) > limit2)
                    {
                        continue;
                    }

                    double dot = (vx * wx) + (vy * wy);
                    if (dot * dot <= Cos30Sq * vn2 * ((wx * wx) + (wy * wy)) || seen.Contains((c, j)))
                    {
                        continue;
                    }

                    const double Snap2 = SnapDist * SnapDist;
                    if (Seg.DistToSegment2(ga, gb, a) < Snap2 || Seg.DistToSegment2(ga, gb, b) < Snap2
                        || Seg.DistToSegment2(a, b, ga) < Snap2 || Seg.DistToSegment2(a, b, gb) < Snap2)
                    {
                        Seg.Project(ga, gb, a, b, out Point2 pa, out Point2 pb);
                        if (Seg.Dist2(pa, ga) > Seg.Dist2(pb, ga))
                        {
                            (pa, pb) = (pb, pa);
                        }

                        seen.Add((c, j));
                        output.Add(new PaintedLine(c, j, pa, pb, color, output.Count));
                    }
                }
            }
        }
    }

    /// <summary>整数包围盒（含边界）；空盒为 Min &gt; Max。</summary>
    internal readonly record struct Box(long MinX, long MinY, long MaxX, long MaxY)
    {
        public static Box Empty { get; } = new(long.MaxValue, long.MaxValue, long.MinValue, long.MinValue);

        public bool IsEmpty => MinX > MaxX;

        public static Box Of(Point2 a, Point2 b) => new(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.X, b.X), Math.Max(a.Y, b.Y));

        public static Box Of(PolygonSet set)
        {
            Box box = Empty;
            for (int i = 0; i < set.Count; i++)
            {
                foreach (Point2 p in set[i].Outer)
                {
                    box = box.Union(Of(p, p));
                }
            }

            return box;
        }

        public Box Union(Box o) => IsEmpty ? o : o.IsEmpty ? this : new(Math.Min(MinX, o.MinX), Math.Min(MinY, o.MinY), Math.Max(MaxX, o.MaxX), Math.Max(MaxY, o.MaxY));

        public Box Grow(long d) => IsEmpty ? this : new(MinX - d, MinY - d, MaxX + d, MaxY + d);

        public bool Contains(Point2 p) => p.X >= MinX && p.X <= MaxX && p.Y >= MinY && p.Y <= MaxY;

        public bool Overlaps(Box o) => !(o.MaxX < MinX || o.MinX > MaxX || o.MaxY < MinY || o.MinY > MaxY);

        /// <summary>Liang–Barsky 裁剪（原版 <c>Line::clip_with_bbox</c>，结果截断取整）；完全在外时返回 false。</summary>
        public bool ClipSegment(ref Point2 a, ref Point2 b)
        {
            double x0 = a.X, y0 = a.Y, dx = (double)b.X - a.X, dy = (double)b.Y - a.Y;
            double t0 = 0, t1 = 1;
            static bool Side(double p, double q, ref double lo, ref double hi)
            {
                if (p == 0)
                {
                    return q >= 0;
                }

                double r = q / p;
                if (p < 0)
                {
                    if (r > hi)
                    {
                        return false;
                    }

                    if (r > lo)
                    {
                        lo = r;
                    }
                }
                else
                {
                    if (r < lo)
                    {
                        return false;
                    }

                    if (r < hi)
                    {
                        hi = r;
                    }
                }

                return true;
            }

            if (!Side(-dx, x0 - MinX, ref t0, ref t1) || !Side(dx, MaxX - x0, ref t0, ref t1)
                || !Side(-dy, y0 - MinY, ref t0, ref t1) || !Side(dy, MaxY - y0, ref t0, ref t1))
            {
                return false;
            }

            Point2 na = new((long)(x0 + (t0 * dx)), (long)(y0 + (t0 * dy)));
            Point2 nb = new((long)(x0 + (t1 * dx)), (long)(y0 + (t1 * dy)));
            a = na;
            b = nb;
            return true;
        }
    }
}
