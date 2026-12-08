using System;

namespace SlicerNet.Core.Numerics;

/// <summary>全引擎唯一的实数→整数舍入：最近整数，中点向 +∞。满足 r(v + k) = r(v) + k。</summary>
public static class Rounding
{
    /// <summary>返回 floor(num / den + 1/2)。den 不得为 0。前置条件：|2·num + den| 与 |2·den| 不超出 Int128（调用方按位宽证明保证）。</summary>
    public static Int128 HalfUp(Int128 num, Int128 den)
    {
        if (den == Int128.Zero)
        {
            throw new DivideByZeroException("HalfUp: zero denominator");
        }

        if (den < Int128.Zero)
        {
            num = -num;
            den = -den;
        }

        return FloorDiv((num * 2) + den, den * 2);
    }

    /// <summary>向 −∞ 取整的整除。前置条件：den &gt; 0。</summary>
    public static Int128 FloorDiv(Int128 num, Int128 den)
    {
        // 快速路径：两数都在 long 范围内且不是 long.MinValue / −1（唯一溢出的一种）时用 long 整除。
        // long 与 Int128 的 / 与 % 都向零截断，商与余数逐位相同；下面"余数 < 0 则商减 1"与 Int128 路径同一条判断，结果因此逐位相同（den &gt; 0 时即向 −∞ 取整）。
        // 先比范围再收窄（不依赖越界转换语义）。
        if (num >= long.MinValue && num <= long.MaxValue && den >= long.MinValue && den <= long.MaxValue
            && !(num == long.MinValue && den == -1))
        {
            (long lq, long lr) = Math.DivRem((long)num, (long)den);
            return lr < 0 ? lq - 1 : lq;
        }

        Int128 q = num / den;
        Int128 r = num % den;
        return r < Int128.Zero ? q - 1 : q;
    }

    /// <summary>把 Int128 结果收窄到 long；超出时返回 false（D8：不依赖越界转换语义）。</summary>
    public static bool TryToInt64(Int128 value, out long result)
    {
        if (value < long.MinValue || value > long.MaxValue)
        {
            result = 0;
            return false;
        }

        result = (long)value;
        return true;
    }
}
