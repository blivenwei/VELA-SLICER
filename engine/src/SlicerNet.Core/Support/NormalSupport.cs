using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Core.Config;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Pipeline;
using SlicerNet.Core.Slicing;
using LayerAreas = SlicerNet.Core.Support.SupportCommon.LayerAreas;

namespace SlicerNet.Core.Support;

/// <summary>
/// 普通支撑（grid，同步层高）的整盘生成与组装。P2 只放行 normal(auto) + grid、同步层高。
/// 每个复用组：顶部接触、底部接触、中间层与基体（<see cref="SupportStage.BuildNormalLayers"/>）→ 按原版 generate_interface_layers 的普通支撑窗口投影界面 / 过渡
/// 〔Lix SupportCommon.cpp〕→ 外部障碍裁剪 → 首层法兰 → 不重叠断言（失败 70）→ 输出 → 出线；再按组内实例平移、跨实例检查（<c>E-SAFETY-REJECT</c>）。
/// 按原版阶段级行为自写，不翻译代码。
/// </summary>
internal static partial class NormalSupport
{
    private const long EpsilonNm = 100;

    private const long UpZToleranceNm = 10_000;

    /// <summary>原版按物体裁剪时尖尾与非 Z 重叠层的 XY 距 0.2 mm〔Lix SupportMaterial.cpp〕。</summary>
    private const long TrimFloorNm = 200_000;

    private const long SafetyOffsetNm = 10;

    /// <summary>
    /// 界面区的规整（原版按样式〔Lix SupportCommon.cpp〕）：grid 为 <c>union_safety_offset</c>（外扩 10 nm、斜接 3）；
    /// snug 为闭运算（方角外扩 d + r 再内缩 d）后以 d 向外平滑，d = 1.5 × 界面流线距，r = 界面流线距 / 顶部或底部界面密度（<paramref name="mirror"/>）。
    /// </summary>
    private static PolygonSet RegularizeInterface(SupportGeo g, List<PolygonSet> parts, bool snug, long spacing, long mirror)
    {
        if (parts.Count == 0)
        {
            return PolygonSet.Empty;
        }

        PolygonSet u = g.Union(parts);
        if (u.Count == 0)
        {
            return u;
        }

        if (!snug)
        {
            return g.Offset(u, SafetyOffsetNm, JoinKind.Miter, 3.0);
        }

        long d = (long)(1.5 * spacing);
        PolygonSet closed = g.Offset(g.Offset(u, d + mirror, JoinKind.Square, 3.0), -d, JoinKind.Square, 3.0); // 方角不用斜接限
        var rings = new List<Point2[]>();
        for (int i = 0; i < closed.Count; i++)
        {
            rings.AddRange(closed[i].Rings());
        }

        return g.UnionRings(Geo.Simplification.OutwardSmoothing.Smooth(rings, d));
    }

    /// <summary>界面规整的镜像线距 r = 线距 / 密度（密度为 0 时取线距，同有机树）。</summary>
    private static long InterfaceMirror(long spacing, double density) => density > 0 ? (long)(spacing / density) : spacing;

    internal sealed record ObjectSettings(
        CommonSupportParameters Common,
        NormalContactSettings Contacts,
        NormalLayerSettings Layers,
        SupportPathSettings Paths,
        long BrimObjectGapNm,
        BrimZoneMode Brim,
        int SupportFilament,
        int InterfaceFilament)
    {
        public FilamentId? BaseFilament => SupportFilament > 0 ? FilamentId.FromConfigExtruder(SupportFilament) : null;

        /// <summary><c>support_interface_loop_pattern</c>：顶部接触层出接触环（<see cref="ContactLoops"/>）。</summary>
        public bool InterfaceLoops { get; init; }

        public FilamentId? InterfaceFilamentId => InterfaceFilament > 0 ? FilamentId.FromConfigExtruder(InterfaceFilament) : null;

        /// <summary>不重叠断言的本物体 XY 距：原版按物体裁剪时同层（Z 重叠）用 <c>support_object_xy_distance</c>，与尖尾相交的岛用 0.2 mm，取两者较小者（方角，与裁剪同一口径）。</summary>
        public long AssertXyNm => Math.Max(0, Math.Min(Common.XyDistanceNm, TrimFloorNm));
    }

    /// <summary>P5 / P6 的上游结果与按区域视图（底部接触用区域顶面、厚桥裁剪用底桥填充面与悬垂墙）。</summary>
    internal sealed record Upstream(
        UnitSlot<Walls.WallUnitResult>[] P5,
        UnitSlot<Infill.InfillUnitResult>[] P6,
        Func<RegionConfigRef, ConfigView> Walls,
        Func<RegionConfigRef, ConfigView> Infill);

    /// <summary>一个复用组的结果：参照实例坐标的支撑层与低于首层而丢弃的悬垂。</summary>
    internal sealed record GroupResult(SupportReuseGroup Group, List<SupportLayer> Layers, List<(int Layer, double AreaMm2)> Dropped)
    {
        /// <summary>不重叠断言在生产中削过的层（严格模式恒为空；ADR-057 4.2 <c>E-SELFCHECK.support_overlap</c>）。</summary>
        internal IReadOnlyList<SupportOverlapTrim> Trimmed { get; init; } = [];
    }

    private static List<Point2[]> ClipLoops(GeoWorkspacePool pool, List<Point2[]> lines, PolygonSet region, bool inside, System.Threading.CancellationToken ct)
    {
        GeoWorkspace ws = pool.Rent();
        try
        {
            Infill.InfillGeometry g = new SupportGeo(ws, ct).Infill;
            return inside ? g.ClipLinesInside(lines, region) : g.ClipLinesOutside(lines, region);
        }
        finally
        {
            pool.Return(ws);
        }
    }

    /// <summary>整盘结果：支撑计划与各组的丢弃悬垂（告警由调用方写）。</summary>
    internal sealed record PlateResult(SupportPlan Plan, List<GroupResult> Groups);

    /// <summary>整盘：<paramref name="settingsFor"/> 给出各物体的设置（不开支撑为 null）。失败或取消时抛出、不返回部分结果；断言失败为内部错误（70），跨实例重叠为 <c>E-SAFETY-REJECT</c>。</summary>
    internal static PlateResult BuildPlate(
        SliceStageOutput p3, ReadOnlySpan<UnitSlot<SliceUnitResult>> p4, Upstream up, Func<ObjectIndex, ObjectSettings?> settingsFor, ModelVolumeEnvironment env,
        ParallelOptions parallel)
    {
        ArgumentNullException.ThrowIfNull(p3);
        ArgumentNullException.ThrowIfNull(up);
        ArgumentNullException.ThrowIfNull(settingsFor);
        ArgumentNullException.ThrowIfNull(env);
        ArgumentNullException.ThrowIfNull(parallel);
        var objects = new SortedSet<int>();
        LayerPlan plan = p3.Plan.Layers;
        for (int r = 0; r < plan.GroupCount; r++)
        {
            objects.Add(plan.GroupKey(new RegionGroupId(r)).ObjectIndex.Value);
        }

        var groups = new List<GroupResult>();
        var footprints = new Dictionary<(int Obj, int Inst), List<(SupportLayer Layer, PolygonSet Foot)>>();
        var instances = new List<InstanceSupport>();
        foreach (int ov in objects)
        {
            var obj = new ObjectIndex(ov);
            if (settingsFor(obj) is not ObjectSettings os)
            {
                continue;
            }

            foreach (SupportReuseGroup group in ModelVolumeAssembly.ReuseGroups(p3, obj))
            {
                if (BuildGroup(p3, p4, up, group, os, env, parallel) is not GroupResult gr)
                {
                    continue;
                }

                groups.Add(gr);
                OrganicSupport.AddCopies(group, gr.Layers, OrganicSupport.PathFootprints(gr.Layers, parallel), instances, footprints);
            }
        }

        return new PlateResult(OrganicSupport.Place(p3, p4, env, instances, footprints, parallel.CancellationToken), groups);
    }

    /// <summary>一个复用组（参照实例坐标）。参照实例没有层时 null；没有顶部接触时为空层表。</summary>
    internal static GroupResult? BuildGroup(
        SliceStageOutput p3, ReadOnlySpan<UnitSlot<SliceUnitResult>> p4, Upstream up, SupportReuseGroup group, ObjectSettings os, ModelVolumeEnvironment env,
        ParallelOptions parallel)
    {
        ArgumentNullException.ThrowIfNull(group);
        ArgumentNullException.ThrowIfNull(os);
        CancellationToken ct = parallel.CancellationToken;
        if (SupportStage.InstanceSlices(p3, p4, group.ObjectIndex, group.Reference, ct) is not (LayerSet grid, PolygonSet[] slices))
        {
            return null;
        }

        // 原版在物体坐标（原点为物体中心）里对齐 grid 格位与出线线位；本引擎取参照实例的锚点 P_I（同 InfillUnit.Anchor）。
        Point2 origin = FrameOrigin(env.Objects[group.ObjectIndex].Instances[group.Reference.Value].Bounds);
        os = os with { Contacts = os.Contacts with { FrameOrigin = origin }, Layers = os.Layers with { FrameOrigin = origin }, Paths = os.Paths with { LineOrigin = origin } };
        // 接触检测用体积切片并入涂装支撑面〔Lix SupportMaterial.cpp SupportAnnotations〕；下面的模型体积只用阻断体。
        SupportVolumeLayers volumes = SupportStage.SliceVolumes(p3.Plan, group.ObjectIndex, group.Reference, ct);
        NormalLayersResult res = SupportStage.BuildNormalLayers(
            p3, p4, up.P5, up.P6, group.ObjectIndex, group.Reference, up.Walls, up.Infill, grid, slices, SupportStage.WithPaint(p3.Plan, volumes, parallel), os.Contacts, os.Layers, parallel);
        var dropped = new List<(int, double)>();
        for (int k = 0; k < res.DroppedBelowFirstLayer.Length; k++)
        {
            PolygonSet d = res.DroppedBelowFirstLayer[k];
            if (d.Count > 0)
            {
                dropped.Add((k, TreeGeometry.Area(d) / 1e12));
            }
        }

        if (res.TopContacts.Count == 0)
        {
            return new GroupResult(group, [], dropped);
        }

        // 外部障碍、首层法兰与断言用的模型体积：只取轮廓、阻断与外部障碍（不求碰撞 / 避让）。他实例按 support_object_xy_distance 外扩，Z 区间按 Z 距层数。
        CommonSupportParameters c = os.Common;
        var vs = new ModelVolumeSettings(
            0, 0, Math.Max(c.XyDistanceNm, os.AssertXyNm), os.AssertXyNm, c.TopGapLayers, c.BottomGapLayers, 0, 0, Math.Max(0, os.Paths.ResolutionNm),
            RestsOnModel: !os.Layers.BuildPlateOnly, TipRadii: [0]);
        ObstacleField field = ModelVolumeAssembly.Obstacles(p3, p4, group, grid, vs, env, ct);
        var v = new ModelVolumes(slices, volumes.Blockers, field, vs, ct);

        List<SupportLayer> assembled;
        List<SupportOverlapTrim> trimmed;
        if (os.Layers.Synced)
        {
            var a = new Assembler(res, v, grid, os, parallel);
            a.Build();
            a.Raft();
            a.Clean();
            a.Flange();
            trimmed = a.AssertSafe();
            assembled = a.Output();
        }
        else
        {
            var a = new FreeAssembler(res, v, grid, os, parallel);
            assembled = a.Run();
            trimmed = a.Trimmed;
        }

        List<SupportLayer> layers = SupportPathPass.Run(assembled, os.Paths, parallel);
        return new GroupResult(group, layers, dropped) { Trimmed = trimmed };
    }

    /// <summary>
    /// 原版物体坐标系在本引擎任务坐标中的原点与物体包围盒（物体坐标）：有原版居中坐标系（<see cref="CentredSliceFrame"/>）时取其整数平移
    /// （实例平移截断 + m_center_offset + 任务平移）与 ±m_size / 2〔Lix PrintObject.cpp〕；否则退回实例锚点 P_I 与实例包围盒。
    /// </summary>
    internal static (Point2 Origin, BoundingBox2 ObjectBox) OriginalFrame(PreparedScene scene, int obj, int inst, BoundingBox2 instanceBounds)
    {
        foreach (PreparedPart part in scene.Parts)
        {
            if (part.ObjectIndex.Value == obj && part.InstanceIndex.Value == inst && part.Kind == ScenePartKind.Printable && part.Mesh.Frame is CentredSliceFrame f)
            {
                return (new Point2(f.ShiftX, f.ShiftY), new BoundingBox2(new Point2(-f.SizeX / 2, -f.SizeY / 2), new Point2(f.SizeX / 2, f.SizeY / 2)));
            }
        }

        Point2 o = FrameOrigin(instanceBounds);
        return (o, new BoundingBox2(new Point2(instanceBounds.Min.X - o.X, instanceBounds.Min.Y - o.Y), new Point2(instanceBounds.Max.X - o.X, instanceBounds.Max.Y - o.Y)));
    }

    internal static Point2 FrameOrigin(BoundingBox2 b) => new(
        (long)Numerics.Rounding.HalfUp((Int128)b.Min.X + b.Max.X, 2),
        (long)Numerics.Rounding.HalfUp((Int128)b.Min.Y + b.Max.Y, 2));

    private sealed class Assembler
    {
        /// <summary>筏基的柱子与界面外扩 <c>inflate_factor_fine</c>（N &gt; 1 时 0.5 mm）。</summary>
        internal const long RaftInflateNm = 500_000;

        private readonly NormalLayersResult _r;
        private readonly ModelVolumes _v;
        private readonly ObjectSettings _s;
        private readonly ParallelOptions _parallel;
        private readonly GeoWorkspacePool _pool = new();
        private readonly LayerAreas[] _areas;
        private readonly PolygonSet[] _ownBottom;

        private readonly bool[] _transitionUp;

        // 只有顶部接触的层：该接触层的层底 Z（nm），否则 −1（SupportLayer.ContactOnlyBottomNm）。
        private readonly long[] _contactOnlyBottom;
        private readonly int _n;

        // 支撑层网格：有筏时为筏层（含筏接触层）、物体之下插入的一层（N > 1 且有间隙时）与物体层；_lo 为物体层 0 之前的层数。
        private readonly LayerSpec[] _specs;
        private readonly int _lo;
        private readonly Slicing.RaftPlan? _raft;

        // 物体之下插入层的网格号（N > 1；间隙为 0 时与筏接触层同号），没有时 −1。
        private readonly int _gap;
        private readonly SupportRaftKind[,] _raftKinds;

        // 各层的顶部接触区（支撑熨烫的待熨烫区）；不熨烫时为 null。
        private PolygonSet[]? _iron;

        // 各层的接触环与填充扣除区（support_interface_loop_pattern）；不出环时为 null。
        private List<Point2[]>?[]? _loops;
        private PolygonSet[]? _keepout;

        internal Assembler(NormalLayersResult r, ModelVolumes v, LayerSet grid, ObjectSettings s, ParallelOptions parallel)
        {
            _r = r;
            _v = v;
            _s = s;
            _parallel = parallel;
            _raft = s.Contacts.Raft;
            var specs = new List<LayerSpec>();
            _gap = -1;
            if (_raft is { } raft)
            {
                for (int k = 0; k < raft.Layers; k++)
                {
                    specs.Add(new LayerSpec(k, k > 0 ? raft.Tops[k - 1] : 0, raft.Tops[k], 0));
                }

                if (raft.Layers > 1)
                {
                    _gap = raft.Layers - 1;
                    if (raft.LiftNm - raft.ContactTopNm > EpsilonNm)
                    {
                        _gap = specs.Count;
                        specs.Add(new LayerSpec(specs.Count, raft.InterfaceTopNm, raft.LiftNm, 0));
                    }
                }
            }

            _lo = specs.Count;
            foreach (LayerSpec l in grid.Layers)
            {
                specs.Add(l with { Index = specs.Count });
            }

            _specs = [.. specs];
            _n = _specs.Length;
            _raftKinds = new SupportRaftKind[_n, SupportCommon.Uses.Length];
            _areas = new LayerAreas[_n];
            _ownBottom = new PolygonSet[_n];
            _transitionUp = new bool[_n];
            _contactOnlyBottom = new long[_n];
            for (int k = 0; k < _n; k++)
            {
                _areas[k] = new LayerAreas();
                _ownBottom[k] = PolygonSet.Empty;
                _contactOnlyBottom[k] = -1;
            }
        }

        private PolygonSet Ops(Func<SupportGeo, PolygonSet> body)
        {
            GeoWorkspace ws = _pool.Rent();
            try
            {
                return body(new SupportGeo(ws, _parallel.CancellationToken));
            }
            finally
            {
                _pool.Return(ws);
            }
        }

        private int GridIndex(long printZ)
        {
            int lo = 0, hi = _n - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >>> 1;
                long z = _specs[mid].TopNm;
                if (z < printZ - EpsilonNm)
                {
                    lo = mid + 1;
                }
                else if (z > printZ + EpsilonNm)
                {
                    hi = mid - 1;
                }
                else
                {
                    return mid;
                }
            }

            throw new InvalidOperationException(
                "normal support layer at print_z " + printZ.ToString(System.Globalization.CultureInfo.InvariantCulture) + " nm is off the object layer grid (synced layers; D-SUP-003 3.3a)");
        }

        /// <summary>各网格层上该类层的层厚（同层多片取最后一片；没有为 0）。</summary>
        private long[] PerLayerHeight(List<NormalSupportLayer> layers)
        {
            var result = new long[_n];
            foreach (NormalSupportLayer l in layers)
            {
                if (l.Polygons.Count > 0)
                {
                    result[GridIndex(l.PrintZNm)] = l.HeightNm;
                }
            }

            return result;
        }

        private PolygonSet[] PerLayer(List<NormalSupportLayer> layers, Func<NormalSupportLayer, PolygonSet>? select = null)
        {
            var parts = new List<PolygonSet>[_n];
            foreach (NormalSupportLayer l in layers)
            {
                PolygonSet p = select is null ? l.Polygons : select(l);
                if (p.Count == 0)
                {
                    continue;
                }

                int k = GridIndex(l.PrintZNm);
                (parts[k] ??= []).Add(p);
            }

            var result = new PolygonSet[_n];
            Parallel.For(0, _n, _parallel, k =>
            {
                List<PolygonSet>? p = parts[k];
                result[k] = p is null ? PolygonSet.Empty : p.Count == 1 ? p[0] : Ops(g => g.Union(p));
            });
            return result;
        }

        /// <summary>
        /// 顶部接触、底部接触、基体按网格层号归位；按原版普通支撑窗口投影界面与过渡〔Lix SupportCommon.cpp〕：
        /// 顶部窗口 n_top − 1 + n_tr 层（向上，含本层），其中最远的 n_tr 层（过渡层数不截到 n_top − 1）为过渡；底部窗口 n_bot − 1 层（底部接触之上的层，不含接触层本身），
        /// 其中近处 n_bot − 1 − min(n_trb, n_bot − 1) 层为界面。规整见 <see cref="RegularizeInterface"/>；snug 时顶部投影用接触层的悬垂区。
        /// 底部接触层本身打印为底部接触（原版底部接触层单独出线），从同层界面以外的用途中扣除。
        /// </summary>
        internal void Build()
        {
            PolygonSet[] top = PerLayer(_r.TopContacts);
            PolygonSet[] bottomRaw = PerLayer(_r.BottomContacts);
            Array.Copy(bottomRaw, _ownBottom, _n);
            PolygonSet[] bases = PerLayer(_r.Base);
            CommonSupportParameters c = _s.Common;
            int nTop = c.TopInterfaceLayers, nBot = c.BottomInterfaceLayers;
            // 原版只在有顶部界面层时保存顶部接触层的区域待熨烫（与同层界面合并之前）。
            _iron = _s.Paths.Ironing is not null && nTop > 0 ? top : null;
            if (nTop + nBot == 0)
            {
                long[] topH0 = PerLayerHeight(_r.TopContacts);
                for (int k = 0; k < _n; k++)
                {
                    LayerAreas a = _areas[k];
                    a.Interface = top[k];
                    a.BottomContact = Ops(g => g.Difference(bottomRaw[k], top[k]));
                    a.Base = Ops(g => g.Difference(g.Difference(bases[k], a.Interface), a.BottomContact));
                    if (top[k].Count > 0 && bottomRaw[k].Count == 0)
                    {
                        _contactOnlyBottom[k] = _specs[k].TopNm - topH0[k]; // 没有界面层时接触层本身即只有顶部接触（同自由层高的合层判法）
                    }
                }

                return;
            }

            // 底部接触移到上一层后投影：原版底部接触 print_z ∈ [第 i − n 层顶, 第 i − 1 层顶] 投影到第 i 层（不含接触层本身）。
            var bottom = new PolygonSet[_n];
            var empty = new PolygonSet[_n];
            for (int k = 0; k < _n; k++)
            {
                bottom[k] = k > 0 ? bottomRaw[k - 1] : PolygonSet.Empty;
                empty[k] = PolygonSet.Empty;
            }

            int cfgTop = nTop > 0 ? nTop - 1 : 0;
            int baseTop = nTop > 0 ? c.TopTransitionLayers : 0;
            int windowBot = nBot > 0 ? nBot - 1 : 0;
            int baseBot = Math.Min(c.BottomTransitionLayers, windowBot);
            var window = new SupportCommon.InterfaceWindow(cfgTop + baseTop, baseTop, cfgTop, windowBot, baseBot, windowBot - baseBot, AllTransitionWhenNoOnlyTop: true);
            // snug 向下投影顶部接触的整片悬垂（与相邻层的支撑区无缝相接），grid 投影打印用的接触区。
            bool snug = _s.Contacts.Snug;
            PolygonSet[]? topProjected = snug ? PerLayer(_r.TopContacts, static l => l.OverhangPolygons) : null;
            long spacing = c.InterfaceFlowSpacingNm;
            PolygonSet Regularize(SupportGeo g, List<PolygonSet> parts, long mirror) => RegularizeInterface(g, parts, snug, spacing, mirror);

            var contactOnly = new bool[_n];
            var merged = new PolygonSet[_n];
            for (int k = 0; k < _n; k++)
            {
                merged[k] = PolygonSet.Empty;
            }

            SupportCommon.ProjectInterfaces(
                _areas, top, bottom, bases, empty, empty, window, Regularize,
                InterfaceMirror(spacing, c.TopInterfaceDensity), InterfaceMirror(spacing, c.BottomInterfaceDensity), Ops, _parallel, topProjected, contactOnly, merged);

            // 顶部过渡层有 2 层时，过渡区与"层底 = 第 k + n_top − 1 层层顶"的顶部接触（第 k + n_top 层）相交的层标作 up，即紧贴界面的那层，
            // 按界面角出线；其余过渡层按下一层基体角出线。
            if (baseTop > 1)
            {
                Parallel.For(0, _n, _parallel, k =>
                {
                    int kk = Math.Min(k + cfgTop, _n - 1) + 1;
                    PolygonSet t = _areas[k].Transition;
                    _transitionUp[k] = kk < _n && t.Count > 0 && top[kk].Count > 0 && Ops(g => g.Intersect(t, top[kk])).Count > 0;
                });
            }

            // 原版同层合并，均要求 could_merge（两层非空、层厚差 < ε、bridging 相同；顶部接触与中间层不按桥接，底部接触在非零底距且 thick_bridges 时按桥接）：
            // (1) 顶部接触并入同层界面，不论界面来自顶部还是底部投影（顶部投影的已在 ProjectInterfaces 并入）；
            // (2) 顶 / 底界面都开时底部接触再并入顶部接触，按顶部接触出线；否则底部接触并入底部界面、扣去顶部界面。
            bool bottomBridging = !_s.Layers.ZeroGapBottom && _s.Layers.ThickBridges;
            long[] topH = PerLayerHeight(_r.TopContacts);
            long[] botH = PerLayerHeight(_r.BottomContacts);

            // 原版只有顶部接触的层（同 print_z 没有界面、过渡、底部接触层）：交错写法的界面序号取托层的 + 1。
            for (int k = 0; k < _n; k++)
            {
                if (contactOnly[k] && bottomRaw[k].Count == 0)
                {
                    _contactOnlyBottom[k] = _specs[k].TopNm - topH[k];
                }
            }
            Parallel.For(0, _n, _parallel, k =>
            {
                LayerAreas a = _areas[k];
                bool topHere = nTop > 0 && top[k].Count > 0 && Math.Abs(topH[k] - _specs[k].ThicknessNm) < EpsilonNm;
                if (topHere && a.BottomContact.Count > 0)
                {
                    PolygonSet bc = a.BottomContact;
                    merged[k] = Ops(g => g.Union([merged[k], bc]));
                    a.Interface = Ops(g => SupportCommon.MergeSameLayer(g, a.Interface, a.BottomContact));
                    a.BottomContact = PolygonSet.Empty;
                    a.Transition = Ops(g => g.Difference(a.Transition, a.Interface));
                    a.Base = Ops(g => g.Difference(a.Base, a.Interface));
                }

                PolygonSet raw = bottomRaw[k];
                if (raw.Count == 0)
                {
                    return;
                }

                if (topHere && nBot > 0 && !bottomBridging && Math.Abs(topH[k] - botH[k]) < EpsilonNm)
                {
                    merged[k] = Ops(g => g.Union([merged[k], raw]));
                    a.Interface = Ops(g => SupportCommon.MergeSameLayer(g, a.Interface, raw));
                    a.Transition = Ops(g => g.Difference(a.Transition, a.Interface));
                    a.Base = Ops(g => g.Difference(a.Base, a.Interface));
                    _ownBottom[k] = PolygonSet.Empty;
                    return;
                }

                PolygonSet own = Ops(g => g.Difference(raw, a.Interface));
                // 原版 bottom_contact_layer.merge(interface_layer)（底部界面）；合并外扩的 10 nm 不进同层界面区（各用途互不相交）。
                a.BottomContact = Ops(g => g.Difference(SupportCommon.MergeSameLayer(g, own, a.BottomContact), a.Interface));
                a.Transition = Ops(g => g.Difference(a.Transition, a.BottomContact));
                a.Base = Ops(g => g.Difference(a.Base, a.BottomContact));
            });

            if (_s.InterfaceLoops && nTop > 0)
            {
                Loops(top, merged);
            }
        }

        /// <summary>
        /// 接触环（support_interface_loop_pattern）〔Lix 3bd21e04 SupportCommon.cpp，只在有顶部界面层时〕：每个有顶部接触的层按接触区与其悬垂区生成环
        /// （<see cref="ContactLoops"/>），界面流线宽；填充扣除区 = 环 ⊕ 1.1 r 减去并入的同层界面 / 底部接触（原版只裁接触层自己的待出线区，并入的部分照常填充）。
        /// </summary>
        private void Loops(PolygonSet[] top, PolygonSet[] merged)
        {
            PolygonSet[] overhang = PerLayer(_r.TopContacts, static l => l.OverhangPolygons);
            long w = _s.Paths.InterfaceLineWidthNm;
            var loops = new List<Point2[]>?[_n];
            var keepout = new PolygonSet[_n];
            Parallel.For(0, _n, _parallel, k =>
            {
                keepout[k] = PolygonSet.Empty;
                if (top[k].Count == 0 || ContactLoops.Generate(top[k], overhang[k], w) is not { } r)
                {
                    return;
                }

                loops[k] = r.Lines;
                PolygonSet rest = merged[k];
                keepout[k] = rest.Count == 0 ? r.Keepout : Ops(g => g.Difference(r.Keepout, rest));
            });
            _loops = loops;
            _keepout = keepout;
        }

        /// <summary>各层各用途减去外部障碍（他物体 / 他实例 ⊕ xy、其 brim 估计、床外、停靠区、塔上界；与有机树同一函数）。原版只按本物体裁剪，已在生成中做。</summary>
        internal void Clean()
        {
            Parallel.For(0, _n, _parallel, k =>
            {
                LayerAreas a = _areas[k];
                if (a.IsEmpty)
                {
                    return;
                }

                PolygonSet ext = External(k);
                if (ext.Count == 0)
                {
                    return;
                }

                foreach (SupportAreaUse u in SupportCommon.Uses)
                {
                    PolygonSet r = a.Get(u);
                    if (r.Count > 0)
                    {
                        a.Set(u, Ops(g => g.Difference(r, ext)));
                    }
                }

                if (_loops?[k] is { Count: > 0 } lines)
                {
                    GeoWorkspace ws = _pool.Rent();
                    try
                    {
                        _loops[k] = new SupportGeo(ws, _parallel.CancellationToken).Infill.ClipLinesOutside(lines, ext);
                    }
                    finally
                    {
                        _pool.Return(ws);
                    }
                }
            });
        }

        /// <summary>网格层 k 的外部障碍：物体层取本层；筏层与物体之下插入的层取物体第 0 层（他物体同样抬升或无筏）。</summary>
        private PolygonSet External(int k) => _v.ExternalObstacle(Math.Max(0, k - _lo));

        /// <summary>
        /// 多层筏的筏基（N &gt; 1）〔Lix SupportCommon.cpp generate_raft_base 筏分支〕：界面区 = 筏接触层、物体之下插入层的界面 / 底部接触 / 过渡区各 ⊕ 0.5 mm（方角）；
        /// 柱子 = 插入层的基体。筏基 = 柱子 ∪ 界面区；第 0 层 = 筏基 ⊕ max(0, <c>raft_first_layer_expansion</c> − 0.5 mm)（斜接）；其后的基层为筏基；
        /// 界面层为界面区，另以 柱子 − 界面区 按基体出线。筏接触层本身不改。
        /// </summary>
        internal void Raft()
        {
            if (_raft is not { Layers: > 1 } raft)
            {
                return;
            }

            int contact = raft.Layers - 1;
            PolygonSet columns = _gap >= 0 ? _areas[_gap].Base : PolygonSet.Empty;
            var parts = new List<PolygonSet>();
            foreach (PolygonSet p in (PolygonSet[])[_areas[contact].Interface, _gap >= 0 ? _areas[_gap].Interface : PolygonSet.Empty,
                _gap >= 0 ? _areas[_gap].BottomContact : PolygonSet.Empty, _gap >= 0 ? _areas[_gap].Transition : PolygonSet.Empty])
            {
                if (p.Count > 0)
                {
                    parts.Add(Ops(g => g.Offset(p, RaftInflateNm, JoinKind.Square, 2.0)));
                }
            }

            PolygonSet iface = parts.Count == 0 ? PolygonSet.Empty : Ops(g => g.Union(parts));
            PolygonSet baseArea = Ops(g => g.Union([columns, iface]));
            PolygonSet columnsOnly = iface.Count == 0 ? columns : Ops(g => g.Difference(columns, iface));
            long firstGrow = Math.Max(0, _s.Common.FirstLayerExpansionNm - RaftInflateNm);
            _areas[0].Base = firstGrow > 0 && baseArea.Count > 0 ? Ops(g => g.Offset(baseArea, firstGrow, JoinKind.Miter, 3.0)) : baseArea;
            _raftKinds[0, Use(SupportAreaUse.Base)] = SupportRaftKind.FirstLayer;
            for (int k = 1; k < contact; k++)
            {
                if (k < raft.BaseLayers)
                {
                    _areas[k].Base = baseArea;
                }
                else
                {
                    _areas[k].Interface = iface;
                    _areas[k].Base = columnsOnly;
                    _raftKinds[k, Use(SupportAreaUse.Interface)] = SupportRaftKind.Interface;
                }

                _raftKinds[k, Use(SupportAreaUse.Base)] = SupportRaftKind.Base;
            }
        }

        private static int Use(SupportAreaUse u) => Array.IndexOf(SupportCommon.Uses, u);

        private List<Point2[]> ClipLoops(List<Point2[]> lines, PolygonSet region, bool inside) =>
            NormalSupport.ClipLoops(_pool, lines, region, inside, _parallel.CancellationToken);

        /// <summary>第 0 层首层法兰与物体 brim 区扣除（与有机树同一函数 <see cref="SupportCommon.Flange"/>；扣除区 = 物体首层 ⊕ 首层间隙 ∪ 外部障碍 ∪ 阻断区）。</summary>
        internal void Flange()
        {
            if (_n == 0 || _raft is { Layers: > 1 })
            {
                return; // 多层筏的第 0 层是筏基（Raft）
            }

            // 单层筏照原版同一分支：第 0 层（筏接触层所在层）的柱子外扩，裁剪口径仍取物体第 0 层；有筏时物体无 brim。
            PolygonSet outline = _v.ModelOutline(0);
            long gap = Math.Max(0, _s.Common.FirstLayerGapNm);
            PolygonSet trim = Ops(g => g.Union([g.Offset(outline, gap, JoinKind.Square, 2.0), _v.ExternalObstacle(0), _v.Blocker(0)]));
            PolygonSet brim = _raft is null ? SupportCommon.BrimZone(outline, _s.Brim, _s.BrimObjectGapNm, Ops) : PolygonSet.Empty;
            SupportCommon.Flange(_areas[0], trim, brim, _s.Common.FirstLayerExpansionNm, _s.Common.FirstLayerLineWidthNm, TreeShaping.RemoveTiny, Ops);
            if (brim.Count > 0 && _loops?[0] is { Count: > 0 } lines)
            {
                _loops[0] = ClipLoops(lines, brim, inside: false); // 接触环同样不进 brim 保留区
            }
        }

        /// <summary>不重叠断言：各层各用途与 本层轮廓 ⊕ xy（方角；首层取 min(首层间隙, xy)）∪ 外部障碍 按 5 µm 容差不重叠。xy 为 <see
        /// cref="ObjectSettings.AssertXyNm"/>（与原版按物体裁剪的最小距同一口径）。严格模式（测试 / CI）违例即抛（失败 70）；生产中（ADR-057 4.2）违例的层减去同一份障碍后继续，
        /// 返回削过的层（<see cref="SupportCommon.EnforceNoOverlap"/>）。</summary>
        internal List<SupportOverlapTrim> AssertSafe() => SupportCommon.EnforceNoOverlap(_n, Violates, Trim, k => _specs[k].TopNm, _parallel);

        /// <summary>断言的障碍：本层轮廓 ⊕ xy（方角）∪ 外部障碍。</summary>
        private PolygonSet Body(int k)
        {
            long xy = SupportCommon.AssertClearanceNm(k == 0, _s.Common.FirstLayerGapNm, _s.AssertXyNm);
            PolygonSet outline = k < _lo ? PolygonSet.Empty : _v.ModelOutline(k - _lo);
            return Ops(g => g.Union([g.Offset(outline, xy, JoinKind.Square, 2.0), External(k)]));
        }

        private bool Violates(int k)
        {
            LayerAreas a = _areas[k];
            if (a.IsEmpty)
            {
                return false;
            }

            PolygonSet body = Body(k);
            return SupportCommon.LayerOverlaps(a, k == 0, body, () => body, body, null, null, OrganicSupportSettings.OverlapToleranceNm);
        }

        /// <summary>生产中的违例层：各用途与接触环（另算的线，不在四种用途里）减去断言的障碍。返回削掉的面积（nm²）。</summary>
        private double Trim(int k)
        {
            PolygonSet body = Body(k);
            double removed = SupportCommon.CutOverlap(_areas[k], k == 0, body, () => body, Ops);
            if (_loops?[k] is { Count: > 0 } lines)
            {
                _loops[k] = ClipLoops(lines, body, inside: false);
            }

            return removed;
        }

        /// <summary>
        /// 物体之下插入层（层底为筏界面层顶）按 Z 重叠分厚度〔Lix SupportCommon.cpp modulate_extrusion_by_overlapping_layers〕：落在筏接触层之上的部分层厚 = 层顶 − 筏接触层顶，
        /// 其余为整层厚。原版先出线后按重叠区切分路径，这里先切区域再各自出线（线位在分界处不同）。
        /// </summary>
        private List<SupportArea> Modulate(List<SupportArea> areas)
        {
            Slicing.RaftPlan raft = _raft!;
            PolygonSet below = _areas[raft.Layers - 1].Interface;
            if (below.Count == 0)
            {
                return areas;
            }

            long h = raft.LiftNm - raft.ContactTopNm;
            var result = new List<SupportArea>(areas.Count * 2);
            foreach (SupportArea a in areas)
            {
                PolygonSet over = Ops(g => g.Intersect(a.Region, below));
                PolygonSet rest = Ops(g => g.Difference(a.Region, below));
                // 接触环按拆出的两块各自裁开，按各块层厚出线（不拆会重复出线）。
                bool loops = a.ContactLoops.Count > 0;
                if (rest.Count > 0)
                {
                    result.Add(a with { Region = rest, ContactLoops = loops ? ClipLoops([.. a.ContactLoops], below, inside: false) : a.ContactLoops });
                }

                if (over.Count > 0)
                {
                    result.Add(a with { Region = over, HeightNm = h, ContactLoops = loops ? ClipLoops([.. a.ContactLoops], below, inside: true) : a.ContactLoops });
                }
            }

            return result;
        }

        internal List<SupportLayer> Output()
        {
            bool bridging = !_s.Layers.ZeroGapBottom && _s.Layers.ThickBridges;
            if (_raft is { } raft)
            {
                _raftKinds[raft.Layers - 1, Use(SupportAreaUse.Interface)] = SupportRaftKind.Contact;
            }

            var layers = new List<SupportLayer>();
            for (int k = 0; k < _n; k++)
            {
                LayerAreas a = _areas[k];
                if (a.IsEmpty)
                {
                    continue;
                }

                var areas = new List<SupportArea>();
                foreach (SupportAreaUse u in SupportCommon.Uses)
                {
                    PolygonSet r = a.Get(u);
                    if (r.Count == 0)
                    {
                        continue;
                    }

                    FilamentId? f = u is SupportAreaUse.Base or SupportAreaUse.Transition ? _s.BaseFilament : _s.InterfaceFilamentId;
                    PolygonSet own = _ownBottom[k];
                    if (u == SupportAreaUse.BottomContact && bridging && own.Count > 0)
                    {
                        // 底部接触层本身按桥接截面出线；投影来的底部界面照常。
                        PolygonSet bridged = Ops(g => g.Intersect(r, own));
                        PolygonSet plain = Ops(g => g.Difference(r, own));
                        if (plain.Count > 0)
                        {
                            areas.Add(new SupportArea(u, plain, f));
                        }

                        if (bridged.Count > 0)
                        {
                            areas.Add(new SupportArea(u, bridged, f) { Bridging = true });
                        }

                        continue;
                    }

                    bool loops = u == SupportAreaUse.Interface && _loops?[k] is { Count: > 0 };
                    areas.Add(new SupportArea(u, r, f)
                    {
                        Raft = _raftKinds[k, Use(u)],
                        TransitionUp = u == SupportAreaUse.Transition && _transitionUp[k],
                        ContactLoops = loops ? _loops![k]! : [],
                        FillKeepout = loops ? _keepout![k] : PolygonSet.Empty,
                    });
                }

                LayerSpec spec = _specs[k];
                layers.Add(new SupportLayer(k, spec.TopNm, spec.ThicknessNm, k == _gap && k != _raft!.Layers - 1 ? Modulate(areas) : areas)
                {
                    ContactOnlyBottomNm = _contactOnlyBottom[k] >= 0 ? _contactOnlyBottom[k] : null,
                    IronArea = _iron?[k] ?? PolygonSet.Empty,
                });
            }

            return layers;
        }
    }
}
