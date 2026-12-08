using System;

namespace SlicerNet.Core.Numerics;

/// <summary>
/// 整数平方根：精确整数函数，输入、输出都是整数，结果由整数比较唯一确定。
/// 唯一的浮点位置是 <see cref="Math.Sqrt(double)"/> 初值估计，初值偏差只影响修正步数，不影响结果。
/// 数值底座的公用精确整数函数，引擎各模块（排序代价、切片数、擦拭塔尺寸等）都可调用；它不是"实数 → 整数"舍入入口，
/// 调用方须自行保证输入 &lt; 2^66 且为精确整数。
/// </summary>
public static class IntegerSqrt
{
    /// <summary>输入的开区间上界 2^66（d² &lt; 2^65 留余量）。</summary>
    public static readonly UInt128 InputLimit = UInt128.One << 66;

    // 2^33：n &lt; 2^66 时 √n &lt; 2^33；初值估计在转换为整数前检查范围。
    private const double EstimateLimit = 8589934592.0;

    /// <summary>⌊√n⌋，即满足 k² ≤ n &lt; (k+1)² 的唯一整数。前置条件：n &lt; 2^66。</summary>
    public static ulong FloorSqrt(UInt128 n)
    {
        if (n >= InputLimit)
        {
            throw new ArgumentOutOfRangeException(nameof(n), "FloorSqrt: input must be < 2^66");
        }

        double estimate = Math.Sqrt((double)n);
        if (!(estimate >= 0.0 && estimate <= EstimateLimit))
        {
            throw new InvalidOperationException("FloorSqrt: floating-point estimate out of range");
        }

        return Correct(n, (ulong)estimate);
    }

    /// <summary>
    /// √n 的精确值取最近整数、中点向 +∞（√n 不会恰为 k + ½）。
    /// 等价于 k + (n − k² &gt; k ? 1 : 0)，k = ⌊√n⌋。
    /// </summary>
    public static ulong RoundSqrt(UInt128 n)
    {
        ulong k = FloorSqrt(n);
        UInt128 rem = n - ((UInt128)k * k);
        return rem > k ? k + 1 : k;
    }

    /// <summary>从任意初值修正到 ⌊√n⌋（测试用于注入偏差的初值）。</summary>
    internal static ulong Correct(UInt128 n, ulong k)
    {
        const ulong MaxRoot = (1UL << 33) - 1;
        if (k > MaxRoot)
        {
            k = MaxRoot;
        }

        while (k > 0 && (UInt128)k * k > n)
        {
            k--;
        }

        while (k < MaxRoot && (UInt128)(k + 1) * (k + 1) <= n)
        {
            k++;
        }

        return k;
    }
}
