using System;
using System.Globalization;

namespace SlicerNet.Core.Mdl;

/// <summary>OBJ 与 AMF 的十进制数值记号：S-GEO-001 文法，另接受省略整数部分（<c>.5</c>）或省略小数部分（<c>5.</c>）〔Lix：objparser.cpp、AMF.cpp 以 <c>strtod</c> /
/// <c>atof</c> 读数〕。不接受 <c>inf</c>、<c>nan</c>、十六进制、空白（与原版的已知差异）。通过文法的记号按不变区域性解析为 binary64。</summary>
internal static class DecimalText
{
    public static bool IsValid(ReadOnlySpan<char> s)
    {
        int i = 0;
        if (i < s.Length && (s[i] == '+' || s[i] == '-'))
        {
            i++;
        }

        int intDigits = Digits(s, ref i);
        int fracDigits = 0;
        if (i < s.Length && s[i] == '.')
        {
            i++;
            fracDigits = Digits(s, ref i);
        }

        if (intDigits == 0 && fracDigits == 0)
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

    /// <summary>文法不符返回 <see cref="DecimalStatus.Syntax"/>；解析结果非有限（十进制溢出）返回 <see cref="DecimalStatus.NonFinite"/>。</summary>
    public static DecimalStatus TryParse(ReadOnlySpan<char> s, out double value)
    {
        value = 0;
        if (!IsValid(s))
        {
            return DecimalStatus.Syntax;
        }

        value = double.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture);
        return double.IsFinite(value) ? DecimalStatus.Ok : DecimalStatus.NonFinite;
    }

    /// <summary>可带符号的十进制整数（OBJ 面下标）；超出 int 范围时 <paramref name="overflow"/> 为真。</summary>
    public static bool TryParseInt(ReadOnlySpan<char> s, out int value, out bool overflow)
    {
        value = 0;
        overflow = false;
        int i = 0;
        bool negative = false;
        if (i < s.Length && (s[i] == '+' || s[i] == '-'))
        {
            negative = s[i] == '-';
            i++;
        }

        if (i == s.Length)
        {
            return false;
        }

        long v = 0;
        for (; i < s.Length; i++)
        {
            char c = s[i];
            if (c < '0' || c > '9')
            {
                return false;
            }

            if (!overflow)
            {
                v = (v * 10) + (c - '0');
                if (v > (long)int.MaxValue + 1)
                {
                    overflow = true;
                }
            }
        }

        if (overflow)
        {
            return false;
        }

        v = negative ? -v : v;
        if (v < int.MinValue || v > int.MaxValue)
        {
            overflow = true;
            return false;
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

/// <summary><see cref="DecimalText.TryParse"/> 的结果。</summary>
internal enum DecimalStatus
{
    Ok = 0,
    Syntax = 1,
    NonFinite = 2,
}
