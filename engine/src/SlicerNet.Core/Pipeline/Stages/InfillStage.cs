using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Core.Config;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Infill;
using SlicerNet.Core.Infill.Lightning;
using UnitRef = SlicerNet.Core.Paths.UnitRef;
using SlicerNet.Core.Slicing;
using SlicerNet.Core.Walls;

namespace SlicerNet.Core.Pipeline.Stages;

/// <summary>
/// P6 填充的阶段体：按单元并行。每个单元读本单元的 P4 / P5 槽位、P0 对象表，以及按 Z 求出的跨层窗口（<see cref="LayerPlan.WindowSlots"/>），
/// 调用 <see cref="SlicerNet.Core.Infill.InfillUnit.Run"/>。配置只经 <see cref="InfillConfig"/> 的声明构造的视图读取。
/// </summary>
public sealed class InfillStage : StageBody
{
    private readonly Func<RegionConfigRef, ConfigView> _views;

    /// <param name="views">按区域配置句柄给出以 <see cref="InfillConfig.Declaration"/> 构造的视图。</param>
    public InfillStage(Func<RegionConfigRef, ConfigView> views)
        : base(StageIds.Infill)
    {
        ArgumentNullException.ThrowIfNull(views);
        _views = views;
    }

    /// <summary>按单元从 <see cref="GeoWorkspacePool"/> 借区域运算工作区。只供测试关闭：关闭时每次区域运算自建工作区（池化前的行为），用于核对池化前后输出逐字节相同。</summary>
    internal bool PoolWorkspaces { get; init; } = true;

    /// <summary>只供测试关闭 P6 的暂行动态兜底项（<see cref="M4StageBodies.WithoutInterimDynamicFallbacks"/>）；生产为 true。</summary>
    internal bool JudgeDynamicFallbacks { get; init; } = true;

    /// <summary>测试：同参数、不池化的副本。</summary>
    internal InfillStage WithoutPool() => new(_views) { PoolWorkspaces = false, JudgeDynamicFallbacks = JudgeDynamicFallbacks };

    public override void Execute(PipelineRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        LayerPlan plan = run.Plan ?? throw new InvalidOperationException("layer plan not available");
        ObjectTable objects = run.Objects ?? throw new InvalidOperationException("object table not available");
        UnitSlot<SliceUnitResult>[] regions = run.Upstream<UnitSlot<SliceUnitResult>[]>(StageIds.Regions);
        UnitSlot<WallUnitResult>[] walls = run.Upstream<UnitSlot<WallUnitResult>[]>(StageIds.Walls);
        var pool = new GeoWorkspacePool();
        int count = plan.UnitCount;
        CancellationToken token = run.Options.Cancellation;
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = run.Options.MaxDegreeOfParallelism, CancellationToken = token };
        var adaptive = new System.Collections.Concurrent.ConcurrentDictionary<(int Obj, int Inst), AdaptiveSource>();
        var lightning = new System.Collections.Concurrent.ConcurrentDictionary<(int Obj, int Inst), LightningSource>();
        var angles = new System.Collections.Concurrent.ConcurrentDictionary<(int Obj, int Inst, int Group), FillAngleSource>();

        // 逐单元的竖直壳用面：填充区、投影顶底面。失败的单元按空面计，(C) 段照旧在该单元失败。
        var inputs = new InfillUnitInput?[count];
        var shellSlots = new ShellSlot?[count];
        Dictionary<int, WallBand[]> multiRegion = MultiRegionObjects(regions);

        FineShellIndex? fine = run.TryUpstream(StageIds.Slice, out Slicing.SliceStageOutput? slicedPlan) ? FineShellIndex.Build(plan, slicedPlan.Plan.Settings.RegionRuns) : null;
        Slicing.LayerSlices lslices = Slicing.LayerSlices.For(regions, slicedPlan?.Plan); // 原版 lslices 共用表
        IReadOnlyDictionary<(int Obj, int Inst), long[]>? fineTops = slicedPlan?.Plan.FineTopsByInstance;
        IReadOnlyDictionary<int, long>? zaaOffsets = slicedPlan?.Plan.Settings.ZaaSliceOffsets;
        // 分离填充 / each_model 的连通体：只在有区域开 separated_infills 或 each_model 时按实例惰性求；快路径判据取自场景（没有场景时按可能多于一块计）。
        var bodies = new SlicerNet.Core.Infill.SeparatedBodies(
            lslices, run.TryUpstream(StageIds.Load, out PreparedScene? loadedScene) ? loadedScene.MultiBodyObject : null, token);
        long[]? progressWeights = SliceProgress.Sink.Value is null ? null : new long[count];
        long progressTotal = 0;
        for (int slot = 0; progressWeights is not null && slot < count; slot++)
        {
            progressTotal += progressWeights[slot] = SliceProgress.UnitWeight(regions[slot].Value);
        }

        SliceProgress.Band? regionsBand = progressWeights is null ? null
            : SliceProgress.Begin(SliceProgress.InfillRegionsFrom, SliceProgress.InfillRegionsTo - 1, SliceProgress.GeneratingInfillRegions, 2 * progressTotal);
        Parallel.For(0, count, parallel, slot =>
        {
            GeoWorkspace? ws = PoolWorkspaces ? pool.Rent() : null;
            try
            {
                inputs[slot] = BuildInput(plan, objects, regions, walls, slot, adaptive, lightning, fine, lslices, bodies, new InfillGeometry(ws, token), fineTops, angles, zaaOffsets);
                shellSlots[slot] = ShellSlotOf(new InfillGeometry(ws, token), plan, regions, inputs[slot], slot, fine, lslices);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                inputs[slot] = null;
                shellSlots[slot] = null;
            }
            finally
            {
                if (ws is not null)
                {
                    pool.Return(ws);
                }

                regionsBand?.Advance(progressWeights![slot]);
            }
        });

        var shellLayers = new System.Collections.Concurrent.ConcurrentDictionary<string, VerticalShellLayer>(StringComparer.Ordinal);
        InfillUnitInput? FullInput(int slot, GeoWorkspace? ws, CancellationToken ct)
        {
            InfillUnitInput? input = inputs[slot] ?? BuildInput(plan, objects, regions, walls, slot, adaptive, lightning, fine, lslices, bodies, new InfillGeometry(ws, ct), fineTops, angles, zaaOffsets);
            if (input is null)
            {
                return null;
            }

            UnitRef su = plan.UnitOfSlot(slot);
            if (fine?.Of(su.Group) is not { } entry)
            {
                return input.WithShells(ShellWindow(new InfillGeometry(ws, ct), plan, input, slot, shellSlots, multiRegion, shellLayers, lslices));
            }

            var g = new InfillGeometry(ws, ct);
            int fk = entry.FineOfLayer[su.GroupLayer];
            VerticalShellWindow main = FineShellWindow(g, plan, regions, input, fk, su.Group, null, shellSlots, multiRegion, entry, fine, shellLayers);

            // 合墙的成员各是一个打印区域：倍数与计入的细层可能不同于承载墙组的区域，各按自己的区域组建窗口，挂在成员参数上（InfillParameters.MemberShells）。
            List<IReadOnlyList<InfillParameters>>? partParameters = null;
            for (int r = 0; r < input.Own.Regions.Length && r < input.FillPartParameters.Count; r++)
            {
                LayerRegion region = input.Own.Regions[r];
                if (region.FillParts.Count != input.FillPartParameters[r].Count)
                {
                    continue;
                }

                for (int j = 0; j < region.FillParts.Count; j++)
                {
                    FineShellIndex.Entry? memberEntry = MemberEntry(fine, entry, region.FillParts[j], region.Descriptor.IdentityFilament);
                    if (memberEntry is null || memberEntry.Id == su.Group)
                    {
                        continue;
                    }

                    partParameters ??= [.. input.FillPartParameters];
                    var list = new List<InfillParameters>(partParameters[r]);
                    list[j] = list[j] with { MemberShells = FineShellWindow(g, plan, regions, input, fk, su.Group, [list[j]], shellSlots, multiRegion, memberEntry, fine, shellLayers) };
                    partParameters[r] = list;
                }
            }

            return input.WithShells(main, partParameters);
        }

        // (A) 逐单元划分与外部桥接。失败的单元留空，(C) 段照旧在该单元失败（错误与位置不变）。
        var prepared = new InfillPrepared?[count];
        var prepFailed = new bool[count];
        Parallel.For(0, count, parallel, slot =>
        {
            GeoWorkspace? ws = PoolWorkspaces ? pool.Rent() : null;
            try
            {
                InfillUnitInput? input = FullInput(slot, ws, token);
                prepared[slot] = input is null ? null : SlicerNet.Core.Infill.InfillUnit.Prepare(input, ws, token);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                prepFailed[slot] = true;
            }
            finally
            {
                if (ws is not null)
                {
                    pool.Return(ws);
                }

                regionsBand?.Advance(progressWeights![slot]);
            }
        });

        var bridgeFailures = new System.Collections.Concurrent.ConcurrentDictionary<int, System.Runtime.ExceptionServices.ExceptionDispatchInfo>();
        PreparedScene? scene = run.TryUpstream(StageIds.Load, out PreparedScene? loaded) ? loaded : null;
        Dictionary<(int Slot, int Region), BridgeWriteback> writebacks = BridgePass(plan, objects, prepared, prepFailed, pool, parallel, bridgeFailures, adaptive, lightning, scene,
            run.TryUpstream(StageIds.Slice, out Slicing.SliceStageOutput? sliced) ? sliced.Plan.FineTopsByInstance : null);

        if (regionsBand is not null)
        {
            SliceProgress.Report(SliceProgress.InfillRegionsTo - 1, SliceProgress.GeneratingInfillRegions);
        }

        // (B′) 逐实例的多层合并稀疏填充：在内部桥写回之后，与原版 bridge_over_infill 之后 combine_infill 同序。没有区域开合并时为空。
        Dictionary<(int Slot, int Region, int Part), CombineWriteback> combines = CombinePass(plan, prepared, prepFailed, writebacks, pool, parallel, bridgeFailures);

        run.AnnouncePhase(NativeStatus.InfillToolpathPhase);
        run.RunUnits(ctx =>
        {
            int slot = ctx.Index;
            if (bridgeFailures.TryGetValue(slot, out System.Runtime.ExceptionServices.ExceptionDispatchInfo? failure))
            {
                failure.Throw();
            }

            InfillPrepared? prep = prepared[slot];
            GeoWorkspace? ws = PoolWorkspaces ? pool.Rent() : null;
            try
            {
                if (prep is null)
                {
                    InfillUnitInput? input = FullInput(slot, ws, ctx.Cancellation);
                    if (input is null)
                    {
                        return new InfillUnitResult([]);
                    }

                    prep = SlicerNet.Core.Infill.InfillUnit.Prepare(input, ws, ctx.Cancellation); // (A) 段失败的单元在此照旧抛出
                    if (prep is null)
                    {
                        return new InfillUnitResult([]);
                    }
                }

                InfillUnitResult result = SlicerNet.Core.Infill.InfillUnit.Finish(
                    prep, r => writebacks.TryGetValue((slot, r), out BridgeWriteback? wb) ? wb : null, ws, JudgeDynamicFallbacks, ctx.Cancellation,
                    combines.Count == 0 ? null : (r, j) => combines.TryGetValue((slot, r, j), out CombineWriteback? cw) ? cw : null,
                    SolidUnderTop(plan, prepared, slot, prep));

                // 先判后报：动态兜底项只写旁路记录，本单元照常产出；P6r 报告。
                foreach (PipelineFailureException f in result.Fallbacks)
                {
                    ctx.RecordR1(f.Reasons[0]);
                }

                if (shellSlots[slot] is { Internal.Count: > 0 } shell && shell.Internal.Count == result.Regions.Length)
                {
                    result.InternalAreas = shell.Internal;
                }

                // 逐区域稀疏填充密度：作业报告的影子统计用〔Core HiddenPrime.cpp sparse_infill_density〕。
                var densities = new double[result.Regions.Length];
                for (int r = 0; r < densities.Length && r < prep.Input.Parameters.Count; r++)
                {
                    densities[r] = prep.Input.Parameters[r].DensityPercent;
                }

                result.SparseDensities = densities;
                return result;
            }
            finally
            {
                if (ws is not null)
                {
                    pool.Return(ws);
                }
            }
        }, progressWeight: progressWeights is null ? null : slot => progressWeights[slot]);
    }

    /// <summary>
    /// 顶面填充线重排的"上一层同区域有顶面"〔Snapmaker Orca v2.4.2-alpha Fill/Fill.cpp：上一层同一打印区域的 fill_surfaces 有任一 stTop，整层粗判〕：
    /// 上一层取本区域组的下一层单元，同区域按区域配置号与耗材认，顶面取第一段（A）的区域划分（外部面处理之后）。本单元没有区域开重排时为 null（不求）。
    /// </summary>
    private static Func<int, bool>? SolidUnderTop(LayerPlan plan, InfillPrepared?[] prepared, int slot, InfillPrepared prep)
    {
        bool any = false;
        foreach (SlicerNet.Core.Infill.InfillParameters q in prep.Input.Parameters)
        {
            any |= q.TopInfillReorder;
        }

        foreach (IReadOnlyList<SlicerNet.Core.Infill.InfillParameters> parts in prep.Input.FillPartParameters)
        {
            foreach (SlicerNet.Core.Infill.InfillParameters q in parts)
            {
                any |= q.TopInfillReorder;
            }
        }

        if (!any)
        {
            return null;
        }

        UnitRef u = plan.UnitOfSlot(slot);
        if (u.GroupLayer + 1 >= plan.LayerSet(u.Group).Count || prepared[plan.Slot(u.Group, u.GroupLayer + 1)] is not { } above)
        {
            return static _ => false;
        }

        ReadOnlySpan<LayerRegion> mine = prep.Input.Own.Regions;
        var result = new bool[mine.Length];
        ReadOnlySpan<LayerRegion> upper = above.Input.Own.Regions;
        for (int r = 0; r < mine.Length; r++)
        {
            for (int ra = 0; ra < upper.Length && ra < above.RegionRoles.Length; ra++)
            {
                if (upper[ra].Descriptor.Config == mine[r].Descriptor.Config && upper[ra].Descriptor.Filament == mine[r].Descriptor.Filament
                    && above.RegionRoles[ra].Top.Count > 0)
                {
                    result[r] = true;
                    break;
                }
            }
        }

        return r => r >= 0 && r < result.Length && result[r];
    }

    /// <summary>单元输入（参数、窗口、岛）；本单元没有区域时为 null。</summary>
    private InfillUnitInput? BuildInput(
        LayerPlan plan, ObjectTable objects, UnitSlot<SliceUnitResult>[] regions, UnitSlot<WallUnitResult>[] walls, int slot,
        System.Collections.Concurrent.ConcurrentDictionary<(int Obj, int Inst), AdaptiveSource> adaptive,
        System.Collections.Concurrent.ConcurrentDictionary<(int Obj, int Inst), LightningSource> lightning, FineShellIndex? fine, Slicing.LayerSlices lslices,
        SlicerNet.Core.Infill.SeparatedBodies bodies, InfillGeometry geo, IReadOnlyDictionary<(int Obj, int Inst), long[]>? fineTops,
        System.Collections.Concurrent.ConcurrentDictionary<(int Obj, int Inst, int Group), FillAngleSource> angles, IReadOnlyDictionary<int, long>? zaaOffsets)
    {
        UnitRef u = plan.UnitOfSlot(slot);
        Model.RegionGroupKey groupKey = plan.GroupKey(u.Group);
        (int, int) instance = (groupKey.ObjectIndex.Value, groupKey.Instance.Value);
        InfillParameters WithOctree(InfillParameters q) => q.Sparse switch
        {
            Model.InfillPattern.AdaptiveCubic or Model.InfillPattern.SupportCubic => q with { Adaptive = adaptive.GetOrAdd(instance, static _ => new AdaptiveSource()) },
            // 原版只在有闪电区域且其密度 > 0 时建树〔Lix PrintObject.cpp〕；密度 0 的区域不出稀疏，不挂树。
            Model.InfillPattern.Lightning when q.DensityPercent > 0 => q with { Lightning = lightning.GetOrAdd(instance, static _ => new LightningSource()) },
            _ => q,
        };
        SliceUnitResult own = regions[slot].Value ?? throw new InvalidOperationException("P4 slot without a value");
        WallUnitResult ownWalls = walls[slot].Value ?? throw new InvalidOperationException("P5 slot without a value");
        if (own.Regions.Length == 0)
        {
            return null;
        }

        LayerSet set = plan.LayerSet(u.Group);

        // 多头独立层高：原版的层号是物体细网格的层号，粗层的面 thickness_layers = 所跨细层数，内部面按 layer_id / thickness_layers 交替、外表面按 layer_id
        // 〔Lix PrintObject.cpp combine_surface_runs；Fill/FillBase.cpp〕。
        int? objectLayer = null;
        int objectSpan = 1;
        if (fineTops is not null && fineTops.TryGetValue(instance, out long[]? tops))
        {
            LayerSpec ls = set[u.GroupLayer];
            int f = Array.BinarySearch(tops, ls.TopNm);
            if (f >= 0)
            {
                int b = Array.BinarySearch(tops, ls.BottomNm);
                objectLayer = f;
                objectSpan = Math.Max(1, f - (b >= 0 ? b : ~b - 1));
            }
        }

        InfillParameters WithObjectLayer(InfillParameters q) => objectLayer is int ol ? q with { ObjectLayer = ol, ObjectLayerSpan = objectSpan } : q;

        // 逐层角度模板的层表：非多头独立层高为本区域组的层集合、层号为组内层号；多头为物体细网格、层号为细网格层号（原版 Lix 多头的 layer.id()）。
        // 物体高度取第一个实例的全高（原版 PrintObject::height()，含沉入床面的部分），壳层数取工艺层（表项 0，原版 default_region_config）。
        long[]? fineGrid = objectLayer is not null && fineTops is not null && fineTops.TryGetValue(instance, out long[]? ft) ? ft : null;
        FillAngleSource angleSource = angles.GetOrAdd((instance.Item1, instance.Item2, fineGrid is null ? u.Group.Value : -1), _ =>
        {
            ConfigView process = _views(new RegionConfigRef(0));
            ConfigView region = _views(own.Regions[0].Descriptor.Config);
            long height = objects[groupKey.ObjectIndex].Instances[0].FullHeightNm;
            double layerHeight = region.GetLengthNm("layer_height") is { IsOk: true } lh ? lh.Value / 1e6 : 0;
            int bottom = process.GetInt("bottom_shell_layers") is { IsOk: true } b ? b.Value : 0;
            int top = process.GetInt("top_shell_layers") is { IsOk: true } t ? t.Value : 0;
            return new FillAngleSource(fineGrid is null
                ? FillAngleSource.FromLayerSet(set, height, layerHeight, bottom, top)
                : FillAngleSource.FromFineTops(fineGrid, set[0].BottomNm, height, layerHeight, bottom, top,
                    zaaOffsets is not null && zaaOffsets.TryGetValue(groupKey.ObjectIndex.Value, out long zo) ? zo : null));
        });
        ObjectInstanceInfo instanceInfo = objects[groupKey.ObjectIndex].Instances[groupKey.Instance.Value];
        var angleContext = new FillAngleContext(angleSource, objectLayer ?? u.GroupLayer, instanceInfo.ModelRotationRad, instanceInfo.ModelRotationRadF);

        // 分离填充与 each_model〔Lix PrintObject.cpp、Fill/Fill.cpp〕：开了 separated_infills 或 center_of_surface_pattern = each_model 的区域挂上本层的连通体原点
        // （同单元各区域与成员共用一份）；物体只有一块（快路径）或本层不在表中时不挂，原点照旧取 P_I。
        SlicerNet.Core.Infill.SeparatedOrigin? separated = null;
        bool separatedDone = false;
        InfillParameters WithSeparated(InfillParameters q)
        {
            if (!q.SeparatedInfills && q.SurfaceCenter != SlicerNet.Core.Infill.CenterOfSurfacePattern.EachModel)
            {
                return q;
            }

            if (!separatedDone)
            {
                separatedDone = true;
                var inst = new Model.ObjectRef(groupKey.ObjectIndex, groupKey.Instance);
                if (bodies.At(inst, set[u.GroupLayer].TopNm) is { } layer)
                {
                    separated = new SlicerNet.Core.Infill.SeparatedOrigin(layer, SlicerNet.Core.Infill.InfillUnit.Anchor(objects, own.Regions[0].Descriptor));
                }
            }

            return separated is null ? q : q with { Separated = separated };
        }

        var parameters = new List<InfillParameters>(own.Regions.Length);
        foreach (LayerRegion r in own.Regions)
        {
            parameters.Add(WithObjectLayer(WithSeparated(WithOctree(InfillConfig.Read(
                _views(r.Descriptor.Config), r.Descriptor, r.Descriptor.Roles?.Tools ?? RoleTools.Uniform(r.Descriptor.Tool), set.Count, set[0].ThicknessNm, set, null, angleContext)))));
        }

        var partParameters = new List<IReadOnlyList<InfillParameters>>(own.Regions.Length);
        int maxTop = 0, maxBot = 0;
        foreach (InfillParameters q in parameters)
        {
            maxTop = Math.Max(maxTop, q.TopShells);
            maxBot = Math.Max(maxBot, q.BottomShells);
        }

        foreach (LayerRegion r in own.Regions)
        {
            var list = new List<InfillParameters>(r.FillParts.Count);
            foreach (FillPart f in r.FillParts)
            {
                InfillParameters q = InfillConfig.Read(
                    _views(f.Config), r.Descriptor, f.Roles?.Tools ?? RoleTools.Uniform(r.Descriptor.Tool), set.Count, set[0].ThicknessNm, set, f.Roles?.Filaments.Top ?? r.Descriptor.Filament, angleContext);
                maxTop = Math.Max(maxTop, q.TopShells);
                maxBot = Math.Max(maxBot, q.BottomShells);
                list.Add(WithObjectLayer(WithSeparated(WithOctree(q))));
            }

            partParameters.Add(list);
        }

        // 沉孔桥牺牲层越出截面的部分要按上一层判顶面：顶层数为 0 时窗口也须含 k + 1。
        foreach (RegionWalls rw in ownWalls.Regions)
        {
            foreach (IslandWalls isl in rw.Islands)
            {
                if (isl.CounterboreFill.Count > 0)
                {
                    maxTop = Math.Max(maxTop, 1);
                }
            }
        }

        // 竖直壳删小块要读 U_{k−1} ∩ U_{k+1}：顶层数为 0 时窗口也须含 k + 1。
        maxTop = Math.Max(maxTop, 1);

        int k = u.GroupLayer;
        (int first, int last) = InfillWindow.Range(k, maxTop, maxBot, set.Count);
        var layers = new List<IReadOnlyList<LayerRegion>>(Math.Max(0, last - first + 1));
        var windowLslices = new List<PolygonSet?>(Math.Max(0, last - first + 1));
        var owner = new Model.ObjectRef(groupKey.ObjectIndex, groupKey.Instance);
        for (int j = first; j <= last; j++)
        {
            windowLslices.Add(lslices.At(owner, set[j].TopNm));
            var list = new List<LayerRegion>();
            foreach (int s in plan.WindowSlots(u.Group, k, j - k))
            {
                SliceUnitResult other = regions[s].Value ?? throw new InvalidOperationException("P4 window slot without a value");
                foreach (LayerRegion r in other.Regions)
                {
                    list.Add(r);
                }
            }

            layers.Add(list);
        }

        InfillUnitInput input = InfillUnitInput.FromWalls(own, ownWalls, new InfillWindow(set.Count, first, layers) { Fine = fine?.Neighbours(plan, u.Group, k, geo), Lslices = windowLslices }, objects, parameters);
        return new InfillUnitInput(input.Own, input.Islands, input.Window, input.Objects, input.Parameters) { OuterWallWidths = input.OuterWallWidths, FillPartParameters = partParameters, CounterboreFill = input.CounterboreFill, TopFill = input.TopFill, TopFillCut = input.TopFillCut, Reclaimed = input.Reclaimed, ArachneFill = input.ArachneFill, WallGapFill = input.WallGapFill, IslandLoops = input.IslandLoops };
    }

    /// <summary>一个单元的竖直壳用面：填充区之并、投影顶底面、本层截面之并 U 与各区域参数。</summary>
    private sealed record ShellSlot(PolygonSet Fill, PolygonSet Top, PolygonSet Bottom, PolygonSet U, IReadOnlyList<InfillParameters> Parameters, PolygonSet Expanded, PolygonSet TopRaw, PolygonSet BottomRaw, bool Horizontal)
    {
        public Dictionary<PrintingRegionId, RegionShellFaces>? ByRegion { get; init; }

        public List<IReadOnlyList<SlicerNet.Core.Infill.InternalBlock>> Internal { get; init; } = [];
    }

    /// <summary>
    /// 有多于一个打印区域（配置句柄 × 耗材）的物体〔Lix `PrintObject.cpp` `num_printing_regions() &gt; 1`，<c>interface_shells</c> = 0〕：
    /// 竖直壳的 I_j 再并上单头假定的填充区（多区域口径）。
    /// </summary>
    /// <remarks>
    /// 值为该物体全部打印区域（各区域与墙组成员，按配置与外墙、内墙头去重）的墙数与线宽：单头假定填充区的墙带宽逐层按全部区域取最大，
    /// 本层没有截面的区域也计〔Lix `PrintObject.cpp`：<c>layer.m_regions</c> 含物体全部打印区域，空区域照样计 <c>wall_loops</c>〕。
    /// </remarks>
    private Dictionary<int, WallBand[]> MultiRegionObjects(UnitSlot<SliceUnitResult>[] regions)
    {
        var kinds = new Dictionary<int, HashSet<(RegionConfigRef, Model.FilamentId)>>();
        var seen = new HashSet<(int, RegionConfigRef, int, int)>();
        var walls = new Dictionary<int, List<WallBand>>();
        void AddBand(int obj, RegionConfigRef config, RoleTools tools)
        {
            (int, RegionConfigRef, int, int) k = (obj, config, tools.OuterWall.Value, tools.InnerWall.Value);
            if (!seen.Add(k))
            {
                return;
            }

            if (!walls.TryGetValue(obj, out List<WallBand>? bands))
            {
                bands = [];
                walls[obj] = bands;
            }

            ConfigView view = _views(config);
            ConfigRead<int> loops = view.GetInt("wall_loops");
            ConfigRead<long> outer = LineWidthResolver.RegionNm(view, LineWidthRole.ExternalPerimeter, k.Item3, false);
            ConfigRead<long> inner = LineWidthResolver.RegionNm(view, LineWidthRole.Perimeter, k.Item4, false);
            ConfigRead<long> outer0 = LineWidthResolver.RegionNm(view, LineWidthRole.ExternalPerimeter, k.Item3, true);
            ConfigRead<long> inner0 = LineWidthResolver.RegionNm(view, LineWidthRole.Perimeter, k.Item4, true);
            if (loops.IsOk && outer.IsOk && inner.IsOk && outer0.IsOk && inner0.IsOk)
            {
                bands.Add(new WallBand(loops.Value, outer.Value, inner.Value, outer0.Value, inner0.Value));
            }
        }

        foreach (UnitSlot<SliceUnitResult> slot in regions)
        {
            if (slot.Value is not { } v)
            {
                continue;
            }

            foreach (LayerRegion r in v.Regions)
            {
                int obj = r.Descriptor.ObjectIndex.Value;
                if (SlicerNet.Core.Infill.InfillConfig.ReadBool(_views(r.Descriptor.Config), SlicerNet.Core.Infill.InfillConfig.InterfaceShellsKey, false))
                {
                    continue;
                }

                if (!kinds.TryGetValue(obj, out HashSet<(RegionConfigRef, Model.FilamentId)>? set))
                {
                    set = [];
                    kinds[obj] = set;
                }

                set.Add((r.Descriptor.Config, r.Descriptor.Filament));
                AddBand(obj, r.Descriptor.Config, r.Descriptor.Roles?.Tools ?? RoleTools.Uniform(r.Descriptor.Tool));
                foreach (FillPart f in r.FillParts)
                {
                    AddBand(obj, f.Config, f.Roles?.Tools ?? RoleTools.Uniform(r.Descriptor.Tool));
                }
            }
        }

        var multi = new Dictionary<int, WallBand[]>();
        foreach ((int obj, HashSet<(RegionConfigRef, Model.FilamentId)> set) in kinds)
        {
            if (set.Count > 1)
            {
                multi[obj] = walls.TryGetValue(obj, out List<WallBand>? bands) ? [.. bands] : [];
            }
        }

        return multi;
    }

    /// <summary>本单元的竖直壳用面（没有区域时为空面）。</summary>
    private static ShellSlot ShellSlotOf(InfillGeometry geo, LayerPlan plan, UnitSlot<SliceUnitResult>[] regions, InfillUnitInput? input, int slot, FineShellIndex? fineIndex, Slicing.LayerSlices lslices)
    {
        if (input is null)
        {
            return new ShellSlot(PolygonSet.Empty, PolygonSet.Empty, PolygonSet.Empty, PolygonSet.Empty, [], PolygonSet.Empty, PolygonSet.Empty, PolygonSet.Empty, false);
        }

        UnitRef u = plan.UnitOfSlot(slot);
        int k = u.GroupLayer;
        int n = plan.LayerSet(u.Group).Count;
        PolygonSet UAt(int offset)
        {
            Model.RegionGroupKey gk = plan.GroupKey(u.Group);
            if (lslices.At(new Model.ObjectRef(gk.ObjectIndex, gk.Instance), plan.LayerSet(u.Group)[k + offset].TopNm) is { } shared)
            {
                return shared;
            }

            var sets = new List<PolygonSet>();
            foreach (int s in plan.WindowSlots(u.Group, k, offset))
            {
                foreach (LayerRegion r in (regions[s].Value ?? throw new InvalidOperationException("P4 window slot without a value")).Regions)
                {
                    sets.Add(r.XyCompensated);
                }
            }

            return geo.Union(sets);
        }

        var list = new List<(PolygonSet, InfillParameters)>(input.Own.Regions.Length);
        var xy = new List<PolygonSet>(input.Own.Regions.Length);
        var parts = new List<IReadOnlyList<(PolygonSet, InfillParameters)>>(input.Own.Regions.Length);
        var partConfigs = new List<IReadOnlyList<RegionConfigRef>>(input.Own.Regions.Length);
        for (int r = 0; r < input.Own.Regions.Length; r++)
        {
            LayerRegion region = input.Own.Regions[r];
            list.Add((region.XyCompensated, input.Parameters[r]));
            xy.Add(region.XyCompensated);

            var members = new List<(PolygonSet, InfillParameters)>();
            var memberConfigs = new List<RegionConfigRef>();
            if (region.FillParts.Count > 0 && r < input.FillPartParameters.Count && input.FillPartParameters[r].Count == region.FillParts.Count)
            {
                for (int j = 0; j < region.FillParts.Count; j++)
                {
                    members.Add((region.FillParts[j].Area, input.FillPartParameters[r][j]));
                    memberConfigs.Add(region.FillParts[j].Config);
                }
            }

            parts.Add(members);
            partConfigs.Add(memberConfigs);
        }

        var internalAreas = new List<IReadOnlyList<SlicerNet.Core.Infill.InternalBlock>>(list.Count);
        (PolygonSet top, PolygonSet bottom, PolygonSet expanded, PolygonSet topRaw, PolygonSet bottomRaw) surfaces;
        bool combined = fineIndex?.Of(u.Group) is { Combined: true };
        if (input.Window.Fine is { } fine)
        {
            // 按区域合层物体：顶 / 底面对物体细层的上 / 下层 lslices 求〔Lix `PrintObject.cpp`〕；倍数 > 1 的区域水平壳要未外扩面，承载墙组的单元另供成员切出，故都求。
            surfaces = VerticalShells.Surfaces(geo, list, fine.Upper ?? PolygonSet.Empty, fine.Upper is not null, fine.Lower ?? PolygonSet.Empty, fine.Lower is not null, parts, internalAreas, partConfigs,
                fine.Lower2 is not null && list.Exists(e => ExtraBridgeLayers.ExternalOn(e.Item2)) ? fine.Lower2 : null, forceRaw: true);
        }
        else
        {
            surfaces = VerticalShells.Surfaces(geo, list, k + 1 < n ? UAt(1) : PolygonSet.Empty, k + 1 < n, k > 0 ? UAt(-1) : PolygonSet.Empty, k > 0, parts, internalAreas, partConfigs,
                k > 1 && list.Exists(e => ExtraBridgeLayers.ExternalOn(e.Item2)) ? UAt(-2) : null);
        }

        (PolygonSet top, PolygonSet bottom, PolygonSet expanded, PolygonSet topRaw, PolygonSet bottomRaw) = surfaces;
        Dictionary<PrintingRegionId, RegionShellFaces>? byRegion = null;
        if (input.Parameters.Count > 0 && input.Parameters[0].InterfaceShells && input.Window.Fine is null)
        {
            // 界面壳：逐打印区域另求面；单元的各项之并改用逐区域的结果（内部块同）。分类按区域时（不开螺旋）上 / 下层取同区域截面。
            bool classify = input.Parameters[0].ClassifyByRegion;
            PolygonSet[] fills = SlicerNet.Core.Infill.InfillUnit.RegionFills(geo, input);
            var entries = new List<(int, PrintingRegionId, PolygonSet, PolygonSet, InfillParameters, RegionConfigRef?)>();
            for (int r = 0; r < input.Own.Regions.Length; r++)
            {
                LayerRegion region = input.Own.Regions[r];
                bool usesParts = parts[r].Count > 0;
                foreach (PrintingRegionSlice pr in PrintingRegions.Split(geo, region))
                {
                    InfillParameters q = pr.Part >= 0 && usesParts ? parts[r][pr.Part].Item2 : input.Parameters[r];
                    entries.Add((r, pr.Id, pr.Xy, pr.Part < 0 ? fills[r] : geo.Inter(fills[r], pr.Xy), q, pr.Part >= 0 ? region.FillParts[pr.Part].Config : null));
                }
            }

            internalAreas.Clear();
            bool up = k + 1 < n, low = k > 0;
            var res = VerticalShells.SurfacesByRegion(geo, entries, input.Own.Regions.Length, up ? UAt(1) : PolygonSet.Empty, up, low ? UAt(-1) : PolygonSet.Empty, low,
                classify && up ? PrintingRegions.SlicesAt(geo, input.Window.RegionsAt(k + 1)) : null, classify && low ? PrintingRegions.SlicesAt(geo, input.Window.RegionsAt(k - 1)) : null,
                k > 1 && list.Exists(e => ExtraBridgeLayers.ExternalOn(e.Item2)) ? UAt(-2) : null, internalAreas);
            byRegion = res.ByRegion;
            (top, bottom, expanded, topRaw, bottomRaw) = (res.Top, res.Bottom, res.Expanded, res.TopRaw, res.BottomRaw);
        }

        bool horizontal = combined;
        for (int r = 0; r < list.Count; r++)
        {
            horizontal |= list[r].Item2.VerticalShell != VerticalShellMode.All;
            foreach ((PolygonSet _, InfillParameters q) in parts[r])
            {
                horizontal |= q.VerticalShell != VerticalShellMode.All;
            }
        }

        return new ShellSlot(SlicerNet.Core.Infill.InfillUnit.UnitFillArea(geo, input), top, bottom, geo.Union(xy), input.Parameters, expanded, topRaw, bottomRaw, horizontal) { Internal = internalAreas, ByRegion = byRegion };
    }

    /// <summary>
    /// 按区域合层物体单元的顶 / 底壳窗口，按物体细层编号〔Lix PrintObject.cpp〕：倍数 &gt; 1 的区域（<see cref="FineShellIndex.Entry.Combined"/>）跳过竖直壳、走水平壳，邻层只取本区域，
    /// 段长为 0 的细层不出壳、不计层数，其余细层（含本区域截面为空的行）都计。其余区域按全部细层编号，每细层取同层各单元之并。
    /// </summary>
    /// <summary>墙组成员 <paramref name="part"/> 所属打印区域的区域组（按表项与六用途耗材认领，同耗材）；找不到时为 null。</summary>
    private static FineShellIndex.Entry? MemberEntry(FineShellIndex index, FineShellIndex.Entry host, FillPart part, Model.FilamentId filament)
    {
        Slicing.RoleFilaments roles = part.IdentityRoles(filament); // 区域身份按混色解析之前的耗材（WP-8），没有虚拟号时同改前
        foreach (int r in host.InstanceGroups)
        {
            if (index.Of(new Model.RegionGroupId(r)) is { } e && e.Group.Key.Filament == filament && e.Group.Config == part.Config
                && (e.Group.RoleFilaments ?? Slicing.RoleFilaments.Uniform(filament)) == roles)
            {
                return e;
            }
        }

        return null;
    }

    private static VerticalShellWindow FineShellWindow(
        InfillGeometry geo, LayerPlan plan, UnitSlot<SliceUnitResult>[] regions, InfillUnitInput input, int fk, Model.RegionGroupId selfGroup, IReadOnlyList<InfillParameters>? only,
        ShellSlot?[] slots, Dictionary<int, WallBand[]> multiRegion, FineShellIndex.Entry entry, FineShellIndex index,
        System.Collections.Concurrent.ConcurrentDictionary<string, VerticalShellLayer> cache)
    {
        Slicing.MultiHead.PlannedInstance pi = entry.Instance;
        Slicing.MultiHead.FineGrid fineGrid = pi.Fine;
        PolygonSet[] l = pi.FineSlices;

        // 窗口范围按本单元全部区域与墙组成员的层数、厚度取最大。
        int topLayers = 0, bottomLayers = 0;
        long topT = 0, bottomT = 0;
        void Take(InfillParameters q)
        {
            topLayers = Math.Max(topLayers, q.TopShellLayers);
            bottomLayers = Math.Max(bottomLayers, q.BottomShellLayers);
            topT = Math.Max(topT, q.TopShellThicknessNm);
            bottomT = Math.Max(bottomT, q.BottomShellThicknessNm);
        }

        if (only is not null)
        {
            foreach (InfillParameters q in only)
            {
                Take(q);
            }
        }
        else
        {
            foreach (InfillParameters q in input.Parameters)
            {
                Take(q);
            }

            foreach (IReadOnlyList<InfillParameters> list in input.FillPartParameters)
            {
                foreach (InfillParameters q in list)
                {
                    Take(q);
                }
            }
        }

        int[] rows = entry.Rows;

        int kw = Array.BinarySearch(rows, fk);
        if (kw < 0)
        {
            throw new InvalidOperationException("internal error: unit layer is not a counted fine layer (K-MT-29)");
        }

        const long Eps = 100; // EPSILON（原版 1e-4 mm），同 VerticalShells
        int last = kw;
        for (int i = kw + 1; i < rows.Length && (i - kw < topLayers || fineGrid.Top(rows[i]) - fineGrid.Top(fk) < topT - Eps); i++)
        {
            last = i;
        }

        int first = kw;
        for (int i = kw - 1; i >= 0 && (kw - i < bottomLayers || fineGrid.Bottom(fk) - fineGrid.Bottom(rows[i]) < bottomT - Eps); i--)
        {
            first = i;
        }

        var layers = new List<VerticalShellLayer>(last - first + 1);
        Model.RegionGroupKey key = plan.GroupKey(selfGroup);
        WallBand[]? allBands = multiRegion.GetValueOrDefault(key.ObjectIndex.Value);
        bool multi = allBands is not null;
        for (int i = first; i <= last; i++)
        {
            int f = rows[i];
            long topNm = fineGrid.Top(f), bottomNm = fineGrid.Bottom(f);
            if (entry.Combined)
            {
                // 只取本区域〔Lix：neighbor_layerm = m_layers[n]->regions()[region_id]〕；本区域在该细层没有单元时为空层（计层数）。
                // 与其他区域合墙的行：几何在承载墙组的区域组单元里，按本区域的成员面切出；本单元自身的行取整个单元（只作本层，Horizontal 不投影它）。
                int host = f == fk ? -1 : entry.Group.Hosts[f];
                Model.RegionGroupId holder = f == fk ? selfGroup : host >= 0 && entry.GroupOfRegion.TryGetValue(host, out int hg) ? new Model.RegionGroupId(hg) : entry.Id;
                int gl = index.Of(holder)?.LayerOfFine[f] ?? -1;
                PolygonSet? member = null;
                if (gl >= 0 && host >= 0)
                {
                    member = PolygonSet.Empty;
                    SliceUnitResult hostUnit = regions[plan.Slot(holder, gl)].Value ?? throw new InvalidOperationException("P4 window slot without a value");
                    foreach (LayerRegion lr in hostUnit.Regions)
                    {
                        foreach (FillPart fp in lr.FillParts)
                        {
                            if (fp.Config == entry.Group.Config && fp.IdentityRoles(lr.Descriptor.IdentityFilament) == (entry.Group.RoleFilaments ?? Slicing.RoleFilaments.Uniform(lr.Descriptor.IdentityFilament)))
                            {
                                member = fp.Area;
                            }
                        }
                    }
                }

                if (gl >= 0 && slots[plan.Slot(holder, gl)] is { } own && own.Parameters.Count > 0 && member is not { Count: 0 })
                {
                    PolygonSet Cut(PolygonSet a) => member is null || a.Count == 0 ? a : geo.Inter(a, member);
                    layers.Add(new VerticalShellLayer(Cut(own.Fill), Cut(own.Top), Cut(own.Bottom), topNm, bottomNm)
                    {
                        Expanded = Cut(own.Expanded),
                        Fill = Cut(own.Fill),
                        TopRaw = Cut(own.TopRaw),
                        BottomRaw = Cut(own.BottomRaw),
                        SolidWidthNm = own.Parameters[0].SolidWidthNm,
                        OuterWallWidthNm = own.Parameters[0].OuterWallWidthNm,
                    });
                }
                else
                {
                    layers.Add(new VerticalShellLayer(PolygonSet.Empty, PolygonSet.Empty, PolygonSet.Empty, topNm, bottomNm));
                }

                continue;
            }

            var at = new List<int>();
            foreach (int r in entry.InstanceGroups)
            {
                if (index.Of(new Model.RegionGroupId(r)) is { } other && other.LayerOfFine[f] is int gl and >= 0)
                {
                    at.Add(plan.Slot(new Model.RegionGroupId(r), gl));
                }
            }

            string cacheKey = "f" + (multi ? "m:" : "s:") + key.ObjectIndex.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/"
                + key.Instance.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/" + f.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + string.Join(',', at);
            VerticalShellLayer layer = cache.GetOrAdd(cacheKey, _ =>
            {
                var fills = new List<PolygonSet>();
                var tops = new List<PolygonSet>();
                var bottoms = new List<PolygonSet>();
                var expandedTops = new List<PolygonSet>();
                var ps = new List<InfillParameters>();
                var topsRaw = new List<PolygonSet>();
                var bottomsRaw = new List<PolygonSet>();
                bool horizontal = false;
                foreach (int s in at)
                {
                    if (slots[s] is not { } sh)
                    {
                        continue;
                    }

                    fills.Add(sh.Fill);
                    tops.Add(sh.Top);
                    bottoms.Add(sh.Bottom);
                    expandedTops.Add(sh.Expanded);
                    ps.AddRange(sh.Parameters);
                    topsRaw.Add(sh.TopRaw);
                    bottomsRaw.Add(sh.BottomRaw);
                    horizontal |= sh.Horizontal;
                }

                PolygonSet fill = horizontal ? geo.Union(fills) : PolygonSet.Empty;
                if (multi)
                {
                    fills.Add(VerticalShells.SingleHeadFill(geo, l[f], ps.Count > 0 ? ps : input.Parameters, allBands, topNm - bottomNm, bottomNm == 0));
                }

                return new VerticalShellLayer(multi || !horizontal ? geo.Union(fills) : fill, geo.Union(tops), geo.Union(bottoms), topNm, bottomNm)
                {
                    Expanded = geo.Union(expandedTops),
                    Fill = fill,
                    TopRaw = horizontal ? geo.Union(topsRaw) : PolygonSet.Empty,
                    BottomRaw = horizontal ? geo.Union(bottomsRaw) : PolygonSet.Empty,
                    SolidWidthNm = horizontal && ps.Count > 0 ? ps[0].SolidWidthNm : 0,
                    OuterWallWidthNm = horizontal && ps.Count > 0 ? ps[0].OuterWallWidthNm : 0,
                };
            });
            layers.Add(layer);
        }

        int[] rowsOf = rows;
        return new VerticalShellWindow(first, layers) { Self = kw, Count = rows.Length, U = i => l[rowsOf[i]], Horizontal = entry.Combined };
    }

    /// <summary>
    /// 本单元的竖直壳窗口：与 <see cref="InfillWindow"/> 同一层段，逐层取同层顶各单元之并（同一组单元的层面只算一次）。
    /// </summary>
    private static VerticalShellWindow ShellWindow(
        InfillGeometry geo, LayerPlan plan, InfillUnitInput input, int slot, ShellSlot?[] slots, Dictionary<int, WallBand[]> multiRegion,
        System.Collections.Concurrent.ConcurrentDictionary<string, VerticalShellLayer> cache, Slicing.LayerSlices lslices)
    {
        UnitRef u = plan.UnitOfSlot(slot);
        LayerSet set = plan.LayerSet(u.Group);
        Model.RegionGroupKey ownerKey = plan.GroupKey(u.Group);
        var owner = new Model.ObjectRef(ownerKey.ObjectIndex, ownerKey.Instance);
        int k = u.GroupLayer;
        WallBand[]? allBands = multiRegion.GetValueOrDefault(input.Own.Regions[0].Descriptor.ObjectIndex.Value);
        bool multi = allBands is not null;
        int first = input.Window.FirstLayer;
        var layers = new List<VerticalShellLayer>();
        for (int j = first; j <= input.Window.LastLayer; j++)
        {
            int[] at = plan.WindowSlots(u.Group, k, j - k);
            string key = (multi ? "m:" : "s:") + string.Join(',', at);
            VerticalShellLayer layer = cache.GetOrAdd(key, _ =>
            {
                // 工厂在调用线程上用本单元的工作区求值；并发时可能重复求值，结果相同。
                var fills = new List<PolygonSet>();
                var tops = new List<PolygonSet>();
                var bottoms = new List<PolygonSet>();
                var expandedTops = new List<PolygonSet>();
                var us = new List<PolygonSet>();
                var ps = new List<InfillParameters>();
                var topsRaw = new List<PolygonSet>();
                var bottomsRaw = new List<PolygonSet>();
                bool horizontal = false;
                Dictionary<PrintingRegionId, List<RegionShellFaces>>? byRegion = null;
                foreach (int s in at)
                {
                    if (slots[s] is not { } sh)
                    {
                        continue;
                    }

                    if (sh.ByRegion is { } by)
                    {
                        byRegion ??= [];
                        foreach ((PrintingRegionId id, RegionShellFaces f) in by)
                        {
                            if (!byRegion.TryGetValue(id, out List<RegionShellFaces>? l))
                            {
                                l = [];
                                byRegion[id] = l;
                            }

                            l.Add(f);
                        }
                    }

                    fills.Add(sh.Fill);
                    tops.Add(sh.Top);
                    bottoms.Add(sh.Bottom);
                    expandedTops.Add(sh.Expanded);
                    us.Add(sh.U);
                    ps.AddRange(sh.Parameters);
                    topsRaw.Add(sh.TopRaw);
                    bottomsRaw.Add(sh.BottomRaw);
                    horizontal |= sh.Horizontal;
                }

                // 水平壳（ensure_vertical_shell_thickness ≠ ensure_all）另要未外扩的顶底面、纯填充区与线宽；全是 ensure_all 时不求。
                PolygonSet fill = horizontal ? geo.Union(fills) : PolygonSet.Empty;
                if (multi)
                {
                    fills.Add(VerticalShells.SingleHeadFill(geo, lslices.At(owner, set[j].TopNm) ?? geo.Union(us), ps, allBands, set[j].ThicknessNm, set[j].BottomNm == 0));
                }

                Dictionary<PrintingRegionId, RegionShellFaces>? merged = null;
                if (byRegion is not null)
                {
                    merged = new Dictionary<PrintingRegionId, RegionShellFaces>(byRegion.Count);
                    foreach ((PrintingRegionId id, List<RegionShellFaces> l) in byRegion)
                    {
                        merged[id] = VerticalShells.Merge(geo, l);
                    }
                }

                return new VerticalShellLayer(multi || !horizontal ? geo.Union(fills) : fill, geo.Union(tops), geo.Union(bottoms), 0, 0)
                {
                    Expanded = geo.Union(expandedTops),
                    Fill = fill,
                    TopRaw = horizontal ? geo.Union(topsRaw) : PolygonSet.Empty,
                    BottomRaw = horizontal ? geo.Union(bottomsRaw) : PolygonSet.Empty,
                    SolidWidthNm = horizontal && ps.Count > 0 ? ps[0].SolidWidthNm : 0,
                    OuterWallWidthNm = horizontal && ps.Count > 0 ? ps[0].OuterWallWidthNm : 0,
                    ByRegion = merged,
                };
            });
            layers.Add(layer with { TopNm = set[j].TopNm, BottomNm = set[j].BottomNm }); // 层面 z 按本组层集合（缓存键只看单元）
        }

        return new VerticalShellWindow(first, layers);
    }

    /// <summary>
    /// <summary>
    /// <paramref name="fine"/>（升序）中有严格位于 <paramref name="lower"/> 与 <paramref name="upper"/> 之间的细层层顶：本实例在该细层上没有任何组的层，
    /// 即正下方的细层被合层整层跳过（D-EBR-001）。
    /// </summary>
    private static bool FineTopBetween(long[] fine, long lower, long upper)
    {
        int k = Array.BinarySearch(fine, lower);
        int next = k >= 0 ? k + 1 : ~k;
        return next < fine.Length && fine[next] < upper;
    }

    /// (B) 段：按实例（物体，实例）收集各层全部区域（全部组，同层顶），调用 <see cref="InternalBridgePass.Run"/>。
    /// 实例中有 (A) 段失败的单元时跳过该实例（作业会在 (C) 段失败）。
    /// </summary>
    private Dictionary<(int Slot, int Region), BridgeWriteback> BridgePass(
        LayerPlan plan, ObjectTable objects, InfillPrepared?[] prepared, bool[] prepFailed, GeoWorkspacePool pool, ParallelOptions parallel,
        System.Collections.Concurrent.ConcurrentDictionary<int, System.Runtime.ExceptionServices.ExceptionDispatchInfo> failures,
        System.Collections.Concurrent.ConcurrentDictionary<(int Obj, int Inst), AdaptiveSource> adaptive,
        System.Collections.Concurrent.ConcurrentDictionary<(int Obj, int Inst), LightningSource> lightning, PreparedScene? scene,
        IReadOnlyDictionary<(int Obj, int Inst), long[]>? fineTops)
    {
        var instances = new SortedDictionary<(int Obj, int Inst), SortedDictionary<long, List<int>>>();
        var failed = new HashSet<(int, int)>();
        for (int slot = 0; slot < prepared.Length; slot++)
        {
            Model.RegionGroupKey key = plan.GroupKey(plan.UnitOfSlot(slot).Group);
            (int, int) id = (key.ObjectIndex.Value, key.Instance.Value);
            if (prepFailed[slot])
            {
                failed.Add(id);
            }

            if (prepared[slot] is not { } prep)
            {
                continue;
            }

            if (!instances.TryGetValue(id, out SortedDictionary<long, List<int>>? byTop))
            {
                byTop = [];
                instances[id] = byTop;
            }

            long top = prep.Input.Own.Regions[0].Descriptor.Layer.TopNm;
            if (!byTop.TryGetValue(top, out List<int>? slots))
            {
                slots = [];
                byTop[top] = slots;
            }

            slots.Add(slot);
        }

        var work = new List<SortedDictionary<long, List<int>>>();
        var workIds = new List<(int, int)>();
        foreach (((int, int) id, SortedDictionary<long, List<int>> byTop) in instances)
        {
            if (!failed.Contains(id))
            {
                work.Add(byTop);
                workIds.Add(id);
            }
        }

        foreach ((int, int) id in failed)
        {
            if (adaptive.TryGetValue(id, out AdaptiveSource? skipped))
            {
                skipped.Skip(); // 前段失败的实例不建树，作业在 (C) 段按原错误失败
            }

            if (lightning.TryGetValue(id, out LightningSource? skippedTrees))
            {
                skippedTrees.Skip();
            }
        }

        var results = new Dictionary<(int, int), BridgeWriteback>[work.Count];
        Parallel.For(0, work.Count, parallel, w =>
        {
            GeoWorkspace? ws = PoolWorkspaces ? pool.Rent() : null;
            results[w] = [];
            try
            {
                var geo = new InfillGeometry(ws, parallel.CancellationToken);
                KeyValuePair<long, List<int>>[] tops = [.. work[w]];
                var layerArr = new BridgeLayer[tops.Length];
                long[] fine = fineTops is not null && fineTops.TryGetValue(workIds[w], out long[]? ft) ? ft : [];
                ParallelOptions? inner = PoolWorkspaces ? parallel : null; // 不池化（WithoutPool 对照）时保持串行
                OrderedParallel.For(tops.Length, geo, inner, (i, g) =>
                {
                    var list = new List<BridgeRegion>();
                    foreach (int slot in tops[i].Value)
                    {
                        AddRegions(g, objects, slot, prepared[slot]!, list);
                    }

                    layerArr[i] = new BridgeLayer { TopNm = tops[i].Key, Regions = list, BelowCombinedAway = i > 0 && FineTopBetween(fine, tops[i - 1].Key, tops[i].Key) };
                });

                Action<IReadOnlyList<(PolygonSet, long)>>? onCandidates = null;
                if (adaptive.TryGetValue(workIds[w], out AdaptiveSource? source))
                {
                    (double adaptiveSpacing, double supportSpacing) = AdaptiveSpacings(work[w], prepared);
                    List<Point3> mesh = InstanceMesh(scene, workIds[w]);
                    onCandidates = c =>
                    {
                        (AdaptiveOctree? a, AdaptiveOctree? b) = AdaptiveSource.Build(mesh, c, adaptiveSpacing, supportSpacing, parallel.CancellationToken);
                        source.Set(a, b);
                    };
                }

                Action<IReadOnlyList<(BridgeRegion, PolygonSet)>?[]>? onLightning = null;
                if (lightning.TryGetValue(workIds[w], out LightningSource? trees))
                {
                    LightningParameters lp = LightningSizes(work[w], prepared);
                    Point2 origin = LightningOrigin(objects, work[w], prepared);
                    onLightning = per =>
                    {
                        (LightningGenerator generator, Dictionary<long, int> layerOfTop) = BuildLightning(geo, layerArr, per, lp, origin, parallel.CancellationToken);
                        trees.Set(generator, layerOfTop, origin);
                    };
                }

                results[w] = InternalBridgePass.Run(layerArr, geo, inner, onCandidates, onLightning);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (SlotFailure f)
            {
                SkipOctree(workIds[w]);
                failures[f.Slot] = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(f.InnerException!);
            }
            catch (Exception e)
            {
                SkipOctree(workIds[w]);
                int first = int.MaxValue;
                foreach (List<int> slots in work[w].Values)
                {
                    foreach (int s in slots)
                    {
                        first = Math.Min(first, s);
                    }
                }

                failures[first] = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e);
            }
            finally
            {
                if (ws is not null)
                {
                    pool.Return(ws);
                }
            }
        });

        void SkipOctree((int, int) id)
        {
            if (adaptive.TryGetValue(id, out AdaptiveSource? s))
            {
                s.Skip();
            }

            if (lightning.TryGetValue(id, out LightningSource? t))
            {
                t.Skip();
            }
        }

        var all = new Dictionary<(int, int), BridgeWriteback>();
        foreach (Dictionary<(int, int), BridgeWriteback> r in results)
        {
            foreach (KeyValuePair<(int, int), BridgeWriteback> kv in r)
            {
                all[kv.Key] = kv.Value;
            }
        }

        return all;
    }

    /// <summary>
    /// 自适应立方 / 支撑立方的线距〔Lix Fill/FillAdaptive.cpp adaptive_fill_line_spacing〕：本实例各区域配置中密度 &gt; 0、图案为该值且在任一层有填充面的，平均密度与线宽；
    /// 线宽为 <c>sparse_infill_line_width</c> 在最大喷嘴所在头（并列取首个）那一列的值（百分比按最大喷嘴），为 0 时 1.125 × 最大喷嘴（单精度）。
    /// 线距 = 平均线宽 ÷ (平均密度/100 × 0.333333333f) × 首个区域配置的 <c>fill_multiline</c>；没有该图案的为 0。
    /// </summary>
    private (double Adaptive, double Support) AdaptiveSpacings(SortedDictionary<long, List<int>> byTop, InfillPrepared?[] prepared)
    {
        var filled = new SortedDictionary<int, bool>();
        var geo = new InfillGeometry(null, CancellationToken.None);
        void Note(RegionConfigRef cfg, bool hasFill) => filled[cfg.Index] = (filled.TryGetValue(cfg.Index, out bool f) && f) || hasFill;
        foreach (List<int> slots in byTop.Values)
        {
            foreach (int slot in slots)
            {
                InfillPrepared prep = prepared[slot]!;
                ReadOnlySpan<LayerRegion> regions = prep.Input.Own.Regions;
                for (int r = 0; r < regions.Length; r++)
                {
                    if (regions[r].FillParts.Count == 0)
                    {
                        Note(regions[r].Descriptor.Config, prep.FillAreas[r].Count > 0);
                    }
                    else
                    {
                        foreach (FillPart part in regions[r].FillParts)
                        {
                            Note(part.Config, part.Area.Count > 0 && geo.Inter(part.Area, prep.FillAreas[r]).Count > 0);
                        }
                    }
                }
            }
        }

        double aDensity = 0, aWidth = 0, sDensity = 0, sWidth = 0;
        int aCount = 0, sCount = 0, multiline = 1;
        bool firstRegion = true;
        foreach ((int index, bool hasFill) in filled)
        {
            ConfigView view = _views(new RegionConfigRef(index));
            if (firstRegion)
            {
                ConfigRead<int> m = view.GetInt("fill_multiline");
                multiline = m.IsOk ? m.Value : 1;
                firstRegion = false;
            }

            ConfigRead<string> pattern = view.GetEnum("sparse_infill_pattern");
            ConfigRead<ConfigNumberValue> density = view.GetNumber("sparse_infill_density");
            if (!hasFill || !pattern.IsOk || !density.IsOk || !(density.Value.Value > 0) || pattern.Value is not ("adaptivecubic" or "supportcubic"))
            {
                continue;
            }

            double width = AdaptiveWidthMm(view);
            if (pattern.Value == "adaptivecubic")
            {
                aDensity += density.Value.Value;
                aWidth += width;
                aCount++;
            }
            else
            {
                sDensity += density.Value.Value;
                sWidth += width;
                sCount++;
            }
        }

        static double Spacing(int count, double density, double width) =>
            count == 0 ? 0 : width / count / (density / count / 100.0 * (double)0.333333333f);
        return (Spacing(aCount, aDensity, aWidth) * multiline, Spacing(sCount, sDensity, sWidth) * multiline);
    }

    /// <summary>最大喷嘴所在头的稀疏线宽（mm；原版 Flow::width_at(…, max_nozzle_head).get_abs_value(max_nozzle)，0 取 auto_extrusion_width(frInfill)）。</summary>
    private static double AdaptiveWidthMm(ConfigView view)
    {
        int head = 0;
        long max = long.MinValue;
        for (int i = 0; i < Math.Max(1, view.HeadCount); i++)
        {
            ConfigRead<long> n = view.GetLengthNm("nozzle_diameter", i);
            if (n.IsOk && n.Value > max)
            {
                max = n.Value;
                head = i;
            }
        }

        double nozzle = max / 1_000_000.0;
        ConfigRead<LengthOrPercentValue> w = view.GetLengthOrPercent("sparse_infill_line_width", head);
        double width = !w.IsOk ? 0 : w.Value.IsPercent ? nozzle * w.Value.Percent / 100 : w.Value.Nm / 1_000_000.0;
        return width != 0 ? width : 1.125f * (float)nozzle;
    }

    /// <summary>
    /// 闪电树的尺寸〔Lix Fill/Lightning/Generator.cpp〕：取本实例首个区域配置（原版 all_regions.front()）。线宽 w = 最大喷嘴所在头的 <c>sparse_infill_line_width</c>
    /// （百分比按最大喷嘴），小于 1e-4 mm 时取 <c>line_width</c>，再小取 1.125 × 最大喷嘴；w 换成 nm 后存为单精度。R = ⌊⌊w⌋ × 100 × <c>fill_multiline</c> ÷ 密度⌋；
    /// 墙距、修剪长、拉直距 = ⌊h·tan(角)⌋，h 为 <c>layer_height</c> 的 nm 值（binary64）。该区域修剪角 &gt; 45° 时判不支持。
    /// </summary>
    private LightningParameters LightningSizes(SortedDictionary<long, List<int>> byTop, InfillPrepared?[] prepared)
    {
        int first = int.MaxValue;
        foreach (List<int> slots in byTop.Values)
        {
            foreach (int slot in slots)
            {
                foreach (LayerRegion region in prepared[slot]!.Input.Own.Regions)
                {
                    first = Math.Min(first, region.Descriptor.Config.Index);
                    foreach (FillPart part in region.FillParts)
                    {
                        first = Math.Min(first, part.Config.Index);
                    }
                }
            }
        }

        ConfigView view = _views(new RegionConfigRef(first));
        InfillConfig.CheckLightningPrune(view);
        int head = 0;
        long max = long.MinValue;
        for (int i = 0; i < Math.Max(1, view.HeadCount); i++)
        {
            ConfigRead<long> nz = view.GetLengthNm("nozzle_diameter", i);
            if (nz.IsOk && nz.Value > max)
            {
                max = nz.Value;
                head = i;
            }
        }

        double nozzle = max / 1_000_000.0;
        double Width(string key)
        {
            ConfigRead<LengthOrPercentValue> w = view.GetLengthOrPercent(key, head);
            return !w.IsOk ? 0 : w.Value.IsPercent ? nozzle * w.Value.Percent / 100 : w.Value.Nm / 1_000_000.0;
        }

        double widthMm = Width("sparse_infill_line_width");
        float widthNm = (float)(widthMm / 1e-6);
        if (widthNm < 1e-4)
        {
            double line = Width("line_width");
            widthNm = (float)((line < 1e-4 ? 1.125f * (float)nozzle : line) / 1e-6);
        }

        ConfigRead<int> m = view.GetInt("fill_multiline");
        int multiline = m.IsOk ? m.Value : 1;
        ConfigRead<ConfigNumberValue> density = view.GetNumber("sparse_infill_density");
        ConfigRead<long> layerHeight = view.GetLengthNm("layer_height");
        if (!density.IsOk || !layerHeight.IsOk)
        {
            throw new InvalidOperationException("internal error: lightning sizes need sparse_infill_density and layer_height of the object's first region (D-LTN-001 2.1)");
        }

        if (!(density.Value.Value > 0))
        {
            // 原版按首区域密度求支撑半径，首区域密度为 0 而别的区域用闪电时除以 0（未定义），本引擎判不支持。
            throw InfillConfig.Unsupported("INFILL_PATTERN", "sparse_infill_density", "lightning trees are sized from the object's first region, whose density is 0");
        }

        double h = layerHeight.Value / 1_000_000.0 / 1e-6; // 原版 scaled<double>(layer_height)：mm 值除以 1e-6
        long Tan(string key)
        {
            ConfigRead<ConfigNumberValue> a = view.GetNumber(key);
            double deg = a.IsOk ? a.Value.Value : 45;
            return (long)(h * Math.Tan(deg * Math.PI / 180.0));
        }

        long radius = (long)((double)((long)widthNm * 100 * multiline) / density.Value.Value);
        return new LightningParameters(radius, Tan("lightning_overhang_angle"), Tan("lightning_prune_angle"), Tan("lightning_straightening_angle"));
    }

    /// <summary>实例中心系原点：实例锚点 P_I（包围盒中心，原版物体坐标系的原点）。</summary>
    private static Point2 LightningOrigin(ObjectTable objects, SortedDictionary<long, List<int>> byTop, InfillPrepared?[] prepared)
    {
        foreach (List<int> slots in byTop.Values)
        {
            foreach (int slot in slots)
            {
                ReadOnlySpan<LayerRegion> regions = prepared[slot]!.Input.Own.Regions;
                if (regions.Length > 0)
                {
                    return SlicerNet.Core.Infill.InfillUnit.Anchor(objects, regions[0].Descriptor);
                }
            }
        }

        return default;
    }

    /// <summary>
    /// 建闪电树〔Lix `PrintObject.cpp`〕：下层有闪电区域且其内部稀疏非空、本层有内部桥候选时，本层各区域（按区域序；遇到稀疏为空的区域即停，
    /// 照原版）的稀疏扣去本区域各候选面外扩 3 mm（miter）的部分——桥两端由实心接住、闪电只需撑到加宽处；树按改后的稀疏面生长，改动不写回。
    /// </summary>
    private static (LightningGenerator, Dictionary<long, int>) BuildLightning(
        InfillGeometry geo, BridgeLayer[] layers, IReadOnlyList<(BridgeRegion Region, PolygonSet Polys)>?[] candidates, LightningParameters lp, Point2 origin, CancellationToken ct)
    {
        var outlines = new List<Point2[]>[layers.Length];
        var layerOfTop = new Dictionary<long, int>();
        for (int k = 0; k < layers.Length; k++)
        {
            ct.ThrowIfCancellationRequested();
            layerOfTop[layers[k].TopNm] = k;
            bool expand = k > 0 && candidates[k] is { Count: > 0 } && layers[k - 1].Regions.Exists(static r => r.Lightning && r.Sparse.Count > 0);
            var sparse = new List<PolygonSet>(layers[k].Regions.Count);
            foreach (BridgeRegion r in layers[k].Regions)
            {
                sparse.Add(r.Sparse);
            }

            if (expand)
            {
                for (int i = 0; i < sparse.Count; i++)
                {
                    if (sparse[i].Count == 0)
                    {
                        break; // 原版遇到稀疏为空的区域即停（break，不是 continue）
                    }

                    var widened = new List<PolygonSet>();
                    foreach ((BridgeRegion region, PolygonSet polys) in candidates[k]!)
                    {
                        if (ReferenceEquals(region, layers[k].Regions[i]))
                        {
                            widened.Add(geo.OffsetMiter(polys, 3_000_000));
                        }
                    }

                    if (widened.Count > 0)
                    {
                        sparse[i] = geo.Diff(sparse[i], geo.Union(widened));
                    }
                }
            }

            var rings = new List<Point2[]>();
            foreach (PolygonSet s in sparse)
            {
                foreach (Point2[] ring in InfillGeometry.Rings(s))
                {
                    var local = new Point2[ring.Length];
                    for (int j = 0; j < ring.Length; j++)
                    {
                        local[j] = new Point2(ring[j].X - origin.X, ring[j].Y - origin.Y);
                    }

                    rings.Add(local);
                }
            }

            outlines[k] = rings;
        }

        // 穿越判定照原版的错用形参，未初始化的初值点取实例中心系原点：与参照引擎逐节点一致。
        return (new LightningGenerator(geo, outlines, lp, LightningCrossing.Quirk((0, 0)), ct), layerOfTop);
    }

    /// <summary>本实例全部模型零件（不含修饰体、负体、支撑增删体）的三角形顶点（每 3 点一个三角形），原版 raw_indexed_triangle_set。</summary>
    private static List<Point3> InstanceMesh(PreparedScene? scene, (int Obj, int Inst) id)
    {
        var mesh = new List<Point3>();
        if (scene is null)
        {
            return mesh;
        }

        foreach (PreparedPart part in scene.Parts)
        {
            if (part.ObjectIndex.Value != id.Obj || part.InstanceIndex.Value != id.Inst || part.Kind != ScenePartKind.Printable)
            {
                continue;
            }

            Point3[] v = part.Mesh.Vertices;
            foreach (int t in part.Mesh.Triangles)
            {
                mesh.Add(v[t]);
            }
        }

        return mesh;
    }

    /// <summary>原版 <c>EPSILON</c>（1e-4 mm）：组高比较的余量。</summary>
    private const long CombineEpsilonNm = 100;

    /// <summary>
    /// 多层合并稀疏填充〔Lix PrintObject.cpp combine_infill〕：逐实例、逐区域配置，从第二层起自下而上累计层厚分组（累计加本层 ≥ 组高上限 + ε 时，前面各层成一组），
    /// 组内各层稀疏面求交、去掉小于 s_sol² 的块，外扩间隙带 c = w_in/2 + k·w_sol（直线类图案 k = 1.5，其余 0.5）；各层稀疏减去外扩后的面，组顶层另出交集、厚度为组高。
    /// 失败的实例记在其最小槽位上，(C) 段照原样抛出。
    /// </summary>
    private Dictionary<(int Slot, int Region, int Part), CombineWriteback> CombinePass(
        LayerPlan plan, InfillPrepared?[] prepared, bool[] prepFailed, Dictionary<(int Slot, int Region), BridgeWriteback> writebacks, GeoWorkspacePool pool, ParallelOptions parallel,
        System.Collections.Concurrent.ConcurrentDictionary<int, System.Runtime.ExceptionServices.ExceptionDispatchInfo> failures)
    {
        var all = new Dictionary<(int, int, int), CombineWriteback>();
        bool any = false;
        foreach (InfillPrepared? prep in prepared)
        {
            if (prep is null)
            {
                continue;
            }

            foreach (InfillParameters p in prep.Input.Parameters)
            {
                any |= p.CombineInfill && p.DensityPercent > 0;
            }

            foreach (IReadOnlyList<InfillParameters> parts in prep.Input.FillPartParameters)
            {
                foreach (InfillParameters p in parts)
                {
                    any |= p.CombineInfill && p.DensityPercent > 0;
                }
            }

            foreach (LayerRegion region in prep.Input.Own.Regions)
            {
                any |= region.Descriptor.SurfaceCombine is not null;
                foreach (FillPart fp in region.FillParts)
                {
                    any |= fp.SurfaceCombine is not null;
                }
            }
        }

        if (!any)
        {
            return all;
        }

        // 实例的全部层（含没有区域的层：原版按对象的全部层累计层厚），按层顶升序；同一层顶的各组槽位一并。
        var instances = new SortedDictionary<(int Obj, int Inst), SortedDictionary<long, (long Thickness, List<int> Slots)>>();
        var failed = new HashSet<(int, int)>();
        for (int slot = 0; slot < prepared.Length; slot++)
        {
            Model.RegionGroupKey key = plan.GroupKey(plan.UnitOfSlot(slot).Group);
            (int, int) id = (key.ObjectIndex.Value, key.Instance.Value);
            if (prepFailed[slot] || failures.ContainsKey(slot))
            {
                failed.Add(id);
            }

            if (!instances.TryGetValue(id, out SortedDictionary<long, (long, List<int>)>? byTop))
            {
                byTop = [];
                instances[id] = byTop;
            }

            LayerSpec spec = plan.LayerOfSlot(slot);
            if (!byTop.TryGetValue(spec.TopNm, out (long Thickness, List<int> Slots) layer))
            {
                layer = (spec.ThicknessNm, []);
                byTop[spec.TopNm] = layer;
            }

            layer.Slots.Add(slot);
        }

        var work = new List<SortedDictionary<long, (long Thickness, List<int> Slots)>>();
        foreach (((int, int) id, SortedDictionary<long, (long, List<int>)> byTop) in instances)
        {
            if (!failed.Contains(id))
            {
                work.Add(byTop);
            }
        }

        var results = new Dictionary<(int, int, int), CombineWriteback>[work.Count];
        Parallel.For(0, work.Count, parallel, w =>
        {
            GeoWorkspace? ws = PoolWorkspaces ? pool.Rent() : null;
            results[w] = [];
            try
            {
                CombineInstance(new InfillGeometry(ws, parallel.CancellationToken), [.. work[w].Values], prepared, writebacks, results[w]);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                int first = int.MaxValue;
                foreach ((long _, List<int> slots) in work[w].Values)
                {
                    foreach (int s in slots)
                    {
                        first = Math.Min(first, s);
                    }
                }

                failures.TryAdd(first, System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e));
            }
            finally
            {
                if (ws is not null)
                {
                    pool.Return(ws);
                }
            }
        });

        foreach (Dictionary<(int, int, int), CombineWriteback> r in results)
        {
            foreach (KeyValuePair<(int, int, int), CombineWriteback> kv in r)
            {
                all[kv.Key] = kv.Value;
            }
        }

        return all;
    }

    private static void CombineInstance(
        InfillGeometry geo, List<(long Thickness, List<int> Slots)> layers, InfillPrepared?[] prepared, Dictionary<(int Slot, int Region), BridgeWriteback> writebacks,
        Dictionary<(int, int, int), CombineWriteback> into)
    {
        int n = layers.Count;
        var entries = new List<(int Slot, SparseEntry Entry)>[n];
        var configs = new SortedDictionary<(int Config, int Tool), InfillParameters>(); // 打印区域 = 配置 + 头（同一配置可分属不同耗材）；混色区域按解析前的耗材（SparseEntry.CombineKey）
        for (int li = 0; li < n; li++)
        {
            entries[li] = [];
            foreach (int slot in layers[li].Slots)
            {
                if (prepared[slot] is not { } prep)
                {
                    continue;
                }

                int s = slot;
                foreach (SparseEntry e in SlicerNet.Core.Infill.InfillUnit.FinalSparse(prep, r => writebacks.TryGetValue((s, r), out BridgeWriteback? wb) ? wb : null, geo))
                {
                    entries[li].Add((slot, e));
                    if ((e.Parameters.CombineInfill && e.Parameters.DensityPercent > 0) || e.Combine is not null)
                    {
                        configs.TryAdd((e.Config.Index, e.CombineKey), e.Parameters);
                    }
                }
            }
        }

        foreach (((int, int) config, InfillParameters p0) in configs)
        {
            SurfaceCombine? sc = null;
            for (int li = 0; li < n && sc is null; li++)
            {
                foreach ((int _, SparseEntry e) in entries[li])
                {
                    if ((e.Config.Index, e.CombineKey) == config && e.Combine is { } c)
                    {
                        sc = c;
                        break;
                    }
                }
            }

            Dictionary<(int, int, int), SurfaceState>? states = sc is { } combine ? CombineSurfaces(geo, layers, entries, config, p0, combine) : null;
            if (p0.CombineInfill && p0.DensityPercent > 0 && sc?.SparsePreferred != true) // 首选层高路径取代固定分组〔Lix PrintObject.cpp〕
            {
                CombineGrid(geo, layers, entries, config, p0, into);
            }

            if (states is null)
            {
                continue;
            }

            foreach (((int, int, int) key, SurfaceState st) in states)
            {
                if (!st.Touched)
                {
                    continue;
                }

                CombineWriteback cw = into.TryGetValue(key, out CombineWriteback? grid) ? grid : new CombineWriteback(PolygonSet.Empty, PolygonSet.Empty, 0, 1) { Grid = false };
                into[key] = cw with
                {
                    Top = st.TopTouched ? st.Top : null,
                    Solid = st.SolidTouched ? st.Solid : null,
                    SparseLeft = st.SparseTouched ? st.Sparse : null,
                    Pieces = st.Pieces,
                    Void = st.Void,
                };
            }
        }
    }

    private static void CombineGrid(
        InfillGeometry geo, List<(long Thickness, List<int> Slots)> layers, List<(int Slot, SparseEntry Entry)>[] entries, (int, int) config, InfillParameters p0,
        Dictionary<(int, int, int), CombineWriteback> into)
    {
        int n = layers.Count;
        {
            var count = new int[n];
            long current = 0;
            int num = 0;
            for (int li = 1; li < n; li++)
            {
                long h = layers[li].Thickness;
                if (current + h >= p0.CombineMaxHeightNm + CombineEpsilonNm)
                {
                    count[li - 1] = num;
                    current = 0;
                    num = 0;
                }

                current += h;
                num++;
            }

            if (n > 0)
            {
                count[n - 1] = num;
            }

            for (int top = 0; top < n; top++)
            {
                geo.Cancellation.ThrowIfCancellationRequested();
                if (count[top] <= 1)
                {
                    continue;
                }

                int bottom = top + 1 - count[top];
                PolygonSet? inter = null;
                long height = 0;
                InfillParameters? pTop = null;
                InfillParameters? pBottom = null;
                for (int li = bottom; li <= top; li++)
                {
                    height += layers[li].Thickness;
                    var sets = new List<PolygonSet>();
                    foreach ((int _, SparseEntry e) in entries[li])
                    {
                        if ((e.Config.Index, e.CombineKey) == config && e.Parameters.CombineInfill)
                        {
                            sets.Add(e.Sparse);
                            if (li == top)
                            {
                                pTop ??= e.Parameters;
                            }

                            if (li == bottom)
                            {
                                pBottom ??= e.Parameters;
                            }
                        }
                    }

                    PolygonSet here = sets.Count == 0 ? PolygonSet.Empty : geo.Union(sets);
                    inter = inter is null ? here : geo.Inter(here, inter);
                }

                if (inter is null || inter.Count == 0 || pTop is not { } pt || pBottom is not { } pb)
                {
                    continue;
                }

                // 去掉面积小于 s_sol² 的块（原版 remove_small_expolygons(layerms.front()->infill_area_threshold())：组最下一层的内部实心线距）。
                long ss = InfillSpacing.LineSpacingNm(pb.SolidWidthNm, layers[bottom].Thickness);
                Int128 min2 = 2 * (Int128)ss * ss;
                var kept = new List<PolygonSet>(inter.Count);
                for (int q = 0; q < inter.Count; q++)
                {
                    PolygonSet piece = InfillGeometry.Island(inter, q);
                    if (Exact.Area2(piece) >= min2)
                    {
                        kept.Add(piece);
                    }
                }

                if (kept.Count == 0)
                {
                    continue;
                }

                PolygonSet combined = kept.Count == inter.Count ? inter : geo.Union(kept);
                double k = pt.Sparse is Model.InfillPattern.Rectilinear or Model.InfillPattern.Monotonic or Model.InfillPattern.Grid or Model.InfillPattern.LateralLattice or Model.InfillPattern.Line or Model.InfillPattern.Honeycomb or Model.InfillPattern.LateralHoneycomb ? 1.5 : 0.5; // line、honeycomb、lateral-lattice、lateral-honeycomb 同 1.5〔Lix PrintObject.cpp〕
                long clearance = (long)Math.Floor((0.5 * pt.InnerWallWidthNm) + (k * pt.SolidWidthNm) + 0.5);
                PolygonSet cut = geo.OffsetMiter(combined, clearance);
                for (int li = bottom; li <= top; li++)
                {
                    foreach ((int slot, SparseEntry e) in entries[li])
                    {
                        if ((e.Config.Index, e.CombineKey) == config && e.Parameters.CombineInfill)
                        {
                            into[(slot, e.Region, e.Part)] = new CombineWriteback(cut, li == top ? geo.Inter(combined, e.Sparse) : PolygonSet.Empty, height, count[top]) { IsTop = li == top };
                        }
                    }
                }
            }
        }
    }

    /// <summary>一个打印区域在一层一个成员上按用途合并的推算状态：尚未合并的顶面 / 内部实心 / 稀疏、厚面与空面。</summary>
    private sealed class SurfaceState(SparseEntry e)
    {
        public SparseEntry Entry { get; } = e;

        public PolygonSet Top { get; set; } = e.Top;

        public PolygonSet Solid { get; set; } = e.Solid;

        public PolygonSet Sparse { get; set; } = e.Sparse;

        public bool TopTouched { get; set; }

        public bool SolidTouched { get; set; }

        public bool SparseTouched { get; set; }

        public List<CombinedPiece> Pieces { get; } = [];

        public bool Void { get; set; }

        public bool Touched => TopTouched || SolidTouched || SparseTouched || Pieces.Count > 0 || Void;

        public PolygonSet Get(Model.ExtrusionRole role) => role switch
        {
            Model.ExtrusionRole.TopSurface => Top,
            Model.ExtrusionRole.InternalSolidInfill => Solid,
            _ => Sparse,
        };

        public void Set(Model.ExtrusionRole role, PolygonSet value)
        {
            switch (role)
            {
                case Model.ExtrusionRole.TopSurface: Top = value; TopTouched = true; break;
                case Model.ExtrusionRole.InternalSolidInfill: Solid = value; SolidTouched = true; break;
                default: Sparse = value; SparseTouched = true; break;
            }
        }
    }

    /// <summary>
    /// 按用途合并〔Lix PrintObject.cpp〕：一个打印区域在实例各层上依次做顶面吸收下面的内部实心（combine_top_surfaces）、内部实心成段、
    /// 稀疏（100% 时内部实心）按首选层高成段（combine_surface_runs 路径）。第 0 层不被吸收，与固定分组同口径。
    /// </summary>
    private static Dictionary<(int, int, int), SurfaceState> CombineSurfaces(
        InfillGeometry geo, List<(long Thickness, List<int> Slots)> layers, List<(int Slot, SparseEntry Entry)>[] entries, (int, int) config, InfillParameters p0, SurfaceCombine sc)
    {
        int n = layers.Count;
        var states = new Dictionary<(int, int, int), SurfaceState>();
        var at = new List<SurfaceState>[n];
        for (int li = 0; li < n; li++)
        {
            at[li] = [];
            foreach ((int slot, SparseEntry e) in entries[li])
            {
                if ((e.Config.Index, e.CombineKey) == config)
                {
                    var st = new SurfaceState(e);
                    states[(slot, e.Region, e.Part)] = st;
                    at[li].Add(st);
                }
            }
        }

        PolygonSet Left(int li, Model.ExtrusionRole role)
        {
            List<SurfaceState> here = at[li];
            if (here.Count == 1)
            {
                return here[0].Get(role);
            }

            var sets = new List<PolygonSet>(here.Count);
            foreach (SurfaceState st in here)
            {
                sets.Add(st.Get(role));
            }

            return sets.Count == 0 ? PolygonSet.Empty : geo.Union(sets);
        }

        bool Uniform(int bottom, int top)
        {
            for (int i = bottom; i < top; i++)
            {
                if (Math.Abs(layers[i].Thickness - layers[top].Thickness) >= CombineEpsilonNm)
                {
                    return false;
                }
            }

            return true;
        }

        // remove_small_expolygons(infill_area_threshold())：去掉面积 ≤ s_sol² 的块（组顶层的内部实心线距，对象层厚）。
        PolygonSet RemoveSmall(PolygonSet set, int li)
        {
            if (set.Count == 0 || at[li].Count == 0)
            {
                return set;
            }

            InfillParameters pt = at[li][0].Entry.Parameters;
            long ss = InfillSpacing.LineSpacingNm(pt.SolidWidthNm, layers[li].Thickness);
            Int128 min2 = 2 * (Int128)ss * ss;
            var kept = new List<PolygonSet>(set.Count);
            for (int q = 0; q < set.Count; q++)
            {
                PolygonSet piece = InfillGeometry.Island(set, q);
                if (Exact.Area2(piece) > min2)
                {
                    kept.Add(piece);
                }
            }

            return kept.Count == set.Count ? set : kept.Count == 0 ? PolygonSet.Empty : geo.Union(kept);
        }

        // 间隙带 c = w_in/2 + 因子·w_sol（组顶层的内墙与内部实心线宽）。
        long Clearance(int li, double factor)
        {
            InfillParameters pt = at[li].Count > 0 ? at[li][0].Entry.Parameters : p0;
            return (long)Math.Floor((0.5 * pt.InnerWallWidthNm) + (factor * pt.SolidWidthNm) + 0.5);
        }

        long Height(int bottom, int top)
        {
            long h = 0;
            for (int i = bottom; i <= top; i++)
            {
                h += layers[i].Thickness;
            }

            return h;
        }

        if (sc.TopMult > 1 && p0.TopShells > 0 && p0.TopDensityPercent >= 100 - 1e-6)
        {
            int m = sc.TopMult;
            for (int top = n - 1; top >= 0; top--)
            {
                geo.Cancellation.ThrowIfCancellationRequested();
                if (top + 1 < m)
                {
                    break;
                }

                int bottom = top - m + 1;
                if (bottom == 0)
                {
                    continue;
                }

                PolygonSet combined = Left(top, Model.ExtrusionRole.TopSurface);
                if (combined.Count == 0 || !Uniform(bottom, top))
                {
                    continue;
                }

                for (int i = bottom; i < top && combined.Count > 0; i++)
                {
                    combined = geo.Inter(Left(i, Model.ExtrusionRole.InternalSolidInfill), combined);
                }

                combined = RemoveSmall(combined, top);
                if (combined.Count == 0)
                {
                    continue;
                }

                PolygonSet cut = geo.OffsetMiter(combined, Clearance(top, 1.5));
                for (int i = bottom; i < top; i++)
                {
                    foreach (SurfaceState st in at[i])
                    {
                        PolygonSet old = st.Solid;
                        st.Set(Model.ExtrusionRole.InternalSolidInfill, geo.Diff(old, cut));
                        st.Void |= geo.Inter(old, cut).Count > 0;
                    }
                }

                long height = Height(bottom, top);
                foreach (SurfaceState st in at[top])
                {
                    PolygonSet old = st.Top;
                    st.Set(Model.ExtrusionRole.TopSurface, geo.Diff(old, combined));
                    PolygonSet piece = geo.Inter(combined, old);
                    if (piece.Count > 0)
                    {
                        st.Pieces.Add(new CombinedPiece(Model.ExtrusionRole.TopSurface, piece, height, m));
                    }
                }
            }
        }

        void Runs(Model.ExtrusionRole role, int mult, int minMult, double factor, bool gridAligned)
        {
            void Commit(int top, int m, PolygonSet combined)
            {
                if (combined.Count == 0)
                {
                    return;
                }

                PolygonSet cut = geo.OffsetMiter(combined, Clearance(top, factor));
                long height = Height(top + 1 - m, top);
                for (int i = top + 1 - m; i <= top; i++)
                {
                    foreach (SurfaceState st in at[i])
                    {
                        PolygonSet old = st.Get(role);
                        st.Set(role, geo.Diff(old, cut));
                        if (i == top)
                        {
                            PolygonSet piece = geo.Inter(combined, old);
                            if (piece.Count > 0)
                            {
                                st.Pieces.Add(new CombinedPiece(role, piece, height, m));
                            }
                        }
                        else
                        {
                            st.Void |= geo.Inter(old, cut).Count > 0;
                        }
                    }
                }
            }

            void Pass(int m, bool aligned)
            {
                for (int top = n - 1; top >= 0; top--)
                {
                    geo.Cancellation.ThrowIfCancellationRequested();
                    if (top + 1 < m)
                    {
                        break;
                    }

                    if ((aligned && top % m != 0) || top - m + 1 == 0)
                    {
                        continue;
                    }

                    PolygonSet combined = Left(top, role);
                    if (combined.Count == 0 || !Uniform(top - m + 1, top))
                    {
                        continue;
                    }

                    for (int i = top - m + 1; i < top && combined.Count > 0; i++)
                    {
                        combined = geo.Inter(Left(i, role), combined);
                    }

                    combined = RemoveSmall(combined, top);
                    if (combined.Count == 0)
                    {
                        continue;
                    }

                    // 对齐组顶之上恰好多出一层的带：留给短组。
                    if (aligned && minMult > 1 && mult > minMult && top + 1 < n)
                    {
                        PolygonSet above = geo.Inter(Left(top + 1, role), combined);
                        if (above.Count > 0 && top + 2 < n)
                        {
                            above = geo.Diff(above, Left(top + 2, role));
                        }

                        if (above.Count > 0)
                        {
                            combined = geo.Diff(combined, above);
                            if (combined.Count == 0)
                            {
                                continue;
                            }
                        }
                    }

                    // 组下恰好多出一层的带：少取一层。
                    PolygonSet shrunk = PolygonSet.Empty;
                    if (minMult > 1 && m > minMult && top >= m && top - m != 0)
                    {
                        shrunk = geo.Inter(Left(top - m, role), combined);
                        if (shrunk.Count > 0 && top > m)
                        {
                            shrunk = geo.Diff(shrunk, Left(top - m - 1, role));
                        }

                        if (shrunk.Count > 0)
                        {
                            combined = geo.Diff(combined, shrunk);
                            shrunk = geo.Diff(shrunk, geo.OffsetMiter(combined, Clearance(top, factor)));
                            combined = RemoveSmall(combined, top);
                            shrunk = RemoveSmall(shrunk, top);
                        }
                    }

                    Commit(top, m, combined);
                    Commit(top, m - 1, shrunk);
                }
            }

            Pass(mult, gridAligned);
            for (int m = mult - 1, lo = Math.Max(2, minMult); m >= lo; m--)
            {
                Pass(m, false);
            }
        }

        bool solid100 = Math.Abs(p0.DensityPercent - 100.0) < 1e-4;

        if (!solid100 && sc.SolidMult > 1)
        {
            Runs(Model.ExtrusionRole.InternalSolidInfill, sc.SolidMult, sc.SolidMinMult, 1.5, false);
        }

        if (sc.SparsePreferred && sc.SparseMult > 1 && p0.DensityPercent > 0)
        {
            Model.InfillPattern pattern = solid100 ? p0.Solid : p0.Sparse;
            double factor = pattern is Model.InfillPattern.Rectilinear or Model.InfillPattern.Monotonic or Model.InfillPattern.Grid or Model.InfillPattern.LateralLattice or Model.InfillPattern.Line or Model.InfillPattern.Honeycomb or Model.InfillPattern.LateralHoneycomb ? 1.5 : 0.5;
            Runs(solid100 ? Model.ExtrusionRole.InternalSolidInfill : Model.ExtrusionRole.SparseInfill, sc.SparseMult, sc.SparseMinMult, factor, true);
        }

        return states;
    }

    private static void AddRegions(InfillGeometry geo, ObjectTable objects, int slot, InfillPrepared prep, List<BridgeRegion> into)
    {
        ReadOnlySpan<LayerRegion> regions = prep.Input.Own.Regions;
        for (int r = 0; r < regions.Length; r++)
        {
            int ri = r; // 惰性出锚线的闭包按本轮区域取值（for 循环变量在各轮间共享）
            RolePartition rp = prep.RegionRoles[r];
            PolygonSet fill = prep.FillAreas[r];
            InfillParameters p = prep.Input.Parameters[r];
            var bottoms = new List<PolygonSet>();
            foreach (ExternalBridge.Surface b in rp.ExternalBridges)
            {
                bottoms.Add(b.Area);
            }

            LayerRegion region = regions[r];
            List<IslandBoundary> islands = prep.Input.Boundaries(r);
            PolygonSet outside = prep.OutsideOf(r);
            IReadOnlyList<InfillParameters> parts = r < prep.Input.FillPartParameters.Count ? prep.Input.FillPartParameters[r] : [];
            PolygonSet sparse = geo.Inter(rp.Sparse, fill);
            List<Point2[]>? lines = null;
            List<Point2[]> Lines()
            {
                try
                {
                    // 惰性出线可能在任一工作线程上求值：用调用时的线程级工作区，不用建面时借来的工作区（工作区不影响结果）。
                    var lazy = new InfillGeometry(null, geo.Cancellation);
                    return SparseLines(lazy, objects, region, islands, outside, rp.Sparse, p, parts, (q, part) => SlicerNet.Core.Infill.InfillUnit.MemberRoles(lazy, prep, ri, q, part).Sparse);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    throw new SlotFailure(slot, e);
                }
            }

            if (region.FillParts.Count > 0 && parts.Count == region.FillParts.Count)
            {
                for (int j = 0; j < parts.Count; j++)
                {
                    InfillParameters q = parts[j];
                    PolygonSet face = PrintingRegions.MemberFace(geo, region, j, q.ClassifyByRegion);
                    PolygonSet part = j == 0 && outside.Count > 0 ? geo.Union([face, outside]) : face;
                    RolePartition mp = SlicerNet.Core.Infill.InfillUnit.MemberRoles(geo, prep, r, q, part);
                    PolygonSet own = geo.Inter(fill, part);
                    var memberBottoms = new List<PolygonSet>();
                    foreach (ExternalBridge.Surface b in mp.ExternalBridges)
                    {
                        memberBottoms.Add(b.Area);
                    }

                    into.Add(Bridge(j, q, own,
                        geo.Inter(mp.InFill(geo, mp.Top, fill, SlicerNet.Core.Model.ExtrusionRole.TopSurface), part),
                        geo.Inter(geo.Union([mp.InFill(geo, mp.Bottom, fill, SlicerNet.Core.Model.ExtrusionRole.BottomSurface), geo.Inter(geo.Union(memberBottoms), fill)]), part),
                        geo.Inter(geo.Union([mp.Solid, mp.Bridge]), own),
                        geo.Inter(mp.Sparse, own),
                        j == 0 ? () => lines ??= Lines() : static () => []));
                }

                continue;
            }

            into.Add(Bridge(-1, p, fill,
                rp.InFill(geo, rp.Top, fill, SlicerNet.Core.Model.ExtrusionRole.TopSurface),
                geo.Union([rp.InFill(geo, rp.Bottom, fill, SlicerNet.Core.Model.ExtrusionRole.BottomSurface), geo.Inter(geo.Union(bottoms), fill)]),
                geo.Inter(geo.Union([rp.Solid, rp.Bridge]), fill),
                sparse,
                () => lines ??= Lines()));

            BridgeRegion Bridge(int part, InfillParameters q, PolygonSet fillArea, PolygonSet top, PolygonSet bottom, PolygonSet solid, PolygonSet sparseArea, Func<List<Point2[]>> sparseLines) => new()
            {
                Slot = slot,
                Region = r,
                Part = part,
                Fill = fillArea,
                Top = top,
                Bottom = bottom,
                Solid = solid,
                Sparse = sparseArea,
                SolidSpacingNm = InfillSpacing.LineSpacingNm(q.SolidWidthNm, q.LayerHeightNm),
                SolidWidthNm = q.SolidWidthNm,
                ExtraLayer = (q.ExtraBridgeLayer & ExtraBridgeLayer.Internal) != 0,
                Filter = q.InternalBridgeFilter,
                ObjectOrigin = SlicerNet.Core.Infill.InfillUnit.Anchor(objects, region.Descriptor),
                ThickWidthNm = q.ThickBridgeWidthNm,
                AngleDeg = q.InternalBridgeAngleDeg,
                Relative = q.RelativeBridgeAngle,
                AlignDeg = q.AlignOffsetDegExact,
                SparseLines = sparseLines,
                BottomNm = region.Descriptor.Layer.BottomNm,
                Lightning = q.Sparse == Model.InfillPattern.Lightning,
            };
        }
    }

    private static List<Point2[]> SparseLines(
        InfillGeometry geo, ObjectTable objects, LayerRegion region, List<IslandBoundary> boundaries, PolygonSet outside, PolygonSet sparse, InfillParameters p,
        IReadOnlyList<InfillParameters> parts, Func<InfillParameters, PolygonSet, PolygonSet> memberSparse)
    {

        Point2 anchor = SlicerNet.Core.Infill.InfillUnit.Anchor(objects, region.Descriptor);
        long extendedHalf = SlicerNet.Core.Infill.InfillUnit.ExtendedHalf(objects, region.Descriptor);
        Point2 objectHalf = SlicerNet.Core.Infill.InfillUnit.ObjectHalf(objects, region.Descriptor);
        var lines = new List<Point2[]>();
        void Add(PolygonSet area, InfillParameters q)
        {
            var roles = new RolePartition(PolygonSet.Empty, PolygonSet.Empty, PolygonSet.Empty, PolygonSet.Empty, area);
            (List<InfillPath> paths, _, _, _) = InfillGenerator.Generate(geo, region.Compensated, boundaries, roles, q, anchor, extendedHalf, objectHalf);
            foreach (InfillPath path in paths)
            {
                lines.Add(path.Closed ? [.. path.Points, path.Points[0]] : path.Points.ToArray());
            }
        }

        if (region.FillParts.Count > 0 && parts.Count == region.FillParts.Count)
        {
            for (int j = 0; j < parts.Count; j++)
            {
                PolygonSet face = PrintingRegions.MemberFace(geo, region, j, parts[j].ClassifyByRegion);
                PolygonSet part = j == 0 && outside.Count > 0 ? geo.Union([face, outside]) : face;
                Add(geo.Inter(memberSparse(parts[j], part), part), parts[j]);
            }
        }
        else
        {
            Add(sparse, p);
        }

        return lines;
    }

    /// <summary>(B) 段中某单元的出错（锚线出线），在 (C) 段该单元原样抛出。</summary>
    private sealed class SlotFailure(int slot, Exception inner) : Exception("internal bridge pass failed on a unit", inner)
    {
        public int Slot { get; } = slot;
    }
}
