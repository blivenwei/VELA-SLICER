using System;
using System.Globalization;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.Validation;

/// <summary>数值文本的写法特征（只记录，由规则判定）。</summary>
[Flags]
public enum NumberTraits : byte
{
    None = 0,

    /// <summary>带正号（S-GC-000 禁止）。</summary>
    PlusSign = 1,

    /// <summary>省略整数部分的 0（<c>.65</c>）。</summary>
    OmittedIntegerZero = 2,

    /// <summary>整数部分有多余前导零（<c>01.5</c>）。</summary>
    LeadingZero = 4,

    /// <summary>小数超过 6 位，经 Rounding.HalfUp 舍入一次。</summary>
    Rounded = 8,

    /// <summary>小数点后无数字（<c>5.</c>）。</summary>
    TrailingDot = 16,
}

/// <summary>
/// G-code 数值的精确定点表示：值 × 10⁶ 存为 long（XYZ 即 nm、E 即 nm 线材、F 即 nm/min、温度即 10⁻⁶ °C）。不经 double。
/// </summary>
public readonly record struct GcodeNumber(long Micros, NumberTraits Traits)
{
    /// <summary>10⁶。</summary>
    public const long Scale = 1_000_000;

    /// <summary>整数部分最多位数（|值| &lt; 10¹²，保证 × 10⁶ 不溢出 long）。</summary>
    public const int MaxIntegerDigits = 12;

    private const int MaxFractionDigits = 24;

    /// <summary>值是否为整数。</summary>
    public bool IsInteger => Micros % Scale == 0;

    /// <summary>由整数构造。</summary>
    public static GcodeNumber FromInteger(long value) => new(checked(value * Scale), NumberTraits.None);

    /// <summary>取整数值；不是整数或超出 int 范围时返回 false。</summary>
    public bool TryGetInt32(out int value)
    {
        value = 0;
        if (!IsInteger)
        {
            return false;
        }

        long v = Micros / Scale;
        if (v < int.MinValue || v > int.MaxValue)
        {
            return false;
        }

        value = (int)v;
        return true;
    }

    /// <summary>
    /// 解析 <c>[+-]?(digits[.digits*]|.digits)</c>（ASCII）。不接受指数、空白与其他字符。
    /// 小数超过 6 位时按 S-GEO-001 舍入（中点向 +∞）；超过 24 位小数或整数部分超过 12 位有效数字时失败。
    /// </summary>
    public static bool TryParse(ReadOnlySpan<byte> text, out GcodeNumber number)
    {
        number = default;
        int i = 0;
        bool negative = false;
        var traits = NumberTraits.None;
        if (i < text.Length && (text[i] == (byte)'+' || text[i] == (byte)'-'))
        {
            negative = text[i] == (byte)'-';
            if (!negative)
            {
                traits |= NumberTraits.PlusSign;
            }

            i++;
        }

        long intPart = 0;
        int intDigits = 0;
        int significant = 0;
        while (i < text.Length && IsDigit(text[i]))
        {
            int d = text[i] - '0';
            if (significant > 0 || d != 0)
            {
                significant++;
                if (significant > MaxIntegerDigits)
                {
                    return false;
                }
            }

            intPart = (intPart * 10) + d;
            intDigits++;
            i++;
        }

        if (intDigits > 1 && text[i - intDigits] == (byte)'0')
        {
            traits |= NumberTraits.LeadingZero;
        }

        Int128 frac = 0;
        int fracDigits = 0;
        bool hasDot = false;
        if (i < text.Length && text[i] == (byte)'.')
        {
            hasDot = true;
            i++;
            while (i < text.Length && IsDigit(text[i]))
            {
                if (fracDigits == MaxFractionDigits)
                {
                    return false;
                }

                frac = (frac * 10) + (text[i] - '0');
                fracDigits++;
                i++;
            }
        }

        if (i != text.Length || (intDigits == 0 && fracDigits == 0))
        {
            return false;
        }

        if (intDigits == 0)
        {
            traits |= NumberTraits.OmittedIntegerZero;
        }

        if (hasDot && fracDigits == 0)
        {
            traits |= NumberTraits.TrailingDot;
        }

        long micros;
        if (fracDigits <= 6)
        {
            long f = (long)frac;
            for (int k = fracDigits; k < 6; k++)
            {
                f *= 10;
            }

            micros = (intPart * Scale) + f;
            if (negative)
            {
                micros = -micros;
            }
        }
        else
        {
            Int128 den = Pow10(fracDigits - 6);
            Int128 num = (intPart * Pow10(fracDigits)) + frac;
            if (negative)
            {
                num = -num;
            }

            Int128 r = Rounding.HalfUp(num, den);
            if (!Rounding.TryToInt64(r, out micros))
            {
                return false;
            }

            if (r * den != num)
            {
                traits |= NumberTraits.Rounded;
            }
        }

        number = new GcodeNumber(micros, traits);
        return true;
    }

    /// <summary>十进制文本（不变区域性，去尾零），只用于消息与报告。</summary>
    public string ToDecimalString()
    {
        long v = Micros;
        bool neg = v < 0;
        ulong a = neg ? (ulong)(-(v + 1)) + 1UL : (ulong)v;
        ulong ip = a / (ulong)Scale;
        ulong fp = a % (ulong)Scale;
        string s = ip.ToString(CultureInfo.InvariantCulture);
        if (fp != 0)
        {
            string f = fp.ToString("D6", CultureInfo.InvariantCulture).TrimEnd('0');
            s = s + "." + f;
        }

        return neg ? "-" + s : s;
    }

    /// <inheritdoc/>
    public override string ToString() => ToDecimalString();

    private static bool IsDigit(byte b) => b >= (byte)'0' && b <= (byte)'9';

    private static Int128 Pow10(int n)
    {
        Int128 r = 1;
        for (int k = 0; k < n; k++)
        {
            r *= 10;
        }

        return r;
    }
}
