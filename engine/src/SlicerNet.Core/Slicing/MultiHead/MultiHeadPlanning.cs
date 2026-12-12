using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Pipeline;

namespace SlicerNet.Core.Slicing.MultiHead;

/// <summary>启用多头独立层高时的 P3 规划。网格规划由调用方给出（<see cref="GridPlan"/>），本类做细层预切与成段，再按层集合建立槽位、子高度与切片器。
/// 实例扫描与 M4 的 <c>SlicingStages.PlanCore</c> 相同；M4 路径不经过这里。</summary>
internal static class MultiHeadPlanning
{
    private sealed record Pending(ObjectIndex Object, RegionGroupKey Key, ToolId Tool, long ZBase, long ZTop, int[] Members, int[] Negative, int First, GroupGridPlan Grid, FineGrid Fine, int[] Modifiers)
    {
        /// <summary>按区域合层的区域组：层集合与单元结果已定，下述细层预切、成段、归属各步都不做。</summary>
        public PlannedRegionGroup? Planned { get; init; }
    }

    public static SlicePlan Plan(PreparedScene scene, SliceSettings settings, GridPlan mh, int maxDegree, PipelineProgress? progress, CancellationToken cancellation)
    {
        // slicing_mode 三个取值照原版切；slice_closing_radius < 0：照原版使用（切片环节 ≤ 0 不闭合，XY 补偿的 1.5r 为负即开运算）。

        IReadOnlyList<PreparedPart> parts = scene.Parts;
        List<Pending> pending = Scan(scene, settings, mh);
        var ownership = MultiMaterial.OwnershipTable.Build(parts, p => p.Filament ?? settings.PartFilaments?.FilamentOf(p.ObjectIndex, p.PartIndex), settings.OverlapAreaCarving);

        // 适用实例：有倍数 > 1 的组、至少两个组，且有分属两组、包围盒相交的可打印零件对。只有这些实例做细层归属（2a）与粗层丢弃部分的收回（3a），其余实例输出逐字节不变。
        // ovItems 按（实例第一个组 r，细层 i）字典序编号，含第 0 层（只供锥体输入）。
        bool[] overlap = OverlapInstances(pending, parts, ownership);
        for (int r = 0; r < pending.Count; r++)
        {
            overlap[r] &= pending[r].Planned is null; // 按区域合层的实例不做 D13.7 归属与收回（D2：不让出）
        }
        var ovItems = new List<(int First, int Fine)>();
        for (int r = 0; r < pending.Count; r++)
        {
            if (pending[r].First == r && overlap[r])
            {
                for (int i = 0; i < pending[r].Fine.Count; i++)
                {
                    ovItems.Add((r, i));
                }
            }
        }

        // 第 2 步 细层预切：N_g > 1 的组在本物体每个细层（i ≥ 1）的层中切本组可打印零件与本实例负体积，F_g(i) = ⋃ 可打印 − ⋃ 负体积
        // （负体积减除之后、归属之前）。工作项按（物体，组 r，细层 i）字典序编号。
        var items = new List<(int Group, int Fine)>();
        for (int r = 0; r < pending.Count; r++)
        {
            if (pending[r].Grid.Multiple > 1)
            {
                for (int i = 1; i < pending[r].Fine.Count; i++)
                {
                    items.Add((r, i));
                }
            }
        }

        // 悬垂可打印化：有倍数 > 1 的组的实例在细层上、成段之前做锥体〔Lix：PrintObjectSlice.cpp apply_conical_overhang
        // 在 slice_volumes 内，早于 slice() 的 apply_extruder_layer_heights〕，需要本实例全部组全部细层的 F；上面没有的另切（coneItems）。
        var cones = new SortedDictionary<int, RegionParameters>(); // 实例第一个组的下标 → 锥体参数
        var coneItems = new List<(int Group, int Fine)>();
        for (int r = 0; r < pending.Count; r++)
        {
            Pending g = pending[r];
            if (g.First != r || settings.PlanConeOf is null || !pending.Exists(p => p.First == r && p.Grid.Multiple > 1))
            {
                continue;
            }

            if (SlicingStages.UsesCombos(settings, g.Object))
            {
                continue; // 组合物体按打印区域求锥体：在下面的细层组合剖分上做（ComboConeOnFine）
            }

            RegionParameters cp = settings.PlanConeOf(g.Object);
            if (!cp.ConicalOverhang || cp.ConicalAngleDeg == 90.0 || SlicingStages.UniformMergeMask(settings, g.Key, [], 1) is not null)
            {
                continue; // 90° 时整步不做；减料体表项时 Layer::merged 为空、锥体不改任何区域〔Lix Layer.cpp〕
            }

            cones[r] = cp;
            for (int q = r; q < pending.Count && pending[q].First == r; q++)
            {
                for (int i = 0; i < pending[q].Fine.Count; i++)
                {
                    if (pending[q].Grid.Multiple == 1 || i == 0)
                    {
                        coneItems.Add((q, i));
                    }
                }
            }
        }

        var preSlicers = new PlaneSlicer?[parts.Count];
        var preHeights = new List<long>?[parts.Count];
        foreach ((int r, int i) in items.Concat(coneItems).Concat(ovItems.SelectMany(o => InstanceOf(pending, o.First).Select(q => (q, o.Fine)))))
        {
            Pending g = pending[r];
            long z = g.ZBase + g.Fine.SliceHeight(i);
            foreach (int j in g.Members.Concat(g.Negative))
            {
                (preHeights[j] ??= []).Add(z);
            }
        }

        // 第 2a 步的组合物体另切修饰体：原版 slices_to_regions 逐项处理时修饰体项先切开父零件、再参与面积和。
        foreach ((int first, int i) in ovItems)
        {
            if (SlicingStages.UsesCombos(settings, pending[first].Object))
            {
                foreach (int q in InstanceOf(pending, first))
                {
                    long z = pending[q].ZBase + pending[q].Fine.SliceHeight(i);
                    foreach (int j in pending[q].Modifiers)
                    {
                        (preHeights[j] ??= []).Add(z);
                    }
                }
            }
        }

        for (int j = 0; j < parts.Count; j++)
        {
            if (preHeights[j] is { } h)
            {
                preSlicers[j] = new PlaneSlicer(parts[j].Mesh, h);
            }
        }

        PolygonSet FineRegion(int r, int i, CancellationToken ct)
        {
            Pending g = pending[r];
            long z = g.ZBase + g.Fine.SliceHeight(i);
            var list = new List<PartSection>();
            foreach (int j in Sorted(parts, g.Members.Concat(g.Negative)))
            {
                list.Add(SlicingStages.SectionOf(parts[j], preSlicers[j]!, z, settings, ct).Section);
            }

            return SlicingStages.OwnOf(settings.Boolean, list).Region;
        }

        PolygonSet[] sections = FinePreSlicer.Run(items.Count, (k, ct) => FineRegion(items[k].Group, items[k].Fine, ct), maxDegree, progress, cancellation);
        PolygonSet[] coneSections = FinePreSlicer.Run(coneItems.Count, (k, ct) => FineRegion(coneItems[k].Group, coneItems[k].Fine, ct), maxDegree, progress, cancellation);

        // 第 2a 步 细层归属：照原版先 slices_to_regions、再锥体与合层。适用实例每个细层切本实例全部组的零件，用 P4 ① 的同一函数（SameLayerAttribution）按每层面积归属，
        // 各组之并 A_g(f) 取代 F_g(f)。没有施加减除的细层不改。
        FineLayer[] fineLayers = FinePreSlicer.Run(ovItems.Count, (k, ct) => AttributeFine(pending, parts, preSlicers, settings, ownership, ovItems[k].First, ovItems[k].Fine, ct), maxDegree, progress, cancellation);
        ReplaceWithAttributed(pending, ovItems, fineLayers, items, sections, coneItems, coneSections);
        var fineCones = ConeOnFineLayers(pending, cones, items, sections, coneItems, coneSections, cancellation);

        // 有组合的物体（修饰体、逐零件配置）：原版在每个细层上分区域，锥体、XY 补偿都在细层区域上做〔Lix PrintObjectSlice.cpp〕。为此本实例全部组的零件、负体积与修饰体另在全部细层上切（FineSlicers，P4 细层补偿也用）；
        // 开了锥体时在这里按组合剖分做细层锥体，成段读锥体之后的组区域。
        var comboFirsts = new List<int>();
        for (int r = 0; r < pending.Count; r++)
        {
            if (pending[r].First == r && SlicingStages.UsesCombos(settings, pending[r].Object) && pending.Exists(p => p.First == r && p.Grid.Multiple > 1))
            {
                comboFirsts.Add(r);
            }
        }

        PlaneSlicer?[]? fineSlicers = comboFirsts.Count == 0 ? null : ComboFineSlicers(pending, parts, comboFirsts);
        var comboCones = new SortedDictionary<int, ConicalOverhang.ComboFineResult>();
        if (fineSlicers is not null && settings.PlanComboConeOf is not null)
        {
            bool anyEntry = settings.PlanConeEntrySwitches is { } all && all.Contains(true);
            foreach (int first in comboFirsts)
            {
                // 同 ConicalOverhang.Compute 的组合分支：角度、孔面积与层高按物体所在表项，90° 整步不做；开关按各区域表项。
                RegionParameters p0 = settings.PlanComboConeOf(pending[first].Object);
                if (!(p0.ConicalOverhang || anyEntry) || p0.ConicalAngleDeg == 90.0)
                {
                    continue;
                }

                IReadOnlyList<bool>? switches = settings.PlanConeEntrySwitches;
                Func<RegionConfigRef, bool> switchOf = switches is null ? _ => p0.ConicalOverhang : e => switches[e.Index];
                ConicalOverhang.ComboFineResult? fr = SlicingStages.ComboConeOnFine(settings, ownership, parts, fineSlicers, FineGroupsOf(pending, first), FineTopsOf(pending[first].Fine), p0, switchOf,
                    maxDegree, cancellation);
                if (fr is not null)
                {
                    comboCones[first] = fr;
                    ApplyComboConeToSections(pending, first, fr, items, sections, cancellation);
                }
            }
        }

        // 退回判定所需的相邻细层对称差：area(A Δ B) = area(A ∪ B) − area(A ∩ B)。
        // 单组实例照原版断段，不用对称差：只为多组实例的保守退回求。为保持 pairDiff 的下标，单组的对也占位、不计算。
        var pairIndex = new List<int>();
        for (int k = 0; k + 1 < items.Count; k++)
        {
            if (items[k].Group == items[k + 1].Group)
            {
                pairIndex.Add(k);
            }
        }

        bool[] singleGroup = new bool[pending.Count];
        for (int r = 0; r < pending.Count; r++)
        {
            int first = pending[r].First;
            singleGroup[r] = pending.Count(p => p.First == first) == 1;
        }

        Int128[] pairDiff = FinePreSlicer.Run(pairIndex.Count, (q, _) => singleGroup[items[pairIndex[q]].Group] ? Int128.Zero : SymmetricDifferenceArea2(settings.Boolean, sections[pairIndex[q]], sections[pairIndex[q] + 1]), maxDegree, progress, cancellation);

        var sets = new LayerSet[pending.Count];
        var existence = new List<(RegionGroupKey Key, bool[] NonEmpty)>(pending.Count); // 成段身份的几何证据（MT-P11）
        int cursor = 0, pairCursor = 0;
        for (int r = 0; r < pending.Count; r++)
        {
            Pending g = pending[r];
            int count = g.Fine.Count;
            if (g.Fine.IsCustom && g.Planned is null && g.Grid.Multiple != 1)
            {
                // C 类物体各组倍数都是 1（P2 只放行 !MayCombine 的物体）；违反是实现缺陷。
                throw new InvalidOperationException("internal error: a region group of a custom-layered object combines layers under per-head layer heights (D-MHV-001)");
            }

            long[] tops;
            if (g.Planned is { } planned)
            {
                existence.Add((g.Key, []));
                tops = planned.Tops; // 段顶
            }
            else if (g.Grid.Multiple == 1)
            {
                existence.Add((g.Key, []));
                tops = new long[count];
                for (int i = 0; i < count; i++)
                {
                    tops[i] = g.Fine.Top(i);
                }
            }
            else if (count == 0)
            {
                existence.Add((g.Key, []));
                tops = []; // 物体高不到首层一半（含沉入后床面以上很薄）：没有细层，同单头按无层处理
            }
            else
            {
                var nonEmpty = new bool[count];
                var area = new Int128[count];
                var diff = new Int128[Math.Max(0, count - 1)];
                nonEmpty[0] = true;
                for (int i = 1; i < count; i++)
                {
                    PolygonSet f = sections[cursor + i - 1];
                    nonEmpty[i] = f.Count > 0;
                    area[i] = f.Area2();
                }

                for (int i = 1; i + 1 < count; i++)
                {
                    diff[i] = pairDiff[pairCursor + i - 1];
                }

                cursor += count - 1;
                pairCursor += Math.Max(0, count - 2);
                existence.Add((g.Key, nonEmpty));
                // 同一实例只有本组时照原版断段；多组实例保留保守退回（色带保护未照搬）。
                Func<int, int, int>? lixRun = null;
                if (singleGroup[r])
                {
                    int baseIndex = cursor - (count - 1);
                    long bead = Math.Max(1, g.Grid.OuterWallWidthNm / 2);
                    lixRun = (s, length) => LixRunLength(sections, baseIndex, s, length, bead, settings);
                }

                SegmentPlan plan = SegmentPlanner.Plan(g.Grid.Multiple, g.Fine.GridNm, g.Grid.MaxMinLayerNm, nonEmpty, area, diff, lixRun);
                tops = plan.Tops(g.Fine);
            }

            g.Fine.AssertOnGrid(tops);
            sets[r] = LayerSet.FromTops(new RegionGroupId(r), tops, g.Fine.LiftNm); // 有筏时第 0 层底 = 抬升
        }

        long[][][] subHeights = SubHeights(pending, sets);
        (PolygonSet?[]? Masks, long[]? Heights)[] masks = CommonMasks(pending, sets, items, sections, settings.Boolean, maxDegree, progress, cancellation);

        // 第 3a 步 粗层丢弃部分的收回：再按同一函数归属一次，跨 f 的多细层粗层单元以"零件截面 ∩ 公共形状 M_u"参与且不被减，
        // 结果 Π 存到只跨一个细层的单元上（P4 ①、② 与 P5a 都只读它）。
        var attributed = FinePreSlicer.Run(ovItems.Count, (k, ct) => ovItems[k].Fine == 0 ? null : Reclaim(pending, sets, masks, ownership, ovItems[k].First, ovItems[k].Fine, fineLayers[k], ct), maxDegree, progress, cancellation);
        var fineParts = new IReadOnlyList<(PartIndex Part, MultiMaterial.TrackedRegion Section)>?[pending.Count][];
        for (int k = 0; k < ovItems.Count; k++)
        {
            if (attributed[k] is not { } byGroup)
            {
                continue;
            }

            foreach ((int q, int layer, IReadOnlyList<(PartIndex Part, MultiMaterial.TrackedRegion Section)> list) in byGroup)
            {
                (fineParts[q] ??= new IReadOnlyList<(PartIndex Part, MultiMaterial.TrackedRegion Section)>?[sets[q].Count])[layer] = list;
            }
        }

        // 槽位与切片器（与 M4 相同的写法）。
        var groups = new List<GroupPlan>(pending.Count);
        var heights = new List<long>?[parts.Count];
        for (int r = 0; r < pending.Count; r++)
        {
            Pending g = pending[r];
            var plan = new GroupPlan(r, g.Key, g.Tool, g.ZBase, g.ZTop, sets[r], g.Members, g.Negative, g.First, subHeights[r])
            {
                CommonMasks = masks[r].Masks,
                MaskHeights = masks[r].Heights,
                Modifiers = g.Modifiers,
                LayerMultiple = g.Grid.Multiple,
                FineSections = FineSectionsOf(pending, r, items, sections),
                FineAttributedParts = fineParts[r],
                Planned = g.Planned,
                LiftNm = g.Fine.LiftNm,
            };
            groups.Add(plan);
            if (g.Planned is not null)
            {
                continue; // 单元结果已在细层影子规划上求出，不再切片
            }

            for (int i = 0; i < plan.Layers.Count; i++)
            {
                IEnumerable<long> hs = subHeights[r][i].Prepend(plan.Layers[i].SliceZNm);
                if (plan.MaskOf(i) is not null)
                {
                    hs = hs.Append(plan.MaskHeights![i]);
                }

                foreach (long h in hs)
                {
                    foreach (int j in g.Members.Concat(g.Negative))
                    {
                        (heights[j] ??= []).Add(g.ZBase + h);
                    }
                }

                // 修饰体：多头独立层高时每个组在自己的层切片高度上切，各组 P4 只读自己的修饰体截面（不读层区间不同的同伴）。
                foreach (int j in g.Modifiers)
                {
                    (heights[j] ??= []).Add(g.ZBase + plan.Layers[i].SliceZNm);
                }
            }
        }

        var keys = new RegionGroupKey[groups.Count];
        for (int r = 0; r < groups.Count; r++)
        {
            keys[r] = groups[r].Key;
        }

        var layerPlan = new LayerPlan(keys, sets);
        var slicers = new PlaneSlicer?[parts.Count];
        var uncutByPart = new List<UncutComponent>?[parts.Count];
        var unsectioned = new List<UnsectionedComponent>();
        for (int j = 0; j < parts.Count; j++)
        {
            if (heights[j] is not { } h)
            {
                continue;
            }

            slicers[j] = new PlaneSlicer(parts[j].Mesh, h);
            if (parts[j].Kind == ScenePartKind.Modifier)
            {
                continue; // 修饰体不打印：未截到的分量不报（同 SlicingStages.PlanCore）
            }

            foreach (int c in slicers[j]!.UnsectionedComponents())
            {
                ComponentInfo info = parts[j].Mesh.Components[c];
                unsectioned.Add(new UnsectionedComponent(parts[j].ObjectIndex, parts[j].InstanceIndex, parts[j].PartIndex, c, info.ZMin, info.ZMax));
                (uncutByPart[j] ??= []).Add(new UncutComponent(parts[j].PartIndex, c, info.ZMin, info.ZMax));
            }
        }

        if (settings.RegionRuns is { } runs)
        {
            // 按区域合层的实例：未截到分量的报告取自细层影子规划（同 M4 的写法），并入后按（物体，实例，零件，分量）排序（同零件下标循环的次序）。
            for (int j = 0; j < parts.Count; j++)
            {
                if (runs.Objects.Contains(parts[j].ObjectIndex.Value) && runs.Shadow.UncutByPart[j] is { } uc)
                {
                    uncutByPart[j] = uc;
                }
            }

            unsectioned.AddRange(runs.Shadow.Unsectioned);
            StableSort.Sort(unsectioned, Comparer<UnsectionedComponent>.Create(static (a, b) =>
            {
                int c = a.ObjectIndex.CompareTo(b.ObjectIndex);
                c = c != 0 ? c : a.InstanceIndex.CompareTo(b.InstanceIndex);
                c = c != 0 ? c : a.PartIndex.CompareTo(b.PartIndex);
                return c != 0 ? c : a.Component.CompareTo(b.Component);
            }));
        }

        PlanIdentity? segment = settings.MultiHeadIdentity is PlanIdentity grid ? SegmentPlanIdentity.Compute(grid, existence, CustomFine(pending)) : null;
        return new SlicePlan(scene, settings, groups, layerPlan, slicers, uncutByPart, unsectioned)
        {
            SegmentIdentity = segment,
            Ownership = ownership,
            OverlapInstances = OverlapSet(pending, overlap),
            HeaderOnlyTopsNm = HeaderOnlyTops(pending, sets),
            FineTopsByInstance = FineTops(pending),
            PlannedCones = fineCones.Count == 0 ? null : PlannedCones(pending, sets, layerPlan, fineCones, parts),
            FineSlicers = fineSlicers,
            FineComboCones = comboCones.Count == 0 ? null : FineComboCones(pending, comboCones),
            FineComboConeDeltas = comboCones.Count == 0 || overlap.All(o => !o) ? null : FineComboConeDeltas(pending, comboCones),
            PlannedComboCones = comboCones.Count == 0 ? null : PlannedComboCones(pending, sets, layerPlan, comboCones),
        };
    }

    /// <summary>有组合的实例（第一个组的下标 <paramref name="firsts"/>）全部组的零件、负体积与修饰体在全部细层切片高度上的切片器。</summary>
    private static PlaneSlicer?[] ComboFineSlicers(List<Pending> pending, IReadOnlyList<PreparedPart> parts, List<int> firsts)
    {
        var heights = new List<long>?[parts.Count];
        foreach (int first in firsts)
        {
            for (int q = first; q < pending.Count && pending[q].First == first; q++)
            {
                Pending g = pending[q];
                for (int f = 0; f < g.Fine.Count; f++)
                {
                    long z = g.ZBase + g.Fine.SliceHeight(f);
                    foreach (int j in g.Members.Concat(g.Negative).Concat(g.Modifiers))
                    {
                        (heights[j] ??= []).Add(z);
                    }
                }
            }
        }

        var slicers = new PlaneSlicer?[parts.Count];
        for (int j = 0; j < parts.Count; j++)
        {
            if (heights[j] is { } h)
            {
                slicers[j] = new PlaneSlicer(parts[j].Mesh, h);
            }
        }

        return slicers;
    }

    private static FineGroup[] FineGroupsOf(List<Pending> pending, int first)
    {
        var list = new List<FineGroup>();
        for (int q = first; q < pending.Count && pending[q].First == first; q++)
        {
            list.Add(new FineGroup(pending[q].Key, pending[q].ZBase, pending[q].Fine.LiftNm, pending[q].Members, pending[q].Negative, pending[q].Modifiers));
        }

        return [.. list];
    }

    private static long[] FineTopsOf(FineGrid fine)
    {
        var tops = new long[fine.Count];
        for (int i = 0; i < tops.Length; i++)
        {
            tops[i] = fine.Top(i);
        }

        return tops;
    }

    /// <summary>
    /// 组合物体的细层锥体改动并入倍数 &gt; 1 的组的细层区域 F_g(f)（成段、公共形状按锥体之后的区域，同 <see cref="ConeOnFineLayers"/>）：
    /// F ← (F − (本组耗材各区域扣减之并 − 锥体之后本组耗材各区域之并)) ∪ 本组耗材各区域增量之并。
    /// </summary>
    private static void ApplyComboConeToSections(List<Pending> pending, int first, ConicalOverhang.ComboFineResult fr, List<(int Group, int Fine)> items, PolygonSet[] sections,
        CancellationToken ct)
    {
        var geo = new Infill.InfillGeometry(null, ct);
        for (int k = 0; k < items.Count; k++)
        {
            (int q, int f) = items[k];
            if (pending[q].First != first)
            {
                continue;
            }

            FilamentId fil = pending[q].Key.Filament;
            var adds = new List<PolygonSet>();
            var rems = new List<PolygonSet>();
            var curs = new List<PolygonSet>();
            for (int r = 0; r < fr.Keys.Length; r++)
            {
                if (fr.Combos[r].Filament != fil)
                {
                    continue;
                }

                adds.Add(fr.Add[r][f]);
                rems.Add(fr.Remove[r][f]);
                curs.Add(fr.Cur[r][f]);
            }

            PolygonSet add = geo.Union(adds);
            PolygonSet rem = geo.Diff(geo.Union(rems), geo.Union(curs));
            if (add.Count > 0 || rem.Count > 0)
            {
                sections[k] = geo.Union([geo.Diff(sections[k], rem), add]);
            }
        }
    }

    /// <summary>组合物体细层锥体中各细层改写过的区域（锥体之后的截面），供 P4 细层剖分换入；运算计数同 <see cref="ConicalOverhang"/> 的组合路径。</summary>
    private static Dictionary<(int Obj, int Inst), Dictionary<Interlocking.ComboKey, Interlocking.ComboBeam>?[]> FineComboCones(List<Pending> pending,
        SortedDictionary<int, ConicalOverhang.ComboFineResult> comboCones)
    {
        var result = new Dictionary<(int Obj, int Inst), Dictionary<Interlocking.ComboKey, Interlocking.ComboBeam>?[]>();
        foreach (KeyValuePair<int, ConicalOverhang.ComboFineResult> c in comboCones)
        {
            ConicalOverhang.ComboFineResult fr = c.Value;
            int n = pending[c.Key].Fine.Count;
            var byFine = new Dictionary<Interlocking.ComboKey, Interlocking.ComboBeam>?[n];
            for (int f = 0; f < n; f++)
            {
                for (int r = 0; r < fr.Keys.Length; r++)
                {
                    if (fr.Add[r][f].Count == 0 && fr.Remove[r][f].Count == 0)
                    {
                        continue;
                    }

                    int k = Math.Max(fr.Ops[r][f], f + 1 < n ? fr.Ops[r][f + 1] : 0) + ConicalOverhang.ConeOpDepth;
                    (byFine[f] ??= [])[fr.Keys[r]] = new Interlocking.ComboBeam(fr.Combos[r], fr.Cur[r][f], fr.Parts[r][f] ?? [], k);
                }
            }

            result[(pending[c.Key].Key.ObjectIndex.Value, pending[c.Key].Key.Instance.Value)] = byFine;
        }

        return result;
    }

    /// <summary>同 <see cref="FineComboCones"/>，按细层给出各区域的增量与扣减（收回过的细层上 P4 细层补偿按它施加锥体）。</summary>
    private static Dictionary<(int Obj, int Inst), Dictionary<Interlocking.ComboKey, ConicalOverhang.ComboDelta>?[]> FineComboConeDeltas(List<Pending> pending,
        SortedDictionary<int, ConicalOverhang.ComboFineResult> comboCones)
    {
        var result = new Dictionary<(int Obj, int Inst), Dictionary<Interlocking.ComboKey, ConicalOverhang.ComboDelta>?[]>();
        foreach (KeyValuePair<int, ConicalOverhang.ComboFineResult> c in comboCones)
        {
            ConicalOverhang.ComboFineResult fr = c.Value;
            int n = pending[c.Key].Fine.Count;
            var byFine = new Dictionary<Interlocking.ComboKey, ConicalOverhang.ComboDelta>?[n];
            for (int f = 0; f < n; f++)
            {
                for (int r = 0; r < fr.Keys.Length; r++)
                {
                    if (fr.Add[r][f].Count == 0 && fr.Remove[r][f].Count == 0)
                    {
                        continue;
                    }

                    int k = Math.Max(fr.Ops[r][f], f + 1 < n ? fr.Ops[r][f + 1] : 0) + ConicalOverhang.ConeOpDepth;
                    (byFine[f] ??= [])[fr.Keys[r]] = new ConicalOverhang.ComboDelta(fr.Combos[r], fr.Add[r][f], fr.Remove[r][f], fr.Parts[r][f] ?? [], k);
                }
            }

            result[(pending[c.Key].Key.ObjectIndex.Value, pending[c.Key].Key.Instance.Value)] = byFine;
        }

        return result;
    }

    /// <summary>组合物体细层锥体换算到 P4 槽位（同 <see cref="PlannedCones"/>）：只跨一个细层时取该细层的增量与扣减，跨细层 a..b 时目标 T = 各细层锥体之后截面之交、起点 B = 各细层起点之交，
    /// 增量 T − B、扣减 B − T〔Lix apply_extruder_layer_heights〕。存在同区间编号最小的槽位上（P4 组合路径按它查）。</summary>
    private static Dictionary<(int Obj, int Inst), Dictionary<int, Dictionary<Interlocking.ComboKey, ConicalOverhang.ComboDelta>>> PlannedComboCones(List<Pending> pending, LayerSet[] sets,
        LayerPlan layerPlan, SortedDictionary<int, ConicalOverhang.ComboFineResult> comboCones)
    {
        var result = new Dictionary<(int Obj, int Inst), Dictionary<int, Dictionary<Interlocking.ComboKey, ConicalOverhang.ComboDelta>>>();
        var geo = new Infill.InfillGeometry(null, default);
        foreach (KeyValuePair<int, ConicalOverhang.ComboFineResult> c in comboCones)
        {
            int first = c.Key;
            ConicalOverhang.ComboFineResult fr = c.Value;
            FineGrid fine = pending[first].Fine;

            // （层底，层顶）→ 同区间的组与其最小槽位
            var intervals = new SortedDictionary<(long Bottom, long Top), (int Slot, List<FilamentId> Filaments)>();
            for (int q = first; q < pending.Count && pending[q].First == first; q++)
            {
                for (int k = 0; k < sets[q].Count; k++)
                {
                    LayerSpec layer = sets[q][k];
                    int slot = layerPlan.Slot(new RegionGroupId(q), k);
                    if (intervals.TryGetValue((layer.BottomNm, layer.TopNm), out (int Slot, List<FilamentId> Filaments) e))
                    {
                        e.Filaments.Add(pending[q].Key.Filament);
                        intervals[(layer.BottomNm, layer.TopNm)] = (Math.Min(e.Slot, slot), e.Filaments);
                    }
                    else
                    {
                        intervals[(layer.BottomNm, layer.TopNm)] = (slot, [pending[q].Key.Filament]);
                    }
                }
            }

            var bySlot = new Dictionary<int, Dictionary<Interlocking.ComboKey, ConicalOverhang.ComboDelta>>();
            foreach (KeyValuePair<(long Bottom, long Top), (int Slot, List<FilamentId> Filaments)> iv in intervals)
            {
                int a = 0;
                while (a < fine.Count && fine.Top(a) <= iv.Key.Bottom)
                {
                    a++;
                }

                int b = a;
                while (b + 1 < fine.Count && fine.Top(b + 1) <= iv.Key.Top)
                {
                    b++;
                }

                Dictionary<Interlocking.ComboKey, ConicalOverhang.ComboDelta>? deltas = null;
                for (int r = 0; r < fr.Keys.Length; r++)
                {
                    if (!iv.Value.Filaments.Contains(fr.Combos[r].Filament))
                    {
                        continue;
                    }

                    PolygonSet add, rem;
                    PartIndex[]? partsOf = null;
                    int ops = 0;
                    if (a == b)
                    {
                        add = fr.Add[r][a];
                        rem = fr.Remove[r][a];
                        partsOf = fr.Parts[r][a];
                        ops = Math.Max(fr.Ops[r][a], a + 1 < fine.Count ? fr.Ops[r][a + 1] : 0);
                    }
                    else
                    {
                        PolygonSet? target = null, start = null;
                        for (int f = a; f <= b; f++)
                        {
                            if (fr.Base[r][f].Count == 0 && fr.Cur[r][f].Count == 0)
                            {
                                continue; // 该区域不在此细层
                            }

                            target = target is null ? fr.Cur[r][f] : geo.Inter(target, fr.Cur[r][f]);
                            start = start is null ? fr.Base[r][f] : geo.Inter(start, fr.Base[r][f]);
                            partsOf ??= fr.Parts[r][f];
                            ops = Math.Max(ops, Math.Max(fr.Ops[r][f], f + 1 < fine.Count ? fr.Ops[r][f + 1] : 0));
                        }

                        if (target is null || start is null)
                        {
                            continue;
                        }

                        add = geo.Diff(target, start);
                        rem = geo.Diff(start, target);
                    }

                    if (add.Count > 0 || rem.Count > 0)
                    {
                        (deltas ??= [])[fr.Keys[r]] = new ConicalOverhang.ComboDelta(fr.Combos[r], add, rem, partsOf ?? [], ops + ConicalOverhang.ConeOpDepth);
                    }
                }

                if (deltas is not null)
                {
                    bySlot[iv.Value.Slot] = deltas;
                }
            }

            result[(pending[first].Key.ObjectIndex.Value, pending[first].Key.Instance.Value)] = bySlot;
        }

        return result;
    }

    /// <summary>一个适用实例在一个细层上的归属输入与结果：按组的零件截面表（可打印 − 序号在后的负体积）、归属后的各零件截面（同序）。</summary>
    private sealed record FineLayer(List<(int Group, PartIndex Part, MultiMaterial.TrackedRegion Section)> Parts, MultiMaterial.TrackedRegion[] Attributed, bool Applied, Func<PartIndex, int>? RegionOf,
        MultiMaterial.SameLayerAttribution.LayerVolumes Volumes);

    private static IEnumerable<int> InstanceOf(List<Pending> pending, int first)
    {
        for (int q = first; q < pending.Count && pending[q].First == first; q++)
        {
            yield return q;
        }
    }

    /// <summary>适用实例（按组下标标在实例的每个组上）。</summary>
    private static bool[] OverlapInstances(List<Pending> pending, IReadOnlyList<PreparedPart> parts, MultiMaterial.OwnershipTable ownership)
    {
        var result = new bool[pending.Count];
        for (int r = 0; r < pending.Count; r++)
        {
            if (pending[r].First != r)
            {
                result[r] = result[pending[r].First];
                continue;
            }

            int[] groups = [.. InstanceOf(pending, r)];
            if (groups.Length < 2 || !groups.Any(q => pending[q].Grid.Multiple > 1))
            {
                continue;
            }

            bool any = false;
            for (int a = 0; a < groups.Length && !any; a++)
            {
                for (int b = a + 1; b < groups.Length && !any; b++)
                {
                    foreach (int x in pending[groups[a]].Members)
                    {
                        if (pending[groups[b]].Members.Any(y => ownership.BoxesIntersect(pending[r].Key.ObjectIndex, pending[r].Key.Instance, parts[x].PartIndex, parts[y].PartIndex)))
                        {
                            any = true;
                            break;
                        }
                    }
                }
            }

            result[r] = any;
        }

        return result;
    }

    private static HashSet<(int Obj, int Inst)>? OverlapSet(List<Pending> pending, bool[] overlap)
    {
        HashSet<(int Obj, int Inst)>? set = null;
        for (int r = 0; r < pending.Count; r++)
        {
            if (overlap[r])
            {
                (set ??= []).Add((pending[r].Key.ObjectIndex.Value, pending[r].Key.Instance.Value));
            }
        }

        return set;
    }

    /// <summary>第 2a 步一个工作项：在细层 <paramref name="fine"/> 的层中切本实例全部组的零件（含 N = 1 的组），按零件序归属〔Lix PrintObjectSlice.cpp〕。</summary>
    private static FineLayer AttributeFine(List<Pending> pending, IReadOnlyList<PreparedPart> parts, PlaneSlicer?[] preSlicers, SliceSettings settings, MultiMaterial.OwnershipTable ownership,
        int first, int fine, CancellationToken ct)
    {
        var list = new List<(int Group, PartIndex Part, MultiMaterial.TrackedRegion Section)>();
        bool usesCombos = SlicingStages.UsesCombos(settings, pending[first].Object) && settings.Combos is not null;
        var volumes = new MultiMaterial.SameLayerAttribution.LayerVolumes
        {
            Entries = usesCombos ? settings.Combos!.VolumeRegions(pending[first].Key.ObjectIndex, pending[first].Fine.SliceHeight(fine)) : null,
        };
        foreach (int q in InstanceOf(pending, first))
        {
            Pending g = pending[q];
            long z = g.ZBase + g.Fine.SliceHeight(fine);
            var sections = new List<PartSection>();
            foreach (int j in Sorted(parts, g.Members.Concat(g.Negative)))
            {
                sections.Add(SlicingStages.SectionOf(parts[j], preSlicers[j]!, z, settings, ct).Section);
            }

            foreach ((PartIndex part, MultiMaterial.TrackedRegion section) in MultiMaterial.CrossGroupYield.PartSections(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(sections)))
            {
                list.Add((q, part, section));
            }

            volumes.Add(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(sections));
            if (usesCombos)
            {
                var mods = new List<PartSection>();
                foreach (int j in Sorted(parts, g.Modifiers))
                {
                    mods.Add(SlicingStages.SectionOf(parts[j], preSlicers[j]!, z, settings, ct).Section);
                }

                volumes.Add(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(mods));
            }
        }

        StableSort.Sort(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(list), Comparer<(int Group, PartIndex Part, MultiMaterial.TrackedRegion Section)>.Create((x, y) => x.Part.CompareTo(y.Part)));

        // 组合物体：区域号按零件自身的区域配置，与 P4 组合剖分（SplitCombos）同一函数、同一切片高度（细层层中，相对 z_b）。
        Func<PartIndex, int>? regionOf = usesCombos
            ? MultiMaterial.SameLayerAttribution.ComboRegionIds(settings.Combos!, ownership, pending[first].Key.ObjectIndex, pending[first].Key.Instance, pending[first].Fine.SliceHeight(fine), list.Select(x => x.Part))
            : null;
        (MultiMaterial.TrackedRegion[] attributed, bool applied) = MultiMaterial.SameLayerAttribution.Apply(list, ownership, pending[first].Key.ObjectIndex, pending[first].Key.Instance, GeoRegionBoolean.Options, null, regionOf, volumes);
        return new FineLayer(list, attributed, applied, regionOf, volumes);
    }

    /// <summary>组 <paramref name="q"/> 在细层表项中的归属后截面之并 A_q(f)。</summary>
    private static PolygonSet AttributedUnion(FineLayer layer, int q)
    {
        var mine = new List<MultiMaterial.TrackedRegion>();
        for (int k = 0; k < layer.Parts.Count; k++)
        {
            if (layer.Parts[k].Group == q && layer.Attributed[k].Region.Count > 0)
            {
                mine.Add(layer.Attributed[k]);
            }
        }

        return mine.Count == 0 ? PolygonSet.Empty : mine.Count == 1 ? mine[0].Region : MultiMaterial.TrackedRegion.Union([.. mine], GeoRegionBoolean.Options).Region;
    }

    /// <summary>施加过减除的细层：倍数 &gt; 1 的组的 F 与锥体输入换成 A（第 2a 步）。</summary>
    private static void ReplaceWithAttributed(List<Pending> pending, List<(int First, int Fine)> ovItems, FineLayer[] fineLayers, List<(int Group, int Fine)> items, PolygonSet[] sections,
        List<(int Group, int Fine)> coneItems, PolygonSet[] coneSections)
    {
        if (ovItems.Count == 0)
        {
            return;
        }

        var index = new Dictionary<(int, int), int>();
        for (int k = 0; k < items.Count; k++)
        {
            index[items[k]] = k;
        }

        var coneIndex = new Dictionary<(int, int), int>();
        for (int k = 0; k < coneItems.Count; k++)
        {
            coneIndex[coneItems[k]] = k;
        }

        for (int k = 0; k < ovItems.Count; k++)
        {
            if (!fineLayers[k].Applied)
            {
                continue;
            }

            foreach (int q in InstanceOf(pending, ovItems[k].First))
            {
                if (index.TryGetValue((q, ovItems[k].Fine), out int at))
                {
                    sections[at] = AttributedUnion(fineLayers[k], q);
                }
                else if (coneIndex.TryGetValue((q, ovItems[k].Fine), out int ct))
                {
                    coneSections[ct] = AttributedUnion(fineLayers[k], q);
                }
            }
        }
    }

    /// <summary>第 3a 步一个工作项（细层 <paramref name="fine"/> ≥ 1）：各组在 f 上的层若跨 ≥ 2 个细层，其零件以"截面 ∩ 公共形状 M"参与且定形（不被减，与它内部相交者总减去它）；
    /// 只跨 f 的层的零件以原截面参与。归属之后，只跨一个细层的单元取本组零件的结果 Π；没有施加任何减除时返回 null。</summary>
    private static List<(int Group, int Layer, IReadOnlyList<(PartIndex Part, MultiMaterial.TrackedRegion Section)> Parts)>? Reclaim(List<Pending> pending, LayerSet[] sets,
        (PolygonSet?[]? Masks, long[]? Heights)[] masks, MultiMaterial.OwnershipTable ownership, int first, int fine, FineLayer raw, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        long bottom = pending[first].Fine.Bottom(fine), top = pending[first].Fine.Top(fine);
        var layerOf = new Dictionary<int, (int Layer, PolygonSet? Mask)>();
        foreach (int q in InstanceOf(pending, first))
        {
            int k = LayerCovering(sets[q], top);
            if (k < 0 || sets[q][k].BottomNm > bottom)
            {
                throw new InvalidOperationException("internal error: region group " + q.ToString(CultureInfo.InvariantCulture) + " has no layer covering fine layer " + fine.ToString(CultureInfo.InvariantCulture) + " (ADR-040 D13.7)");
            }

            bool single = sets[q][k].BottomNm == bottom && sets[q][k].TopNm == top;
            layerOf[q] = (k, single ? null : masks[q].Masks?[k] ?? PolygonSet.Empty);
        }

        var list = new List<(int Group, PartIndex Part, MultiMaterial.TrackedRegion Section)>(raw.Parts.Count);
        var fixedParts = new bool[raw.Parts.Count];
        bool anyFixed = false;
        for (int k = 0; k < raw.Parts.Count; k++)
        {
            (int q, PartIndex part, MultiMaterial.TrackedRegion section) = raw.Parts[k];
            if (layerOf[q].Mask is { } mask)
            {
                fixedParts[k] = true;
                anyFixed = true;
                section = mask.Count == 0 ? new MultiMaterial.TrackedRegion(PolygonSet.Empty, section.OpCount + 1, section.Lineage | MultiMaterial.RegionLineage.Boolean)
                    : MultiMaterial.TrackedRegion.Intersect(section, MultiMaterial.TrackedRegion.FromP3(mask, 0), GeoRegionBoolean.Options);
            }

            list.Add((q, part, section));
        }

        if (!anyFixed)
        {
            // 本细层各组都只跨 f：Π 即第 2a 步的结果。
            return raw.Applied ? Collect(pending, layerOf, raw.Parts, raw.Attributed, first) : null;
        }

        (MultiMaterial.TrackedRegion[] result, bool applied) = MultiMaterial.SameLayerAttribution.Apply(list, ownership, pending[first].Key.ObjectIndex, pending[first].Key.Instance, GeoRegionBoolean.Options, fixedParts, raw.RegionOf, raw.Volumes);

        // 第 2a 步在本细层施加过减除时，即使公共形状已把重叠全部去掉也存 Π：它标记本细层已收回，细层补偿据此对跨多细层的粗组取 F ∩ M，
        // 否则粗组的 F（可能含被求交丢弃的重叠带）按组序会把细组的这部分再减掉。此时 Π 即各组未被减的零件截面。
        return applied || raw.Applied ? Collect(pending, layerOf, list, result, first) : null;
    }

    private static List<(int Group, int Layer, IReadOnlyList<(PartIndex Part, MultiMaterial.TrackedRegion Section)> Parts)> Collect(List<Pending> pending, Dictionary<int, (int Layer, PolygonSet? Mask)> layerOf,
        List<(int Group, PartIndex Part, MultiMaterial.TrackedRegion Section)> parts, MultiMaterial.TrackedRegion[] sections, int first)
    {
        var result = new List<(int Group, int Layer, IReadOnlyList<(PartIndex Part, MultiMaterial.TrackedRegion Section)> Parts)>();
        foreach (int q in InstanceOf(pending, first))
        {
            if (layerOf[q].Mask is not null)
            {
                continue; // 多细层粗层单元打印公共形状本身，不取 Π
            }

            var mine = new List<(PartIndex Part, MultiMaterial.TrackedRegion Section)>();
            for (int k = 0; k < parts.Count; k++)
            {
                if (parts[k].Group == q && sections[k].Region.Count > 0)
                {
                    mine.Add((parts[k].Part, sections[k]));
                }
            }

            result.Add((q, layerOf[q].Layer, mine));
        }

        return result;
    }

    /// <summary>层集合中层顶 ≥ <paramref name="top"/> 的第一层；没有时为 −1。</summary>
    private static int LayerCovering(LayerSet set, long top)
    {
        int lo = 0, hi = set.Count - 1, found = -1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >>> 1;
            if (set[mid].TopNm >= top)
            {
                found = mid;
                hi = mid - 1;
            }
            else
            {
                lo = mid + 1;
            }
        }

        return found;
    }

    /// <summary>倍数 &gt; 1 的组各细层的 F（锥体之后，若有），下标为细层号，第 0 层为空（不合层，取 P3 槽位）；其余组为 null。</summary>
    private static PolygonSet[]? FineSectionsOf(List<Pending> pending, int r, List<(int Group, int Fine)> items, PolygonSet[] sections)
    {
        if (pending[r].Grid.Multiple <= 1)
        {
            return null;
        }

        var result = new PolygonSet[pending[r].Fine.Count];
        result[0] = PolygonSet.Empty;
        for (int k = 0; k < items.Count; k++)
        {
            if (items[k].Group == r)
            {
                result[items[k].Fine] = sections[k];
            }
        }

        return result;
    }

    /// <summary>细层锥体：对每个开了锥体的实例，取全部组全部细层的 F，按 <see cref="ConicalOverhang.PropagateFine"/> 自顶向下传递；
    /// 倍数 &gt; 1 的组的细层区域就地换成 (F − 扣减) ∪ 增量，此后成段、公共形状都按它求。返回各实例（第一个组的下标）的细层结果。</summary>
    private static Dictionary<int, ConicalOverhang.FineResult> ConeOnFineLayers(List<Pending> pending, SortedDictionary<int, RegionParameters> cones, List<(int Group, int Fine)> items,
        PolygonSet[] sections, List<(int Group, int Fine)> coneItems, PolygonSet[] coneSections, CancellationToken ct)
    {
        var result = new Dictionary<int, ConicalOverhang.FineResult>();
        if (cones.Count == 0)
        {
            return result;
        }

        var index = new Dictionary<(int, int), int>();
        for (int k = 0; k < items.Count; k++)
        {
            index[items[k]] = k;
        }

        var coneIndex = new Dictionary<(int, int), int>();
        for (int k = 0; k < coneItems.Count; k++)
        {
            coneIndex[coneItems[k]] = k;
        }

        var geo = new Infill.InfillGeometry(null, ct);
        foreach (KeyValuePair<int, RegionParameters> c in cones)
        {
            int first = c.Key;
            var rs = new List<int>();
            for (int q = first; q < pending.Count && pending[q].First == first; q++)
            {
                rs.Add(q);
            }

            int n = pending[first].Fine.Count;
            var own = new PolygonSet[rs.Count][];
            var on = new bool[rs.Count];
            for (int gi = 0; gi < rs.Count; gi++)
            {
                own[gi] = new PolygonSet[n];
                on[gi] = true; // 无组合的物体各组同一物体配置（原版按区域开关）
                for (int f = 0; f < n; f++)
                {
                    own[gi][f] = index.TryGetValue((rs[gi], f), out int k) ? sections[k] : coneSections[coneIndex[(rs[gi], f)]];
                }
            }

            ConicalOverhang.FineResult fr = ConicalOverhang.PropagateFine(c.Value, own, on, ct);
            for (int gi = 0; gi < rs.Count; gi++)
            {
                for (int f = 1; f < n; f++)
                {
                    if (index.TryGetValue((rs[gi], f), out int k) && (fr.Add[gi][f].Count > 0 || fr.Remove[gi][f].Count > 0))
                    {
                        sections[k] = geo.Union([geo.Diff(sections[k], fr.Remove[gi][f]), fr.Add[gi][f]]);
                    }
                }
            }

            result[first] = fr;
        }

        return result;
    }

    /// <summary>细层锥体换算到 P4 槽位：只跨一个细层的层取该细层的增量与扣减；合层（跨细层 a..b）的目标 T = ∩ Cur（锥体之后各细层区域之交），起点 B = ∩ Base，
    /// 增量 T − B、扣减 B − T〔Lix apply_extruder_layer_heights〕。借用的贡献零件取本组的可打印零件（本组本层没有截面时用）。</summary>
    private static Dictionary<(int Obj, int Inst), Dictionary<int, ConicalOverhang.Delta>> PlannedCones(List<Pending> pending, LayerSet[] sets, LayerPlan layerPlan,
        Dictionary<int, ConicalOverhang.FineResult> fineCones, IReadOnlyList<PreparedPart> parts)
    {
        var result = new Dictionary<(int Obj, int Inst), Dictionary<int, ConicalOverhang.Delta>>();
        var geo = new Infill.InfillGeometry(null, default);
        foreach (KeyValuePair<int, ConicalOverhang.FineResult> c in fineCones)
        {
            int first = c.Key;
            ConicalOverhang.FineResult fr = c.Value;
            var deltas = new Dictionary<int, ConicalOverhang.Delta>();
            for (int r = first; r < pending.Count && pending[r].First == first; r++)
            {
                int gi = r - first;
                Pending g = pending[r];
                PartIndex[] partsOf = [.. Sorted(parts, g.Members).Select(j => parts[j].PartIndex)];
                int f = 0;
                for (int k = 0; k < sets[r].Count; k++)
                {
                    LayerSpec layer = sets[r][k];
                    while (f < g.Fine.Count && g.Fine.Top(f) <= layer.BottomNm)
                    {
                        f++;
                    }

                    int a = f;
                    while (f < g.Fine.Count && g.Fine.Top(f) <= layer.TopNm)
                    {
                        f++;
                    }

                    int b = f - 1;
                    PolygonSet add, rem;
                    if (a == b)
                    {
                        add = fr.Add[gi][a];
                        rem = fr.Remove[gi][a];
                    }
                    else
                    {
                        PolygonSet target = fr.Cur[gi][a], start = fr.Base[gi][a];
                        for (int q = a + 1; q <= b; q++)
                        {
                            target = geo.Inter(target, fr.Cur[gi][q]);
                            start = geo.Inter(start, fr.Base[gi][q]);
                        }

                        add = geo.Diff(target, start);
                        rem = geo.Diff(start, target);
                    }

                    if (add.Count > 0 || rem.Count > 0)
                    {
                        deltas[layerPlan.Slot(new RegionGroupId(r), k)] = new ConicalOverhang.Delta(add, rem, partsOf);
                    }
                }
            }

            result[(pending[first].Key.ObjectIndex.Value, pending[first].Key.Instance.Value)] = deltas;
        }

        return result;
    }

    /// <summary>各实例的细网格层顶：该实例各组细网格层顶之并，升序去重。</summary>
    private static Dictionary<(int Obj, int Inst), long[]> FineTops(List<Pending> pending)
    {
        var byInstance = new SortedDictionary<(int, int), SortedSet<long>>();
        foreach (Pending g in pending)
        {
            (int, int) id = (g.Key.ObjectIndex.Value, g.Key.Instance.Value);
            if (!byInstance.TryGetValue(id, out SortedSet<long>? tops))
            {
                tops = [];
                byInstance[id] = tops;
            }

            for (int i = 0; i < g.Fine.Count; i++)
            {
                tops.Add(g.Fine.Top(i));
            }
        }

        var result = new Dictionary<(int, int), long[]>();
        foreach (KeyValuePair<(int, int), SortedSet<long>> kv in byInstance)
        {
            result[kv.Key] = [.. kv.Value];
        }

        return result;
    }

    /// <summary>合层跳过的细层层顶：各组细网格层顶之并减去全部组层集合层顶之并，升序去重。</summary>
    private static long[] HeaderOnlyTops(List<Pending> pending, LayerSet[] sets)
    {
        var used = new HashSet<long>();
        foreach (LayerSet set in sets)
        {
            foreach (LayerSpec l in set.Layers)
            {
                used.Add(l.TopNm);
            }
        }

        var skipped = new SortedSet<long>();
        foreach (Pending g in pending)
        {
            for (int i = 0; i < g.Fine.Count; i++)
            {
                if (!used.Contains(g.Fine.Top(i)))
                {
                    skipped.Add(g.Fine.Top(i));
                }
            }
        }

        return [.. skipped];
    }

    /// <summary>原版段长：从细层 <paramref name="start"/> 起逐层与公共形状求交，交集为空、或开运算（半个外墙线宽 <paramref name="bead"/>，斜接 3）后为空时，
    /// 在该层之前截段〔Lix PrintObjectSlice.cpp〕。细层 i（≥ 1）的区域为 sections[baseIndex + i − 1]。</summary>
    private static int LixRunLength(PolygonSet[] sections, int baseIndex, int start, int length, long bead, SliceSettings settings)
    {
        PolygonSet merged = sections[baseIndex + start - 1];
        for (int q = 1; q < length; q++)
        {
            PolygonSet next = sections[baseIndex + start + q - 1];
            if (next.Count == 0)
            {
                return q;
            }

            PolygonSet common = settings.Boolean.Combine(BooleanKind.Intersection, SlicingStages.RingsOf(next), FillRule.NonZero, SlicingStages.RingsOf(merged), FillRule.NonZero);
            if (common.Count == 0)
            {
                return q;
            }

            PolygonSet opened = settings.Offset.Offset(settings.Offset.Offset(common, -bead, OffsetJoin.Miter3), bead, OffsetJoin.Miter3);
            if (opened.Count == 0)
            {
                return q;
            }

            merged = common;
        }

        return length;
    }

    /// <summary>倍数 > 1 的组每个粗层的公共形状：所跨细层的预切区域 F_g(i) 逐层求交；只对跨两个以上细层的层求，取零件截面的高度为所跨最上一个细层的切片高度。没有这样的层的组为 (null, null)。工作项按（组，层）
    /// 字典序编号，并行求交、按下标写回，与顺序求出相同。</summary>
    private static (PolygonSet?[]? Masks, long[]? Heights)[] CommonMasks(
        List<Pending> pending, LayerSet[] sets, List<(int Group, int Fine)> items, PolygonSet[] sections, IRegionBoolean boolean, int maxDegree, PipelineProgress? progress, CancellationToken cancellation)
    {
        var index = new Dictionary<(int, int), int>();
        for (int k = 0; k < items.Count; k++)
        {
            index[items[k]] = k;
        }

        var result = new (PolygonSet?[]? Masks, long[]? Heights)[pending.Count];
        var work = new List<(int Group, int Layer, int[] Fine)>();
        for (int r = 0; r < pending.Count; r++)
        {
            Pending g = pending[r];
            if (g.Grid.Multiple <= 1)
            {
                continue;
            }

            int f = 0;
            for (int k = 0; k < sets[r].Count; k++)
            {
                LayerSpec layer = sets[r][k];
                while (f < g.Fine.Count && g.Fine.Top(f) <= layer.BottomNm)
                {
                    f++;
                }

                var span = new List<int>();
                for (int q = f; q < g.Fine.Count && g.Fine.Top(q) <= layer.TopNm; q++)
                {
                    if (g.Fine.Bottom(q) >= layer.BottomNm)
                    {
                        span.Add(q);
                    }
                }

                if (span.Count >= 2)
                {
                    work.Add((r, k, [.. span]));
                }
            }
        }

        PolygonSet[] masks = FinePreSlicer.Run(work.Count, (w, ct) =>
        {
            (int r, _, int[] span) = work[w];
            PolygonSet acc = sections[index[(r, span[0])]];
            for (int q = 1; q < span.Length && acc.Count > 0; q++)
            {
                ct.ThrowIfCancellationRequested();
                acc = boolean.Combine(BooleanKind.Intersection, SlicingStages.RingsOf(acc), FillRule.NonZero, SlicingStages.RingsOf(sections[index[(r, span[q])]]), FillRule.NonZero);
            }

            return acc;
        }, maxDegree, progress, cancellation);

        for (int w = 0; w < work.Count; w++)
        {
            (int r, int k, int[] span) = work[w];
            if (result[r].Masks is null)
            {
                result[r] = (new PolygonSet?[sets[r].Count], new long[sets[r].Count]);
            }

            result[r].Masks![k] = masks[w];
            result[r].Heights![k] = pending[r].Fine.SliceHeight(span[^1]);
        }

        return result;
    }

    private static List<Pending> Scan(PreparedScene scene, SliceSettings settings, GridPlan mh)
    {
        IReadOnlyList<PreparedPart> parts = scene.Parts;
        var objectPlans = new Dictionary<int, ObjectGridPlan>();
        foreach (ObjectGridPlan o in mh.Objects)
        {
            objectPlans[o.Index.Value] = o;
        }

        var pending = new List<Pending>();
        int k = 0;
        while (k < parts.Count)
        {
            ObjectIndex obj = parts[k].ObjectIndex;
            InstanceIndex inst = parts[k].InstanceIndex;
            int end = k;
            while (end < parts.Count && parts[end].ObjectIndex == obj && parts[end].InstanceIndex == inst)
            {
                end++;
            }

            if (!parts[k].InstancePrintable)
            {
                k = end;
                continue;
            }

            if (settings.RegionRuns is { } runs && runs.Objects.Contains(obj.Value))
            {
                // 按区域合层的实例，每个打印区域一个区域组（区域序号按原版建区域次序），层集合为段顶。
                PlannedInstance pi = runs.Instances[(obj.Value, inst.Value)];
                int firstPlanned = pending.Count;
                foreach (PlannedRegionGroup prg in pi.Groups)
                {
                    var grid = new GroupGridPlan(prg.Key, prg.Tool.Value, 1, MultipleVeto.None);
                    pending.Add(new Pending(obj, prg.Key, prg.Tool, pi.ZBase, pi.ZTop, prg.Members, pi.Negative, firstPlanned, grid, pi.Fine, []) { Planned = prg });
                }

                k = end;
                continue;
            }

            var printable = new List<int>();
            var negative = new List<int>();
            var modifiers = new List<int>();
            bool combos = SlicingStages.UsesCombos(settings, obj);
            for (int j = k; j < end; j++)
            {
                switch (parts[j].Kind)
                {
                    case ScenePartKind.Printable:
                        if (parts[j].Mesh.TriangleCount > 0)
                        {
                            printable.Add(j);
                        }

                        break;
                    case ScenePartKind.NegativeVolume:
                        negative.Add(j);
                        break;
                    case ScenePartKind.Modifier when combos:
                        // 同 SlicingStages.PlanCore：修饰体按 PartRole.Modifier 切片，供 P4 组合剖分〔Lix slices_to_regions 在细层上按修饰体分区域〕。
                        if (parts[j].Mesh.TriangleCount > 0)
                        {
                            modifiers.Add(j);
                        }

                        break;
                    case ScenePartKind.SupportBlocker or ScenePartKind.SupportEnforcer:
                        break; // 不打印、不切片（同 SlicingStages.Plan）
                    case ScenePartKind psm when psm.IsPreciseSeam():
                        break; // 同上
                    default:
                        throw SlicingException.Of("E-SLC-UNSUPPORTED-ROLE.part_kind", ("label", parts[j].Label), ("kind", parts[j].Kind.ToString()));
                }
            }

            if (printable.Count == 0)
            {
                throw SlicingException.Of("E-SLC-NO-PRINTABLE.instance", ("label", parts[k].Label));
            }

            if (SlicingStages.IsPainted(scene, settings.Filaments.Count, k, end))
            {
                // 涂色物体在多头独立层高时一律按区域合层（RegionRunPass.Applicable）；到这里是实现缺陷。
                throw new InvalidOperationException("internal error: painted instance not planned by per-region layer combining (ADR-040 D13.8)");
            }

            long zb = long.MaxValue, instanceTop = long.MinValue;
            foreach (int j in printable)
            {
                BoundingBox3 b = parts[j].Mesh.Bounds();
                zb = Math.Min(zb, b.Min.Z);
                instanceTop = Math.Max(instanceTop, b.Max.Z);
            }

            zb = SlicingStages.SunkBase(scene, parts[k].Label, zb);

            if (!objectPlans.TryGetValue(obj.Value, out ObjectGridPlan? objectPlan))
            {
                throw new SlicingException(parts[k].Label + ": no layer grid planned for the object (P2 / P3 grid plans disagree)");
            }

            var filaments = new List<FilamentId>();
            var filamentOf = new FilamentId[end - k];
            foreach (int j in printable)
            {
                FilamentId f = parts[j].Filament ?? settings.PartFilaments?.FilamentOf(parts[j].ObjectIndex, parts[j].PartIndex)
                    ?? throw SlicingException.Of("E-SLC-INPUT.no_resolver", ("label", parts[j].Label));
                filamentOf[j - k] = f;
                if (!filaments.Contains(f))
                {
                    filaments.Add(f);
                }
            }

            if (combos)
            {
                // 逐零件配置与修饰体：区域在各组自己的层上剖分、按组合并〔Lix slices_to_regions、apply_extruder_layer_heights〕，各组只读自己的零件与修饰体。
                // 组合改变区域耗材（把面积移到别的组、别的层序）仍判不支持：层区间不同的组之间没有共同的剖分。
                foreach (int j in printable)
                {
                    foreach (FilamentId c in settings.Combos!.FilamentsOf(obj, parts[j].PartIndex))
                    {
                        if (c != filamentOf[j - k])
                        {
                            // 组合改变区域耗材的物体一律按区域合层；到这里是实现缺陷。
                            throw new InvalidOperationException("internal error: filament-changing combo not planned by per-region layer combining (ADR-040 D13.8)");
                        }
                    }
                }
            }

            StableSort.Sort(filaments);
            long zTop = SlicingStages.PlanHeight(scene, obj, inst, instanceTop - zb);
            FineGrid fine = MultiHeadLayering.FineOf(settings, obj, inst, objectPlan.GridNm, zTop); // C 类物体按曲线
            int first = pending.Count;
            foreach (FilamentId f in filaments)
            {
                var members = new List<int>();
                foreach (int j in printable)
                {
                    if (filamentOf[j - k] == f)
                    {
                        members.Add(j);
                    }
                }

                // 虚拟号的组（零件耗材指到混色行）：规划期的头取代表分量的头，同 SlicingStages.PlanCore；区域描述逐层换成解析出的头。
                var key = new RegionGroupKey(obj, inst, f);
                GroupGridPlan grid = objectPlan.Groups.FirstOrDefault(g => g.Key == key)
                    ?? throw new SlicingException(parts[k].Label + ": no layer multiple planned for the region group (P2 / P3 grid plans disagree)");
                // 有筏：同单头，ZBase = z_b − 抬升、Z_top + 抬升，细网格层顶已含抬升（网格 Z = ZBase + 打印 Z）。
                pending.Add(new Pending(obj, key, settings.Filaments.ToolOf(settings.PlanFilament(f)), zb - fine.LiftNm, zTop + fine.LiftNm, [.. members], [.. negative], first, grid, fine, [.. modifiers]));
            }

            k = end;
        }

        return pending;
    }

    /// <summary>C 类物体各组的细层顶（并入成段身份）；没有时为空。</summary>
    private static List<(RegionGroupKey Key, long[] Tops)> CustomFine(List<Pending> pending)
    {
        var result = new List<(RegionGroupKey, long[])>();
        foreach (Pending g in pending)
        {
            if (g.Fine.IsCustom)
            {
                var tops = new long[g.Fine.Count];
                for (int i = 0; i < tops.Length; i++)
                {
                    tops[i] = g.Fine.Top(i);
                }

                result.Add((g.Key, tops));
            }
        }

        return result;
    }

    /// <summary>子高度集合 S_u：同一实例中、层集合与 u 所属组不同的单元 v，与 (b_u, t_u] 有正长度重叠，且 thick(v) &lt; thick(u)，或 thick(v) = thick(u) 而区间不同；
    /// 取它们的切片高度，去掉 p_u，去重升序，不限于落在 (b_u, t_u) 内。按层区间直接求交（等价于 <c>LayerPlan.SameInstanceCover</c> 的定义）。</summary>
    private static long[][][] SubHeights(List<Pending> pending, LayerSet[] sets)
    {
        var result = new long[pending.Count][][];
        for (int r = 0; r < pending.Count; r++)
        {
            LayerSet own = sets[r];
            result[r] = new long[own.Count][];
            for (int i = 0; i < own.Count; i++)
            {
                LayerSpec u = own[i];
                var hs = new SortedSet<long>();
                for (int q = 0; q < pending.Count; q++)
                {
                    if (q == r || pending[q].Key.ObjectIndex != pending[r].Key.ObjectIndex || pending[q].Key.Instance != pending[r].Key.Instance
                        || sets[q].Layers.SequenceEqual(own.Layers))
                    {
                        continue;
                    }

                    foreach (LayerSpec v in sets[q].Layers)
                    {
                        long overlap = Math.Min(u.TopNm, v.TopNm) - Math.Max(u.BottomNm, v.BottomNm);
                        long tu = u.TopNm - u.BottomNm, tv = v.TopNm - v.BottomNm;
                        bool yields = tv < tu || (tv == tu && (v.BottomNm != u.BottomNm || v.TopNm != u.TopNm));
                        if (overlap > 0 && yields && v.SliceZNm != u.SliceZNm)
                        {
                            hs.Add(v.SliceZNm);
                        }
                    }
                }

                result[r][i] = [.. hs];
            }
        }

        return result;
    }

    private static Int128 SymmetricDifferenceArea2(IRegionBoolean boolean, PolygonSet a, PolygonSet b)
    {
        if (a.Count == 0 || b.Count == 0)
        {
            return a.Area2() + b.Area2();
        }

        var ra = new List<Point2[]>();
        var rb = new List<Point2[]>();
        SlicingStages.AddRings(ra, a);
        SlicingStages.AddRings(rb, b);
        PolygonSet union = boolean.Combine(BooleanKind.Union, ra, FillRule.NonZero, rb, FillRule.NonZero);
        PolygonSet inter = boolean.Combine(BooleanKind.Intersection, ra, FillRule.NonZero, rb, FillRule.NonZero);
        return union.Area2() - inter.Area2();
    }

    private static int[] Sorted(IReadOnlyList<PreparedPart> parts, IEnumerable<int> members)
    {
        int[] list = [.. members];
        StableSort.Sort(list, Comparer<int>.Create((a, b) => parts[a].PartIndex.CompareTo(parts[b].PartIndex)));
        return list;
    }
}
