using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using SlicerNet.Core.Validation.Data;

namespace SlicerNet.Core.GCode;

/// <summary>
/// 写出文本的行文法与状态机（自 <see cref="ExitOrderCheck"/> 抽出：W-1 与出口断言共用同一套文法）。
/// 认得的命令、白名单与模式跟踪见 <see cref="ExitOrderCheck"/>；本类另跟踪 XY 位置：绝对坐标下的 G0～G3 按给出的 X / Y 更新，
/// 认不出的命令、<c>T</c> 行、相对或未知坐标模式下的运动、裸 <c>G92</c> 与带 X / Y / Z 的 <c>G92</c> 之后 XY 未知。
/// 文法是本引擎写出文本的受支持子集：命令与参数以空白分隔、无行号。<b>不</b>声称与固件文法等价——参数粘连（<c>G92X0</c>）、行首行号（<c>N1 G92 X0</c>）等写法按认不出处理，由校验器拦截（X-STRUCTURE.7、X-BOUNDS.4）。
/// </summary>
internal static class GcodeTextParser
{
    /// <summary>
    /// 不移动、不改挤出量的命令（大写）：校验器数据文件的 nonmoving（含宏登记 A 类）去掉 <c>M221</c>（挤出倍率，改实际回抽量；<c>M221 S100</c> 由解析器认得）与 <c>G92</c>（由解析器按参数判）。
    /// </summary>
    internal static readonly Lazy<FrozenSet<string>> Neutral = new(() =>
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (string c in ValRulesData.LoadEmbedded().NonMovingCommands)
        {
            string u = c.ToUpperInvariant();
            if (u is not ("M221" or "G92"))
            {
                set.Add(u);
            }
        }

        return set.ToFrozenSet(StringComparer.Ordinal);
    });

    /// <summary>宏登记中 E 模式 / 坐标模式为 preserved 的命令（大写）：认不出的命令之后，只有这些不使模式变为未知。</summary>
    internal static readonly Lazy<(FrozenSet<string> ExtrudePreserved, FrozenSet<string> CoordPreserved)> Preserving = new(() =>
    {
        var e = new HashSet<string>(StringComparer.Ordinal);
        var c = new HashSet<string>(StringComparer.Ordinal);
        if (ValRulesData.LoadEmbedded().MacroEffectsRegistry is { } reg)
        {
            foreach (KeyValuePair<string, MacroBehavior> kv in reg)
            {
                if (kv.Value.ExtrudeMode == "preserved")
                {
                    e.Add(kv.Key.ToUpperInvariant());
                }

                if (kv.Value.CoordMode == "preserved")
                {
                    c.Add(kv.Key.ToUpperInvariant());
                }
            }
        }

        // 料架起挤宏的挤出模式（照原版，模板之后不再一律补写 M83）：成功路径由 SAVE_GCODE_STATE / RESTORE_GCODE_STATE 成对恢复，出错路径最多留下 M83，
        // 全部路径不引入 M82，写出器一直在 M83 下，宏后仍为 M83。坐标模式不在此放宽：出错暂停后续打时子宏的 G91 可能留下，写出器在宏之后没有 G90 / G91 时补写 G90。
        e.Add(Validation.State.Interpreter.PreExtrudeName);

        // 按固件建模的暂停（commands.firmware_pause，即 M600 → PAUSE）：PAUSE 以 SAVE_GCODE_STATE 保存、RESUME 以 RESTORE_GCODE_STATE 恢复两种模式
        // （u1-klipper pause_resume.py）；校验器对它同样不改模式（Interpreter.ApplyM）。原版暂停模板之后不补写 G90 / M83（Lix GCode.cpp，照原版）。
        foreach (string p in ValRulesData.LoadEmbedded().FirmwarePauseCommands)
        {
            e.Add(p.ToUpperInvariant());
            c.Add(p.ToUpperInvariant());
        }

        return (e.ToFrozenSet(StringComparer.Ordinal), c.ToFrozenSet(StringComparer.Ordinal));
    });

    internal enum LineKind
    {
        /// <summary>空行、注释、白名单内不动位置不改挤出量的命令。</summary>
        Neutral,
        Motion,
        Start,
        End,
        Tool,
        Unknown,
    }

    /// <summary>
    /// 一行的解析结果：运动行的 X / Y 是否出现、Z（mm，绝对）、E 的增量（mm）；认不出的附原因。
    /// <see cref="FromX"/> / <see cref="FromY"/> 与 <see cref="ToX"/> / <see cref="ToY"/> 为本行前后的 XY 位置（mm，绝对；未知为 null），<see cref="IsArc"/> 为 G2 / G3。
    /// </summary>
    internal readonly record struct Line(LineKind Kind, bool HasXy, decimal? Z, decimal? E, string? Why = null)
    {
        public decimal? FromX { get; init; }

        public decimal? FromY { get; init; }

        public decimal? ToX { get; init; }

        public decimal? ToY { get; init; }

        public bool IsArc { get; init; }

        /// <summary>圆弧的 I / J（mm，圆心相对起点；没有为 null）；<see cref="Ccw"/> 为 G3。</summary>
        public decimal? I { get; init; }

        public decimal? J { get; init; }

        public bool Ccw { get; init; }
    }

    /// <summary>解析时跟踪的状态：坐标模式、E 模式、E 坐标与 XY 位置（null 为未知）。</summary>
    internal struct State
    {
        public bool? AbsoluteXyz;
        public bool? RelativeE;
        public decimal? EPos;
        public decimal? X;
        public decimal? Y;

        /// <summary>
        /// 粘滞标记"坐标系失效"：出现过受支持文法内的裸 <c>G92</c> 或设 E 以外任一轴的 <c>G92</c>。粘连或带行号的写法不在本文法内、不置位，由校验器 StructureRule 与 BoundsRule 拦截。
        /// 一旦置位不再清除——之后的 <c>G90</c> 定位只让 XY 回到"已知"，坐标系偏移仍未知。只带 E 的 <c>G92</c> 不置位。
        /// </summary>
        public bool CoordinateSystemInvalid;
    }

    internal static Line[] ParseAll(IReadOnlyList<(int Index, string Text)> lines)
    {
        var parsed = new Line[lines.Count];
        var st = new State();
        for (int k = 0; k < lines.Count; k++)
        {
            parsed[k] = Parse(lines[k].Text, ref st);
        }

        return parsed;
    }

    private static readonly char[] Blanks = [' ', '\t'];

    internal static Line Parse(string text, ref State st) => Parse(text.AsSpan(), text, ref st);

    /// <summary>同上，读字符 span（写出流的行按 ASCII 解码进调用方的缓冲区，不为每行建字符串）；只有非运动行才建字符串走通用路径。</summary>
    internal static Line Parse(ReadOnlySpan<char> text, ref State st) => Parse(text, null, ref st);

    private static Line Parse(ReadOnlySpan<char> line, string? lineText, ref State st)
    {
        // 快路径：G0～G3 运动行按 span 切词，不分配；文法与下面的通用路径相同（切词同为按空格 / 制表符、去空项）。
        ReadOnlySpan<char> body = line;
        int semiAt = body.IndexOf(';');
        body = (semiAt >= 0 ? body[..semiAt] : body).Trim();
        int cmdEnd = body.IndexOfAny(' ', '\t');
        ReadOnlySpan<char> head = cmdEnd >= 0 ? body[..cmdEnd] : body;
        if (head.Length >= 2 && head[0] is 'G' or 'g' && IsDigits(head[1..])
            && int.TryParse(head[1..], NumberStyles.None, CultureInfo.InvariantCulture, out int fastG) && fastG <= 3)
        {
            return ParseMotion(cmdEnd >= 0 ? body[cmdEnd..] : [], fastG, ref st);
        }

        if (body.IsEmpty)
        {
            return new Line(LineKind.Neutral, false, null, null);
        }

        string text = lineText ?? line.ToString();
        int semi = text.IndexOf(';', StringComparison.Ordinal);
        string s = (semi >= 0 ? text[..semi] : text).Trim();
        if (s.Length == 0)
        {
            return new Line(LineKind.Neutral, false, null, null);
        }

        string[] tokens = s.Split(Blanks, StringSplitOptions.RemoveEmptyEntries);
        string cmd = tokens[0].ToUpperInvariant();
        switch (cmd)
        {
            case "EXCLUDE_OBJECT_START":
                return new Line(LineKind.Start, false, null, null);
            case "EXCLUDE_OBJECT_END":
                return new Line(LineKind.End, false, null, null);
            case "M82":
                st.RelativeE = false; // 只切换模式，不清 E 坐标
                return new Line(LineKind.Neutral, false, null, null);
            case "M83":
                st.RelativeE = true;
                return new Line(LineKind.Neutral, false, null, null);
            case "G90":
                st.AbsoluteXyz = true;
                return new Line(LineKind.Neutral, false, null, null);
            case "G17":
                // 选 XY 平面（螺旋抬升圆弧之前，照 Lix GCodeWriter.cpp）：不动、不改挤出量。
                return new Line(LineKind.Neutral, false, null, null);
            case "M221" when IsFactor100(tokens):
                // 倍率保持 100：不改挤出量（与换刀窗口闭清单、EAdvanceScan 同口径）。其余 M221 认不出。
                return new Line(LineKind.Neutral, false, null, null);
        }

        if (cmd.Length >= 2 && cmd[0] == 'T' && IsDigits(cmd.AsSpan(1)))
        {
            st.EPos = null; // 换刀模板不在本断言的区间内（T 行是区间终点）；之后的 E 坐标未知
            st.X = null;    // 换刀会移动工具头：之后 XY 未知
            st.Y = null;
            return new Line(LineKind.Tool, false, null, null);
        }

        if (cmd.Length >= 2 && cmd[0] == 'G' && IsDigits(cmd.AsSpan(1)))
        {
            int g = int.Parse(cmd.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture);
            if (g == 92)
            {
                return ParseG92(tokens, ref st);
            }

            if (g <= 3)
            {
                return ParseMotion(string.Join(' ', tokens, 1, tokens.Length - 1), g, ref st);
            }
        }

        if (Neutral.Value.Contains(cmd))
        {
            return new Line(LineKind.Neutral, false, null, null);
        }

        // 认不出：其后 E 坐标与 XY 位置未知；模式只在宏登记为 preserved 时保持（G91 使坐标为相对）。
        st.EPos = null;
        st.X = null;
        st.Y = null;
        if (cmd == "G91")
        {
            st.AbsoluteXyz = false;
        }
        else
        {
            (FrozenSet<string> ePreserved, FrozenSet<string> cPreserved) = Preserving.Value;
            if (!ePreserved.Contains(cmd))
            {
                st.RelativeE = null;
            }

            if (!cPreserved.Contains(cmd))
            {
                st.AbsoluteXyz = null;
            }
        }

        return Unknown("'" + tokens[0] + "' is not on the object-segment whitelist (G0-G3, G90, G92 E, M82/M83, val_rules nonmoving except M221 other than S100)");
    }

    /// <summary><c>M221</c> 只带一个 <c>S</c> 参数且值为 100。</summary>
    private static bool IsFactor100(string[] tokens) =>
        tokens.Length == 2 && tokens[1].Length > 1 && tokens[1][0] is 'S' or 's'
        && decimal.TryParse(tokens[1].AsSpan(1), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal v) && v == 100m;

    private static Line ParseMotion(ReadOnlySpan<char> args, int g, ref State st)
    {
        bool xy = false;
        decimal? z = null, e = null, x = null, y = null, ci = null, cj = null;
        decimal? fromX = st.X, fromY = st.Y;
        while (true)
        {
            args = args.TrimStart(" \t");
            if (args.IsEmpty)
            {
                break;
            }

            int end = args.IndexOfAny(' ', '\t');
            ReadOnlySpan<char> token = end >= 0 ? args[..end] : args;
            args = end >= 0 ? args[end..] : [];
            if (!TryWord(token, out char letter, out decimal value))
            {
                st.EPos = null;
                st.X = null;
                st.Y = null;
                return Unknown("parameter '" + token.ToString() + "' is not a letter followed by a number");
            }

            switch (letter)
            {
                case 'X':
                    xy = true;
                    x = value;
                    break;
                case 'Y':
                    xy = true;
                    y = value;
                    break;
                case 'Z':
                    z = value;
                    break;
                case 'E':
                    e = value;
                    break;
                case 'F':
                    break;
                case 'I' when g >= 2:
                    xy = true; // 圆弧
                    ci = value;
                    break;
                case 'J' when g >= 2:
                    xy = true;
                    cj = value;
                    break;
                case 'R' when g >= 2:
                    xy = true;
                    break;
                case 'P' when g >= 2:
                    break;     // 整圈数（螺旋抬升圆弧 P1）：不改终点
                default:
                    st.EPos = null;
                    st.X = null;
                    st.Y = null;
                    return Unknown("parameter '" + token.ToString() + "' is not one of X Y Z E F (I J R P for arcs)");
            }
        }

        if (st.AbsoluteXyz != true && (xy || z is not null || e is not null))
        {
            // 相对或未知坐标模式下 Z 的目标、E 的模式都不可确定（G91 时固件的 E 也按相对计）；XY 位置随之未知。
            st.EPos = null;
            st.X = null;
            st.Y = null;
            return Unknown(st.AbsoluteXyz is null ? "motion while the coordinate mode is unknown" : "motion in relative coordinates (G91)");
        }

        decimal? delta = null;
        if (e is decimal ev)
        {
            switch (st.RelativeE)
            {
                case true:
                    delta = ev;
                    st.EPos = st.EPos + ev; // 相对模式同样累加已知坐标；未知仍未知
                    break;
                case false when st.EPos is decimal p:
                    delta = ev - p;
                    st.EPos = ev;
                    break;
                default:
                    st.X = x ?? st.X;
                    st.Y = y ?? st.Y;
                    return Unknown("E move while the E mode or the absolute E position is unknown");
            }
        }

        // 圆弧（G2 / G3）的终点同样由 X / Y 给出；未给出的轴保持原位。
        if (x is decimal nx)
        {
            st.X = nx;
        }

        if (y is decimal ny)
        {
            st.Y = ny;
        }

        return new Line(LineKind.Motion, xy, z, delta) { FromX = fromX, FromY = fromY, ToX = st.X, ToY = st.Y, IsArc = g >= 2, I = ci, J = cj, Ccw = g == 3 };
    }

    /// <summary>只带 E 的 <c>G92</c> 设 E 坐标；裸 <c>G92</c>（固件重置全部坐标）与带 X / Y / Z 的一律认不出。</summary>
    private static Line ParseG92(string[] tokens, ref State st)
    {
        if (tokens.Length == 1)
        {
            st.EPos = null;
            st.X = null;
            st.Y = null;
            st.CoordinateSystemInvalid = true;
            return Unknown("bare G92 resets every axis");
        }

        decimal? e = null;
        for (int t = 1; t < tokens.Length; t++)
        {
            if (!TryWord(tokens[t], out char letter, out decimal value) || letter != 'E')
            {
                st.EPos = null;
                st.X = null;
                st.Y = null;
                st.CoordinateSystemInvalid = true;
                return Unknown("G92 sets something other than E ('" + tokens[t] + "')");
            }

            e = value;
        }

        st.EPos = e;
        return new Line(LineKind.Neutral, false, null, null);
    }

    private static Line Unknown(string why) => new(LineKind.Unknown, false, null, null, why);

    /// <summary>参数字：一个字母（不分大小写）紧跟一个十进制数（可带符号，可省略整数或小数部分之一）。</summary>
    private static bool TryWord(string token, out char letter, out decimal value) => TryWord(token.AsSpan(), out letter, out value);

    private static bool TryWord(ReadOnlySpan<char> token, out char letter, out decimal value)
    {
        letter = char.ToUpperInvariant(token[0]);
        value = 0;
        if (token.Length < 2 || !char.IsAsciiLetter(token[0]))
        {
            return false;
        }

        ReadOnlySpan<char> n = token[1..];
        int i = n[0] is '-' or '+' ? 1 : 0;
        int digits = 0, dots = 0;
        for (int j = i; j < n.Length; j++)
        {
            if (char.IsAsciiDigit(n[j]))
            {
                digits++;
            }
            else if (n[j] == '.')
            {
                dots++;
            }
            else
            {
                return false;
            }
        }

        return digits > 0 && dots <= 1 && decimal.TryParse(n, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value);
    }

    private static bool IsDigits(ReadOnlySpan<char> s)
    {
        foreach (char c in s)
        {
            if (c is < '0' or > '9')
            {
                return false;
            }
        }

        return s.Length > 0;
    }
}
