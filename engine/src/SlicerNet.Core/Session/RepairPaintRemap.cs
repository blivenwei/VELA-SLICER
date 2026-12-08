using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Paint;

namespace SlicerNet.Core.Session;

/// <summary>修复后涂色映射的统计：原样搬的面、按几何重涂的面、修复新长出来的面（其中按邻面补上颜色的面数）、重涂新建的节点数、节点预算是否用尽。</summary>
internal sealed record RepairRemapStats(int Congruent, int Fragments, int Invented, int Filled, long NodesCreated, bool BudgetExhausted)
{
    internal static RepairRemapStats None { get; } = new(0, 0, 0, 0, 0, false);
}

/// <summary>
/// 修复换网格后把四种涂色（颜色、支撑、Z 缝、绒毛表面）按几何位置映射到新网格〔照 Bambu Studio 2.9.2.62 PaintReproject.cpp：修复走
/// <c>reproject_paint_geometric</c> 的区域重涂，切割走的"同形面整棵细分树照搬"也用在这里〕。新旧网格在同一坐标系（零件本地坐标）。
/// <list type="number">
/// <item>同形面：新面的三个顶点依次落在旧网格某个面的三个顶点上（各在 2e-5 × 旧网格包围盒对角线之内，Windows 修复会把顶点挪动约 1e-5 × 对角线），这个旧面的涂色串（含细分）原样搬过来。</item>
/// <item>其余的面：用旧网格上没被同形面用掉的面算重合面积（朝向夹角 60° 以内、离平面 1/100 对角线之内、按主轴投影求交）。重合面积不到自身一半的是修复新长出来的面（补洞、补缝）；
/// 其余的照原版 <c>reproject_one_annotation_by_region</c> 逐个状态按面积从大到小当一笔刷子涂：整个盖住的整片涂，跨过边界的细分到 0.2 mm（世界长度）再保守地涂。</item>
/// <item>新长出来的面（本库加的，原版留空）：按相邻面的状态投票（相邻面有细分时取面积最大的状态），一圈一圈往里补；不涂的相邻面也投"不涂"。</item>
/// </list>
/// </summary>
internal static class RepairPaintRemap
{
    /// <summary>同形面顶点容差（相对旧网格包围盒对角线）。原版切割用 1e-5；Windows 修复挪顶点约 1e-5 × 对角线，这里放到 2e-5。</summary>
    internal const double CongruenceRelativeTolerance = 2e-5;

    /// <summary>重涂的叶边长目标（世界长度，mm），原版 RegionPaintTargetEdge。</summary>
    internal const float TargetEdgeMm = 0.2f;

    /// <summary>与对角线相关的边长下限（对角线 / 4096），原版 RegionPaintDiagonalEdgeDivisor。</summary>
    internal const int DiagonalEdgeDivisor = 4096;

    /// <summary>重合面积不到自身投影面积这个比例的面算修复新长出来的面。</summary>
    internal const double InventedMatchedFraction = 0.5;

    private const double BandDiagonalDivisor = 100.0;
    private const float NormalAgreementLimit = 0.5f;
    private const double MinOverlapFraction = 1e-3;
    private const double CoverageEpsilon = 1e-3;
    private const double MinMatchedFraction = 0.75;
    private const float Sqrt3 = 1.7320509f;
    private const int MaxSubdivisionDepth = 20;
    private const long MinNodeBudget = 65536;
    private const long MaxNodeBudget = 4_000_000;

    /// <summary>
    /// 把旧网格（<paramref name="oldVertices"/> / <paramref name="oldTriangles"/>）上的各通道涂色串（每个与旧三角形一一对应，空数组 = 该通道没有涂色）映射到新网格，
    /// 返回与 <paramref name="channels"/> 同序的新串（每个与新三角形一一对应，没有涂色时为空数组）。<paramref name="worldScale"/> 为零件到世界的最大缩放（量 0.2 mm 用）。
    /// <paramref name="progress"/> 收 0～100。取消时抛 <see cref="OperationCanceledException"/>。
    /// </summary>
    internal static ImmutableArray<string?>[] Remap(
        float[] oldVertices,
        int[] oldTriangles,
        IReadOnlyList<ImmutableArray<string?>> channels,
        float[] newVertices,
        int[] newTriangles,
        double worldScale,
        Action<int>? progress,
        CancellationToken cancel,
        out RepairRemapStats stats)
    {
        ArgumentNullException.ThrowIfNull(oldVertices);
        ArgumentNullException.ThrowIfNull(oldTriangles);
        ArgumentNullException.ThrowIfNull(channels);
        ArgumentNullException.ThrowIfNull(newVertices);
        ArgumentNullException.ThrowIfNull(newTriangles);
        stats = RepairRemapStats.None;
        var result = new ImmutableArray<string?>[channels.Count];
        int oldFaces = oldTriangles.Length / 3, newFaces = newTriangles.Length / 3;
        bool any = false;
        for (int c = 0; c < channels.Count; c++)
        {
            result[c] = [];
            any |= channels[c].Length == oldFaces && channels[c].Any(s => !string.IsNullOrEmpty(s));
        }

        if (!any || oldFaces == 0 || newFaces == 0)
        {
            return result;
        }

        cancel.ThrowIfCancellationRequested();
        progress?.Invoke(0);
        var geometry = new Geometry(oldVertices, oldTriangles, newVertices, newTriangles, worldScale, cancel);
        progress?.Invoke(30);

        long nodes = 0;
        bool exhausted = false;
        int filled = 0;
        int active = channels.Count(ch => ch.Length == oldFaces && ch.Any(s => !string.IsNullOrEmpty(s)));
        int done = 0;
        for (int c = 0; c < channels.Count; c++)
        {
            ImmutableArray<string?> source = channels[c];
            if (source.Length != oldFaces || !source.Any(s => !string.IsNullOrEmpty(s)))
            {
                continue;
            }

            cancel.ThrowIfCancellationRequested();
            var target = new string?[newFaces];
            for (int f = 0; f < newFaces; f++)
            {
                int o = geometry.Congruent[f];
                if (o >= 0 && source[o] is { Length: > 0 } s)
                {
                    target[f] = s;
                }
            }

            int span = 70 / active, start = 30 + (done * span);
            (long n, bool e) = geometry.PaintFragments(source, target, p => progress?.Invoke(start + (p * span * 9 / 1000)), cancel);
            nodes += n;
            exhausted |= e;
            filled += geometry.FillInvented(target);
            progress?.Invoke(start + span);
            done++;
            result[c] = target.Any(s => s is not null) ? [.. target] : [];
        }

        stats = new RepairRemapStats(geometry.CongruentCount, geometry.FragmentFaces.Length, geometry.InventedFaces.Length, filled, nodes, exhausted);
        progress?.Invoke(100);
        return result;
    }

    /// <summary>与通道无关、四个通道共用的几何：同形面配对、新面分类、重涂用的源 / 目标子网格。</summary>
    private sealed class Geometry
    {
        private readonly float[] _oldV;
        private readonly int[] _oldT;
        private readonly float[] _newV;
        private readonly int[] _newT;
        private readonly double _band;
        private readonly float _edgeLimit;

        // 重涂的源：旧网格上与重涂面重合的面（子网格）。
        private readonly int[] _roots;
        private readonly float[] _rootV;
        private readonly int[] _rootT;

        // 重涂的目标：新网格上要重涂的面（子网格）。
        // 重涂面按空间切成的块（各块一个子网格、一棵包围盒树，块与块互不相干，可以并行涂）。
        private readonly List<Chunk> _chunks = [];

        // 新长出来的面的三个邻面（按共用边，-1 = 没有）。
        private readonly int[] _inventedNeighbors;

        internal Geometry(float[] oldV, int[] oldT, float[] newV, int[] newT, double worldScale, CancellationToken cancel)
        {
            _oldV = oldV;
            _oldT = oldT;
            _newV = newV;
            _newT = newT;
            int oldFaces = oldT.Length / 3, newFaces = newT.Length / 3;
            double diag = Diagonal(oldV);
            _band = diag > 0 ? diag / BandDiagonalDivisor : -1;
            double scale = worldScale > 0 && double.IsFinite(worldScale) ? worldScale : 1.0;
            _edgeLimit = (float)Math.Max(TargetEdgeMm / scale, Diagonal(newV) / DiagonalEdgeDivisor);

            // 1. 同形面。
            Congruent = MatchFaces(oldV, oldT, newV, newT, (float)(diag * CongruenceRelativeTolerance), cancel);
            var consumed = new bool[oldFaces];
            int congruent = 0;
            for (int f = 0; f < newFaces; f++)
            {
                if (Congruent[f] >= 0)
                {
                    consumed[Congruent[f]] = true;
                    congruent++;
                }
            }

            CongruentCount = congruent;
            cancel.ThrowIfCancellationRequested();

            // 2. 其余的面按与旧网格（没用掉的面）的重合面积分成重涂面和新长出来的面。
            int[] pool = [.. Enumerable.Range(0, oldFaces).Where(o => !consumed[o])];
            var poolIdx = new int[pool.Length * 3];
            for (int k = 0; k < pool.Length; k++)
            {
                poolIdx[3 * k] = oldT[3 * pool[k]];
                poolIdx[(3 * k) + 1] = oldT[(3 * pool[k]) + 1];
                poolIdx[(3 * k) + 2] = oldT[(3 * pool[k]) + 2];
            }

            int[] rest = [.. Enumerable.Range(0, newFaces).Where(f => Congruent[f] < 0)];
            var kind = new byte[rest.Length]; // 1 = 重涂，2 = 新长出来的
            var rootMark = new byte[oldFaces];
            if (rest.Length > 0)
            {
                var poolTree = pool.Length > 0 ? new TriangleSelector.FaceBoxTree(oldV, poolIdx) : null;
                double band = _band;
                Parallel.For(0, rest.Length, new ParallelOptions { CancellationToken = cancel }, () => (Hits: new List<int>(), Stack: new Stack<int>()), (k, _, local) =>
                {
                    int f = rest[k];
                    (Vec3f a, Vec3f b, Vec3f c) = Tri(newV, newT, f);
                    double matched = 0, own = 0;
                    if (poolTree is not null && Plane(a, b, c, out Vec3f n, out int axis))
                    {
                        own = OverlapArea(a, b, c, a, b, c, axis);
                        (Vec3f lo, Vec3f hi) = Widened(a, b, c, axis, band);
                        local.Hits.Clear();
                        poolTree.Intersecting(lo, hi, local.Hits, local.Stack);
                        foreach (int h in local.Hits)
                        {
                            int o = pool[h];
                            (Vec3f p, Vec3f q, Vec3f r) = Tri(oldV, oldT, o);
                            if (!Agrees(p, q, r, n, a, band))
                            {
                                continue;
                            }

                            double overlap = OverlapArea(p, q, r, a, b, c, axis);
                            if (overlap > Math.Max(1e-12, own * 1e-10))
                            {
                                matched += overlap;
                                rootMark[o] = 1;
                            }
                        }
                    }

                    kind[k] = own > 0 && matched >= own * InventedMatchedFraction ? (byte)1 : (byte)2;
                    return local;
                }, _ => { });
            }

            FragmentFaces = [.. Enumerable.Range(0, rest.Length).Where(k => kind[k] == 1).Select(k => rest[k])];
            InventedFaces = [.. Enumerable.Range(0, rest.Length).Where(k => kind[k] == 2).Select(k => rest[k])];
            cancel.ThrowIfCancellationRequested();

            // 3. 源 / 目标子网格。
            _roots = [.. Enumerable.Range(0, oldFaces).Where(o => rootMark[o] != 0)];
            (_rootV, _rootT) = SubMesh(oldV, oldT, _roots);
            List<int[]> parts = Partition(newV, newT, FragmentFaces);
            var chunks = new Chunk[parts.Count];
            Parallel.For(0, parts.Count, new ParallelOptions { CancellationToken = cancel }, i =>
            {
                (float[] cv, int[] ct) = SubMesh(newV, newT, parts[i]);
                chunks[i] = new Chunk(parts[i], cv, ct, new TriangleSelector.FaceBoxTree(cv, ct));
            });
            _chunks.AddRange(chunks);

            // 4. 新长出来的面的邻面。
            _inventedNeighbors = Neighbors(newT, InventedFaces);
        }

        /// <summary>每个新面同形的旧面，没有为 -1。</summary>
        internal int[] Congruent { get; }

        internal int CongruentCount { get; }

        /// <summary>要重涂的新面（升序）。</summary>
        internal int[] FragmentFaces { get; }

        /// <summary>修复新长出来的面（升序）。</summary>
        internal int[] InventedFaces { get; }

        /// <summary>把一个通道的旧涂色重涂到重涂面上，结果写进 <paramref name="target"/>。返回新建节点数与预算是否用尽。</summary>
        internal (long Nodes, bool Exhausted) PaintFragments(ImmutableArray<string?> source, string?[] target, Action<int> progress, CancellationToken cancel)
        {
            if (FragmentFaces.Length == 0 || _roots.Length == 0)
            {
                return (0, false);
            }

            var rootStrings = new string?[_roots.Length];
            bool painted = false;
            for (int k = 0; k < _roots.Length; k++)
            {
                rootStrings[k] = source[_roots[k]];
                painted |= rootStrings[k] is { Length: > 0 };
            }

            if (!painted || PaintRender.Data([.. rootStrings]) is not { } data)
            {
                return (0, false);
            }

            var leaves = new Leaves(_rootV, _rootT, data, _roots.Length, _band);
            if (leaves.States.Count == 0)
            {
                return (0, false);
            }

            long sourceLeaves = leaves.Count;
            long budget = Math.Max(MinNodeBudget, Math.Min(MaxNodeBudget, sourceLeaves > MaxNodeBudget / 16 ? MaxNodeBudget : sourceLeaves * 16));
            long nodes = 0;
            bool exhausted = false;
            int finished = 0;
            var gate = new object();
            float inflate = _band > 0 ? (float)_band : 0f;

            // 各块各用一个选择器，按同样的次序涂同样的状态；块边上的三角形只是少了跨块的邻面（细分时不共用中点），涂色与整块一起涂相同。
            Parallel.For(0, _chunks.Count, new ParallelOptions { CancellationToken = cancel }, i =>
            {
                Chunk chunk = _chunks[i];
                var dst = new TriangleSelector(chunk.V, chunk.T);
                var seeds = new List<int>();
                var stack = new Stack<int>();
                var hits = new List<int>();
                long chunkNodes = 0;
                bool chunkExhausted = false;
                foreach ((EnforcerBlockerType state, Vec3f lo, Vec3f hi) in leaves.States)
                {
                    seeds.Clear();
                    chunk.Tree.Intersecting(new Vec3f(lo.X - inflate, lo.Y - inflate, lo.Z - inflate), new Vec3f(hi.X + inflate, hi.Y + inflate, hi.Z + inflate), seeds, stack);
                    if (seeds.Count == 0)
                    {
                        continue;
                    }

                    StableSort.Sort(seeds);
                    RegionPaintResult r = dst.PaintRegion(seeds, (a, b, c) => leaves.Coverage(state, a, b, c, hits, stack), state, _edgeLimit, budget, MaxSubdivisionDepth, cancel);
                    if (r.Canceled)
                    {
                        throw new OperationCanceledException(cancel);
                    }

                    chunkNodes += r.NodesCreated;
                    chunkExhausted |= r.BudgetExhausted;
                }

                ImmutableArray<string?> strings = PaintStroke.ToStrings(dst.Serialize(), chunk.Faces.Length);
                if (!strings.IsDefaultOrEmpty)
                {
                    for (int k = 0; k < chunk.Faces.Length; k++)
                    {
                        target[chunk.Faces[k]] = strings[k];
                    }
                }

                lock (gate)
                {
                    nodes += chunkNodes;
                    exhausted |= chunkExhausted;
                    finished++;
                    progress(finished * 100 / _chunks.Count);
                }
            });

            return (nodes, exhausted);
        }

        /// <summary>新长出来的面按相邻面的状态投票补上（一圈一圈往里）；返回补上涂色的面数。</summary>
        internal int FillInvented(string?[] target)
        {
            if (InventedFaces.Length == 0)
            {
                return 0;
            }

            var state = new Dictionary<int, EnforcerBlockerType>();
            EnforcerBlockerType? Known(int face)
            {
                if (face < 0)
                {
                    return null;
                }

                if (state.TryGetValue(face, out EnforcerBlockerType s))
                {
                    return s;
                }

                if (Array.BinarySearch(InventedFaces, face) >= 0)
                {
                    return null;
                }

                s = Dominant(face, target[face]);
                state[face] = s;
                return s;
            }

            bool[] resolved = new bool[InventedFaces.Length];
            int filled = 0;
            var votes = new Dictionary<EnforcerBlockerType, int>();
            var wave = new List<(int Index, EnforcerBlockerType State)>();
            bool progressMade = true;
            while (progressMade)
            {
                progressMade = false;
                wave.Clear();
                for (int k = 0; k < InventedFaces.Length; k++)
                {
                    if (resolved[k])
                    {
                        continue;
                    }

                    votes.Clear();
                    for (int e = 0; e < 3; e++)
                    {
                        if (Known(_inventedNeighbors[(3 * k) + e]) is { } s)
                        {
                            votes[s] = votes.GetValueOrDefault(s) + 1;
                        }
                    }

                    if (votes.Count == 0)
                    {
                        continue;
                    }

                    // 票多者胜；平票时涂了的胜，再取号小的。
                    EnforcerBlockerType best = votes.OrderByDescending(v => v.Value).ThenBy(v => v.Key == EnforcerBlockerType.None ? 1 : 0).ThenBy(v => (int)v.Key).First().Key;
                    wave.Add((k, best));
                }

                foreach ((int k, EnforcerBlockerType s) in wave)
                {
                    resolved[k] = true;
                    state[InventedFaces[k]] = s;
                    progressMade = true;
                    if (s != EnforcerBlockerType.None)
                    {
                        target[InventedFaces[k]] = WholeTriangle(s);
                        filled++;
                    }
                }
            }

            return filled;
        }

        /// <summary>一个新面的主状态：没有串时不涂；有细分时取面积最大的状态（平票取号小的）。</summary>
        private EnforcerBlockerType Dominant(int face, string? s)
        {
            if (s is not { Length: > 0 } || PaintRender.Data([s]) is not { } data)
            {
                return EnforcerBlockerType.None;
            }

            (Vec3f a, Vec3f b, Vec3f c) = Tri(_newV, _newT, face);
            var sel = new TriangleSelector([a.X, a.Y, a.Z, b.X, b.Y, b.Z, c.X, c.Y, c.Z], [0, 1, 2]);
            sel.Deserialize(data);
            var area = new Dictionary<EnforcerBlockerType, double>();
            sel.ForEachLeaf(0, (p, q, r, st) => area[st] = area.GetValueOrDefault(st) + (0.5 * (q - p).Cross(r - p).Norm()));
            return area.Count == 0 ? EnforcerBlockerType.None : area.OrderByDescending(x => x.Value).ThenBy(x => (int)x.Key).First().Key;
        }
    }

    /// <summary>源涂色压平成叶三角形，按状态分组，建包围盒树〔原版 PaintRegionSource〕。</summary>
    private sealed class Leaves
    {
        private readonly List<float> _v = [];
        private readonly List<int> _t = [];
        private readonly List<EnforcerBlockerType> _state = [];
        private readonly List<Vec3f> _normal = [];
        private readonly float[] _vertices;
        private readonly TriangleSelector.FaceBoxTree _tree;
        private readonly double _band;

        internal Leaves(float[] rootV, int[] rootT, TriangleSplittingData data, int roots, double band)
        {
            _band = band;
            var sel = new TriangleSelector(rootV, rootT);
            sel.Deserialize(data);
            var area = new Dictionary<EnforcerBlockerType, (double Area, Vec3f Lo, Vec3f Hi)>();
            for (int r = 0; r < roots; r++)
            {
                sel.ForEachLeaf(r, (a, b, c, st) =>
                {
                    int i = _v.Count / 3;
                    _v.AddRange([a.X, a.Y, a.Z, b.X, b.Y, b.Z, c.X, c.Y, c.Z]);
                    _t.AddRange([i, i + 1, i + 2]);
                    _state.Add(st);
                    Vec3f n = (b - a).Cross(c - a);
                    float len = n.Norm();
                    _normal.Add(len > 0f ? n / len : Vec3f.Zero);
                    if (st == EnforcerBlockerType.None)
                    {
                        return;
                    }

                    (double sum, Vec3f lo, Vec3f hi) = area.TryGetValue(st, out var e) ? e : (0, a, a);
                    foreach (Vec3f p in (ReadOnlySpan<Vec3f>)[a, b, c])
                    {
                        lo = new Vec3f(Math.Min(lo.X, p.X), Math.Min(lo.Y, p.Y), Math.Min(lo.Z, p.Z));
                        hi = new Vec3f(Math.Max(hi.X, p.X), Math.Max(hi.Y, p.Y), Math.Max(hi.Z, p.Z));
                    }

                    area[st] = (sum + (0.5 * len), lo, hi);
                });
            }

            // 涂的次序：面积从大到小，小的岛后涂而盖在上面（原版）。不涂（None）不涂：目标起初就是不涂。
            States = [.. area.Where(x => x.Value.Area > 0).OrderByDescending(x => x.Value.Area).ThenBy(x => (int)x.Key).Select(x => (x.Key, x.Value.Lo, x.Value.Hi))];
            _vertices = [.. _v];
            _tree = new TriangleSelector.FaceBoxTree(_vertices, [.. _t]);
        }

        internal List<(EnforcerBlockerType State, Vec3f Lo, Vec3f Hi)> States { get; }

        internal int Count => _state.Count;

        /// <summary>落到目标三角形上的源面积中有多少是 <paramref name="state"/>〔原版 PaintRegionSource::coverage〕。</summary>
        internal RegionCoverage Coverage(EnforcerBlockerType state, Vec3f a, Vec3f b, Vec3f c, List<int> hits, Stack<int> stack)
        {
            if (!Plane(a, b, c, out Vec3f n, out int axis))
            {
                return RegionCoverage.None;
            }

            double target = OverlapArea(a, b, c, a, b, c, axis);
            if (target <= double.Epsilon)
            {
                return RegionCoverage.None;
            }

            double eps = Math.Max(1e-12, target * 1e-10);
            (Vec3f lo, Vec3f hi) = Widened(a, b, c, axis, _band);
            hits.Clear();
            _tree.Intersecting(lo, hi, hits, stack);
            double inState = 0, matched = 0;
            foreach (int leaf in hits)
            {
                if (_normal[leaf].Dot(n) < NormalAgreementLimit)
                {
                    continue;
                }

                Vec3f p = Vertex(_vertices, 3 * leaf), q = Vertex(_vertices, (3 * leaf) + 1), r = Vertex(_vertices, (3 * leaf) + 2);
                if (_band > 0 && Math.Abs((double)(((p + q + r) / 3f) - a).Dot(n)) > _band)
                {
                    continue;
                }

                double overlap = OverlapArea(p, q, r, a, b, c, axis);
                if (overlap <= eps)
                {
                    continue;
                }

                matched += overlap;
                if (_state[leaf] == state)
                {
                    inState += overlap;
                }
            }

            if (matched <= eps || inState <= matched * MinOverlapFraction)
            {
                return RegionCoverage.None;
            }

            return inState >= matched * (1.0 - CoverageEpsilon) && matched >= target * MinMatchedFraction ? RegionCoverage.Full : RegionCoverage.Partial;
        }
    }

    // ---------------------------------------------------------------- 几何小工具

    private static Vec3f Vertex(float[] v, int i) => new(v[3 * i], v[(3 * i) + 1], v[(3 * i) + 2]);

    private static (Vec3f, Vec3f, Vec3f) Tri(float[] v, int[] t, int f) => (Vertex(v, t[3 * f]), Vertex(v, t[(3 * f) + 1]), Vertex(v, t[(3 * f) + 2]));

    private static double Diagonal(float[] v)
    {
        if (v.Length < 3)
        {
            return 0;
        }

        double x0 = v[0], y0 = v[1], z0 = v[2], x1 = x0, y1 = y0, z1 = z0;
        for (int k = 3; k + 2 < v.Length; k += 3)
        {
            x0 = Math.Min(x0, v[k]);
            x1 = Math.Max(x1, v[k]);
            y0 = Math.Min(y0, v[k + 1]);
            y1 = Math.Max(y1, v[k + 1]);
            z0 = Math.Min(z0, v[k + 2]);
            z1 = Math.Max(z1, v[k + 2]);
        }

        return Math.Sqrt(((x1 - x0) * (x1 - x0)) + ((y1 - y0) * (y1 - y0)) + ((z1 - z0) * (z1 - z0)));
    }

    /// <summary>单位法向与投影时丢掉的轴（法向绝对值最大的分量）；退化三角形返回 false〔原版 dominant_projection_axis〕。</summary>
    private static bool Plane(Vec3f a, Vec3f b, Vec3f c, out Vec3f unit, out int axis)
    {
        Vec3f n = (b - a).Cross(c - a);
        float len = n.Norm();
        unit = len > float.Epsilon ? n / len : Vec3f.Zero;
        float ax = Math.Abs(n.X), ay = Math.Abs(n.Y), az = Math.Abs(n.Z);
        axis = ax >= ay && ax >= az ? 0 : (ay >= az ? 1 : 2);
        return len > float.Epsilon;
    }

    /// <summary>三角形的包围盒，只在投影轴上两侧各放宽 √3 · band（原版 coverage 的查询盒）。</summary>
    private static (Vec3f Lo, Vec3f Hi) Widened(Vec3f a, Vec3f b, Vec3f c, int axis, double band)
    {
        float w = band > 0 ? (float)band * Sqrt3 : 0f;
        var lo = new Vec3f(Math.Min(a.X, Math.Min(b.X, c.X)), Math.Min(a.Y, Math.Min(b.Y, c.Y)), Math.Min(a.Z, Math.Min(b.Z, c.Z)));
        var hi = new Vec3f(Math.Max(a.X, Math.Max(b.X, c.X)), Math.Max(a.Y, Math.Max(b.Y, c.Y)), Math.Max(a.Z, Math.Max(b.Z, c.Z)));
        return axis switch
        {
            0 => (lo with { X = lo.X - w }, hi with { X = hi.X + w }),
            1 => (lo with { Y = lo.Y - w }, hi with { Y = hi.Y + w }),
            _ => (lo with { Z = lo.Z - w }, hi with { Z = hi.Z + w }),
        };
    }

    /// <summary>旧面是否算同一处表面：朝向夹角 60° 以内，形心离新面平面不超过 band。</summary>
    private static bool Agrees(Vec3f p, Vec3f q, Vec3f r, Vec3f unit, Vec3f onPlane, double band)
    {
        Vec3f n = (q - p).Cross(r - p);
        float len = n.Norm();
        if (len <= 0f || (n / len).Dot(unit) < NormalAgreementLimit)
        {
            return false;
        }

        return band <= 0 || Math.Abs((double)(((p + q + r) / 3f) - onPlane).Dot(unit)) <= band;
    }

    /// <summary>两个三角形投影（丢掉 <paramref name="axis"/>）后的重合面积〔原版 triangle_overlap_area / clip_polygon_by_triangle〕。</summary>
    private static double OverlapArea(Vec3f l0, Vec3f l1, Vec3f l2, Vec3f r0, Vec3f r1, Vec3f r2, int axis)
    {
        Span<double> poly = stackalloc double[20];
        Span<double> next = stackalloc double[20];
        int count = 3;
        Project(l0, axis, poly, 0);
        Project(l1, axis, poly, 1);
        Project(l2, axis, poly, 2);
        Span<double> clip = stackalloc double[6];
        Project(r0, axis, clip, 0);
        Project(r1, axis, clip, 1);
        Project(r2, axis, clip, 2);
        double clipArea = (Cross(clip[0], clip[1], clip[2], clip[3]) + Cross(clip[2], clip[3], clip[4], clip[5]) + Cross(clip[4], clip[5], clip[0], clip[1])) * 0.5;
        if (clipArea < 0)
        {
            (clip[2], clip[4]) = (clip[4], clip[2]);
            (clip[3], clip[5]) = (clip[5], clip[3]);
        }

        for (int e = 0; e < 3 && count > 0; e++)
        {
            double sx = clip[2 * e], sy = clip[(2 * e) + 1];
            double ex = clip[(2 * ((e + 1) % 3))] - sx, ey = clip[(2 * ((e + 1) % 3)) + 1] - sy;
            double edgeEps = Math.Max(1e-12, ((ex * ex) + (ey * ey)) * 1e-12);
            int outCount = 0;
            double px = poly[2 * (count - 1)], py = poly[(2 * (count - 1)) + 1];
            double pd = Cross(ex, ey, px - sx, py - sy);
            bool pin = pd >= -edgeEps;
            for (int i = 0; i < count; i++)
            {
                double cx = poly[2 * i], cy = poly[(2 * i) + 1];
                double cd = Cross(ex, ey, cx - sx, cy - sy);
                bool cin = cd >= -edgeEps;
                if (cin != pin && outCount < 10)
                {
                    double denom = pd - cd;
                    double ix, iy;
                    if (Math.Abs(denom) <= edgeEps)
                    {
                        (ix, iy) = Math.Abs(pd) <= Math.Abs(cd) ? (px, py) : (cx, cy);
                    }
                    else
                    {
                        double t = Math.Clamp(pd / denom, 0.0, 1.0);
                        ix = px + (t * (cx - px));
                        iy = py + (t * (cy - py));
                    }

                    next[2 * outCount] = ix;
                    next[(2 * outCount) + 1] = iy;
                    outCount++;
                }

                if (cin && outCount < 10)
                {
                    next[2 * outCount] = cx;
                    next[(2 * outCount) + 1] = cy;
                    outCount++;
                }

                px = cx;
                py = cy;
                pd = cd;
                pin = cin;
            }

            next[..(2 * outCount)].CopyTo(poly);
            count = outCount;
        }

        if (count < 3)
        {
            return 0;
        }

        double area = 0;
        for (int i = 0; i < count; i++)
        {
            int j = (i + 1) % count;
            area += Cross(poly[2 * i], poly[(2 * i) + 1], poly[2 * j], poly[(2 * j) + 1]);
        }

        return Math.Abs(0.5 * area);
    }

    private static double Cross(double ax, double ay, double bx, double by) => (ax * by) - (ay * bx);

    private static void Project(Vec3f p, int axis, Span<double> o, int i)
    {
        (o[2 * i], o[(2 * i) + 1]) = axis switch
        {
            0 => ((double)p.Y, (double)p.Z),
            1 => ((double)p.X, (double)p.Z),
            _ => ((double)p.X, (double)p.Y),
        };
    }

    /// <summary>
    /// 每个新面同形的旧面，没有为 -1：三个顶点依次各在 <paramref name="tol"/> 之内（网格哈希，格宽 = 容差；同一位置有几个旧顶点时都试）；有几个时取号小的。
    /// </summary>
    private static int[] MatchFaces(float[] oldV, int[] oldT, float[] newV, int[] newT, float tol, CancellationToken cancel)
    {
        int oldCount = oldV.Length / 3, newCount = newV.Length / 3, oldFaces = oldT.Length / 3, newFaces = newT.Length / 3;
        var result = new int[newFaces];
        Array.Fill(result, -1);
        if (!(tol > 0f) || oldCount == 0)
        {
            return result;
        }

        float x0 = float.MaxValue, y0 = float.MaxValue, z0 = float.MaxValue;
        for (int k = 0; k < oldCount; k++)
        {
            x0 = Math.Min(x0, oldV[3 * k]);
            y0 = Math.Min(y0, oldV[(3 * k) + 1]);
            z0 = Math.Min(z0, oldV[(3 * k) + 2]);
        }

        long Cell(float x, float y, float z, out bool ok)
        {
            double ix = Math.Floor((x - x0) / tol) + 2, iy = Math.Floor((y - y0) / tol) + 2, iz = Math.Floor((z - z0) / tol) + 2;
            ok = ix >= 0 && iy >= 0 && iz >= 0 && ix < (1 << 21) && iy < (1 << 21) && iz < (1 << 21);
            return ok ? ((long)ix << 42) | ((long)iy << 21) | (long)iz : 0;
        }

        // 旧顶点按格串链。
        var head = new Dictionary<long, int>(oldCount, MixedLong.Instance);
        var next = new int[oldCount];
        for (int k = 0; k < oldCount; k++)
        {
            next[k] = -1;
            long key = Cell(oldV[3 * k], oldV[(3 * k) + 1], oldV[(3 * k) + 2], out bool ok);
            if (ok)
            {
                next[k] = head.TryGetValue(key, out int h) ? h : -1;
                head[key] = k;
            }
        }

        // 旧面按第一个顶点归组。
        var start = new int[oldCount + 1];
        for (int f = 0; f < oldFaces; f++)
        {
            start[oldT[3 * f] + 1]++;
        }

        for (int v = 0; v < oldCount; v++)
        {
            start[v + 1] += start[v];
        }

        var faces = new int[oldFaces];
        var fill = (int[])start.Clone();
        for (int f = 0; f < oldFaces; f++)
        {
            faces[fill[oldT[3 * f]]++] = f;
        }

        float tol2 = tol * tol;
        bool Near(int o, int n) =>
            Sq(oldV[3 * o] - newV[3 * n]) + Sq(oldV[(3 * o) + 1] - newV[(3 * n) + 1]) + Sq(oldV[(3 * o) + 2] - newV[(3 * n) + 2]) <= tol2;
        const long Step = 1L << 21;
        Parallel.For(0, newFaces, new ParallelOptions { CancellationToken = cancel }, f =>
        {
            int a = newT[3 * f], b = newT[(3 * f) + 1], c = newT[(3 * f) + 2];
            long key = Cell(newV[3 * a], newV[(3 * a) + 1], newV[(3 * a) + 2], out bool ok);
            if (!ok)
            {
                return;
            }

            int best = -1;
            for (long dx = -1; dx <= 1; dx++)
            {
                for (long dy = -1; dy <= 1; dy++)
                {
                    for (long dz = -1; dz <= 1; dz++)
                    {
                        if (!head.TryGetValue(key + (dx * Step * Step) + (dy * Step) + dz, out int o))
                        {
                            continue;
                        }

                        for (; o >= 0; o = next[o])
                        {
                            if (!Near(o, a))
                            {
                                continue;
                            }

                            for (int k = start[o]; k < start[o + 1]; k++)
                            {
                                int g = faces[k];
                                if ((best < 0 || g < best) && Near(oldT[(3 * g) + 1], b) && Near(oldT[(3 * g) + 2], c))
                                {
                                    best = g;
                                }
                            }
                        }
                    }
                }
            }

            result[f] = best;
        });
        return result;

        static float Sq(float d) => d * d;
    }

    /// <summary>重涂面的一块：新网格面号、子网格、包围盒树。</summary>
    private sealed record Chunk(int[] Faces, float[] V, int[] T, TriangleSelector.FaceBoxTree Tree);

    /// <summary>每块大约这么多面（再小不值得并行）。</summary>
    private const int ChunkFaces = 20000;

    /// <summary>最多切这么多块。块数只看面数、不看本机处理器数，结果在各机器上相同（ADR-004）。</summary>
    private const int MaxChunks = 64;

    /// <summary>把面按形心沿包围盒最长的轴排序后切成若干块，每块面号升序。</summary>
    private static List<int[]> Partition(float[] v, int[] t, int[] faces)
    {
        int count = Math.Min(MaxChunks, (faces.Length + ChunkFaces - 1) / ChunkFaces);
        if (count <= 1)
        {
            return faces.Length == 0 ? [] : [faces];
        }

        var centre = new float[faces.Length * 3];
        float[] lo = [float.MaxValue, float.MaxValue, float.MaxValue], hi = [float.MinValue, float.MinValue, float.MinValue];
        for (int k = 0; k < faces.Length; k++)
        {
            for (int j = 0; j < 3; j++)
            {
                float c = (v[(3 * t[3 * faces[k]]) + j] + v[(3 * t[(3 * faces[k]) + 1]) + j] + v[(3 * t[(3 * faces[k]) + 2]) + j]) / 3f;
                centre[(3 * k) + j] = c;
                lo[j] = Math.Min(lo[j], c);
                hi[j] = Math.Max(hi[j], c);
            }
        }

        int axis = (hi[0] - lo[0]) >= (hi[1] - lo[1]) && (hi[0] - lo[0]) >= (hi[2] - lo[2]) ? 0 : ((hi[1] - lo[1]) >= (hi[2] - lo[2]) ? 1 : 2);
        int[] order = [.. Enumerable.Range(0, faces.Length)];
        StableSort.Sort(order.AsSpan(), Comparer<int>.Create((x, y) => centre[(3 * x) + axis].CompareTo(centre[(3 * y) + axis])));
        var parts = new List<int[]>(count);
        for (int p = 0; p < count; p++)
        {
            int from = (int)((long)faces.Length * p / count), to = (int)((long)faces.Length * (p + 1) / count);
            int[] part = [.. order[from..to].Select(k => faces[k])];
            StableSort.Sort(part.AsSpan());
            parts.Add(part);
        }

        return parts;
    }

    /// <summary>取出若干面组成的子网格（顶点按首次出现重新编号）。</summary>
    private static (float[] V, int[] T) SubMesh(float[] v, int[] t, int[] faces)
    {
        var remap = new Dictionary<int, int>();
        var outV = new List<float>();
        var outT = new int[faces.Length * 3];
        for (int k = 0; k < faces.Length; k++)
        {
            for (int j = 0; j < 3; j++)
            {
                int vi = t[(3 * faces[k]) + j];
                if (!remap.TryGetValue(vi, out int ni))
                {
                    ni = remap.Count;
                    remap[vi] = ni;
                    outV.Add(v[3 * vi]);
                    outV.Add(v[(3 * vi) + 1]);
                    outV.Add(v[(3 * vi) + 2]);
                }

                outT[(3 * k) + j] = ni;
            }
        }

        return ([.. outV], outT);
    }

    /// <summary>每个指定面的三条边（v0v1、v1v2、v2v0）对面的面（按顶点号共用边），没有为 -1。</summary>
    private static int[] Neighbors(int[] t, int[] faces)
    {
        var result = new int[faces.Length * 3];
        Array.Fill(result, -1);
        if (faces.Length == 0)
        {
            return result;
        }

        static long Key(int a, int b) => a < b ? ((long)a << 32) | (uint)b : ((long)b << 32) | (uint)a;
        var slots = new Dictionary<long, List<int>>(MixedLong.Instance);
        for (int k = 0; k < faces.Length; k++)
        {
            for (int e = 0; e < 3; e++)
            {
                long key = Key(t[(3 * faces[k]) + e], t[(3 * faces[k]) + ((e + 1) % 3)]);
                if (!slots.TryGetValue(key, out List<int>? list))
                {
                    slots[key] = list = [];
                }

                list.Add((3 * k) + e);
            }
        }

        int total = t.Length / 3;
        for (int f = 0; f < total; f++)
        {
            for (int e = 0; e < 3; e++)
            {
                if (!slots.TryGetValue(Key(t[(3 * f) + e], t[(3 * f) + ((e + 1) % 3)]), out List<int>? list))
                {
                    continue;
                }

                foreach (int slot in list)
                {
                    if (faces[slot / 3] != f && result[slot] < 0)
                    {
                        result[slot] = f;
                    }
                }
            }
        }

        return result;
    }

    private static readonly Dictionary<EnforcerBlockerType, string?> Whole = [];

    /// <summary>打包成 long 的格号、边号的散列：先打散（splitmix64 的收尾）再取高 32 位。缺省的 long 散列是高低两半异或，这两种键大量相撞。</summary>
    private sealed class MixedLong : IEqualityComparer<long>
    {
        internal static MixedLong Instance { get; } = new();

        public bool Equals(long x, long y) => x == y;

        public int GetHashCode(long obj)
        {
            ulong z = unchecked((ulong)obj + 0x9E3779B97F4A7C15UL);
            z = unchecked((z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL);
            z = unchecked((z ^ (z >> 27)) * 0x94D049BB133111EBUL);
            return unchecked((int)((z ^ (z >> 31)) >> 32));
        }
    }

    /// <summary>整片涂 <paramref name="state"/> 的单个三角形的串。</summary>
    private static string? WholeTriangle(EnforcerBlockerType state)
    {
        lock (Whole)
        {
            if (!Whole.TryGetValue(state, out string? s))
            {
                var sel = new TriangleSelector([0, 0, 0, 1, 0, 0, 0, 1, 0], [0, 1, 2]);
                sel.SetFacet(0, state);
                ImmutableArray<string?> strings = PaintStroke.ToStrings(sel.Serialize(), 1);
                s = strings.IsDefaultOrEmpty ? null : strings[0];
                Whole[state] = s;
            }

            return s;
        }
    }
}
