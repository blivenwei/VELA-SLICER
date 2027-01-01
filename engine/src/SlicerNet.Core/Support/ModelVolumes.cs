using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.Region.Clipper;
using SlicerNet.Core.Geo.Simplification;

namespace SlicerNet.Core.Support;

public enum AvoidanceKind : byte
{
    Slow = 0,
    FastSafe = 1,
    Fast = 2,
}

/// <summary>
/// 模型体积的参数。长度为 nm。由 <see cref="From"/> 从有机树参数取得；<see cref="CheckpointInterval"/>、<see cref="KeepAll"/> 与 <see
/// cref="AvoidanceBudgetBytes"/> 只影响缓存的驻留，不影响任何结果。
/// <see cref="AvoidanceBudgetBytes"/> 为避让条目的预算驻留上限 B（字节）；负值表示按本机取（<see cref="AvoidanceBudget.Default"/>）。
/// </summary>
public sealed record ModelVolumeSettings(
    long TipRadiusNm,
    long BranchRadiusNm,
    long XyNm,
    long XyMinNm,
    int TopGapLayers,
    int BottomGapLayers,
    long MoveFastNm,
    long MoveSlowNm,
    long ResolutionNm,
    bool RestsOnModel,
    IReadOnlyList<long> TipRadii,
    int CheckpointInterval = 0,
    bool KeepAll = false,
    long AvoidanceBudgetBytes = -1)
{
    /// <summary>最小 XY 差 δ = xy − xy_min。</summary>
    public long XyDeltaNm => Math.Max(0, XyNm - XyMinNm);

    /// <summary>由有机树参数组装。尖端各层半径 r(dtt, 0)，dtt = 0 … N_tip，供量化阶梯的"可忽略半径"。</summary>
    public static ModelVolumeSettings From(OrganicTreeParameters p, int checkpointInterval = 0, bool keepAll = false)
    {
        ArgumentNullException.ThrowIfNull(p);
        var tip = new long[checked((int)p.TipLayers + 1)];
        for (int d = 0; d < tip.Length; d++)
        {
            tip[d] = p.Radius(d);
        }

        return new ModelVolumeSettings(
            p.TipRadiusNm, p.BranchRadiusNm, p.XyNm, p.XyMinNm, p.TopGapLayers, p.BottomGapLayers, p.MoveFastNm, p.MoveSlowNm, p.ResolutionNm,
            p.RestsOnModel, tip, checkpointInterval, keepAll);
    }
}

/// <summary>
/// 碰撞半径的量化阶梯〔Lix TreeModelVolumes.cpp / .hpp〕。0 → 0；(0, R_0] → R_0；线性段到 1.5 mm（分辨率 0.5 mm），之后每级 × 1.5，截断为整数 nm。
/// 尖端段中按半径函数不会出现的级（"可忽略半径"）跳过，取下一级（偏保守：量化半径只会更大）。
/// </summary>
internal sealed class RadiusLadder
{
    private const long ExponentialThresholdNm = 1_500_000;
    private const long CollisionResolutionNm = 500_000;
    private const double ExponentialFactor = 1.5;

    private readonly long _r0;
    private readonly long _delta;
    private readonly List<long> _ignorable = [];

    internal RadiusLadder(long tipRadiusNm, long branchRadiusNm, long xyDeltaNm, IReadOnlyList<long> tipRadii)
    {
        _r0 = Math.Max(0, tipRadiusNm);
        _delta = Math.Max(0, xyDeltaNm);

        // 尖端段可能出现的量化半径（无忽略表时求）：r(dtt) 与 r(dtt) + δ 两种。
        var possible = new SortedSet<long>();
        foreach (long r in tipRadii)
        {
            possible.Add(Ceil(r));
            possible.Add(Ceil(r + _delta));
        }

        // 从 R_0 起逐级到枝半径，不在上表中的级记为可忽略；逐级取下一级时已用到前面记下的可忽略级。
        for (long r = _r0; r > 0 && r <= branchRadiusNm; r = Ceil(r + 1))
        {
            if (!possible.Contains(r))
            {
                _ignorable.Add(r);
            }
        }
    }

    internal long Delta => _delta;

    /// <summary>量化（不含 δ）。</summary>
    internal long Ceil(long radius)
    {
        if (radius <= 0)
        {
            return 0;
        }

        long o = _r0;
        if (radius > _r0)
        {
            long initial = ExponentialThresholdNm - _r0;
            if (initial > CollisionResolutionNm)
            {
                long steps = (initial + ExponentialThresholdNm - 1) / ExponentialThresholdNm;
                long size = initial / steps;
                o += size;
                for (long s = 0; s < steps; s++)
                {
                    if (o >= radius && !Ignored(o))
                    {
                        return o;
                    }

                    o += size;
                }
            }
            else
            {
                o += CollisionResolutionNm;
            }

            while (o < radius || Ignored(o))
            {
                o = Math.Max(o + 1, (long)(o * ExponentialFactor));
            }
        }

        return o;
    }

    /// <summary>量化：取最小 XY 时只量化半径；否则半径加 δ 再量化，半径 0 时为 δ（使零半径碰撞按 xy 而不是 xy_min）〔Lix TreeModelVolumes.hpp〕。</summary>
    internal long Ceil(long radius, bool minXy) => minXy ? Ceil(radius) : radius > 0 ? Ceil(radius + _delta) : _delta;

    /// <summary>仍量化到同一级的最大半径。</summary>
    internal long NextCeil(long radius, bool minXy) => minXy ? Ceil(radius) : Ceil(radius + _delta) - _delta;

    private bool Ignored(long r) => _ignorable.BinarySearch(r) >= 0;
}

/// <summary>
/// 有机树的模型体积〔Lix TreeModelVolumes.cpp〕：碰撞、无孔碰撞、六种避让（三种方式 × 到床 / 到模型）、可落区、墙限制与半径量化。
/// 按原版阶段级行为自写，不逐函数对照。P6s 内部中间结果，<see cref="SupportStage.Execute"/> 不调用。
/// <para>
/// 碰撞项：本物体各层轮廓（层窗口 L − z_b … L + z_t，外扩 r + xy_min，上方各层按层递减）、阻断区 ⊕ r，以及外部障碍 <see cref="ObstacleField"/>
/// （本引擎新增，"只多拦"：床外、停靠区、P2 塔上界占地 ⊕ 2 mm；<see cref="ModelVolumeAssembly.SupportsAvoidOtherInstances"/> 为真时另含
/// 同盘其他物体与本物体其他实例的平移占地 ⊕ xy、其 brim 估计区）。
/// 可落区另减去外部障碍的碰撞，使"到模型的避让"不会因可落区而在外部障碍处开口。
/// </para>
/// <para>
/// 缓存：键为（类别，量化半径，层），第一次查询时生成；按层递推的避让每 K 层存一个检查点（K 缺省 ⌈√层数⌉），查询时从最近的已有层向上补算，
/// 只保留查询层所在的一段。<see cref="ReleaseAbove"/> / <see cref="ReleaseBelow"/> 由扫描方在越过影响范围后调用，释放检查点以外的条目；释放后再查询按同一纯函数重算，
/// 结果逐位相同。全部条目都是输入的纯函数，区域运算经 <see cref="RegionOps"/>（规范输出），与线程数、查询次序无关。
/// 线程安全：可并行查询；每个（类别，半径，层）只算一次。
/// </para>
/// </summary>
public sealed class ModelVolumes
{
    /// <summary>原版碰撞偏置的 miter 限制 1.2〔Lix TreeModelVolumes.cpp〕；可落区下层外扩取原版缺省 3。</summary>
    private const double CollisionMiter = 1.2;
    private const double DefaultMiter = 3.0;

    /// <summary>移动上限扣 2 nm 防舍入；避让分步步长 1.9·max(r, xy_min)、末步不足 0.05 mm 时均摊〔Lix TreeModelVolumes.cpp〕。</summary>
    private const long MoveGuardNm = 2;
    private const double MoveStepFactor = 1.9;
    private const long ShortLastStepNm = 50_000;

    /// <summary>有机树流程的 Clipper1 兼容通道：给出时本实例与使用本实例的生长、成形一律经该通道运算；普通支撑不给（null，现有内核）。</summary>
    internal Clipper1Channel? Clipper1 { get; init; }

    private const long HolefreeSlackNm = 5;

    private enum Category : byte
    {
        Outline = 0,
        OutlineOffset = 1,
        External = 2,
        ExternalOffset = 3,
        Collision = 4,
        Holefree = 5,
        PlaceableRaw = 6,
        Placeable = 7,
        Wall = 8,
        WallMin = 9,
        Avoidance = 16, // + 方式 × 2 + 到模型
    }

    private readonly record struct Key(Category Cat, long Radius, int Layer);

    private readonly ModelVolumeSettings _s;
    private readonly RadiusLadder _ladder;
    private readonly IReadOnlyList<PolygonSet> _outlines;
    private readonly IReadOnlyList<PolygonSet> _blockers;
    private readonly ObstacleField _external;
    private readonly int _n;
    private readonly int _k;
    private readonly long _holefreeLimit;
    private readonly long _moveFast;
    private readonly long _moveSlow;
    private readonly CancellationToken _ct;
    private readonly GeoWorkspacePool _pool = new();
    // 条目按层分桶（没有条目的层为 null）：释放按层整桶丢弃，不必每次遍历全部条目（值只由键决定，结果不变）。
    private readonly ConcurrentDictionary<Key, Lazy<PolygonSet>>?[] _entries;
    private readonly ConcurrentDictionary<Key, PolygonSet> _checkpoints = new();

    // 预算保留的条目：本应按段淘汰的避让条目与扫过释放的碰撞类条目，在预算 B 内记账成功的保留，与检查点同级，不随释放丢弃。
    // 多线程下哪些条目先占满预算取决于完成次序，保留集合可以不同；条目值只由键决定，结果与保留集合无关。
    private readonly ConcurrentDictionary<Key, PolygonSet> _kept = new();
    private readonly long _budget;
    private long _keptBytes;
    private readonly ConcurrentDictionary<(Category, long), object> _seriesLocks = new();

    // 自上次预取以来查询过的避让序列（类别，量化半径）：自上而下扫描时据此后台预取下一段（至多驻留两段）。
    private readonly ConcurrentDictionary<(Category, long), byte> _seriesUsed = new();

    // 轮廓 ⊕ xy_min 按层缓存（定点、平滑、组装的扣除与断言共用）。只由层号决定，不随 ReleaseAbove / ReleaseBelow 释放。
    private readonly ConcurrentDictionary<int, Lazy<PolygonSet>> _outlineClearance = new();

    /// <param name="outlines">本物体参照实例各层轮廓（lslices 口径：同实例各区域组 R^xy 之并，任务坐标），按物体层号。</param>
    /// <param name="blockers">阻断区（同网格，可以更短或为空）。</param>
    /// <param name="external">外部障碍（参照实例坐标系，已并入各实例的平移）。</param>
    /// <param name="settings">参数。</param>
    /// <param name="cancellation">取消；取消或失败时整单失败，不输出部分支撑。</param>
    public ModelVolumes(IReadOnlyList<PolygonSet> outlines, IReadOnlyList<PolygonSet> blockers, ObstacleField external, ModelVolumeSettings settings, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(outlines);
        ArgumentNullException.ThrowIfNull(blockers);
        ArgumentNullException.ThrowIfNull(external);
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.TopGapLayers < 0 || settings.BottomGapLayers < 0 || settings.XyMinNm < 0 || settings.XyNm < settings.XyMinNm || settings.ResolutionNm < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(settings), "model volume settings out of range (S-SUP-002 3.1)");
        }

        if (external.LayerCount != outlines.Count)
        {
            throw new ArgumentException("obstacle field must use the same layer grid as the outlines (D-SUP-001 4d)", nameof(external));
        }

        _s = settings;
        _ladder = new RadiusLadder(settings.TipRadiusNm, settings.BranchRadiusNm, settings.XyDeltaNm, settings.TipRadii);
        _outlines = outlines;
        _blockers = blockers;
        _external = external;
        _n = outlines.Count;
        _entries = new ConcurrentDictionary<Key, Lazy<PolygonSet>>?[_n];
        _k = settings.CheckpointInterval > 0 ? settings.CheckpointInterval : Math.Max(1, (int)Math.Ceiling(Math.Sqrt(Math.Max(1, _n))));
        _holefreeLimit = settings.BranchRadiusNm + settings.XyDeltaNm;
        _moveFast = Math.Max(settings.MoveFastNm - MoveGuardNm, 0);
        _moveSlow = Math.Max(settings.MoveSlowNm - MoveGuardNm, 0);
        _ct = cancellation;
        _budget = settings.KeepAll ? 0 : settings.AvoidanceBudgetBytes >= 0 ? settings.AvoidanceBudgetBytes : AvoidanceBudget.Default;
    }

    /// <summary>预算保留条目（避让与碰撞类）的估计字节数（诊断与内存估计，不进入任何产物）。</summary>
    public long KeptBytes => Interlocked.Read(ref _keptBytes);

    /// <summary>层数（物体层网格）。</summary>
    public int LayerCount => _n;

    /// <summary>检查点间隔 K（不影响结果）。</summary>
    public int CheckpointInterval => _k;

    /// <summary>当前常驻的条目数（检查点另计；供内存估计）。</summary>
    public int ResidentEntries
    {
        get
        {
            int n = 0;
            foreach (ConcurrentDictionary<Key, Lazy<PolygonSet>>? b in _entries)
            {
                n += b?.Count ?? 0;
            }

            return n;
        }
    }

    /// <summary>当前的检查点数。</summary>
    public int ResidentCheckpoints => _checkpoints.Count;

    public long CeilRadius(long radius, bool minXy) => _ladder.Ceil(radius, minXy);

    /// <summary>仍量化到同一级的最大半径。</summary>
    public long RadiusNextCeil(long radius, bool minXy) => _ladder.NextCeil(radius, minXy);

    /// <summary>碰撞：半径 <paramref name="radius"/> 的树枝截面中心不得进入的区域。<paramref name="minXy"/> 为 false 时按 xy（半径加 δ 量化）。</summary>
    public PolygonSet Collision(long radius, int layer, bool minXy)
    {
        CheckLayer(layer);
        return CollisionQ(_ladder.Ceil(radius, minXy), layer);
    }

    /// <summary>
    /// 避让：半径 r 的树枝在本层处于其中时，按移动上限向下走不到床（<paramref name="toModel"/> = false）或不到床也不到可落区（true）。
    /// 第 0 层即碰撞。<see cref="AvoidanceKind.FastSafe"/> 的量化半径不小于枝半径 + δ 时按 <see cref="AvoidanceKind.Fast"/>（再大已无孔）。
    /// </summary>
    public PolygonSet Avoidance(long radius, int layer, AvoidanceKind kind, bool toModel, bool minXy)
    {
        CheckLayer(layer);
        if (layer == 0)
        {
            return Collision(radius, 0, minXy);
        }

        if (toModel && !_s.RestsOnModel)
        {
            throw new InvalidOperationException("avoidance to model requested while support may not rest on the model (S-SUP-002 3.2.3 5)");
        }

        long r = _ladder.Ceil(radius, minXy);
        if (kind == AvoidanceKind.FastSafe && r >= _holefreeLimit)
        {
            kind = AvoidanceKind.Fast;
        }

        return AvoidanceQ(r, layer, kind, toModel);
    }

    /// <summary>
    /// 预算避让（只预热缓存，不影响结果）〔Lix 3bd21e04 TreeModelVolumes.cpp precalculate、calculateAvoidance〕：照原版求"各量化半径用到的最高层"
    /// （自顶向下 dtt = 0 … L_max：r(dtt) + δ、r(dtt) 与 r_min(层) + δ 的量化半径，首次出现的层），再把（半径 × 慢 / 快 / 快且避孔 × 到床 / 到模型）各条避让序列
    /// 并行算到该层。每条序列内部仍逐层递推；缓存值只由键决定，先算后算结果相同。
    /// </summary>
    /// <remarks>
    /// 序列段在后台运行（返回的任务）：调用方随即开始自上而下的扫描，扫描查询某序列时若它仍在后台计算，就在该序列的锁上等它（结果相同）；
    /// 序列按"首次被需要的层"（该序列算到的最高层）从高到低开工。调用方须在使用结果之前、以及退出前等待返回的任务，
    /// 任务的结果是序列段原来会抛出的异常（成功为 null；任务本身不抛出、不进入取消状态），调用方照原样重抛并优先于扫描的异常。
    /// </remarks>
    public System.Threading.Tasks.Task<Exception?> Precalculate(Func<long, long> radiusAt, Func<long, long> recommendedMinRadius, int maxLayer, System.Threading.Tasks.ParallelOptions parallel)
    {
        ArgumentNullException.ThrowIfNull(radiusAt);
        ArgumentNullException.ThrowIfNull(recommendedMinRadius);
        ArgumentNullException.ThrowIfNull(parallel);
        maxLayer = Math.Min(maxLayer, _n - 1);
        if (maxLayer <= 0)
        {
            return System.Threading.Tasks.Task.FromResult<Exception?>(null);
        }

        var until = new Dictionary<long, int>();
        var order = new List<long>();
        void Note(long r, int layer)
        {
            if (until.TryAdd(r, layer))
            {
                order.Add(r);
            }
        }

        for (int dtt = 0; dtt <= maxLayer; dtt++)
        {
            int layer = maxLayer - dtt;
            Note(_ladder.Ceil(radiusAt(dtt), minXy: false), layer);
            Note(_ladder.Ceil(radiusAt(dtt), minXy: true), layer);
            Note(_ladder.Ceil(recommendedMinRadius(layer), minXy: false), layer);
        }

        var tasks = new List<(long R, int Layer, AvoidanceKind Kind, bool ToModel)>();
        foreach (long r in order)
        {
            int layer = until[r];
            if (layer < 1)
            {
                continue;
            }

            foreach (bool toModel in (ReadOnlySpan<bool>)[false, true])
            {
                if (toModel && !_s.RestsOnModel)
                {
                    continue;
                }

                foreach (AvoidanceKind kind in (ReadOnlySpan<AvoidanceKind>)[AvoidanceKind.Slow, AvoidanceKind.FastSafe, AvoidanceKind.Fast])
                {
                    if (kind == AvoidanceKind.FastSafe && r >= _holefreeLimit)
                    {
                        continue; // 与 Fast 同一序列（见 Avoidance）
                    }

                    tasks.Add((r, layer, kind, toModel));
                }
            }
        }

        // 各序列逐层递推时要用的本层碰撞 / 无孔碰撞 / 可落区与下层无关：先逐（类别，半径，层）并行算好，序列内只剩逐层的偏置与并集。缓存值只由键决定，结果不变。
        var warm = new HashSet<(Category Cat, long R, int Layer)>();
        var warmList = new List<(Category Cat, long R, int Layer)>();
        void Warm(Category c, long r, int l)
        {
            if (warm.Add((c, r, l)))
            {
                warmList.Add((c, r, l));
            }
        }

        foreach ((long r, int layer, AvoidanceKind kind, bool toModel) in tasks)
        {
            bool holefree = (kind == AvoidanceKind.Slow || kind == AvoidanceKind.FastSafe) && r < _holefreeLimit;
            Warm(Category.Collision, r, 0);
            for (int j = 1; j <= layer; j++)
            {
                Warm(holefree ? Category.Holefree : Category.Collision, r, j);
                if (toModel)
                {
                    Warm(Category.Placeable, r, j);
                }
            }
        }

        System.Threading.Tasks.Parallel.For(0, warmList.Count, parallel, i =>
        {
            (Category c, long r, int l) = warmList[i];
            _ = c switch
            {
                Category.Holefree => HolefreeQ(r, l),
                Category.Placeable => PlaceableQ(r, l),
                _ => CollisionQ(r, l),
            };
        });

        // 序列在后台按"首次被需要的层"从高到低开工（自上而下的扫描先要算到最高层的那些），同层按估计工作量（层数 × 每层内缩步数）从大到小，
        // 逐条派给空闲线程。只改计算先后，缓存值只由键决定，结果不变。预算的查询不计入"查询过的序列"（不作为扫描预取的依据）。
        var schedule = new (int NegLayer, long NegCost, int Index)[tasks.Count];
        for (int i = 0; i < tasks.Count; i++)
        {
            (long r, int layer, AvoidanceKind kind, _) = tasks[i];
            schedule[i] = (-layer, -(long)layer * MoveSteps(kind == AvoidanceKind.Slow ? _moveSlow : _moveFast, r, Clipper1 is not null).Steps, i);
        }

        StableSort.Sort(schedule);
        Exception? Series()
        {
            try
            {
                System.Threading.Tasks.Parallel.ForEach(Partitioner.Create(schedule, EnumerablePartitionerOptions.NoBuffering), parallel, o =>
                {
                    (long r, int layer, AvoidanceKind kind, bool toModel) = tasks[o.Index];
                    _ = AvoidanceQ(r, layer, kind, toModel, record: false);
                });
                return null;
            }
#pragma warning disable CA1031 // 原样交调用方重抛（与同步执行时抛出的异常相同）。
            catch (Exception ex)
#pragma warning restore CA1031
            {
                return ex;
            }
        }

        // 非默认调度器（如独占调度器）下照原样同步执行：后台任务的并行循环要等调用方占着的调度器，会循环等待。
        // 单线程（并行度 1）时也同步执行：后台与扫描只会在序列锁上互相等待，没有可重叠的空闲核。
        bool background = parallel.MaxDegreeOfParallelism != 1
            && (parallel.TaskScheduler is null || parallel.TaskScheduler == System.Threading.Tasks.TaskScheduler.Default);
        return background ? System.Threading.Tasks.Task.Run(Series) : System.Threading.Tasks.Task.FromResult(Series());
    }

    /// <summary>可落区：半径 r 的树枝可整片落在模型上的位置。不允许落模型时恒为空。</summary>
    public PolygonSet Placeable(long radius, int layer)
    {
        CheckLayer(layer);
        return _s.RestsOnModel ? PlaceableQ(_ladder.Ceil(radius), layer) : PolygonSet.Empty;
    }

    /// <summary>墙限制：本层零半径碰撞 ∩ 下层 r 半径碰撞，禁止影响区在相邻层之间穿过墙。第 0 层退回碰撞（原版同样处理）。<paramref name="minXy"/> 只在 δ &gt; 0 时有区别。</summary>
    public PolygonSet WallRestriction(long radius, int layer, bool minXy)
    {
        CheckLayer(layer);
        if (layer == 0)
        {
            return Collision(radius, 0, minXy);
        }

        minXy &= _ladder.Delta > 0;
        long r = _ladder.Ceil(radius);
        return Get(new Key(minXy ? Category.WallMin : Category.Wall, r, layer), () =>
        {
            PolygonSet upper = CollisionQ(minXy ? 0 : _ladder.Ceil(0, false), layer);
            return Ops(g => g.Simplify(g.Intersect(upper, CollisionQ(r, layer - 1)), _s.ResolutionNm));
        });
    }

    /// <summary>本物体该层轮廓（构造时给出的 lslices，未简化；落模型根部判定用）。</summary>
    internal PolygonSet ModelOutline(int layer)
    {
        CheckLayer(layer);
        return _outlines[layer];
    }

    /// <summary>本层轮廓（未简化）⊕ xy_min（"不穿墙"的口径；定点后的穿墙检查用）。不进缓存，由调用方按层保留。用未简化的轮廓：简化可能削掉轮廓，检查只许多拦。</summary>
    internal PolygonSet OutlineClearance(int layer)
    {
        CheckLayer(layer);
        if (!_outlineClearance.TryGetValue(layer, out Lazy<PolygonSet>? e))
        {
            e = _outlineClearance.GetOrAdd(layer, static (l, self) => new Lazy<PolygonSet>(
                () =>
                {
                    using Clipper1Channel.LayerScope scope = Clipper1Channel.Entry((self, ClearanceTag, l), l);
                    return self.Ops(g => g.Offset(self._outlines[l], self._s.XyMinNm, JoinKind.Miter, CollisionMiter));
                }, LazyThreadSafetyMode.ExecutionAndPublication), this);
        }

        PolygonSet value = e.Value;
        if (Clipper1 is { HasPending: true } c)
        {
            c.Touch((this, ClearanceTag, layer));
        }

        return value;
    }

    /// <summary>本层外部障碍（未外扩半径；床外、停靠区、塔上界 ⊕ 2 mm，障碍场带他实例时另含他实例 ⊕ xy 与 brim 估计区；参照实例坐标；首层法兰扣除与不重叠断言用）。</summary>
    internal PolygonSet ExternalObstacle(int layer)
    {
        CheckLayer(layer);
        return External(layer);
    }

    internal PolygonSet Blocker(int layer)
    {
        CheckLayer(layer);
        return layer < _blockers.Count ? _blockers[layer] : PolygonSet.Empty;
    }

    /// <summary>释放层号大于 <paramref name="layer"/> 的条目（自上而下扫描越过后调用；检查点保留）。<see cref="ModelVolumeSettings.KeepAll"/> 时不释放（调试）。不得与对同一层的查询并发调用。</summary>
    public void ReleaseAbove(int layer) => Release(layer + 1, _n);

    public void ReleaseBelow(int layer) => Release(0, layer);

    // ------------------------------------------------------------ 各类别的生成

    private PolygonSet Outline(int layer) =>
        Get(new Key(Category.Outline, 0, layer), () => Ops(g => g.Simplify(_outlines[layer], _s.ResolutionNm)));

    private PolygonSet OutlineOffset(long r, int layer) =>
        Get(new Key(Category.OutlineOffset, r, layer), () => Ops(g =>
            r + _s.XyMinNm == 0 ? g.Union([Outline(layer)]) : g.OffsetUnionEx(Outline(layer), r + _s.XyMinNm, JoinKind.Miter, CollisionMiter)));

    private PolygonSet External(int layer) => Get(new Key(Category.External, 0, layer), () => Ops(g => _external.At(layer, g)));

    private PolygonSet ExternalOffset(long r, int layer) =>
        Get(new Key(Category.ExternalOffset, r, layer), () => Ops(g => g.Offset(External(layer), r, JoinKind.Miter, CollisionMiter)));

    private PolygonSet CollisionQ(long r, int layer) => Get(new Key(Category.Collision, r, layer), () => Ops(g =>
    {
        int zb = _s.BottomGapLayers, zt = _s.TopGapLayers;
        long xy = _s.XyMinNm;
        var parts = new List<PolygonSet>();
        for (int i = -zb; i <= 0; i++)
        {
            int j = layer + i;
            if (j >= 0 && j < _n)
            {
                parts.Add(OutlineOffset(r, j));
            }
        }

        // 上方 z_t 层按层递减的 XY 距；z_t = 1 时取一半，防止斜下方贴合。截断为整数 nm（原版 double → coord_t）。
        for (int i = 1; i <= zt; i++)
        {
            int j = layer + i;
            if (j < _n)
            {
                long range = (long)(xy - ((i - (zt == 1 ? 0.5 : 0)) * xy / zt));
                parts.Add(g.OffsetUnionEx(Outline(j), r + range, JoinKind.Miter, CollisionMiter));
            }
        }

        if (layer < _blockers.Count)
        {
            parts.Add(g.OffsetUnionEx(_blockers[layer], r, JoinKind.Miter, CollisionMiter));
        }

        return SimplifyKeepExternal(g, g.Union(parts), r, layer);
    }));

    /// <summary>无孔碰撞：枝半径 + δ 量化后的碰撞收回到 r（多留 5 nm，圆角），小于枝半径的孔因此被填上。只对 r &lt; 枝半径 + δ 定义。</summary>
    private PolygonSet HolefreeQ(long r, int layer) => Get(new Key(Category.Holefree, r, layer), () => Ops(g =>
    {
        long big = _ladder.Ceil(_s.BranchRadiusNm, false);
        return SimplifyKeepExternal(g, g.OffsetUnionEx(CollisionQ(big, layer), HolefreeSlackNm - (big - r), JoinKind.Round, DefaultMiter, ArcTolerance), r, layer);
    }));

    /// <summary>
    /// 按分辨率简化后再并入未简化的外部障碍碰撞（ExternalOffset）：简化器不保证结果包含原区域，外部障碍（床外、停靠区、塔，障碍场带他实例时含他实例）只许多拦，
    /// 不得因简化被削掉（可打印区边界的浅缺口被简化掉会放行越界的圆心）。
    /// 没有外部障碍时只简化，与原版存简化结果一致（Clipper1 通道下多一次求并会改变结果）。
    /// </summary>
    private PolygonSet SimplifyKeepExternal(SupportGeo g, PolygonSet set, long r, int layer)
    {
        PolygonSet simplified = g.Simplify(set, _s.ResolutionNm);
        PolygonSet external = ExternalOffset(r, layer);
        return external.Count == 0 ? simplified : g.Union([simplified, external]);
    }

    /// <summary>零半径可落区：Lb = L − z_b − 1 层轮廓 ⊕ xy_min，减去（本层轮廓 ⊕ xy_min）∪ Lb 层阻断区。L ≤ z_b 时为空。</summary>
    private PolygonSet PlaceableRaw(int layer) => Get(new Key(Category.PlaceableRaw, 0, layer), () => Ops(g =>
    {
        int below = layer - _s.BottomGapLayers - 1;
        if (below < 0)
        {
            return PolygonSet.Empty;
        }

        PolygonSet surface = g.Offset(Outline(below), _s.XyMinNm, JoinKind.Miter, DefaultMiter);
        PolygonSet taken = below < _blockers.Count ? g.Union([OutlineOffset(0, layer), _blockers[below]]) : OutlineOffset(0, layer);
        return g.Simplify(g.Difference(surface, taken), _s.ResolutionNm);
    }));

    /// <summary>量化半径 r 的可落区：零半径可落区内缩 r + xy_min + δ；第 0 层为空（原版床外边界为空）。另减去外部障碍的 r 半径碰撞（本引擎新增，原版无外部障碍）。</summary>
    private PolygonSet PlaceableQ(long r, int layer) => Get(new Key(Category.Placeable, r, layer), () => Ops(g =>
    {
        if (layer == 0)
        {
            return PolygonSet.Empty;
        }

        PolygonSet raw = r == 0 ? PlaceableRaw(layer) : g.OffsetUnionEx(PlaceableRaw(layer), -(r + _s.XyMinNm + _ladder.Delta), JoinKind.Miter, CollisionMiter);
        PolygonSet external = ExternalOffset(r, layer);
        return external.Count == 0 ? raw : g.Difference(raw, external);
    }));

    /// <summary>避让：自下而上，本层 = 本层碰撞（慢 / 快且无孔用无孔碰撞）∪（下层避让按移动上限分步内缩，圆角）；到模型的再减可落区；按分辨率简化。按检查点分段补算。</summary>
    private PolygonSet AvoidanceQ(long r, int layer, AvoidanceKind kind, bool toModel, bool record = true)
    {
        var cat = (Category)((int)Category.Avoidance + ((int)kind * 2) + (toModel ? 1 : 0));
        if (record && !_seriesUsed.ContainsKey((cat, r)))
        {
            _seriesUsed.TryAdd((cat, r), 0);
        }

        var key = new Key(cat, r, layer);
        if (TryAvoidance(key, out PolygonSet? hit))
        {
            return hit;
        }

        lock (_seriesLocks.GetOrAdd((cat, r), _ => new object()))
        {
            if (TryAvoidance(key, out hit))
            {
                return hit;
            }

            // 最近的已有层（段内条目或检查点）；没有则从第 0 层（碰撞）起。
            int b = layer - 1;
            PolygonSet? latest = null;
            for (; b >= 1; b--)
            {
                if (TryAvoidance(new Key(cat, r, b), out latest))
                {
                    break;
                }
            }

            if (b < 1)
            {
                b = 0;
                latest = CollisionQ(r, 0);
            }

            bool slow = kind == AvoidanceKind.Slow;
            bool holefree = (slow || kind == AvoidanceKind.FastSafe) && r < _holefreeLimit;
            bool c1 = Clipper1 is not null;
            (int steps, double step, double last) = MoveSteps(slow ? _moveSlow : _moveFast, r, c1);
            int segment = (layer / _k) * _k;
            for (int j = b + 1; j <= layer; j++)
            {
                _ct.ThrowIfCancellationRequested();
                PolygonSet prev = latest!;
                int jj = j;
                PolygonSet next = Ops(g =>
                {
                    using var scope = Clipper1Channel.Entry((this, new Key(cat, r, jj)), jj); // 退回告警记递推到的层，而不是发起查询的层；同一条目重算只计一次
                    PolygonSet current = holefree ? HolefreeQ(r, jj) : CollisionQ(r, jj);
                    PolygonSet a = prev;
                    for (int s = 0; s < steps; s++)
                    {
                        double d = -(s + 1 == steps ? last : step);
                        a = g.Union([current, c1 ? g.OffsetF32(a, (float)d, JoinKind.Round, DefaultMiter, ArcTolerance) : g.Offset(a, RoundNm(d), JoinKind.Round, DefaultMiter, ArcTolerance)]);
                    }

                    if (toModel)
                    {
                        a = g.Difference(a, PlaceableQ(r, jj));
                    }

                    return SimplifyKeepExternal(g, a, r, jj);
                });
                if (j % _k == 0)
                {
                    _checkpoints[new Key(cat, r, j)] = next;
                }

                if (_s.KeepAll || j >= segment)
                {
                    var done = new Lazy<PolygonSet>(next);
                    Bucket(j)[new Key(cat, r, j)] = done;
                }
                else if (j % _k != 0)
                {
                    TryKeep(new Key(cat, r, j), next);
                }

                latest = next;
            }

            return latest!;
        }
    }

    /// <summary>
    /// 分步内缩：步长 1.9·max(r, xy_min)，步数 ⌈移动上限 / 步长⌉（整数截断后求，照原版）；末步不足 0.05 mm 时把前面各步均摊。
    /// 移动上限为 0 或步长为 0 时按一步（原版此时不生成避让或不并入本层碰撞；本引擎至少并入本层碰撞，只多拦）。
    /// <paramref name="singlePrecision"/>（Clipper1 通道）时照原版用单精度求步长、末步与均摊，结果不取整（偏置量以单精度交给库）；否则双精度求、调用方取整到 nm。
    /// </summary>
    private (int Steps, double Step, double Last) MoveSteps(long maxMove, long r, bool singlePrecision)
    {
        if (singlePrecision)
        {
            float stepF = (float)(MoveStepFactor * Math.Max(r, _s.XyMinNm));
            float maxF = maxMove;
            int stepI = (int)stepF;
            if (stepI <= 0 || maxMove <= 0)
            {
                return (1, maxMove, maxMove);
            }

            int stepsF = Math.Max(1, ((int)maxF + stepI - 1) / stepI);
            float lastF = maxF - ((stepsF - 1) * stepF);
            if (lastF < ShortLastStepNm && stepsF > 1)
            {
                stepsF--;
                stepF = maxF / stepsF;
                lastF = stepF;
            }

            return (stepsF, stepF, lastF);
        }

        double step = MoveStepFactor * Math.Max(r, _s.XyMinNm);
        long stepInt = (long)step;
        if (stepInt <= 0 || maxMove <= 0)
        {
            return (1, maxMove, maxMove);
        }

        int steps = (int)Math.Max(1, (maxMove + stepInt - 1) / stepInt);
        double last = maxMove - ((steps - 1) * step);
        if (last < ShortLastStepNm && steps > 1)
        {
            steps--;
            step = (double)maxMove / steps;
            last = step;
        }

        return (steps, step, last);
    }

    /// <summary>清空"查询过的序列"记录（自上而下扫描开始时调用：之前预算阶段查询的序列不作为预取依据）。</summary>
    internal void ResetSeriesUsage() => _seriesUsed.Clear();

    /// <summary>
    /// 后台预取：自上而下扫描到 <paramref name="layer"/> 所在段时，把自上次预取以来查询过的各避让序列在下一段（层 段首 − K … 段首 − 1）的条目从检查点递推算好，
    /// 使扫描进入下一段时不必在序列锁上等待现算。常驻至多为当前段与下一段两段。只预热缓存，条目只由键决定，结果不变。
    /// 下面没有段（段首 ≤ 1）或没有查询过的序列时返回 null。调用方须在扫描结束（含异常退出）前等待返回的任务，且同一时刻至多一个预取任务在运行。
    /// </summary>
    internal System.Threading.Tasks.Task? PrefetchSegmentBelow(int layer, System.Threading.Tasks.ParallelOptions parallel)
    {
        ArgumentNullException.ThrowIfNull(parallel);
        int target = ((layer / _k) * _k) - 1;
        if (target < 1 || _s.KeepAll)
        {
            return null;
        }

        var series = new List<(Category Cat, long R)>();
        foreach ((Category, long) k in _seriesUsed.Keys)
        {
            series.Add(k);
            _seriesUsed.TryRemove(k, out _);
        }

        if (series.Count == 0)
        {
            return null;
        }

        return System.Threading.Tasks.Task.Run(() => System.Threading.Tasks.Parallel.ForEach(series, parallel, s =>
        {
            int code = (int)s.Cat - (int)Category.Avoidance;
            _ = AvoidanceQ(s.R, target, (AvoidanceKind)(code / 2), (code & 1) == 1, record: false); // 预取本身不算"查询过"，免得序列一经预取便永远被预取
        }), _ct);
    }

    // ------------------------------------------------------------ 缓存

    private bool TryAvoidance(Key key, out PolygonSet value)
    {
        if (Volatile.Read(ref _entries[key.Layer]) is { } bucket && bucket.TryGetValue(key, out Lazy<PolygonSet>? e))
        {
            value = e.Value;
            return true;
        }

        if (_checkpoints.TryGetValue(key, out PolygonSet? c) || _kept.TryGetValue(key, out c))
        {
            value = c;
            return true;
        }

        value = PolygonSet.Empty;
        return false;
    }

    /// <summary>预算内记账成功即保留（原子比较交换；超出预算或已有该键时不保留，照现行按段淘汰）。</summary>
    private void TryKeep(Key key, PolygonSet value)
    {
        if (_budget <= 0)
        {
            return;
        }

        long bytes = AvoidanceBudget.EstimateBytes(value);
        long cur = Interlocked.Read(ref _keptBytes);
        while (true)
        {
            if (cur + bytes > _budget)
            {
                return;
            }

            long seen = Interlocked.CompareExchange(ref _keptBytes, cur + bytes, cur);
            if (seen == cur)
            {
                break;
            }

            cur = seen;
        }

        if (!_kept.TryAdd(key, value))
        {
            Interlocked.Add(ref _keptBytes, -bytes);
        }
    }

    private PolygonSet Get(Key key, Func<PolygonSet> compute)
    {
        _ct.ThrowIfCancellationRequested();
        if (IsBudgeted(key.Cat) && _kept.TryGetValue(key, out PolygonSet? kept))
        {
            Touch(key);
            return kept; // 扫过释放时在预算内保留的碰撞类条目（B2）
        }

        PolygonSet value = Bucket(key.Layer).GetOrAdd(key, _ => new Lazy<PolygonSet>(() => Scoped(key, compute), LazyThreadSafetyMode.ExecutionAndPublication)).Value;
        Touch(key);
        return value;
    }

    private void Touch(Key key)
    {
        if (Clipper1 is { HasPending: true } c)
        {
            c.Touch((this, key));
        }
    }

    /// <summary>支撑不重叠断言取用了成形期间预算的障碍（<see cref="SupportAssembly"/> 的 SafetyObstacles）：声明取用了本层外部障碍（body）与轮廓间隙（all）条目，与单线程时断言自己求它们相同。</summary>
    internal void TouchSafetyObstacles(int layer, bool all)
    {
        if (Clipper1 is { HasPending: true } c)
        {
            c.Touch((this, new Key(Category.External, 0, layer)));
            if (all)
            {
                c.Touch((this, ClearanceTag, layer));
            }
        }
    }

    private const string ClearanceTag = "outline_clearance";

    /// <summary>按条目所在层计算（通道退回告警的层号）；退回按条目去重，同一条目被驱逐后重算不再计。</summary>
    private PolygonSet Scoped(Key key, Func<PolygonSet> compute)
    {
        using var scope = Clipper1Channel.Entry((this, key), key.Layer);
        return compute();
    }

    private ConcurrentDictionary<Key, Lazy<PolygonSet>> Bucket(int layer)
    {
        ConcurrentDictionary<Key, Lazy<PolygonSet>>? b = Volatile.Read(ref _entries[layer]);
        if (b is null)
        {
            var fresh = new ConcurrentDictionary<Key, Lazy<PolygonSet>>();
            b = Interlocked.CompareExchange(ref _entries[layer], fresh, null) ?? fresh;
        }

        return b;
    }

    /// <summary>丢弃层 [<paramref name="from"/>, <paramref name="to"/>) 的条目（整桶；检查点保留）。桶里已算好的碰撞、无孔碰撞、可落区条目先按预算保留（与避让条目共用
    /// B）：后续一趟（建树、组装）再查时直接取用，不再重算。</summary>
    private void Release(int from, int to)
    {
        if (_s.KeepAll)
        {
            return;
        }

        for (int l = Math.Max(0, from); l < Math.Min(to, _n); l++)
        {
            if (Volatile.Read(ref _entries[l]) is { } bucket && _budget > 0)
            {
                foreach (KeyValuePair<Key, Lazy<PolygonSet>> kv in bucket)
                {
                    if (IsBudgeted(kv.Key.Cat) && kv.Value.IsValueCreated)
                    {
                        TryKeep(kv.Key, kv.Value.Value);
                    }
                }
            }

            Volatile.Write(ref _entries[l], null);
        }
    }

    /// <summary>扫过释放时按预算保留的碰撞类：碰撞、无孔碰撞、可落区。中间量（轮廓偏置、外部障碍偏置、零半径可落区）不保留。</summary>
    private static bool IsBudgeted(Category c) => c is Category.Collision or Category.Holefree or Category.Placeable;

    private void CheckLayer(int layer)
    {
        if ((uint)layer >= (uint)_n)
        {
            throw new ArgumentOutOfRangeException(nameof(layer), "layer outside the object layer grid (D-SUP-001 4d)");
        }
    }

    private long ArcTolerance => Math.Max(1, _s.ResolutionNm);

    private PolygonSet Ops(Func<SupportGeo, PolygonSet> body)
    {
        GeoWorkspace ws = _pool.Rent();
        try
        {
            return body(new SupportGeo(ws, _ct, Clipper1));
        }
        finally
        {
            _pool.Return(ws);
        }
    }

    private static long RoundNm(double v) => (long)Math.Floor(v + 0.5);
}

/// <summary>避让条目预算驻留的上限 B 与记账。只决定驻留与重算，不影响任何结果。</summary>
internal static class AvoidanceBudget
{
    /// <summary>AppContext 数据名：调用方可把上限改小（字节，整数；只取比缺省小的值）。</summary>
    public const string DataName = "SlicerNet.Support.AvoidanceCacheBytes";

    /// <summary>环境变量：同上（MiB，整数；只取比缺省小的值）。</summary>
    public const string EnvironmentVariable = "SLICERNET_SUPPORT_AVOIDANCE_CACHE_MB";

    private const long Cap = 1L << 30;
    private const long EntryOverhead = 64;
    private const long Fallback = 256L << 20;
    private static readonly Lazy<long> s_default = new(Resolve);

    public static long Default => s_default.Value;

    /// <summary>估计字节数：每条目 64 B（字典节点与键；空结果也计，使保留条数同样受 B 约束）+ 顶点 × 16 B + 环 × 32 B + 多边形 × 48 B（点数组、数组头与多边形对象的近似），不读进程实际内存。</summary>
    internal static long EstimateBytes(PolygonSet set)
    {
        long b = EntryOverhead;
        for (int i = 0; i < set.Count; i++)
        {
            Polygon p = set[i];
            b += 48 + ((1 + p.HoleCount) * 32L) + (p.Outer.Length * 16L);
            for (int h = 0; h < p.HoleCount; h++)
            {
                b += p.Hole(h).Length * 16L;
            }
        }

        return b;
    }

    private static long Resolve()
    {
        long total = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        long b = total > 0 ? Math.Min(Cap, total / 8) : Fallback;
        if (AppContext.GetData(DataName) is { } data && long.TryParse(Convert.ToString(data, System.Globalization.CultureInfo.InvariantCulture), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long bytes) && bytes >= 0)
        {
            b = Math.Min(b, bytes);
        }

        if (long.TryParse(Environment.GetEnvironmentVariable(EnvironmentVariable), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long mb) && mb >= 0)
        {
            b = Math.Min(b, mb >= long.MaxValue >> 20 ? b : mb << 20);
        }

        return b;
    }
}

/// <summary>
/// 支撑几何的区域运算薄封装。未给 <paramref name="clipper1"/> 时（缺省）：经 <see cref="RegionOps"/>，规范输出，空集短路。
/// 给出时（只用于有机树对应原版 TreeSupport3D / TreeModelVolumes 的运算）：并、交、差、偏置、简化照原版 ClipperUtils 口径走
/// Clipper1 兼容通道，不平坦化、不过滤面积，空集只在原版也不过库处短路；库抛异常时在通道上记一次退回（层、运算），改走现有内核。
/// <see cref="OffsetLine"/> 与 <see cref="Infill"/> 不分内核。
/// </summary>
internal readonly struct SupportGeo(GeoWorkspace? workspace, CancellationToken ct, Clipper1Channel? clipper1 = null)
{
    private RegionOptions Ro => new() { Workspace = workspace, CancellationToken = ct };

    private bool C1 => clipper1 is not null;

    public bool IsClipper1 => C1;

    internal Clipper1Channel? Channel => clipper1;

    /// <summary>同一工作区与取消令牌上的填充几何（支撑直线写法复用 Infill 的两圈与遍历图连接）。</summary>
    public Infill.InfillGeometry Infill => new(workspace, ct);

    public PolygonSet Offset(PolygonSet a, long delta, JoinKind join, double miterLimit, long arcTolerance = 1000)
    {
        if (a.Count == 0 || (delta == 0 && !C1)) // Clipper1 通道下偏置量为 0 照原版仍过库
        {
            return a;
        }

        ct.ThrowIfCancellationRequested();
        if (C1 && clipper1!.Try("offset", () => Clipper1Ops.Offset(a, delta, join, miterLimit, arcTolerance)) is { } r)
        {
            return r;
        }

        return RegionOps.Offset(RingInput.FromSet(a), delta, new OffsetOptions { Join = join, MiterLimit = miterLimit, ArcTolerance = arcTolerance, Region = Ro });
    }

    public PolygonSet OffsetF32(PolygonSet a, float delta, JoinKind join, double miterLimit, long arcTolerance = 1000)
    {
        long rounded = (long)Math.Floor(delta + 0.5);
        if (!C1 || a.Count == 0)
        {
            return Offset(a, rounded, join, miterLimit, arcTolerance);
        }

        ct.ThrowIfCancellationRequested();
        if (clipper1!.Try("offset", () => Clipper1Ops.Offset(a, delta, join, miterLimit, arcTolerance)) is { } r)
        {
            return r;
        }

        return rounded == 0 ? a : RegionOps.Offset(RingInput.FromSet(a), rounded, new OffsetOptions { Join = join, MiterLimit = miterLimit, ArcTolerance = arcTolerance, Region = Ro });
    }

    public PolygonSet UnionEx(PolygonSet a)
    {
        if (!C1 || a.Count == 0)
        {
            return a;
        }

        return clipper1!.Try("union_ex", () => Clipper1Ops.UnionEx(a)) ?? RegionOps.Union(RingInput.FromSet(a), FillRule.NonZero, Ro);
    }

    /// <summary>先求并成带孔多边形再逐个偏置（原版 <c>offset(union_ex(·), δ, join, limit)</c>）；现有内核下同 <see cref="Offset"/>。</summary>
    /// <paramref name="exactDelta"/>：原版偏置量为单精度小数时（如 −线宽 / 2.2），Clipper1 通道下改用它，现有内核仍用取整后的 <paramref name="delta"/>。
    public PolygonSet OffsetUnionEx(PolygonSet a, long delta, JoinKind join, double miterLimit, long arcTolerance = 1000, float? exactDelta = null)
    {
        if (!C1 || a.Count == 0)
        {
            return Offset(a, delta, join, miterLimit, arcTolerance);
        }

        ct.ThrowIfCancellationRequested();
        if (clipper1!.Try("offset_ex", () => Clipper1Ops.OffsetUnionEx(a, exactDelta ?? delta, join, miterLimit, arcTolerance)) is { } r)
        {
            return r;
        }

        return delta == 0 ? a : RegionOps.Offset(RingInput.FromSet(a), delta, new OffsetOptions { Join = join, MiterLimit = miterLimit, ArcTolerance = arcTolerance, Region = Ro });
    }

    /// <summary>各环当开折线（首点接到末尾）按平头外扩（原版 <c>offset(to_polylines(·), δ, join, limit)</c>，<c>safe_union</c> 的退路用）。现有内核下按闭合区域外扩，只在未给通道时用。</summary>
    public PolygonSet OffsetRingsAsLines(PolygonSet a, long delta, JoinKind join, double miterLimit)
    {
        if (a.Count == 0)
        {
            return a;
        }

        if (C1 && clipper1!.Try("offset_polylines", () => Clipper1Ops.OffsetRingsAsPolylines(a, delta, join, miterLimit)) is { } r)
        {
            return r;
        }

        return Offset(a, delta, join, miterLimit);
    }

    /// <summary>裁剪体预裁的包围盒外扩量：100 nm〔Lix：`diff_clipped` / `intersection_clipped` 取主体包围盒外扩 SCALED_EPSILON〕。</summary>
    internal const long TrimMarginNm = 100;

    /// <summary>先把 <paramref name="b"/> 按 <paramref name="a"/> 的包围盒预裁再求差（照原版 `diff_clipped`）。预裁后为空时仍交库对主体求一次规范化（原版 `diff(subject, {})`
    /// 同样过库）。</summary>
    /// <paramref name="safety"/>：原版 <c>ApplySafetyOffset::Yes</c>，裁剪体（预裁后）先外扩 10 nm，只在 Clipper1 通道下生效（现有内核照旧）。
    public PolygonSet DifferenceClipped(PolygonSet a, PolygonSet b, bool safety = false)
    {
        if (a.Count == 0 || b.Count == 0)
        {
            return Difference(a, b);
        }

        PolygonSet t = Trim(b, a, TrimMarginNm);
        if (C1 && clipper1!.Try("diff_clipped", () => Clipper1Ops.Boolean(true, a, t, safety)) is { } r)
        {
            return r;
        }

        return t.Count == 0
            ? RegionOps.Union(RingInput.FromSet(a), FillRule.NonZero, Ro)
            : RegionOps.Difference(RingInput.FromSet(a), FillRule.NonZero, RingInput.FromSet(t), FillRule.NonZero, Ro);
    }

    /// <summary>先把 <paramref name="b"/> 按 <paramref name="a"/> 的包围盒预裁再求交（照原版 `intersection_clipped`）；预裁后为空时结果为空。</summary>
    public PolygonSet IntersectClipped(PolygonSet a, PolygonSet b, bool safety = false) =>
        a.Count == 0 || b.Count == 0 ? PolygonSet.Empty : Intersect(a, Trim(b, a, TrimMarginNm), safety);

    /// <summary>
    /// 裁剪体按主体包围盒预裁（行为同原版 `clip_clipper_polygons_with_subject_bbox`，自写）：
    /// 包围盒取 <paramref name="subject"/> 各外轮廓、四边外扩 <paramref name="inflate"/>；<paramref name="clip"/> 的外轮廓与各孔分别逐点处理，
    /// 某点与前后两点都在盒外同一侧时丢去该点，其余照原序保留；不足 3 点的环丢弃，外轮廓丢弃时连同其孔丢弃。
    /// 被丢的点与相应边整段在盒外同一侧，盒内几何不变，求差 / 求交结果在几何上不变。
    /// </summary>
    internal static PolygonSet Trim(PolygonSet clip, PolygonSet subject, long inflate)
    {
        if (clip.Count == 0 || subject.Count == 0)
        {
            return clip;
        }

        BoundingBox2 box = BoundingBox2.Empty;
        for (int i = 0; i < subject.Count; i++)
        {
            foreach (Point2 p in subject[i].Outer)
            {
                box = box.Include(p);
            }
        }

        box = new BoundingBox2(new Point2(box.Min.X - inflate, box.Min.Y - inflate), new Point2(box.Max.X + inflate, box.Max.Y + inflate));
        var polys = new List<Polygon>(clip.Count);
        var buf = new List<Point2>();
        var holes = new List<Point2[]>();
        bool changed = false;
        for (int i = 0; i < clip.Count; i++)
        {
            Polygon q = clip[i];
            List<Point2[]> rings = q.Rings(); // [0] 外轮廓，其后为孔
            Point2[]? outer = TrimRing(rings[0], box, buf);
            if (outer is null)
            {
                changed = true;
                continue;
            }

            holes.Clear();
            bool same = ReferenceEquals(outer, rings[0]);
            for (int h = 1; h < rings.Count; h++)
            {
                Point2[] src = rings[h];
                Point2[]? hole = TrimRing(src, box, buf);
                same &= ReferenceEquals(hole, src);
                if (hole is not null)
                {
                    holes.Add(hole);
                }
            }

            changed |= !same;
            polys.Add(same ? q : Polygon.CreateTrusted(outer, [.. holes]));
        }

        if (!changed)
        {
            return clip;
        }

        return polys.Count == 0 ? PolygonSet.Empty : PolygonSet.CreateTrusted([.. polys], null);
    }

    internal static Point2[]? TrimRing(Point2[] src, BoundingBox2 box, List<Point2> buf)
    {
        int n = src.Length;
        if (n < 3)
        {
            return null;
        }

        buf.Clear();
        int prev = Side(src[n - 1], box), cur = Side(src[0], box);
        for (int k = 0; k < n - 1; k++)
        {
            int next = Side(src[k + 1], box);
            if (cur == 0 || (prev & cur & next) == 0)
            {
                buf.Add(src[k]);
                prev = cur;
            }

            cur = next;
        }

        // 末点的后继是保留下来的首点（首点也被丢时没有输出，不补末点）。
        if (buf.Count > 0 && (cur == 0 || (prev & cur & Side(buf[0], box)) == 0))
        {
            buf.Add(src[n - 1]);
        }

        if (buf.Count < 3)
        {
            return null;
        }

        return buf.Count == n ? src : [.. buf];
    }

    private static int Side(Point2 p, BoundingBox2 box) =>
        (p.X < box.Min.X ? 1 : 0) | (p.X > box.Max.X ? 2 : 0) | (p.Y > box.Max.Y ? 4 : 0) | (p.Y < box.Min.Y ? 8 : 0);

    public PolygonSet OffsetLine(Point2[] line, long delta)
    {
        ct.ThrowIfCancellationRequested();
        return RegionOps.OffsetPolylines(PolylineInput.FromLines([line]), delta, EndKind.Butt,
            new OffsetOptions { Join = JoinKind.Square, Region = Ro, ArcSide = ArcSide.Circumscribed });
    }

    public PolygonSet Intersect(PolygonSet a, PolygonSet b, bool safety = false)
    {
        if (a.Count == 0 || b.Count == 0)
        {
            return PolygonSet.Empty;
        }

        if (C1 && clipper1!.Try("intersection", () => Clipper1Ops.Boolean(false, a, b, safety)) is { } r)
        {
            return r;
        }

        return RegionOps.Intersection(RingInput.FromSet(a), FillRule.NonZero, RingInput.FromSet(b), FillRule.NonZero, Ro);
    }

    public PolygonSet Difference(PolygonSet a, PolygonSet b, bool safety = false)
    {
        if (a.Count == 0 || (b.Count == 0 && !C1))
        {
            return a;
        }

        if (C1 && clipper1!.Try("diff", () => Clipper1Ops.Boolean(true, a, b, safety)) is { } r)
        {
            return r;
        }

        return b.Count == 0 ? a : RegionOps.Difference(RingInput.FromSet(a), FillRule.NonZero, RingInput.FromSet(b), FillRule.NonZero, Ro);
    }

    public PolygonSet Union(IReadOnlyList<PolygonSet> sets)
    {
        if (C1 && clipper1!.Try("union", () => Clipper1Ops.Union(sets)) is { } r)
        {
            return r;
        }

        var rings = new List<Point2[]>();
        PolygonSet? only = null;
        int nonEmpty = 0;
        foreach (PolygonSet s in sets)
        {
            if (s.Count > 0)
            {
                only = s;
                nonEmpty++;
                AddRings(rings, s);
            }
        }

        return nonEmpty switch
        {
            0 => PolygonSet.Empty,
            1 => only!,
            _ => RegionOps.Union(RingInput.FromRings(rings), FillRule.NonZero, Ro),
        };
    }

    public PolygonSet UnionRings(List<Point2[]> rings)
    {
        if (rings.Count == 0)
        {
            return PolygonSet.Empty;
        }

        if (C1 && clipper1!.Try("union", () => Clipper1Ops.UnionRings(rings)) is { } r)
        {
            return r;
        }

        return RegionOps.Union(RingInput.FromRings(rings), FillRule.NonZero, Ro);
    }

    /// <summary>按容差简化（本仓库拓扑保持简化；原版为 Douglas–Peucker `polygons_simplify`，容差同为 <c>resolution</c>）。容差 0 时不变；不足 3 点的环丢弃后重新求并。</summary>
    public PolygonSet Simplify(PolygonSet set, long tolerance)
    {
        if (set.Count == 0 || tolerance <= 0)
        {
            return set;
        }

        if (C1 && clipper1!.Try("simplify", () => Clipper1Ops.Simplify(set, tolerance, strictlySimple: false)) is { } c1)
        {
            return c1;
        }

        var rings = new List<Point2[]>();
        AddRings(rings, set);
        var elements = new SimplifyElement[rings.Count];
        for (int i = 0; i < elements.Length; i++)
        {
            elements[i] = SimplifyElement.Ring(rings[i]);
        }

        IReadOnlyList<Point2[]> simplified = PolylineSimplifier.Simplify(elements, Math.Min(tolerance, 10_000_000), null, ct).Elements;
        var kept = new List<Point2[]>(simplified.Count);
        foreach (Point2[] r in simplified)
        {
            if (r.Length >= 3)
            {
                kept.Add(r);
            }
        }

        return UnionRings(kept);
    }

    private static void AddRings(List<Point2[]> rings, PolygonSet s)
    {
        for (int i = 0; i < s.Count; i++)
        {
            rings.AddRange(s[i].Rings());
        }
    }
}
