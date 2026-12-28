using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Mdl;
using SlicerNet.Core.Model;
using SlicerNet.Core.Pipeline;
using SlicerNet.Core.Pipeline.Warnings;
using SlicerNet.Core.Slicing.Paint;
using SlicerNet.Core.Support;

namespace SlicerNet.Core.Slicing;

/// <summary>一个涂色实例的分割结果：<see cref="Masks"/> 按 [层][状态]，某层不分割时为 null；<see cref="Boxes"/> 为包围盒；<see cref="PaintedGroups"/>
/// 为根零件带涂色的区域组，只有它们是涂色的父区域；<see cref="VoronoiFailures"/> 为分区图构造失败、按未分割处理的层数。</summary>
internal sealed record PaintInstance(PolygonSet[]?[] Masks, PaintSides.Box[]?[] Boxes, HashSet<int> PaintedGroups, int VoronoiFailures)
{
    /// <summary>带涂色的模型零件（组合路径按它判涂色父区域：区域中任一零件带涂色，修饰体区域以所在零件为根）。</summary>
    public HashSet<PartIndex> PaintedParts { get; init; } = [];

    /// <summary>无组合物体的打印区域序（原版区域编号次序：先各体积区域按首个零件次序，再按涂到的耗材、父区域列涂色区域，按用途耗材去重），互锁梁按它两两配对。</summary>
    public IReadOnlyList<RoleFilaments> RegionOrder { get; init; } = [];

    /// <summary>混色分量偏置的父区域夹取范围：按层，本层有虚拟通道块的偏置非零时为通道 0 与收缩后各物理状态之并再按 5ε 闭运算，否则为 null；整个实例没有混色偏置时整表为 null。</summary>
    public PolygonSet?[]? BiasGeometry { get; init; }

    /// <summary>Local-Z 计划：按本实例的分割在收缩之前建〔照 Lix PrintObjectSlice.cpp〕；未开 Local-Z 且无 Z 渐变行时为 null。G-code 子 Z 输出、塔换刀收集与预留尚未接入，目前恒为 null。</summary>
    internal Mixed.LocalZPlan? LocalZ { get; init; }
}

/// <summary>转移之后区域组的一个区域：用途耗材、区域、贡献零件（升序）。</summary>
internal sealed record PaintPiece(RoleFilaments Roles, PolygonSet Region, PartIndex[] Parts);

/// <summary>P4 的多色涂色接入：规划时的涂色耗材组、P4 之前按实例的分割、P4 单元内的区域转移。</summary>
public static partial class SlicingStages
{
    private const float PaintEps = 100f; // SCALED_EPSILON

    /// <summary>实例（场景零件 [k, end)）是否按涂色分割：耗材数 &gt; 1 且物体有体积带涂色数据〔照 Lix PrintObjectSlice.cpp〕。</summary>
    internal static bool IsPainted(PreparedScene scene, int filamentCount, int k, int end)
    {
        if (filamentCount <= 1 || scene.PaintSources is not { } sources)
        {
            return false;
        }

        for (int j = k; j < end; j++)
        {
            PreparedPart p = scene.Parts[j];
            if (sources.TryGetValue((p.ObjectIndex.Value, p.InstanceIndex.Value, p.PartIndex.Value), out (Part Part, Instance Instance) src) && src.Part.Mesh.PaintColor is not null)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>零件 <paramref name="k"/> ~ <paramref name="end"/> 涂到了会按层收缩到物理耗材的混色虚拟通道。按区域合层时照原版切，层集不同的区域在 z 上可能重叠，照原版保留，P5a
    /// 双检对这些物体不判（<see cref="MultiHead.RegionRunPlan.CollapsedPaintObjects"/>）。</summary>
    internal static bool PaintsCollapsedMixed(PreparedScene scene, Mixed.MixedSlicing mixed, int k, int end)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(mixed);
        if (scene.PaintSources is not { } sources)
        {
            return false;
        }

        for (int j = k; j < end; j++)
        {
            PreparedPart p = scene.Parts[j];
            if (!sources.TryGetValue((p.ObjectIndex.Value, p.InstanceIndex.Value, p.PartIndex.Value), out (Part Part, Instance Instance) src) || src.Part.Mesh.PaintColor is null)
            {
                continue;
            }

            IReadOnlyList<bool> usedStates = PaintTree.UsedStates(src.Part); // 状态集合，不解几何
            for (int state = 1; state < usedStates.Count && state <= mixed.Total; state++)
            {
                if (usedStates[state] && mixed.IsVirtual(new FilamentId(state - 1)) && !mixed.KeepsPaintedChannel(new FilamentId(state - 1)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// 实例涂到的耗材（升序；状态 1 ~ 耗材数，超出的状态丢弃）〔照 PrintApply.cpp painting_extruders〕；实例不按涂色分割时为 null。<paramref name="cache"/> 按零件缓存各状态是否用到。
    /// 有混色时状态收到 N + 启用行数，虚拟状态换成它可能解析到的物理耗材〔照 PrintApply.cpp append_mixed_component_extruders〕；原版另建的虚拟号涂色区域在收缩下始终为空，本库不为它建组；
    /// 不收缩的通道（<see cref="Mixed.MixedSlicing.KeepsPaintedChannel"/>）为虚拟号建组，组合路径同样。
    /// </summary>
    private static List<FilamentId>? PaintedFilaments(PreparedScene scene, int filamentCount, int k, int end, Dictionary<Part, bool[]> cache, Mixed.MixedSlicing? mixed = null)
    {
        if (!IsPainted(scene, filamentCount, k, end))
        {
            return null;
        }

        int physical = filamentCount;
        filamentCount = mixed?.Total ?? filamentCount;

        var used = new bool[filamentCount + 1];
        for (int j = k; j < end; j++)
        {
            PreparedPart p = scene.Parts[j];
            if (!scene.PaintSources!.TryGetValue((p.ObjectIndex.Value, p.InstanceIndex.Value, p.PartIndex.Value), out (Part Part, Instance Instance) src) || src.Part.Mesh.PaintColor is null)
            {
                continue;
            }

            if (!cache.TryGetValue(src.Part, out bool[]? states))
            {
                states = new bool[filamentCount + 1];
                IReadOnlyList<bool> usedStates = PaintTree.UsedStates(src.Part); // 状态集合，不解几何
                for (int state = 1; state < usedStates.Count && state <= filamentCount; state++)
                {
                    states[state] = usedStates[state];
                }

                cache[src.Part] = states;
            }

            for (int s = 1; s <= filamentCount; s++)
            {
                used[s] |= states[s];
            }
        }

        var output = new List<FilamentId>();
        for (int s = 1; s <= physical; s++)
        {
            if (used[s])
            {
                output.Add(new FilamentId(s - 1));
            }
        }

        for (int s = physical + 1; s <= filamentCount; s++)
        {
            if (used[s])
            {
                // 不收缩的通道（Local-Z 行、Z 渐变行）照原版另建虚拟号的涂色区域。
                if (mixed!.KeepsPaintedChannel(new FilamentId(s - 1)))
                {
                    output.Add(new FilamentId(s - 1));
                }

                foreach (FilamentId c in mixed!.Components(new FilamentId(s - 1)))
                {
                    if (!output.Contains(c))
                    {
                        output.Add(c);
                    }
                }
            }
        }

        StableSort.Sort(output);
        return output;
    }

    /// <summary>
    /// P4 单元运行之前按实例求涂色分割。输入为各组 P3 截面施加锥体改动之后的并；侧面分割 → 宽度裁切 → 顶底层 → 合并。没有涂色实例时返回 null；同一实例各组层序不同时判不支持。
    /// <paramref name="paintOf"/> 给出区域组按某外墙耗材的头读取的涂色参数；<paramref name="beamOf"/> 给出物体的 <c>interlocking_beam</c>（开时不做宽度裁切）；
    /// <paramref name="cutOf"/> 给出宽度裁切参数（nm），按物体所在表项的视图读〔照官方 2.4.1 MultiMaterialSegmentation.cpp：<c>print_object.config()</c>〕；不给时取
    /// <paramref name="paintOf"/>(组, null, 组耗材)。
    /// <paramref name="colourMultiples"/> 给出实例各涂色状态的层合并倍数（下标 = 状态 0 ~ 耗材数，0 为底色恒 1；null 为全 1）：打印该颜色涂色区域的区域按 n 个细层成段打印
    /// 〔照 Lix MultiMaterialSegmentation.cpp painted_colour_layer_height_multipliers〕。分割在物体细层上做；全为 1 时结果与不传相同。
    /// </summary>
    internal static Dictionary<int, PaintInstance>? PaintSegmentation(SlicePlan plan, IReadOnlyList<SliceRawResult> p3, IReadOnlyDictionary<int, ConicalOverhang.Delta>? cones,
        Func<RegionGroupKey, RegionConfigRef?, FilamentId, PaintParameters> paintOf, int maxParallel, CancellationToken ct, Func<ObjectIndex, InstanceIndex, int[]?>? colourMultiples = null,
        Func<RegionGroupKey, bool>? beamOf = null, Func<RegionGroupKey, (long MaxWidthNm, long InterlockingDepthNm)>? cutOf = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(p3);
        ArgumentNullException.ThrowIfNull(paintOf);
        PreparedScene scene = plan.Scene;
        int filamentCount = plan.Settings.Filaments.Count;
        if (filamentCount <= 1 || scene.PaintSources is not { } sources)
        {
            return null;
        }

        var instances = new SortedDictionary<(int Obj, int Inst), List<GroupPlan>>();
        foreach (GroupPlan g in plan.Groups)
        {
            if (g.Planned is not null || plan.IsCopy(g))
            {
                continue; // 按区域合层的实例已在细层影子规划上做过；副本取来源的结果
            }

            var key = (g.Key.ObjectIndex.Value, g.Key.Instance.Value);
            if (!instances.TryGetValue(key, out List<GroupPlan>? list))
            {
                list = [];
                instances[key] = list;
            }

            list.Add(g);
        }

        bool Painted((int Obj, int Inst) instance)
        {
            bool painted = false;
            foreach (KeyValuePair<(int Obj, int Inst, int Part), (Part Part, Instance Instance)> s in sources)
            {
                painted |= s.Key.Obj == instance.Obj && s.Key.Inst == instance.Inst && s.Value.Part.Mesh.PaintColor is not null;
            }

            return painted;
        }

        // 进度（只用于显示）："Slicing mesh" PaintFrom–RegionUnitsFrom 由各涂色实例均分。
        int paintedCount = 0, paintedIndex = 0;
        foreach ((int Obj, int Inst) key in instances.Keys)
        {
            paintedCount += Painted(key) ? 1 : 0;
        }

        Dictionary<int, PaintInstance>? output = null;
        foreach (KeyValuePair<(int Obj, int Inst), List<GroupPlan>> kv in instances)
        {
            if (!Painted(kv.Key))
            {
                continue;
            }

            List<GroupPlan> groups = kv.Value;
            for (int j = 1; j < groups.Count; j++)
            {
                if (!SameLayerSet(groups[0], groups[j]))
                {
                    // 多头独立层高时涂色物体按区域合层，在细层影子规划（同一层集合）上分割；到这里是实现缺陷。
                    throw new InvalidOperationException("internal error: painted instance with differing layer sets (ADR-040 D13.8)");
                }
            }

            int[]? multiples = NormalizeMultiples(colourMultiples?.Invoke(groups[0].Key.ObjectIndex, groups[0].Key.Instance), (plan.Settings.Mixed?.Total ?? filamentCount) + 1);
            int span = Pipeline.SliceProgress.RegionUnitsFrom - Pipeline.SliceProgress.PaintFrom;
            Pipeline.SliceProgress.Milestones? progress = Pipeline.SliceProgress.BeginMilestones(
                Pipeline.SliceProgress.PaintFrom + (span * paintedIndex / paintedCount), Pipeline.SliceProgress.PaintFrom + (span * (paintedIndex + 1) / paintedCount),
                Pipeline.SliceProgress.SlicingMesh);
            paintedIndex++;
            (output ??= [])[groups[0].Id] = PaintOneInstance(plan, p3, cones, groups, sources, paintOf, beamOf?.Invoke(groups[0].Key) ?? false, maxParallel, multiples, ct, cutOf, progress);
        }

        return output;
    }

    /// <summary>倍数表按状态数补齐：缺项与 &lt; 1 的取 1，状态 0（底色）恒 1；没有 n &gt; 1 的颜色时返回 null（各处走 n = 1 的原路径，结果逐字节不变）。</summary>
    /// <summary>宽度裁切参数取自涂色参数（不给 <c>cutOf</c> 时的取法）。</summary>
    private static (long MaxWidthNm, long InterlockingDepthNm) CutOf(PaintParameters p) => (p.MaxWidthNm, p.InterlockingDepthNm);

    private static int[]? NormalizeMultiples(int[]? given, int states)
    {
        if (given is null)
        {
            return null;
        }

        var m = new int[states];
        bool any = false;
        for (int s = 0; s < states; s++)
        {
            m[s] = s > 0 && s < given.Length && given[s] > 1 ? given[s] : 1;
            any |= m[s] > 1;
        }

        return any ? m : null;
    }

    private static bool SameLayerSet(GroupPlan a, GroupPlan b)
    {
        if (a.Layers.Count != b.Layers.Count)
        {
            return false;
        }

        for (int i = 0; i < a.Layers.Count; i++)
        {
            if (a.Layers[i].TopNm != b.Layers[i].TopNm || a.Layers[i].BottomNm != b.Layers[i].BottomNm)
            {
                return false;
            }
        }

        return true;
    }

    private static PaintInstance PaintOneInstance(SlicePlan plan, IReadOnlyList<SliceRawResult> p3, IReadOnlyDictionary<int, ConicalOverhang.Delta>? cones, List<GroupPlan> groups,
        IReadOnlyDictionary<(int Obj, int Inst, int Part), (Part Part, Instance Instance)> sources, Func<RegionGroupKey, RegionConfigRef?, FilamentId, PaintParameters> paintOf, bool beam, int maxParallel,
        int[]? multiples, CancellationToken ct, Func<RegionGroupKey, (long MaxWidthNm, long InterlockingDepthNm)>? cutOf = null, Pipeline.SliceProgress.Milestones? progress = null)
    {
        // 进度位置（大模型实测：叶三角形约 10 %、侧面预处理与投影约 20 %、逐层着色与分区约 50 %、顶底约 20 %）。
        PreparedScene scene = plan.Scene;
        // 混色：分割按全部通道做（状态 0 ~ N + 启用行数），合并之后虚拟通道收缩到物理耗材（CollapseMixed），其后的结果只有状态 0 ~ N。
        Mixed.MixedSlicing? mixed = plan.Settings.Mixed;
        int physicalStates = plan.Settings.Filaments.Count + 1;
        int states = mixed is null ? physicalStates : mixed.Total + 1;
        GroupPlan g0 = groups[0];
        int n = g0.Layers.Count;
        IRegionBoolean boolean = plan.Settings.Boolean;

        // Local-Z 计划：只在设置非 null 且 Local-Z 开或有 Z 渐变行时建；整物体模式要各组本层区域（原版各打印区域的 slices）。
        bool wantLocalZ = mixed?.LocalZ is { } lzSettings && Mixed.LocalZPlanner.Wanted(mixed, lzSettings);
        PolygonSet[][]? groupOwn = wantLocalZ && mixed!.LocalZ!.WholeObjects ? new PolygonSet[n][] : null;

        // 1. 各层输入：各组 O = ⋃可打印 − ⋃负体积，施加锥体改动后求并
        var sliceZ = new long[n];
        var heightMm = new double[n];
        var inputs = new PolygonSet[n];
        var options = new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = maxParallel, CancellationToken = ct };
        PolygonSet[]? text = TextSections(plan, p3, cones, groups, options);
        System.Threading.Tasks.Parallel.For(0, n, options, i =>
        {
            var geo = new Infill.InfillGeometry(null, ct);
            sliceZ[i] = g0.ZBase + g0.Layers[i].SliceZNm;
            heightMm[i] = (g0.Layers[i].TopNm - g0.Layers[i].BottomNm) / 1e6;
            var sets = new List<PolygonSet>(groups.Count);
            foreach (GroupPlan g in groups)
            {
                int slot = plan.Layers.Slot(new RegionGroupId(g.Id), i);
                PolygonSet own = OwnOf(boolean, p3[slot].Parts.ToArray()).Region;
                if (cones is not null && cones.TryGetValue(slot, out ConicalOverhang.Delta? c))
                {
                    own = geo.Union([geo.Diff(own, c.Remove), c.Add]);
                }

                sets.Add(own);
            }

            inputs[i] = geo.Union(sets);
            if (groupOwn is not null)
            {
                groupOwn[i] = text is null || text[i].Count == 0 ? [.. sets] : [.. sets.Select(own => ClassicGeo.DifferenceEx(own, text[i]))];
            }
        });

        // 侧面分割的层轮廓预处理只读各层输入，与下面串行的涂色叶 / 严格面片同时做，在原位置（侧面分割之前）汇合。
        using PaintParallel.Ahead<PolygonSet[]> prepare = PaintParallel.Start(token => PaintSides.Prepare(inputs, maxParallel, token), ct);

        // 2. 涂色叶三角形与严格面片：实例的全部模型零件，按零件次序
        var members = new List<int>();
        var paintedGroups = new HashSet<int>();
        var paintedParts = new HashSet<PartIndex>();
        foreach (GroupPlan g in groups)
        {
            foreach (int j in g.Printable)
            {
                members.Add(j);
                PreparedPart p = scene.Parts[j];
                if (sources.TryGetValue((p.ObjectIndex.Value, p.InstanceIndex.Value, p.PartIndex.Value), out (Part Part, Instance Instance) src) && src.Part.Mesh.PaintColor is not null)
                {
                    paintedGroups.Add(g.Id);
                    paintedParts.Add(p.PartIndex);
                }
            }
        }

        StableSort.Sort(members);
        // 叶只解一次：严格面片与叶三角形一并求，叶三角形为读顶点池的视图
        var triangles = new PaintTriangleChain();
        var surfaces = new List<PaintSurface>(members.Count);
        foreach (int j in members)
        {
            ct.ThrowIfCancellationRequested();
            PreparedPart p = scene.Parts[j];
            (Part part, Instance instance) = sources[(p.ObjectIndex.Value, p.InstanceIndex.Value, p.PartIndex.Value)];
            (PaintSurface surface, IReadOnlyList<PaintTriangle> leaves) = PaintFrame.SurfaceAndTriangles(part, instance, scene.TaskOffset, states, maxParallel: maxParallel);
            triangles.Add(leaves);
            surfaces.Add(surface);
        }

        progress?.At(0.1);

        // 区域表（顶底层的 layer_color_stat）：有成员的组按首个零件次序，再接各涂色父区域 × 涂到的耗材的涂色配置，按用途耗材去重（get_create_region）
        var paintingExtruders = new SortedSet<int>();
        foreach (PaintTriangle t in triangles)
        {
            if (t.State >= 1 && t.State < states)
            {
                paintingExtruders.Add(t.State);
            }
        }

        // 虚拟状态另为它可能解析到的物理耗材建涂色区域〔照 PrintApply.cpp append_mixed_component_extruders〕。
        if (mixed is not null)
        {
            foreach (int e in paintingExtruders.ToArray())
            {
                if (e > mixed.Physical)
                {
                    foreach (FilamentId c in mixed.Components(new FilamentId(e - 1)))
                    {
                        paintingExtruders.Add(c.Value + 1);
                    }
                }
            }
        }

        var parents = new List<(GroupPlan Group, RoleFilaments Roles, int FirstPart)>();
        foreach (GroupPlan g in groups)
        {
            if (g.Printable.Length > 0)
            {
                parents.Add((g, GroupRoles(plan, g, scene.Parts[g.Printable[0]].PartIndex), g.Printable.Min()));
            }
        }

        StableSort.Sort(parents, Comparer<(GroupPlan Group, RoleFilaments Roles, int FirstPart)>.Create((a, b) => a.FirstPart.CompareTo(b.FirstPart)));
        var regionRoles = new List<(RegionGroupKey Key, RegionConfigRef? Entry, RoleFilaments Roles)>();
        void AddRegion(RegionGroupKey key, RoleFilaments roles)
        {
            if (!regionRoles.Exists(r => r.Roles == roles))
            {
                regionRoles.Add((key, null, roles));
            }
        }

        if (UsesCombos(plan.Settings, g0.Key.ObjectIndex) && plan.Settings.Combos is { } combos)
        {
            // 有组合的物体：物体的全部打印区域（体积区域，再接涂到的耗材的涂色区域），按（表项，用途耗材）去重，各区域按自己的表项读参数
            // 〔照 MultiMaterialSegmentation.cpp：遍历物体全部打印区域，含修饰体、高度范围与涂色区域〕。
            foreach ((ComboResult combo, int e) in combos.PaintRegions(g0.Key.ObjectIndex))
            {
                if ((e < 0 || paintingExtruders.Contains(e + 1)) && !regionRoles.Exists(r => r.Entry == combo.Config && r.Roles == combo.Roles))
                {
                    regionRoles.Add((g0.Key, combo.Config, combo.Roles));
                }
            }

            // 虚拟状态的涂色区域（原版按虚拟号另建，进顶底统计）：区域表已为物体涂到的虚拟号建涂色表项；表中没有该虚拟号的表项时（涂色配置落到已有区域上），
            // 按各体积区域换用途耗材求统计用的用途耗材，参数读体积区域的表项（与原版不同）。
            if (mixed is not null)
            {
                foreach (int e in paintingExtruders)
                {
                    if (e <= mixed.Physical || combos.PaintRegions(g0.Key.ObjectIndex).Any(x => x.Painted == e - 1))
                    {
                        continue; // 区域表有虚拟号的涂色表项（物体涂到的虚拟号），已在上面列入
                    }

                    foreach ((ComboResult combo, int pe) in combos.PaintRegions(g0.Key.ObjectIndex))
                    {
                        RoleFilaments painted = PaintedRoles(combo.Roles, combo.Filament, new FilamentId(e - 1));
                        if (pe < 0 && painted != combo.Roles && !regionRoles.Exists(r => r.Entry == combo.Config && r.Roles == painted))
                        {
                            regionRoles.Add((g0.Key, combo.Config, painted));
                        }
                    }
                }
            }
        }
        else
        {
            foreach ((GroupPlan g, RoleFilaments roles, int _) in parents)
            {
                AddRegion(g.Key, roles);
            }

            foreach ((GroupPlan g, RoleFilaments roles, int _) in parents)
            {
                if (paintedGroups.Contains(g.Id))
                {
                    foreach (int e in paintingExtruders)
                    {
                        AddRegion(g.Key, PaintedRoles(roles, g.Key.Filament, new FilamentId(e - 1)));
                    }
                }
            }
        }

        // 互锁梁的区域序（无组合物体）：原版打印区域编号次序，先各体积区域，再按涂到的耗材、父区域建涂色区域〔照 PrintApply.cpp，按配置去重〕。
        var regionOrder = new List<RoleFilaments>();
        foreach ((GroupPlan _, RoleFilaments roles, int _) in parents)
        {
            if (!regionOrder.Contains(roles))
            {
                regionOrder.Add(roles);
            }
        }

        foreach (int e in paintingExtruders)
        {
            foreach ((GroupPlan g, RoleFilaments roles, int _) in parents)
            {
                RoleFilaments painted = PaintedRoles(roles, g.Key.Filament, new FilamentId(e - 1));
                if (paintedGroups.Contains(g.Id) && !regionOrder.Contains(painted))
                {
                    regionOrder.Add(painted);
                }
            }
        }

        var stats = new List<PaintRegionStat>(regionRoles.Count);
        double maxHeight = heightMm.Length == 0 ? 0 : heightMm.Max();
        foreach ((RegionGroupKey key, RegionConfigRef? entry, RoleFilaments roles) in regionRoles)
        {
            PaintParameters pp = paintOf(key, entry, roles.OuterWall);
            float w = (float)(pp.OuterWallWidthNm / 1e6);
            if (w - ((float)maxHeight * (float)(1.0 - (0.25 * Math.PI))) <= 0f)
            {
                // 原版抛 FlowErrorNegativeSpacing、切片失败〔Flow.cpp rounded_rectangle_extrusion_spacing〕
                throw SlicingException.Unsupported("E-SLC-UNSUPPORTED-PAINT.outer_wall", "outer_wall_line_width", pp.OuterWallWidthNm.ToString(CultureInfo.InvariantCulture), ("filament", (roles.OuterWall.Value + 1).ToString(CultureInfo.InvariantCulture)));
            }

            stats.Add(new PaintRegionStat(roles.OuterWall.Value + 1, pp.OuterWallWidthNm / 1e6, pp.TopPenetration, pp.BottomPenetration, pp.GapFill));
        }

        // 侧面分割 → 宽度裁切（物体开互锁梁时不做）→ 顶底层 → 合并〔照 MultiMaterialSegmentation.cpp〕。没有成段颜色时顶底只读预处理后的层轮廓、不读侧面分区，整段与侧面分割、宽度裁切同时做。
        PolygonSet[] prepared = prepare.Join();
        using PaintParallel.Ahead<PolygonSet[][]>? earlyTopBottom = multiples is null
            ? PaintParallel.Start(token => PaintTopBottom.Compute(sliceZ, heightMm, prepared, surfaces, states, stats, maxParallel, token), ct)
            : null;
        progress?.At(0.15);
        PaintSideLayer[] side = PaintSides.Compute(sliceZ, inputs, prepared, triangles, states, maxParallel, ct, out int voronoiFailures, plan.FrameOrigin(g0.Key),
            progress is null ? null : total => progress.Count(0.3, 0.8, total));
        progress?.At(0.8);
        (long cutWidthNm, long cutDepthNm) = cutOf?.Invoke(g0.Key) ?? CutOf(paintOf(g0.Key, null, g0.Key.Filament));
        if (!beam && (cutWidthNm > 0 || cutDepthNm > 0))
        {
            // 成段颜色按段交替互锁深度（层号即本组细层号，0 为首层）
            PaintCut.CutToWidth(side, cutWidthNm, cutDepthNm, maxParallel, ct, multiples);
        }

        var layerInputs = new PolygonSet[n];
        for (int i = 0; i < n; i++)
        {
            layerInputs[i] = side[i].Input;
        }

        // 成段颜色的顶底输入：各层上下边界、裁切后的侧面分割、最大宽度（互锁梁 + 涂色事先判不支持，原版此时传 0）
        PaintPitch? pitch = null;
        if (multiples is not null)
        {
            var rowTop = new long[n];
            var rowBottom = new long[n];
            for (int i = 0; i < n; i++)
            {
                rowTop[i] = g0.ZBase + g0.Layers[i].TopNm;
                rowBottom[i] = g0.ZBase + g0.Layers[i].BottomNm;
            }

            pitch = new PaintPitch(multiples, rowTop, rowBottom, side, cutWidthNm);
        }

        PolygonSet[][] topBottom = earlyTopBottom is not null ? earlyTopBottom.Join() : PaintTopBottom.Compute(sliceZ, heightMm, layerInputs, surfaces, states, stats, maxParallel, ct, pitch);
        progress?.At(0.95);
        PolygonSet[]?[] masks = PaintCut.Merge(side, topBottom, states, maxParallel, ct);
        PolygonSet?[]? biasGeometry = null;
        Mixed.LocalZPlan? localZ = null;
        if (mixed is not null)
        {
            // 分割之后、收缩之前先做表面内缩与分量偏置。
            MixedSurfaceIndentation(mixed, masks, ct);
            MixedComponentSurfaceOffsets(mixed, masks, g0, ct);
        }

        if (text is not null)
        {
            // 文字的范围内不涂色。放在内缩与偏置之后：外扩的通道不会再盖进文字，文字的轮廓上也不留缝。
            System.Threading.Tasks.Parallel.For(0, n, options, i =>
            {
                for (int s = 0; text[i].Count > 0 && s < (masks[i]?.Length ?? 0); s++)
                {
                    masks[i]![s] = masks[i]![s].Count == 0 ? masks[i]![s] : ClassicGeo.DifferenceEx(masks[i]![s], text[i]);
                }
            });
        }

        if (mixed is not null)
        {
            if (wantLocalZ)
            {
                localZ = PlanLocalZ(plan, mixed, groups, g0, inputs, groupOwn, masks, ct);
            }

            // 不收缩的虚拟通道（Local-Z 行、Z 渐变行）照原版保留为虚拟号的涂色区域；组合路径的区域表同样为它们建虚拟号的涂色表项。
            bool[] keep = KeptChannels(mixed, physicalStates);
            masks = CollapseMixed(mixed, masks, g0, physicalStates, keep, maxParallel, ct, out biasGeometry);
            for (int i = 0; text is not null && biasGeometry is not null && i < n; i++)
            {
                biasGeometry[i] = biasGeometry[i] is { } geometry && text[i].Count > 0 ? ClassicGeo.UnionEx(geometry, text[i]) : biasGeometry[i]; // 夹取范围由各通道并成，文字不在任何通道里
            }

            states = masks.Length > 0 && Array.Find(masks, x => x is not null) is { } any ? any.Length : physicalStates;
        }
        var boxes = new PaintSides.Box[]?[n];
        for (int i = 0; i < n; i++)
        {
            if (masks[i] is { } m)
            {
                boxes[i] = new PaintSides.Box[states];
                for (int s = 0; s < states; s++)
                {
                    boxes[i]![s] = PaintSides.Box.Of(m[s]);
                }
            }
        }

        return new PaintInstance(masks, boxes, paintedGroups, voronoiFailures) { PaintedParts = paintedParts, RegionOrder = regionOrder, BiasGeometry = biasGeometry, LocalZ = localZ };
    }

    /// <summary>
    /// 各层里不涂色的范围：文字工具做的文字设为修饰体并写明耗材时，按自己的耗材打印（负责人 2026-12-28；原版涂色盖过一切修饰体，已知差异，D-TXT-002 第 8 节）。没有这种文字时为 null。
    /// 按零件次序累计：文字的截面加进来；排在它之后、自己写了耗材的别的修饰体盖过它，排在它之后的打印零件不受它作用，都从中减去。
    /// 锥体把文字的一部分改归别的耗材的区域时，那一部分照旧涂色。
    /// </summary>
    private static PolygonSet[]? TextSections(SlicePlan plan, IReadOnlyList<SliceRawResult> p3, IReadOnlyDictionary<int, ConicalOverhang.Delta>? cones, List<GroupPlan> groups,
        System.Threading.Tasks.ParallelOptions options)
    {
        if (plan.Settings.Combos?.FilamentModifiers(groups[0].Key.ObjectIndex) is not { } modifiers)
        {
            return null;
        }

        var filaments = new HashSet<FilamentId>(modifiers.Values.Where(m => m.Text).Select(m => m.Filament));
        var text = new PolygonSet[groups[0].Layers.Count];
        System.Threading.Tasks.Parallel.For(0, text.Length, options, i =>
        {
            var sections = new SortedDictionary<PartIndex, PolygonSet>();
            foreach (GroupPlan g in groups)
            {
                foreach (PartSection s in p3[plan.Layers.Slot(new RegionGroupId(g.Id), i)].Parts)
                {
                    if (s.Section.Count > 0 && (s.Role == PartRole.Printable || (s.Role == PartRole.Modifier && modifiers.ContainsKey(s.Part.Value))))
                    {
                        sections.TryAdd(s.Part, s.Section); // 每组都切修饰体，截面相同
                    }
                }
            }

            PolygonSet area = PolygonSet.Empty;
            foreach ((PartIndex part, PolygonSet section) in sections)
            {
                if (modifiers.TryGetValue(part.Value, out (FilamentId Filament, bool Text) own) && own.Text)
                {
                    area = area.Count == 0 ? section : ClassicGeo.UnionEx(area, section);
                }
                else if (area.Count > 0)
                {
                    area = ClassicGeo.DifferenceEx(area, section);
                }
            }

            if (area.Count > 0 && cones is not null && cones.TryGetValue(plan.Peers[plan.Layers.Slot(new RegionGroupId(groups[0].Id), i)][0], out ConicalOverhang.Delta? cone) && cone.Regions is { } rewritten)
            {
                foreach ((_, Interlocking.ComboBeam region) in rewritten.OrderBy(kv => kv.Key, Comparer<Interlocking.ComboKey>.Create(Interlocking.InterlockingStep.CompareKeys)))
                {
                    area = filaments.Contains(region.Combo.Filament) || area.Count == 0 ? area : ClassicGeo.DifferenceEx(area, region.Region);
                }
            }

            text[i] = area;
        });
        return text;
    }

    /// <summary>建本实例的 Local-Z 计划〔照 Lix PrintObjectSlice.cpp〕：整物体模式先把外墙耗材为虚拟号的组区域叠到分割上，再按层建计划。层的全部区域之并取分割输入（各组 O 之并，锥体之后）。组的外墙耗材按组的用途耗材。</summary>
    private static Mixed.LocalZPlan? PlanLocalZ(SlicePlan plan, Mixed.MixedSlicing mixed, List<GroupPlan> groups, GroupPlan g0, PolygonSet[] inputs, PolygonSet[][]? groupOwn,
        PolygonSet[]?[] masks, CancellationToken ct)
    {
        Mixed.MixedLocalZSettings settings = mixed.LocalZ!;
        int n = masks.Length;
        IReadOnlyList<PolygonSet[]?> segmentation = masks;
        if (settings.WholeObjects && groupOwn is not null)
        {
            var outerWall = new uint[groups.Count];
            for (int q = 0; q < groups.Count; q++)
            {
                GroupPlan g = groups[q];
                outerWall[q] = g.Printable.Length == 0 ? 0u : (uint)GroupRoles(plan, g, plan.Scene.Parts[g.Printable[0]].PartIndex).OuterWall.Value + 1;
            }

            var regionsByLayer = new IReadOnlyList<(uint OuterWall1, PolygonSet Slices)>[n];
            for (int i = 0; i < n; i++)
            {
                var regions = new List<(uint, PolygonSet)>(groups.Count);
                for (int q = 0; q < groups.Count; q++)
                {
                    if (outerWall[q] != 0)
                    {
                        regions.Add((outerWall[q], groupOwn[i][q]));
                    }
                }

                regionsByLayer[i] = regions;
            }

            segmentation = Mixed.LocalZPlanner.PlannerSegmentationWithWholeObjectMixedWall(mixed, regionsByLayer, masks);
        }

        var layers = new Mixed.LocalZLayerInput[n];
        for (int i = 0; i < n; i++)
        {
            layers[i] = new Mixed.LocalZLayerInput(g0.Layers[i].BottomNm, g0.Layers[i].TopNm, inputs[i]);
        }

        return Mixed.LocalZPlanner.Build(mixed, settings, segmentation, layers, ct);
    }

    /// <summary>各状态是否不收缩（下标 = 状态 0 ~ 总数，物理状态恒 false）。</summary>
    private static bool[] KeptChannels(Mixed.MixedSlicing mixed, int physicalStates)
    {
        var keep = new bool[mixed.Total + 1];
        for (int s = physicalStates; s < keep.Length; s++)
        {
            keep[s] = mixed.KeepsPaintedChannel(new FilamentId(s - 1));
        }

        return keep;
    }

    /// <summary>
    /// 涂色虚拟通道收缩到物理耗材〔照 Lix PrintObjectSlice.cpp apply_mm_segmentation，<c>mixed_filament_region_collapse</c>
    /// 为真〕。先按通道逐层跟踪竖直区段：本层通道区域的每一块与上一层同通道的活动块相交（包围盒相交且面相交）时取其中最早的起始层，否则以本层起始；
    /// 某层通道为空或不分割时清空活动块。再逐层把每一块按局部层号（本层 − 起始层）解析成物理耗材并入该耗材的状态区域。返回只含状态 0 ~ N 的结果。
    /// 面相交按交集有面积判（原版 <c>ExPolygon::overlaps</c> 按折线求交，只在边界相接时可能不同）。偏置生效时另求各层的父区域夹取范围 <paramref name="biasGeometry"/>（见 <see
    /// cref="PaintInstance.BiasGeometry"/>）。
    /// </summary>
    private static PolygonSet[]?[] CollapseMixed(Mixed.MixedSlicing mixed, PolygonSet[]?[] masks, GroupPlan g0, int physicalStates, bool[] keep, int maxParallel, CancellationToken ct, out PolygonSet?[]? biasGeometry)
    {
        // 保留的通道（keep[s]）不并入物理耗材，结果含状态 0 ~ 总数；没有保留的通道时只含 0 ~ N。
        int outStates = Array.IndexOf(keep, true) >= 0 ? keep.Length : physicalStates;
        int n = masks.Length;
        int total = mixed.Total + 1;
        int virtualStates = total - physicalStates;
        var options = new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = maxParallel, CancellationToken = ct };

        // 竖直区段跟踪拆成三步（结果与逐层串行跟踪逐块相同）：某块的起始层只取决于下一层同通道各块的起始层，下一层同通道为空或该层不分割时没有可接的块。
        // 1. 各层各通道的块与包围盒（逐层并行）。
        var pieces = new (PolygonSet Mask, PaintSides.Box Box)[]?[n, virtualStates];
        System.Threading.Tasks.Parallel.For(0, n, options, i =>
        {
            if (masks[i] is not { } m)
            {
                return;
            }

            for (int s = physicalStates; s < total; s++)
            {
                PolygonSet state = m[s];
                if (state.Count == 0)
                {
                    continue;
                }

                var row = new (PolygonSet Mask, PaintSides.Box Box)[state.Count];
                for (int c = 0; c < state.Count; c++)
                {
                    PolygonSet component = PolygonSet.Create([state[c]]);
                    row[c] = (component, PaintSides.Box.Of(component));
                }

                pieces[i, s - physicalStates] = row;
            }
        });

        // 2. 各块与下一层同通道哪些块面相交：包围盒相交的块对逐对并行求交（耗时集中在底部几层：一块大块要与下一层几百块逐一求交，逐层、逐块并行都分不开）。
        var pairs = new List<(int I, int V, int C, int P)>();
        for (int i = 1; i < n; i++)
        {
            for (int v = 0; v < virtualStates; v++)
            {
                if (pieces[i, v] is not { } row || pieces[i - 1, v] is not { } previous)
                {
                    continue;
                }

                for (int c = 0; c < row.Length; c++)
                {
                    for (int p = 0; p < previous.Length; p++)
                    {
                        if (previous[p].Box.Overlaps(row[c].Box))
                        {
                            pairs.Add((i, v, c, p));
                        }
                    }
                }
            }
        }

        var touching = new bool[pairs.Count];
        System.Threading.Tasks.Parallel.For(0, pairs.Count, options, k =>
        {
            (int i, int v, int c, int p) = pairs[k];
            touching[k] = ClassicGeo.IntersectEx(pieces[i - 1, v]![p].Mask, pieces[i, v]![c].Mask).Count > 0;
        });

        // 各块接到的下一层块（块号递增）。
        var below = new List<int>?[]?[n, virtualStates];
        for (int k = 0; k < pairs.Count; k++)
        {
            if (!touching[k])
            {
                continue;
            }

            (int i, int v, int c, int p) = pairs[k];
            ((below[i, v] ??= new List<int>?[pieces[i, v]!.Length])[c] ??= []).Add(p);
        }

        // 3. 起始层（逐层串行，只有整数）：接到的块取其中最早的起始层，否则以本层起始。
        var starts = new int[]?[n, virtualStates];
        for (int i = 0; i < n; i++)
        {
            ct.ThrowIfCancellationRequested();
            for (int v = 0; v < virtualStates; v++)
            {
                if (pieces[i, v] is not { } row)
                {
                    continue;
                }

                var start = new int[row.Length];
                List<int>?[]? links = below[i, v];
                for (int c = 0; c < row.Length; c++)
                {
                    start[c] = i;
                    if (links?[c] is { } hits)
                    {
                        int[] previous = starts[i - 1, v]!;
                        foreach (int p in hits)
                        {
                            start[c] = Math.Min(start[c], previous[p]);
                        }
                    }
                }

                starts[i, v] = start;
            }
        }

        // 各块按局部层号（本层 − 起始层）解析成物理耗材并入该耗材的状态区域（逐层并行，各层只写自己的结果）；块的次序同串行（通道、块号递增）。
        var output = new PolygonSet[]?[n];
        var bias = new PolygonSet?[n];
        System.Threading.Tasks.Parallel.For(0, n, options, i =>
        {
            if (masks[i] is not { } m)
            {
                return;
            }

            LayerSpec layer = g0.Layers[i];
            bool layerBias = false;
            List<(int Target, Polygon Piece)>? moved = null;
            for (int s = physicalStates; s < total; s++)
            {
                int v = s - physicalStates;
                if (starts[i, v] is not { } start)
                {
                    continue;
                }

                PolygonSet state = m[s];
                for (int c = 0; c < start.Length; c++)
                {
                    if (keep[s])
                    {
                        continue;
                    }

                    FilamentId f = mixed.ResolvePainted(new FilamentId(s - 1), i - start[c], layer.TopNm, layer.BottomNm);
                    (moved ??= []).Add((f.Value + 1, state[c]));
                    if (mixed.BiasOn && Math.Abs(mixed.ComponentSurfaceOffset(new FilamentId(s - 1), i - start[c], layer.TopNm, layer.BottomNm)) > MixEpsilon)
                    {
                        layerBias = true;
                    }
                }

                // 不收缩的通道整体留在本通道：偏置按局部层号判，只有一块时取该块的局部层号，否则取层号。
                if (keep[s] && mixed.BiasOn)
                {
                    int local = start.Length == 1 ? i - start[0] : i;
                    if (Math.Abs(mixed.ComponentSurfaceOffset(new FilamentId(s - 1), local, layer.TopNm, layer.BottomNm)) > MixEpsilon)
                    {
                        layerBias = true;
                    }
                }
            }

            var merged = new PolygonSet[outStates];
            Array.Copy(m, merged, physicalStates);
            for (int s = physicalStates; s < outStates; s++)
            {
                merged[s] = keep[s] ? m[s] : PolygonSet.Empty;
            }

            if (moved is not null)
            {
                for (int t = 1; t < physicalStates; t++)
                {
                    var into = new List<Polygon>();
                    foreach ((int target, Polygon piece) in moved)
                    {
                        if (target == t)
                        {
                            into.Add(piece);
                        }
                    }

                    if (into.Count > 0)
                    {
                        PolygonSet add = PolygonSet.Create(into);
                        merged[t] = merged[t].Count == 0 ? ClassicGeo.UnionEx(add) : ClassicGeo.UnionEx(merged[t], add);
                    }
                }
            }

            output[i] = merged;
            if (layerBias)
            {
                // 通道 0 与各物理状态之并，多于一块时求并后按 5ε 闭运算。
                var all = new List<Polygon>();
                for (int t = 0; t < outStates; t++)
                {
                    Append(all, merged[t]);
                }

                if (all.Count > 0)
                {
                    bias[i] = all.Count > 1 ? ClassicGeo.Offset2Ex(ClassicGeo.UnionEx(PolygonSet.Create(all)), 5 * PaintEps, -5 * PaintEps) : PolygonSet.Create(all);
                }
            }
        });

        biasGeometry = Array.Exists(bias, b => b is not null) ? bias : null;
        return output;
    }

    /// <summary>无组合物体的组的用途耗材：只来自工艺六键与零件耗材，同组各零件相同，取一个成员零件的。</summary>
    private static RoleFilaments GroupRoles(SlicePlan plan, GroupPlan g, PartIndex part) =>
        plan.Settings.Combos?.Resolve(g.Key.ObjectIndex, g.Layers.Count > 0 ? g.Layers[0].SliceZNm : 0, part, [])?.Roles ?? RoleFilaments.Uniform(g.Key.Filament);

    /// <summary>涂色区域的用途耗材〔照 PrintApply.cpp painted_region_config〕：六键中跟随零件耗材的（解析后等于父区域耗材 <paramref name="parent"/>）改为涂到的耗材，用户指到别的耗材的不变。</summary>
    internal static RoleFilaments PaintedRoles(RoleFilaments roles, FilamentId parent, FilamentId painted)
    {
        FilamentId P(FilamentId r) => r == parent ? painted : r;
        return new RoleFilaments(P(roles.OuterWall), P(roles.InnerWall), P(roles.Sparse), P(roles.Solid), P(roles.Top), P(roles.Bottom));
    }

    /// <summary>
    /// 组合路径的涂色用途耗材，逐字照原版〔PrintApply.cpp painted_region_config〕：键 := 涂到的耗材，当基础耗材 <paramref name="baseExtruder"/>（1 起，
    /// 父区域自身体积的 extruder，可为 0）≤ 0、键 ≤ 0 或键等于基础耗材。六键已解析（≥ 1），基础耗材为 0 时六键全改。
    /// </summary>
    internal static RoleFilaments PaintedRoles(RoleFilaments roles, int baseExtruder, FilamentId painted)
    {
        FilamentId P(FilamentId r) => baseExtruder <= 0 || r.Value + 1 <= 0 || r.Value + 1 == baseExtruder ? painted : r;
        return new RoleFilaments(P(roles.OuterWall), P(roles.InnerWall), P(roles.Sparse), P(roles.Solid), P(roles.Top), P(roles.Bottom));
    }

    /// <summary>
    /// 一层的涂色转移〔照 PrintObjectSlice.cpp apply_mm_segmentation 非混色路径〕。全部同伴由同一函数求出同一结果，各单元取自己的一项。涂色配置与父区域相同（别名）时跳过；有已分配状态时父区域余下部分按 5ε
    /// 开运算保留，收到多于一块的区域按 10ε 闭运算合并。
    /// 同组用途耗材相同的块合为一个区域，不同的另成区域（原版另建 PrintRegion）。
    /// </summary>
    /// <param name="regions">各同伴（锥体之后、补偿之前）的区域。</param>
    /// <param name="parts">各同伴的贡献零件。</param>
    /// <param name="roles">各同伴自己的用途耗材（区域为空的同伴不用）。</param>
    /// <param name="biasGeometry">混色分量偏置的父区域夹取范围（本层，见 <see cref="PaintInstance.BiasGeometry"/>）；无偏置时为 null。</param>
    private static List<PaintPiece>[] PaintTransfer(SlicePlan plan, int[] peers, PolygonSet[] regions, PartIndex[][] parts, RoleFilaments[] roles, PolygonSet[] masks, PaintSides.Box[] boxes, HashSet<int> paintedGroups, CancellationToken ct,
        PolygonSet? biasGeometry = null)
    {
        int m = peers.Length;
        var groupOf = new GroupPlan[m];
        for (int q = 0; q < m; q++)
        {
            groupOf[q] = plan.Groups[plan.Layers.UnitOfSlot(peers[q]).Group.Value];
        }

        bool Target(int q, int e, out (int Peer, RoleFilaments Roles) target)
        {
            var filament = new FilamentId(e - 1);
            int t = Array.FindIndex(groupOf, g => g.Key.Filament == filament);
            RoleFilaments painted = PaintedRoles(roles[q], groupOf[q].Key.Filament, filament);
            target = (t, painted);
            return t >= 0 && painted != roles[q]; // 找不到目标（原版记日志跳过）或涂色配置即父区域（别名）
        }

        // 别名：本实例有该耗材的组、且涂色配置即父区域（原版目标区域即父区域）
        bool Alias(int q, int e)
        {
            var filament = new FilamentId(e - 1);
            return Array.Exists(groupOf, g => g.Key.Filament == filament) && PaintedRoles(roles[q], groupOf[q].Key.Filament, filament) == roles[q];
        }

        List<((int Peer, RoleFilaments Roles) Key, PolygonSet Region, List<int> From)> entries = PaintSplit(m, q => regions[q], q => (q, roles[q]), q => paintedGroups.Contains(groupOf[q].Id), Target, masks, boxes, ct,
            biasGeometry, Alias);
        var output = new List<PaintPiece>[m];
        for (int q = 0; q < m; q++)
        {
            output[q] = [];
        }

        foreach (((int q, RoleFilaments r), PolygonSet region, List<int> from) in entries)
        {
            PartIndex[] sorted = [.. from.SelectMany(x => parts[x]).Distinct()];
            StableSort.Sort(sorted);
            output[q].Add(new PaintPiece(r, region, sorted));
        }

        return output;
    }

    /// <summary>涂色转移中父区域 <c>parent</c> 涂成状态 <c>state</c>（耗材 state − 1）时的目标区域；找不到目标或别名时返回 false（不分配）。</summary>
    private delegate bool PaintTarget<TKey>(int parent, int state, out TKey target);

    /// <summary>
    /// 涂色转移的公共核心（<see cref="PaintTransfer"/> 与组合路径 <c>PaintCombos</c> 共用）〔照 PrintObjectSlice.cpp〕：逐个父区域，未涂色的整块保留；涂色的对每个包围盒相交的状态求目标，父区域 ∩ 状态区域移入目标，
    /// 有已分配状态时余下部分按 5ε 开运算保留。按区域身份 <typeparamref name="TKey"/> 合并，收到多于一块且多边形总数 &gt; 1 的求并后按 10ε 闭运算。返回按首次出现次序的各区域与其来源父区域。
    /// 混色分量偏置（<paramref name="geometry"/> 非空）：包围盒与夹取范围相交、且有已分配状态的父区域先与夹取范围求交，让偏置腾空的部分保持为空，不退回父区域的耗材；
    /// 父区域 ∩ 通道 0 与父区域 ∩ 别名状态（<paramref name="isAlias"/>）合为保留部分，开运算前先减去、之后并回。
    /// </summary>
    /// <param name="thinLoss">非 null 时收集各父区域 5ε 开运算丢失中细的部分 R_q（<see cref="PaintOpeningLoss.Thin"/>），供不漏块检查作合法让出。</param>
    private static List<(TKey Key, PolygonSet Region, List<int> From)> PaintSplit<TKey>(int count, Func<int, PolygonSet> regionOf, Func<int, TKey> keyOf, Func<int, bool> isPainted,
        PaintTarget<TKey> targetOf, PolygonSet[] masks, PaintSides.Box[] boxes, CancellationToken ct, PolygonSet? geometry = null, Func<int, int, bool>? isAlias = null,
        List<PolygonSet>? thinLoss = null)
        where TKey : IEquatable<TKey>
    {
        PaintSides.Box geometryBox = geometry is null ? default : PaintSides.Box.Of(geometry);
        var entries = new List<(TKey Key, List<PolygonSet> Pieces, List<int> From)>();
        void Add(TKey key, PolygonSet piece, int from)
        {
            int at = entries.FindIndex(x => x.Key.Equals(key));
            if (at < 0)
            {
                entries.Add((key, [piece], [from]));
                return;
            }

            entries[at].Pieces.Add(piece);
            entries[at].From.Add(from);
        }

        for (int q = 0; q < count; q++)
        {
            ct.ThrowIfCancellationRequested();
            PolygonSet parent = regionOf(q);
            if (parent.Count == 0)
            {
                continue;
            }

            if (!isPainted(q))
            {
                Add(keyOf(q), parent, q);
                continue;
            }

            PaintSides.Box parentBox = PaintSides.Box.Of(parent);
            bool clamp = geometry is not null && geometry.Count > 0 && parentBox.Overlaps(geometryBox);
            var preserved = new List<Polygon>();
            if (clamp && masks.Length > 0 && masks[0].Count > 0 && parentBox.Overlaps(boxes[0]))
            {
                Append(preserved, ClassicGeo.IntersectEx(parent, masks[0]));
            }

            var explicitSelf = new List<Polygon>();
            var assigned = new List<int>();
            for (int e = 1; e < masks.Length; e++)
            {
                ct.ThrowIfCancellationRequested();
                if (masks[e].Count == 0 || !parentBox.Overlaps(boxes[e]))
                {
                    continue;
                }

                if (!targetOf(q, e, out TKey target))
                {
                    if (clamp && isAlias is not null && isAlias(q, e))
                    {
                        Append(explicitSelf, ClassicGeo.IntersectEx(parent, masks[e]));
                    }

                    continue;
                }

                assigned.Add(e);
                PolygonSet stolen = ClassicGeo.IntersectEx(parent, masks[e]);
                if (stolen.Count > 0)
                {
                    Add(target, stolen, q);
                }
            }

            if (assigned.Count == 0)
            {
                Add(keyOf(q), parent, q);
                continue;
            }

            PolygonSet mine = clamp ? ClassicGeo.IntersectEx(parent, geometry!) : parent;
            foreach (int e in assigned)
            {
                mine = ClassicGeo.DifferenceEx(mine, masks[e]);
                if (mine.Count == 0)
                {
                    break;
                }
            }

            // 偏置夹取时的保留部分（别名之并 ∪ default 之并，再求并）
            PolygonSet keep = PolygonSet.Empty;
            if (clamp)
            {
                var keepPieces = new List<Polygon>();
                Append(keepPieces, explicitSelf.Count > 0 ? ClassicGeo.UnionEx(PolygonSet.Create(explicitSelf)) : PolygonSet.Empty);
                Append(keepPieces, preserved.Count > 0 ? ClassicGeo.UnionEx(PolygonSet.Create(preserved)) : PolygonSet.Empty);
                keep = keepPieces.Count > 0 ? ClassicGeo.UnionEx(PolygonSet.Create(keepPieces)) : PolygonSet.Empty;
                if (mine.Count > 0 && keep.Count > 0)
                {
                    mine = ClassicGeo.DifferenceEx(mine, keep);
                }
            }

            // 父区域减去分割结果会留下大量细碎块（分割输入经过预处理，与区域不完全重合），按 5ε 开运算滤掉
            if (mine.Count > 0)
            {
                PolygonSet beforeOpening = mine;
                mine = ClassicGeo.Offset2Ex(mine, -5 * PaintEps, 5 * PaintEps);
                if (thinLoss is not null)
                {
                    // 开运算删掉的细碎部分按合法让出（原版同一步删掉同样的细刺）：loss_q 用 Clipper1 求，与本段同一内核。
                    PolygonSet thin = PaintOpeningLoss.Thin(ClassicGeo.DifferenceEx(beforeOpening, mine));
                    if (thin.Count > 0)
                    {
                        thinLoss.Add(thin);
                    }
                }
            }

            if (keep.Count > 0)
            {
                var withKeep = new List<Polygon>();
                Append(withKeep, mine);
                Append(withKeep, keep);
                mine = ClassicGeo.UnionEx(PolygonSet.Create(withKeep));
            }

            if (mine.Count > 0)
            {
                Add(keyOf(q), mine, q);
            }
        }

        var output = new List<(TKey Key, PolygonSet Region, List<int> From)>(entries.Count);
        foreach ((TKey key, List<PolygonSet> pieces, List<int> from) in entries)
        {
            ct.ThrowIfCancellationRequested();
            PolygonSet region = pieces[0];
            if (pieces.Count > 1)
            {
                int total = 0;
                foreach (PolygonSet piece in pieces)
                {
                    total += piece.Count;
                }

                region = total > 1 ? ClassicGeo.Offset2Ex(ClassicGeo.UnionEx([.. pieces]), 10 * PaintEps, -10 * PaintEps) : ClassicGeo.UnionEx([.. pieces]);
            }

            output.Add((key, region, from));
        }

        return output;
    }

    /// <summary>发"涂色物体不做 XY 补偿"告警的组：XY 补偿非 0 的各涂色物体的第一个涂色实例的第一个组（每物体一条）。副本实例不在 <paramref name="paint"/> 中，涂色与来源相同。</summary>
    private static HashSet<int> PaintedXyGroups(SlicePlan plan, IReadOnlyDictionary<int, PaintInstance> paint, Func<RegionGroupKey, RegionParameters> parametersOf)
    {
        var first = new SortedDictionary<int, int>(); // 物体 → 组
        void Add(int id)
        {
            int obj = plan.Groups[id].Key.ObjectIndex.Value;
            first[obj] = first.TryGetValue(obj, out int known) ? Math.Min(known, id) : id;
        }

        foreach (int id in paint.Keys)
        {
            Add(id);
        }

        foreach ((int copy, int source) in plan.Copies?.FirstGroups() ?? [])
        {
            if (paint.ContainsKey(source))
            {
                Add(copy);
            }
        }

        var groups = new HashSet<int>();
        foreach ((_, int id) in first)
        {
            RegionParameters rp = parametersOf(plan.Groups[id].Key);
            if (rp.XyContourNm != 0 || rp.XyHoleNm != 0)
            {
                groups.Add(id);
            }
        }

        return groups;
    }

    /// <summary>区域组 <paramref name="g"/> 的第 <paramref name="layer"/> 层单元是否发"涂色物体不做 XY 补偿"告警。</summary>
    internal static bool EmitsPaintedXyWarning(SlicePlan plan, GroupPlan g, int layer) => layer == 0 && plan.PaintedXyWarnings is { } groups && groups.Contains(g.Id);

    internal static (WarningCode Code, WarningLocation Location, Messages.MessageText Message) PaintedXyWarning(GroupPlan g) =>
        (SlicingWarnings.XyCompensationPainted, new WarningLocation(g.Key.ObjectIndex, null, g.Key.Instance), Messages.MessageTable.Text("W-SLC-XY-COMP-PAINTED"));

    /// <summary>
    /// 一层全部同伴的涂色转移（<see cref="PaintUnit"/> 与互锁梁预算共用）。<paramref name="masks"/> 为空数组时（本层不分割）各同伴原样保留。
    /// 混色时转移按 <paramref name="biasGeometry"/> 夹取父区域，转移之后按各块外墙耗材施加区域级分量偏置（<see cref="MixedRegionBias(SliceSettings, FilamentId,
    /// LayerSpec, PolygonSet)"/>）。
    /// </summary>
    private static List<PaintPiece>[] PaintPieces(SlicePlan plan, int i, int[] peers, Func<int, PolygonSet> regionOf, Func<int, PartIndex[]> partsOf, PolygonSet[] masks, PaintSides.Box[] boxes,
        HashSet<int> paintedGroups, GroupPlan[] groupOf, CancellationToken ct, PolygonSet? biasGeometry = null,
        Func<RegionGroupKey, RegionConfigRef?, int, RegionParameters>? embossParametersOf = null)
    {
        SliceSettings s = plan.Settings;
        int m = peers.Length;
        var regions = new PolygonSet[m];
        var parts = new PartIndex[m][];
        var roles = new RoleFilaments[m];
        for (int q = 0; q < m; q++)
        {
            ct.ThrowIfCancellationRequested();
            groupOf[q] = plan.Groups[plan.Layers.UnitOfSlot(peers[q]).Group.Value];
            regions[q] = regionOf(q);
            parts[q] = partsOf(q);
            roles[q] = parts[q].Length == 0 ? RoleFilaments.Uniform(groupOf[q].Key.Filament)
                : s.Combos?.Resolve(groupOf[q].Key.ObjectIndex, groupOf[q].Layers[i].SliceZNm, parts[q][0], [])?.Roles ?? RoleFilaments.Uniform(groupOf[q].Key.Filament);
        }

        List<PaintPiece>[] pieces = PaintTransfer(plan, peers, regions, parts, roles, masks, boxes, paintedGroups, ct, biasGeometry);
        MixedRegionBias(s, pieces, groupOf, i);
        if (embossParametersOf is not null && m > 0 && EmbossObject(s, groupOf[0].Key.ObjectIndex))
        {
            EmbossPieces(s, pieces, groupOf, i, embossParametersOf);
        }

        return pieces;
    }

    /// <summary>涂色物体的表面浮雕混色夺取〔照 PrintObjectSlice.cpp：浮雕区域只取浮雕零件的 volume_regions，不含
    /// painted_regions；被夺目标为本层全部区域〕：块所在组含浮雕零件、且块的用途耗材等于该零件不涂色时的用途耗材即为浮雕区域。被夺空的块删去。</summary>
    private static void EmbossPieces(SliceSettings s, List<PaintPiece>[] pieces, GroupPlan[] groupOf, int i, Func<RegionGroupKey, RegionConfigRef?, int, RegionParameters> embossParametersOf)
    {
        var at = new List<(int Peer, int Index)>();
        for (int q = 0; q < pieces.Length; q++)
        {
            for (int k = 0; k < pieces[q].Count; k++)
            {
                at.Add((q, k));
            }
        }

        GroupPlan g0 = groupOf[0];
        PolygonSet[]? stolen = EmbossTable(s, g0.Key.ObjectIndex, at.Count, (g0.Layers[i].TopNm - g0.Layers[i].BottomNm) / 1e6, i == 0, n =>
        {
            (int q, int k) = at[n];
            GroupPlan qg = groupOf[q];
            PaintPiece piece = pieces[q][k];
            RoleFilaments OwnRoles(int p) =>
                s.Combos?.Resolve(qg.Key.ObjectIndex, qg.Layers[i].SliceZNm, new PartIndex(p), [])?.Roles ?? RoleFilaments.Uniform(qg.Key.Filament);
            bool Member(int p) => Array.IndexOf(qg.Printable, p) >= 0 && OwnRoles(p) == piece.Roles;
            return (piece.Region, piece.Roles.OuterWall, Member,
                () => EmbossParameters(s, head => embossParametersOf(qg.Key, null, head), piece.Roles.OuterWall, piece.Roles.InnerWall));
        });
        if (stolen is null)
        {
            return;
        }

        for (int n = 0; n < at.Count; n++)
        {
            (int q, int k) = at[n];
            pieces[q][k] = pieces[q][k] with { Region = stolen[n] };
        }

        foreach (List<PaintPiece> list in pieces)
        {
            list.RemoveAll(p => p.Region.Count == 0);
        }
    }

    private static List<Interlocking.PaintSlice> PaintSlices(List<PaintPiece>[] pieces, GroupPlan[] groupOf)
    {
        var output = new List<Interlocking.PaintSlice>();
        for (int q = 0; q < pieces.Length; q++)
        {
            foreach (PaintPiece p in pieces[q])
            {
                output.Add(new Interlocking.PaintSlice(new Interlocking.PaintKey(groupOf[q].Id, p.Roles), p.Region, p.Parts));
            }
        }

        return output;
    }

    /// <summary>用互锁梁改写后的区域替换涂色转移的结果：有的换区域（贡献零件为空时保留原有），本层原本没有的按区域身份的次序加到所在组，空区域删去。</summary>
    private static void ReplacePieces(List<PaintPiece>[] pieces, GroupPlan[] groupOf, Dictionary<Interlocking.PaintKey, Interlocking.PaintBeam> rewritten)
    {
        var seen = new HashSet<Interlocking.PaintKey>();
        for (int q = 0; q < pieces.Length; q++)
        {
            for (int k = 0; k < pieces[q].Count; k++)
            {
                var id = new Interlocking.PaintKey(groupOf[q].Id, pieces[q][k].Roles);
                seen.Add(id);
                if (rewritten.TryGetValue(id, out Interlocking.PaintBeam? b))
                {
                    pieces[q][k] = pieces[q][k] with { Region = b.Region, Parts = b.Parts.Length > 0 ? b.Parts : pieces[q][k].Parts };
                }
            }
        }

        foreach (KeyValuePair<Interlocking.PaintKey, Interlocking.PaintBeam> kv in rewritten)
        {
            int q = Array.FindIndex(groupOf, x => x.Id == kv.Key.Group);
            if (q >= 0 && !seen.Contains(kv.Key) && kv.Value.Region.Count > 0 && kv.Value.Parts.Length > 0)
            {
                pieces[q].Add(new PaintPiece(kv.Key.Roles, kv.Value.Region, kv.Value.Parts));
            }
        }

        foreach (List<PaintPiece> list in pieces)
        {
            list.RemoveAll(p => p.Region.Count == 0);
        }
    }

    /// <summary>涂色层的 P4 单元：全部同伴的区域经 <see cref="PaintTransfer"/> 转移，本组的块按外墙、内墙耗材分墙组，再按全部同伴的墙组施加象脚（XY 补偿已取
    /// 0）。开互锁梁的涂色物体：转移之后、分墙组之前换入改写后的区域（<paramref name="beamed"/>）。</summary>
    private static SliceUnitResult PaintUnit(SlicePlan plan, UnitContext ctx, Func<RegionGroupKey, RegionParameters> parametersOf, RegionParameters rp, GroupPlan g, int i, int[] peers, int self, bool efOn,
        Func<int, PolygonSet> regionOf, Func<int, PartIndex[]> partsOf, PolygonSet[] masks, PaintSides.Box[] boxes, HashSet<int> paintedGroups,
        IReadOnlyList<MultiMaterial.YieldEdge> yieldSet, PolygonSet yieldedDomain, Dictionary<Interlocking.PaintKey, Interlocking.PaintBeam>? beamed = null, PolygonSet? biasGeometry = null,
        Func<RegionGroupKey, RegionConfigRef?, int, RegionParameters>? embossParametersOf = null)
    {
        SliceSettings s = plan.Settings;
        int m = peers.Length;
        var groupOf = new GroupPlan[m];
        List<PaintPiece>[] pieces = PaintPieces(plan, i, peers, regionOf, partsOf, masks, boxes, paintedGroups, groupOf, ctx.Cancellation, biasGeometry, embossParametersOf);
        if (beamed is not null)
        {
            ReplacePieces(pieces, groupOf, beamed);
        }

        // 墙组：同组内外墙、内墙耗材相同的块（配置的其余键同一物体相同）
        var walls = new List<List<PaintPiece>>[m];
        var unions = new List<PolygonSet>();
        var owner = new List<(int Peer, int Index)>();
        for (int q = 0; q < m; q++)
        {
            walls[q] = [];
            foreach (PaintPiece p in pieces[q])
            {
                List<PaintPiece>? wg = walls[q].Find(w => w[0].Roles.OuterWall == p.Roles.OuterWall && w[0].Roles.InnerWall == p.Roles.InnerWall);
                if (wg is null)
                {
                    walls[q].Add([p]);
                }
                else
                {
                    wg.Add(p);
                }
            }

            StableSort.Sort(walls[q], Comparer<List<PaintPiece>>.Create((a, b) => MinPart(a).CompareTo(MinPart(b))));
            for (int k = 0; k < walls[q].Count; k++)
            {
                List<PaintPiece> wg = walls[q][k];
                unions.Add(wg.Count == 1 ? wg[0].Region : ClassicGeo.UnionEx([.. wg.Select(p => p.Region)]));
                owner.Add((q, k));
            }
        }

        XyOutcome? outcome = null;
        if (efOn && unions.Count > 0)
        {
            // w_min 取区域顺序第一个区域的参数（原版 regions.front()），线宽按该区域外墙耗材所在的头（本实例有该耗材的组时）
            FilamentId frontWall = walls[owner[0].Peer][owner[0].Index][0].Roles.OuterWall;
            RegionGroupKey frontKey = Array.Exists(groupOf, x => x.Key.Filament == frontWall)
                ? new RegionGroupKey(g.Key.ObjectIndex, g.Key.Instance, frontWall) : groupOf[owner[0].Peer].Key;
            RegionParameters rpFirst = frontKey == g.Key ? rp : parametersOf(frontKey);
            // 涂色区域的表项同父区域（原版 painted 区域配置只改耗材），不走组合剖分时全部读同一表项：减料体时都不并入 Layer::merged（同组合路径）。
            bool[]? merge = unions.Count > 1 ? UniformMergeMask(s, g.Key, partsOf(self), unions.Count) : null;
            outcome = CompensateLayer(s.Offset, s.Boolean, [.. unions], 0, 0, true, ElephantFootAt(rp, i), ElephantFootMinWidth(rpFirst, i, g.Layers[i].TopNm - g.Layers[i].BottomNm),
                s.SliceOf(g.Key.ObjectIndex).ClosingRadiusNm, plan.FrameOrigin(g.Key), merge);
        }

        // 补偿记录的写入者：转移之后区域顺序中第一个非空墙组（各单元按同一结果判定，写入者唯一）
        int writerAt = unions.FindIndex(u => u.Count > 0);
        var output = new List<LayerRegion>();
        for (int at = 0; at < owner.Count; at++)
        {
            if (owner[at].Peer != self || unions[at].Count == 0)
            {
                continue;
            }

            List<PaintPiece> wg = walls[self][owner[at].Index];
            PolygonSet region = unions[at];
            PolygonSet compensated = region;
            PolygonSet xyCompensated = region;
            CompensationRecord record = default;
            if (outcome is { } o)
            {
                compensated = o.Final[at];
                xyCompensated = o.Xy[at];
                bool first = at == writerAt;
                record = new CompensationRecord(ElephantFootAt(rp, i), 0, 0, first ? o.Protected : 0, first ? o.Vanished : 0);
            }

            PartIndex[] wgParts = [.. wg.SelectMany(p => p.Parts).Distinct()];
            StableSort.Sort(wgParts);
            RoleFilaments lead = wg[0].Roles;
            (FilamentId regionFilament, ToolId regionTool) = RegionFilament(s, g, i, g.Key.Filament);
            RegionConfigRef wgConfig = s.ConfigResolver.Resolve(g.Key, wgParts);
            var descriptor = new RegionDescriptor(g.Key.ObjectIndex, g.Key.Instance, new RegionGroupId(g.Id), g.Layers[i], regionFilament, regionTool, wgParts, wgConfig, record)
            {
                Roles = RegionRolesOf(s, g, i, lead, regionFilament, wgConfig),
                Configured = ConfiguredOf(s, g.Key.Filament, lead),
            };
            var fillParts = new List<FillPart>(wg.Count > 1 ? wg.Count : 0);
            if (wg.Count > 1)
            {
                foreach (PaintPiece p in wg)
                {
                    RegionConfigRef partConfig = s.ConfigResolver.Resolve(g.Key, p.Parts);
                    fillParts.Add(new FillPart(partConfig, p.Region)
                    {
                        Roles = RegionRolesOf(s, g, i, p.Roles, regionFilament, partConfig),
                        ConfiguredRoles = ConfiguredOf(s, g.Key.Filament, p.Roles)?.Roles,
                    });
                }
            }

            output.Add(new LayerRegion(descriptor, compensated, xyCompensated, region) { FillParts = fillParts });
        }

        return new SliceUnitResult(output, yieldSet, yieldedDomain) { ElephantFootLslices = outcome?.Lslices };
    }

    private static int MinPart(List<PaintPiece> wallGroup)
    {
        int min = int.MaxValue;
        foreach (PaintPiece p in wallGroup)
        {
            if (p.Parts.Length > 0)
            {
                min = Math.Min(min, p.Parts[0].Value);
            }
        }

        return min;
    }
}
