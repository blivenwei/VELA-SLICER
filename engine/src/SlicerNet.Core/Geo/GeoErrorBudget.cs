using System;

namespace SlicerNet.Core.Geo;

/// <summary>舍入误差预算（Beta 前有效），以及由它推出的带余量减除余量 m 与单次运算位移上界 c。全部为整数，单位 pm（0.001 nm），比较时不用浮点。上限改动时只改这里。</summary>
public static class GeoErrorBudget
{
    /// <summary>e_o：每次偏置引入的边界位移上界 2.5 nm（含交点吸附的 ½ nm）。</summary>
    public const long OffsetErrorPm = 2_500;

    /// <summary>e_b：每次布尔运算引入的边界位移上界，按每坐标分量 1.5 nm（L∞，总误差口径）。</summary>
    public const long BooleanErrorPerComponentPm = 1_500;

    /// <summary>√2 的有理上界 141 422 / 100 000：只会把 √2 · e_b 算大，偏安全。</summary>
    public const long Sqrt2UpperNumerator = 141_422;

    /// <summary>见 <see cref="Sqrt2UpperNumerator"/>。</summary>
    public const long Sqrt2UpperDenominator = 100_000;

    /// <summary>√2 · e_b（pm，向上取整）：L∞ 分量位移换成欧氏位移。</summary>
    public static long BooleanErrorEuclideanPm => CeilDiv(BooleanErrorPerComponentPm * Sqrt2UpperNumerator, Sqrt2UpperDenominator);

    /// <summary>
    /// 带余量减除的余量 m = ⌈e_o + √2 · e_b⌉ nm + s。s 为该次差集的简化容差（nm）；
    /// 缺省 s = 2 nm 时 m = 5 + 2 = 7 nm。
    /// </summary>
    public static long MarginNm(long simplifyToleranceNm)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(simplifyToleranceNm);
        return CeilDiv(OffsetErrorPm + BooleanErrorEuclideanPm, 1_000) + simplifyToleranceNm;
    }

    /// <summary>c = max(√2 · e_b + s, e_o)（pm）：每次运算的吸附与简化位移上界。s = 2 nm 时为 4 122 pm。</summary>
    public static long StepDisplacementPm(long simplifyToleranceNm)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(simplifyToleranceNm);
        return Math.Max(BooleanErrorEuclideanPm + simplifyToleranceNm * 1_000, OffsetErrorPm);
    }

    private static long CeilDiv(long a, long b) => (a + b - 1) / b;
}
