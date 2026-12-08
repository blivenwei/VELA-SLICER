using System;
using System.Numerics;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.ToolChange;

/// <summary>
/// 精确有理数：配置中的 binary64 值取其精确二进制有理值后在整数域运算，结果经 <see cref="HalfUpToInt64"/> 或 <see cref="CeilingToInt64"/> 一次取整。
/// 分母恒为正；不约分（只用于比较与一次取整，值相同即结果相同）。
/// <para>
/// BigInteger 为登记例外：交叉积约 142 位、N_j 分子约 131 位、负指数的分母可达 2^1074，Int128 不够。
/// 只用于每事件 / 每层常数次的配置值运算，结果经 checked 取整回 long。
/// </para>
/// </summary>
internal readonly struct ExactRational : IComparable<ExactRational>
{
    public ExactRational(BigInteger numerator, BigInteger denominator)
    {
        if (denominator.IsZero)
        {
            throw new DivideByZeroException("ExactRational: zero denominator");
        }

        if (denominator.Sign < 0)
        {
            numerator = -numerator;
            denominator = -denominator;
        }

        Numerator = numerator;
        Denominator = denominator;
    }

    public BigInteger Numerator { get; }

    public BigInteger Denominator { get; }

    public bool IsPositive => Numerator.Sign > 0;

    public static ExactRational FromInt(BigInteger value) => new(value, BigInteger.One);

    /// <summary>有限 binary64 的精确值 ±m·2^e。</summary>
    public static ExactRational FromDouble(double value)
    {
        if (!double.IsFinite(value))
        {
            throw new ArgumentOutOfRangeException(nameof(value), "configuration value must be finite");
        }

        LengthConversion.Decompose(value, out bool negative, out long mantissa, out int exponent);
        if (mantissa == 0)
        {
            return FromInt(BigInteger.Zero);
        }

        // 去掉尾随 0 位，缩小分母。
        while ((mantissa & 1) == 0)
        {
            mantissa >>= 1;
            exponent++;
        }

        // BigInteger：负指数的分母 2^(−e) 最大 2^1074。
        BigInteger m = negative ? -mantissa : mantissa;
        return exponent >= 0
            ? new ExactRational(m << exponent, BigInteger.One)
            : new ExactRational(m, BigInteger.One << -exponent);
    }

    public static ExactRational operator *(ExactRational a, ExactRational b) =>
        new(a.Numerator * b.Numerator, a.Denominator * b.Denominator);

    public static ExactRational operator /(ExactRational a, ExactRational b) =>
        new(a.Numerator * b.Denominator, a.Denominator * b.Numerator);

    public static ExactRational operator +(ExactRational a, ExactRational b) =>
        new((a.Numerator * b.Denominator) + (b.Numerator * a.Denominator), a.Denominator * b.Denominator);

    public static ExactRational operator -(ExactRational a, ExactRational b) =>
        new((a.Numerator * b.Denominator) - (b.Numerator * a.Denominator), a.Denominator * b.Denominator);

    public static ExactRational Min(ExactRational a, ExactRational b) => a.CompareTo(b) <= 0 ? a : b;

    public static ExactRational Max(ExactRational a, ExactRational b) => a.CompareTo(b) >= 0 ? a : b;

    // BigInteger：交叉积约 142 位。
    public int CompareTo(ExactRational other) =>
        (Numerator * other.Denominator).CompareTo(other.Numerator * Denominator);

    /// <summary>最近整数、中点向 +∞。</summary>
    public long HalfUpToInt64() => checked((long)FloorDiv((2 * Numerator) + Denominator, 2 * Denominator));

    public long CeilingToInt64() => checked((long)-FloorDiv(-Numerator, Denominator));

    public long FloorToInt64() => checked((long)FloorDiv(Numerator, Denominator));

    public override bool Equals(object? obj) => obj is ExactRational r && CompareTo(r) == 0;

    public override int GetHashCode() => throw new NotSupportedException("ExactRational is not a hash key");

    public static bool operator ==(ExactRational left, ExactRational right) => left.CompareTo(right) == 0;

    public static bool operator !=(ExactRational left, ExactRational right) => left.CompareTo(right) != 0;

    public static bool operator <(ExactRational left, ExactRational right) => left.CompareTo(right) < 0;

    public static bool operator <=(ExactRational left, ExactRational right) => left.CompareTo(right) <= 0;

    public static bool operator >(ExactRational left, ExactRational right) => left.CompareTo(right) > 0;

    public static bool operator >=(ExactRational left, ExactRational right) => left.CompareTo(right) >= 0;

    /// <summary>向 −∞ 取整的整除，den &gt; 0。</summary>
    public static BigInteger FloorDiv(BigInteger num, BigInteger den)
    {
        BigInteger q = BigInteger.DivRem(num, den, out BigInteger r);
        return r.Sign < 0 ? q - 1 : q;
    }

    /// <summary>向 +∞ 取整的整除，den &gt; 0。</summary>
    public static BigInteger CeilDiv(BigInteger num, BigInteger den) => -FloorDiv(-num, den);
}
