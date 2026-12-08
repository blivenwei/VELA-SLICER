using System;
using System.Collections.Generic;
using System.Globalization;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.Macro;

internal enum MacroFunctionId
{
    Min,
    Max,
    Int,
    Round,
    Floor,
    Ceil,
    Digits,
    ZDigits,
    InterpolateTable,
    OneOf,
    Size,
    Empty,
    IsNil,
    Random,
    RegexReplace,
}

internal sealed record MacroFunction(string Name, MacroFunctionId Id, int MinArgs, int MaxArgs, bool Implemented)
{
    public string ArityText => MinArgs == MaxArgs
        ? MinArgs.ToString(CultureInfo.InvariantCulture) + " argument(s)"
        : MaxArgs == int.MaxValue
            ? "at least " + MinArgs.ToString(CultureInfo.InvariantCulture) + " arguments"
            : MinArgs.ToString(CultureInfo.InvariantCulture) + " to " + MaxArgs.ToString(CultureInfo.InvariantCulture) + " arguments";
}

/// <summary>Function table and the pure numeric parts of the functions. <c>regex_replace</c> is known to the parser but not
/// implemented (the static scan reports MACRO_UNSUPPORTED_FUNC).</summary>
internal static class MacroFunctions
{
    private static readonly Dictionary<string, MacroFunction> Table = Build();

    public static bool TryGet(string name, out MacroFunction? function) => Table.TryGetValue(name, out function);

    public static bool IsImplemented(string name) => Table.TryGetValue(name, out MacroFunction? f) && f.Implemented;

    private static Dictionary<string, MacroFunction> Build()
    {
        var list = new MacroFunction[]
        {
            new("min", MacroFunctionId.Min, 2, int.MaxValue, true),
            new("max", MacroFunctionId.Max, 2, int.MaxValue, true),
            new("int", MacroFunctionId.Int, 1, 1, true),
            new("round", MacroFunctionId.Round, 1, 1, true),
            new("floor", MacroFunctionId.Floor, 1, 1, true),
            new("ceil", MacroFunctionId.Ceil, 1, 1, true),
            new("digits", MacroFunctionId.Digits, 2, 3, true),
            new("zdigits", MacroFunctionId.ZDigits, 2, 3, true),
            new("interpolate_table", MacroFunctionId.InterpolateTable, 2, int.MaxValue, true),
            new("one_of", MacroFunctionId.OneOf, 2, int.MaxValue, true),
            new("size", MacroFunctionId.Size, 1, 1, true),
            new("empty", MacroFunctionId.Empty, 1, 1, true),
            new("is_nil", MacroFunctionId.IsNil, 1, 1, true),
            new("random", MacroFunctionId.Random, 2, 2, true),
            new("regex_replace", MacroFunctionId.RegexReplace, 3, 3, false),
        };
        var table = new Dictionary<string, MacroFunction>(StringComparer.Ordinal);
        foreach (MacroFunction f in list)
        {
            table.Add(f.Name, f);
        }

        return table;
    }

    /// <summary>Nearest integer, midpoint toward +∞ (<see cref="Rounding.HalfUp"/>). False when the result is outside int64.</summary>
    public static bool TryRound(double v, out long result)
    {
        LengthConversion.Decompose(v, out bool negative, out long mantissa, out int exponent);
        Int128 r;
        if (mantissa == 0)
        {
            r = Int128.Zero;
        }
        else if (exponent >= 0)
        {
            if (exponent > 11)
            {
                result = 0;
                return false;
            }

            r = (Int128)mantissa << exponent;
            r = negative ? -r : r;
        }
        else if (-exponent > 120)
        {
            r = Int128.Zero;
        }
        else
        {
            r = Rounding.HalfUp(negative ? -(Int128)mantissa : mantissa, Int128.One << -exponent);
        }

        return Rounding.TryToInt64(r, out result);
    }

    /// <summary>Converts an integral double to int64 when it lies in [−2^63, 2^63).</summary>
    public static bool TryIntegralToInt64(double integral, out long result)
    {
        if (integral >= -9223372036854775808.0 && integral < 9223372036854775808.0)
        {
            result = (long)integral;
            return true;
        }

        result = 0;
        return false;
    }

    /// <summary><c>digits</c>/<c>zdigits</c> text: rounded to <paramref name="decimals"/> places, trailing zeros kept, no "-" when the
    /// rounded value is zero, left-padded to <paramref name="width"/> with spaces or (zdigits) zeros after the sign.</summary>
    public static string FormatDigits(MacroValue x, int width, int decimals, bool zeroPad)
    {
        string body;
        if (x.Kind == MacroValueKind.Int)
        {
            body = x.IntValue.ToString(CultureInfo.InvariantCulture);
            if (decimals > 0)
            {
                body += "." + new string('0', decimals);
            }
        }
        else
        {
            body = MacroNumberText.FormatFloat(x.FloatValue, decimals, trimTrailingZeros: false);
        }

        if (body.Length >= width)
        {
            return body;
        }

        if (!zeroPad)
        {
            return new string(' ', width - body.Length) + body;
        }

        bool negative = body.StartsWith('-');
        string digits = negative ? body[1..] : body;
        return (negative ? "-" : string.Empty) + new string('0', width - body.Length) + digits;
    }
}
