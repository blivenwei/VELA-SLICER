using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Numerics;
using SlicerNet.Core.Paths;
using SlicerNet.Core.Pipeline.Warnings;
using SlicerNet.Core.Slicing;
using SlicerNet.Core.ToolChange;
using SlicerNet.Core.Walls;

namespace SlicerNet.Core.Pipeline.PathConflict;

/// <summary>
/// P7c 写出前路径冲突检查：P7t 之后、P8 之前，按输出层并行检查不同归属的挤出路径是否压在一起。
/// 每个输出层一个单元，单元体自己捕获全部异常（取消除外），写成槽位结果，不跳过任何单元；屏障之后顺序归并：安全类失败 → 路径冲突（第一处）→ 其他失败。
/// 单元 n 负责"较晚一层为 n"的全部比较，窗口向下到层区间与第 n 层路径不再重叠为止。占位 = 中心线 ⊕ δ（<see cref="WallSpacing.HalfSpacingNm"/>），平头；
/// 按归属求并后内缩比较，d = 5 µm，支撑对支撑 d_s = min(w^s)/2；δ ≤ d 判内部错误。
/// 第一处冲突按（输出层，A 序号，B 序号）取最小，记入 <see cref="PipelineRun.PathConflict"/> 并发 <c>W-CHK-001</c>，照常出件
/// （照原版：只在预览上严重警告，不拦导出）。不读任何配置键，不能关闭。
/// </summary>
public sealed class PathConflictStage : StageBody
{
    public const string Code = "E-CHK-PATH-CONFLICT";

    public static readonly WarningCode ConflictWarning = new("W-CHK-001", StageIds.PathConflictCheck, "S-CHK-001 3.3");

    /// <summary>本模块全部警告码（WarningRegistry 拼接）。</summary>
    public static readonly WarningCode[] Warnings = [ConflictWarning];

    public const int RuleOrder = 1300;

    internal const long DNm = 5_000;

    /// <summary>
    /// 判定在写出后的几何上做：路径点先按写出精度量化（<see cref="GCode.WriteGrid.Written"/>，由 <see cref="LayerPathIndex"/> 构造时完成），
    /// 占位、并集与判定都基于量化后的点，d、d_s 取规格原值；W-1 断言写出的段与这份量化几何精确相等。
    /// </summary>

    /// <summary>偏置的圆弧容差（nm）：误差远小于 d，取内接或外接不影响结论（5.2）。</summary>
    private const long ArcToleranceNm = 2;

    public PathConflictStage()
        : base(StageIds.PathConflictCheck)
    {
    }

    internal static readonly AsyncLocal<Action<int>?> UnitFault = new();

    public override void Execute(PipelineRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        OutputLayerPlan output = run.Layers ?? throw new InvalidOperationException("output layer plan not available");
        ObjectTable objects = run.Objects ?? throw new InvalidOperationException("object table not available");
        ToolchangePlan plan = run.Upstream<ToolchangePlan>(StageIds.ToolChange);
        if (plan.Sequential is null && plan.Layers.Length != output.Count)
        {
            throw new InvalidOperationException("P7t output must have one planned layer per output layer");
        }

        LayerToolpaths[] paths = plan.OutputLayerPaths(output.Layers);
        var zs = new long[output.Count];
        for (int i = 0; i < paths.Length; i++)
        {
            zs[i] = output[i].ZNm;
        }

        TowerPlan[] towers = plan.Towers.ToArray();
        UnitSlot<LayerCheckResult>[] slots = StageExecutor.RunParallel(
            StageIds.PathConflictCheck, "P7c path conflict check", paths.Length, static n => n,
            ctx => CheckUnit(ctx.Index, paths, zs, towers, objects.Translation, ctx.Cancellation), run.Options);

        var results = new LayerCheckResult[slots.Length];
        for (int i = 0; i < slots.Length; i++)
        {
            results[i] = slots[i].Value ?? throw new InvalidOperationException("P7c unit " + i.ToString(CultureInfo.InvariantCulture) + " has no result (a unit failed or was skipped)");
        }

        // 两处都有时取输出层更早的一处（原版报第一处冲突；Codex 审）。
        ConflictFound? pathFound = Merge(results, objects, output);
        ConflictFound? supports = FromSupportOverlap(run.SupportOverlap, output, objects);
        if ((pathFound is null || (supports is not null && supports.Report.Layer < pathFound.Report.Layer) ? supports : pathFound) is { } found)
        {
            run.PathConflict = found.Report;
            run.StageWarnings.Warn(ConflictWarning, found.Location, found.Message);
        }
    }

    /// <summary>
    /// 两个实例的支撑 / 筏压叠（P6s 6.6 只压到对方支撑或筏时不拒切，Q-0361 负责人 12-15 选 A）：本检查没有更早的冲突时，照原版按路径冲突报出
    /// 〔OrcaSlicer 2.5.2 GCode/ConflictChecker.cpp 把各物体的支撑路径也收进来；Snapmaker Orca 2.4.1 GLCanvas3D.cpp 11120–11140 按严重警告显示〕。
    /// 层取层顶不低于该支撑层层顶的第一个输出层（找不到取最后一层）。
    /// </summary>
    internal static ConflictFound? FromSupportOverlap(Support.CrossSupportOverlapAt? overlap, OutputLayerPlan output, ObjectTable objects)
    {
        if (overlap is null || output.Count == 0)
        {
            return null;
        }

        int k = output.Count - 1;
        for (int i = 0; i < output.Count; i++)
        {
            if (output[i].ZNm >= overlap.TopNm)
            {
                k = i;
                break;
            }
        }

        var a = new PathOwner(OwnerKind.Object, overlap.ObjectA, overlap.InstanceA);
        var b = new PathOwner(OwnerKind.Object, overlap.ObjectB, overlap.InstanceB);
        return a.CompareTo(b) <= 0 ? Found(output[k], a, b, objects) : Found(output[k], b, a, objects);
    }

    /// <summary>
    /// 顺序归并：安全类失败（E-SAFETY-REJECT，预留给 SUPPORT_CROSS_INSTANCE_OVERLAP；现为单元捕获到的同类别异常）取最小键；
    /// 其余捕获的失败按（键，类别）取一条，保留原类别与代码；都没有时返回第一处冲突（不再抛错），没有冲突返回 null。
    /// </summary>
    internal static ConflictFound? Merge(IReadOnlyList<LayerCheckResult> results, ObjectTable objects, OutputLayerPlan output)
    {
        FailureRecord? safety = null, other = null;
        LayerCheckResult? conflict = null;
        foreach (LayerCheckResult r in results)
        {
            if (r.Caught is FailureRecord f)
            {
                if (string.Equals(f.ReasonCode, PipelineRun.SafetyRejectCode, StringComparison.Ordinal))
                {
                    safety = Smaller(safety, f);
                }
                else
                {
                    other = Smaller(other, f);
                }
            }
            else if (r.Conflict is not null && (conflict is null || r.OutputLayer < conflict.OutputLayer))
            {
                conflict = r;
            }
        }

        if (safety is FailureRecord s)
        {
            throw Rethrow(s);
        }

        if (other is FailureRecord o)
        {
            throw Rethrow(o);
        }

        return conflict?.Conflict is (PathOwner a, PathOwner b) ? Found(output[conflict.OutputLayer], a, b, objects) : null;
    }

    private static FailureRecord Smaller(FailureRecord? current, FailureRecord f) =>
        current is null || f.UnitKey < current.UnitKey || (f.UnitKey == current.UnitKey && Rank(f) < Rank(current)) ? f : current;

    // 同键时前置条件先于不支持与内部错误（与 PipelineRun.Rank 同序）。
    private static int Rank(FailureRecord f) => f.Category switch
    {
        GeoErrorCategory.Precondition => 0,
        GeoErrorCategory.Unsupported => 1,
        _ => 2,
    };

    private static PipelineFailureException Rethrow(FailureRecord f) =>
        new(f.Category, f.Text, f.Location, f.Reasons.ToArray());

    /// <summary>
    /// 第一处冲突的报告与警告，照原版〔Lix：ConflictChecker.cpp、GCodeViewer.cpp〕：Z 取冲突层的层底（float），层号为不高于该 Z 的层数；擦拭塔名为 <c>WipeTower</c> 且排在第一方。
    /// 裙边原版不查，本引擎照塔的写法排在第一方（已知差异）。警告挂在物体一方（有的话）。
    /// </summary>
    internal static ConflictFound Found(OutputLayer layer, PathOwner a, PathOwner b, ObjectTable objects)
    {
        // A < B：物体在前、塔与裙边在后；原版把塔换到第一方。
        (PathOwner first, PathOwner second) = a.Kind == OwnerKind.Object && b.Kind != OwnerKind.Object ? (b, a) : (a, b);
        long bottomNm = layer.ZNm - layer.ThicknessNm;
        string name1 = NameOf(first, objects), name2 = NameOf(second, objects);
        var report = new PathConflictReport(name1, name2, bottomNm, layer.Index, IndexOf(first), IndexOf(second));
        Messages.MessageText message = Messages.MessageTable.Text(
            "W-CHK-001", ("layer", layer.Index.ToString(CultureInfo.InvariantCulture)), ("z", Mm2(bottomNm)), ("first", name1), ("second", name2));
        PathOwner owner = second.Kind == OwnerKind.Object ? second : first;
        WarningLocation location = owner.Kind == OwnerKind.Object
            ? new WarningLocation(new Model.ObjectIndex(owner.Object), null, new Model.InstanceIndex(owner.Index))
            : default;
        return new ConflictFound(report, location, message);
    }

    private static int? IndexOf(PathOwner o) => o.Kind == OwnerKind.Object ? o.Object : null;

    private static string NameOf(PathOwner o, ObjectTable objects) => o.Kind switch
    {
        OwnerKind.Object => objects[new Model.ObjectIndex(o.Object)].Name,
        OwnerKind.Tower => "WipeTower",
        _ => "Skirt",
    };

    private static string Mm2(long nm)
    {
        Span<byte> buf = stackalloc byte[32];
        int n = NumberFormatter.FormatNm(nm, 2, buf, new NumberFormatOptions(trimTrailingZeros: false));
        return Encoding.ASCII.GetString(buf[..n]);
    }

    // ---------------------------------------------------------------- 单元

    /// <summary>
    /// 单元 n：读本层与窗口层的路径、建占位（只可能出 70）→ 安全成员判定（预留）→ 本检查的占位判定。不为"冲突"抛异常，
    /// 也不让任何异常逃出（取消除外）：捕获的失败保留原类别与代码，写进槽位。
    /// </summary>
    internal static LayerCheckResult CheckUnit(int n, IReadOnlyList<LayerToolpaths> paths, IReadOnlyList<long> zs, TowerPlan[] towers, TaskTranslation translation, CancellationToken ct)
    {
        try
        {
            UnitFault.Value?.Invoke(n);
            return Check(n, paths, zs, towers, translation, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // 单元体捕获全部异常，执行器看不到失败、不跳过其他单元（D-CHK-001 2.3，R-0103 M-1）；归并时按原类别报出。
        catch (Exception ex)
#pragma warning restore CA1031
        {
            return LayerCheckResult.Failed(n, FailureRecord.FromException(ex, UnitKey.Of(StageIds.PathConflictCheck, n), "P7c path conflict check", default));
        }
    }

    private static LayerCheckResult Check(int n, IReadOnlyList<LayerToolpaths> paths, IReadOnlyList<long> zs, TowerPlan[] towers, TaskTranslation translation, CancellationToken ct)
    {
        LayerPathIndex top = Index(n, paths, towers, translation);
        long hMax = 0;
        foreach (IndexedPath p in top.Paths)
        {
            hMax = Math.Max(hMax, p.Path.HeightNm);
        }

        // 窗口：m < n 且 z_m > z_n − h_max(n) 的层与第 n 层有路径层区间重叠；不开独立层高时只有 m = n。
        var window = new List<LayerPathIndex> { top };
        for (int m = n - 1; m >= 0 && zs[m] > zs[n] - hMax; m--)
        {
            window.Add(Index(m, paths, towers, translation));
        }

        // 每层按归属分组。
        var groups = new List<SortedDictionary<PathOwner, List<IndexedPath>>>(window.Count);
        var owners = new SortedSet<PathOwner>();
        foreach (LayerPathIndex w in window)
        {
            var g = new SortedDictionary<PathOwner, List<IndexedPath>>();
            foreach (IndexedPath p in w.Paths)
            {
                if (!g.TryGetValue(p.Owner, out List<IndexedPath>? list))
                {
                    list = [];
                    g.Add(p.Owner, list);
                }

                list.Add(p);
                owners.Add(p.Owner);
            }

            groups.Add(g);
        }

        var boxes = new List<Dictionary<PathOwner, BoundingBox2>>(groups.Count);
        foreach (SortedDictionary<PathOwner, List<IndexedPath>> g in groups)
        {
            var b = new Dictionary<PathOwner, BoundingBox2>(g.Count);
            foreach ((PathOwner o, List<IndexedPath> list) in g)
            {
                b.Add(o, Bounds(list));
            }

            boxes.Add(b);
        }

        // 安全成员 SUPPORT_CROSS_INSTANCE_OVERLAP 预留（随有机树实现）；之后本检查：按（A，B）升序取第一处。
        PathOwner[] all = [.. owners];
        for (int i = 0; i < all.Length; i++)
        {
            for (int j = i + 1; j < all.Length; j++)
            {
                ct.ThrowIfCancellationRequested();
                if (PairConflicts(all[i], all[j], window, groups, boxes, zs, n, ct))
                {
                    return LayerCheckResult.Found(n, all[i], all[j]);
                }
            }
        }

        return LayerCheckResult.None(n);
    }

    private static LayerPathIndex Index(int layer, IReadOnlyList<LayerToolpaths> paths, TowerPlan[] towers, TaskTranslation translation) =>
        LayerPathIndex.Build(paths[layer], LayerPathIndex.TowerLayersOf(towers, layer), translation);

    /// <summary>A、B 在单元 n 负责的比较中是否冲突：同层 (n, n)，以及 m &lt; n 的 (m, n) 与 (n, m)，较晚一层的路径只取层区间伸到较早层层顶之下的那些。</summary>
    private static bool PairConflicts(
        PathOwner a, PathOwner b, List<LayerPathIndex> window, List<SortedDictionary<PathOwner, List<IndexedPath>>> groups, List<Dictionary<PathOwner, BoundingBox2>> boxes,
        IReadOnlyList<long> zs, int n, CancellationToken ct)
    {
        groups[0].TryGetValue(a, out List<IndexedPath>? aTop);
        groups[0].TryGetValue(b, out List<IndexedPath>? bTop);
        if (aTop is not null && bTop is not null && Conflicts(aTop, boxes[0][a], bTop, boxes[0][b], ct))
        {
            return true;
        }

        for (int k = 1; k < window.Count; k++)
        {
            long reach = zs[n] - zs[window[k].OutputLayer]; // 第 n 层路径须 h > reach 才与第 m 层重叠
            groups[k].TryGetValue(a, out List<IndexedPath>? aLow);
            groups[k].TryGetValue(b, out List<IndexedPath>? bLow);
            if (aLow is not null && bTop is not null && Conflicts(aLow, boxes[k][a], Reaching(bTop, reach), ct))
            {
                return true;
            }

            if (bLow is not null && aTop is not null && Conflicts(Reaching(aTop, reach), bLow, boxes[k][b], ct))
            {
                return true;
            }
        }

        return false;
    }

    private static List<IndexedPath> Reaching(List<IndexedPath> top, long reach) => top.FindAll(p => p.Path.HeightNm > reach);

    /// <summary>
    /// 判定式：C(A→B) = [A ∩ (B ⊖ d_s)] ∪ [(A^o ∪ B^o) ∩ A ∩ (B ⊖ d)]，C(B→A) 对称，任一面积 &gt; 0 即冲突。
    /// d_s 只在双方都有支撑路径时有定义（= min(w^s)/2）；一方没有支撑时第一项为空，判定退化为 A ∩ (B ⊖ d)。包围盒不相交的直接跳过。
    /// 输入为写出后的折线（<see cref="IndexedPath.Points"/>），d、d_s 取规格原值。
    /// </summary>
    internal static bool Conflicts(List<IndexedPath> pa, List<IndexedPath> pb, CancellationToken ct) =>
        pa.Count > 0 && pb.Count > 0 && Conflicts(pa, Bounds(pa), pb, Bounds(pb), ct);

    /// <summary>同上，占位包围盒由调用方给出（单元内每层每个归属只求一次，避免逐对重求包围盒）。</summary>
    private static bool Conflicts(List<IndexedPath> pa, BoundingBox2 ba, List<IndexedPath> pb, BoundingBox2 bb, CancellationToken ct) => Conflicts(pa, ba, pb, bb, crop: true, ct);

    /// <summary>不裁窗的全量判定（门禁 CHK-D4：裁窗结果与全量相同；只供测试）。</summary>
    internal static bool ConflictsUncropped(List<IndexedPath> pa, List<IndexedPath> pb, CancellationToken ct) =>
        pa.Count > 0 && pb.Count > 0 && Conflicts(pa, Bounds(pa), pb, Bounds(pb), crop: false, ct);

    private static bool Conflicts(List<IndexedPath> pa, BoundingBox2 ba, List<IndexedPath> pb, BoundingBox2 bb, bool crop, CancellationToken ct)
    {
        if (pa.Count == 0 || pb.Count == 0 || !Intersects(ba, bb))
        {
            return false;
        }

        // d_s 按两方的全部支撑路径求（不按裁窗后的子集，裁窗不改 d_s）。
        long? ds = MinSupportWidth(pa) is long wa && MinSupportWidth(pb) is long wb ? Math.Min(wa, wb) / 2 : null;

        // 裁窗：冲突点必在两方占位都可能到达的格子（热区 H）里；只取能影响 H ⊕ max(d, d_s) 的线段参与求并与内缩，结果再与 H 求交。
        HashSet<(long X, long Y)>? hot = null;
        if (crop)
        {
            hot = Reached(pa, bb);
            hot.IntersectWith(Reached(pb, ba));
            if (hot.Count == 0)
            {
                return false;
            }
        }

        long reach = Math.Max(DNm, ds ?? 0) + CropMarginNm;
        Occupancy oa = Occupy(Crop(pa, hot, reach), ct), ob = Occupy(Crop(pb, hot, reach), ct);
        var ro = new RegionOptions { CancellationToken = ct };
        PolygonSet? window = hot is null ? null : HotRegion(hot, ro);
        PolygonSet nonSupport = RegionOps.Union(RingInput.FromSet(oa.Other), FillRule.NonZero, ro);
        nonSupport = RegionOps.Boolean(BooleanOp.Union, RingInput.FromSet(nonSupport), FillRule.NonZero, RingInput.FromSet(ob.Other), FillRule.NonZero, ro);
        return Directed(oa.All, ob.All, nonSupport, ds, window, ro) || Directed(ob.All, oa.All, nonSupport, ds, window, ro);
    }

    private static bool Conflicts(List<IndexedPath> pa, BoundingBox2 ba, List<IndexedPath> pb, CancellationToken ct) =>
        pb.Count > 0 && Conflicts(pa, ba, pb, Bounds(pb), ct);

    private static bool Conflicts(List<IndexedPath> pa, List<IndexedPath> pb, BoundingBox2 bb, CancellationToken ct) =>
        pa.Count > 0 && Conflicts(pa, Bounds(pa), pb, bb, ct);

    private static bool Intersects(BoundingBox2 ba, BoundingBox2 bb) =>
        !ba.IsEmpty && !bb.IsEmpty && ba.Max.X >= bb.Min.X && bb.Max.X >= ba.Min.X && ba.Max.Y >= bb.Min.Y && bb.Max.Y >= ba.Min.Y;

    private static bool Directed(PolygonSet a, PolygonSet b, PolygonSet nonSupport, long? ds, PolygonSet? window, in RegionOptions ro)
    {
        var shrink = new OffsetOptions { Join = JoinKind.Round, ArcTolerance = ArcToleranceNm, Region = ro };
        PolygonSet bd = RegionOps.Offset(RingInput.FromSet(b), -DNm, shrink);
        PolygonSet second = RegionOps.Intersection(RingInput.FromSet(a), FillRule.NonZero, RingInput.FromSet(bd), FillRule.NonZero, ro);
        if (second.Count > 0)
        {
            second = RegionOps.Intersection(RingInput.FromSet(second), FillRule.NonZero, RingInput.FromSet(nonSupport), FillRule.NonZero, ro);
            if (second.Count > 0 && InWindow(second, window, ro))
            {
                return true;
            }
        }

        if (ds is long s)
        {
            PolygonSet bds = RegionOps.Offset(RingInput.FromSet(b), -s, shrink);
            PolygonSet first = RegionOps.Intersection(RingInput.FromSet(a), FillRule.NonZero, RingInput.FromSet(bds), FillRule.NonZero, ro);
            return first.Count > 0 && InWindow(first, window, ro);
        }

        return false;
    }

    private static bool InWindow(PolygonSet c, PolygonSet? window, in RegionOptions ro) =>
        window is null || RegionOps.Intersection(RingInput.FromSet(c), FillRule.NonZero, RingInput.FromSet(window), FillRule.NonZero, ro).Count > 0;

    // ---- 裁窗 ----

    /// <summary>裁窗格边长 0.5 mm：小于同层不同件墙间常见的最小间隙，使"相邻而不相压"的两件通常没有热格。</summary>
    internal const long CropCellNm = 500_000;

    /// <summary>格子标记与线段选取的外扩余量（覆盖偏置的圆弧容差 <see cref="ArcToleranceNm"/> 与取整）。</summary>
    private const long CropMarginNm = 1_000;

    /// <summary>一段参与占位的折线（整条路径或裁出的连续线段）。</summary>
    private readonly record struct Piece(Point2[] Points, bool Closed, long Delta, bool Support, long WidthNm);

    private static long? MinSupportWidth(List<IndexedPath> paths)
    {
        long? m = null;
        foreach (IndexedPath ip in paths)
        {
            if (ip.Support)
            {
                m = m is long v ? Math.Min(v, ip.Path.WidthNm) : ip.Path.WidthNm;
            }
        }

        return m;
    }

    private static long Cell(long v) => v >= 0 ? v / CropCellNm : -((-v + CropCellNm - 1) / CropCellNm);

    private static int SegmentCount(IndexedPath p) => p.Points.Length - (p.Closed ? 0 : 1);

    private static (Point2 A, Point2 B) SegmentOf(IndexedPath p, int i) => (p.Points[i], p.Points[(i + 1) % p.Points.Length]);

    /// <summary>
    /// 对线段 (u, v) 外扩 r 后所覆盖的格子（偏大的覆盖：按不超过一格长的小段取包围盒外扩 r），逐个交给 <paramref name="visit"/>；visit 返回 true 即停止并返回 true。
    /// 只看与 <paramref name="clip"/> 相交的部分（clip 为空表示不裁）。
    /// </summary>
    private static bool Cover(Point2 u, Point2 v, long r, BoundingBox2 clip, Func<long, long, bool> visit)
    {
        long len = Math.Max(Math.Abs(v.X - u.X), Math.Abs(v.Y - u.Y));
        long pieces = Math.Max(1, (len + CropCellNm - 1) / CropCellNm);
        for (long k = 0; k < pieces; k++)
        {
            long x0 = u.X + ((v.X - u.X) * k / pieces), y0 = u.Y + ((v.Y - u.Y) * k / pieces);
            long x1 = u.X + ((v.X - u.X) * (k + 1) / pieces), y1 = u.Y + ((v.Y - u.Y) * (k + 1) / pieces);
            long minX = Math.Min(x0, x1) - r, maxX = Math.Max(x0, x1) + r, minY = Math.Min(y0, y1) - r, maxY = Math.Max(y0, y1) + r;
            if (!clip.IsEmpty)
            {
                minX = Math.Max(minX, clip.Min.X);
                minY = Math.Max(minY, clip.Min.Y);
                maxX = Math.Min(maxX, clip.Max.X);
                maxY = Math.Min(maxY, clip.Max.Y);
                if (minX > maxX || minY > maxY)
                {
                    continue;
                }
            }

            for (long cx = Cell(minX), cx1 = Cell(maxX); cx <= cx1; cx++)
            {
                for (long cy = Cell(minY), cy1 = Cell(maxY); cy <= cy1; cy++)
                {
                    if (visit(cx, cy))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    /// <summary>一方占位可能到达、且落在对方占位包围盒 <paramref name="other"/> 内的格子：每条线段外扩 δ + 余量。冲突点必在两方的这种格子之交（热区）里。</summary>
    private static HashSet<(long X, long Y)> Reached(List<IndexedPath> paths, BoundingBox2 other)
    {
        var cells = new HashSet<(long X, long Y)>();
        foreach (IndexedPath ip in paths)
        {
            long r = Math.Max(0, Delta(ip.Path)) + CropMarginNm;
            for (int i = 0, n = SegmentCount(ip); i < n; i++)
            {
                (Point2 u, Point2 v) = SegmentOf(ip, i);
                _ = Cover(u, v, r, other, (x, y) =>
                {
                    cells.Add((x, y));
                    return false;
                });
            }
        }

        return cells;
    }

    /// <summary>
    /// 取能影响热区 H ⊕ <paramref name="reach"/> 的线段（<paramref name="hot"/> 为 null 时不裁、取整条）：线段外扩 δ + reach 覆盖到任一热格即取。连续取中的线段连成一段折线（闭合路径全取时保持闭合）。
    /// 正确性：断开处的顶点属于一条未取的线段，离 H 超过 δ + reach；断开只改变该顶点 δ 以内的占位（平头代替转角），离 H 超过 reach ≥ max(d, d_s)，
    /// 所以 H 内的占位与 H 内的 (B ⊖ d)、(B ⊖ d_s) 都与全量相同；C 落在 H 内，C ∩ H 与全量求得的 C 相同。
    /// </summary>
    private static List<Piece> Crop(List<IndexedPath> paths, HashSet<(long X, long Y)>? hot, long reach)
    {
        var pieces = new List<Piece>();
        foreach (IndexedPath ip in paths)
        {
            ExtrusionPath p = ip.Path;
            long delta = Delta(p);
            if (hot is null)
            {
                pieces.Add(new Piece(ip.Points, ip.Closed, delta, ip.Support, p.WidthNm)); // 不裁窗：整条
                continue;
            }

            long r = Math.Max(0, delta) + reach;
            int n = SegmentCount(ip);
            var take = new bool[n];
            int taken = 0;
            for (int i = 0; i < n; i++)
            {
                (Point2 u, Point2 v) = SegmentOf(ip, i);
                take[i] = Cover(u, v, r, BoundingBox2.Empty, (x, y) => hot.Contains((x, y)));
                taken += take[i] ? 1 : 0;
            }

            if (taken == 0)
            {
                continue;
            }

            if (taken == n)
            {
                pieces.Add(new Piece(ip.Points, ip.Closed, delta, ip.Support, p.WidthNm));
                continue;
            }

            // 连续取中的线段：闭合路径从一条未取的线段之后起算，使跨首尾的一段不被拆开。
            int start = 0;
            if (ip.Closed)
            {
                while (take[start])
                {
                    start++;
                }

                start = (start + 1) % n;
            }

            var run = new List<Point2>();
            for (int k = 0; k < n; k++)
            {
                int i = (start + k) % n;
                if (take[i])
                {
                    (Point2 u, Point2 v) = SegmentOf(ip, i);
                    if (run.Count == 0)
                    {
                        run.Add(u);
                    }

                    run.Add(v);
                }
                else if (run.Count > 0)
                {
                    pieces.Add(new Piece([.. run], false, delta, ip.Support, p.WidthNm));
                    run.Clear();
                }
            }

            if (run.Count > 0)
            {
                pieces.Add(new Piece([.. run], false, delta, ip.Support, p.WidthNm));
            }
        }

        return pieces;
    }

    /// <summary>热区 H：热格的并（每行连续的格合成一个矩形）。</summary>
    private static PolygonSet HotRegion(HashSet<(long X, long Y)> hot, in RegionOptions ro)
    {
        var sorted = new List<(long X, long Y)>(hot);
        Collections.StableSort.Sort(sorted, Comparer<(long X, long Y)>.Create((p, q) => p.Y != q.Y ? p.Y.CompareTo(q.Y) : p.X.CompareTo(q.X)));
        var rects = new List<Point2[]>();
        for (int i = 0; i < sorted.Count;)
        {
            int j = i;
            while (j + 1 < sorted.Count && sorted[j + 1].Y == sorted[i].Y && sorted[j + 1].X == sorted[j].X + 1)
            {
                j++;
            }

            long x0 = sorted[i].X * CropCellNm, x1 = (sorted[j].X + 1) * CropCellNm, y0 = sorted[i].Y * CropCellNm, y1 = (sorted[i].Y + 1) * CropCellNm;
            rects.Add([new Point2(x0, y0), new Point2(x1, y0), new Point2(x1, y1), new Point2(x0, y1)]);
            i = j + 1;
        }

        return RegionOps.Union(RingInput.FromRings(rects), FillRule.NonZero, ro);
    }

    private readonly record struct Occupancy(PolygonSet All, PolygonSet Other);

    private static Occupancy Occupy(List<Piece> pieces, CancellationToken ct)
    {
        var ro = new RegionOptions { CancellationToken = ct };
        // 占位须偏大（多判冲突是安全方向）：圆弧外切逼近。
        var grow = new OffsetOptions { Join = JoinKind.Round, ArcTolerance = ArcToleranceNm, Region = ro, ArcSide = ArcSide.Circumscribed };
        var all = new List<Point2[]>();
        var other = new List<Point2[]>();
        foreach (Piece p in pieces)
        {
            PolygonSet band = RegionOps.OffsetPolylines(PolylineInput.FromLines([p.Points]), p.Delta, p.Closed ? EndKind.Joined : EndKind.Butt, grow);
            for (int i = 0; i < band.Count; i++)
            {
                foreach (Point2[] ring in band[i].Rings())
                {
                    all.Add(ring);
                    if (!p.Support)
                    {
                        other.Add(ring);
                    }
                }
            }
        }

        return new Occupancy(
            RegionOps.Union(RingInput.FromRings(all), FillRule.NonZero, ro),
            RegionOps.Union(RingInput.FromRings(other), FillRule.NonZero, ro));
    }

    /// <summary>δ(p) = r(w/2 − ρ·γ·h/2)，与 <see cref="WallSpacing.HalfSpacingNm"/> 同一式。</summary>
    internal static long Delta(ExtrusionPath p) => WallSpacing.HalfSpacingNm(1, p.WidthNm, p.WidthNm, p.HeightNm);

    /// <summary>一组路径的占位包围盒：点的包围盒外扩最大 δ（加 1 nm）。</summary>
    private static BoundingBox2 Bounds(List<IndexedPath> paths)
    {
        BoundingBox2 box = BoundingBox2.Empty;
        long grow = 0;
        foreach (IndexedPath ip in paths)
        {
            foreach (Point2 q in ip.Points)
            {
                box = box.Include(q);
            }

            grow = Math.Max(grow, Math.Max(0, Delta(ip.Path)) + 1);
        }

        return box.IsEmpty ? box : new BoundingBox2(new Point2(box.Min.X - grow, box.Min.Y - grow), new Point2(box.Max.X + grow, box.Max.Y + grow));
    }
}

/// <summary>P7c 归并出的第一处冲突：报告、警告位置与消息（E-6）。</summary>
internal sealed record ConflictFound(PathConflictReport Report, WarningLocation Location, Messages.MessageText Message);

internal sealed record LayerCheckResult(int OutputLayer, (PathOwner A, PathOwner B)? Conflict, FailureRecord? Caught)
{
    public static LayerCheckResult None(int n) => new(n, null, null);

    public static LayerCheckResult Found(int n, PathOwner a, PathOwner b) => new(n, (a, b), null);

    public static LayerCheckResult Failed(int n, FailureRecord f) => new(n, null, f);
}
