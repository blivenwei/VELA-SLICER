using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Paths;
using SlicerNet.Core.Slicing;
using SlicerNet.Core.ToolChange;

namespace SlicerNet.Core.GCode;

/// <summary>延时摄影模板的插入路径〔Lix GCode.cpp〕。</summary>
internal enum TimelapseMode
{
    /// <summary><c>time_lapse_gcode</c> 为空：不插入。</summary>
    None,

    /// <summary>换层之后、换层模板之前插入，只有 <c>layer_num</c>、<c>layer_z</c>、<c>max_layer_z</c>。</summary>
    Plain,

    /// <summary>多头（或非螺旋 i3）传统路径：本层第一个塔段之前，没有塔段时在层末；带取位变量。</summary>
    Traditional,
}

/// <summary>延时摄影的作业级输入：最常用头（原版 cal_most_used_extruder：逐层计头数、取最多者，并列取编号大的）、physical_extruder_map（越界取第 0 个）、各耗材所在头（<c>filament_map</c> −
/// 1）；<see cref="I3"/> 为 i3（无塔层在岛的填充之前插入）；<see cref="Farthest"/> 为最远点延时摄影开〔Lix GCode.cpp〕。</summary>
internal sealed record TimelapseJob(
    TimelapseMode Mode,
    int MostUsedExtruder,
    IReadOnlyList<int> PhysicalExtruderMap,
    IReadOnlyList<int> FilamentHead,
    TimelapsePosPicker? Picker,
    int NozzleCount = 1,
    bool I3 = false,
    bool Farthest = false);

internal sealed partial class GcodeWriter
{
    private bool _timelapseInserted;   // 本层是否已插入（原版 has_insert_timelapse_gcode，逐层复位）
    private long _timelapseMaxZ;
    private bool _timelapseIslandDue;  // i3 无塔层：在第一个有填充的岛的填充之前插入
    private FarthestPoint? _tlFar;
    private OutputLayer? _tlLayer;     // 本层（行内拍照的模板变量取它）

    /// <summary>
    /// 本层最远点〔Lix GCode.cpp：分组之后、逐耗材写出之前〕：最远点延时摄影开时扫描，否则 null。
    /// 逐件时 <paramref name="tp"/> 为本对象本层的视图，拍照头取本对象的。写出器与层时间模型同一取法。
    /// </summary>
    private FarthestPoint? FarthestOf(LayerToolpaths tp) =>
        _job.Timelapse is { Farthest: true } tl
            ? FarthestPointTimelapse.Scan(tp, _job.Objects.Translation, _s.ArcsOn, tl.FilamentHead, _seqMostUsed ?? tl.MostUsedExtruder, tl.NozzleCount <= 1)
            : null;

    /// <summary>情形 A：最远点由拍照头打——塔前不插，挤出到最远点附近时行内拍照，没拍到时层末补拍。</summary>
    private bool FarthestCaseA => _tlFar is { PhotoHead: true };

    /// <summary>耗材 <paramref name="f"/> 在拍照头上（行内拍照的头判定，写出器与层时间模型共用）〔Lix GCode.cpp：<c>get_extruder_id(filament) == most_used_extruder</c>〕。</summary>
    private bool TimelapsePhotoHead(FilamentId f) =>
        _job.Timelapse is { } tl && (f.Value >= 0 && f.Value < tl.FilamentHead.Count ? tl.FilamentHead[f.Value] : 0) == (_seqMostUsed ?? tl.MostUsedExtruder);

    private void TimelapseFarthestLayer(OutputLayer layer, LayerToolpaths tp)
    {
        _tlLayer = layer;
        _tlFar = FarthestOf(tp);
    }

    /// <summary>
    /// 最远点行内拍照〔Lix GCode.cpp check_and_insert_timelapse〕：每条挤出写出之后以其终点（热床坐标，不减头偏移）调用；情形 A、本层未插、当前头为拍照头、终点距最远点不到 0.5 mm 时就地插入一次：
    /// 不回抽、不结束对象标签、不取位（取位变量为 (0, 0)）。展开后的模板带 XY 运动或展开不出时判 R2 <c>TIMELAPSE_INLINE_MOTION</c>。之后 X、Y 记回原处并要求下一条运动重申；Z 取模板最后的 Z（无则不变）。
    /// </summary>
    private void TimelapseInline(Point2 bed)
    {
        if (_tlFar is not { PhotoHead: true } far || _timelapseInserted || _tlLayer is not { } layer || _job.Timelapse is not { } tl)
        {
            return;
        }

        if (!TimelapsePhotoHead(_tool) || !FarthestPointTimelapse.Near(bed, far.Bed))
        {
            return;
        }

        long? x = _m.X;
        long? y = _m.Y;
        long? z = _m.Z;
        (double Value, double MinFeed)? feed = _m.FeedSnapshot;
        string key = MacroTemplateRunner.TemplateKey(WriterInsertionPoint.TimeLapse);
        TemplateOutcome o;
        try
        {
            o = Run(TimelapseCall(layer, TimelapseVars(tl, layer, inline: true)), beforeText: text =>
            {
                if (TimelapseInlineCheck.FirstUnsafeLine(text) is string line)
                {
                    throw new WriterSafetyRejectException(TimelapseInlineCheck.Reason(key, line));
                }
            });
        }
        catch (TemplateEvaluationException)
        {
            throw new WriterSafetyRejectException(TimelapseInlineCheck.Reason(key, null)); // 展开不出按命中处理
        }

        TakeOver(o);
        if (o.Text.Length > 0 && z is long pz && (_m.Z is not long ez || ez < pz - TimelapseInlineCheck.ZToleranceNm))
        {
            // 模板结束 Z 算不出或低于进入时：喷嘴会扎进已打部分。等于或高于进入 Z 照原版放行（取模板最后的 Z）。
            throw new WriterSafetyRejectException(TimelapseInlineCheck.ZReason(key, _m.Z, pz));
        }

        if (o.Text.Length > 0 && x is long px && y is long py)
        {
            _m.AssumeXy(px, py);
            _m.RequireXy();
        }

        if (o.Text.Length > 0 && feed is { } f)
        {
            // 模板可能改了固件 F（如 G1 F600），路径余下各段不带 F：照模板之前的挤出进给补写一行（原版不补）。
            Emit(_m.TryRewriteFeed(_buf, f, out int fn), fn);
        }

        _timelapseInserted = true;
    }

    /// <summary>传统路径在本层哪一步之前插入：有塔的层取第一个塔步骤（换刀或塔收尾）〔Lix GCode.cpp：首个塔段非空的换刀之前〕；没有塔步骤时为 −1，在层末插入。</summary>
    internal static int TimelapseStep(ReadOnlySpan<LayerStep> steps, bool towerLayer)
    {
        if (!towerLayer)
        {
            return -1;
        }

        for (int i = 0; i < steps.Length; i++)
        {
            if (steps[i].Kind != LayerStepKind.Block)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// i3 的岛内插入点〔Lix GCode.cpp〕：传统路径、<c>printer_structure</c> = i3、本层无塔时，在第一个有填充的岛打完非"先填充"区域的墙之后、它的填充之前插入。
    /// 岛内输出次序为墙 → 填充 → 先填充区域的墙 → 熨烫（LayerPathPlanner.EmitIsland），即本层对象片段中第一条填充类路径之前；原版 <c>region.infills</c> 含缝隙填充与熨烫。
    /// </summary>
    internal static bool IslandInfillRole(ExtrusionRole role) => role is ExtrusionRole.SparseInfill or ExtrusionRole.InternalSolidInfill or ExtrusionRole.TopSurface
        or ExtrusionRole.BottomSurface or ExtrusionRole.Bridge or ExtrusionRole.InternalBridge or ExtrusionRole.GapInfill or ExtrusionRole.Ironing;

    /// <summary>本层是否走 i3 岛内插入（写出器与层时间模型同一判定）。</summary>
    internal static bool TimelapseIslandLayer(TimelapseJob? job, bool towerLayer) => job is { Mode: TimelapseMode.Traditional, I3: true } && !towerLayer;

    /// <summary>i3 岛内插入〔Lix GCode.cpp〕：原版 <c>retract(false, false, auto_lift, true)</c>
    /// 后插模板，不结束对象标签；本库照传统路径的对象片段出口先结束片段（回抽并抬升、EXCLUDE_OBJECT_END），模板之后由调用方重新打开片段（与原版的已知差异）。</summary>
    private bool TimelapseIsland(PathSegment seg, ExtrusionPath p, OutputLayer layer)
    {
        if (!_timelapseIslandDue || _timelapseInserted || seg.Owner is null || !IslandInfillRole(p.Role))
        {
            return false;
        }

        TimelapseTraditional(layer, layerEnd: false);
        return true;
    }

    /// <summary>层头之后：复位逐层状态。<paramref name="previousTopNm"/> 为本层之前的最后一个层顶（原版 m_last_layer_z）。</summary>
    private void TimelapseLayerStart(long previousTopNm)
    {
        _timelapseInserted = false;
        _timelapseMaxZ = Math.Max(_timelapseMaxZ, previousTopNm);
    }

    private void TimelapsePlain(OutputLayer layer)
    {
        if (_job.Timelapse is not { Mode: TimelapseMode.Plain })
        {
            return;
        }

        TemplateOutcome o = Run(TimelapseCall(layer, null));
        if (((_exitDeferredOpen && _openSegment is not null) || _plainTcLiftPending) && o.MakesXyzUnknown)
        {
            throw DeferredExitTemplateMotion(layer);
        }

        TakeOver(o);
    }

    /// <summary>传统路径：回抽（含抬升）→ 对象标签结束 → 模板；之后 XY 视为未知，Z 取模板最后的 Z（由 <see cref="TakeOver"/> 接管）。<paramref name="layerEnd"/> 为层末插入：只在
    /// <c>retract_when_changing_layer</c> 时回抽。</summary>
    private void TimelapseTraditional(OutputLayer layer, bool layerEnd)
    {
        if (_job.Timelapse is not { } tl || _timelapseInserted)
        {
            return;
        }

        // 最远点情形 A〔Lix GCode.cpp：塔前与无塔换刀前不插；层末补拍，普通路径也补〕。
        bool caseA = FarthestCaseA;
        if (layerEnd ? tl.Mode != TimelapseMode.Traditional && !caseA : tl.Mode != TimelapseMode.Traditional || caseA)
        {
            return;
        }

        FilamentSettings fil = _s.Filament(_tool);
        bool retract = !layerEnd || fil.RetractWhenChangingLayer;
        if (_openSegment is not null)
        {
            // 对象片段出口一律回抽并抬升（与原版的已知差异）：原版层末不换层回抽时只结束标签，模板的空驶之后才回抽，被排除对象的补偿回抽会落到空驶上。
            // 层末且下一层第一步是无塔换刀时一次回抽到 r_tc（否则 END 之后两次回抽），在模板的空驶之前。
            // 原版插入前 retract(false, false, auto_lift_type, true)：z_hop_types 为 Auto / Spiral / Slope 时就地螺旋抬升，Normal 时竖直抬升〔Lix GCode.cpp〕。
            bool spiralLift = TimelapseSpiralLift(fil, _s, _job.Plan?.Skirt);
            long top = _m.Z ?? layer.ZNm;
            ExitSegment(ExitKind.Forced, top, null, null, toolchangeRetractNm: layerEnd ? NextTowerlessRetract(layer) : null, deferLift: spiralLift);
            if (spiralLift && _deferredLift is { } d && _m.X is long lx && _m.Y is long ly && _m.Z is long lz && d.Z > lz)
            {
                _deferredLift = null;   // 已抬起：_afterExit 照旧，其后的空驶只走 XY（原版 m_lifted）
                _liftExitEnd = d.End;
                _m.ForgetFeedText();
                _requests.Clear();
                TaskTranslation t = _job.Objects.Translation;
                TowerlessLiftRequests(_requests, t.ToInternal(new Point2(lx, ly)), top, d.Z - top, fil, TowerlessLiftFeed(layer.Index, _s));
                EmitRequests(t);
            }
        }
        else if (retract && _retracted[_tool.Value] == 0 && fil.RetractLengthNm > 0)
        {
            RetractInPlace(fil);   // 段外（塔段之后）只回抽；原版的抬升由其后进塔或模板自己的 Z 完成
        }

        TimelapseVariables vars = TimelapseVars(tl, layer);
        FlushDeferredLift(); // 推迟的出口抬升（换层出口已清 _openSegment）：插入块会走 XY，先补写原来的纯 Z
        Stream.MarkTemplateBlockStart();
        TemplateOutcome o = Run(TimelapseCall(layer, vars));
        TakeOver(o);
        if (o.Text.Length > 0)
        {
            _m.RequireXy();
        }

        _timelapseInserted = true;
    }

    /// <summary>传统延时摄影插入前的出口是否就地螺旋抬升（写出器与层时间模型共用）：原版 auto_lift_type〔Lix GCode.cpp〕。例外：逐件打印且共用裙边高于一层时照旧竖直抬升——其后物体低层的螺旋圈会以低于裙边顶的 Z 扫过裙边。</summary>
    internal static bool TimelapseSpiralLift(FilamentSettings fil, WriterSettings s, SkirtPlan? skirt) =>
        fil.ZHopType != ZHopType.Normal && !(s.ByObjectEndLift && skirt is { Height: > 1, PerObject: false });

    /// <summary>
    /// 本层之后换层出口交给无塔换刀出口（<see cref="DefersLayerExit"/>）、且换出的是当前耗材时，那次换刀的 r_tc（为 0 时出口不回抽，r = 0 时也回抽到 r_tc）；否则 null。
    /// 逐件打印时看扁平计划的下一项；本层是实例最后一层时，下一个实例首层的首步换刀在对象间序列里先于移到原点写出（<see cref="WriteObjectTransition"/>），同样一次回抽到 r_tc。
    /// </summary>
    private long? NextTowerlessRetract(OutputLayer layer)
    {
        if (_job.Plan is not { } plan)
        {
            return null;
        }

        int j;
        if (_seqLayer >= 0)
        {
            if (_seqNextFlat < 0 || _seqNextMergedSkirt || plan.Layers[_seqNextFlat].Steps.Length == 0
                || !_seqNextIsBoundary && !DefersLayerExit(plan.Layers[_seqNextFlat].Steps, plan, _seqNextOut))
            {
                return null;
            }

            j = _seqNextFlat;
        }
        else
        {
            if (layer.Index + 1 >= plan.Layers.Length || !DefersLayerExit(plan.Layers[layer.Index + 1].Steps, plan, layer.Index + 1))
            {
                return null;
            }

            j = layer.Index + 1;
            while (plan.Layers[j].Steps.Length == 0 && j + 1 < plan.Layers.Length)
            {
                j++;
            }
        }

        LayerStep first = plan.Layers[j].Steps[0];
        if (first.Kind != LayerStepKind.Toolchange || plan.Events[first.Index] is not { Dest: not PurgeDest.Tower } evt || evt.From != _tool)
        {
            return null;
        }

        return evt.RetractOutNm;
    }

    private TemplateCall TimelapseCall(OutputLayer layer, TimelapseVariables? vars) =>
        new(WriterInsertionPoint.TimeLapse, _tool, ELayer(layer), layer.ZNm, _m.GcodePosition(), TemplateRetracted(), new long[_retracted.Length],
            MaxLayerZNm: _timelapseMaxZ, Timelapse: vars);

    private TimelapseVariables TimelapseVars(TimelapseJob tl, OutputLayer layer, bool inline = false)
    {
        int curExtruder = _tool.Value < tl.FilamentHead.Count ? tl.FilamentHead[_tool.Value] : 0;
        int mostUsed = _seqMostUsed ?? tl.MostUsedExtruder;
        int x = 0;
        int y = 0;
        bool clear = true;
        if (tl.Picker is { } picker)
        {
            // 当前位置取热床坐标（原版 m_writer.get_position；位置未知时按 0）。
            // 逐件〔Lix GCode.cpp〕：当前层属当前对象，已打印对象表末项为当前对象。
            bool seq = _seqLayer >= 0 && _printedObjects.Count > 0;
            // 最远点开时传最远点（盘内坐标）：候选罚值改为到最远点的 L1 距离。
            (long X, long Y)? far = _tlFar is { } f ? picker.ToPlate(f.Bed) : null;
            var ctx = new TimelapsePosPicker.PickContext(_m.X ?? 0, _m.Y ?? 0, layer.ZNm / 1e6, seq ? _printedObjects[^1] : null, mostUsed, curExtruder,
                seq ? _printedObjects : null, far);
            if (!inline)
            {
                (x, y) = picker.Pick(ctx); // 行内拍照不取位，取原版缺省位 (0, 0)〔Lix GCode.cpp skip_pos_pick〕
            }

            clear = picker.ClearToX0(ctx);
        }

        // timelapse_inline_photo = skip_pos_pick；farthest_point_timelapse_enabled = 本层开关。
        return new TimelapseVariables(Physical(tl, mostUsed), Physical(tl, curExtruder), x, y, x != 0 || y != 0, inline, _tlFar is not null, clear);
    }

    private static int Physical(TimelapseJob tl, int extruder) =>
        tl.PhysicalExtruderMap.Count == 0 ? 0 : extruder >= 0 && extruder < tl.PhysicalExtruderMap.Count ? tl.PhysicalExtruderMap[extruder] : tl.PhysicalExtruderMap[0];
}
