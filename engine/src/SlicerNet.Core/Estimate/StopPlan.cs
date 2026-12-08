using System;
using System.Collections.Generic;
using System.Globalization;
using SlicerNet.Core.GCode;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.Estimate;

/// <summary>
/// <c>M73 C</c>：到下一次打印停顿（<c>;PAUSE_PRINT</c> / <c>;COLOR_CHANGE</c>）的剩余分钟数，照原版 <c>GCodeProcessor</c>〔Lix
/// <c>GCode/GCodeProcessor.cpp</c>；停顿时刻取停顿前最后一条运动行的累计时间〕，
/// 下一次停顿按行序取（<see cref="NextStop"/>）：时刻为单精度；整分钟大于 0 时写整数，变化才写；降到 0 分钟时只在该停顿的最后一段写（最后一次写 <c>C0</c>，其余两位小数）。
/// <c>disable_m73</c> 时整数行不写、小数行照写（原版同）。S7 打开时数值照 U1-TCO 定稿改写〔RC1 <c>TimeExport.cpp</c>〕：按固件口径取该行之前与其后第一次停顿的时刻；其后没有停顿的不改。
/// </summary>
internal sealed class StopPlan
{
    private readonly (int Line, bool InAfter, float Elapsed, double Shown)[] _stops;
    private readonly int[] _motion;
    private readonly int[] _motionOrdinal;
    private readonly float[] _motionElapsed;
    private readonly double[] _motionShown;
    private readonly bool _rewrite;
    private int _lastExported;

    private StopPlan((int, bool, float, double)[] stops, int[] motion, int[] motionOrdinal, float[] motionElapsed, double[] motionShown, bool rewrite, int lastExported)
    {
        _stops = stops;
        _motion = motion;
        _motionOrdinal = motionOrdinal;
        _motionElapsed = motionElapsed;
        _motionShown = motionShown;
        _rewrite = rewrite;
        _lastExported = lastExported;
    }

    public static StopPlan Of(GcStream stream, int[] firstK, TimeResult time, TimeResult shown)
    {
        var stops = new List<(int, bool, float, double)>();
        var motion = new List<int>();
        var ordinal = new int[stream.Lines.Count];
        var elapsed = new List<float>();
        var shownAt = new List<double>();
        float lastT = 0f;
        double lastS = 0;
        for (int i = 0; i < stream.Lines.Count; i++)
        {
            GcStreamLine l = stream.Lines[i];
            if (IsStop(l.Text))
            {
                stops.Add((i, false, lastT, lastS));
            }

            ordinal[i] = -1;
            if (l.IsMotion)
            {
                int k = firstK[i];
                lastT = (float)time.ElapsedAfter[k];
                lastS = shown.ElapsedAfter[k];
                ordinal[i] = motion.Count;
                motion.Add(i);
                elapsed.Add(lastT);
                shownAt.Add(lastS);
            }

            for (int a = 0; a < l.After.Count; a++)
            {
                if (IsStop(l.After[a]))
                {
                    stops.Add((i, true, lastT, lastS));
                }
                else if (l.IsMotion && a <= l.SplitAfter && GcStreamLine.IsPieceText(l.After[a]))
                {
                    // 拆分行的后续段（风扇重排、压力均衡）：停顿时刻取到原行末段为止
                    int k = firstK[i] + 1 + a;
                    lastT = (float)time.ElapsedAfter[k];
                    lastS = shown.ElapsedAfter[k];
                }
            }
        }

        return new StopPlan([.. stops], [.. motion], ordinal, [.. elapsed], [.. shownAt], !ReferenceEquals(time, shown), Minutes((float)time.Total));
    }

    /// <summary>首行 <c>M73 P0</c> 之后（流下标 <paramref name="line"/>）的 <c>M73 C</c>；没有停顿时 null。</summary>
    public string? AtHeader(int line, bool disabled)
    {
        if (_stops.Length == 0)
        {
            return null;
        }

        int toExport = Minutes(_stops[0].Elapsed);
        _lastExported = toExport;
        return disabled ? null : Rewrite(line, ShownBefore(line), Int(toExport));
    }

    /// <summary>运动行 <paramref name="line"/>（其后已写 <c>M73 P</c> 时在它之后）的 <c>M73 C</c>；不写时 null。</summary>
    public string? AtMotion(int line, bool disabled)
    {
        if (_stops.Length == 0)
        {
            return null;
        }

        int m = _motionOrdinal[line];
        float cur = _motionElapsed[m];
        int s = NextStop(m);
        if (s >= _stops.Length)
        {
            return null;
        }

        int toExport = Minutes(_stops[s].Elapsed - cur);
        if (toExport == _lastExported)
        {
            return null;
        }

        if (toExport > 0)
        {
            _lastExported = toExport;
            return disabled ? null : Rewrite(line, _motionShown[m], Int(toExport));
        }

        bool isLast = m + 1 >= _motion.Length;
        if (!isLast)
        {
            float next = _motionElapsed[m + 1];
            isLast = NextStop(m + 1) != s;
            string now = Fixed2(LastMinute(_stops[s].Elapsed - cur));
            string after = Fixed2(LastMinute(_stops[s].Elapsed - next));
            isLast |= double.Parse(now, CultureInfo.InvariantCulture) > 0 && double.Parse(after, CultureInfo.InvariantCulture) == 0;
        }

        if (!isLast)
        {
            return null;
        }

        _lastExported = toExport;
        if (s == _stops.Length - 1)
        {
            return disabled ? null : Rewrite(line, _motionShown[m], Int(toExport));
        }

        return Rewrite(line, _motionShown[m], "M73 C" + Fixed2(LastMinute(_stops[s].Elapsed - cur)));   // 原版小数行不看 disable_m73
    }

    /// <summary>〔Lix GCodeProcessor.cpp；RC1 TimeExport.cpp〕</summary>
    internal static bool IsStop(ReadOnlySpan<byte> text) =>
        text.StartsWith(";PAUSE_PRINT"u8) || text.StartsWith(";COLOR_CHANGE"u8);

    /// <summary>S7：按固件口径改写数值〔TimeExport.cpp〕。<paramref name="line"/> 之后第一次停顿；没有时保留原版的写法。</summary>
    private string Rewrite(int line, double shownBefore, string orca)
    {
        if (!_rewrite)
        {
            return orca;
        }

        foreach ((int stopLine, bool inAfter, float _, double stopShown) in _stops)
        {
            if (stopLine > line || (stopLine == line && inAfter))
            {
                double left = Math.Max(0, stopShown - shownBefore);
                int m = (int)((Math.Max(0, left) + 0.5) / 60);
                return "M73 C" + (m > 0 ? m.ToString(CultureInfo.InvariantCulture) : Fixed2(left / 60));
            }
        }

        return orca;
    }

    private double ShownBefore(int line)
    {
        double t = 0;
        for (int m = 0; m < _motion.Length && _motion[m] <= line; m++)
        {
            t = _motionShown[m];
        }

        return t;
    }

    /// <summary>第 <paramref name="m"/> 条运动行之后的第一次停顿（按行序）。原版按时刻取第一个晚于本行的停顿（<c>upper_bound</c>），对照参照引擎输出，停顿前最后几条运动行仍指向本次停顿，按行序取与之相同。</summary>
    private int NextStop(int m)
    {
        int line = _motion[m];
        int s = 0;
        while (s < _stops.Length && !(_stops[s].Line > line || (_stops[s].Line == line && _stops[s].InAfter)))
        {
            s++;
        }

        return s;
    }

    private static string Int(int minutes) => "M73 C" + minutes.ToString(CultureInfo.InvariantCulture);

    /// <summary>原版 <c>time_in_minutes</c>：单精度 ⌊(t + 0.5) / 60⌋。</summary>
    private static int Minutes(float seconds) => (int)((seconds + 0.5f) / 60.0f);

    private static float LastMinute(float seconds) => seconds / 60.0f;

    /// <summary>原版 <c>float_to_string_decimal_point(time, 2)</c>：定点两位（精确十进制值取整）。</summary>
    private static string Fixed2(double value)
    {
        Span<byte> buffer = stackalloc byte[NumberFormatter.MaxExactLength];
        int n = NumberFormatter.FormatDoubleExact(value, 2, buffer, new NumberFormatOptions(false));
        return System.Text.Encoding.ASCII.GetString(buffer[..n]);
    }
}
