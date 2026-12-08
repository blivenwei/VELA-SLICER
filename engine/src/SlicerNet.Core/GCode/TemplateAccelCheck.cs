using System;
using System.Collections.Generic;
using System.Globalization;
using SlicerNet.Core.Pipeline;

namespace SlicerNet.Core.GCode;

/// <summary>
/// 模板中的 <c>SET_VELOCITY_LIMIT ACCEL</c> 与固件上限 K_a。超限或值不能核实时为 R2 安全拒绝
/// <c>TEMPLATE_ACCEL_OVER_LIMIT</c>（<c>E-SAFETY-REJECT</c>，退出码 3，不回退：原版照写超限值，Klipper 的 <c>SET_VELOCITY_LIMIT</c> 直接改写运行时上限、不替我们封顶）。
/// P2 判模板原文里明写的常量（<see cref="JudgeStatic"/>），P8 判展开后的文本（<see cref="ScanExpanded"/>）。
/// </summary>
internal static class TemplateAccelCheck
{
    public const string Code = "TEMPLATE_ACCEL_OVER_LIMIT";

    private const string CommandName = "SET_VELOCITY_LIMIT";

    /// <summary>静态判时参数段的终止字符：固件注释 <c>#*;</c>，宏字符串结束、转义、表达式与占位符 <c>"\{[</c>。</summary>
    private static readonly System.Buffers.SearchValues<char> StaticArgEnd = System.Buffers.SearchValues.Create("#*;\"\\{[");

    internal readonly record struct Result(bool Command, bool Accel, string? Violation);

    /// <summary>
    /// 扫描展开后的模板文本，按 U1 固件的读法〔U1 固件 klippy/gcode.py：<c>extended_r</c>、<c>_split_gcode_params</c>，读码后写成文字〕：
    /// 命令名不分大小写（可带行号 <c>N…</c>，小写也认）；命令名后为任意空白；参数段到第一个 <c>#</c>、<c>*</c> 或 <c>;</c> 为止（引号内也截断）；
    /// 参数按空格 / 制表符分词，引号成对切换、不转义，相邻段拼接（<c>"30"000</c> = 30000），未闭合的引号取到段尾。每个 <c>ACCEL</c> 都查：
    /// K_a 有值时，值不能解析为有限数或高于 K_a 即为违例。<c>M204</c> 不查。
    /// </summary>
    public static Result ScanExpanded(string text, int? ka)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.IndexOf(CommandName, StringComparison.OrdinalIgnoreCase) < 0)
        {
            return default;
        }

        bool command = false;
        bool accel = false;
        string? violation = null;
        foreach (string raw in text.Split('\n'))
        {
            if (CommandArgs(raw) is not string args)
            {
                continue;
            }

            command = true;
            foreach (string t in ParamWords(args))
            {
                if (AccelValue(t) is not string v)
                {
                    continue;
                }

                accel = true;
                if (violation is null && ka is int k && !WithinLimit(v, k))
                {
                    violation = v;
                }
            }
        }

        return new Result(command, accel, violation);
    }

    /// <summary>
    /// P2 静态判：写出器展开的各模板键（向量键取各元素）的原文中，字面写出的 <c>SET_VELOCITY_LIMIT … ACCEL=值</c>。行界取换行，只判宏块 <c>{…}</c> 之外的文字（<see cref="StaticLines"/>；宏块内的宏字符串留给 P8），
    /// 须处于命令位置（<see cref="AtCommandPosition"/>）；参数段另在 <c>"</c>、<c>\</c>、<c>{</c>、<c>[</c> 处截断。值不能解析为数、为空或含表达式时不判，留给 P8。
    /// 不分支、不求值：未走到的分支里写了超限常量也判（偏严）。K_a 为 null 时不判（无档案只按预设封顶）。
    /// </summary>
    public static void JudgeStatic(Config.ExpandedConfig config, IReadOnlyList<string> templateKeys, int? ka, List<SupportReason> reasons)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(templateKeys);
        ArgumentNullException.ThrowIfNull(reasons);
        if (ka is not int k)
        {
            return;
        }

        foreach (string key in templateKeys)
        {
            Config.EffectiveValue? v = config.Effective.Get(key);
            if (v is null || v.IsUnparsed)
            {
                continue;
            }

            foreach (string text in v.Texts)
            {
                if (StaticViolation(text, k) is string bad)
                {
                    reasons.Add(Reason(key, bad, k));
                    break;
                }
            }
        }
    }

    public static SupportReason Reason(string templateKey, string value, int ka, bool expanded = false)
    {
        string limit = ka.ToString(CultureInfo.InvariantCulture);
        return SupportReason.Of("config", templateKey, value, expanded ? Code + ".expanded" : Code, ("limit", limit)) with
        {
            Hint = SafetyHints.Build(SafetyHints.TemplateAccelOverLimit, new Dictionary<string, string>
            {
                ["limit"] = limit,
                ["template"] = templateKey,
                ["value"] = value,
            }),
        };
    }

    private static string? StaticViolation(string text, int ka)
    {
        if (text.IndexOf(CommandName, StringComparison.OrdinalIgnoreCase) < 0)
        {
            return null;
        }

        foreach (string line in StaticLines(text))
        {
            int from = 0;
            while (true)
            {
                int at = line.IndexOf(CommandName, from, StringComparison.OrdinalIgnoreCase);
                if (at < 0)
                {
                    break;
                }

                from = at + CommandName.Length;
                int semi = line.IndexOf(';', StringComparison.Ordinal);
                if (semi >= 0 && semi < at)
                {
                    break;
                }

                if ((from < line.Length && !char.IsWhiteSpace(line[from])) || !AtCommandPosition(line, at))
                {
                    continue;
                }

                string args = line[from..];
                int cut = args.AsSpan().IndexOfAny(StaticArgEnd);
                bool attached = cut > 0 && !char.IsWhiteSpace(args[cut - 1]);   // 截断落在最后一个词内（如 ACCEL=1e{3}）：该词不是完整常量
                List<string> words = ParamWords(cut < 0 ? args : args[..cut]);
                for (int w = 0; w < words.Count; w++)
                {
                    if (attached && w == words.Count - 1)
                    {
                        break;
                    }

                    // 只判能解析为数的常量；不能解析的留给 P8（展开后按固件读法完整判）。
                    if (AccelValue(words[w]) is string val && double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out double a) && (!double.IsFinite(a) || a > ka))
                    {
                        return val;
                    }
                }
            }
        }

        return null;
    }

    /// <summary>
    /// 静态判的行：用宏词法器（<see cref="Macro.MacroLexer.SplitTemplate"/>，跳过字符串与正则字面量内的花括号）切出宏块，每个宏块折成单个 <c>{</c>
    /// 后按真换行分。宏块内是宏代码，其输出哪条命令要展开后才知道，一律留给 P8（<c>M118 "…"</c>、注释里的字面 <c>\n</c>、
    /// 跨行字符串拼接、正则内的 <c>}</c> 都曾被静态判错）；宏块之后的同行文字不在行首，不判。模板有语法错时不判（展开时报错）。
    /// </summary>
    private static string[] StaticLines(string text)
    {
        List<Macro.RawPiece> pieces;
        try
        {
            pieces = new Macro.MacroLexer(text, new Macro.SourceMap(text)).SplitTemplate();
        }
        catch (Macro.MacroError)
        {
            return [];
        }

        var masked = new System.Text.StringBuilder(text.Length);
        foreach (Macro.RawPiece piece in pieces)
        {
            switch (piece)
            {
                case Macro.RawText t:
                    masked.Append(text, t.Offset, t.End - t.Offset);
                    break;
                case Macro.RawPlaceholder ph:
                    masked.Append(text, ph.Offset, ph.End - ph.Offset);
                    break;
                default:
                    masked.Append('{');
                    break;
            }
        }

        return masked.ToString().Split('\n', '\r');
    }

    private static bool AtCommandPosition(string line, int at)
    {
        ReadOnlySpan<char> before = line.AsSpan(0, at).TrimEnd();
        if (before.Length > 1 && before[0] is 'N' or 'n')
        {
            int i = 1;
            while (i < before.Length && char.IsAsciiDigit(before[i]))
            {
                i++;
            }

            if (i > 1 && i == before.Length)
            {
                return true;
            }
        }

        return before.IsEmpty;
    }

    private static string? CommandArgs(string line)
    {
        ReadOnlySpan<char> s = line.AsSpan().Trim();
        if (s.Length > 1 && s[0] is 'N' or 'n' && char.IsAsciiDigit(s[1]))
        {
            int i = 1;
            while (i < s.Length && char.IsAsciiDigit(s[i]))
            {
                i++;
            }

            s = s[i..].TrimStart();
        }

        if (!s.StartsWith(CommandName, StringComparison.OrdinalIgnoreCase) || (s.Length > CommandName.Length && !char.IsWhiteSpace(s[CommandName.Length])))
        {
            return null;
        }

        ReadOnlySpan<char> args = s[CommandName.Length..].TrimStart();
        int cut = args.IndexOfAny('#', '*', ';');
        return (cut < 0 ? args : args[..cut]).ToString();
    }

    /// <summary>参数词是 <c>ACCEL=值</c>（名不分大小写）时返回值，否则 null。</summary>
    private static string? AccelValue(string word)
    {
        int eq = word.IndexOf('=', StringComparison.Ordinal);
        return eq >= 0 && word.AsSpan(0, eq).Equals("ACCEL", StringComparison.OrdinalIgnoreCase) ? word[(eq + 1)..] : null;
    }

    private static bool WithinLimit(string value, int ka) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double a) && double.IsFinite(a) && a <= ka;

    private static List<string> ParamWords(string args)
    {
        var words = new List<string>();
        var cur = new System.Text.StringBuilder();
        char quote = '\0';
        foreach (char c in args)
        {
            if (quote != '\0')
            {
                if (c == quote)
                {
                    quote = '\0';
                }
                else
                {
                    cur.Append(c);
                }
            }
            else if (c is '"' or '\'')
            {
                quote = c;
            }
            else if (c is ' ' or '\t')
            {
                if (cur.Length > 0)
                {
                    words.Add(cur.ToString());
                    cur.Clear();
                }
            }
            else
            {
                cur.Append(c);
            }
        }

        if (cur.Length > 0)
        {
            words.Add(cur.ToString());
        }

        return words;
    }
}

/// <summary>写出器判出的 R2 安全拒绝（P8）：阶段把 <see cref="Reason"/> 写入运行结果，以 <c>E-SAFETY-REJECT</c> 结束，不输出。</summary>
internal sealed class WriterSafetyRejectException(SupportReason reason) : Exception(reason.Message)
{
    public SupportReason Reason { get; } = reason;
}
