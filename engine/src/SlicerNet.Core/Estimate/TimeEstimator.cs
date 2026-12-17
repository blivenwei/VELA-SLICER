using System;
using System.Collections.Generic;
using System.Globalization;

namespace SlicerNet.Core.Estimate;

/// <summary>计时的固定输入。</summary>
/// <param name="HeadOfFilament">生效映射（逻辑 → 物理头，从 0 起）；null 表示不可用。</param>
/// <param name="Model">运动模型档位（缺省为前瞻；测试可显式选简化档）。</param>
/// <param name="Basis">计时口径：产品走 <see cref="TimeBasis.Benchmark"/>；直接构造时缺省为固件口径（保留原有向量测试）。</param>
/// <param name="ConfigScv">标杆口径下文件未设 <c>SQUARE_CORNER_VELOCITY</c> 时的拐角速度：配置块 <c>machine_max_jerk_x</c> 首值。</param>
/// <param name="ConfigToolchangeS">标杆口径下每次换刀的固定时长：配置块 <c>machine_tool_change_time</c>。</param>
/// <param name="Table">S7 口径的表参数：收下的 <c>--machine-calibration</c> 表；null 为内置 v0（与给出 v0 表时同值）。</param>
internal sealed record TimeInputs(
    int FilamentCount, int HeadCount, IReadOnlyList<int>? HeadOfFilament, int InitialTool, MotionModel Model = MotionModel.Lookahead,
    TimeBasis Basis = TimeBasis.Firmware, double ConfigScv = MachineDefaults.SquareCornerVelocity, double ConfigToolchangeS = 0, TcoTimeTable? Table = null);

/// <summary>计时口径。C# 版 + libslic3r 的预计时间已上机标定、误差 &lt; 1%，作为标杆。</summary>
internal enum TimeBasis : byte
{
    /// <summary>按 U1 固件建模：开打序列固定时长、队列重启、等温、料架预挤出、按横移距离的换刀时长、ACCEL_TO_DECEL。</summary>
    Firmware,

    /// <summary>
    /// 与 C# 版（Lix libslic3r GCodeProcessor）同口径〔Lix〕：开打区的运动照计、不加固定开打时长；不计队列重启、等温与预挤出；
    /// 每次换刀固定 <c>machine_tool_change_time</c>；拐角速度缺省取 <c>machine_max_jerk_x</c>；不施加 ACCEL_TO_DECEL。
    /// </summary>
    Benchmark,

    /// <summary>S7（<c>u1tco_time_model</c>）：固件口径，参数取 <see cref="TimeInputs.Table"/>（没有表时为内置 v0）：换刀 = 成对 base + per_mm ×（|x − 换出头停靠座 X|
    /// + |Y_idle − y|）（+ Y 超出 Y_idle 时的 <c>beyond_idle_s</c>），预挤出固定时长按头。只用于 G-code 的 <c>M73</c> 与预计时间行，<c>estimate.json</c>
    /// 不用。</summary>
    TcoTable,
}


/// <summary>一次换刀的计时（<c>toolchanges.sequence[]</c>）。</summary>
internal sealed record ToolchangeTiming(int Index, int Layer, int From, int To, double TimeS, double HeatWaitS);

/// <summary>计时结果。各分项与 <see cref="Total"/> 的求和次序固定，<see cref="Total"/> 由分项求得。</summary>
internal sealed class TimeResult
{
    public required double[] ElapsedAfter { get; init; }

    /// <summary>按运动时钟的逐行时刻（预热回扫用）：开打区的行取其前最后一个移动结束时的时钟（按开打段时长伸缩），不按行数线性分配；其后有位移的移动行同 <see cref="ElapsedAfter"/>，其余行取其前最后一个移动的时刻〔原版回扫读
    /// GCodeProcessor 的逐行时刻〕。</summary>
    public double[] MachineElapsedAfter { get; init; } = [];

    public required int StartRegionLines { get; init; }

    public double StartSequence { get; init; }
    public double Motion { get; init; }
    public double Restart { get; init; }
    public double Dwell { get; init; }
    public double Toolchange { get; init; }
    public double HeatWait { get; init; }
    public double Preextrude { get; init; }
    public double Macro { get; init; }
    public double EndSequence { get; init; }
    public double TowerMotion { get; init; }
    public double PreFirstLayerMotion { get; init; }
    public double PlainComparable { get; init; }
    public int RestartCount { get; init; }

    /// <summary>开打区内的队列重启次数（S7 时钟，不计入 <see cref="RestartCount"/>；作业报告 <c>planner.restarts</c> 用）。</summary>
    public int StartRestartCount { get; init; }

    /// <summary>开打区内的停留（<c>G4</c>，s；作业报告 <c>planner.dwell_s</c> 用）。</summary>
    public double StartDwell { get; init; }

    /// <summary>开打序列已结束（第一个 <c>;LAYER_CHANGE</c>，或 S7 表 <c>to_first_heat_s</c> 所指的 <c>M109</c>）〔Core TimeModel.cpp start_from_calibration〕。</summary>
    public bool StartEnded { get; init; }

    /// <summary>T = 开打 + 运动 + 重启 + 停留 + 换刀 + 等温 + 预挤出 + 层内宏 + 结束宏（按此次序从左到右）。</summary>
    public double Total => (((((((StartSequence + Motion) + Restart) + Dwell) + Toolchange) + HeatWait) + Preextrude) + Macro) + EndSequence;

    public required IReadOnlyList<(double Start, double Duration)> Layers { get; init; }

    public required IReadOnlyList<ToolchangeTiming> Toolchanges { get; init; }

    public required SortedDictionary<string, int> UnknownCommands { get; init; }

    public required TraceTable Trace { get; init; }

    /// <summary>本次计时用的运动模型（写入 <c>calibration.values_used</c> 的 <c>motion_model</c> 与 <c>cruise_ratio_model</c>）。</summary>
    public MotionModel Model { get; init; }

    /// <summary>本次计时的口径与标杆口径下取自配置块的两个量（写入 <c>calibration.values_used</c>）。</summary>
    public TimeBasis Basis { get; init; }

    public double ConfigScv { get; init; }

    public double ConfigToolchangeS { get; init; }
}

/// <summary>简化版计时：运动按 长度 ÷ min(F·倍率, 最大速度, Z 限制)，只含 E 的移动按 |ΔE| ÷ min(F·倍率, 纯挤出速度)，不计加减速（偏短，已知限制）；非运动（队列清空与重启、停留、换刀、等温、料架预挤出、开打序列）完整计入。</summary>
internal static class TimeEstimator
{
    private const double ToolchangeBaseS = 3.6;
    private const double ToolchangePerMmS = 0.0024;
    private const double RestartS = 0.25;

    /// <summary>
    /// S7 官方 2.4.1 塔写法的换头时长修正（s）。表的成对 base_s（calibration_v1 2026-11-20 起 +0.9 s）是在每次换头 3–4 次 <c>M400</c> 的塔上拟合的；官方 2.4.1 塔
    /// 每次换头只 1 次 <c>M400</c>（另 2 条 <c>G4 S0</c>）。按 Klipper park 日志逐段核对（2026-12-16）：12-07..12-16 应用发送的 6 件（2–4 头，2545 段）每段多算 0.42–0.69 s，
    /// 各件均值的中位 0.52 s；T-U1实机-036 四柱件 B 同向；同期 Lix 塔一件（531 段）0.15 s，Lix 塔不改。取 0.45 而非 0.52：这几件在开打段（4 头约 +15 s）与第一层另有少算，
    /// 26 件已记录打印的整盘误差 RMS 0.98 % → 0.82 %，最大 2.07 % 不变。放在代码而不放表：应用按自己的字段表核对校准表（未知字段拒收），加键要两边一起改。只用于官方固件系列。
    /// </summary>
    private const double Official241ChangeS = -0.45;
    private const double StartFixedS = 351.74;
    private const double PerProbePointS = 1.06;
    private const double PreextrudeFixedS = 9.0;
    private const double PreextrudeRateMmPerS = 6.0;
    private const double PreextrudeFirstLengthMm = 20.0;
    private const string Preextrude = "SM_PRINT_PREEXTRUDE_FILAMENT";
    private const string SwitchCheck = "SM_PRINT_CHECK_SWITCH_EXTRUDER";

    /// <summary>使运动队列以 0 速结束的标准命令；<c>T</c> 与不在不移动清单中的扩展命令另判。</summary>
    private static readonly HashSet<string> FlushStandard = new(StringComparer.Ordinal) { "M400", "G4", "M109", "M190", "G28" };

    /// <summary>计时已解读、不进入 <c>unknown_commands</c> 的标准命令。</summary>
    private static readonly HashSet<string> KnownStandard = new(StringComparer.Ordinal)
    {
        "G0", "G1", "G2", "G3", "G4", "G17", "G21", "G28", "G90", "G91", "G92", "M73", "M82", "M83", "M104", "M106", "M107", "M109",
        "M117", "M118", "M140", "M190", "M191", "M200", "M204", "M220", "M221", "M400",
    };

    /// <summary><c>M191 S</c> 大于 40 °C 时按同步等待计的腔温等待（s）〔Lix GCodeProcessor.cpp process_M191〕。</summary>
    private const double ChamberWaitS = 720.0;

    /// <summary>不计时的行（S8 标记）：按引用识别的空注释。不是移动，不推进开打区时钟，其余行的时刻因此与没有这些行时相同。</summary>
    internal static readonly string Transparent = new(';', 1);

    /// <summary>没有分段的移动记一段 0（原先 <c>[0]</c>）。</summary>
    private static readonly double[] ZeroSegment = [0];

    public static TimeResult Run(IReadOnlyList<string> lines, TimeInputs inputs, LineObserver? observer = null)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var run = new Incremental(inputs) { Observer = observer };
        foreach (string l in lines)
        {
            run.Push(l);
        }

        return run.Finish();
    }

    /// <summary>
    /// 一次计时的状态：同一队列段内的移动、重启、<c>M104</c>、层起点与行先挂起，遇到清空点、开打区与第一层的交界或文件结尾时求解该段，再按行序回放得到确切时刻（只有 <c>M109</c> 需要按时刻查询加热器，它本身是清空点）。
    /// 逐行推入：<see cref="Run"/> 即逐行推入后收尾。开打区长度与探测点数只依赖到第一个 <c>;LAYER_CHANGE</c> 为止的行：此前的行先缓冲，确定后再逐行推进。
    /// </summary>
    /// <summary>逐行旁听计时扫描（分道塔作业数据）：行号、行文本、扫描器（本行之后的状态）、种类、是否在开打区。不改变计时。</summary>
    internal delegate void LineObserver(int k, string line, GcodeScanner scanner, ScanKind kind, bool inStart);

    internal sealed class Incremental(TimeInputs inputs)
    {
        /// <summary>逐行旁听（可为 null）：在扫描器读完本行、开打区判定之后调用。</summary>
        public LineObserver? Observer { get; init; }

        private readonly List<MoveSpec> _specs = [];
        private readonly List<Act> _acts = [];
        private readonly TraceTable _trace = new();
        private readonly List<ToolchangeTiming> _toolchanges = [];
        private readonly List<double> _layerStarts = [];
        private readonly SortedDictionary<string, int> _unknown = new(StringComparer.Ordinal);
        private readonly HashSet<int> _preextruded = [];
        private HeaterModel _heater = null!;
        private readonly List<double> _elapsed = [];
        private readonly List<bool> _known = [];
        private readonly List<string> _startBuffer = [];
        private bool _started;
        private GcodeScanner _scanner = null!;
        private double?[] _startTargets = [];
        private int _startLines, _layersSeen, _next;
        private double _startSeq;
        private bool _flushed = true;              // 文件开头队列为空
        private bool _startEnded;                  // 开打序列已结束（第一个 ;LAYER_CHANGE，或 S7 表的 to_first_heat_s 所指的 M109）
        private bool _startAtHeat;                 // 开打序列在 M109 行结束（S7 表 to_first_heat_s）
        private int? _waitingToolchange;           // 最近一次换刀，等待其后的 M109 T{to}
        private double _cursor, _motion, _restart, _dwell, _tc, _heat, _pre, _tower, _preFirst, _startDwell;
        private int _restarts, _startRestarts;

        // S7 开打区的规划器时钟（原版 rows 按此在开打段上线性分配）：开打区内的运动、重启、停留、换刀与 M109 等温照常推进 _sc，不计入各分项；_scEnd 为开打序列结束时的时钟。
        // _clock[k] 为移动行 k（原版会执行的）结束时的时钟，其他行为 −1（开打区的行取其前最后一个移动的时钟）。
        private readonly List<double> _clock = [];

        // 开打区之后有位移的移动行（原版 GCodeProcessor 只为有位移的移动建块、记逐行时刻）；预热回扫用。
        private readonly HashSet<int> _moved = [];
        private double _sc, _scEnd;
        private HeaterModel? _startHeater;
        private int _switchFrom = -1;               // SM_PRINT_CHECK_SWITCH_EXTRUDER 时的头（first_use_runs 为真时），否则 −1
        private readonly bool[] _usedHeads = new bool[4];   // T 行选过的物理头（含开打区）
        private bool _g4Tower;                     // S7：第一层之后见过塔段内的 G4（官方 2.4.1 塔写法），此后换头加 Official241ChangeS

        private bool Bench => inputs.Basis == TimeBasis.Benchmark;

        private bool Tco => inputs.Basis == TimeBasis.TcoTable;

        /// <summary>S7 的表参数（没有表时为内置 v0）；只在 <see cref="Tco"/> 时用。</summary>
        private TcoTimeTable T => inputs.Table ?? TcoTimeTable.V0;

        private double MaxV => Tco ? T.MaxVelocity : MachineDefaults.MaxVelocity;
        private double MaxZV => Tco ? T.MaxZVelocity : MachineDefaults.MaxZVelocity;
        private double MaxZA => Tco ? T.MaxZAccel : MachineDefaults.MaxZAccel;
        private double ExtrudeOnlyV => Tco ? T.ExtrudeOnlyVelocity : MachineDefaults.ExtrudeOnlyVelocity;
        private double ExtrudeOnlyA => Tco ? T.ExtrudeOnlyAccel : MachineDefaults.ExtrudeOnlyAccel;

        public void Push(string line)
        {
            ArgumentNullException.ThrowIfNull(line);
            if (_started)
            {
                Step(line);
                return;
            }

            _startBuffer.Add(line);
            if (line == ";LAYER_CHANGE")
            {
                Begin(_startBuffer.Count - 1);
            }
        }

        /// <summary>开打区长度确定（第一个 <c>;LAYER_CHANGE</c> 的行号，没有时为全文行数）：求开打序列时长、建扫描器，推进缓冲的行。</summary>
        private void Begin(int startLines)
        {
            ArgumentNullException.ThrowIfNull(inputs);
            _started = true;
            _startLines = startLines;
            _startSeq = Bench ? 0 : StartFixedS + (PerProbePointS * ProbePoints(_startBuffer, startLines));
            if (Tco && inputs.Table is { } table)
            {
                // S7 开打段按发送时的缺省选项（不开自动调平）计：U1 固件只在发送请求打开自动调平时才执行 BED_MESH_CALIBRATE〔u1-klipper bed_mesh.py〕，
                // 表的 total_s / to_first_heat_s 是不调平的实测开打，所以开打段 = 基准，不按探测点数增减；调平时间由应用的发送对话框按所选方式加上。
                // 〔已知差异：原版 Core RC1 为 max(0, 基准 + (探测点数 − 官方点数) × 每点)，只测打印区域时少算。〕
                // to_first_heat_s ≥ 0 且开打区内 BED_MESH_CALIBRATE 之后有 M109 时，开打段在该行结束、基准取 to_first_heat_s，其后到第一层的行照常计时。没有表时保持内置 v0（351.74
                // + 1.06 × 点数）；产品总带表。
                double total = table.StartTotal;
                if (table.StartToHeat >= 0 && FirstHeatAfterMesh(_startBuffer, startLines) is int heat)
                {
                    _startLines = heat;
                    _startAtHeat = true;
                    total = table.StartToHeat;
                }

                _startSeq = Math.Max(0, total);
            }

            _scanner = new GcodeScanner(new ScannerOptions(inputs.FilamentCount, inputs.HeadCount, inputs.HeadOfFilament, inputs.InitialTool, 0, 0,
                Tco ? T.ArcResolution : MachineDefaults.ArcResolutionMm, Tco ? T : null));
            _heater = new HeaterModel(inputs.HeadCount, Tco ? HeaterParams.Of(T) : HeaterParams.Builtin);
            _startHeater = Tco ? new HeaterModel(inputs.HeadCount, HeaterParams.Of(T)) : null;
            _startTargets = new double?[inputs.HeadCount];
            foreach (string l in _startBuffer)
            {
                Step(l);
            }

            _startBuffer.Clear();
        }

        private void Step(string line)
        {
            int k = _next++;
            _elapsed.Add(0);
            _clock.Add(-1);
            _known.Add(false);
            ScanKind kind = _scanner.Step(line);
            bool inStart = k < _startLines;
            Observer?.Invoke(k, line, _scanner, kind, inStart);
            if (_startAtHeat && k == _startLines && !_startEnded)
            {
                EndStart();   // S7 表 to_first_heat_s：开打段在 BED_MESH_CALIBRATE 之后的第一个 M109 处结束（该行起照常计时）
            }

            if (_scanner.LayerChanges > _layersSeen)
            {
                _layersSeen = _scanner.LayerChanges;
                if (_layersSeen == 1 && !_startEnded)
                {
                    EndStart();
                }

                _layerStarts.Add(double.NaN);
                _acts.Add(new Act { Kind = ActKind.LayerMark, K = k, Layer = _layerStarts.Count - 1 });
            }

            string cmd = _scanner.Command;
            if (Tco && cmd.Length > 1 && cmd[0] == 'T' && char.IsAsciiDigit(cmd[1]) && _scanner.HeadOf(_scanner.CurrentTool) is int used && used >= 0 && used < _usedHeads.Length)
            {
                _usedHeads[used] = true;   // 每个 T 行都算用到（含第一个与同头）
            }
            switch (kind)
            {
                case ScanKind.Move:
                case ScanKind.Arc:
                {
                    if ((!inStart || Tco) && _flushed)
                    {
                        _acts.Add(new Act { Kind = ActKind.Restart, K = k, InStart = inStart });
                    }

                    int first = _specs.Count;
                    AddSpecs(_scanner, kind);
                    _acts.Add(new Act { Kind = ActKind.Move, K = k, First = first, Count = _specs.Count - first, InTower = _scanner.InTower, InStart = inStart, Layer = _layersSeen, MovedFromLast = _scanner.XyzMovedFromLast });
                    _flushed = false;
                    break;
                }

                case ScanKind.Toolchange:
                {
                    Flush(_known);
                    double t = inStart ? 0 : Bench ? inputs.ConfigToolchangeS : Tco ? TableToolchangeSeconds(_scanner, T) : ToolchangeSeconds(_scanner);
                    if (Tco && !inStart && _g4Tower && !T.Paxx)
                    {
                        // 官方 2.4.1 塔（塔段用 G4 S0 清前瞻、每次换头只 1 次 M400）：成对 base_s 是在每次换头 3–4 次 M400 的塔上拟合的，按段实测每次多算 0.42–0.69 s
                        // （见 Official241ChangeS）。按塔段内第一条 G4 认出写法，之后的换头生效（第一次换头不改）。
                        t = Math.Max(0, t + Official241ChangeS);
                    }

                    if (Tco && inStart)
                    {
                        _sc += StartToolchangeSeconds(_scanner, T);
                    }

                    if (!inStart)
                    {
                        _tc += t;
                        _cursor += t;
                        _toolchanges.Add(new ToolchangeTiming(_toolchanges.Count + 1, _layersSeen, _scanner.ToolchangeFrom, _scanner.CurrentTool, t, 0));
                        _waitingToolchange = _toolchanges.Count - 1;
                    }

                    _trace.Add(k, TraceKind.Toolchange, [t], [0], inStart ? 0 : _layersSeen);
                    _flushed = true;
                    break;
                }

                default:
                    if (cmd.Length == 0)
                    {
                        break;
                    }

                    bool chamberWait = cmd == "M191" && ChamberWaitApplies(_scanner.Arguments);   // 只在等待时同步（原版 ≤ 40 °C 不同步）
                    bool flush = FlushStandard.Contains(cmd) || chamberWait || (!IsStandard(cmd) && !GcodeScanner.IsNonMoving(cmd));
                    if (flush)
                    {
                        Flush(_known);

                        // S7 第一层之后的 G4：固件只把前瞻队列排到停（运动在此处减到 0），不等队列排空，之后的移动不经"队列重启"〔u1-klipper-2.0.0 toolhead.py dwell 不进
                        // NeedPrime；wait_moves（M400）才轮询到队列空〕。
                        // 官方 2.4.1 塔每次换头 2 条 G4 S0，实测每条额外耗时约 0.03 s，而按清空点计一次重启 0.25 s。开打区照旧（开打段取表）。
                        _flushed = _flushed || !(Tco && !inStart && cmd == "G4");
                        if (Tco && !inStart && _layersSeen > 0 && cmd == "G4" && _scanner.InTower)
                        {
                            _g4Tower = true;
                        }
                    }

                    if (cmd is "M104" or "M109" && TemperatureHead(_scanner, inputs.HeadCount) is (int head, double target))
                    {
                        if (inStart)
                        {
                            _startTargets[head] = target;
                            if (_startHeater is not null)
                            {
                                StartHeater(cmd == "M109", head, target, k);
                            }
                        }
                        else if (cmd == "M104")
                        {
                            _acts.Add(new Act { Kind = ActKind.Heater, K = k, Head = head, Target = target });
                        }
                        else
                        {
                            _heater.SetTarget(head, target, _cursor);
                            double w = Bench ? 0 : _heater.WaitSeconds(head, _cursor);
                            if (Tco && T.WaitPoll > 0 && w > 0)
                            {
                                w = Math.Ceiling((w / T.WaitPoll) - 1e-9) * T.WaitPoll;   // 一次没等完：到下一个整轮询周期〔源码 TimeModel.cpp polled〕
                            }

                            _heat += w;
                            _cursor += w;
                            if (_waitingToolchange is int i && _scanner.HeadOf(_toolchanges[i].To) == head && _toolchanges[i].HeatWaitS == 0)
                            {
                                _toolchanges[i] = _toolchanges[i] with { HeatWaitS = w };
                                _waitingToolchange = null;
                            }
                        }
                    }
                    else if ((cmd == "G4" || chamberWait) && !inStart)
                    {
                        double d = chamberWait ? ChamberWaitS : Dwell(_scanner.Arguments);
                        _dwell += d;
                        _cursor += d;
                    }
                    else if ((cmd == "G4" || chamberWait) && Bench)
                    {
                        double d = chamberWait ? ChamberWaitS : Dwell(_scanner.Arguments);
                        _startDwell += d;   // 标杆口径：开打区的停留也计入开打序列（〔Lix〕process_G4 不分区）
                        _sc += d;           // 开打区时钟同样推进（G4 是清空点，其前的移动已记入），停留落在其后的移动上（预热回扫）
                    }
                    else if ((cmd == "G4" || chamberWait) && Tco)
                    {
                        double d = chamberWait ? ChamberWaitS : Dwell(_scanner.Arguments);
                        _sc += d;           // S7 开打区时钟
                        _startDwell += d;   // 只供作业报告 planner.dwell_s；S7 的开打段时长取表，不用它
                    }
                    else if (cmd == SwitchCheck && Tco && inStart && T.PreextrudeFirstRuns)
                    {
                        _switchFrom = _scanner.HeadOf(_scanner.CurrentTool) ?? -1;
                    }
                    else if (cmd == Preextrude && !inStart && (!Bench || HasForce(_scanner.Arguments)))
                    {
                        // 标杆口径的例外：原版文件没有层内带 FORCE=1 的料架起挤，标杆没覆盖它；本库写的 S6 行
                        // 按固定 9 s + L ÷ 6 mm/s 计（真机每次约 15 s，计 0 时表头估时偏乐观 40 %）。不带 FORCE 的模板行照旧计 0。
                        double p = PreextrudeSeconds(_scanner, _preextruded, Tco ? T : null);
                        _pre += p;
                        _cursor += p;
                    }
                    else if (cmd == "PRINT_END" && Tco && T.EndPark >= 0 && !inStart)
                    {
                        PrintEnd();
                    }

                    if (!inStart)
                    {
                        CountUnknown(cmd, _unknown);
                    }

                    break;
            }

            if (_acts.Count > 0)
            {
                _acts.Add(new Act { Kind = ActKind.Line, K = k });
            }
            else
            {
                _elapsed[k] = _cursor;
                _known[k] = true;
            }
        }

        /// <summary>S7 开打区的 <c>M104</c>/<c>M109</c>：在开打区时钟上推进单独的加热器（开打序列结束时各头视为已到温）；<c>M109</c> 等到温并按轮询取整，计入开打区时钟；<c>M104</c>
        /// 排进队列，在其前的运动之后生效〔源码 TimeModel.cpp heater〕。</summary>
        private void StartHeater(bool wait, int head, double target, int k)
        {
            if (!wait)
            {
                _acts.Add(new Act { Kind = ActKind.Heater, K = k, Head = head, Target = target, InStart = true });
                return;
            }

            _startHeater!.SetTarget(head, target, _sc);
            if (target <= 0)
            {
                return;
            }

            double w = _startHeater.WaitSeconds(head, _sc);
            if (T.WaitPoll > 0 && w > 0)
            {
                w = Math.Ceiling((w / T.WaitPoll) - 1e-9) * T.WaitPoll;
            }

            _sc += w;
        }

        /// <summary>开打段的换头检查〔源码 Core RC1 TimeModel.cpp switch_check_s〕：从检查时的头起按头号升序换到每个用到的头，再换回；每次换刀 = base + per_mm ×
        /// grab_end_offset，合计乘 <c>bias.toolchange</c>。没有检查行或 first_use_runs 为假时为 0。</summary>
        private double SwitchCheckSeconds()
        {
            int from = _switchFrom;
            if (from < 0 || from >= 4)
            {
                return 0;
            }

            TcoTimeTable t = T;
            double sum = 0;
            int cur = from;
            for (int i = 0; i < 4; i++)
            {
                if ((_usedHeads[i] || i == from) && i != cur)
                {
                    sum += t.Pairs[cur, i].Base + (t.Pairs[cur, i].PerMm * t.GrabEndOffset);
                    cur = i;
                }
            }

            if (cur != from)
            {
                sum += t.Pairs[cur, from].Base + (t.Pairs[cur, from].PerMm * t.GrabEndOffset);
            }

            return sum * t.BiasToolchange;
        }

        /// <summary>
        /// S7 表 <c>end_sequence.park_s</c> ≥ 0 时的 <c>PRINT_END</c>〔源码 Core RC1 TimeModel.cpp print_end；fluidd.cfg PRINT_END〕：回抽 5
        /// mm（35 mm/s）与 Z 抬升（33.3 mm/s；Z &lt; 195 抬到 200，&lt; 265 加 5，再往上加 2、封顶 270.5）同一队列段，
        /// 排空，加 <c>park_s</c>（计入换刀），头移到当前头停靠座 X 与 Y_idle，再以 50 mm/s 移到 X5 Y5 并排空。两段各一次队列重启。Z 或起点 X/Y 未知时略去对应的移动。
        /// </summary>
        private void PrintEnd()
        {
            GcodeScanner s = _scanner;
            TcoTimeTable t = T;
            var lift = new List<MoveSpec>(2);
            double ea = ExtrudeOnlyA;
            lift.Add(new MoveSpec { D = 5, VCap = Math.Min(35, ExtrudeOnlyV), A = ea, Av = Av(s, ea, false), EOnly = true });
            if (s.StartAxisKnown.Z)
            {
                const double MaxZ = 270.5;
                double z = s.Start.Z;
                double dz = z < 195 ? 200 - z : z < 265 ? 5 : z < MaxZ - 2 ? 2 : z < MaxZ ? MaxZ - z : 0;
                if (dz > 0)
                {
                    double a = Math.Min(s.Accel, MaxZA);
                    lift.Add(new MoveSpec { D = dz, Uz = 1, VCap = Cap(2000.0 / 60, dz, dz, MaxV, MaxZV), A = a, Av = Av(s, a, false) });
                }
            }

            double motion = Segment(lift);
            _tc += t.EndPark;
            _cursor += t.EndPark;
            double x = s.CurrentHead is int h && h >= 0 && h < 4 ? t.DockX[h] : s.Start.X;
            if (s.CurrentHead is int known && known >= 0 && known < 4 || s.StartAxisKnown.X)
            {
                double dx = 5 - x, dy = 5 - t.YIdle, length = Math.Sqrt((dx * dx) + (dy * dy));
                if (length > 0)
                {
                    double a = s.Accel;
                    motion += Segment([new MoveSpec { D = length, Ux = dx / length, Uy = dy / length, VCap = Cap(3000.0 / 60, length, 0, MaxV, MaxZV), A = a, Av = Av(s, a, false), HasXy = true }]);
                }
            }

            _motion += motion;
        }

        /// <summary>一个单独的队列段（段首重启一次）：求解并推进时间线，返回运动耗时。</summary>
        private double Segment(List<MoveSpec> moves)
        {
            MoveSpec[] specs = [.. moves];
            var seconds = new double[specs.Length];
            var peaks = new double[specs.Length];
            LookaheadPlanner.Solve(specs, _scanner.SquareCornerVelocity, T.InstantCornerVelocity, seconds, peaks);
            double sum = 0;
            foreach (double v in seconds)
            {
                sum += v;
            }

            _restart += T.BufferTimeStart;
            _restarts++;
            _cursor += T.BufferTimeStart + sum;
            return sum;
        }

        /// <summary>S7 表的 <c>bias</c>〔源码 Core RC1 TimeModel.cpp finish〕：运动、换刀、等温各乘系数，预挤出与开打段不乘；开打段之后各行的时刻按 (总时长 − 开打段) 的比例线性伸缩。</summary>
        private void ApplyBias()
        {
            TcoTimeTable t = T;
            double before = _motion + _restart + _dwell + _tc + _heat + _pre;
            _motion *= t.BiasMotion;
            _restart *= t.BiasMotion;
            _dwell *= t.BiasMotion;
            _tower *= t.BiasMotion;
            _tc *= t.BiasToolchange;
            _heat *= t.BiasHeatWait;
            double after = _motion + _restart + _dwell + _tc + _heat + _pre;
            double scale = before > 0 ? after / before : 1;
            for (int k = _startLines; k < _elapsed.Count; k++)
            {
                _elapsed[k] = _startSeq + ((_elapsed[k] - _startSeq) * scale);
            }

            for (int i = 0; i < _layerStarts.Count; i++)
            {
                _layerStarts[i] = _startSeq + ((_layerStarts[i] - _startSeq) * scale);
            }

            _cursor = _startSeq + ((_cursor - _startSeq) * scale);
        }

        /// <summary>开打段加上换头检查 <paramref name="seconds"/>（用到的头在文件末尾才知道）：开打段之后的各时刻一并后移。</summary>
        private void ShiftAfterStart(double seconds)
        {
            if (seconds <= 0)
            {
                return;
            }

            _startSeq += seconds;
            for (int k = _startLines; k < _elapsed.Count; k++)
            {
                _elapsed[k] += seconds;
            }

            for (int i = 0; i < _layerStarts.Count; i++)
            {
                _layerStarts[i] += seconds;
            }

            _cursor += seconds;
        }

        /// <summary>开打序列结束：开打区单独成段（按清空计）；开打区内设定的目标视为已到温（原版 settle_all）。</summary>
        private void EndStart()
        {
            _startEnded = true;
            Flush(_known);
            _scEnd = _sc;
            if (Bench)
            {
                _startSeq = _preFirst + _startDwell;   // 标杆口径：开打区即其运动与停留耗时
            }

            _cursor = _startSeq;
            for (int h = 0; h < _startTargets.Length; h++)
            {
                if (_startTargets[h] is double t && (t > 0 || !Tco))
                {
                    _heater.AssumeReached(h, t);   // S7：只有目标 > 0 的头视为到温，目标为 0 的头保持原温度（室温）〔源码 TimeModel.cpp settle_all〕
                }
            }
        }

        public TimeResult Finish()
        {
            if (!_started)
            {
                Begin(_startBuffer.Count);
            }

            Flush(_known);
            if (Bench && _layersSeen == 0)
            {
                _startSeq = _preFirst + _startDwell;
            }

            bool byClock = Tco && _startEnded;
            if (!byClock)
            {
                // 开打区的行按运动时钟分配：每行取其前最后一个移动结束时的开打区时钟占总时钟的比例 × 开打序列时长；文件头、缩略图块、注释、宏与不计时行不推进时钟，取前一个移动的时刻
                // 〔原版 OrcaSlicer GCodeProcessor.cpp：M73 只在 G0–G3 之后按该移动的累计时间写〕。没有移动时各行取 0，开打区结束时取满。
                double end = _startEnded ? _scEnd : _sc;
                double clock = 0;
                for (int k = 0; k < _startLines && k < _elapsed.Count; k++)
                {
                    clock = _clock[k] >= 0 ? _clock[k] : clock;
                    _elapsed[k] = end > 0 && clock < end ? clock / end * _startSeq : (end > 0 ? _startSeq : 0);
                }

                if (_startLines > 0 && _startLines <= _elapsed.Count && end <= 0)
                {
                    _elapsed[_startLines - 1] = _startSeq;   // 开打区没有移动：开打序列在其最后一行结束
                }
            }

            if (_layersSeen == 0 && !_startEnded)
            {
                _cursor = _startSeq;   // 没有 ;LAYER_CHANGE：整份文件视为开打序列
            }

            if (Tco && (T.BiasMotion != 1 || T.BiasToolchange != 1 || T.BiasHeatWait != 1))
            {
                ApplyBias();
            }

            if (byClock)
            {
                ShiftAfterStart(SwitchCheckSeconds());
                double clock = 0;
                for (int k = 0; k < _startLines && k < _elapsed.Count; k++)
                {
                    clock = _clock[k] >= 0 ? _clock[k] : clock;   // 该行之前（含本行）最后一个移动结束时的时钟〔源码 TimeExport.cpp time_before〕
                    _elapsed[k] = _scEnd > 0 && clock < _scEnd ? clock / _scEnd * _startSeq : _startSeq;
                }
            }

            var layers = new List<(double, double)>(_layerStarts.Count);
            for (int i = 0; i < _layerStarts.Count; i++)
            {
                double end = i + 1 < _layerStarts.Count ? _layerStarts[i + 1] : _cursor;
                layers.Add((_layerStarts[i], end - _layerStarts[i]));
            }

            double[] machine = [.. _elapsed];
            if (!byClock)
            {
                double clock = 0;
                for (int k = 0; k < _startLines && k < machine.Length; k++)
                {
                    clock = _clock[k] >= 0 ? _clock[k] : clock;
                    machine[k] = _scEnd > 0 && clock < _scEnd ? clock / _scEnd * _startSeq : _startSeq;
                }
            }

            // 开打区之后：不是有位移的移动的行取其前最后一个移动的时刻〔原版 m_times 只在移动行更新；换刀、停留等附加时间计在其后的移动上〕。
            double last = _startLines > 0 && _startLines <= machine.Length ? machine[_startLines - 1] : 0;
            for (int k = Math.Max(0, _startLines); k < machine.Length; k++)
            {
                if (_moved.Contains(k))
                {
                    last = machine[k];
                }
                else
                {
                    machine[k] = last;
                }
            }

            return new TimeResult
            {
                ElapsedAfter = [.. _elapsed],
                MachineElapsedAfter = machine,
                StartRegionLines = _startLines,
                StartSequence = _startSeq,
                Motion = _motion,
                Restart = _restart,
                Dwell = _dwell,
                Toolchange = _tc,
                HeatWait = _heat,
                Preextrude = _pre,
                Macro = 0,
                EndSequence = 0,
                TowerMotion = _tower,
                PreFirstLayerMotion = _preFirst,
                PlainComparable = _motion + _preFirst,
                RestartCount = _restarts,
                StartRestartCount = _startRestarts,
                StartDwell = _startDwell,
                StartEnded = _startEnded,
                Layers = layers,
                Toolchanges = _toolchanges,
                UnknownCommands = _unknown,
                Trace = _trace,
                Model = inputs.Model,
                Basis = inputs.Basis,
                ConfigScv = inputs.ConfigScv,
                ConfigToolchangeS = inputs.ConfigToolchangeS,
            };
        }

        /// <summary>求解当前队列段并按行序回放挂起的动作。</summary>
        private void Flush(List<bool> known)
        {
            if (_acts.Count == 0)
            {
                return;
            }

            var seconds = new double[_specs.Count];
            var peaks = new double[_specs.Count];
            MoveSpec[] specs = [.. _specs];
            if (inputs.Model == MotionModel.Lookahead)
            {
                LookaheadPlanner.Solve(specs, ScvOf(specs), Tco ? T.InstantCornerVelocity : MachineDefaults.InstantaneousCornerVelocity, seconds, peaks);
            }
            else
            {
                LookaheadPlanner.SolveSimplified(specs, seconds, peaks);
            }

            foreach (Act a in _acts)
            {
                switch (a.Kind)
                {
                    case ActKind.Restart when a.InStart:
                        _sc += T.BufferTimeStart;   // S7 开打区时钟
                        _startRestarts++;
                        break;
                    case ActKind.Restart:
                        double rs = Bench ? 0 : Tco ? T.BufferTimeStart : RestartS;
                        _restart += rs;
                        _restarts++;
                        _cursor += rs;
                        break;
                    case ActKind.Heater when a.InStart:
                        _startHeater!.SetTarget(a.Head, a.Target, _sc);
                        break;
                    case ActKind.Heater:
                        _heater.SetTarget(a.Head, a.Target, _cursor);
                        break;
                    case ActKind.LayerMark:
                        _layerStarts[a.Layer] = _cursor;
                        break;
                    case ActKind.Move:
                    {
                        ReadOnlySpan<double> sec = a.Count == 0 ? ZeroSegment : seconds.AsSpan(a.First, a.Count);
                        ReadOnlySpan<double> pk = a.Count == 0 ? ZeroSegment : peaks.AsSpan(a.First, a.Count);
                        double sum = 0;
                        foreach (double v in sec)
                        {
                            sum += v;
                        }

                        if (a.InStart)
                        {
                            _preFirst += sum;
                            _sc += sum;
                            if (a.Count > 0 || a.MovedFromLast)
                            {
                                _clock[a.K] = _sc;   // 原版不记长度为 0 的移动；起点未知时按上次写出的值判断（原版的位置不因 G28 与宏改变）
                            }
                            _trace.AddZeroSeconds(a.K, TraceKind.Move, pk, 0);   // 开打区本段耗时为 0
                        }
                        else
                        {
                            if (a.Count > 0 || a.MovedFromLast)
                            {
                                _moved.Add(a.K);
                            }

                            _motion += sum;
                            _cursor += sum;
                            if (a.InTower)
                            {
                                _tower += sum;
                            }

                            _trace.Add(a.K, TraceKind.Move, sec, pk, a.Layer);
                        }

                        _elapsed[a.K] = _cursor;
                        known[a.K] = true;
                        break;
                    }

                    case ActKind.Line:
                        _elapsed[a.K] = _cursor;
                        known[a.K] = true;
                        break;
                }
            }

            _acts.Clear();
            _specs.Clear();
            _scv.Clear();
        }

        private readonly List<double> _scv = [];

        private double ScvOf(MoveSpec[] specs) => _scv.Count > 0 ? _scv[0] : MachineDefaults.SquareCornerVelocity;

        /// <summary>由扫描器状态构造本行的移动（圆弧每段弦一条）；长度为 0 的移动不进入队列。</summary>
        private void AddSpecs(GcodeScanner s, ScanKind kind)
        {
            double v = s.CommandedSpeed;
            if (v <= 0)
            {
                v = MaxV;
                Count(_unknown, "missing_feedrate");
            }

            if (!s.StartKnown)
            {
                Count(_unknown, "unknown_position_move");
            }

            if (_scv.Count == 0)
            {
                _scv.Add(Bench && !s.SquareCornerVelocitySet ? inputs.ConfigScv : s.SquareCornerVelocity);   // M4 一个队列段内 SCV 不变（模板只在段外改）
            }

            double totalE = EstimateFormat.ToDouble(s.DeltaENano);
            if (kind == ScanKind.Move)
            {
                (bool kx, bool ky, bool kz) = s.StartAxisKnown;
                double dx = kx ? s.End.X - s.Start.X : 0, dy = ky ? s.End.Y - s.Start.Y : 0, dz = kz ? s.End.Z - s.Start.Z : 0;
                double length = Math.Sqrt((dx * dx) + (dy * dy) + (dz * dz));
                if (length == 0)
                {
                    double e = Math.Abs(totalE);
                    if (e > 0)
                    {
                        double a = ExtrudeOnlyA;
                        _specs.Add(new MoveSpec { D = e, VCap = Math.Min(v, ExtrudeOnlyV), A = a, Av = Av(s, a, Bench), EOnly = true });
                    }

                    return;
                }

                Add(s, v, dx, dy, dz, length, totalE);
                return;
            }

            IReadOnlyList<(double X, double Y, double Z)> seg = s.ArcSegments;
            (double X, double Y, double Z) from = s.Start;
            double perSegment = totalE / seg.Count;
            for (int i = 0; i < seg.Count; i++)
            {
                double dx = seg[i].X - from.X, dy = seg[i].Y - from.Y, dz = seg[i].Z - from.Z;
                double length = Math.Sqrt((dx * dx) + (dy * dy) + (dz * dz));
                if (length > 0)
                {
                    Add(s, v, dx, dy, dz, length, perSegment);
                }

                from = seg[i];
            }
        }

        private void Add(GcodeScanner s, double v, double dx, double dy, double dz, double length, double e)
        {
            double a = s.Accel;
            if (dz != 0)
            {
                a = Math.Min(a, MaxZA * length / Math.Abs(dz));
            }

            _specs.Add(new MoveSpec
            {
                D = length,
                Ux = dx / length,
                Uy = dy / length,
                Uz = dz / length,
                VCap = Cap(v, length, dz, MaxV, MaxZV),
                A = a,
                Av = Av(s, a, Bench),
                Rho = e / length,
                HasXy = dx != 0 || dy != 0,
            });
        }

        /// <summary>a_v：给过 <c>ACCEL_TO_DECEL</c> 时取其当前值，否则 a × (1 − r)；r = 0 时为 ∞（不施加）。</summary>
        private static double Av(GcodeScanner s, double a, bool bench) =>
            bench ? double.PositiveInfinity : s.AccelToDecel is double atd ? atd : s.MinimumCruiseRatio > 0 ? a * (1 - s.MinimumCruiseRatio) : double.PositiveInfinity;
    }

    private enum ActKind : byte
    {
        Move,
        Restart,
        Heater,
        LayerMark,
        Line,
    }

    private struct Act
    {
        public ActKind Kind;
        public int K;
        public int First;
        public int Count;
        public bool InTower;
        public bool InStart;
        public bool MovedFromLast;
        public int Layer;
        public int Head;
        public double Target;
    }

    /// <summary>开打区的行数：文件开头到第一个 <c>;LAYER_CHANGE</c> 之前；没有时为整份文件。</summary>
    internal static int StartRegionLength(IReadOnlyList<string> lines)
    {
        for (int i = 0; i < lines.Count; i++)
        {
            if (lines[i] == ";LAYER_CHANGE")
            {
                return i;
            }
        }

        return lines.Count;
    }

    /// <summary>开打区内 <c>BED_MESH_CALIBRATE … PROBE_COUNT=nx,ny</c> 的 nx·ny；没有时为 0。</summary>
    private static int ProbePoints(IReadOnlyList<string> lines, int startLines)
    {
        for (int i = 0; i < startLines; i++)
        {
            string l = lines[i].TrimStart();
            if (!l.StartsWith("BED_MESH_CALIBRATE", StringComparison.Ordinal))
            {
                continue;
            }

            int p = l.IndexOf("PROBE_COUNT=", StringComparison.Ordinal);
            if (p < 0)
            {
                continue;
            }

            string v = l[(p + "PROBE_COUNT=".Length)..].Split(' ', ';')[0];
            string[] xy = v.Split(',');
            if (xy.Length == 2 && int.TryParse(xy[0], NumberStyles.None, CultureInfo.InvariantCulture, out int nx)
                && int.TryParse(xy[1], NumberStyles.None, CultureInfo.InvariantCulture, out int ny))
            {
                return nx * ny;
            }
        }

        return 0;
    }

    /// <summary>
    /// 开打区内第一个 <c>BED_MESH_CALIBRATE</c> 之后的第一个 <c>M109</c> 的行号；没有时 null〔源码 Core RC1 TimeModel.cpp：
    /// 命令名按行首的词判，<c>M109</c> 有无参数都算〕。
    /// </summary>
    private static int? FirstHeatAfterMesh(IReadOnlyList<string> lines, int startLines)
    {
        bool mesh = false;
        for (int i = 0; i < startLines; i++)
        {
            string l = lines[i].TrimStart();
            int end = l.IndexOfAny([' ', '\t', ';']);
            string word = end < 0 ? l : l[..end];
            if (!mesh)
            {
                mesh = word == "BED_MESH_CALIBRATE";
            }
            else if (word == "M109")
            {
                return i;
            }
        }

        return null;
    }

    /// <summary>巡航上限：min(F·倍率, 最大速度, 使 Z 分量不超过 Z 最大速度的整段速度)。</summary>
    private static double Cap(double v, double length, double dz, double maxV, double maxZV)
    {
        double c = Math.Min(v, maxV);
        if (dz != 0 && length > 0)
        {
            c = Math.Min(c, maxZV * length / Math.Abs(dz));
        }

        return c;
    }

    /// <summary>换刀时长：基准 + 每 mm × 横移距离；换刀前 X 未知或换入头未知时取停靠座间距的最大值（保守）。</summary>
    private static double ToolchangeSeconds(GcodeScanner s)
    {
        double maxSpan = MachineDefaults.DockX[^1] - MachineDefaults.DockX[0];
        double traverse = maxSpan;
        if (s.StartAxisKnown.X && s.HeadOf(s.CurrentTool) is int h && h < MachineDefaults.DockX.Length)
        {
            traverse = Math.Abs(MachineDefaults.DockX[h] - s.Start.X);
        }

        return ToolchangeBaseS + (ToolchangePerMmS * traverse);
    }

    /// <summary>
    /// S7 换刀时长（TcoTable）：base[from][to] + per_mm[from][to] ×（|x − 换出头停靠座 X| + |Y_idle − y|），x、y 为换刀前位置；
    /// 换刀前 y 严格大于 Y_idle 时另加 <c>beyond_idle_s</c>〔源码 Core RC1 TimeModel.cpp〕。数值取表（没有表时为内置 v0）。
    /// 换出、换入头或换刀前 X / Y 未知时退回 <see cref="ToolchangeSeconds"/>。
    /// </summary>
    private static double TableToolchangeSeconds(GcodeScanner s, TcoTimeTable t)
    {
        if (s.HeadOf(s.ToolchangeFrom) is int from && s.HeadOf(s.CurrentTool) is int to && from != to && from < 4 && to < 4 && from >= 0 && to >= 0
            && s.StartAxisKnown.X && s.StartAxisKnown.Y)
        {
            (double b, double perMm) = t.Pairs[from, to];
            double time = b + (perMm * (Math.Abs(s.Start.X - t.DockX[from]) + Math.Abs(t.YIdle - s.Start.Y)));
            return s.Start.Y > t.YIdle ? time + t.BeyondIdle : time;
        }

        return ToolchangeSeconds(s);
    }

    /// <summary>S7 开打区时钟上的换刀时长：换出、换入头不同且位置已知时照 <see cref="TableToolchangeSeconds"/>，否则为 0〔源码 TimeModel.cpp：同头不计〕。</summary>
    private static double StartToolchangeSeconds(GcodeScanner s, TcoTimeTable t) =>
        s.HeadOf(s.ToolchangeFrom) is int from && s.HeadOf(s.CurrentTool) is int to && from != to && from >= 0 && to >= 0 && from < 4 && to < 4
            && s.StartAxisKnown.X && s.StartAxisKnown.Y ? TableToolchangeSeconds(s, t) : 0;

    /// <summary><c>M104</c>/<c>M109</c> 的目标头：带 <c>A0</c> 时 <c>T</c> 为物理头号，否则 <c>T</c>（缺省当前工具）为逻辑号经映射换算。</summary>
    private static (int Head, double Target)? TemperatureHead(GcodeScanner s, int headCount)
    {
        double? sValue = null, tValue = null, aValue = null;
        foreach (string a in s.Arguments)
        {
            if (a.Length < 2 || !EstimateFormat.TryParseNano(a.AsSpan(1), out Int128 n))
            {
                continue;
            }

            double v = EstimateFormat.ToDouble(n);
            switch (char.ToUpperInvariant(a[0]))
            {
                case 'S':
                    sValue = v;
                    break;
                case 'T':
                    tValue = v;
                    break;
                case 'A':
                    aValue = v;
                    break;
            }
        }

        if (sValue is not double target)
        {
            return null;
        }

        int? head = aValue == 0 && tValue is double p ? (int)p : s.HeadOf(tValue is double l ? (int)l : s.CurrentTool);
        return head is int h && h >= 0 && h < headCount ? (h, target) : null;   // 头未知（映射不可用、越界）：不推进状态机
    }

    /// <summary><c>M191</c> 的 <c>S</c> 大于 40（原版 <c>has_value('S')</c> 读浮点；没有 S 不等）。</summary>
    private static bool ChamberWaitApplies(IReadOnlyList<string> args)
    {
        foreach (string a in args)
        {
            if (a.Length >= 2 && char.ToUpperInvariant(a[0]) == 'S' && EstimateFormat.TryParseNano(a.AsSpan(1), out Int128 n))
            {
                return EstimateFormat.ToDouble(n) > 40;
            }
        }

        return false;
    }

    private static double Dwell(IReadOnlyList<string> args)
    {
        foreach (string a in args)
        {
            if (a.Length >= 2 && EstimateFormat.TryParseNano(a.AsSpan(1), out Int128 n))
            {
                double v = EstimateFormat.ToDouble(n);
                switch (char.ToUpperInvariant(a[0]))
                {
                    case 'P':
                        return v / 1000;
                    case 'S':
                        return v;
                }
            }
        }

        return 0;
    }

    /// <summary>料架预挤出：固定时长 + L ÷ 6 mm/s；L 为 <c>LENGTH</c>，未给时取首次长度；不带 <c>FORCE=1</c> 的同一头第二次及以后计 0。S7 时固定时长按头、速度与首次长度取表；表的
    /// <c>first_use_runs</c> 为 false 时不带 <c>FORCE=1</c> 的一律计 0。</summary>
    /// <summary>行带 <c>FORCE=1</c>（本库写的 S6 料架起挤；标杆口径的例外）。</summary>
    private static bool HasForce(IReadOnlyList<string> args)
    {
        foreach (string a in args)
        {
            if (a.Length > 6 && a.StartsWith("FORCE=", StringComparison.OrdinalIgnoreCase) && EstimateFormat.TryParseNano(a.AsSpan(6), out Int128 n))
            {
                return EstimateFormat.ToDouble(n) == 1;
            }
        }

        return false;
    }

    private static double PreextrudeSeconds(GcodeScanner s, HashSet<int> done, TcoTimeTable? table)
    {
        double? length = null;
        bool force = false;
        int tool = s.CurrentTool;
        foreach (string a in s.Arguments)
        {
            int eq = a.IndexOf('=', StringComparison.Ordinal);
            if (eq <= 0 || !EstimateFormat.TryParseNano(a.AsSpan(eq + 1), out Int128 n))
            {
                continue;
            }

            double v = EstimateFormat.ToDouble(n);
            switch (a[..eq])
            {
                case "LENGTH":
                    length = v;
                    break;
                case "FORCE":
                    force = v == 1;
                    break;
                case "INDEX":
                    tool = (int)v;
                    break;
            }
        }

        int key = s.HeadOf(tool) ?? (-1 - tool);
        if (!force && table is { PreextrudeFirstRuns: false })
        {
            return 0;
        }

        if (!force && !done.Add(key))
        {
            return 0;
        }

        if (table is null)
        {
            return PreextrudeFixedS + ((length ?? PreextrudeFirstLengthMm) / PreextrudeRateMmPerS);
        }

        double fixedS = key >= 0 && key < table.PreextrudeFixed.Length ? table.PreextrudeFixed[key] : PreextrudeFixedS;
        // 速率 ≤ 0（S7 表收下这类表）：原版此处得 ∞ / 负值，再进 M73 与时长取整是未定义行为；不照抄，长度一项按 1 小时封顶，同加热排队放弃口径〔Core TimeModel.cpp〕。
        double run = (length ?? table.PreextrudeFirstLength) / table.PreextrudeSpeed;
        return fixedS + (double.IsFinite(run) && run >= 0 ? run : 3600.0);
    }

    private static void CountUnknown(string cmd, SortedDictionary<string, int> unknown)
    {
        if (IsStandard(cmd) ? !KnownStandard.Contains(cmd) && cmd[0] != 'T' && !GcodeScanner.IsNonMoving(cmd)
                            : !GcodeScanner.IsNonMoving(cmd) && cmd is not (Preextrude or "SET_VELOCITY_LIMIT" or "SET_PRESSURE_ADVANCE"))
        {
            Count(unknown, cmd);
        }
    }

    private static void Count(SortedDictionary<string, int> d, string key) => d[key] = d.TryGetValue(key, out int n) ? n + 1 : 1;

    private static bool IsStandard(string cmd) => cmd.Length >= 2 && char.IsAsciiLetter(cmd[0]) && char.IsAsciiDigit(cmd[1]);
}
