using System;

namespace SlicerNet.Core.Numerics;

/// <summary>
/// 256 位有符号定宽整数，引擎中替代 BigInteger 的唯一入口。
/// 二进制补码：低 128 位 <see cref="UInt128"/> + 高 128 位 <see cref="Int128"/>，取值 [−2^255, 2^255)。
/// 不分配、不用浮点；加、减、取负、乘在溢出时抛出 <see cref="OverflowException"/>（不回绕）。
/// </summary>
public readonly struct Int256 : IEquatable<Int256>, IComparable<Int256>
{
    private readonly UInt128 _lo;
    private readonly Int128 _hi;

    private Int256(Int128 hi, UInt128 lo)
    {
        _hi = hi;
        _lo = lo;
    }

    /// <summary>测试用：补码的 (高, 低) 128 位。</summary>
    internal (Int128 Hi, UInt128 Lo) Bits => (_hi, _lo);

    internal static Int256 FromBits(Int128 hi, UInt128 lo) => new(hi, lo);

    public static Int256 Zero => default;

    public static Int256 One => new(Int128.Zero, UInt128.One);

    /// <summary>−1 / 0 / +1。</summary>
    public int Sign => _hi < 0 ? -1 : (_hi == 0 && _lo == 0 ? 0 : 1);

    public static implicit operator Int256(Int128 v) => new(v < 0 ? Int128.NegativeOne : Int128.Zero, unchecked((UInt128)v));

    public static implicit operator Int256(long v) => (Int128)v;

    /// <summary>checked 转出：超出 Int128 时抛出。</summary>
    public static explicit operator Int128(Int256 v)
    {
        Int128 ext = unchecked((Int128)v._lo) < 0 ? Int128.NegativeOne : Int128.Zero;
        if (v._hi != ext)
        {
            throw new OverflowException("Int256: value out of Int128 range");
        }

        return unchecked((Int128)v._lo);
    }

    /// <summary>checked 转出：超出 long 时抛出。</summary>
    public static explicit operator long(Int256 v) => checked((long)(Int128)v);

    /// <summary>a·b 的精确积（|积| ≤ 2^254，不会溢出）。</summary>
    public static Int256 Multiply(Int128 a, Int128 b)
    {
        (UInt128 hi, UInt128 lo) = MultiplyMagnitude(Abs(a), Abs(b));
        Int256 m = new(unchecked((Int128)hi), lo);
        return (a < 0) != (b < 0) ? -m : m;
    }

    /// <summary>a·b 的精确积；超出 [−2^255, 2^255) 时抛出。</summary>
    public static Int256 Multiply(Int256 a, Int128 b)
    {
        bool neg = (a.Sign < 0) != (b < 0);
        (UInt128 aHi, UInt128 aLo) = a.Magnitude();
        UInt128 bm = Abs(b);
        (UInt128 p1Hi, UInt128 p1Lo) = MultiplyMagnitude(aLo, bm);
        (UInt128 p2Hi, UInt128 p2Lo) = MultiplyMagnitude(aHi, bm);
        UInt128 hi = unchecked(p1Hi + p2Lo);
        bool carry = hi < p1Hi;
        if (p2Hi != 0 || carry)
        {
            throw new OverflowException("Int256: product out of range");
        }

        return FromMagnitude(neg, hi, p1Lo);
    }

    /// <summary>sign(a·b − c·d)。</summary>
    public static int CompareProducts(Int128 a, Int128 b, Int128 c, Int128 d) =>
        Multiply(a, b).CompareTo(Multiply(c, d));

    /// <summary>
    /// 向 −∞ 取整的商与余数：n = q·d + r，r 与 d 同号或为 0。d 不得为 0；商须在 Int128 内，否则抛出。
    /// </summary>
    public static (Int128 Quotient, Int128 Remainder) FloorDivRem(Int256 n, Int128 d)
    {
        (Int256 q, Int128 r) = FloorDivRemWide(n, d);
        return ((Int128)q, r);
    }

    /// <summary>floor(num/den + 1/2)，与 <see cref="Rounding.HalfUp(Int128, Int128)"/> 同一语义；商须在 Int128 内。</summary>
    public static Int128 HalfUp(Int256 num, Int128 den)
    {
        if (den == Int128.Zero)
        {
            throw new DivideByZeroException("Int256.HalfUp: zero denominator");
        }

        // 令 q, r = floor 商与余数（r 与 den 同号或为 0，|r| < |den|）：num/den = q + r/den，r/den ∈ [0, 1)，
        // 故 floor(num/den + 1/2) = q + (2·|r| ≥ |den| ? 1 : 0)。不对 den 取负（den = Int128.MinValue 时 −den 溢出）；
        // 2·|r| < 2^128，以无符号比较。q 以 256 位保留，加 1 之后再收窄（q 可能恰为 Int128.MinValue − 1）。
        (Int256 q, Int128 r) = FloorDivRemWide(num, den);
        UInt128 twoAbsR = unchecked(Abs(r) << 1);
        return (Int128)(twoAbsR >= Abs(den) ? q + One : q);
    }

    private static (Int256 Quotient, Int128 Remainder) FloorDivRemWide(Int256 n, Int128 d)
    {
        if (d == Int128.Zero)
        {
            throw new DivideByZeroException("Int256.FloorDivRem: zero divisor");
        }

        (UInt128 nHi, UInt128 nLo) = n.Magnitude();
        UInt128 dm = Abs(d);
        (UInt128 qHi, UInt128 qLo, UInt128 rm) = DivRemMagnitude(nHi, nLo, dm);

        // 截断商与余数（符号随被除数），再修正为向 −∞。|商| ≤ 2^255，FromMagnitude 检查范围。
        bool qNeg = (n.Sign < 0) != (d < 0);
        Int256 q = FromMagnitude(qNeg, qHi, qLo);
        Int256 r = FromMagnitude(n.Sign < 0, UInt128.Zero, rm);
        if (r.Sign != 0 && (r.Sign < 0) != (d < 0))
        {
            q -= One;
            r += d;
        }

        return (q, (Int128)r);
    }

    public static Int256 operator -(Int256 v)
    {
        if (v._hi == Int128.MinValue && v._lo == 0)
        {
            throw new OverflowException("Int256: negation of -2^255");
        }

        UInt128 lo = unchecked(~v._lo + 1);
        Int128 hi = unchecked(~v._hi + (lo == 0 ? Int128.One : Int128.Zero));
        return new(hi, lo);
    }

    public static Int256 operator +(Int256 a, Int256 b)
    {
        UInt128 lo = unchecked(a._lo + b._lo);
        Int128 hi = unchecked(a._hi + b._hi + (lo < a._lo ? Int128.One : Int128.Zero));

        // 补码全宽加法：两加数同号而结果异号即溢出。
        if ((a._hi < 0) == (b._hi < 0) && (hi < 0) != (a._hi < 0))
        {
            throw new OverflowException("Int256: sum out of range");
        }

        return new(hi, lo);
    }

    public static Int256 operator -(Int256 a, Int256 b)
    {
        UInt128 lo = unchecked(a._lo - b._lo);
        Int128 hi = unchecked(a._hi - b._hi - (a._lo < b._lo ? Int128.One : Int128.Zero));

        // 补码全宽减法：两数异号而结果与被减数异号即溢出。
        if ((a._hi < 0) != (b._hi < 0) && (hi < 0) != (a._hi < 0))
        {
            throw new OverflowException("Int256: difference out of range");
        }

        return new(hi, lo);
    }

    public static bool operator ==(Int256 a, Int256 b) => a.Equals(b);

    public static bool operator !=(Int256 a, Int256 b) => !a.Equals(b);

    public static bool operator <(Int256 a, Int256 b) => a.CompareTo(b) < 0;

    public static bool operator >(Int256 a, Int256 b) => a.CompareTo(b) > 0;

    public static bool operator <=(Int256 a, Int256 b) => a.CompareTo(b) <= 0;

    public static bool operator >=(Int256 a, Int256 b) => a.CompareTo(b) >= 0;

    public int CompareTo(Int256 other)
    {
        int c = _hi.CompareTo(other._hi);
        return c != 0 ? c : _lo.CompareTo(other._lo);
    }

    public bool Equals(Int256 other) => _hi == other._hi && _lo == other._lo;

    public override bool Equals(object? obj) => obj is Int256 o && Equals(o);

    public override int GetHashCode()
    {
        // 确定性折叠（HashCode 按进程随机化，不可用）。
        UInt128 x = _lo ^ (UInt128)_hi;
        ulong y = (ulong)x ^ (ulong)(x >> 64);
        return (int)y ^ (int)(y >> 32);
    }

    /// <summary>调试用：十六进制补码（hi:lo）。不用于任何输出文件。</summary>
    public override string ToString() =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"0x{unchecked((UInt128)_hi):x32}{_lo:x32}");

    /// <summary>|v| 的 (高, 低) 128 位；对 −2^255 结果为 2^255（高位 = 2^127）。</summary>
    private (UInt128 Hi, UInt128 Lo) Magnitude()
    {
        if (_hi >= 0)
        {
            return (unchecked((UInt128)_hi), _lo);
        }

        UInt128 lo = unchecked(~_lo + 1);
        UInt128 hi = unchecked(~(UInt128)_hi + (lo == 0 ? UInt128.One : UInt128.Zero));
        return (hi, lo);
    }

    private static Int256 FromMagnitude(bool negative, UInt128 hi, UInt128 lo)
    {
        const string Msg = "Int256: value out of range";
        UInt128 limit = UInt128.One << 127;
        if (!negative)
        {
            if (hi >= limit)
            {
                throw new OverflowException(Msg);
            }

            return new(unchecked((Int128)hi), lo);
        }

        if (hi > limit || (hi == limit && lo != 0))
        {
            throw new OverflowException(Msg);
        }

        if (hi == limit)
        {
            return new(Int128.MinValue, UInt128.Zero);
        }

        return -new Int256(unchecked((Int128)hi), lo);
    }

    private static UInt128 Abs(Int128 v) => v < 0 ? (UInt128)(-(v + 1)) + 1 : (UInt128)v; // −(v+1) 不溢出；MinValue 得 2^127

    /// <summary>两个 128 位无符号数的 256 位积（高, 低）。</summary>
    internal static (UInt128 Hi, UInt128 Lo) MultiplyMagnitude(UInt128 x, UInt128 y)
    {
        // 有意截断为低 64 位（显式 unchecked）。
        ulong x0 = unchecked((ulong)x);
        ulong x1 = unchecked((ulong)(x >> 64));
        ulong y0 = unchecked((ulong)y);
        ulong y1 = unchecked((ulong)(y >> 64));
        UInt128 p00 = (UInt128)x0 * y0;
        UInt128 p01 = (UInt128)x0 * y1;
        UInt128 p10 = (UInt128)x1 * y0;
        UInt128 p11 = (UInt128)x1 * y1;
        UInt128 mid = (p00 >> 64) + unchecked((ulong)p01) + unchecked((ulong)p10);
        UInt128 lo = unchecked(((UInt128)(ulong)mid << 64) | (ulong)p00);
        UInt128 hi = p11 + (p01 >> 64) + (p10 >> 64) + (mid >> 64);
        return (hi, lo);
    }

    /// <summary>256 位 ÷ 128 位无符号移位减法：返回 (商高, 商低, 余数)。d ≠ 0。</summary>
    private static (UInt128 QHi, UInt128 QLo, UInt128 R) DivRemMagnitude(UInt128 nHi, UInt128 nLo, UInt128 d)
    {
        UInt128 qHi = nHi / d;
        UInt128 r = nHi % d;
        UInt128 qLo = UInt128.Zero;
        for (int i = 127; i >= 0; i--)
        {
            // r < d ≤ 2^128 − 1；r·2 + bit 可能达到 2^129，用 top 记录溢出位。
            bool top = (r >> 127) != 0;
            r = unchecked((r << 1) | ((nLo >> i) & UInt128.One));
            if (top || r >= d)
            {
                r = unchecked(r - d);
                qLo |= UInt128.One << i;
            }
        }

        return (qHi, qLo, r);
    }
}
