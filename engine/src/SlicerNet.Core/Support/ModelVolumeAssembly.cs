using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Config;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Pipeline;
using SlicerNet.Core.Pipeline.Stages;
using SlicerNet.Core.Slicing;
using SlicerNet.Core.ToolChange;

namespace SlicerNet.Core.Support;

/// <summary>
/// 模型体积的场景量：可打印区（热床坐标）、停靠区界线（`toolchange.dock_zone_y_min_mm`，热床坐标 nm；档案缺键时调用方按 `MACHINE_PROFILE_MISSING` 不放行，不得到这里）、
/// 换刀设置（brim 保守估计 b̂_o）、P2 塔上界外缘（无塔为 null）、对象表。
/// </summary>
internal sealed record ModelVolumeEnvironment(
    Point2[] BedPolygonBed, long DockZoneYMinBedNm, ToolChangeSettings ToolChange, RectNm? TowerEdge, ObjectTable Objects)
{
    /// <summary>
    /// 由 P7t 同一声明的视图组装（与 P2 塔预查、PB 扣塔同一上界）：换刀设置按 U_all 构造（<see cref="TowerPreCheck.SettingsFor"/>），
    /// 塔上界取 <see cref="TowerPreCheck.EdgeUpperBoundOrNull"/>。设置读不出时以"不支持"结束（不估 brim、不估塔即不能证明避开，fail-closed）。
    /// </summary>
    /// <param name="towerObjectViews">逐物体的 P7t 声明视图（物体 brim 估计按物体取）；null 表示全部物体取全局值。</param>
    internal static ModelVolumeEnvironment Create(
        ConfigView towerView, IReadOnlyList<int> usedFilaments, ObjectTable objects, long firstLayerNm, long layerNm, Point2[] bedPolygonBed, long dockZoneYMinBedNm,
        IReadOnlyDictionary<int, ConfigView>? towerObjectViews = null)
    {
        ArgumentNullException.ThrowIfNull(towerView);
        ArgumentNullException.ThrowIfNull(usedFilaments);
        ArgumentNullException.ThrowIfNull(objects);
        ArgumentNullException.ThrowIfNull(bedPolygonBed);
        // 读不出时"不支持"原样抛出（不出件；P2 已用同一构造先行一次）：不估 brim、不估塔即不能证明避开，不放行。
        (ToolChangeSettings settings, _) = TowerPreCheck.SettingsOrThrow(towerView, usedFilaments, towerObjectViews);

        RectNm? tower = TowerPreCheck.EdgeUpperBoundOrNull(towerView, usedFilaments, objects, firstLayerNm, layerNm);
        if (tower is null && settings.EnablePrimeTower && usedFilaments.Count >= 2)
        {
            throw new PipelineFailureException("prime tower upper bound unavailable; support collision cannot avoid the tower (S-SUP-002 3.2.2; K-SUP2-09)");
        }

        return new ModelVolumeEnvironment(bedPolygonBed, dockZoneYMinBedNm, settings, tower, objects);
    }
}

/// <summary>一个复用组：同一物体中非平移部分相同的实例，参照实例为组内编号最小、有层的实例；<see cref="Copies"/> 含参照实例本身（平移 0）。支撑在参照实例处生成一次、平移到组内各实例；其他组的实例互为外部障碍。</summary>
internal sealed record SupportReuseGroup(ObjectIndex ObjectIndex, InstanceIndex Reference, IReadOnlyList<SupportCopy> Copies);

/// <summary>模型体积外部障碍的组装。</summary>
internal static class ModelVolumeAssembly
{
    /// <summary>
    /// 本物体的复用组（照原版"非平移变换不同即另一物体"〔Lix：Orca 把非平移部分不同的实例拆成不同 PrintObject、各自生成支撑〕）：
    /// 按（物体，实例）升序逐个有层实例，归入第一个"本实例为该组参照实例的纯 XY 平移、且层网格相同"的组，否则自成一组、自任参照实例。
    /// 参照实例因此是组内编号最小、有层的实例；每组生成一次支撑、组内平移复用。物体没有有层实例时为空表。
    /// </summary>
    internal static List<SupportReuseGroup> ReuseGroups(SliceStageOutput p3, ObjectIndex obj)
    {
        ArgumentNullException.ThrowIfNull(p3);
        LayerPlan plan = p3.Plan.Layers;
        var groups = new List<(InstanceIndex Reference, LayerSet Grid, List<SupportCopy> Copies)>();
        foreach ((ObjectIndex o, InstanceIndex i) in InstancesWithLayers(plan))
        {
            if (o != obj)
            {
                continue;
            }

            LayerSet grid = FirstGrid(plan, obj, i);
            bool placed = false;
            foreach ((InstanceIndex reference, LayerSet refGrid, List<SupportCopy> copies) in groups)
            {
                if (SameGrid(plan, obj, i, refGrid) && TryShift(p3.Plan.Scene.Parts, obj, reference, i, out long dx, out long dy))
                {
                    copies.Add(new SupportCopy(i, dx, dy));
                    placed = true;
                    break;
                }
            }

            if (!placed)
            {
                groups.Add((i, grid, [new SupportCopy(i, 0, 0)]));
            }
        }

        var result = new List<SupportReuseGroup>(groups.Count);
        foreach ((InstanceIndex reference, _, List<SupportCopy> copies) in groups)
        {
            result.Add(new SupportReuseGroup(obj, reference, copies));
        }

        return result;
    }

    /// <summary>
    /// 外部障碍：副本为复用组 <paramref name="group"/> 的各实例（<see cref="ReuseGroups"/>，组内为参照实例的纯 XY 平移、层网格相同）；
    /// 同盘全部有层实例（含本物体其他组的实例）的各组各层区域（补偿前、XY 补偿、最终补偿三者，偏保守），brim 估计区（第 0 层轮廓外扩），静态障碍（床外、停靠区、塔上界 ⊕ 2 mm）。
    /// </summary>
    internal static ObstacleField Obstacles(
        SliceStageOutput p3, ReadOnlySpan<UnitSlot<SliceUnitResult>> p4, SupportReuseGroup group, LayerSet grid,
        ModelVolumeSettings settings, ModelVolumeEnvironment env, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(group);
        List<ObstacleInstance> instances = AllInstances(p3, p4, env, cancellation);

        PolygonSet fixedObstacles = ObstacleField.StaticObstacles(env.BedPolygonBed, env.DockZoneYMinBedNm, env.TowerEdge, TowerChecks.TowerClearanceNm, env.Objects.Translation);
        var specs = new LayerSpec[grid.Count];
        for (int l = 0; l < specs.Length; l++)
        {
            specs[l] = grid[l];
        }

        return new ObstacleField(specs, settings.BottomGapLayers, settings.TopGapLayers, settings.XyNm, group.ObjectIndex, instances, group.Copies, fixedObstacles);
    }

    /// <summary>同盘全部有层实例作为障碍（任务坐标，按（物体，实例）升序）：各组各层区域（补偿前、XY 补偿、最终补偿三者）与 brim 估计区。外部障碍与跨实例检查共用同一份口径。</summary>
    internal static List<ObstacleInstance> AllInstances(
        SliceStageOutput p3, ReadOnlySpan<UnitSlot<SliceUnitResult>> p4, ModelVolumeEnvironment env, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(p3);
        ArgumentNullException.ThrowIfNull(env);
        LayerPlan plan = p3.Plan.Layers;
        var instances = new List<ObstacleInstance>();
        foreach ((ObjectIndex o, InstanceIndex i) in InstancesWithLayers(plan))
        {
            cancellation.ThrowIfCancellationRequested();
            instances.Add(Instance(plan, p4, o, i, env, p3.Rafts is { } rafts && rafts.ContainsKey(o.Value)));
        }

        return instances;
    }

    /// <summary>有层的（物体，实例），按（物体，实例）升序、不重复。</summary>
    private static List<(ObjectIndex, InstanceIndex)> InstancesWithLayers(LayerPlan plan)
    {
        var set = new SortedSet<(int, int)>();
        for (int r = 0; r < plan.GroupCount; r++)
        {
            var g = new RegionGroupId(r);
            RegionGroupKey key = plan.GroupKey(g);
            if (plan.LayerSet(g).Count > 0)
            {
                set.Add((key.ObjectIndex.Value, key.Instance.Value));
            }
        }

        var list = new List<(ObjectIndex, InstanceIndex)>(set.Count);
        foreach ((int o, int i) in set)
        {
            list.Add((new ObjectIndex(o), new InstanceIndex(i)));
        }

        return list;
    }

    private static ObstacleInstance Instance(LayerPlan plan, ReadOnlySpan<UnitSlot<SliceUnitResult>> p4, ObjectIndex o, InstanceIndex i, ModelVolumeEnvironment env, bool raft)
    {
        var layers = new List<ObstacleLayer>();
        var first = new List<Point2[]>();
        long firstTop = 0;
        for (int r = 0; r < plan.GroupCount; r++)
        {
            var g = new RegionGroupId(r);
            RegionGroupKey key = plan.GroupKey(g);
            LayerSet set = plan.LayerSet(g);
            if (key.ObjectIndex != o || key.Instance != i)
            {
                continue;
            }

            for (int l = 0; l < set.Count; l++)
            {
                SliceUnitResult unit = p4[plan.Slot(g, l)].Value ?? throw new InvalidOperationException("P4 slot missing");
                var areas = new List<PolygonSet>();
                foreach (LayerRegion lr in unit.Regions)
                {
                    areas.Add(lr.Uncompensated);
                    areas.Add(lr.XyCompensated);
                    areas.Add(lr.Compensated);
                    if (l == 0)
                    {
                        AddRings(first, lr.Uncompensated);
                        AddRings(first, lr.XyCompensated);
                        AddRings(first, lr.Compensated);
                    }
                }

                layers.Add(new ObstacleLayer(set[l].BottomNm, set[l].TopNm, areas));
            }

            firstTop = Math.Max(firstTop, set[0].TopNm);
        }

        PolygonSet brim = PolygonSet.Empty;
        // 有筏的物体不出 brim〔Lix Print.hpp has_brim() 含 !has_raft()〕：不留估计区，否则邻件的筏首层被它削窄（原版不削）。
        if (!raft && env.ToolChange.BrimOf(o).Enabled && first.Count > 0)
        {
            // brim 保守估计 b̂_o（每实例按会出 brim 计；实例包围盒最大边与高度取对象表）。换刀碰撞检查（E-TC-001）不再用它，这里只多避让，不变。
            ObjectInstanceInfo info = env.Objects[o].Instances[i.Value];
            BoundingBox2 bb = info.ConvexHull.Length > 0 ? BoundingBox2.Of(info.ConvexHull) : info.Bounds;
            long side = bb.IsEmpty ? 0 : Math.Max(bb.Max.X - bb.Min.X, bb.Max.Y - bb.Min.Y);
            long bo = TowerChecks.ObjectBrimNm(env.ToolChange, o, side, info.HeightNm);
            PolygonSet floor = RegionOps.Union(RingInput.FromRings(first), FillRule.NonZero, default);
            // 方接（miter 2）的外扩包含圆盘外扩，只多拦。
            brim = bo > 0 ? RegionOps.Offset(RingInput.FromSet(floor), bo, new OffsetOptions { Join = JoinKind.Miter, MiterLimit = 2.0 }) : PolygonSet.Empty;
        }

        return new ObstacleInstance(o, i, layers, brim, firstTop);
    }

    private static LayerSet FirstGrid(LayerPlan plan, ObjectIndex obj, InstanceIndex inst)
    {
        for (int r = 0; r < plan.GroupCount; r++)
        {
            var g = new RegionGroupId(r);
            RegionGroupKey key = plan.GroupKey(g);
            if (key.ObjectIndex == obj && key.Instance == inst && plan.LayerSet(g).Count > 0)
            {
                return plan.LayerSet(g);
            }
        }

        throw new InvalidOperationException("instance without layers (D-SUP-001 4d)");
    }

    private static bool SameGrid(LayerPlan plan, ObjectIndex obj, InstanceIndex inst, LayerSet grid)
    {
        for (int r = 0; r < plan.GroupCount; r++)
        {
            var g = new RegionGroupId(r);
            RegionGroupKey key = plan.GroupKey(g);
            LayerSet set = plan.LayerSet(g);
            if (key.ObjectIndex != obj || key.Instance != inst || set.Count == 0)
            {
                continue;
            }

            bool same = set.Count == grid.Count;
            for (int l = 0; same && l < set.Count; l++)
            {
                same = set[l].BottomNm == grid[l].BottomNm && set[l].TopNm == grid[l].TopNm;
            }

            if (!same)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>实例 k 相对参照实例的平移 t_k（任务坐标 nm）：两实例全部零件（任何类型，含阻断 / 增强体）按零件序一一对应、顶点数相同，各顶点差与 t_k 之差每轴 ≤ <see
    /// cref="ObstacleField.ShiftToleranceNm"/>，且 Z 不平移。不满足（旋转、缩放、镜像不同的实例）即非平移部分不同，不在同一复用组。</summary>
    private static bool TryShift(IReadOnlyList<PreparedPart> parts, ObjectIndex obj, InstanceIndex reference, InstanceIndex k, out long dx, out long dy)
    {
        var a = new List<PreparedPart>();
        var b = new List<PreparedPart>();
        foreach (PreparedPart p in parts)
        {
            if (p.ObjectIndex != obj)
            {
                continue;
            }

            if (p.InstanceIndex == reference)
            {
                a.Add(p);
            }
            else if (p.InstanceIndex == k)
            {
                b.Add(p);
            }
        }

        bool ok = a.Count == b.Count && a.Count > 0;
        dx = 0;
        dy = 0;
        bool have = false;
        long tol = ObstacleField.ShiftToleranceNm;
        for (int n = 0; ok && n < a.Count; n++)
        {
            Point3[] va = a[n].Mesh.Vertices, vb = b[n].Mesh.Vertices;
            ok = a[n].PartIndex == b[n].PartIndex && a[n].Kind == b[n].Kind && va.Length == vb.Length;
            for (int v = 0; ok && v < va.Length; v++)
            {
                long ex = vb[v].X - va[v].X, ey = vb[v].Y - va[v].Y, ez = vb[v].Z - va[v].Z;
                if (!have)
                {
                    dx = ex;
                    dy = ey;
                    have = true;
                }

                ok = Math.Abs(ex - dx) <= tol && Math.Abs(ey - dy) <= tol && Math.Abs(ez) <= tol;
            }
        }

        return ok && have;
    }

    private static void AddRings(List<Point2[]> rings, PolygonSet s)
    {
        for (int i = 0; i < s.Count; i++)
        {
            rings.AddRange(s[i].Rings());
        }
    }
}
