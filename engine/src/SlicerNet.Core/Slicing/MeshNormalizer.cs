using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Slicing;

internal enum MeshEdgeKind : byte
{
    Boundary = 0,
    Manifold = 1,
    NonManifold = 2,
}

internal readonly record struct ComponentInfo(bool Closed, bool Orientable, bool Guessed, long ZMin, long ZMax)
{
    /// <summary>
    /// 截面分组（S-MESH-001 3.5.9 v0.3e）：可定向分量的线段进可信组（non-zero），只有不可定向分量进不可信组（even-odd）。
    /// 开放、方向按体积推测的可定向分量也进可信组：原版 Regular 截面一律按 non-zero 求并〔官方 2.4.1 TriangleMeshSlicer.cpp 2030–2033〕，
    /// 两个各自开放的重叠壳按 even-odd 会把重叠部分挖空（sm-46830 JIMGA_Thorax Button：去掉 9 个退化三角形后两壳都开放，0.52–1.16 mm 只剩 16 mm² 细环，空层拒切；D-FIX-006）。
    /// </summary>
    public bool Trusted => Orientable;
}

public sealed record NormalizationReport(
    int InputTriangles,
    int OutputTriangles,
    int OutputVertices,
    int MergedVertices,
    int IsolatedVertices,
    int DegenerateTriangles,
    int DuplicateTrianglesRemoved,
    int FlippedTriangles,
    int Components,
    int OpenComponents,
    int NonOrientableComponents,
    int GuessedComponents,
    int BoundaryEdges,
    int NonManifoldEdges);

/// <summary>规范化后的零件网格（切片所需子集）。构建后只读。</summary>
internal sealed class NormalizedMesh
{
    internal NormalizedMesh(Point3[] vertices, int[] triangles, int[] ordinals, int[] component, ComponentInfo[] components, MeshEdgeKind[] edgeKinds, NormalizationReport report)
    {
        Vertices = vertices;
        Triangles = triangles;
        Ordinals = ordinals;
        Component = component;
        Components = components;
        EdgeKinds = edgeKinds;
        Report = report;
    }

    public Point3[] Vertices { get; }

    /// <summary>每三角形 3 个下标，最终绕序（外法向逆时针）。</summary>
    public int[] Triangles { get; }

    /// <summary>三角形序号（场景网格位置，互不相同）。</summary>
    public int[] Ordinals { get; }

    /// <summary>每三角形所属流形连通分量（按分量内最小三角形序号编号）。</summary>
    public int[] Component { get; }

    public ComponentInfo[] Components { get; }

    public MeshEdgeKind[] EdgeKinds { get; }

    public NormalizationReport Report { get; }

    /// <summary>各顶点的场景网格原始序号（同坐标合并组的代表，即最小序号）。</summary>
    public int[] VertexOrigins { get; init; } = [];

    /// <summary>原版居中 float 切片坐标系；为 null 时 P1 照本引擎整数交点。</summary>
    internal CentredSliceFrame? Frame { get; set; }

    public int TriangleCount => Ordinals.Length;

    /// <summary>整体平移 XY（D-PERF-011 副本）：规范化只看坐标的次序与精确判定，结果随平移不变，所以只换顶点，其余数组共用。坐标系由调用方另挂。</summary>
    internal NormalizedMesh Translated(long dx, long dy) =>
        new(Array.ConvertAll(Vertices, v => new Point3(v.X + dx, v.Y + dy, v.Z)), Triangles, Ordinals, Component, Components, EdgeKinds, Report)
        {
            VertexOrigins = VertexOrigins,
        };

    private bool[]? coplanarEdges;

    /// <summary>各三角形边是否为共面流形边，首次用到时求一次；并发求出的结果相同，先写入者生效。</summary>
    internal bool[] CoplanarEdges => System.Threading.LazyInitializer.EnsureInitialized(ref coplanarEdges, () => PlaneSlicer.CoplanarEdges(this));

    public BoundingBox3 Bounds()
    {
        BoundingBox3 box = BoundingBox3.Empty;
        foreach (int v in Triangles)
        {
            box = box.Include(Vertices[v]);
        }

        return box;
    }
}

/// <summary>
/// 规范化。确定的纯函数：结果只由坐标、三角形序号与顶点原始序号决定。
/// 顶点合并用排序实现（参照与回退实现，结果与哈希实现逐字节相同）。
/// </summary>
internal static class MeshNormalizer
{
    public static NormalizedMesh Normalize(Point3[] vertices, int[] triangles, int[] ordinals, int[] origins, CancellationToken cancellation = default)
    {
        // 取消检查点：各步之间各一次，逐元素循环每 2^16 次一次。
        var cancel = new CancelCheck(cancellation);
        int inputTriangles = ordinals.Length;

        // ---- 顶点合并与规范编号
        var referenced = new bool[vertices.Length];
        foreach (int v in triangles)
        {
            referenced[v] = true;
        }

        var refList = new List<int>();
        for (int v = 0; v < vertices.Length; v++)
        {
            if (referenced[v])
            {
                refList.Add(v);
            }
        }

        int[] byCoord = [.. refList];
        StableSort.Sort(byCoord, Comparer<int>.Create((a, b) =>
        {
            int c = vertices[a].CompareTo(vertices[b]);
            return c != 0 ? c : origins[a].CompareTo(origins[b]);
        }));

        var groupOf = new int[vertices.Length];
        var groupRep = new List<int>(); // 每组的代表（最小原始序号的顶点）
        for (int k = 0; k < byCoord.Length; k++)
        {
            if (k == 0 || vertices[byCoord[k]] != vertices[byCoord[k - 1]])
            {
                groupRep.Add(byCoord[k]);
            }

            groupOf[byCoord[k]] = groupRep.Count - 1;
        }

        int[] groupOrder = new int[groupRep.Count];
        for (int g = 0; g < groupOrder.Length; g++)
        {
            groupOrder[g] = g;
        }

        StableSort.Sort(groupOrder, Comparer<int>.Create((a, b) => origins[groupRep[a]].CompareTo(origins[groupRep[b]])));
        var newIndexOfGroup = new int[groupRep.Count];
        var newVertices = new Point3[groupRep.Count];
        var newOrigins = new int[groupRep.Count];
        for (int n = 0; n < groupOrder.Length; n++)
        {
            newIndexOfGroup[groupOrder[n]] = n;
            newVertices[n] = vertices[groupRep[groupOrder[n]]];
            newOrigins[n] = origins[groupRep[groupOrder[n]]];
        }

        int mergedVertices = byCoord.Length - groupRep.Count;
        int isolatedVertices = vertices.Length - byCoord.Length;

        cancel.Now();
        // ---- 退化三角形
        var tri = new List<int>(triangles.Length);
        var ord = new List<int>(ordinals.Length);
        int degenerate = 0;
        for (int t = 0; t < ordinals.Length; t++)
        {
            cancel.Tick();
            int a = newIndexOfGroup[groupOf[triangles[3 * t]]];
            int b = newIndexOfGroup[groupOf[triangles[(3 * t) + 1]]];
            int c = newIndexOfGroup[groupOf[triangles[(3 * t) + 2]]];
            if (a == b || b == c || a == c || Collinear(newVertices[a], newVertices[b], newVertices[c]))
            {
                degenerate++;
                continue;
            }

            tri.Add(a);
            tri.Add(b);
            tri.Add(c);
            ord.Add(ordinals[t]);
        }

        cancel.Now();
        // ---- 重复三角形
        int duplicatesRemoved = RemoveDuplicates(tri, ord);
        int[] T = [.. tri];
        int[] O = [.. ord];
        int n3 = O.Length;

        cancel.Now();
        // ---- 邻接
        var records = new (ulong Key, int Ordinal, int Tri, int Pos)[3 * n3];
        for (int t = 0; t < n3; t++)
        {
            for (int e = 0; e < 3; e++)
            {
                int u = T[(3 * t) + e];
                int v = T[(3 * t) + ((e + 1) % 3)];
                records[(3 * t) + e] = (EdgeKey(u, v), O[t], t, e);
            }
        }

        StableSort.Sort(records, Comparer<(ulong Key, int Ordinal, int Tri, int Pos)>.Create(static (x, y) =>
        {
            int c = x.Key.CompareTo(y.Key);
            if (c != 0)
            {
                return c;
            }

            c = x.Ordinal.CompareTo(y.Ordinal);
            return c != 0 ? c : x.Pos.CompareTo(y.Pos);
        }));

        var kinds = new MeshEdgeKind[3 * n3];
        var nbrTri = new int[3 * n3];
        var nbrPos = new int[3 * n3];
        Array.Fill(nbrTri, -1);
        int boundaryEdges = 0, nonManifoldEdges = 0;
        var parent = new int[n3];
        for (int t = 0; t < n3; t++)
        {
            parent[t] = t;
        }

        var groupStarts = new List<(int Start, int End)>();
        for (int s = 0; s < records.Length;)
        {
            int e = s + 1;
            while (e < records.Length && records[e].Key == records[s].Key)
            {
                e++;
            }

            groupStarts.Add((s, e));
            int count = e - s;
            MeshEdgeKind kind = count == 1 ? MeshEdgeKind.Boundary : count == 2 ? MeshEdgeKind.Manifold : MeshEdgeKind.NonManifold;
            if (kind == MeshEdgeKind.Boundary)
            {
                boundaryEdges++;
            }
            else if (kind == MeshEdgeKind.NonManifold)
            {
                nonManifoldEdges++;
            }

            for (int k = s; k < e; k++)
            {
                kinds[(3 * records[k].Tri) + records[k].Pos] = kind;
            }

            if (kind == MeshEdgeKind.Manifold)
            {
                (_, _, int t0, int p0) = records[s];
                (_, _, int t1, int p1) = records[s + 1];
                nbrTri[(3 * t0) + p0] = t1;
                nbrPos[(3 * t0) + p0] = p1;
                nbrTri[(3 * t1) + p1] = t0;
                nbrPos[(3 * t1) + p1] = p0;
                Union(parent, t0, t1);
            }

            s = e;
        }

        cancel.Now();
        // 流形连通分量：按分量内最小三角形序号编号。
        var rootMinOrdinal = new Dictionary<int, int>();
        var roots = new List<int>();
        for (int t = 0; t < n3; t++)
        {
            int r = Find(parent, t);
            if (rootMinOrdinal.TryGetValue(r, out int m))
            {
                if (O[t] < m)
                {
                    rootMinOrdinal[r] = O[t];
                }
            }
            else
            {
                rootMinOrdinal[r] = O[t];
                roots.Add(r);
            }
        }

        int[] rootArr = [.. roots];
        StableSort.Sort(rootArr, Comparer<int>.Create((a, b) => rootMinOrdinal[a].CompareTo(rootMinOrdinal[b])));
        var compOfRoot = new Dictionary<int, int>();
        for (int c = 0; c < rootArr.Length; c++)
        {
            compOfRoot[rootArr[c]] = c;
        }

        int compCount = rootArr.Length;
        var comp = new int[n3];
        var seed = new int[compCount];
        Array.Fill(seed, -1);
        for (int t = 0; t < n3; t++)
        {
            int c = compOfRoot[Find(parent, t)];
            comp[t] = c;
            if (seed[c] < 0 || O[t] < O[seed[c]])
            {
                seed[c] = t;
            }
        }

        // 分量是否封闭：每条边上本分量的三角形数恰为 2。
        var open = new bool[compCount];
        foreach ((int s, int e) in groupStarts)
        {
            for (int k = s; k < e; k++)
            {
                int c = comp[records[k].Tri];
                int countInComp = 0;
                for (int j = s; j < e; j++)
                {
                    if (comp[records[j].Tri] == c)
                    {
                        countInComp++;
                    }
                }

                if (countInComp != 2)
                {
                    open[c] = true;
                }
            }
        }

        cancel.Now();
        // ---- 法向一致化：种子保持原绕序，FIFO 广度优先，邻居按边位置 0、1、2 入队。
        var flip = new bool[n3];
        var visited = new bool[n3];
        var nonOrientable = new bool[compCount];
        var queue = new Queue<int>();
        for (int c = 0; c < compCount; c++)
        {
            visited[seed[c]] = true;
            queue.Enqueue(seed[c]);
            while (queue.Count > 0)
            {
                int t = queue.Dequeue();
                cancel.Tick();
                for (int e = 0; e < 3; e++)
                {
                    int nb = nbrTri[(3 * t) + e];
                    if (nb < 0)
                    {
                        continue;
                    }

                    (int tu, int tv) = Directed(T, t, e, flip[t]);
                    (int nu, int nv) = Directed(T, nb, nbrPos[(3 * t) + e], false);
                    bool required = nu == tu && nv == tv; // 同向经过共享边 → 邻居须翻转
                    if (!visited[nb])
                    {
                        visited[nb] = true;
                        flip[nb] = required;
                        queue.Enqueue(nb);
                    }
                    else if (flip[nb] != required)
                    {
                        nonOrientable[c] = true;
                    }
                }
            }
        }

        int flipped = 0;
        for (int t = 0; t < n3; t++)
        {
            if (flip[t])
            {
                flipped++;
                FlipTriangle(T, kinds, t);
            }
        }

        cancel.Now();
        // 分量整体朝向：封闭分量按全部封闭分量的体积之和一起定（原版 admesh 只按整网格体积符号整体反转，各壳的相对朝向保留，
        // 反向内壳即空腔〔Lix admesh util.cpp、normals.cpp〕）；非封闭按包围盒中心体积再按 ΣN_z。
        var compTris = new List<int>[compCount];
        for (int c = 0; c < compCount; c++)
        {
            compTris[c] = [];
        }

        for (int t = 0; t < n3; t++)
        {
            compTris[comp[t]].Add(t);
        }

        var boxes = new BoundingBox3[compCount];
        var closedVolume = new BigInteger[compCount];
        BigInteger closedTotal = BigInteger.Zero;
        for (int c = 0; c < compCount; c++)
        {
            BoundingBox3 box = BoundingBox3.Empty;
            foreach (int t in compTris[c])
            {
                for (int k = 0; k < 3; k++)
                {
                    box = box.Include(newVertices[T[(3 * t) + k]]);
                }
            }

            boxes[c] = box;
            if (!open[c])
            {
                // 封闭分量的体积与参考点无关，各分量取自己的包围盒最小角求和即可。
                closedVolume[c] = Volume6(newVertices, T, compTris[c], box.Min, doubledCenter: false, box);
                closedTotal += closedVolume[c];
            }
        }

        var infos = new ComponentInfo[compCount];
        int openCount = 0, guessedCount = 0, nonOrientableCount = 0;
        for (int c = 0; c < compCount; c++)
        {
            List<int> list = compTris[c];
            BoundingBox3 box = boxes[c];
            bool closed = !open[c];
            bool guessed;
            int sign;
            if (closed)
            {
                sign = closedTotal.Sign;
                guessed = closedVolume[c].IsZero;
            }
            else
            {
                sign = VolumeSign(newVertices, T, list, box.Min, doubledCenter: true, box);
                if (sign == 0)
                {
                    sign = NormalZSign(newVertices, T, list);
                }

                guessed = true;
            }

            if (sign < 0)
            {
                foreach (int t in list)
                {
                    FlipTriangle(T, kinds, t);
                }
            }

            openCount += closed ? 0 : 1;
            guessedCount += guessed ? 1 : 0;
            nonOrientableCount += nonOrientable[c] ? 1 : 0;
            infos[c] = new ComponentInfo(closed, !nonOrientable[c], guessed, box.Min.Z, box.Max.Z);
        }

        var report = new NormalizationReport(
            inputTriangles, n3, newVertices.Length, mergedVertices, isolatedVertices, degenerate, duplicatesRemoved, flipped,
            compCount, openCount, nonOrientableCount, guessedCount, boundaryEdges, nonManifoldEdges);
        return new NormalizedMesh(newVertices, T, O, comp, infos, kinds, report) { VertexOrigins = newOrigins };
    }

    internal static ulong EdgeKey(int u, int v) => u < v ? ((ulong)(uint)u << 32) | (uint)v : ((ulong)(uint)v << 32) | (uint)u;

    private static (int U, int V) Directed(int[] tri, int t, int e, bool flipped)
    {
        int u = tri[(3 * t) + e];
        int v = tri[(3 * t) + ((e + 1) % 3)];
        return flipped ? (v, u) : (u, v);
    }

    // 交换后两个下标：边 0 ↔ 边 2 互换，边 1 原位反向。
    private static void FlipTriangle(int[] tri, MeshEdgeKind[] kinds, int t)
    {
        (tri[(3 * t) + 1], tri[(3 * t) + 2]) = (tri[(3 * t) + 2], tri[(3 * t) + 1]);
        (kinds[3 * t], kinds[(3 * t) + 2]) = (kinds[(3 * t) + 2], kinds[3 * t]);
    }

    private static bool Collinear(Point3 a, Point3 b, Point3 c)
    {
        long ux = b.X - a.X, uy = b.Y - a.Y, uz = b.Z - a.Z;
        long vx = c.X - a.X, vy = c.Y - a.Y, vz = c.Z - a.Z;
        return Math.BigMul(uy, vz) == Math.BigMul(uz, vy)
            && Math.BigMul(uz, vx) == Math.BigMul(ux, vz)
            && Math.BigMul(ux, vy) == Math.BigMul(uy, vx);
    }

    // 顶点集合相同的为一组；p > q 保留同绕序中序号最小者，q > p 保留反绕序中最小者，p = q 全删。
    private static int RemoveDuplicates(List<int> tri, List<int> ord)
    {
        int n = ord.Count;
        var keys = new (int A, int B, int C, int Parity, int Ordinal, int Index)[n];
        for (int t = 0; t < n; t++)
        {
            int a = tri[3 * t], b = tri[(3 * t) + 1], c = tri[(3 * t) + 2];
            // 旋转使最小下标在前，奇偶由其后两个下标的次序给出。
            while (a > b || a > c)
            {
                (a, b, c) = (b, c, a);
            }

            int parity = b < c ? 0 : 1;
            int lo = Math.Min(b, c), hi = Math.Max(b, c);
            keys[t] = (a, lo, hi, parity, ord[t], t);
        }

        StableSort.Sort(keys, Comparer<(int A, int B, int C, int Parity, int Ordinal, int Index)>.Create(static (x, y) =>
        {
            int c = x.A.CompareTo(y.A);
            if (c != 0)
            {
                return c;
            }

            c = x.B.CompareTo(y.B);
            if (c != 0)
            {
                return c;
            }

            c = x.C.CompareTo(y.C);
            return c != 0 ? c : x.Ordinal.CompareTo(y.Ordinal);
        }));

        var keep = new bool[n];
        int removed = 0;
        for (int s = 0; s < n;)
        {
            int e = s + 1;
            while (e < n && keys[e].A == keys[s].A && keys[e].B == keys[s].B && keys[e].C == keys[s].C)
            {
                e++;
            }

            if (e - s == 1)
            {
                keep[keys[s].Index] = true;
            }
            else
            {
                int refParity = keys[s].Parity;
                int p = 0, q = 0, firstSame = -1, firstOpp = -1;
                for (int k = s; k < e; k++)
                {
                    if (keys[k].Parity == refParity)
                    {
                        p++;
                        firstSame = firstSame < 0 ? keys[k].Index : firstSame;
                    }
                    else
                    {
                        q++;
                        firstOpp = firstOpp < 0 ? keys[k].Index : firstOpp;
                    }
                }

                if (p > q)
                {
                    keep[firstSame] = true;
                }
                else if (q > p)
                {
                    keep[firstOpp] = true;
                }

                removed += (e - s) - (p == q ? 0 : 1);
            }

            s = e;
        }

        var newTri = new List<int>(tri.Count);
        var newOrd = new List<int>(n);
        for (int t = 0; t < n; t++)
        {
            if (keep[t])
            {
                newTri.Add(tri[3 * t]);
                newTri.Add(tri[(3 * t) + 1]);
                newTri.Add(tri[(3 * t) + 2]);
                newOrd.Add(ord[t]);
            }
        }

        tri.Clear();
        tri.AddRange(newTri);
        ord.Clear();
        ord.AddRange(newOrd);
        return removed;
    }

    private static int VolumeSign(Point3[] v, int[] tri, List<int> list, Point3 min, bool doubledCenter, BoundingBox3 box) =>
        Volume6(v, tri, list, min, doubledCenter, box).Sign;

    // Σ a·(b × c)（六倍带符号体积）。参考点：包围盒最小角（封闭）或二倍坐标中的包围盒中心（非封闭，C = min + max）。
    // 允许域内单项 < 2^99；每 2^26 项把 Int128 局部和并入 BigInteger，任意规模都精确。
    private static BigInteger Volume6(Point3[] v, int[] tri, List<int> list, Point3 min, bool doubledCenter, BoundingBox3 box)
    {
        BigInteger total = BigInteger.Zero;
        Int128 block = Int128.Zero;
        int inBlock = 0;
        foreach (int t in list)
        {
            Point3 a = Rel(v[tri[3 * t]]), b = Rel(v[tri[(3 * t) + 1]]), c = Rel(v[tri[(3 * t) + 2]]);
            Int128 cx = Math.BigMul(b.Y, c.Z) - Math.BigMul(b.Z, c.Y);
            Int128 cy = Math.BigMul(b.Z, c.X) - Math.BigMul(b.X, c.Z);
            Int128 cz = Math.BigMul(b.X, c.Y) - Math.BigMul(b.Y, c.X);
            block += (a.X * cx) + (a.Y * cy) + (a.Z * cz);
            if (++inBlock == 1 << 26)
            {
                total += (BigInteger)block;
                block = Int128.Zero;
                inBlock = 0;
            }
        }

        total += (BigInteger)block;
        return total;

        Point3 Rel(Point3 p) => doubledCenter
            ? new Point3((2 * p.X) - box.Min.X - box.Max.X, (2 * p.Y) - box.Min.Y - box.Max.Y, (2 * p.Z) - box.Min.Z - box.Max.Z)
            : new Point3(p.X - min.X, p.Y - min.Y, p.Z - min.Z);
    }

    private static int NormalZSign(Point3[] v, int[] tri, List<int> list)
    {
        BigInteger total = BigInteger.Zero;
        foreach (int t in list)
        {
            Point3 a = v[tri[3 * t]], b = v[tri[(3 * t) + 1]], c = v[tri[(3 * t) + 2]];
            total += (BigInteger)(Math.BigMul(b.X - a.X, c.Y - a.Y) - Math.BigMul(b.Y - a.Y, c.X - a.X));
        }

        return total.Sign;
    }

    private static int Find(int[] parent, int x)
    {
        while (parent[x] != x)
        {
            parent[x] = parent[parent[x]];
            x = parent[x];
        }

        return x;
    }

    private static void Union(int[] parent, int a, int b)
    {
        int ra = Find(parent, a), rb = Find(parent, b);
        if (ra != rb)
        {
            if (ra < rb)
            {
                parent[rb] = ra;
            }
            else
            {
                parent[ra] = rb;
            }
        }
    }
}

/// <summary>协作式取消的计数检查：<see cref="Tick"/> 每 2^16 次检查一次令牌，<see cref="Now"/> 立即检查。</summary>
internal struct CancelCheck(CancellationToken token)
{
    private int count;

    public void Tick()
    {
        if (++count >= 1 << 16)
        {
            count = 0;
            token.ThrowIfCancellationRequested();
        }
    }

    public readonly void Now() => token.ThrowIfCancellationRequested();
}
