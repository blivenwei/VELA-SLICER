using System;
using System.Collections.Generic;
using SlicerNet.Core.Model;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.Slicing;

/// <summary>
/// 一个区域组的有序层集合。全部量为打印坐标中的整数 nm。
/// 只要求 b₀ = 0、首尾相接、厚度 &gt; 0、切片高度 p_i = r((b_i + t_i)/2)；不假设等距，也不含跨组对齐的概念（各喷头层边界的规则见 S-MT-001）。
/// </summary>
public sealed class LayerGrid
{
    private readonly long[] tops;
    private readonly long[] sliceHeights;

    private LayerGrid(long[] tops)
    {
        this.tops = tops;
        sliceHeights = new long[tops.Length];
        for (int i = 0; i < tops.Length; i++)
        {
            sliceHeights[i] = MidHeight(Bottom(i), tops[i]);
        }
    }

    public static LayerGrid Empty { get; } = new([]);

    public int Count => tops.Length;

    public long Bottom(int i) => i == 0 ? 0 : tops[i - 1];

    public long Top(int i) => tops[i];

    public long Thickness(int i) => tops[i] - Bottom(i);

    /// <summary>p_i = r((b_i + t_i)/2)。</summary>
    public long SliceHeight(int i) => sliceHeights[i];

    public ReadOnlySpan<long> Tops => tops;

    /// <summary>
    /// 统一层高：t₀ = H₀，t_k = H₀ + k·H（乘法直接求得），层 k 存在当且仅当 p_k &lt; Z_top。
    /// </summary>
    public static LayerGrid Uniform(long firstLayerNm, long layerNm, long zTopNm)
    {
        if (firstLayerNm <= 0 || layerNm <= 0)
        {
            throw SlicingException.Of("E-SLC-INPUT.layer_height");
        }

        var list = new List<long>();
        if (MidHeight(0, firstLayerNm) >= zTopNm)
        {
            return new LayerGrid([]);
        }

        list.Add(firstLayerNm);

        // 第 1 层起是否存在照原版的双精度累加判定〔Lix Slicing.cpp generate_object_layers：print_z 逐层 += height，slice_z = print_z + 0.5·height ≥ 物体高即止〕：
        // 层中恰等于 Z_top 时由累加误差决定该层是否存在；层顶仍取精确值 H₀ + k·H。物体高取 Z_top 的 float32 舍入，近似原版由 float32 网格顶点求得的高（例：高 2.1 的方块原版为 2.0999999046，不多出一层）。
        double h = layerNm / 1e6;
        double zTop = (float)(zTopNm / 1e6);
        double printZ = firstLayerNm / 1e6;
        for (long k = 1; ; k++)
        {
            if (printZ + (0.5 * h) >= zTop)
            {
                break;
            }

            list.Add(firstLayerNm + (k * layerNm));
            printZ += h;
        }

        return new LayerGrid([.. list]);
    }

    /// <summary>一般形式（M7 独立层高、M9 可变层高）：严格递增、首项 &gt; 0 的层顶序列。</summary>
    public static LayerGrid FromTops(ReadOnlySpan<long> layerTops)
    {
        long previous = 0;
        foreach (long t in layerTops)
        {
            if (t <= previous)
            {
                throw SlicingException.Of("E-SLC-INPUT.layer_tops");
            }

            previous = t;
        }

        return new LayerGrid(layerTops.ToArray());
    }

    private static long MidHeight(long bottom, long top) => (long)Rounding.HalfUp((Int128)bottom + top, 2);
}

/// <summary>
/// 按组（即按物理头）给出层集合。实现必须是纯函数：结果只取决于参数。喷头在 P1 已确定。
/// </summary>
public interface ILayerHeightPolicy
{
    public LayerGrid Plan(RegionGroupKey key, ToolId tool, long zTopNm);
}

public sealed class UniformLayerHeights(long firstLayerNm, long layerNm) : ILayerHeightPolicy
{
    public long FirstLayerNm { get; } = firstLayerNm;

    public long LayerNm { get; } = layerNm;

    public LayerGrid Plan(RegionGroupKey key, ToolId tool, long zTopNm) => LayerGrid.Uniform(FirstLayerNm, LayerNm, zTopNm);
}

public sealed class PerHeadLayerHeights : ILayerHeightPolicy
{
    private readonly (long First, long Layer)[] heads;

    public PerHeadLayerHeights(IReadOnlyList<(long FirstLayerNm, long LayerNm)> perHead)
    {
        ArgumentNullException.ThrowIfNull(perHead);
        heads = new (long, long)[perHead.Count];
        for (int i = 0; i < heads.Length; i++)
        {
            heads[i] = perHead[i];
        }
    }

    public LayerGrid Plan(RegionGroupKey key, ToolId tool, long zTopNm)
    {
        if (tool.Value >= heads.Length)
        {
            throw SlicingException.Of("E-SLC-INPUT.tool_heights");
        }

        (long first, long layer) = heads[tool.Value];
        return LayerGrid.Uniform(first, layer, zTopNm);
    }
}

/// <summary>
/// 逻辑耗材 → 物理头（`filament_map` 换算为 0 起；P1 一次确定）。
/// </summary>
public sealed class FilamentMap
{
    private readonly int[] toolOfFilament;

    public FilamentMap(IReadOnlyList<ToolId> toolOfFilament, int toolCount)
    {
        ArgumentNullException.ThrowIfNull(toolOfFilament);
        if (toolCount < 1)
        {
            throw SlicingException.Of("E-SLC-INPUT.tool_count");
        }

        this.toolOfFilament = new int[toolOfFilament.Count];
        for (int i = 0; i < this.toolOfFilament.Length; i++)
        {
            int h = toolOfFilament[i].Value;
            if (h >= toolCount)
            {
                throw SlicingException.Of("E-SLC-INPUT.map_range");
            }

            this.toolOfFilament[i] = h;
        }
    }

    /// <summary>耗材 n 映射到头 n（测试与缺省）。</summary>
    public static FilamentMap Identity(int toolCount)
    {
        var map = new ToolId[toolCount];
        for (int i = 0; i < toolCount; i++)
        {
            map[i] = new ToolId(i);
        }

        return new FilamentMap(map, toolCount);
    }

    public int Count => toolOfFilament.Length;

    internal bool SameAs(FilamentMap other) => toolOfFilament.AsSpan().SequenceEqual(other.toolOfFilament);

    public ToolId ToolOf(FilamentId filament)
    {
        if (filament.Value >= toolOfFilament.Length)
        {
            throw SlicingException.Of("E-SLC-INPUT.map_coverage");
        }

        return new ToolId(toolOfFilament[filament.Value]);
    }
}
