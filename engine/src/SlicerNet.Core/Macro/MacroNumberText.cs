using System;
using System.Globalization;
using System.Numerics;
using System.Text;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.Macro;

/// <summary>
/// The float-to-text paths. <see cref="FormatFloat"/> (fixed form; <c>digits</c>/<c>zdigits</c>): exact decimal value of any finite
/// binary64 rounded to <c>decimals</c> ∈ [0, 20] places with ties toward +∞,
/// no exponent, no "+", no "-0"; trailing zeros removed unless <c>trimTrailingZeros</c> is false. <see cref="FormatOutput"/> is the
/// text of a float value in <c>{}</c>.
/// </summary>
internal static class MacroNumberText
{
    /// <summary>Significant digits of the reference engine's float output (<c>std::ostream</c> default precision).</summary>
    public const int OutputPrecision = 6;

    public static string FormatFloat(double value, int decimals, bool trimTrailingZeros = true)
    {
        Span<byte> buffer = stackalloc byte[NumberFormatter.MaxExactLength];
        int n = NumberFormatter.FormatDoubleExact(value, decimals, buffer, new NumberFormatOptions(trimTrailingZeros));
        return Encoding.ASCII.GetString(buffer[..n]);
    }

    /// <summary>
    /// Text of a float in <c>{}</c>, in string <c>+</c> and in a computed legacy placeholder: <c>%g</c> with 6 significant digits as
    /// the reference engine's <c>std::ostringstream</c>
    /// (OrcaSlicer <c>expr::to_string</c>), exact binary64 value, ties to even (MSVC UCRT); trailing zeros and a bare point removed;
    /// <c>-0</c> for negative zero.
    /// Values whose rounded decimal exponent is &lt; −4 or ≥ 6 take the exponent form in the reference engine (<c>1e+06</c>); the U1
    /// firmware splits parameters at letters
    /// (u1-klipper <c>klippy/gcode.py</c>), so <c>X1e+06</c> would read as <c>X1 E+06</c>. Those values keep the fixed 6-decimal text
    /// of <see cref="FormatFloat"/> (a deliberate difference from the original).
    /// </summary>
    public static string FormatOutput(double value) => FormatGeneral(value, OutputPrecision) ?? FormatFloat(value, OutputPrecision);

    /// <summary>
    /// <c>%g</c> text of a finite double with <paramref name="precision"/> significant digits (exact value, ties to even), or null when <c>%g</c> would use the
    /// exponent form (rounded decimal exponent &lt; −4 or ≥ <paramref name="precision"/>).
    /// </summary>
    public static string? FormatGeneral(double value, int precision)
    {
        if (!double.IsFinite(value))
        {
            throw new ArgumentOutOfRangeException(nameof(value), "finite values only");
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(precision, 1);
        bool negative = double.IsNegative(value);
        string sign = negative ? "-" : string.Empty;
        if (value == 0)
        {
            return sign + "0";                                          // ostream writes "-0" for negative zero
        }

        // Exact decimal value: |value| = digits × 10^scale.
        long bits = BitConverter.DoubleToInt64Bits(value);
        int biased = (int)((bits >> 52) & 0x7FF);
        long fraction = bits & 0xFFFFFFFFFFFFFL;
        long mantissa = biased == 0 ? fraction : fraction | (1L << 52);
        int exp2 = (biased == 0 ? 1 : biased) - 1075;
        BigInteger n;
        int scale;
        if (exp2 >= 0)
        {
            n = new BigInteger(mantissa) << exp2;
            scale = 0;
        }
        else
        {
            n = new BigInteger(mantissa) * BigInteger.Pow(5, -exp2);
            scale = exp2;
        }

        string digits = n.ToString(CultureInfo.InvariantCulture);
        int exponent = digits.Length - 1 + scale;                       // decimal exponent of the leading digit
        string kept;
        if (digits.Length <= precision)
        {
            kept = digits;
        }
        else
        {
            kept = digits[..precision];
            char next = digits[precision];
            bool restNonZero = digits.AsSpan(precision + 1).TrimEnd('0').Length > 0;
            bool up = next > '5' || (next == '5' && (restNonZero || ((kept[^1] - '0') & 1) == 1));
            if (up)
            {
                BigInteger k = BigInteger.Parse(kept, CultureInfo.InvariantCulture) + 1;
                kept = k.ToString(CultureInfo.InvariantCulture);
                if (kept.Length > precision)
                {
                    kept = kept[..precision];                           // 999…9 + 1 = 100…0: one more integer digit
                    exponent++;
                }
            }
        }

        if (exponent < -4 || exponent >= precision)
        {
            return null;
        }

        var sb = new StringBuilder(sign);
        if (exponent < 0)
        {
            sb.Append("0.").Append('0', -exponent - 1).Append(kept);
        }
        else if (kept.Length <= exponent + 1)
        {
            sb.Append(kept).Append('0', exponent + 1 - kept.Length);
        }
        else
        {
            sb.Append(kept, 0, exponent + 1).Append('.').Append(kept, exponent + 1, kept.Length - exponent - 1);
        }

        string text = sb.ToString();
        if (text.Contains('.', StringComparison.Ordinal))
        {
            text = text.TrimEnd('0').TrimEnd('.');
        }

        return text;
    }
}
