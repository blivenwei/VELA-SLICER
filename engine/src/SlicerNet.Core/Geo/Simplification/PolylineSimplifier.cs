using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo.Spatial;

namespace SlicerNet.Core.Geo.Simplification;

/// <summary>
/// 带拓扑约束、以距离容差为接受判据的 Visvalingam–Whyatt 变体 VW-D（Visvalingam &amp; Whyatt 1993；约束思路见 Saalfeld 1999）。
/// 只删点，不移动、不新增顶点；全部判断为精确整数运算。
/// </summary>
public static class PolylineSimplifier
{
    private const int CancelInterval = 4096;

    /// <summary>
    /// 简化一组元素。输出与输入按位置一一对应、不重排。前置条件失败抛 <see cref="GeoException"/>：<c>E-GEO-PARAM</c>（tol ∉ [0, 10^7]）、<c>E-GEO-DOMAIN</c>（越域）、
    /// <c>E-GEO-INPUT</c>（顶点数不足、相邻重复、非规范形式，含约束几何；以及全层检查发现的违反）。
    /// </summary>
    public static SimplifyResult Simplify(
        IReadOnlyList<SimplifyElement> elements,
        long tolerance,
        SimplifyConstraints? constraints = null,
        CancellationToken cancellationToken = default) =>
        Simplify(elements, tolerance, constraints, null, cancellationToken);

    internal static SimplifyResult Simplify(
        IReadOnlyList<SimplifyElement> elements,
        long tolerance,
        SimplifyConstraints? constraints,
        SimplifyHooks? hooks,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(elements);
        cancellationToken.ThrowIfCancellationRequested();
        if (tolerance < 0 || tolerance > ToleranceMath.MaxTolerance)
        {
            throw new GeoException(GeoErrorCode.Parameter, StrTree.Inv($"tolerance {tolerance} nm outside [0, 10^7]"));
        }

        if (GeoBackendSelection.IsLibrary && constraints is null && hooks is null)
        {
            // 库直调后端：照原版逐元素 Douglas–Peucker，不要求规范输入、不保拓扑。
            return DouglasPeucker.Simplify(elements, tolerance);
        }

        var layer = new Layer(elements, constraints ?? new SimplifyConstraints(null, null));
        layer.Validate();

        int m = elements.Count;
        var outputs = new Point2[m][];
        var status = new SimplifyStatus[m];
        if (tolerance == 0)
        {
            // tol = 0 为恒等变换（规范输入中非受保护顶点都不共线，VW-D 也不会删点）。
            for (int e = 0; e < m; e++)
            {
                outputs[e] = (Point2[])elements[e].Vertices.Clone();
            }

            return new SimplifyResult(outputs, status, 0, 0);
        }

        StrTree points = layer.BuildPointTree(cancellationToken);
        int guardOnly = 0;
        for (int e = 0; e < m; e++)
        {
            outputs[e] = SimplifyOne(layer, points, e, tolerance, hooks, ref guardOnly, cancellationToken);
            status[e] = outputs[e].Length == elements[e].Vertices.Length ? SimplifyStatus.Unchanged : SimplifyStatus.Simplified;
        }

        if (hooks?.TamperBeforeCheck is { } tamper)
        {
            for (int e = 0; e < m; e++)
            {
                Point2[] t = tamper(e, outputs[e]);
                if (!ReferenceEquals(t, outputs[e]))
                {
                    outputs[e] = t;
                    status[e] = SimplifyStatus.Simplified;
                }
            }
        }

        int rounds = layer.CheckAndRestore(outputs, status, cancellationToken);
        return new SimplifyResult(outputs, status, rounds, guardOnly);
    }

    // ---- 单元素 VW-D ----

    private static Point2[] SimplifyOne(Layer layer, StrTree points, int e, long tol, SimplifyHooks? hooks, ref int guardOnly, CancellationToken ct)
    {
        Point2[] v = layer.Vertices(e);
        bool closed = layer.IsClosed(e);
        bool[] prot = layer.Protected(e);
        bool[] keep = layer.Kept(e); // 接触保护 ∪ 折线端点 ∪ 调用方钉住：不入候选堆
        int n = v.Length;
        int minCount = closed ? 3 : 2;
        if (n <= minCount)
        {
            return (Point2[])v.Clone();
        }

        var prev = new int[n];
        var next = new int[n];
        var alive = new bool[n];
        for (int i = 0; i < n; i++)
        {
            prev[i] = i == 0 ? (closed ? n - 1 : -1) : i - 1;
            next[i] = i == n - 1 ? (closed ? 0 : -1) : i + 1;
            alive[i] = true;
        }

        var heap = new VertexHeap(n, v);
        for (int i = 0; i < n; i++)
        {
            if (!keep[i] && prev[i] >= 0 && next[i] >= 0)
            {
                heap.Set(i, AreaKey(v[prev[i]], v[i], v[next[i]]));
            }
        }

        Int128 area = closed ? Predicates.SignedArea2(v) : Int128.Zero;
        int count = n;
        int pops = 0;
        int globalBase = layer.GlobalBase(e);
        bool checkOwn = hooks is null || !hooks.DisableOwnVertexCheck;
        bool guardOn = hooks is null || !hooks.DisableOrientationGuard;
        while (heap.Count > 0 && count > minCount)
        {
            if (++pops % CancelInterval == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            int c = heap.PopMin();
            int u = prev[c];
            int w = next[c];

            // (a) 距离：u 与 w 之间的全部原始顶点到 uw 的距离 ≤ tol（逐段双侧界的判据）。
            bool ok = true;
            for (int i = u + 1 == n ? 0 : u + 1; i != w; i = i + 1 == n ? 0 : i + 1)
            {
                if (!ToleranceMath.WithinTolerance(v[i], v[u], v[w], tol))
                {
                    ok = false;
                    break;
                }
            }

            // (b) 其他所有者恰有一条原始边 uw（两端都是接触点）时，删除 v 会使新边与它重合。O(log n) 查表。
            if (ok && prot[u] && prot[w] && layer.HasForeignEdge(e, v[u], v[w]))
            {
                ok = false;
            }

            // (b) 闭三角形 uvw 内不含其他存活顶点与其他所有者的原始顶点。
            if (ok)
            {
                ok = TriangleIsEmpty(points, layer, e, globalBase, alive, v, u, c, w, checkOwn);
            }

            Int128 newArea = area;
            if (ok && closed)
            {
                Int128 tri = Cross(v[u], v[c], v[w]);
                newArea = area - tri;
                bool guardOk = newArea != Int128.Zero && (newArea > Int128.Zero) == (area > Int128.Zero);
                if (!guardOk)
                {
                    guardOnly++;
                    ok = !guardOn;
                }
            }

            if (!ok)
            {
                continue; // 阻塞：u 或 w 变化时重新入堆
            }

            alive[c] = false;
            next[u] = w;
            prev[w] = u;
            area = newArea;
            count--;
            if (!keep[u] && prev[u] >= 0)
            {
                heap.Set(u, AreaKey(v[prev[u]], v[u], v[w]));
            }

            if (!keep[w] && next[w] >= 0)
            {
                heap.Set(w, AreaKey(v[u], v[w], v[next[w]]));
            }
        }

        var result = new Point2[count];
        int start = 0;
        if (closed)
        {
            // 起点取剩余顶点中字典序最小者（输入规范，原起点未删时即原起点）。
            start = -1;
            for (int i = 0; i < n; i++)
            {
                if (alive[i] && (start < 0 || v[i] < v[start]))
                {
                    start = i;
                }
            }
        }

        int k = 0;
        int cur = start;
        do
        {
            result[k++] = v[cur];
            cur = next[cur];
        }
        while (cur >= 0 && cur != start);

        Debug.Assert(k == count, "linked list and count disagree");
        return result;
    }

    private static bool TriangleIsEmpty(StrTree points, Layer layer, int e, int globalBase, bool[] alive, Point2[] v, int u, int c, int w, bool checkOwn)
    {
        Point2 pu = v[u], pc = v[c], pw = v[w];
        long minX = Math.Min(pu.X, Math.Min(pc.X, pw.X));
        long minY = Math.Min(pu.Y, Math.Min(pc.Y, pw.Y));
        long maxX = Math.Max(pu.X, Math.Max(pc.X, pw.X));
        long maxY = Math.Max(pu.Y, Math.Max(pc.Y, pw.Y));
        var visitor = new TriangleVisitor
        {
            U = pu,
            V = pc,
            W = pw,
            Orientation = Predicates.Orient(pu, pc, pw),
            OwnBase = globalBase,
            OwnCount = v.Length,
            Alive = alive,
            IndexU = u,
            IndexV = c,
            IndexW = w,
            CheckOwn = checkOwn,
        };
        return points.VisitBox(minX, minY, maxX, maxY, ref visitor);
    }

    private struct TriangleVisitor : StrTree.IItemVisitor
    {
        public Point2 U, V, W;
        public int Orientation;
        public int OwnBase, OwnCount;
        public bool[] Alive;
        public int IndexU, IndexV, IndexW;
        public bool CheckOwn;

        public bool Visit(in StrTree.Item item)
        {
            Point2 p = item.A;
            int local = item.Id - OwnBase;
            if (local >= 0 && local < OwnCount)
            {
                if (!CheckOwn || !Alive[local] || local == IndexU || local == IndexV || local == IndexW)
                {
                    return true;
                }
            }
            else if (p == U || p == W)
            {
                return true; // 接触点的另一侧（与 u 或 w 坐标相同）
            }

            return !InClosedTriangle(p, U, V, W, Orientation);
        }
    }

    internal static bool InClosedTriangle(Point2 p, Point2 u, Point2 v, Point2 w, int orientation)
    {
        if (orientation == 0)
        {
            return SpatialMath.PointOnSegment(p, u, w) || SpatialMath.PointOnSegment(p, u, v) || SpatialMath.PointOnSegment(p, v, w);
        }

        int s1 = Predicates.Orient(u, v, p) * orientation;
        int s2 = Predicates.Orient(v, w, p) * orientation;
        int s3 = Predicates.Orient(w, u, p) * orientation;
        return s1 >= 0 && s2 >= 0 && s3 >= 0;
    }

    // 二倍有向面积 cross(v − u, w − u)。
    private static Int128 Cross(Point2 u, Point2 v, Point2 w) =>
        Math.BigMul(v.X - u.X, w.Y - u.Y) - Math.BigMul(v.Y - u.Y, w.X - u.X);

    private static UInt128 AreaKey(Point2 u, Point2 v, Point2 w)
    {
        Int128 c = Cross(u, v, w);
        return (UInt128)(c < Int128.Zero ? -c : c);
    }

    // ---- 索引最小堆，键 (面积, X, Y) ----

    private sealed class VertexHeap
    {
        private readonly int[] _heap;
        private readonly int[] _pos;
        private readonly UInt128[] _key;
        private readonly Point2[] _v;

        public VertexHeap(int n, Point2[] v)
        {
            _heap = new int[n];
            _pos = new int[n];
            _key = new UInt128[n];
            _v = v;
            Array.Fill(_pos, -1);
        }

        public int Count { get; private set; }

        /// <summary>插入或更新键。</summary>
        public void Set(int i, UInt128 key)
        {
            _key[i] = key;
            int p = _pos[i];
            if (p < 0)
            {
                p = Count++;
                _heap[p] = i;
                _pos[i] = p;
                Up(p);
            }
            else
            {
                Up(p);
                Down(_pos[i]);
            }
        }

        public int PopMin()
        {
            int top = _heap[0];
            _pos[top] = -1;
            Count--;
            if (Count > 0)
            {
                int last = _heap[Count];
                _heap[0] = last;
                _pos[last] = 0;
                Down(0);
            }

            return top;
        }

        private bool Less(int a, int b)
        {
            UInt128 ka = _key[a], kb = _key[b];
            if (ka != kb)
            {
                return ka < kb;
            }

            return _v[a] < _v[b]; // 平局按坐标字典序
        }

        private void Up(int p)
        {
            int x = _heap[p];
            while (p > 0)
            {
                int q = (p - 1) >> 1;
                int y = _heap[q];
                if (!Less(x, y))
                {
                    break;
                }

                _heap[p] = y;
                _pos[y] = p;
                p = q;
            }

            _heap[p] = x;
            _pos[x] = p;
        }

        private void Down(int p)
        {
            int x = _heap[p];
            while (true)
            {
                int c = (2 * p) + 1;
                if (c >= Count)
                {
                    break;
                }

                if (c + 1 < Count && Less(_heap[c + 1], _heap[c]))
                {
                    c++;
                }

                int y = _heap[c];
                if (!Less(y, x))
                {
                    break;
                }

                _heap[p] = y;
                _pos[y] = p;
                p = c;
            }

            _heap[p] = x;
            _pos[x] = p;
        }
    }

    // ---- 层：所有者、受保护顶点、全层检查 ----

    private sealed class Layer
    {
        private readonly IReadOnlyList<SimplifyElement> _elements;
        private readonly List<Point2[]> _verts = [];
        private readonly List<bool> _closed = [];
        private readonly int[] _globalBase;
        private readonly int[][] _pins;
        private bool[][] _protected = [];
        private Point2[] _contacts = [];
        private int[] _inputSign = [];

        public Layer(IReadOnlyList<SimplifyElement> elements, SimplifyConstraints constraints)
        {
            _elements = elements;
            foreach (SimplifyElement el in elements)
            {
                ArgumentNullException.ThrowIfNull(el.Vertices);
                _verts.Add(el.Vertices);
                _closed.Add(el.IsClosed);
            }

            foreach (Point2[] r in constraints.Rings)
            {
                ArgumentNullException.ThrowIfNull(r);
                _verts.Add(r);
                _closed.Add(true);
            }

            foreach (Point2[] p in constraints.Polylines)
            {
                ArgumentNullException.ThrowIfNull(p);
                _verts.Add(p);
                _closed.Add(false);
            }

            // 钉住下标在入口复制一次：校验与使用读同一份副本，调用方之后改动原数组不影响本次调用。
            _pins = new int[elements.Count][];
            for (int e = 0; e < elements.Count; e++)
            {
                _pins[e] = elements[e].Pinned.IsEmpty ? [] : elements[e].Pinned.ToArray();
            }

            _globalBase = new int[_verts.Count + 1];
            for (int o = 0; o < _verts.Count; o++)
            {
                _globalBase[o + 1] = _globalBase[o] + _verts[o].Length;
            }
        }

        public int ElementCount => _elements.Count;

        public int OwnerCount => _verts.Count;

        public Point2[] Vertices(int owner) => _verts[owner];

        public bool IsClosed(int owner) => _closed[owner];

        public bool[] Protected(int owner) => _protected[owner];

        /// <summary>不入候选堆的顶点：接触保护与折线端点，加上调用方钉住的顶点（钉住不参与任何拓扑判断，只在此处生效）。</summary>
        public bool[] Kept(int owner)
        {
            int[] pins = _pins[owner];
            if (pins.Length == 0)
            {
                return _protected[owner];
            }

            bool[] keep = (bool[])_protected[owner].Clone();
            foreach (int i in pins)
            {
                keep[i] = true;
            }

            return keep;
        }

        // 钉住下标在 [0, 顶点数) 内且互不相同，否则 E-GEO-INPUT。
        private void ValidatePins()
        {
            for (int e = 0; e < ElementCount; e++)
            {
                if (_pins[e].Length == 0)
                {
                    continue;
                }

                int n = _verts[e].Length;
                int[] sorted = (int[])_pins[e].Clone();
                IntSort.Sort(sorted);
                for (int k = 0; k < sorted.Length; k++)
                {
                    if (sorted[k] < 0 || sorted[k] >= n)
                    {
                        throw new GeoException(GeoErrorCode.Input, StrTree.Inv($"element {e}: pinned index {sorted[k]} outside [0, {n})"));
                    }

                    if (k > 0 && sorted[k] == sorted[k - 1])
                    {
                        throw new GeoException(GeoErrorCode.Input, StrTree.Inv($"element {e}: pinned index {sorted[k]} repeated"));
                    }
                }
            }
        }

        public int GlobalBase(int owner) => _globalBase[owner];

        public bool IsElement(int owner) => owner < _elements.Count;

        public void Validate()
        {
            for (int o = 0; o < OwnerCount; o++)
            {
                Point2[] v = _verts[o];
                string what = IsElement(o) ? "element" : "constraint";
                int min = _closed[o] ? 3 : 2;
                if (v.Length < min)
                {
                    throw new GeoException(GeoErrorCode.Input, StrTree.Inv($"{what} {o} has {v.Length} vertices (< {min})"));
                }

                for (int i = 0; i < v.Length; i++)
                {
                    if (!CoordinateDomain.Contains(v[i]))
                    {
                        throw new GeoException(GeoErrorCode.Domain, StrTree.Inv($"{what} {o} vertex {i} ({v[i].X}, {v[i].Y}) outside |x|,|y| < 2^31"));
                    }

                    int j = i + 1 == v.Length ? (_closed[o] ? 0 : -1) : i + 1;
                    if (j >= 0 && v[i] == v[j])
                    {
                        throw new GeoException(GeoErrorCode.Input, StrTree.Inv($"{what} {o} has repeated vertex {i} ({v[i].X}, {v[i].Y})"));
                    }
                }
            }

            ValidatePins();
            ComputeProtected();
            _inputSign = new int[OwnerCount];
            for (int o = 0; o < OwnerCount; o++)
            {
                Point2[] v = _verts[o];
                if (_closed[o])
                {
                    int sign = Predicates.Orientation(v);
                    _inputSign[o] = sign;
                    if (sign == 0 || !Canonical.IsCanonicalRing(v, sign > 0 ? RingRole.Outer : RingRole.Hole, _contacts))
                    {
                        throw new GeoException(GeoErrorCode.Input, StrTree.Inv($"ring {o} is not in canonical form (S-GEO-001 3.5.5)"));
                    }
                }
                else
                {
                    for (int i = 1; i + 1 < v.Length; i++)
                    {
                        if (!_protected[o][i] && IsRedundant(v[i - 1], v[i], v[i + 1]))
                        {
                            throw new GeoException(GeoErrorCode.Input, StrTree.Inv($"polyline {o} vertex {i} is a collinear redundant point"));
                        }
                    }
                }
            }
        }

        private static bool IsRedundant(Point2 u, Point2 v, Point2 w) =>
            Predicates.Orient(u, v, w) == 0 && u != w
            && Predicates.CompareAlongLine(u, w, u, v) < 0 && Predicates.CompareAlongLine(u, w, v, w) < 0;

        // 受保护顶点：同坐标出现在两个所有者中（接触点），以及折线两端（3.2.5）。
        private void ComputeProtected()
        {
            int total = _globalBase[OwnerCount];
            var entries = new VertexRef[total];
            for (int o = 0; o < OwnerCount; o++)
            {
                Point2[] v = _verts[o];
                for (int i = 0; i < v.Length; i++)
                {
                    entries[_globalBase[o] + i] = new VertexRef(v[i], o, i);
                }
            }

            StableSort.Sort(entries.AsSpan(), VertexRefComparer.Instance);
            _protected = new bool[OwnerCount][];
            for (int o = 0; o < OwnerCount; o++)
            {
                _protected[o] = new bool[_verts[o].Length];
                if (!_closed[o])
                {
                    _protected[o][0] = true;
                    _protected[o][^1] = true;
                }
            }

            var contacts = new List<Point2>();
            int s = 0;
            while (s < total)
            {
                int t = s + 1;
                bool multi = false;
                while (t < total && entries[t].P == entries[s].P)
                {
                    multi |= entries[t].Owner != entries[s].Owner;
                    t++;
                }

                if (multi)
                {
                    contacts.Add(entries[s].P);
                    for (int k = s; k < t; k++)
                    {
                        _protected[entries[k].Owner][entries[k].Index] = true;
                    }
                }

                s = t;
            }

            _contacts = [.. contacts];
        }

        private EdgeRef[] _edges = [];

        /// <summary>是否存在 owner 以外的所有者，其原始边的两端恰为 {a, b}。</summary>
        public bool HasForeignEdge(int owner, Point2 a, Point2 b)
        {
            if (b < a)
            {
                (a, b) = (b, a);
            }

            int lo = 0, hi = _edges.Length;
            while (lo < hi)
            {
                int mid = (lo + hi) >>> 1;
                EdgeRef m = _edges[mid];
                int c = m.A != a ? m.A.CompareTo(a) : m.B.CompareTo(b);
                if (c < 0)
                {
                    lo = mid + 1;
                }
                else
                {
                    hi = mid;
                }
            }

            for (int i = lo; i < _edges.Length && _edges[i].A == a && _edges[i].B == b; i++)
            {
                if (_edges[i].Owner != owner)
                {
                    return true;
                }
            }

            return false;
        }

        private void BuildEdgeTable()
        {
            var edges = new List<EdgeRef>();
            for (int o = 0; o < OwnerCount; o++)
            {
                Point2[] v = _verts[o];
                int cnt = _closed[o] ? v.Length : v.Length - 1;
                for (int i = 0; i < cnt; i++)
                {
                    Point2 a = v[i], b = v[i + 1 == v.Length ? 0 : i + 1];
                    edges.Add(b < a ? new EdgeRef(b, a, o) : new EdgeRef(a, b, o));
                }
            }

            EdgeRef[] arr = [.. edges];
            StableSort.Sort(arr.AsSpan(), EdgeRefComparer.Instance);
            _edges = arr;
        }

        public StrTree BuildPointTree(CancellationToken ct)
        {
            BuildEdgeTable();
            int total = _globalBase[OwnerCount];
            var items = new SpatialItem[total];
            for (int o = 0; o < OwnerCount; o++)
            {
                Point2[] v = _verts[o];
                for (int i = 0; i < v.Length; i++)
                {
                    items[_globalBase[o] + i] = SpatialItem.OfPoint(_globalBase[o] + i, v[i]);
                }
            }

            return StrTree.Build(items, ct);
        }

        // ---- 全层检查与恢复 ----

        public int CheckAndRestore(Point2[][] outputs, SimplifyStatus[] status, CancellationToken ct)
        {
            int m = ElementCount;
            int rounds = 0;
            var changed = new bool[m];
            for (int e = 0; e < m; e++)
            {
                changed[e] = status[e] == SimplifyStatus.Simplified;
            }

            List<int>[]? inputAnc = null;
            var participants = new SortedSet<int>();
            while (true)
            {
                rounds++;
                ct.ThrowIfCancellationRequested();
                participants.Clear();
                FindEdgeConflicts(outputs, changed, participants);
                FindOrientationConflicts(outputs, changed, participants);
                if (participants.Count == 0)
                {
                    inputAnc ??= ComputeAncestors(null, null);
                    FindContainmentConflicts(outputs, changed, inputAnc, participants);
                }

                if (participants.Count == 0)
                {
                    return rounds;
                }

                foreach (int e in participants)
                {
                    if (!changed[e])
                    {
                        continue; // 已是输入原样
                    }

                    outputs[e] = (Point2[])_verts[e].Clone();
                    status[e] = SimplifyStatus.Restored;
                    changed[e] = false;
                }
            }
        }

        private Point2[] Current(Point2[][] outputs, int owner) => IsElement(owner) ? outputs[owner] : _verts[owner];

        // 每个冲突：若没有参与方处于"已改变"状态，则为前置条件失败；否则把已改变的参与方加入恢复集合。
        private void AddConflict(bool[] changed, SortedSet<int> participants, int ownerA, int ownerB, string what)
        {
            bool aChanged = ownerA >= 0 && IsElement(ownerA) && changed[ownerA];
            bool bChanged = ownerB >= 0 && IsElement(ownerB) && changed[ownerB];
            if (!aChanged && !bChanged)
            {
                throw new GeoException(GeoErrorCode.Input, StrTree.Inv($"input violates S-GEO-005 3.1.1: {what} between owner {ownerA} and owner {ownerB}"));
            }

            if (ownerA >= 0 && IsElement(ownerA))
            {
                participants.Add(ownerA);
            }

            if (ownerB >= 0 && IsElement(ownerB))
            {
                participants.Add(ownerB);
            }
        }

        // (i) 相交与新增接触。
        private void FindEdgeConflicts(Point2[][] outputs, bool[] changed, SortedSet<int> participants)
        {
            var edgeOwner = new List<int>();
            var edgeIndex = new List<int>();
            var items = new List<SpatialItem>();
            for (int o = 0; o < OwnerCount; o++)
            {
                Point2[] v = Current(outputs, o);
                int edges = _closed[o] ? v.Length : v.Length - 1;
                for (int i = 0; i < edges; i++)
                {
                    items.Add(SpatialItem.OfSegment(items.Count, v[i], v[i + 1 == v.Length ? 0 : i + 1]));
                    edgeOwner.Add(o);
                    edgeIndex.Add(i);
                }
            }

            StrTree tree = StrTree.Build(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(items));
            var candidates = new List<int>();
            for (int e = 0; e < items.Count; e++)
            {
                int oe = edgeOwner[e];
                if (!IsElement(oe))
                {
                    continue; // 约束几何之间不检查
                }

                SpatialItem se = items[e];
                tree.QueryCandidatesForSegment(se.A, se.B, candidates);
                foreach (int f in candidates)
                {
                    int of = edgeOwner[f];
                    if (f == e || (IsElement(of) && f < e))
                    {
                        continue;
                    }

                    SpatialItem sf = items[f];
                    SegmentRelation rel = Predicates.ClassifySegments(se.A, se.B, sf.A, sf.B);
                    if (rel == SegmentRelation.Disjoint)
                    {
                        continue;
                    }

                    if (oe == of)
                    {
                        int count = _closed[oe] ? Current(outputs, oe).Length : Current(outputs, oe).Length - 1;
                        int d = Math.Abs(edgeIndex[e] - edgeIndex[f]);
                        bool adjacent = d == 1 || (_closed[oe] && d == count - 1);
                        if (adjacent && rel == SegmentRelation.Touch)
                        {
                            continue;
                        }

                        AddConflict(changed, participants, oe, -1, "self intersection");
                        continue;
                    }

                    bool sharedEndpoint = se.A == sf.A || se.A == sf.B || se.B == sf.A || se.B == sf.B;
                    if (rel == SegmentRelation.Touch && sharedEndpoint)
                    {
                        continue; // 输入中已有的共享顶点
                    }

                    AddConflict(changed, participants, oe, IsElement(of) ? of : -1, "crossing or new contact");
                }
            }
        }

        // (ii) 方向与顶点数。
        private void FindOrientationConflicts(Point2[][] outputs, bool[] changed, SortedSet<int> participants)
        {
            for (int e = 0; e < ElementCount; e++)
            {
                if (!_closed[e] || !changed[e])
                {
                    continue;
                }

                Point2[] v = outputs[e];
                if (v.Length < 3 || Predicates.Orientation(v) != _inputSign[e])
                {
                    AddConflict(changed, participants, e, -1, "orientation change");
                }
            }
        }

        // (iii) 包含：A 相对每个闭合环 R 的内外关系。
        private void FindContainmentConflicts(Point2[][] outputs, bool[] changed, List<int>[] inputAnc, SortedSet<int> participants)
        {
            var boundary = new List<(int A, int R)>();
            List<int>[] outAnc = ComputeAncestors(outputs, changed, boundary);
            foreach ((int a, int r) in boundary)
            {
                AddConflict(changed, participants, IsElement(a) ? a : -1, IsElement(r) ? r : -1, "new contact");
            }

            for (int a = 0; a < OwnerCount; a++)
            {
                List<int> x = inputAnc[a], y = outAnc[a];
                int i = 0, j = 0;
                while (i < x.Count || j < y.Count)
                {
                    int r;
                    if (j >= y.Count || (i < x.Count && x[i] < y[j]))
                    {
                        r = x[i++];
                    }
                    else if (i >= x.Count || y[j] < x[i])
                    {
                        r = y[j++];
                    }
                    else
                    {
                        i++;
                        j++;
                        continue;
                    }

                    AddConflict(changed, participants, IsElement(a) ? a : -1, IsElement(r) ? r : -1, "containment change");
                }
            }
        }

        // 每个所有者 A 的祖先环集合（升序）；outputs 为 null 时取输入。
        // 输出中测试点落在某个已改变的环上（新增接触，(i) 正常应已拦下）时，把 (A, R) 记入 boundary。
        private List<int>[] ComputeAncestors(Point2[][]? outputs, bool[]? changed, List<(int A, int R)>? boundary = null)
        {
            var ringItems = new List<SpatialItem>();
            for (int o = 0; o < OwnerCount; o++)
            {
                if (_closed[o])
                {
                    BoundingBox2 b = BoundingBox2.Of(_verts[o]);
                    ringItems.Add(SpatialItem.OfBox(o, b.Min, b.Max));
                }
            }

            // 输出环的顶点是输入顶点的子集，包围盒不大于输入环的包围盒，所以候选用输入包围盒即完备。
            StrTree rings = StrTree.Build(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(ringItems));
            var result = new List<int>[OwnerCount];
            var candidates = new List<int>();
            for (int a = 0; a < OwnerCount; a++)
            {
                result[a] = [];
                Point2[] va = outputs is null ? _verts[a] : Current(outputs, a);
                (Point2 test, bool doubled) = TestPoint(va, a);
                Point2 qmin = doubled ? new Point2(test.X >> 1, test.Y >> 1) : test;
                Point2 qmax = doubled ? new Point2((test.X + 1) >> 1, (test.Y + 1) >> 1) : test;
                rings.QueryCandidates(qmin, qmax, candidates);
                foreach (int r in candidates)
                {
                    if (r == a)
                    {
                        continue;
                    }

                    Point2[] vr = outputs is null ? _verts[r] : Current(outputs, r);
                    Containment c = doubled ? PointInDoubledRing(test, vr) : Predicates.PointInRing(test, vr, FillRule.NonZero);
                    if (c == Containment.Inside)
                    {
                        result[a].Add(r);
                    }
                    else if (c == Containment.OnBoundary && boundary is not null)
                    {
                        boundary.Add((a, r));
                    }
                }

                // QueryCandidates 已按序号升序，result[a] 因而升序。
            }

            return result;
        }

        // 测试点：非接触顶点中字典序最小者；全为接触点时取（字典序最小顶点，其后继）的中点，用二倍坐标表示。
        private (Point2 Point, bool Doubled) TestPoint(Point2[] v, int owner)
        {
            bool found = false;
            Point2 best = default;
            for (int i = 0; i < v.Length; i++)
            {
                if (Array.BinarySearch(_contacts, v[i]) < 0 && (!found || v[i] < best))
                {
                    best = v[i];
                    found = true;
                }
            }

            if (found)
            {
                return (best, false);
            }

            int s = 0;
            for (int i = 1; i < v.Length; i++)
            {
                if (v[i] < v[s])
                {
                    s = i;
                }
            }

            Point2 a = v[s];
            Point2 b = v[s + 1 == v.Length ? (_closed[owner] ? 0 : s - 1) : s + 1];
            return (new Point2(a.X + b.X, a.Y + b.Y), true);
        }

        private static Containment PointInDoubledRing(Point2 doubled, Point2[] ring)
        {
            var d = new Point2[ring.Length];
            for (int i = 0; i < ring.Length; i++)
            {
                d[i] = new Point2(ring[i].X * 2, ring[i].Y * 2);
            }

            return Predicates.PointInRing(doubled, d, FillRule.NonZero);
        }
    }

    private readonly record struct VertexRef(Point2 P, int Owner, int Index);

    private readonly record struct EdgeRef(Point2 A, Point2 B, int Owner);

    private sealed class EdgeRefComparer : IComparer<EdgeRef>
    {
        public static readonly EdgeRefComparer Instance = new();

        public int Compare(EdgeRef x, EdgeRef y)
        {
            int c = x.A.CompareTo(y.A);
            if (c != 0)
            {
                return c;
            }

            c = x.B.CompareTo(y.B);
            return c != 0 ? c : x.Owner.CompareTo(y.Owner);
        }
    }

    private sealed class VertexRefComparer : IComparer<VertexRef>
    {
        public static readonly VertexRefComparer Instance = new();

        public int Compare(VertexRef a, VertexRef b)
        {
            int c = a.P.CompareTo(b.P);
            if (c != 0)
            {
                return c;
            }

            c = a.Owner.CompareTo(b.Owner);
            return c != 0 ? c : a.Index.CompareTo(b.Index);
        }
    }
}
