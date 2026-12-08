using System;
using System.Numerics;
using System.Text;

namespace SlicerNet.Core.Macro;

/// <summary><c>random</c> generator and seed derivation: FNV-1a 64 of the template name, SplitMix64 mixing, xoshiro256** (Blackman and
/// Vigna, 2018). All arithmetic is modulo 2^64.</summary>
internal static class MacroRandom
{
    private const ulong Golden = 0x9E3779B97F4A7C15UL;

    public static ulong Fnv1a(string name)
    {
        ulong h = 0xCBF29CE484222325UL;
        foreach (byte b in Encoding.UTF8.GetBytes(name))
        {
            h = (h ^ b) * 0x100000001B3UL;
        }

        return h;
    }

    public static ulong Mix(ulong x)
    {
        ulong z = x + Golden;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    public static ulong Seed(ulong globalSeed, string templateName, ulong occurrence, ulong call) =>
        Mix(Mix(Mix(globalSeed ^ Fnv1a(templateName)) ^ occurrence) ^ call);

    public static long NextInt(ulong seed, long a, long b)
    {
        var g = new Xoshiro256(seed);
        UInt128 m = (UInt128)unchecked((ulong)(b - a)) + 1; // b − a computed modulo 2^64 is the exact non-negative difference
        if (m == (UInt128)ulong.MaxValue + 1)
        {
            return unchecked(a + (long)g.Next());
        }

        ulong mm = (ulong)m;
        UInt128 two64 = (UInt128)ulong.MaxValue + 1;
        UInt128 lim = two64 - (two64 % mm);
        while (true)
        {
            ulong x = g.Next();
            if (x < lim)
            {
                return unchecked(a + (long)(x % mm));
            }
        }
    }

    public static double? NextFloat(ulong seed, double a, double b)
    {
        if (a == b)
        {
            return a;
        }

        double span = b - a;
        if (!double.IsFinite(span))
        {
            return null;
        }

        var g = new Xoshiro256(seed);
        double u = (g.Next() >> 11) * (1.0 / 9007199254740992.0);
        double r = a + (u * span);
        if (r >= b)
        {
            r = Math.BitDecrement(b);
        }

        return r;
    }

    private struct Xoshiro256
    {
        private ulong s0;
        private ulong s1;
        private ulong s2;
        private ulong s3;

        public Xoshiro256(ulong seed)
        {
            s0 = Mix(seed);
            s1 = Mix(seed + Golden);
            s2 = Mix(unchecked(seed + (2 * Golden)));
            s3 = Mix(unchecked(seed + (3 * Golden)));
            if ((s0 | s1 | s2 | s3) == 0)
            {
                s0 = 1;
            }
        }

        public ulong Next()
        {
            ulong result = BitOperations.RotateLeft(s1 * 5, 7) * 9;
            ulong t = s1 << 17;
            s2 ^= s0;
            s3 ^= s1;
            s1 ^= s2;
            s0 ^= s3;
            s2 ^= t;
            s3 = BitOperations.RotateLeft(s3, 45);
            return result;
        }
    }
}
