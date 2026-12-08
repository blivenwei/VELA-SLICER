using System;
using System.Text;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.Estimate;

/// <summary>估算的数值文本与精确长度。长度以 10⁻⁹ mm 的 <see cref="Int128"/> 表示（输出文本为 5 位小数）。</summary>
internal static class EstimateFormat
{
    /// <summary>精确长度的小数位数（10⁻⁹ mm）。</summary>
    public const int NanoDecimals = 9;

    private const long MaxExactNano = 1L << 53;

    private const double NanoScale = 1e9;

    private const string Zero = "0.00";

    private const string Smallest = "0.01";

    /// <summary>字值（如 <c>.42</c>、<c>-1.5</c>）按十进制定点文本精确解析为 10⁻⁹ 单位；不是定点文本或小数多于 9 位时返回 false。</summary>
    public static bool TryParseNano(ReadOnlySpan<char> s, out Int128 value)
    {
        value = 0;
        bool negative = false;
        int i = 0;
        if (i < s.Length && (s[i] == '-' || s[i] == '+'))
        {
            negative = s[i] == '-';
            i++;
        }

        Int128 v = 0;
        int digits = 0, decimals = -1;
        for (; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '.' && decimals < 0)
            {
                decimals = 0;
                continue;
            }

            if (c < '0' || c > '9' || digits >= 20)
            {
                return false;
            }

            v = (v * 10) + (c - '0');
            digits++;
            if (decimals >= 0 && ++decimals > NanoDecimals)
            {
                return false;
            }
        }

        if (digits == 0)
        {
            return false;
        }

        for (int k = Math.Max(decimals, 0); k < NanoDecimals; k++)
        {
            v *= 10;
        }

        value = negative ? -v : v;
        return true;
    }

    /// <summary>10⁻⁹ mm 整数 → mm 的 binary64（经精确十进制文本，正确舍入一次）。</summary>
    public static double ToDouble(Int128 nano)
    {
        // 快速路径（结果逐位相同）：|nano| ≤ 2^53 时 (double)nano 精确、10^9 精确，IEEE 除法对精确操作数正确舍入，
        // 即精确值 nano·10⁻⁹ 的最近双精度数，与下面"写成定长小数再按 IEEE 正确舍入解析"的结果相同；nano = 0 时为 +0（下面同样把 −0 规整为 +0）。
        if (nano >= -MaxExactNano && nano <= MaxExactNano)
        {
            return (double)(long)nano / NanoScale;
        }

        Span<byte> buf = stackalloc byte[NumberFormatter.MaxLength];
        int n = NumberFormatter.FormatFixed(nano, NanoDecimals, buf);
        Span<char> chars = stackalloc char[n];
        for (int i = 0; i < n; i++)
        {
            chars[i] = (char)buf[i];
        }

        return Config.ConfigNumber.TryParseDouble(chars, out double d) ? d : throw new InvalidOperationException("filament length out of range");
    }

    /// <summary>2 位定长小数，精确十进制值中点向 +∞，另加"正值不写成零"：未取整值 &gt; 0 而取整为 <c>0.00</c> 时写 <c>0.01</c>；未取整值 ≤ 0 时写 <c>0.00</c>。</summary>
    public static string F2(double v)
    {
        if (!(v > 0))
        {
            return Zero;
        }

        Span<byte> buf = stackalloc byte[NumberFormatter.MaxExactLength];
        string s = Encoding.ASCII.GetString(buf[..NumberFormatter.FormatDoubleExact(v, 2, buf, NumberFormatOptions.TokenF)]);
        return s == Zero ? Smallest : s;
    }

    /// <summary>同 <see cref="F2(double)"/>，用于精确长度 L_i（10⁻⁹ mm 整数）。</summary>
    public static string F2(Int128 nano)
    {
        if (nano <= 0)
        {
            return Zero;
        }

        Span<byte> buf = stackalloc byte[NumberFormatter.MaxLength];
        string s = Encoding.ASCII.GetString(buf[..NumberFormatter.FormatFixed(Rounding.HalfUp(nano, 10_000_000), 2, buf, NumberFormatOptions.TokenF)]);
        return s == Zero ? Smallest : s;
    }
}
