using System;
using System.Collections.Generic;
using System.Linq;
using SlicerNet.Core.Infill;
using SlicerNet.Core.Mixed;
using SlicerNet.Core.Model;
using SlicerNet.Core.Paths;
using SlicerNet.Core.Slicing;
using SlicerNet.Core.Walls;

namespace SlicerNet.Core.Pipeline.Stages;

/// <summary>
/// 槽位式混色（B 套）的输出接入，由 Lix 照译〔Lix：GCode/ToolOrdering.cpp collect_extruders、LayerTools 经 resolve_mixed 换成物理耗材；GCode.cpp
/// 混色槽几何、子层输出、子层流量；Print.cpp 首层 brim〕。
/// P7 之前按输出层收集解析输入（各层实际打印的耗材），调用 <see cref="MixedSlotPlanner.Resolve"/>。整层取一个分量的槽：各用途耗材按本层换成物理耗材与其头，之后 P7 块、冲刷改派、P7t 都只见物理耗材。
/// 按子层拆分的槽：P7 排出的槽块整块取下，每个分量复制一份几何，截面高改为子层高、流量乘 子层高 / 槽层高，片段带子层 Z，交 P7t 按 Local-Z 子层路径同一排程放在名义块之前。
/// 逐件打印（<see cref="MixedSlotSetup.Sequential"/>）时照原版各物体各自建层表解析（物体层 ∪ 支撑层，含筏，层号与亏额状态从表首起）。
/// 支撑 / 支撑接触面耗材指到槽时照原版收进所在层的耗材，与同层物体共用一次解析；支撑路径按本层解析换成物理耗材（<see cref="MapSupport"/>）。
/// 没有混色槽出现在层上时 <see cref="Build"/> 返回 null，各层不变。
/// </summary>
internal sealed class SlotMixOutput
{
    private readonly SlotLayerTools[] _layers;
    private readonly OutputLayerPlan _output;
    private readonly Func<FilamentId, ToolId> _toolOf;
    private readonly HashSet<int>[] _groupSlots;
    private readonly SortedDictionary<int, (int[] Layers, SlotLayerTools[] Tools)>? _perObject;
    private readonly MixedSlotSetup _setup;

    // 逐零件渐变：路径来源区域（改写前的 P4 区域描述）的表项 → 零件；没有零件表项时为 null。
    private (LayerPlan Plan, UnitSlot<SliceUnitResult>[] Regions, Func<Slicing.RegionConfigRef, (int Object, int Part)?> VolumeOf)? _volumes;
    private int[]? _dontCare;

    // 基体补入的耗材（解析前，0 起），按（输出层，物体）；见 BasePicks。
    private Dictionary<(int Layer, int Obj), int> _basePicks = [];

    private SlotMixOutput(MixedSlotSetup setup, SlotLayerTools[] layers, OutputLayerPlan output, Func<FilamentId, ToolId> toolOf, SortedDictionary<int, (int[] Layers, SlotLayerTools[] Tools)>? perObject = null)
    {
        _setup = setup;
        _layers = layers;
        _perObject = perObject;
        _output = output;
        _toolOf = toolOf;
        _groupSlots = new HashSet<int>[layers.Length];
        for (int j = 0; j < layers.Length; j++)
        {
            _groupSlots[j] = [];
            foreach (SlotSubLayerGroup g in layers[j].Groups)
            {
                _groupSlots[j].Add(g.Slot);
            }
        }

        foreach ((int[] js, SlotLayerTools[] local) in perObject?.Values ?? (IEnumerable<(int[], SlotLayerTools[])>)[])
        {
            for (int i = 0; i < js.Length; i++)
            {
                foreach (SlotSubLayerGroup g in local[i].Groups)
                {
                    _groupSlots[js[i]].Add(g.Slot);
                }
            }
        }
    }

    /// <summary>改写各用途耗材之后的 P4 槽位（与输入同长；未改的槽位为同一对象）。</summary>
    public UnitSlot<SliceUnitResult>[] Regions { get; private set; } = [];

    /// <summary>改写填充路径成员用途耗材之后的 P6 槽位。</summary>
    public UnitSlot<InfillUnitResult>[] Infill { get; private set; } = [];

    /// <summary>
    /// 收集、解析并改写。<paramref name="toolOf"/> 给物理耗材的喷头（P1 的映射）。没有混色槽出现在任何层上时返回 null。
    /// <paramref name="rafts"/> 只在逐件时用；<paramref name="support"/> 为 P6 的支撑计划（无支撑为 null）：指定耗材的支撑单元按所在输出层收进解析输入。
    /// </summary>
    public static SlotMixOutput? Build(
        MixedSlotSetup setup, LayerPlan plan, OutputLayerPlan layers, UnitSlot<SliceUnitResult>[] regions, UnitSlot<WallUnitResult>[] walls, UnitSlot<InfillUnitResult>[] infill,
        Func<FilamentId, ToolId> toolOf, IReadOnlyDictionary<int, Slicing.RaftPlan>? rafts = null, Support.SupportPlan? support = null,
        IReadOnlyList<IReadOnlyList<FlushItem>>? flushItems = null, FlushSettings? flush = null, int[]? dontCare = null,
        Func<Slicing.RegionConfigRef, (int Object, int Part)?>? volumeOf = null, FlushSettings? chain = null)
    {
        ArgumentNullException.ThrowIfNull(setup);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(layers);
        ArgumentNullException.ThrowIfNull(regions);
        ArgumentNullException.ThrowIfNull(walls);
        ArgumentNullException.ThrowIfNull(infill);
        ArgumentNullException.ThrowIfNull(toolOf);

        setup.TrackedSlots(out SortedSet<int> tracked, out _, out SortedSet<int> perPart);
        volumeOf = perPart.Count > 0 ? volumeOf : null;
        var tools = new SlotLayerTools[layers.Count];
        var objectLayers = new SortedDictionary<int, SortedSet<int>>();
        var mixedObjectLayers = new SortedDictionary<int, SortedDictionary<int, SortedSet<int>>>();
        var layerObjects = new SortedDictionary<int, SortedSet<int>>[layers.Count];
        var volumeLayers = new SortedDictionary<int, SortedDictionary<(int Object, int Volume), SortedSet<int>>>();
        SortedDictionary<int, SortedSet<int>>?[] supportObjects = SupportFilaments(support, layers, out bool[] dontCareSupport, out SortedDictionary<int, (bool Base, bool Interface)>?[] pickNeeds);
        var basePicks = new Dictionary<(int Layer, int Obj), int>();
        var pre = new SortedSet<int>[layers.Count];
        var hasObject = new bool[layers.Count];
        for (int j = 0; j < layers.Count; j++)
        {
            var extruders = new SortedSet<int>();
            var byObject = new SortedDictionary<int, SortedSet<int>>();
            layerObjects[j] = byObject;

            // 开冲刷改派时可覆盖的部分不进本层耗材（原版 collect_extruders 在解析之前）：
            // 槽的部分全可覆盖时本层没有该槽，不解析、不建子层组，其几何由改派表处理。
            // 区域按成员拆项：同一 (组, 区域) 可有多个成员项，逐成员收集。
            Dictionary<(int Group, int Region), List<FlushItem>>? flushOf = null;
            if (flush is not null && flushItems is not null)
            {
                flushOf = [];
                foreach (FlushItem it in flushItems[j])
                {
                    if (!flushOf.TryGetValue((it.Group, it.Region), out List<FlushItem>? members))
                    {
                        members = [];
                        flushOf[(it.Group, it.Region)] = members;
                    }

                    members.Add(it);
                }
            }
            foreach (UnitRef u in layers[j].Units)
            {
                int obj = plan.GroupKey(u.Group).ObjectIndex.Value;
                if (!objectLayers.TryGetValue(obj, out SortedSet<int>? ol))
                {
                    ol = [];
                    objectLayers[obj] = ol;
                }

                ol.Add(j);
                int slot = plan.Slot(u.Group, u.GroupLayer);
                if (regions[slot].Value is not { NotOutput: false } r)
                {
                    continue;
                }

                if (!byObject.TryGetValue(obj, out SortedSet<int>? mine))
                {
                    mine = [];
                    byObject[obj] = mine;
                }

                for (int k = 0; k < r.Regions.Length; k++)
                {
                    // 本层实际打印的用途耗材（墙不可覆盖时外 / 内墙、填充各用途），与 P7 拆块、P7t 层集合同一口径。
                    RegionDescriptor d = r.Regions[k].Descriptor;
                    if (volumeOf?.Invoke(d.Config) is (int, int) vkey)
                    {
                        AddVolumeLayer(volumeLayers, perPart, d, vkey, j);
                    }

                    if (flushOf is not null && flushOf.TryGetValue((u.Group.Value, k), out List<FlushItem>? fis) && fis.Exists(fi => FlushOverridePlan.OverridableParts(fi, flush!) != FlushParts.None))
                    {
                        // 每个成员只收自己不可覆盖的部分；不可覆盖的成员收全部（墙、保留墙、填充）。
                        foreach (FlushItem fi in fis)
                        {
                            FlushOverridePlan.AddLayerFilaments(fi, FlushOverridePlan.OverridableParts(fi, flush!), mine);
                        }

                        continue;
                    }

                    foreach ((FilamentId f, ToolId _, FlushParts _) in LayerPathPlanner.PrintFilaments(d, walls[slot].Value!.Regions[k], infill[slot].Value!.Regions[k]))
                    {
                        mine.Add(f.Value);
                    }

                    foreach ((FilamentId rf, ToolId _) in LayerPathPlanner.ReservedFilaments(d, walls[slot].Value!.Regions[k]))
                    {
                        mine.Add(rf.Value);
                    }
                }
            }

            foreach ((int obj, SortedSet<int> mine) in byObject)
            {
                extruders.UnionWith(mine);

                foreach (int f in mine)
                {
                    if (!tracked.Contains(f + 1))
                    {
                        continue;
                    }

                    if (!mixedObjectLayers.TryGetValue(f, out SortedDictionary<int, SortedSet<int>>? perObj))
                    {
                        perObj = [];
                        mixedObjectLayers[f] = perObj;
                    }

                    if (!perObj.TryGetValue(obj, out SortedSet<int>? idx))
                    {
                        idx = [];
                        perObj[obj] = idx;
                    }

                    idx.Add(j);
                }
            }

            // 支撑耗材（含筏、只有支撑的层）照常进本层耗材；不记进物体用到混色槽的层号（原版只按物体区域记）。
            foreach (SortedSet<int> sup in supportObjects[j]?.Values ?? (IEnumerable<SortedSet<int>>)[])
            {
                extruders.UnionWith(sup);
            }

            // 基体跟随当前、界面已指定而本层没有可接手的耗材：补入的耗材按解析前的号进本层耗材（可为槽，与层上其他槽一同解析），见 PickBase。
            foreach ((int obj, (bool hasBase, bool hasInterface)) in pickNeeds[j] ?? [])
            {
                // 逐件时原版每物体一份层表，只按本物体的耗材判。
                IEnumerable<int> raw = setup.Sequential
                    ? [.. byObject.GetValueOrDefault(obj) ?? [], .. supportObjects[j]?.GetValueOrDefault(obj) ?? []]
                    : extruders;
                Support.SupportInterfaceRule rule = support!.InterfaceRuleOf(new ObjectIndex(obj));
                if (!BasePinned(rule, hasBase, raw) && PickBase(rule, hasBase, hasInterface, raw, chain?.Soluble ?? []) is int pick)
                {
                    basePicks[(j, obj)] = pick;
                    extruders.Add(pick);
                    SortedDictionary<int, SortedSet<int>> byObj = supportObjects[j] ??= [];
                    if (!byObj.TryGetValue(obj, out SortedSet<int>? own))
                    {
                        own = [];
                        byObj[obj] = own;
                    }

                    own.Add(pick);
                }
            }

            pre[j] = extruders;
            hasObject[j] = byObject.Count > 0;
        }

        // 没开冲刷改派（或改派表没有可覆盖的部分）时按本层耗材集合求"任意"层取值：只有"任意"支撑的层（筏、支撑层，support_filament = 0）与空的物体层
        // 取排序链上一层的最后一个耗材，可取到槽（handle_dontcare_extruder 在解析之前）。逐件的路径各物体自成一链，不在这里求。
        if (dontCare is null && chain is not null && !setup.Sequential)
        {
            dontCare = FlushOverridePlan.DontCareOf(pre, j => hasObject[j] || dontCareSupport[j], chain);
        }

        for (int j = 0; j < layers.Count; j++)
        {
            // 解析前的"任意"层取值照原版并进本层再解析：取到槽时本层有该槽（handle_dontcare_extruder 在解析之前），
            // 不记进物体用到槽的层号（collect_extruders 之后才填）。
            if (dontCare is not null && j < dontCare.Length && dontCare[j] >= 0)
            {
                pre[j].Add(dontCare[j]);
            }

            tools[j] = new SlotLayerTools(layers[j].ZNm / 1e6, [.. pre[j]]);
        }

        if (setup.Sequential)
        {
            // 物体层表含支撑层：筏层（按本物体的筏层顶，与输出层 |Δz| ≤ 100 nm）与归本物体的只有支撑的层（并层时记的首个物体；
            // 几个物体的支撑同 Z 并成一层时只记最小的物体，其余物体的表缺这一层，已知差异）。塔补层不算。
            // 筏层与别的物体的模型层同 Z 并成一层（输出层有单元）时也要记进本物体的表；只有支撑的层仍只看空层。
            // 本物体指定耗材的支撑层同理：与别的物体的模型层同 Z 时也记进本物体的表，否则该层的槽不解析、槽号漏进换刀。
            for (int j = 0; j < layers.Count; j++)
            {
                OutputLayer ol = layers[j];
                if (ol.TowerGap)
                {
                    continue;
                }

                foreach (int obj in objectLayers.Keys)
                {
                    if ((ol.Units.Length == 0 && ol.FirstObject == obj) || (rafts is not null && rafts.TryGetValue(obj, out Slicing.RaftPlan? r) && Array.Exists(r.Tops, t => Math.Abs(t - ol.ZNm) <= 100))
                        || (supportObjects[j] is { } sup && sup.ContainsKey(obj)))
                    {
                        objectLayers[obj].Add(j);
                    }
                }
            }

            SlotMixOutput? po = BuildPerObject(setup, plan, layers, regions, infill, tools, objectLayers, layerObjects, supportObjects, mixedObjectLayers, volumeLayers, toolOf, volumeOf);
            if (po is not null)
            {
                po._basePicks = basePicks;
            }

            return po;
        }

        // 塔补层不进解析层表：原版 fill_wipe_tower_partitions 在 resolve_mixed_filaments 之后才插这些层，
        // 解析时上一层是补层之下的原有层（calc_slot_lh 的 prev_print_z）。补层没有单元，不在物体层号与槽层号表里；解析写回的是同一批 SlotLayerTools。
        int[] pos = new int[layers.Count];
        var planned = new List<SlotLayerTools>(layers.Count);
        for (int j = 0; j < layers.Count; j++)
        {
            pos[j] = planned.Count;
            if (!layers[j].TowerGap)
            {
                planned.Add(tools[j]);
            }
        }

        var input = new SlotPlanInput([.. planned]);
        foreach ((int obj, SortedSet<int> ol) in objectLayers)
        {
            input.ObjectAllLayerIndices[obj] = [.. ol.Select(j => pos[j])];
        }

        foreach ((int f, SortedDictionary<int, SortedSet<int>> perObj) in mixedObjectLayers)
        {
            var m = new SortedDictionary<int, List<int>>();
            foreach ((int obj, SortedSet<int> idx) in perObj)
            {
                m[obj] = [.. idx.Select(j => pos[j])];
            }

            input.MixedObjectLayers[f] = m;
        }

        foreach ((int f, SortedDictionary<(int Object, int Volume), SortedSet<int>> perVol) in volumeLayers)
        {
            var m = new SortedDictionary<(int Object, int Volume), List<int>>();
            foreach (((int, int) vkey, SortedSet<int> idx) in perVol)
            {
                m[vkey] = [.. idx.Select(j => pos[j])];
            }

            input.GradientVolumeLayers[f] = m;
        }

        // 逐零件渐变（零件区域另建）：区域表给零件另建表项（RegionConfigTable.GradientVolumeOf）时按零件记层号；
        // 不另建时 GradientVolumeLayers 为空，走逐物体渐变。
        List<int> used = MixedSlotPlanner.Resolve(setup, input);
        if (used.Count == 0)
        {
            return null;
        }

        var result = new SlotMixOutput(setup, tools, layers, toolOf) { _volumes = volumeOf is null ? null : (plan, regions, volumeOf), _dontCare = dontCare, _basePicks = basePicks };
        result.Rewrite(plan, regions, infill);
        return result;
    }

    // 逐件打印：每个物体一份层表〔Lix ToolOrdering.cpp 只收本物体的层与耗材〕，各自解析（亏额累加、渐变层段、子层组都从物体首层起）。
    // 全局层表 tools 不解析；子层组在各物体的层表上，Apply / SubLayered 按单元所属物体取。
    private static SlotMixOutput? BuildPerObject(
        MixedSlotSetup setup, LayerPlan plan, OutputLayerPlan layers, UnitSlot<SliceUnitResult>[] regions, UnitSlot<InfillUnitResult>[] infill, SlotLayerTools[] tools,
        SortedDictionary<int, SortedSet<int>> objectLayers, SortedDictionary<int, SortedSet<int>>[] layerObjects, SortedDictionary<int, SortedSet<int>>?[] supportObjects,
        SortedDictionary<int, SortedDictionary<int, SortedSet<int>>> mixedObjectLayers, SortedDictionary<int, SortedDictionary<(int Object, int Volume), SortedSet<int>>> volumeLayers,
        Func<FilamentId, ToolId> toolOf, Func<Slicing.RegionConfigRef, (int Object, int Part)?>? volumeOf)
    {
        var perObject = new SortedDictionary<int, (int[] Layers, SlotLayerTools[] Tools)>();
        bool any = false;
        foreach ((int obj, SortedSet<int> ol) in objectLayers)
        {
            int[] js = [.. ol];
            var local = new SlotLayerTools[js.Length];
            var all = new List<int>(js.Length);
            for (int i = 0; i < js.Length; i++)
            {
                var mine = new SortedSet<int>();
                if (layerObjects[js[i]].TryGetValue(obj, out SortedSet<int>? own))
                {
                    mine.UnionWith(own);
                }

                if (supportObjects[js[i]] is { } sup && sup.TryGetValue(obj, out SortedSet<int>? ownSupport))
                {
                    mine.UnionWith(ownSupport);
                }

                local[i] = new SlotLayerTools(layers[js[i]].ZNm / 1e6, [.. mine]);
                all.Add(i);
            }

            var input = new SlotPlanInput(local);
            input.ObjectAllLayerIndices[obj] = all;
            foreach ((int f, SortedDictionary<int, SortedSet<int>> perObj) in mixedObjectLayers)
            {
                if (perObj.TryGetValue(obj, out SortedSet<int>? idx))
                {
                    var m = new List<int>(idx.Count);
                    foreach (int j in idx)
                    {
                        m.Add(Array.BinarySearch(js, j));
                    }

                    input.MixedObjectLayers[f] = new SortedDictionary<int, List<int>> { [obj] = m };
                }
            }

            foreach ((int f, SortedDictionary<(int Object, int Volume), SortedSet<int>> perVol) in volumeLayers)
            {
                var m = new SortedDictionary<(int Object, int Volume), List<int>>();
                foreach (((int vo, int vp), SortedSet<int> idx) in perVol)
                {
                    if (vo == obj)
                    {
                        m[(vo, vp)] = [.. idx.Select(j => Array.BinarySearch(js, j))];
                    }
                }

                if (m.Count > 0)
                {
                    input.GradientVolumeLayers[f] = m;
                }
            }

            any |= MixedSlotPlanner.Resolve(setup, input).Count > 0;
            perObject[obj] = (js, local);
        }

        if (!any)
        {
            return null;
        }

        var result = new SlotMixOutput(setup, tools, layers, toolOf, perObject) { _volumes = volumeOf is null ? null : (plan, regions, volumeOf) };
        result.Rewrite(plan, regions, infill);
        return result;
    }

    private static void AddVolumeLayer(SortedDictionary<int, SortedDictionary<(int Object, int Volume), SortedSet<int>>> volumeLayers, SortedSet<int> perPart, RegionDescriptor d, (int, int) vkey, int j)
    {
        foreach (FilamentRole role in VolumeRoles)
        {
            int f = d.FilamentOf(role).Value;
            if (!perPart.Contains(f + 1))
            {
                continue;
            }

            if (!volumeLayers.TryGetValue(f, out SortedDictionary<(int Object, int Volume), SortedSet<int>>? perVol))
            {
                perVol = [];
                volumeLayers[f] = perVol;
            }

            if (!perVol.TryGetValue(vkey, out SortedSet<int>? idx))
            {
                idx = [];
                perVol[vkey] = idx;
            }

            idx.Add(j);
        }
    }

    private static readonly FilamentRole[] VolumeRoles = [FilamentRole.OuterWall, FilamentRole.InnerWall, FilamentRole.Sparse, FilamentRole.Top, FilamentRole.Bottom];

    // 本单元所在层的解析：逐件按物体层表，逐层按输出层。
    private SlotLayerTools ToolsOf(LayerPlan plan, UnitRef u, int j)
    {
        if (_perObject is null)
        {
            return _layers[j];
        }

        (int[] js, SlotLayerTools[] local) = _perObject[plan.GroupKey(u.Group).ObjectIndex.Value];
        return local[Array.BinarySearch(js, j)];
    }

    // 各输出层指定耗材的支撑单元的耗材（0 起），按物体〔Lix ToolOrdering.cpp：object.support_layers() 按 print_z 并进层表；基体 / 过渡层取 support_filament，
    // 接触面取 support_interface_filament，跟随当前（0）不进集合〕。支撑层按 print_z 找输出层（同 PathOrderStage.SupportByLayer），找不到的由那里报错。
    // 同时给出各层各物体是否有跟随当前的基体类单元、界面类单元（供基体补入耗材，同 PathOrderStage.SupportByLayer）。
    private static SortedDictionary<int, SortedSet<int>>?[] SupportFilaments(Support.SupportPlan? support, OutputLayerPlan layers, out bool[] dontCare,
        out SortedDictionary<int, (bool Base, bool Interface)>?[] needs)
    {
        var result = new SortedDictionary<int, SortedSet<int>>?[layers.Count];
        dontCare = new bool[layers.Count];
        needs = new SortedDictionary<int, (bool Base, bool Interface)>?[layers.Count];
        if (support is null || support.IsEmpty)
        {
            return result;
        }

        foreach (Support.InstanceSupport inst in support.Instances)
        {
            foreach (Support.SupportLayer l in inst.Layers)
            {
                int j = OutputLayerPlanner.Find(layers, l.PrintZNm, SupportZEpsilonNm);
                if (j < 0)
                {
                    continue;
                }

                foreach (Support.SupportPathUnit u in l.Units)
                {
                    SortedDictionary<int, (bool Base, bool Interface)> need = needs[j] ??= [];
                    (bool nb, bool ni) = need.GetValueOrDefault(inst.ObjectIndex.Value);
                    need[inst.ObjectIndex.Value] = (nb || (u.Filament is null && u.Use is Support.SupportAreaUse.Base or Support.SupportAreaUse.Transition),
                        ni || u.Use is Support.SupportAreaUse.Interface or Support.SupportAreaUse.BottomContact);
                    if (u.Filament is not FilamentId f)
                    {
                        dontCare[j] = true; // "任意"支撑（耗材 0）
                        continue;
                    }

                    SortedDictionary<int, SortedSet<int>> byObject = result[j] ??= [];
                    if (!byObject.TryGetValue(inst.ObjectIndex.Value, out SortedSet<int>? set))
                    {
                        set = [];
                        byObject[inst.ObjectIndex.Value] = set;
                    }

                    set.Add(f.Value);
                }
            }
        }

        return result;
    }

    /// <summary>
    /// 基体补入的耗材〔Lix ToolOrdering.cpp〕：基体跟随当前、界面已指定，本层有界面或 not_for_body，而解析前的层耗材 <paramref name="raw"/> 中没有可接手的时为 P6s 求的
    /// <see cref="Support.SupportInterfaceRule.BasePick"/>，否则 null。槽位式混色时原版收集在解析之前、混色管理器不解析槽，所以按槽号判、界面为槽时按槽号排除。
    /// </summary>
    internal static int? PickBase(Support.SupportInterfaceRule rule, bool hasBase, bool hasInterface, IEnumerable<int> raw, IReadOnlyList<bool> soluble)
    {
        if (!hasBase || rule.InterfaceFilament is not FilamentId i || rule.BasePick is not FilamentId pick || !(hasInterface || rule.NotForBody))
        {
            return null;
        }

        foreach (int f in raw)
        {
            if (!(f < soluble.Count && soluble[f]) && !(rule.NotForBody && f == i.Value))
            {
                return null;
            }
        }

        return pick.Value;
    }

    /// <summary>
    /// 支撑耗材限定生效时基体本层钉上了耗材〔Lix ToolOrdering.cpp restrict_default_filament〕：层耗材中有通过基体限定的非可溶耗材，或限定解析出了耗材。
    /// 原版在收集时、解析之前判，层耗材与限定都按解析前的号。钉上时不走补入。
    /// </summary>
    private static bool BasePinned(Support.SupportInterfaceRule rule, bool hasBase, IEnumerable<int> raw)
    {
        if (!hasBase || rule.Restriction is not { } r)
        {
            return false;
        }

        foreach (int f in raw)
        {
            if (r.Passes(f + 1, false) && !r.Soluble(f))
            {
                return true;
            }
        }

        return r.Resolve(false) > 0;
    }

    /// <summary>输出层 <paramref name="layer"/> 上物体 <paramref name="obj"/> 的基体补入耗材实际排进换刀的物理耗材（槽换成本层解析出的分量或子层组的各分量）。不补入时为空。</summary>
    public IReadOnlyCollection<int> BasePicks(int layer, int obj) => _basePicks.TryGetValue((layer, obj), out int pick) ? LayerFilaments(layer, obj, pick) : [];

    /// <summary>支撑层与输出层的 Z 容差（nm），同 PathOrderStage.SupportZEpsilonNm。</summary>
    internal const long SupportZEpsilonNm = 100;

    /// <summary>耗材（0 起）是第 <paramref name="layer"/> 层子层组的槽。</summary>
    public bool IsGroupSlot(int layer, int filament) => _groupSlots[layer].Contains(filament);

    /// <summary>冲刷改派表用的钩子；<paramref name="dontCare"/> 同 <see cref="Build"/> 收的解析前"任意"取值。</summary>
    public Paths.FlushSlotHooks FlushHooks(int[]? dontCare) => new(ExpandGroups, EnforceComponentOrder, IsGroupSlot, dontCare, ResolveAt, Array.FindIndex(_groupSlots, g => g.Count > 0) is int f and >= 0 ? f : int.MaxValue);

    private int ResolveAt(int layer, int filament) => _perObject is null ? _layers[layer].ResolveMixed(filament) : filament;

    /// <summary>耗材（0 起）是混色槽。</summary>
    public bool IsSlot(int filament) => _setup.IsMixedSlot(filament);

    /// <summary>
    /// 指定耗材的支撑单元在输出层 <paramref name="layer"/> 实际打印的耗材：整层解析的槽换成本层解析出的分量，逐件按物体 <paramref name="obj"/> 的层表；其余耗材原样返回。
    /// 原版写出端取未解析的槽号〔GCode.cpp〕，与层表的换刀计划不符（已知偏离）。
    /// </summary>
    public FilamentId MapSupport(int layer, int obj, FilamentId filament)
    {
        SlotLayerTools? lt = _layers[layer];
        if (_perObject is not null)
        {
            lt = null;
            if (_perObject.TryGetValue(obj, out (int[] Layers, SlotLayerTools[] Tools) po) && Array.BinarySearch(po.Layers, layer) is int i and >= 0)
            {
                lt = po.Tools[i];
            }
        }

        return lt is null ? filament : new FilamentId(lt.ResolveMixed(filament.Value));
    }

    /// <summary>
    /// "任意"层取到混色槽时，本层解析出的物理耗材（子层组为各分量，否则为一个分量）；不是"任意"层或取到的不是槽时为空。
    /// 原版这些耗材在 <c>lt.extruders</c> 里、照常排进本层换刀，没有路径落在其上时只换刀；跟随当前的支撑从中取耗材。
    /// </summary>
    public IReadOnlyCollection<int> DontCareFilaments(int layer)
    {
        if (_dontCare is null || layer >= _dontCare.Length || _dontCare[layer] < 0 || !_setup.IsMixedSlot(_dontCare[layer]))
        {
            return [];
        }

        int slot = _dontCare[layer];
        var set = new SortedSet<int> { slot };
        ExpandGroups(layer, set);
        if (set.Remove(slot))
        {
            set.Add(_layers[layer].ResolveMixed(slot));
        }

        return set;
    }

    /// <summary>
    /// 耗材 <paramref name="filament"/> 进输出层 <paramref name="layer"/> 的层耗材时实际排进换刀的物理耗材：子层组的槽为各分量，其余槽为本层解析出的分量（逐件按物体 <paramref name="obj"/> 的层表），不是槽时原样。
    /// 用于基体补入的耗材。
    /// </summary>
    public IReadOnlyCollection<int> LayerFilaments(int layer, int obj, int filament)
    {
        var set = new SortedSet<int> { filament };
        if (!_setup.IsMixedSlot(filament))
        {
            return set;
        }

        if (_perObject is null)
        {
            ExpandGroups(layer, set);
        }
        else if (_perObject.TryGetValue(obj, out (int[] Layers, SlotLayerTools[] Tools) po) && Array.BinarySearch(po.Layers, layer) is int i and >= 0
            && po.Tools[i].GroupBySlot(filament) is { } g)
        {
            set.Remove(filament);
            set.UnionWith(g.Components);
        }

        if (set.Remove(filament))
        {
            set.Add(MapSupport(layer, obj, new FilamentId(filament)).Value);
        }

        return set;
    }

    /// <summary>本层耗材集合里子层组的槽换成该组的各分量（原版解析后槽由分量替换，写出端跟随当前的支撑从中取耗材）；逐件取各物体在该层的组。</summary>
    public void ExpandGroups(int layer, SortedSet<int> set)
    {
        ArgumentNullException.ThrowIfNull(set);
        if (_groupSlots[layer].Count == 0)
        {
            return;
        }

        var slots = new SortedSet<int>();
        foreach ((int? _, SlotSubLayerGroup g, double _) in WorkOf(layer))
        {
            if (set.Contains(g.Slot) || slots.Contains(g.Slot))
            {
                slots.Add(g.Slot);
                set.UnionWith(g.Components);
            }
        }

        set.ExceptWith(slots);
    }

    /// <summary>
    /// 本层层内顺序按子层组的分量次序重排（照译 <c>enforce_mixed_component_order</c>：组内相邻分量连边，Kahn 拓扑排序，同时可取的按原位置优先；排不全时保持原序）。
    /// 跟随当前的支撑取重排后的第一个非可溶耗材。
    /// </summary>
    public FilamentId[] EnforceComponentOrder(int layer, FilamentId[] order)
    {
        ArgumentNullException.ThrowIfNull(order);
        if (_groupSlots[layer].Count == 0 || order.Length < 2)
        {
            return order;
        }

        var pos = new Dictionary<int, int>();
        for (int i = 0; i < order.Length; i++)
        {
            pos[order[i].Value] = i;
        }

        var adj = new SortedDictionary<int, List<int>>();
        var inDegree = new Dictionary<int, int>();
        foreach (FilamentId f in order)
        {
            inDegree[f.Value] = 0;
        }

        var edges = new HashSet<(int, int)>();
        foreach ((int? _, SlotSubLayerGroup g, double _) in WorkOf(layer))
        {
            for (int i = 0; i + 1 < g.Components.Count; i++)
            {
                int a = g.Components[i];
                int b = g.Components[i + 1];
                if (!pos.ContainsKey(a) || !pos.ContainsKey(b))
                {
                    continue;
                }

                if (edges.Add((a, b)))
                {
                    if (!adj.TryGetValue(a, out List<int>? next))
                    {
                        next = [];
                        adj[a] = next;
                    }

                    next.Add(b);
                    inDegree[b]++;
                }
            }
        }

        if (edges.Count == 0)
        {
            return order;
        }

        // 最小堆按原位置；位置唯一，次序确定。
        var ready = new SortedSet<int>();
        foreach (FilamentId f in order)
        {
            if (inDegree[f.Value] == 0)
            {
                ready.Add(pos[f.Value]);
            }
        }

        var ordered = new List<FilamentId>(order.Length);
        while (ready.Count > 0)
        {
            int p = ready.Min;
            ready.Remove(p);
            FilamentId f = order[p];
            ordered.Add(f);
            if (adj.TryGetValue(f.Value, out List<int>? next))
            {
                foreach (int n in next)
                {
                    if (--inDegree[n] == 0)
                    {
                        ready.Add(pos[n]);
                    }
                }
            }
        }

        return ordered.Count == order.Length ? [.. ordered] : order;
    }

    private void Rewrite(LayerPlan plan, UnitSlot<SliceUnitResult>[] regions, UnitSlot<InfillUnitResult>[] infill)
    {
        var outRegions = (UnitSlot<SliceUnitResult>[])regions.Clone();
        var outInfill = (UnitSlot<InfillUnitResult>[])infill.Clone();
        for (int j = 0; j < _output.Count; j++)
        {
            foreach (UnitRef u in _output[j].Units)
            {
                SlotLayerTools lt = ToolsOf(plan, u, j);
                if (lt.Resolution.Count == 0)
                {
                    continue;
                }

                int slot = plan.Slot(u.Group, u.GroupLayer);
                if (regions[slot].Value is { } r)
                {
                    outRegions[slot].Value = MapUnit(r, lt);
                }

                if (infill[slot].Value is { } fill)
                {
                    outInfill[slot].Value = MapInfill(fill, lt);
                }
            }
        }

        Regions = outRegions;
        Infill = outInfill;
    }

    private RegionRoles? MapRoles(RegionRoles roles, SlotLayerTools lt)
    {
        RoleFilaments f = roles.Filaments;
        RoleTools t = roles.Tools;
        bool changed = false;
        var fs = new int[RoleFilaments.Keys.Length];
        var ts = new ToolId[fs.Length];
        for (int k = 0; k < fs.Length; k++)
        {
            FilamentId from = f.Of((FilamentRole)k);
            int to = lt.ResolveMixed(from.Value);
            fs[k] = to;
            ts[k] = to == from.Value ? t.Of((FilamentRole)k) : _toolOf(new FilamentId(to));
            changed |= to != from.Value;
        }

        // 按墙圈分组的墙圈表：原版槽位混色同开时照样按墙圈拆〔Lix：GCode/ToolOrdering.cpp、GCode.cpp 按区域配置的墙耗材判分组，与零件所在槽无关〕。
        // 图案引用混色槽时墙圈耗材是槽号：原版按槽号收进层耗材表、resolve_mixed_filaments 换成本层分量，
        // 墙圈表同样经本层解析（整层解析的槽换成分量，子层组的槽保留槽号），免得按槽号的头换刀。
        WallRings? rings = roles.Rings is { } wr ? MapRings(wr, lt) : null;
        changed |= !ReferenceEquals(rings, roles.Rings);
        return changed ? new RegionRoles(RoleFilaments.FromValues(fs), new RoleTools(ts[0], ts[1], ts[2], ts[3], ts[4], ts[5])) { Rings = rings } : null;
    }

    private WallRings MapRings(WallRings rings, SlotLayerTools lt)
    {
        RingTable? outer = rings.Outer is { } o ? MapRingTable(o, lt) : null;
        RingTable? inner = rings.Inner is { } i ? MapRingTable(i, lt) : null;
        return ReferenceEquals(outer, rings.Outer) && ReferenceEquals(inner, rings.Inner) ? rings : rings with { Outer = outer, Inner = inner };
    }

    private RingTable MapRingTable(RingTable table, SlotLayerTools lt)
    {
        bool changed = false;
        (FilamentId Filament, ToolId Tool) Map((FilamentId Filament, ToolId Tool) e)
        {
            int to = lt.ResolveMixed(e.Filament.Value);
            if (to == e.Filament.Value)
            {
                return e;
            }

            changed = true;
            var f = new FilamentId(to);
            return (f, _toolOf(f));
        }

        (FilamentId Filament, ToolId Tool)[] byRing = Array.ConvertAll(table.ByRing, e => Map(e));
        var ordered = new List<(FilamentId Filament, ToolId Tool)>(table.Ordered.Length);
        foreach ((FilamentId Filament, ToolId Tool) e in table.Ordered)
        {
            (FilamentId Filament, ToolId Tool) m = Map(e);
            if (!ordered.Exists(x => x.Filament == m.Filament))
            {
                ordered.Add(m); // 原版 ordered_perimeter_extruders 去重保序；解析后同一分量只留首次
            }
        }

        return changed ? new RingTable(byRing, [.. ordered]) { Preserves = table.Preserves } : table;
    }

    private SliceUnitResult MapUnit(SliceUnitResult r, SlotLayerTools lt)
    {
        LayerRegion[]? mapped = null;
        ReadOnlySpan<LayerRegion> src = r.Regions;
        for (int k = 0; k < src.Length; k++)
        {
            RegionDescriptor d = src[k].Descriptor;
            RegionRoles roles = d.Roles ?? new RegionRoles(RoleFilaments.Uniform(d.Filament), RoleTools.Uniform(d.Tool));
            if (MapRoles(roles, lt) is not { } nr)
            {
                continue;
            }

            mapped ??= src.ToArray();

            // 区域耗材（排序键）不变，只换各用途：P7 按用途拆块，得到物理耗材的块。
            var nd = new RegionDescriptor(d.ObjectIndex, d.Instance, d.Group, d.Layer, d.Filament, d.Tool, d.Parts.ToArray(), d.Config, d.Compensation) { Roles = nr, Configured = d.Configured };
            mapped[k] = new LayerRegion(nd, src[k].Compensated, src[k].XyCompensated, src[k].Uncompensated) { FillParts = src[k].FillParts };
        }

        return mapped is null ? r : new SliceUnitResult(mapped, r.YieldSet.ToArray(), r.YieldedDomain) { LocalZ = r.LocalZ, ElephantFootLslices = r.ElephantFootLslices };
    }

    private InfillUnitResult MapInfill(InfillUnitResult fill, SlotLayerTools lt)
    {
        RegionInfill[]? mapped = null;
        ReadOnlySpan<RegionInfill> src = fill.Regions;
        for (int k = 0; k < src.Length; k++)
        {
            InfillPath[]? paths = null;
            ReadOnlySpan<InfillPath> ps = src[k].Paths;
            for (int i = 0; i < ps.Length; i++)
            {
                if (ps[i].Roles is { } roles && MapRoles(roles, lt) is { } nr)
                {
                    paths ??= ps.ToArray();
                    paths[i] = ps[i].WithRoles(nr);
                }
            }

            if (paths is not null)
            {
                mapped ??= src.ToArray();
                mapped[k] = new RegionInfill(paths, src[k].Areas.ToArray(), src[k].Report);
            }
        }

        return mapped is null
            ? fill
            : new InfillUnitResult(mapped) { Fallbacks = fill.Fallbacks, InternalAreas = fill.InternalAreas, SparseDensities = fill.SparseDensities };
    }

    /// <summary>首层 brim 的物体耗材按首层解析〔Lix Print.cpp；逐件按各物体层表的首层，<c>seq_mixed_resolution</c>〕；没有要换的返回原计划。</summary>
    public Brim.BrimPlan MapBrim(Brim.BrimPlan brim)
    {
        ArgumentNullException.ThrowIfNull(brim);
        if (brim.Instances.Length == 0 || _layers.Length == 0 || (_perObject is null && _layers[0].Resolution.Count == 0))
        {
            return brim;
        }

        bool changed = false;
        var list = new List<Brim.InstanceBrim>(brim.Instances.Length);
        foreach (Brim.InstanceBrim b in brim.Instances)
        {
            SlotLayerTools? first = _perObject is null ? _layers[0]
                : _perObject.TryGetValue(b.Owner.ObjectIndex.Value, out (int[] Layers, SlotLayerTools[] Tools) po) && po.Tools.Length > 0 ? po.Tools[0] : null;
            int to = first?.ResolveMixed(b.Filament.Value) ?? b.Filament.Value;
            if (to == b.Filament.Value)
            {
                list.Add(b);
                continue;
            }

            changed = true;
            list.Add(new Brim.InstanceBrim(b.Owner, new FilamentId(to), b.Zone, b.Loops.ToArray(), b.ClippedArea2) { Members = b.Members });
        }

        return changed ? new Brim.BrimPlan(brim.LineWidthNm, brim.SpacingNm, brim.HeightNm, list) { LoopClipNm = brim.LoopClipNm } : brim;
    }

    /// <summary>本层有区域的用途耗材是子层组的槽（其墙环在子层里打）：P7 不给这些单元出斜接缝（同 Local-Z 裁分的单元，<see cref="LayerPathUnit.LocalZClipped"/>）。</summary>
    public bool SubLayered(int layer, ReadOnlySpan<RegionDescriptor> descriptors)
    {
        HashSet<int> slots = _groupSlots[layer];
        if (slots.Count == 0)
        {
            return false;
        }

        foreach (RegionDescriptor d in descriptors)
        {
            // 逐件：只看本物体在该层的子层组。
            List<SlotSubLayerGroup>? own = _perObject is null ? null : GroupsOf(d.ObjectIndex.Value, layer);
            for (int k = 0; k < RoleFilaments.Keys.Length; k++)
            {
                int f = d.FilamentOf((FilamentRole)k).Value;
                if (own is null ? slots.Contains(f) : own.Exists(g => g.Slot == f))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// 子层输出〔Lix GCode.cpp〕：本层子层组的槽块整块取下，各分量按组次序在子层 Z（层顶 − 槽层高 + 前面各子层高 + 本子层高；渐变槽按物体的层段位置重求）复制一份几何，
    /// 截面高 = 子层高，流量乘 子层高 / 槽层高。照原版每个分量先打本层名义部分、再在子层 Z 打槽的几何：子层片段接在该分量的名义块之后（同一工具，不另换刀），
    /// 分量没有名义块时另起一块；层内工具次序由 P7t 按分量次序排。逐零件渐变的实例按零件分项（<see cref="EmitPerVolume"/>），其余按逐物体渐变。没有子层组时原样返回。
    /// </summary>
    public LayerToolpaths Apply(LayerToolpaths tp, int layer)
    {
        ArgumentNullException.ThrowIfNull(tp);
        SlotLayerTools lt = _layers[layer];
        HashSet<int> slots = _groupSlots[layer];
        if (slots.Count == 0)
        {
            return tp;
        }

        ReadOnlySpan<ToolBlock> src = tp.Blocks;
        var keep = new List<int>(src.Length);
        var slotSegments = new Dictionary<int, PathSegment[]>();
        for (int i = 0; i < src.Length; i++)
        {
            if (slots.Contains(src[i].Filament.Value))
            {
                // 混色槽不是真实工具（写出器没有它的耗材），不进本层换刀；几何只在子层里打。
                slotSegments[src[i].Filament.Value] = src[i].Segments.ToArray();
            }
            else
            {
                keep.Add(i);
            }
        }

        double height = _output[layer].ThicknessNm / 1e6;
        var extra = new SortedDictionary<int, List<PathSegment>>();
        foreach ((int? only, SlotSubLayerGroup grp, double printZ) in WorkOf(layer))
        {
            if (!slotSegments.TryGetValue(grp.Slot, out PathSegment[]? segs) || segs.Length == 0)
            {
                continue;
            }

            for (int subIdx = 0; subIdx < grp.Components.Count; subIdx++)
            {
                int comp = grp.Components[subIdx];
                (double defaultH, double defaultZ, double lh) = grp.DefaultSub(subIdx, printZ, height);
                bool created = false;
                if (!extra.TryGetValue(comp, out List<PathSegment>? list))
                {
                    list = [];
                    extra[comp] = list;
                    created = true;
                }

                for (int s0 = 0; s0 < segs.Length;)
                {
                    ObjectRef? owner = segs[s0].Owner ?? segs[s0].Attribution;
                    int obj = owner?.ObjectIndex.Value ?? -1;
                    int s1 = s0 + 1;
                    while (s1 < segs.Length && (segs[s1].Owner ?? segs[s1].Attribution) == owner)
                    {
                        s1++;
                    }

                    ReadOnlySpan<PathSegment> run = segs.AsSpan(s0, s1 - s0);
                    s0 = s1;
                    if (only is int o && obj != o)
                    {
                        continue; // 逐件：本组只管它所属物体的片段
                    }

                    if (grp.IsGradient && _volumes is not null && grp.PerVolume.Keys.Any(k => k.Object == obj))
                    {
                        EmitPerVolume(list, run, grp, obj, comp, subIdx, printZ, defaultH, defaultZ, lh);
                        continue;
                    }

                    double subH = defaultH;
                    double subZ = defaultZ;
                    if (grp.IsGradient && grp.PerObject.TryGetValue(obj, out SlotGradient? g))
                    {
                        (double r1, double r2) = g.Ratios();
                        (subH, subZ) = grp.SubWithRatios(r1, r2, subIdx, printZ, lh);
                    }

                    foreach (PathSegment seg in run)
                    {
                        Emit(list, seg, seg.Paths, subH, subZ, lh);
                    }
                }

                if (created && list.Count == 0)
                {
                    extra.Remove(comp);
                }
            }
        }

        // 子层片段接在分量的第一个名义块之后；没有名义块的分量另起一块（层内次序由 P7t 排）。
        var blocks = new List<ToolBlock>(keep.Count + extra.Count);
        var map = new List<int>(keep.Count + extra.Count); // 原块下标；−1 为新起的块
        var tails = new List<List<PathSegment>?>(keep.Count + extra.Count);
        var used = new HashSet<int>();
        foreach (int i in keep)
        {
            ToolBlock b = src[i];
            List<PathSegment>? tail = null;
            if (!b.LocalZ && extra.TryGetValue(b.Filament.Value, out List<PathSegment>? t) && used.Add(b.Filament.Value))
            {
                tail = t;
            }

            blocks.Add(tail is null ? b : Append(b, tail));
            map.Add(i);
            tails.Add(tail);
        }

        foreach ((int f, List<PathSegment> t) in extra)
        {
            if (used.Add(f))
            {
                var id = new FilamentId(f);
                blocks.Add(new ToolBlock(id, _toolOf(id), t));
                map.Add(-1);
                tails.Add(null);
            }
        }

        ToolBlock[] result = [.. blocks];
        Func<int, Geo.Point2, bool, ToolBlock>? replan = tp.Replan;
        Func<IReadOnlyDictionary<ObjectRef, FilamentId>, LayerToolpaths>? withBrimAt = tp.WithBrimAt;
        return new LayerToolpaths(tp.OutputLayer, tp.ZNm, result)
        {
            FlushOrder = tp.FlushOrder,
            FlushSet = tp.FlushSet,
            RetractZones = tp.RetractZones,
            Crossing = tp.Crossing,
            LocalZPasses = tp.LocalZPasses,
            PreserveOrder = tp.PreserveOrder,
            PreserveOrderByObject = tp.PreserveOrderByObject,
            SlotGroups = _perObject is null ? lt.Groups : UnionGroups(layer),
            SlotGroupsByObject = _perObject is null ? null : GroupsByObject(layer),
            Replan = replan is null ? null : (i, p, d) => map[i] < 0 ? result[i] : tails[i] is { } t ? Append(replan(map[i], p, d), t) : replan(map[i], p, d),
            WithBrimAt = withBrimAt is null ? null : b => Apply(withBrimAt(b), layer),
            BrimGroups = tp.BrimGroups,
        };
    }

    /// <summary>
    /// 逐零件渐变的子层片段〔Lix GCode.cpp〕：本实例的槽路径按来源区域分项，带零件标签的零件各一项（零件号升序，原版按 ModelVolume id），按零件自己的层段求子层高 / 子层顶；
    /// 该零件层段末层、两分量、主导分量号小时不拆，整层高、Z = 层顶，只由主导分量打。不带标签的区域合为一项，按逐物体层段求；没有来源区域的路径（支撑）放最后，
    /// Z 取不带标签那一项的子层顶，截面高与流量比取最后一项的（原版沿用上一项）。
    /// </summary>
    private void EmitPerVolume(List<PathSegment> list, ReadOnlySpan<PathSegment> run, SlotSubLayerGroup grp, int obj, int comp, int subIdx, double printZ, double defaultH, double defaultZ, double lh)
    {
        var parts = new SortedSet<int>();
        bool untagged = false;
        bool unsourced = false;
        foreach (PathSegment seg in run)
        {
            foreach (ExtrusionPath p in seg.Paths)
            {
                int part = PartOf(p);
                if (part >= 0)
                {
                    parts.Add(part);
                }
                else
                {
                    untagged |= part == -1;
                    unsourced |= part == -2;
                }
            }
        }

        double lastH = defaultH;
        foreach (int part in parts)
        {
            if (!grp.PerVolume.TryGetValue((obj, part), out SlotGradient? vg))
            {
                continue;
            }

            double subH;
            double subZ;
            if (grp.VolumeNoSplit(vg, out int dominant))
            {
                if (comp != dominant)
                {
                    continue;
                }

                (subH, subZ) = (lh, printZ);
            }
            else
            {
                (double r1, double r2) = vg.Ratios();
                (subH, subZ) = grp.SubWithRatios(r1, r2, subIdx, printZ, lh);
            }

            lastH = subH;
            foreach (PathSegment seg in run)
            {
                Emit(list, seg, Filter(seg, part), subH, subZ, lh);
            }
        }

        double objZ = defaultZ;
        if (untagged)
        {
            double objH = defaultH;
            if (grp.PerObject.TryGetValue(obj, out SlotGradient? g))
            {
                (double r1, double r2) = g.Ratios();
                (objH, objZ) = grp.SubWithRatios(r1, r2, subIdx, printZ, lh);
            }

            lastH = objH;
            foreach (PathSegment seg in run)
            {
                Emit(list, seg, Filter(seg, -1), objH, objZ, lh);
            }
        }

        if (unsourced)
        {
            foreach (PathSegment seg in run)
            {
                Emit(list, seg, Filter(seg, -2), lastH, objZ, lh);
            }
        }
    }

    private ExtrusionPath[] Filter(PathSegment seg, int part)
    {
        var paths = new List<ExtrusionPath>();
        foreach (ExtrusionPath p in seg.Paths)
        {
            if (PartOf(p) == part)
            {
                paths.Add(p);
            }
        }

        return [.. paths];
    }

    // 路径的零件：来源区域（改写前的区域描述，即原版 by_region 的区域；别的区域归来的填充取归属区域 PathSource.FillOwner，原版 group_fills）的表项有零件标签时为零件号，没有为 −1，没有来源区域为 −2。
    private int PartOf(ExtrusionPath p)
    {
        if (p.Source is not PathSource s)
        {
            return -2;
        }

        (LayerPlan plan, UnitSlot<SliceUnitResult>[] regions, Func<Slicing.RegionConfigRef, (int Object, int Part)?> volumeOf) = _volumes!.Value;
        (RegionGroupId group, int groupLayer, int region) = s.FillOwner ?? (s.Group, s.GroupLayer, s.Region);
        return regions[plan.Slot(group, groupLayer)].Value is { } r && volumeOf(r.Regions[region].Descriptor.Config) is (int, int Part) v ? v.Part : -1;
    }

    // 一个子层片段：截面高 = 子层高，流量乘 子层高 / 槽层高，片段带子层 Z。
    private static void Emit(List<PathSegment> list, PathSegment seg, ReadOnlySpan<ExtrusionPath> src, double subH, double subZ, double lh)
    {
        if (src.Length == 0 || !(subH > 0.0))
        {
            return;
        }

        double ratio = subH / lh;
        long hNm = Math.Max(1, (long)CText.RoundHalfAway(subH * 1e6));
        long zNm = (long)CText.RoundHalfAway(subZ * 1e6);
        var paths = new List<ExtrusionPath>(src.Length);
        foreach (ExtrusionPath p in src)
        {
            paths.Add(Scale(p, hNm, ratio));
        }

        list.Add(new PathSegment(seg.Owner, paths) { LocalZNm = zNm });
    }

    private static ToolBlock Append(ToolBlock b, List<PathSegment> tail)
    {
        var segs = new List<PathSegment>(b.Segments.Length + tail.Count);
        segs.AddRange(b.Segments.ToArray());
        segs.AddRange(tail);
        return new ToolBlock(b.Filament, b.Tool, segs) { TowerInsert = b.TowerInsert };
    }

    // 本层要出子层的（物体，组，层顶）：逐层为全局层表的组（物体不限）；逐件为各物体在该层的组，层顶取物体层表的该层（与输出层同 Z）。
    private IEnumerable<(int? Obj, SlotSubLayerGroup Group, double PrintZ)> WorkOf(int layer)
    {
        if (_perObject is null)
        {
            foreach (SlotSubLayerGroup g in _layers[layer].Groups)
            {
                yield return (null, g, _layers[layer].PrintZ);
            }

            yield break;
        }

        foreach ((int obj, (int[] js, SlotLayerTools[] local)) in _perObject)
        {
            int i = Array.BinarySearch(js, layer);
            if (i < 0)
            {
                continue;
            }

            foreach (SlotSubLayerGroup g in local[i].Groups)
            {
                yield return (obj, g, local[i].PrintZ);
            }
        }
    }

    // 逐件：物体在该层的子层组（不在其层表上为空）。
    private List<SlotSubLayerGroup> GroupsOf(int obj, int layer)
    {
        if (_perObject is null || !_perObject.TryGetValue(obj, out (int[] Layers, SlotLayerTools[] Tools) po))
        {
            return [];
        }

        int i = Array.BinarySearch(po.Layers, layer);
        return i < 0 ? [] : po.Tools[i].Groups;
    }

    // 逐件：各物体在该层的子层组（只收有组的物体）；P7t 扁平序列按实例取本物体的（SequentialFlatten）。
    private SortedDictionary<int, IReadOnlyList<SlotSubLayerGroup>>? GroupsByObject(int layer)
    {
        var map = new SortedDictionary<int, IReadOnlyList<SlotSubLayerGroup>>();
        foreach (int obj in _perObject!.Keys)
        {
            if (GroupsOf(obj, layer) is { Count: > 0 } g)
            {
                map[obj] = g;
            }
        }

        return map.Count == 0 ? null : map;
    }

    // 逐件且未按实例拆开时（只有一个物体）的整层组：各物体组依次相接。
    private List<SlotSubLayerGroup> UnionGroups(int layer)
    {
        var all = new List<SlotSubLayerGroup>();
        foreach (int obj in _perObject!.Keys)
        {
            all.AddRange(GroupsOf(obj, layer));
        }

        return all;
    }

    // 子层流量：mm3_per_mm 乘 子层高 / 槽层高，截面高 = 子层高；本库按截面积公式反求线宽使面积相同。
    private static ExtrusionPath Scale(ExtrusionPath p, long heightNm, double ratio)
    {
        double area = GCode.ExtrusionMath.CrossSectionMm2(p.WidthNm, p.HeightNm) * ratio;
        double h = heightNm / 1e6;
        double w = (area / h) + (GCode.ExtrusionMath.Gamma * h);
        long widthNm = Math.Max(1, (long)CText.RoundHalfAway(w * 1e6));
        return p.WithSubLayer(widthNm, heightNm, ratio);
    }
}
