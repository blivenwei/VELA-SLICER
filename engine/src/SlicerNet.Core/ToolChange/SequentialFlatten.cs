using System;
using System.Collections.Generic;
using SlicerNet.Core.Model;
using SlicerNet.Core.Paths;
using SlicerNet.Core.Pipeline;

namespace SlicerNet.Core.ToolChange;

/// <summary>
/// 逐件多耗材的扁平层序列〔Lix 3bd21e04 <c>GCode.cpp</c>：逐件分支每个物体建自己的 <c>ToolOrdering(object, final_extruder_id)</c>，起始耗材接上一个物体的末位耗材〕：
/// 实例按写出次序依次相接（实例 0 的各层、实例 1 的各层……），每层只留归属该实例的片段与有这些片段的块。
/// P7t 按这一序列规划一次，换刀状态（当前耗材、各头回抽、首次换入）照写出次序连续推进；层号仍取各层的 <see cref="LayerToolpaths.OutputLayer"/>。
/// </summary>
internal static class SequentialFlatten
{
    /// <summary>
    /// 由 P7 各输出层与逐件次序（<see cref="GCode.GcodeWriter.SequentialSchedule"/>）求扁平序列与对应的层表。P7 改派表（冲刷进填充 / 进物体）只随有塔出现，
    /// 逐件无塔下出现时判不支持（<c>PRINT_SEQUENCE_BY_OBJECT.gc</c>，偏严）。
    /// </summary>
    internal static (LayerToolpaths[] Layers, OutputLayerPlan Output) Build(
        IReadOnlyList<LayerToolpaths> layers, OutputLayerPlan output, IReadOnlyList<(ObjectRef Instance, int[] Layers)> schedule)
    {
        ArgumentNullException.ThrowIfNull(layers);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(schedule);
        var flat = new List<LayerToolpaths>();
        var flatOutput = new List<OutputLayer>();
        IReadOnlyDictionary<ObjectRef, ObjectRef>? brimHost = BrimHosts(layers, schedule);
        foreach ((ObjectRef inst, int[] outs) in schedule)
        {
            for (int i = 0; i < outs.Length; i++)
            {
                int o = outs[i];
                if (layers[o].FlushOrder is not null)
                {
                    SupportReason reason = SupportReason.Of("config", "print_sequence", "by object (a flush override table without a tower)", "PRINT_SEQUENCE_BY_OBJECT.gc");
                    throw PipelineFailureException.Unsupported("E-SUP-CONFIG", reason);
                }

                // 片段的层号仍为真实输出层号（按输出层拼回用）；层表给物体层视图：层号为物体层号、层厚为与本实例上一层之差，
                // 规划器的首层、另起排序与降温 / 恢复温度按它。
                flat.Add(OnlyInstance(layers[o], inst, brimHost));
                flatOutput.Add(o == i ? output[o] : new OutputLayer(i, output[o].ZNm, output[o].ZNm - output[outs[i - 1]].ZNm, output[o].Units.ToArray()) { FirstObject = output[o].FirstObject });
            }
        }

        return ([.. flat], OutputLayerPlan.Flattened(flatOutput));
    }

    /// <summary>
    /// 只留归属 <paramref name="inst"/> 的片段，去掉因此为空的块（只换刀的空块无塔时本就不写）。块首重排与 brim 改放的回调照旧经 P7 的整层重出，
    /// 再按同一规则只留本实例（块下标按留下的块换算）。去块后相邻两块耗材相同时合为一块，此时这两项回调不再提供（照 P7 原块写出）。
    /// </summary>
    private static LayerToolpaths OnlyInstance(LayerToolpaths tp, ObjectRef inst, IReadOnlyDictionary<ObjectRef, ObjectRef>? brimHost)
    {
        ReadOnlySpan<ToolBlock> src = tp.Blocks;
        var blocks = new List<ToolBlock>(src.Length);
        var keep = new List<int>(src.Length);
        bool merged = false;
        for (int b = 0; b < src.Length; b++)
        {
            ToolBlock? only = Filter(src[b], inst, brimHost);
            if (only is null)
            {
                continue;
            }

            if (blocks.Count > 0 && blocks[^1].Filament == only.Filament)
            {
                var segs = new List<PathSegment>(blocks[^1].Segments.Length + only.Segments.Length);
                segs.AddRange(blocks[^1].Segments);
                segs.AddRange(only.Segments);
                blocks[^1] = new ToolBlock(only.Filament, only.Tool, segs);
                merged = true;
                continue;
            }

            blocks.Add(only);
            keep.Add(b);
        }

        // 分组图案：保序次序取本物体自己的收集次序（原版逐物体 ToolOrdering）；本物体次序里有、去块后没有块的耗材补只换刀的空块
        // （原版层耗材表里的耗材都换刀，GCode.cpp）。工具号取全层同耗材的块（全层已为各物体的展开耗材出块或补空块）。
        IReadOnlyList<FilamentId>? order = tp.PreserveOrderByObject is { } ownOrders
            ? ownOrders.TryGetValue(inst.ObjectIndex.Value, out IReadOnlyList<FilamentId>? mine) ? mine : null
            : tp.PreserveOrder;
        int kept = blocks.Count;
        if (tp.PreserveOrderByObject is not null && order is not null)
        {
            foreach (FilamentId f in order)
            {
                if (blocks.Exists(b => b.Filament == f))
                {
                    continue;
                }

                int at = -1;
                for (int b = 0; b < src.Length && at < 0; b++)
                {
                    at = src[b].Filament == f ? b : -1;
                }

                if (at < 0)
                {
                    throw new InvalidOperationException("by-object collection order lists filament " + f.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)
                        + " that has no block in output layer " + tp.OutputLayer.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }

                blocks.Add(new ToolBlock(f, src[at].Tool, []) { Reserved = true });
            }
        }

        Func<int, Geo.Point2, bool, ToolBlock>? replan = tp.Replan;
        Func<IReadOnlyDictionary<ObjectRef, FilamentId>, LayerToolpaths>? withBrimAt = tp.WithBrimAt;
        int[] map = [.. keep];
        ToolBlock[] emitted = [.. blocks];
        // 槽位式混色子层：只留本实例的子层路径，子层组换成本物体的（原版每个物体自己的 ToolOrdering 与 mixed_sub_layer_groups）。
        IReadOnlyList<Mixed.SlotSubLayerGroup>? groups = tp.SlotGroupsByObject is { } byObject
            ? byObject.TryGetValue(inst.ObjectIndex.Value, out IReadOnlyList<Mixed.SlotSubLayerGroup>? own) ? own : null
            : tp.SlotGroups;
        return new LayerToolpaths(tp.OutputLayer, tp.ZNm, blocks)
        {
            FlushSet = tp.FlushSet,
            RetractZones = tp.RetractZones,
            Crossing = tp.Crossing,
            LocalZPasses = OnlyInstance(tp.LocalZPasses, inst),
            SlotGroups = groups,
            PreserveOrder = order,
            Replan = replan is null || merged ? null : (i, p, d) => i >= kept ? emitted[i] : Filter(replan(map[i], p, d), inst, brimHost) ?? throw new InvalidOperationException("block start replan dropped every path of the instance"),
            WithBrimAt = withBrimAt is null || merged ? null : a => OnlyInstance(withBrimAt(a), inst, brimHost),
            BrimGroups = tp.BrimGroups,
        };
    }

    /// <summary>子层路径中归属 <paramref name="inst"/> 且有路径的片段（去掉因此为空的耗材与子层）；没有时为 null。</summary>
    private static List<LocalZPass>? OnlyInstance(IReadOnlyList<LocalZPass>? passes, ObjectRef inst)
    {
        if (passes is null)
        {
            return null;
        }

        List<LocalZPass>? result = null;
        foreach (LocalZPass p in passes)
        {
            var byFilament = new List<(FilamentId, ToolId, IReadOnlyList<PathSegment>)>(p.ByFilament.Count);
            foreach ((FilamentId f, ToolId t, IReadOnlyList<PathSegment> segs) in p.ByFilament)
            {
                var mine = new List<PathSegment>(segs.Count);
                foreach (PathSegment seg in segs)
                {
                    if (seg.Paths.Length > 0 && seg.Attribution == inst)
                    {
                        mine.Add(seg);
                    }
                }

                if (mine.Count > 0)
                {
                    byFilament.Add((f, t, mine));
                }
            }

            if (byFilament.Count > 0)
            {
                (result ??= []).Add(new LocalZPass
                {
                    Object = p.Object,
                    PassIndex = p.PassIndex,
                    PrintZ = p.PrintZ,
                    PrintZNm = p.PrintZNm,
                    DependencyGroup = p.DependencyGroup,
                    DependencyOrder = p.DependencyOrder,
                    ByFilament = byFilament,
                });
            }
        }

        return result;
    }

    /// <summary>
    /// 合并 brim（<c>combine_brims</c>）的落点：组内按逐件次序最先打印的实例（实例 → 该实例）。合并 brim 片段的归属是组内最小实例，
    /// 按归属滤片段会把它留到那个实例才打；原版在任一成员首次访问时整份打一次并把全组记为已打〔Lix 3bd21e04 GCode.cpp〕，
    /// 逐件下即组内第一个打印的实例。没有合并 brim 时为 null。
    /// </summary>
    private static Dictionary<ObjectRef, ObjectRef>? BrimHosts(IReadOnlyList<LayerToolpaths> layers, IReadOnlyList<(ObjectRef Instance, int[] Layers)> schedule)
    {
        IReadOnlyDictionary<ObjectRef, IReadOnlyList<ObjectRef>>? groups = null;
        foreach (LayerToolpaths tp in layers)
        {
            if (tp.BrimGroups is { Count: > 0 } g)
            {
                groups = g;
                break;
            }
        }

        if (groups is null)
        {
            return null;
        }

        var host = new Dictionary<ObjectRef, ObjectRef>();
        foreach ((ObjectRef inst, _) in schedule)
        {
            if (groups.TryGetValue(inst, out IReadOnlyList<ObjectRef>? members) && !host.ContainsKey(inst))
            {
                foreach (ObjectRef m in members)
                {
                    host[m] = inst;
                }
            }
        }

        return host;
    }

    /// <summary>片段是否留给 <paramref name="inst"/>：合并 brim 片段按落点（<see cref="BrimHosts"/>），其余按归属。</summary>
    private static bool Keeps(PathSegment seg, ObjectRef inst, IReadOnlyDictionary<ObjectRef, ObjectRef>? brimHost)
        => seg.Owner is null && seg.Attribution is ObjectRef a && brimHost is not null && brimHost.TryGetValue(a, out ObjectRef h)
            ? h == inst
            : seg.Attribution == inst;

    /// <summary>块中留给 <paramref name="inst"/> 且有路径的片段（<see cref="Keeps"/>）；没有时为 null。</summary>
    private static ToolBlock? Filter(ToolBlock block, ObjectRef inst, IReadOnlyDictionary<ObjectRef, ObjectRef>? brimHost)
    {
        List<PathSegment>? segs = null;
        foreach (PathSegment seg in block.Segments)
        {
            if (seg.Paths.Length > 0 && Keeps(seg, inst, brimHost))
            {
                (segs ??= []).Add(seg);
            }
        }

        return segs is null ? null : new ToolBlock(block.Filament, block.Tool, segs) { TowerInsert = block.TowerInsert };
    }
}
