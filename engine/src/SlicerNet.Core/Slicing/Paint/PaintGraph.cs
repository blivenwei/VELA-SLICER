using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.Region.Clipper;
using SlicerNet.Core.Geo.SegmentVoronoi;
using C1 = SlicerNet.Core.Geo.Region.Clipper.Clipper1;

namespace SlicerNet.Core.Slicing.Paint;

/// <summary>着色轮廓的分区图〔Lix MultiMaterialSegmentation.cpp <c>MMU_Graph</c>、<c>build_graph</c>、<c>extract_colored_segments</c>〕，
/// 只读行为，结构自写。结点：全部轮廓点再加 Voronoi 顶点（与轮廓点或已有顶点重合的并入）；弧：轮廓弧单向、带线段颜色，内部弧为 Voronoi 边、双向、无颜色，同一对结点之间只有一条。
/// 建图只保留分隔两种颜色的 Voronoi 边（整条同色的轮廓强加一条），去掉悬挂结点，在各色段起点只留最长的内部弧，然后沿弧取左侧面得到各色区域。</summary>
internal sealed class PaintGraph
{
    private const long Eps = 100;                // SCALED_EPSILON
    private const double MergeEps2 = 1e-8;       // EPSILON²（1e-4 的平方）：Voronoi 顶点合并
    private const long ClipMargin = 10_000_000;  // scale_(10.)
    private const long ExtendBy = 15 * Eps;      // 轮廓线两端各延长 15ε 再求交
    private const int VertexUlps = 128;          // boost 顶点相等判据的 ULP 数

    private readonly List<(double X, double Y)> nodes = [];
    private readonly List<List<int>> nodeArcs = [];
    private readonly List<Arc> arcs = [];
    private int borderCount;
    private Point2 origin;

    private enum ArcKind : byte
    {
        Border,
        Inner,
    }

    private readonly record struct Arc(int From, int To, int Color, ArcKind Kind);

    /// <summary>
    /// 一层的侧面分区：各状态的区域（按轮廓弧取出的面，未合并）。线段 Voronoi 构造失败（输入线段相交等）时返回 null，由调用方按未分割处理。
    /// <paramref name="frameOrigin"/>：原版物体坐标系原点（线段 Voronoi 在该坐标系里构造与检出）。
    /// </summary>
    public static PolygonSet[]? Segment(List<ColoredLine>[] polygons, int states, CancellationToken ct, Point2 frameOrigin = default)
    {
        // 原版整张图在物体坐标系里建（顶点截断 / 取整、ULP 判据、查找格都依赖坐标系）：线段先整数平移到该坐标系，区域取出后平移回来。
        var colorPoly = new List<ColoredLine>[polygons.Length];
        for (int p = 0; p < polygons.Length; p++)
        {
            // 退化线段（两端重合）不进 Voronoi（本引擎的构造不收退化线段；原版 boost 当点处理）。
            var list = new List<ColoredLine>(polygons[p].Count);
            foreach (ColoredLine l in polygons[p])
            {
                if (l.A != l.B)
                {
                    list.Add(new ColoredLine(new Point2(l.A.X - frameOrigin.X, l.A.Y - frameOrigin.Y), new Point2(l.B.X - frameOrigin.X, l.B.Y - frameOrigin.Y), l.Color));
                }
            }

            colorPoly[p] = list;
        }

        var g = new PaintGraph { origin = frameOrigin };
        if (!g.Build(colorPoly, ct))
        {
            return null;
        }

        g.RemoveMultipleEdges(colorPoly);
        g.RemoveDanglingNodes();
        return g.Extract(states, ct);
    }

    private int NodeCount => nodes.Count;

    private bool InRange(int c) => c >= 0 && c < nodes.Count;

    private bool OnContour(int c) => c >= 0 && c < borderCount;

    private void AddNode(double x, double y)
    {
        nodes.Add((x, y));
        nodeArcs.Add([]);
    }

    /// <summary>加弧；两结点之间（任一方向）已有弧时不加。内部弧成对加两个方向。</summary>
    private void AppendEdge(int from, int to, int color = -1, ArcKind kind = ArcKind.Inner)
    {
        foreach (int a in nodeArcs[from])
        {
            if (arcs[a].To == to)
            {
                return;
            }
        }

        foreach (int a in nodeArcs[to])
        {
            if (arcs[a].To == from)
            {
                return;
            }
        }

        nodeArcs[from].Add(arcs.Count);
        arcs.Add(new Arc(from, to, color, kind));
        if (kind == ArcKind.Inner)
        {
            nodeArcs[to].Add(arcs.Count);
            arcs.Add(new Arc(to, from, color, kind));
        }
    }

    private void RemoveEdge(int from, int to)
    {
        RemoveArcTo(from, to);
        RemoveArcTo(to, from);
    }

    private void RemoveArcTo(int node, int to)
    {
        List<int> list = nodeArcs[node];
        for (int i = 0; i < list.Count; i++)
        {
            if (arcs[list[i]].To == to)
            {
                list.RemoveAt(i);
                return;
            }
        }
    }

    /// <summary>反复删去只剩一条弧的非轮廓结点〔<c>remove_nodes_with_one_arc</c>〕。</summary>
    private void RemoveDanglingNodes()
    {
        var queue = new Queue<int>();
        for (int n = borderCount; n < nodes.Count; n++)
        {
            if (nodeArcs[n].Count == 1)
            {
                queue.Enqueue(n);
            }
        }

        while (queue.Count > 0)
        {
            int from = queue.Dequeue();
            if (nodeArcs[from].Count == 0)
            {
                continue;
            }

            int to = arcs[nodeArcs[from][0]].To;
            RemoveEdge(from, to);
            if (nodeArcs[to].Count == 1 && to >= borderCount)
            {
                queue.Enqueue(to);
            }
        }
    }

    private bool Build(List<ColoredLine>[] colorPoly, CancellationToken ct)
    {
        int np = colorPoly.Length;
        var force = new bool[np];
        var polyOf = new List<int>();
        var localOf = new List<int>();
        var offset = new int[np];
        var lines = new List<ColoredLine>();
        for (int p = 0; p < np; p++)
        {
            List<ColoredLine> c = colorPoly[p];
            force[p] = c.TrueForAll(l => l.Color == c[0].Color);
            offset[p] = lines.Count;
            for (int i = 0; i < c.Count; i++)
            {
                lines.Add(c[i]);
                polyOf.Add(p);
                localOf.Add(i);
            }
        }

        if (lines.Count == 0)
        {
            return false;
        }

        var segments = new (Point2 A, Point2 B)[lines.Count];
        for (int i = 0; i < lines.Count; i++)
        {
            segments[i] = (lines[i].A, lines[i].B);
        }

        SegmentVoronoiDiagram vd;
        try
        {
            // 同原版 construct_voronoi（缺省检出并旋转修复）〔Lix MultiMaterialSegmentation.cpp〕；线段已在物体坐标系里。
            vd = SegmentVoronoiDiagram.BuildRepaired(segments, default, ct);
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }

        foreach (ColoredLine l in lines)
        {
            AddNode(l.A.X, l.A.Y);
        }

        // 轮廓弧：每条线段一条，自起点到下一条线段的起点。
        borderCount = nodes.Count;
        for (int p = 0; p < np; p++)
        {
            int n = colorPoly[p].Count;
            for (int i = 0; i < n; i++)
            {
                AppendEdge(offset[p] + i, offset[p] + ((i + 1) % n), colorPoly[p][i].Color, ArcKind.Border);
            }
        }

        Box box = Box.Of(lines);
        int[] vcolor = ColorVertices(vd, colorPoly, offset, box.Grow(Eps));

        ColoredLine PrevLine(int s)
        {
            int p = polyOf[s], n = colorPoly[p].Count, i = localOf[s];
            return lines[offset[p] + (i > 0 ? i - 1 : n - 1)];
        }

        ColoredLine NextLine(int s)
        {
            int p = polyOf[s], n = colorPoly[p].Count, i = localOf[s];
            return lines[offset[p] + ((i + 1) % n)];
        }

        Box clipBox = box.Grow(ClipMargin);
        double clipDiag = Math.Sqrt(((double)(clipBox.MaxX - clipBox.MinX) * (clipBox.MaxX - clipBox.MinX)) + ((double)(clipBox.MaxY - clipBox.MinY) * (clipBox.MaxY - clipBox.MinY)));
        double dimMax = Math.Max(clipBox.MaxX - clipBox.MinX, clipBox.MaxY - clipBox.MinY);
        var processed = new bool[vd.EdgeCount];
        void Mark(int e)
        {
            processed[e] = true;
            processed[SegmentVoronoiDiagram.Twin(e)] = true;
        }

        int ColorOf(int v) => v >= 0 ? vcolor[v] : -1;

        // 第一遍：与轮廓相关的边〔build_graph〕。
        for (int e = 0; e < vd.EdgeCount; e++)
        {
            ct.ThrowIfCancellationRequested();
            int s1 = vd.SourceIndex(vd.Cell(e)), s2 = vd.SourceIndex(vd.Cell(SegmentVoronoiDiagram.Twin(e)));
            if (s1 > s2 || processed[e])
            {
                continue;
            }

            int v0 = vd.Vertex0(e), v1 = vd.Vertex1(e);
            ColoredLine cl = lines[s1];
            if (vd.IsInfinite(e))
            {
                // 无穷边经过轮廓点、两端没有 Voronoi 顶点：与轮廓线求交，接到较近的线段端点。
                if ((v0 < 0 && v1 < 0) || !ClipInfinite(vd, segments, e, dimMax, out Point2 sa, out Point2 sb))
                {
                    continue;
                }

                if (IntersectExtended(cl.A, cl.B, sa, sb, out Point2 ip))
                {
                    Arc border = arcs[s1];
                    int from = v1 >= 0 ? vcolor[v1] : vcolor[v0];
                    int to = Seg.Dist2(cl.A, ip) < Seg.Dist2(cl.B, ip) ? border.From : border.To;
                    if (from != to && InRange(from) && InRange(to))
                    {
                        AppendEdge(from, to);
                        Mark(e);
                    }
                }

                continue;
            }

            int c0 = vcolor[v0], c1 = vcolor[v1];
            if ((OnContour(c0) && OnContour(c1)) || c0 == c1)
            {
                continue; // 两端都在轮廓上，或两端并成同一结点
            }

            (Point2 ea, Point2 eb) = ClipFinite(vd, e, clipBox, clipDiag);
            ColoredLine prev = PrevLine(s1), next = NextLine(s1);
            int poly = polyOf[s1];
            if (!InRange(c0) || !InRange(c1))
            {
                // 一端在包围盒外：在盒内的那一端与轮廓线（先孪生侧、再本侧）求交后接到较近的端点。
                if (InRange(c0) && !OnContour(c0))
                {
                    AttachOutside(e, c0, ea, eb, lines[s2], arcs[s2], cl, arcs[s1]);
                    Mark(e);
                }

                if (InRange(c1) && !OnContour(c1))
                {
                    AttachOutside(e, c1, ea, eb, lines[s2], arcs[s2], cl, arcs[s1]);
                    Mark(e);
                }
            }
            else if (OnContour(c0) || OnContour(c1))
            {
                Mark(e);
                bool atStart = OnContour(c0);
                Point2 near = atStart ? ea : eb, far = atStart ? eb : ea;
                bool closerToStart = Seg.Dist2(near, cl.A) < Seg.Dist2(near, cl.B);
                ColoredLine side = closerToStart ? prev : next;
                bool inside = closerToStart ? PointsInside(prev, cl, far) : PointsInside(cl, next, far);
                if ((side.Color != cl.Color || force[poly]) && inside)
                {
                    AppendEdge(c0, c1);
                    force[poly] = false;
                }
            }
            else if (IntersectExtended(cl.A, cl.B, ea, eb, out Point2 ip))
            {
                Mark(e);
                Point2 real0 = Truncate(nodes[c0]), real1 = Truncate(nodes[c1]);
                if (Seg.Dist2(ip, cl.A) < Seg.Dist2(ip, cl.B))
                {
                    if (prev.Color != cl.Color)
                    {
                        int at = arcs[s1].From;
                        if (PointsInside(prev, cl, real0))
                        {
                            AppendEdge(c0, at);
                        }

                        if (PointsInside(prev, cl, real1))
                        {
                            AppendEdge(c1, at);
                        }
                    }
                }
                else if (next.Color != cl.Color)
                {
                    int at = arcs[s1].To;
                    if (PointsInside(cl, next, real0))
                    {
                        AppendEdge(c0, at);
                    }

                    if (PointsInside(cl, next, real1))
                    {
                        AppendEdge(c1, at);
                    }
                }
            }
        }

        // 第二遍：其余两端都在图内的有限边。
        for (int e = 0; e < vd.EdgeCount; e++)
        {
            int s1 = vd.SourceIndex(vd.Cell(e)), s2 = vd.SourceIndex(vd.Cell(SegmentVoronoiDiagram.Twin(e)));
            if (s1 > s2 || processed[e])
            {
                continue;
            }

            int c0 = ColorOf(vd.Vertex0(e)), c1 = ColorOf(vd.Vertex1(e));
            if (!vd.IsInfinite(e) && InRange(c0) && InRange(c1) && c0 != c1)
            {
                AppendEdge(c0, c1);
            }

            Mark(e);
        }

        RemoveDanglingNodes();
        return true;
    }

    /// <summary>盒内一端 <paramref name="vertex"/> 接到孪生侧（否则本侧）轮廓线上离交点较近的端点〔build_graph〕。</summary>
    private void AttachOutside(int e, int vertex, Point2 ea, Point2 eb, ColoredLine twinLine, Arc twinArc, ColoredLine ownLine, Arc ownArc)
    {
        _ = e;
        if (IntersectExtended(twinLine.A, twinLine.B, ea, eb, out Point2 ip))
        {
            AppendEdge(vertex, Seg.Dist2(ip, twinLine.A) < Seg.Dist2(ip, twinLine.B) ? twinArc.From : twinArc.To);
        }
        else if (IntersectExtended(ownLine.A, ownLine.B, ea, eb, out ip))
        {
            AppendEdge(vertex, Seg.Dist2(ip, ownLine.A) < Seg.Dist2(ip, ownLine.B) ? ownArc.From : ownArc.To);
        }
    }

    /// <summary>
    /// Voronoi 顶点归到图结点〔<c>append_voronoi_vertices</c>〕：与所在两单元线段的起点相等（boost 的 ULP 判据）→ 该轮廓点；否则在包围盒（外扩 ε）内时，
    /// 3ε 内有轮廓点 → 最近的轮廓点；ε/10 内没有已建的 Voronoi 结点 → 新结点；有则与平方距离 ≤ EPSILON² 的合并，没有可合并的也建新结点。盒外为 −1。
    /// </summary>
    private int[] ColorVertices(SegmentVoronoiDiagram vd, List<ColoredLine>[] colorPoly, int[] offset, Box box)
    {
        // 顶点的入射边同 boost voronoi_diagram::_build：按存储次序最后一条以该顶点为起点的半边（修复图照原版 copy_to_local 沿用）。
        var incident = new int[vd.VertexCount];
        Array.Fill(incident, -1);
        for (int e = 0; e < vd.EdgeCount; e++)
        {
            int v = vd.Vertex0(e);
            if (v >= 0)
            {
                incident[v] = e;
            }
        }

        var contourPoints = new PointLookup(3 * Eps);
        for (int p = 0; p < colorPoly.Length; p++)
        {
            for (int i = 0; i < colorPoly[p].Count; i++)
            {
                Point2 a = colorPoly[p][i].A;
                contourPoints.Insert(a, a.X, a.Y, offset[p] + i);
            }
        }

        var voronoiPoints = new PointLookup(Eps);
        var color = new int[vd.VertexCount];
        for (int v = 0; v < vd.VertexCount; v++)
        {
            color[v] = -1;
            int e = incident[v];
            if (e < 0)
            {
                continue;
            }

            (double x, double y) = vd.Vertex(v);
            var vp = new Point2((long)x, (long)y);
            int from1 = arcs[vd.SourceIndex(vd.Cell(e))].From;
            int from2 = arcs[vd.SourceIndex(vd.Cell(SegmentVoronoiDiagram.Twin(e)))].From;
            if (UlpEqual(x, nodes[from1].X) && UlpEqual(y, nodes[from1].Y))
            {
                color[v] = from1;
            }
            else if (UlpEqual(x, nodes[from2].X) && UlpEqual(y, nodes[from2].Y))
            {
                color[v] = from2;
            }
            else if (box.Contains(vp))
            {
                if (contourPoints.Find(vp, out int c, out _))
                {
                    color[v] = c;
                }
                else if (!voronoiPoints.Find(vp, out _, out double d2) || d2 >= (Eps / 10.0) * (Eps / 10.0))
                {
                    color[v] = NewVoronoiNode(voronoiPoints, x, y);
                }
                else
                {
                    int merge = voronoiPoints.FirstWithin(vp, x, y, MergeEps2);
                    color[v] = merge >= 0 ? merge : NewVoronoiNode(voronoiPoints, x, y);
                }
            }
        }

        return color;
    }

    private int NewVoronoiNode(PointLookup lookup, double x, double y)
    {
        int id = NodeCount;
        lookup.Insert(new Point2(RoundAway(x), RoundAway(y)), x, y, id);
        AddNode(x, y);
        return id;
    }

    /// <summary>在各色段起点（有 ≥ 3 条弧时）只留最长的内部弧〔<c>remove_multiple_edges_in_vertices</c>〕；长度沿近乎直行（偏角 &lt; π/12）的二度结点链累计。</summary>
    private void RemoveMultipleEdges(List<ColoredLine>[] colorPoly)
    {
        int offset = 0;
        foreach (List<ColoredLine> poly in colorPoly)
        {
            foreach ((int first, int _) in PaintLines.Runs(poly))
            {
                int node = offset + first;
                if (nodeArcs[node].Count < 3)
                {
                    continue;
                }

                var check = new List<(int Arc, double Length)>();
                foreach (int a in nodeArcs[node])
                {
                    if (arcs[a].Kind == ArcKind.Inner)
                    {
                        check.Add((a, ChainLength(node, a)));
                    }
                }

                StableSort.Sort(check, Comparer<(int Arc, double Length)>.Create(static (x, y) => y.Length.CompareTo(x.Length)));
                while (check.Count > 1)
                {
                    RemoveEdge(node, arcs[check[^1].Arc].To);
                    check.RemoveAt(check.Count - 1);
                }
            }

            offset += poly.Count;
        }
    }

    private double ChainLength(int start, int startArc)
    {
        var used = new HashSet<int> { startArc };
        int arc = startArc;
        int idx = start;
        double total = Dist(arcs[arc].To, idx);
        while (nodeArcs[arcs[arc].To].Count == 2)
        {
            bool found = false;
            int at = arcs[arc].To;
            foreach (int a in nodeArcs[at])
            {
                Arc n = arcs[a];
                if (n.Kind != ArcKind.Inner || used.Contains(a) || n.To == idx)
                {
                    continue;
                }

                (double fx, double fy) = Unit(nodes[idx].X - nodes[at].X, nodes[idx].Y - nodes[at].Y);
                (double sx, double sy) = Unit(nodes[n.To].X - nodes[at].X, nodes[n.To].Y - nodes[at].Y);
                double angle = Math.Acos(Math.Clamp((fx * sx) + (fy * sy), -1.0, 1.0));
                if ((fx * sy) - (fy * sx) < 0)
                {
                    angle = (2.0 * Math.PI) - angle;
                }

                if (Math.Abs(angle - Math.PI) >= Math.PI / 12)
                {
                    continue;
                }

                idx = at;
                arc = a;
                total += Dist(arcs[arc].To, idx);
                used.Add(a);
                found = true;
                break;
            }

            if (!found)
            {
                break;
            }
        }

        return total;
    }

    /// <summary>
    /// 沿轮廓弧取面〔<c>extract_colored_segments</c>〕：从每条未用的轮廓弧起，每步取最左的未用弧（轮廓弧限同色），回到起点且该点的弧都用过为止；
    /// 面逆时针且至少 3 点时收为该色区域，否则从尾部逐条退回、以直线封口，取第一个不自交且逆时针的面。
    /// </summary>
    private PolygonSet[] Extract(int states, CancellationToken ct)
    {
        var used = new bool[arcs.Count];
        var paths = new List<List<C1.IntPoint>>[states];
        for (int s = 0; s < states; s++)
        {
            paths[s] = [];
        }

        for (int node = 0; node < borderCount; node++)
        {
            ct.ThrowIfCancellationRequested();
            foreach (int arcIdx in nodeArcs[node])
            {
                Arc arc = arcs[arcIdx];
                if (arc.Kind == ArcKind.Inner || used[arcIdx])
                {
                    continue;
                }

                used[arcIdx] = true;
                var face = new List<(int Arc, (double X, double Y) A, (double X, double Y) B)> { (arcIdx, nodes[arc.From], nodes[arc.To]) };
                (double X, double Y) start = nodes[arc.From];
                (double X, double Y) lineA = nodes[arc.From], lineB = nodes[arc.To];
                int current = arcIdx;
                do
                {
                    int next = NextArc(used, lineA, lineB, current, arc.Color);
                    if (used[next])
                    {
                        break;
                    }

                    face.Add((next, nodes[arcs[next].From], nodes[arcs[next].To]));
                    used[next] = true;
                    lineA = nodes[arcs[next].From];
                    lineB = nodes[arcs[next].To];
                    current = next;
                }
                while (nodes[arcs[current].To] != start || !AllUsed(used, arcs[current].To));

                if ((uint)arc.Color >= (uint)states)
                {
                    continue;
                }

                Point2[] poly = FacePolygon(face);
                if (poly.Length >= 3 && Support.ClassicGeo.RingArea(poly) >= 0)
                {
                    paths[arc.Color].Add(ToEnginePath(poly));
                    continue;
                }

                while (face.Count > 1)
                {
                    used[face[^1].Arc] = false;
                    face.RemoveAt(face.Count - 1);
                    face.Add((-1, face[^1].B, face[0].A));
                    poly = FacePolygon(face);
                    if (!SelfIntersects(poly) && poly.Length >= 3 && Support.ClassicGeo.RingArea(poly) >= 0)
                    {
                        paths[arc.Color].Add(ToEnginePath(poly));
                        break;
                    }

                    face.RemoveAt(face.Count - 1);
                }
            }
        }

        var output = new PolygonSet[states];
        for (int s = 0; s < states; s++)
        {
            output[s] = paths[s].Count == 0 ? PolygonSet.Empty : Clipper1Ops.FromPaths(paths[s]);
        }

        return output;
    }

    private bool AllUsed(bool[] used, int node)
    {
        foreach (int a in nodeArcs[node])
        {
            if (!used[a])
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// 下一条弧〔<c>get_next_arc</c>〕：终点的出弧中去掉回到当前线段起点的、用过的、异色轮廓弧（当前弧为异色轮廓弧时全部去掉），
    /// 按与当前线段反向的夹角（逆时针 0–2π）从小到大取第一条；没有候选时返回当前弧。
    /// </summary>
    private int NextArc(bool[] used, (double X, double Y) lineA, (double X, double Y) lineB, int current, int color)
    {
        Arc orig = arcs[current];
        (double px, double py) = Unit(lineA.X - lineB.X, lineA.Y - lineB.Y);
        int best = -1;
        double bestAngle = double.MaxValue;
        foreach (int a in nodeArcs[orig.To])
        {
            Arc arc = arcs[a];
            if (nodes[arc.To] == lineA || used[a])
            {
                continue;
            }

            if ((orig.Kind == ArcKind.Border && orig.Color != color) || (arc.Kind == ArcKind.Border && arc.Color != color))
            {
                continue;
            }

            (double nx, double ny) = Unit(nodes[arc.To].X - nodes[arc.From].X, nodes[arc.To].Y - nodes[arc.From].Y);
            double angle = Math.Acos(Math.Clamp((nx * px) + (ny * py), -1.0, 1.0));
            if ((nx * py) - (ny * px) < 0.0)
            {
                angle = (2.0 * Math.PI) - angle;
            }

            if (angle < bestAngle)
            {
                bestAngle = angle;
                best = a;
            }
        }

        return best >= 0 ? best : current;
    }

    /// <summary>物体坐标系的面平移回本引擎坐标（整数平移）。</summary>
    private List<C1.IntPoint> ToEnginePath(Point2[] poly)
    {
        for (int i = 0; i < poly.Length; i++)
        {
            poly[i] = new Point2(poly[i].X + origin.X, poly[i].Y + origin.Y);
        }

        return Clipper1Ops.ToPath(poly);
    }

    private static Point2[] FacePolygon(List<(int Arc, (double X, double Y) A, (double X, double Y) B)> face)
    {
        var poly = new Point2[face.Count];
        for (int i = 0; i < face.Count; i++)
        {
            poly[i] = new Point2(RoundAway(face[i].A.X), RoundAway(face[i].A.Y));
        }

        return poly;
    }

    private static bool SelfIntersects(Point2[] poly)
    {
        int n = poly.Length;
        for (int i = 0; i < n; i++)
        {
            for (int j = i + 2; j < Math.Min(n, n + i - 1); j++)
            {
                if (Seg.Intersect(poly[i], poly[(i + 1) % n], poly[j], poly[(j + 1) % n], out _))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// 从相邻两条轮廓线的公共点出发、指向 <paramref name="p"/> 的方向是否朝多边形内〔<c>points_inside</c>〕：两线左法向（单位化后）之和作内法向，点积 &gt; 0。
    /// </summary>
    private static bool PointsInside(ColoredLine first, ColoredLine second, Point2 p)
    {
        (double ax, double ay) = Unit(-((double)first.B.Y - first.A.Y), (double)first.B.X - first.A.X);
        (double bx, double by) = Unit(-((double)second.B.Y - second.A.Y), (double)second.B.X - second.A.X);
        (double nx, double ny) = Unit(ax + bx, ay + by);
        (double ex, double ey) = Unit((double)p.X - first.B.X, (double)p.Y - first.B.Y);
        return (nx * ex) + (ny * ey) > 0.0;
    }

    private static bool IntersectExtended(Point2 a, Point2 b, Point2 oa, Point2 ob, out Point2 p)
    {
        (double ux, double uy) = Unit((double)b.X - a.X, (double)b.Y - a.Y);
        long ox = (long)(ExtendBy * ux), oy = (long)(ExtendBy * uy);
        return Seg.Intersect(new Point2(a.X - ox, a.Y - oy), new Point2(b.X + ox, b.Y + oy), oa, ob, out p);
    }

    /// <summary>
    /// 有限边裁到包围盒〔<c>clip_finite_voronoi_edge</c>〕：两端都在盒内或都在盒外时取两端（截断）；一端在外时，外端改为沿边方向离内端"盒对角线长"的点。
    /// </summary>
    private static (Point2 A, Point2 B) ClipFinite(SegmentVoronoiDiagram vd, int e, Box box, double diag)
    {
        (double x0, double y0) = vd.Vertex(vd.Vertex0(e));
        (double x1, double y1) = vd.Vertex(vd.Vertex1(e));
        bool in0 = box.Contains(x0, y0), in1 = box.Contains(x1, y1);
        if (in0 != in1)
        {
            (double ux, double uy) = Unit(x1 - x0, y1 - y0);
            if (!in0)
            {
                x0 = x1 - (ux * diag);
                y0 = y1 - (uy * diag);
            }
            else
            {
                x1 = x0 + (ux * diag);
                y1 = y0 + (uy * diag);
            }
        }

        return (new Point2((long)x0, (long)y0), new Point2((long)x1, (long)y1));
    }

    /// <summary>有一个端点的无穷边取一段〔Lix VoronoiVisualUtils.hpp <c>clip_infinite_edge</c>〕：方向取两点单元连线的法向（或线段单元的法向），
    /// 长度按 <paramref name="dimMax"/> / max(|dx|, |dy|) 放大；两侧都是线段单元时不取。</summary>
    private static bool ClipInfinite(SegmentVoronoiDiagram vd, (Point2 A, Point2 B)[] segments, int e, double dimMax, out Point2 a, out Point2 b)
    {
        a = b = default;
        int c1 = vd.Cell(e), c2 = vd.Cell(SegmentVoronoiDiagram.Twin(e));
        bool p1 = vd.ContainsPoint(c1), p2 = vd.ContainsPoint(c2);
        if (!p1 && !p2)
        {
            return false;
        }

        int v0 = vd.Vertex0(e), v1 = vd.Vertex1(e);
        double dx, dy;
        if (p1 && p2)
        {
            Point2 q1 = CellPoint(vd, segments, c1), q2 = CellPoint(vd, segments, c2);
            if (v0 < 0)
            {
                (q1, q2) = (q2, q1);
            }

            dx = (double)q1.Y - q2.Y;
            dy = (double)q2.X - q1.X;
        }
        else
        {
            (Point2 sa, Point2 sb) = segments[vd.SourceIndex(p1 ? c2 : c1)];
            dx = (double)sb.Y - sa.Y;
            dy = (double)sa.X - sb.X;
        }

        double k = dimMax / Math.Max(Math.Abs(dx), Math.Abs(dy));
        if (v0 < 0)
        {
            (double x, double y) = vd.Vertex(v1);
            a = new Point2((long)(x + (dx * k)), (long)(y + (dy * k)));
            b = new Point2((long)x, (long)y);
        }
        else
        {
            (double x, double y) = vd.Vertex(v0);
            a = new Point2((long)x, (long)y);
            b = new Point2((long)(x + (dx * k)), (long)(y + (dy * k)));
        }

        return true;
    }

    private static Point2 CellPoint(SegmentVoronoiDiagram vd, (Point2 A, Point2 B)[] segments, int c) =>
        vd.SourceCategory(c) == VoronoiSourceCategory.SegmentStartPoint ? segments[vd.SourceIndex(c)].A : segments[vd.SourceIndex(c)].B;

    private double Dist(int a, int b) => Math.Sqrt(((nodes[a].X - nodes[b].X) * (nodes[a].X - nodes[b].X)) + ((nodes[a].Y - nodes[b].Y) * (nodes[a].Y - nodes[b].Y)));

    /// <summary>单位化；零向量原样返回（同 Eigen <c>normalized()</c>）。</summary>
    private static (double X, double Y) Unit(double x, double y)
    {
        double n = Math.Sqrt((x * x) + (y * y));
        return n > 0 ? (x / n, y / n) : (x, y);
    }

    private static Point2 Truncate((double X, double Y) p) => new((long)p.X, (long)p.Y);

    /// <summary><c>std::round</c>：半数远离零。</summary>
    internal static long RoundAway(double v)
    {
        double t = Math.Truncate(v);
        return (long)(Math.Abs(v - t) >= 0.5 ? t + Math.Sign(v) : t);
    }

    private static bool UlpEqual(double a, double b)
    {
        long ia = BitConverter.DoubleToInt64Bits(a), ib = BitConverter.DoubleToInt64Bits(b);
        ia = ia < 0 ? long.MinValue - ia : ia;
        ib = ib < 0 ? long.MinValue - ib : ib;
        Int128 d = (Int128)ia - ib;
        return d <= VertexUlps && d >= -VertexUlps;
    }

    /// <summary>整数包围盒（含边界）。</summary>
    private readonly record struct Box(long MinX, long MinY, long MaxX, long MaxY)
    {
        public static Box Of(List<ColoredLine> lines)
        {
            long x0 = long.MaxValue, y0 = long.MaxValue, x1 = long.MinValue, y1 = long.MinValue;
            foreach (ColoredLine l in lines)
            {
                x0 = Math.Min(x0, l.A.X);
                y0 = Math.Min(y0, l.A.Y);
                x1 = Math.Max(x1, l.A.X);
                y1 = Math.Max(y1, l.A.Y);
            }

            return new Box(x0, y0, x1, y1);
        }

        public Box Grow(long d) => new(MinX - d, MinY - d, MaxX + d, MaxY + d);

        public bool Contains(Point2 p) => p.X >= MinX && p.X <= MaxX && p.Y >= MinY && p.Y <= MaxY;

        public bool Contains(double x, double y) => x >= MinX && x <= MaxX && y >= MinY && y <= MaxY;
    }

    /// <summary>半径内最近点查找（原版 <c>ClosestPointInRadiusLookup</c> 的行为〔Lix Point.hpp〕）：格宽为不小于 2r + 4 的 2 的幂，查询点取最近格角，查其周围 4 格；
    /// 平方距离 &lt; r² 才算命中，同距离先插入者胜。</summary>
    private sealed class PointLookup
    {
        private readonly long radius;
        private readonly int log2;
        private readonly long resolution;
        private readonly Dictionary<(long, long), List<(Point2 P, double X, double Y, int Id)>> cells = [];

        public PointLookup(long radius)
        {
            this.radius = radius;
            long want = (2 * radius) + 4;
            int l = 0;
            while ((1L << l) < want)
            {
                l++;
            }

            log2 = l;
            resolution = 1L << l;
        }

        public void Insert(Point2 p, double x, double y, int id)
        {
            var key = (p.X >> log2, p.Y >> log2);
            if (!cells.TryGetValue(key, out List<(Point2, double, double, int)>? list))
            {
                list = [];
                cells[key] = list;
            }

            list.Add((p, x, y, id));
        }

        public bool Find(Point2 q, out int id, out double d2)
        {
            id = -1;
            d2 = double.MaxValue;
            long cx = (q.X + (resolution >> 1)) >> log2, cy = (q.Y + (resolution >> 1)) >> log2;
            for (long dy = -1; dy < 1; dy++)
            {
                for (long dx = -1; dx < 1; dx++)
                {
                    if (!cells.TryGetValue((cx + dx, cy + dy), out List<(Point2 P, double X, double Y, int Id)>? list))
                    {
                        continue;
                    }

                    foreach ((Point2 p, _, _, int pid) in list)
                    {
                        double d = Seg.Dist2(p, q);
                        if (d < d2)
                        {
                            d2 = d;
                            id = pid;
                        }
                    }
                }
            }

            if (id >= 0 && d2 < (double)radius * radius)
            {
                return true;
            }

            id = -1;
            d2 = double.MaxValue;
            return false;
        }

        /// <summary>查询格内（平方距离 &lt; r²）第一个与 (x, y) 的浮点平方距离 ≤ <paramref name="limit2"/> 的点；没有时为 −1。</summary>
        public int FirstWithin(Point2 q, double x, double y, double limit2)
        {
            long cx = (q.X + (resolution >> 1)) >> log2, cy = (q.Y + (resolution >> 1)) >> log2;
            for (long dy = -1; dy < 1; dy++)
            {
                for (long dx = -1; dx < 1; dx++)
                {
                    if (!cells.TryGetValue((cx + dx, cy + dy), out List<(Point2 P, double X, double Y, int Id)>? list))
                    {
                        continue;
                    }

                    foreach ((Point2 p, double px, double py, int pid) in list)
                    {
                        if (Seg.Dist2(p, q) < (double)radius * radius && ((x - px) * (x - px)) + ((y - py) * (y - py)) <= limit2)
                        {
                            return pid;
                        }
                    }
                }
            }

            return -1;
        }
    }
}
