using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.Geo.Spatial;

/// <summary>
/// STR 批量加载的静态 R 树（Leutenegger, Lopez &amp; Edgington 1997）。
/// 构建后只读，可被多个线程并发查询。集合类查询结果按序号升序，最近邻按（距离，序号）升序，与提交次序、树形无关。
/// </summary>
public sealed partial class StrTree
{
    public const int Fanout = 16;

    private const int StackCapacity = 256;

    private readonly Item[] _items;
    private readonly Node[] _nodes;
    private readonly int _leafCount;
    private readonly int _root;
    private readonly bool _hasSegments;

    private StrTree(Item[] items, Node[] nodes, int leafCount, bool hasSegments)
    {
        _items = items;
        _nodes = nodes;
        _leafCount = leafCount;
        _root = nodes.Length - 1;
        _hasSegments = hasSegments;
    }

    /// <summary>对象数。</summary>
    public int Count => _items.Length;

    /// <summary>节点数（诊断与内存估算用）。</summary>
    public int NodeCount => _nodes.Length;

    internal ReadOnlySpan<Item> Items => _items;

    internal ReadOnlySpan<Node> Nodes => _nodes;

    internal int LeafCount => _leafCount;

    internal int Root => _root;

    /// <summary>
    /// 构建索引。前置条件：坐标在允许域内（<c>E-GEO-DOMAIN</c>）；序号非负且唯一、盒 min ≤ max（<c>E-GEO-INPUT</c>）。
    /// 查询：几何越域报 <c>E-GEO-DOMAIN</c>；min &gt; max、k &lt; 1、r &lt; 0 报 <c>E-GEO-PARAM</c>。
    /// </summary>
    public static StrTree Build(ReadOnlySpan<SpatialItem> source, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        int n = source.Length;
        var items = new Item[n];
        bool hasSegments = false;
        for (int i = 0; i < n; i++)
        {
            SpatialItem s = source[i];
            if (s.Id < 0)
            {
                throw new GeoException(GeoErrorCode.Input, Inv($"object {i} has negative id {s.Id}"));
            }

            if (!CoordinateDomain.Contains(s.A) || !CoordinateDomain.Contains(s.B))
            {
                throw new GeoException(GeoErrorCode.Domain, Inv($"object id {s.Id} outside |x|,|y| < 2^31"));
            }

            SpatialKind kind = s.Kind;
            if (kind == SpatialKind.Box && (s.A.X > s.B.X || s.A.Y > s.B.Y))
            {
                throw new GeoException(GeoErrorCode.Input, Inv($"box id {s.Id} has min > max"));
            }

            if (kind == SpatialKind.Segment && s.A == s.B)
            {
                kind = SpatialKind.Point; // 两端点相同按点处理
            }

            if (kind is not (SpatialKind.Point or SpatialKind.Segment or SpatialKind.Box))
            {
                throw new GeoException(GeoErrorCode.Input, Inv($"object id {s.Id} has unknown kind"));
            }

            hasSegments |= kind == SpatialKind.Segment;
            Point2 b = kind == SpatialKind.Point ? s.A : s.B;
            items[i] = new Item((int)s.A.X, (int)s.A.Y, (int)b.X, (int)b.Y, s.Id, kind);
        }

        CheckUniqueIds(items);
        if (n == 0)
        {
            return new StrTree(items, [], 0, false);
        }

        // 叶层：对象按 STR 排序（键含序号，为全序）。
        var keys = new Keyed[n];
        for (int i = 0; i < n; i++)
        {
            ref readonly Item it = ref items[i];
            keys[i] = new Keyed((long)it.MinX + it.MaxX, (long)it.MinY + it.MaxY, it.Id, i);
        }

        List<int> chunkStarts = StrOrder(keys);
        var sortedItems = new Item[n];
        for (int i = 0; i < n; i++)
        {
            sortedItems[i] = items[keys[i].Index];
        }

        var nodes = new List<Node>(n / (Fanout - 1) + 4);
        for (int c = 0; c < chunkStarts.Count; c++)
        {
            int start = chunkStarts[c];
            int end = c + 1 < chunkStarts.Count ? chunkStarts[c + 1] : n;
            nodes.Add(NodeOverItems(sortedItems, start, end - start));
        }

        int leafCount = nodes.Count;
        cancellationToken.ThrowIfCancellationRequested();

        // 上层：对本层节点重复 STR；节点的平局键为它在本层中的序号（对象集合的确定函数）。
        int levelStart = 0;
        int levelCount = leafCount;
        while (levelCount > 1)
        {
            var levelKeys = new Keyed[levelCount];
            for (int i = 0; i < levelCount; i++)
            {
                Node nd = nodes[levelStart + i];
                levelKeys[i] = new Keyed((long)nd.MinX + nd.MaxX, (long)nd.MinY + nd.MaxY, i, i);
            }

            List<int> starts = StrOrder(levelKeys);
            var permuted = new Node[levelCount];
            for (int i = 0; i < levelCount; i++)
            {
                permuted[i] = nodes[levelStart + levelKeys[i].Index];
            }

            for (int i = 0; i < levelCount; i++)
            {
                nodes[levelStart + i] = permuted[i];
            }

            int nextStart = nodes.Count;
            for (int c = 0; c < starts.Count; c++)
            {
                int start = starts[c];
                int end = c + 1 < starts.Count ? starts[c + 1] : levelCount;
                nodes.Add(NodeOverNodes(nodes, levelStart + start, end - start));
            }

            levelStart = nextStart;
            levelCount = nodes.Count - nextStart;
            cancellationToken.ThrowIfCancellationRequested();
        }

        return new StrTree(sortedItems, [.. nodes], leafCount, hasSegments);
    }

    // ---- 集合类查询 ----

    /// <summary>几何与闭盒 [min, max] 有公共点的对象，序号升序。</summary>
    public void QueryBox(Point2 min, Point2 max, List<int> results)
    {
        ArgumentNullException.ThrowIfNull(results);
        CheckBox(min, max);
        results.Clear();
        var v = new BoxExactVisitor(min, max, results, stopAtFirst: false);
        VisitBox(min.X, min.Y, max.X, max.Y, ref v);
        IntSort.Sort(CollectionsMarshal.AsSpan(results));
    }

    /// <summary>几何与闭线段 ab 有公共点的对象，序号升序。</summary>
    public void QuerySegment(Point2 a, Point2 b, List<int> results)
    {
        ArgumentNullException.ThrowIfNull(results);
        CheckPoint(a);
        CheckPoint(b);
        results.Clear();
        var v = new SegmentExactVisitor(a, b, results, stopAtFirst: false);
        VisitBox(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.X, b.X), Math.Max(a.Y, b.Y), ref v);
        IntSort.Sort(CollectionsMarshal.AsSpan(results));
    }

    /// <summary>包围盒与闭盒 [min, max] 相交的对象，序号升序（候选查询）。</summary>
    public void QueryCandidates(Point2 min, Point2 max, List<int> results)
    {
        ArgumentNullException.ThrowIfNull(results);
        CheckBox(min, max);
        results.Clear();
        var v = new CandidateVisitor(results, stopAtFirst: false);
        VisitBox(min.X, min.Y, max.X, max.Y, ref v);
        IntSort.Sort(CollectionsMarshal.AsSpan(results));
    }

    /// <summary>包围盒与线段 ab 的包围盒相交的对象，序号升序。</summary>
    public void QueryCandidatesForSegment(Point2 a, Point2 b, List<int> results) =>
        QueryCandidates(new Point2(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y)), new Point2(Math.Max(a.X, b.X), Math.Max(a.Y, b.Y)), results);

    /// <summary>存在性：<see cref="QueryBox"/> 的结果是否非空（首个命中即返回）。</summary>
    public bool AnyBox(Point2 min, Point2 max)
    {
        CheckBox(min, max);
        var v = new BoxExactVisitor(min, max, null, stopAtFirst: true);
        VisitBox(min.X, min.Y, max.X, max.Y, ref v);
        return v.Found;
    }

    /// <summary>存在性：<see cref="QuerySegment"/> 的结果是否非空。</summary>
    public bool AnySegment(Point2 a, Point2 b)
    {
        CheckPoint(a);
        CheckPoint(b);
        var v = new SegmentExactVisitor(a, b, null, stopAtFirst: true);
        VisitBox(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.X, b.X), Math.Max(a.Y, b.Y), ref v);
        return v.Found;
    }

    /// <summary>存在性：<see cref="QueryCandidates"/> 的结果是否非空。</summary>
    public bool AnyCandidates(Point2 min, Point2 max)
    {
        CheckBox(min, max);
        var v = new CandidateVisitor(null, stopAtFirst: true);
        VisitBox(min.X, min.Y, max.X, max.Y, ref v);
        return v.Found;
    }

    // ---- 最近邻 ----

    /// <summary>到 q 的距离最小的 k 个对象，按（距离，序号）升序写入结果（无距离上限、无排除集）；距离全部精确比较。</summary>
    public void Nearest(Point2 q, int k, List<int> results) => Nearest(q, k, results, default);

    /// <summary>同上，排除 <paramref name="excluded"/> 中的对象：排除集为按序号索引的位图，序号 i 被排除当且仅当 i &lt; 64·Length 且第 i 位为 1。</summary>
    public void Nearest(Point2 q, int k, List<int> results, ReadOnlySpan<ulong> excluded)
    {
        ArgumentNullException.ThrowIfNull(results);
        CheckNearest(q, k, 0);
        results.Clear();
        NearestCore(q, k, -1, excluded, results);
    }

    /// <summary>
    /// 不在排除集中、到 q 的距离 ≤ r 的对象中按（距离，序号）取最小的 k 个。r 为整数 nm，
    /// r &lt; 0 报 <c>E-GEO-PARAM</c>。排除集口径同 <see cref="Nearest(Point2, int, List{int}, ReadOnlySpan{ulong})"/>。
    /// </summary>
    public void NearestWithin(Point2 q, int k, long maxDistance, List<int> results, ReadOnlySpan<ulong> excluded = default)
    {
        ArgumentNullException.ThrowIfNull(results);
        CheckNearest(q, k, maxDistance);
        results.Clear();
        NearestCore(q, k, maxDistance, excluded, results);
    }

    /// <summary>存在性：<see cref="Nearest(Point2, int, List{int}, ReadOnlySpan{ulong})"/> 的结果是否非空。</summary>
    public bool AnyNearest(Point2 q, ReadOnlySpan<ulong> excluded = default)
    {
        CheckNearest(q, 1, 0);
        return NearestCore(q, 1, -1, excluded, null) > 0;
    }

    /// <summary>存在性：<see cref="NearestWithin"/> 的结果是否非空。</summary>
    public bool AnyNearestWithin(Point2 q, long maxDistance, ReadOnlySpan<ulong> excluded = default)
    {
        CheckNearest(q, 1, maxDistance);
        return NearestCore(q, 1, maxDistance, excluded, null) > 0;
    }

    // r < 0：无上限（内部约定；公开 API 不接受负的 r）。
    private int NearestCore(Point2 q, int k, long r, ReadOnlySpan<ulong> excluded, List<int>? results)
    {
        if (_items.Length == 0)
        {
            return 0;
        }

        if (_hasSegments)
        {
            return NearestCoreWide(q, k, r, excluded, results);
        }

        UInt128 r2 = r < 0 ? UInt128.MaxValue : SpatialMath.RadiusSquared(r);

        HeapEntry[] heap = ArrayPool<HeapEntry>.Shared.Rent(64);
        int size = 0;
        int found = 0;

        // 剪枝界：已入堆对象中第 k 小的 d²（k ≤ 16 时维护）。d² 大于该界的条目不可能进入前 k 名；
        // 等于界的保留（同距离按序号决定），所以结果不变。
        Span<UInt128> best = stackalloc UInt128[16];
        int bestCount = 0;
        bool track = k <= best.Length;
        UInt128 bound = r2;
        try
        {
            Node root = _nodes[_root];
            Push(ref heap, ref size, new HeapEntry(SpatialMath.BoxDistanceSquared(q.X, q.Y, root.MinX, root.MinY, root.MaxX, root.MaxY), 0, _root));
            while (size > 0 && found < k)
            {
                HeapEntry top = Pop(heap, ref size);
                if (top.D2 > r2)
                {
                    break; // 其余元素的下界都不小于它
                }

                if (top.IsItem != 0)
                {
                    results?.Add(top.Ref);
                    found++;
                    continue;
                }

                Node nd = _nodes[top.Ref];
                if (top.Ref < _leafCount)
                {
                    for (int i = nd.First; i < nd.First + nd.Count; i++)
                    {
                        ref readonly Item it = ref _items[i];
                        if (IsExcluded(excluded, it.Id))
                        {
                            continue;
                        }

                        UInt128 d2 = it.Kind == SpatialKind.Point
                            ? SpatialMath.DistanceSquared(q.X, q.Y, it.Ax, it.Ay)
                            : SpatialMath.BoxDistanceSquared(q.X, q.Y, it.Ax, it.Ay, it.Bx, it.By);
                        if (d2 <= bound)
                        {
                            Push(ref heap, ref size, new HeapEntry(d2, 1, it.Id));
                            if (track)
                            {
                                int j = Math.Min(bestCount, k - 1);
                                if (bestCount < k)
                                {
                                    bestCount++;
                                }

                                while (j > 0 && best[j - 1] > d2)
                                {
                                    best[j] = best[j - 1];
                                    j--;
                                }

                                best[j] = d2;
                                if (bestCount == k)
                                {
                                    bound = best[k - 1];
                                }
                            }
                        }
                    }
                }
                else
                {
                    for (int c = nd.First; c < nd.First + nd.Count; c++)
                    {
                        Node child = _nodes[c];
                        UInt128 d2 = SpatialMath.BoxDistanceSquared(q.X, q.Y, child.MinX, child.MinY, child.MaxX, child.MaxY);
                        if (d2 <= bound)
                        {
                            Push(ref heap, ref size, new HeapEntry(d2, 0, c));
                        }
                    }
                }
            }
        }
        finally
        {
            ArrayPool<HeapEntry>.Shared.Return(heap);
        }

        return found;
    }

    internal static bool IsExcluded(ReadOnlySpan<ulong> excluded, int id)
    {
        int word = id >> 6;
        return word < excluded.Length && ((excluded[word] >> (id & 63)) & 1UL) != 0;
    }

    // ---- 内部遍历 ----

    /// <summary>
    /// 访问包围盒与给定盒相交的全部对象（不排序、不分配）。访问次序不得进入任何输出，
    /// 调用方只做与次序无关的聚合。返回 false 表示访问器提前终止。
    /// </summary>
    /// <remarks>遍历栈先写后读，不需要 stackalloc 的清零（每次查询 1 KB；S5 平滑每次运行查询上百万次）。</remarks>
    [System.Runtime.CompilerServices.SkipLocalsInit]
    internal bool VisitBox<TVisitor>(long minX, long minY, long maxX, long maxY, ref TVisitor visitor)
        where TVisitor : struct, IItemVisitor
    {
        if (_items.Length == 0)
        {
            return true;
        }

        Span<int> stack = stackalloc int[StackCapacity];
        int sp = 0;
        stack[sp++] = _root;
        while (sp > 0)
        {
            int idx = stack[--sp];
            ref readonly Node nd = ref _nodes[idx];
            if (!SpatialMath.BoxesOverlap(nd.MinX, nd.MinY, nd.MaxX, nd.MaxY, minX, minY, maxX, maxY))
            {
                continue;
            }

            if (idx < _leafCount)
            {
                int end = nd.First + nd.Count;
                for (int i = nd.First; i < end; i++)
                {
                    ref readonly Item it = ref _items[i];
                    if (SpatialMath.BoxesOverlap(it.MinX, it.MinY, it.MaxX, it.MaxY, minX, minY, maxX, maxY) && !visitor.Visit(in it))
                    {
                        return false;
                    }
                }
            }
            else
            {
                int end = nd.First + nd.Count;
                for (int c = nd.First; c < end; c++)
                {
                    stack[sp++] = c;
                }
            }
        }

        return true;
    }

    internal interface IItemVisitor
    {
        /// <summary>返回 false 终止遍历。</summary>
        public bool Visit(in Item item);
    }

    /// <summary>对象记录（24 B）：几何与序号。点 A = B；盒 A = min，B = max。</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal readonly struct Item(int ax, int ay, int bx, int by, int id, SpatialKind kind)
    {
        public readonly int Ax = ax;
        public readonly int Ay = ay;
        public readonly int Bx = bx;
        public readonly int By = by;
        public readonly int Id = id;
        public readonly SpatialKind Kind = kind;

        public int MinX => Kind == SpatialKind.Segment ? Math.Min(Ax, Bx) : Ax;

        public int MinY => Kind == SpatialKind.Segment ? Math.Min(Ay, By) : Ay;

        public int MaxX => Kind == SpatialKind.Segment ? Math.Max(Ax, Bx) : Bx;

        public int MaxY => Kind == SpatialKind.Segment ? Math.Max(Ay, By) : By;

        public Point2 A => new(Ax, Ay);

        public Point2 B => new(Bx, By);
    }

    /// <summary>节点记录（24 B）：包围盒与子区间。叶节点指对象区间，内部节点指子节点区间。</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal readonly struct Node(int minX, int minY, int maxX, int maxY, int first, int count)
    {
        public readonly int MinX = minX;
        public readonly int MinY = minY;
        public readonly int MaxX = maxX;
        public readonly int MaxY = maxY;
        public readonly int First = first;
        public readonly int Count = count;
    }

    // ---- 构建辅助 ----

    private readonly record struct Keyed(long Cx, long Cy, int Tie, int Index);

    private sealed class XFirst : IComparer<Keyed>
    {
        public static readonly XFirst Instance = new();

        public int Compare(Keyed a, Keyed b)
        {
            int c = a.Cx.CompareTo(b.Cx);
            if (c != 0)
            {
                return c;
            }

            c = a.Cy.CompareTo(b.Cy);
            return c != 0 ? c : a.Tie.CompareTo(b.Tie);
        }
    }

    private sealed class YFirst : IComparer<Keyed>
    {
        public static readonly YFirst Instance = new();

        public int Compare(Keyed a, Keyed b)
        {
            int c = a.Cy.CompareTo(b.Cy);
            if (c != 0)
            {
                return c;
            }

            c = a.Cx.CompareTo(b.Cx);
            return c != 0 ? c : a.Tie.CompareTo(b.Tie);
        }
    }

    // 就地按 STR 排序 keys，返回每个分组（节点）的起点。
    private static List<int> StrOrder(Keyed[] keys)
    {
        int n = keys.Length;
        StableSort.Sort(keys.AsSpan(), XFirst.Instance);
        int leaves = (n + Fanout - 1) / Fanout;
        ulong s = IntegerSqrt.FloorSqrt((UInt128)(ulong)leaves);
        if (s * s < (ulong)leaves)
        {
            s++;
        }

        int sliceSize = (int)s * Fanout;
        var starts = new List<int>(leaves + (int)s);
        for (int start = 0; start < n; start += sliceSize)
        {
            int len = Math.Min(sliceSize, n - start);
            StableSort.Sort(keys.AsSpan(start, len), YFirst.Instance);
            for (int c = start; c < start + len; c += Fanout)
            {
                starts.Add(c);
            }
        }

        return starts;
    }

    private static Node NodeOverItems(Item[] items, int first, int count)
    {
        int minX = int.MaxValue, minY = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue;
        for (int i = first; i < first + count; i++)
        {
            ref readonly Item it = ref items[i];
            minX = Math.Min(minX, it.MinX);
            minY = Math.Min(minY, it.MinY);
            maxX = Math.Max(maxX, it.MaxX);
            maxY = Math.Max(maxY, it.MaxY);
        }

        return new Node(minX, minY, maxX, maxY, first, count);
    }

    private static Node NodeOverNodes(List<Node> nodes, int first, int count)
    {
        int minX = int.MaxValue, minY = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue;
        for (int i = first; i < first + count; i++)
        {
            Node nd = nodes[i];
            minX = Math.Min(minX, nd.MinX);
            minY = Math.Min(minY, nd.MinY);
            maxX = Math.Max(maxX, nd.MaxX);
            maxY = Math.Max(maxY, nd.MaxY);
        }

        return new Node(minX, minY, maxX, maxY, first, count);
    }

    private static void CheckUniqueIds(Item[] items)
    {
        if (items.Length < 2)
        {
            return;
        }

        int[] ids = new int[items.Length];
        for (int i = 0; i < items.Length; i++)
        {
            ids[i] = items[i].Id;
        }

        IntSort.Sort(ids);
        for (int i = 1; i < ids.Length; i++)
        {
            if (ids[i] == ids[i - 1])
            {
                throw new GeoException(GeoErrorCode.Input, Inv($"duplicate object id {ids[i]}"));
            }
        }
    }

    // ---- 参数检查 ----

    private static void CheckPoint(Point2 p)
    {
        if (!CoordinateDomain.Contains(p))
        {
            throw new GeoException(GeoErrorCode.Domain, Inv($"query point ({p.X}, {p.Y}) outside |x|,|y| < 2^31"));
        }
    }

    private static void CheckBox(Point2 min, Point2 max)
    {
        CheckPoint(min);
        CheckPoint(max);
        if (min.X > max.X || min.Y > max.Y)
        {
            throw new GeoException(GeoErrorCode.Parameter, Inv($"query box min ({min.X}, {min.Y}) > max ({max.X}, {max.Y})"));
        }
    }

    private static void CheckNearest(Point2 q, int k, long maxDistance)
    {
        CheckPoint(q);
        if (k < 1)
        {
            throw new GeoException(GeoErrorCode.Parameter, Inv($"nearest: k = {k} < 1"));
        }

        if (maxDistance < 0)
        {
            throw new GeoException(GeoErrorCode.Parameter, Inv($"nearest: r = {maxDistance} < 0"));
        }

    }

    internal static string Inv(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);

    // ---- 堆（最近邻） ----

    // 键：(D2, IsItem, Ref)。同 D2 时节点（0）先于对象（1）出堆，对象之间按序号。
    private readonly record struct HeapEntry(UInt128 D2, int IsItem, int Ref)
    {
        public bool Less(in HeapEntry o) =>
            D2 != o.D2 ? D2 < o.D2 : IsItem != o.IsItem ? IsItem < o.IsItem : Ref < o.Ref;
    }

    private static void Push(ref HeapEntry[] heap, ref int size, HeapEntry e)
    {
        if (size == heap.Length)
        {
            HeapEntry[] bigger = ArrayPool<HeapEntry>.Shared.Rent(heap.Length * 2);
            heap.AsSpan(0, size).CopyTo(bigger);
            ArrayPool<HeapEntry>.Shared.Return(heap);
            heap = bigger;
        }

        int i = size++;
        while (i > 0)
        {
            int p = (i - 1) >> 1;
            if (!e.Less(in heap[p]))
            {
                break;
            }

            heap[i] = heap[p];
            i = p;
        }

        heap[i] = e;
    }

    private static HeapEntry Pop(HeapEntry[] heap, ref int size)
    {
        HeapEntry top = heap[0];
        HeapEntry last = heap[--size];
        int i = 0;
        while (true)
        {
            int c = (2 * i) + 1;
            if (c >= size)
            {
                break;
            }

            if (c + 1 < size && heap[c + 1].Less(in heap[c]))
            {
                c++;
            }

            if (!heap[c].Less(in last))
            {
                break;
            }

            heap[i] = heap[c];
            i = c;
        }

        if (size > 0)
        {
            heap[i] = last;
        }

        return top;
    }

    // ---- 访问器 ----

    private struct BoxExactVisitor(Point2 min, Point2 max, List<int>? results, bool stopAtFirst) : IItemVisitor
    {
        public bool Found;

        public bool Visit(in Item it)
        {
            bool hit = it.Kind switch
            {
                SpatialKind.Point => SpatialMath.PointInBox(it.A, min, max),
                SpatialKind.Box => true, // 包围盒相交已由遍历判定
                _ => SpatialMath.SegmentIntersectsBox(it.A, it.B, min, max),
            };
            if (!hit)
            {
                return true;
            }

            Found = true;
            results?.Add(it.Id);
            return !stopAtFirst;
        }
    }

    private struct SegmentExactVisitor(Point2 a, Point2 b, List<int>? results, bool stopAtFirst) : IItemVisitor
    {
        public bool Found;

        public bool Visit(in Item it)
        {
            bool hit = it.Kind switch
            {
                SpatialKind.Point => SpatialMath.PointOnSegment(it.A, a, b),
                SpatialKind.Box => SpatialMath.SegmentIntersectsBox(a, b, it.A, it.B),
                _ => SpatialMath.SegmentsIntersect(it.A, it.B, a, b),
            };
            if (!hit)
            {
                return true;
            }

            Found = true;
            results?.Add(it.Id);
            return !stopAtFirst;
        }
    }

    private struct CandidateVisitor(List<int>? results, bool stopAtFirst) : IItemVisitor
    {
        public bool Found;

        public bool Visit(in Item it)
        {
            Found = true;
            results?.Add(it.Id);
            return !stopAtFirst;
        }
    }
}
