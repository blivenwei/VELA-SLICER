using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using SlicerNet.Core.Model;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.GCode;

/// <summary>
/// 压力均衡（挤出速率平滑，<c>max_volumetric_extrusion_rate_slope</c> &gt; 0），照原版移植〔照 Lix PressureEqualizer.cpp、GCode.cpp〕：写出器写完全部层之后、风扇重排之前，逐输出层读写出流，
/// 按原版的逐行模型求每条挤出行的起止体积流量，把流量变化限制在斜率之内，改动的行按段长拆成多段、各段前写速度行。原版缓冲一层：处理第 L 层时连同仍未输出的第 L − 1 层一起重算，再输出第 L − 1 层。
/// 可调行取写出器登记的挤出块（<see cref="GcStream.ExtrusionBlocks"/>），块外的行沿用最近块的角色；原版标记行在压力均衡中被删去，这里不写。
/// 写回不改行下标：拆分的行宿主文本为第一段，其余各段与其间的速度行挂到附属行（<see cref="GcStreamLine.SplitAfter"/> 记末段）；文本按原版其后的冷却缓冲定稿，速度行与当前速度（整数部分）相同则不写。
/// 开冷却上下文时（<see cref="CoolingContext"/>）每层输出之前按改写后的行计时、降速，把可降速块的速度压到封顶。
/// 与原版的差别：G2 / G3 更新位置（原版不更新，后一行按旧位置插值会离开路径）；拆分段只在原行带 Z 时写 Z；各段 E 按累计取整分配，总量与原行相同；不写零长度的段；G91 等使位置不明之后到下一次绝对定位之前的行不改。
/// </summary>
internal sealed partial class PressureEqualizer
{
    private const int MaxLookBack = 128;
    private const double MaxIgnoredGap = 3;
    private const int NonTrivialRateDelta = 10;

    // 原版 ExtrusionRole 编号〔照 Lix ExtrusionEntity.hpp〕
    private const int RoleCount = 20;
    private const int RoleExternalPerimeter = 2;
    private const int RoleOverhangPerimeter = 3;
    private const int RoleIroning = 8;
    private const int RoleBridgeInfill = 9;

    private readonly float[] _slopePositive = new float[RoleCount];
    private readonly float[] _slopeNegative = new float[RoleCount];
    private readonly float _maxSegmentLength;
    private readonly bool _externalOnly;
    private readonly float[] _crossSections;

    private readonly float[] _pos = new float[5];
    private readonly long?[] _exact = new long?[3];
    private bool _relative;
    private int _extruder;
    private int _role;
    private readonly List<PeLine> _lines = [];

    public PressureEqualizer(double slope, double segmentLength, bool externalOnly, IReadOnlyList<FilamentSettings> filaments, CoolingContext? cooling = null)
    {
        ArgumentNullException.ThrowIfNull(filaments);
        _cooling = cooling;
        float s = (float)slope * 60f * 60f;
        for (int r = 0; r < RoleCount; r++)
        {
            _slopePositive[r] = r == RoleIroning ? 0 : s; // 熨烫前后不调
            _slopeNegative[r] = r == RoleIroning ? 0 : s;
        }

        _maxSegmentLength = (float)segmentLength;
        _externalOnly = externalOnly;
        _crossSections = new float[Math.Max(1, filaments.Count)];
        for (int f = 0; f < filaments.Count; f++)
        {
            double d = filaments[f].DiameterNm / 1e6;
            _crossSections[f] = (float)(0.25f * Math.PI * d * d);
        }
    }

    internal static byte OriginalRole(ExtrusionRole role) => role switch
    {
        ExtrusionRole.InnerWall => 1,
        ExtrusionRole.OuterWall => RoleExternalPerimeter,
        ExtrusionRole.OverhangWall => RoleOverhangPerimeter,
        ExtrusionRole.SparseInfill => 4,
        ExtrusionRole.InternalSolidInfill => 5,
        ExtrusionRole.TopSurface => 6,
        ExtrusionRole.BottomSurface => 7,
        ExtrusionRole.Ironing => RoleIroning,
        ExtrusionRole.Bridge => RoleBridgeInfill,
        ExtrusionRole.InternalBridge => 10,
        ExtrusionRole.GapInfill => 11,
        ExtrusionRole.Skirt => 12,
        ExtrusionRole.Brim => 13,
        ExtrusionRole.Support => 14,
        ExtrusionRole.SupportInterface => 15,
        ExtrusionRole.SupportTransition => 16,
        ExtrusionRole.PrimeTower => 17,
        _ => 18, // erCustom
    };

    /// <summary>对整条指令流处理（写出器调用）。</summary>
    public void Apply(GcStream stream)
    {
        GcStream.LineList lines = stream.Lines;
        List<ExtrusionBlock> blocks = stream.ExtrusionBlocks ?? [];
        _streamLines = lines;
        _blocks = blocks;
        var output = new Emitter(lines);
        int pendingLayer = -1;
        int b = 0;
        int blockEnd = -1;
        bool pendingBlockStart = false;
        int i = 0;
        while (i < lines.Count)
        {
            if (lines[i].Section != StreamSection.Layers)
            {
                if (lines[i].Section is StreamSection.StartTemplate or StreamSection.Prologue)
                {
                    // 层之前的开打区只读状态（初始 T、定位），不输出也不改（原版压力均衡从首层起读、头号与位置从 0 起；这里接上实际状态）。
                    if (!lines[i].Dropped)
                    {
                        Parse(lines[i].Text.ToArray(), i, -1, false, false);
                    }

                    foreach (byte[] a in lines[i].After)
                    {
                        Parse(a, i, 0, false, false);
                    }
                }

                i++;
                continue;
            }

            int layer = lines[i].OutputLayer;
            int nextLayerFirst = _lines.Count;
            for (; i < lines.Count && lines[i].Section == StreamSection.Layers && lines[i].OutputLayer == layer; i++)
            {
                while (b < blocks.Count && blocks[b].Start <= i)
                {
                    _role = blocks[b].Role; // 原版 ;_EXTRUSION_ROLE 只在角色变化时写，块外沿用
                    blockEnd = blocks[b].End;
                    pendingBlockStart = true;
                    b++;
                }

                GcStreamLine l = lines[i];
                bool inBlock = i < blockEnd;
                if (!l.Dropped)
                {
                    PeLine p = Parse(l.Text.ToArray(), i, -1, inBlock, l.Origin == LineOrigin.Engine);
                    p.Block = inBlock ? b - 1 : -1;
                    if (pendingBlockStart && inBlock && (p.Command is 0 or 1 or 2 or 3))
                    {
                        p.BlockStart = true;
                        pendingBlockStart = false;
                    }

                    _lines.Add(p);
                }

                for (int k = 0; k < l.After.Count; k++)
                {
                    _lines.Add(Parse(l.After[k], i, k, false, l.Origin == LineOrigin.Engine));
                }
            }

            Equalize();
            OutputBatch(nextLayerFirst, output, pendingLayer);
            _lines.RemoveRange(0, nextLayerFirst);
            pendingLayer = layer;
        }

        OutputBatch(_lines.Count, output, pendingLayer);
        _lines.Clear();
        output.WriteBack();
    }

    private void OutputBatch(int count, Emitter output, int outputLayer)
    {
        for (int j = 0; j < count; j++)
        {
            PeLine p = _lines[j];
            if (p.Modified)
            {
                p.Pushes = Pushes(p);
                p.SingleF = p.Pushes is null ? Quantize(p.Feedrate * CorrectionAverage(p)) : 0f;
            }
        }

        if (_cooling is not null && count > 0)
        {
            CoolLayer(count, outputLayer);
        }
        for (int j = 0; j < count; j++)
        {
            Output(_lines[j], output);
        }
    }

    // ---- 逐行模型（原版 process_line） ----

    private enum LineType : byte
    {
        Other,
        Noop,
        Retract,
        Unretract,
        ToolChange,
        Move,
        Extrude,
    }

    private sealed class PeLine
    {
        public int Host;
        public int After;
        public byte[] Raw = [];
        public string Comment = string.Empty;
        public int Command = -1;          // G 命令号；非 G 行为 −1
        public LineType Type;
        public readonly float[] Start = new float[5];
        public readonly float[] End = new float[5];
        public readonly bool[] Provided = new bool[5];
        public float Rate;
        public float RateStart;
        public float RateEnd;
        public float SlopePositive;
        public float SlopeNegative;
        public int Role;
        public bool Adjustable;
        public bool Modified;
        public bool InBlock;
        public bool BlockStart;
        public bool Engine;
        public int Block = -1;              // 所在挤出块（宿主文本；块外与附属行为 −1）
        public List<(float T, float F)>? Pushes;   // 改写行的各段（OutputBatch 求得；整行一段为 null）
        public float SingleF;              // 整行一段时的速度
        public CoolingFeed? CapF;               // 冷却封顶 F（mm/min）：可降速块内、所在耗材本层降速时；否则 null
        public bool HasF;
        public bool PureF;
        public int FInt;
        public string FText = string.Empty;
        public long X0, Y0, Z0, X1, Y1, Z1;   // 精确起止（nm，文本坐标）
        public bool Exact;
        public long EUnits;                  // 相对 E（10⁻⁵ mm）

        public bool MovingXy => MathF.Abs(End[0] - Start[0]) > 0f || MathF.Abs(End[1] - Start[1]) > 0f;

        public bool Extruding => MovingXy && End[3] > Start[3];

        public float DistXy => MathF.Sqrt(((End[0] - Start[0]) * (End[0] - Start[0])) + ((End[1] - Start[1]) * (End[1] - Start[1])));

        public float DistXyz => MathF.Sqrt(((End[0] - Start[0]) * (End[0] - Start[0])) + ((End[1] - Start[1]) * (End[1] - Start[1])) + ((End[2] - Start[2]) * (End[2] - Start[2])));

        public float Feedrate => End[4];

        /// <summary>G0–G3 且带 X / Y / Z / E 之一。</summary>
        public bool IsMotionCommand => Command is 0 or 1 or 2 or 3 && (Provided[0] || Provided[1] || Provided[2] || Provided[3]);
    }

    private PeLine Parse(byte[] raw, int host, int after, bool inBlock, bool engine)
    {
        var ln = new PeLine { Host = host, After = after, Raw = raw, Role = _role, InBlock = inBlock, Engine = engine, Type = LineType.Other };
        Array.Copy(_pos, ln.Start, 5);
        long? sx = _exact[0], sy = _exact[1], sz = _exact[2];
        string s = Encoding.ASCII.GetString(raw);
        int semi = s.IndexOf(';', StringComparison.Ordinal);
        string code = semi >= 0 ? s[..semi] : s;
        ln.Comment = semi >= 0 ? s[semi..] : string.Empty;
        string[] words = code.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        bool eExact = true;
        if (words.Length > 0)
        {
            char c = char.ToUpperInvariant(words[0][0]);
            if (c == 'G' && int.TryParse(words[0].AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out int g))
            {
                ln.Command = g;
                eExact = ParseG(ln, g, words);
            }
            else if (c == 'T' && int.TryParse(words[0].AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out int t))
            {
                if (t != _extruder)
                {
                    _extruder = t;
                    ln.Type = LineType.ToolChange;
                }
                else
                {
                    ln.Type = LineType.Noop;
                }
            }
        }

        Array.Copy(_pos, ln.End, 5);
        if (sx is long x0 && sy is long y0 && sz is long z0 && _exact[0] is long x1 && _exact[1] is long y1 && _exact[2] is long z1 && eExact && !_relative)
        {
            (ln.X0, ln.Y0, ln.Z0, ln.X1, ln.Y1, ln.Z1) = (x0, y0, z0, x1, y1, z1);
            ln.Exact = true;
        }

        // 可调：原版 G0 / G1 在速度块内（adjustable_flow）；这里另要宿主文本、起止精确已知、F > 0（只有可调行会被改写）。
        ln.Adjustable = inBlock && after < 0 && ln.Command is 0 or 1 && ln.Exact && ln.End[4] > 0;
        return ln;
    }

    /// <summary>G 行；返回 E 是否按 10⁻⁵ mm 精确读出。</summary>
    private bool ParseG(PeLine ln, int g, string[] words)
    {
        switch (g)
        {
            case 0:
            case 1:
            case 2:
            case 3:
            {
                float[] np = (float[])_pos.Clone();
                long?[] ne = (long?[])_exact.Clone();
                bool[] changed = new bool[5];
                bool eExact = true;
                for (int w = 1; w < words.Length; w++)
                {
                    char axis = char.ToUpperInvariant(words[w][0]);
                    int i = axis switch
                    {
                        'X' => 0,
                        'Y' => 1,
                        'Z' => 2,
                        'E' => 3,
                        'F' => 4,
                        _ => -1,
                    };
                    if (i < 0)
                    {
                        continue; // 圆弧的 I / J / P 不读
                    }

                    string num = words[w][1..];
                    if (!float.TryParse(num, NumberStyles.Float, CultureInfo.InvariantCulture, out float v)
                        || !decimal.TryParse(num, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal dv))
                    {
                        // 读不出：整行按"其他"，位置不明（fail-closed，其后到下一次绝对定位之前的行不改）
                        _exact[0] = _exact[1] = _exact[2] = null;
                        return false;
                    }

                    ln.Provided[i] = true;
                    if (i == 3)
                    {
                        v += _pos[3]; // 写出器恒为相对 E
                        decimal units = dv * 100000m;
                        eExact = units == decimal.Truncate(units);
                        ln.EUnits = eExact ? (long)units : 0;
                    }
                    else if (i == 4)
                    {
                        ln.HasF = true;
                        ln.FText = num;
                        ln.FInt = (int)decimal.Truncate(dv); // 冷却缓冲按 atoi 比较
                        if (g >= 2)
                        {
                            continue; // 圆弧的 F 只记给速度去重，不进原版模型（原版圆弧整行不读）
                        }
                    }
                    else
                    {
                        decimal nm = dv * 1000000m;
                        ne[i] = nm == decimal.Truncate(nm) ? (long)nm : null;
                    }

                    np[i] = v;
                    changed[i] = np[i] != _pos[i];
                }

                if (g >= 2)
                {
                    // 圆弧：原版不读（类型"其他"、位置不变）；这里更新位置，起止取终点（长度 0，不算挤出），后一行从圆弧终点起算。
                    Array.Copy(np, _pos, 4);
                    Array.Copy(ne, _exact, 3);
                    Array.Copy(_pos, ln.Start, 5);
                    return eExact;
                }

                ln.PureF = ln.HasF && !ln.Provided[0] && !ln.Provided[1] && !ln.Provided[2] && !ln.Provided[3];
                if (changed[3])
                {
                    float diff = np[3] - _pos[3];
                    if (diff < 0)
                    {
                        ln.Type = LineType.Retract;
                    }
                    else if (!changed[0] && !changed[1] && !changed[2])
                    {
                        ln.Type = LineType.Unretract;
                    }
                    else
                    {
                        ln.Type = LineType.Extrude;
                        float d0 = np[0] - _pos[0], d1 = np[1] - _pos[1], d2 = np[2] - _pos[2], d3 = np[3] - _pos[3];
                        float len2 = (d0 * d0) + (d1 * d1) + (d2 * d2);
                        float rate = Cross() * np[4] * MathF.Sqrt((d3 * d3) / len2);
                        ln.Rate = ln.RateStart = ln.RateEnd = rate;
                    }
                }
                else if (changed[0] || changed[1] || changed[2])
                {
                    ln.Type = LineType.Move;
                }

                Array.Copy(np, _pos, 5);
                if (!_relative)
                {
                    Array.Copy(ne, _exact, 3);
                }

                return eExact;
            }

            case 92:
                for (int w = 1; w < words.Length; w++)
                {
                    char axis = char.ToUpperInvariant(words[w][0]);
                    string num = words[w][1..];
                    float v = 0;
                    decimal dv = 0;
                    if (num.Length > 0 && (!float.TryParse(num, NumberStyles.Float, CultureInfo.InvariantCulture, out v)
                        || !decimal.TryParse(num, NumberStyles.Float, CultureInfo.InvariantCulture, out dv)))
                    {
                        _exact[0] = _exact[1] = _exact[2] = null;
                        return false;
                    }

                    switch (axis)
                    {
                        case 'X':
                        case 'Y':
                        case 'Z':
                            _pos[axis - 'X'] = v;
                            decimal nm = dv * 1000000m;
                            _exact[axis - 'X'] = nm == decimal.Truncate(nm) ? (long)nm : null;
                            break;
                        case 'E':
                            _pos[3] = v;
                            break;
                    }
                }

                return true;

            case 10:
            case 22:
                ln.Type = LineType.Retract;
                return true;

            case 11:
            case 23:
                ln.Type = LineType.Unretract;
                return true;

            case 28:
                _exact[0] = _exact[1] = _exact[2] = null; // 回零：位置不明（原版不读）
                return true;

            case 90:
                _relative = false;
                return true;

            case 91:
                _relative = true; // 相对定位：位置不明，到下一次绝对定位之前的行不改（原版不读 G91）
                _exact[0] = _exact[1] = _exact[2] = null;
                return true;

            default:
                return true;
        }
    }

    private float Cross() => _extruder >= 0 && _extruder < _crossSections.Length ? _crossSections[_extruder] : _crossSections[0];

    // ---- 段与流量调整（原版 process_layer / adjust_volumetric_rate） ----

    private void Equalize()
    {
        int n = _lines.Count;
        int end = 0;
        while (end < n)
        {
            int begin = end;
            while (begin < n && !_lines[begin].Extruding)
            {
                begin++;
            }

            end = begin;
            while (end < n)
            {
                int justAfter = end;
                while (justAfter < n && _lines[justAfter].Extruding)
                {
                    justAfter++;
                }

                end = Math.Max(0, justAfter - 1);
                int next = AdvanceBeyondSmallGap(end);
                if (next > end)
                {
                    end = next;
                    continue;
                }

                break;
            }

            for (int i = begin; i < end; i++)
            {
                Adjust(Math.Max(begin, i - MaxLookBack), i);
            }

            end++;
        }
    }

    private int AdvanceBeyondSmallGap(int idx)
    {
        double travelled = 0;
        for (int i = idx + 1; i < _lines.Count; i++)
        {
            if (_lines[i].Extruding)
            {
                return i;
            }

            travelled += _lines[i].DistXy;
            if (travelled > MaxIgnoredGap)
            {
                return idx;
            }
        }

        return idx;
    }

    private bool Fixed(PeLine line) =>
        !line.Adjustable || line.Role == RoleBridgeInfill || line.Role == RoleIroning
        || (_externalOnly && line.Role != RoleOverhangPerimeter && line.Role != RoleExternalPerimeter);

    private void Adjust(int first, int last)
    {
        if (last - first < 2)
        {
            return;
        }

        int li = last;
        if (li == first || !_lines[li].Extruding)
        {
            return;
        }

        var rates = new float[RoleCount];
        Array.Fill(rates, float.MaxValue);
        rates[_lines[li].Role] = _lines[li].RateStart;
        while (li != first)
        {
            int prev = li - 1;
            for (; !_lines[prev].Extruding && prev != first; --prev)
            {
            }

            if (!_lines[prev].Extruding)
            {
                break;
            }

            if (_lines[li].Role == RoleIroning)
            {
                li = prev;
                continue;
            }

            float rateSucc = _lines[li].RateStart;
            li = prev;
            PeLine line = _lines[li];
            for (int r = 1; r < RoleCount; r++)
            {
                float slope = _slopeNegative[r];
                if (slope == 0 || rates[r] == float.MaxValue)
                {
                    continue;
                }

                float rateEnd = rates[r];
                if (r == line.Role && rateSucc < rateEnd)
                {
                    rateEnd = rateSucc;
                }

                if (Fixed(line))
                {
                    rateEnd = line.RateEnd;
                }
                else if (line.RateEnd > rateEnd)
                {
                    line.RateEnd = rateEnd;
                    line.SlopeNegative = slope;
                    line.Modified = true;
                }
                else if (r == line.Role)
                {
                    rateEnd = line.RateEnd;
                }

                if (line.Adjustable)
                {
                    float rateStart = MathF.Sqrt((rateEnd * rateEnd) + (2 * line.Rate * line.DistXyz * slope / line.Feedrate));
                    if (rateStart < line.RateStart)
                    {
                        line.RateStart = rateStart;
                        line.SlopeNegative = slope;
                        line.Modified = true;
                    }
                }

                if (line.Role != RoleIroning)
                {
                    rates[r] = line.RateStart;
                }
            }
        }

        Array.Fill(rates, float.MaxValue);
        rates[_lines[li].Role] = _lines[li].RateEnd;
        while (li != last)
        {
            int next = li + 1;
            for (; !_lines[next].Extruding && next != last; ++next)
            {
            }

            if (!_lines[next].Extruding)
            {
                break;
            }

            if (_lines[li].Role == RoleIroning)
            {
                li = next;
                continue;
            }

            float ratePrec = _lines[li].RateEnd;
            li = next;
            PeLine line = _lines[li];
            for (int r = 1; r < RoleCount; r++)
            {
                float slope = _slopePositive[r];
                if (slope == 0 || rates[r] == float.MaxValue)
                {
                    continue;
                }

                float rateStart = rates[r];
                if (Fixed(line))
                {
                    rateStart = line.RateStart;
                }
                else if (r == line.Role && ratePrec < rateStart)
                {
                    rateStart = ratePrec;
                }

                if (line.RateStart > rateStart)
                {
                    line.RateStart = rateStart;
                    line.SlopePositive = slope;
                    line.Modified = true;
                }
                else if (r == line.Role)
                {
                    rateStart = line.RateStart;
                }

                if (line.Adjustable)
                {
                    float rateEnd = MathF.Sqrt((rateStart * rateStart) + (2 * line.Rate * line.DistXyz * slope / line.Feedrate));
                    if (rateEnd < line.RateEnd)
                    {
                        line.RateEnd = rateEnd;
                        line.SlopePositive = slope;
                        line.Modified = true;
                    }
                }

                if (line.Role != RoleIroning)
                {
                    rates[r] = line.RateEnd;
                }
            }
        }
    }

    // ---- 输出（原版 output_gcode_line / push_line_to_output） ----

    private static void Output(PeLine line, Emitter output)
    {
        if (!line.Modified)
        {
            output.Raw(line);
            return;
        }

        if (line.Pushes is not { } pushes)
        {
            output.Single(line, line.SingleF);
            return;
        }

        output.Split(line, pushes, Quantize);
    }

    private static float CorrectionAverage(PeLine line) => MathF.Max(0.05f, 0.5f * (line.RateStart + line.RateEnd) / line.Rate);

    /// <summary>原版速度下限 60 mm/min，再按 60 mm/min 取整（远离零）〔照 Lix PressureEqualizer.cpp〕。</summary>
    private static float Quantize(float f)
    {
        if (f < 60)
        {
            f = 60;
        }

        return (float)(Math.Floor((f / 60.0) + 0.5) * 60.0);
    }

    private static int RoundInt(double v) => (int)Math.Floor(v + 0.5);

    /// <summary>改写一行的各段（终点为原行上的比例 T、速度 F）；整行一段只改速度时返回 null。</summary>
    private List<(float T, float F)>? Pushes(PeLine line)
    {
        float l = line.DistXyz;
        long nSegments = (long)MathF.Ceiling(l / _maxSegmentLength);
        int delta = RoundInt(Math.Max(Math.Abs(line.RateEnd - line.RateStart), Math.Max(Math.Abs(line.Rate - line.RateStart), Math.Abs(line.Rate - line.RateEnd))));
        if (nSegments == 1 || delta < NonTrivialRateDelta)
        {
            return null;
        }

        var pushes = new List<(float T, float F)>();
        float originalFeed = line.Feedrate;
        float startFeed = line.RateStart * line.End[4] / line.Rate;
        float endFeed = line.RateEnd * line.End[4] / line.Rate;
        if (line.Rate > line.RateStart && line.Rate > line.RateEnd && TryAccelSteadyDecel(line, l, originalFeed, startFeed, endFeed, pushes))
        {
            return pushes;
        }

        bool accelerating = line.RateStart < line.RateEnd;
        float feedAvg = 0.5f * (startFeed + endFeed);
        float slope = accelerating ? line.SlopePositive : line.SlopeNegative;
        float tTotal = line.DistXyz / feedAvg;
        float tAcc = MathF.Abs(line.RateStart - line.RateEnd) / slope;
        float lAcc = l;
        float lSteady = 0f;
        if (tAcc < tTotal)
        {
            lAcc = tAcc * feedAvg;
            lSteady = l - lAcc;
            if (lSteady < 0.5f * _maxSegmentLength)
            {
                lAcc = l;
                lSteady = 0f;
            }
            else
            {
                nSegments = (long)MathF.Ceiling(lAcc / _maxSegmentLength);
            }
        }

        float t0 = 0f, t1 = 1f;
        float f0 = startFeed;
        if (lSteady > 0f)
        {
            if (accelerating)
            {
                t1 = lAcc / l;
            }
            else
            {
                t0 = lSteady / l;
                pushes.Add((t0, startFeed));
            }
        }

        for (long i = 1; i < nSegments; i++)
        {
            float t = (float)i / nSegments;
            pushes.Add((t0 + ((t1 - t0) * t), f0 + ((endFeed - f0) * ((float)i - 0.5f) / nSegments)));
        }

        pushes.Add((1f, endFeed));
        return pushes;
    }

    /// <summary>先加速、匀速、再减速（原版 Orca 分支〔照 Lix PressureEqualizer.cpp〕）；做不到时返回 false，转单斜率。</summary>
    private bool TryAccelSteadyDecel(PeLine line, float l, float originalFeed, float startFeed, float endFeed, List<(float T, float F)> pushes)
    {
        double originalExtrusion = (double)l * line.Rate / originalFeed;
        double minSteady = originalExtrusion * _maxSegmentLength / l;
        double maxSloped = originalExtrusion - minSteady;
        double e2 = (double)line.Rate * line.Rate;
        double e02 = (double)line.RateStart * line.RateStart;
        double e12 = (double)line.RateEnd * line.RateEnd;
        double sp = line.SlopePositive;
        double sn = line.SlopeNegative;
        double sloped = ((e2 - e02) / 2 / sp) + ((e2 - e12) / 2 / sn);
        double target = line.Rate;
        if (sloped > maxSloped)
        {
            target = Math.Sqrt(((2 * maxSloped * sp * sn) + (sn * e02) + (sp * e12)) / (sp + sn));
            if (!(target > line.RateStart) || !(target > line.RateEnd))
            {
                return false;
            }
        }

        if (RoundInt(Math.Min(Math.Abs(target - line.RateStart), Math.Abs(target - line.RateEnd))) < NonTrivialRateDelta)
        {
            return false;
        }

        double targetFeed = originalFeed * target / line.Rate;
        double tAcc = (target - line.RateStart) / sp;
        double lAcc = tAcc * (targetFeed + startFeed) / 2;
        double tDec = (target - line.RateEnd) / sn;
        double lDec = tDec * (targetFeed + endFeed) / 2;

        float ta = (float)(lAcc / l);
        long n = (long)Math.Ceiling(lAcc / _maxSegmentLength);
        for (long i = 1; i <= n; i++)
        {
            float t = (float)i / n;
            pushes.Add((ta * t, (float)(startFeed + ((targetFeed - startFeed) * ((float)i - 0.5f) / n))));
        }

        float ts = (float)((l - lDec) / l);
        pushes.Add((ts, (float)targetFeed));
        float tf = (float)targetFeed;
        n = (long)Math.Ceiling(lDec / _maxSegmentLength);
        for (long i = 1; i <= n; i++)
        {
            float t = (float)i / n;
            pushes.Add((ts + ((1f - ts) * t), tf + ((endFeed - tf) * ((float)i - 0.5f) / n)));
        }

        pushes.Add((1f, endFeed)); // 原版末行从终点到终点（零长度），只留其速度行
        return true;
    }

    // ---- 写回：按原版其后的冷却缓冲定稿文本 ----

    private sealed class Emitter(GcStream.LineList lines)
    {
        private readonly Dictionary<int, Edit> _edits = [];
        private int _outF = -1;     // 冷却缓冲的当前速度（整数部分）；−1 未知
        private int _preF = -1;     // 写出器所设的当前速度（整数部分）
        private string _preFText = string.Empty;
        private Last _last;

        private sealed class Edit
        {
            public byte[]? Text;
            public bool Drop;
            public List<byte[]>? After;
            public List<long>? Us;
            public int Split = -1;
            public long Duration = -1;
        }

        private readonly record struct Last(bool SetSpeed, bool Emitted, int Host, int Index, bool InList, int OutFBefore);

        private Edit EditOf(int host)
        {
            if (!_edits.TryGetValue(host, out Edit? e))
            {
                e = new Edit();
                _edits[host] = e;
            }

            return e;
        }

        private List<byte[]> ListOf(int host, int count)
        {
            Edit e = EditOf(host);
            if (e.After is null)
            {
                e.After = [];
                for (int k = 0; k < count; k++)
                {
                    e.After.Add(lines[host].After[k]);
                }
            }

            return e.After;
        }

        private void Append(int host, int count, byte[] text, long us)
        {
            List<byte[]> list = ListOf(host, count);
            list.Add(text);
            Edit e = _edits[host];
            e.Us?.Add(us);
        }

        private (int Host, int Index) EmitBefore(PeLine line, byte[] text)
        {
            if (line.After < 0)
            {
                int prev = line.Host - 1;
                if (prev < 0)
                {
                    throw new InvalidOperationException("pressure equalizer has no line to attach a feed rate line to (D-GC-012)");
                }

                Append(prev, lines[prev].After.Count, text, 0);
                return (prev, _edits[prev].After!.Count - 1);
            }

            Append(line.Host, line.After, text, 0);
            return (line.Host, _edits[line.Host].After!.Count - 1);
        }

        private bool Divergent => _preF >= 0 && _outF != _preF;

        /// <summary>冷却封顶：可降速块内快于封顶的速度压到封顶，慢的不动〔照 Lix CoolingBuffer.cpp〕。</summary>
        private static float Capped(PeLine line, float f) => line.CapF is CoolingFeed c && c.Slows(f) ? (float)c.Apply(f) : f;

        /// <summary>
        /// 原版写出器总写、冷却按当前速度去重的行（挤出块开头的速度行；块外引擎来源的空驶、回抽、Z 行）在这里没有 F：当前速度已被压力均衡改得与写出器所设不同时补写。
        /// </summary>
        private static bool NeedsFeed(PeLine line) =>
            !line.HasF && line.IsMotionCommand && (line.BlockStart || (!line.InBlock && line.Engine && !line.Extruding && line.Command is 0 or 1));

        public void Raw(PeLine line)
        {
            if (NeedsFeed(line))
            {
                // 块开头取写出器所设速度，可降速块再压到封顶（原版块首速度行由冷却改写）。
                bool capped = line.BlockStart && line.CapF is CoolingFeed c && c.Slows(_preF);
                int target = capped ? (int)line.CapF!.Value.Apply(_preF) : _preF;
                if (_preF >= 0 && target != _outF)
                {
                    EmitBefore(line, Encoding.ASCII.GetBytes("G1 F" + (capped ? target.ToString(CultureInfo.InvariantCulture) : _preFText)));
                    _outF = target;
                }
            }

            if (line.PureF && line.InBlock && line.CapF is CoolingFeed cap && cap.Slows(line.FInt))
            {
                RawCapped(line, (int)cap.Apply(line.FInt));
                return;
            }

            if (Divergent && line.After < 0 && line.IsMotionCommand && !line.HasF && _outF > 0)
            {
                // 沿用改写后速度的运动行（块内未改写的挤出行等）：简化估时按实际速度换算（风扇重排、预热回扫）。
                EditOf(line.Host).Duration = (long)Math.Floor(lines[line.Host].DurationUs * (double)_preF / _outF);
            }

            int before = _outF;
            if (line.PureF && line.InBlock && Divergent && line.FInt == _outF)
            {
                // 冷却：速度未变的速度行整行删去〔照 Lix CoolingBuffer.cpp〕。
                if (line.After < 0)
                {
                    EditOf(line.Host).Drop = true;
                }
                else
                {
                    ListOf(line.Host, line.After);
                }

                _last = new Last(true, false, line.Host, line.After, false, before);
            }
            else
            {
                bool inList = false;
                int index = line.After;
                if (line.After >= 0 && _edits.TryGetValue(line.Host, out Edit? e) && e.After is not null)
                {
                    e.After.Add(line.Raw);
                    e.Us?.Add(0);
                    inList = true;
                    index = e.After.Count - 1;
                }

                if (line.HasF)
                {
                    _outF = line.FInt;
                }

                _last = new Last(line.PureF && line.InBlock, true, line.Host, index, inList, before);
            }

            if (line.HasF)
            {
                _preF = line.FInt;
                _preFText = line.FText;
            }
        }

        /// <summary>可降速块内快于封顶的速度行：改写为封顶值，与当前速度相同则删去（冷却缓冲改写与去重）。</summary>
        private void RawCapped(PeLine line, int cap)
        {
            int before = _outF;
            _preF = line.FInt;
            _preFText = line.FText;
            if (cap == _outF)
            {
                if (line.After < 0)
                {
                    EditOf(line.Host).Drop = true;
                }
                else
                {
                    ListOf(line.Host, line.After);
                }

                _last = new Last(true, false, line.Host, line.After, false, before);
                return;
            }

            byte[] text = Encoding.ASCII.GetBytes("G1 F" + cap.ToString(CultureInfo.InvariantCulture));
            _outF = cap;
            if (line.After < 0)
            {
                EditOf(line.Host).Text = text;
                _last = new Last(true, true, line.Host, -1, false, before);
                return;
            }

            List<byte[]> list = ListOf(line.Host, line.After);
            list.Add(text);
            _edits[line.Host].Us?.Add(0);
            _last = new Last(true, true, line.Host, list.Count - 1, true, before);
        }

        /// <summary>原版"前一行只是速度行则删去"〔照 Lix PressureEqualizer.cpp〕。</summary>
        private void UndoLastSetSpeed()
        {
            if (!_last.SetSpeed)
            {
                return;
            }

            if (_last.Emitted)
            {
                if (_last.Index < 0)
                {
                    EditOf(_last.Host).Drop = true;
                }
                else
                {
                    List<byte[]> list = _last.InList ? _edits[_last.Host].After! : ListOf(_last.Host, _last.Index + 1);
                    if (list.Count != _last.Index + 1)
                    {
                        throw new InvalidOperationException("pressure equalizer lost track of the last output line (D-GC-012)");
                    }

                    list.RemoveAt(_last.Index);
                    _edits[_last.Host].Us?.RemoveAt(_edits[_last.Host].Us!.Count - 1);
                }

                _outF = _last.OutFBefore;
            }

            _last = default;
        }

        private void Feed(PeLine line, float f, bool beforeHost)
        {
            int fi = (int)f;
            int before = _outF;
            if (fi == _outF)
            {
                _last = new Last(true, false, line.Host, -1, false, before);
                return;
            }

            byte[] text = Encoding.ASCII.GetBytes("G1 F" + fi.ToString(CultureInfo.InvariantCulture));
            int index;
            if (beforeHost)
            {
                (int h, int idx) = EmitBefore(line, text);
                _outF = fi;
                _last = new Last(true, true, h, idx, true, before);
                return;
            }

            Append(line.Host, 0, text, 0);
            index = _edits[line.Host].After!.Count - 1;
            _outF = fi;
            _last = new Last(true, true, line.Host, index, true, before);
        }

        /// <summary>整行一段：只在前面写速度行，原行不变。</summary>
        public void Single(PeLine line, float f)
        {
            f = Capped(line, f);
            UndoLastSetSpeed();
            Feed(line, f, true);
            double dx = line.X1 - line.X0, dy = line.Y1 - line.Y0, dz = line.Z1 - line.Z0;
            EditOf(line.Host).Duration = (long)Math.Floor(60.0 * Math.Sqrt((dx * dx) + (dy * dy) + (dz * dz)) / (int)f); // 改了速度，简化估时随之改（风扇重排、预热回扫）
            _last = new Last(false, true, line.Host, -1, false, _outF);
        }

        /// <summary>多段：宿主文本为第一段，其余各段与其间的速度行进附属行。</summary>
        public void Split(PeLine line, List<(float T, float F)> pushes, Func<float, float> quantize)
        {
            int n = pushes.Count;
            var x = new long[n];
            var y = new long[n];
            var z = new long[n];
            var e = new long[n];
            var move = new bool[n];
            long px = line.X0, py = line.Y0, pz = line.Z0;
            long prevUnits = 0;
            for (int j = 0; j < n; j++)
            {
                float t = pushes[j].T;
                if (j == n - 1 || t > 0.999999f)
                {
                    (x[j], y[j], z[j]) = (line.X1, line.Y1, line.Z1);
                }
                else
                {
                    x[j] = Grid(line.X0 + ((line.X1 - line.X0) * (double)t));
                    y[j] = Grid(line.Y0 + ((line.Y1 - line.Y0) * (double)t));
                    z[j] = Grid(line.Z0 + ((line.Z1 - line.Z0) * (double)t));
                }

                long units = j == n - 1 || t > 0.999999f ? line.EUnits : (long)Math.Floor((line.EUnits * (double)t) + 0.5);
                e[j] = units - prevUnits;
                prevUnits = units;
                move[j] = x[j] != px || y[j] != py || (line.Provided[2] && z[j] != pz);
                if (move[j])
                {
                    (px, py, pz) = (x[j], y[j], z[j]);
                }
            }

            // 零长度的段不写，其 E 并入下一写出段（末段零长度时并入上一写出段）。
            long carry = 0;
            int lastMove = -1;
            for (int j = 0; j < n; j++)
            {
                if (!move[j])
                {
                    carry += e[j];
                    e[j] = 0;
                    continue;
                }

                e[j] += carry;
                carry = 0;
                lastMove = j;
            }

            if (lastMove < 0)
            {
                throw new InvalidOperationException("pressure equalizer produced no motion for a split line (D-GC-012)");
            }

            e[lastMove] += carry;

            Edit edit = EditOf(line.Host);
            bool placed = false;
            long total = 0;
            long sx = line.X0, sy = line.Y0, sz = line.Z0;
            UndoLastSetSpeed();
            for (int j = 0; j < n; j++)
            {
                float f = Capped(line, quantize(pushes[j].F));
                Feed(line, f, !placed);
                if (!move[j])
                {
                    _last = new Last(false, false, line.Host, -1, false, _outF); // 原版此处有一条零长度运动行，不是"只是速度行"
                    continue;
                }

                byte[] text = PieceText(x[j], y[j], line.Provided[2] ? z[j] : null, e[j], placed ? string.Empty : line.Comment);
                double dx = x[j] - sx, dy = y[j] - sy, dz = z[j] - sz;
                long us = (long)Math.Floor(60.0 * Math.Sqrt((dx * dx) + (dy * dy) + (dz * dz)) / (int)f);
                total += us;
                (sx, sy, sz) = (x[j], y[j], z[j]);
                if (!placed)
                {
                    edit.Text = text;
                    edit.Us = [us];
                    if (edit.After is { Count: > 0 })
                    {
                        throw new InvalidOperationException("pressure equalizer split line already has attached lines (D-GC-012)");
                    }

                    placed = true;
                    _last = new Last(false, true, line.Host, -1, false, _outF);
                    continue;
                }

                Append(line.Host, 0, text, us);
                edit.Split = edit.After!.Count - 1;
                _last = new Last(false, true, line.Host, edit.After.Count - 1, true, _outF);
            }

            edit.Duration = total;
        }

        private static long Grid(double nm) => (long)Math.Floor((nm / 1000.0) + 0.5) * 1000;

        private static byte[] PieceText(long x, long y, long? z, long e, string comment)
        {
            Span<byte> buf = stackalloc byte[NumberFormatter.MaxLength];
            var sb = new StringBuilder("G1 X");
            sb.Append(Encoding.ASCII.GetString(buf[..NumberFormatter.FormatNm(x, 3, buf, NumberFormatOptions.TokenS)]));
            sb.Append(" Y").Append(Encoding.ASCII.GetString(buf[..NumberFormatter.FormatNm(y, 3, buf, NumberFormatOptions.TokenS)]));
            if (z is long zz)
            {
                sb.Append(" Z").Append(Encoding.ASCII.GetString(buf[..NumberFormatter.FormatNm(zz, 3, buf, NumberFormatOptions.TokenS)]));
            }

            sb.Append(" E").Append(Encoding.ASCII.GetString(buf[..NumberFormatter.FormatE(e, buf, NumberFormatOptions.TokenS)]));
            sb.Append(comment);
            return Encoding.ASCII.GetBytes(sb.ToString());
        }

        public void WriteBack()
        {
            foreach ((int host, Edit e) in _edits)
            {
                GcStreamLine l = lines[host];
                if (e.Drop)
                {
                    l.Text = [];
                    l.Dropped = true;
                }
                else if (e.Text is not null)
                {
                    l.Text = e.Text;
                }

                if (e.After is not null)
                {
                    l.ReplaceAfter(e.After, e.Split);
                }

                if (e.Us is not null)
                {
                    l.PieceUs = [.. e.Us];
                }

                if (e.Duration >= 0)
                {
                    l.DurationUs = e.Duration;
                }
            }
        }
    }
}
