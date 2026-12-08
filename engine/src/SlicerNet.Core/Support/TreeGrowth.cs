using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Support;

/// <summary>
/// 一次影响区外扩的尝试组合：避让方式、移动量、是否增粗、是否用最小 XY 距、是否移动。原版的"出错时加速"一档（no_error = false）
/// 照原版做，但不进这个组合：在其余各档都失败后另试。
/// </summary>
internal readonly record struct IncreaseSettings(AvoidanceKind Type, long Speed, bool IncreaseRadius, bool UseMinDistance, bool Move)
{
    internal static IncreaseSettings Default => new(AvoidanceKind.Fast, 0, false, false, false);
}

/// <summary>树元素的状态（原版 `SupportElementState` 的同名量，自写）。</summary>
internal sealed class TreeElementState
{
    public int Layer;
    public int TargetHeight;
    public Point2 TargetPosition;
    public Point2 NextPosition;
    public int DistanceToTop;
    public int EffectiveRadiusHeight;
    public double FootIncreases;
    public bool ToBuildPlate;
    public bool ToModelGracious;
    public bool UseMinXy;
    public bool SupportsRoof;
    public bool CanUseSafeRadius;
    public int DontMoveUntil;
    public long IncreasedToModelRadius;
    public Point2? Result;
    public IncreaseSettings LastIncrease = IncreaseSettings.Default;
    public int MissingRoofLayers;
    public int RoofRecoveryDepth;
    public bool Deleted;
    public bool Marked;
    public bool RestsOnModel;

    /// <summary>尖端编号（只在插入层的元素上；其余 −1），用于统计舍去的尖端。</summary>
    public int TipId = -1;

    public TreeElementState Clone() => (TreeElementState)MemberwiseClone();

    public TreeElementState PropagateDown()
    {
        TreeElementState d = Clone();
        d.DistanceToTop++;
        d.Layer--;
        if (d.MissingRoofLayers > 0)
        {
            d.MissingRoofLayers--;
            d.RoofRecoveryDepth++;
        }

        d.Result = null;
        d.TipId = -1;
        d.Deleted = false;
        d.Marked = false;
        d.RestsOnModel = false;
        return d;
    }

    public void SetPendingRoof(int pending, int depth)
    {
        MissingRoofLayers = pending;
        RoofRecoveryDepth = pending > 0 ? depth : 0;
    }
}

/// <summary>一层中的树元素：状态、上一层中由它支撑的元素（下标）与影响区（圆心可在的区域）。</summary>
internal sealed class TreeElement(TreeElementState state, List<int> parents, PolygonSet area)
{
    public TreeElementState S = state;
    public readonly List<int> Parents = parents;
    public PolygonSet Area = area;
}

/// <summary>
/// 有机树第 4 步〔Lix TreeSupport3D.cpp〕：尖端区、顶盖向下延伸、按填充线采样尖端、点的可达分类、影响区逐层下传、合并、落模型与最少高度、删除与清理、自下而上定点。
/// 按原版阶段级行为自写，不逐函数对照、不翻译代码。P6s 内部中间结果，<see cref="SupportStage.Execute"/> 不调用。
/// <para>
/// 确定性：各悬垂层的尖端并行求出、按悬垂层号升序依次插入（层内按区域规范序、点序）；影响区外扩按元素并行、各写本槽位；
/// 合并串行，配对次序照原版空间分桶；全部区域运算经 <see cref="RegionOps"/> 规范输出。结果与线程数无关。
/// </para>
/// <para>
/// 安全：生长时影响区照原版扣碰撞；定点照原版不查相邻层位移、不查圆心连线穿墙、不查圆心碰撞：画枝时每片减去碰撞区（<see cref="TreeShaping"/>）。
/// 被删的枝与舍去的尖端计入 <see cref="TreeGrowthResult.Unsupported"/>。
/// </para>
/// </summary>
public static partial class TreeGrowth
{
    /// <summary>生长一个复用组（参照实例）的树。<paramref name="parallel"/> 只决定并行度与取消，不影响结果。失败或取消时抛出、不返回部分结果。</summary>
    public static TreeGrowthResult Grow(OverhangResult overhangs, ModelVolumes volumes, TreeGrowthSettings settings, ParallelOptions parallel)
    {
        ArgumentNullException.ThrowIfNull(overhangs);
        ArgumentNullException.ThrowIfNull(volumes);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(parallel);
        if (overhangs.Layers.Count != volumes.LayerCount)
        {
            throw new ArgumentException("overhangs and model volumes must use the same layer grid (D-SUP-001 4e)", nameof(overhangs));
        }

        if (settings.Tree.TipLayers <= 0 || settings.Tree.LayerHeightNm <= 0 || settings.Tree.LineWidthNm <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(settings), "organic tree parameters out of range (S-SUP-002 3.1)");
        }

        // 照原版先预算避让（最高的有悬垂层减去顶部 Z 距离层数），只预热缓存。
        int maxSupportLayer = 0;
        for (int layer = 1; layer < overhangs.Layers.Count; layer++)
        {
            if (overhangs.Layers[layer].TreeOverhang.Count > 0)
            {
                maxSupportLayer = layer;
            }
        }

        OrganicTreeParameters tree = settings.Tree;
        // 序列段在后台进行，与放尖端、自上而下的扫描重叠（扫描用到时在序列锁上等它；ModelVolumes.Precalculate）。
        Task<Exception?> precalc = volumes.Precalculate(dtt => tree.Radius(dtt), tree.RecommendedMinRadius, Math.Max(maxSupportLayer - tree.TopGapLayers, 0), parallel);

        var g = new Grower(overhangs, volumes, settings, parallel);
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? failure = null;
        try
        {
            g.PlaceTips();
            g.FinalizeRaftContact();
            g.Pathing();
        }
#pragma warning disable CA1031 // 先等预算、按原顺序报（预算的异常在先），再重抛这里的异常。
        catch (Exception ex)
#pragma warning restore CA1031
        {
            failure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);
        }

        if (precalc.Result is { } precalcFailure)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(precalcFailure).Throw(); // 预算的异常先报
        }

        failure?.Throw();

        // 扫描越过某层后预算才写入的该层条目（扫描未用到的序列），按扫描最后的释放边界再释放一次。
        if (g.LastReleasedAbove is int released)
        {
            volumes.ReleaseAbove(released);
        }

        g.PlaceNodes();
        return g.Finish();
    }

    /// <summary>一次生长的工作状态。</summary>
    private sealed partial class Grower
    {
        private readonly OverhangResult _overhangs;
        private readonly ModelVolumes _v;
        private readonly TreeGrowthSettings _s;
        private readonly OrganicTreeParameters _p;
        private readonly ParallelOptions _parallel;
        private readonly CancellationToken _ct;
        private readonly GeoWorkspacePool _pool = new();
        private readonly int _n;
        private readonly bool _rests;
        private readonly bool _minXy;

        private readonly List<TreeElement>[] _layers;

        // 筏接触层收尾删去的尖端（落在筏上，不计入未支撑悬垂）。
        private readonly HashSet<int> _raftCovered = [];

        /// <summary>每层的顶盖：（深度 → 环）。</summary>
        private readonly SortedDictionary<int, List<Point2[]>>[] _roofs;

        // 统计与报告。
        private readonly List<TipRecord> _tips = [];
        private readonly SortedDictionary<int, TipArea> _tipAreas = [];
        private int _lost;
        private int _shortToModel;
        private int _steps;
        private int _stepsOverSlow;

        /// <summary>尖端记录：<see cref="SharedTip"/> 为去重时与之共用的已插入尖端编号（本记录未单独插入，存活与否随该尖端；−1 为无）。</summary>
        private readonly record struct TipRecord(int OverhangLayer, Point2 Position, bool Inserted, int SharedTip = -1);

        private sealed record TipArea(PolygonSet Overhang, PolygonSet Sampled);

        internal Grower(OverhangResult overhangs, ModelVolumes volumes, TreeGrowthSettings settings, ParallelOptions parallel)
        {
            _overhangs = overhangs;
            _v = volumes;
            _s = settings;
            _p = settings.Tree;
            _parallel = parallel;
            _ct = parallel.CancellationToken;
            _n = volumes.LayerCount;
            _rests = settings.RestsOnModel;
            _minXy = settings.MinXyMode;
            _layers = new List<TreeElement>[_n];
            _roofs = new SortedDictionary<int, List<Point2[]>>[_n];
            for (int i = 0; i < _n; i++)
            {
                _layers[i] = [];
                _roofs[i] = [];
            }
        }

        // ---- 半径 ----

        /// <summary>原版"一直增粗到的半径"取枝半径、对应层数取尖端层数〔Lix TreeSupportCommon.hpp，有机树键下即 R_b 与 N_tip〕。</summary>
        private long UntilRadius => _p.BranchRadiusNm;

        private int UntilLayer => (int)_p.TipLayers;

        private long R(long dtt, double ef = 0) => _p.Radius(dtt, ef);

        private long DrawRadius(TreeElementState e)
        {
            int eff = e.EffectiveRadiusHeight < UntilLayer ? Math.Min(e.DistanceToTop, UntilLayer) : e.EffectiveRadiusHeight;
            return R(eff, e.FootIncreases);
        }

        private long CollisionRadius(TreeElementState e) => R(e.EffectiveRadiusHeight, e.FootIncreases);

        // ------------------------------------------------------------ 区域运算

        private T Ops<T>(Func<SupportGeo, RegionOptions, T> body)
        {
            GeoWorkspace ws = _pool.Rent();
            try
            {
                return body(new SupportGeo(ws, _ct, _v.Clipper1), new RegionOptions { Workspace = ws, CancellationToken = _ct });
            }
            finally
            {
                _pool.Return(ws);
            }
        }

        private PolygonSet Ops(Func<SupportGeo, PolygonSet> body) => Ops((g, _) => body(g));

        // ---- 影响区下传 ----

        /// <summary>
        /// 自上而下逐层：把上一层每个元素按允许移动量外扩为影响区、与墙限制与避让求差，再合并（原版 create_layer_pathing 的行为）。
        /// 合并节流：原版"每几层合并一次"的上限按 3 mm / 50 层等推出，但移动上限以 nm 代入后为 0，实际每层都合并〔Lix TreeSupport3D.cpp〕；照原版式子计算。
        /// </summary>
        internal void Pathing()
        {
            // 后台预取下一段避让：每进入一段、处理完其首层后启动，同一时刻至多一个；退出（含异常）前等它结束。
            System.Threading.Tasks.Task? prefetch = null;
            int prefetchedSegment = int.MaxValue;
            try
            {
                PathingCore(ref prefetch, ref prefetchedSegment);
            }
            catch
            {
                try
                {
                    prefetch?.Wait();
                }
                catch (AggregateException)
                {
                    // 扫描本身已失败（含取消），以扫描的异常为准
                }

                throw;
            }

            if (prefetch is not null)
            {
                try
                {
                    prefetch.Wait();
                }
                catch (AggregateException ae) when (ae.InnerExceptions.Count == 1)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ae.InnerExceptions[0]).Throw();
                }
            }
        }

        internal int? LastReleasedAbove { get; private set; }

        private void Prefetch(int layer, ref System.Threading.Tasks.Task? prefetch, ref int prefetchedSegment)
        {
            int segment = (layer / _v.CheckpointInterval) * _v.CheckpointInterval;
            if (segment >= prefetchedSegment)
            {
                return;
            }

            if (prefetch is not null)
            {
                try
                {
                    prefetch.Wait(); // 上一段的预取须先结束：常驻至多两段
                }
                catch (AggregateException ae) when (ae.InnerExceptions.Count == 1)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ae.InnerExceptions[0]).Throw();
                }
            }

            prefetchedSegment = segment;
            prefetch = _v.PrefetchSegmentBelow(layer, _parallel);
        }

        private void PathingCore(ref System.Threading.Tasks.Task? prefetch, ref int prefetchedSegment)
        {
            int lastMerge = _n;
            bool newElement = false;
            long maxEvery = Math.Min(Math.Min(5000 / Math.Max(_p.MoveFastNm, 100), 1000 / Math.Max(_p.MoveSlowNm, 20)), 3000 / _p.LayerHeightNm);
            long every = 1;
            for (int layer = _n - 1; layer > 0; layer--)
            {
                _ct.ThrowIfCancellationRequested();
                using var layerScope = Geo.Region.Clipper.Clipper1Channel.At(layer); // 通道退回告警的层号（本线程）
                if ((layer / _v.CheckpointInterval) * _v.CheckpointInterval < prefetchedSegment)
                {
                    _v.ResetSeriesUsage(); // 新段首层：预取依据只取本层查询过的序列（序列随下行逐渐换成更大的半径，上一段用过的未必还用）
                }

                List<TreeElement> prev = _layers[layer];
                if (prev.Count == 0)
                {
                    _v.ReleaseAbove(layer);
                    LastReleasedAbove = layer;
                    Prefetch(layer, ref prefetch, ref prefetchedSegment);
                    continue;
                }

                bool hadNew = newElement;
                bool mergeThis = hadNew || lastMerge - layer >= every;
                if (hadNew)
                {
                    every = 1;
                }

                var merging = new Merging[prev.Count];
                Parallel.For(0, prev.Count, _parallel, i =>
                {
                    using var scope = Geo.Region.Clipper.Clipper1Channel.At(layer);
                    merging[i] = IncreaseOne(layer, prev, i, mergeThis);
                });

                List<TreeElement> below = _layers[layer - 1];
                var keep = new List<Merging>();
                foreach (Merging m in merging)
                {
                    if (m.Influence.Count == 0)
                    {
                        continue; // 整块被碰撞吞掉
                    }

                    if (m.ToBp.Count == 0 && m.ToModel.Count == 0)
                    {
                        below.Add(new TreeElement(m.State, m.Parents, m.Influence)); // 不参与合并
                        continue;
                    }

                    keep.Add(m);
                }

                newElement = below.Count > 0;
                if (mergeThis)
                {
                    int before = keep.Count;
                    if (before > 1)
                    {
                        MergeLayer(layer, keep);
                    }

                    lastMerge = layer;
                    if (keep.Count == before && !hadNew)
                    {
                        every = Math.Min(maxEvery, every + 1);
                    }
                }

                foreach (Merging m in keep)
                {
                    PolygonSet area = Ops(g => TreeGeometry.SafeUnion(g, m.Influence));
                    below.Add(new TreeElement(m.State, m.Parents, area));
                }

                // 扫过即释放：层号大于本层的条目不再被这一趟查询。
                _v.ReleaseAbove(layer);
                LastReleasedAbove = layer;
                Prefetch(layer, ref prefetch, ref prefetchedSegment);
            }
        }

        private sealed class Merging
        {
            public TreeElementState State = new();
            public List<int> Parents = [];
            public PolygonSet Influence = PolygonSet.Empty;
            public PolygonSet ToBp = PolygonSet.Empty;
            public PolygonSet ToModel = PolygonSet.Empty;
            public BoundingBox2 Box = BoundingBox2.Empty;

            public const long BoxEpsNm = 100;

            public long Centroid(int axis) => axis == 0 ? (Box.Min.X + Box.Max.X) / 2 : (Box.Min.Y + Box.Max.Y) / 2;

            public void SetBox(PolygonSet a, PolygonSet b, PolygonSet c)
            {
                BoundingBox2 x = BoundingBox2.Empty;
                foreach (PolygonSet s in new[] { a, b, c })
                {
                    BoundingBox2 y = TreeGeometry.Box(s);
                    if (!y.IsEmpty)
                    {
                        x = x.Include(y.Min).Include(y.Max);
                    }
                }

                Box = x.IsEmpty ? x : new BoundingBox2(new Point2(x.Min.X - BoxEpsNm, x.Min.Y - BoxEpsNm), new Point2(x.Max.X + BoxEpsNm, x.Max.Y + BoxEpsNm));
            }
        }

        /// <summary>
        /// 单元素外扩（原版 increase_areas_one_layer 中一个元素的行为）：按固定的尝试次序（慢 / 快 / 无孔避让、是否增粗、是否改用最小 XY 距、是否原地不动）试，
        /// 取第一个得到非空区的；移动量额外加上能保证的半径增量（扩底层另加扩底增粗）。全部失败时上层元素的结果位置清空、改为不能优雅落模型（之后按根处理或删除）。
        /// </summary>
        private Merging IncreaseOne(int layer, List<TreeElement> prev, int index, bool mergeLayer)
        {
            TreeElement parent = prev[index];
            TreeElementState ps = parent.S;
            TreeElementState elem = ps.PropagateDown();
            var result = new Merging { Parents = [index] };
            PolygonSet wall = _v.WallRestriction(CollisionRadius(ps), layer, ps.UseMinXy);
            long radius = CollisionRadius(elem);

            long extraSpeed = 5; // 原版多走 5 µm 防舍入
            long extraSlow = 0;
            long ceiledParent = _v.CeilRadius(CollisionRadius(ps), ps.UseMinXy);
            long projected = R(ps.EffectiveRadiusHeight + 1, ps.FootIncreases);
            long projectedDelta = projected - CollisionRadius(ps);
            long safeMove = (elem.UseMinXy ? _p.XyMinNm : _p.XyNm) + (Math.Min(_p.TopGapLayers, _p.BottomGapLayers) > 0 ? _p.MinFeatureSizeNm : 0);
            if (safeMove == 0)
            {
                safeMove = 100_000;
            }

            long mf = _p.MoveFastNm, ms = _p.MoveSlowNm;
            if (ceiledParent == _v.CeilRadius(projected, ps.UseMinXy) || projected < UntilRadius)
            {
                extraSpeed += projectedDelta;
            }
            else
            {
                extraSlow += Math.Min(projectedDelta, (mf + extraSpeed) - (ms + extraSlow));
            }

            // Bambu 版不在生长时扩底，也不加扩底附加移动量〔照 Bambu TreeSupport3D.cpp，删去 Lix 的扩底段〕。
            if (!_s.Bambu && _p.BuildPlateStartLayer > layer && _p.RecommendedMinRadius(layer - 1) < R(elem.EffectiveRadiusHeight + 1, elem.FootIncreases))
            {
                if (ceiledParent == _v.CeilRadius(R(ps.EffectiveRadiusHeight + 1, ps.FootIncreases + 1), ps.UseMinXy))
                {
                    extraSpeed += (long)_p.BuildPlateRadiusIncreasePerLayerNm;
                }
                else
                {
                    extraSlow += Math.Min((long)_p.BuildPlateRadiusIncreasePerLayerNm, mf - (ms + extraSlow));
                }
            }

            long fast = mf + extraSpeed;
            long slow = ms + extraSpeed + extraSlow;

            var order = new List<IncreaseSettings>();
            void Insert(IncreaseSettings x, bool back)
            {
                if (!order.Contains(x))
                {
                    if (back)
                    {
                        order.Add(x);
                    }
                    else
                    {
                        order.Insert(0, x);
                    }
                }
            }

            IncreaseSettings last = elem.LastIncrease;
            bool parentSlow = last.Speed < mf;
            bool mismatch = parentSlow && last.Type != AvoidanceKind.Slow;
            if (last.Move && elem.CanUseSafeRadius && !mergeLayer && !mismatch && (elem.DistanceToTop >= _p.TipLayers || parentSlow))
            {
                Insert(new IncreaseSettings(last.Type, parentSlow ? slow : fast, true, false, last.Move), true);
                Insert(new IncreaseSettings(last.Type, parentSlow ? slow : fast, false, false, last.Move), true);
            }

            if (!elem.CanUseSafeRadius)
            {
                Insert(new IncreaseSettings(AvoidanceKind.Slow, slow, true, false, false), true);
                if (elem.DistanceToTop < (_p.TipLayers + 1) / 2)
                {
                    Insert(new IncreaseSettings(AvoidanceKind.Fast, slow, true, false, false), true);
                }

                Insert(new IncreaseSettings(AvoidanceKind.FastSafe, fast, true, false, false), true);
                Insert(new IncreaseSettings(AvoidanceKind.FastSafe, fast, false, false, true), true);
                Insert(new IncreaseSettings(AvoidanceKind.Fast, fast, false, false, true), true);
            }
            else
            {
                Insert(new IncreaseSettings(AvoidanceKind.Slow, slow, true, false, true), true);
                Insert(new IncreaseSettings(AvoidanceKind.Slow, slow, false, false, true), true);
                if (elem.DistanceToTop < _p.TipLayers)
                {
                    Insert(new IncreaseSettings(AvoidanceKind.FastSafe, slow, true, false, true), true);
                }

                Insert(new IncreaseSettings(AvoidanceKind.FastSafe, fast, true, false, true), true);
                Insert(new IncreaseSettings(AvoidanceKind.FastSafe, fast, false, false, true), true);
            }

            if (elem.UseMinXy)
            {
                // 先按常规 XY 距试，再退到最小 XY 距（最小 XY 只是允许值）。
                var withMin = new List<IncreaseSettings>(order.Count * 2);
                foreach (IncreaseSettings x in order)
                {
                    withMin.Add(x);
                    withMin.Add(x with { UseMinDistance = true });
                }

                order = withMin;
            }

            // 到床、或优雅落模型而父影响区碰不到可落区时，末尾追加"出错时加速"一档（快、不增粗、按 1.5 倍快移动外扩），照原版〔Lix TreeSupport3D.cpp〕；
            // 它在次序的最后，等价于其余各档都失败后再试。
            long errorRadius = radius;
            bool errorTier = elem.ToBuildPlate || (elem.ToModelGracious && Ops(g => g.Intersect(parent.Area, _v.Placeable(errorRadius, layer))).Count == 0);
            if (elem.DistanceToTop < elem.DontMoveUntil && elem.CanUseSafeRadius)
            {
                Insert(new IncreaseSettings(AvoidanceKind.Slow, 0, true, false, false), false);
            }

            PolygonSet offsetSlow = PolygonSet.Empty, offsetFast = PolygonSet.Empty;
            bool haveSlow = false, haveFast = false;
            bool independent = (radius / safeMove) - (mf + extraSpeed < radius + safeMove ? 1 : 0) > CeilDiv(extraSpeed + extraSlow + ms, safeMove);
            PolygonSet toBp = PolygonSet.Empty, toModel = PolygonSet.Empty, increased = PolygonSet.Empty;
            bool add = false, bypass = false;
            foreach (IncreaseSettings x in order)
            {
                if (x.Move)
                {
                    if (!haveSlow && (x.Speed == slow || !independent))
                    {
                        long d = extraSpeed + extraSlow + ms;
                        offsetSlow = Ops(g => TreeGeometry.SafeOffsetInc(g, parent.Area, d, wall, safeMove, independent ? safeMove + radius : 0, 2));
                        haveSlow = true;
                    }

                    if (!haveFast && x.Speed != slow)
                    {
                        if (independent)
                        {
                            offsetFast = Ops(g => TreeGeometry.SafeOffsetInc(g, parent.Area, extraSpeed + mf, wall, safeMove, safeMove + radius, 1));
                        }
                        else
                        {
                            long delta = mf - (ms + extraSlow);
                            PolygonSet baseSlow = offsetSlow;
                            offsetFast = Ops(g => TreeGeometry.SafeOffsetInc(g, baseSlow, delta, wall, safeMove, safeMove + radius, 1));
                        }

                        haveFast = true;
                    }
                }

                TreeElementState? r = IncreaseSingle(x, layer, parent, x.Speed == slow ? offsetSlow : offsetFast, ref toBp, ref toModel, out increased, mergeLayer);
                if (r is not null && !x.Move && ps.Result is Point2 kept && !KeptCenterValid(r, kept, layer, x.UseMinDistance, toBp, toModel))
                {
                    r = null; // 原地不动而旧圆心已不在合法区内或已碰撞（障碍向尖端突出、或增粗后）：试下一种
                }

                if (r is not null)
                {
                    elem = r;
                    radius = CollisionRadius(elem);
                    elem.LastIncrease = x;
                    add = true;
                    bypass = !x.Move || (x.UseMinDistance && elem.DistanceToTop < _p.TipLayers);
                    if (x.Move)
                    {
                        elem.DontMoveUntil = 0;
                    }
                    else
                    {
                        elem.Result = ps.Result;
                    }

                    elem.CanUseSafeRadius = x.Type != AvoidanceKind.Fast;
                    if (!x.UseMinDistance)
                    {
                        elem.UseMinXy = false;
                    }

                    break;
                }
            }

            if (!add && errorTier)
            {
                // 原版出错档：父影响区并上其各环按线外扩 5 µm（防退化成线），再按 1.5·(M_f + 附加量) 安全外扩（步长同上、最后一步不减墙限制），不做 0.025 mm 简化。
                var xe = new IncreaseSettings(AvoidanceKind.Fast, fast, false, elem.UseMinXy, true);
                long over = (long)((mf + extraSpeed) * 1.5);
                PolygonSet errorOffset = Ops(g => TreeGeometry.SafeOffsetInc(
                    g, g.Union([parent.Area, g.OffsetRingsAsLines(parent.Area, 5_000, JoinKind.Miter, 1.2)]), over, wall, safeMove, safeMove + errorRadius, 1));
                TreeElementState? r = IncreaseSingle(xe, layer, parent, errorOffset, ref toBp, ref toModel, out increased, mergeLayer);
                if (r is not null)
                {
                    elem = r;
                    radius = CollisionRadius(elem);
                    elem.LastIncrease = xe;
                    add = true;
                    bypass = xe.UseMinDistance && elem.DistanceToTop < _p.TipLayers;
                    elem.DontMoveUntil = 0;
                    elem.CanUseSafeRadius = false;
                    if (!xe.UseMinDistance)
                    {
                        elem.UseMinXy = false;
                    }
                }
            }

            if (!add)
            {
                // 找不到合法的下一层位置：上层元素失去子元素，之后按根处理（落模型）或删除（到床）。
                ps.Result = null;
                ps.ToModelGracious = false;
                Interlocked.Increment(ref _lost);
                return result;
            }

            long rr = radius;
            bool useMin = elem.UseMinXy;
            PolygonSet inc = increased, bp = toBp, md = toModel;
            PolygonSet max = Ops(g => TreeGeometry.SafeUnion(g, g.DifferenceClipped(inc, _v.Collision(rr, layer - 1, useMin)), TreeGeometry.SafeUnion(g, bp, md)));
            result.State = elem;
            result.Influence = max;
            if (!bypass)
            {
                if (elem.ToBuildPlate)
                {
                    result.ToBp = toBp;
                }

                if (_rests)
                {
                    result.ToModel = toModel;
                }
            }

            result.SetBox(result.Influence, result.ToBp, result.ToModel);
            return result;
        }

        /// <summary>原地不动时保留的旧圆心须仍在本次的合法区（到床区或到模型区）内，且不在下一层该半径的碰撞区（含外部障碍）内（只多拦）。</summary>
        private bool KeptCenterValid(TreeElementState r, Point2 kept, int layer, bool useMin, PolygonSet toBp, PolygonSet toModel)
        {
            PolygonSet legal = r.ToBuildPlate ? toBp : toModel;
            return TreeGeometry.Contains(legal, kept) && !TreeGeometry.Contains(_v.Collision(CollisionRadius(r), layer - 1, useMin), kept);
        }

        /// <summary>
        /// 一种组合下的外扩（原版 increase_single_area 的行为）：增粗时离尖端有效层数 + 1；到床区 = 外扩区 − 到床避让，到模型区 = 外扩区 − 到模型避让（不能优雅落模型时 − 碰撞）；
        /// 能增粗则逐级试更大的量化半径；扩底层在到床的枝上按推荐最小半径增粗。结果区面积不大于极小面积时失败（null）。
        /// </summary>
        private TreeElementState? IncreaseSingle(
            IncreaseSettings x, int layer, TreeElement parent, PolygonSet relevantOffset, ref PolygonSet toBp, ref PolygonSet toModel, out PolygonSet increased, bool mergeLayer)
        {
            TreeElementState cur = parent.S.PropagateDown();
            if (x.IncreaseRadius)
            {
                cur.EffectiveRadiusHeight++;
            }

            long radius = CollisionRadius(cur);
            increased = x.Move ? relevantOffset : parent.Area;
            PolygonSet inc = increased;
            bool umd = x.UseMinDistance;
            int below = layer - 1;

            PolygonSet Bp(long r) => Ops(g => TreeGeometry.SafeUnion(g, g.DifferenceClipped(inc, _v.Avoidance(r, below, x.Type, false, umd))));
            PolygonSet Md(long r, bool gracious) => Ops(g => TreeGeometry.SafeUnion(g, g.DifferenceClipped(inc,
                gracious ? _v.Avoidance(r, below, x.Type, true, umd) : _v.Collision(r, below, umd))));

            // 到床区与优雅落模型区都要算时同时求（两者只读同一份扩张后区域，互不依赖），之后照现行顺序处理。
            PolygonSet? graciousMd = null;
            if ((mergeLayer || cur.ToBuildPlate) && _rests && (mergeLayer || cur.ToModelGracious))
            {
                long r0 = radius;
                (toBp, graciousMd) = Both(() => Bp(r0), () => Md(r0, true));
            }
            else if (mergeLayer || cur.ToBuildPlate)
            {
                toBp = Bp(radius);
            }

            if (mergeLayer || cur.ToBuildPlate)
            {
                if (!cur.ToBuildPlate && TreeGeometry.Area(toBp) > TreeGeometry.TinyAreaNm2)
                {
                    cur.ToBuildPlate = true; // 能到床的枝被误标为只能到模型时改正（原版同样处理）
                }
            }

            if (_rests)
            {
                if (mergeLayer || cur.ToModelGracious)
                {
                    toModel = graciousMd ?? Md(radius, true);
                }

                if (!cur.ToModelGracious)
                {
                    if (mergeLayer && TreeGeometry.Area(toModel) >= TreeGeometry.TinyAreaNm2)
                    {
                        cur.ToModelGracious = true;
                    }
                    else
                    {
                        toModel = Md(radius, false);
                    }
                }
            }

            PolygonSet check = cur.ToBuildPlate ? toBp : toModel;
            if (x.IncreaseRadius && TreeGeometry.Area(check) > TreeGeometry.TinyAreaNm2)
            {
                TreeElementState c = cur;
                bool Valid(long next)
                {
                    if (_v.CeilRadius(next, umd) <= _v.CeilRadius(radius, umd))
                    {
                        return true;
                    }

                    PolygonSet b2 = c.ToBuildPlate ? Ops(g => g.DifferenceClipped(inc, _v.Avoidance(next, below, x.Type, false, umd))) : PolygonSet.Empty;
                    PolygonSet m2 = _rests && !c.ToBuildPlate
                        ? Ops(g => g.DifferenceClipped(inc, c.ToModelGracious ? _v.Avoidance(next, below, x.Type, true, umd) : _v.Collision(next, below, umd)))
                        : PolygonSet.Empty;
                    return TreeGeometry.Area(c.ToBuildPlate ? b2 : m2) > TreeGeometry.TinyAreaNm2;
                }

                long ceilBefore = _v.CeilRadius(radius, umd);
                if (CollisionRadius(cur) < UntilRadius && CollisionRadius(cur) < DrawRadius(cur))
                {
                    long target = Math.Min(DrawRadius(cur), UntilRadius);
                    long ceil = _v.RadiusNextCeil(radius, umd);
                    while (ceil < target && Valid(_v.RadiusNextCeil(ceil + 1, umd)))
                    {
                        ceil = _v.RadiusNextCeil(ceil + 1, umd);
                    }

                    int eff = cur.EffectiveRadiusHeight;
                    while (eff + 1 < cur.DistanceToTop && R(eff + 1, cur.FootIncreases) <= ceil && R(eff + 1, cur.FootIncreases) <= DrawRadius(cur))
                    {
                        eff++;
                    }

                    cur.EffectiveRadiusHeight = eff;
                }

                radius = CollisionRadius(cur);
                long footIncrease = (long)Math.Max(_p.BuildPlateRadiusIncreasePerLayerNm - _p.RadiusIncreasePerLayerNm, 0.0);
                double planned = footIncrease > 0 ? Math.Min(1.0, (double)(_p.RecommendedMinRadius(below) - DrawRadius(cur)) / footIncrease) : 0;
                // Bambu 版：扩底改为成形后的二维贴盘脚（TreeShaping.Bambu），这里不增粗〔照 Bambu TreeSupport3D.cpp〕。
                if (!_s.Bambu && planned > 0 && cur.ToBuildPlate && DrawRadius(cur) >= _p.BranchRadiusNm && DrawRadius(cur) >= UntilRadius
                    && Valid(R(cur.EffectiveRadiusHeight, cur.FootIncreases + planned)))
                {
                    cur.FootIncreases += planned;
                    radius = CollisionRadius(cur);
                }

                if (ceilBefore != _v.CeilRadius(radius, umd))
                {
                    long r1 = radius;
                    bool gracious = cur.ToModelGracious;
                    if (cur.ToBuildPlate && _rests && mergeLayer)
                    {
                        (toBp, toModel) = Both(() => Bp(r1), () => Md(r1, gracious));
                    }
                    else
                    {
                        if (cur.ToBuildPlate)
                        {
                            toBp = Bp(radius);
                        }

                        if (_rests && (!cur.ToBuildPlate || mergeLayer))
                        {
                            toModel = Md(radius, gracious);
                        }
                    }

                    check = cur.ToBuildPlate ? toBp : toModel;
                }
            }

            return TreeGeometry.Area(check) > TreeGeometry.TinyAreaNm2 ? cur : null;
        }

        /// <summary>
        /// 同时求两个互不依赖的区。<see cref="Parallel.Invoke(ParallelOptions, System.Action[])"/> 把一项交给空闲线程窃取，没有被窃取时由本线程依次执行；
        /// 异常次序同串行：只有一个时照原样重抛，两个都抛出时重抛第一项的。
        /// </summary>
        private (PolygonSet First, PolygonSet Second) Both(Func<PolygonSet> first, Func<PolygonSet> second)
        {
            if (_parallel.MaxDegreeOfParallelism == 1)
            {
                PolygonSet x = first(); // 并行度 1：照现行串行
                return (x, second());
            }

            PolygonSet a = PolygonSet.Empty, b = PolygonSet.Empty;
            System.Runtime.ExceptionServices.ExceptionDispatchInfo? ea = null, eb = null;
            int layer = Geo.Region.Clipper.Clipper1Channel.CurrentLayer; // 被别的线程窃取的一项照样记本层（通道退回告警的层号是线程局部的）
            try
            {
                Parallel.Invoke(
                    _parallel, // 并行度与取消同本阶段
                    () =>
                    {
                        using var scope = Geo.Region.Clipper.Clipper1Channel.At(layer);
                        try
                        {
                            a = first();
                        }
#pragma warning disable CA1031 // 按串行次序重抛（D-TGP-001 3.5）。
                        catch (Exception ex)
#pragma warning restore CA1031
                        {
                            ea = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);
                        }
                    },
                    () =>
                    {
                        using var scope = Geo.Region.Clipper.Clipper1Channel.At(layer);
                        try
                        {
                            b = second();
                        }
#pragma warning disable CA1031 // 按串行次序重抛（D-TGP-001 3.5）。
                        catch (Exception ex)
#pragma warning restore CA1031
                        {
                            eb = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);
                        }
                    });
            }
            catch (OperationCanceledException) when (ea is not null)
            {
                // 第一项已抛出时，取消不得盖过它（串行时第一项的异常先报）。
            }

            (ea ?? eb)?.Throw();
            return (a, b);
        }

        // ---- 合并 ----

        /// <summary>
        /// 同层合并〔Lix TreeSupport3D.cpp merge_influence_areas 及其两个助手〕：先把元素按空间排成平衡二叉树的叶序（<see cref="SpatialOrder"/>），
        /// 再按 4 个一桶在桶内两两合并，之后相邻两桶逐轮合并，直到只剩一桶；结果次序即该桶内的次序。
        /// 原版各桶并行、桶大小固定为 4，结果与线程数无关；本引擎串行求，次序相同。
        /// </summary>
        private void MergeLayer(int layer, List<Merging> list)
        {
            Merging[] slot = [.. list];
            SpatialOrder(slot, 0, slot.Length - 1);
            int n = slot.Length;
            int full = (n + 2) / 4;
            var buckets = new List<(int Begin, int End)>(full + 1);
            for (int b = 0; b < full; b++)
            {
                buckets.Add((4 * b, Math.Min(4 * b + 4, n)));
            }

            if (4 * full < n)
            {
                buckets.Add((4 * full, n)); // 余下 1 个元素单成一桶，首轮不合并
            }

            for (int b = 0; b < full; b++)
            {
                _ct.ThrowIfCancellationRequested();
                buckets[b] = (buckets[b].Begin, MergeLeaf(layer, slot, buckets[b].Begin, buckets[b].End));
            }

            while (buckets.Count > 1)
            {
                var next = new List<(int Begin, int End)>((buckets.Count + 1) / 2);
                for (int b = 0; b + 1 < buckets.Count; b += 2)
                {
                    _ct.ThrowIfCancellationRequested();
                    next.Add((buckets[b].Begin, MergeSets(layer, slot, buckets[b].Begin, buckets[b].End, buckets[b + 1].Begin, buckets[b + 1].End)));
                }

                if (buckets.Count % 2 == 1)
                {
                    next.Add(buckets[^1]);
                }

                buckets = next;
            }

            list.Clear();
            for (int i = buckets[0].Begin; i < buckets[0].End; i++)
            {
                list.Add(slot[i]);
            }
        }

        /// <summary>
        /// 空间排序（原版 AABB 树建树对输入的就地重排）：区间内各元素包围盒之并取较长的轴（等长取 X），按包围盒中心在该轴上的坐标把区间分成前后两半
        /// （前半 ⌊(左 + 右) / 2⌋ − 左 + 1 个，取坐标较小者），两半各自递归到单个元素。分半照原版用三数取中的快速选择（<see cref="Partition"/>），
        /// 坐标相等的元素先后因此与原版一致。
        /// </summary>
        private static void SpatialOrder(Merging[] a, int left, int right)
        {
            if (left >= right)
            {
                return;
            }

            long minX = long.MaxValue, minY = long.MaxValue, maxX = long.MinValue, maxY = long.MinValue;
            for (int i = left; i <= right; i++)
            {
                BoundingBox2 b = a[i].Box;
                minX = Math.Min(minX, b.Min.X);
                minY = Math.Min(minY, b.Min.Y);
                maxX = Math.Max(maxX, b.Max.X);
                maxY = Math.Max(maxY, b.Max.Y);
            }

            int axis = maxX - minX >= maxY - minY ? 0 : 1;
            int center = (left + right) / 2;
            Partition(a, axis, left, right, center);
            SpatialOrder(a, left, center);
            SpatialOrder(a, center + 1, right);
        }

        /// <summary>
        /// 快速选择分半（原版 AABB 树建树的划分行为〔Lix AABBTreeIndirect.hpp partition_input；算法即教科书 QuickSelect〕）：把 a[lo..hi] 重排到第 k 位，
        /// 其前不大于、其后不小于第 k 项（按包围盒中心在 <paramref name="axis"/> 上的坐标）。每轮先把首、中、末三项按坐标两两比较交换成升序，中项为枢轴；
        /// 区间不超过 3 项时即已就位；否则枢轴换到倒数第二位，左指针自首项后向右找第一个不小于枢轴的项，右指针自倒数第二位向左找第一个不大于枢轴的项
        /// （右指针不越过左指针），未相遇则交换后继续；相遇后把枢轴换回左指针处，按 k 落在哪侧收缩区间，落在枢轴处即止。排序不稳定，等值项的先后由上述交换决定。
        /// </summary>
        private static void Partition(Merging[] a, int axis, int lo, int hi, int k)
        {
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                long vLo = a[lo].Centroid(axis), vMid = a[mid].Centroid(axis), vHi = a[hi].Centroid(axis);
                if (vLo > vMid)
                {
                    (a[lo], a[mid]) = (a[mid], a[lo]);
                    (vLo, vMid) = (vMid, vLo);
                }

                if (vLo > vHi)
                {
                    (a[lo], a[hi]) = (a[hi], a[lo]);
                    vHi = vLo;
                }

                if (vMid > vHi)
                {
                    (a[mid], a[hi]) = (a[hi], a[mid]);
                    vMid = vHi;
                }

                if (hi <= lo + 2)
                {
                    break;
                }

                long pivot = vMid;
                int i = lo, j = hi - 1;
                (a[mid], a[j]) = (a[j], a[mid]);
                while (true)
                {
                    while (a[++i].Centroid(axis) < pivot)
                    {
                    }

                    while (a[--j].Centroid(axis) > pivot && i < j)
                    {
                    }

                    if (i >= j)
                    {
                        break;
                    }

                    (a[i], a[j]) = (a[j], a[i]);
                }

                (a[i], a[hi - 1]) = (a[hi - 1], a[i]);
                if (k < i)
                {
                    hi = i - 1;
                }
                else if (k == i)
                {
                    break;
                }
                else
                {
                    lo = i + 1;
                }
            }
        }

        /// <summary>
        /// 桶内两两合并〔Lix merge_influence_areas_leaves〕：i 依次与其后各元素配对；与 j 合并成功时把桶末元素移入 j 的位置、桶缩短一格，i 不动、从 i + 1 重新配对；
        /// i 与其后都不能合并时 i 前进。返回桶的新末端。
        /// </summary>
        private int MergeLeaf(int layer, Merging[] a, int begin, int end)
        {
            for (int i = begin; i + 1 < end;)
            {
                bool merged = false;
                for (int j = i + 1; j < end; j++)
                {
                    if (TryMerge(layer, a[i], a[j]))
                    {
                        end--;
                        a[j] = a[end];
                        merged = true;
                        break;
                    }
                }

                if (!merged)
                {
                    i++;
                }
            }

            return end;
        }

        /// <summary>
        /// 相邻两桶合并〔Lix merge_influence_areas_two_sets〕：后桶元素依次找前桶中第一个能与之合并的元素；合并成功时后桶首元素移入其空位、后桶首端后移一格，
        /// 合并结果再与前桶中其后的元素逐个尝试合并（成功者由前桶末元素补位、前桶缩短）。最后把后桶余下元素接到前桶末尾。返回合并后的末端。
        /// </summary>
        private int MergeSets(int layer, Merging[] a, int dstBegin, int dstEnd, int srcBegin, int srcEnd)
        {
            for (int src = srcBegin; src < srcEnd; src++)
            {
                int dst = dstBegin;
                int merged = -1;
                for (; dst < dstEnd; dst++)
                {
                    if (TryMerge(layer, a[dst], a[src]))
                    {
                        merged = dst++;
                        a[src] = a[srcBegin];
                        srcBegin++;
                        break;
                    }
                }

                if (merged < 0)
                {
                    continue;
                }

                while (dst < dstEnd)
                {
                    if (TryMerge(layer, a[merged], a[dst]))
                    {
                        dstEnd--;
                        a[dst] = a[dstEnd];
                    }
                    else
                    {
                        dst++;
                    }
                }
            }

            for (int i = srcBegin; i < srcEnd; i++)
            {
                a[dstEnd++] = a[i];
            }

            return dstEnd;
        }

        /// <summary>
        /// 两元素合并（原版 merge_influence_areas_two_elements 的行为）：优雅与否、最小 XY 与否不同不合并；包围盒外扩半径差后不相交不合并；
        /// 到床与到模型合并时到模型的枝因合并累计的增粗不超过 0.5 mm；两者都不支撑顶盖且离尖端层数都不足落模型最少高度时不合并；
        /// 大半径不能用安全半径而小半径能用时不合并。小半径区按半径差安全外扩后与大半径区求交，交集（内缩 0.025 mm 后）不大于极小面积时不合并。
        /// </summary>
        private bool TryMerge(int layer, Merging dst, Merging src)
        {
            if (dst.State.ToModelGracious != src.State.ToModelGracious || dst.State.UseMinXy != src.State.UseMinXy)
            {
                return false;
            }

            bool dstBigger = CollisionRadius(dst.State) > CollisionRadius(src.State);
            Merging small = dstBigger ? src : dst;
            Merging big = dstBigger ? dst : src;
            long realDelta = Math.Abs(DrawRadius(big.State) - DrawRadius(small.State));
            if (_s.Bambu)
            {
                realDelta = BambuMergeReach(realDelta, DrawRadius(big.State));
            }

            BoundingBox2 sb = small.Box, bb = big.Box;
            if (sb.IsEmpty || bb.IsEmpty
                || sb.Max.X + realDelta < bb.Min.X || bb.Max.X < sb.Min.X - realDelta || sb.Max.Y + realDelta < bb.Min.Y || bb.Max.Y < sb.Min.Y - realDelta)
            {
                return false;
            }

            long increasedToModel = 0;
            bool toBp = dst.State.ToBuildPlate && src.State.ToBuildPlate;
            if (!toBp)
            {
                if (dst.State.ToBuildPlate != src.State.ToBuildPlate)
                {
                    long rdst = DrawRadius(dst.State), rsrc = DrawRadius(src.State);
                    if (dst.State.ToBuildPlate)
                    {
                        if (rsrc < rdst)
                        {
                            increasedToModel = src.State.IncreasedToModelRadius + rdst - rsrc;
                        }
                    }
                    else if (rsrc > rdst)
                    {
                        increasedToModel = dst.State.IncreasedToModelRadius + rsrc - rdst;
                    }

                    if (increasedToModel > _p.MaxToModelRadiusIncreaseNm)
                    {
                        return false;
                    }
                }

                if (!dst.State.SupportsRoof && !src.State.SupportsRoof && Math.Max(src.State.DistanceToTop, dst.State.DistanceToTop) < _p.MinLayersToModel)
                {
                    return false;
                }
            }

            if (!big.State.CanUseSafeRadius && small.State.CanUseSafeRadius)
            {
                return false;
            }

            bool useMin = big.State.UseMinXy && small.State.UseMinXy;
            long smallR = CollisionRadius(small.State);
            PolygonSet collision = _v.Collision(smallR, layer - 1, useMin);
            long step = 2 * (_p.XyNm + smallR - 3);
            PolygonSet Grow(SupportGeo g, PolygonSet a, PolygonSet b) => g.Intersect(TreeGeometry.SafeOffsetInc(g, a, realDelta, collision, step, 0, 0), b);

            PolygonSet intersect = Ops(g => Grow(g, toBp ? small.ToBp : small.ToModel, toBp ? big.ToBp : big.ToModel));
            if (TreeGeometry.Area(intersect) <= TreeGeometry.TinyAreaNm2
                || TreeGeometry.Area(Ops(g => g.Offset(intersect, -25_000, JoinKind.Miter, 1.2))) <= TreeGeometry.TinyAreaNm2)
            {
                return false;
            }

            Point2 newPos = TreeGeometry.NearestInside(intersect, dst.State.NextPosition);
            TreeElementState merged = MergeStates(dst.State, src.State, newPos, layer - 1);
            merged.IncreasedToModelRadius = increasedToModel == 0
                ? Math.Max(dst.State.IncreasedToModelRadius, src.State.IncreasedToModelRadius)
                : increasedToModel;

            PolygonSet influence = Ops(g => TreeGeometry.SafeUnion(g, Grow(g, small.Influence, big.Influence), intersect));
            PolygonSet toModelAreas = PolygonSet.Empty;
            if (toBp && _rests)
            {
                toModelAreas = merged.ToModelGracious
                    ? Ops(g => TreeGeometry.SafeUnion(g, Grow(g, small.ToModel, big.ToModel), intersect))
                    : influence;
            }

            dst.Parents.AddRange(src.Parents);
            dst.State = merged;
            dst.Influence = influence;
            dst.ToBp = PolygonSet.Empty;
            dst.ToModel = PolygonSet.Empty;
            if (toBp)
            {
                dst.ToBp = intersect;
                if (_rests)
                {
                    dst.ToModel = toModelAreas;
                }
            }
            else
            {
                dst.ToModel = intersect;
            }

            dst.SetBox(dst.Influence, dst.ToBp, dst.ToModel);
            return true;
        }

        /// <summary>
        /// Bambu 版合并伸展上限〔照 Bambu TreeSupport3D.cpp〕：小枝按半径差外扩去够大枝时的外扩量
        /// = min(半径差, max(min(2·M, ⌊0.75·R_大⌋), ⌊l/2⌋, 半径差 − 60·M))，M = min(M_f, 10 mm)。包围盒预判与安全外扩都用它。
        /// </summary>
        private long BambuMergeReach(long realDelta, long bigRadius)
        {
            long move = Math.Min(_p.MoveFastNm, 10_000_000);
            long reach = Math.Min(2 * move, (long)(0.75 * bigRadius));
            reach = Math.Max(reach, _p.LineWidthNm / 2);
            reach = Math.Max(reach, realDelta - (2 * 30 * move));
            return Math.Min(reach, realDelta);
        }

        private TreeElementState MergeStates(TreeElementState a, TreeElementState b, Point2 next, int layer)
        {
            var o = new TreeElementState
            {
                NextPosition = next,
                Layer = layer,
                UseMinXy = a.UseMinXy || b.UseMinXy,
                SupportsRoof = a.SupportsRoof || b.SupportsRoof,
                DontMoveUntil = Math.Max(a.DontMoveUntil, b.DontMoveUntil),
                CanUseSafeRadius = a.CanUseSafeRadius || b.CanUseSafeRadius,
                EffectiveRadiusHeight = Math.Max(a.EffectiveRadiusHeight, b.EffectiveRadiusHeight),
                DistanceToTop = Math.Max(a.DistanceToTop, b.DistanceToTop),
                ToBuildPlate = a.ToBuildPlate && b.ToBuildPlate,
                ToModelGracious = a.ToModelGracious && b.ToModelGracious,
            };
            o.SetPendingRoof(Math.Max(a.MissingRoofLayers, b.MissingRoofLayers), Math.Max(a.RoofRecoveryDepth, b.RoofRecoveryDepth));
            if (a.TargetHeight > b.TargetHeight)
            {
                o.TargetHeight = a.TargetHeight;
                o.TargetPosition = a.TargetPosition;
            }
            else
            {
                o.TargetHeight = b.TargetHeight;
                o.TargetPosition = b.TargetPosition;
            }

            double foot = _p.BuildPlateRadiusIncreasePerLayerNm - _p.RadiusIncreasePerLayerNm;
            if (_p.BuildPlateRadiusIncreasePerLayerNm > 0 && foot > 0)
            {
                long inc = Math.Abs(Math.Max(CollisionRadius(a), CollisionRadius(b)) - CollisionRadius(o));
                o.FootIncreases = inc / foot;
            }

            IncreaseSettings la = a.LastIncrease, lb = b.LastIncrease;
            o.LastIncrease = new IncreaseSettings(
                (AvoidanceKind)Math.Min((int)la.Type, (int)lb.Type), Math.Min(la.Speed, lb.Speed), la.IncreaseRadius || lb.IncreaseRadius,
                la.UseMinDistance && lb.UseMinDistance, la.Move || lb.Move);
            return o;
        }

        private static long CeilDiv(long a, long b) => b <= 0 ? 0 : (a + b - 1) / b;
    }
}
