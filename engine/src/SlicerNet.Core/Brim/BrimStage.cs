using System;
using System.Collections.Generic;
using System.Globalization;
using SlicerNet.Core.Config;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Pipeline;
using SlicerNet.Core.Pipeline.Stages;
using SlicerNet.Core.Pipeline.Warnings;
using SlicerNet.Core.Slicing;
using SlicerNet.Core.ToolChange;

namespace SlicerNet.Core.Brim;

/// <summary>物体 brim 的警告码。</summary>
public static class BrimWarnings
{
    /// <summary>brim 区越出可打印区、被裁掉一部分。</summary>
    public static readonly WarningCode Clipped = new("W-BRIM-CLIPPED", StageIds.Brim, "S-BRIM-001 3.2.7");

    public static readonly WarningCode[] All = [Clipped];
}

/// <summary>
/// PB 物体 brim 阶段：全局、一个工作单元、只处理第 0 层。读 P0 零件网格（组高）、P3 第 0 层零件截面（宽度）、
/// P4 第 0 层 <see cref="LayerRegion.XyCompensated"/>（brim 区轮廓）与配置，发布 <see cref="BrimPlan"/>（P7 第 0 层、P7t 复查读取）。
/// </summary>
internal sealed class BrimStage : StageBody
{
    /// <summary>速度项 v 取这六个键的最大值（各取第一个元素）。</summary>
    internal static readonly string[] SpeedKeys =
        ["inner_wall_speed", "outer_wall_speed", "sparse_infill_speed", "internal_solid_infill_speed", "top_surface_speed", "support_speed"];

    /// <summary>物体覆盖时才参与 v 的两个小周长速度键（mm/s 或基准速度的百分比）。</summary>
    internal static readonly string[] SmallSpeedKeys = ["small_perimeter_speed", "small_support_perimeter_speed"];

    internal static readonly string[] Keys =
    [
        "brim_type", "brim_width", "brim_object_gap", "brim_ears_detection_length", "brim_ears_max_angle", "brim_ears_outer_only", "filament_type", "initial_layer_line_width", "initial_layer_print_height",
        "inner_wall_line_width", "line_width", // brim 线宽回落链
        "nozzle_diameter", "printable_area", "layer_height", "seam_gap", .. SpeedKeys, .. SmallSpeedKeys,
        "brim_use_efc_outline", "elefant_foot_compensation", "elefant_foot_compensation_layers", // 补偿后轮廓
        "combine_brims", "resolution", // 合并 brim
        ExtruderAreas.AreaKey, ExtruderAreas.HeightKey, // 床外环带按头取区域
    ];

    private readonly ConfigView _view;
    private readonly ConfigView? _towerView;
    private readonly IReadOnlyList<int> _usedFilaments;
    private readonly IPartFilaments _partFilaments;

    /// <param name="view">按 <see cref="Declaration"/> 构造的视图。</param>
    /// <param name="towerView">P7t 同一声明的视图（塔占地上界）；null 表示不扣塔（测试）。</param>
    /// <param name="usedFilaments">作业用到的逻辑耗材（P2 的 U_all，与塔预查同一集合）。</param>
    /// <param name="partFilaments">零件耗材（auto 宽度的 a 与 L_ref 只认写明了耗材的零件）。</param>
    internal BrimStage(ConfigView view, ConfigView? towerView, IReadOnlyList<int> usedFilaments, IPartFilaments partFilaments)
        : base(StageIds.Brim)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(usedFilaments);
        ArgumentNullException.ThrowIfNull(partFilaments);
        _view = view;
        _towerView = towerView;
        _usedFilaments = usedFilaments;
        _partFilaments = partFilaments;
    }

    /// <summary>
    /// 物体所在区域配置表项不是表项 0 时该表项按 <see cref="Declaration"/> 的视图（键为物体序号），只读 <c>brim_type</c>、<c>brim_width</c>、
    /// <c>brim_object_gap</c>（原版按物体配置），以及物体 0 的 brim 线宽回落链（<c>inner_wall_line_width</c>、<c>line_width</c>）。为空时全部物体取全局值。
    /// </summary>
    internal IReadOnlyDictionary<int, ConfigView>? ObjectViews { get; init; }

    /// <summary>物体层高 H_o：塔占地上界的层高与 P2 预查同一函数求。</summary>
    internal IReadOnlyDictionary<int, long> ObjectLayers { get; init; } = new Dictionary<int, long>();

    /// <summary>各逻辑耗材所在的头（0 起，P1 生效的 <c>filament_map</c>）；为空时床外环带一律按床（测试）。</summary>
    internal IReadOnlyList<int> FilamentHeads { get; init; } = [];

    /// <summary>有混色虚拟号时的物理耗材数 N；为 null 时没有虚拟号。</summary>
    internal int? MixedPhysical { get; init; }

    /// <summary>各物体物体层自己写了的速度键与原文（<see cref="Pipeline.RegionConfigTable.ObjectSpeedSettings"/>）；自动 brim 的物体速度按它覆盖。为空时全部物体取全局速度。</summary>
    internal IReadOnlyDictionary<int, IReadOnlyDictionary<string, string>>? ObjectSpeeds { get; init; }

    public static ConfigReadDeclaration Declaration(ConfirmedDimensions dims)
    {
        ArgumentNullException.ThrowIfNull(dims);
        var keys = new List<(string, ConfigAccess)>();
        foreach (string k in Keys)
        {
            keys.Add((k, k == BedPolygon.Key ? ConfigAccess.Typed : ConfigAccess.Text)); // 可打印区按点读取（BedPolygon.Read）
        }

        return ConfigReadDeclaration.Create(StageRegistry.M4[StageIds.Brim].Name, keys, [], dims);
    }

    /// <summary>自动 brim 的宽度照公式取各速度的最大值：改速度就要重算，算出的 brim 通常相同，路径规划不必跟着重算（D-PERF-012 3.3）。</summary>
    internal override Func<object, object, bool>? SameOutput => static (a, b) => a is BrimPlan x && b is BrimPlan y && x.SameAs(y);

    public override void Execute(PipelineRun run)
    {
        ArgumentNullException.ThrowIfNull(run);

        // P6s → PB：支撑首层的实际出线足迹并入不出 brim 区（与塔占地同一入口，各多留 δ）。
        // 原版只在支撑耗材与 brim 耗材相同时并入；本引擎不分耗材一律并入（硬件安全偏离：不同耗材时原版 brim 可压在支撑首层上，重复挤出）。
        // 支撑计划为空（门槛之内恒为空、开关关闭）时不并入任何东西，brim 结果逐字节不变。测试图可以不装 P6s。
        PolygonSet supportFirst = PolygonSet.Empty;
        var supportFeet = new List<(ObjectRef Owner, PolygonSet Foot)>();
        if (run.TryUpstream(StageIds.Support, out Support.SupportPlan? support) && !support.IsEmpty)
        {
            var parts = new List<PolygonSet>();
            foreach (Support.InstanceSupport s in support.Instances)
            {
                foreach (Support.SupportLayer l in s.Layers)
                {
                    if (l.ObjectLayer == 0 && l.Units.Count > 0)
                    {
                        PolygonSet f = Support.SupportToolpaths.Footprint(l.Units, null, run.Options.Cancellation);
                        parts.Add(f);
                        supportFeet.Add((new ObjectRef(s.ObjectIndex, s.Instance), f));
                    }
                }
            }

            supportFirst = new Support.SupportGeo(null, run.Options.Cancellation).Union(parts);
        }

        ObjectTable objects = run.Objects ?? throw new InvalidOperationException("object table not available at the brim stage");

        // 物体 brim 三键逐物体：全部物体都不出 brim 时直接发布空计划。
        // 有筏的物体不出 brim，按 no_brim 处理（仍是他件 brim 的不出 brim 区）〔照 Lix Print.hpp has_brim() 含 !has_raft()〕。
        IReadOnlyDictionary<int, Slicing.RaftPlan>? rafts = run.Upstream<SliceStageOutput>(StageIds.Slice).Rafts;
        var perObject = new Dictionary<int, ObjectBrim>();
        bool anyType = false;
        foreach (ObjectInfo obj in objects.Objects)
        {
            ObjectBrim ob = ObjectBrimOf(obj.Index);
            if (rafts is not null && rafts.ContainsKey(obj.Index.Value))
            {
                ob = ob with { Type = "no_brim", WidthNm = 0, SpeedMmS = 0 };
            }

            perObject[obj.Index.Value] = ob with { Efc = (rafts is null || !rafts.ContainsKey(obj.Index.Value)) && EfcOutline(obj.Index) };
            anyType |= ob.Type != "no_brim";
        }

        if (!anyType)
        {
            run.Publish(BrimPlan.Empty);
            return;
        }

        PreparedScene scene = run.Upstream<PreparedScene>(StageIds.Load);
        SliceStageOutput p3 = run.Upstream<SliceStageOutput>(StageIds.Slice);
        UnitSlot<SliceUnitResult>[] p4 = run.Upstream<UnitSlot<SliceUnitResult>[]>(StageIds.Regions);
        LayerPlan plan = p3.Plan.Layers;

        long h0 = Nm(Number("initial_layer_print_height"));
        string[] types = SupportRuleEval.Elements(Text("filament_type"));

        // 线宽按第一个区域所在头的喷嘴直径换算（照 Lix Print.cpp）。
        (long w, long p) = (0, 0);
        long loopClip = 0;
        // 两段（切片不得变慢）：先只求宽度岛；全部为 0 时直接发布空计划，不求各实例的轮廓之并。
        var collected = new List<(ObjectRef Owner, InstanceData Data, List<(Polygon Island, long Width)>? Islands)>();
        bool anyBrim = false;
        foreach (ObjectInfo obj in objects.Objects)
        {
            ObjectBrim ob = perObject[obj.Index.Value];
            foreach (ObjectInstanceInfo inst in obj.Instances)
            {
                run.Options.Cancellation.ThrowIfCancellationRequested();
                InstanceData d = Collect(plan, p3, p4, scene, obj, inst, types, _partFilaments, ob.Efc);
                if (d.OutlineRings.Count == 0)
                {
                    continue;
                }

                if (w == 0)
                {
                    w = LineWidthNm(d.FirstTool);
                    loopClip = SeamGapNm(d.FirstTool);
                    p = BrimSpacingNm(w, h0);
                }

                List<(Polygon Island, long Width)>? islands = null;
                if (ob.Type == "painted")
                {
                    // 手绘耳朵：外圈耳朵不看 brim_width，有耳朵即出〔Lix：has_brim 含 btPainted 且有点〕。
                    anyBrim |= PaintedEarsOf(scene, obj.Index, inst.Instance).Count > 0;
                }
                else if (ob.Type is "outer_only" or "inner_only" or "outer_and_inner" or "brim_ears")
                {
                    anyBrim |= OuterOnlyWidth(ob.WidthNm, p) > 0;
                }
                else if (ob.Type == "auto_brim")
                {
                    islands = WidthIslands(d, ob.SpeedMmS, p);
                    anyBrim |= islands.Exists(x => x.Width > 0);
                }

                collected.Add((new ObjectRef(obj.Index, inst.Instance), d, islands));
            }
        }

        if (!anyBrim)
        {
            run.Publish(BrimPlan.Empty);
            return;
        }

        // 不出 brim 的实例也要传入：它的轮廓 ⊕ g 属于不出 brim 区，也是孤立块判定的物体岛。
        LayerSlices lslices = LayerSlices.For(p4, p3.Plan);
        var instances = new List<BrimGeometry.InstanceInput>(collected.Count);
        foreach ((ObjectRef owner, InstanceData d, List<(Polygon Island, long Width)>? islands) in collected)
        {
            run.Options.Cancellation.ThrowIfCancellationRequested();
            ObjectBrim ob = perObject[owner.ObjectIndex.Value];
            PolygonSet raw = lslices.At(owner, d.FirstTop) ?? PolygonSet.Empty; // 物体首层 lslices（Lix object->layers().front()->lslices）
            PolygonSet outline = d.EfcOutline ?? raw; // brim 的物体轮廓改用象脚补偿后的首层轮廓
            long wFixed = OuterOnlyWidth(ob.WidthNm, p);
            long[] widths = islands is not null ? MapWidths(outline, islands)
                : Filled(outline.Count, ob.Type is "outer_only" or "outer_and_inner" or "brim_ears" ? wFixed : 0); // no_brim、inner_only：外圈宽度 0，轮廓仍进不出 brim 区
            BrimGeometry.BrimShape? shape = ShapeOf(ob, wFixed);
            if (ob.Type == "painted")
            {
                List<PaintedEar> ears = PaintedEarsOf(scene, owner.ObjectIndex, owner.Instance);
                shape = shape! with { PaintedEars = d.EfcOutline is { } efc ? ProjectEars(ears, raw, efc) : ears };
            }

            instances.Add(new BrimGeometry.InstanceInput(owner, d.BrimFilament, outline, widths, ob.GapNm, shape));
        }

        Point2[]? bed = Bed(objects.Translation);
        PolygonSet blocked = TowerArea(objects, h0);
        if (supportFirst.Count > 0)
        {
            blocked = new Support.SupportGeo(null, run.Options.Cancellation).Union([blocked, supportFirst]);
        }

        bool combine = Text(_view, "combine_brims").Trim() == "1";
        double resolutionNm = Number(_view, "resolution") * 1_000_000.0; // 读入时已抬到 ≥ 0.001 mm
        List<InstanceBrim> brims = BrimGeometry.Build(instances, new BrimGeometry.Settings(0, w, p, blocked, bed, HeadBands(objects.Translation), combine, resolutionNm), run.Options.Cancellation); // 每个实例都带本物体的 gap（InstanceInput.GapNm）
        if (supportFeet.Count > 0)
        {
            CheckSupportAgainstBrim(supportFeet, brims, p, objects.Translation, run.Options.Cancellation);
        }

        foreach (InstanceBrim b in brims)
        {
            if (b.ClippedArea2 > 0)
            {
                // 位置不带序号（警告收尾不回填物体名，WarningAggregator 要求有序号必有名），物体写进说明。
                run.StageWarnings.Warn(BrimWarnings.Clipped, default, Messages.MessageTable.Text(
                    "W-BRIM-CLIPPED", ("object", objects[b.Owner.ObjectIndex].Name), ("instance", b.Owner.Instance.Value.ToString(CultureInfo.InvariantCulture))));
            }
        }

        run.Publish(new BrimPlan(w, p, h0, brims) { LoopClipNm = loopClip });
    }

    /// <summary>
    /// 一个物体的 brim 三键（<c>brim_width</c> 除 auto_brim、no_brim 外都读）与自动宽度用的最高速度（只在 auto_brim 下读；原版按物体取，Lix Model.cpp <c>findMaxSpeed</c>）；
    /// <see cref="Ears"/> 为 brim_ears 的耳朵参数与 <c>brim_ears_outer_only</c>（其余类型为 null）。
    /// </summary>
    private readonly record struct ObjectBrim(string Type, long WidthNm, long GapNm, double SpeedMmS, (BrimGeometry.BrimEars? Ears, bool OuterOnly)? Ears = null)
    {
        /// <summary>brim 跟随象脚补偿后的轮廓。</summary>
        public bool Efc { get; init; }
    }

    /// <summary>
    /// <c>brim_use_efc_outline</c> = 1 且 <c>elefant_foot_compensation</c> &gt; 0、<c>elefant_foot_compensation_layers</c> &gt; 0（有筏另由调用方排除）
    /// 〔Lix Brim.cpp <c>use_brim_efc_outline</c>〕。读物体视图（原版按物体配置）。
    /// </summary>
    private bool EfcOutline(ObjectIndex obj)
    {
        ConfigView view = ObjectViews is { } ov && ov.TryGetValue(obj.Value, out ConfigView? v) ? v : _view;
        return Text(view, "brim_use_efc_outline").Trim() == "1" && Number(view, "elefant_foot_compensation") > 0 && Number(view, "elefant_foot_compensation_layers") > 0;
    }

    /// <summary>
    /// 手绘耳朵投到补偿后轮廓〔Lix Brim.cpp〕：耳心落在原轮廓（补偿前）的某个岛内时，
    /// 投到该岛与补偿后轮廓之交的最近点上（交为空时投到整个补偿后轮廓）；最近点按各环逐边求（含孔），投影点按原版截断取整。补偿后轮廓为空时不动。
    /// </summary>
    private static List<PaintedEar> ProjectEars(List<PaintedEar> ears, PolygonSet raw, PolygonSet efc)
    {
        if (efc.Count == 0)
        {
            return ears;
        }

        var result = new List<PaintedEar>(ears.Count);
        foreach (PaintedEar e in ears)
        {
            PolygonSet target = efc;
            for (int k = 0; k < raw.Count; k++)
            {
                if (Predicates.PointInRings(e.Center, raw[k].Rings().ToArray(), FillRule.EvenOdd) == Containment.Inside)
                {
                    PolygonSet island = Support.ClassicGeo.IntersectEx(efc, PolygonSet.Create([raw[k]]));
                    target = island.Count > 0 ? island : efc;
                    break;
                }
            }

            result.Add(e with { Center = Closest(target, e.Center) });
        }

        return result;
    }

    /// <summary>点到区域各环各边的最近点（严格更近才替换，环序、边序同原版 <c>contour_or_hole(i).lines()</c>）。</summary>
    private static Point2 Closest(PolygonSet set, Point2 from)
    {
        double best = double.MaxValue;
        Point2 at = from;
        for (int k = 0; k < set.Count; k++)
        {
            foreach (Point2[] ring in set[k].Rings())
            {
                for (int i = 0; i < ring.Length; i++)
                {
                    Point2 a = ring[i], b = ring[(i + 1) % ring.Length];
                    double vx = b.X - a.X, vy = b.Y - a.Y, ax = from.X - a.X, ay = from.Y - a.Y;
                    double l2 = (vx * vx) + (vy * vy);
                    double t = l2 == 0 ? 0 : ((ax * vx) + (ay * vy)) / l2;
                    Point2 c;
                    double d2;
                    if (l2 == 0 || t <= 0)
                    {
                        c = a;
                        d2 = (ax * ax) + (ay * ay);
                    }
                    else if (t >= 1)
                    {
                        c = b;
                        double bx = from.X - b.X, by = from.Y - b.Y;
                        d2 = (bx * bx) + (by * by);
                    }
                    else
                    {
                        c = new Point2((long)(a.X + (t * vx)), (long)(a.Y + (t * vy)));
                        double px = (t * vx) - ax, py = (t * vy) - ay;
                        d2 = (px * px) + (py * py);
                    }

                    if (d2 < best)
                    {
                        best = d2;
                        at = c;
                    }
                }
            }
        }

        return at;
    }

    /// <summary>实例的手绘耳朵（P0 按 <see cref="Mdl.ModelObject.BrimPoints"/> 求出，任务坐标）；物体没有耳朵点时为空。</summary>
    private static List<PaintedEar> PaintedEarsOf(PreparedScene scene, ObjectIndex obj, InstanceIndex inst) =>
        scene.PaintedEars is { } all && all.TryGetValue((obj.Value, inst.Value), out List<PaintedEar>? ears) ? ears : [];

    /// <summary>
    /// 物体的 brim 形状〔Lix Brim.cpp〕：outer_only、auto_brim 为 null（只出外圈）；inner_only 只出内孔；outer_and_inner 内外都出；brim_ears 外圈出耳朵，
    /// <c>brim_ears_outer_only</c> = 0 时孔内也出耳朵；painted 同 brim_ears 的内外两旗，耳朵改为手绘点（由调用方填 <see cref="BrimGeometry.BrimShape.PaintedEars"/>）；
    /// no_brim 内外都不出。<paramref name="w"/> 为 W = ⌊brim_width / 2p⌋·2p。
    /// </summary>
    private static BrimGeometry.BrimShape? ShapeOf(ObjectBrim ob, long w) => ob.Type switch
    {
        "no_brim" => new BrimGeometry.BrimShape(false, false, 0, null),
        "inner_only" => new BrimGeometry.BrimShape(false, true, w, null),
        "outer_and_inner" => new BrimGeometry.BrimShape(true, true, w, null),
        "brim_ears" => new BrimGeometry.BrimShape(true, !ob.Ears!.Value.OuterOnly, w, ob.Ears.Value.Ears),
        "painted" => new BrimGeometry.BrimShape(true, !ob.Ears!.Value.OuterOnly, w, null),
        _ => null,
    };

    private ObjectBrim ObjectBrimOf(ObjectIndex obj)
    {
        ConfigView view = ObjectViews is { } ov && ov.TryGetValue(obj.Value, out ConfigView? v) ? v : _view;
        string type = Text(view, "brim_type");
        if (type is not ("no_brim" or "auto_brim" or "outer_only" or "inner_only" or "outer_and_inner" or "brim_ears" or "painted"))
        {
            // 其余取值由 P2 判不支持（BRIM_TYPE，逐区域视图）；走到这里是构造不一致。
            throw new PipelineFailureException("brim_type " + type + " reached the brim stage (S-BRIM-001 2)");
        }

        if (type == "no_brim")
        {
            // no_brim 物体的 gap 只用于不出 brim 区（他件的 brim 离它的距离），P2 不查它的取值：读不出或为负时取 0（不出 brim 区另有外轮廓 ⊕ 线距一圈）；带 % 照原版按数读。
            string[] e = SupportRuleEval.Elements(Text(view, "brim_object_gap"));
            long g = e.Length > 0 && SupportRuleEval.TryNumber(e[0], out double x, out _) && x > 0 && Numerics.LengthConversion.FromMm(x) is { IsOk: true } c ? c.Value : 0;
            return new ObjectBrim(type, 0, g, 0);
        }

        // painted 只读 brim_ears_outer_only（耳朵位置与半径来自手绘点）。
        (BrimGeometry.BrimEars?, bool)? ears = type == "brim_ears"
            ? (new BrimGeometry.BrimEars(Nm(Number(view, "brim_ears_detection_length")), Number(view, "brim_ears_max_angle")), Text(view, "brim_ears_outer_only").Trim() == "1")
            : type == "painted" ? (null, Text(view, "brim_ears_outer_only").Trim() == "1")
            : null;
        return new ObjectBrim(type, type == "auto_brim" ? 0 : Nm(Number(view, "brim_width")), Nm(Number(view, "brim_object_gap")), type == "auto_brim" ? SpeedMmS(obj) : 0, ears);
    }

    /// <summary>
    /// 支撑首层出线足迹与其他实例的实际 brim 圈足迹（圈 ⊕ p/2）按 5 µm 容差不得相交，命中即 <c>SUPPORT_CROSS_INSTANCE_OVERLAP</c> 拒切（不回退）；
    /// 与本实例自己的 brim 相交为构造不一致（70：不出 brim 区已含支撑首层）。P6s 那趟不按 brim 估计判，估计值只用于 S3 生成时多避让。
    /// </summary>
    internal static void CheckSupportAgainstBrim(List<(ObjectRef Owner, PolygonSet Foot)> feet, List<InstanceBrim> brims, long p, TaskTranslation tr, System.Threading.CancellationToken ct)
    {
        var ro = new RegionOptions { CancellationToken = ct };
        var oo = new OffsetOptions { Join = JoinKind.Round, ArcTolerance = 1000, Region = ro, ArcSide = ArcSide.Circumscribed };
        foreach (InstanceBrim b in brims)
        {
            if (b.Loops.Length == 0)
            {
                continue;
            }

            var lines = new List<Point2[]>(b.Loops.Length);
            foreach (BrimLoop l in b.Loops)
            {
                Point2[] pts = l.Points.ToArray();
                lines.Add([.. pts, pts[0]]);
            }

            // 圈 ⊕ p/2：圈按线距 p 排在 brim 区内，按线宽算的边缘越出 brim 区 (w − p)/2，是相邻线的正常叠边。
            PolygonSet band = RegionOps.OffsetPolylines(PolylineInput.FromLines(lines), Math.Max(1, p / 2), EndKind.Round, oo);
            foreach ((ObjectRef owner, PolygonSet foot) in feet)
            {
                ct.ThrowIfCancellationRequested();
                if (!RegionChecks.OverlapsBeyondTolerance(foot, band, Support.OrganicSupportSettings.OverlapToleranceNm))
                {
                    continue;
                }

                if (owner == b.Owner)
                {
                    throw new PipelineFailureException("object brim overlaps the first support layer of its own instance (S-BRIM-001 3.2.6; S-SUP-001 3.5.3)");
                }

                PolygonSet hit = RegionOps.Intersection(RingInput.FromSet(foot), FillRule.NonZero, RingInput.FromSet(band), FillRule.NonZero, ro);
                BoundingBox2 box = BoundingBox2.Empty;
                PolygonSet at = hit.Count > 0 ? hit : foot;
                for (int q = 0; q < at.Count; q++)
                {
                    foreach (Point2 v in at[q].Outer)
                    {
                        box = box.Include(v);
                    }
                }

                throw Support.OrganicSupport.Reject(owner.ObjectIndex, owner.Instance, 0, new Point2((box.Min.X + box.Max.X) / 2, (box.Min.Y + box.Max.Y) / 2), tr);
            }
        }
    }

    /// <summary>
    /// 一个实例的第 0 层数据：零件截面分组用的零件截面与耗材、组高、首层有截面的区域环（判定有无轮廓）、首层层顶（取共用 lslices）、brim 耗材、
    /// 第一个区域外墙耗材的头、材料系数 a、走缺省耗材的零件（其 L_ref 取表外值）。
    /// </summary>
    private readonly record struct InstanceData(
        List<(PartIndex Part, PolygonSet Section, FilamentId Filament)> Parts,
        List<Point2[]> OutlineRings,
        long FirstTop,
        FilamentId BrimFilament,
        int FirstTool,
        Dictionary<PartIndex, (long ZMin, long ZMax)> PartZ,
        double A,
        HashSet<PartIndex> DefaultParts,
        PolygonSet? EfcOutline);

    private static InstanceData Collect(
        LayerPlan plan, SliceStageOutput p3, UnitSlot<SliceUnitResult>[] p4, PreparedScene scene, ObjectInfo obj, ObjectInstanceInfo inst, string[] types,
        IPartFilaments partFilaments, bool efc)
    {
        var efcRings = efc ? new List<Point2[]>() : null;
        var regionFilaments = new HashSet<int>();
        var parts = new List<(PartIndex, PolygonSet, FilamentId)>();
        var outlineRings = new List<Point2[]>();
        long firstTop = long.MaxValue;
        int brim = int.MaxValue;
        int firstTool = -1;
        for (int r = 0; r < plan.GroupCount; r++)
        {
            var g = new RegionGroupId(r);
            RegionGroupKey key = plan.GroupKey(g);
            if (key.ObjectIndex != obj.Index || key.Instance != inst.Instance || plan.LayerSet(g).Count == 0)
            {
                continue;
            }

            int slot = plan.Slot(g, 0);
            firstTop = Math.Min(firstTop, plan.LayerSet(g)[0].TopNm);
            SliceRawResult raw = p3.Slots[slot].Value ?? throw new InvalidOperationException("P3 slot missing");
            foreach ((PartIndex part, PolygonSet section) in Slicing.MultiMaterial.MultiMaterialAssertions.PartSections(raw))
            {
                if (section.Count > 0)
                {
                    parts.Add((part, section, key.Filament));
                }
            }

            SliceUnitResult unit = p4[slot].Value ?? throw new InvalidOperationException("P4 slot missing");
            foreach (LayerRegion lr in unit.Regions)
            {
                if (lr.XyCompensated.Count == 0)
                {
                    continue;
                }

                regionFilaments.Add(lr.Descriptor.Filament.Value);
                // 第 0 层有挤出区域外墙耗材号的最小值〔Lix Print.cpp、ToolOrdering.cpp：首层有墙区域的外墙耗材，排序取首个〕。有挤出的区域按有墙计。
                if (lr.Descriptor.Roles?.Rings?.Outer is { } outerRings)
                {
                    // 外墙为分组图案：首层外墙耗材按各组展开计入〔Lix ToolOrdering.cpp first_layer_candidate〕，不计整串解析。
                    foreach ((FilamentId f, ToolId _) in outerRings.Ordered)
                    {
                        brim = Math.Min(brim, f.Value);
                    }
                }
                else
                {
                    brim = Math.Min(brim, (lr.Descriptor.Roles?.Filaments.OuterWall ?? lr.Descriptor.Filament).Value);
                }
                firstTool = firstTool < 0 ? (lr.Descriptor.Roles?.Tools.OuterWall ?? lr.Descriptor.Tool).Value : firstTool; // 线宽取外墙耗材的头
                for (int q = 0; q < lr.XyCompensated.Count; q++)
                {
                    outlineRings.AddRange(lr.XyCompensated[q].Rings());
                }

                if (efcRings is not null && lr.Compensated.Count > 0)
                {
                    // 首层各区域补偿后的面先各自闭运算 SCALED_EPSILON〔Lix Brim.cpp closing_ex(region->slices.surfaces, SCALED_EPSILON)〕
                    PolygonSet closed = Support.ClassicGeo.Offset2Ex(lr.Compensated, ScaledEpsilon, -ScaledEpsilon);
                    for (int q = 0; q < closed.Count; q++)
                    {
                        efcRings.AddRange(closed[q].Rings());
                    }
                }
            }
        }

        var partZ = new Dictionary<PartIndex, (long, long)>();
        var modelParts = new List<PartIndex>();
        foreach (PreparedPart pp in scene.Parts)
        {
            if (pp.ObjectIndex == obj.Index && pp.InstanceIndex == inst.Instance)
            {
                BoundingBox3 b = pp.Mesh.Bounds();
                partZ[pp.PartIndex] = (b.Min.Z, b.Max.Z);
                if (!pp.Kind.IsPreciseSeam())
                {
                    modelParts.Add(pp.PartIndex); // 精确接缝辅助体不打印，不参与 a
                }
            }
        }

        // a：物体全部零件按零件序，耗材写明（零件或物体的 extruder）且属于第 0 层有挤出区域的耗材集合者，最后一个的 a；
        // 走缺省耗材的零件匹配不上，全部匹配不上时 a = 1。〔Lix Brim.cpp、Model.cpp〕
        SlicerNet.Core.Collections.StableSort.Sort(modelParts, Comparer<PartIndex>.Create((x, y) => x.Value.CompareTo(y.Value)));
        double a = 1;
        var defaults = new HashSet<PartIndex>();
        foreach (PartIndex part in modelParts)
        {
            if (partFilaments.UsesDefault(obj.Index, part))
            {
                defaults.Add(part);
                continue;
            }

            FilamentId f = partFilaments.FilamentOf(obj.Index, part);
            if (regionFilaments.Contains(f.Value))
            {
                a = AutoBrimWidth.Material(TypeOf(types, f.Value)).A;
            }
        }

        PolygonSet? efcOutline = efcRings is null ? null : RegionOps.Union(RingInput.FromRings(efcRings), FillRule.NonZero, default);
        return new InstanceData(parts, outlineRings, firstTop, new FilamentId(brim == int.MaxValue ? 0 : brim), Math.Max(0, firstTool), partZ, a, defaults, efcOutline);
    }

    /// <summary>
    /// auto 宽度：零件分组、组截面、组高取组内零件网格合并包围盒的 Z 向尺寸、a 为体积序最后匹配、L_ref 取组内最小；
    /// 各组用 <see cref="AutoBrimWidth.Compute"/> 求逐岛宽度（映射到轮廓的岛见 <see cref="MapWidths"/>）。
    /// </summary>
    private List<(Polygon Island, long Width)> WidthIslands(InstanceData d, double v, long p)
    {
        string[] types = SupportRuleEval.Elements(Text("filament_type"));
        double a = d.A;
        var sections = new List<PolygonSet>(d.Parts.Count);
        foreach ((PartIndex _, PolygonSet s, FilamentId _) in d.Parts)
        {
            sections.Add(s);
        }

        var widthIslands = new List<(Polygon Island, long Width)>();
        foreach (List<int> group in AutoBrimWidth.Group(sections))
        {
            var rings = new List<Point2[]>();
            double lRef = 1250;
            long zMin = long.MaxValue, zMax = long.MinValue;
            foreach (int i in group)
            {
                for (int k = 0; k < sections[i].Count; k++)
                {
                    rings.AddRange(sections[i][k].Rings());
                }

                // 走缺省耗材的零件按表外值（Lix Model.cpp：缺省头号不在耗材表里）。零件耗材为混色虚拟号时同样不在表里
                // 〔Lix Model.cpp setExtruderParams 只登记 0…N〕。
                bool offTable = d.DefaultParts.Contains(d.Parts[i].Part) || (MixedPhysical is int n && d.Parts[i].Filament.Value >= n);
                lRef = Math.Min(lRef, offTable ? AutoBrimWidth.Material(string.Empty).LRef : AutoBrimWidth.Material(TypeOf(types, d.Parts[i].Filament.Value)).LRef);
                if (d.PartZ.TryGetValue(d.Parts[i].Part, out (long ZMin, long ZMax) z))
                {
                    zMin = Math.Min(zMin, z.ZMin);
                    zMax = Math.Max(zMax, z.ZMax);
                }
            }

            if (zMax < zMin)
            {
                throw new PipelineFailureException("brim group height not available (D-BRIM-001 3)");
            }

            PolygonSet e = RegionOps.Union(RingInput.FromRings(rings), FillRule.NonZero, default);
            // 组宽仍按组截面求，逐岛修正改按组截面与补偿后轮廓之交的各块〔Lix Brim.cpp〕。
            PolygonSet pieces = d.EfcOutline is { } efc ? Support.ClassicGeo.IntersectEx(efc, e) : e;
            (long _, IReadOnlyList<AutoBrimWidth.IslandWidth> islands) = AutoBrimWidth.Compute(new AutoBrimWidth.GroupInput(e, zMax - zMin, a, lRef), v, p, pieces);
            foreach (AutoBrimWidth.IslandWidth iw in islands)
            {
                widthIslands.Add((pieces[iw.Island], iw.WidthNm));
            }
        }

        return widthIslands;
    }

    /// <summary>宽度岛映射到轮廓的岛：与之相交的宽度岛取最大（XY 补偿为 0 时一一对应）。</summary>
    private static long[] MapWidths(PolygonSet outline, List<(Polygon Island, long Width)> widthIslands)
    {
        var widths = new long[outline.Count];
        for (int k = 0; k < widths.Length; k++)
        {
            Polygon o = outline[k];
            BoundingBox2 ob = BoundingBox2.Of(o.Outer);
            foreach ((Polygon island, long wi) in widthIslands)
            {
                if (wi <= widths[k])
                {
                    continue;
                }

                BoundingBox2 ib = BoundingBox2.Of(island.Outer);
                if (ib.Max.X < ob.Min.X || ib.Min.X > ob.Max.X || ib.Max.Y < ob.Min.Y || ib.Min.Y > ob.Max.Y)
                {
                    continue;
                }

                PolygonSet x = RegionOps.Intersection(RingInput.FromRings(o.Rings()), FillRule.NonZero, RingInput.FromRings(island.Rings()), FillRule.NonZero, default);
                if (SlicerNet.Core.Infill.Exact.Area2(x) != 0)
                {
                    widths[k] = wi;
                }
            }
        }

        return widths;
    }

    /// <summary>outer_only：W = ⌊brim_width / 2p⌋·2p，所有岛同宽，不做逐岛修正。</summary>
    /// <summary>原版 SCALED_EPSILON（nm）。</summary>
    private const float ScaledEpsilon = 100;

    private static long OuterOnlyWidth(long brimWidth, long p) => brimWidth <= 0 ? 0 : brimWidth / (2 * p) * (2 * p);

    private static long[] Filled(int n, long value)
    {
        var a = new long[n];
        Array.Fill(a, value);
        return a;
    }

    private static string TypeOf(string[] types, int filament) =>
        types.Length == 1 ? types[0] : filament < types.Length ? types[filament]
            : throw new PipelineFailureException("filament_type has no element for filament " + filament.ToString(CultureInfo.InvariantCulture));

    /// <summary>
    /// 速度 v：全局为六个速度键第一个元素的最大值，≤ 0 时取 250。物体视图（<paramref name="view"/> 不是全局视图）下照原版的物体覆盖算法〔Lix Model.cpp <c>findMaxSpeed</c>〕：
    /// 从全局值出发，物体层自己写了的键按键名字节序逐个替换为物体值；<c>inner_wall_speed</c> 被替换时外墙速度按全局两速之比缩放，<c>outer_wall_speed</c> 被替换时取物体值；
    /// 两个小周长速度换算成绝对值后才参与（未覆盖按 0）。"物体覆盖了该键"按物体层是否写了该键判定（<see cref="ObjectSpeeds"/>），与值是否等于全局无关，零件层的速度不参与。
    /// </summary>
    private double SpeedMmS(ObjectIndex obj)
    {
        double G(string k) => SpeedOf(_view, k);
        double perim = G("inner_wall_speed"), ext = G("outer_wall_speed"), inf = G("sparse_infill_speed"), solid = G("internal_solid_infill_speed"),
            top = G("top_surface_speed"), sup = G("support_speed"), small = 0, smallSup = 0;
        if (ObjectSpeeds is { } os && os.TryGetValue(obj.Value, out IReadOnlyDictionary<string, string>? mineAll))
        {
            foreach (string k in OverrideOrder)
            {
                if (!mineAll.TryGetValue(k, out string? text) || SupportRuleEval.Elements(text) is not [string mine, ..])
                {
                    continue;
                }

                switch (k)
                {
                    case "inner_wall_speed":
                        double g = G(k);
                        perim = SpeedOf(mine, k);
                        ext = g > 0 ? G("outer_wall_speed") / g * perim : ext; // 全局内墙速度为 0 时原版除以 0，这里不缩放
                        break;
                    case "outer_wall_speed": ext = SpeedOf(mine, k); break;
                    case "sparse_infill_speed": inf = SpeedOf(mine, k); break;
                    case "internal_solid_infill_speed": solid = SpeedOf(mine, k); break;
                    case "top_surface_speed": top = SpeedOf(mine, k); break;
                    case "support_speed": sup = SpeedOf(mine, k); break;
                    case "small_perimeter_speed": small = AbsSpeed(mine, ext); break;
                    case "small_support_perimeter_speed": smallSup = AbsSpeed(mine, sup); break;
                }
            }
        }

        double v = Math.Max(Math.Max(Math.Max(perim, ext), Math.Max(inf, solid)), Math.Max(Math.Max(top, sup), Math.Max(small, smallSup)));
        return v <= 0 ? 250 : v;
    }

    /// <summary>物体覆盖算法遍历八个速度键的次序：键名字节序（原版遍历物体配置键的次序）。</summary>
    internal static readonly string[] OverrideOrder =
    [
        "inner_wall_speed", "internal_solid_infill_speed", "outer_wall_speed", "small_perimeter_speed", "small_support_perimeter_speed",
        "sparse_infill_speed", "support_speed", "top_surface_speed",
    ];

    /// <summary>键的第一个元素文本；读不出或为空时 null。</summary>
    private static string? First(ConfigView view, string key)
    {
        ConfigRead<string> r = view.GetText(key);
        string[] e = r.IsOk ? SupportRuleEval.Elements(r.Value) : [];
        return e.Length > 0 ? e[0] : null;
    }

    /// <summary>速度键第一个元素（mm/s）；原版速度键是浮点数组，尾随的 % 不读，照原版按数读。</summary>
    private static double SpeedOf(ConfigView view, string key) => SpeedOf(First(view, key), key);

    private static double SpeedOf(string? t, string key)
    {
        if (t is null || !SupportRuleEval.TryPlainNumber(key, t, out double x))
        {
            throw new PipelineFailureException(key + " is not a number (S-BRIM-001 3.1.2)");
        }

        return x;
    }

    /// <summary>小周长速度换算为绝对值：百分数按 <paramref name="baseSpeed"/>；读不出按 0（不参与）。</summary>
    private static double AbsSpeed(string text, double baseSpeed) =>
        SupportRuleEval.TryNumber(text, out double x, out bool pct) ? (pct ? baseSpeed * x / 100 : x) : 0;

    /// <summary>
    /// w 照原版 brim 流量〔Lix Print.cpp <c>brim_flow</c>〕：全局 <c>initial_layer_line_width</c> → 第一个区域的 <c>inner_wall_line_width</c> → 第一个物体的
    /// <c>line_width</c>
    /// （取值 &gt; 0 的第一个，<see cref="LineWidthResolver.BrimSource"/>；按物体 0 所在表项的视图，<see cref="ObjectViews"/>），
    /// 百分比按头 <paramref name="tool"/> 的喷嘴直径；不是百分数且 ≤ 0 取自动线宽 1.125 × 喷嘴。
    /// </summary>
    private long LineWidthNm(int tool)
    {
        string[] nozzles = SupportRuleEval.Elements(Text("nozzle_diameter"));
        string nt = nozzles.Length == 0 ? throw new PipelineFailureException("nozzle_diameter missing") : nozzles[Math.Min(tool, nozzles.Length - 1)];
        // 喷嘴直径是浮点数组，尾随的 % 照原版不读；不为正时线宽无意义，照旧失败。
        if (!SupportRuleEval.TryPlainNumber("nozzle_diameter", nt, out double nozzle) || nozzle <= 0)
        {
            throw new PipelineFailureException("nozzle_diameter is not a positive number");
        }

        // 线宽键原版每头一列：取头 tool 的元素。
        (ConfigView wv0, string key) = LineWidthResolver.BrimSource(_view, LineWidthResolver.FirstObjectView(_view, ObjectViews), tool);
        ConfigRead<string> wt = wv0.GetHeadElementText(key, tool);
        if (!wt.IsOk || !SupportRuleEval.TryNumber(wt.Value, out double wv, out bool wPct))
        {
            throw new PipelineFailureException(key + " is not a number");
        }

        if (!wPct && wv <= 0)
        {
            return LineWidthResolver.AutoOfNozzleMm(LineWidthRole.Perimeter, nozzle) ?? throw new PipelineFailureException("brim auto line width out of range");
        }

        double w = wPct ? nozzle * wv / 100 : wv;
        return w > 0 ? Nm(w) : throw new PipelineFailureException(key + " resolves to a non-positive line width"); // 原版负线距（P2 已判 LINE_WIDTH）
    }

    /// <summary>
    /// brim 线距照原版 brim 流量的取法〔Lix Flow.cpp rounded_rectangle_extrusion_spacing（单精度 w − h·float(1 − π/4)）；
    /// scaled_spacing = coord_t(scale_(spacing))，截断〕。
    /// </summary>
    private static long BrimSpacingNm(long widthNm, long heightNm)
    {
        float s = (float)(widthNm / 1e6) - ((float)(heightNm / 1e6) * (float)(1.0 - (0.25 * Math.PI)));
        return (long)(s / 0.000001);
    }

    /// <summary>
    /// 每圈末端剪去的长度：<c>seam_gap</c> 的绝对值，百分比按头 <paramref name="tool"/> 的喷嘴直径（与线宽同一个头）〔Lix GCode.cpp：
    /// brim 经 extrude_loop，clip_length = scale_(seam_gap.get_abs_value(nozzle_diameter))；首层有 brim 时不开螺旋，剪环恒开〕。
    /// </summary>
    private long SeamGapNm(int tool)
    {
        string[] nozzles = SupportRuleEval.Elements(Text("nozzle_diameter"));
        string nt = nozzles.Length == 0 ? throw new PipelineFailureException("nozzle_diameter missing") : nozzles[Math.Min(tool, nozzles.Length - 1)];
        string[] gaps = SupportRuleEval.Elements(Text("seam_gap"));
        if (!SupportRuleEval.TryPlainNumber("nozzle_diameter", nt, out double nozzle) || gaps.Length == 0 || !SupportRuleEval.TryNumber(gaps[0], out double gap, out bool pct))
        {
            throw new PipelineFailureException("seam_gap is not a number");
        }

        return Math.Max(0, Nm(pct ? nozzle * gap / 100 : gap));
    }

    /// <summary>
    /// 床外环带按 brim 耗材所在头的区域〔Lix Brim.cpp get_extruder_printable_polygons，未配置时各头为床〕：
    /// 多头机且该头有矩形区域时为该区域（任务坐标、逆时针，不与床相交），否则 null（按床）。未配置时整个函数为 null，输出不变。
    /// </summary>
    private Func<FilamentId, Point2[]?>? HeadBands(TaskTranslation tr)
    {
        ExtruderAreas areas = ExtruderAreas.Read(_view, (key, value, message) => new PipelineFailureException(key + ": " + message));
        if (!areas.MultiHead || areas.AreaCount == 0 || FilamentHeads.Count == 0)
        {
            return null;
        }

        var polys = new Point2[]?[areas.AreaCount];
        for (int h = 0; h < polys.Length; h++)
        {
            if (areas.HeadArea(h) is BoundingBox2 r)
            {
                polys[h] = [tr.ToInternal(r.Min), tr.ToInternal(new Point2(r.Max.X, r.Min.Y)), tr.ToInternal(r.Max), tr.ToInternal(new Point2(r.Min.X, r.Max.Y))];
            }
        }

        return f => f.Value < FilamentHeads.Count && FilamentHeads[f.Value] is int h && h >= 0 && h < polys.Length ? polys[h] : null;
    }

    /// <summary>可打印区（任务坐标）；读不出或不合格时 null（P2 已判 BED_SHAPE，不会到这里）。</summary>
    private Point2[]? Bed(TaskTranslation tr)
    {
        ConfigRead<Point2[]?> r = BedPolygon.Read(_view, out string _);
        if (!r.IsOk || r.Value is not Point2[] pts)
        {
            return null;
        }

        var o = new Point2[pts.Length];
        for (int i = 0; i < pts.Length; i++)
        {
            o[i] = tr.ToInternal(pts[i]);
        }

        if (Predicates.Orientation(o) < 0)
        {
            Array.Reverse(o);
        }

        return o;
    }

    /// <summary>塔占地上界（P2 塔预查同一上界，含塔 brim 外延）；无塔时为空。</summary>
    private PolygonSet TowerArea(ObjectTable objects, long firstLayerNm)
    {
        if (_towerView is null || TowerPreCheck.EdgeUpperBoundOrNull(_towerView, _usedFilaments, objects, firstLayerNm, SupportAndPreSliceStage.TowerLayerNm(objects, ObjectLayers, Nm(Number("layer_height")))) is not RectNm r)
        {
            return PolygonSet.Empty;
        }

        Point2[] rect = [new(r.MinX, r.MinY), new(r.MaxX, r.MinY), new(r.MaxX, r.MaxY), new(r.MinX, r.MaxY)];
        return PolygonSet.Create([(rect, Array.Empty<Point2[]>())]);
    }

    private string Text(string key) => Text(_view, key);

    private static string Text(ConfigView view, string key)
    {
        ConfigRead<string> r = view.GetText(key);
        return r.IsOk ? r.Value : throw new PipelineFailureException(key + " cannot be read (S-BRIM-001 9.1)");
    }

    private double Number(string key) => Number(_view, key);

    private static double Number(ConfigView view, string key)
    {
        string[] e = SupportRuleEval.Elements(Text(view, key));
        // 带 % 照原版按数读（浮点键尾随的 % 不读）。
        if (e.Length == 0 || !SupportRuleEval.TryNumber(e[0], out double x, out _))
        {
            throw new PipelineFailureException(key + " is not a number (S-BRIM-001 9.1)");
        }

        return x;
    }

    private static long Nm(double mm)
    {
        Numerics.ConversionResult r = Numerics.LengthConversion.FromMm(mm);
        return r.IsOk ? r.Value : throw new PipelineFailureException("length out of range (S-BRIM-001 9.1)");
    }
}
