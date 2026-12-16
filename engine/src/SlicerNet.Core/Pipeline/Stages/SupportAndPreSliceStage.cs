using System;
using System.Collections.Generic;
using System.Linq;
using SlicerNet.Core.Config;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Slicing;
using SlicerNet.Core.ToolChange;

namespace SlicerNet.Core.Pipeline.Stages;

/// <summary>
/// P2 支持范围判定与切片前校验。判定原因经 <see cref="PipelineRun.SetSupportReasons"/> 写入（写入即以"不支持"结束）；
/// 校验错误以 <see cref="SceneValidationException"/> 结束（退出码 5）；两者同时出现时退出码 5，两类都保留。
/// 静态判定表以模块（<see cref="ISupportRules"/>，数据）接入，构造时核对必需模块。不确定一律判为不支持。
/// </summary>
public sealed class SupportAndPreSliceStage : StageBody
{
    /// <summary>规则编号（排序用；与 P5a 的 1044–1046、TC 的 1101–1104 不冲突）。</summary>
    public const int RuleBed = 1003;

    public const int RuleLayerHeightRange = 1040;

    /// <summary>逐件打印（多于一个可打印实例）时开缠绕检测（照原版 Print.cpp，命令行 −51）。</summary>
    public const int RuleWrappingByObject = 1004;

    public const int RuleTooTall = 1041;

    public const int RuleFirstLayer = 1042;

    public const int RuleLayerHeight = 1043;

    public const string Owner = "P2 support and pre-slice checks";

    public static readonly string[] StageTypedKeys =
    [
        "printable_area", "printable_height", "initial_layer_print_height", "layer_height", "nozzle_diameter",

        "extruder_layer_height", "extruder_layer_height_exact", "min_layer_height", "max_layer_height", "enable_prime_tower",
        "line_width", "outer_wall_line_width", "inner_wall_line_width", "sparse_infill_line_width", "internal_solid_infill_line_width", "top_surface_line_width",

        "raft_layers", "raft_contact_distance", "support_nozzle_diameter", "support_filament", "support_interface_filament",
        "support_top_z_distance", "independent_support_layer_height",
    ];

    /// <summary>读取键表中 `max_layer_height` 等不可解析时的错误（`E-CFG-PARSE`）。排序编号 1001（1050 是 MTV-n = 1050 + n 的基数，不占用）。</summary>
    public const int RuleMultiHeadParse = 1001;

    private readonly ConfigView _view;
    private readonly SupportInputs _inputs;

    /// <summary>混色切片设置（守卫放行后建），供混色层高改写；不开混色为 null。</summary>
    internal global::SlicerNet.Core.Mixed.MixedSlicing? Mixed { get; init; }

    /// <summary>槽位式混色设置（守卫放行后建），供 <c>RAFT_SUBLAYER_INTERFACE_SLOT</c> 判定；不开槽位混色为 null。</summary>
    internal global::SlicerNet.Core.Mixed.MixedSlotSetup? MixedSlots { get; init; }
    private readonly ISupportRules[] _rules;
    private readonly Slicing.MultiHead.GridPlanInput? _multiHead;
    private readonly TowerPreCheck? _tower;

    /// <param name="view">本阶段的配置视图，声明须为 <see cref="CreateDeclaration"/>(<paramref name="rules"/>)。</param>
    /// <param name="inputs">模型 / 场景特征与每物体所用喷头（P0、P1 产出，见 <see cref="SupportInputs"/>）。</param>
    /// <param name="rules">各模块的静态判定表（按登记顺序求值）；必须含 <see cref="SupportRuleModules.Required"/> 的全部模块。</param>
    public SupportAndPreSliceStage(ConfigView view, SupportInputs inputs, IReadOnlyList<ISupportRules> rules)
        : this(view, inputs, rules, null)
    {
    }

    /// <param name="multiHead">
    /// 多头独立层高的网格规划输入。不为 null 时 P2 调用 P3 同一个 <see cref="Slicing.MultiHead.GridLayerPlanner.Plan"/>，
    /// 把错误（MTV-1/2/8/9/10/11）作为场景校验错误项（退出码 5）、警告（W-MT-00n）作为警告项写入；
    /// 与"不支持"同时成立时退出码取 5，两类都保留。
    /// </param>
    public SupportAndPreSliceStage(ConfigView view, SupportInputs inputs, IReadOnlyList<ISupportRules> rules, Slicing.MultiHead.GridPlanInput? multiHead)
        : this(view, inputs, rules, multiHead, null)
    {
    }

    /// <param name="multiHead">同上一重载。</param>
    /// <param name="tower">擦拭塔上界预查；null 时不做。</param>
    internal SupportAndPreSliceStage(ConfigView view, SupportInputs inputs, IReadOnlyList<ISupportRules> rules, Slicing.MultiHead.GridPlanInput? multiHead, TowerPreCheck? tower)
        : base(StageIds.SupportAndPreSliceChecks)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(inputs);
        _view = view;
        _inputs = inputs;
        _rules = CheckModules(rules);
        _multiHead = multiHead;
        _tower = tower;
    }

    /// <summary>P2 的配置读取声明：<see cref="StageTypedKeys"/> 与各模块的类型化键为 Typed，其余模块键为 Text（同一键两者皆有时声明为 Typed）。</summary>
    public static ConfigReadDeclaration CreateDeclaration(IReadOnlyList<ISupportRules> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var access = new SortedDictionary<string, ConfigAccess>(StringComparer.Ordinal);
        foreach (string k in StageTypedKeys)
        {
            access[k] = ConfigAccess.Typed;
        }

        foreach (ISupportRules m in rules)
        {
            foreach (string k in m.TypedKeys)
            {
                access[k] = ConfigAccess.Typed;
            }
        }

        foreach (ISupportRules m in rules)
        {
            foreach (string k in m.TextKeys)
            {
                access.TryAdd(k, ConfigAccess.Text);
            }
        }

        access.TryAdd(WipeTowerPosition.XKey, ConfigAccess.Text);
        access.TryAdd(WipeTowerPosition.YKey, ConfigAccess.Text);

        access.TryAdd("skirt_loops", ConfigAccess.Text);
        access.TryAdd("skirt_type", ConfigAccess.Text);

        access.TryAdd(Infill.InfillConfig.InterfaceShellsKey, ConfigAccess.Text);

        foreach (string k in ExtruderAreaCheck.TextKeys)
        {
            access.TryAdd(k, ConfigAccess.Text);
        }

        foreach (string k in NozzleRemapCheck.TextKeys)
        {
            access.TryAdd(k, ConfigAccess.Text);
        }

        // 有机树内部自查开关：放行 enable_support 前解析样式所读的键，另加 P2 支撑占地估计的 XY 距。只在开关打开（或正式放行）时并入，关闭时读集不变。
        if (Support.SupportStage.OrganicLive)
        {
            foreach (string k in (string[])["support_type", "support_style", "support_top_z_distance", "support_interface_top_layers", "support_object_xy_distance"])
            {
                access.TryAdd(k, ConfigAccess.Text);
            }
        }

        var keys = new List<(string, ConfigAccess)>(access.Count);
        foreach (KeyValuePair<string, ConfigAccess> kv in access)
        {
            keys.Add((kv.Key, kv.Value));
        }

        return ConfigReadDeclaration.Create(Owner, keys, [], ConfirmedDimensions.Production);
    }

    internal static ISupportRules[] CheckModules(IReadOnlyList<ISupportRules> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new ISupportRules[rules.Count];
        for (int i = 0; i < list.Length; i++)
        {
            ISupportRules m = rules[i] ?? throw new ArgumentException("null support rule module", nameof(rules));
            if (!seen.Add(m.ModuleId))
            {
                throw new ArgumentException("support rule module registered twice: " + m.ModuleId, nameof(rules));
            }

            list[i] = m;
        }

        foreach (string id in SupportRuleModules.Required)
        {
            if (!seen.Contains(id))
            {
                throw new ArgumentException("required support rule module missing: " + id + " (R-0031 N-2)", nameof(rules));
            }
        }

        return list;
    }

    /// <summary>区域配置表中表项 1 起的视图：各模块的判定表对每个视图再判一次，原因去重后并入，修饰体或逐零件设置打开的已判不支持功能照样判出。</summary>
    internal IReadOnlyList<ConfigView> RegionViews { get; init; } = [];

    /// <summary>工艺层视图（表项 0）是否有区域在用；为假时该视图不做按区域的线宽检查（<see cref="SupportJudgeContext.RegionsUse"/>）。</summary>
    internal bool ProcessViewUsed { get; init; } = true;

    /// <summary>
    /// 有机树设置的先行一次（<see cref="Support.SupportConfig.DryRun"/>，P6s 同一视图、同一函数）：只在有机树生成可达时由装配给出。
    /// 支撑生效且样式解析为有机树时调用，给出的 R1 原因在同码同键未列时并入。为 null 时不做。
    /// </summary>
    internal Func<SupportReason?>? OrganicSettingsCheck { get; init; }

    /// <summary>
    /// 物体所在表项不是表项 0 的物体各一次有机树设置先行：<c>Gate</c> 为该表项按 P2 声明的视图，<c>Check</c> 对 P6s 同一表项视图调
    /// <see cref="Support.SupportConfig.DryRun"/>。物体上的支撑设置读不出或越界在 P2 判出，不留到 P6s。只取物体所在表项，修饰体表项不做。为空时只做表项 0。
    /// </summary>
    internal IReadOnlyList<(ConfigView Gate, Func<SupportReason?> Check)> ObjectOrganicSettingsChecks { get; init; } = [];

    /// <summary>物体所在表项不是表项 0 时该表项按 P2 声明的视图（键为物体序号）：多头独立层高的线宽校验按物体取线宽。为空时全部物体取全局值。</summary>
    internal IReadOnlyDictionary<int, ConfigView>? ObjectViews { get; init; }

    internal ConfigView? SequentialView { get; init; }

    /// <summary>逐件打印净空检查用的各物体视图（P7t 声明；第一个物体的线宽与支撑耗材）。</summary>
    internal IReadOnlyDictionary<int, ConfigView>? SequentialObjectViews { get; init; }

    private IEnumerable<ConfigView> AllViews()
    {
        yield return _view;
        foreach (ConfigView v in RegionViews)
        {
            yield return v;
        }
    }

    private bool AnySupportActive() => AllViews().Any(v => SlicingSupportRules.SupportActive(v, _inputs));

    private bool AnyGenerated() => AllViews().Any(v => SlicingSupportRules.SupportActive(v, _inputs) && SlicingSupportRules.ResolvesGenerated(v, _inputs));

    public override void Execute(PipelineRun run)
    {
        ArgumentNullException.ThrowIfNull(run);

        ObjectTable objects = run.Objects ?? throw new InvalidOperationException("object table not available");
        if (_inputs.ObjectHeads.Count != objects.Objects.Length)
        {
            throw new InvalidOperationException("support inputs give heads for " + _inputs.ObjectHeads.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) + " objects, the object table has " + objects.Objects.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        int[] usedHeads = _inputs.UsedHeads();
        var context = new SupportJudgeContext(_view, _inputs, usedHeads) { RegionsUse = ProcessViewUsed };
        var reasons = new List<SupportReason>(_inputs.ConfigReasons); // 配置层原因在前
        foreach (ISupportRules rules in _rules)
        {
            reasons.AddRange(rules.Judge(context));
        }

        foreach (ConfigView regionView in RegionViews)
        {
            var regionContext = new SupportJudgeContext(regionView, _inputs, usedHeads);
            foreach (ISupportRules rules in _rules)
            {
                foreach (SupportReason r in rules.Judge(regionContext))
                {
                    if (!reasons.Contains(r))
                    {
                        reasons.Add(r);
                    }
                }
            }
        }

        if (Support.SupportStage.OrganicLive && OrganicSettingsCheck is not null)
        {
            var checks = new List<(ConfigView Gate, Func<SupportReason?> Check)> { (_view, OrganicSettingsCheck) };
            checks.AddRange(ObjectOrganicSettingsChecks);

            foreach ((ConfigView gate, Func<SupportReason?> check) in checks)
            {
                if (SlicingSupportRules.SupportActive(gate, _inputs) && SlicingSupportRules.ResolvesGenerated(gate, _inputs) && check() is SupportReason dry
                    && !reasons.Exists(x => x.Key == dry.Key && CodeOf(x) == CodeOf(dry)))
                {
                    reasons.Add(dry);
                }
            }
        }

        // P6s 模型体积按 U_all 构造换刀设置（不论耗材个数）：构造不成的 R1 原因在这里先给出（塔预查只在 |U| ≥ 2 时构造）。
        // 任一表项支撑生效且为有机树即做。
        if (Support.SupportStage.OrganicLive && OrganicSettingsCheck is not null && _tower is not null && AnyGenerated())
        {
            _tower.SettingsReasons(_inputs.UsedFilamentsAll, reasons);
        }

        AddKeyMissing(_inputs.MissingReadKeys, reasons);

        // 缠绕检测〔Lix 3bd21e04 Print.cpp〕：逐件打印且多于一个可打印实例时原版先拒（−51，本库为场景错误、退出码 5），不再查逐件净空；
        // 逐层打印时物体与塔碰禁区为 R2（原版 −64），塔的首层估算外形碰禁区只告警。
        bool wrapping = SequentialView is { } wrapView && WrappingDetection.On(wrapView);
        bool wrappingByObject = wrapping && SequentialPrint.Applies(_view, _inputs);
        var wrappingWarnings = new List<string>();
        if (wrapping && !wrappingByObject)
        {
            bool towerOn = _view.GetText(WipeTowerPosition.EnableKey) is { IsOk: true } pt && pt.Value.Trim() is "1" or "true";
            WrappingDetection.Check(SequentialView!, objects, _inputs.InstancePrintable, towerOn ? _inputs.TowerEstimate : null, reasons, wrappingWarnings);
        }

        // 逐件打印的净空检查：命中为 R2（E-SAFETY-REJECT），先于本阶段的 R1。净空键读不出（或没有声明视图）时判不支持，不靠回退兜底。
        // 缠绕检测 + 逐件已在下面判场景错误，不再查净空。
        if (SequentialPrint.Applies(_view, _inputs) && !wrappingByObject
            && !(SequentialView is { } seqView && SequentialPrint.CheckClearance(seqView, SequentialObjectViews, objects, _inputs.InstancePrintable, reasons)))
        {
            reasons.Add(SupportRuleEval.Config(SequentialPrint.Key, "by object (clearance keys)", "PRINT_SEQUENCE_BY_OBJECT.slc"));
        }

        if (wrappingWarnings.Count > 0)
        {
            run.StageWarnings.Warn(ToolChange.TcWarnings.WTc018, default, Messages.MessageTable.Text("W-TC-018"));
        }

        if (wrapping && _view.GetText(WipeTowerPosition.EnableKey) is { IsOk: true } tower && tower.Value.Trim() is not ("1" or "true"))
        {
            // 未开塔只告警〔Lix Print.cpp〕。
            run.StageWarnings.Warn(ToolChange.TcWarnings.WTc019, default, Messages.MessageTable.Text("W-TC-019"));
        }

        ExtruderAreaCheck.Check(_view, _inputs, objects, reasons);

        // 喷嘴簇手动映射被改写（比原版严）：所用耗材换头即 R2（E-SAFETY-REJECT）。
        NozzleRemapCheck.Check(_view, _inputs, reasons);

        // 模块的静态警告（ISupportWarnings，按登记顺序），在写入判定之前发出。
        foreach (ISupportRules rules in _rules)
        {
            if (rules is ISupportWarnings w)
            {
                foreach ((Warnings.WarningCode code, Messages.MessageText message) in w.Warnings(context))
                {
                    run.StageWarnings.Warn(code, default, message);
                }
            }
        }

        var errors = new List<SceneIssue>();
        if (wrappingByObject)
        {
            errors.Add(new SceneIssue(-1, RuleWrappingByObject, Messages.MessageTable.Text("E-SLC-WRAPPING-BY-OBJECT"), WrappingDetection.SwitchKey, null));
        }

        // 塔位盘向量：E-TC-006 为 P2 静态前置条件错误（退出码 5，不回退），作为场景错误项与本阶段的 R1 一同结束：
        // 有错误项时阶段以前置条件结束，R1 原因同列但不回退；与 R2 同时命中时主结局取 R2，E-TC-006 同列 errors。
        // 越界而用到塔时照原版取第 0 个元素，发 W-TC-014，塔位照常过 E-TC-001 / 002 / 003（下面的预查与 P7t）。
        IReadOnlyList<SceneIssue> towerPosition = JudgeTowerPosition(run);
        errors.AddRange(towerPosition);
        LayerHeights hs = ReadLayerHeights(errors);
        int errorsBefore = errors.Count;
        Dictionary<int, long> objectLayers = CheckObjectLayers(objects, errors);

        // 抖动 Z 步长：写坏的开关键判不可读；起作用时各物体按步长求层，与可变层高同走下面的判定。
        long ditherStepNm = DitherStep.Read(_view, out string? badDitherKey);
        if (badDitherKey is not null)
        {
            reasons.Add(SupportRuleEval.Config(badDitherKey, "unreadable", "CONFIG_UNREADABLE", ("detail", badDitherKey == DitherStep.StepKey ? null : _view.GetText(badDitherKey).Value)));
        }

        // 有物体层高不为正时已报错，不再按曲线求层（求层要求 h_min > 0）。
        // 混色层高改写：与 P3 同一求法（P0 的涂色面片、守卫建的行表），可变层高的判定与超高校验按改写后的层。
        MixedLayerHeights? mixedLayers = Mixed is not null && run.TryUpstream(StageIds.Load, out PreparedScene? loaded) ? MixedLayerHeights.Create(loaded, Mixed, _view) : null;
        ObjectLayerHeights? layering = hs.Valid && errors.Count == errorsBefore && (_inputs.RangeHeights.Count > 0 || _inputs.LayerProfiles.Count > 0 || objectLayers.Count > 0 || ditherStepNm > 0 || mixedLayers is not null)
            ? new ObjectLayerHeights(hs.First, hs.Layer, _inputs.RangeHeights, _inputs.LayerProfiles, _inputs.ProbeMinLayers, objectLayers, ditherStepNm, mixedLayers)
            : null;
        // 多头启用时按曲线求层的层表：物体层高取 G_o，与 P3 SliceSettings.MultiHeadLayering 同一层表。
        ObjectLayerHeights MultiHeadJudged(Slicing.MultiHead.GridPlan plan) =>
            new(hs.First, hs.Layer, _inputs.RangeHeights, _inputs.LayerProfiles, _inputs.ProbeMinLayers, Slicing.MultiHead.MultiHeadLayering.ObjectLayers(plan, objectLayers), ditherStepNm, mixedLayers);
        CheckNozzles(objects, hs, objectLayers, reasons, errors);
        // 超高检查在多头网格规划之后求（C 类物体按 G_o 层表求末层），错误插回此处，次序不变。
        long printableHeight = Require(_view.GetZNm("printable_height"), "printable_height");
        int heightErrorsAt = errors.Count;
        Point2[]? bed = ReadBed(reasons);
        if (bed is not null && _inputs.BedFit is { } fit)
        {
            CheckBed(fit, errors);
        }

        // 多头独立层高的切片前校验：错误走场景校验（退出码 5），不走"不支持"；例外：MTV-9 命中改判不支持、整单回退。
        // 未启用（没有用到的头 h_e > 0）时不读其余键。放行开关（SlicingSupportRules.MultiHeadIndependentLayerHeightsReleased）关闭时，
        // SLC 判定表照常判 EXTRUDER_LAYER_HEIGHT 不支持，此处的错误照常判定，与不支持同时成立时退出码取 5。
        // 基础网格规划只在这里做一次并冻结：P3 经数据边读取 GridPlanResult，不重读层高键、不重做规划。
        Slicing.MultiHead.GridPlanInput? multiHead = _multiHead ?? ReadMultiHead(objects, objectLayers, reasons, errors);
        Slicing.MultiHead.GridPlanResult? gridPlan = multiHead is null ? null : Slicing.MultiHead.GridPlanResult.Create(multiHead, objects);
        if (gridPlan is not null)
        {
            (List<SceneIssue> mtErrors, List<SceneIssue> mtWarnings) = MultiHeadIssues(gridPlan.Plan);
            foreach (SceneIssue e in mtErrors)
            {
                // MTV-9（头最小层高缺失、不可解析、≤ 0）命中即回退、不拒切：原因保留原文，结局为不支持（3），整单交原版。
                // 网格小于最小层高已照原版放行。其余 MTV 照旧走场景校验。
                if (e.MessageId == "MTV-9")
                {
                    reasons.Add(SupportRuleEval.Config("min_layer_height", "below layer grid", "MTV-9.fallback", ("issue", e.Message)));
                }
                else
                {
                    errors.Add(e);
                }
            }

            if (mtWarnings.Count > 0)
            {
                run.AddSceneIssues(mtWarnings);
            }
        }

        if (gridPlan is not null && gridPlan.Plan.Enabled)
        {
            JudgeSpiralCombined(objects, gridPlan.Plan, reasons);
            JudgeInterfaceShellsCombined(objects, gridPlan.Plan, reasons);
        }

        if (layering is not null)
        {
            Slicing.MultiHead.GridPlan? mhPlan = gridPlan is not null && gridPlan.Plan.Enabled ? gridPlan.Plan : null;
            ObjectLayerHeights judged = mhPlan is null ? layering : MultiHeadJudged(mhPlan);
            JudgeVariableLayers(objects, judged, mhPlan, reasons);
        }

        var heightErrors = new List<SceneIssue>();
        CheckHeights(objects, hs, layering, layering is not null && gridPlan is not null && gridPlan.Plan.Enabled ? MultiHeadJudged(gridPlan.Plan) : null, printableHeight, heightErrors);
        errors.InsertRange(heightErrorsAt, heightErrors);

        if (_tower is not null && hs.Valid && bed is not null && reasons.Count == 0 && towerPosition.Count == 0)
        {
            long? supportMargin = null;
            if (Support.SupportStage.OrganicLive)
            {
                foreach (ConfigView v in AllViews())
                {
                    if (SlicingSupportRules.SupportActive(v, _inputs))
                    {
                        supportMargin = Math.Max(supportMargin ?? 0, SupportEstimateMarginNm(v));
                    }
                }
            }

            var hints = new List<Messages.MessageText>();
            // 有物体带筏时塔可能是筏强制的塔深 0 塔，上界收入该候选；raft_layers 读不出时按无筏（PlanRafts 另判）。
            bool raftTower = false;
            foreach (ObjectInfo o in objects.Objects)
            {
                raftTower |= (ObjectViews is not null && ObjectViews.TryGetValue(o.Index.Value, out ConfigView? rv) ? rv : _view).GetInt("raft_layers") is { IsOk: true } r && r.Value > 0;
            }

            int errorsBeforeTower = errors.Count;
            TowerAvoidContext? avoid = _tower.Run(_inputs.UsedFilamentsAll, objects, hs.First, TowerLayerNm(objects, objectLayers, hs.Layer), reasons, errors, supportMargin, hints, raftTower,
                estimateOverlapRefuses: _inputs.TowerObjectAvoid && !_inputs.TowerAvoidOnce); // 开关 0（缺省）时上界压物体不拒切，交 P7t 按实际塔终判；一次性挪塔找不到位置也不拒切（Codex 审）
            foreach (Messages.MessageText h in hints)
            {
                run.StageWarnings.Warn(ToolChange.TcWarnings.WTc015, default, h); // 只提示、不拒切
            }

            // 擦拭塔自动避让：配置的塔位会被拒（E-TC-001 / 002、支撑估计命中）且没有别的错误时选新塔位，
            // 记进运行结果并以场景错误结束本次运行，调用方以塔位覆盖重准备。逐件打印与分道塔不做。
            // 跳过稀疏层时机头会碰物体（近处档净空预查不过，D-TCO-005 0.4，负责人 2026-12-09）：与避让物体同一选位，另要求新塔位净空也过；
            // 不看避让物体的开关。挪不开时不拒切：发 W-TC-027，P7t 按实际塔终判，不过则改打整塔（W-TC-026）。
            // 转换工程的一次性挪塔（u1tco_tower_avoid_once，D-TWC-008 0.2 第 3 节）：上界压物体即同一选位；找不到不报错误（不拒切）。
            bool objectsAvoid = (_inputs.TowerAvoidSearch && avoid is { Rejected: true }) || (_inputs.TowerAvoidOnce && avoid is { BoundOverlap: true });
            bool headAvoid = _inputs.TowerHeadAvoidSearch && avoid is { HeadConflict: true };
            bool relocated = false;
            if ((objectsAvoid || headAvoid) && errorsBeforeTower == 0 && reasons.Count == 0
                && avoid!.Settings.Lane is null && avoid.Settings.WipeTowerXMm is double fromX && avoid.Settings.WipeTowerYMm is double fromY
                && !(_view.GetText("print_sequence") is { IsOk: true } seq && seq.Value.Trim().Trim('"') == "by object")
                && TowerPreCheck.FindClearPosition(avoid, objects, fromX, fromY, headClearance: avoid.HeadConflict) is (int toX, int toY))
            {
                run.TowerRelocation = new ToolChange.TowerRelocation(_view.Plate.Index, fromX, fromY, toX, toY,
                    objectsAvoid ? ToolChange.TowerRelocationReason.Objects : ToolChange.TowerRelocationReason.Head);
                relocated = true;
                if (errors.Count == errorsBeforeTower)
                {
                    // 支撑估计命中或只有机头净空不过时 P2 本身不报错误：补一条，使本次运行照常以场景错误结束（不会出件；调用方重准备）。
                    errors.Add(new SceneIssue(-1, ToolChange.TcCodes.RuleOrderETc001, run.TowerRelocation.Message(), "wipe_tower_x", null));
                }
            }

            // W-TC-027 只在本次找过位置、没找到时发；不许挪塔的运行（挪塔后的重切、挪塔无用退回原塔位的重切）不发，终判照常发 W-TC-026（D-TCO-005 0.5）。
            if (avoid is { HeadConflict: true } && _inputs.TowerHeadAvoidSearch && !relocated && errorsBeforeTower == errors.Count)
            {
                run.StageWarnings.Warn(ToolChange.TcWarnings.WTc027, default, Messages.MessageTable.Text("W-TC-027"));
            }
        }

        RaftSublayerInterfaceSlot(objects, reasons);
        RaftClassicOneLayerZeroGap(objects, gridPlan is not null && gridPlan.Plan.Enabled ? Slicing.MultiHead.MultiHeadLayering.ObjectLayers(gridPlan.Plan, objectLayers) : objectLayers, reasons);
        Dictionary<int, Slicing.RaftPlan>? rafts = hs.Valid && errors.Count == 0
            // 多头启用时筏规划的物体层高取 G_o（原版 effective_object_layer_height 改写 layer_height，筏层高与间隙取整按它）。
            ? PlanRafts(objects, gridPlan is not null && gridPlan.Plan.Enabled ? Slicing.MultiHead.MultiHeadLayering.ObjectLayers(gridPlan.Plan, objectLayers) : objectLayers, layering, reasons)
            : null;
        if (rafts is not null)
        {
            // 多头启用时末层按 G_o 层表求（与 P3 FineLayerHeights.PlanRaft 同一网格）。
            CheckRaftHeights(objects, rafts, gridPlan is not null && gridPlan.Plan.Enabled ? MultiHeadJudged(gridPlan.Plan) : layering, errors);
        }

        // 判定总会写入（无原因时 supported = true 也要进入结果，report.json 不写 null）；有原因即以"不支持"结束。
        run.SetSupportReasons(reasons);

        if (errors.Count > 0)
        {
            throw new SceneValidationException(errors);
        }

        // 只命中 R2（单独写入、不在 reasons 中）时同样不是 supported。
        run.Publish(new SupportCheckResult(reasons.Count == 0) { GridPlanned = true, GridPlan = gridPlan, Rafts = rafts });
    }

    /// <summary>原因的码（<see cref="SupportReason.Code"/>）。</summary>
    private static string CodeOf(SupportReason r) => r.Code;


    /// <summary>
    /// P2 支撑占地估计的外扩量：2 mm 首层扩展 + <c>support_object_xy_distance</c> + 挤出半宽。
    /// 挤出宽度取 <c>support_line_width</c> 各元素的绝对值与 2 × 最大喷嘴直径中的较大者（偏大）；读不出的项按 0（估计不作安全依据，P7t / P8 按实际占地终判）。
    /// </summary>
    private static long SupportEstimateMarginNm(ConfigView view)
    {
        long nozzle = 0;
        if (view.GetText("nozzle_diameter") is { IsOk: true } n)
        {
            foreach (string e in SupportRuleEval.Elements(n.Value))
            {
                nozzle = Math.Max(nozzle, ConfigMm.Nm(e.Trim(), "nozzle_diameter") ?? 0);
            }
        }

        long width = 2 * nozzle;
        if (view.GetText("support_line_width") is { IsOk: true } w)
        {
            foreach (string e in SupportRuleEval.Elements(w.Value))
            {
                if (!e.Trim().EndsWith('%'))
                {
                    width = Math.Max(width, ConfigMm.Nm(e.Trim(), "support_line_width") ?? 0);
                }
            }
        }

        long xy = view.GetText("support_object_xy_distance") is { IsOk: true } x ? Math.Max(0, ConfigMm.Nm(SupportRuleEval.Elements(x.Value)[0].Trim(), "support_object_xy_distance") ?? 0) : 0;
        return 2_000_000 + xy + ((width + 1) / 2);
    }

    /// <summary>
    /// 塔位盘向量的 P2 判定：<c>enable_prime_tower</c> 为真或读不出时写坏判 E-TC-006（返回错误项）；
    /// 用到擦拭塔（<see cref="WipeTowerPosition.TowerBuilt"/>，按 U_all）而所选盘越界时发 W-TC-014。
    /// </summary>
    private IReadOnlyList<SceneIssue> JudgeTowerPosition(PipelineRun run)
    {
        bool? enabled = WipeTowerPosition.ReadEnable(_view);
        WipeTowerPosition.Reading r = WipeTowerPosition.Read(_view);
        IReadOnlyList<SceneIssue> errors = WipeTowerPosition.Precondition(enabled, r);
        if (errors.Count == 0 && r.Valid && r.FellBack && WipeTowerPosition.TowerBuilt(enabled, _inputs.UsedFilamentsAll.Count, WrappingDetection.ForcesTower(_view)))
        {
            run.StageWarnings.Warn(ToolChange.TcWarnings.WTc014, default, WipeTowerPosition.WTc014Message(r));
        }

        if (errors.Count == 0 && _inputs.TowerClamp is { } clamp)
        {
            run.StageWarnings.Warn(ToolChange.TcWarnings.WTc016, default, clamp.Message()); // 塔位已夹回可打印区
        }

        if (errors.Count == 0 && _inputs.TowerRelocation is { } relocation)
        {
            // 塔位已自动挪开；或实际塔出可打印区，已移进可打印区。挪过两次时先报避让物体那次。
            if (relocation.Previous is { } previous)
            {
                run.StageWarnings.Warn(previous.Warning, default, previous.Message());
            }

            run.StageWarnings.Warn(relocation.Warning, default, relocation.Message());
        }

        // wipe_tower_filament < 0 或 > 头数时照原版归零（不指定），发 W-TC-017。
        if (errors.Count == 0 && WipeTowerPosition.TowerBuilt(enabled, _inputs.UsedFilamentsAll.Count, WrappingDetection.ForcesTower(_view))
            && _view.GetText(ToolChange.ToolChangeSupportRules.WipeTowerFilamentKey) is { IsOk: true } wtf
            && int.TryParse(wtf.Value.Trim().Trim('"'), System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out int w)
            && _view.GetText("nozzle_diameter") is { IsOk: true } nd
            && (w < 0 || w > SupportRuleEval.Elements(nd.Value).Length))
        {
            run.StageWarnings.Warn(ToolChange.TcWarnings.WTc017, default,
                Messages.MessageTable.Text(
                    "W-TC-017",
                    ("value", w.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    ("heads", SupportRuleEval.Elements(nd.Value).Length.ToString(System.Globalization.CultureInfo.InvariantCulture))));
        }

        return errors;
    }

    /// <summary>
    /// 缺键的统一出口（<c>KEY_MISSING_NO_CONVENTION</c>，R1）：读集中整键缺省、约定表无取值的键，判定模块已为该键记过原因
    /// （该行自己的缺键处理，或向量模板的 <c>key[i]</c>）时不重复记，否则记一条，值为 <c>(missing)</c>。只增不减：已有原因一条不删。
    /// </summary>
    internal static void AddKeyMissing(IReadOnlyList<string> missingKeys, List<SupportReason> reasons)
    {
        if (missingKeys.Count == 0)
        {
            return;
        }

        var reported = new HashSet<string>(StringComparer.Ordinal);
        foreach (SupportReason r in reasons)
        {
            int b = r.Key.IndexOf('[', StringComparison.Ordinal);
            reported.Add(b < 0 ? r.Key : r.Key[..b]);
        }

        foreach (string key in missingKeys)
        {
            if (!reported.Contains(key))
            {
                reasons.Add(SupportRuleEval.Config(key, KeyMissing.MissingValue, KeyMissing.Code));
            }
        }
    }

    /// <summary>
    /// 按读取键表构造规划输入。P2 只知道每个物体用到的物理头，所以每个（物体，头）记一个组（组键的耗材号取头号，只在 P2 内用于对应）；
    /// 各项只取决于物体与头，与 P3 按真实区域组求得的结果相同。读不出的键：不可解析记错误 `E-CFG-PARSE`，其余（缺失等）记不支持原因，都不抛异常、继续判定。
    /// `extruder_layer_height` 整键或任一元素为 nil、或不可解析时，只记一条 `E-CFG-PARSE`（在启用判定之前），不另记 `MULTI_HEAD_INPUT` / `EXTRUDER_LAYER_HEIGHT`。
    /// </summary>
    private Slicing.MultiHead.GridPlanInput? ReadMultiHead(ObjectTable objects, Dictionary<int, long> objectLayers, List<SupportReason> reasons, List<SceneIssue> errors)
    {
        var list = new List<Slicing.MultiHead.MultiHeadObject>();
        // 网格量只计用到的头 H_used（U_print 所在的头，U_print = U_all 去掉支撑；不用安全检查的头超集 ObjectHeads）。
        // U_print 退化为可打印实例中可打印零件的生效 extruder，即 SupportInputs.ObjectPrintableHeads；物体没有可打印实例或零件耗材无效时为空：
        // 不为它建组、不参与规划（耗材无效的作业另由 PART_EXTRUDER / OBJECT_HEADS_UNKNOWN 判不支持）。直接构造的测试输入不填该字段（null），此时退回 ObjectHeads。
        IReadOnlyList<IReadOnlyList<int>> usedHeads = _inputs.ObjectPrintableHeads ?? _inputs.ObjectHeads;
        foreach (ObjectInfo obj in objects.Objects)
        {
            var groups = new List<Slicing.MultiHead.MultiHeadGroup>();
            foreach (int head in usedHeads[obj.Index.Value])
            {
                groups.Add(new(new RegionGroupKey(obj.Index, new InstanceIndex(0), new FilamentId(head)), head));
            }

            list.Add(new(obj.Index, obj.Name, groups, objectLayers.TryGetValue(obj.Index.Value, out long ho) && ho > 0 ? ho : null));
        }

        var issues = new List<Slicing.MultiHead.MultiHeadReadIssue>();
        Slicing.MultiHead.GridPlanInput? input = Slicing.MultiHead.MultiHeadInputReader.Read(_view, list, lineWidths: true, issues, ObjectViews);
        foreach (Slicing.MultiHead.MultiHeadReadIssue i in issues)
        {
            string where = i.Head >= 0 ? "[" + i.Head.ToString(System.Globalization.CultureInfo.InvariantCulture) + "]" : string.Empty;
            if (i.ParseError)
            {
                errors.Add(new SceneIssue(-1, RuleMultiHeadParse, Messages.MessageTable.Text("E-CFG-PARSE.multi_head", ("key", i.Key), ("head", i.Head >= 0 ? i.Head.ToString(System.Globalization.CultureInfo.InvariantCulture) : null)), i.Key, null));
            }
            else if (i.Key != "extruder_layer_height")
            {
                reasons.Add(SupportRuleEval.Config(i.Key + where, i.Value, "MULTI_HEAD_INPUT"));
            }
        }

        return input;
    }

    /// <summary>网格规划的结果 → 场景校验项（RuleOrder：MTV-n = 1050 + n，W-MT-00n = 1061 + n）。</summary>
    internal static (List<SceneIssue> Errors, List<SceneIssue> Warnings) MultiHeadIssues(Slicing.MultiHead.GridPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var errors = new List<SceneIssue>();
        var warnings = new List<SceneIssue>();
        foreach (Slicing.MultiHead.GridPlanIssue i in plan.Issues)
        {
            if (i.Code is "W-MT-001" or "W-MT-002")
            {
                // 倍数 > 1 的组所在物体必走按区域合层，超最大层高与喷嘴否决改由 P3 照原版报 W-RLH-007 / W-RLH-002、003。
                continue;
            }

            var issue = new SceneIssue(i.ObjectOrder, i.RuleOrder, i.Text, i.OptKey, i.ObjectName);
            (i.IsError ? errors : warnings).Add(issue);
        }

        return (errors, warnings);
    }

    private readonly record struct LayerHeights(long First, long Layer, bool Valid);

    /// <summary>
    /// 各物体的筏规划：物体所在表项的视图、物体层高。未实现的组合判不支持 <c>RAFT</c>（值写明组合）：混色层高改写、一层筏下的树形支撑、
    /// 独立支撑层高、擦拭塔（塔下筏层与间隙层）、多个物体的筏不全相同。没有筏的物体不进表；全部无筏时为 null。
    /// </summary>
    /// <summary>
    /// 混色槽作支撑界面 + 开子层 + 有筏：原版界面槽子层在有筏时 Z 与层厚算错（实切降进已打的支撑 0.45 mm、层厚 1.806），伤害链成立，
    /// 不照原版，判 R2 <c>RAFT_SUBLAYER_INTERFACE_SLOT</c>（拒绝、不回退）。不论场景错误都判；<c>raft_layers</c> 或界面耗材号读不出按命中（只多拒）。
    /// </summary>
    private void RaftSublayerInterfaceSlot(ObjectTable objects, List<SupportReason> reasons)
    {
        if (MixedSlots is not { SublayerEnabled: true } slots)
        {
            return;
        }

        foreach (ObjectInfo obj in objects.Objects)
        {
            ConfigView v = ObjectViews is not null && ObjectViews.TryGetValue(obj.Index.Value, out ConfigView? ov) ? ov : _view;
            bool raft = v.GetInt("raft_layers") is not { IsOk: true } rl || rl.Value > 0;
            if (raft && (v.GetInt("support_interface_filament") is not { IsOk: true } sif || slots.IsMixedSlot(sif.Value - 1)))
            {
                reasons.Add(SupportRuleEval.Config("raft_layers", "mixed slot sub-layers on the support interface", "RAFT_SUBLAYER_INTERFACE_SLOT") with
                {
                    Hint = SafetyHints.Build(SafetyHints.RaftSublayerInterfaceSlot, new Dictionary<string, string>()), // 带提示即 R2：拒绝、不回退
                });
                return; // 一条即足以拒绝整单
            }
        }
    }

    /// <summary>
    /// 经典树一层筏且筏间隙为 0：原版经典树的支撑层表 Z 不单调，G-code 合并同 Z 层时只有支撑的一项覆盖物体层 0〔Lix GCode.cpp〕，
    /// 物体首层不打、从筏上方悬空出线，伤害链成立，判 R2 <c>RAFT_CLASSIC_ONE_LAYER_ZERO_GAP</c>（拒绝、不回退）。
    /// 间隙取筏规划的 <c>GapNm</c>（含取整为 0）；间隙大于 0 时本库自己出件、照打物体首层，不判。只筏（不开支撑、不强制支撑层）不判：原版不生树。
    /// 不论场景错误都判；<c>raft_layers</c>、<c>support_type</c> 或筏规划读不出按命中（只多拒）。
    /// </summary>
    private void RaftClassicOneLayerZeroGap(ObjectTable objects, Dictionary<int, long> objectLayers, List<SupportReason> reasons)
    {
        foreach (ObjectInfo obj in objects.Objects)
        {
            int o = obj.Index.Value;
            ConfigView v = ObjectViews is not null && ObjectViews.TryGetValue(o, out ConfigView? ov) ? ov : _view;
            if (v.GetInt("raft_layers") is { IsOk: true } rl && rl.Value != 1)
            {
                continue;
            }

            if (v.GetText("support_type") is { IsOk: true } st && (!Support.SupportParameters.IsTree(st.Value.Trim()) || SlicingSupportRules.ResolvesOrganic(v, _inputs)))
            {
                continue;
            }

            // 只筏（原版 has_support() 为假：enable_support 与 enforce_support_layers 都关〔Lix Print.hpp〕）：不生树、层表没有树层，物体层 0 照打。
            if (v.GetText("enable_support") is { IsOk: true } es && es.Value.Trim() is "0" or "false"
                && v.GetText("enforce_support_layers") is { IsOk: true } ef && SupportRuleEval.TryPlainNumber("enforce_support_layers", ef.Value.Trim(), out double fv) && fv == 0)
            {
                continue;
            }

            bool hit = true;
            long? layer = objectLayers.TryGetValue(o, out long h) ? h : v.GetLengthNm("layer_height") is { IsOk: true } lh ? lh.Value : null;
            if (layer is { } layerNm)
            {
                try
                {
                    hit = Slicing.RaftPlan.FromView(v, layerNm) is { Layers: 1, GapNm: 0 };
                }
                catch (Slicing.SlicingException)
                {
                    // 读不出按命中
                }
            }

            if (hit)
            {
                reasons.Add(SupportRuleEval.Config("raft_layers", "classic tree support on a one-layer raft without contact distance", "RAFT_CLASSIC_ONE_LAYER_ZERO_GAP") with
                {
                    Hint = SafetyHints.Build(SafetyHints.RaftClassicOneLayerZeroGap, new Dictionary<string, string>()), // 带提示即 R2：拒绝、不回退
                });
                return; // 一条即足以拒绝整单
            }
        }
    }

    private Dictionary<int, Slicing.RaftPlan>? PlanRafts(ObjectTable objects, Dictionary<int, long> objectLayers, ObjectLayerHeights? layering, List<SupportReason> reasons)
    {
        Dictionary<int, Slicing.RaftPlan>? rafts = null;
        Slicing.RaftPlan? firstPlan = null;
        int count = 0;
        foreach (ObjectInfo obj in objects.Objects)
        {
            count++;
            int o = obj.Index.Value;
            ConfigView v = ObjectViews is not null && ObjectViews.TryGetValue(o, out ConfigView? ov) ? ov : _view;
            Slicing.RaftPlan? plan;
            try
            {
                plan = Slicing.RaftPlan.FromView(v, objectLayers.TryGetValue(o, out long h) ? h : ReadLayer(v));
            }
            catch (Slicing.SlicingException e) when (e.Code == Slicing.SliceErrorCode.ConfigMissing)
            {
                reasons.Add(SupportRuleEval.Config(e.Key ?? "raft_layers", "unreadable", "CONFIG_UNREADABLE", ("detail", e.Message)));
                continue;
            }

            if (plan is null)
            {
                continue;
            }

            // 多头独立层高 + 筏、混色层高改写 + 筏照原版；开支撑时多头独立层高由 SUPPORT_MT_LAYER_HEIGHT 拒（R1）。
            // 混色槽作支撑界面 + 开子层 + 有筏、经典树一层筏且间隙为 0 另判 R2（RaftSublayerInterfaceSlot、RaftClassicOneLayerZeroGap）。

            string? combo = v.GetText("support_type") is not { IsOk: true } st ? "an unreadable support_type"
                : v.GetBool("independent_support_layer_height") is not { IsOk: true } ? "an unreadable independent_support_layer_height"
                : null;
            if (combo is not null)
            {
                reasons.Add(SupportRuleEval.Config("raft_layers", combo, "RAFT"));
                continue;
            }

            (rafts ??= [])[o] = plan;
            firstPlan ??= plan;
        }

        // 多个物体且建塔：筏不全相同（含有筏与无筏混排）时原版拒切〔Lix Print.cpp〕，我方判回退；不建塔时照原版各物体各自的筏。比较与次序无关。
        if (rafts is not null && count > 1 && WipeTowerPosition.TowerBuilt(WipeTowerPosition.ReadEnable(_view), _inputs.UsedFilamentsAll.Count, WrappingDetection.ForcesTower(_view)))
        {
            bool same = rafts.Count == count;
            foreach (ObjectInfo obj in objects.Objects)
            {
                if (rafts.TryGetValue(obj.Index.Value, out Slicing.RaftPlan? r) && firstPlan is not null)
                {
                    same &= r.LiftNm == firstPlan.LiftNm && r.Tops.AsSpan().SequenceEqual(firstPlan.Tops);
                }
            }

            if (!same)
            {
                reasons.Add(SupportRuleEval.Config("raft_layers", "objects with different rafts", "RAFT.mixed"));
            }
        }

        return rafts;

        static long ReadLayer(ConfigView v) => v.GetLengthNm("layer_height") is { IsOk: true } r ? r.Value : throw Slicing.SlicingException.Unsupported("E-SLC-CONFIG-MISSING.unreadable", "layer_height", "unreadable", ("key", "layer_height"));
    }

    /// <summary>H、H₀ 必须 &gt; 0；否则为前置条件错误，不再求末层。</summary>
    private LayerHeights ReadLayerHeights(List<SceneIssue> errors)
    {
        long first = Require(_view.GetLengthNm("initial_layer_print_height"), "initial_layer_print_height");
        long layer = Require(_view.GetLengthNm("layer_height"), "layer_height");
        if (first <= 0)
        {
            errors.Add(new SceneIssue(-1, RuleLayerHeightRange, Messages.MessageTable.Text("E-SLC-FIRST-LAYER-HEIGHT-RANGE", ("value", LayerMm(first))), "initial_layer_print_height", null));
        }

        if (layer <= 0)
        {
            errors.Add(new SceneIssue(-1, RuleLayerHeightRange, Messages.MessageTable.Text("E-SLC-LAYER-HEIGHT-RANGE.global", ("value", LayerMm(layer))), "layer_height", null));
        }

        return new LayerHeights(first, layer, first > 0 && layer > 0);

        // 原版 "invalid value " 接 std::to_string 的取值（mm，6 位小数）〔Lix PrintConfig.cpp〕。
        static string LayerMm(long nm) => (nm / 1_000_000m).ToString("0.000000", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>物体层高 H_o：不为正时为前置条件错误（同工艺层高，带物体名）；返回 H_o &gt; 0 的物体。</summary>
    private Dictionary<int, long> CheckObjectLayers(ObjectTable objects, List<SceneIssue> errors)
    {
        var valid = new Dictionary<int, long>();
        foreach (ObjectInfo obj in objects.Objects)
        {
            if (!_inputs.ObjectLayers.TryGetValue(obj.Index.Value, out long h))
            {
                continue;
            }

            if (h > 0)
            {
                valid[obj.Index.Value] = h;
            }
            else
            {
                errors.Add(new SceneIssue(obj.Index.Value, RuleLayerHeightRange, Messages.MessageTable.Text("E-SLC-LAYER-HEIGHT-RANGE.object", ("object", obj.Name)), "layer_height", obj.Name));
            }
        }

        return valid;
    }

    /// <summary>
    /// 按物体判定：首层 / 层高大于该物体所用任一喷头的 <c>nozzle_diameter</c> 即错误，
    /// 每个物体每项至多一条，带物体名；相等时通过。物体所用喷头未知（空表）时判为不支持。
    /// </summary>
    private void CheckNozzles(ObjectTable objects, LayerHeights hs, Dictionary<int, long> objectLayers, List<SupportReason> reasons, List<SceneIssue> errors)
    {
        var nozzles = new Dictionary<int, long>();
        foreach (ObjectInfo obj in objects.Objects)
        {
            IReadOnlyList<int> heads = _inputs.ObjectHeads[obj.Index.Value];
            if (heads.Count == 0)
            {
                heads = [0]; // 物体没有挤出机时原版取 0 号挤出机的限制〔Lix Slicing.cpp〕
            }

            bool firstTooThick = false;
            bool layerTooThick = false;
            long objectLayer = objectLayers.TryGetValue(obj.Index.Value, out long ho) ? ho : hs.Layer;
            foreach (int head in heads)
            {
                if (!nozzles.TryGetValue(head, out long nozzle))
                {
                    nozzle = Require(_view.GetLengthNm("nozzle_diameter", head), "nozzle_diameter");
                    nozzles.Add(head, nozzle);
                }

                firstTooThick |= hs.First > nozzle;
                layerTooThick |= objectLayer > nozzle;
            }

            if (firstTooThick)
            {
                errors.Add(new SceneIssue(obj.Index.Value, RuleFirstLayer, Messages.MessageTable.Text("E-SLC-FIRST-LAYER-HEIGHT"), "initial_layer_print_height", obj.Name));
            }

            if (layerTooThick)
            {
                errors.Add(new SceneIssue(obj.Index.Value, RuleLayerHeight, Messages.MessageTable.Text("E-SLC-LAYER-HEIGHT"), "layer_height", obj.Name));
            }
        }
    }

    /// <summary>
    /// 末层层顶 t_last &gt; printable_height 为错误（等于通过）；t_last 由（Z_top，H₀，H）求出（删除尾部空层之前）。
    /// 实例高度未知时该物体记一条"不支持"（OBJECT_HEIGHT_UNKNOWN），并继续检查其余实例与物体（不因此漏报前置条件错误）。
    /// 层高不合法时不求末层（错误已由 <see cref="ReadLayerHeights"/> 给出）。
    /// </summary>
    /// <param name="multiHead">多头启用时 G_o 基准的层表：在它下面自定层高不固定的物体（C 类）按它求末层，同 P3 出层；其余物体照旧。</param>
    private void CheckHeights(ObjectTable objects, LayerHeights hs, ObjectLayerHeights? layering, ObjectLayerHeights? multiHead, long max, List<SceneIssue> errors)
    {
        foreach (ObjectInfo obj in objects.Objects)
        {
            bool tooTallReported = false;
            foreach (ObjectInstanceInfo inst in obj.Instances)
            {
                if (inst.PlanHeightNm is not long zTop)
                {
                    continue; // 没有可打印三角形的实例无从超高
                }

                if (!hs.Valid || tooTallReported)
                {
                    continue;
                }

                (long Bottom, long Top)? last = multiHead is not null && multiHead.IsCustom(obj.Index.Value, zTop, inst.Instance.Value) ? LastLayer(multiHead.PlanObject(obj.Index.Value, zTop, inst.Instance.Value))
                    : layering is not null ? LastLayer(layering.PlanObject(obj.Index.Value, zTop, inst.Instance.Value)) : LastUniformLayer(zTop, hs.First, hs.Layer);
                if (last is { } l && TooTall(obj.Name, l.Bottom, l.Top, max, UnscaledHeight(obj.Index.Value, inst.Instance.Value)) is { } text)
                {
                    errors.Add(new SceneIssue(obj.Index.Value, RuleTooTall, text, null, obj.Name));
                    tooTallReported = true;
                }
            }
        }
    }

    /// <summary>
    /// 有筏物体：末层层顶按打印 Z（筏抬升 + 物体层从 0 起等厚的末层顶）再比一次 <c>printable_height</c>〔Lix Print.cpp，<c>layers</c> 为含抬升的打印 Z〕。
    /// 无筏物体的检查在 <see cref="CheckHeights"/> 中已做过。
    /// </summary>
    private void CheckRaftHeights(ObjectTable objects, Dictionary<int, Slicing.RaftPlan> rafts, ObjectLayerHeights? layering, List<SceneIssue> errors)
    {
        long max = Require(_view.GetZNm("printable_height"), "printable_height");
        foreach (ObjectInfo obj in objects.Objects)
        {
            if (!rafts.TryGetValue(obj.Index.Value, out Slicing.RaftPlan? raft))
            {
                continue;
            }

            foreach (ObjectInstanceInfo inst in obj.Instances)
            {
                // 末层按切片同一网格（有自定义分层时 ObjectLayerHeights.PlanRaft，同 SlicingStages）。
                if (inst.PlanHeightNm is long zTop && LastLayer(layering?.PlanRaft(obj.Index.Value, zTop, inst.Instance.Value) ?? LayerGrid.Uniform(raft.ObjectLayerNm, raft.ObjectLayerNm, zTop)) is { } l
                    && TooTall(obj.Name, raft.LiftNm + l.Bottom, raft.LiftNm + l.Top, max, UnscaledHeight(obj.Index.Value, inst.Instance.Value) is long u ? raft.LiftNm + u : null) is { } text)
                {
                    errors.Add(new SceneIssue(obj.Index.Value, RuleTooTall, text, null, obj.Name));
                    break;
                }
            }
        }
    }

    private static (long Bottom, long Top)? LastLayer(LayerGrid grid) => grid.Count == 0 ? null : (grid.Bottom(grid.Count - 1), grid.Top(grid.Count - 1));

    private static (long Bottom, long Top)? LastUniformLayer(long zTop, long h0, long h) =>
        LastLayerTop(zTop, h0, h) is long t ? (t == h0 ? 0 : t - h, t) : null;

    /// <summary>
    /// 超高判定与文案，照 OrcaSlicer v2.5.0 Print.cpp / Slicing.cpp（<c>layers</c> 为各层底、顶交替，末层顶为已含收缩补偿的打印 Z）：
    /// 施加了 Z 收缩补偿、末层顶 &gt; <c>printable_height</c>、而未缩放的高度 <paramref name="unscaled"/>（第一遍的物体原高，有筏时加筏抬升）≤ <c>printable_height</c> 时为收缩补偿超高；
    /// 否则末层顶 &gt; <c>printable_height</c> 时，末层中点也超过为物体超高，不然为"物体本身放得下、末层超高"并接一句建议。都不超过为 null。容差不另加 EPSILON。
    /// </summary>
    private Messages.MessageText? TooTall(string name, long bottom, long top, long max, long? unscaled)
    {
        if (top <= max)
        {
            return null;
        }

        if (_inputs.ShrinkApplied is { ZPercent: not 100 } && unscaled is long u && u <= max)
        {
            return Messages.MessageTable.Text("E-SLC-TOO-TALL.shrinkage", ("object", name));
        }

        return bottom + top > 2 * max
            ? Messages.MessageTable.Text("E-SLC-TOO-TALL.whole", ("object", name))
            : Messages.MessageTable.Text("E-SLC-TOO-TALL.last_layer", ("object", name));
    }

    /// <summary>收缩补偿施加前（第一遍）该实例的规划高度（nm）；未缩放或无从得知时为 null。</summary>
    private long? UnscaledHeight(int obj, int inst) =>
        _inputs.ShrinkUnscaledHeightsNm is { } h && obj < h.Length && inst >= 0 && inst < h[obj].Length ? h[obj][inst] : null;

    /// <summary>
    /// 物体内可变层高的 P2 判定。按实例的 Z_top 区分原版的打印物体（同一物体高度相同的实例共用一份曲线与层集合）。
    /// <list type="number">
    /// <item>有塔、打印物体多于一个、任一物体有高度范围或层高曲线时，各曲线与末点 z 最大者逐元素比较（比到较短一份，差 &gt; ε/2 即不同），
    /// 不同判 <c>TOWER_LAYERING_REFUSED</c>（R1；原版报错拒切）〔Lix Print.cpp〕。</item>
    /// <item>有物体按曲线求层时：多头独立层高启用且该物体可能合层（<see cref="MayCombine"/>）判 <c>VARIABLE_LAYER_HEIGHT_MULTI_HEAD</c>，
    /// 物体开有机树支撑判 <c>VARIABLE_LAYER_HEIGHT_SUPPORT</c>（同原版，普通支撑与经典树照切）；层厚越出 [min_layer_height, max_layer_height] 不判（原版照用曲线层厚）。</item>
    /// </list>
    /// </summary>
    private void JudgeVariableLayers(ObjectTable objects, ObjectLayerHeights layering, Slicing.MultiHead.GridPlan? multiHeadPlan, List<SupportReason> reasons)
    {
        // 打印物体按（Z_top，混色 PrintObject 组）区分：混色层高改写按实例所在组求层，不开改写时组恒为 −1，同按 Z_top。
        var printObjects = new List<(ObjectInfo Obj, long ZTop, int Inst)>();
        bool anyCustom = false;
        foreach (ObjectInfo obj in objects.Objects)
        {
            anyCustom |= layering.HasCustomLayering(obj.Index.Value);
            var seen = new HashSet<(long, int)>();
            foreach (ObjectInstanceInfo inst in obj.Instances)
            {
                if (inst.PlanHeightNm is long zTop && seen.Add((zTop, layering.MixedGroupOf(obj.Index.Value, inst.Instance.Value))))
                {
                    printObjects.Add((obj, zTop, inst.Instance.Value));
                }
            }
        }

        ConfigRead<bool> tower = _view.GetBool("enable_prime_tower");
        bool towerInUse = _inputs.FilamentHeads.Count > 1 && (!tower.IsOk || tower.Value);

        // 物体层高：照原版，塔在用且两个以上打印物体的层高彼此不同时拒切〔Lix Print.cpp〕。多头独立层高启用时比较规划后的物体网格
        // （原版比较 slicing_parameters()，即调匀后的物体层高；没有覆盖的物体为改写后的工艺层高 G）。
        // 多头独立层高、"加支撑"与物体层高同用都不判：H_o ≠ H 的物体落在自己的区域表项上，P6s 的逐物体生成视图按 H_o 求支撑参数，同原版〔Lix PrintObject.cpp〕。
        long HeightOf(int o) => multiHeadPlan?.Objects.FirstOrDefault(x => x.Index.Value == o)?.GridNm ?? layering.LayerOf(o);
        bool objectHeightsDiffer = printObjects.Select(p => HeightOf(p.Obj.Index.Value)).Distinct().Count() > 1;
        if (towerInUse && printObjects.Count > 1 && objectHeightsDiffer)
        {
            reasons.Add(SupportRuleEval.Reason("dynamic", "object", printObjects[0].Obj.Name + " (prime tower)", "LAYER_HEIGHT_PER_OBJECT",
                ("reason", "objects with different layer heights are not supported together with a prime tower (the reference engine refuses)")));
        }

        if (anyCustom && printObjects.Count > 1 && towerInUse)
        {
            // 有筏的物体按首层不固定的曲线比较（同 P2 之后的切片，ObjectLayerHeights.PlanRaft）。
            long[][] profiles = [.. printObjects.Select(p => RaftOn(p.Obj.Index.Value) ? layering.RaftProfile(p.Obj.Index.Value, p.ZTop, p.Inst) : layering.Profile(p.Obj.Index.Value, p.ZTop, p.Inst))];
            int tallest = 0;
            for (int i = 1; i < profiles.Length; i++)
            {
                if (profiles[i][^2] > profiles[tallest][^2])
                {
                    tallest = i;
                }
            }

            for (int i = 0; i < profiles.Length; i++)
            {
                if (i != tallest && !SameProfile(profiles[i], profiles[tallest]))
                {
                    reasons.Add(SupportRuleEval.Reason("dynamic", "object", printObjects[i].Obj.Name, "TOWER_LAYERING_REFUSED"));
                    break;
                }
            }
        }

        // 有筏的物体按首层不固定的网格判（同切片，ObjectLayerHeights.IsRaftCustom）。
        var custom = printObjects.Where(p => RaftOn(p.Obj.Index.Value) ? layering.IsRaftCustom(p.Obj.Index.Value, p.ZTop, p.Inst) : layering.IsCustom(p.Obj.Index.Value, p.ZTop, p.Inst)).ToList();
        if (custom.Count == 0)
        {
            return;
        }

        // 原版只拒有合层区域的物体（object_has_combined_regions）〔Lix Print.cpp〕，没有合层时照曲线 / 高度范围求层。
        // 本处照原版逐区域判（MayCombine）；不合层的物体（C 类）由 P3 按同一层表的曲线出层。
        if (multiHeadPlan is not null && custom.FirstOrDefault(p => MayCombine(multiHeadPlan, p.Obj.Index.Value)) is { Obj: not null } combined)
        {
            reasons.Add(SupportRuleEval.Reason("dynamic", "object", combined.Obj.Name, "VARIABLE_LAYER_HEIGHT_MULTI_HEAD"));
        }

        // 原版只拒有机树：物体开支撑、树形类型且样式字面为 organic（default 不算），曲线求出的层不是固定层高〔Lix Print.cpp〕；
        // 普通支撑、经典树与只有筏照切。按物体所在表项的视图判，读不出按真（fail-closed）。
        foreach ((ObjectInfo obj, long _, int _) in custom)
        {
            ConfigView v = ObjectViews is not null && ObjectViews.TryGetValue(obj.Index.Value, out ConfigView? ov) ? ov : _view;
            if (OrganicWithSupport(v))
            {
                reasons.Add(SupportRuleEval.Reason("dynamic", "object", obj.Name, "VARIABLE_LAYER_HEIGHT_SUPPORT"));
                break;
            }
        }

        // raft_layers 读不出时按无筏（PlanRafts 另判 CONFIG_UNREADABLE）。
        bool RaftOn(int o) => (ObjectViews is not null && ObjectViews.TryGetValue(o, out ConfigView? rv) ? rv : _view).GetInt("raft_layers") is { IsOk: true } r && r.Value > 0;
    }

    /// <summary>
    /// 螺旋花瓶与头独立层高（<c>SPIRAL_MODE_REFUSED.per_extruder</c>）〔Lix Print.cpp〕：原版只在某物体有合层区域
    /// （区域、墙、墙分割、顶面或实心的倍数 &gt; 1）时拒切；本处照原版逐区域判（<see cref="MayCombine"/>）。
    /// </summary>
    private void JudgeSpiralCombined(ObjectTable objects, Slicing.MultiHead.GridPlan plan, List<SupportReason> reasons)
    {
        ConfigRead<string> sm = _view.GetText("spiral_mode");
        if (!sm.IsOk || sm.Value.Trim() is not ("1" or "true"))
        {
            return;
        }

        foreach (ObjectInfo obj in objects.Objects)
        {
            if (MayCombine(plan, obj.Index.Value))
            {
                ConfigRead<string> elh = _view.GetText("extruder_layer_height");
                reasons.Add(SupportRuleEval.Config("extruder_layer_height", elh.IsOk ? elh.Value : string.Empty, "SPIRAL_MODE_REFUSED.per_extruder"));
                return;
            }
        }
    }

    /// <summary>
    /// 界面壳与头独立层高（<c>INTERFACE_SHELLS.per_extruder</c>）〔Lix Print.cpp〕：
    /// 某物体有合层区域（同 <see cref="JudgeSpiralCombined"/> 的 <see cref="MayCombine"/>）且该物体 <c>interface_shells</c> = 1 时拒切，键 <c>extruder_layer_height</c>。
    /// <c>interface_shells</c> 是物体类键，按物体视图读（照原版布尔读法，<see cref="Infill.InfillConfig.ReadBool"/>）。
    /// </summary>
    private void JudgeInterfaceShellsCombined(ObjectTable objects, Slicing.MultiHead.GridPlan plan, List<SupportReason> reasons)
    {
        foreach (ObjectInfo obj in objects.Objects)
        {
            ConfigView v = ObjectViews is not null && ObjectViews.TryGetValue(obj.Index.Value, out ConfigView? ov) ? ov : _view;
            if (Infill.InfillConfig.ReadBool(v, Infill.InfillConfig.InterfaceShellsKey, false) && MayCombine(plan, obj.Index.Value))
            {
                ConfigRead<string> elh = _view.GetText("extruder_layer_height");
                reasons.Add(SupportRuleEval.Config("extruder_layer_height", elh.IsOk ? elh.Value : string.Empty, "INTERFACE_SHELLS.per_extruder"));
                return;
            }
        }
    }

    /// <summary>
    /// 物体 <paramref name="obj"/> 有合层区域：照原版 <c>object_has_combined_regions</c> 逐区域判（<see cref="Slicing.MultiHead.RegionRunPass.HasCombinedRegion"/>，
    /// 式子与 P3 同源）〔Lix Print.cpp〕。P1 没给逐区域读数（直接构造的测试输入）或该物体有读不出的区域键时按真。
    /// </summary>
    private bool MayCombine(Slicing.MultiHead.GridPlan plan, int obj)
    {
        if (_inputs.ObjectRegionPitch is not { } pitch || _inputs.EffectiveFilamentMap is not { } map || obj >= pitch.Count || pitch[obj] is not { } regions)
        {
            return true;
        }

        long go = 0;
        foreach (Slicing.MultiHead.ObjectGridPlan o in plan.Objects)
        {
            if (o.Index.Value == obj)
            {
                go = o.GridNm;
                break;
            }
        }

        if (go <= 0)
        {
            return false; // 不在网格规划内（没有可打印实例），原版不进 Print
        }

        return Slicing.MultiHead.RegionRunPass.HasCombinedRegion(plan, map, regions, go);
    }

    /// <summary>原版 <c>enable_support</c> 且 <c>is_tree(support_type)</c> 且 <c>support_style == smsTreeOrganic</c>〔Lix Print.cpp〕；任一键读不出按真。</summary>
    private static bool OrganicWithSupport(ConfigView v)
    {
        ConfigRead<string> enable = v.GetText("enable_support");
        ConfigRead<string> type = v.GetText("support_type");
        ConfigRead<string> style = v.GetText("support_style");
        if (!enable.IsOk || !type.IsOk || !style.IsOk)
        {
            return true;
        }

        return !SupportRuleEval.ValueEquals(enable.Value.Trim(), "0") && Support.SupportParameters.IsTree(type.Value.Trim()) && style.Value.Trim() == "organic";
    }

    /// <summary>原版的曲线比较：逐元素比到较短一份为止，差 &gt; ε/2 即不同。</summary>
    private static bool SameProfile(long[] a, long[] b)
    {
        for (int i = 0; i < a.Length && i < b.Length; i++)
        {
            if (Math.Abs(a[i] - b[i]) * 2 > ObjectLayering.EpsilonNm)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// 擦拭塔上界估计用的层高：各打印物体层高中最小者，有物体层高覆盖的取 H_o（<paramref name="objectLayers"/>），没有的取工艺层高。
    /// 多头独立层高下塔上界按工艺层高求、不按规划后的物体网格（P6s / P7 / P7t 没有到 P2 的数据边）。
    /// 塔随最细的物体层出层，层高越小层数越多、每层越深，取最小者使估计仍为上界；没有可打印实例时为工艺层高。
    /// P2 预查、P6s 支撑避让、P7 brim 避让与 P7t 的上界重算都用这一个值；P7t 终检与 P8 写出前的复判照旧按实际塔边框。
    /// </summary>
    internal static long TowerLayerNm(ObjectTable objects, IReadOnlyDictionary<int, long> objectLayers, long processLayerNm)
    {
        long min = long.MaxValue;
        foreach (ObjectInfo obj in objects.Objects)
        {
            bool printed = false;
            foreach (ObjectInstanceInfo inst in obj.Instances)
            {
                printed |= inst.HeightNm is not null;
            }

            if (!printed)
            {
                continue;
            }

            long h = objectLayers.TryGetValue(obj.Index.Value, out long ho) && ho > 0 ? ho : processLayerNm;

            min = Math.Min(min, h);
        }

        return min == long.MaxValue ? processLayerNm : min;
    }

    /// <summary>t₀ = H₀，t_k = H₀ + k·H；层 k 存在 ⇔ p_k = r((b_k + t_k)/2) &lt; Z_top；返回最后一层的层顶，无层时 null。</summary>
    internal static long? LastLayerTop(long zTop, long h0, long h)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(h0);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(h);
        if (LayerSet.SliceHeight(0, h0) >= zTop)
        {
            return null;
        }

        // 最大 k ≥ 0 使 p_k < Z_top；p_k 对 k 单调递增，二分。
        long lo = 0;
        long hi = Math.Max(1, (zTop / h) + 2);
        while (lo < hi)
        {
            long mid = lo + ((hi - lo + 1) / 2);
            long b = mid == 0 ? 0 : h0 + ((mid - 1) * h);
            long t = h0 + (mid * h);
            if (LayerSet.SliceHeight(b, t) < zTop)
            {
                lo = mid;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return h0 + (lo * h);
    }

    /// <summary>床多边形（printable_area）；不可用（少于 3 点、面积为 0、不简单）时记"不支持"并返回 null。</summary>
    private Point2[]? ReadBed(List<SupportReason> reasons)
    {
        Point2[]? pts = Require(BedPolygon.Read(_view, out string text), "printable_area");
        if (pts is null)
        {
            // STL 在 P1 已判出同一条（跳过落床时），经 ConfigReasons 先列出：这里不重复记。
            SupportReason bedShape = BedShapeReason(text);
            bool listed = false;
            foreach (SupportReason r in _inputs.ConfigReasons)
            {
                listed |= r == bedShape;
            }

            if (!listed)
            {
                reasons.Add(bedShape);
            }

            return null;
        }

        return pts;
    }

    /// <summary>
    /// 越床〔Lix Snapmaker_Orca.cpp〕：P1 已照原版逐实例判定并去掉完全越床的实例。盘上没有完全在床内的实例为
    /// <c>E-SLC-NO-PRINTABLE-OBJECT</c>（原版 −50，先判）；否则有部分越床的实例为 <c>E-SLC-PARTLY-OUTSIDE-BED</c>（原版 −52）。均为场景错误（退出码 5）。
    /// </summary>
    private static void CheckBed(BedFitSummary fit, List<SceneIssue> errors)
    {
        if (!fit.AnyInside)
        {
            errors.Add(new SceneIssue(-1, RuleBed, Messages.MessageTable.Text("E-SLC-NO-PRINTABLE-OBJECT"), null, null));
        }
        else if (fit.PartlyOutsideObject >= 0)
        {
            errors.Add(new SceneIssue(fit.PartlyOutsideObject, RuleBed, Messages.MessageTable.Text("E-SLC-PARTLY-OUTSIDE-BED"), null, fit.PartlyOutsideName));
        }
    }

    private static T Require<T>(ConfigRead<T> read, string key) =>
        read.IsOk ? read.Value : throw Unreadable(key, read.Status);

    /// <summary>床多边形不合格（BED_SHAPE）；P2 与 STL 跳过落床时的 P1（M4Inputs）同一条。</summary>
    internal static SupportReason BedShapeReason(string text) =>
        SupportRuleEval.Config("printable_area", text, "BED_SHAPE");

    /// <summary>配置键读不出（CONFIG_UNREADABLE，退出码 3）；P2 与 STL 落床前的床读取（M4Inputs）同一口径。</summary>
    internal static PipelineFailureException Unreadable(string key, ReadStatus status) =>
        new(GeoErrorCategory.Unsupported, Messages.MessageTable.Text("E-SUP-CONFIG.unreadable", ("key", key)), reasons: [SupportRuleEval.Config(key, status.ToString(), "CONFIG_UNREADABLE", ("detail", null))]);
}

/// <summary>P2 的输出（P3 门控依赖它是否通过）。</summary>
public sealed record SupportCheckResult(bool Supported)
{
    /// <summary>P2 已做过基础网格规划（不论是否启用）。P3 在放行路径上读到 false 即为缺少基础结果，按内部错误结束。</summary>
    public bool GridPlanned { get; init; }

    /// <summary>冻结的基础网格规划；未启用（没有用到的头 h_e &gt; 0）时为 null，P3 走原路径。</summary>
    public Slicing.MultiHead.GridPlanResult? GridPlan { get; init; }

    /// <summary>有筏物体（物体下标）的筏规划；没有筏时为 null。P3 照用，不重读筏键。</summary>
    public IReadOnlyDictionary<int, Slicing.RaftPlan>? Rafts { get; init; }
}
