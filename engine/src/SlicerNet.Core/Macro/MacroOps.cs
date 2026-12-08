using System;
using System.Globalization;
using System.Text;

namespace SlicerNet.Core.Macro;

internal static class MacroOps
{
    private const double TwoPow63 = 9223372036854775808.0;

    public static string OpText(BinaryOp op) => op switch
    {
        BinaryOp.Add => "+",
        BinaryOp.Sub => "-",
        BinaryOp.Mul => "*",
        BinaryOp.Div => "/",
        BinaryOp.Mod => "%",
        BinaryOp.Eq => "==",
        BinaryOp.Ne => "!=",
        BinaryOp.Lt => "<",
        BinaryOp.Gt => ">",
        BinaryOp.Le => "<=",
        _ => ">=",
    };

    public static MacroValue Arithmetic(BinaryOp op, MacroValue a, MacroValue b, SourcePos opPos)
    {
        if (op == BinaryOp.Add && (a.Kind == MacroValueKind.String || b.Kind == MacroValueKind.String))
        {
            return MacroValue.String(ToText(a, opPos) + ToText(b, opPos));
        }

        if (!IsArithmetic(a) || !IsArithmetic(b))
        {
            throw new MacroError(MacroCodes.Type, opPos,
                "operator '" + OpText(op) + "' cannot be applied to " + a.TypeName + " and " + b.TypeName);
        }

        if (a.Kind != MacroValueKind.Float && b.Kind != MacroValueKind.Float)
        {
            return MacroValue.Int(IntArithmetic(op, AsInt(a), AsInt(b), opPos));
        }

        double x = AsDouble(a);
        double y = AsDouble(b);
        double r;
        switch (op)
        {
            case BinaryOp.Add:
                r = x + y;
                break;
            case BinaryOp.Sub:
                r = x - y;
                break;
            case BinaryOp.Mul:
                r = x * y;
                break;
            case BinaryOp.Div:
                if (y == 0)
                {
                    throw new MacroError(MacroCodes.Div0, opPos, "division by zero");
                }

                r = x / y;
                break;
            default:
                if (y == 0)
                {
                    throw new MacroError(MacroCodes.Div0, opPos, "modulo by zero");
                }

                // Truncated remainder (fmod; exact in IEEE 754); −0.0 is returned as +0.0.
                r = x % y;
                if (r == 0)
                {
                    r = 0.0;
                }

                break;
        }

        return MacroValue.Float(CheckFinite(r, opPos, OpText(op)));
    }

    private static long IntArithmetic(BinaryOp op, long x, long y, SourcePos opPos)
    {
        switch (op)
        {
            case BinaryOp.Add:
                {
                    long r = unchecked(x + y);
                    if (((x ^ r) & (y ^ r)) < 0)
                    {
                        throw Overflow(opPos, "+");
                    }

                    return r;
                }

            case BinaryOp.Sub:
                {
                    long r = unchecked(x - y);
                    if (((x ^ y) & (x ^ r)) < 0)
                    {
                        throw Overflow(opPos, "-");
                    }

                    return r;
                }

            case BinaryOp.Mul:
                {
                    Int128 p = (Int128)x * y;
                    if (p < long.MinValue || p > long.MaxValue)
                    {
                        throw Overflow(opPos, "*");
                    }

                    return (long)p;
                }

            case BinaryOp.Div:
                if (y == 0)
                {
                    throw new MacroError(MacroCodes.Div0, opPos, "division by zero");
                }

                if (y == -1)
                {
                    return x == long.MinValue ? throw Overflow(opPos, "/") : -x;
                }

                return x / y; // truncates toward zero
            default:
                if (y == 0)
                {
                    throw new MacroError(MacroCodes.Div0, opPos, "modulo by zero");
                }

                // MIN % -1 is 0; C# would throw, so −1 is special-cased.
                return y == -1 ? 0 : x % y;
        }
    }

    private static MacroError Overflow(SourcePos pos, string op) => new(MacroCodes.Overflow, pos, "integer overflow in '" + op + "'");

    public static double CheckFinite(double r, SourcePos pos, string what) =>
        double.IsFinite(r) ? r : throw new MacroError(MacroCodes.Overflow, pos, "result of '" + what + "' is not finite");

    public static MacroValue Negate(MacroValue v, SourcePos opPos, bool minus)
    {
        if (!IsArithmetic(v))
        {
            throw new MacroError(MacroCodes.Type, opPos, "unary '" + (minus ? "-" : "+") + "' cannot be applied to " + v.TypeName);
        }

        if (v.Kind == MacroValueKind.Float)
        {
            return minus ? MacroValue.Float(-v.FloatValue) : v;
        }

        long x = AsInt(v);
        if (!minus)
        {
            return MacroValue.Int(x);
        }

        return x == long.MinValue ? throw Overflow(opPos, "-") : MacroValue.Int(-x);
    }

    /// <summary>Comparison: numbers (bool as 0/1) by exact mathematical value, strings by Unicode code point; any other combination is
    /// E-TYPE.</summary>
    public static bool Compare(BinaryOp op, MacroValue a, MacroValue b, SourcePos opPos)
    {
        int c;
        if (a.Kind == MacroValueKind.String && b.Kind == MacroValueKind.String)
        {
            c = CodePointComparer.Instance.Compare(a.StringValue, b.StringValue);
        }
        else if (IsArithmetic(a) && IsArithmetic(b))
        {
            c = CompareNumbers(a, b);
        }
        else
        {
            string what = (a.Kind == MacroValueKind.String) != (b.Kind == MacroValueKind.String) && (IsArithmetic(a) || IsArithmetic(b))
                ? "cannot compare string with number"
                : "cannot compare " + a.TypeName + " with " + b.TypeName;
            throw new MacroError(MacroCodes.Type, opPos, what);
        }

        return op switch
        {
            BinaryOp.Eq => c == 0,
            BinaryOp.Ne => c != 0,
            BinaryOp.Lt => c < 0,
            BinaryOp.Gt => c > 0,
            BinaryOp.Le => c <= 0,
            _ => c >= 0,
        };
    }

    /// <summary>Exact three-way comparison of two numeric values (int64 and binary64 mixed, without converting the int to double).</summary>
    public static int CompareNumbers(MacroValue a, MacroValue b)
    {
        bool af = a.Kind == MacroValueKind.Float;
        bool bf = b.Kind == MacroValueKind.Float;
        if (!af && !bf)
        {
            return AsInt(a).CompareTo(AsInt(b));
        }

        if (af && bf)
        {
            double x = a.FloatValue;
            double y = b.FloatValue;
            return x < y ? -1 : x > y ? 1 : 0;
        }

        return af ? -CompareIntDouble(AsInt(b), a.FloatValue) : CompareIntDouble(AsInt(a), b.FloatValue);
    }

    /// <summary>Exact comparison of an int64 with a finite binary64: doubles outside [−2^63, 2^63) order directly; otherwise the
    /// integer is compared with floor(d) and, on a tie, the fractional part decides.</summary>
    public static int CompareIntDouble(long i, double d)
    {
        if (d >= TwoPow63)
        {
            return -1;
        }

        if (d < -TwoPow63)
        {
            return 1;
        }

        double fl = Math.Floor(d);
        long f = (long)fl; // fl ∈ [−2^63, 2^63): exact
        if (i < f)
        {
            return -1;
        }

        if (i > f)
        {
            return 1;
        }

        return fl == d ? 0 : -1;
    }

    public static bool Truth(MacroValue v, SourcePos errPos) => v.Kind switch
    {
        MacroValueKind.Bool => v.BoolValue,
        MacroValueKind.Int => v.IntValue != 0,
        MacroValueKind.Float => v.FloatValue != 0,
        _ => throw new MacroError(MacroCodes.Type, errPos, "condition must be a bool or a number, got " + v.TypeName),
    };

    /// <summary>Output text of a scalar (floats as %g with 6 significant digits; a bool in <c>{}</c> and in string <c>+</c> is
    /// <c>true</c> / <c>false</c>); E-TYPE for regex, vector and nil.</summary>
    public static string ToText(MacroValue v, SourcePos pos) => v.Kind switch
    {
        MacroValueKind.Int => v.IntValue.ToString(CultureInfo.InvariantCulture),
        MacroValueKind.Float => MacroNumberText.FormatOutput(v.FloatValue),   // 6 位有效数字（%g），照原版
        MacroValueKind.Bool => v.BoolValue ? "true" : "false",
        MacroValueKind.String => v.StringValue,
        MacroValueKind.Unknown => throw new MacroError(MacroCodes.UnknownPos, pos, "position element is unknown"),
        _ => throw new MacroError(MacroCodes.Type, pos, "a " + v.TypeName + " value cannot be converted to text"),
    };

    /// <summary>Output text of a legacy placeholder <c>[name]</c>: a bool key prints <c>1</c> / <c>0</c> as its config value does;
    /// otherwise <see cref="ToText"/>.</summary>
    public static string PlaceholderText(MacroValue v, SourcePos pos) => v.Kind == MacroValueKind.Bool ? (v.BoolValue ? "1" : "0") : ToText(v, pos);

    public static bool IsArithmetic(MacroValue v) => v.Kind is MacroValueKind.Int or MacroValueKind.Float or MacroValueKind.Bool;

    public static long AsInt(MacroValue v) => v.Kind == MacroValueKind.Bool ? (v.BoolValue ? 1 : 0) : v.IntValue;

    public static double AsDouble(MacroValue v) => v.Kind switch
    {
        MacroValueKind.Float => v.FloatValue,
        MacroValueKind.Bool => v.BoolValue ? 1.0 : 0.0,
        _ => v.IntValue,
    };
}

/// <summary>Orders strings by Unicode code point, unlike UTF-16 ordinal order for supplementary characters.</summary>
internal sealed class CodePointComparer : System.Collections.Generic.IComparer<string>
{
    public static CodePointComparer Instance { get; } = new();

    public int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y))
        {
            return 0;
        }

        if (x is null)
        {
            return -1;
        }

        if (y is null)
        {
            return 1;
        }

        int i = 0;
        int j = 0;
        while (i < x.Length && j < y.Length)
        {
            Rune.DecodeFromUtf16(x.AsSpan(i), out Rune a, out int na);
            Rune.DecodeFromUtf16(y.AsSpan(j), out Rune b, out int nb);
            // A lone surrogate decodes as U+FFFD; compare its raw unit so that distinct lone surrogates stay distinct and ordered.
            int ca = a == Rune.ReplacementChar && x[i] != '�' ? x[i] : a.Value;
            int cb = b == Rune.ReplacementChar && y[j] != '�' ? y[j] : b.Value;
            if (ca != cb)
            {
                return ca < cb ? -1 : 1;
            }

            i += na;
            j += nb;
        }

        return (x.Length - i).CompareTo(y.Length - j);
    }
}
