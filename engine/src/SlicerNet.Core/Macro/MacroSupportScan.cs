using System;
using System.Collections.Generic;
using System.Globalization;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Config;

namespace SlicerNet.Core.Macro;

/// <summary>One P2 not-supported reason of the macro layer. <see cref="Name"/> is the variable, function, key or template name hit;
/// <see cref="MessageId"/> is a support-table row or an S-MSG-001 <c>support_reason</c> entry.</summary>
public sealed record MacroSupportReason(string TemplateName, int Line, int Column, string Name, string MessageId, params Messages.MessageArg[] Args)
{
    public string Code => MessageId.IndexOf('.', StringComparison.Ordinal) is int dot and >= 0 ? MessageId[..dot] : MessageId;
}

/// <param name="UsedFilamentsAll">|U_all|（P1 <c>SupportInputs.UsedFilamentsAll</c> 的个数），供
/// <c>change_filament_gcode_blank_multi</c>；直接构造的测试可不填（0 = 不判该特征）。</param>
public sealed record MacroScanContext(IReadOnlyList<bool> FilamentUsed, bool HasPauseEvents = false, bool HasCustomGcodeEvents = false, int UsedFilamentsAll = 0);

/// <summary>P2 static scan: every non-empty template key is parsed and ALL branches are scanned for names and functions. One reason
/// per (code, name) and template, at its first occurrence. Never evaluates.</summary>
public static class MacroSupportScan
{
    private static readonly (string Key, InsertionPoint Point)[] ScalarKeys =
    [
        ("machine_start_gcode", InsertionPoint.MachineStart),
        ("machine_end_gcode", InsertionPoint.MachineEnd),
        ("before_layer_change_gcode", InsertionPoint.BeforeLayerChange),
        ("layer_change_gcode", InsertionPoint.LayerChange),
        ("change_filament_gcode", InsertionPoint.ChangeFilament),
        ("machine_pause_gcode", InsertionPoint.MachinePause),
        ("template_custom_gcode", InsertionPoint.TemplateCustom),
        ("time_lapse_gcode", InsertionPoint.TimeLapse),
        ("printing_by_object_gcode", InsertionPoint.PrintingByObject),
        ("change_extrusion_role_gcode", InsertionPoint.ChangeExtrusionRole),
        ("file_start_gcode", InsertionPoint.FileStart),
        ("process_change_extrusion_role_gcode", InsertionPoint.ChangeExtrusionRole),
    ];

    /// <summary>The template keys the writer evaluates at its insertion points, in byte order. A missing one is a
    /// <c>KEY_MISSING_NO_CONVENTION</c> reason: the writer would otherwise expand it as an empty template.</summary>
    internal static readonly string[] WriterTemplateKeys =
    [
        "before_layer_change_gcode", "change_filament_gcode", "filament_end_gcode", "filament_start_gcode", "layer_change_gcode",
        "machine_end_gcode", "machine_start_gcode",
    ];

    public const string StartGcodeEmptyCode = "START_GCODE_EMPTY";

    /// <summary>Subjects of <see cref="StartGcodeEmptyCode"/>: <c>START_GCODE_EMPTY.machine_start_gcode</c>, <c>START_GCODE_EMPTY.change_filament_gcode</c>.</summary>
    internal static readonly string[] StartGcodeEmptyKeys = ["machine_start_gcode", "change_filament_gcode"];

    /// <summary>
    /// <c>START_GCODE_EMPTY</c>：<c>machine_start_gcode</c> 为空白，或 <c>change_filament_gcode</c> 为空白且 |U_all| ≥ 2。两键缺省时按本行报，值 <c>(missing)</c>。
    /// 不展开宏、不检查内容是否含 G28 / M190 / M109（U1 默认模板就不含 G28 与 M190）。
    /// </summary>
    private static void StartGcodeEmpty(ExpandedConfig config, MacroScanContext context, List<MacroSupportReason> reasons)
    {
        foreach (string key in StartGcodeEmptyKeys)
        {
            EffectiveValue? v = config.Effective.Get(key);
            if (v is null)
            {
                reasons.Add(new MacroSupportReason(key, 0, 0, KeyMissing.MissingValue, StartGcodeEmptyCode + "." + key));
                continue;
            }

            // 开打模板为空白时不在切片前拒：原版在 Klipper 下照常出件、不另写加热；本引擎照常出文件，写出器报红色 W-GC-043（拦打印），校验器另按冷挤出拦。缺键照旧按本行报。
            bool multi = key != "machine_start_gcode" && context.UsedFilamentsAll >= 2;
            string text = v.IsUnparsed || v.Count == 0 ? string.Empty : v.Texts[0];
            if (multi && !v.IsUnparsed && IsBlankTemplate(text))
            {
                reasons.Add(new MacroSupportReason(key, 0, 0, text, StartGcodeEmptyCode + "." + key));
            }
        }
    }

    /// <summary>模板原文去掉 <c>;</c> 起到行尾的注释与全部空白之后是否为空串（不展开宏）。行界取换行、回车与字面 <c>\n</c>（U1 预设模板以字面 <c>\n</c> 存放换行）；先按行去注释再去空白，否则以注释开头的模板会整段被当作注释。</summary>
    internal static bool IsBlankTemplate(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        foreach (string line in text.Replace("\\n", "\n", StringComparison.Ordinal).Split('\n', '\r'))
        {
            int c = line.IndexOf(';', StringComparison.Ordinal);
            string code = c < 0 ? line : line[..c];
            foreach (char ch in code)
            {
                if (!char.IsWhiteSpace(ch))
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>Scans every template key of the combined configuration.</summary>
    public static IReadOnlyList<MacroSupportReason> Scan(MacroConfigScope config, MacroScanContext context)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(context);
        var reasons = new List<MacroSupportReason>();
        StartGcodeEmpty(config.Config, context, reasons);
        foreach (string key in WriterTemplateKeys)
        {
            // 写出器按插入点求值的模板键缺键即不支持（红线：开打模板缺省时写出器不另加热、等温、归零）。不按"空模板"放行。
            // 不可解析由配置层判。START_GCODE_EMPTY 两行的 subject 由该行报。
            if (config.Config.Effective.Get(key) is null && Array.IndexOf(StartGcodeEmptyKeys, key) < 0)
            {
                reasons.Add(new MacroSupportReason(key, 0, 0, KeyMissing.MissingValue, KeyMissing.Code));
            }
        }

        foreach ((string key, InsertionPoint point) in ScalarKeys)
        {
            string? text = TemplateText(config.Config, key, -1);
            ReachRule(key, point, text, config, context, reasons);
            if (!string.IsNullOrEmpty(text))
            {
                reasons.AddRange(ScanText(key, text, point, config, context));
            }
        }

        // 缠绕检测模板：开缠绕检测时写出器按延时摄影插入点求值，层变量之外只注入两个物理头号〔Lix 3bd21e04 GCode.cpp〕。
        if (WrappingOn(config) && TemplateText(config.Config, WrappingTemplateKey, -1) is { Length: > 0 } wrapping)
        {
            reasons.AddRange(ScanText(WrappingTemplateKey, wrapping, InsertionPoint.TimeLapse, config, context, wrappingDetection: true));
        }

        foreach ((string key, InsertionPoint point) in new[] { ("filament_start_gcode", InsertionPoint.FilamentStart), ("filament_end_gcode", InsertionPoint.FilamentEnd), ("filament_change_extrusion_role_gcode", InsertionPoint.ChangeExtrusionRole) })
        {
            for (int i = 0; i < context.FilamentUsed.Count; i++)
            {
                if (context.FilamentUsed[i] && TemplateText(config.Config, key, i) is { Length: > 0 } text)
                {
                    reasons.AddRange(ScanText(key + "[" + i.ToString(CultureInfo.InvariantCulture) + "]", text, point, config, context));
                }
            }
        }

        return Sort(reasons);
    }

    internal const string WrappingTemplateKey = "wrapping_detection_gcode";

    public static IReadOnlyList<MacroSupportReason> ScanText(string templateName, string text, InsertionPoint point, MacroConfigScope config, MacroScanContext context, bool wrappingDetection = false)
    {
        ArgumentNullException.ThrowIfNull(templateName);
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(context);
        var reasons = new List<MacroSupportReason>();
        MacroParseResult parsed = MacroParser.Parse(templateName, text);
        if (parsed.Diagnostic is { } d)
        {
            string id = d.Kind == MacroFailureKind.RegexOutsideSubset ? "MACRO_UNSUPPORTED_REGEX.parse" : "MACRO_PARSE.parse";
            reasons.Add(new MacroSupportReason(templateName, d.Line, d.Column, d.Code, id, ("detail", d.Message), Line(d.Line), Column(d.Column)));
            return reasons;
        }

        MacroTemplate t = parsed.Template!;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(string messageId, string name, SourcePos pos)
        {
            if (seen.Add(messageId + "\u0000" + name))
            {
                reasons.Add(new MacroSupportReason(templateName, pos.Line, pos.Column, name, messageId, Line(pos.Line), Column(pos.Column)));
            }
        }

        MacroCallScope scope = StaticScope(config, point, context, wrappingDetection);
        foreach (MacroReference r in t.References)
        {
            if (r.Kind == MacroReferenceKind.Function)
            {
                if (!MacroFunctions.IsImplemented(r.Name))
                {
                    Add(MacroCodes.UnsupportedFunc + ".function", r.Name, r.Pos);
                }

                continue;
            }

            if (r.Kind == MacroReferenceKind.Declaration || r.Name is "current_extruder" or "current_head" || !scope.TryLookup(r.Name, out MacroBinding b))
            {
                continue; // locals/globals and unknown names are not P2 matters
            }

            // 本引擎不提供的变量（MACRO_UNSUPPORTED_VAR）不在切片前静态判：照原版只在执行到时失败，永不执行的分支不报；
            // 执行到时求值照旧以"不支持"终止（MacroEvaluator），不写替身值。配置键不可用（_KEY / _VALUE）照旧静态判。
            if (b.Availability == MacroAvailability.Unsupported && (b.UnsupportedReason ?? MacroCodes.UnsupportedVar) != MacroCodes.UnsupportedVar)
            {
                string id = (b.UnsupportedReason ?? MacroCodes.UnsupportedVar) switch
                {
                    MacroCodes.UnsupportedVar => "MACRO_UNSUPPORTED_VAR.name",
                    MacroCodes.UnsupportedValue => "MACRO_UNSUPPORTED_VALUE.name",
                    _ => "MACRO_UNSUPPORTED_KEY.name",
                };
                Add(id, r.Name, r.Pos);
            }

            if (r.BareInScalarPosition && b.SubscriptClass == MacroSubscriptClass.Other && IsVector(r.Name, b))
            {
                Add("MACRO_VECTOR_UNSUBSCRIPTED.name", r.Name, r.Pos);
            }
        }

        // 换料模板没有换头行不拒切：单色原版不执行换料模板；多色时写出器照原版在模板之后补写 T{n} 并提示 W-TC-024。
        // 无塔换刀仍要模板自己的 T，由写出器报 E-TC-005.towerless_no_t。

        return Sort(reasons);
    }

    private static bool IsVector(string name, MacroBinding b) =>
        b.Availability == MacroAvailability.Available ? b.Value.Kind == MacroValueKind.Vector
            : MacroProvision.TryGet(name, out ProvisionEntry? e) && e!.Type is ProvisionType.FloatVector or ProvisionType.IntVector or ProvisionType.LengthVector or ProvisionType.BoolVector;

    private static Messages.MessageArg Line(int line) => new("line", line.ToString(CultureInfo.InvariantCulture));

    private static Messages.MessageArg Column(int column) => new("column", column.ToString(CultureInfo.InvariantCulture));

    /// <summary>Insertion points the writer does not always call, judged by whether the job reaches them: when it does, a missing key
    /// is <c>KEY_MISSING_NO_CONVENTION</c> like the other writer templates.</summary>
    private static void ReachRule(string key, InsertionPoint point, string? text, MacroConfigScope config, MacroScanContext context, List<MacroSupportReason> reasons)
    {
        bool reached = point switch
        {
            InsertionPoint.MachinePause => context.HasPauseEvents,
            InsertionPoint.TemplateCustom => context.HasCustomGcodeEvents,
            _ => false,
        };
        if (reached && config.Config.Effective.Get(key) is null)
        {
            reasons.Add(new MacroSupportReason(key, 0, 0, KeyMissing.MissingValue, KeyMissing.Code));
        }
    }

    private static bool WrappingOn(MacroConfigScope config)
    {
        EffectiveValue? v = config.Config.Effective.Get("enable_wrapping_detection");
        return v is not null && !v.IsUnparsed && v.Count == 1 && v.Texts[0].Trim() is "1" or "true";
    }

    /// <summary>模板走传统路径（有取位变量）：同写出器的判定——平滑模式且 <c>enable_prime_tower</c> 开时走普通路径，否则多头或非螺旋 i3 走传统路径。读不出的键按传统路径。</summary>
    private static bool TimelapseTraditional(MacroConfigScope config)
    {
        string? Text(string key) => config.Config.Effective.Get(key) is { IsUnparsed: false, Count: > 0 } v ? v.Texts[0].Trim() : null;
        if (Text("timelapse_type") == "1" && Text("enable_prime_tower") == "1")
        {
            return false;
        }

        bool multi = config.Config.Effective.Get("nozzle_diameter") is not { IsUnparsed: false } nd || nd.Count > 1;
        return multi || (Text("printer_structure") == "i3" && Text("spiral_mode") != "1");
    }

    private static string? TemplateText(ExpandedConfig config, string key, int element)
    {
        EffectiveValue? v = config.Effective.Get(key);
        if (v is null || v.IsUnparsed)
        {
            return null;
        }

        int i = element < 0 ? 0 : element;
        return i < v.Count ? v.Texts[i] : (v.Count == 1 && element >= 0 ? v.Texts[0] : null);
    }

    /// <summary>
    /// The environment of the static judgement: configuration plus the provision table, with the plan facts the derivations need
    /// (<c>is_extruder_used</c>); writer values P2 does not know are stand-ins that only affect values, never availability.
    /// </summary>
    private static MacroCallScope StaticScope(MacroConfigScope config, InsertionPoint point, MacroScanContext context, bool wrappingDetection = false)
    {
        var injection = new MacroInjection(point);
        bool[] used = [.. context.FilamentUsed];
        int first = Math.Max(0, Array.IndexOf(used, true));
        injection.SetBoolVector("is_extruder_used", used);
        injection.SetInt("initial_extruder", first);
        injection.SetBool("has_wipe_tower", false);
        injection.SetInt("total_layer_count", 0);
        injection.SetInt("total_toolchanges", 0);
        injection.SetInt("current_object_idx", 0);
        injection.SetInt("layer_num", 0);
        injection.SetLengthNm("layer_z", 0);
        injection.SetLengthNm("max_layer_z", 0);
        if (point == InsertionPoint.ChangeFilament)
        {
            injection.SetInt("previous_extruder", first);
            injection.SetInt("next_extruder", first);
            injection.SetLengthNm("toolchange_z", 0);
            injection.SetInt("toolchange_count", 1);
            injection.SetLengthNm("new_extruder_retracted_length", 0);
            injection.SetBool("is_prime_tower_interface", false);
            injection.SetFloat("next_wipe_x", 0);   // 替身值；塔路径不注入，求值时报不支持（原版不定义）
            injection.SetFloat("next_wipe_y", 0);
        }

        if (point is InsertionPoint.FilamentStart or InsertionPoint.FilamentEnd)
        {
            injection.SetInt("filament_extruder_id", first);
        }

        if (point == InsertionPoint.ChangeExtrusionRole)
        {
            // 角色变化模板的两角色字串：替身值，只影响取值不影响可用性。
            injection.SetString("extrusion_role", "Mixed");
            injection.SetString("last_extrusion_role", "Mixed");
        }

        if (wrappingDetection)
        {
            // 缠绕检测的两个物理头号：值为替身；取位变量不注入。
            injection.SetInt("most_used_physical_extruder_id", 0);
            injection.SetInt("curr_physical_extruder_id", 0);
        }
        else if (point == InsertionPoint.TimeLapse && TimelapseTraditional(config))
        {
            // 传统路径的取位变量：值为替身，只影响取值不影响可用性；普通路径不注入，引用按不支持的变量报告。
            foreach (string name in new[] { "most_used_physical_extruder_id", "curr_physical_extruder_id", "timelapse_pos_x", "timelapse_pos_y" })
            {
                injection.SetInt(name, 0);
            }

            foreach (string name in new[] { "has_timelapse_safe_pos", "timelapse_inline_photo", "farthest_point_timelapse_enabled", "clear_to_x0" })
            {
                injection.SetBool(name, false);
            }
        }

        int n = used.Length;
        var call = new MacroCall(point, string.Empty, injection, new MacroStateIn([null, null, null], new long[n], new long[n], new long[n], null), first);
        return new MacroCallScope(config, call, MacroJobState.CreateDefault());
    }

    private static readonly IComparer<MacroSupportReason> Order = Comparer<MacroSupportReason>.Create(static (a, b) =>
    {
        int c = Utf8Order.Instance.Compare(a.TemplateName, b.TemplateName);
        if (c == 0)
        {
            c = a.Line.CompareTo(b.Line);
        }

        return c != 0 ? c : a.Column.CompareTo(b.Column);
    });

    private static List<MacroSupportReason> Sort(List<MacroSupportReason> reasons)
    {
        StableSort.Sort(reasons, Order);
        return reasons;
    }
}
