using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.Region.Clipper;
using SlicerNet.Core.Mixed;
using SlicerNet.Core.Model;
using SlicerNet.Core.Support;
using C1 = SlicerNet.Core.Geo.Region.Clipper.Clipper1;

namespace SlicerNet.Core.Paths;

/// <summary>Local-Z 一个子层路径（一个物体的一个子层）。</summary>
internal sealed class LocalZPass
{
    /// <summary>物体序号（原版 layer_to_print_idx：一个物体一个 LayerToPrint）。</summary>
    public required int Object { get; init; }

    public required int PassIndex { get; init; }

    /// <summary>子层 print_z（mm，原版求值，排序与分组用）。</summary>
    public required double PrintZ { get; init; }

    /// <summary>子层 print_z（nm，按层 Z 同一口径取整）。</summary>
    public required long PrintZNm { get; init; }

    public required int DependencyGroup { get; init; }

    public required int DependencyOrder { get; init; }

    /// <summary>各物理耗材在本子层的路径（耗材号升序，只列非空；原版 by_extruder 为 std::map）：每个实例一个片段，按实例序。</summary>
    public required IReadOnlyList<(FilamentId Filament, ToolId Tool, IReadOnlyList<PathSegment> Segments)> ByFilament { get; init; }
}

/// <summary>
/// P7 的 Local-Z 裁分（照原版 clip_extrusion_collection_for_local_z 等）：有计划的实例的墙（<c>dithering_local_z_infill</c> 开时连同填充）按各子层各耗材的补偿掩膜裁出子层路径（截面高改为子层流量高），
/// 余下按排除掩膜裁出留在名义层。块数、块序与块耗材不变；裁空的块改为只换刀的空块。
/// </summary>
internal static class LocalZSplit
{
    private const double PerimeterMaskExpandMm = 0.10; // 原版 LOCAL_Z_PERIMETER_MASK_EXPAND_MM
    private const double BaseMaskExpandMm = 0.04;      // 原版 LOCAL_Z_BASE_MASK_EXPAND_MM
    private const double AnchorEpsMm = 0.02;           // 原版 local_z_order_clipped_paths_for_seam

    internal sealed class Context
    {
        public readonly List<(LocalZSubLayer Plan, PolygonSet[] Masks)> Buckets = [];
        public PolygonSet MixedUnion = PolygonSet.Empty;
        public PolygonSet BaseExclude = PolygonSet.Empty;
        public bool Infill;
    }

    /// <summary>
    /// 按实例的本层计划裁分 <paramref name="tp"/>；没有可用上下文时原样返回。<paramref name="toolOf"/> 给物理耗材的喷头。
    /// </summary>
    public static LayerToolpaths Apply(LayerToolpaths tp, IReadOnlyDictionary<ObjectRef, LocalZLayerPlan> plans, Func<FilamentId, ToolId> toolOf, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tp);
        return Apply(tp, Contexts(plans), toolOf, ct);
    }

    /// <summary>按 <see cref="Contexts"/> 的结果裁分 <paramref name="tp"/>；没有上下文时原样返回。</summary>
    internal static LayerToolpaths Apply(LayerToolpaths tp, SortedDictionary<ObjectRef, Context> contexts, Func<FilamentId, ToolId> toolOf, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tp);
        ArgumentNullException.ThrowIfNull(contexts);
        if (contexts.Count == 0)
        {
            return tp;
        }

        var options = new RegionOptions { CancellationToken = ct };
        IReadOnlyList<LocalZPass> passes = Passes(tp, contexts, toolOf, options);
        return Base(tp, contexts, passes, options);
    }

    /// <summary>各实例本层的层上下文（只列启用裁分的实例）。P7 排路径之前先求，启用的实例墙环不出斜接缝（<see cref="LayerPathUnit.LocalZClipped"/>）。</summary>
    internal static SortedDictionary<ObjectRef, Context> Contexts(IReadOnlyDictionary<ObjectRef, LocalZLayerPlan> plans)
    {
        ArgumentNullException.ThrowIfNull(plans);
        var contexts = new SortedDictionary<ObjectRef, Context>();
        var byPlan = new Dictionary<LocalZLayerPlan, Context?>(ReferenceEqualityComparer.Instance);
        foreach ((ObjectRef inst, LocalZLayerPlan plan) in plans)
        {
            if (!byPlan.TryGetValue(plan, out Context? c))
            {
                c = Build(plan);
                byPlan[plan] = c;
            }

            if (c is not null)
            {
                contexts[inst] = c;
            }
        }

        return contexts;
    }

    private static Context? Build(LocalZLayerPlan plan)
    {
        float perimeterExpand = (float)(PerimeterMaskExpandMm * 1e6);
        float baseExpand = (float)(BaseMaskExpandMm * 1e6);
        var ctx = new Context { Infill = plan.Settings.Infill };
        var rawUnion = new List<PolygonSet>();
        var mixedUnion = new List<PolygonSet>();
        foreach (LocalZSubLayer sub in plan.Passes)
        {
            int slots = Math.Max(sub.PaintedMasksByExtruder.Length, sub.FixedPaintedMasksByExtruder.Length);
            var compensatedByExtruder = new PolygonSet[slots];
            var fixedAll = new List<PolygonSet>();
            foreach (PolygonSet f in sub.FixedPaintedMasksByExtruder)
            {
                if (f.Count > 0)
                {
                    fixedAll.Add(f);
                }
            }

            PolygonSet fixedRaw = Union(fixedAll);
            PolygonSet fixedGuard = fixedRaw.Count == 0 ? PolygonSet.Empty : Compensate(fixedRaw, perimeterExpand);
            bool any = false;
            for (int e = 0; e < slots; e++)
            {
                compensatedByExtruder[e] = PolygonSet.Empty;
                PolygonSet mixedRaw = e < sub.PaintedMasksByExtruder.Length ? sub.PaintedMasksByExtruder[e] : PolygonSet.Empty;
                PolygonSet fixedMasks = e < sub.FixedPaintedMasksByExtruder.Length ? sub.FixedPaintedMasksByExtruder[e] : PolygonSet.Empty;
                if (mixedRaw.Count == 0 && fixedMasks.Count == 0)
                {
                    continue;
                }

                if (mixedRaw.Count > 0)
                {
                    rawUnion.Add(mixedRaw);
                }

                if (fixedMasks.Count > 0)
                {
                    rawUnion.Add(fixedMasks);
                }

                var parts = new List<PolygonSet>();
                if (mixedRaw.Count > 0)
                {
                    PolygonSet compensatedMixed = Compensate(mixedRaw, perimeterExpand);
                    if (plan.Settings.WholeObjects && fixedGuard.Count > 0)
                    {
                        compensatedMixed = ClassicGeo.DifferenceEx(compensatedMixed, fixedGuard);
                    }

                    if (compensatedMixed.Count > 0)
                    {
                        parts.Add(compensatedMixed);
                    }
                }

                if (fixedMasks.Count > 0)
                {
                    parts.Add(fixedMasks);
                }

                PolygonSet compensated = Union(parts);
                any |= compensated.Count > 0;
                compensatedByExtruder[e] = compensated;
            }

            if (any)
            {
                ctx.Buckets.Add((sub, compensatedByExtruder));
                foreach (PolygonSet m in compensatedByExtruder)
                {
                    if (m.Count > 0)
                    {
                        mixedUnion.Add(m);
                    }
                }
            }
        }

        PolygonSet raw = Union(rawUnion);
        ctx.MixedUnion = Union(mixedUnion);
        if (ctx.MixedUnion.Count == 0 && raw.Count > 0)
        {
            ctx.MixedUnion = raw;
        }

        PolygonSet baseSource = raw.Count > 0 ? raw : ctx.MixedUnion;
        if (baseSource.Count > 0)
        {
            ctx.BaseExclude = Compensate(baseSource, baseExpand);
        }

        // 没有子层或混色掩膜之并为空时不启用本层。
        return ctx.Buckets.Count == 0 || ctx.MixedUnion.Count == 0 ? null : ctx;
    }

    private static PolygonSet Union(List<PolygonSet> sets) =>
        sets.Count == 0 ? PolygonSet.Empty : ClassicGeo.UnionEx([.. sets]);

    // local_z_compensate_masks：外扩后求并，结果为空时退回原掩膜。
    private static PolygonSet Compensate(PolygonSet src, float delta)
    {
        if (src.Count == 0)
        {
            return src;
        }

        PolygonSet grown = ClassicGeo.OffsetEx(src, delta);
        return grown.Count == 0 ? src : grown;
    }

    private static bool Eligible(ExtrusionPath p, bool infill) =>
        p.Source.HasValue && (p.Role is ExtrusionRole.OuterWall or ExtrusionRole.InnerWall or ExtrusionRole.OverhangWall
            || (infill && p.Role is ExtrusionRole.GapInfill or ExtrusionRole.SparseInfill or ExtrusionRole.InternalSolidInfill or ExtrusionRole.TopSurface
                or ExtrusionRole.BottomSurface or ExtrusionRole.Bridge or ExtrusionRole.InternalBridge or ExtrusionRole.Ironing));

    private static List<LocalZPass> Passes(LayerToolpaths tp, SortedDictionary<ObjectRef, Context> contexts, Func<FilamentId, ToolId> toolOf, in RegionOptions options)
    {
        var keyed = new SortedDictionary<(int Obj, int Pass, long Z, int Group, int Order), (LocalZSubLayer Plan, SortedDictionary<int, List<PathSegment>> ByFilament)>();
        foreach ((ObjectRef inst, Context ctx) in contexts)
        {
            foreach ((LocalZSubLayer sub, PolygonSet[] masks) in ctx.Buckets)
            {
                long zNm = (long)CText.RoundHalfAway(sub.PrintZ * 1e6);
                long flowNm = (long)CText.RoundHalfAway(sub.FlowHeight * 1e6);
                var key = (inst.ObjectIndex.Value, sub.PassIndex, zNm, sub.DependencyGroup, sub.DependencyOrder);
                for (int e = 0; e < sub.PaintedMasksByExtruder.Length && e < masks.Length; e++)
                {
                    if (masks[e].Count == 0)
                    {
                        continue;
                    }

                    var paths = new List<ExtrusionPath>();
                    foreach (ToolBlock b in tp.Blocks)
                    {
                        foreach (PathSegment seg in b.Segments)
                        {
                            if (seg.Owner != inst)
                            {
                                continue;
                            }

                            foreach (ExtrusionPath p in seg.Paths)
                            {
                                if (Eligible(p, ctx.Infill))
                                {
                                    Clip(p, masks[e], ClipKeep.Inside, flowNm, options, paths);
                                }
                            }
                        }
                    }

                    if (paths.Count == 0)
                    {
                        continue;
                    }

                    paths = ctx.Infill ? Rechain(paths, null) : paths;
                    if (!keyed.TryGetValue(key, out var entry))
                    {
                        entry = (sub, new SortedDictionary<int, List<PathSegment>>());
                        keyed[key] = entry;
                    }

                    if (!entry.ByFilament.TryGetValue(e, out List<PathSegment>? segs))
                    {
                        segs = [];
                        entry.ByFilament[e] = segs;
                    }

                    segs.Add(new PathSegment(inst, paths) { LocalZNm = zNm });
                }
            }
        }

        var result = new List<LocalZPass>(keyed.Count);
        foreach (((int obj, int _, long z, int _, int _), (LocalZSubLayer plan, SortedDictionary<int, List<PathSegment>> byFilament)) in keyed)
        {
            var list = new List<(FilamentId, ToolId, IReadOnlyList<PathSegment>)>(byFilament.Count);
            foreach ((int e, List<PathSegment> segs) in byFilament)
            {
                var f = new FilamentId(e);
                list.Add((f, toolOf(f), segs));
            }

            result.Add(new LocalZPass
            {
                Object = obj,
                PassIndex = plan.PassIndex,
                PrintZ = plan.PrintZ,
                PrintZNm = z,
                DependencyGroup = plan.DependencyGroup,
                DependencyOrder = plan.DependencyOrder,
                ByFilament = list,
            });
        }

        return result;
    }

    // 名义路径：按排除掩膜裁去子层部分；块数、块序、块耗材不变，裁空的块改为只换刀的空块。块首重排与 brim 移块之后照同一口径裁。
    private static LayerToolpaths Base(LayerToolpaths tp, SortedDictionary<ObjectRef, Context> contexts, IReadOnlyList<LocalZPass> passes, RegionOptions options)
    {
        ReadOnlySpan<ToolBlock> src = tp.Blocks;
        var blocks = new ToolBlock[src.Length];
        var emptied = new bool[src.Length];
        for (int i = 0; i < blocks.Length; i++)
        {
            blocks[i] = ClipBlock(src[i], contexts, options);
            emptied[i] = blocks[i].Segments.Length == 0 && src[i].Segments.Length > 0;
            if (emptied[i])
            {
                blocks[i] = new ToolBlock(src[i].Filament, src[i].Tool, []) { Reserved = true, TowerInsert = src[i].TowerInsert };
            }
        }

        Func<int, Point2, bool, ToolBlock>? replan = tp.Replan;
        Func<IReadOnlyDictionary<ObjectRef, FilamentId>, LayerToolpaths>? withBrimAt = tp.WithBrimAt;
        return new LayerToolpaths(tp.OutputLayer, tp.ZNm, blocks)
        {
            FlushOrder = tp.FlushOrder,
            FlushSet = tp.FlushSet,
            RetractZones = tp.RetractZones,
            Crossing = tp.Crossing,
            LocalZPasses = passes.Count == 0 ? null : passes,
            SlotGroups = tp.SlotGroups,
            PreserveOrder = tp.PreserveOrder,
            PreserveOrderByObject = tp.PreserveOrderByObject,
            SlotGroupsByObject = tp.SlotGroupsByObject,
            Replan = replan is null ? null : (i, p, d) => emptied[i] ? blocks[i] : ClipBlock(replan(i, p, d), contexts, options, p),
            WithBrimAt = withBrimAt is null ? null : b => Base(withBrimAt(b), contexts, passes, options),
            BrimGroups = tp.BrimGroups,
        };
    }

    /// <summary>
    /// 子层块（<see cref="ToolBlock.LocalZ"/>）按块首喷嘴位置重新串接各段的裁分填充（原版 extrude_infill 从 m_last_pos 串接；换刀后未定义时仍保留原值，故不看是否已定义）：
    /// 第一段从 <paramref name="start"/> 起，其后各段从前一段末点起。子层路径生成时不知道喷嘴位置，块首重排时由此补上。
    /// </summary>
    internal static ToolBlock RechainFrom(ToolBlock block, Point2 start)
    {
        ArgumentNullException.ThrowIfNull(block);
        ReadOnlySpan<PathSegment> src = block.Segments;
        PathSegment[]? segments = null;
        Point2? last = start;
        for (int s = 0; s < src.Length; s++)
        {
            PathSegment seg = src[s];
            if (seg.Paths.Length == 0)
            {
                continue;
            }

            var paths = new List<ExtrusionPath>(seg.Paths.ToArray());
            List<ExtrusionPath> chained = Rechain(paths, last);
            if (!ReferenceEquals(chained, paths))
            {
                segments ??= src.ToArray();
                segments[s] = new PathSegment(seg.Owner, chained) { LocalZNm = seg.LocalZNm };
            }

            last = LastPoint(chained[^1]);
        }

        return segments is null ? block : new ToolBlock(block.Filament, block.Tool, segments) { Reserved = block.Reserved, TowerInsert = block.TowerInsert, LocalZ = block.LocalZ };
    }

    // start：块开始时的喷嘴位置（重排时已知），裁分后重新串接从这里起；未知时为 null。
    private static ToolBlock ClipBlock(ToolBlock block, SortedDictionary<ObjectRef, Context> contexts, in RegionOptions options, Point2? start = null)
    {
        bool touched = false;
        foreach (PathSegment seg in block.Segments)
        {
            touched |= seg.Owner is ObjectRef o && contexts.ContainsKey(o);
        }

        if (!touched)
        {
            return block;
        }

        var segments = new List<PathSegment>(block.Segments.Length);
        Point2? last = start;
        foreach (PathSegment seg in block.Segments)
        {
            if (seg.Owner is not ObjectRef o || !contexts.TryGetValue(o, out Context? ctx))
            {
                segments.Add(seg);
                if (seg.Paths.Length > 0)
                {
                    last = LastPoint(seg.Paths[^1]);
                }

                continue;
            }

            var paths = new List<ExtrusionPath>(seg.Paths.Length);
            foreach (ExtrusionPath p in seg.Paths)
            {
                if (Eligible(p, ctx.Infill))
                {
                    Clip(p, ctx.BaseExclude.Count > 0 ? ctx.BaseExclude : ctx.MixedUnion, ClipKeep.Outside, 0, options, paths);
                }
                else
                {
                    paths.Add(p);
                }
            }

            if (paths.Count > 0)
            {
                paths = ctx.Infill ? Rechain(paths, last) : paths;
                last = LastPoint(paths[^1]);
                segments.Add(new PathSegment(o, paths));
            }
        }

        return new ToolBlock(block.Filament, block.Tool, segments) { Reserved = block.Reserved, TowerInsert = block.TowerInsert };
    }

    // 按段的 Overhang wall 标记分成同角色的若干段裁剪（原版环的各段为各自的 ExtrusionPath）；
    // 闭合路径裁成开放片段后按接缝锚点（首点）排序；片段不再是环（不带圆弧、斜接缝、擦嘴、小周长）。flowNm &gt; 0 时截面高改为子层流量高。
    private static void Clip(ExtrusionPath p, PolygonSet mask, ClipKeep keep, long flowNm, in RegionOptions options, List<ExtrusionPath> output)
    {
        ReadOnlySpan<Point2> pts = p.Points;
        int segCount = p.Closed ? pts.Length : pts.Length - 1;
        var runs = new List<(Point2[] Line, bool Overhang)>();
        int start = 0;
        while (start < segCount)
        {
            bool flag = p.OverhangSegments is { } f0 && f0[start];
            int end = start + 1;
            while (end < segCount && (p.OverhangSegments is { } f1 ? f1[end] : false) == flag)
            {
                end++;
            }

            var line = new Point2[end - start + 1];
            for (int k = start; k <= end; k++)
            {
                line[k - start] = pts[k % pts.Length];
            }

            runs.Add((line, flag));
            start = end;
        }

        var pieces = new List<(Point2[] Line, bool Overhang)>();
        for (int r = 0; r < runs.Count; r++)
        {
            if (p.FillTag is not null)
            {
                // 填充片段照原版的 Clipper 1 开放路径裁剪（不重接、不改向）：片段的次序与走向取裁剪库的输出，不排序集合与不可反向的路径照此打印。
                foreach (Point2[] c in ClipOpenC1(runs[r].Line, mask, keep))
                {
                    if (c.Length >= 2 && !Degenerate(c))
                    {
                        pieces.Add((c, runs[r].Overhang));
                    }
                }

                continue;
            }

            PolylineSet clipped = RegionOps.ClipPolylines(PolylineInput.FromLines([runs[r].Line]), RingInput.FromSet(mask), FillRule.NonZero, keep, options);
            for (int i = 0; i < clipped.Count; i++)
            {
                ReadOnlySpan<Point2> c = clipped[i];
                if (c.Length >= 2 && !Degenerate(c))
                {
                    pieces.Add((c.ToArray(), runs[r].Overhang));
                }
            }
        }

        if (p.Closed && pieces.Count > 0)
        {
            pieces = OrderForSeam(pieces, pts[0]);
        }

        long widthNm = p.WidthNm;
        long heightNm = p.HeightNm;
        PathAttributes attributes = p.Attributes with { LoopWithGap = false };
        if (flowNm > 0)
        {
            // apply_local_z_flow_height_override：截面高 = 流量高，mm3_per_mm 按 流量高 / 原高 缩放；本实现按截面积公式反求线宽使流量相同。
            double area = GCode.ExtrusionMath.CrossSectionMm2(p.WidthNm, p.HeightNm);
            double scaled = area * flowNm / p.HeightNm;
            double h = flowNm / 1e6;
            double w = (scaled / h) + (GCode.ExtrusionMath.Gamma * h);
            widthNm = Math.Max(1, (long)CText.RoundHalfAway(w * 1e6));
            heightNm = flowNm;
            attributes = attributes with { Section = CrossSection.RoundedRectangle };
        }

        foreach ((Point2[] line, bool overhang) in pieces)
        {
            bool[]? flags = null;
            if (overhang)
            {
                flags = new bool[line.Length - 1];
                Array.Fill(flags, true);
            }

            output.Add(new ExtrusionPath(line, false, widthNm, heightNm, p.Role, p.FirstLayer, attributes, p.Source)
            {
                OverhangSegments = flags,
                LowerOutline = p.LowerOutline,
                CurledBelow = p.CurledBelow,
                SmallSupportSpeedMmS = p.SmallSupportSpeedMmS,
                VariableWidth = p.VariableWidth,
                LocalZOriginal = flowNm > 0 ? (p.WidthNm, p.HeightNm) : null,
                FillTag = p.FillTag,
            });
        }
    }

    // 一条开放折线对掩膜（各外环与孔，NonZero）求交或求差，输出照 Clipper 1 的结果树次序。
    private static List<Point2[]> ClipOpenC1(Point2[] line, PolygonSet mask, ClipKeep keep)
    {
        var c = new C1.Clipper();
        c.AddPath(Clipper1Ops.ToPath(line), C1.PolyType.ptSubject, false);
        c.AddPaths(Clipper1Ops.ToPaths(mask), C1.PolyType.ptClip, true);
        var tree = new C1.PolyTree();
        c.Execute(keep == ClipKeep.Inside ? C1.ClipType.ctIntersection : C1.ClipType.ctDifference, tree, C1.PolyFillType.pftNonZero, C1.PolyFillType.pftNonZero);
        List<List<C1.IntPoint>> open = C1.Clipper.OpenPathsFromPolyTree(tree);
        var result = new List<Point2[]>(open.Count);
        foreach (List<C1.IntPoint> pl in open)
        {
            var pts = new Point2[pl.Count];
            for (int k = 0; k < pts.Length; k++)
            {
                pts[k] = new Point2(pl[k].X, pl[k].Y);
            }

            result.Add(pts);
        }

        return result;
    }

    /// <summary>
    /// 裁分后的填充重新串接（照原版：启用裁分的实例，填充集合展平后逐段裁剪，裁出的片段各为一条路径，集合保留 no_sort；岛内逐区域从当前点 chain_and_reorder_extrusion_entities）。
    /// 本库 P7 先排后裁，裁出的片段沿用裁前的次序与走向；这里把同一区域（填充归属区域，熨烫另算）连续的一段填充片段照原版重排：
    /// 不排序集合的片段按原次序成一个不反向的实体，其余片段各自成实体、按可反向性。起点为本片段前一条路径的末点（没有时取 <paramref name="start"/>，再没有时取该段第一条的首点）。墙与没有串接单元的路径不动。
    /// </summary>
    private static List<ExtrusionPath> Rechain(List<ExtrusionPath> paths, Point2? start)
    {
        List<ExtrusionPath>? result = null;
        int n = paths.Count;
        int i = 0;
        while (i < n)
        {
            if (RunKey(paths[i]) is not { } key)
            {
                result?.Add(paths[i]);
                i++;
                continue;
            }

            int j = i + 1;
            while (j < n && RunKey(paths[j]) == key)
            {
                j++;
            }

            // 单个实体也照原版按起点取近端进入：num_segments == 1 时末点更近且可反向即反向；不可反向的单段不动
            if (j - i < 2 && !(paths[i].FillTag!.Value is { NoSort: false, Reversible: true } && !paths[i].Closed))
            {
                result?.Add(paths[i]);
                i = j;
                continue;
            }

            result ??= paths.GetRange(0, i);
            var groups = new List<(int First, int Last, bool Reversible)>();
            for (int k = i; k < j; k++)
            {
                FillChainTag tag = paths[k].FillTag!.Value;
                // 同一不排序集合 = 同一来源区域的同一集合号（集合号只在区域内唯一；同一归属下不同区域的集合各是一个实体，与 FillChain.Emit 一致）
                if (tag.NoSort && groups.Count > 0 && groups[^1].Reversible == false && paths[groups[^1].First] is { FillTag: { NoSort: true } g } prev
                    && g.Collection == tag.Collection && SameRegion(prev.Source, paths[k].Source))
                {
                    groups[^1] = (groups[^1].First, k, false);
                    continue;
                }

                groups.Add((k, k, !tag.NoSort && tag.Reversible && !paths[k].Closed));
            }

            Point2 from = result.Count > 0 ? LastPoint(result[^1]) : start ?? paths[i].Points[0];
            List<(int Index, bool Reverse)> order = ShortestPath.GreedyConstrainedImproved(
                (g, first) => first ? XY(paths[groups[g].First].Points[0]) : XY(LastPoint(paths[groups[g].Last])),
                g => groups[g].Reversible,
                groups.Count,
                XY(from));
            foreach ((int g, bool reverse) in order)
            {
                for (int k = groups[g].First; k <= groups[g].Last; k++)
                {
                    result.Add(reverse ? Reversed(paths[k]) : paths[k]);
                }
            }

            i = j;
        }

        return result ?? paths;
    }

    // 串接段的键：有串接单元的填充片段按（岛，填充归属区域，是否熨烫）分段（原版逐 LayerIsland、岛内逐区域；熨烫另走 extrude_infill(ironing = true)）。
    // 岛间墙被裁空时同一区域的两个岛也不并成一段，岛序保持 EmitIsland 的次序。
    private static (int Island, (RegionGroupId, int, int) Region, bool Ironing)? RunKey(ExtrusionPath p) =>
        p.FillTag is not { } t || p.Source is not PathSource s ? null : (t.Island, s.FillOwner ?? (s.Group, s.GroupLayer, s.Region), p.Role == ExtrusionRole.Ironing);

    private static bool SameRegion(PathSource? a, PathSource? b) =>
        a is { } x && b is { } y && x.Group == y.Group && x.GroupLayer == y.GroupLayer && x.Region == y.Region;

    private static Point2 LastPoint(ExtrusionPath p) => p.Closed ? p.Points[0] : p.Points[^1];

    private static (double X, double Y) XY(Point2 p) => (p.X, p.Y);

    // 裁出的开放片段反向（原版 ExtrusionPath::reverse）：点列与逐段 Overhang wall 标记反序，其余同 Clip 所建。
    private static ExtrusionPath Reversed(ExtrusionPath p)
    {
        Point2[] pts = p.Points.ToArray();
        Array.Reverse(pts);
        bool[]? flags = null;
        if (p.OverhangSegments is { } f)
        {
            flags = new bool[f.Count];
            for (int t = 0; t < flags.Length; t++)
            {
                flags[t] = f[f.Count - 1 - t];
            }
        }

        return new ExtrusionPath(pts, false, p.WidthNm, p.HeightNm, p.Role, p.FirstLayer, p.Attributes, p.Source)
        {
            OverhangSegments = flags,
            LowerOutline = p.LowerOutline,
            CurledBelow = p.CurledBelow,
            SmallSupportSpeedMmS = p.SmallSupportSpeedMmS,
            VariableWidth = p.VariableWidth,
            LocalZOriginal = p.LocalZOriginal,
            FillTag = p.FillTag,
        };
    }

    private static bool Degenerate(ReadOnlySpan<Point2> line)
    {
        for (int i = 1; i < line.Length; i++)
        {
            if (line[i] != line[0])
            {
                return false;
            }
        }

        return true;
    }

    // local_z_order_clipped_paths_for_seam：离锚点 0.02 mm 内的片段在锚点处切开，先打后半段、再打反向的前半段；其余按端点最近（可反向）贪心接上。
    private static List<(Point2[] Line, bool Overhang)> OrderForSeam(List<(Point2[] Line, bool Overhang)> paths, Point2 anchor)
    {
        double eps = AnchorEpsMm * 1e6;
        double eps2 = eps * eps;
        var ordered = new List<(Point2[] Line, bool Overhang)>(paths.Count + 1);
        int bestIdx = -1;
        double bestD2 = double.MaxValue;
        for (int i = 0; i < paths.Count; i++)
        {
            double d2 = Foot(paths[i].Line, anchor, out _, out _);
            if (d2 < bestD2)
            {
                bestD2 = d2;
                bestIdx = i;
            }
        }

        Point2 current = anchor;
        if (bestIdx >= 0 && bestD2 <= eps2)
        {
            (Point2[] line, bool flag) = paths[bestIdx];
            paths.RemoveAt(bestIdx);
            Foot(line, anchor, out int seg, out Point2 split);
            var head = new List<Point2>(seg + 2);
            for (int k = 0; k <= seg; k++)
            {
                head.Add(line[k]);
            }

            head.Add(split);
            var tail = new List<Point2>(line.Length - seg + 1) { split };
            for (int k = seg + 1; k < line.Length; k++)
            {
                tail.Add(line[k]);
            }

            if (tail.Count >= 2 && !Degenerate(tail.ToArray()))
            {
                ordered.Add((tail.ToArray(), flag));
                current = tail[^1];
            }

            if (head.Count >= 2 && !Degenerate(head.ToArray()))
            {
                head.Reverse();
                ordered.Add((head.ToArray(), flag));
                current = head[^1];
            }
        }

        while (paths.Count > 0)
        {
            int best = 0;
            bool reversed = false;
            double bestEnd = double.MaxValue;
            for (int i = 0; i < paths.Count; i++)
            {
                double first = Dist2(paths[i].Line[0], current);
                if (first < bestEnd)
                {
                    bestEnd = first;
                    best = i;
                    reversed = false;
                }

                double last = Dist2(paths[i].Line[^1], current);
                if (last < bestEnd)
                {
                    bestEnd = last;
                    best = i;
                    reversed = true;
                }
            }

            (Point2[] next, bool f) = paths[best];
            paths.RemoveAt(best);
            if (reversed)
            {
                next = (Point2[])next.Clone();
                Array.Reverse(next);
            }

            current = next[^1];
            ordered.Add((next, f));
        }

        return ordered;
    }

    private static double Dist2(Point2 a, Point2 b)
    {
        double dx = (double)a.X - b.X;
        double dy = (double)a.Y - b.Y;
        return (dx * dx) + (dy * dy);
    }

    // foot_pt：折线上离点最近的投影点（所在段号与投影点）与距离平方。
    private static double Foot(Point2[] line, Point2 p, out int segment, out Point2 foot)
    {
        segment = 0;
        foot = line[0];
        double best = double.MaxValue;
        for (int i = 0; i + 1 < line.Length; i++)
        {
            Point2 a = line[i];
            Point2 b = line[i + 1];
            double vx = (double)b.X - a.X;
            double vy = (double)b.Y - a.Y;
            double l2 = (vx * vx) + (vy * vy);
            double t = l2 == 0 ? 0 : ((((double)p.X - a.X) * vx) + (((double)p.Y - a.Y) * vy)) / l2;
            t = Math.Clamp(t, 0, 1);
            var q = new Point2((long)CText.RoundHalfAway(a.X + (t * vx)), (long)CText.RoundHalfAway(a.Y + (t * vy)));
            double d2 = Dist2(q, p);
            if (d2 < best)
            {
                best = d2;
                segment = i;
                foot = q;
            }
        }

        return best;
    }
}
