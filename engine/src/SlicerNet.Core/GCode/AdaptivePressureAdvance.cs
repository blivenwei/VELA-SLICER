using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using SlicerNet.Core.Collections;

namespace SlicerNet.Core.GCode;

/// <summary>分段三次 Hermite（PCHIP）插值〔Lix GCode/PchipInterpolatorHelper.cpp〕：按 x 升序，内点斜率取加权调和平均（相邻割线异号或有零时为 0），端点斜率取端段割线；区间外取端值。</summary>
internal sealed class PchipInterpolator
{
    private readonly double[] _x;
    private readonly double[] _y;
    private readonly double[] _h;
    private readonly double[] _d;

    public PchipInterpolator(IReadOnlyList<double> x, IReadOnlyList<double> y)
    {
        if (x.Count != y.Count || x.Count < 2)
        {
            throw new ArgumentException("input vectors must have the same size and contain at least two points");
        }

        var pts = new (double X, double Y)[x.Count];
        for (int i = 0; i < pts.Length; i++)
        {
            pts[i] = (x[i], y[i]);
        }

        StableSort.Sort(pts, Comparer<(double X, double Y)>.Create(static (a, b) => a.X != b.X ? a.X.CompareTo(b.X) : a.Y.CompareTo(b.Y)));
        _x = new double[pts.Length];
        _y = new double[pts.Length];
        for (int i = 0; i < pts.Length; i++)
        {
            _x[i] = pts[i].X;
            _y[i] = pts[i].Y;
        }

        int n = _x.Length - 1;
        _h = new double[n];
        var delta = new double[n];
        _d = new double[n + 1];
        for (int i = 0; i < n; i++)
        {
            _h[i] = _x[i + 1] - _x[i];
            delta[i] = (_y[i + 1] - _y[i]) / _h[i];
        }

        _d[0] = delta[0];
        _d[n] = delta[n - 1];
        for (int i = 1; i < n; i++)
        {
            if (delta[i - 1] * delta[i] > 0)
            {
                double w1 = (2 * _h[i]) + _h[i - 1];
                double w2 = _h[i] + (2 * _h[i - 1]);
                _d[i] = (w1 + w2) / ((w1 / delta[i - 1]) + (w2 / delta[i]));
            }
            else
            {
                _d[i] = 0;
            }
        }
    }

    public double Interpolate(double xi)
    {
        if (xi <= _x[0])
        {
            return _y[0];
        }

        if (xi >= _x[^1])
        {
            return _y[^1];
        }

        int lb = Array.BinarySearch(_x, xi);
        if (lb < 0)
        {
            lb = ~lb;
        }
        else
        {
            while (lb > 0 && _x[lb - 1] == xi)
            {
                lb--; // std::lower_bound：第一个不小于 xi 的位置
            }
        }

        int i = lb - 1;
        double hi = _h[i];
        double t = (xi - _x[i]) / hi;
        double t2 = t * t;
        double t3 = t2 * t;
        double h00 = (2 * t3) - (3 * t2) + 1;
        double h10 = t3 - (2 * t2) + t;
        double h01 = (-2 * t3) + (3 * t2);
        double h11 = t3 - t2;
        return (h00 * _y[i]) + (h10 * hi * _d[i]) + (h01 * _y[i + 1]) + (h11 * hi * _d[i + 1]);
    }
}

/// <summary>自适应压力提前模型〔Lix GCode/AdaptivePAInterpolator.cpp〕：每行"PA, 流量, 加速度"；按加速度分组，点数 &gt; 1 的组各建一条流量 → PA 的 PCHIP；先在各组按流量插出 PA
/// 再按加速度插值，结果按 std::round 取到 3 位小数；组数为 0 时为 −1；解析失败时未初始化。</summary>
internal sealed class AdaptivePressureAdvanceModel
{
    private readonly List<(double Accel, PchipInterpolator Flow)> _byAccel = [];

    public AdaptivePressureAdvanceModel(string data)
    {
        try
        {
            var groups = new SortedDictionary<double, List<(double Flow, double Pa)>>();
            foreach (string line in SplitLines(data))
            {
                string[] values = line.Split(',');
                double pa = Field(values, 0) is string v0 ? Stod(v0) : 0;
                double flow = Field(values, 1) is string v1 ? Stod(v1) : 0;
                double accel = Field(values, 2) is string v2 ? Stod(v2) : 0;
                if (!groups.TryGetValue(accel, out List<(double, double)>? g))
                {
                    g = [];
                    groups.Add(accel, g);
                }

                g.Add((flow, pa));
            }

            foreach ((double accel, List<(double Flow, double Pa)> g) in groups)
            {
                if (g.Count > 1)
                {
                    var xs = new double[g.Count];
                    var ys = new double[g.Count];
                    for (int i = 0; i < g.Count; i++)
                    {
                        xs[i] = g[i].Flow;
                        ys[i] = g[i].Pa;
                    }

                    _byAccel.Add((accel, new PchipInterpolator(xs, ys)));
                }
            }

            IsInitialised = true;
        }
        catch (FormatException)
        {
            _byAccel.Clear();
            IsInitialised = false;
        }
    }

    public bool IsInitialised { get; }

    /// <summary>流量 <paramref name="flow"/>（mm³/s）、加速度 <paramref name="accel"/> 下的 PA；数据不足为 −1。</summary>
    public double Evaluate(double flow, double accel)
    {
        var pas = new List<double>();
        var accels = new List<double>();
        foreach ((double a, PchipInterpolator f) in _byAccel)
        {
            double pa = f.Interpolate(flow);
            if (pa != -1)
            {
                pas.Add(pa);
                accels.Add(a);
            }
        }

        if (accels.Count < 2)
        {
            return accels.Count == 1 ? StdRound(pas[0] * 1000.0) / 1000.0 : -1;
        }

        return StdRound(new PchipInterpolator(accels, pas).Interpolate(accel) * 1000.0) / 1000.0;
    }

    /// <summary>std::getline 按 LF 切行：末尾的 LF 之后不再有空行，其余空行照留（一行空行解析为 0,0,0）。</summary>
    private static IEnumerable<string> SplitLines(string data)
    {
        int start = 0;
        while (start < data.Length)
        {
            int lf = data.IndexOf('\n', start);
            if (lf < 0)
            {
                yield return data[start..];
                yield break;
            }

            yield return data[start..lf];
            start = lf + 1;
        }
    }

    /// <summary>
    /// 第 <paramref name="k"/> 次 std::getline(·, ',') 读到的字段；读到行尾而一个字符也没取到时失败（null，该值保持 0）。
    /// 两个逗号之间的空字段照样读到（随后 std::stod 失败）。
    /// </summary>
    private static string? Field(string[] values, int k) =>
        k < values.Length - 1 || (k == values.Length - 1 && values[k].Length > 0) ? values[k] : null;

    /// <summary>std::round：取最近的整数，正中间远离零（截去小数部分后按余数判，余数的求法是精确的）。</summary>
    private static double StdRound(double v)
    {
        double t = Math.Truncate(v);
        return Math.Abs(v - t) >= 0.5 ? t + Math.Sign(v) : t;
    }

    /// <summary>
    /// std::stod：跳过前导空白，取最长的十进制浮点前缀（可带符号、小数点与指数）；没有数字时抛 <see cref="FormatException"/>（原版 invalid_argument）。
    /// </summary>
    internal static double Stod(string s)
    {
        int i = 0;
        while (i < s.Length && (s[i] is ' ' or '\t' or '\n' or '\v' or '\f' or '\r'))
        {
            i++;
        }

        int start = i;
        if (i < s.Length && (s[i] is '+' or '-'))
        {
            i++;
        }

        int digits = 0;
        while (i < s.Length && char.IsAsciiDigit(s[i]))
        {
            i++;
            digits++;
        }

        if (i < s.Length && s[i] == '.')
        {
            i++;
            while (i < s.Length && char.IsAsciiDigit(s[i]))
            {
                i++;
                digits++;
            }
        }

        if (digits == 0)
        {
            throw new FormatException("no conversion could be performed");
        }

        if (i < s.Length && (s[i] is 'e' or 'E'))
        {
            int j = i + 1;
            if (j < s.Length && (s[j] is '+' or '-'))
            {
                j++;
            }

            if (j < s.Length && char.IsAsciiDigit(s[j]))
            {
                while (j < s.Length && char.IsAsciiDigit(s[j]))
                {
                    j++;
                }

                i = j;
            }
        }

        double r = double.Parse(s.AsSpan(start, i - start), NumberStyles.Float, CultureInfo.InvariantCulture);
        return double.IsFinite(r) ? r : throw new FormatException("value out of range"); // 原版 out_of_range
    }
}

/// <summary>
/// 自适应压力提前后处理〔Lix GCode/AdaptivePAProcessor.cpp process_layer〕：在风扇提前之后逐行扫描写出流，遇到 <c>; PA_CHANGE</c> 标记时向后找本岛的速度，按模型插出 PA，
/// 与上次不同（差 &gt; 1e-4）或耗材列变化时把标记行换成 <c>SET_PRESSURE_ADVANCE</c>，否则删去标记行。<c>gcode_comments</c> 开时照原版在原处写调试注释。
/// 向后查找以一个输出层为界；写出器开打与换刀写的压力提前行在所在层开头重置"上次的值"（原版在生成时重置）。
/// </summary>
internal sealed class AdaptivePressureAdvancePass(
    IReadOnlyDictionary<int, FilamentSettings> byIndex,
    IReadOnlyDictionary<int, double> resets,
    Func<double, byte[]> render,
    bool comments = false)
{
    private const double Epsilon = 1e-4;
    private static readonly byte[] TagPrefix = "; PA_CHANGE"u8.ToArray();
    private readonly Dictionary<int, AdaptivePressureAdvanceModel?> _models = [];
    private double _lastPa;
    private double _currentFeed;
    private int _lastIndex = -1;

    public void Apply(GcStream stream)
    {
        var view = new List<(int Line, int Sub)>(stream.Lines.Count);
        for (int i = 0; i < stream.Lines.Count; i++)
        {
            GcStreamLine l = stream.Lines[i];
            if (!l.Dropped)
            {
                view.Add((i, -1));
            }

            for (int k = 0; k < l.After.Count; k++)
            {
                view.Add((i, k));
            }
        }

        // 原版在生成时重置，按层串行的管线里处理某层时该层必已生成：每层开头取该层最后一次重置。
        var layerReset = new Dictionary<int, double>();
        foreach ((int li, double value) in SortedResets())
        {
            layerReset[stream.Lines[li].OutputLayer] = value;
        }

        bool wipe = false;
        int chunk = int.MinValue;
        for (int v = 0; v < view.Count; v++)
        {
            (int li, int sub) = view[v];
            GcStreamLine line = stream.Lines[li];
            string text = TextOf(stream, view[v]);
            if (line.OutputLayer != chunk)
            {
                chunk = line.OutputLayer;
                if (layerReset.TryGetValue(chunk, out double reset))
                {
                    _lastPa = reset;
                }
            }

            if (text.Contains("WIPE_START", StringComparison.Ordinal))
            {
                wipe = true;
            }

            if (text.StartsWith("G1 F", StringComparison.Ordinal) && !wipe)
            {
                _currentFeed = FeedOf(text);
            }

            if (text.Contains("WIPE_END", StringComparison.Ordinal))
            {
                wipe = false;
            }

            double nextFeed = 0;
            if (sub >= 0 || !line.Text.StartsWith(TagPrefix))
            {
                continue;
            }

            if (!TryParseTag(text, out Tag tag))
            {
                Drop(line); // 原版正则不匹配的标记行既不处理也不输出
                continue;
            }

            bool indexChanged = tag.Index != _lastIndex;
            _lastIndex = tag.Index;

            // 向后查找本岛的最高速度与紧接的速度。
            double maxFound = 0;
            bool extruded = false;
            int counter = 0;
            for (int u = v + 1; u < view.Count && stream.Lines[view[u].Line].OutputLayer == line.OutputLayer; u++)
            {
                counter++;
                string next = TextOf(stream, view[u]);
                bool g1 = next.StartsWith("G1 ", StringComparison.Ordinal);
                bool xy = next.Contains('X', StringComparison.Ordinal) && next.Contains('Y', StringComparison.Ordinal);
                bool e = next.Contains('E', StringComparison.Ordinal);
                if (!extruded && g1 && xy && e)
                {
                    extruded = true;
                    continue;
                }

                if (g1 && xy && !e && extruded)
                {
                    break;
                }

                if (next.Contains("WIPE", StringComparison.Ordinal))
                {
                    break;
                }

                if (next.StartsWith("; PA_CHANGE", StringComparison.Ordinal))
                {
                    int rc = next.LastIndexOf("RC:", StringComparison.Ordinal);
                    if (rc >= 0 && StoiPrefix(next, rc + 3) == 1)
                    {
                        break;
                    }
                }

                if (next.StartsWith("G1 F", StringComparison.Ordinal))
                {
                    double feed = FeedOf(next);
                    if (counter == 1)
                    {
                        _currentFeed = feed;
                    }

                    maxFound = Math.Max(maxFound, feed);
                    if (nextFeed < Epsilon)
                    {
                        nextFeed = feed;
                    }
                }
            }

            double maxNext = maxFound > 0 ? maxFound : _currentFeed;
            byIndex.TryGetValue(tag.Index, out FilamentSettings? fil);
            double fallback = fil?.PressureAdvance ?? 0;
            AdaptivePressureAdvanceSettings? apa = fil?.AdaptivePressureAdvance;
            AdaptivePressureAdvanceModel? model = ModelFor(tag.Index, apa);
            double predicted;
            double speed = 0;
            string? note = null;
            if (model is null || !model.IsInitialised)
            {
                predicted = fallback;
                note = model is null ? "; APA: Tool doesnt have APA enabled" : "; APA: Interpolator setup failed, using default pressure advance";
            }
            else
            {
                speed = tag.Overhang
                    ? (_currentFeed == 0 || nextFeed == 0 ? Math.Max(_currentFeed, nextFeed) : Math.Min(_currentFeed, nextFeed))
                    : Math.Max(maxNext, _currentFeed);
                predicted = model.Evaluate(tag.Mm3PerMm * speed, tag.Accel);
                if (tag.Bridge && apa!.Bridges > Epsilon)
                {
                    predicted = apa.Bridges;
                }

                if (predicted < 0)
                {
                    predicted = fallback;
                    note = "; APA: Interpolation failed, using fallback pressure advance value";
                }
            }

            if (comments)
            {
                var lines = new List<byte[]>();
                if (note is not null)
                {
                    lines.Add(Encoding.ASCII.GetBytes(note));
                }

                lines.Add(line.Text.ToArray());
                if (tag.Bridge && apa is not null && apa.Bridges > Epsilon)
                {
                    lines.Add("; APA Model Override (bridge)"u8.ToArray());
                }

                lines.Add(Encoding.ASCII.GetBytes("; APA Current Speed: " + ToStringF(_currentFeed)));
                lines.Add(Encoding.ASCII.GetBytes("; APA Next Speed: " + ToStringF(nextFeed)));
                lines.Add(Encoding.ASCII.GetBytes("; APA Max Next Speed: " + ToStringF(maxNext)));
                lines.Add(Encoding.ASCII.GetBytes("; APA Speed Used: " + ToStringF(speed)));
                lines.Add(Encoding.ASCII.GetBytes("; APA Flow rate: " + ToStringF(tag.Mm3PerMm * maxNext)));
                lines.Add(Encoding.ASCII.GetBytes("; APA Prev PA: " + ToStringF(_lastPa) + " New PA: " + ToStringF(predicted)));
                if (indexChanged || Math.Abs(predicted - _lastPa) > Epsilon)
                {
                    lines.Add(render(predicted));
                    _lastPa = predicted;
                }

                ReplaceWith(line, lines);
                continue;
            }

            if (indexChanged || Math.Abs(predicted - _lastPa) > Epsilon)
            {
                // 原版 set_pressure_advance：负值不写（这里不会出现，回退值为配置值或 0）。
                if (predicted >= 0)
                {
                    line.Text = render(predicted);
                }
                else
                {
                    Drop(line);
                }

                _lastPa = predicted;
            }
            else
            {
                Drop(line);
            }
        }
    }

    private List<(int Line, double Value)> SortedResets()
    {
        var list = new List<(int Line, double Value)>(resets.Count);
        foreach (KeyValuePair<int, double> r in resets)
        {
            list.Add((r.Key, r.Value));
        }

        StableSort.Sort(list, Comparer<(int Line, double Value)>.Create(static (a, b) => a.Line.CompareTo(b.Line)));
        return list;
    }

    /// <summary>原版 <c>std::to_string(double)</c>：<c>%f</c>，6 位小数。</summary>
    private static string ToStringF(double v) => Macro.MacroNumberText.FormatFloat(v, 6, trimTrailingZeros: false);

    /// <summary>标记行换成多行：首行为宿主文本，其余挂在附属行之前（原有附属行与拆分下标顺延）。</summary>
    private static void ReplaceWith(GcStreamLine line, List<byte[]> lines)
    {
        line.Text = lines[0];
        var after = new List<byte[]>(lines.Count - 1 + line.After.Count);
        after.AddRange(lines.GetRange(1, lines.Count - 1));
        after.AddRange(line.After);
        line.ReplaceAfter(after, line.SplitAfter >= 0 ? line.SplitAfter + lines.Count - 1 : -1);
    }

    private static void Drop(GcStreamLine line)
    {
        line.Text = [];
        line.Dropped = true;
    }

    private AdaptivePressureAdvanceModel? ModelFor(int index, AdaptivePressureAdvanceSettings? apa)
    {
        if (!_models.TryGetValue(index, out AdaptivePressureAdvanceModel? m))
        {
            m = apa is null ? null : new AdaptivePressureAdvanceModel(apa.Model);
            _models.Add(index, m);
        }

        return m;
    }

    private static string TextOf(GcStream stream, (int Line, int Sub) at)
    {
        GcStreamLine l = stream.Lines[at.Line];
        return Encoding.ASCII.GetString(at.Sub < 0 ? l.Text : l.After[at.Sub]);
    }

    /// <summary><c>G1 F</c> 行的速度（mm/s）：F 之后按 std::stod 取前缀再 ÷ 60。</summary>
    private static double FeedOf(string text)
    {
        int f = text.IndexOf('F', StringComparison.Ordinal);
        return AdaptivePressureAdvanceModel.Stod(text[(f + 1)..]) / 60.0;
    }

    private static int StoiPrefix(string s, int from)
    {
        int i = from;
        int sign = 1;
        if (i < s.Length && (s[i] is '+' or '-'))
        {
            sign = s[i] == '-' ? -1 : 1;
            i++;
        }

        int v = 0;
        int digits = 0;
        while (i < s.Length && char.IsAsciiDigit(s[i]))
        {
            v = checked((v * 10) + (s[i] - '0'));
            i++;
            digits++;
        }

        return digits == 0 ? throw new FormatException("no conversion could be performed") : sign * v;
    }

    /// <summary>
    /// 标记 <c>; PA_CHANGE:T{列} MM3MM:{%g} ACCEL:{整数} BR:{0|1} RC:{0|1} OV:{0|1}</c>（原版正则；MM3MM 须带小数点且其后有数字）。
    /// </summary>
    private static bool TryParseTag(string text, out Tag tag)
    {
        tag = default;
        string[] w = text.Split(' ');
        if (w.Length < 7 || w[0] != ";" || !w[1].StartsWith("PA_CHANGE:T", StringComparison.Ordinal)
            || !w[2].StartsWith("MM3MM:", StringComparison.Ordinal) || !w[3].StartsWith("ACCEL:", StringComparison.Ordinal)
            || !w[4].StartsWith("BR:", StringComparison.Ordinal) || !w[5].StartsWith("RC:", StringComparison.Ordinal) || !w[6].StartsWith("OV:", StringComparison.Ordinal))
        {
            return false;
        }

        string mm3 = w[2]["MM3MM:".Length..];
        int dot = mm3.IndexOf('.', StringComparison.Ordinal);
        if (dot < 0 || dot == mm3.Length - 1
            || !int.TryParse(w[1].AsSpan("PA_CHANGE:T".Length), NumberStyles.None, CultureInfo.InvariantCulture, out int index)
            || !double.TryParse(mm3, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double mm3PerMm)
            || !int.TryParse(w[3].AsSpan("ACCEL:".Length), NumberStyles.None, CultureInfo.InvariantCulture, out int accel)
            || !int.TryParse(w[4].AsSpan("BR:".Length), NumberStyles.None, CultureInfo.InvariantCulture, out int br)
            || !int.TryParse(w[5].AsSpan("RC:".Length), NumberStyles.None, CultureInfo.InvariantCulture, out _)
            || !int.TryParse(w[6].AsSpan("OV:".Length), NumberStyles.None, CultureInfo.InvariantCulture, out int ov))
        {
            return false;
        }

        tag = new Tag(index, mm3PerMm, accel, br != 0, ov > 0);
        return true;
    }

    private readonly record struct Tag(int Index, double Mm3PerMm, int Accel, bool Bridge, bool Overhang);
}
