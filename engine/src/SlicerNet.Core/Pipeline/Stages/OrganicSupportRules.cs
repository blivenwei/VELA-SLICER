using System;
using System.Collections.Generic;
using System.Globalization;
using SlicerNet.Core.Config;

namespace SlicerNet.Core.Pipeline.Stages;

/// <summary>
/// 有机树放开前的 P2 R1 判定行。只在有机树生成可达（<see cref="Support.SupportStage.OrganicLive"/>）时由 <see cref="SlicingSupportRules"/> 求值、读键并入 P2 声明；
/// 门槛期间不求值、不读键，现有作业的读集与报告不变。开关打开时未实现的写法 / 选项一律在这里判 R1 回退，不留到 P6s / P7 以内部错误（70）结束。
/// 读不出的键按命中（fail-closed，值 <c>(unreadable)</c>）；缺键按 <see cref="SupportRuleEval.MissingSubject"/>。
/// </summary>
internal static class OrganicSupportRules
{
    private const string Slc = "S-SLC-001 9.4; S-SUP-001 2";
    private const string Unreadable = "(unreadable)";

    /// <summary>
    /// 打印机能力标志与 U1 默认值（<c>nonDefault</c> 的基准为 U1
    /// 默认链文件）。<c>support_parallel_printheads</c>、<c>support_chamber_temp_control</c>、<c>support_cooling_filter</c>
    /// 只供界面，libslic3r 切片不读，不再判。<c>support_multi_bed_types</c>、<c>support_air_filtration</c> 照原版实现后不再判：前者只开床型与耗材床温检查，后者只管排气扇指令。
    /// </summary>
    internal static readonly (string Key, string Default)[] CapabilityFlags =
    [
        ("support_object_skip_flush", "0"),
    ];

    /// <summary>本表读的键（文本读取）；只在 <see cref="Support.SupportStage.OrganicLive"/> 时并入 P2 声明。</summary>
    internal static IReadOnlyList<string> Keys { get; } = BuildKeys();

    private static string[] BuildKeys()
    {
        var keys = new List<string>
        {
            "support_type", "support_style", "support_top_z_distance", "support_interface_top_layers",
            "support_filament", "support_interface_filament", "nozzle_diameter", "support_line_width", "line_width", "initial_layer_line_width",
            "enable_prime_tower", "extruder_layer_height",
            "tree_support_branch_angle_organic", "tree_support_angle_slow", "tree_support_branch_diameter_angle", "tree_support_branch_diameter_organic",
            "tree_support_tip_diameter", "tree_support_wall_count", "tree_support_top_rate", "layer_height", "initial_layer_print_height",
            "support_base_pattern", "support_interface_pattern", "support_interface_loop_pattern", "support_nozzle_diameter", "support_base_material",
            "support_interface_material", "filament_type", "filament_soluble",
            "independent_support_layer_height", "thick_bridges",
        };
        foreach ((string k, string _) in CapabilityFlags)
        {
            keys.Add(k);
        }

        return [.. keys];
    }

    /// <summary>求值（只在 <see cref="Support.SupportStage.OrganicLive"/> 时由调用方调用）。打印机能力标志一行不以支撑生效为前提（<c>nonDefault</c>），其余行都以
    /// <c>support_active</c> 为前提。</summary>
    internal static void Judge(ConfigView view, SupportInputs inputs, List<SupportReason> r)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(r);
        bool active = SlicingSupportRules.SupportActive(view, inputs);
        if (active)
        {
            JudgeActive(view, inputs, r);
        }

        foreach ((string key, string d) in CapabilityFlags)
        {
            ConfigRead<string> t = view.GetText(key);
            if (t.Status == ReadStatus.Missing)
            {
                SupportRuleEval.MissingSubject(key, "PRINTER_CAPABILITY_FLAG." + key, r, ("default", d));
            }
            else if (!t.IsOk || !SupportRuleEval.ValueEquals(t.Value.Trim(), d))
            {
                r.Add(SupportRuleEval.Config(key, t.IsOk ? t.Value : Unreadable, "PRINTER_CAPABILITY_FLAG." + key, ("default", d)));
            }
        }
    }

    private static void JudgeActive(ConfigView view, SupportInputs inputs, List<SupportReason> r)
    {
        bool normalType = view.GetText("support_type") is { IsOk: true } type && type.Value.Trim() is "normal(auto)" or "normal(manual)";
        bool organic = SlicingSupportRules.ResolvesOrganic(view, inputs);
        bool classic = SlicingSupportRules.ResolvesClassic(view, inputs);

        // 普通支撑与有机树照原版熨烫顶部接触，经典树原版不熨烫（照读不起作用）。

        // 树类 max_bridge_length > 0 照原版去桥（OverhangDetection）；普通支撑看 bridge_no_support（NormalContacts）。

        JudgeRestriction(view, inputs, r);

        // 照原版，同步层高时支撑换料走无塔换刀。
        // 无塔多耗材的自由层高同样照原版：离网格的只有支撑的层上照常走无塔换刀。

        // SUPPORT_MT_LAYER_HEIGHT（nonDefault：任一元素不是数值 0）：有机树与经典树（无筏）照原版放开，支撑在物体细层网格上生成，落在合层跳过的细层上的
        // 支撑层升为只有支撑的输出层（P6s OutputLayerPlanner.WithSupport）〔Lix：Print.cpp 只拒螺旋、界面壳、互锁梁与变层高〕。
        // 普通支撑与开支撑时有筏仍判 R1：原版在物体所用头设独立层高时整体不出。只筏（不开支撑、无强制支撑层）照原版放开。
        bool treeOnFine = (organic && !SlicingSupportRules.OrganicRaftOnly(view, inputs)) || classic;
        bool raft = view.GetText("raft_layers") is not { IsOk: true } rl || !SupportRuleEval.TryPlainNumber("raft_layers", rl.Value.Trim(), out double rv) || rv != 0;
        bool raftOnly = raft && view.GetText("enable_support") is { IsOk: true } es && es.Value.Trim() is "0" or "false"
            && view.GetText("enforce_support_layers") is { IsOk: true } ef && SupportRuleEval.TryPlainNumber("enforce_support_layers", ef.Value.Trim(), out double fv) && fv == 0;
        if ((!treeOnFine || raft) && !raftOnly && Read(view, "extruder_layer_height", "SUPPORT_MT_LAYER_HEIGHT", r) is string elh)
        {
            foreach (string e in SupportRuleEval.Elements(elh))
            {
                if (!SupportRuleEval.TryPlainNumber("extruder_layer_height", e.Trim(), out double v) || v != 0)
                {
                    r.Add(SupportRuleEval.Config("extruder_layer_height", elh, "SUPPORT_MT_LAYER_HEIGHT"));
                    break;
                }
            }
        }

        if (organic)
        {
            JudgeTreeRange(view, r);
        }

        // 普通支撑独有的判定行全部撤销：去桥 bridge_no_support、阈值角 0 的重叠模式照原版出件。

        // support_interface_loop_pattern 照原版。与 flush_into_infill / flush_into_objects 同用照原版改派，与混色槽同用同样照原版。

        if (inputs.MachineDockZoneYMinNm is null)
        {
            r.Add(SupportRuleEval.Reason("config", "machine_dock_zone_missing", "toolchange.dock_zone_y_min_mm", "MACHINE_PROFILE_MISSING.dock_zone_y_min_mm"));
        }
    }

    /// <summary>
    /// SUPPORT_RESTRICTION_REFUSED（R1，原版拒切）〔Lix Print.cpp〕：限定喷嘴直径而没有一个头的喷嘴相符，或显式的基体 / 界面耗材喷嘴不符；
    /// 限定材料而没有耗材通过，或显式耗材不通过。跟随当前而各头喷嘴不同时原版只告警（P6s 发 <c>W-SUP-003</c>），不在这里判。
    /// </summary>
    private static void JudgeRestriction(ConfigView view, SupportInputs inputs, List<SupportReason> r)
    {
        const string code = "SUPPORT_RESTRICTION_REFUSED";
        string? sf = Read(view, "support_filament", code, r, Problem("support_filament"));
        string? si = Read(view, "support_interface_filament", code, r, Problem("support_interface_filament"));
        string? nozzles = Read(view, "nozzle_diameter", code, r, Problem("nozzle_diameter"));
        Support.SupportRestriction? restriction = Support.SupportRestriction.Read(view, inputs.FilamentHeads, out string? unreadable);
        if (unreadable is not null)
        {
            r.Add(SupportRuleEval.Config(unreadable, Unreadable, code, ("reason", unreadable + " cannot be read")));
            return;
        }

        if (restriction is null || sf is null || si is null || nozzles is null)
        {
            return;
        }

        // 大于耗材数的照原版收回到耗材 1（同 SupportConfig）；读不成整数的由其他行判。
        int Configured(string text) =>
            int.TryParse(SupportRuleEval.Elements(text)[0].Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int f) && f > 0
                ? (f > restriction.FilamentCount ? 1 : f) : 0;
        int baseFilament = Configured(sf), interfaceFilament = Configured(si);
        if (restriction.NozzleMm > 0)
        {
            string nd = view.GetText("support_nozzle_diameter").Value?.Trim() ?? Unreadable;
            if (!restriction.AnyHeadMatches(nozzles))
            {
                r.Add(SupportRuleEval.Config("support_nozzle_diameter", nd, "SUPPORT_RESTRICTION_REFUSED.no_nozzle"));
                return;
            }

            if (restriction.NozzleMismatch(baseFilament))
            {
                r.Add(SupportRuleEval.Config("support_filament", sf, "SUPPORT_RESTRICTION_REFUSED.base_nozzle"));
                return;
            }

            if (restriction.NozzleMismatch(interfaceFilament))
            {
                r.Add(SupportRuleEval.Config("support_interface_filament", si, "SUPPORT_RESTRICTION_REFUSED.interface_nozzle"));
                return;
            }
        }

        foreach (bool interfaceRole in (bool[])[false, true])
        {
            string material = interfaceRole ? restriction.InterfaceMaterial : restriction.BaseMaterial;
            if (material.Length == 0)
            {
                continue;
            }

            if (restriction.Resolve(interfaceRole) == 0)
            {
                r.Add(interfaceRole
                    ? SupportRuleEval.Config("support_interface_material", material, "SUPPORT_RESTRICTION_REFUSED.no_interface_material")
                    : SupportRuleEval.Config("support_base_material", material, "SUPPORT_RESTRICTION_REFUSED.no_base_material"));
                return;
            }

            int configured = interfaceRole ? interfaceFilament : baseFilament;
            if (configured > 0 && !restriction.Passes(configured, interfaceRole))
            {
                r.Add(interfaceRole
                    ? SupportRuleEval.Config("support_interface_filament", si, "SUPPORT_RESTRICTION_REFUSED.interface_material")
                    : SupportRuleEval.Config("support_filament", sf, "SUPPORT_RESTRICTION_REFUSED.base_material"));
                return;
            }
        }
    }

    /// <summary>SUPPORT_TREE_PARAM_RANGE：树支撑参数读不出，或 <c>tree_support_top_rate</c> ≤ 0（尖端间距无定义，原版以它作除数）。只报第一处。区间外的值照原版收回、不判。</summary>
    private static void JudgeTreeRange(ConfigView view, List<SupportReason> r)
    {
        string? Hit()
        {
            string? Num(string key, out double v, bool percentOk = false)
            {
                v = 0;
                ConfigRead<string> t = view.GetText(key);
                if (!t.IsOk)
                {
                    return t.Status == ReadStatus.Missing ? null : key + "=" + Unreadable;
                }

                string e = SupportRuleEval.Elements(t.Value)[0].Trim();
                return SupportRuleEval.TryNumber(e, out v, out bool pct) && (percentOk || !pct) ? null : key + "=" + Unreadable;
            }

            // 区间外的值照原版收回（SupportParameters.Derive 与 Lix TreeSupportCommon.hpp 同一做法），不再判不支持；层高 0.08～0.3、壁数 0～2 的第一期范围同撤。读不出照旧判（原版同样加载失败）。
            foreach (string key in (string[])["tree_support_branch_angle_organic", "tree_support_angle_slow", "tree_support_branch_diameter_angle",
                "tree_support_branch_diameter_organic", "tree_support_tip_diameter", "tree_support_wall_count"])
            {
                if (Num(key, out _, percentOk: true) is string unreadable)
                {
                    return unreadable;
                }
            }

            if (Num("tree_support_top_rate", out double rate, percentOk: true) is string u8)
            {
                return u8;
            }

            return rate <= 0 ? "tree_support_top_rate=" + Fmt(rate) : null;
        }

        if (Hit() is string value)
        {
            r.Add(SupportRuleEval.Reason("config", "tree_param_out_of_range", value, "SUPPORT_TREE_PARAM_RANGE.range"));
        }
    }

    /// <summary>
    /// 键的文本；缺键按 <see cref="SupportRuleEval.MissingSubject"/>、读不出按命中（值 <c>(unreadable)</c>），两者都返回 null。
    /// <paramref name="row"/> 为判定行号，<paramref name="args"/> 为该行模板中 <c>{value}</c> 以外的参数。
    /// </summary>
    private static string? Read(ConfigView view, string key, string row, List<SupportReason> r, params Messages.MessageArg[] args)
    {
        ConfigRead<string> t = view.GetText(key);
        if (t.IsOk)
        {
            return t.Value;
        }

        if (t.Status == ReadStatus.Missing)
        {
            SupportRuleEval.MissingSubject(key, row, r, args);
        }
        else
        {
            r.Add(SupportRuleEval.Config(key, Unreadable, row, args));
        }

        return null;
    }

    /// <summary>SUPPORT_RESTRICTION_REFUSED 的 <c>{reason}</c>：限定判定要读的键缺失或读不出。</summary>
    private static Messages.MessageArg Problem(string key) => ("reason", key + " has no value or cannot be read");


    private static string Fmt(double v) => FormattableString.Invariant($"{v}");
}
