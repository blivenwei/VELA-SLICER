using System;
using System.Collections.Generic;
using System.Text;
using SlicerNet.Core.GCode;
using SlicerNet.Core.Pipeline.Warnings;

namespace SlicerNet.Core.Estimate;

/// <summary>P9 插入行的文法白名单。与写出代码分开放，自检不复用写出的格式化函数。</summary>
internal static class AssemblyGrammar
{
    /// <summary>尾部统计段各行的行名，依次（<c>total filament change</c> 可省）。</summary>
    public static readonly string[] TailNames =
    [
        "; filament used [mm] = ",
        "; filament used [cm3] = ",
        "; filament used [g] = ",
        "; filament cost = ",
        "; total filament used [g] = ",
        "; total filament cost = ",
        "; total filament change = ",
        "; total layers count = ",
        "; estimated printing time (normal mode) = ",
        "; estimated first layer printing time (normal mode) = ",
    ];

    public static bool IsM73(ReadOnlySpan<byte> text) =>
        text.Length >= 3 && (text[0] | 0x20) == 'm' && text[1] == '7' && text[2] == '3' && (text.Length == 3 || text[3] == ' ' || text[3] == ';');

    /// <summary><c>^M73 C(0|[1-9][0-9]*|[0-9]+\.[0-9]{2})$</c>（到下一次停顿的分钟数，<see cref="StopPlan"/>）。</summary>
    public static bool IsM73Stop(string line) =>
        line.StartsWith("M73 C", StringComparison.Ordinal) && System.Text.RegularExpressions.Regex.IsMatch(line, "^M73 C(0|[1-9][0-9]*|[0-9]+\\.[0-9]{2})$");

    /// <summary><c>^M73 P(0|[1-9][0-9]?|100) R(0|[1-9][0-9]*)$</c>，解析出 (P, R)。</summary>
    public static bool TryM73(string line, out int p, out long r)
    {
        p = 0;
        r = 0;
        if (!line.StartsWith("M73 P", StringComparison.Ordinal))
        {
            return false;
        }

        int sp = line.IndexOf(" R", 5, StringComparison.Ordinal);
        if (sp < 0 || !Natural(line.AsSpan(5, sp - 5), 3, out long pv) || pv > 100 || !Natural(line.AsSpan(sp + 2), 18, out r))
        {
            return false;
        }

        p = (int)pv;
        return true;
    }

    /// <summary>尾部第 <paramref name="index"/> 个行名之后的值文法：向量（f2，逗号 + 空格）、f2、整数或时长。</summary>
    public static bool TailValue(int index, ReadOnlySpan<char> v) => index switch
    {
        <= 3 => Vector(v),
        4 or 5 => F2(v),
        6 or 7 => Natural(v, 18, out _),
        _ => DurationText(v),
    };

    public static bool Natural(ReadOnlySpan<char> s, int maxDigits, out long value)
    {
        value = 0;
        if (s.Length == 0 || s.Length > maxDigits || (s.Length > 1 && s[0] == '0'))
        {
            return false;
        }

        foreach (char c in s)
        {
            if (c < '0' || c > '9')
            {
                return false;
            }

            value = (value * 10) + (c - '0');
        }

        return true;
    }

    private static bool F2(ReadOnlySpan<char> s)
    {
        int dot = s.IndexOf('.');
        return dot > 0 && s.Length - dot == 3 && Natural(s[..dot], 18, out _) && char.IsAsciiDigit(s[dot + 1]) && char.IsAsciiDigit(s[dot + 2]);
    }

    private static bool Vector(ReadOnlySpan<char> s)
    {
        while (true)
        {
            int comma = s.IndexOf(", ");
            if (comma < 0)
            {
                return F2(s);
            }

            if (!F2(s[..comma]))
            {
                return false;
            }

            s = s[(comma + 2)..];
        }
    }

    private static bool DurationText(ReadOnlySpan<char> s)
    {
        // 不超过 1 秒时写定点 6 位小数加 s（照原版 get_time_dhms）：此前本检查不认，开打模板为空时首层时长写成 0.355000s 即误判为内部错误。
        int dot = s.IndexOf('.');
        if (dot > 0 && s.Length == dot + 8 && s[^1] == 's')
        {
            foreach (char c in s[..dot])
            {
                if (!char.IsAsciiDigit(c))
                {
                    return false;
                }
            }

            foreach (char c in s[(dot + 1)..^1])
            {
                if (!char.IsAsciiDigit(c))
                {
                    return false;
                }
            }

            return true;
        }

        // [Nd ][Nh ][Nm ]Ns
        ReadOnlySpan<char> units = "dhm";
        int u = 0;
        while (true)
        {
            int i = 0;
            while (i < s.Length && char.IsAsciiDigit(s[i]))
            {
                i++;
            }

            if (i == 0 || i >= s.Length)
            {
                return false;
            }

            char unit = s[i];
            if (unit == 's')
            {
                return i + 1 == s.Length;
            }

            int pos = units[u..].IndexOf(unit);
            if (pos < 0 || i + 1 >= s.Length || s[i + 1] != ' ')
            {
                return false;
            }

            u += pos + 1;
            s = s[(i + 2)..];
        }
    }
}

/// <summary>
/// 出口自检：按记录的位置剔除插入行（不按文字匹配），插入行与尾部统计段过文法白名单，<c>M73</c> 的前一行须是宿主行或锚点，
/// 剔除后与 <see cref="StreamReference"/> 的对照文本逐字节相同，<see cref="LineMap"/> 逐条指向原指令。任一项不成立即内部错误。
/// </summary>
internal static class AssemblyCheck
{
    public static void Run(byte[] bytes, AssemblyRecord record, GcStream stream, LineMap lineMap)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(lineMap);
        List<(int Start, int Length)> lines = Split(bytes);
        string Text(long line) => Encoding.UTF8.GetString(bytes, lines[(int)line - 1].Start, lines[(int)line - 1].Length);

        // LineMap 与宿主行
        if (lineMap.Count != stream.Lines.Count)
        {
            throw Fail("LineMap size");
        }

        var motionHost = new HashSet<long>();
        for (int i = 0; i < stream.Lines.Count; i++)
        {
            if (stream.Lines[i].Dropped)
            {
                continue; // 未写出的行（风扇重排、螺旋后处理删去）没有物理行，LineMap 取之前最近写出的行；范围在下面单独核对
            }

            long ln = lineMap.LineOf(i);
            if (ln < 1 || ln > lines.Count || !bytes.AsSpan(lines[(int)ln - 1].Start, lines[(int)ln - 1].Length).SequenceEqual(stream.Lines[i].Text))
            {
                throw Fail("LineMap entry " + i + " does not point at its command");
            }

            if (stream.Lines[i].IsMotion)
            {
                motionHost.Add(ln);
            }
        }

        // 未写出的行：行号须落在前一条写出的命令（含其后的插入行与附属行）与后一条写出的命令之间（不含后者），且在文件内。
        long prevWritten = 0;
        for (int i = 0; i < stream.Lines.Count; i++)
        {
            long ln = lineMap.LineOf(i);
            if (!stream.Lines[i].Dropped)
            {
                prevWritten = ln;
                continue;
            }

            long nextWritten = lines.Count + 1;
            for (int j = i + 1; j < stream.Lines.Count; j++)
            {
                if (!stream.Lines[j].Dropped)
                {
                    nextWritten = lineMap.LineOf(j);
                    break;
                }
            }

            if (ln < Math.Max(1, prevWritten) || ln >= nextWritten || ln > lines.Count)
            {
                throw Fail("LineMap entry " + i + " of an unwritten command points outside its neighbours");
            }
        }

        // M73：白名单、单调、首末、位置（第 2、4 项）
        IReadOnlyList<long> m73 = record.M73Lines;
        if (record.M73Disabled ? m73.Count != 0 : m73.Count < 2)
        {
            throw Fail(record.M73Disabled ? "M73 lines inserted although disable_m73 is set" : "fewer than two inserted M73 lines");
        }

        int lastP = -1;
        long lastR = long.MaxValue;
        for (int j = 0; j < m73.Count; j++)
        {
            long ln = m73[j];
            if (ln < 2 || ln >= lines.Count || !AssemblyGrammar.TryM73(Text(ln), out int pp, out long rr))
            {
                throw Fail("inserted M73 at line " + ln + " is malformed");
            }

            if (pp < lastP || rr > lastR || (j > 0 && ln <= m73[j - 1]))
            {
                throw Fail("M73 P decreases or R increases at line " + ln);
            }

            lastP = pp;
            lastR = rr;
            string before = Text(ln - 1);
            bool ok = j switch
            {
                0 => pp == 0 && (before.StartsWith("EXCLUDE_OBJECT_DEFINE ", StringComparison.Ordinal) || before == "; EXECUTABLE_BLOCK_START"),
                _ when j == m73.Count - 1 => Text(ln) == "M73 P100 R0" && Text(ln + 1) == "; EXECUTABLE_BLOCK_END",
                _ => motionHost.Contains(ln - 1),
            };
            if (!ok)
            {
                throw Fail("M73 at line " + ln + " is not placed after a motion host or its anchor");
            }
        }

        // M73 C：文法；前一行是运动宿主行或刚插入的 M73 P。
        var mainSet = new HashSet<long>(m73);
        for (int j = 0; j < record.StopLines.Count; j++)
        {
            long ln = record.StopLines[j];
            if (ln < 2 || ln >= lines.Count || !AssemblyGrammar.IsM73Stop(Text(ln)) || (j > 0 && ln <= record.StopLines[j - 1]))
            {
                throw Fail("inserted M73 C at line " + ln + " is malformed");
            }

            if (!motionHost.Contains(ln - 1) && !mainSet.Contains(ln - 1))
            {
                throw Fail("M73 C at line " + ln + " is not placed after a motion host or an inserted M73");
            }
        }

        // 尾部统计段：从记录的首行起依次是行名表中的行，最后恰好两个空行。
        long t = record.TailStart;
        int name = 0;
        while (t <= lines.Count && Text(t).Length > 0)
        {
            string l = Text(t);
            while (name < AssemblyGrammar.TailNames.Length && !l.StartsWith(AssemblyGrammar.TailNames[name], StringComparison.Ordinal))
            {
                if (name != 6)
                {
                    throw Fail("tail line " + t + " is not the expected statistics line");
                }

                name++;   // total filament change 可省
            }

            if (name >= AssemblyGrammar.TailNames.Length || !AssemblyGrammar.TailValue(name, l.AsSpan(AssemblyGrammar.TailNames[name].Length)))
            {
                throw Fail("tail line " + t + " is malformed: " + l);
            }

            name++;
            t++;
        }

        if (name != AssemblyGrammar.TailNames.Length || t + 1 != lines.Count || Text(t).Length != 0 || Text(t + 1).Length != 0)
        {
            throw Fail("tail is incomplete or not followed by exactly two empty lines");
        }

        // 第 1、5 项：按记录剔除后与独立对照文本逐字节相同
        var skip = new HashSet<long>(m73);
        skip.UnionWith(record.StopLines);
        var stripped = new List<byte>(bytes.Length);
        for (long ln = 1; ln < record.TailStart; ln++)
        {
            if (skip.Contains(ln))
            {
                continue;
            }

            stripped.AddRange(bytes.AsSpan(lines[(int)ln - 1].Start, lines[(int)ln - 1].Length).ToArray());
            stripped.Add((byte)'\n');
        }

        if (!stripped.ToArray().AsSpan().SequenceEqual(StreamReference.Render(stream)))
        {
            throw Fail("final G-code without the inserted lines differs from the command stream");
        }
    }

    /// <summary>按 LF 切行（每行不含 LF）；文件必须以 LF 结束。</summary>
    private static List<(int Start, int Length)> Split(byte[] bytes)
    {
        int count = 0;
        foreach (byte b in bytes)
        {
            if (b == (byte)'\n')
            {
                count++;
            }
        }

        var lines = new List<(int, int)>(count);
        int start = 0;
        for (int i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] == (byte)'\n')
            {
                lines.Add((start, i - start));
                start = i + 1;
            }
        }

        if (start != bytes.Length)
        {
            throw Fail("final G-code does not end with LF");
        }

        return lines;
    }

    private static InvalidOperationException Fail(string message) => new("P9 exit check failed: " + message);
}
