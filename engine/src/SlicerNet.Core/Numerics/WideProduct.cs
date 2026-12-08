using System;

namespace SlicerNet.Core.Numerics;

/// <summary>
/// 256 位定宽乘积比较。引擎中不用 BigInteger。
/// 用途：两个有理交点按事件序比较时 |N₁D₂ − N₂D₁| &lt; 2^164，超出 Int128。不分配、不用浮点。
/// </summary>
internal static class WideProduct
{
    /// <summary>比较 a·b 与 c·d（各因子 |·| ≤ Int128.MaxValue）。返回 −1 / 0 / +1。</summary>
    public static int CompareProducts(Int128 a, Int128 b, Int128 c, Int128 d)
    {
        int s1 = Int128.Sign(a) * Int128.Sign(b);
        int s2 = Int128.Sign(c) * Int128.Sign(d);
        if (s1 != s2)
        {
            return s1 < s2 ? -1 : 1;
        }

        if (s1 == 0)
        {
            return 0;
        }

        int m = CompareMagnitude(MultiplyMagnitude(Abs(a), Abs(b)), MultiplyMagnitude(Abs(c), Abs(d)));
        return s1 > 0 ? m : -m;
    }

    /// <summary>两个 128 位无符号数的 256 位积（高 128 位，低 128 位）。</summary>
    public static (UInt128 Hi, UInt128 Lo) MultiplyMagnitude(UInt128 x, UInt128 y)
    {
        ulong x0 = (ulong)x;
        ulong x1 = (ulong)(x >> 64);
        ulong y0 = (ulong)y;
        ulong y1 = (ulong)(y >> 64);
        UInt128 p00 = (UInt128)x0 * y0;
        UInt128 p01 = (UInt128)x0 * y1;
        UInt128 p10 = (UInt128)x1 * y0;
        UInt128 p11 = (UInt128)x1 * y1;
        UInt128 mid = (p00 >> 64) + (ulong)p01 + (ulong)p10;
        UInt128 lo = ((UInt128)(ulong)mid << 64) | (ulong)p00;
        UInt128 hi = p11 + (p01 >> 64) + (p10 >> 64) + (mid >> 64);
        return (hi, lo);
    }

    /// <summary>|v|，对 Int128.MinValue 也正确（结果为 2^127）。</summary>
    private static UInt128 Abs(Int128 v) => v < 0 ? (UInt128)(-(v + 1)) + 1 : (UInt128)v;

    private static int CompareMagnitude((UInt128 Hi, UInt128 Lo) a, (UInt128 Hi, UInt128 Lo) b)
    {
        int c = a.Hi.CompareTo(b.Hi);
        return c != 0 ? c : a.Lo.CompareTo(b.Lo);
    }
}
