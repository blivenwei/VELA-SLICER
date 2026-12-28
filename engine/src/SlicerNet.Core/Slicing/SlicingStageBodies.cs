using System;
using System.Collections.Generic;
using System.Linq;
using SlicerNet.Core.Config;
using SlicerNet.Core.Model;
using SlicerNet.Core.Pipeline;

namespace SlicerNet.Core.Slicing;

/// <summary>P3 的阶段输出（经 <c>run.Publish</c> 发布，P4 经数据边 <c>run.Upstream&lt;SliceStageOutput&gt;(30)</c> 读取）：P3 规划结果与 P3 槽位。不可变，不经共享可变对象传递。</summary>
public sealed class SliceStageOutput
{
    private readonly UnitSlot<SliceRawResult>[] slots;

    public SliceStageOutput(SlicePlan plan, UnitSlot<SliceRawResult>[] slots)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(slots);
        Plan = plan;
        this.slots = (UnitSlot<SliceRawResult>[])slots.Clone();
    }

    public SlicePlan Plan { get; }

    public ReadOnlySpan<UnitSlot<SliceRawResult>> Slots => slots;

    /// <summary>有筏物体的筏规划（物体下标；P2 求出、P3 照用，P5a 并入输出层表）；全部无筏时为 null。</summary>
    public IReadOnlyDictionary<int, RaftPlan>? Rafts { get; init; }
}

/// <summary>P3 切片的阶段体：构造时取得 P3 声明键的 <see cref="ConfigView"/>，入口从视图读取 <see cref="SliceParameters"/>（无缺省值，缺失报不支持），读取 P0 的 <see
/// cref="PreparedScene"/>，按单元运行，最后发布 <see cref="SliceStageOutput"/>。</summary>
public sealed class SliceStageBody : StageBody
{
    private readonly ConfigView view;
    private readonly FilamentMap filaments;
    private readonly IPartFilaments partFilaments;
    private readonly IRegionConfigResolver configResolver;
    private readonly bool multiHeadReleased;

    public SliceStageBody(ConfigView view, FilamentMap filaments, IPartFilaments partFilaments, IRegionConfigResolver configResolver)
        : this(view, filaments, partFilaments, configResolver, Pipeline.Stages.SlicingSupportRules.MultiHeadIndependentLayerHeightsReleased)
    {
    }

    /// <param name="multiHeadReleased">
    /// 多头独立层高的放行开关；生产路径取 <c>SlicingSupportRules.MultiHeadIndependentLayerHeightsReleased</c>（关闭）。
    /// 关闭时不读 P2 的输出、不进多头路径；打开时经数据边读取 P2 冻结的 <see cref="MultiHead.GridPlanResult"/>。
    /// </param>
    internal SliceStageBody(ConfigView view, FilamentMap filaments, IPartFilaments partFilaments, IRegionConfigResolver configResolver, bool multiHeadReleased)
        : base(SlicingStages.SliceStageId)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(filaments);
        ArgumentNullException.ThrowIfNull(partFilaments);
        ArgumentNullException.ThrowIfNull(configResolver);
        this.view = view;
        this.filaments = filaments;
        this.partFilaments = partFilaments;
        this.configResolver = configResolver;
        this.multiHeadReleased = multiHeadReleased;
    }

    /// <summary>P1 的配置组合表；为 null 时修饰体判不支持、区域取表项 0。</summary>
    public IRegionCombos? Combos { get; init; }

    /// <summary>混色的切片期解析；为 null 时没有虚拟号。</summary>
    internal Mixed.MixedSlicing? Mixed { get; init; }

    internal bool MixedSlots { get; init; }

    /// <summary>逐层换料：起作用时由 P1 给出，原样交 <see cref="SliceSettings.ToolChanges"/>。</summary>
    public LayerToolChanges? ToolChanges { get; init; }

    /// <summary>有高度范围的物体各范围的层高；多头独立层高启用时不用（P2 已判不支持组合）。</summary>
    public IReadOnlyDictionary<int, RangeLayerHeight[]>? RangeHeights { get; init; }

    /// <summary>有层高曲线的物体的曲线；为空时只按 <see cref="RangeHeights"/>。</summary>
    public IReadOnlyDictionary<int, long[]>? LayerProfiles { get; init; }

    /// <summary>有高度范围或层高曲线的物体的 <c>min_layer_height</c>（探测高度）；缺项取 0.01 mm。</summary>
    public IReadOnlyDictionary<int, long>? ProbeMinLayers { get; init; }

    /// <summary>物体层高与工艺层高不同的物体的物体层高；P2 已对不为正的值报错，这里只用正值。</summary>
    public IReadOnlyDictionary<int, long>? ObjectLayers { get; init; }

    /// <summary>物体（物体下标）所在区域表项的 P3 视图；只读 <c>slicing_mode</c>、<c>slice_closing_radius</c>。为空时全部物体取全局值。</summary>
    public IReadOnlyDictionary<int, ConfigView>? ObjectViews { get; init; }

    /// <summary>区域配置表各表项的 P3 视图（下标即表项号）；多头独立层高时组合物体的细层锥体按区域表项读 <c>make_overhang_printable</c>。为空时按物体参数的开关。</summary>
    public IReadOnlyList<ConfigView>? EntryViews { get; init; }

    /// <summary>按区域合层所需的 P4、P5、P6 视图；为 null 时不做（多头独立层高启用时的涂色、改耗材组合与倍数 &gt; 1 的物体须有）。</summary>
    internal MultiHead.RegionRunViews? RegionRunViews { get; init; }

    /// <summary>物体（物体下标）各打印区域所在的区域表项（Z 抗锯齿按打印区域取开关与 <c>zaa_min_z</c>）；为 null 时全部物体只取表项 0。</summary>
    internal Func<int, IEnumerable<int>>? ObjectRegionEntries { get; init; }

    /// <summary>各物体的 Z 抗锯齿切片面偏移〔照 Lix PrintObjectSlice.cpp〕：物体的打印区域中 <c>zaa_enabled</c> 为真者的 <c>zaa_min_z</c> 取最小；没有开着的区域不在表中。</summary>
    private Dictionary<int, long>? ZaaOffsets(PreparedScene scene)
    {
        Dictionary<int, long>? result = null;
        var seen = new HashSet<int>();
        foreach (PreparedPart p in scene.Parts)
        {
            int obj = p.ObjectIndex.Value;
            if (!seen.Add(obj))
            {
                continue;
            }

            long? best = null;
            foreach (int e in ObjectRegionEntries?.Invoke(obj) ?? [0])
            {
                ConfigView v = EntryViews is { } ev && e < ev.Count ? ev[e] : view;
                if (v.GetBool("zaa_enabled") is { IsOk: true, Value: true })
                {
                    long z = SliceParameters.Require(v.GetZNm("zaa_min_z"), "zaa_min_z");
                    best = best is long b ? Math.Min(b, z) : z;
                }
            }

            if (best is long off)
            {
                (result ??= [])[obj] = off;
            }
        }

        return result;
    }

    public override void Execute(PipelineRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        PreparedScene scene = run.Upstream<PreparedScene>(SlicingStages.LoadStageId);
        SliceParameters parameters = SlicingFailures.Guard(() => SliceParameters.FromView(view));
        Dictionary<int, SliceParameters>? objectSlice = ObjectViews is { Count: > 0 }
            ? SlicingFailures.Guard(() => ObjectViews.ToDictionary(kv => kv.Key, kv => parameters.WithObjectFrom(kv.Value)))
            : null;
        (MultiHead.GridPlan? grid, MultiHead.PlanIdentity? identity, long? dMin) = multiHeadReleased ? PlanMultiHead(run, scene) : (null, null, null);
        Dictionary<int, long>? objectLayers = ObjectLayers?.Where(kv => kv.Value > 0).ToDictionary(kv => kv.Key, kv => kv.Value);
        long ditherStepNm = DitherStep.Read(view, out _); // 抖动 Z 步长；写坏的键 P2 已判
        MixedLayerHeights? mixedLayers = MixedLayerHeights.Create(scene, Mixed, view); // 混色层高改写，P2 同一求法
        ILayerHeightPolicy? layering = grid is null && (RangeHeights is { Count: > 0 } || LayerProfiles is { Count: > 0 } || objectLayers is { Count: > 0 } || ditherStepNm > 0 || mixedLayers is not null)
            ? new ObjectLayerHeights(parameters.FirstLayerNm, parameters.LayerNm, RangeHeights ?? new Dictionary<int, RangeLayerHeight[]>(), LayerProfiles, ProbeMinLayers, objectLayers, ditherStepNm, mixedLayers)
            : null;
        // 多头独立层高启用时按曲线 / 高度范围求层：物体层高取 G_o，同 P2 JudgeVariableLayers 的层表。
        ObjectLayerHeights? multiHeadLayering = grid is { Enabled: true } && (RangeHeights is { Count: > 0 } || LayerProfiles is { Count: > 0 } || ditherStepNm > 0 || mixedLayers is not null)
            ? new ObjectLayerHeights(parameters.FirstLayerNm, parameters.LayerNm, RangeHeights ?? new Dictionary<int, RangeLayerHeight[]>(), LayerProfiles, ProbeMinLayers, MultiHead.MultiHeadLayering.ObjectLayers(grid, objectLayers), ditherStepNm, mixedLayers)
            : null;
        // 筏：照用 P2 求出的各物体筏规划，不重读筏键。
        IReadOnlyDictionary<int, RaftPlan>? rafts = run.TryUpstream(SlicingStages.CheckStageId, out Pipeline.Stages.SupportCheckResult? p2) ? p2.Rafts : null;
        // 多头独立层高：锥体在细层上、成段之前做，P3 按物体所在表项的视图读锥体三键。
        Func<Model.ObjectIndex, RegionParameters>? planCone = grid is { Enabled: true }
            ? obj => SlicingFailures.Guard(() => RegionParameters.ConeOnlyFrom(ObjectViews is not null && ObjectViews.TryGetValue(obj.Value, out ConfigView? ov) ? ov : view))
            : null;
        // 有组合的物体：开关按各区域表项，角度、孔面积与层高按物体所在表项（开关关着时也读），同 P4 ConicalOverhang.Compute 的组合分支。
        Func<Model.ObjectIndex, RegionParameters>? planComboCone = grid is { Enabled: true }
            ? obj =>
            {
                ConfigView ov = ObjectViews is not null && ObjectViews.TryGetValue(obj.Value, out ConfigView? v) ? v : view;
                return SlicingFailures.Guard(() => RegionParameters.WithConicalKeys(RegionParameters.ConeOnlyFrom(ov), ov));
            }
            : null;
        bool[]? coneSwitches = grid is { Enabled: true } && EntryViews is { } entries
            ? SlicingFailures.Guard(() => entries.Select(e => SliceParameters.Require(e.GetBool("make_overhang_printable"), "make_overhang_printable")).ToArray())
            : null;
        IReadOnlyDictionary<int, long>? zaa = SlicingFailures.Guard(() => ZaaOffsets(scene));
        var settings = new SliceSettings(parameters, filaments) { ZaaSliceOffsets = zaa, Mixed = Mixed, MixedSlots = MixedSlots, ToolChanges = ToolChanges, PartFilaments = partFilaments, ConfigResolver = configResolver, Combos = Combos, MultiHead = grid, MultiHeadIdentity = identity, MultiHeadMinNozzleNm = dMin, LayerHeightsOverride = layering, MultiHeadLayering = multiHeadLayering, ObjectSlice = objectSlice, Rafts = rafts, PlanConeOf = planCone, PlanComboConeOf = planComboCone, PlanConeEntrySwitches = coneSwitches, OverlapAreaCarving = view.GetBool(Config.OverlapAreaCarving.Key) is { IsOk: true, Value: true } };
        SlicingFailures.Guard(() => { SlicingStages.CheckZaa(scene.Parts, settings); return 0; }); // 先于按区域合层的影子规划（拒多头）
        if (grid is { Enabled: true } && RegionRunViews is { } rrViews)
        {
            // 按区域合层：适用物体先在细层影子规划上切片、分区域并逐区域成段，多头规划按区域建组。
            settings = settings with { RegionRuns = SlicingFailures.Guard(() => MultiHead.RegionRunPass.Build(scene, settings, grid, rrViews, rafts, run.Options)) };
            foreach (MultiHead.RegionRunWarning w in settings.RegionRuns?.Warnings ?? [])
            {
                run.StageWarnings.Warn(Array.Find(SlicingWarnings.RegionRun, c => c.Code == w.Code)!,
                    w.ObjectIndex >= 0 ? new Pipeline.Warnings.WarningLocation(new ObjectIndex(w.ObjectIndex)) : default, w.Text);
                run.RegionValidateWarnings?.Add(w);
            }
        }

        SlicePlan plan = SlicingStages.Plan(scene, settings, run.Options.MaxDegreeOfParallelism, run.Options.Progress, run.Options.Cancellation);
        plan.Copies = SliceCopies.Of(plan);
        run.Plan = plan.Layers;
        UnitSlot<SliceRawResult>[] slots = run.RunUnits(SlicingStages.SliceBody(plan), plan.Copies?.Slots<SliceRawResult>(static (shift, r) => shift.Move(r)));
        run.Publish(new SliceStageOutput(plan, slots) { Rafts = rafts });
    }

    /// <summary>
    /// 消费 P2 冻结的基础网格规划：不读层高配置键，不调用 <see cref="MultiHead.GridLayerPlanner"/>。区域组取自场景零件，头取 P1 的映射，须与 P2 的头集合、身份一致。
    /// P2 结果缺失或身份失配、P2 已判过但结果仍有错误，都是内部错误（P3 阶段级失败，退出码 70），不在 P3 静默重算。
    /// </summary>
    private (MultiHead.GridPlan? Grid, MultiHead.PlanIdentity? Identity, long? MinNozzleNm) PlanMultiHead(PipelineRun run, PreparedScene scene)
    {
        Pipeline.Stages.SupportCheckResult p2 = run.Upstream<Pipeline.Stages.SupportCheckResult>(SlicingStages.CheckStageId);
        if (!p2.GridPlanned)
        {
            throw new InvalidOperationException("internal error: P2 did not publish a grid plan (ADR-040 D13.1)");
        }

        if (p2.GridPlan is not MultiHead.GridPlanResult result)
        {
            return (null, null, null); // 未启用：兼容路径，与 M4 相同（MT-02）
        }

        foreach (MultiHead.GridPlanIssue i in result.Plan.Issues)
        {
            if (i.IsError)
            {
                throw new InvalidOperationException("internal error: P3 received a grid plan with " + i.Code + " although P2 passed (D-MT-001 2.1)");
            }
        }

        var objects = new SortedDictionary<int, (string Name, SortedDictionary<(int Inst, int Fil), int> Groups)>();
        foreach (PreparedPart p in scene.Parts)
        {
            if (p.Kind != ScenePartKind.Printable || !p.InstancePrintable)
            {
                continue;
            }

            FilamentId f = p.Filament ?? partFilaments.FilamentOf(p.ObjectIndex, p.PartIndex);
            if (!objects.TryGetValue(p.ObjectIndex.Value, out var entry))
            {
                entry = (p.Label, new SortedDictionary<(int, int), int>());
                objects[p.ObjectIndex.Value] = entry;
            }

            entry.Groups[(p.InstanceIndex.Value, f.Value)] = filaments.ToolOf(Mixed?.Representative(f) ?? f).Value;
        }

        var list = new List<MultiHead.MultiHeadObject>();
        foreach (KeyValuePair<int, (string Name, SortedDictionary<(int Inst, int Fil), int> Groups)> o in objects)
        {
            var groups = new List<MultiHead.MultiHeadGroup>();
            foreach (KeyValuePair<(int Inst, int Fil), int> g in o.Value.Groups)
            {
                groups.Add(new(new Model.RegionGroupKey(new Model.ObjectIndex(o.Key), new Model.InstanceIndex(g.Key.Inst), new FilamentId(g.Key.Fil)), g.Value));
            }

            list.Add(new(new Model.ObjectIndex(o.Key), o.Value.Name, groups));
        }

        return (result.ForP3Groups(list, run.Objects), result.Identity, result.Input.UsedHeads.Min(h => h.NozzleNm));
    }
}

/// <summary>P4 区域的阶段体。<paramref name="viewFor"/> 给出单元区域组的 P4 视图，单元入口从视图读取 <see cref="RegionParameters"/>（无缺省值）；经数据边读取 P3 的 <see
/// cref="SliceStageOutput"/>。</summary>
public sealed class RegionStageBody : StageBody
{
    private readonly Func<Model.RegionGroupKey, ConfigView> viewFor;

    /// <param name="viewFor">各区域组的 P4 视图。</param>
    public RegionStageBody(Func<Model.RegionGroupKey, ConfigView> viewFor)
        : base(SlicingStages.RegionStageId)
    {
        ArgumentNullException.ThrowIfNull(viewFor);
        this.viewFor = viewFor;
    }

    /// <summary>物体（物体下标）所在区域表项的 P4 视图；只读尺寸补偿四键。为空时全部物体取 <c>viewFor</c> 的值。</summary>
    public IReadOnlyDictionary<int, ConfigView>? ObjectViews { get; init; }

    /// <summary>区域配置表各表项的 P4 视图（下标即表项号）；互锁梁按区域表项读外墙线宽。为空时取 <c>viewFor</c> 的值。</summary>
    public IReadOnlyList<ConfigView>? EntryViews { get; init; }

    public override void Execute(PipelineRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        SliceStageOutput upstream = run.Upstream<SliceStageOutput>(SlicingStages.SliceStageId);

        SlicePlan plan = upstream.Plan;
        ReadOnlySpan<UnitSlot<SliceRawResult>> slots = upstream.Slots;
        var p3 = new SliceRawResult[slots.Length];
        for (int t = 0; t < p3.Length; t++)
        {
            p3[t] = slots[t].Value ?? throw new InvalidOperationException("P3 slot without value");
        }

        UnitSlot<SliceUnitResult>[] p4 = run.RunUnits(Body(plan, p3, upstream.Rafts, viewFor, ObjectViews, EntryViews, null, run.Options.MaxDegreeOfParallelism, run.Options.Cancellation),
            plan.Copies?.Slots<SliceUnitResult>(static (shift, r) => shift.Move(r), regions: true), byMergeOrder: true);

        // 孔转多边形孔：全部单元求出之后、下游读取之前就地改写已发布的槽位〔照 Lix PrintObjectSlice.cpp：fix_slicing_errors 之后、groupingVolumesForBrim /
        // apply_extruder_layer_heights 之前〕。区域键按区域所在表项的视图读。
        IReadOnlyList<ConfigView>? entries = EntryViews;
        SlicingFailures.Guard(() =>
        {
            Polyholes.Apply(plan, p4, d => entries is not null && d.Config.Index < entries.Count ? entries[d.Config.Index] : viewFor(new Model.RegionGroupKey(d.ObjectIndex, d.Instance, d.Filament)), run.Options.Cancellation);
            return 0;
        });
    }

    /// <summary>P4 单元体连同单元运行之前的按实例预算（锥体、涂色、互锁梁）。P3 按区域合层的细层影子规划用同一函数。</summary>
    internal static Func<UnitContext, SliceUnitResult> Body(SlicePlan plan, SliceRawResult[] p3, IReadOnlyDictionary<int, RaftPlan>? rafts,
        Func<Model.RegionGroupKey, ConfigView> viewFor, IReadOnlyDictionary<int, ConfigView>? objectViews, IReadOnlyList<ConfigView>? entryViews,
        Func<Model.ObjectIndex, Model.InstanceIndex, int[]?>? colourMultiples, int maxDegree, System.Threading.CancellationToken cancellation)
    {
        var tools = new Dictionary<Model.RegionGroupKey, int>();
        foreach (GroupPlan g in plan.Groups)
        {
            tools.TryAdd(g.Key, g.Tool.Value);
        }

        // 表面浮雕混色夺取的壳厚：按区域的 P4 视图与给定物理头读线宽、墙圈数。
        Func<Model.RegionGroupKey, RegionConfigRef?, int, RegionParameters>? EmbossParametersOf = plan.Settings.Mixed?.SurfaceEmboss is not null
            ? (key, entry, head) => RegionParameters.FromView(entry is { } e && entryViews is not null ? entryViews[e.Index] : viewFor(key), head)
            : null;

        // 象脚 w_min 的外墙线宽按区域组的物理头解析；尺寸补偿四键按物体所在表项的视图。
        RegionParameters ParametersOf(Model.RegionGroupKey key)
        {
            RegionParameters rp = RegionParameters.FromView(viewFor(key), tools.TryGetValue(key, out int head) ? head : -1);
            rp = objectViews is not null && objectViews.TryGetValue(key.ObjectIndex.Value, out ConfigView? ov) ? rp.WithCompensationFrom(ov) : rp;
            rp = UniformEntryView(key) is { } uv ? rp.WithConicalSwitchFrom(uv) : rp; // 多头单一表项物体的悬垂开关按该表项

            // 有筏的物体不做象脚补偿（只在直接打在床面上时做）〔照 Lix PrintObjectSlice.cpp〕。
            return rafts is not null && rafts.ContainsKey(key.ObjectIndex.Value) ? rp with { ElephantFootNm = 0 } : rp;
        }

        // 悬垂可打印化：P4 单元运行之前按实例自顶向下求锥体改动；组合物体按打印区域，区域取组合路径锥体之前的剖分。
        Dictionary<int, ConicalOverhang.Delta>? cones = SlicingFailures.Guard(() => ConicalOverhang.Compute(plan, p3, ParametersOf, maxDegree, cancellation,
            (slot, sink) => SlicingStages.CombosBeforeCompensation(plan, p3, ParametersOf, null, slot, sink, cancellation),
            entryViews is null ? null : entry => entryViews[entry.Index], ObjectViewOf, entryViews?.Count ?? 0)); // 角度、孔面积、层高按物体所在表项（同区域组路径）
        // 多色涂色分割：锥体之后、P4 单元运行之前按实例预算；物体开互锁梁时不做宽度裁切〔照 Lix MultiMaterialSegmentation.cpp〕。
        Dictionary<int, PaintInstance>? paint = SlicingFailures.Guard(() => SlicingStages.PaintSegmentation(plan, p3, cones,
            (key, entry, outerWall) => PaintParameters.FromView(entry is { } re && entryViews is not null ? entryViews[re.Index] : UniformEntryView(key) ?? viewFor(key), plan.Settings.Filaments.ToolOf(plan.Settings.PlanFilament(outerWall)).Value),
            maxDegree, cancellation, colourMultiples,
            beamOf: key => SliceParameters.Require(ObjectViewOf(key).GetBool("interlocking_beam"), "interlocking_beam"),
            cutOf: key => // 宽度裁切两键为物体类，按物体所在表项的视图读
                (SliceParameters.Require(ObjectViewOf(key).GetLengthNm("mmu_segmented_region_max_width"), "mmu_segmented_region_max_width"),
                 SliceParameters.Require(ObjectViewOf(key).GetLengthNm("mmu_segmented_region_interlocking_depth"), "mmu_segmented_region_interlocking_depth"))));
        // 多头独立层高时只有一个非 0 表项、不走组合剖分的物体（SlicingStages.UsesCombos）：各区域类键读该表项，不退回全局视图。
        ConfigView? UniformEntryView(Model.RegionGroupKey key) =>
            entryViews is not null && plan.Settings.MultiHead is { Enabled: true } && plan.Settings.Combos?.UniformEntry(key.ObjectIndex) is { } u && u.Index < entryViews.Count
                ? entryViews[u.Index]
                : null;

        // 互锁梁：涂色之后、P4 单元运行之前按实例预算，涂色物体的区域取涂色转移之后的；六键为物体类，按物体所在表项的视图读。
        ConfigView ObjectViewOf(Model.RegionGroupKey key) => objectViews is not null && objectViews.TryGetValue(key.ObjectIndex.Value, out ConfigView? ov) ? ov : viewFor(key);
        Interlocking.InterlockingOverrides? beams = SlicingFailures.Guard(() => Interlocking.InterlockingStep.Compute(plan, ObjectViewOf, viewFor, paint,
            (slot, sink) => SlicingStages.RegionBeforeCompensation(plan, p3, ParametersOf, cones, slot, sink, cancellation, embossParametersOf: EmbossParametersOf),
            maxDegree, cancellation,
            (slot, sink) => SlicingStages.CombosBeforeCompensation(plan, p3, ParametersOf, cones, slot, sink, cancellation, paint, EmbossParametersOf),
            entryViews is null ? null : entry => entryViews[entry.Index],
            paint is null ? null : (slot, sink) => SlicingStages.PaintedBeforeCompensation(plan, p3, ParametersOf, cones, paint, slot, sink, cancellation)));
        // 未涂色物体的整物体 Local-Z 计划〔照 Lix PrintObjectSlice.cpp：区域级偏置之后、互锁之前〕。
        Dictionary<int, Mixed.LocalZPlan>? wholeObjectLocalZ = SlicingFailures.Guard(() => SlicingStages.WholeObjectLocalZ(plan, p3, ParametersOf, cones, paint, maxDegree, cancellation));
        return SlicingStages.RegionBody(plan, p3, ParametersOf, cones, paint, beams, wholeObjectLocalZ, EmbossParametersOf);
    }
}
