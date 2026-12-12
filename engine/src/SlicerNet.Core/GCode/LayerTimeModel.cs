using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Paths;
using SlicerNet.Core.Slicing;
using SlicerNet.Core.ToolChange;

namespace SlicerNet.Core.GCode;

internal enum LayerTimeKind : byte
{
    /// <summary>不受降速影响：空驶、抬升、擦嘴、塔段、换刀片段中的运动，以及开关为 0 的耗材的对象挤出。</summary>
    Fixed,

    /// <summary>可封顶：开关为 1 的耗材的对象挤出。</summary>
    Capable,

    /// <summary>只有 E 的行（回抽、回填）；时间 = 量 ÷ 速度。</summary>
    EOnly,
}

/// <summary>
/// 一段运动：长度（mm；只有 E 时为 E 量）、速度（mm/s，降速前）、类别；可封顶项带所属逻辑耗材号（其余为 −1）。
/// <paramref name="ObjectExtrusion"/> 标出对象路径的挤出段：螺旋花瓶启用层只计这些（原版冷却在螺旋后处理之后，空驶、回抽、擦嘴已删去）。
/// </summary>
/// <paramref name="NoMarker"/>：对象挤出段但原版不带降速标记（参与冷却降速的悬垂门槛判为不参与，D-CFG-015 2.2）——不可降速，也不开始本层计时。
internal readonly record struct LayerTimeTerm(double LengthMm, double SpeedMmS, LayerTimeKind Kind, int Filament = -1, bool ObjectExtrusion = false, bool NoMarker = false);

internal sealed class LayerTimeTerms
{
    /// <summary>
    /// 去掉本层第一个对象挤出段（带 <c>;_EXTRUDE_SET_SPEED</c> 的挤出与其速度行）之前的各项：原版冷却缓冲中这些行计时为 0〔照 Lix CoolingBuffer.cpp〕。没有对象挤出的层全部去掉。
    /// </summary>
    internal LayerTimeTerms FromFirstObjectExtrusion()
    {
        int first = 0;
        while (first < Terms.Count && (!Terms[first].ObjectExtrusion || Terms[first].NoMarker))
        {
            first++;
        }

        if (first == 0)
        {
            return this;
        }

        var kept = new List<LayerTimeTerm>(Terms.Count - first);
        for (int i = first; i < Terms.Count; i++)
        {
            kept.Add(Terms[i]);
        }

        return new LayerTimeTerms([.. kept], [.. Extruding]);
    }

    internal LayerTimeTerms ObjectExtrusionsOnly()
    {
        var kept = new List<LayerTimeTerm>(Terms.Count);
        foreach (LayerTimeTerm t in Terms)
        {
            if (t.ObjectExtrusion)
            {
                kept.Add(t);
            }
        }

        return new LayerTimeTerms([.. kept], [.. Extruding]);
    }

    internal LayerTimeTerms(LayerTimeTerm[] terms, bool[] extruding)
    {
        Terms = terms;
        Extruding = extruding;
    }

    public IReadOnlyList<LayerTimeTerm> Terms { get; }

    /// <summary>按逻辑耗材号：本层是否有挤出。</summary>
    public IReadOnlyList<bool> Extruding { get; }
}

/// <summary>写出器在构造计划时刻的状态（只读快照）。坐标为热床坐标 nm，未知为 null。</summary>
internal sealed record LayerTimeStart
{
    public long? X { get; init; }

    public long? Y { get; init; }

    public long? Z { get; init; }

    /// <summary>当前 F（mm/min）；未知为 0。</summary>
    public double FeedMmPerMin { get; init; }

    public required FilamentId Tool { get; init; }

    /// <summary>各耗材的已回抽量（nm）；复制一份。</summary>
    public required long[] Retracted { get; init; }

    /// <summary>上一条对象路径（擦嘴用）；塔段之后为 null。</summary>
    public ExtrusionPath? LastPath { get; init; }

    public int LastPathLayer { get; init; }

    public Point2? LastLoopWipeStart { get; init; }

    public bool LastWipeUsed { get; init; }

    public bool InTower { get; init; }

    /// <summary>写出器的最近一串对象挤出（离塔擦嘴速度来源）。</summary>
    public (ExtrusionPath Path, int Layer, FilamentSettings Fil, WriterSettings Settings)? WipeSpeedSource { get; init; }

    public long HMaxNm { get; init; }

    /// <summary>上一层最后一个对象片段尚未结束（END 推迟到本层层头）。</summary>
    public bool SegmentOpen { get; init; }

    public bool AfterExit { get; init; }

    public bool LiftAfterHeaderOnly { get; init; }

    /// <summary>写出器的上一条非缝隙填充的对象挤出角色（<c>retract_lift_enforce</c>，<see cref="TravelPlanner.SurfaceAllowsLift"/>）；还没有时为 null。</summary>
    public ExtrusionRole? LastFillRole { get; init; }

    /// <summary>本层的写出层号（写出器 <c>ELayer</c>，原版 <c>m_layer_index</c>）：<c>retract_lift_enforce</c> 的首层判定。</summary>
    public int LiftLayer { get; init; }

    /// <summary>逐物体裙边各组的（已打层数，上次层号，上次层顶），写出器 <c>_skirtGroupDone</c> 的副本；null 为都没打过。</summary>
    public (int Count, int LastLayer, long LastZNm)[]? SkirtGroupDone { get; init; }

    /// <summary>逐件打印时共用裙边已打过（写出器 _mergedSkirtDone）。</summary>
    public bool MergedSkirtDone { get; init; }

    /// <summary>逐件写出时本层的扁平序列位置（写出器 _seqFlat，查逐件合并裙边表）；非逐件为 −1。</summary>
    public int SeqFlat { get; init; } = -1;

    /// <summary>写出器的避免跨墙空驶状态（副本）；开关关闭时为 null。</summary>
    public CrossingTravel? Crossing { get; init; }

    public PathSegment? CrossingVisit { get; init; }

    public ObjectRef? CrossingLastOwner { get; init; }

    public bool CrossingUnclear { get; init; }
}

/// <summary>写出器的机型常量与静态预测（与写出器同一组值，以参数传入）。</summary>
internal sealed record LayerTimeConstants
{
    public required long YSafeNm { get; init; }

    public required long YLimitNm { get; init; }

    public required long DeltaSafeNm { get; init; }

    public required ToolchangeZPrediction ToolchangeZ { get; init; }

    /// <summary>
    /// 模板中可静态确定的运动时间（s）：（插入点，耗材，进入时的模态 F mm/min）→ 秒（<see cref="ITemplateRunner.StaticMotionSeconds"/>）。为 null 时模板计 0。
    /// </summary>
    public Func<WriterInsertionPoint, FilamentId, double, double>? TemplateSeconds { get; init; }

    public RectNm? TowerFootprintEdge { get; init; }

    public (RectNm Box, Point2[] Body)? TowerApproach { get; init; }
}

/// <summary>
/// 层时间模型：纯函数，按写出器的同一组判定重放本层将写出的运动（含裙边），逐段给出（长度，速度，类别）。保守口径 Σ L / v，不计加减速；
/// 换刀模板内的运动与等待计 0。不读写写出器的任何状态。
/// </summary>
internal static class LayerTimeModel
{
    public static LayerTimeTerms Estimate(
        OutputLayer layer,
        LayerToolpaths tp,
        ReadOnlySpan<LayerStep> steps,
        ToolchangePlan? plan,
        WriterSettings s,
        TaskTranslation translation,
        bool labelObjects,
        bool lastLayer,
        LayerTimeStart start,
        LayerTimeConstants constants,
        ObjectWriterSettings? objects = null,
        Func<ExtrusionPath, WriterSettings, FilamentSettings, IReadOnlyList<(double LengthMm, double SpeedMmS, long ENm, int FLines, double LeadFeedMmS, ExtrusionRole Role, bool Joins)>?>? overhangTerms = null,
        bool spiralLayer = false,
        int? gcodeLayer = null,
        bool timelapse = false,
        bool timelapseI3 = false,
        Func<FilamentId, bool>? holdTowerless = null,
        FarthestPoint? farthest = null,
        Func<FilamentId, bool>? photoHead = null)
    {
        ArgumentNullException.ThrowIfNull(layer);
        ArgumentNullException.ThrowIfNull(tp);
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(constants);
        var sim = new Sim(layer, s, translation, labelObjects, start, constants, plan?.Skirt, objects) { Zones = tp.RetractZones, OverhangTerms = overhangTerms, GcodeLayer = gcodeLayer ?? layer.Index, SpiralLayer = spiralLayer, CrossingLayer = tp.Crossing };

        // 换层出口判回抽的终点：本层先打裙边时取其第一圈起点（写出器 WriteLayer 同一取法）；层头之后、第一步之前打合并模式裙边。
        sim.Header(sim.SkirtStartPoint(steps, tp) ?? GcodeWriter.LayerStartPoint(steps, tp, plan, layer.Index), GcodeWriter.DefersLayerExit(steps, plan, layer.Index), steps, tp, GcodeWriter.PlainTowerlessFirst(steps, plan, layer.Index, s));
        sim.Skirt();
        int lastBlockStep = -1;
        for (int i = 0; i < steps.Length; i++)
        {
            if (steps[i].Kind == LayerStepKind.Block)
            {
                lastBlockStep = i;
            }
        }

        // 写出器同一处：传统延时摄影在本层第一个塔段之前，没有塔段时在层末（模板运动不计时，已知差异）。
        bool towerLayer = plan?.Lane is not null
            ? plan.Events.Length > 0 && layer.Index <= plan.Events[^1].OutputLayer
            : plan?.TowerLayerFor(layer.Index) is not null || plan?.IsCombinedAway(layer.Index) == true;
        if (plan?.Type1Tower is not null)
        {
            towerLayer = GcodeWriter.Type1HasTowerStep(steps, plan.Events); // type1 塔（D-WT1-001）：没有 type2 塔层，按本层有无塔步骤
        }

        bool type1Counted = false;
        // 最远点情形 A：塔前不插；拍照头挤出到最远点附近时行内拍照（XY 不动、不回抽，模板不计时），没拍到时层末补拍。
        bool caseA = farthest is { PhotoHead: true };
        int timelapseStep = timelapse && !caseA ? GcodeWriter.TimelapseStep(steps, towerLayer) : -1;
        if (caseA)
        {
            sim.FarthestInline = farthest!.Value.Bed;
            sim.PhotoHead = photoHead;
        }

        sim.TimelapseIslandDue = timelapse && timelapseI3 && !towerLayer;
        for (int i = 0; i < steps.Length; i++)
        {
            LayerStep step = steps[i];
            if (i == timelapseStep)
            {
                sim.Timelapse(layerEnd: false);
            }

            if (plan?.Type1Tower is { } t1 && (step.Kind == LayerStepKind.TowerClosure || GcodeWriter.Type1TowerToolchange(step, plan.Events)))
            {
                // type1 塔：塔段时间取塔体求得的 elapsed_time，本层全部塔块一次计入（不受降速，Fixed）；换刀之后当前耗材为换入耗材，位置记为未知。
                // 逐段重放待对齐（已知差异，偏少不偏多：降速判定偏保守）。
                sim.Type1TowerStep(step.Kind == LayerStepKind.Toolchange ? plan.Events[step.Index].To : null,
                    type1Counted ? 0 : Type1LayerSeconds(t1, layer.ZNm));
                type1Counted = true;
                continue;
            }

            switch (step.Kind)
            {
                case LayerStepKind.Block:
                    sim.Block(tp.Blocks[step.Index]);
                    break;
                case LayerStepKind.Toolchange:
                {
                    ToolchangeEvent evt = plan!.Events[step.Index];
                    if (evt.Dest != PurgeDest.Tower || plan.Lane is not null)
                    {
                        // 分道塔：塔内段不进层时间模型，换刀按无塔换刀同一步骤估计（已知差异）；无塔换刀与写出器 WriteTowerlessToolchange 同一步骤。
                        // 照原版留段的条件中不随模拟状态变化的部分（同写出器 CanHoldSegment；分道塔的换刀不走无塔路径，不留段）。
                        bool holdable = holdTowerless is not null && holdTowerless(evt.To) && evt.Dest != PurgeDest.Tower && GcodeWriter.NextBlockSegment(steps, i, tp) is { Owner: ObjectRef, LocalZNm: null }
                            && GcodeWriter.PrevBlockSegment(steps, i, tp) is not { LocalZNm: not null }
                            && GcodeWriter.NextBlockStartZ(steps, i, tp) is null && plan.Skirt is not { PerObject: true };
                        sim.TowerlessToolchange(evt, GcodeWriter.NextBlockStart(steps, i, tp)
                            ?? throw new InvalidOperationException("tower-less toolchange without a following block to position at"), holdable,
                            plainLane: plan.Lane is null, nextZKnown: GcodeWriter.NextBlockStartZ(steps, i, tp) is not null);
                        // 分道塔塔内来访：写出器离塔那次空驶用掉"外部一次"；本模型已定位到下一块起点，其后空驶零长，
                        // 按无塔换刀的"位置不明"在那里清标志，效果相同。
                        break;
                    }

                    TowerLayer tl = plan.TowerLayerFor(layer.Index) ?? throw new InvalidOperationException("tower toolchange without its tower layer");
                    TowerBand band = tl.Bands[evt.Band ?? throw new InvalidOperationException("tower toolchange without its band")];
                    if (plan is { Type1Tower: null, Towers: [{ Official241: true } tower241, ..] })
                    {
                        sim.Toolchange241(evt, band, plan.TowerWaitParks?[evt.K - 1], tl.ZNm, plan.S4Requested, tower241);
                        break;
                    }

                    sim.Toolchange(evt, band, plan.TowerWaitParks?[evt.K - 1], tl.ZNm, plan.S4Requested);
                    break;
                }

                case LayerStepKind.TowerClosure:
                    if (plan!.Lane is not null)
                    {
                        sim.CrossingAfterTower();
                        break; // 分道塔底座不进层时间模型（已知差异）
                    }

                    sim.TowerClosure(plan!.TowerLayerFor(layer.Index) ?? throw new InvalidOperationException("tower closure step without a tower layer"),
                        plan is { Type1Tower: null, Towers: [{ Official241: true }, ..] });
                    break;
                default:
                    throw new InvalidOperationException("unknown layer step");
            }

            // 写出器同一处：压缩塔（D-TCO-005）的塔步骤之后下一步不是塔步骤时回到层顶。
            if (step.Kind != LayerStepKind.Block && (i + 1 == steps.Length || steps[i + 1].Kind == LayerStepKind.Block))
            {
                sim.RaiseFromTower();
            }
        }

        if (caseA ? !sim.FarthestInlineDone : timelapse && timelapseStep < 0 && !sim.TimelapseIslandDone)
        {
            sim.Timelapse(layerEnd: true);
        }

        return sim.Result();
    }

    /// <summary>
    /// type1 塔本层实际写出的塔块 elapsed_time 之和（s）：按 print_z 对层（容差 1e-4 mm）。本层塔块不写时（同写出器 <see cref="GcodeWriter.Type1LayerIgnored"/>）不计，
    /// 延时摄影 / 缠绕检测强制写出的第 0 块照计。
    /// </summary>
    private static double Type1LayerSeconds(ToolChange.Type1.Type1WriteInput t1, long zNm)
    {
        double z = zNm / 1e6;
        double sum = 0;
        foreach (IReadOnlyList<ToolChange.Type1.Type1ToolChangeResult> l in t1.Tower.Layers)
        {
            if (l.Count > 0 && Math.Abs(l[0].PrintZ - z) < 1e-4)
            {
                if (GcodeWriter.Type1LayerIgnored(t1, l))
                {
                    sum += GcodeWriter.Type1FirstPrintForced(t1) ? l[0].ElapsedTime : 0;
                    continue;
                }

                foreach (ToolChange.Type1.Type1ToolChangeResult r in l)
                {
                    sum += r.ElapsedTime;
                }
            }
        }

        return sum;
    }

    /// <summary>
    /// 重放器。只模拟影响运动长度与速度的状态（位置、模态 F、已回抽量、上一条对象路径、是否在塔内、H_max）；分支条件与 <see cref="GcodeWriter"/> 的同名步骤一一对应。
    /// </summary>
    private sealed class Sim(OutputLayer layer, WriterSettings layerStart, TaskTranslation t, bool labelObjects, LayerTimeStart start, LayerTimeConstants k, SkirtPlan? skirt,
        ObjectWriterSettings? objects)
    {
        private readonly List<LayerTimeTerm> _terms = [];
        private readonly bool[] _extruding = new bool[layerStart.Filaments.Count];

        /// <summary>
        /// 对象路径按段写出时的（长度，降速前速度）各段（写出器 <c>OverhangModelTerms</c>，与写出同一组悬垂分段与变速规则）；返回 null 的路径按整条基准速度计；为 null 时一律按基准速度。
        /// </summary>
        public Func<ExtrusionPath, WriterSettings, FilamentSettings, IReadOnlyList<(double LengthMm, double SpeedMmS, long ENm, int FLines, double LeadFeedMmS, ExtrusionRole Role, bool Joins)>?>? OverhangTerms { get; init; }

        /// <summary>速度层号用的 G-code 层号（含只写层头的层）；缺省为输出层号。</summary>
        public int GcodeLayer { get; init; }

        /// <summary>螺旋花瓶启用层：后处理删去回抽、回填，速度行取上一条挤出的 E。</summary>
        public bool SpiralLayer { get; init; }

        /// <summary>原版冷却缓冲的"上一条带 E 的行"的 E 量（nm，绝对值）：只写 F 的行按它计一段只有 E 的时间。</summary>
        private long _lastENm;

        /// <summary>上一条挤出行的 E 量（nm）：螺旋层的速度行用它（回抽、回填已被后处理删去）。</summary>
        private long _lastExtrusionENm;

        private void SetExtrusionE(long eNm)
        {
            _lastENm = eNm;
            _lastExtrusionENm = eNm;
        }

        /// <summary>
        /// 原版每条 <c>_extrude</c> 路径开头（及变速处）写一行只带 F 的速度行；冷却缓冲解析它时位置照抄上一行、相对 E 清零后 E 差为上一条带 E 行的 E 量，
        /// 于是按"只有 E 的移动"计时：长度 = 该 E 量，速度 = 本行 F，并入本行开始的可降速块〔照 Lix CoolingBuffer.cpp〕。
        /// </summary>
        private void FeedLinePhantom(double speedMmS, bool capable, bool marker = true)
        {
            long e = SpiralLayer ? _lastExtrusionENm : _lastENm;
            if (e == 0 || !(speedMmS > 0))
            {
                return;
            }

            _terms.Add(capable
                ? new LayerTimeTerm(e / 1e6, speedMmS, LayerTimeKind.Capable, _tool.Value, ObjectExtrusion: true)
                : new LayerTimeTerm(e / 1e6, speedMmS, LayerTimeKind.Fixed, ObjectExtrusion: true, NoMarker: !marker));
        }
        private WriterSettings s = layerStart;                           // 写出器的 _s：进入对象片段时切到该物体（WriteBlock 同一时点）
        private (OutputLayer? Layer, ObjectIndex? Object, ExtrusionPath? Path) _selected = (layer, null, null);
        private readonly long[] _retracted = (long[])start.Retracted.Clone();
        private readonly List<MotionRequest> _requests = [];
        private long? _x = start.X;
        private long? _y = start.Y;
        private long? _z = start.Z;
        private double _f = start.FeedMmPerMin;
        private FilamentId _tool = start.Tool;
        private ExtrusionPath? _lastPath = start.LastPath;

        private (ExtrusionPath Path, Point2 Dest)? _loopWipeStart = start.LastPath is { } lastPath && start.LastLoopWipeStart is Point2 lastDest ? (lastPath, lastDest) : null;

        private Point2? LoopWipeStart(ExtrusionPath path) =>
            _loopWipeStart is { } w && ReferenceEquals(w.Path, path) ? w.Dest : null;

        private ExtrusionPath? _wipeUsed = start.LastWipeUsed ? start.LastPath : null;

        private bool WipeUsed(ExtrusionPath path) => ReferenceEquals(_wipeUsed, path);
        private ExtrusionRole? _lastFillRole = start.LastFillRole;
        private int _lastPathLayer = start.LastPathLayer;
        private bool _inTower = start.InTower;
        private (ExtrusionPath Path, int Layer, FilamentSettings Fil, WriterSettings Settings)? _wipeSpeedSource = start.WipeSpeedSource;
        private Point2[]? _towerExit;                                    // 写出器在层头清除（同一层内用）
        private int _towerExitFeed;
        private bool _firstPathPending = true;                           // 写出器的 _firstPathOfLayer
        private bool _crossNoLift;                                       // 换层按旧层未抬而新层可抬（写出器的跨界层）：本层首条不按新层螺旋
        private long _hMax = start.HMaxNm;
        private bool _segOpen = start.SegmentOpen;                       // 写出器的 _openSegment is not null
        private bool _layerRetractPending;                               // 写出器 _layerRetractPending（will_move_z）
        private ObjectRef? _pathOwner;

        /// <summary>本层回抽免判几何（写出器的 _zones）。</summary>
        public RetractZones Zones { get; init; } = RetractZones.Empty;
        private bool _afterExit = start.AfterExit;                       // 写出器的 _afterExit

        /// <summary>本层避免跨墙空驶几何（写出器的 _crossingLayer）。</summary>
        public CrossingLayer? CrossingLayer { get; init; }

        private readonly CrossingTravel _crossing = start.Crossing?.Clone() ?? new CrossingTravel(); // 写出器的 _crossing（复制）
        private PathSegment? _crossingVisit = start.CrossingVisit;
        private ObjectRef? _crossingLastOwner = start.CrossingLastOwner;
        private (Point2 To, List<Point2>? Path)? _crossingPending;
        private bool _crossingHead = true;                               // 写出器的 _crossingHead（本模型从层头起算）
        private bool _crossingUnclear = start.CrossingUnclear;
        private (int Count, int LastLayer, long LastZNm)[]? _skirtDone = start.SkirtGroupDone?.Clone() as (int, int, long)[]; // 写出器的 _skirtGroupDone

        private bool First => layer.Index == 0;

        public LayerTimeTerms Result() => new([.. _terms], _extruding);

        /// <summary>层头（<c>WriteLayer</c>）：上一层以对象片段结束时走换层出口（<see cref="Exit"/>）；否则换层回抽（已回抽则不写）、有上一条对象路径时擦嘴。</summary>
        public void Header(Point2? next, bool deferExit, ReadOnlySpan<LayerStep> steps, LayerToolpaths tp, bool plainTowerlessFirst = false)
        {
            FilamentSettings fil = s.Filament(_tool);
            if (plainTowerlessFirst && _segOpen)
            {
                Exit(ExitKind.HeaderOnly, _z ?? layer.ZNm, null, null);   // 写出器同一处：层首普通无塔换刀照原版先写换层出口，不写 Z
            }
            else if (deferExit)
            {
                // 换层出口交给本层第一步的无塔换刀（WriteLayer 同一判定）。
            }
            else if (_segOpen && steps.IsEmpty)
            {
                Exit(ExitKind.HeaderOnly, _z ?? layer.ZNm, null, null);   // 写出器同一处：什么都不打的输出层同只写层头的层，出口不写 Z
            }
            else if (_segOpen)
            {
                // 写出器 WriteLayer 同一处：其后那次空驶去裙边按外部规划；去对象片段时该片段的访问先开始。
                ExtrusionRole? crossingRole = null;
                if (s.ReduceCrossingWall)
                {
                    if (SkirtStartPoint(steps, tp) is not null)
                    {
                        crossingRole = ExtrusionRole.Skirt;
                    }
                    else if (FirstSegment(steps, tp) is { } firstSeg)
                    {
                        CrossingBeginVisit(firstSeg);
                        crossingRole = firstSeg.Paths[0].Role;
                    }
                }

                Exit(ExitKind.LayerChange, _z ?? layer.ZNm, layer.ZNm, next, crossingRole: crossingRole);
            }
            else if (start.LiftAfterHeaderOnly && steps.IsEmpty)
            {
                // 连续的空层：改 Z 继续留给其后的实层（写出器同一处）。
            }
            else if (start.LiftAfterHeaderOnly)
            {
                // 写出器 LiftAfterHeaderOnly：层头补纯 Z，不带 F。
                long prevTop = _z ?? layer.ZNm;
                FilamentSettings lf = LiftFil(fil); // 写出器同一处（retract_lift_enforce）
                bool lift = _retracted[_tool.Value] > 0 && (TravelPlanner.CanLift(prevTop, lf) || TravelPlanner.CanLift(layer.ZNm, lf));
                long liftZ = lift ? layer.ZNm + lf.ZHopNm : layer.ZNm;
                if (_z != liftZ)
                {
                    MoveZ(liftZ, 0);
                }
            }
            else if (fil.RetractWhenChangingLayer && _retracted[_tool.Value] == 0 && _z != layer.ZNm) // 写出器同一处（will_move_z）
            {
                if (_lastPath is not null)
                {
                    RetractWithWipe(_lastPath, fil);
                }
                else
                {
                    RetractInPlace(fil);
                }
            }
            else if (fil.RetractWhenChangingLayer && _retracted[_tool.Value] == 0)
            {
                _layerRetractPending = true;
            }

        }

        /// <summary><c>WriteBlock</c>：每个片段之前先结束上一个片段（层内出口），片段写完不结束（由其后的出口结束）。</summary>
        public void Block(ToolBlock block)
        {
            if (block.Filament != _tool)
            {
                throw new InvalidOperationException("block filament differs from the current tool");
            }

            FilamentSettings fil = s.Filament(_tool);
            bool capable = fil.CoolingOrThrow().SlowDownForLayerCooling;
            ReadOnlySpan<PathSegment> segs = block.Segments;
            for (int si = 0; si < segs.Length; si++)
            {
                PathSegment seg = segs[si];
                if (seg.Paths.Length == 0)
                {
                    continue;
                }

                // 逐物体裙边（WriteBlock → WriteObjectSkirtGroup）：在该段之前、层内出口之前打所在组的圈。
                if (seg.Attribution is ObjectRef visited)
                {
                    ObjectSkirtGroup(visited);
                }

                if (seg.Owner is ObjectRef owner && objects is not null)
                {
                    _selected = (null, owner.ObjectIndex, null);
                    s = objects.ForFilament(_tool).For(owner.ObjectIndex);
                }

                TimelapseIsland(seg, seg.Paths[0]);
                CrossingBeginVisit(seg);
                Exit(ExitKind.InLayer, layer.ZNm, null, seg.Paths[0].EntryPoint, seg.Paths[0], seg.Owner, seg.Paths[0].Role);

                // OpenSegment(owner, retractBeforeStart: _inTower)：标签开启且有所属对象时，在塔后先原地回抽。
                if (seg.Owner is not null && labelObjects && _inTower)
                {
                    RetractLeavingTower(fil);
                }
                else if (seg.Owner is not null && labelObjects && _layerRetractPending && (_x is null || _y is null))
                {
                    _layerRetractPending = false;
                    RetractInPlace(fil); // 写出器 OpenSegment 同一处（will_move_z）
                }

                _segOpen = seg.Owner is not null && labelObjects;
                _pathOwner = seg.Owner;
                foreach (ExtrusionPath p in seg.Paths)
                {
                    if (seg.Owner is ObjectRef po && objects is not null)
                    {
                        _selected = (null, po.ObjectIndex, p);
                        s = objects.ForFilament(_tool).ForPath(po.ObjectIndex, p);
                    }

                    if (TimelapseIsland(seg, p))
                    {
                        _segOpen = seg.Owner is not null && labelObjects; // 写出器同一处：插入之后重新打开本对象片段
                    }

                    if (p.BeforeExternal is not null)
                    {
                        Path(p.BeforeExternalPath(), fil, capable);
                    }

                    Path(p, fil, capable);
                }

                if (seg.Owner is null && seg.Attribution is not null)
                {
                    _crossing.DisableOnce(); // 写出器同一处：brim 之后
                }
            }
        }

        public Point2? SkirtStartPoint(ReadOnlySpan<LayerStep> steps, LayerToolpaths tp) =>
            GcodeWriter.SkirtStartPoint(skirt, _skirtDone, steps, tp, layer.Index, Here(), start.MergedSkirtDone, start.SeqFlat);

        public void Skirt()
        {
            if (skirt is { PerObject: false } && skirt.MergedAt(layer.Index, layer.ThicknessNm, start.SeqFlat, start.MergedSkirtDone) is (true, long height))
            {
                SkirtLoops(skirt.Groups[0], null, height);
            }
        }

        private void ObjectSkirtGroup(ObjectRef instance)
        {
            if (skirt is not { PerObject: true })
            {
                return;
            }

            int g = GcodeWriter.DueSkirtGroup(skirt, _skirtDone, instance, layer.Index);
            if (g < 0)
            {
                return;
            }

            _skirtDone ??= new (int, int, long)[skirt.Groups.Length];
            (int count, int _, long lastZ) = _skirtDone[g];
            long height = count == 0 ? layer.ThicknessNm : layer.ZNm - lastZ;
            SkirtLoops(skirt.Groups[g], instance, height);
            _skirtDone[g] = (count + 1, layer.Index, layer.ZNm);
        }

        /// <summary>
        /// <c>WriteSkirtLoops</c>：由外向内（单圈时第 0 层之后只打最内一圈）；第 0 层最外圈从计划起点起，其余从当前位置最近的顶点起（取于层内出口之前，与写出器同）。
        /// 裙边同样受本层封顶（可封顶与否按当前耗材开关，与对象挤出同）。
        /// </summary>
        private void SkirtLoops(SkirtGroup group, ObjectRef? visitor, long heightNm)
        {
            FilamentSettings fil = s.Filament(_tool);
            bool capable = fil.CoolingOrThrow().SlowDownForLayerCooling;
            long width = fil.SkirtWidthNm > 0 ? fil.SkirtWidthNm : skirt!.LineWidthNm;
            ReadOnlySpan<Point2[]> loops = group.Loops;
            int from = layer.Index != 0 && skirt!.SingleLoopAfterFirst ? loops.Length - 1 : 0;
            for (int i = from; i < loops.Length; i++)
            {
                Point2[] ring = layer.Index == 0 && i == 0 ? group.FirstLoop(visitor) : GcodeWriter.FromNearest(loops[i], Here());
                Exit(ExitKind.InLayer, layer.ZNm, null, ring[0], crossingRole: ExtrusionRole.Skirt);
                Path(new ExtrusionPath(ring, true, width, heightNm, ExtrusionRole.Skirt, layer.Index == 0, default, null), fil, capable);
            }

            if (layer.Index == 0)
            {
                _crossing.DisableOnce(); // 写出器同一处：首层裙边之后
            }
        }

        /// <summary>当前位置（内部坐标）；未知为 null。</summary>
        private Point2? Here() => _x is long x && _y is long y ? t.ToInternal(new Point2(x, y)) : null;

        /// <summary><c>WritePath</c>：空驶到起点（含回抽、抬升、落 Z）→ 恢复回抽 → 挤出。</summary>
        private void Path(ExtrusionPath p, FilamentSettings fil, bool capable)
        {
            if (FarthestInline is { } far && !FarthestInlineDone && PhotoHead?.Invoke(_tool) == true && FarthestPointTimelapse.PathHits(p, t, s.ArcsOn, far))
            {
                FarthestInlineDone = true; // 写出点距最远点不到 0.5 mm 即算拍过；插入不动 XY、不回抽，模板不计时
            }

            ReadOnlySpan<Point2> pts = p.Points;
            Point2 startPt = pts[0];
            double travelF = SpeedPlanner.FeedMmPerMin(SpeedPlanner.TravelSpeed(First, s));
            bool known = _x is not null && _y is not null && _z is not null;
            CrossingAfterToolchange(!known || t.ToInternal(new Point2(_x!.Value, _y!.Value)) == startPt, startPt);
            if (!known && _layerRetractPending)
            {
                RetractInPlace(fil); // 写出器同一处
            }

            _layerRetractPending = false;
            if (!known)
            {
                if (s.ReduceCrossingWall)
                {
                    _crossing.Travel(true, false, startPt, startPt, null, false, false, default, out _); // 写出器同一处：只清一次性标志
                }

                if (layer.Index == 0)
                {
                    // 写出器同一处：首层先 XY，再抬升（回抽且可抬升时），再落到首层。
                    FilamentSettings flf = LiftFil(fil);
                    MoveXy(t.ToBed(startPt), travelF);
                    if (_retracted[_tool.Value] > 0 && flf.ZHopNm > 0 && TravelPlanner.CanLift(layer.ZNm, flf) && _z != layer.ZNm + flf.ZHopNm)
                    {
                        MoveZ(layer.ZNm + flf.ZHopNm, 0);
                    }

                    MoveZ(layer.ZNm, 0);
                }
                else
                {
                    long safeZ = layer.ZNm + Math.Max(fil.ZHopNm, 0);
                    if (_z is not long zNow || zNow < safeZ)
                    {
                        MoveZ(safeZ, travelF);
                    }

                    MoveXy(t.ToBed(startPt), travelF);
                    MoveZ(layer.ZNm, 0);
                }
            }
            else if (_afterExit)
            {
                // 出口之后：只走 XY，再落 Z（写出器同名分支）。
                _afterExit = false;
                Point2 from = t.ToInternal(new Point2(_x!.Value, _y!.Value));
                List<Point2>? poly = CrossingAfterExit(from, startPt, p);
                if (poly is not null)
                {
                    for (int i = 1; i < poly.Count; i++)
                    {
                        MoveXy(t.ToBed(poly[i]), travelF); // 写出器：折线各点只走 XY
                    }
                }
                else if (from != startPt)
                {
                    MoveXy(t.ToBed(startPt), travelF);
                }

                if (_z != layer.ZNm)
                {
                    MoveZ(layer.ZNm, 0);
                }
            }
            else
            {
                Point2 from = t.ToInternal(new Point2(_x!.Value, _y!.Value));
                if (from != startPt || _z != layer.ZNm)
                {
                    long travel = TravelPlanner.TravelLengthNm(from, startPt);
                    bool leavingTower = _inTower;
                    bool usedExternalOnce = false;
                    List<Point2>? poly = s.ReduceCrossingWall && from != startPt ? CrossingPlan(true, from, startPt, p.Role, out usedExternalOnce) : null;
                    RetractZones zones = _firstPathPending ? RetractZones.Empty : Zones;
                    Point2 liftFrom = from, liftTo = poly is null ? startPt : poly[1]; // 同写出器：自动抬升按擦嘴之前的第一段判
                    if (leavingTower || (poly is null
                        ? TravelPlanner.NeedsRetract(travel, fil, _retracted[_tool.Value], _lastPath, p, _pathOwner, zones, s.ReduceInfillRetraction, from, startPt)
                        : TravelPlanner.NeedsRetract(poly, fil, _retracted[_tool.Value], _lastPath, p, _pathOwner, zones, s.ReduceInfillRetraction)))
                    {
                        if (_lastPath is not null && !leavingTower)
                        {
                            RetractWithWipe(_lastPath, fil);
                        }
                        else if (leavingTower)
                        {
                            RetractLeavingTower(fil);
                        }
                        else
                        {
                            RetractInPlace(fil);
                        }

                        // 写出器同一处：抬升空驶从擦嘴终点起算；擦嘴移动了位置时重新规划。
                        if (_x is long wx && _y is long wy)
                        {
                            Point2 wiped = t.ToInternal(new Point2(wx, wy));
                            if (wiped != from && s.ReduceCrossingWall)
                            {
                                poly = _crossing.Replan(wiped, startPt, CrossingGeo(p.Role), GcodeWriter.IsExternalRole(p.Role), GcodeWriter.IsSupportRole(p.Role), usedExternalOnce, s.MaxTravelDetour);
                            }

                            from = wiped;
                        }
                    }

                    _requests.Clear();
                    FilamentSettings lf = LiftFil(fil); // 写出器同一处（retract_lift_enforce；离塔同样经它判定）
                    if (_firstPathPending && _crossNoLift)
                    {
                        lf = TravelPlanner.LiftView(lf, false);
                    }

                    _crossNoLift = false;
                    if (_firstPathPending && !leavingTower && _retracted[_tool.Value] > 0 && TravelPlanner.CanLift(layer.ZNm, lf) && lf.ZHopNm > 0)
                    {
                        Point2 first = poly is null ? startPt : poly[1];
                        _requests.Add(new MotionRequest(MotionKind.Feed, 0, 0, 0, false, false, 0, travelF));
                        _requests.AddRange(TravelPlanner.SpiralLift(from, first, layer.ZNm, lf.ZHopNm, lf.TravelSlopeRad, lf.SpiralSegments));
                        _requests.Add(new MotionRequest(MotionKind.Travel, first.X, first.Y, layer.ZNm + lf.ZHopNm, true, true, 0, 0));
                        if (poly is not null)
                        {
                            TravelPlanner.TravelRest(poly, _requests);
                        }

                        _requests.Add(new MotionRequest(MotionKind.ZMove, 0, 0, layer.ZNm, false, true, 0, 0));
                    }
                    else if (_retracted[_tool.Value] > 0 || leavingTower)
                    {
                        if (!leavingTower && s.Spiral is null)
                        {
                            lf = TravelPlanner.AutoLift(lf, fil, liftFrom, liftTo, TravelPlanner.MaxZHopNm(s), Zones); // 同写出器
                        }

                        if (poly is null)
                        {
                            TravelPlanner.TravelLift(from, startPt, layer.ZNm, lf, travelF, 0, _requests);
                        }
                        else
                        {
                            TravelPlanner.TravelLift(poly, layer.ZNm, lf, travelF, 0, _requests);
                        }
                    }
                    else if (poly is not null)
                    {
                        _requests.Add(new MotionRequest(MotionKind.Travel, poly[1].X, poly[1].Y, layer.ZNm, true, true, 0, travelF));
                        TravelPlanner.TravelRest(poly, _requests);
                    }
                    else
                    {
                        _requests.Add(new MotionRequest(MotionKind.Travel, startPt.X, startPt.Y, layer.ZNm, true, true, 0, travelF));
                    }

                    Replay(LayerTimeKind.Fixed);
                    if (_z != layer.ZNm)
                    {
                        MoveZ(layer.ZNm, 0);
                    }
                }
            }

            _firstPathPending = false;
            _inTower = false;
            _towerExit = null;

            if (_retracted[_tool.Value] > 0)
            {
                MotionRequest? d = TravelPlanner.Deretract(_retracted[_tool.Value], fil.RetractRestartExtraNm, fil.DeretractSpeed);
                _retracted[_tool.Value] = 0;
                if (d is MotionRequest dr)
                {
                    AddE(dr.ENm, dr.FeedMmPerMin);
                }
            }

            // 挤出（降速前的速度；可封顶按耗材开关）。按段变速的路径（悬垂降速、Overhang wall）逐段取写出时的降速前速度：原版这些速度行都带
            // ;_EXTRUDE_SET_SPEED，冷却缓冲把快于封顶的行压到封顶、慢于封顶的不动，所以按各段自己的速度参与降速〔照 Lix GCode.cpp〕。
            int speedLayer = SpeedPlanner.SpeedLayer(p, GcodeLayer, s.RaftLayers);
            double v = SpeedPlanner.ExtrusionSpeed(p, speedLayer, fil, s);
            int n = pts.Length + (p.Closed ? 1 : 0);
            bool pathJoins = Config.OverhangCoolingThreshold.Joins(p.Role, fil.CoolingOrThrow().OverhangCoolingThresholdPercent, null); // 整条写出的路径（D-CFG-015 2.2）
            bool byPieces = false;
            ExtrusionRole? pieceFillRole = null;
            ExtrusionRole lastRole = p.Role;
            if (OverhangTerms?.Invoke(p, s, fil) is { } pieces)
            {
                byPieces = true;
                foreach ((double len, double speed, long eNm, int fLines, double lead, ExtrusionRole role, bool joins) in pieces)
                {
                    if (role != ExtrusionRole.GapInfill)
                    {
                        pieceFillRole = role; // 写出器同一取法：最后一条非缝隙填充段
                    }

                    lastRole = role;
                    bool pieceCapable = joins && capable && !SpeedPlanner.OuterWallExempt(fil.CoolingOrThrow(), role); // 每段为原版一条路径，按段的角色豁免外墙；不参与冷却降速的段不带标记
                    if (lead > 0)
                    {
                        FeedLinePhantom(lead, pieceCapable, joins); // 变速路径开头那一行取首段速度（其后的写回基准一行取本段速度）
                    }

                    for (int f = 0; f < fLines; f++)
                    {
                        FeedLinePhantom(speed, pieceCapable, joins);
                    }

                    _terms.Add(pieceCapable ? new LayerTimeTerm(len, speed, LayerTimeKind.Capable, _tool.Value, ObjectExtrusion: true) : new LayerTimeTerm(len, speed, LayerTimeKind.Fixed, ObjectExtrusion: true, NoMarker: !joins));
                    v = speed;
                    SetExtrusionE(eNm);
                }

                n = 0; // 已逐段计入
            }
            else if (n > 1)
            {
                capable = capable && !SpeedPlanner.OuterWallExempt(fil.CoolingOrThrow(), p.Role); // dont_slow_down_outer_wall
                FeedLinePhantom(v, capable && pathJoins, pathJoins);
            }

            // 圆弧链按弧长计一段（写出器同一判据）；最后一行为圆弧时下一速度行看圆弧的 E。
            PathArcs? arcs = n > 1 ? GcodeWriter.ArcsOf(p, s) : null;
            long? lastArcE = null;
            for (int i = 1; i < n; i++)
            {
                double len;
                lastArcE = null;
                if (arcs is not null && arcs.TryMatch(pts, p.Closed, i - 1, out Geo.Arcs.ArcSegment arc, out int arcEnd))
                {
                    if (!GcodeWriter.ArcWritable(arc))
                    {
                        i = arcEnd; // 原版跳过的退化圆弧
                        continue;
                    }

                    len = arc.Length / 1e6;
                    lastArcE = ExtrusionMath.FilamentLengthNmOfMm(len, p.WidthNm, p.HeightNm, fil, ExtrusionMath.FlowFactor(p.Role, p.FirstLayer, fil, s) * SmallAreaFlowCompensator.FactorFor(s, p.Role, layer.Index == 0, len));
                    i = arcEnd;
                }
                else
                {
                    len = ExtrusionMath.XyLengthMm(pts[i - 1], pts[i % pts.Length]);
                }

                _terms.Add(capable && pathJoins
                    ? new LayerTimeTerm(len, v, LayerTimeKind.Capable, _tool.Value, ObjectExtrusion: true)
                    : new LayerTimeTerm(len, v, LayerTimeKind.Fixed, ObjectExtrusion: true, NoMarker: !pathJoins));
            }

            if (lastArcE is long arcE)
            {
                SetExtrusionE(arcE);
            }
            else if (n > 1 && !p.NoExtrusion) // 不挤出的那一行不带 E：下一速度行仍看恢复回抽的 E
            {
                // 下一行速度行只看最后一段的 E。
                double saf = s.SmallAreaFlow is null ? 1.0 : SmallAreaFlowCompensator.FactorFor(s, p.Role, layer.Index == 0, ExtrusionMath.XyLengthMm(pts[n - 2], pts[(n - 1) % pts.Length]));
                SetExtrusionE(ExtrusionMath.FilamentLengthNm(pts[n - 2], pts[(n - 1) % pts.Length], p.WidthNm, p.HeightNm, fil, ExtrusionMath.FlowFactor(p.Role, p.FirstLayer, fil, s) * saf));
            }

            Point2 end = p.Closed ? pts[0] : pts[^1];
            Point2 eb = t.ToBed(end);
            (_x, _y, _z) = (eb.X, eb.Y, layer.ZNm);
            _f = SpeedPlanner.FeedMmPerMin(v);

            // 外墙环收尾内移（写出器 MoveInwardsBeforeTravel）：不写 F，按刚才的挤出速度走；在 ;_EXTRUDE_END 之后，冷却不算可调，按降速前 F 计时〔照 Lix CoolingBuffer.cpp〕，故记 Fixed。
            _loopWipeStart = null;
            if (LoopInwardMove.Destination(p, lastRole, s, fil.NozzleDiameterNm) is Point2 dest)
            {
                Point2 db = t.ToBed(dest);
                _terms.Add(new LayerTimeTerm(ExtrusionMath.XyLengthMm(eb, db), v, LayerTimeKind.Fixed));
                (_x, _y) = (db.X, db.Y);
                _loopWipeStart = (p, dest);
            }

            // 外墙环收尾的内收擦嘴（写出器 WipeInwardAfterLoop）：只走 XY，同其它擦嘴记 Fixed。
            _wipeUsed = null;
            if (p.WipeSupport is not null)
            {
                WriterSettings iws = WipeSettings(p, s);
                double ivw = iws.RoleBasedWipeSpeed ? SpeedPlanner.ExtrusionSpeed(p, speedLayer, fil, iws) : iws.WipeSpeed;
                _requests.Clear();
                if (WipeInward.TryRequests(p, LoopWipeStart(p), s, fil, ivw, v * 60, _requests))
                {
                    Replay(LayerTimeKind.Fixed);
                    _wipeUsed = p;
                }

                _requests.Clear();
            }

            _extruding[_tool.Value] = true;
            _hMax = Math.Max(_hMax, layer.ZNm);
            _lastPath = p;
            _lastPathLayer = speedLayer;
            _wipeSpeedSource = (p, speedLayer, fil, s);
            if (byPieces)
            {
                if (pieceFillRole is ExtrusionRole pr)
                {
                    _lastFillRole = pr;
                }
            }
            else if (p.Role != ExtrusionRole.GapInfill)
            {
                _lastFillRole = p.Role; // 写出器同一处
            }
        }

        private FilamentSettings LiftFil(FilamentSettings f) => TravelPlanner.LiftView(f, TravelPlanner.SurfaceAllowsLift(f.LiftEnforce, start.LiftLayer, _lastFillRole));

        /// <summary><c>WriteToolchange</c>（有塔）。模板计 0；<paramref name="park"/> 为塔旁等温停靠点，无则 null。</summary>
        public void Toolchange(ToolchangeEvent evt, TowerBand band, Point2? park, long towerZ, bool s4Rise)
        {
            if (evt.From != _tool)
            {
                throw new InvalidOperationException("toolchange event does not start from the current tool");
            }

            Exit(ExitKind.Forced, layer.ZNm, null, null);
            FilamentSettings from = s.Filament(evt.From);
            FilamentSettings to = s.Filament(evt.To);

            EnterTower(band.Entry, from, towerZ: towerZ);
            long? writerX = _x, writerY = _y;   // 换刀螺旋起点 = 原版写出器位置（进塔点），同写出器
            DeretractCurrent(from);
            TowerItems(band.Unload, evt.From);
            TowerItems(band.PostUnloadFill, evt.From);

            // 换刀回抽（S4 塔低于层顶时拆成普通回抽、纯 Z 升回层顶、余量）；filament_end。
            long retractOut = evt.RetractOutNm;
            if (s4Rise && _z is long zs4 && zs4 < layer.ZNm)
            {
                long first = Math.Clamp(from.RetractLengthNm - _retracted[_tool.Value], 0, retractOut);
                if (first > 0)
                {
                    AddE(first, SpeedPlanner.FeedMmPerMin(from.RetractSpeed));
                    _retracted[_tool.Value] += first;
                    retractOut -= first;
                }

                MoveZ(layer.ZNm, SpeedPlanner.FeedMmPerMin(s.TravelSpeed));
            }

            if (retractOut > 0)
            {
                AddE(retractOut, SpeedPlanner.FeedMmPerMin(from.RetractSpeed));
                _retracted[_tool.Value] += retractOut;
            }

            Template(WriterInsertionPoint.FilamentEnd, evt.From);

            _f = SpeedPlanner.FeedMmPerMin(s.TravelSpeed);
            FilamentSettings lf6 = LiftFil(from); // 写出器同一处（retract_lift_enforce）
            if (_z is long z6 && lf6.ZHopNm > 0)
            {
                _requests.Clear();
                if (writerX is long x6 && writerY is long y6)
                {
                    Point2? actual = _x is long ax && _y is long ay ? t.ToInternal(new Point2(ax, ay)) : null;
                    _ = TravelPlanner.TowerToolchangeSpiral(_requests, t.ToInternal(new Point2(x6, y6)), actual, z6, lf6.ZHopNm, from.TravelSlopeRad, from.SpiralSegments,
                        s.EnableArcFitting, s.ExtruderAreas.HeadReach(s.Head(_tool), s.PrintableAreaBed), t, GcodeWriter.BoundsToleranceNm);
                }
                else
                {
                    _requests.Add(new MotionRequest(MotionKind.ZMove, 0, 0, z6 + lf6.ZHopNm, false, true, 0, 0));
                }

                Replay(LayerTimeKind.Fixed);
            }

            // 第 7–8 步：补抬到 H_max + Δ_safe（扣除模板的静态 ΔZ）、安全 Y（WriteSafeZAndY）。
            long need = _hMax + 1_000_000;
            long needUnknown = _hMax + k.DeltaSafeNm;
            ToolchangeZPrediction pr = k.ToolchangeZ;
            long? z7 = pr.AbsoluteZNm is null ? need - (pr.Determinable ? pr.RelativeNm : 0) : null;
            if (_z is not long zNow)
            {
                MoveZ(Math.Max(needUnknown, z7 ?? needUnknown), 0);
            }
            else if (z7 is long zz && zz > zNow)
            {
                MoveZ(zz, 0);
            }

            if (_y is not long yb || yb > k.YLimitNm)
            {
                if (_x is long xb && _y is not null)
                {
                    MoveXy(new Point2(xb, k.YSafeNm), _f);
                }
                else
                {
                    _y = k.YSafeNm;                                     // 起点未知：长度无从计算，计 0
                }
            }

            // 换刀模板（只计可静态确定的运动）。之后 Z 取静态预测；X、Y 视为不变（U1 模板不改 X、Y）。
            Template(WriterInsertionPoint.ChangeFilament, evt.To);
            _z = pr.AbsoluteZNm is long abs ? abs + pr.RelativeAfterAbsoluteNm
                : pr.Determinable && _z is long zt ? zt + pr.RelativeNm
                : null;
            _tool = evt.To;
            ReselectForTool();

            // filament_start（换入耗材）；Z 未知时先到安全 Z；首条定位到带起点；落层顶。
            Template(WriterInsertionPoint.FilamentStart, evt.To);
            double travelF = SpeedPlanner.FeedMmPerMin(s.TravelSpeed);
            if (_z is null)
            {
                MoveZ(Math.Max(_hMax + k.DeltaSafeNm, layer.ZNm + Math.Max(to.ZHopNm, 0)), travelF);
            }

            MoveXy(t.ToBed(band.Entry), travelF);
            if (park is Point2 pk)
            {
                // 塔旁停靠等温：空移到停靠点计入；M109 等温不计时间（原版 CoolingBuffer 只按运动计层时间）。
                MoveXy(t.ToBed(pk), travelF);
            }

            MoveXy(t.ToBed(band.ChangeAt), travelF);
            MoveZ(towerZ, 0);

            if (evt.RestoreInNm > 0)
            {
                AddE(evt.RestoreInNm, SpeedPlanner.FeedMmPerMin(to.DeretractSpeed));
            }

            MoveXy(t.ToBed(band.Start), Capped(travelF));

            _retracted[_tool.Value] = 0;
            TowerItems(band.Wipe, evt.To);
            _f = travelF;                                                // 塔段末 G1 F{travel}
            TowerItems(band.PostWipeFill, evt.To);
            _towerExit = band.ExitWipe;
            _towerExitFeed = GcodeWriter.LastExtrudeFeed(band.PostWipeFill.Length > 0 ? band.PostWipeFill : band.Wipe);
            LeaveTowerBlock();
        }

        /// <summary>写出器 <c>_forceArcSpiral</c>：241 进塔的螺旋抬升一律按圆弧计。</summary>
        private bool _forceArcSpiral;

        /// <summary>
        /// <c>WriteToolchange241</c>（官方 2.4.1 次序）：卸料前块填充 → 出口 → 螺旋抬升直达卸料起点 → 恢复回抽 → 卸料 → 换刀回抽 → 塔外停靠 → filament_end → 补抬 / 安全 Y →
        /// 换刀模板 → filament_start → 塔旁停靠等温 → 绕回 → 换入头回抽 → 塔层 Z → 恢复回抽 → 换刀起点 → 冲刷。模板与等温不计时间。
        /// </summary>
        public void Toolchange241(ToolchangeEvent evt, TowerBand band, Point2? park, long towerZ, bool s4Requested, TowerPlan tower)
        {
            if (evt.From != _tool)
            {
                throw new InvalidOperationException("toolchange event does not start from the current tool");
            }

            FilamentSettings from = s.Filament(evt.From);
            FilamentSettings to = s.Filament(evt.To);
            double travelF = SpeedPlanner.FeedMmPerMin(s.TravelSpeed);
            if (band.PostUnloadFill.Length > 0)
            {
                // 卸料之前的块填充（写出器 WritePreFill241）：紧接对象片段普通抬升、换层之后螺旋，不绕塔。
                bool afterObject = _segOpen;
                Exit(ExitKind.Forced, layer.ZNm, null, null);
                Point2 first = FirstPoint(band.PostUnloadFill) ?? band.Entry;
                _forceArcSpiral = !afterObject;
                bool enteredFill;
                try
                {
                    enteredFill = EnterTower(first, afterObject ? GcodeWriter.NormalFor241(from) : GcodeWriter.SpiralFor241(from), towerZ: towerZ, official241: true);
                }
                finally
                {
                    _forceArcSpiral = false;
                }

                if (enteredFill)
                {
                    DeretractCurrent(from);
                }

                TowerItems(band.PostUnloadFill, evt.From);
                LeaveTowerBlock();
            }

            Exit(ExitKind.Forced, layer.ZNm, null, null);
            RetractInPlace(from);                                            // 写出器同一处：没有打开的片段时原地普通回抽
            _forceArcSpiral = true;
            try
            {
                EnterTower(band.Entry, GcodeWriter.SpiralFor241(from), towerZ: towerZ, official241: true);
            }
            finally
            {
                _forceArcSpiral = false;
            }

            DeretractCurrent(from);
            MoveXy(t.ToBed(band.Entry), _f);                                 // 卸料首行定位（零长）
            TowerItems(band.Unload, evt.From);

            long retractOut = evt.RetractOutNm;
            if (s4Requested && _z is long zs4 && zs4 < layer.ZNm)
            {
                long firstR = Math.Clamp(from.RetractLengthNm - _retracted[_tool.Value], 0, retractOut);
                if (firstR > 0)
                {
                    AddE(firstR, SpeedPlanner.FeedMmPerMin(from.RetractSpeed));
                    _retracted[_tool.Value] += firstR;
                    retractOut -= firstR;
                }

                MoveZ(layer.ZNm, SpeedPlanner.FeedMmPerMin(s.TravelSpeed));
                if (retractOut > 0)
                {
                    AddE(retractOut, SpeedPlanner.FeedMmPerMin(from.RetractSpeed));
                    _retracted[_tool.Value] += retractOut;
                }
            }
            else if (retractOut > 0 && _retracted[_tool.Value] == 0)
            {
                _requests.Clear();
                double vw = GcodeWriter.TowerExitSpeed(s, _wipeSpeedSource, GcodeWriter.WriterDefaultFeed241);
                if (band.UnloadWipe is { Length: >= 2 } uw && TowerExitWipe.TryRequests(uw, from, vw, k.TowerFootprintEdge, _requests, retractOut))
                {
                    Replay(LayerTimeKind.Fixed);
                }
                else
                {
                    _requests.Clear();
                    AddE(retractOut, SpeedPlanner.FeedMmPerMin(from.RetractSpeed));
                }

                _retracted[_tool.Value] = retractOut;
            }

            (Point2 Min, Point2 Max, RectNm Box) bbx = GcodeWriter.Tower241Bbx(tower);
            Point2? safe = tower.WallGap241 ? GcodeWriter.SafePark241(band, bbx, t, s.PrintableAreaBed) : null;
            if (safe is Point2 sp)
            {
                MoveXy(t.ToBed(sp), travelF);
            }

            Template(WriterInsertionPoint.FilamentEnd, evt.From);

            // 同 Lix 一支（WriteSafeZAndY）。
            long need = _hMax + 1_000_000;
            long needUnknown = _hMax + k.DeltaSafeNm;
            ToolchangeZPrediction pr = k.ToolchangeZ;
            long? z7 = pr.AbsoluteZNm is null ? need - (pr.Determinable ? pr.RelativeNm : 0) : null;
            if (_z is not long zNow)
            {
                MoveZ(Math.Max(needUnknown, z7 ?? needUnknown), 0);
            }
            else if (z7 is long zz && zz > zNow)
            {
                MoveZ(zz, 0);
            }

            if (_y is not long yb || yb > k.YLimitNm)
            {
                if (_x is long xb && _y is not null)
                {
                    MoveXy(new Point2(xb, k.YSafeNm), travelF);
                }
                else
                {
                    _y = k.YSafeNm;
                }
            }

            Template(WriterInsertionPoint.ChangeFilament, evt.To);
            _z = pr.AbsoluteZNm is long abs ? abs + pr.RelativeAfterAbsoluteNm
                : pr.Determinable && _z is long zt ? zt + pr.RelativeNm
                : null;
            _tool = evt.To;
            ReselectForTool();
            Template(WriterInsertionPoint.FilamentStart, evt.To);
            if (_z is null)
            {
                MoveZ(Math.Max(_hMax + k.DeltaSafeNm, layer.ZNm + Math.Max(to.ZHopNm, 0)), travelF);
            }

                bool xyUnknown = _x is null || _y is null;
            if (xyUnknown)
            {
                long floor = _hMax + 1_000_000;
                if (_z is not long zc || zc < floor)
                {
                    MoveZ(floor, travelF);
                }
            }

            Point2? routeFrom = _x is long hx && _y is long hy ? t.ToInternal(new Point2(hx, hy)) : safe;
            bool positioned = !xyUnknown;
            if (park is Point2 pk)
            {
                MoveXy(t.ToBed(pk), travelF);                                // 塔旁停靠等温（MC-11）：空移计入，M109 不计
                routeFrom = pk;
                positioned = true;
            }

            if (tower.WallGap241 && routeFrom is Point2 rf)
            {
                Point2[] route = GcodeWriter.Detour241(rf, band.Start, bbx.Box, t, s.PrintableAreaBed);
                foreach (Point2 p in route)
                {
                    MoveXy(t.ToBed(p), travelF);
                }

                positioned |= route.Length > 0;
            }

            if (!positioned)
            {
                MoveXy(t.ToBed(band.Start), travelF);                        // 写出器同一处（K20）
            }

            long restore = evt.RestoreInNm;
            if (_retracted[_tool.Value] == 0 && to.RetractLengthNm > 0)
            {
                AddE(to.RetractLengthNm, SpeedPlanner.FeedMmPerMin(to.RetractSpeed));
                restore = to.RetractLengthNm + to.RetractRestartExtraNm;
            }

            MoveZ(towerZ, travelF);
            if (restore > 0)
            {
                AddE(restore, SpeedPlanner.FeedMmPerMin(to.DeretractSpeed));
            }

            MoveXy(t.ToBed(band.Start), travelF);
            _retracted[_tool.Value] = 0;
            TowerItems(band.Wipe, evt.To);
            _f = travelF;                                                    // 塔段末 G1 F{travel}
            TowerItems(band.PostWipeFill, evt.To);
            _towerExit = band.ExitWipe;
            _towerExitFeed = GcodeWriter.WriterDefaultFeed241;
            LeaveTowerBlock();
        }

        /// <summary>
        /// <c>WriteTowerlessToolchange</c>：出口（擦嘴只走 XY、回抽到 r_tc、G1 F、纯 Z 抬升）→ filament_end → 补抬 / 安全 Y → 换刀模板 → filament_start →
        /// 首条定位到下一块起点 → 落层顶 → 恢复回抽。
        /// 料架起挤宏与等温不计时间。
        /// </summary>
        /// <param name="plainLane">非分道塔（写出器 lateLift 的 <c>Lane: null</c> 条件）。</param>
        /// <param name="nextZKnown">下一块起点带段 Z（写出器 lateLift 的 <c>nextZ is null</c> 条件取反）。</param>
        public void TowerlessToolchange(ToolchangeEvent evt, Point2 nextStart, bool holdable = false, bool plainLane = false, bool nextZKnown = true)
        {
            if (evt.From != _tool)
            {
                throw new InvalidOperationException("toolchange event does not start from the current tool");
            }

            FilamentSettings from = s.Filament(evt.From);
            FilamentSettings to = s.Filament(evt.To);
            long extra = Math.Max(0, evt.RetractOutNm - _retracted[_tool.Value]);
            // 照原版次序留段（写出器 CanHoldSegment）：片段打开且层内时擦嘴带回抽到 r_tc，filament_end 之后螺旋抬升，只补到底线（H_max + 1.0 mm）。
            bool held = holdable && _segOpen && !_firstPathPending && labelObjects && !(TimelapseIslandDue && !TimelapseIslandDone);
            // 写出器 lateLift：片段已由换层出口关闭的层首换刀，照原版不写 G1 F 与纯 Z，filament_end 之后螺旋抬升。
            bool lateLift = !held && !_segOpen && _firstPathPending && plainLane && !nextZKnown;
            if (_segOpen)
            {
                _segOpen = false;
                if (extra > 0 && _retracted[_tool.Value] == 0 && _lastPath is ExtrusionPath lp && !WipeUsed(lp))
                {
                    WriterSettings ws = WipeSettings(lp, s); double vw = ws.RoleBasedWipeSpeed ? SpeedPlanner.ExtrusionSpeed(lp, _lastPathLayer, from, ws) : ws.WipeSpeed;
                    _requests.Clear();
                    TravelPlanner.Wipe(lp, from, vw, held ? extra : from.RetractLengthNm, _requests, xyOnly: !held, start: LoopWipeStart(lp));
                    Replay(LayerTimeKind.Fixed);
                    if (held)
                    {
                        extra = 0;
                    }
                }
            }

            if (extra > 0)
            {
                AddE(extra, SpeedPlanner.FeedMmPerMin(from.RetractSpeed));
            }

            _retracted[_tool.Value] = Math.Max(_retracted[_tool.Value], evt.RetractOutNm);
            if (!lateLift)
            {
                _f = SpeedPlanner.FeedMmPerMin(s.TravelSpeed);
            }

            long z1 = Math.Max(_z ?? layer.ZNm, layer.ZNm);
            if (!held && !lateLift)
            {
                long h = Math.Max(0, Math.Min(from.ZHopNm, Math.Max(0, s.PrintableHeightNm - z1)));
                if (z1 + h != _z)
                {
                    MoveZ(z1 + h, 0);
                }
            }

            Template(WriterInsertionPoint.FilamentEnd, evt.From);
            if (held || lateLift)
            {
                // 写出器 TowerlessSpiralLift 同一判据与写法（retract_lift_enforce、抬升区间、printable_height；XY 未知时竖直）。
                long zl = Math.Max(_z ?? layer.ZNm, layer.ZNm);
                long hop = GcodeWriter.TowerlessLiftHopNm(zl, LiftFil(from), s.PrintableHeightNm);
                if (hop > 0)
                {
                    _requests.Clear();
                    GcodeWriter.TowerlessLiftRequests(_requests, _x is long hx && _y is long hy && _z is long ? t.ToInternal(new Point2(hx, hy)) : null, zl, hop, from,
                        GcodeWriter.TowerlessLiftFeed(layer.Index, s));
                    Replay(LayerTimeKind.Fixed);
                }
            }

            // 第 7–8 步（WriteSafeZAndY）。
            long need = _hMax + 1_000_000;
            long needUnknown = _hMax + (held || lateLift ? 1_000_000 : k.DeltaSafeNm);
            ToolchangeZPrediction pr = k.ToolchangeZ;
            long? z7 = pr.AbsoluteZNm is null ? need - (pr.Determinable ? pr.RelativeNm : 0) : null;
            if (_z is not long zNow)
            {
                MoveZ(Math.Max(needUnknown, z7 ?? needUnknown), 0);
            }
            else if (z7 is long zz && zz > zNow)
            {
                MoveZ(zz, 0);
            }

            if (_y is not long yb || yb > k.YLimitNm)
            {
                if (_x is long xb && _y is not null)
                {
                    MoveXy(new Point2(xb, k.YSafeNm), _f);
                }
                else
                {
                    _y = k.YSafeNm;
                }
            }

            // 换刀模板；之后 Z 取静态预测。
            Template(WriterInsertionPoint.ChangeFilament, evt.To);
            _z = pr.AbsoluteZNm is long abs ? abs + pr.RelativeAfterAbsoluteNm
                : pr.Determinable && _z is long zt ? zt + pr.RelativeNm
                : null;
            _tool = evt.To;
            ReselectForTool();
            _retracted[_tool.Value] = evt.RestoreInNm;                 // r_in + restart_extra；S6 时 0.5 + r_t + restart_extra
            if (evt.DockRetractNm > 0)
            {
                AddE(evt.DockRetractNm, SpeedPlanner.FeedMmPerMin(to.RetractSpeed));   // 第 12b 步起挤后空驶回抽（写出器 dockWritten 块，0.5p）
            }

            Template(WriterInsertionPoint.FilamentStart, evt.To);
            double travelF = SpeedPlanner.FeedMmPerMin(s.TravelSpeed);
            if (_z is null)
            {
                MoveZ(Math.Max(_hMax + k.DeltaSafeNm, layer.ZNm + Math.Max(to.ZHopNm, 0)), travelF);
            }

            MoveXy(t.ToBed(nextStart), travelF);
            MoveZ(layer.ZNm, 0);
            if (evt.RestoreInNm > 0)
            {
                AddE(evt.RestoreInNm, SpeedPlanner.FeedMmPerMin(to.DeretractSpeed));
            }

            _retracted[_tool.Value] = 0;
            _afterExit = false;
            _crossingUnclear = s.ReduceCrossingWall;
        }

        /// <summary>type1 塔步骤：计入塔段时间，换入耗材成为当前耗材，位置未知。</summary>
        public void Type1TowerStep(FilamentId? to, double seconds)
        {
            if (seconds > 0)
            {
                _terms.Add(new LayerTimeTerm(seconds, 1.0, LayerTimeKind.Fixed));
            }

            if (to is FilamentId t)
            {
                _tool = t;
            }

            _x = null;
            _y = null;
            _inTower = false;
        }

        public void TowerClosure(TowerLayer tl, bool official241 = false)
        {
            if (tl.ClosureFilament != _tool)
            {
                throw new InvalidOperationException("tower closure filament differs from the current tool");
            }

            bool afterObject = _segOpen;
            Exit(ExitKind.Forced, layer.ZNm, null, null);
            FilamentSettings fil = s.Filament(_tool);
            Point2? first = FirstPoint(tl.SparseGrid) ?? FirstPoint(tl.Walls) ?? FirstPoint(tl.Brim);
            if (first is null)
            {
                return;
            }

            Point2? mergeStart = official241 ? tl.MergeStart241 : null;
            if (mergeStart is Point2 ms)
            {
                first = ms;
            }

            double? mergeFeed = mergeStart is not null ? 7200
                : tl.SparseGrid.Length > 0 && tl.SparseGrid[0].Kind == TowerItemKind.Travel && !tl.SparseGrid[0].InheritFeed
                ? tl.SparseGrid[0].FeedMmPerMin : null;
            _forceArcSpiral = official241 && !afterObject;
            bool entered;
            try
            {
                entered = EnterTower(first.Value, official241 ? (afterObject ? GcodeWriter.NormalFor241(fil) : GcodeWriter.SpiralFor241(fil)) : fil, mergeFeed, tl.ZNm,
                    official241: official241 && !(_inTower && _x is not null && _y is not null && _z == tl.ZNm));   // 写出器：收尾段不绕塔，塔内接续照旧一行；换层之后螺旋
            }
            finally
            {
                _forceArcSpiral = false;
            }

            if (entered)
            {
                DeretractCurrent(fil);
            }

            if (official241 && tl.FillsAfterWall241)
            {
                TowerItems(tl.Walls, _tool);
                TowerItems(tl.Brim, _tool);
                TowerItems(tl.SparseGrid, _tool);
                _towerExit = ToolchangePlanner.FillExitWipe(tl.SparseGrid);
                _towerExitFeed = GcodeWriter.WriterDefaultFeed241;
                LeaveTowerBlock();
                return;
            }

            TowerItems(tl.SparseGrid, _tool);
            TowerItems(tl.Walls, _tool);
            TowerItems(tl.Brim, _tool);
            _towerExit = TowerExitWipe.ForClosure(tl);
            _towerExitFeed = official241 ? GcodeWriter.WriterDefaultFeed241 : GcodeWriter.LastExtrudeFeed(tl.Brim.Length > 0 ? tl.Brim : tl.Walls);
            LeaveTowerBlock();
        }

        /// <summary>模板中可静态确定的运动（固定项；以 1 mm/s 记秒数）。</summary>
        private void Template(WriterInsertionPoint point, FilamentId f)
        {
            if (k.TemplateSeconds is { } seconds && seconds(point, f, _f) is double sec && sec > 0)
            {
                _terms.Add(new LayerTimeTerm(sec, 1.0, LayerTimeKind.Fixed));
            }
        }

        private void LeaveTowerBlock()
        {
            _lastPath = null;
            _inTower = true;
            CrossingAfterTower();
        }

        /// <param name="official241">写出器同一处：不绕塔，已在塔内也回抽 → 抬升空驶。</param>
        private bool EnterTower(Point2 target, FilamentSettings fil, double? inTowerFeed = null, long? towerZ = null, bool official241 = false)
        {
            fil = LiftFil(fil); // 写出器同一处（进塔抬升经 retract_lift_enforce 判定）
            double travelF = SpeedPlanner.FeedMmPerMin(SpeedPlanner.TravelSpeed(First, s));
            long tz = towerZ ?? layer.ZNm;
            Point2[] Route(Point2 from) => official241 ? [] : TowerApproach.For(from, target, k.TowerApproach, s.SharedAreaBed, t);
            if (!official241 && _inTower && _x is not null && _y is not null && _z == tz)
            {
                MoveXy(t.ToBed(target), inTowerFeed is double mf ? Math.Min(mf, travelF) : travelF);
                return false;
            }

            RetractInPlace(fil);
            if (_afterExit && _x is long ex && _y is long ey && _z is not null)
            {
                _afterExit = false;
                Point2 from0 = t.ToInternal(new Point2(ex, ey));
                Point2[] route = CrossingTowerRoute(true, from0, Route(from0), target);
                foreach (Point2 wp in route)
                {
                    MoveXy(t.ToBed(wp), travelF);   // 写出器同一处：进塔绕行
                }

                if (route.Length > 0 || from0 != target)
                {
                    MoveXy(t.ToBed(target), travelF);
                }
            }
            else if (_x is long x && _y is long y && _z is not null)
            {
                _requests.Clear();
                Point2 from1 = t.ToInternal(new Point2(x, y));
                TowerApproach.LiftRoute(from1, CrossingTowerRoute(true, from1, Route(from1), target), target, layer.ZNm, fil, travelF, _requests);
                Replay(LayerTimeKind.Fixed);
            }
            else
            {
                _ = CrossingTowerRoute(false, target, [], target);
                if (layer.Index == 0)
                {
                    // 写出器同一处：首层先 XY，再抬升（回抽且可抬升时），其后落到塔层。
                    FilamentSettings flf = LiftFil(fil);
                    MoveXy(t.ToBed(target), travelF);
                    if (_retracted[_tool.Value] > 0 && flf.ZHopNm > 0 && TravelPlanner.CanLift(layer.ZNm, flf) && _z != layer.ZNm + flf.ZHopNm)
                    {
                        MoveZ(layer.ZNm + flf.ZHopNm, 0);
                    }
                }
                else
                {
                    long safeZ = layer.ZNm + Math.Max(fil.ZHopNm, 0);
                    if (_z is not long zNow || zNow < safeZ)
                    {
                        MoveZ(safeZ, travelF);
                    }

                    MoveXy(t.ToBed(target), travelF);
                }
            }

            if (_z != tz && tz < layer.ZNm)
            {
                // 压缩塔层：恢复回抽 → 回抽 → 带 Z 空驶速度落到塔层，同写出器（原版 will_go_down）。
                DeretractCurrent(fil);
                RetractInPlace(fil);
                MoveZ(tz, SpeedPlanner.FeedMmPerMin(s.TravelSpeedZ > 0 ? s.TravelSpeedZ : SpeedPlanner.TravelSpeed(false, s)));
            }
            else if (_z != tz)
            {
                MoveZ(tz, 0);
            }
            return true;
        }

        /// <summary><c>RaiseFromTower</c>：塔层低于层顶时回抽 → 纯 Z 回层顶 → 恢复回抽，离塔擦嘴作废。</summary>
        public void RaiseFromTower()
        {
            if (!_inTower || _z is not long z || z >= layer.ZNm)
            {
                return;
            }

            FilamentSettings fil = s.Filament(_tool);
            bool wasRetracted = _retracted[_tool.Value] > 0;
            RetractInPlace(fil);
            MoveZ(layer.ZNm, 0);
            _towerExit = null;
            if (!wasRetracted)
            {
                DeretractCurrent(fil);
            }
        }

        private void DeretractCurrent(FilamentSettings fil)
        {
            MotionRequest? d = TravelPlanner.Deretract(_retracted[_tool.Value], fil.RetractRestartExtraNm, fil.DeretractSpeed);
            _retracted[_tool.Value] = 0;
            if (d is MotionRequest dr)
            {
                AddE(dr.ENm, dr.FeedMmPerMin);
            }
        }

        private void TowerItems(ReadOnlySpan<TowerItem> items, FilamentId f)
        {
            foreach (TowerItem item in items)
            {
                switch (item.Kind)
                {
                    case TowerItemKind.Extrude:
                    {
                        ReadOnlySpan<Point2> pts = item.Path!.Points;
                        Point2 s0 = t.ToBed(pts[0]);
                        if (_x != s0.X || _y != s0.Y)
                        {
                            MoveXy(s0, Capped(SpeedPlanner.FeedMmPerMin(s.TravelSpeed)));   // 写出器同一处：沿用当前 F，不超过空移 F
                        }

                        double v = item.FeedMmPerMin / 60.0;
                        int n = pts.Length + (item.Path.Closed ? 1 : 0);
                        FilamentSettings tf = s.Filament(f);
                        double tk = ExtrusionMath.FlowFactor(ExtrusionRole.PrimeTower, item.Path.FirstLayer, tf, s) * item.FlowScale;
                        ReadOnlySpan<Point2> ePts = (item.ExactPath ?? item.Path).Points;
                        PathArcs? arcs = (item.ExactPath ?? item.Path).Arcs;
                        long? lastArcE = null;
                        for (int i = 1; i < n; i++)
                        {
                            lastArcE = null;
                            if (arcs is not null && arcs.TryMatch(ePts, item.Path.Closed, i - 1, out Geo.Arcs.ArcSegment arc, out int arcEnd))
                            {
                                _terms.Add(new LayerTimeTerm(arc.Length / 1e6, v, LayerTimeKind.Fixed));
                                lastArcE = ExtrusionMath.FilamentLengthNmOfMm(arc.Length / 1e6, item.Path.WidthNm, item.Path.HeightNm, tf, tk);
                                i = arcEnd;
                                continue;
                            }

                            _terms.Add(new LayerTimeTerm(ExtrusionMath.XyLengthMm(pts[i - 1], pts[i % pts.Length]), v, LayerTimeKind.Fixed));
                        }

                        if (lastArcE is long arcE)
                        {
                            SetExtrusionE(arcE);
                        }
                        else if (item.ENm > 0)
                        {
                            SetExtrusionE(item.ENm);
                        }
                        else if (n > 1)
                        {
                            // 塔段挤出同样更新"上一条带 E 的行"（塔内的速度行暂不计；k 同写出器 WriteTowerItems）。
                            SetExtrusionE(ExtrusionMath.FilamentLengthNm(pts[n - 2], pts[(n - 1) % pts.Length], item.Path.WidthNm, item.Path.HeightNm, tf, tk));
                        }

                        Point2 end = t.ToBed(item.Path.Closed ? pts[0] : pts[^1]);
                        (_x, _y) = (end.X, end.Y);
                        _f = item.FeedMmPerMin;
                        _extruding[f.Value] = true;
                        _hMax = Math.Max(_hMax, layer.ZNm);
                        break;
                    }

                    case TowerItemKind.Travel:
                        foreach (Point2 q in item.Travel)
                        {
                            MoveXy(t.ToBed(q), item.InheritFeed ? Capped(item.FeedMmPerMin) : item.FeedMmPerMin);
                        }

                        break;
                    case TowerItemKind.Retract:
                    case TowerItemKind.Deretract:
                        AddE(item.ENm, item.FeedMmPerMin);
                        break;
                    default:
                        throw new InvalidOperationException("unknown tower item");
                }
            }
        }

        private static Point2? FirstPoint(ReadOnlySpan<TowerItem> items)
        {
            foreach (TowerItem i in items)
            {
                if (i.Kind == TowerItemKind.Extrude)
                {
                    return i.Path!.Points[0];
                }

                if (i.Kind == TowerItemKind.Travel)
                {
                    return i.Travel[0];
                }
            }

            return null;
        }

        private enum ExitKind
        {
            InLayer,
            LayerChange,
            Forced,
            HeaderOnly,
        }

        /// <summary>写出器 <c>_tlFar</c>（情形 A）：本层最远点（热床坐标）；不走行内拍照时为 null。</summary>
        public Point2? FarthestInline { get; set; }

        /// <summary>写出器 <c>TimelapseInline</c> 的头判定：当前耗材在拍照头上。</summary>
        public Func<FilamentId, bool>? PhotoHead { get; set; }

        public bool FarthestInlineDone { get; private set; }

        /// <summary>写出器 <c>_timelapseIslandDue</c>：本层走 i3 岛内插入。</summary>
        public bool TimelapseIslandDue { get; set; }

        public bool TimelapseIslandDone { get; private set; }

        /// <summary>写出器 <c>TimelapseIsland</c>：本层第一条对象填充类路径之前插入一次。</summary>
        private bool TimelapseIsland(PathSegment seg, ExtrusionPath p)
        {
            if (!TimelapseIslandDue || TimelapseIslandDone || seg.Owner is null || !GcodeWriter.IslandInfillRole(p.Role))
            {
                return false;
            }

            Timelapse(layerEnd: false);
            TimelapseIslandDone = true;
            return true;
        }

        public void Timelapse(bool layerEnd)
        {
            FilamentSettings fil = s.Filament(_tool);
            bool retract = !layerEnd || fil.RetractWhenChangingLayer;
            if (_segOpen)
            {
                Exit(ExitKind.Forced, _z ?? layer.ZNm, null, null, spiralForced: GcodeWriter.TimelapseSpiralLift(fil, s, skirt)); // 写出器同一处：Auto / Spiral / Slope 就地螺旋抬升
            }
            else if (retract)
            {
                RetractInPlace(fil);
            }

            (_x, _y) = (null, null);
        }

        /// <summary>写出器 <c>ExitSegment</c> 的重放：擦嘴只走 XY → 原地回抽 → 纯 Z。</summary>
        private void Exit(ExitKind kind, long top, long? newTop, Point2? next, ExtrusionPath? nextPath = null, ObjectRef? nextOwner = null, ExtrusionRole? crossingRole = null, bool spiralForced = false)
        {
            if (!_segOpen)
            {
                return;
            }

            _segOpen = false;
            _crossNoLift = false;
            FilamentSettings fil = s.Filament(_tool);
            bool canRetract = _retracted[_tool.Value] == 0 && fil.RetractLengthNm > 0;

            Point2? here = Here();
            bool plan = s.ReduceCrossingWall && crossingRole is not null && next is not null && here is not null && here.Value != next.Value && kind is ExitKind.InLayer or ExitKind.LayerChange;
            bool afterLayerRetract = kind == ExitKind.LayerChange && fil.RetractWhenChangingLayer;
            List<Point2>? poly = null;
            bool usedExternalOnce = false;
            if (plan && !afterLayerRetract)
            {
                poly = CrossingPlan(true, here!.Value, next!.Value, crossingRole!.Value, out usedExternalOnce);
            }

            bool retract = canRetract && kind switch
            {
                ExitKind.InLayer => NextNeedsRetract(next, fil, nextPath, nextOwner, poly),
                ExitKind.LayerChange => fil.RetractWhenChangingLayer || NextNeedsRetract(next, fil, null, null, poly),
                _ => true,
            };

            if (retract)
            {
                // 写出器 CloseExit 同一处：照原版在 END 之前回抽、边擦边回抽。
                if (_lastPath is ExtrusionPath lp)
                {
                    RetractWithWipe(lp, fil);
                }
                else
                {
                    RetractInPlace(fil);
                }
            }

            _crossingPending = null;
            if (plan)
            {
                Point2 after = Here() ?? here!.Value;
                ExtrusionRole r = crossingRole!.Value;
                if (afterLayerRetract)
                {
                    poly = after == next!.Value ? null : CrossingPlan(true, after, next!.Value, r, out _);
                }
                else if (after != here!.Value)
                {
                    poly = _crossing.Replan(after, next!.Value, CrossingGeo(r), GcodeWriter.IsExternalRole(r), GcodeWriter.IsSupportRole(r), usedExternalOnce, s.MaxTravelDetour);
                }

                _crossingPending = (next!.Value, poly);
            }

            if (retract)
            {
                RetractInPlace(fil);
            }

            FilamentSettings lf = LiftFil(fil); // 写出器同一处（retract_lift_enforce；强制出口同样经它判定）
            bool travelRetracts = kind == ExitKind.LayerChange && NextNeedsRetract(next, fil, null, null, poly);   // 写出器 CloseExit 同一处（0.5n）
            long? zt = kind switch
            {
                ExitKind.InLayer => retract && TravelPlanner.CanLift(top, lf) ? top + lf.ZHopNm : null,
                ExitKind.Forced => TravelPlanner.CanLift(top, lf) ? top + lf.ZHopNm : null,
                ExitKind.HeaderOnly => null,
                _ => retract && (TravelPlanner.CanLift(top, lf) || (travelRetracts && TravelPlanner.CanLift(newTop!.Value, lf))) ? newTop!.Value + lf.ZHopNm : newTop!.Value,   // 写出器同一处（0.5n）
            };
            _crossNoLift = kind == ExitKind.LayerChange && retract && zt == newTop && TravelPlanner.CanLift(newTop!.Value, lf);
            if (spiralForced && retract && zt is long sz && _x is long sx && _y is long sy && _z is long cz && sz > cz)
            {
                _requests.Clear();
                GcodeWriter.TowerlessLiftRequests(_requests, t.ToInternal(new Point2(sx, sy)), top, sz - top, fil, GcodeWriter.TowerlessLiftFeed(layer.Index, s));
                Replay(LayerTimeKind.Fixed);
                _afterExit = true;
                return;
            }

            if (zt is long z && _z != z)
            {
                MoveZ(z, 0);                                                 // 写出器：纯 Z 不带 F，沿用模态 F
            }

            _afterExit = true;
        }

        private bool NextNeedsRetract(Point2? next, FilamentSettings fil, ExtrusionPath? nextPath = null, ObjectRef? nextOwner = null, List<Point2>? poly = null)
        {
            if (next is not Point2 n || _x is not long x || _y is not long y)
            {
                return true;
            }

            if (poly is not null)
            {
                return TravelPlanner.NeedsRetract(poly, fil, 0, _lastPath, nextPath, nextOwner, Zones, s.ReduceInfillRetraction);
            }

            Point2 from = t.ToInternal(new Point2(x, y));
            return TravelPlanner.NeedsRetract(TravelPlanner.TravelLengthNm(from, n), fil, 0, _lastPath, nextPath, nextOwner, Zones, s.ReduceInfillRetraction, from, n);
        }

        private CrossingGeometry? CrossingGeo(ExtrusionRole role) => CrossingLayer?.For(GcodeWriter.IsExternalRole(role) ? null : _crossingLastOwner);

        /// <summary>写出器 <c>CrossingBeginVisit</c>。</summary>
        private void CrossingBeginVisit(PathSegment seg)
        {
            if (!s.ReduceCrossingWall || seg.Owner is not ObjectRef o || ReferenceEquals(_crossingVisit, seg))
            {
                return;
            }

            _crossingVisit = seg;
            _crossingHead = false;
            _crossing.BeginVisit();
            if (_crossingLastOwner != o)
            {
                _crossing.UseExternalOnce();
            }

            _crossingLastOwner = o;
        }

        private List<Point2>? CrossingPlan(bool known, Point2 from, Point2 to, ExtrusionRole role, out bool usedExternalOnce)
        {
            known &= !_crossingUnclear;
            _crossingUnclear = false;
            return _crossing.Travel(s.ReduceCrossingWall, known, from, to, CrossingGeo(role), GcodeWriter.IsExternalRole(role), GcodeWriter.IsSupportRole(role), s.MaxTravelDetour, out usedExternalOnce);
        }

        /// <summary>写出器 <c>CrossingTowerRoute</c>。</summary>
        private Point2[] CrossingTowerRoute(bool positionKnown, Point2 from, Point2[] waypoints, Point2 target)
        {
            if (!s.ReduceCrossingWall)
            {
                return waypoints;
            }

            bool support = !_crossingHead && _lastPath is { } lp && GcodeWriter.IsSupportRole(lp.Role);
            positionKnown &= !_crossingUnclear;
            _crossingUnclear = false;
            return _crossing.TowerRoute(positionKnown, from, waypoints, target, CrossingLayer?.For(_crossingHead ? null : _crossingLastOwner), support, s.MaxTravelDetour);
        }

        /// <summary>写出器 <c>CrossingAfterTower</c>。</summary>
        public void CrossingAfterTower()
        {
            if (s.ReduceCrossingWall)
            {
                _crossing.UseExternalOnce();
            }
        }

        /// <summary>写出器 <c>CrossingAfterToolchange</c>。</summary>
        private void CrossingAfterToolchange(bool zeroLength, Point2 start)
        {
            if (!_crossingUnclear || !zeroLength)
            {
                return;
            }

            _crossingUnclear = false;
            if (s.ReduceCrossingWall)
            {
                _crossing.Travel(true, false, start, start, null, false, false, default, out _);
            }
        }

        /// <summary>写出器 <c>CrossingAfterExit</c>。</summary>
        private List<Point2>? CrossingAfterExit(Point2 from, Point2 start, ExtrusionPath p)
        {
            (Point2 To, List<Point2>? Path)? pending = _crossingPending;
            _crossingPending = null;
            if (pending is { } pd)
            {
                if (pd.To != start || pd.Path is not { } path)
                {
                    return null;
                }

                // 出口之后位置变了（层变更模板挪了 XY）：从实际位置重算，一次性标志已在出口用过。
                return path[0] == from ? path : _crossing.Replan(from, start, CrossingGeo(p.Role), GcodeWriter.IsExternalRole(p.Role), GcodeWriter.IsSupportRole(p.Role), false, s.MaxTravelDetour);
            }

            return s.ReduceCrossingWall && from != start ? CrossingPlan(true, from, start, p.Role, out _) : null;
        }

        private static PathSegment? FirstSegment(ReadOnlySpan<LayerStep> steps, LayerToolpaths tp)
        {
            if (steps.Length == 0 || steps[0].Kind != LayerStepKind.Block)
            {
                return null;
            }

            foreach (PathSegment seg in tp.Blocks[steps[0].Index].Segments)
            {
                if (seg.Paths.Length > 0)
                {
                    return seg;
                }
            }

            return null;
        }

        private void ReselectForTool()
        {
            if (objects is not { PerHead: true })
            {
                return;
            }

            ObjectWriterSettings h = objects.ForFilament(_tool);
            s = _selected switch
            {
                (_, ObjectIndex o, ExtrusionPath p) => h.ForPath(o, p),
                (_, ObjectIndex o, null) => h.For(o),
                (OutputLayer l, null, _) => h.AtLayerStart(l),
                _ => h.Global,
            };
        }

        private WriterSettings WipeSettings(ExtrusionPath path, WriterSettings current) =>
            _wipeSpeedSource is { } w && ReferenceEquals(w.Path, path) ? w.Settings : current;

        private void RetractWithWipe(ExtrusionPath path, FilamentSettings fil)
        {
            if (_retracted[_tool.Value] > 0 || fil.RetractLengthNm <= 0)
            {
                return;
            }

            if (WipeUsed(path))
            {
                RetractInPlace(fil);
                return;
            }

            WriterSettings ws = WipeSettings(path, s);
            double vw = ws.RoleBasedWipeSpeed
                ? SpeedPlanner.ExtrusionSpeed(path, _lastPathLayer, fil, ws)
                : ws.WipeSpeed;
            _requests.Clear();
            TravelPlanner.Wipe(path, fil, vw, fil.RetractLengthNm, _requests, start: LoopWipeStart(path));
            Replay(LayerTimeKind.Fixed);
            _retracted[_tool.Value] = fil.RetractLengthNm;
        }

        /// <summary><c>RetractLeavingTower</c>：离塔擦嘴，越出塔占地外缘或没有路径时原地回抽。</summary>
        private void RetractLeavingTower(FilamentSettings fil)
        {
            Point2[]? path = _towerExit;
            _towerExit = null;
            if (_retracted[_tool.Value] > 0 || fil.RetractLengthNm <= 0)
            {
                return;
            }

            if (path is { Length: >= 2 })
            {
                double vw = GcodeWriter.TowerExitSpeed(s, _wipeSpeedSource, _towerExitFeed);
                _requests.Clear();
                if (TowerExitWipe.TryRequests(path, fil, vw, k.TowerFootprintEdge, _requests))
                {
                    Replay(LayerTimeKind.Fixed);
                    _retracted[_tool.Value] = fil.RetractLengthNm;
                    return;
                }

                _requests.Clear();
            }

            RetractInPlace(fil);
        }

        /// <summary><c>RetractInPlace</c>。</summary>
        private void RetractInPlace(FilamentSettings fil)
        {
            if (_retracted[_tool.Value] > 0 || fil.RetractLengthNm <= 0)
            {
                return;
            }

            AddE(fil.RetractLengthNm, SpeedPlanner.FeedMmPerMin(fil.RetractSpeed));
            _retracted[_tool.Value] = fil.RetractLengthNm;
        }

        private void Replay(LayerTimeKind kind)
        {
            if (s.EnableArcFitting || _forceArcSpiral)
            {
                TravelPlanner.ArcSpirals(_requests);
            }

            TravelPlanner.FitLiftToBed(_requests, s.ExtruderAreas.HeadReach(s.Head(_tool), s.PrintableAreaBed), t, GcodeWriter.BoundsToleranceNm);
            foreach (MotionRequest r in _requests)
            {
                double f = r.FeedMmPerMin > 0 ? r.FeedMmPerMin : _f;
                switch (r.Kind)
                {
                    case MotionKind.Feed:
                        _f = r.FeedMmPerMin;
                        break;
                    case MotionKind.ZMove:
                        MoveZ(r.Z, r.FeedMmPerMin);
                        break;
                    case MotionKind.Retract:
                    case MotionKind.Deretract:
                        AddE(Math.Abs(r.ENm), f);
                        break;
                    case MotionKind.WipeMove:
                    case MotionKind.Travel:
                    case MotionKind.LiftTravel:
                    case MotionKind.TravelRestZ:
                    {
                        Point2 b = t.ToBed(new Point2(r.X, r.Y));
                        long? z = r.HasZ ? r.Z : _z;
                        Add(Length3(_x, _y, _z, b.X, b.Y, z), f, kind);
                        (_x, _y, _z) = (b.X, b.Y, z);
                        _f = f;
                        break;
                    }

                    case MotionKind.LiftArc:
                    {
                        // 螺旋抬升圆弧：XY 不动，整圈弧长与抬升量合成。
                        Add(_z is long z0 ? TravelPlanner.LiftArcLengthNm(r, z0) / 1e6 : 0, f, kind);
                        _z = r.Z;
                        _f = f;
                        break;
                    }

                    default:
                        break;                                           // 擦嘴标记
                }
            }

            _requests.Clear();
        }

        private double Capped(double travelF) => _f > 0 && _f <= travelF ? _f : travelF;

        private void MoveXy(Point2 bed, double feed)
        {
            double f = feed > 0 ? feed : _f;
            Add(Length3(_x, _y, _z, bed.X, bed.Y, _z), f, LayerTimeKind.Fixed);
            (_x, _y) = (bed.X, bed.Y);
            _f = f;
        }

        private void MoveZ(long z, double feed)
        {
            double f = feed > 0 ? feed : _f;
            if (_z is long z0)
            {
                Add(Math.Abs(z - z0) / 1e6, f, LayerTimeKind.Fixed);
            }

            _z = z;
            _f = f;
        }

        private void AddE(long eNm, double feed)
        {
            _lastENm = Math.Abs(eNm);
            double f = feed > 0 ? feed : _f;
            Add(Math.Abs(eNm) / 1e6, f, LayerTimeKind.EOnly);
            _f = f;
        }

        private void Add(double lengthMm, double feedMmPerMin, LayerTimeKind kind)
        {
            if (lengthMm > 0 && feedMmPerMin > 0)
            {
                _terms.Add(new LayerTimeTerm(lengthMm, feedMmPerMin / 60.0, kind));
            }
        }

        /// <summary>三维长度（mm）；起点任一坐标未知时为 0（无从计算）。</summary>
        private static double Length3(long? x0, long? y0, long? z0, long x1, long y1, long? z1)
        {
            if (x0 is not long ax || y0 is not long ay)
            {
                return 0;
            }

            double dx = (x1 - ax) / 1e6;
            double dy = (y1 - ay) / 1e6;
            double dz = z0 is long az && z1 is long bz ? (bz - az) / 1e6 : 0;
            return Math.Sqrt((dx * dx) + (dy * dy) + (dz * dz));
        }
    }
}
