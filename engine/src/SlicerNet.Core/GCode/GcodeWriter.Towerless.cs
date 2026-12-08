using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Paths;
using SlicerNet.Core.Slicing;
using SlicerNet.Core.ToolChange;

namespace SlicerNet.Core.GCode;

/// <summary>
/// 无塔换刀序列与料架起挤，只在 <see cref="TowerlessGate.Open"/> 为真时可达。与带塔序列（<see cref="WriteToolchange"/>）的差别：对象片段出口原地回抽到 r_tc 后纯 Z 抬升（不写螺旋、不空移，第 2、3、18 步不写）；
/// 第 9 步模板之后写 S6 行（模板须满足 <see cref="CheckTowerlessTemplate"/>，否则 E-TC-005）；第 16 步在当前 Z 下给出 X、Y 再降到层顶，第 17 步恢复回抽在对象片段之外写出。
/// </summary>
internal sealed partial class GcodeWriter
{
    /// <param name="boundary">逐件对象间的换刀（<see cref="WriteObjectTransition"/>）：第 16、17 步不写，由调用方抬升并移到新实例原点，回抽留到新实例首次挤出时恢复；<paramref
    /// name="layer"/> 为新实例的首层，<paramref name="nextStart"/> 不用。</param>
    /// <param name="nextZ">下一块第一条路径在混色子层段上时为其子层 Z：第 16 步降到它、第 17 步在它上恢复回抽。</param>
    /// <param name="nextSegment">下一块的第一个非空片段（照原版次序留段时用来判条件，<see cref="CanHoldSegment"/>）。</param>
    private void WriteTowerlessToolchange(ToolchangeEvent evt, OutputLayer layer, Point2 nextStart, bool boundary = false, long? nextZ = null, PathSegment? nextSegment = null)
    {
        FilamentSettings from = _s.Filament(evt.From);
        FilamentSettings to = _s.Filament(evt.To);
        TaskTranslation t = _job.Objects.Translation;
        int eventIndex = evt.K - 1;
        bool s6 = evt.DockPrimeNm is long;
        // 风扇按此刻的冷却计划所在层：对象间换刀时仍为上一实例的最后一层（原版此段不经冷却缓冲区，新实例首层的风扇由层头强制写出）。
        int fanLayer = boundary ? _cooling!.Layer : GLayer(layer);

        // 照原版次序：片段不在换刀前结束，换刀回抽（带擦嘴）、filament_end、螺旋抬升、模板与 T 都留在片段内，
        // END 推迟到下一片段的 START 之前〔Lix 3bd21e04 GCode.cpp set_extruder；GCodeWriter.cpp add_object_change_labels〕。
        bool held = !boundary && CanHoldSegment(nextSegment, nextZ, evt.To);
        // 本层第一步的换刀、片段已由换层出口关闭（PlainTowerlessFirst）：照原版抬升写在 filament_end 与降温行之后、为螺旋（同留段的第 6 步），
        // 起点为擦嘴终点、基准为本层层顶（原版换层的 travel_to_z 懒执行）〔Lix 3bd21e04 GCode.cpp；GCodeWriter.cpp eager_lift〕。
        _plainTcLiftPending = false; // 换刀开始：其后的抬升由本序列写（lateLift 或换刀出口）
        bool lateLift = !held && !boundary && _openSegment is null && _splitTowerlessEnd is null && _firstPathOfLayer && _seqLayer < 0 && _landTop is null
            && nextZ is null && _job.Plan is { Lane: null };

        if (held)
        {
            HoldForTowerlessToolchange(evt, layer, from);
        }
        else
        {
            ExitForTowerlessToolchange(evt, layer, from, lift: !lateLift);
        }

        // 第 4 步：filament_end（旧耗材）。
        // layer_z 照原版取此刻喷嘴 Z（打印坐标，即写出器 Z − z_offset；抬升后的高度），Z 未知时取层顶〔RC1 GCode.cpp〕。
        TakeOver(Evaluate(WriterInsertionPoint.FilamentEnd, ELayer(layer), _m.Z ?? layer.ZNm, filamentId: evt.From, current: evt.From));

        foreach (TemperatureRequirement r in _job.Plan!.Temperatures)
        {
            if (r.Event == eventIndex && r.Kind == TempKind.SwapOutCool)
            {
                CheckNozzleTemp(r.Filament, r.TargetC);
                NoteTemp(r.Filament, r.TargetC, confirms: false);
                _e.Line("temp.cooldown", GcEmitter.A("t", r.TargetC), GcEmitter.A("n", r.Filament.Value));
                _coolLines[eventIndex] = Stream.Lines.Count - 1;
            }
        }

        // 留段时第 6 步照原版在 filament_end 与降温行之后：G1 F 与螺旋抬升〔Lix 3bd21e04 GCode.cpp retract(false, false, SpiralLift, true)；GCodeWriter.cpp eager_lift〕。
        if (held || lateLift)
        {
            TowerlessSpiralLift(layer, from);
        }

        // 第 7、8 步：补抬 Z、安全 Y。留段与层首螺旋抬升时只保 V-A.1 的底线（原版不补抬）。
        long? delta = held || lateLift ? TowerlessClearNm : null;
        long? predicted = WriteSafeZAndY(layer.Index, withTemplate: true, ChangeMaxLayerZ(ELayer(layer), layer.ZNm), delta);

        bool dockWritten = false;
        TemplateOutcome o = EvaluateChange(evt.From, evt.To, ELayer(layer), layer.ZNm, evt.K + 1, layer.Index, predicted,
            s6 ? () => { WriteDockPrime(evt); dockWritten = true; } : null, _s.ManualFilamentChange ? null : () => WriteFanBeforeTool(evt.From, evt.To, fanLayer), deltaNm: delta);
        CheckTowerlessTemplate(o, evt, layer.Index);
        if (o.HasM109ForNext)
        {
            foreach (TemperatureRequirement r in _job.Plan.Temperatures)
            {
                if (r.Event == eventIndex && r.Kind == TempKind.Wait)
                {
                    _tempEvents.Add(new TempEvent(_lastTemplateFirst, 0, r.Filament, r.TargetC, true));
                }
            }
        }

        _tool = evt.To;
        _e.Tool = _tool;
        ReselectForTool();
        int? anchor = o.FirstToolLine is int ftl && o.Text.Length > 0 ? _lastTemplateFirst + ftl + _lastToolShift : null;
        TakeOver(o);   // 加速度只在模板含改加速度的命令时作废

        long? zAtT = o.ZAtFirstToolNm;
        if (anchor is null || _s.ManualFilamentChange)
        {
            // 手动换料：同塔路径，模板之后另写注释行〔GCode.cpp〕。
            WriteFanBeforeTool(evt.From, evt.To, fanLayer);
            WriteToolSelect(evt.To);
            if (anchor is null)
            {
                anchor = Stream.Lines.Count - 1;
                AssertToolZ(anchor.Value, layer.Index, delta);
                zAtT = _m.Z;
            }
        }

        _anchors[eventIndex] = anchor.Value;
        AfterToolChange();
        SyncSnapshot();
        RecapAccelAfterToolChange(o);

        // 第 12 步：等温（模板未含 M109 T{n} 时；模板非空而未在第一个 T 前设温时 S6 已判 E-TC-005）。
        if (!o.HasM109ForNext)
        {
            foreach (TemperatureRequirement r in _job.Plan.Temperatures)
            {
                if (r.Event == eventIndex && r.Kind == TempKind.Wait)
                {
                    CheckNozzleTemp(r.Filament, r.TargetC);
                    NoteTemp(r.Filament, r.TargetC, confirms: true);
                    _e.Line("temp.wait", GcEmitter.A("t", r.TargetC), GcEmitter.A("n", r.Filament.Value));
                }
            }
        }

        if (s6 && !dockWritten)
        {
            // 模板为空：引擎写的 T 与 M109 之后（两者之间只有不移动的命令）。
            WriteDockPrime(evt);
            dockWritten = true;
        }

        if (dockWritten)
        {
            // 料架起挤宏先回填换入头的 r_in、挤出净量、末尾留 R = 0.5 mm 回抽，换入头的累计回抽量
            // 从此刻起记为 R，第 17 步恢复 R + restart_extra（P7t 的 RestoreInNm 同口径）。照 Core 恢复 r_in 时零件起点多挤 r_in − R，真机撞件。
            _retracted[_tool.Value] = DockPrime.EndRetractNm;

            // S6 行是引擎写的起挤宏：坐标模式按登记可能变（preserved / G90 / G91；校验器登记 unknown）。模板在它之后没有
            // G90 / G91 时补写 G90（同 TemplateMotion 对模板内起挤宏的处理）；U1 默认模板其后有 G90，不多写。
            if (!(o.Text.Length > 0 && o.FirstToolLine is int ft && CoordModeAfterLine(o.Text, ft)))
            {
                _pendingG90 = true;
            }

            // 第 12b 步（真机卷丝）：起挤之后、回零件之前按换入耗材的 retraction_length 原地回抽，空驶不带压；
            // 第 17 步连同宏末尾的 0.5 mm 一起恢复。先写挂起的 G90（与模板自带的 G90 同位置），再写回抽行（写法同首次使用的头的原地回抽）。
            if (evt.DockRetractNm > 0)
            {
                FlushModes();
                FilamentSettings dockTo = _s.Filament(evt.To);
                long dockUnits = AdvanceCarry(_tool.Value, -evt.DockRetractNm);
                Emit(_m.TryE(_buf, dockUnits, SpeedPlanner.FeedMmPerMin(dockTo.RetractSpeed), EOnlySource.Retract, out int dockLen), dockLen, RetractComment);
                _retracted[_tool.Value] += evt.DockRetractNm;
            }
        }

        (int part, int aux) = FanTargets(evt.To, fanLayer);
        part = MinPwm(part);
        if (_s.AuxiliaryFan)
        {
            _e.CommentedLine("fan.aux", AuxFanComment(aux), GcEmitter.A("s", aux));
            _auxFan = aux;
        }

        _e.CommentedLine("fan.part", PartFanComment(part), GcEmitter.A("s", part));
        _partFan = part;
        _roleFanOn = false;

        // 第 12a 步：模板或 S6 写过料架起挤时重申 Z_T。照原版次序（风扇 → filament_start → 恢复温度紧接模板）写在第 15 步之后、第 16 步之前；
        // filament_start 展开文本含会移动的命令时仍写在它之前（重申与起挤之间只许不移动的命令）。
        long? reassertZ = o.HasPreextrude || dockWritten
            ? zAtT ?? throw new InvalidOperationException("Z at T unknown after a checked change_filament_gcode")
            : null;

        // 第 14 步：filament_start（新耗材）。待重申时按此前的状态求值：position[2] 与 layer_z 都取 Z_T。原版此刻写出器 Z 总是已知（取模板最后一个 Z 字面值），读 position[2] 的模板在原版不会报
        // E-UNKNOWN-POS；这里取真实的 Z_T 而不仿原版那个不看 G91 的值（偏安全）。
        long? pendingZ = reassertZ;
        if (held && reassertZ is long assumed)
        {
            // 第 12a 步照原版不写：Z 记为 Z_T（原版取模板最后一个 Z 字面值，不写重申行）；第 16 步首条定位直接在 Z_T 走 XY（校验器 V-A.10 收窄）。
            _m.AssumeZ(assumed);
            reassertZ = null;
        }

        TakeOver(Evaluate(WriterInsertionPoint.FilamentStart, ELayer(layer), pendingZ ?? _m.Z ?? layer.ZNm, filamentId: evt.To, zOverrideNm: pendingZ, beforeText: text =>
        {
            if (reassertZ is long rz && Macro.CommandScan.Of(text).MakesXyzUnknown)
            {
                ReassertZ(rz);
                reassertZ = null;
            }
        }));

        foreach (TemperatureRequirement r in _job.Plan.Temperatures)
        {
            if (r.Event == eventIndex && r.Kind == TempKind.Restore)
            {
                CheckNozzleTemp(r.Filament, r.TargetC);
                NoteTemp(r.Filament, r.TargetC, confirms: _s.ToolChangeTemperatureWait);
                _e.Line(RestoreFamily, GcEmitter.A("t", r.TargetC), GcEmitter.A("n", r.Filament.Value));
            }
        }

        WriteFilamentPressureAdvance(evt.To);

        if (reassertZ is long rzLate)
        {
            ReassertZ(rzLate);   // 第 12a 步（见上）
        }

        if (_retracted[_tool.Value] + evt.RestartExtraNm != evt.RestoreInNm)
        {
            throw new InvalidOperationException("incoming head retraction differs from the planned restore amount (S-TC-001 3.4.1 step 17)");
        }

        if (held)
        {
            // 第 16、17 步留给下一片段的开头：; printing object → 空驶加速度 → [首次使用的头原地回抽] → 推迟的 END → START → 首条定位 → 恢复回抽（OpenSegment）。
            _tlEntry = new TowerlessEntry(evt, layer, nextStart, o);
            return;
        }

        if (boundary)
        {
            // 只在确有待恢复回抽时留给下一次恢复回抽；未回抽则不恢复（TravelPlanner.Deretract），覆盖值不能留给之后的普通回抽
            _restartExtraOnce = _retracted[_tool.Value] > 0 ? evt.RestartExtraNm : null;
            return;
        }

        // 下一块不是对象片段（brim、裙边等全局片段）时，回位空驶先写空驶加速度，在首次使用的头回抽之前（原版 travel_to → set_travel_acceleration）；
        // 下一块是对象片段时原版的空驶在 ; printing object 之后，加速度由 OpenSegment 照原版写，这里不写。
        if (!(nextSegment is { Owner: ObjectRef } && _s.ObjectSegments))
        {
            WriteAccel(null, layer.Index == 0);
        }

        Point2? travelFrom = _towerlessFrom;
        long firstUse = TowerlessFirstUseRetract(evt, to, nextStart);
        TowerlessPosition(evt, layer, nextStart, o, nextZ, firstUse);
        // 下一对象片段开头照原版重判空驶加速度：原版这次空驶在 ; printing object 之后、从换刀前位置起，短空驶的判定按换刀前位置。
        _travelAccelFor = null;
        _travelAccelFrom = travelFrom;
    }

    /// <summary>照原版次序留段的无塔换刀，其第 16、17 步留给下一片段开头（<see cref="OpenSegment"/>）。</summary>
    private sealed record TowerlessEntry(ToolchangeEvent Evt, OutputLayer Layer, Point2 NextStart, TemplateOutcome Change)
    {
        public long FirstUse { get; set; }
    }

    private TowerlessEntry? _tlEntry;

    /// <summary>留段时的片段（END 推迟写出）。</summary>
    private ObjectRef? _heldSegment;

    /// <summary>照原版次序留段的条件：层内（不是本层第一步、不是推迟的换层出口）、逐层、打开的片段已写 stop、写对象标签与排除对象，下一块第一片段属对象且在层顶；没有逐物体裙边、待插的 i3 岛内延时摄影。其余照旧在换刀前结束片段。</summary>
    /// <summary>换入耗材的 filament_start 原文可证不移动（按耗材缓存）：会移动的 filament_start 在 T 之后、旧片段内执行，不按原版留段。</summary>
    private bool FilamentStartStatic(FilamentId to)
    {
        _filamentStartStatic ??= new bool?[_s.Filaments.Count];
        return _filamentStartStatic[to.Value] ??= _templates.FilamentStartNeverMoves(to);
    }

    private bool?[]? _filamentStartStatic;

    private bool CanHoldSegment(PathSegment? next, long? nextZ, FilamentId to) =>
        _openSegment is not null && _segmentStopWritten && !_firstPathOfLayer && !_exitDeferredOpen && _splitTowerlessEnd is null && _seqLayer < 0
        && _landTop is null // 当前片段在层顶：混色 / Local-Z 子层段上的换刀不留段（原版子层段的换刀在段区内、物体标签外〔Lix 3bd21e04 GCode.cpp〕；留段的螺旋抬升会从子层 Z 斜穿本层材料）
        && _s.ExcludeObject && next is { Owner: ObjectRef, LocalZNm: null } && nextZ is null && FilamentStartStatic(to)
        && _job.Plan?.Skirt is not { PerObject: true } && !(_timelapseIslandDue && !_timelapseInserted);

    /// <summary>首次使用的头（计划恢复量为 0）：原版 travel_to 从换刀前位置起判 needs_retraction，换入头未回抽时先原地回抽 retraction_length（无擦嘴路径），落下后恢复同量；净量为 0。用过的头已带
    /// r_tc 回抽，不写。返回回抽量。</summary>
    private long TowerlessFirstUseRetract(ToolchangeEvent evt, FilamentSettings to, Point2 nextStart)
    {
        long firstUse = 0;
        if (evt.RestoreInNm == 0 && _towerlessFrom is Point2 tf
            && TravelPlanner.NeedsRetract(TravelPlanner.TravelLengthNm(tf, nextStart), to, 0, _lastPath, null, null, RetractZones.Empty, false, tf, nextStart))
        {
            firstUse = to.RetractLengthNm;
            long ru = AdvanceCarry(_tool.Value, -firstUse);
            Emit(_m.TryE(_buf, ru, SpeedPlanner.FeedMmPerMin(to.RetractSpeed), EOnlySource.Retract, out int rn), rn, RetractComment);
        }

        _towerlessFrom = null;
        return firstUse;
    }

    /// <summary>第 16、17 步：首条定位——当前 Z 下同时给出 X、Y 到下一块第一条路径的起点，再降到层顶；恢复回抽。</summary>
    private void TowerlessPosition(ToolchangeEvent evt, OutputLayer layer, Point2 nextStart, TemplateOutcome o, long? nextZ, long firstUse)
    {
        FilamentSettings to = _s.Filament(evt.To);
        TaskTranslation t = _job.Objects.Translation;
        long travelF = (long)SpeedPlanner.FeedMmPerMin(_s.TravelSpeed);
        if (_m.Z is null)
        {
            long safeZ = Math.Max(_hMax + DeltaSafeNm, layer.ZNm + Math.Max(to.ZHopNm, 0));
            Emit(_m.TryZ(_buf, safeZ, travelF, out int sz), sz);
            _m.ForgetFeedText();
        }

        long startZ = nextZ ?? layer.ZNm;
        if (_m.Z is long zNow && zNow < startZ)
        {
            throw new InvalidOperationException("tower-less toolchange would position below the layer top (S-TC-001 3.4.4 item 6)");
        }

        Point2 nb = t.ToBed(nextStart);
        _m.RequireXy();
        Emit(_m.TryMove(_buf, nb.X, nb.Y, null, 0, travelF, out int pn), pn);
        Emit(_m.TryZ(_buf, startZ, null, out int zl), zl);
        if (DuplicateEntryZ(o, startZ, firstUse))
        {
            // 原版：travel_to_xyz 在位置不明时先 XY 再 G1 Z（will_move_z 为真时），随后 _extrude 的"ensure Z matches planned layer height"
            // 强制再写一次 G1 Z〔Lix 3bd21e04 GCode.cpp；GCodeWriter.cpp〕。同一 Z，不产生运动。
            _m.ForgetZ();
            Emit(_m.TryZ(_buf, startZ, null, out int zd), zd, "ensure Z matches planned layer height");
        }
        if (nextZ is not null)
        {
            _segTop = startZ; // 已在下一子层段的 Z 上：入段不再升回层顶（原版 set_extruder 之后直接在子层 Z 打）
        }

        // 第 17 步：恢复回抽（s5）。照旧时写在下一对象片段之外；留段时照原版写在下一片段的 START 之后。
        if (evt.RestoreInNm + firstUse > 0)
        {
            long units = AdvanceCarry(_tool.Value, evt.RestoreInNm + firstUse);
            Emit(_m.TryE(_buf, units, SpeedPlanner.FeedMmPerMin(to.DeretractSpeed), EOnlySource.ToolchangeRestore, out int dn), dn, UnretractComment);
        }

        _retracted[_tool.Value] = 0;
        _retractFrom[_tool.Value] = -1;
        _afterExit = false;
        _crossingUnclear = _s.ReduceCrossingWall;                        // 原版 set_extruder 之后位置不明
    }

    /// <summary>留段的无塔换刀在下一片段开头的前半（<see cref="OpenSegment"/> 中，空驶加速度之后、START 之前）：[首次使用的头原地回抽] → 推迟的 <c>EXCLUDE_OBJECT_END</c>。</summary>
    private void TowerlessEntryBeforeStart()
    {
        TowerlessEntry en = _tlEntry ?? throw new InvalidOperationException("no held tower-less entry");
        en.FirstUse = TowerlessFirstUseRetract(en.Evt, _s.Filament(en.Evt.To), en.NextStart);
        if (_heldSegment is ObjectRef h)
        {
            Stream.MarkHeldSegmentEnd();
            _e.Line("object.end", GcEmitter.A("name", FileFrame.ExcludeName(_job.Objects, _job.Objects[h.ObjectIndex], h.Instance)));
            _heldSegment = null;
        }
    }

    /// <summary>留段的无塔换刀在下一片段开头的后半（START 之后）：第 16、17 步。</summary>
    private void TowerlessEntryAfterStart()
    {
        TowerlessEntry en = _tlEntry ?? throw new InvalidOperationException("no held tower-less entry");
        _tlEntry = null;
        TowerlessPosition(en.Evt, en.Layer, en.NextStart, en.Change, null, en.FirstUse);
    }

    /// <summary>
    /// 出口推迟到不经塔的换刀（无塔作业，或有塔作业离网格纯支撑层上的换入）时，换层模板 <c>layer_change_gcode</c> 的展开文本会动
    /// （判定行 <c>TOOLCHANGE_LAYER_TEMPLATE_MOTION</c>）：值为输出层号（从 1 起）。
    /// </summary>
    private static Pipeline.PipelineFailureException DeferredExitTemplateMotion(OutputLayer layer)
    {
        string value = "layer " + (layer.Index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
        Pipeline.SupportReason reason = Pipeline.SupportReason.Of("config", TcCodes.ToolchangeLayerTemplateMotion, value, "TOOLCHANGE_LAYER_TEMPLATE_MOTION");
        return Pipeline.PipelineFailureException.Unsupported("E-SUP-RUNTIME", reason);
    }

    /// <summary>无塔换刀出口前半：stop → [擦嘴，只走 XY，要回抽时] → <c>EXCLUDE_OBJECT_END</c>；返回 END 行。</summary>
    private int? CloseForTowerless(ToolchangeEvent evt)
    {
        int f = _tool.Value;
        StopSegment();
        if (evt.RetractOutNm - _retracted[f] > 0 && _retracted[f] == 0 && _lastPath is not null)
        {
            WipeXyOnly(_lastPath, _s.Filament(_tool));
        }

        _finalWipeArmed = false;
        return CloseSegment();
    }

    /// <summary>无塔换刀出口：stop → [擦嘴，只走 XY] → END → 原地回抽 (r_tc − 已回抽，取正) → <c>G1 F{空驶}</c> → 纯 Z 抬升 h = max(0, min(z_hop,
    /// printable_height − Z))。没有打开的片段时只写回抽与抬升。P8 的 c_k 取在这次回抽之前；该头已在回抽状态时取在进入回抽状态的那一行之前。</summary>
    /// <param name="lift">为 false 时不写 <c>G1 F</c> 与纯 Z（层首换刀照原版在 filament_end 之后螺旋抬升，由调用方写）。</param>
    private void ExitForTowerlessToolchange(ToolchangeEvent evt, OutputLayer layer, FilamentSettings from, bool lift = true)
    {
        int f = _tool.Value;
        long extra = Math.Max(0, evt.RetractOutNm - _retracted[f]);
        int? endLine = null;
        if (_openSegment is not null)
        {
            endLine = CloseForTowerless(evt);
        }
        else if (_splitTowerlessEnd is int early)
        {
            endLine = early; // 子层层末已先写 END（推迟出口拆分），本出口只写其后的回抽与抬升
            _splitTowerlessEnd = null;
        }
        else
        {
            Stream.MarkTowerlessToolchangeStart();                     // 片段已在此前关闭（换层出口等）：那次出口的区间到此为止，回抽与抬升属换刀块
        }

        _towerlessFrom = _m.X is long fx && _m.Y is long fy ? _job.Objects.Translation.ToInternal(new Point2(fx, fy)) : null;

        if (_retracted[f] > evt.RetractOutNm)
        {
            // 已回抽量大于 r_tc：不回填，而 P7t 按 r_tc 定了恢复量与 S6 的 r_in，两本账对不上（fail-closed）。
            throw new WriterPreconditionException("E-TC-005.towerless_retracted", Stream.Lines.Count, layer.Index, ("layer", (layer.Index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)), ("tool", f.ToString(System.Globalization.CultureInfo.InvariantCulture)), ("retracted", FormatMm(_retracted[f])), ("retract", FormatMm(evt.RetractOutNm)));
        }

        if (_retracted[f] > 0)
        {
            _swapOutAt[evt.K - 1] = _retractFrom[f] switch
            {
                >= 0 => _retractFrom[f],
                RetractFromTemplate => throw new WriterPreconditionException("E-TC-005.towerless_template_retract", Stream.Lines.Count, layer.Index, ("layer", (layer.Index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)), ("tool", f.ToString(System.Globalization.CultureInfo.InvariantCulture))),
                _ => throw new InvalidOperationException("tower-less toolchange: the swap-out head is retracted but the retraction start is unknown (S-TC-001 3.4.9)"),
            };
        }
        else
        {
            _swapOutAt[evt.K - 1] = Stream.Lines.Count;
        }

        int? retractLine = null;
        if (extra > 0)
        {
            if (_retracted[f] == 0)
            {
                _retractFrom[f] = Stream.Lines.Count;
            }

            long units = AdvanceCarry(f, -extra);
            Emit(_m.TryE(_buf, units, SpeedPlanner.FeedMmPerMin(from.RetractSpeed), EOnlySource.ToolchangeRetract, out int rn), rn, ToolchangeRetractComment);
            retractLine = Stream.Lines.Count - 1;
        }

        _retracted[f] = Math.Max(_retracted[f], evt.RetractOutNm);

        if (!lift)
        {
            if (endLine is int e0)
            {
                _exitRecords[e0] = new ExitOrderCheck.ExitRecord(retractLine, retractLine is null ? null : extra, null, null);
                Stream.MarkTowerlessToolchangeStart();
            }

            _afterExit = false;
            return;
        }

        _m.ForgetFeedText();
        Emit(_m.TryFeed(_buf, SpeedPlanner.FeedMmPerMin(_s.TravelSpeed), out int fn), fn);
        // 换层出口交给本出口时（DefersLayerExit），此刻 Z 仍为上一层层顶：抬到新层层顶 + h。Z 未知且逐件时取已打印最高层顶（对象间换刀时 layer 是新实例首层，按它会在已打印的高物体旁落到首层高）。混色槽子层：喷嘴在子层 Z
        // 时以当前 Z 为抬升基准〔Lix 3bd21e04 GCodeWriter.cpp eager_lift〕。
        long z = _subZ is long sz && _m.Z == sz ? sz : Math.Max(_m.Z ?? (_seqLayer >= 0 ? Math.Max(_seqMaxZ, layer.ZNm) : layer.ZNm), layer.ZNm);
        long h = Math.Max(0, Math.Min(from.ZHopNm, Math.Max(0, _s.PrintableHeightNm - z)));
        // 原版 set_extruder 的 eager_lift 之后 m_lifted = 本次 target_lift（retract_lift_enforce 不许抬时不调用，保持 0）〔Lix 3bd21e04 GCodeWriter.cpp；GCode.cpp〕。
        FilamentSettings lf = LiftFil(from);
        _towerlessLiftBaseZ = z;
        _towerlessOrigLifted = TravelPlanner.CanLift(z, lf) ? lf.ZHopNm : 0;
        int? zLine = null;
        if (z + h != _m.Z)
        {
            int before = Stream.Lines.Count;
            Emit(_m.TryZ(_buf, z + h, null, out int zn), zn, h > 0 ? TravelPlanner.LiftComment : null);
            zLine = Stream.Lines.Count > before ? Stream.Lines.Count - 1 : null;
        }

        if (endLine is int e)
        {
            _exitRecords[e] = new ExitOrderCheck.ExitRecord(retractLine, retractLine is null ? null : extra, zLine, zLine is null ? null : z + h + _s.ZOffsetNm);
            Stream.MarkTowerlessToolchangeStart();                     // 本出口的区间到此为止，其后是换刀模板与 T
        }

        _afterExit = false;
    }

    /// <summary>留段的无塔换刀出口〔Lix 3bd21e04 GCode.cpp set_extruder → retract(true)〕：片段已写 stop、不写 END（推迟到下一片段的 START 之前）；回抽到
    /// r_tc——未回抽且有可擦的路径时沿刚打印的路径擦嘴并回抽，否则原地补到 r_tc；不抬升（原版 lazy_lift）。P8 的 c_k 取法同 <see cref="ExitForTowerlessToolchange"/>。</summary>
    private void HoldForTowerlessToolchange(ToolchangeEvent evt, OutputLayer layer, FilamentSettings from)
    {
        int f = _tool.Value;
        _heldSegment = _openSegment;
        _openSegment = null;
        _segmentStopWritten = false;
        _finalWipeArmed = false;
        Stream.MarkHeldSegmentStart();
        _towerlessFrom = _m.X is long fx && _m.Y is long fy ? _job.Objects.Translation.ToInternal(new Point2(fx, fy)) : null;

        if (_retracted[f] > evt.RetractOutNm)
        {
            throw new WriterPreconditionException("E-TC-005.towerless_retracted", Stream.Lines.Count, layer.Index, ("layer", (layer.Index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)), ("tool", f.ToString(System.Globalization.CultureInfo.InvariantCulture)), ("retracted", FormatMm(_retracted[f])), ("retract", FormatMm(evt.RetractOutNm)));
        }

        if (_retracted[f] > 0)
        {
            _swapOutAt[evt.K - 1] = _retractFrom[f] switch
            {
                >= 0 => _retractFrom[f],
                RetractFromTemplate => throw new WriterPreconditionException("E-TC-005.towerless_template_retract", Stream.Lines.Count, layer.Index, ("layer", (layer.Index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)), ("tool", f.ToString(System.Globalization.CultureInfo.InvariantCulture))),
                _ => throw new InvalidOperationException("tower-less toolchange: the swap-out head is retracted but the retraction start is unknown (S-TC-001 3.4.9)"),
            };
        }
        else
        {
            _swapOutAt[evt.K - 1] = Stream.Lines.Count;
        }

        long extra = Math.Max(0, evt.RetractOutNm - _retracted[f]);
        if (extra > 0)
        {
            ExtrusionPath? wipe = _retracted[f] == 0 && _lastPath is not null && !WipeUsed(_lastPath) ? _lastPath : null;
            if (_retracted[f] == 0)
            {
                _retractFrom[f] = Stream.Lines.Count;
            }

            if (wipe is not null)
            {
                WriterSettings ws = WipeSettings(wipe);
                double vw = ws.RoleBasedWipeSpeed ? SpeedPlanner.ExtrusionSpeed(wipe, _lastPathLayer, from, ws) : ws.WipeSpeed;
                _requests.Clear();
                TravelPlanner.Wipe(wipe, from, vw, extra, _requests, start: LoopWipeStart(wipe));
                AssertRetractionDepth(_requests, extra);
                for (int i = 0; i < _requests.Count; i++)
                {
                    if (_requests[i].Kind == MotionKind.Retract)
                    {
                        _requests[i] = _requests[i] with { Comment = ToolchangeRetractComment }; // retract_for_toolchange〔Lix GCodeWriter.cpp〕
                    }
                }

                EmitRequests(_job.Objects.Translation);
            }
            else
            {
                long units = AdvanceCarry(f, -extra);
                Emit(_m.TryE(_buf, units, SpeedPlanner.FeedMmPerMin(from.RetractSpeed), EOnlySource.ToolchangeRetract, out int rn), rn, ToolchangeRetractComment);
            }
        }

        _retracted[f] = Math.Max(_retracted[f], evt.RetractOutNm);
        _afterExit = false;
    }

    /// <summary>留段的无塔换刀第 6 步（filament_end 与降温行之后）〔Lix 3bd21e04 GCode.cpp retract(false, false, SpiralLift,
    /// true)〕：可抬升（retract_lift_enforce、抬升高度上下限）时写 <c>G1 F{空驶 Z 速度}</c> 与螺旋抬升 z_hop；整圈不在可达区内时退化为竖直抬升；不能抬升时什么都不写。</summary>
    private void TowerlessSpiralLift(OutputLayer layer, FilamentSettings from)
    {
        long z = _subZ is long sz && _m.Z == sz ? sz : Math.Max(_m.Z ?? layer.ZNm, layer.ZNm);   // 混色槽子层：同上，以当前子层 Z 为基准
        FilamentSettings lf = LiftFil(from);
        _towerlessLiftBaseZ = z;
        _towerlessOrigLifted = TravelPlanner.CanLift(z, lf) ? lf.ZHopNm : 0;   // 原版 eager_lift 之后 m_lifted = target_lift
        long hop = TowerlessLiftHopNm(z, lf, _s.PrintableHeightNm);
        if (hop == 0)
        {
            return;
        }

        TaskTranslation t = _job.Objects.Translation;
        bool spiral = _m.X is long && _m.Y is long && _m.Z is long;
        if (spiral)
        {
            _m.ForgetFeedText();
        }

        _requests.Clear();
        TowerlessLiftRequests(_requests, spiral ? t.ToInternal(new Point2(_m.X!.Value, _m.Y!.Value)) : null, z, hop, from, TowerlessLiftFeed(layer.Index, _s));
        EmitRequests(t);
    }

    /// <summary>模板展开文本第 <paramref name="line"/> 行（0 起）之后是否有 <c>G90</c> / <c>G91</c> 行。</summary>
    private static bool CoordModeAfterLine(string text, int line)
    {
        string[] lines = text.Split('\n');
        for (int i = line + 1; i < lines.Length; i++)
        {
            string l = lines[i].Trim();
            int c = l.IndexOf(';', StringComparison.Ordinal);
            if (c >= 0)
            {
                l = l[..c].TrimEnd();
            }

            if (l.Equals("G90", StringComparison.OrdinalIgnoreCase) || l.Equals("G91", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>留段换刀出口抬升量（写出器与层时间模型共用）：<paramref name="lf"/> 为按 <c>retract_lift_enforce</c> 取的抬升视图，抬升区间之外或抬到 <c>printable_height</c>
    /// 之上时为 0。</summary>
    internal static long TowerlessLiftHopNm(long z, FilamentSettings lf, long printableHeightNm) =>
        TravelPlanner.CanLift(z, lf) && z + lf.ZHopNm <= printableHeightNm ? lf.ZHopNm : 0;

    /// <summary>留段换刀出口抬升的速度：<c>travel_speed_z</c>，为 0 时取空驶速度（写出器与层时间模型共用）。</summary>
    internal static double TowerlessLiftFeed(int layerIndex, WriterSettings s) =>
        SpeedPlanner.FeedMmPerMin(s.TravelSpeedZ > 0 ? s.TravelSpeedZ : SpeedPlanner.TravelSpeed(layerIndex == 0, s));

    /// <summary>留段换刀出口抬升的运动请求：XY 已知（<paramref name="fromInternal"/> 非 null）时 <c>G1 F</c> + 螺旋，否则竖直抬升（写出器与层时间模型共用）。</summary>
    internal static void TowerlessLiftRequests(List<MotionRequest> requests, Point2? fromInternal, long z, long hop, FilamentSettings from, double feed)
    {
        if (fromInternal is Point2 p)
        {
            requests.Add(new MotionRequest(MotionKind.Feed, 0, 0, 0, false, false, 0, feed, Comment: TravelPlanner.SpiralLiftComment));
            requests.AddRange(TravelPlanner.SpiralLiftToolchange(p, z, hop, from.TravelSlopeRad, from.SpiralSegments));
        }
        else
        {
            requests.Add(new MotionRequest(MotionKind.ZMove, 0, 0, z + hop, false, true, 0, feed, Comment: TravelPlanner.LiftComment));
        }
    }

    /// <summary>S6 行 <c>SM_PRINT_PREEXTRUDE_FILAMENT INDEX={n} FORCE=1 LENGTH={L_i} ; U1-TCO S6</c>，照原版每次一行（<see
    /// cref="DockPrime.Split"/>）。行的耗材标记与所在位置的模板行相同：P8 扫描从 T 锚点起把这些行一并改记到换入耗材。</summary>
    private void WriteDockPrime(ToolchangeEvent evt)
    {
        long total = evt.DockPrimeNm ?? throw new InvalidOperationException("dock prime without its length");
        foreach (long l in DockPrime.Split(total, evt.DockPrimeLines))
        {
            _e.Line("tc.dock_prime", GcEmitter.A("n", evt.To.Value), GcEmitter.A("l", l));
        }
    }

    /// <summary>无塔换刀模板的前置条件（不满足为 E-TC-005）：每条料架起挤的 <c>INDEX</c> 等于紧邻其前的 <c>T</c> 的号，两者之间只有不移动的命令；模板写料架起挤或本次写 S6 时，第一个 <c>T</c>
    /// 之前须已把换入头设为等温目标（<c>M104</c> 或 <c>M109</c> … <c>T{换入}</c>）。模板为空时引擎依次写 T、M109、S6，满足两条。</summary>
    private void CheckTowerlessTemplate(TemplateOutcome o, ToolchangeEvent evt, int layer)
    {
        if (o.Text.Length == 0)
        {
            return;
        }

        string[] lines = o.Text[..^1].Split('\n');
        int tLine = o.FirstToolLine ?? throw new InvalidOperationException("change_filament_gcode expanded without a T line");
        long tPosition = _lastTemplateFirst + tLine + _lastToolShift;
        bool s6 = evt.DockPrimeNm is not null;
        int to = evt.To.Value;
        int target = WaitTarget(evt);

        // 换入头温度状态：第一个 T 之前须有 M104 / M109 S{等温目标} T{换入}，之后直到最后一条料架起挤，凡对换入头设温的行目标都须等于该值。
        HeatState heat = HeatState.Unset;
        for (int i = 0; i < tLine; i++)
        {
            heat = NextHeat(heat, lines[i], to, appliesWithoutT: false, target);
        }

        // 第一个 T 之前的 M109 T{换入} 被挪到了紧随其后：按挪动前的次序判（它仍在 S6 与料架起挤之前）。
        int moved = _waitMoved ? tLine + 1 : -1;
        if (moved > 0)
        {
            heat = NextHeat(heat, lines[moved], to, appliesWithoutT: false, target);
        }

        long? lastT = null;
        bool clean = true;
        bool preextrude = false;
        for (int i = tLine; i < lines.Length; i++)
        {
            if (i == moved)
            {
                continue;
            }

            Macro.CommandScan scan = Macro.CommandScan.Of(lines[i] + "\n");
            if (s6 && i > tLine && scan.MakesXyzUnknown && !scan.HasPreextrude)
            {
                // S6 行写在第一个 T 之后，其后到 Z 重申之间只能有不移动的命令（模板自带的料架起挤除外）。
                throw new WriterPreconditionException("E-TC-005.dock_prime_moves", tPosition, layer, ("layer", (layer + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)));
            }

            if (scan.ToolLines.Count > 0)
            {
                lastT = scan.ToolLines[0].Value;
                clean = true;
                if (i == tLine && s6)
                {
                    RequireHeated(heat, evt, layer, tPosition);       // S6 行紧随第一个 T
                }

                continue;
            }

            if (scan.HasPreextrude)
            {
                preextrude = true;
                long? index = PreextrudeIndex(lines[i]);
                if (lastT is null || index != lastT || index != to || !clean)
                {
                    throw new WriterPreconditionException("E-TC-005.preextrude_order", tPosition, layer, ("layer", (layer + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)), ("tool", to.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                }

                RequireHeated(heat, evt, layer, tPosition);
                continue;
            }

            heat = NextHeat(heat, lines[i], to, appliesWithoutT: lastT == to, target);
            clean &= !scan.MakesXyzUnknown;
        }

        if ((preextrude || s6) && heat == HeatState.Unset)
        {
            RequireHeated(heat, evt, layer, tPosition);
        }
    }

    /// <summary>换入头在模板中的设温状态：未在第一个 T 之前设为等温目标、已设、设后被改为别的目标。</summary>
    private enum HeatState : byte
    {
        Unset = 0,
        Confirmed = 1,
        Changed = 2,
    }

    private int WaitTarget(ToolchangeEvent evt)
    {
        foreach (TemperatureRequirement r in _job.Plan!.Temperatures)
        {
            if (r.Event == evt.K - 1 && r.Kind == TempKind.Wait)
            {
                return r.TargetC;
            }
        }

        throw new InvalidOperationException("toolchange without its wait temperature requirement");
    }

    /// <summary>一行模板文本对换入头设温状态的影响：<c>M109</c> / <c>M104</c> 带 <c>T{换入}</c>，或不带 T 而当前工具为换入头（<paramref name="appliesWithoutT"/>）时生效。第一个
    /// T 之前使状态成为已设；已设之后目标不等于等温目标的行使状态成为已改。S 读不出按已改（fail-closed）。</summary>
    private static HeatState NextHeat(HeatState state, string line, int to, bool appliesWithoutT, int target)
    {
        int semi = line.IndexOf(';', StringComparison.Ordinal);
        string[] words = (semi >= 0 ? line[..semi] : line).Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0 || !TryStandardWord(words[0], 'M', out int m) || (m != 104 && m != 109))
        {
            return state;
        }

        long? t = null;
        double? sv = null;
        bool bad = false;
        foreach (string w in words.AsSpan(1))
        {
            char c = char.ToUpperInvariant(w[0]);
            string v = w[1..];
            if (c == 'T')
            {
                if (long.TryParse(v, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out long tv)) { t = tv; } else { bad = true; }
            }
            else if (c == 'S')
            {
                if (double.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double d)) { sv = d; } else { bad = true; }
            }
        }

        bool applies = t is long tt ? tt == to : appliesWithoutT;
        if (!applies)
        {
            return state;
        }

        bool atTarget = !bad && sv is double s && s == target;
        return state switch
        {
            HeatState.Unset => atTarget ? HeatState.Confirmed : HeatState.Unset,
            HeatState.Confirmed => atTarget ? HeatState.Confirmed : HeatState.Changed,
            _ => HeatState.Changed,
        };
    }

    /// <summary>标准命令字（字母 + 十进制数字，不分大小写，数值比较）。</summary>
    private static bool TryStandardWord(string word, char letter, out int number)
    {
        number = 0;
        return word.Length > 1 && char.ToUpperInvariant(word[0]) == letter
            && int.TryParse(word.AsSpan(1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out number);
    }

    private static void RequireHeated(HeatState heat, ToolchangeEvent evt, int layer, long tPosition)
    {
        if (heat != HeatState.Confirmed)
        {
            throw new WriterPreconditionException(heat == HeatState.Unset ? "E-TC-005.not_waited" : "E-TC-005.target_changed", tPosition, layer, ("layer", (layer + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)), ("tool", evt.To.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }
    }

    /// <summary>料架起挤行的 <c>INDEX</c> 值（不分大小写的 <c>INDEX=</c> 后的十进制整数）；没有或写坏时为 null。</summary>
    private static long? PreextrudeIndex(string line)
    {
        int semi = line.IndexOf(';', StringComparison.Ordinal);
        string body = semi >= 0 ? line[..semi] : line;
        foreach (string token in body.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (token.Length > 6 && token.StartsWith("INDEX=", StringComparison.OrdinalIgnoreCase))
            {
                return long.TryParse(token.AsSpan(6), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out long v) ? v : null;
            }
        }

        return null;
    }

    /// <summary>Z 重申：G90 下只含 Z 的 <c>G1 Z{Z_T}</c>（不带 F）；之后 Z = Z_T，X、Y 仍未知。</summary>
    /// <summary>
    /// 第 16 步是否照原版写两行 <c>G1 Z{z}</c>。原版换刀之后位置不明：<c>travel_to</c> 先写 XY，<c>will_move_z</c> 为真或本层尚未挤出时再写 <c>G1 Z</c>，随后 <c>_extrude</c> 强制再写一次。
    /// <c>will_move_z</c> 看原版写出器的 Z = 换刀模板（连同其前的抬升行）中最后一个 <c>G0</c>–<c>G3</c> 行的 <c>Z</c> 字面值（<c>get_last_z_from_gcode</c> 不看 G91，U1
    /// 模板的相对 <c>G1 Z1.5</c> 读成绝对 1.5）；
    /// m_lifted &gt; 0 时目标落在 [Z − m_lifted, Z] 内不动 Z，否则与 Z 相差小于 1e-4 时不动〔Lix 3bd21e04 GCode.cpp；GCodeWriter.cpp〕。首次使用的头写回抽而 m_lifted =
    /// 0 时，原版另起一次惰性抬升，不仿，只写一行。
    /// </summary>
    private bool DuplicateEntryZ(TemplateOutcome change, long startZ, long firstUse)
    {
        long lifted = _towerlessOrigLifted;
        if (lifted == 0 && firstUse > 0)
        {
            return false;
        }

        if (_firstPathOfLayer)
        {
            return true;
        }

        double liftedMm = lifted / 1e6;
        double posZ = OriginalLastZ(change.Text)
            ?? (lifted > 0 ? (_towerlessLiftBaseZ + _s.ZOffsetNm) / 1e6 + liftedMm
                : change.Position.Length > 2 && change.Position[2].Assigned ? change.Position[2].Nm / 1e6
                : (_towerlessLiftBaseZ + _s.ZOffsetNm) / 1e6);
        double z = (startZ + _s.ZOffsetNm) / 1e6;
        bool willMove = lifted > 0 ? !(z >= posZ - liftedMm && z <= posZ) : !(Math.Abs(posZ - z) < 1e-4);
        return willMove;
    }

    /// <summary>原版 <c>GCodeProcessor::get_last_z_from_gcode</c> 的逐字翻译：以 <c>G0 </c>–<c>G3 </c> 开头的行中第一个 " Z" 之后的数（至多 8 个字符内读完且其后为词尾）；返回最后一个，没有为 null。</summary>
    internal static double? OriginalLastZ(string text)
    {
        double? z = null;
        int start = 0;
        while (start < text.Length)
        {
            int end = text.IndexOf('\n', start);
            if (end < 0)
            {
                end = text.Length; // 原版在 check_add_eol 之后解析，末行同样以换行结束
            }

            ReadOnlySpan<char> line = text.AsSpan(start, end - start).TrimStart(' ').TrimEnd(';').TrimEnd(' ');
            if (line.Length > 4 && (line.StartsWith("G0 ") || line.StartsWith("G1 ") || line.StartsWith("G2 ") || line.StartsWith("G3 ")))
            {
                int zp = line.IndexOf(" Z", StringComparison.Ordinal);
                if (zp >= 0 && zp + 2 < line.Length)
                {
                    ReadOnlySpan<char> sub = line[(zp + 2)..];
                    int n = FastFloatPrefix(sub.Length > 8 ? sub[..8] : sub);
                    char after = n < sub.Length ? sub[n] : '\0';
                    if (n > 0 && after is ' ' or '\t' or '\r' or '\n' or '\0' or ';')
                    {
                        z = double.Parse(sub[..n], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture);
                    }
                }
            }

            start = end + 1;
        }

        return z;
    }

    /// <summary>fast_float 一般格式可读的最长前缀长度（[-]数字[.数字][e[±]数字]，至少一个数字）；读不出为 0。</summary>
    private static int FastFloatPrefix(ReadOnlySpan<char> s)
    {
        int i = 0;
        if (i < s.Length && s[i] == '-')
        {
            i++;
        }

        int digits = 0;
        while (i < s.Length && char.IsAsciiDigit(s[i]))
        {
            i++;
            digits++;
        }

        if (i < s.Length && s[i] == '.')
        {
            i++;
            while (i < s.Length && char.IsAsciiDigit(s[i]))
            {
                i++;
                digits++;
            }
        }

        if (digits == 0)
        {
            return 0;
        }

        if (i < s.Length && (s[i] == 'e' || s[i] == 'E'))
        {
            int j = i + 1;
            if (j < s.Length && (s[j] == '+' || s[j] == '-'))
            {
                j++;
            }

            int k = j;
            while (k < s.Length && char.IsAsciiDigit(s[k]))
            {
                k++;
            }

            if (k > j)
            {
                i = k;
            }
        }

        return i;
    }

    private void ReassertZ(long zt)
    {
        _m.ForgetZ();
        if (!_m.TryZ(_buf, zt, null, out int n))
        {
            throw new InvalidOperationException("Z re-assertion after pre-extrusion was not written (S-TC-001 3.4.8)");
        }

        Emit(true, n);
    }
}
