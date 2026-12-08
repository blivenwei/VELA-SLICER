using System;

namespace SlicerNet.Core.Numerics;

/// <summary>
/// 引擎唯一的伪随机数生成器：xoshiro256**（Blackman &amp; Vigna，ACM TOMS 47(4), 2021），256 位状态由 SplitMix64 从 64 位种子展开。
/// 只用 64 位整数运算，跨平台位级一致；只对外提供整数。每个工作单元自建实例，不在线程或工作单元之间共享；实例不是线程安全的。
/// 算法的任何改动都会使已知答案向量测试失败。
/// </summary>
public sealed class Xoshiro256
{
    /// <summary>SplitMix64 的步长（黄金比例 × 2^64 取奇数）。</summary>
    private const ulong Gamma = 0x9E3779B97F4A7C15UL;

    private ulong _s0;
    private ulong _s1;
    private ulong _s2;
    private ulong _s3;

    /// <summary>
    /// 以 64 位种子构造：SplitMix64 状态初值为 <paramref name="seed"/>，依次取 4 个输出作为 s0..s3。
    /// SplitMix64 的输出函数是双射且 4 个输入互不相同，故状态不可能全零。
    /// </summary>
    public Xoshiro256(ulong seed)
    {
        ulong state = seed;
        _s0 = SplitMix64Next(ref state);
        _s1 = SplitMix64Next(ref state);
        _s2 = SplitMix64Next(ref state);
        _s3 = SplitMix64Next(ref state);
    }

    /// <summary>
    /// SplitMix64 链式混合（种子组合 SplitMix64(seed, stageId)）：
    /// h₀ = 0；对每个值 v 依次 h ← F((h ⊕ v) + γ)，F 为 SplitMix64 输出函数。
    /// 只有一个值 v 时结果等于以 v 为状态初值的 SplitMix64 第一个输出。结果与值的顺序有关，空序列得 0。
    /// </summary>
    public static ulong SplitMix64Mix(params ReadOnlySpan<ulong> values)
    {
        ulong h = 0;
        foreach (ulong v in values)
        {
            h = Finalize(unchecked((h ^ v) + Gamma));
        }

        return h;
    }

    /// <summary>下一个 64 位输出（xoshiro256** 的 "**" 扰码：rotl(s1 × 5, 7) × 9）。</summary>
    public ulong NextUInt64()
    {
        unchecked
        {
            ulong result = ulong.RotateLeft(_s1 * 5, 7) * 9;
            ulong t = _s1 << 17;
            _s2 ^= _s0;
            _s3 ^= _s1;
            _s1 ^= _s2;
            _s0 ^= _s3;
            _s2 ^= t;
            _s3 = ulong.RotateLeft(_s3, 45);
            return result;
        }
    }

    /// <summary>
    /// [0, <paramref name="bound"/>) 内的均匀整数：Lemire 拒绝采样
    /// （<i>Fast Random Integer Generation in an Interval</i>，ACM TOMACS 29(1), 2019）。
    /// 取 128 位积 x × bound，低 64 位小于阈值 t = 2^64 mod bound 时拒绝重取，否则返回高 64 位；
    /// 无取模偏差、无浮点。t 只在低位小于 bound 时才计算（此时才可能拒绝）。
    /// <paramref name="bound"/> 为 0 时抛出 <see cref="ArgumentOutOfRangeException"/>。
    /// </summary>
    public ulong NextBelow(ulong bound)
    {
        ArgumentOutOfRangeException.ThrowIfZero(bound);

        ulong high = Math.BigMul(NextUInt64(), bound, out ulong low);
        if (low < bound)
        {
            // 2^64 mod bound，用无符号回绕的 (0 − bound) mod bound 求得。
            ulong threshold = unchecked(0UL - bound) % bound;
            while (low < threshold)
            {
                high = Math.BigMul(NextUInt64(), bound, out low);
            }
        }

        return high;
    }

    private static ulong SplitMix64Next(ref ulong state)
    {
        state = unchecked(state + Gamma);
        return Finalize(state);
    }

    /// <summary>SplitMix64 输出函数（Stafford 变体 13 混合）。</summary>
    private static ulong Finalize(ulong z)
    {
        unchecked
        {
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            return z ^ (z >> 31);
        }
    }
}
