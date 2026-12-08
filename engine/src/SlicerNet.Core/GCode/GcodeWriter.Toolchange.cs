using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.Arcs;
using SlicerNet.Core.Model;
using SlicerNet.Core.Paths;
using SlicerNet.Core.Slicing;
using SlicerNet.Core.ToolChange;

namespace SlicerNet.Core.GCode;

/// <summary>
/// 换刀片段、擦料塔段与温度解析。安全断言（违反为内部错误或前置条件失败，不输出 G-code）：片段开始前对象片段已结束；进塔、离塔、末层空 CP 块的抬升空移 Z ≥ 层顶 + z_hop；
/// <c>T</c> 执行时 Z ≥ H_max + Δ_safe（求值前静态预测补抬、求值后复核，不满足或不可确定为 E-TC-005）；Z_T 或安全 Z 超出 <c>printable_height</c> 为 E-TC-004；每带写出的卸料与冲刷体积不少于计划量。
/// </summary>
internal sealed partial class GcodeWriter
{
    private readonly long _towerUnitNm;
    private readonly Dictionary<int, int> _coolLines = [];     // 事件下标 → 降温占位行下标
    private readonly Dictionary<int, int> _anchors = [];       // 事件下标 → 该事件 T 行下标
    private readonly List<TempEvent> _tempEvents = [];
    // 换刀后的等温只在预热窗口不成立时保留。
    private readonly Dictionary<int, int> _waitLines = [];     // 换刀事件 → 第 12 步等温行
    private readonly Dictionary<int, bool> _waitSkip = [];     // 换刀事件 → 预热解析的结论（true：窗口成立，不等）
    private readonly List<int> _heatStarts = [];               // 降过温、窗口成立的预热的宿主行（排队判定用）
    private readonly HashSet<int> _removedCool = [];           // 温度解析中改写为 ; removed M104 的降温占位行

    private int _startTemplateFirst;
    private int _startTemplateEnd;
    private int? _startFirstExtrusion;
    private int _beforeInitialToolchange;
    private int _lastTemplateFirst;

    /// <summary>最近一次模板求值在第一个 <c>T</c> 行之前插入的引擎行数（换刀前的风扇行）；T 行在流中的位置 = 模板首行 + 文本行号 + 此数。</summary>
    private int _lastToolShift;
    private bool _firstPathOfLayer;
    private bool _inTower;
    private readonly Dictionary<int, int> _swapOutAt = [];
    private int? _initialToolchangeAt;
    private int? _initialAnchor;                                      // 初始换刀的 T 行（窗口内允许的锚点 T）          // 事件下标 → 第 3 步之前的行号（3.4.9 P8 兜底）
    private bool _finalWipeMarker;

    private void WriteInitialToolchange(InitialToolchange init, OutputLayer first)
    {
        WriteInitialChange(init);
        if (_job.Plan!.Towers.Length > 0 || _job.Plan.Type1Tower is not null)
        {
            _m.ForgetFeedText();
            Emit(_m.TryZ(_buf, first.ZNm, SpeedPlanner.FeedMmPerMin(_s.TravelSpeed), out int zn), zn, "Move to the first layer height");
        }

        WriteFan(0, 0, force: true);
    }

    /// <summary>初始换刀本身：安全 Z / Y、换刀模板（layer_num = −1）、T、风扇恢复、filament_start、恢复温度与压力提前。预挤首块同用。</summary>
    private void WriteInitialChange(InitialToolchange init)
    {
        if (init.Filament != _tool)
        {
            throw new InvalidOperationException("initial filament differs from the job's initial filament");
        }

        _initialToolchangeAt = Stream.Lines.Count;
        long? predicted = WriteSafeZAndY(layerForIssue: -1, withTemplate: !_s.ManualFilamentChange, ChangeMaxLayerZ(-1, 0));   // 手动换料不求值模板，不按模板预测 Z
        // toolchange_count 照原版计入初始换料：初始 1，第 k 次换刀 k + 1〔RC1 GCode.cpp 先自增再求值；塔路径为 计数 + 1〕。
        // 手动换料：初始换刀（第 1 次）不求值换刀模板〔Lix 3bd21e04 GCode.cpp〕。
        TemplateOutcome o = _s.ManualFilamentChange
            ? MacroTemplateRunner.Empty(_retracted.Length)
            : EvaluateChange(init.Filament, init.Filament, layerNum: -1, layerZ: 0, count: 1, outputLayerForIssue: -1, predicted, allowMissingTool: true);   // 没有 T 时下面补写
        TakeOver(o);
        if (o.FirstToolLine is int itl && o.Text.Length > 0)
        {
            _initialAnchor = _lastTemplateFirst + itl + _lastToolShift;
        }

        if (o.Text.Length == 0 || !System.Linq.Enumerable.Contains(o.ToolNumbers, init.Filament.Value))
        {
            WriteToolSelect(init.Filament);
            _initialAnchor = Stream.Lines.Count - 1;
        }

        AfterToolChange();
        SyncSnapshot();

        // W-TC-007 跟踪：初始耗材在初始换刀处视为已按打印温度确认（开打模板负责加热初始头）。
        NoteTemp(init.Filament, init.PrintTempC, confirms: true, sub: -1);
        _e.Line("fan.force_resume");
        ReassertZAfterPreextrude(o);
        if (_s.SingleExtruderMultiMaterial && !_s.EnablePrimeTower)
        {
            // SEMM 且不开塔：原版 set_extruder 在 filament_start_gcode 之前设换入耗材的温度，不带 T、不等温〔Lix 3bd21e04 GCode.cpp〕；
            // SEMM 时防漏关闭，不写恢复行（init.WriteRestore 为假）。SEMM 只在用 1 种耗材时放行，只有初始换刀经过这里。
            CheckNozzleTemp(init.Filament, init.PrintTempC);
            NoteTemp(init.Filament, init.PrintTempC, confirms: false);
            _e.Line("temp.semm_tool", GcEmitter.A("t", init.PrintTempC));
        }

        TakeOver(Evaluate(WriterInsertionPoint.FilamentStart, layerNum: 0, layerZ: 0, filamentId: _tool));
        if (init.WriteRestore)
        {
            CheckNozzleTemp(init.Filament, init.PrintTempC);
            NoteTemp(init.Filament, init.PrintTempC, confirms: _s.ToolChangeTemperatureWait);
            _e.Line(RestoreFamily, GcEmitter.A("t", init.PrintTempC), GcEmitter.A("n", init.Filament.Value));
        }

        WriteFilamentPressureAdvance(init.Filament);
    }

    /// <summary>预挤〔Lix 3bd21e04：GCode.cpp；WipeTower2.cpp；append_tcr2，priming
    /// 为真〕：先到首层层顶，再逐块写塔段（首块含初始换刀，其余块写换刀），末块之后写预挤结束标记。首块定位直接到首框起点，不到 (0, 0)（优于原版）。</summary>
    private void WritePriming(PrimingPlan pp, InitialToolchange init, OutputLayer first)
    {
        TaskTranslation t = _job.Objects.Translation;
        long travelF = (long)SpeedPlanner.FeedMmPerMin(_s.TravelSpeed);
        _m.ForgetFeedText();
        Emit(_m.TryZ(_buf, first.ZNm, travelF, out int zn), zn, "Move to the first layer height");
        for (int bi = 0; bi < pp.Blocks.Length; bi++)
        {
            PrimeBlock b = pp.Blocks[bi];
            _e.Line("layer.height", GcEmitter.A("h", pp.HeightNm));
            _e.Line("role.type", GcEmitter.A("role", "Prime tower"));
            _e.Line("role.width", GcEmitter.A("w", b.WipeWidthNm));
            _lastRole = ExtrusionRole.PrimeTower;
            _lastWidth = b.WipeWidthNm;
            _lastHeight = pp.HeightNm;
            _inTower = true;
            Point2 bs = t.ToBed(b.Start);
            NoteNextWipe(bs);
            ToolchangeEvent? evt = null;
            if (bi == 0)
            {
                _e.Line("tower.rule20");
                _e.Line("tower.prime_start");
                _e.Line("tower.rule20");
                _e.Line("speed.backup");
                _e.Line("speed.force100");
                Emit(_m.TryTower(_buf, bs.X, bs.Y, 0, PrimeTravelFeed, positioning: true, bothAxes: true, out int sn), sn);
                WriteInitialChange(init);
            }
            else
            {
                evt = _job.Plan!.Events[b.Event];
                if (evt.Dest != PurgeDest.Prime || evt.To != b.Filament)
                {
                    throw new InvalidOperationException("priming block does not match its toolchange event");
                }

                CheckOutsideObject(_openSegment is not null, _segmentStopWritten, "priming toolchange");
                WriteSwap(evt, first, _s.Filament(evt.From), _s.Filament(evt.To), priming: true);
            }

            FilamentSettings fil = _s.Filament(b.Filament);
            if (_m.Z is null)
            {
                long safeZ = Math.Max(_hMax + DeltaSafeNm, first.ZNm + Math.Max(fil.ZHopNm, 0));
                Emit(_m.TryZ(_buf, safeZ, travelF, out int sz), sz);
                _m.ForgetFeedText();
            }

            // 换料之后的两行定位（原版 toolchange_Change 的 feedrate 行经后处理补上块起点、随后的 never-skip 定位〔Lix WipeTower2.cpp；GCode.cpp〕）。
            Emit(_m.TryTower(_buf, bs.X, bs.Y, 0, travelF, positioning: true, bothAxes: true, out int pn), pn);
            Emit(_m.TryTower(_buf, bs.X, bs.Y, 0, null, positioning: false, bothAxes: true, out int cn), cn);
            Emit(_m.TryZ(_buf, pp.ZNm, null, out int zl), zl, "Force restore layer Z");
            if (evt is not null && evt.RestoreInNm > 0)
            {
                long units = _acc.AdvanceIndependent(_tool.Value, evt.RestoreInNm, ExtrusionAccumulator.PlainUnitNm);
                Emit(_m.TryE(_buf, units, SpeedPlanner.FeedMmPerMin(fil.DeretractSpeed), EOnlySource.ToolchangeRestore, out int dn), dn, UnretractComment);
            }

            _retracted[_tool.Value] = 0;
            _e.Line("wait.m400");

            // 冲刷（toolchange_Wipe）：标记后一律写线宽，末尾写回本头线宽〔Lix WipeTower2.cpp〕。
            _e.Line("tower.cp_wipe");
            TowerItem? firstWipe = Array.Find(b.Wipe, i => i.Kind == TowerItemKind.Extrude);
            long shown = firstWipe is null || firstWipe.FlowScale == 1.0 ? b.WipeWidthNm : (long)Math.Floor((b.WipeWidthNm * firstWipe.FlowScale) + 0.5);
            _e.Line("role.width", GcEmitter.A("w", shown));
            _lastWidth = shown;
            _towerELines = 0;
            long wiped = WriteTowerItems(b.Wipe, first, fil);
            CheckVolume(wiped, b.WipeReqENm, b.WipePlannedENm, _towerUnitNm, "priming wipe", bi, _towerELines);
            _e.Line("role.width", GcEmitter.A("w", b.WipeWidthNm));
            _lastWidth = b.WipeWidthNm;

            if (b.Next is Point2 next)
            {
                // 卸料（toolchange_Unload）：标记与卸料线宽，卸料线之后写回本头线宽，M400，再空移到下一框起点〔Lix WipeTower2.cpp〕。
                _e.Line("tower.cp_unload");
                _e.Line("role.width", GcEmitter.A("w", b.UnloadWidthNm));
                _lastWidth = b.UnloadWidthNm;
                _towerELines = 0;
                bool rams = Array.Exists(b.Unload, i => i.Kind == TowerItemKind.Extrude);
                long unloaded = WriteTowerItems(b.Unload, first, fil, b.WipeWidthNm, rams ? RammingPressureAdvance(fil) : null);
                CheckVolume(unloaded, b.UnloadReqENm, b.UnloadPlannedENm, _towerUnitNm, "priming unload", bi, _towerELines);

                _e.Line("wait.m400");
                Point2 nb = t.ToBed(next);
                Emit(_m.TryTower(_buf, nb.X, nb.Y, 0, PrimeTravelFeed, positioning: false, bothAxes: true, out int nn), nn);
                _e.Blank();
            }
        }

        _e.Line("speed.restore");
        _m.ForgetFeedText();
        Emit(_m.TryFeed(_buf, SpeedPlanner.FeedMmPerMin(_s.TravelSpeed), out int fe), fe);
        _e.Line("wait.m400");
        _e.Line("mode.g92e0");
        _e.Line("tower.prime_end");
        _e.Line("tower.rule18");
        _e.Blank();
        _e.Blank();
        _e.Blank();
        if (_towerSkippedNm != 0)
        {
            _acc.Add(_tool.Value, _towerSkippedNm);
            _towerSkippedNm = 0;
        }

        _lastPath = null;
        _inTower = false;   // 预挤框不是塔：第 1 层进塔照常空移、恢复回抽（同高度时不得当作"已在塔内"）
        WriteFan(0, 0, force: true);
    }

    /// <summary>预挤框间空移 F7200〔Lix 3bd21e04：WipeTower2.cpp〕。</summary>
    private const long PrimeTravelFeed = 7200;

    /// <summary>换刀前的风扇行：原版冷却缓冲遇到换刀的 <c>T</c> 行时，先按换入耗材本层的风扇目标写部件风扇、再写辅助风扇，都在 <c>T</c> 行之前〔Lix 3bd21e04 GCode/CoolingBuffer.cpp〕。返回写出的行数。</summary>
    private int WriteFanBeforeTool(FilamentId from, FilamentId to, int layer)
    {
        int before = Stream.Lines.Count;
        (int oldPart, int oldAux) = FanTargets(from, layer);
        (int part, int aux) = FanTargets(to, layer);
        if (MinPwm(part) != MinPwm(oldPart) || MinPwm(part) != _partFan)
        {
            _partFan = MinPwm(part);
            _e.CommentedLine("fan.part", PartFanComment(_partFan), GcEmitter.A("s", _partFan));
        }

        if (aux != oldAux && _s.AuxiliaryFan)
        {
            _auxFan = aux;
            _e.CommentedLine("fan.aux", AuxFanComment(aux), GcEmitter.A("s", aux));
        }

        return Stream.Lines.Count - before;
    }

    private void WriteToolchange(ToolchangeEvent evt, OutputLayer layer, Point2? nextStart, long? nextZ = null, PathSegment? nextSegment = null)
    {
        if (evt.From != _tool)
        {
            throw new InvalidOperationException("toolchange event does not start from the current tool");
        }

        CheckOutsideObject(_openSegment is not null, _segmentStopWritten, "toolchange");
        if (evt.Dest != PurgeDest.Tower)
        {
            if (!TowerlessGate.Open && !evt.OffGridSupportSwitch)
            {
                // 闸门关闭时无塔多耗材在 Write 开头已判不支持；到这里只能是引擎缺陷。也是无塔换刀出口的守卫：有对象片段时不写出口、直接内部错误。
                throw new InvalidOperationException("tower-less toolchange reached the writer (rejected as unsupported before writing)");
            }

            WriteTowerlessToolchange(evt, layer, nextStart ?? throw new InvalidOperationException("tower-less toolchange without a following block to position at (S-TC-001 3.4.4 item 6)"), nextZ: nextZ, nextSegment: nextSegment);
            return;
        }

        if (_job.Plan!.Lane is { } lane)
        {
            WriteLaneToolchange(evt, layer, lane, nextStart, nextZ);   // 分道塔
            return;
        }

        if (Official241Tower)
        {
            // 官方 2.4.1 生成器的换刀段写出次序（内部开关一支）。
            TowerLayer tl241 = _job.Plan.TowerLayerFor(layer.Index) ?? throw new InvalidOperationException("tower toolchange without its tower layer");
            if (evt.Band is not int b241 || b241 < 0 || b241 >= tl241.Bands.Length)
            {
                throw new InvalidOperationException("tower toolchange without its band");
            }

            WriteToolchange241(evt, layer, tl241, tl241.Bands[b241]);
            return;
        }

        // 有塔换刀之前的对象片段出口：一律回抽，擦嘴只走 XY → END → 原地回抽 → 纯 Z。
        // 进塔空驶的加速度在出口回抽之前。
        TowerLayer tl = _job.Plan!.TowerLayerFor(layer.Index) ?? throw new InvalidOperationException("tower toolchange without its tower layer");
        long liftBase = _subZ ?? _passZ ?? layer.ZNm;   // Local-Z 遍：照原版从遍的 Z 抬升进塔
        long? subZ = TowerSubZ(tl, layer);
        WriteAccel(null, layer.Index == 0);
        ExitSegment(ExitKind.Forced, liftBase, null, null, deferLift: DeferTowerLift());   // 抬升交给进塔空驶（照原版斜线抬升进塔）
        Stream.MarkTowerBlockStart();                                  // 换刀块起点：出口断言 (ii) 的尾段到此为止
        FilamentSettings from = _s.Filament(evt.From);
        FilamentSettings to = _s.Filament(evt.To);
        TaskTranslation t = _job.Objects.Translation;

        if (evt.Band is not int bi || bi < 0 || bi >= tl.Bands.Length)
        {
            throw new InvalidOperationException("tower toolchange without its band");
        }

        TowerBand band = tl.Bands[bi];

        EnterTower(band.Entry, layer, from, towerZ: tl.ZNm, liftBaseNm: liftBase);
        // 原版写出器位置停在进塔点（塔段 G-code 不更新写出器位置），第 6 步换刀螺旋以它为起点
        // 〔Lix 3bd21e04 GCode.cpp travel_to(start_wipe_pos)；GCodeWriter.cpp eager_lift 取 m_pos〕。
        long? writerX = _m.X, writerY = _m.Y;
        DeretractCurrent(from);
        WriteTowerHeader(tl, band.WipeWidthNm);
        _e.Line("tower.rule20");
        _e.Line("tower.cp_start");
        _e.Line("tower.toolchange_no", GcEmitter.A("k", evt.K));
        string typeA = AsciiFilamentType(evt.From, from.FilamentType);
        string typeB = AsciiFilamentType(evt.To, to.FilamentType);
        _e.Line("tower.material", GcEmitter.A("a", typeA), GcEmitter.A("b", typeB));
        _e.Line("tower.rule20");
        _e.Line("speed.backup");
        _e.Line("speed.force100");
        _e.Line("tower.start");
        _e.Line("tower.cp_unload");
        if (band.UnloadWidthNm > 0)
        {
            // 卸料线宽紧跟卸料标记，在定位空移之前〔Lix GCode/WipeTower2.cpp：append("; CP TOOLCHANGE UNLOAD").change_analyzer_line_width〕。
            _e.Line("role.width", GcEmitter.A("w", band.UnloadWidthNm));
            _lastWidth = band.UnloadWidthNm;
        }

        _m.RequireXy();   // 块内首条塔 G1 两轴都写（原版后处理在块首把位置记为未知）

        _towerELines = 0;
        long written = WriteTowerItems(band.Unload, layer, from, band.FromWidthNm > 0 ? band.FromWidthNm : band.WipeWidthNm, RammingPressureAdvance(from),
            rammingMarkers: _s.EnableFilamentRamming);
        if (band.UnloadTopStopped)
        {
            // 官方 2.4.1 生成器的卸料框顶截停：只核对写出 ≈ 计划，少于要求量出黄色（同带顶截停的冲刷）。
            // 消息文字仍是冲刷的“擦拭偏少”（只在开关一支出现）。
            if (CheckTopStoppedWipe(written, band.UnloadReqENm, band.UnloadPlannedENm, _towerUnitNm, evt.K, _towerELines, evt.UnloadNm3, "unload") is { } unloadShort)
            {
                _issues.Add(new WriterIssue(Pipeline.Warnings.SelfCheckWarnings.SelfCheck.Code, Stream.NextPosition, _e.OutputLayer, unloadShort));
            }
        }
        else
        {
            AssertVolume(written, band.UnloadReqENm, band.UnloadPlannedENm, "unload", evt);
        }
        if (band.PostUnloadFill.Length > 0)
        {
            // 分块：卸料之后、换头之前由换出耗材打的块填充〔2.4.1：GCode.cpp；WipeTower2.cpp〕。
            WriteMarkedTowerItems(band.PostUnloadFill, band.PostUnloadMarkers, layer, from, tl.Q);
        }

        int eventIndex = evt.K - 1;
        (Point2? park, int? waitTarget) = WriteSwap(evt, layer, from, to, writerXy: (writerX, writerY));

        // 第 16 步（照原版次序〔Lix WipeTower2.cpp toolchange_Change；GCode.cpp post_process_wipe_tower_moves 在换料占位之后把位置重置为块起点〕）：首条定位到进带点 →
        // [塔旁停靠等温] → 回换料点 → G1 Z{层顶} → 恢复回抽 → M400 → 落回带起点。
        Point2 bs = t.ToBed(band.Start);
        Point2 be = t.ToBed(band.Entry);
        Point2 bc = t.ToBed(band.ChangeAt);
        long travelF = (long)SpeedPlanner.FeedMmPerMin(_s.TravelSpeed);
        if (_m.Z is null)
        {
            // 换料模板使 Z 未知（含 Z 运动而未给 position[2] 赋值）：按位置未知处理——绝对安全 Z（不低于 T 时的安全高度与层顶 + z_hop），
            // 再写首条定位，再落层顶。首条定位照常带 F。
            long safeZ = Math.Max(_hMax + DeltaSafeNm, layer.ZNm + Math.Max(to.ZHopNm, 0));
            Emit(_m.TryZ(_buf, safeZ, travelF, out int sz), sz);
            _m.ForgetFeedText();
        }

        Point2 offFrom = _s.HeadOffset(evt.From);
        Point2 offTo = _s.HeadOffset(evt.To);
        if (offFrom != offTo)
        {
            // 两头 extruder_offset 不同：换料之后补一行重定位，换入头按新偏移到换料点〔Lix GCode.cpp〕。
            // 它是引擎运动：先补写模板之后的 G90 / M83，终点照常断言。XY 仍按未知处理，下一条首条定位照写两轴。
            CheckMotionEnd(bc.X, bc.Y, null, null, null, null, _s.PrintableAreaBed, _s.PrintableHeightNm);
            if (_reassertModes)
            {
                _pendingG90 = true;
                _pendingM83 = true;
                _reassertModes = false;
            }

            FlushModes();
            _e.Line("move.offset_resync", GcEmitter.A("x", bc.X - offTo.X), GcEmitter.A("y", bc.Y - offTo.Y));
        }

        Emit(_m.TryTower(_buf, be.X, be.Y, 0, travelF, positioning: true, bothAxes: true, out int pn), pn);
        if (park is Point2 pk)
        {
            // 塔旁停靠等温〔Lix WipeTower2.cpp〕：在当前高度空移到 P7t 求出的停靠点（塔外 2 mm、床内、离物体 ≥ 2 mm），
            // 写 M109 等换入头到温，再回塔。在第 17 步恢复回抽之前，满足首次挤出前等温。
            Point2 pb = t.ToBed(pk);
            Emit(_m.TryTower(_buf, pb.X, pb.Y, 0, travelF, positioning: true, bothAxes: true, out int kn), kn);
            NoteTemp(evt.To, waitTarget!.Value, confirms: true);
            _e.Line("temp.tower_wait", GcEmitter.A("t", waitTarget.Value));
        }

        Emit(_m.TryTower(_buf, bc.X, bc.Y, 0, travelF, positioning: false, bothAxes: true, out int cn), cn);
        Emit(_m.TryZ(_buf, subZ ?? tl.ZNm, null, out int zl), zl, "Force restore layer Z");
        _subZ = subZ;
        _passZ = null;   // Local-Z：塔在名义层 Z〔Lix 3bd21e04 GCode.cpp〕，下一遍在离塔前原地改 Z（LocalZPassSwitch）

        if (evt.RestoreInNm > 0)
        {
            long units = _acc.AdvanceIndependent(_tool.Value, evt.RestoreInNm, ExtrusionAccumulator.PlainUnitNm);   // 同上
            Emit(_m.TryE(_buf, units, SpeedPlanner.FeedMmPerMin(to.DeretractSpeed), EOnlySource.ToolchangeRestore, out int dn), dn, UnretractComment);
        }

        _retracted[_tool.Value] = 0;

        _e.Line("wait.m400");
        // 落回不写 F，沿用当前 F（恢复回抽后为其 F）〔Lix WipeTower2.cpp travel 不给 f〕。
        Emit(_m.TryTower(_buf, bs.X, bs.Y, 0, InheritCapped(travelF), positioning: false, bothAxes: false, out int ln), ln);

        // 塔接口层〔Lix 3bd21e04 WipeTower2.cpp；GCode.cpp〕：接口温度与打印温度不同时，原版在此写 M400 + M109 S{接口}；换料模板已按接口温度等过温，M109 由 append_tcr2 删去，只剩
        // M400（塔旁等温时原版不写这一对）；开 cooldown 时随即 M400 + M104 S{打印温度}；然后预挤出。
        TowerInterfaceSettings? ti = _job.Plan.TowerInterface;
        int baseTemp = layer.Index == 0 ? to.NozzleTemperatureInitialLayer : to.NozzleTemperature;
        bool ifaceTemp = ti is not null && ti.TempC[evt.To.Value] > 0 && ti.TempC[evt.To.Value] != baseTemp;
        if (ifaceTemp && park is null)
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
                // 冲刷线宽紧跟冲刷标记，一律写（含与上一行线宽相同）〔Lix GCode/WipeTower2.cpp〕；取法同塔挤出行的显示线宽。
                long shown = wi.FlowScale == 1.0 ? wi.Path!.WidthNm : (long)Math.Floor((wi.Path!.WidthNm * wi.FlowScale) + 0.5);
                _e.Line("role.width", GcEmitter.A("w", shown));
                _lastWidth = shown;
                break;
            }
        }

        _towerELines = 0;
        long wiped = WriteTowerItems(band.Wipe[pre..], layer, to);
        if (band.TopStopped)
        {
            // 写到带顶即停的经典带：只核对写出 ≈ 计划，少于要求出黄色（与基准 Lix 相同）
            if (CheckTopStoppedWipe(wiped, band.WipeReqENm, band.WipePlannedENm, _towerUnitNm, evt.K, _towerELines, evt.WipeNm3) is { } purgeShort)
            {
                _issues.Add(new WriterIssue(Pipeline.Warnings.SelfCheckWarnings.SelfCheck.Code, Stream.NextPosition, _e.OutputLayer, purgeShort));
            }
        }
        else
        {
            AssertVolume(wiped, band.WipeReqENm, band.WipePlannedENm, "wipe", evt);
        }

        // 冲刷段末写回换入头线宽〔Lix GCode/WipeTower2.cpp toolchange_Wipe 末 change_analyzer_line_width(tool_perimeter_width)〕。
        _e.Line("role.width", GcEmitter.A("w", band.WipeWidthNm));
        _lastWidth = band.WipeWidthNm;
        if (ifaceTemp && !ti!.Cooldown)
        {
            WriteInterfaceRestore(evt.To, baseTemp);
        }
        _e.Line("tower.end");
        _e.Line("speed.restore");
        _m.ForgetFeedText();
        Emit(_m.TryFeed(_buf, SpeedPlanner.FeedMmPerMin(_s.TravelSpeed), out int fe), fe);
        _e.Line("wait.m400");
        _e.Line("mode.g92e0");
        _e.Line("tower.cp_end");
        _e.Line("tower.rule18");
        _e.Blank();
        if (band.PostWipeFill.Length > 0)
        {
            // 分块：冲刷之后由换入耗材打的块填充，接在本次换刀块之后〔2.4.1：WipeTower2.cpp merge_tcr〕。
            _e.Line("tower.start");
            WriteMarkedTowerItems(band.PostWipeFill, band.PostWipeMarkers, layer, to, tl.Q);
            _e.Line("tower.end");
        }

        SetTowerExit(band.ExitWipe, band.PostWipeFill.Length > 0 ? band.PostWipeFill : band.Wipe);   // 其后接收尾段时由收尾段改写
        LeaveTowerBlock(tl);
    }

    /// <summary>塔接口层换刀的模板温度覆盖〔Lix 3bd21e04：GCode.cpp toolchange_temp_override = 接口温度〕：经典塔换刀、接口温度 &gt; 0 时为它，否则 null。</summary>
    private int? InterfaceTempOverride(ToolchangeEvent evt) =>
        _job.Plan!.TowerInterface is { } ti && evt.Dest == PurgeDest.Tower && _job.Plan.Lane is null && ti.TempC[evt.To.Value] > 0 ? ti.TempC[evt.To.Value] : null;

    /// <summary>塔接口层的设回打印温度：<c>M400</c> + <c>M104 S{t}</c>（不带 T，原版 set_extruder_temp 先 flush_planner_queue〔Lix：WipeTower2.cpp〕）。</summary>
    private void WriteInterfaceRestore(FilamentId f, int tempC)
    {
        CheckNozzleTemp(f, tempC);
        _e.Line("wait.m400");
        NoteTemp(f, tempC, confirms: false);
        _e.Line("temp.tower_interface", GcEmitter.A("t", tempC));
    }

    /// <summary>换刀块第 3–15 步（经典塔与分道塔共用）。返回塔旁停靠点与等温目标（不停靠时为 null）。</summary>
    /// <param name="official241">官方 2.4.1 一支：不写 M400、不写第 6 步的 G1 F 与换刀螺旋（原版 append_tcr2 换刀回抽之后直接 set_extruder）。</param>
    /// <param name="retractDone">换刀回抽已由调用方写出（241 一支沿卸料末行擦嘴回抽）：c_k 截点也由调用方登记。</param>
    /// <param name="afterRetract">换刀回抽之后、filament_end 之前（241 一支的塔外停靠）。</param>
    private (Point2? Park, int? WaitTarget) WriteSwap(ToolchangeEvent evt, OutputLayer layer, FilamentSettings from, FilamentSettings to, bool priming = false, (long? X, long? Y)? writerXy = null, long? liftAfterRetractNm = null, bool retractTopUp = false,
        bool official241 = false, bool retractDone = false, Action? afterRetract = null)
    {
        TaskTranslation t = _job.Objects.Translation;
        // 第 3 步：M400 后换刀回抽（s5，回抽速度）。c_k 取到这里为止（P8 兜底见 CheckRetractAdvance）。
        // 预挤：M400 已在上一块卸料末。
        if (!retractDone)
        {
            _swapOutAt[evt.K - 1] = Stream.Lines.Count;
        }

        if (!priming && !official241)
        {
            _e.Line("wait.m400");
        }

        long retractOut = retractDone ? 0 : evt.RetractOutNm;
        if (!priming && !retractDone && _job.Plan!.S4Requested && _job.Plan.Lane is null && _m.Z is long zt && zt < layer.ZNm)
        {
            // U1 换刀只从起点抬 1.5 mm、停靠要横穿热床，不在压缩塔上执行：先回抽到普通回抽量，纯 Z 升回层顶，
            // 换刀回抽只补余量（合计不变）〔Core：GCode.cpp writer().retract() + travel_to_z(current_z)〕。
            long first = Math.Clamp(from.RetractLengthNm - _retracted[_tool.Value], 0, retractOut);
            if (first > 0)
            {
                long units = _acc.AdvanceIndependent(_tool.Value, -first, ExtrusionAccumulator.PlainUnitNm);
                Emit(_m.TryE(_buf, units, SpeedPlanner.FeedMmPerMin(from.RetractSpeed), EOnlySource.ToolchangeRetract, out int fn), fn, RetractComment); // writer().retract()
                _retracted[_tool.Value] += first;
                retractOut -= first;
            }

            Emit(_m.TryZ(_buf, layer.ZNm, SpeedPlanner.FeedMmPerMin(_s.TravelSpeed), out int un), un, "U1-TCO: up to the layer height for the tool change");
        }

        if (retractTopUp)
        {
            // 分道塔不进塔的原地换刀：旧头带着零件段的回抽，换刀回抽只补到换刀回抽量；否则合计超出、与换入时计划的恢复量不符。
            retractOut = Math.Max(0, retractOut - _retracted[_tool.Value]);
        }

        if (retractOut > 0)
        {
            long units = _acc.AdvanceIndependent(_tool.Value, -retractOut, ExtrusionAccumulator.PlainUnitNm);
            Emit(_m.TryE(_buf, units, SpeedPlanner.FeedMmPerMin(from.RetractSpeed), EOnlySource.ToolchangeRetract, out int rn), rn, ToolchangeRetractComment);
            _retracted[_tool.Value] += retractOut;
        }

        if (liftAfterRetractNm is long liftZ && _m.Z is long zNow && zNow < liftZ)
        {
            // 分道塔：旧头在塔层上回填、回抽之后先竖直升回安全高度，换刀模板的相对抬升与去料架的横移从这里起。
            Emit(_m.TryZ(_buf, liftZ, SpeedPlanner.FeedMmPerMin(_s.TravelSpeed), out int ln), ln, "U1-TCO: up to the safe height before the head swap");
        }

        afterRetract?.Invoke();

        // 塔旁停靠等温〔Lix GCode.cpp〕：换刀之前只把换入头目标设为等温温度，不等温。
        int eventIndex = evt.K - 1;
        // 预挤换刀不在塔旁等温（原版 Change(…, wait_beside = false)〔Lix 3bd21e04：WipeTower2.cpp〕），停靠表对它为空。
        Point2? park = priming ? null : _job.Plan!.TowerWaitParks is { } parks ? parks[eventIndex] ?? throw new InvalidOperationException("tower toolchange without its park point (MC-11)") : null;
        int? waitTarget = null;
        if (park is not null)
        {
            foreach (TemperatureRequirement r in _job.Plan!.Temperatures)
            {
                if (r.Event == eventIndex && r.Kind == TempKind.Wait)
                {
                    CheckNozzleTemp(r.Filament, r.TargetC);
                    NoteTemp(r.Filament, r.TargetC, confirms: false);
                    _e.Line("temp.tower_preheat", GcEmitter.A("t", r.TargetC), GcEmitter.A("n", r.Filament.Value));
                    waitTarget = r.TargetC;
                }
            }

            if (waitTarget is null)
            {
                throw new InvalidOperationException("tower toolchange without its wait temperature (MC-11)");
            }
        }

        TakeOver(Evaluate(WriterInsertionPoint.FilamentEnd, ELayer(layer), layer.ZNm, filamentId: evt.From, current: evt.From));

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

        // 第 6–8 步：G1 F30000、抬升、补抬 Z、安全 Y。
        _m.ForgetFeedText();
        if (priming)
        {
            // 预挤：原版写出器此时位置未定，照"位置未知"竖直抬升、带空移 F，不另写 G1 F 行〔Lix 3bd21e04：GCodeWriter.cpp eager_lift〕。
            if (_m.Z is long zp && from.ZHopNm > 0)
            {
                Emit(_m.TryZ(_buf, zp + from.ZHopNm, SpeedPlanner.FeedMmPerMin(_s.TravelSpeed), out int pl), pl, TravelPlanner.LiftComment);
            }
        }
        else if (!official241)
        {
            // 第 6 步螺旋的起点：给出时取原版写出器位置（经典塔为进塔点），否则取当前点。
            long? writerX = writerXy is { } wxy ? wxy.X : _m.X, writerY = writerXy is { } wxy2 ? wxy2.Y : _m.Y;
            // 抬升经 retract_lift_enforce 判定：不许抬时 z_hop 视为 0，不写螺旋〔Lix 3bd21e04 GCode.cpp retract(false, false, SpiralLift, true)、can_lift〕。
            FilamentSettings lf6 = LiftFil(from);
            _requests.Clear();
            if (_m.Z is long zs && lf6.ZHopNm > 0 && writerX is long xs && writerY is long ys)
            {
                _requests.AddRange(TravelPlanner.SpiralLiftToolchange(t.ToInternal(new Point2(xs, ys)), zs, lf6.ZHopNm, from.TravelSlopeRad, from.SpiralSegments));
            }

            // 折线螺旋时这行 F 即原版 _spiral_travel_to_z 的 "G1 F ; spiral lift Z"；圆弧写法与贴边退化时原版无此行，不带说明。
            bool spiralF = _s.GcodeComments && _requests.Count > 0 && !_s.EnableArcFitting
                && TravelPlanner.FitLiftToBed(_requests, _s.PrintableAreaBed, t, BoundsToleranceNm) == 0;
            Emit(_m.TryFeed(_buf, SpeedPlanner.FeedMmPerMin(_s.TravelSpeed), out int f6), f6, spiralF ? TravelPlanner.SpiralLiftComment : null);
            if (_m.Z is long z6 && lf6.ZHopNm > 0)
            {
                _requests.Clear();
                if (writerX is long x6 && writerY is long y6)
                {
                    // 螺旋：以原版写出器位置（进塔点）为圆周上一点、圆心在 +X 方向；照原版不看 z_hop_types，一律螺旋〔RC1 GCode.cpp eager_lift(SpiralLift)〕，贴边时由 FitLiftToBed
                    // 退化为竖直抬升。圆弧写法的 G3 不带 XY、绕实际位置走圈：按实际位置的圈判贴边（TowerToolchangeSpiral）。
                    Point2 here = t.ToInternal(new Point2(x6, y6));
                    Point2? actual = _m.X is long ax && _m.Y is long ay ? t.ToInternal(new Point2(ax, ay)) : null;
                    ReportLiftFallbacks(TravelPlanner.TowerToolchangeSpiral(_requests, here, actual, z6, lf6.ZHopNm, from.TravelSlopeRad, from.SpiralSegments,
                        _s.EnableArcFitting, LiftArea(), t, BoundsToleranceNm));   // 按写出器位置的圈贴边退化同样发 W-GC-036
                }
                else
                {
                    // X、Y 未知：竖直抬升，同原版。
                    _requests.Add(new MotionRequest(MotionKind.ZMove, 0, 0, z6 + lf6.ZHopNm, false, true, 0, 0, Comment: TravelPlanner.LiftComment));
                }

                EmitRequests(t);
            }
        }

        long? predicted = WriteSafeZAndY(layer.Index, withTemplate: true, priming ? ChangeMaxLayerZ(-1, 0) : ChangeMaxLayerZ(ELayer(layer), layer.ZNm));

        int? ifaceTemp = InterfaceTempOverride(evt);
        // 预挤换刀照原版在第 −1 层、层高 0 求值。塔路径换料（append_tcr）：is_prime_tower_interface 取 tcr.is_contact = 开塔接口特性且本层有换刀（预挤 tcr 为 false）〔Lix
        // 3bd21e04 WipeTower2.cpp；GCode.cpp〕。
        bool contact = !priming && _job.Plan!.TowerInterface is not null && _job.Plan.Lane is null;
        TemplateOutcome o = EvaluateChange(evt.From, evt.To, priming ? -1 : ELayer(layer), priming ? 0 : layer.ZNm, evt.K + 1, layer.Index, predicted,
            beforeFirstTool: _s.ManualFilamentChange || priming ? null : () => WriteFanBeforeTool(evt.From, evt.To, GLayer(layer)), tempOverride: ifaceTemp,
            towerPath: true, contact: contact, allowMissingTool: true);
        if (o.HasM109ForNext)
        {
            // 模板自带 M109 T{next}：确认换入头到温（W-TC-007 跟踪；目标取 P7t 的 Wait 需求）。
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
        TakeOver(o);
        if (anchor is null || _s.ManualFilamentChange)
        {
            // 手动换料：模板里的 T 不认作引擎换刀（前缀不符），每次在模板之后另写注释行，冷却缓冲的换刀前风扇随它〔GCode.cpp；CoolingBuffer.cpp〕。
            if (!priming)
            {
                WriteFanBeforeTool(evt.From, evt.To, GLayer(layer));
            }

            if (anchor is null && o.Text.Length > 0)
            {
                LiftForAppendedTool();
            }

            WriteToolSelect(evt.To);
            if (anchor is null)
            {
                anchor = Stream.Lines.Count - 1;
                AssertToolZ(anchor.Value, layer.Index);
                if (o.Text.Length > 0 && !_s.ManualFilamentChange)
                {
                    NoteTemplateWithoutTool(evt.To, evt.K + 1, layer.Index);
                }
            }
        }

        _anchors[eventIndex] = anchor.Value;
        AfterToolChange();
        SyncSnapshot();
        RecapAccelAfterToolChange(o);

        // 第 12 步：等温（模板未含 M109 T{n} 时）。塔旁等温时改到第 16 步前的停靠点等（原版此处不等温）。
        if (!o.HasM109ForNext && park is null)
        {
            foreach (TemperatureRequirement r in _job.Plan.Temperatures)
            {
                if (r.Event == eventIndex && r.Kind == TempKind.Wait)
                {
                    CheckNozzleTemp(r.Filament, r.TargetC);
                    NoteTemp(r.Filament, r.TargetC, confirms: true);
                    if (_waitSkip.TryGetValue(eventIndex, out bool skipWait) && skipWait)
                    {
                        _e.Line("temp.wait_removed");   // 预热已解析且窗口成立
                    }
                    else
                    {
                        _e.Line("temp.wait", GcEmitter.A("t", r.TargetC), GcEmitter.A("n", r.Filament.Value));
                        _waitLines[eventIndex] = Stream.Lines.Count - 1;
                    }
                }
            }
        }

        // 第 13 步：风扇恢复（M106 P2 在前）。预挤（第 -1 层）不写：原版开打前的冷却缓冲无风扇目标〔Lix 3bd21e04：GCode.cpp prime 在首层冷却之前〕。
        if (!priming)
        {
            (int part, int aux) = FanTargets(evt.To, GLayer(layer));
            part = MinPwm(part); // MC-2 第 6 款
            if (_s.AuxiliaryFan)
            {
                _e.CommentedLine("fan.aux", AuxFanComment(aux), GcEmitter.A("s", aux)); // MC-2 第 7 款：auxiliary_fan = 0 时不写
                _auxFan = aux;
            }

            _e.CommentedLine("fan.part", PartFanComment(part), GcEmitter.A("s", part));
            _partFan = part;
            _roleFanOn = false;
        }

        ReassertZAfterPreextrude(o);

        TakeOver(Evaluate(WriterInsertionPoint.FilamentStart, ELayer(layer), layer.ZNm, filamentId: evt.To, tempOverride: ifaceTemp));

        // 第 15 步：恢复温度。塔旁等温时不写（原版延后等温时不写 post_toolchange〔Lix GCode.cpp〕）。
        foreach (TemperatureRequirement r in _job.Plan.Temperatures)
        {
            if (park is null && r.Event == eventIndex && r.Kind == TempKind.Restore)
            {
                CheckNozzleTemp(r.Filament, r.TargetC);
                NoteTemp(r.Filament, r.TargetC, confirms: _s.ToolChangeTemperatureWait);
                _e.Line(RestoreFamily, GcEmitter.A("t", r.TargetC), GcEmitter.A("n", r.Filament.Value));
            }
        }

        WriteFilamentPressureAdvance(evt.To);

        if (_retracted[_tool.Value] + evt.RestartExtraNm != evt.RestoreInNm)
        {
            throw new InvalidOperationException("incoming head retraction differs from the planned restore amount (S-TC-001 3.4.1 step 17)");
        }

        return (park, waitTarget);
    }

    /// <summary><c>; material :</c> 行的 <c>filament_type</c>：非 ASCII 字符（按 Unicode 标量值）各替换为一个 <c>_</c>，每个耗材发一次 W-GC-035。位置为即将写出的 <c>;
    /// material</c> 行。</summary>
    private string AsciiFilamentType(FilamentId f, string type)
    {
        if (System.Text.Ascii.IsValid(type))
        {
            return type;
        }

        var sb = new System.Text.StringBuilder(type.Length);
        foreach (System.Text.Rune r in type.EnumerateRunes())
        {
            sb.Append(r.IsAscii ? (char)r.Value : '_');
        }

        if (_nonAsciiFilaments.Add(f.Value))
        {
            _issues.Add(new WriterIssue("W-GC-035", Stream.NextPosition, _e.OutputLayer, Messages.MessageTable.Text(
                "W-GC-035.filament_type", ("tool", f.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)), ("written", sb.ToString()))));
        }

        return sb.ToString();
    }

    /// <summary>
    /// 换刀前的 Z 与 Y。Z 未知：写绝对 Z = max(H_max + Δ, z₇)；Z 已知：按静态预测补抬（只抬不降）。然后 Y 未知或 &gt; 250 时写 <c>G1 Y245</c> 并发 W-GC-017。
    /// 返回预测的 Z_T（写出 Z + ΔZ_tpl，或模板的绝对 Z）；超过 <c>printable_height</c> 为 E-TC-004。<paramref name="maxLayerZNm"/> 为本次求值将注入的
    /// <c>max_layer_z</c>，静态预测把它当作已知量（逐件时 U1 模板按它相对抬升）。
    /// </summary>
    /// <param name="deltaNm">换刀前的余量 Δ（缺省：Z 已知时为校验器底线，Z 未知时为 Δ_safe）；无塔换刀照原版只保 V-A.1 的底线（<see cref="TowerlessClearNm"/>）。</param>
    private long? WriteSafeZAndY(int layerForIssue, bool withTemplate, long maxLayerZNm, long? deltaNm = null)
    {
        // Z 已知时照原版只保校验器底线 H_max + 1.0 mm（V-A.1）：Δ_safe 是自加的保守值，无实机或固件依据，照原版去掉。
        // 原版 T 时 Z = H_max + z_hop + 1.5 ≥ 底线，补抬行不写；Z 未知时仍写保守的绝对 Z。
        long need = _hMax + (deltaNm ?? TowerlessClearNm);
        long needUnknown = _hMax + (deltaNm ?? DeltaSafeNm);
        ToolchangeZPrediction pr = withTemplate ? _templates.PredictToolchangeZ(maxLayerZNm) : new ToolchangeZPrediction(true, 0, null, 0);
        pr = pr with { AbsoluteZNm = pr.AbsoluteZNm - _s.ZOffsetNm };   // 模板字面 Z 是 G-code 坐标，换回打印坐标
        long? z7;
        if (pr.AbsoluteZNm is long abs)
        {
            // 模板在 T 之前写绝对 Z：预测即该值；不满足无法由补抬修正（模板会把 Z 改回），按前置条件失败。
            long predicted = abs + pr.RelativeAfterAbsoluteNm;
            if (predicted < need)
            {
                throw new WriterPreconditionException("E-TC-005.z_before", Stream.NextPosition, layerForIssue, ("layer", (layerForIssue + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)), ("predicted", FormatMm(predicted)), ("required", FormatMm(need)));
            }

            z7 = null;
        }
        else
        {
            long dz = pr.Determinable ? pr.RelativeNm : 0;
            z7 = need - dz;
        }

        // 安全 Z 行与安全 Y 行都显式写 F，不沿用此前的 F：
        // Y 行取 XY 空驶速度（开打区取第 0 层列），Z 行取 travel_speed_z、为 0 时同 Y 行。
        double yFeed = SpeedPlanner.FeedMmPerMin(SpeedPlanner.TravelSpeed(layerForIssue <= 0, _s));
        double zFeed = _s.TravelSpeedZ > 0 ? SpeedPlanner.FeedMmPerMin(_s.TravelSpeedZ) : yFeed;
        if (_m.Z is not long zNow)
        {
            long zAbs = Math.Max(needUnknown, z7 ?? needUnknown);
            CheckPrintableHeight(zAbs, layerForIssue);
            _m.ForgetFeedText();
            Emit(_m.TryZ(_buf, zAbs, zFeed, out int zn), zn);
        }
        else if (z7 is long z && z > zNow)
        {
            CheckPrintableHeight(z, layerForIssue);
            _m.ForgetFeedText();
            Emit(_m.TryZ(_buf, z, zFeed, out int zn), zn);
        }

        if (_m.GcodeY is not long y || y > YLimitNm)
        {
            if (_m.TrySafetyY(_buf, YSafeNm, yFeed, out int yn))
            {
                Emit(true, yn);
                _issues.Add(new WriterIssue("W-GC-017", Stream.NextPosition - 1, layerForIssue, Messages.MessageTable.Text("W-GC-017")));
            }
        }

        // 预测的 Z_T = 写出 Z + ΔZ_tpl（或模板的绝对 Z）：E-TC-004 判 T 执行时的 Z。
        long written = _m.Z ?? throw new InvalidOperationException("Z must be known after the safe Z move");
        long? zt = !withTemplate ? written
            : pr.AbsoluteZNm is long a ? a + pr.RelativeAfterAbsoluteNm
            : pr.Determinable ? written + pr.RelativeNm
            : null;
        if (zt is long p)
        {
            CheckPrintableHeight(p, layerForIssue);
        }

        return zt ?? written;
    }

    /// <summary>引擎自己写出 <c>T</c> 时的不变式：Z 已知且 ≥ H_max + 1.0 mm（校验器底线），否则内部错误。</summary>
    private void AssertToolZ(long position, int layer, long? deltaNm = null)
    {
        long need = _hMax + (deltaNm ?? TowerlessClearNm);
        if (_m.Z is not long z || z < need)
        {
            throw new InvalidOperationException("engine-written T at position " + position + " (layer " + (layer + 1) + ") with Z "
                + (_m.Z is long zz ? FormatMm(zz) : "unknown") + " < " + FormatMm(need) + " (S-TC-001 3.4.6 rule 1)");
        }

        CheckPrintableHeight(z, layer);
    }

    /// <summary>
    /// 换刀片段 / 塔段不得开始于未结束的对象片段之内（W-GC-031 的写出侧保证）：片段已开且未写 stop 注释即内部错误。
    /// 已写 stop（END 推迟到层头的情形）时由调用方先 <see cref="CloseSegment"/> 写出 END，再写片段。
    /// </summary>
    internal static void CheckOutsideObject(bool segmentOpen, bool stopWritten, string what)
    {
        if (segmentOpen && !stopWritten)
        {
            throw new InvalidOperationException(what + " inside an object segment (S-GC-000 3.3.9 rule 4)");
        }
    }

    private void CheckPrintableHeight(long z, int layer)
    {
        if (z > _s.PrintableHeightNm)
        {
            throw new WriterPreconditionException("E-TC-004.writer", Stream.NextPosition, layer, ("z", FormatMm(z)), ("height", FormatMm(_s.PrintableHeightNm)));
        }
    }

    /// <summary>
    /// 原版 <c>m_next_wipe_x/y</c>：每段塔输出（append_tcr）置为该段起点（塔旋转、平移后，不含盘原点；float），初值 0、跨换料保持；
    /// 只由非塔换料（set_extruder）注入〔Lix 3bd21e04 GCode.cpp；GCode.hpp〕。
    /// </summary>
    private (double X, double Y) _nextWipe;

    private void NoteNextWipe(Point2 bed) => _nextWipe = ((float)(bed.X / 1e6), (float)(bed.Y / 1e6));

    /// <summary>换料模板注入的 <c>max_layer_z</c>：初始 / 预挤（layer_num &lt; 0）为 0，逐件为全程已打印的最大层顶与本层层顶之大者，其余为本层层顶。</summary>
    private long ChangeMaxLayerZ(int layerNum, long layerZ) => layerNum < 0 ? 0 : _seqLayer >= 0 ? Math.Max(_seqMaxZ, layerZ) : layerZ;

    private bool _templateWithoutToolNoted;

    /// <summary>
    /// 换料模板展开后没有 T、引擎在其后补写 T 之前：T 时的 Z 须已知且 ≥ H_max + 1 mm（校验器 V-A.1 同一底线）。
    /// 模板之后 Z 未知（模板里有相对 Z 移动等）或低于底线时先写一条只含 Z 的移动到底线；原版不补这一行，
    /// 这里只会让换头时更高，不新增损坏链。
    /// </summary>
    private void LiftForAppendedTool()
    {
        long need = _hMax + TowerlessClearNm;
        if (_m.Z is long z && z >= need)
        {
            return;
        }

        if (_m.TryZ(_buf, need, null, out int n))
        {
            Emit(true, n);
        }
    }

    /// <summary>
    /// 换料模板没有换头行、引擎已照原版在模板之后补写 <c>T{n}</c>：每次切片提示一次（W-TC-024）。
    /// 原版补写不提示；单色（只有初始换料）不提示，原版单色根本不执行换料模板。
    /// </summary>
    private void NoteTemplateWithoutTool(FilamentId to, int count, int outputLayer)
    {
        if (_templateWithoutToolNoted)
        {
            return;
        }

        _templateWithoutToolNoted = true;
        _issues.Add(new WriterIssue(TcWarnings.WTc024.Code, Stream.Lines.Count - 1, outputLayer, Messages.MessageTable.Text("W-TC-024",
            ("tool", to.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)), ("count", count.ToString(System.Globalization.CultureInfo.InvariantCulture)))));
    }

    private TemplateOutcome EvaluateChange(FilamentId prev, FilamentId next, int layerNum, long layerZ, int count, int outputLayerForIssue, long? predictedZNm,
        Action? afterFirstTool = null, Func<int>? beforeFirstTool = null, int? tempOverride = null, long? deltaNm = null, bool towerPath = false, bool contact = false,
        bool allowMissingTool = false)
    {
        long need = _hMax + (deltaNm ?? TowerlessClearNm);
        long zBefore = _m.Z ?? throw new InvalidOperationException("Z must be known before change_filament_gcode");
        // position 与 toolchange_z 取 G-code 坐标（含两种偏移）〔Lix GCode.cpp〕。
        // max_layer_z：逐件写出时为全程已打印的最大层顶（原版 m_max_layer_z 物体间不清零），其余为本层层顶。
        var call = new TemplateCall(WriterInsertionPoint.ChangeFilament, prev, layerNum, layerZ, _m.GcodePosition(), TemplateRetracted(), new long[_retracted.Length],
            PreviousFilament: prev, NextFilament: next, ToolchangeZNm: zBefore + _s.ZOffsetNm, ToolchangeCount: count, MaxLayerZNm: ChangeMaxLayerZ(layerNum, layerZ),
            NextTempOverrideC: tempOverride,
            // 换入耗材的停放回抽量〔Lix 3bd21e04 GCodeWriter.cpp〕：单头多料时各耗材共用一个挤出机的回抽（m_share_retracted[extruder_id]，即当前状态），否则取换入耗材自己的。
            NewExtruderRetractedNm: _s.SingleExtruderMultiMaterial ? _retracted[prev.Value] : _retracted[next.Value],
            IsPrimeTowerInterface: towerPath && contact,
            NextWipe: towerPath ? null : _nextWipe);
        TemplateOutcome o = Run(call, afterFirstTool, beforeFirstTool);
        if (o.Text.Length == 0)
        {
            return o;                                                    // 引擎写 T：此时 Z = zBefore（已满足，上面的补抬保证）
        }

        if (o.FirstToolLine is null)
        {
            Messages.MessageArg issueLayer = ("layer", (outputLayerForIssue + 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (o.HasPreextrude)
            {
                // 料架起挤要跟在它自己的 T 之后；模板没有 T 时起挤在引擎补写的 T 之前，不输出。
                throw new WriterPreconditionException("E-TC-005.preextrude_order", _lastTemplateFirst, outputLayerForIssue, issueLayer, ("tool", next.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            }

            if (allowMissingTool)
            {
                // 原版模板没换到新耗材时由引擎在模板之后补写 T〔2.5.2 GCode.cpp；Lix 3bd21e04 GCode.cpp〕，T 时 Z 由补写处的 AssertToolZ 查（带塔、type1、初始换刀）。
                return o;
            }

            // 无塔换刀的 S6 行与温度检查都挂在模板自己的 T 上，没有 T 时不输出。
            throw new WriterPreconditionException("E-TC-005.towerless_no_t", _lastTemplateFirst, outputLayerForIssue, issueLayer);
        }

        long tPosition = _lastTemplateFirst + o.FirstToolLine.Value + _lastToolShift;
        if (o.HasPreextrude && o.MovesAfterLastPreextrude)
        {
            // 最后一条料架起挤之后、模板结束之前有会移动的命令，Z 重申放不到它们前面（前置条件失败，不输出）。
            throw new WriterPreconditionException("E-TC-005.preextrude_moves", tPosition, outputLayerForIssue, ("layer", (outputLayerForIssue + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }

        if (o.ZAtFirstToolNm is not long zt || zt < need)
        {
            // 文本要点：模板名、层、预测与实际 Z。参数次序同表中条目：layer、predicted、actual（有时）、required。
            Messages.MessageArg layer = ("layer", (outputLayerForIssue + 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
            Messages.MessageArg predicted = ("predicted", (predictedZNm ?? zBefore).ToString(System.Globalization.CultureInfo.InvariantCulture));
            Messages.MessageArg required = ("required", need.ToString(System.Globalization.CultureInfo.InvariantCulture));
            throw o.ZAtFirstToolNm is long actual
                ? new WriterPreconditionException("E-TC-005.z_after", tPosition, outputLayerForIssue, layer, predicted, ("actual", actual.ToString(System.Globalization.CultureInfo.InvariantCulture)), required)
                : new WriterPreconditionException("E-TC-005.z_after_unknown", tPosition, outputLayerForIssue, layer, predicted, required);
        }

        if (zt > _s.PrintableHeightNm)
        {
            throw new WriterPreconditionException("E-TC-004.writer_template", tPosition, outputLayerForIssue, ("z", FormatMm(zt)), ("height", FormatMm(_s.PrintableHeightNm)));
        }

        return o;
    }

    /// <summary>起挤后 Z 重申：换刀模板含 <c>SM_PRINT_PREEXTRUDE_FILAMENT</c> 时写 <c>G1 Z{Z_T}</c>（G90、只含 Z、不带 F），之后 Z = Z_T，X、Y
    /// 仍未知。起挤之后无移动命令的前置条件已在 <see cref="EvaluateChange"/> 中检查。</summary>
    private void ReassertZAfterPreextrude(TemplateOutcome o)
    {
        if (!o.HasPreextrude)
        {
            return;
        }

        long zt = o.ZAtFirstToolNm ?? throw new InvalidOperationException("Z at T unknown after a checked change_filament_gcode");
        _m.ForgetZ();
        if (!_m.TryZ(_buf, zt, null, out int n))
        {
            throw new InvalidOperationException("Z re-assertion after pre-extrusion was not written (S-TC-001 3.4.8)");
        }

        Emit(true, n);
    }

    /// <summary>
    /// P8 兜底：按写出文本逐行累计各耗材的全部 E 增量（M82 / M83 与 G92 E 跟踪，见 <see cref="EAdvanceScan"/>；行的耗材取 <see cref="GcStreamLine.Tool"/>；料架起挤不带 E
    /// 字、不计），第 k 次换出（第 3 步之前）时取 c_k。
    /// Δ_k = c_k − c_{k−1} &lt; r_tc 时：扣掉模板行的 E 后满足 → 不支持 <c>TOOLCHANGE_RETRACT_OVERLAP</c>（退出码 3）；否则 P7t 规划与写出不一致：严格模式（测试 /
    /// CI）内部错误（70），生产出黄色 <c>E-SELFCHECK.retract_overlap</c> 后继续。
    /// </summary>
    private void CheckRetractAdvance()
    {
        if (_job.Plan is not ToolchangePlan plan || _swapOutAt.Count == 0)
        {
            return;
        }

        if (plan.Lane is not null)
        {
            // 分道塔作业照 Core 不判此项（P7t 同样不补、不退回经典塔；红线按原版标准）〔Core LaneIntegration.cpp 无此判定〕。
            return;
        }

        int n = FilamentId.MaxCount;
        var total = new long[n];
        var template = new long[n];
        var cut = new SortedDictionary<int, int>();                  // 行号 → 事件下标
        foreach ((int ev, int line) in _swapOutAt)
        {
            cut[line] = ev;
        }

        var lastC = new long?[n];
        var lastTpl = new long[n];
        GcStream.LineList lines = Stream.Lines;

        // 行所属的耗材：换料模板在写出器切换 _e.Tool 之前整段写入，模板中 T 行及其后的行仍标着旧耗材。
        // 从每个事件的 T 行（_anchors）起、到第一条已标为新耗材的行为止，改记到新耗材。
        var owner = new int[lines.Count];
        for (int j = 0; j < owner.Length; j++)
        {
            owner[j] = lines[j].Tool.Value;
        }

        foreach ((int ev, int anchor) in _anchors)
        {
            int to = plan.Events[ev].To.Value;
            for (int j = anchor; j < owner.Length && lines[j].Tool.Value != to; j++)
            {
                owner[j] = to;
            }
        }

        var scan = new EAdvanceScan();

        // 换刀窗口：从初始换刀起，到最后一次换出的截点为止；窗口内每一行按闭清单检查。
        int windowStart = _initialToolchangeAt ?? int.MaxValue;
        var anchorLines = new HashSet<int>();
        for (int ev = 0; ev < plan.Events.Length; ev++)
        {
            if (_anchors.TryGetValue(ev, out int a))
            {
                windowStart = Math.Min(windowStart, a);
                anchorLines.Add(a);
            }
        }

        int windowEnd = -1;
        foreach (KeyValuePair<int, int> kv in cut)
        {
            windowEnd = Math.Max(windowEnd, kv.Key);
        }

        if (_initialAnchor is int ia)
        {
            anchorLines.Add(ia);
        }

        // 对象片段：EXCLUDE_OBJECT_START … END 内的 E 只计前缀和的最小值。
        bool inObject = false;
        int objectOwner = -1;
        long objectSum = 0, objectMin = 0, objectMax = 0;
        bool objectTemplate = false;                                   // 片段中有模板行：其贡献也记入模板 E（不足时归为模板造成）

        // 按物理头记累计 E 坐标 x（全部 E 增量之和，含片段内外，G92 不影响）与历史峰值 H（全部各点）。
        var headPos = new long[FilamentId.MaxCount];
        var headPeak = new long[FilamentId.MaxCount];
        var headTemplateNeg = new bool[FilamentId.MaxCount];       // 该头出现过负的模板 E：H − x 引起的额外扣减归为模板造成
        long objectX = 0, objectH = 0;
        var heldStarts = new HashSet<int>(Stream.HeldSegmentStarts);
        var heldEnds = new HashSet<int>(Stream.HeldSegmentEnds);
        using SortedDictionary<int, int>.Enumerator next = cut.GetEnumerator();
        bool more = next.MoveNext();
        for (int i = 0; i <= lines.Count; i++)
        {
            while (more && next.Current.Key == i)
            {
                FilamentId f = plan.Events[next.Current.Value].From;
                if (lastC[f.Value] is long prev)
                {
                    long delta = total[f.Value] - prev;
                    long tpl = template[f.Value] - lastTpl[f.Value];
                    long rtc = _s.Filament(f).RetractLengthToolchangeNm;
                    if (delta < rtc && !TowerlessUnprimedVisit(plan, next.Current.Value, f) && !S4SkippedVisit(plan, next.Current.Value, f)
                        && !NoTopUpVisit(plan, next.Current.Value, f))
                    {
                        string detail = FormattableString.Invariant(
                            $"filament {f.Value + 1} advances {delta} nm between tool changes {next.Current.Value + 1} and the previous one (needs {rtc} nm); template E {tpl} nm (S-TC-001 3.4.9)");
                        string msg = TcCodes.ToolchangeRetractOverlap + ": " + detail;
                        if (delta - tpl >= rtc)
                        {
                            throw OverlapUnsupported(FormattableString.Invariant($"T{f.Value} delta={delta} r_tc={rtc}"), detail);
                        }

                        if (Pipeline.Warnings.SelfCheckWarnings.Strict)
                        {
                            throw new InvalidOperationException("P7t planned purge does not cover r_tc: " + msg);
                        }

                        // P7t 下界与写出不一致是内部一致检查，测试 / CI 照旧抛；生产出黄色 E-SELFCHECK.retract_overlap 后继续。
                        // 原版没有此判定；有塔作业不足的来访照原版不补量（P7t 判出时只打 NoTopUp），写出与打了标记时逐字节相同。
                        _issues.Add(new WriterIssue(Pipeline.Warnings.SelfCheckWarnings.SelfCheck.Code, i, -1, Messages.MessageTable.Text("E-SELFCHECK.retract_overlap",
                            ("filament", (f.Value + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)),
                            ("k", (next.Current.Value + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)),
                            ("advance", FormattableString.Invariant($"{delta / 1e6:0.###}")),
                            ("retract", FormattableString.Invariant($"{rtc / 1e6:0.###}")))));
                    }
                }

                lastC[f.Value] = total[f.Value];
                lastTpl[f.Value] = template[f.Value];
                more = next.MoveNext();
            }

            if (i == lines.Count)
            {
                break;
            }

            if (inObject && heldStarts.Contains(i))
            {
                // 无塔换刀留在片段内的一段（照原版）：片段的打印到此为止，按 END 结算；其后到推迟的 END 为止按片段外累计。
                total[objectOwner] += SegmentContribution(objectMin, objectMax, objectSum, objectH, objectX);
                if (objectTemplate)
                {
                    template[objectOwner] += SegmentContribution(objectMin, objectMax, objectSum, objectH, objectX);
                }

                inObject = false;
            }

            if (heldEnds.Contains(i))
            {
                continue; // 推迟的 END：片段已在留段起点结算
            }

            long? step;
            try
            {
                step = scan.Step(lines[i].Text, i >= windowStart && i < windowEnd, anchorLines.Contains(i), owner[i]);
                for (int k = 0; k <= lines[i].SplitAfter; k++)
                {
                    // 拆分的行（风扇重排、压力均衡）：各段的 E 合计为原行的 E；其间的速度行、风扇行不属原行。
                    if (k == lines[i].SplitAfter || GcStreamLine.IsPieceText(lines[i].After[k]))
                    {
                        long? piece = scan.Step(lines[i].After[k], i >= windowStart && i < windowEnd, false, owner[i]);
                        step = step is null && piece is null ? null : (step ?? 0) + (piece ?? 0);
                    }
                }
            }
            catch (UnknownExtrusionStateException ex)
            {
                // fail-closed：E 坐标无法核算 → 无法证明回抽不重叠，判不支持。
                throw OverlapUnsupported("E position unknown", "the net filament advance between tool changes cannot be verified: " + ex.Message + " (S-TC-001 3.4.9)");
            }

            string word = FirstWord(lines[i].Text);
            if (word == "EXCLUDE_OBJECT_START")
            {
                if (inObject)
                {
                    // 固件允许新的 START 直接替换当前对象；先前片段的回抽不能被清零，不猜。
                    throw OverlapUnsupported("nested object segment", "the net filament advance between tool changes cannot be verified: nested EXCLUDE_OBJECT_START (S-TC-001 3.4.9 item 1c)");
                }

                (inObject, objectOwner, objectSum, objectMin, objectMax, objectTemplate) = (true, owner[i], 0, 0, 0, lines[i].Origin == LineOrigin.Template);
                int hs = _s.Head(new FilamentId(owner[i]));
                (objectX, objectH) = (headPos[hs], headPeak[hs]);
                continue;
            }

            if (word == "EXCLUDE_OBJECT_END" && !inObject)
            {
                throw OverlapUnsupported("unpaired object segment", "the net filament advance between tool changes cannot be verified: EXCLUDE_OBJECT_END without START (S-TC-001 3.4.9 item 1c)");
            }

            if (word == "EXCLUDE_OBJECT_END" && inObject)
            {
                // g = min(S_min, S_m − max(S_max, H − x))
                long contribution = SegmentContribution(objectMin, objectMax, objectSum, objectH, objectX);
                long withinSegment = SegmentContribution(objectMin, objectMax, objectSum, long.MinValue / 4, 0);
                total[objectOwner] += contribution;
                if (objectTemplate || lines[i].Origin == LineOrigin.Template)
                {
                    template[objectOwner] += contribution;
                }
                else if (headTemplateNeg[_s.Head(new FilamentId(objectOwner))])
                {
                    template[objectOwner] += contribution - withinSegment;
                }
                inObject = false;
                continue;
            }

            if (inObject && !EAdvanceScan.AllowedInObjectSegment(word))
            {
                throw OverlapUnsupported("macro in object segment", "the net filament advance between tool changes cannot be verified: " + word
                    + " inside an object segment may move E internally (S-TC-001 3.4.9 item 1c)");
            }

            if (step is long e)
            {
                int t = owner[i];
                int h = _s.Head(new FilamentId(t));
                headPos[h] += e;
                headPeak[h] = Math.Max(headPeak[h], headPos[h]);
                headTemplateNeg[h] |= e < 0 && lines[i].Origin == LineOrigin.Template;
                if (inObject)
                {
                    if (t != objectOwner)
                    {
                        throw new InvalidOperationException("tool changed inside an object segment (S-GC-000 3.3.9 item 4)");
                    }

                    objectSum += e;
                    objectTemplate |= lines[i].Origin == LineOrigin.Template;
                    objectMin = Math.Min(objectMin, objectSum);
                    objectMax = Math.Max(objectMax, objectSum);
                    continue;
                }

                total[t] += e;
                if (lines[i].Origin == LineOrigin.Template)
                {
                    template[t] += e;
                }
            }

            if (EAdvanceScan.PreextrusionPeakAboveNm(lines[i].Text) is long above)
            {
                // 片段外的起挤宏（片段内已判不支持）：宏内先挤后抽，峰值 H ← max(H, x + RETRACT_LENGTH)，x 为宏之后的坐标。
                // 不计入时扫描给 null，所以不放在增量分支内。
                int hp = _s.Head(new FilamentId(owner[i]));
                headPeak[hp] = Math.Max(headPeak[hp], headPos[hp] + above);
            }
        }

        if (inObject)
        {
            throw new InvalidOperationException("object segment not closed at the end of the stream");
        }
    }

    /// <summary>
    /// 对象片段的贡献下界 g = min(S_min, S_m − max(S_max, H − x))：S 为片段内 E 前缀和（S₀ = 0），
    /// x 为片段起点处该头的累计 E 坐标，H 为此前该头全部各点累计 E 坐标的历史峰值。
    /// </summary>
    /// <summary>换刀回抽重叠的"不支持"（判定行 <c>TOOLCHANGE_RETRACT_OVERLAP.p8</c>）：值为依据摘要，<c>{detail}</c> 为说明。</summary>
    private static Pipeline.PipelineFailureException OverlapUnsupported(string value, string detail)
    {
        Pipeline.SupportReason reason = Pipeline.SupportReason.Of("config", TcCodes.ToolchangeRetractOverlap, value, "TOOLCHANGE_RETRACT_OVERLAP.p8", ("detail", detail));
        return Pipeline.PipelineFailureException.Unsupported("E-SUP-RUNTIME", reason);
    }

    /// <summary>换出事件 <paramref name="swapOut"/> 结束的这次来访是无塔作业中的来访（换入事件不经塔），或有塔作业里离网格纯支撑层上的换入（<see
    /// cref="ToolchangeEvent.OffGridSupportSwitch"/>）：照原版不判回抽重叠，P7t 同样不补、不判。其余有塔来访照判。</summary>
    private static bool TowerlessUnprimedVisit(ToolchangePlan plan, int swapOut, FilamentId f)
    {
        for (int ev = swapOut - 1; ev >= 0; ev--)
        {
            if (plan.Events[ev].To == f)
            {
                return (plan.Towers.Length == 0 || plan.Events[ev].OffGridSupportSwitch)
                    && plan.Events[ev].Dest != PurgeDest.Tower;   // 料架起挤来访同样不判（照原版不加长）
            }
        }

        return false;
    }

    /// <summary>换出事件 <paramref name="swapOut"/> 结束的这次来访跨过 S4 跳过的塔层（<see
    /// cref="ToolchangePlan.S4SkippedLayers"/>，离网格层与塔稀疏化缺的层不算）：照原版不判回抽重叠，P7t 对这些层同样不扣、不补。整塔时没有跳过的层，照判。</summary>
    private static bool S4SkippedVisit(ToolchangePlan plan, int swapOut, FilamentId f)
    {
        // 稀疏层合并并掉的塔层同口径：原版这些层上不入塔，回抽 / 恢复都在片段内，照原版不判。
        if ((plan.S4SkippedLayers ?? plan.CombinedAwayLayers) is not bool[] skipped)
        {
            return false;
        }

        int hi = plan.Events[swapOut].OutputLayer;
        for (int ev = swapOut - 1; ev >= 0; ev--)
        {
            if (plan.Events[ev].To == f)
            {
                for (int k = plan.Events[ev].OutputLayer + 1; k < hi && k < skipped.Length; k++)
                {
                    if (skipped[k])
                    {
                        return true;
                    }
                }

                return false;
            }
        }

        return false;
    }

    /// <summary>
    /// 换出事件 <paramref name="swapOut"/> 结束的这次来访以照原版不补量的换入开始（<see cref="ToolchangeEvent.NoTopUp"/>：降低冲刷量，有塔作业）：
    /// 照原版不判回抽重叠。P7t 对这次来访同样不补量。
    /// </summary>
    private static bool NoTopUpVisit(ToolchangePlan plan, int swapOut, FilamentId f)
    {
        for (int ev = swapOut - 1; ev >= 0; ev--)
        {
            if (plan.Events[ev].To == f)
            {
                return plan.Events[ev].NoTopUp;
            }
        }

        return false;
    }

    internal static long SegmentContribution(long sMin, long sMax, long sM, long peakH, long x) =>
        Math.Min(sMin, sM - Math.Max(sMax, peakH - x));

    /// <summary>行的命令词（去注释与首尾空白后第一个词，原文大小写）。</summary>
    private static string FirstWord(ReadOnlySpan<byte> text)
    {
        string line = System.Text.Encoding.ASCII.GetString(text);
        int semi = line.IndexOf(';', StringComparison.Ordinal);
        string code = (semi >= 0 ? line[..semi] : line).Trim(' ', '\t', '\r');
        int sp = code.IndexOfAny([' ', '\t']);
        return sp < 0 ? code : code[..sp];
    }

    // ---- 塔 ----

    /// <summary>抬升空移进塔（第 1 步 / 无换刀塔层的收尾段之前）：强制回抽、抬升 ≥ 层顶 + z_hop、落到层顶。</summary>
    /// <summary>进塔绕行点：只在墙缺口打开、P7t 给出避让框时求；否则为空。</summary>
    private Point2[] ApproachWaypoints(Point2 from, Point2 target) =>
        TowerApproach.For(from, target, _job.Plan?.TowerApproach, _s.SharedAreaBed, _job.Objects.Translation);

    /// <returns>是否从塔外进塔（走了抬升空移的分支）；同层同高接续塔段时为 false。</returns>
    /// <param name="towerZ">塔层 Z（<see cref="TowerLayer.ZNm"/>）：跳过稀疏层时为压缩高度，抬升空移仍按层顶，到塔上方后才落下〔Lix GCode.cpp will_go_down〕。</param>
    /// <summary>塔前出口的抬升可推迟到进塔空驶：普通塔、不在塔内、名义层上（非混色槽子层 / Local-Z 遍）。</summary>
    private bool DeferTowerLift() => _job.Plan is { Lane: null } && !_inTower && _subZ is null && _passZ is null;

    /// <summary>进塔空驶的说明〔Lix GCode.cpp "Travel to a Wipe Tower"〕。</summary>
    private const string TowerTravelComment = "Travel to a Wipe Tower";

    /// <param name="liftBaseNm">抬升基准：喷嘴所在的混色槽子层 Z，缺省层顶。</param>
    /// <param name="route">给出时代替 <see cref="ApproachWaypoints"/> 求绕行点（type1 开跳点时绕塔外框）。</param>
    /// <param name="official241">官方 2.4.1 一支：不绕塔，已在塔内也照 travel_to 回抽 → 抬升空驶。</param>
    private bool EnterTower(Point2 target, OutputLayer layer, FilamentSettings fil, long? inTowerFeed = null, long? towerZ = null, long? liftBaseNm = null,
        Func<Point2, Point2, Point2[]>? route = null, bool official241 = false)
    {
        if (official241)
        {
            route ??= static (_, _) => [];
        }

        TaskTranslation t = _job.Objects.Translation;
        NoteNextWipe(t.ToBed(target));
        fil = LiftFil(fil); // 进塔空驶的抬升经 retract_lift_enforce 判定〔Lix 3bd21e04 GCode.cpp travel_to → retract〕；只改 z_hop，回抽量不变
        double travelF = SpeedPlanner.FeedMmPerMin(SpeedPlanner.TravelSpeed(layer.Index == 0, _s));
        long tz = towerZ ?? layer.ZNm;
        long liftBase = liftBaseNm ?? layer.ZNm;
        if (!official241 && _inTower && _m.X is long ix && _m.Y is long iy && _m.Z == tz)
        {
            // 已在塔内（换刀块之后的收尾段）：一行塔 G1 回塔空移。并接空移带 F7200，写在本行上〔Lix：WipeTower2.cpp merge_tcr〕。
            Point2 tb = t.ToBed(target);
            _ = ix;
            _ = iy;
            Emit(_m.TryTower(_buf, tb.X, tb.Y, 0, inTowerFeed is long mf ? Math.Min(mf, (long)travelF) : (long)travelF, positioning: false, bothAxes: false, out int rn), rn);
            return false;
        }

        _travelComment = TowerTravelComment;
        WriteAccel(null, layer.Index == 0);
        RetractInPlace(fil);
        if (_deferredLift is not null)
        {
            // 推迟的出口抬升：照原版进塔空驶斜线抬升（下面的一般分支，抬升自层顶起、终点 Z 不低于层顶）；
            // 这次空驶不会抬升（不在抬升区间、z_hop = 0、Normal 抬升、位置不明、基准不是层顶）时补写原来的纯 Z。
            bool lifts = _m.X is not null && _m.Y is not null && _m.Z is not null && liftBase == layer.ZNm && fil.ZHopNm > 0
                && fil.ZHopType != ZHopType.Normal && TravelPlanner.CanLift(liftBase, fil);
            if (lifts)
            {
                _liftExitEnd = _deferredLift.Value.End;   // 贴边退化为竖直抬升时补登记
                _deferredLift = null;
                _afterExit = false;
            }
            else
            {
                FlushDeferredLift();
            }
        }

        if (_afterExit && _m.X is long ex && _m.Y is long ey && _m.Z is not null)
        {
            // 出口之后：已在出口抬起（或未登记抬升），只走 XY 直线到进带点，再落到层顶；不再斜线 / 螺旋抬升。
            // 出口抬升行写在标记点之前，空驶行的 Z 即抬起高度，抬升断言照旧按写出的行判。
            _afterExit = false;
            Point2 from = t.ToInternal(new Point2(ex, ey));
            _requests.Clear();
            _m.RequireXy(); // 进带点与出口位置重合或只差不到写出精度：仍写一行零距离 XY 空驶（出口次序以 XY 结束）；不重合时本来就写，不改输出

            foreach (Point2 wp in CrossingTowerRoute(true, from, (route ?? ApproachWaypoints)(from, target), target))
            {
                _requests.Add(new MotionRequest(MotionKind.Travel, wp.X, wp.Y, 0, true, false, 0, travelF));
            }

            _requests.Add(new MotionRequest(MotionKind.Travel, target.X, target.Y, 0, true, false, 0, travelF));

            TowerTravelFault?.Invoke(_requests);
            MarkLift();
            if (_m.Z is long zl && zl > long.MinValue)
            {
                _maxZSinceMark = zl;                                     // 出口抬升已把 Z 抬到 zl（纯 Z 行在标记点之前）
            }

            EmitRequests(t);
            AssertWrittenLift(liftBase, fil, "entering the tower");
        }
        else if (_m.X is long x && _m.Y is long y && _m.Z is not null)
        {
            Point2 from = t.ToInternal(new Point2(x, y));
            _requests.Clear();
            TowerApproach.LiftRoute(from, CrossingTowerRoute(true, from, (route ?? ApproachWaypoints)(from, target), target), target, liftBase, fil, travelF, _requests);
            TowerTravelFault?.Invoke(_requests);
            bool moves = _requests.Count > 0;
            MarkLift();
            EmitRequests(t);
            if (moves)
            {
                AssertWrittenLift(liftBase, fil, "entering the tower");
            }
        }
        else
        {
            _ = CrossingTowerRoute(false, target, [], target);         // 位置不明：不规划，只清一次性标志
            Point2 tb = t.ToBed(target);
            if (layer.Index == 0)
            {
                // 首层与 WritePath 同一处：先在当前高度走 XY，回抽且可抬升时再抬到首层 + z_hop，其后落到塔层
                // 〔Lix 3bd21e04 GCode.cpp m_need_change_layer_lift_z；进塔同走 GCode::travel_to〕。
                FilamentSettings flf = LiftFil(fil);
                Emit(_m.TryMove(_buf, tb.X, tb.Y, null, 0, travelF, out int fxy), fxy, _travelComment);
                if (_retracted[_tool.Value] > 0 && flf.ZHopNm > 0 && TravelPlanner.CanLift(layer.ZNm, flf) && _m.Z != layer.ZNm + flf.ZHopNm)
                {
                    Emit(_m.TryZ(_buf, layer.ZNm + flf.ZHopNm, null, out int fz), fz, _travelComment);
                }
            }
            else
            {
                long safeZ = layer.ZNm + Math.Max(fil.ZHopNm, 0);
                if (_m.Z is not long zNow || zNow < safeZ)
                {
                    Emit(_m.TryZ(_buf, safeZ, travelF, out int sz), sz, _travelComment);
                }

                Emit(_m.TryMove(_buf, tb.X, tb.Y, null, 0, travelF, out int tn), tn, _travelComment);
            }
        }

        if (_m.Z != tz && tz < layer.ZNm)
        {
            // 压缩塔层（照原版 will_go_down〔Lix 3bd21e04 GCode.cpp〕）：进塔空驶之后先恢复回抽，再回抽、
            // travel_to_z 落到塔层（带空驶 Z 速度），其后的恢复回抽照旧。
            DeretractCurrent(fil);
            RetractInPlace(fil);
            double downFeed = SpeedPlanner.FeedMmPerMin(_s.TravelSpeedZ > 0 ? _s.TravelSpeedZ : SpeedPlanner.TravelSpeed(false, _s));
            Emit(_m.TryZ(_buf, tz, downFeed, out int dn), dn, "Travel down to the last wipe tower layer.");
        }
        else if (_m.Z != tz)
        {
            Emit(_m.TryZ(_buf, tz, null, out int zn), zn, TravelPlanner.RestoreZComment);
        }

        _travelComment = null;
        return true;
    }

    /// <summary>塔段之后回到层顶：跳过稀疏层时塔层低于层顶，最后一个塔步骤之后回抽 → 纯 Z 回到层顶 → 恢复回抽〔Lix GCode.cpp〕。塔层 Z 等于层顶时不写任何行。回层顶后不再沿塔擦嘴（原版只在不回层顶时准备塔擦嘴路径），离塔改为原地回抽。</summary>
    private void RaiseFromTower(OutputLayer layer)
    {
        if (!_inTower || _m.Z is not long z || z >= layer.ZNm || z == _subZ)
        {
            return;   // 混色槽子层 Z 的塔段（_subZ）照原版不回层顶，离塔时从该 Z 抬升
        }

        FilamentSettings fil = _s.Filament(_tool);
        bool wasRetracted = _retracted[_tool.Value] > 0;
        RetractInPlace(fil);
        Emit(_m.TryZ(_buf, layer.ZNm, null, out int zn), zn, "Travel back up to the topmost object layer.");
        _towerExit = null;
        if (!wasRetracted)
        {
            DeretractCurrent(fil);
        }
    }

    /// <summary>
    /// 换刀进塔前喷嘴所在的混色槽子层 Z：原版有塔换刀不给 z（-1）时按当前 Z 写冲刷〔Lix 3bd21e04 GCode.cpp〕；
    /// 跳过稀疏层时原版给塔自己的 Z，塔层低于层顶（压缩）时同理，都不取子层 Z。不在子层 Z 上时为 null。
    /// </summary>
    private long? TowerSubZ(TowerLayer tl, OutputLayer layer) =>
        _subZ is long z && !_job.Plan!.SparseLayersSkipped && tl.ZNm == layer.ZNm && z < layer.ZNm ? z : null;

    private void DeretractCurrent(FilamentSettings fil)
    {
        MotionRequest? d = TravelPlanner.Deretract(_retracted[_tool.Value], _restartExtraOnce ?? fil.RetractRestartExtraNm, fil.DeretractSpeed);
        _restartExtraOnce = null;
        _retracted[_tool.Value] = 0;
        if (d is MotionRequest dr)
        {
            _requests.Clear();
            _requests.Add(dr);
            EmitRequests(_job.Objects.Translation);
        }
    }

    /// <summary>
    /// 仅供测试的故障注入：在进塔 / 离塔空移请求写出之前改写它们（例如去掉抬升），
    /// 用来证明写出侧的抬升断言确实在起作用。生产代码不设置。
    /// </summary>
    internal Action<List<MotionRequest>>? TowerTravelFault { get; set; }

    private void MarkLift() => _maxZSinceMark = long.MinValue;

    /// <summary>
    /// 抬升高度断言：检查实际写出的行。自 <see cref="MarkLift"/> 起写出的运动行中，最高 Z ≥ 层顶 + z_hop
    /// （z_hop = 0 或配置不允许抬升时为层顶）。只计本段写出的行，不计进入前的当前 Z。违反为内部错误。
    /// </summary>
    private void AssertWrittenLift(long layerTopNm, FilamentSettings fil, string what)
    {
        long hop = TravelPlanner.CanLift(layerTopNm, fil) ? Math.Max(fil.ZHopNm, 0) : 0;
        CheckLift(_maxZSinceMark, layerTopNm, hop, what);
    }

    /// <summary>抬升断言的判定本身（测试直接调用以覆盖负例）。</summary>
    internal static void CheckLift(long writtenMaxZNm, long layerTopNm, long hopNm, string what)
    {
        if (writtenMaxZNm < layerTopNm + hopNm)
        {
            throw new InvalidOperationException("travel " + what + " stays below layer top + z_hop (S-TC-001 3.10.2 rule 2)");
        }
    }

    private void WriteTowerHeader(TowerLayer tl, long widthNm)
    {
        _e.Line("layer.height", GcEmitter.A("h", tl.ThicknessNm));
        _e.Line("role.type", GcEmitter.A("role", "Prime tower"));
        _e.Line("role.width", GcEmitter.A("w", widthNm));
        _lastRole = ExtrusionRole.PrimeTower;
        _lastWidth = widthNm;
        _lastHeight = tl.ThicknessNm;
        _inTower = true;
    }

    /// <summary>塔内运动项：挤出与空移为塔 G1，只含 E 的回抽 / 回填为 <c>move.tower_e</c>。挤出量 k = <see
    /// cref="ExtrusionMath.FlowFactor"/>(PrimeTower)（不乘耗材流量比），按 10⁻⁴ mm 累加写出。返回本组中 XY 挤出移动写出的 E 合计（nm）。</summary>
    /// <summary>塔 G1 空位个数按生成器坐标数（原版在后处理旋转之前数记号）：塔旋转时把精确点反旋回旋转前的坐标，只用于比较哪根轴动了，写出的坐标不变。</summary>
    private Point2 TowerGeneratorPoint(Point2 p) =>
        _job.Plan!.Towers is [var tower, ..] && !tower.Rotation.IsIdentity ? new ToolChange.TowerRotation(tower.Rotation.Pivot, -tower.Rotation.Degrees).Apply(p) : p;

    /// <summary>一条塔墙圆弧〔Lix WipeTower2.cpp extrude_arc_explicit：e = 弧长 × 每毫米挤出量，逐行独立取整；I J = 圆心 − 当前点〕：写出后终点与当前写出位置相同时不写圆弧、返回假（原版此时写出不带
    /// X Y 的 G2 / G3，固件当作整圆；本库改由调用方按链上各点写直线，零长段并入下一行）。此前跳过的塔挤出量并入本行。</summary>
    private bool TryTowerArc(in ArcSegment arc, Point2 end, Point2 exactEnd, ExtrusionPath p, FilamentSettings fil, double k, long? feed, TaskTranslation t, ref long written)
    {
        Point2 eb = t.ToBed(end);
        if (!_m.WouldWriteXy(eb.X, eb.Y))
        {
            return false;
        }

        long eNm = ExtrusionMath.FilamentLengthNmOfMm(arc.Length / 1e6, p.WidthNm, p.HeightNm, fil, k) + _towerSkippedNm;
        _towerSkippedNm = 0;
        long units = _acc.AdvanceIndependent(_tool.Value, eNm, _towerUnitNm);
        written += units * _towerUnitNm;
        _towerELines++;
        Point2 exactBed = t.ToBed(TowerGeneratorPoint(exactEnd));
        Emit(_m.TryTowerArc(_buf, eb.X, eb.Y, arc.Center.X - arc.StartPoint.X, arc.Center.Y - arc.StartPoint.Y, units, feed, arc.Direction == ArcDirection.Ccw, out int an, exactBed), an, arc.Length);
        return true;
    }

    private long WriteTowerItems(ReadOnlySpan<TowerItem> items, OutputLayer layer, FilamentSettings fil, long widthAfterExtrusions = 0,
        (string Ram, string Restore)? rammingPa = null, bool rammingMarkers = false)
    {
        TaskTranslation t = _job.Objects.Translation;
        long written = 0;
        int firstExtrude = -1;
        int lastExtrude = -1;
        for (int i = 0; i < items.Length; i++)
        {
            if (items[i].Kind == TowerItemKind.Extrude)
            {
                firstExtrude = firstExtrude < 0 ? i : firstExtrude;
                lastExtrude = i;
            }
        }

        if (widthAfterExtrusions > 0 && lastExtrude < 0)
        {
            // 无卸料挤出：原版照样在移到冲刷首行之前写回换出头线宽〔Lix 3bd21e04 GCode/WipeTower2.cpp〕。
            _e.Line("role.width", GcEmitter.A("w", widthAfterExtrusions));
            _lastWidth = widthAfterExtrusions;
        }

        if (rammingMarkers && lastExtrude < 0)
        {
            // 无卸料挤出：原版不出卸料行，注释紧接卸料之后、移到冲刷首行之前〔Lix 3bd21e04 GCode/WipeTower2.cpp〕。
            RammingMarkers();
        }

        for (int idx = 0; idx < items.Length; idx++)
        {
            TowerItem item = items[idx];
            if (rammingPa is { } ramStart && idx == firstExtrude)
            {
                // 卸料：移到卸料起点之后、第一条挤出之前改用卸料压力提前〔Lix 3bd21e04 GCode/WipeTower2.cpp〕。
                _e.Line("pa.tower", GcEmitter.A("pa", ramStart.Ram));
            }

            if (lastExtrude >= 0 && idx == lastExtrude + 1)
            {
                if (widthAfterExtrusions > 0)
                {
                    _e.Line("role.width", GcEmitter.A("w", widthAfterExtrusions));
                    _lastWidth = widthAfterExtrusions;
                }

                if (rammingMarkers)
                {
                    RammingMarkers();
                }

                if (rammingPa is { } ramEnd)
                {
                    // 卸料末恢复换出耗材的压力提前，在线宽行之后〔Lix 3bd21e04 GCode/WipeTower2.cpp〕。
                    _e.Line("pa.tower", GcEmitter.A("pa", ramEnd.Restore));
                }
            }

            switch (item.Kind)
            {
                case TowerItemKind.Extrude when item.ENm > 0:
                {
                    // 显式 E 的一段（接口层预挤出〔Lix：WipeTower2.cpp extrude_explicit〕）：不写线宽注释，E 取项给出的量。
                    Point2 eb = t.ToBed(item.Path!.Points[1]);
                    _towerSkippedNm = 0;
                    long units = _acc.AdvanceIndependent(_tool.Value, item.ENm, _towerUnitNm);
                    written += units * _towerUnitNm;
                    _towerELines++;
                    Emit(_m.TryTower(_buf, eb.X, eb.Y, units, item.FeedMmPerMin, positioning: false, bothAxes: false, out int xn, t.ToBed(TowerGeneratorPoint((item.ExactPath ?? item.Path).Points[1])), EOnlySource.TowerPreExtrude), xn);   // 生成器点按吸附前的精确点（同普通塔挤出）
                    _hMax = Math.Max(_hMax, layer.ZNm);
                    break;
                }

                case TowerItemKind.Extrude:
                {
                    ExtrusionPath p = item.Path!;
                    // 冲刷行线宽注释为 w × f（原版 change_analyzer_line_width(w · m_extra_flow)）。
                    long shownWidth = _towerShownWidth ?? (item.FlowScale == 1.0 ? p.WidthNm : (long)Math.Floor((p.WidthNm * item.FlowScale) + 0.5));
                    if (shownWidth != _lastWidth)
                    {
                        _e.Line("role.width", GcEmitter.A("w", shownWidth));
                        _lastWidth = shownWidth;
                    }

                    ReadOnlySpan<Point2> pts = p.Points;
                    Point2 s0 = t.ToBed(pts[0]);
                    if (_m.X != s0.X || _m.Y != s0.Y)
                    {
                        // 段与段之间（空格区 → 墙等）P7t 不另给空移：写一行塔 G1 空移，两端都是塔内的点（P7t 断言塔内运动不越出外轮廓）。
                        // 不写 F、沿用当前 F〔Lix：travel 不给 f〕；当前 F 未知时写空移 F。
                        long? jf = InheritCapped((long)SpeedPlanner.FeedMmPerMin(_s.TravelSpeed));
                        Emit(_m.TryTower(_buf, s0.X, s0.Y, 0, jf, positioning: false, bothAxes: false, out int jn), jn);
                    }

                    long? segFeed = item.FeedMmPerMin;
                    if (item.SeparateFeed)
                    {
                        // 卸料：F 变化时单独一行 G1 F，挤出行不带 F〔Lix：WipeTowerWriter2::ram〕。
                        Emit(_m.TryFeed(_buf, item.FeedMmPerMin, out int sfn), sfn);
                        segFeed = null;
                    }

                    double k = ExtrusionMath.FlowFactor(ExtrusionRole.PrimeTower, p.FirstLayer, fil, _job.Settings) * item.FlowScale; // 塔取全局设置；首层不乘首层系数（type2 塔）
                    int n = pts.Length + (p.Closed ? 1 : 0);
                    ReadOnlySpan<Point2> ePts = (item.ExactPath ?? p).Points;   // E 按吸附前的精确点求
                    PathArcs? arcs = (item.ExactPath ?? p).Arcs;                 // 塔墙圆弧按精确点查链
                    for (int i = 1; i < n; i++)
                    {
                        if (arcs is not null && arcs.TryMatch(ePts, p.Closed, i - 1, out ArcSegment arc, out int arcEnd)
                            && TryTowerArc(arc, pts[arcEnd % pts.Length], ePts[arcEnd % ePts.Length], p, fil, k, segFeed, t, ref written))
                        {
                            i = arcEnd;
                            continue;
                        }

                        Point2 b = pts[i % pts.Length];
                        long eNm = ExtrusionMath.FilamentLengthNm(ePts[i - 1], ePts[i % ePts.Length], p.WidthNm, p.HeightNm, fil, k) + _towerSkippedNm;
                        Point2 bb = t.ToBed(b);
                        Point2 exactBed = t.ToBed(TowerGeneratorPoint(ePts[i % ePts.Length]));
                        if (!_m.WouldWriteXy(bb.X, bb.Y))
                        {
                            _m.NoteTowerPoint(bb, exactBed);
                            // 写出后 XY 不变的塔挤出段（原始点不同、按写出精度量化后相同）：与物体路径同一规则（WritePath）——
                            // 不写这一行，E 计入 C，由下一条带 XY 的塔行一并写出；否则 TryTower 只剩正向 E，触发只含 E 断言。
                            // WriteGrid.Written 按同一规则去掉该点，P7c 与 W-1 看到的就是写出的折线。
                            _towerSkippedNm = eNm;   // 跨路径、跨项并入下一条带 XY 的塔挤出行
                            continue;
                        }

                        // 塔挤出行逐行独立取整，不结转（原版每行按本行 E 写〔Lix：WipeTower2.cpp set_format_E〕）。
                        _towerSkippedNm = 0;
                        long units = _acc.AdvanceIndependent(_tool.Value, eNm, _towerUnitNm);
                        written += units * _towerUnitNm;
                        _towerELines++;
                        Emit(_m.TryTower(_buf, bb.X, bb.Y, units, segFeed, positioning: false, bothAxes: false, out int ln, exactBed), ln);
                    }

                    _hMax = Math.Max(_hMax, layer.ZNm);
                    break;
                }

                case TowerItemKind.Travel:
                    foreach (Point2 q in item.Travel)
                    {
                        Point2 qb = t.ToBed(q);
                        long? tf = item.InheritFeed ? InheritCapped(item.FeedMmPerMin) : item.FeedMmPerMin;
                        Emit(_m.TryTower(_buf, qb.X, qb.Y, 0, tf, positioning: item.Family == TowerMotionFamily.FirstPositioning, bothAxes: false, out int ln), ln);
                    }

                    break;
                case TowerItemKind.Retract:
                case TowerItemKind.Deretract:
                {
                    long eNm = item.Kind == TowerItemKind.Retract ? -item.ENm : item.ENm;
                    long units = _acc.AdvanceIndependent(_tool.Value, eNm, _towerUnitNm);
                    EOnlySource source = item.Kind == TowerItemKind.Retract ? EOnlySource.TowerRetract : item.ExplicitE ? EOnlySource.TowerPreExtrude : EOnlySource.TowerDeretract;
                    Emit(_m.TryTowerE(_buf, units, item.FeedMmPerMin, source, out int ln), ln);
                    break;
                }

                default:
                    throw new InvalidOperationException("unknown tower item");
            }
        }

        if (widthAfterExtrusions > 0 && lastExtrude >= 0 && lastExtrude == items.Length - 1)
        {
            _e.Line("role.width", GcEmitter.A("w", widthAfterExtrusions));
            _lastWidth = widthAfterExtrusions;
        }

        if (rammingMarkers && lastExtrude >= 0 && lastExtrude == items.Length - 1)
        {
            RammingMarkers();
        }

        if (rammingPa is { } ramLast && lastExtrude >= 0 && lastExtrude == items.Length - 1)
        {
            _e.Line("pa.tower", GcEmitter.A("pa", ramLast.Restore));
        }

        return written;
    }

    /// <summary>
    /// <c>enable_filament_ramming</c> 开时卸料末的两行注释：卸料后的线宽行之后、恢复压力提前之前。
    /// 两行之间原版只有单头多料的冷却管回抽 / 冷却 / 停放，本引擎不支持单头多料，故两行相邻〔Lix 3bd21e04 GCode/WipeTower2.cpp〕。
    /// </summary>
    private void RammingMarkers()
    {
        _e.Line("tower.ramming_start");
        _e.Line("tower.ramming_end");
    }

    /// <summary>卸料 / 冲刷写出量断言（只计 XY 挤出移动）：写出 E ≥ 需求量（冲刷不足会串色），且与 P7t 计划 E 相差不超过一个塔 E 单位 u_t；塔挤出行逐行独立取整，两条判定各放宽 本组行数 × u_t/2。违反为内部错误。</summary>
    private void AssertVolume(long writtenNm, long requiredNm, long plannedNm, string what, ToolchangeEvent evt) =>
        CheckVolume(writtenNm, requiredNm, plannedNm, _towerUnitNm, what, evt.K, _towerELines);

    /// <summary>本组（卸料或冲刷）写出的塔挤出行数（逐行取整的累计差上界用）。</summary>
    private int _towerELines;

    /// <summary>写出后 XY 不变而跳过的塔挤出量（nm）：并入下一条带 XY 的塔挤出行；塔段结束时仍有剩余就交回累计（照原先的结转口径）。</summary>
    private long _towerSkippedNm;

    /// <summary>卸料 / 冲刷写出量判定本身（E 域，nm；测试直接调用以覆盖两条失败分支）。<paramref name="lines"/> 为逐行独立取整的行数。</summary>
    internal static void CheckVolume(long writtenNm, long requiredNm, long plannedNm, long unitNm, string what, int k, int lines = 0)
    {
        long slack = lines * (unitNm / 2);
        if (writtenNm < requiredNm - slack)
        {
            throw new InvalidOperationException(what + " of toolchange #" + k + " wrote " + writtenNm + " nm of filament, required at least " + requiredNm + " nm");
        }

        if (Math.Abs(writtenNm - plannedNm) > unitNm + slack)
        {
            throw new InvalidOperationException(what + " of toolchange #" + k + " wrote " + writtenNm + " nm of filament, planned " + plannedNm + " nm (more than u_t apart)");
        }
    }

    /// <summary>带顶截停的冲刷写出量判定：写出与计划相差超过 u_t + 行数 × u_t/2 为内部错误（<see cref="CheckVolume"/> 第二条）；写出少于要求 − 行数 × u_t/2 时不抛，返回
    /// <c>E-SELFCHECK.purge_short</c> 的消息，否则返回 null。</summary>
    internal static Messages.MessageText? CheckTopStoppedWipe(long writtenNm, long requiredNm, long plannedNm, long unitNm, int k, int lines, Int128 requiredNm3, string what = "wipe",
        string code = "E-SELFCHECK.purge_short")
    {
        long slack = lines * (unitNm / 2);
        if (Math.Abs(writtenNm - plannedNm) > unitNm + slack)
        {
            throw new InvalidOperationException(what + " of toolchange #" + k + " wrote " + writtenNm + " nm of filament, planned " + plannedNm + " nm (more than u_t apart)");
        }

        if (writtenNm >= requiredNm - slack || requiredNm <= 0)
        {
            return null;
        }

        double writtenMm3 = (double)requiredNm3 / 1e18 * writtenNm / requiredNm;
        double pct = (requiredNm - writtenNm) * 100.0 / requiredNm;
        // 卸料截停（官方 2.4.1 生成器）由调用方给 E-SELFCHECK.unload_short；缺省照旧。
        return Messages.MessageTable.Text(code,
            ("k", k.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            ("written", FormattableString.Invariant($"{writtenMm3:0.##}")),
            ("pct", FormattableString.Invariant($"{pct:0.#}")));
    }

    /// <summary>写塔项，<paramref name="regions"/>（成对的 [起, 止) 下标）之内的项包在空格区标记之间（同收尾段的标记行）。</summary>
    private void WriteMarkedTowerItems(ReadOnlySpan<TowerItem> items, int[] regions, OutputLayer layer, FilamentSettings fil, int q)
    {
        int pos = 0;
        for (int i = 0; i + 1 < regions.Length; i += 2)
        {
            WriteTowerItems(items[pos..regions[i]], layer, fil);
            _e.Line("tower.rule20");
            _e.Line("tower.empty_start");
            _e.Line("tower.layer_no", GcEmitter.A("k", q));
            WriteTowerItems(items[regions[i]..regions[i + 1]], layer, fil);
            _e.Line("tower.empty_end");
            _e.Line("tower.rule18");
            pos = regions[i + 1];
        }

        WriteTowerItems(items[pos..], layer, fil);
    }

    private void WriteTowerClosure(TowerLayer tl, OutputLayer layer)
    {
        if (tl.ClosureFilament != _tool)
        {
            throw new InvalidOperationException("tower closure filament differs from the current tool");
        }

        CheckOutsideObject(_openSegment is not null, _segmentStopWritten, "tower segment");

        bool afterObject = _openSegment is not null;
        // 官方 2.4.1 一支：紧接对象片段时进塔空驶的加速度行在零件出口回抽（含擦嘴）之后、EXCLUDE_OBJECT_END 之前（原版 travel_to 开头写）；
        // 其余照旧在出口回抽之前。
        bool accelAfterRetract = Official241Tower && afterObject && !_inTower;
        bool accelWritten = false;
        if (!_inTower && !accelAfterRetract)
        {
            WriteAccel(null, layer.Index == 0);
        }

        long liftBase = _subZ ?? _passZ ?? layer.ZNm;   // Local-Z 遍：照原版从遍的 Z 抬升进塔
        if (accelAfterRetract)
        {
            _exitBeforeEnd = () =>
            {
                WriteAccel(null, layer.Index == 0);
                accelWritten = true;
            };
        }

        try
        {
            ExitSegment(ExitKind.Forced, liftBase, null, null, deferLift: DeferTowerLift());
        }
        finally
        {
            _exitBeforeEnd = null;
        }

        if (accelAfterRetract && !accelWritten)
        {
            WriteAccel(null, layer.Index == 0);
        }
        Stream.MarkTowerBlockStart();                                  // 塔段起点：出口断言 (ii) 的尾段到此为止
        FilamentSettings fil = _s.Filament(_tool);
        Point2? first = FirstPoint(tl.SparseGrid) ?? FirstPoint(tl.Walls) ?? FirstPoint(tl.Brim);
        if (first is null)
        {
            return;
        }

        // 官方 2.4.1 一支：墙从收尾段起点起的收尾段先到起点（set_initial_position；并在换刀段 / 块填充之后时是 merge_tcr 的
        // G1 X Y F7200〔WipeTower2.cpp〕，收尾段先行时是 append_tcr2 的进塔空移〔GCode.cpp〕），段头之后才空移到墙的起点。
        bool official = Official241Tower;
        Point2? mergeStart = official ? tl.MergeStart241 : null;
        if (mergeStart is Point2 ms241)
        {
            first = ms241;
        }

        // 混色槽子层：紧接在子层 Z 的换刀块之后（仍在塔内、同一 Z）时收尾段照原版在该 Z 打〔Lix 3bd21e04 GCode.cpp〕。
        long? subZ = _inTower && TowerSubZ(tl, layer) is long sz && _m.Z == sz ? sz : null;
        _subZ = subZ;
        _passZ = null;

        // 换刀块之后的并接空移（P7t 给的第一项、显式 F 的空移）：F 写在回塔这一行上，块内同一点的空移随之省去。
        long? mergeFeed = mergeStart is not null ? MergeTravelFeed241
            : tl.SparseGrid.Length > 0 && tl.SparseGrid[0].Kind == TowerItemKind.Travel && !tl.SparseGrid[0].InheritFeed
            ? tl.SparseGrid[0].FeedMmPerMin : null;
        // 官方 2.4.1 一支：收尾段先行时不绕塔（append_tcr2 直去）；紧接对象片段出口时照 retract() 的缺省普通抬升（is_finish_first）。
        // 换层之后（不紧接对象片段）原版的抬升是换层回抽强制的螺旋（z_hop_types 为 Auto 时，GCode.cpp），螺旋一律写 G3。
        FilamentSettings enterFil = official ? (afterObject ? NormalFor241(fil) : SpiralFor241(fil)) : fil;
        _forceArcSpiral = official && !afterObject;
        bool entered;
        try
        {
            entered = EnterTower(first.Value, layer, enterFil, mergeFeed, subZ ?? tl.ZNm, liftBase, route: official ? static (_, _) => [] : null);
        }
        finally
        {
            _forceArcSpiral = false;
        }

        if (entered)
        {
            DeretractCurrent(fil);
        }

        WriteTowerHeader(tl, tl.ClosureWidthNm);
        _e.Line("tower.start");
        // 块内首条塔 G1 写全 X、Y：原版后处理的上一位置初值为 (−1000.1, −1000.1)，每个塔块的第一条 G1 两轴都写〔Lix 3bd21e04 GCode.cpp
        // post_process_wipe_tower_moves〕；换刀块的首条定位已按此写（bothAxes）。
        // 并接在换刀块之后（未另行进塔）时原版是同一个塔块〔RC1 WipeTower.cpp merge_tcr〕，上一位置沿用换刀块的末点，块首同点空移不写。
        if (entered)
        {
            _m.RequireXy();
        }

        _m.NoteTowerPoint(_job.Objects.Translation.ToBed(first.Value), null);
        // 外框与空移在标记之前，框内线 / 实心行在两行标记之间；没有框内线时不写标记（照原版 finish_layer）。
        int marker = tl.SparseMarkerIndex;
        if (official && tl.FillsAfterWall241)
        {
            // 块填充并在收尾段之后（merge_tcr(finish_layer_tcr, 块填充)）：先墙与 brim、收尾段的 WIPE_TOWER_END，再逐段写块填充。
            WriteTowerItems(tl.Walls, layer, fil);
            if (tl.Brim.Length > 0)
            {
                _e.Line("tower.brim_start");
                WriteTowerItems(tl.Brim, layer, fil);
                _e.Line("tower.brim_end");
            }

            _e.Line("tower.end");
            WritePieces241(tl.SparseGrid, tl.SparseRegions ?? [], tl.SparsePieces241, tl, layer, fil, tl.ClosureWidthNm, skipFirstTravel: false, null);
            SetTowerExit(ToolchangePlanner.FillExitWipe(tl.SparseGrid), tl.SparseGrid);
            LeaveTowerBlock(tl);
            return;
        }

        if (tl.SparseRegions is { } regions)
        {
            WriteMarkedTowerItems(tl.SparseGrid, regions, layer, fil, tl.Q);   // 分块：每块一段空格区
        }
        else if (marker < 0)
        {
            WriteTowerItems(tl.SparseGrid, layer, fil);
        }
        else
        {
            WriteTowerItems(tl.SparseGrid[..marker], layer, fil);
            _e.Line("tower.rule20");
            _e.Line("tower.empty_start");
            _e.Line("tower.layer_no", GcEmitter.A("k", tl.Q));
            WriteTowerItems(tl.SparseGrid[marker..], layer, fil);
            _e.Line("tower.empty_end");
            _e.Line("tower.rule18");
        }

        WriteTowerItems(tl.Walls, layer, fil);
        if (tl.Brim.Length > 0)
        {
            _e.Line("tower.brim_start");
            WriteTowerItems(tl.Brim, layer, fil);
            _e.Line("tower.brim_end");
        }

        _e.Line("tower.end");
        SetTowerExit(TowerExitWipe.ForClosure(tl), tl.Brim.Length > 0 ? tl.Brim : tl.Walls);
        LeaveTowerBlock(tl);
    }

    /// <summary>沿用当前 F 的空移：当前 F 已知且不高于空移 F <paramref name="travelF"/> 时不写 F（返回 null），否则写 <paramref
    /// name="travelF"/>。这样塔内空移不会比空移速度设置更快（原版沿用的挤出 F 可能快于空移设置，本引擎不照做，登记为已知差异）。</summary>
    private long? InheritCapped(long travelF) => _m.FeedValue is double f && f <= travelF ? null : travelF;

    /// <summary>登记刚结束的塔段的离塔擦嘴路径与该段最后一条挤出的 F（v_w 的兜底来源）。</summary>
    private void SetTowerExit(Point2[] path, ReadOnlySpan<TowerItem> items)
    {
        _towerExit = path;
        // 官方 2.4.1 一支：此前没有对象挤出时原版的擦嘴速度是写出器构造时的缺省 F3600（写出器不跟踪塔段文字），不是塔的最后一个速度。
        _towerExitTowerFeed = Official241Tower ? WriterDefaultFeed241 : LastExtrudeFeed(items);
    }

    internal static int LastExtrudeFeed(ReadOnlySpan<TowerItem> items)
    {
        for (int i = items.Length - 1; i >= 0; i--)
        {
            if (items[i].Kind == TowerItemKind.Extrude)
            {
                return items[i].FeedMmPerMin;
            }
        }

        return 0;
    }

    private void LeaveTowerBlock(TowerLayer tl)
    {
        _ = tl;
        if (_towerSkippedNm != 0)
        {
            _acc.Add(_tool.Value, _towerSkippedNm);   // 塔段末仍未写出的跳过量交回累计，由此后的行写出（不丢量）
            _towerSkippedNm = 0;
        }

        _lastPath = null;                                                // 塔路径不作擦嘴路径
        _lastRole = ExtrusionRole.PrimeTower;
        _inTower = true;
        CrossingAfterTower();
    }

    internal static Point2? FirstPoint(ReadOnlySpan<TowerItem> items)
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

    /// <summary>末层空 CP 块：不挤出、不换刀；空移每行带 F30000。</summary>
    private void WriteFinalCp(FinalCpBlock cp, OutputLayer last)
    {
        if (_liftAfterHeaderOnly)
        {
            // 末层什么都不打：出口已在层头写过、改 Z 还没写；先补纯 Z 到末层层顶 + h，其后的出口之后空移才在安全高度。
            LiftAfterHeaderOnly(last.ZNm, _s.Filament(_tool), forced: true);
            _liftAfterHeaderOnly = false;
        }

        ExitSegment(ExitKind.Forced, last.ZNm, null, null);
        Stream.MarkTowerBlockStart();
        FilamentSettings fil = _s.Filament(_tool);
        TaskTranslation t = _job.Objects.Translation;
        double travelF = SpeedPlanner.FeedMmPerMin(_s.TravelSpeed);
        RetractInPlace(fil);

        _lastAccel = -1;
        WriteAccel(null, false);
        bool afterExit = _afterExit;
        _afterExit = false;
        if (_m.X is long x && _m.Y is long y && _m.Z is not null)
        {
            _requests.Clear();
            Point2 cpFrom = t.ToInternal(new Point2(x, y));
            Point2[] route = CrossingTowerRoute(true, cpFrom, ApproachWaypoints(cpFrom, cp.Start), cp.Start);   // 进塔绕行（原版末层空 CP 块同样绕行）
            if (afterExit)
            {
                // 出口之后：已在出口抬起，只走 XY 直线；落 Z 由其后的 G1 Z{H + h} 写。
                foreach (Point2 wp in route)
                {
                    _requests.Add(new MotionRequest(MotionKind.Travel, wp.X, wp.Y, 0, true, false, 0, travelF));
                }

                _requests.Add(new MotionRequest(MotionKind.Travel, cp.Start.X, cp.Start.Y, 0, true, false, 0, travelF));
            }
            else
            {
                TowerApproach.LiftRoute(cpFrom, route, cp.Start, last.ZNm, LiftFil(fil), travelF, _requests);   // 抬升经 retract_lift_enforce
            }


            // 只丢掉最后一个落 Z（由 G1 Z{H + h} 取代）；抬升与空移照写，每条运动行都带 F。
            if (_requests.Count > 0 && _requests[^1].Kind == MotionKind.ZMove)
            {
                _requests.RemoveAt(_requests.Count - 1);
            }

            bool moves = _requests.Count > 0;
            if (_s.EnableArcFitting)
            {
                TravelPlanner.ArcSpirals(_requests);
            }

            FitLiftToBed(_requests, t);
            MarkLift();
            if (afterExit && _m.Z is long zl)
            {
                _maxZSinceMark = zl;                                     // 出口抬升行在标记点之前
            }

            foreach (MotionRequest r in _requests)
            {
                _m.ForgetFeedText();
                switch (r.Kind)
                {
                    case MotionKind.Feed:
                        Emit(_m.TryFeed(_buf, travelF, out int fn), fn, r.Comment);
                        break;
                    case MotionKind.ZMove:
                        Emit(_m.TryZ(_buf, r.Z, travelF, out int zn0), zn0, r.Comment ?? TowerTravelComment);
                        break;
                    case MotionKind.Travel:
                    case MotionKind.LiftTravel:
                    case MotionKind.TravelRestZ:
                    {
                        Point2 tb = t.ToBed(new Point2(r.X, r.Y));
                        Emit(_m.TryMove(_buf, tb.X, tb.Y, r.HasZ ? r.Z : null, 0, travelF, r.Kind == MotionKind.TravelRestZ, out int tn), tn, r.Kind == MotionKind.LiftTravel ? null : r.Comment ?? TowerTravelComment);
                        break;
                    }

                    case MotionKind.LiftArc:
                        EmitLiftArc(r, travelF); // 每条运动行都带 F（同上）
                        break;

                    default:
                        throw new InvalidOperationException("unexpected request in the final CP travel");
                }
            }

            _requests.Clear();
            if (moves)
            {
                AssertWrittenLift(last.ZNm, LiftFil(fil), "to the final CP block");
            }
        }
        else
        {
            throw new InvalidOperationException("position must be known before the final CP block");
        }

        _m.ForgetFeedText();
        Emit(_m.TryZ(_buf, cp.ZNm, travelF, out int zn), zn);
        DeretractCurrent(fil);

        long h = cp.ZNm - last.ZNm;
        _e.Line("layer.height", GcEmitter.A("h", h));
        _e.Line("role.type", GcEmitter.A("role", "Prime tower"));
        _e.Line("role.width", GcEmitter.A("w", cp.LineWidthNm));
        _e.Line("tower.rule20");
        _e.Line("tower.cp_start");
        _e.Line("speed.backup");
        _e.Line("speed.force100");
        _e.Line("tower.cp_unload");
        _e.Line("role.width", GcEmitter.A("w", 2 * cp.LineWidthNm));
        Point2 p = t.ToBed(cp.Start);
        long dir = cp.Direction;
        // 块内三点 = 起点 + 轴向偏移；塔旋转时偏移向量按同一角度旋转。镜像层（dir < 0）向 −X。
        var rot = new ToolChange.TowerRotation(default, cp.RotationDeg);
        (long ax, long ay) = rot.ApplyVector(dir * cp.LineWidthNm, 0);
        (long bx, long by) = rot.ApplyVector(dir * cp.LineWidthNm, dir * cp.SpacingNm);
        (long cx, long cy) = rot.ApplyVector(dir * cp.LineWidthNm, dir * (cp.SpacingNm + (3 * cp.LineWidthNm / 2)));
        Emit(_m.TryTower(_buf, p.X + ax, p.Y + ay, 0, null, positioning: false, bothAxes: true, out int l1), l1);
        Emit(_m.TryTower(_buf, p.X + bx, p.Y + by, 0, null, positioning: false, bothAxes: false, out int l2), l2);
        // 末层清料也走卸料：到卸料起点后改用卸料压力提前，线宽行之后恢复（无挤出）〔Lix 3bd21e04 GCode/WipeTower2.cpp〕。
        (string Ram, string Restore)? ramPa = RammingPressureAdvance(_s.Filament(_tool));
        if (ramPa is { } ramStart)
        {
            _e.Line("pa.tower", GcEmitter.A("pa", ramStart.Ram));
        }

        _e.Line("role.width", GcEmitter.A("w", cp.LineWidthNm));
        if (_s.EnableFilamentRamming)
        {
            RammingMarkers();   // 末层空 CP 块同走卸料〔Lix 3bd21e04 GCode/WipeTower2.cpp〕
        }

        if (ramPa is { } ramEnd)
        {
            _e.Line("pa.tower", GcEmitter.A("pa", ramEnd.Restore));
        }

        Emit(_m.TryTower(_buf, p.X + cx, p.Y + cy, 0, 2400, positioning: false, bothAxes: false, out int l3), l3);
        _e.Line("wait.m400");
        _e.Line("speed.restore");
        _m.ForgetFeedText();
        Emit(_m.TryFeed(_buf, travelF, out int ff), ff);
        _e.Line("wait.m400");
        _e.Line("mode.g92e0");
        _e.Line("tower.cp_end");
        _e.Line("tower.rule18");
        _e.Blank();
        _e.Blank();
        _e.Blank();
        _lastPath = null;
        _towerExit = null;
        _inTower = true;
    }

    private void ResolveTemperatures()
    {
        if (_job.Plan is not ToolchangePlan plan)
        {
            return;
        }

        if (HeaterFirstPass)
        {
            // 第一遍：原版在插预热之前对文件计时，预热需求不解析。
        }
        else if (Streaming)
        {
            // 流水时已在写出过程中按计划顺序逐条解析（ResolvePending）：先重抛当时记下的异常，再解析余下各条。
            _resolveFailure?.Throw();
            ResolvePending(final: true);
        }
        else
        {
            // 原版回扫读的是 GCodeProcessor 对插预热之前文件的逐行时刻：此刻的写出流即该文件，计时一次。
            _backtraceUs = BacktraceTimer?.Invoke(Stream);
            _backtracePrefix = PrefixSums(_backtraceUs);
            foreach (TemperatureRequirement r in plan.Temperatures)
            {
                if (r.Kind != TempKind.Preheat)
                {
                    continue;
                }

                if (!_anchors.TryGetValue(r.Event, out int anchor))
                {
                    throw new InvalidOperationException("preheat requirement without its T line");
                }

                ResolveOne(r, anchor);
            }
        }

        TrackConcurrentHeating();
    }

    /// <summary>
    /// 预热宿主（只读），照原版后处理的回扫〔Lix 3bd21e04 GCodeProcessor.cpp〕：自锚点（换入的 <c>T</c> 行）之前一行起逐行向前累加行时长，累计达提前量时停在该行。
    /// 停下的行命令词为本次的 <c>T{n}</c>、<c>G28</c>、<c>G29</c>、<c>PRINT_START</c>、<c>START_PRINT</c>（不分大小写）时停止且不写预热；一行都没退、退到文件开头、或停下的行之前全是零时长行时同样不写。
    /// <paramref name="insert"/> 为是否写预热；返回停下的行（不写时也给出，供降温取舍与流水下界），退到开头时为 −1；<paramref name="acc"/> 为停下的行之后到锚点之前的累计时长（µs）。
    /// 行时长取 <see cref="Duration"/>（有 <see cref="BacktraceTimer"/>
    /// 时为原版估时，开打模板的行同样计时）；只在没有估时时保留开打模板界的落点规则：回扫越过开打模板界时插在开打模板第一条挤出运动之前（没有挤出时插在开打模板之后、初始换刀之前）。
    /// </summary>
    private int PreheatHost(long leadUs, int anchor, int filament, out long acc, out bool insert) =>
        PreheatHost(leadUs, anchor - 1, 0, null, anchor, filament, out acc, out insert, out _);

    /// <summary>分段回扫的一段（原版 <c>insert_lines</c> 的第 i 步〔Lix 3bd21e04 GCodeProcessor.cpp〕）：自 <paramref name="start"/> 行向前，<paramref
    /// name="startAcc"/> 为该行之后到锚点之前的累计时长。停下的行与起点相同、或与上一次写入的累计时长相同（<paramref name="lastAcc"/>；尚未写入时为
    /// null，按"停下的行之前全是零时长行"判）时不写。<paramref name="stop"/> 为遇同号 <c>T</c>、开打命令或退到开头：其后各段都不再写（原版 break）。</summary>
    private int PreheatHost(long leadUs, int start, long startAcc, long? lastAcc, int anchor, int filament, out long acc, out bool insert, out bool stop)
    {
        GcStream.LineList lines = Stream.Lines;
        byte[] tool = System.Text.Encoding.ASCII.GetBytes("T" + filament.ToString(System.Globalization.CultureInfo.InvariantCulture));
        acc = startAcc;
        stop = false;
        int host = start;
        while (host >= 0)
        {
            if (_backtraceUs is null && (host < _startTemplateEnd || lines[host].Section != StreamSection.Layers && host <= _beforeInitialToolchange))
            {
                host = _startFirstExtrusion is int fe ? fe - 1 : _beforeInitialToolchange;
                acc = 0;
                for (int i = host + 1; i < anchor; i++)
                {
                    acc += Duration(i);
                }

                insert = leadUs > 0 && (lastAcc is not { } la || host < start && acc != la);
                return host;
            }

            ReadOnlySpan<byte> cmd = CommandWord(lines[host].Text);
            if (cmd.SequenceEqual(tool) || System.Text.Ascii.EqualsIgnoreCase(cmd, "G28"u8) || System.Text.Ascii.EqualsIgnoreCase(cmd, "G29"u8)
                || System.Text.Ascii.EqualsIgnoreCase(cmd, "PRINT_START"u8) || System.Text.Ascii.EqualsIgnoreCase(cmd, "START_PRINT"u8))
            {
                insert = false;
                stop = true;
                return host;
            }

            if (acc >= leadUs)
            {
                insert = host != start && (lastAcc is { } la ? acc != la : !ZeroTimeThrough(host));
                return host;
            }

            acc += Duration(host) + (_backtraceUs is null && HeaterToolChangeUs > 0 && IsToolCommand(lines[host].Text) ? HeaterToolChangeUs : 0);
            host--;
        }

        insert = false;
        stop = true;
        return host;
    }

    /// <summary>预热回扫的逐行估时（µs，按写出流行下标）：参数为插预热之前的写出流，返回各行（含附属行）的时长；返回 null 或未给出时用 <see cref="GcStreamLine.DurationUs"/> 的简化估时。原版回扫读
    /// GCodeProcessor（Normal 档）的逐行时刻，由阶段按 P9 的标杆口径（<see cref="Estimate.TimeBasis.Benchmark"/>）计时给出。</summary>
    internal Func<GcStream, long[]?>? BacktraceTimer { get; init; }

    private long[]? _backtraceUs;

    /// <summary><see cref="_backtraceUs"/> 的前缀和（第 k 项为前 k 行时长之和），供等温取舍按区间求和；没有估时、有负时长或总和超出 long 时为 null，照逐行累加。</summary>
    private long[]? _backtracePrefix;

    private static long[]? PrefixSums(long[]? durations)
    {
        if (durations is null)
        {
            return null;
        }

        var prefix = new long[durations.Length + 1];
        for (int i = 0; i < durations.Length; i++)
        {
            if (durations[i] < 0 || prefix[i] > long.MaxValue - durations[i])
            {
                return null; // 负时长或累加溢出：区间和不再与逐行累加同一结论，照原样逐行累加
            }

            prefix[i + 1] = prefix[i] + durations[i];
        }

        return prefix;
    }

    /// <summary>回扫所用的第 <paramref name="i"/> 行时长（µs）。</summary>
    private long Duration(int i) => _backtraceUs is { } t ? t[i] : Stream.Lines[i].DurationUs;

    /// <summary>行首命令词（原版 <c>GCodeLine::extract_cmd</c>：跳过前导空白，到空白或 <c>;</c> 为止）。</summary>
    private static ReadOnlySpan<byte> CommandWord(ReadOnlySpan<byte> text)
    {
        ReadOnlySpan<byte> t = text.TrimStart(" \t"u8);
        int end = t.IndexOfAny(" \t;\r\n"u8);
        return end < 0 ? t : t[..end];
    }

    /// <summary>第 0 行到 <paramref name="host"/> 行的时长全为 0（原版该行的累计时刻为 0，不在该处插入）。</summary>
    private bool ZeroTimeThrough(int host)
    {
        for (int i = host; i >= 0; i--)
        {
            if (Duration(i) != 0)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>解析一条预热需求：降温取舍、温度断言、登记 W-TC-007 跟踪项、在宿主行之后挂预热行（回扫停在同号 T 或开打命令时不挂）。</summary>
    private void ResolveOne(TemperatureRequirement r, int anchor)
    {
        GcStream.LineList lines = Stream.Lines;

        // 1. 宿主（见 PreheatHost）。
        int host = PreheatHost(LeadOf(r, anchor), anchor, r.Filament.Value, out long acc, out bool insert);

        // 2. 降温取舍：回扫途经配对降温行（落在停下的行之后）→ 降温行改为 ; removed M104（换新引用，不原地改写）；不写预热时同样改写（原版途经即改）。
        bool neverCooled = false;
        if (r.PairedEvent is int pe && _coolLines.TryGetValue(pe, out int cool) && host < cool)
        {
            GcStreamLine coolLine = lines[cool];
            coolLine.Text = _e.Render("temp.removed");
            _removedCool.Add(cool);
            neverCooled = true;
        }

        DecideWait(r, anchor, host, neverCooled);

        int steps = _job.Plan?.PreheatSteps ?? 1;
        if (steps <= 1)
        {
            if (insert)
            {
                AttachPreheat(r, host, acc);
            }

            return;
        }

        // 3. 分段（preheat_steps = N > 1）：第 i 段提前量 (i + 1)·T / N，自上一段写入的宿主行续退；各段写同一温度。
        //    整段回扫（提前量 T）停下的行不晚于各段，降温取舍已按它做完（原版逐段途经即改，途经的范围之并相同）。
        long lead = LeadOf(r, anchor);
        int start = anchor - 1;
        long startAcc = 0;
        long? lastAcc = null;
        for (int i = 0; i < steps; i++)
        {
            int h = PreheatHost(lead * (i + 1) / steps, start, startAcc, lastAcc, anchor, r.Filament.Value, out long a, out bool ins, out bool stop);
            if (stop)
            {
                break;
            }

            if (!ins)
            {
                continue;
            }

            AttachPreheat(r, h, a);
            (start, startAcc, lastAcc) = (h, a, a);
        }
    }

    /// <summary>换刀后的等温取舍：头没有降过温，或降过温而预热回扫走满提前量、且此前提前量之内从待机升温的头不足两个（固件同时升温上限 2 个）时，第 12 步的 <c>M109</c> 改写为 <c>; removed
    /// M109</c>；其余照写。等温行尚未写出时只记结论，由第 12 步照结论写。</summary>
    private void DecideWait(TemperatureRequirement r, int anchor, int host, bool neverCooled)
    {
        if (HeaterDecisions is not null || _waitSkip.ContainsKey(r.Event))
        {
            return;
        }

        bool skip = neverCooled;
        if (!neverCooled)
        {
            long lead = LeadOf(r, anchor);
            _ = PreheatHost(lead, anchor - 1, 0, null, anchor, r.Filament.Value, out long acc, out _, out bool stop);
            if (lead > 0 && !stop && acc >= lead)
            {
                int busy = 0;
                long[]? prefix = _backtracePrefix;
                foreach (int other in _heatStarts)
                {
                    long between = 0;
                    int lo = Math.Min(other, host) + 1, hi = Math.Max(other, host);
                    if (prefix is not null)
                    {
                        // 时长都不为负：逐行累加到不小于提前量即停，与整段之和是否小于提前量同一结论。
                        between = lo <= hi ? prefix[hi + 1] - prefix[lo] : 0;
                    }
                    else
                    {
                        for (int i = lo; i <= hi && between < lead; i++)
                        {
                            between += Duration(i);
                        }
                    }

                    busy += between < lead ? 1 : 0;
                }

                skip = busy < 2;
                _heatStarts.Add(host);
            }
        }

        _waitSkip[r.Event] = skip;
        if (skip && _waitLines.TryGetValue(r.Event, out int line))
        {
            GcStreamLine waitLine = Stream.Lines[line];
            waitLine.Text = _e.Render("temp.wait_removed");
        }
    }

    /// <summary>在宿主行之后挂一条预热行；<c>{s}</c> = 累计秒数四舍五入（原版 std::round）。</summary>
    private void AttachPreheat(TemperatureRequirement r, int host, long acc)
    {
        GcStream.LineList lines = Stream.Lines;
        long seconds = (acc + 500_000) / 1_000_000;
        CheckNozzleTemp(r.Filament, r.TargetC);
        _tempEvents.Add(new TempEvent(host, 1 + lines[host].After.Count, r.Filament, r.TargetC, false));
        lines[host].Attach(_e.Render("temp.preheat", GcEmitter.A("t", r.TargetC), GcEmitter.A("n", r.Filament.Value), GcEmitter.A("s", seconds)));
    }

    private int _resolveCursor;                                                   // plan.Temperatures 中下一条待解析的下标
    private System.Runtime.ExceptionServices.ExceptionDispatchInfo? _resolveFailure; // 增量解析时记下、到原解析点重抛
    private int _handed;                                                          // 已交给观察者的行数
    private bool _streamBroken;                                                   // 定稿前缀不单调（不应发生）：停止交出，P9 核对时弃用

    /// <summary>
    /// 按 plan.Temperatures 原有顺序解析各条预热：第 i 条在其 T 行已写出、且前 i − 1 条都已解析时立即解析，次序与写完后统一解析相同。
    /// 解析只读锚点之前各行的时长（写出时即定）、开打模板界与初始换刀位置、配对降温行（更早写出）；之后的写出不读已写行的附属行与文本。
    /// <paramref name="final"/> 为假时，某条的 T 行尚未写出即停；解析抛出的异常记下（写出照常继续），到原解析点重抛。
    /// </summary>
    private void ResolvePending(bool final)
    {
        if (_job.Plan is not ToolchangePlan plan || (!final && _resolveFailure is not null) || HeaterFirstPass)
        {
            return;
        }

        while (_resolveCursor < plan.Temperatures.Length)
        {
            TemperatureRequirement r = plan.Temperatures[_resolveCursor];
            if (r.Kind != TempKind.Preheat)
            {
                _resolveCursor++;
                continue;
            }

            if (!_anchors.TryGetValue(r.Event, out int anchor))
            {
                if (!final)
                {
                    return;
                }

                throw new InvalidOperationException("preheat requirement without its T line");
            }

            if (final)
            {
                ResolveOne(r, anchor);
            }
            else
            {
                try
                {
                    ResolveOne(r, anchor);
                }
#pragma warning disable CA1031 // 记下、到原统一解析点重抛（ResolveTemperatures），失败时报出的错误与原来相同。
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    _resolveFailure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);
                    return;
                }
            }

            _resolveCursor++;
        }
    }

    /// <summary>
    /// 定稿前缀：此后可能被改写或挂附属行的最早一行。对每条尚未解析的预热需求取其宿主的下界——T 行已写出的取实际宿主；
    /// 尚未写出的，T 行不早于当前末尾，宿主不早于"锚点为当前末尾、提前量取这些需求的最大值"时的宿主（提前量越大、锚点越早，宿主越早）。
    /// 降温行只在宿主之后被改写，不另计。
    /// </summary>
    private int StablePrefix()
    {
        int end = Stream.Lines.Count;
        int s = end;
        if (_job.Plan is ToolchangePlan plan)
        {
            long future = 0;
            for (int j = _resolveCursor; j < plan.Temperatures.Length; j++)
            {
                TemperatureRequirement r = plan.Temperatures[j];
                if (r.Kind != TempKind.Preheat)
                {
                    continue;
                }

                if (_anchors.TryGetValue(r.Event, out int anchor))
                {
                    s = Math.Min(s, Math.Max(0, PreheatHost(LeadOf(r, anchor), anchor, r.Filament.Value, out _, out _)));
                }
                else
                {
                    future = Math.Max(future, MaxLead(r));
                }
            }

            if (future > 0 && end > 0)
            {
                // 下界：按时长退足提前量的位置（同号 T 与开打命令只会让停点更晚，不影响下界）。
                s = Math.Min(s, Math.Max(0, PreheatHost(future, end, -1, out _, out _)));
            }
        }

        return s;
    }

    /// <summary>流水时每写完一层调用：按计划顺序解析可解析的预热，再交出新定稿的行。</summary>
    private void StreamLayerDone()
    {
        if (!Streaming || _streamBroken)
        {
            return;
        }

        ResolvePending(final: false);
        if (_resolveFailure is not null)
        {
            return; // 写出最终会失败（原解析点重抛），不再交出
        }

        HandOff(StreamObserver!, StablePrefix());
    }

    private void HandOff(IGcStreamObserver o, int upTo)
    {
        if (upTo < _handed)
        {
            _streamBroken = true; // 已交出的行之后又可能被改写：P9 核对时弃用流水结果
            return;
        }

        if (upTo == _handed)
        {
            return;
        }

        var batch = new GcLineSnapshot[upTo - _handed];
        for (int i = 0; i < batch.Length; i++)
        {
            GcStreamLine l = Stream.Lines[_handed + i];
            IReadOnlyList<byte[]> after = l.After;
            batch[i] = new GcLineSnapshot(l.TextId, l.Text.Length, after.Count == 0 ? [] : [.. after]);
        }

        o.Lines(_handed, Stream, batch);
        _handed = upTo;
    }

    /// <summary>W-TC-007 跟踪的一项：所在行（预热为宿主行）、行内次序（−1 在本行之前，0 本行，≥ 1 附属行；同序按登记先后，稳定排序）、耗材、目标、是否为 M109 确认。</summary>
    private readonly record struct TempEvent(int Line, int Sub, FilamentId Filament, int TargetC, bool Confirms);

    /// <summary>记一条即将写出的引擎温度行（行下标 = 下一行）。</summary>
    /// <summary>恢复温度行的行族：<c>tool_change_temprature_wait</c> 为真时等温（原版 <c>OozePrevention::post_toolchange</c>）。</summary>
    private string RestoreFamily => _s.ToolChangeTemperatureWait ? "temp.restore_wait" : "temp.restore";

    private void NoteTemp(FilamentId f, int targetC, bool confirms, int sub = 0) =>
        _tempEvents.Add(new TempEvent(Stream.Lines.Count, sub, f, targetC, confirms));

    /// <summary>W-TC-007：温度解析之后按文件顺序跟踪"已设升温目标、尚未被 M109 确认"的物理头（经 filament_map 换算）：M104 目标高于当前目标 → 升温中，低于 → 退出；M109 → 确认。升温中的头数由 ≤ 2 变为
    /// &gt; 2 时发一次，不改写任何行。</summary>
    private void TrackConcurrentHeating()
    {
        var events = new List<TempEvent>(_tempEvents.Count);
        foreach (TempEvent e in _tempEvents)
        {
            if (!(e.Sub == 0 && !e.Confirms && _removedCool.Contains(e.Line)))
            {
                events.Add(e);
            }
        }

        TempEvent[] sorted = events.ToArray();
        Collections.StableSort.Sort<TempEvent>(sorted, Comparer<TempEvent>.Create(
            (a, b) => a.Line != b.Line ? a.Line.CompareTo(b.Line) : a.Sub.CompareTo(b.Sub)));
        // 按物理头计数：多个逻辑耗材映射到同一头时共用一个升温状态。
        int headCount = 0;
        for (int i = 0; i < _s.Filaments.Count; i++)
        {
            headCount = Math.Max(headCount, _s.Head(new FilamentId(i)) + 1);
        }

        var target = new int[headCount];
        var heating = new bool[headCount];
        bool over = false;
        foreach (TempEvent e in sorted)
        {
            int f = _s.Head(e.Filament);
            if (e.Confirms)
            {
                heating[f] = false;
            }
            else if (e.TargetC > target[f])
            {
                heating[f] = true;
            }
            else if (e.TargetC < target[f])
            {
                heating[f] = false;
            }

            target[f] = e.TargetC;
            var heads = new List<string>();
            for (int i = 0; i < heating.Length; i++)
            {
                if (heating[i])
                {
                    heads.Add("head " + (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
            }

            if (heads.Count > 2 && !over)
            {
                _issues.Add(new WriterIssue(TcWarnings.WTc007.Code, e.Line, Stream.Lines[e.Line].OutputLayer,
                    Messages.MessageTable.Text("W-TC-007", ("heads", string.Join(", ", heads)))));
            }

            over = heads.Count > 2;
        }
    }
}
