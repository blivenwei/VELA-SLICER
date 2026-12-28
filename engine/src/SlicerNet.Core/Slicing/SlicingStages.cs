using System;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Paths;
using SlicerNet.Core.Pipeline;
using SlicerNet.Core.Pipeline.Warnings;

namespace SlicerNet.Core.Slicing;

/// <summary>零件的逻辑耗材（P1 解析的零件 `extruder` 生效值减 1）。由编排从 ConfigView 提供。</summary>
public interface IPartFilaments
{
    public FilamentId FilamentOf(ObjectIndex obj, PartIndex part);

    /// <summary>零件与所属物体都没写 <c>extruder</c>、走缺省耗材 1 时为 true。此时参照实现在"最后匹配"中匹配不上，a 保持初值 1，PB 的 auto 宽度据此跳过该零件。未实现时按 true 处理。</summary>
    public bool UsesDefault(ObjectIndex obj, PartIndex part) => true;
}

/// <summary>给出区域的配置句柄（`RegionConfigRef`；由编排注入）。</summary>
public interface IRegionConfigResolver
{
    public RegionConfigRef Resolve(RegionGroupKey group, ReadOnlySpan<PartIndex> parts);
}

/// <summary>缺省：全部区域指向运行配置表第 0 项（M4 中同组零件生效配置相同，不同者 P2 判不支持）。</summary>
public sealed class SingleConfigResolver : IRegionConfigResolver
{
    public static SingleConfigResolver Instance { get; } = new();

    public RegionConfigRef Resolve(RegionGroupKey group, ReadOnlySpan<PartIndex> parts) => new(0);
}

/// <summary>
/// P3 的参数。配置值只有两个来源：P3 声明键的 ConfigView（<see cref="SliceParameters.FromView"/>）或测试显式给出；闭运算没有缺省值。
/// P4 的补偿参数不在此处，由 P4 单元从自己的视图取得。<see cref="Engine"/> 只含引擎内部参数 P-4、P-5（不是配置键）。
/// </summary>
public sealed record SliceSettings(SliceParameters Slice, FilamentMap Filaments)
{
    /// <summary>按组 / 头的层高策略；为空时取 <see cref="SliceParameters"/> 的统一层高（M4）。</summary>
    public ILayerHeightPolicy? LayerHeightsOverride { get; init; }

    public SliceOptions Engine { get; init; } = SliceOptions.Default;

    internal ILayerHeightPolicy LayerHeights => LayerHeightsOverride ?? new UniformLayerHeights(Slice.FirstLayerNm, Slice.LayerNm);

    /// <summary>有筏物体（物体下标）的筏规划（P2 求出，P3 照用）；为空时没有筏。</summary>
    public IReadOnlyDictionary<int, RaftPlan>? Rafts { get; init; }

    /// <summary>物体的筏抬升 object_print_z_min（nm）；无筏为 0。</summary>
    internal long RaftLiftOf(ObjectIndex obj) => Rafts is not null && Rafts.TryGetValue(obj.Value, out RaftPlan? r) ? r.LiftNm : 0;

    /// <summary>Z 抗锯齿开着的物体（物体下标）的切片面偏移（nm）：该物体各打印区域中 <c>zaa_enabled</c> 为真者的 <c>zaa_min_z</c> 最小值〔照 Lix
    /// PrintObjectSlice.cpp〕；为空或缺项时该物体照中点切。</summary>
    public IReadOnlyDictionary<int, long>? ZaaSliceOffsets { get; init; }

    /// <summary>物体 <paramref name="obj"/> 的 Z 抗锯齿切片面偏移；没开时为 null。</summary>
    internal long? ZaaOffsetOf(ObjectIndex obj) => ZaaSliceOffsets is not null && ZaaSliceOffsets.TryGetValue(obj.Value, out long v) ? v : null;

    /// <summary>物体层高：有登记的取它，否则为工艺层高。</summary>
    internal long ObjectLayerOf(ObjectIndex obj) => LayerHeightsOverride is ObjectLayerHeights olh ? olh.LayerOf(obj.Value) : Slice.LayerNm;

    /// <summary>多头独立层高的网格规划结果。为 null 或未启用时层规划按单头规则，与 M4 相同。</summary>
    public MultiHead.GridPlan? MultiHead { get; init; }

    /// <summary>所消费的 P2 基础结果身份 <c>GridPlanIdentity</c>；成段身份以它为前缀。M4 为 null。</summary>
    public MultiHead.PlanIdentity? MultiHeadIdentity { get; init; }

    /// <summary>多头独立层高启用时按曲线 / 高度范围求层的层表：物体层高取物体网格 G_o（<see cref="MultiHead.MultiHeadLayering.ObjectLayers"/>），同 P2
    /// 的判定。没有高度范围、曲线、抖动或混色改写时为 null。</summary>
    public ObjectLayerHeights? MultiHeadLayering { get; init; }

    /// <summary>d_min（用到的头中最小的喷嘴直径，nm），供 W-MT-008 的 A_ov = d_min²。M4 为 null。</summary>
    public long? MultiHeadMinNozzleNm { get; init; }

    /// <summary>测试钩子（只供注入门禁）：P4 让出单元在断言之前对最终区域施加的改动（设计不变式 (b) 的注入、运算链上限的边界）。生产路径为 null。</summary>
    internal Func<int, MultiMaterial.TrackedRegion, MultiMaterial.TrackedRegion>? FinalRegionTestHook { get; init; }

    /// <summary>场景路径必须提供；<see cref="SliceScene"/> 路径的零件已带耗材时可为空。</summary>
    public IPartFilaments? PartFilaments { get; init; }

    /// <summary><c>enable_overlap_area_carving</c>（Snapmaker 2.4.2，缺省关）：不同打印区域零件的同层重叠按面积判归属；关时排在后面的零件得（D-CFG-015 2.4）。</summary>
    public bool OverlapAreaCarving { get; init; }

    /// <summary>混色的切片期解析；为 null 时没有虚拟号。非空时零件 / 用途耗材与涂色状态可为虚拟号，区域组照原版按虚拟号单独成组，区域描述逐层换成解析出的物理耗材与头；涂色虚拟通道在 P4 前收缩到物理耗材的区域。</summary>
    internal Mixed.MixedSlicing? Mixed { get; init; }

    /// <summary>槽位式混色开着（P7 按分量出子层路径）；只用于 Z 抗锯齿的入口判。</summary>
    internal bool MixedSlots { get; init; }

    /// <summary>逐层换料：起作用时由 P1 给出，从条目层起区域的墙与各填充用途换成条目耗材（在混色解析之前，可换到虚拟号或混色槽）；为 null 时不换。</summary>
    public LayerToolChanges? ToolChanges { get; init; }

    /// <summary>规划期按头读参数用的物理耗材：虚拟号取代表分量（第一个分量），其余原样。</summary>
    internal FilamentId PlanFilament(FilamentId f) => Mixed?.Representative(f) ?? f;

    public IRegionBoolean Boolean { get; init; } = GeoRegionBoolean.Instance;

    public IRegionOffset Offset { get; init; } = GeoRegionOffset.Instance;

    public IRegionConfigResolver ConfigResolver { get; init; } = SingleConfigResolver.Instance;

    /// <summary>物体值不同于全局的物体的切片参数（物体下标；只换 <c>slicing_mode</c>、<c>slice_closing_radius</c>）；为空或缺项时取 <see cref="Slice"/>。</summary>
    public IReadOnlyDictionary<int, SliceParameters>? ObjectSlice { get; init; }

    /// <summary>物体 <paramref name="obj"/> 的切片参数。</summary>
    internal SliceParameters SliceOf(ObjectIndex obj) =>
        ObjectSlice is not null && ObjectSlice.TryGetValue(obj.Value, out SliceParameters? p) ? p : Slice;

    /// <summary>全局与各物体的切片参数（入口检查逐一查）。</summary>
    internal IEnumerable<SliceParameters> AllSlice() => ObjectSlice is null ? [Slice] : [Slice, .. ObjectSlice.Values];

    /// <summary>P1 的配置组合表。为 null 时修饰体判 <c>E-SLC-UNSUPPORTED-ROLE</c>、全部区域取表项 0；非空时有组合的物体按修饰体剖分，其余物体照原写法。</summary>
    public IRegionCombos? Combos { get; init; }

    /// <summary>多头独立层高时 P3 规划读的悬垂可打印化物体参数（只用其中的锥体四项）；为 null 时 P3 不做细层锥体。只在多头路径由 P3 阶段体按物体所在表项的 P3 视图给出。</summary>
    internal Func<ObjectIndex, RegionParameters>? PlanConeOf { get; init; }

    /// <summary>多头独立层高时 P3 规划给有组合的物体做细层锥体所用的物体参数（开关与角度、孔面积、层高按物体所在表项读，开关关着时也读后三项）；为 null 时 P3 不做组合物体的细层锥体。</summary>
    internal Func<ObjectIndex, RegionParameters>? PlanComboConeOf { get; init; }

    /// <summary>各区域表项的 <c>make_overhang_printable</c>（下标即表项号，P3 视图）；组合物体的细层锥体按区域表项开关。为 null 时按物体参数的开关。</summary>
    internal IReadOnlyList<bool>? PlanConeEntrySwitches { get; init; }

    /// <summary>按区域合层的细层影子规划：只为这些物体建组；为 null 时全部物体。</summary>
    internal IReadOnlySet<int>? OnlyObjects { get; init; }

    /// <summary>按区域合层的结果：其中的实例在多头规划里按区域建组、单元取预算结果；为 null 时没有。</summary>
    internal MultiHead.RegionRunPlan? RegionRuns { get; init; }
}

public sealed record RegionGroupInfo(RegionGroupId Id, RegionGroupKey Key, ToolId Tool, long ZBaseNm, long ZTopNm, LayerSet Layers, PartIndex[] PrintableParts, PartIndex[] NegativeParts);

/// <summary>一段连续"不输出"的层（按实例、按层顶 Z 判定；供 P5a）。</summary>
public sealed record EmptyLayerRun(ObjectIndex ObjectIndex, InstanceIndex InstanceIndex, long FirstTopNm, long LastTopNm, long BottomNm, bool Trailing);

public sealed record UnsectionedComponent(ObjectIndex ObjectIndex, InstanceIndex InstanceIndex, PartIndex PartIndex, int Component, long ZLowNm, long ZHighNm);

/// <summary>P3 规划结果：区域组、<see cref="LayerPlan"/>、每零件的切片器、同伴表。构建后只读，供 P3、P4 单元并发读取。</summary>
public sealed class SlicePlan
{
    internal SlicePlan(PreparedScene scene, SliceSettings settings, List<GroupPlan> groups, LayerPlan layers, PlaneSlicer?[] slicers, List<UncutComponent>?[] uncutByPart, List<UnsectionedComponent> unsectioned)
    {
        Scene = scene;
        Settings = settings;
        Groups = groups;
        Layers = layers;
        Slicers = slicers;
        UncutByPart = uncutByPart;
        Unsectioned = unsectioned;
        Peers = new int[layers.UnitCount][];
        for (int t = 0; t < layers.UnitCount; t++)
        {
            UnitRef u = layers.UnitOfSlot(t);
            int[] peers = layers.SameInstanceSlotsAtTop(u.Group, u.GroupLayer);
            StableSort.Sort(peers);
            Peers[t] = peers;
        }

        UnregisteredWarnings = new List<(WarningCode, WarningLocation, Messages.MessageText)>?[layers.UnitCount];
    }

    public PreparedScene Scene { get; }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<(int Obj, int Inst), Point2> frameOrigins = new();

    /// <summary>原版物体坐标系原点（<see cref="ObjectFrameOrigin"/>）；象脚补偿在该坐标系里做，取整与单精度运算才与原版逐位相同。</summary>
    internal Point2 FrameOrigin(RegionGroupKey key) =>
        frameOrigins.GetOrAdd((key.ObjectIndex.Value, key.Instance.Value), k => ObjectFrameOrigin(Scene, k.Obj, k.Inst));

    /// <summary>
    /// 原版物体坐标系原点在本引擎坐标中的位置：原版各层多边形以物体包围盒（模型零件、实例变换不含平移）的 XY 中心为原点〔照 Lix PrintObject.cpp m_center_offset〕，
    /// 故取本实例全部可打印零件放置后网格包围盒的 XY 中心（向下取整到 nm）。
    /// 与原版的差别：原版按第一个实例的包围盒中心再绕 Z 转到本实例，这里直接取本实例放置后的包围盒，只在同一物体的实例绕 Z 转角不同时可能不同。
    /// </summary>
    internal static Point2 ObjectFrameOrigin(PreparedScene scene, int obj, int inst)
    {
        BoundingBox3 box = BoundingBox3.Empty;
        foreach (PreparedPart part in scene.Parts)
        {
            if (part.ObjectIndex.Value == obj && part.InstanceIndex.Value == inst && part.Kind == ScenePartKind.Printable)
            {
                BoundingBox3 b = part.Mesh.Bounds();
                box = box.Include(b.Min).Include(b.Max);
            }
        }

        return box.IsEmpty ? default : new Point2(box.Min.X + ((box.Max.X - box.Min.X) / 2), box.Min.Y + ((box.Max.Y - box.Min.Y) / 2));
    }

    public SliceSettings Settings { get; }

    /// <summary>层规划：区域组键、层集合、槽位、合并全序。</summary>
    public LayerPlan Layers { get; }

    public IReadOnlyList<RegionGroupInfo> GroupInfos
    {
        get
        {
            var list = new RegionGroupInfo[Groups.Count];
            for (int r = 0; r < list.Length; r++)
            {
                GroupPlan g = Groups[r];
                list[r] = new RegionGroupInfo(new RegionGroupId(r), g.Key, g.Tool, g.ZBase, g.ZTop, g.Layers, Ids(g.Printable), Ids(g.Negative));
            }

            return list;
        }
    }

    public IReadOnlyList<UnsectionedComponent> Unsectioned { get; }

    /// <summary>几何成段结果的身份 <c>SegmentPlanIdentity</c>：多头独立层高启用时由 P3 规划求出，M4 为 null。只在作业内比较，不进规范字节。</summary>
    public MultiHead.PlanIdentity? SegmentIdentity { get; internal init; }

    /// <summary>
    /// 合层跳过的细层层顶：多头独立层高启用时，各组细网格层顶之并减去全部组层集合层顶之并，升序；其余为空。
    /// 原版这些细层仍是物体层，写出时只有层头〔照 Lix GCode.cpp collect_layers_to_print〕。不进规范字节。
    /// </summary>
    public IReadOnlyList<long> HeaderOnlyTopsNm { get; internal init; } = [];

    /// <summary>
    /// 各实例（物体下标，实例下标）的细网格层顶：多头独立层高启用时，该实例各组细网格层顶之并，升序；其余为空表。
    /// 原版每个细层都是物体层，合层跳过的细层上该区域被清空；内部桥判定按细层的下层取支撑〔照 Lix PrintObjectSlice.cpp、PrintObject.cpp〕。不进规范字节。
    /// </summary>
    public IReadOnlyDictionary<(int Obj, int Inst), long[]> FineTopsByInstance { get; internal init; } = new Dictionary<(int, int), long[]>();

    /// <summary>零件的打印区域号与包围盒，P3 规划时一次求出；P4 的同层归属按它与每层面积判胜负（照原版 slices_to_regions），Y(u) 与 P5a 重算、核对读它的静态次序。M4 与多头路径都求。</summary>
    public MultiMaterial.OwnershipTable? Ownership { get; internal init; }

    /// <summary>适用实例（物体下标，实例下标）：多头独立层高下层集合可能不同、且有分属两组的包围盒相交零件对的实例。没有时为 null。</summary>
    internal IReadOnlySet<(int Obj, int Inst)>? OverlapInstances { get; init; }

    /// <summary>适用实例中只跨一个细层的单元的 Π（P3 规划求出）：本组各零件归属之后的截面；没有时为 null（P4 走原写法）。</summary>
    internal IReadOnlyList<(PartIndex Part, MultiMaterial.TrackedRegion Section)>? AttributedPartsOf(int slot)
    {
        UnitRef u = Layers.UnitOfSlot(slot);
        return Groups[u.Group.Value].FineAttributedParts is { } fp ? fp[u.GroupLayer] : null;
    }

    /// <summary>
    /// 多头独立层高时在细层上求出的锥体改动，按实例（物体下标，实例下标）、再按 P4 槽位；P3 规划求出（锥体在成段之前，成段按锥体之后的区域）
    /// 〔照 Lix PrintObjectSlice.cpp：apply_conical_overhang 在 slice_volumes 内，早于 apply_extruder_layer_heights〕。没有这样的实例时为 null。
    /// </summary>
    internal IReadOnlyDictionary<(int Obj, int Inst), Dictionary<int, ConicalOverhang.Delta>>? PlannedCones { get; init; }

    /// <summary>有组合的物体在多头独立层高下：本实例全部组的零件、负体积与修饰体在实例细网格各细层切片高度上的切片器（按场景零件下标），供 P4 在细层上做组合剖分〔照 Lix：slices_to_regions
    /// 在每个细层上分区域〕。没有这样的实例时为 null。</summary>
    internal PlaneSlicer?[]? FineSlicers { get; init; }

    /// <summary>有组合的物体在细层上求出的锥体，按实例、再按细层号：锥体改写过的区域（锥体之后的截面），供 P4 细层剖分换入；该细层没有改动时为 null。没有这样的实例时为 null。</summary>
    internal IReadOnlyDictionary<(int Obj, int Inst), Dictionary<Interlocking.ComboKey, Interlocking.ComboBeam>?[]>? FineComboCones { get; init; }

    /// <summary>
    /// 同 <see cref="FineComboCones"/>，但给出各细层各区域的增量与扣减（锥体之前的起点是归属之后的区域）。收回过的细层上，
    /// P4 细层剖分的区域取 Π 与粗层公共形状，不再是锥体的起点，锥体按增量与扣减施加（同 P4 的 ApplyComboDeltas），而不整块换入。
    /// </summary>
    internal IReadOnlyDictionary<(int Obj, int Inst), Dictionary<Interlocking.ComboKey, ConicalOverhang.ComboDelta>?[]>? FineComboConeDeltas { get; init; }

    /// <summary>
    /// 有组合的物体的细层锥体换算到 P4 槽位（同 <see cref="PlannedCones"/> 的换算）：按实例、再按（实例，层区间）编号最小同伴的槽位、再按区域身份的增量与扣减。
    /// 没有这样的实例时为 null。
    /// </summary>
    internal IReadOnlyDictionary<(int Obj, int Inst), Dictionary<int, Dictionary<Interlocking.ComboKey, ConicalOverhang.ComboDelta>>>? PlannedComboCones { get; init; }

    internal List<GroupPlan> Groups { get; }

    /// <summary>副本单元与其来源（D-PERF-011）；没有可共用的副本时为 null。由 P3 阶段体在规划之后设。</summary>
    internal SliceCopies? Copies { get; set; }

    /// <summary>该区域组不求，取来源的平移：单元运行之前按实例的各趟跳过它。</summary>
    internal bool IsCopy(GroupPlan group) => Copies is not null && Copies.IsCopy(group);

    /// <summary>P4 中发"涂色物体不做 XY 补偿"告警的组（每物体一个）；没有涂色时为 null。由 <see cref="SlicingStages.RegionBody(SlicePlan, IReadOnlyList{SliceRawResult},
    /// Func{RegionGroupKey, RegionParameters})"/> 设。</summary>
    internal HashSet<int>? PaintedXyWarnings { get; set; }

    internal PlaneSlicer?[] Slicers { get; }

    internal List<UncutComponent>?[] UncutByPart { get; }

    /// <summary>每槽位：同一实例、同一 TopNm 的全部槽位（含自身），升序（槽位序在同 TopNm 内即 r 序）。</summary>
    internal int[][] Peers { get; }

    /// <summary>警告码尚未在 WarningRegistry 中登记时，按槽位暂存（每单元只写自己的下标）。</summary>
    internal List<(WarningCode Code, WarningLocation Location, Messages.MessageText Message)>?[] UnregisteredWarnings { get; }

    private PartIndex[] Ids(int[] idx)
    {
        var a = new PartIndex[idx.Length];
        for (int k = 0; k < idx.Length; k++)
        {
            a[k] = Scene.Parts[idx[k]].PartIndex;
        }

        return a;
    }
}

/// <summary>切片模块向阶段注册表提交的 P0、P3、P4 条目与阶段体。阶段体签名与 <see cref="StageExecutor.RunParallel{T}"/> 一致：P3、P4 的单元下标为槽位号 t，合并序为 <see
/// cref="LayerPlan.RankOfSlot"/>。</summary>
public static partial class SlicingStages
{
    public const int LoadStageId = 0;
    public const int ConfigStageId = 10;
    public const int CheckStageId = 20;
    public const int SliceStageId = 30;
    public const int RegionStageId = 40;

    public static StageDescriptor LoadStage { get; } = new(LoadStageId, "P0 load", [], Granularity.PerPart, KeyReadScope.Declared, []);

    public static StageDescriptor SliceStage { get; } = new(
        SliceStageId,
        "P3 slice",
        [new StageEdge(LoadStageId, EdgeKind.Data), new StageEdge(ConfigStageId, EdgeKind.Data), new StageEdge(CheckStageId, EdgeKind.Gate)],
        Granularity.PerUnit,
        KeyReadScope.Declared,
        ["extruder", "initial_layer_print_height", "layer_height", "make_overhang_printable", "make_overhang_printable_angle", "make_overhang_printable_hole_size", "resolution", "slice_closing_radius", "slicing_mode"]);

    public static StageDescriptor RegionStage { get; } = new(
        RegionStageId,
        "P4 regions",
        [new StageEdge(SliceStageId, EdgeKind.Data)],
        Granularity.PerUnit,
        KeyReadScope.Declared,
        ["bottom_color_penetration_layers", "elefant_foot_compensation", "elefant_foot_compensation_layers", "extruder", "gap_infill_speed", "hole_to_polyhole", "hole_to_polyhole_max_edges", "hole_to_polyhole_threshold", "hole_to_polyhole_twisted", "initial_layer_line_width", "interface_shells", "interlocking_beam", "interlocking_beam_layer_count", "interlocking_beam_width", "interlocking_boundary_avoidance", "interlocking_depth", "interlocking_orientation", "layer_height", "line_width", "make_overhang_printable", "make_overhang_printable_angle", "make_overhang_printable_hole_size", "mmu_segmented_region_interlocking_depth", "mmu_segmented_region_max_width", "nozzle_diameter", "outer_wall_line_width", "top_color_penetration_layers", "xy_contour_compensation", "xy_hole_compensation"]);

    /// <summary>本模块的三个条目（P0、P3、P4），由 dev-4 的 StageRegistry 汇总。</summary>
    public static IReadOnlyList<StageDescriptor> Descriptors { get; } = [LoadStage, SliceStage, RegionStage];

    // ---- P3 规划（阶段前置，顺序） ----

    /// <summary>P3 规划：区域组、z_b、Z_top、层集合、<see cref="LayerPlan"/>、每零件切片器。失败以 <see cref="PipelineFailureException"/> 抛出，键为
    /// <c>UnitKey.StageLevel(30)</c>。</summary>
    public static SlicePlan Plan(PreparedScene scene, SliceSettings settings) => Plan(scene, settings, 1, null, default);

    /// <summary>同上；<paramref name="maxDegreeOfParallelism"/>、<paramref name="cancellation"/> 与 <paramref name="progress"/>
    /// 只用于启用多头独立层高时的细层预切，M4 路径不读它们。</summary>
    public static SlicePlan Plan(PreparedScene scene, SliceSettings settings, int maxDegreeOfParallelism, PipelineProgress? progress, System.Threading.CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(settings);
        SlicingFailures.Guard(() => { CheckZaa(scene.Parts, settings); return 0; });
        if (settings.MultiHead is { Enabled: true } mh)
        {
            return SlicingFailures.Guard(() => MultiHead.MultiHeadPlanning.Plan(scene, settings, mh, maxDegreeOfParallelism, progress, cancellation));
        }

        return SlicingFailures.Guard(() => PlanCore(scene, settings));
    }

    /// <summary>P3 单元体：槽位 t =（r, i）的 <see cref="SliceRawResult"/>。</summary>
    public static Func<UnitContext, SliceRawResult> SliceBody(SlicePlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return ctx => SlicingFailures.Guard(() => SliceUnit(plan, ctx));
    }

    /// <summary>P4 单元体：槽位 t 的 <see cref="SliceUnitResult"/>；读取同实例同 TopNm 的全部组的 P3 槽位。<paramref name="parametersOf"/>
    /// 在单元入口给出本单元区域组的补偿参数，编排以 <c>key =&gt; RegionParameters.FromView(按区域的 P4 视图)</c> 提供。</summary>
    public static Func<UnitContext, SliceUnitResult> RegionBody(SlicePlan plan, IReadOnlyList<SliceRawResult> p3, Func<RegionGroupKey, RegionParameters> parametersOf) =>
        RegionBody(plan, p3, parametersOf, null, null);

    /// <param name="cones">悬垂可打印化的锥体改动（按 P4 槽位，<see cref="ConicalOverhang.Compute"/>）；为 null 时不做。</param>
    /// <param name="paint">涂色分割（按实例第一个组的组号，<see cref="PaintSegmentation"/>）；为 null 时不做。</param>
    internal static Func<UnitContext, SliceUnitResult> RegionBody(SlicePlan plan, IReadOnlyList<SliceRawResult> p3, Func<RegionGroupKey, RegionParameters> parametersOf,
        IReadOnlyDictionary<int, ConicalOverhang.Delta>? cones, IReadOnlyDictionary<int, PaintInstance>? paint, Interlocking.InterlockingOverrides? beams = null,
        IReadOnlyDictionary<int, Mixed.LocalZPlan>? wholeObjectLocalZ = null, Func<RegionGroupKey, RegionConfigRef?, int, RegionParameters>? embossParametersOf = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(p3);
        ArgumentNullException.ThrowIfNull(parametersOf);
        plan.PaintedXyWarnings = paint is null ? null : SlicingFailures.Guard(() => PaintedXyGroups(plan, paint, parametersOf));
        return ctx => SlicingFailures.Guard(() => WithLocalZ(plan, RegionUnit(plan, p3, parametersOf, ctx, cones, paint, beams, embossParametersOf: embossParametersOf), ctx.Index, paint, wholeObjectLocalZ));
    }

    /// <summary>把实例的 Local-Z 计划中本层的拆分挂到单元结果上：涂色实例取涂色分割建的计划，否则取整物体模式另建的计划〔照 Lix PrintObjectSlice.cpp：计划按 PrintObject
    /// 存，写出时按物体层号查，GCode.cpp〕。没有计划时原样返回。</summary>
    private static SliceUnitResult WithLocalZ(SlicePlan plan, SliceUnitResult result, int slot, IReadOnlyDictionary<int, PaintInstance>? paint,
        IReadOnlyDictionary<int, Mixed.LocalZPlan>? wholeObjectLocalZ)
    {
        if (paint is null && wholeObjectLocalZ is null)
        {
            return result;
        }

        UnitRef u = plan.Layers.UnitOfSlot(slot);
        GroupPlan g = plan.Groups[u.Group.Value];
        Mixed.LocalZPlan? lz = paint is not null && paint.TryGetValue(g.FirstGroupOfInstance, out PaintInstance? pi) ? pi.LocalZ : null;
        if (lz is null && wholeObjectLocalZ is not null && wholeObjectLocalZ.TryGetValue(g.FirstGroupOfInstance, out Mixed.LocalZPlan? wo))
        {
            lz = wo;
        }

        result.LocalZ = Mixed.LocalZLayerPlan.Of(lz, u.GroupLayer, plan.Settings.Mixed?.LocalZ, plan.Settings.Mixed?.Physical ?? 0);
        return result;
    }

    /// <summary>互锁梁预算用：以 P4 单元的同一函数求槽位补偿之前的区域。<paramref name="emboss"/> = false 时不做表面浮雕夺取（整物体 Local-Z 计划在原版夺取之前）。</summary>
    internal static void RegionBeforeCompensation(SlicePlan plan, IReadOnlyList<SliceRawResult> p3, Func<RegionGroupKey, RegionParameters> parametersOf,
        IReadOnlyDictionary<int, ConicalOverhang.Delta>? cones, int slot, Interlocking.InterlockingStep.RegionSink sink, System.Threading.CancellationToken ct, bool emboss = true,
        Func<RegionGroupKey, RegionConfigRef?, int, RegionParameters>? embossParametersOf = null) =>
        RegionUnit(plan, p3, parametersOf, new UnitContext(RegionStageId, slot, plan.Layers.RankOfSlot(slot), ct), cones, null, null, sink, embossParametersOf: embossParametersOf, emboss: emboss);

    /// <summary>有组合的物体：一个（实例，层）墙组合并之前的各区域（互锁梁预算）；带 <paramref name="paint"/> 时涂色物体交回涂色转移之后的区域。</summary>
    internal static void CombosBeforeCompensation(SlicePlan plan, IReadOnlyList<SliceRawResult> p3, Func<RegionGroupKey, RegionParameters> parametersOf,
        IReadOnlyDictionary<int, ConicalOverhang.Delta>? cones, int slot, Interlocking.InterlockingStep.ComboSink sink, System.Threading.CancellationToken ct,
        IReadOnlyDictionary<int, PaintInstance>? paint = null, Func<RegionGroupKey, RegionConfigRef?, int, RegionParameters>? embossParametersOf = null) =>
        RegionUnit(plan, p3, parametersOf, new UnitContext(RegionStageId, slot, plan.Layers.RankOfSlot(slot), ct), cones, paint, null, null, sink, embossParametersOf: embossParametersOf);

    /// <summary>无组合的涂色物体：一个（实例，层）涂色转移之后、墙组合并之前的各区域（互锁梁预算）。</summary>
    internal static void PaintedBeforeCompensation(SlicePlan plan, IReadOnlyList<SliceRawResult> p3, Func<RegionGroupKey, RegionParameters> parametersOf,
        IReadOnlyDictionary<int, ConicalOverhang.Delta>? cones, IReadOnlyDictionary<int, PaintInstance> paint, int slot, Interlocking.InterlockingStep.PaintSink sink, System.Threading.CancellationToken ct) =>
        RegionUnit(plan, p3, parametersOf, new UnitContext(RegionStageId, slot, plan.Layers.RankOfSlot(slot), ct), cones, paint, null, null, null, sink);

    /// <summary>以 <see cref="StageExecutor"/> 运行 P3（便捷入口）。</summary>
    public static UnitSlot<SliceRawResult>[] RunSlice(SlicePlan plan, RunOptions run)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return StageExecutor.RunParallel(SliceStageId, SliceStage.Name, plan.Layers.UnitCount, plan.Layers.RankOfSlot, SliceBody(plan), run);
    }

    /// <summary>以 <see cref="StageExecutor"/> 运行 P4（便捷入口）。</summary>
    public static UnitSlot<SliceUnitResult>[] RunRegions(SlicePlan plan, IReadOnlyList<SliceRawResult> p3, Func<RegionGroupKey, RegionParameters> parametersOf, RunOptions run)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return StageExecutor.RunParallel(RegionStageId, RegionStage.Name, plan.Layers.UnitCount, plan.Layers.RankOfSlot, RegionBody(plan, p3, parametersOf), run);
    }

    /// <summary>开头、中间与尾部的连续空层（按实例与层顶 Z；供 P5a 汇总）。</summary>
    public static IReadOnlyList<EmptyLayerRun> EmptyRuns(SlicePlan plan, IReadOnlyList<SliceUnitResult> p4)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(p4);
        var byInstance = new List<(int Obj, int Inst, long Top, long Bottom, bool Empty)>();
        for (int t = 0; t < plan.Layers.UnitCount; t++)
        {
            UnitRef u = plan.Layers.UnitOfSlot(t);
            RegionGroupKey key = plan.Layers.GroupKey(u.Group);
            LayerSpec l = plan.Layers.LayerOfSlot(t);
            byInstance.Add((key.ObjectIndex.Value, key.Instance.Value, l.TopNm, l.BottomNm, p4[t].NotOutput));
        }

        StableSort.Sort(byInstance, Comparer<(int Obj, int Inst, long Top, long Bottom, bool Empty)>.Create(static (a, b) =>
        {
            int c = a.Obj.CompareTo(b.Obj);
            if (c != 0)
            {
                return c;
            }

            c = a.Inst.CompareTo(b.Inst);
            return c != 0 ? c : a.Top.CompareTo(b.Top);
        }));

        // 同一实例同一 TopNm 的单元合为一层：全部"不输出"才算空层。
        var layers = new List<(int Obj, int Inst, long Top, long Bottom, bool Empty)>();
        foreach (var e in byInstance)
        {
            if (layers.Count > 0 && layers[^1].Obj == e.Obj && layers[^1].Inst == e.Inst && layers[^1].Top == e.Top)
            {
                var last = layers[^1];
                layers[^1] = (last.Obj, last.Inst, last.Top, Math.Min(last.Bottom, e.Bottom), last.Empty && e.Empty);
            }
            else
            {
                layers.Add(e);
            }
        }

        var runs = new List<EmptyLayerRun>();
        for (int k = 0; k < layers.Count;)
        {
            if (!layers[k].Empty)
            {
                k++;
                continue;
            }

            int j = k;
            while (j + 1 < layers.Count && layers[j + 1].Empty && layers[j + 1].Obj == layers[k].Obj && layers[j + 1].Inst == layers[k].Inst)
            {
                j++;
            }

            bool trailing = j + 1 >= layers.Count || layers[j + 1].Obj != layers[k].Obj || layers[j + 1].Inst != layers[k].Inst;
            runs.Add(new EmptyLayerRun(new ObjectIndex(layers[k].Obj), new InstanceIndex(layers[k].Inst), layers[k].Top, layers[j].Top, layers[k].Bottom, trailing));
            k = j + 1;
        }

        return runs;
    }

    /// <summary>
    /// Z 抗锯齿的入口条件，照原版中止的情形照报 <c>E-SLC-UNSUPPORTED-ZAA</c>：要切的物体开着、实例（含不可打印的）多于一个
    /// 〔照 Lix PrintObject.cpp "ContourZ: unexpected number of instances"；Print.cpp 只对要切的物体〕；多头独立层高启用时本库判不支持（比原版严）。
    /// </summary>
    internal static void CheckZaa(IReadOnlyList<PreparedPart> parts, SliceSettings settings)
    {
        if (settings.ZaaSliceOffsets is not { Count: > 0 } offsets)
        {
            return;
        }

        var instances = new Dictionary<int, HashSet<int>>();
        var sliced = new HashSet<int>();
        foreach (PreparedPart p in parts)
        {
            if (offsets.ContainsKey(p.ObjectIndex.Value) && (settings.OnlyObjects is not { } only || only.Contains(p.ObjectIndex.Value)))
            {
                if (!instances.TryGetValue(p.ObjectIndex.Value, out HashSet<int>? set))
                {
                    set = [];
                    instances[p.ObjectIndex.Value] = set;
                }

                set.Add(p.InstanceIndex.Value);
                if (p.InstancePrintable)
                {
                    sliced.Add(p.ObjectIndex.Value);
                }
            }
        }

        foreach ((int obj, HashSet<int> set) in instances)
        {
            if (!sliced.Contains(obj))
            {
                continue; // 没有可打印实例的物体原版不建打印物体，不做 Z 轮廓
            }

            // 混色（虚拟耗材）与 Z 轮廓同用本库判不支持（比原版严）：混色子层裁分重建路径，会丢掉逐点 Z。
            // 多头独立层高、螺旋花瓶照原版切：螺旋原环带偏移、写出器连偏移一起切开（ExtrusionPath.SpiralRingZNm）。
            if (settings.Mixed is not null || settings.MixedSlots)
            {
                throw SlicingException.Unsupported("E-SLC-UNSUPPORTED-ZAA.mixed", "zaa_enabled", "1", ("object", obj.ToString(CultureInfo.InvariantCulture)));
            }

            if (set.Count != 1)
            {
                throw SlicingException.Unsupported("E-SLC-UNSUPPORTED-ZAA.instances", "zaa_enabled", "1", ("object", obj.ToString(CultureInfo.InvariantCulture)), ("count", set.Count.ToString(CultureInfo.InvariantCulture)));
            }
        }
    }

    /// <summary>Z 抗锯齿偏移对第 1 层起的每层都须落在层内（<see cref="LayerSet.ZaaOffsetFits"/>），否则照原版中止（"Bad min Z value"）。</summary>
    private static void CheckZaaLayers(ObjectIndex obj, long[] tops, long firstBottomNm, long offsetNm)
    {
        long bottom = firstBottomNm;
        for (int i = 0; i < tops.Length; i++)
        {
            if (i > 0 && !LayerSet.ZaaOffsetFits(offsetNm, tops[i] - bottom))
            {
                throw SlicingException.Unsupported(
                    "E-SLC-UNSUPPORTED-ZAA.min_z",
                    "zaa_min_z",
                    offsetNm.ToString(CultureInfo.InvariantCulture),
                    ("object", obj.Value.ToString(CultureInfo.InvariantCulture)),
                    ("layer", i.ToString(CultureInfo.InvariantCulture)),
                    ("min_z", offsetNm.ToString(CultureInfo.InvariantCulture)),
                    ("thickness", (tops[i] - bottom).ToString(CultureInfo.InvariantCulture)));
            }

            bottom = tops[i];
        }
    }

    /// <summary>实例的层规划起点：3MF 沉入的实例照原版从床面起切，z_b = max(z_min, 床面)〔照 Lix Slicing.cpp〕；其余（STL / OBJ / AMF 读入时已落床，仍沉入说明平移错了）照旧报 E-SLC-SUNK。</summary>
    internal static long SunkBase(PreparedScene scene, string label, long zb)
    {
        if (zb - scene.TaskOffset.Z >= 0)
        {
            return zb;
        }

        return !scene.SunkFromBed
            ? throw SlicingException.Of("E-SLC-SUNK.instance", ("label", label), ("z_min", (zb - scene.TaskOffset.Z).ToString(CultureInfo.InvariantCulture)))
            : scene.TaskOffset.Z;
    }

    /// <summary>层规划上界 Z_top：同物体各实例共用第一个实例的规划高度（对象表 <see cref="ObjectInstanceInfo.PlanHeightNm"/>）〔照 Lix Model.cpp：max_z 取
    /// instances.front()〕；对象表没有时用本实例的高。</summary>
    internal static long PlanHeight(PreparedScene scene, ObjectIndex obj, InstanceIndex inst, long own) =>
        obj.Value < scene.Objects.Objects.Length && inst.Value < scene.Objects[obj].Instances.Length
        && scene.Objects[obj].Instances[inst.Value].PlanHeightNm is long h ? h : Math.Max(0, own);

    private static SlicePlan PlanCore(PreparedScene scene, SliceSettings settings)
    {
        // slicing_mode 三个取值照原版切；slice_closing_radius < 0：照原版使用（切片环节 ≤ 0 不闭合，XY 补偿的 1.5r 为负即开运算）。


        IReadOnlyList<PreparedPart> parts = scene.Parts;
        var groups = new List<GroupPlan>();
        var heights = new List<long>?[parts.Count];
        var paintStates = new Dictionary<Mdl.Part, bool[]>(ReferenceEqualityComparer.Instance);
        int k = 0;
        while (k < parts.Count)
        {
            ObjectIndex obj = parts[k].ObjectIndex;
            InstanceIndex inst = parts[k].InstanceIndex;
            int end = k;
            while (end < parts.Count && parts[end].ObjectIndex == obj && parts[end].InstanceIndex == inst)
            {
                end++;
            }

            if (!parts[k].InstancePrintable || (settings.OnlyObjects is { } only && !only.Contains(obj.Value)))
            {
                k = end;
                continue;
            }

            var printable = new List<int>();
            var negative = new List<int>();
            var modifiers = new List<int>();
            bool combos = UsesCombos(settings, obj);
            for (int j = k; j < end; j++)
            {
                switch (parts[j].Kind)
                {
                    case ScenePartKind.Printable:
                        if (parts[j].Mesh.TriangleCount > 0)
                        {
                            printable.Add(j);
                        }

                        break;
                    case ScenePartKind.NegativeVolume:
                        negative.Add(j);
                        break;
                    case ScenePartKind.Modifier when combos:
                        // 修饰体按 PartRole.Modifier 在实例的第一个组中切片，供各组 P4 剖分（读同伴槽位）。
                        if (parts[j].Mesh.TriangleCount > 0)
                        {
                            modifiers.Add(j);
                        }

                        break;
                    case ScenePartKind.SupportBlocker or ScenePartKind.SupportEnforcer:
                        // 支撑阻断 / 增强体不打印、P3 不切片，不进入任何组、z_b 与 Z_top；生成支撑时由 P6s 在物体层网格上切（照 Lix PrintObjectSlice.cpp 只在生成支撑时切）。
                        break;
                    case ScenePartKind psm when psm.IsPreciseSeam():
                        break; // 精确接缝辅助体同上，不打印、P3 不切，接缝放置时在物体层上切
                    default:
                        throw SlicingException.Of("E-SLC-UNSUPPORTED-ROLE.part_kind", ("label", parts[j].Label), ("kind", parts[j].Kind.ToString()));
                }
            }

            if (printable.Count == 0)
            {
                throw SlicingException.Of("E-SLC-NO-PRINTABLE.instance", ("label", parts[k].Label));
            }

            long zb = long.MaxValue, instanceTop = long.MinValue;
            foreach (int j in printable)
            {
                BoundingBox3 b = parts[j].Mesh.Bounds();
                zb = Math.Min(zb, b.Min.Z);
                instanceTop = Math.Max(instanceTop, b.Max.Z);
            }

            zb = SunkBase(scene, parts[k].Label, zb);

            var filaments = new List<FilamentId>();
            var filamentOf = new FilamentId[end - k];
            foreach (int j in printable)
            {
                FilamentId f = parts[j].Filament ?? settings.PartFilaments?.FilamentOf(parts[j].ObjectIndex, parts[j].PartIndex)
                    ?? throw SlicingException.Of("E-SLC-INPUT.no_resolver", ("label", parts[j].Label));
                filamentOf[j - k] = f;
                if (!filaments.Contains(f))
                {
                    filaments.Add(f);
                }

                // 修饰体改耗材：区域组耗材集合并入该零件各组合的区域耗材；只由修饰体带来的组没有可打印成员。
                if (combos)
                {
                    foreach (FilamentId c in settings.Combos!.FilamentsOf(obj, parts[j].PartIndex))
                    {
                        if (!filaments.Contains(c))
                        {
                            filaments.Add(c);
                        }
                    }
                }
            }

            // 多色涂色：耗材数 > 1 且实例有零件带涂色时，涂到的耗材按修饰体改耗材同一做法预建组。
            // 有修饰体 / 高度范围 / 逐零件配置组合的涂色物体照原版在组合路径上按打印区域转移（RegionUnitCombos）。
            if (PaintedFilaments(scene, settings.Filaments.Count, k, end, paintStates, settings.Mixed) is { } painted)
            {
                foreach (FilamentId c in painted)
                {
                    if (!filaments.Contains(c))
                    {
                        filaments.Add(c);
                    }
                }
            }

            StableSort.Sort(filaments);
            int first = groups.Count;
            foreach (FilamentId f in filaments)
            {
                var members = new List<int>();
                foreach (int j in printable)
                {
                    if (filamentOf[j - k] == f)
                    {
                        members.Add(j);
                    }
                }

                // Z_top 按实例（"物体的顶"）：全部组共用实例的 z_b 与 Z_top。
                var key = new RegionGroupKey(obj, inst, f);
                // 虚拟号的组（零件 extruder 指到混色行，原版另建打印区域）：规划期的头取代表分量的头（层集合、P4 前的参数）；区域描述逐层换成解析出的头。
                ToolId tool = settings.Filaments.ToolOf(settings.PlanFilament(f));
                long zTop = PlanHeight(scene, obj, inst, instanceTop - zb);

                // 筏：物体层在物体坐标里按物体层高从 0 起（首层厚 = 物体层高），打印 Z 整体抬升 object_print_z_min〔照 Lix Slicing.cpp、PrintObjectSlice.cpp〕。
                // 网格 Z = ZBase + 打印 Z 仍成立：ZBase = z_b − 抬升。
                long lift = settings.RaftLiftOf(obj);
                // 有筏且有自定义分层（高度范围 / 层高曲线 / 混色改写，混色按实例所在组）时首层不固定、按曲线从 0 起（ObjectLayerHeights.PlanRaft）。
                // 多头细层影子规划（FineLayerHeights）的有筏物体按 G_o 求，与多头出层同一网格。
                LayerGrid grid = lift > 0
                    ? settings.LayerHeights is MultiHead.FineLayerHeights fine ? fine.PlanRaft(obj.Value, zTop, inst.Value)
                    : (settings.LayerHeights as ObjectLayerHeights)?.PlanRaft(obj.Value, zTop, inst.Value) ?? LayerGrid.Uniform(settings.ObjectLayerOf(obj), settings.ObjectLayerOf(obj), zTop)
                    : settings.LayerHeights.Plan(key, tool, zTop);
                long[] tops = grid.Tops.ToArray();
                for (int t = 0; t < tops.Length; t++)
                {
                    tops[t] += lift;
                }

                long? zaa = settings.ZaaOffsetOf(obj);
                if (zaa is long zOff)
                {
                    CheckZaaLayers(obj, tops, lift, zOff);
                }

                var g = new GroupPlan(groups.Count, key, tool, zb - lift, zTop + lift, LayerSet.FromTops(new RegionGroupId(groups.Count), tops, lift, zaa), [.. members], [.. negative], first)
                {
                    Modifiers = groups.Count == first ? [.. modifiers] : [],
                    LiftNm = lift,
                };
                groups.Add(g);
                for (int i = 0; i < g.Layers.Count; i++)
                {
                    long z = g.ZBase + g.Layers[i].SliceZNm;
                    foreach (int j in members)
                    {
                        (heights[j] ??= []).Add(z);
                    }

                    foreach (int j in negative)
                    {
                        (heights[j] ??= []).Add(z);
                    }

                    foreach (int j in g.Modifiers)
                    {
                        (heights[j] ??= []).Add(z);
                    }
                }
            }

            // 同一实例的组层集合不同：跨组减除只在同 TopNm 的层间成立，否则会重复挤料；暂判不支持。
            for (int r = first + 1; r < groups.Count; r++)
            {
                if (!groups[r].Layers.Layers.SequenceEqual(groups[first].Layers.Layers))
                {
                    throw SlicingException.Unsupported("E-SLC-UNSUPPORTED-LAYER-SETS.instance", "feature", "per-head layer heights within one instance", ("label", parts[k].Label));
                }
            }

            k = end;
        }

        var keys = new RegionGroupKey[groups.Count];
        var sets = new LayerSet[groups.Count];
        for (int r = 0; r < groups.Count; r++)
        {
            keys[r] = groups[r].Key;
            sets[r] = groups[r].Layers;
        }

        var layerPlan = new LayerPlan(keys, sets);
        var slicers = new PlaneSlicer?[parts.Count];
        var uncutByPart = new List<UncutComponent>?[parts.Count];
        var unsectioned = new List<UnsectionedComponent>();
        for (int j = 0; j < parts.Count; j++)
        {
            if (heights[j] is not { } h)
            {
                continue;
            }

            slicers[j] = new PlaneSlicer(parts[j].Mesh, h);
            if (parts[j].Kind == ScenePartKind.Modifier)
            {
                continue; // 修饰体不打印：未截到的分量不报（只管可打印零件与负体积）
            }

            foreach (int c in slicers[j]!.UnsectionedComponents())
            {
                ComponentInfo info = parts[j].Mesh.Components[c];
                unsectioned.Add(new UnsectionedComponent(parts[j].ObjectIndex, parts[j].InstanceIndex, parts[j].PartIndex, c, info.ZMin, info.ZMax));
                (uncutByPart[j] ??= []).Add(new UncutComponent(parts[j].PartIndex, c, info.ZMin, info.ZMax));
            }
        }

        // 胜负表在规划时一次求出，供 P4 同层归属；M4 同样使用。
        return new SlicePlan(scene, settings, groups, layerPlan, slicers, uncutByPart, unsectioned) { Ownership = MultiMaterial.OwnershipTable.Build(scene.Parts, p => p.Filament ?? settings.PartFilaments?.FilamentOf(p.ObjectIndex, p.PartIndex), settings.OverlapAreaCarving) };
    }

    // ---- P3 单元 ----

    private static SliceRawResult SliceUnit(SlicePlan plan, UnitContext ctx)
    {
        int slot = ctx.Index;
        UnitRef u = plan.Layers.UnitOfSlot(slot);
        GroupPlan g = plan.Groups[u.Group.Value];
        int i = u.GroupLayer;
        if (g.Planned is { } planned)
        {
            // 按区域合层：段顶细层的影子截面；所跨细层的影子告警在这里重发。
            MultiHead.PlannedUnit pu = planned.Units[i];
            foreach ((WarningCode code, WarningLocation location, Messages.MessageText message) in pu.P3Warnings ?? [])
            {
                Warn(plan, ctx, code, location, message);
            }

            return pu.Raw;
        }

        SliceSettings s = plan.Settings;
        IReadOnlyList<PreparedPart> parts = plan.Scene.Parts;
        long meshZ = g.ZBase + g.Layers[i].SliceZNm;
        var members = new List<int>(g.Printable.Length + g.Negative.Length + g.Modifiers.Length);
        members.AddRange(g.Printable);
        members.AddRange(g.Negative);
        members.AddRange(g.Modifiers);
        StableSort.Sort(members, Comparer<int>.Create((a, b) => parts[a].PartIndex.CompareTo(parts[b].PartIndex)));
        var sections = new PartSection[members.Count];
        var reports = new PartLayerReport[members.Count];
        var uncut = new List<UncutComponent>();
        bool spiralLayer = SpiralLayer(s.SliceOf(plan.Groups[u.Group.Value].Key.ObjectIndex), g, i);
        for (int m = 0; m < members.Count; m++)
        {
            int k = members[m];
            PreparedPart p = parts[k];
            (PartSection section, LayerReport report) = SectionOf(p, plan.Slicers[k]!, meshZ, s, ctx.Cancellation, spiralLayer);
            if (g.MaskOf(i) is { } mask && p.Kind != ScenePartKind.Modifier)
            {
                section = MaskedSection(p, plan.Slicers[k]!, g.ZBase + g.MaskHeights![i], mask, s, ctx.Cancellation);
            }

            sections[m] = section;
            reports[m] = new PartLayerReport(p.PartIndex, meshZ, report);

            bool printable = p.Kind == ScenePartKind.Printable;
            if (i == 0 && (printable || g.Id == g.FirstGroupOfInstance) && plan.UncutByPart[k] is { } list)
            {
                uncut.AddRange(list);
            }

        }

        // 让出单元在较薄层切片高度上的子高度截面，按零件存放（只供 P5a）。M4 中没有子高度，写长度 0。
        List<SubSection>? subs = null;
        long[] subHeights = g.SubHeights(i);
        if (subHeights.Length > 0)
        {
            subs = [];
            foreach (long h in subHeights)
            {
                for (int m = 0; m < members.Count; m++)
                {
                    PreparedPart p = parts[members[m]];
                    (PartSection section, _) = SectionOf(p, plan.Slicers[members[m]]!, g.ZBase + h, s, ctx.Cancellation);
                    subs.Add(new SubSection(h, section.Part, section.Role, section.Section));
                }
            }
        }

        // 丢链照原版不报、不留标记：丢链数与长度只在层报告中。
        return new SliceRawResult(sections, new SliceMeshReport(reports), uncut, subs);
    }

    /// <summary>
    /// 螺旋花瓶的阈值层判定〔照 Lix PrintObjectSlice.cpp：N 从 bottom_shell_layers 起，切片高度 &lt; bottom_shell_thickness − EPS 时继续加；
    /// 层号 ≥ N 用 PositiveLargestContour〕。按本组（物体）的层序列求，切片高度取相对本组底的切片面高度。
    /// </summary>
    internal static bool SpiralLayer(SliceParameters sp, GroupPlan g, int i)
    {
        if (!sp.Spiral)
        {
            return false;
        }

        const long eps = 100; // EPSILON 1e-4 mm
        int n = Math.Max(0, sp.SpiralBottomLayers);
        while (n < g.Layers.Count && g.Layers[n].SliceZNm - g.LiftNm < sp.SpiralBottomThicknessNm - eps)
        {
            n++;
        }

        return i >= n;
    }

    /// <summary>粗层的零件截面〔照 Lix PrintObjectSlice.cpp apply_extruder_layer_heights：段内各细层区域逐层求交，交集作为段顶层的切片〕。取所跨某一细层 i 的截面：可打印零件再与公共形状 M =
    /// ∩F_g(i) 求交，负体积照原样；本组区域因此等于 M，即原版各细层区域之交。零件身份保留，供 P4 归属；层报告仍取粗层中点的一次切片。</summary>
    /// <summary>物体是否走组合剖分。多头独立层高启用时，只有一个非 0 表项、没有真正剖分的物体（<see
    /// cref="IRegionCombos.UniformEntry"/>）走原写法，区域读该表项：组合剖分与独立层高同用判不支持，而这样的物体没有跨组读集，原版照切。未启用时不变。</summary>
    internal static bool UsesCombos(SliceSettings s, ObjectIndex obj) =>
        s.Combos is { } c && c.HasCombos(obj) && !(s.MultiHead is { Enabled: true } && c.UniformEntry(obj) is not null);

    /// <summary>
    /// 不走组合剖分的物体（各区域读同一表项，见 <see cref="UsesCombos"/>）的原版 <c>Layer::merged</c> 区域筛选〔照 Lix Layer.cpp〕：
    /// 该表项为"减料体"（底 / 顶壳层数、稀疏密度、墙圈数都不 &gt; 0）时 <paramref name="n"/> 个区域都不并入，返回全 false；否则为 null（全部并入）。
    /// </summary>
    internal static bool[]? UniformMergeMask(SliceSettings s, RegionGroupKey key, ReadOnlySpan<PartIndex> parts, int n) =>
        s.Combos is { } c && c.EmptyVolumeEntry(s.MultiHead is { Enabled: true } && c.UniformEntry(key.ObjectIndex) is RegionConfigRef uniform ? uniform : s.ConfigResolver.Resolve(key, parts))
            ? new bool[n]
            : null;

    private static PartSection MaskedSection(PreparedPart p, PlaneSlicer slicer, long meshZ, PolygonSet mask, SliceSettings s, System.Threading.CancellationToken cancellation)
    {
        PartSection fine = SectionOf(p, slicer, meshZ, s, cancellation).Section;
        if (p.Kind != ScenePartKind.Printable || fine.Section.Count == 0)
        {
            return fine;
        }

        PolygonSet clipped = mask.Count == 0 ? PolygonSet.Empty : s.Boolean.Combine(BooleanKind.Intersection, RingsOf(fine.Section), FillRule.NonZero, RingsOf(mask), FillRule.NonZero);
        return new PartSection(fine.Part, fine.Role, clipped);
    }

    /// <summary>一个零件在网格坐标高度 <paramref name="meshZ"/> 处的截面。P3 单元、子高度截面与细层预切都调用这一个函数，同一高度的结果因此相同。</summary>
    internal static (PartSection Section, LayerReport Report) SectionOf(PreparedPart p, PlaneSlicer slicer, long meshZ, SliceSettings s, System.Threading.CancellationToken cancellation, bool spiralLayer = false)
    {
        SliceOptions o = s.Engine;
        SliceParameters sp = s.SliceOf(p.ObjectIndex);
        bool printable = p.Kind == ScenePartKind.Printable;
        bool modifier = p.Kind == ScenePartKind.Modifier;
        PlaneSlice slice = slicer.SliceAt(meshZ, o.CloseDistanceNm, o.OpenChains, cancellation);
        PolygonSet section = SectionBuilder.Build(slice.Rings, spiralLayer && printable ? SlicingMode.PositiveLargestContour : sp.Mode, s.Boolean); // 螺旋阈值层以上只对可打印零件（原版 model part）
        if (sp.ClosingRadiusNm > 0 && (printable || modifier) && section.Count > 0)
        {
            // 按零件的形态学闭运算 +c → −c，miter 限 3（对齐原版〔照 Lix TriangleMeshSlicer.cpp offset2_ex，缺省 jtMiter / 3〕，
            // 凹角保持尖角），走 Clipper1 通道照原版取整（SliceClosing）；负体积不做；修饰体同零件。
            section = SliceClosing.Close(section, sp.ClosingRadiusNm);
        }

        if (sp.SimplifyNm > 0 && (printable || modifier || p.Kind == ScenePartKind.NegativeVolume) && section.Count > 0)
        {
            // 闭运算之后按固定 0.0025 mm 做截面简化——各环自首点做 Douglas–Peucker、再按非零规则求并（与墙的 R′ 同一做法）；只对模型零件、负体积、修饰体〔照 Lix PrintObjectSlice.cpp〕。
            // 闭运算之后的截面是 Clipper1 输出（SliceClosing），环序与首点即原版 offset2_ex 的输出，原版 simplify_p 自该首点做 Douglas–Peucker，照用不再推算首点。只在库后端成立：exact 后端重排了首点，仍按规则推算。
            bool clipperOrdered = sp.ClosingRadiusNm > 0 && (printable || modifier) && GeoBackendSelection.IsLibrary;
            section = Walls.WallGenerator.SimplifiedRegion(section, sp.SimplifyNm, GeoRegionBoolean.Options with { CancellationToken = cancellation }, cancellation, clipperOrdered);
        }

        LayerReport report = slice.Report with { Overlap = SectionBuilder.RawArea2(slice.Rings) != section.Area2() };
        return (new PartSection(p.PartIndex, printable ? PartRole.Printable : modifier ? PartRole.Modifier : PartRole.Negative, section), report);
    }

    // ---- P4 单元 ----

    // 单元 (r_k, i)：O_j = ∪ 组 j 可打印截面 − ∪ 负体积截面（j 取同伴）；R_k = O_k − ⋃_{j<k} O_j；
    // 补偿作用于全部组之并 U：U′ = 象脚(U)，R_k′ = R_k ∩ U′。
    private static SliceUnitResult RegionUnit(SlicePlan plan, IReadOnlyList<SliceRawResult> p3, Func<RegionGroupKey, RegionParameters> parametersOf, UnitContext ctx,
        IReadOnlyDictionary<int, ConicalOverhang.Delta>? cones, IReadOnlyDictionary<int, PaintInstance>? paint,
        Interlocking.InterlockingOverrides? beams = null, Interlocking.InterlockingStep.RegionSink? sink = null, Interlocking.InterlockingStep.ComboSink? comboSink = null,
        Interlocking.InterlockingStep.PaintSink? paintSink = null, Func<RegionGroupKey, RegionConfigRef?, int, RegionParameters>? embossParametersOf = null, bool emboss = true)
    {
        int slot = ctx.Index;
        UnitRef u = plan.Layers.UnitOfSlot(slot);
        GroupPlan g = plan.Groups[u.Group.Value];
        int i = u.GroupLayer;
        if (g.Planned is { } planned)
        {
            return PlannedRegionUnit(plan, ctx, g, planned.Units[i], i);
        }

        SliceSettings s = plan.Settings;
        IRegionBoolean boolean = s.Boolean;
        int[] peers = plan.Peers[slot];
        RegionParameters rp = parametersOf(g.Key);
        CheckRegionParameters(rp);
        PaintInstance? painted = paint is not null && paint.TryGetValue(g.FirstGroupOfInstance, out PaintInstance? paintOfInstance) ? paintOfInstance : null;
        if (painted is not null && (rp.XyContourNm != 0 || rp.XyHoleNm != 0))
        {
            // 耗材数 > 1 且物体带涂色时 XY 轮廓与孔补偿取 0，象脚照做；每物体一条告警（物体第一个涂色实例的第一个组的第 0 层发）〔照 PrintObjectSlice.cpp〕。
            if (comboSink is null && paintSink is null && EmitsPaintedXyWarning(plan, g, i))
            {
                (WarningCode code, WarningLocation location, Messages.MessageText message) = PaintedXyWarning(g);
                Warn(plan, ctx, code, location, message);
            }

            rp = rp with { XyContourNm = 0, XyHoleNm = 0 };
        }

        if (UsesCombos(s, g.Key.ObjectIndex) && s.Combos is { } combos)
        {
            return RegionUnitCombos(plan, p3, rp, ctx, combos, parametersOf, cones, beams, comboSink, painted, embossParametersOf);
        }

        var own = new PolygonSet[peers.Length];
        var contributing = new PartIndex[peers.Length][];
        int self = -1;
        for (int q = 0; q < peers.Length; q++)
        {
            (own[q], contributing[q]) = Own(boolean, p3[peers[q]]);
            if (peers[q] == slot)
            {
                self = q;
            }
        }

        // ① 同一层区间内不同逻辑耗材零件的归属：同伴的零件截面内部相交时，按零件体积的胜负表带余量减除（SameLayerAttribution），与组号无关。
        // 多头独立层高启用时只看层区间完全相同的同伴；同 TopNm 而层区间不同的由第 ② 步按"较厚一方让出"处理。没有内部相交的零件对时沿用原写法：减去编号更小的组的截面。
        bool multiHead = plan.Settings.MultiHead is { Enabled: true };
        LayerSpec selfLayer = plan.Layers.LayerOfSlot(slot);
        var sameInterval = new List<int>(peers.Length);
        for (int q = 0; q < peers.Length; q++)
        {
            LayerSpec other = plan.Layers.LayerOfSlot(peers[q]);
            if (!multiHead || (other.BottomNm == selfLayer.BottomNm && other.TopNm == selfLayer.TopNm))
            {
                sameInterval.Add(q);
            }
        }

        // ① 归属：同一层区间的全部同伴由同一函数求出同一张区域表，本单元取自己的一项；编号最小的同伴另做断言。
        (MultiMaterial.TrackedRegion[] Sections, bool Applied, List<(int Group, PartIndex Part, MultiMaterial.TrackedRegion Section)> Parts) attribution =
            SameIntervalAttribution(plan, p3, peers, own, sameInterval, g.Key);

        MultiMaterial.TrackedRegion AfterFirst(int q)
        {
            if (attribution.Applied)
            {
                var mine = new List<MultiMaterial.TrackedRegion>();
                for (int k = 0; k < attribution.Parts.Count; k++)
                {
                    if (attribution.Parts[k].Group == q && attribution.Sections[k].Region.Count > 0)
                    {
                        mine.Add(attribution.Sections[k]);
                    }
                }

                return mine.Count == 0 ? new MultiMaterial.TrackedRegion(PolygonSet.Empty, 0, MultiMaterial.RegionLineage.None) : MultiMaterial.TrackedRegion.Union([.. mine], GeoRegionBoolean.Options);
            }

            int k0 = MultiMaterial.CrossGroupYield.SectionOpCount + OwnOpCount(p3[peers[q]]);
            MultiMaterial.RegionLineage lineage = k0 > MultiMaterial.CrossGroupYield.SectionOpCount ? MultiMaterial.RegionLineage.Boolean : MultiMaterial.RegionLineage.None;
            if (own[q].Count == 0 || q == 0)
            {
                return new MultiMaterial.TrackedRegion(own[q], k0, lineage);
            }

            // 没有内部相交的零件对（只接触或共面）：沿用原写法，减去层区间相同、编号更小的同伴（只去掉公共边界上的零面积部分，M4 输出不变）。
            var prior = new List<Point2[]>();
            foreach (int r in sameInterval)
            {
                if (r < q)
                {
                    AddRings(prior, own[r]);
                }
            }

            return prior.Count == 0 ? new MultiMaterial.TrackedRegion(own[q], k0, lineage)
                : new MultiMaterial.TrackedRegion(boolean.Combine(BooleanKind.Difference, RingsOf(own[q]), FillRule.NonZero, prior, FillRule.NonZero), k0 + 1, MultiMaterial.RegionLineage.Boolean);
        }

        // ② 跨层集合的让出：只在多头独立层高启用时，M4 不经过这里。区域为空的单元也求 Y(u)，写入 YieldSet。
        (MultiMaterial.TrackedRegion Final, MultiMaterial.CrossGroupYield.Outcome? Yield) FinalOf(int q)
        {
            MultiMaterial.TrackedRegion r1 = AfterFirst(q);
            MultiMaterial.CrossGroupYield.Outcome? y = multiHead ? MultiMaterial.CrossGroupYield.Apply(plan, p3, peers[q], r1) : null;
            MultiMaterial.TrackedRegion r = y?.Region ?? r1;
            return (s.FinalRegionTestHook is { } hook ? hook(peers[q], r) : r, y);
        }

        (MultiMaterial.TrackedRegion final, MultiMaterial.CrossGroupYield.Outcome? yield) = FinalOf(self);
        AssertChainAndLineage(slot, g, i, final);
        if (yield is { } own2)
        {
            AssertReceivers(slot, final, own2);
        }

        if (sameInterval[0] == self)
        {
            AssertInterval(plan, slot, i, peers, own, sameInterval, self, final, yield, FinalOf, ctx);
        }

        // 悬垂可打印化：零件归属之后、XY 补偿之前施加锥体改动；同伴的区域（补偿用）同样施加。
        Infill.InfillGeometry? coneGeo = cones is null ? null : new Infill.InfillGeometry(null, ctx.Cancellation);
        PolygonSet WithCone(int peerSlot, PolygonSet r) =>
            coneGeo is not null && cones!.TryGetValue(peerSlot, out ConicalOverhang.Delta? c) ? coneGeo.Union([coneGeo.Diff(r, c.Remove), c.Add]) : r;

        PolygonSet region = WithCone(slot, final.Region);

        // 混色区域级分量偏置〔照 PrintObjectSlice.cpp：涂色转移之后、互锁梁与 XY 补偿之前〕：外墙耗材为虚拟号的区域按本层偏置内缩。涂色物体在涂色转移之后按块施加（PaintPieces），这里只用于不转移的去向。
        bool mixedBias = s.Mixed is { BiasOn: true };
        PolygonSet Biased(int q, PolygonSet r) => mixedBias ? MixedRegionBias(s, PeerOuterWall(plan, peers[q], BorrowedParts(contributing[q], cones, peers[q])), plan.Layers.LayerOfSlot(peers[q]), r) : r;
        PolygonSet biasedRegion = Biased(self, region);

        // 表面浮雕混色夺取〔照 PrintObjectSlice.cpp：区域级偏置之后、互锁梁之前〕：同一层区间的同伴由同一函数求出同一张表，本组与同伴都取夺取之后的；整物体 Local-Z 计划（原版早于夺取）的调用不夺取（emboss =
        // false）。涂色物体在涂色转移之后夺取（PaintPieces），这里不做。
        PolygonSet[]? embossed = (painted is null || painted.Masks[i] is null) && emboss && EmbossObject(s, g.Key.ObjectIndex)
            ? EmbossTable(s, g.Key.ObjectIndex, sameInterval.Count, (g.Layers[i].TopNm - g.Layers[i].BottomNm) / 1e6, i == 0, k =>
            {
                int q = sameInterval[k];
                PartIndex[] qParts = BorrowedParts(contributing[q], cones, peers[q]);
                PolygonSet r = q == self ? biasedRegion : Biased(q, WithCone(peers[q], FinalOf(q).Final.Region));
                GroupPlan qg = plan.Groups[plan.Layers.UnitOfSlot(peers[q]).Group.Value];
                RoleFilaments? roles = PeerRoles(plan, peers[q], qParts);
                FilamentId outer = roles?.OuterWall ?? qg.Key.Filament;
                return (r, outer, p => Array.IndexOf(qg.Printable, p) >= 0, () => embossParametersOf is { } at
                    ? EmbossParameters(s, head => at(qg.Key, null, head), outer, roles?.InnerWall ?? qg.Key.Filament)
                    : q == self ? rp : parametersOf(qg.Key));
            })
            : null;
        PolygonSet Embossed(int q, PolygonSet r) => embossed is not null && sameInterval.IndexOf(q) is int ek and >= 0 ? embossed[ek] : r;
        biasedRegion = Embossed(self, biasedRegion);
        if (sink is not null)
        {
            // 互锁梁预算：只取补偿之前的区域与贡献零件，不发告警、不出结果。
            sink(slot, biasedRegion, BorrowedParts(contributing[self], cones, slot));
            return new SliceUnitResult([], [], PolygonSet.Empty);
        }

        // 涂色转移的输入：本组取锥体之后的区域，同伴按同一函数求；贡献零件为空时取锥体借来的零件。
        PolygonSet PaintRegionOf(int q) => q == self ? region : WithCone(peers[q], FinalOf(q).Final.Region);
        PartIndex[] PaintPartsOf(int q) => contributing[q].Length == 0 && cones is not null && cones.TryGetValue(peers[q], out ConicalOverhang.Delta? b) && b.Parts is { } up ? up : contributing[q];
        if (paintSink is not null)
        {
            // 互锁梁预算：涂色物体交回本层涂色转移之后的全部区域（本层不分割时各同伴原样），不发告警、不出结果。
            var groupOf = new GroupPlan[peers.Length];
            List<PaintPiece>[] pieces = PaintPieces(plan, i, peers, PaintRegionOf, PaintPartsOf, painted?.Masks[i] ?? [], painted?.Boxes[i] ?? [], painted?.PaintedGroups ?? [], groupOf, ctx.Cancellation,
                painted?.BiasGeometry?[i], emboss ? embossParametersOf : null);
            paintSink(slot, PaintSlices(pieces, groupOf));
            return new SliceUnitResult([], [], PolygonSet.Empty);
        }

        // 互锁梁改写后的区域（锥体之后、XY 补偿之前）：本组与同伴都取改写后的。
        region = beams is not null && beams.Regions.TryGetValue(slot, out PolygonSet? beamed) ? beamed : biasedRegion;
        PolygonSet PeerRegion(int q) => beams is not null && beams.Regions.TryGetValue(peers[q], out PolygonSet? b) ? b : Embossed(q, Biased(q, WithCone(peers[q], FinalOf(q).Final.Region)));
        MultiMaterial.YieldEdge[] yieldSet = yield?.Edges ?? [];
        PolygonSet yieldedDomain = yield?.Domain ?? PolygonSet.Empty;
        if (yield is { } y2 && s.MultiHeadMinNozzleNm is long dMin && y2.ConflictArea2 > 2 * (Int128)dMin * dMin)
        {
            Warn(plan, ctx, SlicingWarnings.MultiHeadYield, new WarningLocation(g.Key.ObjectIndex, null, g.Key.Instance), MultiMaterial.CrossGroupYield.YieldWarning(new RegionGroupId(g.Id), i, y2.ConflictArea2, y2.IntersectArea2));
        }

        // 重叠警告与补偿记录的写入者：同伴中归属之后（补偿前）区域非空、编号最小的组。归属可能把某组在某层减空，所以不能只看 P3 截面：用与本单元同一个函数（FinalOf）求出最终区域再判非空，各单元结果相同、写入者唯一。
        // 没有施加归属、也不在多头路径时直接取 P3 截面非空。多头路径中层区间与本单元不同的同伴按 P3 截面判定：补偿只作用于各组共用的第 0 层，那里各组层区间都相同，规则是精确的。
        int writer = -1;
        for (int q = 0; q < peers.Length; q++)
        {
            if (own[q].Count == 0)
            {
                continue;
            }

            bool nonEmpty = q == self ? final.Region.Count > 0
                : (attribution.Applied || multiHead) && sameInterval.Contains(q) ? FinalOf(q).Final.Region.Count > 0
                : true;
            if (nonEmpty)
            {
                writer = q;
                break;
            }
        }

        PolygonSet union = PolygonSet.Empty;
        bool needUnion = peers.Length > 1 && writer == self; // 只用于零件重叠警告（补偿另按 CompensateLayer）
        if (needUnion)
        {
            var all = new List<Point2[]>();
            Int128 sum = Int128.Zero;
            for (int q = 0; q < peers.Length; q++)
            {
                sum += own[q].Area2();
                AddRings(all, own[q]);
            }

            union = all.Count == 0 ? PolygonSet.Empty : boolean.Combine(BooleanKind.Union, all, FillRule.NonZero, [], FillRule.NonZero);
            if (writer == self && sum != union.Area2())
            {
                RegionGroupKey key = g.Key;
                var partIds = new List<int>();
                for (int q = 0; q < peers.Length; q++)
                {
                    foreach (PartIndex pi in contributing[q])
                    {
                        partIds.Add(pi.Value);
                    }
                }

                StableSort.Sort(partIds);
                var involved = new List<string>(partIds.Count);
                foreach (int id in partIds)
                {
                    involved.Add(id.ToString(CultureInfo.InvariantCulture));
                }

                Int128 overlap2 = sum - union.Area2();
                Warn(plan, ctx, SlicingWarnings.PartOverlap, new WarningLocation(key.ObjectIndex, null, key.Instance),
                    PartOverlapMessage(involved, g.Layers[i].TopNm, overlap2));
            }
        }
        else if (peers.Length == 1)
        {
            union = own[self];
        }

        // 开互锁梁的涂色物体：本层有改写时即使不分割也走涂色单元（各同伴原样转移后换入改写后的区域）。
        Dictionary<Interlocking.PaintKey, Interlocking.PaintBeam>? paintBeams = painted is not null && beams is not null && beams.Painted.TryGetValue(peers[0], out Dictionary<Interlocking.PaintKey, Interlocking.PaintBeam>? pb) ? pb : null;
        if (painted is not null && (painted.Masks[i] is not null || paintBeams is not null))
        {
            return PaintUnit(plan, ctx, parametersOf, rp, g, i, peers, self, efOn: NeedsCompensation(rp, i), PaintRegionOf, PaintPartsOf, painted.Masks[i] ?? [], painted.Boxes[i] ?? [], painted.PaintedGroups,
                yieldSet, yieldedDomain, paintBeams, painted.BiasGeometry?[i], emboss ? embossParametersOf : null);
        }

        if (region.Count == 0)
        {
            return new SliceUnitResult([], yieldSet, yieldedDomain);
        }

        // XY 补偿与象脚照原版施加。R^xy 为 XY 补偿之后、象脚之前的区域。
        // 区域顺序为同一层区间的同伴次序；每个单元按同一函数求出全部同伴的最终区域，结果与调度无关。
        PolygonSet xyCompensated = region;
        PolygonSet compensated = xyCompensated;
        CompensationRecord record = default;
        bool xyOn = rp.XyContourNm != 0 || rp.XyHoleNm != 0;
        bool efOn = NeedsCompensation(rp, i);
        PolygonSet? efLslices = null;
        if (xyOn && multiHead && InstanceLayersDiffer(plan, g))
        {
            // 多头独立层高、同一实例各组层序不同：照原版在细层上补偿、再对所跨细层求交
            // 〔照 Lix PrintObjectSlice.cpp：在 slice_volumes 内逐细层做，早于 apply_extruder_layer_heights〕。
            (xyCompensated, compensated, int prot, int van) = FineCompensation(plan, p3, parametersOf, rp, g, g.Layers[i], WithCone);
            record = new CompensationRecord(efOn ? ElephantFootAt(rp, i) : 0, rp.XyContourNm, rp.XyHoleNm, writer == self ? prot : 0, writer == self ? van : 0);
        }
        else if (xyOn || efOn)
        {
            var ordered = new PolygonSet[sameInterval.Count];
            int at = 0;
            for (int k = 0; k < sameInterval.Count; k++)
            {
                int q = sameInterval[k];
                ordered[k] = q == self ? region : PeerRegion(q);
                at = q == self ? k : at;
            }

            long e = efOn ? ElephantFootAt(rp, i) : 0;
            // w_min 取区域顺序第一个区域的参数（原版 regions.front()）。
            RegionParameters rpFirst = sameInterval[0] == self ? rp : parametersOf(plan.Groups[plan.Layers.UnitOfSlot(peers[sameInterval[0]]).Group.Value].Key);
            double wMin = ElephantFootMinWidth(rpFirst, i, g.Layers[i].TopNm - g.Layers[i].BottomNm);
            bool[]? merge = ordered.Length > 1 ? UniformMergeMask(s, g.Key, contributing[self], ordered.Length) : null; // 减料体不并入 Layer::merged（同组合路径）
            XyOutcome outcome = CompensateLayer(s.Offset, boolean, ordered, rp.XyContourNm, rp.XyHoleNm, efOn, e, wMin, s.SliceOf(g.Key.ObjectIndex).ClosingRadiusNm, plan.FrameOrigin(g.Key), merge);
            efLslices = outcome.Lslices;
            xyCompensated = outcome.Xy[at];
            compensated = outcome.Final[at];
            record = new CompensationRecord(e, rp.XyContourNm, rp.XyHoleNm, writer == self ? outcome.Protected : 0, writer == self ? outcome.Vanished : 0);
        }

        PartIndex[] parts = BorrowedParts(contributing[self], cones, slot);
        if (parts.Length == 0 && beams is not null && beams.Parts.TryGetValue(slot, out PartIndex[]? beamParts))
        {
            parts = beamParts; // 本组本层只有对方让来的梁：借最近一层的贡献零件
        }

        // 多头独立层高下只有一个非 0 表项的物体不走组合剖分，区域读该表项（UsesCombos）。
        RegionConfigRef config = s.MultiHead is { Enabled: true } && s.Combos?.UniformEntry(g.Key.ObjectIndex) is RegionConfigRef uniform ? uniform : s.ConfigResolver.Resolve(g.Key, parts);
        // 无组合的物体（表项 0、无修饰体与高度范围）：用途耗材只来自工艺六键与 extruder，同组各零件相同，取第一个贡献零件的。
        RoleFilaments roles = s.Combos?.Resolve(g.Key.ObjectIndex, g.Layers[i].SliceZNm - g.LiftNm, parts[0], [])?.Roles ?? RoleFilaments.Uniform(g.Key.Filament);
        (FilamentId regionFilament, ToolId regionTool) = RegionFilament(s, g, i, g.Key.Filament);
        var descriptor = new RegionDescriptor(g.Key.ObjectIndex, g.Key.Instance, new RegionGroupId(g.Id), g.Layers[i], regionFilament, regionTool, parts, config, record)
        {
            Roles = RegionRolesOf(s, g, i, roles, regionFilament, config),
            Configured = ConfiguredOf(s, g.Key.Filament, roles),
        };
        return new SliceUnitResult([new LayerRegion(descriptor, compensated, xyCompensated, region)], yieldSet, yieldedDomain) { ElephantFootLslices = efLslices };
    }

    /// <summary>区域描述的耗材与头：虚拟号逐层解析成物理耗材〔照 Lix ToolOrdering.cpp：物体自己的层号，从 0 起、不计筏〕，头随之取该耗材的头；不是虚拟号时为 <paramref name="filament"/>
    /// 与组的头。原版几何 / 线宽按含筏层数的 <c>layer.id()</c> 解析，本库区域只有一个耗材，统一按物体层号（与原版不同，只在有筏时不同）。</summary>
    internal static (FilamentId Filament, ToolId Tool) RegionFilament(SliceSettings s, GroupPlan g, int i, FilamentId filament)
    {
        if (s.Mixed is { } mixed && mixed.IsVirtual(filament))
        {
            LayerSpec l = g.Layers[i];
            FilamentId f = mixed.Resolve(filament, l.Index, l.TopNm, l.BottomNm);
            return (f, s.Filaments.ToolOf(f));
        }

        return (filament, g.Tool);
    }

    /// <summary>混色虚拟号解析之前的区域耗材与六用途耗材（<see cref="RegionDescriptor.Configured"/>）：区域耗材或任一用途是虚拟号时给出，否则为 null（没有混色时恒为 null）。</summary>
    internal static (FilamentId Filament, RoleFilaments Roles)? ConfiguredOf(SliceSettings s, FilamentId groupFilament, RoleFilaments roles) =>
        s.Mixed is { } mixed && (mixed.IsVirtual(groupFilament) || mixed.AnyVirtual(roles)) ? (groupFilament, roles) : null;

    /// <summary>区域（或墙组成员）的按用途耗材与头：有虚拟号时逐用途按本层解析（同 <see cref="RegionFilament"/>），六个用途都等于区域耗材 <paramref name="regionFilament"/>（已解析）时为
    /// null（原写法）。</summary>
    internal static RegionRoles? RegionRolesOf(SliceSettings s, GroupPlan g, int i, RoleFilaments roles, FilamentId regionFilament, RegionConfigRef config)
    {
        // 原版按区域配置的外墙、内墙耗材号是否不同决定先按类拆墙（照 GCode.cpp，逐层换料不影响这一判定）。
        bool classSplit = roles.OuterWall != roles.InnerWall;

        // 逐层换料〔照 Lix ToolOrdering.cpp：从条目层起墙与全部填充用 extruder_override，支撑、brim、裙边不换〕：
        // 先换、再按混色解析（原版 resolve_mixed 作用在换后的耗材号上）。
        if (s.ToolChanges?.At(g.Layers[i].TopNm) is FilamentId over)
        {
            roles = RoleFilaments.Uniform(over);
        }

        WallRings? rings = null;
        if (s.Mixed is { } mixed && mixed.AnyVirtual(roles))
        {
            LayerSpec l = g.Layers[i];
            RoleFilaments configured = roles;
            roles = mixed.Resolve(roles, l.Index, l.TopNm, l.BottomNm);
            if (mixed.AnyGrouped(configured))
            {
                // 按墙圈分组的手动图案〔照 Lix ToolOrdering.cpp、GCode.cpp〕：
                // 填充四用途取最内墙圈的组，墙按墙圈另记（两个墙用途本身仍按整串解析，墙间间隙填充用它）。
                int loops = mixed.WallLoopsOf?.Invoke(config) ?? 1;
                FilamentId Fill(FilamentId cfg, FilamentId resolved) => mixed.IsGrouped(cfg) ? mixed.ResolveInfill(cfg, loops, l.Index, l.TopNm, l.BottomNm) : resolved;
                roles = new RoleFilaments(roles.OuterWall, roles.InnerWall, Fill(configured.Sparse, roles.Sparse), Fill(configured.Solid, roles.Solid),
                    Fill(configured.Top, roles.Top), Fill(configured.Bottom, roles.Bottom));
                RingTable? Table(FilamentId cfg)
                {
                    if (mixed.Rings(cfg, l.Index, l.TopNm, l.BottomNm) is not { } r)
                    {
                        return null;
                    }

                    return new RingTable(Array.ConvertAll(r.ByRing, f => (f, s.Filaments.ToolOf(f))), Array.ConvertAll(r.Ordered, f => (f, s.Filaments.ToolOf(f))));
                }

                RingTable? outer = Table(configured.OuterWall);
                RingTable? inner = Table(configured.InnerWall);
                rings = outer is null && inner is null ? null : new WallRings(outer, inner, classSplit);
            }
        }

        return roles.IsUniform(regionFilament) && rings is null ? null : new RegionRoles(roles, roles.ToolsBy(f => s.Filaments.ToolOf(f))) { Rings = rings };
    }

    /// <summary>无组合物体的同伴区域的外墙耗材（区域级混色偏置用）：用途耗材同组各零件相同，取第一个贡献零件的（同 RegionUnit 的 roles）；没有贡献零件时为组耗材。</summary>
    private static FilamentId PeerOuterWall(SlicePlan plan, int peerSlot, PartIndex[] parts) =>
        PeerRoles(plan, peerSlot, parts)?.OuterWall ?? plan.Groups[plan.Layers.UnitOfSlot(peerSlot).Group.Value].Key.Filament;

    /// <summary>同 <see cref="PeerOuterWall"/>：第一个贡献零件的用途耗材；没有贡献零件或没有组合表时为 null（各用途取组耗材）。</summary>
    private static RoleFilaments? PeerRoles(SlicePlan plan, int peerSlot, PartIndex[] parts)
    {
        UnitRef pu = plan.Layers.UnitOfSlot(peerSlot);
        GroupPlan pg = plan.Groups[pu.Group.Value];
        return parts.Length > 0 ? plan.Settings.Combos?.Resolve(pg.Key.ObjectIndex, pg.Layers[pu.GroupLayer].SliceZNm - pg.LiftNm, parts[0], [])?.Roles : null;
    }

    // 本组本层只有锥体：借上方最近一层的贡献零件。
    private static PartIndex[] BorrowedParts(PartIndex[] contributing, IReadOnlyDictionary<int, ConicalOverhang.Delta>? cones, int slot) =>
        contributing.Length == 0 && cones is not null && cones.TryGetValue(slot, out ConicalOverhang.Delta? borrowed) && borrowed.Parts is { } up ? up : contributing;

    /// <summary>OwnOf 做的布尔运算次数，供运算计数 k 的起点：次序裁剪（<see cref="Sequential"/>）为实际减的次数加一次并；否则多于一个非空可打印截面或有负体积时为 1，其余为 0。</summary>
    private static int OwnOpCount(SliceRawResult unit)
    {
        PartSection[] parts = unit.Parts.ToArray();
        if (OwnCombined(unit) && Array.Exists(parts, p => p.Role == PartRole.Negative) && NegativeBeforePrintable(parts))
        {
            var ordered = new List<PartSection>(parts);
            StableSort.Sort(ordered, Comparer<PartSection>.Create((a, b) => a.Part.Value.CompareTo(b.Part.Value)));
            int ops = 1;
            bool any = false;
            foreach (PartSection p in ordered)
            {
                if (p.Section.Count == 0)
                {
                    continue;
                }

                any |= p.Role == PartRole.Printable;
                ops += p.Role == PartRole.Negative && any ? 1 : 0;
            }

            return ops;
        }

        return OwnCombined(unit) ? 1 : 0;
    }

    private static bool OwnCombined(SliceRawResult unit)
    {
        int printable = 0;
        bool negative = false;
        foreach (PartSection s in unit.Parts)
        {
            if (s.Role == PartRole.Printable)
            {
                printable += s.Section.Count > 0 ? 1 : 0;
            }
            else if (s.Role == PartRole.Negative)
            {
                negative = true;
            }
        }

        return printable > 1 || (printable == 1 && negative);
    }

    /// <summary>① 的零件归属：同一层区间的同伴中只要有零件截面内部相交，就对全部同伴的零件按 π 带余量减除；否则 <c>Applied</c> 为假，各同伴沿用原写法（<c>AfterFirst</c>）。只有一个同伴或全为空时不做。</summary>
    private static (MultiMaterial.TrackedRegion[] Sections, bool Applied, List<(int Group, PartIndex Part, MultiMaterial.TrackedRegion Section)> Parts) SameIntervalAttribution(
        SlicePlan plan, IReadOnlyList<SliceRawResult> p3, int[] peers, PolygonSet[] own, List<int> sameInterval, RegionGroupKey key)
    {
        if (PlannedAttribution(plan, peers, sameInterval) is { } planned)
        {
            return ([.. planned.Select(x => x.Section)], true, planned);
        }

        var parts = new List<(int Group, PartIndex Part, MultiMaterial.TrackedRegion Section)>();

        if (sameInterval.Count < 2 || plan.Ownership is null || sameInterval.All(q => own[q].Count == 0))
        {
            return ([], false, parts);
        }

        var volumes = new MultiMaterial.SameLayerAttribution.LayerVolumes();
        foreach (int q in sameInterval)
        {
            foreach ((PartIndex part, MultiMaterial.TrackedRegion section) in MultiMaterial.CrossGroupYield.PartSections(p3[peers[q]]))
            {
                parts.Add((q, part, section));
            }

            volumes.Add(p3[peers[q]]);
        }

        StableSort.Sort(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(parts), Comparer<(int Group, PartIndex Part, MultiMaterial.TrackedRegion Section)>.Create((x, y) => x.Part.CompareTo(y.Part)));
        (MultiMaterial.TrackedRegion[] sections, bool applied) = MultiMaterial.SameLayerAttribution.Apply(parts, plan.Ownership!, key.ObjectIndex, key.Instance, GeoRegionBoolean.Options, volumes: volumes);
        return (sections, applied, parts);
    }

    /// <summary>适用实例中只跨一个细层的单元，① 的结果直接取 P3 规划的 Π。无组合物体的 ① 与组合物体的剖分（<c>RegionUnitCombos</c>）都经这一个函数读 Π。<paramref name="sameInterval"/>
    /// 为层区间与本单元相同的同伴在 <paramref name="peers"/> 中的下标，结果的组号即该下标，按零件序；没有同伴带 Π 时为 null。</summary>
    internal static List<(int Group, PartIndex Part, MultiMaterial.TrackedRegion Section)>? PlannedAttribution(SlicePlan plan, int[] peers, IEnumerable<int> sameInterval)
    {
        List<int> list = [.. sameInterval];
        if (!list.Exists(q => plan.AttributedPartsOf(peers[q]) is not null))
        {
            return null;
        }

        var parts = new List<(int Group, PartIndex Part, MultiMaterial.TrackedRegion Section)>();
        foreach (int q in list)
        {
            IReadOnlyList<(PartIndex Part, MultiMaterial.TrackedRegion Section)> pi = plan.AttributedPartsOf(peers[q])
                ?? throw new InvalidOperationException("internal error: peer slot " + peers[q].ToString(CultureInfo.InvariantCulture) + " of a reclaimed fine layer has no attribution (ADR-040 D13.7)");
            foreach ((PartIndex part, MultiMaterial.TrackedRegion section) in pi)
            {
                parts.Add((q, part, section));
            }
        }

        StableSort.Sort(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(parts), Comparer<(int Group, PartIndex Part, MultiMaterial.TrackedRegion Section)>.Create((x, y) => x.Part.CompareTo(y.Part)));
        return parts;
    }

    /// <summary>每个单元对自己的最终区域：(1) 运算链 k &gt; 170 判不支持 <c>GEO_OP_CHAIN_LIMIT</c>（退出码 3，不进入断言）；(2) 血统含"偏置"为内部错误（70）。M4 与多头路径都做。</summary>
    private static void AssertChainAndLineage(int slot, GroupPlan g, int layer, MultiMaterial.TrackedRegion final)
    {
        if (final.OpCount > MultiMaterial.MultiMaterialRules.GeoOpChainLimit)
        {
            throw SlicingException.Unsupported("GEO_OP_CHAIN_LIMIT.chain", "geo_op_chain_limit", string.Create(CultureInfo.InvariantCulture, $"k={final.OpCount};object={g.Key.ObjectIndex.Value};instance={g.Key.Instance.Value};layer={layer};region=0"), ("object", g.Key.ObjectIndex.Value.ToString(CultureInfo.InvariantCulture)), ("instance", g.Key.Instance.Value.ToString(CultureInfo.InvariantCulture)), ("layer", layer.ToString(CultureInfo.InvariantCulture)), ("region", "0"), ("k", final.OpCount.ToString(CultureInfo.InvariantCulture)), ("max", MultiMaterial.MultiMaterialRules.GeoOpChainLimit.ToString(CultureInfo.InvariantCulture)));
        }

        if ((final.Lineage & MultiMaterial.RegionLineage.Offset) != 0)
        {
            throw new InvalidOperationException("internal error: final region of unit slot " + slot.ToString(CultureInfo.InvariantCulture) + " has an offset in its lineage after P3 (ADR-040 D13.4 invariant (b))");
        }
    }

    /// <summary>
    /// 让出单元对每个 v ∈ Y(u)：<c>OverlapsBeyondTolerance</c>(R_u′, O_v, d) 为真即为内部错误（70）。等厚错开时比较 v 的合法最大打印范围
    /// ⋃_Q (O_Q − ⋃_{P 胜过 Q} O_P)（见 <c>CrossGroupYield.StaggeredReceiverRange</c>）。
    /// </summary>
    private static void AssertReceivers(int slot, MultiMaterial.TrackedRegion final, MultiMaterial.CrossGroupYield.Outcome y)
    {
        for (int e = 0; e < y.Entries.Length; e++)
        {
            if (Geo.RegionChecks.OverlapsBeyondTolerance(final.Region, y.Receivers[e], MultiMaterial.MultiMaterialRules.RegionOverlapTolerance))
            {
                throw new InvalidOperationException("internal error: yielding unit slot " + slot.ToString(CultureInfo.InvariantCulture) + " overlaps receiver slot "
                    + y.Entries[e].Slot.ToString(CultureInfo.InvariantCulture) + " beyond d (ADR-040 D13.4)");
            }
        }
    }

    /// <summary>
    /// 同一（实例，层区间）的断言，由编号最小的同伴的单元做一次，失败为内部错误（70）：(0) 先对全部同伴做运算链上限与血统；(1) 不重叠：不同组的最终区域两两 <c>OverlapsBeyondTolerance</c> 为假；
    /// (2) 不外长：每块 <c>GrowsOutside</c>(A_i, U_0, d) 为假，U_0 = 各同伴 P3 截面（可打印 − 负体积）之并；(3) 不漏块：没有跨组让出时 <c>LeavesGap</c>(U_0, {A_i}, w)
    /// 为假，有跨组让出时移到 P5a（<c>MultiMaterialAssertions.CheckGapWithYield</c>）。
    /// 不外长为真时生产中出黄色 <c>E-SELFCHECK.region_outside</c> 后继续，<paramref name="sink"/> 为 null 或严格模式（测试 / CI）照旧抛异常。
    /// 比较的都是补偿前的 <c>Uncompensated</c>。只有一个同伴、且最终区域就是 U_0 本身（同一对象，未经任何运算）时，三条按定义成立，不做几何运算。
    /// </summary>
    private static void AssertInterval(SlicePlan plan, int slot, int layer, int[] peers, PolygonSet[] own, List<int> sameInterval, int self,
        MultiMaterial.TrackedRegion selfFinal, MultiMaterial.CrossGroupYield.Outcome? selfYield,
        Func<int, (MultiMaterial.TrackedRegion Final, MultiMaterial.CrossGroupYield.Outcome? Yield)> finalOf, Pipeline.Warnings.IWarningSink? sink = null)
    {
        var finals = new List<(int Q, MultiMaterial.TrackedRegion Final)>(sameInterval.Count);
        bool yields = false;
        foreach (int q in sameInterval)
        {
            (MultiMaterial.TrackedRegion f, MultiMaterial.CrossGroupYield.Outcome? y) = q == self ? (selfFinal, selfYield) : finalOf(q);
            yields |= y is { Entries.Length: > 0 };
            finals.Add((q, f));
            AssertChainAndLineage(peers[q], plan.Groups[plan.Layers.UnitOfSlot(peers[q]).Group.Value], layer, f);
        }

        if (sameInterval.Count == 1 && ReferenceEquals(selfFinal.Region, own[self]))
        {
            return;
        }

        var u0Rings = new List<Point2[]>();
        foreach (int q in sameInterval)
        {
            AddRings(u0Rings, own[q]);
        }

        if (u0Rings.Count == 0)
        {
            return;
        }

        PolygonSet u0 = RegionOps.Union(RingInput.FromRings(u0Rings), FillRule.NonZero, GeoRegionBoolean.Options);
        if (plan.AttributedPartsOf(slot) is not null && CoarseMasksOver(plan, slot) is { Count: > 0 } coarse)
        {
            // U_0′ = U_0 − ⋃ M_w（w 与本区间 z 向重叠、层集合不同、跨 ≥ 2 个细层；取 P3 规划数据），细组在 M_w 内合法地让出。
            var mRings = new List<Point2[]>();
            foreach (PolygonSet m in coarse)
            {
                AddRings(mRings, m);
            }

            u0 = RegionOps.Difference(RingInput.FromSet(u0), FillRule.NonZero, RingInput.FromRings(mRings), FillRule.NonZero, GeoRegionBoolean.Options);
        }

        string where = "unit slot " + slot.ToString(CultureInfo.InvariantCulture) + " layer " + layer.ToString(CultureInfo.InvariantCulture);
        for (int a = 0; a < finals.Count; a++)
        {
            for (int b = a + 1; b < finals.Count; b++)
            {
                if (Geo.RegionChecks.OverlapsBeyondTolerance(finals[a].Final.Region, finals[b].Final.Region, MultiMaterial.MultiMaterialRules.RegionOverlapTolerance))
                {
                    throw new InvalidOperationException("internal error: regions of peer slots " + peers[finals[a].Q].ToString(CultureInfo.InvariantCulture) + " and "
                        + peers[finals[b].Q].ToString(CultureInfo.InvariantCulture) + " overlap beyond d at " + where + " (S-MT-002 3.6.4; ADR-040 D13.4)");
                }
            }
        }

        foreach ((int q, MultiMaterial.TrackedRegion f) in finals)
        {
            if (Geo.RegionChecks.GrowsOutside(f.Region, u0, MultiMaterial.MultiMaterialRules.RegionOverlapTolerance))
            {
                string detail = "internal error: region of peer slot " + peers[q].ToString(CultureInfo.InvariantCulture) + " grows outside U0 at " + where + " (S-MT-002 3.6.4; ADR-040 D13.4)";
                if (sink is null || Pipeline.Warnings.SelfCheckWarnings.Strict)
                {
                    throw new InvalidOperationException(detail);
                }

                RegionOutsideWarning(sink, layer, f.Region, u0); // 生产：黄色警告（仅调试可见），照常出件；测试 / CI 照旧抛
            }
        }

        PolygonSet[] pieces = [.. finals.Select(x => x.Final.Region)];
        if (!yields && Geo.RegionChecks.LeavesGap(u0, pieces, MultiMaterial.MultiMaterialRules.RegionGapTolerance))
        {
            if (sink is null)
            {
                throw new InvalidOperationException("internal error: regions leave a gap in U0 at " + where + " (S-MT-002 3.6.4; ADR-040 D13.4)");
            }

            RegionGapWarning(sink, layer, u0, pieces); // 黄色警告
        }
    }

    /// <summary><paramref name="given"/> 并上 <see cref="CoarseMasksOver"/>（组合单元断言的 U_0′）。</summary>
    private static PolygonSet WithCoarseMasks(SlicePlan plan, int slot, PolygonSet given)
    {
        List<PolygonSet> coarse = CoarseMasksOver(plan, slot);
        if (coarse.Count == 0)
        {
            return given;
        }

        var rings = new List<Point2[]>();
        AddRings(rings, given);
        foreach (PolygonSet m in coarse)
        {
            AddRings(rings, m);
        }

        return RegionOps.Union(RingInput.FromRings(rings), FillRule.NonZero, GeoRegionBoolean.Options);
    }

    /// <summary>与单元 <paramref name="slot"/> 同实例、层集合不同、z 向正长度重叠且跨 ≥ 2 个细层的单元的公共形状 M_w（P3 规划数据）。</summary>
    private static List<PolygonSet> CoarseMasksOver(SlicePlan plan, int slot)
    {
        UnitRef u = plan.Layers.UnitOfSlot(slot);
        GroupPlan g = plan.Groups[u.Group.Value];
        LayerSpec self = plan.Layers.LayerOfSlot(slot);
        var result = new List<PolygonSet>();
        foreach (GroupPlan h in plan.Groups)
        {
            if (h.FirstGroupOfInstance != g.FirstGroupOfInstance || h.Id == g.Id || h.CommonMasks is null || h.Layers.Layers.SequenceEqual(g.Layers.Layers))
            {
                continue;
            }

            for (int k = 0; k < h.Layers.Count; k++)
            {
                LayerSpec l = h.Layers[k];
                if (Math.Min(l.TopNm, self.TopNm) - Math.Max(l.BottomNm, self.BottomNm) > 0 && h.MaskOf(k) is { Count: > 0 } m)
                {
                    result.Add(m);
                }
            }
        }

        return result;
    }

    private static bool NeedsCompensation(RegionParameters rp, int layer) =>
        rp.ElephantFootNm != 0 && layer < Math.Max(1, rp.ElephantFootLayers);

    // 补偿参数的支持范围：各项给出自己的原因码与键名。
    private static void CheckRegionParameters(RegionParameters rp)
    {
        if (rp.ElephantFootNm < 0)
        {
            // 向外补偿与 R_k ∩ U′ 的规则待方案侧（Q301-7）；答复前判不支持。
            throw SlicingException.Unsupported("E-SLC-UNSUPPORTED-EF-OUTWARD.outward", "elefant_foot_compensation", rp.ElephantFootNm.ToString(CultureInfo.InvariantCulture));
        }

    }

    // 照原版 ElephantFootCompensation 变量内缩；小块与结果分裂的块原样保留（计入保护数）。
    private static (PolygonSet Result, int Protected) ElephantFoot(PolygonSet u, long e, double minWidthNm, Point2 origin) =>
        u.Count == 0 || e <= 0 ? (u, 0) : ElephantFootCompensation.Apply(u, minWidthNm, e, origin);

    /// <summary>第 <paramref name="layer"/> 层的象脚补偿量 e_i = e − (e / N)·i（原版线性递减；N 缺失或为 0 按 1），一次 HalfUp 取整到 nm。</summary>
    private static long ElephantFootAt(RegionParameters rp, int layer)
    {
        int n = Math.Max(1, rp.ElephantFootLayers);
        return layer >= n ? 0 : (long)Numerics.Rounding.HalfUp((Int128)rp.ElephantFootNm * (n - layer), n);
    }

    /// <summary>原版外墙流量的 w_min = 线宽 + 线距（第 0 层取 `initial_layer_line_width`，其余层取 `outer_wall_line_width`；线距按 γ 口径，h 为该层层厚）。</summary>
    private static double ElephantFootMinWidth(RegionParameters rp, int layer, long heightNm)
    {
        long w = layer == 0 ? rp.FirstLayerOuterWidthNm : rp.OuterWallWidthNm;
        if (w <= 0)
        {
            return 0;
        }

        // 原版 Flow 为单精度：width() + spacing()，spacing = w − h·float(1 − π/4)，再转 double 并 scale_（÷ SCALING_FACTOR）
        // 〔照 Lix ElephantFootCompensation.cpp、Flow.cpp〕。benchy 首层 0.5/0.25：946349.5016 nm（整数口径 946350）。
        float wf = (float)(w / 1e6), hf = (float)(heightNm / 1e6);
        float sf = wf - (hf * (float)(1.0 - (0.25 * Math.PI)));
        return (double)(wf + sf) / 1e-6;
    }

    // ∪ 可打印截面 − ∪ 负体积截面；只有一个非空可打印截面且没有负体积时直接取它（已是规范形式）。
    private static (PolygonSet Region, PartIndex[] Contributing) Own(IRegionBoolean boolean, SliceRawResult unit) => OwnOf(boolean, unit.Parts.ToArray());

    /// <summary>O = ⋃ 可打印截面 − ⋃ 负体积截面；P4 与细层预切共用。</summary>
    internal static (PolygonSet Region, PartIndex[] Contributing) OwnOf(IRegionBoolean boolean, IReadOnlyList<PartSection> parts)
    {
        var printable = new List<Point2[]>();
        var negative = new List<Point2[]>();
        var contributing = new List<PartIndex>();
        PolygonSet? single = null;
        foreach (PartSection s in parts)
        {
            if (s.Role == PartRole.Printable)
            {
                if (s.Section.Count > 0)
                {
                    AddRings(printable, s.Section);
                    contributing.Add(s.Part);
                    single = s.Section;
                }
            }
            else if (s.Role == PartRole.Negative)
            {
                AddRings(negative, s.Section);
            }
        }

        if (contributing.Count > 0 && negative.Count > 0 && NegativeBeforePrintable(parts))
        {
            return (Sequential(boolean, parts), [.. contributing]);
        }

        PolygonSet region = contributing.Count == 0 ? PolygonSet.Empty
            : negative.Count == 0 && contributing.Count == 1 ? single!
            : boolean.Combine(BooleanKind.Difference, printable, FillRule.NonZero, negative, FillRule.NonZero);
        return (region, [.. contributing]);
    }

    /// <summary>有负体积排在某个可打印零件之前（按零件序号，即原版 ModelVolume::id 次序）。</summary>
    private static bool NegativeBeforePrintable(IReadOnlyList<PartSection> parts)
    {
        int firstNegative = int.MaxValue;
        int lastPrintable = int.MinValue;
        foreach (PartSection s in parts)
        {
            if (s.Role == PartRole.Negative && s.Section.Count > 0)
            {
                firstNegative = Math.Min(firstNegative, s.Part.Value);
            }
            else if (s.Role == PartRole.Printable && s.Section.Count > 0)
            {
                lastPrintable = Math.Max(lastPrintable, s.Part.Value);
            }
        }

        return firstNegative < lastPrintable;
    }

    /// <summary>
    /// 负体积只减去按零件序号排在它之前的可打印零件〔照 Lix PrintObjectSlice.cpp：按体积 id 次序，负体积对它之前的非负体积切片做 diff，
    /// 之后的零件不受影响〕：按序号依次并入可打印截面、遇负体积即减。
    /// </summary>
    private static PolygonSet Sequential(IRegionBoolean boolean, IReadOnlyList<PartSection> parts)
    {
        var ordered = new List<PartSection>(parts);
        StableSort.Sort(ordered, Comparer<PartSection>.Create((a, b) => a.Part.Value.CompareTo(b.Part.Value)));
        var acc = new List<Point2[]>();
        bool any = false;   // 运算次数与 OwnOpCount 逐次对应：见过可打印截面后每个负体积一次差集，最后一次并
        foreach (PartSection s in ordered)
        {
            if (s.Section.Count == 0)
            {
                continue;
            }

            if (s.Role == PartRole.Printable)
            {
                AddRings(acc, s.Section);
                any = true;
            }
            else if (s.Role == PartRole.Negative && any)
            {
                var neg = new List<Point2[]>();
                AddRings(neg, s.Section);
                PolygonSet carved = boolean.Combine(BooleanKind.Difference, acc, FillRule.NonZero, neg, FillRule.NonZero);
                acc.Clear();
                AddRings(acc, carved);
            }
        }

        return boolean.Combine(BooleanKind.Union, acc, FillRule.NonZero, [], FillRule.NonZero);
    }

    private static Messages.MessageText PartOverlapMessage<T>(IEnumerable<T> parts, long topNm, Int128 overlap2) => Messages.MessageTable.Text(
        "W-SLC-PART-OVERLAP",
        ("parts", string.Join(",", parts)),
        ("top_nm", topNm.ToString(CultureInfo.InvariantCulture)),
        ("overlap2_nm2", overlap2.ToString(CultureInfo.InvariantCulture)));

    /// <summary>按区域合层的 P4 单元：区域取成段后的截面，层取本组的层（厚度 = 段长 × G_o）；不做跨组让出。原版合层只改 <c>slices</c>，补偿已在细层上做过，三套区域同取成段截面。</summary>
    private static SliceUnitResult PlannedRegionUnit(SlicePlan plan, UnitContext ctx, GroupPlan g, MultiHead.PlannedUnit pu, int i)
    {
        foreach ((WarningCode code, WarningLocation location, Messages.MessageText message) in pu.P4Warnings ?? [])
        {
            Warn(plan, ctx, code, location, message);
        }

        if (pu.Template is not { } t || pu.Compensated.Count == 0)
        {
            return new SliceUnitResult([]);
        }

        var d = new RegionDescriptor(t.ObjectIndex, t.Instance, new RegionGroupId(g.Id), g.Layers[i], t.Filament, t.Tool, t.Parts.ToArray(), t.Config, t.Compensation) { Roles = t.Roles, Configured = t.Configured, WallRun = pu.WallRun, WallSplit = pu.WallSplit, SurfaceCombine = pu.SurfaceCombine, FineHeightNm = pu.FineHeightNm, FineLayerIndex = pu.FineLayerIndex };
        return new SliceUnitResult([new LayerRegion(d, pu.Compensated, pu.XyCompensated, pu.Uncompensated) { FillParts = pu.FillParts }]);
    }

    private static void Warn(SlicePlan plan, UnitContext ctx, WarningCode code, WarningLocation location, Messages.MessageText message)
    {
        if (WarningRegistry.IsRegistered(code))
        {
            ctx.Warn(code, location, message);
        }
        else
        {
            (plan.UnregisteredWarnings[ctx.Index] ??= []).Add((code, location, message));
        }
    }

    /// <summary>
    /// 不漏块检查让出之外仍漏的部分：黄色 <c>E-SELFCHECK.region_gap</c>（不拦打印），切片继续。
    /// 漏缝几何 = U_0 − ⋃ offset(覆盖, w)（与 <c>LeavesGap</c> 同一口径），最宽处按 <see cref="PaintOpeningLoss.WidthText"/>。
    /// 统一检查入口（测试 / CI 中抛异常）尚未建，此处为最小实现：所有模式都出警告。
    /// </summary>
    internal static void RegionGapWarning(Pipeline.Warnings.IWarningSink sink, int layer, PolygonSet u0, PolygonSet[] covered)
    {
        var rings = new List<Point2[]>();
        foreach (PolygonSet c in covered)
        {
            AddRings(rings, Geo.RegionChecks.Expand(c, MultiMaterial.MultiMaterialRules.RegionGapTolerance));
        }

        PolygonSet gap = rings.Count == 0 ? u0 : RegionOps.Difference(RingInput.FromSet(u0), FillRule.NonZero, RingInput.FromRings(rings), FillRule.NonZero, GeoRegionBoolean.Options);
        sink.Warn(Pipeline.Warnings.SelfCheckWarnings.SelfCheck, new Pipeline.Warnings.WarningLocation(),
            Messages.MessageTable.Text("E-SELFCHECK.region_gap", ("layer", (layer + 1).ToString(CultureInfo.InvariantCulture)), ("width", PaintOpeningLoss.WidthText(gap))));
    }

    /// <summary>
    /// 不外长断言在生产中的降级（ADR-057 4.2、8.1；D-FIX-006）：黄色 <c>E-SELFCHECK.region_outside</c>（不拦打印，D-UI-029 仅调试），切片照常继续，
    /// 区域照算出的样子交给后续阶段。外长部分 = 区域 − U_0，最宽处按 <see cref="PaintOpeningLoss.WidthText"/>。
    /// 严格模式（<see cref="Pipeline.Warnings.SelfCheckWarnings.Strict"/>，测试 / CI）照旧抛内部错误。
    /// </summary>
    internal static void RegionOutsideWarning(Pipeline.Warnings.IWarningSink sink, int layer, PolygonSet region, PolygonSet u0)
    {
        PolygonSet outside = RegionOps.Difference(RingInput.FromSet(region), FillRule.NonZero, RingInput.FromSet(u0), FillRule.NonZero, GeoRegionBoolean.Options);
        sink.Warn(Pipeline.Warnings.SelfCheckWarnings.SelfCheck, new Pipeline.Warnings.WarningLocation(),
            Messages.MessageTable.Text("E-SELFCHECK.region_outside", ("layer", (layer + 1).ToString(CultureInfo.InvariantCulture)), ("width", PaintOpeningLoss.WidthText(outside))));
    }

    internal static void AddRings(List<Point2[]> target, PolygonSet set)
    {
        for (int p = 0; p < set.Count; p++)
        {
            Polygon poly = set[p];
            target.Add(poly.Outer.ToArray());
            for (int h = 0; h < poly.HoleCount; h++)
            {
                target.Add(poly.Hole(h).ToArray());
            }
        }
    }

    internal static List<Point2[]> RingsOf(PolygonSet set)
    {
        var list = new List<Point2[]>();
        AddRings(list, set);
        return list;
    }
}

/// <summary>一个区域组的规划（内部）。</summary>
internal sealed class GroupPlan(int id, RegionGroupKey key, ToolId tool, long zBase, long zTop, LayerSet layers, int[] printable, int[] negative, int firstGroupOfInstance, long[][]? subHeights = null)
{
    private readonly long[][]? _subHeights = subHeights;

    /// <summary>第 <paramref name="layer"/> 层的子高度集合 S_u（相对 z_b 的打印高度，升序）；M4 为空。</summary>
    public long[] SubHeights(int layer) => _subHeights is null ? [] : _subHeights[layer];

    public int Id { get; } = id;

    public RegionGroupKey Key { get; } = key;

    public ToolId Tool { get; } = tool;

    public long ZBase { get; } = zBase;

    public long ZTop { get; } = zTop;

    public LayerSet Layers { get; } = layers;

    public int[] Printable { get; } = printable;

    public int[] Negative { get; } = negative;

    public int FirstGroupOfInstance { get; } = firstGroupOfInstance;

    /// <summary>筏抬升 object_print_z_min（nm）；无筏为 0。层的打印 Z 已含它，物体坐标 = 打印 Z − 它。</summary>
    public long LiftNm { get; init; }

    /// <summary>本组切片的修饰体（场景零件下标）：只有实例的第一个组切，其余组为空。</summary>
    public int[] Modifiers { get; init; } = [];

    /// <summary>按区域合层的区域组：各层的 P3 截面与 P4 区域已在细层影子规划上求出，单元直接取用；其余组为 null。</summary>
    internal MultiHead.PlannedRegionGroup? Planned { get; init; }

    /// <summary>粗层的公共形状：M = 所跨各细层组区域 F_g(i) 之交；跨两个以上细层的层非空，其余为 null。单头与倍数为 1 的组整体为 null。</summary>
    public PolygonSet?[]? CommonMasks { get; init; }

    /// <summary>与 <see cref="CommonMasks"/> 对应的取零件截面的细层切片高度（相对 z_b）：取所跨最上一个细层。</summary>
    public long[]? MaskHeights { get; init; }

    public PolygonSet? MaskOf(int layer) => CommonMasks?[layer];

    /// <summary>Π：按本组层号，只跨一个细层、且该细层施加过归属的层为本组各零件归属之后的截面（零件序），其余层为 null；不适用的组整体为 null。</summary>
    public IReadOnlyList<(PartIndex Part, MultiMaterial.TrackedRegion Section)>?[]? FineAttributedParts { get; init; }

    /// <summary>多头独立层高的成段倍数 N_g；单头与 M4 为 1。</summary>
    public int LayerMultiple { get; init; } = 1;

    /// <summary>倍数 &gt; 1 的组各细层的组区域 F_g(f)（可打印之并减负体积；开了悬垂可打印化时为锥体之后的），下标为本实例细网格的细层号，第 0 层为 null。供 P4 在细层上做 XY 补偿后再求交〔照 Lix
    /// PrintObjectSlice.cpp〕。其余组为 null。</summary>
    public PolygonSet[]? FineSections { get; init; }
}
