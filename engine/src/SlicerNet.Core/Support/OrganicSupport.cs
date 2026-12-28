using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Pipeline;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.Support;

/// <summary>
/// 有机树支撑的整盘装配：逐物体逐复用组做检测、体积、生长、成形与组装（参照实例坐标），平移到组内各实例，再做跨实例检查
/// （命中按 <c>SUPPORT_CROSS_INSTANCE_OVERLAP</c> 拒切，不回退）。<see cref="SupportStage.Execute"/>
/// 不调用本类（<see cref="SupportStage.GenerationReleased"/> 为 false），生产作业的输出不变。
/// </summary>
internal static class OrganicSupport
{
    internal const string CrossInstanceCode = "SUPPORT_CROSS_INSTANCE_OVERLAP";

    /// <summary>一个物体的设置（物体不开支撑时调用方返回 null）。<see cref="Paths"/> 为出线设置（null 时不出线、只做 S5）。</summary>
    internal sealed record ObjectSettings(OverhangDetectionSettings Detection, OrganicSupportSettings Support)
    {
        public SupportPathSettings? Paths { get; init; }

        public Slicing.RaftPlan? Raft { get; init; }

        /// <summary>筏接触层与物体之间间隙层的最大层厚（原版 <c>max_suport_layer_height</c>，nm）。</summary>
        public long RaftGapStepNm { get; init; }
    }

    /// <summary>整盘：<paramref name="settingsFor"/> 给出各物体的设置（不开支撑为 null）。失败或取消时抛出、不返回部分结果；断言失败为内部错误（70）；跨实例重叠为 <c>E-SAFETY-REJECT</c>。
    /// </summary>
    internal static OrganicSupportResult BuildPlate(
        SliceStageOutput p3, ReadOnlySpan<UnitSlot<SliceUnitResult>> p4, Func<ObjectIndex, ObjectSettings?> settingsFor, ModelVolumeEnvironment env, ParallelOptions parallel,
        NormalSupport.Upstream? up = null)
    {
        ArgumentNullException.ThrowIfNull(p3);
        ArgumentNullException.ThrowIfNull(settingsFor);
        ArgumentNullException.ThrowIfNull(env);
        ArgumentNullException.ThrowIfNull(parallel);
        var objects = new SortedSet<int>();
        LayerPlan plan = p3.Plan.Layers;
        for (int r = 0; r < plan.GroupCount; r++)
        {
            objects.Add(plan.GroupKey(new RegionGroupId(r)).ObjectIndex.Value);
        }

        var groups = new List<GroupSupport>();
        var footprints = new Dictionary<(int Obj, int Inst), List<(SupportLayer Layer, PolygonSet Foot)>>();
        var instances = new List<InstanceSupport>();
        var builds = new List<GroupBuild>();
        foreach (int ov in objects)
        {
            var obj = new ObjectIndex(ov);
            if (settingsFor(obj) is not ObjectSettings os)
            {
                continue;
            }

            foreach (SupportReuseGroup group in ModelVolumeAssembly.ReuseGroups(p3, obj))
            {
                if (BuildGroup(p3, p4, group, os, env, parallel, up) is GroupBuild b)
                {
                    builds.Add(b);
                }
            }
        }

        // 全部组组装完、出线前，各组首层法兰外扩出的部分 / 筏层减去同盘其他实例同 Z 的支撑区域（不分生成先后），再出线。
        for (int k = 0; k < builds.Count; k++)
        {
            GroupBuild b = builds[k];
            GroupSupport gs = FinishGroup(builds, k, parallel);
            groups.Add(gs);
            List<(SupportLayer Layer, PolygonSet Foot)> feet = b.Settings.Paths is null ? Footprints(gs.Layers, b.Settings.Support, parallel) : PathFootprints(gs.Layers, parallel);
            AddCopies(b.Group, gs.Layers, feet, instances, footprints);
        }

        SupportPlan placed = Place(p3, p4, env, instances, footprints, parallel.CancellationToken);
        var reports = new List<OrganicSupportReport>(groups.Count);
        foreach ((ObjectIndex o, InstanceIndex i, GroupSupport g) in ModelVolumeAssembly.PerObject(groups, static g => g.Group))
        {
            reports.Add(g.Report with { ObjectIndex = o, Reference = i });
        }

        return new OrganicSupportResult(placed, reports);
    }

    /// <summary>一个复用组的结果按组内各实例平移成实例支撑（参照实例坐标 → 各实例），足迹同样平移，供 <see cref="Place"/> 的跨实例检查。</summary>
    internal static void AddCopies(
        SupportReuseGroup group, IReadOnlyList<SupportLayer> layers0, List<(SupportLayer Layer, PolygonSet Foot)> feet, List<InstanceSupport> instances,
        Dictionary<(int Obj, int Inst), List<(SupportLayer Layer, PolygonSet Foot)>> footprints)
    {
        foreach (SupportCopy c in group.Copies)
        {
            var layers = new List<SupportLayer>(layers0.Count);
            var copyFeet = new List<(SupportLayer, PolygonSet)>(feet.Count);
            for (int k = 0; k < layers0.Count; k++)
            {
                SupportLayer l = layers0[k];
                var areas = new List<SupportArea>(l.Areas.Count);
                foreach (SupportArea a in l.Areas)
                {
                    areas.Add(a with { Region = Shift(a.Region, c.ShiftXNm, c.ShiftYNm) });
                }

                var units = new List<SupportPathUnit>(l.Units.Count);
                foreach (SupportPathUnit u in l.Units)
                {
                    units.Add(SupportToolpaths.Shift(u, c.ShiftXNm, c.ShiftYNm));
                }

                var moved = l with { Areas = areas, Units = units };
                layers.Add(moved);
                copyFeet.Add((moved, Shift(feet[k].Foot, c.ShiftXNm, c.ShiftYNm)));
            }

            instances.Add(new InstanceSupport(c.ObjectIndex, c.Instance, layers));
            footprints[(c.ObjectIndex.Value, c.Instance.Value)] = copyFeet;
        }
    }

    internal static SupportPlan Place(
        SliceStageOutput p3, ReadOnlySpan<UnitSlot<SliceUnitResult>> p4, ModelVolumeEnvironment env, List<InstanceSupport> instances,
        Dictionary<(int Obj, int Inst), List<(SupportLayer Layer, PolygonSet Foot)>> footprints, CancellationToken ct)
    {
        Collections.StableSort.Sort(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(instances), Comparer<InstanceSupport>.Create(static (a, b) =>
        {
            int c = a.ObjectIndex.CompareTo(b.ObjectIndex);
            return c != 0 ? c : a.Instance.CompareTo(b.Instance);
        }));

        CrossSupportOverlapAt? overlap = CrossInstanceCheck(p3, p4, env, footprints, ct);
        return new SupportPlan(instances) { CrossSupportOverlap = overlap };
    }

    /// <summary>一个复用组：S2 检测、S3 体积、S4 生长（含 (b) 不满足时改落床）、S5 成形与组装。参照实例没有可打印层或没有悬垂时 null。</summary>
    internal static GroupBuild? BuildGroup(
        SliceStageOutput p3, ReadOnlySpan<UnitSlot<SliceUnitResult>> p4, SupportReuseGroup group, ObjectSettings os, ModelVolumeEnvironment env, ParallelOptions parallel,
        NormalSupport.Upstream? up = null)
    {
        ArgumentNullException.ThrowIfNull(group);
        ArgumentNullException.ThrowIfNull(os);

        // 整段在原版物体坐标里算：原版 TreeSupport3D 在物体居中坐标里，向零截断与 Clipper 取整不具平移不变性。入口把输入减去物体坐标原点，组装 / 出线结果在末尾加回。
        BoundingBox2 instanceBounds = env.Objects[group.ObjectIndex].Instances[group.Reference.Value].Bounds;
        (Point2 frame, _) = NormalSupport.OriginalFrame(p3.Plan.Scene, group.ObjectIndex.Value, group.Reference.Value, instanceBounds);
        OverhangResult overhangs = SupportStage.DetectOverhangs(p3, p4, group.ObjectIndex, group.Reference, os.Detection, parallel, up, frame);

        // 区域运算走 Clipper1 兼容通道（对应原版 TreeSupport3D / TreeModelVolumes）：体积、生长、成形经 volumes.Clipper1 取用。
        var clipper1 = new Geo.Region.Clipper.Clipper1Channel();
        if (overhangs.Layers.Count == 0
            || SupportStage.InstanceSlices(p3, p4, group.ObjectIndex, group.Reference, parallel.CancellationToken) is not (LayerSet objectGrid, PolygonSet[] taskOutlines))
        {
            return null;
        }

        PolygonSet[] outlines = SupportObjectFrame.ToObject(taskOutlines, frame);

        // 有筏：支撑层网格前接筏层与间隙层，悬垂、轮廓、可落面按偏移取（筏层上为空）；筏接触区 = 物体第 0 层 ⊕ raft_expansion（斜接）。
        LayerSet grid = objectGrid;
        int lo = 0;
        Slicing.RaftPlan? raft = os.Raft;
        if (raft is not null)
        {
            (grid, lo) = OrganicRaft.Grid(raft, objectGrid, os.RaftGapStepNm);
            overhangs = overhangs with { Layers = OrganicRaft.Shift(overhangs.Layers, lo, new OverhangLayer([], PolygonSet.Empty, PolygonSet.Empty)) };
        }

        if (SupportStage.BuildModelVolumes(p3, p4, group, ModelVolumeSettings.From(os.Support.Tree), env, parallel.CancellationToken, clipper1, raft is null ? null : (grid, lo), frame) is not ModelVolumes volumes)
        {
            return null;
        }

        OrganicSupportSettings support = os.Support;

        if (raft is not null)
        {
            long expansion = support.Growth.RaftExpansionNm;
            PolygonSet contactArea = expansion > 0
                ? new SupportGeo(null, parallel.CancellationToken).Offset(outlines[0], expansion, JoinKind.Miter, 3.0)
                : outlines[0];
            support = support with { Growth = support.Growth with { RaftContactLayer = raft.Layers - 1, RaftContactArea = contactArea } };
        }

        // 尖端采样线与出线的旋转原点取物体坐标原点 (0,0)：原版在物体坐标里绕 (0,0) 转（与经典树同）。
        Point2 origin = default;
        support = support with { Growth = support.Growth with { LineOrigin = origin } };
        TreeGrowthResult trees = TreeGrowth.Grow(overhangs, volumes, support.Growth, parallel);

        // 不重叠断言中只取决于模型的障碍：成形期间后台预算。生长结束后才起跑：生长段逐层释放体积缓存，释放不得与同层查询并发；成形与组装不释放。
        // 无论成败都在组装之后停止并等它结束。
        var obstacles = new SupportAssembly.SafetyObstacles(volumes, support, parallel);
        List<SupportLayer> layers;
        PolygonSet layer0Body;
        List<SupportOverlapTrim> trimmed;
        TreeShaping.Shaped shaped;
        try
        {
            shaped = TreeShaping.Shape(trees, volumes, grid, support, parallel);
            layers = SupportAssembly.Assemble(trees, shaped, volumes, grid, support, parallel, out layer0Body, out trimmed, obstacles);
            if (raft is not null)
            {
                System.Threading.CancellationToken ct = parallel.CancellationToken;
                layers = OrganicRaft.Apply(layers, grid, raft, support.Growth.Common.FirstLayerExpansionNm, support.BaseFilament, support.InterfaceFilamentId, f => f(new SupportGeo(null, ct)));
            }
        }
        finally
        {
            obstacles.Stop();
        }

        return new GroupBuild(group, os, layers, layer0Body, grid, frame, overhangs, trees, shaped, support, clipper1) { Trimmed = trimmed };
    }

    /// <summary>第二段：无筏（含一层筏）时首层法兰外扩出的部分、多层筏时的筏层，减去同盘其他实例同 Z 的支撑区域；然后 S6 出线，回到任务坐标，出报告。</summary>
    private static GroupSupport FinishGroup(List<GroupBuild> builds, int k, ParallelOptions parallel)
    {
        GroupBuild b = builds[k];
        CancellationToken ct = parallel.CancellationToken;
        List<SupportLayer> layers = b.Layers;
        if (b.Settings.Raft is Slicing.RaftPlan { Layers: > 1 } raft)
        {
            layers = TrimRaft(layers, raft, (lo, hi) => KeepOut(builds, k, lo, hi, ct), ct);
        }
        else if (b.Grid.Count > 0 && KeepOut(builds, k, b.Grid[0].BottomNm, b.Grid[0].TopNm, ct) is { Count: > 0 } ko)
        {
            layers = TrimFlange(layers, b.Layer0Body, ko, ct);
        }

        if (b.Settings.Paths is SupportPathSettings ps)
        {
            // S6：出线（照原版不做悬空删除）。线位原点取物体坐标原点 (0,0)。
            ps = ps with { LineOrigin = default };
            layers = SupportPathPass.Run(layers, ps, parallel);
        }

        var fallbacks = new List<KernelFallback>();
        foreach ((int layer, string operation, int count) in b.Clipper1.Summary())
        {
            fallbacks.Add(new KernelFallback(layer, operation, count));
        }

        layers = SupportObjectFrame.ToTask(layers, b.Frame);
        var report = new OrganicSupportReport(
            b.Group.ObjectIndex, b.Group.Reference, b.Trees.Stats, b.Trees.Unsupported, b.Shaped.Iterations, b.Shaped.ExtensionLayers, fallbacks)
        {
            Trees = GrowsTrees(b.Overhangs, b.Support.Growth.Tree.TopGapLayers),
            Trimmed = b.Trimmed,
        };
        return new GroupSupport(b.Group, layers, report);
    }

    /// <summary>
    /// 组 <paramref name="k"/> 在 Z 区间 (<paramref name="bottomNm"/>, <paramref name="topNm"/>) 的让位区（该组参照实例的物体坐标）：同盘其他各副本（别组的全部副本、
    /// 本组中除自己以外的副本）与该 Z 区间有正长度重叠的支撑层全部区域，换算到本组坐标后求并。没有时为 null。
    /// </summary>
    private static PolygonSet? KeepOut(List<GroupBuild> builds, int k, long bottomNm, long topNm, CancellationToken ct)
    {
        GroupBuild b = builds[k];
        var parts = new List<PolygonSet>();
        foreach (GroupBuild o in builds)
        {
            foreach (SupportLayer l in o.Layers)
            {
                if (l.PrintZNm - l.ZSpanNm >= topNm || l.PrintZNm <= bottomNm)
                {
                    continue;
                }

                foreach (SupportArea a in l.Areas)
                {
                    if (a.Region.Count == 0)
                    {
                        continue;
                    }

                    foreach (SupportCopy oc in o.Group.Copies)
                    {
                        foreach (SupportCopy c in b.Group.Copies)
                        {
                            if (oc.ObjectIndex == c.ObjectIndex && oc.Instance == c.Instance)
                            {
                                continue; // 副本自己
                            }

                            parts.Add(Shift(a.Region, oc.ShiftXNm + o.Frame.X - c.ShiftXNm - b.Frame.X, oc.ShiftYNm + o.Frame.Y - c.ShiftYNm - b.Frame.Y));
                        }
                    }
                }
            }
        }

        return parts.Count == 0 ? null : new SupportGeo(null, ct).Union(parts);
    }

    private static List<SupportLayer> TrimRaft(List<SupportLayer> layers, Slicing.RaftPlan raft, Func<long, long, PolygonSet?> keepOutAt, CancellationToken ct)
    {
        var g = new SupportGeo(null, ct);
        int contact = raft.Layers - 1;
        var result = new List<SupportLayer>(layers.Count);
        foreach (SupportLayer l in layers)
        {
            int k = l.ObjectLayer;
            // 让位的只有筏材料：第 0 层（筏首层，含其外扩）、筏基层的筏基、筏界面层的筏界面；柱子（树身穿过筏层的部分）、筏接触层与树层不动。
            SupportRaftKind kind = k == 0 ? SupportRaftKind.FirstLayer : k < raft.BaseLayers ? SupportRaftKind.Base : SupportRaftKind.Interface;
            if (k >= contact || keepOutAt(l.PrintZNm - l.ZSpanNm, l.PrintZNm) is not { Count: > 0 } ko)
            {
                result.Add(l);
                continue;
            }

            var areas = new List<SupportArea>(l.Areas.Count);
            foreach (SupportArea a in l.Areas)
            {
                if (a.Raft != kind)
                {
                    areas.Add(a);
                    continue;
                }

                if (g.Intersect(a.Region, ko).Count == 0)
                {
                    areas.Add(a); // 不相交的区域原样保留（不经几何库重整，逐字节不变）
                    continue;
                }

                PolygonSet r = TreeShaping.RemoveTiny(g.Difference(a.Region, ko));
                if (r.Count > 0)
                {
                    areas.Add(a with { Region = r });
                }
            }

            if (areas.Count > 0)
            {
                result.Add(l with { Areas = areas });
            }
        }

        return result;
    }

    /// <summary>第 0 层各基体区域 r → (r ∩ 外扩前基体) ∪ (r − <paramref name="keepOut"/>)，去碎片：只扣法兰外扩出的部分，基体不扣（基体压到邻件支撑仍由跨实例检查判）。</summary>
    private static List<SupportLayer> TrimFlange(List<SupportLayer> layers, PolygonSet body, PolygonSet keepOut, CancellationToken ct)
    {
        var g = new SupportGeo(null, ct);
        var result = new List<SupportLayer>(layers.Count);
        foreach (SupportLayer l in layers)
        {
            if (l.ObjectLayer != 0)
            {
                result.Add(l);
                continue;
            }

            var areas = new List<SupportArea>(l.Areas.Count);
            foreach (SupportArea a in l.Areas)
            {
                if (a.Use != SupportAreaUse.Base)
                {
                    areas.Add(a);
                    continue;
                }

                if (g.Intersect(a.Region, keepOut).Count == 0)
                {
                    areas.Add(a); // 不相交的区域原样保留（不经几何库重整，逐字节不变）
                    continue;
                }

                PolygonSet r = TreeShaping.RemoveTiny(g.Union([g.Intersect(a.Region, body), g.Difference(a.Region, keepOut)]));
                if (r.Count > 0)
                {
                    areas.Add(a with { Region = r });
                }
            }

            if (areas.Count > 0)
            {
                result.Add(l with { Areas = areas });
            }
        }

        return result;
    }

    /// <summary>原版 precalculate 的返回值 &gt; 0：从第 1 层（有筏时为筏层数）起最高的有悬垂层减去顶部 Z 距离层数〔Lix TreeSupport3D.cpp〕。</summary>
    private static bool GrowsTrees(OverhangResult overhangs, int topGapLayers)
    {
        int top = 0;
        for (int layer = 1; layer < overhangs.Layers.Count; layer++)
        {
            if (overhangs.Layers[layer].TreeOverhang.Count > 0)
            {
                top = layer;
            }
        }

        return top - topGapLayers > 0;
    }

    internal static List<(SupportLayer Layer, PolygonSet Foot)> PathFootprints(IReadOnlyList<SupportLayer> layers, ParallelOptions parallel)
    {
        var result = new (SupportLayer, PolygonSet)[layers.Count];
        var pool = new GeoWorkspacePool();
        Parallel.For(0, layers.Count, parallel, k =>
        {
            GeoWorkspace ws = pool.Rent();
            try
            {
                result[k] = (layers[k], SupportToolpaths.Footprint(layers[k].Units, ws, parallel.CancellationToken));
            }
            finally
            {
                pool.Return(ws);
            }
        });

        return [.. result];
    }

    private static List<(SupportLayer Layer, PolygonSet Foot)> Footprints(IReadOnlyList<SupportLayer> layers, OrganicSupportSettings s, ParallelOptions parallel)
    {
        var result = new (SupportLayer, PolygonSet)[layers.Count];
        var pool = new GeoWorkspacePool();
        CancellationToken ct = parallel.CancellationToken;
        Parallel.For(0, layers.Count, parallel, k =>
        {
            SupportLayer l = layers[k];
            GeoWorkspace ws = pool.Rent();
            try
            {
                var g = new SupportGeo(ws, ct);
                var parts = new List<PolygonSet>();
                foreach (SupportArea a in l.Areas)
                {
                    for (int i = 0; i < a.Region.Count; i++)
                    {
                        parts.Add(SupportAssembly.Footprint(g, PolygonSet.Create([a.Region[i]]), a.Use, l.ObjectLayer, l.PrintZNm, s));
                    }
                }

                result[k] = (l, g.Union(parts));
            }
            finally
            {
                pool.Return(ws);
            }
        });

        return [.. result];
    }

    /// <summary>
    /// 跨实例检查（独立兜底，<c>SUPPORT_CROSS_INSTANCE_OVERLAP</c>）：逐层，每个实例 i 的支撑出线足迹与同盘其他每个实例 j 的物体截面（补偿前 / XY 补偿 / 最终补偿之并，偏严）
    /// 与支撑出线足迹（Z 重叠的层）按 5 µm 容差判相交，两个方向都查。压到物体截面：取第一处命中，拒切、不回退。
    /// 只压到对方的支撑或筏（S-SUP-002 0.2p 6.6，Q-0361 负责人 12-15 选 A，照原版）：不拒切，返回第一处，由 P7c 发原版的路径冲突严重警告；
    /// 原版的支撑与筏按物体各自生成、互不避让〔OrcaSlicer 2.5.2 Support/TreeModelVolumes.cpp 68–140、TreeSupport3D.cpp 3669〕，照样出件，只报冲突〔GCode/ConflictChecker.cpp〕。
    /// 物体 brim 本趟不查（由 <see cref="Brim.BrimStage"/> 按实际 brim 圈足迹复查）。S5 的足迹为出线前的估计；S6 须在 P8 写出前按实际路径重做本检查。
    /// </summary>
    private static CrossSupportOverlapAt? CrossInstanceCheck(
        SliceStageOutput p3, ReadOnlySpan<UnitSlot<SliceUnitResult>> p4, ModelVolumeEnvironment env,
        Dictionary<(int Obj, int Inst), List<(SupportLayer Layer, PolygonSet Foot)>> footprints, CancellationToken ct)
    {
        if (footprints.Count == 0)
        {
            return null;
        }

        CrossSupportOverlapAt? supportOverlap = null;
        List<ObstacleInstance> others = ModelVolumeAssembly.AllInstances(p3, p4, env, ct);
        var order = new List<(long Z, int Obj, int Inst, int Index)>();
        foreach (((int o, int i), List<(SupportLayer Layer, PolygonSet Foot)> feet) in footprints)
        {
            for (int k = 0; k < feet.Count; k++)
            {
                order.Add((feet[k].Layer.PrintZNm, o, i, k));
            }
        }

        Collections.StableSort.Sort(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(order));
        foreach ((long _, int o, int i, int k) in order)
        {
            ct.ThrowIfCancellationRequested();
            (SupportLayer layer, PolygonSet foot) = footprints[(o, i)][k];
            if (foot.Count == 0)
            {
                continue;
            }

            long top = layer.PrintZNm, bottom = layer.PrintZNm - layer.ZSpanNm;
            BoundingBox2 fb = TreeGeometry.Box(foot);
            foreach (ObstacleInstance m in others)
            {
                if (m.ObjectIndex.Value == o && m.Instance.Value == i)
                {
                    continue;
                }

                var sections = new List<PolygonSet>();
                foreach (ObstacleLayer ol in m.Layers)
                {
                    if (ol.BottomNm < top && ol.TopNm > bottom)
                    {
                        sections.AddRange(ol.Areas);
                    }
                }

                var supports = new List<PolygonSet>();
                if (footprints.TryGetValue((m.ObjectIndex.Value, m.Instance.Value), out List<(SupportLayer Layer, PolygonSet Foot)>? theirs))
                {
                    foreach ((SupportLayer tl, PolygonSet tf) in theirs)
                    {
                        if (tl.PrintZNm - tl.ZSpanNm < top && tl.PrintZNm > bottom && tf.Count > 0)
                        {
                            supports.Add(tf);
                        }
                    }
                }

                // 压到对方物体截面：拒切（不变）。
                if (Hits(foot, fb, sections, ct) is { } hit)
                {
                    BoundingBox2 hb = TreeGeometry.Box(hit.Count > 0 ? hit : foot);
                    var center = new Point2((hb.Min.X + hb.Max.X) / 2, (hb.Min.Y + hb.Max.Y) / 2);
                    throw Reject(new ObjectIndex(o), new InstanceIndex(i), layer.ObjectLayer, center, env.Objects.Translation);
                }

                // 只压到对方的支撑或筏：照原版照切，记第一处（按 Z 升序检查，先查到的即最低），由 P7c 发严重警告。
                if (supportOverlap is null && Hits(foot, fb, supports, ct) is not null)
                {
                    supportOverlap = new CrossSupportOverlapAt(o, i, m.ObjectIndex.Value, m.Instance.Value, bottom, top);
                }
            }
        }

        return supportOverlap;
    }

    /// <summary><paramref name="foot"/> 与 <paramref name="parts"/> 之并超出 5 µm 容差相交时返回交集（可能为空集，调用方取足迹框），否则 null。</summary>
    private static PolygonSet? Hits(PolygonSet foot, BoundingBox2 fb, List<PolygonSet> parts, CancellationToken ct)
    {
        if (parts.Count == 0)
        {
            return null;
        }

        PolygonSet x = new SupportGeo(null, ct).Union(parts);
        BoundingBox2 xb = TreeGeometry.Box(x);
        if (xb.IsEmpty || fb.Max.X < xb.Min.X || xb.Max.X < fb.Min.X || fb.Max.Y < xb.Min.Y || xb.Max.Y < fb.Min.Y)
        {
            return null;
        }

        return RegionChecks.OverlapsBeyondTolerance(foot, x, OrganicSupportSettings.OverlapToleranceNm) ? new SupportGeo(null, ct).Intersect(foot, x) : null;
    }

    /// <summary>跨实例重叠的安全拒绝（值写作 <c>layer &lt;n&gt; at (&lt;x&gt;, &lt;y&gt;)</c>：n 为物体层号 + 1，x、y 为命中处包围盒中心的盘面坐标，mm 两位小数；提示无参数）。</summary>
    internal static PipelineFailureException Reject(ObjectIndex obj, InstanceIndex inst, int objectLayer, Point2 center, TaskTranslation translation)
    {
        Point2 bed = translation.ToBed(center);
        string value = "layer " + (objectLayer + 1).ToString(CultureInfo.InvariantCulture) + " at (" + Walls.WallFootprint.Mm(bed.X) + ", " + Walls.WallFootprint.Mm(bed.Y) + ")";
        SafetyHint hint = SafetyHints.Build(SafetyHints.SupportCrossInstanceOverlap, new Dictionary<string, string>(StringComparer.Ordinal));
        SupportReason reason = SupportReason.Of("dynamic", CrossInstanceCode, value, CrossInstanceCode) with { Hint = hint };
        return PipelineFailureException.Unsupported(PipelineRun.SafetyRejectCode, reason, new Pipeline.Warnings.WarningLocation(obj, null, inst));
    }

    /// <summary>区域平移（规范形式在平移下不变：各环起点仍为字典序最小顶点）。</summary>
    internal static PolygonSet Shift(PolygonSet s, long dx, long dy)
    {
        if ((dx == 0 && dy == 0) || s.Count == 0)
        {
            return s;
        }

        var raw = new List<(Point2[] Outer, Point2[][] Holes)>(s.Count);
        for (int i = 0; i < s.Count; i++)
        {
            Polygon p = s[i];
            Point2[] outer = p.Outer.ToArray();
            Translation.Translate(outer, new Point2(dx, dy));
            var holes = new Point2[p.HoleCount][];
            for (int h = 0; h < holes.Length; h++)
            {
                holes[h] = p.Hole(h).ToArray();
                Translation.Translate(holes[h], new Point2(dx, dy));
            }

            raw.Add((outer, holes));
        }

        return PolygonSet.Create(raw);
    }
}
