using System.Globalization;
using System;
using System.Collections.Generic;
using SlicerNet.Core.Config;
using SlicerNet.Core.Numerics;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.Pipeline.Stages;

/// <summary>
/// P2 的模型 / 场景特征输入（配置键不能判定的行）。全部成员为 <c>required</c>：生产方必须逐项给出，漏填即编译错误（不允许"未填 = 支持"）。
/// 标 P0 的由加载阶段填写；标 P1 的由配置组合阶段（逐零件生效值与耗材→喷头映射）填写。
/// 生产方无法确定某项时必须填"存在 / 不同"（不确定即不支持）。
/// </summary>
public sealed record SupportInputs
{
    private readonly IReadOnlyList<IReadOnlyList<int>> _objectHeads = [];
    private readonly IReadOnlyList<string> _keysDiffering = [];
    private readonly IReadOnlyList<SupportReason> _configReasons = [];
    private readonly IReadOnlyList<int> _usedFilamentsAll = [];

    /// <summary>
    /// P1：配置层的不支持原因（未核对键、不可解析值、<c>ConfigInterimSupport</c>、<c>u1tco_*</c> 等）。
    /// P2 把它们排在各判定模块的原因之前写入，<c>report.json</c> 的 <c>support</c> 只有这一个来源。
    /// </summary>
    public required IReadOnlyList<SupportReason> ConfigReasons
    {
        get => _configReasons;
        init => _configReasons = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>P1：正式装配读集中整键缺省、且约定表没有给出取值的键（UTF-8 字节序）。P2 在各判定模块之后为其中尚无本键原因的键各记一条 <c>KEY_MISSING_NO_CONVENTION</c>。直接构造的测试输入可不填。</summary>
    public IReadOnlyList<string> MissingReadKeys
    {
        get => _missingReadKeys;
        init => _missingReadKeys = value ?? throw new ArgumentNullException(nameof(value));
    }

    private readonly IReadOnlyList<string> _missingReadKeys = [];

    /// <summary>P1：任务中可打印零件实际使用的逻辑耗材号（0 起，升序、不重复；零件生效的 <c>extruder</c>）。供按耗材扫描的模块（MACRO 的逐耗材模板）只看用到的耗材。</summary>
    public required IReadOnlyList<int> UsedFilaments { get; init; }

    /// <summary>P1：每个逻辑耗材（按耗材号，0 起）的生效头（0 起），与 <c>M4ConfigOutput.Filaments</c> 同源（同一个 <c>FilamentMap</c>）。P2 逐耗材判定、P8 配置块与 P9 用同一份映射。</summary>
    public required IReadOnlyList<int> FilamentHeads { get; init; }

    /// <summary>P1：所用逻辑耗材集合 U_all，0 起、升序、不重复，"宁多不少"。凡写"所用耗材"的判定行一律读它；<see cref="UsedFilaments"/> 只保留给非判定用途。</summary>
    public required IReadOnlyList<int> UsedFilamentsAll
    {
        get => _usedFilamentsAll;
        init => _usedFilamentsAll = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>P1：生效的耗材到喷头映射（P1 已解析，判定模块不得重新解析）。测试中可为 null。</summary>
    public FilamentMap? EffectiveFilamentMap { get; init; }

    /// <summary>P1：H_up，全部实例末层层顶的最大值（nm，打印坐标）；层高读不出时为 null。</summary>
    public long? TowerHeightUpperNm { get; init; }

    /// <summary>P1：H_lo，"确定有换刀"的最高层层顶；没有时为 0，层高读不出时为 null。</summary>
    public long? TowerHeightLowerNm { get; init; }

    /// <summary>P1：每个物体（按物体序号）实际使用的物理喷头，升序、不重复——该物体可打印零件的逻辑耗材经生效的 <c>filament_map</c> 换算。供按物体比较喷嘴直径。</summary>
    public required IReadOnlyList<IReadOnlyList<int>> ObjectHeads
    {
        get => _objectHeads;
        init => _objectHeads = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>
    /// P1：每个物体可打印零件实际用到的物理喷头，升序、不重复，是 <see cref="ObjectHeads"/> 的子集，供 P2 网格规划使用。
    /// 物体至少有一个 printable 实例时，取其可打印零件的生效 <c>extruder</c> 经 <c>filament_map</c> 换算成的头；修饰体、按用途耗材、支撑耗材不计。
    /// 没有 printable 实例的物体，或零件耗材无效的物体（该作业已由 <c>PART_EXTRUDER</c> 拒绝）为空。只由生产路径填写；直接构造的测试输入为 null。
    /// </summary>
    public IReadOnlyList<IReadOnlyList<int>>? ObjectPrintableHeads { get; init; }

    /// <summary>
    /// P1：每个物体（按物体序号）用到的逻辑耗材（0 起），升序、不重复：零件、修饰体与涂色的颜色〔Lix Snapmaker_Orca.cpp〕。
    /// 各头范围的零件预查只判单耗材物体。零件耗材无效的物体为空。只由生产路径填写；直接构造的测试输入为 null。
    /// </summary>
    public IReadOnlyList<IReadOnlyList<int>>? ObjectFilaments { get; init; }

    /// <summary>
    /// P1：每个物体各区域的合层读数与六个用途耗材（区域配置表 <c>ObjectRegionPitch</c>）；某物体为 null 时该物体有读不出的区域键。
    /// P2 据此照原版逐区域判物体有没有合层区域〔Lix Print.cpp〕。直接构造的测试输入为 null（P2 按可能合层）。
    /// </summary>
    internal IReadOnlyList<IReadOnlyCollection<(Slicing.MultiHead.RegionRunPass.RegionConfig Config, RoleFilaments Roles)>?>? ObjectRegionPitch { get; init; }

    /// <summary>
    /// P1：喷嘴簇 <c>Manual</c> 分组改写生效 <c>filament_map</c> 之前的用户映射原文（各元素，1 起头号）；P1 没有改写时为 null。
    /// P2 <c>NOZZLE_COUNT_MANUAL_REMAP</c> 按它判所用耗材是否换头。
    /// </summary>
    public IReadOnlyList<string>? ManualMapBeforeRegroup { get; init; }

    /// <summary>P1：在物体 / 零件之间生效值不同的键（按生效值比较；<c>extruder</c> 可以出现，判定时忽略）。</summary>
    public required IReadOnlyList<string> KeysDifferingAcrossParts
    {
        get => _keysDiffering;
        init => _keysDiffering = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>P0：包中有层高曲线条目（3MF 的 layer_heights_profile 数据），或有不确定数据。</summary>
    public required bool HasLayerHeightProfile { get; init; }

    /// <summary>P0：不能使用的层高曲线数据（<c>ModelFeatures.HasUnusableLayerHeightProfile</c>；只作依据）。</summary>
    public bool HasUnusableLayerHeightProfile { get; init; }

    /// <summary>
    /// P1：有层高曲线的物体（按物体序号）的曲线（nm，(z, h) 平铺；<c>RegionConfigTable.LayerProfiles</c>）。
    /// 末点 z 与实例的 Z_top 相差不超过 1 µm 时用它，否则由高度范围求曲线。
    /// </summary>
    public IReadOnlyDictionary<int, long[]> LayerProfiles { get; init; } = new Dictionary<int, long[]>();

    /// <summary>P1：有高度范围或层高曲线的物体的 <c>min_layer_height</c>（<c>RegionConfigTable.ProbeMinLayers</c>；生成器的探测高度）。</summary>
    public IReadOnlyDictionary<int, long> ProbeMinLayers { get; init; } = new Dictionary<int, long>();

    /// <summary>P1：物体层高与工艺层高不同的物体的物体层高（<c>RegionConfigTable.ObjectLayers</c>）；可为 ≤ 0，由 P2 报错。</summary>
    public IReadOnlyDictionary<int, long> ObjectLayers { get; init; } = new Dictionary<int, long>();

    /// <summary>P1：塔位已照原版夹回可打印区时的记录；P2 据此发 W-TC-016。未夹取为 null。</summary>
    internal ToolChange.TowerClamp? TowerClamp { get; init; }

    /// <summary>P1：本次已按擦拭塔自动避让挪过塔位；P2 据此发 W-TC-021，不再避让。未挪为 null。</summary>
    internal ToolChange.TowerRelocation? TowerRelocation { get; init; }

    /// <summary>P1：本次运行允许 P2 选新塔位（调用方会以塔位覆盖重准备）。只有切片入口置真，且要开关 <see cref="TowerObjectAvoid"/> 开着。</summary>
    internal bool TowerAvoidSearch { get; init; }

    /// <summary>
    /// P1：本次运行允许 P2 为避免机头碰物体（跳过稀疏层的近处档净空，D-TCO-005 0.4）选新塔位：只有切片入口第一次运行置真，不看
    /// <see cref="TowerObjectAvoid"/>（负责人 2026-12-09：能安全修正就替用户修正）。
    /// </summary>
    internal bool TowerHeadAvoidSearch { get; init; }

    /// <summary>P1：宿主开关 <c>u1tco_tower_object_avoid</c> 为 1：P2 上界压物体照旧作为 E-TC-001 错误、可自动避让。缺省 false 照官方 2.4.1：不拒切、不避让，P7t 按实际塔终判 E-TC-001。</summary>
    internal bool TowerObjectAvoid { get; init; }

    /// <summary>P1：宿主开关 <c>u1tco_tower_avoid_once</c> 开着、本次还没挪过塔（转换工程的一次性挪塔，D-TWC-008 0.2 第 3 节）：P2 上界压物体即选新塔位，找不到不拒切。</summary>
    internal bool TowerAvoidOnce { get; init; }

    /// <summary>P1：本次运行允许 P7t 在实际塔出可打印区时选新塔位（调用方会以塔位覆盖重准备）。第一次运行与 <see cref="TowerAvoidSearch"/> 相同；P2 避让物体挪过塔位后的那次也允许。</summary>
    internal bool TowerFitSearch { get; init; }

    /// <summary>P1：塔位夹取所用的估算与夹取后的塔位（不论是否挪动）。缠绕检测的塔禁区检查用。不夹取时为 null。</summary>
    internal ToolChange.TowerClamp? TowerEstimate { get; init; }

    /// <summary>P0：存在没有可打印零件的实例（只有负体积、修饰体等）。</summary>
    public required bool HasInstanceWithoutPrintablePart { get; init; }

    /// <summary>P0：存在全部零件为负体积的物体。</summary>
    public required bool HasObjectWithOnlyNegativeVolumes { get; init; }

    /// <summary>P0：存在修饰体零件。</summary>
    public required bool HasModifiers { get; init; }

    /// <summary>P1：修饰体处于仍不支持的组合（花瓶 + 多墙组、静态候选组合数 &gt; 4 096），每条一句说明；为空时修饰体本身不判不支持。</summary>
    public IReadOnlyList<string> ModifierBlockers { get; init; } = [];

    /// <summary>P1：螺旋花瓶下多耗材或墙不兼容的物体说明（<c>RegionConfigTable.SpiralMultiMaterial</c>）。</summary>
    public IReadOnlyList<string> SpiralMultiMaterial { get; init; } = [];

    /// <summary>P1：槽位式混色的设置；各头范围预查把不可打印集合中的混色槽展开成分量。没有混色槽时为 null。</summary>
    internal Mixed.MixedSlotSetup? MixedSlots { get; init; }

    public int InstanceCount { get; init; } = 1;

    public int PrintableInstanceCount { get; init; } = 1;

    /// <summary>P0：各物体各实例是否可打印（按场景物体、实例次序，与对象表同号）；空表示全部可打印。逐件净空检查只看可打印实例（原版不可打印实例不建 PrintInstance）。</summary>
    public IReadOnlyList<IReadOnlyList<bool>> InstancePrintable { get; init; } = [];

    /// <summary>P0：任一物体有有效的高度范围（layer_config_ranges），或有不能使用的范围数据。</summary>
    public required bool HasLayerConfigRanges { get; init; }

    /// <summary>
    /// P1：有高度范围的物体（按物体序号）各范围的层高，范围按 (min, max) 升序、同 (min, max) 只留最后一个（<c>RegionConfigTable.RangeHeights</c>）。
    /// 没有高度范围的物体不在表中。P2 由它求层集合，做可变层高的判定与按实际层的末层检查。
    /// </summary>
    public IReadOnlyDictionary<int, RangeLayerHeight[]> RangeHeights { get; init; } = new Dictionary<int, RangeLayerHeight[]>();

    /// <summary>P0：不能使用的高度范围数据（导入不再产生，恒为 false，只留给既有测试）。</summary>
    public bool HasUnusableLayerRanges { get; init; }

    /// <summary>P0：导入器判为"存在"的依据（<c>ModelFeatures.Evidence</c>，次序同导入器）；原因消息引用对应特征的第一条依据。没有依据时为空。</summary>
    public IReadOnlyList<string> FeatureEvidence { get; init; } = [];

    /// <summary>P0：任一零件带涂色（多材料、支撑、接缝、模糊皮肤等任一种涂色数据）。</summary>
    public required bool HasPainting { get; init; }

    public bool HasSupportPainting { get; init; }

    /// <summary>P0：绒毛涂色（<c>paint_fuzzy_skin</c> / 旧名 <c>paint_fuzzy</c>，特征 <c>paint_fuzzy_skin</c>）。</summary>
    public bool HasFuzzyPainting { get; init; }

    public required bool HasSeamFeatures { get; init; }

    /// <summary>P0：存在支撑阻断零件。</summary>
    public required bool HasSupportBlockers { get; init; }

    /// <summary>P0：存在支撑增强零件。</summary>
    public required bool HasSupportEnforcers { get; init; }

    /// <summary>P0：存在类型未知的零件。</summary>
    public required bool HasUnknownPartTypes { get; init; }

    public BedFitSummary? BedFit { get; init; }

    internal ShrinkCompensation.Decision? ShrinkDecided { get; init; }

    /// <summary>P1：已施加到几何上的收缩补偿（第二遍才有）；未缩放时为 null。P2 超高按它分收缩一支。</summary>
    internal ShrinkCompensation.Decision? ShrinkApplied { get; init; }

    /// <summary>P1：缩放前（第一遍）各实例的规划高度（nm，按物体、实例序号；原版 <c>object_print_z_uncompensated_max</c> 的物体原高）；未缩放时为 null。</summary>
    internal long?[][]? ShrinkUnscaledHeightsNm { get; init; }

    /// <summary>P0：所选盘的逐层自定义 G-code 有暂停条目（到达 <c>machine_pause_gcode</c> 插入点）。</summary>
    public required bool HasPauseEvents { get; init; }

    /// <summary>P0：所选盘的逐层自定义 G-code 有模板条目（到达 <c>template_custom_gcode</c> 插入点）。</summary>
    public required bool HasCustomGcodeEvents { get; init; }

    /// <summary>
    /// P1：生效机型档案的 <c>toolchange.dock_zone_y_min_mm</c>（热床坐标 nm；生产方见 <see cref="Machine.MachineProfileSelection.DockZoneYMinNmForJob"/>）。
    /// 缺省 null 即"档案缺该键"：支撑生效时判 <c>MACHINE_PROFILE_MISSING</c>，是安全一侧，所以不设为 <c>required</c>。
    /// </summary>
    public long? MachineDockZoneYMinNm { get; init; }

    /// <summary>
    /// 生效机型档案的固件加速度上限 K_a（<c>kinematics.max_accel</c>；<see cref="Machine.MachineProfileSelection.MaxAccelForJob"/>）。
    /// P2 据此静态判模板中字面写出的 <c>SET_VELOCITY_LIMIT ACCEL</c>（<c>TEMPLATE_ACCEL_OVER_LIMIT</c>）。null = 无档案，不判。
    /// </summary>
    public int? MachineMaxAccel { get; init; }

    /// <summary>全部物体所用喷头之并，升序。</summary>
    internal int[] UsedHeads()
    {
        var set = new SortedSet<int>();
        foreach (IReadOnlyList<int> heads in _objectHeads)
        {
            ArgumentNullException.ThrowIfNull(heads);
            foreach (int h in heads)
            {
                set.Add(h);
            }
        }

        return [.. set];
    }
}

/// <summary>规则模块判定时可用的数据（只读）。</summary>
public sealed class SupportJudgeContext
{
    internal SupportJudgeContext(ConfigView view, SupportInputs inputs, IReadOnlyList<int> usedHeads)
    {
        View = view;
        Inputs = inputs;
        UsedHeads = usedHeads;
    }

    /// <summary>P2 的配置视图（声明见 <see cref="SupportAndPreSliceStage.CreateDeclaration"/>）。</summary>
    public ConfigView View { get; }

    public SupportInputs Inputs { get; }

    /// <summary>本任务实际使用的物理喷头，升序。</summary>
    public IReadOnlyList<int> UsedHeads { get; }

    /// <summary>
    /// 视图是否有区域在用。为假时（工艺层视图、而所有零件都落在其他表项上）不做按区域的线宽 ≥ 层高检查：
    /// 原版逐物体按物体层高与该物体的区域配置检查〔Lix Print.cpp〕，没有区域用的配置不检查。
    /// </summary>
    public bool RegionsUse { get; init; } = true;
}

/// <summary>一个模块的静态判定表（判定表是数据）。原因按确定的顺序给出；每条原因的说明以原因码开头。模块读取的键须在 TypedKeys / TextKeys 中列出，P2 的配置声明由各模块的这两张表合成。</summary>
public interface ISupportRules
{
    /// <summary>模块标识（<see cref="SupportRuleModules"/>）。</summary>
    public string ModuleId { get; }

    public IReadOnlyList<string> TypedKeys { get; }

    /// <summary>以文本方式读取的键（只比较值文本，不需要量纲确认）。</summary>
    public IReadOnlyList<string> TextKeys { get; }

    public IEnumerable<SupportReason> Judge(SupportJudgeContext context);
}

/// <summary>
/// 判定表模块在 P2 发出的静态警告（可选：配置值不判不支持、只告警）。只读 <see cref="ISupportRules.TypedKeys"/> / <see cref="ISupportRules.TextKeys"/> 中已列出的键；
/// 警告码须登记在 <see cref="Warnings.WarningRegistry"/> 且允许阶段 20 发出。不论判定结果如何都求值（警告在"不支持"结束时不写出）。
/// </summary>
public interface ISupportWarnings
{
    public IEnumerable<(Warnings.WarningCode Code, Messages.MessageText Message)> Warnings(SupportJudgeContext context);
}

public static class SupportRuleModules
{
    public const string Slicing = "SLC";
    public const string Walls = "WAL";
    public const string Infill = "FIL";
    public const string ToolChange = "TC";
    public const string Gcode = "GC";
    public const string Macro = "MACRO";

    /// <summary>P2 构造时必须全部登记的模块（缺一即构造失败）。TC、GC、MACRO 也在内（上机前阻断）。</summary>
    public static IReadOnlyList<string> Required { get; } = [Slicing, Walls, Infill, ToolChange, Gcode, Macro];

    /// <summary>
    /// 正式模块表（按登记顺序：切片、墙、填充、换刀与塔、G-code、宏）。同一个键可能被几个模块各报一条（如 print_sequence
    /// 由 SLC、GC、TC 各自的表判定）：原因按模块各自的条款给出、不去重，support 段因此可以出现同键多条。
    /// </summary>
    public static IReadOnlyList<ISupportRules> M4 { get; } =
    [
        new SlicingSupportRules(), new WallSupportRules(), new InfillSupportRules(),
        new SlicerNet.Core.ToolChange.ToolChangeSupportRules(), new SlicerNet.Core.GCode.GcodeSupportRules(), new SlicerNet.Core.Macro.MacroSupportRules(),
    ];
}

/// <summary>判定表中一行"键取值"规则（数据）。</summary>
/// <param name="Key">键名。</param>
/// <param name="Code">原因码。</param>
/// <param name="Accepted">明确支持的取值（文本相同，或同为数值 / 百分比且数值相等）。</param>
/// <param name="AcceptDefault">另外接受 U1 默认链生效值（<see cref="U1DefaultChain"/>，文本逐字相同）。</param>
/// <param name="Clause">规格条款。</param>
internal readonly record struct TextRule(string Key, string Row, string[] Accepted, bool AcceptDefault, string Clause)
{
    /// <summary>原因码（<see cref="Row"/> 点号之前的部分）。</summary>
    public string Code => Row.Split('.')[0];
}

/// <summary>判定表的共用求值。</summary>
internal static class SupportRuleEval
{
    /// <summary>导入器"不确定"类依据的前缀（未登记条目、无法判定的模型元素 / 属性 / 文本、风格 A 设置）。</summary>
    private static readonly string[] UncertainEvidence =
        ["entry-unknown:", "model-settings:", "model-element:", "model-attribute:", "vertex-attribute:", "vertex-content:", "model-text:"];

    /// <summary>
    /// 模型特征原因的依据后缀：先取以 <paramref name="tags"/> 之一开头的第一条依据，写" (evidence: …)"；
    /// 没有时说明标志因导入器"不确定"而为真，取第一条不确定类依据，写" (uncertain; evidence: …)"；都没有时为空串。
    /// </summary>
    internal static string EvidenceOf(SupportInputs inputs, params string[] tags)
    {
        foreach (string e in inputs.FeatureEvidence)
        {
            foreach (string t in tags)
            {
                if (e.StartsWith(t, StringComparison.Ordinal))
                {
                    return " (evidence: " + e + ")";
                }
            }
        }

        foreach (string e in inputs.FeatureEvidence)
        {
            foreach (string t in UncertainEvidence)
            {
                if (e.StartsWith(t, StringComparison.Ordinal))
                {
                    return " (uncertain; evidence: " + e + ")";
                }
            }
        }

        return string.Empty;
    }

    public const string MissingValue = KeyMissing.MissingValue;

    public static SupportReason Reason(string category, string key, string value, string row, params Messages.MessageArg[] args) =>
        SupportReason.Of(category, key, value, row, args);

    public static SupportReason Config(string key, string value, string row, params Messages.MessageArg[] args) =>
        SupportReason.Of("config", key, value, row, args);

    public static SupportReason Model(string feature, string row, params Messages.MessageArg[] args) =>
        SupportReason.Of("model", feature, "present", row, args);

    /// <summary>
    /// 判定行的 subject 键缺省：约定表给出取值（约定值或 (absent)）⇒ 本行不命中（约定值都是"不启用"的取值）；
    /// 否则记本行原因码，值 <see cref="MissingValue"/>。P2 的 <c>KEY_MISSING_NO_CONVENTION</c> 只补不是任何判定行 subject 的键。
    /// </summary>
    public static void MissingSubject(string key, string row, List<SupportReason> reasons, params Messages.MessageArg[] args)
    {
        ArgumentNullException.ThrowIfNull(reasons);
        if (U1DefaultChain.Contains(key) || !KeyConventions.TryGet(key, out _))
        {
            reasons.Add(Config(key, MissingValue, row, args)); // 本行的 message_en，值为 (missing)
        }
    }

    /// <summary>
    /// 一行文本规则。键缺失（没有任何层给出）时按 <see cref="MissingSubject"/>：默认链键或无约定键 ⇒ 本行不支持；约定表有取值 ⇒ 不命中。
    /// </summary>
    public static void Judge(ConfigView view, in TextRule rule, List<SupportReason> reasons)
    {
        ConfigRead<string> read = view.GetText(rule.Key);
        if (!read.IsOk)
        {
            MissingSubject(rule.Key, rule.Row, reasons);
            return;
        }

        if (!Accepts(rule, read.Value))
        {
            reasons.Add(Config(rule.Key, read.Value, rule.Row));
        }
    }

    public static bool Accepts(in TextRule rule, string text)
    {
        foreach (string a in rule.Accepted)
        {
            if (ValueEquals(rule.Key, text, a))
            {
                return true;
            }
        }

        return rule.AcceptDefault && U1DefaultChain.TryGet(rule.Key, out string? d) && ValueEquals(rule.Key, text, d);
    }

    /// <summary>文本相同；或同为数值（同为百分比或同不为百分比）且数值相等（"0" 与 "0.0"）。空串与 <c>""</c> 视为相同。</summary>
    public static bool ValueEquals(string text, string accepted)
    {
        if (string.Equals(text, accepted, StringComparison.Ordinal))
        {
            return true;
        }

        if (accepted.Length == 0)
        {
            return IsEmptyText(text);
        }

        bool tp = text.EndsWith('%');
        bool ap = accepted.EndsWith('%');
        if (tp != ap)
        {
            return false;
        }

        ReadOnlySpan<char> t = tp ? text.AsSpan(0, text.Length - 1) : text;
        ReadOnlySpan<char> a = ap ? accepted.AsSpan(0, accepted.Length - 1) : accepted;
        return ConfigNumber.TryParseDouble(t, out double x) && ConfigNumber.TryParseDouble(a, out double y) && x == y;
    }

    /// <summary>同 <see cref="ValueEquals(string, string)"/>；<paramref name="key"/> 为 percent 类型时 <c>%</c> 可省，"15" 与 "15%" 相等。</summary>
    public static bool ValueEquals(string key, string text, string accepted)
    {
        if (PercentReadsAsNumber(key) && (text.EndsWith('%') || accepted.EndsWith('%')))
        {
            return ValueEquals(text.EndsWith('%') ? text[..^1] : text, accepted.EndsWith('%') ? accepted[..^1] : accepted);
        }

        if (KeyRegistry.Find(key) is { Type: ConfigValueType.Percent } && text.EndsWith('%') != accepted.EndsWith('%'))
        {
            return ValueEquals(text.EndsWith('%') ? text : text + "%", accepted.EndsWith('%') ? accepted : accepted + "%");
        }

        return ValueEquals(text, accepted);
    }

    public static bool IsEmptyText(string text) => text.Length == 0 || string.Equals(text, "\"\"", StringComparison.Ordinal);

    /// <summary>向量值文本的元素（以 <c>,</c> 或 <c>;</c> 分隔，去掉两侧引号）。</summary>
    public static string[] Elements(string text)
    {
        string[] parts = text.Split([',', ';']);
        for (int i = 0; i < parts.Length; i++)
        {
            string p = parts[i];
            parts[i] = p.Length >= 2 && p[0] == '"' && p[^1] == '"' ? p[1..^1] : p;
        }

        return parts;
    }

    /// <summary>头 <paramref name="head"/> 的元素：1 元向量对所有头生效；元素不足时为 null（不确定）。</summary>
    public static string? ElementForHead(string[] elements, int head) =>
        elements.Length == 1 ? elements[0] : head < elements.Length ? elements[head] : null;

    /// <summary>
    /// 键 <paramref name="key"/> 尾随的 <c>%</c> 能否照原版不读、按数取值：与读值层同一口径（<see cref="ConfigTypes.ReadType"/>），只有按 float 解析的键才是。
    /// 附录 A 的量纲与各读者的确认量纲（<see cref="ConfirmedDimensionRows"/>）都须按 float 读：任一读者按整数读（如 <c>initial_layer_fan_speed</c>），带 % 即判不合法，各路径读法一致。
    /// </summary>
    public static bool PercentReadsAsNumber(string key) =>
        KeyRegistry.Find(key) is { } d && ConfigTypes.ReadType(d, d.Dimension) == ConfigValueType.FloatNumber
        && !NonFloatConfirmedKeys.Contains(key);

    /// <summary>
    /// 整数键 <paramref name="key"/> 尾随的 <c>%</c> 能否照原版不读、按整数取值：原版 <c>coInt(s)</c> 以 istringstream 读数，<c>30%</c> 读作 30〔Lix Config.hpp〕。
    /// 只收附录 A 与全部确认量纲都按整数读的键；耗材号、头号、耗材顺序类键（名中含 <c>filament</c>、<c>extruder</c>、<c>nozzle_map</c>、<c>print_sequence</c>、<c>printhead</c>）不收：
    /// 放开会使 3MF 物体 / 零件设置等按原文自读之处读出的耗材不一，可能打错材料，保留判不合法（比原版严）。
    /// </summary>
    public static bool IntPercentReadsAsNumber(string key) => IntPercentKeys.Contains(key);

    private static readonly HashSet<string> IntPercentKeys = BuildIntPercentKeys();

    private static HashSet<string> BuildIntPercentKeys()
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (KeyDefinition d in KeyRegistry.All)
        {
            string k = d.Name;
            if (ConfigTypes.ReadType(d, d.Dimension) != ConfigValueType.IntNumber || k.Contains("filament", StringComparison.Ordinal)
                || k.Contains("extruder", StringComparison.Ordinal) || k.Contains("nozzle_map", StringComparison.Ordinal)
                || k.Contains("print_sequence", StringComparison.Ordinal) || k.Contains("printhead", StringComparison.Ordinal))
            {
                continue;
            }

            set.Add(k);
        }

        foreach (ConfirmedDimensionRow row in ConfirmedDimensionRows.All)
        {
            if (set.Contains(row.Key) && KeyRegistry.Find(row.Key) is { } d && ConfigTypes.ReadType(d, row.Dimension) != ConfigValueType.IntNumber)
            {
                set.Remove(row.Key);
            }
        }

        return set;
    }

    /// <summary>有确认量纲行不按 float 读的键（见 <see cref="PercentReadsAsNumber"/>）。</summary>
    private static readonly HashSet<string> NonFloatConfirmedKeys = BuildNonFloatConfirmedKeys();

    private static HashSet<string> BuildNonFloatConfirmedKeys()
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (ConfirmedDimensionRow row in ConfirmedDimensionRows.All)
        {
            if (KeyRegistry.Find(row.Key) is { } d && ConfigTypes.ReadType(d, row.Dimension) != ConfigValueType.FloatNumber)
            {
                set.Add(row.Key);
            }
        }

        return set;
    }

    /// <summary>
    /// 普通数值键的数值：可解析且不带 %，或带 % 而 <see cref="PercentReadsAsNumber"/>（% 不读）；否则 false。
    /// 按原文自读数值的判定与读者用它，与读值层对同一文本的读法一致。
    /// </summary>
    public static bool TryPlainNumber(string key, string text, out double value) =>
        TryNumber(text, out value, out bool percent) && (!percent || PercentReadsAsNumber(key));

    /// <summary>数值文本（可带 %）；不能解析时 false。</summary>
    public static bool TryNumber(string text, out double value, out bool percent)
    {
        percent = text.EndsWith('%');
        ReadOnlySpan<char> t = percent ? text.AsSpan(0, text.Length - 1) : text;
        return ConfigNumber.TryParseDouble(t, out value) && double.IsFinite(value);
    }

    /// <summary>
    /// nm = HalfUp(baseNm × exact(percent) / 100)（精确有理运算，一次取整；<see cref="LengthConversion.ScalePercentNm"/>，Int128 定宽，不用 BigInteger）。
    /// 结果越界（|·| ≥ 2^63 nm）时 null（调用方按"不确定 → 不支持"处理）。
    /// </summary>
    public static long? PercentOfNm(long baseNm, double percent)
    {
        ConversionResult c = LengthConversion.ScalePercentNm(baseNm, percent);
        return c.IsOk ? c.Value : null;
    }
}

/// <summary>配置键与模型特征行，以及 `High Flow` 判为不支持。行序即判定表的行序。</summary>
internal sealed class SlicingSupportRules : ISupportRules
{
    private const string Slc = "S-SLC-001 3.9";

    private static readonly TextRule[] KeyRows =
    [
        // extruder_layer_height_exact 不判：= 1 时照原版由切片入口的规划严格保留各头层高〔Lix Slicing.cpp plan_extruder_layer_heights exact〕。
        // extruder_layer_height_planned 不判：原版切片前自动置位〔Lix Slicing.cpp apply_extruder_layer_height_plan〕，
        // 本实现在 P1 照原版置位并据此调匀物体层高，不判、不写出。
        new("filament_map_mode", "FILAMENT_MAP_AUTO", ["Manual"], false, Slc),
    ];

    // KeyRows 的行按键名取，增删行时不错位（曾因下标错位越界）。
    private static readonly TextRule FilamentMapModeRow = Array.Find(KeyRows, row => row.Key == "filament_map_mode");

    private static readonly TextRule SequentialRow = new("print_sequence", "PRINT_SEQUENCE_BY_OBJECT.slc", ["by layer"], false, Slc);

    private static readonly TextRule[] LaterKeyRows =
    [
        // hole_to_polyhole 照原版在 P4 之后转多边形孔（Polyholes）。
        // 筏照原版实现，未实现的组合由 P2 的筏规划判 RAFT（SupportAndPreSliceStage.PlanRafts）。
        // print_sequence 不在本表：只有一个可打印实例时照原版按逐层处理，见 Judge 中的 SequentialRow。
        // spiral_mode 照原版放开：原版拒切的组合由 JudgeSpiral 判 SPIRAL_MODE_REFUSED。

        // 开支撑的作业由 OrganicSupportRules 的 R1 行与 P6s 生成处理；支撑实现门槛的三条判据保留为特征 support_active（SupportActiveRows）。
        // 裙边、逐物体裙边与防风墙照原版实现。

        // 物体 brim：brim_type 白名单 {no_brim, auto_brim, outer_only, inner_only, outer_and_inner, brim_ears, painted}（内孔、内外、耳朵、手绘耳朵照原版实现），
        // 其余取值判不支持；brim_use_efc_outline 照原版实现，接受 0、1，读不出仍判不支持。
        // 读不出或缺失（默认链有这三个键）判不支持（fail-closed）。no_brim、outer_only 在附录 A 编目之前仍由配置层判 W-CFG-UNPARSED，本行不放宽它们。
        new("brim_type", "BRIM_TYPE.brim_type", ["no_brim", "auto_brim", "outer_only", "inner_only", "outer_and_inner", "brim_ears", "painted"], false, Slc + " 0.4w; S-BRIM-001 2"),
        // combine_brims = 1 照原版实现（合并 brim）。
        new("brim_use_efc_outline", "BRIM_TYPE.brim_use_efc_outline", ["0", "1"], false, Slc + " 0.4w; S-BRIM-001 2, 3.2.10"),
    ];

    /// <summary>
    /// 特征 <c>support_active</c> 的三条按键判据（<c>enable_support</c> = 0、<c>enforce_support_layers</c> = 0、<c>raft_layers</c> = 0 才不生效；
    /// 不可解析或缺失按生效，fail-closed）。回退前路径冲突预检逐区域用 <see cref="SupportRuleEval.Accepts"/> 求值，不另写一份。
    /// </summary>
    internal static IReadOnlyList<TextRule> SupportThresholdRows { get; } =
    [
        new("enable_support", "SUPPORT.enable_support", ["0"], false, Slc + ", Q-0317"),
        new("enforce_support_layers", "SUPPORT.enforce_support_layers", ["0"], false, Slc + ", Q-0317"),
        new("raft_layers", "SUPPORT.raft_layers", ["0"], false, Slc + " 0.4q, Q-0317"),
    ];

    public string ModuleId => SupportRuleModules.Slicing;

    /// <summary>
    /// <c>filament_map_mode</c>：<c>Manual</c> 照旧接受。自动模式（<c>Auto For Flush</c> 等）在 U1 上每个喷头装一卷料、
    /// 生效映射对本盘所用耗材（U_all）为一一对应（耗材 i → 喷头 i）且所用耗材号都小于喷头数时接受：非 BBL 多头机的自动分组取耗材 i → 喷头 i〔Lix ToolOrdering.cpp 分组〕。
    /// 自动模式由 P1 把生效映射改写为 1…喷头数（耗材多于喷头时多出的取主喷头，本盘用到时改派空头，D-CFG-003 0.4 第 8 节）；盘上用到号不小于喷头数的耗材照原版接受
    /// （原版写 T4+，固件按开打映射表换到物理头；负责人 12-15 决定对齐原版），同头由 FILAMENT_MAP_SAME_HEAD 判；映射读不出或不覆盖所用耗材时仍判 FILAMENT_MAP_AUTO。
    /// </summary>
    private static void JudgeFilamentMapMode(ConfigView view, IReadOnlyList<int> usedAll, List<SupportReason> r)
    {
        ConfigRead<string> mode = view.GetText("filament_map_mode");
        if (!mode.IsOk)
        {
            SupportRuleEval.Judge(view, FilamentMapModeRow, r);
            return;
        }

        // Nozzle Manual：原版在无喷嘴簇的机型上拒（"Nozzle Manual mode not supported"，CLI_INVALID_PARAMS 退出 254〔Lix Snapmaker_Orca.cpp〕），
        // 喷嘴簇下要逐喷嘴映射且缺图即拒，本引擎未实现，一律判。Default 与其他原版不认的取值读入时已照原版替换为 Auto For Flush，按自动模式判。
        if (SupportRuleEval.Accepts(FilamentMapModeRow, mode.Value) || (AutoMapIsIdentity(view, usedAll) && mode.Value.Trim() != "Nozzle Manual"))
        {
            return;
        }

        r.Add(SupportRuleEval.Config("filament_map_mode", mode.Value, "FILAMENT_MAP_AUTO"));
    }

    /// <summary>
    /// 生效 <c>filament_map</c> 的前 min(N, 喷头数) 个元素为 1, 2, …（喷头数取 <c>nozzle_diameter</c> 元素数），且 <paramref name="usedAll"/>（U_all，0 起）
    /// 的每个耗材号都在映射之内。耗材多于喷头时多出的元素（P1 写为主喷头或改派的空头）照原版接受（D-CFG-003 0.4 第 8 节），所用耗材是否同头由 FILAMENT_MAP_SAME_HEAD 判。
    /// </summary>
    internal static bool AutoMapIsIdentity(ConfigView view, IReadOnlyList<int> usedAll)
    {
        ArgumentNullException.ThrowIfNull(usedAll);
        ConfigRead<string> map = view.GetText("filament_map");
        ConfigRead<string> nozzles = view.GetText("nozzle_diameter");
        if (!map.IsOk || !nozzles.IsOk)
        {
            return false;
        }

        string[] parts = map.Value.Split(',', StringSplitOptions.TrimEntries);
        int heads = nozzles.Value.Split(',').Length;
        if (parts.Length == 0)
        {
            return false;
        }

        for (int i = 0; i < parts.Length && i < heads; i++)
        {
            if (parts[i] != (i + 1).ToString(CultureInfo.InvariantCulture))
            {
                return false;
            }
        }

        foreach (int f in usedAll)
        {
            if (f < 0 || f >= parts.Length)
            {
                return false;
            }
        }

        return true;
    }

    public IReadOnlyList<string> TypedKeys { get; } =
    [
        "slice_closing_radius", "elefant_foot_compensation_layers",
        DitherStep.StepKey,
    ];

    public IReadOnlyList<string> TextKeys { get; } =
    [
        "adaptive_layer_height", "extruder_layer_height", "extruder_layer_height_exact",
        .. DitherStep.SwitchKeys,
        "filament_map_mode", "filament_map", "nozzle_diameter", "change_extrusion_role_gcode", "time_lapse_gcode", "timelapse_type", "farthest_point_timelapse", "printer_structure",
        "raft_layers", "print_sequence", "spiral_mode", "enable_support", "enforce_support_layers", "brim_type", "brim_width", "brim_object_gap", "brim_ears_detection_length", "brim_ears_max_angle", "brim_ears_outer_only", "combine_brims", "brim_use_efc_outline", "nozzle_volume_type", "default_nozzle_volume_type", "filament_volume_map",
        "xy_contour_compensation", "xy_hole_compensation",
        .. (Support.SupportStage.OrganicLive ? OrganicSupportRules.Keys : Array.Empty<string>()),
    ];

    public IEnumerable<SupportReason> Judge(SupportJudgeContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        ConfigView view = context.View;
        SupportInputs inputs = context.Inputs;
        var r = new List<SupportReason>();

        // 物体层高照原版：只在仍不支持的组合中由 P2 动态判 LAYER_HEIGHT_PER_OBJECT（SupportAndPreSliceStage）。

        // 层高曲线照原版：坏行与坏曲线照原版丢弃，该物体按无曲线切。

        // adaptive_layer_height：原版切片不读（自适应曲线只在界面里求出、存入层高曲线），照读不用。
        JudgeExtruderLayerHeight(view, r);

        // slice_closing_radius：任意合法值（各零件不同属"逐零件设置不同"，见下）。
        ConfigRead<long> closing = view.GetLengthNm("slice_closing_radius");
        if (!closing.IsOk)
        {
            // 负值照原版使用；只剩读不出（原版同样加载失败）。
            r.Add(SupportRuleEval.Config("slice_closing_radius", closing.Status.ToString(), "SLICE_CLOSING_RADIUS"));
        }

        if (inputs.HasInstanceWithoutPrintablePart)
        {
            r.Add(SupportRuleEval.Model("instance_without_printable_part", "NO_PRINTABLE_PART"));
        }

        if (inputs.HasObjectWithOnlyNegativeVolumes)
        {
            r.Add(SupportRuleEval.Model("negative_volume_only", "NEGATIVE_VOLUME_ONLY"));
        }

        JudgeFilamentMapMode(view, inputs.UsedFilamentsAll, r);
        // 写出器不调用的插入点已无判定行（最远点延时摄影、暂停、模板条目、角色变化都照原版写出）。

        // 逐零件设置不同（按生效值，extruder 除外；层高见上）。
        foreach (string key in inputs.KeysDifferingAcrossParts)
        {
            if (key is "extruder" or "layer_height" or "initial_layer_print_height")
            {
                continue;
            }

            if (!SlicerNet.Core.Config.KeyRegistry.IsKnown(key))
            {
                // 键表不认识的零件 / 物体元数据键（如 source_layer_height_profile）：原版交给 config.set_deserialize，不认识的键不起作用〔Lix bbs_3mf.cpp〕，
                // 同全局层未知键只告警。
                continue;
            }

            r.Add(SupportRuleEval.Config(key, "differs", "PER_PART_SETTINGS"));
        }

        // 修饰体与高度范围由正式切片支持。修饰体 / 高度范围 + 独立层高由 P3 规划判。

        // 高度范围照原版放开：原版不读 PrusaSlicer 格式条目，未列的元素 / 属性 / 文本跳过〔Lix bbs_3mf.cpp〕，读出的范围照用。

        // 多色涂色照原版分割，支撑、接缝、绒毛涂色照原版接入；混色虚拟耗材由 MIX_UNSUPPORTED_INTERIM 判；
        // 涂色 + 独立层高由 P3 规划判 E-SLC-UNSUPPORTED-PAINT（涂色 + 组合、涂色 + 互锁梁照原版放开）。

        // 支撑生效时阻断 / 增强体由 P6s 切片并参与悬垂检测；不开支撑时照原版不起作用（增强体 W-SUP-001），都不作为可打印零件打出。

        // 原版不认得的零件类型照原版按普通零件（Expander.KindOfSubtype），不产生 PartKind.Unknown。

        // 象脚：N ≥ 1 支持（N 缺失按 1）。
        ConfigRead<int> efl = view.GetInt("elefant_foot_compensation_layers");
        if (efl.Status == ReadStatus.Missing)
        {
            SupportRuleEval.MissingSubject("elefant_foot_compensation_layers", "ELEPHANT_FOOT_LAYERS", r);
        }
        else if (!efl.IsOk || efl.Value < 1)
        {
            // N > 1 照原版线性递减支持。读不出或小于 1 一律回退，不论补偿量（照原版：该键 min 1，原版命令行配置校验拒切〔Snapmaker Orca 2.4.1 PrintConfig.cpp、Snapmaker_Orca.cpp〕）。
            r.Add(SupportRuleEval.Config("elefant_foot_compensation_layers", efl.IsOk ? efl.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) : efl.Status.ToString(), "ELEPHANT_FOOT_LAYERS"));
        }

        // 象脚层的实心填充密度 elefant_foot_layers_density 照原版由 P6 施加〔Lix Fill/Fill.cpp〕。

        // XY 补偿：P4 照原版施加；外扩越界见 OutlineGrowthRule（P2，R2）。

        foreach (TextRule row in LaterKeyRows)
        {
            SupportRuleEval.Judge(view, row, r);
        }

        if (SequentialPrint.Applies(view, inputs))
        {
            SequentialPrint.JudgeScope(view, inputs, r); // 逐件写出不覆盖的情形仍回退
        }
        else if (!SequentialPrint.ActsAsByLayer(view, inputs))
        {
            SupportRuleEval.Judge(view, SequentialRow, r);
        }

        JudgeSpiral(view, context.Inputs, r);

        // 物体 brim 的取值检查：出 brim 时 PB 要读的长度键读不出或为负，判不支持（带键名），不留到 PB 以内部错误结束。
        // brim_width 除 auto_brim 外都使用；耳朵另读 brim_ears_detection_length（≥ 0）、brim_ears_max_angle（0..180）与 brim_ears_outer_only；
        // 手绘耳朵读 brim_width（孔内）、brim_object_gap 与 brim_ears_outer_only〔Lix Brim.cpp〕。
        ConfigRead<string> brimType = view.GetText("brim_type");
        if (brimType.IsOk && brimType.Value is "auto_brim" or "outer_only" or "inner_only" or "outer_and_inner" or "brim_ears" or "painted")
        {
            string[] brimLengthKeys = brimType.Value == "auto_brim" ? ["brim_object_gap"]
                : brimType.Value == "brim_ears" ? ["brim_object_gap", "brim_width", "brim_ears_detection_length", "brim_ears_max_angle"]
                : ["brim_object_gap", "brim_width"];
            foreach (string key in brimLengthKeys)
            {
                ConfigRead<string> v = view.GetText(key);
                // 带 % 照原版按数读；为负原版 CLI 越界校验同样拒收（min 0〔Lix PrintConfig.cpp〕），保留。
                if (!v.IsOk || !SupportRuleEval.TryNumber(v.Value, out double x, out _) || x < 0 || (key == "brim_ears_max_angle" && x > 180))
                {
                    r.Add(SupportRuleEval.Config(key, v.IsOk ? v.Value : SupportRuleEval.MissingValue, "BRIM_TYPE." + key));
                }
            }

            if (brimType.Value is "brim_ears" or "painted")
            {
                ConfigRead<string> v = view.GetText("brim_ears_outer_only");
                if (!v.IsOk || v.Value.Trim() is not ("0" or "1"))
                {
                    r.Add(SupportRuleEval.Config("brim_ears_outer_only", v.IsOk ? v.Value : SupportRuleEval.MissingValue, "BRIM_TYPE.brim_ears_outer_only"));
                }
            }
        }

        JudgeNozzleVolumeType(view, context.UsedHeads, r);

        // 有机树放开前的 R1 行：只在有机树生成可达时求值（读集不变）。
        if (Support.SupportStage.OrganicLive)
        {
            OrganicSupportRules.Judge(view, inputs, r);
        }

        return r;
    }

    /// <summary>
    /// 物体有自定义分层：工程带高度范围或层高曲线〔Lix Model.hpp has_custom_layering；SupportParameters.hpp 缺省树样式据此改为 hybrid〕。
    /// 按整盘判（支撑设置按全局视图，不支持逐物体覆盖支撑键）；逐物体层高不算（原版不算）。P2 的样式解析与 P6s 的支撑参数用同一结果。
    /// </summary>
    internal static bool HasCustomLayering(SupportInputs inputs) => inputs.HasLayerHeightProfile || inputs.HasLayerConfigRanges;

    /// <summary>样式解析为有机树（读不出即否，fail-closed）：内部自查开关下 P2 放行 <c>enable_support</c> 的条件。"物体有自定义分层"见 <see cref="HasCustomLayering"/>。</summary>
    internal static bool ResolvesOrganic(ConfigView view, SupportInputs inputs) => ResolvedStyle(view, inputs) == Support.SupportStyle.Organic;

    /// <summary>普通支撑由本引擎生成：<c>support_type</c> = <c>normal(auto)</c> 或 <c>normal(manual)</c> 且样式解析为 grid 或 snug。其他样式不在此列。</summary>
    internal static bool ResolvesGrid(ConfigView view, SupportInputs inputs) =>
        view.GetText("support_type") is { IsOk: true } t && t.Value.Trim() is "normal(auto)" or "normal(manual)"
        && ResolvedStyle(view, inputs) is Support.SupportStyle.Grid or Support.SupportStyle.Snug;

    /// <summary>
    /// 经典树由本引擎生成：样式解析为 tree_slim、tree_strong 或 tree_hybrid（含 default 在自定义分层或零顶距带界面时解析出的 hybrid）。
    /// 层高方式由 <c>SupportConfig.BuildClassic</c> 定：同步、开塔的网格对齐由本引擎生成；无塔的自由层高与"细分位置 + 多耗材"由它判 R1，P2 经设置先行一次（DryRun）给出。
    /// 读不出即否。
    /// </summary>
    internal static bool ResolvesClassic(ConfigView view, SupportInputs inputs) =>
        ResolvedStyle(view, inputs) is Support.SupportStyle.TreeSlim or Support.SupportStyle.TreeStrong or Support.SupportStyle.Hybrid;

    /// <summary>有机树只筏：样式解析为有机树且为树形类型的只筏（<see cref="Support.SupportConfig.TreeRaftOnly"/>）；走普通支撑生成器的只筏路径。读不出即否。</summary>
    internal static bool OrganicRaftOnly(ConfigView view, SupportInputs inputs) => ResolvesOrganic(view, inputs) && Support.SupportConfig.TreeRaftOnly(view);

    /// <summary>本引擎生成支撑的样式（有机树、经典树或普通 grid / snug，<see cref="ResolvesOrganic"/> / <see cref="ResolvesClassic"/> / <see cref="ResolvesGrid"/>）。</summary>
    internal static bool ResolvesGenerated(ConfigView view, SupportInputs inputs) => ResolvesOrganic(view, inputs) || ResolvesClassic(view, inputs) || ResolvesGrid(view, inputs);

    private static Support.SupportStyle? ResolvedStyle(ConfigView view, SupportInputs inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        bool customLayering = HasCustomLayering(inputs);

        ConfigRead<string> type = view.GetText("support_type"), style = view.GetText("support_style"), top = view.GetText("support_top_z_distance"), layers = view.GetText("support_interface_top_layers");
        if (!type.IsOk || !style.IsOk || !top.IsOk || !layers.IsOk
            || !SupportRuleEval.TryNumber(top.Value, out double topMm, out _) // 带 % 照原版按数读
            || !int.TryParse(layers.Value, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out int n))
        {
            return null;
        }

        long topNm = ConfigMm.Nm(top.Value.Trim(), "support_top_z_distance") ?? -1;
        _ = topMm;
        return topNm >= 0 ? Support.SupportParameters.ResolveStyle(type.Value, style.Value, topNm, n, customLayering) : null;
    }

    /// <summary>
    /// 特征 <c>support_active</c> 在本视图上的求值：门槛三行（<see cref="SupportThresholdRows"/>）任一不接受或读不出、有类型未知的零件（可能是增强零件，fail-closed）。
    /// 支撑涂色与增强零件本身都不使支撑生效：原版 `has_support()` 只看 `enable_support` 与 `enforce_support_layers`〔Lix Print.hpp〕。与 P2 门槛及回退前路径冲突预检同一口径，只会多判。
    /// </summary>
    internal static bool SupportActive(ConfigView view, SupportInputs inputs)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(inputs);
        if (inputs.HasUnknownPartTypes)
        {
            return true;
        }

        foreach (TextRule row in SupportThresholdRows)
        {
            ConfigRead<string> read = view.GetText(row.Key);
            if (!read.IsOk || !SupportRuleEval.Accepts(row, read.Value))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 多头独立层高的放行开关：`extruder_layer_height*` 的放开与"启用即判不支持"由这一处控制。关闭时 `extruder_layer_height` 非零即判不支持（退出码 3）；
    /// P2 的错误照常判定，与不支持同时成立时退出码取 5。
    /// </summary>
    internal static readonly bool MultiHeadIndependentLayerHeightsReleased = true;

    /// <summary>
    /// `extruder_layer_height` 的每个元素都为数值 0（默认链 0,0,0,0）；任一非零即不支持（放行开关关闭时）。
    /// 整键或任一元素为 nil、或不可解析时，P2 只报 `E-CFG-PARSE`（退出码 5），本表不另记原因。
    /// </summary>
    /// <summary>
    /// 螺旋花瓶的原版拒切（SPIRAL_MODE_REFUSED，R1）〔Lix Print.cpp、PrintConfig.cpp CLI 校验〕：
    /// 实例多于一个且不按对象打印（按对象打印照原版放行，逐件写出时每个实例各自判花瓶层）；物体多耗材或多区域墙不兼容；头独立层高；开支撑或强制支撑层。
    /// 墙圈数、顶层数、稀疏密度已由 P1 归一（normalize_fdm），不在此判。
    /// </summary>
    private static void JudgeSpiral(ConfigView view, SupportInputs inputs, List<SupportReason> r)
    {
        ConfigRead<string> sm = view.GetText("spiral_mode");
        if (!sm.IsOk || sm.Value.Trim() is not ("1" or "true"))
        {
            return;
        }

        // 各情形用原版的那一句（变体 .by_object / .multi_material / .per_extruder / .support）。
        ConfigRead<string> seq = view.GetText(SequentialPrint.Key);
        bool byObject = seq.IsOk && seq.Value.Trim().Trim('"') is "by object" or "1";
        if (inputs.InstanceCount > 1 && !byObject)
        {
            r.Add(SupportRuleEval.Config("spiral_mode", sm.Value, "SPIRAL_MODE_REFUSED.by_object"));
        }

        if (inputs.SpiralMultiMaterial.Count > 0)
        {
            // 原版报第一个物体即返回，句中不带物体名：只报一条。
            r.Add(SupportRuleEval.Config("spiral_mode", sm.Value, "SPIRAL_MODE_REFUSED.multi_material"));
        }

        // 头独立层高（.per_extruder）在 P2 网格规划之后按物体有没有合层区域判（SupportAndPreSliceStage.JudgeCombinedRegions）。

        ConfigRead<string> sup = view.GetText("enable_support");
        ConfigRead<string> enf = view.GetText("enforce_support_layers");
        // 原版 CLI 校验：L("Invalid value when spiral vase mode is enabled: ") 接该键的取值〔Lix PrintConfig.cpp〕。
        if (sup.IsOk && sup.Value.Trim() is "1" or "true")
        {
            r.Add(SupportRuleEval.Config("enable_support", sup.Value.Trim(), "SPIRAL_MODE_REFUSED.support"));
        }
        else if (enf.IsOk && SupportRuleEval.TryNumber(enf.Value, out double n, out _) && n > 0)
        {
            r.Add(SupportRuleEval.Config("enforce_support_layers", enf.Value.Trim(), "SPIRAL_MODE_REFUSED.support"));
        }
    }

    private static void JudgeExtruderLayerHeight(ConfigView view, List<SupportReason> r)
    {
        if (MultiHeadIndependentLayerHeightsReleased)
        {
            return;
        }

        const string key = "extruder_layer_height";
        ConfigRead<string> read = view.GetText(key);
        if (!read.IsOk)
        {
            r.Add(SupportRuleEval.Config(key, SupportRuleEval.MissingValue, "EXTRUDER_LAYER_HEIGHT"));
            return;
        }

        for (int h = 0; h < view.HeadCount; h++)
        {
            if (view.GetLengthNm(key, h).Status is ReadStatus.Unparsed or ReadStatus.Nil)
            {
                return; // E-CFG-PARSE 由 P2 的多头读取给出（MultiHeadInputReader.Read 入口）
            }
        }

        foreach (string e in SupportRuleEval.Elements(read.Value))
        {
            if (!SupportRuleEval.TryNumber(e, out double v, out bool pct) || pct || v != 0)
            {
                r.Add(SupportRuleEval.Config(key, read.Value, "EXTRUDER_LAYER_HEIGHT"));
                return;
            }
        }
    }

    /// <summary>
    /// 所用喷头的 `nozzle_volume_type` 只接受 `Standard` 与 `High Flow`；`default_nozzle_volume_type` 照原版不判
    /// （只在工程没写 `nozzle_volume_type` 时代用，代用出的类型由配置展开判〔Lix PresetBundle.cpp〕）；
    /// 其余取值、缺失或元素对不上头号不支持（NOZZLE_VOLUME_TYPE，不确定即不支持）。
    /// </summary>
    private static void JudgeNozzleVolumeType(ConfigView view, IReadOnlyList<int> heads, List<SupportReason> r)
    {
        foreach (string key in (string[])["nozzle_volume_type"])
        {
            ConfigRead<string> read = view.GetText(key);
            if (!read.IsOk)
            {
                r.Add(SupportRuleEval.Config(key, SupportRuleEval.MissingValue, "NOZZLE_VOLUME_TYPE." + key, ("index", null)));
                continue;
            }

            string[] elements = SupportRuleEval.Elements(read.Value);
            foreach (int head in heads)
            {
                string? e = SupportRuleEval.ElementForHead(elements, head);
                // 原版六个取值中只拒 Hybrid（原版此值崩溃，exit 139）；TPU / E3D / Extra High Flow 照原版读 Standard 列。
                if (e is not ("Standard" or "High Flow" or "TPU High Flow" or "E3D High Flow" or "Extra High Flow"))
                {
                    r.Add(SupportRuleEval.Config(key, read.Value, "NOZZLE_VOLUME_TYPE." + key, ("index", (head + 1).ToString(CultureInfo.InvariantCulture))));

                    break;
                }
            }
        }
    }

    private static string Nm(long nm) => nm.ToString(System.Globalization.CultureInfo.InvariantCulture) + " nm";
}

internal sealed class WallSupportRules : ISupportRules
{
    private const string Wal = "S-WAL-000 3.10";

    /// <summary>斜接缝键族（照原版放开后不再逐键判定；保留清单供键族核对）。</summary>
    internal static readonly string[] SeamSlopeKeys =
    [
        "seam_slope_conditional", "seam_slope_entire_loop", "seam_slope_gap", "seam_slope_inner_walls",
        "seam_slope_min_length", "seam_slope_start_height", "seam_slope_steps", "seam_slope_type",
    ];

    /// <summary>绒毛皮键族（照原版接入 P5 后不再逐键判定；保留清单供键族核对）。</summary>
    internal static readonly string[] FuzzySkinKeys =
    [
        "fuzzy_skin", "fuzzy_skin_first_layer", "fuzzy_skin_layers_between_ripple_offset", "fuzzy_skin_mode",
        "fuzzy_skin_noise_type", "fuzzy_skin_octaves", "fuzzy_skin_persistence", "fuzzy_skin_point_distance",
        "fuzzy_skin_ripple_offset", "fuzzy_skin_ripples_per_layer", "fuzzy_skin_scale", "fuzzy_skin_thickness",
    ];

    /// <summary>
    /// 线宽键：原文非 0 时换算后 &gt; 0 且 ≥ h（首层线宽对 H₀）。原文为 0（含 <c>0%</c>）时原版视为自动、合法〔Lix Print.cpp check_width〕，
    /// 外墙 / 内墙按原版回落解析（<see cref="LineWidthResolver"/>），只判 &gt; 0（原版解析得 0 时抛负线距）。
    /// <c>line_width</c> 原文为 0 时本身不判：回落到它的角色各由自己的键判；裙边流量用到 <c>line_width = 0%</c> 的情形由 P7t 按第一个物体判。
    /// <c>initial_layer_line_width</c> 原文为 0 时首层改用各角色线宽，取其中最小者判 ≥ H₀：原版不判，我方路径模型要求墙与填充 w ≥ h。
    /// </summary>
    private static readonly (string Key, bool FirstLayer)[] LineWidths =
    [
        ("outer_wall_line_width", false), ("inner_wall_line_width", false), ("line_width", false), ("initial_layer_line_width", true),
    ];

    private static readonly TextRule[] Rows = BuildRows();

    public string ModuleId => SupportRuleModules.Walls;

    public IReadOnlyList<string> TypedKeys { get; } =
    [
        "wall_loops", "outer_wall_line_width", "inner_wall_line_width", "line_width", "initial_layer_line_width",
        "nozzle_diameter", "seam_gap", "layer_height", "initial_layer_print_height",
    ];

    public IReadOnlyList<string> TextKeys { get; } = TextKeysOf(Rows);

    public IEnumerable<SupportReason> Judge(SupportJudgeContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        ConfigView view = context.View;
        var r = new List<SupportReason>();
        SupportRuleEval.Judge(view, Rows[0], r); // wall_generator

        // wall_loops = 0 照原版放行：无墙、整片截面为填充区〔Lix PerimeterGenerator.cpp〕。
        if (context.RegionsUse)
        {
            JudgeLineWidths(view, context.UsedHeads, r);
        }

        for (int i = 1; i < 4; i++)
        {
            SupportRuleEval.Judge(view, Rows[i], r); // wall_sequence, wall_direction, seam_position
        }

        foreach (int head in context.UsedHeads)
        {
            ConfigRead<long> gap = view.GetLengthOrPercentNm("seam_gap", head);
            if (!gap.IsOk || gap.Value < 0)
            {
                r.Add(SupportRuleEval.Config("seam_gap", gap.IsOk ? gap.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) + " nm" : gap.Status.ToString(), "SEAM_GAP"));
                break;
            }
        }

        for (int i = 4; i < Rows.Length; i++)
        {
            SupportRuleEval.Judge(view, Rows[i], r);
        }

        return r;
    }

    private static void JudgeLineWidths(ConfigView view, IReadOnlyList<int> heads, List<SupportReason> r)
    {
        // 照原版 check_width〔Lix Print.cpp〕：原文非 0 时换算值 ≤ 物体 layer_height 判"线宽太小"（不用 H₀）；
        // initial_layer_line_width 原版不查，原文非 0 时只判 > 0。原文为 0 的角色键只判回落所得 > 0；line_width、initial_layer_line_width 原文为 0 时不判。
        ConfigRead<long> h = view.GetLengthNm("layer_height");
        foreach ((string key, bool first) in LineWidths)
        {
            foreach (int head in heads)
            {
                bool zero = LineWidthResolver.Raw(view, key, head) is { Number: 0 };
                LineWidthRole? role = zero ? ZeroWidthRole(key) : null;
                if (zero && role is null)
                {
                    continue;
                }

                ConfigRead<long> w = role is LineWidthRole fallback ? LineWidthResolver.RegionNm(view, fallback, head, false) : view.GetLengthOrPercentNm(key, head);
                if (!w.IsOk || w.Value <= 0 || (!zero && !first && (!h.IsOk || w.Value <= h.Value)))
                {
                    r.Add(SupportRuleEval.Config(key, w.IsOk ? w.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) + " nm" : w.Status.ToString(), "LINE_WIDTH.wall"));
                    break;
                }
            }
        }
    }

    /// <summary>原文为 0 时按回落解析判的墙线宽键的流量角色；<c>line_width</c>、<c>initial_layer_line_width</c> 为 null（本身不判）。</summary>
    private static LineWidthRole? ZeroWidthRole(string key) => key switch
    {
        "outer_wall_line_width" => LineWidthRole.ExternalPerimeter,
        "inner_wall_line_width" => LineWidthRole.Perimeter,
        _ => null,
    };

    private static TextRule[] BuildRows()
    {
        var rows = new List<TextRule>
        {
            new("wall_generator", "WALL_GENERATOR", ["classic", "arachne"], false, Wal),
            new("wall_sequence", "WALL_SEQUENCE.wall_sequence", ["inner wall/outer wall", "outer wall/inner wall", "inner-outer-inner wall"], false, Wal + " 3.6.4"),
            new("wall_direction", "WALL_DIRECTION.wall_direction", ["ccw", "cw"], false, Wal + " 3.7.2"),
            new("seam_position", "SEAM_POSITION", ["aligned", "nearest", "aligned_back", "back", "random"], false, Wal), // nearest 在 P7 输出时选
            new("staggered_inner_seams", "SEAM_SCARF.staggered_inner_seams", ["0", "1"], false, Wal + ", 3.8.4a"),
        };
        // 斜接缝各键（SeamSlopeKeys、has_scarf_joint_seam）照原版放开：取值由 P5 读取校验。seam_slope_gap、has_scarf_joint_seam 原版不参与生成，不读。
        rows.Add(new("only_one_wall_top", "WALL_OPTION.only_one_wall_top", ["0", "1"], false, Wal + ", 3.12.1"));
        // only_one_wall_first_layer、precise_outer_wall：P5 照原版施加。top_one_wall_type 为旧键改写（未实现），仍只支持缺省。
        rows.Add(new("only_one_wall_first_layer", "WALL_OPTION.only_one_wall_first_layer", ["0", "1"], false, Wal + " 3.12.1"));
        rows.Add(new("precise_outer_wall", "WALL_OPTION.precise_outer_wall", ["0", "1"], false, Wal + " 3.2.3"));
        foreach (string k in (string[])["top_one_wall_type"])
        {
            rows.Add(new(k, "WALL_OPTION." + k, [], true, Wal));
        }

        // 交替额外墙照原版由 P5 施加，只拦写错的值。
        rows.Add(new("alternate_extra_wall", "WALL_OPTION.alternate_extra_wall", ["0", "1"], false, Wal + " 3.2.4"));

        // min_width_top_surface 照原版放开：经典墙顶面拆分与 arachne 顶面单墙都按其绝对值施加，取值由 P5 读取校验（负数、读不出判 WALL_CONFIG）。
        rows.Add(new("detect_thin_wall", "THIN_WALL_OPTION.detect_thin_wall", ["0", "1"], false, Wal + ", 3.4.1a"));
        rows.Add(new("detect_overhang_wall", "WALL_OPTION.detect_overhang_wall", ["0", "1"], false, Wal + ", 3.12.2"));

        // 互锁梁六键照原版实现；范围外由 P4 判 E-SLC-UNSUPPORTED-INTERLOCKING。

        return [.. rows];
    }

    internal static string[] TextKeysOf(TextRule[] rows)
    {
        var keys = new List<string>(rows.Length);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (TextRule row in rows)
        {
            if (seen.Add(row.Key))
            {
                keys.Add(row.Key);
            }
        }

        return [.. keys];
    }
}

internal sealed class InfillSupportRules : ISupportRules
{
    private const string Fil = "S-FIL-000 3.10";

    /// <summary>填充线宽键（G 类，量纲尚未进入生产确认表，故按文本读取、换算为 mm 或区域所属头喷嘴直径的百分比）。`initial_layer_line_width` 已由墙模块判定。</summary>
    private static readonly string[] LineWidthKeys = ["sparse_infill_line_width", "internal_solid_infill_line_width", "top_surface_line_width"];

    private static readonly LineWidthRole[] LineWidthRoles = [LineWidthRole.Infill, LineWidthRole.SolidInfill, LineWidthRole.TopSolidInfill];

    private static readonly TextRule[] PatternRows =
    [
        new("sparse_infill_pattern", "INFILL_PATTERN.sparse_infill_pattern", ["grid", "rectilinear", "alignedrectilinear", "zigzag", "line", "gyroid", "triangles", "tri-hexagon", "cubic", "crosshatch", "adaptivecubic", "supportcubic", "lightning", "concentric", "honeycomb", "3dhoneycomb", "hilbertcurve", "archimedeanchords", "octagramspiral", "crosszag", "lockedzag", "quartercubic", "tpmsd", "tpmsfk", "lateral-honeycomb", "lateral-lattice"], false, Fil),
        // internal_solid_infill_pattern：原版九个取值都照原版出线（与顶 / 底面同一套填充类〔Lix Fill/Fill.cpp〕）。
        new("top_surface_pattern", "INFILL_PATTERN.top_surface_pattern", ["monotonicline", "monotonic", "rectilinear", "alignedrectilinear", "archimedeanchords", "concentric", "hilbertcurve", "octagramspiral", "spiralinset"], false, Fil),
        new("bottom_surface_pattern", "INFILL_PATTERN.bottom_surface_pattern", ["monotonicline", "monotonic", "rectilinear", "alignedrectilinear", "archimedeanchords", "concentric", "hilbertcurve", "octagramspiral", "spiralinset"], false, Fil),
    ];

    // fill_multiline、gyroid_optimized 不由 P2 判定：rectilinear、gyroid 与 grid（梯形不交叉格）的多线都照原版实现，P6 读取。

    private static readonly TextRule[] Rows = BuildRows();

    public string ModuleId => SupportRuleModules.Infill;

    public IReadOnlyList<string> TypedKeys { get; } =
    [
        "nozzle_diameter", "layer_height", "initial_layer_print_height", "wall_loops", "outer_wall_line_width",
        "inner_wall_line_width", "initial_layer_line_width", "bridge_line_width",
    ];

    public IReadOnlyList<string> TextKeys { get; } = BuildTextKeys();

    public IEnumerable<SupportReason> Judge(SupportJudgeContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        ConfigView view = context.View;
        var r = new List<SupportReason>();
        foreach (TextRule row in PatternRows)
        {
            SupportRuleEval.Judge(view, row, r);
        }

        // sparse_infill_density ∈ [0%, 100%]；percent 键，`%` 可省。100% 照原版把稀疏区改作内部实心；
        // 100% 且开多层合并时原版改合并内部实心（PrintObject.cpp combine_infill 的 combine_solid 分支），本期未接，仍判不支持。
        ConfigRead<string> density = view.GetText("sparse_infill_density");
        if (!density.IsOk || !SupportRuleEval.TryNumber(density.Value, out double d, out _) || d < 0 || d > 100)
        {
            r.Add(SupportRuleEval.Config("sparse_infill_density", density.IsOk ? density.Value : SupportRuleEval.MissingValue, "INFILL_DENSITY.range"));
        }
        else if (d == 100 && SlicerNet.Core.Infill.InfillConfig.ReadBool(view, "infill_combination", false)) // 与 P6 同一读法
        {
            r.Add(SupportRuleEval.Config("sparse_infill_density", density.Value, "INFILL_DENSITY.combination"));
        }

        if (context.RegionsUse)
        {
            JudgeWidthsAndOverlap(view, context.UsedHeads, r);
        }

        JudgeBridgeLineWidth(view, context.UsedHeads, r);
        JudgeAnchor(view, context.UsedHeads, ConfirmedDimensions.Production.PercentBaseOf, r);
        foreach (TextRule row in Rows)
        {
            SupportRuleEval.Judge(view, row, r);
        }

        return r;
    }

    /// <summary>
    /// 线宽：换算后 &gt; 0 且 ≥ h。百分比线宽由喷嘴直径（nm）换算，与类型化读取可能差 1 nm 以内，因此离阈值 1 nm 以内一律按不支持（不确定）。
    /// 重叠量（infill_wall_overlap / top_bottom_infill_wall_overlap）照原版无上下限，溢出过大时按墙带回推（InfillParameters.FillInset〔Lix PerimeterGenerator.cpp〕）。
    /// </summary>
    private static void JudgeWidthsAndOverlap(ConfigView view, IReadOnlyList<int> heads, List<SupportReason> r)
    {
        ConfigRead<long> h = view.GetLengthNm("layer_height");
        ConfigRead<long> loops = view.GetInt("wall_loops") is { IsOk: true } l ? new ConfigRead<long>(ReadStatus.Ok, l.Value) : ConfigRead<long>.Of(ReadStatus.Unparsed);
        bool widthReported = false;
        foreach (int head in heads)
        {
            ConfigRead<long> nozzle = view.GetLengthNm("nozzle_diameter", head);
            var widths = new Dictionary<string, long>(StringComparer.Ordinal);
            for (int i = 0; i < LineWidthKeys.Length; i++)
            {
                string key = LineWidthKeys[i];
                if (LineWidthResolver.Raw(view, key, head) is { Number: 0 })
                {
                    // 原文为 0（含 0%）：原版视为自动、合法，按区域流量回落（0 → line_width → 自动）；解析所得只须 > 0（原版得 0 时抛负线距；不对层高判）。
                    ConfigRead<long> resolved = LineWidthResolver.RegionNm(view, LineWidthRoles[i], head, false);
                    if (resolved.IsOk && resolved.Value > 0)
                    {
                        widths[key] = resolved.Value;
                    }
                    else if (!widthReported)
                    {
                        ConfigRead<string> t0 = view.GetText(key);
                        r.Add(SupportRuleEval.Config(key, t0.IsOk ? t0.Value : SupportRuleEval.MissingValue, "LINE_WIDTH.fill"));
                        widthReported = true;
                    }

                    continue;
                }

                PercentChain chain = PercentChain.Resolve(view, key, head, ConfirmedDimensions.Production.PercentBaseOf);
                long? w = chain.ToNm(out long margin);
                if (w is long v && h.IsOk && v - margin > 0 && v - margin > h.Value) // 照原版 check_width：≤ layer_height 判太小
                {
                    widths[key] = v;
                }
                else if (!widthReported)
                {
                    ConfigRead<string> t = view.GetText(key);
                    string value = t.IsOk ? t.Value : SupportRuleEval.MissingValue;
                    r.Add(chain.Status is PercentChainStatus.Cycle or PercentChainStatus.TooDeep or PercentChainStatus.NotLengthEnd
                        ? SupportRuleEval.Config(key, value, "LINE_WIDTH.chain", ("chain", chain.Describe()))
                        : SupportRuleEval.Config(key, value, "LINE_WIDTH.fill"));
                    widthReported = true;
                }
            }
        }
    }

    /// <summary>
    /// 桥线宽合理性〔Lix Print.cpp〕：所用每个头上 b = <c>bridge_line_width</c> 换算值 &gt; 0 时，
    /// b &gt; 该头喷嘴直径，或 <c>thick_bridges</c>、<c>thick_internal_bridges</c> 不全为 1 且 b ≤ <c>layer_height</c>，原版拒切；判 <c>BRIDGE_LINE_WIDTH_REFUSED</c>（R1，回退后由原版报同一错误）。
    /// 读不出按命中。
    /// </summary>
    private static void JudgeBridgeLineWidth(ConfigView view, IReadOnlyList<int> heads, List<SupportReason> r)
    {
        const string key = "bridge_line_width";
        ConfigRead<long> h = view.GetLengthNm("layer_height");
        bool? thick = Flag(view, "thick_bridges") is bool a && Flag(view, "thick_internal_bridges") is bool b ? a && b : null;
        foreach (int head in heads)
        {
            ConfigRead<long> w = view.GetLengthOrPercentNm(key, head);
            ConfigRead<long> nozzle = view.GetLengthNm("nozzle_diameter", head);
            string value = w.IsOk ? w.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) + " nm" : SupportRuleEval.MissingValue;
            if (!w.IsOk || !nozzle.IsOk || !h.IsOk || thick is null)
            {
                r.Add(SupportRuleEval.Config(key, value, "BRIDGE_LINE_WIDTH_REFUSED"));
                return;
            }

            // 原版的两句（头号从 1 起）〔Lix Print.cpp〕：先比喷嘴直径，再比层高。
            string extruder = (head + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (w.Value > 0 && w.Value > nozzle.Value)
            {
                r.Add(SupportRuleEval.Config(key, value, "BRIDGE_LINE_WIDTH_REFUSED.too_wide", ("extruder", extruder)));
                return;
            }

            if (w.Value > 0 && !thick.Value && w.Value <= h.Value)
            {
                r.Add(SupportRuleEval.Config(key, value, "BRIDGE_LINE_WIDTH_REFUSED.too_small", ("extruder", extruder)));
                return;
            }
        }

        static bool? Flag(ConfigView v, string k)
        {
            ConfigRead<string> t = v.GetText(k);
            return t.IsOk ? t.Value.Trim() switch { "1" or "true" => true, "0" or "false" => false, _ => null } : null;
        }
    }

    /// <summary>
    /// `infill_anchor`、`infill_anchor_max` 行：两键都写成 mm 或链式百分比（基准 `sparse_infill_line_width`，后者可再为 `nozzle_diameter` 的百分比），按所用每个头走链；
    /// 链读不出（缺失、不是数值、末端不是长度、循环、超过 2 级）即不支持——原版这类值读不进配置。
    /// `infill_anchor_max` 照原版为 FloatOrPercent〔Lix Fill/Fill.cpp〕，负值也照传。
    /// </summary>
    internal static void JudgeAnchor(ConfigView view, IReadOnlyList<int> heads, Func<string, string?> baseOf, List<SupportReason> r)
    {
        foreach (string key in (string[])["infill_anchor", "infill_anchor_max"])
        {
            ConfigRead<string> text = view.GetText(key);
            foreach (int head in heads)
            {
                PercentChain chain = PercentChain.Resolve(view, key, head, baseOf);
                if (chain.Status != PercentChainStatus.Length)
                {
                    r.Add(SupportRuleEval.Config(key, text.IsOk ? text.Value : SupportRuleEval.MissingValue, "INFILL_ANCHOR", ("chain", chain.Describe())));

                    break;
                }
            }
        }
    }

    private static TextRule[] BuildRows()
    {
        var rows = new List<TextRule>
        {
            // 下列键不在 P2 判定，由下游照原版施加：align_infill_direction_to_model、symmetric_infill_y_axis、sparse / solid_infill_rotate_template
            // （原版出坏件或崩溃的极端模板由 P6 判 INFILL_CONFIG）、top / bottom_layer_direction、top / bottom_surface_density（top_surface_density < 100% 照原版出件）、
            // bridge_density、top_surface_expansion、infill_combination、separated_infills、sparse_infill_smooth_factor、enable_extra_bridge_layer、
            // dont_filter_internal_bridges、ironing_*、infill_shift_step 等 crosszag / lockedzag 键、zaa_*；is_infill_first 由 P7 排序，与冲刷进填充 /
            // 进物体同开时 P7t 取改派耗材。
        };

        rows.Add(new("detect_narrow_internal_solid_infill", "NARROW_SOLID_INFILL.detect_narrow_internal_solid_infill", ["0", "1"], false, Fil + ", 3.11"));

        // 源码在水平壳处理开头按层号模式把该层稀疏整层改为内部实心，本实现未做，照读不改会静默偏离用户设置。
        // 本实现尚未实现的 G 类键：非默认值判不支持，不静默忽略（同写出器待实现键的原则）。

        // 小面积流量补偿由 P8 照原版施加；make_overhang_printable 三键由 P4 求锥体，范围外判 E-SLC-UNSUPPORTED-CONICAL-OVERHANG；
        // lateral_lattice_angle_1 / _2、infill_overhang_angle 由 P6 用于 lateral-lattice / lateral-honeycomb。

        // calib_flowrate_topinfill_special_order：P6 照原版施加流量校准的顶面特殊顺序〔Lix Fill/FillBase.cpp、FillPlanePath.cpp〕。
        // 颜色渗透层数两键由 P4 涂色分割读取。
        return [.. rows];
    }

    private static string[] BuildTextKeys()
    {
        var keys = new List<string>();
        foreach (TextRule row in PatternRows)
        {
            keys.Add(row.Key);
        }

        keys.Add("sparse_infill_density");
        keys.Add("infill_combination"); // 100% 且多层合并判不支持
        keys.AddRange(LineWidthKeys);
        keys.Add("infill_wall_overlap");
        keys.Add("top_bottom_infill_wall_overlap");
        keys.Add("infill_anchor");
        keys.Add("infill_anchor_max");
        keys.AddRange(["thick_bridges", "thick_internal_bridges"]); // BRIDGE_LINE_WIDTH_REFUSED（bridge_line_width 按类型化读）
        foreach (TextRule row in Rows)
        {
            keys.Add(row.Key);
        }

        return [.. keys];
    }
}

/// <summary>P1 越床判定的结果：盘上有没有完全在床内的实例；第一个部分越床的物体（所选盘场景中的下标与名字，没有为 −1 / null）〔Lix Snapmaker_Orca.cpp〕。</summary>
public sealed record BedFitSummary(bool AnyInside, int PartlyOutsideObject, string? PartlyOutsideName);
