using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Config;

public enum TypedKind
{
    Nil,
    Real,
    Whole,
    Bool,
    Percent,

    /// <summary>Enum literal, string, or unverified text.</summary>
    Text,
    Point,
    PointsGroup,
}

/// <summary>Typed value of one element: a pure function of the element text and the key's type. Floats are binary64, -0 as +0; percent
/// keeps the number before '%'.</summary>
public readonly struct TypedElement : IEquatable<TypedElement>
{
    private readonly double[]? points;

    private TypedElement(TypedKind kind, double number, long integer, string? text, double[]? points)
    {
        Kind = kind;
        Number = number;
        IntegerValue = integer;
        Text = text;
        this.points = points;
    }

    public TypedKind Kind { get; }

    /// <summary>Float / Percent value, or X of a point.</summary>
    public double Number { get; }

    /// <summary>Int value, or 0/1 for Bool.</summary>
    public long IntegerValue { get; }

    public string? Text { get; }

    /// <summary>Point coordinates as x0, y0, x1, y1, …</summary>
    public ReadOnlySpan<double> Points => points;

    public static TypedElement Nil => new(TypedKind.Nil, 0, 0, null, null);

    public static TypedElement FromFloat(double v) => new(TypedKind.Real, v == 0 ? 0.0 : v, 0, null, null);

    public static TypedElement FromPercent(double v) => new(TypedKind.Percent, v == 0 ? 0.0 : v, 0, null, null);

    public static TypedElement FromInt(long v) => new(TypedKind.Whole, 0, v, null, null);

    public static TypedElement FromBool(bool v) => new(TypedKind.Bool, 0, v ? 1 : 0, null, null);

    public static TypedElement FromText(string v) => new(TypedKind.Text, 0, 0, v, null);

    public static TypedElement FromPoint(double x, double y) => new(TypedKind.Point, 0, 0, null, [x == 0 ? 0.0 : x, y == 0 ? 0.0 : y]);

    public static TypedElement FromPoints(double[] xy) => new(TypedKind.PointsGroup, 0, 0, null, xy);

    public bool Equals(TypedElement other)
    {
        if (Kind != other.Kind)
        {
            return false;
        }

        return Kind switch
        {
            TypedKind.Nil => true,
            TypedKind.Real or TypedKind.Percent => BitConverter.DoubleToInt64Bits(Number) == BitConverter.DoubleToInt64Bits(other.Number),
            TypedKind.Whole or TypedKind.Bool => IntegerValue == other.IntegerValue,
            TypedKind.Text => string.Equals(Text, other.Text, StringComparison.Ordinal),
            _ => Points.SequenceEqual(other.Points),
        };
    }

    public override bool Equals(object? obj) => obj is TypedElement t && Equals(t);

    public override int GetHashCode() => throw new NotSupportedException("typed elements are not hash keys (S-GEO-001 D4)");

    public static bool operator ==(TypedElement left, TypedElement right) => left.Equals(right);

    public static bool operator !=(TypedElement left, TypedElement right) => !left.Equals(right);
}

/// <summary>Element parsing by key type.</summary>
public static class ConfigTypes
{
    public const string NilText = "nil";

    /// <summary>True when an element text is `nil`, or several `nil` joined by `,`. The one helper for "no override".</summary>
    public static bool IsAllNil(string elementText)
    {
        ArgumentNullException.ThrowIfNull(elementText);
        foreach (string piece in elementText.Split(','))
        {
            if (!string.Equals(piece, NilText, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Why an element failed to parse.</summary>
    public enum Failure
    {
        None,
        NumberSyntax,
        IntSyntax,
        BoolValue,
        UnknownEnumValue,
        PointSyntax,
    }

    /// <summary>Parses one element text by the appendix type. <paramref name="inVector"/> enables `nil`.</summary>
    public static bool TryParseElement(KeyDefinition def, string text, bool inVector, out TypedElement value, out Failure failure)
    {
        ArgumentNullException.ThrowIfNull(def);
        return TryParseElement(def, def.Type, text, inVector, out value, out failure);
    }

    /// <summary>
    /// The type a typed read parses with: the confirmed dimension wins over appendix A's inferred type (e.g. `infill_direction` = 22.5).
    /// A "无量纲（整数）" confirmation of a float key reads an integer; "`mm` 或百分比" of a percent or float key reads either form; other
    /// combinations keep the appendix type.
    /// </summary>
    public static ConfigValueType ReadType(KeyDefinition def, KeyDimension confirmed)
    {
        ArgumentNullException.ThrowIfNull(def);
        return (confirmed, def.Type) switch
        {
            (KeyDimension.NonLength or KeyDimension.Length or KeyDimension.ZLength, ConfigValueType.IntNumber or ConfigValueType.IntEnumCode) => ConfigValueType.FloatNumber,
            (KeyDimension.NonLength, ConfigValueType.Bool) => ConfigValueType.FloatNumber, // print_flow_ratio: appendix A infers bool
            (KeyDimension.NonLengthOrPercent, ConfigValueType.FloatNumber or ConfigValueType.IntNumber or ConfigValueType.Percent) => ConfigValueType.FloatOrPercent,
            (KeyDimension.WholeNumber, ConfigValueType.FloatNumber) => ConfigValueType.IntNumber,
            (KeyDimension.LengthOrPercent, ConfigValueType.Percent or ConfigValueType.FloatNumber) => ConfigValueType.FloatOrPercent,
            _ => def.Type,
        };
    }

    /// <summary>Parses one element text as <paramref name="type"/> (see <see cref="ReadType"/>); enum values still come from <paramref name="def"/>.</summary>
    public static bool TryParseElement(KeyDefinition def, ConfigValueType type, string text, bool inVector, out TypedElement value, out Failure failure)
    {
        ArgumentNullException.ThrowIfNull(def);
        ArgumentNullException.ThrowIfNull(text);
        failure = Failure.None;
        value = default;
        if (inVector && string.Equals(text, NilText, StringComparison.Ordinal))
        {
            value = TypedElement.Nil;
            return true;
        }

        switch (type)
        {
            case ConfigValueType.FloatNumber:
                // 尾随一个 `%` 照原版略去、按数读〔Lix `Config.hpp`：浮点键以 istringstream 读数，`%` 留在流里不读〕。
                if (ConfigNumber.TryParseDouble(text.EndsWith('%') ? text.AsSpan(0, text.Length - 1) : text, out double f))
                {
                    value = TypedElement.FromFloat(f);
                    return true;
                }

                failure = Failure.NumberSyntax;
                return false;
            case ConfigValueType.IntNumber:
            case ConfigValueType.IntEnumCode:
                // 整数键带 `%` 仍不合法：原版按数读，但耗材号、头号等整数另有多处按原文自读，
                // 只在这里放开会让各路径对同一值读法不一（漏算用到的耗材，漏查温度），保留更严。
                if (ConfigNumber.TryParseInt(text, out int iv))
                {
                    value = TypedElement.FromInt(iv);
                    return true;
                }

                failure = Failure.IntSyntax;
                return false;
            case ConfigValueType.Percent:
                // `%` 可省〔Lix `Config.hpp` `ConfigOptionPercent::deserialize`："don't try to parse the trailing % since it's optional"〕。
                if (ConfigNumber.TryParseDouble(text.EndsWith('%') ? text.AsSpan(0, text.Length - 1) : text, out double pc))
                {
                    value = TypedElement.FromPercent(pc);
                    return true;
                }

                failure = Failure.NumberSyntax;
                return false;
            case ConfigValueType.FloatOrPercent:
                if (text.EndsWith('%'))
                {
                    if (ConfigNumber.TryParseDouble(text.AsSpan(0, text.Length - 1), out double fp))
                    {
                        value = TypedElement.FromPercent(fp);
                        return true;
                    }
                }
                else if (ConfigNumber.TryParseDouble(text, out double fa))
                {
                    value = TypedElement.FromFloat(fa);
                    return true;
                }

                failure = Failure.NumberSyntax;
                return false;
            case ConfigValueType.Bool:
                if (text is "0" or "1")
                {
                    value = TypedElement.FromBool(text == "1");
                    return true;
                }

                failure = Failure.BoolValue;
                return false;
            case ConfigValueType.Enum:
                if (def.IsKnownEnumValue(text))
                {
                    value = TypedElement.FromText(text);
                    return true;
                }

                failure = Failure.UnknownEnumValue;
                return false;
            case ConfigValueType.Point:
                if (TryParsePoint(text, out double x, out double y))
                {
                    value = TypedElement.FromPoint(x, y);
                    return true;
                }

                failure = Failure.PointSyntax;
                return false;
            case ConfigValueType.PointsGroups:
                if (TryParsePointsGroup(text, out double[]? xy))
                {
                    value = TypedElement.FromPoints(xy);
                    return true;
                }

                failure = Failure.PointSyntax;
                return false;
            default:
                value = TypedElement.FromText(text);
                return true;
        }
    }

    public static string Describe(Failure failure) => failure switch
    {
        Failure.NumberSyntax => "not a configuration number (S-CFG-001 3.2.8)",
        Failure.IntSyntax => "not a 32-bit integer (S-CFG-001 3.2.8)",
        Failure.BoolValue => "bool accepts only 0 or 1 (S-CFG-001 3.2.8)",
        Failure.UnknownEnumValue => "enum value not among the known values (S-CFG-001 3.8.4(d))",
        Failure.PointSyntax => "not a point 'XxY' (S-CFG-001 3.2.2)",
        _ => "ok",
    };

    /// <summary>`X` and `Y` joined by a lower-case 'x'.</summary>
    public static bool TryParsePoint(ReadOnlySpan<char> text, out double x, out double y)
    {
        x = 0;
        y = 0;
        // 原版标量点两种写法都认："x,y" 与 "xXy"〔Lix：Config.hpp ConfigOptionPoint::deserialize〕。
        int sep = text.IndexOf('x');
        if (sep < 0)
        {
            sep = text.IndexOf(',');
        }

        return sep > 0
            && ConfigNumber.TryParseDouble(text[..sep], out x)
            && ConfigNumber.TryParseDouble(text[(sep + 1)..], out y);
    }

    /// <summary>Points joined by ',' (points_groups element).</summary>
    public static bool TryParsePointsGroup(string text, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out double[]? xy)
    {
        xy = null;
        var list = new List<double>();
        foreach (string part in text.Split(','))
        {
            if (!TryParsePoint(part, out double x, out double y))
            {
                return false;
            }

            list.Add(x);
            list.Add(y);
        }

        xy = list.ToArray();
        return true;
    }
}
