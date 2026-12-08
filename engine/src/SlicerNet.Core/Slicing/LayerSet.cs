using System;
using SlicerNet.Core.Model;

namespace SlicerNet.Core.Slicing;

/// <summary>
/// 一层的边界。全部为打印坐标（相对实例 z_b，不含任务级 Z 平移），整数 nm。
/// 层厚 = <see cref="TopNm"/> − <see cref="BottomNm"/>，不另存。
/// </summary>
public readonly record struct LayerSpec(int Index, long BottomNm, long TopNm, long SliceZNm)
{
    public long ThicknessNm => TopNm - BottomNm;
}

/// <summary>
/// 一个区域组的层集合。P3 规划时一次确定，此后不可变。
/// 只要求四条不变式：b₀ = 0（有筏时为筏抬升）；首尾相接；厚度 &gt; 0；p_i 由边界导出（中点向 +∞ 取整）。
/// 不假定等距、不假定与其他组对齐、不假定组数为 1。
/// </summary>
public sealed class LayerSet : ICanonicalWritable
{
    private readonly LayerSpec[] _layers;

    private LayerSet(RegionGroupId group, LayerSpec[] layers)
    {
        Group = group;
        _layers = layers;
    }

    public RegionGroupId Group { get; }

    public int Count => _layers.Length;

    public ReadOnlySpan<LayerSpec> Layers => _layers;

    public LayerSpec this[int index] => _layers[index];

    /// <summary>
    /// 由层顶序列构造：t₀ &lt; t₁ &lt; …，b_i = t_{i−1}（b₀ = <paramref name="firstBottomNm"/>，无筏为 0；有筏为筏抬升），p_i = RoundHalfUp((b_i +
    /// t_i)/2)。违反不变式时抛出 <see cref="ArgumentException"/>（所有构建生效）。
    /// <paramref name="zaaSliceOffsetNm"/> 非 null 时（Z 抗锯齿）第 1 层起 p_i = b_i + 偏移，首层仍取中点〔Lix PrintObjectSlice.cpp compute_slice_z〕；调用方先以
    /// <see cref="ZaaOffsetFits"/> 核过各层。
    /// </summary>
    public static LayerSet FromTops(RegionGroupId group, ReadOnlySpan<long> topsNm, long firstBottomNm = 0, long? zaaSliceOffsetNm = null)
    {
        var layers = new LayerSpec[topsNm.Length];
        long bottom = firstBottomNm;
        for (int i = 0; i < topsNm.Length; i++)
        {
            long top = topsNm[i];
            if (top <= bottom)
            {
                throw new ArgumentException("layer tops must be strictly increasing and positive", nameof(topsNm));
            }

            layers[i] = new LayerSpec(i, bottom, top, zaaSliceOffsetNm is long off && i > 0 ? bottom + off : SliceHeight(bottom, top));
            bottom = top;
        }

        return new LayerSet(group, layers);
    }

    /// <summary>
    /// Z 抗锯齿的切片面偏移能否用于厚度为 <paramref name="thicknessNm"/> 的层：原版在 b + 偏移落在 [b, t] 之外、且与最近的端点相差不小于
    /// EPSILON（1e-4 mm，is_approx 为严格小于）时报 "Bad min Z value"〔Lix PrintObjectSlice.cpp；libslic3r.h EPSILON、is_approx〕。
    /// </summary>
    internal static bool ZaaOffsetFits(long offsetNm, long thicknessNm) => offsetNm > -100 && offsetNm - thicknessNm < 100;

    public static long SliceHeight(long bottomNm, long topNm)
    {
        Int128 p = Numerics.Rounding.HalfUp((Int128)bottomNm + topNm, 2);
        return (long)p;
    }

    public void WriteCanonical(CanonicalWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteInt32(Group.Value);
        writer.WriteCount(_layers.Length);
        foreach (LayerSpec l in _layers)
        {
            writer.WriteInt64(l.BottomNm);
            writer.WriteInt64(l.TopNm);
            writer.WriteInt64(l.SliceZNm);
        }
    }
}
