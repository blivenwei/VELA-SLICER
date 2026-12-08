using System;
using System.Globalization;
using System.Text;

namespace SlicerNet.Core.GCode;

/// <summary>写出器对展开后模板文本的自动修正：只改 U1 固件会读错的写法，修正后提示用户。</summary>
internal static class TemplateRewrites
{
    /// <summary>
    /// 把只给 S、S &gt; 0 的 <c>G4 S{n}</c> 改写成 <c>G4 P{n×1000}</c>。U1 固件的 G4 只读 P（毫秒），S 被忽略、不停顿；
    /// 原版照写用户模板。<c>G4 S0</c>、带 P 的、S 读不出的行照原样。没有可改写的行时返回 null；<paramref name="first"/> 为第一处改写的原文。
    /// </summary>
    public static string? RewriteG4Seconds(string text, out string first)
    {
        first = string.Empty;
        if (text.IndexOf("G4", StringComparison.OrdinalIgnoreCase) < 0)
        {
            return null;
        }

        StringBuilder? sb = null;
        int start = 0;
        while (start < text.Length)
        {
            int nl = text.IndexOf('\n', start);
            int end = nl < 0 ? text.Length : nl;
            string line = text[start..end];
            if (TryRewriteLine(line, out string rewritten))
            {
                if (sb is null)
                {
                    sb = new StringBuilder(text.Length + 8);
                    sb.Append(text, 0, start);
                    first = line.Trim();
                }

                sb.Append(rewritten);
            }
            else
            {
                sb?.Append(line);
            }

            if (nl >= 0)
            {
                sb?.Append('\n');
            }

            start = end + 1;
        }

        return sb?.ToString();
    }

    private static bool TryRewriteLine(string line, out string rewritten)
    {
        rewritten = line;
        int semi = line.IndexOf(';', StringComparison.Ordinal);
        string code = semi < 0 ? line : line[..semi];
        string comment = semi < 0 ? string.Empty : line[semi..];
        string[] tokens = code.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length != 2 || !string.Equals(tokens[0], "G4", StringComparison.OrdinalIgnoreCase)
            || tokens[1].Length < 2 || tokens[1][0] is not ('S' or 's'))
        {
            return false;
        }

        string value = tokens[1][1..];
        if (value.Length > 18 || !decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal seconds) || seconds <= 0)
        {
            return false;
        }

        string ms = (seconds * 1000m / 1.000000000000000000000000000000000m).ToString(CultureInfo.InvariantCulture); // 去尾零：5 → 5000，0.25 → 250
        int lead = 0;
        while (lead < code.Length && code[lead] is ' ' or '\t')
        {
            lead++;
        }

        string trail = code[code.TrimEnd().Length..];
        rewritten = code[..lead] + "G4 P" + ms + (comment.Length > 0 ? (trail.Length > 0 ? trail : " ") + comment : string.Empty);
        return true;
    }

    /// <summary>展开后的结束模板里有指令部分恰为 <c>PRINT_END</c>（不分大小写、无参数）的行（同校验器 X-STRUCTURE.5 的判定）。</summary>
    public static bool HasPrintEnd(string text)
    {
        foreach (string raw in text.Split('\n'))
        {
            int semi = raw.IndexOf(';', StringComparison.Ordinal);
            string code = (semi < 0 ? raw : raw[..semi]).Trim();
            if (string.Equals(code, "PRINT_END", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
