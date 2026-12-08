using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo.Spatial;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.Geo.Ordering;

/// <summary>层内路径排序：逐字构造贪心最近邻基线 B，再以 2-opt（Croes 1958）、Or-opt（Or 1976）与入口重选做只接受精确 Δ &lt; 0 的局部改进。输出逐项等于 B，或总代价严格小于 B。</summary>
public static class PathOrderer
{
    /// <summary>路径数上限 2^20。</summary>
    public const int MaxPaths = 1 << 20;

    /// <summary>罚项上限 2^40。</summary>
    public const long MaxPenalty = 1L << 40;

    internal const int NeighborCount = 8;

    /// <summary>局部搜索与入口重选交替的轮数 R。</summary>
    internal const int Rounds = 2;

    /// <summary>默认 T ≡ 0。</summary>
    public static OrderResult Order(IReadOnlyList<OrderPath> paths, Point2 start, CancellationToken cancellationToken = default) =>
        Order(paths, start, default(NoTravelPenalty), cancellationToken);

    /// <summary>
    /// 按给定转移罚项排序。前置条件失败抛 <see cref="GeoException"/>：
    /// <c>E-GEO-INPUT</c>（序号为负或重复、候选集非法、顶点数不足）、<c>E-GEO-PARAM</c>（罚项为负）、
    /// <c>E-GEO-DOMAIN</c>（越域）、<c>E-ORD-LIMIT</c>（路径数 &gt; 2^20 或罚项 &gt; 2^40）。
    /// </summary>
    public static OrderResult Order<TPenalty>(IReadOnlyList<OrderPath> paths, Point2 start, TPenalty penalty, CancellationToken cancellationToken = default)
        where TPenalty : struct, ITravelPenalty =>
        Order(paths, start, penalty, improve: true, cancellationToken);

    internal static OrderResult Order<TPenalty>(IReadOnlyList<OrderPath> paths, Point2 start, TPenalty penalty, bool improve, CancellationToken cancellationToken)
        where TPenalty : struct, ITravelPenalty
    {
        ArgumentNullException.ThrowIfNull(paths);
        cancellationToken.ThrowIfCancellationRequested();
        var solver = new Solver<TPenalty>(paths, start, penalty, cancellationToken);
        return solver.Run(improve);
    }

    private sealed class Solver<TPenalty>
        where TPenalty : struct, ITravelPenalty
    {
        private const int CancelInterval = 4096;

        private readonly TPenalty _penalty;
        private readonly CancellationToken _ct;
        private readonly PathEndpoint _p0;
        private readonly int _n;

        // 路径（按 (优先级, 序号) 排序后的内部下标）
        private readonly int[] _pathUser;
        private readonly int[] _pathGroup;

        // 候选（全局编号：组序、路径序号、候选序号升序）
        private readonly int[] _candPath;
        private readonly int[] _candJ;
        private readonly int[] _candVertex;
        private readonly Point2[] _candEntry;
        private readonly Point2[] _candExit;
        private readonly long[] _candE;
        private readonly int[] _candFlip;
        private readonly int[] _pathCandStart;
        private readonly int[] _pathCandCount;

        // 组
        private readonly int[] _groupPosStart;
        private readonly int[] _groupCandStart;
        private readonly StrTree?[] _groupTree;
        private readonly ulong[]?[] _groupExcluded;

        // 序列
        private readonly int[] _seq;
        private readonly int[] _posOf;
        private readonly int[] _groupOfPos;
        private readonly int[] _nonRevPrefix;
        private readonly long[] _rPrefix;
        private readonly long[] _ePrefix;
        private readonly bool _fast;

        private readonly int[]?[] _neighbors;
        private readonly List<int> _scratch = [];
        private long _attempts;
        private int _accepted;

        public Solver(IReadOnlyList<OrderPath> paths, Point2 start, TPenalty penalty, CancellationToken ct)
        {
            _penalty = penalty;
            _ct = ct;
            _n = paths.Count;
            if (_n > MaxPaths)
            {
                throw new GeoException(GeoErrorCode.OrderLimit, StrTree.Inv($"{_n} paths exceed 2^20 (S-GEO-005 3.5.7)"));
            }

            if (!CoordinateDomain.Contains(start))
            {
                throw new GeoException(GeoErrorCode.Domain, StrTree.Inv($"start ({start.X}, {start.Y}) outside |x|,|y| < 2^31"));
            }

            _p0 = new PathEndpoint(start, -1, -1);
            var order = new OrderPath[_n];
            for (int i = 0; i < _n; i++)
            {
                order[i] = paths[i] ?? throw new ArgumentException("null path", nameof(paths));
                Validate(order[i]);
            }

            // 先按序号（检查唯一性），再按 (优先级, 序号)：与列出次序无关。
            CheckUniqueIds(order);
            StableSort.Sort(order.AsSpan(), ByPriorityThenId.Instance);

            _pathUser = new int[_n];
            _pathGroup = new int[_n];
            _pathCandStart = new int[_n];
            _pathCandCount = new int[_n];
            var groupPos = new List<int>();
            var groupCand = new List<int>();
            var candPath = new List<int>();
            var candJ = new List<int>();
            var candVertex = new List<int>();
            var candE = new List<long>();
            for (int p = 0; p < _n; p++)
            {
                OrderPath path = order[p];
                if (p == 0 || path.Priority != order[p - 1].Priority)
                {
                    groupPos.Add(p);
                    groupCand.Add(candPath.Count);
                }

                _pathUser[p] = path.Id;
                _pathGroup[p] = groupPos.Count - 1;
                _pathCandStart[p] = candPath.Count;
                int last = path.Vertices.Length - 1;
                if (!path.IsClosed)
                {
                    candPath.Add(p);
                    candJ.Add(0);
                    candVertex.Add(0);
                    candE.Add(path.ForwardPenalty);
                    if (path.AllowReverse)
                    {
                        candPath.Add(p);
                        candJ.Add(1);
                        candVertex.Add(last);
                        candE.Add(path.ReversePenalty);
                    }
                }
                else if (path.Entries is null)
                {
                    for (int v = 0; v <= last; v++)
                    {
                        candPath.Add(p);
                        candJ.Add(v);
                        candVertex.Add(v);
                        candE.Add(0);
                    }
                }
                else
                {
                    var entries = new EntryCandidate[path.Entries.Count];
                    for (int k = 0; k < entries.Length; k++)
                    {
                        entries[k] = path.Entries[k];
                    }

                    StableSort.Sort(entries.AsSpan(), ByVertex.Instance);
                    foreach (EntryCandidate ec in entries)
                    {
                        candPath.Add(p);
                        candJ.Add(ec.VertexIndex);
                        candVertex.Add(ec.VertexIndex);
                        candE.Add(ec.Penalty);
                    }
                }

                _pathCandCount[p] = candPath.Count - _pathCandStart[p];
            }

            int m = candPath.Count;
            _candPath = [.. candPath];
            _candJ = [.. candJ];
            _candVertex = [.. candVertex];
            _candE = [.. candE];
            _candEntry = new Point2[m];
            _candExit = new Point2[m];
            _candFlip = new int[m];
            bool flatOpenE = true;
            for (int c = 0; c < m; c++)
            {
                OrderPath path = order[_candPath[c]];
                Point2[] v = path.Vertices;
                _candEntry[c] = v[_candVertex[c]];
                if (path.IsClosed)
                {
                    _candExit[c] = _candEntry[c];
                    _candFlip[c] = c;
                }
                else
                {
                    _candExit[c] = _candJ[c] == 0 ? v[^1] : v[0];
                    _candFlip[c] = _pathCandCount[_candPath[c]] == 2 ? (_candJ[c] == 0 ? c + 1 : c - 1) : -1;
                    flatOpenE &= path.ForwardPenalty == path.ReversePenalty;
                }
            }

            _groupPosStart = [.. groupPos, _n];
            _groupCandStart = [.. groupCand, m];
            int groups = groupPos.Count;
            _groupTree = new StrTree?[groups];
            _groupExcluded = new ulong[]?[groups];
            _neighbors = new int[]?[m];
            _seq = new int[_n];
            _posOf = new int[_n];
            _groupOfPos = new int[_n];
            _nonRevPrefix = new int[_n + 1];
            _rPrefix = new long[_n + groups + 1];
            _ePrefix = new long[_n + groups + 1];
            _fast = penalty.IsReversalInvariant && flatOpenE;
        }

        private static void Validate(OrderPath path)
        {
            if (path.Id < 0)
            {
                throw new GeoException(GeoErrorCode.Input, StrTree.Inv($"path id {path.Id} is negative"));
            }

            Point2[] v = path.Vertices;
            int min = path.IsClosed ? 3 : 2;
            if (v.Length < min)
            {
                throw new GeoException(GeoErrorCode.Input, StrTree.Inv($"path {path.Id} has {v.Length} vertices (< {min})"));
            }

            foreach (Point2 p in v)
            {
                if (!CoordinateDomain.Contains(p))
                {
                    throw new GeoException(GeoErrorCode.Domain, StrTree.Inv($"path {path.Id} vertex ({p.X}, {p.Y}) outside |x|,|y| < 2^31"));
                }
            }

            CheckPenalty(path.ForwardPenalty, path.Id);
            CheckPenalty(path.ReversePenalty, path.Id);
            if (path.IsClosed && path.Entries is not null)
            {
                if (path.Entries.Count == 0)
                {
                    throw new GeoException(GeoErrorCode.Input, StrTree.Inv($"path {path.Id} has an empty entry candidate set"));
                }

                var seen = new bool[v.Length];
                foreach (EntryCandidate ec in path.Entries)
                {
                    if (ec.VertexIndex < 0 || ec.VertexIndex >= v.Length || seen[ec.VertexIndex])
                    {
                        throw new GeoException(GeoErrorCode.Input, StrTree.Inv($"path {path.Id} entry candidate {ec.VertexIndex} out of range or repeated"));
                    }

                    seen[ec.VertexIndex] = true;
                    CheckPenalty(ec.Penalty, path.Id);
                }
            }
        }

        private static void CheckPenalty(long value, int pathId)
        {
            if (value < 0)
            {
                throw new GeoException(GeoErrorCode.Parameter, StrTree.Inv($"path {pathId}: negative penalty {value}"));
            }

            if (value > MaxPenalty)
            {
                throw new GeoException(GeoErrorCode.OrderLimit, StrTree.Inv($"path {pathId}: penalty {value} exceeds 2^40 (S-GEO-005 3.5.7)"));
            }
        }

        private static void CheckUniqueIds(OrderPath[] sortedByPriority)
        {
            int[] ids = new int[sortedByPriority.Length];
            for (int i = 0; i < ids.Length; i++)
            {
                ids[i] = sortedByPriority[i].Id;
            }

            StableSort.Sort(ids.AsSpan());
            for (int i = 1; i < ids.Length; i++)
            {
                if (ids[i] == ids[i - 1])
                {
                    throw new GeoException(GeoErrorCode.Input, StrTree.Inv($"duplicate path id {ids[i]}"));
                }
            }
        }

        // ---- 代价 ----

        private PathEndpoint EntryEp(int c) => new(_candEntry[c], _pathUser[_candPath[c]], _candJ[c]);

        private PathEndpoint ExitEp(int c) => new(_candExit[c], _pathUser[_candPath[c]], _candJ[c]);

        private PathEndpoint PredEp(int pos) => pos == 0 ? _p0 : ExitEp(_seq[pos - 1]);

        private long T(in PathEndpoint from, int c)
        {
            PathEndpoint to = EntryEp(c);
            long t = _penalty.Penalty(in from, in to);
            if (t < 0 || t > MaxPenalty)
            {
                throw new GeoException(t < 0 ? GeoErrorCode.Parameter : GeoErrorCode.OrderLimit, StrTree.Inv($"travel penalty {t} outside [0, 2^40] for path {to.PathId}"));
            }

            return t;
        }

        // 转移 D + T（不含入口罚项 E）。
        private long Tr(in PathEndpoint from, int c) =>
            (long)IntegerSqrt.RoundSqrt(SpatialMath.DistanceSquared(from.Point.X, from.Point.Y, _candEntry[c].X, _candEntry[c].Y)) + T(in from, c);

        private long Dist(Point2 from, int c) =>
            (long)IntegerSqrt.RoundSqrt(SpatialMath.DistanceSquared(from.X, from.Y, _candEntry[c].X, _candEntry[c].Y));

        private long TotalCost()
        {
            long sum = 0;
            for (int pos = 0; pos < _n; pos++)
            {
                sum += Tr(PredEp(pos), _seq[pos]) + _candE[_seq[pos]];
            }

            return sum;
        }

        // ---- 主流程 ----

        public OrderResult Run(bool improve)
        {
            if (_n == 0)
            {
                return new OrderResult([], 0, [], 0, 0, false);
            }

            BuildBaseline();
            long baselineCost = TotalCost();
            OrderStep[] baseline = Steps();
            if (!improve)
            {
                return new OrderResult(baseline, baselineCost, baseline, baselineCost, 0, false);
            }

            InitSequenceState();
            long cap = (256L * _n) + 1024;
            int acceptCap = (16 * _n) + 16;
            for (int round = 0; round < Rounds; round++)
            {
                int before = _accepted;
                LocalSearch(cap, acceptCap);
                ReselectEntries(cap, acceptCap);
                if (_accepted == before || _attempts >= cap || _accepted >= acceptCap)
                {
                    break;
                }
            }

            long cost = TotalCost();
            if (_accepted > 0 && (cost >= baselineCost || !SequenceIsValid()))
            {
                Debug.Fail("local improvement accepted moves but did not reduce the cost or broke a constraint");
                return new OrderResult(baseline, baselineCost, baseline, baselineCost, _accepted, true);
            }

            OrderStep[] steps = _accepted == 0 ? baseline : Steps();
            return new OrderResult(steps, cost, baseline, baselineCost, _accepted, false) { AttemptedMoves = _attempts };
        }

        // 兜底的约束复核：每条路径恰好一次、位于本组的位置区间、候选属于该路径（开放路径的候选 1 只在允许反向时存在，所以候选合法即方向合法）。
        private bool SequenceIsValid()
        {
            var seen = new bool[_n];
            for (int pos = 0; pos < _n; pos++)
            {
                int c = _seq[pos];
                int p = _candPath[c];
                if (seen[p] || _pathGroup[p] != _groupOfPos[pos] || _posOf[p] != pos
                    || c < _pathCandStart[p] || c >= _pathCandStart[p] + _pathCandCount[p])
                {
                    return false;
                }

                seen[p] = true;
            }

            return true;
        }

        private OrderStep[] Steps()
        {
            var steps = new OrderStep[_n];
            for (int pos = 0; pos < _n; pos++)
            {
                int c = _seq[pos];
                int p = _candPath[c];
                bool open = _candFlip[c] != c;
                steps[pos] = new OrderStep(_pathUser[p], open && _candJ[c] == 1, _candJ[c], _candVertex[c]);
            }

            return steps;
        }

        private StrTree GroupTree(int g)
        {
            if (_groupTree[g] is { } t)
            {
                return t;
            }

            int cs = _groupCandStart[g], ce = _groupCandStart[g + 1];
            var items = new SpatialItem[ce - cs];
            for (int c = cs; c < ce; c++)
            {
                items[c - cs] = SpatialItem.OfPoint(c - cs, _candEntry[c]);
            }

            t = StrTree.Build(items, _ct);
            _groupTree[g] = t;
            _groupExcluded[g] = new ulong[((ce - cs) + 63) >> 6];
            return t;
        }

        // ---- 基线 B ----

        private void BuildBaseline()
        {
            PathEndpoint cur = _p0;
            int pos = 0;
            for (int g = 0; g + 1 < _groupPosStart.Length; g++)
            {
                int cs = _groupCandStart[g], ce = _groupCandStart[g + 1];
                int count = _groupPosStart[g + 1] - _groupPosStart[g];
                var alive = new bool[ce - cs];
                Array.Fill(alive, true);
                BaselineSearch? search = ce - cs > 64 ? new BaselineSearch(this, g) : null;
                for (int step = 0; step < count; step++)
                {
                    if ((pos & 1023) == 1023)
                    {
                        _ct.ThrowIfCancellationRequested();
                    }

                    int best = search is null ? LinearBest(in cur, cs, alive) : search.Best(in cur);
                    int p = _candPath[best];
                    _seq[pos] = best;
                    _posOf[p] = pos;
                    _groupOfPos[pos] = g;
                    pos++;
                    for (int c = _pathCandStart[p]; c < _pathCandStart[p] + _pathCandCount[p]; c++)
                    {
                        alive[c - cs] = false;
                        search?.Kill(c - cs);
                    }

                    cur = ExitEp(best);
                }
            }
        }

        // 候选键 (c, 路径序号, 候选序号)；候选编号即该字典序，所以按 (c, 编号) 比较。
        private int LinearBest(in PathEndpoint cur, int cs, bool[] alive)
        {
            int best = -1;
            long bestCost = long.MaxValue;
            for (int i = 0; i < alive.Length; i++)
            {
                if (!alive[i])
                {
                    continue;
                }

                long cost = Tr(in cur, cs + i) + _candE[cs + i];
                if (cost < bestCost)
                {
                    bestCost = cost;
                    best = cs + i;
                }
            }

            return best;
        }

        /// <summary>最优优先搜索：节点下界 L = RoundSqrt(盒到 cur 的最小 d²) ≤ 子树内任一候选的 D ≤ c（T、E ≥ 0）。只在 L &gt; 当前最优 c 时剪枝（L = c 不剪）；存活计数为 0 的子树跳过。</summary>
        private sealed class BaselineSearch
        {
            private readonly Solver<TPenalty> _s;
            private readonly StrTree _tree;
            private readonly int _cs;
            private readonly int[] _aliveCount;
            private readonly int[] _parent;
            private readonly int[] _itemLeaf;
            private readonly int[] _itemOfLocal;
            private readonly bool[] _alive;
            private readonly List<(long L, int Node)> _heap = [];

            public BaselineSearch(Solver<TPenalty> s, int g)
            {
                _s = s;
                _tree = s.GroupTree(g);
                _cs = s._groupCandStart[g];
                ReadOnlySpan<StrTree.Node> nodes = _tree.Nodes;
                ReadOnlySpan<StrTree.Item> items = _tree.Items;
                _aliveCount = new int[nodes.Length];
                _parent = new int[nodes.Length];
                Array.Fill(_parent, -1);
                _itemLeaf = new int[items.Length];
                _itemOfLocal = new int[items.Length];
                _alive = new bool[items.Length];
                Array.Fill(_alive, true);
                for (int nd = 0; nd < nodes.Length; nd++)
                {
                    StrTree.Node node = nodes[nd];
                    for (int k = node.First; k < node.First + node.Count; k++)
                    {
                        if (nd < _tree.LeafCount)
                        {
                            _itemLeaf[k] = nd;
                            _itemOfLocal[items[k].Id] = k;
                        }
                        else
                        {
                            _parent[k] = nd;
                        }
                    }

                    _aliveCount[nd] = nd < _tree.LeafCount ? node.Count : 0;
                }

                for (int nd = _tree.LeafCount; nd < nodes.Length; nd++)
                {
                    StrTree.Node node = nodes[nd];
                    for (int k = node.First; k < node.First + node.Count; k++)
                    {
                        _aliveCount[nd] += _aliveCount[k];
                    }
                }
            }

            public void Kill(int local)
            {
                int item = _itemOfLocal[local];
                if (!_alive[item])
                {
                    return;
                }

                _alive[item] = false;
                for (int nd = _itemLeaf[item]; nd >= 0; nd = _parent[nd])
                {
                    _aliveCount[nd]--;
                }
            }

            public int Best(in PathEndpoint cur)
            {
                ReadOnlySpan<StrTree.Node> nodes = _tree.Nodes;
                ReadOnlySpan<StrTree.Item> items = _tree.Items;
                long bestCost = long.MaxValue;
                int best = int.MaxValue;
                _heap.Clear();
                PushNode(_tree.Root, cur.Point);
                while (_heap.Count > 0)
                {
                    (long l, int nd) = PopMin();
                    if (l > bestCost)
                    {
                        break;
                    }

                    StrTree.Node node = nodes[nd];
                    if (nd < _tree.LeafCount)
                    {
                        for (int k = node.First; k < node.First + node.Count; k++)
                        {
                            if (!_alive[k])
                            {
                                continue;
                            }

                            int local = items[k].Id;
                            long cost = _s.Tr(in cur, _cs + local) + _s._candE[_cs + local];
                            if (cost < bestCost || (cost == bestCost && local < best))
                            {
                                bestCost = cost;
                                best = local;
                            }
                        }
                    }
                    else
                    {
                        for (int k = node.First; k < node.First + node.Count; k++)
                        {
                            PushNode(k, cur.Point);
                        }
                    }
                }

                return _cs + best;
            }

            private void PushNode(int nd, Point2 q)
            {
                if (_aliveCount[nd] == 0)
                {
                    return;
                }

                StrTree.Node node = _tree.Nodes[nd];
                long l = (long)IntegerSqrt.RoundSqrt(SpatialMath.BoxDistanceSquared(q.X, q.Y, node.MinX, node.MinY, node.MaxX, node.MaxY));
                _heap.Add((l, nd));
                int i = _heap.Count - 1;
                while (i > 0)
                {
                    int p = (i - 1) >> 1;
                    if (!Less(_heap[i], _heap[p]))
                    {
                        break;
                    }

                    (_heap[i], _heap[p]) = (_heap[p], _heap[i]);
                    i = p;
                }
            }

            private (long L, int Node) PopMin()
            {
                (long L, int Node) top = _heap[0];
                int last = _heap.Count - 1;
                _heap[0] = _heap[last];
                _heap.RemoveAt(last);
                int i = 0;
                while (true)
                {
                    int c = (2 * i) + 1;
                    if (c >= _heap.Count)
                    {
                        break;
                    }

                    if (c + 1 < _heap.Count && Less(_heap[c + 1], _heap[c]))
                    {
                        c++;
                    }

                    if (!Less(_heap[c], _heap[i]))
                    {
                        break;
                    }

                    (_heap[i], _heap[c]) = (_heap[c], _heap[i]);
                    i = c;
                }

                return top;
            }

            private static bool Less((long L, int Node) a, (long L, int Node) b) => a.L != b.L ? a.L < b.L : a.Node < b.Node;
        }

        // ---- 序列状态 ----

        private void InitSequenceState()
        {
            RefreshNonRev(0, _n - 1);
            if (!_fast)
            {
                for (int g = 0; g + 1 < _groupPosStart.Length; g++)
                {
                    RefreshPrefix(g, _groupPosStart[g]);
                }
            }
        }

        // 前缀计数：位置 [0, pos) 中不可反向的开放路径数。
        private void RefreshNonRev(int from, int to)
        {
            for (int pos = from; pos <= to; pos++)
            {
                _nonRevPrefix[pos + 1] = _nonRevPrefix[pos] + (_candFlip[_seq[pos]] < 0 ? 1 : 0);
            }
        }

        // 区间反转的第 2、3 项的组内前缀和，从位置 from 刷新到组末。第 g 组占下标 [gs + g, ge + g]，各组互不重叠，刷新一组不影响其他组。
        private void RefreshPrefix(int g, int from)
        {
            int gs = _groupPosStart[g], ge = _groupPosStart[g + 1];
            from = Math.Max(from, gs);
            if (from == gs)
            {
                _rPrefix[gs + g] = 0;
                _ePrefix[gs + g] = 0;
            }

            for (int t = from; t < ge; t++)
            {
                int c = _seq[t];
                int f = _candFlip[c];
                _ePrefix[t + 1 + g] = _ePrefix[t + g] + (f >= 0 ? _candE[f] - _candE[c] : 0);
                long r = 0;
                if (t + 1 < ge)
                {
                    int c1 = _seq[t + 1];
                    int f1 = _candFlip[c1];
                    if (f >= 0 && f1 >= 0)
                    {
                        r = T(ExitEp(f1), f) - T(ExitEp(c), c1);
                    }
                }

                _rPrefix[t + 1 + g] = _rPrefix[t + g] + r;
            }
        }

        private bool CanReverse(int a, int b) => _nonRevPrefix[b + 1] - _nonRevPrefix[a] == 0;

        private int[] Neighbors(int c)
        {
            if (_neighbors[c] is { } list)
            {
                return list;
            }

            list = QueryNeighbors(_candExit[c], _pathGroup[_candPath[c]], _candPath[c]);
            _neighbors[c] = list;
            return list;
        }

        // 本组 k 个最近的候选（不含 ownPath 的候选），按 (d², 编号) 升序；返回全局候选编号。
        private int[] QueryNeighbors(Point2 q, int g, int ownPath)
        {
            StrTree tree = GroupTree(g);
            ulong[] excluded = _groupExcluded[g]!;
            int cs = _groupCandStart[g];
            if (ownPath >= 0)
            {
                for (int c = _pathCandStart[ownPath]; c < _pathCandStart[ownPath] + _pathCandCount[ownPath]; c++)
                {
                    excluded[(c - cs) >> 6] |= 1UL << ((c - cs) & 63);
                }
            }

            tree.Nearest(q, NeighborCount, _scratch, excluded);
            if (ownPath >= 0)
            {
                for (int c = _pathCandStart[ownPath]; c < _pathCandStart[ownPath] + _pathCandCount[ownPath]; c++)
                {
                    excluded[(c - cs) >> 6] &= ~(1UL << ((c - cs) & 63));
                }
            }

            var list = new int[_scratch.Count];
            for (int i = 0; i < list.Length; i++)
            {
                list[i] = cs + _scratch[i];
            }

            return list;
        }

        // ---- 局部搜索 ----

        private bool Budget(long cap)
        {
            if (++_attempts % CancelInterval == 0)
            {
                _ct.ThrowIfCancellationRequested();
            }

            return _attempts <= cap;
        }

        private void LocalSearch(long cap, int acceptCap)
        {
            while (true)
            {
                bool any = false;
                for (int i = -1; i < _n - 1; i++)
                {
                    while (true)
                    {
                        if (_attempts >= cap || _accepted >= acceptCap)
                        {
                            return;
                        }

                        if (!TryTwoOpt(i, cap) && !TryOrOpt(i, cap))
                        {
                            break;
                        }

                        any = true;
                        _accepted++;
                    }
                }

                if (!any)
                {
                    return;
                }
            }
        }

        // 2-opt：反转 [i + 1, b]，候选取自位置 i 的出口（i = −1 时为 P0）的邻域列表。
        private bool TryTwoOpt(int i, long cap)
        {
            int a = i + 1;
            int g = _groupOfPos[a];
            int ge = _groupPosStart[g + 1];
            int[] nbrs = i >= 0 && _groupOfPos[i] == g ? Neighbors(_seq[i]) : QueryNeighbors(i < 0 ? _p0.Point : _candExit[_seq[i]], g, -1);
            PathEndpoint pred = PredEp(a);

            // 正增益准则（Johnson & McGeoch 1997 的邻域列表剪枝）：新转移的距离须小于被替换转移的代价；邻域列表按距离升序，首个不满足者之后全部跳过。只决定尝试哪些移动，接受仍以精确 Δ < 0 为准。
            long gain = Tr(in pred, _seq[a]);
            foreach (int cand in nbrs)
            {
                if (Dist(pred.Point, cand) >= gain)
                {
                    break;
                }

                int b = _posOf[_candPath[cand]];
                if (b <= a || b >= ge || _candFlip[_seq[b]] != cand || !CanReverse(a, b))
                {
                    continue;
                }

                if (!Budget(cap))
                {
                    return false;
                }

                long delta = TwoOptDelta(in pred, a, b);
                if (delta < 0)
                {
                    ApplyReverse(a, b);
                    return true;
                }
            }

            return false;
        }

        private long TwoOptDelta(in PathEndpoint pred, int a, int b)
        {
            int ca = _seq[a], cb = _seq[b];
            int fa = _candFlip[ca], fb = _candFlip[cb];
            long delta = Tr(in pred, fb) - Tr(in pred, ca);
            if (b + 1 < _n)
            {
                int cn = _seq[b + 1];
                delta += Tr(ExitEp(fa), cn) - Tr(ExitEp(cb), cn);
            }

            if (_fast)
            {
                return delta;
            }

            // 区间内转移反向的 T 变化与入口罚项变化（D 对称，不变）。
            int g = _groupOfPos[a];
            return delta + (_rPrefix[b + g] - _rPrefix[a + g]) + (_ePrefix[b + 1 + g] - _ePrefix[a + g]);
        }

        private void ApplyReverse(int a, int b)
        {
#if DEBUG
            long before = TotalCost();
            long expected = TwoOptDelta(PredEp(a), a, b);
#endif
            for (int lo = a, hi = b; lo <= hi; lo++, hi--)
            {
                int x = _candFlip[_seq[lo]], y = _candFlip[_seq[hi]];
                _seq[lo] = y;
                _seq[hi] = x;
            }

            for (int pos = a; pos <= b; pos++)
            {
                _posOf[_candPath[_seq[pos]]] = pos;
            }

            RefreshNonRev(a, b);
            if (!_fast)
            {
                RefreshPrefix(_groupOfPos[a], a - 1);
            }
#if DEBUG
            Debug.Assert(TotalCost() - before == expected, "2-opt delta disagrees with recomputation");
#endif
        }

        // Or-opt：段 [i, i + L − 1]（L = 1、2、3），先正向后反向，插入位置取自段末出口的邻域列表。
        private bool TryOrOpt(int i, long cap)
        {
            if (i < 0)
            {
                return false;
            }

            int g = _groupOfPos[i];
            int gs = _groupPosStart[g], ge = _groupPosStart[g + 1];
            for (int len = 1; len <= 3 && i + len <= ge; len++)
            {
                int last = i + len - 1;
                for (int dir = 0; dir < 2; dir++)
                {
                    bool reversed = dir == 1;
                    if (reversed && !CanReverse(i, last))
                    {
                        continue;
                    }

                    // 段的新首、新末候选
                    int first = reversed ? _candFlip[_seq[last]] : _seq[i];
                    int end = reversed ? _candFlip[_seq[i]] : _seq[last];

                    // 正增益准则：取出段节省的代价 G；插入处的新转移 end → t1 的距离须小于 G（列表按距离升序）。
                    PathEndpoint predI = PredEp(i);
                    long gain = Tr(in predI, _seq[i]) + (last + 1 < _n ? Tr(ExitEp(_seq[last]), _seq[last + 1]) - Tr(in predI, _seq[last + 1]) : 0);
                    if (gain <= 0)
                    {
                        continue;
                    }

                    foreach (int cand in Neighbors(end))
                    {
                        if (Dist(_candExit[end], cand) >= gain)
                        {
                            break;
                        }

                        int t1 = _posOf[_candPath[cand]];
                        int t = t1 - 1;
                        if (_seq[t1] != cand || t1 < gs || t1 >= ge || (t1 >= i && t1 <= last + 1))
                        {
                            continue;
                        }

                        if (!Budget(cap))
                        {
                            return false;
                        }

                        long delta = OrOptDelta(i, last, t, first, end, reversed);
                        if (delta < 0)
                        {
                            ApplyOrOpt(i, last, t, reversed);
                            return true;
                        }
                    }
                }
            }

            return false;
        }

        private long OrOptDelta(int i, int last, int t, int first, int end, bool reversed)
        {
            PathEndpoint pred = PredEp(i);
            long removed = Tr(in pred, _seq[i]) + Tr(PredEp(t + 1), _seq[t + 1]);
            long added = Tr(PredEp(t + 1), first) + Tr(ExitEp(end), _seq[t + 1]);
            if (last + 1 < _n)
            {
                removed += Tr(ExitEp(_seq[last]), _seq[last + 1]);
                added += Tr(in pred, _seq[last + 1]);
            }

            if (reversed)
            {
                for (int k = i; k < last; k++)
                {
                    removed += Tr(ExitEp(_seq[k]), _seq[k + 1]) + _candE[_seq[k]];
                    added += Tr(ExitEp(_candFlip[_seq[k + 1]]), _candFlip[_seq[k]]) + _candE[_candFlip[_seq[k]]];
                }

                removed += _candE[_seq[last]];
                added += _candE[_candFlip[_seq[last]]];
            }

            return added - removed;
        }

        private void ApplyOrOpt(int i, int last, int t, bool reversed)
        {
#if DEBUG
            long before = TotalCost();
            long expected = OrOptDelta(i, last, t, reversed ? _candFlip[_seq[last]] : _seq[i], reversed ? _candFlip[_seq[i]] : _seq[last], reversed);
#endif
            int len = last - i + 1;
            Span<int> seg = stackalloc int[3];
            for (int k = 0; k < len; k++)
            {
                seg[k] = reversed ? _candFlip[_seq[last - k]] : _seq[i + k];
            }

            int lo, hi;
            if (t > last)
            {
                // 段后移：(last, t] 前移 len 位，段放在 t − len + 1 处
                for (int k = last + 1; k <= t; k++)
                {
                    _seq[k - len] = _seq[k];
                }

                for (int k = 0; k < len; k++)
                {
                    _seq[t - len + 1 + k] = seg[k];
                }

                lo = i;
                hi = t;
            }
            else
            {
                // 段前移：[t + 1, i) 后移 len 位，段放在 t + 1 处
                for (int k = i - 1; k >= t + 1; k--)
                {
                    _seq[k + len] = _seq[k];
                }

                for (int k = 0; k < len; k++)
                {
                    _seq[t + 1 + k] = seg[k];
                }

                lo = t + 1;
                hi = last;
            }

            for (int pos = lo; pos <= hi; pos++)
            {
                _posOf[_candPath[_seq[pos]]] = pos;
            }

            RefreshNonRev(lo, hi);
            if (!_fast)
            {
                RefreshPrefix(_groupOfPos[lo], lo - 1);
            }
#if DEBUG
            Debug.Assert(TotalCost() - before == expected, "Or-opt delta disagrees with recomputation");
#endif
        }

        // ---- 入口重选 ----

        // 上限：求值或接受次数达到上限即结束全部改进；求值上限在某个位置的候选中途达到时，该位置不作修改。
        private void ReselectEntries(long cap, int acceptCap)
        {
            for (int pos = 0; pos < _n; pos++)
            {
                if (_attempts >= cap || _accepted >= acceptCap)
                {
                    return;
                }

                int cur = _seq[pos];
                int p = _candPath[cur];
                if (_pathCandCount[p] < 2)
                {
                    continue;
                }

                PathEndpoint pred = PredEp(pos);
                long baseCost = Tr(in pred, cur) + _candE[cur] + (pos + 1 < _n ? Tr(ExitEp(cur), _seq[pos + 1]) : 0);
                long bestDelta = 0;
                int best = -1;
                for (int c = _pathCandStart[p]; c < _pathCandStart[p] + _pathCandCount[p]; c++)
                {
                    if (c == cur)
                    {
                        continue;
                    }

                    if (!Budget(cap))
                    {
                        return;
                    }

                    long cost = Tr(in pred, c) + _candE[c] + (pos + 1 < _n ? Tr(ExitEp(c), _seq[pos + 1]) : 0);
                    long delta = cost - baseCost;
                    if (delta < bestDelta)
                    {
                        bestDelta = delta;
                        best = c; // 候选按序号升序遍历，严格小于才替换：平局取序号小者
                    }
                }

                if (best >= 0)
                {
                    _seq[pos] = best;
                    _accepted++;
                    RefreshNonRev(pos, pos);
                    if (!_fast)
                    {
                        RefreshPrefix(_groupOfPos[pos], pos - 1);
                    }
                }
            }
        }

        private sealed class ByPriorityThenId : IComparer<OrderPath>
        {
            public static readonly ByPriorityThenId Instance = new();

            public int Compare(OrderPath? a, OrderPath? b)
            {
                int c = a!.Priority.CompareTo(b!.Priority);
                return c != 0 ? c : a.Id.CompareTo(b.Id);
            }
        }

        private sealed class ByVertex : IComparer<EntryCandidate>
        {
            public static readonly ByVertex Instance = new();

            public int Compare(EntryCandidate a, EntryCandidate b) => a.VertexIndex.CompareTo(b.VertexIndex);
        }
    }
}
