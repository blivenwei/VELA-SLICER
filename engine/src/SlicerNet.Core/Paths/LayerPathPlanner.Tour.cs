using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.Paths;

/// <summary>
/// 块内的岛级路线与访问，照参照实现自行实现（原版 GCode.cpp 的节点、路线、访问分组、访问内输出次序）：
/// <list type="number">
/// <item>节点：块内各实例（<see cref="ObjectRef"/> 升序）本耗材有内容的每个岛（lslice）一个，位置 = 岛外轮廓形心，按 1 mm 对称取整；
/// 没有岛而有支撑（或本块放其 brim）的实例记一个节点，位置 = 实例中心。</item>
/// <item>路线：从塔位置起按 <c>print_order</c> 的策略求（缺省最近邻 + 2-opt + 去交叉，<see cref="OrderingStrategies.OrderPointsWithStrategy"/>），整体倒序。</item>
/// <item>访问：路线上连续属于同一实例的节点为一次访问，每次访问一个片段；同一实例在一块内可有多个片段。</item>
/// <item>首次访问先放 brim（另成片段）与支撑；各岛依次：非"先填充"区域的墙 → 各区域填充 → "先填充"区域的墙。</item>
/// </list>
/// 块首的当前点暂取路线首节点（塔 / 上一块出口在 P7t 之后才知道）。
/// </summary>
public static partial class LayerPathPlanner
{
    /// <summary>一次访问：实例（块内实例表下标）、访问的岛（lslice 下标，路线次序）、是否首次访问。</summary>
    private readonly record struct Visit(int Owner, List<int> Slices, bool First);

    /// <summary>块内一个区域项的排序材料与各岛所属 lslice。</summary>
    private sealed class RegionWork(InstanceOrderer.RegionPlan plan, int[] sliceOf, bool overridden, RegionDescriptor descriptor)
    {
        public InstanceOrderer.RegionPlan Plan { get; } = plan;

        public RegionDescriptor Descriptor { get; } = descriptor;

        /// <summary>各填充路径（<see cref="RegionOrderInput.Infill"/> 下标）归哪个区域项打印（<see cref="OwnerWork.Regions"/>
        /// 下标）：同一组填充参数归本实例本层第一个有该组的区域项；null 为全部归本区域项。</summary>
        public int[]? FillOwner { get; set; }

        /// <summary>各填充路径在所归区域项内的子区域序号（墙组成员各是原版的一个打印区域）：区域项内按子区域升序逐个输出、子区域内串接；null 为不分子区域。</summary>
        public int[]? FillSub { get; set; }

        /// <summary>岛（<see cref="InstanceOrderer.RegionPlan.IslandIds"/> 下标）→ lslice 下标。</summary>
        public int[] SliceOf { get; } = sliceOf;

        /// <summary>冲刷改派来的部分（目标耗材 ≠ 区域耗材）。</summary>
        public bool Overridden { get; } = overridden;

        /// <summary>各岛的出墙次序（<see cref="WallIslandOrder"/>，首次用时求一次）。</summary>
        public List<int>? WallOrderCache { get; set; }
    }

    private sealed class OwnerWork(ObjectRef owner)
    {
        public ObjectRef Owner { get; } = owner;

        public List<RegionWork> Regions { get; } = [];

        /// <summary>本块有内容的 lslice 下标（升序、不重复）。</summary>
        public SortedSet<int> Slices { get; } = [];

        public IReadOnlyList<Support.SupportPathUnit>? Support { get; set; }

        public Brim.InstanceBrim? Brim { get; set; }
    }

    /// <summary>
    /// 一个块的排序材料：实例、区域项与访问。<see cref="Emit"/> 按给定的块首当前点输出片段，可重复调用：
    /// P7 先以路线首节点出草稿，P7t 定出换刀与塔之后再以实际喷嘴位置重出（<see cref="BlockStartReplan"/>）。
    /// </summary>
    private sealed class BlockPlan(FilamentId filament, List<OwnerWork> owners, List<Visit> visits, Point2 provisionalStart, bool twoPass, Brim.BrimPlan? brim, CancellationToken ct,
        LayerSlices? chainIslands = null)
    {
        /// <summary>草稿的块首当前点（路线首节点）。</summary>
        public Point2 ProvisionalStart { get; } = provisionalStart;

        /// <summary>
        /// <paramref name="brimAt"/> 非空时，其中列出的实例改由所列耗材的块打 brim（P7t 移到首访块）。
        /// <paramref name="startDefined"/> 为假时（打印开始、无塔换刀之后，原版 <c>last_pos_defined()</c> 为假）实例级访问的岛串接在本块第一次挤出之前不取起点。
        /// </summary>
        public List<PathSegment> Emit(Point2 start, IReadOnlyDictionary<ObjectRef, FilamentId>? brimAt = null, bool startDefined = true)
        {
            var orderer = new InstanceOrderer(ct);
            var segments = new List<PathSegment>();
            Point2 cur = start;
            bool defined = startDefined;
            for (int pass = 0; pass < (twoPass ? 2 : 1); pass++)
            {
                bool? overriddenPass = twoPass ? pass == 0 : null;
                foreach (Visit v in visits)
                {
                    OwnerWork w = owners[v.Owner];
                    var paths = new List<ExtrusionPath>();
                    if (v.First && pass == 0)
                    {
                        Brim.InstanceBrim? wb = w.Brim;
                        if (brimAt is not null && brimAt.TryGetValue(w.Owner, out FilamentId at))
                        {
                            wb = at == filament ? brim!.Of(w.Owner) : null;
                        }
                        else if (brimAt is not null && wb is { Combined: true })
                        {
                            wb = null;
                        }

                        if (wb is Brim.InstanceBrim b)
                        {
                            (List<ExtrusionPath> loops, Point2 exit) = BrimPaths(b, brim!, cur);
                            segments.Add(PathSegment.Brim(w.Owner, loops));
                            cur = exit; // brim 出口作为当前点（3.5b.3）
                            defined |= loops.Count > 0;
                        }
                    }

                    // 支撑组在各岛之前；两遍时在第二遍（支撑不被改派，原版 is_overridden == print_wipe_extrusions）。
                    if (v.First && pass == (twoPass ? 1 : 0) && w.Support is not null)
                    {
                        cur = SupportPathOrder.Order(w.Support, cur, paths);
                        defined |= paths.Count > 0;
                    }

                    foreach (int ls in chainIslands is null ? v.Slices : chainIslands.ChainFrom(w.Owner, w.Slices, defined ? cur : null))
                    {
                        cur = EmitIsland(w, ls, cur, paths, orderer, overriddenPass);
                    }

                    defined |= paths.Count > 0;

                    if (paths.Count > 0)
                    {
                        segments.Add(new PathSegment(w.Owner, paths));
                    }
                }
            }

            return segments;
        }
    }

    // 实例在原版 PrintObject 次序中的键（PrintObject 序号，组内序号）；printable = 0 的实例不出现在块里。
    private static (int Id, int Copy) LabelKey(ExcludeLabels labels, ObjectRef owner) =>
        labels.TryGet(owner.ObjectIndex, owner.Instance, out int id, out int copy) ? (id, copy) : (int.MaxValue, int.MaxValue);

    private static BlockPlan? PlanBlock(
        ReadOnlySpan<Item> block,
        FilamentId filament,
        ToolId tool,
        int outputLayer,
        ObjectTable objects,
        Brim.BrimPlan? brim,
        Dictionary<ObjectRef, FilamentId>? brimFilament,
        HashSet<ObjectRef> brimDone,
        SupportLayerPaths? support,
        LayerSlices slices,
        InstanceOrderer orderer,
        bool twoPass,
        Point2 tourStart,
        Func<RegionConfigRef, ExtrusionRole, string?>? fillSignature,
        bool instanceLevel,
        IslandOrder islandOrder,
        CancellationToken ct)
    {
        // 1. 实例与区域项。
        var owners = new List<OwnerWork>();
        foreach (Item it in block)
        {
            if (owners.Count == 0 || owners[^1].Owner != it.Owner)
            {
                var w = new OwnerWork(it.Owner);
                if (support is not null && support.TryGet(filament, it.Owner, out ToolId supportTool, out IReadOnlyList<Support.SupportPathUnit> supportUnits) && supportUnits.Count > 0)
                {
                    if (supportTool != tool)
                    {
                        throw StructFailure("support filament " + Fmt(filament.Value) + " is mapped to another tool in output layer " + Fmt(outputLayer));
                    }

                    w.Support = supportUnits;
                }

                // 第 0 层物体 brim：放在该实例 brim 耗材那一块、该实例首次访问之前。
                if (brim?.Of(it.Owner) is Brim.InstanceBrim b && BrimFilament(b, brimFilament) == filament && brimDone.Add(b.Owner)) // 合并 brim 按组只放一次
                {
                    w.Brim = b; // 本实例必有节点（下文），首次访问时输出
                }

                owners.Add(w);
            }

            if (it.Region < 0)
            {
                continue; // 只有支撑的项（S6）
            }

            InstanceOrderer.RegionPlan plan = orderer.Prepare(InputOf(it, objects, null));
            var sliceOf = new int[plan.IslandIds.Length];
            for (int t = 0; t < sliceOf.Length; t++)
            {
                sliceOf[t] = slices.SliceOf(it.Unit, it.Region, plan.IslandIds[t], () => Representative(plan, t));
                owners[^1].Slices.Add(sliceOf[t]);
            }

            owners[^1].Regions.Add(new RegionWork(plan, sliceOf, it.Overridden, it.Descriptor));
        }

        if (fillSignature is not null)
        {
            foreach (OwnerWork w in owners)
            {
                if (w.Regions.Count > 1 || (w.Regions.Count == 1 && HasMembers(w.Regions[0])))
                {
                    AssignFillOwners(w, fillSignature);
                }
            }
        }

        // 2. 节点与路线。
        var nodes = new List<Point2>();
        var nodeOwner = new List<int>();
        var nodeSlice = new List<int>();
        for (int o = 0; o < owners.Count; o++)
        {
            OwnerWork w = owners[o];
            foreach (int ls in w.Slices)
            {
                nodes.Add(slices.NodeOf(w.Owner, ls));
                nodeOwner.Add(o);
                nodeSlice.Add(ls);
            }

            if (w.Slices.Count == 0 && (w.Support is not null || w.Brim is not null))
            {
                nodes.Add(IslandTour.QuantizeMm(slices.CenterOf(w.Owner)));
                nodeOwner.Add(o);
                nodeSlice.Add(-1);
            }
        }

        if (nodes.Count == 0)
        {
            return null;
        }

        if (instanceLevel)
        {
            // 实例级（逐件打印；print_order = as_obj_list）：不走岛级路线，每个实例访问一次，次序为原版 PrintObject 次序（物体次序，同一物体内按去掉 XY 平移的变换分组、
            // 组按 transform3d_lower 升序，组内保持实例次序；即 ExcludeLabels 的（序号，组内序号））；没有标签表时为 ObjectRef 次序。实例内各岛在输出时从当前点起最近邻串接（ChainFrom）。
            var byInstance = new List<Visit>(owners.Count);
            for (int o = 0; o < owners.Count; o++)
            {
                if (nodeOwner.Contains(o))
                {
                    byInstance.Add(new Visit(o, [], true));
                }
            }

            if (objects.Labels is ExcludeLabels labels)
            {
                Visit[] sorted = [.. byInstance];
                StableSort.Sort(sorted, Comparer<Visit>.Create((a, b) => LabelKey(labels, owners[a.Owner].Owner).CompareTo(LabelKey(labels, owners[b.Owner].Owner))));
                byInstance = [.. sorted];
            }

            return new BlockPlan(filament, owners, byInstance, nodes[nodeOwner.IndexOf(byInstance[0].Owner)], twoPass, brim, ct, slices);
        }

        List<int> route = OrderingStrategies.OrderPointsWithStrategy(nodes, islandOrder, tourStart);
        route.Reverse(); // 从塔附近起串、倒序使本层在塔附近结束

        // 3. 访问分组。
        var visits = new List<Visit>();
        var seen = new bool[owners.Count];
        foreach (int n in route)
        {
            int o = nodeOwner[n];
            if (visits.Count == 0 || visits[^1].Owner != o)
            {
                visits.Add(new Visit(o, [], !seen[o]));
                seen[o] = true;
            }

            if (nodeSlice[n] >= 0)
            {
                visits[^1].Slices.Add(nodeSlice[n]);
            }
        }

        return new BlockPlan(filament, owners, visits, nodes[route[0]], twoPass, brim, ct);
    }

    /// <summary>一个岛（lslice）内的输出：非"先填充"区域的墙 → 各区域填充（不含熨烫）→ "先填充"区域的墙 → 各区域熨烫。</summary>
    private static Point2 EmitIsland(OwnerWork w, int ls, Point2 cur, List<ExtrusionPath> output, InstanceOrderer orderer, bool? overriddenPass)
    {
        // 阶段：0 非先填充区域的墙（延后环除外）→ 1 填充 → 2 非先填充区域填充之后打的悬空环 → 3 先填充区域的墙 → 4 熨烫。
        for (int phase = 0; phase < 5; phase++)
        {
            for (int k = 0; k < w.Regions.Count; k++)
            {
                RegionWork rw = w.Regions[k];
                if (overriddenPass is bool op && rw.Overridden != op)
                {
                    continue;
                }

                InstanceOrderer.RegionPlan plan = rw.Plan;
                if (phase == 1)
                {
                    // 填充：本区域项名下的填充（含别的区域按同一组填充参数归来的），一起串接。
                    var sources = new List<(RegionOrderInput Input, IReadOnlyList<int> Fills)>();
                    for (int j = 0; j < w.Regions.Count; j++)
                    {
                        RegionWork src = w.Regions[j];
                        if (overriddenPass is bool sp && src.Overridden != sp)
                        {
                            continue;
                        }

                        List<int> mine = SliceFills(src, j, ls, false, k);
                        if (mine.Count > 0)
                        {
                            sources.Add((src.Plan.Input, mine));
                        }
                    }

                    if (sources.Count > 0)
                    {
                        cur = EmitFillsBySub(w, k, sources, cur, output, orderer, plan.Input.Source, ls);
                    }

                    continue;
                }

                if (phase == 4)
                {
                    cur = orderer.EmitFills(plan.Input, SliceFills(rw, k, ls, true, k), cur, output, ls);
                    continue;
                }

                if (phase == 2)
                {
                    if (plan.InfillFirst || plan.AfterInfill is null)
                    {
                        continue;
                    }

                    // 第二遍自建擦嘴支撑，先记本区域本 lslice 不延后的全部墙。
                    InstanceOrderer.SliceWalls? deferredSlice = InstanceOrderer.SliceWallsOf(plan, rw.SliceOf, ls);
                    if (deferredSlice?.Support is not null)
                    {
                        foreach (int t in WallIslandOrder(rw))
                        {
                            if (rw.SliceOf[t] == ls)
                            {
                                orderer.EmitWalls(plan, t, cur, output, deferredSlice, InstanceOrderer.WallPass.PrefillOnly);
                            }
                        }
                    }

                    foreach (int t in WallIslandOrder(rw))
                    {
                        if (rw.SliceOf[t] == ls)
                        {
                            cur = orderer.EmitWalls(plan, t, cur, output, deferredSlice, InstanceOrderer.WallPass.Deferred);
                        }
                    }

                    continue;
                }

                if (plan.InfillFirst != (phase == 3))
                {
                    continue;
                }

                // 本区域在本 lslice 内的全部墙共用一份擦嘴材料（wipe_inward 的已写出墙线、wipe_before_external_loop 的邻墙范围）；两个开关都关时为 null。
                InstanceOrderer.SliceWalls? slice = InstanceOrderer.SliceWallsOf(plan, rw.SliceOf, ls);
                foreach (int t in WallIslandOrder(rw))
                {
                    if (rw.SliceOf[t] == ls)
                    {
                        cur = orderer.EmitWalls(plan, t, cur, output, slice, plan.InfillFirst ? InstanceOrderer.WallPass.All : InstanceOrderer.WallPass.Main);
                    }
                }
            }
        }

        return cur;
    }

    /// <summary>区域项各岛的出墙次序：classic 墙按 <see cref="Walls.RegionWalls.IslandOrder"/>（原版逐面出墙的次序即区域墙集合的次序），不在其中的岛按下标排在后面；没有时按下标。</summary>
    private static List<int> WallIslandOrder(RegionWork rw)
    {
        if (rw.WallOrderCache is { } cached)
        {
            return cached;
        }

        int n = rw.SliceOf.Length;
        var order = new List<int>(n);
        if (rw.Plan.Input.Walls.IslandOrder is not { } ids)
        {
            for (int t = 0; t < n; t++)
            {
                order.Add(t);
            }

            rw.WallOrderCache = order;
            return order;
        }

        int[] islandIds = rw.Plan.IslandIds;
        var byId = new Dictionary<int, List<int>>();
        for (int t = 0; t < n; t++)
        {
            if (!byId.TryGetValue(islandIds[t], out List<int>? ts))
            {
                ts = [];
                byId.Add(islandIds[t], ts);
            }

            ts.Add(t);
        }

        var taken = new bool[n];
        foreach (int id in ids)
        {
            if (byId.Remove(id, out List<int>? ts))
            {
                foreach (int t in ts)
                {
                    taken[t] = true;
                    order.Add(t);
                }
            }
        }

        for (int t = 0; t < n; t++)
        {
            if (!taken[t])
            {
                order.Add(t);
            }
        }

        rw.WallOrderCache = order;
        return order;
    }

    /// <summary>
    /// 区域项 <paramref name="rw"/>（区域项下标 <paramref name="index"/>）在 lslice <paramref name="ls"/> 内的填充（熨烫或非熨烫），只取归区域项
    /// <paramref name="owner"/> 打印的（<see cref="RegionWork.FillOwner"/> 为 null 时全部归本区域项）。熨烫不归并，调用方传本区域项下标。
    /// </summary>
    private static List<int> SliceFills(RegionWork rw, int index, int ls, bool ironing, int owner)
    {
        var fills = new List<int>();
        if (ironing ? index != owner : rw.FillOwner is null && index != owner)
        {
            return fills;
        }

        InstanceOrderer.RegionPlan plan = rw.Plan;
        ReadOnlySpan<Infill.InfillPath> all = plan.Input.Infill.Paths;
        for (int t = 0; t < rw.SliceOf.Length; t++)
        {
            if (rw.SliceOf[t] != ls)
            {
                continue;
            }

            foreach (int f in plan.Fills[t])
            {
                if ((all[f].Role == ExtrusionRole.Ironing) == ironing && (ironing || (rw.FillOwner is int[] fo ? fo[f] : index) == owner))
                {
                    fills.Add(f);
                }
            }
        }

        return fills;
    }

    /// <summary>
    /// 同一组填充参数归第一个区域项（<see cref="RegionWork.FillOwner"/>；原版 Fill.cpp group_fills：相同参数的面并成一组，组归第一个遇到它的区域）。
    /// 参数相同 = 角色相同、区域配置在该角色的填充键（含名义线宽）上同值（<paramref name="signature"/>）、层厚 / 图案 / 截面相同；集合按其首个非间隙成员定。
    /// 签名为 null 的角色（桥、墙间间隙、熨烫等）不归并。冲刷改派的两遍各自归并。
    /// </summary>
    private static void AssignFillOwners(OwnerWork w, Func<RegionConfigRef, ExtrusionRole, string?> signature)
    {
        var first = new Dictionary<(bool Overridden, string Key), (int Owner, int Sub)>();
        bool any = false;
        bool anySub = false;
        var owners = new int[w.Regions.Count][];
        var subs = new int[w.Regions.Count][];
        for (int k = 0; k < w.Regions.Count; k++)
        {
            RegionWork rw = w.Regions[k];
            ReadOnlySpan<Infill.InfillPath> all = rw.Plan.Input.Infill.Paths;
            var owner = new int[all.Length];
            Array.Fill(owner, k);
            var sub = new int[all.Length];
            var members = new Dictionary<(int Config, Slicing.RegionRoles? Roles), int>();
            var keyOfCollection = new Dictionary<int, string?>();
            var leadIndex = new Dictionary<int, int>();
            for (int f = 0; f < all.Length; f++)
            {
                Infill.InfillPath x = all[f];
                if (x.Collection >= 0 && x.Role != ExtrusionRole.GapInfill && (!leadIndex.TryGetValue(x.Collection, out int lead) || all[lead].CollectionIndex > x.CollectionIndex))
                {
                    leadIndex[x.Collection] = f;
                }
            }

            for (int t = 0; t < rw.Plan.Fills.Length; t++)
            {
                foreach (int f in rw.Plan.Fills[t])
                {
                    Infill.InfillPath x = all[f];
                    // 子区域 = 墙组成员（成员的配置表项与用途耗材；集合按首个非间隙成员），按首次出现的次序编号。
                    Infill.InfillPath m = x.Collection >= 0 && leadIndex.TryGetValue(x.Collection, out int ml) ? all[ml] : x;
                    (int, Slicing.RegionRoles?) mk = (m.Config?.Index ?? -1, m.Roles);
                    if (!members.TryGetValue(mk, out int mine))
                    {
                        mine = members.Count;
                        members.Add(mk, mine);
                    }

                    sub[f] = mine;
                    anySub |= mine != 0;
                    string? key;
                    if (x.Collection >= 0)
                    {
                        if (!keyOfCollection.TryGetValue(x.Collection, out key))
                        {
                            key = leadIndex.TryGetValue(x.Collection, out int lead) ? FillKey(rw, all[lead], signature) : null;
                            keyOfCollection.Add(x.Collection, key);
                        }
                    }
                    else
                    {
                        key = FillKey(rw, x, signature);
                    }

                    if (key is null)
                    {
                        continue;
                    }

                    if (first.TryGetValue((rw.Overridden, key), out (int Owner, int Sub) o))
                    {
                        owner[f] = o.Owner;
                        sub[f] = o.Sub;
                        any |= o.Owner != k;
                    }
                    else
                    {
                        first.Add((rw.Overridden, key), (k, mine));
                    }
                }
            }

            owners[k] = owner;
            subs[k] = sub;
        }

        if (any)
        {
            for (int k = 0; k < w.Regions.Count; k++)
            {
                w.Regions[k].FillOwner = owners[k];
            }
        }

        if (anySub)
        {
            for (int k = 0; k < w.Regions.Count; k++)
            {
                w.Regions[k].FillSub = subs[k];
            }
        }
    }

    /// <summary>区域项有墙组成员的填充（路径带成员的配置表项或用途耗材）。</summary>
    private static bool HasMembers(RegionWork rw)
    {
        foreach (Infill.InfillPath x in rw.Plan.Input.Infill.Paths)
        {
            if (x.Config is not null || x.Roles is not null)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>区域项 <paramref name="k"/> 名下的填充按子区域（<see cref="RegionWork.FillSub"/>）升序逐个串接输出；都不分子区域时一次串接。</summary>
    private static Point2 EmitFillsBySub(OwnerWork w, int k, List<(RegionOrderInput Input, IReadOnlyList<int> Fills)> sources, Point2 cur, List<ExtrusionPath> output,
        InstanceOrderer orderer, PathSource? source, int ls)
    {
        int maxSub = -1;
        var subOf = new List<int[]?>(sources.Count);
        foreach ((RegionOrderInput input, IReadOnlyList<int> _) in sources)
        {
            int[]? fs = null;
            foreach (RegionWork rw in w.Regions)
            {
                if (ReferenceEquals(rw.Plan.Input, input))
                {
                    fs = rw.FillSub;
                    break;
                }
            }

            subOf.Add(fs);
        }

        for (int i = 0; i < sources.Count; i++)
        {
            if (subOf[i] is int[] fs)
            {
                foreach (int f in sources[i].Fills)
                {
                    maxSub = Math.Max(maxSub, fs[f]);
                }
            }
        }

        if (maxSub <= 0)
        {
            return orderer.EmitFills(sources, cur, output, source, ls);
        }

        for (int v = 0; v <= maxSub; v++)
        {
            var part = new List<(RegionOrderInput Input, IReadOnlyList<int> Fills)>();
            for (int i = 0; i < sources.Count; i++)
            {
                var mine = new List<int>();
                foreach (int f in sources[i].Fills)
                {
                    if ((subOf[i] is int[] fs ? fs[f] : 0) == v)
                    {
                        mine.Add(f);
                    }
                }

                if (mine.Count > 0)
                {
                    part.Add((sources[i].Input, mine));
                }
            }

            if (part.Count > 0)
            {
                cur = orderer.EmitFills(part, cur, output, source, ls);
            }
        }

        return cur;
    }

    private static string? FillKey(RegionWork rw, Infill.InfillPath lead, Func<RegionConfigRef, ExtrusionRole, string?> signature)
    {
        bool bridge = lead.Role is ExtrusionRole.Bridge or ExtrusionRole.InternalBridge;
        if (!bridge && lead.Role is not (ExtrusionRole.SparseInfill or ExtrusionRole.InternalSolidInfill or ExtrusionRole.TopSurface or ExtrusionRole.BottomSurface))
        {
            return null;
        }

        // 桥按桥向另分组（原版 params.bridge_angle 是分组键）；没有桥向的桥（反序列化、测试图）不归组。
        if (bridge && lead.BridgeAngleDeg is null)
        {
            return null;
        }

        string? sig = signature(lead.Config ?? rw.Descriptor.Config, lead.Role); // 成员表项带自己的配置，与 InstanceOrderer.InfillPathOf 一致
        if (sig is null)
        {
            return null;
        }

        long height = lead.HeightNm > 0 ? lead.HeightNm : rw.Plan.Input.HeightNm;
        // 内部实心的窄区同心是分组之后从同一组拆出的（原版 split_solid_surface 在 group_fills 之后，沿用原组的 region_id），分组键按配置的内部实心图案（已在签名里），不按拆分后的图案。
        int pattern = lead.Role == ExtrusionRole.InternalSolidInfill ? -1 : (int)lead.Pattern;
        string angle = bridge ? "|" + BitConverter.DoubleToInt64Bits(lead.BridgeAngleDeg!.Value + 0.0).ToString(System.Globalization.CultureInfo.InvariantCulture) : string.Empty;
        return Fmt((int)lead.Role) + "|" + Fmt(pattern) + "|" + Fmt((int)lead.Section) + "|"
            + height.ToString(System.Globalization.CultureInfo.InvariantCulture) + "|" + sig + angle; // 线宽按名义线宽（签名里的线宽键），不取出线后按面调整的路径线宽
    }

    /// <summary>没有区域几何时（测试图）岛的位置：外轮廓组根环的接缝，无墙时第一条填充的首点。</summary>
    private static Point2 Representative(InstanceOrderer.RegionPlan plan, int t) => InstanceOrderer.Representative(plan, t);

    /// <summary>
    /// 一层内各实例的 lslice（原版 Layer::lslices：该物体层全部区域之并的各连通块）及区域岛到 lslice 的归属。
    /// 实例只有一个区域时 lslice 即该区域的多边形，岛号即 lslice 下标；多个区域时取补偿后区域之并，岛按其外环首顶点所在的连通块归属。
    /// 单元未给区域几何（<see cref="LayerPathUnit.RegionAreas"/> 为 null，测试图）时每个区域岛各成一个 lslice，位置取代表点。
    /// </summary>
    internal sealed class LayerSlices
    {
        private readonly ObjectTable _objects;
        private readonly CancellationToken _ct;
        private readonly Dictionary<ObjectRef, List<LayerPathUnit>> _unitsOf = [];
        private readonly Dictionary<ObjectRef, OwnerSlices> _cache = [];

        public LayerSlices(IReadOnlyList<LayerPathUnit> units, ObjectTable objects, CancellationToken ct)
        {
            _objects = objects;
            _ct = ct;
            foreach (LayerPathUnit u in units)
            {
                if (u.Regions.Length == 0)
                {
                    continue;
                }

                var owner = new ObjectRef(u.Regions[0].ObjectIndex, u.Regions[0].Instance);
                if (!_unitsOf.TryGetValue(owner, out List<LayerPathUnit>? list))
                {
                    _unitsOf.Add(owner, list = []);
                }

                list.Add(u);
            }
        }

        /// <summary>实例中心（放置后包围盒中心；原版实例平移 shift 即物体包围盒中心的放置位置）。</summary>
        public Point2 CenterOf(ObjectRef owner) => InstanceCenter(_objects, owner);

        public int SliceOf(LayerPathUnit unit, int region, int island, Func<Point2> representative) =>
            Of(new ObjectRef(unit.Regions[region].ObjectIndex, unit.Regions[region].Instance)).SliceOf(unit, region, island, representative);

        public Point2 NodeOf(ObjectRef owner, int slice) => Of(owner).Node(slice);

        /// <summary>
        /// 实例级访问的岛次序：本块有内容的 lslice 按下标升序取形心（不取整），从 <paramref name="start"/> 起最近邻串接（chain_points）；不在 lslice 里的部分（原版末尾的兜底岛）放最后。
        /// 喷嘴位置未定义时 <paramref name="start"/> 为 null，照原版不取起点。
        /// </summary>
        public List<int> ChainFrom(ObjectRef owner, SortedSet<int> slicesOfBlock, Point2? start)
        {
            OwnerSlices s = Of(owner);
            var order = new List<int>(slicesOfBlock.Count);
            var tail = new List<int>();
            foreach (int ls in slicesOfBlock)
            {
                (s.IsSlice(ls) ? order : tail).Add(ls);
            }

            if (order.Count > 1)
            {
                var pts = new List<Point2>(order.Count);
                foreach (int ls in order)
                {
                    pts.Add(s.Centroid(ls));
                }

                List<int> chain = ShortestPath.ChainPoints(pts, start);
                var ordered = new List<int>(order.Count);
                foreach (int k in chain)
                {
                    ordered.Add(order[k]);
                }

                order = ordered;
            }

            order.AddRange(tail);
            return order;
        }

        private OwnerSlices Of(ObjectRef owner)
        {
            if (!_cache.TryGetValue(owner, out OwnerSlices? s))
            {
                List<LayerPathUnit> list = _unitsOf.TryGetValue(owner, out List<LayerPathUnit>? l) ? l : [];
                StableSort.Sort(list, Comparer<LayerPathUnit>.Create(static (a, b) => a.Unit.Group.CompareTo(b.Unit.Group))); // 与单元传入次序无关
                s = new OwnerSlices(list, CenterOf(owner), _ct);
                _cache.Add(owner, s);
            }

            return s;
        }
    }

    private sealed class OwnerSlices
    {
        private readonly Point2 _center;
        private readonly PolygonSet? _slices;
        private readonly bool _identity;
        private readonly List<Point2> _extra = []; // 不在 _slices 里的 lslice（无区域几何或未归属）的节点
        private readonly Dictionary<(int Group, int Region, int Island), int> _map = [];

        public OwnerSlices(List<LayerPathUnit> units, Point2 center, CancellationToken ct)
        {
            _center = center;
            var areas = new List<PolygonSet>();
            foreach (LayerPathUnit u in units)
            {
                if (u.RegionAreas is null)
                {
                    return; // 测试图：逐岛成 lslice
                }

                for (int j = 0; j < u.Regions.Length; j++)
                {
                    areas.Add(u.RegionAreas[j]);
                }
            }

            if (units.Count > 0 && units[0].OwnerLslices is { } shared)
            {
                // 原版 lslices（共用表）：象脚层为补偿前的形状，岛按外环首点所在连通块归属；只有一个区域且就是同一份截面时岛号即块号。
                _slices = shared;
                _identity = areas.Count == 1 && ReferenceEquals(areas[0], shared);
            }
            else if (areas.Count == 1)
            {
                _slices = areas[0];
                _identity = true;
            }
            else if (areas.Count > 1)
            {
                // 多个区域：并后外扩 10 nm（斜接，limit 3），相邻区域间 nm 级的缝随之合成同一连通块（原版 make_slices 的 ClipperSafetyOffset）。
                PolygonSet union = Walls.AdjacentLayerUnion.UnionOf(areas, null, ct);
                _slices = union.Count == 0 ? union : RegionOps.Offset(RingInput.FromSet(union), SafetyOffsetNm,
                    new OffsetOptions { Join = JoinKind.Miter, MiterLimit = 3.0, Region = new RegionOptions { CancellationToken = ct } });
            }
        }

        /// <summary>原版 ClipperSafetyOffset（10 个缩放单位 = 10 nm）。</summary>
        private const long SafetyOffsetNm = 10;

        public int SliceOf(LayerPathUnit unit, int region, int island, Func<Point2> representative)
        {
            var key = (unit.Unit.Group.Value, region, island);
            if (_map.TryGetValue(key, out int s))
            {
                return s;
            }

            PolygonSet? area = unit.RegionAreas?[region];
            if (_slices is null || area is null)
            {
                s = AddExtra(IslandTour.QuantizeMm(representative()));
            }
            else
            {
                if ((uint)island >= (uint)area.Count)
                {
                    throw StructFailure("island " + Fmt(island) + " is not a polygon of its region (S-WAL-000 3.6.1)");
                }

                s = _identity ? island : Locate(area[island].Outer[0]);
                if (s < 0)
                {
                    s = AddExtra(IslandTour.QuantizeMm(IslandTour.Centroid(area[island].Outer, _center)));
                }
            }

            _map.Add(key, s);
            return s;
        }

        public Point2 Node(int slice) =>
            _slices is not null && slice < _slices.Count
                ? IslandTour.QuantizeMm(IslandTour.Centroid(_slices[slice].Outer, _center))
                : _extra[slice - (_slices?.Count ?? 0)];

        /// <summary>是 lslice（连通块）而不是另记的节点。</summary>
        public bool IsSlice(int slice) => _slices is not null && slice < _slices.Count;

        /// <summary>lslice 外环的面积形心（不取整到 1 mm，原版 lslices[i].contour.centroid()）。</summary>
        public Point2 Centroid(int slice) => IslandTour.Centroid(_slices![slice].Outer, _center);

        private int AddExtra(Point2 node)
        {
            _extra.Add(node);
            return (_slices?.Count ?? 0) + _extra.Count - 1;
        }

        /// <summary>点所在的连通块：在外环内或其上、且不在任何孔的内部；没有为 −1。</summary>
        private int Locate(Point2 p)
        {
            for (int c = 0; c < _slices!.Count; c++)
            {
                Polygon poly = _slices[c];
                if (Predicates.PointInRing(p, poly.Outer, FillRule.NonZero) == Containment.Outside)
                {
                    continue;
                }

                bool inHole = false;
                for (int h = 0; h < poly.HoleCount && !inHole; h++)
                {
                    inHole = Predicates.PointInRing(p, poly.Hole(h), FillRule.NonZero) == Containment.Inside;
                }

                if (!inHole)
                {
                    return c;
                }
            }

            return -1;
        }
    }
}

internal static class IslandTour
{
    private const long Grid = 1_000_000; // scale_(1.)

    /// <summary>按 1 mm 对称取整（整数除法向零截断，正负两侧各加减半格）。</summary>
    internal static Point2 QuantizeMm(Point2 p)
    {
        static long Q(long v) => ((v >= 0 ? v + (Grid / 2) : v - (Grid / 2)) / Grid) * Grid;
        return new Point2(Q(p.X), Q(p.Y));
    }

    /// <summary>
    /// 环的面积形心（double 累加，从末点起逐边 cross·(p1 + p2)），四舍五入（远离零）取整。原版在物体坐标（以实例中心为原点）求再加平移，
    /// 这里同样先减 <paramref name="center"/>。面积为 0 时取中心。
    /// </summary>
    internal static Point2 Centroid(ReadOnlySpan<Point2> ring, Point2 center)
    {
        double area = 0, cx = 0, cy = 0;
        if (ring.Length >= 3)
        {
            double x1 = ring[^1].X - (double)center.X, y1 = ring[^1].Y - (double)center.Y;
            foreach (Point2 p in ring)
            {
                double x2 = p.X - (double)center.X, y2 = p.Y - (double)center.Y;
                double a = (x1 * y2) - (y1 * x2);
                area += a;
                cx += (x1 + x2) * a;
                cy += (y1 + y2) * a;
                x1 = x2;
                y1 = y2;
            }
        }

        if (area == 0)
        {
            return center;
        }

        double d = 3.0 * area;
        return new Point2(
            Geo.SegmentVoronoi.MedialAxisGeometry.RoundHalfAway(cx / d) + center.X,
            Geo.SegmentVoronoi.MedialAxisGeometry.RoundHalfAway(cy / d) + center.Y);
    }
}
