using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Support;

namespace SlicerNet.Core.Slicing;

/// <summary>
/// 混色的表面偏置与内缩〔照 Lix PrintObjectSlice.cpp〕：涂色分割上的表面内缩（<c>mixed_filament_surface_indentation</c>）与分量偏置
/// （<c>mixed_filament_component_bias_enabled</c> + 行字段 xa / xb），在分割之后、涂色收缩之前施加；区域级分量偏置在涂色转移之后施加。
/// </summary>
public static partial class SlicingStages
{
    private const double MixEpsilon = 1e-4; // 原版 EPSILON

    /// <summary>原版 <c>scale_(mm)</c> 后转 float（SCALING_FACTOR = 1e-6，坐标单位 nm）。</summary>
    private static float ScaledMm(double mm) => (float)(mm / 1e-6);

    private static void Append(List<Polygon> target, PolygonSet set)
    {
        for (int k = 0; k < set.Count; k++)
        {
            target.Add(set[k]);
        }
    }

    // 原版 "if (x.size() > 1) x = union_ex(x)"。
    private static PolygonSet UnionIfMany(PolygonSet set) => set.Count > 1 ? ClassicGeo.UnionEx(set) : set;

    private static PolygonSet UnionIfMany(List<Polygon> pieces) => pieces.Count > 1 ? ClassicGeo.UnionEx(PolygonSet.Create(pieces)) : PolygonSet.Create(pieces);

    /// <summary>
    /// 涂色分割的表面内缩〔照 PrintObjectSlice.cpp apply_mixed_surface_indentation〕：内缩量（已夹到 ±2 mm）绝对值 ≤ EPSILON 或通道数 ≤ N 时不做。
    /// 状态号照原版取 <c>channel_idx + 1</c>、从通道 N 起：与分割的通道约定（通道 c 即耗材 c）差一，实际处理的是通道 N … 总数 − 1 中"下一个号为混色"的通道，已占区域同样按差一的号判定。照译。
    /// </summary>
    private static void MixedSurfaceIndentation(Mixed.MixedSlicing mixed, PolygonSet[]?[] masks, CancellationToken ct)
    {
        double indentation = Math.Clamp((double)mixed.SurfaceIndentation, -2.0, 2.0);
        if (Math.Abs(indentation) <= MixEpsilon)
        {
            return;
        }

        int numPhysical = mixed.Physical;
        int numChannels = mixed.Total + 1;
        if (numChannels <= numPhysical)
        {
            return;
        }

        bool expandOutward = indentation < 0;
        float delta = ScaledMm(Math.Abs(indentation));
        if (delta <= (float)MixEpsilon)
        {
            return;
        }

        for (int i = 0; i < masks.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (masks[i] is not { } m || m.Length != numChannels)
            {
                continue;
            }

            PolygonSet outsideTrimBand = PolygonSet.Empty;
            PolygonSet occupied = PolygonSet.Empty;
            if (expandOutward)
            {
                var pieces = new List<Polygon>();
                for (int c = 0; c < numChannels; c++)
                {
                    if (m[c].Count > 0 && !mixed.IsMixed1((uint)c + 1))
                    {
                        Append(pieces, m[c]);
                    }
                }

                occupied = UnionIfMany(pieces);
            }
            else
            {
                var pieces = new List<Polygon>();
                for (int c = 0; c < numChannels; c++)
                {
                    Append(pieces, m[c]);
                }

                if (pieces.Count > 0)
                {
                    PolygonSet layerMasks = UnionIfMany(pieces);
                    PolygonSet layerInner = UnionIfMany(ClassicGeo.OffsetEx(layerMasks, -delta));
                    outsideTrimBand = UnionIfMany(layerInner.Count == 0 ? layerMasks : ClassicGeo.DifferenceSafeEx(layerMasks, layerInner));
                }
            }

            for (int c = numPhysical; c < numChannels; c++)
            {
                if (m[c].Count == 0 || !mixed.IsMixed1((uint)c + 1))
                {
                    continue;
                }

                PolygonSet adjusted;
                if (expandOutward)
                {
                    adjusted = UnionIfMany(ClassicGeo.OffsetEx(m[c], delta));
                    if (adjusted.Count > 0 && occupied.Count > 0)
                    {
                        adjusted = UnionIfMany(ClassicGeo.DifferenceSafeEx(adjusted, occupied));
                    }
                }
                else
                {
                    adjusted = UnionIfMany(outsideTrimBand.Count == 0 ? m[c] : ClassicGeo.DifferenceSafeEx(m[c], outsideTrimBand));
                }

                m[c] = adjusted;
                if (expandOutward && adjusted.Count > 0)
                {
                    var pieces = new List<Polygon>();
                    Append(pieces, occupied);
                    Append(pieces, adjusted);
                    occupied = UnionIfMany(pieces);
                }
            }
        }
    }

    /// <summary>涂色分割的分量偏置〔照 PrintObjectSlice.cpp
    /// apply_mixed_component_surface_offsets〕：通道按升序原地改写，后面的通道看到前面改写后的结果。<c>component_surface_offset</c> 恒 ≥
    /// 0，外扩一支实际走不到，照译保留。</summary>
    private static void MixedComponentSurfaceOffsets(Mixed.MixedSlicing mixed, PolygonSet[]?[] masks, GroupPlan g0, CancellationToken ct)
    {
        int numPhysical = mixed.Physical;
        int numChannels = mixed.Total + 1;
        if (!mixed.BiasOn || numChannels <= numPhysical + 1)
        {
            return;
        }

        for (int i = 0; i < masks.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (masks[i] is not { } m || m.Length != numChannels)
            {
                continue;
            }

            LayerSpec layer = g0.Layers[i];
            for (int c = 1; c < numChannels; c++)
            {
                if (m[c].Count == 0 || !mixed.IsMixed1((uint)c))
                {
                    continue;
                }

                double offset = mixed.ClampedComponentSurfaceOffset(new FilamentId(c - 1), i, layer.TopNm, layer.BottomNm);
                if (Math.Abs(offset) <= MixEpsilon)
                {
                    continue;
                }

                float delta = ScaledMm(Math.Abs(offset));
                if (delta <= (float)MixEpsilon)
                {
                    continue;
                }

                PolygonSet adjusted = UnionIfMany(ClassicGeo.OffsetEx(m[c], offset > 0 ? -delta : delta));
                if (offset < 0 && adjusted.Count > 0)
                {
                    var others = new List<Polygon>();
                    for (int o = 0; o < numChannels; o++)
                    {
                        if (o != c)
                        {
                            Append(others, m[o]);
                        }
                    }

                    PolygonSet occupiedOther = UnionIfMany(others);
                    if (occupiedOther.Count > 0)
                    {
                        adjusted = UnionIfMany(ClassicGeo.DifferenceSafeEx(adjusted, occupiedOther));
                    }
                }

                m[c] = adjusted;
            }
        }
    }

    /// <summary>区域级分量偏置（一个打印区域）〔照 PrintObjectSlice.cpp apply_mixed_region_surface_offsets〕：外墙耗材为虚拟号时按物体层号求夹值后的偏置，正值内缩
    /// δ。负值时原版外扩并从同层其他区域夺取，但 <c>component_surface_offset</c> 恒 ≥ 0，该支走不到；这里遇到负值按内部错误处理，不静默。</summary>
    internal static PolygonSet MixedRegionBias(SliceSettings s, FilamentId outerWall, LayerSpec layer, PolygonSet region)
    {
        if (s.Mixed is not { BiasOn: true } mixed || region.Count == 0 || !mixed.IsVirtual(outerWall))
        {
            return region;
        }

        double offset = mixed.ClampedComponentSurfaceOffset(outerWall, layer.Index, layer.TopNm, layer.BottomNm);
        if (Math.Abs(offset) <= MixEpsilon)
        {
            return region;
        }

        if (offset < 0)
        {
            throw new InvalidOperationException("internal error: negative mixed component surface offset (component_surface_offset is non-negative; D-MIX-002 step 4)");
        }

        float delta = ScaledMm(offset);
        if (delta <= (float)MixEpsilon)
        {
            return region;
        }

        return UnionIfMany(ClassicGeo.OffsetEx(region, -delta));
    }

    /// <summary>区域级偏置施加到涂色转移的各块（按块的外墙耗材），偏置后为空的块删去。</summary>
    private static void MixedRegionBias(SliceSettings s, List<PaintPiece>[] pieces, GroupPlan[] groupOf, int i)
    {
        if (s.Mixed is not { BiasOn: true })
        {
            return;
        }

        for (int q = 0; q < pieces.Length; q++)
        {
            for (int k = 0; k < pieces[q].Count; k++)
            {
                PaintPiece p = pieces[q][k];
                PolygonSet biased = MixedRegionBias(s, p.Roles.OuterWall, groupOf[q].Layers[i], p.Region);
                if (!ReferenceEquals(biased, p.Region))
                {
                    pieces[q][k] = p with { Region = biased };
                }
            }

            pieces[q].RemoveAll(p => p.Region.Count == 0);
        }
    }
}
