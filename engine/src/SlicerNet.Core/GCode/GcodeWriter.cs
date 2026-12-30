using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Numerics;
using SlicerNet.Core.Paths;
using SlicerNet.Core.Pipeline;
using SlicerNet.Core.Slicing;
using SlicerNet.Core.ToolChange;

namespace SlicerNet.Core.GCode;

/// <summary>写出器的任务级输入（P8 之外已经确定的量）。</summary>
internal sealed record WriterJob
{
    public required WriterSettings Settings { get; init; }

    public required FrameInputs Frame { get; init; }

    public required ObjectTable Objects { get; init; }

    public required FilamentId InitialFilament { get; init; }

    /// <summary>用到的耗材数（≥ 2 时初始换刀走 change_filament_gcode）。</summary>
    public required int UsedFilamentCount { get; init; }

    /// <summary>P7t 的换刀规划：层步骤序列、换刀事件、塔、温度需求、末层空 CP 块。单耗材任务可为 null（每层步骤即全部块，按序）；多耗材任务必须给出。</summary>
    public ToolchangePlan? Plan { get; init; }

    /// <summary>逐物体的写出设置：物体值不同于全局的物体另有一份；为 null 时全程取 <see cref="Settings"/>。</summary>
    public ObjectWriterSettings? ObjectSettings { get; init; }

    /// <summary>只写层头的层的 Z，升序、严格位于首末输出层之间且不与输出层同 Z；没有时为空。</summary>
    public IReadOnlyList<long> HeaderOnlyZs { get; init; } = [];

    /// <summary>延时摄影；为 null 或 <see cref="TimelapseMode.None"/> 时不插入。</summary>
    public TimelapseJob? Timelapse { get; init; }

    /// <summary>缠绕检测；为 null 时不插入。</summary>
    public WrappingJob? Wrapping { get; init; }

    /// <summary>逐层自定义 G-code：各输出层分到的条目（与输出层一一对应，没有为 null）；整个为 null 时不写。不分到换料条目。</summary>
    public IReadOnlyList<Mdl.CustomGcodeItem?>? CustomGcodeLayers { get; init; }

    /// <summary>只写层头的层分到的逐层自定义 G-code 条目（与 <see cref="HeaderOnlyZs"/> 一一对应）；为 null 时不写。</summary>
    public IReadOnlyList<Mdl.CustomGcodeItem?>? CustomGcodeHeaderOnly { get; init; }

    /// <summary>逐件写出的实例次序与各实例层数（<see cref="GcodeWriter.SequentialSchedule"/>）；为 null 时按逐层写出。</summary>
    public IReadOnlyList<(ObjectRef Instance, int[] Layers)>? Sequential { get; init; }

    /// <summary>逐件对象间首层喷嘴温度的停放值（只在 <c>ooze_prevention</c> 开时用）：按耗材的 <c>idle_temperature</c>（0 表示没有），
    /// 与 <c>standby_temperature_delta</c>〔Lix GCode.cpp _print_first_layer_extruder_temperatures〕。</summary>
    public IReadOnlyList<int> IdleTemperatures { get; init; } = [];

    /// <inheritdoc cref="IdleTemperatures"/>
    public int StandbyTemperatureDelta { get; init; }

    /// <summary>逐件时标定表 materials 块按耗材生效的停放温度（先于 <see cref="IdleTemperatures"/>）；空表或 null 项为没有。</summary>
    public IReadOnlyList<double?> MaterialParked { get; init; } = [];
}

/// <summary>P8 运行时警告：代码、指令序号（StreamPosition）、输出层号（0 起；开打区为 −1）、临时英文消息。</summary>
internal readonly record struct WriterIssue(string Code, long Position, int OutputLayer, Messages.MessageText Message);

/// <summary>P8 的前置条件失败（E-TC-005、E-TC-004）：模板或配置使安全不变式无法成立，不输出 G-code（退出码 5）。</summary>
internal sealed class WriterPreconditionException : Exception
{
    private readonly string messageId;
    private readonly Messages.MessageArg[] args;

    /// <summary><paramref name="messageId"/> 为消息表条目（E-TC-004 / E-TC-005 的变体）。条目末尾的可选段 <c>(stream position {position}, layer {output_layer})</c>
    /// 只在 <see cref="Text"/> 中写出，<see cref="Exception.Message"/> 不含。</summary>
    public WriterPreconditionException(string messageId, long position, int outputLayer, params Messages.MessageArg[] args)
        : base(Messages.MessageTable.Text(messageId, [.. args, new("position", null), new("output_layer", null)]).Text)
    {
        this.messageId = messageId;
        this.args = args;
        Position = position;
        OutputLayer = outputLayer;
    }

    public string Code => messageId[..messageId.IndexOf('.', StringComparison.Ordinal)];

    public long Position { get; }

    public int OutputLayer { get; }

    /// <summary>带写出流位置与导出层号（1 起）的消息（场景校验问题）。</summary>
    public Messages.MessageText Text => Messages.MessageTable.Text(messageId,
        [.. args, new("position", Position.ToString(System.Globalization.CultureInfo.InvariantCulture)), new("output_layer", (OutputLayer + 1).ToString(System.Globalization.CultureInfo.InvariantCulture))]);
}

/// <summary>P8 写出器主循环：单耗材与多耗材共用一个循环，每层按 P7t 的层步骤序列消费块、换刀块与塔收尾段（换刀与塔的写出见 <c>GcodeWriter.Toolchange.cs</c>）。
/// 每一行都经行族发出。</summary>
internal sealed partial class GcodeWriter
{
    private static readonly long YSafeNm = 245_000_000;
    private static readonly long YLimitNm = 250_000_000;    // U1 y_idle_position（S-GC-REF）

    private readonly WriterJob _job;
    private WriterSettings _s; // 当前生效的写出设置：全局，或最近一次切换到的物体（ApplyObject）
    // 按头工艺：最近一次选设置的时点（层开头 / 物体 / 路径），换刀后按新耗材所在头在同一时点重选。
    private (OutputLayer? Layer, ObjectIndex? Object, ExtrusionPath? Path) _selected;
    private readonly ITemplateRunner _templates;
    private readonly GcEmitter _e;
    private readonly MotionState _m;
    private readonly ExtrusionAccumulator _acc;
    private readonly long[] _retracted;

    /// <summary>单头多料时模板读写的 <c>e_retracted</c>：原版回抽记在共用状态，占位符读写各耗材自己的 m_retracted，
    /// 后者不随回抽变、只随模板赋值变〔Lix Extruder.hpp、Extruder.cpp、GCode.cpp〕。非单头多料时不用。</summary>
    private readonly long[] _semmRetracted;

    /// <summary>每个耗材进入当前回抽状态的那一行（<see cref="_retracted"/> 由 0 变正时写出的第一行的下标）：无塔换刀时该头已处于回抽状态（如换层出口已回抽），
    /// c_k 取在这一行之前，即上次挤出到达的位置。未回抽为 -1；回抽状态由模板回读造成时为 <see cref="RetractFromTemplate"/>。</summary>
    private readonly int[] _retractFrom;

    /// <summary><see cref="_retractFrom"/> 的取值：回抽状态由模板（<c>e_retracted</c> 回读）造成，进入回抽状态的位置不可知。</summary>
    private const int RetractFromTemplate = -2;
    private readonly byte[] _buf = new byte[512];
    private readonly List<MotionRequest> _requests = [];
    private readonly List<WriterIssue> _issues = [];
    private readonly bool[] _used;                                       // 已用耗材（温度断言：未用头不写非零温度）
    private readonly HashSet<string> _nonAsciiTemplates = [];           // W-GC-035：每个插入点一次
    private readonly HashSet<string> _g4Rewritten = [];                 // W-GC-040：每个插入点一次
    private readonly HashSet<int> _nonAsciiFilaments = [];              // W-GC-035：每个耗材一次

    private FilamentId _tool;
    private ObjectRef? _openSegment;

    /// <summary>本层回抽免判几何；换层时随 <see cref="WriteLayer"/> 更新。</summary>
    private RetractZones _zones = RetractZones.Empty;

    /// <summary>正在写的路径所属实例（片段归属，不论是否写对象标签）。</summary>
    private ObjectRef? _pathOwner;
    private bool _segmentStopWritten;
    private ExtrusionPath? _lastPath;

    /// <summary>外墙环收尾内移后的擦嘴起点：路径与内移点；不内移时为 null。</summary>
    private (ExtrusionPath Path, Point2 Dest)? _loopWipeStart;

    /// <summary>已沿内收路径擦过嘴的外墙环路径（<c>wipe_inward</c>）：原版擦完即 reset_path，其后的回抽没有擦嘴路径、原地写出；其余为 null。</summary>
    private ExtrusionPath? _wipeUsed;

    /// <summary>上一条非缝隙填充的对象挤出角色（原版 <c>m_last_notgapfill_extrusion_role</c>；<c>retract_lift_enforce</c>，<see cref="TravelPlanner.SurfaceAllowsLift"/>）。</summary>
    private ExtrusionRole? _lastFillRole;

    /// <summary>当前写出层号（<see cref="ELayer"/>，原版 <c>m_layer_index</c>）：<c>retract_lift_enforce</c> 的首层判定。</summary>
    private int _liftLayer;

    /// <summary><see cref="_lastPath"/> 的求速层号（<see cref="SpeedPlanner.SpeedLayer"/>；擦嘴速度随首几层过渡）。</summary>
    private int _lastPathLayer;

    /// <summary>最近一串对象挤出（塔段不改它）：离塔擦嘴速度的来源。</summary>
    private (ExtrusionPath Path, int Layer, FilamentSettings Fil, WriterSettings Settings)? _wipeSpeedSource;

    /// <summary>刚结束的塔段交出的离塔擦嘴路径（擦嘴走向，E 在前）与该段最后一条挤出的 F；离塔回对象时用一次，之后清除。</summary>
    private Point2[]? _towerExit;
    private int _towerExitTowerFeed;
    private ExtrusionRole? _lastRole;
    private long _lastWidth = -1;
    private long _lastHeight = -1;
    private int _lastAccel = -1;
    private bool _accelCapWarned;                                   // W-GC-038 每个作业一次
    private int _accelRequested;                                    // 最近一次按角色求得的值（封顶前）与其角色名：换刀后按新头重新封顶
    private string _accelRequestedWhat = string.Empty;
    private int _engineAccel = -1;                                  // 最近一次引擎写出的 ACCEL（模板不清零）
    private bool _templateSetsAccel;                                // 最近一次接管的模板设了 ACCEL（TemplateAccelCheck.ScanExpanded）
    private double _lastJerk;                                       // 原版 m_last_jerk：0 = 未知（开打前、模板改了拐角速度之后）
    private int _partFan = -1;
    private int _auxFan = -1;

    private bool _roleFanOn;
    private long _hMax;
    private int _m118;
    private LayerCoolingPlan? _cooling;

    // 简化估时的位置快照：上一条已写运动行之后的位置。
    private long? _sx;
    private long? _sy;
    private long? _sz;

    // 抬升断言用：自 MarkLift() 起实际写出的运动行的最高 Z。
    private long _maxZSinceMark = long.MinValue;

    // 模板之后待补写的模式行（在下一条引擎运动之前）。
    private bool _pendingG90;
    private bool _pendingM83;

    // 模式重申：任何模板展开或会移动的宏（含引擎写的 T）之后，下一条引擎运动之前写 G90 与 M83。
    // 与上面两个标记不同，只在引擎运动之前写出，不在下一段模板之前写。
    private bool _reassertModes;

    // 对象片段出口：最近一次 ExitSegment 之后、下一次引擎空驶之前为真——
    // Z 已由出口写好（已抬起，或换层时已到新层层顶），下一次空驶只走 XY，再落 Z 到层顶。
    private bool _afterExit;

    // 出口抬升推迟到其后的空驶：换层与层内出口回抽之后不写纯 Z，由其后第一次空驶照原版 travel_to 抬升（换层螺旋、层内斜线；换层改 Z 并入该空驶）。
    // 值为该出口 END 行与原本纯 Z 的目标与说明，其后不是 WritePath 的空驶（如插入的延时摄影、包覆检测）时由 FlushDeferredLift 补写原来的纯 Z。
    private (int End, long Z, string? Comment, bool LayerChange)? _deferredLift;

    // 换层抬升的判定高度（照原版）：原版换层回抽时 lazy_lift 按旧层 Z 判〔OrcaSlicer GCodeWriter.cpp；GCode.cpp change_layer 先回抽、后改 m_pos.z〕；
    // 旧层不在区间时，本层第一次空驶若照 needs_retraction 要回抽，GCode::retract 再调一次 lazy_lift，此时 m_pos.z 已是新层，按该空驶的抬升方式（Auto 为斜线，穿过悬垂时螺旋）抬升。
    // _exitTravelRetracts 为换层出口其后那次空驶（自擦嘴终点）是否照 needs_retraction 回抽（CloseExit 求）；
    // _crossLiftPending 为真表示本层的抬升属后一种（不走换层螺旋，WritePath 走一般抬升分支），用后清除。
    private bool _exitTravelRetracts;
    private bool _crossLiftPending;

    /// <summary>本次空驶接走了推迟的出口抬升（END 行下标）：贴边退化出的竖直抬升补登记到该出口记录。只在 <see cref="EmitRequests"/> 一次内有效。</summary>
    private int? _liftExitEnd;

    // Local-Z 子层路径：_segTop 为本层上一片段的打印 Z（层首为层顶）；_landTop 为当前片段的子层 Z（名义片段为 null），空驶落点用它。
    // _passZ 为喷嘴当前所在的 Local-Z 遍的 Z（低于层顶时；否则 null）：照原版遍内抬升、进塔以它为基准〔Lix GCode.cpp m_nominal_z = pass_z〕；
    // _segLocalZ 为上一片段属 Local-Z 遍。
    private long _segTop;
    private long? _landTop;
    private long? _passZ;
    private bool _segLocalZ;

    // 本层已写 `; local-z phase-b path passes begin`、尚未写 end。
    private bool _localZRegion;

    // 混色槽子层：喷嘴当前所在的槽子层 Z（低于层顶时；在层顶或 Local-Z 段为 null）。原版抬升以当前 Z 为基准
    // 〔Lix GCode.cpp m_nominal_z = sub_z；GCodeWriter lazy_lift 取当前位置〕，塔换刀按当前 Z 进塔。
    // _segSubZ 为正在进入的片段的值，在其首条空驶之后交给 _subZ（空驶从出发处的 Z 抬升）。
    private long? _subZ;
    private long? _segSubZ;

    // 避免跨墙空驶：一次性标志与逐访问缓存、本层几何、当前访问（对象片段）、上一次访问的实例、出口时已规划的那次空驶。
    private readonly CrossingTravel _crossing = new();
    private CrossingLayer? _crossingLayer;
    private PathSegment? _crossingVisit;
    private ObjectRef? _crossingLastOwner;
    private (Point2 To, List<Point2>? Path)? _crossingPending;

    // 本层还没有访问（原版层头的 m_layer 为本层第一个物体的层）；换刀模板之后位置不明（原版 set_current_position_clear(false)：下一次空驶不规划，只清标志）。
    private bool _crossingHead;
    private bool _crossingUnclear;

    // 自此层起到打印结束都没有引擎运动（尾部空层，见 EmptyTailFrom）：此后第一次换层时打开的对象片段按打印结束出口收（不抬升）。
    private int _emptyTailFrom = int.MaxValue;

    // 末层空 CP 块之前的那一次出口擦嘴写 G1 F{f};_WIPE：末层最后一个块写完时置位，由其后的出口消耗。
    private bool _finalWipeArmed;

    // 每个 EXCLUDE_OBJECT_END 行（流中下标）的出口记录，供写出后的扫描断言。
    private readonly Dictionary<int, ExitOrderCheck.ExitRecord> _exitRecords = [];

    // 换层 Z 不变而未写换层回抽（will_move_z）：其后首次空驶位置未知时照原版先回抽（needs_retraction），对象片段则写在 EXCLUDE_OBJECT_START 之前。
    private bool _layerRetractPending;

    public GcodeWriter(WriterJob job, ITemplateRunner templates, LineFamilyTable families)
    {
        _job = job ?? throw new ArgumentNullException(nameof(job));
        _s = job.Settings;
        _templates = templates ?? throw new ArgumentNullException(nameof(templates));
        Stream = new GcStream();
        if (_s.ExtrusionRateSlope > 0)
        {
            Stream.ExtrusionBlocks = [];
        }

        _e = new GcEmitter(families, Stream) { Comments = _s.GcodeComments };
        _m = new MotionState(families, _s.ZOffsetNm);
        _acc = new ExtrusionAccumulator(_s.Filaments.Count);
        _retracted = new long[_s.Filaments.Count];
        _semmRetracted = new long[_s.Filaments.Count];
        _retractFrom = new int[_s.Filaments.Count];
        Array.Fill(_retractFrom, -1);
        _tool = job.InitialFilament;
        _e.Tool = _tool;
        _towerUnitNm = TowerEUnit.FromLineFamilies(families);           // 由 move.tower 的 E 精度推导（与 P7t 同一来源）
        _used = new bool[_s.Filaments.Count];
        if (job.Plan is ToolchangePlan plan)
        {
            foreach (FilamentId f in plan.FirstUseOrder)
            {
                _used[f.Value] = true;
            }
        }

        _used[_tool.Value] = true;
    }

    /// <summary>第 2 层（输出层号 1）喷嘴温度从首层值切到其余层值〔Lix GCode.cpp 的对外行为〕：
    /// <c>ooze_prevention</c> 为真时只切当前工具，否则按耗材号升序切全部用到的耗材；<c>nozzle_temperature</c> &gt; 0 且不等于首层值时写。
    /// 用到的耗材号最大值 &gt; 0 时带 T（原版写出器的多挤出机标志）。升幅超过 <see cref="SecondLayerSettleC"/> 时改写 M109 等温。</summary>
    private void SecondLayerNozzleTemperatures()
    {
        int maxUsed = -1;
        for (int f = 0; f < _used.Length; f++)
        {
            if (_used[f])
            {
                maxUsed = f;
            }
        }

        for (int f = 0; f < _used.Length; f++)
        {
            if (!_used[f] || (_s.OozePrevention && f != _tool.Value))
            {
                continue;
            }

            var id = new FilamentId(f);
            FilamentSettings fs = _s.Filament(id);
            int t = fs.NozzleTemperature;
            if (t <= 0 || t == fs.NozzleTemperatureInitialLayer)
            {
                continue;
            }

            bool wait = t - fs.NozzleTemperatureInitialLayer > SecondLayerSettleC;
            CheckNozzleTemp(id, t);
            NoteTemp(id, t, confirms: wait);
            if (TempWithTool(maxUsed))
            {
                _e.Line(wait ? "temp.layer2_wait" : "temp.layer2", GcEmitter.A("t", t), GcEmitter.A("n", f));
            }
            else
            {
                _e.Line(wait ? "temp.layer2_single_wait" : "temp.layer2_single", GcEmitter.A("t", t));
            }
        }
    }

    /// <summary>引擎上次写出的热床温度（原版写出器 m_last_bed_temperature：值相同不再写）；未写过为 null。</summary>
    private int? _lastBedTemp;

    /// <summary>第 2 层起的热床温度（M140）：与引擎上次写出的热床值相同时不写〔Lix GCodeWriter set_bed_temperature〕。</summary>
    private void WriteOtherLayersBed()
    {
        if (_s.BedTemperatureOtherLayers > 0 && _lastBedTemp != _s.BedTemperatureOtherLayers)
        {
            _e.Line("temp.bed", GcEmitter.A("t", _s.BedTemperatureOtherLayers));
            _lastBedTemp = _s.BedTemperatureOtherLayers;
        }
    }

    /// <summary>第 2 层升温不等温的上限（°C）：与 U1 档案的等温容差 2 °C 取同值（写出器自有常量，不读校验器数据）。</summary>
    private const int SecondLayerSettleC = 2;

    /// <summary>仅供测试：每层冷却计划构造后回调（对照本引擎写出的 G-code 做模型自查）。生产代码不设置。
    /// 用 <see cref="System.Threading.AsyncLocal{T}"/>，并行运行的测试互不干扰。</summary>
    internal static readonly System.Threading.AsyncLocal<Action<LayerCoolingPlan>?> CoolingPlanObserver = new();

    /// <summary>本写出器是否报 G-code 逐层进度（<see cref="SliceProgress.ReportGcodeLayer"/>）：只有正式写出为 true，预备遍不报。层号照原版 <c>layers_to_print</c>
    /// 的序号（从 1 起）：最后一次换刀以上不写的空层、多头合层只写层头的细层都占号；逐件打印时每个物体从 1 重新数〔Lix GCode.cpp〕。</summary>
    public bool ReportsProgress { get; init; }

    /// <summary>本遍写出的进度区间：百分比按已写层数 / 总层数在 [From, To) 内推进。<see cref="ReportsProgress"/> 为 true 时每层照原版报
    /// "Generating G-code: layer n"；为 false 而区间非空时（预热第一遍、冷却遍）只在百分比变大时报 "Generating G-code"。
    /// 缺省 (80, 80)：报逐层时百分比固定 80（同原版），预备遍不报。</summary>
    public (int From, int To) ProgressBand { get; init; } = (SliceProgress.GcodeFrom, SliceProgress.GcodeFrom);

    private int _progressDone;
    private int _progressTotal;
    private int _progressReported = -1;

    /// <summary>仅供测试的故障注入：为真时绕过零 XY 位移判据，使退化段照旧经 <see cref="MotionState.TryMove"/> 写出，
    /// 用来证明只含 E 的正向行断言确实在起作用。生产代码不设置；用 <see cref="System.Threading.AsyncLocal{T}"/>，并行运行的测试互不干扰。</summary>
    internal static readonly System.Threading.AsyncLocal<bool> KeepZeroXySegmentsFault = new();

    /// <summary>本条路径中被跳过（写出位移不到 2 µm）而尚未由后续挤出行写出的 E（nm）；路径结束时作废（<see cref="DropCarried"/>）。</summary>
    private long _carriedNm;

    // 零长段顺延的 E（已计入 C）：由下一条普通挤出行一并写出（逐行独立取整之下仍不丢量）。
    private long _zeroCarryNm;
    private int _zeroCarryTool = -1;

    /// <summary>按 C − W 结转取整的一行（<see cref="ExtrusionAccumulator.Advance"/>：圆弧、悬垂降速段、无塔换刀等）：此前顺延未写的 E 已随本行一并写出，
    /// 同一耗材的零长段顺延记录随之清零，不再由下一条普通挤出行重复并入。</summary>
    private long AdvanceCarry(int filament, long deltaNm)
    {
        long units = _acc.Advance(filament, deltaNm, ExtrusionAccumulator.PlainUnitNm);
        if (_zeroCarryTool == filament)
        {
            _zeroCarryNm = 0;
            _zeroCarryTool = -1;
        }

        return units;
    }

    /// <summary>物体路径挤出行（G1、圆弧）的 E 单位数：照原版逐行独立取整（相对 E 每行写本行 dE，四舍五入远离零到 10⁻⁵ mm、不结转取整差〔Lix Extruder.cpp extrude、GCodeWriter.cpp emit_axis〕）：
    /// <paramref name="eMm"/> 为本行 double 的 dE，不经整数 nm；本行之前顺延未写的 E（零长段、不足 2 µm 的段，整数 nm）并入本行再取整。C 与 W 同步推进写出量。</summary>
    private long PlainExtrusionUnits(double eMm)
    {
        long pending = _carriedNm + (_zeroCarryTool == _tool.Value ? _zeroCarryNm : 0); // 换了耗材时零长段的量留在原耗材的 C 中
        _carriedNm = 0;
        _zeroCarryNm = 0;
        _zeroCarryTool = -1;
        if (pending != 0)
        {
            _acc.Add(_tool.Value, -pending);
        }

        double total = pending != 0 ? eMm + (pending / 1e6) : eMm;
        return _acc.AdvanceUnits(_tool.Value, ExtrusionMath.EUnits(total), ExtrusionAccumulator.PlainUnitNm);
    }

    /// <summary>跳过一段挤出：E 计入 C，由本路径下一条带 XY 的挤出行一并写出。</summary>
    private void CarrySkipped(long eNm)
    {
        _acc.Add(_tool.Value, eNm);
        _carriedNm += eNm;
    }

    /// <summary>路径结束时作废仍未写出的顺延 E（路径末尾不足 2 µm 的段丢弃）：否则会落到其后的回抽或空驶行，
    /// 使出口回抽量不等于登记值。量级不超过约 3 µm 段长的挤出量。</summary>
    private void DropCarried()
    {
        if (_carriedNm != 0)
        {
            _acc.Add(_tool.Value, -_carriedNm);
            _carriedNm = 0;
        }
    }

    /// <summary>仅供测试：跳过写出后的出口扫描（用来查看会被断言拦下的输出，或单独喂给 <see cref="ExitOrderCheck"/>）。生产代码不设置。</summary>
    internal static readonly System.Threading.AsyncLocal<bool> SkipExitOrderCheck = new();

    /// <summary>仅供测试的故障注入：为真时以空的出口记录做写出后扫描，使断言失败，用来端到端确认内部错误为退出码 70、不产出文件。</summary>
    internal static readonly System.Threading.AsyncLocal<bool> DropExitRecordsFault = new();

    public GcStream Stream { get; }

    /// <summary>H_max：已挤出的最大终点 Z。</summary>
    public long MaxExtrudedZNm => _hMax;

    /// <summary>运行时警告（按发出顺序；阶段包装经 <c>StageWarnings</c> 发出）。</summary>
    public IReadOnlyList<WriterIssue> Issues => _issues;

    /// <summary>机型间隙参数 <c>nozzle_height_mm</c> 的缺省值（<c>geometry.clearance</c>，2.5 mm；下发值只能收紧）。
    /// 写出器没有机型校准输入，取缺省值（TODO：机型校准文件接入后取生效值）。</summary>
    private const long NozzleHeightMachineNm = 2_500_000;

    /// <summary>床边界判定的容差：判定口径同校验器 X-BOUNDS.1，容差为 val_rules 的 bounds_xy_mm = 0.001 mm。
    /// 写出器与校验器不共享规则与状态，这里按规格条文单独取值。</summary>
    internal const long BoundsToleranceNm = 1_000;

    /// <summary>Δ_safe = max(1.5 mm, nozzle_height_mm, nozzle_height)，偏安全。</summary>
    private long DeltaSafeNm => Math.Max(Math.Max(1_500_000, NozzleHeightMachineNm), _s.NozzleHeightNm);

    /// <summary>无塔换刀留在片段内时（照原版次序）换刀前的余量：原版不另补抬，T 执行时的 Z 只由出口螺旋抬升与模板决定；我方只在它低于校验器 V-A.1 的底线
    /// （H_max + <c>rules.machine.tc_clear_min_mm</c> = 1.0 mm）时补抬到底线。</summary>
    private const long TowerlessClearNm = 1_000_000;

    private void ReportLayer(int layer)
    {
        (int from, int to) = ProgressBand;
        int percent = to > from && _progressTotal > 0 ? Math.Min(to - 1, from + (int)((long)(to - from) * _progressDone / _progressTotal)) : from;
        _progressDone++;
        if (ReportsProgress)
        {
            SliceProgress.ReportGcodeLayer(layer, percent);
        }
        else if (to > from && percent > _progressReported)
        {
            _progressReported = percent;
            SliceProgress.Report(percent, SliceProgress.GeneratingGcode);
        }
    }

    /// <summary>写出全部内容（P9 负责 M73、时间行与尾部统计段）。</summary>
    public GcStream Write(IReadOnlyList<OutputLayer> layers, IReadOnlyList<LayerToolpaths> paths)
    {
        try
        {
            return WriteCore(layers, paths);
        }
        finally
        {
            StopOverhangPrefetch(); // 成功、失败、取消一律等先行结束
        }
    }

    /// <summary>本层是否按螺旋花瓶后处理〔Lix GCode.cpp〕：螺旋开启、本层只有一个物体且无支撑；
    /// （层号 &gt; 0 或无 brim）且 层号 ≥ skirt_height 且无无限裙边；层号 ≥ 各墙所在区域的 bottom_shell_layers（物体上另设时取物体的）；每个区域墙路径 ≤ 1 条且无填充；本层无换刀。
    /// 原版按区域实体数判（一个岛的墙为一个实体，含开放细墙）；这里按墙路径数（开放、闭合都计），岛内另有细墙时不启用，偏严。</summary>
    private bool SpiralEnabled(OutputLayer layer, LayerToolpaths tp, PlannedLayer? planned)
    {
        if (_s.Spiral is not { } sp || (layer.Index == 0 && sp.HasBrim) || layer.Index < sp.SkirtHeight || sp.InfiniteSkirt)
        {
            return false;
        }

        if (planned is not null)
        {
            foreach (LayerStep step in planned.Steps)
            {
                if (step.Kind == LayerStepKind.Toolchange)
                {
                    return false;
                }
            }
        }

        int? obj = null;
        var loops = new Dictionary<(int Group, int Region), int>();
        foreach (ToolBlock b in tp.Blocks)
        {
            foreach (PathSegment seg in b.Segments)
            {
                foreach (ExtrusionPath p in seg.Paths)
                {
                    switch (p.Role)
                    {
                        case ExtrusionRole.OuterWall or ExtrusionRole.InnerWall or ExtrusionRole.OverhangWall:
                            // 底层数按墙所在区域（物体 / 修饰体上另设的 bottom_shell_layers），未另设时为全局〔OrcaSlicer GCode.cpp〕。
                            if (layer.Index < (_job.ObjectSettings?.ForFilament(_tool).RegionOwn(p)?.Spiral?.BottomShellLayers ?? sp.BottomShellLayers))
                            {
                                return false;
                            }

                            if (p.Source is PathSource src)
                            {
                                (int, int) key = (src.Group.Value, src.Region);
                                loops[key] = loops.GetValueOrDefault(key) + 1;
                                if (loops[key] > 1)
                                {
                                    return false;
                                }
                            }

                            break;
                        case ExtrusionRole.Skirt or ExtrusionRole.Brim:
                            break; // 裙边 / brim 不属物体层（已按层号判）
                        default:
                            return false; // 填充、支撑、塔
                    }
                }

                if (seg.Owner is ObjectRef o)
                {
                    if (obj is int known && known != o.ObjectIndex.Value)
                    {
                        return false;
                    }

                    obj = o.ObjectIndex.Value;
                }
            }
        }

        return obj is not null;
    }

    private bool[] _spiralLayers = [];
    private bool[] _spiralEntryLayers = [];

    private int[] _gcodeLayer = [];

    private bool[] _dropped = [];

    private int[] _droppedBelow = [];

    private long _lastLayerZ;

    private bool _liftAfterHeaderOnly;

    /// <summary>上一 G-code 层把出口推迟给其后的无塔换刀、对象片段仍打开：本层换层前模板也在片段内执行。</summary>
    private bool _exitDeferredOpen;
    /// <summary>层首普通无塔换刀之前已照原版写换层出口（不写 Z，<see cref="PlainTowerlessFirst"/>）、抬升要到换刀 <c>filament_end</c> 之后才写：
    /// 其间的层模板（换层前、换层、延时摄影、自定义 G-code）会动即判不支持，同出口推迟时的守卫。换刀开始时清除。</summary>
    private bool _plainTcLiftPending;

    private int? _lastExitEnd;

    private int? _headerOnlyExitEnd;

    /// <summary>上一层有混色子层组（原版 <c>mixed_sub_layer_groups</c> 非空）。</summary>
    private bool _prevSlotGroups;

    /// <summary>子层层末已先写擦嘴与 END、留到层头写的回抽与纯 Z：是否回抽、END 行。</summary>
    private (bool Retract, int? End)? _splitExit;

    /// <summary>子层层末已先写擦嘴与 END、出口交给本层第一步的无塔换刀（推迟出口）：END 行，回抽与抬升由换刀出口写。</summary>
    private int? _splitTowerlessEnd;

    // 无塔换刀前（出口擦嘴之后）的 XY（内部坐标），首条定位照原版按它判回抽。
    private Point2? _towerlessFrom;

    // 无塔换刀出口处原版写出器的抬升状态（重复 G1 Z 的判定用）：抬升起点 Z（打印坐标）与原版 m_lifted（nm）。
    private long _towerlessLiftBaseZ;
    private long _towerlessOrigLifted;

    private bool _spiralLayer; // 正在写的层按螺旋花瓶后处理

    /// <summary>
    /// 螺旋启用层的闭合墙路径从写出器当前位置的最近点进入（<see cref="InstanceOrderer.SpiralResplit"/>）。螺旋区域的环在本层不启用螺旋时
    /// （<see cref="ExtrusionPath.SpiralRing"/> 非空）照原版同样从当前位置切开，再裁接缝间隙（<see cref="InstanceOrderer.SpiralClip"/>）；其余原样。
    /// </summary>
    private ExtrusionPath SpiralEntry(ExtrusionPath p)
    {
        if (!p.Closed || p.Role is not (ExtrusionRole.OuterWall or ExtrusionRole.InnerWall or ExtrusionRole.OverhangWall) || (!_spiralLayer && p.SpiralRing is null))
        {
            return p;
        }

        ExtrusionPath q = _m.X is long x && _m.Y is long y ? InstanceOrderer.SpiralResplit(p, _job.Objects.Translation.ToInternal(new Point2(x, y))) : p;
        if (_spiralLayer)
        {
            return q;
        }

        if (_e.OutputLayer >= 0 && _e.OutputLayer < _spiralEntryLayers.Length)
        {
            _spiralEntryLayers[_e.OutputLayer] = true; // 切开点与裁停点不在输入路径的顶点上：W-1 对该层按螺旋启用层只查终点
        }

        return InstanceOrderer.SpiralClip(q);
    }

    /// <summary>各输出层是否按螺旋花瓶后处理（写完后有效；W-1 豁免用）。</summary>
    internal IReadOnlyList<bool> SpiralLayers => _spiralLayers;

    /// <summary>开压力均衡时第一遍写出收集的（输出层号，压力均衡与冷却之后的层时间 s），按输出次序。null 时不收集。</summary>
    internal List<(int Layer, double TAfterS)>? CoolingTimesOut { get; init; }

    /// <summary>正式写出时由第一遍得到的层时间（按输出层号，同号多块时按次序）：层冷却风扇照原版冷却缓冲按压力均衡与降速之后的层时间求值。</summary>
    internal IReadOnlyList<(int Layer, double TAfterS)>? CoolingFanTimes { get; set; }

    private Dictionary<int, Queue<double>>? _fanTimes;

    /// <summary>各输出层是否有在本层不启用螺旋、但照原版从当前位置切开的螺旋区域墙环（<see cref="SpiralEntry"/>；写完后有效）。</summary>
    internal IReadOnlyList<bool> SpiralEntryLayers => _spiralEntryLayers;

    /// <summary>螺旋平滑是否开启（W-1 整层豁免）。</summary>
    internal bool SpiralSmooth => _s.Spiral?.Smooth == true;

    private GcStream WriteCore(IReadOnlyList<OutputLayer> layers, IReadOnlyList<LayerToolpaths> paths)
    {
        ArgumentNullException.ThrowIfNull(layers);
        ArgumentNullException.ThrowIfNull(paths);
        if (layers.Count != paths.Count || layers.Count == 0)
        {
            throw new ArgumentException("layer plan and toolpaths must match and be non-empty (S-GC-000 §6: empty plate is not written)");
        }

        _calibLayerCount = layers.Count;
        ToolchangePlan? plan = _job.Plan;
        if (plan is null && _job.UsedFilamentCount != 1)
        {
            throw new ArgumentException("a multi-filament job needs the P7t toolchange plan (D-TC-001 2.10)");
        }

        // 逐件多耗材的扁平计划按实例层数之和，只走逐件分支。
        if (plan is not null && (plan.Sequential is null ? plan.Layers.Length != layers.Count : _job.Sequential is null))
        {
            throw new ArgumentException("toolchange plan must have one planned layer per output layer");
        }

        if (plan is not null && !ToolChange.TowerlessGate.Open)
        {
            RejectTowerless(plan);
        }

        _spiralLayers = new bool[layers.Count];
        _spiralEntryLayers = new bool[layers.Count];
        if (_job.Sequential is { } schedule)
        {
            // 逐件写出：层按实例反复回到低处，悬垂先行窗口不适用（不启动，查表时当场计算）。
            if (_job.HeaderOnlyZs.Count > 0)
            {
                throw SequentialUnsupported("header-only layers");
            }

            // 物体层网格不同：共用裙边按第一个实例的物体层号打（写出器以物体层视图调用，同原版 skirt_done 按物体层计）；
            // 防风墙与第一个物体同高、围住全部物体，其后的物体在墙内打（原版照写，V-A.9 会拒）：头下到墙内打后面的物体时，热端罩与横梁扫过墙体，
            // 回退原版同样照写，判 R2 安全拒绝 SEQ_DRAFT_SHIELD_ENCLOSED（比原版严）。
            bool gapped = false;
            foreach ((ObjectRef _, int[] outs) in schedule)
            {
                gapped |= outs[^1] != outs.Length - 1;
            }

            if (gapped && _job.Plan?.Skirt is { } skirt)
            {
                if (skirt.Infinite)
                {
                    throw new WriterSafetyRejectException(SequentialDraftShield());
                }

                // 裙边层表与层高按输出层网格排（跳过只有支撑的层、筏下按 mark_skirt_layers 排）：有这些层时按物体层号查不出原版的层与层高，仍判；
                // 只打第 0 层的裙边不受影响，照旧放行。合并裙边有逐件表时照原版按物体排，不再判。
                if (skirt.Height > 1 && skirt.SequentialHeights is null
                    && (skirt.SupportOnlyLayers is not null || (!skirt.PerObject && (skirt.OutputLayerZ is not null || !FromZero(skirt.Layers)))))
                {
                    throw SequentialUnsupported("per-object layer grids with a skirt above the first layer and support-only or raft layers");
                }
            }

            // 风扇提前与压力均衡按相邻同一输出层号的行成段处理：只有一层的实例与下一实例的第 0 层会连成一段、跨实例处理。
            for (int k = 0; k + 1 < schedule.Count; k++)
            {
                if (schedule[k].Layers.Length == 1 && (FanMoverPossible || _s.ExtrusionRateSlope > 0))
                {
                    throw SequentialUnsupported("a single-layer instance with fan speed-up or pressure equalization");
                }
            }

            WriteStart(layers[0]);
            _gcodeLayer = GcodeLayerNumbers(layers, _job.HeaderOnlyZs);
            _dropped = new bool[layers.Count];
            _droppedBelow = new int[layers.Count];
            OutputLayer seqLast = WriteSequentialLayers(layers, paths, plan, [.. schedule]);
            return WriteTail(seqLast);
        }

        StartOverhangPrefetch(layers, paths, plan);
        WriteStart(layers[0]);
        // 螺旋花瓶后处理器：平滑距离的百分比按开打时当前头的喷嘴直径〔Lix GCode.cpp〕。
        // 后处理按写出文本（G-code 坐标）工作：读行器起始 Z 为 z_offset〔Lix GCode.cpp〕，层顶断言也加 z_offset。
        SpiralVasePass? spiral = _s.Spiral is { } sp ? new SpiralVasePass(sp, _s.Filament(_tool).NozzleDiameterNm / 1e6, _s.ZOffsetNm / 1e6) : null;
        _emptyTailFrom = EmptyTailFrom(layers, paths, plan);
        _gcodeLayer = GcodeLayerNumbers(layers, _job.HeaderOnlyZs);
        _dropped = DroppedLayers(layers, paths, plan);
        _droppedBelow = new int[layers.Count];
        int lastEmitted = 0;
        for (int i = 0, below = 0; i < layers.Count; i++)
        {
            _droppedBelow[i] = below;
            if (_dropped[i])
            {
                below++;
            }
            else
            {
                lastEmitted = i;
            }
        }

        int headerOnlyNext = 0;
        long spiralPrevZ = 0; // 上一写出的输出层层顶（螺旋后处理的起点；去掉的空层不算）
        _progressTotal = layers.Count + _job.HeaderOnlyZs.Count; // 进度的总层数：输出层加只写层头的细层
        for (int i = 0; i < layers.Count; i++)
        {
            if (_dropped[i])
            {
                // 最后一次换刀以上的空层整层不写〔Lix GCode.cpp〕：不写层头、不占 G-code 层号。
                // 原版的进度在 process_layer 之前报，这一层照样报。
                ReportLayer(i + headerOnlyNext + 1);
                _prefetch?.Advance(i);
                continue;
            }

            // 多头合层跳过的细层：在本层之前按 Z 升序只写层头。
            for (; headerOnlyNext < _job.HeaderOnlyZs.Count && _job.HeaderOnlyZs[headerOnlyNext] < layers[i].ZNm; headerOnlyNext++)
            {
                if (i > 0)
                {
                    ReportLayer(i + headerOnlyNext + 1);
                    WriteHeaderOnlyLayer(_job.HeaderOnlyZs[headerOnlyNext], i + headerOnlyNext, layers[i], headerOnlyNext); // 其下有 i 个输出层与 headerOnlyNext 个只写层头的层
                }
            }

            LayerToolpaths tp = plan is null ? paths[i] : plan.Layers[i].Layer;
            PlannedLayer? planned = plan is null ? null : plan.Layers[i];
            bool last = i == lastEmitted;

            _prefetch?.Advance(i); // 先行窗口随写出前进，写过的层释放

            // 层开头切到本层第一个物体的设置〔Lix GCode.cpp〕，在冷却计划与层头之前。
            if (_job.ObjectSettings is { } os)
            {
                _selected = (layers[i], null, null);
                _s = os.ForFilament(_tool).AtLayerStart(layers[i]);
            }

            // 第 i 层的冷却计划在上一层（或开打区）写完之后、写第 i 层层头之前构造，起点取写出器此刻的状态。
            ReportLayer(i + headerOnlyNext + 1);
            _spiralLayer = _spiralLayers[i] = spiral is not null && SpiralEnabled(layers[i], tp, planned);
            UpdateCalibrationState(layers[i], i); // 校准件本层改值，在冷却计划之前
            _cooling = BuildCoolingPlan(layers[i], tp, planned, last);
            CoolingPlanObserver.Value?.Invoke(_cooling);
            int layerFrom = Stream.Lines.Count;
            _layerContoured = false;
            spiral?.Enable(_spiralLayer);
            WriteLayer(layers[i], tp, planned, last);
            if (spiral is not null)
            {
                int tailFrom = Stream.Lines.Count;
                spiral.ProcessLayer(Stream, layerFrom, last, (spiralPrevZ + _s.ZOffsetNm) / 1e6, (layers[i].ZNm + _s.ZOffsetNm) / 1e6, _layerContoured);
                for (int k = tailFrom; k < Stream.Lines.Count; k++)
                {
                    // 过渡出整圈抄了末层层头的 END（原版同样）：按螺旋出口登记，只查结构。
                    if (Stream.Lines[k].Text.StartsWith("EXCLUDE_OBJECT_END"u8))
                    {
                        _exitRecords[k] = new ExitOrderCheck.ExitRecord(null, null, null, null, Spiral: true);
                    }
                }
            }
            spiralPrevZ = layers[i].ZNm;
            StreamLayerDone();
        }

        if (plan?.FinalCp is FinalCpBlock cp)
        {
            WriteFinalCp(cp, layers[lastEmitted]);
        }

        return WriteTail(layers[lastEmitted]);
    }

    /// <summary>结束区与写完全部层之后的各项（逐层、逐件共用）。</summary>
    /// <summary>写完全部层之后的后处理里，回抽提前自查开始时的进度位置：大模型实测温度解析与回抽提前自查各占约一半。</summary>
    private const double TailMidpoint = 0.5;

    private GcStream WriteTail(OutputLayer lastLayer)
    {
        // 写完全部层之后的后处理：只有报进度的正式写出报，"Generating G-code" 在两个百分比之间按各步的实测耗时推进。
        SliceProgress.Milestones? tail = ReportsProgress ? SliceProgress.BeginMilestones(SliceProgress.WriterTailFrom, SliceProgress.EstimatePercent, SliceProgress.GeneratingGcode) : null;
        tail?.At(0);
        WriteEnd(lastLayer);
        if (_s.ExtrusionRateSlope > 0)
        {
            // 压力均衡：写完全部层之后、风扇重排之前，逐层平滑挤出块内的体积流量变化〔Lix GCode.cpp：生成 → 压力均衡 → 冷却 → 风扇重排〕。
            // 冷却在压力均衡之后照原版冷却缓冲求：写出时不预先降速，这里逐层计时、降速并改写可降速块的速度。
            new PressureEqualizer(_s.ExtrusionRateSlope, _s.ExtrusionRateSlopeSegmentLength, _s.ExtrusionRateSmoothingExternalOnly, _s.Filaments,
                new CoolingContext(_job.Settings, l => l >= 0 && l < _spiralLayers.Length && _spiralLayers[l], CoolingTimesOut)).Apply(Stream);
        }

        if (_s.FanSpeedupTimeS != 0 || _s.FanKickstartS > 0)
        {
            // 风扇提前与起转脉冲：写完全部层之后、温度解析与各项自查之前，逐层重排部件风扇行。
            new FanMover(_s.FanSpeedupTimeS, _s.FanSpeedupOverhangs, _s.FanKickstartS,
                p =>
                {
                    int s = MinPwm(SpeedPlanner.PartFanCount(p));
                    return _e.RenderCommented("fan.part", PartFanComment(s), GcEmitter.A("s", s));
                }).Apply(Stream);
        }

        if (AdaptivePaPossible)
        {
            ApplyAdaptivePa(); // 自适应压力提前在风扇提前之后（原版管线 cooling → fan_mover → pa_processor）
        }

        ResolveTemperatures();
        if (RetractAdvanceChecked)
        {
            tail?.At(TailMidpoint);
            CheckRetractAdvance();
        }

        CheckExtruderAreas();
        if (!DeferExitOrderCheck)
        {
            VerifyExitOrder();
        }

        InjectPreHeating(); // 多头预热预冷：原版在后处理（回扫预热、M73）之后另起一遍插入

        if (Streaming)
        {
            if (!_streamBroken)
            {
                HandOff(StreamObserver!, Stream.Lines.Count);
            }

            StreamObserver!.End(); // 总是结束输入（中断时 P9 核对弃用），后台消费随之结束
        }

        return Stream;
    }

    /// <summary>定稿前缀观察者（P9 第一遍提前消费）。只在 <see cref="Streaming"/> 为真时使用；观察者的生命周期（Begin、Abandon）由阶段管理。</summary>
    internal IGcStreamObserver? StreamObserver { get; set; }

    /// <summary>
    /// 流水是否生效：挂了观察者，且全局与各物体设置都不做风扇提前、不做压力均衡、不做自适应压力提前（三者都在写完全部层之后整体改行，并须在温度解析之前看到流）。
    /// 生效时温度解析在写出过程中按计划顺序增量进行（ResolvePending），结果与写完后统一解析相同。
    /// </summary>
    /// <summary>预热回扫计时的提前（<see cref="Estimate.BacktraceAhead"/>）：每写完一层交出到此为止的行，温度解析处由 <see cref="BacktraceTimer"/> 汇合。</summary>
    internal Estimate.BacktraceAhead? BacktraceAhead { get; set; }

    /// <summary>写完全部层之后是否不再回头改行：风扇提前、压力均衡、自适应压力提前都会改，打开任何一项时不提前计时（汇合时核对不过，白算一遍）。</summary>
    internal bool BacktraceAheadPossible => !FanMoverPossible && !(_s.ExtrusionRateSlope > 0) && !AdaptivePaPossible;

    internal bool Streaming => StreamObserver is not null && !FanMoverPossible && !(_s.ExtrusionRateSlope > 0) && !AdaptivePaPossible;

    private bool FanMoverPossible =>
        _job.ObjectSettings is { } os ? os.Any(static w => w.FanSpeedupTimeS != 0 || w.FanKickstartS > 0) : _s.FanSpeedupTimeS != 0 || _s.FanKickstartS > 0;

    /// <summary>换刀后按新耗材所在头重选写出设置〔Lix GCode.cpp 换刀时 <c>set_process_slot</c>〕：在最近一次选设置的时点
    /// （<see cref="_selected"/>）取新头的一份；此前未选过时取新头的全局设置。不按头分组时不做任何事。</summary>
    private void ReselectForTool()
    {
        if (_job.ObjectSettings is not { PerHead: true } os)
        {
            return;
        }

        ObjectWriterSettings h = os.ForFilament(_tool);
        _s = _selected switch
        {
            (_, ObjectIndex o, ExtrusionPath p) => h.ForPath(o, p),
            (_, ObjectIndex o, null) => h.For(o),
            (OutputLayer l, null, _) => h.AtLayerStart(l),
            _ => h.Global,
        };
    }

    /// <summary>将写进尾部的配置块各行，与 <see cref="FileFrame.WriteTail"/> 同一渲染。</summary>
    internal List<byte[]> RenderConfigBlock() => FileFrame.RenderConfigBlock(_e, _job.Frame);

    /// <summary>
    /// 为真时 <see cref="Write"/> 不在末尾做出口扫描，由调用方在写完后调 <see cref="VerifyExitOrder"/>（P8 让它与写出流守恒检查并行；两者只读写出流，
    /// 失败时先报出口扫描，与原顺序相同）。
    /// </summary>
    internal bool DeferExitOrderCheck { get; init; }

    /// <summary>同 <see cref="VerifyExitOrder"/> 的后台工作：只捕获写出流与出口记录表，不捕获写出器本身（写出器经作业持有 P7t 计划与路径）。
    /// 跳过与故障注入的开关在执行时读。</summary>
    internal Action ExitOrderWork()
    {
        GcStream stream = Stream;
        Dictionary<int, ExitOrderCheck.ExitRecord> records = _exitRecords;
        return () =>
        {
            if (!SkipExitOrderCheck.Value)
            {
                ExitOrderCheck.Verify(stream, DropExitRecordsFault.Value ? new Dictionary<int, ExitOrderCheck.ExitRecord>() : records);
            }
        };
    }

    /// <summary>出口扫描：失败为内部错误（70）。故障注入只供端到端测试：清空出口记录使断言失败。</summary>
    internal void VerifyExitOrder()
    {
        if (!SkipExitOrderCheck.Value)
        {
            ExitOrderCheck.Verify(Stream, DropExitRecordsFault.Value ? new Dictionary<int, ExitOrderCheck.ExitRecord>() : _exitRecords);
        }
    }

    /// <summary>无塔多耗材判"不支持"：有换刀事件而目的地不是塔时，在写第一行之前以与 <c>WriterSettingsBuilder</c> 相同形式的"不支持"结束（退出码 3）。</summary>
    internal static void RejectTowerless(ToolchangePlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        foreach (ToolchangeEvent evt in plan.Events)
        {
            // 有塔作业里离网格纯支撑层上的换刀不经塔（窄口），闸门关闭时同样放行。
            if (evt.Dest != PurgeDest.Tower && !evt.OffGridSupportSwitch)
            {
                const string message = "multi-filament printing without a prime tower is not supported in M4 (S-TC-001 3.4.4)";
                Pipeline.SupportReason reason = Pipeline.SupportReason.Of("config", "enable_prime_tower", "0", "E-SUP-CONFIG.key", ("problem", message));
                throw Pipeline.PipelineFailureException.Unsupported("E-SUP-CONFIG", reason);
            }
        }
    }

    // ---- 开打区 ----

    private void WriteStart(OutputLayer first)
    {
        // 挤出不低于首层：第 0 输出层 Z − 100 nm（容差）。
        _m.ExtrudeFloorNm = first.ZNm - ExtrudeFloorTolNm;
        WarnMissingFirmwareAccel();
        // file_start_gcode：文件第一行之前展开〔Lix GCode.cpp：模板非空时 writeln，在 HEADER_BLOCK_START 之前〕。
        _e.Section = StreamSection.Header;
        var fileStart = new TemplateCall(WriterInsertionPoint.FileStart, _tool, 0, 0, _m.GcodePosition(), TemplateRetracted(), new long[_retracted.Length]);
        if (_templates.HasTemplate(fileStart))
        {
            TakeOver(Run(fileStart));
        }
        _headFrom = Stream.Lines.Count;
        FileFrame.WriteHead(_e, _job.Frame);
        _headTo = Stream.Lines.Count;
        int definesFrom = Stream.Lines.Count;
        if (_s.ExcludeObject)
        {
            FileFrame.WriteObjectDefines(_e, _job.Objects); // 照原版只看 exclude_object〔Lix GCode.cpp〕
        }
        if (Stream.Lines.Count > definesFrom)
        {
            // W-GC-001：对象名含白名单 [A-Za-z0-9_.-] 与空格之外的字符，替换为 `_` 后每个对象告警一次，
            // 定位到该对象自己的第一条 DEFINE（每个 DEFINE 一行，按 FileFrame.DefineOrder 的次序写出）。
            List<(ObjectInfo O, ObjectInstanceInfo I)> order = FileFrame.DefineOrder(_job.Objects);
            var warned = new HashSet<int>();
            for (int d = 0; d < order.Count; d++)
            {
                ObjectInfo o = order[d].O;
                if (FileFrame.NameNeedsWarning(o.Name) && warned.Add(o.Index.Value))
                {
                    _issues.Add(new WriterIssue("W-GC-001", definesFrom + d, -1,
                        Messages.MessageTable.Text("W-GC-001", ("object", o.Index.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)))));
                }
            }

            if (definesFrom + order.Count != Stream.Lines.Count)
            {
                throw new InvalidOperationException("EXCLUDE_OBJECT_DEFINE lines do not match one per object instance");
            }
        }

        _e.Section = StreamSection.Prologue;
        // M106 S0、M106 P2 S0：照原版只在 auxiliary_fan 开且初始耗材 close_fan_the_first_x_layers ≠ 0 时写〔GCode.cpp〕。
        if (_s.AuxiliaryFan && (_s.Filament(_tool).Cooling is not { } startCooling || startCooling.CloseFanFirstLayers != 0))
        {
            WriteFan(0, 0, force: true);
        }

        _e.Section = StreamSection.StartTemplate;
        _e.Line("role.type", GcEmitter.A("role", "Custom"));
        int startFirst = Stream.Lines.Count;
        // 腔温等待：开打模板展开后不含 M141 / M191 时写在模板之前〔Lix GCode.cpp〕。
        TemplateOutcome start = Run(new TemplateCall(WriterInsertionPoint.MachineStart, _tool, 0, 0, _m.GcodePosition(), TemplateRetracted(), new long[_retracted.Length]),
            beforeText: text =>
            {
                WriteChamberWait(text);
                startFirst = Stream.Lines.Count;
            });
        _startTemplateFirst = startFirst;
        _startTemplateEnd = Stream.Lines.Count;
        _startFirstExtrusion = start.FirstExtrudingLine is int fe ? startFirst + fe : null;
        TakeOver(start);
        if (Macro.MacroSupportScan.IsBlankTemplate(start.Text))
        {
            // 开打模板为空白：照原版出文件，不补加热、归零；红色警告拦打印，校验器另按冷挤出拦。
            _issues.Add(new WriterIssue(GcWarnings.StartTemplateEmpty.Code, Stream.Lines.Count - 1, -1, Messages.MessageTable.Text("W-GC-043"))); // 阶段级：开打区没有自己的层
        }

        _e.Section = StreamSection.Prologue;
        if (_s.PreHeating is not null)
        {
            _e.Line("preheat.marker_start");   // 预热注入的开打标记：开打模板之后〔Lix GCode.cpp〕
        }

        WriteExhaustFan(_s.ExhaustFanDuringPrint);   // 打印中排气扇：开打模板之后、G90 之前〔Lix GCode.cpp〕
        _e.Line("mode.g90");
        _e.Line("mode.g21");
        _e.Line("mode.m83");
        _reassertModes = false; // 开打之后已写过一次，不重复
        _beforeInitialToolchange = Stream.Lines.Count - 1;

        if (_job.Plan?.Type1Tower is { } t1Plan)
        {
            Type1CheckPlan(t1Plan);   // type1：无起打预挤、初始耗材 = first_extruder()、无最终清料（D-WT1-001 C 块）
        }

        if (_job.Plan?.Initial is InitialToolchange init && init.MultiFilament)
        {
            if (_job.Plan.Priming is { } priming)
            {
                WritePriming(priming, init, first);   // 起打前预挤：初始换刀在首块里
                return;
            }

            WriteInitialToolchange(init, first);
            return;
        }

        // 单耗材：[G1 Z{z_tc}] → [G1 Y245] → [filament_start] → T{n} → M106 S0 → M106 P2 S0。
        // T 由引擎写，ΔZ_tpl = 0；filament_start 若使位置未知或改变 Z / Y，则在 T 之前再补一次。
        WriteSafeZAndY(layerForIssue: -1, withTemplate: false, 0);
        TemplateOutcome fs = Evaluate(WriterInsertionPoint.FilamentStart, layerNum: 0, layerZ: 0, filamentId: _tool);
        TakeOver(fs);
        WriteFilamentPressureAdvance(_tool);   // 初始耗材的压力提前：filament_start 之后、T 之前〔Lix GCode.cpp〕
        WriteSafeZAndY(layerForIssue: -1, withTemplate: false, 0);
        WriteToolSelect(_tool);
        AssertToolZ(Stream.NextPosition - 1, -1);
        AfterToolChange();
        SyncSnapshot();
        WriteFan(0, 0, force: true);
    }

    // ---- 逐层 ----

    private void WriteLayer(OutputLayer layer, LayerToolpaths tp, PlannedLayer? planned, bool lastLayer)
    {
        _e.Section = StreamSection.Layers;
        _liftLayer = ELayer(layer);
        _zones = tp.RetractZones;
        _crossingLayer = tp.Crossing;
        _crossingHead = true;

        ReadOnlySpan<LayerStep> steps = planned is null ? AllBlocks(tp) : planned.Steps;
        bool emptyTail = _openSegment is not null && layer.Index >= _emptyTailFrom;
        bool defers = !emptyTail && DefersLayerExit(steps, _job.Plan, _seqLayer >= 0 ? _seqOut : layer.Index) && !(_seqLayer >= 0 && SequentialMergedSkirtHere(layer));
        bool layerExit = _openSegment is not null && !emptyTail && !defers && !steps.IsEmpty;
        (Point2? Next, ExtrusionRole? Role, string? Comment) exitPlan = default;
        bool splitExit = false;
        if (defers && _prevSlotGroups && _openSegment is not null && _job.Plan is { Lane: null } dp && steps[0].Kind == LayerStepKind.Toolchange
            && dp.Events[steps[0].Index].Dest != PurgeDest.Tower)
        {
            // 推迟给无塔换刀的出口同样照原版在层末先写擦嘴（只走 XY）与 END，原地回抽到 r_tc 与纯 Z 仍由换刀出口写〔Lix GCode.cpp〕。
            _splitTowerlessEnd = CloseForTowerless(dp.Events[steps[0].Index]);
        }
        else if (layerExit && _prevSlotGroups)
        {
            // 上一层有混色子层组：照原版在层末（风扇行与 ;LAYER_CHANGE 之前）先写擦嘴（只走 XY）与 END，回抽与纯 Z 留在层头〔Lix GCode.cpp add_object_end_labels〕。
            exitPlan = LayerExitPlan(steps, tp, layer);
            ExitSegment(ExitKind.LayerChange, _m.Z ?? layer.ZNm, layer.ZNm, exitPlan.Next, crossingRole: exitPlan.Role, phase: ExitPhase.Close);
            splitExit = true;
        }

        _prevSlotGroups = tp.SlotGroups is { Count: > 0 };

        // 本层风扇行在 ;LAYER_CHANGE 之前（上一层末尾）。
        (int part, int aux) = FanTargets(_tool, GLayer(layer));   // 写出时的当前工具；层号与 T 取本层（即"下一层"，Q119-1）
        WriteFan(part, aux, force: _forceFanNext);
        _forceFanNext = false;

        _e.OutputLayer = _seqLayer >= 0 ? _seqOut : layer.Index; // 逐件时 layer 为物体层视图，层标记取真实输出层号
        _e.Line("layer.change");
        _e.Line("layer.z", GcEmitter.A("z", layer.ZNm));
        long headerHeight = layer.ZNm - _lastLayerZ; // 与上一 G-code 层的 Z 差（有只写层头的层时照原版取到它）
        _e.Line("layer.height", GcEmitter.A("h", headerHeight));
        _lastHeight = headerHeight; // 层头已写本层层高；之后路径高度每次变化都写，含回到层高〔Lix GCode.cpp〕
        TimelapseLayerStart(_lastLayerZ);
        TimelapseFarthestLayer(layer, tp); // 最远点延时摄影：本层最远点
        _wrappingInserted = false;
        _lastLayerZ = layer.ZNm;
        _laneModelZ += headerHeight / 1e6;   // 分道塔离塔判定用的模型层 Z：照原版逐层累加的 double

        TakeOver(BeforeLayerChangeGuarded(ELayer(layer), layer.ZNm, layer));

        FilamentSettings fil = _s.Filament(_tool);
        bool exitDeferred = false;
        bool liftPending = false;
        if (splitExit)
        {
            long? splitStart = LocalZLayerStartZ(steps, tp, layer);
            ExitSegment(ExitKind.LayerChange, _m.Z ?? layer.ZNm, splitStart ?? layer.ZNm, exitPlan.Next, layerChangeComment: exitPlan.Comment, phase: ExitPhase.Finish,
                deferLift: splitStart is null && LayerExitDefers(steps, tp, layer));
        }
        else if (emptyTail)
        {
            // 上一层的对象片段是全件最后一段，其后只剩空层（无任何引擎运动）：这是打印结束出口——一律回抽、不抬升、不写改 Z。
            ExitSegment(ExitKind.End, _m.Z ?? layer.ZNm, null, null);
        }
        else if (defers && _openSegment is not null && PlainTowerlessFirst(steps, _job.Plan, _seqLayer >= 0 ? _seqOut : layer.Index, _s))
        {
            // 本层第一步是普通无塔换刀（不经分道塔）：照原版先按换层出口写——片段内回抽（带擦嘴）、END，不写 Z；换刀再原地补回抽到 r_tc，
            // filament_end 之后螺旋抬升〔Lix GCode.cpp change_layer：retract(NormalLift) 懒抬升、travel_to_z
            // 不写；set_extruder：retract(true)；eager_lift(SpiralLift)〕。
            // END 之后仍只有一次回抽（X-STRUCTURE.22）。
            ExitSegment(ExitKind.HeaderOnly, _m.Z ?? layer.ZNm, null, null);
            _headerOnlyExitEnd = null;
            _plainTcLiftPending = true;
        }
        else if (defers)
        {
            exitDeferred = _openSegment is not null;
            _headerOnlyExitEnd = null; // 改 Z 由换刀出口写
            // 本层第一步是无塔换刀：换层出口交给换刀出口，一次原地回抽到 r_tc、纯 Z 抬到新层层顶 + h，
            // 不先按换层回抽 r 再补回抽（END 之后只有一次回抽，X-STRUCTURE.22）。
            // 分道塔的第一步（换刀或底座）同样交给进塔出口：出口纯 Z 直接到安全 Z。
        }
        else if (_openSegment is not null && steps.IsEmpty)
        {
            // 什么都不打的输出层（如多头各层高下某头没有路径的层）同只写层头的层：出口擦嘴只走 XY → END → 原地回抽，
            // 不写 Z，改 Z 留给其后实层的第一次空驶〔Lix GCode.cpp change_layer〕。
            ExitSegment(ExitKind.HeaderOnly, _m.Z ?? layer.ZNm, null, null);
            _headerOnlyExitEnd = _lastExitEnd;
            liftPending = true;
        }
        else if (_openSegment is not null)
        {
            // 上一层以对象片段结束：擦嘴只走 XY → END → 原地回抽 → 纯 Z（新层层顶 + h，或新层层顶）。
            exitPlan = LayerExitPlan(steps, tp, layer);
            long? localStart = LocalZLayerStartZ(steps, tp, layer);
            // 抬升推迟到本层第一次空驶（照原版换层螺旋抬升）：其后是裙边、对象块的第一条路径或普通塔（非 Local-Z / 子层、非螺旋花瓶层）。
            bool deferLift = localStart is null && LayerExitDefers(steps, tp, layer);
            ExitSegment(ExitKind.LayerChange, _m.Z ?? layer.ZNm, localStart ?? layer.ZNm, exitPlan.Next, crossingRole: exitPlan.Role, layerChangeComment: exitPlan.Comment, deferLift: deferLift);
        }
        else if (_liftAfterHeaderOnly && steps.IsEmpty)
        {
            liftPending = true; // 连续的空层：改 Z 继续留给其后的实层
        }
        else if (_liftAfterHeaderOnly && LocalZLayerStartZ(steps, tp, layer) is null && LayerExitDefers(steps, tp, layer) && DeferLiftAfterHeaderOnly(layer.ZNm, fil))
        {
            // 抬升推迟到本层第一次空驶（照原版懒抬升，螺旋 / 斜线），见 DeferLiftAfterHeaderOnly。
        }
        else if (_liftAfterHeaderOnly)
        {
            LiftAfterHeaderOnly(layer.ZNm, fil);
        }
        else if (_primedAtBoundary)
        {
            _primedAtBoundary = false; // 逐件对象间首次换入、料架起挤之后：不回抽，首条空驶不带回抽（同无塔换刀；END 之后只有一次回抽）
        }
        else if (fil.RetractWhenChangingLayer && _retracted[_tool.Value] == 0 && _m.Z != layer.ZNm)
        {
            // 换层回抽 + 擦嘴（上一层不以对象片段结束，如塔段；已回抽则不写；没有可擦的路径时原地回抽）。
            // Z 不变时不回抽（如首层：起始模板已到首层 Z），回抽留给其后需要回抽的空驶〔Lix GCode.cpp change_layer：will_move_z〕。
            if (_lastPath is not null)
            {
                RetractWithWipe(_lastPath, fil);
            }
            else
            {
                RetractInPlace(fil);
            }
        }
        else if (fil.RetractWhenChangingLayer && _retracted[_tool.Value] == 0)
        {
            _layerRetractPending = true;
        }

        _liftAfterHeaderOnly = liftPending;
        _exitDeferredOpen = exitDeferred;
        TimelapsePlain(layer);   // 延时摄影普通路径：换层之后、换层模板之前
        TemplateOutcome layerChange = Evaluate(WriterInsertionPoint.LayerChange, ELayer(layer), layer.ZNm);
        if (((exitDeferred && _openSegment is not null) || _splitTowerlessEnd is not null || _plainTcLiftPending) && layerChange.MakesXyzUnknown)
        {
            // 出口交给不经塔的换刀时换层模板在打开的对象片段内、未抬升时执行；模板会动（运动、G28 或不能证明不动的宏）即判不支持。
            throw DeferredExitTemplateMotion(layer);
        }

        TakeOver(layerChange);
        _e.Line("fan.layer_marker");
        WriteCalibrationLayer(layer); // 校准件的逐层指令与改值〔OrcaSlicer GCode.cpp〕
        // 加速度：首层设首层加速度，第 2 层设回缺省加速度；其余层不写，写出器记录的值跨层保留〔Lix GCode.cpp〕。
        if (layer.Index == 0)
        {
            WriteAccelValue(_s.HeaderAccelFirstLayer, "initial_layer", header: true);
            WriteHeaderJerk(_s.Jerk.HeaderFirstLayer);
        }

        // 逐件打印时每个实例的第 2 层都做一次（原版每个实例之后清 m_second_layer_things_done）。
        if (_seqLayer >= 0 ? layer.Index == 1 : ELayer(layer) == 1)
        {
            WriteAccelValue(_s.HeaderAccelSecondLayer, "default", header: true);
            WriteHeaderJerk(_s.Jerk.HeaderSecondLayer);
            SecondLayerNozzleTemperatures();
            WriteOtherLayersBed();
        }

        WriteCustomGcode(_job.CustomGcodeLayers is { } cgl ? cgl[layer.Index] : null, ELayer(layer), layer.ZNm, layer);
        _towerExit = null;                                               // 离塔擦嘴只在同一层内用（Z 为本层层顶）
        LayerCoolingPlan cooling = Cooling(GLayer(layer));
        _firstPathOfLayer = true;
        _segTop = layer.ZNm;
        _landTop = null;
        _subZ = null;
        _segSubZ = null;
        _passZ = null;
        _segLocalZ = false;

        // 裙边〔Lix GCode.cpp〕：层头之后、本层第一次换刀之前，用当前工具打全部圈，在对象片段之外。
        WriteSkirt(layer, cooling);

        // Local-Z 子层块照原版写在段区标记之间、物体标签之外（不论 gcode_comments）〔Lix GCode.cpp〕。
        foreach (LayerStep st in steps)
        {
            if (st.Kind == LayerStepKind.Block && tp.Blocks[st.Index].LocalZ)
            {
                _e.Line("localz.begin");
                _localZRegion = true;
                break;
            }
        }

        int lastBlockStep = -1;
        for (int i = 0; i < steps.Length; i++)
        {
            if (steps[i].Kind == LayerStepKind.Block)
            {
                lastBlockStep = i;
            }
        }

        // 分道塔：塔层为最后一次换刀所在层及其以下各层（原版 has_wipe_tower）。
        bool towerLayer = _job.Plan?.Lane is not null
            ? _job.Plan.Events.Length > 0 && layer.Index <= _job.Plan.Events[^1].OutputLayer
            : _job.Plan?.TowerLayerFor(layer.Index) is not null || _job.Plan?.IsCombinedAway(layer.Index) == true;
        if (_job.Plan?.Type1Tower is { } t1Layer)
        {
            towerLayer = Type1BeginLayer(t1Layer, layer);   // type1 塔：set_is_first_print(true) 与 next_layer()〔Lix GCode.cpp〕
        }

        int timelapseStep = TimelapseStep(steps, towerLayer);
        _timelapseIslandDue = TimelapseIslandLayer(_job.Timelapse, towerLayer);
        if (timelapseStep < 0 && steps.Length > 0)
        {
            WrappingDetection(layer);   // 缠绕检测：本层没有塔步骤时在第一个块之前
        }

        for (int i = 0; i < steps.Length; i++)
        {
            LayerStep step = steps[i];
            if (i == timelapseStep)
            {
                TimelapseTraditional(layer, layerEnd: false);   // 传统延时摄影：本层第一个塔段之前
                WrappingDetection(layer);                        // 缠绕检测：同一处，在延时摄影之后
            }

            switch (step.Kind)
            {
                case LayerStepKind.Block:
                    // 筏层也算有塔的层〔Lix ToolOrdering.cpp：物体底面以下每个筏层 has_wipe_tower 为真（塔的底座），不论本层是否真打塔〕；
                    // 只用于下面的角色复位，延时摄影 / 缠绕检测仍按实际塔层。
                    if (towerLayer || (_job.Plan is { } towerPlan && towerPlan.Towers.Length > 0 && GLayer(layer) < _s.RaftLayers))
                    {
                        // 有塔的层每个耗材块开头视同刚出塔〔Lix GCode.cpp：layer_tools.has_wipe_tower 时每次 toolchange 步骤之后
                        // m_last_processor_extrusion_role = erWipeTower〕：块内首条挤出照写 ;TYPE:、;WIDTH:、;HEIGHT:。
                        _lastRole = ExtrusionRole.PrimeTower;
                    }

                    // 块的最后一个片段不在块内结束：由其后的出口结束（下一块、换刀、塔收尾、下一层层头、末层 CP、打印结束）。
                    WriteBlock(tp.Blocks[step.Index], layer, CoolingCap(cooling, tp.Blocks[step.Index].Filament));
                    _finalWipeArmed = lastLayer && i == lastBlockStep && _job.Plan?.FinalCp is not null;
                    break;
                case LayerStepKind.Toolchange:
                    if (_job.Plan!.Type1Tower is { } t1Change && Type1TowerToolchange(step, _job.Plan.Events))
                    {
                        // type1 塔：原版 tool_change 的 else 一支；finish_layer = 本层最后一个塔步骤。
                        _t1PendingEvent = step.Index;   // 预热需求的锚点：本次换刀写出的 T 行
                        WriteType1Step(t1Change, _job.Plan.Events[step.Index].To.Value, Type1LastTowerStep(steps, _job.Plan.Events, i), layer);
                        _t1PendingEvent = null;
                        break;
                    }

                    WriteToolchange(_job.Plan!.Events[step.Index], layer, NextBlockStart(steps, i, tp), NextBlockStartZ(steps, i, tp), NextBlockSegment(steps, i, tp));
                    if (_job.Plan.Events[step.Index].Dest == PurgeDest.Tower && _job.Plan.Lane is null
                        && (i + 1 == steps.Length || steps[i + 1].Kind != LayerStepKind.TowerClosure))
                    {
                        // 出塔的压力提前〔Lix GCode.cpp append_tcr2〕；其后紧接塔收尾时与之同属一段，只在收尾之后写。
                        WriteFilamentPressureAdvance(_tool);
                    }

                    break;
                case LayerStepKind.TowerClosure:
                    if (_job.Plan!.Type1Tower is { } t1Close)
                    {
                        if (Type1ClosureIsSeparate(steps, _job.Plan.Events))
                        {
                            WriteType1Step(t1Close, _tool.Value, Type1LastTowerStep(steps, _job.Plan.Events, i), layer);   // type1 塔收层（D-WT1-001 C 块）；有换刀的层收层并在最后一次换刀里
                        }

                        break;
                    }

                    if (_job.Plan!.Lane is { } lane)
                    {
                        WriteLaneBase(lane, layer);   // 分道塔首层底座
                        break;
                    }

                    WriteTowerClosure(_job.Plan!.TowerLayerFor(layer.Index) ?? throw new InvalidOperationException("tower closure step without a tower layer"), layer);
                    WriteFilamentPressureAdvance(_tool);   // 出塔的压力提前
                    break;
                default:
                    throw new InvalidOperationException("unknown layer step");
            }

            // 跳过稀疏层的压缩塔：塔步骤之后下一步不是塔步骤（或本层结束）时回到层顶；塔层 Z 等于层顶时不写。
            if (step.Kind != LayerStepKind.Block && (i + 1 == steps.Length || steps[i + 1].Kind == LayerStepKind.Block))
            {
                RaiseFromTower(layer);
            }
        }

        LocalZRegionEnd(); // 本层只有子层块：层末结束段区
        TimelapseTraditional(layer, layerEnd: true);   // 本层没有塔段：层末插入
    }

    /// <summary>空层出口之后的实层（第一步是裙边、对象块或普通塔，<see cref="LayerExitDefers"/>）：原版空层只回抽、改 Z 与抬升都懒执行，到本层第一次空驶才按 <c>z_hop_types</c>
    /// 螺旋 / 斜线抬到层顶 + h〔Lix GCode.cpp change_layer、travel_to：lazy_lift〕。
    /// 照换层出口的推迟抬升（<see cref="FinishExit"/> 的 deferLift）登记：纯 Z 不写，空层出口记录允许其后第一条 XY 带 Z（不低于出口时的层顶）；
    /// 不能推迟（未回抽、不能抬升、普通抬升类型、出口记录不在）时返回 false，照旧在层头写纯 Z。</summary>
    private bool DeferLiftAfterHeaderOnly(long layerZNm, FilamentSettings fil)
    {
        FilamentSettings lf = LiftFil(fil);
        long prevTop = _m.Z ?? layerZNm;
        bool lift = _retracted[_tool.Value] > 0 && (TravelPlanner.CanLift(prevTop, lf) || TravelPlanner.CanLift(layerZNm, lf));
        if (!lift || lf.ZHopType == ZHopType.Normal || !_afterExit || _deferredLift is not null
            || _headerOnlyExitEnd is not int end || !_exitRecords.TryGetValue(end, out ExitOrderCheck.ExitRecord rec) || rec.ZLine is not null)
        {
            return false;
        }

        _deferredLift = (end, layerZNm + lf.ZHopNm, TravelPlanner.LiftComment, true);
        _exitRecords[end] = rec with { XyLiftFloorNm = prevTop + _s.ZOffsetNm };
        _headerOnlyExitEnd = null;
        return true;
    }

    /// <summary>结束本层的 Local-Z 段区（升回名义层之后）。</summary>
    private void LocalZRegionEnd()
    {
        if (_localZRegion)
        {
            _e.Line("localz.end");
            _localZRegion = false;
        }
    }

    /// <summary>上一 G-code 层只写层头：出口已在那一层写过（回抽、END），改 Z 留到本层；在第一次空驶之前补纯 Z，
    /// 高度与换层出口相同（回抽了且旧或新层层顶任一可抬升时新层层顶 + h，否则新层层顶）。空层不写 Z，旧层层顶即写出器当前 Z。</summary>
    /// <param name="forced">末层空 CP 块之前：照强制出口（<c>ExitKind.Forced</c>）可抬升即抬，不看是否回抽。</param>
    private void LiftAfterHeaderOnly(long layerZNm, FilamentSettings fil, bool forced = false)
    {
        if (!forced)
        {
            fil = LiftFil(fil); // retract_lift_enforce；末层空 CP 之前的强制抬升不受它管
        }

        long prevTop = _m.Z ?? layerZNm;
        bool lift = forced ? TravelPlanner.CanLift(layerZNm, fil)
            : _retracted[_tool.Value] > 0 && (TravelPlanner.CanLift(prevTop, fil) || TravelPlanner.CanLift(layerZNm, fil));
        long liftZ = lift ? layerZNm + fil.ZHopNm : layerZNm;
        int before = Stream.Lines.Count;
        if (_m.Z != liftZ)
        {
            Emit(_m.TryZ(_buf, liftZ, null, out int zn), zn, lift ? TravelPlanner.LiftComment : null);
        }

        // 这次纯 Z 是空层那次出口的改 Z：登记到该出口的记录上。
        if (Stream.Lines.Count > before && _headerOnlyExitEnd is int end && _exitRecords.TryGetValue(end, out ExitOrderCheck.ExitRecord rec))
        {
            _exitRecords[end] = rec with { ZLine = Stream.Lines.Count - 1, ZNm = liftZ + _s.ZOffsetNm };
        }

        _headerOnlyExitEnd = null;
    }

    /// <summary>
    /// 尾部空层的起始层号：自该层起每层都没有任何路径（块里的段全无路径）、没有换刀与塔段、不在裙边层内，且没有末层空 CP 块；没有尾部空层时为 int.MaxValue。
    /// 只认确定为空的层（判不准的按有运动），出口照常按换层写。
    /// </summary>
    private static int EmptyTailFrom(IReadOnlyList<OutputLayer> layers, IReadOnlyList<LayerToolpaths> paths, ToolchangePlan? plan)
    {
        if (plan?.FinalCp is not null)
        {
            return int.MaxValue;
        }

        int from = int.MaxValue;
        for (int i = layers.Count - 1; i >= 1; i--)
        {
            LayerToolpaths tp = plan is null ? paths[i] : plan.Layers[i].Layer;
            ReadOnlySpan<LayerStep> steps = plan is null ? AllBlocks(tp) : plan.Layers[i].Steps;
            if (layers[i].Index != i || plan?.Skirt?.PrintsOn(i) == true)
            {
                break;
            }

            bool empty = true;
            foreach (LayerStep st in steps)
            {
                if (st.Kind != LayerStepKind.Block)
                {
                    empty = false;
                    break;
                }

                foreach (PathSegment seg in tp.Blocks[st.Index].Segments)
                {
                    empty &= seg.Paths.Length == 0;
                }
            }

            if (!empty)
            {
                break;
            }

            from = i;
        }

        return from;
    }

    private static LayerStep[] AllBlocks(LayerToolpaths tp)
    {
        var steps = new LayerStep[tp.Blocks.Length];
        for (int i = 0; i < steps.Length; i++)
        {
            steps[i] = new LayerStep(LayerStepKind.Block, i);
        }

        return steps;
    }

    private void WriteBlock(ToolBlock block, OutputLayer layer, CoolingFeed? cap)
    {
        if (block.Filament != _tool)
        {
            throw new InvalidOperationException("block filament differs from the current tool: the P7t step sequence must change tools first (D-TC-001 2.4)");
        }

        ReadOnlySpan<PathSegment> segs = block.Segments;
        for (int si = 0; si < segs.Length; si++)
        {
            PathSegment seg = segs[si];
            if (seg.Paths.Length == 0)
            {
                continue;
            }

            _landTop = null; // 片段之前的逐物体裙边、i3 岛内插入在层顶打；本片段的子层 Z 在出口之前设

            // 逐物体裙边：本块第一次访问实例时、在其 brim 与对象片段之前打所在组的圈。
            if (seg.Attribution is ObjectRef visited)
            {
                WriteObjectSkirtGroup(visited, layer, cap);
            }

            // 进入对象片段时切到该物体的设置：裙边、brim 在切换之前，沿用上一份；其后的出口、空驶与挤出用本物体的〔Lix GCode.cpp〕。
            if (seg.Owner is ObjectRef owner && _job.ObjectSettings is { } os)
            {
                _selected = (null, owner.ObjectIndex, null);
                _s = os.ForFilament(_tool).For(owner.ObjectIndex);
            }

            // i3 岛内插入：片段第一条即填充（其岛没有先打的墙）时在进入片段之前插入，上一个片段由插入的出口结束。
            TimelapseIsland(seg, seg.Paths[0], layer);

            // 上一个片段（本块前一段，或上一块的最后一段）在此结束：层内出口，回抽与否按其后这次空驶判。
            if (_openSegment is not null)
            {
                WriteTravelAccel(seg.Paths[0], layer); // 空驶加速度在出口回抽之前（stop → SET_VELOCITY_LIMIT → 回抽）
            }

            CrossingBeginVisit(seg); // 对象片段即原版一次访问：init_layer 在裙边、brim 之后、空驶之前

            // Local-Z 子层路径〔Lix GCode.cpp：Z 不同时 retract(NormalLift) + travel_to_z(子层 Z)，子层之后回到名义层〕：
            // 照原版回抽后在原处改到新遍的 Z（向上或向下），其后空驶以新遍的 Z 为基准抬升。
            long segTop = seg.LocalZNm ?? layer.ZNm;
            if (block.LocalZ || _segLocalZ)
            {
                LocalZPassSwitch(segTop, layer, seg.Paths[0].EntryPoint);
                _segLocalZ = block.LocalZ;
            }
            else if (segTop != _segTop)
            {
                // 换到另一混色槽子层：从层顶出发时抬升推迟到其后这次空驶（照原版斜线抬升）；从子层 Z 出发时照旧纯 Z（不在层顶之下斜着走）。
                ExitSegment(ExitKind.Forced, _subZ ?? layer.ZNm, null, seg.Paths[0].EntryPoint, deferLift: _subZ is null && !_inTower);   // 槽子层：抬升以出发处的子层 Z 为基准（照原版）
                if (!_inTower && _deferredLift is null && _m.Z is long below && below < layer.ZNm)   // 推迟的换层抬升待写时不另升（螺旋自新层层顶起）
                {
                    // 在子层 Z 上：原地升回层顶（只向上），再走 XY〔原版 "Local-Z return to nominal layer"〕。
                    Emit(_m.TryZ(_buf, layer.ZNm, null, out int up), up, _s.GcodeComments ? "Local-Z return to nominal layer" : null);
                }

                _segTop = segTop;
            }

            if (!block.LocalZ)
            {
                LocalZRegionEnd(); // 名义部分起头：升回名义层之后结束段区
            }

            _landTop = seg.LocalZNm;
            WriterSettings? keepSettings = null;
            if (seg.LocalZNm is not null && _s.ReduceCrossingWall)
            {
                keepSettings = _s;
                _s = _s with { ReduceCrossingWall = false }; // 子层路径不做避免跨墙空驶
            }

            // 层内出口的抬升推迟到其后这次空驶（照原版 travel_to 斜线 / 螺旋抬升）：名义层上、不在塔上时。
            bool deferInLayer = !block.LocalZ && !_segLocalZ && _subZ is null && _passZ is null && !_inTower;
            ExitSegment(ExitKind.InLayer, _subZ ?? _passZ ?? layer.ZNm, null, seg.Paths[0].EntryPoint, seg.Paths[0], seg.Owner, seg.Paths[0].Role, deferLift: deferInLayer);
            _segSubZ = !block.LocalZ && seg.LocalZNm is long slotZ && slotZ < layer.ZNm ? slotZ : null;
            OpenSegment(block.LocalZ ? null : seg.Owner, seg.Paths[0], layer, retractBeforeStart: _inTower); // Local-Z 子层段不写物体标签
            _pathOwner = seg.Owner;
            foreach (ExtrusionPath p in seg.Paths)
            {
                if (seg.Owner is ObjectRef po && _job.ObjectSettings is { } pos)
                {
                    _selected = (null, po.ObjectIndex, p);
                    _s = pos.ForFilament(_tool).ForPath(po.ObjectIndex, p); // 区域类速度；无区域的路径为物体设置
                    if (seg.LocalZNm is not null && _s.ReduceCrossingWall)
                    {
                        _s = _s with { ReduceCrossingWall = false };
                    }
                }

                if (TimelapseIsland(seg, p, layer))
                {
                    OpenSegment(block.LocalZ ? null : seg.Owner, p, layer); // i3 岛内插入之后重新打开本对象片段
                }

                if (p.BeforeExternal is not null)
                {
                    WritePath(p.BeforeExternalPath(), layer, cap, _firstPathOfLayer); // 外墙环接缝内侧恢复回抽
                    _firstPathOfLayer = false;
                }

                WritePath(SpiralEntry(p), layer, cap, _firstPathOfLayer);
                _firstPathOfLayer = false;
            }

            if (seg.Owner is null && seg.Attribution is not null)
            {
                _crossing.DisableOnce(); // brim 之后到物体第一点的空驶不规划〔Lix GCode.cpp〕
            }

            StopSegment();                                               // END 由下一个出口写（stop → 擦嘴只走 XY → END）
            if (keepSettings is not null && _job.ObjectSettings is null)
            {
                _s = keepSettings;
            }
        }
    }

    /// <summary>角色、线宽、层厚注释〔Lix GCode.cpp _extrude〕：`;TYPE:` 只在角色与上一条挤出不同时写（换层不重置）；
    /// `;WIDTH:` 只在线宽变化时写；`;HEIGHT:` 只在层厚变化时写；上一条为擦拭塔（原版 `last_was_wipe_tower`）时 `;WIDTH:`、`;HEIGHT:` 一律写。</summary>
    private void WriteRoleTags(ExtrusionRole role, long widthNm, long heightNm)
    {
        bool afterTower = _lastRole == ExtrusionRole.PrimeTower;
        if (_lastRole != role)
        {
            _e.Line("role.type", GcEmitter.A("role", RoleText(role)));
            _lastRole = role;
        }

        if (afterTower || _lastWidth != widthNm)
        {
            _e.Line("role.width", GcEmitter.A("w", widthNm));
            _lastWidth = widthNm;
        }

        if (afterTower || heightNm != _lastHeight)
        {
            _e.Line("layer.height", GcEmitter.A("h", heightNm));
        }

        _lastHeight = heightNm;
    }

    /// <summary>进入 Local-Z 遍或从遍回到名义层的片段〔Lix GCode.cpp〕：
    /// 喷嘴所在 Z（片段之后为上一片段的打印 Z，塔段之后为塔上的 Z）与新遍的 Z 不同时回抽并在原处改到新 Z，向下也在原处；
    /// 有打开的片段时由出口写（回抽 → 纯 Z：能抬升时为新 Z + z_hop，即原版 travel_to_z 之后懒抬升的高度，否则为新 Z）。
    /// 其后遍内的出口、空驶与进塔以新 Z 为抬升基准。</summary>
    private void LocalZPassSwitch(long segTop, OutputLayer layer, Point2 next)
    {
        long here = _inTower && _openSegment is null && _m.Z is long tz ? tz : _segTop;
        if (segTop != here)
        {
            string? comment = _s.GcodeComments ? (segTop == layer.ZNm ? "Local-Z return to nominal layer" : "Local-Z path pass") : null;
            if (_openSegment is not null)
            {
                ExitSegment(ExitKind.LocalZPass, _segTop, segTop, next, layerChangeComment: comment);
            }
            else if (_inTower)
            {
                // 塔段之后（原版塔在名义层 Z）：离塔回抽在原处 → 改到新遍的 Z → 纯 Z 抬升（原版 NormalLift），其后空驶只走 XY 再落 Z。
                // 离塔抬升经 retract_lift_enforce 判定〔Lix GCode.cpp〕。
                FilamentSettings fil = _s.Filament(_tool);
                RetractLeavingTower(fil);
                Emit(_m.TryZ(_buf, segTop, SpeedPlanner.FeedMmPerMin(_s.TravelSpeedZ > 0 ? _s.TravelSpeedZ : SpeedPlanner.TravelSpeed(layer.Index == 0, _s)), out int zn), zn, comment);
                FilamentSettings lfl = LiftFil(fil);
                if (TravelPlanner.CanLift(segTop, lfl))
                {
                    Emit(_m.TryZ(_buf, segTop + lfl.ZHopNm, null, out int ln), ln, TravelPlanner.LiftComment);
                }

                _afterExit = true;
            }
            else if (!_afterExit && _lastPath is not null && _m.Z == here)
            {
                // 不写对象片段（exclude_object 与 gcode_label_objects 都为 0，没有打开的片段）而喷嘴刚在上一遍的 Z 上打完：同有标签时的出口——回抽（擦嘴照常）→
                // 纯 Z 在原处到新遍的 Z + z_hop（能抬升时）或新遍的 Z，其后空驶只走 XY 再落 Z〔Lix GCode.cpp〕。
                FilamentSettings fil = _s.Filament(_tool);
                bool lift = fil.RetractLengthNm > 0 && TravelPlanner.CanLift(here, LiftFil(fil));
                RetractWithWipe(_lastPath, fil);
                long z = lift ? segTop + LiftFil(fil).ZHopNm : segTop;
                if (_m.Z != z)
                {
                    Emit(_m.TryZ(_buf, z, null, out int zn), zn, lift ? TravelPlanner.LiftComment : comment);
                }

                _afterExit = true;
            }
        }

        _segTop = segTop;
        _passZ = segTop < layer.ZNm ? segTop : null;
    }

    private void WritePath(ExtrusionPath p, OutputLayer layer, CoolingFeed? cap, bool firstOfLayer)
    {
        FilamentSettings fil = _s.Filament(_tool);
        ReadOnlySpan<Point2> pts = p.Points;
        Point2 start = pts[0];
        TaskTranslation t = _job.Objects.Translation;

        // 空驶到起点：首条为换层（螺旋抬升），其余为层内（斜线抬升）。
        bool known = _m.X is not null && _m.Y is not null && _m.Z is not null;
        Point2 from = known ? t.ToInternal(new Point2(_m.X!.Value, _m.Y!.Value)) : start;
        double travelF = SpeedPlanner.FeedMmPerMin(SpeedPlanner.TravelSpeed(layer.Index == 0, _s));
        // 原版 _extrude 的 travel_to(first_point, …, "move to first " + description + " point")；按段写出时描述按首段。
        _travelComment = _s.GcodeComments ? "move to first " + (p.NoExtrusion ? BeforeExternalComment : (PiecesOf(p, layer, fil) is { Count: > 0 } firstPieces ? Description(firstPieces[0].Role) : Description(p))) + " point" : null;
        CrossingAfterToolchange(!known || from == start, start);

        // 推迟的出口抬升（FinishExit）：本次空驶照原版 travel_to 抬升（下面的一般分支，不再判回抽、避免跨墙按出口时的规划）。
        // 位置未知时由首条定位先抬到安全高度；起点与出口位置重合且 Z 已到时照旧走出口之后的零距离 XY。
        bool deferredLift = false;
        if (_deferredLift is { } pending)
        {
            // 换层出口的抬升只交给本层首条（螺旋分支照出口时的判定抬升）；否则补写原来的纯 Z。
            FilamentSettings plf = LiftFil(fil);
            long pBase = _subZ ?? _passZ ?? layer.ZNm;
            bool travelLifts = pending.LayerChange || (pBase == layer.ZNm && plf.ZHopNm > 0 && plf.ZHopType != ZHopType.Normal && TravelPlanner.CanLift(pBase, plf));
            deferredLift = known && _afterExit && travelLifts && (!pending.LayerChange || firstOfLayer) && (from != start || _m.Z != StartZ(p, _landTop ?? layer.ZNm));
            if (deferredLift)
            {
                _deferredLift = null;
                _afterExit = false;
                _liftExitEnd = pending.End;
            }
            else if (!known)
            {
                _deferredLift = null;
            }
            else
            {
                FlushDeferredLift();
            }
        }

        if (!known && _layerRetractPending)
        {
            RetractInPlace(fil); // 无对象片段时同 OpenSegment：位置未知的首次空驶先回抽（will_move_z）
        }

        _layerRetractPending = false;
        if (!known)
        {
            // 位置未知（开打模板、换刀之后等）：先在 G90 下抬到层顶 + z_hop 的绝对高度，再写同时含 X、Y 的首条定位运动，
            // 再落到层顶（不斜着下降横穿热床）。层顶即已打印的最高点，此高度不低于任何已打印部分。
            WriteTravelAccel(p, layer);
            if (_s.ReduceCrossingWall)
            {
                _crossing.Travel(true, false, start, start, null, false, false, default, out _); // 位置不明：不规划，只清一次性标志
            }

            Point2 bs = t.ToBed(start);
            if (layer.Index == 0)
            {
                // 首层（开打模板之后）照原版：先在当前高度走 XY，回抽且可抬升时再抬到首层 + z_hop，然后落到首层
                // 〔Lix GCode.cpp m_need_change_layer_lift_z、GCodeWriter travel_to_xyz〕。
                long land = _landTop ?? layer.ZNm;
                FilamentSettings flf = LiftFil(fil);
                Emit(_m.TryMove(_buf, bs.X, bs.Y, null, 0, travelF, out int fxy), fxy, _travelComment);
                if (_retracted[_tool.Value] > 0 && flf.ZHopNm > 0 && TravelPlanner.CanLift(land, flf) && _m.Z != land + flf.ZHopNm)
                {
                    Emit(_m.TryZ(_buf, land + flf.ZHopNm, null, out int fz), fz, _travelComment);
                }

                Emit(_m.TryZ(_buf, land, null, out int fd), fd, _travelComment);
            }
            else
            {
                long safeZ = layer.ZNm + Math.Max(fil.ZHopNm, 0);
                if (_m.Z is not long zNow || zNow < safeZ)
                {
                    Emit(_m.TryZ(_buf, safeZ, travelF, out int sz), sz, _travelComment);
                }

                Emit(_m.TryMove(_buf, bs.X, bs.Y, null, 0, travelF, out int tn), tn, _travelComment);
                Emit(_m.TryZ(_buf, _landTop ?? layer.ZNm, null, out int dz), dz, _travelComment);
            }
        }
        else if (_afterExit)
        {
            // 出口之后的第一次空驶：Z 已由出口写好（已抬起，或换层已到新层层顶），只走 XY 直线，再落 Z；不再斜线 / 螺旋抬升。
            _afterExit = false;
            WriteTravelAccel(p, layer);
            _requests.Clear();
            // 出口之后恒写一行 XY 空驶：起点与出口位置重合（如相邻两层起点相同且不回抽），或相差不到写出精度
            // （螺旋花瓶开启时非螺旋层的墙环从当前位置的最近点切开，起点与当前位置只差 1 nm，XY 文本不变）时都写零距离 XY，出口次序才以 XY 结束。
            // 原版同样：换层后 m_need_change_layer_lift_z 使 _extrude 恒调 travel_to，travel_to_xyz 照写 X Y〔OrcaSlicer GCode.cpp、GCodeWriter.cpp〕。
            // 起点 XY 文本与当前不同时本来就写两轴，不改输出。
            _m.RequireXy();

            List<Point2>? poly = CrossingAfterExit(from, start, p);
            if (poly is not null)
            {
                // 折线：出口已把 Z 写好，各点只走 XY。
                _requests.Add(new MotionRequest(MotionKind.Travel, poly[1].X, poly[1].Y, 0, true, false, 0, travelF));
                TravelPlanner.TravelRest(poly, _requests);
            }
            else
            {
                _requests.Add(new MotionRequest(MotionKind.Travel, start.X, start.Y, 0, true, false, 0, travelF));
            }

            long afterExitZ = _landTop ?? layer.ZNm;
            if (_m.Z != afterExitZ)
            {
                _requests.Add(new MotionRequest(MotionKind.ZMove, 0, 0, afterExitZ, false, true, 0, 0));
            }

            EmitRequests(t);
        }
        else if (from != start || _m.Z != StartZ(p, _landTop ?? layer.ZNm))
        {
            // 斜接缝照原版：空驶直接落到斜坡起点 Z——不抬升时与 XY 合成一条 G1 X Y Z，抬升时最后一条 Z 直落起点 Z
            // 〔Lix GCode.cpp：travel_to(first_point, …, get_sloped_z(slope_begin))〕。普通路径 landZ = 层顶。
            long landZ = StartZ(p, _landTop ?? layer.ZNm);
            long travel = TravelPlanner.TravelLengthNm(from, start);
            bool leavingTower = _inTower;
            long liftBase = _subZ ?? _passZ ?? layer.ZNm;   // 从槽子层 Z / Local-Z 遍 Z（物体或塔）出发时以该 Z 为抬升基准〔Lix GCode.cpp〕
            WriteTravelAccel(p, layer); // 回抽（含擦嘴）之前
            // 避免跨墙空驶：先规划，再按规划的折线判回抽；from = start 时原版不调 travel_to，不规划、不清标志。
            bool usedExternalOnce = false;
            List<Point2>? poly = deferredLift ? CrossingAfterExit(from, start, p) : _s.ReduceCrossingWall && from != start ? CrossingPlan(true, from, start, p, out usedExternalOnce) : null;
            RetractZones zones = firstOfLayer ? RetractZones.Empty : _zones; // 本层首条：空驶来自上一层，不按本层的块免回抽
            Point2 liftFrom = from, liftTo = poly is null ? start : poly[1]; // 自动抬升按擦嘴之前的空驶第一段判（原版 needs_retraction 在回抽之前）
            if (deferredLift)
            {
                // 出口已原地回抽（擦嘴在 END 之前只走 XY）：不再回抽。
            }
            else if (leavingTower || (poly is null
                ? TravelPlanner.NeedsRetract(travel, fil, _retracted[_tool.Value], _lastPath, p, _pathOwner, zones, _s.ReduceInfillRetraction, from, start)
                : TravelPlanner.NeedsRetract(poly, fil, _retracted[_tool.Value], _lastPath, p, _pathOwner, zones, _s.ReduceInfillRetraction)))
            {
                // 离塔一律回抽并抬升；离塔沿塔计划交来的路径擦嘴。
                if (_lastPath is not null && !leavingTower)
                {
                    RetractWithWipe(_lastPath, fil);
                }
                else if (leavingTower)
                {
                    RetractLeavingTower(fil);
                }
                else
                {
                    RetractInPlace(fil);
                }

                // 擦嘴走过 XY：抬升空驶从擦嘴终点起算〔Lix：擦嘴后 set_last_pos(擦嘴终点)〕。
                if (_m.X is long wx && _m.Y is long wy)
                {
                    Point2 wiped = t.ToInternal(new Point2(wx, wy));
                    if (wiped != from && _s.ReduceCrossingWall)
                    {
                        // 擦嘴移动了位置：从擦嘴终点重新规划，不看禁用一次〔Lix GCode.cpp〕。
                        poly = _crossing.Replan(wiped, start, CrossingGeo(p.Role), IsExternalRole(p.Role), IsSupportRole(p.Role), usedExternalOnce, _s.MaxTravelDetour);
                    }

                    from = wiped;
                }
            }

            _requests.Clear();
            FilamentSettings lf = LiftFil(fil); // retract_lift_enforce；离塔同样经它判定〔Lix GCode.cpp retract(…, auto_lift_type, true)〕
            // 推迟的换层抬升照出口时的判定（旧层层顶在抬升区间内即抬；跨界层见 _crossLiftPending）：原版 lazy_lift 在换层回抽时按当时（旧层）的 Z 判
            // 〔Lix GCodeWriter.cpp；GCode.cpp change_layer 先回抽、改 Z 推迟到空驶〕，抬升自新层层顶起。
            // 换层抬升的方式照原版 change_layer：Auto 与 Spiral 为螺旋，Slope / Normal 照各自写法（走下面的一般抬升分支）
            // 〔Lix GCode.cpp：Auto 强制 SpiralLift，其余 to_lift_type〕。
            bool crossing = firstOfLayer && _crossLiftPending;   // 跨界层的抬升照空驶的抬升方式（一般分支），不走换层螺旋（0.5n）
            _crossLiftPending = false;
            if (firstOfLayer && !leavingTower && !crossing && _retracted[_tool.Value] > 0 && (deferredLift || TravelPlanner.CanLift(layer.ZNm, lf)) && lf.ZHopNm > 0
                && lf.ZHopType is ZHopType.Auto or ZHopType.Spiral)
            {
                _requests.Add(new MotionRequest(MotionKind.Feed, 0, 0, 0, false, false, 0, travelF, Comment: TravelPlanner.SpiralLiftComment));
                Point2 first = poly is null ? start : poly[1]; // 折线：螺旋方向与抬升按第一段
                _requests.AddRange(TravelPlanner.SpiralLift(from, first, layer.ZNm, lf.ZHopNm, lf.TravelSlopeRad, lf.SpiralSegments));
                _requests.Add(new MotionRequest(MotionKind.TravelRestZ, first.X, first.Y, layer.ZNm + lf.ZHopNm, true, true, 0, 0));
                if (poly is not null)
                {
                    TravelPlanner.TravelRest(poly, _requests);
                }

                _requests.Add(new MotionRequest(MotionKind.ZMove, 0, 0, landZ, false, true, 0, 0, Comment: TravelPlanner.RestoreZComment));
            }
            else if (_retracted[_tool.Value] > 0 || leavingTower)
            {
                if (!leavingTower && _s.Spiral is null) // 花瓶模式原版换竖直抬升（lazy_lift spiral_vase），不看悬垂
                {
                    lf = TravelPlanner.AutoLift(lf, fil, liftFrom, liftTo, TravelPlanner.MaxZHopNm(_s), _zones); // 穿过悬垂区时螺旋
                }

                // 出塔而不能抬升时空驶留在层顶（出塔须写到层顶，AssertWrittenLift），落到斜坡起点 Z 由下面的竖直下降完成。
                // Local-Z：落点低于当前 Z 且不能抬升时空驶留在当前 Z，到终点上方再竖直落下（不斜着向下穿过已打印部分）。
                bool descending = _landTop is not null && _m.Z is long cz && cz > landZ;
                long? lift = (leavingTower || descending) && !TravelPlanner.CanLift(liftBase, lf) ? null : landZ;
                if (poly is null)
                {
                    TravelPlanner.TravelLift(from, start, liftBase, lf, travelF, 0, _requests, lift);
                }
                else
                {
                    TravelPlanner.TravelLift(poly, liftBase, lf, travelF, 0, _requests, lift);
                }
            }
            else if (poly is not null)
            {
                // 不回抽的折线：第一段到层顶，中间各点只走 XY，末点落到斜坡起点 Z〔Lix GCode.cpp〕。
                _requests.Add(new MotionRequest(MotionKind.Travel, poly[1].X, poly[1].Y, liftBase, true, true, 0, travelF));
                TravelPlanner.TravelRest(poly, _requests, landZ);
            }
            else if (_landTop is not null && _m.Z is long cz2 && cz2 > landZ)
            {
                _requests.Add(new MotionRequest(MotionKind.Travel, start.X, start.Y, 0, true, false, 0, travelF)); // Local-Z：同上，到终点再落 Z
            }
            else
            {
                _requests.Add(new MotionRequest(MotionKind.Travel, start.X, start.Y, landZ, true, true, 0, travelF));
            }

            if (leavingTower)
            {
                TowerTravelFault?.Invoke(_requests);
            }

            MarkLift();
            EmitRequests(t);
            if (leavingTower)
            {
                AssertWrittenLift(liftBase, lf, "leaving the tower");
            }

            if (_m.Z != landZ)
            {
                Emit(_m.TryZ(_buf, landZ, null, out int zn), zn, TravelPlanner.RestoreZComment);
            }
        }

        _inTower = false;
        _towerExit = null;
        _subZ = _segSubZ;
        DescendToSlope(p, layer, t); // 斜接缝：上面的空驶未落到斜坡起点 Z 时（首条定位、出口之后），在起点上方竖直落下
        if (p.ContourZNm is { } cz0)
        {
            ContourZMove(layer.ZNm + cz0[0]); // Z 抗锯齿：首点 Z 未到时补纯 Z 移动
        }

        _travelComment = null;

        if (_retracted[_tool.Value] > 0)
        {
            MotionRequest? d = TravelPlanner.Deretract(_retracted[_tool.Value], _restartExtraOnce ?? fil.RetractRestartExtraNm, fil.DeretractSpeed);
            _restartExtraOnce = null;
            _retracted[_tool.Value] = 0;
            if (d is MotionRequest dr)
            {
                _requests.Clear();
                _requests.Add(dr);
                EmitRequests(t);
            }
        }

        // 挤出加速度在恢复回抽之后、风扇与 ;TYPE: 之前〔Lix GCode.cpp〕；按段写出时取首段的角色。
        List<OverhangPiece>? pieces = PiecesOf(p, layer, fil);
        _piecesFor = null;      // 两个缓存只管本次写出（空驶到挤出之间）：同一路径对象再次写出时重新求
        _travelAccelFor = null;
        WriteAccel(pieces is { Count: > 0 } ? pieces[0].Role : p.Role, p.FirstLayer);
        if (pieces is null)
        {
            RoleChangeTemplates(p.Role, layer); // 按段写出时由 WriteOverhangPiece 在各段最后一次写加速度之后展开（原版每段一次 _extrude）
        }
        ApplyRoleFan(p.Role, layer, fil); // MC-2 第 5 款

        // 悬垂降速 / Overhang wall / 悬垂风扇〔Lix GCode.cpp〕：速度或风扇按段变化的路径按段写出（GcodeWriter.Overhang.cs）；其余照原写法。
        BeginSlope(p, layer.ZNm);
        if (pieces is not null)
        {
            int pieceLayer = SpeedPlanner.SpeedLayer(p, GLayer(layer), _s.RaftLayers);
            BeginAdaptivePa(PiecesAverageMm3(pieces)); // 按段写出 = 原版一条多段的环 / 多段路径
            foreach (OverhangPiece piece in pieces)
            {
                WriteOverhangPiece(piece, layer, cap, fil, pieceLayer, t, SpeedPlanner.SmallPerimeterSpeed(p, piece.Role, _s), ArcsOf(p, _s));
                _paSet = true;
            }

            EndSlope();
            EndOverhangFan(layer);
            _hMax = Math.Max(_hMax, WrittenTop(p, layer.ZNm));
            _lastPath = p;
            _lastPathLayer = pieceLayer;
            for (int i = pieces.Count - 1; i >= 0; i--)
            {
                if (pieces[i].Role != ExtrusionRole.GapInfill)
                {
                    _lastFillRole = pieces[i].Role; // 原版每段一条路径，取最后一条非缝隙填充段
                    break;
                }
            }

            _wipeSpeedSource = (p, pieceLayer, fil, _s);
            MoveInwardsBeforeTravel(p, pieces[^1].Role, fil, t);
            WipeInwardAfterLoop(p, fil, t);
            return;
        }

        WriteRoleTags(p.Role, p.WidthNm, p.HeightNm);
        BeginExtrusionBlock(p.Role);

        // 自适应压力提前的求值标记：闭合路径为原版的环，平均截面取几何截面；开放路径为单段，取有效截面。
        double k = ExtrusionMath.FlowFactor(p.Role, p.FirstLayer, fil, _s);
        double mm3 = EffectiveMm3(p.WidthNm, p.HeightNm, k);
        double ePerMm = ExtrusionMath.EPerMm(p.WidthNm, p.HeightNm, p.Role, p.FirstLayer, fil, _s, p.Slope?.FlowRatio ?? 1.0);
        BeginAdaptivePa(p.Closed ? ExtrusionMath.CrossSectionMm2(p.WidthNm, p.HeightNm) : 0);
        bool paEvaluated = p.NoExtrusion || AdaptivePaTag(p.Role, mm3, p.FirstLayer, fil); // 不挤出路径不求压力提前

        // 先按体积流量封顶得到 v_role，再与层降速封顶取小：快于 F_cap 的角色一律写 F_cap，慢于它的保留原值。
        int speedLayer = SpeedPlanner.SpeedLayer(p, GLayer(layer), _s.RaftLayers);
        double feed = SpeedPlanner.FeedMmPerMin(SpeedPlanner.ExtrusionSpeed(p, speedLayer, fil, _s));
        if (!paEvaluated)
        {
            AdaptivePaRamp(_paFeed, feed, mm3, p.Role, p.FirstLayer, fil);
        }

        if (!p.NoExtrusion)
        {
            _paFeed = feed;
        }
        CoolingFeed? cooled = null;
        bool joins = Config.OverhangCoolingThreshold.Joins(p.Role, fil.CoolingOrThrow().OverhangCoolingThresholdPercent, null); // 2.4.2：桥接类不带降速标记（D-CFG-015 2.2）
        MarkBlockCooling(joins);
        if (joins && cap is CoolingFeed fCap && !SpeedPlanner.OuterWallExempt(fil.CoolingOrThrow(), p.Role) && fCap.Slows(feed)) // 外墙豁免：dont_slow_down_outer_wall（先判豁免，豁免段不求降速后的 F）
        {
            feed = fCap.Apply(feed);
            cooled = fCap;
        }

        Emit(TryCooledFeed(feed, cooled, out int fn), fn);
        _extrudeComment = Description(p);
        int n = pts.Length + (p.Closed ? 1 : 0);
        if (p.NoExtrusion)
        {
            // 接缝内侧点到接缝点：不挤出、不写 F〔Lix GCode.cpp fake_path_wipe，force_no_extrusion〕。
            Point2 nb = t.ToBed(pts[1]);
            Emit(_m.TryMove(_buf, nb.X, nb.Y, null, 0, null, out int nm), nm, _s.GcodeComments ? BeforeExternalComment : null);
            n = 0;
        }

        bool minStep = WriteGrid.UsesMinStep(p.Role);
        _carriedNm = 0;
        PathArcs? arcs = ArcsOf(p, _s);
        for (int i = 1; i < n; i++)
        {
            // 圆弧链：一条 G2 / G3 写到链尾，中间点不写〔Lix GCode.cpp〕；写不了时照直线逐点写。
            if (arcs is not null && arcs.TryMatch(pts, p.Closed, i - 1, out Geo.Arcs.ArcSegment arc, out int end)
                && TryExtrudeArc(arc, ePerMm, t, SmallAreaFlow(p.Role, layer, arc.Length / 1e6)))
            {
                i = end;
                continue;
            }

            Point2 a = pts[i - 1];
            Point2 b = pts[i % pts.Length];
            (long? z, double ef) = p.ContourZNm is { } cz ? ContourStep(cz[i % pts.Length], p.HeightNm, p.Role, layer.ZNm, _m) : SlopeStep(a, b);
            double lengthMm = p.ContourZNm is { } cl ? ContourLengthMm(a, b, cl[i - 1], cl[i % pts.Length]) : ExtrusionMath.XyLengthMm(a, b); // 轮廓段按三维长度
            double saf = _s.SmallAreaFlow is null ? 1.0 : SmallAreaFlow(p.Role, layer, lengthMm);
            // dE = e_per_mm × L，再乘小面积补偿、轮廓 / 斜坡系数（原版次序〔Lix GCode.cpp〕）。
            double dE = ePerMm * lengthMm * saf * ef;
            long eNm = ExtrusionMath.MmToNm(dE); // 只供顺延（零长段、不足 2 µm 的段）计量
            Point2 bb = t.ToBed(b);
            if (!KeepZeroXySegmentsFault.Value && !(minStep ? _m.WouldWriteExtrusionXy(bb.X, bb.Y) : _m.WouldWriteXy(bb.X, bb.Y)))
            {
                // 输出中 XY 位移不到 2 µm 的挤出段（L = 0，或坐标按 3 位小数写出后与上一点相同或只差 1 µm 一类；WriteGrid.Keeps）：不写这一行，只把它的 E 计入 C，
                // 由下一条带 E 的行按 C − W 一并写出。否则基本规则省去 XY 后只剩 `G1 E…`，变成一次原地挤出。
                if (minStep)
                {
                    CarrySkipped(eNm);
                }
                else
                {
                    _acc.Add(_tool.Value, eNm); // 零长段照原写法顺延（不作废）
                    _zeroCarryNm = _zeroCarryTool == _tool.Value ? _zeroCarryNm + eNm : eNm;
                    _zeroCarryTool = _tool.Value;
                }

                if (p.ContourZNm is not null && z is long zc && ContourZMove(zc))
                {
                    Emit(_m.TryFeed(_buf, feed, out int rf), rf); // 只变 Z 的轮廓点：纯 Z 移动后恢复挤出速度
                }

                continue;
            }

            long units = PlainExtrusionUnits(dE);
            string? comment = saf != 1.0 ? SmallAreaFlowComment(ePerMm * lengthMm, lengthMm) : _extrudeComment; // 原版 oldE = e_per_mm × L
            Emit(_m.TryExtrude(_buf, bb.X, bb.Y, z, units, dE != 0, out int mn), mn, comment); // E 取整为 0 也写 E0（原版同）
            TimelapseInline(bb); // 最远点行内拍照
        }

        EndSlope();
        DropCarried();
        EndExtrusionBlock();
        _hMax = Math.Max(_hMax, WrittenTop(p, layer.ZNm));
        _lastPath = p;
        _lastPathLayer = speedLayer;
        _wipeSpeedSource = (p, speedLayer, fil, _s);
        if (p.Role != ExtrusionRole.GapInfill)
        {
            _lastFillRole = p.Role; // retract_lift_enforce 的上一条非缝隙填充角色
        }

        MoveInwardsBeforeTravel(p, p.Role, fil, t);
        WipeInwardAfterLoop(p, fil, t);
    }

    /// <summary>外墙环收尾的内收擦嘴（<see cref="WipeInward"/>）〔Lix GCode.cpp〕：在 <c>wipe_on_loops</c> 内移之后、离开本环之前，
    /// 沿偏向已写出内墙的路径只走 XY 擦一次（不回抽、不抬升，其后的空驶照常判回抽）；擦过的路径记入 <see cref="_wipeUsed"/>。每条路径写完都调用。</summary>
    private void WipeInwardAfterLoop(ExtrusionPath p, FilamentSettings fil, TaskTranslation t)
    {
        _wipeUsed = null;
        if (p.WipeSupport is null)
        {
            return;
        }

        WriterSettings ws = WipeSettings(p);
        double vw = ws.RoleBasedWipeSpeed
            ? SpeedPlanner.ExtrusionSpeed(p, _lastPathLayer, fil, ws)
            : ws.WipeSpeed;
        _requests.Clear();
        if (WipeInward.TryRequests(p, LoopWipeStart(p), _s, fil, vw, _paFeed, _requests))
        {
            EmitRequests(t);
            _wipeUsed = p;
        }

        _requests.Clear();
    }

    /// <summary>擦嘴路径 <paramref name="path"/> 已被内收擦嘴用掉（<see cref="_wipeUsed"/>）。</summary>
    private bool WipeUsed(ExtrusionPath path) => ReferenceEquals(_wipeUsed, path);

    /// <summary>外墙环收尾的内移（<see cref="LoopInwardMove"/>）〔Lix GCode.cpp〕：不挤出、不写 F 地走到内移点，
    /// 记下它作本路径擦嘴的起点（原版 set_last_pos 后 Wipe::wipe 以当前位置替换擦嘴路径首点）。每条路径写完都调用，不内移时清掉上一条的记录。</summary>
    private void MoveInwardsBeforeTravel(ExtrusionPath p, ExtrusionRole lastRole, FilamentSettings fil, TaskTranslation t)
    {
        _loopWipeStart = null;
        if (LoopInwardMove.Destination(p, lastRole, _s, fil.NozzleDiameterNm) is not Point2 dest)
        {
            return;
        }

        Point2 db = t.ToBed(dest);
        Emit(_m.TryMove(_buf, db.X, db.Y, null, 0, null, out int n), n, _s.GcodeComments ? "move inwards before travel" : null);
        _loopWipeStart = (p, dest);
    }

    /// <summary>刚写的路径为外墙环且已内移时，擦嘴从内移点起（<see cref="MoveInwardsBeforeTravel"/>）；否则 null。</summary>
    private Point2? LoopWipeStart(ExtrusionPath path) =>
        _loopWipeStart is { } w && ReferenceEquals(w.Path, path) ? w.Dest : null;

    /// <summary>一段挤出的小面积流量补偿系数〔Lix GCode.cpp〕：乘进该段的流量系数；物理第一层为输出层号 0。</summary>
    private double SmallAreaFlow(ExtrusionRole role, OutputLayer layer, double lengthMm) =>
        SmallAreaFlowCompensator.FactorFor(_s, role, layer.Index == 0, lengthMm);

    /// <summary>小面积流量补偿改动了的段的行尾说明：<c>gcode_comments</c> 开且原 E &gt; 0 时为描述加
    /// <see cref="SmallAreaFlowCompensator.CommentSuffix"/>〔Lix GCode.cpp〕，否则为描述本身。</summary>
    private string? SmallAreaFlowComment(double oldE, double lengthMm) =>
        _s.GcodeComments && oldE > 0 ? _extrudeComment + SmallAreaFlowCompensator.CommentSuffix(oldE, lengthMm) : _extrudeComment;

    private int _blockStart = -1;
    private byte _blockRole;

    /// <summary>压力均衡的挤出块从下一行（速度行的位置）开始（不开压力均衡时不做任何事）。</summary>
    /// <summary>上一条挤出路径的原版角色编号（原版 <c>m_last_extrusion_role</c>，初值 erNone = 0；只随挤出路径更新，塔段不更新）。</summary>
    private byte _lastPathRole;

    private static readonly WriterInsertionPoint[] RoleChangePoints =
        [WriterInsertionPoint.ChangeExtrusionRole, WriterInsertionPoint.FilamentChangeExtrusionRole, WriterInsertionPoint.ProcessChangeExtrusionRole];

    /// <summary>挤出角色变化时的三个模板〔Lix GCode.cpp〕：本条路径（按段写出时为本段）的角色与上一条不同时，
    /// 依次展开机器、耗材（当前耗材的元素）、工艺三个模板；空模板跳过，非空模板的展开文本之后原版一律加一个换行。
    /// 注入 <c>extrusion_role</c>、<c>last_extrusion_role</c>（解析器字串）、<c>layer_num</c> = 写出层号（<see cref="ELayer"/>，即原版 m_layer_index）+ 1、<c>layer_z</c> = 本层层顶。
    /// 位置在挤出加速度之后、角色注释之前。</summary>
    private void RoleChangeTemplates(ExtrusionRole role, OutputLayer layer)
    {
        byte r = PressureEqualizer.OriginalRole(role);
        byte last = _lastPathRole;
        _lastPathRole = r;
        if (r == last)
        {
            return;
        }

        (string, string) roles = (ParserRole(r), ParserRole(last));
        for (int k = 0; k < RoleChangePoints.Length; k++)
        {
            WriterInsertionPoint point = RoleChangePoints[k];
            if (RoleTemplateKnownEmpty(k))
            {
                continue;
            }

            var call = new TemplateCall(point, _tool, ELayer(layer) + 1, layer.ZNm, _m.GcodePosition(), TemplateRetracted(), new long[_retracted.Length], ExtrusionRoles: roles);
            if (!_templates.HasTemplate(call))
            {
                if (_templates is MacroTemplateRunner)
                {
                    _roleTemplateEmpty.Add((k, _tool.Value)); // 同一插入点、同一耗材的模板文本不变
                }

                continue;
            }

            TemplateOutcome o = Run(call);
            TakeOver(o);
            if (o.RawEndsWithBreak)
            {
                _e.TemplateText("\n"); // 原版 placeholder_parser_process(...) + "\n"：展开为空或已以换行结尾时多一空行
            }
        }
    }

    /// <summary>已知为空的角色变化模板（插入点下标，耗材）：<see cref="MacroTemplateRunner.HasTemplate"/> 对非原文调用只看插入点与当前耗材（模板文本取自不变的配置），
    /// 判过为空的不再构造调用、复制回抽数组。只对 <see cref="MacroTemplateRunner"/> 记。</summary>
    private readonly HashSet<(int Point, int Tool)> _roleTemplateEmpty = [];

    private bool RoleTemplateKnownEmpty(int point) => _roleTemplateEmpty.Count > 0 && _roleTemplateEmpty.Contains((point, _tool.Value));

    /// <summary>原版角色编号 → 模板用的角色字串〔Lix GCode.cpp extrusion_role_to_string_for_parser〕。</summary>
    private static string ParserRole(byte role) => role switch
    {
        1 => "Perimeter",
        2 => "ExternalPerimeter",
        3 => "OverhangPerimeter",
        4 => "InternalInfill",
        5 => "SolidInfill",
        6 => "TopSolidInfill",
        7 => "BottomSurface",
        8 => "Ironing",
        9 or 10 => "BridgeInfill",
        11 => "GapFill",
        12 => "Skirt",
        13 => "Brim",
        14 => "SupportMaterial",
        15 => "SupportMaterialInterface",
        16 => "SupportTransition",
        17 => "WipeTower",
        _ => "Mixed",
    };

    private void BeginExtrusionBlock(ExtrusionRole role)
    {
        if (Stream.ExtrusionBlocks is not null)
        {
            _blockStart = Stream.Lines.Count;
            _blockRole = PressureEqualizer.OriginalRole(role);
            _blockJoins = true;
        }
    }

    /// <summary>本块是否带原版的降速标记（<c>;_EXTRUDE_SET_SPEED</c>）：参与冷却降速的悬垂门槛判为不参与的路径不带（D-CFG-015 2.2）。</summary>
    private void MarkBlockCooling(bool joins) => _blockJoins = joins;

    private bool _blockJoins = true;

    /// <summary>压力均衡的挤出块到此结束（最后一条挤出行之后，原版 <c>;_EXTRUDE_END</c> 处）。</summary>
    private void EndExtrusionBlock()
    {
        if (Stream.ExtrusionBlocks is { } blocks && _blockStart >= 0)
        {
            blocks.Add(new ExtrusionBlock(_blockStart, Stream.Lines.Count, _blockRole, _blockJoins));
            _blockStart = -1;
        }
    }

    // ---- 结束区 ----

    private void WriteEnd(OutputLayer last)
    {
        // 末层最后一个对象片段在此结束（打印结束出口：一律回抽、不抬升）。
        ExitSegment(ExitKind.End, last.ZNm, null, null);

        // 末层空 CP 块之后（或任何未回抽的情形）先回抽。
        FilamentSettings fil = _s.Filament(_tool);
        if (_retracted[_tool.Value] == 0)
        {
            RetractInPlace(fil);
        }

        _e.Section = StreamSection.EndTemplate;
        _e.OutputLayer = last.Index + 1;
        EndSpiralLift(last, fil);
        WriteFan(0, 0, force: true);
        _e.Line("role.type", GcEmitter.A("role", "Custom"));
        if (_s.PreHeating is not null)
        {
            _e.Line("preheat.marker_end");     // 预热注入的结束标记：;TYPE:Custom 之后、各 filament_end 之前〔GCode.cpp〕
        }

        // 结束段 layer_z 照原版在各 filament_end 之前取一次此刻喷嘴 Z（打印坐标），filament_end 与 machine_end 共用；Z 未知时取末层顶〔Lix GCode.cpp〕。
        long endZ = _m.Z ?? last.ZNm;

        // 每个配置耗材的 filament_end（按槽位顺序，空模板不写）；单头多料时只写当前耗材的〔Lix GCode.cpp〕。
        if (_s.SingleExtruderMultiMaterial)
        {
            TakeOver(Evaluate(WriterInsertionPoint.FilamentEnd, ELayer(last) + 1, endZ, filamentId: _tool, current: _tool));
        }
        else
        {
            for (int f = 0; f < _s.Filaments.Count; f++)
            {
                TakeOver(Evaluate(WriterInsertionPoint.FilamentEnd, ELayer(last) + 1, endZ, filamentId: new FilamentId(f), current: new FilamentId(f)));
            }
        }

        TemplateOutcome machineEnd = Evaluate(WriterInsertionPoint.MachineEnd, ELayer(last) + 1, endZ);
        TakeOver(machineEnd);
        if (!TemplateRewrites.HasPrintEnd(machineEnd.Text))
        {
            // 结束模板没有 PRINT_END：缺它时加热器要等固件空闲 300 s 才关、喷嘴停在件上；照 U1 官方结束模板补一行。
            // W-GC-042 只进 warnings.json（诊断日志），Worker 不转发给应用、不出卡片（负责人 12-15：自动补 PRINT_END，不提示用户，D-VAL-004 第 7 项）。
            // 校验器 X-STRUCTURE.5 自 D-VAL-004 起只警告。
            _e.TemplateText("PRINT_END\n");
            _issues.Add(new WriterIssue(GcWarnings.PrintEndAdded.Code, Stream.Lines.Count - 1, -1, Messages.MessageTable.Text("W-GC-042"))); // 阶段级：结束区没有自己的层
        }

        if (_s.ChamberTemperature is not null)
        {
            _e.Line("chamber.off");                    // 结束关腔温：结束模板之后，不看模板〔GCode.cpp〕
        }

        WriteExhaustFan(_s.ExhaustFanOnCompletion);  // 打印后排气扇：结束模板之后〔GCode.cpp〕
        FileFrame.WriteTail(_e, _job.Frame);
        FixTotalLayerNumber();
    }

    /// <summary>打印结束的就地螺旋抬升（D-ENDWIPE-001 0.3）：最后一次回抽之后、关风扇与结束模板之前螺旋抬升 z_hop，喷嘴边转圈边离开顶面，把顶面与喷嘴之间的丝扯断
    /// 〔Bambu Studio 2.9.2.62 GCode.cpp 3595 <c>retract(false, true, LiftType::SpiralLift, true)</c> → GCodeWriter.cpp 539 <c>eager_lift</c>：
    /// 回抽长度 &gt; 0 且在抬升区间内才抬；位置已知时螺旋，整圈出床时退化为竖直〕。抬升判定、高度上限与写法同无塔换刀出口抬升（<see cref="TowerlessSpiralLift"/>）。
    /// 从喷嘴此刻的高度起抬（末层零件顶面，或末层空 CP 块之后的塔顶）；逐件打印的结束出口已纯 Z 抬过（<see cref="WriterSettings.ByObjectEndLift"/>），不再写；Z 未知时不写。
    /// 写在结束模板区段内：出口次序检查（<see cref="ExitOrderCheck"/>）的区间在该区段第一行处结束。</summary>
    private void EndSpiralLift(OutputLayer last, FilamentSettings fil)
    {
        if (_s.ByObjectEndLift || fil.RetractLengthNm <= 0 || _m.Z is not long z)
        {
            return;
        }

        FilamentSettings lf = LiftFil(fil);
        long hop = TowerlessLiftHopNm(z, lf, _s.PrintableHeightNm);
        if (hop == 0)
        {
            return;
        }

        TaskTranslation t = _job.Objects.Translation;
        bool spiral = _m.X is long && _m.Y is long;
        if (spiral)
        {
            _m.ForgetFeedText();
        }

        _requests.Clear();
        TowerlessLiftRequests(_requests, spiral ? t.ToInternal(new Point2(_m.X!.Value, _m.Y!.Value)) : null, z, hop, fil, TowerlessLiftFeed(last.Index, _s));
        EmitRequests(t);
    }

    private int _headFrom, _headTo;

    /// <summary>文件头 <c>; total layer number:</c> 照原版取全文 <c>;LAYER_CHANGE</c> 的行数〔Lix GCodeProcessor.cpp：后处理按分析时数到的层变标签个数填占位行〕。
    /// 螺旋花瓶过渡出抄了末层层头，每次多一个 <c>;LAYER_CHANGE</c>，原版计入文件头，不计入模板 <c>total_layer_count</c> 与文件尾 <c>; total layers count</c>。
    /// 头块先写，所以写完全文后数一遍，不等时原位改写该行（估算第一遍按行引用比对，见到改写即整份重算，结果不变）。</summary>
    private void FixTotalLayerNumber()
    {
        int n = 0;
        foreach (GcStreamLine l in Stream.Lines)
        {
            n += l.Text.SequenceEqual(";LAYER_CHANGE"u8) ? 1 : 0;
        }

        if (n == _job.Frame.TotalLayers)
        {
            return;
        }

        ReadOnlySpan<byte> prefix = "; total layer number: "u8;
        for (int i = _headFrom; i < _headTo; i++)
        {
            if (Stream.Lines[i].Text.StartsWith(prefix))
            {
                GcStreamLine total = Stream.Lines[i];
                total.Text = Encoding.ASCII.GetBytes("; total layer number: " + n.ToString(CultureInfo.InvariantCulture));
                return;
            }
        }
    }

    /// <summary>腔温等待（<c>set_chamber_temperature(max, true)</c>〔Lix GCodeWriter.cpp〕）：<c>auxiliary_fan</c> 开时前后包 <c>M106 P2 S255 </c> /
    /// <c>M106 P2 S0 </c>（照原版带尾随空格）。<paramref name="startText"/> 为开打模板展开后的文本，其中有以 <c>M141</c> 或 <c>M191</c> 起头的行时不写
    /// 〔GCode.cpp custom_gcode_sets_temperature(…, 141, 191, false)〕。</summary>
    private void WriteChamberWait(string startText)
    {
        if (_s.ChamberTemperature is not int t || SetsChamberTemperature(startText))
        {
            return;
        }

        if (_s.AuxiliaryFan)
        {
            _e.Line("chamber.fan_on");
        }

        _e.Line("chamber.wait", GcEmitter.A("t", t));
        if (_s.AuxiliaryFan)
        {
            _e.Line("chamber.fan_off");
        }
    }

    /// <summary>某行（跳过行首空格与制表符）以 <c>M</c> 起头、其后 strtol 读出的整数为 141 或 191（原版只看命令号即判"模板自设"）。</summary>
    internal static bool SetsChamberTemperature(string text)
    {
        foreach (string raw in text.Split('\n'))
        {
            ReadOnlySpan<char> t = raw.AsSpan().TrimStart(" \t");
            if (t.Length == 0 || t[0] != 'M')
            {
                continue;
            }

            t = t[1..].TrimStart(" \t\r\v\f");
            int sign = 1;
            if (t.Length > 0 && (t[0] == '+' || t[0] == '-'))
            {
                sign = t[0] == '-' ? -1 : 1;
                t = t[1..];
            }

            int n = 0;
            int digits = 0;
            while (digits < t.Length && char.IsAsciiDigit(t[digits]) && n < 100_000)
            {
                n = (n * 10) + (t[digits] - '0');
                digits++;
            }

            if (digits > 0 && sign * n is 141 or 191)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>引擎写的换刀行：<c>T{n}</c>（U1 的 T 是会移动的宏，其后重申模式）；<c>manual_filament_change</c> 开时为注释
    /// <c>; MANUAL_TOOL_CHANGE T{n}</c>，不执行、不重申。</summary>
    private void WriteToolSelect(FilamentId f)
    {
        if (_s.ManualFilamentChange)
        {
            _e.CommentedLine("tool.manual", "change extruder", GcEmitter.A("n", f.Value));
            return;
        }

        _e.CommentedLine("tool.select", "change extruder", GcEmitter.A("n", f.Value));
        // 照原版：引擎写的 T 之后不补写 G90 / M83。
    }

    /// <summary>排气扇行 <c>M106 P3 S{int(速度 / 100.0 × 255)}</c>（照原版 double 运算后截断）；速度为 null 时不写。</summary>
    private void WriteExhaustFan(int? speed)
    {
        if (speed is int v)
        {
            // gcode_comments 开时照原版带尾随空格的注释〔GCodeWriter.cpp〕。
            _e.CommentedLine("fan.exhaust", v == 0 ? "disable exhaust fan " : "enable exhaust fan ", GcEmitter.A("s", (int)(v / 100.0 * 255)));
        }
    }

    // ---- 片段、回抽、风扇、加速度 ----

    /// <param name="retractBeforeStart">离塔后的第一个片段：离塔回抽写在 <c>; printing object</c> 之后、<c>EXCLUDE_OBJECT_START</c> 之前（与原版同位），
    /// 使每个对象片段内回抽 / 回填成对；该对象被排除时固件跳过片段内运动，不会留下一次无回抽的回填。</param>
    /// <summary>片段注释的（对象号，副本号）。副本号照原版取 <c>PrintInstance::id</c>：只在开 exclude_object 时由 <c>set_object_info</c> 编号，
    /// 关时保持缺省 0〔Lix GCode.cpp、Print.hpp〕。</summary>
    private (int Id, int Copy) LabelOf(ObjectRef o)
    {
        (int id, int copy) = _job.Objects.Label(o.ObjectIndex, o.Instance);
        return (id, _s.ExcludeObject ? copy : 0);
    }

    private void OpenSegment(ObjectRef? owner, ExtrusionPath first, OutputLayer layer, bool retractBeforeStart = false)
    {
        if (_openSegment is not null)
        {
            // 每个片段都由 ExitSegment 结束；走到这里说明某个出口漏了，按内部错误处理。
            throw new InvalidOperationException("an object segment is still open when the next one starts (S-GC-001 3.9.2a exit not written)");
        }

        if (owner is ObjectRef o && _s.ObjectSegments)
        {
            ObjectInfo info = _job.Objects[o.ObjectIndex];
            if (_s.LabelObjects)
            {
                // 注释标签只看 gcode_label_objects，EXCLUDE_OBJECT 行只看 exclude_object〔Lix GCode.cpp〕。
                (int labelId, int labelCopy) = LabelOf(o);
                _e.Line("object.printing", GcEmitter.A("obj", FileFrame.ExcludeObjectName(info.Name)), GcEmitter.A("i", labelId), GcEmitter.A("c", labelCopy));
            }

            WriteTravelAccel(first, layer); // 空驶加速度在 ; printing object 之后、离塔回抽与 EXCLUDE_OBJECT_START 之前
            if (retractBeforeStart)
            {
                RetractLeavingTower(_s.Filament(_tool));
            }
            else if (_layerRetractPending && (_m.X is null || _m.Y is null))
            {
                // 位置未知的首次空驶照原版回抽（travel_to → needs_retraction），写在 START 之前，与原版同位〔Lix GCode.cpp〕。
                _layerRetractPending = false;
                RetractInPlace(_s.Filament(_tool));
            }

            if (_tlEntry is not null)
            {
                TowerlessEntryBeforeStart(); // 留段的无塔换刀：[首次使用的头回抽] → 推迟的 END（照原版）
            }

            if (_s.ExcludeObject)
            {
                _e.Line("object.start", GcEmitter.A("name", FileFrame.ExcludeName(_job.Objects, info, o.Instance)));
            }

            _openSegment = o;
            _segmentStopWritten = false;
            if (_tlEntry is not null)
            {
                TowerlessEntryAfterStart(); // 首条定位与恢复回抽在 START 之后（原版同位）
            }
        }

        if (_tlEntry is not null)
        {
            throw new InvalidOperationException("held tower-less toolchange entry not written at the next object segment (CanHoldSegment)");
        }
    }

    private void StopSegment()
    {
        if (_openSegment is ObjectRef o && !_segmentStopWritten)
        {
            if (_s.LabelObjects)
            {
                ObjectInfo info = _job.Objects[o.ObjectIndex];
                (int labelId, int labelCopy) = LabelOf(o);
                _e.Line("object.stop", GcEmitter.A("obj", FileFrame.ExcludeObjectName(info.Name)), GcEmitter.A("i", labelId), GcEmitter.A("c", labelCopy));
            }

            _segmentStopWritten = true;
        }
    }

    /// <summary>结束当前片段（写 stop 与 END）；返回 END 行在流中的下标（未写 END 时为 null）。只由 <see cref="ExitSegment"/> 调用。</summary>
    private int? CloseSegment()
    {
        int? endLine = null;
        if (_openSegment is ObjectRef o)
        {
            if (!_segmentStopWritten)
            {
                StopSegment();
            }

            if (_s.ExcludeObject)
            {
                _e.Line("object.end", GcEmitter.A("name", FileFrame.ExcludeName(_job.Objects, _job.Objects[o.ObjectIndex], o.Instance)));
                endLine = Stream.Lines.Count - 1;
            }

            _openSegment = null;
            _segmentStopWritten = false;
        }

        return endLine;
    }

    /// <summary>对象片段出口的种类（是否回抽）。</summary>
    private enum ExitKind
    {
        /// <summary>层内：回抽与否按其后那次空驶。</summary>
        InLayer,

        /// <summary>换层：<c>retract_when_changing_layer</c>；为 0 时按其后那次空驶。纯 Z 到新层层顶（+ h）。</summary>
        LayerChange,

        /// <summary>进塔（有塔换刀、塔收尾段）与末层空 CP 块之前：一律回抽。</summary>
        Forced,

        /// <summary>打印结束：一律回抽，不抬升；逐件打印时纯 Z 抬升（<see cref="WriterSettings.ByObjectEndLift"/>）。</summary>
        End,

        /// <summary>只写层头的层：擦嘴只走 XY → END → 原地回抽，不写 Z（原版改 Z 留到下一次空驶）。</summary>
        HeaderOnly,

        /// <summary>逐件打印换到下一个实例：一律回抽，纯 Z 到 <c>newTopNm</c>（已打印最高层顶 + z_hop）。</summary>
        NextObject,

        /// <summary>换到另一个 Local-Z 遍或回到名义层〔Lix GCode.cpp：retract(NormalLift) + travel_to_z〕：一律回抽，
        /// 纯 Z 在原处到 <c>newTopNm</c>（新遍的 Z）；能抬升时直接到 <c>newTopNm</c> + z_hop（原版改 Z 之后懒抬升的高度，空驶前在原处）。</summary>
        LocalZPass,
    }

    /// <summary>换层出口分两段写的阶段（子层层末照原版先写 END〔Lix GCode.cpp〕）。</summary>
    private enum ExitPhase
    {
        /// <summary>一次写完。</summary>
        Whole,

        /// <summary>只写到 END（层末，风扇行与 ;LAYER_CHANGE 之前）。</summary>
        Close,

        /// <summary>只写其后的原地回抽与纯 Z（层头里，换层前模板之后）。</summary>
        Finish,
    }

    /// <summary>对象片段出口，次序固定：
    /// stop → [擦嘴，只走 XY、不带 E] → <c>EXCLUDE_OBJECT_END</c> → [原地回抽，只带 E，全额 r] → [纯 Z：层内到层顶 + h；换层到新层层顶 + h 或新层层顶]。
    /// 无打开的片段时不做任何事。<paramref name="topNm"/> 为当前层顶（换层时为旧层层顶）；<paramref name="newTopNm"/> 只用于换层；
    /// <paramref name="next"/> 为其后那次空驶的终点（内部坐标；层内与换层判回抽用，未知时按回抽）。</summary>
    private void ExitSegment(ExitKind kind, long topNm, long? newTopNm, Point2? next, ExtrusionPath? nextPath = null, ObjectRef? nextOwner = null, ExtrusionRole? crossingRole = null, (long Z, double Feed)? forcedLift = null, string? layerChangeComment = null, long? toolchangeRetractNm = null, ExitPhase phase = ExitPhase.Whole, bool deferLift = false)
    {
        if (kind != ExitKind.InLayer && !deferLift)
        {
            FlushDeferredLift();
        }

        FilamentSettings fil = _s.Filament(_tool);
        bool retract;
        int? endLine;
        if (phase == ExitPhase.Finish)
        {
            (retract, endLine) = _splitExit ?? throw new InvalidOperationException("split layer-change exit finished without its END");
            _splitExit = null;
        }
        else
        {
            if (_openSegment is null)
            {
                return;
            }

            (retract, endLine) = CloseExit(kind, next, nextPath, nextOwner, crossingRole, toolchangeRetractNm, fil);
            if (phase == ExitPhase.Close)
            {
                _splitExit = (retract, endLine);
                return;
            }
        }

        FinishExit(kind, topNm, newTopNm, forcedLift, layerChangeComment, toolchangeRetractNm, fil, retract, endLine, deferLift);
    }

    /// <summary>推迟的出口抬升未由 WritePath 的空驶接走时，补写原来的纯 Z，并补登记到出口记录（出口文法照旧 [回抽] → [纯 Z] → XY）。</summary>
    private void FlushDeferredLift()
    {
        if (_deferredLift is not { } d)
        {
            return;
        }

        _deferredLift = null;
        if (_m.Z == d.Z)
        {
            return;
        }

        int before = Stream.Lines.Count;
        Emit(_m.TryZ(_buf, d.Z, null, out int zn), zn, d.Comment);
        if (Stream.Lines.Count > before && _exitRecords.TryGetValue(d.End, out ExitOrderCheck.ExitRecord r))
        {
            _exitRecords[d.End] = r with { ZLine = Stream.Lines.Count - 1, ZNm = d.Z + _s.ZOffsetNm, XyLiftFloorNm = null };
        }
    }

    /// <summary>出口前半：stop → [擦嘴，只走 XY] → <c>EXCLUDE_OBJECT_END</c>；返回是否回抽与 END 行。</summary>
    private (bool Retract, int? End) CloseExit(ExitKind kind, Point2? next, ExtrusionPath? nextPath, ObjectRef? nextOwner, ExtrusionRole? crossingRole, long? toolchangeRetractNm, FilamentSettings fil)
    {
        StopSegment();
        bool canRetract = _retracted[_tool.Value] == 0 && (toolchangeRetractNm ?? fil.RetractLengthNm) > 0;

        // 避免跨墙空驶：其后那次空驶在出口处规划（出口之后只走 XY），按折线判回抽；擦嘴移动了位置时从擦嘴终点重算。
        // 换层且换层回抽时原版先在换层处回抽（含擦嘴），空驶从擦嘴终点规划〔Lix GCode.cpp change_layer → travel_to〕。
        Point2? here = Here();
        bool plan = _s.ReduceCrossingWall && crossingRole is not null && next is not null && here is not null && here.Value != next.Value && kind is ExitKind.InLayer or ExitKind.LayerChange;
        bool afterLayerRetract = kind == ExitKind.LayerChange && fil.RetractWhenChangingLayer;
        List<Point2>? poly = null;
        bool usedExternalOnce = false;
        if (plan && !afterLayerRetract)
        {
            poly = CrossingPlan(true, here!.Value, next!.Value, crossingRole!.Value, out usedExternalOnce);
        }

        bool retract = canRetract && kind switch
        {
            ExitKind.InLayer => NextTravelNeedsRetract(next, fil, nextPath, nextOwner, poly),
            ExitKind.LayerChange => fil.RetractWhenChangingLayer || NextTravelNeedsRetract(next, fil, null, null, poly),
            _ => true,
        };

        if (retract && toolchangeRetractNm is null)
        {
            // 照原版在 END 之前回抽、边擦边回抽〔Lix GCode.cpp change_layer、travel_to：retract（含 m_wipe）之后 add_object_change_labels〕：
            // 片段以全额回抽 r 结束，FinishExit 不再原地回抽。
            _finalWipeMarker = _finalWipeArmed;
            if (_lastPath is not null)
            {
                RetractWithWipe(_lastPath, fil);
            }
            else
            {
                RetractInPlace(fil);
            }

            _finalWipeMarker = false;
        }
        else if (retract && _lastPath is not null)
        {
            // 换刀回抽量的出口（无塔换刀）照旧：擦嘴只走 XY，回抽在 END 之后原地。
            _finalWipeMarker = _finalWipeArmed;
            WipeXyOnly(_lastPath, fil);
            _finalWipeMarker = false;
        }

        _crossingPending = null;
        if (plan)
        {
            Point2 after = Here() ?? here!.Value;
            ExtrusionRole r = crossingRole!.Value;
            if (afterLayerRetract)
            {
                poly = after == next!.Value ? null : CrossingPlan(true, after, next!.Value, r, out _);
            }
            else if (after != here!.Value)
            {
                poly = _crossing.Replan(after, next!.Value, CrossingGeo(r), IsExternalRole(r), IsSupportRole(r), usedExternalOnce, _s.MaxTravelDetour);
            }

            _crossingPending = (next!.Value, poly);
        }

        // 换层：其后那次空驶（自擦嘴终点，按规划的折线）是否照 needs_retraction 回抽；下一条路径未知，只看长度与上一条挤出（FinishExit 用）。
        _exitTravelRetracts = kind == ExitKind.LayerChange && NextTravelNeedsRetract(next, fil, null, null, poly);
        _finalWipeArmed = false;
        int? endLine = CloseSegment();
        _lastExitEnd = endLine;
        return (retract, endLine);
    }

    /// <summary>出口后半：[原地回抽，只带 E，全额 r] → [纯 Z]，并登记出口记录。</summary>
    private void FinishExit(ExitKind kind, long topNm, long? newTopNm, (long Z, double Feed)? forcedLift, string? layerChangeComment, long? toolchangeRetractNm, FilamentSettings fil, bool retract, int? endLine, bool deferLift)
    {
        _crossLiftPending = false;
        double travelZFeed = SpeedPlanner.FeedMmPerMin(_s.TravelSpeedZ > 0 ? _s.TravelSpeedZ : SpeedPlanner.TravelSpeed(false, _s));
        if (kind == ExitKind.LayerChange && _spiralLayer && newTopNm is long spiralTop && _m.Z != spiralTop)
        {
            // 进入螺旋层：照原版先立即改到新层层顶（带空驶 Z 速度），回抽与抬升在其后〔Lix GCode.cpp change_layer〕。
            // 后处理以本层第一条不挤出的 Z 为基准求上一层层顶，抬升不得先于它。
            Emit(_m.TryZ(_buf, spiralTop, travelZFeed, out int sz), sz, layerChangeComment);
        }

        int? retractLine = null;
        bool inSegment = retract && _retracted[_tool.Value] > 0; // CloseExit 已在片段内回抽（canRetract 要求此前未回抽）
        if (retract && !inSegment)
        {
            int before = Stream.Lines.Count;
            RetractInPlace(fil, toolchangeRetractNm);
            retractLine = Stream.Lines.Count > before ? Stream.Lines.Count - 1 : null;
        }

        // 纯 Z：抬升登记（回抽确有发生、可抬升）；换层未登记时仍写到新层层顶。
        long? zTarget = null;
        bool lift = false;
        // retract_lift_enforce：强制出口（进塔、末层 CP、延时摄影）同样经它判定〔Lix GCode.cpp retract 的 can_lift；
        // 进塔 travel_to、延时摄影 retract(…, true) 都经此〕；分道塔进塔的安全 Z（forcedLift）不受它管。
        FilamentSettings lf = kind == ExitKind.Forced && forcedLift is not null ? fil : LiftFil(fil);
        switch (kind)
        {
            case ExitKind.InLayer:
                lift = retract && TravelPlanner.CanLift(topNm, lf);
                zTarget = lift ? topNm + lf.ZHopNm : null;
                break;
            case ExitKind.Forced:
                // 进塔 / 末层 CP 的空驶一律抬升（与现行 EnterTower 相同），r = 0 不回抽时也抬。
                lift = forcedLift is not null || TravelPlanner.CanLift(topNm, lf);
                zTarget = forcedLift?.Z ?? (lift ? topNm + lf.ZHopNm : null);   // 分道塔进塔：抬升直接到安全 Z
                break;
            case ExitKind.LayerChange:
                long newTop = newTopNm ?? throw new InvalidOperationException("layer-change exit without the new layer top");
                // 判定高度取旧层层顶；旧层不在区间时，其后空驶要回抽且新层层顶在区间内才抬（照原版）。
                bool crossLift = !TravelPlanner.CanLift(topNm, lf) && _exitTravelRetracts && TravelPlanner.CanLift(newTop, lf);
                lift = retract && (TravelPlanner.CanLift(topNm, lf) || crossLift);
                _crossLiftPending = lift && crossLift;
                zTarget = lift ? newTop + lf.ZHopNm : newTop;
                break;
            case ExitKind.LocalZPass:
                long passZ = newTopNm ?? throw new InvalidOperationException("Local-Z pass exit without the pass Z");
                lift = fil.RetractLengthNm > 0 && TravelPlanner.CanLift(topNm, lf);   // 原版 needs_lift 按回抽长度、lazy_lift 按改 Z 之前的高度判
                zTarget = lift ? passZ + lf.ZHopNm : passZ;
                if (lift && _m.Z == zTarget)
                {
                    // 下降的遍差恰为 z_hop（如 0.60 → 0.55、z_hop 0.05）：喷嘴已在新遍 Z + z_hop，原版原处降到遍 Z 又抬回同一高度，净无运动。
                    // 不写纯 Z、不登记抬升；其后空驶只走 XY 再落到遍的 Z（出口文法 [回抽] → XY）。
                    lift = false;
                    zTarget = null;
                }

                break;
            case ExitKind.NextObject:
                long clear = newTopNm ?? throw new InvalidOperationException("next-object exit without the clearance height");
                lift = clear > topNm;
                zTarget = clear;
                break;
            case ExitKind.End when _s.ByObjectEndLift:
                // 逐件打印的打印结束出口：纯 Z 到 z + h，h = max(0, min(z_hop, printable_height − z))，在结束模板之前。
                long h = Math.Max(0, Math.Min(fil.ZHopNm, _s.PrintableHeightNm - topNm));
                lift = h > 0;
                zTarget = lift ? topNm + h : null;
                break;
        }

        // 推迟抬升：确有原地回抽时不写纯 Z，抬升（与换层改 Z）交给其后第一次空驶照原版写〔Lix GCode.cpp change_layer：retract(SpiralLift)；
        // travel_to：lazy_lift 在第一条空驶上螺旋 / 斜线抬升，换层 Z 并入〕。原本的纯 Z 记下备用（FlushDeferredLift）。
        long? deferredFloor = null;
        if (deferLift && lift && lf.ZHopType != ZHopType.Normal && (retractLine is not null || inSegment) && (kind is ExitKind.InLayer or ExitKind.LayerChange || (kind == ExitKind.Forced && forcedLift is null)) && zTarget is long dz && _m.Z != dz && endLine is int de)
        {
            _deferredLift = (de, dz, TravelPlanner.LiftComment, kind == ExitKind.LayerChange);
            deferredFloor = topNm;
            zTarget = null;
            lift = false;
        }

        int? zLine = null;
        if (zTarget is long z && _m.Z != z)
        {
            int before = Stream.Lines.Count;
            // 纯 Z、不带 F（G1 Z{z + h}；沿用模态 F）。螺旋花瓶开启时换层（不抬升）照原版立即改 Z 并带空驶 Z 速度
            // 〔Lix GCode.cpp travel_to_z；GCodeWriter _travel_to_z 写 F〕。
            double? zFeed = forcedLift?.Feed ?? (_s.Spiral is not null && kind == ExitKind.LayerChange && !lift ? travelZFeed : null);
            Emit(_m.TryZ(_buf, z, zFeed, out int zn), zn, lift ? TravelPlanner.LiftComment : kind is ExitKind.LayerChange or ExitKind.LocalZPass ? layerChangeComment : null);
            if (Stream.Lines.Count > before)
            {
                zLine = Stream.Lines.Count - 1;
            }
        }

        if (lift && zLine is null)
        {
            throw new InvalidOperationException("object segment exit registered a lift but no pure Z line was written (S-GC-001 3.9.2a (iii))");
        }

        if (endLine is int e)
        {
            // 内联记录回抽量与出口纯 Z 的目标，写出后由 ExitOrderCheck 按文本核对。
            _exitRecords[e] = new ExitOrderCheck.ExitRecord(retractLine, retractLine is null ? null : toolchangeRetractNm ?? fil.RetractLengthNm, zLine, zLine is null ? null : zTarget + _s.ZOffsetNm,
                kind == ExitKind.LayerChange && (_seqLayer >= 0 ? _spiralLayer : _e.OutputLayer < _spiralLayers.Length && _spiralLayers[_e.OutputLayer]), // 逐件时同一输出层各实例可不同，取正在进入的这一层
                deferredFloor is long fl ? fl + _s.ZOffsetNm : null, inSegment ? fil.RetractLengthNm : null);
        }

        _afterExit = kind != ExitKind.End;
    }

    /// <summary>其后那次空驶是否回抽（与 <see cref="WritePath"/> 层内空驶同一判定）；终点或当前位置不明时按回抽。
    /// <paramref name="poly"/> 非空时按避免跨墙空驶规划的折线判。</summary>
    private bool NextTravelNeedsRetract(Point2? next, FilamentSettings fil, ExtrusionPath? nextPath = null, ObjectRef? nextOwner = null, List<Point2>? poly = null)
    {
        if (next is not Point2 n || _m.X is not long x || _m.Y is not long y)
        {
            return true;
        }

        if (poly is not null)
        {
            return TravelPlanner.NeedsRetract(poly, fil, 0, _lastPath, nextPath, nextOwner, _zones, _s.ReduceInfillRetraction);
        }

        Point2 from = _job.Objects.Translation.ToInternal(new Point2(x, y));
        return TravelPlanner.NeedsRetract(TravelPlanner.TravelLengthNm(from, n), fil, 0, _lastPath, nextPath, nextOwner, _zones, _s.ReduceInfillRetraction, from, n);
    }

    // ---- 避免跨墙空驶 ----

    /// <summary>原版 m_use_external_mp：裙边、brim 期间的空驶按外部规划。</summary>
    internal static bool IsExternalRole(ExtrusionRole role) => role is ExtrusionRole.Skirt or ExtrusionRole.Brim;

    /// <summary>原版支撑层：去支撑路径的空驶 m_layer 为支撑层。</summary>
    internal static bool IsSupportRole(ExtrusionRole role) => role is ExtrusionRole.Support or ExtrusionRole.SupportInterface or ExtrusionRole.SupportTransition;

    /// <summary>一次访问开始（原版 init_layer）：对象片段第一次写时清空边界缓存；换到另一个实例时下一次空驶按外部规划（原版 use_external_mp_once）。
    /// 同一片段只开始一次（换层出口可能先为本层第一段开始）。</summary>
    private void CrossingBeginVisit(PathSegment seg)
    {
        if (!_s.ReduceCrossingWall || seg.Owner is not ObjectRef o || ReferenceEquals(_crossingVisit, seg))
        {
            return;
        }

        _crossingVisit = seg;
        _crossingHead = false;
        _crossing.BeginVisit();
        if (_crossingLastOwner != o)
        {
            _crossing.UseExternalOnce();
        }

        _crossingLastOwner = o;
    }

    /// <summary>空驶所用的当前层几何：裙边、brim 段取本层第一个实例（原版层头的 <c>m_layer</c>），其余取当前访问的实例
    /// （访问开始时已更新，同原版先设 <c>m_layer</c> 再空驶）。</summary>
    private CrossingGeometry? CrossingGeo(ExtrusionRole role) => _crossingLayer?.For(IsExternalRole(role) ? null : _crossingLastOwner);

    /// <summary>进塔空驶的绕行点：开关打开时按 <see cref="CrossingTravel.TowerRoute"/> 展开；当前层为上一次访问的实例（本层还没有访问时为本层第一个实例），
    /// 上一次访问打的是支撑时取支撑层变体（原版 m_layer 未变）。</summary>
    private Point2[] CrossingTowerRoute(bool positionKnown, Point2 from, Point2[] waypoints, Point2 target)
    {
        if (!_s.ReduceCrossingWall)
        {
            return waypoints;
        }

        bool support = !_crossingHead && _lastPath is { } lp && IsSupportRole(lp.Role);
        positionKnown &= !_crossingUnclear;
        _crossingUnclear = false;
        return _crossing.TowerRoute(positionKnown, from, waypoints, target, _crossingLayer?.For(_crossingHead ? null : _crossingLastOwner), support, _s.MaxTravelDetour);
    }

    /// <summary>塔段之后（原版 append_tcr2 末 use_external_mp_once〔Lix GCode.cpp〕）：下一次空驶按外部规划。</summary>
    private void CrossingAfterTower()
    {
        if (_s.ReduceCrossingWall)
        {
            _crossing.UseExternalOnce();
        }
    }

    /// <summary>不经塔的换刀之后（无塔换刀、分道塔原地换刀；原版 set_extruder 写了换刀模板后 set_current_position_clear(false)〔Lix GCode.cpp〕）：
    /// 下一次空驶不规划，只清一次性标志（<see cref="CrossingPlan(bool, Point2, Point2, ExtrusionRole, out bool)"/>、<see cref="CrossingTowerRoute"/>）。
    /// 本引擎无塔换刀末已定位到下一块起点，其后空驶为零长、不规划，在此清标志（原版从换刀前位置 travel_to）。</summary>
    private void CrossingAfterToolchange(bool zeroLength, Point2 start)
    {
        if (!_crossingUnclear)
        {
            return;
        }

        if (!zeroLength)
        {
            return;
        }

        _crossingUnclear = false;
        if (_s.ReduceCrossingWall)
        {
            _crossing.Travel(true, false, start, start, null, false, false, default, out _);
        }
    }

    private List<Point2>? CrossingPlan(bool known, Point2 from, Point2 to, ExtrusionPath next, out bool usedExternalOnce) =>
        CrossingPlan(known, from, to, next.Role, out usedExternalOnce);

    private List<Point2>? CrossingPlan(bool known, Point2 from, Point2 to, ExtrusionRole role, out bool usedExternalOnce)
    {
        known &= !_crossingUnclear;
        _crossingUnclear = false;
        return _crossing.Travel(_s.ReduceCrossingWall, known, from, to, CrossingGeo(role), IsExternalRole(role), IsSupportRole(role), _s.MaxTravelDetour, out usedExternalOnce);
    }

    /// <summary>出口之后那次空驶的折线：出口已规划到同一终点时用其结果；没有出口规划时（如出口终点不明）在此规划。</summary>
    private List<Point2>? CrossingAfterExit(Point2 from, Point2 start, ExtrusionPath p)
    {
        (Point2 To, List<Point2>? Path)? pending = _crossingPending;
        _crossingPending = null;
        if (pending is { } pd)
        {
            if (pd.To != start || pd.Path is not { } path)
            {
                return null;
            }

            // 出口之后位置变了（层变更模板挪了 XY）：从实际位置重算，一次性标志已在出口用过。
            return path[0] == from ? path : _crossing.Replan(from, start, CrossingGeo(p.Role), IsExternalRole(p.Role), IsSupportRole(p.Role), false, _s.MaxTravelDetour);
        }

        return _s.ReduceCrossingWall && from != start ? CrossingPlan(true, from, start, p, out _) : null;
    }

    /// <summary>换层出口的抬升可推迟到本层第一次空驶：其后是裙边、对象块的第一条路径（名义或混色槽子层；Local-Z 遍除外）或普通塔，非螺旋花瓶层。
    /// 螺旋自新层层顶起，第一条路径在槽子层 Z 上时到其上方再竖直落下（原版同）。</summary>
    private bool LayerExitDefers(ReadOnlySpan<LayerStep> steps, LayerToolpaths tp, OutputLayer layer) =>
        !_spiralLayer && !_inTower && (SkirtStartPoint(steps, tp, layer) is not null || FirstSegment(steps, tp) is not null || TowerFirst(steps));

    /// <summary>本层第一步是普通塔（非分道塔）的换刀或塔收尾：换层出口的抬升可交给进塔空驶（<see cref="EnterTower"/>）。</summary>
    private bool TowerFirst(ReadOnlySpan<LayerStep> steps) =>
        steps.Length > 0 && _job.Plan is { Lane: null } plan
        && (steps[0].Kind == LayerStepKind.TowerClosure || (steps[0].Kind == LayerStepKind.Toolchange && plan.Events[steps[0].Index].Dest == PurgeDest.Tower));

    /// <summary>层第一块的第一个有路径的片段；第一步不是块时为 null。</summary>
    private static PathSegment? FirstSegment(ReadOnlySpan<LayerStep> steps, LayerToolpaths tp)
    {
        if (steps.Length == 0 || steps[0].Kind != LayerStepKind.Block)
        {
            return null;
        }

        foreach (PathSegment seg in tp.Blocks[steps[0].Index].Segments)
        {
            if (seg.Paths.Length > 0)
            {
                return seg;
            }
        }

        return null;
    }

    /// <summary>无塔换刀第 16 步的目标：紧随换刀步骤的那一块的第一条路径起点（内部坐标）；没有时为 null。</summary>
    /// <summary>换层出口是否交给本层第一步的无塔换刀：第一步是不经塔的换刀，且本层层头之后不先打裙边（裙边须在对象片段之外）。
    /// 本层是空层（没有步骤、不打裙边，多头独立层高时常见）时看其后第一个非空层：那一层交给无塔换刀时，空层也不写出口，
    /// END 之后只有换刀出口的一次回抽（X-STRUCTURE.22 (b)）。写出器 <see cref="WriteLayer"/> 与层时间模型共用。</summary>
    /// <summary><see cref="DefersLayerExit"/> 中第一步是普通无塔换刀（不经分道塔）的情形：照原版不推迟换层出口，换刀在片段关闭之后螺旋抬升。
    /// 分道塔仍照旧推迟。出口头的普通回抽长于该次换刀回抽量（r &gt; r_tc）时也照旧推迟：提前的换层回抽会超过换刀回抽量
    /// （E-TC-005 towerless_retracted）。原版此时不补抽，我方保留此前写法（已知差异）。</summary>
    internal static bool PlainTowerlessFirst(ReadOnlySpan<LayerStep> steps, ToolchangePlan? plan, int layerIndex, WriterSettings s)
    {
        if (plan is not { Lane: null } || !DefersLayerExit(steps, plan, layerIndex))
        {
            return false;
        }

        int j = layerIndex;
        while (steps.Length == 0 && j + 1 < plan.Layers.Length)
        {
            j++;
            steps = plan.Layers[j].Steps;
        }

        ToolchangeEvent evt = plan.Events[steps[0].Index];
        return s.Filament(evt.From).RetractLengthNm <= evt.RetractOutNm;
    }

    internal static bool DefersLayerExit(ReadOnlySpan<LayerStep> steps, ToolchangePlan? plan, int layerIndex)
    {
        if (plan is null)
        {
            return false;
        }

        int j = layerIndex;
        while (steps.Length == 0 && plan.Skirt?.PrintsOn(j) != true && j + 1 < plan.Layers.Length)
        {
            j++;
            steps = plan.Layers[j].Steps;
        }

        // 分道塔：第一步的换刀或底座同样交给进塔出口，出口纯 Z 直接到安全 Z。
        return steps.Length > 0
            && (steps[0].Kind == LayerStepKind.Toolchange && (plan.Events[steps[0].Index].Dest != PurgeDest.Tower || plan.Lane is not null)
                || steps[0].Kind == LayerStepKind.TowerClosure && plan.Lane is not null)
            && plan.Skirt?.PrintsOn(j) != true;
    }

    // 合并裙边层表是否为 0, 1, …（没有跳层）。
    private static bool FromZero(ReadOnlySpan<int> layers)
    {
        for (int i = 0; i < layers.Length; i++)
        {
            if (layers[i] != i)
            {
                return false;
            }
        }

        return true;
    }

    internal static Point2? NextBlockStart(ReadOnlySpan<LayerStep> steps, int i, LayerToolpaths tp)
    {
        if (i + 1 >= steps.Length || steps[i + 1].Kind != LayerStepKind.Block)
        {
            return null;
        }

        foreach (PathSegment seg in tp.Blocks[steps[i + 1].Index].Segments)
        {
            if (seg.Paths.Length > 0)
            {
                return seg.Paths[0].EntryPoint;
            }
        }

        return null;
    }

    /// <summary>下一步为物体块时其第一个非空片段；否则 null。</summary>
    internal static PathSegment? NextBlockSegment(ReadOnlySpan<LayerStep> steps, int i, LayerToolpaths tp)
    {
        if (i + 1 >= steps.Length || steps[i + 1].Kind != LayerStepKind.Block)
        {
            return null;
        }

        foreach (PathSegment seg in tp.Blocks[steps[i + 1].Index].Segments)
        {
            if (seg.Paths.Length > 0)
            {
                return seg;
            }
        }

        return null;
    }

    /// <summary>上一步为物体块时其最后一个非空片段；否则 null（层时间模型判留段用，与写出器的当前片段 <c>_landTop</c> 同一口径）。</summary>
    internal static PathSegment? PrevBlockSegment(ReadOnlySpan<LayerStep> steps, int i, LayerToolpaths tp)
    {
        if (i < 1 || steps[i - 1].Kind != LayerStepKind.Block)
        {
            return null;
        }

        var segs = tp.Blocks[steps[i - 1].Index].Segments;
        for (int k = segs.Length - 1; k >= 0; k--)
        {
            if (segs[k].Paths.Length > 0)
            {
                return segs[k];
            }
        }

        return null;
    }

    /// <summary>下一步为物体块且其第一条路径在子层段上时为该子层 Z（<see cref="PathSegment.LocalZNm"/>）；否则 null。</summary>
    internal static long? NextBlockStartZ(ReadOnlySpan<LayerStep> steps, int i, LayerToolpaths tp)
    {
        if (i + 1 >= steps.Length || steps[i + 1].Kind != LayerStepKind.Block)
        {
            return null;
        }

        foreach (PathSegment seg in tp.Blocks[steps[i + 1].Index].Segments)
        {
            if (seg.Paths.Length > 0)
            {
                return seg.LocalZNm;
            }
        }

        return null;
    }

    /// <summary>本层第一个空驶终点（第一个块的第一条路径、换刀的进带点、收尾段的第一点；内部坐标）；求不出时为 null。
    /// 写出器与层时间模型共用（<see cref="LayerTimeModel"/>）。</summary>
    /// <summary>本层第一步为物体块时其第一条路径；否则 null。</summary>
    private static ExtrusionPath? FirstPath(ReadOnlySpan<LayerStep> steps, LayerToolpaths tp)
    {
        if (steps.Length == 0 || steps[0].Kind != LayerStepKind.Block)
        {
            return null;
        }

        foreach (PathSegment seg in tp.Blocks[steps[0].Index].Segments)
        {
            if (seg.Paths.Length > 0)
            {
                return seg.Paths[0];
            }
        }

        return null;
    }

    internal static Point2? LayerStartPoint(ReadOnlySpan<LayerStep> steps, LayerToolpaths tp, ToolchangePlan? plan, int layerIndex)
    {
        if (steps.Length == 0)
        {
            return null;
        }

        LayerStep st = steps[0];
        switch (st.Kind)
        {
            case LayerStepKind.Block:
                foreach (PathSegment seg in tp.Blocks[st.Index].Segments)
                {
                    if (seg.Paths.Length > 0)
                    {
                        return seg.Paths[0].EntryPoint;
                    }
                }

                return null;
            case LayerStepKind.Toolchange:
                ToolchangeEvent evt = plan!.Events[st.Index];
                return evt.Band is int bi && plan.TowerLayerFor(layerIndex) is TowerLayer tl && bi >= 0 && bi < tl.Bands.Length ? tl.Bands[bi].Entry : null;
            case LayerStepKind.TowerClosure:
                return plan!.TowerLayerFor(layerIndex) is TowerLayer cl ? FirstPoint(cl.SparseGrid) ?? FirstPoint(cl.Walls) ?? FirstPoint(cl.Brim) : null;
            default:
                return null;
        }
    }

    /// <summary>出口擦嘴：沿刚打印的路径、只走 XY、不带 E（擦嘴距离、速度同普通擦嘴）。</summary>
    private void WipeXyOnly(ExtrusionPath path, FilamentSettings fil)
    {
        if (WipeUsed(path))
        {
            return; // 内收擦嘴已用掉擦嘴路径，原版此处无可擦的路径
        }

        WriterSettings ws = WipeSettings(path);
        double vw = ws.RoleBasedWipeSpeed
            ? SpeedPlanner.ExtrusionSpeed(path, _lastPathLayer, fil, ws)
            : ws.WipeSpeed;
        _requests.Clear();
        TravelPlanner.Wipe(path, fil, vw, fil.RetractLengthNm, _requests, xyOnly: true, start: LoopWipeStart(path));
        EmitRequests(_job.Objects.Translation);
    }

    /// <summary>擦嘴速度所用的设置：擦的是刚写出的路径时取写它时的设置（逐区域速度切换后不串用下一区域的角色速度）
    /// 〔Lix GCode.cpp：按角色擦嘴取写出器当前速度，即上一条路径的速度〕；否则取当前设置。</summary>
    private WriterSettings WipeSettings(ExtrusionPath path) =>
        _wipeSpeedSource is { } w && ReferenceEquals(w.Path, path) ? w.Settings : _s;

    /// <summary>回抽深度不变式（写出前断言）：回抽 + 擦嘴请求的回抽量之和恰为 R（擦前 R_b、擦嘴中 E_w、擦后 R_a），R_a 在 <c>;WIPE_END</c> 之后、
    /// 其后没有别的运动。不成立为内部错误（70），不输出。</summary>
    internal static void AssertRetractionDepth(List<MotionRequest> requests, long retractNm)
    {
        long sum = 0;
        bool afterWipeEnd = false;
        foreach (MotionRequest q in requests)
        {
            if (q.Kind is MotionKind.Retract or MotionKind.WipeMove)
            {
                sum -= q.ENm;
            }

            if (q.Kind == MotionKind.WipeEnd)
            {
                afterWipeEnd = true;
            }
            else if (afterWipeEnd && q.Kind != MotionKind.Retract)
            {
                throw new InvalidOperationException("internal error: only the after-wipe retraction may follow ;WIPE_END (S-GC-001 3.4.4 item 6)");
            }
        }

        if (sum != retractNm)
        {
            throw new InvalidOperationException("internal error: wipe retraction parts sum to " + sum.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + " nm instead of R = " + retractNm.ToString(System.Globalization.CultureInfo.InvariantCulture) + " nm (S-GC-001 3.4.4 item 6)");
        }
    }

    private void RetractWithWipe(ExtrusionPath path, FilamentSettings fil)
    {
        if (_retracted[_tool.Value] > 0 || fil.RetractLengthNm <= 0)
        {
            return;
        }

        if (WipeUsed(path))
        {
            RetractInPlace(fil); // 内收擦嘴已用掉擦嘴路径：原版 m_wipe.has_path() 为假，原地全额回抽
            return;
        }

        WriterSettings ws = WipeSettings(path);
        double vw = ws.RoleBasedWipeSpeed
            ? SpeedPlanner.ExtrusionSpeed(path, _lastPathLayer, fil, ws)
            : ws.WipeSpeed;
        _retractFrom[_tool.Value] = Stream.Lines.Count;
        _requests.Clear();
        TravelPlanner.Wipe(path, fil, vw, fil.RetractLengthNm, _requests, start: LoopWipeStart(path));
        AssertRetractionDepth(_requests, fil.RetractLengthNm);
        EmitRequests(_job.Objects.Translation);
        _retracted[_tool.Value] = fil.RetractLengthNm;
    }

    /// <summary>离塔回抽：有塔段交来的路径时沿它擦嘴并回抽，否则原地回抽。擦嘴速度 v_w 取进塔前最后一串对象挤出的
    /// 速度（不含层时间降速），全文件此前没有对象挤出时取该塔段最后一串挤出的速度；擦嘴点越出塔占地外缘时退化为原地回抽（回抽总量不变）。路径只用一次。</summary>
    private void RetractLeavingTower(FilamentSettings fil)
    {
        Point2[]? path = _towerExit;
        _towerExit = null;
        if (_retracted[_tool.Value] > 0 || fil.RetractLengthNm <= 0)
        {
            return;
        }

        if (path is { Length: >= 2 })
        {
            double vw = TowerExitSpeed(_s, _wipeSpeedSource, _towerExitTowerFeed);
            _requests.Clear();
            if (TowerExitWipe.TryRequests(path, fil, vw, _job.Plan?.TowerFootprintEdge, _requests))
            {
                AssertRetractionDepth(_requests, fil.RetractLengthNm);
                _retractFrom[_tool.Value] = Stream.Lines.Count;
                EmitRequests(_job.Objects.Translation);
                _retracted[_tool.Value] = fil.RetractLengthNm;
                return;
            }

            _requests.Clear();
        }

        RetractInPlace(fil);
    }

    /// <summary>离塔擦嘴速度 v_w。</summary>
    internal static double TowerExitSpeed(WriterSettings s, (ExtrusionPath Path, int Layer, FilamentSettings Fil, WriterSettings Settings)? source, int towerFeed)
    {
        if (!s.RoleBasedWipeSpeed)
        {
            return s.WipeSpeed;
        }

        return source is { } src
            ? SpeedPlanner.ExtrusionSpeed(src.Path, src.Layer, src.Fil, src.Settings)
            : towerFeed / 60.0;
    }

    /// <summary>原地回抽 <c>G1 E-{r} F{v}</c>（没有可擦的路径、离塔、结束段之前）。</summary>
    /// <param name="toolchangeRetractNm">其后无塔换刀的 r_tc：给出时一次回抽到 r_tc（按换刀回抽写），换刀出口不再补回抽。</param>
    private void RetractInPlace(FilamentSettings fil, long? toolchangeRetractNm = null)
    {
        long length = toolchangeRetractNm ?? fil.RetractLengthNm;
        if (_retracted[_tool.Value] > 0 || length <= 0)
        {
            return;
        }

        _retractFrom[_tool.Value] = Stream.Lines.Count;
        long units = _acc.AdvanceIndependent(_tool.Value, -length, ExtrusionAccumulator.PlainUnitNm);
        Emit(_m.TryE(_buf, units, SpeedPlanner.FeedMmPerMin(fil.RetractSpeed), toolchangeRetractNm is null ? EOnlySource.Retract : EOnlySource.ToolchangeRetract, out int rn), rn,
            toolchangeRetractNm is null ? RetractComment : ToolchangeRetractComment);
        _retracted[_tool.Value] = length;
    }

    /// <summary>原版回抽行的说明〔Lix GCodeWriter.cpp retract〕。</summary>
    private const string RetractComment = "retract";

    /// <summary>换刀回抽〔Lix GCodeWriter.cpp retract_for_toolchange〕。</summary>
    private const string ToolchangeRetractComment = "retract for toolchange";

    /// <summary>恢复回抽：原版把带分隔符的 <c>" ; unretract"</c> 交给 emit_comment，行尾为 <c> ;  ; unretract</c>〔Lix GCodeWriter.cpp〕。</summary>
    private const string UnretractComment = " ; unretract";

    /// <summary>接缝内侧点到接缝点那一行的说明（原版 extrude_path 的 description）。</summary>
    private const string BeforeExternalComment = "move inwards before retraction/seam";

    /// <summary>擦嘴各段〔Lix GCode.cpp Wipe::wipe〕。</summary>
    private const string WipeComment = "wipe and retract";

    /// <summary>当前空驶的说明（原版 <c>GCode::travel_to</c> 的 comment 参数，交给其中每段 XY / XYZ 空驶与未知位置时的落 Z）：
    /// 进路径前为 <c>move to first {描述} point</c>，进塔为 <c>Travel to a Wipe Tower</c> 等；null 不写。</summary>
    private string? _travelComment;

    /// <summary>当前挤出路径（按段写出时为本段）各挤出行的说明 = 原版 _extrude 的 description。</summary>
    private string? _extrudeComment;

    /// <summary>原版 _extrude 的 description〔Lix GCode.cpp：perimeter、infill / ironing、support…、skirt、brim；桥接角色（桥接、内部桥接、悬垂墙）加 " (bridge)"〕。
    /// 墙的间隙填充在原版随 thin_fills 进 fills，为 infill。</summary>
    private static string Description(ExtrusionPath p) =>
        p.Role == ExtrusionRole.Ironing && p.Source is null ? "support ironing" : Description(p.Role); // 支撑熨烫（不来自区域）〔Lix GCode.cpp〕

    private static string Description(ExtrusionRole role) => role switch
    {
        ExtrusionRole.OuterWall or ExtrusionRole.InnerWall => "perimeter",
        ExtrusionRole.OverhangWall => "perimeter (bridge)",
        ExtrusionRole.GapInfill or ExtrusionRole.SparseInfill or ExtrusionRole.InternalSolidInfill or ExtrusionRole.TopSurface or ExtrusionRole.BottomSurface => "infill",
        ExtrusionRole.Bridge or ExtrusionRole.InternalBridge => "infill (bridge)",
        ExtrusionRole.Ironing => "ironing",
        ExtrusionRole.Support => "support material",
        ExtrusionRole.SupportInterface => "support material interface",
        ExtrusionRole.SupportTransition => "support transition",
        ExtrusionRole.Skirt => "skirt",
        ExtrusionRole.Brim => "brim",
        _ => "",
    };

    private void EmitRequests(TaskTranslation t)
    {
        if (_s.EnableArcFitting)
        {
            TravelPlanner.ArcSpirals(_requests); // 螺旋抬升写一条 G3
        }

        FitLiftToBed(_requests, t);
        foreach (MotionRequest r in _requests)
        {
            double? f = r.FeedMmPerMin > 0 ? r.FeedMmPerMin : null;
            switch (r.Kind)
            {
                case MotionKind.WipeStart:
                    // 模式重申写在 ;WIPE_START 之前，不落进擦嘴段。
                    if (_reassertModes)
                    {
                        _pendingG90 = true;
                        _pendingM83 = true;
                        _reassertModes = false;
                    }

                    FlushModes();
                    _e.Line("wipe.start");
                    break;
                case MotionKind.WipeEnd:
                    _e.Line("wipe.end");
                    break;
                case MotionKind.Feed:
                    Emit(_m.TryFeed(_buf, r.FeedMmPerMin, out int fn), fn, r.Comment);
                    break;
                case MotionKind.ZMove:
                {
                    int before = Stream.Lines.Count;
                    Emit(_m.TryZ(_buf, r.Z, f, out int zn), zn, r.Comment ?? _travelComment);
                    if (_liftExitEnd is int de && r.Comment == TravelPlanner.LiftComment && Stream.Lines.Count > before && _exitRecords.TryGetValue(de, out ExitOrderCheck.ExitRecord er))
                    {
                        // 推迟的出口螺旋抬升贴边退化为竖直抬升：照 FlushDeferredLift 补登记纯 Z（出口文法 [回抽] → [纯 Z] → XY）。
                        _exitRecords[de] = er with { ZLine = Stream.Lines.Count - 1, ZNm = r.Z + _s.ZOffsetNm, XyLiftFloorNm = null };
                    }

                    _liftExitEnd = null;
                    break;
                }
                case MotionKind.Retract:
                case MotionKind.Deretract:
                {
                    long units = _acc.AdvanceIndependent(_tool.Value, r.ENm, ExtrusionAccumulator.PlainUnitNm); // 逐行独立取整（照原版）
                    EOnlySource source = r.Kind == MotionKind.Deretract ? EOnlySource.Deretract : EOnlySource.Retract;
                    Emit(_m.TryE(_buf, units, f, source, out int en), en, r.Comment ?? (r.Kind == MotionKind.Deretract ? UnretractComment : RetractComment));
                    break;
                }

                case MotionKind.WipeMove:
                {
                    if (f is double wf)
                    {
                        if (_finalWipeMarker)
                        {
                            // 全文件最后一次擦嘴的 F 行写成 G1 F{f};_WIPE（只在末层空 CP 块触发时）。
                            SpeedPlanner.RequireFeed(wf);
                            _e.Line("move.last_wipe_f", GcEmitter.A("f", wf));
                            _m.NoteFeedWritten(wf);
                            _finalWipeMarker = false;
                        }
                        else
                        {
                            Emit(_m.TryFeed(_buf, wf, out int wfn), wfn); // 原版擦嘴的 F 行 set_speed(…, "", ";_WIPE") 不带说明
                        }
                    }

                    // 只走 XY 的出口擦嘴（E = 0）不经累加器：顺延的 E 留给 END 之后的原地回抽行，擦嘴行不带 E。
                    long units = r.ENm == 0 ? 0 : _acc.AdvanceIndependent(_tool.Value, r.ENm, ExtrusionAccumulator.PlainUnitNm); // 逐行独立取整（照原版）
                    Point2 wb = t.ToBed(new Point2(r.X, r.Y));
                    Emit(_m.TryMove(_buf, wb.X, wb.Y, null, units, null, out int wn), wn, WipeComment);
                    break;
                }

                case MotionKind.Travel:
                case MotionKind.LiftTravel:
                case MotionKind.TravelRestZ:
                {
                    Point2 tb = t.ToBed(new Point2(r.X, r.Y));
                    Emit(_m.TryMove(_buf, tb.X, tb.Y, r.HasZ ? r.Z : null, 0, f, r.Kind == MotionKind.TravelRestZ, out int tn), tn, r.Kind == MotionKind.LiftTravel ? null : r.Comment ?? _travelComment);
                    break;
                }

                case MotionKind.LiftArc:
                    EmitLiftArc(r, f ?? _m.FeedValue);
                    break;
            }
        }

        _requests.Clear();
        _liftExitEnd = null;
    }

    /// <summary>螺旋抬升圆弧〔Lix GCodeWriter.cpp〕：<c>G17</c> 后一条 <c>G3 Z I J P1  F</c>，F 恒写（<paramref name="feed"/>：并入的空驶 F，否则当前 F）。
    /// 计时按整圈弧长与抬升量合成。当前 F 未知时不能写圆弧（原版此处 F 总已知），为内部错误。</summary>
    private void EmitLiftArc(MotionRequest r, double? feed)
    {
        if (feed is not double fv || _m.Z is not long z0)
        {
            throw new InvalidOperationException("spiral lift arc without a known feed rate or Z (D-GC-011)");
        }

        if (_reassertModes)
        {
            _pendingG90 = true;
            _pendingM83 = true;
            _reassertModes = false;
        }

        FlushModes();
        _e.CommentedLine("move.arc_plane", "XY plane for arc");
        double lengthNm = TravelPlanner.LiftArcLengthNm(r, z0);
        Emit(_m.TrySpiralArc(_buf, r.Z, r.I, r.J, fv, out int an), an, lengthNm, TravelPlanner.SpiralLiftComment);
    }

    /// <summary>螺旋抬升贴边退化（换刀前同样适用）：请求中连续的螺旋折线点（<see cref="MotionKind.LiftTravel"/>），只要有一点落在
    /// printable_area（外扩 <see cref="BoundsToleranceNm"/>）之外，整段改为一条竖直 <c>G1 Z{该段最高 Z}</c>（抬升量不变、XY 不动），
    /// 其后的空驶与落 Z 照常，并发 W-GC-036（层号、空驶起点 XY）。斜线抬升与其后的空驶不是螺旋点，不受影响。</summary>
    private void FitLiftToBed(List<MotionRequest> requests, TaskTranslation t)
    {
        ReportLiftFallbacks(TravelPlanner.FitLiftToBed(requests, LiftArea(), t, BoundsToleranceNm));
    }

    /// <summary>每段贴边退化发一条 W-GC-036（层号、当前 XY）。</summary>
    private void ReportLiftFallbacks(int replaced)
    {
        for (int k = 0; k < replaced; k++)
        {
            _issues.Add(new WriterIssue("W-GC-036", Stream.NextPosition, _e.OutputLayer, Messages.MessageTable.Text(
                "W-GC-036",
                ("layer", (_e.OutputLayer + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)),
                ("x", FormatMm(_m.X ?? 0)),
                ("y", FormatMm(_m.Y ?? 0)))));
        }
    }

    /// <summary>螺旋抬升须整圈落在的区域〔Lix GCodeWriter.cpp active_printable_area〕：当前头有 <c>extruder_printable_area</c> 时为它与床的交，
    /// 否则为 <c>printable_area</c>。</summary>
    private Geo.BoundingBox2 LiftArea() => _s.ExtruderAreas.HeadReach(_s.Head(_tool), _s.PrintableAreaBed);

    /// <summary>写入一条已渲染的运动行，并按简化计时模型给出时长（⌊60·L_nm ÷ F⌋ µs；位置或 F 未知为 0）。</summary>
    private void Emit(bool written, int length, string? comment = null) => Emit(written, length, -1, comment);

    /// <summary>同上；<paramref name="arcLengthNm"/> ≥ 0 时本行为圆弧，计时按弧长（不按弦长）。
    /// <paramref name="comment"/>：<c>gcode_comments</c> 开时的行尾说明。</summary>
    private void Emit(bool written, int length, double arcLengthNm, string? comment = null)
    {
        if (!written)
        {
            return;
        }

        long? x = _m.X;
        long? y = _m.Y;
        long? z = _m.Z;
        long duration = 0;
        if (_sx is long ax && _sy is long ay && _sz is long az && x is long bx && y is long by && z is long bz && _m.FeedValue is double f)
        {
            UInt128 dx = (UInt128)Math.Abs(bx - ax);
            UInt128 dy = (UInt128)Math.Abs(by - ay);
            UInt128 dz = (UInt128)Math.Abs(bz - az);
            double l = arcLengthNm >= 0 ? arcLengthNm : IntegerSqrt.RoundSqrt((dx * dx) + (dy * dy) + (dz * dz));
            duration = (long)Math.Floor(60.0 * l / f);
        }

        CheckMotionEnd(x, y, z, _sx, _sy, _sz, _s.PrintableAreaBed, _s.PrintableHeightNm);
        if (_m.TakeExtruded() && TrackExtents && x is long ex && y is long ey && z is long ez)
        {
            RecordExtrusion(ex, ey, ez);
        }
        if (_reassertModes)
        {
            _pendingG90 = true;
            _pendingM83 = true;
            _reassertModes = false;
        }

        FlushModes();
        _e.Motion(_buf.AsSpan(0, length), duration, comment);
        if (z is long wz && wz > _maxZSinceMark)
        {
            _maxZSinceMark = wz;
        }

        _sx = x;
        _sy = y;
        _sz = z;
    }

    /// <summary>引擎运动终点断言：本行改变了的轴（与上一条运动行之后或模板接管之后的位置相比）
    /// X、Y 在 <c>printable_area</c> 内（热床坐标，含边界），Z ≤ <c>printable_height</c>。违反为内部错误。</summary>
    internal static void CheckMotionEnd(long? x, long? y, long? z, long? prevX, long? prevY, long? prevZ, BoundingBox2 area, long printableHeightNm)
    {
        // 判定口径与贴边退化相同：printable_area 外扩 BoundsToleranceNm。
        area = new BoundingBox2(new Point2(area.Min.X - BoundsToleranceNm, area.Min.Y - BoundsToleranceNm), new Point2(area.Max.X + BoundsToleranceNm, area.Max.Y + BoundsToleranceNm));
        if (x is long vx && x != prevX && (vx < area.Min.X || vx > area.Max.X))
        {
            throw new InvalidOperationException("engine motion ends at X " + FormatMm(vx) + " mm outside printable_area (S-GC-000 3.1.2)");
        }

        if (y is long vy && y != prevY && (vy < area.Min.Y || vy > area.Max.Y))
        {
            throw new InvalidOperationException("engine motion ends at Y " + FormatMm(vy) + " mm outside printable_area (S-GC-000 3.1.2)");
        }

        if (z is long vz && z != prevZ && vz > printableHeightNm)
        {
            throw new InvalidOperationException("engine motion ends at Z " + FormatMm(vz) + " mm above printable_height (S-GC-000 3.1.2)");
        }
    }

    /// <summary>引擎喷嘴温度行断言：未用到的耗材不写非零温度。违反为内部错误。
    /// "温度 ≤ nozzle_temperature_range_high"随耗材温度范围检查一并撤销（原版切片不比较 range_high，机器侧由固件 max_temp 兜底）。</summary>
    private void CheckNozzleTemp(FilamentId f, int targetC)
    {
        if (targetC != 0 && !_used[f.Value])
        {
            throw new InvalidOperationException("engine heats unused T" + f.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) + " (S-TC-001 3.5.4 rule 4)");
        }
    }

    /// <summary>写出挂起的模式恢复行（G90 在前、M83 在后）。在引擎运动行与下一段模板求值之前调用（模板入口恒为 G90 / M83）。</summary>
    private void FlushModes()
    {
        if (_pendingG90)
        {
            _e.Line("mode.g90");
            _pendingG90 = false;
        }

        if (_pendingM83)
        {
            _e.Line("mode.m83");
            _pendingM83 = false;
        }
    }

    private void SyncSnapshot()
    {
        _sx = _m.X;
        _sy = _m.Y;
        _sz = _m.Z;
    }

    private void WriteAccel(ExtrusionRole? role, bool firstLayer) =>
        WriteAccelValue(
            SpeedPlanner.Acceleration(role, firstLayer, _s),
            role is null ? (firstLayer ? "initial_layer_travel" : "travel") : (firstLayer ? "initial_layer" : role.Value.ToString()),
            jerk: role is ExtrusionRole r ? _s.Jerk.Extrusion(r, firstLayer) : _s.Jerk.TravelTo(firstLayer, false));

    /// <summary>写一行 <c>SET_VELOCITY_LIMIT</c>〔Lix GCodeWriter.cpp〕：先按当前头封顶，再按值为 0 或与上次写出的相同则不写。
    /// 上限为 0（无档案且 A_cfg = 0）时不写。首次封顶发 W-GC-038；写出前断言值 ≤ K_a（失败为内部错误 70）。<paramref name="what"/> 为警告消息中的角色名。
    /// <paramref name="header"/>：层头加速度（原版 <c>set_print_acceleration</c>），否则为挤出 / 空驶加速度（原版 Klipper 走 <c>set_accel_and_jerk</c>），
    /// 两者 <c>gcode_comments</c> 注释不同。</summary>
    private void WriteAccelValue(int a, string what, bool header = false, double jerk = 0)
    {
        int capped = 0;
        if (a > 0)
        {
            _accelRequested = a;
            _accelRequestedWhat = what;
            capped = SpeedPlanner.CapAccel(a, _s.Head(_tool), _s);
        }

        if (capped > 0 && capped < a && !_accelCapWarned)
        {
            _accelCapWarned = true;
            _issues.Add(new WriterIssue(GcWarnings.AccelCapped.Code, Stream.NextPosition, _e.OutputLayer, Messages.MessageTable.Text(
                "W-GC-038",
                ("what", what),
                ("from", string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{a}")),
                ("to", string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{capped}")))));
        }

        // 拐角速度〔Lix GCodeWriter.cpp set_accel_and_jerk〕：先按当前头封顶，再按 > 0.01 且与上次写出的值不同才写；记下封顶后的值。
        jerk = CapJerk(jerk);
        bool writeJerk = !header && jerk > 0.01 && !(Math.Abs(jerk - _lastJerk) < Config.PerHeadProcess.Epsilon);
        if (capped <= 0 || capped == _lastAccel)
        {
            if (writeJerk)
            {
                _e.CommentedLine("jerk.limit", "adjust VELOCITY_LIMIT(accel/jerk)", GcEmitter.A("j", FileFrame.OstreamG6(jerk)));
                _lastJerk = jerk;
            }

            return;
        }

        CheckFirmwareAccel(capped, "engine");
        // 照原版只在 accel_to_decel_enable 开时写 ACCEL_TO_DECEL。
        string comment = !header ? "adjust VELOCITY_LIMIT(accel/jerk)" : _s.AccelToDecelEnable ? "adjust ACCEL_TO_DECEL ; adjust acceleration" : "adjust acceleration";
        if (writeJerk)
        {
            // 同一行接 SQUARE_CORNER_VELOCITY（原版 Klipper 走 set_accel_and_jerk，ACCEL 在前）。
            if (_s.AccelToDecelEnable)
            {
                _e.CommentedLine("accel.limit_jerk", comment, GcEmitter.A("a", capped), GcEmitter.A("b", SpeedPlanner.AccelToDecelText(capped, _s)), GcEmitter.A("j", FileFrame.OstreamG6(jerk)));
            }
            else
            {
                _e.CommentedLine("accel.limit_only_jerk", comment, GcEmitter.A("a", capped), GcEmitter.A("j", FileFrame.OstreamG6(jerk)));
            }

            _lastJerk = jerk;
        }
        else if (_s.AccelToDecelEnable)
        {
            _e.CommentedLine("accel.limit", comment, GcEmitter.A("a", capped), GcEmitter.A("b", SpeedPlanner.AccelToDecelText(capped, _s)));
        }
        else
        {
            _e.CommentedLine("accel.limit_only", comment, GcEmitter.A("a", capped));
        }

        _lastAccel = capped;
        _engineAccel = capped;
    }

    /// <summary>拐角速度按当前头的 J_max 封顶〔Lix GCodeWriter.cpp EXTRUDER_LIMIT〕：还没有当前耗材时取各头上限的最大值；上限为 0 时不封顶。</summary>
    private double CapJerk(double jerk)
    {
        IReadOnlyList<double> caps = _s.JerkCapByHead;
        double limit = 0;
        if (_tool.Value >= 0)
        {
            int h = _s.Head(_tool);
            limit = h >= 0 && h < caps.Count ? caps[h] : 0;
        }
        else
        {
            foreach (double c in caps)
            {
                limit = Math.Max(limit, c);
            }
        }

        return limit > 0 && jerk > limit ? limit : jerk;
    }

    /// <summary>层头的拐角速度〔Lix GCode.cpp；GCodeWriter.cpp set_jerk_xy 的 Klipper 分支〕：
    /// j &lt; 0.01 或与上次的值相同（差 &lt; 1e-4）时不写；记下的是封顶前的值（原版先记再封顶），写出封顶后的值。</summary>
    private void WriteHeaderJerk(double jerk)
    {
        if (jerk < 0.01 || Math.Abs(jerk - _lastJerk) < Config.PerHeadProcess.Epsilon)
        {
            return;
        }

        _lastJerk = jerk;
        _e.CommentedLine("jerk.limit", "adjust jerk", GcEmitter.A("j", FileFrame.OstreamG6(CapJerk(jerk))));
    }

    /// <summary>模板展开文本是否改了拐角速度（原版 <c>custom_gcode_motion_state_changes</c> 的 jerk 一支〔Lix GCode.cpp〕）：
    /// 命令为 <c>M205</c>、<c>M207</c>、<c>M566</c>（不分大小写）且注释前的文字含 X / Y，或为 <c>SET_VELOCITY_LIMIT</c> 且整行含
    /// <c>SQUARE_CORNER_VELOCITY=</c>（不分大小写）。</summary>
    /// <summary>原版 custom_gcode_motion_state_changes 的加速度一支〔Lix GCode.cpp〕：有一行命令为 <c>M204</c>、<c>M201</c>、<c>M202</c>（不分大小写），
    /// 或为 <c>SET_VELOCITY_LIMIT</c> 且该行含 <c>ACCEL=</c>（不分大小写）。</summary>
    internal static bool TemplateSetsAccel(string text)
    {
        if (text.IndexOf("ACCEL=", StringComparison.OrdinalIgnoreCase) < 0 && text.IndexOf("M20", StringComparison.OrdinalIgnoreCase) < 0)
        {
            return false;
        }

        foreach (string raw in text.Split('\n'))
        {
            ReadOnlySpan<char> line = raw.AsSpan().TrimStart(" \t");
            int end = line.IndexOfAny(" \t;\r");
            ReadOnlySpan<char> cmd = end < 0 ? line : line[..end];
            if (cmd.Equals("M204", StringComparison.OrdinalIgnoreCase) || cmd.Equals("M201", StringComparison.OrdinalIgnoreCase) || cmd.Equals("M202", StringComparison.OrdinalIgnoreCase)
                || (cmd.Equals("SET_VELOCITY_LIMIT", StringComparison.OrdinalIgnoreCase) && raw.Contains("ACCEL=", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool TemplateSetsJerk(string text)
    {
        if (text.IndexOf("SQUARE_CORNER_VELOCITY", StringComparison.OrdinalIgnoreCase) < 0 && text.IndexOf("M205", StringComparison.OrdinalIgnoreCase) < 0
            && text.IndexOf("M207", StringComparison.OrdinalIgnoreCase) < 0 && text.IndexOf("M566", StringComparison.OrdinalIgnoreCase) < 0)
        {
            return false;
        }

        foreach (string raw in text.Split('\n'))
        {
            ReadOnlySpan<char> line = raw.AsSpan().TrimStart(" \t");
            int end = line.IndexOfAny(" \t;\r");
            ReadOnlySpan<char> cmd = end < 0 ? line : line[..end];
            if (cmd.Equals("M205", StringComparison.OrdinalIgnoreCase) || cmd.Equals("M207", StringComparison.OrdinalIgnoreCase) || cmd.Equals("M566", StringComparison.OrdinalIgnoreCase))
            {
                int c = raw.IndexOf(';', StringComparison.Ordinal);
                if (raw.AsSpan(0, c < 0 ? raw.Length : c).IndexOfAny("XxYy") >= 0)
                {
                    return true;
                }
            }
            else if (cmd.Equals("SET_VELOCITY_LIMIT", StringComparison.OrdinalIgnoreCase) && raw.Contains("SQUARE_CORNER_VELOCITY=", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>换刀之后（T 已写出）：固件仍按换出头的封顶值运行；该值高于换入头的上限时，在换入头的第一条引擎运动之前按换入头重新封顶写出
    /// （h 为当前耗材所在的物理头）。模板自己设了 <c>ACCEL</c> 时以模板为准（已按 K_a 断言）。U1 各头上限相同，不触发。</summary>
    private void RecapAccelAfterToolChange(TemplateOutcome o)
    {
        int limit = SpeedPlanner.AccelLimit(_s.Head(_tool), _s);
        if (limit <= 0 || _engineAccel <= limit || _accelRequested <= 0 || (o.Text.Length > 0 && _templateSetsAccel))
        {
            return;
        }

        _lastAccel = -1;
        WriteAccelValue(_accelRequested, _accelRequestedWhat);
    }


    /// <summary>无档案或档案缺 <c>kinematics.max_accel</c>：发 W-MCH-001 一次，并列出预设上限也为 0、因此不写 <c>ACCEL</c> 的头。</summary>
    private void WarnMissingFirmwareAccel()
    {
        if (_s.FirmwareMaxAccel is not null)
        {
            return;
        }

        var unwritten = new SortedSet<int>();
        for (int f = 0; f < _used.Length; f++)
        {
            int h = _s.Head(new FilamentId(f));
            if (_used[f] && SpeedPlanner.AccelLimit(h, _s) == 0)
            {
                unwritten.Add(h + 1);
            }
        }

        Messages.MessageText message = Messages.MessageTable.Text("W-MCH-001", ("extruders", unwritten.Count > 0 ? string.Join(", ", unwritten) : null));
        _issues.Add(new WriterIssue(Machine.MachineWarnings.ProfileDefaultUsed.Code, Stream.NextPosition, _e.OutputLayer, message));
    }

    /// <summary>固件上限断言：K_a 有值时写出的 <c>ACCEL</c> 须 ≤ K_a，否则为内部错误（70），不输出。</summary>
    private void CheckFirmwareAccel(double a, string source)
    {
        if (_s.FirmwareMaxAccel is int ka && a > ka)
        {
            throw new InvalidOperationException(string.Create(
                System.Globalization.CultureInfo.InvariantCulture, $"SET_VELOCITY_LIMIT ACCEL={a} from the {source} exceeds the firmware max_accel {ka} (S-GC-001 3.3.1a(3))"));
        }
    }

    private void WriteFan(int part, int aux, bool force)
    {
        part = MinPwm(part);
        if (force || part != _partFan)
        {
            _e.CommentedLine("fan.part", PartFanComment(part), GcEmitter.A("s", part));
            _partFan = part;
        }

        if (_s.AuxiliaryFan && (force || aux != _auxFan))
        {
            _e.CommentedLine("fan.aux", AuxFanComment(aux), GcEmitter.A("s", aux));
            _auxFan = aux;
        }
    }

    /// <summary>部件风扇行的 <c>gcode_comments</c> 注释〔Lix GCodeWriter.cpp set_fan〕。</summary>
    private static string PartFanComment(int s) => s == 0 ? "disable fan" : "enable fan";

    /// <summary>辅助风扇行的 <c>gcode_comments</c> 注释，原版带尾空格〔Lix GCodeWriter.cpp set_additional_fan〕。</summary>
    private static string AuxFanComment(int s) => s == 0 ? "disable additional fan " : "enable additional fan ";

    /// <summary>`part_cooling_fan_min_pwm`〔Lix GCodeWriter::set_fan〕：非 0 的部件风扇低于下限时抬到下限；0 不改。</summary>
    private int MinPwm(int part) =>
        part > 0 && _s.PartFanMinPwmPercent > 0 ? Math.Max(part, SpeedPlanner.PartFanCount(_s.PartFanMinPwmPercent)) : part;

    /// <summary>按角色风扇〔Lix GCode.cpp、CoolingBuffer〕：支撑面 / 熨烫段在该耗材的对应键 ≥ 0 时切到该值，
    /// 离开该角色时写回本层常规值；前 X 层与首层覆盖的第 0 层不切换。连续同角色段不重复写。</summary>
    private void ApplyRoleFan(ExtrusionRole role, OutputLayer layer, FilamentSettings fil)
    {
        int? target = null;
        if (fil.Cooling is { } c && GLayer(layer) >= c.CloseFanFirstLayers && !SpeedPlanner.InitialLayerOverride(c, GLayer(layer)))
        {
            int v = role switch
            {
                ExtrusionRole.SupportInterface => c.SupportInterfaceFanPercent,
                ExtrusionRole.Ironing => c.IroningFanPercent,
                _ => -1,
            };
            target = v >= 0 ? SpeedPlanner.PartFanCount(v) : null;
        }

        if (target is int t)
        {
            (_, int aux) = FanTargets(_tool, GLayer(layer));
            WriteFan(t, aux, force: false);
            _roleFanOn = true;
        }
        else if (_roleFanOn)
        {
            (int part, int aux) = FanTargets(_tool, GLayer(layer));
            WriteFan(part, aux, force: false);
            _roleFanOn = false;
        }
    }

    /// <summary>耗材 <paramref name="f"/> 在第 <paramref name="layer"/> 层的风扇：读该层 <see cref="LayerCoolingPlan"/>，插值用降速之后的 T。f 必须是已用耗材。</summary>
    private (int Part, int Aux) FanTargets(FilamentId f, int layer) => Cooling(layer).Fan(f);

    /// <summary>输出层的 G-code 层号：输出层号加其下只写层头的层数；没有这类层时与输出层号相同。</summary>
    /// <summary>本次回抽的抬升判定用的耗材设置（<c>retract_lift_enforce</c>，<see cref="TravelPlanner.LiftView"/>）。</summary>
    private FilamentSettings LiftFil(FilamentSettings f) => TravelPlanner.LiftView(f, TravelPlanner.SurfaceAllowsLift(f.LiftEnforce, _liftLayer, _lastFillRole));

    private int GLayer(OutputLayer layer) => layer.Index < _gcodeLayer.Length ? _gcodeLayer[layer.Index] : layer.Index;

    /// <summary>写出的 G-code 层号（模板 <c>layer_num</c>、第 2 层的事）：<see cref="GLayer"/> 减去其下整层不写的空层数。
    /// 风扇、冷却与速度仍按 <see cref="GLayer"/>（原版物体层号含不写的层〔Lix GCode.cpp〕）。</summary>
    private int ELayer(OutputLayer layer) => _seqLayer >= 0 ? _seqLayer : GLayer(layer) - (layer.Index < _droppedBelow.Length ? _droppedBelow[layer.Index] : 0);

    /// <summary>整层不写的空层〔Lix GCode.cpp：本层没有耗材时不写；ToolOrdering.cpp：末次换刀层 last_wt 以下的空层补耗材照写〕：
    /// 最后一个有换刀或塔段的层（last_wt；没有时为 −1）以上、没有任何路径、换刀与塔段、不在裙边层内的层。单耗材作业即全部空层（首层除外）。
    /// 写出器与 <see cref="GcodeWriteStage"/> 共用。</summary>
    internal static bool[] DroppedLayers(IReadOnlyList<OutputLayer> layers, IReadOnlyList<LayerToolpaths> paths, ToolchangePlan? plan)
    {
        var dropped = new bool[layers.Count];
        if (layers.Count != paths.Count || (plan is not null && plan.Layers.Length != layers.Count))
        {
            return dropped;
        }

        int lastWt = LastToolchangeLayer(plan);
        for (int i = Math.Max(1, lastWt + 1); i < layers.Count; i++)
        {
            if (layers[i].Index != i || plan?.Skirt?.PrintsOn(i) == true)
            {
                continue;
            }

            LayerToolpaths tp = plan is null ? paths[i] : plan.Layers[i].Layer;
            ReadOnlySpan<LayerStep> steps = plan is null ? AllBlocks(tp) : plan.Layers[i].Steps;
            bool empty = true;
            foreach (LayerStep st in steps)
            {
                if (st.Kind != LayerStepKind.Block)
                {
                    empty = false;
                    break;
                }

                foreach (PathSegment seg in tp.Blocks[st.Index].Segments)
                {
                    empty &= seg.Paths.Length == 0;
                }
            }

            dropped[i] = empty;
        }

        return dropped;
    }

    /// <summary>最后一个有换刀、塔收尾步骤或塔层的输出层（原版 last_wt）；没有时为 −1。</summary>
    internal static int LastToolchangeLayer(ToolchangePlan? plan)
    {
        int lastWt = -1;
        if (plan is null)
        {
            return lastWt;
        }

        for (int i = 0; i < plan.Layers.Length; i++)
        {
            foreach (LayerStep st in plan.Layers[i].Steps)
            {
                if (st.Kind != LayerStepKind.Block)
                {
                    lastWt = i;
                }
            }

            if (plan.TowerLayerFor(i) is not null)
            {
                lastWt = i;
            }
        }

        return lastWt;
    }

    private static int CountBelow(IReadOnlyList<long> zs, long z)
    {
        int n = 0;
        while (n < zs.Count && zs[n] < z)
        {
            n++;
        }

        return n;
    }

    private static int[] GcodeLayerNumbers(IReadOnlyList<OutputLayer> layers, IReadOnlyList<long> headerOnly)
    {
        var g = new int[layers.Count];
        for (int i = 0; i < g.Length; i++)
        {
            g[i] = i + CountBelow(headerOnly, layers[i].ZNm);
        }

        return g;
    }

    /// <summary>只写层头的层〔Lix GCode.cpp process_layer 层头、change_layer〕：风扇行、层头三行、
    /// 换层前模板；上一层以对象片段结束时写出口（擦嘴只走 XY → END → 原地回抽，不写 Z），否则照换层回抽；换层模板、风扇层标记；
    /// G-code 第 2 层时做第 2 层的事。不写路径、塔与裙边；改 Z 留给其后实层的第一次空驶。</summary>
    private void WriteHeaderOnlyLayer(long z, int g, OutputLayer next, int headerIndex)
    {
        _e.Section = StreamSection.Layers;
        _cooling = LayerCoolingPlan.Build(g, new LayerTimeTerms([], new bool[_s.Filaments.Count]), _s);
        (int part, int aux) = FanTargets(_tool, g);
        WriteFan(part, aux, force: false);
        _e.Line("layer.change");
        _e.Line("layer.z", GcEmitter.A("z", z));
        _e.Line("layer.height", GcEmitter.A("h", z - _lastLayerZ));
        _lastHeight = z - _lastLayerZ;
        _lastLayerZ = z;
        TakeOver(BeforeLayerChangeGuarded(g, z, next));
        FilamentSettings fil = _s.Filament(_tool);
        // 其后的实层把换层出口交给无塔换刀时，只写层头的层同空层一样不写出口：片段保持打开到换刀出口，END 之后只有一次回抽（X-STRUCTURE.22 (b)）。
        // 普通无塔换刀（不经分道塔）照原版不推迟：本层照常写出口（片段内回抽带擦嘴、END，不写 Z），见 WriteLayer。
        bool exitDeferred = _openSegment is not null && _job.Plan is { } plan && DefersLayerExit(plan.Layers[next.Index].Steps, plan, next.Index)
            && !PlainTowerlessFirst(plan.Layers[next.Index].Steps, plan, next.Index, _s);
        _exitDeferredOpen = exitDeferred;
        if (_openSegment is not null && !exitDeferred)
        {
            ExitSegment(ExitKind.HeaderOnly, _m.Z ?? z, null, null);
            _headerOnlyExitEnd = _lastExitEnd;
            _plainTcLiftPending |= _job.Plan is { } p2 && PlainTowerlessFirst(p2.Layers[next.Index].Steps, p2, next.Index, _s);
        }
        else if (!exitDeferred && fil.RetractWhenChangingLayer && _retracted[_tool.Value] == 0 && _m.Z != z)
        {
            if (_lastPath is not null)
            {
                RetractWithWipe(_lastPath, fil);
            }
            else
            {
                RetractInPlace(fil);
            }
        }

        TemplateOutcome layerChange = Evaluate(WriterInsertionPoint.LayerChange, g, z);
        if ((exitDeferred || _plainTcLiftPending) && layerChange.MakesXyzUnknown)
        {
            throw DeferredExitTemplateMotion(next); // 同实层：出口推迟时换层模板在打开的对象片段内执行，会动即判不支持
        }

        TakeOver(layerChange);
        _e.Line("fan.layer_marker");
        if (g == 1)
        {
            WriteAccelValue(_s.HeaderAccelSecondLayer, "default", header: true);
            WriteHeaderJerk(_s.Jerk.HeaderSecondLayer);
            SecondLayerNozzleTemperatures();
            WriteOtherLayersBed();
        }

        WriteCustomGcode(_job.CustomGcodeHeaderOnly is { } cgh ? cgh[headerIndex] : null, g, z, next);
        _towerExit = null;
        _liftAfterHeaderOnly = true;
    }

    /// <summary>逐层自定义 G-code 的一条〔Lix GCode.cpp emit_custom_gcode_per_print_z；U1 为非 BBL 机型〕：层头之后（第二层块之后）、
    /// 本层任何空驶、换刀、挤出之前。暂停：<c>;PAUSE_PRINT</c>、<c>machine_pause_gcode</c> 展开、再加一个换行；模板：<c>;CUSTOM_GCODE</c>、<c>template_custom_gcode</c> 展开；
    /// 自定义与换色（原版换色分支在 <c>#if 0</c> 中，落到自定义分支）：<c>;CUSTOM_GCODE</c>、条目 <c>extra</c> 原文。原版各段之后加一个换行：
    /// 展开为空或已以换行结尾时多一空行（同 <see cref="RoleChangeTemplates"/>）。展开照常经 <see cref="TakeOver"/>（暂停之后 XYZ 未知）。
    /// 上一层的对象片段因无塔换刀推迟出口而仍打开时，展开会动即判不支持；片段已关时登记模板块起点，出口区间到此为止。</summary>
    private void WriteCustomGcode(Mdl.CustomGcodeItem? item, int layerNum, long layerZ, OutputLayer guardLayer)
    {
        if (item is null)
        {
            return;
        }

        bool pause = item.Type == Mdl.CustomGcodeItem.PausePrint;
        FlushDeferredLift(); // 推迟的出口抬升：条目展开（暂停、换色、自定义）在出口区间之外，先在区间内补写原来的纯 Z
        if (_openSegment is null)
        {
            Stream.MarkTemplateBlockStart(); // 此前的对象片段出口到此为止（同延时摄影模板）：其后是条目的展开，展开内的命令与运动不属出口次序
        }

        _e.Line(pause ? "custom.pause_print" : "custom.custom_code");
        (WriterInsertionPoint point, string? raw) = item.Type switch
        {
            Mdl.CustomGcodeItem.PausePrint => (WriterInsertionPoint.MachinePause, (string?)null),
            Mdl.CustomGcodeItem.Template => (WriterInsertionPoint.TemplateCustom, null),
            _ => (WriterInsertionPoint.CustomGcodeRaw, item.Extra),
        };
        TemplateOutcome o = Run(new TemplateCall(point, _tool, layerNum, layerZ, _m.GcodePosition(), TemplateRetracted(), new long[_retracted.Length], RawText: raw));
        if (((_exitDeferredOpen && _openSegment is not null) || _plainTcLiftPending) && o.MakesXyzUnknown)
        {
            throw DeferredExitTemplateMotion(guardLayer);
        }

        TakeOver(o);
        if (o.Text.Length == 0 || o.RawEndsWithBreak)
        {
            _e.TemplateText("\n");
        }

        if (pause)
        {
            _e.TemplateText("\n");
        }
    }

    /// <summary>换层出口其后那次空驶的终点、避免跨墙空驶的角色与螺旋改 Z 注释。
    /// retract_when_changing_layer = 0 时判其后那次空驶（到本层第一个起点；起点不明按回抽）。</summary>
    /// <summary>本层以 Local-Z 遍开头（无裙边、第一步为 Local-Z 块、其第一段低于层顶）时为该遍的 Z：换层出口照原版以它为基准抬升〔Lix GCode.cpp：
    /// phase-b 第一遍 travel_to_z(遍 Z) 之后懒抬升〕；否则 null。</summary>
    private long? LocalZLayerStartZ(ReadOnlySpan<LayerStep> steps, LayerToolpaths tp, OutputLayer layer)
    {
        if (steps.IsEmpty || steps[0].Kind != LayerStepKind.Block || !tp.Blocks[steps[0].Index].LocalZ || SkirtStartPoint(steps, tp, layer) is not null)
        {
            return null;
        }

        foreach (PathSegment seg in tp.Blocks[steps[0].Index].Segments)
        {
            if (seg.Paths.Length > 0)
            {
                return seg.LocalZNm is long z && z < layer.ZNm ? z : null;
            }
        }

        return null;
    }

    private (Point2? Next, ExtrusionRole? Role, string? Comment) LayerExitPlan(ReadOnlySpan<LayerStep> steps, LayerToolpaths tp, OutputLayer layer)
    {
        Point2? next = SkirtStartPoint(steps, tp, layer) ?? LayerStartPoint(steps, tp, _job.Plan, _seqLayer >= 0 ? _seqOut : layer.Index);
        if (_spiralLayer && FirstPath(steps, tp) is { } first)
        {
            next = SpiralEntry(first).Points[0]; // 螺旋层从当前位置的最近点进入
        }

        // 避免跨墙空驶：其后那次空驶去裙边时按外部规划；去对象片段时该片段的访问先开始（原版 init_layer 在空驶之前）。
        ExtrusionRole? crossingRole = null;
        if (_s.ReduceCrossingWall)
        {
            if (SkirtStartPoint(steps, tp, layer) is not null)
            {
                crossingRole = ExtrusionRole.Skirt;
            }
            else if (FirstSegment(steps, tp) is { } firstSeg)
            {
                CrossingBeginVisit(firstSeg);
                crossingRole = firstSeg.Paths[0].Role;
            }
        }

        // 螺旋花瓶换层改 Z 的说明〔Lix GCode.cpp："move to next layer (" << m_layer_index << ")"，m_layer_index 为写出层号〕。
        string? layerChangeComment = _s.GcodeComments && _s.Spiral is not null
            ? "move to next layer (" + ELayer(layer).ToString(System.Globalization.CultureInfo.InvariantCulture) + ")"
            : null;
        return (next, crossingRole, layerChangeComment);
    }

    /// <summary>换层前模板。上一层推迟了出口且对象片段仍打开时，模板在片段内、未回抽、未抬升时执行：会动即判不支持。
    /// 片段已在别处结束（换刀出口之后）时不再设防。</summary>
    private TemplateOutcome BeforeLayerChangeGuarded(int layerNum, long z, OutputLayer layer)
    {
        TemplateOutcome o = Evaluate(WriterInsertionPoint.BeforeLayerChange, layerNum, z);
        if (((_exitDeferredOpen && _openSegment is not null) || _splitExit is not null || _splitTowerlessEnd is not null || _plainTcLiftPending) && o.MakesXyzUnknown)
        {
            // 子层层末已先写 END、回抽与纯 Z 还在其后（拆分出口）：模板同样在未回抽、未抬升时执行，会动即判不支持。
            throw DeferredExitTemplateMotion(layer);
        }

        return o;
    }

    private LayerCoolingPlan Cooling(int layer) =>
        _cooling is { } c && c.Layer == layer ? c : throw new InvalidOperationException("cooling plan is not the one for output layer " + layer.ToString(System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>第 <paramref name="layer"/> 层的冷却计划：以写出器此刻的位置、模态 F、已回抽量、上一条对象路径、是否在塔内、H_max 与逐物体裙边各组状态
    /// 为起点（快照），由 <see cref="LayerTimeModel"/> 估时，再求降速与降速后的 T。</summary>
    private LayerCoolingPlan BuildCoolingPlan(OutputLayer layer, LayerToolpaths tp, PlannedLayer? planned, bool lastLayer)
    {
        ReadOnlySpan<LayerStep> steps = planned is null ? AllBlocks(tp) : planned.Steps;
        bool toolchange = false;
        foreach (LayerStep st in steps)
        {
            toolchange |= st.Kind == LayerStepKind.Toolchange;
        }

        var start = new LayerTimeStart
        {
            X = _m.X,
            Y = _m.Y,
            Z = _m.Z,
            FeedMmPerMin = _m.FeedValue ?? 0,
            Tool = _tool,
            Retracted = (long[])_retracted.Clone(),
            LastPath = _lastPath,
            LastLoopWipeStart = _lastPath is { } lp ? LoopWipeStart(lp) : null,
            LastWipeUsed = _lastPath is { } lw && WipeUsed(lw),
            LastPathLayer = _lastPathLayer,
            InTower = _inTower,
            WipeSpeedSource = _wipeSpeedSource,
            HMaxNm = _hMax,
            SegmentOpen = _openSegment is not null,
            AfterExit = _afterExit,
            LiftAfterHeaderOnly = _liftAfterHeaderOnly,
            LastFillRole = _lastFillRole,
            LiftLayer = ELayer(layer),
            SkirtGroupDone = _skirtGroupDone is null ? null : ((int, int, long)[])_skirtGroupDone.Clone(),
            MergedSkirtDone = _mergedSkirtDone,
            SeqFlat = _seqLayer >= 0 ? _seqFlat : -1,
            Crossing = _s.ReduceCrossingWall ? _crossing.Clone() : null,
            CrossingVisit = _crossingVisit,
            CrossingLastOwner = _crossingLastOwner,
            CrossingUnclear = _crossingUnclear,
        };
        var constants = new LayerTimeConstants
        {
            YSafeNm = YSafeNm,
            YLimitNm = YLimitNm,
            DeltaSafeNm = DeltaSafeNm,
            ToolchangeZ = toolchange ? _templates.PredictToolchangeZ(ChangeMaxLayerZ(ELayer(layer), layer.ZNm)) : new ToolchangeZPrediction(false, 0, null, 0),
            TemplateSeconds = toolchange ? _templates.StaticMotionSeconds : null,
            TowerFootprintEdge = _job.Plan?.TowerFootprintEdge,
            TowerApproach = _job.Plan?.TowerApproach,
        };
        _modelPieces.Clear();
        LayerTimeTerms terms = LayerTimeModel.Estimate(layer, tp, steps, _job.Plan, _s, _job.Objects.Translation, _s.ObjectSegments, lastLayer, start, constants, _job.ObjectSettings,
            (p, s, fil) => OverhangModelTerms(p, s, fil, layer), _spiralLayer, GLayer(layer), _job.Timelapse?.Mode == TimelapseMode.Traditional, _job.Timelapse?.I3 == true,
            holdTowerless: _seqLayer < 0 && _s.ExcludeObject ? FilamentStartStatic : null, farthest: FarthestOf(tp), photoHead: TimelapsePhotoHead);
        if (_spiralLayer)
        {
            terms = terms.ObjectExtrusionsOnly(); // 原版冷却在螺旋后处理之后：空驶、回抽、擦嘴已删去〔Lix GCode.cpp〕
        }

        terms = terms.FromFirstObjectExtrusion(); // 首个对象挤出之前的运动计 0

        LayerCoolingPlan plan = LayerCoolingPlan.Build(GLayer(layer), terms, _s); // 冷却按原版物体层号（含只写层头的层）
        if (CoolingFanTimes is null)
        {
            return plan;
        }

        if (_fanTimes is null)
        {
            _fanTimes = [];
            foreach ((int l, double tl) in CoolingFanTimes)
            {
                if (!_fanTimes.TryGetValue(l, out Queue<double>? ql))
                {
                    _fanTimes[l] = ql = new Queue<double>();
                }

                ql.Enqueue(tl);
            }
        }

        int key = _seqLayer >= 0 ? _seqOut : layer.Index; // 本层各行的输出层号（同 _e.OutputLayer）
        return _fanTimes.TryGetValue(key, out Queue<double>? q) && q.TryDequeue(out double t) ? plan.WithFanTime(t) : plan;
    }

    /// <summary>对象挤出与裙边的冷却封顶：开压力均衡时不预先降速，由压力均衡之后的冷却照原版次序求。</summary>
    /// <summary>写 <c>G1 F</c>：经层时间降速改过的 F 按 <see cref="CoolingFeed.MinFeed"/> 判下界（下限为 0 的耗材不设 60 mm/min 下界）。</summary>
    private bool TryCooledFeed(double feed, CoolingFeed? cooled, out int length) =>
        cooled is CoolingFeed c ? _m.TryCooledFeed(_buf, feed, c.MinFeed, out length) : _m.TryFeed(_buf, feed, out length);

    private CoolingFeed? CoolingCap(LayerCoolingPlan cooling, FilamentId f) => _s.ExtrusionRateSlope > 0 ? null : cooling.FeedCapMmPerMin(f);

    // ---- 模板 ----

    private TemplateOutcome Evaluate(WriterInsertionPoint point, int layerNum, long layerZ, FilamentId? filamentId = null, FilamentId? current = null, int? tempOverride = null,
        Action<string>? beforeText = null, long? zOverrideNm = null) =>
        Run(new TemplateCall(point, current ?? _tool, layerNum, layerZ, WithZ(_m.GcodePosition(), zOverrideNm), TemplateRetracted(), new long[_retracted.Length], FilamentExtruderId: filamentId,
            NextTempOverrideC: tempOverride), beforeText: beforeText);

    /// <summary>模板注入的 <c>e_retracted</c>：单头多料时为 <see cref="_semmRetracted"/>，否则为实际回抽状态。</summary>
    private long[] TemplateRetracted() => (long[])(_s.SingleExtruderMultiMaterial ? _semmRetracted : _retracted).Clone();

    /// <summary>注入的 <c>position</c>：<paramref name="zNm"/>（打印坐标）非空时以它（加 <c>z_offset</c>）替换 Z。</summary>
    private long?[] WithZ(long?[] gcodePosition, long? zNm)
    {
        if (zNm is long z)
        {
            gcodePosition[2] = z + _s.ZOffsetNm;
        }

        return gcodePosition;
    }

    /// <summary>求值一次并把展开文本写入流；维护 M118 计数与 H_max。返回结果；文本首行的下标记在 <see cref="_lastTemplateFirst"/>。</summary>
    /// <param name="afterFirstTool">非 null 时，展开文本在第一个 <c>T</c> 行之后拆开，在两段之间调用它写引擎行（无塔起挤行："T{n} 之后、模板中其后的任何行之前"）。
    /// 展开文本没有 <c>T</c> 行时不调用。</param>
    /// <param name="beforeFirstTool">非 null 时，在第一个 <c>T</c> 行之前调用它写引擎行，返回写出的行数（记入 <see cref="_lastToolShift"/>）。</param>
    /// <param name="beforeText">非 null 时，在展开文本写入流之前以展开文本调用它写引擎行（开打腔温等待）。</param>
    private TemplateOutcome Run(TemplateCall call, Action? afterFirstTool = null, Func<int>? beforeFirstTool = null, Action<string>? beforeText = null)
    {
        FlushModes();
        call = call with { CurrentObjectIdx = _currentObjectIdx };
        TemplateOutcome o = PrintZ(_templates.Evaluate(call));
        if (call.Point == WriterInsertionPoint.MachineStart && _job.Plan?.FirstLayerHullPoints is { } hull)
        {
            // 开打模板占位符展开之后、写入流之前改写唯一一行调平（原版在 S1 之前）。只替换一行，行数不变。
            o = o with { Text = AdaptiveMesh.Apply(o.Text, MeshPoints(hull)).Text };
        }
        o = HeaterRewrite(o, call);
        o = G4SecondsRewrite(o, call);

        if (_s.FirmwareMaxAccel is int ka && TemplateAccelCheck.ScanExpanded(o.Text, ka).Violation is string bad)
        {
            // 展开后的 SET_VELOCITY_LIMIT ACCEL 超出固件上限或不能核实：R2 安全拒绝，不输出。
            throw new WriterSafetyRejectException(TemplateAccelCheck.Reason(MacroTemplateRunner.TemplateKey(call.Point), bad, ka, expanded: true));
        }

        if (_deferredLift is not null && (o.MakesXyzUnknown || TemplateHasMotion(o.Text)))
        {
            FlushDeferredLift(); // 推迟的出口抬升：模板（延时摄影、包覆检测、换层模板等）会动时先补写原来的纯 Z，不在旧打印高度上走模板的 XY
        }

        beforeText?.Invoke(o.Text);
        _lastTemplateFirst = Stream.Lines.Count;
        _lastToolShift = 0;
        if ((afterFirstTool is not null || beforeFirstTool is not null) && o.FirstToolLine is int ftl && o.Text.Length > 0)
        {
            int start = 0;
            for (int n = 0; n < ftl; n++)
            {
                start = o.Text.IndexOf('\n', start) + 1;
            }

            int cut = o.Text.IndexOf('\n', start) + 1;
            if (_waitMoved)
            {
                cut = o.Text.IndexOf('\n', cut) + 1;   // S1 挪到 T 之后的等温行与 T 同段：引擎行（S6）写在等温之后，同原版
            }
            _e.TemplateText(o.Text[..start]);
            _lastToolShift = beforeFirstTool?.Invoke() ?? 0;
            _e.TemplateText(o.Text[start..cut]);
            afterFirstTool?.Invoke();
            _e.TemplateText(o.Text[cut..]);
        }
        else
        {
            _e.TemplateText(o.Text);
        }
        if (_e.Section == StreamSection.Layers && !System.Text.Ascii.IsValid(o.Text))
        {
            // 逐层区的模板原文含非 ASCII：照写，每个插入点一次 W-GC-035。
            string key = MacroTemplateRunner.TemplateKey(call.Point);
            if (_nonAsciiTemplates.Add(key))
            {
                _issues.Add(new WriterIssue("W-GC-035", _lastTemplateFirst, _e.OutputLayer, Messages.MessageTable.Text("W-GC-035.template", ("template", key))));
            }
        }

        _m118 += o.M118Count;
        if (_m118 > 300)
        {
            throw new InvalidOperationException("more than 300 M118 lines (S-GC-000 3.5)");
        }

        if (!o.ToolLinesWellFormed || !ToolLinesQualify(o.Text, call))
        {
            throw TemplateEvaluationException.MalformedToolchange(call.Point.ToString());
        }

        if (o.MaxExtrudingZNm is long hz)
        {
            _hMax = Math.Max(_hMax, hz);
        }

        if (o.HasUndeterminedExtrudingZ)
        {
            // 取文本上界；求不出时 10 mm，并发 W-GC-016。
            long bound = o.TextZUpperBoundNm ?? 10_000_000;
            _hMax = Math.Max(_hMax, bound);
            _issues.Add(new WriterIssue("W-GC-016", _lastTemplateFirst, _e.OutputLayer, Messages.MessageTable.Text(
                "W-GC-016", ("template", MacroTemplateRunner.TemplateKey(call.Point)), ("h_max", FormatMm(_hMax)))));
        }

        return o;
    }

    /// <summary>换头行的第二道检查：写出器对展开文本独立扫描，每个 T 类行都须是插入点目标耗材的合格换头行
    /// （<see cref="Macro.ToolLine.IsQualifyingFor"/>）。目标：换料模板为 next_extruder，其余插入点为当前耗材。与宏模块的第一道检查同一规则，不共享状态。</summary>
    private static bool ToolLinesQualify(string text, TemplateCall call)
    {
        if (text.Length == 0)
        {
            return true;
        }

        int target = (call.Point == WriterInsertionPoint.ChangeFilament ? call.NextFilament ?? call.CurrentFilament : call.CurrentFilament).Value;
        foreach (Macro.ToolLine line in Macro.CommandScan.Of(text).ToolLines)
        {
            if (!line.IsQualifyingFor(target))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>模板扫描给出的 Z 事实（H_max、文本上界、T 时的 Z）由 G-code 坐标换回打印坐标（减 <c>z_offset</c>）：写出器的 Z 判据都在打印坐标下比较。
    /// 位置读回由 <see cref="MotionState.AfterTemplate"/> 换算。</summary>
    /// <summary>自适应调平的打印区域点（G-code 坐标，nm）〔U1-TCO Core AdaptiveMesh.cpp〕：首层凸包点，加各实例包围盒的两角。
    /// 原版不计 <c>extruder_offset</c>；用到的头有非零 XY 偏置时，另加各点减去该偏置后的点（写出坐标 = 热床坐标 − 偏置，<see cref="MotionState"/>），
    /// 调平范围只会更大，偏置全为 0 时与原版相同。</summary>
    private List<Point2> MeshPoints(IReadOnlyList<Point2> hull)
    {
        TaskTranslation t = _job.Objects.Translation;
        var pts = new List<Point2>(hull.Count + 8);
        foreach (Point2 p in hull)
        {
            pts.Add(t.ToBed(p));
        }

        foreach (ObjectInfo obj in _job.Objects.Objects)
        {
            foreach (ObjectInstanceInfo inst in obj.Instances)
            {
                pts.Add(t.ToBed(inst.Bounds.Min));
                pts.Add(t.ToBed(inst.Bounds.Max));
            }
        }

        var offsets = new HashSet<Point2>();
        for (int f = 0; f < _used.Length; f++)
        {
            if (_used[f] && _s.HeadOffset(new FilamentId(f)) is { } off && (off.X != 0 || off.Y != 0))
            {
                offsets.Add(off);
            }
        }

        int n = pts.Count;
        foreach (Point2 off in offsets)
        {
            for (int i = 0; i < n; i++)
            {
                pts.Add(new Point2(pts[i].X - off.X, pts[i].Y - off.Y));
            }
        }

        return pts;
    }

    private TemplateOutcome PrintZ(TemplateOutcome o)
    {
        long z = _s.ZOffsetNm;
        return z == 0 ? o : o with { MaxExtrudingZNm = o.MaxExtrudingZNm - z, TextZUpperBoundNm = o.TextZUpperBoundNm - z, ZAtFirstToolNm = o.ZAtFirstToolNm - z };
    }

    /// <summary>引擎或模板写出 <c>T</c> 之后：XY 未知，换入头（<see cref="_tool"/>）的 <c>extruder_offset</c> 自此生效。</summary>
    private void AfterToolChange()
    {
        Point2 off = _s.HeadOffset(_tool);
        _m.AfterToolChange(off.X, off.Y);
    }

    /// <summary>模板之后的接管。</summary>
    /// <summary>展开文本中有 G0–G3 / G28 运动行（不分大小写，行首空白不计）。</summary>
    private static bool TemplateHasMotion(string text)
    {
        foreach (System.Range r in text.AsSpan().Split('\n'))
        {
            ReadOnlySpan<char> l = text.AsSpan()[r].TrimStart();
            if (l.Length >= 2 && (l[0] == 'G' || l[0] == 'g'))
            {
                ReadOnlySpan<char> n = l[1..];
                int k = 0;
                while (k < n.Length && char.IsAsciiDigit(n[k]))
                {
                    k++;
                }

                if (k > 0 && int.TryParse(n[..k], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int code) && code is 0 or 1 or 2 or 3 or 28)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>模板展开文本中只给 S 的 <c>G4 S{n}</c>（n &gt; 0）改写成 <c>G4 P{n×1000}</c>：U1 固件的 G4 只读 P，S 被忽略、不停顿。
    /// 每个插入点提示一次 W-GC-040；<c>G4 S0</c> 本来就不停，照原样写。</summary>
    private TemplateOutcome G4SecondsRewrite(TemplateOutcome o, TemplateCall call)
    {
        if (o.Text.Length == 0 || TemplateRewrites.RewriteG4Seconds(o.Text, out string first) is not { } text)
        {
            return o;
        }

        string key = MacroTemplateRunner.TemplateKey(call.Point);
        if (_g4Rewritten.Add(key))
        {
            _issues.Add(new WriterIssue(GcWarnings.G4SecondsRewritten.Code, Stream.Lines.Count, -1, // 阶段级：开打、结束区也可能出现
                Messages.MessageTable.Text("W-GC-040", ("template", key), ("text", first))));
        }

        return o with { Text = text };
    }

    private void TakeOver(TemplateOutcome o)
    {
        if (o.Text.Length == 0)
        {
            return;
        }

        _m.AfterTemplate(o.MakesXyzUnknown, o.Position, o.AfterToolchange, o.ExitZNm, o.ExitXyzNm);
        // 照原版：模板之后不再一律补写 G90 / M83；只在模板留在 G91 / M82 时补写（下两行）。

        // 出现 G91 / M82 而未恢复（或最后一个模式命令之后有会移动的宏）：在下一条引擎运动之前补写 G90 / M83。
        // 结束模板之后没有引擎运动，因此不补写。
        _pendingG90 |= o.HasG91;
        _pendingM83 |= o.HasM82;

        for (int f = 0; f < _retracted.Length; f++)
        {
            if (_s.SingleExtruderMultiMaterial && o.ERetractedReadbackNm.Length > f && o.ERetractedReadbackNm[f] is long shadow)
            {
                _semmRetracted[f] = shadow; // 只改占位符读到的值，不动实际回抽状态（见 _semmRetracted）
                continue;
            }

            if (o.ERetractedReadbackNm.Length > f && o.ERetractedReadbackNm[f] is long r)
            {
                if (r != _retracted[f])
                {
                    // 模板改了该头的回抽状态：模板内先挤后抽时进入回抽状态的位置不可知，取模板首行会使 c_k 偏低、下一次 Δ 偏高（fail-open），
                    // 因此记为"由模板造成"，无塔换刀出口遇到即判不支持。
                    _retractFrom[f] = r > 0 ? RetractFromTemplate : -1;
                }

                _retracted[f] = r;
            }
        }

        if (o.HasFanCommands)
        {
            _partFan = -1;
            _auxFan = -1;
        }

        TemplateAccelCheck.Result scan = TemplateAccelCheck.ScanExpanded(o.Text, null); // 不分大小写（宏扫描的计数区分大小写）；超限已在 Run 中判
        _templateSetsAccel = scan.Accel;
        // 只有模板含改加速度的命令才作废上次的 ACCEL；只走动、位置不明不作废
        // 〔Lix GCode.cpp custom_gcode_motion_state_changes → invalidate_acceleration〕。
        if (TemplateSetsAccel(o.Text))
        {
            _lastAccel = -1;
        }

        if (TemplateSetsJerk(o.Text))
        {
            _lastJerk = 0; // 原版 invalidate_jerk
        }

        if (o.FeedrateUnknown)
        {
            _m.ForgetFeedText();                                         // 下一条运动重写 F
        }

        SyncSnapshot();
    }

    private static string FormatMm(long nm)
    {
        Span<byte> b = stackalloc byte[32];
        int n = NumberFormatter.FormatNm(nm, 3, b, NumberFormatOptions.TokenS);
        return System.Text.Encoding.ASCII.GetString(b[..n]);
    }

    internal static string RoleText(ExtrusionRole role) => role switch
    {
        // 取值表见 e_literals.json GC-P21（测试比对）。
        ExtrusionRole.OuterWall => "Outer wall",
        ExtrusionRole.InnerWall => "Inner wall",
        ExtrusionRole.OverhangWall => "Overhang wall",
        ExtrusionRole.GapInfill => "Gap infill",
        ExtrusionRole.SparseInfill => "Sparse infill",
        ExtrusionRole.InternalSolidInfill => "Internal solid infill",
        ExtrusionRole.TopSurface => "Top surface",
        ExtrusionRole.BottomSurface => "Bottom surface",
        ExtrusionRole.Bridge => "Bridge",
        ExtrusionRole.InternalBridge => "Internal Bridge",
        ExtrusionRole.Support => "Support",
        ExtrusionRole.SupportInterface => "Support interface",
        ExtrusionRole.SupportTransition => "Support transition",
        ExtrusionRole.Brim => "Brim",
        ExtrusionRole.PrimeTower => "Prime tower",
        ExtrusionRole.Custom => "Custom",
        ExtrusionRole.Skirt => "Skirt",
        ExtrusionRole.Ironing => "Ironing",
        _ => throw new ArgumentOutOfRangeException(nameof(role)),
    };
}
