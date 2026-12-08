using System;
using System.Globalization;

namespace SlicerNet.Core.Config;

/// <summary>
/// Configuration number grammar and evaluation: optional '-', at least one integer digit, optional '.' followed by at least one
/// digit, optional exponent. No '+', no ".5", no "5.", no whitespace, no inf/nan.
/// </summary>
public static class ConfigNumber
{
    public static bool IsLiteral(ReadOnlySpan<char> text)
    {
        int i = 0;
        int n = text.Length;
        if (i < n && text[i] == '-')
        {
            i++;
        }

        int intDigits = 0;
        while (i < n && char.IsAsciiDigit(text[i]))
        {
            i++;
            intDigits++;
        }

        if (intDigits == 0)
        {
            return false;
        }

        if (i < n && text[i] == '.')
        {
            i++;
            int frac = 0;
            while (i < n && char.IsAsciiDigit(text[i]))
            {
                i++;
                frac++;
            }

            if (frac == 0)
            {
                return false;
            }
        }

        if (i < n && (text[i] == 'e' || text[i] == 'E'))
        {
            i++;
            if (i < n && (text[i] == '+' || text[i] == '-'))
            {
                i++;
            }

            int exp = 0;
            while (i < n && char.IsAsciiDigit(text[i]))
            {
                i++;
                exp++;
            }

            if (exp == 0)
            {
                return false;
            }
        }

        return i == n;
    }

    /// <summary>binary64 value of a literal; false for grammar errors and non-finite results. -0 becomes +0.</summary>
    public static bool TryParseDouble(ReadOnlySpan<char> text, out double value)
    {
        value = 0;
        if (!IsLiteral(text) || !double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) || !double.IsFinite(v))
        {
            return false;
        }

        value = v == 0 ? 0.0 : v;
        return true;
    }

    /// <summary>int: optional '-' and digits only, 32-bit signed range.</summary>
    public static bool TryParseInt(ReadOnlySpan<char> text, out int value)
    {
        value = 0;
        int i = 0;
        if (text.Length > 0 && text[0] == '-')
        {
            i = 1;
        }

        if (i == text.Length)
        {
            return false;
        }

        for (int j = i; j < text.Length; j++)
        {
            if (!char.IsAsciiDigit(text[j]))
            {
                return false;
            }
        }

        return int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
    }

    /// <summary>
    /// Text for a newly generated float: fixed point, trailing zeros removed, integer 0 kept, no "-0", no exponent, at most 6 significant digits,
    /// exact value rounded half toward +∞. Delegates to the exact Numerics core (<see
    /// cref="Numerics.NumberFormatter.FormatSignificant(double, int, Span{byte}, Numerics.NumberFormatOptions)"/>
    /// with 6 digits); supported range |v| &lt; 2^53.
    /// </summary>
    public static string FormatGeneratedFloat(double value)
    {
        if (!double.IsFinite(value) || Math.Abs(value) >= 9007199254740992.0)
        {
            throw new ArgumentOutOfRangeException(nameof(value), "generated config numbers must be finite and |v| < 2^53");
        }

        Span<byte> buf = stackalloc byte[Numerics.NumberFormatter.MaxSignificantLength];
        int len = Numerics.NumberFormatter.FormatSignificant(value, 6, buf);
        return System.Text.Encoding.ASCII.GetString(buf[..len]);
    }

    /// <summary>Exact decimal text of an int (all digits, never 6-significant-digit rounding).</summary>
    public static string FormatInt(long value) => value.ToString(CultureInfo.InvariantCulture);
}
