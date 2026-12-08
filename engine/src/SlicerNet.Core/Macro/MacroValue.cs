using System;

namespace SlicerNet.Core.Macro;

internal enum MacroValueKind : byte
{
    /// <summary>A <c>nil</c> element of a nullable vector; usable only by <c>is_nil</c>.</summary>
    Nil,
    Int,
    Float,
    Bool,
    String,
    Vector,

    Regex,

    Unknown,
}

/// <summary>One template value. Vectors have value semantics: the element array is never mutated after construction; element
/// assignment builds a new array.</summary>
internal readonly struct MacroValue
{
    private readonly long bits;
    private readonly object? reference;

    private MacroValue(MacroValueKind kind, long bits, object? reference)
    {
        Kind = kind;
        this.bits = bits;
        this.reference = reference;
    }

    public MacroValueKind Kind { get; }

    public static MacroValue Nil => new(MacroValueKind.Nil, 0, null);

    public static MacroValue Unknown => new(MacroValueKind.Unknown, 0, null);

    public static MacroValue True => new(MacroValueKind.Bool, 1, null);

    public static MacroValue False => new(MacroValueKind.Bool, 0, null);

    public bool IsNumeric => Kind is MacroValueKind.Int or MacroValueKind.Float;

    public long IntValue => bits;

    public double FloatValue => BitConverter.Int64BitsToDouble(bits);

    public bool BoolValue => bits != 0;

    public string StringValue => (string)reference!;

    public int Length => ((MacroValue[])reference!).Length;

    internal System.Text.RegularExpressions.Regex RegexValue => (System.Text.RegularExpressions.Regex)reference!;

    public string? PlaceholderText => Kind == MacroValueKind.Float ? reference as string : null;

    /// <summary>Elements of a vector (read-only view).</summary>
    public ReadOnlySpan<MacroValue> Elements => (MacroValue[])reference!;

    public static MacroValue Int(long value) => new(MacroValueKind.Int, value, null);

    public static MacroValue Float(double value) => new(MacroValueKind.Float, BitConverter.DoubleToInt64Bits(value), null);

    public static MacroValue Float(double value, string placeholderText)
    {
        ArgumentNullException.ThrowIfNull(placeholderText);
        return new(MacroValueKind.Float, BitConverter.DoubleToInt64Bits(value), placeholderText);
    }

    public static MacroValue Bool(bool value) => value ? True : False;

    public static MacroValue String(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return new(MacroValueKind.String, 0, value);
    }

    /// <summary>A vector; the elements are copied. Elements must not be vectors or regexes.</summary>
    public static MacroValue Vector(ReadOnlySpan<MacroValue> elements)
    {
        foreach (MacroValue e in elements)
        {
            if (e.Kind is MacroValueKind.Vector or MacroValueKind.Regex)
            {
                throw new ArgumentException("vector elements must be scalars", nameof(elements));
            }
        }

        return new(MacroValueKind.Vector, 0, elements.ToArray());
    }

    /// <summary>Takes ownership of <paramref name="elements"/> (caller must not modify it afterwards).</summary>
    internal static MacroValue VectorOwned(MacroValue[] elements) => new(MacroValueKind.Vector, 0, elements);

    internal static MacroValue Regex(System.Text.RegularExpressions.Regex regex) => new(MacroValueKind.Regex, 0, regex);

    internal MacroValue WithElement(int index, MacroValue element)
    {
        var copy = (MacroValue[])((MacroValue[])reference!).Clone();
        copy[index] = element;
        return VectorOwned(copy);
    }

    /// <summary>Type name used in diagnostics.</summary>
    public string TypeName => Kind switch
    {
        MacroValueKind.Nil => "nil",
        MacroValueKind.Int => "int",
        MacroValueKind.Float => "float",
        MacroValueKind.Bool => "bool",
        MacroValueKind.String => "string",
        MacroValueKind.Vector => "vector",
        MacroValueKind.Regex => "regex",
        _ => "unknown",
    };
}
