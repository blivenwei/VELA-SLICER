using System;
using System.Collections.Generic;
using System.Linq;
using SlicerNet.Core.Config;
using SlicerNet.Core.Model;
using SlicerNet.Core.Pipeline;
using SlicerNet.Core.Pipeline.Stages;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.GCode;

/// <summary>
/// P2 的 G-code 写出器静态判定表。行序同判定表；每个键至多一条原因。全部键按文本读取，<see cref="TypedKeys"/> 为空。
/// 4 个耗材覆盖键（抬升高于 / 低于、额外回填 / 换料额外回填）已由写出器照原版按耗材生效，这里只按其余各行判写法。
/// </summary>
internal sealed class GcodeSupportRules : ISupportRules, ISupportWarnings
{
    public const string ModuleIdValue = "GC";

    private const string Gc = "S-GC-001";

    internal static readonly string[] KnownZHopTypes = ["Auto Lift", "Slope Lift", "Normal Lift", "Spiral Lift"];

    /// <summary><see cref="U1DefaultChain"/> 尚无、缺失判定要用的键（逐字转写自 U1 默认工程配置；测试逐键核对）。并入 <see cref="U1DefaultChain"/> 后删去。</summary>
    private static readonly Row[] RowsArray = BuildRows();

    /// <summary>专用风扇键：−1（不用 / 跟随）或 0～100 的整数。</summary>
    internal static readonly string[] SpecialFanKeys = ["initial_layer_fan_speed", "internal_bridge_fan_speed", "support_material_interface_fan_speed", "ironing_fan_speed"];

    /// <summary>
    /// 写出器尚未读取的 I 类键与其 U1 预设值（测试逐键核对）。取非默认值即判 <c>WRITER_KEY_PENDING</c>（不静默忽略用户设置；比规格严）。写出器实现某键时从本表删去。
    /// 比较：值的每个元素（<c>nil</c> 只与 <c>nil</c> 相同）与默认值 <see cref="SupportRuleEval.ValueEquals"/>；键缺失按本行判；不可解析判不支持。
    /// 豁免（不在本表）：<c>sparse_infill_density</c>、<c>line_width</c>、<c>resolution</c>。三键已按用户值生效，写出器缺的只是少回抽的区域判定与抬升用悬垂区、螺旋段数，
    /// 现状偏保守；纳入则改填充密度或线宽的作业全被拒。<c>resolution</c> ≤ 0 仍由 <c>TRAVEL_LIFT_GEOMETRY</c> 判定。
    /// </summary>
    internal static readonly (string Key, string Default)[] WriterPendingKeys =
    [
    ];

    private const string Safety = "SAFETY_KEY_PENDING";
    private const string Pending = "KEY_PENDING";

    internal enum SafetyScope
    {
        Whole,
        Head,
        Filament,
    }

    /// <summary>
    /// 原版会照用而本引擎尚未实现、忽略会危及机器的键与其 U1 预设值（<c>SAFETY_KEY_PENDING</c>，红线）：取非默认值或读不出即回退原版。
    /// 已照原版实现的键不在表中；实现某键时从本表删去并撤对应判定行。安全集合是"对本作业在原版中不起作用"，不是"等于缺省"：
    /// <c>filament_printable</c> 不在表中，原版只对 BBL 机型检查，U1 工程常写 15。
    /// </summary>
    internal static readonly PendingKey[] SafetyPendingKeys =
    [
    ];

    /// <summary>
    /// 原版照用、本引擎尚未实现、忽略会改变输出的其余键与其 U1 预设值（<c>KEY_PENDING</c>）：取非默认值或读不出即回退原版。只在某开关打开时起作用的子键不另列，由该开关的行兜住。
    /// 带生效前提的行只在原版对本作业会用到该键时判（<see cref="PendingGates"/>）。本引擎自己的 <c>u1tco_*</c> 开关不在此列：取非默认值已由读入阶段判 <c>CONFIG_UNSUPPORTED</c>。
    /// 实现某键时从本表删去并撤对应判定行。
    /// </summary>
    internal static readonly PendingKey[] OtherPendingKeys =
    [
        // 已照原版实现：single_extruder_multi_material_priming（与分道塔同开时照 Core 退回经典塔）、printer_technology、printer_structure、extruder_max_nozzle_count
        // （SLA 为 P1 前置条件错误 E-SLC-PRINTER-TECHNOLOGY，喷嘴簇使手动映射中所用耗材换头为 R2 NOZZLE_COUNT_MANUAL_REMAP）、split_wall_adjust。
    ];

    /// <summary>
    /// 待实现键表的一项：键、U1 预设值、范围、原因码（行号为 <c>{Code}.{Key}</c>）、可选的生效前提（<see cref="PendingGates"/>）。
    /// 前提为假时该键在原版对本作业不起作用，不判；按耗材 / 按头的行逐元素问前提（元素号为耗材号或头号），整键行问一次（元素号 -1）。
    /// </summary>
    internal sealed record PendingKey(string Key, string Default, SafetyScope Scope, string Code, PendingGate? Active = null);

    /// <summary>待实现键的生效前提：本作业该键在原版会不会起作用。读不出的前提一律当作"起作用"（照判，回退）。</summary>
    internal delegate bool PendingGate(ConfigView view, PendingJob job, int element);

    /// <summary>判前提用的作业信息：P1 生效映射、用到的头与耗材（升序）。</summary>
    internal sealed record PendingJob(FilamentMap Map, IReadOnlyList<int> UsedHeads, IReadOnlyList<int> UsedFilaments);

    /// <summary>待实现键的生效前提："安全集合 = 原版对本作业不起作用"，不是"等于预设值"。各条注明原版出处（Lix libslic3r）。</summary>
    internal static class PendingGates
    {
        /// <summary>前提读的键（声明为文本键）。</summary>
        internal static readonly string[] Keys =
        [
            "enable_pre_heating", "enable_wrapping_detection", "enable_prime_tower", "wipe_tower_type", "timelapse_type",
            "wipe_tower_no_sparse_layers", "ooze_prevention", "preheat_time", "single_extruder_multi_material", "extruder_layer_height",
        ];

        internal static PendingGate On(string key) => (view, _, _) => MaybeOn(view.GetText(key));

        /// <summary>某元素大于 <paramref name="limit"/>（读不出算真）：喷嘴簇 GCode.cpp <c>&gt; 1</c>；平滑 GCode.cpp <c>&gt; 0</c>。</summary>
        /// <summary>键读不出或（去空白后）等于 <paramref name="value"/>：只有该取值在原版起作用。</summary>
        internal static PendingGate Is(string key, string value) =>
            (view, _, _) => view.GetText(key) is not { IsOk: true } t || t.Value.Trim() == value;

        internal static PendingGate AnyAbove(string key, double limit) => (view, _, _) => Above(view.GetText(key), limit);

        private static bool MaybeOn(ConfigRead<string> v) => !v.IsOk || !AllElements(v.Value, false, e => !SubstituteBool(e));

        private static bool MaybeOff(ConfigRead<string> v) => !v.IsOk || !AllElements(v.Value, false, SubstituteBool);

        private static bool Above(ConfigRead<string> v, double limit)
        {
            if (!v.IsOk)
            {
                return true;
            }

            foreach (string e in TrimmedElements(v.Value))
            {
                if (!double.TryParse(e, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double x) || x > limit)
                {
                    return true;
                }
            }

            return false;
        }
    }

    // 须在上两表之后：静态字段按文本顺序初始化。
    /// <summary>抬升高度键（须先于 <see cref="TextKeysArray"/> 初始化）（<c>Z_HOP_INVALID</c>）与是否允许 nil（耗材覆盖键）。</summary>
    internal static readonly (string Key, bool AllowNil)[] LiftKeys =
    [
        ("z_hop", false), ("filament_z_hop", true), ("retract_lift_above", false), ("retract_lift_below", false),
        ("filament_retract_lift_above", true), ("filament_retract_lift_below", true),
    ];

    /// <summary>
    /// 原 N 类行的键（PERCENT_NOT_ACCEPTED 已撤销，不再成行；须先于 <see cref="TextKeysArray"/> 初始化）：本模块与 P2 其他判定仍按文本读其中一部分
    /// （第 0 层速度、喷嘴直径、温度、抬升键等），照旧整组声明为文本键，读取声明不随判定行变化。
    /// </summary>
    internal static readonly string[] PercentReadKeys =
    [
        "filament_diameter", "filament_max_volumetric_speed", "outer_wall_speed", "inner_wall_speed",
        "sparse_infill_speed", "internal_solid_infill_speed", "top_surface_speed", "gap_infill_speed", "bridge_speed",
        "support_speed", "support_interface_speed", "initial_layer_speed", "initial_layer_infill_speed", "travel_speed",
        "travel_speed_z", "slow_down_layer_time", "slow_down_min_speed", "default_acceleration", "initial_layer_acceleration",
        "travel_acceleration", "outer_wall_acceleration", "inner_wall_acceleration", "top_surface_acceleration",
        "machine_max_acceleration_extruding", "machine_max_acceleration_travel", "machine_max_acceleration_x", "machine_max_acceleration_y", // _x / _y 由写出器封顶
        "retraction_length", "retraction_speed", "deretraction_speed", "retraction_minimum_travel",
        "retract_restart_extra", "retract_restart_extra_toolchange", "retract_length_toolchange", "wipe_distance", "z_hop",
        "retract_lift_above", "retract_lift_below",
        "filament_retraction_length", "filament_retraction_speed", "filament_deretraction_speed", "filament_retraction_minimum_travel",
        "filament_retract_restart_extra", "filament_retract_restart_extra_toolchange", "filament_retract_length_toolchange",
        "filament_wipe_distance", "filament_z_hop", "filament_retract_lift_above", "filament_retract_lift_below", "fan_cooling_layer_time",
        "cool_plate_temp", "eng_plate_temp", "graphic_effect_plate_temp", "hot_plate_temp", "supertack_plate_temp",
        "textured_cool_plate_temp", "textured_plate_temp",
        "cool_plate_temp_initial_layer", "eng_plate_temp_initial_layer", "graphic_effect_plate_temp_initial_layer", "hot_plate_temp_initial_layer", // 逐件打印
        "supertack_plate_temp_initial_layer", "textured_cool_plate_temp_initial_layer", "textured_plate_temp_initial_layer",
        "nozzle_temperature", "nozzle_temperature_initial_layer", "nozzle_temperature_range_high", "nozzle_diameter", "nozzle_height",
    ];

    internal static readonly string[] JerkKeys = ["default_jerk", "outer_wall_jerk", "inner_wall_jerk", "infill_jerk", "top_surface_jerk", "initial_layer_jerk", "travel_jerk"];
    // 上一行须在 TextKeysArray 之前（静态字段按文本次序初始化，BuildTextKeys 读它）。

    private static readonly string[] TextKeysArray = BuildTextKeys();

    /// <summary>行的种类。</summary>
    internal enum Kind
    {
        /// <summary>量纲为绝对量（mm、mm/s、mm/s²、mm³/s、°C、s）：任一元素带 % 即不支持。</summary>
        NoPercent,

        /// <summary>可写成基准键的百分比：本键带 % 时，基准键每个元素须为不带 % 的非零数。</summary>
        PercentOfBase,

        /// <summary>抬升方式：每个元素为已知值（覆盖键另允许 nil）。</summary>
        ZHopTypes,

        ValueIn,

        /// <summary>擦嘴回抽比例：每个元素为 0～100 的百分数或数值（覆盖键另允许 nil）；缺键按原版缺省 0% 放行。</summary>
        PercentRange,
    }

    /// <summary>判定表的一行（数据）。</summary>
    /// <param name="Key">键名。</param>
    /// <param name="Kind">谓词种类。</param>
    /// <param name="Id">消息号（点号之前为原因码）。</param>
    /// <param name="Accepted"><see cref="Kind.ValueIn"/> 的支持值；<see cref="Kind.PercentOfBase"/> 时为基准键（1 个）。</param>
    /// <param name="AllowNil">元素 <c>nil</c>（不覆盖）视为支持。</param>
    /// <param name="Clause">规格条款。</param>
    internal readonly record struct Row(string Key, Kind Kind, string Id, string[] Accepted, bool AllowNil, string Clause);

    public string ModuleId => ModuleIdValue;

    public IReadOnlyList<string> TypedKeys { get; } =
        ["nozzle_temperature", "nozzle_temperature_initial_layer", "nozzle_temperature_range_high", RangeLowKey, .. CoolingNumberKeys.Select(k => k.Key), .. CoolingIntegerKeys,
        .. ShrinkKeys, .. BedTemperatureKeys, "supertack_plate_temp_initial_layer"];

    internal static readonly string[] BedTemperatureKeys = [.. Macro.BedTypeTable.SupportedBedTypes.Select(b => Macro.BedTypeTable.TryGetKeys(b, out string k, out _) ? k : throw new InvalidOperationException(b))];

    public IReadOnlyList<string> TextKeys => TextKeysArray;

    /// <summary>判定表（按求值顺序）。</summary>
    internal static IReadOnlyList<Row> Rows => RowsArray;

    /// <summary>
    /// 收缩补偿因取值不同而未施加时（全部耗材与 U_all 上都不一致）照原版告警 <c>W-SLC-SHRINK-MISMATCH</c>（OrcaSlicer Print.cpp），照切、不缩放。
    /// 有读不出或超范围的值时由 <c>FILAMENT_SHRINK</c> 回退，不告警。
    /// </summary>
    public IEnumerable<(Pipeline.Warnings.WarningCode Code, Messages.MessageText Message)> Warnings(SupportJudgeContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var w = new List<(Pipeline.Warnings.WarningCode, Messages.MessageText)>();
        if (JerkWarning(context.View) is { } jerk)
        {
            w.Add(jerk);
        }

        if (context.Inputs.EffectiveFilamentMap is not { } map)
        {
            return w;
        }

        w.AddRange(BedTypeNotes(context.View, map, context.Inputs.UsedFilamentsAll));

        // P1 已求出判定时用它（带尺寸校准表时整板收缩率由 P1 决定；不带表时是同一函数在同一输入上的结果），否则另求。
        ShrinkCompensation.Decision d = context.Inputs.ShrinkDecided ?? ShrinkCompensation.Decide(context.View, map, context.Inputs.UsedFilamentsAll, context.Inputs.FilamentHeads.Count);
        if (d.ProblemKey is null && d.Mismatch)
        {
            w.Add((SlicingWarnings.ShrinkMismatch, Messages.MessageTable.Text("W-SLC-SHRINK-MISMATCH")));
        }

        return w;
    }

    /// <summary>
    /// 原版 <c>Print::validate</c> 的加加速度告警（<c>check_extruder(0)</c>：各键取第 0 个元素），照切：
    /// <c>default_jerk</c>、<c>outer_wall_jerk</c>、<c>inner_wall_jerk</c> 任一为 1 时发 <c>W-SLC-JERK-LOW</c>；否则 <c>default_jerk</c> &gt; 0 时，
    /// 按 <see cref="JerkKeys"/> 的次序取第一个大于 min(<c>machine_max_jerk_x</c>, <c>machine_max_jerk_y</c>)（第 0 个元素）的键发 <c>W-SLC-JERK-CAPPED</c>。至多一条。
    /// U1 为 Klipper，原版的 Marlin 结点偏差豁免不适用。读不出的值不告警。
    /// </summary>
    private static (Pipeline.Warnings.WarningCode, Messages.MessageText)? JerkWarning(ConfigView view)
    {
        double? First(string key)
        {
            ConfigRead<string> t = view.GetText(key);
            if (!t.IsOk)
            {
                return null;
            }

            string e = t.Value.Split(',')[0].Trim();
            return SupportRuleEval.TryPlainNumber(key, e, out double v) && double.IsFinite(v) ? v : null;
        }

        double? dj = First("default_jerk");
        double? outer = First("outer_wall_jerk");
        double? inner = First("inner_wall_jerk");
        if (dj == 1 || outer == 1 || inner == 1)
        {
            string key = outer == 1 ? "outer_wall_jerk" : inner == 1 ? "inner_wall_jerk" : "default_jerk";
            return (SlicingWarnings.JerkLow, Messages.MessageTable.Text("W-SLC-JERK-LOW." + key));
        }

        if (!(dj > 0) || First("machine_max_jerk_x") is not double jx || First("machine_max_jerk_y") is not double jy)
        {
            return null;
        }

        double max = Math.Min(jx, jy);
        foreach (string key in JerkKeys)
        {
            if (First(key) > max)
            {
                return (SlicingWarnings.JerkCapped, Messages.MessageTable.Text("W-SLC-JERK-CAPPED." + key));
            }
        }

        return null;
    }

    public IEnumerable<SupportReason> Judge(SupportJudgeContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var r = new List<SupportReason>();
        foreach (Row row in RowsArray)
        {
            if (row.Key == Pipeline.Stages.SequentialPrint.Key
                && (Pipeline.Stages.SequentialPrint.ActsAsByLayer(context.View, context.Inputs) || Pipeline.Stages.SequentialPrint.Applies(context.View, context.Inputs)))
            {
                continue; // 只有一个可打印实例：照原版按逐层写出；多于一个时逐件写出，本步范围由 SupportRules 判
            }

            JudgeRow(context.View, row, r);
        }

        FilamentMap map = context.Inputs.EffectiveFilamentMap
            ?? throw new InvalidOperationException("P2 needs the effective filament map from P1 (R-0069; R-0076 S-1)");
        // NOZZLE_TEMP_ABOVE_RANGE 已撤销（原版切片不比较 range_high，机器侧由固件 max_temp 兜底）；BELOW（冷挤出）属 B 类保留。
        // BELOW（< 170 °C）切片前不判：照写出件，打印前由校验器 V-B.3 按固件 170 °C 拦（上传、开打、导出照拦）。
        JudgeCooling(context.View, map, context.Inputs.UsedFilamentsAll, r);
        JudgeShrink(context, map, r);
        // 悬垂风扇两键（overhang_fan_threshold / fan_speedup_overhangs）不判 COOLING_KEY_INVALID：缺键或写法不对照原版取缺省 95% /
        // 替换布尔（WriterSettingsBuilder 同口径）。
        JudgeNonIdentityMixedHeads(context, map, r);
        JudgeSameHead(context, map, r);
        JudgeLiftHeights(context.View, r);
        JudgeV01mFanKeys(context.View, context.Inputs.UsedFilamentsAll, r);
        JudgeWriterOptions(context.View, context.UsedHeads, r);
        JudgeWriterPendingKeys(context.View, r);
        var job = new PendingJob(map, context.UsedHeads, context.Inputs.UsedFilamentsAll);
        JudgePendingKeys(context.View, SafetyPendingKeys, job, r);
        JudgePendingKeys(context.View, OtherPendingKeys, job, r);
        JudgeFirstLayerSpeedsNonZero(context.View, r);
        JudgeBedTypeFilaments(context.View, map, context.Inputs.UsedFilamentsAll, r);
        return r;
    }

    /// <summary>
    /// 低温冷打钢板（<c>curr_bed_type</c> = Supertack Plate）拦切（<c>BED_TYPE_FILAMENT_REFUSED</c>）〔官方 2.4.1 Plater.cpp 22820–22903
    /// <c>get_cold_plate_compat_state</c> / <c>is_plate_blocked_by_cold_plate</c>，D-BED-001〕：U_all 中凡 <c>supertack_plate_temp</c> 或
    /// <c>supertack_plate_temp_initial_layer</c> ≤ 0 的耗材（值取该耗材所在头变体的槽位）按升序全部列出，报一条。读不出的值不判。
    /// 其他床型床温为 0 时官方 U1（非 Bambu 机）不拦、照切（官方 Print.cpp 1985 只对 Bambu 机拦）。
    /// </summary>
    private static void JudgeBedTypeFilaments(ConfigView view, FilamentMap map, IReadOnlyList<int> usedAll, List<SupportReason> r)
    {
        ConfigRead<string> bed = view.GetText("curr_bed_type");
        if (!bed.IsOk || !string.Equals(bed.Value, CoolSteelBedType, StringComparison.Ordinal))
        {
            return;
        }

        if (CoolSteelRefusedLabels(view, map, usedAll) is { } labels)
        {
            // 官方句 "The Cool Steel Plate is not recommended for %1%. ..."，%1% 为 "[槽号] 耗材预设名" 以 ", " 相连（Plater.cpp 270–298）。
            r.Add(SupportRuleEval.Config("curr_bed_type", bed.Value, "BED_TYPE_FILAMENT_REFUSED", ("filaments", labels)));
        }
    }

    /// <summary>低温冷打钢板时 U_all 中冷打钢板床温 ≤ 0 的耗材名单（官方 <c>format_filament_slot_list</c>）；不是冷打钢板或没有这类耗材时 null。</summary>
    private static string? CoolSteelRefusedLabels(ConfigView view, FilamentMap map, IReadOnlyList<int> usedAll)
    {
        ConfigRead<string> bed = view.GetText("curr_bed_type");
        if (!bed.IsOk || !string.Equals(bed.Value, CoolSteelBedType, StringComparison.Ordinal))
        {
            return null;
        }

        int[] bad = [.. usedAll.Where(f => SupertackZero(view, map, f))];
        return bad.Length > 0 ? FilamentLabels(view, map, bad) : null;
    }

    /// <summary>
    /// 热床与耗材的切片前判定（D-BED-001）：低温冷打钢板拦切（<c>BED_TYPE_FILAMENT_REFUSED</c>）与四条提示（<c>W-BED-001</c>–<c>004</c>），与 P2 的
    /// <see cref="Judge"/> / <see cref="Warnings"/> 同一函数、同一输入，供应用在改设置时即时显示（官方 2.4.1 <c>sync_cold_plate_notification</c> 与
    /// <c>notify_filament_compatibility_after_apply</c>，Plater.cpp 22905–22970、13388–13430）。没有生效耗材映射时两者皆空。
    /// </summary>
    internal static (Messages.MessageText? Refusal, IReadOnlyList<(Pipeline.Warnings.WarningCode Code, Messages.MessageText Message)> Notes) BedTypeCheck(ConfigView view, SupportInputs inputs)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(inputs);
        if (inputs.EffectiveFilamentMap is not { } map)
        {
            return (null, []);
        }

        Messages.MessageText? refusal = CoolSteelRefusedLabels(view, map, inputs.UsedFilamentsAll) is { } labels
            ? Messages.MessageTable.Text("BED_TYPE_FILAMENT_REFUSED", ("filaments", labels))
            : null;
        return (refusal, [.. BedTypeNotes(view, map, inputs.UsedFilamentsAll)]);
    }

    /// <summary>Cool Steel Plate（U1 上的叫法；通用机叫 Cool Plate (SuperTack)）的 <c>curr_bed_type</c> 值。</summary>
    internal const string CoolSteelBedType = "Supertack Plate";

    /// <summary>官方 <c>format_filament_slot_list</c>：每个耗材写 "[槽号] 预设名"（槽号从 1 起），以 ", " 相连；预设名读不出时写 unknown。</summary>
    private static string FilamentLabels(ConfigView view, FilamentMap map, IEnumerable<int> filaments) =>
        string.Join(", ", filaments.Select(f =>
        {
            ConfigRead<string> name = view.GetFilamentElementText("filament_settings_id", f, HeadOf(map, f));
            string shown = name.IsOk ? Unquote(name.Value) : string.Empty;
            return "[" + (f + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) + "] " + (shown.Length == 0 ? "unknown" : shown);
        }));

    private static string Unquote(string text) => text.Length >= 2 && text[0] == '"' && text[^1] == '"' ? text[1..^1] : text;

    /// <summary>该耗材的冷打钢板床温（非首层或首层）有一个读得出且 ≤ 0（官方 <c>t_first &lt;= 0 || t_other &lt;= 0</c>）。</summary>
    private static bool SupertackZero(ConfigView view, FilamentMap map, int f) =>
        ((string[])["supertack_plate_temp", "supertack_plate_temp_initial_layer"]).Any(key =>
            view.GetFilamentNumber(key, f, HeadOf(map, f)) is { IsOk: true } t && !t.Value.IsPercent && t.Value.Value <= 0);

    /// <summary>
    /// 官方 2.4.1 的热床与耗材提示（照切，只提示）〔<c>FilamentHotBedNozzleRules.cpp</c> 553–626 与随包规则
    /// <c>resources/profiles/Snapmaker/filament/filament_hot_bed_nozzles.json</c>（btPEI：support PLA、warning TPU；btGESP：support PLA、TPU）；
    /// 提示句与先后 <c>Plater.cpp</c> 13388–13430；冷打钢板的 TPU 句 Plater.cpp 22876–22945〕。材料类型按子串、不分大小写比较
    /// （冷打钢板的 TPU 照官方比整串）；U_all 中读不出类型的耗材跳过。
    /// </summary>
    internal static IEnumerable<(Pipeline.Warnings.WarningCode Code, Messages.MessageText Message)> BedTypeNotes(ConfigView view, FilamentMap map, IReadOnlyList<int> usedAll)
    {
        ConfigRead<string> bed = view.GetText("curr_bed_type");
        var notes = new List<(Pipeline.Warnings.WarningCode, Messages.MessageText)>();
        if (!bed.IsOk || usedAll.Count == 0)
        {
            return notes;
        }

        var types = new List<(int Filament, string Type)>();
        foreach (int f in usedAll)
        {
            ConfigRead<string> t = view.GetFilamentElementText("filament_type", f, HeadOf(map, f));
            string type = t.IsOk ? Unquote(t.Value) : string.Empty;
            if (type.Length != 0)
            {
                types.Add((f, type));
            }
        }

        static bool Has(string type, string token) => type.Contains(token, StringComparison.OrdinalIgnoreCase);
        switch (bed.Value)
        {
            case "Graphic Effect Plate":
                if (types.Exists(x => !Has(x.Type, "PLA") && !Has(x.Type, "TPU")))
                {
                    notes.Add((SlicingWarnings.BedGraphicEffect, Messages.MessageTable.Text("W-BED-001")));
                }

                break;
            case "High Temp Plate":
                bool tpu = types.Exists(x => Has(x.Type, "TPU"));
                if (!tpu && types.Exists(x => !Has(x.Type, "PLA")))
                {
                    notes.Add((SlicingWarnings.BedSmoothPeiNotPla, Messages.MessageTable.Text("W-BED-002")));
                }

                if (tpu)
                {
                    notes.Add((SlicingWarnings.BedSmoothPeiTpu, Messages.MessageTable.Text("W-BED-003")));
                }

                break;
            case CoolSteelBedType:
                int[] tpuSlots = [.. types.Where(x => x.Type == "TPU").Select(x => x.Filament)];
                if (tpuSlots.Length > 0 && !usedAll.Any(f => SupertackZero(view, map, f)))
                {
                    notes.Add((SlicingWarnings.BedCoolSteelTpu, Messages.MessageTable.Text("W-BED-004", ("filaments", FilamentLabels(view, map, tpuSlots)))));
                }

                break;
        }

        return notes;
    }

    internal static readonly (string Key, double Min, bool Open, double Max, string Range)[] CoolingNumberKeys =
    [
        ("slow_down_min_speed", 0, false, double.PositiveInfinity, "must be >= 0"), // 0 = 按比例拉伸、不设下限（照原版）
        ("fan_min_speed", 0, false, 100, "must be within 0..100"),
        ("fan_max_speed", 0, false, 100, "must be within 0..100"),
        ("additional_cooling_fan_speed", 0, false, 100, "must be within 0..100"),
        ("overhang_fan_speed", 0, false, 100, "must be within 0..100"),
        ("slow_down_layer_time", 0, false, double.PositiveInfinity, "must be >= 0"),
        ("fan_cooling_layer_time", 0, false, double.PositiveInfinity, "must be >= 0"),
    ];

    /// <summary>冷却键缺键时取的原版缺省（Lix PrintConfig.cpp 各键 set_default_value）。</summary>
    internal static readonly IReadOnlyDictionary<string, double> CoolingDefaults = new Dictionary<string, double>(StringComparer.Ordinal)
    {
        ["slow_down_min_speed"] = 10,
        ["fan_min_speed"] = 20,
        ["fan_max_speed"] = 100,
        ["additional_cooling_fan_speed"] = 0,
        ["overhang_fan_speed"] = 100,
        ["slow_down_layer_time"] = 5,
        ["fan_cooling_layer_time"] = 60,
        ["close_fan_the_first_x_layers"] = 1,
        ["full_fan_speed_layer"] = 0,
        ["initial_layer_fan_speed"] = -1,
        ["internal_bridge_fan_speed"] = -1,
        ["support_material_interface_fan_speed"] = -1,
        ["ironing_fan_speed"] = -1,
        ["part_cooling_fan_min_pwm"] = 0,
    };

    /// <summary>布尔值读不出时原版的替换（Lix Config.cpp → ConfigHelpers::enum_looks_like_true_value）：0 / 1 照读，其余不分大小写为 enabled / on 时真。</summary>
    internal static bool SubstituteBool(string text)
    {
        string v = text.Trim();
        return v switch
        {
            "1" or "true" => true,
            "0" or "false" => false,
            _ => v.Equals("enabled", StringComparison.OrdinalIgnoreCase) || v.Equals("on", StringComparison.OrdinalIgnoreCase),
        };
    }

    internal static readonly string[] CoolingIntegerKeys = ["close_fan_the_first_x_layers", "full_fan_speed_layer"];

    /// <summary>
    /// 冷却键的合法范围：对 U_all 中每个耗材 f（升序），按键序逐键判定；每个键至多一条原因（第一个违例耗材）。
    /// 值按 f 所在头的变体取槽位；缺省、nil、不可解析、百分比写法视为不合法；缺键取原版缺省（<see cref="CoolingDefaults"/>，均在范围内，不判）。原因值为该键的整串原文。
    /// <c>slow_down_min_speed</c> = 0 照原版走"按比例拉伸"分支，只拒负值。
    /// </summary>
    private static void JudgeCooling(ConfigView view, FilamentMap map, IReadOnlyList<int> usedAll, List<SupportReason> r)
    {
        foreach ((string key, double min, bool open, double max, string range) in CoolingNumberKeys)
        {
            foreach (int f in usedAll)
            {
                ConfigRead<ConfigNumberValue> read = view.GetFilamentNumber(key, f, HeadOf(map, f));
                if (read.Status == ReadStatus.Missing)
                {
                    continue;
                }

                string? why = read.Status != ReadStatus.Ok ? "value is " + read.Status.ToString().ToLowerInvariant()
                    : read.Value.IsPercent ? "a percentage is not accepted"
                    : !double.IsFinite(read.Value.Value) || (open ? read.Value.Value <= min : read.Value.Value < min) || read.Value.Value > max
                        ? "value " + range
                    : null;
                if (why is not null)
                {
                    r.Add(CoolingReason(view, key, "COOLING_KEY_INVALID." + key, f, why));
                    break;
                }
            }
        }

        foreach (string key in CoolingIntegerKeys)
        {
            bool fullFan = key == "full_fan_speed_layer";
            foreach (int f in usedAll)
            {
                ConfigRead<int> read = view.GetFilamentInt(key, f, HeadOf(map, f));
                if (read.Status == ReadStatus.Missing)
                {
                    continue;
                }

                string? why = read.Status != ReadStatus.Ok ? "value is not a whole number (" + read.Status.ToString().ToLowerInvariant() + ")"
                    : fullFan && read.Value != 0 ? "full_fan_speed_layer " + read.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) + " is not 0; the ramp rule is pending GC1-P13"
                    : read.Value < 0 ? read.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) + " is negative"
                    : null;
                if (why is not null)
                {
                    r.Add(fullFan && read.Status == ReadStatus.Ok
                        ? CoolingReason(view, key, "FULL_FAN_SPEED_LAYER", f, why)
                        : CoolingReason(view, key, "COOLING_KEY_INVALID." + key, f, why));
                    break;
                }
            }
        }
    }

    internal static readonly string[] OverhangFanThresholds = ["0%", "10%", "25%", "50%", "75%", "95%"];

    /// <summary>
    /// 冷却键不合法一行的补键，原因码 <c>COOLING_KEY_INVALID</c>：<see cref="SpecialFanKeys"/>（按耗材：第 f 个元素即耗材 f，1 个元素对全部耗材有效）
    /// U_all 中每个耗材的元素须为 −1 或 0～100 的整数，缺省按本行判、元素不足或不可解析判不合法；<c>part_cooling_fan_min_pwm</c>（标量）须为 0～100 的数（不带 %）。
    /// <c>full_fan_speed_layer</c> 的"非负整数"由 <see cref="JudgeCooling"/> 判定（≠ 0 另判 <c>FULL_FAN_SPEED_LAYER</c>）。
    /// </summary>
    private static void JudgeV01mFanKeys(ConfigView view, IReadOnlyList<int> usedAll, List<SupportReason> r)
    {
        foreach (string key in SpecialFanKeys)
        {
            ConfigRead<string> t = view.GetText(key);
            if (t.Status == ReadStatus.Missing)
            {
                continue; // 缺键取原版缺省 −1（CoolingDefaults）
            }

            string[] elements = t.IsOk ? TrimmedElements(t.Value) : [];
            foreach (int f in usedAll)
            {
                // 元素不足时照原版取第 0 个（与配置展开同一口径）；空向量仍判不合法。
                string? e = elements.Length == 0 ? null : f >= 0 && f < elements.Length ? elements[f] : elements[0];
                if (e is null || !SupportRuleEval.TryPlainNumber(key, e, out double v) || v != Math.Floor(v) || !(v == -1 || (v >= 0 && v <= 100)))
                {
                    r.Add(CoolingReason(view, key, "COOLING_KEY_INVALID." + key, f,
                        e is null ? "value is missing for this filament" : "value " + e + " is not -1 or a whole number within 0..100"));
                    break;
                }
            }
        }

        const string pwm = "part_cooling_fan_min_pwm";
        ConfigRead<string> p = view.GetText(pwm);
        // 缺键取原版缺省 0；负值写出器按 0（不设下限），不判。
        if (p.Status != ReadStatus.Missing && usedAll.Count > 0
            && !(p.IsOk && SupportRuleEval.TryPlainNumber(pwm, p.Value.Trim(), out double m) && m <= 100))
        {
            r.Add(SupportRuleEval.Config(pwm, p.IsOk && p.Value.Length > 0 ? p.Value : SupportRuleEval.MissingValue, "COOLING_KEY_INVALID.part_cooling_fan_min_pwm"));
        }
    }

    /// <summary>
    /// "G-code 写出的未实现选项"一行。按文本读取；键缺失按本行判，不可解析与越界同判。每键至多一条原因，值为整串原文：
    /// <c>wipe_on_loops</c>、<c>wipe_before_external_loop</c> 不是 0 / 1 时判 <c>WIPE_LOOP_OPTION</c>（这里判工艺层的值，物体 / 零件上改写时由 PER_PART_SETTINGS 拒绝，只会更严）；
    /// 用到的头的 <c>travel_slope</c> 不在 [1, 90]，或 <c>resolution</c> ≤ 0 ⇒ <c>TRAVEL_LIFT_GEOMETRY</c>。
    /// </summary>
    private static void JudgeWriterOptions(ConfigView view, IReadOnlyList<int> usedHeads, List<SupportReason> r)
    {
        ScalarRule(view, "wipe_on_loops", v => v is 0 or 1, "WIPE_LOOP_OPTION.wipe_on_loops", r); // 0 / 1 照原版实现，只拦读不出的值
        ScalarRule(view, "wipe_before_external_loop", v => v is 0 or 1, "WIPE_LOOP_OPTION.wipe_before_external_loop", r); // 0 / 1 照原版实现，只拦读不出的值

        HeadRule(view, "travel_slope", usedHeads, v => v >= 1 && v <= 90, "TRAVEL_LIFT_GEOMETRY.travel_slope", r);
        ScalarRule(view, "resolution", v => v > 0, "TRAVEL_LIFT_GEOMETRY.resolution", r);
    }

    private static void ScalarRule(ConfigView view, string key, Func<double, bool> ok, string row, List<SupportReason> r)
    {
        ConfigRead<string> t = view.GetText(key);
        if (t.Status == ReadStatus.Missing)
        {
            SupportRuleEval.MissingSubject(key, row, r);
            return;
        }

        if (!(t.IsOk && SupportRuleEval.TryPlainNumber(key, t.Value.Trim(), out double v) && double.IsFinite(v) && ok(v)))
        {
            r.Add(SupportRuleEval.Config(key, t.IsOk && t.Value.Length > 0 ? t.Value : SupportRuleEval.MissingValue, row));
        }
    }

    /// <summary>
    /// 按头 / 槽位键：对用到的每个头取头表元素（<see cref="ConfigView.GetHeadElementText"/>）。只有整键缺失（<see cref="ConfigView.GetText"/> 为 Missing）
    /// 按本行判缺键；键已设置而该头取不到元素（空向量覆盖、nil 槽、布局 B 选中缺值槽位）按不能解析判定。其余同 <see cref="ScalarRule"/>。
    /// </summary>
    private static void HeadRule(ConfigView view, string key, IReadOnlyList<int> usedHeads, Func<double, bool> ok, string row, List<SupportReason> r)
    {
        if (view.GetText(key).Status == ReadStatus.Missing)
        {
            SupportRuleEval.MissingSubject(key, row, r, ("index", null));
            return;
        }

        foreach (int h in usedHeads)
        {
            ConfigRead<string> e = view.GetHeadElementText(key, h);
            if (!(e.IsOk && SupportRuleEval.TryPlainNumber(key, e.Value.Trim(), out double v) && double.IsFinite(v) && ok(v)))
            {
                ConfigRead<string> t = view.GetText(key);
                r.Add(SupportRuleEval.Config(key, t.IsOk && t.Value.Length > 0 ? t.Value : SupportRuleEval.MissingValue, row,
                    ("index", (h + 1).ToString(System.Globalization.CultureInfo.InvariantCulture))));
                return;
            }
        }
    }

    private static void JudgeWriterPendingKeys(ConfigView view, List<SupportReason> r)
    {
        foreach ((string key, string d) in WriterPendingKeys)
        {
            ConfigRead<string> t = view.GetText(key);
            if (t.Status == ReadStatus.Missing)
            {
                SupportRuleEval.MissingSubject(key, "WRITER_KEY_PENDING." + key, r, ("default", d));
                continue;
            }

            if (!t.IsOk || !AllElements(t.Value, false, e => IsNil(d) ? IsNil(e) : !IsNil(e) && SupportRuleEval.ValueEquals(key, e, d)))
            {
                r.Add(SupportRuleEval.Config(key, t.IsOk && t.Value.Length > 0 ? t.Value : SupportRuleEval.MissingValue, "WRITER_KEY_PENDING." + key, ("default", d)));
            }
        }
    }

    internal const string CrossingWallKey = "reduce_crossing_wall";

    internal const string CrossingDetourKey = "max_travel_detour_distance";

    /// <summary>
    /// 待实现键表的判定：生效前提（<see cref="PendingKey.Active"/>）为假时不判；整键缺失时原版取其定义缺省（<see cref="OriginalDefault"/>），与默认值相同即不起作用、不判，否则按本行判；
    /// 读不出、或（按范围）整键每个元素 / 某个用到的头 / 某个用到的耗材（按其所在头取变体）的元素不等于默认值即判，每键至多一条。
    /// <c>extruder_printable_height</c> 的 <c>nil</c>（可空键未覆盖）视同默认。
    /// </summary>
    private static void JudgePendingKeys(ConfigView view, PendingKey[] table, PendingJob job, List<SupportReason> r)
    {
        foreach ((string key, string d, SafetyScope scope, string code, PendingGate? active) in table)
        {
            if (scope == SafetyScope.Whole && active is not null && !active(view, job, -1))
            {
                continue;
            }

            string row = code + "." + key.ToLowerInvariant(); // 行号后缀只用小写：machine_bed_mass_Y
            ConfigRead<string> t = view.GetText(key);
            if (t.Status == ReadStatus.Missing)
            {
                if (OriginalDefault(key) is not { } o || !SafetyValueEquals(key, o, d))
                {
                    SupportRuleEval.MissingSubject(key, row, r, Defaulted(scope, d, null));
                }

                continue;
            }

            string value = t.IsOk && t.Value.Length > 0 ? t.Value : SupportRuleEval.MissingValue;
            if (!t.IsOk)
            {
                r.Add(SupportRuleEval.Config(key, value, row, Defaulted(scope, d, null)));
                continue;
            }

            int bad = -2;
            switch (scope)
            {
                case SafetyScope.Whole:
                    bool same = d.Length == 0 ? SafetyValueEquals(key, t.Value.Trim(), d) : AllElements(t.Value, false, e => SafetyValueEquals(key, e, d));
                    bad = same ? -2 : -1;
                    break;
                case SafetyScope.Head:
                    foreach (int h in job.UsedHeads)
                    {
                        if (active is not null && !active(view, job, h))
                        {
                            continue;
                        }

                        // 可空键的 nil 槽位读作 Missing，与空向量缺元素分不开：只在整串每个元素都是 nil 或默认值时放行 Missing（空向量须判）。
                        ConfigRead<string> e = view.GetHeadElementText(key, h);
                        bool ok = e.IsOk
                            ? !IsNil(e.Value.Trim()) && SafetyValueEquals(key, e.Value.Trim(), d)
                            : e.Status == ReadStatus.Missing && key == "extruder_printable_height" && AllNilOrDefault(key, t.Value, d);
                        if (!ok)
                        {
                            bad = h;
                            break;
                        }
                    }

                    break;
                case SafetyScope.Filament:
                    foreach (int f in job.UsedFilaments)
                    {
                        if (active is not null && !active(view, job, f))
                        {
                            continue;
                        }

                        // 按耗材所在头取变体（布局 B）：默认工程 enable_pressure_advance = 0,1,0,1,… 对所选变体为 0。
                        ConfigRead<string> e = view.GetFilamentElementText(key, f, HeadOf(job.Map, f));
                        if (!e.IsOk || !SafetyValueEquals(key, e.Value.Trim(), d))
                        {
                            bad = f;
                            break;
                        }
                    }

                    break;
            }

            if (bad != -2)
            {
                r.Add(SupportRuleEval.Config(key, value, row, Defaulted(scope, d, bad >= 0 ? bad : null)));
            }
        }
    }

    /// <summary>
    /// 缺键时原版用的定义缺省（<see cref="LixDefaults"/>）。<c>extruder_printable_area</c> 的缺省 <c>ConfigOptionPointsGroups{}</c> 为空（Lix PrintConfig.cpp），
    /// 生成器只取字面量缺省，表中没有它，在此补上。其余表中没有的键返回 null（照判）。
    /// </summary>
    private static string? OriginalDefault(string key) =>
        LixDefaults.TryGet(key, out LixDefaults.Entry e) ? e.Default : key == "extruder_printable_area" ? "" : null;

    private static bool AllNilOrDefault(string key, string text, string d)
    {
        string[] elements = TrimmedElements(text);
        return elements.Length > 0 && Array.TrueForAll(elements, e => IsNil(e) || SafetyValueEquals(key, e, d));
    }

    private static Messages.MessageArg[] Defaulted(SafetyScope scope, string d, int? index)
    {
        var args = new List<Messages.MessageArg>(2);
        if (d.Length > 0)
        {
            args.Add(("default", d));
        }

        if (scope != SafetyScope.Whole)
        {
            args.Add(("index", index is int i ? (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) : null));
        }

        return [.. args];
    }

    private static bool SafetyValueEquals(string key, string text, string d)
    {
        // 整数、布尔键只认默认值原文："3.0"、"0e0" 等写法判读不出。
        if (KeyRegistry.Find(key) is { Type: ConfigValueType.IntNumber or ConfigValueType.Bool })
        {
            return string.Equals(text, d, StringComparison.Ordinal);
        }

        int x = d.IndexOf('x', StringComparison.Ordinal);
        if (x < 0)
        {
            return SupportRuleEval.ValueEquals(key, text, d);
        }

        int y = text.IndexOf('x', StringComparison.Ordinal);
        return y > 0 && SupportRuleEval.ValueEquals(text[..y], d[..x]) && SupportRuleEval.ValueEquals(text[(y + 1)..], d[(x + 1)..]);
    }

    /// <summary>
    /// 第 0 层两个速度键 <c>initial_layer_speed</c>、<c>initial_layer_infill_speed</c> 取 0 判不支持，原因码 <c>SPEED_ZERO_NO_VOLUMETRIC</c>：
    /// 首几层过渡的 v₀ 取这两个键的原始值，不经体积上限换算，故不得为 0。
    /// 任一元素（含未用头的槽位，偏严）为数值 0 即判；缺失、不可解析由读取阶段处理，不在此判。每键至多一条。
    /// </summary>
    private static void JudgeFirstLayerSpeedsNonZero(ConfigView view, List<SupportReason> r)
    {
        foreach (string key in (string[])["initial_layer_speed", "initial_layer_infill_speed"])
        {
            ConfigRead<string> t = view.GetText(key);
            if (t.Status == ReadStatus.Missing)
            {
                SupportRuleEval.MissingSubject(key, "SPEED_ZERO_NO_VOLUMETRIC." + key, r, ("index", null));
            }
            else if (t.IsOk && Array.FindIndex(TrimmedElements(t.Value), e => !IsNil(e) && SupportRuleEval.TryPlainNumber(key, e, out double v) && v == 0) is int zero and >= 0)
            {
                r.Add(SupportRuleEval.Config(key, t.Value, "SPEED_ZERO_NO_VOLUMETRIC." + key, ("index", (zero + 1).ToString(System.Globalization.CultureInfo.InvariantCulture))));
            }
        }
    }

    /// <summary>收缩补偿两键（<c>FILAMENT_SHRINK</c>）。</summary>
    internal static readonly string[] ShrinkKeys = ShrinkCompensation.Keys;

    /// <summary>
    /// 收缩补偿（<c>FILAMENT_SHRINK</c>）：非 100% 的值照收并缩放几何（P1 第二遍），超高检查另有收缩补偿一支（P2 超高）。
    /// 仍回退原版的情形：某耗材的值读不出或超出 50–150（原版 validate 拒切）。取值不同而不缩放时只告警（<see cref="Warnings"/>）。
    /// 整键缺失取原版缺省 100%。每次至多一条（第一个违例的键与耗材），值为该键的整串原文。
    /// </summary>
    private static void JudgeShrink(SupportJudgeContext context, FilamentMap map, List<SupportReason> r)
    {
        ShrinkCompensation.Decision d = ShrinkCompensation.Decide(context.View, map, context.Inputs.UsedFilamentsAll, context.Inputs.FilamentHeads.Count);
        if (d.ProblemKey is string key)
        {
            // 键在而为空串、元素缺失等读不出的情形照样回退。
            ConfigRead<string> text = context.View.GetText(key);
            r.Add(SupportRuleEval.Config(key, text.IsOk && text.Value.Length > 0 ? text.Value : SupportRuleEval.MissingValue, "FILAMENT_SHRINK." + key,
                ("index", (d.ProblemFilament + 1).ToString(System.Globalization.CultureInfo.InvariantCulture))));
        }
    }

    private static SupportReason CoolingReason(ConfigView view, string key, string row, int f, string why)
    {
        ConfigRead<string> text = view.GetText(key);
        string value = text.IsOk && text.Value.Length > 0 ? text.Value : SupportRuleEval.MissingValue;
        return SupportRuleEval.Config(key, value, row, ("index", (f + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)), ("problem", why));
    }

    /// <summary>
    /// 用到的耗材中有 f 的生效头 ≠ f（非恒等），且所用各头的 <c>nozzle_diameter</c> 或喷头变体（布局 B 的所选变体）不全相同时，判不支持，
    /// 原因码 <c>FILAMENT_MAP_NONIDENTITY_MIXED_HEADS</c>，值为生效映射文本（头号从 1 起）。生效头取 P1 的 <see cref="SupportInputs.EffectiveFilamentMap"/>，判定集合为 U_all。
    /// 某头的喷嘴直径取不到或不可解析时按"不全相同"处理（拿不准即不支持）。
    /// </summary>
    private static void JudgeNonIdentityMixedHeads(SupportJudgeContext context, FilamentMap fmap, List<SupportReason> r)
    {
        // 选头用 P1 生效映射、判定集合用 U_all。
        var heads = new int[fmap.Count];
        for (int f = 0; f < heads.Length; f++)
        {
            heads[f] = fmap.ToolOf(new FilamentId(f)).Value;
        }

        bool nonIdentity = false;
        var usedHeads = new SortedSet<int>();
        foreach (int f in context.Inputs.UsedFilamentsAll)
        {
            int h = f >= 0 && f < heads.Length ? heads[f] : -1;
            nonIdentity |= h != f;
            usedHeads.Add(h);
        }

        if (!nonIdentity || usedHeads.Count < 2)
        {
            return;
        }

        ConfigRead<string> nozzle = context.View.GetText("nozzle_diameter");
        string[] nozzles = nozzle.IsOk ? TrimmedElements(nozzle.Value) : [];
        IReadOnlyList<string?> variants = context.View.ConfigForSupportScan().SelectedVariants;
        double? firstD = null;
        string? firstV = null;
        bool first = true;
        bool mixed = false;
        foreach (int h in usedHeads)
        {
            double? d = h >= 0 && ElementFor(nozzles, h) is string t && SupportRuleEval.TryNumber(t, out double v, out _) ? v : null;
            string? variant = h >= 0 && h < variants.Count ? variants[h] : null;
            if (d is null)
            {
                mixed = true;
                break;
            }

            if (first)
            {
                (firstD, firstV, first) = (d, variant, false);
            }
            else if (d != firstD || !string.Equals(variant, firstV, StringComparison.Ordinal))
            {
                mixed = true;
                break;
            }
        }

        if (mixed)
        {
            var map = new System.Text.StringBuilder();
            for (int f = 0; f < heads.Length; f++)
            {
                map.Append(f > 0 ? "," : "").Append((heads[f] + 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
            }

            r.Add(SupportRuleEval.Config("filament_map", map.ToString(), "FILAMENT_MAP_NONIDENTITY_MIXED_HEADS"));
        }
    }

    /// <summary>
    /// 同头多耗材（<c>FILAMENT_MAP_SAME_HEAD</c>，B 类）：按 P1 生效映射，U_all 中有两个以上耗材映射到同一物理头时判不支持，每个这样的头一条，值为生效映射文本。
    /// U1 一个头只装一卷料，同头即按别的耗材的温度与回抽挤出头里那卷料；换刀模型也以一头一料为前提。原版照切（单头换料机型上的正常用法）。没用到的耗材同头不判。
    /// 耗材数不多于头数时 P1 已把同头映射换成按耗材号的物理头（照原版），本条只剩耗材多于头数的映射。
    /// 本盘所用耗材多于头数时不判（D-CFG-003 0.5 第 9 节，负责人 12-15"照原版照切"）：Snapmaker Orca 2.4.1 照耗材号写 T 号、温度与换刀，
    /// 开打时两个耗材共用一头；用户无从"给每个耗材各派一头"。自动分配也不判（原版不看映射，物理头由开打时定；P1 已尽量各派一头）。
    /// 本条只剩手动分配、所用耗材不多于头数、却把其中两个分到同一头的情形（用户可改分配或改用自动分配）。
    /// </summary>
    private static void JudgeSameHead(SupportJudgeContext context, FilamentMap fmap, List<SupportReason> r)
    {
        if (context.Inputs.UsedFilamentsAll.Where(f => f >= 0 && f < fmap.Count).Distinct().Count() > context.View.HeadCount
            || context.View.GetText("filament_map_mode") is not { IsOk: true, Value: "Manual" })
        {
            return;
        }

        var byHead = new SortedDictionary<int, SortedSet<int>>();
        foreach (int f in context.Inputs.UsedFilamentsAll)
        {
            if (f < 0 || f >= fmap.Count)
            {
                continue; // 头号未知另由 PART_HEAD_UNKNOWN 判
            }

            int h = fmap.ToolOf(new FilamentId(f)).Value;
            if (!byHead.TryGetValue(h, out SortedSet<int>? list))
            {
                byHead[h] = list = [];
            }

            list.Add(f);
        }

        string? mapText = null;
        foreach ((int head, SortedSet<int> filaments) in byHead)
        {
            if (filaments.Count < 2)
            {
                continue;
            }

            if (mapText is null)
            {
                var map = new System.Text.StringBuilder();
                for (int f = 0; f < fmap.Count; f++)
                {
                    map.Append(f > 0 ? "," : "").Append((fmap.ToolOf(new FilamentId(f)).Value + 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
                }

                mapText = map.ToString();
            }

            var names = new System.Text.StringBuilder();
            foreach (int f in filaments)
            {
                names.Append(names.Length > 0 ? ", " : "").Append((f + 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
            }

            r.Add(SupportRuleEval.Config("filament_map", mapText, "FILAMENT_MAP_SAME_HEAD",
                ("filaments", names.ToString()), ("head", (head + 1).ToString(System.Globalization.CultureInfo.InvariantCulture))));
        }
    }

    /// <summary>
    /// 抬升键无效（<c>Z_HOP_INVALID</c>）：每个元素须为可解析的有限数（覆盖键另允许 nil）；负值照原版收。
    /// 查全部元素而不只 U_all 所在头的元素，只会多拒（fail-closed）。带 % 的值照原版按数读。读不到（缺键）不在本条：缺省链给出 U1 值。
    /// </summary>
    private static void JudgeLiftHeights(ConfigView view, List<SupportReason> r)
    {
        foreach ((string key, bool nil) in LiftKeys)
        {
            ConfigRead<string> read = view.GetText(key);
            if (read.IsOk
                && !AllElements(read.Value, nil, e => SupportRuleEval.TryPlainNumber(key, e, out double v) && double.IsFinite(v)))
            {
                // 负值照原版（抬升量 ≤ 0 即不抬，写出端收回到 0；上下限照比）；只剩读不出。
                r.Add(SupportRuleEval.Config(key, read.Value, "Z_HOP_INVALID"));
            }
        }
    }

    internal const string RangeLowKey = "nozzle_temperature_range_low";

    /// <summary>
    /// 逻辑耗材 <paramref name="f"/>（0 起）的按耗材数值键：按 f 所在头（P1 生效映射 <paramref name="map"/>）的变体取槽位，与写出器构造设置同一条读取路径。
    /// 读不到、不可解析或写成百分比时为 null。键须列在 <see cref="TypedKeys"/> 中。
    /// </summary>
    internal static double? FilamentNumber(ConfigView view, FilamentMap map, string key, int f)
    {
        ArgumentNullException.ThrowIfNull(view);
        ConfigRead<ConfigNumberValue> v = view.GetFilamentNumber(key, f, HeadOf(map, f));
        return v.Status == ReadStatus.Ok && !v.Value.IsPercent && double.IsFinite(v.Value.Value) ? v.Value.Value : null;
    }

    internal static int HeadOf(FilamentMap map, int f)
    {
        ArgumentNullException.ThrowIfNull(map);
        return map.ToolOf(new FilamentId(f)).Value;
    }

    /// <summary>按喷头展开的键（如 <c>nozzle_diameter</c>）的第 h 个元素；1 个元素适用于全部头。不要用于按耗材 / 槽位的键（见 <see cref="FilamentNumber"/>）。</summary>
    private static string? ElementFor(string[] elements, int head) =>
        elements.Length == 1 ? elements[0] : head >= 0 && head < elements.Length ? elements[head] : null;

    private static Messages.MessageArg[] RowArgs(in Row row) =>
        row.Kind == Kind.PercentOfBase ? [("base", row.Accepted[0])] : [];

    private static void JudgeRow(ConfigView view, in Row row, List<SupportReason> r)
    {
        ConfigRead<string> read = view.GetText(row.Key);
        if (row.Kind == Kind.PercentRange && read.Status == ReadStatus.Missing)
        {
            return;
        }

        if (!read.IsOk)
        {
            // 本行 subject 缺键即按本行判。
            SupportRuleEval.MissingSubject(row.Key, row.Id, r, RowArgs(row));
            return;
        }

        string text = read.Value;
        switch (row.Kind)
        {
            case Kind.NoPercent:
                if (AnyPercent(text))
                {
                    r.Add(SupportRuleEval.Config(row.Key, text, row.Id, RowArgs(row)));
                }

                break;
            case Kind.PercentOfBase:
                if (AnyPercent(text) && !BaseUsable(view, row.Accepted[0], ConfigView.ZeroBaseIsZero(row.Key)))
                {
                    r.Add(SupportRuleEval.Config(row.Key, text, row.Id, RowArgs(row)));
                }

                break;
            case Kind.ZHopTypes:
                if (!AllElements(text, row.AllowNil, e => Array.IndexOf(KnownZHopTypes, e) >= 0))
                {
                    r.Add(SupportRuleEval.Config(row.Key, text, row.Id, RowArgs(row)));
                }

                break;
            case Kind.ValueIn:
                if (!AcceptsAny(row.Key, text, row.Accepted))
                {
                    r.Add(SupportRuleEval.Config(row.Key, text, row.Id, RowArgs(row)));
                }

                break;
            case Kind.PercentRange:
                if (!AllElements(text, row.AllowNil, e => SupportRuleEval.TryNumber(e, out double v, out _) && v >= 0 && v <= 100))
                {
                    r.Add(SupportRuleEval.Config(row.Key, text, row.Id, RowArgs(row)));
                }

                break;
            default:
                throw new InvalidOperationException("unknown rule kind");
        }
    }

    /// <summary>值文本的元素（<see cref="SupportRuleEval.Elements"/>，去两侧空白）。</summary>
    internal static string[] TrimmedElements(string text)
    {
        string[] parts = SupportRuleEval.Elements(text);
        for (int i = 0; i < parts.Length; i++)
        {
            parts[i] = parts[i].Trim();
        }

        return parts;
    }

    internal static bool IsNil(string element) => string.Equals(element, "nil", StringComparison.Ordinal);

    /// <summary>任一非 nil 元素以 <c>%</c> 结尾。</summary>
    internal static bool AnyPercent(string text)
    {
        foreach (string e in TrimmedElements(text))
        {
            if (!IsNil(e) && e.EndsWith('%'))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool AllElements(string text, bool allowNil, Func<string, bool> ok)
    {
        foreach (string e in TrimmedElements(text))
        {
            if (allowNil && IsNil(e))
            {
                continue;
            }

            if (!ok(e))
            {
                return false;
            }
        }

        return true;
    }

    internal static bool AcceptsAny(string key, string text, string[] accepted)
    {
        foreach (string a in accepted)
        {
            if (SupportRuleEval.ValueEquals(key, text, a))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool AcceptsAny(string text, string[] accepted)
    {
        foreach (string a in accepted)
        {
            if (SupportRuleEval.ValueEquals(text, a))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 基准键每个元素都是可解析的数，且非零（基准键原版为浮点数组，带 % 照原版按数读）。
    /// <paramref name="zeroAllowed"/>：加速度四行基准为 0 时照原版按 0 处理、不报，只剩"基准读不出"。
    /// </summary>
    private static bool BaseUsable(ConfigView view, string baseKey, bool zeroAllowed)
    {
        ConfigRead<string> b = view.GetText(baseKey);
        return b.IsOk && AllElements(b.Value, false, e => SupportRuleEval.TryPlainNumber(baseKey, e, out double v) && (v != 0 || zeroAllowed));
    }

    private static Row[] BuildRows()
    {
        const string pct = Gc + " 9.2";
        var rows = new List<Row>();
        void NoPct(params string[] keys)
        {
            foreach (string k in keys)
            {
                rows.Add(new(k, Kind.NoPercent, "PERCENT_NOT_ACCEPTED", [], true, pct));
            }
        }

        void OfBase(string key, string baseKey) => rows.Add(new(key, Kind.PercentOfBase, "PERCENT_BASE_INVALID", [baseKey], true, pct));

        // 原版为浮点 / 整数（coFloat(s) / coInt(s)）的键带 % 照原版按数读，不再列 PERCENT_NOT_ACCEPTED 行；
        // 只留原版真接受百分数（coFloatsOrPercents）而写出器未实现百分数基准的四个悬垂速度键。
        // U1 校验器从 CONFIG_BLOCK 读取的五个浮点键照原版放开：生效值照原版取读到的数，配置块随之写数（ConfigLayering.SerializedNumbers）。
        NoPct("overhang_1_4_speed", "overhang_2_4_speed", "overhang_3_4_speed", "overhang_4_4_speed");
        OfBase("internal_bridge_speed", "bridge_speed");
        OfBase("initial_layer_travel_speed", "travel_speed");
        OfBase("initial_layer_travel_acceleration", "travel_acceleration");
        OfBase("sparse_infill_acceleration", "default_acceleration");
        OfBase("internal_solid_infill_acceleration", "default_acceleration");
        OfBase("bridge_acceleration", "outer_wall_acceleration");
        // wipe_speed 百分比照原版相对 travel_speed。
        rows.Add(new("z_hop_types", Kind.ZHopTypes, "Z_HOP_TYPE", [], false, Gc + " §6, 3.4.5"));
        rows.Add(new("filament_z_hop_types", Kind.ZHopTypes, "Z_HOP_TYPE", [], true, Gc + " §6, 3.4.1, 3.4.5"));

        rows.Add(new("use_firmware_retraction", Kind.ValueIn, "FIRMWARE_RETRACTION", ["0"], false, Gc + " §6, 3.4.1, 9.2"));
        // retract_before_wipe / retract_after_wipe（含耗材覆盖）照原版按比例分配擦嘴前、中、后回抽；只剩 0～100% 以外判不支持。
        rows.Add(new("retract_before_wipe", Kind.PercentRange, "RETRACT_BEFORE_WIPE", [], false, Gc + " 3.4.4, 9.2"));
        rows.Add(new("filament_retract_before_wipe", Kind.PercentRange, "RETRACT_BEFORE_WIPE", [], true, Gc + " 3.4.4, 9.2"));
        rows.Add(new("retract_after_wipe", Kind.PercentRange, "RETRACT_BEFORE_WIPE", [], false, Gc + " 3.4.4, 9.2"));
        rows.Add(new("filament_retract_after_wipe", Kind.PercentRange, "RETRACT_BEFORE_WIPE", [], true, Gc + " 3.4.4, 9.2"));
        rows.Add(new("print_sequence", Kind.ValueIn, "PRINT_SEQUENCE_BY_OBJECT.gc", ["by layer"], false, Gc + " §6, 9.2"));

        // spiral_mode 照原版放开：写出器读取并施加螺旋后处理，原版拒切的组合由 P2 SPIRAL_MODE_REFUSED 判。
        // 本引擎只写 Klipper 方言；原版按方言改写首层温度、M205、机器限值等，非 klipper 交原版。
        rows.Add(new("gcode_flavor", Kind.ValueIn, "GCODE_FLAVOR", ["klipper"], false, Gc + " 9.1, 9.2"));
        return [.. rows];
    }

    private static string[] BuildTextKeys()
    {
        var keys = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (Row row in RowsArray)
        {
            if (seen.Add(row.Key))
            {
                keys.Add(row.Key);
            }

            if (row.Kind == Kind.PercentOfBase && seen.Add(row.Accepted[0]))
            {
                keys.Add(row.Accepted[0]);
            }
        }

        foreach (string k in (string[])[.. PercentReadKeys, "overhang_fan_threshold", "fan_speedup_overhangs", .. SpecialFanKeys, "part_cooling_fan_min_pwm",
            "wipe_on_loops", "wipe_before_external_loop", "fan_speedup_time", "fan_kickstart", .. JerkKeys, "machine_max_jerk_x", "machine_max_jerk_y", "travel_slope", "resolution",
            .. WriterPendingKeys.Select(w => w.Key), .. SafetyPendingKeys.Select(w => w.Key), .. OtherPendingKeys.Select(w => w.Key), CrossingWallKey, CrossingDetourKey, .. PendingGates.Keys, .. LiftKeys.Select(x => x.Key), "curr_bed_type", "support_multi_bed_types", "filament_type", "filament_settings_id"])
        {
            if (seen.Add(k))
            {
                keys.Add(k);
            }
        }

        return [.. keys];
    }
}
