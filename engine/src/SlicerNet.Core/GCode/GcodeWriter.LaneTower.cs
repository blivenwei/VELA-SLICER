using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Paths;
using SlicerNet.Core.Slicing;
using SlicerNet.Core.ToolChange;
using SlicerNet.Core.ToolChange.Lane;
using SlicerNet.Core.Validation.Collision;

namespace SlicerNet.Core.GCode;

/// <summary>
/// S14 分道塔的写出（<c>u1tco_lane_tower</c>）〔U1-TCO Core LaneIntegration.cpp、GCode.cpp append_tcr2〕：每次来访抬到安全高度 max(模型层, 来访 Z, 塔顶) + 1
/// mm、在入口上方移过去、竖直落到塔 Z（换刀时在回填中落下）；
/// 之后塔顶领先或接近模型层（模型层高出塔顶不到 0.5 mm）时先抬过塔顶、侧向离开塔身再落回模型层，否则直接回到模型层。
/// </summary>
internal sealed partial class GcodeWriter
{
    private const long LaneClearanceNm = 1_000_000;   // 安全高度：高于已打的一切 1 mm
    private const long LaneLeaveMarginNm = 500_000;   // 模型层只在高出塔顶 0.5 mm 以上时越过它（校验器入口净空 0.4 mm 加余量）
    private const long LaneSlopeRunMaxNm = 20_000_000; // 离塔斜升到安全高度所走的水平距离上限

    /// <summary>
    /// 离塔斜升可走的水平距离（nm）：塔低于模型层时，喷嘴升到安全高度之前仍低于零件顶，机身与 X 杆不得进入零件上方。按真实机头外形（<see cref="ToolheadSweep.FreeRun"/>，<see cref="ToolheadBox.U1"/>）取
    /// min(20 mm, 机身碰到物体包围盒之前可走的距离 − 2 mm)；落后量超过 X 杆高度 − 2 mm 时再取 min(…, 横杆带（喷嘴 Y ± <c>dist_to_rod</c>）碰到包围盒之前可走的距离 − 2 mm)。
    /// 塔不低于模型层时取 20 mm；不足 1 mm 时调用方先竖直升到安全高度。包围盒取全部实例之并，机身底面按与喷嘴同高（最不利）。
    /// </summary>
    internal static double LaneSlopeRunNm(LaneTowerPlan lane, long xNm, long yNm, long lagNm)
    {
        if (lagNm <= 0 || lane.Parts is not { } p)
        {
            return LaneSlopeRunMaxNm;
        }

        (double X, double Y) nozzle = ((xNm / 1e6) - lane.XMm, (yNm / 1e6) - lane.YMm);
        var parts = new Machine.PauseBox(p.MinX, p.MinY, p.MaxX, p.MaxY);
        double heightToRod = lane.Clearance.Item2;
        double run = Math.Min(LaneSlopeRunMaxNm / 1e6, ToolheadSweep.FreeRun(ToolheadBox.U1, HeadPart.Body, nozzle, parts) - 2);
        if (lagNm / 1e6 > heightToRod - 2)
        {
            run = Math.Min(run, ToolheadSweep.FreeRun(ToolheadBox.U1.WithRodHalfBandAtLeast(lane.Clearance.Item3), HeadPart.Rod, nozzle, parts) - 2);
        }

        return Math.Max(0, run) * 1e6;
    }

    private static long LaneNm(double mm) => (long)(Math.Sign(mm) * Math.Floor((Math.Abs(mm) * 1e6) + 0.5));

    // 料架起挤〔Core LaneTower.cpp〕：照原版写一行（不分行）。
    private void WriteLaneDockPrime(int tool, double dockMm)
    {
        long total = (LaneNm(dockMm) + 5_000) / 10_000 * 10_000;
        _e.Line("tower.lane_dock_prime", GcEmitter.A("n", tool), GcEmitter.A("l", total));
    }

    private static long LaneFeed(double f) => (long)Math.Floor(f + 0.5);

    // 模型层 Z 的 double 累加值（原版层 print_z 逐层相加；只用于离塔判定）。
    private double _laneModelZ;

    // 各输出层写出的分道塔挤出段（任务坐标；W-1 守恒检查并入塔路径）。
    private readonly Dictionary<int, List<ExtrusionPath>> _lanePaths = [];

    /// <summary>各输出层写出的分道塔挤出段（写完后有效；W-1 用）。</summary>
    internal IReadOnlyDictionary<int, List<ExtrusionPath>> LanePaths => _lanePaths;

    private void WriteLaneBase(LaneTowerPlan lane, OutputLayer layer)
    {
        if (lane.BaseTool != _tool)
        {
            throw new InvalidOperationException("lane tower base filament differs from the current tool");
        }

        CheckOutsideObject(_openSegment is not null, _segmentStopWritten, "tower segment");
        if (!_inTower)
        {
            WriteAccel(null, layer.Index == 0);
        }

        FilamentSettings fil = _s.Filament(_tool);
        LaneBlock b = lane.Base;
        long z = LaneNm(b.PrintZ);
        long safe = Math.Max(layer.ZNm, z) + LaneClearanceNm;          // 底座之前塔上没有东西
        long travelF = (long)SpeedPlanner.FeedMmPerMin(_s.TravelSpeed);
        ExitSegment(ExitKind.Forced, layer.ZNm, null, null, forcedLift: (safe, travelF)); // 出口的纯 Z 即进塔的第一次抬升（出口次序只许一条纯 Z）
        Stream.MarkTowerBlockStart();
        TravelToLaneEntry(lane.ToBed(b.Start), safe, fil, travelF);

        // 没有换刀：在这里落到塔 Z〔Core GCode.cpp〕。
        RetractInPlace(fil);
        Emit(_m.TryZ(_buf, z, travelF, out int dn), dn);
        DeretractCurrent(fil);
        WriteLaneHeader(b);
        WriteLaneOps(b, lane, layer.Index);
        _e.Blank();                                                      // 原版塔段后处理逐行读出时在段末多出一行空行
        AfterLaneVisit(lane, b, layer, z, z, fil);
    }

    /// <summary>分道塔换刀：中间步骤与普通换刀共用，首尾按分道塔〔Core LaneTower.cpp tool_change；GCode.cpp append_tcr2〕。</summary>
    private void WriteLaneToolchange(ToolchangeEvent evt, OutputLayer layer, LaneTowerPlan lane, Point2? nextStart = null, long? nextZ = null)
    {
        WriteAccel(null, layer.Index == 0);
        FilamentSettings from = _s.Filament(evt.From);
        FilamentSettings to = _s.Filament(evt.To);
        int eventIndex = evt.K - 1;
        LaneBlock b = lane.Visits[eventIndex];
        long travelF = (long)SpeedPlanner.FeedMmPerMin(_s.TravelSpeed);
        if (!b.InTower)
        {
            ExitSegment(ExitKind.Forced, layer.ZNm, null, null);
            Stream.MarkTowerBlockStart();
            WriteLaneInPlace(evt, layer, b, from, to, travelF, Math.Max(layer.ZNm, LaneTopBefore(lane, eventIndex)) + LaneClearanceNm);
            return;
        }

        long z = LaneNm(b.PrintZ);
        long top = LaneTopBefore(lane, eventIndex);
        long safe = Math.Max(Math.Max(layer.ZNm, z), top) + LaneClearanceNm;
        // 离开零件去塔：照原版进塔空驶，出口不写纯 Z，抬升推迟到第一条空驶上边走边升（原版升 z_hop，这里升到安全高度）；这次出口不能推迟抬升时照旧先纯 Z 升到安全高度。
        ExitSegment(ExitKind.Forced, layer.ZNm, null, null, deferLift: true);
        Stream.MarkTowerBlockStart();
        Point2 start = lane.ToBed(b.Start);
        TravelToLaneEntry(b.Unload is { } ul ? lane.ToBed(ul.Start) : start, safe, from, travelF, rising: true);

        WriteLaneHeader(b);
        _e.Line("tower.rule20");
        _e.Line("tower.cp_start");
        _e.Line("tower.toolchange_no", GcEmitter.A("k", evt.K));
        _e.Line("tower.material", GcEmitter.A("a", AsciiFilamentType(evt.From, from.FilamentType)), GcEmitter.A("b", AsciiFilamentType(evt.To, to.FilamentType)));
        _e.Line("tower.rule20");
        _e.Line("speed.backup");
        _e.Line("speed.force100");
        _e.Line("tower.start");
        bool onTower = LaneBackfillOnTower(lane, b, z, from, travelF);
        bool unloaded = b.Unload is { } unload && WriteLaneUnload(evt, lane, unload, layer, from);

        // [change_filament_gcode] 的展开。分道塔没有塔旁停靠点（P7t 在 wait_for_temp_on_wipe_tower 时不用分道塔）。
        // 卸料线之后换刀回抽已沿线擦嘴写出，WriteSwap 只补余量（合计不变）。
        (Point2? park, _) = WriteSwap(evt, layer, from, to, liftAfterRetractNm: onTower || unloaded ? safe : null, retractTopUp: unloaded);
        if (park is not null)
        {
            throw new InvalidOperationException("lane tower toolchange with a tower wait park point");
        }

        _e.Blank();
        if (b.DockMm > 0)
        {
            // 放不下的冲刷先在料架起挤（头还在料架），再去塔〔Core LaneTower.cpp〕。INDEX 为工具号，U1 映射到同号头。
            WriteLaneDockPrime(evt.To.Value, b.DockMm);
            if (_m.Z is long zk)
            {
                ReassertZ(Math.Max(zk, safe));
            }
        }

        // G1 F{travel} 与首条定位（两轴必写），落到塔 Z，恢复回抽〔Core GCode.cpp：分道塔的回填落下〕。
        if (_m.Z is null)
        {
            // 换料模板使 Z 未知：先回到安全高度再定位。
            Emit(_m.TryZ(_buf, safe, travelF, out int sz), sz);
            _m.ForgetFeedText();
        }

        _m.NoteTowerPoint(start, start);
        Emit(_m.TryTower(_buf, start.X, start.Y, 0, travelF, positioning: false, bothAxes: true, out int fn, start), fn);
        Emit(_m.TryTower(_buf, start.X, start.Y, 0, null, positioning: true, bothAxes: true, out int pn, start), pn);
        Emit(_m.TryZ(_buf, z, null, out int zl), zl);

        // 恢复回抽，交回 r_g = 0。
        if (evt.RestoreInNm > 0)
        {
            long units = _acc.AdvanceIndependent(_tool.Value, evt.RestoreInNm, ExtrusionAccumulator.PlainUnitNm);
            Emit(_m.TryE(_buf, units, SpeedPlanner.FeedMmPerMin(to.DeretractSpeed), EOnlySource.ToolchangeRestore, out int rn), rn, UnretractComment);
        }

        _retracted[_tool.Value] = 0;
        _e.Blank();

        WriteLaneOps(b, lane, layer.Index);
        _e.Line("tower.end");
        _e.Line("speed.restore");
        Emit(_m.TryFeed(_buf, travelF, out int fe), fe);
        _e.Line("wait.m400");
        _e.Line("mode.g92e0");
        _e.Line("tower.cp_end");
        _e.Line("tower.rule18");
        _e.Blank();
        _e.Blank();
        _e.Blank();
        AfterLaneVisit(lane, b, layer, z, top, to, nextStart, nextZ);
    }

    /// <summary>
    /// 塔内没有段的换刀（只去料架或没有冲刷）：原地换刀，不去塔，之后写料架起挤〔Core LaneIntegration.cpp：set_extruder(layer_z) + 结果的 G-code〕。
    /// 回抽状态留给下一块恢复（同原版在下一次挤出前恢复）。
    /// </summary>
    private void WriteLaneInPlace(ToolchangeEvent evt, OutputLayer layer, LaneBlock b, FilamentSettings from, FilamentSettings to, long travelF, long safe)
    {
        RetractInPlace(from);
        _ = WriteSwap(evt, layer, from, to, retractTopUp: true);
        if (b.DockMm > 0)
        {
            WriteLaneDockPrime(evt.To.Value, b.DockMm);
            if (_m.Z is long zk)
            {
                ReassertZ(Math.Max(zk, safe));
            }
        }

        if (_m.Z is null)
        {
            long zIn = layer.ZNm + Math.Max(to.ZHopNm, 0);
            Emit(_m.TryZ(_buf, b.DockMm > 0 ? Math.Max(zIn, safe) : zIn, travelF, out int zn), zn); // 起挤宏后 ≥ H_max + 1（V-A.10）
        }

        _inTower = false;
        _towerExit = null;
        _crossingUnclear = _s.ReduceCrossingWall;                        // 原版 set_extruder 之后位置不明
    }

    /// <summary>
    /// 进塔〔Core LaneIntegration.cpp travel_to_entry〕：回抽、抬到安全高度、在该高度直线移到入口上方、再写一次安全高度、恢复回抽
    /// （写出器的普通空驶会先抬再斜着落到层高，越过领先的塔顶）。
    /// </summary>
    private void TravelToLaneEntry(Point2 entry, long safeZ, FilamentSettings fil, long travelF, bool rising = false)
    {
        RetractInPlace(fil);
        MarkLift();
        // gcode_comments 的说明照 Core。
        bool sloped = false;
        if (rising && _deferredLift is { } pending && _m.X is long x0 && _m.Y is long y0 && _m.Z is long z0 && z0 < safeZ)
        {
            // 推迟的出口抬升并进第一条空驶：从层顶起朝塔边走边升，至多 20 mm 内到安全高度（只升不降；喷嘴不低于本层顶面，塔在头壳半径之外）。
            double len = Math.Sqrt((((double)entry.X - x0) * (entry.X - x0)) + (((double)entry.Y - y0) * (entry.Y - y0)));
            if (len >= 1_000_000)
            {
                double k = Math.Min(1.0, LaneSlopeRunMaxNm / len);
                var mid = new Point2(x0 + (long)Math.Floor(((entry.X - x0) * k) + 0.5), y0 + (long)Math.Floor(((entry.Y - y0) * k) + 0.5));
                _liftExitEnd = pending.End;
                _deferredLift = null;
                _afterExit = false;
                Emit(_m.TryMove(_buf, mid.X, mid.Y, safeZ, 0, travelF, out int sn), sn, "U1-TCO: rising to the safe height while leaving the part");
                sloped = true;
            }
        }

        if (!sloped)
        {
            FlushDeferredLift();
            Emit(_m.TryZ(_buf, safeZ, travelF, out int zn), zn, "U1-TCO: up to the safe height for the lane tower");
        }

        Emit(_m.TryMove(_buf, entry.X, entry.Y, null, 0, travelF, out int mn), mn, "U1-TCO: over the lane tower entry");
        _m.ForgetZ();
        Emit(_m.TryZ(_buf, safeZ, travelF, out int zn2), zn2, "U1-TCO: above the lane tower entry");
        _hMax = Math.Max(_hMax, safeZ);
        // 回填不在这里的空中做：由 LaneBackfillOnTower 在塔层上边走边回填；没有可走的行时才原地回填（照 Core）。
    }

    /// <summary>旧头在分道塔上的回填（不在空中回填；照原版〔Snapmaker Orca 2.4.1：落到塔面 G1
    /// E{回抽}〕）：竖直落到本次来访的塔层，在落点原地把零件段的回抽推回去，料留在塔面上，不再沿新头的冲刷行边走边回填（那样两个头的料叠在同一行上）。之后换刀回抽照旧，再由 WriteSwap 竖直升回安全高度后执行换刀模板。</summary>
    private bool LaneBackfillOnTower(LaneTowerPlan lane, LaneBlock b, long z, FilamentSettings from, long travelF)
    {
        if (_retracted[_tool.Value] <= 0 && b.Unload is null)
        {
            return false;
        }

        Emit(_m.TryZ(_buf, z, travelF, out int zn), zn, "U1-TCO: down onto the lane tower");
        DeretractCurrent(from);
        return true;
    }

    /// <summary>旧头卸料线〔Snapmaker Orca 2.4.1 WipeTower2.cpp toolchange_unload_new：卸料线后 <c>G1 E-9.61327</c> + 沿线擦 2
    /// mm〕：落到塔层并回填之后由旧头打，随后换刀回抽沿这条线擦嘴。擦嘴点出了塔占地时不擦，换刀回抽照旧由 WriteSwap 原地写。返回是否已写出换刀回抽。</summary>
    private bool WriteLaneUnload(ToolchangeEvent evt, LaneTowerPlan lane, LaneBlock unload, OutputLayer layer, FilamentSettings from)
    {
        WriteLaneOps(unload, lane, layer.Index);
        if (evt.RetractOutNm <= 0 || unload.WipePath.Count < 2)
        {
            return false;
        }

        TaskTranslation tr = _job.Objects.Translation;
        var wipe = new Point2[unload.WipePath.Count];
        for (int i = 0; i < wipe.Length; i++)
        {
            wipe[i] = tr.ToInternal(lane.ToBed(unload.WipePath[i]));
        }

        _requests.Clear();
        bool ok = TowerExitWipe.TryRequests(wipe, from, TowerExitSpeed(_s, _wipeSpeedSource, 0), LaneEdgeInternal(lane), _requests, evt.RetractOutNm);
        if (ok)
        {
            AssertRetractionDepth(_requests, evt.RetractOutNm);
            _retractFrom[_tool.Value] = Stream.Lines.Count;
            EmitRequests(tr);
            _retracted[_tool.Value] = evt.RetractOutNm;
        }

        _requests.Clear();
        return ok;
    }

    /// <summary>
    /// 离塔回抽（同 RetractLeavingTower）：沿塔段末的挤出（最后一行或墙）边擦边回抽；擦嘴点出了塔占地、没有路径或已回抽时原地回抽。
    /// </summary>
    private void RetractWipingOnLaneTower(LaneTowerPlan lane, LaneBlock b, FilamentSettings fil)
    {
        if (_retracted[_tool.Value] == 0 && fil.RetractLengthNm > 0 && b.WipePath.Count >= 2)
        {
            TaskTranslation tr = _job.Objects.Translation;
            var wipe = new Point2[b.WipePath.Count];
            for (int i = 0; i < wipe.Length; i++)
            {
                wipe[i] = tr.ToInternal(lane.ToBed(b.WipePath[i]));
            }

            _requests.Clear();
            bool ok = TowerExitWipe.TryRequests(wipe, fil, TowerExitSpeed(_s, _wipeSpeedSource, 0), LaneEdgeInternal(lane), _requests);
            if (ok)
            {
                AssertRetractionDepth(_requests, fil.RetractLengthNm);
                _retractFrom[_tool.Value] = Stream.Lines.Count;
                EmitRequests(tr);
                _retracted[_tool.Value] = fil.RetractLengthNm;
            }

            _requests.Clear();
            if (ok)
            {
                return;
            }
        }

        RetractInPlace(fil);
    }

    /// <summary>塔占地外缘（含 brim）的内部坐标矩形。</summary>
    private RectNm LaneEdgeInternal(LaneTowerPlan lane)
    {
        TaskTranslation tr = _job.Objects.Translation;
        RectNm e = lane.EdgeNm;
        Point2 lo = tr.ToInternal(new Point2(e.MinX, e.MinY)), hi = tr.ToInternal(new Point2(e.MaxX, e.MaxY));
        return new RectNm(Math.Min(lo.X, hi.X), Math.Min(lo.Y, hi.Y), Math.Max(lo.X, hi.X), Math.Max(lo.Y, hi.Y));
    }

    private void WriteLaneHeader(LaneBlock b)
    {
        long h = LaneNm(b.LayerHeight), w = LaneNm(b.LineWidth);
        _e.Line("layer.height", GcEmitter.A("h", h));
        _e.Line("role.type", GcEmitter.A("role", "Prime tower"));
        _e.Line("role.width", GcEmitter.A("w", w));
        _lastRole = ExtrusionRole.PrimeTower;
        _lastWidth = w;
        _lastHeight = h;
        _inTower = true;
        _m.RequireXy();
    }

    /// <summary>块的操作：塔 G1（X/Y f3、E f4、F 整数）、上升行、标记与线宽。E 每行独立取整（原版每行按本行 E 写）。</summary>
    private void WriteLaneOps(LaneBlock b, LaneTowerPlan lane, int outputLayer)
    {
        _m.NoteTowerPoint(lane.ToBed(b.Start), lane.ToBed(b.Start));
        Point2 prev = lane.ToBed(b.Start);
        long height = LaneNm(b.LayerHeight);
        if (!_lanePaths.TryGetValue(outputLayer, out List<ExtrusionPath>? written))
        {
            written = [];
            _lanePaths[outputLayer] = written;
        }

        foreach (LaneOp op in b.Ops)
        {
            switch (op.Kind)
            {
                case LaneOpKind.Feed:
                case LaneOpKind.Travel:
                {
                    Point2 p = lane.ToBed((op.X, op.Y));
                    Emit(_m.TryTower(_buf, p.X, p.Y, 0, op.F > 0 ? LaneFeed(op.F) : null, positioning: false, bothAxes: false, out int n, p), n);
                    prev = p;
                    break;
                }

                case LaneOpKind.Extrude:
                {
                    Point2 p = lane.ToBed((op.X, op.Y));
                    long units = _acc.AdvanceIndependent(_tool.Value, LaneNm(LaneTowerPlan.RoundHalfEven(op.E, 10_000)), _towerUnitNm); // 原版 num(e, 4)：4 位小数、中点取偶
                    Emit(_m.TryTower(_buf, p.X, p.Y, units, op.F > 0 ? LaneFeed(op.F) : null, positioning: false, bothAxes: false, out int n, p), n);
                    TaskTranslation t = _job.Objects.Translation;
                    written.Add(new ExtrusionPath([t.ToInternal(prev), t.ToInternal(p)], false, _lastWidth, height, ExtrusionRole.PrimeTower, outputLayer == 0, default, null));
                    prev = p;
                    break;
                }

                case LaneOpKind.Rise:
                {
                    long z = LaneNm(op.Z);
                    _e.Line("tower.lane_rise", GcEmitter.A("z", z + _s.ZOffsetNm), GcEmitter.A("f", LaneFeed(op.F)));
                    _m.NoteLaneRise(z, LaneFeed(op.F));
                    _hMax = Math.Max(_hMax, z);
                    break;
                }

                case LaneOpKind.Retract:
                {
                    // 起擦的回抽 / 回填：只带 E 的塔行，同经典塔起擦。
                    long units = _acc.AdvanceIndependent(_tool.Value, LaneNm(op.E), _towerUnitNm);
                    Emit(_m.TryTowerE(_buf, units, LaneFeed(op.F), op.E < 0 ? EOnlySource.TowerRetract : EOnlySource.TowerDeretract, out int n), n);
                    break;
                }

                case LaneOpKind.Marker:
                    _e.Line(op.Family!);
                    break;
                case LaneOpKind.Width:
                {
                    long w = LaneNm(op.W);
                    _e.Line("role.width", GcEmitter.A("w", w));
                    _lastWidth = w;
                    break;
                }

                default:
                    throw new InvalidOperationException("unknown lane tower operation");
            }
        }
    }

    /// <summary>来访之后〔Core LaneIntegration.cpp adopt_end_z、leave_tower〕：塔顶领先或接近模型层时抬过塔顶、侧向离开塔身（对着物体包围盒整个在外的一边）、再落回模型层，保持回抽；否则塔 Z
    /// 不同于模型层时回抽、回到模型层、恢复回抽；同高时登记离塔擦嘴路径。</summary>
    /// <param name="z">来访进塔的 Z（打印坐标）。</param>
    /// <param name="topBefore">来访之前的塔顶。</param>
    private static readonly int[] LaneEdges = [0, 1, 2, 3];

    private void AfterLaneVisit(LaneTowerPlan lane, LaneBlock b, OutputLayer layer, long z, long topBefore, FilamentSettings fil, Point2? nextStart = null, long? nextZ = null)
    {
        if (b.EndZ is double endZ && LaneNm(endZ) > z)
        {
            z = LaneNm(endZ);                                            // 跨层来访结束在上升后的 Z
        }

        long topAfter = Math.Max(topBefore, z);
        long current = layer.ZNm;
        long travelF = (long)SpeedPlanner.FeedMmPerMin(_s.TravelSpeed);
        _hMax = Math.Max(_hMax, topAfter);

        // 塔 Z 与模型层不同、之后回零件时：回抽 → 沿刚打的冲刷行退回擦嘴 → 竖直升到安全高度 → 在该高度移到零件落点正上方 → 竖直落到模型层；恢复回抽留给片段开头。
        // Core 的写法（塔边落到模型层、贴层面横移）只在其后不是零件片段时保留。同高时照旧走塔段末的擦嘴路径。
        if (nextStart is Point2 landing && z != current)
        {
            // 回抽照普通塔出口，沿最后一行冲刷边擦边回抽（同 RetractLeavingTower）；擦嘴点出了塔占地或没有路径时原地回抽。
            // 抬升照普通塔"边走边抬"：从塔面起朝落点走，在至多 20 mm 的水平距离内升到安全高度（只升不降；校验器对这种从塔面起步的上升离塔不留 0.4 mm 余量）。
            TaskTranslation tr = _job.Objects.Translation;
            RetractWipingOnLaneTower(lane, b, fil);

            Point2 land = tr.ToBed(landing);
            long safeZ = Math.Max(current, topAfter) + LaneClearanceNm;
            double runNm = _m.X is long px && _m.Y is long py ? LaneSlopeRunNm(lane, px, py, current - z) : 0;
            if (runNm >= 1_000_000 && _m.X is long x0 && _m.Y is long y0)
            {
                double len = Math.Sqrt((((double)land.X - x0) * (land.X - x0)) + (((double)land.Y - y0) * (land.Y - y0)));
                double k = len > 0 ? Math.Min(1.0, runNm / len) : 1.0;
                var mid = new Point2(x0 + (long)Math.Floor(((land.X - x0) * k) + 0.5), y0 + (long)Math.Floor(((land.Y - y0) * k) + 0.5));
                Emit(_m.TryMove(_buf, mid.X, mid.Y, safeZ, 0, travelF, out int mn2), mn2, "U1-TCO: rising to the safe height while leaving");
            }
            else
            {
                Emit(_m.TryZ(_buf, safeZ, travelF, out int un2), un2, "U1-TCO: up to the safe height over the lane tower");
            }

            Emit(_m.TryMove(_buf, land.X, land.Y, null, 0, travelF, out int ln), ln, "U1-TCO: over the next print point");
            Emit(_m.TryZ(_buf, nextZ ?? current, travelF, out int en), en, "U1-TCO: down to the model layer");
            _towerExit = null;
            if (_towerSkippedNm != 0)
            {
                _acc.Add(_tool.Value, _towerSkippedNm);
                _towerSkippedNm = 0;
            }

            _lastPath = null;
            _lastRole = ExtrusionRole.PrimeTower;
            _inTower = true;
            CrossingAfterTower();
            return;
        }

        // 离塔判定照原版的浮点口径〔Core LaneIntegration.cpp；LaneTower.cpp〕：模型层 Z 为逐层累加的 double，塔顶取各来访 print_z（float）
        // 与文本中上升行的 Z 之大者；恰好高出 0.5 mm 时结果随累加误差而定。
        if (_laneModelZ <= LaneTopAfterD(lane, b) + (LaneLeaveMarginNm / 1e6))
        {
            double side = lane.SideMm;
            (double ex, double ey) = b.End;
            double[] gaps = [ex, side - ex, ey, side - ey];
            int k = 0;
            for (int i = 1; i < 4; i++)
            {
                k = gaps[i] < gaps[k] ? i : k;
            }

            // 远塔有一边整个物体包围盒都在其外：从那边离开，此后在模型层去物体的空驶不再越过塔。
            if (lane.Parts is { } p && (p.MinX, p.MinY, p.MaxX, p.MaxY) != (0, 0, 0, 0))
            {
                k = p.MaxX <= 0 ? 0 : p.MinX >= side ? 1 : p.MaxY <= 0 ? 2 : p.MinY >= side ? 3 : k;
            }

            // 离塔点在含肋外形包围盒之外热块半宽 + 1 mm：领先时在安全高度横移出热块带，到带外才落到模型层。Core 为塔外 3 mm。该点出了可打印区时按离边远近换下一边。
            (double fx0, double fy0, double fx1, double fy1) = lane.Footprint;
            const double Off = Machine.U1PauseRoute.BlockRadiusMm + 1;
            Point2 OffPoint(int edge)
            {
                double ox = ex, oy = ey;
                if (edge < 2)
                {
                    ox = edge % 2 == 0 ? fx0 - Off : fx1 + Off;
                }
                else
                {
                    oy = edge % 2 == 0 ? fy0 - Off : fy1 + Off;
                }

                return new(LaneNm(ox + lane.XMm), LaneNm(oy + lane.YMm));
            }

            Geo.BoundingBox2 bed = _s.PrintableAreaBed;
            bool InBed(Point2 q) => bed.IsEmpty || (q.X >= bed.Min.X && q.X <= bed.Max.X && q.Y >= bed.Min.Y && q.Y <= bed.Max.Y);
            Point2 off = OffPoint(k);
            if (!InBed(off))
            {
                foreach (int edge in System.Linq.Enumerable.OrderBy(LaneEdges, e => gaps[e]))
                {
                    if (InBed(OffPoint(edge)))
                    {
                        off = OffPoint(edge);
                        break;
                    }
                }
            }

            RetractWipingOnLaneTower(lane, b, fil);
            Emit(_m.TryZ(_buf, Math.Max(current, topAfter) + LaneClearanceNm, travelF, out int un), un, "U1-TCO: up to the safe height over the lane tower");
            Emit(_m.TryMove(_buf, off.X, off.Y, null, 0, travelF, out int mn), mn, "U1-TCO: off the lane tower");
            Emit(_m.TryZ(_buf, current, travelF, out int dn), dn, "U1-TCO: down to the model layer");
            _towerExit = null;
        }
        else if (z != current)
        {
            RetractWipingOnLaneTower(lane, b, fil);
            Emit(_m.TryZ(_buf, current, travelF, out int bn), bn);
            DeretractCurrent(fil);
            _towerExit = null;
        }
        else
        {
            // 同高：下一次回抽沿塔段末的挤出擦嘴（原版 m_wipe.path = tcr.wipe_path）。
            TaskTranslation t = _job.Objects.Translation;
            var path = new List<Point2>(b.WipePath.Count);
            foreach ((double X, double Y) q in b.WipePath)
            {
                path.Add(t.ToInternal(lane.ToBed(q)));
            }

            _towerExit = path.Count >= 2 ? [.. path] : null;
            _towerExitTowerFeed = 0;
        }

        if (_towerSkippedNm != 0)
        {
            _acc.Add(_tool.Value, _towerSkippedNm);
            _towerSkippedNm = 0;
        }

        _lastPath = null;                                                // 塔路径不作擦嘴路径
        _lastRole = ExtrusionRole.PrimeTower;
        _inTower = true;
        CrossingAfterTower();
    }

    /// <summary>事件 <paramref name="eventIndex"/> 之前塔上打到的最高 Z（底座与此前各次塔内来访的进塔 Z 与上升 Z）〔Core LaneTower.cpp lane_top_before〕。</summary>
    // 本次来访之后的塔顶（原版口径的 double）：底座、之前各塔内来访与本次的 float print_z、上升行 Z（3 位小数文本读回）取大。
    private static double LaneTopAfterD(LaneTowerPlan lane, LaneBlock current)
    {
        static double Visit(LaneBlock v) => Math.Max((float)v.PrintZ, v.EndZ is double e ? LaneNm(e) / 1e6 : 0);
        double top = Visit(lane.Base);
        if (ReferenceEquals(current, lane.Base))
        {
            return top;
        }

        foreach (LaneBlock v in lane.Visits)
        {
            if (ReferenceEquals(v, current))
            {
                break;
            }

            if (v.InTower)
            {
                top = Math.Max(top, Visit(v));
            }
        }

        return Math.Max(top, Visit(current));
    }

    private static long LaneTopBefore(LaneTowerPlan lane, int eventIndex)
    {
        long top = LaneNm(lane.Base.PrintZ);
        for (int i = 0; i < eventIndex; i++)
        {
            LaneBlock v = lane.Visits[i];
            if (v.InTower)
            {
                top = Math.Max(top, Math.Max(LaneNm(v.PrintZ), v.EndZ is double e ? LaneNm(e) : 0));
            }
        }

        return top;
    }
}
