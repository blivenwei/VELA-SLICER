using System;
using System.Collections.Generic;
using System.Linq;
using SlicerNet.Core.Config;
using SlicerNet.Core.GCode;
using SlicerNet.Core.Pipeline;
using SlicerNet.Core.Pipeline.Stages;
using SlicerNet.Core.Pipeline.Warnings;

namespace SlicerNet.Core.ToolChange;

/// <summary>
/// P2 的换刀 / 擦拭塔静态判定表（含 <c>z_hop_when_prime</c>、优化开关键、百分比写法）与 P2 静态警告 W-TC-009。行序固定（见 <see cref="Judge"/>）；
/// 每个键至多一条原因。除无塔换头回抽三键（<see cref="TypedKeys"/>）外全部键按文本读取。
/// <c>wipe_tower_extra_spacing</c> 属 T 类，仍由 P7t 在阶段 75 判定；<c>wipe_tower_x/y</c> 按盘取元素，写坏由 P2 判 E-TC-006（见 <see cref="WipeTowerPosition"/>）。
/// </summary>
internal sealed class ToolChangeSupportRules : ISupportRules, ISupportWarnings
{
    public const string ModuleIdValue = "TC";

    private const string Tc = "S-TC-001";


    /// <summary>B、C 类优化开关键（表序）。值为数值 0 = 关。</summary>
    internal static readonly string[] OptimizerSwitchKeys =
    [
        "u1tco_heater_planner", "u1tco_prime_flow", "u1tco_prime_by_material", "u1tco_tower_change_layers_only",
        "u1tco_hidden_prime", "u1tco_dock_prime", "u1tco_lane_tower", "u1tco_purge_exact", "u1tco_unload_flow_cap",
    ];

    /// <summary>
    /// 量纲为 mm、mm/s、mm³/s、°C、s 且不在 G-code 规则表的键；两表共有的键由 <see cref="GcodeSupportRules"/> 判。只判缺键（带 % 照原版按数读）。
    /// </summary>
    internal static readonly string[] NoPercentKeys =
    [
        "wipe_tower_x", "wipe_tower_y", "filament_multitool_ramming_flow", "prime_tower_brim_width", "wipe_tower_bridging",
        "wipe_tower_max_purge_speed", "layer_height", "idle_temperature", "standby_temperature_delta", "preheat_time",
        "printable_area", "printable_height", "brim_width", "brim_object_gap", "skirt_distance",
    ];

    /// <summary><see cref="U1DefaultChain"/> 尚无、缺失判定要用的键（逐字转写；测试逐键核对）。并入 <see cref="U1DefaultChain"/> 后删去。</summary>
    private static readonly (string Key, string Row, string[] Accepted)[] KeyRows =
    [
        ("wipe_tower_type", "WIPE_TOWER_TYPE", ["type2", "type1"]),                  // type1 照原版实现
        ("single_extruder_multi_material", "SINGLE_EXTRUDER_MULTI_MATERIAL", ["0"]),
        ("wipe_tower_no_sparse_layers", "WIPE_TOWER_NO_SPARSE_LAYERS", ["0", "1"]), // 跳稀疏层照原版压缩塔
    ];

    /// <summary>去塔前额外回抽抬升：任一元素为真即不支持，含本作业未用到的头。</summary>
    internal const string ZHopWhenPrimeKey = "z_hop_when_prime";

    /// <summary>预热温差：不读取其值用于预热，≠ 0 只报 W-TC-009。</summary>
    internal const string DeltaTemperatureKey = "delta_temperature";

    private static readonly string[] TextKeysArray = BuildTextKeys();

    public string ModuleId => ModuleIdValue;

    /// <summary>无塔换头回抽经共用查表按类型读（其余键仍按文本读取）。</summary>
    public IReadOnlyList<string> TypedKeys { get; } = ["filament_map", FilamentRetractToolchangeKey, RetractToolchangeKey];

    public IReadOnlyList<string> TextKeys => TextKeysArray;

    /// <summary>
    /// 行序：<c>wipe_tower_type</c>、<c>single_extruder_multi_material</c>、<c>wipe_tower_no_sparse_layers</c>、
    /// <c>print_sequence</c>（by object 且多耗材）、<c>enable_prime_tower</c>（无塔多耗材）、<c>first_layer_print_sequence</c>、<see cref="OptimizerSwitchKeys"/>、
    /// <see cref="NoPercentKeys"/>、<c>z_hop_when_prime</c>。
    /// </summary>
    public IEnumerable<SupportReason> Judge(SupportJudgeContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        ConfigView view = context.View;
        var r = new List<SupportReason>();
        foreach ((string key, string row, string[] accepted) in KeyRows)
        {
            if (key == SemmKey)
            {
                JudgeSemm(view, context, r);
                continue;
            }

            JudgeValue(view, key, row, accepted, r);
        }

        // 无塔多耗材：所用耗材按 U_all 计（只靠高度范围、修饰体、按用途耗材换色的件同样换刀）。
        const string tower = "enable_prime_tower";
        ConfigRead<string> enable = view.GetText(tower);
        bool multi = context.Inputs.UsedFilamentsAll.Count > 1;
        bool towerless = multi && !(enable.IsOk && GcodeSupportRules.AcceptsAny(enable.Value, ["1"]));

        // print_sequence：by object 且多耗材（所用物理头 > 1）不支持；值不是 by layer 时按 by object 处理（不确定即不支持）。
        // 闸门打开后无塔时改记 TOWERLESS_MULTI_FILAMENT.by_object，见 JudgeTowerlessUnsafe。
        // 1 个物体多个实例且开塔时原版按层写出（SequentialPrint.TowerByLayer），不判。
        const string seq = "print_sequence";
        ConfigRead<string> sequence = view.GetText(seq);
        if (context.UsedHeads.Count > 1 && !(TowerlessGate.Open && towerless) && !SequentialPrint.ActsAsByLayer(view, context.Inputs)
            && !SequentialPrint.TowerByLayer(view, context.Inputs))
        {
            if (!sequence.IsOk)
            {
                SupportRuleEval.MissingSubject(seq, "PRINT_SEQUENCE_BY_OBJECT.slc", r);
            }
            else if (!SupportRuleEval.ValueEquals(sequence.Value, "by layer"))
            {
                r.Add(SupportRuleEval.Config(seq, sequence.Value, "PRINT_SEQUENCE_BY_OBJECT.slc"));
            }
        }

        // 无塔多耗材：闸门关闭时不支持，P2 静态判定（阶段 80 的判定保留作兜底）。
        // 只看用到的逻辑耗材数（同一头上的两个耗材同样要换刀），按 U_all 计。
        if (multi)
        {
            if (!enable.IsOk)
            {
                // 红线：多耗材时读不出（缺键 / nil / 不可解析）一律判，值 (missing)；不看默认链，也不看约定表——按约定值求值同样是无塔多耗材，结局不变。
                r.Add(SupportRuleEval.Config(tower, SupportRuleEval.MissingValue, "TOWERLESS_MULTI_FILAMENT"));
            }
            else if (!GcodeSupportRules.AcceptsAny(enable.Value, ["1"]))
            {
                if (TowerlessGate.Open)
                {
                    JudgeTowerlessUnsafe(context, sequence, r);
                }
                else
                {
                    r.Add(SupportRuleEval.Config(tower, enable.Value, "TOWERLESS_MULTI_FILAMENT"));
                }
            }
        }

        // first_layer_print_sequence 照原版支持；格式由 P7t 设置构造判定。

        // 塔上等温照原版塔旁停靠等温；停靠点求不出或离物体不足 2 mm 由 P7t 动态判 WAIT_FOR_TEMP_ON_WIPE_TOWER。

        // 冲刷进填充 / 物体照原版改派（P7 改派表）；flush_into_support 照读不用。
        // 换头优化开关：布尔开关读入时照原版替换（非法值读作 0，LixDefaults.ReplaceInvalidBools；RC1 coBool 缺省 false），
        // 缺键即关，全部照原版放行，不再判〔源码 U1-TCO Core RC1 U1TCO/Switches.cpp〕。
        // 只剩 u1tco_prime_flow：负数或读不出判（原版 min = 0，validate 越界拒）。
        JudgeNonNegative(view, TowerPrime.FlowKey, "TC_OPTIMIZER_SWITCH." + TowerPrime.FlowKey, r);

        foreach (string key in NoPercentKeys)
        {
            ConfigRead<string> t = view.GetText(key);
            if (t.Status == ReadStatus.Missing)
            {
                // 塔位两键整键缺省不按本行判（原因码不是 PERCENT_NOT_ACCEPTED）：用塔时 E-TC-006（P1 / P2 前置条件），
                // 不用塔时由缺键统一出口记 KEY_MISSING_NO_CONVENTION。
                if (!WipeTowerPosition.IsPositionKey(key))
                {
                    SupportRuleEval.MissingSubject(key, "PERCENT_NOT_ACCEPTED", r);
                }
            }

            // 带 % 的值照原版按数读（浮点键尾随的 % 不读），不再判 PERCENT_NOT_ACCEPTED。
        }

        // z_hop_when_prime：键值 1 的原版行为（无条件回抽抬升进塔）即写出器现行 EnterTower；键值 0 仍强制（硬件安全）。

        if (context.Inputs.UsedFilamentsAll.Count > 1 && view.GetText(tower) is { IsOk: true } on && GcodeSupportRules.AcceptsAny(on.Value, ["1"]))
        {
            JudgeTowerShape(view, r);
            JudgeWipeTowerFilament(view, r);
        }

        // 多于 5 个耗材照原版不前瞻排序（ToolchangePlanner.NoForecastOrder），不再判 TOOLCHANGE_FILAMENTS_GT5。
        return r;
    }

    internal const string WipeTowerFilamentKey = "wipe_tower_filament";

    /// <summary>判定行的特征名（emit feature）。</summary>
    internal const string WipeTowerFilamentFeature = "wipe_tower_filament_unsupported";

    /// <summary>
    /// `wipe_tower_filament` 的静态判定（开塔且多耗材时）：读不出、头数 ≥ w &gt; 耗材数（原版断言失败、行为未定义）、w 指向混色耗材（原版报错）
    /// 判 <c>WIPE_TOWER_FILAMENT</c>（R1）。w &lt; 0 或 w &gt; 头数照原版归零（P7t 发 W-TC-017），不在此判。头数取 <c>nozzle_diameter</c> 的元素个数，
    /// 耗材数取 <c>filament_diameter</c> 的元素个数〔Lix：PrintConfig.cpp、Print.cpp〕。
    /// </summary>
    private static void JudgeWipeTowerFilament(ConfigView view, List<SupportReason> r)
    {
        ConfigRead<string> wt = view.GetText(WipeTowerFilamentKey);
        if (wt.Status == ReadStatus.Missing)
        {
            return;
        }

        if (!wt.IsOk || !int.TryParse(wt.Value.Trim().Trim('"'), System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out int w))
        {
            r.Add(SupportRuleEval.Config(WipeTowerFilamentFeature, wt.IsOk ? wt.Value : SupportRuleEval.MissingValue, "WIPE_TOWER_FILAMENT", ("reason", "the value is not an integer")));
            return;
        }

        int heads = view.GetText("nozzle_diameter") is { IsOk: true } nd ? SupportRuleEval.Elements(nd.Value).Length : 0;
        int filaments = view.GetText("filament_diameter") is { IsOk: true } fd ? SupportRuleEval.Elements(fd.Value).Length : 0;
        if (w <= 0 || w > heads)
        {
            return; // 0 为自动；越界照原版归零（W-TC-017 由 P7t 发）
        }

        if (w > filaments)
        {
            r.Add(SupportRuleEval.Config(WipeTowerFilamentFeature, wt.Value, "WIPE_TOWER_FILAMENT",
                ("reason", FormattableString.Invariant($"not a configured filament ({filaments} configured); the reference behaviour is undefined (D-WTF-001 2.1)"))));
            return;
        }

        if (view.GetText("filament_is_mixed") is { IsOk: true } mixed && SupportRuleEval.Elements(mixed.Value) is { } el && w - 1 < el.Length
            && el[w - 1].Trim().Trim('"') is "1" or "true")
        {
            r.Add(SupportRuleEval.Config(WipeTowerFilamentFeature, wt.Value, "WIPE_TOWER_FILAMENT.mixed")); // 原版句
        }
    }

    internal const string DockPrimeKey = "u1tco_dock_prime";

    /// <summary>
    /// 闸门打开后无塔多耗材中仍不能排除风险的情形（原因码仍为 <c>TOWERLESS_MULTI_FILAMENT</c>，按情形分变体；类别 config，每个键至多一条）：
    /// (1) U_all 中某耗材的 <c>filament_type</c> 属软料类或不在材料族注册表中（<see cref="MaterialFamilies.Register"/>，表外按软料，fail-closed）；
    /// (3) <c>print_sequence</c> 不是 by layer（读不出按 by object；值为 by object 时照原版逐件写出，不判）；(4) <c>extruder_layer_height</c> 任一元素不是数值 0（多头独立层高）；
    /// (6) U_all 中某耗材的 r_tc 读不出（与写出器、校验器同一取法 <see cref="GCode.ToolchangeRetract"/>；写出器会拒绝的情形同判；原版无绝对上限，12 mm 上限已去掉）。
    /// 第 2 条（换刀模板不满足要求）由 P8 按 E-TC-005 判。
    /// </summary>
    private static void JudgeTowerlessUnsafe(SupportJudgeContext context, ConfigRead<string> sequence, List<SupportReason> r)
    {
        ConfigView view = context.View;
        IReadOnlyList<int> used = context.Inputs.UsedFilamentsAll;
        const string type = FilamentTypeKey;
        if (view.GetText(type) is { IsOk: true } types)
        {
            string[] el = SupportRuleEval.Elements(types.Value);
            foreach (int f in used)
            {
                string t = f < el.Length ? el[f].Trim().Trim('"') : string.Empty;
                if (MaterialFamilies.Register(t).IsSoft)
                {
                    r.Add(SupportRuleEval.Config(type, types.Value, "TOWERLESS_MULTI_FILAMENT.soft_filament",
                        ("case", FormattableString.Invariant($"filament {f + 1} type '{t}' is soft or not in the material register"))));
                    break;
                }
            }
        }
        else
        {
            SupportRuleEval.MissingSubject(type, "TOWERLESS_MULTI_FILAMENT.soft_filament", r, ("case", type + " has no value"));
        }

        const string seq = "print_sequence";
        if (!sequence.IsOk)
        {
            SupportRuleEval.MissingSubject(seq, "TOWERLESS_MULTI_FILAMENT.by_object", r, ("case", seq + " has no value"));
        }
        else if (!SupportRuleEval.ValueEquals(sequence.Value, "by layer") && !SequentialPrint.ActsAsByLayer(context.View, context.Inputs)
            && !SequentialPrint.Applies(context.View, context.Inputs)) // 逐件无塔多耗材照原版写出，只剩值不认识的情形
        {
            r.Add(SupportRuleEval.Config(seq, sequence.Value, "TOWERLESS_MULTI_FILAMENT.by_object", ("case", "by-object printing")));
        }

        // r_tc：共用查表；拒绝的情形报出耗材键（有非 nil 元素时）或所在头的打印机键的原文。
        string[]? filRtc = view.GetText(FilamentRetractToolchangeKey) is { IsOk: true } fr ? SupportRuleEval.Elements(fr.Value) : null;
        foreach (int f in used)
        {
            if (GCode.ToolchangeRetract.TryEffective(view, f) is not null)
            {
                continue;
            }

            string? fe = filRtc is { Length: > 0 } ? filRtc[f < filRtc.Length ? f : 0].Trim() : null;
            bool nil = fe is null || fe.Length == 0 || string.Equals(fe, "nil", StringComparison.Ordinal);
            string key = nil ? RetractToolchangeKey : FilamentRetractToolchangeKey;
            string? text = view.GetText(key) is { IsOk: true } kt && kt.Value.Length > 0 ? kt.Value : null;
            r.Add(SupportRuleEval.Config(key, text ?? SupportRuleEval.MissingValue, "TOWERLESS_MULTI_FILAMENT.retract_length",
                ("case", FormattableString.Invariant($"filament {f + 1} tool change retraction cannot be read"))));
            break;
        }
    }

    private const string FilamentRetractToolchangeKey = "filament_retract_length_toolchange";
    private const string RetractToolchangeKey = "retract_length_toolchange";

    /// <summary>塔形相关的文本键（<see cref="JudgeTowerShape"/>）。</summary>
    internal const string WallTypeKey = "wipe_tower_wall_type";
    internal const string RibLengthKey = "wipe_tower_extra_rib_length";
    internal const string RibWidthKey = "wipe_tower_rib_width";
    internal const string SpacingKey = "wipe_tower_extra_spacing";
    internal const string ConeAngleKey = "wipe_tower_cone_angle";

    /// <summary>
    /// 擦拭塔启用、多耗材时的塔形判定：墙型只接受 <c>rib</c> / <c>rectangle</c> / <c>cone</c>（锥角须在 [0, 90] 内）；肋长不可解析判不支持（负值照原版放行）；
    /// 肋宽取非 U1 默认值（8 mm）判不支持（塔身公式定下之前）；
    /// <c>wipe_tower_extra_spacing</c> 须在 [100%, 300%] 内（<c>WIPE_TOWER_SPACING_UNSUPPORTED</c>；原版 CLI 越界校验同样拒收，
/// Lix `PrintConfig.cpp`、`Snapmaker_Orca.cpp`）。缺键按各行判。
    /// "层高非默认值"一项不判（只影响塔身尺寸、不涉及红线，mixed_nozzles / two_heights 多色件保留），登记为已知差异。
    /// </summary>
    private static void JudgeTowerShape(ConfigView view, List<SupportReason> r)
    {
        // 塔形四键缺键按各自的行判。
        foreach ((string key, string row) in TowerShapeRows)
        {
            if (view.GetText(key).Status == ReadStatus.Missing)
            {
                SupportRuleEval.MissingSubject(key, row, r);
            }
        }

        if (view.GetText(WallTypeKey) is { IsOk: true } wall && !GcodeSupportRules.AcceptsAny(wall.Value, ["rib", "rectangle", "cone"]))
        {
            r.Add(SupportRuleEval.Config(WallTypeKey, wall.Value, "WIPE_TOWER_WALL_TYPE.wall"));
        }
        else if (view.GetText(WallTypeKey) is { IsOk: true } cone && GcodeSupportRules.AcceptsAny(cone.Value, ["cone"])
            && view.GetText(ConeAngleKey) is { IsOk: true } angle
            && !(SupportRuleEval.TryNumber(angle.Value.Trim(), out double a, out _) && double.IsFinite(a) && a >= 0 && a <= 90))
        {
            // 锥角越出原版键范围 [0, 90]〔Lix PrintConfig.cpp〕判不支持。
            r.Add(SupportRuleEval.Config(ConeAngleKey, angle.Value, "WIPE_TOWER_WALL_TYPE.cone_angle"));
        }

        if (view.GetText(RibLengthKey) is { IsOk: true } len && !(SupportRuleEval.TryNumber(len.Value.Trim(), out double l, out _) && double.IsFinite(l)))
        {
            // 负值照原版收（筋长不短于对角线，Lix WipeTower2.cpp）；带 % 照原版按数读；只剩读不出。
            r.Add(SupportRuleEval.Config(RibLengthKey, len.Value, "WIPE_TOWER_RIB.length"));
        }

        // 肋宽取非默认值照原版：塔外廓与肋墙按 min(肋宽, min(W_o, D_o)/2) 求〔Lix：WipeTower2.cpp 肋墙生成〕；只剩读不出（带 % 照原版按数读）。
        if (view.GetText(RibWidthKey) is { IsOk: true } rw
            && !(SupportRuleEval.TryPlainNumber(RibWidthKey, rw.Value.Trim(), out double w) && double.IsFinite(w)))
        {
            r.Add(SupportRuleEval.Config(RibWidthKey, rw.Value, "WIPE_TOWER_RIB.width"));
        }

        if (view.GetText(SpacingKey) is { IsOk: true } sp && SpacingPercent(sp.Value) is not (>= 100 and <= 300))
        {
            r.Add(SupportRuleEval.Config(SpacingKey, sp.Value, "WIPE_TOWER_SPACING_UNSUPPORTED"));
        }
    }

    private static readonly (string Key, string Row)[] TowerShapeRows =
    [
        (WallTypeKey, "WIPE_TOWER_WALL_TYPE.wall"),
        (RibLengthKey, "WIPE_TOWER_RIB.length"),
        (RibWidthKey, "WIPE_TOWER_RIB.width"),
        (SpacingKey, "WIPE_TOWER_SPACING_UNSUPPORTED"),
    ];

    // MIXED_FAMILY_TALL_TOWER 不在 P2 预查：P2 求不出塔身短边的下界，判不出"确定高宽比 > 2"；只由 P7t 按最终尺寸判（ToolchangePlanner.CheckMixedFamily）。

    internal const string FilamentTypeKey = "filament_type";

    /// <summary><c>wipe_tower_extra_spacing</c> 的百分数（须以 <c>%</c> 结尾、可解析）；否则 null。</summary>
    /// <summary>百分比原值；带 % 或不带 % 都按百分比（原版 <c>ConfigOptionPercent</c>）。</summary>
    internal static double? SpacingPercent(string text)
    {
        string t = text.Trim();
        string n = t.EndsWith('%') ? t[..^1].Trim() : t;
        return SupportRuleEval.TryNumber(n, out double v, out _) && double.IsFinite(v) ? v : null;
    }

    /// <summary>预热照原版加 <c>delta_temperature</c>，本模块不发静态警告。</summary>
    public IEnumerable<(WarningCode Code, Messages.MessageText Message)> Warnings(SupportJudgeContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return [];
    }

    private const string SemmKey = "single_extruder_multi_material";

    /// <summary>
    /// <c>single_extruder_multi_material</c> 不为 0：用到多于 1 种耗材时安全拒绝（R2 <c>SINGLE_EXTRUDER_MULTI_MATERIAL</c>）：U1 是 4 个独立头，没有共用喷嘴；
    /// 原版按共用喷嘴出温度指令（不带 T 的 M104 改当前头，停靠头保持下一耗材温度）且 T 号为耗材号（≥ 4 时固件缺省映射到头 0），回退照打同一输出。
    /// 只用 1 种耗材时只有一个头，两条伤害链都不成立，照原版放行（含出塔与只用别的耗材，写出器温度指令照原版不带 T）。缺键按缺失判（U1 缺省链为 0）。
    /// </summary>
    private static void JudgeSemm(ConfigView view, SupportJudgeContext context, List<SupportReason> r)
    {
        ConfigRead<string> read = view.GetText(SemmKey);
        if (!read.IsOk)
        {
            SupportRuleEval.MissingSubject(SemmKey, "SINGLE_EXTRUDER_MULTI_MATERIAL", r);
            return;
        }

        if (GcodeSupportRules.AcceptsAny(SemmKey, read.Value, ["0"]))
        {
            return;
        }

        if (context.Inputs.UsedFilamentsAll.Count > 1)
        {
            r.Add(SupportRuleEval.Config(SemmKey, read.Value, "SINGLE_EXTRUDER_MULTI_MATERIAL") with
            {
                Hint = Pipeline.SafetyHints.Build(Pipeline.SafetyHints.SingleExtruderMultiMaterial, new Dictionary<string, string>()), // 带提示即 R2：拒绝、不回退
            });
        }

        // 只用 1 种耗材时照原版放行（含只用别的耗材、出塔）：写出器照原版去掉温度指令的 T〔GCodeWriter.cpp〕。
    }

    private static void JudgeValue(ConfigView view, string key, string row, string[] accepted, List<SupportReason> r)
    {
        ConfigRead<string> read = view.GetText(key);
        if (!read.IsOk)
        {
            SupportRuleEval.MissingSubject(key, row, r);
            return;
        }

        if (!GcodeSupportRules.AcceptsAny(key, read.Value, accepted))
        {
            r.Add(SupportRuleEval.Config(key, read.Value, row));
        }
    }


    /// <summary>非负有限数放行（<c>u1tco_prime_flow</c>）；缺键按缺失判，读不出、负数或非有限数判不支持。</summary>
    private static void JudgeNonNegative(ConfigView view, string key, string row, List<SupportReason> r)
    {
        ConfigRead<string> read = view.GetText(key);
        if (!read.IsOk)
        {
            SupportRuleEval.MissingSubject(key, row, r);
            return;
        }

        if (!double.TryParse(read.Value.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v)
            || !double.IsFinite(v) || v < 0)
        {
            r.Add(SupportRuleEval.Config(key, read.Value, row));
        }
    }

    private static string[] BuildTextKeys()
    {
        var keys = new List<string>();
        foreach ((string key, _, _) in KeyRows)
        {
            keys.Add(key);
        }

        keys.Add("print_sequence");
        keys.Add("enable_prime_tower");
        keys.AddRange(OptimizerSwitchKeys);
        keys.AddRange(NoPercentKeys);
        keys.Add(ZHopWhenPrimeKey);
        keys.Add(DeltaTemperatureKey);
        keys.AddRange([WallTypeKey, RibLengthKey, RibWidthKey, SpacingKey, ConeAngleKey, FilamentTypeKey]);
        keys.AddRange([WipeTowerFilamentKey, "nozzle_diameter", "filament_diameter", "filament_is_mixed"]);
        keys.AddRange([Pipeline.Stages.WrappingDetection.SwitchKey, Pipeline.Stages.WrappingArea.Key]); // 缠绕检测禁区有效时出塔
        keys.AddRange([FilamentRetractToolchangeKey, RetractToolchangeKey]); // 闸门打开后才读
        keys.Add(U1tcoSwitches.ShortToolchangeRetractKey); // 换头回抽封顶开关，共用取法读它
        return [.. keys];
    }
}
