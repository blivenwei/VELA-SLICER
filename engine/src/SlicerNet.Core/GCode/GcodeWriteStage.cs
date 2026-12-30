using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SlicerNet.Core.Config;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Macro;
using SlicerNet.Core.Model;
using SlicerNet.Core.Paths;
using SlicerNet.Core.Pipeline;
using SlicerNet.Core.Pipeline.Warnings;
using SlicerNet.Core.Slicing;
using SlicerNet.Core.ToolChange;
using CustomGcodeInfo = SlicerNet.Core.Mdl.CustomGcodeInfo;
using CustomGcodeItem = SlicerNet.Core.Mdl.CustomGcodeItem;

namespace SlicerNet.Core.GCode;

/// <summary>P8 的任务级输入。产品名与版本只进生成信息行；提交号不进 G-code（交给 build_info.json 的写出方）；<see cref="RunMode"/> 只用于模板求值失败的归类。</summary>
/// <param name="GeneratedUtc">生成时刻（UTC，CLI 读一次）。</param>
/// <param name="ProductName">生成行的软件名：不给时为库名 <see cref="EngineInfo.Name"/>。</param>
/// <param name="Version">生成行的版本文本（不含空格）：不给时为本库版本。</param>
/// <param name="CommitId">提交号。</param>
/// <param name="RunMode">运行模式（CLI / 前置 Worker）。</param>
public sealed record GcodeTaskInputs(DateTime GeneratedUtc, string ProductName, string Version, string CommitId, RunMode RunMode)
{
    /// <summary>固件加速度上限 K_a（生效机型档案的 <c>kinematics.max_accel</c>）；无档案或缺键为 null。</summary>
    public int? FirmwareMaxAccel { get; init; }

    public Mdl.CustomGcodeInfo? CustomGcodes { get; init; }

    /// <summary>物体所用耗材数（原版 <c>Print::object_extruders().size()</c>），用来判打印模式。</summary>
    public int ObjectFilamentCount { get; init; }

    /// <summary>只给工程配置时 3MF 工程配置的 <c>project_schema_version</c>（原文）；配置块照写（<see cref="FrameInputsBuilder.BlockExtras"/>）。没有为 null。</summary>
    public string? ProjectSchemaVersion { get; init; }

    /// <summary>调用方给的缩略图；按配置 <c>thumbnails</c> 的尺寸挑选写块。没给为空（不写块，配置要求时发 W-GC-007）。</summary>
    public IReadOnlyList<GcodeThumbnail> Thumbnails { get; init; } = [];
}

/// <summary>P8 G-code 写出的阶段体（阶段 80）：读 P5a 输出层、P0 对象表、P7t 的 <see cref="ToolchangePlan"/>（缺失时走单耗材回退路径），运行 <see cref="GcodeWriter"/>，发布
/// <see cref="GcStreamOutput"/>。**不调用 <c>SetProducts</c>**（产品由阶段 90 写入）。</summary>
public sealed class GcodeWriteStage : StageBody
{
    private readonly ConfigView _writerView;
    private readonly ConfigView _allKeysView;
    private readonly ConfigView _configBlockView;
    private readonly FilamentMap _effectiveMap;
    private readonly GcodeTaskInputs _inputs;
    private readonly IReadOnlyList<int> _judged;

    /// <param name="writerView">写出器声明键视图。</param>
    /// <param name="allKeysView">全键文本声明视图：头块文本、宏求值。</param>
    /// <param name="configBlockView">配置块用的全键文本声明视图，不含盘级层（配置块写工程级值）。没有不带它的构造：省略它会把盘级覆盖静默写进配置块。</param>
    /// <param name="effectiveMap">生效映射（P3 切片实际使用的那一份）。写完配置块后自查：配置块中 <c>filament_map</c> 行解析回来必须与它相同。</param>
    /// <param name="inputs">任务级输入。</param>
    /// <param name="judgedFilaments">P2 判过的逻辑耗材集合；写出用到的耗材须在其中。</param>
    public GcodeWriteStage(ConfigView writerView, ConfigView allKeysView, ConfigView configBlockView, FilamentMap effectiveMap, GcodeTaskInputs inputs, IReadOnlyList<int> judgedFilaments)
        : base(StageIds.Gcode)
    {
        ArgumentNullException.ThrowIfNull(judgedFilaments);
        _judged = judgedFilaments;
        ArgumentNullException.ThrowIfNull(writerView);
        ArgumentNullException.ThrowIfNull(allKeysView);
        ArgumentNullException.ThrowIfNull(configBlockView);
        ArgumentNullException.ThrowIfNull(effectiveMap);
        ArgumentNullException.ThrowIfNull(inputs);
        _writerView = writerView;
        _allKeysView = allKeysView;
        _configBlockView = configBlockView;
        _effectiveMap = effectiveMap;
        _inputs = inputs;
    }

    /// <summary>物体所在区域配置表项不是表项 0 时该表项按写出器声明的视图（键为物体序号）。只取写出类物体键（<see cref="WriterSettingsBuilder.ObjectKeys"/>）决定的设置项，见 <see
    /// cref="WriterSettingsBuilder.ObjectVariant"/>。为空时全部物体取全局设置。</summary>
    internal IReadOnlyDictionary<int, ConfigView>? ObjectViews { get; init; }

    /// <summary>裙边线宽回落所读的第一个物体视图（物体 0 所在表项，与 P7t 裙边规划同一读法〔Lix Print.cpp <c>skirt_flow</c>〕）。</summary>
    private ConfigView SkirtObjectView => LineWidthResolver.FirstObjectView(_writerView, ObjectViews);

    /// <summary>区域配置表项（≥ 1）→ 按写出器声明读的视图；取各区域的区域类速度。没有时为空。</summary>
    internal IReadOnlyDictionary<int, ConfigView>? RegionViews { get; init; }

    /// <summary>头块线宽注释逐区域：物体 → 按原版区域号排列的打印区域（表项、六个用途耗材）。为空时按用到的头写。</summary>
    internal Func<ObjectIndex, IReadOnlyList<(RegionConfigRef Config, RoleFilaments Roles)>>? RegionsInOrder { get; init; }

    /// <summary>区域配置表项（≥ 1）→ 全键文本视图（线宽注释读各区域的线宽键）；表项 0 取全键视图。</summary>
    internal IReadOnlyDictionary<int, ConfigView>? EntryTextViews { get; init; }

    /// <summary>物体 → 所在区域配置表项（未列出的为表项 0）。</summary>
    internal IReadOnlyDictionary<int, int>? ObjectEntries { get; init; }

    /// <summary>各物体各实例是否可打印；空表示全部可打印。线宽注释跳过没有可打印实例的物体（原版不为其建 PrintObject）。</summary>
    internal IReadOnlyList<IReadOnlyList<bool>> InstancePrintable { get; init; } = [];

    /// <summary>
    /// 线宽注释的来源（<see cref="FrameInputsBuilder.RegionWidths"/>）：物体按物体表次序（跳过没有可打印实例的物体），各列其打印区域；支撑行在任一物体有支撑或筏时写
    /// 〔Lix Print.cpp <c>has_support_material</c>〕，线宽取第一个物体。没有区域登记时为 null（按用到的头写）。
    /// </summary>
    private WidthSources? HeaderWidthSources(ObjectTable objects)
    {
        if (RegionsInOrder is null || objects.Objects.Length == 0)
        {
            return null;
        }

        ConfigView ViewOf(int entry) => entry == 0 ? _allKeysView : (EntryTextViews ?? throw new InvalidOperationException("region entry views not available"))[entry];
        ConfigView ObjectView(ObjectIndex o) => ViewOf(ObjectEntries is not null && ObjectEntries.TryGetValue(o.Value, out int e) ? e : 0);
        var regions = new List<(ConfigView View, RoleFilaments Roles)>();
        bool support = false;
        ObjectIndex? firstObject = null;
        foreach (ObjectInfo obj in objects.Objects)
        {
            if (obj.Index.Value < InstancePrintable.Count && !InstancePrintable[obj.Index.Value].Any(x => x))
            {
                continue;
            }

            firstObject ??= obj.Index;
            foreach ((RegionConfigRef config, RoleFilaments roles) in RegionsInOrder(obj.Index))
            {
                regions.Add((ViewOf(config.Index), roles));
            }

            ConfigView ov = ObjectView(obj.Index);
            support |= IsTrue(ov, "enable_support") || Positive(ov, "enforce_support_layers") || Positive(ov, "raft_layers");
        }

        if (regions.Count == 0 || firstObject is not { } fo)
        {
            return null;
        }

        ConfigView first = ObjectView(fo);
        return new WidthSources(regions, first, support ? Support.SupportConfig.HeaderLineWidthNm(first, _effectiveMap) : null);

        static bool IsTrue(ConfigView v, string key) => v.GetText(key) is { IsOk: true } t && t.Value.Trim() is "1" or "true";

        static bool Positive(ConfigView v, string key) =>
            v.GetText(key) is { IsOk: true } t && int.TryParse(t.Value.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int n) && n > 0;
    }

    /// <summary>
    /// 头块 <c>; max_z_height</c>：原版取各物体最后一层的 print_z〔Lix GCode.cpp〕；物体层只去掉切片为空的顶层，有截面却不出路径的顶层仍在，所以可高于最后写出的层。
    /// 这里取 P4 合成截面（已减去负体积，补偿前）非空的单元的最高层顶，太薄不出路径的截面照样计入；层顶取 P3 的层计划。没有 P3 输出时为 0（调用方与写出层取大）。
    /// </summary>
    private static long TopSliceZ(PipelineRun run)
    {
        if (!run.TryUpstream(StageIds.Slice, out SliceStageOutput? p3))
        {
            return 0;
        }

        UnitSlot<SliceUnitResult>[] regions = run.Upstream<UnitSlot<SliceUnitResult>[]>(StageIds.Regions);
        long top = 0;
        for (int t = 0; t < regions.Length; t++)
        {
            if (regions[t].Value is { NotOutput: false })
            {
                top = Math.Max(top, p3.Plan.Layers.LayerOfSlot(t).TopNm);
            }
        }

        return top;
    }

    /// <summary>
    /// 原版的 PrintObject 数：有可打印实例的物体。逐件打印只有一个物体时原版按物体自己的次序写回映射〔Lix Print.cpp〕，多于一个时手动模式不写回。
    /// </summary>
    private int PrintObjectCount(ObjectTable objects)
    {
        int n = 0;
        foreach (ObjectInfo o in objects.Objects)
        {
            if (o.Index.Value >= InstancePrintable.Count || InstancePrintable[o.Index.Value].Any(x => x))
            {
                n++;
            }
        }

        return n;
    }

    /// <summary>原版 <c>has_scarf_joint_seam</c> 的判定〔Lix PrintApply.cpp〕：任一物体的 <c>seam_slope_type</c>（物体值，无则全局）或其零件、层高范围的设置不为
    /// none；没有区域登记时按全局值。</summary>
    private bool HasScarfJointSeam(ObjectTable objects)
    {
        static bool On(ConfigView v) => v.GetText("seam_slope_type") is { IsOk: true } t && t.Value.Trim().Trim('"') is { Length: > 0 } s && s != "none";
        if (EntryTextViews is null || ObjectEntries is null)
        {
            return objects.Objects.Length > 0 && On(_allKeysView);
        }

        foreach (ObjectInfo obj in objects.Objects)
        {
            if (On(ObjectEntries.TryGetValue(obj.Index.Value, out int e) && e != 0 ? EntryTextViews[e] : _allKeysView))
            {
                return true;
            }
        }

        foreach (ConfigView v in EntryTextViews.Values)
        {
            if (On(v))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>只写层头的层：P5a 的一份，去掉与最终输出层相差 ≤ 100 nm 的，且只取 last_wt（最后一个有换刀或塔段的层）以下的。原版本层没有任何耗材时整层不写；合层跳过的细层在 last_wt
    /// 以下由换刀次序补上耗材、照写层头，以上不写。没有换刀时没有这类层。</summary>
    private static long[] HeaderOnlyZs(PipelineRun run, OutputLayer[] layers, ToolchangePlan? tcPlan)
    {
        const long Eps = 100;
        if (!run.TryUpstream(StageIds.PostSliceChecks, out OutputLayerPlan? p5a) || p5a.HeaderOnlyZs.Count == 0 || tcPlan is null)
        {
            return [];
        }

        if (tcPlan.Sequential is not null)
        {
            return [.. p5a.HeaderOnlyZs]; // 逐件扁平计划的层号不是输出层号；逐件写出不支持只写层头的层，交写出器判
        }

        int lastWt = GcodeWriter.LastToolchangeLayer(tcPlan);
        if (lastWt < 0)
        {
            return [];
        }

        long towerTop = layers[lastWt].ZNm; // 此前只取塔层，无塔时为 long.MinValue、减容差溢出而不设上限

        var kept = new List<long>();
        int k = 0;
        foreach (long z in p5a.HeaderOnlyZs)
        {
            if (z <= layers[0].ZNm + Eps || z >= layers[^1].ZNm - Eps || z >= towerTop - Eps)
            {
                continue;
            }

            while (k < layers.Length && layers[k].ZNm < z - Eps)
            {
                k++;
            }

            if (k < layers.Length && Math.Abs(layers[k].ZNm - z) <= Eps)
            {
                continue;
            }

            kept.Add(z);
        }

        return [.. kept];
    }

    public override void Execute(PipelineRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        OutputLayerPlan plan = run.Layers ?? throw new InvalidOperationException("output layer plan not available");
        ObjectTable objects = run.Objects ?? throw new InvalidOperationException("object table not available");
        if (plan.Count == 0)
        {
            throw new InvalidOperationException("no output layers (S-GC-000 §6: an empty plate is not written)");
        }

        var layers = new OutputLayer[plan.Count];
        for (int i = 0; i < layers.Length; i++)
        {
            layers[i] = plan[i];
        }

        ExpandedConfig config = _allKeysView.ConfigForTemplates();
        int filamentCount = config.FilamentCount;
        Toolpaths tp = run.TryUpstream(StageIds.ToolChange, out ToolchangePlan? tcPlan)
            ? FromPlan(tcPlan, layers, filamentCount,
                _writerView.GetText(Pipeline.Stages.SequentialPrint.Key) is { IsOk: true } seqKey && seqKey.Value.Trim().Trim('"') is "by object" or "1")
            : SingleFilamentFallback(run, layers.Length, filamentCount);

        CheckSupportAgainstTower(tcPlan, tp.Paths, objects);
        WriterSettingsBuilder.RequireJudged(tp.Used, _judged, "P8");
        _calib = CalibOf(_writerView);
        WriterSettings settings = WriterSettingsBuilder.Build(_writerView, filamentCount, tp.Used, 0, SkirtObjectView) with { FirmwareMaxAccel = _inputs.FirmwareMaxAccel, Calib = _calib }; // 逐物体设置由此派生（ObjectVariant 以全局为底）
        if (settings.Spiral is { HasBrim: false } sp && FirstLayerHasBrim(tp.Paths))
        {
            // 原版 has_brim 含 painted 有点（宽度可为 0）〔Lix Print.hpp〕：按实际 brim 路径补上，首层不做螺旋。
            settings = settings with { Spiral = sp with { HasBrim = true } };
        }

        ObjectWriterSettings? objectSettings = ObjectSettings(settings, filamentCount, tp.Used, 0);
        if (ProcessHeads(settings, tp.Used) is { } heads)
        {
            (settings, objectSettings) = PerHeadSettings(heads, settings, filamentCount, tp.Used, tp.Initial);
        }
        var blockExtras = new FrameInputsBuilder.BlockExtras(
            _inputs.ProjectSchemaVersion,
            HasScarfJointSeam(objects),
            settings.ByObjectEndLift && PrintObjectCount(objects) > 1);
        FrameInputs frame = FrameInputsBuilder.Build(
            _allKeysView, _inputs.ProductName, _inputs.Version, _inputs.GeneratedUtc, layers, tp.FilamentLine, tp.Initial, _configBlockView, _effectiveMap, FirstLayerFilaments(tp.Paths), HeaderWidthSources(objects), blockExtras, tp.Used);
        IReadOnlyList<GcodeThumbnailBlock> thumbnails = GcodeThumbnails.Select(settings.ThumbnailsText, _inputs.Thumbnails, out bool thumbnailsComplete);
        frame = frame with { Thumbnails = thumbnails };
        if (tcPlan?.Lane is { } lanePlan)
        {
            frame = frame with { LanePlanJson = lanePlan.HeaderLine["; u1tco_lane_plan = ".Length..] };
        }

        if (System.Linq.Enumerable.Any(frame.Switches, kv => kv.Key == "u1tco_lane_tower" && kv.Value.Trim() == "1"))
        {
            string result = tcPlan?.Lane is not null ? "lane:" : tcPlan?.LaneOffReason is string off ? "classic:" + off : "none:no_tower";
            frame = frame with { LaneResult = result };
        }
        // 只写层头的层：取 P5a 发布的一份，去掉与最终输出层表任一层 Z 相差 ≤ 100 nm 的；总层数含它们（原版 total_layer_count）。
        long[] headerOnly = HeaderOnlyZs(run, layers, tcPlan);
        // 最后一次换刀以上的空层整层不写：总层数、末层 Z 只计写出的层，与写出器同一判定。
        bool[] dropped = GcodeWriter.DroppedLayers(layers, tp.Paths, tcPlan);
        int droppedCount = 0;
        int lastEmitted = 0;
        for (int i = 0; i < dropped.Length; i++)
        {
            if (dropped[i])
            {
                droppedCount++;
            }
            else
            {
                lastEmitted = i;
            }
        }

        int emittedLayers = layers.Length - droppedCount + headerOnly.Length;
        long maxZ = layers[lastEmitted].ZNm;

        // 逐件写出：总层数为各实例写出层数之和〔原版 total_layer_count〕，末层 Z 为最高实例的顶层。有塔时照原版按层写出（物体多于一个时读入已关塔；分道塔生效时 Towers 为空而 Lane 非空，同样是有塔）。
        // 多耗材无塔时 P7t 已按扁平序列规划，次序取计划中的一份。
        bool byObjectNoTower = settings.ByObjectEndLift && tcPlan is not ({ Towers.Length: > 0 } or { Lane: not null });
        List<(Model.ObjectRef Instance, int[] Layers)>? sequential = byObjectNoTower
            ? (tcPlan?.Sequential is { } seqOrder ? [.. seqOrder] : GcodeWriter.SequentialSchedule(layers, tp.Paths, tcPlan, objects)) : null;
        if (sequential is not null)
        {
            emittedLayers = 0;
            maxZ = 0;
            // 物体层数照原版含不写出的物体网格层（多头独立层高下粗头合层跳过的细层）：该实例写出层的层顶与 P5a 带出的该实例细网格层顶之并，
            // 相差 &lt; EPSILON（100 nm）的并作一层。没有细网格（未启用多头独立层高）时即写出层数。
            IReadOnlyDictionary<(int Obj, int Inst), long[]>? fineTops = run.TryUpstream(StageIds.PostSliceChecks, out OutputLayerPlan? p5aGrid) ? p5aGrid.FineTopsByInstance : null;
            foreach ((Model.ObjectRef inst, int[] outs) in sequential)
            {
                emittedLayers += fineTops is not null && fineTops.TryGetValue((inst.ObjectIndex.Value, inst.Instance.Value), out long[]? grid) ? ObjectLayerCount(layers, outs, grid) : outs.Length;
                maxZ = Math.Max(maxZ, layers[outs[^1]].ZNm);
            }
        }

        // 逐层自定义 G-code：按层打印与有塔的逐件打印分到层；无塔的逐件打印照原版不写（含只有一个实例、按层写出的情形：
        // 原版无塔即走逐件分支，用物体自己的 ToolOrdering，不分条目），列入 W-GC-039。
        CustomGcodeItem?[]? customLayers = null;
        CustomGcodeItem?[]? customHeaderOnly = null;
        string? customDropped = null;
        if (_inputs.CustomGcodes is { Items.Count: > 0 } customInfo)
        {
            if (!byObjectNoTower)
            {
                (customLayers, customHeaderOnly) = AssignCustomGcodes(run, customInfo, layers, tp.Paths, headerOnly, dropped, filamentCount, _inputs.ObjectFilamentCount);
            }
            else
            {
                customDropped = DescribeCustomGcodes(customInfo);
            }
        }

        frame = frame with { TotalLayers = emittedLayers, MaxZNm = Math.Max(maxZ, TopSliceZ(run)) };
        // 分道塔生效时塔顶可以高过模型（最后一次来访领先 ≤ nozzle_height − 1）：结束模板的 max_layer_z 含写出的塔顶，结束擦嘴的水平宏才在
        // 塔顶 + 1 之上。文件头 max_z_height 照原版只记模型。
        if (tcPlan?.Lane is { } emittedLane)
        {
            maxZ = Math.Max(maxZ, (long)Math.Floor((emittedLane.TopMm * 1e6) + 0.5));
        }

        var globals = new TemplateJobGlobals(tp.Initial, tp.Used, tp.HasWipeTower, emittedLayers, tp.TotalToolchanges, maxZ);
        var templates = new MacroTemplateRunner(config, globals, JobState(tcPlan));
        var job = new WriterJob
        {
            Settings = settings,
            Frame = frame,
            Objects = objects,
            InitialFilament = tp.Initial,
            UsedFilamentCount = tp.FilamentLine.Length,
            Plan = tcPlan,
            ObjectSettings = objectSettings,
            HeaderOnlyZs = headerOnly,
            Timelapse = TimelapseOf(tp, config, objects, tcPlan, run.TryUpstream(StageIds.PostSliceChecks, out OutputLayerPlan? p5aPlan) ? p5aPlan.RaftLiftsNm : null),
            Wrapping = WrappingOf(tp, config),
            Sequential = sequential,
            CustomGcodeLayers = customLayers,
            CustomGcodeHeaderOnly = customHeaderOnly,
            IdleTemperatures = sequential is null ? [] : Ints(config, "idle_temperature"),
            StandbyTemperatureDelta = sequential is not null && Ints(config, "standby_temperature_delta") is [int delta, ..] ? delta : 0,
            MaterialParked = sequential is null || run.MaterialEffects is null ? [] : run.MaterialEffects.ParkedTemperatureC,
        };

        GcStream stream;
        // 出口扫描与下面的写出流守恒检查都只读写出流，可以并行；测试的写出流故障注入（StreamFault）会在两者之间改流，此时照原顺序串行。
        bool parallelChecks = StreamFault.Value is null;
        // P9 第一遍提前消费：故障注入时不用；写出器判定流水不生效（风扇提前）时当场释放。
        // S8 打开时写完后才插入标记，提前消费看到的流与最终流不同：不提前。任一开关打开时开关行与 TCO 头要在计时中视为透明，提前消费不认识它们：也不提前。
        bool markers = HasSwitch(frame, ProgressMarkers.SwitchKey);
        // 有预热回扫时也不提前：回扫按全文估时，写完之后才解析预热。
        bool backtrace = tcPlan is not null && HasPreheat(tcPlan);
        // 有多头预热注入时也不提前：注入按全文估时、写完之后才插入。
        bool preHeating = settings.PreHeating is not null;
        IGcStreamObserver? early = parallelChecks && frame.Switches.Count == 0 && !backtrace && !preHeating ? FirstPassFactory?.Invoke() : null;
        HeaterStart? heaterStart = HasSwitch(frame, HeaterPlanner.SwitchKey) ? HeaterStartOf(tp, config, run.MaterialEffects) : null;
        Estimate.BacktraceTiming? backtraceTiming = null;
        Estimate.BacktraceAhead? ahead = null;
        // 写出遍数：预热第一遍、压力均衡冷却遍、正式写出，80–88 按遍数均分。
        int passes = 1 + (heaterStart is not null && tcPlan is not null && HasPreheat(tcPlan) ? 1 : 0) + (settings.ExtrusionRateSlope > 0 ? 1 : 0);
        var writer = new GcodeWriter(job, templates, LineFamilyTable.Default)
        {
            DeferExitOrderCheck = parallelChecks, StreamObserver = early, OverhangPrefetchParallelism = PrefetchParallelism(run.Options.MaxDegreeOfParallelism), HeaterPlannerStart = heaterStart,
            HeaterToolChangeUs = heaterStart is null ? 0 : ToolChangeUs(),
            BacktraceTimer = backtrace ? s => BacktraceDurations(s, tp.Initial, out backtraceTiming, ahead) : null,
            PreHeatingTimer = preHeating ? s => BacktraceDurations(s, tp.Initial, out _) : null,
            ReportsProgress = true,
            ProgressBand = GcodePassBand(passes, passes - 1),
        };
        if (early is not null && writer.Streaming)
        {
            try
            {
                early.Begin(writer.RenderConfigBlock(), tp.Initial, _effectiveMap);
            }
#pragma warning disable CA1031 // 提前渲染或开始失败只放弃流水，照原路径写出，由原位置决定最终错误。
            catch (Exception)
#pragma warning restore CA1031
            {
                early.Abandon();
                (early as IDisposable)?.Dispose();
                early = null;
                writer.StreamObserver = null;
            }
        }
        else if (early is not null)
        {
            (early as IDisposable)?.Dispose();
            early = null;
            writer.StreamObserver = null;
        }

        if (early is IGcStreamObserver h)
        {
            // 运行级收尾：下游未启动（如 P8 发布后取消）时也在运行结束前等后台结束（PipelineRun.Execute 的 finally）。
            _ = run.Defer(() =>
            {
                h.WaitBackground();
                return null;
            });
        }

        bool published = false;
        // 写出开始报一次"Generating G-code"（80）；逐层进度只由正式写出报，预热 / 冷却的预备遍不报〔Lix Print.cpp〕。
        SliceProgress.Report(80, SliceProgress.GeneratingGcode);
        try
        {
            try
            {
                if (heaterStart is not null && tcPlan is not null && HasPreheat(tcPlan))
                {
                    // S1 第一遍：照原版，先得不插预热的文件，S7 计时后逐次换刀定窗口，再正式写出。
                    var firstPass = new GcodeWriter(job, new MacroTemplateRunner(config, globals, JobState(tcPlan)), LineFamilyTable.Default)
                    {
                        DeferExitOrderCheck = true, OverhangPrefetchParallelism = PrefetchParallelism(run.Options.MaxDegreeOfParallelism), HeaterPlannerStart = heaterStart, HeaterFirstPass = true,
                        ProgressBand = GcodePassBand(passes, 0),
                    };
                    writer.HeaterDecisions = HeaterDecisions(firstPass.Write(layers, tp.Paths), run.TimeTable ?? Estimate.TcoTimeTable.V0, tp.Initial);
                }

                if (settings.ExtrusionRateSlope > 0)
                {
                    // 压力均衡之后的冷却：照原版，层冷却风扇按压力均衡与降速之后的层时间求值。第一遍得各层的这一时间，
                    // 正式写出的风扇照用；两遍的挤出行相同（写出时都不预先降速），只有风扇行不同。
                    var times = new List<(int Layer, double TAfterS)>();
                    var coolingPass = new GcodeWriter(job, new MacroTemplateRunner(config, globals, JobState(tcPlan)), LineFamilyTable.Default)
                    {
                        DeferExitOrderCheck = true, OverhangPrefetchParallelism = PrefetchParallelism(run.Options.MaxDegreeOfParallelism), HeaterPlannerStart = heaterStart,
                        HeaterToolChangeUs = heaterStart is null ? 0 : ToolChangeUs(), HeaterDecisions = writer.HeaterDecisions, CoolingTimesOut = times,
                        ProgressBand = GcodePassBand(passes, passes - 2),
                    };
                    _ = coolingPass.Write(layers, tp.Paths);
                    writer.CoolingFanTimes = times;
                }

                if (backtrace && writer.BacktraceAheadPossible)
                {
                    // 预热回扫计时提前（D-PERF-013）：只给正式写出，在它开始前才建（建在本 try 内，任何出口都由下面的 finally 释放）。
                    // 后台随写出逐层计时，温度解析处汇合并逐行核对；核对不过照原样对全文计时。
                    try
                    {
                        ahead = Estimate.BacktraceAhead.Start(writer.RenderConfigBlock(), tp.Initial);
                    }
#pragma warning disable CA1031 // 提前渲染失败只是不提前，照原路径写出，由原位置决定最终错误。
                    catch (Exception)
#pragma warning restore CA1031
                    {
                        ahead = null;
                    }

                    writer.BacktraceAhead = ahead;
                }

                stream = writer.Write(layers, tp.Paths);
            }
            catch (TemplateEvaluationException ex)
            {
                throw Classify(ex, _inputs.RunMode);
            }
            catch (WriterPreconditionException ex)
            {
                throw MapPrecondition(ex);
            }
            catch (WriterSafetyRejectException ex)
            {
                // R2 安全拒绝（TEMPLATE_ACCEL_OVER_LIMIT）：本阶段写入 R2 原因即以 E-SAFETY-REJECT 结束，不发布写出流。
                run.SetSupportReasons([ex.Reason]);
                return;
            }
            finally
            {
                ahead?.Dispose(); // 已汇合时只是释放；写出失败或取消时让后台计时停下并等它结束
            }

            if (markers)
            {
                ProgressMarkers.Insert(stream, LineFamilyTable.Default, tp.TotalToolchanges, emittedLayers);
            }

            if (frame.Switches.Count > 0)
            {
                // 开关行与 TCO 头两行同样不占开打区的计时份额（否则开打区按行分配的时刻整体偏移，S8 打开时 M73 会变）。
                // 只开 S7 时也如此：M73 的位置与开关关闭时相同，原版只改数值。
                stream.MarkerLines ??= new HashSet<byte[]>(ReferenceEqualityComparer.Instance);
                foreach (GcStreamLine l in stream.Lines)
                {
                    if (l.Section == StreamSection.Header && (l.Text.StartsWith("; u1tco_switches = "u8) || l.Text.StartsWith("; TCO_HEADER "u8)
                        || l.Text.StartsWith("; u1tco_lane_plan = "u8)))
                    {
                        stream.MarkHostMarker(l.Index);
                    }
                }

                stream.TimeModel = HasSwitch(frame, TimeModelKey);

                stream.TcoTowerJson = tcPlan?.Lane is { } laneTower
                    ? TcoHeader.LaneTowerJson(laneTower, ConfigText(_allKeysView, "wipe_tower_x"), ConfigText(_allKeysView, "wipe_tower_y"))
                    : TcoHeader.TowerJson(tcPlan is null ? [] : tcPlan.Towers, ConfigText(_allKeysView, "wipe_tower_x"), ConfigText(_allKeysView, "wipe_tower_y"));
            }

            if (frame.Switches.Count > 0 || run.WantTcoJob)
            {
                var texts = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (ConfigTextEntry e in _allKeysView.AllTexts())
                {
                    texts[e.Key] = e.Text;
                }

                // 分道塔作业数据的配置侧输入：只在分道塔开关打开时；关着时没有读取方，不求分道计划（D-TCO-013 0.3）。
                stream.LaneReport = HasSwitch(frame, ToolchangePlanStage.LaneSwitchKey) ? ToolChange.Lane.LaneReport.ContextOf(k => texts.GetValueOrDefault(k), tcPlan) : null;
                // 作业报告：文件同样任一开关打开时写出；调用方要作业数据时不论开关都产出（原版导出后任一作业可查）。
                stream.JobReport = ToolChange.Report.JobReportContext.Of(k => texts.GetValueOrDefault(k), tcPlan, frame.Switches) with
                {
                    MaterialsReceipt = Machine.CalibrationMaterials.ReceiptJson(run.Materials, Machine.CalibrationMaterials.PrintElements(config), FilamentMaps(config)),
                };
                stream.JobReportFiles = frame.Switches.Count > 0;
            }

            // 写出流守恒检查：写出器不新增、不挪动挤出。索引按 P7t 输出逐层构造（与 P7c 同一函数），只缓存当前层。
            stream = StreamFault.Value?.Invoke(stream) ?? stream;
            ReadOnlySpan<TowerPlan> towers = tcPlan is null ? [] : tcPlan.Towers;
            TowerPlan[] towerArray = towers.ToArray();
            LayerToolpaths[] conservationPaths = tp.Paths;
            List<int>[]? skirtSchedule = Pipeline.PathConflict.LayerPathIndex.PerObjectSkirtSchedule(tcPlan?.Skirt, conservationPaths);
            bool[]? seqSkirt = SequentialMergedSkirtLayers(tcPlan?.Skirt, sequential, layers.Length);
            // 守恒检查与出口扫描的后台工作在单独的静态方法里建：只捕获所需的值，不捕获写出器与 P7t 计划
            // （本方法里其他闭包共用的捕获类会把它们一并钉住）；守恒检查自有一份各层路径数组，逐层用完即放。
            var thickness = new long[layers.Length];
            for (int i = 0; i < layers.Length; i++)
            {
                thickness[i] = layers[i].ThicknessNm;
            }

            Action conservation = ConservationWork(
                stream, conservationPaths, towerArray, objects.Translation, tcPlan?.Skirt, thickness, skirtSchedule, seqSkirt, writer.LanePaths,
                writer.SpiralLayers, writer.SpiralSmooth, settings.HeadOffset, writer.SpiralEntryLayers);

            // 出口扫描与守恒检查只读写出流：交给后台（PipelineRun.Defer），本阶段先发布、P9 随即开工，P9 产生任何副作用之前汇合；
            // 失败照原样记在本阶段名下、原顺序（出口扫描先报）。故障注入（StreamFault）时照原样串行。
            DeferredCheck? checks = null;
            if (parallelChecks)
            {
                checks = run.Defer(DeferredChecks(writer.ExitOrderWork(), conservation));
            }
            else
            {
                conservation();
            }

            // 发布前的各项（配置块自查、警告、耗材统计）：校验在后台时，其中任一项失败都先汇合校验。
            void Tail()
            {
                ConfigBlockMap.AssertWritten(stream, _effectiveMap, config.HeadCount, tp.FilamentLine.Length);

                foreach ((WarningCode code, Messages.MessageText message) in MappingWarnings(_configBlockView, _effectiveMap, tp.Used, config.HeadCount, stream))
                {
                    run.StageWarnings.Warn(code, new WarningLocation(), message);
                }

                // 宏配置诊断并入作业警告：按代码查登记表，已登记的经阶段级接收器发出。
                // TODO: ConfigWarnings.All 尚未登记（WarningRegistry 中为注释），登记前这些诊断不能经接收器发出。
                foreach (ConfigDiagnostic d in templates.ConfigDiagnostics)
                {
                    WarningCode? code = null;
                    foreach (WarningCode c in WarningRegistry.All)
                    {
                        if (string.Equals(c.Code, d.Code, StringComparison.Ordinal))
                        {
                            code = c;
                        }
                    }

                    if (code is not null)
                    {
                        run.StageWarnings.Warn(code, new WarningLocation(), Config.ConfigWarningDetail.Message(d));
                    }
                }

                // 写出器的运行时警告（W-GC-016、W-GC-017、W-GC-035、W-TC-007），位置为指令序号；开打区（输出层 −1）按阶段级发出。
                foreach (WriterIssue issue in writer.Issues)
                {
                    IWarningSink sink = issue.OutputLayer >= 0 ? run.StageWarningsForLayer(issue.OutputLayer) : run.StageWarnings;
                    sink.Warn(WriterWarning(issue.Code), new WarningLocation(StreamPosition: issue.Position), issue.Message);
                }

                // W-GC-015：U1 主机认不出生成行的软件名时每个作业一次，位置为生成信息行。
                if (!U1HostGenerator.Recognized(_inputs.ProductName, _inputs.Version))
                {
                    run.StageWarnings.Warn(
                        GcWarnings.GeneratorNotRecognized,
                        new WarningLocation(StreamPosition: GeneratedByPosition(stream)),
                        Messages.MessageTable.Text("W-GC-015", ("name", _inputs.ProductName)));
                }

                if (customDropped is not null)
                {
                    run.StageWarnings.Warn(GcWarnings.CustomGcodeNotWritten, new WarningLocation(), Messages.MessageTable.Text("W-GC-039", ("items", customDropped)));
                }

                // W-GC-007：配置要求缩略图而有项没写出时每个作业一次（调用方给齐图时不发），阶段级。
                if (settings.ThumbnailsRequested && !thumbnailsComplete)
                {
                    run.StageWarnings.Warn(GcWarnings.ThumbnailsNotWritten, new WarningLocation(), Messages.MessageTable.Text("W-GC-007", ("value", settings.ThumbnailsText)));
                }

                var stats = new FilamentStatsInfo[filamentCount];
                string[] diameters = frame.FilamentDiameterText.Split(',');
                for (int f = 0; f < filamentCount; f++)
                {
                    FilamentSettings fs = settings.Filaments[f];
                    double d = f < diameters.Length && ConfigNumber.TryParseDouble(diameters[f], out double v)
                        ? v
                        : throw new InvalidOperationException("filament_diameter has no parsable element for filament " + f.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    stats[f] = new FilamentStatsInfo(d, fs.Density, fs.Cost);
                }

                run.Publish(new GcStreamOutput(stream, new GcStreamFacts(emittedLayers, tp.Initial, stats, _effectiveMap, byObjectNoTower) { TemplateToolchanges = tp.TotalToolchanges, HasWipeTower = tp.HasWipeTower }, checks, early, backtraceTiming));
                published = true;
            }

            try
            {
                Tail();
            }
            catch (Exception) when (checks is not null)
            {
                checks.ThrowIfFailed(); // 校验失败先于其后各项（原顺序：校验在前）
                throw;
            }
        }
        finally
        {
            if (!published && early is not null)
            {
                early.Abandon(); // 写出或其后各项失败：停止提前消费并等它结束
                (early as IDisposable)?.Dispose();
            }
        }
    }

    /// <summary>
    /// 写出流守恒检查的工作：各层路径索引按 P7t 输出逐层构造（与 P7c 同一函数），只缓存当前层。
    /// 自有一份各层路径数组（引用的浅拷贝）；流中 Layers 区段的输出层号不减时（非逐件打印），请求到第 i 层即放掉此前各层的路径，P7 的路径几何随检查推进可回收。
    /// </summary>
    private static Action ConservationWork(
        GcStream written, LayerToolpaths[] paths, TowerPlan[] towerArray, TaskTranslation translation, SkirtPlan? skirt, long[] thickness,
        List<int>[]? skirtSchedule, bool[]? seqSkirt, IReadOnlyDictionary<int, List<ExtrusionPath>> lanePaths, IReadOnlyList<bool> spiralLayers, bool spiralSmooth,
        Func<FilamentId, Point2> headOffset, IReadOnlyList<bool> spiralEntryLayers)
    {
        var own = new LayerToolpaths?[paths.Length];
        Array.Copy(paths, own, paths.Length);
        return () =>
        {
            bool monotonic = LayersMonotonic(written);
            int releasedBelow = 0;
            WriterConservationCheck.Verify(
                written,
                own.Length,
                i =>
                {
                    LayerToolpaths layer = own[i] ?? throw new InvalidOperationException("the conservation check asked again for a layer whose paths were released (D-PERF-004 4.3)");
                    Pipeline.PathConflict.LayerPathIndex index = Pipeline.PathConflict.LayerPathIndex.Build(layer, Pipeline.PathConflict.LayerPathIndex.TowerLayersOf(towerArray, i), translation)
                        .WithSkirt(skirt, thickness[i], skirtSchedule?[i], seqSkirt?[i] == true)
                        .WithLanePaths(lanePaths.GetValueOrDefault(i));
                    if (monotonic)
                    {
                        for (; releasedBelow < i; releasedBelow++)
                        {
                            own[releasedBelow] = null;
                        }
                    }

                    return index;
                },
                translation,
                spiralLayers,
                spiralSmooth,
                headOffset,
                spiralEntryLayers);
        };
    }

    /// <summary>流中 Layers 区段各行的输出层号不减（逐件打印会回到低层）。</summary>
    private static bool LayersMonotonic(GcStream stream)
    {
        int last = int.MinValue;
        foreach (GcStreamLine l in stream.Lines)
        {
            if (l.Section == StreamSection.Layers)
            {
                if (l.OutputLayer < last)
                {
                    return false;
                }

                last = l.OutputLayer;
            }
        }

        return true;
    }

    /// <summary>后台校验的组合（原顺序：出口扫描与守恒检查并行，出口扫描的失败先报）。只捕获两个工作委托。</summary>
    private static Func<Exception?> DeferredChecks(Action exitOrder, Action conservation) => () =>
    {
        System.Threading.Tasks.Task exitCheck = System.Threading.Tasks.Task.Run(exitOrder);
        Exception? conservationFailure = null;
        try
        {
            conservation();
        }
#pragma warning disable CA1031 // 失败交运行记在本阶段名下（DeferredCheck），不吞掉。
        catch (Exception ex)
#pragma warning restore CA1031
        {
            conservationFailure = ex;
        }

        try
        {
            exitCheck.Wait();
        }
        catch (AggregateException ae)
        {
            return ae.InnerExceptions.Count == 1 ? ae.InnerExceptions[0] : ae; // 出口扫描先报（原顺序）
        }

        return conservationFailure;
    };

    /// <summary>悬垂分段先行的并行度：单核或并行度 1 时为 1，不先行。</summary>
#pragma warning disable RS0030 // 只决定是否先行（调度），产物不随它变化（与 PipelineRun.TryStartEarly 同口径）。
    private static int PrefetchParallelism(int max) => Environment.ProcessorCount < 2 ? 1 : max;
#pragma warning restore RS0030

    /// <summary>P9 第一遍提前消费者的工厂（由流水线装配传入，GC 模块不依赖 EST）。为 null 时不提前。</summary>
    internal Func<IGcStreamObserver>? FirstPassFactory { get; init; }

    /// <summary>文件名占位一组（盘名、第一个物体名；<c>M4Inputs.OutputName</c>）：模板变量 <c>plate_name</c>、<c>input_filename_base</c> 用。没有为 null。</summary>
    internal Pipeline.OutputNameInputs? NameInputs { get; init; }

    /// <summary>
    /// 本次写出的模板作业状态（种子与时间为缺省），带作业级事实：盘名、输入文件名主干，以及首层包围盒与床网一组
    /// （只在模板引用到时由 P7t 的首层凸包惰性求出）。
    /// </summary>
    private MacroJobState JobState(ToolchangePlan? tcPlan)
    {
        string plate = NameInputs?.PlateName ?? string.Empty;
        string? inputBase = null;
        if (NameInputs is { FirstObjectName.Length: > 0 } ni)
        {
            // 原版 update_object_placeholders：物体名的文件名部分去掉最后一个点之后。物体名为空时原版改取输入文件名，本引擎没有，不设。
            string file = System.IO.Path.GetFileName(ni.FirstObjectName.Replace('\\', '/').Split('/')[^1]);
            int dot = file.LastIndexOf('.');
            inputBase = dot >= 0 ? file[..dot] : file;
        }

        Func<FirstLayerMacroFacts>? first = tcPlan?.FirstLayerHull is { } hull ? () => FirstLayerFacts(hull()) : null;
        if (_calib?.Params.Mode == CalibMode.PaPattern)
        {
            first = PaPatternFacts;
        }
        else if (_calib?.Params.Mode == CalibMode.PaLine)
        {
            first = static () => FirstLayerMacroFacts.NotProvided("pressure-advance line calibration takes its extents from the calibration pattern");
        }

        return new MacroJobState(0, new MacroTimestamp(2000, 1, 1, 0, 0, 0)) { Facts = new MacroJobFacts(plate, inputBase, first) };
    }

    private FirstLayerMacroFacts FirstLayerFacts(ToolChange.FirstLayerHull hull)
    {
        if (hull.Unsupported is { } why)
        {
            return FirstLayerMacroFacts.NotProvided(why);
        }

        double minX = double.PositiveInfinity, minY = double.PositiveInfinity, maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        foreach (Geo.Point2 p in hull.BedPointsNm)
        {
            minX = Math.Min(minX, p.X * Mm);
            minY = Math.Min(minY, p.Y * Mm);
            maxX = Math.Max(maxX, p.X * Mm);
            maxY = Math.Max(maxY, p.Y * Mm);
        }

        (double X, double Y)? center = hull.NoTowerBoxNm is { } b ? (((b.MinX * Mm) + (b.MaxX * Mm)) / 2, ((b.MinY * Mm) + (b.MaxY * Mm)) / 2) : null;
        return MeshFacts(minX, minY, maxX, maxY, center);
    }

    private const double Mm = 0.000001;

    private FirstLayerMacroFacts PaPatternFacts()
    {
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity, maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        string? area = ConfigText(_allKeysView, "printable_area");
        if (area is null || !ConfigTypes.TryParsePointsGroup(area, out double[]? xy) || xy.Length < 2)
        {
            return FirstLayerMacroFacts.NotProvided("printable_area cannot be read");
        }

        for (int i = 0; i + 1 < xy.Length; i += 2)
        {
            minX = Math.Min(minX, xy[i]);
            minY = Math.Min(minY, xy[i + 1]);
            maxX = Math.Max(maxX, xy[i]);
            maxY = Math.Max(maxY, xy[i + 1]);
        }

        return MeshFacts(minX + 25.0, minY + 25.0, maxX - 25.0, maxY - 25.0, null);
    }

    /// <summary>床网一组的配置：<c>bed_mesh_min/max</c>、<c>adaptive_bed_mesh_margin</c>、<c>bed_mesh_probe_distance</c>、<c>gcode_flavor</c>；任一读不出判不能算准。</summary>
    private FirstLayerMacroFacts MeshFacts(double minX, double minY, double maxX, double maxY, (double X, double Y)? center)
    {
        if (!Point("bed_mesh_min", out double ax, out double ay) || !Point("bed_mesh_max", out double bx, out double by) || !Point("bed_mesh_probe_distance", out double dx, out double dy)
            || ConfigText(_allKeysView, "adaptive_bed_mesh_margin") is not { } marginText || !ConfigNumber.TryParseDouble(marginText.Trim(), out double margin)
            || ConfigText(_allKeysView, "gcode_flavor") is not { } flavor)
        {
            return FirstLayerMacroFacts.NotProvided("bed mesh settings cannot be read");
        }

        return FirstLayerMacroFacts.FromBox(minX, minY, maxX, maxY, (ax, ay), (bx, by), margin, (dx, dy), flavor.Trim().Trim('"') == "klipper", center);

        bool Point(string key, out double x, out double y)
        {
            x = 0;
            y = 0;
            return ConfigText(_allKeysView, key) is { } t && ConfigTypes.TryParsePoint(t.Trim(), out x, out y);
        }
    }


    /// <summary>
    /// 模板求值失败的归类。CLI：Unsupported / RegexOutsideSubset → 不支持（3），Error / Toolchange → 前置条件不满足（5），原因码 = 诊断码。
    /// Worker：一律不支持，类别码 E-SUP-RUNTIME。
    /// </summary>
    internal static PipelineFailureException Classify(TemplateEvaluationException ex, RunMode mode)
    {
        ArgumentNullException.ThrowIfNull(ex);
        bool unsupported = ex.Kind is MacroFailureKind.Unsupported or MacroFailureKind.RegexOutsideSubset;
        if (mode == RunMode.Worker)
        {
            string reason = unsupported ? ex.Code : ex.Kind == MacroFailureKind.Toolchange ? "MACRO_TOOLCHANGE_T" : "MACRO_EVAL";
            return PipelineFailureException.Unsupported("E-SUP-RUNTIME", new SupportReason("dynamic", reason, string.Empty, ex.TextFor(reason)));
        }

        Messages.MessageText text = ex.TextFor(ex.Code);
        return unsupported
            ? new PipelineFailureException(GeoErrorCategory.Unsupported, text, null, [new SupportReason("dynamic", ex.Code, string.Empty, text)])
            : new PipelineFailureException(GeoErrorCategory.Precondition, text);
    }

    /// <summary>
    /// E-TC-004 / E-TC-005：模板或配置使换刀安全不变式无法成立。与 P7t 的 <c>TcIssue</c> 同样映射为 <see cref="SceneIssue"/>（RuleOrder 1104 / 1105），经 <see
    /// cref="SceneValidationException"/> 进入结果的 errors，退出码 5。
    /// <see cref="SceneIssue"/> 没有位置字段，指令序号与输出层（从 1 起）写进消息末尾。
    /// </summary>
    internal static SceneValidationException MapPrecondition(WriterPreconditionException ex)
    {
        ArgumentNullException.ThrowIfNull(ex);
        (int ruleOrder, string optKey) = ex.Code switch
        {
            TcCodes.ETc004 => (TcCodes.RuleOrderETc004, "printable_height"),
            TcCodes.ETc005 => (TcCodes.RuleOrderETc005, "change_filament_gcode"),
            _ => throw new InvalidOperationException("unexpected writer precondition code " + ex.Code),
        };
        return new SceneValidationException([new SceneIssue(-1, ruleOrder, ex.Text, optKey, null)]);
    }

    /// <summary>写出器运行时警告的登记项：W-GC-* 在 <see cref="GcWarnings"/>，W-TC-007 在 <see cref="TcWarnings"/>，W-MCH-001 在 <see
    /// cref="Machine.MachineWarnings"/>；未登记即内部错误。</summary>
    /// <summary>逐层自定义 G-code 分到层。原版的层为输出层与 P5a 的只写层头的层，按 Z 升序：没有耗材而不写的层（<paramref name="dropped"/>、不在 <paramref name="headerOnly"/>
    /// 中的只写层头的层）照样参与分配，分到的条目丢失（原版同）。每层的耗材取该层各块的耗材；只写层头的层取空。</summary>
    private static (CustomGcodeItem?[] Layers, CustomGcodeItem?[] HeaderOnly) AssignCustomGcodes(PipelineRun run, CustomGcodeInfo info, OutputLayer[] layers,
        LayerToolpaths[] paths, long[] headerOnly, bool[] dropped, int filamentCount, int objectFilamentCount)
    {
        const long Eps = 100;
        var all = new List<(long Z, int Output, int Header, IReadOnlyCollection<int> Filaments)>(layers.Length);
        for (int i = 0; i < layers.Length; i++)
        {
            var fils = new SortedSet<int>();
            foreach (ToolBlock b in paths[i].Blocks)
            {
                fils.Add(b.Filament.Value);
            }

            all.Add((layers[i].ZNm, dropped[i] ? -1 : i, -1, fils));
        }

        if (run.TryUpstream(StageIds.PostSliceChecks, out OutputLayerPlan? p5a))
        {
            foreach (long z in p5a.HeaderOnlyZs)
            {
                if (Array.Exists(layers, l => Math.Abs(l.ZNm - z) <= Eps))
                {
                    continue;
                }

                all.Add((z, -1, Array.IndexOf(headerOnly, z), Array.Empty<int>()));
            }
        }

        all = [.. all.OrderBy(a => a.Z)];
        var input = new CustomGcodeAssignment.Layer[all.Count];
        for (int k = 0; k < all.Count; k++)
        {
            input[k] = new CustomGcodeAssignment.Layer(all[k].Z / 1e6, all[k].Filaments);
        }

        CustomGcodeItem?[] assigned = CustomGcodeAssignment.Assign(info, input, filamentCount, objectFilamentCount);
        var byLayer = new CustomGcodeItem?[layers.Length];
        var byHeader = new CustomGcodeItem?[headerOnly.Length];
        for (int k = 0; k < all.Count; k++)
        {
            if (all[k].Output >= 0)
            {
                byLayer[all[k].Output] = assigned[k];
            }
            else if (all[k].Header >= 0)
            {
                byHeader[all[k].Header] = assigned[k];
            }
        }

        return (byLayer, byHeader);
    }

    private static string DescribeCustomGcodes(CustomGcodeInfo info) =>
        string.Join(", ", info.Items.Select(i => (i.Type switch
        {
            CustomGcodeItem.ColorChange => "color change",
            CustomGcodeItem.PausePrint => "pause",
            CustomGcodeItem.ToolChange => "filament change",
            CustomGcodeItem.Template => "template",
            _ => "custom",
        }) + " @ " + Significant(i.PrintZ)));

    private static string Significant(double v)
    {
        Span<byte> buf = stackalloc byte[64];
        return System.Text.Encoding.ASCII.GetString(buf[..Numerics.NumberFormatter.FormatSignificant(v, 6, buf)]);
    }

    internal static WarningCode WriterWarning(string code) =>
        string.Equals(code, TcWarnings.WTc007.Code, StringComparison.Ordinal) ? TcWarnings.WTc007
        : string.Equals(code, TcWarnings.WTc024.Code, StringComparison.Ordinal) ? TcWarnings.WTc024
        : string.Equals(code, Machine.MachineWarnings.ProfileDefaultUsed.Code, StringComparison.Ordinal) ? Machine.MachineWarnings.ProfileDefaultUsed
        : string.Equals(code, Pipeline.Warnings.SelfCheckWarnings.SelfCheck.Code, StringComparison.Ordinal) ? Pipeline.Warnings.SelfCheckWarnings.SelfCheck
        : GcWarnings.Get(code);

    /// <summary>
    /// 逐物体的写出设置：为 <see cref="ObjectViews"/> 中的物体各建一份；没有这样的物体时为 null（全程取全局设置）。
    /// 每层第一个物体取 <see cref="OutputLayer.FirstObject"/>（P5a 求输出层时登记）。
    /// </summary>
    private ObjectWriterSettings? ObjectSettings(WriterSettings global, int filamentCount, IReadOnlyList<bool> used, int processHead)
    {
        if (ObjectViews is not { Count: > 0 } && RegionViews is not { Count: > 0 })
        {
            return null;
        }

        var byObject = new Dictionary<int, WriterSettings>();
        foreach (KeyValuePair<int, ConfigView> ov in ObjectViews ?? new Dictionary<int, ConfigView>())
        {
            byObject[ov.Key] = WriterSettingsBuilder.ObjectVariant(global, WriterSettingsBuilder.Build(ov.Value, filamentCount, used, processHead, SkirtObjectView, smallAreaModel: false)) with { Calib = _calib };
        }

        var byRegion = new Dictionary<int, WriterSettings>();
        foreach (KeyValuePair<int, ConfigView> rv in RegionViews ?? new Dictionary<int, ConfigView>())
        {
            byRegion[rv.Key] = WriterSettingsBuilder.Build(rv.Value, filamentCount, used, processHead, SkirtObjectView, smallAreaModel: false) with { Calib = _calib };
        }

        return new ObjectWriterSettings(global, byObject, byRegion);
    }

    /// <summary>
    /// 已用耗材所在的各头（升序）；这些头与头 0 的工艺类按头表在全局、各物体与各区域视图中全部同值时为 null（写出器只用头 0 的一组，与按头取用逐字节相同）。
    /// </summary>
    private int[]? ProcessHeads(WriterSettings settings, bool[] used)
    {
        var heads = new SortedSet<int>();
        for (int f = 0; f < used.Length; f++)
        {
            if (used[f])
            {
                heads.Add(settings.Head(new FilamentId(f)));
            }
        }

        foreach (int h in heads)
        {
            if (!SameProcessValues(_writerView, h) || !AllSame(ObjectViews, h) || !AllSame(RegionViews, h))
            {
                return [.. heads];
            }
        }

        return null;

        static bool SameProcessValues(ConfigView v, int h) => v.SameProcessValues(0, h);
        static bool AllSame(IReadOnlyDictionary<int, ConfigView>? views, int h)
        {
            foreach (ConfigView v in views?.Values ?? (IEnumerable<ConfigView>)[])
            {
                if (!SameProcessValues(v, h))
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <summary>
    /// 按头的写出设置：每个已用头按该头的工艺列各建一份全局与逐物体设置〔Lix GCode.cpp <c>process_slot_of</c>〕；
    /// 返回初始耗材所在头的全局设置（写出器开打时取用）与按头的一组。
    /// </summary>
    private (WriterSettings Initial, ObjectWriterSettings ByHead) PerHeadSettings(int[] heads, WriterSettings head0, int filamentCount, IReadOnlyList<bool> used, FilamentId initial)
    {
        var byHead = new ObjectWriterSettings?[heads[^1] + 1];
        foreach (int h in heads)
        {
            WriterSettings global = h == 0 ? head0 : WriterSettingsBuilder.Build(_writerView, filamentCount, used, h, SkirtObjectView) with { FirmwareMaxAccel = _inputs.FirmwareMaxAccel, Calib = _calib };
            byHead[h] = ObjectSettings(global, filamentCount, used, h) ?? new ObjectWriterSettings(global, new Dictionary<int, WriterSettings>());
        }

        int h0 = head0.Head(initial);
        ObjectWriterSettings first = (h0 >= 0 && h0 < byHead.Length ? byHead[h0] : null) ?? byHead[heads[0]]!; // 初始耗材未用时（无挤出的作业）取最小的已用头
        return (first.Global, ObjectWriterSettings.ByHead(first, byHead, head0.FilamentHeads));
    }

    /// <summary>S7 开关键。</summary>
    internal const string TimeModelKey = "u1tco_time_model";

    private static (int From, int To) GcodePassBand(int passes, int index)
    {
        int span = SliceProgress.GcodeTo - SliceProgress.GcodeFrom;
        return (SliceProgress.GcodeFrom + (span * index / passes), SliceProgress.GcodeFrom + (span * (index + 1) / passes));
    }

    /// <summary>计划中有提前量 &gt; 0 的预热需求（原版 <c>backtrace_enabled</c>：ooze_prevention、preheat_time &gt; 0、多耗材）。</summary>
    private static bool HasPreheat(ToolchangePlan plan)
    {
        foreach (TemperatureRequirement r in plan.Temperatures)
        {
            if (r.Kind == TempKind.Preheat && r.LeadUs > 0)
            {
                return true;   // preheat_time = 0 时 P7t 仍给出提前量 0 的需求，原版 backtrace_enabled 为假
            }
        }

        return false;
    }

    /// <summary>S1 开打预热的输入〔Core HeaterPlanner.cpp：<c>print.extruders()</c>、首层工具、停放温度、<c>nozzle_temperature_initial_layer</c>〕。</summary>
    private HeaterStart HeaterStartOf(Toolpaths tp, ExpandedConfig config, Machine.CalibrationMaterials.Effects? materials)
    {
        var heads = new List<int>();
        for (int f = 0; f < tp.Used.Length; f++)
        {
            if (tp.Used[f])
            {
                heads.Add(f);
            }
        }

        var first = new List<int>();
        foreach (FilamentId f in FirstLayerFilaments(tp.Paths))
        {
            first.Add(f.Value);
        }

        int[] nozzle = Ints(config, "nozzle_temperature");
        int[] standby = Ints(config, "standby_temperature_delta");
        double[] parked = HeaterPlanner.ParkedTemperatures(Ints(config, "idle_temperature"), nozzle, standby.Length > 0 ? standby[0] : 0);
        // 标定表 materials 块：生效的停放温度覆盖原版规则的值，保温阈值进 S1 规划〔Core HeaterPlanner.cpp〕。
        var hold = new double[materials?.HoldThresholdS.Count ?? 0];
        if (materials is not null)
        {
            for (int i = 0; i < parked.Length && i < materials.ParkedTemperatureC.Count; i++)
            {
                if (materials.ParkedTemperatureC[i] is double p)
                {
                    parked[i] = p;
                }
            }

            for (int i = 0; i < hold.Length; i++)
            {
                hold[i] = materials.HoldThresholdS[i] ?? 0;
            }
        }

        _heaterPrint = Array.ConvertAll(nozzle, static t => (double)t);
        _heaterParked = parked;
        _heaterHold = hold;
        return new HeaterStart(heads, first, parked, Array.ConvertAll(Ints(config, "nozzle_temperature_initial_layer"), static t => (double)t));
    }

    /// <summary><c>machine_tool_change_time</c>（s）换为 µs；缺键或不能解析为 0。</summary>
    private long ToolChangeUs() =>
        ConfigNumber.TryParseDouble(ConfigText(_allKeysView, "machine_tool_change_time"), out double s) && s > 0 ? (long)Math.Floor((s * 1e6) + 0.5) : 0;

    private double[] _heaterPrint = [];
    private double[] _heaterParked = [];
    private double[] _heaterHold = [];

    /// <summary>
    /// S1 决定〔HeaterPlanner.cpp for_file〕：第一遍写出流的文本（与 P9 同一渲染：未舍弃行加附属行）按 S7 计时，逐次换刀求保温或提前量。
    /// 原版计时失败时不出决定、保留 Orca 预热（只记日志）：照此返回 null。
    /// </summary>
    private HeaterPlanner.Decision[]? HeaterDecisions(GcStream first, Estimate.TcoTimeTable table, FilamentId initial)
    {
        List<string> text = StreamText(first, null);
        Estimate.TimeResult time;
        try
        {
            Estimate.EstimateConfig ec = Estimate.EstimateConfig.FromKeys(Estimate.EstimateConfig.ReadKeys(text) ?? throw new Estimate.EstimateInputException("the G-code has no config block"));
            time = Estimate.TimeEstimator.Run(text, Estimate.EstimateAssembler.TimeInputsOf(ec, initial.Value) with { Basis = Estimate.TimeBasis.TcoTable, Table = table });
        }
#pragma warning disable CA1031 // 原版 for_file 捕获全部异常、不出决定（Orca 预热照旧）。
        catch (Exception)
#pragma warning restore CA1031
        {
            return null;
        }

        // 规划在捕获之外：保温时长断言失败为内部错误，不退回 Orca 预热。
        return HeaterPlanner.ForText(text, time, new HeaterPlanner.Config(_heaterPrint, _heaterParked, _heaterHold, table));
    }

    /// <summary>物理行序各行所属的流行下标（与 <see cref="StreamText"/> 同一展开：未舍弃行加附属行），追加到 <paramref name="owner"/>；返回物理行数。</summary>
    private static int Owners(GcStream s, List<int> owner)
    {
        for (int i = 0; i < s.Lines.Count; i++)
        {
            GcStreamLine l = s.Lines[i];
            if (!l.Dropped)
            {
                owner.Add(i);
            }

            for (int a = l.After.Count; a > 0; a--)
            {
                owner.Add(i);
            }
        }

        return owner.Count;
    }

    /// <summary>写出流的文本（与 P9 同一渲染：未舍弃行加附属行）；<paramref name="owner"/> 非 null 时记下每行文本所属的流行下标。</summary>
    private static List<string> StreamText(GcStream s, List<int>? owner)
    {
        var text = new List<string>(s.Lines.Count + 1024);
        for (int i = 0; i < s.Lines.Count; i++)
        {
            GcStreamLine l = s.Lines[i];
            if (!l.Dropped)
            {
                text.Add(System.Text.Encoding.UTF8.GetString(l.Text));
                owner?.Add(i);
            }

            foreach (byte[] a in l.After)
            {
                text.Add(System.Text.Encoding.UTF8.GetString(a));
                owner?.Add(i);
            }
        }

        return text;
    }

    /// <summary>
    /// 预热回扫的逐行估时〔Lix GCodeProcessor.cpp：回扫读 Normal 档的逐行时刻〕：插预热之前的写出流按 P9 的标杆口径计时，各流行的时长 = 其文本行按运动时钟的累计时刻（<see
    /// cref="Estimate.TimeResult.MachineElapsedAfter"/>，µs 取整）之差的和。
    /// 计时失败时返回 null，回扫退回简化估时。<paramref name="timing"/> 为这次计时（物理行引用与结果），P9 换算沿用、不再计时；失败时为 null。
    /// <paramref name="ahead"/> 非空时先取提前计时的结果（<see cref="Estimate.BacktraceAhead.TryTake"/>：同一口径、同一批行、同一次序），取不到再对全文计时。
    /// </summary>
    private static long[]? BacktraceDurations(GcStream s, FilamentId initial, out Estimate.BacktraceTiming? timing, Estimate.BacktraceAhead? ahead = null)
    {
        timing = null;
        var owner = new List<int>();
        Estimate.TimeResult? time = ahead?.TryTake(s);
        int physical;
        if (time is null)
        {
            List<string> text = StreamText(s, owner);
            try
            {
                Estimate.EstimateConfig ec = Estimate.EstimateConfig.FromKeys(Estimate.EstimateConfig.ReadKeys(text) ?? throw new Estimate.EstimateInputException("the G-code has no config block"));
                time = Estimate.TimeEstimator.Run(text, Estimate.EstimateAssembler.TimeInputsOf(ec, initial.Value));
            }
#pragma warning disable CA1031 // 计时失败只退回简化估时（与 S1 决定的退路同理）。
            catch (Exception)
#pragma warning restore CA1031
            {
                return null;
            }

            physical = text.Count;
        }
        else
        {
            physical = Owners(s, owner);
        }

        if (time.MachineElapsedAfter.Length != physical)
        {
            return null;
        }

        var pre = new List<GcLineRef>(physical);
        var neutral = new bool[physical];
        foreach (GcStreamLine l in s.Lines)
        {
            if (!l.Dropped)
            {
                neutral[pre.Count] = Estimate.BacktraceTiming.Neutral(l.Text);
                pre.Add(l.Ref);
            }

            foreach (byte[] a in l.After)
            {
                neutral[pre.Count] = Estimate.BacktraceTiming.Neutral(a);
                pre.Add(GcLineRef.OfAfter(a));
            }
        }

        timing = new Estimate.BacktraceTiming(s, pre, neutral, time, initial.Value);
        var us = new long[s.Lines.Count];
        long prev = 0;
        for (int k = 0; k < physical; k++)
        {
            long cum = (long)Math.Floor((time.MachineElapsedAfter[k] * 1e6) + 0.5);
            us[owner[k]] += cum - prev;
            prev = cum;
        }

        return us;
    }

    /// <summary>按耗材的生效值（<see cref="ExpandedConfig.FilamentView"/>，与模板求值同一份；标量键取其唯一元素）取整；没有或不能解析的元素取 0。</summary>
    private static int[] Ints(ExpandedConfig config, string key)
    {
        var texts = new List<string?>();
        if (config.FilamentView(key) is { } view)
        {
            foreach (HeadEntry? e in view)
            {
                texts.Add(e?.Text);
            }
        }
        else if (config.Effective.Get(key) is { IsUnparsed: false, Count: > 0 } v)
        {
            texts.Add(v.Texts[0]);
        }

        var o = new int[texts.Count];
        for (int i = 0; i < o.Length; i++)
        {
            o[i] = texts[i] is string t && ConfigNumber.TryParseDouble(t.Trim(), out double d) ? (int)d : 0;
        }

        return o;
    }

    /// <summary>开关行中 <paramref name="key"/> 取 <c>1</c>。</summary>
    /// <summary>本次写出的校准状态；不是校准件时为 null。全部写出设置共用这一份。</summary>
    private CalibState? _calib;

    /// <summary>读宿主键 <see cref="CalibParams.Key"/>：空或缺键为 null；格式不对判不支持（同宿主开关）。</summary>
    internal static CalibState? CalibOf(ConfigView view)
    {
        if (view.GetText(CalibParams.Key) is not { IsOk: true } t)
        {
            return null;
        }

        try
        {
            return CalibParams.Parse(t.Value.Trim().Trim('"')) is CalibParams p && p.Mode != CalibMode.None ? new CalibState(p) : null;
        }
        catch (FormatException ex)
        {
            throw WriterSettingsBuilder.CalibUnsupported(t.Value, ex.Message);
        }
    }

    private static bool HasSwitch(FrameInputs frame, string key)
    {
        foreach (KeyValuePair<string, string> kv in frame.Switches)
        {
            if (kv.Key == key && kv.Value == "1")
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 延时摄影的插入路径与取位输入〔Lix GCode.cpp〕。模板为空时为 null。平滑模式且 <c>enable_prime_tower</c> 开（读关塔后的生效值）时走普通路径：原版此时恒建塔对象，与本库实际是否出塔无关；
    /// 否则多头（或非螺旋 i3）走传统路径，平滑模式取位按全层。
    /// </summary>
    private TimelapseJob? TimelapseOf(Toolpaths tp, ExpandedConfig config, ObjectTable objects, ToolchangePlan? plan, IReadOnlyDictionary<int, long>? raftLifts)
    {
        if (string.IsNullOrEmpty(ConfigText(_allKeysView, "time_lapse_gcode")))
        {
            return null;
        }

        bool smooth = ConfigText(_allKeysView, "timelapse_type")?.Trim() == "1";
        bool smoothTower = smooth && ConfigText(_allKeysView, "enable_prime_tower")?.Trim() == "1";
        bool i3 = ConfigText(_allKeysView, "printer_structure")?.Trim() == "i3";
        bool spiral = ConfigText(_allKeysView, "spiral_mode")?.Trim() == "1";
        int nozzles = Math.Max(1, CsvInts(ConfigText(_allKeysView, "nozzle_diameter")).Length);
        TimelapseMode mode = !smoothTower && ((i3 && !spiral) || nozzles > 1) ? TimelapseMode.Traditional : TimelapseMode.Plain;

        // 最远点延时摄影〔Lix GCode.cpp〕：键开、传统模式、非 i3。普通路径（单头）开时层末补拍也取位，同样建取位器。
        string? far = ConfigText(_allKeysView, "farthest_point_timelapse")?.Trim();
        bool farthest = far is not null and not "0" and not "" and not "false" && !smooth && !i3;
        (int mostUsed, int[] physical, int[] heads) = PhysicalHeads(tp, config, nozzles);
        TimelapsePosPicker? picker = mode == TimelapseMode.Traditional || farthest ? TimelapsePicker(objects, plan, smooth, raftLifts) : null;
        return new TimelapseJob(mode, mostUsed, physical, heads, picker, nozzles, i3, farthest);
    }

    /// <summary>
    /// 缠绕检测的插入〔Lix GCode.cpp〕：<c>enable_wrapping_detection</c> 开时每层插入一次（模板为空也照原版回抽），
    /// 否则为 null。物理头号与延时摄影同一求法。
    /// </summary>
    private WrappingJob? WrappingOf(Toolpaths tp, ExpandedConfig config)
    {
        if (ConfigText(_allKeysView, "enable_wrapping_detection")?.Trim() is not ("1" or "true"))
        {
            return null;
        }

        int nozzles = Math.Max(1, CsvInts(ConfigText(_allKeysView, "nozzle_diameter")).Length);
        (int mostUsed, int[] physical, int[] heads) = PhysicalHeads(tp, config, nozzles);
        return new WrappingJob(mostUsed, physical, heads);
    }

    /// <summary>
    /// 原版 <c>cal_most_used_extruder</c>（逐层把用到的耗材换成头、每层每头计一次，取次数最多的头，并列取编号大的）、
    /// <c>physical_extruder_map</c> 与各耗材所在头。
    /// </summary>
    private (int MostUsed, int[] Physical, int[] Heads) PhysicalHeads(Toolpaths tp, ExpandedConfig config, int nozzles)
    {
        var count = new int[nozzles];
        var seen = new bool[nozzles];
        foreach (LayerToolpaths layer in tp.Paths)
        {
            Array.Clear(seen);
            foreach (ToolBlock b in layer.Blocks)
            {
                int f = b.Filament.Value;
                int head = f < config.FilamentHeads.Count ? config.FilamentHeads[f] : -1;
                if (head >= 0 && head < nozzles && !seen[head])
                {
                    seen[head] = true;
                    count[head]++;
                }
            }
        }

        int mostUsed = 0;
        for (int e = 1; e < nozzles; e++)
        {
            if (count[e] >= count[mostUsed])
            {
                mostUsed = e;
            }
        }

        int[] physical = CsvInts(ConfigText(_allKeysView, "physical_extruder_map"));
        var heads = new int[config.FilamentCount];
        for (int f = 0; f < heads.Length; f++)
        {
            heads[f] = f < config.FilamentHeads.Count ? Math.Max(0, config.FilamentHeads[f]) : 0;
        }

        return (mostUsed, physical, heads);
    }

    /// <summary>
    /// 传统路径的取位器〔Lix GCode.cpp init；TimelapsePosPicker.cpp〕。塔区取经典塔的墙中心线矩形（原版 get_bbx：首层外墙包围盒；塔旋转不计），塔位按原版先截成整 mm；
    /// 实例包围盒取热床坐标，顶 = 零件高 + 筏高。筏高按各物体自己的筏规划（原版 get_raft_height，即物体抬升 <see cref="Slicing.RaftPlan.LiftNm"/>，P5a 带出 <see
    /// cref="OutputLayerPlan.RaftLiftsNm"/>；没有筏为 0）。其余键取全局值。
    /// </summary>
    private TimelapsePosPicker TimelapsePicker(ObjectTable objects, ToolchangePlan? plan, bool smooth, IReadOnlyDictionary<int, long>? raftLifts)
    {
        TaskTranslation t = objects.Translation;
        TimelapsePosPicker.WipeTowerArea? tower = null;
        if (plan is { Towers.Length: > 0 } && ConfigNumber.TryParseDouble(ConfigText(_allKeysView, "wipe_tower_x")?.Trim() ?? "", out double wx)
            && ConfigNumber.TryParseDouble(ConfigText(_allKeysView, "wipe_tower_y")?.Trim() ?? "", out double wy))
        {
            RectNm r = plan.Towers[0].Outer;
            Point2 min = t.ToBed(r.Min);
            Point2 max = t.ToBed(new Point2(r.MaxX, r.MaxY));
            float px = (float)wx;
            float py = (float)wy;
            tower = new TimelapsePosPicker.WipeTowerArea(px, py, (min.X / 1e6) - px, (min.Y / 1e6) - py, (max.X / 1e6) - px, (max.Y / 1e6) - py);
        }
        else if (plan?.Lane is { } lane)
        {
            // 分道塔（S14）不进 Towers：取塔外缘（含 brim，已是床坐标）为塔区，取位不落在塔上。
            RectNm e = lane.EdgeNm;
            float px = (float)lane.XMm;
            float py = (float)lane.YMm;
            tower = new TimelapsePosPicker.WipeTowerArea(px, py, (e.MinX / 1e6) - px, (e.MinY / 1e6) - py, (e.MaxX / 1e6) - px, (e.MaxY / 1e6) - py);
        }

        int nozzles = Math.Max(1, CsvInts(ConfigText(_allKeysView, "nozzle_diameter")).Length);
        var setup = new TimelapsePosPicker.Setup(
            Points(ConfigText(_allKeysView, "printable_area")),
            Points(ConfigText(_allKeysView, "bed_exclude_area")),
            PointGroups(ConfigText(_allKeysView, "extruder_printable_area")),
            tower,
            Number(ConfigText(_allKeysView, "extruder_clearance_radius")),
            Number(ConfigText(_allKeysView, "extruder_clearance_height_to_rod")),
            CsvDoubles(ConfigText(_allKeysView, "extruder_printable_height")),
            nozzles,
            ConfigText(_allKeysView, "print_sequence")?.Trim() == "by object",
            Smooth: smooth,
            PlateOffsetX: 0,
            PlateOffsetY: 0);

        var boxes = new List<TimelapsePosPicker.InstanceBox>();
        var raftMm = new double[objects.Objects.Length];
        foreach (ObjectInfo obj in objects.Objects)
        {
            raftMm[obj.Index.Value] = raftLifts is not null && raftLifts.TryGetValue(obj.Index.Value, out long lift) ? lift / 1e6 : 0;
            foreach (ObjectInstanceInfo inst in obj.Instances)
            {
                Point2 min = t.ToBed(inst.Bounds.Min);
                Point2 max = t.ToBed(inst.Bounds.Max);
                boxes.Add(new TimelapsePosPicker.InstanceBox(obj.Index.Value, min.X / 1e6, min.Y / 1e6, 0, max.X / 1e6, max.Y / 1e6, (inst.HeightNm ?? 0) / 1e6));
            }
        }

        return new TimelapsePosPicker(setup, boxes, raftMm);
    }

    /// <summary>实例写出层的层顶与物体层顶之并的层数（升序，相邻差 &lt; 100 nm 的并作一层，原版 EPSILON）。</summary>
    // 逐件写出时共用裙边由第一个实例按物体层号打：其第 j 层在输出层 outs[j]。W-1 在这些输出层另收裙边圈（物体层网格相同时即原层号）。
    private static bool[]? SequentialMergedSkirtLayers(ToolChange.SkirtPlan? skirt, List<(Model.ObjectRef Instance, int[] Layers)>? sequential, int count)
    {
        if (skirt is not { PerObject: false } || sequential is not [(_, int[] outs), ..])
        {
            return null;
        }

        var at = new bool[count];
        if (skirt.SequentialHeights is long[] h)
        {
            // 逐件合并裙边表：任一实例在某输出层打裙边即并入该输出层。
            int flat = 0;
            foreach ((Model.ObjectRef _, int[] layersOf) in sequential)
            {
                foreach (int o in layersOf)
                {
                    at[o] |= h[flat++] > 0;
                }
            }

            return at;
        }

        for (int j = 0; j < outs.Length; j++)
        {
            at[outs[j]] = skirt.PrintsOn(j);
        }

        return at;
    }

    private static int ObjectLayerCount(OutputLayer[] layers, int[] outs, long[] grid)
    {
        var zs = new List<long>(outs.Length + grid.Length);
        foreach (int o in outs)
        {
            zs.Add(layers[o].ZNm);
        }

        zs.AddRange(grid);
        SlicerNet.Core.Collections.StableSort.Sort(zs);
        int count = 0;
        for (int i = 0; i < zs.Count; i++)
        {
            if (i == 0 || zs[i] - zs[i - 1] >= 100)
            {
                count++;
            }
        }

        return count;
    }

    private static double Number(string? text) =>
        ConfigNumber.TryParseDouble(text?.Trim() ?? "", out double d) ? d : 0;

    private static double[] CsvDoubles(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        string[] parts = text.Split(',');
        var o = new double[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            o[i] = Number(parts[i]);
        }

        return o;
    }

    private static List<(double X, double Y)> Points(string? text)
    {
        var o = new List<(double X, double Y)>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return o;
        }

        foreach (string p in text.Split(','))
        {
            string[] xy = p.Split('x');
            o.Add((Number(xy[0]), xy.Length > 1 ? Number(xy[1]) : 0));
        }

        return o;
    }

    /// <summary>原版点组（组间 <c>#</c>，ConfigOptionPointsGroups::deserialize）：空文本为零组。</summary>
    private static List<IReadOnlyList<(double X, double Y)>> PointGroups(string? text)
    {
        var o = new List<IReadOnlyList<(double X, double Y)>>();
        if (string.IsNullOrEmpty(text))
        {
            return o;
        }

        foreach (string g in text.Split('#'))
        {
            if (g.Length > 0)
            {
                o.Add(Points(g));
            }
        }

        return o;
    }

    /// <summary>逗号分隔的整数（不能解析的元素取 0）；空文本为空数组。</summary>
    private static int[] CsvInts(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        string[] parts = text.Split(',');
        var o = new int[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            o[i] = ConfigNumber.TryParseDouble(parts[i].Trim(), out double d) ? (int)d : 0;
        }

        return o;
    }

    /// <summary>各耗材所用的挤出头（1 起；头未知为 0）。</summary>
    private static int[] FilamentMaps(ExpandedConfig config)
    {
        var o = new int[config.FilamentHeads.Count];
        for (int f = 0; f < o.Length; f++)
        {
            o[f] = config.FilamentHeads[f] >= 0 ? config.FilamentHeads[f] + 1 : 0;
        }

        return o;
    }

    /// <summary>全键文本声明中一个键的值文本；没有时为 null。</summary>
    private static string? ConfigText(ConfigView view, string key)
    {
        foreach (ConfigTextEntry e in view.AllTexts())
        {
            if (e.Key == key)
            {
                return e.Text;
            }
        }

        return null;
    }

    private static long GeneratedByPosition(GcStream stream)
    {
        GcStream.LineList lines = stream.Lines;
        for (int i = 0; i < lines.Count && lines[i].Section == StreamSection.Header; i++)
        {
            if (lines[i].Text.StartsWith("; generated by "u8))
            {
                return i;
            }
        }

        throw new InvalidOperationException("generated-by line missing from the header block");
    }

    /// <summary>写出前按实际支撑全部层的占地复判 E-TC-001：与 P7t 同一口径（同一占地收集函数、同一塔外缘、同一 2 mm），命中以场景校验错误结束（退出码 5，不出 G-code）。无塔或无支撑路径时不做任何事；有塔有支撑而 P7t
    /// 未记下塔外缘时以内部错误结束（fail-closed）。</summary>
    private static void CheckSupportAgainstTower(ToolchangePlan? plan, LayerToolpaths[] paths, ObjectTable objects)
    {
        if (plan is null || (plan.Towers.Length == 0 && plan.Type1FootprintEdge is null))
        {
            return;
        }

        SupportFootprint[] support = ToolchangePlanner.ActualSupport(paths);
        if (support.Length == 0)
        {
            return;
        }

        RectNm edge = plan.Type1FootprintEdge ?? plan.TowerFootprintEdge ?? throw new InvalidOperationException("tower footprint edge missing in the toolchange plan; support cannot be checked against the tower (S-SUP-001 6.1)");
        List<TcIssue> hits = TowerChecks.SupportOverlapIssues(edge, objects, support, plan.TowerOverlapObjects);
        if (hits.Count > 0)
        {
            var errors = new List<SceneIssue>(hits.Count);
            foreach (TcIssue i in hits)
            {
                errors.Add(new SceneIssue(i.ObjectOrder, i.RuleOrder, i.Message!, i.OptKey, i.ObjectName));
            }

            throw new SceneValidationException(errors);
        }
    }

    private static Toolpaths FromPlan(ToolchangePlan plan, OutputLayer[] layers, int filamentCount, bool byObject)
    {
        if (plan.Initial is not InitialToolchange initial)
        {
            throw new InvalidOperationException("toolchange plan has no initial tool (no extrusion in the task)");
        }

        // 逐件多耗材的扁平计划按输出层拼回各实例的块，供按输出层读路径的检查与头块用；写出器按扁平序列写。
        LayerToolpaths[] paths = plan.OutputLayerPaths(layers);

        ReadOnlySpan<FilamentId> order = plan.FirstUseOrder;
        var used = new bool[filamentCount];
        foreach (FilamentId f in order)
        {
            used[f.Value] = true;
        }

        // 用到的耗材按号升序；有擦料塔时把初始耗材移到末尾（原版 prime_multi_material）。by object 时只按号升序，有塔也不移〔Lix Print.cpp：逐件分支取
        // collect_sorted_used_filaments，不经塔规划的 all_extruders；1 个物体多个实例开塔按层写出时同样走这一支〕。
        bool tower = plan.Towers.Length > 0;
        bool moveInitial = tower && !byObject;
        var line = new List<FilamentId>(order.Length);
        for (int f = 0; f < used.Length; f++)
        {
            if (used[f] && !(moveInitial && f == initial.Filament.Value))
            {
                line.Add(new FilamentId(f));
            }
        }

        if (moveInitial && used[initial.Filament.Value])
        {
            line.Add(initial.Filament);
        }

        if (plan.Priming is { } priming && !byObject)
        {
            // 预挤时初始耗材是预挤次序的第一个，耗材行照原版仍是预挤次序（首个打印的耗材在末尾）。
            // by object 时头块取逐件分支的 collect_sorted_used_filaments，只按号升序〔Lix Print.cpp〕。
            line = [.. priming.Tools];
        }

        return new Toolpaths(paths, initial.Filament, used, [.. line], tower, plan.Events.Length);
    }

    /// <summary>P7t 未发布 <see cref="ToolchangePlan"/> 时的单耗材回退路径。</summary>
    private static Toolpaths SingleFilamentFallback(PipelineRun run, int layerCount, int filamentCount)
    {
        UnitSlot<LayerToolpaths>[] slots = run.Upstream<UnitSlot<LayerToolpaths>[]>(StageIds.PathOrder);
        if (slots.Length != layerCount)
        {
            throw new InvalidOperationException("P7 output must have one slot per output layer");
        }

        var paths = new LayerToolpaths[layerCount];
        var order = new List<FilamentId>();
        for (int i = 0; i < layerCount; i++)
        {
            paths[i] = slots[i].Value ?? throw new InvalidOperationException("P7 slot without a value");
            foreach (ToolBlock b in paths[i].Blocks)
            {
                if (HasPaths(b) && !order.Contains(b.Filament))
                {
                    order.Add(b.Filament);
                }
            }
        }

        if (order.Count != 1)
        {
            throw new InvalidOperationException("without a toolchange plan only single-filament output is written (P7t is required for " + order.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) + " filaments)");
        }

        var used = new bool[filamentCount];
        used[order[0].Value] = true;
        return new Toolpaths(paths, order[0], used, [order[0]], HasWipeTower: false, TotalToolchanges: 0);
    }

    /// <summary>首层（输出层 0）有路径的耗材，按号升序（原版 get_slice_used_filaments(true)）。</summary>
    private static bool FirstLayerHasBrim(LayerToolpaths[] paths)
    {
        if (paths.Length == 0)
        {
            return false;
        }

        foreach (ToolBlock b in paths[0].Blocks)
        {
            foreach (PathSegment seg in b.Segments)
            {
                foreach (ExtrusionPath path in seg.Paths)
                {
                    if (path.Role == ExtrusionRole.Brim && path.Points.Length > 0)
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static List<FilamentId> FirstLayerFilaments(LayerToolpaths[] paths)
    {
        var set = new SortedSet<int>();
        if (paths.Length > 0)
        {
            foreach (ToolBlock b in paths[0].Blocks)
            {
                if (HasPaths(b))
                {
                    set.Add(b.Filament.Value);
                }
            }
        }

        var list = new List<FilamentId>(set.Count);
        foreach (int f in set)
        {
            list.Add(new FilamentId(f));
        }

        return list;
    }

    private static bool HasPaths(ToolBlock b)
    {
        foreach (PathSegment s in b.Segments)
        {
            if (s.Paths.Length > 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// W-GC-034：生效映射与工程级 <c>filament_map</c>（<see cref="_configBlockView"/>）在用到的耗材上不同，或工程级文本不可解析（按"不同"处理，消息写原文）；只有 <c>filament_map_mode</c> 不同时不发。
    /// W-GC-006：指令流中有 <c>SM_PRINT_PREEXTRUDE_FILAMENT</c> 且某个用到的耗材 f 的生效头 ≠ f。均为每个作业一次、阶段级。TODO：消息中的盘号待 <c>M4ConfigOutput</c> 带出盘号后补上。
    /// </summary>
    internal static List<(WarningCode Code, Messages.MessageText Message)> MappingWarnings(
        ConfigView configBlockView, FilamentMap effectiveMap, bool[] used, int headCount, GcStream stream)
    {
        var result = new List<(WarningCode, Messages.MessageText)>();
        ConfigRead<string> projectRead = configBlockView.GetText(ConfigBlockMap.Key);
        string effective = FrameInputsBuilder.MapText(FrameInputsBuilder.HeadsOf(effectiveMap), minusOne: false);
        if (projectRead.IsOk || projectRead.Status == ReadStatus.Unparsed)
        {
            FilamentMap? project = projectRead.IsOk ? ConfigBlockMap.Parse(projectRead.Value, effectiveMap.Count, headCount) : null;
            bool differs = project is null;
            for (int f = 0; !differs && f < used.Length && f < effectiveMap.Count; f++)
            {
                differs = used[f] && project!.ToolOf(new FilamentId(f)) != effectiveMap.ToolOf(new FilamentId(f));
            }

            if (differs)
            {
                result.Add((GcWarnings.EffectiveMapDiffersFromProject, Messages.MessageTable.Text(
                    "W-GC-034", ("project", projectRead.IsOk ? projectRead.Value : ProjectRawMap(configBlockView)), ("effective", effective))));
            }
        }

        bool nonIdentity = false;
        for (int f = 0; f < used.Length && f < effectiveMap.Count; f++)
        {
            nonIdentity |= used[f] && effectiveMap.ToolOf(new FilamentId(f)).Value != f;
        }

        if (nonIdentity && HasPreextrude(stream))
        {
            result.Add((GcWarnings.PreextrudeNonIdentityMap, Messages.MessageTable.Text("W-GC-006", ("effective", effective))));
        }

        return result;
    }

    private static string ProjectRawMap(ConfigView configBlockView)
    {
        foreach (ConfigTextEntry e in configBlockView.AllTexts())
        {
            if (string.Equals(e.Key, ConfigBlockMap.Key, StringComparison.Ordinal))
            {
                return e.Text;
            }
        }

        return "unparsed";
    }

    private static readonly byte[] PreextrudeWord = "SM_PRINT_PREEXTRUDE_FILAMENT"u8.ToArray();

    private static bool HasPreextrude(GcStream stream)
    {
        foreach (GcStreamLine line in stream.Lines)
        {
            ReadOnlySpan<byte> t = line.Text;
            int i = 0;
            while (i < t.Length && (t[i] == (byte)' ' || t[i] == (byte)'\t'))
            {
                i++;
            }

            ReadOnlySpan<byte> rest = t[i..];
            if (rest.StartsWith(PreextrudeWord) && (rest.Length == PreextrudeWord.Length || rest[PreextrudeWord.Length] is (byte)' ' or (byte)'\t'))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>测试注入：写出完成、W-1 之前以改动后的写出流代替。生产代码不设置。</summary>
    internal static readonly System.Threading.AsyncLocal<Func<GcStream, GcStream>?> StreamFault = new();

    private sealed record Toolpaths(
        LayerToolpaths[] Paths, FilamentId Initial, bool[] Used, FilamentId[] FilamentLine, bool HasWipeTower, int TotalToolchanges);
}
