using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Slicing.Paint;

/// <summary>严格面片按层间平板投影成环〔Lix TriangleMeshSlicer.cpp <c>slice_mesh_slabs</c> 等〕，只读行为，结构自写。顶面取朝上（及退化）的三角形，底面取朝下（及退化）的；
/// 相邻三角形朝向不同的边视为开边。每块平板收集下切平面交线、平板内开边段、上切平面交线（反向），按顶点号与边号首尾相接串成环；串不成环的开链丢弃（原版同样丢弃，斜面条带因此可能整条缺失）。</summary>
internal static class PaintSlabs
{
    private enum Kind
    {
        General,
        Top,
        Bottom,
        TopBottom,
        Slab,
    }

    private enum Facing
    {
        Up,
        Down,
        Vertical,
        Degenerate,
    }

    private enum Cut
    {
        None,
        Slicing,
        Cutting,
    }

    /// <summary>一条交线：端点各带顶点号或边号（另一个为 −1）。</summary>
    private struct Line
    {
        public Point2 A;
        public Point2 B;
        public int AId;
        public int BId;
        public int EdgeA;
        public int EdgeB;
        public Kind Kind;

        public static Line Empty => new() { AId = -1, BId = -1, EdgeA = -1, EdgeB = -1 };

        public void Reverse()
        {
            (A, B) = (B, A);
            (AId, BId) = (BId, AId);
            (EdgeA, EdgeB) = (EdgeB, EdgeA);
        }
    }

    private sealed class SlabLines(int n)
    {
        public List<Line>[] AtSlice { get; } = NewLists(n);

        public List<Line>[] Between { get; } = NewLists(n);
    }

    /// <summary>
    /// 一个零件一个状态的严格面片投影。<paramref name="vertices"/> 为放置后的顶点（nm），<paramref name="triangles"/> 每 3 个下标一个三角形，
    /// <paramref name="mirrored"/> 为放置变换行列式为负。返回每层的顶面环与底面环（未求并；无则为 null）。
    /// <paramref name="verticalPoints"/> 非 null 时追加每个竖直（非退化）三角形的重心〔Lix <c>vertical_points</c>，原版另带法向，调用方不用〕：
    /// x、y 截成整数 nm（原版 <c>cast&lt;coord_t&gt;</c>），z 向上取整（层号按"切片高度 ≥ z"查找，整数切片高度下与原值比较等价）。
    /// </summary>
    public static (List<Point2[]>?[] Top, List<Point2[]>?[] Bottom) Slice(
        PaintVertex[] vertices, int[] triangles, bool mirrored, IReadOnlyList<long> zs, int maxParallel, CancellationToken ct, List<Point3>? verticalPoints = null)
    {
        ArgumentNullException.ThrowIfNull(vertices);
        ArgumentNullException.ThrowIfNull(triangles);
        ArgumentNullException.ThrowIfNull(zs);
        int n = zs.Count;
        int faces = triangles.Length / 3;
        var top = new List<Point2[]>?[n];
        var bottom = new List<Point2[]>?[n];
        if (n == 0 || faces == 0)
        {
            return (top, bottom);
        }

        var facing = new Facing[faces];
        for (int f = 0; f < faces; f++)
        {
            facing[f] = FacingOf(vertices, triangles, f, mirrored);
            if (verticalPoints is not null && facing[f] == Facing.Vertical)
            {
                PaintVertex a = vertices[triangles[3 * f]], b = vertices[triangles[(3 * f) + 1]], c = vertices[triangles[(3 * f) + 2]];
                verticalPoints.Add(new Point3((long)((a.X + b.X + c.X) / 3), (long)((a.Y + b.Y + c.Y) / 3), (long)Math.Ceiling((a.Z + b.Z + c.Z) / 3)));
            }
        }

        (int[] neighbors, int[] edgeIds, int numEdges) = Topology(triangles, vertices.Length);
        var linesTop = new SlabLines(n);
        var linesBottom = new SlabLines(n);
        var local = new int[3];
        for (int f = 0; f < faces; f++)
        {
            ct.ThrowIfCancellationRequested();
            Facing fo = facing[f];
            if (fo is Facing.Up or Facing.Degenerate)
            {
                MaskNeighbors(neighbors, facing, f, Facing.Up, local);
                Facet(vertices, triangles, f, local, edgeIds, numEdges, zs, true, linesTop);
            }

            if (fo is Facing.Down or Facing.Degenerate)
            {
                MaskNeighbors(neighbors, facing, f, Facing.Down, local);
                Facet(vertices, triangles, f, local, edgeIds, numEdges, zs, false, linesBottom);
            }
        }

        var options = new ParallelOptions { MaxDegreeOfParallelism = maxParallel, CancellationToken = ct };
        Parallel.For(0, n, options, i =>
        {
            top[i] = Loops(linesTop, i, n, numEdges, true);
            bottom[i] = Loops(linesBottom, i, n, numEdges, false);
        });

        return (top, bottom);
    }

    /// <summary>朝向：xy 截成整数 nm 求叉积乘镜像符号；为 0 时有重合顶点为退化，否则竖直。</summary>
    private static Facing FacingOf(PaintVertex[] v, int[] t, int f, bool mirrored)
    {
        PaintVertex a = v[t[3 * f]], b = v[t[(3 * f) + 1]], c = v[t[(3 * f) + 2]];
        Point2 pa = Xy(a), pb = Xy(b), pc = Xy(c);
        Int128 d = ((Int128)(pb.X - pa.X) * (pc.Y - pb.Y)) - ((Int128)(pb.Y - pa.Y) * (pc.X - pb.X));
        if (mirrored)
        {
            d = -d;
        }

        return d > 0 ? Facing.Up : d < 0 ? Facing.Down : a == b || a == c || b == c ? Facing.Degenerate : Facing.Vertical;
    }

    private static Point2 Xy(PaintVertex v) => new((long)v.X, (long)v.Y);

    /// <summary>相邻关系与边号〔Lix <c>create_face_neighbors_index</c>、<c>its_face_edge_ids</c>〕：按面序逐边，取序号更大、含反向边且该边尚未配对的第一个面为邻面（只配反向）；
    /// 边号按面序逐边分配：邻面序号更大或没有邻面时取新号，邻面在前时沿用其号。反向边按起点顶点的边槽表（压缩行表）查找，
    /// 结果与 <see cref="TopologyLegacy"/> 逐项相同（<c>PaintSlabsTopologyTests</c>）。<paramref name="vertexCount"/> 为顶点池大小。</summary>
    internal static (int[] Neighbors, int[] EdgeIds, int NumEdges) Topology(int[] t, int vertexCount)
    {
        int faces = t.Length / 3;
        int slots = 3 * faces;

        // 起点顶点 → 边槽（按面序）：start[v]..start[v + 1] 为以 v 为起点的边槽在 bySource 中的区间。
        var start = new int[vertexCount + 1];
        for (int slot = 0; slot < slots; slot++)
        {
            start[t[slot] + 1]++;
        }

        for (int v = 0; v < vertexCount; v++)
        {
            start[v + 1] += start[v];
        }

        var fill = (int[])start.Clone();
        var bySource = new int[slots];
        for (int slot = 0; slot < slots; slot++)
        {
            bySource[fill[t[slot]]++] = slot;
        }

        var pair = new int[slots];
        Array.Fill(pair, -1);
        for (int slot = 0; slot < slots; slot++)
        {
            if (pair[slot] != -1)
            {
                continue;
            }

            int f = slot / 3, k = slot % 3;
            int a = t[slot], b = t[(3 * f) + ((k + 1) % 3)];
            for (int q = start[b]; q < start[b + 1]; q++)
            {
                int o = bySource[q];
                int of = o / 3;
                if (t[(3 * of) + (((o % 3) + 1) % 3)] == a && of > f && pair[o] == -1)
                {
                    pair[slot] = o;
                    pair[o] = slot;
                    break;
                }
            }
        }

        return EdgeNumbers(pair);
    }

    /// <summary><see cref="Topology"/> 的旧写法（按有向边建字典），结果相同。新写法核实前保留，只由测试对照调用。</summary>
    internal static (int[] Neighbors, int[] EdgeIds, int NumEdges) TopologyLegacy(int[] t)
    {
        int faces = t.Length / 3;
        var byEdge = new Dictionary<(int, int), List<int>>(); // 有向边 → 含它的边槽（按面序）
        for (int slot = 0; slot < 3 * faces; slot++)
        {
            int f = slot / 3, k = slot % 3;
            var key = (t[slot], t[(3 * f) + ((k + 1) % 3)]);
            if (!byEdge.TryGetValue(key, out List<int>? list))
            {
                list = [];
                byEdge.Add(key, list);
            }

            list.Add(slot);
        }

        var pair = new int[3 * faces];
        Array.Fill(pair, -1);
        for (int slot = 0; slot < 3 * faces; slot++)
        {
            if (pair[slot] != -1)
            {
                continue;
            }

            int f = slot / 3, k = slot % 3;
            if (byEdge.TryGetValue((t[(3 * f) + ((k + 1) % 3)], t[slot]), out List<int>? others))
            {
                foreach (int o in others)
                {
                    if (o / 3 > f && pair[o] == -1)
                    {
                        pair[slot] = o;
                        pair[o] = slot;
                        break;
                    }
                }
            }
        }

        return EdgeNumbers(pair);
    }

    /// <summary>由边槽配对求邻面与边号（两种相邻关系写法共用）。</summary>
    private static (int[] Neighbors, int[] EdgeIds, int NumEdges) EdgeNumbers(int[] pair)
    {
        var neighbors = new int[pair.Length];
        var edgeIds = new int[pair.Length];
        int num = 0;
        for (int slot = 0; slot < pair.Length; slot++)
        {
            int o = pair[slot];
            neighbors[slot] = o < 0 ? -1 : o / 3;
            if (o < 0)
            {
                edgeIds[slot] = num++;
            }
            else if (o / 3 > slot / 3)
            {
                edgeIds[slot] = num;
                edgeIds[o] = num++;
            }
        }

        return (neighbors, edgeIds, num);
    }

    /// <summary>邻面朝向不同（非同向也非退化）时该边按开边处理。</summary>
    private static void MaskNeighbors(int[] neighbors, Facing[] facing, int f, Facing want, int[] local)
    {
        for (int k = 0; k < 3; k++)
        {
            int nb = neighbors[(3 * f) + k];
            local[k] = nb >= 0 && (facing[nb] == want || facing[nb] == Facing.Degenerate) ? nb : -1;
        }
    }

    /// <summary>z_k ≥ z 的第一个 k。</summary>
    private static int LowerBound(IReadOnlyList<long> zs, int from, double z)
    {
        int lo = from, hi = zs.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >>> 1;
            if (zs[mid] < z)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        return lo;
    }

    /// <summary>z_k &gt; z 的第一个 k。</summary>
    private static int UpperBound(IReadOnlyList<long> zs, int from, double z)
    {
        int lo = from, hi = zs.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >>> 1;
            if (zs[mid] <= z)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        return lo;
    }

    /// <summary>一个三角形按平板出线〔<c>slice_facet_with_slabs</c>〕。</summary>
    private static void Facet(PaintVertex[] vs, int[] t, int f, int[] nb, int[] edgeIds, int numEdges, IReadOnlyList<long> zs, bool fromTop, SlabLines lines)
    {
        int n = zs.Count;
        PaintVertex[] v = [vs[t[3 * f]], vs[t[(3 * f) + 1]], vs[t[(3 * f) + 2]]];
        int[] ids = [t[3 * f], t[(3 * f) + 1], t[(3 * f) + 2]];
        int[] edges = [edgeIds[3 * f], edgeIds[(3 * f) + 1], edgeIds[(3 * f) + 2]];
        double minZ = Math.Min(v[0].Z, Math.Min(v[1].Z, v[2].Z));
        double maxZ = Math.Max(v[0].Z, Math.Max(v[1].Z, v[2].Z));
        bool horizontal = minZ == maxZ;
        int minL = LowerBound(zs, 0, minZ);
        int maxL = UpperBound(zs, minL, maxZ);

        if (minL == maxL || horizontal)
        {
            if (horizontal && minL < n && zs[minL] == minZ)
            {
                // 水平面恰在切平面上：开边记在该切平面（顶面）或其上一切平面（底面）上
                int lineId = fromTop ? minL : minL + 1;
                if (lineId < n)
                {
                    for (int e = 0; e < 3; e++)
                    {
                        if (nb[e] == -1)
                        {
                            int j = (e + 1) % 3;
                            lines.AtSlice[lineId].Add(new Line { A = Xy(v[e]), B = Xy(v[j]), AId = ids[e], BId = ids[j], EdgeA = -1, EdgeB = -1, Kind = fromTop ? Kind.Bottom : Kind.Top });
                        }
                    }
                }

                return;
            }

            // 整个三角形在两切平面之间（或最低之下 / 最高之上）
            int slab;
            if (fromTop)
            {
                if (maxL == 0)
                {
                    return;
                }

                slab = maxL - 1;
            }
            else
            {
                if (minL == n)
                {
                    return;
                }

                slab = minL;
            }

            for (int e = 0; e < 3; e++)
            {
                if (nb[e] == -1)
                {
                    int j = (e + 1) % 3;
                    var l = new Line { A = Xy(v[e]), B = Xy(v[j]), AId = ids[e], BId = ids[j], EdgeA = -1, EdgeB = -1, Kind = Kind.Slab };
                    Emit(lines, slab, l, !fromTop);
                }
            }

            return;
        }

        int low = v[1].Z == minZ ? 1 : v[2].Z == minZ ? 2 : 0;
        Line prev = Line.Empty;
        for (int it = minL; it < maxL; it++)
        {
            (Cut type, Line il) = SliceFacet(zs[it], v, ids, edges, low);
            if (type != Cut.None)
            {
                if (il.Kind is Kind.Top or Kind.Bottom)
                {
                    // 边落在切平面上：开边照记；有邻面时只由上侧三角形记一次（TopBottom）
                    int e = type == Cut.Cutting ? (il.AId == ids[0] ? 0 : il.AId == ids[1] ? 1 : 2) : (il.BId == ids[0] ? 0 : il.BId == ids[1] ? 1 : 2);
                    if (nb[e] == -1)
                    {
                        type = Cut.Slicing;
                    }
                    else if (il.Kind == Kind.Top)
                    {
                        il.Kind = Kind.TopBottom;
                    }
                }

                if (type == Cut.Slicing)
                {
                    if (!fromTop)
                    {
                        il.Reverse();
                    }

                    lines.AtSlice[it].Add(il);
                }
            }

            if (!fromTop || it != 0)
            {
                int slab = fromTop ? it - 1 : it;
                for (int e = 0; e < 3; e++)
                {
                    if (nb[e] != -1)
                    {
                        continue;
                    }

                    int edge = edges[e];
                    int j = (e + 1) % 3;
                    bool thisCut = il.EdgeA == edge || il.EdgeB == edge;
                    bool prevCut = prev.EdgeA == edge || prev.EdgeB == edge;
                    bool up = v[j].Z > v[e].Z;
                    if (thisCut && prevCut)
                    {
                        var l = new Line { A = prev.EdgeA == edge ? prev.A : prev.B, B = il.EdgeA == edge ? il.A : il.B, AId = -1, BId = -1, EdgeA = edge, EdgeB = edge + numEdges, Kind = Kind.Slab };
                        Emit(lines, slab, l, fromTop != up);
                    }
                    else if (thisCut)
                    {
                        var l = new Line { A = Xy(up ? v[e] : v[j]), B = il.EdgeA == edge ? il.A : il.B, AId = up ? ids[e] : ids[j], BId = -1, EdgeA = -1, EdgeB = edge + numEdges, Kind = Kind.Slab };
                        Emit(lines, slab, l, fromTop != up);
                    }
                    else if (prevCut)
                    {
                        var l = new Line { A = prev.EdgeA == edge ? prev.A : prev.B, B = Xy(up ? v[j] : v[e]), AId = -1, BId = up ? ids[j] : ids[e], EdgeA = edge, EdgeB = -1, Kind = Kind.Slab };
                        Emit(lines, slab, l, fromTop != up);
                    }
                    else if (v[e].Z < zs[it] || v[j].Z < zs[it])
                    {
                        // 两端都在本平板内（可有一端碰下切平面）
                        bool inside = it == minL || v[e].Z > zs[it - 1] || v[j].Z > zs[it - 1];
                        if (inside)
                        {
                            var l = new Line { A = Xy(v[e]), B = Xy(v[j]), AId = ids[e], BId = ids[j], EdgeA = -1, EdgeB = -1, Kind = Kind.Slab };
                            Emit(lines, slab, l, !fromTop);
                        }
                    }
                }
            }

            prev = il;
        }

        if (fromTop || maxL != n)
        {
            // 最后一个切平面之上的部分归最后一块平板
            int it = maxL - 1;
            int slab = fromTop ? maxL - 1 : maxL;
            for (int e = 0; e < 3; e++)
            {
                if (nb[e] != -1)
                {
                    continue;
                }

                int edge = edges[e];
                int j = (e + 1) % 3;
                if (prev.EdgeA == edge || prev.EdgeB == edge)
                {
                    bool up = v[j].Z > v[e].Z;
                    var l = new Line { A = prev.EdgeA == edge ? prev.A : prev.B, B = Xy(up ? v[j] : v[e]), AId = -1, BId = up ? ids[j] : ids[e], EdgeA = edge, EdgeB = -1, Kind = Kind.Slab };
                    Emit(lines, slab, l, fromTop != up);
                }
                else if (v[e].Z > zs[it] || v[j].Z > zs[it])
                {
                    var l = new Line { A = Xy(v[e]), B = Xy(v[j]), AId = ids[e], BId = ids[j], EdgeA = -1, EdgeB = -1, Kind = Kind.Slab };
                    Emit(lines, slab, l, !fromTop);
                }
            }
        }
    }

    private static void Emit(SlabLines lines, int slab, Line l, bool reverse)
    {
        if (reverse)
        {
            l.Reverse();
        }

        lines.Between[slab].Add(l);
    }

    /// <summary>
    /// 三角形与切平面 z 的交线〔<c>slice_facet</c>〕：自最低顶点起逐边；整条边在平面上时，第三点在下为 Top（Slicing，反向），在上为 Bottom（Cutting）；
    /// 顶点在平面上记顶点号（与上一个同号的不重记）；边穿过平面时按顶点号小者为 a 求交点（t ≤ 0、≥ 1 取端点），记边号。两点时成一般交线（第二点 → 第一点）。
    /// </summary>
    private static (Cut Type, Line Line) SliceFacet(long z, PaintVertex[] v, int[] ids, int[] edges, int low)
    {
        var points = new (Point2 P, int Id, int Edge)[3];
        int count = 0;
        int onLayer = -1;
        for (int j = 0; j < 3; j++)
        {
            int k = (low + j) % 3;
            int l = (k + 1) % 3;
            int edge = edges[k];
            int aIdx = k, bIdx = l;
            if (v[aIdx].Z == z && v[bIdx].Z == z)
            {
                bool thirdBelow = v[0].Z < z || v[1].Z < z || v[2].Z < z;
                var line = new Line { EdgeA = -1, EdgeB = -1 };
                Cut type;
                if (thirdBelow)
                {
                    line.Kind = Kind.Top;
                    type = Cut.Slicing;
                    (aIdx, bIdx) = (bIdx, aIdx);
                }
                else
                {
                    line.Kind = Kind.Bottom;
                    type = Cut.Cutting;
                }

                line.A = Xy(v[aIdx]);
                line.B = Xy(v[bIdx]);
                line.AId = ids[aIdx];
                line.BId = ids[bIdx];
                return (type, line);
            }

            if (v[aIdx].Z == z)
            {
                AddVertexPoint(points, ref count, ref onLayer, Xy(v[aIdx]), ids[aIdx]);
            }
            else if (v[bIdx].Z == z)
            {
                AddVertexPoint(points, ref count, ref onLayer, Xy(v[bIdx]), ids[bIdx]);
            }
            else if ((v[aIdx].Z < z && v[bIdx].Z > z) || (v[bIdx].Z < z && v[aIdx].Z > z))
            {
                if (ids[aIdx] > ids[bIdx])
                {
                    (aIdx, bIdx) = (bIdx, aIdx);
                }

                PaintVertex a = v[aIdx], b = v[bIdx];
                double tt = (z - b.Z) / (a.Z - b.Z);
                if (tt <= 0)
                {
                    AddVertexPoint(points, ref count, ref onLayer, Xy(a), ids[aIdx]);
                }
                else if (tt >= 1)
                {
                    AddVertexPoint(points, ref count, ref onLayer, Xy(b), ids[bIdx]);
                }
                else
                {
                    var p = new Point2((long)Math.Floor(b.X + ((a.X - b.X) * tt) + 0.5), (long)Math.Floor(b.Y + ((a.Y - b.Y) * tt) + 0.5));
                    points[count++] = (p, -1, edge);
                }
            }
        }

        if (count == 2)
        {
            return (Cut.Slicing, new Line { A = points[1].P, B = points[0].P, AId = points[1].Id, BId = points[0].Id, EdgeA = points[1].Edge, EdgeB = points[0].Edge, Kind = Kind.General });
        }

        return (Cut.None, Line.Empty);
    }

    private static void AddVertexPoint((Point2 P, int Id, int Edge)[] points, ref int count, ref int onLayer, Point2 p, int id)
    {
        if (onLayer == -1 || points[onLayer].Id != id)
        {
            onLayer = count;
            points[count++] = (p, id, -1);
        }
    }

    /// <summary>一块平板的环〔<c>make_slab_loops</c>〕：下切平面交线（去 Top）、平板内开边、上切平面交线（去 Bottom，反向，边号加边数）。</summary>
    private static List<Point2[]>? Loops(SlabLines lines, int idx, int n, int numEdges, bool fromTop)
    {
        int below = fromTop ? idx : idx - 1;
        int above = fromTop ? idx + 1 : idx;
        bool hasBelow = fromTop || idx > 0;
        bool hasAbove = !fromTop || idx + 1 < n;
        var input = new List<Line>();
        if (hasBelow)
        {
            foreach (Line l in lines.AtSlice[below])
            {
                if (l.Kind != Kind.Top)
                {
                    input.Add(l);
                }
            }
        }

        input.AddRange(lines.Between[idx]);
        if (hasAbove)
        {
            foreach (Line src in lines.AtSlice[above])
            {
                if (src.Kind != Kind.Bottom)
                {
                    Line l = src;
                    l.Reverse();
                    l.EdgeA = l.EdgeA >= 0 ? l.EdgeA + numEdges : l.EdgeA;
                    l.EdgeB = l.EdgeB >= 0 ? l.EdgeB + numEdges : l.EdgeB;
                    input.Add(l);
                }
            }
        }

        return input.Count == 0 ? null : Chain(input);
    }

    /// <summary>
    /// 按三角形连通性贪心串环〔<c>chain_lines_by_triangle_connectivity</c>〕：依次取未用的线为起点，下一条先找起点边号等于本线终点边号的，
    /// 再找起点顶点号等于本线终点顶点号的；找不到时，首线起点与末线终点同边号或同顶点号即成环，否则为开链（丢弃）。候选并列时取输入次序在前者。
    /// </summary>
    private static List<Point2[]>? Chain(List<Line> lines)
    {
        var byEdge = new Dictionary<int, List<int>>();
        var byVertex = new Dictionary<int, List<int>>();
        for (int i = 0; i < lines.Count; i++)
        {
            if (lines[i].EdgeA != -1)
            {
                (byEdge.TryGetValue(lines[i].EdgeA, out List<int>? l) ? l : byEdge[lines[i].EdgeA] = []).Add(i);
            }

            if (lines[i].AId != -1)
            {
                (byVertex.TryGetValue(lines[i].AId, out List<int>? l) ? l : byVertex[lines[i].AId] = []).Add(i);
            }
        }

        var used = new bool[lines.Count];
        List<Point2[]>? loops = null;
        var pts = new List<Point2>();
        for (int seed = 0; seed < lines.Count; seed++)
        {
            if (used[seed])
            {
                continue;
            }

            used[seed] = true;
            Line first = lines[seed];
            Line last = first;
            pts.Clear();
            pts.Add(first.A);
            while (true)
            {
                int next = -1;
                if (last.EdgeB != -1)
                {
                    next = FirstUnused(byEdge, last.EdgeB, used);
                }

                if (next < 0 && last.BId != -1)
                {
                    next = FirstUnused(byVertex, last.BId, used);
                }

                if (next < 0)
                {
                    if ((first.EdgeA != -1 && first.EdgeA == last.EdgeB) || (first.AId != -1 && first.AId == last.BId))
                    {
                        (loops ??= []).Add([.. pts]);
                    }

                    break;
                }

                last = lines[next];
                used[next] = true;
                pts.Add(last.A);
            }
        }

        return loops;
    }

    private static int FirstUnused(Dictionary<int, List<int>> map, int key, bool[] used)
    {
        if (map.TryGetValue(key, out List<int>? list))
        {
            foreach (int i in list)
            {
                if (!used[i])
                {
                    return i;
                }
            }
        }

        return -1;
    }

    private static List<Line>[] NewLists(int n)
    {
        var a = new List<Line>[n];
        for (int i = 0; i < n; i++)
        {
            a[i] = [];
        }

        return a;
    }
}
