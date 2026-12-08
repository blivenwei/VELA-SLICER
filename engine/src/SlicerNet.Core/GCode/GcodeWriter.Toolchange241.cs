using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Paths;
using SlicerNet.Core.Slicing;
using SlicerNet.Core.ToolChange;

namespace SlicerNet.Core.GCode;

/// <summary>
/// 官方 2.4.1 生成器的换刀段写出（只在内部开关打开时）〔2.4.1：GCode.cpp
/// <c>append_tcr2</c>、<c>detour_around_wipe_tower</c>、<c>get_wipe_avoid_pos_x</c>；WipeTower2.cpp
/// <c>tool_change_new</c>、<c>toolchange_unload_new</c>〕。
/// 次序：塔段头紧接对象片段的 stop 行，零件出口回抽在其后 → 进塔（螺旋直达卸料起点，不绕塔）→ 卸料，换刀回抽沿卸料末行擦嘴 → 开墙缺口时停靠、换料模板、沿塔外框绕回 → 回抽、Force restore layer Z、恢复回抽 → 冲刷。
/// 保留的有意差异：TPU 塔速上限、料架起挤后的 <c>G1 Z</c>、压缩塔层先到塔上方再落、S4 层顶换头（见 <see cref="WriteSwap"/>）、塔旁停靠等温。
/// </summary>
internal sealed partial class GcodeWriter
{
    /// <summary>对象片段出口的插入点（只由 241 一支设置）：stop 行之后、出口回抽之前。缺省 null，Lix 一支不变。</summary>
    private Action? _exitAfterStop;

    /// <summary>对象片段出口的插入点：出口回抽（含擦嘴）之后、<c>EXCLUDE_OBJECT_END</c> 之前（原版 travel_to 的加速度行）。</summary>
    private Action? _exitBeforeEnd;

    /// <summary>塔挤出的线宽注释改用这个值（只在 241 冲刷段写出时非 null）。</summary>
    private long? _towerShownWidth;

    /// <summary>螺旋抬升一律写成 <c>G3 … P1</c>（官方 2.4.1 <c>_spiral_travel_to_z</c> 不看圆弧拟合开关）；只在 241 进塔的那次空驶为真。</summary>
    private bool _forceArcSpiral;

    /// <summary>241 塔外框（<see cref="Tower241Bbx(TowerPlan)"/>），首次用时求。</summary>
    private (Point2 Min, Point2 Max, RectNm Box)? _tower241Bbx;

    private bool Official241Tower => _job.Plan is { Lane: null, Type1Tower: null, Towers: [{ Official241: true }, ..] };

    /// <summary>原版塔段的 <c>flush_planner_queue</c> 写 <c>G4 S0</c>〔WipeTower2.cpp〕（U1 固件 G4 只读 P，这一行是空操作）；校验器放行 <c>G4 S0</c>，照原版写。</summary>
    private const string FlushPlanner241 = "wait.g4s0";

    /// <summary>
    /// 原版写出器构造时的当前速度（mm/min）〔2.4.1 GCodeWriter.hpp；Lix GCodeWriter.hpp〕：按角色取擦嘴速度而此前没有对象挤出时用它（写出器不跟踪塔段文字）。
    /// 只在官方 2.4.1 一支用。
    /// </summary>
    internal const int WriterDefaultFeed241 = 3600;

    /// <summary>merge_tcr 插的并接空移 F〔WipeTower2.cpp〕。</summary>
    private const long MergeTravelFeed241 = 7200;

    private bool WallGap241 => _job.Plan is { Towers: [{ WallGap241: true }, ..] };

    /// <summary>空移速度（换刀段内的空移、停靠、绕回、恢复层高都按 <c>travel_speed</c>，原版写出器 travel_to_xy / travel_to_z 的 F）。</summary>
    private double TravelFeed241 => SpeedPlanner.FeedMmPerMin(_s.TravelSpeed);

    /// <summary>
    /// 换刀段（官方 2.4.1 次序，见类说明）。<paramref name="tl"/>、<paramref name="band"/> 为本次换刀的塔层与带。
    /// </summary>
    private void WriteToolchange241(ToolchangeEvent evt, OutputLayer layer, TowerLayer tl, TowerBand band)
    {
        TaskTranslation t = _job.Objects.Translation;
        FilamentSettings from = _s.Filament(evt.From);
        FilamentSettings to = _s.Filament(evt.To);
        long liftBase = _subZ ?? _passZ ?? layer.ZNm;
        long? subZ = TowerSubZ(tl, layer);
        bool atObject = _openSegment is not null;

        // 分块：卸料之前由换出耗材打的块填充，原版并在本次换刀之前（merge_tcr(填充, 换刀)〔WipeTower2.cpp〕）：先进塔打完，再写换刀段头。
        bool merged = band.PostUnloadFill.Length > 0;
        if (merged)
        {
            WritePreFill241(tl, layer, band, from, liftBase);
            atObject = false;
        }

        bool headerWritten = false;
        bool accelWritten = false;
        void Header()
        {
            WriteToolchangeHeader241(tl, band, evt, to);
            headerWritten = true;
        }

        void Accel()
        {
            WriteAccel(null, layer.Index == 0);                            // 原版 travel_to 开头的空驶加速度，在出口回抽之后、END 之前
            accelWritten = true;
        }

        if (atObject)
        {
            _exitAfterStop = Header;
            _exitBeforeEnd = Accel;
            try
            {
                ExitSegment(ExitKind.Forced, liftBase, null, null, deferLift: DeferTowerLift());
            }
            finally
            {
                _exitAfterStop = null;
                _exitBeforeEnd = null;
            }
        }

        if (!headerWritten)
        {
            Header();
            RetractInPlace(from);                                            // retract(false)：没有可擦的路径（塔段之后或换层之后），原地普通回抽
        }

        if (!accelWritten)
        {
            Accel();
        }

        Stream.MarkTowerBlockStart();                                        // 出口断言 (ii) 的尾段到此为止
        _towerExit = null;                                                   // 塔内上一段的离塔擦嘴不用（原版擦嘴路径已在上一段末用掉）

        // 进塔：Auto Lift 为螺旋（append_tcr2），直达卸料起点（不绕塔）；位置已在塔内时同样回抽 → 抬升空驶（travel_to）。
        _forceArcSpiral = true;
        try
        {
            EnterTower(band.Entry, layer, SpiralFor241(from), towerZ: tl.ZNm, liftBaseNm: liftBase, official241: true);
        }
        finally
        {
            _forceArcSpiral = false;
        }

        DeretractCurrent(from);

        // 卸料段（toolchange_unload_new）：段头按卸料线宽，首行两轴带 F 定位到卸料起点。
        long unloadWidth = band.UnloadWidthNm > 0 ? band.UnloadWidthNm : band.WipeWidthNm;
        WriteTowerHeader(tl, unloadWidth);
        _e.Line("tower.cp_unload");
        _e.Line("role.width", GcEmitter.A("w", unloadWidth));
        _lastWidth = unloadWidth;
        int unloadFeed = FirstExtrudeFeed(band.Unload);
        if (unloadFeed > 0)
        {
            Point2 be = t.ToBed(band.Entry);
            _m.RequireXy();
            Emit(_m.TryTower(_buf, be.X, be.Y, 0, unloadFeed, positioning: true, bothAxes: true, out int pn), pn);
        }

        _towerELines = 0;
        long written = WriteTowerItems(band.Unload, layer, from, band.FromWidthNm > 0 ? band.FromWidthNm : band.WipeWidthNm);
        if (band.UnloadTopStopped)
        {
            if (CheckTopStoppedWipe(written, band.UnloadReqENm, band.UnloadPlannedENm, _towerUnitNm, evt.K, _towerELines, evt.UnloadNm3, "unload", "E-SELFCHECK.unload_short") is { } unloadShort)
            {
                _issues.Add(new WriterIssue(Pipeline.Warnings.SelfCheckWarnings.SelfCheck.Code, Stream.NextPosition, _e.OutputLayer, unloadShort));
            }
        }
        else
        {
            AssertVolume(written, band.UnloadReqENm, band.UnloadPlannedENm, "unload", evt);
        }

        _e.Blank();

        // 换刀回抽（retract(true)）：沿卸料末行擦嘴；S4 塔低于层顶时拆成普通回抽、纯 Z、余量（WriteSwap 的 S4 一支，不擦嘴）。
        bool s4Rise = _job.Plan!.S4Requested && _m.Z is long zt && zt < layer.ZNm;
        if (!s4Rise)
        {
            _swapOutAt[evt.K - 1] = Stream.Lines.Count;
            ToolchangeRetract241(band, from, evt.RetractOutNm);
        }

        // 换头前停靠（开墙缺口且要换刀：塔外 3 mm、换刀起点的 Y；Contact 层为换刀起点）。
        Point2? safe = WallGap241 ? SafePark241(band) : null;
        void Park()
        {
            if (safe is Point2 sp)
            {
                _requests.Clear();
                _requests.Add(new MotionRequest(MotionKind.Travel, sp.X, sp.Y, 0, true, false, 0, TravelFeed241));
                EmitRequests(t);
            }
        }

        (Point2? mcPark, int? waitTarget) = WriteSwap(evt, layer, from, to, writerXy: null, official241: true, retractDone: !s4Rise, afterRetract: Park);

        Point2 bs = t.ToBed(band.Start);
        double travelF = TravelFeed241;
        if (_m.Z is null)
        {
            // 换料模板使 Z 未知：先到绝对安全 Z（同 Lix 一支），再绕回。
            long safeZ = Math.Max(_hMax + DeltaSafeNm, layer.ZNm + Math.Max(to.ZHopNm, 0));
            Emit(_m.TryZ(_buf, safeZ, travelF, out int sz), sz);
            _m.ForgetFeedText();
        }

        // 绕回的起点：原版取换头前的停靠点；本库换头前可能另有安全 Y 一行，所以位置已知时取写出器的实际位置。位置未知（料架起挤宏之后）时照原版从停靠点算：这时喷嘴在换刀高度（≥ H_max + 1.0 mm），到第一个绕行点的那一段高于全部已打印件与塔；不在这个高度时先补抬到底线。
        bool xyUnknown = _m.X is null || _m.Y is null;
        if (xyUnknown)
        {
            long floor = _hMax + TowerlessClearNm;
            if (_m.Z is not long zc || zc < floor)
            {
                CheckPrintableHeight(floor, layer.Index);
                Emit(_m.TryZ(_buf, floor, travelF, out int uz), uz);
            }
        }

        Point2? routeFrom = _m.X is long hx && _m.Y is long hy ? t.ToInternal(new Point2(hx, hy)) : safe;
        bool positioned = !xyUnknown;
        if (mcPark is Point2 pk)
        {
            // 塔旁停靠等温（Lix 一支同样保留）：换料之后在当前高度空移到停靠点等换入头到温，绕回从停靠点起。
            _requests.Clear();
            _requests.Add(new MotionRequest(MotionKind.Travel, pk.X, pk.Y, 0, true, false, 0, travelF));
            EmitRequests(t);
            NoteTemp(evt.To, waitTarget!.Value, confirms: true);
            _e.Line("temp.tower_wait", GcEmitter.A("t", waitTarget.Value));
            routeFrom = pk;
            positioned = true;
        }

        // 绕回（开墙缺口且要换刀）：从停靠点沿塔外框外扩 2 mm 走到换刀起点；有一点出床则不绕。
        if (WallGap241 && routeFrom is Point2 rf)
        {
            Point2[] route = Detour241(rf, band.Start);
            if (route.Length > 0)
            {
                _requests.Clear();
                foreach (Point2 p in route)
                {
                    _requests.Add(new MotionRequest(MotionKind.Travel, p.X, p.Y, 0, true, false, 0, travelF));
                }

                EmitRequests(t);
                positioned = true;
            }
        }

        if (!positioned)
        {
            // 位置未知且没有写绕回（关墙缺口，或绕回出床）：原版在未知位置落到层高再平移到换刀起点；本库先在换刀高度平移到换刀起点再落（已知差异，只更保守）。
            _requests.Clear();
            _requests.Add(new MotionRequest(MotionKind.Travel, band.Start.X, band.Start.Y, 0, true, false, 0, travelF));
            EmitRequests(t);
        }

        // Force restore layer Z：换入头未回抽时先回抽（原版 retract()），再到塔层 Z，再恢复回抽。
        long restore = evt.RestoreInNm;
        if (_retracted[_tool.Value] == 0 && to.RetractLengthNm > 0)
        {
            RetractInPlace(to);
            restore = to.RetractLengthNm + to.RetractRestartExtraNm;
        }

        Emit(_m.TryZ(_buf, subZ ?? tl.ZNm, travelF, out int zl), zl, "Force restore layer Z");
        _subZ = subZ;
        _passZ = null;
        if (restore > 0)
        {
            long units = _acc.AdvanceIndependent(_tool.Value, restore, ExtrusionAccumulator.PlainUnitNm);
            Emit(_m.TryE(_buf, units, SpeedPlanner.FeedMmPerMin(to.DeretractSpeed), EOnlySource.ToolchangeRestore, out int dn), dn, UnretractComment);
        }

        _retracted[_tool.Value] = 0;
        _e.Blank();                                                          // 占位行之后的换行〔tcr 文本 "[change_filament_gcode]\n"〕

        Point2 offFrom = _s.HeadOffset(evt.From);
        Point2 offTo = _s.HeadOffset(evt.To);
        if (offFrom != offTo)
        {
            // 两头 extruder_offset 不同：原版后处理在占位行之后补一行重定位到换刀起点（新头偏移）〔GCode.cpp post_process_wipe_tower_moves 的
            // "[change_filament_gcode]" 一支〕；同 Lix 一支的行族。它不经运动状态，所以其后两行两轴必写。
            CheckMotionEnd(bs.X, bs.Y, null, null, null, null, _s.PrintableAreaBed, _s.PrintableHeightNm);
            if (_reassertModes)
            {
                _pendingG90 = true;
                _pendingM83 = true;
                _reassertModes = false;
            }

            FlushModes();
            _e.Line("move.offset_resync", GcEmitter.A("x", bs.X - offTo.X), GcEmitter.A("y", bs.Y - offTo.Y));
            _m.RequireXy();
        }

        // toolchange_Change 之后的塔段文本：G1 F{空移}（后处理补写换刀起点两轴，块内此前已有塔行时只剩 F）、G1 X Y（不省略）、G4 S0。F 恒写（原版这一行的 F 字在塔段文本里）。
        _m.ForgetFeedText();
        if (merged)
        {
            Emit(_m.TryFeed(_buf, travelF, out int fm), fm);
        }
        else
        {
            Emit(_m.TryTower(_buf, bs.X, bs.Y, 0, (long)travelF, positioning: true, bothAxes: true, out int sn), sn);
        }

        Emit(_m.TryTower(_buf, bs.X, bs.Y, 0, null, positioning: false, bothAxes: true, out int cn), cn);
        _e.Line(FlushPlanner241);

        // 塔接口层的温度行与预挤出：沿用 Lix 一支的位置，换掉 M400 前缀之外不动。
        TowerInterfaceSettings? ti = _job.Plan.TowerInterface;
        int baseTemp = layer.Index == 0 ? to.NozzleTemperatureInitialLayer : to.NozzleTemperature;
        bool ifaceTemp = ti is not null && ti.TempC[evt.To.Value] > 0 && ti.TempC[evt.To.Value] != baseTemp;
        if (ifaceTemp && mcPark is null)
        {
            _e.Line("wait.m400");
        }

        if (ifaceTemp && ti!.Cooldown)
        {
            WriteInterfaceRestore(evt.To, baseTemp);
        }

        int pre = band.PreExtrudeCount;
        if (pre > 0)
        {
            WriteTowerItems(band.Wipe[..pre], layer, to);
        }

        _e.Line("tower.cp_wipe");
        foreach (TowerItem wi in band.Wipe[pre..])
        {
            if (wi.Kind == TowerItemKind.Extrude)
            {
                // 冲刷段的线宽注释照原版 w·φ〔WipeTower2.cpp change_analyzer_line_width(m_perimeter_width * m_extra_flow)〕，首层也是（首层流量 × 1.18 只进 E）。
                float phi = _job.Plan!.Towers[0].ExtraFlow241;
                long shown = phi == 1f ? wi.Path!.WidthNm : (long)Math.Floor((wi.Path!.WidthNm * (double)phi) + 0.5);
                _towerShownWidth = shown;
                _e.Line("role.width", GcEmitter.A("w", shown));
                _lastWidth = shown;
                break;
            }
        }

        _towerELines = 0;
        long wiped;
        try
        {
            wiped = WriteTowerItems(band.Wipe[pre..], layer, to);
        }
        finally
        {
            _towerShownWidth = null;
        }

        if (band.TopStopped)
        {
            if (CheckTopStoppedWipe(wiped, band.WipeReqENm, band.WipePlannedENm, _towerUnitNm, evt.K, _towerELines, evt.WipeNm3) is { } purgeShort)
            {
                _issues.Add(new WriterIssue(Pipeline.Warnings.SelfCheckWarnings.SelfCheck.Code, Stream.NextPosition, _e.OutputLayer, purgeShort));
            }
        }
        else
        {
            AssertVolume(wiped, band.WipeReqENm, band.WipePlannedENm, "wipe", evt);
        }

        _e.Line("role.width", GcEmitter.A("w", band.WipeWidthNm));
        _lastWidth = band.WipeWidthNm;
        if (ifaceTemp && !ti!.Cooldown)
        {
            WriteInterfaceRestore(evt.To, baseTemp);
        }

        // 段末：WIPE_TOWER_END、M220 R、G1 F{空移}、G4 S0（flush_planner_queue）、G92 E0、CP TOOLCHANGE END、两行空行。
        _e.Line("tower.end");
        _e.Line("speed.restore");
        _m.ForgetFeedText();
        Emit(_m.TryFeed(_buf, travelF, out int fe), fe);
        _e.Line(FlushPlanner241);
        _e.Line("mode.g92e0");
        _e.Line("tower.cp_end");
        _e.Line("tower.rule18");
        _e.Blank();
        _e.Blank();
        if (band.PostWipeFill.Length > 0)
        {
            // 冲刷之后的块填充（merge_tcr(换刀, 填充)）：各段是独立的塔段文本，段前按需一条 F7200 空移（第 3 期 3b）。
            WritePieces241(band.PostWipeFill, band.PostWipeMarkers, band.PostWipePieces241, tl, layer, to, band.WipeWidthNm, skipFirstTravel: false, null);
        }

        SetTowerExit(band.ExitWipe, band.PostWipeFill.Length > 0 ? band.PostWipeFill : band.Wipe);
        LeaveTowerBlock(tl);
    }

    /// <summary>换刀段头〔tool_change_new〕：写出器段头（线宽 w）→ <c>; CP TOOLCHANGE START</c> … <c>;
    /// WIPE_TOWER_START</c>。材料行两侧都是换入耗材（原版写段头前已把当前耗材设为换入耗材）。</summary>
    private void WriteToolchangeHeader241(TowerLayer tl, TowerBand band, ToolchangeEvent evt, FilamentSettings to)
    {
        _e.Line("layer.height", GcEmitter.A("h", tl.ThicknessNm));
        _e.Line("role.type", GcEmitter.A("role", "Prime tower"));
        _e.Line("role.width", GcEmitter.A("w", band.WipeWidthNm));
        _lastRole = ExtrusionRole.PrimeTower;
        _lastWidth = band.WipeWidthNm;
        _lastHeight = tl.ThicknessNm;
        _e.Line("tower.rule20");
        _e.Line("tower.cp_start");
        _e.Line("tower.toolchange_no", GcEmitter.A("k", evt.K));
        string type = AsciiFilamentType(evt.To, to.FilamentType);
        _e.Line("tower.material", GcEmitter.A("a", type), GcEmitter.A("b", type));
        _e.Line("tower.rule20");
        _e.Line("speed.backup");
        _e.Line("speed.force100");
        _e.Line("tower.start");
    }

    /// <summary>卸料之前的块填充（换出耗材）：原版作为合并段的前一部分先写（is_finish_first），进塔照 <c>retract()</c> 的普通抬升，不绕塔；塔段头 → 填充 → <c>; WIPE_TOWER_END</c>。</summary>
    private void WritePreFill241(TowerLayer tl, OutputLayer layer, TowerBand band, FilamentSettings from, long liftBase)
    {
        CheckOutsideObject(_openSegment is not null, _segmentStopWritten, "tower segment");
        bool afterObject = _openSegment is not null;
        bool accelWritten = false;
        if (afterObject)
        {
            // 紧接对象片段：加速度行在零件出口回抽之后、EXCLUDE_OBJECT_END 之前（同换刀段与收尾段，第 3 期 3b）。
            _exitBeforeEnd = () =>
            {
                WriteAccel(null, layer.Index == 0);
                accelWritten = true;
            };
        }

        try
        {
            if (!afterObject)
            {
                WriteAccel(null, layer.Index == 0);
                accelWritten = true;
            }

            ExitSegment(ExitKind.Forced, liftBase, null, null, deferLift: DeferTowerLift());
        }
        finally
        {
            _exitBeforeEnd = null;
        }

        if (!accelWritten)
        {
            WriteAccel(null, layer.Index == 0);
        }

        Stream.MarkTowerBlockStart();
        Point2 first = FirstPoint(band.PostUnloadFill) ?? band.Entry;
        // 紧接对象片段：retract() 的普通抬升；换层之后：换层回抽强制的螺旋（同收尾段，第 3 期 3b）。
        _forceArcSpiral = !afterObject;
        bool entered;
        try
        {
            entered = EnterTower(first, layer, afterObject ? NormalFor241(from) : SpiralFor241(from), towerZ: tl.ZNm, liftBaseNm: liftBase, official241: true);
        }
        finally
        {
            _forceArcSpiral = false;
        }

        if (entered)
        {
            DeretractCurrent(from);
        }

        // 填充段从它的起点写起（原版 set_initial_position，段文本里没有到起点的空移）：规划给的并接空移（到起点）不写；
        // 其后各段（merge_tcr 接成）是独立的塔段文本，段前按需一条 F7200 空移。
        WritePieces241(band.PostUnloadFill, band.PostUnloadMarkers, band.PostUnloadPieces241, tl, layer, from, band.WipeWidthNm, skipFirstTravel: true, () =>
        {
            _m.RequireXy();                                                  // 段文本的第一条 G1 两轴都写（后处理的上一位置初值无效）
            _m.NoteTowerPoint(_job.Objects.Translation.ToBed(first), null);
        });
        LeaveTowerBlock(tl);
    }

    /// <summary>几段经 <c>merge_tcr</c> 接成的塔文本（官方 2.4.1）：每段写 [F7200 空移] → 段头 → <c>; WIPE_TOWER_START</c> → 本段 → <c>;
    /// WIPE_TOWER_END</c>。<paramref name="pieces"/> 为 null 时按一段写。<paramref name="skipFirstTravel"/>：第一段的并接空移不写（调用方已进塔到它的起点）。<paramref
    /// name="afterFirstStart"/> 在第一段的 START 之后调用。</summary>
    private void WritePieces241(ReadOnlySpan<TowerItem> items, int[] marks, TowerPiece241[]? pieces, TowerLayer tl, OutputLayer layer, FilamentSettings fil, long width,
        bool skipFirstTravel, Action? afterFirstStart)
    {
        pieces ??= [new TowerPiece241(0, false)];
        for (int i = 0; i < pieces.Length; i++)
        {
            int a = pieces[i].Start;
            int b = i + 1 < pieces.Length ? pieces[i + 1].Start : items.Length;
            if (pieces[i].Travel)
            {
                if (!(i == 0 && skipFirstTravel))
                {
                    WriteTowerItems(items[a..(a + 1)], layer, fil);         // merge_tcr 的 G1 X Y F7200（段头之前）
                }

                a++;
            }

            WriteTowerHeader(tl, width);
            _e.Line("tower.start");
            if (i == 0)
            {
                afterFirstStart?.Invoke();
            }

            var local = new List<int>();
            for (int m = 0; m + 1 < marks.Length; m += 2)
            {
                if (marks[m] >= a && marks[m + 1] <= b)
                {
                    local.Add(marks[m] - a);
                    local.Add(marks[m + 1] - a);
                }
                else if (marks[m] < b && marks[m + 1] > a)
                {
                    throw new InvalidOperationException("tower empty-grid region crosses a merged tower piece (D-TCO-033 stage 3b)");
                }
            }

            WriteMarkedTowerItems(items[a..b], [.. local], layer, fil, tl.Q);
            _e.Line("tower.end");
        }
    }

    /// <summary>换刀回抽沿卸料末行擦嘴〔append_tcr2：擦嘴路径 = 卸料段的 wipe_path，retract(true)〕；路径越出塔占地或没有卸料行时原地回抽（总量不变）。</summary>
    private void ToolchangeRetract241(TowerBand band, FilamentSettings from, long retractNm)
    {
        if (retractNm <= 0 || _retracted[_tool.Value] > 0)
        {
            return;
        }

        if (band.UnloadWipe is { Length: >= 2 } path)
        {
            double vw = TowerExitSpeed(_s, _wipeSpeedSource, WriterDefaultFeed241);   // 此前没有对象挤出时取写出器缺省 F3600
            _requests.Clear();
            // 路径给的是擦嘴走向（卸料末点在前），同离塔擦嘴的约定；回抽总量为换刀回抽量（擦嘴中按擦嘴时间分配，同对象擦嘴）。
            if (TowerExitWipe.TryRequests(path, from, vw, _job.Plan?.TowerFootprintEdge, _requests, retractNm))
            {
                AssertRetractionDepth(_requests, retractNm);
                _retractFrom[_tool.Value] = Stream.Lines.Count;
                EmitRequests(_job.Objects.Translation);
                _retracted[_tool.Value] = retractNm;
                return;
            }

            _requests.Clear();
        }

        _retractFrom[_tool.Value] = Stream.Lines.Count;
        long units = _acc.AdvanceIndependent(_tool.Value, -retractNm, ExtrusionAccumulator.PlainUnitNm);
        Emit(_m.TryE(_buf, units, SpeedPlanner.FeedMmPerMin(from.RetractSpeed), EOnlySource.ToolchangeRetract, out int rn), rn, ToolchangeRetractComment);
        _retracted[_tool.Value] = retractNm;
    }

    /// <summary>进塔抬升的耗材视图：z_hop_types 为 Auto 时按螺旋（append_tcr2），其余照配置。</summary>
    internal static FilamentSettings SpiralFor241(FilamentSettings f) => f.ZHopType == ZHopType.Auto ? f with { ZHopType = ZHopType.Spiral } : f;

    /// <summary>合并段先行时的进塔：<c>retract()</c> 的缺省普通抬升（GCode.hpp）。</summary>
    internal static FilamentSettings NormalFor241(FilamentSettings f) => f.ZHopType == ZHopType.Normal ? f : f with { ZHopType = ZHopType.Normal };

    private static int FirstExtrudeFeed(ReadOnlySpan<TowerItem> items)
    {
        foreach (TowerItem i in items)
        {
            if (i.Kind == TowerItemKind.Extrude)
            {
                return i.FeedMmPerMin;
            }
        }

        return 0;
    }

    /// <summary>原版 <c>m_wipe_tower_bbx</c>（<c>get_bbx</c>：首层墙与 brim 中心线的包围盒，塔局部坐标）的两角与四角包围盒的盘面位置（内部坐标）。</summary>
    internal static (Point2 Min, Point2 Max, RectNm Box) Tower241Bbx(TowerPlan tower)
    {
        ArgumentNullException.ThrowIfNull(tower);
        TowerRotation rot = tower.Rotation;
        var inv = new TowerRotation(rot.Pivot, -rot.Degrees);
        long x0 = long.MaxValue, y0 = long.MaxValue, x1 = long.MinValue, y1 = long.MinValue;
        void Add(ReadOnlySpan<TowerItem> items)
        {
            foreach (TowerItem i in items)
            {
                if (i.Kind != TowerItemKind.Extrude)
                {
                    continue;
                }

                foreach (Point2 p in i.Path!.Points)
                {
                    Point2 q = inv.Apply(p);
                    x0 = Math.Min(x0, q.X);
                    y0 = Math.Min(y0, q.Y);
                    x1 = Math.Max(x1, q.X);
                    y1 = Math.Max(y1, q.Y);
                }
            }
        }

        if (tower.Layers.Length > 0)
        {
            Add(tower.Layers[0].Walls);
            Add(tower.Layers[0].Brim);
        }

        if (x0 > x1)
        {
            (x0, y0, x1, y1) = (tower.Outer.MinX, tower.Outer.MinY, tower.Outer.MaxX, tower.Outer.MaxY);
        }

        return (rot.Apply(new Point2(x0, y0)), rot.Apply(new Point2(x1, y1)), rot.Bounds(new RectNm(x0, y0, x1, y1)));
    }

    private (Point2 Min, Point2 Max, RectNm Box) Tower241Bbx() => _tower241Bbx ??= Tower241Bbx(_job.Plan!.Towers[0]);

    private Point2 SafePark241(TowerBand band) => SafePark241(band, Tower241Bbx(), _job.Objects.Translation, _s.PrintableAreaBed);

    /// <summary>
    /// 换头前的停靠点〔append_tcr2〕：X = <c>get_wipe_avoid_pos_x</c>（塔外框右侧外 3 mm，夹在床内；右侧不行取左侧外 3 mm；都不行取床宽中点），Y = 换刀起点的 Y；
    /// Contact 层为换刀起点。内部坐标。写出器与层时间模型共用。
    /// </summary>
    internal static Point2 SafePark241(TowerBand band, (Point2 Min, Point2 Max, RectNm Box) bbx, TaskTranslation t, BoundingBox2 bed)
    {
        ArgumentNullException.ThrowIfNull(band);
        if (band.ToolContact)
        {
            return band.Start;
        }

        float wtMinX = (float)(t.ToBed(bbx.Min).X / 1e6), wtMaxX = (float)(t.ToBed(bbx.Max).X / 1e6);
        float x = AvoidPosX241(wtMinX, wtMaxX, 3.0f, (float)(bed.Min.X / 1e6), (float)(bed.Max.X / 1e6));
        Point2 sb = t.ToBed(band.Start);
        return t.ToInternal(new Point2((long)Math.Floor(((double)x * 1e6) + 0.5), sb.Y));
    }

    /// <summary><c>get_wipe_avoid_pos_x</c>〔GCode.cpp〕（float 照译）。</summary>
    internal static float AvoidPosX241(float towerMinX, float towerMaxX, float offset, float bedMinX, float bedMaxX)
    {
        float right = MathF.Min(towerMaxX + offset, bedMaxX);
        float left = MathF.Max(towerMinX - offset, bedMinX);
        if (right > towerMaxX)
        {
            return right;
        }

        if (left < towerMinX)
        {
            return left;
        }

        return 0.5f * (bedMinX + bedMaxX);
    }

    private Point2[] Detour241(Point2 from, Point2 target) => Detour241(from, target, Tower241Bbx().Box, _job.Objects.Translation, _s.PrintableAreaBed);

    /// <summary>
    /// 绕回的点列（含终点）〔append_tcr2〕；有一点出床时为空（原版不写绕回，恢复层高之后塔段的 <c>G1 X Y</c> 直去换刀起点）。内部坐标。写出器与层时间模型共用。
    /// </summary>
    internal static Point2[] Detour241(Point2 from, Point2 target, RectNm box, TaskTranslation t, BoundingBox2 bed)
    {
        Point2 b0 = t.ToBed(new Point2(box.MinX, box.MinY)), b1 = t.ToBed(new Point2(box.MaxX, box.MaxY));
        var bedBox = new RectNm(Math.Min(b0.X, b1.X), Math.Min(b0.Y, b1.Y), Math.Max(b0.X, b1.X), Math.Max(b0.Y, b1.Y));
        List<Point2> bedPts = DetourAroundTower241(t.ToBed(from), t.ToBed(target), bedBox);
        foreach (Point2 p in bedPts)
        {
            if (p.X < bed.Min.X || p.X > bed.Max.X || p.Y < bed.Min.Y || p.Y > bed.Max.Y)
            {
                return [];
            }
        }

        var r = new Point2[bedPts.Count];
        for (int i = 0; i < r.Length; i++)
        {
            r[i] = t.ToInternal(bedPts[i]);
        }

        return r;
    }

    /// <summary><c>detour_around_wipe_tower</c>〔GCode.cpp〕照译（nm 整数点，double 求交）：避让框 = 塔外框外扩 2 mm；从终点沿 ±X 射线求与框边的第一个交点 p1，起点到 p1
    /// 的线段与其余框边的第一个交点 p2；没有 p2 时为 [p1, 终点]，否则沿框从 p2 走到 p1 取两向较短者（原版走法照抄），再加终点。</summary>
    internal static List<Point2> DetourAroundTower241(Point2 start, Point2 target, RectNm towerBox)
    {
        const long Margin = 2_000_000;
        var a = new RectNm(towerBox.MinX - Margin, towerBox.MinY - Margin, towerBox.MaxX + Margin, towerBox.MaxY + Margin);
        var result = new List<Point2>();
        if (start == target)
        {
            result.Add(target);
            return result;
        }

        Point2[] pts = [new(a.MinX, a.MinY), new(a.MaxX, a.MinY), new(a.MaxX, a.MaxY), new(a.MinX, a.MaxY)];   // BoundingBox::polygon() 的角序
        double cx = ((a.MinX + a.MaxX) / 2) / 1e6;                                                               // BoundingBox::center()（整数）
        (double X, double Y) T = (target.X / 1e6, target.Y / 1e6), S = (start.X / 1e6, start.Y / 1e6);
        (double X, double Y) v = T.X < cx ? (-1.0, 0.0) : (1.0, 0.0);
        static (double X, double Y) U(Point2 p) => (p.X / 1e6, p.Y / 1e6);
        static double Cross((double X, double Y) p, (double X, double Y) q) => (p.X * q.Y) - (p.Y * q.X);

        int idx1 = -1;
        (double X, double Y) pt1 = default;
        for (int i = 0; i < pts.Length; i++)
        {
            (double X, double Y) pa = U(pts[i]), pb = U(pts[(i + 1) % pts.Length]);
            (double X, double Y) sd = (pb.X - pa.X, pb.Y - pa.Y);
            double denom = Cross(v, sd);
            if (Math.Abs(denom) < 1e-9)
            {
                continue;
            }

            (double X, double Y) delta = (T.X - pa.X, T.Y - pa.Y);
            double tt = Cross(sd, delta) / denom;
            double uu = Cross(v, delta) / denom;
            if (tt >= 0.0 && uu >= 0.0 && uu <= 1.0)
            {
                idx1 = i;
                pt1 = (T.X + (tt * v.X), T.Y + (tt * v.Y));
                break;
            }
        }

        if (idx1 < 0)
        {
            result.Add(target);
            return result;
        }

        int idx2 = -1;
        (double X, double Y) pt2 = default;
        for (int i = 0; i < pts.Length; i++)
        {
            if (i == idx1)
            {
                continue;
            }

            if (SegmentIntersection(S, pt1, U(pts[i]), U(pts[(i + 1) % pts.Length]), out (double X, double Y) ip))
            {
                idx2 = i;
                pt2 = ip;
                break;
            }
        }

        static Point2 Scaled((double X, double Y) p) => new((long)(p.X / 0.000001), (long)(p.Y / 0.000001));   // scaled(Vec2d)：除以 SCALING_FACTOR 后截断
        if (idx2 < 0)
        {
            result.Add(Scaled(pt1));
        }
        else
        {
            List<Point2> Walk(bool fwd)
            {
                var p = new List<Point2> { Scaled(pt2) };
                int i = idx2;
                int n = pts.Length;
                while (i != idx1)
                {
                    i = fwd ? (i + 1) % n : (i - 1 + n) % n;
                    p.Add(pts[i]);
                }

                p.Add(Scaled(pt1));
                return p;
            }

            static double Len(List<Point2> p)
            {
                double l = 0;
                for (int i = 1; i < p.Count; i++)
                {
                    double dx = (p[i].X - p[i - 1].X) / 1e6, dy = (p[i].Y - p[i - 1].Y) / 1e6;
                    l += Math.Sqrt((dx * dx) + (dy * dy));
                }

                return l;
            }

            List<Point2> pf = Walk(true), pr = Walk(false);
            result.AddRange(Len(pf) <= Len(pr) ? pf : pr);
        }

        result.Add(target);
        return result;
    }

    /// <summary><c>line_alg::intersection(Linef, Linef, Vec2d*)</c>：两线段求交（端点含），平行时无交点。</summary>
    private static bool SegmentIntersection((double X, double Y) p0, (double X, double Y) p1, (double X, double Y) q0, (double X, double Y) q1, out (double X, double Y) ip)
    {
        ip = default;
        (double X, double Y) r = (p1.X - p0.X, p1.Y - p0.Y), s = (q1.X - q0.X, q1.Y - q0.Y);
        double denom = (r.X * s.Y) - (r.Y * s.X);
        if (Math.Abs(denom) < 1e-4)   // EPSILON〔Line.hpp〕
        {
            return false;
        }

        (double X, double Y) w = (q0.X - p0.X, q0.Y - p0.Y);
        double tp = ((w.X * s.Y) - (w.Y * s.X)) / denom;
        double tq = ((w.X * r.Y) - (w.Y * r.X)) / denom;
        if (tp < 0 || tp > 1 || tq < 0 || tq > 1)
        {
            return false;
        }

        ip = (p0.X + (tp * r.X), p0.Y + (tp * r.Y));
        return true;
    }
}
