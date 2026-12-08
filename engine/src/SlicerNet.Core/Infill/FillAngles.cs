using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.Infill;

/// <summary>
/// 一个实例（一张物体层表）的逐层角度模板表：按（模板原文、固定角）缓存 <see cref="RotationTemplate.Table"/>，
/// 同一实例的各区域、各单元共用。由 P6 按实例建（非多头独立层高为本区域组的层集合，多头为物体细网格）。
/// </summary>
internal sealed class FillAngleSource
{
    private readonly ConcurrentDictionary<(string Template, double Fixed), RotationTemplate.Table> _cache = new();

    internal FillAngleSource(RotationTemplate.ObjectLayers layers)
    {
        Layers = layers ?? throw new ArgumentNullException(nameof(layers));
    }

    internal RotationTemplate.ObjectLayers Layers { get; }

    internal RotationTemplate.Table Table(string template, double fixedDeg) =>
        _cache.GetOrAdd((template, fixedDeg), static (k, layers) => RotationTemplate.Evaluate(k.Template, k.Fixed, layers), Layers);

    /// <summary>
    /// 区域组层集合的层表〔原版 Layer：bottom_z、print_z、slice_z 为物体坐标（不含筏高）〕：
    /// bottom_z = BottomNm / 1e6，print_z = TopNm / 1e6，slice_z = (SliceZNm − 首层底) / 1e6，筏高 = 首层底 / 1e6（无筏为 0）。
    /// </summary>
    internal static RotationTemplate.ObjectLayers FromLayerSet(LayerSet set, long objectHeightNm, double layerHeightMm, int bottomShells, int topShells)
    {
        ArgumentNullException.ThrowIfNull(set);
        long lift = set[0].BottomNm;
        var layers = new List<RotationTemplate.Layer>(set.Count);
        foreach (LayerSpec l in set.Layers)
        {
            layers.Add(new RotationTemplate.Layer(l.BottomNm / 1e6, l.TopNm / 1e6, (l.SliceZNm - lift) / 1e6));
        }

        return new RotationTemplate.ObjectLayers(layers, lift / 1e6, objectHeightNm, layerHeightMm, bottomShells, topShells);
    }

    /// <summary>
    /// 多头独立层高的物体细网格〔Lix 3bd21e04 `PrintObject.cpp`：粗层的 layer.id() 为其层顶所在细层〕：slice_z 照原版 compute_slice_z〔OrcaSlicer 2.5.2 `PrintObjectSlice.cpp`〕：
    /// Z 抗锯齿开着（<paramref name="zaaOffsetNm"/> 非 null）时第 1 层起为层底 + 偏移，否则（及首层）取层中点。
    /// </summary>
    internal static RotationTemplate.ObjectLayers FromFineTops(IReadOnlyList<long> tops, long firstBottomNm, long objectHeightNm, double layerHeightMm, int bottomShells, int topShells, long? zaaOffsetNm = null)
    {
        ArgumentNullException.ThrowIfNull(tops);
        var layers = new List<RotationTemplate.Layer>(tops.Count);
        long b = firstBottomNm;
        foreach (long t in tops)
        {
            long slice = zaaOffsetNm is long off && layers.Count > 0 ? b + off : (long)Numerics.Rounding.HalfUp(b + t, 2);
            layers.Add(new RotationTemplate.Layer(b / 1e6, t / 1e6, (slice - firstBottomNm) / 1e6));
            b = t;
        }

        return new RotationTemplate.ObjectLayers(layers, firstBottomNm / 1e6, objectHeightNm, layerHeightMm, bottomShells, topShells);
    }
}

/// <summary>P6 读一个区域时用的角度上下文：本实例的模板表与本层在表中的层号（多头为物体细网格层号 <see cref="InfillParameters.ObjectLayer"/>），以及实例的模型旋转量。</summary>
internal readonly record struct FillAngleContext(FillAngleSource Source, int LayerIndex, double ModelRotationRad = 0, float ModelRotationRadF = 0f);
