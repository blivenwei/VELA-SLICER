using System;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.Walls;

/// <summary>各圈中心线到区域边界的距离 d_k 与半间距 δ_k。括号内按精确有理数计算（ρ、γ 为固定 binary64 常量，分解为奇数尾数 × 2 的幂），每个值只取整一次（<see cref="Rounding.HalfUp"/>）。</summary>
public static class WallSpacing
{
    /// <summary>γ = 1 − π/4 的正确舍入值的位模式。不得以 <c>1 - Math.PI / 4</c> 求值代替（差 1 ulp）。</summary>
    public const ulong GammaBits = 0x3FCB7812AEEF4B9F;

    /// <summary>重叠系数 ρ（引擎参数，固定 1）。</summary>
    public const double Rho = 1.0;

    /// <summary>w、h 的上限（位宽前提）。</summary>
    public const long MaxWidthNm = 1L << 30;

    /// <summary>圈数上限（wall_loops ≤ 2^16）。</summary>
    public const int MaxLoops = 1 << 16;

    // ργ = P · 2^E（P 为奇数），D = 2^(−E)。
    private static readonly (Int128 P, Int128 D) Product = ComputeProduct();

    private static Int128 P => Product.P;

    private static Int128 D => Product.D;

    private static (Int128 P, Int128 D) ComputeProduct()
    {
        (long mg, int eg) = Decompose(BitConverter.UInt64BitsToDouble(GammaBits));
        (long mr, int er) = Decompose(Rho);
        if (mr >= 1 << 10 || er < -10)
        {
            throw new InvalidOperationException("rho outside the bit-width premise of D-WAL-001 2.5");
        }

        Int128 p = (Int128)mg * mr;
        int e = eg + er;
        if (e > 0)
        {
            p <<= e; // ργ ≥ 1 不会出现（γ < 1、ρ ≤ 1）；保持 D ≥ 1 的形式
            e = 0;
        }

        return (p, Int128.One << -e);
    }

    /// <summary>ργ 的奇数尾数（测试用：M4 中为 7731846010850207）。</summary>
    internal static Int128 ProductMantissa => P;

    /// <summary>ργ 的分母 2^(−E)（测试用：M4 中为 2^55）。</summary>
    internal static Int128 ProductDenominator => D;

    /// <summary>
    /// 第 k 圈中心线到区域边界的距离 d_k，k ≥ 1：d₁ = r(w₁/2)；k ≥ 2 照原版逐圈累加 d_k = d₁ + s₂ + (k − 2)·s_in〔Lix `PerimeterGenerator.cpp`〕：
    /// s_in = <see cref="LixSpacingNm"/>(w_i)，s₂ = scaled&lt;coord_t&gt;(0.5f·(s_f(w₁) + s_f(w_i)))（float 求值、向零截断）；<paramref
    /// name="precise"/>（<c>precise_outer_wall</c>）时 s₂ = scaled&lt;coord_t&gt;(0.5f·(w₁ + w_i))。
    /// 不按精确有理数一次取整：与原版差 ≤ 1 nm/圈，会让方形件填充连接的弧长并列次序翻转。
    /// </summary>
    public static long CenterDistanceNm(int k, long w1, long wi, long h, bool precise = false)
    {
        Check(k, w1, wi, h);
        long d1 = (long)Rounding.HalfUp(w1, 2);
        if (k == 1)
        {
            return d1;
        }

        float s2f = precise ? 0.5f * (WidthF(w1) + WidthF(wi)) : 0.5f * (LixSpacingF(w1, h) + LixSpacingF(wi, h));
        long s2 = (long)(s2f / (float)ScalingFactor);
        return d1 + s2 + ((long)(k - 2) * LixSpacingNm(wi, h));
    }

    internal const double ScalingFactor = 0.000001;

    /// <summary>原版 float 线宽（mm）：nm 换成 mm 后转 float（与原版百分比线宽 float(喷嘴·p/100) 差 ≤ 1 ulp）。</summary>
    private static float WidthF(long wNm) => (float)(wNm * ScalingFactor);

    /// <summary>原版 <c>Flow::rounded_rectangle_extrusion_spacing</c>：float 求 w − h·float(1 − π/4)（mm）〔Lix `Flow.cpp`〕。</summary>
    internal static float LixSpacingF(long wNm, long hNm)
    {
        float w = WidthF(wNm), hf = WidthF(hNm);
        float k = (float)(1.0 - (0.25 * Math.PI));
        return w - (hf * k);
    }

    /// <summary>原版 <c>Flow::scaled_spacing()</c> = coord_t(scale_(spacing))：float 线距按 binary64 除以 SCALING_FACTOR 后向零截断〔Lix `Flow.hpp`〕。</summary>
    public static long LixSpacingNm(long wNm, long hNm) => (long)(LixSpacingF(wNm, hNm) / ScalingFactor);

    /// <summary>δ_k = r(w_k/2 − ρ·γ·h/2)，即 s(w_k, w_k)/2。</summary>
    public static long HalfSpacingNm(int k, long w1, long wi, long h)
    {
        Check(k, w1, wi, h);
        long wk = k == 1 ? w1 : wi;
        Int128 num = ((Int128)wk * D) - ((Int128)h * P);
        return (long)Rounding.HalfUp(num, 2 * D);
    }

    /// <summary>原版 <c>min_spacing</c> = ⌊s_k·(1 − 0.4)⌋，s_k 为原版线距 <see cref="LixSpacingNm"/>（<c>INSET_OVERLAP_TOLERANCE</c> = 0.4）〔Lix
    /// `PerimeterGenerator.cpp`〕。第 k 圈（k ≥ 2）开运算量 m_k = min_spacing/2 − 1，半 nm 不取整。不取 δ_k：对齐原版优先。</summary>
    public static long MinSpacingNm(int k, long w1, long wi, long h)
    {
        Check(k, w1, wi, h);
        return (long)(LixSpacingNm(k == 1 ? w1 : wi, h) * (1 - 0.4)); // 原版 coord_t(perimeter_spacing * (1 - INSET_OVERLAP_TOLERANCE))
    }

    /// <summary>窄岛判定的岛面积门限所乘的长度 10 mm〔Lix `PerimeterGenerator.cpp` narrow_loop_length_threshold〕。</summary>
    public const long NarrowLengthNm = 10_000_000;

    public static long OuterSpacingNm(long w1, long h) => LixSpacingNm(w1, h); // 原版 ext_perimeter_flow.scaled_spacing()

    /// <summary>内墙线距 s_in（原版 perimeter_flow.scaled_spacing()）。</summary>
    public static long PerimeterSpacingNm(long wi, long h) => LixSpacingNm(wi, h);

    /// <summary>
    /// 窄岛判定的开运算量 m_s = ⌊0.78·s₁⌋〔Lix `PerimeterGenerator.cpp`：<c>SMALLER_EXT_INSET_OVERLAP_TOLERANCE</c> = 0.22，向零截断〕。整数运算：⌊78·s₁ / 100⌋。
    /// </summary>
    public static long NarrowMarginNm(long s1) => s1 <= 0 ? 0 : (long)((Int128)s1 * 78 / 100);

    /// <summary>
    /// 窄岛的较细外墙线宽 w_s = w₁ − 0.11·s₁〔Lix `PerimeterGenerator.cpp`：w₁ − 0.5 × 0.22 × s₁〕，0.11·s₁ = 11·s₁/100 按 <see cref="Rounding.HalfUp"/> 一次取整。
    /// U1（w₁ 0.42、h 0.2）为 0.3785 mm。
    /// </summary>
    public static long NarrowOuterWidthNm(long w1, long h) => w1 - (long)Rounding.HalfUp((Int128)OuterSpacingNm(w1, h) * 11, 100);

    private static void Check(int k, long w1, long wi, long h)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(k, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(k, MaxLoops);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(w1);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(wi);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(h);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(w1, MaxWidthNm);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(wi, MaxWidthNm);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(h, MaxWidthNm);
    }

    /// <summary>有限正 binary64 → (奇数尾数 m, 指数 e)，值 = m·2^e。</summary>
    private static (long Mantissa, int Exponent) Decompose(double v)
    {
        long bits = BitConverter.DoubleToInt64Bits(v);
        int biased = (int)((bits >> 52) & 0x7FF);
        long frac = bits & ((1L << 52) - 1);
        if (bits < 0 || biased == 0x7FF || (biased == 0 && frac == 0))
        {
            throw new InvalidOperationException("constant must be finite and positive");
        }

        long m = biased == 0 ? frac : frac | (1L << 52);
        int e = (biased == 0 ? 1 : biased) - 1075;
        while ((m & 1) == 0)
        {
            m >>= 1;
            e++;
        }

        return (m, e);
    }
}
