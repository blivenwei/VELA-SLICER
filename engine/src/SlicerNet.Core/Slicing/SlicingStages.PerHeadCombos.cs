using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Slicing.MultiHead;
using SlicerNet.Core.Slicing.MultiMaterial;

namespace SlicerNet.Core.Slicing;

/// <summary>细层组合剖分所用的一个区域组（P3 规划与 P4 单元同一形式）：键、z_b、抬升与本组切片的可打印零件、负体积、修饰体（场景零件下标）。</summary>
internal sealed record FineGroup(RegionGroupKey Key, long ZBase, long LiftNm, int[] Printable, int[] Negative, int[] Modifiers);

/// <summary>
/// 有组合的物体（修饰体、逐零件配置、高度范围）在多头独立层高下的细层工作。原版没有单独的组合路径：<c>slices_to_regions</c> 在物体每个细层上分出打印区域，锥体与 XY 补偿都在这些细层区域上做，
/// 之后 <c>apply_extruder_layer_heights</c> 才按区域合层、取段内各细层区域之交〔照 Lix PrintObjectSlice.cpp〕。这里锥体在 P3 规划（成段之前）做，XY 补偿在 P4 按细层做、再按区域身份求交。
/// </summary>
public static partial class SlicingStages
{
    /// <summary>一个组在细层切片高度 <paramref name="sliceZ"/>（相对 z_b）上的切片结果：零件、负体积与修饰体截面（同 P3 单元的 <see cref="SectionOf"/>），不带层报告。</summary>
    internal static SliceRawResult FineRaw(IReadOnlyList<PreparedPart> parts, PlaneSlicer?[] slicers, FineGroup g, long sliceZ, SliceSettings s, CancellationToken ct)
    {
        var members = new List<int>(g.Printable.Length + g.Negative.Length + g.Modifiers.Length);
        members.AddRange(g.Printable);
        members.AddRange(g.Negative);
        members.AddRange(g.Modifiers);
        StableSort.Sort(members, Comparer<int>.Create((a, b) => parts[a].PartIndex.CompareTo(parts[b].PartIndex)));
        var sections = new PartSection[members.Count];
        for (int m = 0; m < members.Count; m++)
        {
            int k = members[m];
            PlaneSlicer slicer = slicers[k] ?? throw new InvalidOperationException("internal error: part " + k.ToString(CultureInfo.InvariantCulture) + " has no fine-layer slicer (S-MT-001 3.5.6)");
            sections[m] = SectionOf(parts[k], slicer, g.ZBase + sliceZ, s, ct).Section;
        }

        return new SliceRawResult(sections, new SliceMeshReport([]), []);
    }

    /// <summary>细层 <paramref name="f"/> 的层中（相对组的 ZBase），同 <see cref="FineGrid.SliceHeight"/>；有筏时第 0 层底 = 抬升 <paramref name="liftNm"/>。</summary>
    private static long FineSliceZ(long[] fineTops, int f, long liftNm) => FineGrid.Mid(f == 0 ? liftNm : fineTops[f - 1], fineTops[f]);

    /// <summary>实例细层 <paramref name="f"/> 上全部组（组序）的组合剖分（墙组合并之前的各区域），与 P4 组合路径同一函数〔Lix：slices_to_regions 6122〕。</summary>
    private static List<ComboRegion> FineComboRegions(SliceSettings s, OwnershipTable? ownership, IReadOnlyList<PreparedPart> parts, PlaneSlicer?[] slicers,
        FineGroup[] groups, long[] fineTops, int f, CancellationToken ct)
    {
        long z = FineSliceZ(fineTops, f, groups[0].LiftNm);
        var raws = new SliceRawResult[groups.Length];
        for (int h = 0; h < groups.Length; h++)
        {
            raws[h] = FineRaw(parts, slicers, groups[h], z, s, ct);
        }

        return SplitCombos(s.Boolean, ownership, s.Combos!, groups[0].Key, z - groups[0].LiftNm, f, raws, multiHead: true).Regions;
    }

    /// <summary>P3 规划：有组合的物体一个实例在细网格上的锥体〔照 Lix PrintObjectSlice.cpp：早于合层〕。各细层先按组合剖分，再按 <see cref="ConicalOverhang.CombosOnFine"/>
    /// 自顶向下传递；没有改动时返回 null。</summary>
    internal static ConicalOverhang.ComboFineResult? ComboConeOnFine(SliceSettings s, OwnershipTable? ownership, IReadOnlyList<PreparedPart> parts, PlaneSlicer?[] slicers,
        FineGroup[] groups, long[] fineTops, RegionParameters p0, Func<RegionConfigRef, bool> switchOf, int maxDegree, CancellationToken ct)
    {
        IReadOnlyList<Interlocking.ComboSlice>[] byFine = FinePreSlicer.Run(fineTops.Length, (f, c) =>
            (IReadOnlyList<Interlocking.ComboSlice>)[.. FineComboRegions(s, ownership, parts, slicers, groups, fineTops, f, c)
                .Select(r => new Interlocking.ComboSlice(r.Combo, r.Region.Region, r.Region.OpCount, r.Parts))], maxDegree, null, ct);
        return ConicalOverhang.CombosOnFine(p0, byFine, switchOf, ct);
    }

    /// <summary>收回过的细层 f 上实例全部组的组合剖分：归属结果与 P3 规划的 <c>Reclaim</c> 相同（只跨 f 的组取 Π；跨多个细层的粗组定形为截面 ∩ 公共形状 M，从不被减），再在其上做修饰体剖分（<see
    /// cref="SplitCombos"/> 的同一函数）。</summary>
    private static List<ComboRegion> ReclaimedFineComboRegions(SlicePlan plan, List<GroupPlan> inst, FineGroup[] groups, PlaneSlicer?[] slicers, long[] fineTops, int f, long bottom, long top,
        CancellationToken ct)
    {
        SliceSettings s = plan.Settings;
        long z = FineSliceZ(fineTops, f, groups[0].LiftNm);
        var raws = new SliceRawResult[groups.Length];
        var attributed = new List<(int Group, PartIndex Part, TrackedRegion Section)>();
        for (int h = 0; h < groups.Length; h++)
        {
            raws[h] = FineRaw(plan.Scene.Parts, slicers, groups[h], z, s, ct);
            int k = LayerIndexOf(inst[h].Layers, bottom, top);
            if (k >= 0)
            {
                IReadOnlyList<(PartIndex Part, TrackedRegion Section)> pi = plan.AttributedPartsOf(plan.Layers.Slot(new RegionGroupId(inst[h].Id), k))
                    ?? throw new InvalidOperationException("internal error: region group " + inst[h].Id.ToString(CultureInfo.InvariantCulture) + " has no attribution on reclaimed fine layer "
                        + f.ToString(CultureInfo.InvariantCulture) + " (ADR-040 D13.7)");
                foreach ((PartIndex part, TrackedRegion section) in pi)
                {
                    attributed.Add((h, part, section));
                }

                continue;
            }

            int c = LayerCoveringTop(inst[h].Layers, top);
            PolygonSet mask = c >= 0 ? inst[h].MaskOf(c) ?? PolygonSet.Empty : PolygonSet.Empty;
            foreach ((PartIndex part, TrackedRegion section) in CrossGroupYield.PartSections(raws[h]))
            {
                TrackedRegion clipped = mask.Count == 0 ? new TrackedRegion(PolygonSet.Empty, section.OpCount + 1, section.Lineage | RegionLineage.Boolean)
                    : TrackedRegion.Intersect(section, TrackedRegion.FromP3(mask, 0), GeoRegionBoolean.Options);
                if (clipped.Region.Count > 0)
                {
                    attributed.Add((h, part, clipped));
                }
            }
        }

        StableSort.Sort(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(attributed), Comparer<(int Group, PartIndex Part, TrackedRegion Section)>.Create((x, y) => x.Part.CompareTo(y.Part)));
        return SplitCombos(s.Boolean, plan.Ownership, s.Combos!, groups[0].Key, z - groups[0].LiftNm, f, raws, multiHead: true, attributed).Regions;
    }

    /// <summary>细层锥体按增量与扣减施加到剖分的各区域（同 P4 的 <c>ConicalOverhang.ApplyComboDeltas</c>）：R ← (R − 扣减) ∪ 增量；本层没有该区域时新增。</summary>
    private static void ApplyFineConeDeltas(List<ComboRegion> regions, Dictionary<Interlocking.ComboKey, ConicalOverhang.ComboDelta> deltas, CancellationToken ct)
    {
        var geo = new Infill.InfillGeometry(null, ct);
        var seen = new HashSet<Interlocking.ComboKey>();
        for (int r = 0; r < regions.Count; r++)
        {
            var key = Interlocking.ComboKey.Of(regions[r].Combo);
            seen.Add(key);
            if (deltas.TryGetValue(key, out ConicalOverhang.ComboDelta? d))
            {
                TrackedRegion old = regions[r].Region;
                PolygonSet region = geo.Union([geo.Diff(old.Region, d.Remove), d.Add]);
                regions[r] = regions[r] with { Region = new TrackedRegion(region, Math.Max(old.OpCount, d.OpCount), old.Lineage | RegionLineage.Boolean) };
            }
        }

        foreach (KeyValuePair<Interlocking.ComboKey, ConicalOverhang.ComboDelta> kv in deltas.OrderBy(kv => kv.Value.Combo.Config.Index).ThenBy(kv => kv.Key.Filament))
        {
            if (!seen.Contains(kv.Key) && kv.Value.Add.Count > 0 && kv.Value.Parts.Length > 0)
            {
                regions.Add(new ComboRegion(kv.Value.Combo, new TrackedRegion(kv.Value.Add, kv.Value.OpCount, RegionLineage.Boolean), kv.Value.Parts));
            }
        }

        regions.RemoveAll(r => r.Region.Region.Count == 0);
    }

    /// <summary>与 <paramref name="g"/> 同一实例的全部组，作细层剖分的输入（组序）。</summary>
    private static FineGroup[] FineGroupsOf(SlicePlan plan, GroupPlan g) =>
        [.. InstanceGroups(plan, g).Select(h => new FineGroup(h.Key, h.ZBase, h.LiftNm, h.Printable, h.Negative, h.Modifiers))];

    /// <summary>
    /// 有组合的物体按细层的 XY 补偿与象脚：对粗层 <paramref name="i"/> 所跨的每个细层 f，按组合剖分求出实例全部组的区域（锥体之后，<see cref="SlicePlan.FineComboCones"/>），合成墙组（层序不同的组不同墙）、按规范序带余量分开，
    /// 以与 P4 同一个函数 <see cref="CompensateByRegion"/> 补偿（象脚按细层号 f，w_min 取实例第一个组的参数）；本单元每个墙组 <paramref name="coarse"/>[j] 的结果为同一身份的墙组在其出现的各细层上补偿结果之交
    /// 〔照 Lix：逐细层按区域补偿，apply_extruder_layer_heights 按区域取段内各细层之交；这里粗层由层规划给定，取该身份出现的细层〕。某身份在所跨细层上都不出现时为 null（调用方按粗层补偿）。
    /// </summary>
    private static (PolygonSet Xy, PolygonSet Final)?[] FineComboCompensation(SlicePlan plan, Func<RegionGroupKey, RegionParameters> parametersOf, RegionParameters rp, GroupPlan g, int i,
        List<WallGroupRegion> coarse, out int protectedCount, out int vanished, CancellationToken ct)
    {
        SliceSettings s = plan.Settings;
        IRegionBoolean boolean = s.Boolean;
        RegionOptions options = GeoRegionBoolean.Options;
        List<GroupPlan> inst = InstanceGroups(plan, g);
        FineGroup[] fineGroups = FineGroupsOf(plan, g);
        PlaneSlicer?[] slicers = plan.FineSlicers ?? throw new InvalidOperationException("internal error: no fine-layer slicers for a combo object with per-head layer heights (S-MT-001 3.5.6)");
        (int Obj, int Inst) id = (g.Key.ObjectIndex.Value, g.Key.Instance.Value);
        long[] fineTops = plan.FineTopsByInstance.TryGetValue(id, out long[]? tops) ? tops
            : throw new InvalidOperationException("internal error: no fine grid for a multi-head instance (D-EBR-001)");
        Dictionary<Interlocking.ComboKey, Interlocking.ComboBeam>?[]? cones = plan.FineComboCones is not null && plan.FineComboCones.TryGetValue(id, out var c) ? c : null;

        // 层区间类：细层 f 处，组所在粗层的 [底, 顶] 与之相同的第一个组的序号。与粗层 P4 单元的同伴（同一层区间的组，
        // SlicingStages.Combos.cs 同伴过滤）一致：层序不同但本粗层区间相同的组在粗层合为一个墙组，细层也须同类，
        // 否则替换粗层墙组时只剩本组的几何。
        (long Bottom, long Top) IntervalAt(GroupPlan h, long fineTop)
        {
            LayerSet ls = h.Layers;
            for (int k = 0; k < ls.Count; k++)
            {
                if (ls[k].BottomNm < fineTop && fineTop <= ls[k].TopNm)
                {
                    return (ls[k].BottomNm, ls[k].TopNm);
                }
            }

            return (long.MinValue, long.MinValue);
        }

        int ClassOfGroup(GroupPlan h, long fineTop)
        {
            (long Bottom, long Top) iv = IntervalAt(h, fineTop);
            int k = inst.FindIndex(x => IntervalAt(x, fineTop) == iv);
            return iv.Bottom == long.MinValue ? -1 - inst.IndexOf(h) : k;
        }

        int ClassOf(FilamentId fil, long fineTop)
        {
            GroupPlan h = inst.Find(x => x.Key.Filament == fil)
                ?? throw new InvalidOperationException("internal error: combo region filament " + fil.Value.ToString(CultureInfo.InvariantCulture) + " has no region group in its instance (S-MT-001 3.5.6)");
            return ClassOfGroup(h, fineTop);
        }

        RegionParameters rpFirst = inst[0].Id == g.Id ? rp : parametersOf(inst[0].Key); // w_min 取区域顺序第一个区域的参数（原版 regions.front()）
        var result = new (PolygonSet Xy, PolygonSet Final)?[coarse.Count];
        protectedCount = 0;
        vanished = 0;
        LayerSpec layer = g.Layers[i];
        int f = Array.BinarySearch(fineTops, layer.BottomNm);
        f = f < 0 ? ~f : f + 1;
        for (; f < fineTops.Length && fineTops[f] <= layer.TopNm; f++)
        {
            long bottom = f == 0 ? g.LiftNm : fineTops[f - 1]; // 有筏时第 0 层底 = 抬升
            long top = fineTops[f];
            // 本细层有 Π 时，剖分的输入同 P4 与非组合的细层补偿（FineRegionOf）：只跨该细层的组取 Π，跨多个细层的粗组取截面 ∩ 公共形状 M，
            // 锥体按增量与扣减施加（起点不再是锥体所用的区域）。没有 Π 的细层照旧。
            bool reclaimed = HasReclaim(plan, inst, bottom, top);
            List<ComboRegion> regions = reclaimed ? ReclaimedFineComboRegions(plan, inst, fineGroups, slicers, fineTops, f, bottom, top, ct)
                : FineComboRegions(s, plan.Ownership, plan.Scene.Parts, slicers, fineGroups, fineTops, f, ct);
            if (reclaimed)
            {
                if (plan.FineComboConeDeltas is not null && plan.FineComboConeDeltas.TryGetValue(id, out var deltas) && f < deltas.Length && deltas[f] is { } d)
                {
                    ApplyFineConeDeltas(regions, d, ct);
                }
            }
            else if (cones is not null && f < cones.Length && cones[f] is { } coned)
            {
                ReplaceRegions(regions, coned);
            }

            int selfClass = ClassOfGroup(g, top);
            List<WallGroupRegion> groups = WallGroups(regions, r => ClassOf(r.Combo.Filament, top));
            TrackedRegion[] finals = Separate(groups, options, null);
            bool ef = NeedsCompensation(rp, f);
            XyOutcome o = CompensateByRegion(s.Combos!, g.Key.ObjectIndex, s.Offset, boolean, groups, finals, rp.XyContourNm, rp.XyHoleNm, ef, ef ? ElephantFootAt(rp, f) : 0,
                ElephantFootMinWidth(rpFirst, f, top - bottom), s.SliceOf(g.Key.ObjectIndex).ClosingRadiusNm, plan.FrameOrigin(g.Key));
            protectedCount += o.Protected;
            vanished += o.Vanished;
            for (int j = 0; j < coarse.Count; j++)
            {
                int signature = coarse[j].Members[0].Combo.WallSignature;
                int at = groups.FindIndex(w => w.Members[0].Combo.WallSignature == signature && ClassOf(w.Filament, top) == selfClass);
                if (at < 0)
                {
                    continue;
                }

                result[j] = result[j] is { } acc ? (Intersect(boolean, acc.Xy, o.Xy[at]), Intersect(boolean, acc.Final, o.Final[at])) : (o.Xy[at], o.Final[at]);
            }
        }

        return result;
    }
}
