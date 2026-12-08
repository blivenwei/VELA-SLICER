using System;
using System.Collections.Generic;
using SlicerNet.Core.Model;

namespace SlicerNet.Core.GCode;

/// <summary>写出器使用的插入点（M4 调用的 7 个，另加延时摄影）。</summary>
internal enum WriterInsertionPoint
{
    MachineStart,
    MachineEnd,
    BeforeLayerChange,
    LayerChange,
    ChangeFilament,
    FilamentStart,
    FilamentEnd,
    TimeLapse,

    /// <summary><c>wrapping_detection_gcode</c>：宏模块按延时摄影插入点求值，另注入两个物理头号。</summary>
    WrappingDetection,

    FileStart,

    /// <summary><c>printing_by_object_gcode</c>：逐件第 2 个实例起，移到新实例原点之后、首层温度之前求值。</summary>
    PrintingByObject,

    ChangeExtrusionRole,

    FilamentChangeExtrusionRole,

    ProcessChangeExtrusionRole,

    MachinePause,

    TemplateCustom,

    /// <summary>
    /// 逐层自定义 G-code 的自定义 / 换色条目：条目的 <c>extra</c> 原文（<see cref="TemplateCall.RawText"/>），不经占位符，
    /// 规范化换行后与模板展开同样扫描、交写出器接管。
    /// </summary>
    CustomGcodeRaw,
}

/// <summary>
/// 传统延时摄影插入时的取位变量〔照 Lix GCode.cpp generate_timelapse_gcode〕。
/// 只在多头（或 i3）传统路径注入；换层之后的普通路径〔照 Lix GCode.cpp〕只有 <c>layer_num</c>、<c>layer_z</c>、<c>max_layer_z</c>。
/// </summary>
internal sealed record TimelapseVariables(
    int MostUsedPhysicalExtruder,
    int CurrPhysicalExtruder,
    int PosX,
    int PosY,
    bool HasSafePos,
    bool InlinePhoto,
    bool FarthestPointEnabled,
    bool ClearToX0);

/// <summary>
/// 一次插入点调用的写出器侧输入（W 类注入的来源）。<c>EPositionNm</c> 为 null 时 <c>e_position</c> 全 0。
/// <c>MaxLayerZNm</c> 非空时取代全局的 <c>max_layer_z</c>（换料模板：此前已打印的最大层顶；初始换刀为 0）。
/// <c>NextTempOverrideC</c> 非空时（塔接口层），换入耗材（换料模板的 next_extruder、filament_start 的 filament_extruder_id）在
/// <c>temperature</c>、<c>first_layer_temperature</c>、<c>nozzle_temperature</c>、<c>nozzle_temperature_initial_layer</c> 中的元素与 <c>new_filament_temp</c> 取该值。
/// 换料模板另带 <c>NewExtruderRetractedNm</c>（换入耗材的停放回抽量）、<c>IsPrimeTowerInterface</c>（塔接口层换刀）与 <c>NextWipe</c>（非塔换料的
/// <c>next_wipe_x/y</c>，mm；塔路径为 null，原版不定义）〔照 Lix GCode.cpp〕。
/// </summary>
internal sealed record TemplateCall(
    WriterInsertionPoint Point,
    FilamentId CurrentFilament,
    int LayerNum,
    long LayerZNm,
    long?[] PositionNm,
    long[] ERetractedNm,
    long[] ERestartExtraNm,
    FilamentId? PreviousFilament = null,
    FilamentId? NextFilament = null,
    long? ToolchangeZNm = null,
    int ToolchangeCount = 0,
    FilamentId? FilamentExtruderId = null,
    long[]? EPositionNm = null,
    long? MaxLayerZNm = null,
    TimelapseVariables? Timelapse = null,
    (int MostUsed, int Current)? PhysicalExtruders = null,
    (string Role, string Last)? ExtrusionRoles = null,
    int? NextTempOverrideC = null,
    string? RawText = null,
    int CurrentObjectIdx = 0,
    long NewExtruderRetractedNm = 0,
    bool IsPrimeTowerInterface = false,
    (double X, double Y)? NextWipe = null);

/// <summary>
/// 模板求值结果中写出器需要的事实（宏模块 MacroResult 的投影），由宏模块适配器构造；写出器不解析模板文本。
/// <see cref="FeedrateUnknown"/>：模板之后 F 失效（运动、G28、T、任何宏，与该行有无 F 字无关）。<see cref="HasG91"/> / <see cref="HasM82"/>：文本扫完后仍处于 G91 /
/// M82，写出器据此在模板之后补写 G90 / M83。
/// <see cref="ZAtFirstToolNm"/>：扫描到第一个 <c>T</c> 行为止时的 Z（不扫过 <c>T</c>；不可确定或无 <c>T</c> 为 null），换刀求值后复核 Z_T 用。
/// <see cref="ExitZNm"/>：展开文本扫完时由字面量确定的 Z（G-code 坐标；会移动的宏、G28 等使之不可确定时为 null），模板含运动时 Z 的接管用。
/// <see cref="ExitXyzNm"/>：使位置未知的命令之后由绝对 G0 / G1 字面值恢复的各轴（G-code 坐标，null 为不可恢复），模板之后据此重建位置。
/// <see cref="FirstToolLine"/>：第一个 <c>T</c> 行的行号（0 起；预热锚点）；<see cref="FirstExtrudingLine"/>：只对开打模板给出，第一条挤出运动的行号（0 起；开打区预热落点）。
/// </summary>
internal sealed record TemplateOutcome(
    string Text,
    bool MakesXyzUnknown,
    bool HasG91,
    bool HasM82,
    IReadOnlyList<int> ToolNumbers,
    bool ToolLinesWellFormed,
    bool HasM109ForNext,
    bool HasPreextrude,
    int M118Count,
    int BedMeshCount,
    bool HasFanCommands,
    bool HasHeaterCommands,
    bool HasMotionLimitCommands,
    AxisReadback[] Position,
    AxisReadback[] AfterToolchange,
    long?[] ERetractedReadbackNm,
    long?[] ERestartExtraReadbackNm,
    long? MaxExtrudingZNm,
    bool HasUndeterminedExtrudingZ,
    long? TextZUpperBoundNm,
    long? ZAtFirstToolNm = null,
    int? FirstToolLine = null,
    int? FirstExtrudingLine = null,
    bool FeedrateUnknown = false,
    bool MovesAfterLastPreextrude = false,
    long? ExitZNm = null,
    bool RawEndsWithBreak = false,
    long?[]? ExitXyzNm = null);

/// <summary>
/// 换刀模板在第一个 <c>T</c> 之前、由字面量确定的 Z 变化（静态扫描，不求值）。
/// <see cref="Determinable"/> 为 false 时 ΔZ_tpl 按 0 计；<see cref="AbsoluteZNm"/> 非空时预测 Z_T = 该值 + <see cref="RelativeAfterAbsoluteNm"/>。
/// </summary>
internal readonly record struct ToolchangeZPrediction(bool Determinable, long RelativeNm, long? AbsoluteZNm, long RelativeAfterAbsoluteNm);

/// <summary>
/// 写出器与宏模块之间的接缝。实现方每次调用恰好求值一次；
/// 模板为空时返回空文本、扫描事实全假。宏诊断以 <see cref="TemplateEvaluationException"/> 抛出。
/// </summary>
internal interface ITemplateRunner
{
    public TemplateOutcome Evaluate(TemplateCall call);

    public ToolchangeZPrediction PredictToolchangeZ();

    /// <summary>
    /// 同 <see cref="PredictToolchangeZ()"/>，另把本次换刀注入的 <c>max_layer_z</c>（<paramref name="maxLayerZNm"/>，打印坐标 nm）当作已知量折叠。
    /// 默认不折叠它（测试替身）。
    /// </summary>
    public ToolchangeZPrediction PredictToolchangeZ(long maxLayerZNm) => PredictToolchangeZ();

    /// <summary>
    /// 模板中可静态确定的运动时间（s）：<paramref name="point"/> 为
    /// <see cref="WriterInsertionPoint.ChangeFilament"/>、<see cref="WriterInsertionPoint.FilamentStart"/> 或 <see cref="WriterInsertionPoint.FilamentEnd"/>；
    /// 后两者取耗材 <paramref name="filament"/> 的模板。不求值。默认 0（测试替身；层时间偏短、偏安全）。
    /// </summary>
    public double StaticMotionSeconds(WriterInsertionPoint point, Model.FilamentId filament, double entryFeedMmPerMin) => 0.0;

    public bool HasTemplate(TemplateCall call) => true;

    /// <summary>
    /// 耗材 <paramref name="filament"/> 的 <c>filament_start_gcode</c> 原文可证不会移动（不求值）：为空，或不含宏代码块 <c>{…}</c>、没有以占位符开头的行，
    /// 且逐行按 <see cref="Macro.CommandScan"/> 都是不移动的命令。照原版留段的无塔换刀只在为真时留段。默认假（测试替身，不留段）。
    /// </summary>
    public bool FilamentStartNeverMoves(Model.FilamentId filament) => false;
}

/// <summary>
/// 模板求值失败。<see cref="Kind"/> 为宏诊断的种类，供阶段体按运行模式归类：
/// 两参数构造时 E-TOOLCHANGE 为 <see cref="Macro.MacroFailureKind.Toolchange"/>，其余为 <see cref="Macro.MacroFailureKind.Error"/>。
/// </summary>
internal sealed class TemplateEvaluationException : Exception
{
    private readonly string variant;
    private readonly Messages.MessageArg[] args;

    private TemplateEvaluationException(string code, Macro.MacroFailureKind kind, string variant, Messages.MessageArg[] args)
        : base(Messages.MessageTable.Text(code + variant, args).Text)
    {
        Code = code;
        Kind = kind;
        this.variant = variant;
        this.args = args;
    }

    public string Code { get; }

    public Macro.MacroFailureKind Kind { get; }

    public static TemplateEvaluationException Of(Macro.MacroDiagnostic diagnostic, Macro.MacroFailureKind? kind = null)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);
        return new(diagnostic.Code, kind ?? diagnostic.Kind, ".diagnostic", diagnostic.MessageArgs());
    }

    public static TemplateEvaluationException MalformedToolchange(string template) =>
        new("E-TOOLCHANGE", Macro.MacroFailureKind.Toolchange, ".malformed", [new("template", template)]);

    public Messages.MessageText TextFor(string code) => Messages.MessageTable.Text(code + variant, args);
}
