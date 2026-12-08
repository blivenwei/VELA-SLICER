using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Infill;
using SlicerNet.Core.Model;
using SlicerNet.Core.Walls;

namespace SlicerNet.Core.Paths;

/// <summary>区域内的排序。纯函数：只读输入，结果追加到输出列表。岛内墙组贪心，填充按集合串接（<see cref="FillChain"/>）；岛的次序由岛级路线定（<see cref="LayerPathPlanner"/>），<see
/// cref="Order"/> 为单区域的调用口（岛按贪心）。</summary>
internal sealed class InstanceOrderer
{
    private const int CancelInterval = 1024;

    private readonly GreedyPick _islandPick = new();
    private readonly CancellationToken _ct;
    private int _steps;
    private readonly bool? _strict;
    private HashSet<(int Group, int GroupLayer, int Region, int Loop)>? _orphans;

    /// <summary>自检严格与否取 <see cref="Pipeline.Warnings.SelfCheckWarnings.Strict"/>（生产为假、测试装配为真）。</summary>
    public InstanceOrderer(CancellationToken cancellationToken = default) => _ct = cancellationToken;

    /// <summary>给定自检严格与否（测试用来检查生产一侧的行为，不改全局开关）。</summary>
    public InstanceOrderer(bool strictSelfChecks, CancellationToken cancellationToken)
    {
        _ct = cancellationToken;
        _strict = strictSelfChecks;
    }

    /// <summary>
    /// 本排序器经 <see cref="Prepare"/> 照原版丢弃的无上级墙环数（按区域与环去重）：第 k（≥ 2）圈在同岛找不到第 k − 1 圈的环连同其下的环（只在生产，严格模式照旧抛 <c>E-PATH-WALL</c>），
    /// 以及按原版嵌套找不到上级的环。分割墙去外墙类的无上级环照常打印，不计。只作内部诊断，不出用户警告。
    /// </summary>
    public int OrphanLoops => _orphans?.Count ?? 0;

    /// <summary>一个区域按岛分桶后的排序材料：岛号升序、各岛的墙环 / 填充 / 悬垂额外外墙下标与墙组。</summary>
    internal sealed class RegionPlan
    {
        public required RegionOrderInput Input { get; init; }

        public required int[] IslandIds { get; init; }

        public required WallGrouping?[] Groupings { get; init; }

        public required List<int>[] Walls { get; init; }

        public required List<int>[] Fills { get; init; }

        public List<int>[]? Extras { get; init; }

        public required int[][] WallOrder { get; init; }

        /// <summary>串接时反向的细墙线在 <see cref="RegionWalls.Lines"/> 中的下标；没有时为空。</summary>
        public IReadOnlySet<int> ReversedLines { get; init; } = new HashSet<int>();

        /// <summary>is_infill_first（首层一律先墙）。</summary>
        public bool InfillFirst => Input.Walls.Order.InfillFirst && !Input.FirstLayer;

        /// <summary>悬空墙最后打印：标为 <see cref="DeferKind.AfterInfill"/> 的墙环下标（原版 <c>print_after_infill</c>）；没有时为 null。非先填充区域的这些环在填充之后另打一遍。</summary>
        public IReadOnlySet<int>? AfterInfill { get; init; }
    }

    internal enum WallPass : byte
    {
        /// <summary>整列（先填充区域，或没有延后环）。</summary>
        All,

        /// <summary>墙阶段：跳过填充之后打的环。</summary>
        Main,

        /// <summary>填充之后：只打 <see cref="RegionPlan.AfterInfill"/> 中的环。</summary>
        Deferred,

        /// <summary>不出路径，只把 <see cref="Main"/> 会写的墙按同一次序记入擦嘴支撑（原版第二遍开头）。</summary>
        PrefillOnly,
    }

    public RegionPlan Prepare(RegionOrderInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        _ct.ThrowIfCancellationRequested();
        ReadOnlySpan<WallLoop> loops = input.Walls.Loops;
        ReadOnlySpan<InfillPath> paths = input.Infill.Paths;
        InfillUnit.CheckChains(input);

        IReadOnlyList<WallLine> lines = input.Walls.Lines;
        IReadOnlyList<int>? arachne = input.Walls.ArachneOrder;
        bool lenient = !(_strict ?? Pipeline.Warnings.SelfCheckWarnings.Strict);
        Dictionary<int, WallGrouping>? cleanGroupings = null;
        HashSet<int>? dropped = arachne is null && lenient && !input.SplitCoarseOuter ? UnparentedLoops(loops, out cleanGroupings) : null;
        if (dropped is not null)
        {
            Count(input, dropped);
        }

        // 悬垂额外外墙的岛也算：其墙环全被丢弃时额外外墙照打（照官方 2.4.1 apply_extra_perimeters：额外外墙与环的嵌套、丢弃无关）。
        int[] islandIds = DistinctIslands(loops, paths, lines, dropped, dropped is null && arachne is null ? null : input.Walls.OverhangPerimeters); // 变线宽墙的额外外墙按面生成，所在岛照样计入
        var posOf = new Dictionary<int, int>(islandIds.Length);
        var wallBucket = new List<int>[islandIds.Length];
        var fillBucket = new List<int>[islandIds.Length];
        for (int t = 0; t < islandIds.Length; t++)
        {
            posOf.Add(islandIds[t], t);
            wallBucket[t] = [];
            fillBucket[t] = [];
        }

        for (int a = 0; a < loops.Length; a++)
        {
            if (!loops[a].ThinWall && dropped?.Contains(a) != true)
            {
                wallBucket[posOf[loops[a].Island]].Add(a); // 闭合细墙环不进墙组，另与细墙线一起串接
            }
        }

        for (int b = 0; b < paths.Length; b++)
        {
            fillBucket[posOf[paths[b].Island]].Add(b);
        }

        // 悬垂额外外墙：按岛分桶，桶内保持生成次序。所属岛必有墙环（额外外墙只在有墙内边界的岛上生成）。
        IReadOnlyList<WallOverhangPerimeter> extras = input.Walls.OverhangPerimeters;
        List<int>[]? extraBucket = null;
        if (extras.Count > 0)
        {
            extraBucket = new List<int>[islandIds.Length];
            for (int t = 0; t < islandIds.Length; t++)
            {
                extraBucket[t] = [];
            }

            for (int e = 0; e < extras.Count; e++)
            {
                if (!posOf.TryGetValue(extras[e].Island, out int t))
                {
                    throw LayerPathPlanner.WallFailure("overhang perimeter island " + Fmt(extras[e].Island) + " has no wall loops");
                }

                extraBucket[t].Add(e);
            }
        }

        var groupings = new WallGrouping?[islandIds.Length];
        for (int t = 0; t < islandIds.Length; t++)
        {
            // 变线宽墙不建墙组：岛内可以只有孔型环或开放线，次序也不按墙组定；代表点取首条墙线。
            if (wallBucket[t].Count > 0 && arachne is null)
            {
                // 分割墙去外墙类的层内墙环可无上级，自成一组照常打印。其余第 k 圈在同岛找不到第 k − 1 圈的环：生产中已照原版连同其下的环丢弃（dropped），
                // 严格模式（测试 / CI）照旧抛 E-PATH-WALL，供测试发现逐岛出墙的回归。
                WallGrouping g = cleanGroupings is not null && cleanGroupings.TryGetValue(islandIds[t], out WallGrouping? clean)
                    ? clean // 本岛没有丢弃的环：先前按同一列表求出的分组（无无上级环，与此处所建相同）
                    : WallGrouping.Build(loops, [.. wallBucket[t]], input.SplitCoarseOuter);

                // 墙环按 F_k 多边形整块归岛（孔环随其外轮廓环同岛同圈），岛里最小圈的环全成根，其中有轮廓型。
                // 例外是顶面填充替代内墙逐环删去了该圈的轮廓环、留下孔环，其无上级的环在生产中已丢弃：这时不报错，岛的代表点改取首组根环（Representative）。
                if (g.OuterContourGroup(loops) < 0 && !(dropped is { Count: > 0 } && lenient))
                {
                    throw LayerPathPlanner.WallFailure("island " + Fmt(islandIds[t]) + " has walls but no contour-type outer wall");
                }

                groupings[t] = g;
            }
        }

        var wallOrder = new int[islandIds.Length][];
        var reversedLines = new HashSet<int>();
        if (arachne is not null)
        {
            var perIsland = new List<int>[islandIds.Length];
            for (int t = 0; t < islandIds.Length; t++)
            {
                perIsland[t] = [];
            }

            foreach (int e in arachne)
            {
                int island = e >= 0 ? loops[e].Island : lines[~e].Island;
                perIsland[posOf[island]].Add(e);
            }

            for (int t = 0; t < islandIds.Length; t++)
            {
                wallOrder[t] = [.. perIsland[t]];
            }
        }
        else
        {
            // 墙环次序照原版 traverse_loops：每层从物体坐标原点（实例中心）起串接；细墙线与顶层轮廓环一起串接。
            Point2 origin = input.Origin ?? input.Start;
            var thinBucket = new List<int>[islandIds.Length];
            for (int t = 0; t < islandIds.Length; t++)
            {
                thinBucket[t] = [];
            }

            for (int j = 0; j < lines.Count; j++)
            {
                if (lines[j].ThinWall)
                {
                    thinBucket[posOf[lines[j].Island]].Add(~j);
                }
            }

            for (int a = 0; a < loops.Length; a++)
            {
                if (loops[a].ThinWall)
                {
                    thinBucket[posOf[loops[a].Island]].Add(a);
                }
            }

            for (int t = 0; t < islandIds.Length; t++)
            {
                // 按原版嵌套找不到上级的环照原版不打印，分割墙去外墙类除外。
                var unparented = input.SplitCoarseOuter ? null : new List<int>();
                wallOrder[t] = wallBucket[t].Count > 0 || thinBucket[t].Count > 0
                    ? WallTraversal.Order(loops, lines, wallBucket[t], thinBucket[t], input.Walls.Order.Sequence, origin, reversedLines, unparented)
                    : [];
                if (unparented is { Count: > 0 })
                {
                    Count(input, unparented);
                }
            }
        }

        // 悬空墙最后打印：按完整组（生墙批次、面）分区，在 Select 之前。
        IReadOnlySet<int>? afterInfill = DeferPartition(loops, lines, wallOrder, !lenient);
        var plan = new RegionPlan { Input = input, IslandIds = islandIds, Groupings = groupings, Walls = wallBucket, Fills = fillBucket, Extras = extraBucket, WallOrder = wallOrder, ReversedLines = reversedLines, AfterInfill = afterInfill };
        return input.WallSelect == WallSelection.All ? plan : Select(plan);
    }

    /// <summary>按用途耗材拆块时只留本块的墙：墙组与墙环次序按全部墙求出后只留选中的一类（原版外墙、内墙耗材不同时拆成外墙、内墙两份，各自保持原次序）；悬垂额外外墙归外墙。没有选中路径的岛去掉。</summary>
    private static RegionPlan Select(RegionPlan plan)
    {
        RegionOrderInput input = plan.Input;
        bool outer = input.WallSelect is WallSelection.Outer or WallSelection.OuterThenInner;
        ReadOnlySpan<WallLoop> loops = input.Walls.Loops;
        IReadOnlyList<WallLine> lines = input.Walls.Lines;
        var keep = new List<int>();
        bool rings = input.WallSelect == WallSelection.Rings;
        for (int t = 0; t < plan.IslandIds.Length; t++)
        {
            var order = new List<int>(plan.WallOrder[t].Length);
            if (rings)
            {
                // 墙圈分组：按实体选；按类拆时先外墙一类、再内墙一类，各自保持原次序。
                Func<int, bool> keepWall = input.WallKeep!;
                for (int pass = input.ClassSplit ? 0 : 2; pass < (input.ClassSplit ? 2 : 3); pass++)
                {
                    foreach (int e in plan.WallOrder[t])
                    {
                        bool isOuter = e >= 0 ? loops[e].WallIndex == 1 : lines[~e].Role == ExtrusionRole.OuterWall;
                        if ((pass == 2 || isOuter == (pass == 0)) && keepWall(e))
                        {
                            order.Add(e);
                        }
                    }
                }

                plan.WallOrder[t] = [.. order];
                if (plan.Extras is not null && !input.KeepExtras)
                {
                    plan.Extras[t] = [];
                }

                if (order.Count > 0 || plan.Fills[t].Count > 0 || plan.Extras?[t].Count > 0)
                {
                    keep.Add(t);
                }

                continue;
            }

            foreach (int e in plan.WallOrder[t])
            {
                bool isOuter = e >= 0 ? loops[e].WallIndex == 1 : lines[~e].Role == ExtrusionRole.OuterWall;
                if (input.WallSelect != WallSelection.None && isOuter == outer)
                {
                    order.Add(e);
                }
            }

            if (input.WallSelect == WallSelection.OuterThenInner)
            {
                foreach (int e in plan.WallOrder[t])
                {
                    if (!(e >= 0 ? loops[e].WallIndex == 1 : lines[~e].Role == ExtrusionRole.OuterWall))
                    {
                        order.Add(e);
                    }
                }
            }

            plan.WallOrder[t] = [.. order];
            if (plan.Extras is not null && !outer)
            {
                plan.Extras[t] = [];
            }

            if (order.Count > 0 || plan.Fills[t].Count > 0 || plan.Extras?[t].Count > 0)
            {
                keep.Add(t);
            }
        }

        if (keep.Count == plan.IslandIds.Length)
        {
            return plan;
        }

        return new RegionPlan
        {
            Input = input,
            IslandIds = [.. keep.ConvertAll(t => plan.IslandIds[t])],
            Groupings = [.. keep.ConvertAll(t => plan.Groupings[t])],
            Walls = [.. keep.ConvertAll(t => plan.Walls[t])],
            Fills = [.. keep.ConvertAll(t => plan.Fills[t])],
            Extras = plan.Extras is null ? null : [.. keep.ConvertAll(t => plan.Extras[t])],
            WallOrder = [.. keep.ConvertAll(t => plan.WallOrder[t])],
            ReversedLines = plan.ReversedLines,
            AfterInfill = plan.AfterInfill,
        };
    }

    /// <summary>
    /// 悬空墙最后打印的分区（照 OrcaSlicer PerimeterGenerator.cpp：stable_partition 非悬空项在前，悬空环按 inset_idx 降序 stable_sort）：
    /// 每岛按 <see cref="DeferGroup"/> 把次序分组，每组只在自己占的位置里重排。返回填充之后打的墙环；区域没有分组（开关为 0）时为 null。
    /// 归属必须全有或全无：<paramref name="strict"/> 时缺了就抛内部错误（测试 / CI），生产中缺分组的项不参加分区。
    /// </summary>
    internal static IReadOnlySet<int>? DeferPartition(ReadOnlySpan<WallLoop> loops, IReadOnlyList<WallLine> lines, int[][] wallOrder, bool strict)
    {
        int with = 0, without = 0;
        foreach (WallLoop l in loops)
        {
            _ = l.DeferGroup is null ? without++ : with++;
        }

        foreach (WallLine w in lines)
        {
            _ = w.DeferGroup is null ? without++ : with++;
        }

        if (with == 0)
        {
            return null;
        }

        if (without > 0 && strict)
        {
            throw LayerPathPlanner.WallFailure("unsupported_wall_last groups missing on " + Fmt(without) + " of " + Fmt(with + without) + " walls (D-WAL-003)");
        }

        var after = new HashSet<int>();
        for (int a = 0; a < loops.Length; a++)
        {
            if (loops[a].Defer == DeferKind.AfterInfill)
            {
                after.Add(a);
            }
        }

        WallLoop[] all = loops.ToArray();
        foreach (int[] order in wallOrder)
        {
            var groups = new Dictionary<DeferGroup, List<int>>();
            var keys = new List<DeferGroup>();
            for (int i = 0; i < order.Length; i++)
            {
                int e = order[i];
                DeferGroup? g = e >= 0 ? all[e].DeferGroup : lines[~e].DeferGroup;
                if (g is not { } key)
                {
                    continue;
                }

                if (!groups.TryGetValue(key, out List<int>? pos))
                {
                    pos = [];
                    groups.Add(key, pos);
                    keys.Add(key);
                }

                pos.Add(i);
            }

            foreach (DeferGroup key in keys)
            {
                List<int> pos = groups[key];
                var kept = new List<int>(pos.Count);
                var deferred = new List<int>();
                foreach (int i in pos)
                {
                    int e = order[i];
                    (e >= 0 && all[e].Defer != DeferKind.None ? deferred : kept).Add(e);
                }

                if (deferred.Count == 0)
                {
                    continue;
                }

                Collections.StableSort.Sort(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(deferred), Comparer<int>.Create((x, y) => all[y].WallIndex.CompareTo(all[x].WallIndex)));
                kept.AddRange(deferred);
                for (int k = 0; k < pos.Count; k++)
                {
                    order[pos[k]] = kept[k];
                }
            }
        }

        return after.Count == 0 ? null : after;
    }

    /// <summary>对一个区域排序，路径按打印先后追加到 <paramref name="output"/>（单区域、岛按贪心；岛级路线之外的调用口）。</summary>
    public void Order(RegionOrderInput input, List<ExtrusionPath> output)
    {
        ArgumentNullException.ThrowIfNull(output);
        RegionPlan plan = Prepare(input);
        ReadOnlySpan<WallLoop> loops = input.Walls.Loops;
        ReadOnlySpan<InfillPath> paths = input.Infill.Paths;

        _islandPick.Reset(plan.IslandIds.Length);
        for (int t = 0; t < plan.IslandIds.Length; t++)
        {
            Point2 r = Representative(plan, t);

            _islandPick.Add(r, t, plan.IslandIds[t], 0);
        }

        // 岛序：从 P_inst 起，当前点更新为岛的实际出口。
        Point2 cur = input.Start;
        while (_islandPick.Pick(cur, out int island, out _, out _))
        {
            Tick();
            _islandPick.Kill(island);
            // 熨烫在岛内最后〔照 Lix GCode.cpp〕。
            var fills = new List<int>();
            var ironing = new List<int>();
            foreach (int f in plan.Fills[island])
            {
                (paths[f].Role == ExtrusionRole.Ironing ? ironing : fills).Add(f);
            }

            if (plan.InfillFirst)
            {
                cur = EmitFills(input, fills, cur, output, island);
                cur = EmitWalls(plan, island, cur, output);
            }
            else
            {
                cur = EmitWalls(plan, island, cur, output, null, WallPass.Main);
                cur = EmitFills(input, fills, cur, output, island);
                if (plan.AfterInfill is not null)
                {
                    // 填充之后打的悬空环；擦嘴支撑先记首遍各墙。
                    SliceWalls? deferred = input.Walls.Seam.WipeInward && !input.Walls.Spiral ? new SliceWalls { Support = new WipeSupportBuilder() } : null;
                    if (deferred is not null)
                    {
                        EmitWalls(plan, island, cur, output, deferred, WallPass.PrefillOnly);
                    }

                    cur = EmitWalls(plan, island, cur, output, deferred, WallPass.Deferred);
                }
            }

            if (ironing.Count > 0)
            {
                cur = EmitFills(input, ironing, cur, output, island);
            }
        }
    }

    /// <summary>
    /// 一个区域在一个 lslice 内共用的擦嘴材料（原版 extrude_perimeters 对岛内每个区域建一份 WipeInwardSupport）：
    /// <see cref="Support"/> 为本区域本 lslice 此前已写出的墙线（<c>wipe_inward</c>），<see cref="Islands"/> 为归入本 lslice 的区域岛号（<c>wipe_before_external_loop</c> 的邻墙范围）。
    /// 两个开关都关时不建（<see cref="SliceWallsOf"/> 返回 null）。
    /// </summary>
    internal sealed class SliceWalls
    {
        public WipeSupportBuilder? Support { get; init; }

        public int[]? Islands { get; init; }
    }

    /// <summary>区域 plan 在 lslice <paramref name="ls"/> 内的 <see cref="SliceWalls"/>；<paramref name="sliceOf"/> 为各岛所属 lslice；两个开关都关时返回 null。</summary>
    internal static SliceWalls? SliceWallsOf(RegionPlan plan, int[] sliceOf, int ls)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(sliceOf);
        RegionWalls walls = plan.Input.Walls;
        bool inward = walls.Seam.WipeInward && !walls.Spiral;
        if (!inward && !walls.Seam.BeforeExternalLoop)
        {
            return null;
        }

        int[]? islands = null;
        if (walls.Seam.BeforeExternalLoop)
        {
            var ids = new List<int>();
            for (int t = 0; t < sliceOf.Length; t++)
            {
                if (sliceOf[t] == ls)
                {
                    ids.Add(plan.IslandIds[t]);
                }
            }

            islands = [.. ids];
        }

        return new SliceWalls { Support = inward ? new WipeSupportBuilder() : null, Islands = islands };
    }

    /// <summary>一个岛的墙：悬垂额外外墙在前（按生成次序），再按 <see cref="RegionPlan.WallOrder"/>。返回出口。<paramref name="slice"/> 为共用的擦嘴材料；为 null 时只看本区域岛。</summary>
    public Point2 EmitWalls(RegionPlan plan, int t, Point2 cur, List<ExtrusionPath> output, SliceWalls? slice = null) => EmitWalls(plan, t, cur, output, slice, WallPass.All);

    /// <summary>同上，按 <paramref name="pass"/> 只出一部分墙（悬空墙最后打印）。</summary>
    internal Point2 EmitWalls(RegionPlan plan, int t, Point2 cur, List<ExtrusionPath> output, SliceWalls? slice, WallPass pass)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(output);
        RegionOrderInput input = plan.Input;
        ReadOnlySpan<WallLoop> loops = input.Walls.Loops;
        WipeSupportBuilder? support = slice is not null ? slice.Support
            : input.Walls.Seam.WipeInward && !input.Walls.Spiral ? new WipeSupportBuilder() : null;
        int[]? sliceIslands = slice?.Islands;

        IReadOnlySet<int>? after = plan.AfterInfill;
        bool prefill = pass == WallPass.PrefillOnly;

        // 悬垂额外外墙排在本岛墙之前、按生成次序（原版放在本岛墙集合之前）。填充之后那一遍不打。
        if (pass != WallPass.Deferred && plan.Extras?[t] is List<int> extras)
        {
            foreach (int e in extras)
            {
                if (!prefill)
                {
                    ExtrusionPath ep = OverhangPerimeterPathOf(input, input.Walls.OverhangPerimeters[e]);
                    output.Add(ep);
                    cur = ep.Points[^1];
                }

                support?.Append(input.Walls.OverhangPerimeters[e].Points, closed: false, inner: false);
            }
        }

        // 墙环按 traverse_loops 的次序逐个输出：写出时不再排序，只按当前位置放接缝。
        foreach (int a in plan.WallOrder[t])
        {
            Tick();
            bool waits = a >= 0 && after?.Contains(a) == true; // 原版 waits_for_infill
            if ((pass is WallPass.Main or WallPass.PrefillOnly && waits) || (pass == WallPass.Deferred && !waits))
            {
                continue;
            }

            if (prefill)
            {
                // 第二遍开头先记首遍各墙（擦嘴支撑），不出路径。
                if (a < 0)
                {
                    WallLine pl = input.Walls.Lines[~a];
                    support?.Append(pl.Points, closed: false, inner: pl.Role == ExtrusionRole.InnerWall && !AllOverhang(pl.OverhangSegments, pl.Points.Length - 1));
                }
                else if (support is not null && !input.Walls.Spiral)
                {
                    WallLoop pl = loops[a];
                    support.Append(pl.Ring, closed: true, inner: pl.Role == ExtrusionRole.InnerWall && !AllOverhang(pl.OverhangSegments, pl.Ring.Length), skip: pl.InsertedSeamVertex);
                }

                continue;
            }

            if (a < 0)
            {
                WallLine wl = input.Walls.Lines[~a];
                foreach (ExtrusionPath lp in LinePathsOf(input, wl, plan.ReversedLines.Contains(~a)))
                {
                    output.Add(lp);
                    cur = PathEndpoints.Exit(lp);
                }

                support?.Append(wl.Points, closed: false, inner: wl.Role == ExtrusionRole.InnerWall && !AllOverhang(wl.OverhangSegments, wl.Points.Length - 1));
                continue;
            }

            if (input.Walls.Spiral)
            {
                // 螺旋花瓶层（照原版）：spiral 时不用接缝放置，split_at(last_pos)；不裁环；不做斜接缝。
                ExtrusionPath sp = SpiralWallPathOf(input, loops[a], cur);
                if (IsSmallPerimeter(input, loops[a]))
                {
                    sp = sp.WithSmallPerimeter(); // 小周长墙环：螺旋层照样判（原版与螺旋无关）
                }

                output.Add(sp);
                cur = PathEndpoints.Exit(sp);
                continue;
            }

            WallLoop loop = loops[a];
            if (input.Walls.Nearest is { } nearest)
            {
                // nearest 接缝：按当前位置放接缝后输出（原版写出时 place_seam(last_pos)）。
                loop = nearest.Place(a, loop, cur);
                cur = PathEndpoints.Exit(AddWall(output, input, loop, input.NoSeamGap ? NoGap(loop) : WallSeamGap.Of(loop), a, sliceIslands));
            }
            else
            {
                cur = PathEndpoints.Exit(AddWall(output, input, loop, input.NoSeamGap ? NoGap(loop) : input.GapOf(a), a, sliceIslands)); // 原版 last_pos 为环的实际末点（含接缝间隙裁剪）
            }

            if (support is not null)
            {
                bool allOverhang = AllOverhang(loop.OverhangSegments, loop.Ring.Length);
                if (loop.Role == ExtrusionRole.OuterWall && !allOverhang && support.Snapshot(loop.SegmentWidths is { } sw ? sw[loop.SeamIndex] : loop.WidthNm) is { } snap)
                {
                    output[^1] = output[^1].WithWipeSupport(snap); // 只看此前写出的墙：本环与其后的墙不算（原版先写出再 append）
                }

                support.Append(loop.Ring, closed: true, inner: loop.Role == ExtrusionRole.InnerWall && !allOverhang, skip: loop.InsertedSeamVertex);
            }
        }

        return cur;
    }

    /// <summary>一个区域在一个岛内的填充：按填充集合从当前点串接（<see cref="FillChain"/>）。<paramref name="fills"/> 为该区域路径的列表下标；同一 lslice 内该区域的几个岛一并传入。</summary>
    public Point2 EmitFills(RegionOrderInput input, IReadOnlyList<int> fills, Point2 cur, List<ExtrusionPath> output, int island = -1)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        Tick();
        return FillChain.Emit(input.Infill, fills, cur, (p, pts) => output.Add(InfillPathOf(input, p, pts, island: island)));
    }

    /// <summary>
    /// 几个区域的填充一起串接（同一组填充参数归到第一个区域，<see cref="FillChain.Emit(IReadOnlyList{ValueTuple{RegionInfill, IReadOnlyList{int}}}, Point2, Action{int, int, Point2[]})"/>）。
    /// 路径仍按各自区域的输入转换（区域配置表项、线宽等不变）。返回出口。
    /// </summary>
    public Point2 EmitFills(IReadOnlyList<(RegionOrderInput Input, IReadOnlyList<int> Fills)> sources, Point2 cur, List<ExtrusionPath> output, PathSource? owner = null, int island = -1)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(output);
        Tick();
        var infills = new (RegionInfill, IReadOnlyList<int>)[sources.Count];
        for (int k = 0; k < infills.Length; k++)
        {
            infills[k] = (sources[k].Input.Infill, sources[k].Fills);
        }

        return FillChain.Emit(infills, cur, (k, p, pts) => output.Add(InfillPathOf(sources[k].Input, p, pts, owner, island)));
    }

    /// <summary>
    /// 墙环 → <see cref="ExtrusionPath"/>。墙不反向：从接缝进入，按环走向。不缩短（g = 0）：<c>Ring</c> 旋转到接缝、不重复首点、闭合。
    /// 带接缝间隙：<c>Closed = false</c>，<c>Points</c> = 接缝 … 环顶点 … 停止点（与前一顶点重合时不重复），<c>Attributes.LoopWithGap = true</c>。间隙字段经 <see
    /// cref="WallSeamGap.Of"/> 读取。
    /// </summary>
    /// <summary>输出一条墙环，返回最后一条路径。启用斜接缝的环按 <see cref="ScarfLoop"/> 切成起始段、平段、结束段，接缝间隙改作斜坡裁剪量；其余同 <see cref="WallPathOf(RegionOrderInput,
    /// WallLoop, WallSeamGap, int)"/>。</summary>
    private static ExtrusionPath AddWall(List<ExtrusionPath> output, RegionOrderInput input, WallLoop loop, WallSeamGap gap, int loopIndex, int[]? sliceIslands)
    {
        int first = output.Count;
        ExtrusionPath last = AddWallPieces(output, input, loop, gap, loopIndex, sliceIslands);
        if (!IsSmallPerimeter(input, loop))
        {
            return last;
        }

        // 小周长墙环：整环各段都标（斜接缝段、变线宽段一并），速度由写出器按角色取（原版对环内每条路径 speed_for_path）。
        for (int t = first; t < output.Count; t++)
        {
            output[t] = output[t].WithSmallPerimeter();
        }

        return output[^1];
    }

    /// <summary>
    /// 小周长墙环（照原版 <c>loop.length() &lt;= SMALL_PERIMETER_LENGTH(threshold)</c>）：环长取整环（含闭合边、裁接缝间隙前），
    /// 逐边 binary64 欧氏长度相加；阈值按环的角色取外墙头 / 内墙头的元素，为 0 时不起作用。
    /// </summary>
    private static bool IsSmallPerimeter(RegionOrderInput input, WallLoop loop)
    {
        double limit = loop.Role == ExtrusionRole.InnerWall ? input.Walls.SmallPerimeterInnerLengthNm : input.Walls.SmallPerimeterLengthNm;
        if (limit <= 0)
        {
            return false;
        }

        ReadOnlySpan<Point2> ring = loop.Ring;
        double length = 0;
        for (int t = 0; t < ring.Length; t++)
        {
            Point2 a = ring[t];
            Point2 b = ring[(t + 1) % ring.Length];
            double dx = (double)b.X - a.X;
            double dy = (double)b.Y - a.Y;
            length += Math.Sqrt(dx * dx + dy * dy);
        }

        return length <= limit;
    }

    private static ExtrusionPath AddWallPieces(List<ExtrusionPath> output, RegionOrderInput input, WallLoop loop, WallSeamGap gap, int loopIndex, int[]? sliceIslands)
    {
        int first = output.Count;
        if (input.Walls.Scarf is { } scarf && !input.NoScarf)
        {
            ReadOnlySpan<Point2> ring = loop.Ring;
            int n = ring.Length;
            var pts = new Point2[n];
            bool[]? flags = loop.OverhangSegments is null ? null : new bool[n];
            for (int t = 0; t < n; t++)
            {
                pts[t] = ring[(loop.SeamIndex + t) % n];
                if (flags is not null)
                {
                    flags[t] = loop.OverhangSegments![(loop.SeamIndex + t) % n];
                }
            }

            if (ScarfLoop.Enabled(scarf, loop, input.FirstLayer, pts))
            {
                // 闭合细墙环（变线宽）按逐段线宽出斜坡（原版 ExtrusionLoopSloped 取环内各路径，斜坡段沿用本路径线宽）。
                long[]? segWidths = null;
                if (loop.SegmentWidths is { } sw)
                {
                    segWidths = new long[n];
                    for (int t = 0; t < n; t++)
                    {
                        segWidths[t] = sw[(loop.SeamIndex + t) % n];
                    }
                }

                List<ExtrusionPath> pieces = ScarfLoop.Build(scarf, pts, flags, loop.WidthNm, WallHeightOf(input, loop.WallIndex == 1), loop.Role, input.FirstLayer, input.Source, WallLowerOf(input, loop.WallIndex == 1),
                    segWidths, new PathAttributes(0, NarrowVariable: loop.ThinWall), input.CurledBelow);
                if (pieces.Count > 0)
                {
                    pieces[^1] = pieces[^1].WithLoopEnd(loop.Kind); // 环尾内移用（wipe_on_loops，LoopInwardMove）
                    output.AddRange(pieces);
                    MarkBeforeExternal(output, first, input, loop, pts[^1], sliceIslands); // 斜接缝环不裁接缝间隙，末点为环的最后一个顶点
                    return output[^1];
                }
            }
        }

        ExtrusionPath wp = WallPathOf(input, loop, gap, loopIndex);
        if (loop.SegmentWidths is { } widths)
        {
            List<ExtrusionPath> pieces = SplitByWidth(wp, loop, gap, widths);
            if (pieces.Count > 1)
            {
                // 变线宽墙环（Arachne 闭合墙、闭合细墙环）：擦嘴按整环的口径（越过间隙到接缝、再沿环向前；原版 extrude_loop 的 m_wipe.update_path 取整环各段），不只沿最后一段。
                ExtrusionPath last = pieces[^1];
                pieces[^1] = WithWidth(last, last.Points.ToArray(), false, last.WidthNm, last.OverhangSegments, wp.Points.ToArray());
            }

            pieces[^1] = pieces[^1].WithLoopEnd(loop.Kind);
            output.AddRange(pieces);
            MarkBeforeExternal(output, first, input, loop, LoopNext(loop, wp), sliceIslands);
            return output[^1];
        }

        wp = wp.WithLoopEnd(loop.Kind);
        output.Add(wp);
        MarkBeforeExternal(output, first, input, loop, LoopNext(loop, wp), sliceIslands);
        return output[^1];
    }

    /// <summary>逐段 Overhang wall 标记全为真（<paramref name="count"/> 段）；没有标记时为假。</summary>
    private static bool AllOverhang(IReadOnlyList<bool>? flags, int count)
    {
        if (flags is null || count <= 0)
        {
            return false;
        }

        for (int t = 0; t < count; t++)
        {
            if (!flags[t])
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>一个区域一个岛内已写出的墙线（原版 WipeInwardSupport::append）：每条墙写出后追加其全部线段（闭合环含闭合边）；墙内有内墙段（不是 Overhang wall 的内墙）时同时记入内墙线。</summary>
    internal sealed class WipeSupportBuilder
    {
        private readonly List<WipeLine> _printed = [];
        private readonly List<WipeLine> _inner = [];

        /// <summary>
        /// 追加一条墙的线段；闭合环跳过放接缝时插入的点 <paramref name="skip"/>（−1 不跳），即按原版未拆的环取线段：从环的首点起，含闭合边。
        /// </summary>
        public void Append(ReadOnlySpan<Point2> pts, bool closed, bool inner, int skip = -1)
        {
            if (closed && skip >= 0 && pts.Length > 3)
            {
                var kept = new Point2[pts.Length - 1];
                pts[..skip].CopyTo(kept);
                pts[(skip + 1)..].CopyTo(kept.AsSpan(skip));
                Append(kept, closed, inner);
                return;
            }

            int n = pts.Length;
            int segments = closed ? n : n - 1;
            for (int t = 0; t < segments; t++)
            {
                var line = new WipeLine(pts[t], pts[(t + 1) % n]);
                _printed.Add(line);
                if (inner)
                {
                    _inner.Add(line);
                }
            }
        }

        /// <summary>此刻的支撑；还没有内墙线时为 null（原版 <c>inner_lines.empty()</c> 不内收）。</summary>
        public WipeInwardSupport? Snapshot(long frontWidthNm) =>
            _inner.Count == 0 ? null : new WipeInwardSupport(_printed, _printed.Count, _inner, _inner.Count, frontWidthNm);
    }

    /// <summary>原版 extrude_loop 的 <c>next_point</c>：裁接缝间隙后环的末点，与接缝点重合（闭合、无间隙）时取倒数第二点。</summary>
    private static Point2 LoopNext(WallLoop loop, ExtrusionPath wp)
    {
        ReadOnlySpan<Point2> ring = loop.Ring;
        ReadOnlySpan<Point2> pts = wp.Points;
        if (wp.Closed || pts.Length < 2)
        {
            return ring[(loop.SeamIndex + ring.Length - 1) % ring.Length];
        }

        return pts[^1] == pts[0] ? pts[^2] : pts[^1];
    }

    /// <summary>
    /// 外墙环接缝前的内侧点（<c>wipe_before_external_loop</c>）：开关为 1、环的第一段为外墙（不是 Overhang wall）、本区域在本 lslice 内的墙
    /// （原版 region_perimeters；<paramref name="sliceIslands"/> 为其区域岛号，null 时只取本区域岛）多于一条时，按 <see cref="GCode.LoopInwardMove.BeforeExternal"/> 求点，
    /// 记在环的第一条路径上；喷嘴取出外墙头的喷嘴直径。
    /// </summary>
    private static void MarkBeforeExternal(List<ExtrusionPath> output, int first, RegionOrderInput input, WallLoop loop, Point2 next, int[]? sliceIslands)
    {
        RegionWalls walls = input.Walls;
        if (!walls.Seam.BeforeExternalLoop || loop.Role != ExtrusionRole.OuterWall || first >= output.Count)
        {
            return;
        }

        ReadOnlySpan<Point2> ring = loop.Ring;
        int n = ring.Length;
        if (n < 2 || (loop.OverhangSegments is { } flags && flags[loop.SeamIndex]))
        {
            return;
        }

        var neighbors = new List<Point2[]>();
        foreach (WallLoop other in walls.Loops)
        {
            if (InSlice(other.Island, loop.Island, sliceIslands))
            {
                ReadOnlySpan<Point2> r = other.Ring;
                neighbors.Add([.. r, r[0]]);
            }
        }

        foreach (WallLine line in walls.Lines)
        {
            if (InSlice(line.Island, loop.Island, sliceIslands))
            {
                neighbors.Add(line.Points.ToArray());
            }
        }

        foreach (WallOverhangPerimeter e in walls.OverhangPerimeters)
        {
            if (InSlice(e.Island, loop.Island, sliceIslands))
            {
                neighbors.Add(e.Points);
            }
        }

        if (neighbors.Count < 2)
        {
            return;
        }

        Int128 area2 = 0;
        for (int t = 0; t < n; t++)
        {
            Point2 u = ring[t];
            Point2 v = ring[(t + 1) % n];
            area2 += ((Int128)u.X * v.Y) - ((Int128)v.X * u.Y);
        }

        long width = loop.SegmentWidths is { } sw ? sw[loop.SeamIndex] : loop.WidthNm;
        Point2 seam = ring[loop.SeamIndex];
        if (GCode.LoopInwardMove.BeforeExternal(seam, ring[(loop.SeamIndex + 1) % n], next, width, walls.Seam.ArmNm, area2 > 0, loop.Kind == LoopKind.Hole, neighbors) is Point2 from)
        {
            output[first] = output[first].WithBeforeExternal(from, seam);
        }
    }

    /// <summary>岛 <paramref name="island"/> 与 <paramref name="own"/> 同属一个 lslice（<paramref name="sliceIslands"/> 为 null 时只认同岛）。</summary>
    private static bool InSlice(int island, int own, int[]? sliceIslands) =>
        sliceIslands is null ? island == own : Array.IndexOf(sliceIslands, island) >= 0;

    /// <summary>
    /// 把变线宽墙环的整条路径（旋转到接缝、可能按接缝间隙缩短）按逐段线宽切成多条定宽路径：相邻段线宽相同者合成一条，各条为开放路径，
    /// 首尾相接；整环且只有一种线宽时返回原路径。逐段 Overhang wall 标记随段切分。
    /// </summary>
    private static List<ExtrusionPath> SplitByWidth(ExtrusionPath whole, WallLoop loop, WallSeamGap gap, IReadOnlyList<long> widths)
    {
        ReadOnlySpan<Point2> pts = whole.Points;
        int n = loop.Ring.Length;
        int segCount = whole.Closed ? pts.Length : pts.Length - 1;
        var segWidth = new long[segCount];
        for (int t = 0; t < segCount; t++)
        {
            int ringSeg = !gap.IsShortened || t < segCount - 1 || pts[^1] == loop.Ring[(loop.SeamIndex + t + 1) % n] ? (loop.SeamIndex + t) % n : gap.PrintEndIndex;
            segWidth[t] = widths[ringSeg];
        }

        bool uniform = true;
        for (int t = 1; t < segCount; t++)
        {
            uniform &= segWidth[t] == segWidth[0];
        }

        if (uniform)
        {
            return [WithWidth(whole, [.. pts], whole.Closed, segWidth[0], whole.OverhangSegments)];
        }

        var result = new List<ExtrusionPath>();
        int start = 0;
        for (int t = 1; t <= segCount; t++)
        {
            if (t == segCount || segWidth[t] != segWidth[start])
            {
                var piece = new Point2[t - start + 1];
                for (int k = start; k <= t; k++)
                {
                    piece[k - start] = pts[k % pts.Length];
                }

                bool[]? flags = null;
                if (whole.OverhangSegments is { } of)
                {
                    flags = new bool[t - start];
                    for (int k = start; k < t; k++)
                    {
                        flags[k - start] = of[k];
                    }
                }

                result.Add(WithWidth(whole, piece, false, segWidth[start], flags));
                start = t;
            }
        }

        return result;
    }

    private static ExtrusionPath WithWidth(ExtrusionPath p, Point2[] points, bool closed, long widthNm, IReadOnlyList<bool>? flags, Point2[]? wipe = null) =>
        new(points, closed, widthNm, p.HeightNm, p.Role, p.FirstLayer, p.Attributes, p.Source)
        {
            OverhangSegments = flags,
            LowerOutline = p.LowerOutline,
            CurledBelow = p.CurledBelow,
            VariableWidth = true,
            ScarfWipe = wipe,
            SmallPerimeter = p.SmallPerimeter,
            Arcs = p.Arcs,
        };

    private static List<ExtrusionPath> LinePathsOf(RegionOrderInput input, WallLine line, bool reversed = false)
    {
        ReadOnlySpan<Point2> pts = line.Points;
        ReadOnlySpan<long> w = line.SegmentWidths;
        if (reversed)
        {
            // 串接时反向的细墙线（照原版 traverse_loops 的 reverse）：点序与逐段线宽一并倒转。
            Point2[] rp = pts.ToArray();
            long[] rw = w.ToArray();
            Array.Reverse(rp);
            Array.Reverse(rw);
            pts = rp;
            w = rw;
        }

        var result = new List<ExtrusionPath>();
        int start = 0;
        for (int t = 1; t <= w.Length; t++)
        {
            if (t == w.Length || w[t] != w[start])
            {
                Point2[] piece = pts.Slice(start, t - start + 1).ToArray();
                bool[]? flags = null;
                if (line.OverhangSegments is { } of)
                {
                    flags = new bool[t - start];
                    for (int k = start; k < t; k++)
                    {
                        flags[k - start] = of[k];
                    }
                }

                result.Add(new ExtrusionPath(piece, false, w[start], WallHeightOf(input, line.Role == ExtrusionRole.OuterWall), line.Role, input.FirstLayer, line.ThinWall ? new PathAttributes(0, NarrowVariable: true) : default, input.Source)
                {
                    OverhangSegments = flags,
                    LowerOutline = WallLowerOf(input, line.Role == ExtrusionRole.OuterWall),
                    CurledBelow = input.CurledBelow,
                    VariableWidth = true,
                    WipeTrail = t == w.Length && start > 0 ? pts.ToArray() : null, // 多段时最后一段带整条墙线（原版 ExtrusionMultiPath 擦嘴路径为整条）
                    Arcs = line.Arcs,
                });
                start = t;
            }
        }

        return result;
    }

    /// <summary>岛的代表点：外轮廓组根环的接缝（没有轮廓型根组时取首组根环）；没有墙组时取首条变线宽开放线的首点，再没有时取首条填充的首点。</summary>
    internal static Point2 Representative(RegionPlan plan, int t)
    {
        ReadOnlySpan<WallLoop> loops = plan.Input.Walls.Loops;
        if (plan.Groupings[t] is WallGrouping g)
        {
            int outer = g.OuterContourGroup(loops);
            WallLoop root = loops[g.Roots[outer >= 0 ? outer : 0]]; // 没有轮廓型根组只在生产中有无上级环时出现（Prepare）
            return root.Ring[root.SeamIndex];
        }

        foreach (int e in plan.WallOrder[t])
        {
            return e >= 0 ? loops[e].Ring[loops[e].SeamIndex]
                : plan.ReversedLines.Contains(~e) ? plan.Input.Walls.Lines[~e].Points[^1] : plan.Input.Walls.Lines[~e].Points[0];
        }

        if (plan.Fills[t].Count == 0 && plan.Extras?[t] is [int x, ..])
        {
            return plan.Input.Walls.OverhangPerimeters[x].Points[0];
        }

        return plan.Input.Infill.Paths[plan.Fills[t][0]].Points[0];
    }

    /// <summary>螺旋层的墙环 → 闭合路径：从当前点在环上的最近点进入（<see cref="LoopEntry.SplitAt"/>），不留接缝间隙；逐段 Overhang wall 标记随进入点旋转，插入的进入点所在边的标记分给首末两段。</summary>
    private static ExtrusionPath SpiralWallPathOf(RegionOrderInput input, WallLoop loop, Point2 cur)
    {
        Point2[] pts = LoopEntry.SplitAt(loop.Ring, cur);
        return new ExtrusionPath(pts, true, loop.WidthNm, WallHeightOf(input, loop.WallIndex == 1), loop.Role, input.FirstLayer, default, input.Source)
        {
            OverhangSegments = RotatedFlags(loop.Ring, pts, loop.OverhangSegments),
            LowerOutline = WallLowerOf(input, loop.WallIndex == 1),
            CurledBelow = input.CurledBelow,
            SpiralGapNm = loop.SeamGapNm,
            SpiralRing = loop.Ring.ToArray(),
            SpiralRingFlags = loop.OverhangSegments,
        };
    }

    /// <summary>螺旋层写出时按写出器的实际位置重新进入闭合墙路径：原版 extrude_loop 在螺旋模式下从 last_pos（上一层实际写到的位置）的最近点切开；P7 逐层独立排序拿不到它，由写出器调用。</summary>
    internal static ExtrusionPath SpiralResplit(ExtrusionPath p, Point2 cur)
    {
        ArgumentNullException.ThrowIfNull(p);
        ReadOnlySpan<Point2> ring = p.SpiralRing is { } r ? r : p.Points; // 从原环切开，不带 P7 插入的进入点（原版只切一次）
        IReadOnlyList<bool>? ringFlags = p.SpiralRing is not null ? p.SpiralRingFlags : p.OverhangSegments;
        long[]? ringZ = p.SpiralRing is not null ? p.SpiralRingZNm : p.ContourZNm; // Z 抗锯齿：原环带偏移时连偏移一起切开
        Point2[] pts;
        long[]? z = null;
        if (ringZ is not null)
        {
            (pts, z) = LoopEntry.SplitAt(ring, ringZ, cur);
        }
        else
        {
            pts = LoopEntry.SplitAt(ring, cur);
        }

        return new ExtrusionPath(pts, true, p.WidthNm, p.HeightNm, p.Role, p.FirstLayer, p.Attributes, p.Source)
        {
            OverhangSegments = ringFlags is { } of ? RotatedFlags(ring, pts, [.. of]) : null,
            LowerOutline = p.LowerOutline,
            CurledBelow = p.CurledBelow,
            SmallPerimeter = p.SmallPerimeter,
            SpiralGapNm = p.SpiralGapNm,
            SpiralRing = p.SpiralRing,
            SpiralRingFlags = p.SpiralRingFlags,
            SpiralRingZNm = p.SpiralRingZNm,
            ContourZNm = z,
        };
    }

    /// <summary>
    /// 螺旋区域的墙环在本层不按螺旋写时（<see cref="ExtrusionPath.SpiralGapNm"/>）照原版 clip_end(seam_gap) 裁接缝间隙：
    /// 闭合路径从首点起沿走向停在离首点弧长 g 之前（<see cref="SeamGap.PrintEnd"/>），得开放路径；不缩短时原样。
    /// </summary>
    internal static ExtrusionPath SpiralClip(ExtrusionPath p)
    {
        ArgumentNullException.ThrowIfNull(p);
        ReadOnlySpan<Point2> ring = p.Points;
        if (!p.Closed || p.SpiralGapNm <= 0 || ring.Length < 2)
        {
            return p;
        }

        int endIndex = SeamGap.PrintEnd(ring, 0, p.SpiralGapNm, out Point2 end);
        if (endIndex < 0)
        {
            return p;
        }

        var open = new List<Point2>(endIndex + 2);
        for (int t = 0; t <= endIndex; t++)
        {
            open.Add(ring[t]);
        }

        if (open[^1] != end)
        {
            open.Add(end);
        }

        bool[]? flags = null;
        if (p.OverhangSegments is { } of)
        {
            flags = new bool[open.Count - 1];
            for (int t = 0; t < flags.Length; t++)
            {
                flags[t] = of[Math.Min(t, endIndex)];
            }
        }

        long[]? z = null;
        if (p.ContourZNm is { } cz)
        {
            // Z 抗锯齿：保留的点带原偏移；裁停点在边 (endIndex, endIndex + 1) 上，偏移按平面位置在两端之间线性插值
            // 〔原版 Polyline3::clip_end 按三维向量插值；裁停点由平面弧长求得，与原版的三维弧长差在偏移差量级〕。
            z = new long[open.Count];
            for (int t = 0; t <= endIndex; t++)
            {
                z[t] = cz[t];
            }

            if (open.Count > endIndex + 1)
            {
                Point2 a = ring[endIndex], b = ring[(endIndex + 1) % ring.Length];
                long za = cz[endIndex], zb = cz[(endIndex + 1) % cz.Length];
                double len = Math.Sqrt(((double)(b.X - a.X) * (b.X - a.X)) + ((double)(b.Y - a.Y) * (b.Y - a.Y)));
                double f = len > 0 ? Math.Sqrt(((double)(end.X - a.X) * (end.X - a.X)) + ((double)(end.Y - a.Y) * (end.Y - a.Y))) / len : 0;
                z[^1] = za + (long)Mixed.CText.RoundHalfAway((zb - za) * f);
            }
        }

        return new ExtrusionPath([.. open], false, p.WidthNm, p.HeightNm, p.Role, p.FirstLayer, p.Attributes with { LoopWithGap = true }, p.Source)
        {
            OverhangSegments = flags,
            LowerOutline = p.LowerOutline,
            CurledBelow = p.CurledBelow,
            SmallPerimeter = p.SmallPerimeter,
            ContourZNm = z,
        };
    }

    /// <summary>逐段标记随进入点旋转；进入点插在边 (seg, seg + 1) 上时该边的标记分给首末两段。</summary>
    private static bool[]? RotatedFlags(ReadOnlySpan<Point2> ring, Point2[] pts, IReadOnlyList<bool>? of)
    {
        if (of is null)
        {
            return null;
        }

        int n = ring.Length;
        var flags = new bool[pts.Length];
        int seg = pts.Length == n ? ring.IndexOf(pts[0]) : (ring.IndexOf(pts[1]) - 1 + n) % n;
        for (int t = 0; t < flags.Length; t++)
        {
            flags[t] = pts.Length == n ? of[(seg + t) % n] : of[t == flags.Length - 1 ? seg : (seg + t) % n];
        }

        return flags;
    }

    /// <summary>不缩短的接缝间隙（Local-Z 裁分的墙环，<see cref="RegionOrderInput.NoSeamGap"/>）。</summary>
    private static WallSeamGap NoGap(WallLoop loop) => new(-1, loop.Ring[loop.SeamIndex]);

    private static ExtrusionPath WallPathOf(RegionOrderInput input, WallLoop loop, WallSeamGap gap, int loopIndex)
    {
        ReadOnlySpan<Point2> ring = loop.Ring;
        int n = ring.Length;
        if (!gap.IsShortened)
        {
            var pts = new Point2[n];
            bool[]? flags = loop.OverhangSegments is null ? null : new bool[n];
            for (int t = 0; t < n; t++)
            {
                pts[t] = ring[(loop.SeamIndex + t) % n];
                if (flags is not null)
                {
                    flags[t] = loop.OverhangSegments![(loop.SeamIndex + t) % n];
                }
            }

            return new ExtrusionPath(pts, true, loop.WidthNm, WallHeightOf(input, loop.WallIndex == 1), loop.Role, input.FirstLayer, new PathAttributes(0, NarrowVariable: loop.ThinWall), input.Source)
            {
                OverhangSegments = flags,
                LowerOutline = WallLowerOf(input, loop.WallIndex == 1),
                CurledBelow = input.CurledBelow,
                Arcs = loop.Arcs,
            };
        }

        if (gap.PrintEndIndex >= n)
        {
            throw LayerPathPlanner.StructFailure("wall loop " + Fmt(loopIndex) + " has a print end index outside the ring");
        }

        // 停止点在边 (PrintEndIndex, PrintEndIndex + 1) 上：依走向输出接缝到该边起点的全部顶点，再加停止点。
        int last = (gap.PrintEndIndex - loop.SeamIndex + n) % n;
        var open = new List<Point2>(last + 2);
        for (int t = 0; t <= last; t++)
        {
            open.Add(ring[(loop.SeamIndex + t) % n]);
        }

        if (open[^1] != gap.PrintEnd)
        {
            open.Add(gap.PrintEnd);
        }

        if (open.Count < 2)
        {
            throw LayerPathPlanner.StructFailure("wall loop " + Fmt(loopIndex) + " print path has fewer than 2 points");
        }

        // Overhang wall 标记随旋转与间隙裁剪：第 t 段落在环边 (Seam + t)；补上的停止点所在段为环边 PrintEndIndex。
        bool[]? openFlags = null;
        if (loop.OverhangSegments is { } of)
        {
            openFlags = new bool[open.Count - 1];
            for (int t = 0; t < openFlags.Length; t++)
            {
                openFlags[t] = t < last ? of[(loop.SeamIndex + t) % n] : of[gap.PrintEndIndex];
            }
        }

        return new ExtrusionPath(
            [.. open], false, loop.WidthNm, WallHeightOf(input, loop.WallIndex == 1), loop.Role, input.FirstLayer, new PathAttributes(0, LoopWithGap: true, NarrowVariable: loop.ThinWall), input.Source)
        {
            OverhangSegments = openFlags,
            LowerOutline = WallLowerOf(input, loop.WallIndex == 1),
            CurledBelow = input.CurledBelow,
            Arcs = loop.Arcs,
        };
    }

    /// <summary>墙路径属分割墙粗段顶的粗类（粗类按粗段高、粗段下一层重新生成；细墙为外墙类）。</summary>
    private static bool CoarseClass(RegionOrderInput input, bool outer) => input.SplitHeightNm > 0 && outer == input.SplitCoarseOuter;

    /// <summary>墙路径的挤出厚度：粗类取粗段高，其余取只合墙段高或层厚。</summary>
    private static long WallHeightOf(RegionOrderInput input, bool outer) => CoarseClass(input, outer) ? input.SplitHeightNm : input.WallHeight;

    /// <summary>墙路径的下一层轮廓：粗类取粗段下一层，其余取只合墙段下一层或下一层。</summary>
    private static PolygonSet? WallLowerOf(RegionOrderInput input, bool outer) =>
        CoarseClass(input, outer) ? input.SplitLowerOutline ?? input.WallLowerOutline ?? input.LowerOutline : input.WallLowerOutline ?? input.LowerOutline;

    /// <summary>悬垂额外外墙 → 开放路径：外墙角色、逐段全标 Overhang wall，写出器按 Overhang wall 段的现行口径写出。</summary>
    private static ExtrusionPath OverhangPerimeterPathOf(RegionOrderInput input, WallOverhangPerimeter e)
    {
        var flags = new bool[e.Points.Length - 1];
        Array.Fill(flags, true);
        return new ExtrusionPath(e.Points, false, e.WidthNm, WallHeightOf(input, true), ExtrusionRole.OuterWall, input.FirstLayer, default, input.Source)
        {
            OverhangSegments = flags,
            LowerOutline = WallLowerOf(input, true),
            CurledBelow = input.CurledBelow,
            Arcs = e.Arcs,
        };
    }

    private static Point2 Seam(WallLoop loop) => loop.Ring[loop.SeamIndex];

    private static ExtrusionPath InfillPathOf(RegionOrderInput input, int pathIndex, Point2[] points, PathSource? owner = null, int island = -1)
    {
        InfillPath p = input.Infill.Paths[pathIndex];
        // 圆截面（内部桥）：挤出高度 = 线宽；多层合并的稀疏填充为组高；其余为区域层厚。
        long height = p.Section == CrossSection.Circle ? p.WidthNm : p.HeightNm > 0 ? p.HeightNm : input.HeightNm;
        // 窄区与顶 / 底面同心、螺旋内收是 Arachne 变宽线，原版不夹取线宽（同细墙），厚层上可窄于层厚〔照 Lix Fill.cpp use_arachne〕。
        bool narrow = p.Pattern is InfillPattern.ConcentricInternal or InfillPattern.Concentric or InfillPattern.SpiralInset && p.WidthNm < height;
        var attributes = new PathAttributes(0, LoopWithGap: false, Section: p.Section, NarrowVariable: narrow);
        bool bridge = p.Role is ExtrusionRole.Bridge or ExtrusionRole.InternalBridge; // 原版对桥接同样按悬垂距离降速
        PathSource? source = p.Config is Slicing.RegionConfigRef member && input.Source is PathSource s ? s with { Config = member } : input.Source;
        if (owner is PathSource o && source is PathSource own && (own.Group, own.GroupLayer, own.Region) != (o.Group, o.GroupLayer, o.Region))
        {
            source = own with { FillOwner = (o.Group, o.GroupLayer, o.Region) }; // 别的区域归来的填充记归属区域
        }
        PathArcs? arcs = p.Arcs;
        if (arcs is not null && p.Closed)
        {
            // 闭合填充从入口切开（FillChain → LoopEntry.SplitAt）：入口插在圆弧链的边内、或取在链的内部点时，链在此切开、入口改为圆上的点。开放路径只反向，链正反都查。
            Point2 q = points[0];
            arcs = points.Length == p.Points.Length + 1 ? arcs.SplitAt(points[^1], points[1], ref q) : arcs.SplitAtVertex(ref q);
            points[0] = q;
        }

        return new ExtrusionPath(points, p.Closed, p.WidthNm, height, p.Role, input.FirstLayer, attributes, source)
        {
            LowerOutline = bridge ? input.LowerOutline : null,
            CurledBelow = bridge ? input.CurledBelow : null,
            Arcs = arcs,
            FillTag = new FillChainTag(p.Collection, p.Collection >= 0 && p.CollectionNoSort, (p.Closed || p.Reversible) && p.Pattern != InfillPattern.Grid, island), // Local-Z 裁分后重新串接用
        };
    }

    /// <summary>生产中照原版丢弃的墙环：各岛（闭合细墙环除外）第 k（≥ 2）圈在同岛找不到第 k − 1 圈的环，连同按 <see cref="WallGrouping"/> 挂在它下面的环（原版找不到父环的环与其子环不进
    /// traverse_loops）。没有时为 null。</summary>
    /// <param name="clean">没有丢弃环的岛（键为岛号）按该岛全部墙环求出的分组，供 <see cref="Prepare"/> 复用。</param>
    internal static HashSet<int>? UnparentedLoops(ReadOnlySpan<WallLoop> loops, out Dictionary<int, WallGrouping> clean)
    {
        clean = [];
        var byIsland = new SortedDictionary<int, List<int>>();
        for (int a = 0; a < loops.Length; a++)
        {
            if (!loops[a].ThinWall)
            {
                if (!byIsland.TryGetValue(loops[a].Island, out List<int>? list))
                {
                    list = [];
                    byIsland.Add(loops[a].Island, list);
                }

                list.Add(a);
            }
        }

        HashSet<int>? dropped = null;
        foreach ((int island, List<int> members) in byIsland)
        {
            WallGrouping g = WallGrouping.Build(loops, [.. members], orphanRoots: true);
            if (g.Orphans.Length == 0)
            {
                clean.Add(island, g);
                continue;
            }

            for (int gi = 0; gi < g.Roots.Length; gi++)
            {
                if (Array.BinarySearch(g.Orphans, g.Roots[gi]) >= 0)
                {
                    dropped ??= [];
                    dropped.UnionWith(g.Members[gi]);
                }
            }
        }

        return dropped;
    }

    private void Count(RegionOrderInput input, IEnumerable<int> loops)
    {
        _orphans ??= [];
        foreach (int a in loops)
        {
            _orphans.Add((input.Source.Group.Value, input.Source.GroupLayer, input.Source.Region, a));
        }
    }

    /// <summary>区域内出现的岛号（升序）；<paramref name="skipLoops"/> 中的墙环不计（照原版丢弃的环，岛里若只剩它们则整岛不出）。</summary>
    private static int[] DistinctIslands(ReadOnlySpan<WallLoop> loops, ReadOnlySpan<InfillPath> paths, IReadOnlyList<WallLine> lines, HashSet<int>? skipLoops = null, IReadOnlyList<WallOverhangPerimeter>? extras = null)
    {
        var all = new int[loops.Length + paths.Length + lines.Count + (extras?.Count ?? 0)];
        int n = 0;
        for (int a = 0; a < loops.Length; a++)
        {
            if (skipLoops?.Contains(a) != true)
            {
                all[n++] = loops[a].Island;
            }
        }

        for (int b = 0; b < paths.Length; b++)
        {
            all[n++] = paths[b].Island;
        }

        for (int c = 0; c < lines.Count; c++)
        {
            all[n++] = lines[c].Island;
        }

        for (int e = 0; e < (extras?.Count ?? 0); e++)
        {
            all[n++] = extras![e].Island;
        }

        all = all[..n];
        StableSort.Sort(all);
        int w = 0;
        for (int t = 0; t < all.Length; t++)
        {
            if (w == 0 || all[w - 1] != all[t])
            {
                all[w++] = all[t];
            }
        }

        return all[..w];
    }

    private void Tick()
    {
        if (++_steps >= CancelInterval)
        {
            _steps = 0;
            _ct.ThrowIfCancellationRequested();
        }
    }

    private static string Fmt(int v) => v.ToString(System.Globalization.CultureInfo.InvariantCulture);
}
