using System;
using System.Numerics;

namespace SlicerNet.Core.Mdl.Stl;

/// <summary>STL ASCII 数值记号的解析结果。</summary>
internal enum StlNumberStatus
{
    Ok = 0,

    /// <summary>不合文法（含 <c>nan</c>、<c>inf</c>、单独的 <c>.</c>）：<c>E-NUM-SYNTAX</c>。</summary>
    Syntax = 1,

    /// <summary>超出 binary32 范围（舍入为 ±Inf）：<c>E-NUM-NONFINITE</c>。</summary>
    Overflow = 2,
}

/// <summary>
/// STL ASCII 数值记号直接解析为 binary32，不经 binary64（避免双重舍入）：取十进制精确值，按 binary32 最近偶数舍入一次。
/// 次序：先判全零（得 ±0，不看指数）；再按量级 d + e 判上溢（&gt; 39）与下溢（&lt; −46，得 ±0）；只在两界之间做精确有理数舍入。
/// </summary>
internal static class StlNumber
{
    // binary32 舍入只需约 112 位有效十进制数字即可与任何中间值比较；多余的数字只以"是否非零"计入（粘滞位）。
    private const int MaxDigits = 160;

    public static StlNumberStatus Parse(ReadOnlySpan<byte> s, out float value)
    {
        value = 0;
        int i = 0;
        bool negative = false;
        if (i < s.Length && (s[i] == (byte)'+' || s[i] == (byte)'-'))
        {
            negative = s[i] == (byte)'-';
            i++;
        }

        // 有效数字：去掉前导零后最多 MaxDigits 位，其余只记粘滞位。pointShift = 小数点后被收入的数字个数（含前导零）。
        Span<byte> digits = stackalloc byte[MaxDigits + 1];
        int nd = 0;
        bool sticky = false;
        long dropped = 0; // 整数部分中未收入（超出 MaxDigits）的数字个数：每个使指数 +1
        long fracTaken = 0; // 小数部分中已"计位"的数字个数（含前导零与已收入的数字）：每个使指数 −1
        int intDigits = 0, fracDigits = 0;
        while (i < s.Length && IsDigit(s[i]))
        {
            AddDigit(s[i], digits, ref nd, ref sticky, out bool keptOrLeading);
            if (!keptOrLeading)
            {
                dropped++;
            }

            intDigits++;
            i++;
        }

        if (i < s.Length && s[i] == (byte)'.')
        {
            i++;
            while (i < s.Length && IsDigit(s[i]))
            {
                AddDigit(s[i], digits, ref nd, ref sticky, out bool keptOrLeading);
                if (keptOrLeading)
                {
                    fracTaken++;
                }

                fracDigits++;
                i++;
            }
        }

        if (intDigits == 0 && fracDigits == 0)
        {
            return StlNumberStatus.Syntax; // 含单独的 "."、空记号、"inf"、"nan"
        }

        long exp10 = 0;
        bool hugeExponent = false;
        if (i < s.Length && (s[i] == (byte)'e' || s[i] == (byte)'E'))
        {
            i++;
            bool expNegative = false;
            if (i < s.Length && (s[i] == (byte)'+' || s[i] == (byte)'-'))
            {
                expNegative = s[i] == (byte)'-';
                i++;
            }

            int start = i;
            int significant = 0;
            long e = 0;
            while (i < s.Length && IsDigit(s[i]))
            {
                if (significant > 0 || s[i] != (byte)'0')
                {
                    significant++;
                    if (significant <= 9)
                    {
                        e = (e * 10) + (s[i] - (byte)'0');
                    }
                }

                i++;
            }

            if (i == start)
            {
                return StlNumberStatus.Syntax;
            }

            hugeExponent = significant > 9;
            exp10 = expNegative ? -e : e;
            if (hugeExponent)
            {
                exp10 = expNegative ? -1 : 1; // 只留符号
            }
        }

        if (i != s.Length)
        {
            return StlNumberStatus.Syntax;
        }

        if (nd == 0)
        {
            value = negative ? -0.0f : 0.0f;
            return StlNumberStatus.Ok;
        }

        // 去掉收入数字串末尾的零（不改变值，指数相应增加）。粘滞位为真时末尾零之后还有非零数字，不能去。
        long trailing = 0;
        if (!sticky)
        {
            while (nd > 1 && digits[nd - 1] == 0)
            {
                nd--;
                trailing++;
            }
        }

        if (hugeExponent)
        {
            if (exp10 > 0)
            {
                return StlNumberStatus.Overflow;
            }

            value = negative ? -0.0f : 0.0f;
            return StlNumberStatus.Ok;
        }

        // 值 = D × 10^p（D 为收入的 nd 位数字串，粘滞位另计）；量级 = nd + p，值 ∈ [10^(量级−1), 10^量级)。
        long p = exp10 + dropped + trailing - fracTaken;
        long magnitude = nd + p;
        if (magnitude > 39)
        {
            return StlNumberStatus.Overflow;
        }

        if (magnitude < -46)
        {
            value = negative ? -0.0f : 0.0f;
            return StlNumberStatus.Ok;
        }

        BigInteger d = BigInteger.Zero;
        for (int k = 0; k < nd; k++)
        {
            d = (d * 10) + digits[k];
        }

        if (sticky)
        {
            // 粘滞位：在末尾补一位 1（值严格介于截断值与下一截断值之间，舍入方向与精确值相同）。
            d = (d * 10) + 1;
            p--;
        }

        BigInteger num = p >= 0 ? d * BigInteger.Pow(10, (int)p) : d;
        BigInteger den = p >= 0 ? BigInteger.One : BigInteger.Pow(10, (int)-p);
        if (!RoundToBinary32(num, den, out float magnitudeValue))
        {
            return StlNumberStatus.Overflow;
        }

        value = negative ? -magnitudeValue : magnitudeValue;
        return StlNumberStatus.Ok;
    }

    private static bool IsDigit(byte b) => b >= (byte)'0' && b <= (byte)'9';

    private static void AddDigit(byte b, Span<byte> digits, ref int nd, ref bool sticky, out bool counted)
    {
        int v = b - (byte)'0';
        if (nd == 0 && v == 0)
        {
            counted = true; // 前导零：在整数部分不影响指数（不计 dropped），在小数部分计位
            return;
        }

        if (nd < MaxDigits)
        {
            digits[nd++] = (byte)v;
            counted = true;
            return;
        }

        sticky |= v != 0;
        counted = false;
    }

    /// <summary>精确有理数 num / den（&gt; 0）按 binary32 最近偶数舍入。结果为 ±Inf（舍入后超出最大有限值）时返回 false。</summary>
    internal static bool RoundToBinary32(BigInteger num, BigInteger den, out float value)
    {
        long k = (long)num.GetBitLength() - (long)den.GetBitLength(); // 值 ∈ (2^(k−1), 2^(k+1))
        long s = Math.Max(k - 24, -149);
        while (true)
        {
            (BigInteger q, BigInteger rem) = DivScaled(num, den, s);
            if (q >= (BigInteger.One << 24))
            {
                s++;
                continue;
            }

            if (q < (BigInteger.One << 23) && s > -149)
            {
                s--;
                continue;
            }

            // 最近偶数：2·rem 与 除数 比较（除数 = den·2^s 或 den）。
            BigInteger divisor = s >= 0 ? den << (int)s : den;
            int c = (rem << 1).CompareTo(divisor);
            if (c > 0 || (c == 0 && !q.IsEven))
            {
                q += 1;
            }

            if (q == (BigInteger.One << 24))
            {
                q >>= 1;
                s++;
            }

            if (q.IsZero)
            {
                value = 0;
                return true;
            }

            // 最大有限值 (2^24 − 1) × 2^104。
            if (s > 104)
            {
                value = float.PositiveInfinity;
                return false;
            }

            value = (float)Math.ScaleB((double)(long)q, (int)s); // q < 2^24、−149 ≤ s ≤ 104：binary64 精确，转 binary32 精确
            return true;
        }
    }

    // floor(num / (den · 2^s)) 与余数（余数的分母为 den·2^s；s < 0 时分子先乘 2^−s，分母为 den）。
    private static (BigInteger Q, BigInteger Rem) DivScaled(BigInteger num, BigInteger den, long s)
    {
        if (s >= 0)
        {
            BigInteger divisor = den << (int)s;
            return (BigInteger.DivRem(num, divisor, out BigInteger r), r);
        }

        BigInteger n = num << (int)-s;
        return (BigInteger.DivRem(n, den, out BigInteger rem), rem);
    }
}
