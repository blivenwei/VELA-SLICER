using System;
using System.Collections.Generic;
using System.Linq;
using SlicerNet.Core.Config;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Pipeline;
using SlicerNet.Core.Pipeline.Stages;
using SlicerNet.Core.Pipeline.Warnings;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.Support;

/// <summary>支撑的警告码。</summary>
public static class SupportWarnings
{
    /// <summary>有支撑增强零件但支撑未生效：增强体不起作用、不切片、不打印。照原版只告警〔Lix Print.cpp〕。</summary>
    public static readonly WarningCode EnforcersIgnored = new("W-SUP-001", StageIds.Support, "S-SUP-001 3.2.6a");

    /// <summary>因舍点、删除（S4 舍尖端与删枝）而未获支撑的悬垂，附层号与面积（只进 warnings.json）。</summary>
    public static readonly WarningCode OverhangUnsupported = new("W-SUP-OVERHANG-UNSUPPORTED", StageIds.Support, "S-SUP-002 3.3");

    /// <summary>有机树 Clipper1 兼容通道的库异常、该次运算改走现有内核（输出可能因此变化），附层号、运算与次数；不静默。</summary>
    public static readonly WarningCode KernelFallback = new("W-SUP-002", StageIds.Support, "S-SUP-002 3.3");

    /// <summary>支撑或界面跟随当前耗材（为 0）、不限定喷嘴直径，而各头喷嘴直径不同：支撑可能由不同喷嘴打出，线宽按 0 号头。
    /// 照原版只告警〔Lix Print.cpp〕。全任务只发一次。</summary>
    public static readonly WarningCode MixedNozzles = new("W-SUP-003", StageIds.Support, "S-SUP-001 3.7.5");

    /// <summary>支撑基体写法不适用于本支撑样式，改按直线（rectilinear）出线：有机树或普通支撑选 lightning、普通支撑选 hollow。
    /// 照原版只告警〔Lix Print.cpp〕。每个支撑生效的视图一次。</summary>
    public static readonly WarningCode BasePatternFallback = new("W-SUP-004", StageIds.Support, "S-SUP-001 3.4.11");

    public static readonly WarningCode[] All = [EnforcersIgnored, OverhangUnsupported, KernelFallback, MixedNozzles, BasePatternFallback];
}

/// <summary>
/// P6s 支撑阶段（阶段 62）。全局、一个工作单元；数据边 P0、P3、P4、P5a，发布 <see cref="SupportPlan"/>（PB 读取：原版 brim 在支撑之后〔Lix Brim.cpp〕）。
/// 支撑生效的作业到达本阶段而 P2 门槛未拦下（两处判法不一致的缺陷）时以内部错误结束（70），不输出无支撑的 G-code（红线）。
/// 悬垂检测 <see cref="OverhangDetection"/> 经内部入口 <see cref="DetectOverhangs"/> 调用，本阶段体不调用；不开支撑而有增强零件时发 <c>W-SUP-001</c>。
/// </summary>
internal sealed class SupportStage : StageBody
{
    internal const bool GenerationReleased = true;

    internal static bool OrganicLive => GenerationReleased;

    internal static readonly string[] Keys = ["enable_support", "enforce_support_layers", "raft_layers"];

    private readonly IReadOnlyList<ConfigView> _views;
    private readonly SupportInputs _inputs;

    internal ConfigView? GenerationView { get; init; }

    /// <summary>S6：P7t 同一声明的视图（塔上界与换刀设置，与 P2 塔预查同一口径，S3 外部障碍）。</summary>
    internal ConfigView? TowerView { get; init; }

    /// <summary>
    /// 物体所在区域配置表项不是表项 0 时该表项的视图（键为物体序号）：<see cref="GenerationView"/> 同一声明的视图只读物体 brim 两项
    /// （<see cref="SupportConfig.BrimZone"/>），<see cref="TowerView"/> 同一声明的视图只读物体 brim 估计四项。为空时全部物体取全局值。
    /// </summary>
    internal IReadOnlyDictionary<int, ConfigView>? ObjectGenerationViews { get; init; }

    /// <summary>见 <see cref="ObjectGenerationViews"/>。</summary>
    internal IReadOnlyDictionary<int, ConfigView>? TowerObjectViews { get; init; }

    /// <summary>S6：逻辑耗材 → 头。</summary>
    internal FilamentMap? Filaments { get; init; }

    /// <summary>S6：P5 同一声明的按区域视图（普通 / 经典树支撑的出线与悬空复判）。</summary>
    internal Func<RegionConfigRef, ConfigView>? WallViews { get; init; }

    /// <summary>普通支撑：P6 同一声明的按区域视图（区域顶面的顶壳层数、厚桥线径）。</summary>
    internal Func<RegionConfigRef, ConfigView>? InfillViews { get; init; }

    // 本次有机树生成给续切的提示：所用的 P2 塔上界与先用门槛。只在有机树生成成功发布后给出。
    private SupportReuseHint? _reuseHint;

    internal sealed record SupportReuseHint(ToolChange.RectNm? TowerEdge, ReuseGate Gate);

    /// <summary>
    /// 先用门槛的半径表：各离顶层数处的枝半径、各层的推荐最小半径（扩底）取全部有机树设置之大者，xy 取各设置之大者。
    /// 层 L 的门槛距离 G(L) = 1.25·(max(r(离顶层数), r_min(L)) + xy) + 5 mm，离顶层数取该实例支撑最高层减 L（该层枝半径的上界）。
    /// </summary>
    internal sealed class ReuseGate(long[] radiusByDtt, long[] minRadiusByLayer, long xyNm)
    {
        internal long At(int topLayer, int layer)
        {
            int dtt = Math.Clamp(topLayer - layer, 0, radiusByDtt.Length - 1);
            long r = radiusByDtt[dtt];
            if (layer >= 0 && layer < minRadiusByLayer.Length)
            {
                r = Math.Max(r, minRadiusByLayer[layer]);
            }

            return (long)(1.25 * (r + xyNm)) + 5_000_000;
        }
    }

    internal override object? ReuseHint => _reuseHint;

    /// <summary><see cref="TowerView"/>、<see cref="TowerObjectViews"/> 不记读键（<c>M4StageBodies</c>），由这里代为比较：<see cref="Generate"/> 只经 <see cref="SupportTowerReads.Read"/> 用它们。支撑不生效时不读，为 null。</summary>
    internal override object? ValueReads(PipelineRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        if (!HeavyWhenStartedEarly || GenerationView is not { } view || TowerView is not { } tower)
        {
            return null;
        }

        ObjectTable objects = run.Objects ?? throw new InvalidOperationException("object table not available at the support stage");
        long first = SupportConfigLength(view, "initial_layer_print_height");
        long layer = Pipeline.Stages.SupportAndPreSliceStage.TowerLayerNm(objects, _inputs.ObjectLayers, SupportConfigLength(view, "layer_height"));
        return SupportTowerReads.Read(tower, _inputs.UsedFilamentsAll, objects, first, layer, TowerObjectViews);
    }

    internal static readonly System.Threading.AsyncLocal<Action<string>?> ReuseGateProbe = new();

    /// <summary>
    /// 先用门槛：上一次是有机树，且它的支撑各层各区域离旧、新两个 P2 塔上界（外扩塔间隙）都不近于该层的门槛距离 G(L)
    /// （区域与外扩后的矩形不相交：逐边与矩形求交，再看矩形中心是否在区域内）。只决定先不先用，结果由核对保证；读不出塔上界等任何异常都按否。
    /// </summary>
    internal override bool MayReuseOutput(PipelineRun run, object previous, object hint)
    {
        ArgumentNullException.ThrowIfNull(run);
        if (hint is not SupportReuseHint h || previous is not SupportPlan plan || GenerationView is not { } view || TowerView is not { } tower)
        {
            ReuseGateProbe.Value?.Invoke("no-hint");
            return false;
        }

        try
        {
            ObjectTable objects = run.Objects ?? throw new InvalidOperationException("object table not available at the support stage");
            long first = SupportConfigLength(view, "initial_layer_print_height");
            long layer = Pipeline.Stages.SupportAndPreSliceStage.TowerLayerNm(objects, _inputs.ObjectLayers, SupportConfigLength(view, "layer_height"));
            ToolChange.RectNm? edge = TowerPreCheck.EdgeUpperBoundOrNull(tower, _inputs.UsedFilamentsAll, objects, first, layer);
            foreach (InstanceSupport s in plan.Instances)
            {
                int top = 0;
                foreach (SupportLayer l in s.Layers)
                {
                    top = Math.Max(top, l.ObjectLayer);
                }

                foreach (SupportLayer l in s.Layers)
                {
                    long reach = ToolChange.TowerChecks.TowerClearanceNm + h.Gate.At(top, l.ObjectLayer);
                    foreach (SupportArea a in l.Areas)
                    {
                        if (Near(a.Region, h.TowerEdge, reach) || Near(a.Region, edge, reach))
                        {
                            ReuseGateProbe.Value?.Invoke("near layer " + l.ObjectLayer.ToString(System.Globalization.CultureInfo.InvariantCulture));
                            return false;
                        }
                    }
                }
            }

            ReuseGateProbe.Value?.Invoke("pass");
            return true;
        }
#pragma warning disable CA1031 // 门槛只决定先不先用：读不出时按否，照现行在本位置重算（错误由阶段体在原位照常报出）。
        catch (Exception)
#pragma warning restore CA1031
        {
            ReuseGateProbe.Value?.Invoke("error");
            return false;
        }
    }

    private static bool Near(PolygonSet region, ToolChange.RectNm? tower, long reach)
    {
        if (tower is not ToolChange.RectNm t || region.Count == 0)
        {
            return false;
        }

        long x0 = t.MinX - reach, y0 = t.MinY - reach, x1 = t.MaxX + reach, y1 = t.MaxY + reach;
        for (int i = 0; i < region.Count; i++)
        {
            Polygon p = region[i];
            if (RingNear(p.Outer, x0, y0, x1, y1))
            {
                return true;
            }

            for (int h = 0; h < p.HoleCount; h++)
            {
                if (RingNear(p.Hole(h), x0, y0, x1, y1))
                {
                    return true;
                }
            }
        }

        // 矩形整个落在区域内部（不与任何边相交）：看矩形中心。
        return TreeGeometry.Contains(region, new Point2(x0 + ((x1 - x0) / 2), y0 + ((y1 - y0) / 2)));
    }

    private static bool RingNear(ReadOnlySpan<Point2> ring, long x0, long y0, long x1, long y1)
    {
        for (int i = 0; i < ring.Length; i++)
        {
            Point2 a = ring[i], b = ring[(i + 1) % ring.Length];
            if (Math.Max(a.X, b.X) < x0 || Math.Min(a.X, b.X) > x1 || Math.Max(a.Y, b.Y) < y0 || Math.Min(a.Y, b.Y) > y1)
            {
                continue;
            }

            double t0 = 0, t1 = 1, dx = b.X - a.X, dy = b.Y - a.Y;
            if (Clip(-dx, a.X - x0, ref t0, ref t1) && Clip(dx, x1 - a.X, ref t0, ref t1) && Clip(-dy, a.Y - y0, ref t0, ref t1) && Clip(dy, y1 - a.Y, ref t0, ref t1))
            {
                return true;
            }
        }

        return false;

        static bool Clip(double p, double q, ref double t0, ref double t1)
        {
            if (p == 0)
            {
                return q >= 0;
            }

            double r = q / p;
            if (p < 0)
            {
                if (r > t1)
                {
                    return false;
                }

                t0 = Math.Max(t0, r);
            }
            else
            {
                if (r < t0)
                {
                    return false;
                }

                t1 = Math.Min(t1, r);
            }

            return true;
        }
    }

    private static ReuseGate ReuseGateOf(SliceStageOutput p3, IEnumerable<OrganicSupport.ObjectSettings?> all)
    {
        int layers = 1;
        LayerPlan plan = p3.Plan.Layers;
        for (int r = 0; r < plan.GroupCount; r++)
        {
            layers = Math.Max(layers, plan.LayerSet(new RegionGroupId(r)).Count);
        }

        var radius = new long[layers + 1];
        var minRadius = new long[layers + 1];
        long xy = 0;
        foreach (OrganicSupport.ObjectSettings? os in all)
        {
            if (os?.Support.Tree is { } tree)
            {
                for (int d = 0; d <= layers; d++)
                {
                    radius[d] = Math.Max(radius[d], tree.Radius(d));
                    minRadius[d] = Math.Max(minRadius[d], tree.RecommendedMinRadius(d));
                }

                xy = Math.Max(xy, tree.XyNm);
            }
        }

        return new ReuseGate(radius, minRadius, xy);
    }

    /// <param name="views">按区域配置表各项的视图（表项 0 为运行配置），声明见 <see cref="Declaration"/>。</param>
    /// <param name="inputs">P2 的模型特征输入（增强零件、涂色）。</param>
    internal SupportStage(IReadOnlyList<ConfigView> views, SupportInputs inputs)
        : base(StageIds.Support)
    {
        ArgumentNullException.ThrowIfNull(views);
        ArgumentNullException.ThrowIfNull(inputs);
        _views = views;
        _inputs = inputs;
    }

    public static ConfigReadDeclaration Declaration(ConfirmedDimensions dims)
    {
        ArgumentNullException.ThrowIfNull(dims);
        var keys = new List<(string, ConfigAccess)>();
        foreach (string k in OrganicLive ? SupportConfig.GenerationKeys() : Keys)
        {
            keys.Add((k, k == BedPolygon.Key ? ConfigAccess.Typed : ConfigAccess.Text));
        }

        return ConfigReadDeclaration.Create(StageRegistry.M4[StageIds.Support].Name, keys, [], dims);
    }

    /// <summary>有任一视图支撑生效才算有计算量；不生效时只告警、发布空计划，前台不必让核。与 <see cref="Execute"/> 同一判定。</summary>
    internal override bool HeavyWhenStartedEarly
    {
        get
        {
            foreach (ConfigView view in _views)
            {
                if (SlicingSupportRules.SupportActive(view, _inputs))
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// 有机树不读 P6，可不等 P6 提前起跑；任一视图支撑生效且为普通支撑（grid）或经典树时要等 P6（底桥填充面；经典树的避让读顶底实心与厚桥区）。只影响调度。
    /// </summary>
    internal override bool CanStartEarlyWithout(int upstreamStageId)
    {
        if (upstreamStageId != StageIds.Infill)
        {
            return false;
        }

        return !AnyNormal() && !AnyTreeBridgeRemoval() && (TestStartEarlyWithRaft.Value || !AnyRaft());
    }

    internal static readonly System.Threading.AsyncLocal<bool> TestStartEarlyWithRaft = new();

    /// <summary>
    /// 任一视图支撑生效且 <c>raft_layers</c> &gt; 0（读不出按是）：有机树带筏要把间隙层并入输出层表（<see cref="PipelineRun.ReplaceOutputLayers"/>），
    /// 提前起跑的 P6s 不能替换，不提前，照单线程在 P6s 原位生成。各头独立层高的替换无法在起跑前判定，由替换接口在后台拒绝、原位重跑兜住。
    /// </summary>
    private bool AnyRaft()
    {
        foreach (ConfigView view in _views)
        {
            if (SlicingSupportRules.SupportActive(view, _inputs) && view.GetInt("raft_layers") is not { IsOk: true, Value: <= 0 })
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>任一视图支撑生效且 <c>max_bridge_length</c> &gt; 0：树类去桥读 P5 墙线与 P6 底桥面，不提前起跑。读不出按否（P2 已判）。</summary>
    private bool AnyTreeBridgeRemoval()
    {
        foreach (ConfigView view in _views)
        {
            ConfigRead<string> t = view.GetText("max_bridge_length");
            if (SlicingSupportRules.SupportActive(view, _inputs) && t.IsOk
                && SupportRuleEval.TryPlainNumber("max_bridge_length", SupportRuleEval.Elements(t.Value)[0].Trim(), out double v) && v > 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 任一视图支撑生效且为普通支撑（grid）或经典树：P6s 走普通 / 经典树生成器、读 P6。<see cref="Generate"/> 的分流与 <see cref="CanStartEarlyWithout"/> 同一判定，
    /// 提前起跑的 P6s 不会读 P6（读快照外产物直接抛错）。同盘有机树与普通支撑混用时各生成器分管自己的物体（D-SUP-012）。
    /// </summary>
    private bool AnyNormal()
    {
        foreach (ConfigView view in _views)
        {
            if (SlicingSupportRules.SupportActive(view, _inputs) && (SlicingSupportRules.ResolvesGrid(view, _inputs) || SlicingSupportRules.ResolvesClassic(view, _inputs) || SlicingSupportRules.OrganicRaftOnly(view, _inputs)))
            {
                return true;
            }
        }

        return false;
    }

    public override void Execute(PipelineRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        _reuseHint = null;
        foreach (ConfigView view in _views)
        {
            if (SlicingSupportRules.SupportActive(view, _inputs))
            {
                Generate(run);
                return;
            }
        }

        // 支撑未生效而有增强零件或涂装强制面：照原版只告警（W-SUP-001）。类型未知的零件也计入 HasSupportEnforcers，但已由 P2 判 UNKNOWN_PART_TYPE，到不了这里。
        if (_inputs.HasSupportEnforcers || HasPaintedEnforcers(run.Upstream<SliceStageOutput>(StageIds.Slice).Plan.Scene))
        {
            run.StageWarnings.Warn(SupportWarnings.EnforcersIgnored, default, Messages.MessageTable.Text("W-SUP-001.global"));
        }

        run.Publish(SupportPlan.Empty);
    }

    /// <summary>支撑生效时的生成：组装设置 → 整盘有机树 → <c>W-SUP-OVERHANG-UNSUPPORTED</c> → 发布支撑计划。</summary>
    private void Generate(PipelineRun run)
    {
        ConfigView view = GenerationView ?? throw new InvalidOperationException("P6s generation view not wired (D-SUP-001 S6)");
        ConfigView tower = TowerView ?? throw new InvalidOperationException("P6s tower view not wired (D-SUP-001 S6)");
        FilamentMap map = Filaments ?? throw new InvalidOperationException("P6s filament map not wired (D-SUP-001 S6)");
        Func<RegionConfigRef, ConfigView> walls = WallViews ?? throw new InvalidOperationException("P6s wall views not wired (D-SUP-001 S6)");
        SliceStageOutput p3 = run.Upstream<SliceStageOutput>(StageIds.Slice);
        UnitSlot<SliceUnitResult>[] p4 = run.Upstream<UnitSlot<SliceUnitResult>[]>(StageIds.Regions);
        ObjectTable objects = run.Objects ?? throw new InvalidOperationException("object table not available at the support stage");
        var parallel = new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = run.Options.MaxDegreeOfParallelism, CancellationToken = run.Options.Cancellation };

        bool customLayering = SlicingSupportRules.HasCustomLayering(_inputs);
        // 全局视图上支撑不生效时（只有某些物体打开），全局设置不建：不生效的物体不生成支撑，也不读它的支撑键。
        // 任一视图支撑生效且为 normal(auto) + grid 时走普通生成器（不建有机树设置）；全局视图只在有物体沿用它（没有覆盖视图）时计入。
        // 分流为普通支撑时 AnyNormal 必为真（提前起跑判定的子集），提前起跑的 P6s 不会走普通生成器。
        IReadOnlyDictionary<int, ConfigView> overrides = ObjectGenerationViews ?? new Dictionary<int, ConfigView>();
        bool inherits = false;
        for (int o = 0; o < objects.Objects.Length; o++)
        {
            inherits |= !overrides.ContainsKey(o);
        }

        bool IsNormal(ConfigView v) => SlicingSupportRules.SupportActive(v, _inputs) && (SlicingSupportRules.ResolvesGrid(v, _inputs) || SlicingSupportRules.OrganicRaftOnly(v, _inputs)); // 有机树只筏同走普通生成器
        bool normal = inherits && IsNormal(view);
        foreach (ConfigView ov in overrides.Values)
        {
            normal |= IsNormal(ov);
        }

        normal &= AnyNormal();

        // 经典树：不为普通支撑、且任一所用视图解析为 tree_slim / tree_strong / tree_hybrid 时走经典树生成器（同盘物体分属多个生成器时见下面的混用分支，D-SUP-012）。
        bool IsClassic(ConfigView v) => SlicingSupportRules.SupportActive(v, _inputs) && SlicingSupportRules.ResolvesClassic(v, _inputs);
        bool classic = !normal && inherits && IsClassic(view);
        foreach (ConfigView ov in overrides.Values)
        {
            classic |= !normal && IsClassic(ov);
        }

        classic &= AnyNormal();
        bool globalActive = inherits && SlicingSupportRules.SupportActive(view, _inputs);
        WarnBasePatternFallback(run, globalActive ? view : null, overrides);

        ConfigRead<Point2[]?> bedRead = BedPolygon.Read(view, out string _);
        if (!bedRead.IsOk || bedRead.Value is not Point2[] bed || bed.Length < 3)
        {
            throw new PipelineFailureException("printable_area cannot be read; support cannot stay on the bed (S-SUP-002 6.1)");
        }

        // 停靠区界线按生效机型档案（热床坐标）。档案缺该键时 P2 已判 MACHINE_PROFILE_MISSING。
        long dock = _inputs.MachineDockZoneYMinNm
            ?? throw new PipelineFailureException("machine profile has no toolchange.dock_zone_y_min_mm; P2 should have rejected the job (MACHINE_PROFILE_MISSING; S-SUP-002 3.2.2)");

        long first = SupportConfigLength(view, "initial_layer_print_height");
        // 塔上界按各物体的最小层高估（与 P2 预查同一函数）。
        long layer = Pipeline.Stages.SupportAndPreSliceStage.TowerLayerNm(objects, _inputs.ObjectLayers, SupportConfigLength(view, "layer_height"));
        var env = new ModelVolumeEnvironment(bed, dock, SupportTowerReads.Read(tower, _inputs.UsedFilamentsAll, objects, first, layer, TowerObjectViews), objects);
        // 同盘物体分属不同生成器（如全局有机树、某些物体覆盖为普通支撑）：原版逐物体按本物体的 support_type / 样式选生成器〔Lix 3bd21e04、上游 2.5.2 PrintObject.cpp
        // generate_support_material → SupportMaterial / TreeSupport::generate〕。各生成器只管自己的物体，结果并成一张支撑计划（D-SUP-012）。
        SupportPass? PassOf(ConfigView v) =>
            !SlicingSupportRules.SupportActive(v, _inputs) ? null : IsNormal(v) ? SupportPass.Normal : IsClassic(v) ? SupportPass.Classic : SupportPass.Organic;
        var passOf = new SupportPass?[objects.Objects.Length];
        var passes = new SortedSet<SupportPass>();
        for (int o = 0; o < passOf.Length; o++)
        {
            passOf[o] = PassOf(overrides.TryGetValue(o, out ConfigView? own) ? own : view);
            if (passOf[o] is SupportPass k)
            {
                passes.Add(k);
            }
        }

        if (passes.Count > 1)
        {
            if (!AnyNormal())
            {
                throw new InvalidOperationException("mixed support generators without a normal / classic view; P6s may have started early (D-SUP-012)");
            }

            var parts = new List<(SupportPlan Plan, HashSet<int> Owned, bool Global)>();
            foreach (SupportPass pass in passes)
            {
                // 支撑不生效的物体归第一趟（只为增强件告警一次），其余物体各归本生成器。
                bool firstPass = parts.Count == 0;
                var owned = new HashSet<int>();
                for (int o = 0; o < passOf.Length; o++)
                {
                    if (passOf[o] == pass || (firstPass && passOf[o] is null))
                    {
                        owned.Add(o);
                    }
                }

                bool global = globalActive && PassOf(view) == pass;
                SupportPlan part = pass switch
                {
                    SupportPass.Normal => GenerateNormal(run, view, tower, map, walls, p3, p4, objects, env, customLayering, global, overrides, parallel, owned),
                    SupportPass.Classic => GenerateClassic(run, view, tower, map, walls, p3, p4, objects, env, bed, customLayering, global, overrides, parallel, owned),
                    _ => GenerateOrganic(run, view, tower, map, walls, p3, p4, objects, env, customLayering, global, overrides, parallel, owned),
                };
                parts.Add((part, owned, global));
            }

            _reuseHint = null; // 混用时不复用（挪塔后整段重算）
            run.Publish(MergePlans(parts, objects.Objects.Length));
            return;
        }

        if (normal)
        {
            run.Publish(GenerateNormal(run, view, tower, map, walls, p3, p4, objects, env, customLayering, globalActive, overrides, parallel));
            return;
        }

        if (classic)
        {
            run.Publish(GenerateClassic(run, view, tower, map, walls, p3, p4, objects, env, bed, customLayering, globalActive, overrides, parallel));
            return;
        }

        run.Publish(GenerateOrganic(run, view, tower, map, walls, p3, p4, objects, env, customLayering, globalActive, overrides, parallel));
    }

    /// <summary>有机树的整盘生成（物体在 <paramref name="owned"/> 之外的不生成，null 为全部物体）。</summary>
    private SupportPlan GenerateOrganic(
        PipelineRun run, ConfigView view, ConfigView tower, FilamentMap map, Func<RegionConfigRef, ConfigView> walls, SliceStageOutput p3,
        UnitSlot<SliceUnitResult>[] p4, ObjectTable objects, ModelVolumeEnvironment env, bool customLayering, bool globalActive,
        IReadOnlyDictionary<int, ConfigView> overrides, System.Threading.Tasks.ParallelOptions parallel, HashSet<int>? owned = null)
    {
        OrganicSupport.ObjectSettings? settings = globalActive ? SupportConfig.Build(view, map, _inputs.UsedFilamentsAll, customLayering) : null;

        // 支撑设置按物体取：原版每个物体用本物体的配置生成支撑〔Lix PrintObject.cpp、TreeSupport3D.cpp〕，物体 brim 区也按本物体〔Lix SupportCommon.cpp〕。
        // 物体所在表项不是表项 0 时用该表项的视图；本物体支撑不生效时为 null，不生成。复用组只在同一物体内，外部障碍仍全盘共用。
        var perObject = new Dictionary<int, OrganicSupport.ObjectSettings?>();
        var interfaceRules = new Dictionary<int, SupportInterfaceRule>();
        foreach (KeyValuePair<int, ConfigView> ov in overrides)
        {
            bool active = SlicingSupportRules.SupportActive(ov.Value, _inputs) && Owns(owned, ov.Key);
            OrganicSupport.ObjectSettings? own = active ? SupportConfig.Build(ov.Value, map, _inputs.UsedFilamentsAll, customLayering, view) : null;
            perObject[ov.Key] = own;
            if (own is not null)
            {
                interfaceRules[ov.Key] = new SupportInterfaceRule(NotForBody(ov.Value), own.Support.InterfaceFilamentId, Restriction(ov.Value, map), own.Paths?.SmallByHead,
                    BasePick(ov.Value, own.Support.InterfaceFilamentId, _inputs.UsedFilamentsAll));
            }
        }

        OrganicSupport.ObjectSettings? SettingsOf(ObjectIndex o) => perObject.TryGetValue(o.Value, out OrganicSupport.ObjectSettings? s) ? s : settings;
        WarnMixedNozzles(run, settings is not null ? view : null, overrides, perObject);

        // 支撑未生效的物体带增强零件或涂装强制面：照原版逐物体告警（W-SUP-001）；全部物体都不生效时由 Execute 照旧告警一次。
        var ignored = new SortedSet<int>();
        foreach (PreparedPart p in p3.Plan.Scene.Parts)
        {
            if ((p.Kind == ScenePartKind.SupportEnforcer || HasPaintedEnforcer(p3.Plan.Scene, p)) && SettingsOf(p.ObjectIndex) is null && Owns(owned, p.ObjectIndex.Value))
            {
                ignored.Add(p.ObjectIndex.Value);
            }
        }

        foreach (int o in ignored)
        {
            run.StageWarnings.Warn(SupportWarnings.EnforcersIgnored, new WarningLocation(new ObjectIndex(o)), Messages.MessageTable.Text("W-SUP-001.object"));
        }

        // 去桥（max_bridge_length > 0）读 P5 墙线与 P6 底桥面。只在有去桥时读（无去桥的有机树可在 P6 运行时提前起跑，读快照外产物会抛错）。
        NormalSupport.Upstream? organicUp = AnyTreeBridgeRemoval()
            ? new NormalSupport.Upstream(
                run.Upstream<UnitSlot<Walls.WallUnitResult>[]>(StageIds.Walls), run.Upstream<UnitSlot<Infill.InfillUnitResult>[]>(StageIds.Infill), walls,
                InfillViews ?? (_ => throw new InvalidOperationException("P6s infill views not wired")))
            : null;
        OrganicSupportResult result = OrganicSupport.BuildPlate(p3, p4, SettingsOf, env, parallel, organicUp);

        foreach (OrganicSupportReport r in result.Reports)
        {
            // 位置不带序号（警告收尾不回填物体名，WarningAggregator 要求有序号必有名，同 W-BRIM-CLIPPED），物体写进说明。
            string name = objects[r.ObjectIndex].Name;
            string instance = r.Reference.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            foreach (UnsupportedOverhang u in r.Unsupported)
            {
                run.StageWarnings.Warn(SupportWarnings.OverhangUnsupported, default, Messages.MessageTable.Text(
                    "W-SUP-OVERHANG-UNSUPPORTED.tips_dropped",
                    ("object", name),
                    ("instance", instance),
                    ("layer", FormattableString.Invariant($"{u.OverhangLayer + 1}")),
                    ("area_mm2", FormattableString.Invariant($"{u.AreaMm2:0.###}")),
                    ("tips", FormattableString.Invariant($"{u.DroppedTips}"))));
            }

            foreach (KernelFallback f in r.KernelFallbacks)
            {
                run.StageWarnings.Warn(SupportWarnings.KernelFallback, default, KernelFallbackMessage(name, instance, f));
            }

            WarnOverlapTrims(run, name, instance, r.Trimmed);
        }

        // 有筏：间隙层不在 P5a 的输出层上，并入最终输出层表；建塔时补只有塔片的层（与普通支撑同一做法）。
        long raftStep = 0;
        long? lift = null;
        long objectLayer = 0;
        var organicAll = new List<OrganicSupport.ObjectSettings?> { settings };
        foreach (KeyValuePair<int, ConfigView> ov in overrides)
        {
            organicAll.Add(perObject.TryGetValue(ov.Key, out OrganicSupport.ObjectSettings? own) ? own : null); // 只求最大 / 最小值，与次序无关
        }
        foreach (OrganicSupport.ObjectSettings? os in organicAll)
        {
            if (os?.Raft is { } raft)
            {
                raftStep = Math.Max(raftStep, Math.Max(raft.GapNm, raft.ObjectLayerNm));
                for (int k = 0; k < raft.Layers; k++)
                {
                    raftStep = Math.Max(raftStep, raft.HeightOf(k));
                }

                lift = Math.Min(lift ?? long.MaxValue, raft.LiftNm);
                objectLayer = Math.Max(objectLayer, raft.ObjectLayerNm);
            }
        }

        // 各头独立层高（按区域合层）：支撑层在细网格上，落在合层跳过、只写层头的细层上的升为只有支撑的输出层（与离网格支撑层同一机制）
        // 〔Lix：物体层即细网格，GCode.cpp 按 print_z 合并物体层与支撑层成一层〕。
        long fineStep = FineGridStepNm(p3, run.Layers!);
        if (lift is null && fineStep > 0 && OutputLayerPlanner.WithSupport(run.Layers!, result.Plan, fineStep) is Paths.OutputLayerPlan fineFinal)
        {
            run.ReplaceOutputLayers(fineFinal);
        }

        if (lift is long bottom)
        {
            Paths.OutputLayerPlan? final = OutputLayerPlanner.WithSupport(run.Layers!, result.Plan, Math.Max(raftStep, fineStep));
            bool towerOn = _inputs.UsedFilamentsAll.Count > 1 && tower.GetText("enable_prime_tower").Value?.Trim() is "1" or "true";
            if (towerOn)
            {
                long bridge = Math.Max(TreeGeometry.RoundNm(SupportConfig.TowerBridgeHeadsMm(view, map, _inputs.UsedFilamentsAll) * 1e6), objectLayer);
                final = OutputLayerPlanner.WithTowerGapLayers(final ?? run.Layers!, bottom, bridge) ?? final;
            }

            if (final is not null)
            {
                run.ReplaceOutputLayers(final);
            }
        }

        _reuseHint = new SupportReuseHint(env.TowerEdge, ReuseGateOf(p3, organicAll));
        return new SupportPlan(result.Plan.Instances.ToArray())
        {
            CrossSupportOverlap = result.Plan.CrossSupportOverlap,
            Generator = SupportGenerator.OrganicTree,
            OrganicTreeGroups = TreeGroups(result.Reports),
            InterfaceNotForBody = settings is not null && NotForBody(view),
            ConfiguredInterfaceFilament = settings?.Support.InterfaceFilamentId,
            ConfiguredRestriction = settings is not null ? Restriction(view, map) : null,
            ConfiguredSmallByHead = settings?.Paths?.SmallByHead,
            ConfiguredBasePick = settings is not null ? BasePick(view, settings.Support.InterfaceFilamentId, _inputs.UsedFilamentsAll) : null,
            ObjectInterfaceRules = interfaceRules,
        };
    }

    /// <summary>普通支撑的整盘生成：按物体取设置（物体所在表项不是表项 0 时用该表项的视图），低于首层而丢弃的悬垂告警 <c>W-SUP-OVERHANG-UNSUPPORTED</c>，发布支撑计划。</summary>
    private SupportPlan GenerateNormal(
        PipelineRun run, ConfigView view, ConfigView tower, FilamentMap map, Func<RegionConfigRef, ConfigView> walls, SliceStageOutput p3,
        UnitSlot<SliceUnitResult>[] p4, ObjectTable objects, ModelVolumeEnvironment env, bool customLayering, bool globalActive,
        IReadOnlyDictionary<int, ConfigView> overrides, System.Threading.Tasks.ParallelOptions parallel, HashSet<int>? owned = null)
    {
        Func<RegionConfigRef, ConfigView> infill = InfillViews ?? throw new InvalidOperationException("P6s infill views not wired (D-SUP-003 N3)");
        var up = new NormalSupport.Upstream(
            run.Upstream<UnitSlot<Walls.WallUnitResult>[]>(StageIds.Walls), run.Upstream<UnitSlot<Infill.InfillUnitResult>[]>(StageIds.Infill), walls, infill);

        // 同步层高的条件之一：开塔（多于一个耗材且 enable_prime_tower 为真，SH 33）。
        bool towerOn = _inputs.UsedFilamentsAll.Count > 1 && tower.GetText("enable_prime_tower").Value?.Trim() is "1" or "true";
        // 全局设置只在有物体沿用它时才建（globalActive 已含此条件；全局为有机树、各物体都覆盖为普通支撑时不判全局的 R1）。
        NormalSupport.ObjectSettings? settings = globalActive ? SupportConfig.BuildNormal(view, map, _inputs.UsedFilamentsAll, customLayering, towerOn) : null;
        var perObject = new Dictionary<int, NormalSupport.ObjectSettings?>();
        var interfaceRules = new Dictionary<int, SupportInterfaceRule>();
        foreach (KeyValuePair<int, ConfigView> ov in overrides)
        {
            NormalSupport.ObjectSettings? own = SlicingSupportRules.SupportActive(ov.Value, _inputs) && Owns(owned, ov.Key)
                ? SupportConfig.BuildNormal(ov.Value, map, _inputs.UsedFilamentsAll, customLayering, towerOn, view)
                : null;
            perObject[ov.Key] = own;
            if (own is not null)
            {
                interfaceRules[ov.Key] = new SupportInterfaceRule(NotForBody(ov.Value), own.InterfaceFilamentId, Restriction(ov.Value, map), own.Paths.SmallByHead,
                    BasePick(ov.Value, own.InterfaceFilamentId, _inputs.UsedFilamentsAll));
            }
        }

        NormalSupport.ObjectSettings? SettingsOf(ObjectIndex o) => perObject.TryGetValue(o.Value, out NormalSupport.ObjectSettings? s) ? s : settings;
        WarnMixedNozzles(run, settings is not null ? view : null, overrides, perObject);

        var ignored = new SortedSet<int>();
        foreach (PreparedPart part in p3.Plan.Scene.Parts)
        {
            if ((part.Kind == ScenePartKind.SupportEnforcer || HasPaintedEnforcer(p3.Plan.Scene, part)) && SettingsOf(part.ObjectIndex) is null && Owns(owned, part.ObjectIndex.Value))
            {
                ignored.Add(part.ObjectIndex.Value);
            }
        }

        foreach (int o in ignored)
        {
            run.StageWarnings.Warn(SupportWarnings.EnforcersIgnored, new WarningLocation(new ObjectIndex(o)), Messages.MessageTable.Text("W-SUP-001.object"));
        }

        NormalSupport.PlateResult result = NormalSupport.BuildPlate(p3, p4, up, SettingsOf, env, parallel);

        // 自由层高：支撑层不在已有输出层上时，生成最终输出层表替换 P5a 的表。
        long maxStep = 0;
        var all = new List<NormalSupport.ObjectSettings?> { settings };
        foreach (KeyValuePair<int, ConfigView> ov in overrides)
        {
            all.Add(perObject[ov.Key]); // 只求最大值，与次序无关
        }

        foreach (NormalSupport.ObjectSettings? s in all)
        {
            if (s is { Layers.Synced: false } free)
            {
                maxStep = Math.Max(maxStep, Math.Max(free.Layers.MaxSupportLayerHeightNm, free.Layers.ObjectLayerHeightNm));
            }

            // 有筏：物体之下插入的支撑层不在 P5a 的输出层上，同样并入；它与筏接触层的 Z 差为筏与物体的间隙。
            if (s?.Contacts.Raft is { } raft)
            {
                long step = Math.Max(raft.GapNm, s.Layers.ObjectLayerHeightNm);
                for (int k = 0; k < raft.Layers; k++)
                {
                    step = Math.Max(step, raft.HeightOf(k));
                }

                maxStep = Math.Max(maxStep, step);
            }
        }

        Paths.OutputLayerPlan? final = maxStep > 0 ? OutputLayerPlanner.WithSupport(run.Layers!, result.Plan, maxStep) : null;

        // 有塔且有筏：补只有塔片的层。有塔时各物体筏相同（P2 已判），物体底即抬升；塔片可跨高度取所用头与物体层高的较大者〔Lix ToolOrdering.cpp〕。
        long? lift = null;
        long objectLayer = 0;
        foreach (NormalSupport.ObjectSettings? s in all)
        {
            if (s?.Contacts.Raft is { } raft)
            {
                lift = Math.Min(lift ?? long.MaxValue, raft.LiftNm);
                objectLayer = Math.Max(objectLayer, raft.ObjectLayerNm);
            }
        }

        if (towerOn && lift is long bottom)
        {
            long bridge = Math.Max(TreeGeometry.RoundNm(SupportConfig.TowerBridgeHeadsMm(view, map, _inputs.UsedFilamentsAll) * 1e6), objectLayer);
            final = OutputLayerPlanner.WithTowerGapLayers(final ?? run.Layers!, bottom, bridge) ?? final;
        }

        if (final is not null)
        {
            run.ReplaceOutputLayers(final);
        }

        foreach ((ObjectIndex o, InstanceIndex i, NormalSupport.GroupResult g) in ModelVolumeAssembly.PerObject(result.Groups, static g => g.Group))
        {
            string name = objects[o].Name;
            string instance = i.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            foreach ((int layer, double mm2) in g.Dropped)
            {
                run.StageWarnings.Warn(SupportWarnings.OverhangUnsupported, default, Messages.MessageTable.Text(
                    "W-SUP-OVERHANG-UNSUPPORTED.below_first_layer",
                    ("object", name),
                    ("instance", instance),
                    ("layer", FormattableString.Invariant($"{layer + 1}")),
                    ("area_mm2", FormattableString.Invariant($"{mm2:0.###}"))));
            }

            WarnOverlapTrims(run, name, instance, g.Trimmed);
        }

        return new SupportPlan(result.Plan.Instances.ToArray())
        {
            CrossSupportOverlap = result.Plan.CrossSupportOverlap,
            Generator = RaftOnlyGenerator(view),
            ObjectGenerators = RaftOnlyGenerators(view, overrides),
            InterfaceNotForBody = settings is not null && NotForBody(view),
            ConfiguredInterfaceFilament = settings?.InterfaceFilamentId,
            ConfiguredRestriction = settings is not null ? Restriction(view, map) : null,
            ConfiguredSmallByHead = settings?.Paths.SmallByHead,
            ConfiguredBasePick = settings is not null ? BasePick(view, settings.InterfaceFilamentId, _inputs.UsedFilamentsAll) : null,
            ObjectInterfaceRules = interfaceRules,
        };
    }

    /// <summary>
    /// 经典树的整盘生成：按物体取设置（物体所在表项不是表项 0 时用该表项的视图），读 P5 墙、P6 填充，Clipper1 改走区域内核的告警，发布支撑计划。
    /// 同步与网格对齐（只放整层档）的支撑层都在物体层顶上；自由层高的离网格支撑层并入输出层表。
    /// </summary>
    private SupportPlan GenerateClassic(
        PipelineRun run, ConfigView view, ConfigView tower, FilamentMap map, Func<RegionConfigRef, ConfigView> walls, SliceStageOutput p3,
        UnitSlot<SliceUnitResult>[] p4, ObjectTable objects, ModelVolumeEnvironment env, Point2[] bed, bool customLayering, bool globalActive,
        IReadOnlyDictionary<int, ConfigView> overrides, System.Threading.Tasks.ParallelOptions parallel, HashSet<int>? owned = null)
    {
        Func<RegionConfigRef, ConfigView> infill = InfillViews ?? throw new InvalidOperationException("P6s infill views not wired (D-SUP-003 N3)");
        var up = new NormalSupport.Upstream(
            run.Upstream<UnitSlot<Walls.WallUnitResult>[]>(StageIds.Walls), run.Upstream<UnitSlot<Infill.InfillUnitResult>[]>(StageIds.Infill), walls, infill);

        ClassicSupport.ObjectSettings? settings = globalActive ? SupportConfig.BuildClassic(view, map, _inputs.UsedFilamentsAll, customLayering) : null;
        var perObject = new Dictionary<int, ClassicSupport.ObjectSettings?>();
        var interfaceRules = new Dictionary<int, SupportInterfaceRule>();
        foreach (KeyValuePair<int, ConfigView> ov in overrides)
        {
            ClassicSupport.ObjectSettings? own = SlicingSupportRules.SupportActive(ov.Value, _inputs) && Owns(owned, ov.Key)
                ? SupportConfig.BuildClassic(ov.Value, map, _inputs.UsedFilamentsAll, customLayering, view)
                : null;
            perObject[ov.Key] = own;
            if (own is not null)
            {
                interfaceRules[ov.Key] = new SupportInterfaceRule(NotForBody(ov.Value), own.InterfaceFilamentId, Restriction(ov.Value, map), own.Paths.Common.SmallByHead,
                    BasePick(ov.Value, own.InterfaceFilamentId, _inputs.UsedFilamentsAll));
            }
        }

        ClassicSupport.ObjectSettings? SettingsOf(ObjectIndex o) => perObject.TryGetValue(o.Value, out ClassicSupport.ObjectSettings? s) ? s : settings;
        WarnMixedNozzles(run, settings is not null ? view : null, overrides, perObject);

        var ignored = new SortedSet<int>();
        foreach (PreparedPart part in p3.Plan.Scene.Parts)
        {
            if ((part.Kind == ScenePartKind.SupportEnforcer || HasPaintedEnforcer(p3.Plan.Scene, part)) && SettingsOf(part.ObjectIndex) is null && Owns(owned, part.ObjectIndex.Value))
            {
                ignored.Add(part.ObjectIndex.Value);
            }
        }

        foreach (int o in ignored)
        {
            run.StageWarnings.Warn(SupportWarnings.EnforcersIgnored, new WarningLocation(new ObjectIndex(o)), Messages.MessageTable.Text("W-SUP-001.object"));
        }

        ClassicSupport.PlateResult result = ClassicSupport.BuildPlate(p3, p4, up, SettingsOf, env, ClassicBed(bed, view), parallel);

        // 自由层高与网格细分档：支撑层不在已有输出层上时，生成最终输出层表替换 P5a 的表。
        // 细分档且原版 off_grid_gates 成立时，表上另记塔片可跨高度，P7t 据此不给离网格纯支撑层出塔片。
        long maxStep = 0;
        long? slablessBridge = null;
        long objectLayerMax = 0;
        var all = new List<ClassicSupport.ObjectSettings?> { settings };
        foreach (KeyValuePair<int, ConfigView> ov in overrides)
        {
            all.Add(perObject[ov.Key]); // 只求最大值，与次序无关
        }

        foreach (ClassicSupport.ObjectSettings? s in all)
        {
            if (s?.Free is { } f)
            {
                maxStep = Math.Max(maxStep, TreeGeometry.RoundNm(Math.Max(f.MaxLayerHeight, s.Tree.LayerHeight) * 1e6));
            }
            else if (s?.Grid is { Step: > 1 } g)
            {
                maxStep = Math.Max(maxStep, TreeGeometry.RoundNm(Math.Max(g.MaxLayerHeight, s.Tree.LayerHeight) * 1e6));
                if (g.OffGridSlabless)
                {
                    // 塔片可跨高度〔Lix ToolOrdering.cpp〕：各头 max_layer_height 之小与各物体 layer_height 之大取大。
                    slablessBridge = Math.Max(slablessBridge ?? 0, TreeGeometry.RoundNm(g.TowerBridgeHeadsMm * 1e6));
                    objectLayerMax = Math.Max(objectLayerMax, TreeGeometry.RoundNm(s.Tree.LayerHeight * 1e6));
                }
            }
        }

        // 各头独立层高（按区域合层）：支撑层在细网格上，落在只写层头的细层上的升为只有支撑的输出层（同有机树）。
        maxStep = Math.Max(maxStep, FineGridStepNm(p3, run.Layers!));

        // 有筏：间隙层不在 P5a 的输出层上，并入最终输出层表；建塔时补只有塔片的层（同有机树）。
        // 有筏时 P2 只放同步层高，上面的离网格分支不会同时出现。
        long? lift = null;
        long raftObjectLayer = 0;
        foreach (ClassicSupport.ObjectSettings? s in all)
        {
            if (s?.Raft is { } raft)
            {
                maxStep = Math.Max(maxStep, Math.Max(raft.GapNm, raft.ObjectLayerNm));
                for (int k = 0; k < raft.Layers; k++)
                {
                    maxStep = Math.Max(maxStep, raft.HeightOf(k));
                }

                maxStep = Math.Max(maxStep, raft.Layers == 1 ? raft.InterfaceHeightNm : 0); // 经典树一层筏的界面层

                lift = Math.Min(lift ?? long.MaxValue, raft.LiftNm);
                raftObjectLayer = Math.Max(raftObjectLayer, raft.ObjectLayerNm);
            }
        }

        if (lift is long bottom)
        {
            Paths.OutputLayerPlan? withRaft = OutputLayerPlanner.WithSupport(run.Layers!, result.Plan, maxStep);
            bool towerOn = _inputs.UsedFilamentsAll.Count > 1 && tower.GetText("enable_prime_tower").Value?.Trim() is "1" or "true";
            if (towerOn)
            {
                long bridge = Math.Max(TreeGeometry.RoundNm(SupportConfig.TowerBridgeHeadsMm(view, map, _inputs.UsedFilamentsAll) * 1e6), raftObjectLayer);
                withRaft = OutputLayerPlanner.WithTowerGapLayers(withRaft ?? run.Layers!, bottom, bridge) ?? withRaft;
            }

            if (withRaft is not null)
            {
                run.ReplaceOutputLayers(withRaft);
            }
        }
        else if (maxStep > 0 && OutputLayerPlanner.WithSupport(run.Layers!, result.Plan, maxStep) is Paths.OutputLayerPlan final)
        {
            if (slablessBridge is long b)
            {
                // 不在物体网格上的输出层（原版 !on_object_grid）：Z 不是并表前任何输出层的 Z。
                var grid = new HashSet<long>();
                foreach (Paths.OutputLayer l in run.Layers!.Layers)
                {
                    grid.Add(l.ZNm);
                }

                foreach (long z in run.Layers!.HeaderOnlyZs)
                {
                    grid.Add(z); // 合层跳过的细层是物体层（原版 on_object_grid）
                }

                var offGrid = new bool[final.Layers.Length];
                for (int j = 0; j < offGrid.Length; j++)
                {
                    offGrid[j] = !grid.Contains(final.Layers[j].ZNm);
                }

                final = new Paths.OutputLayerPlan(final.Layers.ToArray()) { OffGridTowerBridgeNm = Math.Max(b, objectLayerMax), OffGridLayers = offGrid };
            }

            run.ReplaceOutputLayers(final);
        }

        foreach ((ObjectIndex o, InstanceIndex i, ClassicSupport.GroupResult g) in ModelVolumeAssembly.PerObject(result.Groups, static g => g.Group))
        {
            string name = objects[o].Name;
            string instance = i.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            foreach (KernelFallback f in g.Fallbacks)
            {
                run.StageWarnings.Warn(SupportWarnings.KernelFallback, default, KernelFallbackMessage(name, instance, f));
            }
        }

        return new SupportPlan(result.Plan.Instances.ToArray())
        {
            CrossSupportOverlap = result.Plan.CrossSupportOverlap,
            Generator = SupportGenerator.ClassicTree,
            InterfaceNotForBody = settings is not null && NotForBody(view),
            ConfiguredInterfaceFilament = settings?.InterfaceFilamentId,
            ConfiguredRestriction = settings is not null ? Restriction(view, map) : null,
            ConfiguredSmallByHead = settings?.Paths.Common.SmallByHead,
            ConfiguredBasePick = settings is not null ? BasePick(view, settings.InterfaceFilamentId, _inputs.UsedFilamentsAll) : null,
            ObjectInterfaceRules = interfaceRules,
        };
    }

    private enum SupportPass
    {
        Normal,
        Classic,
        Organic,
    }

    /// <summary>物体 <paramref name="o"/> 归本趟生成器（<paramref name="owned"/> 为 null 时全部物体）。</summary>
    private static bool Owns(HashSet<int>? owned, int o) => owned is null || owned.Contains(o);

    /// <summary>同盘多个生成器的结果并成一张支撑计划（D-SUP-012）：各趟只取自己物体的实例；整盘缺省（生成器与界面规则）取沿用全局设置的那一趟，
    /// 其余物体的生成器与界面规则逐物体记下。</summary>
    internal static SupportPlan MergePlans(IReadOnlyList<(SupportPlan Plan, HashSet<int> Owned, bool Global)> parts, int objectCount)
    {
        ArgumentNullException.ThrowIfNull(parts);
        var instances = new List<InstanceSupport>();
        var rules = new Dictionary<int, SupportInterfaceRule>();
        var groups = new List<(ObjectIndex Object, InstanceIndex Reference)>();
        SupportPlan plate = parts[0].Plan;
        foreach ((SupportPlan plan, HashSet<int> owned, bool global) in parts)
        {
            if (global)
            {
                plate = plan;
            }

            foreach (InstanceSupport i in plan.Instances)
            {
                if (owned.Contains(i.ObjectIndex.Value))
                {
                    instances.Add(i);
                }
            }

            foreach (KeyValuePair<int, SupportInterfaceRule> r in plan.ObjectInterfaceRules)
            {
                if (owned.Contains(r.Key))
                {
                    rules[r.Key] = r.Value;
                }
            }

            foreach ((ObjectIndex Object, InstanceIndex Reference) g in plan.OrganicTreeGroups)
            {
                if (owned.Contains(g.Object.Value))
                {
                    groups.Add(g);
                }
            }
        }

        var generators = new Dictionary<int, SupportGenerator>();
        for (int o = 0; o < objectCount; o++)
        {
            foreach ((SupportPlan plan, HashSet<int> owned, bool _) in parts)
            {
                if (owned.Contains(o) && plan.GeneratorOf(new ObjectIndex(o)) is var g && g != plate.Generator)
                {
                    generators[o] = g;
                }
            }
        }

        InstanceSupport[] sorted = [.. instances];
        Collections.StableSort.Sort<InstanceSupport>(sorted, Comparer<InstanceSupport>.Create(static (a, b) =>
            a.ObjectIndex != b.ObjectIndex ? a.ObjectIndex.CompareTo(b.ObjectIndex) : a.Instance.CompareTo(b.Instance)));
        (ObjectIndex Object, InstanceIndex Reference)[] trees = [.. groups];
        Collections.StableSort.Sort<(ObjectIndex Object, InstanceIndex Reference)>(trees, Comparer<(ObjectIndex Object, InstanceIndex Reference)>.Create(static (a, b) =>
            a.Object != b.Object ? a.Object.CompareTo(b.Object) : a.Reference.CompareTo(b.Reference)));
        return new SupportPlan(sorted)
        {
            Generator = plate.Generator,
            ObjectGenerators = generators,
            InterfaceNotForBody = plate.InterfaceNotForBody,
            ConfiguredInterfaceFilament = plate.ConfiguredInterfaceFilament,
            ConfiguredRestriction = plate.ConfiguredRestriction,
            ConfiguredSmallByHead = plate.ConfiguredSmallByHead,
            ConfiguredBasePick = plate.ConfiguredBasePick,
            ObjectInterfaceRules = rules,
            OrganicTreeGroups = trees,
            CrossSupportOverlap = parts.Select(p => p.Plan.CrossSupportOverlap).OfType<CrossSupportOverlapAt>().OrderBy(o => o.TopNm).ThenBy(o => o.ObjectA).ThenBy(o => o.InstanceA).FirstOrDefault(),
        };
    }

    // 有机树只筏在原版走有机树生成器（见 SupportPlan.Generator）。
    private SupportGenerator RaftOnlyGenerator(ConfigView v) => SlicingSupportRules.OrganicRaftOnly(v, _inputs) ? SupportGenerator.OrganicTree : SupportGenerator.Normal;

    private Dictionary<int, SupportGenerator> RaftOnlyGenerators(ConfigView view, IReadOnlyDictionary<int, ConfigView> overrides)
    {
        var generators = new Dictionary<int, SupportGenerator>();
        SupportGenerator plate = RaftOnlyGenerator(view);
        foreach (KeyValuePair<int, ConfigView> ov in overrides)
        {
            if (RaftOnlyGenerator(ov.Value) is var g && g != plate)
            {
                generators[ov.Key] = g;
            }
        }

        return generators;
    }

    /// <summary>长树的复用组（见 <see cref="SupportPlan.OrganicTreeGroups"/>）。</summary>
    private static List<(ObjectIndex Object, InstanceIndex Reference)> TreeGroups(IReadOnlyList<OrganicSupportReport> reports)
    {
        var groups = new List<(ObjectIndex, InstanceIndex)>();
        foreach (OrganicSupportReport r in reports)
        {
            if (r.Trees)
            {
                groups.Add((r.ObjectIndex, r.Reference));
            }
        }

        return groups;
    }

    /// <summary>视图的支撑耗材限定；不限定为 null。限定键读不出时 P2 已判 <c>SUPPORT_RESTRICTION_REFUSED</c>，到不了这里。</summary>
    private static SupportRestriction? Restriction(ConfigView v, FilamentMap map)
    {
        var heads = new int[map.Count];
        for (int f = 0; f < heads.Length; f++)
        {
            heads[f] = map.ToolOf(new FilamentId(f)).Value;
        }

        SupportRestriction? r = SupportRestriction.Read(v, heads, out string? unreadable);
        return unreadable is null ? r : throw new PipelineFailureException(unreadable + " cannot be read; P2 should have rejected the job (SUPPORT_RESTRICTION_REFUSED; S-SUP-001 3.7.3)");
    }

    /// <summary>
    /// <c>W-SUP-003</c>（见 <see cref="SupportWarnings.MixedNozzles"/>）：支撑生效的各视图（<paramref name="global"/> 为沿用全局设置时的全局视图，否则 null；
    /// <paramref name="overrides"/> 中设置不为 null 的物体视图）中，有一个不限定喷嘴直径、基体或界面耗材为 0，且 <c>nozzle_diameter</c> 最大最小差 &gt; 1e-4 mm，即告警一次。
    /// </summary>
    /// <summary>
    /// 基体写法回退告警（W-SUP-004）〔Lix Print.cpp〕：树支撑中样式解析为有机树的选 lightning，非树支撑选 lightning 或 hollow，各告警一次；
    /// 经典树不告警（lightning 与 hollow 照原版各有出线）。
    /// </summary>
    private void WarnBasePatternFallback(PipelineRun run, ConfigView? global, IReadOnlyDictionary<int, ConfigView> overrides)
    {
        var views = new List<(ConfigView View, WarningLocation At)>();
        if (global is not null)
        {
            views.Add((global, default));
        }

        foreach (KeyValuePair<int, ConfigView> ov in overrides)
        {
            if (SlicingSupportRules.SupportActive(ov.Value, _inputs))
            {
                views.Add((ov.Value, new WarningLocation(new ObjectIndex(ov.Key))));
            }
        }

        foreach ((ConfigView v, WarningLocation at) in views)
        {
            ConfigRead<string> type = v.GetText("support_type"), pattern = v.GetText("support_base_pattern");
            if (!type.IsOk || !pattern.IsOk)
            {
                continue;
            }

            string bp = pattern.Value.Trim();
            bool tree = type.Value.Trim().StartsWith("tree", StringComparison.Ordinal);
            if (tree && SlicingSupportRules.ResolvesClassic(v, _inputs))
            {
                continue;
            }

            if (bp == "lightning")
            {
                run.StageWarnings.Warn(SupportWarnings.BasePatternFallback, at, Messages.MessageTable.Text("W-SUP-004.lightning"));
            }
            else if (!tree && bp == "hollow")
            {
                run.StageWarnings.Warn(SupportWarnings.BasePatternFallback, at, Messages.MessageTable.Text("W-SUP-004.hollow"));
            }
        }
    }

    private static void WarnMixedNozzles<T>(PipelineRun run, ConfigView? global, IReadOnlyDictionary<int, ConfigView> overrides, Dictionary<int, T?> perObject)
        where T : class
    {
        var views = new List<ConfigView>();
        if (global is not null)
        {
            views.Add(global);
        }

        foreach (KeyValuePair<int, ConfigView> ov in overrides)
        {
            if (perObject.TryGetValue(ov.Key, out T? s) && s is not null)
            {
                views.Add(ov.Value);
            }
        }

        foreach (ConfigView v in views)
        {
            ConfigRead<string> nd = v.GetText("support_nozzle_diameter");
            ConfigRead<string> sf = v.GetText("support_filament"), si = v.GetText("support_interface_filament"), nozzles = v.GetText("nozzle_diameter");
            if (!sf.IsOk || !si.IsOk || !nozzles.IsOk
                || (nd.IsOk && SupportRuleEval.TryNumber(SupportRuleEval.Elements(nd.Value)[0].Trim(), out double limit, out _) && limit > 0)
                || (Whole(sf.Value) != 0 && Whole(si.Value) != 0))
            {
                continue;
            }

            double min = double.MaxValue, max = double.MinValue;
            foreach (string e in SupportRuleEval.Elements(nozzles.Value))
            {
                if (SupportRuleEval.TryNumber(e.Trim(), out double d, out _))
                {
                    min = Math.Min(min, d);
                    max = Math.Max(max, d);
                }
            }

            if (max - min > 1e-4)
            {
                run.StageWarnings.Warn(SupportWarnings.MixedNozzles, default, Messages.MessageTable.Text("W-SUP-003"));
                return;
            }
        }

        static int Whole(string t) =>
            int.TryParse(SupportRuleEval.Elements(t)[0].Trim(), System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out int x) ? x : 0;
    }

    private static bool NotForBody(ConfigView v)
    {
        ConfigRead<string> r = v.GetText("support_interface_not_for_body");
        return r.IsOk && r.Value is "1" or "true";
    }

    /// <summary>
    /// 基体跟随当前、界面已指定时，本层没有可接手的耗材（非可溶；<c>support_interface_not_for_body</c> 时还须不是界面耗材）所补入的耗材
    /// 〔Lix ToolOrdering.cpp get_next_extruder〕：在所用耗材 U_all（原版 <c>Print::extruders()</c>）中取非可溶、不是"当前"
    /// （not_for_body 时为界面耗材，否则无）而从界面耗材冲刷量最小者，平局取先者；冲刷量取 <c>flush_volumes_matrix</c> 第 0 头的块（原值，不乘倍率）。
    /// 矩阵盖不住这些耗材号时取第一个非可溶、不是"当前"的；都没有时取"当前"（not_for_body 时为界面耗材，否则 null）。界面跟随当前时为 null。
    /// </summary>
    private static FilamentId? BasePick(ConfigView v, FilamentId? interfaceFilament, IReadOnlyList<int> usedAll)
    {
        if (interfaceFilament is not FilamentId i)
        {
            return null;
        }

        int current = NotForBody(v) ? i.Value : -1;
        string[] soluble = SupportRuleEval.Elements(v.GetText("filament_soluble") is { IsOk: true } sr ? sr.Value : "");
        bool Soluble(int f) => soluble.Length > 0 && soluble[f < soluble.Length ? f : 0].Trim() is "1" or "true"; // 原版 get_at：越界取第一项

        string[] cells = SupportRuleEval.Elements(v.GetText("flush_volumes_matrix") is { IsOk: true } fr ? fr.Value : "");
        int nozzles = v.GetText("nozzle_diameter") is { IsOk: true } nr ? SupportRuleEval.Elements(nr.Value).Length : 1;
        int block = nozzles > 1 ? cells.Length / nozzles : cells.Length;
        var flush = new float[block];
        bool parsed = true;
        for (int k = 0; k < block && parsed; k++)
        {
            parsed = float.TryParse(cells[k].Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out flush[k]);
        }

        int n = (int)(Math.Sqrt(block) + 1e-4);
        bool covers = parsed && i.Value < n;
        foreach (int f in usedAll)
        {
            covers &= f < n;
        }

        int next = current;
        float min = float.MaxValue;
        foreach (int f in usedAll)
        {
            if (Soluble(f) || f == current)
            {
                continue;
            }

            if (!covers)
            {
                return new FilamentId(f);
            }

            if (flush[i.Value * n + f] < min)
            {
                next = f;
                min = flush[i.Value * n + f];
            }
        }

        return next >= 0 ? new FilamentId(next) : null;
    }

    private static long SupportConfigLength(ConfigView v, string key)
    {
        ConfigRead<string> r = v.GetText(key);
        return r.IsOk && ConfigMm.Nm(SupportRuleEval.Elements(r.Value)[0].Trim(), key) is long x && x > 0
            ? x
            : throw new PipelineFailureException("support setting " + key + " cannot be read (D-SUP-001 S6)");
    }

    /// <summary>
    /// 经典树的机器边界：床形减排除区，取差集的第一个多边形；差集为空时仍用床形〔Lix TreeSupport.cpp；PrintConfig.cpp get_bed_shape_with_excluded_area〕。
    /// 排除区读法同逐件打印（<see cref="SequentialPrint.ExcludeArea"/>）。
    /// </summary>
    private static Point2[] ClassicBed(Point2[] bed, ConfigView view)
    {
        List<List<Geo.Region.Clipper.Clipper1.IntPoint>> exclude = SequentialPrint.ExcludeArea(view);
        if (exclude.Count == 0)
        {
            return bed;
        }

        var path = new List<Geo.Region.Clipper.Clipper1.IntPoint>(bed.Length);
        foreach (Point2 p in bed)
        {
            path.Add(new Geo.Region.Clipper.Clipper1.IntPoint(p.X, p.Y));
        }

        List<List<Geo.Region.Clipper.Clipper1.IntPoint>> diff = Geo.Region.Clipper.Clipper1Ops.Boolean(Geo.Region.Clipper.Clipper1.ClipType.ctDifference, [path], exclude);
        if (diff.Count == 0 || diff[0].Count < 3)
        {
            return bed;
        }

        var result = new Point2[diff[0].Count];
        for (int i = 0; i < result.Length; i++)
        {
            result[i] = new Point2(diff[0][i].X, diff[0][i].Y);
        }

        return result;
    }

    /// <summary>
    /// 悬垂检测的内部 / 测试入口：对一个实例在其物体层网格上组装 lslices（同实例各区域组同高层的 <see cref="LayerRegion.XyCompensated"/> 之并，
    /// 象脚补偿之前，与原版 lslices 同口径）、切阻断 / 增强体，调用 <see cref="OverhangDetection.Detect"/>。
    /// 按区域合层的实例（各头独立层高）在细网格上检测；其余同实例各区域组的层集合不同时以内部错误结束。
    /// </summary>
    internal static OverhangResult DetectOverhangs(
        SliceStageOutput p3, ReadOnlySpan<UnitSlot<SliceUnitResult>> p4, ObjectIndex obj, InstanceIndex inst, OverhangDetectionSettings settings, System.Threading.Tasks.ParallelOptions parallel,
        NormalSupport.Upstream? up = null, Point2 frame = default)
    {
        ArgumentNullException.ThrowIfNull(p3);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(parallel);
        if (InstanceSlices(p3, p4, obj, inst, parallel.CancellationToken) is not (LayerSet layers, PolygonSet[] slices))
        {
            return new OverhangResult([], false);
        }

        var input = new OverhangLayerInput[layers.Count];
        for (int i = 0; i < layers.Count; i++)
        {
            List<BridgeRegion>? bridges = settings.MaxBridgeLengthNm > 0 && up is not null ? TreeBridgeRegions(p3, p4, up, obj, inst, layers[i].TopNm, parallel.CancellationToken) : null;
            if (bridges is not null && frame != default)
            {
                bridges = bridges.ConvertAll(b => SupportObjectFrame.ToObject(b, frame));
            }

            // frame 非零时整段在原版物体坐标里检测（SupportObjectFrame），结果也在物体坐标里。
            input[i] = new OverhangLayerInput(frame == default ? slices[i] : SupportObjectFrame.ToObject(slices[i], frame), layers[i].ThicknessNm, layers[i].TopNm, layers[i].SliceZNm)
            {
                Bridges = bridges,
            };
        }

        // 阻断 / 增强体切片并入涂装支撑面；竖直强制点只来自涂装强制面〔Lix TreeSupport.cpp，有机树同经此处〕。
        SupportVolumeLayers volumes = WithPaint(p3.Plan, SliceVolumes(p3.Plan, obj, inst, parallel.CancellationToken), parallel);
        if (frame != default)
        {
            volumes = SupportObjectFrame.ToObject(volumes, frame);
        }
        return OverhangDetection.Detect(new OverhangInput(input, volumes.Enforcers, volumes.Blockers, volumes.VerticalEnforcerPoints), settings, parallel);
    }

    /// <summary>
    /// 一个区域的全部墙线（原版 <c>layerm.perimeters.as_polylines()</c>〔Lix SupportMaterial.cpp〕）：墙环从首点断开、末点回到首点；
    /// Arachne 开放墙线与悬垂额外外墙原样；间隙填充原版在 <c>thin_fills</c>，不计。
    /// </summary>
    private static List<Point2[]> RegionPerimeters(Walls.WallUnitResult wallUnit, int r)
    {
        var perimeters = new List<Point2[]>();
        if (r >= wallUnit.Regions.Length)
        {
            return perimeters;
        }

        Walls.RegionWalls rw = wallUnit.Regions[r];
        foreach (Walls.WallLoop loop in rw.Loops)
        {
            ReadOnlySpan<Point2> ring = loop.Ring;
            if (ring.Length > 0)
            {
                perimeters.Add([.. ring, ring[0]]);
            }
        }

        foreach (Walls.WallLine line in rw.Lines)
        {
            perimeters.Add(line.Points.ToArray());
        }

        foreach (Walls.WallOverhangPerimeter op in rw.OverhangPerimeters)
        {
            perimeters.Add(op.Points);
        }

        return perimeters;
    }

    /// <summary>
    /// 树类去桥（<c>max_bridge_length</c> &gt; 0）层顶 <paramref name="top"/> 处的各区域数据（细网格上合层跳过的细层没有）〔Lix PrintObject.cpp〕：
    /// 墙线、底桥填充面（P6 角色 Bridge，逐块）、内墙桥接流 max(线宽, 线距)。区域次序同 <see cref="BuildNormalLayers"/>。
    /// </summary>
    private static List<BridgeRegion> TreeBridgeRegions(
        SliceStageOutput p3, ReadOnlySpan<UnitSlot<SliceUnitResult>> p4, NormalSupport.Upstream up, ObjectIndex obj, InstanceIndex inst, long top, System.Threading.CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        LayerPlan plan = p3.Plan.Layers;
        RegionGroupId? first = null;
        for (int r = 0; r < plan.GroupCount && first is null; r++)
        {
            var g = new RegionGroupId(r);
            RegionGroupKey key = plan.GroupKey(g);
            if (key.ObjectIndex == obj && key.Instance == inst && plan.LayerSet(g).Count > 0)
            {
                first = g;
            }
        }

        var regions = new List<BridgeRegion>();
        if (first is null)
        {
            return regions;
        }

        foreach (int slot in plan.SameInstanceSlotsAtZ(first.Value, top))
        {
            SliceUnitResult unit = p4[slot].Value ?? throw new InvalidOperationException("P4 slot missing");
            Walls.WallUnitResult wallUnit = up.P5[slot].Value ?? throw new InvalidOperationException("P5 slot missing");
            Infill.InfillUnitResult fillUnit = up.P6[slot].Value ?? throw new InvalidOperationException("P6 slot missing");
            for (int r = 0; r < unit.Regions.Length; r++)
            {
                LayerRegion lr = unit.Regions[r];
                var bottom = new List<Polygon>();
                if (r < fillUnit.Regions.Length)
                {
                    foreach (Infill.FillArea fa in fillUnit.Regions[r].Areas)
                    {
                        if (fa.Role == ExtrusionRole.Bridge)
                        {
                            for (int k = 0; k < fa.Area.Count; k++)
                            {
                                bottom.Add(fa.Area[k]);
                            }
                        }
                    }
                }

                (long spacing, long width) = Walls.WallConfig.PerimeterBridgeFlow(up.Walls(lr.Descriptor.Config), lr.Descriptor);
                regions.Add(new BridgeRegion(RegionPerimeters(wallUnit, r), PolygonSet.Create(bottom), Math.Max(width, spacing)));
            }
        }

        return regions;
    }

    /// <summary>
    /// 各头独立层高下支撑层并入输出层表的层厚上界（<see cref="OutputLayerPlanner.WithSupport"/> 的断言）：有按区域合层的实例时取 P5a 输出层表相邻两层 Z 差的最大值
    /// （支撑层在细网格上，插入只会使层更密），否则 0（不并表，输出不变）。
    /// </summary>
    private static long FineGridStepNm(SliceStageOutput p3, Paths.OutputLayerPlan baseline)
    {
        if (p3.Plan.Settings.RegionRuns is not { Instances.Count: > 0 })
        {
            return 0;
        }

        long step = 0, previous = 0;
        foreach (Paths.OutputLayer l in baseline.Layers)
        {
            step = Math.Max(step, l.ZNm - previous);
            previous = l.ZNm;
        }

        return step;
    }

    /// <summary>
    /// 一个实例的 lslices：实例第一个区域组的层网格上，各层取共用 lslices 表（<see cref="LayerSlices"/>，原版支撑各处读 <c>layer.lslices</c>）。
    /// 实例没有层时 null；按区域合层的实例（各头独立层高）取细网格与逐细层 lslices；其余同实例各组层网格不同时以内部错误结束（`SUPPORT_MT_LAYER_HEIGHT`）。
    /// </summary>
    internal static (LayerSet Layers, PolygonSet[] Slices)? InstanceSlices(
        SliceStageOutput p3, ReadOnlySpan<UnitSlot<SliceUnitResult>> p4, ObjectIndex obj, InstanceIndex inst, System.Threading.CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(p3);
        LayerPlan plan = p3.Plan.Layers;
        RegionGroupId? first = null;
        // 按区域合层的实例（各头独立层高）：原版物体层即细网格，合层只改区域的出线层，支撑在细层上读 lslices〔Lix Print.cpp 不拒支撑〕。
        // 各区域组的层集合可以不同，不判同一网格。
        Slicing.MultiHead.PlannedInstance? pi = p3.Plan.Settings.RegionRuns is { } runs && runs.Instances.TryGetValue((obj.Value, inst.Value), out Slicing.MultiHead.PlannedInstance? found)
            && found.FineSlices.Length == found.Fine.Count ? found : null;
        bool mixed = false;
        for (int r = 0; r < plan.GroupCount; r++)
        {
            var g = new RegionGroupId(r);
            RegionGroupKey key = plan.GroupKey(g);
            if (key.ObjectIndex != obj || key.Instance != inst || plan.LayerSet(g).Count == 0)
            {
                continue;
            }

            if (first is null)
            {
                first = g;
                continue;
            }

            // 有机树的支撑层在物体层网格上：同实例各组必须同一层网格。
            LayerSet a = plan.LayerSet(first.Value), b = plan.LayerSet(g);
            bool same = a.Count == b.Count;
            for (int i = 0; same && i < a.Count; i++)
            {
                same = a[i].TopNm == b[i].TopNm && a[i].BottomNm == b[i].BottomNm;
            }

            if (!same && pi is null)
            {
                throw new PipelineFailureException("support overhang detection needs one layer grid per instance (S-SUP-001 3.3.3; SUPPORT_MT_LAYER_HEIGHT)");
            }

            mixed |= !same;
        }

        if (first is null)
        {
            return null;
        }

        LayerSet layers = plan.LayerSet(first.Value);
        if (pi is not null && (mixed || pi.Fine.Count != layers.Count))
        {
            var tops = new long[pi.Fine.Count];
            for (int i = 0; i < tops.Length; i++)
            {
                tops[i] = pi.Fine.Top(i);
            }

            return (LayerSet.FromTops(first.Value, tops, layers[0].BottomNm), [.. pi.FineSlices]);
        }

        var result = new PolygonSet[layers.Count];
        LayerSlices lslices = LayerSlices.Of(p4, p3.Plan);
        var owner = new ObjectRef(obj, inst);
        for (int i = 0; i < layers.Count; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            result[i] = lslices.At(owner, layers[i].TopNm) ?? PolygonSet.Empty;
        }

        return (layers, result);
    }

    /// <summary>
    /// 模型体积的内部 / 测试入口：本物体的一个复用组（<see cref="ModelVolumeAssembly.ReuseGroups"/>）在参照实例处生成一次、组内各实例平移复用
    /// （非平移部分不同的实例分属不同组）。外部障碍由 <see cref="ModelVolumeAssembly.Obstacles"/> 组装
    /// （床外、停靠区、塔上界；<see cref="ModelVolumeAssembly.SupportsAvoidOtherInstances"/> 为真时另含他实例与本物体其他组实例的平移占地与 brim 估计）。参照实例没有可打印层时 null。
    /// </summary>
    internal static ModelVolumes? BuildModelVolumes(
        SliceStageOutput p3, ReadOnlySpan<UnitSlot<SliceUnitResult>> p4, SupportReuseGroup group, ModelVolumeSettings settings, ModelVolumeEnvironment environment,
        System.Threading.CancellationToken cancellation, Geo.Region.Clipper.Clipper1Channel? clipper1 = null, (LayerSet Grid, int Lo)? raft = null, Point2 frame = default)
    {
        ArgumentNullException.ThrowIfNull(p3);
        ArgumentNullException.ThrowIfNull(group);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(environment);
        if (InstanceSlices(p3, p4, group.ObjectIndex, group.Reference, cancellation) is not (LayerSet layers, PolygonSet[] outlines))
        {
            return null;
        }

        SupportVolumeLayers volumes = SliceVolumes(p3.Plan, group.ObjectIndex, group.Reference, cancellation);
        IReadOnlyList<PolygonSet> own = outlines;
        if (raft is (LayerSet raftGrid, int lo))
        {
            // 有机树 + 筏：网格为筏层 + 间隙层 + 物体层，轮廓前补空层；阻断区照原版按支撑层号取、不平移〔Lix TreeModelVolumes.cpp〕。
            layers = raftGrid;
            own = OrganicRaft.Shift(outlines, lo, PolygonSet.Empty);
        }

        ObstacleField field = ModelVolumeAssembly.Obstacles(p3, p4, group, layers, settings, environment, ModelVolumeAssembly.SupportsAvoidOtherInstances, cancellation);
        if (raft is not null)
        {
            // 有筏的物体不计他实例的 brim 估计区：估计区落在筏层的 Z 里，会把筏接触区削掉而物体悬空；
            // 实际 brim 由 BrimStage 让开支撑首层、PB 按实际 brim 圈复查，不计估计区不会压到真实 brim。
            field = field.WithoutBrimZones();
        }

        IReadOnlyList<PolygonSet> blockers = volumes.Blockers;
        if (frame != default)
        {
            // 原版物体坐标（SupportObjectFrame）：本物体轮廓、阻断区与外部障碍同减原点。
            own = SupportObjectFrame.ToObject(own, frame);
            blockers = SupportObjectFrame.ToObject(blockers, frame);
            field = field.InFrame(frame);
        }

        return new ModelVolumes(own, blockers, field, settings, cancellation) { Clipper1 = clipper1 };
    }

    private static Dictionary<Infill.PrintingRegionId, PolygonSet> SameRegionAt(Infill.InfillGeometry geo, LayerPlan plan, RegionGroupId first, long topNm, ReadOnlySpan<UnitSlot<SliceUnitResult>> p4)
    {
        var rs = new List<LayerRegion>();
        foreach (int s in plan.SameInstanceSlotsAtZ(first, topNm))
        {
            rs.AddRange((p4[s].Value ?? throw new InvalidOperationException("P4 slot missing")).Regions);
        }

        return Infill.PrintingRegions.SlicesAt(geo, rs);
    }

    /// <summary>
    /// 普通支撑的内部入口：在实例的物体层网格上组装 lslices、各区域截面（<see cref="LayerRegion.XyCompensated"/>，原版 <c>layerm->slices</c>）与外墙线宽，
    /// 切阻断 / 增强体，求顶部接触（<see cref="NormalContacts.Detect"/>）；再组装各层区域顶面（与熨烫同一重建 <see cref="Infill.Ironing.TopSlices"/>）、
    /// 底桥填充面（P6 <c>FillArea</c> 角色 <c>Bridge</c>）、悬垂墙段（P5 墙环 <c>OverhangSegments</c>，按接缝起断开成段），
    /// 求底部接触、中间层与基体（<see cref="NormalLayers.Build"/>）。<paramref name="layers"/> / <paramref name="slices"/> 为实例的物体层网格与 lslices，
    /// <paramref name="volumes"/> 为实例的阻断 / 增强体切片，由调用方求一次、与组装共用。
    /// </summary>
    internal static NormalLayersResult BuildNormalLayers(
        SliceStageOutput p3, ReadOnlySpan<UnitSlot<SliceUnitResult>> p4, ReadOnlySpan<UnitSlot<Walls.WallUnitResult>> p5, ReadOnlySpan<UnitSlot<Infill.InfillUnitResult>> p6,
        ObjectIndex obj, InstanceIndex inst, Func<RegionConfigRef, ConfigView> walls, Func<RegionConfigRef, ConfigView> infill,
        LayerSet layers, PolygonSet[] slices, SupportVolumeLayers volumes,
        NormalContactSettings contactSettings, NormalLayerSettings layerSettings, System.Threading.Tasks.ParallelOptions parallel)
    {
        ArgumentNullException.ThrowIfNull(p3);
        ArgumentNullException.ThrowIfNull(walls);
        ArgumentNullException.ThrowIfNull(infill);
        ArgumentNullException.ThrowIfNull(contactSettings);
        ArgumentNullException.ThrowIfNull(layerSettings);
        ArgumentNullException.ThrowIfNull(parallel);
        ArgumentNullException.ThrowIfNull(layers);
        ArgumentNullException.ThrowIfNull(slices);
        ArgumentNullException.ThrowIfNull(volumes);
        System.Threading.CancellationToken ct = parallel.CancellationToken;
        LayerPlan plan = p3.Plan.Layers;
        RegionGroupId? first = null;
        for (int r = 0; r < plan.GroupCount && first is null; r++)
        {
            var g = new RegionGroupId(r);
            RegionGroupKey key = plan.GroupKey(g);
            if (key.ObjectIndex == obj && key.Instance == inst && plan.LayerSet(g).Count > 0)
            {
                first = g;
            }
        }

        var input = new NormalLayerInput[layers.Count];
        var extra = new NormalObjectLayer[layers.Count];
        var pool = new GeoWorkspacePool();
        bool thickContact = contactSettings.ThickBridges && !contactSettings.Synced;
        for (int i = 0; i < layers.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var regions = new List<NormalRegionSlice>();
            var tops = new List<PolygonSet>();
            var bridges = new List<NormalBridgeRegion>();
            bool bridging = false;
            long bridgingSum = 0;
            GeoWorkspace ws = pool.Rent();
            try
            {
                var geo = new Infill.InfillGeometry(ws, ct);
                PolygonSet upper = i + 1 < layers.Count ? slices[i + 1] : PolygonSet.Empty;
                PolygonSet lower = i > 0 ? slices[i - 1] : PolygonSet.Empty;
                Dictionary<Infill.PrintingRegionId, PolygonSet>? upperSame = null, lowerSame = null; // 界面壳：按需求一次

                // 按层顶取（多头细网格上 layers 为细层，合层组在跳过的细层上没有层）。
                foreach (int slot in plan.SameInstanceSlotsAtZ(first!.Value, layers[i].TopNm))
                {
                    SliceUnitResult unit = p4[slot].Value ?? throw new InvalidOperationException("P4 slot missing");
                    Walls.WallUnitResult wallUnit = p5[slot].Value ?? throw new InvalidOperationException("P5 slot missing");
                    Infill.InfillUnitResult fillUnit = p6[slot].Value ?? throw new InvalidOperationException("P6 slot missing");
                    LayerSet set = plan.LayerSet(plan.UnitOfSlot(slot).Group);
                    for (int r = 0; r < unit.Regions.Length; r++)
                    {
                        LayerRegion lr = unit.Regions[r];
                        Walls.WallParameters wp = Walls.WallConfig.ReadWidths(walls(lr.Descriptor.Config), lr.Descriptor);
                        NormalBridgeCut? bridgeCut = null;

                        // 区域顶面：顶壳层数为 0 时原版不标 stTop〔Lix PrintObject.cpp detect_surfaces_type〕。
                        Infill.InfillParameters ip = Infill.InfillConfig.Read(infill(lr.Descriptor.Config), lr.Descriptor, set.Count, set[0].ThicknessNm, set);
                        if (ip.ClassifyByRegion)
                        {
                            // 界面壳〔OrcaSlicer 2.5.2 SupportMaterial.cpp：区域 stTop〕：逐打印区域（墙组成员按成员截面与参数）的顶面，各按自己的顶层数。
                            upperSame ??= i + 1 < layers.Count ? SameRegionAt(geo, plan, first!.Value, layers[i + 1].TopNm, p4) : null;
                            lowerSame ??= i > 0 ? SameRegionAt(geo, plan, first!.Value, layers[i - 1].TopNm, p4) : null;
                            (List<PolygonSet> rt, _) = Infill.Ironing.SupportContactsByRegion(geo, lr, ip,
                                cfg => Infill.InfillConfig.Read(infill(cfg), lr.Descriptor, set.Count, set[0].ThicknessNm, set), q => q.TopShellLayers > 0, upperSame, lower, lowerSame);
                            tops.AddRange(rt);
                        }
                        else if (ip.TopShellLayers > 0)
                        {
                            tops.Add(Infill.Ironing.TopSlices(geo, lr.XyCompensated, ip, upper, lower, i > 0));
                        }

                        // 厚桥裁剪数据：桥接层高 = 喷嘴径 × √bridge_flow（单头，即厚桥线径）〔Lix PrintRegion.cpp〕。
                        var bottomBridge = new List<PolygonSet>();
                        if (r < fillUnit.Regions.Length)
                        {
                            foreach (Infill.FillArea fa in fillUnit.Regions[r].Areas)
                            {
                                if (fa.Role == ExtrusionRole.Bridge)
                                {
                                    bottomBridge.Add(fa.Area);
                                }
                            }
                        }

                        // 悬垂墙只在 detect_overhang_wall = 1 时参与裁剪〔Lix SupportMaterial.cpp〕。
                        var overhangWalls = new List<NormalOverhangWall>();
                        ConfigRead<string> detectWall = walls(lr.Descriptor.Config).GetText(Walls.WallConfig.DetectOverhangWall);
                        if (r < wallUnit.Regions.Length && detectWall.IsOk && detectWall.Value.Trim() is "1" or "true")
                        {
                            foreach (Walls.WallLoop loop in wallUnit.Regions[r].Loops)
                            {
                                OverhangRuns(loop, overhangWalls);
                            }
                        }

                        bridges.Add(new NormalBridgeRegion(ip.ThickBridgeWidthNm, new SupportGeo(ws, ct).Union(bottomBridge), overhangWalls));

                        // 去桥数据（bridge_no_support）〔Lix SupportMaterial.cpp〕：全部墙线（墙环从首点断开并回到首点；Arachne 开放墙线、悬垂额外外墙原样；
                        // 间隙填充原版在 thin_fills，不计）、底桥填充面、内墙桥接流半宽 + 1 µm、外墙耗材喷嘴径一半（get_at(外墙耗材号 − 1)，越界取第 0 个）。
                        if (contactSettings.BridgeNoSupport)
                        {
                            List<Point2[]> perimeters = RegionPerimeters(wallUnit, r);
                            (long bridgeSpacing, long bridgeWidth) = Walls.WallConfig.PerimeterBridgeFlow(walls(lr.Descriptor.Config), lr.Descriptor);
                            ConfigView nv = infill(lr.Descriptor.Config);
                            int of = lr.Descriptor.FilamentOf(FilamentRole.OuterWall).Value;
                            ConfigRead<long> onz = nv.GetLengthNm("nozzle_diameter", of < nv.HeadCount ? of : 0);
                            long outerNozzle = onz.IsOk ? onz.Value : throw new InvalidOperationException("nozzle_diameter unreadable for bridge removal (bridge_no_support)");
                            bridgeCut = new NormalBridgeCut(perimeters, new SupportGeo(ws, ct).Union(bottomBridge),
                                (float)(0.5 * Math.Max(bridgeWidth, bridgeSpacing)) + 1000f, 0.5f * outerNozzle);
                        }

                        regions.Add(new NormalRegionSlice(lr.XyCompensated, wp.OuterWidthNm) { Bridges = bridgeCut });

                        // 本层有无桥接挤出与区域平均桥接层高（自由层高 + 厚桥的第二接触层用）〔Lix SupportMaterial.cpp has_bridging_extrusions〕：
                        // 悬垂墙段或底桥填充即为有；桥接层高 = 区域平均喷嘴径 × √bridge_flow，再按本层全部区域平均。区域平均喷嘴径照原版
                        // nozzle_dmr_avg：六个用途耗材号各取 nozzle_diameter 的第 (耗材号 − 1) 个元素（越界取第 0 个）求平均〔Lix PrintRegion.cpp〕。
                        // 只有自由层高 + 厚桥用到；同步层高或不开厚桥时不读。
                        if (thickContact)
                        {
                            bridging |= overhangWalls.Count > 0 || bottomBridge.Count > 0;
                            ConfigView iv = infill(lr.Descriptor.Config);
                            long nozzleSum = 0;
                            foreach (FilamentRole role in (ReadOnlySpan<FilamentRole>)[FilamentRole.OuterWall, FilamentRole.InnerWall, FilamentRole.Sparse, FilamentRole.Solid, FilamentRole.Top, FilamentRole.Bottom])
                            {
                                int f = lr.Descriptor.FilamentOf(role).Value;
                                ConfigRead<long> nz = iv.GetLengthNm("nozzle_diameter", f < iv.HeadCount ? f : 0); // get_at 越界取第 0 个
                                nozzleSum += nz.IsOk ? nz.Value : throw new InvalidOperationException("nozzle_diameter unreadable for the bridging height (D-SUP-003 3.5c)");
                            }

                            bridgingSum += Paths.BridgeFlow.ThickDiameterNm((long)Numerics.Rounding.HalfUp(nozzleSum, 6), ip.BridgeFlowRatio);
                        }
                    }
                }

                extra[i] = new NormalObjectLayer(new SupportGeo(ws, ct).Union(tops), bridges);
            }
            finally
            {
                pool.Return(ws);
            }

            input[i] = new NormalLayerInput(slices[i], regions, layers[i].BottomNm, layers[i].TopNm)
            {
                BridgingHeightNm = bridging && bridges.Count > 0 ? (long)Numerics.Rounding.HalfUp(bridgingSum, bridges.Count) : 0,
            };
        }

        NormalContactResult contacts = NormalContacts.Detect(input, volumes.Enforcers, volumes.Blockers, contactSettings, parallel);
        return NormalLayers.Build(input, extra, contacts, layerSettings, parallel) with { DroppedBelowFirstLayer = contacts.DroppedBelowFirstLayer };
    }

    /// <summary>
    /// 墙环中的悬垂段（原版 <c>ExtrusionLoop</c> 中角色为 <c>erOverhangPerimeter</c> 的路径〔Lix SupportMaterial.cpp〕）：原版环从接缝起按角色分段，
    /// 这里同样从接缝起把连续的悬垂段并成一条开线；整环都是悬垂时为闭环。线宽取环的线宽。
    /// </summary>
    private static void OverhangRuns(Walls.WallLoop loop, List<NormalOverhangWall> output)
    {
        if (loop.OverhangSegments is not { } flags)
        {
            return;
        }

        ReadOnlySpan<Point2> ring = loop.Ring;
        int n = ring.Length;
        bool all = true;
        for (int i = 0; i < n && all; i++)
        {
            all = flags[i];
        }

        if (all)
        {
            output.Add(new NormalOverhangWall(ring.ToArray(), true, loop.WidthNm));
            return;
        }

        var run = new List<Point2>();
        for (int t = 0; t < n; t++)
        {
            int i = (loop.SeamIndex + t) % n;
            if (flags[i])
            {
                if (run.Count == 0)
                {
                    run.Add(ring[i]);
                }

                run.Add(ring[(i + 1) % n]);
            }
            else if (run.Count > 0)
            {
                output.Add(new NormalOverhangWall([.. run], false, loop.WidthNm));
                run.Clear();
            }
        }

        if (run.Count > 0)
        {
            output.Add(new NormalOverhangWall([.. run], false, loop.WidthNm));
        }
    }

    /// <summary>
    /// 有机树生长的内部 / 测试入口：对一个复用组，在参照实例上做悬垂检测、建模型体积，再做尖端、顶盖、向下生长、合并、落模型与定点（<see cref="TreeGrowth.Grow"/>）。
    /// 输出为参照实例坐标下的树节点，组内各实例按 <see cref="SupportReuseGroup.Copies"/> 平移复用。参照实例没有可打印层时 null。
    /// </summary>
    /// <summary>W-SUP-002 的消息：层号未知时取 <c>unknown_layer</c> 变体。</summary>
    private static Messages.MessageText KernelFallbackMessage(string name, string instance, KernelFallback f) => f.Layer >= 0
        ? Messages.MessageTable.Text(
            "W-SUP-002.layer",
            ("object", name),
            ("instance", instance),
            ("layer", FormattableString.Invariant($"{f.Layer + 1}")),
            ("count", FormattableString.Invariant($"{f.Count}")),
            ("operation", f.Operation))
        : Messages.MessageTable.Text(
            "W-SUP-002.unknown_layer",
            ("object", name),
            ("instance", instance),
            ("count", FormattableString.Invariant($"{f.Count}")),
            ("operation", f.Operation));

    /// <summary>
    /// 不重叠断言在生产中削过的层（ADR-057 4.2）：每层一条黄色 <c>E-SELFCHECK.support_overlap</c>（不拦打印，D-UI-029 仅调试），附层号、层顶 Z 与削掉的面积。
    /// 位置不带序号，物体写进说明（同本阶段其他警告）。严格模式下断言照旧抛，表恒为空。
    /// </summary>
    private static void WarnOverlapTrims(PipelineRun run, string name, string instance, IReadOnlyList<SupportOverlapTrim> trims)
    {
        foreach (SupportOverlapTrim t in trims)
        {
            run.StageWarnings.Warn(SelfCheckWarnings.SelfCheck, default, Messages.MessageTable.Text(
                "E-SELFCHECK.support_overlap",
                ("object", name),
                ("instance", instance),
                ("layer", FormattableString.Invariant($"{t.Layer + 1}")),
                ("z", FormattableString.Invariant($"{t.PrintZNm / 1e6:0.###}")),
                ("area_mm2", FormattableString.Invariant($"{t.AreaNm2 / 1e12:0.######}"))));
        }
    }

    internal static TreeGrowthResult? GrowOrganicTrees(
        SliceStageOutput p3, ReadOnlySpan<UnitSlot<SliceUnitResult>> p4, SupportReuseGroup group, OverhangDetectionSettings detection,
        TreeGrowthSettings growth, ModelVolumeEnvironment environment, System.Threading.Tasks.ParallelOptions parallel)
    {
        ArgumentNullException.ThrowIfNull(p3);
        ArgumentNullException.ThrowIfNull(group);
        ArgumentNullException.ThrowIfNull(detection);
        ArgumentNullException.ThrowIfNull(growth);
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(parallel);
        OverhangResult overhangs = DetectOverhangs(p3, p4, group.ObjectIndex, group.Reference, detection, parallel);
        if (overhangs.Layers.Count == 0
            || BuildModelVolumes(p3, p4, group, ModelVolumeSettings.From(growth.Tree), environment, parallel.CancellationToken, new Geo.Region.Clipper.Clipper1Channel()) is not ModelVolumes volumes)
        {
            return null;
        }

        return TreeGrowth.Grow(overhangs, volumes, growth, parallel);
    }

    /// <summary>
    /// 有机树支撑整盘的内部 / 测试入口：逐物体逐复用组做检测、体积、生长、平滑与避碰、扫管切片、根部（底部接触 / 向下补层）、
    /// 逐层组装（基体、接触 / 界面、过渡、底部接触、首层法兰、brim 区、碰撞与床外扣除）与断言（照原版不做悬空删除），平移复用后记下两个实例的支撑 / 筏压叠的第一处
    /// （不拒切）。结果为"支撑层集合"契约（<see cref="SupportPlan"/>）与各组报告。
    /// </summary>
    internal static OrganicSupportResult BuildOrganicSupport(
        SliceStageOutput p3, ReadOnlySpan<UnitSlot<SliceUnitResult>> p4, Func<ObjectIndex, OrganicSupport.ObjectSettings?> settingsFor,
        ModelVolumeEnvironment environment, System.Threading.Tasks.ParallelOptions parallel) =>
        OrganicSupport.BuildPlate(p3, p4, settingsFor, environment, parallel);

    private static bool HasPaintedEnforcers(PreparedScene scene)
    {
        if (scene.OtherPaintSources is null)
        {
            return false;
        }

        foreach (PreparedPart p in scene.Parts)
        {
            if (HasPaintedEnforcer(scene, p))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasPaintedEnforcer(PreparedScene scene, PreparedPart p) =>
        p.Kind == ScenePartKind.Printable
        && scene.OtherPaintSources is { } sources
        && sources.TryGetValue((p.ObjectIndex.Value, p.InstanceIndex.Value, p.PartIndex.Value), out (Mdl.Part Part, Mdl.Instance Instance) src)
        && Mdl.PaintTree.Facets(src.Part, SupportPaintAttribute).Exists(f => f.State == 1);

    private const string SupportPaintAttribute = "paint_supports";

    /// <summary>
    /// 实例的阻断 / 增强区并入涂装支撑面〔Lix PrintObject.cpp <c>project_and_append_custom_facets</c>〕：实例的各模型零件按零件次序，
    /// 取 <c>paint_supports</c> 的严格面片（状态 1 强制、2 阻断）〔TriangleSelector.cpp <c>get_facets_strict</c>〕，在与 <see cref="SliceVolumes"/> 同一组切片高度上
    /// 做平板投影、只取朝下的面投到其上方的切片平面〔TriangleMeshSlicer.cpp <c>slice_mesh_slabs</c>，<c>out_top</c> 为空〕，逐层并入体积切片（原版逐层追加环，
    /// 用处都按非零环绕求并，这里直接求并）。强制面同时收集竖直三角形的重心作竖直强制点（z 换成相对 z_b）；阻断面不收集〔Lix TreeSupport.cpp〕。
    /// 没有带支撑涂装的零件时原样返回。模型体积（树的避让 / 断言）只用阻断体，不经本方法〔TreeModelVolumes 的 anti_overhang 只取 <c>slice_support_blockers</c>〕。
    /// </summary>
    internal static SupportVolumeLayers WithPaint(SlicePlan plan, SupportVolumeLayers volumes, System.Threading.Tasks.ParallelOptions parallel)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(volumes);
        ArgumentNullException.ThrowIfNull(parallel);
        PreparedScene scene = plan.Scene;
        if (scene.OtherPaintSources is not { } sources)
        {
            return volumes;
        }

        GroupPlan? first = null;
        foreach (GroupPlan g in plan.Groups)
        {
            if (g.Key.ObjectIndex == volumes.ObjectIndex && g.Key.Instance == volumes.Instance && g.Id == g.FirstGroupOfInstance)
            {
                first = g;
                break;
            }
        }

        if (first is null)
        {
            return volumes;
        }

        System.Threading.CancellationToken ct = parallel.CancellationToken;
        int n = first.Layers.Count;
        var heights = new long[n];
        for (int i = 0; i < n; i++)
        {
            heights[i] = first.ZBase + first.Layers[i].SliceZNm;
        }

        var enforcerRings = new List<Point2[]>?[n];
        var blockerRings = new List<Point2[]>?[n];
        var vertical = new List<Point3>();
        bool anyEnforcer = false, anyBlocker = false;
        foreach (PreparedPart p in scene.Parts)
        {
            ct.ThrowIfCancellationRequested();
            if (p.ObjectIndex != volumes.ObjectIndex || p.InstanceIndex != volumes.Instance || p.Kind != ScenePartKind.Printable
                || !sources.TryGetValue((p.ObjectIndex.Value, p.InstanceIndex.Value, p.PartIndex.Value), out (Mdl.Part Part, Mdl.Instance Instance) src)
                || Mdl.PaintTree.Strings(src.Part.Mesh, SupportPaintAttribute) is null)
            {
                continue;
            }

            Slicing.Paint.PaintSurface surface = Slicing.Paint.PaintFrame.Surface(src.Part, src.Instance, scene.TaskOffset, 3, SupportPaintAttribute);
            if (surface.TrianglesByState[1].Length > 0)
            {
                (_, List<Point2[]>?[] bottom) = Slicing.Paint.PaintSlabs.Slice(
                    surface.Vertices, surface.TrianglesByState[1], surface.Mirrored, heights, parallel.MaxDegreeOfParallelism, ct, vertical);
                anyEnforcer |= Append(enforcerRings, bottom);
            }

            if (surface.TrianglesByState[2].Length > 0)
            {
                (_, List<Point2[]>?[] bottom) = Slicing.Paint.PaintSlabs.Slice(
                    surface.Vertices, surface.TrianglesByState[2], surface.Mirrored, heights, parallel.MaxDegreeOfParallelism, ct);
                anyBlocker |= Append(blockerRings, bottom);
            }
        }

        if (!anyEnforcer && !anyBlocker && vertical.Count == 0)
        {
            return volumes;
        }

        var points = new Point3[vertical.Count];
        for (int k = 0; k < points.Length; k++)
        {
            points[k] = vertical[k] with { Z = vertical[k].Z - first.ZBase };
        }

        return volumes with
        {
            Enforcers = anyEnforcer ? Merge(volumes.Enforcers, enforcerRings, ct) : volumes.Enforcers,
            Blockers = anyBlocker ? Merge(volumes.Blockers, blockerRings, ct) : volumes.Blockers,
            VerticalEnforcerPoints = points,
        };
    }

    /// <summary>把一个零件逐层的投影环追加到累计表；有任一环时为 true。</summary>
    private static bool Append(List<Point2[]>?[] into, List<Point2[]>?[] rings)
    {
        bool any = false;
        for (int i = 0; i < into.Length && i < rings.Length; i++)
        {
            if (rings[i] is { Count: > 0 } r)
            {
                (into[i] ??= []).AddRange(r);
                any = true;
            }
        }

        return any;
    }

    /// <summary>逐层把体积切片（可以比层数短或为空）与涂装投影环按非零环绕求并。</summary>
    private static PolygonSet[] Merge(IReadOnlyList<PolygonSet> volumes, List<Point2[]>?[] painted, System.Threading.CancellationToken ct)
    {
        var result = new PolygonSet[painted.Length];
        for (int i = 0; i < result.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            PolygonSet v = i < volumes.Count ? volumes[i] : PolygonSet.Empty;
            if (painted[i] is not { Count: > 0 } extra)
            {
                result[i] = v;
                continue;
            }

            var rings = new List<Point2[]>(extra);
            for (int q = 0; q < v.Count; q++)
            {
                rings.AddRange(v[q].Rings());
            }

            result[i] = RegionOps.Union(RingInput.FromRings(rings), FillRule.NonZero, default);
        }

        return result;
    }

    /// <summary>
    /// 一个实例的支撑阻断 / 增强区：在实例第一个区域组的层网格（物体层网格）上切该实例的阻断体与增强体，
    /// 每层各求该类零件截面之并（非零环绕，等价于原版逐零件切片后合并〔Lix PrintObjectSlice.cpp，切片参数取缺省、无闭运算〕）。
    /// 不开支撑时不调用（原版不切）。
    /// </summary>
    internal static SupportVolumeLayers SliceVolumes(SlicePlan plan, ObjectIndex obj, InstanceIndex inst, System.Threading.CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(plan);
        GroupPlan? first = null;
        foreach (GroupPlan g in plan.Groups)
        {
            if (g.Key.ObjectIndex == obj && g.Key.Instance == inst && g.Id == g.FirstGroupOfInstance)
            {
                first = g;
                break;
            }
        }

        if (first is null)
        {
            return new SupportVolumeLayers(obj, inst, [], []);
        }

        var heights = new long[first.Layers.Count];
        for (int i = 0; i < heights.Length; i++)
        {
            heights[i] = first.ZBase + first.Layers[i].SliceZNm;
        }

        IReadOnlyList<PreparedPart> parts = plan.Scene.Parts;
        var blockers = new List<PlaneSlicer>();
        var enforcers = new List<PlaneSlicer>();
        foreach (PreparedPart p in parts)
        {
            if (p.ObjectIndex != obj || p.InstanceIndex != inst || p.Mesh.TriangleCount == 0)
            {
                continue;
            }

            if (p.Kind == ScenePartKind.SupportBlocker)
            {
                blockers.Add(new PlaneSlicer(p.Mesh, heights));
            }
            else if (p.Kind == ScenePartKind.SupportEnforcer)
            {
                enforcers.Add(new PlaneSlicer(p.Mesh, heights));
            }
        }

        SliceSettings s = plan.Settings;
        PolygonSet[] Layers(List<PlaneSlicer> slicers)
        {
            var result = new PolygonSet[heights.Length];
            for (int i = 0; i < heights.Length; i++)
            {
                cancellation.ThrowIfCancellationRequested();
                var rings = new List<RawRing>();
                foreach (PlaneSlicer slicer in slicers)
                {
                    rings.AddRange(slicer.SliceAt(heights[i], s.Engine.CloseDistanceNm, s.Engine.OpenChains, cancellation).Rings);
                }

                result[i] = SectionBuilder.Build([.. rings], SlicingMode.Regular, s.Boolean);
            }

            return result;
        }

        return new SupportVolumeLayers(obj, inst, blockers.Count == 0 ? [] : Layers(blockers), enforcers.Count == 0 ? [] : Layers(enforcers));
    }
}
