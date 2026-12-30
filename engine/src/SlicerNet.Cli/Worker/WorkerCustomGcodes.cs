using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;

namespace SlicerNet.Cli.Worker;

/// <summary>
/// R0 应答的 <c>customGcodes</c>〔照 RC2 <c>orca_bridge.cpp</c>：<c>GCodeProcessorResult::custom_gcode_per_print_z</c>，
/// 每项 <c>{type, color, extruder, printZ}</c>，nlohmann 对象按键名排序写出，C# Worker 原样转发〕。
/// 原版由 G-code 处理器读出件时收集，本类照它读同一份出件〔照 Lix <c>GCodeProcessor.cpp</c>〕：
/// <list type="bullet">
/// <item>注释 <c>;PAUSE_PRINT</c>：类型 1（PausePrint）；<c>;CUSTOM_GCODE</c>：类型 4（Custom），颜色空串。模板与换色在写出器里都落到
/// <c>;CUSTOM_GCODE</c>（原版换色分支在 <c>#if 0</c> 中），所以不会出现 <c>;COLOR_CHANGE</c>，不处理。</item>
/// <item><c>extruder</c> 为当前耗材号 + 1：<c>T&lt;n&gt;</c> 且 n 小于耗材数时换为 n，起始为 0。</item>
/// <item><c>printZ</c> 先记标记时的 Z 终点（双精度）；其后第一条挤出移动（E 增、XY 动、不在 <c>;WIPE_START</c>…<c>;WIPE_END</c> 内）
/// 时改为上一个移动顶点的 Z（Z 终点减 <c>z_offset</c>，单精度，<c>OptionsZCorrector::update</c>）；
/// 后一个标记接替前一个的待改（<c>set</c>）。</item>
/// <item>位置：G0–G3 各轴按单精度读、乘单位系数，绝对时加原点、相对时加起点（E 另受 M82 / M83）；G28 带的轴或不带轴时全部归零；
/// G90 / G91；G20 / G21；G92 改 XYZ 原点、E 直接置值，不带轴时原点取当前位置。</item>
/// </list>
/// </summary>
internal static class WorkerCustomGcodes
{
    private const float InchesToMm = 25.4f;

    /// <summary>写出 <c>customGcodes</c> 数组；出件读不出时为空数组（同原版没有条目）。</summary>
    public static void Write(Utf8JsonWriter w, string gcodePath, int filamentCount, double zOffset)
    {
        w.WriteStartArray("customGcodes");
        List<(int Type, int Extruder, double PrintZ)> items;
        try
        {
            items = Read(gcodePath, filamentCount, zOffset);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            items = [];
        }

        foreach ((int type, int extruder, double printZ) in items)
        {
            w.WriteStartObject();
            w.WriteString("color", string.Empty);
            w.WriteNumber("extruder", extruder);
            w.WriteNumber("printZ", printZ);
            w.WriteNumber("type", type);
            w.WriteEndObject();
        }

        w.WriteEndArray();
    }

    /// <summary>
    /// 流中是否出现 <c>;PAUSE_PRINT</c> 或 <c>;CUSTOM_GCODE</c> 的字节序列（不论在行内何处；标记行是它的特例，所以不出现即没有标记行）。
    /// 出件按 UTF-8 读，ASCII 字节不会出现在多字节序列里，按字节找与按字符找等价。每次读 <paramref name="bufferSize"/> 字节，相邻两块之间留"最长标记减一"的重叠。
    /// </summary>
    internal static bool HasMarker(Stream stream, int bufferSize)
    {
        ReadOnlySpan<byte> pause = ";PAUSE_PRINT"u8;
        ReadOnlySpan<byte> custom = ";CUSTOM_GCODE"u8;
        int keep = Math.Max(pause.Length, custom.Length) - 1;
        byte[] buffer = new byte[Math.Max(bufferSize, 1) + keep];
        int have = 0;
        while (true)
        {
            int n = stream.Read(buffer, have, buffer.Length - have);
            if (n <= 0)
            {
                return false;
            }

            ReadOnlySpan<byte> window = buffer.AsSpan(0, have + n);
            if (window.IndexOf(pause) >= 0 || window.IndexOf(custom) >= 0)
            {
                return true;
            }

            int tail = Math.Min(keep, window.Length);
            window[^tail..].CopyTo(buffer);
            have = tail;
        }
    }

    internal static List<(int Type, int Extruder, double PrintZ)> Read(string gcodePath, int filamentCount, double zOffset)
    {
        var items = new List<(int Type, int Extruder, double PrintZ)>();
        if (!File.Exists(gcodePath))
        {
            return items;
        }

        // 条目只在标记行产生。两个标记的字节序列在全文都不出现时（绝大多数出件）结果必为空，不必逐行读位置（D-PERF-014）。
        using (var probe = new FileStream(gcodePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan))
        {
            if (!HasMarker(probe, 1 << 20))
            {
                return items;
            }
        }

        bool relative = false, relativeE = false, wiping = false;
        float scale = 1.0f;
        double[] pos = new double[4], origin = new double[4]; // X Y Z E
        int filament = 0;
        int? pending = null;
        using var reader = new StreamReader(gcodePath, System.Text.Encoding.UTF8, false, 1 << 16);
        while (reader.ReadLine() is { } raw)
        {
            // 标记只认行首的注释行（原版 process_gcode_line：没有命令、原文以 ; 开头且长于 2，其后原文即标记）。
            if (raw.Length > 2 && raw[0] == ';')
            {
                ReadOnlySpan<char> comment = raw.AsSpan(1);
                if (comment.StartsWith("WIPE_START", StringComparison.Ordinal))
                {
                    wiping = true;
                }
                else if (comment.StartsWith("WIPE_END", StringComparison.Ordinal))
                {
                    wiping = false;
                }
                else if (comment.SequenceEqual("PAUSE_PRINT") || comment.SequenceEqual("CUSTOM_GCODE"))
                {
                    items.Add((comment[0] == 'P' ? 1 : 4, filament + 1, pos[2]));
                    pending = items.Count - 1;
                }

                continue;
            }

            ReadOnlySpan<char> line = raw.AsSpan().Trim();
            int semicolon = line.IndexOf(';');
            if (semicolon >= 0)
            {
                line = line[..semicolon].TrimEnd();
            }

            if (line.Length < 2)
            {
                continue;
            }

            int space = line.IndexOfAny(' ', '\t');
            ReadOnlySpan<char> cmd = space < 0 ? line : line[..space];
            ReadOnlySpan<char> args = space < 0 ? [] : line[(space + 1)..];
            char letter = char.ToUpperInvariant(cmd[0]);
            if (letter == 'T')
            {
                if (uint.TryParse(cmd[1..], NumberStyles.None, CultureInfo.InvariantCulture, out uint id) && id <= 254 && id < filamentCount)
                {
                    filament = (int)id;
                }

                continue;
            }

            if ((letter != 'G' && letter != 'M') || !int.TryParse(cmd[1..], NumberStyles.None, CultureInfo.InvariantCulture, out int n))
            {
                continue;
            }

            if (letter == 'M')
            {
                relativeE = n == 83 || (n != 82 && relativeE);
                continue;
            }

            switch (n)
            {
                case 0 or 1:
                    Move(args, false);
                    break;
                case 2 or 3:
                    // 原版 process_G2_G3：没有 R 也没有 I / J、R 读不成或为 0、I / J 读不成时整行不处理；否则分段走圆弧，各段都在 XY 上移动
                    // （整圆的终点与起点重合也是）。
                    bool r = Has(args, 'R');
                    if (r ? Axis(args, 'R') is not (float and not 0f)
                        : (!Has(args, 'I') && !Has(args, 'J')) || (Has(args, 'I') && Axis(args, 'I') is null) || (Has(args, 'J') && Axis(args, 'J') is null))
                    {
                        break;
                    }

                    Move(args, false, arc: true);
                    break;
                case 28:
                    // 原版改写为 G1 X0 / Y0 / Z0（不带轴时三轴都写）再按 G1 处理。
                    bool all = !Has(args, 'X') && !Has(args, 'Y') && !Has(args, 'Z');
                    Move(args, true, all: all);
                    break;
                case 90:
                    relative = false;
                    break;
                case 91:
                    relative = true;
                    break;
                case 20:
                    scale = InchesToMm;
                    break;
                case 21:
                    scale = 1.0f;
                    break;
                case 92:
                    bool any = false;
                    for (int a = 0; a < 3; a++)
                    {
                        if (Axis(args, "XYZ"[a]) is float o)
                        {
                            origin[a] = pos[a] - o * scale;
                            any = true;
                        }
                    }

                    if (Axis(args, 'E') is float e)
                    {
                        pos[3] = e * scale;
                        any = true;
                    }

                    if (!any && !HasUnknown(args))
                    {
                        Array.Copy(pos, origin, 4);
                    }

                    break;
            }
        }

        return items;

        void Move(ReadOnlySpan<char> args, bool home, bool all = false, bool arc = false)
        {
            Span<double> next = stackalloc double[4];
            for (int a = 0; a < 4; a++)
            {
                bool rel = relative || (a == 3 && relativeE);
                float? v = home ? (a < 3 && (all || Has(args, "XYZ"[a])) ? 0f : null) : Axis(args, "XYZE"[a]);
                next[a] = v is float f ? (rel ? pos[a] + f * scale : origin[a] + f * scale) : pos[a];
            }

            bool extrude = !wiping && next[3] - pos[3] > 0 && (arc || next[0] - pos[0] != 0 || next[1] - pos[1] != 0);
            if (extrude && pending is int k)
            {
                items[k] = (items[k].Type, items[k].Extruder, (float)(pos[2] - zOffset));
                pending = null;
            }

            next.CopyTo(pos);
        }
    }

    /// <summary>参数里该轴的值（单精度，同 GCodeReader）；没有或读不成时 null。</summary>
    private static float? Axis(ReadOnlySpan<char> args, char axis)
    {
        foreach (Range r in args.SplitAny(' ', '\t'))
        {
            ReadOnlySpan<char> word = args[r];
            if (word.Length > 1 && char.ToUpperInvariant(word[0]) == axis
                && float.TryParse(word[1..], NumberStyles.Float, CultureInfo.InvariantCulture, out float value))
            {
                return value;
            }
        }

        return null;
    }

    private static bool Has(ReadOnlySpan<char> args, char axis)
    {
        foreach (Range r in args.SplitAny(' ', '\t'))
        {
            ReadOnlySpan<char> word = args[r];
            if (word.Length > 0 && char.ToUpperInvariant(word[0]) == axis)
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasUnknown(ReadOnlySpan<char> args)
    {
        foreach (Range r in args.SplitAny(' ', '\t'))
        {
            ReadOnlySpan<char> word = args[r];
            if (word.Length > 0 && !"XYZE".Contains(char.ToUpperInvariant(word[0]), StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
