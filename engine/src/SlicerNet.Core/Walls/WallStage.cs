using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Config;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Paths;
using SlicerNet.Core.Pipeline;
using SlicerNet.Core.Pipeline.Stages;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.Walls;

/// <summary>P5 墙线的阶段体（阶段 50）：按单元并行；每个单元 (r, i) 读本单元的 P4 槽位，并按 Z 取同实例全部组的上一层 / 下一层 P4 槽位作为窗口（<see cref="LayerPlan.WindowSlots"/>，offset
/// = ±1）。配置经构造时给出的按区域视图读取（视图须用 <see cref="WallConfig.Declaration"/> 构造）。</summary>
public sealed class WallStage : StageBody
{
    private readonly Func<RegionConfigRef, ConfigView> viewFor;
    private readonly RunMode runMode;

    public WallStage(Func<RegionConfigRef, ConfigView> viewFor, RunMode runMode)
        : base(StageIds.Walls)
    {
        ArgumentNullException.ThrowIfNull(viewFor);
        this.viewFor = viewFor;
        this.runMode = runMode;
    }

    /// <summary>按单元从 <see cref="GeoWorkspacePool"/> 借区域运算工作区。只供测试关闭：关闭时每次区域运算自建工作区（池化前的行为），用于核对池化前后输出逐字节相同。</summary>
    internal bool PoolWorkspaces { get; init; } = true;

    /// <summary>测试：同参数、不池化的副本。</summary>
    internal WallStage WithoutPool() => new(viewFor, runMode) { PoolWorkspaces = false };

    public override void Execute(PipelineRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        LayerPlan plan = run.Plan ?? throw new InvalidOperationException("layer plan not available");
        UnitSlot<SliceUnitResult>[] regions = run.Upstream<UnitSlot<SliceUnitResult>[]>(StageIds.Regions);
        var pool = new GeoWorkspacePool(); // 每单元借一个工作区，单元结束归还

        // 接缝可见度在后台预求（P7 前段使用），与本阶段重叠。
        if (run.TryUpstream(StageIds.Load, out Slicing.PreparedScene? scene))
        {
            Seams.SeamPlacer.Prefetch(scene, run.Options.Cancellation);
        }

        // 绒毛皮的阶段级输入（筏层数、物体坐标原点、绒毛涂色分割；涂色分割按实例惰性求，未用到绒毛皮时不做任何工作）。
        var fuzzy = new Fuzzy.FuzzyStageInput(scene, run.TryUpstream(StageIds.Slice, out Slicing.SliceStageOutput? sliced) ? sliced : null, regions, viewFor,
            run.Options.MaxDegreeOfParallelism, run.Options.Cancellation);

        // 上 / 下层的原版 lslices（共用表）。
        Slicing.LayerSlices lslices = Slicing.LayerSlices.For(regions, sliced?.Plan);
        PolygonSet? LslicesOf(UnitRef u, int[] at)
        {
            if (at.Length == 0)
            {
                return null;
            }

            UnitRef w = plan.UnitOfSlot(at[0]);
            Model.RegionGroupKey key = plan.GroupKey(u.Group);
            return lslices.At(new Model.ObjectRef(key.ObjectIndex, key.Instance), plan.LayerSet(w.Group)[w.GroupLayer].TopNm);
        }

        UnitSlot<WallUnitResult>[] slots = run.RunUnits(ctx =>
        {
            UnitRef u = plan.UnitOfSlot(ctx.Index);
            SliceUnitResult unit = regions[ctx.Index].Value!;
            int[] upperAt = plan.WindowSlots(u.Group, u.GroupLayer, 1);
            SliceUnitResult[] upper = SlotValues(regions, upperAt);
            PolygonSet? upperLslices = LslicesOf(u, upperAt);
            GeoWorkspace? ws = PoolWorkspaces ? pool.Rent() : null;
            try
            {
                // 下一层窗口逐区域取〔Lix `Layer.cpp`，按 LayerRegion〕：只合墙段顶取段下一层，其余取本单元层底之下一层。段底不同的区域分开算，各取自己那一份；兜底项取含第一个区域的那一份。
                WallUnitResult? result = null;
                foreach (long? bottom in Bottoms(unit, d => d.WallRunBottomNm, includeNone: true))
                {
                    int[] lowerSlots = bottom is long b ? plan.SlotsBelow(u.Group, b) : plan.WindowSlots(u.Group, u.GroupLayer, -1);
                    WallUnitResult part = RunUnit(unit, upper, SlotValues(regions, lowerSlots), viewFor, runMode, ws, ctx.Cancellation, fuzzy, null, upperLslices, LslicesOf(u, lowerSlots), run.Objects);
                    result = result is null ? part : Take(unit, result, part, d => d.WallRunBottomNm == bottom);
                }

                foreach (long? splitBottom in Bottoms(unit, d => d.WallSplitBottomNm, includeNone: false))
                {
                    // 分割墙粗段顶：按粗段高、以粗段下一层为悬垂参照再生成一次，只取粗类并入〔Lix `LayerRegion.cpp`〕。
                    int[] coarseAt = plan.SlotsBelow(u.Group, splitBottom!.Value);
                    WallUnitResult coarse = RunUnit(unit, upper, SlotValues(regions, coarseAt), viewFor, runMode, ws, ctx.Cancellation, fuzzy, splitBottom.Value, upperLslices, LslicesOf(u, coarseAt), run.Objects);
                    result = MergeCoarse(unit, result!, coarse, splitBottom.Value);
                }

                // 先判后报：本单元的动态兜底项只写旁路记录、不抛出，本单元照常产出完整结果；主原因码由 P5a 屏障之后报告（PostSliceStage）。
                foreach (PipelineFailureException f in result!.Fallbacks)
                {
                    ctx.RecordR1(f.Reasons[0]);
                }

                return result;
            }
            finally
            {
                if (ws is not null)
                {
                    pool.Return(ws);
                }
            }
        }, sliced?.Plan.Copies?.Slots<WallUnitResult>(static (shift, r) => shift.Move(r)), progressWeight: slot => SliceProgress.UnitWeight(regions[slot].Value)); // 进度按单元的轮廓复杂度

        // 接缝放置只读 P0、P4、P5：在后台先算，与 P6 重叠；P7 按同一输入取用（结果与当场计算相同）。
        Seams.SeamPlacer.StartEarly(regions, slots, scene, run.TryUpstream(StageIds.Slice, out Slicing.SliceStageOutput? p3) ? p3.Plan : null, run.Options.MaxDegreeOfParallelism, run.Options.Cancellation);
    }

    /// <summary>本单元各区域的段底（<paramref name="of"/>），按首次出现的次序去重；<paramref name="includeNone"/> 为 true 时 null（不在段顶）也算一种。</summary>
    private static List<long?> Bottoms(SliceUnitResult unit, Func<RegionDescriptor, long?> of, bool includeNone)
    {
        var list = new List<long?>();
        foreach (LayerRegion r in unit.Regions)
        {
            long? b = of(r.Descriptor);
            if ((b is not null || includeNone) && !list.Contains(b))
            {
                list.Add(b);
            }
        }

        if (includeNone && list.Count == 0)
        {
            list.Add(null); // 无区域的单元照旧算一次
        }

        return list;
    }

    /// <summary>满足 <paramref name="mine"/> 的区域取 <paramref name="part"/> 的结果，其余与兜底项沿用 <paramref name="main"/>。</summary>
    private static WallUnitResult Take(SliceUnitResult unit, WallUnitResult main, WallUnitResult part, Func<RegionDescriptor, bool> mine)
    {
        ReadOnlySpan<LayerRegion> regions = unit.Regions;
        var merged = new RegionWalls[regions.Length];
        for (int i = 0; i < regions.Length; i++)
        {
            merged[i] = mine(regions[i].Descriptor) ? part.Regions[i] : main.Regions[i];
        }

        return main.WithRegions(merged);
    }

    /// <summary>粗段底为 <paramref name="bottom"/> 的粗段顶区域：主算结果（已去粗类）并入粗段算出的粗类墙〔`LayerRegion.cpp`〕；其余区域取主算结果。</summary>
    private static WallUnitResult MergeCoarse(SliceUnitResult unit, WallUnitResult main, WallUnitResult coarse, long bottom)
    {
        ReadOnlySpan<LayerRegion> regions = unit.Regions;
        var merged = new RegionWalls[regions.Length];
        for (int i = 0; i < regions.Length; i++)
        {
            merged[i] = main.Regions[i];
            // 原版按去类之前的墙集合非空判；主算去类后可能为空，这里按粗段算（同截面）是否出墙判。
            if (regions[i].Descriptor.WallSplitBottomNm == bottom && regions[i].Descriptor.WallSplit is { } split && coarse.Regions[i].HasWalls)
            {
                merged[i] = merged[i].WithCoarseClass(coarse.Regions[i].WithoutWallClass(!split.CoarseIsOuter), split.CoarseIsOuter);
            }
        }

        // 粗段算的兜底并入（每码至多一条，主算已有者不重复）。
        var fallbacks = new List<PipelineFailureException>(main.Fallbacks);
        foreach (PipelineFailureException f in coarse.Fallbacks)
        {
            if (!fallbacks.Exists(m => m.Reasons[0].Key == f.Reasons[0].Key))
            {
                fallbacks.Add(f);
            }
        }

        return new WallUnitResult(merged) { Fallbacks = fallbacks };
    }

    private static SliceUnitResult[] SlotValues(UnitSlot<SliceUnitResult>[] regions, int[] slots)
    {
        var values = new SliceUnitResult[slots.Length];
        for (int i = 0; i < slots.Length; i++)
        {
            values[i] = regions[slots[i]].Value ?? throw new InvalidOperationException("window slot has no P4 result");
        }

        return values;
    }

    /// <summary>由 P4 槽位、相邻层槽位与按区域的配置视图计算本单元。<paramref name="upperSlots"/> 为同实例全部组在层 i+1 的 P4 槽位（不存在时为空列表），<paramref
    /// name="lowerSlots"/> 为层 i−1 的。</summary>
    public static WallUnitResult RunUnit(
        SliceUnitResult slot,
        IReadOnlyList<SliceUnitResult> upperSlots,
        IReadOnlyList<SliceUnitResult> lowerSlots,
        Func<RegionConfigRef, ConfigView> viewFor,
        GeoWorkspace? workspace,
        CancellationToken ct) =>
        RunUnit(slot, upperSlots, lowerSlots, viewFor, null, workspace, ct);

    /// <summary>同上；<paramref name="modeOverride"/> 非空时取代视图中的运行模式。<paramref name="fuzzy"/> 为绒毛皮的阶段级输入（为 null 时按无筏、原点 (0, 0)、无涂色）。</summary>
    internal static WallUnitResult RunUnit(
        SliceUnitResult slot,
        IReadOnlyList<SliceUnitResult> upperSlots,
        IReadOnlyList<SliceUnitResult> lowerSlots,
        Func<RegionConfigRef, ConfigView> viewFor,
        RunMode? modeOverride,
        GeoWorkspace? workspace,
        CancellationToken ct,
        Fuzzy.FuzzyStageInput? fuzzy = null,
        long? coarseBottom = null,
        PolygonSet? upperLslices = null,
        PolygonSet? lowerLslices = null,
        ObjectTable? objects = null)
    {
        bool coarsePass = coarseBottom is not null;
        ArgumentNullException.ThrowIfNull(slot);
        ArgumentNullException.ThrowIfNull(upperSlots);
        ArgumentNullException.ThrowIfNull(lowerSlots);
        ArgumentNullException.ThrowIfNull(viewFor);
        ReadOnlySpan<LayerRegion> regions = slot.Regions;

        var ps = new WallParameters[regions.Length];
        bool needUpper = false;
        bool needLower = false;
        for (int i = 0; i < regions.Length; i++)
        {
            // 粗段算按粗段高，主算按只合墙段高。
            long? height = coarsePass ? regions[i].Descriptor.WallSplit?.HeightNm ?? regions[i].Descriptor.WallRun?.HeightNm : regions[i].Descriptor.WallRun?.HeightNm;
            // 按模型对齐的实例旋转（沉孔桥固定检测方向用）：没有对象表时按 0。
            RegionDescriptor rd = regions[i].Descriptor;
            double rotation = objects is not null && rd.ObjectIndex.Value < objects.Objects.Length && rd.Instance.Value < objects[rd.ObjectIndex].Instances.Length
                ? objects[rd.ObjectIndex].Instances[rd.Instance.Value].ModelRotationRad
                : 0;
            ps[i] = WallConfig.Read(viewFor(rd.Config), rd, upperSlots.Count == 0, height, fuzzy?.RaftLayers(rd.ObjectIndex.Value) ?? 0, rotation); // 原版层号含筏
            if (modeOverride is RunMode m)
            {
                ps[i] = ps[i] with { Mode = m };
            }

            if (coarsePass)
            {
                ps[i] = ps[i] with { DeferBatch = 1 }; // 分割墙粗段算是另一次生墙
            }

            needUpper |= ps[i].OnlyOneWallTop;

            // 下一层窗口只供悬垂检测。
            needLower |= ps[i].DetectOverhang;
        }

        // 上 / 下层取原版 lslices（共用表；原版 upper_slices = upper_layer->lslices，lower_slices = printable_slices(lower_layer->lslices)〔LayerRegion.cpp〕）。
        // 没有给出时（测试图）按槽位求并。
        (EdgeTree? limitTree, PolygonSet? limitSet) = OverhangLimitOf(regions, ps, lowerSlots, lowerLslices, workspace, ct);
        var window = new AdjacentLayers(
            needUpper ? upperLslices ?? AdjacentLayerUnion.Upper(upperSlots, workspace, ct) : PolygonSet.Empty,
            needLower ? lowerLslices is { } ll ? AdjacentLayerUnion.Grow(ll, workspace, ct) : AdjacentLayerUnion.LowerGrown(lowerSlots, workspace, ct) : PolygonSet.Empty)
        {
            OverhangLimit = limitTree,
            OverhangLimitSet = limitSet,
            LowerUnion = LowerUnionForReverse(ps, lowerSlots, lowerLslices, workspace, ct),
            LowerXy = LowerXyForCounterbore(regions, ps, lowerSlots, lowerLslices, workspace, ct),
            LowerCompensated = LowerForTopSplit(regions, ps, lowerSlots, lowerLslices, workspace, ct),
            HasUpperLayer = upperSlots.Count > 0,
            UpperSameRegion = needUpper && upperSlots.Count > 0 && Array.Exists(ps, x => x.InterfaceShells && x.OnlyOneWallTop) ? UpperSameRegionOf(upperSlots, workspace, ct) : null,
        };

        // 绒毛皮（原版 group_region_by_fuzzify）：按区域求上下文；下层切片只在要用时求一次（与悬垂反向的 U⁻ 同一口径：下一层全部区域补偿前之并）。
        PolygonSet? lowerUnion = null;
        PolygonSet LowerUnion() => lowerUnion ??= lowerLslices ?? LowerUncompensated(lowerSlots, workspace, ct); // 原版 g.lower_slices
        for (int i = 0; i < regions.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (fuzzy is not null)
            {
                ps[i] = ps[i] with { FrameOrigin = fuzzy.FrameOrigin(regions[i].Descriptor.ObjectIndex.Value, regions[i].Descriptor.Instance.Value) };
            }

            if (Fuzzy.FuzzyWalls.Context(regions[i], i, ps[i], viewFor, fuzzy, LowerUnion) is { } fz)
            {
                // 有绒毛皮时间隙与变线宽墙区域的简化不取圆弧拟合的 0.2 倍〔Lix PerimeterGenerator.cpp〕。
                ps[i] = ps[i] with { Fuzzy = fz, GapSimplifyNm = fz.HasFuzzySkin ? Math.Max(ps[i].ResolutionNm, 100) : ps[i].GapSimplifyNm };
            }
        }

        return RunUnit(slot, window, region => ps[IndexOf(slot, region)], workspace, ct, coarseBottom);
    }

    /// <summary>界面壳：上一层的同区域截面（象脚之后的口径），按区域墙组的领头打印区域取（<see cref="Infill.PrintingRegions.Lead"/>）。</summary>
    private static Func<LayerRegion, PolygonSet> UpperSameRegionOf(IReadOnlyList<SliceUnitResult> upperSlots, GeoWorkspace? workspace, CancellationToken ct)
    {
        var geo = new Infill.InfillGeometry(workspace, ct);
        var regions = new List<LayerRegion>();
        foreach (SliceUnitResult u in upperSlots)
        {
            foreach (LayerRegion r in u.Regions)
            {
                regions.Add(r);
            }
        }

        Dictionary<Infill.PrintingRegionId, PolygonSet> slices = Infill.PrintingRegions.SlicesAt(geo, regions);
        return region => Infill.PrintingRegions.Get(slices, Infill.PrintingRegions.Lead(region));
    }

    /// <summary>由 P4 槽位与已求出的窗口计算本单元。全部区域算完后求出动态兜底项放进 <see cref="WallUnitResult.Fallbacks"/>，**不抛出、不分运行模式**（先判后报）。</summary>
    public static WallUnitResult RunUnit(
        SliceUnitResult slot,
        in AdjacentLayers window,
        Func<LayerRegion, WallParameters> parameters,
        GeoWorkspace? workspace,
        CancellationToken ct,
        long? coarseBottom = null)
    {
        ArgumentNullException.ThrowIfNull(slot);
        ArgumentNullException.ThrowIfNull(parameters);
        ReadOnlySpan<LayerRegion> regions = slot.Regions;
        var results = new RegionWalls[regions.Length];
        var checks = new List<(RegionDescriptor, RegionWalls, Int128)>();
        for (int i = 0; i < regions.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            LayerRegion region = regions[i];
            WallParameters p = parameters(region);
            // 界面壳：顶面单墙判顶的上层取本区域（墙组领头区域）的上层截面；最高层判定（HasUpperLayer）不变。
            AdjacentLayers w = p.InterfaceShells && window.HasUpperLayer && window.UpperSameRegion is { } same ? window with { UpperUnion = same(region) } : window;
            results[i] = WallGenerator.Compute(region.Compensated, region.Uncompensated, w, p, workspace, ct);
            if (coarseBottom is not null)
            {
                // 粗段算只供并入粗类墙（MergeCoarse），不标保留；并入的粗类墙以粗段下一层为参照，悬垂检测关时的兜底也按它判。
                if (region.Descriptor.WallSplitBottomNm == coarseBottom && region.Descriptor.WallSplit is not null && results[i].HasWalls)
                {
                    checks.Add((region.Descriptor, results[i], Int128.Zero));
                }

                continue;
            }

            if (region.Descriptor.WallRun is { Count: 0 })
            {
                // 只合墙段内非顶层：墙按段高生成只为求填充边界，墙线（含细墙、间隙填充、悬垂额外外墙）在段顶一次挤出〔Lix `LayerRegion.cpp`〕。
                results[i] = results[i].WithoutExtrusions();
            }

            if (region.Descriptor.WallSplit is { HeightNm: > 0 } split && results[i].HasWalls)
            {
                // 分割墙粗段内：粗类不随细节奏出，段顶另行生成〔Lix `LayerRegion.cpp`〕。去掉外墙类时外墙耗材照样计入本层〔`GCode/ToolOrdering.cpp`〕。
                results[i] = results[i].WithoutWallClass(split.CoarseIsOuter);
                if (split.CoarseIsOuter && region.Descriptor.Roles is { } r && r.Filaments.InnerWall != r.Filaments.OuterWall)
                {
                    results[i] = results[i].WithOuterFilamentReserved();
                }
            }

            // 墙圈分组：内墙用途展开的各组耗材同样计入，两个墙用途整串解析相同也标。
            if (p.Loops > 1 && region.Descriptor.Roles is { } roles && (roles.Filaments.InnerWall != roles.Filaments.OuterWall || roles.Rings is not null))
            {
                results[i] = results[i].WithInnerFilamentReserved();
            }
            checks.Add((region.Descriptor, results[i], Int128.Zero));
        }

        return new WallUnitResult(results) { Fallbacks = DynamicFallbacks(checks) };
    }

    /// <summary>动态兜底：按原因码字节序逐项在全部区域上判定，每码取第一个命中区域，返回尚未抛出的失败（每码至多一条）。不分运行模式。</summary>
    internal static IReadOnlyList<PipelineFailureException> DynamicFallbacks(IReadOnlyList<(RegionDescriptor Descriptor, RegionWalls Walls, Int128 DetectionOffArea2)> regions)
    {
        var found = new List<PipelineFailureException>();

        // 悬垂墙按原版分档降速、Overhang wall 与悬垂风扇出件（P5 切分、P8 按段写出），不回退。

        // detect_overhang_wall = 0 原版照切，只关掉悬垂分段、悬垂速度与额外墙〔Lix `PerimeterGenerator.cpp`〕；本引擎的墙已按不检测悬垂生成，不拒切。
        _ = regions;

        // 窄岛按 w_s 出较细外墙、其余岛 F₁ 不做开运算、细条两侧外墙压叠，照原版出件；细小特征报告保留为信息（RegionWalls.Thin），不回退。

        // 照原版出件，不回退：悬垂墙按原版分档降速（P5 切分、P8 按段写出）；detect_overhang_wall = 0 原版照切、只关掉悬垂分段 / 速度 / 额外墙〔Lix `PerimeterGenerator.cpp`〕；
        // 窄岛按 w_s 出较细外墙、细条两侧外墙压叠；部分顶面按拆分出件。细小特征与部分顶面报告保留为信息（RegionWalls.Thin、TopPartial）。

        return found;
    }

    /// <summary>Overhang wall 界线 L = U⁻_{k−1} ⊕ (n/2)，miter 限 3〔Lix `PerimeterGenerator.cpp`〕。首层、各区域都未开
    /// <c>detect_overhang_wall</c>、或喷嘴未读时为 null。下一层为空时 L 为空集（整圈都在区外）。</summary>
    private static (EdgeTree? Tree, PolygonSet? Set) OverhangLimitOf(ReadOnlySpan<LayerRegion> regions, WallParameters[] ps, IReadOnlyList<SliceUnitResult> lowerSlots, PolygonSet? lowerLslices, GeoWorkspace? workspace, CancellationToken ct)
    {
        long nozzle = 0;
        for (int i = 0; i < regions.Length; i++)
        {
            if (ps[i].DetectOverhang && regions[i].Descriptor.Layer.Index >= 1)
            {
                nozzle = Math.Max(nozzle, ps[i].NozzleNm);
            }
        }

        if (nozzle <= 0)
        {
            return (null, null);
        }

        PolygonSet lower = lowerLslices ?? LowerUncompensated(lowerSlots, workspace, ct); // 原版 offset(*lower_slices, nozzle/2)
        PolygonSet limit = PolygonSet.Empty;
        if (lower.Count > 0)
        {
            var ro = new RegionOptions { AssumeCanonical = true, Workspace = workspace, CancellationToken = ct };
            var oo = new OffsetOptions { Join = JoinKind.Miter, MiterLimit = 3.0, ArcTolerance = WallGenerator.ArcToleranceNm, Region = ro };
            limit = RegionOps.Offset(RingInput.FromSet(lower), nozzle / 2, oo);
        }

        return (new EdgeTree(limit), limit);
    }

    /// <summary>悬垂反向的陡悬垂判定要下一层之并：只在有区域开反向、开检测且为奇数层时求，否则空集。</summary>
    private static PolygonSet LowerUnionForReverse(WallParameters[] ps, IReadOnlyList<SliceUnitResult> lowerSlots, PolygonSet? lowerLslices, GeoWorkspace? workspace, CancellationToken ct)
    {
        bool need = false;
        foreach (WallParameters p in ps)
        {
            need |= p.OverhangReverse && p.DetectOverhang && p.LayerId % 2 == 1; // 原版 layer_id 含筏
        }

        return need ? lowerLslices ?? LowerUncompensated(lowerSlots, workspace, ct) : PolygonSet.Empty; // 原版 lower_slices
    }

    /// <summary>下一层全部区域补偿前区域之并。</summary>
    private static PolygonSet LowerUncompensated(IReadOnlyList<SliceUnitResult> lowerSlots, GeoWorkspace? workspace, CancellationToken ct)
    {
        var sets = new List<PolygonSet>();
        foreach (SliceUnitResult s in lowerSlots)
        {
            foreach (LayerRegion r in s.Regions)
            {
                sets.Add(r.Uncompensated);
            }
        }

        return AdjacentLayerUnion.UnionOf(sets, workspace, ct);
    }

    /// <summary>
    /// 顶面单墙拆分的 U⁻：有区域可能拆分（<see cref="WallParameters.TopSplitEnabled"/>）、非首层且有下一层槽位时，
    /// 取下一层全部区域补偿后区域之并（与 U⁺ 同一口径）；否则 null（B = ∅）。
    /// </summary>
    private static PolygonSet? LowerForTopSplit(ReadOnlySpan<LayerRegion> regions, WallParameters[] ps, IReadOnlyList<SliceUnitResult> lowerSlots, PolygonSet? lowerLslices, GeoWorkspace? workspace, CancellationToken ct)
    {
        bool need = false;
        for (int i = 0; i < regions.Length; i++)
        {
            need |= ps[i].TopSplitEnabled && regions[i].Descriptor.Layer.Index >= 1;
        }

        return need && lowerSlots.Count > 0 ? lowerLslices ?? AdjacentLayerUnion.Upper(lowerSlots, workspace, ct) : null; // 原版 lower_slices
    }

    /// <summary>沉孔桥的下一层截面：只在有区域开 <c>counterbore_hole_bridging</c> 且非首层时求下一层全部区域 R^xy 之并，否则空集。</summary>
    private static PolygonSet LowerXyForCounterbore(ReadOnlySpan<LayerRegion> regions, WallParameters[] ps, IReadOnlyList<SliceUnitResult> lowerSlots, PolygonSet? lowerLslices, GeoWorkspace? workspace, CancellationToken ct)
    {
        bool need = false;
        for (int i = 0; i < regions.Length; i++)
        {
            need |= ps[i].Counterbore != CounterboreMode.None && regions[i].Descriptor.Layer.Index >= 1;
        }

        if (!need)
        {
            return PolygonSet.Empty;
        }

        if (lowerLslices is not null)
        {
            return lowerLslices; // 原版 lower_slices
        }

        var sets = new List<PolygonSet>();
        foreach (SliceUnitResult s in lowerSlots)
        {
            foreach (LayerRegion r in s.Regions)
            {
                sets.Add(r.XyCompensated);
            }
        }

        return AdjacentLayerUnion.UnionOf(sets, workspace, ct);
    }

    private static int IndexOf(SliceUnitResult slot, LayerRegion region)
    {
        ReadOnlySpan<LayerRegion> rs = slot.Regions;
        for (int i = 0; i < rs.Length; i++)
        {
            if (ReferenceEquals(rs[i], region))
            {
                return i;
            }
        }

        throw new ArgumentException("region not in slot", nameof(region));
    }
}

/// <summary>相邻层窗口的求并。与 P6 共用，保证 P5、P6 用的 U⁺ 逐字节相同。</summary>
public static class AdjacentLayerUnion
{
    /// <summary>U⁺：各槽位全部区域的补偿后区域之并。</summary>
    public static PolygonSet Upper(IReadOnlyList<SliceUnitResult> slots, GeoWorkspace? workspace, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(slots);
        var sets = new List<PolygonSet>();
        foreach (SliceUnitResult s in slots)
        {
            foreach (LayerRegion r in s.Regions)
            {
                sets.Add(r.Compensated);
            }
        }

        return UnionOf(sets, workspace, ct);
    }

    /// <summary>U⁻ ⊕ τ：各槽位全部区域的未补偿区域之并，再 round 外扩 τ = 100 nm（圆弧容差 1000 nm）。</summary>
    public static PolygonSet LowerGrown(IReadOnlyList<SliceUnitResult> slots, GeoWorkspace? workspace, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(slots);
        var sets = new List<PolygonSet>();
        foreach (SliceUnitResult s in slots)
        {
            foreach (LayerRegion r in s.Regions)
            {
                sets.Add(r.Uncompensated);
            }
        }

        return Grow(UnionOf(sets, workspace, ct), workspace, ct);
    }

    /// <summary>U ⊕ τ（已求并的未补偿区域）。</summary>
    public static PolygonSet Grow(PolygonSet lowerUnion, GeoWorkspace? workspace, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(lowerUnion);
        if (lowerUnion.Count == 0)
        {
            return PolygonSet.Empty;
        }

        var ro = new RegionOptions { AssumeCanonical = true, Workspace = workspace, CancellationToken = ct };
        var oo = new OffsetOptions { Join = JoinKind.Round, ArcTolerance = WallGenerator.ArcToleranceNm, Region = ro };
        return RegionOps.Offset(RingInput.FromSet(lowerUnion), WallGenerator.OverhangTauNm, oo);
    }

    /// <summary>求并；只有一个非空集合时直接取它本身（幂等，与求并逐字节相同）。</summary>
    public static PolygonSet UnionOf(IReadOnlyList<PolygonSet> sets, GeoWorkspace? workspace, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sets);
        PolygonSet? single = null;
        int nonEmpty = 0;
        var rings = new List<Point2[]>();
        foreach (PolygonSet s in sets)
        {
            if (s.Count == 0)
            {
                continue;
            }

            nonEmpty++;
            single = s;
            for (int i = 0; i < s.Count; i++)
            {
                Polygon p = s[i];
                rings.Add(p.Outer.ToArray());
                for (int h = 0; h < p.HoleCount; h++)
                {
                    rings.Add(p.Hole(h).ToArray());
                }
            }
        }

        if (nonEmpty == 0)
        {
            return PolygonSet.Empty;
        }

        if (nonEmpty == 1)
        {
            return single!;
        }

        var ro = new RegionOptions { Workspace = workspace, CancellationToken = ct };
        return RegionOps.Union(RingInput.FromRings(rings), FillRule.NonZero, ro);
    }
}
