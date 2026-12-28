using System;
using System.Collections.Generic;
using System.Linq;
using SlicerNet.Core.Config;
using SlicerNet.Core.GCode;
using SlicerNet.Core.Infill;
using SlicerNet.Core.Pipeline.Stages;
using SlicerNet.Core.Slicing;
using SlicerNet.Core.ToolChange;
using SlicerNet.Core.Walls;

namespace SlicerNet.Core.Pipeline;

/// <summary>
/// M4 正式阶段体工厂（内部）。只从请求中的两个已提供输出取材料：P0 的 <see cref="PreparedScene"/>
/// 与 P1 的 <see cref="M4ConfigOutput"/>；不读文件。各阶段用自己的 <see cref="ConfigView"/>，声明都按 <see cref="M4ConfigOutput.Dimensions"/>
/// 建立（生产路径只用 <see cref="ConfirmedDimensions.Production"/>；测试注入的确认表产出只用于核对）。M4 只有一个区域配置，
/// 按区域的视图（P4、P5、P6）对所有区域相同。
/// </summary>
internal sealed class M4StageBodies : IStageBodyFactory
{
    public static M4StageBodies Instance { get; } = new(TowerPreCheck.Evaluate);

    private readonly TowerPreCheck.Evaluator? _towerPreCheck;

    internal M4StageBodies(TowerPreCheck.Evaluator? towerPreCheck) => _towerPreCheck = towerPreCheck;

    /// <summary>
    /// 只供测试（"仅测试"装配）：关闭 P5 / P6 的暂行动态兜底项（<c>OVERHANG.wal</c>、<c>OVERHANG_DETECTION_OFF</c>），用于在兜底几何上
    /// 看 G-code。P5 照常判出并写旁路记录；不关闭任何安全行。CLI、Worker 不暴露。
    /// 因 P5 照常写已记录 R1 而不报，同时关闭结束兜底（<see cref="FailClosedOnRecordedR1"/>）。
    /// </summary>
    internal static M4StageBodies WithoutInterimDynamicFallbacks { get; } = new(TowerPreCheck.Evaluate) { InterimDynamicFallbacks = false, FailClosedOnRecordedR1 = false };

    internal bool InterimDynamicFallbacks { get; init; } = true;

    public bool FailClosedOnRecordedR1 { get; init; } = true;

    public IReadOnlyDictionary<int, StageBody> Create(SliceRequest request) => Create(request, null);

    /// <summary>同上；<paramref name="reads"/> 非 null 时，P3–P7 各阶段读过的键记到各自名下（D-PERF-012 3.1）：每个阶段用自己的视图对象，不与别的阶段共用。</summary>
    public IReadOnlyDictionary<int, StageBody> Create(SliceRequest request, StageReads? reads)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.LoadOutput is not PreparedScene)
        {
            throw new InvalidOperationException("P0 output must be a PreparedScene");
        }

        M4ConfigOutput c = request.ConfigOutput as M4ConfigOutput
            ?? throw new InvalidOperationException("P1 output must be an M4ConfigOutput");
        ConfirmedDimensions dims = c.Dimensions;
        RunMode mode = c.Task.RunMode;
        long z = request.Objects.Translation.OffsetZNm;
        ProductionDeclarations decl = Declarations(dims);

        // 区域配置表每项一份配置，表项 0 为运行配置（无修饰体、无逐零件设置时只有这一项）。
        IReadOnlyList<ExpandedConfig> entries = c.RegionConfigs?.Entries ?? [c.Config];
        IReadOnlyDictionary<int, int> objectEntries = c.RegionConfigs?.ObjectEntries ?? new Dictionary<int, int>();

        reads?.MarkKeysRecorded();

        // 视图按（阶段，声明，表项）各建各的：读取记录以此分清是哪个阶段读的。
        ConfigView Over(ExpandedConfig x, int entry, int stage, ConfigReadDeclaration d) => new(x, d, new TaskInputs(mode), z, c.Plate, reads?.Config(stage)?.Entry(entry));
        ConfigView View(int stage, ConfigReadDeclaration d) => Over(c.Config, ConfigReadLog.RunConfig, stage, d);
        ConfigView EntryView(int stage, ConfigReadDeclaration d, int e) => Over(entries[e], e, stage, d);

        // 每个表项一个视图。
        ConfigView[] EntryViews(int stage, ConfigReadDeclaration d)
        {
            var views = new ConfigView[entries.Count];
            for (int e = 0; e < views.Length; e++)
            {
                views[e] = EntryView(stage, d, e);
            }

            return views;
        }

        // 表项 ≥ 1 的视图，按表项号取。
        SortedDictionary<int, ConfigView> OtherEntryViews(int stage, ConfigReadDeclaration d)
        {
            var views = new SortedDictionary<int, ConfigView>();
            for (int e = 1; e < entries.Count; e++)
            {
                views[e] = EntryView(stage, d, e);
            }

            return views;
        }

        // 物体类键：物体所在表项不是表项 0 时按该表项的视图读，按物体下标取。
        Dictionary<int, ConfigView> ObjectViews(int stage, ConfigReadDeclaration d)
        {
            var views = new Dictionary<int, ConfigView>();
            foreach (KeyValuePair<int, int> oe in objectEntries)
            {
                if (oe.Value != 0)
                {
                    views[oe.Key] = EntryView(stage, d, oe.Value);
                }
            }

            return views;
        }

        const int P2 = StageIds.SupportAndPreSliceChecks, P3 = StageIds.Slice, P4 = StageIds.Regions, P7 = StageIds.PathOrder, P7t = StageIds.ToolChange, P8 = StageIds.Gcode;

        ConfigView[] supportP2 = EntryViews(P2, decl.SupportGeneration); // 有机树设置的先行检查与 P6s 同一声明、同一函数
        Dictionary<int, ConfigView> p2Objects = ObjectViews(P2, decl.Support); // 支撑类物体键：P2 多头线宽校验按 P2 声明读
        Dictionary<int, ConfigView> towerP2 = ObjectViews(P2, decl.ToolChange); // 物体 brim 估计：P2 塔预查、P6s 模型体积、P7t 按 P7t 声明读
        var organicChecks = new SortedDictionary<int, (ConfigView Gate, Func<SupportReason?> Check)>(); // 按物体所在表项去重
        foreach (KeyValuePair<int, int> oe in objectEntries)
        {
            if (oe.Value != 0 && Support.SupportStage.OrganicLive && !organicChecks.ContainsKey(oe.Value))
            {
                ConfigView gen = supportP2[oe.Value];
                organicChecks[oe.Value] = (p2Objects[oe.Key], () => Support.SupportConfig.DryRun(gen, c.Filaments, c.Support.UsedFilamentsAll, Stages.SlicingSupportRules.HasCustomLayering(c.Support)));
            }
        }

        ConfigView p3Regions = View(P3, decl.Regions), p4 = View(P4, decl.Regions);
        ConfigView[] p3Walls = EntryViews(P3, decl.Walls), p3Infill = EntryViews(P3, decl.Infill);
        ConfigView[] p5 = EntryViews(StageIds.Walls, decl.Walls), p6 = EntryViews(StageIds.Infill, decl.Infill);
        ConfigView[] p6s = EntryViews(StageIds.Support, decl.SupportGeneration); // P6s 门槛复核按区域逐项（与 P2 的 RegionViews 同一范围）
        ConfigView[] p6sWalls = EntryViews(StageIds.Support, decl.Walls), p6sInfill = EntryViews(StageIds.Support, decl.Infill);
        ConfigView[] p7Walls = EntryViews(P7, decl.Walls), p7Infill = EntryViews(P7, decl.Infill);
        ConfigView[] p7Flush = EntryViews(P7, decl.ToolChange); // P7 改派表经 P7t 同一声明读取
        SortedDictionary<int, ConfigView> p7Writer = OtherEntryViews(P7, decl.Writer);
        Dictionary<int, ConfigView> p7WriterObjects = ObjectViews(P7, decl.Writer);
        ConfigReadDeclaration gcodeTexts = ConfigReadDeclaration.CreateAllKeysText(StageRegistry.M4[P8].Name, []);

        return new Dictionary<int, StageBody>
        {
            // P2 擦拭塔上界预查用 P7t 同一声明的视图。
            [StageIds.SupportAndPreSliceChecks] = new SupportAndPreSliceStage(
                View(P2, decl.Support), c.Support, SupportRuleModules.M4,
                multiHead: null, _towerPreCheck is null ? null : new TowerPreCheck(View(P2, decl.ToolChange), _towerPreCheck) { ObjectViews = towerP2 })
            {
                RegionViews = [.. OtherEntryViews(P2, decl.Support).Values],
                Mixed = c.Mixed, // 混色层高改写
                MixedSlots = c.MixedSlots, // 混色槽界面 + 子层 + 筏拒切
                ProcessViewUsed = c.RegionConfigs is not { UsedEntries.Count: > 0 } used || used.UsedEntries.Contains(0), // 没有可打印组合时按在用（fail-closed）
                ObjectViews = p2Objects,
                SequentialView = View(P2, decl.ToolChange),
                SequentialObjectViews = towerP2,
                ObjectOrganicSettingsChecks = [.. organicChecks.Values],
                // 有机树设置的先行一次：只在有机树生成可达时接上，P6s 同一声明、同一函数。
                OrganicSettingsCheck = Support.SupportStage.OrganicLive ? () => Support.SupportConfig.DryRun(supportP2[0], c.Filaments, c.Support.UsedFilamentsAll, Stages.SlicingSupportRules.HasCustomLayering(c.Support)) : null,
            },
            [StageIds.Slice] = new SliceStageBody(View(P3, decl.Slice), c.Filaments, c.PartFilaments, SingleConfigResolver.Instance) { Mixed = c.Mixed, MixedSlots = c.MixedSlots is not null, ToolChanges = c.ToolChanges, Combos = c.RegionConfigs, RangeHeights = c.RegionConfigs?.RangeHeights, LayerProfiles = c.RegionConfigs?.LayerProfiles, ProbeMinLayers = c.RegionConfigs?.ProbeMinLayers, ObjectLayers = c.RegionConfigs?.ObjectLayers, ObjectViews = ObjectViews(P3, decl.Slice), EntryViews = EntryViews(P3, decl.Slice), ObjectRegionEntries = ZaaEntries(c.RegionConfigs), RegionRunViews = new Slicing.MultiHead.RegionRunViews { P4ViewFor = _ => p3Regions, P4ObjectViews = ObjectViews(P3, decl.Regions), P4EntryViews = EntryViews(P3, decl.Regions), WallView = e => p3Walls[e], InfillView = e => p3Infill[e] } }, // P3 消费 P2 冻结的 GridPlanResult，不再传头集合
            [StageIds.Regions] = new RegionStageBody(_ => p4) { ObjectViews = ObjectViews(P4, decl.Regions), EntryViews = EntryViews(P4, decl.Regions) },
            [StageIds.Walls] = new WallStage(r => p5[r.Index], mode),
            [StageIds.PostSliceChecks] = new PostSliceStage(mode),
            [StageIds.Infill] = new InfillStage(r => p6[r.Index]) { JudgeDynamicFallbacks = InterimDynamicFallbacks },
            // 支撑生效时由下列视图生成；不生效时发布空计划。
            // 换刀设置经 P2 的视图读（不记读键）：支撑只用其中算出的塔占地与 brim 估计，由 SupportStage.ValueReads 代为比较。
            [StageIds.Support] = new Support.SupportStage(p6s, c.Support) { GenerationView = p6s[0], TowerView = View(P2, decl.ToolChange), Filaments = c.Filaments, WallViews = r => p6sWalls[r.Index], InfillViews = r => p6sInfill[r.Index], ObjectGenerationViews = ObjectViews(StageIds.Support, decl.SupportGeneration), TowerObjectViews = towerP2 },
            [StageIds.Brim] = new Brim.BrimStage(View(StageIds.Brim, decl.Brim), View(StageIds.Brim, decl.ToolChange), c.Support.UsedFilamentsAll, c.PartFilaments) { ObjectViews = ObjectViews(StageIds.Brim, decl.Brim), ObjectSpeeds = c.RegionConfigs?.ObjectSpeedSettings, ObjectLayers = c.Support.ObjectLayers, FilamentHeads = c.Support.FilamentHeads, MixedPhysical = c.Mixed?.Physical }, // 塔占地上界与 P2 预查同一视图
            [StageIds.PostInfillReport] = new PostInfillReportStage { ReportDynamicFallbacks = InterimDynamicFallbacks },
            // 避免跨墙空驶：开关按写出器声明读；区域线宽与喷嘴直径按 P5 的区域视图（与墙生成同一读取）。
            [StageIds.PathOrder] = new PathOrderStage(
                () => ToolchangePlanStage.FlushSettingsOf(View(P7, decl.ToolChange), p7Flush, c.Filaments),
                () => GCode.WriterSettingsBuilder.CrossingWallOn(View(P7, decl.Writer))
                    ? new Paths.CrossingSettings(d => Walls.WallConfig.ReadWidths(p7Walls[d.Config.Index], d), d => p7Walls[d.Config.Index].GetLengthNm("nozzle_diameter", d.ToolOf(Slicing.FilamentRole.OuterWall).Value).Value)
                    : null,
                Paths.FillGrouping.Signatures(p7Infill, e => e == 0 ? View(P7, decl.Writer) : p7Writer[e]),
                () => GCode.WriterSettingsBuilder.CurledDetectionOn(View(P7, decl.Writer), p7WriterObjects, p7Writer)) { MixedSlots = c.MixedSlots, GradientVolumeOf = c.RegionConfigs is { HasGradientVolumes: true } rc ? rc.GradientVolumeOf : null, Zaa = ZaaRegions(p7Infill), LiftLineWidth = o => p7Walls[c.RegionConfigs?.ObjectEntries is { } oen && oen.TryGetValue(o, out int oe) ? oe : 0].GetLengthOrPercentNm("line_width", 0) is { IsOk: true } lw ? lw.Value : 0 }, // 卷边降速；槽位式混色；Z 轮廓
            [StageIds.ToolChange] = new ToolchangePlanStage(View(P7t, decl.ToolChange), c.Support.UsedFilamentsAll) { ObjectViews = ObjectViews(P7t, decl.ToolChange), ObjectLayers = c.Support.ObjectLayers, ConfiguredTowerPosition = c.Support.TowerClamp is { } tc ? (tc.FromX, tc.FromY) : null, TowerAutoMove = c.Support.TowerFitSearch, TowerObjectAvoid = c.Support.TowerObjectAvoid },
            [StageIds.PathConflictCheck] = new PathConflict.PathConflictStage(), // 不读配置键、不能关闭
            // 配置块视图取不含盘级层的 ProjectConfig。
            [StageIds.Gcode] = new GcodeWriteStage(
                View(P8, decl.Writer),
                View(P8, gcodeTexts),
                new ConfigView(c.ProjectConfig, gcodeTexts, new TaskInputs(mode), z, c.Plate),
                c.Filaments,
                c.Task,
                c.Support.UsedFilamentsAll) { ObjectViews = ObjectViews(P8, decl.Writer), RegionViews = OtherEntryViews(P8, decl.Writer), RegionsInOrder = c.RegionConfigs is { } rcw ? rcw.RegionsInOrder : null, EntryTextViews = OtherEntryViews(P8, gcodeTexts), ObjectEntries = c.RegionConfigs?.ObjectEntries, InstancePrintable = c.Support.InstancePrintable, FirstPassFactory = static () => new Estimate.EstimateFirstPass(), NameInputs = c.OutputName },   // D-P89-001：P9 第一遍提前消费
            [StageIds.Estimate] = new Estimate.EstimateStage { NameConfig = c.Config, NameInputs = c.OutputName, NameVersion = c.Task.Version, NameTime = c.Task.GeneratedUtc },   // 文件名模板
            [StageIds.Preview] = request.WantPreview ? new Preview.PreviewStage() : new NoPreviewStage(),   // 对外放开（C# 端 PreviewExchange v1）
        };
    }

    internal sealed record ProductionDeclarations(
        ConfigReadDeclaration Support,
        ConfigReadDeclaration Slice,
        ConfigReadDeclaration Regions,
        ConfigReadDeclaration Walls,
        ConfigReadDeclaration Infill,
        ConfigReadDeclaration ToolChange,
        ConfigReadDeclaration Writer,
        ConfigReadDeclaration Brim,
        ConfigReadDeclaration SupportGeneration)
    {
        // P6s 的三键已在 P2 声明之内，并入不改变读集。
        public IEnumerable<ConfigReadDeclaration> All => [Support, Slice, Regions, Walls, Infill, SupportGeneration, Brim, ToolChange, Writer];
    }

    internal static ProductionDeclarations Declarations(ConfirmedDimensions dims)
    {
        ArgumentNullException.ThrowIfNull(dims);
        return new ProductionDeclarations(
            SupportAndPreSliceStage.CreateDeclaration(SupportRuleModules.M4),
            ConfigReadDeclaration.Create(StageRegistry.M4[StageIds.Slice].Name, Keys(StageIds.Slice), [], dims),
            ConfigReadDeclaration.Create(StageRegistry.M4[StageIds.Regions].Name, Keys(StageIds.Regions), [], dims),
            WallConfig.CreateDeclaration(dims),
            InfillConfig.CreateDeclaration(dims),
            ToolchangePlanStage.Declaration(dims),
            WriterSettingsBuilder.Declaration(dims),
            Brim.BrimStage.Declaration(dims),
            Support.SupportStage.Declaration(dims));
    }

    /// <summary>
    /// 正式装配的读集（读取它的阶段）：各阶段声明的键之并，加 P8 按插入点求值的模板键（全键文本视图读取，不在声明中）。
    /// 全键文本视图另读的键（配置块、宏引用）不在此列：宏引用缺键由宏扫描判。
    /// </summary>
    internal static SortedSet<string> ReadKeys(ConfirmedDimensions dims)
    {
        var keys = new SortedSet<string>(StringComparer.Ordinal);
        foreach (ConfigReadDeclaration d in Declarations(dims).All)
        {
            keys.UnionWith(d.Keys);
        }

        foreach (WriterInsertionPoint p in Enum.GetValues<WriterInsertionPoint>())
        {
            // 逐层自定义 G-code 的三个点只在盘上有对应条目时求值：暂停 / 模板键缺键由宏扫描按"到达"判（MacroSupportScan.ReachRule），自定义条目不读键。
            if (p is not (WriterInsertionPoint.MachinePause or WriterInsertionPoint.TemplateCustom or WriterInsertionPoint.CustomGcodeRaw))
            {
                keys.Add(MacroTemplateRunner.TemplateKey(p));
            }
        }

        return keys;
    }

    private static List<(string, ConfigAccess)> Keys(int stage)
    {
        var keys = new List<(string, ConfigAccess)>();
        foreach (string k in StageRegistry.M4[stage].DeclaredKeys)
        {
            keys.Add((k, ConfigAccess.Typed));
        }

        return keys;
    }

    private sealed class NoPreviewStage : StageBody
    {
        public NoPreviewStage()
            : base(StageIds.Preview)
        {
        }

        public override void Execute(PipelineRun run)
        {
            ArgumentNullException.ThrowIfNull(run);
            run.Publish(new object());
        }
    }

    private static Func<int, IEnumerable<int>>? ZaaEntries(RegionConfigTable? table) =>
        table is null
            ? null
            : obj => table.RegionsInOrder(new Model.ObjectIndex(obj)) is { Count: > 0 } regions
                ? regions.Select(r => r.Config.Index)
                : [table.ObjectEntries.TryGetValue(obj, out int e) ? e : 0];

    /// <summary>各表项的 Z 轮廓设置，首次用到时一次读齐。返回的函数随路径产物留到下一次切片（D-PERF-012），只挂住读出的表，不挂住视图。</summary>
    private static Func<Slicing.RegionConfigRef, Paths.ZaaRegion?> ZaaRegions(ConfigView[] p6)
    {
        Lazy<Paths.ZaaRegion?[]> table = ZaaTable(p6);
        return cfg => table.Value[cfg.Index];
    }

    private static Lazy<Paths.ZaaRegion?[]> ZaaTable(ConfigView[] p6) => new(
        () => SlicingFailures.Guard(() =>
        {
            var t = new Paths.ZaaRegion?[p6.Length];
            for (int e = 0; e < p6.Length; e++)
            {
                ConfigView v = p6[e];
                if (v.GetBool("zaa_enabled") is { IsOk: true, Value: true }) // 与 P3 同读法：缺键按关
                {
                    t[e] = new Paths.ZaaRegion(
                        SliceParameters.Require(v.GetZNm("zaa_min_z"), "zaa_min_z"),
                        SliceParameters.Require(v.GetNumber("zaa_minimize_perimeter_height"), "zaa_minimize_perimeter_height").Value);
                }
            }

            return t;
        }),
        System.Threading.LazyThreadSafetyMode.ExecutionAndPublication);
}
