using System;
using System.Globalization;

namespace SlicerNet.Core.Numerics;

/// <summary>换算结果：成功时为 nm 值；否则为可预期的失败原因（不用异常表达越界）。</summary>
public readonly record struct ConversionResult(long Value, ConversionStatus Status)
{
    public bool IsOk => Status == ConversionStatus.Ok;
}

public enum ConversionStatus
{
    Ok = 0,

    /// <summary>|坐标| ≥ 2^63 nm，超出可表示范围。</summary>
    OutOfRepresentableRange = 1,
}

/// <summary>
/// mm → nm 输入换算。定义：取浮点数的精确值乘以 10^6，按 <see cref="Rounding.HalfUp"/> 取整。全程整数运算，与定义逐个相等。
/// </summary>
public static class LengthConversion
{
    private const long NmPerMm = 1_000_000;

    // ⌈log2 10^6⌉ = 20：e ≥ 0 时的越界预判。
    private const int ScaleBits = 20;

    // 百分比长度：10^6 nm/mm ÷ 100。
    private const long PercentScale = 10_000;

    /// <summary>解析十进制 mm 文本（binary64 语义）。语法错误或非有限值抛出带键名的 <see cref="FormatException"/>。</summary>
    public static ConversionResult ParseMm(ReadOnlySpan<char> text, string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!IsDecimalLiteral(text) || !double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) || !double.IsFinite(v))
        {
            throw new FormatException(string.Create(CultureInfo.InvariantCulture, $"'{key}': not a finite length in mm: '{text}'"));
        }

        return FromMm(v);
    }

    /// <summary>STL ASCII 专用：数值语义为 binary32，直接解析为 float，不经 binary64（规格例外）。</summary>
    public static ConversionResult ParseMmBinary32(ReadOnlySpan<char> text, string location)
    {
        ArgumentNullException.ThrowIfNull(location);
        if (!IsDecimalLiteral(text) || !float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float f) || !float.IsFinite(f))
        {
            throw new FormatException(string.Create(CultureInfo.InvariantCulture, $"{location}: not a finite binary32 length in mm: '{text}'"));
        }

        return FromMm((double)f);
    }

    /// <summary>
    /// 数字文本文法：可选 "+" / "-"，十进制数字，可选 "." 与小数部分，可选指数（e/E、可选符号、数字）。
    /// 至少要有一位尾数数字（"1."、".5" 均接受）。不接受空白、下划线、千分位、inf、nan 等其他写法。
    /// </summary>
    public static bool IsDecimalLiteral(ReadOnlySpan<char> text)
    {
        int i = 0;
        int n = text.Length;
        if (i < n && (text[i] == '+' || text[i] == '-'))
        {
            i++;
        }

        int intDigits = 0;
        while (i < n && char.IsAsciiDigit(text[i]))
        {
            i++;
            intDigits++;
        }

        int fracDigits = 0;
        if (i < n && text[i] == '.')
        {
            i++;
            while (i < n && char.IsAsciiDigit(text[i]))
            {
                i++;
                fracDigits++;
            }
        }

        if (intDigits + fracDigits == 0)
        {
            return false;
        }

        if (i < n && (text[i] == 'e' || text[i] == 'E'))
        {
            i++;
            if (i < n && (text[i] == '+' || text[i] == '-'))
            {
                i++;
            }

            int expDigits = 0;
            while (i < n && char.IsAsciiDigit(text[i]))
            {
                i++;
                expDigits++;
            }

            if (expDigits == 0)
            {
                return false;
            }
        }

        return i == n;
    }

    /// <summary>binary32 输入（例如二进制 STL）：无损转为 binary64 后换算。</summary>
    public static ConversionResult FromMm(float value) => FromMm((double)value);

    /// <summary>binary64 输入（mm）。前置条件：值有限（非有限值抛出 <see cref="ArgumentOutOfRangeException"/>）。等价于 <see cref="FromUnits"/>(value, 10^6)。</summary>
    public static ConversionResult FromMm(double value)
    {
        if (!double.IsFinite(value))
        {
            throw new ArgumentOutOfRangeException(nameof(value), "length must be finite");
        }

        Decompose(value, out bool negative, out long mantissa, out int exponent);
        if (mantissa == 0)
        {
            return new ConversionResult(0, ConversionStatus.Ok);
        }

        if (exponent >= 0)
        {
            // 值为整数 m·10^6·2^e；先按位长判断是否必然越界，不做可能溢出的乘法。
            if (BitLength(mantissa) + ScaleBits + exponent > 63)
            {
                return new ConversionResult(0, ConversionStatus.OutOfRepresentableRange);
            }

            Int128 scaled = ((Int128)mantissa * NmPerMm) << exponent;
            return Narrow(negative ? -scaled : scaled);
        }

        int shift = -exponent;
        if (shift > 125)
        {
            // |v|·10^6 < 2^53 · 2^−126 · 2^20 < 2^−53 nm，结果恒为 0。
            return new ConversionResult(0, ConversionStatus.Ok);
        }

        Int128 num = (Int128)mantissa * NmPerMm;
        Int128 rounded = Rounding.HalfUp(negative ? -num : num, Int128.One << shift);
        return Narrow(rounded);
    }

    /// <summary>
    /// 一般单位换算：nm = r(K × 精确值(w))，r 为 <see cref="Rounding.HalfUp"/>，全程整数精确运算，只舍入一次。
    /// <paramref name="nmPerUnit"/> 为每单位的 nm 数 K，取值 [1, 10^9]（3MF 六种单位：micron 1 000 … meter 10^9）。
    /// w 非有限或 |结果| ≥ 2^63 时返回"超出可表示范围"（放置期由调用方报 E-MESH-PLACEMENT-RANGE）。
    /// </summary>
    public static ConversionResult FromUnits(double w, long nmPerUnit)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(nmPerUnit, 1L);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(nmPerUnit, 1_000_000_000L);
        if (!double.IsFinite(w))
        {
            return new ConversionResult(0, ConversionStatus.OutOfRepresentableRange);
        }

        Decompose(w, out bool negative, out long mantissa, out int exponent);
        if (mantissa == 0)
        {
            return new ConversionResult(0, ConversionStatus.Ok);
        }

        if (exponent >= 0)
        {
            // |w| = m·2^e。bitlen(m) + e > 63 时 |w| ≥ 2^63，而 K ≥ 1，必然越界（精确判定，不误拒可表示的值）。
            if (BitLength(mantissa) + exponent > 63)
            {
                return new ConversionResult(0, ConversionStatus.OutOfRepresentableRange);
            }

            // m·2^e < 2^63，乘以 K（< 2^30）后 < 2^93，在 Int128 内。
            Int128 scaled = ((Int128)mantissa << exponent) * nmPerUnit;
            return Narrow(negative ? -scaled : scaled);
        }

        int shift = -exponent;
        if (shift > 125)
        {
            // |w|·K < 2^53 · 2^−126 · 2^30 = 2^−43，结果恒为 0。
            return new ConversionResult(0, ConversionStatus.Ok);
        }

        // 分子 m·K < 2^83，分母 2^shift ≤ 2^125，2·num + den < 2^126。
        Int128 num = (Int128)mantissa * nmPerUnit;
        Int128 rounded = Rounding.HalfUp(negative ? -num : num, Int128.One << shift);
        return Narrow(rounded);
    }

    /// <summary>
    /// 百分比长度：nm = HalfUp(exact(base) × exact(percent) × 10^6 / 100)，两个 binary64 的精确乘积再乘 10^4，取整一次（不经过中间的 mm 浮点值）。
    /// 范围语义同 <see cref="FromMm(double)"/>：非有限值抛出 <see cref="ArgumentOutOfRangeException"/>；
    /// |结果| ≥ 2^63 nm 时返回 <see cref="ConversionStatus.OutOfRepresentableRange"/>，包括恰为 −2^63 的结果。
    /// 位宽：m_b·m_p·10^4 &lt; 2^120；e ≥ 0 只在两数皆为正规数时出现，此时乘积 &gt; 2^63，必然越界（先判断，不做移位）；
    /// e &lt; 0 时分母 2^k（k ≤ 120），k ≥ 121 时商 &lt; 1/2 取整为 0。
    /// </summary>
    public static ConversionResult FromMmPercentOf(double baseMm, double percent)
    {
        if (!double.IsFinite(baseMm))
        {
            throw new ArgumentOutOfRangeException(nameof(baseMm), "length must be finite");
        }

        if (!double.IsFinite(percent))
        {
            throw new ArgumentOutOfRangeException(nameof(percent), "percent must be finite");
        }

        Decompose(baseMm, out bool baseNegative, out long baseMantissa, out int baseExponent);
        Decompose(percent, out bool percentNegative, out long percentMantissa, out int percentExponent);
        if (baseMantissa == 0 || percentMantissa == 0)
        {
            return new ConversionResult(0, ConversionStatus.Ok);
        }

        // 10^6 / 100 = 10^4 < 2^14；|num| < 2^53·2^53·2^14 = 2^120。
        Int128 num = (Int128)baseMantissa * percentMantissa * PercentScale;
        return ScaleRound(baseNegative != percentNegative ? -num : num, baseExponent + percentExponent, 1);
    }

    /// <summary>
    /// 已是 nm 的长度乘以百分比（百分比的基准是阶段求出的长度，不是配置键）：nm = HalfUp(baseNm × exact(percent) / 100)，
    /// 精确有理数一次取整，与 <see cref="FromMmPercentOf"/> 共用取整核心 <see cref="ScaleRound"/>（位宽证明见该核心）。
    /// 前置条件：<paramref name="percent"/> 有限（否则 <see cref="ArgumentOutOfRangeException"/>），<paramref name="baseNm"/> ≠ −2^63（该值本身不可表示）。
    /// 负百分比按符号照算。位宽：num = baseNm·m，|num| &lt; 2^116；除数 100 &lt; 2^7；结果恰为 −2^63 时按越界处理。
    /// </summary>
    public static ConversionResult ScalePercentNm(long baseNm, double percent)
    {
        if (!double.IsFinite(percent))
        {
            throw new ArgumentOutOfRangeException(nameof(percent), "percent must be finite");
        }

        if (baseNm == long.MinValue)
        {
            throw new ArgumentOutOfRangeException(nameof(baseNm), "-2^63 nm is not a representable length");
        }

        Decompose(percent, out bool negative, out long mantissa, out int exponent);
        if (baseNm == 0 || mantissa == 0)
        {
            return new ConversionResult(0, ConversionStatus.Ok);
        }

        Int128 num = (Int128)baseNm * mantissa;
        return ScaleRound(negative ? -num : num, exponent, 100);
    }

    /// <summary>
    /// 共用取整核心：HalfUp(num · 2^exponent / divisor)，收窄为 long；|结果| ≥ 2^63（含恰为 −2^63）为越界。
    /// 前置条件：1 ≤ divisor &lt; 2^62，bitlen(|num|) + bitlen(divisor) ≤ 124（两个调用方：FromMmPercentOf 为 120 + 1，ScalePercentNm 为 116 + 7）。
    /// e ≥ 0：bitlen(|num|) + e &gt; 125 时 |商| &gt; 2^63，越界；否则 |num·2^e| &lt; 2^125，HalfUp 内 2·分子 + 分母 &lt; 2^127。
    /// e &lt; 0（k = −e）：bitlen(|num|) &lt; k 时 |商| &lt; 1/2，为 0；否则分母 divisor·2^k ≤ 2^124，2·分子 + 分母 &lt; 2^126。
    /// </summary>
    internal static ConversionResult ScaleRound(Int128 num, int exponent, long divisor)
    {
        int bits = BitLength(num);
        if (divisor < 1 || divisor >= (1L << 62) || bits + BitLength(divisor) > 124)
        {
            throw new InvalidOperationException("ScaleRound precondition violated");
        }

        if (num == Int128.Zero)
        {
            return new ConversionResult(0, ConversionStatus.Ok);
        }

        Int128 rounded;
        if (exponent >= 0)
        {
            if (bits + exponent > 125)
            {
                return new ConversionResult(0, ConversionStatus.OutOfRepresentableRange);
            }

            rounded = Rounding.HalfUp(num << exponent, divisor);
        }
        else
        {
            int k = -exponent;
            if (bits < k)
            {
                return new ConversionResult(0, ConversionStatus.Ok);
            }

            rounded = Rounding.HalfUp(num, (Int128)divisor << k);
        }

        return rounded == long.MinValue
            ? new ConversionResult(0, ConversionStatus.OutOfRepresentableRange) // |−2^63| ≥ 2^63
            : Narrow(rounded);
    }

    private static int BitLength(Int128 v)
    {
        UInt128 m = v < Int128.Zero ? (UInt128)(-v) : (UInt128)v;
        return 128 - (int)UInt128.LeadingZeroCount(m);
    }

    /// <summary>把有限的 binary64 拆为 ±m·2^e（m &lt; 2^53 为整数）。供 <see cref="NumberFormatter.FormatDouble"/>、<see
    /// cref="NumberFormatter.FormatDoubleExact"/> 复用。</summary>
    internal static void Decompose(double value, out bool negative, out long mantissa, out int exponent)
    {
        long bits = BitConverter.DoubleToInt64Bits(value);
        negative = bits < 0;
        int biased = (int)((bits >> 52) & 0x7FF);
        long fraction = bits & ((1L << 52) - 1);
        if (biased == 0)
        {
            mantissa = fraction;
            exponent = -1074;
        }
        else
        {
            mantissa = fraction | (1L << 52);
            exponent = biased - 1075;
        }
    }

    private static ConversionResult Narrow(Int128 value) =>
        Rounding.TryToInt64(value, out long nm)
            ? new ConversionResult(nm, ConversionStatus.Ok)
            : new ConversionResult(0, ConversionStatus.OutOfRepresentableRange);

    private static int BitLength(long v) => 64 - System.Numerics.BitOperations.LeadingZeroCount((ulong)v);
}
