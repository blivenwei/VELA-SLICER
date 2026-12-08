using System;
using System.Collections.Generic;
using SlicerNet.Core.Config;
using SlicerNet.Core.Macro;
using SlicerNet.Core.Model;

namespace SlicerNet.Core.GCode;

/// <summary>规划级 W 类全局变量：由流水线在规划结果中各算一次，写出器只注入不推算。</summary>
internal sealed record TemplateJobGlobals(
    FilamentId InitialExtruder,
    IReadOnlyList<bool> IsExtruderUsed,
    bool HasWipeTower,
    int TotalLayerCount,
    int TotalToolchanges,
    long MaxLayerZNm);

/// <summary>写出器注入的一个 W 类变量。<see cref="Bools"/> 只用于布尔向量。</summary>
internal readonly record struct InjectedVariable(string Name, InjectedKind Kind, long Value, bool[]? Bools = null, string? Text = null, double Real = 0);

internal enum InjectedKind
{
    Int,
    Bool,
    LengthNm,
    BoolVector,
    String,
    Float,
}

/// <summary>
/// <see cref="ITemplateRunner"/> 的宏模块适配器：每个模板只解析一次（向量模板键按耗材元素），每次 <see cref="Evaluate"/> 恰好调用一次 <see cref="MacroEvaluator.Evaluate"/>；
/// 只在 P8 的顺序路径上使用，不是线程安全的（<see cref="MacroJobState"/> 同）。
/// </summary>
internal sealed class MacroTemplateRunner : ITemplateRunner
{
    private readonly ExpandedConfig config;
    private readonly TemplateJobGlobals globals;
    private readonly MacroJobState job;
    private readonly Dictionary<string, MacroParseResult> parsed = new(StringComparer.Ordinal);
    private MacroConfigScope? scope;

    public MacroTemplateRunner(ExpandedConfig config, TemplateJobGlobals globals, MacroJobState job)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(globals);
        ArgumentNullException.ThrowIfNull(job);
        if (globals.IsExtruderUsed.Count != config.FilamentCount)
        {
            throw new ArgumentException("is_extruder_used must have one entry per filament", nameof(globals));
        }

        this.config = config;
        this.globals = globals;
        this.job = job;
    }

    public static string TemplateKey(WriterInsertionPoint point) => point switch
    {
        WriterInsertionPoint.MachineStart => "machine_start_gcode",
        WriterInsertionPoint.MachineEnd => "machine_end_gcode",
        WriterInsertionPoint.BeforeLayerChange => "before_layer_change_gcode",
        WriterInsertionPoint.LayerChange => "layer_change_gcode",
        WriterInsertionPoint.ChangeFilament => "change_filament_gcode",
        WriterInsertionPoint.FilamentStart => "filament_start_gcode",
        WriterInsertionPoint.FilamentEnd => "filament_end_gcode",
        WriterInsertionPoint.TimeLapse => "time_lapse_gcode",
        WriterInsertionPoint.WrappingDetection => "wrapping_detection_gcode",
        WriterInsertionPoint.FileStart => "file_start_gcode",
        WriterInsertionPoint.PrintingByObject => "printing_by_object_gcode",
        WriterInsertionPoint.ChangeExtrusionRole => "change_extrusion_role_gcode",
        WriterInsertionPoint.FilamentChangeExtrusionRole => "filament_change_extrusion_role_gcode",
        WriterInsertionPoint.ProcessChangeExtrusionRole => "process_change_extrusion_role_gcode",
        WriterInsertionPoint.MachinePause => "machine_pause_gcode",
        WriterInsertionPoint.TemplateCustom => "template_custom_gcode",
        WriterInsertionPoint.CustomGcodeRaw => "custom_gcode_per_layer",
        _ => throw new ArgumentOutOfRangeException(nameof(point)),
    };

    /// <inheritdoc/>
    public bool HasTemplate(TemplateCall call)
    {
        ArgumentNullException.ThrowIfNull(call);
        if (call.RawText is not null)
        {
            return call.RawText.Length > 0;
        }

        return TemplateText(call, TemplateKey(call.Point), out _).Length > 0;
    }

    public TemplateOutcome Evaluate(TemplateCall call)
    {
        ArgumentNullException.ThrowIfNull(call);
        int n = config.FilamentCount;
        CheckCall(call, n);
        if (call.RawText is { } raw)
        {
            return RawOutcome(raw, call, n);
        }

        string key = TemplateKey(call.Point);
        string text = TemplateText(call, key, out string cacheKey);
        if (text.Length == 0)
        {
            // 空模板：展开恒为空串、无赋值、无命令；不求值也没有可观察差异。
            return Empty(n);
        }

        if (!parsed.TryGetValue(cacheKey, out MacroParseResult parse))
        {
            parse = MacroParser.Parse(key, text);
            parsed[cacheKey] = parse;
        }

        if (parse.Diagnostic is { } pd)
        {
            throw TemplateEvaluationException.Of(pd);
        }

        var injection = new MacroInjection(ToMacroPoint(call.Point));
        foreach (InjectedVariable v in PlanInjection(call, globals))
        {
            Apply(injection, v);
        }

        long[] ePosition = call.EPositionNm ?? new long[n];
        long?[]? after = call.Point == WriterInsertionPoint.ChangeFilament ? (long?[])call.PositionNm.Clone() : null;
        var state = new MacroStateIn(call.PositionNm, call.ERetractedNm, call.ERestartExtraNm, ePosition, after);
        FilamentId? overridden = call.Point == WriterInsertionPoint.ChangeFilament ? call.NextFilament : call.FilamentExtruderId;
        var macroCall = new MacroCall(ToMacroPoint(call.Point), key, injection, state, call.CurrentFilament.Value,
            call.NextTempOverrideC is int ot && overridden is FilamentId of ? new MacroTempOverride(of.Value, ot) : null);

        scope ??= MacroConfigScope.ForTemplates(config);
        MacroOutcome outcome = MacroEvaluator.Evaluate(parse.Template!, macroCall, scope, job);
        if (outcome.Diagnostic is { } d)
        {
            throw TemplateEvaluationException.Of(d);
        }

        return ToOutcome(outcome.Result!, call, n);
    }

    /// <summary>宏配置作用域记下的配置诊断（W-CFG-ASSUMED 等），按发生顺序；由阶段 80 并入作业警告。尚未求值过任何模板时为空。</summary>
    public IReadOnlyList<ConfigDiagnostic> ConfigDiagnostics => scope?.Diagnostics ?? [];

    public ToolchangeZPrediction PredictToolchangeZ() => Predict(null);

    public ToolchangeZPrediction PredictToolchangeZ(long maxLayerZNm) => Predict(maxLayerZNm);

    private ToolchangeZPrediction Predict(long? maxLayerZNm)
    {
        const string key = "change_filament_gcode";
        EffectiveValue? v = config.Effective.Get(key);
        string text = v is null || v.Count == 0 ? string.Empty : v.Texts[0];
        if (text.Length == 0)
        {
            return new ToolchangeZPrediction(false, 0, null, 0);
        }

        if (!parsed.TryGetValue(key, out MacroParseResult parse))
        {
            parse = MacroParser.Parse(key, text);
            parsed[key] = parse;
        }

        if (parse.Diagnostic is { } pd)
        {
            throw TemplateEvaluationException.Of(pd, MacroFailureKind.Error);
        }

        // 模板入口恒为 G90（写出器在每段模板之后补写 G90）。
        // 常量折叠：只依赖配置与不随状态变化的注入变量（initial_extruder、total_layer_count）。
        scope ??= MacroConfigScope.ForTemplates(config);
        PreToolChangeZ z = TemplateMotion.PreToolChange(parse.Template!, absoluteXyz: true, scope,
            new PreToolChangeConstants(globals.InitialExtruder.Value, globals.TotalLayerCount, maxLayerZNm));
        return new ToolchangeZPrediction(z.Determinable, z.RelativeNm, z.AbsoluteZNm, z.RelativeAfterAbsoluteNm);
    }

    /// <summary>本插入点注入的 W 类变量。状态组（<c>position</c>、<c>e_*</c>、<c>*_after_toolchange</c>）不在此列，经 <see cref="MacroStateIn"/> 传入；M 类由宏模块派生，不注入。</summary>
    public static IReadOnlyList<InjectedVariable> PlanInjection(TemplateCall call, TemplateJobGlobals globals)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(globals);
        var used = new bool[globals.IsExtruderUsed.Count];
        for (int i = 0; i < used.Length; i++)
        {
            used[i] = globals.IsExtruderUsed[i];
        }

        var list = new List<InjectedVariable>
        {
            // 全局
            new("initial_extruder", InjectedKind.Int, globals.InitialExtruder.Value),
            new("is_extruder_used", InjectedKind.BoolVector, 0, used),
            new("has_wipe_tower", InjectedKind.Bool, globals.HasWipeTower ? 1 : 0),
            new("total_layer_count", InjectedKind.Int, globals.TotalLayerCount),
            new("total_toolchanges", InjectedKind.Int, globals.TotalToolchanges),
            new("current_object_idx", InjectedKind.Int, call.CurrentObjectIdx), // 原版开打前置 0、逐件每换一个实例置已完成实例数
        };

        if (call.Point != WriterInsertionPoint.PrintingByObject)
        {
            // printing_by_object_gcode 原版不带层变量（placeholder_parser_process 不传 config），引用即求值失败。
            list.Add(new("max_layer_z", InjectedKind.LengthNm, call.MaxLayerZNm ?? globals.MaxLayerZNm));

            // 层相关（表 3-2）
            list.Add(new("layer_num", InjectedKind.Int, call.LayerNum));
            list.Add(new("layer_z", InjectedKind.LengthNm, call.LayerZNm));
        }

        switch (call.Point)
        {
            case WriterInsertionPoint.ChangeFilament:
                list.Add(new("previous_extruder", InjectedKind.Int, call.PreviousFilament!.Value.Value));
                list.Add(new("next_extruder", InjectedKind.Int, call.NextFilament!.Value.Value));
                list.Add(new("toolchange_z", InjectedKind.LengthNm, call.ToolchangeZNm!.Value));
                list.Add(new("toolchange_count", InjectedKind.Int, call.ToolchangeCount));
                // 〔照 Lix GCode.cpp：get_extruder_retracted_length；tcr.is_contact；m_next_wipe_x/y（只在非塔路径）〕。
                list.Add(new("new_extruder_retracted_length", InjectedKind.LengthNm, call.NewExtruderRetractedNm));
                list.Add(new("is_prime_tower_interface", InjectedKind.Bool, call.IsPrimeTowerInterface ? 1 : 0));
                if (call.NextWipe is { } nw)
                {
                    list.Add(new("next_wipe_x", InjectedKind.Float, 0, Real: nw.X));
                    list.Add(new("next_wipe_y", InjectedKind.Float, 0, Real: nw.Y));
                }

                break;
            case WriterInsertionPoint.FilamentStart:
            case WriterInsertionPoint.FilamentEnd:
                list.Add(new("filament_extruder_id", InjectedKind.Int, (call.FilamentExtruderId ?? call.CurrentFilament).Value));
                break;
            case WriterInsertionPoint.TimeLapse when call.Timelapse is { } t:
                // 传统路径的取位变量；普通路径不注入（原版不定义，引用即求值失败）。
                list.Add(new("most_used_physical_extruder_id", InjectedKind.Int, t.MostUsedPhysicalExtruder));
                list.Add(new("curr_physical_extruder_id", InjectedKind.Int, t.CurrPhysicalExtruder));
                list.Add(new("timelapse_pos_x", InjectedKind.Int, t.PosX));
                list.Add(new("timelapse_pos_y", InjectedKind.Int, t.PosY));
                list.Add(new("has_timelapse_safe_pos", InjectedKind.Bool, t.HasSafePos ? 1 : 0));
                list.Add(new("timelapse_inline_photo", InjectedKind.Bool, t.InlinePhoto ? 1 : 0));
                list.Add(new("farthest_point_timelapse_enabled", InjectedKind.Bool, t.FarthestPointEnabled ? 1 : 0));
                list.Add(new("clear_to_x0", InjectedKind.Bool, t.ClearToX0 ? 1 : 0));
                break;
            case WriterInsertionPoint.WrappingDetection when call.PhysicalExtruders is { } pe:
                // 层变量之外只有两个物理头号；取位变量不注入（原版不定义，引用即求值失败）。
                list.Add(new("most_used_physical_extruder_id", InjectedKind.Int, pe.MostUsed));
                list.Add(new("curr_physical_extruder_id", InjectedKind.Int, pe.Current));
                break;
            case WriterInsertionPoint.ChangeExtrusionRole or WriterInsertionPoint.FilamentChangeExtrusionRole or WriterInsertionPoint.ProcessChangeExtrusionRole when call.ExtrusionRoles is { } roles:
                // 两角色的解析器字串；layer_num、layer_z 由上面的层变量给出（调用方按原版取 m_layer_index + 1 与层顶）。
                list.Add(new("extrusion_role", InjectedKind.String, 0, Text: roles.Role));
                list.Add(new("last_extrusion_role", InjectedKind.String, 0, Text: roles.Last));
                break;
            default:
                break;
        }

        return list;
    }

    private static void Apply(MacroInjection injection, InjectedVariable v)
    {
        switch (v.Kind)
        {
            case InjectedKind.Int:
                injection.SetInt(v.Name, v.Value);
                break;
            case InjectedKind.Bool:
                injection.SetBool(v.Name, v.Value != 0);
                break;
            case InjectedKind.LengthNm:
                injection.SetLengthNm(v.Name, v.Value);
                break;
            case InjectedKind.String:
                injection.SetString(v.Name, v.Text!);
                break;
            case InjectedKind.Float:
                injection.SetFloat(v.Name, v.Real);
                break;
            default:
                injection.SetBoolVector(v.Name, v.Bools);
                break;
        }
    }

    private void CheckCall(TemplateCall call, int n)
    {
        if (call.CurrentFilament.Value >= n || call.PositionNm.Length != 3 || call.ERetractedNm.Length != n || call.ERestartExtraNm.Length != n
            || (call.EPositionNm is { } ep && ep.Length != n))
        {
            throw new ArgumentException("template call does not match the filament count", nameof(call));
        }

        if (call.Point == WriterInsertionPoint.ChangeFilament)
        {
            if (call.PreviousFilament is not { } prev || call.NextFilament is not { } next || call.ToolchangeZNm is null)
            {
                throw new ArgumentException("change_filament_gcode needs previous/next extruder and toolchange_z", nameof(call));
            }

            if (prev.Value >= n || next.Value >= n || prev != call.CurrentFilament)
            {
                throw new ArgumentException("change_filament_gcode: CurrentFilament must equal previous_extruder (R-0025 S-1)", nameof(call));
            }

            if (call.ToolchangeCount == 1 && (prev != globals.InitialExtruder || next != globals.InitialExtruder))
            {
                throw new ArgumentException("first change: previous_extruder = next_extruder = initial_extruder (R-0025 S-1)", nameof(call));
            }
        }
    }

    /// <summary>模板文本；向量模板键取本次调用耗材的元素。</summary>
    /// <inheritdoc/>
    public bool FilamentStartNeverMoves(FilamentId filament)
    {
        string key = TemplateKey(WriterInsertionPoint.FilamentStart);
        int f = filament.Value;
        int head = f < config.FilamentHeads.Count ? config.FilamentHeads[f] : -1;
        HeadEntry? e = config.Effective.Get(key) is null ? null : config.GetFilamentEntry(key, f, head, out _);
        string text = e is { Source.IsMissing: false } entry ? entry.Text : string.Empty;
        if (text.Length == 0)
        {
            return true;
        }

        if (text.Contains('{', StringComparison.Ordinal) || text.Contains('}', StringComparison.Ordinal))
        {
            return false; // 宏代码块可能输出任何命令
        }

        foreach (string raw in text.Split('\n'))
        {
            if (raw.TrimStart(' ', '\t').StartsWith('['))
            {
                return false; // 占位符开头：命令词由展开决定
            }
        }

        return !CommandScan.Of(text).MakesXyzUnknown;
    }

    public double StaticMotionSeconds(WriterInsertionPoint point, FilamentId filament, double entryFeedMmPerMin)
    {
        if (point is not (WriterInsertionPoint.ChangeFilament or WriterInsertionPoint.FilamentStart or WriterInsertionPoint.FilamentEnd))
        {
            throw new ArgumentOutOfRangeException(nameof(point));
        }

        string key = TemplateKey(point);
        string cacheKey = key;
        string text;
        if (point == WriterInsertionPoint.ChangeFilament)
        {
            EffectiveValue? v = config.Effective.Get(key);
            text = v is null || v.Count == 0 ? string.Empty : v.Texts[0];
        }
        else
        {
            int f = filament.Value;
            int head = f < config.FilamentHeads.Count ? config.FilamentHeads[f] : -1;
            HeadEntry? e = config.Effective.Get(key) is null ? null : config.GetFilamentEntry(key, f, head, out _);
            cacheKey = key + "[" + e?.Element.ToString(System.Globalization.CultureInfo.InvariantCulture) + "]";
            text = e is { Source.IsMissing: false } entry ? entry.Text : string.Empty;
        }

        if (text.Length == 0)
        {
            return 0.0;
        }

        if (!parsed.TryGetValue(cacheKey, out MacroParseResult parse))
        {
            parse = MacroParser.Parse(key, text);
            parsed[cacheKey] = parse;
        }

        if (parse.Diagnostic is not null)
        {
            return 0.0;                                                  // 求值时照常报告；估时偏短
        }

        scope ??= MacroConfigScope.ForTemplates(config);
        return TemplateFold.MotionSeconds(parse.Template!, absoluteXyz: true, scope,
            new PreToolChangeConstants(globals.InitialExtruder.Value, globals.TotalLayerCount), entryFeedMmPerMin);
    }

    private string TemplateText(TemplateCall call, string key, out string cacheKey)
    {
        cacheKey = key;
        EffectiveValue? v = config.Effective.Get(key);
        if (v is null)
        {
            return string.Empty;
        }

        if (call.Point is WriterInsertionPoint.FilamentStart or WriterInsertionPoint.FilamentEnd or WriterInsertionPoint.FilamentChangeExtrusionRole)
        {
            int f = (call.FilamentExtruderId ?? call.CurrentFilament).Value;
            int head = f < config.FilamentHeads.Count ? config.FilamentHeads[f] : -1;
            HeadEntry? e = config.GetFilamentEntry(key, f, head, out _);
            cacheKey = key + "[" + e?.Element.ToString(System.Globalization.CultureInfo.InvariantCulture) + "]";
            return e is { Source.IsMissing: false } entry ? entry.Text : string.Empty;
        }

        return v.Count == 0 ? string.Empty : v.Texts[0];
    }

    private static InsertionPoint ToMacroPoint(WriterInsertionPoint p) => p switch
    {
        WriterInsertionPoint.MachineStart => InsertionPoint.MachineStart,
        WriterInsertionPoint.MachineEnd => InsertionPoint.MachineEnd,
        WriterInsertionPoint.BeforeLayerChange => InsertionPoint.BeforeLayerChange,
        WriterInsertionPoint.LayerChange => InsertionPoint.LayerChange,
        WriterInsertionPoint.ChangeFilament => InsertionPoint.ChangeFilament,
        WriterInsertionPoint.FilamentStart => InsertionPoint.FilamentStart,
        WriterInsertionPoint.FilamentEnd => InsertionPoint.FilamentEnd,
        WriterInsertionPoint.TimeLapse or WriterInsertionPoint.WrappingDetection => InsertionPoint.TimeLapse,
        WriterInsertionPoint.FileStart => InsertionPoint.FileStart,
        WriterInsertionPoint.PrintingByObject => InsertionPoint.PrintingByObject,
        WriterInsertionPoint.ChangeExtrusionRole or WriterInsertionPoint.FilamentChangeExtrusionRole or WriterInsertionPoint.ProcessChangeExtrusionRole => InsertionPoint.ChangeExtrusionRole,
        WriterInsertionPoint.MachinePause => InsertionPoint.MachinePause,
        WriterInsertionPoint.TemplateCustom => InsertionPoint.TemplateCustom,
        _ => throw new ArgumentOutOfRangeException(nameof(p)),
    };

    /// <summary>原文（逐层自定义 G-code 的 <c>extra</c>）：不经占位符，换行规范化，与模板展开同一扫描；不读回任何变量。</summary>
    private static TemplateOutcome RawOutcome(string raw, TemplateCall call, int n)
    {
        string text = TemplateOutput.Normalize(raw);
        bool rawBreak = raw.Length == 0 || raw[^1] is '\n' or '\r';
        if (text.Length == 0)
        {
            return Empty(n) with { RawEndsWithBreak = rawBreak };
        }

        var state = new MacroStateOut((long?[])call.PositionNm.Clone(), new bool[3], new long[n], new bool[n], new long[n], new bool[n], null, null);
        return ToOutcome(new MacroResult(text, state, CommandScan.Of(text)) { RawEndsWithBreak = rawBreak }, call, n);
    }

    internal static TemplateOutcome Empty(int n) => new(
        Text: string.Empty,
        MakesXyzUnknown: false,
        HasG91: false,
        HasM82: false,
        ToolNumbers: [],
        ToolLinesWellFormed: true,
        HasM109ForNext: false,
        HasPreextrude: false,
        M118Count: 0,
        BedMeshCount: 0,
        HasFanCommands: false,
        HasHeaterCommands: false,
        HasMotionLimitCommands: false,
        Position: [AxisReadback.NotAssigned, AxisReadback.NotAssigned, AxisReadback.NotAssigned],
        AfterToolchange: [AxisReadback.NotAssigned, AxisReadback.NotAssigned, AxisReadback.NotAssigned],
        ERetractedReadbackNm: new long?[n],
        ERestartExtraReadbackNm: new long?[n],
        MaxExtrudingZNm: null,
        HasUndeterminedExtrudingZ: false,
        TextZUpperBoundNm: null);

    private static TemplateOutcome ToOutcome(MacroResult r, TemplateCall call, int n)
    {
        CommandScan scan = r.Scan;
        MacroStateOut s = r.State;

        var tools = new List<int>();
        foreach (ToolLine t in scan.ToolLines)
        {
            if (t.Value is long tv && tv >= 0 && tv < n && !tools.Contains((int)tv))
            {
                tools.Add((int)tv);
            }
        }

        var position = new AxisReadback[3];
        for (int a = 0; a < 3; a++)
        {
            position[a] = Readback(s.PositionAssigned[a], s.PositionNm[a]);
        }

        var after = new AxisReadback[3];
        if (s.AfterToolchangeNm is { } atc && s.AfterToolchangeAssigned is { } atcAssigned)
        {
            for (int a = 0; a < 3; a++)
            {
                after[a] = Readback(atcAssigned[a], atc[a]);
            }
        }

        var eRetracted = new long?[n];
        var eRestart = new long?[n];
        for (int f = 0; f < n; f++)
        {
            eRetracted[f] = s.ERetractedAssigned[f] ? s.ERetractedNm[f] : null;
            eRestart[f] = s.ERestartExtraAssigned[f] ? s.ERestartExtraNm[f] : null;
        }

        // H_max 扫描：进入时 G90、M83（写出器的接管保证），Z 取调用时的位置。
        long? enterZ = call.PositionNm[2];
        TemplateMotionResult motion = TemplateMotion.Scan(r.Text, enterZ, absoluteXyz: true, relativeE: true);

        // 换刀复核：扫到第一个 T 行即止，不扫过 T（T 之后的预挤出宏会使 Z 不可知）。
        long? zAtTool = TemplateMotion.ZAtFirstTool(r.Text, enterZ, absoluteXyz: true).ZNm;

        return new TemplateOutcome(
            Text: r.Text,
            MakesXyzUnknown: scan.MakesXyzUnknown,
            // 补写依据是"出现而未恢复"：取文本扫完后的出口模式，而不是"是否出现过"。
            HasG91: !motion.ExitAbsoluteXyz,
            HasM82: !motion.ExitRelativeE,
            ToolNumbers: tools,
            // 宏模块在 Evaluate 内已做第一道换头检查（E-TOOLCHANGE）；这里按插入点目标号再判一次，写出器另有独立的第二道检查。
            ToolLinesWellFormed: QualifiesFor(scan, call.Point == WriterInsertionPoint.ChangeFilament ? (call.NextFilament ?? call.CurrentFilament).Value : call.CurrentFilament.Value),
            HasM109ForNext: call.NextFilament is { } next && scan.HasM109For(next.Value),
            HasPreextrude: scan.HasPreextrude,
            M118Count: scan.M118Count,
            BedMeshCount: scan.BedMeshCalibrateCount,

            HasFanCommands: scan.FanCommands > 0,
            HasHeaterCommands: scan.HeaterCommands > 0,
            HasMotionLimitCommands: scan.MotionLimitCommands > 0,
            Position: position,
            AfterToolchange: after,
            ERetractedReadbackNm: eRetracted,
            ERestartExtraReadbackNm: eRestart,

            MaxExtrudingZNm: motion.MaxExtrudingZNm,
            HasUndeterminedExtrudingZ: motion.HasUndeterminableExtrusion,
            TextZUpperBoundNm: motion.TextZUpperBoundNm,
            ZAtFirstToolNm: zAtTool,
            FirstToolLine: scan.ToolLines.Count > 0 ? scan.ToolLines[0].LineIndex : null,
            FirstExtrudingLine: call.Point == WriterInsertionPoint.MachineStart ? FirstExtruding(r.Text, enterZ) : null,
            FeedrateUnknown: scan.FeedrateUnknown,
            MovesAfterLastPreextrude: scan.MovesAfterLastPreextrude,
            ExitZNm: motion.ExitZNm,
            RawEndsWithBreak: r.RawEndsWithBreak,
            ExitXyzNm: scan.MakesXyzUnknown ? TemplateMotion.ExitXyz(r.Text, absoluteXyz: true, call.PositionNm) : null); // 没写的轴沿用进入时的位置（照原版）
    }

    private static bool QualifiesFor(CommandScan scan, int target)
    {
        foreach (ToolLine line in scan.ToolLines)
        {
            if (!line.IsQualifyingFor(target))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>第一条挤出运动的行号：最短的含挤出运动的前缀（TemplateMotion 的口径；模板约百行，逐行前缀扫描即可）。</summary>
    private static int? FirstExtruding(string text, long? enterZ)
    {
        int lines = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                lines++;
            }
        }

        for (int k = 1; k <= lines; k++)
        {
            TemplateMotionResult m = TemplateMotion.Scan(PrefixLines(text, k), enterZ, absoluteXyz: true, relativeE: true);
            if (m.MaxExtrudingZNm is not null || m.HasUndeterminableExtrusion)
            {
                return k - 1;
            }
        }

        return null;
    }

    private static string PrefixLines(string text, int lineCount)
    {
        int pos = 0;
        for (int i = 0; i < lineCount; i++)
        {
            int lf = text.IndexOf('\n', pos);
            if (lf < 0)
            {
                throw new InvalidOperationException("tool line index beyond the expanded text");
            }

            pos = lf + 1;
        }

        return text[..pos];
    }

    /// <summary>被赋值的轴取读回值；赋值为未知（不应发生，宏模块以 E-STATE 拦截）按未赋值处理。</summary>
    private static AxisReadback Readback(bool assigned, long? nm) =>
        assigned && nm is { } v ? new AxisReadback(true, v) : AxisReadback.NotAssigned;
}
