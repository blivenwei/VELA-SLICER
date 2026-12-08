using System;
using System.Collections.Generic;
using System.Globalization;
using SlicerNet.Core.Macro;

namespace SlicerNet.Core.Estimate;

/// <summary>一行 G-code 经扫描器解读后的种类。</summary>
internal enum ScanKind : byte
{
    /// <summary>不生成预览记录、不计时的行：注释、标记、空行、只改变状态的命令。</summary>
    Other,

    /// <summary>G0/G1，X/Y/Z/E 中至少一个值改变。</summary>
    Move,

    /// <summary>G2/G3，按 <see cref="ScannerOptions.ArcResolutionMm"/> 分段，段数见 <see cref="GcodeScanner.ArcSegments"/>。</summary>
    Arc,

    /// <summary><c>T{n}</c>，n 与当前工具不同（第一个 <c>T</c> 与同号 <c>T</c> 不算）。</summary>
    Toolchange,
}

/// <summary>扫描器的固定输入。</summary>
/// <param name="FilamentCount">配置耗材数。</param>
/// <param name="HeadCount">机器头数。</param>
/// <param name="HeadOfFilament">逻辑耗材 → 物理头（从 0 起）；null 表示映射不可用。</param>
/// <param name="InitialTool">第一个 <c>T</c> 之前的当前工具。</param>
/// <param name="FirstLayerHeight">首层的 <c>;HEIGHT:</c>（开打区没有时取它）；没有时为 0。</param>
/// <param name="FirstLayerZ">首层的 <c>;Z:</c>（开打区取它）；没有时为 0。</param>
/// <param name="ArcResolutionMm">圆弧分段长度：我方模型为 <see cref="MachineDefaults.ArcResolutionMm"/>，S7 为表的 <c>arc_resolution_mm</c>。</param>
/// <param name="Table">S7 的表参数（加速度、拐角速度、最小巡航比、换刀后头停的位置）；null 为内置值。</param>
internal sealed record ScannerOptions(int FilamentCount, int HeadCount, IReadOnlyList<int>? HeadOfFilament, int InitialTool, double FirstLayerHeight, double FirstLayerZ,
    double ArcResolutionMm = MachineDefaults.ArcResolutionMm, TcoTimeTable? Table = null);

/// <summary>
/// 共享 G-code 文本扫描器（P9 计时与 P10 预览共用，保证对同一行的解读一致）。逐行调用 <see cref="Step"/>，之后读取本行的事件属性与模态状态；只做解读，不计时、不累计耗材。
/// 坐标按输出文本的十进制值精确解析（10⁻⁹ mm 整数，判断"值是否改变"），同时保存正确舍入的 binary64。
/// 位置：文件开头 X/Y/Z 未知；不在不移动清单也不在命令表中的命令（含全部宏、<c>G28</c>）之后未知，未知的轴保留最后已知的值；
/// 换刀之后 X、Y 置为换入头停靠座列与 Y 250、Z 不变，换入头物理号未知时 X 未知。E 的口径同耗材账本（<see cref="LedgerScanner"/>）。
/// </summary>
internal sealed class GcodeScanner
{
    private const string LayerChange = ";LAYER_CHANGE";
    private const string TowerStart = "; WIPE_TOWER_START";
    private const string TowerEnd = "; WIPE_TOWER_END";

    private static readonly HashSet<string> NonMovingStandard = new(StringComparer.Ordinal);
    private static readonly HashSet<string> NonMovingExtended = new(StringComparer.Ordinal);

    private readonly ScannerOptions _o;
    private readonly Axis[] _pos = [default, default, default];
    private readonly double[] _targetTemp;       // 按逻辑号（映射不可用时的退路）
    private readonly double[] _headTemp;         // 按物理头
    private readonly double[] _pressureAdvance;
    private readonly Dictionary<string, int> _objects = new(StringComparer.Ordinal);
    private readonly List<(double X, double Y, double Z)> _arc = [];
    private bool _relativeXyz, _absoluteE;
    private Int128 _eCoord;
    private double? _feedMmMin;
    private double _speedFactor = 1, _speedBackup = 1;
    private int? _lastT;

    static GcodeScanner()
    {
        foreach (string command in CommandScan.LoadNonMoving())
        {
            if (TryStandard(command, out string key))
            {
                NonMovingStandard.Add(key);
            }
            else
            {
                NonMovingExtended.Add(command);
            }
        }
    }

    public GcodeScanner(ScannerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _o = options;
        _targetTemp = new double[Math.Max(options.FilamentCount, 1)];
        _headTemp = new double[Math.Max(options.HeadCount, 1)];
        _pressureAdvance = new double[_targetTemp.Length];
        CurrentTool = options.InitialTool;
        Height = options.FirstLayerHeight;
        LayerZ = options.FirstLayerZ;
        if (options.Table is { } t)
        {
            Accel = t.MaxAccel;
            SquareCornerVelocity = t.SquareCornerVelocity;
            MinimumCruiseRatio = t.MinimumCruiseRatio;
        }
    }

    // ---- 本行的事件 ----

    public ScanKind Kind { get; private set; }

    /// <summary>本行的起点（上一行之后的位置；未知的轴为最后已知值）。</summary>
    public (double X, double Y, double Z) Start { get; private set; }

    /// <summary>本行之后的位置。</summary>
    public (double X, double Y, double Z) End { get; private set; }

    /// <summary>本行之前 X、Y、Z 都已知（起点可信）。</summary>
    public bool StartKnown { get; private set; }

    /// <summary>本行之前各轴是否已知（计时用：未知轴的位移按 0 计）。</summary>
    public (bool X, bool Y, bool Z) StartAxisKnown { get; private set; }

    /// <summary>本行的命令词：标准命令为规范键（大写字母 + 去前导零的数字，如 <c>G1</c>、<c>M109</c>、<c>T1</c>），扩展命令为原文；没有命令时为空串。</summary>
    public string Command { get; private set; } = string.Empty;

    /// <summary>本行命令的参数（按空格切分，不含命令词本身）。</summary>
    public IReadOnlyList<string> Arguments { get; private set; } = [];

    /// <summary>本行的 E 增量（10⁻⁹ mm，有符号）；没有 E 时为 0。</summary>
    public Int128 DeltaENano { get; private set; }

    /// <summary>本行使位置变为未知（不在不移动清单中的命令、<c>G28</c>、宏）。<c>T</c> 不算。</summary>
    public bool LostPosition { get; private set; }

    /// <summary>X、Y、Z 中至少一个值改变（移动类型按此与 ΔE 判定）。</summary>
    public bool XyzChanged { get; private set; }

    /// <summary>X、Y、Z 中至少一个与上次写出的值不同（不论该轴是否已知；<c>G28</c> 与宏不改上次的值，换刀为停靠位置）：S7 开打区时钟判断原版是否有此移动。</summary>
    public bool XyzMovedFromLast { get; private set; }

    /// <summary>G2/G3 各段的终点（最后一段即本行终点）；其他行为空。</summary>
    public IReadOnlyList<(double X, double Y, double Z)> ArcSegments => _arc;

    /// <summary>换刀行的换出工具（<see cref="ScanKind.Toolchange"/> 时有效）。</summary>
    public int ToolchangeFrom { get; private set; }

    // ---- 模态状态（本行之后） ----

    public int CurrentTool { get; private set; }

    /// <summary>当前工具的物理头；映射不可用或越界时为 null。</summary>
    public int? CurrentHead => HeadOf(CurrentTool);

    /// <summary>指令速度 mm/s：生效 F ÷ 60 × 速度倍率；文件中尚未出现 F 时为 0。</summary>
    public double CommandedSpeed => _feedMmMin is double f ? f / 60 * _speedFactor : 0;

    public double Accel { get; private set; } = MachineDefaults.MaxAccel;

    public double SquareCornerVelocity { get; private set; } = MachineDefaults.SquareCornerVelocity;

    /// <summary>文件中给过 <c>SET_VELOCITY_LIMIT SQUARE_CORNER_VELOCITY=</c>。</summary>
    public bool SquareCornerVelocitySet { get; private set; }

    /// <summary>当前 <c>minimum_cruise_ratio</c>（<c>SET_VELOCITY_LIMIT MINIMUM_CRUISE_RATIO=</c>）。</summary>
    public double MinimumCruiseRatio { get; private set; } = MachineDefaults.MinimumCruiseRatio;

    /// <summary>文件中给过 <c>SET_VELOCITY_LIMIT ACCEL_TO_DECEL=</c> 时的当前值；否则为 null。</summary>
    public double? AccelToDecel { get; private set; }

    /// <summary>部件风扇百分比（<c>M106 S</c> 不带 <c>P</c>；<c>M107</c> 为 0）。</summary>
    public double FanPercent { get; private set; }

    /// <summary>当前工具的喷嘴目标温度：映射可用时取其物理头的值，否则取按逻辑号记录的值。</summary>
    public double CurrentToolTargetTemp => CurrentHead is int h ? _headTemp[h] : Tool(CurrentTool) is int t ? _targetTemp[t] : 0;

    public double CurrentToolPressureAdvance => Tool(CurrentTool) is int t ? _pressureAdvance[t] : 0;

    /// <summary>最近一个 <c>;TYPE:</c> 的原文；第一个之前为 null。</summary>
    public string? Role { get; private set; }

    /// <summary>第几个 <c>;LAYER_CHANGE</c> 之后（开打区为 0）。</summary>
    public int LayerChanges { get; private set; }

    public double Height { get; private set; }

    public double LayerZ { get; private set; }

    public bool InTower { get; private set; }

    /// <summary>当前对象在 <c>EXCLUDE_OBJECT_DEFINE</c> 中的序号；不在对象片段内为 −1。</summary>
    public int ObjectIndex { get; private set; } = -1;

    /// <summary>该命令词是否在不移动清单中（规范键或扩展命令原文）。</summary>
    public static bool IsNonMoving(string command) => NonMovingStandard.Contains(command) || NonMovingExtended.Contains(command);

    public int? HeadOf(int filament) =>
        _o.HeadOfFilament is { } map && filament >= 0 && filament < map.Count && map[filament] >= 0 && map[filament] < _o.HeadCount ? map[filament] : null;

    /// <summary>解读一行（不含 LF）。</summary>
    public ScanKind Step(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        Kind = ScanKind.Other;
        DeltaENano = 0;
        XyzChanged = false;
        XyzMovedFromLast = false;
        LostPosition = false;
        _arc.Clear();
        Start = End = Current();
        StartKnown = AllKnown();
        StartAxisKnown = (_pos[0].Known, _pos[1].Known, _pos[2].Known);
        Command = string.Empty;
        Arguments = [];

        if (line.Length > 0 && line[0] == ';')
        {
            Comment(line);
            return Kind;
        }

        int semi = line.IndexOf(';', StringComparison.Ordinal);
        string code = semi >= 0 ? line[..semi] : line;
        string[] parts = code.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return Kind;
        }

        string word = parts[0];
        Arguments = parts[1..];
        if (TryStandard(word, out string key))
        {
            Command = key;
            Standard(key, parts);
        }
        else
        {
            Command = word;
            Extended(word, parts);
        }

        End = Current();
        return Kind;
    }

    private void Comment(string line)
    {
        switch (line)
        {
            case LayerChange:
                LayerChanges++;
                return;
            case TowerStart:
                InTower = true;
                return;
            case TowerEnd:
                InTower = false;
                return;
        }

        if (line.StartsWith(";TYPE:", StringComparison.Ordinal))
        {
            Role = line[6..];
        }
        else if (line.StartsWith(";HEIGHT:", StringComparison.Ordinal) && TryDouble(line.AsSpan(8), out double h))
        {
            Height = h;
        }
        else if (line.StartsWith(";Z:", StringComparison.Ordinal) && TryDouble(line.AsSpan(3), out double z))
        {
            LayerZ = z;
        }
    }

    private void Standard(string key, string[] parts)
    {
        switch (key)
        {
            case "G0":
            case "G1":
                Linear(parts);
                return;
            case "G2":
            case "G3":
                Arc(parts, clockwise: key == "G2");
                return;
            case "G90":
                _relativeXyz = false;
                return;
            case "G91":
                _relativeXyz = true;
                return;
            case "M82":
                _absoluteE = true;
                return;
            case "M83":
                _absoluteE = false;
                return;
            case "G21":
            case "G17": // 只选 XY 圆弧平面（固件 gcode_arcs.py），不改位置
            case "M200":
            case "G10":
            case "G11":
                return;
            case "G92":
                SetPosition(parts);
                return;
            case "M104":
            case "M109":
                Temperature(parts);
                return;
            case "M106":
                if (Param(parts, 'P') is null && Param(parts, 'S') is double s)
                {
                    FanPercent = s / 255 * 100;
                }

                return;
            case "M107":
                if (Param(parts, 'P') is null)
                {
                    FanPercent = 0;
                }

                return;
            case "M204":
                if (Param(parts, 'S') is double a)
                {
                    Accel = a;
                }

                return;
            case "M220":
                SpeedFactor(parts);
                return;
        }

        if (key[0] == 'T')
        {
            ToolSelect(int.Parse(key.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture));
            return;
        }

        if (!NonMovingStandard.Contains(key))
        {
            LosePosition();
        }
    }

    private void Extended(string word, string[] parts)
    {
        switch (word)
        {
            case "SET_VELOCITY_LIMIT":
                if (Named(parts, "ACCEL") is double a)
                {
                    Accel = a;
                }

                if (Named(parts, "SQUARE_CORNER_VELOCITY") is double v)
                {
                    SquareCornerVelocity = v;
                    SquareCornerVelocitySet = true;
                }

                if (Named(parts, "MINIMUM_CRUISE_RATIO") is double r)
                {
                    MinimumCruiseRatio = r;
                }

                if (Named(parts, "ACCEL_TO_DECEL") is double atd)
                {
                    AccelToDecel = atd;
                }

                return;
            case "SET_PRESSURE_ADVANCE":
                if (Named(parts, "ADVANCE") is double pa && Tool(CurrentTool) is int t)
                {
                    _pressureAdvance[t] = pa;
                }

                return; // 不移动清单成员：位置照旧
            case "EXCLUDE_OBJECT_DEFINE":
                if (NamedText(parts, "NAME") is string def && !_objects.ContainsKey(def))
                {
                    _objects[def] = _objects.Count;
                }

                return;
            case "EXCLUDE_OBJECT_START":
                ObjectIndex = NamedText(parts, "NAME") is string n && _objects.TryGetValue(n, out int i) ? i : -1;
                return;
            case "EXCLUDE_OBJECT_END":
                ObjectIndex = -1;
                return;
        }

        if (!NonMovingExtended.Contains(word))
        {
            LosePosition();
        }
    }

    private void Linear(string[] parts)
    {
        bool changed = ApplyAxes(parts, out _);
        bool eChanged = ApplyE(parts);
        if (changed || eChanged)
        {
            Kind = ScanKind.Move;
        }
    }

    private void Arc(string[] parts, bool clockwise)
    {
        (double X, double Y, double Z) s = Current();
        bool changed = ApplyAxes(parts, out bool _);
        bool eChanged = ApplyE(parts);
        (double X, double Y, double Z) e = Current();
        double? i = Param(parts, 'I'), j = Param(parts, 'J'), r = Param(parts, 'R');
        bool fullCircle = (i is not null || j is not null) && (i ?? 0, j ?? 0) != (0, 0);   // I/J 形式：终点等于起点时为整圆
        if (!changed && !eChanged && !fullCircle)
        {
            return;
        }

        Kind = ScanKind.Arc;
        if (ArcCenter(s, e, i, j, r, clockwise) is not (double cx, double cy, double sweep, double radius) || radius <= 0)
        {
            _arc.Add(e);  // 作废的圆弧几何：按一段直线（短于一段按直线计）
            return;
        }

        double length = Math.Abs(sweep) * radius;
        double step = _o.ArcResolutionMm;
        int n = length <= step ? 1 : (int)Math.Ceiling(length / step);
        double a0 = Math.Atan2(s.Y - cy, s.X - cx);
        for (int k = 1; k < n; k++)
        {
            double f = (double)k / n, a = a0 + (sweep * f);
            _arc.Add((cx + (radius * Math.Cos(a)), cy + (radius * Math.Sin(a)), s.Z + ((e.Z - s.Z) * f)));
        }

        _arc.Add(e);
    }

    private static (double Cx, double Cy, double Sweep, double Radius)? ArcCenter(
        (double X, double Y, double Z) s, (double X, double Y, double Z) e, double? i, double? j, double? r, bool clockwise)
    {
        double cx, cy;
        if (i is not null || j is not null)
        {
            cx = s.X + (i ?? 0);
            cy = s.Y + (j ?? 0);
        }
        else if (r is double rr && rr != 0)
        {
            double dx = e.X - s.X, dy = e.Y - s.Y, d = Math.Sqrt((dx * dx) + (dy * dy));
            if (d == 0 || d > 2 * Math.Abs(rr))
            {
                return null;
            }

            double h = Math.Sqrt((rr * rr) - (d * d / 4)), mx = (s.X + e.X) / 2, my = (s.Y + e.Y) / 2;
            double sign = (clockwise ? 1 : -1) * (rr > 0 ? 1 : -1);
            cx = mx + (sign * h * dy / d);
            cy = my - (sign * h * dx / d);
        }
        else
        {
            return null;
        }

        double radius = Math.Sqrt(((s.X - cx) * (s.X - cx)) + ((s.Y - cy) * (s.Y - cy)));
        double a0 = Math.Atan2(s.Y - cy, s.X - cx), a1 = Math.Atan2(e.Y - cy, e.X - cx);
        double sweep = a1 - a0;
        if (clockwise)
        {
            if (sweep >= 0)
            {
                sweep -= 2 * Math.PI;
            }
        }
        else if (sweep <= 0)
        {
            sweep += 2 * Math.PI;
        }

        return (cx, cy, sweep, radius);
    }

    /// <summary>应用 X/Y/Z；返回是否有轴的值改变（未知轴给出即算改变）。</summary>
    private bool ApplyAxes(string[] parts, out bool any)
    {
        bool changed = false;
        any = false;
        for (int a = 0; a < 3; a++)
        {
            if (Word(parts, "XYZ"[a]) is not (Int128 nano, string text))
            {
                continue;
            }

            any = true;
            ref Axis ax = ref _pos[a];
            Int128 target = _relativeXyz ? ax.Nano + nano : nano;
            if (!ax.Known || target != ax.Nano)
            {
                changed = true;
            }

            if (target != ax.Nano)
            {
                XyzMovedFromLast = true;
            }

            ax.Nano = target;
            ax.Value = _relativeXyz ? EstimateFormat.ToDouble(target) : ParseExact(text);
            ax.Known = ax.Known || !_relativeXyz;
        }

        XyzChanged = changed;
        if (Param(parts, 'F') is double f && f > 0)
        {
            _feedMmMin = f;
        }

        return changed;
    }

    private bool ApplyE(string[] parts)
    {
        if (Word(parts, 'E') is not (Int128 e, _))
        {
            return false;
        }

        DeltaENano = _absoluteE ? e - _eCoord : e;
        _eCoord = _absoluteE ? e : _eCoord + e;
        return DeltaENano != 0;
    }

    private void SetPosition(string[] parts)
    {
        bool any = false;
        for (int a = 0; a < 3; a++)
        {
            if (Word(parts, "XYZ"[a]) is (Int128 nano, string text))
            {
                _pos[a] = new Axis { Nano = nano, Value = ParseExact(text), Known = true };
                any = true;
            }
        }

        if (Word(parts, 'E') is (Int128 e, _))
        {
            _eCoord = e;
            any = true;
        }

        if (!any)
        {
            for (int a = 0; a < 3; a++)
            {
                _pos[a] = new Axis { Known = true };
            }

            _eCoord = 0;
        }
    }

    private void Temperature(string[] parts)
    {
        if (Param(parts, 'S') is not double s)
        {
            return;
        }

        // T 缺省为逻辑号；带 A0 时 T 为物理头号（原版只在开打 / 结束模板中写 M104 S0 T{n} A0）。
        bool physical = Param(parts, 'A') is double a && a == 0;
        int n = Param(parts, 'T') is double t ? (int)t : CurrentTool;
        if (physical && Param(parts, 'T') is not null)
        {
            if (n >= 0 && n < _headTemp.Length)
            {
                _headTemp[n] = s;
            }

            return;
        }

        if (Tool(n) is int i)
        {
            _targetTemp[i] = s;
        }

        if (HeadOf(n) is int h)
        {
            _headTemp[h] = s;
        }
    }

    private void SpeedFactor(string[] parts)
    {
        if (Param(parts, 'S') is double s)
        {
            _speedFactor = s / 100;
        }
        else if (HasFlag(parts, 'B'))
        {
            _speedBackup = _speedFactor;
        }
        else if (HasFlag(parts, 'R'))
        {
            _speedFactor = _speedBackup;
        }
    }

    private void ToolSelect(int t)
    {
        if (_lastT is int prev && prev != t)
        {
            Kind = ScanKind.Toolchange;
            ToolchangeFrom = prev;
            if (_o.Table is { } table)
            {
                // S7 表：头停在换入头停靠座 X ± grab_end_offset、Y = y_idle〔源码 TimeModel.cpp〕。
                _pos[0] = HeadOf(t) is int th && table.StopX(th) is (double x, Int128 xn) ? new Axis { Nano = xn, Value = x, Known = true } : _pos[0] with { Known = false };
                _pos[1] = EstimateFormat.TryParseNano(table.YIdleText, out Int128 yn) ? new Axis { Nano = yn, Value = table.YIdle, Known = true } : _pos[1] with { Known = false };
            }
            else
            {
                if (HeadOf(t) is int h && h < MachineDefaults.DockX.Length)
                {
                    _pos[0] = new Axis { Nano = Nano(MachineDefaults.DockXText[h]), Value = MachineDefaults.DockX[h], Known = true };
                }
                else
                {
                    _pos[0].Known = false;
                }

                _pos[1] = new Axis { Nano = Nano(MachineDefaults.ToolchangeParkYText), Value = MachineDefaults.ToolchangeParkY, Known = true };
            }
        }

        _lastT = t;
        CurrentTool = t;
    }

    private void LosePosition()
    {
        LostPosition = true;
        for (int a = 0; a < 3; a++)
        {
            _pos[a].Known = false;
        }
    }

    private (double X, double Y, double Z) Current() => (_pos[0].Value, _pos[1].Value, _pos[2].Value);

    private bool AllKnown() => _pos[0].Known && _pos[1].Known && _pos[2].Known;

    private int? Tool(int t) => t >= 0 && t < _targetTemp.Length ? t : null;

    private static Int128 Nano(string text) => EstimateFormat.TryParseNano(text, out Int128 v) ? v : throw new InvalidOperationException("dock coordinate");

    private static double ParseExact(string text) =>
        TryDouble(text.AsSpan(), out double d) ? d : throw new InvalidOperationException("coordinate text " + text);

    /// <summary>十进制定点文本（含 <c>.4</c>、<c>-.8</c> 等省略整数 0 的写法）→ 正确舍入的 binary64：先精确解析为 10⁻⁹ 单位，再经精确文本转换。</summary>
    private static bool TryDouble(ReadOnlySpan<char> s, out double d)
    {
        if (EstimateFormat.TryParseNano(s.Trim(), out Int128 nano))
        {
            d = EstimateFormat.ToDouble(nano);
            return true;
        }

        d = 0;
        return false;
    }

    private static (Int128 Nano, string Text)? Word(string[] parts, char letter)
    {
        for (int i = 1; i < parts.Length; i++)
        {
            string p = parts[i];
            if (p.Length >= 2 && char.ToUpperInvariant(p[0]) == letter && EstimateFormat.TryParseNano(p.AsSpan(1), out Int128 v))
            {
                return (v, p[1..]);
            }
        }

        return null;
    }

    private static double? Param(string[] parts, char letter) =>
        Word(parts, letter) is (_, string text) && TryDouble(text.AsSpan(), out double d) ? d : null;

    private static bool HasFlag(string[] parts, char letter)
    {
        for (int i = 1; i < parts.Length; i++)
        {
            if (parts[i].Length >= 1 && char.ToUpperInvariant(parts[i][0]) == letter)
            {
                return true;
            }
        }

        return false;
    }

    private static string? NamedText(string[] parts, string name)
    {
        for (int i = 1; i < parts.Length; i++)
        {
            string p = parts[i];
            if (p.Length > name.Length && p[name.Length] == '=' && p.StartsWith(name, StringComparison.Ordinal))
            {
                return p[(name.Length + 1)..];
            }
        }

        return null;
    }

    private static double? Named(string[] parts, string name) =>
        NamedText(parts, name) is string t && TryDouble(t.AsSpan(), out double d) ? d : null;

    /// <summary>标准命令 <c>[A-Za-z][0-9]+</c>：键为大写字母 + 去前导零的数字。</summary>
    private static bool TryStandard(string word, out string key)
    {
        key = string.Empty;
        if (word.Length < 2 || !char.IsAsciiLetter(word[0]))
        {
            return false;
        }

        for (int i = 1; i < word.Length; i++)
        {
            if (!char.IsAsciiDigit(word[i]))
            {
                return false;
            }
        }

        string digits = word[1..].TrimStart('0');
        key = char.ToUpperInvariant(word[0]) + (digits.Length == 0 ? "0" : digits);
        return true;
    }

    private struct Axis
    {
        public Int128 Nano;
        public double Value;
        public bool Known;
    }
}
