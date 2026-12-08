using System;
using System.Collections.Generic;
using System.Globalization;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Paths;
using SlicerNet.Core.Slicing;
using SlicerNet.Core.ToolChange;

namespace SlicerNet.Core.Pipeline.PathConflict;

internal enum OwnerKind : byte
{
    Object = 0,
    Tower = 1,
    Skirt = 2,
}

internal readonly record struct PathOwner(OwnerKind Kind, int Object, int Index) : IComparable<PathOwner>
{
    public static PathOwner Of(ObjectRef o) => new(OwnerKind.Object, o.ObjectIndex.Value, o.Instance.Value);

    public static PathOwner Tower(int id) => new(OwnerKind.Tower, -1, id);

    public static PathOwner Skirt { get; } = new(OwnerKind.Skirt, -1, -1);

    public int CompareTo(PathOwner other)
    {
        int c = Kind.CompareTo(other.Kind);
        if (c != 0)
        {
            return c;
        }

        c = Object.CompareTo(other.Object);
        return c != 0 ? c : Index.CompareTo(other.Index);
    }
}

/// <summary>
/// 索引中的一条挤出路径：归属、是否支撑类、路径本身（线宽、层厚、角色），以及写出后的折线 <see cref="Points"/> / <see cref="Closed"/>
/// （<see cref="GCode.WriteGrid.Written"/>：量化到写出精度、去掉写出器不写的零长段）。P7c 的占位与 W-1 的比对都只用写出后的折线。
/// </summary>
internal readonly record struct IndexedPath(PathOwner Owner, bool Support, ExtrusionPath Path, Point2[] Points, bool Closed)
{
    /// <summary>不量化（直接取路径点；只供判定式的单元测试）。</summary>
    public IndexedPath(PathOwner owner, bool support, ExtrusionPath path)
        : this(owner, support, path, path.Points.ToArray(), path.Closed)
    {
    }
}

/// <summary>索引中的一段（路径的相邻两点）：所属路径在 <see cref="LayerPathIndex.Paths"/> 中的下标与起止点（任务坐标 nm）。</summary>
internal readonly record struct IndexedSegment(int Path, Point2 A, Point2 B);

/// <summary>
/// 索引中的一段圆弧（W-1 用）：起止点为写出量化后的点（<see cref="GCode.WriteGrid.Quantize"/>），圆心为原值（任务坐标 nm），
/// <see cref="Ccw"/> 为按 <see cref="Start"/> → <see cref="End"/> 走时的方向。每段圆弧按两个走向各登记一次（写出器可反向打印路径）。
/// </summary>
internal readonly record struct IndexedArc(int Path, Point2 Start, Point2 End, Point2 Center, bool Ccw);

/// <summary>
/// 一个输出层的全部挤出路径：P7c 与 P8 的 W-1 共用这一份构造函数，各自从同一份 P7t 输出构造，不共享数据。
/// 来源：该层 <see cref="LayerToolpaths"/> 与塔中带路径的挤出项。归属：物体片段 → 该实例；全局片段中 Skirt → 裙边；塔项 → 该塔；
/// 全局片段中其余角色没有归属，构造即抛内部错误（"unowned extrusion path"，fail-closed）。段索引按 <see cref="CellNm"/>（2 mm）格网登记包围盒。
/// 坐标为任务（内部）坐标；写出器对路径点只做任务平移 <c>TaskTranslation.ToBed</c>（W-1 的不变量）。
/// </summary>
internal sealed class LayerPathIndex
{
    internal const long CellNm = 2_000_000;

    private readonly List<IndexedPath> _paths = [];
    private readonly List<IndexedSegment> _segments = [];
    private readonly Dictionary<Point2, List<IndexedArc>> _arcsByEnd = [];
    private readonly Dictionary<(long X, long Y), List<int>> _cells = [];
    private bool _cellsBuilt;
    private Dictionary<(long X, long Y), List<int>>? _starts;

    /// <summary>起点散列的格距（4 µm）：远大于 W-1 的 ε，查 3 × 3 邻格即覆盖起点 ε 邻域。</summary>
    private const long StartCellNm = 4_000;

    private readonly TaskTranslation _translation;

    private LayerPathIndex(int outputLayer, long zNm, TaskTranslation translation)
    {
        OutputLayer = outputLayer;
        ZNm = zNm;
        _translation = translation;
    }

    public int OutputLayer { get; }

    /// <summary>该输出层层顶（打印坐标 nm）。</summary>
    public long ZNm { get; }

    public IReadOnlyList<IndexedPath> Paths => _paths;

    public IReadOnlyList<IndexedSegment> Segments => _segments;

    /// <summary>量化终点为 <paramref name="end"/> 的圆弧（两个走向都登记；W-1 用）。没有时为空。</summary>
    public IReadOnlyList<IndexedArc> ArcsEndingAt(Point2 end) => _arcsByEnd.TryGetValue(end, out List<IndexedArc>? list) ? list : [];

    /// <summary>终点各轴离 <paramref name="end"/> 不超过 <paramref name="toleranceNm"/> 的圆弧（头偏移不在写出格上时用，逐条比对）。</summary>
    public IEnumerable<IndexedArc> ArcsEndingNear(Point2 end, long toleranceNm)
    {
        foreach (KeyValuePair<Point2, List<IndexedArc>> kv in _arcsByEnd)
        {
            if (Math.Abs(kv.Key.X - end.X) <= toleranceNm && Math.Abs(kv.Key.Y - end.Y) <= toleranceNm)
            {
                foreach (IndexedArc arc in kv.Value)
                {
                    yield return arc;
                }
            }
        }
    }

    /// <summary>
    /// 构造。<paramref name="towerLayers"/> 为该输出层的塔层（每座塔至多一层；塔序号 = <see cref="TowerPlan.Id"/>）。
    /// 全局片段中非 Skirt 的挤出路径抛 <see cref="InvalidOperationException"/>（内部错误 70）。
    /// </summary>
    public static LayerPathIndex Build(LayerToolpaths layer, IReadOnlyList<(int TowerId, TowerLayer Layer)> towerLayers, TaskTranslation translation)
    {
        ArgumentNullException.ThrowIfNull(layer);
        ArgumentNullException.ThrowIfNull(towerLayers);
        var index = new LayerPathIndex(layer.OutputLayer, layer.ZNm, translation);
        foreach (ToolBlock block in layer.Blocks)
        {
            foreach (PathSegment seg in block.Segments)
            {
                foreach (ExtrusionPath p in seg.Paths)
                {
                    PathOwner owner;
                    // 物体 brim 片段（Owner 为空、Attribution 为实例）归属其实例。
                    if (seg.Attribution is ObjectRef o)
                    {
                        owner = PathOwner.Of(o);
                    }
                    else if (p.Role == ExtrusionRole.Skirt)
                    {
                        owner = PathOwner.Skirt;
                    }
                    else
                    {
                        throw new InvalidOperationException(
                            "unowned extrusion path: role " + p.Role + " in a global segment on output layer " + layer.OutputLayer.ToString(System.Globalization.CultureInfo.InvariantCulture)
                            + " has no owner (D-CHK-001 5.1; only skirt and object brim paths may be outside object labels)");
                    }

                    index.Add(owner, p);
                }
            }
        }

        foreach ((int towerId, TowerLayer tl) in towerLayers)
        {
            if (tl.OutputLayer != layer.OutputLayer)
            {
                throw new InvalidOperationException("tower layer does not belong to this output layer");
            }

            PathOwner owner = PathOwner.Tower(towerId);
            foreach (TowerBand band in tl.Bands)
            {
                index.AddItems(owner, band.Unload);
                index.AddItems(owner, band.Wipe);
                index.AddItems(owner, band.PostUnloadFill);
                index.AddItems(owner, band.PostWipeFill);
            }

            index.AddItems(owner, tl.SparseGrid);
            index.AddItems(owner, tl.Walls);
            index.AddItems(owner, tl.Brim);
        }

        return index;
    }

    /// <summary>
    /// W-1 用：并入本层可能打的裙边圈（归属裙边）。裙边由写出器按 P7t 计划直接打、不在 P7 路径中，不并入则开裙边即被判"挤出不在输入路径上"。
    /// 合并模式只在打裙边的层并入第 0 组；逐物体模式只并入 <paramref name="perObjectGroups"/>。<c>single_loop_draft_shield</c> 时第 0 层之后只并入最内一圈，
    /// 第 0 层另并入各组为物体另备的最外圈（起点不同）。<paramref name="sequentialMerged"/>：逐件写出时第一个实例在本层打共用裙边，同样并入第 0 组。
    /// </summary>
    public LayerPathIndex WithSkirt(SkirtPlan? skirt, long heightNm, IReadOnlyList<int>? perObjectGroups, bool sequentialMerged = false)
    {
        if (skirt is null)
        {
            return this;
        }

        IReadOnlyList<int> groups = skirt.PerObject ? perObjectGroups ?? [] : skirt.PrintsOn(OutputLayer) || sequentialMerged ? [0] : [];
        bool first = OutputLayer == 0;
        foreach (int gi in groups)
        {
            SkirtGroup g = skirt.Groups[gi];
            ReadOnlySpan<Point2[]> loops = g.Loops;
            for (int i = !first && skirt.SingleLoopAfterFirst ? loops.Length - 1 : 0; i < loops.Length; i++)
            {
                Add(PathOwner.Skirt, new ExtrusionPath(loops[i], true, skirt.LineWidthNm, heightNm, ExtrusionRole.Skirt, first, default, null));
            }

            if (first)
            {
                foreach (Point2[] ring in g.FirstLoops.Values)
                {
                    Add(PathOwner.Skirt, new ExtrusionPath(ring, true, skirt.LineWidthNm, heightNm, ExtrusionRole.Skirt, first, default, null));
                }
            }
        }

        return this;
    }

    /// <summary>W-1 用：并入写出器记下的本层分道塔挤出段（归属塔 0；分道塔由写出器生成、不在 P7t 塔计划中）。</summary>
    public LayerPathIndex WithLanePaths(IReadOnlyList<ExtrusionPath>? paths)
    {
        foreach (ExtrusionPath p in paths ?? [])
        {
            Add(PathOwner.Tower(0), p);
        }

        return this;
    }

    /// <summary>
    /// 逐物体裙边的调度（W-1 用）：按写出器的同一判据（<see cref="GCode.GcodeWriter.DueSkirtGroup(SkirtPlan, ValueTuple{int, int, long}[], ObjectRef, int)"/>）
    /// 逐层逐段走一遍访问，求每个输出层该打的组号。同一层内一组至多打一次、判据与访问先后无关，所以按块的存储顺序走即可。非逐物体模式为 null。
    /// </summary>
    public static List<int>[]? PerObjectSkirtSchedule(SkirtPlan? skirt, IReadOnlyList<LayerToolpaths> layers)
    {
        ArgumentNullException.ThrowIfNull(layers);
        if (skirt is not { PerObject: true })
        {
            return null;
        }

        var done = new (int Count, int LastLayer, long LastZNm)[skirt.Groups.Length];
        var result = new List<int>[layers.Count];
        for (int j = 0; j < layers.Count; j++)
        {
            result[j] = [];
            foreach (ToolBlock block in layers[j].Blocks)
            {
                foreach (PathSegment seg in block.Segments)
                {
                    if (seg.Paths.Length > 0 && seg.Attribution is ObjectRef o && GCode.GcodeWriter.DueSkirtGroup(skirt, done, o, j) is int g and >= 0)
                    {
                        done[g] = (done[g].Count + 1, j, 0);
                        result[j].Add(g);
                    }
                }
            }
        }

        return result;
    }

    public static List<(int TowerId, TowerLayer Layer)> TowerLayersOf(ReadOnlySpan<TowerPlan> towers, int outputLayer)
    {
        var list = new List<(int, TowerLayer)>();
        foreach (TowerPlan t in towers)
        {
            foreach (TowerLayer l in t.Layers)
            {
                if (l.OutputLayer == outputLayer)
                {
                    list.Add((t.Id, l));
                }
            }
        }

        return list;
    }

    internal static bool IsSupport(ExtrusionRole role) => role is ExtrusionRole.Support or ExtrusionRole.SupportInterface or ExtrusionRole.SupportTransition;

    private void AddItems(PathOwner owner, ReadOnlySpan<TowerItem> items)
    {
        foreach (TowerItem item in items)
        {
            if (item.Kind == TowerItemKind.Extrude && item.Path is ExtrusionPath p)
            {
                Add(owner, p);
                if (item.ExactPath is { Arcs: { Count: > 0 } } exact && !ReferenceEquals(exact, p))
                {
                    AddTowerArcs(p, exact);
                }
            }
        }
    }

    private void Add(PathOwner owner, ExtrusionPath p)
    {
        // 退化判据逐路径无条件检查：不依赖该层是否有第二个归属、包围盒是否相交；P7c 与 W-1 都以"全部路径 δ > d"为前提。
        long delta = PathConflictStage.Delta(p);
        if (delta <= PathConflictStage.DNm)
        {
            throw new InvalidOperationException(
                "occupancy degenerate: half spacing " + delta.ToString(CultureInfo.InvariantCulture) + " nm <= d for a path of width " + p.WidthNm.ToString(CultureInfo.InvariantCulture)
                + " nm and height " + p.HeightNm.ToString(CultureInfo.InvariantCulture) + " nm (D-CHK-001 5.2, N-2)");
        }

        if (!GCode.WriteGrid.Written(p, _translation, out Point2[] pts, out bool closed))
        {
            return;
        }

        int pi = _paths.Count;
        _paths.Add(new IndexedPath(owner, IsSupport(p.Role), p, pts, closed));
        int n = pts.Length + (closed ? 1 : 0);
        for (int i = 1; i < n; i++)
        {
            _segments.Add(new IndexedSegment(pi, pts[i - 1], pts[i % pts.Length]));
        }

        // 圆弧段：写出器对圆弧链写一条 G2 / G3，W-1 按圆弧登记核对（P7c 的占位仍按折线，不在此改）。
        if (p.Arcs is { Count: > 0 } arcs)
        {
            foreach (Geo.Arcs.ArcSegment arc in arcs.Ordered)
            {
                Point2 qs = GCode.WriteGrid.Quantize(arc.StartPoint, _translation);
                Point2 qe = GCode.WriteGrid.Quantize(arc.EndPoint, _translation);
                bool ccw = arc.Direction == Geo.Arcs.ArcDirection.Ccw;
                AddArc(new IndexedArc(pi, qs, qe, arc.Center, ccw));
                AddArc(new IndexedArc(pi, qe, qs, arc.Center, !ccw));
            }
        }
    }

    /// <summary>
    /// 吸附后的塔墙路径 <paramref name="p"/> 的圆弧：圆弧表在精确路径 <paramref name="exact"/> 上（同下标），
    /// 写出器写到吸附后的终点、I J 取精确圆心 − 精确起点，所以按吸附后的起止点登记，圆心 = 吸附起点 + (圆心 − 精确起点)。
    /// 吸附后整条路径不写出时（<see cref="Add"/> 未登记路径）不登记。
    /// </summary>
    private void AddTowerArcs(ExtrusionPath p, ExtrusionPath exact)
    {
        if (_paths.Count == 0 || !ReferenceEquals(_paths[^1].Path, p))
        {
            return;
        }

        int pi = _paths.Count - 1;
        ReadOnlySpan<Point2> ePts = exact.Points;
        ReadOnlySpan<Point2> sPts = p.Points;
        int n = ePts.Length + (exact.Closed ? 1 : 0);
        for (int i = 1; i < n && ePts.Length == sPts.Length; i++)
        {
            if (!exact.Arcs!.TryMatch(ePts, exact.Closed, i - 1, out Geo.Arcs.ArcSegment arc, out int end))
            {
                continue;
            }

            Point2 s0 = sPts[i - 1];
            Point2 qs = GCode.WriteGrid.Quantize(s0, _translation);
            Point2 qe = GCode.WriteGrid.Quantize(sPts[end % sPts.Length], _translation);
            var c = new Point2(s0.X + (arc.Center.X - arc.StartPoint.X), s0.Y + (arc.Center.Y - arc.StartPoint.Y));
            bool ccw = arc.Direction == Geo.Arcs.ArcDirection.Ccw;
            AddArc(new IndexedArc(pi, qs, qe, c, ccw));
            AddArc(new IndexedArc(pi, qe, qs, c, !ccw));
            i = end;
        }
    }

    private void AddArc(IndexedArc arc)
    {
        if (!_arcsByEnd.TryGetValue(arc.End, out List<IndexedArc>? list))
        {
            list = [];
            _arcsByEnd[arc.End] = list;
        }

        list.Add(arc);
    }

    /// <summary>格表在第一次 <see cref="Near"/> 时才建（P7c 只读路径表，不查格）。索引只在一个单元或写出器的一个线程内使用。</summary>
    private void EnsureCells()
    {
        if (_cellsBuilt)
        {
            return;
        }

        for (int si = 0; si < _segments.Count; si++)
        {
            IndexedSegment seg = _segments[si];
            foreach ((long cx, long cy) in CellsCrossed(seg.A, seg.B))
            {
                if (!_cells.TryGetValue((cx, cy), out List<int>? list))
                {
                    list = [];
                    _cells.Add((cx, cy), list);
                }

                list.Add(si);
            }
        }

        _cellsBuilt = true;
    }

    /// <summary>
    /// 起点离 <paramref name="p"/> 不超过 <paramref name="marginNm"/>（须小于 4 µm）的段的候选（可能含远些的段，可能重复；调用方逐个精确判断）。
    /// 写出器按路径点的次序逐段写出，写出段的起点通常就是某条输入段的起点（避免为每层建格表）。表在第一次调用时建。
    /// </summary>
    public IEnumerable<int> StartingNear(Point2 p, long marginNm)
    {
        if (marginNm < 0 || marginNm >= StartCellNm)
        {
            throw new ArgumentOutOfRangeException(nameof(marginNm), "margin must be within [0, start cell size)");
        }

        if (_starts is null)
        {
            _starts = [];
            for (int si = 0; si < _segments.Count; si++)
            {
                (long, long) key = (FloorDivBy(_segments[si].A.X, StartCellNm), FloorDivBy(_segments[si].A.Y, StartCellNm));
                if (!_starts.TryGetValue(key, out List<int>? list))
                {
                    list = [];
                    _starts.Add(key, list);
                }

                list.Add(si);
            }
        }

        long cx = FloorDivBy(p.X, StartCellNm), cy = FloorDivBy(p.Y, StartCellNm);
        for (long x = cx - 1; x <= cx + 1; x++)
        {
            for (long y = cy - 1; y <= cy + 1; y++)
            {
                if (_starts.TryGetValue((x, y), out List<int>? list))
                {
                    foreach (int si in list)
                    {
                        yield return si;
                    }
                }
            }
        }
    }

    private static long FloorDivBy(long v, long d) => v >= 0 ? v / d : -((-v + d - 1) / d);

    /// <summary>
    /// 可能到点 <paramref name="p"/> 的距离不超过 <paramref name="marginNm"/> 的段（去重、升序）：点外扩 margin 的方框所落各格中登记的段。
    /// 段按其实际穿过的格登记（<see cref="CellsCrossed"/>，偏多不偏少），所以结果是超集。margin 须小于格距。
    /// </summary>
    public List<int> Near(Point2 p, long marginNm)
    {
        if (marginNm < 0 || marginNm >= CellNm)
        {
            throw new ArgumentOutOfRangeException(nameof(marginNm), "margin must be within [0, cell size)");
        }

        EnsureCells();
        var set = new SortedSet<int>();
        long x0 = FloorDiv(p.X - marginNm), x1 = FloorDiv(p.X + marginNm);
        long y0 = FloorDiv(p.Y - marginNm), y1 = FloorDiv(p.Y + marginNm);
        for (long x = x0; x <= x1; x++)
        {
            for (long y = y0; y <= y1; y++)
            {
                if (_cells.TryGetValue((x, y), out List<int>? list))
                {
                    set.UnionWith(list);
                }
            }
        }

        return [.. set];
    }

    /// <summary>
    /// 段 (a, b) 穿过的格（含端点所在格；只沿边或顶点接触的格也计入，偏多不偏少）：逐列求段在该列 x 范围内的 y 范围（精确整数运算，向外取整），
    /// 列内覆盖的格全部计入。
    /// </summary>
    internal static IEnumerable<(long X, long Y)> CellsCrossed(Point2 a, Point2 b)
    {
        if (a.X > b.X)
        {
            (a, b) = (b, a);
        }

        long cx0 = FloorDiv(a.X), cx1 = FloorDiv(b.X);
        for (long cx = cx0; cx <= cx1; cx++)
        {
            // 本列与段的 x 交集 [xl, xr]，求段在其两端的 y（有理数），向外取整到格。
            long xl = Math.Max(a.X, cx * CellNm), xr = Math.Min(b.X, ((cx + 1) * CellNm) - 1);
            (long yLo, long yHi) = YRange(a, b, xl, xr);
            for (long cy = FloorDiv(yLo); cy <= FloorDiv(yHi); cy++)
            {
                yield return (cx, cy);
            }
        }
    }

    // 段在 x ∈ [xl, xr] 上的 y 范围（向外取整为整数 nm）。竖直段（a.X == b.X）取全长。
    private static (long Lo, long Hi) YRange(Point2 a, Point2 b, long xl, long xr)
    {
        if (a.X == b.X)
        {
            return (Math.Min(a.Y, b.Y), Math.Max(a.Y, b.Y));
        }

        Int128 dx = (Int128)b.X - a.X, dy = (Int128)b.Y - a.Y;
        Int128 nl = ((Int128)a.Y * dx) + (((Int128)xl - a.X) * dy);
        Int128 nr = ((Int128)a.Y * dx) + (((Int128)xr - a.X) * dy);
        long yl0 = (long)FloorDivBig(nl, dx), yl1 = (long)CeilDivBig(nl, dx);
        long yr0 = (long)FloorDivBig(nr, dx), yr1 = (long)CeilDivBig(nr, dx);
        return (Math.Min(Math.Min(yl0, yr0), Math.Min(yl1, yr1)), Math.Max(Math.Max(yl0, yr0), Math.Max(yl1, yr1)));
    }

    private static Int128 FloorDivBig(Int128 n, Int128 d)
    {
        Int128 q = Int128.DivRem(n, d).Quotient;
        return (n % d != 0 && ((n < 0) != (d < 0))) ? q - 1 : q;
    }

    private static Int128 CeilDivBig(Int128 n, Int128 d) => -FloorDivBig(-n, d);

    private static long FloorDiv(long v) => v >= 0 ? v / CellNm : -((-v + CellNm - 1) / CellNm);
}
