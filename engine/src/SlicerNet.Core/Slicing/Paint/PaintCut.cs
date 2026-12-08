using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Support;

namespace SlicerNet.Core.Slicing.Paint;

/// <summary>
/// 侧面分割之后的宽度裁切与合并〔Lix MultiMaterialSegmentation.cpp <c>cut_segmented_layers</c>、<c>merge_segmented_layers</c>〕。只读行为，结构自写。
/// Lix 按头层高的"成段颜色"（层合并倍数 n &gt; 1）：互锁深度按段交替（<see cref="CutToWidth"/> 的 <c>multiples</c>）；全部 n = 1 时与此前逐字节相同。
/// </summary>
internal static class PaintCut
{
    private const float Eps = 100f; // SCALED_EPSILON

    /// <summary>段梯从这一层（物体细层号，0 为首层）起数：首层保持自己的层高，段从这层起〔Lix Print.hpp <c>PrintObject::first_combined_layer_idx</c>〕。</summary>
    internal const int FirstCombinedLayerIndex = 1;

    /// <summary>宽度裁切〔<c>cut_segmented_layers</c>〕：各状态区域只留离层轮廓不超过裁切宽度的带。互锁深度 &gt; 0 时偶数层用互锁深度、奇数层用最大宽度；宽度 ≤ 0 的层该状态不裁；宽度为 nm。
    /// 只在最大宽度或互锁深度 &gt; 0 且未开互锁梁时调用（调用方判）。<paramref name="multiples"/> 为各状态的层合并倍数（下标 = 状态，0 为底色恒 1；null 为全 1）：
    /// n &gt; 1 的成段颜色按段交替互锁深度，层号 i ≥ <see cref="FirstCombinedLayerIndex"/> 时取 (i − 1) / n 的奇偶，否则取 0，其余颜色仍按层奇偶。</summary>
    public static void CutToWidth(PaintSideLayer[] layers, float maxWidthNm, float interlockingDepthNm, int maxParallel, CancellationToken ct, int[]? multiples = null)
    {
        ArgumentNullException.ThrowIfNull(layers);
        var options = new ParallelOptions { MaxDegreeOfParallelism = maxParallel, CancellationToken = ct };
        if (multiples is not null && interlockingDepthNm != 0f)
        {
            CutToWidthPerRun(layers, maxWidthNm, interlockingDepthNm, multiples, options, ct);
            return;
        }

        Parallel.For(0, layers.Length, options, i =>
        {
            PaintSideLayer layer = layers[i];
            if (layer.Regions is not { } regions)
            {
                return; // 本层没有涂色线：各状态为空，裁切后仍为空
            }

            float width = interlockingDepthNm == 0f ? maxWidthNm : (i % 2 == 0 ? interlockingDepthNm : maxWidthNm);
            if (width <= 0f)
            {
                return;
            }

            PolygonSet inset = ClassicGeo.OffsetEx(layer.Input, -width);
            var cut = new PolygonSet[regions.Length];
            for (int s = 0; s < regions.Length; s++)
            {
                ct.ThrowIfCancellationRequested();
                cut[s] = regions[s].Count == 0 ? regions[s] : ClassicGeo.DifferenceEx(regions[s], inset);
            }

            layers[i] = layer with { Regions = cut };
        });
    }

    /// <summary>有成段颜色时的宽度裁切〔Lix <c>colour_cut_width</c>〕：每层每状态各取裁切宽度，≤ 0 的不裁；层轮廓按互锁深度、按另一宽度各内缩一次，按需求出。</summary>
    private static void CutToWidthPerRun(PaintSideLayer[] layers, float maxWidthNm, float interlockingDepthNm, int[] multiples, ParallelOptions options, CancellationToken ct)
    {
        Parallel.For(0, layers.Length, options, i =>
        {
            PaintSideLayer layer = layers[i];
            if (layer.Regions is not { } regions)
            {
                return; // 本层没有涂色线：各状态为空，裁切后仍为空
            }

            PolygonSet? insetDepth = null, insetOther = null;
            PolygonSet InsetBy(float width) => width == interlockingDepthNm
                ? insetDepth ??= ClassicGeo.OffsetEx(layer.Input, -width)
                : insetOther ??= ClassicGeo.OffsetEx(layer.Input, -width);

            var cut = new PolygonSet[regions.Length];
            bool anyCut = false;
            for (int s = 0; s < regions.Length; s++)
            {
                ct.ThrowIfCancellationRequested();
                int parity = i;
                int n = s < multiples.Length ? multiples[s] : 1;
                if (n > 1)
                {
                    parity = i >= FirstCombinedLayerIndex ? (i - FirstCombinedLayerIndex) / n : 0; // 成段颜色按段交替
                }

                float width = parity % 2 == 0 ? interlockingDepthNm : maxWidthNm;
                if (width <= 0f)
                {
                    cut[s] = regions[s]; // 该颜色本层不裁
                    continue;
                }

                anyCut = true;
                cut[s] = regions[s].Count == 0 ? regions[s] : ClassicGeo.DifferenceEx(regions[s], InsetBy(width));
            }

            if (anyCut)
            {
                layers[i] = layer with { Regions = cut };
            }
        });
    }

    /// <summary>侧面结果与顶底结果合并〔<c>merge_segmented_layers</c>〕：各状态的侧面区域先减去全部状态的顶底区域，再并入本状态的顶底区域；两者都非空时求并后按 ±ε 开合去小凹坑。
    /// <paramref name="topBottom"/> 按 [状态][层]，为 null 或空表时只取侧面结果。某层侧面与顶底都为空时返回 null（该层不分割）。</summary>
    public static PolygonSet[]?[] Merge(PaintSideLayer[] layers, PolygonSet[][]? topBottom, int states, int maxParallel, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(layers);
        if (topBottom is { Length: 0 })
        {
            topBottom = null; // 原版顶底结果为空表时只取侧面结果
        }

        // 按（层，状态）为一项逐项动态取：各项只写 merged[i][s]；猫头鹰底部三层各有两三个数秒的状态。全部项完成后逐层判有无非空状态。
        int n = layers.Length;
        var merged = new PolygonSet[n][];
        for (int i = 0; i < n; i++)
        {
            merged[i] = new PolygonSet[states];
        }

        var options = new ParallelOptions { MaxDegreeOfParallelism = maxParallel, CancellationToken = ct };
        PaintParallel.For(n * states, options, k =>
        {
            int i = k / states, s = k % states;
            ct.ThrowIfCancellationRequested();
            PolygonSet[]? side = layers[i].Regions;
            PolygonSet own = side is not null && s < side.Length ? side[s] : PolygonSet.Empty;
            if (own.Count > 0 && topBottom is not null)
            {
                foreach (PolygonSet[] byLayer in topBottom)
                {
                    if (byLayer[i].Count > 0 && own.Count > 0)
                    {
                        own = ClassicGeo.DifferenceEx(own, byLayer[i]);
                    }
                }
            }

            if (topBottom is not null && topBottom[s][i].Count > 0)
            {
                own = own.Count == 0 ? topBottom[s][i] : ClassicGeo.Offset2Ex(ClassicGeo.UnionEx(own, topBottom[s][i]), Eps, -Eps);
            }

            merged[i][s] = own;
        });

        var output = new PolygonSet[]?[n];
        for (int i = 0; i < n; i++)
        {
            bool any = false;
            for (int s = 0; s < states; s++)
            {
                any |= merged[i][s].Count > 0;
            }

            output[i] = any ? merged[i] : null;
        }

        return output;
    }
}
