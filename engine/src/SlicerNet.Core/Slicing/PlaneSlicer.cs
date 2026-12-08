using System;
using System.Collections.Generic;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.Slicing;

public sealed record RawRing(Point2[] Points, bool Trusted);

public sealed record LayerReport(
    int Segments,
    int RawRings,
    int OpenChainsAfterL0,
    int L1Connections,
    long L1Length,
    int L2Dropped,
    long L2DroppedLength,
    int L2Closed,
    long L2ClosedLength,
    int UntrustedRings,
    int PatchRings,
    bool Overlap);

public enum OpenChainPolicy
{
    Discard = 0,
    ForceClose = 1,
}

public enum SlicingMode
{
    Regular = 0,
    EvenOdd = 1,
    CloseHoles = 2,

    /// <summary>螺旋花瓶阈值层以上〔Lix TriangleMeshSlicer.cpp PositiveLargestContour〕：各环转逆时针按正向求面，只留外轮廓面积最大的一块。不是配置取值。</summary>
    PositiveLargestContour = 3,
}

public sealed record SliceOptions
{
    /// <summary>P-4 = 2 mm，照原版补缝半径〔Lix TriangleMeshSlicer.cpp max_gap〕。引擎内部参数，不是配置键。</summary>
    public const long DefaultCloseDistanceNm = 2_000_000;

    public long CloseDistanceNm { get; init; } = DefaultCloseDistanceNm;

    public OpenChainPolicy OpenChains { get; init; } = OpenChainPolicy.Discard;

    public static SliceOptions Default { get; } = new();
}

internal sealed record PlaneSlice(RawRing[] Rings, LayerReport Report);

/// <summary>
/// 一个规范化零件网格对一组 Z 的平面切片。构建时排序去重 Z 并建立"Z 下标 → 三角形"表；
/// 之后 <see cref="SliceAt"/> 对任一 Z 是纯函数，可多线程并发调用。
/// </summary>
internal sealed class PlaneSlicer
{
    private readonly NormalizedMesh mesh;
    private readonly long[] zs;
    private readonly int[] rowStart;
    private readonly int[] rowTris;
    private readonly bool[] coplanar;

    public PlaneSlicer(NormalizedMesh mesh, IEnumerable<long> heights)
    {
        this.mesh = mesh;
        var list = new List<long>(heights);
        StableSort.Sort(list);
        var unique = new List<long>(list.Count);
        foreach (long z in list)
        {
            if (unique.Count == 0 || unique[^1] != z)
            {
                unique.Add(z);
            }
        }

        zs = [.. unique];

        // 三角形在 h 产生线段 ⇔ z_min < h ≤ z_max；按 Z 建 CSR，行内按三角形下标升序。
        int n = mesh.TriangleCount;
        var lo = new int[n];
        var hi = new int[n];
        var counts = new int[zs.Length + 1];
        for (int t = 0; t < n; t++)
        {
            long zmin = long.MaxValue, zmax = long.MinValue;
            for (int k = 0; k < 3; k++)
            {
                long z = mesh.Vertices[mesh.Triangles[(3 * t) + k]].Z;
                zmin = Math.Min(zmin, z);
                zmax = Math.Max(zmax, z);
            }

            lo[t] = UpperBound(zs, zmin);
            hi[t] = UpperBound(zs, zmax) - 1;
            for (int i = lo[t]; i <= hi[t]; i++)
            {
                counts[i + 1]++;
            }
        }

        rowStart = new int[zs.Length + 1];
        for (int i = 0; i < zs.Length; i++)
        {
            rowStart[i + 1] = rowStart[i] + counts[i + 1];
        }

        rowTris = new int[rowStart[zs.Length]];
        var fill = (int[])rowStart.Clone();
        for (int t = 0; t < n; t++)
        {
            for (int i = lo[t]; i <= hi[t]; i++)
            {
                rowTris[fill[i]++] = t;
            }
        }

        coplanar = mesh.CoplanarEdges;
    }

    /// <summary>
    /// 各三角形边（下标 3t + e）是否为"同一平面的两个三角形共享的流形边"：两三角形法向点积 &gt; 0，且各自的对顶点到对方平面的距离
    /// 都 ≤ 1 nm。平面取三角形第 0 顶点为原点、(b − a) × (c − a) 归一化为法向，退化三角形不算〔照 Lix TriangleMeshSlicer.cpp <c>coplanar_edges</c>〕。
    /// </summary>
    internal static bool[] CoplanarEdges(NormalizedMesh mesh)
    {
        int n = mesh.TriangleCount;
        int[] tri = mesh.Triangles;
        Point3[] v = mesh.Vertices;
        var flags = new bool[3 * n];
        var edges = new List<(ulong Key, int Slot)>();
        for (int k = 0; k < 3 * n; k++)
        {
            if (mesh.EdgeKinds[k] == MeshEdgeKind.Manifold)
            {
                edges.Add((MeshNormalizer.EdgeKey(tri[k], tri[(3 * (k / 3)) + ((k % 3) + 1) % 3]), k));
            }
        }

        StableSort.Sort(edges, Comparer<(ulong Key, int Slot)>.Create(static (a, b) => a.Key.CompareTo(b.Key)));
        for (int i = 0; i + 1 < edges.Count; i++)
        {
            if (edges[i].Key != edges[i + 1].Key)
            {
                continue;
            }

            int a = edges[i].Slot, b = edges[i + 1].Slot;
            if (Plane(v, tri, a / 3) is { } pa && Plane(v, tri, b / 3) is { } pb
                && (pa.Nx * pb.Nx) + (pa.Ny * pb.Ny) + (pa.Nz * pb.Nz) > 0
                && Math.Abs(Distance(pa, v[tri[(3 * (b / 3)) + ((b % 3) + 2) % 3]])) <= 1.0
                && Math.Abs(Distance(pb, v[tri[(3 * (a / 3)) + ((a % 3) + 2) % 3]])) <= 1.0)
            {
                flags[a] = true;
                flags[b] = true;
            }

            i++;
        }

        return flags;
    }

    private static (Point3 O, double Nx, double Ny, double Nz)? Plane(Point3[] v, int[] tri, int t)
    {
        Point3 a = v[tri[3 * t]], b = v[tri[(3 * t) + 1]], c = v[tri[(3 * t) + 2]];
        double ux = b.X - a.X, uy = b.Y - a.Y, uz = b.Z - a.Z;
        double wx = c.X - a.X, wy = c.Y - a.Y, wz = c.Z - a.Z;
        double nx = (uy * wz) - (uz * wy), ny = (uz * wx) - (ux * wz), nz = (ux * wy) - (uy * wx);
        double len = Math.Sqrt((nx * nx) + (ny * ny) + (nz * nz));
        return len > 0 ? (a, nx / len, ny / len, nz / len) : null;
    }

    private static double Distance((Point3 O, double Nx, double Ny, double Nz) p, Point3 q) =>
        (p.Nx * (q.X - p.O.X)) + (p.Ny * (q.Y - p.O.Y)) + (p.Nz * (q.Z - p.O.Z));

    public ReadOnlySpan<long> Heights => zs;

    public List<int> UnsectionedComponents()
    {
        var result = new List<int>();
        for (int c = 0; c < mesh.Components.Length; c++)
        {
            ComponentInfo info = mesh.Components[c];
            int k = UpperBound(zs, info.ZMin);
            if (k >= zs.Length || zs[k] > info.ZMax)
            {
                result.Add(c);
            }
        }

        return result;
    }

    public PlaneSlice SliceAt(long h, long closeDistance, OpenChainPolicy policy, System.Threading.CancellationToken cancellation = default)
    {
        var cancel = new CancelCheck(cancellation);
        int zi = LowerBound(zs, h);
        if (zi >= zs.Length || zs[zi] != h)
        {
            throw new SlicingException("slice height was not registered with the part slicer");
        }

        var segs = new List<Segment>();
        for (int k = rowStart[zi]; k < rowStart[zi + 1]; k++)
        {
            cancel.Tick();
            MakeSegment(rowTris[k], h, segs);
        }

        cancel.Now();

        return Chain(segs, closeDistance, policy);
    }

    // ---- 分类、交点、线段方向
    private void MakeSegment(int t, long h, List<Segment> segs)
    {
        int[] tri = mesh.Triangles;
        Point3[] v = mesh.Vertices;
        Endpoint start = default, end = default;
        bool haveStart = false, haveEnd = false;
        for (int e = 0; e < 3; e++)
        {
            int p = tri[(3 * t) + e];
            int q = tri[(3 * t) + ((e + 1) % 3)];
            bool upP = v[p].Z >= h, upQ = v[q].Z >= h;
            if (upP && !upQ)
            {
                start = MakeEndpoint(p, q, upVertex: p, h, mesh.EdgeKinds[(3 * t) + e]);
                start = start with { Coplanar = !start.IsVertex && coplanar[(3 * t) + e] };
                haveStart = true;
            }
            else if (!upP && upQ)
            {
                end = MakeEndpoint(p, q, upVertex: q, h, mesh.EdgeKinds[(3 * t) + e]);
                haveEnd = true;
            }
        }

        if (!haveStart || !haveEnd)
        {
            return; // 不跨越 h（CSR 已排除，防御）
        }

        if (start.IsVertex && end.IsVertex && start.Key == end.Key)
        {
            return; // 只在一点触及 h 的顶点：零长线段删除
        }

        segs.Add(new Segment(start, end, mesh.Ordinals[t], mesh.Component[t], mesh.Components[mesh.Component[t]].Trusted));
    }

    private Endpoint MakeEndpoint(int p, int q, int upVertex, long h, MeshEdgeKind kind)
    {
        Point3 u = mesh.Vertices[upVertex];
        CentredSliceFrame? frame = mesh.Frame;
        if (u.Z == h)
        {
            return new Endpoint(frame?.Vertex(upVertex) ?? new Point2(u.X, u.Y), (ulong)(uint)upVertex, IsVertex: true, OnManifoldEdge: false, Coplanar: false);
        }

        Point2 at = frame?.Intersect(p, q, h) ?? Intersect(mesh.Vertices[p], mesh.Vertices[q], h);
        return new Endpoint(at, MeshNormalizer.EdgeKey(p, q), IsVertex: false, OnManifoldEdge: kind == MeshEdgeKind.Manifold, Coplanar: false);
    }

    /// <summary>
    /// x = r((x0·(z1 − h) + x1·(h − z0)) / (z1 − z0))，y 同理，一次舍入。交换端点时分子分母同时变号，结果不变。
    /// 允许域内乘积 &lt; 2^63、分子 &lt; 2^64，Int128 精确。
    /// </summary>
    internal static Point2 Intersect(Point3 a, Point3 b, long h)
    {
        Int128 den = (Int128)b.Z - a.Z;
        Int128 wa = (Int128)b.Z - h;
        Int128 wb = (Int128)h - a.Z;
        Int128 x = Rounding.HalfUp((a.X * wa) + (b.X * wb), den);
        Int128 y = Rounding.HalfUp((a.Y * wa) + (b.Y * wb), den);
        return new Point2((long)x, (long)y);
    }

    // ---- 串环：L0 精确接合、L1 接合与补缝、L2
    private static PlaneSlice Chain(List<Segment> segs, long closeDistance, OpenChainPolicy policy)
    {
        int n = segs.Count;
        var next = new int[n];
        var prev = new int[n];
        Array.Fill(next, -1);
        Array.Fill(prev, -1);

        // (1) 流形边内部的端点：只与共享该边的另一三角形相连（终点 → 起点）。
        var manifoldStarts = new List<(ulong Key, int Seg)>();
        for (int s = 0; s < n; s++)
        {
            if (segs[s].Start.OnManifoldEdge)
            {
                manifoldStarts.Add((segs[s].Start.Key, s));
            }
        }

        StableSort.Sort(manifoldStarts, Comparer<(ulong Key, int Seg)>.Create(static (a, b) => a.Key.CompareTo(b.Key)));
        for (int s = 0; s < n; s++)
        {
            if (!segs[s].End.OnManifoldEdge)
            {
                continue;
            }

            int k = LowerBoundKey(manifoldStarts, segs[s].End.Key);
            if (k < manifoldStarts.Count && manifoldStarts[k].Key == segs[s].End.Key && prev[manifoldStarts[k].Seg] < 0)
            {
                Link(next, prev, s, manifoldStarts[k].Seg);
            }
        }

        // (2) 其余端点（顶点、边界边与非流形边内部）：按坐标分组，先同分量、再跨分量，按（分量，三角形序号）贪心配对。
        var freeEnds = new List<int>();
        var freeStarts = new List<int>();
        for (int s = 0; s < n; s++)
        {
            if (!segs[s].End.OnManifoldEdge)
            {
                freeEnds.Add(s);
            }

            if (!segs[s].Start.OnManifoldEdge)
            {
                freeStarts.Add(s);
            }
        }

        StableSort.Sort(freeEnds, Comparer<int>.Create((a, b) => CompareFree(segs[a].End.Point, segs[a], segs[b].End.Point, segs[b])));
        StableSort.Sort(freeStarts, Comparer<int>.Create((a, b) => CompareFree(segs[a].Start.Point, segs[a], segs[b].Start.Point, segs[b])));
        PairFree(segs, freeEnds, freeStarts, next, prev);

        // 链与环。
        var rings = new List<(List<Point2> Points, bool Trusted)>();
        var chains = new List<OpenChain>();
        var visited = new bool[n];
        for (int s = 0; s < n; s++)
        {
            if (prev[s] >= 0)
            {
                continue;
            }

            var pts = new List<Point2>();
            bool trusted = true;
            int cur = s, last = s;
            while (cur >= 0)
            {
                visited[cur] = true;
                if (cur == s || !segs[cur].Start.Coplanar)
                {
                    pts.Add(segs[cur].Start.Point); // 共面接点：链首保留，链中的不输出〔照 Lix TriangleMeshSlicer.cpp〕
                }

                trusted &= segs[cur].Trusted;
                last = cur;
                cur = next[cur];
            }

            chains.Add(new OpenChain(s, last, pts, trusted, segs[s].Start.Point, segs[last].End.Point, segs[s].Ordinal));
        }

        for (int s = 0; s < n; s++)
        {
            if (visited[s])
            {
                continue;
            }

            var pts = new List<Point2>();
            bool trusted = true;
            int cur = s;
            do
            {
                visited[cur] = true;
                if (!segs[cur].Start.Coplanar)
                {
                    pts.Add(segs[cur].Start.Point); // 闭环的共面接点（含种子点）不输出〔照 Lix TriangleMeshSlicer.cpp〕
                }

                trusted &= segs[cur].Trusted;
                cur = next[cur];
            }
            while (cur != s);
            rings.Add((pts, trusted));
        }

        int openAfterL0 = chains.Count;

        // L1（照原版〔Lix TriangleMeshSlicer.cpp make_loops〕）：链按（链首坐标，首段三角形序号）编号，
        // 先精确接合（同向、再允许反向），再在 P-4 内补缝（同向、再允许反向）；剩下的链进入 L2。
        StableSort.Sort(chains, Comparer<OpenChain>.Create(static (a, b) =>
        {
            int c = a.Head.CompareTo(b.Head);
            return c != 0 ? c : a.FirstOrdinal.CompareTo(b.FirstOrdinal);
        }));

        var polys = new List<OpenPoly>(chains.Count);
        for (int i = 0; i < chains.Count; i++)
        {
            var pts = new List<Point2>(chains[i].Points.Count + 1);
            AppendChain(pts, chains[i]);
            polys.Add(new OpenPoly(i, pts, chains[i].Trusted) { Length = PolylineLength(pts) });
        }

        var l1 = new L1Tally();
        if (polys.Count > 0)
        {
            JoinExact(polys, rings, reversed: false);
            JoinExact(polys, rings, reversed: true);
            if (closeDistance > 0)
            {
                CloseGaps(polys, rings, closeDistance, reversed: false, l1);
                CloseGaps(polys, rings, closeDistance, reversed: true, l1);
            }
        }

        // L2：仍开放的链照原版丢弃（P-5 = 丢弃）；强制闭合时从链尾直连链首（不可信组）。
        int l2Dropped = 0, l2Closed = 0;
        long l2DroppedLength = 0, l2ClosedLength = 0;
        foreach (OpenPoly o in polys)
        {
            if (o.Consumed)
            {
                continue;
            }

            if (policy == OpenChainPolicy.ForceClose)
            {
                l2Closed++;
                l2ClosedLength += Distance(o.Points[^1], o.Points[0]);
                rings.Add((o.Points, false));
            }
            else
            {
                l2Dropped++;
                l2DroppedLength += PolylineLength(o.Points);
            }
        }

        // 原始环规范化与排序。
        var result = new List<RawRing>(rings.Count);
        int untrusted = 0;
        foreach ((List<Point2> points, bool trusted) in rings)
        {
            Point2[] arr = [.. points];
            int len = Canonical.NormalizeRing(arr, knownSimple: false);
            if (len < 3 || AllCollinear(arr.AsSpan(0, len)))
            {
                continue;
            }

            Point2[] ring = MinRotation(arr.AsSpan(0, len));
            result.Add(new RawRing(ring, trusted));
            untrusted += trusted ? 0 : 1;
        }

        StableSort.Sort(result, Comparer<RawRing>.Create(static (a, b) =>
        {
            int c = Canonical.CompareRings(a.Points, b.Points);
            return c != 0 ? c : a.Trusted.CompareTo(b.Trusted);
        }));

        var report = new LayerReport(n, result.Count, openAfterL0, l1.Count, l1.Length, l2Dropped, l2DroppedLength, l2Closed, l2ClosedLength, untrusted, 0, Overlap: false);
        return new PlaneSlice([.. result], report);
    }

    // ---- L1：精确接合与补缝（照原版行为〔Lix TriangleMeshSlicer.cpp〕，自行实现）

    /// <summary>
    /// 精确接合：种子按长度从大到小（同长按链号），反复把链首坐标等于种子链尾的链接到尾部；<paramref name="reversed"/> 时链尾相同的链也可反向接入。
    /// 种子首尾重合即成环（去掉重复末点）；反向接成的环为顺时针时翻成逆时针（原版启发式，可能填掉孔）。接不上则放回。
    /// </summary>
    private static void JoinExact(List<OpenPoly> polys, List<(List<Point2> Points, bool Trusted)> rings, bool reversed)
    {
        var ends = new Dictionary<Point2, List<PolyEnd>>();
        foreach (OpenPoly o in polys)
        {
            if (!o.Consumed)
            {
                AddEnd(ends, new PolyEnd(o, Start: true));
                if (reversed)
                {
                    AddEnd(ends, new PolyEnd(o, Start: false));
                }
            }
        }

        foreach (OpenPoly seed in BySeedOrder(polys))
        {
            if (seed.Consumed)
            {
                continue;
            }

            seed.Consumed = true;
            while (true)
            {
                Point2 tail = seed.Points[^1];
                PolyEnd? hit = null;
                if (ends.TryGetValue(tail, out List<PolyEnd>? list))
                {
                    foreach (PolyEnd e in list)
                    {
                        if (!e.Poly.Consumed && (hit is not { } h || EndBefore(e, h)))
                        {
                            hit = e;
                        }
                    }
                }

                if (hit is not { } m)
                {
                    seed.Consumed = false;
                    break;
                }

                if (reversed)
                {
                    RemoveEnd(ends, new PolyEnd(seed, Start: false), tail);
                }

                Attach(seed, m, skipFirst: true);
                if (reversed)
                {
                    AddEnd(ends, new PolyEnd(seed, Start: false));
                }

                if (seed.Points[0] == seed.Points[^1])
                {
                    seed.Points.RemoveAt(seed.Points.Count - 1);
                    EmitRing(seed, rings, reorient: reversed);
                    break;
                }
            }
        }
    }

    /// <summary>
    /// 补缝（P-4 为半径）：种子按当前长度从大到小（同长按链号），每步取离种子链尾最近、平方距离 &lt; P-4² 的未用链首（<paramref name="reversed"/> 时也取链尾，反向接入；同距按链号、链首先于链尾）。
    /// 种子首尾平方距离 &lt; P-4² 时可闭合；同时还有更远候选时，只在闭合距离 &lt; 0.3 × 种子折线长时闭合（原版"避免闭合短于缝宽的环"的启发式）。
    /// </summary>
    private static void CloseGaps(List<OpenPoly> polys, List<(List<Point2> Points, bool Trusted)> rings, long radius, bool reversed, L1Tally tally)
    {
        foreach (OpenPoly o in polys)
        {
            o.Length = o.Consumed ? 0 : PolylineLength(o.Points);
        }

        var grid = new EndGrid(radius);
        foreach (OpenPoly o in polys)
        {
            if (!o.Consumed)
            {
                grid.Add(new PolyEnd(o, Start: true));
                if (reversed)
                {
                    grid.Add(new PolyEnd(o, Start: false));
                }
            }
        }

        Int128 r2 = (Int128)radius * radius;
        foreach (OpenPoly seed in BySeedOrder(polys))
        {
            if (seed.Consumed)
            {
                continue;
            }

            if (reversed)
            {
                grid.Remove(new PolyEnd(seed, Start: false));
            }

            seed.Consumed = true;
            int joined = 1;
            while (true)
            {
                Point2 tail = seed.Points[^1];
                (PolyEnd? next, Int128 nextD2) = grid.Closest(tail, r2);
                Int128 closeD2 = Distance2(tail, seed.Points[0]);
                bool close = closeD2 < r2;
                if (next is not null && close && closeD2 < nextD2)
                {
                    long len = PolylineLength(seed.Points);
                    close = 100 * closeD2 < (Int128)9 * len * len;
                }

                if (close)
                {
                    grid.Remove(new PolyEnd(seed, Start: true));
                    if (closeD2 == 0)
                    {
                        seed.Points.RemoveAt(seed.Points.Count - 1);
                    }
                    else
                    {
                        tally.Add(ISqrt(closeD2));
                    }

                    EmitRing(seed, rings, reorient: reversed && joined > 1);
                    break;
                }

                if (next is not { } m)
                {
                    seed.Consumed = false;
                    if (reversed)
                    {
                        grid.Add(new PolyEnd(seed, Start: false));
                    }

                    break;
                }

                if (nextD2 > 0)
                {
                    tally.Add(ISqrt(nextD2));
                }

                grid.Remove(new PolyEnd(m.Poly, Start: true));
                if (reversed)
                {
                    grid.Remove(new PolyEnd(m.Poly, Start: false));
                }

                Attach(seed, m, skipFirst: nextD2 == 0);
                joined++;
            }
        }
    }

    private static List<OpenPoly> BySeedOrder(List<OpenPoly> polys)
    {
        var order = new List<OpenPoly>(polys.Count);
        foreach (OpenPoly o in polys)
        {
            if (!o.Consumed)
            {
                order.Add(o);
            }
        }

        StableSort.Sort(order, Comparer<OpenPoly>.Create(static (a, b) =>
        {
            int c = b.Length.CompareTo(a.Length);
            return c != 0 ? c : a.Index.CompareTo(b.Index);
        }));
        return order;
    }

    private static void Attach(OpenPoly seed, PolyEnd m, bool skipFirst)
    {
        List<Point2> src = m.Poly.Points;
        if (m.Start)
        {
            for (int i = skipFirst ? 1 : 0; i < src.Count; i++)
            {
                seed.Points.Add(src[i]);
            }
        }
        else
        {
            for (int i = src.Count - (skipFirst ? 2 : 1); i >= 0; i--)
            {
                seed.Points.Add(src[i]);
            }
        }

        seed.Length += m.Poly.Length;
        seed.Trusted &= m.Poly.Trusted;
        m.Poly.Consumed = true;
        m.Poly.Points = [];
        m.Poly.Length = 0;
    }

    private static void EmitRing(OpenPoly seed, List<(List<Point2> Points, bool Trusted)> rings, bool reorient)
    {
        if (seed.Points.Count >= 3)
        {
            if (reorient && SignedArea2(seed.Points) < 0)
            {
                seed.Points.Reverse();
            }

            rings.Add((seed.Points, seed.Trusted));
        }

        seed.Points = [];
        seed.Consumed = true;
    }

    private static Int128 SignedArea2(List<Point2> pts)
    {
        Int128 s = 0;
        for (int i = 0, j = pts.Count - 1; i < pts.Count; j = i++)
        {
            s += ((Int128)pts[j].X * pts[i].Y) - ((Int128)pts[i].X * pts[j].Y);
        }

        return s;
    }

    private static Int128 Distance2(Point2 a, Point2 b)
    {
        Int128 dx = (Int128)b.X - a.X, dy = (Int128)b.Y - a.Y;
        return (dx * dx) + (dy * dy);
    }

    private static bool EndBefore(PolyEnd a, PolyEnd b) =>
        a.Poly.Index != b.Poly.Index ? a.Poly.Index < b.Poly.Index : a.Start && !b.Start;

    private static void AddEnd(Dictionary<Point2, List<PolyEnd>> ends, PolyEnd e)
    {
        Point2 key = e.Point;
        if (!ends.TryGetValue(key, out List<PolyEnd>? list))
        {
            list = [];
            ends[key] = list;
        }

        list.Add(e);
    }

    private static void RemoveEnd(Dictionary<Point2, List<PolyEnd>> ends, PolyEnd e, Point2 at)
    {
        if (ends.TryGetValue(at, out List<PolyEnd>? list))
        {
            list.Remove(e);
        }
    }

    /// <summary>补缝用的端点网格：格宽为半径，查询看 3 × 3 格，取平方距离严格小于半径平方的最近者（同距按 <see cref="EndBefore"/>）。</summary>
    private sealed class EndGrid(long radius)
    {
        private readonly Dictionary<(long, long), List<PolyEnd>> cells = [];

        public void Add(PolyEnd e)
        {
            (long, long) key = Cell(e.Point);
            if (!cells.TryGetValue(key, out List<PolyEnd>? list))
            {
                list = [];
                cells[key] = list;
            }

            list.Add(e);
        }

        public void Remove(PolyEnd e)
        {
            if (e.Poly.Points.Count > 0 && cells.TryGetValue(Cell(e.Point), out List<PolyEnd>? list))
            {
                list.Remove(e);
            }
        }

        public (PolyEnd? End, Int128 D2) Closest(Point2 p, Int128 limit)
        {
            (long cx, long cy) = Cell(p);
            PolyEnd? best = null;
            Int128 bestD2 = 0;
            for (long dy = -1; dy <= 1; dy++)
            {
                for (long dx = -1; dx <= 1; dx++)
                {
                    if (!cells.TryGetValue((cx + dx, cy + dy), out List<PolyEnd>? list))
                    {
                        continue;
                    }

                    foreach (PolyEnd e in list)
                    {
                        if (e.Poly.Consumed)
                        {
                            continue;
                        }

                        Int128 d2 = Distance2(p, e.Point);
                        if (d2 < limit && (best is not { } b || d2 < bestD2 || (d2 == bestD2 && EndBefore(e, b))))
                        {
                            best = e;
                            bestD2 = d2;
                        }
                    }
                }
            }

            return (best, bestD2);
        }

        private (long, long) Cell(Point2 p) => (FloorDiv(p.X, radius), FloorDiv(p.Y, radius));

        private static long FloorDiv(long a, long b)
        {
            long q = a / b;
            return (a % b != 0 && (a < 0) != (b < 0)) ? q - 1 : q;
        }
    }

    private sealed class L1Tally
    {
        public int Count { get; private set; }

        public long Length { get; private set; }

        public void Add(long length)
        {
            Count++;
            Length += length;
        }
    }

    /// <summary>L1 中的一条开放折线（含链尾点）。</summary>
    private sealed class OpenPoly(int index, List<Point2> points, bool trusted)
    {
        public int Index { get; } = index;

        public List<Point2> Points { get; set; } = points;

        public bool Trusted { get; set; } = trusted;

        public long Length { get; set; }

        public bool Consumed { get; set; }
    }

    /// <summary>开放折线的一端：<see cref="Start"/> 为真是链首，否则链尾。</summary>
    private readonly record struct PolyEnd(OpenPoly Poly, bool Start)
    {
        public Point2 Point => Start ? Poly.Points[0] : Poly.Points[^1];
    }

    private static void PairFree(List<Segment> segs, List<int> ends, List<int> starts, int[] next, int[] prev)
    {
        int i = 0, j = 0;
        var groupEnds = new List<int>();
        var groupStarts = new List<int>();
        while (i < ends.Count && j < starts.Count)
        {
            Point2 pe = segs[ends[i]].End.Point, ps = segs[starts[j]].Start.Point;
            int c = pe.CompareTo(ps);
            if (c < 0)
            {
                i++;
                continue;
            }

            if (c > 0)
            {
                j++;
                continue;
            }

            groupEnds.Clear();
            groupStarts.Clear();
            while (i < ends.Count && segs[ends[i]].End.Point == pe)
            {
                groupEnds.Add(ends[i++]);
            }

            while (j < starts.Count && segs[starts[j]].Start.Point == pe)
            {
                groupStarts.Add(starts[j++]);
            }

            // 第一轮：同一流形连通分量内，各自按三角形序号顺序一一配对。
            var endUsed = new bool[groupEnds.Count];
            var startUsed = new bool[groupStarts.Count];
            for (int a = 0; a < groupEnds.Count; a++)
            {
                for (int b = 0; b < groupStarts.Count; b++)
                {
                    if (!startUsed[b] && segs[groupStarts[b]].Component == segs[groupEnds[a]].Component && groupStarts[b] != groupEnds[a])
                    {
                        Link(next, prev, groupEnds[a], groupStarts[b]);
                        endUsed[a] = startUsed[b] = true;
                        break;
                    }
                }
            }

            // 第二轮：剩余端点跨分量，按（分量，三角形序号）顺序配对。
            int bb = 0;
            for (int a = 0; a < groupEnds.Count; a++)
            {
                if (endUsed[a])
                {
                    continue;
                }

                while (bb < groupStarts.Count && (startUsed[bb] || groupStarts[bb] == groupEnds[a]))
                {
                    bb++;
                }

                if (bb >= groupStarts.Count)
                {
                    break;
                }

                Link(next, prev, groupEnds[a], groupStarts[bb]);
                startUsed[bb] = true;
            }
        }
    }

    private static int CompareFree(Point2 pa, Segment a, Point2 pb, Segment b)
    {
        int c = pa.CompareTo(pb);
        if (c != 0)
        {
            return c;
        }

        c = a.Component.CompareTo(b.Component);
        return c != 0 ? c : a.Ordinal.CompareTo(b.Ordinal);
    }

    private static void Link(int[] next, int[] prev, int from, int to)
    {
        next[from] = to;
        prev[to] = from;
    }

    private static void AppendChain(List<Point2> pts, OpenChain chain)
    {
        pts.AddRange(chain.Points);
        pts.Add(chain.Tail);
    }

    private static long PolylineLength(List<Point2> pts)
    {
        long sum = 0;
        for (int i = 1; i < pts.Count; i++)
        {
            sum += Distance(pts[i - 1], pts[i]);
        }

        return sum;
    }

    private static long Distance(Point2 a, Point2 b)
    {
        Int128 dx = (Int128)b.X - a.X, dy = (Int128)b.Y - a.Y;
        return ISqrt((dx * dx) + (dy * dy));
    }

    /// <summary>⌊√v⌋，v ≥ 0，精确（牛顿迭代，整数）。</summary>
    internal static long ISqrt(Int128 v)
    {
        if (v <= Int128.Zero)
        {
            return 0;
        }

        Int128 x = (Int128)Math.Sqrt((double)v);
        while (x * x > v)
        {
            x--;
        }

        while ((x + 1) * (x + 1) <= v)
        {
            x++;
        }

        return (long)x;
    }

    private static bool AllCollinear(ReadOnlySpan<Point2> ring)
    {
        for (int i = 2; i < ring.Length; i++)
        {
            if (Predicates.Orient(ring[0], ring[1], ring[i]) != 0)
            {
                return false;
            }
        }

        return true;
    }

    internal static Point2[] MinRotation(ReadOnlySpan<Point2> ring)
    {
        int n = ring.Length;
        int best = 0;
        for (int s = 1; s < n; s++)
        {
            if (ring[s] > ring[best])
            {
                continue;
            }

            for (int k = 0; k < n; k++)
            {
                int c = ring[(s + k) % n].CompareTo(ring[(best + k) % n]);
                if (c != 0)
                {
                    if (c < 0)
                    {
                        best = s;
                    }

                    break;
                }
            }
        }

        var r = new Point2[n];
        for (int k = 0; k < n; k++)
        {
            r[k] = ring[(best + k) % n];
        }

        return r;
    }

    private static int UpperBound(long[] a, long x)
    {
        int lo = 0, hi = a.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) >>> 1;
            if (a[mid] <= x)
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

    private static int LowerBound(long[] a, long x)
    {
        int lo = 0, hi = a.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) >>> 1;
            if (a[mid] < x)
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

    private static int LowerBoundKey(List<(ulong Key, int Seg)> a, ulong key)
    {
        int lo = 0, hi = a.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >>> 1;
            if (a[mid].Key < key)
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

    /// <summary>端点：坐标与身份（顶点下标，或排序后的边键），只用于串环。</summary>
    /// <summary><see cref="Coplanar"/>：起点落在共面流形边内部，串环时不输出该点。</summary>
    private readonly record struct Endpoint(Point2 Point, ulong Key, bool IsVertex, bool OnManifoldEdge, bool Coplanar);

    private readonly record struct Segment(Endpoint Start, Endpoint End, int Ordinal, int Component, bool Trusted);

    private sealed record OpenChain(int HeadSeg, int TailSeg, List<Point2> Points, bool Trusted, Point2 Head, Point2 Tail, int FirstOrdinal);
}
