using System;

namespace SlicerNet.Core.Numerics;

/// <summary>
/// binary64 的最短往返十进制文本（S-MDL-001 3.8.4；ADR-009 8.4）：最短有效数字，同长度取最接近精确值者，仍平局取末位为偶数者；
/// 定点区间 −7 ≤ x ≤ 20，其余为 <c>d1.d2…dn e x</c>（小写 e，负指数带 -，不补零）；零写 <c>0</c>，无 "-0"。
/// 算法：Ryū（Adams 2018，PLDI）的公开描述：以 128 位截断的 5^k / 5^−k 表做缩放，逐位去掉末位直到区间内不再有更短的候选。
/// 表为常量（<see cref="ShortestDecimalTables"/>，由 scripts/gen-ryu-tables.py 生成；测试中以 BigInteger 逐项复算）。
/// 引擎中不用 BigInteger（ADR-001 §4；R-0019 I-1）。不调用平台的浮点格式化。按定义的预言机在测试工程中。
/// 来源：算法与表的构造依据 Adams 2018 论文；具体常数（125 位表、表长 342/326、近似乘数）与论文作者公开的参考实现
/// （Apache-2.0 / Boost-1.0）一致，已在依赖许可清单与来源记录中登记（R-0019 I-5）。
/// </summary>
public static class ShortestDecimal
{
    private const int Pow5InvBitCount = 125;
    private const int Pow5BitCount = 125;
    private const int MantissaBits = 52;
    private const int ExponentBias = 1023;

    private static readonly UInt128[] Pow5InvSplit = ShortestDecimalTables.Pow5InvSplit;
    private static readonly UInt128[] Pow5Split = ShortestDecimalTables.Pow5Split;

    /// <summary>最长输出：符号 + 17 位数字 + 小数点 + 指数 "e-324"，定点最多 "0." + 6 个 0 + 17 位（25）。</summary>
    public const int MaxLength = 32;

    /// <summary>格式化有限的 binary64；返回写入的 ASCII 字节数。</summary>
    public static int Format(double value, Span<byte> destination)
    {
        if (!double.IsFinite(value))
        {
            throw new ArgumentOutOfRangeException(nameof(value), "value must be finite");
        }

        if (value == 0)
        {
            destination[0] = (byte)'0';
            return 1;
        }

        (ulong digits, int exp10) = Shortest(value);
        return Layout(value < 0, digits, exp10, destination);
    }

    /// <summary>格式化为字符串（便于测试与非热路径）。</summary>
    public static string ToText(double value)
    {
        Span<byte> buf = stackalloc byte[MaxLength];
        int n = Format(value, buf);
        return System.Text.Encoding.ASCII.GetString(buf[..n]);
    }

    /// <summary>|v| 的最短十进制表示：值 = digits × 10^exp10，digits 不被 10 整除。v 必须有限且非零。</summary>
    internal static (ulong Digits, int Exponent10) Shortest(double v)
    {
        if (!double.IsFinite(v) || v == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(v), "value must be finite and non-zero");
        }

        ulong bits = (ulong)BitConverter.DoubleToInt64Bits(v);
        ulong ieeeMantissa = bits & ((1UL << MantissaBits) - 1);
        int ieeeExponent = (int)((bits >> MantissaBits) & 0x7FF);

        int e2;
        ulong m2;
        if (ieeeExponent == 0)
        {
            e2 = 1 - ExponentBias - MantissaBits - 2;
            m2 = ieeeMantissa;
        }
        else
        {
            e2 = ieeeExponent - ExponentBias - MantissaBits - 2;
            m2 = (1UL << MantissaBits) | ieeeMantissa;
        }

        bool even = (m2 & 1) == 0;
        bool acceptBounds = even;
        ulong mv = 4 * m2;
        uint mmShift = ieeeMantissa != 0 || ieeeExponent <= 1 ? 1u : 0u;

        ulong vr, vp, vm;
        int e10;
        bool vmIsTrailingZeros = false, vrIsTrailingZeros = false;
        if (e2 >= 0)
        {
            int q = Log10Pow2(e2) - (e2 > 3 ? 1 : 0);
            e10 = q;
            int k = Pow5InvBitCount + Pow5Bits(q) - 1;
            int i = -e2 + q + k;
            vr = MulShift(mv, Pow5InvSplit[q], i);
            vp = MulShift(mv + 2, Pow5InvSplit[q], i);
            vm = MulShift(mv - 1 - mmShift, Pow5InvSplit[q], i);
            if (q <= 21)
            {
                if (mv % 5 == 0)
                {
                    vrIsTrailingZeros = MultipleOfPowerOf5(mv, q);
                }
                else if (acceptBounds)
                {
                    vmIsTrailingZeros = MultipleOfPowerOf5(mv - 1 - mmShift, q);
                }
                else
                {
                    vp -= MultipleOfPowerOf5(mv + 2, q) ? 1UL : 0UL;
                }
            }
        }
        else
        {
            int q = Log10Pow5(-e2) - (-e2 > 1 ? 1 : 0);
            e10 = q + e2;
            int i = -e2 - q;
            int k = Pow5Bits(i) - Pow5BitCount;
            int j = q - k;
            vr = MulShift(mv, Pow5Split[i], j);
            vp = MulShift(mv + 2, Pow5Split[i], j);
            vm = MulShift(mv - 1 - mmShift, Pow5Split[i], j);
            if (q <= 1)
            {
                vrIsTrailingZeros = true;
                if (acceptBounds)
                {
                    vmIsTrailingZeros = mmShift == 1;
                }
                else
                {
                    vp--;
                }
            }
            else if (q < 63)
            {
                vrIsTrailingZeros = MultipleOfPowerOf2(mv, q);
            }
        }

        int removed = 0;
        int lastRemovedDigit = 0;
        ulong output;
        if (vmIsTrailingZeros || vrIsTrailingZeros)
        {
            while (vp / 10 > vm / 10)
            {
                vmIsTrailingZeros &= vm % 10 == 0;
                vrIsTrailingZeros &= lastRemovedDigit == 0;
                lastRemovedDigit = (int)(vr % 10);
                vr /= 10;
                vp /= 10;
                vm /= 10;
                removed++;
            }

            if (vmIsTrailingZeros)
            {
                while (vm % 10 == 0)
                {
                    vrIsTrailingZeros &= lastRemovedDigit == 0;
                    lastRemovedDigit = (int)(vr % 10);
                    vr /= 10;
                    vp /= 10;
                    vm /= 10;
                    removed++;
                }
            }

            if (vrIsTrailingZeros && lastRemovedDigit == 5 && vr % 2 == 0)
            {
                lastRemovedDigit = 4; // 精确平局：取偶数
            }

            output = vr + ((vr == vm && (!acceptBounds || !vmIsTrailingZeros)) || lastRemovedDigit >= 5 ? 1UL : 0UL);
        }
        else
        {
            bool roundUp = false;
            while (vp / 10 > vm / 10)
            {
                roundUp = vr % 10 >= 5;
                vr /= 10;
                vp /= 10;
                vm /= 10;
                removed++;
            }

            output = vr + (vr == vm || roundUp ? 1UL : 0UL);
        }

        int exp = e10 + removed;

        // 输出不含尾零（最大性）。防御性规范化：
        while (output % 10 == 0)
        {
            output /= 10;
            exp++;
        }

        return (output, exp);
    }

    private static int Layout(bool negative, ulong digits, int exp10, Span<byte> d)
    {
        Span<byte> ds = stackalloc byte[20];
        int n = 0;
        for (ulong t = digits; t > 0; t /= 10)
        {
            ds[n++] = (byte)('0' + (int)(t % 10));
        }

        ds[..n].Reverse();
        int x = exp10 + n - 1;
        int p = 0;
        if (negative)
        {
            d[p++] = (byte)'-';
        }

        if (x >= -7 && x <= 20)
        {
            if (x >= n - 1)
            {
                ds[..n].CopyTo(d[p..]);
                p += n;
                for (int i = 0; i < x - n + 1; i++)
                {
                    d[p++] = (byte)'0';
                }
            }
            else if (x >= 0)
            {
                ds[..(x + 1)].CopyTo(d[p..]);
                p += x + 1;
                d[p++] = (byte)'.';
                ds[(x + 1)..n].CopyTo(d[p..]);
                p += n - x - 1;
            }
            else
            {
                d[p++] = (byte)'0';
                d[p++] = (byte)'.';
                for (int i = 0; i < -x - 1; i++)
                {
                    d[p++] = (byte)'0';
                }

                ds[..n].CopyTo(d[p..]);
                p += n;
            }

            return p;
        }

        d[p++] = ds[0];
        if (n > 1)
        {
            d[p++] = (byte)'.';
            ds[1..n].CopyTo(d[p..]);
            p += n - 1;
        }

        d[p++] = (byte)'e';
        if (x < 0)
        {
            d[p++] = (byte)'-';
            x = -x;
        }

        Span<byte> xs = stackalloc byte[4];
        int xn = 0;
        do
        {
            xs[xn++] = (byte)('0' + (x % 10));
            x /= 10;
        }
        while (x > 0);

        for (int i = xn - 1; i >= 0; i--)
        {
            d[p++] = xs[i];
        }

        return p;
    }

    // (m · mul) >> j，m < 2^55，mul 为 128 位，j ≥ 64；中间积 ≤ 183 位，按两段 64×64 乘法计算。
    private static ulong MulShift(ulong m, UInt128 mul, int j)
    {
        UInt128 b0 = (UInt128)m * (ulong)mul;
        UInt128 b2 = (UInt128)m * (ulong)(mul >> 64);
        return (ulong)(((b0 >> 64) + b2) >> (j - 64));
    }

    private static bool MultipleOfPowerOf5(ulong value, int p)
    {
        int count = 0;
        while (value > 0 && value % 5 == 0)
        {
            value /= 5;
            count++;
        }

        return count >= p;
    }

    private static bool MultipleOfPowerOf2(ulong value, int p) => (value & ((1UL << p) - 1)) == 0;

    // ⌈log2 5^e⌉（e = 0 时为 1），0 ≤ e ≤ 3528。
    internal static int Pow5Bits(int e) => (int)(((uint)e * 1217359) >> 19) + 1;

    // ⌊log10 2^e⌋，0 ≤ e ≤ 1650。
    private static int Log10Pow2(int e) => (int)(((uint)e * 78913) >> 18);

    // ⌊log10 5^e⌋，0 ≤ e ≤ 2620。
    private static int Log10Pow5(int e) => (int)(((uint)e * 732923) >> 20);
}
