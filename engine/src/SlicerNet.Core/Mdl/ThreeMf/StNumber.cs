using System;
using System.Globalization;

namespace SlicerNet.Core.Mdl.ThreeMf;

/// <summary>
/// 3MF 核心 ST_Number 文法与求值：
/// 可选 <c>+</c>/<c>-</c>；"数字串，可选 <c>.</c> 加数字串"或"<c>.</c> 加数字串"；可选 <c>e</c>/<c>E</c> 加可选符号与数字串。
/// 不接受 "1."、inf、nan、十六进制、空白与其他字符。通过文法的记号按不变区域性解析为 binary64（正确舍入）。
/// </summary>
public static class StNumber
{
    public static bool IsValid(ReadOnlySpan<char> s)
    {
        int i = 0;
        if (i < s.Length && (s[i] == '+' || s[i] == '-'))
        {
            i++;
        }

        int intDigits = Digits(s, ref i);
        if (i < s.Length && s[i] == '.')
        {
            i++;
            if (Digits(s, ref i) == 0)
            {
                return false;
            }
        }
        else if (intDigits == 0)
        {
            return false;
        }

        if (i < s.Length && (s[i] == 'e' || s[i] == 'E'))
        {
            i++;
            if (i < s.Length && (s[i] == '+' || s[i] == '-'))
            {
                i++;
            }

            if (Digits(s, ref i) == 0)
            {
                return false;
            }
        }

        return i == s.Length;
    }

    public static double Parse(ReadOnlySpan<char> s, string partPath, string what)
    {
        if (!IsValid(s))
        {
            throw new ImportException(MdlCodes.NumSyntax, $"{what}: not a valid ST_Number", partPath);
        }

        double v = double.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture);
        if (!double.IsFinite(v))
        {
            throw new ImportException(MdlCodes.NumNonFinite, $"{what}: value is not finite", partPath);
        }

        return v;
    }

    public static bool TryParseIndex(ReadOnlySpan<char> s, out int value, out bool overflow)
    {
        value = 0;
        overflow = false;
        if (s.Length == 0)
        {
            return false;
        }

        long v = 0;
        foreach (char c in s)
        {
            if (c < '0' || c > '9')
            {
                return false;
            }

            v = (v * 10) + (c - '0');
            if (v > int.MaxValue)
            {
                overflow = true;
                return false;
            }
        }

        value = (int)v;
        return true;
    }

    private static int Digits(ReadOnlySpan<char> s, ref int i)
    {
        int start = i;
        while (i < s.Length && s[i] >= '0' && s[i] <= '9')
        {
            i++;
        }

        return i - start;
    }
}
