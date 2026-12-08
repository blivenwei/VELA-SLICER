using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Support;

namespace SlicerNet.Core.Slicing;

/// <summary>
/// 未涂色物体的整物体 Local-Z 计划〔照 Lix PrintObjectSlice.cpp〕：<c>dithering_local_z_whole_objects</c> 开且物体没有计划时，
/// 按区域级分量偏置之后、虚拟号解析之前的各区域，把外墙耗材为虚拟号的区域叠成分割（<c>whole_object_local_z_segmentation_by_mixed_wall</c>），再建计划（<c>build_local_z_plan</c>）。
/// </summary>
public static partial class SlicingStages
{
    /// <summary>各未涂色实例（按实例第一个组的组号）的整物体计划；没有时为 null。区域取 P4 单元体的同一函数在补偿之前的结果（同 <see cref="RegionBeforeCompensation"/>），外墙耗材按组（<see
    /// cref="PeerOuterWall"/>）。有组合的物体与涂色实例不在此建。</summary>
    internal static Dictionary<int, Mixed.LocalZPlan>? WholeObjectLocalZ(SlicePlan plan, IReadOnlyList<SliceRawResult> p3, Func<RegionGroupKey, RegionParameters> parametersOf,
        IReadOnlyDictionary<int, ConicalOverhang.Delta>? cones, IReadOnlyDictionary<int, PaintInstance>? paint, int maxParallel, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (plan.Settings.Mixed is not { LocalZ: { WholeObjects: true } settings } mixed || !Mixed.LocalZPlanner.Wanted(mixed, settings))
        {
            return null;
        }

        var instances = new SortedDictionary<(int Obj, int Inst), List<GroupPlan>>();
        foreach (GroupPlan g in plan.Groups)
        {
            if (g.Planned is not null || (paint is not null && paint.ContainsKey(g.FirstGroupOfInstance)) || UsesCombos(plan.Settings, g.Key.ObjectIndex))
            {
                continue;
            }

            var key = (g.Key.ObjectIndex.Value, g.Key.Instance.Value);
            if (!instances.TryGetValue(key, out List<GroupPlan>? list))
            {
                list = [];
                instances[key] = list;
            }

            list.Add(g);
        }

        Dictionary<int, Mixed.LocalZPlan>? output = null;
        foreach (List<GroupPlan> groups in instances.Values)
        {
            GroupPlan g0 = groups[0];
            bool same = true;
            for (int j = 1; j < groups.Count; j++)
            {
                same &= SameLayerSet(g0, groups[j]);
            }

            if (!same)
            {
                continue; // 多头独立层高（守卫已拒混色）
            }

            int n = g0.Layers.Count;
            var regions = new (uint OuterWall1, PolygonSet Slices)?[n, groups.Count];
            var options = new ParallelOptions { MaxDegreeOfParallelism = maxParallel, CancellationToken = ct };
            Parallel.For(0, n * groups.Count, options, k =>
            {
                int i = k / groups.Count;
                int q = k % groups.Count;
                int slot = plan.Layers.Slot(new RegionGroupId(groups[q].Id), i);
                RegionBeforeCompensation(plan, p3, parametersOf, cones, slot, (s, region, parts) =>
                {
                    FilamentId outer = PeerOuterWall(plan, s, parts);
                    regions[i, q] = ((uint)outer.Value + 1, region);
                }, ct, emboss: false); // 原版 Local-Z 计划早于表面浮雕夺取
            });

            var byLayer = new IReadOnlyList<(uint OuterWall1, PolygonSet Slices)>[n];
            var layers = new Mixed.LocalZLayerInput[n];
            for (int i = 0; i < n; i++)
            {
                var list = new List<(uint, PolygonSet)>(groups.Count);
                var all = new List<PolygonSet>(groups.Count);
                for (int q = 0; q < groups.Count; q++)
                {
                    if (regions[i, q] is { } r && r.Slices.Count > 0)
                    {
                        list.Add(r);
                        all.Add(r.Slices);
                    }
                }

                byLayer[i] = list;
                PolygonSet slices = all.Count == 0 ? PolygonSet.Empty : all.Count == 1 ? all[0] : ClassicGeo.UnionEx([.. all]);
                layers[i] = new Mixed.LocalZLayerInput(g0.Layers[i].BottomNm, g0.Layers[i].TopNm, slices);
            }

            // 整物体分割为空（全物体没有外墙耗材为虚拟号的区域）时不建。
            PolygonSet[]?[]? segmentation = Mixed.LocalZPlanner.WholeObjectSegmentation(mixed, byLayer);
            if (segmentation is null)
            {
                continue;
            }

            if (Mixed.LocalZPlanner.Build(mixed, settings, segmentation, layers, ct) is { } lz)
            {
                (output ??= [])[g0.FirstGroupOfInstance] = lz;
            }
        }

        return output;
    }
}
