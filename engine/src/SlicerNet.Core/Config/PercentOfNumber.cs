using System;
using System.Numerics;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.Config;

/// <summary>
/// A percentage of a non-length number: the exact rational exact(percent) × exact(base) / 100, correctly rounded (to nearest,
/// ties to even) to binary64. Used for speeds and accelerations written as a percentage of another speed / acceleration key; no conversion to nm.
/// </summary>
internal static class PercentOfNumber
{
    /// <summary>
    /// Computes the correctly rounded product. Both inputs must be finite (otherwise <see cref="ArgumentOutOfRangeException"/>).
    /// Returns false when the rounded result overflows binary64 (|result| would round to infinity). A zero result keeps the
    /// sign of the exact product only as +0.0 (−0 is normalised).
    /// </summary>
    public static bool TryCompute(double percent, double baseValue, out double result)
    {
        if (!double.IsFinite(percent))
        {
            throw new ArgumentOutOfRangeException(nameof(percent), "percent must be finite");
        }

        if (!double.IsFinite(baseValue))
        {
            throw new ArgumentOutOfRangeException(nameof(baseValue), "base must be finite");
        }

        LengthConversion.Decompose(percent, out bool np, out long mp, out int ep);
        LengthConversion.Decompose(baseValue, out bool nb, out long mb, out int eb);
        result = 0.0;
        if (mp == 0 || mb == 0)
        {
            return true;
        }

        // |value| = num / den with num, den > 0 integers: m_p·m_b·2^(e_p+e_b) / 100.
        BigInteger num = (BigInteger)mp * mb;
        BigInteger den = 100;
        int e = ep + eb;
        if (e >= 0)
        {
            num <<= e;
        }
        else
        {
            den <<= -e;
        }

        // Choose k so that q = floor(num·2^k / den) has exactly 53 bits (2^52 ≤ q < 2^53), unless the binary exponent
        // would fall below the subnormal floor, where k is capped at 1074 (q < 2^52, value = q·2^−1074).
        int k = 53 - (int)(num.GetBitLength() - den.GetBitLength());
        while (true)
        {
            BigInteger q0 = Scaled(num, den, k, out _);
            if (q0 >= (BigInteger.One << 53))
            {
                k--;
            }
            else if (q0 < (BigInteger.One << 52) && k < 1074)
            {
                k++;
            }
            else
            {
                break;
            }
        }

        if (k > 1074)
        {
            k = 1074;
        }

        BigInteger q = Scaled(num, den, k, out BigInteger rem);
        BigInteger scaledDen = k >= 0 ? den : den << -k;
        BigInteger twice = rem * 2;
        if (twice > scaledDen || (twice == scaledDen && !q.IsEven))
        {
            q += 1;
        }

        if (q == (BigInteger.One << 53))
        {
            q >>= 1;
            k--;
        }

        // value = q·2^−k. Normal: q in [2^52, 2^53) and unbiased exponent 52 − k ≤ 1023; subnormal: k = 1074, q < 2^52
        // (a carry to 2^52 is the smallest normal, encoded by the same bit pattern arithmetic below).
        long bits;
        int exponent = 52 - k; // value = (q / 2^52) · 2^exponent
        if (q < (BigInteger.One << 52))
        {
            bits = (long)q; // subnormal (k = 1074)
        }
        else
        {
            if (exponent > 1023)
            {
                return false; // rounds beyond the largest finite binary64
            }

            bits = ((long)(exponent + 1023) << 52) | ((long)q & ((1L << 52) - 1));
        }

        result = BitConverter.Int64BitsToDouble(bits);
        if (np != nb)
        {
            result = -result;
        }

        return true;
    }

    /// <summary>floor(num·2^k / den) and its remainder against den·2^max(0,−k) (num, den &gt; 0).</summary>
    private static BigInteger Scaled(BigInteger num, BigInteger den, int k, out BigInteger rem)
    {
        BigInteger n = k >= 0 ? num << k : num;
        BigInteger d = k >= 0 ? den : den << -k;
        return BigInteger.DivRem(n, d, out rem);
    }
}
