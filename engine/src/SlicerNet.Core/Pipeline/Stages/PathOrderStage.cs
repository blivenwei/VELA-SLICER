using System;
using System.Collections.Generic;
using SlicerNet.Core.Infill;
using SlicerNet.Core.Model;
using SlicerNet.Core.Paths;
using SlicerNet.Core.Slicing;
using SlicerNet.Core.ToolChange;
using SlicerNet.Core.Walls;

namespace SlicerNet.Core.Pipeline.Stages;

/// <summary>P7 路径排序的阶段体：按输出层并行，每层收集非"不输出"的单元，调用 <see cref="LayerPathPlanner"/>。冲刷改派表经 P7t 同一声明的视图读取，在逐层并行之前按输出层顺序求一次。</summary>
public sealed class PathOrderStage : StageBody
{
    private readonly Func<FlushSettings>? _flush;
    private readonly Func<CrossingSettings?>? _crossing;
    private readonly Func<RegionConfigRef, ExtrusionRole, string?>? _fillSignature;
    private readonly Func<bool>? _curled;

    public PathOrderStage()
        : base(StageIds.PathOrder)
    {
    }

    /// <param name="flush">改派配置的构造；null 时不改派（测试图）。</param>
    /// <param name="crossing">避免跨墙空驶的配置；null 或结果为 null 时不求本层几何（开关关闭、测试图）。</param>
    /// <param name="fillSignature">区域配置表项在填充角色上的填充键签名（原版 group_fills 的分组参数）；null 时不归并（测试图）。</param>
    /// <param name="curled">卷边降速是否生效（<c>enable_overhang_speed</c> 与 <c>slowdown_for_curled_perimeters</c> 都开）；null 或 false 时不估计卷边。</param>
    internal PathOrderStage(Func<FlushSettings>? flush, Func<CrossingSettings?>? crossing = null, Func<RegionConfigRef, ExtrusionRole, string?>? fillSignature = null, Func<bool>? curled = null)
        : base(StageIds.PathOrder)
    {
        _flush = flush;
        _crossing = crossing;
        _fillSignature = fillSignature;
        _curled = curled;
    }

    /// <summary>槽位式混色（格式 B）的设置：有混色槽且参数校验通过时由 P1 给出；为 null 或没有混色槽出现在层上时各层不变。</summary>
    internal Mixed.MixedSlotSetup? MixedSlots { get; init; }

    /// <summary>逐零件渐变：区域配置表项 → 带标签的（物体，零件）（<see cref="RegionConfigTable.GradientVolumeOf"/>）；没有零件表项时为 null，只走逐物体渐变。</summary>
    internal Func<Slicing.RegionConfigRef, (int Object, int Part)?>? GradientVolumeOf { get; init; }

    /// <summary>区域配置表项的 Z 抗锯齿设置：开着的表项给出 <see cref="ZaaRegion"/>，没开为 null。为 null 时不做 Z 轮廓（测试图）。</summary>
    internal Func<RegionConfigRef, ZaaRegion?>? Zaa { get; init; }

    /// <summary>物体 <c>line_width</c>（nm，第一列按第一个喷嘴换算）：自动抬升悬垂区用；为 null 时不求悬垂区（测试图）。</summary>
    internal Func<int, long>? LiftLineWidth { get; init; }

    public override void Execute(PipelineRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        LayerPlan plan = run.Plan ?? throw new InvalidOperationException("layer plan not available");
        OutputLayerPlan layers = run.Layers ?? throw new InvalidOperationException("output layer plan not available");
        ObjectTable objects = run.Objects ?? throw new InvalidOperationException("object table not available");

        // 悬垂区到写出时才求，线宽在本阶段读定：输出里的闭包不得再读配置（D-PERF-012 3.1）。
        long[]? liftWidths = LiftLineWidth is null ? null : new long[objects.Objects.Length];
        for (int k = 0; liftWidths is not null && k < liftWidths.Length; k++)
        {
            liftWidths[k] = LiftLineWidth!(objects.Objects[k].Index.Value);
        }

        UnitSlot<SliceUnitResult>[] regions = run.Upstream<UnitSlot<SliceUnitResult>[]>(StageIds.Regions);
        UnitSlot<WallUnitResult>[] walls = run.Upstream<UnitSlot<WallUnitResult>[]>(StageIds.Walls);

        // 卷边估计：用接缝放置之前的墙（原版在生墙之后、写出之前估计，环尚未按接缝切开〔Lix Print.cpp、PrintObject.cpp〕）。
        SlicePlan? slicePlan = run.TryUpstream(StageIds.Slice, out SliceStageOutput? p3) ? p3.Plan : null;
        Slicing.LayerSlices lslices = Slicing.LayerSlices.For(regions, slicePlan); // 原版 lslices 共用表（与接缝、P6 同一份）
        Walls.CurledLineSet[]?[]? curledOfGroup = _curled?.Invoke() == true ? CurledByGroup(plan, regions, walls, lslices, run.Options.MaxDegreeOfParallelism, run.Options.Cancellation) : null;

        // 接缝放置：排序之前按实例跨层定各墙环的接缝，与原版写出前对整个物体放接缝同一时机〔Lix GCode/SeamPlacer.cpp〕。
        walls = Walls.Seams.SeamPlacer.Apply(regions, walls, run.TryUpstream(StageIds.Load, out PreparedScene? scene) ? scene : null,
            slicePlan, run.Options.MaxDegreeOfParallelism, run.Options.Cancellation);
        UnitSlot<InfillUnitResult>[] infill = run.Upstream<UnitSlot<InfillUnitResult>[]>(StageIds.Infill);
        Brim.BrimPlan brim = run.TryUpstream(StageIds.Brim, out Brim.BrimPlan? b) ? b : Brim.BrimPlan.Empty; // 测试图可以不装 PB
        FlushSettings? flushSettings = _flush?.Invoke();
        if (flushSettings is not null && run.TryUpstream(StageIds.PostSliceChecks, out OutputLayerPlan? p5a) && p5a.HeaderOnlyZs.Count > 0
            && ToolChange.ToolOrderSettings.LookaheadCutOf(layers, p5a.HeaderOnlyZs) is { } cut)
        {
            flushSettings.Order = flushSettings.Order with { LookaheadCut = cut }; // 与 P7t 同一份（P7 改派表的层内顺序须与 P7t 重算一致）
        }

        CrossingSettings? crossing = _crossing?.Invoke();

        // 槽位式混色〔Lix：ToolOrdering.cpp resolve_mixed_filaments 在冲刷排序之前〕：按各层实际打印的耗材解析，整层取一个分量的槽把各用途耗材换成物理耗材，
        // 子层组的槽在本层路径排好后取下、按分量出子层路径。支撑耗材指到槽时照常参与解析。
        SlotMixOutput? slotMix = null;
        int[]? dontCare = null;
        SortedSet<int>[]? rawBaseSets = null; // 开冲刷改派时解析前的层集合（可覆盖的部分不计入），供接触面为槽时判"只剩界面耗材"
        Support.SupportPlan? sp = run.TryUpstream(StageIds.Support, out Support.SupportPlan? spIn) && !spIn.IsEmpty ? spIn : null;
        (UnitSlot<SliceUnitResult>[] Regions, UnitSlot<InfillUnitResult>[] Infill, Brim.BrimPlan Brim) unresolved = (regions, infill, brim);
        if (MixedSlots is { } slotSetup)
        {
            if (flushSettings is null)
            {
                throw new InvalidOperationException("tool order settings not wired for mixed filament slots (D-MIX-002 step 6)");
            }

            // 开冲刷改派时按解析前的区域耗材求可覆盖部分与"任意"层取值（原版 collect_extruders、handle_dontcare_extruder 都在解析之前）。
            List<IReadOnlyList<FlushItem>>? rawItems = flushSettings.AnyOn ? FlushItems(plan, layers, regions, walls, infill) : null;
            // 有支撑时"任意"层取值含解析前的支撑耗材（原版 collect_extruders 先收支撑耗材）。
            (SortedSet<int>[] Explicit, Action<int, SortedSet<int>> Pin, bool[] Any)? rawSupport = rawItems is not null && sp is not null ? RawSupportSets(sp, layers) : null;
            dontCare = rawItems is null ? null : FlushOverridePlan.DontCare(rawItems, flushSettings, rawSupport?.Explicit, rawSupport?.Pin, rawSupport?.Any);
            rawBaseSets = rawItems is null ? null : FlushOverridePlan.LayerBaseSets(rawItems, flushSettings);
            slotMix = SlotMixOutput.Build(slotSetup, plan, layers, regions, walls, infill, f => flushSettings.Map.ToolOf(f), p3?.Rafts, sp,
                rawItems, rawItems is null ? null : flushSettings, dontCare, GradientVolumeOf, flushSettings);
            if (slotMix is not null)
            {
                regions = slotMix.Regions;
                infill = slotMix.Infill;
                brim = slotMix.MapBrim(brim);
            }
        }

        // Z 抗锯齿的 Z 轮廓〔Lix Print.cpp：熨烫之后、支撑与写出之前〕：开着的物体先建网格求交树，各层排好后就地重采样。
        ZContour? zContour = Zaa is { } zaa && p3 is not null ? ZContour.Build(p3.Plan, zaa, run.Options.Cancellation) : null;
        Geo.Point2 tourStart = flushSettings?.TourStart ?? default;
        List<IReadOnlyList<FlushItem>>? flushItems = flushSettings is { AnyOn: true } ? FlushItems(plan, layers, regions, walls, infill) : null;
        if (flushItems is not null)
        {
            GroupedInnerFlushCheck(flushItems, flushSettings!);
        }

        // 有支撑时改派表在支撑耗材解析中求（显式支撑耗材与限定钉入的耗材进层集合）。
        // 按墙圈分组图案的保序层：改派表与 P7t 用同一收集次序定层序。
        IReadOnlyList<FilamentId>?[]? preserve = flushItems is not null ? CollectedOrders(plan, layers, regions, walls, infill, flushItems, flushSettings!) : null;
        FlushOverridePlan? flush = flushItems is not null && sp is null
            ? FlushOverridePlan.Build(flushItems, flushSettings!, slotMix?.FlushHooks(dontCare), preserve: preserve, preserveAscending: MixedSlots is not null) : null;

        // 支撑路径只在内部自查开关打开时接入（P7 → P6s 数据边随开关存在）；支撑计划为空时与无支撑逐字节相同。
        SupportLayerPaths?[]? support = null;
        Dictionary<ObjectRef, List<Geo.PolygonSet>>?[]? islands = null;
        if (sp is not null)
        {
            support = SupportByLayer(sp, plan, layers, regions, walls, infill, brim, flushSettings ?? throw new InvalidOperationException("tool order settings not wired for support paths (D-SUP-001 S6)"),
                slotMix, unresolved, flushItems, dontCare, rawBaseSets, preserve, MixedSlots is not null, out FlushOverridePlan? supportFlush, MixedSlots);
            flush ??= supportFlush;
            islands = SupportIslandsByLayer(sp, layers);
        }

        run.RunOutputLayers(ctx =>
        {
            OutputLayer layer = layers[ctx.Index];
            var units = new List<LayerPathUnit>(layer.Units.Length);
            var sliceOfUnit = crossing is null ? null : new List<(ObjectRef Owner, SliceUnitResult Regions, InfillUnitResult Infill)>(layer.Units.Length);
            Dictionary<ObjectRef, Mixed.LocalZLayerPlan>? localZ = null;
            foreach (UnitRef u in layer.Units)
            {
                SliceUnitResult r = regions[plan.Slot(u.Group, u.GroupLayer)].Value!;
                if (!r.NotOutput && r.LocalZ is { } lz)
                {
                    Model.RegionGroupKey lk = plan.GroupKey(u.Group);
                    (localZ ??= []).TryAdd(new ObjectRef(lk.ObjectIndex, lk.Instance), lz);
                }
            }

            // 启用裁分的实例先求出：其墙环不出斜接缝（原版裁分把环拆成普通路径，不经 extrude_loop）〔Lix：GCode.cpp〕。
            SortedDictionary<ObjectRef, LocalZSplit.Context>? localZContexts = localZ is null || flushSettings is null ? null : LocalZSplit.Contexts(localZ);
            foreach (UnitRef u in layer.Units)
            {
                int slot = plan.Slot(u.Group, u.GroupLayer);
                SliceUnitResult r = regions[slot].Value!;
                if (r.NotOutput)
                {
                    continue;
                }

                var descriptors = new RegionDescriptor[r.Regions.Length];
                var areas = new Geo.PolygonSet[r.Regions.Length];
                for (int j = 0; j < descriptors.Length; j++)
                {
                    descriptors[j] = r.Regions[j].Descriptor;
                    areas[j] = r.Regions[j].Compensated;
                }

                if (sliceOfUnit is not null)
                {
                    Model.RegionGroupKey gk = plan.GroupKey(u.Group);
                    sliceOfUnit.Add((new ObjectRef(gk.ObjectIndex, gk.Instance), r, infill[slot].Value!));
                }

                units.Add(new LayerPathUnit(u, descriptors, walls[slot].Value!, infill[slot].Value!)
                {
                    LowerOutline = LowerOutlineOf(plan, lslices, u, u.GroupLayer < 1 ? null : plan.WindowSlots(u.Group, u.GroupLayer, -1)),
                    WallLowerOutlines = LowerOutlinesBelow(plan, lslices, u, r, d => d.WallRunBottomNm),
                    SplitLowerOutlines = LowerOutlinesBelow(plan, lslices, u, r, d => d.WallSplitBottomNm),
                    CurledBelow = curledOfGroup is null || u.GroupLayer < 1 ? null : curledOfGroup[u.Group.Value]?[u.GroupLayer - 1],
                    RegionAreas = areas,
                    OwnerLslices = r.Regions.Length == 0 ? null : lslices.At(OwnerOf(plan, u), r.Regions[0].Descriptor.Layer.TopNm), // 岛序取原版 lslices（共用表）
                    LocalZClipped = (localZContexts is not null && localZContexts.ContainsKey(OwnerOf(plan, u))) || (slotMix is not null && slotMix.SubLayered(ctx.Index, descriptors)),
                    LocalZNoSeamGap = localZContexts is not null && localZContexts.ContainsKey(OwnerOf(plan, u)),
                });
            }

            // 层结果里的重排闭包（Replan、WithBrimAt）留住传入的令牌，而输出可能被下一次切片沿用（D-PERF-012 3.1）：不给本次运行的令牌，取消在层与层之间查。
            LayerToolpaths tp = LayerPathPlanner.Plan(layer.Index, layer.ZNm, units, objects, layer.Index == 0 && brim.Instances.Length > 0 ? brim : null, flush, support?[ctx.Index], tourStart, System.Threading.CancellationToken.None, _fillSignature, flushSettings?.InstanceLevel ?? false, flushSettings?.IslandOrder ?? IslandOrder.Default, AfterEmit(zContour));
            // 无上级墙环照原版丢弃，不出用户警告；数目只在 tp.OrphanWallLoops 作内部诊断。
            Dictionary<ObjectRef, Geo.PolygonSet>? islandSets = null;
            if (islands?[ctx.Index] is { } byOwner)
            {
                islandSets = [];
                foreach ((ObjectRef o, List<Geo.PolygonSet> sets) in byOwner)
                {
                    islandSets.Add(o, sets.Count == 1 ? sets[0] : Geo.RegionOps.Union(Geo.RingInput.FromRings(RingsOf(sets)), Geo.FillRule.NonZero, new Geo.RegionOptions { CancellationToken = ctx.Cancellation }));
                }
            }

            tp.RetractZones = RetractZones.Build(units, islandSets);
            if (liftWidths is not null)
            {
                tp.RetractZones = WithLiftOverhangs(tp.RetractZones, lslices, objects, layer.ZNm, liftWidths, p3?.Rafts);
            }

            if (crossing is not null)
            {
                tp.Crossing = CrossingOf(crossing, plan, regions, lslices, sliceOfUnit!, support?[ctx.Index], layer.ZNm);
            }

            if (localZContexts is not null && flushSettings is not null)
            {
                // 墙（与填充）按子层掩膜裁出子层路径，余下留在名义层〔Lix：GCode.cpp〕。
                tp = LocalZSplit.Apply(tp, localZContexts, f => flushSettings.Map.ToolOf(f), System.Threading.CancellationToken.None);
            }

            if (slotMix is not null)
            {
                // 槽位式混色的子层组：槽块取下，按分量出子层路径〔Lix：GCode.cpp〕。
                tp = slotMix.Apply(tp, ctx.Index);
            }

            if (MixedSlots is not null)
            {
                // 分组图案的保序层〔Lix：ToolOrdering.cpp resolve_mixed_filaments〕：配置里有混色槽时（不论有没有层用到）原版把每层耗材表按解析后的耗材号升序去重，收集次序随之丢掉；
                // preserve_extruder_order 仍在，照旧不做冲刷排序与前瞻、只旋转到在用工具。
                if (tp.PreserveOrder is not null)
                {
                    var ascending = new SortedSet<FilamentId>();
                    foreach (ToolBlock b in tp.Blocks)
                    {
                        ascending.Add(b.Filament);
                    }

                    // 逐件：原版每个物体自己的 ToolOrdering 各自 resolve_mixed_filaments，各物体的次序各自升序。
                    // 解析同全层：取解析后仍有块的耗材（子层槽位已换成分量块，槽号不再有块）并上本物体有路径的块的耗材（槽位分量），升序去重。
                    Dictionary<int, IReadOnlyList<FilamentId>>? byObject = null;
                    if (tp.PreserveOrderByObject is { } own)
                    {
                        byObject = [];
                        foreach (KeyValuePair<int, IReadOnlyList<FilamentId>> e in own)
                        {
                            var resolved = new SortedSet<FilamentId>();
                            foreach (FilamentId f in e.Value)
                            {
                                if (ascending.Contains(f))
                                {
                                    resolved.Add(f);
                                }
                            }

                            foreach (ToolBlock b in tp.Blocks)
                            {
                                foreach (PathSegment seg in b.Segments)
                                {
                                    if (seg.Paths.Length > 0 && seg.Attribution is ObjectRef a && a.ObjectIndex.Value == e.Key)
                                    {
                                        resolved.Add(b.Filament);
                                        break;
                                    }
                                }
                            }

                            byObject[e.Key] = [.. resolved];
                        }
                    }

                    tp = tp.WithPreserveOrder([.. ascending], byObject);
                }
            }

            return tp;
        });
    }

    // 下面两个闭包随路径产物留到下一次切片（D-PERF-012）：单独成方法，只挂住用到的几项，不挂住本阶段的配置视图与别的阶段输出。

    /// <summary>出一块之后的 Z 轮廓；没有时为 null。</summary>
    private static Action<ToolBlock>? AfterEmit(ZContour? contour) => contour is null ? null : b => contour.ApplyBlock(b, System.Threading.CancellationToken.None);

    /// <summary>用到时才求悬垂区。</summary>
    private static RetractZones WithLiftOverhangs(RetractZones zones, Slicing.LayerSlices lslices, ObjectTable objects, long zNm, long[] lineWidths, IReadOnlyDictionary<int, Slicing.RaftPlan>? rafts) =>
        zones.WithLiftOverhangs(() => LiftOverhangsOf(lslices, objects, zNm, lineWidths, rafts));

    /// <summary>
    /// 本层自动抬升的悬垂区〔Lix：GCode.cpp is_through_overhang〕：各物体各实例层顶落在原版 z 范围内的层的 loverhangs。
    /// z 范围照原版单精度：上端 z_f = (float) print_z，下端 max(0, z_f − 0.4f)；层取 print_z ≥ 下端且 ≤ z_f + EPSILON。
    /// </summary>
    private static List<Geo.PolygonSet> LiftOverhangsOf(Slicing.LayerSlices lslices, ObjectTable objects, long zNm, long[] lineWidths, IReadOnlyDictionary<int, Slicing.RaftPlan>? rafts)
    {
        float zf = (float)(objects.Translation.ZToBed(zNm) * 1e-6);
        float start = Math.Max(0f, zf - 0.4f);
        long fromNm = objects.Translation.ZToInternal((long)Math.Ceiling(start * 1e6 - 1e-6));
        long toNm = objects.Translation.ZToInternal((long)Math.Floor((zf + 1e-4) * 1e6 + 1e-6));
        var result = new List<Geo.PolygonSet>();
        for (int k = 0; k < lineWidths.Length; k++)
        {
            ObjectInfo obj = objects.Objects[k];
            int raft = rafts is not null && rafts.TryGetValue(obj.Index.Value, out Slicing.RaftPlan? rp) ? rp.Layers : 0;
            long w = lineWidths[k];
            foreach (ObjectInstanceInfo inst in obj.Instances)
            {
                result.AddRange(lslices.LiftOverhangs(new ObjectRef(obj.Index, inst.Instance), fromNm, toNm, w, raft));
            }
        }

        return result;
    }

    /// <summary>支撑岛〔Lix Support/SupportCommon.cpp〕：本支撑层全部出了路径的支撑层多边形之并，按输出层、实例收集（<see cref="Support.SupportPathPass"/> 之后只剩出了路径的面）。</summary>
    private static Dictionary<ObjectRef, List<Geo.PolygonSet>>?[] SupportIslandsByLayer(Support.SupportPlan sp, OutputLayerPlan layers)
    {
        var result = new Dictionary<ObjectRef, List<Geo.PolygonSet>>?[layers.Count];
        foreach (Support.InstanceSupport inst in sp.Instances)
        {
            var owner = new ObjectRef(inst.ObjectIndex, inst.Instance);
            foreach (Support.SupportLayer l in inst.Layers)
            {
                int j = OutputLayerPlanner.Find(layers, l.PrintZNm, SupportZEpsilonNm);
                if (j < 0)
                {
                    continue; // SupportByLayer 已对同一条件报错
                }

                foreach (Support.SupportArea a in l.Areas)
                {
                    if (a.Region.Count == 0 || a.OutsideIslands)
                    {
                        continue;
                    }

                    Dictionary<ObjectRef, List<Geo.PolygonSet>> byOwner = result[j] ??= [];
                    if (!byOwner.TryGetValue(owner, out List<Geo.PolygonSet>? sets))
                    {
                        sets = [];
                        byOwner.Add(owner, sets);
                    }

                    sets.Add(a.Region);
                }
            }
        }

        return result;
    }

    private static List<Geo.Point2[]> RingsOf(List<Geo.PolygonSet> sets)
    {
        var rings = new List<Geo.Point2[]>();
        foreach (Geo.PolygonSet set in sets)
        {
            for (int i = 0; i < set.Count; i++)
            {
                rings.Add(set[i].Outer.ToArray());
                for (int h = 0; h < set[i].HoleCount; h++)
                {
                    rings.Add(set[i].Hole(h).ToArray());
                }
            }
        }

        return rings;
    }

    /// <summary>
    /// 支撑单元按输出层归位并解析耗材：支撑层 k 属于其实例第一个区域组第 k 层所在的输出层。跟随当前（耗材为 null）的单元按该层层内顺序
    /// （与 P7t 同一函数 <see cref="ToolchangePlanner.LayerOrders"/>）取第一个非可溶、非支撑专用的耗材（都不是时取第一个）；基体跟随当前而界面已指定时，
    /// 基体取第一个非可溶且不同于界面耗材的耗材，没有时取界面耗材（本层没有可接手的耗材时已按冲刷矩阵补入）。
    /// 跟随当前不增加换刀：解析出的耗材都在该层集合内。<c>flush_into_support</c> 照读不起作用。
    /// </summary>
    /// <summary>支撑层与输出层 Z 对齐的容差（原版 EPSILON = 100 nm）。</summary>
    private const long SupportZEpsilonNm = SlotMixOutput.SupportZEpsilonNm;

    /// <summary>
    /// 各输出层解析前的支撑耗材（求"任意"层取值用，<see cref="FlushOverridePlan.DontCare"/>）：显式支撑耗材（槽号原样）、按本层集合钉入限定耗材的函数
    /// （同 <see cref="SupportByLayer"/>：通过限定的第一个非可溶耗材，没有时取限定解析出的并入集合）、该层有支撑路径。
    /// </summary>
    private static (SortedSet<int>[] Explicit, Action<int, SortedSet<int>> Pin, bool[] Any) RawSupportSets(Support.SupportPlan sp, OutputLayerPlan layers)
    {
        var explicitSets = new SortedSet<int>[layers.Count];
        var restricted = new SortedSet<(int Object, bool Interface)>?[layers.Count];
        var any = new bool[layers.Count];
        for (int j = 0; j < layers.Count; j++)
        {
            explicitSets[j] = [];
        }

        foreach (Support.InstanceSupport inst in sp.Instances)
        {
            bool restrictedObject = sp.InterfaceRuleOf(inst.ObjectIndex).Restriction is not null;
            foreach (Support.SupportLayer l in inst.Layers)
            {
                int j = OutputLayerPlanner.Find(layers, l.PrintZNm, SupportZEpsilonNm);
                if (j < 0)
                {
                    continue; // SupportByLayer 判结构错
                }

                foreach (Support.SupportPathUnit u in l.Units)
                {
                    any[j] = true;
                    if (u.Filament is FilamentId f)
                    {
                        explicitSets[j].Add(f.Value);
                    }
                    else if (restrictedObject)
                    {
                        (restricted[j] ??= []).Add((inst.ObjectIndex.Value, IsInterfaceRole(u.Use)));
                    }
                }
            }
        }

        void Pin(int j, SortedSet<int> set)
        {
            foreach ((int o, bool interfaceRole) in restricted[j] ?? [])
            {
                Support.SupportRestriction restriction = sp.InterfaceRuleOf(new ObjectIndex(o)).Restriction!;
                int pinned = 0;
                foreach (int f in set)
                {
                    if (restriction.Passes(f + 1, interfaceRole) && !restriction.Soluble(f))
                    {
                        pinned = f + 1;
                        break;
                    }
                }

                pinned = pinned > 0 ? pinned : restriction.Resolve(interfaceRole);
                if (pinned > 0)
                {
                    set.Add(pinned - 1);
                }
            }
        }

        return (explicitSets, Pin, any);
    }

    private static SupportLayerPaths?[] SupportByLayer(
        Support.SupportPlan sp, LayerPlan plan, OutputLayerPlan layers, UnitSlot<SliceUnitResult>[] regions, UnitSlot<WallUnitResult>[] walls, UnitSlot<InfillUnitResult>[] infill,
        Brim.BrimPlan brim, FlushSettings fs, SlotMixOutput? slotMix,
        (UnitSlot<SliceUnitResult>[] Regions, UnitSlot<InfillUnitResult>[] Infill, Brim.BrimPlan Brim)? unresolved,
        List<IReadOnlyList<FlushItem>>? flushItems, int[]? dontCare, SortedSet<int>[]? rawBaseSets,
        IReadOnlyList<FilamentId>?[]? preserve, bool preserveAscending, out FlushOverridePlan? flush, Mixed.MixedSlotSetup? slotSetup = null)
    {
        flush = null;
        // 实例第一个有层的区域组。
        var firstGroup = new Dictionary<(int Obj, int Inst), int>();
        for (int r = plan.GroupCount - 1; r >= 0; r--)
        {
            var g = new Model.RegionGroupId(r);
            Model.RegionGroupKey key = plan.GroupKey(g);
            if (plan.LayerSet(g).Count > 0)
            {
                firstGroup[(key.ObjectIndex.Value, key.Instance.Value)] = r;
            }
        }

        var entries = new List<(int Layer, ObjectRef Owner, Support.SupportPathUnit Unit)>();
        var explicitSets = new SortedSet<int>[layers.Count];
        // 槽位式混色：各层解析前的耗材号（物体各用途、指定耗材的支撑、首层 brim），供接触面耗材为混色槽时判"只剩界面耗材"。
        SortedSet<int>[]? rawSets = slotMix is not null && unresolved is not null ? new SortedSet<int>[layers.Count] : null;
        var restrictedSets = new SortedSet<(int Object, bool Interface)>?[layers.Count];
        var pins = new SortedSet<int>?[layers.Count];
        var pickNeeds = new SortedDictionary<int, (bool Base, bool Interface)>?[layers.Count];
        for (int j = 0; j < layers.Count; j++)
        {
            explicitSets[j] = [];
        }

        foreach (Support.InstanceSupport inst in sp.Instances)
        {
            if (!firstGroup.TryGetValue((inst.ObjectIndex.Value, inst.Instance.Value), out int _))
            {
                throw LayerPathPlanner.StructFailure("support of object " + inst.ObjectIndex.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) + " has no region group (D-SUP-001 S6)");
            }

            var owner = new ObjectRef(inst.ObjectIndex, inst.Instance);
            foreach (Support.SupportLayer l in inst.Layers)
            {
                int j = OutputLayerPlanner.Find(layers, l.PrintZNm, SupportZEpsilonNm);
                if (j < 0)
                {
                    throw LayerPathPlanner.StructFailure("support layer at Z " + l.PrintZNm.ToString(System.Globalization.CultureInfo.InvariantCulture) + " nm is not on an output layer (S-SUP-001 3.3.3; ADR-048)");
                }

                foreach (Support.SupportPathUnit u in l.Units)
                {
                    entries.Add((j, owner, u));
                    pickNeeds[j] ??= [];
                    (bool nb, bool ni) = pickNeeds[j]!.GetValueOrDefault(inst.ObjectIndex.Value);
                    pickNeeds[j]![inst.ObjectIndex.Value] =
                        (nb || (u.Filament is null && u.Use is Support.SupportAreaUse.Base or Support.SupportAreaUse.Transition), ni || IsInterfaceRole(u.Use));
                    if (u.Filament is FilamentId f)
                    {
                        explicitSets[j].Add(Explicit(f, j, owner).Value);
                        if (rawSets is not null)
                        {
                            (rawSets[j] ??= []).Add(f.Value);
                        }
                    }
                    else if (sp.InterfaceRuleOf(inst.ObjectIndex).Restriction is not null)
                    {
                        // 任一角色限定生效时两个角色都逐层钉（原版 has_support_filament_restriction；不限定的角色任何耗材都通过，只取本层第一个非可溶的）。
                        (restrictedSets[j] ??= []).Add((inst.ObjectIndex.Value, IsInterfaceRole(u.Use)));
                    }
                }
            }
        }

        // 冲刷进填充 / 进物体：有可覆盖的部分时，物体部分按改派表的层集合，显式支撑耗材与限定钉入的耗材也进改派表的层集合，
        // 跟随当前按改派表的层内顺序解析〔Lix ToolOrdering.cpp〕。与混色槽同用时支撑耗材取解析后的（MapSupport），"任意"层取值按含支撑的解析前集合（RawSupportSets）。
        SortedSet<int>[]? flushBase = null;
        if (flushItems is not null)
        {
            if (entries.Count == 0)
            {
                flush = FlushOverridePlan.Build(flushItems, fs, slotMix?.FlushHooks(dontCare), preserve: preserve, preserveAscending: preserveAscending);
            }
            else
            {
                flushBase = FlushOverridePlan.LayerBaseSets(flushItems, fs);
            }
        }

        // 各层耗材集合（与 P7 产出的块一致）与层内顺序。
        var dummies = new LayerToolpaths[layers.Count];
        for (int j = 0; j < layers.Count; j++)
        {
            var set = new SortedSet<int>(explicitSets[j]);
            if (flushBase is not null)
            {
                set.UnionWith(flushBase[j]);
            }
            else
            {
                AddObjectFilaments(set, j, regions, infill, brim);
            }

            slotMix?.ExpandGroups(j, set);

            // "任意"层（筏、只有"任意"支撑的层）取到混色槽：解析出的分量进本层集合并钉入，没有路径时只换刀。
            foreach (int f in slotMix?.DontCareFilaments(j) ?? [])
            {
                set.Add(f);
                (pins[j] ??= []).Add(f);
            }
            if (rawSets is not null)
            {
                if (flushBase is not null && rawBaseSets is not null)
                {
                    (rawSets[j] ??= []).UnionWith(rawBaseSets[j]);
                }
                else
                {
                    AddObjectFilaments(rawSets[j] ??= [], j, unresolved!.Value.Regions, unresolved.Value.Infill, unresolved.Value.Brim);
                }
            }

            // 支撑耗材限定〔Lix：ToolOrdering.cpp〕：跟随当前而限定生效的支撑，本层先钉一个耗材——
            // 层集合中通过限定的第一个非可溶耗材，没有时取限定解析出的耗材（并入层集合），解析时只取通过限定的（Follow）。
            SortedSet<int>? basePinned = null;
            foreach ((int o, bool interfaceRole) in restrictedSets[j] ?? [])
            {
                Support.SupportRestriction restriction = sp.InterfaceRuleOf(new ObjectIndex(o)).Restriction!;
                int pinned = 0;
                foreach (int f in set)
                {
                    if (restriction.Passes(f + 1, interfaceRole) && !restriction.Soluble(f))
                    {
                        pinned = f + 1;
                        break;
                    }
                }

                pinned = pinned > 0 ? pinned : restriction.Resolve(interfaceRole);
                if (pinned > 0)
                {
                    set.Add(pinned - 1);
                    (pins[j] ??= []).Add(pinned - 1);
                    if (!interfaceRole)
                    {
                        (basePinned ??= []).Add(o);
                    }
                }
            }

            // 基体补入耗材〔Lix ToolOrdering.cpp〕：基体跟随当前、界面已指定，本层有界面或 not_for_body，而层集合中没有可接手的耗材——补入 P6s 按冲刷矩阵取的耗材并钉入本层换刀；
            // 写出时基体取层内顺序中第一个非可溶、非界面的耗材（FollowUnrestricted）。槽位式混色时"可接手"按解析前的层耗材判，由 SlotMixOutput.Build 判出（PickBase、BasePinned）。
            foreach ((int o, (bool hasBase, bool hasInterface)) in pickNeeds[j] ?? [])
            {
                Support.SupportInterfaceRule rule = sp.InterfaceRuleOf(new ObjectIndex(o));
                if (slotMix is null && basePinned?.Contains(o) == true)
                {
                    continue;
                }

                IReadOnlyCollection<int> picked = slotMix is not null
                    ? slotMix.BasePicks(j, o)
                    : SlotMixOutput.PickBase(rule, hasBase, hasInterface, rawSets is not null ? [.. rawSets[j] ?? [], .. pins[j] ?? []] : set, fs.Soluble) is int pick
                    ? slotMix?.LayerFilaments(j, o, pick) ?? [pick]
                    : [];
                foreach (int p in picked)
                {
                    // 没有槽进层时 Build 不建解析表，此时补入的槽解析不出分量：判运行期 R1，不把槽号排进物理换刀。
                    // Build 补入的槽已并进解析输入，这里不会命中。
                    if (slotSetup?.IsMixedSlot(p) == true)
                    {
                        throw NotForBodyUnsupported(j);
                    }

                    set.Add(p);
                    (pins[j] ??= []).Add(p);
                }
            }

            var blocks = new List<ToolBlock>(set.Count);
            foreach (int f in set)
            {
                var id = new FilamentId(f);
                blocks.Add(new ToolBlock(id, fs.Map.ToolOf(id), []));
            }

            dummies[j] = new LayerToolpaths(j, 0, blocks);
        }

        var followOnly = new bool[layers.Count];
        foreach ((int j, ObjectRef _, Support.SupportPathUnit u) in entries)
        {
            followOnly[j] |= u.Filament is null;
        }

        FilamentId[][] orders;
        if (flushBase is not null)
        {
            var extra = new IReadOnlyCollection<int>[layers.Count];
            for (int j = 0; j < layers.Count; j++)
            {
                var e = new SortedSet<int>(explicitSets[j]);
                e.UnionWith(pins[j] ?? []);
                extra[j] = e;
            }

            flush = FlushOverridePlan.Build(flushItems!, fs, slotMix?.FlushHooks(dontCare), extra, followOnly, preserve, preserveAscending)
                ?? throw new InvalidOperationException("flush plan has overridable parts but builds empty (S-TC-002 3.2)");
            orders = new FilamentId[layers.Count][];
            for (int j = 0; j < layers.Count; j++)
            {
                orders[j] = flush.Order(j);
            }
        }
        else
        {
            orders = LayerOrders();
        }

        FilamentId[][] LayerOrders() => ToolchangePlanner.LayerOrders(dummies, fs.Order, (j, current) =>
        {
            if (!followOnly[j] || dummies[j].Blocks.Length > 0)
            {
                return null;
            }

            if (current is not FilamentId c)
            {
                throw LayerPathPlanner.StructFailure("support follows the current filament on output layer " + (j + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) + " but no tool is current (S-SUP-001 3.7.2)");
            }

            dummies[j] = new LayerToolpaths(j, 0, [new ToolBlock(c, fs.Map.ToolOf(c), [])]);
            return dummies[j];
        }, out int _);
        if (slotMix is not null)
        {
            for (int j = 0; j < orders.Length; j++)
            {
                orders[j] = slotMix.EnforceComponentOrder(j, orders[j]);
            }
        }

        var result = new SupportLayerPaths?[layers.Count];
        foreach ((int j, ObjectRef owner, Support.SupportPathUnit u) in entries)
        {
            Support.SupportInterfaceRule rule = sp.InterfaceRuleOf(owner.ObjectIndex);
            FilamentId f = u.Filament is FilamentId uf ? Explicit(uf, j, owner) : Follow(orders[j], u, j, rule, fs, rule.InterfaceFilament is FilamentId fi && slotMix?.IsSlot(fi.Value) == true);
            // 指定耗材为混色槽、解析成别的分量时同跟随当前，按实际打印的头重判小支撑周边。
            Support.SupportPathUnit w = (u.Filament is null || u.Filament != f) && sp.InterfaceRuleOf(owner.ObjectIndex).SmallByHead is { } small ? AtHead(u, fs.Map.ToolOf(f).Value, small) : u;
            (result[j] ??= new SupportLayerPaths()).Add(f, fs.Map.ToolOf(f), owner, w);
        }

        // 钉入的耗材留在本层换刀中（没有路径落在其上时 P7 补空块，原版同样排进本层换刀）。
        for (int j = 0; j < layers.Count; j++)
        {
            foreach (int p in pins[j] ?? [])
            {
                var id = new FilamentId(p);
                (result[j] ??= new SupportLayerPaths()).Reserved[p] = fs.Map.ToolOf(id);
            }
        }

        return result;

        FilamentId Explicit(FilamentId f, int j, ObjectRef owner) => slotMix?.MapSupport(j, owner.ObjectIndex.Value, f) ?? f;

        // 本层物体各用途实际打印的耗材与首层 brim 耗材。
        void AddObjectFilaments(SortedSet<int> set, int j, UnitSlot<SliceUnitResult>[] rs, UnitSlot<InfillUnitResult>[] fills, Brim.BrimPlan br)
        {
            foreach (UnitRef u in layers[j].Units)
            {
                int slot = plan.Slot(u.Group, u.GroupLayer);
                SliceUnitResult r = rs[slot].Value!;
                if (r.NotOutput)
                {
                    continue;
                }

                for (int k = 0; k < r.Regions.Length; k++)
                {
                    foreach ((FilamentId f, ToolId _, FlushParts _) in LayerPathPlanner.PrintFilaments(r.Regions[k].Descriptor, walls[slot].Value!.Regions[k], fills[slot].Value!.Regions[k]))
                    {
                        set.Add(f.Value);
                    }

                    foreach ((FilamentId rf, ToolId _) in LayerPathPlanner.ReservedFilaments(r.Regions[k].Descriptor, walls[slot].Value!.Regions[k]))
                    {
                        set.Add(rf.Value);
                    }
                }
            }

            if (j == 0)
            {
                foreach (Brim.InstanceBrim b in br.Instances)
                {
                    set.Add(b.Filament.Value);
                }
            }
        }
    }

    /// <summary>
    /// 区域墙可被改派（冲刷进物体）且内墙为按墙圈分组的图案时原版崩溃（实测 139：单物体内墙指分组行，出塔、不出塔都崩；
    /// 多物体整物体指分组行同样崩；只外墙分组的照常出），本库判运行期不支持（<c>MIX_UNSUPPORTED_INTERIM.grouped_flush_objects</c>）。
    /// </summary>
    private static void GroupedInnerFlushCheck(List<IReadOnlyList<FlushItem>> flushItems, FlushSettings s)
    {
        foreach (IReadOnlyList<FlushItem> items in flushItems)
        {
            foreach (FlushItem it in items)
            {
                if (it.Descriptor.Roles?.Rings?.Inner is not null && FlushOverridePlan.SkipOf(it, s).Walls)
                {
                    SupportReason reason = SupportReason.Of("dynamic", "flush_into_objects", "1", MixGuard.Code + ".grouped_flush_objects");
                    throw PipelineFailureException.Unsupported(ToolChange.ToolchangePlanStage.UnsupportedErrorCode, reason);
                }
            }
        }
    }

    /// <summary>
    /// 基体补入的耗材是混色槽而没有解析层表（SlotMixOutput.Build 返回 null：没有槽进任何层），判运行期 R1
    /// <c>SUPPORT_OPTION</c>（<c>SUPPORT_OPTION.not_for_body_runtime</c>；不得是内部错误）。
    /// </summary>
    private static PipelineFailureException NotForBodyUnsupported(int outputLayer)
    {
        string value = "layer " + (outputLayer + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
        SupportReason reason = SupportReason.Of("dynamic", "support_interface_not_for_body", value, "SUPPORT_OPTION.not_for_body_runtime");
        return PipelineFailureException.Unsupported(ToolChange.ToolchangePlanStage.UnsupportedErrorCode, reason);
    }

    /// <summary>
    /// 跟随当前的支撑单元由头 <paramref name="head"/> 打印时的小支撑周边速度（照原版：写出时按当前耗材所在头取〔Lix GCode.cpp〕）：
    /// 各路径按 <see cref="Support.SmallSupportHeads.SpeedFor"/> 改取；都不变时返回原单元。
    /// </summary>
    private static Support.SupportPathUnit AtHead(Support.SupportPathUnit u, int head, Support.SmallSupportHeads small)
    {
        bool interfaceUse = IsInterfaceRole(u.Use);
        Paths.ExtrusionPath[]? changed = null;
        for (int i = 0; i < u.Paths.Count; i++)
        {
            Paths.ExtrusionPath p = u.Paths[i];
            double? v = small.SpeedFor(p, head, interfaceUse);
            if (v != p.SmallSupportSpeedMmS)
            {
                changed ??= [.. u.Paths];
                changed[i] = p.WithSmallSupportSpeed(v);
            }
        }

        return changed is null ? u : u with { Paths = changed };
    }

    /// <summary>界面类（顶部接触与界面、底部接触）按界面角色取限定，其余按基体角色（原版 <c>support_interface_material</c> / <c>support_base_material</c>）。</summary>
    private static bool IsInterfaceRole(Support.SupportAreaUse use) => use is Support.SupportAreaUse.Interface or Support.SupportAreaUse.BottomContact;

    /// <summary>
    /// 跟随当前的支撑解析出的耗材；限定生效而不通过时，改取层内顺序中通过限定的第一个非可溶耗材，没有时取第一个通过的
    /// 〔Lix：GCode.cpp restrict_to_support_filaments〕。
    /// </summary>
    private static FilamentId Follow(FilamentId[] order, Support.SupportPathUnit u, int j, Support.SupportInterfaceRule rule, FlushSettings fs, bool slotInterface = false)
    {
        bool interfaceRole = IsInterfaceRole(u.Use);
        FilamentId f = FollowUnrestricted(order, u, j, rule, fs, slotInterface);
        if (rule.Restriction is not { } restriction || !restriction.Active(interfaceRole) || restriction.Passes(f.Value + 1, interfaceRole))
        {
            return f;
        }

        FilamentId? fallback = null;
        foreach (FilamentId c in order)
        {
            if (restriction.Passes(c.Value + 1, interfaceRole))
            {
                if (!restriction.Soluble(c.Value))
                {
                    return c;
                }

                fallback ??= c;
            }
        }

        return fallback ?? f;
    }

    private static FilamentId FollowUnrestricted(FilamentId[] order, Support.SupportPathUnit u, int j, Support.SupportInterfaceRule rule, FlushSettings fs, bool slotInterface)
    {
        if (order.Length == 0)
        {
            throw LayerPathPlanner.StructFailure("support follows the current filament on output layer " + (j + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) + " that has no filament (S-SUP-001 3.7.2)");
        }

        bool Plain(FilamentId f) => !(f.Value < fs.Soluble.Length && fs.Soluble[f.Value]) && !(f.Value < fs.IsSupport.Length && fs.IsSupport[f.Value]);

        if (u.Use is Support.SupportAreaUse.Base or Support.SupportAreaUse.Transition)
        {
            // 接触面耗材为混色槽：层内顺序里只有物理耗材，原版写出端按未解析的槽号排除（排不掉任何耗材），
            // 取第一个非可溶的；解析前除该槽外没有可接手的耗材时 SupportByLayer 已按冲刷矩阵补入。
            if (slotInterface)
            {
                foreach (FilamentId f in order)
                {
                    if (!(f.Value < fs.Soluble.Length && fs.Soluble[f.Value]))
                    {
                        return f;
                    }
                }

                return order[0];
            }

            if (rule.InterfaceFilament is FilamentId i)
            {
                foreach (FilamentId f in order)
                {
                    if (f != i && !(f.Value < fs.Soluble.Length && fs.Soluble[f.Value]))
                    {
                        return f;
                    }
                }

                // 没有可接手的耗材时 SupportByLayer 已补入；仍没有（U_all 中无别的非可溶耗材）时同原版取界面耗材〔Lix GCode.cpp〕。
                return i;
            }
        }

        foreach (FilamentId f in order)
        {
            if (Plain(f))
            {
                return f;
            }
        }

        return order[0];
    }

    /// <summary>改派表的输入：各输出层非"不输出"单元的区域项及其三部分（墙、稀疏填充、其余填充）是否有路径。</summary>
    /// <summary>
    /// 各输出层按墙圈分组图案的收集次序（与 P7 <see cref="LayerPathPlanner.Plan"/> 的 <c>PreserveOrder</c> 同一函数、同一输入）；全无时为 null（D-RFP-001 第 5.2 节）。
    /// </summary>
    private static IReadOnlyList<FilamentId>?[]? CollectedOrders(
        LayerPlan plan, OutputLayerPlan layers, UnitSlot<SliceUnitResult>[] regions, UnitSlot<WallUnitResult>[] walls, UnitSlot<InfillUnitResult>[] infill,
        List<IReadOnlyList<FlushItem>> flushItems, FlushSettings flushSettings)
    {
        IReadOnlyList<FilamentId>?[]? result = null;
        for (int j = 0; j < layers.Count; j++)
        {
            Dictionary<(int Group, int Region), CollectSkip> skips = FlushOverridePlan.SkipsOf(flushItems[j], flushSettings);
            var units = new List<LayerPathUnit>(layers[j].Units.Length);
            foreach (UnitRef u in layers[j].Units)
            {
                int slot = plan.Slot(u.Group, u.GroupLayer);
                SliceUnitResult r = regions[slot].Value!;
                if (r.NotOutput)
                {
                    continue;
                }

                var descriptors = new RegionDescriptor[r.Regions.Length];
                for (int k = 0; k < descriptors.Length; k++)
                {
                    descriptors[k] = r.Regions[k].Descriptor;
                }

                units.Add(new LayerPathUnit(u, descriptors, walls[slot].Value!, infill[slot].Value!));
            }

            if (LayerPathPlanner.PreservedOrderOf(units, (g, r) => skips.TryGetValue((g, r), out CollectSkip k) ? k : default) is { } order)
            {
                (result ??= new IReadOnlyList<FilamentId>?[layers.Count])[j] = order;
            }
        }

        return result;
    }

    private static List<IReadOnlyList<FlushItem>> FlushItems(
        LayerPlan plan, OutputLayerPlan layers, UnitSlot<SliceUnitResult>[] regions, UnitSlot<WallUnitResult>[] walls, UnitSlot<InfillUnitResult>[] infill)
    {
        var result = new List<IReadOnlyList<FlushItem>>(layers.Count);
        for (int j = 0; j < layers.Count; j++)
        {
            var items = new List<FlushItem>();
            // Local-Z 拆分的层整层不改派（同一打印 Z 的全部物体，原版 LayerTools 按 print_z 置 has_local_z_subdivision）。
            bool localZLayer = false;
            foreach (UnitRef u in layers[j].Units)
            {
                SliceUnitResult r = regions[plan.Slot(u.Group, u.GroupLayer)].Value!;
                localZLayer |= !r.NotOutput && r.LocalZ is not null;
            }

            foreach (UnitRef u in layers[j].Units)
            {
                int slot = plan.Slot(u.Group, u.GroupLayer);
                SliceUnitResult r = regions[slot].Value!;
                if (r.NotOutput)
                {
                    continue;
                }

                for (int k = 0; k < r.Regions.Length; k++)
                {
                    RegionDescriptor d = r.Regions[k].Descriptor;
                    RegionWalls w = walls[slot].Value!.Regions[k];
                    RegionInfill fills = infill[slot].Value!.Regions[k];
                    FlushParts present = w.HasWalls ? FlushParts.Walls : FlushParts.None;
                    foreach (FlushParts part in LayerPathPlanner.PathParts(fills))
                    {
                        present |= part;
                    }

                    var reservedWalls = new List<FilamentId>(2);
                    foreach ((FilamentId rf, ToolId _) in LayerPathPlanner.ReservedFilaments(d, w))
                    {
                        reservedWalls.Add(rf);
                    }

                    // 墙组成员：原版逐 LayerRegion 判可覆盖与改派；成员 0 为区域描述（带墙），其余成员只有填充。
                    int[] member = LayerPathPlanner.FillMembers(fills, out List<(RegionConfigRef? Config, RegionRoles? Roles)> keys);
                    if (keys.Count == 1)
                    {
                        items.Add(new FlushItem(u.Group.Value, k, d, present, LayerPathPlanner.PartFilaments(d, w, fills), reservedWalls) { LocalZLayer = localZLayer });
                        continue;
                    }

                    for (int m = 0; m < keys.Count; m++)
                    {
                        RegionInfill mf = LayerPathPlanner.MemberFills(fills, member, m);
                        RegionWalls mw = m == 0 ? w : LayerPathPlanner.EmptyWalls;
                        FlushParts mp = m == 0 && w.HasWalls ? FlushParts.Walls : FlushParts.None;
                        foreach (FlushParts part in LayerPathPlanner.PathParts(mf))
                        {
                            mp |= part;
                        }

                        if (mp == FlushParts.None && m > 0)
                        {
                            continue;
                        }

                        items.Add(new FlushItem(u.Group.Value, k, d, mp, LayerPathPlanner.PartFilaments(d, mw, mf), m == 0 ? reservedWalls : [])
                        {
                            LocalZLayer = localZLayer,
                            Member = m,
                            MemberConfig = keys[m].Config,
                            MemberRoles = keys[m].Roles?.Filaments,
                        });
                    }
                }
            }

            result.Add(items);
        }

        return result;
    }

    /// <summary>
    /// 避免跨墙空驶的本层几何〔Lix GCode/AvoidCrossingPerimeters.cpp〕：本层每个实例（有物体层或打支撑）一份；本层没有实例时为 null。
    /// lslices 取共用表；周长间距与外墙线宽为非空区域的 float 平均（原版 <c>scaled_spacing()</c> / <c>scaled_width()</c> 截断为整数后累加）；顶面 = 各区域顶面填充区；
    /// 打支撑时另取层顶低于本层层顶 − 100 nm 的最高物体层的 lslices。外部数据：有物体层的实例的孔，有支撑时计划中全部实例下层的孔，按物体去重的区域周长间距。
    /// </summary>
    private static CrossingLayer? CrossingOf(CrossingSettings cs, LayerPlan plan, UnitSlot<SliceUnitResult>[] regions, Slicing.LayerSlices lslices, List<(ObjectRef Owner, SliceUnitResult Regions, InfillUnitResult Infill)> units, SupportLayerPaths? support, long zNm)
    {
        var acc = new SortedDictionary<ObjectRef, CrossingAcc>();
        CrossingAcc Of(ObjectRef o)
        {
            if (!acc.TryGetValue(o, out CrossingAcc? a))
            {
                a = new CrossingAcc();
                acc.Add(o, a);
            }

            return a;
        }

        foreach ((ObjectRef o, SliceUnitResult r, InfillUnitResult fill) in units)
        {
            CrossingAcc a = Of(o);
            a.HasObjectLayer = true;
            for (int j = 0; j < r.Regions.Length; j++)
            {
                LayerRegion lr = r.Regions[j];
                a.Top = lr.Descriptor.Layer.TopNm;
                if (lr.Compensated.Count > 0)
                {
                    Walls.WallParameters w = cs.Widths(lr.Descriptor);
                    a.Spacings.Add(PerimeterSpacingNm(w.InnerWidthNm, w.LayerHeightNm));
                    a.Width += w.OuterWidthNm;
                }

                if (j < fill.Regions.Length)
                {
                    foreach (FillArea f in fill.Regions[j].Areas)
                    {
                        if (f.Role == Model.ExtrusionRole.TopSurface)
                        {
                            a.Tops.Add(f.Area);
                        }
                    }
                }
            }
        }

        bool anySupport = false;
        if (support is not null)
        {
            foreach ((FilamentId _, ObjectRef o, ToolId _) in support.Keys())
            {
                Of(o).HasSupport = true;
                anySupport = true;
            }
        }

        if (acc.Count == 0)
        {
            return null;
        }

        var byOwner = new SortedDictionary<ObjectRef, CrossingGeometry>();
        foreach ((ObjectRef inst, CrossingAcc a) in acc)
        {
            float spacing = 0f, width = a.Width;
            foreach (long v in a.Spacings)
            {
                spacing += v;
            }

            RegionDescriptor? any = AnyDescriptor(plan, regions, inst);
            float defaultSpacing = any is null ? 0f : cs.NozzleNm(any);
            if (a.Spacings.Count > 0)
            {
                spacing /= a.Spacings.Count;
                width /= a.Spacings.Count;
            }
            else
            {
                spacing = width = defaultSpacing;
            }

            a.Lslices = a.HasObjectLayer ? lslices.At(inst, a.Top) ?? Geo.PolygonSet.Empty : Geo.PolygonSet.Empty; // 原版 lslices 共用表（多区域 union_safety_offset_ex）
            Geo.PolygonSet top = a.Tops.Count == 0 ? Geo.PolygonSet.Empty : Support.ClassicGeo.UnionEx([.. a.Tops]);
            Geo.PolygonSet? below = a.HasSupport ? lslices.Below(inst, zNm) : null;
            byOwner.Add(inst, new CrossingGeometry(inst, a.HasObjectLayer, a.Lslices, top, spacing, width, defaultSpacing, a.HasSupport, below));
        }

        // 外部数据：本层有物体层的实例取本层孔；本层有支撑时计划中每个实例另取下层孔（含已打完的矮物体）。
        var instances = new SortedSet<ObjectRef>(acc.Keys);
        if (anySupport)
        {
            for (int g = 0; g < plan.GroupCount; g++)
            {
                Model.RegionGroupKey key = plan.GroupKey(new RegionGroupId(g));
                instances.Add(new ObjectRef(key.ObjectIndex, key.Instance));
            }
        }

        var holes = new List<(Geo.Point2[][] Layer, Geo.Point2[][]? Below)>(instances.Count);
        var spacings = new List<long>();
        ObjectIndex? lastObject = null;
        foreach (ObjectRef inst in instances)
        {
            Geo.Point2[][] layerHoles = acc.TryGetValue(inst, out CrossingAcc? a) && a.HasObjectLayer ? CrossingExternal.HolesOf(a.Lslices) : [];
            Geo.Point2[][]? belowHoles = anySupport ? CrossingExternal.HolesOf(lslices.Below(inst, zNm)) : null;
            holes.Add((layerHoles, belowHoles));
            if (a is { HasObjectLayer: true } && lastObject != inst.ObjectIndex)
            {
                spacings.AddRange(a.Spacings); // 按物体计一次（原版对物体的层取区域，不按实例重复）
                lastObject = inst.ObjectIndex;
            }
        }

        return new CrossingLayer(byOwner, new CrossingExternal([.. holes], [.. spacings]));
    }

    private sealed class CrossingAcc
    {
        public bool HasObjectLayer;
        public bool HasSupport;
        public float Width;
        public long Top;
        public Geo.PolygonSet Lslices = Geo.PolygonSet.Empty;
        public readonly List<Geo.PolygonSet> Tops = [];
        public readonly List<long> Spacings = [];
    }

    /// <summary>原版 <c>Flow::scaled_spacing()</c>：s = w − h·(1 − π/4)（float），按 nm 截断为整数。</summary>
    private static long PerimeterSpacingNm(long widthNm, long heightNm)
    {
        float w = (float)(widthNm / 1e6), h = (float)(heightNm / 1e6);
        float s = (float)(w - (h * (1.0 - (0.25 * Math.PI))));
        return (long)(s / 1e-6);
    }

    /// <summary>实例的任意一个区域描述（取各组第一个有结果的槽位）；没有时为 null。</summary>
    private static RegionDescriptor? AnyDescriptor(LayerPlan plan, UnitSlot<SliceUnitResult>[] regions, ObjectRef inst)
    {
        for (int g = 0; g < plan.GroupCount; g++)
        {
            var id = new RegionGroupId(g);
            Model.RegionGroupKey key = plan.GroupKey(id);
            if (key.ObjectIndex != inst.ObjectIndex || key.Instance != inst.Instance)
            {
                continue;
            }

            for (int i = 0; i < plan.LayerSet(id).Count; i++)
            {
                if (regions[plan.Slot(id, i)].Value is { Regions.Length: > 0 } r)
                {
                    return r.Regions[0].Descriptor;
                }
            }
        }

        return null;
    }

    /// <summary>同实例下一层的轮廓 U⁻_{k−1}（各组下一层全部区域的未补偿区域之并，与 P5 的 U⁻ 同一口径）。组首层为 null。</summary>
    /// <summary>
    /// 逐组估计各层的卷边线〔Lix PrintObject.cpp estimate_curled_extrusions、Support/SupportSpotsGenerator.cpp〕：原版一层含物体全部区域，此处为同实例各组与本组层顶相同的槽位的全部区域；
    /// 外墙取墙序号 1 的墙环与墙线，线宽取所在区域外墙环的线宽。每组按自己的层集合逐层估计（各头层高独立时组间层集合不同），同实例层集合相同的组共用一次估计；
    /// 各估计之间并行，估计内逐层（依赖上一层的结果）。返回按组、组内层号的集合；没有层的组为 null，没有卷边线的层为空集合。
    /// </summary>
    private static Walls.CurledLineSet[]?[] CurledByGroup(LayerPlan plan, UnitSlot<SliceUnitResult>[] regions, UnitSlot<WallUnitResult>[] walls, Slicing.LayerSlices lslices, int parallelism,
        System.Threading.CancellationToken ct)
    {
        var result = new Walls.CurledLineSet[]?[plan.GroupCount];
        var shareOf = new int[plan.GroupCount];
        var owners = new List<int>();
        for (int r = 0; r < plan.GroupCount; r++)
        {
            shareOf[r] = -1;
            if (plan.LayerSet(new Model.RegionGroupId(r)).Count == 0)
            {
                continue;
            }

            int same = owners.FindIndex(o => SameLayers(plan, o, r));
            shareOf[r] = same >= 0 ? owners[same] : r;
            if (shareOf[r] == r)
            {
                owners.Add(r);
            }
        }

        var options = new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, parallelism), CancellationToken = ct };
        System.Threading.Tasks.Parallel.For(0, owners.Count, options, oi =>
        {
            var g = new Model.RegionGroupId(owners[oi]);
            int count = plan.LayerSet(g).Count;
            var slotsOf = new int[count][];
            for (int i = 0; i < count; i++)
            {
                slotsOf[i] = plan.WindowSlots(g, i, 0);
            }

            Walls.CurledLine[][] lines = Walls.CurledExtrusions.Estimate(count, i => CurledInput(plan, regions, walls, lslices, g, slotsOf, i, ct), ct);
            var sets = new Walls.CurledLineSet[count];
            for (int i = 0; i < count; i++)
            {
                sets[i] = new Walls.CurledLineSet(lines[i]);
            }

            result[g.Value] = sets;
        });
        for (int r = 0; r < plan.GroupCount; r++)
        {
            if (shareOf[r] >= 0 && shareOf[r] != r)
            {
                result[r] = result[shareOf[r]];
            }
        }

        return result;
    }

    /// <summary>两组属于同一实例且层集合（各层层底、层顶）相同。</summary>
    private static bool SameLayers(LayerPlan plan, int a, int b)
    {
        Model.RegionGroupKey ka = plan.GroupKey(new Model.RegionGroupId(a)), kb = plan.GroupKey(new Model.RegionGroupId(b));
        LayerSet sa = plan.LayerSet(new Model.RegionGroupId(a)), sb = plan.LayerSet(new Model.RegionGroupId(b));
        if (ka.ObjectIndex != kb.ObjectIndex || ka.Instance != kb.Instance || sa.Count != sb.Count)
        {
            return false;
        }

        for (int i = 0; i < sa.Count; i++)
        {
            if (sa[i].TopNm != sb[i].TopNm || sa[i].BottomNm != sb[i].BottomNm)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>一层的卷边估计输入：各槽位各区域的外墙（按原版 collect_points 的点列）、本组层厚、下一层轮廓（各组下一层窗口）的距离树。</summary>
    private static Walls.CurledExtrusions.LayerInput CurledInput(LayerPlan plan, UnitSlot<SliceUnitResult>[] regions, UnitSlot<WallUnitResult>[] walls, Slicing.LayerSlices lslices, Model.RegionGroupId g,
        int[][] slotsOf, int i, System.Threading.CancellationToken ct)
    {
        var extrusions = new List<Walls.CurledExtrusions.Extrusion>();
        long thickness = plan.LayerSet(g)[i].ThicknessNm; // 本组的层厚（各头层高独立时同层顶的别组层厚可不同）
        foreach (int s in slotsOf[i])
        {
            if (regions[s].Value is not { NotOutput: false } || walls[s].Value is not { } w)
            {
                continue;
            }

            foreach (RegionWalls rw in w.Regions)
            {
                long regionWidth = 0;
                foreach (WallLoop loop in rw.Loops)
                {
                    if (loop.WallIndex != 1)
                    {
                        continue;
                    }

                    regionWidth = regionWidth == 0 ? loop.WidthNm : regionWidth;
                    if (Walls.CurledExtrusions.LoopPoints(loop.Ring, loop.OverhangSegments, loop.SegmentWidths) is { } pts)
                    {
                        extrusions.Add(new(pts, (float)(loop.WidthNm * 1e-6)));
                    }
                }

                foreach (WallLine line in rw.Lines)
                {
                    if (line.WallIndex == 1 && Walls.CurledExtrusions.LinePoints(line.Points, line.OverhangSegments, line.SegmentWidths) is { } pts)
                    {
                        long width = regionWidth != 0 ? regionWidth : line.SegmentWidths[0];
                        extrusions.Add(new(pts, (float)(width * 1e-6)));
                    }
                }
            }
        }

        Walls.EdgeTree? lower = null;
        if (i > 0)
        {
            // 下一层的 lslices〔Lix Support/SupportSpotsGenerator.cpp l->lower_layer->lslices〕；与 LowerOutlineOf 同一取层
            RegionGroupKey k = plan.GroupKey(g);
            lower = new Walls.EdgeTree(LowerOutlineOf(plan, lslices, new ObjectRef(k.ObjectIndex, k.Instance), plan.WindowSlots(g, i, -1))!);
        }

        return new Walls.CurledExtrusions.LayerInput(extrusions, (float)(thickness * 1e-6), lower);
    }

    private static ObjectRef OwnerOf(LayerPlan plan, UnitRef u)
    {
        RegionGroupKey k = plan.GroupKey(u.Group);
        return new ObjectRef(k.ObjectIndex, k.Instance);
    }

    /// <summary>
    /// 本单元各区域段底（<paramref name="of"/>：只合墙段底或分割墙粗段底）之下一层的 lslices，按段底存〔Lix `Layer.cpp`，按 LayerRegion〕；
    /// 没有段顶区域时为 null。
    /// </summary>
    private static Dictionary<long, Geo.PolygonSet>? LowerOutlinesBelow(LayerPlan plan, Slicing.LayerSlices lslices, UnitRef u, SliceUnitResult unit, Func<RegionDescriptor, long?> of)
    {
        Dictionary<long, Geo.PolygonSet>? map = null;
        foreach (LayerRegion r in unit.Regions)
        {
            if (of(r.Descriptor) is long bottom && !(map?.ContainsKey(bottom) ?? false))
            {
                map ??= [];
                map[bottom] = LowerOutlineOf(plan, lslices, OwnerOf(plan, u), plan.SlotsBelow(u.Group, bottom))!;
            }
        }

        return map;
    }

    private static Geo.PolygonSet? LowerOutlineOf(LayerPlan plan, Slicing.LayerSlices lslices, UnitRef u, int[]? lower) =>
        LowerOutlineOf(plan, lslices, OwnerOf(plan, u), lower);

    /// <summary>
    /// 下一层的 lslices（共用表）：<paramref name="lower"/> 为各组所取的下一层槽位，取其中最高层顶处同实例的 lslices；悬垂降速的上一层边界取它
    /// 〔Lix GCode/ExtrusionProcessor.hpp prepare_for_new_layer：layer->lslices〕。<paramref name="lower"/> 为 null 时 null，没有槽位时为空。
    /// </summary>
    private static Geo.PolygonSet? LowerOutlineOf(LayerPlan plan, Slicing.LayerSlices lslices, ObjectRef owner, int[]? lower)
    {
        if (lower is null)
        {
            return null;
        }

        long top = long.MinValue;
        foreach (int s in lower)
        {
            top = Math.Max(top, plan.LayerOfSlot(s).TopNm);
        }

        return top == long.MinValue ? Geo.PolygonSet.Empty : lslices.At(owner, top) ?? Geo.PolygonSet.Empty;
    }
}
