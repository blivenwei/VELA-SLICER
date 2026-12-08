using System;
using System.Collections.Generic;
using System.Globalization;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.Macro;

/// <summary>
/// Motion facts of an expanded template text for H_max: the highest end Z of an extruding move whose Z is determinable, whether some
/// extruding move has an undeterminable Z,
/// the text's Z upper bound (null when nothing bounds it), and the exit Z (null when unknown). <see cref="ExitAbsoluteXyz"/> / <see
/// cref="ExitRelativeE"/> are the positioning
/// modes after the last line: the writer restores G90 / M83 only when the text left them changed. A moving macro after the last
/// G90/G91 makes the XYZ mode unknown, reported as false so that the writer restores G90.
/// </summary>
public sealed record TemplateMotionResult(
    long? MaxExtrudingZNm, bool HasUndeterminableExtrusion, long? TextZUpperBoundNm, long? ExitZNm, bool ExitAbsoluteXyz, bool ExitRelativeE);

/// <summary>
/// The writer's static Z prediction for change_filament_gcode before evaluation (F1–F7): <see cref="Determinable"/> is false when no T
/// line exists or anything before it is
/// undeterminable; the writer then takes ΔZ_tpl = 0. When <see cref="AbsoluteZNm"/> is set, the last absolute Z wins and <see
/// cref="RelativeAfterAbsoluteNm"/> is the relative change after it;
/// otherwise <see cref="RelativeNm"/> is the sum of relative Z changes. Where an undeterminable condition forks the scan, both sums
/// are the minimum over the branches (F4).
/// </summary>
public sealed record PreToolChangeZ(bool Determinable, long RelativeNm, long? AbsoluteZNm, long RelativeAfterAbsoluteNm);

/// <summary>Result of <see cref="TemplateMotion.ZAtFirstTool"/>: whether a T command exists, and Z at it (null = not determinable).</summary>
public sealed record FirstToolZ(bool ToolFound, long? ZNm);

public static class TemplateMotion
{
    internal const char Opaque = '￿';

    internal static readonly string OpaqueText = Opaque.ToString(); // marks a character the template computes (never a valid output character)

    public static TemplateMotionResult Scan(string text, long? enterZNm, bool absoluteXyz, bool relativeE)
    {
        ArgumentNullException.ThrowIfNull(text);
        long? z = enterZNm;
        bool absXyz = absoluteXyz;
        bool relE = relativeE;
        double? lastE = null;
        long? maxExtruding = null;
        bool undeterminable = false;
        long? absMax = enterZNm;
        long positiveRelative = 0;
        bool anyBound = enterZNm is not null;
        bool xyzModeUnknown = false;
        // 出口 Z：坐标模式未知时写的 Z 可能是绝对也可能是相对，之后的 z 不可信，直到已知模式下的绝对 Z 或 G92 Z。
        // 只影响出口 Z，不影响 H_max 一侧的取值。
        bool exitZTainted = false;
        foreach (string raw in text.Split('\n'))
        {
            if (!TryCommand(raw, out string key, out string[] words))
            {
                continue;
            }

            // fail-closed（H_max 一侧）：空白分词可能读错、而固件可能照常执行的运动写法——命令字与参数相连（`G1E5`）、
            // 行首行号（`N10 G1 E5`）、参数词不是"一个字母 + 数字"（`F1800E5`、`E1e-3`）、同一行重复的 E 字——一律按"挤出、Z 不可确定"计，走保守值。
            if (AmbiguousMotion(key, words))
            {
                undeterminable = true;
                z = null;
                continue;
            }

            switch (key)
            {
                case "G90":
                    absXyz = true;
                    xyzModeUnknown = false;
                    continue;
                case "G91":
                    absXyz = false;
                    xyzModeUnknown = false;
                    continue;
                case "M82":
                    relE = false;
                    continue;
                case "M83":
                    relE = true;
                    continue;
                case "G92":
                    if (Word(words, 'E') is { } e92 && TryNumber(e92, out double ev))
                    {
                        lastE = ev;
                    }

                    if (Word(words, 'Z') is { } z92 && TryNm(z92, out long zv))
                    {
                        z = zv;
                        exitZTainted = false;
                    }

                    continue;
                case "G0":
                case "G1":
                case "G2":
                case "G3":
                    break;
                default:
                    if (key.Length > 0 && key[0] == 'T' && IsStrictStandard(key))
                    {
                        continue; // a tool change does not move Z (firmware fact)
                    }

                    if (!CommandScan.Of(raw).MakesXyzUnknown)
                    {
                        continue;
                    }

                    z = null; // G28, macros (incl. SM_PRINT_PREEXTRUDE_FILAMENT: its extrusion is not counted) leave Z unknown
                    if (!IsStrictStandard(key))
                    {
                        // A moving macro may end in G91 (U1 cleaning / discard macros); the XYZ mode after it is unknown until
                        // the next G90/G91. T and G28 do not change modes. The E mode is kept: no U1 macro is known to leave M82, and an
                        // unknown E mode would add M83 after every U1 change template (U1 output unchanged).
                        xyzModeUnknown = true;
                    }

                    continue;
            }

            if (Word(words, 'Z') is { } zw)
            {
                if (TryNm(zw, out long nm))
                {
                    if (absXyz)
                    {
                        z = nm;
                        absMax = absMax is long m ? Math.Max(m, nm) : nm;
                        anyBound = true;
                        exitZTainted = xyzModeUnknown;
                    }
                    else
                    {
                        z = z is long cur ? cur + nm : null;
                        exitZTainted |= xyzModeUnknown;
                        if (nm > 0)
                        {
                            positiveRelative += nm;
                        }
                    }
                }
                else
                {
                    z = null;
                }
            }

            // E is absolute only under G90 and M82; G91 makes E relative even in M82 (a safety fix for H_max). After a moving
            // macro the positioning mode is unknown: under M82 the E mode is then unknown as well, and any E word counts as extruding
            // (only makes H_max larger).
            bool extruding = false;
            if (Word(words, 'E') is { } ew)
            {
                if (!TryNumber(ew, out double e))
                {
                    extruding = true; // unknown amount: conservative
                }
                else if (relE || (!absXyz && !xyzModeUnknown))
                {
                    extruding = e > 0;
                    lastE = lastE is double le ? le + e : null;
                }
                else if (xyzModeUnknown)
                {
                    extruding = true;
                    lastE = null;
                }
                else
                {
                    extruding = lastE is not double prev || e > prev;
                    lastE = e;
                }
            }

            if (extruding)
            {
                if (z is long zz)
                {
                    maxExtruding = maxExtruding is long m ? Math.Max(m, zz) : zz;
                }
                else
                {
                    undeterminable = true;
                }
            }
        }

        long? bound = anyBound ? (absMax ?? 0) + positiveRelative : null;
        return new TemplateMotionResult(maxExtruding, undeterminable, bound, exitZTainted ? null : z, absXyz && !xyzModeUnknown, relE);
    }

    private static int CountWords(string[] words, char letter)
    {
        int n = 0;
        foreach (string w in words)
        {
            if (w.Length > 0 && char.ToUpperInvariant(w[0]) == letter)
            {
                n++;
            }
        }

        return n;
    }

    /// <summary>
    /// 模板之后可恢复的 X、Y、Z（G-code 坐标，照原版）：各轴取最后一个使位置未知的命令之后、在已知 G90 下写的最后一个绝对 G0 / G1 的字面值。
    /// 有歧义时该轴为 null：其后出现 G91、写该轴的 G92（不带轴的 G92 三轴都不认）、G91 或模式未知下写该轴的移动、该轴的 G2 / G3、字面值读不成、空白分词可能误读的运动行（<see cref="AmbiguousMotion"/>）。
    /// <paramref name="entry"/> 非空时，文本没有触及的轴沿用进入时的值（原版写出器不因模板作废位置〔Lix 3bd21e04 GCode.cpp：只清"位置已核实"标志、只用模板最后的 Z〕）；会移动的宏、G28、T、G91 等照旧使三轴不认（比原版保守）。
    /// </summary>
    public static long?[] ExitXyz(string text, bool absoluteXyz, IReadOnlyList<long?>? entry = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        var axis = new long?[3];
        if (entry is { Count: 3 })
        {
            for (int a = 0; a < 3; a++)
            {
                axis[a] = entry[a];
            }
        }

        bool abs = absoluteXyz;
        bool modeUnknown = false;
        foreach (string raw in text.Split('\n'))
        {
            if (!TryCommand(raw, out string key, out string[] words))
            {
                continue;
            }

            if (AmbiguousMotion(key, words))
            {
                // 可能误读的行（如带行号的 N10 G91）也可能改了坐标模式：模式未知，直到显式 G90 / G91。
                Array.Clear(axis);
                modeUnknown = true;
                continue;
            }

            switch (key)
            {
                case "G90":
                    abs = true;
                    modeUnknown = false;
                    continue;
                case "G91":
                    abs = false;
                    modeUnknown = false;
                    Array.Clear(axis);
                    continue;
                case "G92":
                    {
                        bool any = false;
                        for (int a = 0; a < 3; a++)
                        {
                            if (Word(words, "XYZ"[a]) is not null)
                            {
                                axis[a] = null;
                                any = true;
                            }
                        }

                        if (!any && Word(words, 'E') is null)
                        {
                            Array.Clear(axis);
                        }

                        continue;
                    }

                case "G0":
                case "G1":
                case "G2":
                case "G3":
                    for (int a = 0; a < 3; a++)
                    {
                        if (Word(words, "XYZ"[a]) is { } w)
                        {
                            // 同轴字重复时固件取最后一个，Word 取第一个：该轴不认。
                            axis[a] = key is "G0" or "G1" && abs && !modeUnknown && CountWords(words, "XYZ"[a]) == 1 && TryNm(w, out long nm) ? nm : null;
                        }
                    }

                    continue;
                default:
                    if (CommandScan.Of(raw).MakesXyzUnknown)
                    {
                        Array.Clear(axis);
                        if (!IsStrictStandard(key))
                        {
                            modeUnknown = true; // 同 Scan：会移动的宏之后坐标模式未知
                        }
                    }

                    continue;
            }
        }

        return axis;
    }

    /// <summary>The static Z prediction without configuration: literals and the template's own locals fold (F1–F7); configuration keys
    /// and injected variables are undeterminable.</summary>
    public static PreToolChangeZ PreToolChange(MacroTemplate template, bool absoluteXyz) =>
        PreToolChange(template, absoluteXyz, null, default);

    /// <summary>The Z change before the first T command with constant folding over configuration values and the job-invariant injected
    /// variables (F1–F7). Never evaluates.</summary>
    public static PreToolChangeZ PreToolChange(MacroTemplate template, bool absoluteXyz, MacroConfigScope? config, PreToolChangeConstants constants)
    {
        ArgumentNullException.ThrowIfNull(template);
        return TemplateFold.Scan(template, absoluteXyz, config, constants);
    }

    /// <summary>
    /// Post-evaluation check: Z at the first T command of an EXPANDED change_filament text; the scan stops at that T. <see
    /// cref="FirstToolZ.ZNm"/> is null when the entry Z is unknown and no absolute Z follows,
    /// a Z word is not a number, a G92 sets Z, or a command that may move with an unknown amount (G28, a macro outside the non-moving
    /// list, …) precedes the T — the last one even if an absolute Z follows it.
    /// </summary>
    public static FirstToolZ ZAtFirstTool(string expandedText, long? enterZNm, bool absoluteXyz)
    {
        ArgumentNullException.ThrowIfNull(expandedText);
        long? z = enterZNm;
        bool abs = absoluteXyz;
        bool unknownMove = false;
        foreach (string raw in expandedText.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            if (!TryCommand(line, out string key, out string[] words))
            {
                continue;
            }

            if (key[0] == 'T' && IsStrictStandard(key))
            {
                return new FirstToolZ(true, unknownMove ? null : z);
            }

            switch (key)
            {
                case "G90":
                    abs = true;
                    continue;
                case "G91":
                    abs = false;
                    continue;
                case "G0":
                case "G1":
                case "G2":
                case "G3":
                    if (Word(words, 'Z') is { } zw)
                    {
                        if (!TryNm(zw, out long nm))
                        {
                            unknownMove = true;
                        }
                        else
                        {
                            z = abs ? nm : z + nm;
                        }
                    }

                    continue;
                case "G92":
                    if (Word(words, 'Z') is not null)
                    {
                        unknownMove = true; // the coordinate frame changed: physical Z unknown
                    }

                    continue;
            }

            if (CommandScan.Of(line).MakesXyzUnknown)
            {
                unknownMove = true;
            }
        }

        return new FirstToolZ(false, null);
    }

    /// <summary>Command key (standard commands upper-cased with numeric value; extended as written) and parameter words.</summary>
    internal static bool TryCommand(string line, out string key, out string[] words)
    {
        int semicolon = line.IndexOf(';', StringComparison.Ordinal);
        string s = semicolon >= 0 ? line[..semicolon] : line;
        string[] parts = s.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        key = string.Empty;
        words = [];
        if (parts.Length == 0)
        {
            return false;
        }

        string word = parts[0];
        words = parts[1..];
        if (word.Length >= 2 && char.IsAsciiLetter(word[0]) && IsDigits(word.AsSpan(1)) && !CommandScan.HasLeadingZero(word))
        {
            // 带前导零的写法（G01、G091）不是标准命令，落到 else 当未知命令处理：会移动、位置未知。
            key = char.ToUpperInvariant(word[0]) + word[1..];
        }
        else
        {
            key = word.Length == 1 && word[0] is 't' ? "T" : word;
        }

        return true;
    }

    /// <summary>
    /// 空白分词可能误读的运动行（见 <see cref="Scan"/>）：N 行号开头；命令词以 G 加数字开头、后面直接接字母；G0–G3 / G92 的参数词不是
    /// "一个字母 + 纯数字（可带符号与小数点）"；或 E 字出现不止一次。
    /// </summary>
    internal static bool AmbiguousMotion(string key, string[] words)
    {
        if (key.Length >= 2 && key[0] == 'N' && IsStandard(key))
        {
            return true;
        }

        if (!IsStandard(key) && key.Length >= 3 && key[0] is 'G' or 'g')
        {
            int i = 1;
            while (i < key.Length && char.IsAsciiDigit(key[i]))
            {
                i++;
            }

            if (i > 1 && i < key.Length && char.IsAsciiLetter(key[i]))
            {
                return true;
            }
        }

        if (key is not ("G0" or "G1" or "G2" or "G3" or "G92"))
        {
            return false;
        }

        int eCount = 0;
        foreach (string w in words)
        {
            if (w.Length < 2 || !char.IsAsciiLetter(w[0]) || !PlainNumber(w.AsSpan(1)))
            {
                return true;
            }

            if (w[0] is 'E' or 'e')
            {
                eCount++;
            }
        }

        return eCount > 1;
    }

    /// <summary>可带一个前导正负号、至多一个小数点的十进制数字串。</summary>
    private static bool PlainNumber(ReadOnlySpan<char> t)
    {
        int i = t.Length > 0 && t[0] is '+' or '-' ? 1 : 0;
        bool digit = false, dot = false;
        for (; i < t.Length; i++)
        {
            if (char.IsAsciiDigit(t[i]))
            {
                digit = true;
            }
            else if (t[i] == '.' && !dot)
            {
                dot = true;
            }
            else
            {
                return false;
            }
        }

        return digit;
    }

    internal static bool IsStandard(string key) => key.Length >= 2 && char.IsAsciiLetter(key[0]) && IsDigits(key.AsSpan(1));

    internal static bool IsStrictStandard(string key) => IsStandard(key) && !CommandScan.HasLeadingZero(key);

    private static bool IsDigits(ReadOnlySpan<char> s)
    {
        foreach (char c in s)
        {
            if (!char.IsAsciiDigit(c))
            {
                return false;
            }
        }

        return !s.IsEmpty;
    }

    internal static string? Word(string[] words, char letter)
    {
        foreach (string w in words)
        {
            if (char.ToUpperInvariant(w[0]) == letter)
            {
                return w[1..];
            }
        }

        return null;
    }

    internal static bool TryNumber(string text, out double value)
    {
        value = 0;
        return text.Length > 0 && LengthConversion.IsDecimalLiteral(text)
            && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
    }

    internal static bool TryNm(string text, out long nm)
    {
        nm = 0;
        if (!TryNumber(text, out double mm))
        {
            return false;
        }

        ConversionResult r = LengthConversion.FromMm(mm);
        nm = r.Value;
        return r.IsOk;
    }
}
