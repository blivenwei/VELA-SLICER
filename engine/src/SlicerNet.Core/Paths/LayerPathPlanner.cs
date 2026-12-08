using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Infill;
using SlicerNet.Core.Model;
using SlicerNet.Core.Pipeline;
using SlicerNet.Core.Slicing;
using SlicerNet.Core.Walls;

namespace SlicerNet.Core.Paths;

/// <summary>
/// P7 层内路径排序：一个输出层的全部单元 → <see cref="LayerToolpaths"/> 草稿。块按 <see cref="FilamentId"/> 升序（未定序，交 P7t）；
/// 块内按岛级路线访问各实例（LayerPathPlanner.Tour.cs），同一实例在一块内可有多个片段；串接从块内的实际出口起。纯函数，与单元的传入次序无关。
/// </summary>
public static partial class LayerPathPlanner
{
    /// <summary>上游结构不一致（区域数不等、同耗材喷头不同、闭合填充点数不足等）。</summary>
    public const string StructCode = "E-PATH-STRUCT";

    /// <summary>墙环无法分组（k ≥ 2 无上级；有墙的岛无轮廓型外墙）。</summary>
    public const string WallCode = "E-PATH-WALL";

    public const string RuntimeUnsupportedCode = "E-SUP-RUNTIME";

    /// <summary>同一块内同一实例出现两个及以上区域。</summary>
    public const string MultiRegionReason = "PATH_MULTI_REGION";

    public static LayerToolpaths Plan(
        int outputLayer,
        long zNm,
        IReadOnlyList<LayerPathUnit> units,
        ObjectTable objects,
        CancellationToken cancellationToken = default) => Plan(outputLayer, zNm, units, objects, null, cancellationToken);

    /// <summary>同上；<paramref name="brim"/> 非空时（只在输出层 0）插入物体 brim。</summary>
    public static LayerToolpaths Plan(
        int outputLayer,
        long zNm,
        IReadOnlyList<LayerPathUnit> units,
        ObjectTable objects,
        Brim.BrimPlan? brim,
        CancellationToken cancellationToken) => Plan(outputLayer, zNm, units, objects, brim, null, cancellationToken);

    /// <summary>同上；<paramref name="flush"/> 非空时按冲刷改派表把区域项拆成墙、稀疏填充、其余填充，各进目标耗材的块；物体 brim 放在按改派表层内顺序第一个访问该实例的块。</summary>
    internal static LayerToolpaths Plan(
        int outputLayer,
        long zNm,
        IReadOnlyList<LayerPathUnit> units,
        ObjectTable objects,
        Brim.BrimPlan? brim,
        FlushOverridePlan? flush,
        CancellationToken cancellationToken) => Plan(outputLayer, zNm, units, objects, brim, flush, null, cancellationToken);

    /// <summary>
    /// 同上；<paramref name="support"/> 非空时（有机树）在各实例片段内、各岛之前插入本块耗材承担的该实例支撑组（<see cref="SupportPathOrder"/>，起点为 P_inst 或 brim 出口，出口作为第一个岛的当前点）；
    /// 本层某（耗材，实例）只有支撑时另成片段。为 null 或为空时与无支撑的排序逐字节相同。
    /// </summary>
    internal static LayerToolpaths Plan(
        int outputLayer,
        long zNm,
        IReadOnlyList<LayerPathUnit> units,
        ObjectTable objects,
        Brim.BrimPlan? brim,
        FlushOverridePlan? flush,
        SupportLayerPaths? support,
        CancellationToken cancellationToken) => Plan(outputLayer, zNm, units, objects, brim, flush, support, default, cancellationToken);

    /// <summary>
    /// 同上；<paramref name="tourStart"/> 为岛级路线的起点：原版取 <c>Point(wipe_tower_x, wipe_tower_y)</c>，以 mm 数值直接作坐标、未换算单位，即原点附近的 (round(x_mm),
    /// round(y_mm)) nm；照原版。
    /// <paramref name="fillSignature"/> 给出区域配置表项在某填充角色上的填充键签名，非空时同一实例同层填充参数相同的填充归第一个区域打印（原版 group_fills）；null 时各区域打自己的填充（测试图）。
    /// <paramref name="instanceLevel"/> 为真（逐件打印、按物体列表次序）时按实例级访问；否则岛级路线按 <paramref name="islandOrder"/> 的策略求。
    /// </summary>
    internal static LayerToolpaths Plan(
        int outputLayer,
        long zNm,
        IReadOnlyList<LayerPathUnit> units,
        ObjectTable objects,
        Brim.BrimPlan? brim,
        FlushOverridePlan? flush,
        SupportLayerPaths? support,
        Point2 tourStart,
        CancellationToken cancellationToken,
        Func<RegionConfigRef, ExtrusionRole, string?>? fillSignature = null,
        bool instanceLevel = false,
        IslandOrder islandOrder = IslandOrder.Default,
        Action<ToolBlock>? afterEmit = null)
    {
        ArgumentNullException.ThrowIfNull(units);
        ArgumentNullException.ThrowIfNull(objects);
        cancellationToken.ThrowIfCancellationRequested();

        // 保序次序按墙圈展开收集（同改派表）；有改派的层之后墙不按圈拆。
        IReadOnlyList<FilamentId>? preserveOrder = CollectedOrder(units, flush is null ? null : (g, r) => flush.SkipAt(outputLayer, g, r));

        // 逐件打印：原版每个物体单独建 ToolOrdering，各物体本层的收集次序各自求。只在全层有分组展开时求；没有两个以上展开耗材的物体不保序，不入表。
        IReadOnlyDictionary<int, IReadOnlyList<FilamentId>>? preserveByObject = instanceLevel && preserveOrder is not null
            ? CollectedOrderByObject(units, flush is null ? null : (g, r) => flush.SkipAt(outputLayer, g, r))
            : null;
        if (flush is not null && flush.AnyOverridden(outputLayer))
        {
            units = WholeStringWalls(units, flush, outputLayer);
        }

        // 收集区域身份。
        var items = new List<Item>();
        var reserved = new SortedDictionary<int, ToolId>(); // 只换刀的内墙耗材
        for (int u = 0; u < units.Count; u++)
        {
            LayerPathUnit unit = units[u] ?? throw new ArgumentException("unit must not be null", nameof(units));
            int n = unit.Regions.Length;
            if (unit.Walls.Regions.Length != n || unit.Infill.Regions.Length != n)
            {
                throw StructFailure("unit (" + Fmt(unit.Unit.Group.Value) + ", " + Fmt(unit.Unit.GroupLayer)
                    + ") has mismatched region counts in P4 / P5 / P6");
            }

            for (int j = 0; j < n; j++)
            {
                RegionDescriptor d = unit.Regions[j];
                if (d.Group != unit.Unit.Group || d.Layer.Index != unit.Unit.GroupLayer)
                {
                    throw StructFailure("region " + Fmt(j) + " of unit (" + Fmt(unit.Unit.Group.Value) + ", "
                        + Fmt(unit.Unit.GroupLayer) + ") belongs to another unit");
                }

                var owner = new ObjectRef(d.ObjectIndex, d.Instance);
                FlushTargets? flushTargets = flush?.Targets(outputLayer, unit.Unit.Group.Value, j);

                // 有冲刷改派表时只换刀的内墙耗材由改派表的层集合给出（墙不可覆盖时才计入），见下方补空块。
                if (flushTargets is null)
                {
                    foreach ((FilamentId rf, ToolId rt) in ReservedFilaments(d, unit.Walls.Regions[j]))
                    {
                        reserved[rf.Value] = rt;
                    }
                }

                if (flushTargets is not FlushTargets t)
                {
                    if (!AddRoleItems(items, owner, unit, j, FlushParts.All))
                    {
                        items.Add(new Item(d.Filament, d.Tool, owner, unit, j, FlushParts.All));
                    }

                    continue;
                }

                if (AddPerPathItems(items, flush!, outputLayer, owner, unit, j, t))
                {
                    continue;
                }

                // 三部分按目标耗材合并成至多三项（目标相同的部分同一项；不改派的部分按区域耗材，带用途耗材时按用途拆块）。
                FlushParts done = FlushParts.None;
                foreach (FlushParts part in (ReadOnlySpan<FlushParts>)[FlushParts.Walls, FlushParts.Sparse, FlushParts.Rest])
                {
                    if ((done & part) != 0)
                    {
                        continue;
                    }

                    FlushTarget? target = t.Of(part);
                    FlushParts mask = FlushParts.None;
                    foreach (FlushParts q in (ReadOnlySpan<FlushParts>)[FlushParts.Walls, FlushParts.Sparse, FlushParts.Rest])
                    {
                        if (t.Of(q) == target)
                        {
                            mask |= q;
                        }
                    }

                    done |= mask;
                    if (target is FlushTarget to)
                    {
                        items.Add(new Item(to.Filament, flush!.ToolOf(to.Filament), owner, unit, j, mask) { Overridden = to.Overridden });
                    }
                    else if (!AddRoleItems(items, owner, unit, j, mask))
                    {
                        items.Add(new Item(d.Filament, d.Tool, owner, unit, j, mask));
                    }
                }
            }
        }

        // 冲刷改派的层耗材集合中本层没有路径的耗材（按用途耗材时整部分被改派走）：照只换刀的块补空块。
        foreach (int f in flush?.Set(outputLayer) ?? (IEnumerable<int>)[])
        {
            if (!reserved.ContainsKey(f))
            {
                reserved[f] = flush!.ToolOf(new FilamentId(f));
            }
        }

        // 支撑耗材限定钉入而没有路径的耗材：照只换刀的块补空块。
        foreach (KeyValuePair<int, ToolId> r in support?.Reserved ?? [])
        {
            reserved[r.Key] = r.Value;
        }

        // 只有支撑的（耗材，实例）：另加一项（区域号 −1，不排区域；支撑耗材的块访问该实例）。
        if (support is { IsEmpty: false })
        {
            foreach ((FilamentId f, ObjectRef owner, ToolId tool) in support.Keys())
            {
                if (!items.Exists(x => x.Filament == f && x.Owner == owner))
                {
                    items.Add(new Item(f, tool, owner, null!, -1, FlushParts.None));
                }
            }
        }

        // 改派后物体 brim 所在的块：按改派表层内顺序第一个访问该实例的耗材（无改派时为 brim 耗材，即该物体第 0 层区域耗材号的最小值）。
        Dictionary<ObjectRef, FilamentId>? brimFilament = null;
        if (brim is not null && flush is not null)
        {
            brimFilament = [];
            FilamentId[] order = flush.Order(outputLayer);
            foreach (Item it in items)
            {
                if (!HasPaths(it))
                {
                    continue;
                }

                if (!brimFilament.TryGetValue(it.Owner, out FilamentId cur) || Array.IndexOf(order, it.Filament) < Array.IndexOf(order, cur))
                {
                    brimFilament[it.Owner] = it.Filament;
                }
            }
        }

        // 按墙圈分组的手动图案：brim 耗材取首层外墙各组展开的最小值，可能本层不访问该实例（只换刀的空块）。
        // 原版 brim 不随该耗材，而在第一次来访该实例时打：草稿放到有路径访问该实例的最小耗材，P7t 定块序后再移到第一次来访的块。
        if (brim is not null && brimFilament is null)
        {
            foreach (Brim.InstanceBrim b in brim.Instances)
            {
                bool rings = false, visited = false;
                FilamentId? first = null;
                foreach (Item it in items)
                {
                    if (it.Owner != b.Owner || it.Region < 0)
                    {
                        continue;
                    }

                    rings |= it.Unit.Regions[it.Region].Roles?.Rings is not null;
                    if (HasPaths(it))
                    {
                        visited |= it.Filament == b.Filament;
                        first = first is FilamentId cur && cur.Value <= it.Filament.Value ? cur : it.Filament;
                    }
                }

                if (rings && !visited && first is FilamentId pick)
                {
                    brimFilament ??= [];
                    brimFilament[b.Owner] = pick;
                }
            }
        }

        // 键 (Filament, ObjectRef, 组, 区域) 在受支持输入中唯一；稳定排序只为与输入次序无关的报错位置。
        Item[] sorted = [.. items];
        StableSort.Sort(sorted, ItemOrder.Instance);

        // 冲刷改派的两遍（照原版）：本层有改派时，各块先按访问顺序打改派来的部分，再打其余部分；首访的 brim 在第一遍；支撑不被改派（U1 不调吸收分配），在第二遍首访时打。
        bool anyOverridden = false;
        foreach (Item it in sorted)
        {
            anyOverridden |= it.Region >= 0 && it.Overridden;
        }

        var orderer = new InstanceOrderer(cancellationToken);
        var slices = new LayerSlices(units, objects, cancellationToken);
        var blocks = new List<ToolBlock>();
        var blockPlans = new List<(BlockPlan? Plan, FilamentId Filament, ToolId Tool)>();
        var brimDone = new HashSet<ObjectRef>();
        int i = 0;
        while (i < sorted.Length)
        {
            FilamentId filament = sorted[i].Filament;
            ToolId tool = sorted[i].Tool;
            int blockStart = i;
            while (i < sorted.Length && sorted[i].Filament == filament)
            {
                if (sorted[i].Tool != tool)
                {
                    throw StructFailure("filament " + Fmt(filament.Value) + " is mapped to more than one tool in output layer " + Fmt(outputLayer));
                }

                i++;
            }

            cancellationToken.ThrowIfCancellationRequested();
            BlockPlan? bp = PlanBlock(sorted.AsSpan(blockStart, i - blockStart), filament, tool, outputLayer, objects, brim, brimFilament, brimDone, support,
                slices, orderer, anyOverridden, tourStart, fillSignature, instanceLevel, islandOrder, cancellationToken);
            List<PathSegment> segments = bp?.Emit(bp.ProvisionalStart) ?? [];
            if (segments.Count > 0)
            {
                var block = new ToolBlock(filament, tool, segments);
                afterEmit?.Invoke(block);
                blocks.Add(block);
                blockPlans.Add((bp!, filament, tool));
            }
        }

        // 只换刀的块（照原版：层耗材集合中的每个耗材都换刀，不论有无路径）：保留的内墙耗材本层没有块时补一个空块，按耗材号插入（P7 的块按耗材号升序）。
        foreach (KeyValuePair<int, ToolId> r in reserved)
        {
            var f = new FilamentId(r.Key);
            int at = blocks.FindIndex(b => b.Filament.Value >= r.Key);
            if (at >= 0 && blocks[at].Filament == f)
            {
                continue;
            }

            at = at < 0 ? blocks.Count : at;
            blocks.Insert(at, new ToolBlock(f, r.Value, []) { Reserved = true });
            blockPlans.Insert(at, (null, f, r.Value));
        }

        if (brim is not null)
        {
            foreach (Brim.InstanceBrim b in brim.Instances)
            {
                if (!brimDone.Contains(b.Owner))
                {
                    // brim 耗材 = 该物体第 0 层区域耗材号的最小值，该耗材的块必访问该实例；没访问到即构造不一致。
                    throw StructFailure("object brim of object " + Fmt(b.Owner.ObjectIndex.Value) + " instance " + Fmt(b.Owner.Instance.Value)
                        + " has no block of its brim filament " + Fmt(BrimFilament(b, brimFilament).Value) + " visiting the instance in output layer " + Fmt(outputLayer));
                }
            }
        }

        // 块首重排：P7t 之后按实际喷嘴位置重出同一块，片段结构与路径集合不变，只改串接与进入点。
        // brim 移块：按"实例 → 打 brim 的耗材"重出草稿，之后的块首重排沿用同一指派。
        IReadOnlyList<FilamentId>? flushOrder = flush?.CheckOrder(outputLayer);
        ToolBlock Emit(int k, Point2? start, IReadOnlyDictionary<ObjectRef, FilamentId>? brimAt, bool startDefined = true)
        {
            if (blockPlans[k].Plan is not BlockPlan p)
            {
                return new ToolBlock(blockPlans[k].Filament, blockPlans[k].Tool, []) { Reserved = true };
            }

            var block = new ToolBlock(blockPlans[k].Filament, blockPlans[k].Tool, p.Emit(start ?? p.ProvisionalStart, brimAt, startDefined));
            afterEmit?.Invoke(block);
            return block;
        }
        IReadOnlyDictionary<ObjectRef, IReadOnlyList<ObjectRef>>? brimGroups = brim?.CombinedGroups() is { Count: > 0 } bg ? bg : null;
        LayerToolpaths Build(IReadOnlyDictionary<ObjectRef, FilamentId>? brimAt)
        {
            ToolBlock[] drafts = [.. blocks];
            if (brimAt is not null)
            {
                for (int k = 0; k < drafts.Length; k++)
                {
                    drafts[k] = Emit(k, null, brimAt);
                }
            }

            return new LayerToolpaths(outputLayer, zNm, drafts)
            {
                PreserveOrder = preserveOrder,
                PreserveOrderByObject = preserveByObject,
                FlushOrder = flushOrder,
                FlushSet = flush?.Set(outputLayer),
                Replan = (k, start, defined) => Emit(k, start, brimAt, defined),
                WithBrimAt = Build,
                BrimGroups = brimGroups,
                OrphanWallLoops = orderer.OrphanLoops,
            };
        }

        return Build(null);
    }

    /// <summary>
    /// 有改派的层上按墙圈分组的墙整串出（照原版 is_anything_overridden：不按墙圈拆，外墙、内墙按 wall_extruder_id / inner_wall_extruder_id 整串解析，仍按类拆；
    /// 该耗材不在本层耗材表时由本层最后一个耗材打印）。层耗材集合与层内次序不变（仍按展开求）。没有墙圈分组的区域原样。
    /// </summary>
    private static IReadOnlyList<LayerPathUnit> WholeStringWalls(IReadOnlyList<LayerPathUnit> units, FlushOverridePlan flush, int outputLayer)
    {
        IReadOnlySet<int> set = flush.Set(outputLayer);
        FilamentId[] order = flush.Order(outputLayer);
        (FilamentId, ToolId) InLayer(FilamentId f, ToolId t) =>
            set.Contains(f.Value) || order.Length == 0 ? (f, t) : (order[^1], flush.ToolOf(order[^1]));

        LayerPathUnit[]? result = null;
        for (int u = 0; u < units.Count; u++)
        {
            LayerPathUnit unit = units[u];
            RegionDescriptor[]? regions = null;
            for (int j = 0; j < unit.Regions.Length; j++)
            {
                RegionDescriptor d = unit.Regions[j];
                if (d.Roles is not { Rings: not null } r)
                {
                    continue;
                }

                RoleFilaments f = r.Filaments;
                RoleTools t = r.Tools;
                (FilamentId ow, ToolId owt) = r.Rings.Outer is null ? (f.OuterWall, t.OuterWall) : InLayer(f.OuterWall, t.OuterWall);
                (FilamentId iw, ToolId iwt) = r.Rings.Inner is null ? (f.InnerWall, t.InnerWall) : InLayer(f.InnerWall, t.InnerWall);
                var roles = new RegionRoles(f with { OuterWall = ow, InnerWall = iw }, t with { OuterWall = owt, InnerWall = iwt });
                regions ??= unit.Regions.ToArray();
                regions[j] = d.WithRoles(roles);
            }

            if (regions is not null)
            {
                result ??= [.. units];
                result[u] = unit.WithRegions(regions);
            }
        }

        return result ?? units;
    }

    /// <summary>
    /// 按墙圈分组的手动图案的层内收集次序（照原版 collect_extruders）：物体按下标、每个物体取下标最小的实例，区域按（组，区域下标）；
    /// 每个区域有墙时先外墙用途（分组图案按各组由外到内展开），再内墙用途（同上，只在 <see cref="RegionWalls.ReservesInnerFilament"/> 时），再按内部实心、顶面、底面、稀疏、墙间间隙的次序加本层有路径的填充耗材。
    /// 每个物体收完后去重：本层已有分组展开出两个以上耗材时保序去重，否则升序去重。全层都没有这样的展开时返回 null（照常按冲刷排序）。
    /// </summary>
    /// <remarks><paramref name="skip"/> 按（组，区域下标）给出全可被改派、不收的墙 / 填充（<see cref="FlushOverridePlan.SkipOf"/>）；null 为都收。</remarks>
    internal static IReadOnlyList<FilamentId>? PreservedOrderOf(IReadOnlyList<LayerPathUnit> units, Func<int, int, CollectSkip>? skip) => CollectedOrder(units, skip);

    /// <summary>逐件打印各物体本层的收集次序（同 <see cref="CollectedOrder"/>，只收该物体的区域）；为 null 的物体不入表。</summary>
    private static Dictionary<int, IReadOnlyList<FilamentId>> CollectedOrderByObject(IReadOnlyList<LayerPathUnit> units, Func<int, int, CollectSkip>? skip)
    {
        var objects = new SortedSet<int>();
        foreach (LayerPathUnit unit in units)
        {
            foreach (RegionDescriptor d in unit.Regions)
            {
                objects.Add(d.ObjectIndex.Value);
            }
        }

        var result = new Dictionary<int, IReadOnlyList<FilamentId>>();
        foreach (int obj in objects)
        {
            if (CollectedOrder(units, skip, obj) is { } order)
            {
                result[obj] = order;
            }
        }

        return result;
    }

    private static List<FilamentId>? CollectedOrder(IReadOnlyList<LayerPathUnit> units, Func<int, int, CollectSkip>? skip, int? onlyObject = null)
    {
        bool anyRings = false;
        foreach (LayerPathUnit unit in units)
        {
            foreach (RegionDescriptor d in unit.Regions)
            {
                anyRings |= d.Roles?.Rings is not null && (onlyObject is null || d.ObjectIndex.Value == onlyObject);
            }
        }

        if (!anyRings)
        {
            return null;
        }

        var byObject = new SortedDictionary<int, (int Instance, List<(int Group, int Unit, int Region)> Regions)>();
        for (int u = 0; u < units.Count; u++)
        {
            LayerPathUnit unit = units[u];
            for (int j = 0; j < unit.Regions.Length; j++)
            {
                RegionDescriptor d = unit.Regions[j];
                int obj = d.ObjectIndex.Value, inst = d.Instance.Value;
                if (onlyObject is not null && obj != onlyObject)
                {
                    continue;
                }

                if (!byObject.TryGetValue(obj, out var entry) || inst < entry.Instance)
                {
                    entry = (inst, []);
                    byObject[obj] = entry;
                }

                if (inst == entry.Instance)
                {
                    entry.Regions.Add((unit.Unit.Group.Value, u, j));
                }
            }
        }

        var list = new List<FilamentId>();
        bool preserve = false;
        foreach ((int _, (int _, List<(int Group, int Unit, int Region)> regions)) in byObject)
        {
            StableSort.Sort(regions, Comparer<(int Group, int Unit, int Region)>.Create((a, b) => a.Group != b.Group ? a.Group.CompareTo(b.Group) : a.Region.CompareTo(b.Region)));
            foreach ((int g, int u, int j) in regions)
            {
                RegionDescriptor d = units[u].Regions[j];
                CollectSkip skipped = skip?.Invoke(g, j) ?? default;
                RegionWalls walls = units[u].Walls.Regions[j];
                RegionInfill infill = units[u].Infill.Regions[j];
                RegionRoles r = RolesOf(d);
                if ((walls.HasWalls || walls.OverhangPerimeters.Count > 0) && !skipped.Walls)
                {
                    if (r.Rings?.Outer is { } ot)
                    {
                        preserve |= ot.Preserves;
                        foreach ((FilamentId f, ToolId _) in ot.Ordered)
                        {
                            list.Add(f);
                        }
                    }
                    else
                    {
                        list.Add(r.Filaments.OuterWall);
                    }

                    if (walls.ReservesInnerFilament)
                    {
                        if (r.Rings?.Inner is { } it)
                        {
                            preserve |= it.Preserves;
                            foreach ((FilamentId f, ToolId _) in it.Ordered)
                            {
                                list.Add(f);
                            }
                        }
                        else
                        {
                            list.Add(r.Filaments.InnerWall);
                        }
                    }
                }

                FilamentRole[] fillRoles = skipped.Fills ? [] : FillRoles(infill);
                foreach (FilamentRole role in (ReadOnlySpan<FilamentRole>)[FilamentRole.Solid, FilamentRole.Top, FilamentRole.Bottom, FilamentRole.Sparse, FilamentRole.OuterWall])
                {
                    for (int k = 0; k < fillRoles.Length; k++)
                    {
                        if (fillRoles[k] == role)
                        {
                            list.Add((infill.Paths[k].Roles ?? r).Filaments.Of(role));
                        }
                    }
                }
            }

            var seen = new HashSet<FilamentId>();
            var next = new List<FilamentId>(list.Count);
            foreach (FilamentId f in list)
            {
                if (seen.Add(f))
                {
                    next.Add(f);
                }
            }

            if (!preserve)
            {
                StableSort.Sort(next, Comparer<FilamentId>.Default);
            }

            list = next;
        }

        return preserve ? list : null;
    }

    private static FilamentId BrimFilament(Brim.InstanceBrim b, Dictionary<ObjectRef, FilamentId>? byFlush) =>
        byFlush is not null && byFlush.TryGetValue(b.Owner, out FilamentId f) ? f : b.Filament;

    /// <summary>区域项选中的部分是否有路径（墙环或对应角色的填充路径）。</summary>
    private static bool HasPaths(in Item item)
    {
        if (item.Region < 0)
        {
            return false; // 只有支撑的项（S6）
        }

        if ((item.Parts & FlushParts.Walls) != 0 && item.Unit.Walls.Regions[item.Region].HasWalls)
        {
            return true;
        }

        foreach (FlushParts part in PathParts(item.Unit.Infill.Regions[item.Region]))
        {
            if ((item.Parts & part) != 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 填充路径所属的墙组成员（原版逐 LayerRegion 改派）：成员按路径的（区域配置表项，用途耗材）区分，集合按首个非间隙路径。
    /// 返回各路径的成员号；<paramref name="keys"/>[0] 恒为区域描述本身（两项都为 null），其余按首次出现编号。
    /// </summary>
    internal static int[] FillMembers(RegionInfill infill, out List<(RegionConfigRef? Config, RegionRoles? Roles)> keys)
    {
        ArgumentNullException.ThrowIfNull(infill);
        ReadOnlySpan<InfillPath> all = infill.Paths;
        var lead = new Dictionary<int, int>();
        for (int f = 0; f < all.Length; f++)
        {
            InfillPath x = all[f];
            if (x.Collection >= 0 && x.Role != ExtrusionRole.GapInfill && (!lead.TryGetValue(x.Collection, out int l) || all[l].CollectionIndex > x.CollectionIndex))
            {
                lead[x.Collection] = f;
            }
        }

        keys = [(null, null)];
        var member = new int[all.Length];
        for (int f = 0; f < all.Length; f++)
        {
            InfillPath m = all[f].Collection >= 0 && lead.TryGetValue(all[f].Collection, out int ml) ? all[ml] : all[f];
            (RegionConfigRef? Config, RegionRoles? Roles) key = (m.Config, m.Roles);
            int at = keys.IndexOf(key);
            if (at < 0)
            {
                at = keys.Count;
                keys.Add(key);
            }

            member[f] = at;
        }

        return member;
    }

    /// <summary>只留成员号为 <paramref name="m"/> 的填充路径（集合整份同成员）；区域与报告不随（改派表只读路径）。</summary>
    internal static RegionInfill MemberFills(RegionInfill infill, int[] member, int m)
    {
        ArgumentNullException.ThrowIfNull(infill);
        ArgumentNullException.ThrowIfNull(member);
        var paths = new List<InfillPath>();
        for (int k = 0; k < member.Length; k++)
        {
            if (member[k] == m)
            {
                paths.Add(infill.Paths[k]);
            }
        }

        return new RegionInfill(paths, [], InfillReport.Empty);
    }

    /// <summary>没有墙的区域墙（成员 1 起只有填充）。</summary>
    internal static RegionWalls EmptyWalls => NoWalls;

    /// <summary>填充区域所属部分：纯内部稀疏填充为 <see cref="FlushParts.Sparse"/>，其余为 <see cref="FlushParts.Rest"/>。</summary>
    internal static FlushParts PartOf(ExtrusionRole role) => role == ExtrusionRole.SparseInfill ? FlushParts.Sparse : FlushParts.Rest;

    /// <summary>各填充路径所属部分（同 <see cref="PartOf"/>；间隙填充随所在填充集合中第一条非间隙填充的路径，原版按集合判可覆盖与改派，与 <see cref="FillRoles"/> 同口径）。</summary>
    internal static FlushParts[] PathParts(RegionInfill infill)
    {
        ArgumentNullException.ThrowIfNull(infill);
        ReadOnlySpan<InfillPath> paths = infill.Paths;
        var first = new Dictionary<int, (int Index, ExtrusionRole Role)>();
        foreach (InfillPath p in paths)
        {
            if (p.Role != ExtrusionRole.GapInfill && p.Collection >= 0
                && (!first.TryGetValue(p.Collection, out (int Index, ExtrusionRole Role) cur) || p.CollectionIndex < cur.Index))
            {
                first[p.Collection] = (p.CollectionIndex, p.Role);
            }
        }

        // 集合内角色不一（如稀疏夹间隙填充）时原版集合角色为 erMixed，只开 flush_into_infill 时不可覆盖：归其余填充（开 flush_into_objects 时归哪部分结果相同）。
        var mixed = new HashSet<int>();
        foreach (InfillPath p in paths)
        {
            if (p.Collection >= 0 && first.TryGetValue(p.Collection, out (int Index, ExtrusionRole Role) lead) && p.Role != lead.Role)
            {
                mixed.Add(p.Collection);
            }
        }

        var result = new FlushParts[paths.Length];
        for (int k = 0; k < paths.Length; k++)
        {
            InfillPath p = paths[k];
            result[k] = p.Collection >= 0 && mixed.Contains(p.Collection)
                ? FlushParts.Rest
                : p.Role == ExtrusionRole.GapInfill && p.Collection >= 0 && first.TryGetValue(p.Collection, out (int Index, ExtrusionRole Role) f)
                ? PartOf(f.Role)
                : PartOf(p.Role);
        }

        return result;
    }

    /// <summary>
    /// 一个实例的 brim 路径（照原版 generate_object_brim 逐圈 extrude_entity；extrude_loop 非 perimeter 时 split_at(last_pos, false)，clip_end(seam_gap)）：
    /// 圈按计划次序（由外向内）输出；每圈从当前点在环上的最近点切开，末端剪去 <see cref="Brim.BrimPlan.LoopClipNm"/>，得开放路径；剪完为空的圈不出。当前点随之移到剪后的末端。返回最后的出口。
    /// </summary>
    internal static (List<ExtrusionPath> Paths, Point2 Exit) BrimPaths(Brim.InstanceBrim b, Brim.BrimPlan plan, Point2 cur)
    {
        ArgumentNullException.ThrowIfNull(b);
        ArgumentNullException.ThrowIfNull(plan);
        ReadOnlySpan<Brim.BrimLoop> loops = b.Loops;
        var paths = new List<ExtrusionPath>(loops.Length);
        foreach (Brim.BrimLoop loop in loops)
        {
            Point2[] ring = LoopEntry.SplitAt(loop.Points, cur);
            var pts = new List<Point2>(ring.Length + 1);
            pts.AddRange(ring);
            pts.Add(ring[0]);
            List<Point2> open = plan.LoopClipNm > 0 ? Support.SupportToolpaths.ClipEnd(pts, plan.LoopClipNm) : pts;
            if (open.Count < 2)
            {
                continue;
            }

            paths.Add(new ExtrusionPath([.. open], false, plan.LineWidthNm, plan.HeightNm, ExtrusionRole.Brim, true, new PathAttributes(0, LoopWithGap: true), null));
            cur = open[^1];
        }

        return (paths, cur);
    }

    /// <summary>实例片段起点 P_inst = （放置后包围盒最小 x，最大 y）。</summary>
    internal static Point2 InstanceStart(ObjectTable objects, ObjectRef owner)
    {
        BoundingBox2 box = InstanceBounds(objects, owner);
        return new Point2(box.Min.X, box.Max.Y);
    }

    /// <summary>实例中心（放置后包围盒中心，整数截断）：原版物体坐标原点（实例 shift）的对应点。</summary>
    internal static Point2 InstanceCenter(ObjectTable objects, ObjectRef owner)
    {
        BoundingBox2 box = InstanceBounds(objects, owner);
        return new Point2((box.Min.X + box.Max.X) / 2, (box.Min.Y + box.Max.Y) / 2);
    }

    /// <summary>实例放置后的包围盒（非空）。</summary>
    internal static BoundingBox2 InstanceBounds(ObjectTable objects, ObjectRef owner)
    {
        if ((uint)owner.ObjectIndex.Value >= (uint)objects.Objects.Length)
        {
            throw StructFailure("object " + Fmt(owner.ObjectIndex.Value) + " is not in the object table");
        }

        ReadOnlySpan<ObjectInstanceInfo> instances = objects[owner.ObjectIndex].Instances;
        if ((uint)owner.Instance.Value >= (uint)instances.Length)
        {
            throw StructFailure("instance " + Fmt(owner.Instance.Value) + " of object " + Fmt(owner.ObjectIndex.Value) + " is not in the object table");
        }

        BoundingBox2 box = instances[owner.Instance.Value].Bounds;
        if (box.IsEmpty)
        {
            throw StructFailure("instance bounds of object " + Fmt(owner.ObjectIndex.Value) + " are empty");
        }

        return box;
    }

    internal static PipelineFailureException StructFailure(string message) =>
        new(GeoErrorCategory.ConstructionInconsistency, Messages.MessageTable.Text(StructCode, ("detail", message)));

    internal static PipelineFailureException WallFailure(string message) =>
        new(GeoErrorCategory.ConstructionInconsistency, Messages.MessageTable.Text(WallCode, ("detail", message)));

    /// <summary>
    /// 原版按区域<b>配置</b>的外墙、内墙耗材号判是否把墙拆成外墙、内墙两份（先外后内，不看 wall_sequence）：
    /// 混色号按层解析成同一个头时照样拆（照 RC1，比的是 <c>region.config()</c>）。
    /// </summary>
    private static bool ConfiguredSplit(RegionDescriptor d) =>
        d.IdentityRoles is var r && r.OuterWall != r.InnerWall;

    private static RegionOrderInput InputOf(in Item item, ObjectTable objects, Point2? start)
    {
        LayerPathUnit unit = item.Unit;
        RegionDescriptor d = item.Descriptor;
        WallSelection select = WallSelection.All;
        RegionWalls walls = (item.Parts & FlushParts.Walls) != 0 ? unit.Walls.Regions[item.Region] : NoWalls;
        RegionInfill infill = item.Parts == FlushParts.All ? unit.Infill.Regions[item.Region] : FillsOf(unit.Infill.Regions[item.Region], item.Parts);
        Func<int, bool>? wallKeep = null;
        bool keepExtras = false, classSplit = false;
        if (item.RoleSplit && RolesOf(d) is { Rings: { } rings } ringRoles)
        {
            // 按墙圈分组的手动图案：逐个墙实体按（类，墙圈）取耗材，只留本块的。悬垂额外外墙为外墙一类、墙圈 1（原版 inset_idx 未设，非外墙角色按 1）。
            FilamentId self = item.Filament;
            RegionWalls rw = walls;
            wallKeep = e => (e >= 0
                ? ringRoles.WallOf(rw.Loops[e].WallIndex == 1, rw.Loops[e].WallIndex - 1)
                : ringRoles.WallOf(rw.Lines[~e].Role == ExtrusionRole.OuterWall, rw.Lines[~e].WallIndex - 1)).Filament == self;
            keepExtras = ringRoles.WallOf(true, 1).Filament == self;
            classSplit = rings.ClassSplit;
            select = WallSelection.Rings;
            bool any = keepExtras && walls.OverhangPerimeters.Count > 0;
            for (int k = 0; !any && k < walls.Loops.Length; k++)
            {
                any = wallKeep(k);
            }

            for (int k = 0; !any && k < walls.Lines.Count; k++)
            {
                any = wallKeep(~k);
            }

            if (!any)
            {
                walls = NoWalls;
                select = WallSelection.All;
                wallKeep = null;
            }

            infill = FillsOf(unit.Infill.Regions[item.Region], d, item.Filament, item.Parts);
        }
        else if (item.RoleSplit)
        {
            RoleFilaments roles = RolesOf(d).Filaments;
            select = (roles.OuterWall == item.Filament, roles.InnerWall == item.Filament) switch
            {
                (true, true) => ConfiguredSplit(d) ? WallSelection.OuterThenInner : WallSelection.All,
                (true, false) => WallSelection.Outer,
                (false, true) => WallSelection.Inner,
                _ => WallSelection.None,
            };
            if (select == WallSelection.None)
            {
                walls = NoWalls;
                select = WallSelection.All;
            }

            // 用途与部分都按整个区域的填充求（间隙填充随所在集合），再一起筛，免得先筛掉集合首条后间隙填充的归属改变。
            infill = FillsOf(unit.Infill.Regions[item.Region], d, item.Filament, item.Parts);
        }
        else if ((item.Parts & FlushParts.Walls) != 0 && ConfiguredSplit(d))
        {
            select = WallSelection.OuterThenInner; // 外墙、内墙耗材不同而整份墙交给一个耗材（冲刷改派 / 代打 / 混色本层解析为同一头）
        }

        if (item.FillMask is bool[] mask)
        {
            infill = MaskedFills(unit.Infill.Regions[item.Region], mask, item.RoleSplit ? FlushParts.None : item.Parts);
        }

        return new RegionOrderInput(
            walls,
            infill,
            d.Layer.ThicknessNm,
            unit.Unit.GroupLayer == 0 && d.Layer.BottomNm == 0, // 按组层判定首层；有筏时物体首层不是首层（层底为抬升，原版 on_first_layer）
            new PathSource(unit.Unit.Group, unit.Unit.GroupLayer, item.Region) { Config = d.Config },
            start ?? InstanceStart(objects, item.Owner)) // 有 brim 时取 brim 出口
        {
            LowerOutline = unit.LowerOutline,
            WallLowerOutline = d.WallRunBottomNm is long wb && unit.WallLowerOutlines is { } wl && wl.TryGetValue(wb, out PolygonSet? w) ? w : null,
            SplitLowerOutline = d.WallSplitBottomNm is long sb && unit.SplitLowerOutlines is { } sl && sl.TryGetValue(sb, out PolygonSet? c) ? c : null,
            CurledBelow = unit.CurledBelow,
            Origin = InstanceCenter(objects, item.Owner),
            WallHeightNm = d.WallRun?.HeightNm ?? 0,
            SplitHeightNm = d.WallSplit is { Count: > 1 } split ? split.HeightNm : 0,
            SplitCoarseOuter = d.WallSplit?.CoarseIsOuter ?? false,
            WallSelect = select,
            WallKeep = wallKeep,
            KeepExtras = keepExtras,
            ClassSplit = classSplit,
            NoScarf = unit.LocalZClipped,
            NoSeamGap = unit.LocalZNoSeamGap,
        };
    }

    /// <summary>区域描述的用途耗材；没有按用途耗材时六个用途都取区域耗材与区域的头。</summary>
    private static RegionRoles RolesOf(RegionDescriptor d) => d.Roles ?? new RegionRoles(RoleFilaments.Uniform(d.Filament), RoleTools.Uniform(d.Tool));

    private static bool HasRoles(LayerPathUnit unit, int region) => HasRoles(unit.Regions[region], unit.Infill.Regions[region]);

    internal static bool HasRoles(RegionDescriptor d, RegionInfill infill)
    {
        ArgumentNullException.ThrowIfNull(d);
        ArgumentNullException.ThrowIfNull(infill);
        if (d.Roles is not null)
        {
            return true;
        }

        foreach (InfillPath p in infill.Paths)
        {
            if (p.Roles is not null)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 按用途耗材拆块：区域项按各路径实际打印的耗材拆成每个耗材一项，各进该耗材的块。墙：外墙（墙序号 1 的环、外墙角色的开放线、悬垂额外外墙）取外墙耗材，其余取内墙耗材；
    /// 填充按 <see cref="FillRoleOf"/>。区域与路径都不带用途耗材时返回 false。
    /// </summary>
    /// <summary>
    /// 逐路径定目标：区域的填充分属多个墙组成员，或某部分为"只代打缺席耗材"时，每条填充路径按所属成员的目标与自己的打印耗材（<see cref="FlushOverridePlan.Resolve"/>）定块；墙按成员 0 的目标。
    /// 目标相同的路径（与墙）合成一项，不改派的按打印耗材合项。不需要时返回 false。
    /// </summary>
    private static bool AddPerPathItems(List<Item> items, FlushOverridePlan flush, int layer, ObjectRef owner, LayerPathUnit unit, int region, FlushTargets t0)
    {
        RegionDescriptor d = unit.Regions[region];
        RegionInfill infill = unit.Infill.Regions[region];
        int[] member = FillMembers(infill, out List<(RegionConfigRef? Config, RegionRoles? Roles)> keys);
        bool missingOnly = t0.Sparse is { MissingOnly: true } || t0.Rest is { MissingOnly: true };
        var memberTargets = new FlushTargets[keys.Count];
        memberTargets[0] = t0;
        for (int m = 1; m < keys.Count; m++)
        {
            memberTargets[m] = flush.Targets(layer, unit.Unit.Group.Value, region, m) ?? new FlushTargets(null, null, null);
            missingOnly |= memberTargets[m].Sparse is { MissingOnly: true } || memberTargets[m].Rest is { MissingOnly: true };
        }

        if (keys.Count == 1 && !missingOnly)
        {
            return false;
        }

        RegionRoles roles = RolesOf(d);
        bool split = HasRoles(unit, region);
        List<(FilamentId Filament, ToolId Tool, FlushParts Parts)> used = PrintFilaments(d, unit.Walls.Regions[region], infill);
        ToolId ToolOfOwn(FilamentId f)
        {
            int at = used.FindIndex(u => u.Filament == f);
            return at >= 0 ? used[at].Tool : d.Tool;
        }

        // 组键：（目标, 不改派时的打印耗材）。
        var groups = new List<(FlushTarget? Target, FilamentId? Own, FlushParts Parts, bool[] Mask)>();
        int GroupOf(FlushTarget? target, FilamentId? own)
        {
            int at = groups.FindIndex(g => g.Target == target && g.Own == own);
            if (at < 0)
            {
                at = groups.Count;
                groups.Add((target, own, FlushParts.None, new bool[infill.Paths.Length]));
            }

            return at;
        }

        if (unit.Walls.Regions[region].HasWalls || unit.Walls.Regions[region].OverhangPerimeters.Count > 0)
        {
            if (t0.Walls is FlushTarget tw)
            {
                int g = GroupOf(tw, null);
                groups[g] = groups[g] with { Parts = groups[g].Parts | FlushParts.Walls };
            }
            else
            {
                foreach ((FilamentId f, ToolId _, FlushParts p) in split ? used : [(d.Filament, d.Tool, FlushParts.Walls)])
                {
                    if ((p & FlushParts.Walls) != 0)
                    {
                        int g = GroupOf(null, split ? f : d.Filament);
                        groups[g] = groups[g] with { Parts = groups[g].Parts | FlushParts.Walls };
                    }
                }
            }
        }

        FilamentRole[] fillRoles = FillRoles(infill);
        FlushParts[] parts = PathParts(infill);
        for (int k = 0; k < parts.Length; k++)
        {
            FilamentId own = (infill.Paths[k].Roles ?? roles).Filaments.Of(fillRoles[k]);
            FlushTarget? target = flush.Resolve(layer, memberTargets[member[k]].Of(parts[k]), own);
            int g = target is null ? GroupOf(null, split ? own : d.Filament) : GroupOf(target, null);
            groups[g].Mask[k] = true;
            groups[g] = groups[g] with { Parts = groups[g].Parts | parts[k] };
        }

        foreach ((FlushTarget? target, FilamentId? own, FlushParts p, bool[] mask) in groups)
        {
            if (target is FlushTarget to)
            {
                items.Add(new Item(to.Filament, flush.ToolOf(to.Filament), owner, unit, region, p) { Overridden = to.Overridden, FillMask = mask });
            }
            else if (split)
            {
                items.Add(new Item(own!.Value, ToolOfOwn(own.Value), owner, unit, region, p) { RoleSplit = true, FillMask = mask });
            }
            else
            {
                items.Add(new Item(d.Filament, d.Tool, owner, unit, region, p) { FillMask = mask });
            }
        }

        return true;
    }

    private static bool AddRoleItems(List<Item> items, ObjectRef owner, LayerPathUnit unit, int region, FlushParts parts)
    {
        if (!HasRoles(unit, region))
        {
            return false;
        }

        List<(FilamentId Filament, ToolId Tool, FlushParts Parts)> used = PrintFilaments(unit.Regions[region], unit.Walls.Regions[region], unit.Infill.Regions[region]);
        foreach ((FilamentId f, ToolId tool, FlushParts p) in used)
        {
            if ((p & parts) != 0)
            {
                items.Add(new Item(f, tool, owner, unit, region, parts) { RoleSplit = true });
            }
        }

        return used.Count > 0;
    }

    /// <summary>区域本层各路径实际打印的耗材与头，按首次出现的次序（墙、填充）；没有路径时为空。不带用途耗材的区域只有区域耗材。P7 拆块与 P7t 的层耗材集合同一口径。</summary>
    /// <summary>
    /// 区域本层只换刀、不打印的内墙耗材（原版：区域有墙且 <c>wall_loops</c> &gt; 1 时内墙耗材计入本层）；内墙耗材同外墙或区域不带用途耗材时不计。
    /// 分割墙层高去掉外墙类时外墙耗材同样计入（先外后内，原版 emplace 次序）。本层有该用途路径时该耗材另有块，补块时跳过。
    /// </summary>
    internal static IReadOnlyList<(FilamentId Filament, ToolId Tool)> ReservedFilaments(RegionDescriptor d, RegionWalls walls)
    {
        ArgumentNullException.ThrowIfNull(d);
        ArgumentNullException.ThrowIfNull(walls);
        if (d.Roles is not { } r || !(walls.HasWalls || walls.OverhangPerimeters.Count > 0))
        {
            return [];
        }

        var list = new List<(FilamentId Filament, ToolId Tool)>(2);
        if (r.Rings?.Outer is { } outerRings)
        {
            // 外墙为分组图案（原版：区域有墙即把外墙用途按 ordered_perimeter_extruders 展开计入）。
            list.AddRange(outerRings.Ordered);
        }
        else if (walls.ReservesOuterFilament)
        {
            list.Add((r.Filaments.OuterWall, r.Tools.OuterWall));
        }

        if (walls.ReservesInnerFilament)
        {
            if (r.Rings?.Inner is { } innerRings)
            {
                list.AddRange(innerRings.Ordered);
            }
            else
            {
                list.Add((r.Filaments.InnerWall, r.Tools.InnerWall));
            }
        }

        return list;
    }

    internal static List<(FilamentId Filament, ToolId Tool, FlushParts Parts)> PrintFilaments(RegionDescriptor d, RegionWalls walls, RegionInfill infill)
    {
        ArgumentNullException.ThrowIfNull(d);
        ArgumentNullException.ThrowIfNull(walls);
        ArgumentNullException.ThrowIfNull(infill);
        RegionRoles roles = RolesOf(d);
        var used = new List<(FilamentId Filament, ToolId Tool, FlushParts Parts)>();
        void Use(RegionRoles r, FilamentRole role, FlushParts part)
        {
            FilamentId f = r.Filaments.Of(role);
            ToolId tool = r.Tools.Of(role);
            int at = used.FindIndex(u => u.Filament == f);
            if (at < 0)
            {
                used.Add((f, tool, part));
            }
            else
            {
                used[at] = (f, used[at].Tool, used[at].Parts | part);
            }
        }

        bool outer = walls.OverhangPerimeters.Count > 0, inner = false;
        foreach (WallLoop l in walls.Loops)
        {
            outer |= l.WallIndex == 1;
            inner |= l.WallIndex != 1;
        }

        foreach (WallLine l in walls.Lines)
        {
            outer |= l.Role == ExtrusionRole.OuterWall;
            inner |= l.Role != ExtrusionRole.OuterWall;
        }

        if (roles.Rings is not null)
        {
            void UseWall((FilamentId Filament, ToolId Tool) w)
            {
                int at = used.FindIndex(u => u.Filament == w.Filament);
                if (at < 0)
                {
                    used.Add((w.Filament, w.Tool, FlushParts.Walls));
                }
                else
                {
                    used[at] = (w.Filament, used[at].Tool, used[at].Parts | FlushParts.Walls);
                }
            }

            if (walls.OverhangPerimeters.Count > 0)
            {
                UseWall(roles.WallOf(true, 1));
            }

            foreach (WallLoop l in walls.Loops)
            {
                UseWall(roles.WallOf(l.WallIndex == 1, l.WallIndex - 1));
            }

            foreach (WallLine l in walls.Lines)
            {
                UseWall(roles.WallOf(l.Role == ExtrusionRole.OuterWall, l.WallIndex - 1));
            }

            outer = inner = false;
        }

        if (outer)
        {
            Use(roles, FilamentRole.OuterWall, FlushParts.Walls);
        }

        if (inner)
        {
            Use(roles, FilamentRole.InnerWall, FlushParts.Walls);
        }

        FilamentRole[] fillRoles = FillRoles(infill);
        FlushParts[] parts = PathParts(infill);
        for (int k = 0; k < fillRoles.Length; k++)
        {
            Use(infill.Paths[k].Roles ?? roles, fillRoles[k], parts[k]);
        }

        return used;
    }

    /// <summary>区域三部分本层各路径的打印耗材（冲刷改派表用；与 <see cref="PrintFilaments"/> 同一口径）。</summary>
    internal static FlushPartFilaments PartFilaments(RegionDescriptor d, RegionWalls walls, RegionInfill infill)
    {
        List<(FilamentId Filament, ToolId Tool, FlushParts Parts)> used = PrintFilaments(d, walls, infill);
        FilamentId[] Of(FlushParts part) => [.. used.FindAll(u => (u.Parts & part) != 0).ConvertAll(u => u.Filament)];
        return new FlushPartFilaments(Of(FlushParts.Walls), Of(FlushParts.Sparse), Of(FlushParts.Rest));
    }

    /// <summary>
    /// 填充路径的用途（照原版）：顶面、熨烫取顶面；底面、外部桥取底面；内部实心、内部桥取内部实心；其余取稀疏。
    /// 间隙填充随所在填充集合中第一条非间隙填充的路径；集合里只有间隙填充取外墙。
    /// </summary>
    internal static FilamentRole FillRoleOf(ExtrusionRole role) => role switch
    {
        ExtrusionRole.TopSurface or ExtrusionRole.Ironing => FilamentRole.Top,
        ExtrusionRole.BottomSurface or ExtrusionRole.Bridge => FilamentRole.Bottom,
        ExtrusionRole.InternalSolidInfill or ExtrusionRole.InternalBridge => FilamentRole.Solid,
        _ => FilamentRole.Sparse,
    };

    /// <summary>区域各填充路径的用途（同 <see cref="FillRoleOf"/>，间隙填充按所在集合定）。</summary>
    private static FilamentRole[] FillRoles(RegionInfill infill)
    {
        ReadOnlySpan<InfillPath> paths = infill.Paths;
        var first = new Dictionary<int, (int Index, ExtrusionRole Role)>();
        foreach (InfillPath p in paths)
        {
            if (p.Role != ExtrusionRole.GapInfill && p.Collection >= 0
                && (!first.TryGetValue(p.Collection, out (int Index, ExtrusionRole Role) cur) || p.CollectionIndex < cur.Index))
            {
                first[p.Collection] = (p.CollectionIndex, p.Role);
            }
        }

        var result = new FilamentRole[paths.Length];
        for (int k = 0; k < paths.Length; k++)
        {
            InfillPath p = paths[k];
            if (p.Role != ExtrusionRole.GapInfill)
            {
                result[k] = FillRoleOf(p.Role);
            }
            else
            {
                result[k] = p.Collection >= 0 && first.TryGetValue(p.Collection, out (int Index, ExtrusionRole Role) f) ? FillRoleOf(f.Role) : FilamentRole.OuterWall;
            }
        }

        return result;
    }

    /// <summary>只留打印耗材为 <paramref name="filament"/>、属于 <paramref name="parts"/> 的填充路径（按用途耗材拆块；链与集合同用途，整链保留）。区域不随拆分（P7 不读）。</summary>
    private static RegionInfill FillsOf(RegionInfill infill, RegionDescriptor d, FilamentId filament, FlushParts parts)
    {
        RegionRoles roles = RolesOf(d);
        FilamentRole[] fillRoles = FillRoles(infill);
        FlushParts[] of = PathParts(infill);
        var paths = new List<InfillPath>();
        for (int k = 0; k < fillRoles.Length; k++)
        {
            InfillPath p = infill.Paths[k];
            if ((parts & of[k]) != 0 && (p.Roles ?? roles).Filaments.Of(fillRoles[k]) == filament)
            {
                paths.Add(p);
            }
        }

        return new RegionInfill(paths, [], InfillReport.Empty);
    }

    private static readonly RegionWalls NoWalls = new([], [], default, [], 0, false);

    /// <summary>只留掩码为真的填充路径；区域按 <paramref name="areaParts"/> 筛（同 <see cref="FillsOf(RegionInfill, FlushParts)"/>；按用途拆块时不带区域）。</summary>
    private static RegionInfill MaskedFills(RegionInfill infill, bool[] mask, FlushParts areaParts)
    {
        var paths = new List<InfillPath>();
        for (int k = 0; k < mask.Length; k++)
        {
            if (mask[k])
            {
                paths.Add(infill.Paths[k]);
            }
        }

        var areas = new List<FillArea>();
        foreach (FillArea a in areaParts == FlushParts.None ? [] : infill.Areas)
        {
            if ((areaParts & PartOf(a.Role)) != 0)
            {
                areas.Add(a);
            }
        }

        return new RegionInfill(paths, areas, InfillReport.Empty);
    }

    /// <summary>只留选中部分的填充路径与区域（链同角色，整链保留）；报告不随拆分（P7 不读）。</summary>
    private static RegionInfill FillsOf(RegionInfill infill, FlushParts parts)
    {
        var paths = new List<InfillPath>();
        FlushParts[] of = PathParts(infill);
        for (int k = 0; k < of.Length; k++)
        {
            if ((parts & of[k]) != 0)
            {
                paths.Add(infill.Paths[k]);
            }
        }

        var areas = new List<FillArea>();
        foreach (FillArea a in infill.Areas)
        {
            if ((parts & PartOf(a.Role)) != 0)
            {
                areas.Add(a);
            }
        }

        return new RegionInfill(paths, areas, InfillReport.Empty);
    }

    private static string Fmt(int v) => v.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private readonly record struct Item(FilamentId Filament, ToolId Tool, ObjectRef Owner, LayerPathUnit Unit, int Region, FlushParts Parts)
    {
        public RegionDescriptor Descriptor => Unit.Regions[Region];

        /// <summary>冲刷改派来的部分（目标耗材不是区域耗材）。</summary>
        public bool Overridden { get; init; }

        public bool RoleSplit { get; init; }

        /// <summary>逐路径定目标的项：只取掩码为真的填充路径；null 为按部分 / 耗材筛。</summary>
        public bool[]? FillMask { get; init; }
    }

    private sealed class ItemOrder : IComparer<Item>
    {
        public static readonly ItemOrder Instance = new();

        public int Compare(Item x, Item y)
        {
            int c = x.Filament.CompareTo(y.Filament);
            if (c != 0)
            {
                return c;
            }

            c = x.Owner.CompareTo(y.Owner);
            if (c != 0)
            {
                return c;
            }

            if (x.Region < 0 || y.Region < 0)
            {
                return x.Region.CompareTo(y.Region); // 只有支撑的项（S6）不与区域项同键
            }

            c = x.Unit.Unit.Group.CompareTo(y.Unit.Unit.Group);
            return c != 0 ? c : x.Region.CompareTo(y.Region);
        }
    }
}
