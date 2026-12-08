using System;
using System.Collections.Generic;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.Slicing.MultiHead;

/// <summary>
/// 一个物体的细层网格：t₀ = H₀，t_i = H₀ + i · G；细层 i 存在当且仅当层中 &lt; Z_top。
/// 有筏的物体层顶整体抬升 <see cref="LiftNm"/>（打印坐标，同单头有筏的组层集合），第 0 层底 = 抬升。
/// </summary>
public sealed class FineGrid
{
    private readonly long[] _tops;

    private FineGrid(long firstLayerNm, long gridNm, long[] tops, bool custom = false, long liftNm = 0)
    {
        FirstLayerNm = firstLayerNm;
        GridNm = gridNm;
        _tops = tops;
        IsCustom = custom;
        LiftNm = liftNm;
    }

    /// <summary>筏抬升 object_print_z_min（无筏为 0）：层顶与层底都含它。</summary>
    public long LiftNm { get; }

    public long FirstLayerNm { get; }

    public long GridNm { get; }

    /// <summary>按曲线 / 高度范围求出的层顶（C 类物体：自定层高不固定且不合层）：层顶不在 G 的倍数上，各组倍数都是 1，不做 A1 断言。</summary>
    public bool IsCustom { get; }

    /// <summary>细层数（含第 0 层）。</summary>
    public int Count => _tops.Length;

    public long Top(int i) => _tops[i];

    public long Bottom(int i) => i == 0 ? LiftNm : _tops[i - 1];

    /// <summary>细层 i 的层中 r((b + t) / 2)：预切与 P3 单元用同一个式子。</summary>
    public long SliceHeight(int i) => Mid(Bottom(i), Top(i));

    /// <summary>与 <see cref="LayerGrid.Uniform"/> 同一规则（H 换成 G）。</summary>
    public static FineGrid Create(long firstLayerNm, long gridNm, long zTopNm, long liftNm = 0)
    {
        LayerGrid uniform = LayerGrid.Uniform(firstLayerNm, gridNm, zTopNm);
        return new FineGrid(firstLayerNm, gridNm, Lifted(uniform, liftNm), liftNm: liftNm);
    }

    /// <summary>C 类物体的细层：层顶取单头同一生成器求出的层（<see cref="ObjectLayerHeights.PlanObject"/>，物体层高为 G_o），
    /// 同原版多头时物体层仍由 <c>layer_height_profile</c> 生成。</summary>
    public static FineGrid FromTops(long firstLayerNm, long gridNm, LayerGrid grid, long liftNm = 0)
    {
        ArgumentNullException.ThrowIfNull(grid);
        return new FineGrid(firstLayerNm, gridNm, Lifted(grid, liftNm), custom: true, liftNm);
    }

    private static long[] Lifted(LayerGrid grid, long liftNm)
    {
        long[] tops = grid.Tops.ToArray();
        for (int i = 0; i < tops.Length; i++)
        {
            tops[i] += liftNm;
        }

        return tops;
    }

    internal static long Mid(long bottom, long top) => (long)Rounding.HalfUp((Int128)bottom + top, 2);

    /// <summary>断言 A1：每个层顶 ∈ {H₀} ∪ {H₀ + i · G : i ≥ 1}。A1 按构造成立，违反只可能是实现缺陷，以内部错误结束（退出码 70），不判不支持。C 类物体（<see cref="IsCustom"/>）
    /// 改为断言层顶严格递增且首项 &gt; 0。</summary>
    public void AssertOnGrid(ReadOnlySpan<long> tops)
    {
        if (IsCustom)
        {
            long previous = LiftNm;
            foreach (long t in tops)
            {
                if (t <= previous)
                {
                    throw new InvalidOperationException("internal error: custom layer tops are not strictly increasing (D-MHV-001)");
                }

                previous = t;
            }

            return;
        }

        foreach (long lifted in tops)
        {
            long t = lifted - LiftNm;
            if (t != FirstLayerNm && (t < FirstLayerNm || (t - FirstLayerNm) % GridNm != 0))
            {
                throw new InvalidOperationException("internal error: layer top " + t.ToString(System.Globalization.CultureInfo.InvariantCulture) + " nm is not on the layer grid (ADR-040 D13.1 A1)");
            }
        }
    }
}

/// <summary>一层：细层区间 [From, To]（含两端）；From = To 为按细层打印。</summary>
public readonly record struct SegmentLayer(int From, int To, bool FellBack)
{
    public int Length => To - From + 1;
}

/// <summary>一个区域组的成段结果。</summary>
public sealed record SegmentPlan(IReadOnlyList<SegmentLayer> Layers, int FallbackSegments)
{
    /// <summary>层顶序列（交 <see cref="LayerSet.FromTops"/>）。</summary>
    public long[] Tops(FineGrid grid)
    {
        ArgumentNullException.ThrowIfNull(grid);
        var tops = new long[Layers.Count];
        for (int k = 0; k < tops.Length; k++)
        {
            tops[k] = grid.Top(Layers[k].To);
        }

        return tops;
    }
}

/// <summary>梯级成段。纯函数、整数运算。输入为细层的非空性（负体积减除之后、归属之前的截面）与截面面积（退回判定用；二倍面积，Int128）。</summary>
public static class SegmentPlanner
{
    /// <summary>退回判定的阈值：4 · area(F_i Δ F_{i+1}) &gt; area(F_段底) 即退回细层（待实验参数）。</summary>
    public const int FallbackFactor = 4;

    /// <param name="multiple">N_g（≥ 1）。</param>
    /// <param name="gridNm">物体网格 G。</param>
    /// <param name="maxMinLayerNm">a_max：该组用到的头中最大的 `min_layer_height`。</param>
    /// <param name="nonEmpty">每个细层（下标 0 为首层）的组截面是否非空。</param>
    /// <param name="area2">每个细层截面的二倍面积；N = 1 时可传空。</param>
    /// <param name="symmetricDifferenceArea2">symmetricDifferenceArea2[i] = 2 · area(F_i Δ F_{i+1})（长度为细层数 − 1）；N = 1 时可传空。</param>
    public static SegmentPlan Plan(int multiple, long gridNm, long maxMinLayerNm, IReadOnlyList<bool> nonEmpty, IReadOnlyList<Int128> area2, IReadOnlyList<Int128> symmetricDifferenceArea2, Func<int, int, int>? lixRun = null)
    {
        ArgumentNullException.ThrowIfNull(nonEmpty);
        ArgumentNullException.ThrowIfNull(area2);
        ArgumentNullException.ThrowIfNull(symmetricDifferenceArea2);
        ArgumentOutOfRangeException.ThrowIfLessThan(multiple, 1);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(gridNm, 0);
        int count = nonEmpty.Count;
        var layers = new List<SegmentLayer>(count);
        if (count == 0)
        {
            return new SegmentPlan(layers, 0);
        }

        layers.Add(new SegmentLayer(0, 0, false)); // 第 0 层永不合层
        int n = multiple;
        int rMin = maxMinLayerNm <= gridNm ? 1 : (int)Math.Min(n, (maxMinLayerNm + gridNm - 1) / gridNm);
        int lMin = Math.Max(2, rMin);
        int fallbacks = 0;
        int i = 1;
        while (i < count)
        {
            if (n == 1 || !nonEmpty[i])
            {
                layers.Add(new SegmentLayer(i, i, false));
                i++;
                continue;
            }

            int end = i;
            while (end + 1 < count && nonEmpty[end + 1])
            {
                end++;
            }

            int s = i;
            while (s <= end)
            {
                int remaining = end - s + 1;
                if (remaining < 2)
                {
                    // 不足 2 层按细层打印。帽段长成 2 层以上、不足 L_min 时照原版按长成的层数提交
                    // 〔Lix PrintObjectSlice.cpp "Full runs and caps commit as grown"、commit_length < 2〕。
                    for (; s <= end; s++)
                    {
                        layers.Add(new SegmentLayer(s, s, false));
                    }

                    break;
                }

                int length = n - ((s - 1) % n);   // 第 1 款：截到下一个梯级 i = k · N
                if (length < lMin)
                {
                    // 梯级近于 L_min 时，L_min < N 且可长成的层数多于 L_min 则取 L_min 层（向梯级靠拢，下一段再到梯级），
                    // 否则不截段，按长成的层数（至多 N 层）提交〔Lix PrintObjectSlice.cpp〕。
                    int grownMax = Math.Min(n, remaining);
                    length = lMin < n && grownMax > lMin ? lMin : grownMax;
                }

                length = Math.Min(length, remaining); // 第 4 款：帽段在空层之下截止
                int m = remaining - length;
                if (m > 0 && m < rMin && length >= rMin + (rMin - m) && length - (rMin - m) >= 2)
                {
                    length -= rMin - m; // 剩余量控制（原版另要求段长不少于 L_min + 移位）
                }

                if (lixRun is not null)
                {
                    // 单组实例照原版〔Lix PrintObjectSlice.cpp〕：段从起点逐层与公共形状求交，交集为空或容不下
                    // 半个外墙线宽时在该层之前截段，已长成的部分照常提交；不足 2 层时本层按细层打印，下一段从下一层起。
                    int grown = Math.Clamp(lixRun(s, length), 1, length);
                    if (grown < 2)
                    {
                        layers.Add(new SegmentLayer(s, s, false));
                        s++;
                        continue;
                    }

                    layers.Add(new SegmentLayer(s, s + grown - 1, false));
                    s += grown;
                    continue;
                }

                if (FallsBack(s, length, area2, symmetricDifferenceArea2))
                {
                    fallbacks++;
                    for (int k = s; k < s + length; k++)
                    {
                        layers.Add(new SegmentLayer(k, k, true));
                    }
                }
                else
                {
                    layers.Add(new SegmentLayer(s, s + length - 1, false));
                }

                s += length;
            }

            i = end + 1;
        }

        return new SegmentPlan(layers, fallbacks);
    }

    /// <summary>段内任一对相邻细层 4 · area(F_k Δ F_{k+1}) &gt; area(F_段底) 即退回细层（W-MT-004）。</summary>
    private static bool FallsBack(int start, int length, IReadOnlyList<Int128> area2, IReadOnlyList<Int128> symmetricDifferenceArea2)
    {
        if (length < 2)
        {
            return false;
        }

        Int128 bottom = area2[start];
        for (int k = start; k < start + length - 1; k++)
        {
            if (FallbackFactor * symmetricDifferenceArea2[k] > bottom)
            {
                return true;
            }
        }

        return false;
    }
}
