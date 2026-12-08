using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SlicerNet.Core.GCode;

/// <summary>
/// 螺旋花瓶后处理：每层写完、交给 P9 之前，对本层已写出的行按文本改写；行为照原版〔照 Lix SpiralVase.cpp、GCodeReader.cpp〕，实现为自写。
/// 未启用的层只更新读行位置。启用层预扫：L = 挤出 G1 行的 XY 长度和；H = 不挤出、带 Z 的 G1 行的 Z 增量和；z = 第一条这样的行的新 Z − H。
/// 逐行：回抽行、XY 长度 &lt; 最小段长的挤出行删去；只改 Z 的行改写为 Z = z；XY 长度 &gt; 0 的挤出行累计 len、f = len / L，Z = z + f·H；其余带 XY 的行（空驶、擦嘴）删去；其他行原样。
/// 过渡入 E ×= s + f(1 − s)；过渡出另抄一份 E ×= fr + (1 − f)(1 − fr)、不改 Z 的行接在本层之后。平滑：取上一层折线上的最近点按 f 插值，E 按新旧段长比缩放，过短的行清成空行。
/// 读行器与改写全部按 binary32 计算；数值写法同 C++ <c>std::fixed</c>（按精确值四舍六入、恰为一半取偶），缺的轴插在第一个空格处。写出器恒为相对 E（M83），所以过渡入 / 出总是生效。
/// </summary>
internal sealed class SpiralVasePass
{
    private const float Epsilon = 1e-4f; // 原版 EPSILON

    private readonly SpiralSettings _cfg;
    private readonly float _minSegment;
    private readonly float _maxXySmoothing;
    private Reader _reader;
    private bool _enabled;
    private bool _transition;
    private List<Pt>? _previous;
    private string? _intendedF;  // 写出器预期的模态 F：原文中最近一条带 F 的运动行的 F 数值原文
    private string? _printerF;   // 打印机实际的模态 F：写出的行中最近一条带 F 的运动行的 F 数值原文

    public SpiralVasePass(SpiralSettings cfg, double nozzleDiameterMm, double zOffsetMm = 0)
    {
        _cfg = cfg;
        _minSegment = Math.Max(Epsilon, 2 * cfg.Resolution);
        _maxXySmoothing = (float)(cfg.MaxXySmoothingPercent ? nozzleDiameterMm * cfg.MaxXySmoothing / 100 : cfg.MaxXySmoothing);
        _reader = new Reader { Z = (float)zOffsetMm };
    }

    public void Enable(bool on)
    {
        _transition = on && !_enabled;
        _enabled = on;
    }

    /// <summary>
    /// 处理 <paramref name="stream"/> 中从 <paramref name="from"/> 起的本层各行；<paramref name="lastLayer"/> 为全文件最后一层（过渡出）。
    /// 启用层的写出断言：预扫得到的起点 z 须等于上一层层顶 <paramref name="previousTopMm"/>、z + H 须等于本层层顶 <paramref name="topMm"/>（各差不超过 1.5 µm）；否则为内部错误。
    /// 原版的换层总是先写到本层层顶，这两条恒成立；不成立说明我方写出次序有误（例如抬升先于换层 Z、缺换层 Z 时 H = 0、z = 0 会把喷嘴带到 Z0），不得写出。
    /// </summary>
    /// <param name="contoured">本层写过 Z 抗锯齿路径：原版预扫把轮廓的纯 Z / 空驶 Z 也计入 H，轮廓下压使起点高于上一层层顶、爬升变短；此时起点只须落在上一层层顶与本层层顶之间，z + H 仍须等于本层层顶。</param>
    public void ProcessLayer(GcStream stream, int from, bool lastLayer, double previousTopMm, double topMm, bool contoured = false)
    {
        GcStream.LineList lines = stream.Lines;
        int to = lines.Count;
        if (!_enabled)
        {
            for (int i = from; i < to; i++)
            {
                Line l = Line.Parse(lines[i].Text);
                _reader.Update(l);
                if (l.FText is string ft)
                {
                    _intendedF = _printerF = ft;
                }
            }

            return;
        }

        var parsed = new Line[to - from];
        float total = 0, height = 0, z = 0;
        bool zSet = false;
        Reader probe = _reader;
        for (int i = from; i < to; i++)
        {
            Line l = Line.Parse(lines[i].Text);
            parsed[i - from] = l;
            probe.BeforeLine(l);
            if (l.IsG1)
            {
                if (probe.Extruding(l))
                {
                    total += probe.DistXy(l);
                }
                else if (l.Has(Axis.Z))
                {
                    height += probe.DistZ(l);
                    if (!zSet)
                    {
                        z = l.Has(Axis.Z) ? l.Value(Axis.Z) : probe.Z;
                        zSet = true;
                    }
                }
            }

            probe.Update(l);
        }

        z -= height;
        bool startOk = contoured ? z >= previousTopMm - 0.0015 && z <= topMm + 0.0015 : Math.Abs(z - previousTopMm) <= 0.0015;
        if (!zSet || !startOk || Math.Abs(z + height - topMm) > 0.0015)
        {
            throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture,
                $"spiral vase layer ramps from Z {z:0.###} by {height:0.###} mm, expected from the previous layer top {previousTopMm:0.###} to {topMm:0.###} (D-SPV-001)"));
        }

        bool transitionIn = _transition;
        bool transitionOut = lastLayer;
        float start = _cfg.StartingFlowRatio;
        float finish = _cfg.FinishingFlowRatio;
        var current = new List<Pt>();
        List<Pt>? previous = _previous;
        Pt last = previous is { Count: > 0 } ? previous[^1] : default;
        var tail = new List<(string Text, int Source)>();
        float len = 0;
        int lastKept = -1;
        for (int i = from; i < to; i++)
        {
            Line l = parsed[i - from];
            _reader.BeforeLine(l);
            string? result = l.Raw; // null = 删去
            if (l.IsG1)
            {
                if (_reader.Retracting(l) || (_reader.Extruding(l) && _reader.DistXy(l) < _minSegment))
                {
                    result = null;
                }
                else if (l.Has(Axis.Z) && !(l.Has(Axis.X) || l.Has(Axis.Y)))
                {
                    if (len > 0)
                    {
                        if (contoured)
                        {
                            // Z 抗锯齿墙环中途的纯 Z（轮廓段与 Overhang wall 段相接，偏移不同）：原版照样改写到起点 Z（层内下降）；本库不放宽下面的写出断言，
                            // 判不支持（比原版严）。
                            throw Pipeline.PipelineFailureException.Unsupported("E-SUP-CONFIG", Pipeline.SupportReason.Of("config", "zaa_enabled", "1", "E-SUP-CONFIG.key",
                                ("problem", "Z contouring on a spiral vase wall that changes Z in the middle of the loop (contoured and overhang segments) is unsupported")));
                        }

                        // 写出断言：爬升开始之后的纯 Z 会被改写到上一层层顶，即下降。原版的启用层只有一个环、层内无空驶，不会出现。
                        throw new InvalidOperationException("spiral vase layer has a Z-only move after its ramp started (D-SPV-001): " + l.Raw);
                    }

                    result = l.With(Axis.Z, z, 3).Raw;
                }
                else if (l.Has(Axis.X) || l.Has(Axis.Y))
                {
                    float dist = _reader.DistXy(l);
                    result = null;
                    if (dist > 0 && _reader.Extruding(l))
                    {
                        len += dist;
                        float f = len / total;
                        Line w = l;
                        if (l.FText is null && _intendedF is string want && _printerF != want)
                        {
                            // 删去的行带走了模态 F（例如与本行同速的回填行）：原版去重 F 在后处理之后，会在此写出 F；这里补一行 G1 F（挂在上一条写出的行之后）。
                            if (lastKept < 0)
                            {
                                throw new InvalidOperationException("spiral vase layer needs a feed rate before its first kept line (D-SPV-001)");
                            }

                            lines[lastKept].Attach(Encoding.Latin1.GetBytes("G1 F" + want));
                            _printerF = want;
                            if (transitionOut)
                            {
                                tail.Add(("G1 F" + want, i));
                            }
                        }

                        if (transitionIn)
                        {
                            w = w.With(Axis.E, w.Value(Axis.E) * (start + (f * (1f - start))), 5);
                        }
                        else if (transitionOut)
                        {
                            tail.Add((w.With(Axis.E, w.Value(Axis.E) * (finish + ((1f - f) * (1f - finish))), 5).Raw, i));
                        }

                        w = w.With(Axis.Z, z + (f * height), 3);
                        if (_cfg.Smooth)
                        {
                            var p = new Pt(w.Value(Axis.X), w.Value(Axis.Y));
                            current.Add(p);
                            if (previous is not null)
                            {
                                if (Nearest(p, previous, out float d) is Pt q && d < _maxXySmoothing)
                                {
                                    var target = new Pt((q.X * (1 - f)) + (p.X * f), (q.Y * (1 - f)) + (p.Y * f));
                                    float moved = Distance(last, target);
                                    if (moved < _minSegment)
                                    {
                                        w = Line.Cleared;
                                    }
                                    else
                                    {
                                        w = w.With(Axis.X, target.X, 3).With(Axis.Y, target.Y, 3);
                                        w = w.With(Axis.E, w.Value(Axis.E) * moved / dist, 5);
                                        last = target;
                                    }
                                }
                                else
                                {
                                    last = p;
                                }
                            }
                        }

                        result = w.Raw;
                    }
                }
                else if (transitionOut)
                {
                    tail.Add((l.Raw, i));
                }
            }
            else if (transitionOut)
            {
                tail.Add((l.Raw, i));
            }

            _reader.Update(l);
            if (l.FText is string ft)
            {
                _intendedF = ft;
            }

            GcStreamLine sl = lines[i];
            if (result is null)
            {
                sl.Text = [];
                sl.Dropped = true;
            }
            else
            {
                if (!ReferenceEquals(result, l.Raw))
                {
                    sl.Text = Encoding.Latin1.GetBytes(result);
                }

                if (result.Length > 0)
                {
                    lastKept = i;
                    if (l.FText is string kf)
                    {
                        _printerF = kf;
                    }
                }
            }
        }

        _previous = current;
        foreach ((string text, int source) in tail)
        {
            GcStreamLine s = lines[source];
            bool motion = Line.Parse(Encoding.Latin1.GetBytes(text)).IsG1;
            stream.Add(Encoding.Latin1.GetBytes(text), s.Origin, s.Section, s.OutputLayer, s.Tool, motion);
        }
    }

    /// <summary>折线（第 n 点到第 n + 1 点为一段）上离 <paramref name="p"/> 最近的点；不足两点时没有。</summary>
    private static Pt? Nearest(Pt p, List<Pt> points, out float dist)
    {
        dist = 0;
        if (points.Count < 2)
        {
            return null;
        }

        float min = float.MaxValue;
        Pt? closest = null;
        for (int i = 0; i + 1 < points.Count; i++)
        {
            Pt a = points[i];
            Pt b = points[i + 1];
            float abx = b.X - a.X, aby = b.Y - a.Y;
            float t = (((p.X - a.X) * abx) + ((p.Y - a.Y) * aby)) / ((abx * abx) + (aby * aby));
            t = t > 1 ? 1 : t;
            t = t < 0 ? 0 : t;
            var c = new Pt(a.X + (abx * t), a.Y + (aby * t));
            float d = Distance(p, c);
            if (d < min)
            {
                min = d;
                closest = c;
            }
        }

        dist = min;
        return closest;
    }

    private static float Distance(Pt a, Pt b)
    {
        double dx = a.X - b.X, dy = a.Y - b.Y;
        return (float)Math.Sqrt((dx * dx) + (dy * dy));
    }

    internal static string Fixed(float value, int digits)
    {
        double v = value;
        bool negative = double.IsNegative(v);
        long bits = BitConverter.DoubleToInt64Bits(Math.Abs(v));
        int exponent = (int)((bits >> 52) & 0x7FF);
        long mantissa = bits & ((1L << 52) - 1);
        int e = exponent == 0 ? -1074 : exponent - 1075;
        long m = exponent == 0 ? mantissa : mantissa | (1L << 52);
        while (m != 0 && (m & 1) == 0)
        {
            m >>= 1;
            e++;
        }

        long scale = 1;
        for (int i = 0; i < digits; i++)
        {
            scale *= 10;
        }

        long q;
        if (m == 0)
        {
            q = 0;
        }
        else if (e >= 0)
        {
            q = (m << e) * scale;
        }
        else
        {
            int k = -e;
            long num = m * scale; // m < 2^24（来自 binary32），scale ≤ 10^5：不溢出
            if (k >= 62)
            {
                q = 0; // 值 < 2^-38，远小于半个单位
            }
            else
            {
                q = num >> k;
                long r = num & ((1L << k) - 1);
                long half = 1L << (k - 1);
                if (r > half || (r == half && (q & 1) == 1))
                {
                    q++;
                }
            }
        }

        var sb = new StringBuilder(16);
        if (negative)
        {
            sb.Append('-');
        }

        sb.Append((q / scale).ToString(CultureInfo.InvariantCulture));
        if (digits > 0)
        {
            sb.Append('.').Append((q % scale).ToString("D" + digits.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture));
        }

        return sb.ToString();
    }

    private readonly record struct Pt(float X, float Y);

    private enum Axis
    {
        X = 0,
        Y = 1,
        Z = 2,
        E = 3,
        F = 4,
    }

    private struct Reader
    {
        public float X;
        public float Y;
        public float Z;
        public float E;
        public float F;
        public bool RelativeXyz;

        /// <summary>行带 E 且为相对 E 时，解析之后、回调之前把 E 位置清零。</summary>
        public void BeforeLine(in Line l)
        {
            if (l.Has(Axis.E))
            {
                E = 0;
            }
        }

        public readonly float DistXy(in Line l)
        {
            float x = l.Has(Axis.X) ? (RelativeXyz ? l.Value(Axis.X) : l.Value(Axis.X) - X) : 0;
            float y = l.Has(Axis.Y) ? (RelativeXyz ? l.Value(Axis.Y) : l.Value(Axis.Y) - Y) : 0;
            return MathF.Sqrt((x * x) + (y * y));
        }

        public readonly float DistZ(in Line l) => l.Has(Axis.Z) ? (RelativeXyz ? l.Value(Axis.Z) : l.Value(Axis.Z) - Z) : 0;

        public readonly float DistE(in Line l) => l.Has(Axis.E) ? l.Value(Axis.E) - E : 0;

        public readonly bool Extruding(in Line l) => l.ExtrudeCommand && DistE(l) > 0;

        public readonly bool Retracting(in Line l) => l.ExtrudeCommand && DistE(l) < 0;

        public void Update(in Line l)
        {
            if (l.Has(Axis.E))
            {
                E = 0;
            }

            switch (l.Command)
            {
                case Cmd.G90:
                    RelativeXyz = false;
                    return;
                case Cmd.G91:
                    RelativeXyz = true;
                    return;
                case Cmd.Move or Cmd.G92:
                    bool g92 = l.Command == Cmd.G92;
                    for (int a = 0; a <= (int)Axis.F; a++)
                    {
                        if (!l.Has((Axis)a))
                        {
                            continue;
                        }

                        float v = l.Value((Axis)a);
                        Set((Axis)a, RelativeXyz && !g92 && a <= (int)Axis.Z ? Get((Axis)a) + v : v);
                    }

                    return;
            }
        }

        private readonly float Get(Axis a) => a switch
        {
            Axis.X => X,
            Axis.Y => Y,
            Axis.Z => Z,
            Axis.E => E,
            _ => F,
        };

        private void Set(Axis a, float v)
        {
            switch (a)
            {
                case Axis.X: X = v; break;
                case Axis.Y: Y = v; break;
                case Axis.Z: Z = v; break;
                case Axis.E: E = v; break;
                default: F = v; break;
            }
        }
    }

    private enum Cmd : byte
    {
        Other,
        Move, // G0–G3
        G90,
        G91,
        G92,
    }

    private readonly struct Line
    {
        private readonly float[]? _values;

        private Line(string raw, Cmd command, bool g1, int mask, float[]? values)
        {
            Raw = raw;
            Command = command;
            IsG1 = g1;
            Mask = mask;
            _values = values;
        }

        public static Line Cleared => new(string.Empty, Cmd.Other, false, 0, null);

        public string Raw { get; }

        public Cmd Command { get; }

        public bool IsG1 { get; }

        public bool ExtrudeCommand => Command == Cmd.Move && !Raw.AsSpan().TrimStart(" \t").StartsWith("G0", StringComparison.Ordinal);

        private int Mask { get; }

        public bool Has(Axis a) => (Mask & (1 << (int)a)) != 0;

        /// <summary>运动行（G0–G3）带的 F 的数值原文；没有时为 null。</summary>
        public string? FText { get; private init; }

        public float Value(Axis a) => _values is null ? 0 : _values[(int)a];

        public static Line Parse(ReadOnlySpan<byte> text)
        {
            string raw = Encoding.Latin1.GetString(text);
            int c = SkipSpaces(raw, 0);
            int cmdStart = c;
            c = SkipWord(raw, c);
            ReadOnlySpan<char> cmd = raw.AsSpan(cmdStart, c - cmdStart);
            Cmd command = cmd switch
            {
                "G0" or "G1" or "G2" or "G3" => Cmd.Move,
                "G90" => Cmd.G90,
                "G91" => Cmd.G91,
                "G92" => Cmd.G92,
                _ => Cmd.Other,
            };
            int mask = 0;
            float[]? values = null;
            string? fText = null;
            while (!EndOfGcodeLine(raw, c))
            {
                c = SkipSpaces(raw, c);
                if (EndOfGcodeLine(raw, c))
                {
                    break;
                }

                int axis = raw[c] switch
                {
                    'X' => 0,
                    'Y' => 1,
                    'Z' => 2,
                    'E' => 3,
                    'F' => 4,
                    'I' or 'J' or 'P' => 5, // 原版认得但这里不用
                    >= 'A' and <= 'Z' => 6, // 未知轴：只记已见
                    _ => -1,
                };
                if (axis < 0)
                {
                    c = SkipWord(raw, c);
                    continue;
                }

                c++;
                int end = c;
                while (end < raw.Length && !EndOfWord(raw, end))
                {
                    end++;
                }

                if (end > c && TryNumber(raw.AsSpan(c, end - c), out double v))
                {
                    if (axis <= 4)
                    {
                        values ??= new float[5];
                        values[axis] = (float)v;
                    }

                    if (axis == 4 && command == Cmd.Move)
                    {
                        fText = raw[c..end];
                    }

                    mask |= 1 << axis;
                    c = end;
                }
                else
                {
                    c = SkipWord(raw, c);
                }
            }

            return new Line(raw, command, cmd is "G1", mask, values) { FText = fText };
        }

        /// <summary>
        /// 改写一个轴：已有该轴时替换 " X" 之后到下一个空格（或行尾）的数值；没有时把 " X值" 插在第一个空格处（无空格时接在行尾）。
        /// </summary>
        public Line With(Axis a, float value, int digits)
        {
            string text = Fixed(value, digits);
            string match = " " + "XYZEF"[(int)a];
            string raw;
            if (Has(a))
            {
                int pos = Raw.IndexOf(match, StringComparison.Ordinal) + 2;
                int end = pos + 1 <= Raw.Length ? Raw.IndexOf(' ', Math.Min(pos + 1, Raw.Length)) : -1;
                raw = end < 0 ? string.Concat(Raw.AsSpan(0, pos), text) : string.Concat(Raw.AsSpan(0, pos), text, Raw.AsSpan(end));
            }
            else
            {
                int pos = Raw.IndexOf(' ', StringComparison.Ordinal);
                raw = pos < 0 ? Raw + match + text : Raw.Insert(pos, match + text);
            }

            float[] values = new float[5];
            _values?.CopyTo(values, 0);
            values[(int)a] = value;
            return new Line(raw, Command, IsG1, Mask | (1 << (int)a), values);
        }

        private static bool TryNumber(ReadOnlySpan<char> s, out double v)
        {
            // 原版 fast_float：可选负号、数字与小数点、可选指数；不接受前导 '+'。
            v = 0;
            if (s.Length == 0 || s[0] == '+')
            {
                return false;
            }

            foreach (char ch in s)
            {
                if (!(char.IsAsciiDigit(ch) || ch is '.' or '-' or '+' or 'e' or 'E'))
                {
                    return false;
                }
            }

            return double.TryParse(s, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out v);
        }

        private static int SkipSpaces(string s, int c)
        {
            while (c < s.Length && s[c] is ' ' or '\t')
            {
                c++;
            }

            return c;
        }

        private static int SkipWord(string s, int c)
        {
            while (c < s.Length && !EndOfWord(s, c))
            {
                c++;
            }

            return c;
        }

        private static bool EndOfGcodeLine(string s, int c) => c >= s.Length || s[c] is ';' or '\r' or '\n';

        private static bool EndOfWord(string s, int c) => c >= s.Length || s[c] is ' ' or '\t' or ';' or '\r' or '\n';
    }
}
