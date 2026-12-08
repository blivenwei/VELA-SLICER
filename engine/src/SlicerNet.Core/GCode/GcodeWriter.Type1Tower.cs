using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text;
using SlicerNet.Core.Config;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Paths;
using SlicerNet.Core.Slicing;
using SlicerNet.Core.ToolChange;
using SlicerNet.Core.ToolChange.Type1;

namespace SlicerNet.Core.GCode;

/// <summary>
/// type1 擦拭塔的写出（原版 <c>WipeTowerIntegration</c> 的 type1 一支照译）〔Lix 3bd21e04 GCode.cpp〕。塔块文本照原版后处理（旋转、平移、去重 XY）后逐行写入，
/// 三个占位行 <c>[filament_end_gcode]</c> / <c>[change_filament_gcode]</c> / <c>[filament_start_gcode]</c> 处由写出器写出对应片段（占位行剩下的换行写成一行空行）。
/// 回抽、空驶、模板求值、换刀行沿用 type2 的写出器设施。现由 <c>WIPE_TOWER_TYPE</c> 在写出之前拒切 type1，<see cref="ToolchangePlan.Type1Tower"/> 恒为 null，本文件在生产路径上走不到。
/// </summary>
internal sealed partial class GcodeWriter
{

    /// <summary><c>m_layer_idx</c>：塔层号，初值 −1，有塔的层开头加 1〔GCode.hpp〕。</summary>
    private int _t1LayerIdx = -1;

    /// <summary><c>m_tool_change_idx</c>：本塔层已写的塔块数。</summary>
    private int _t1ToolChangeIdx;

    /// <summary><c>m_is_first_print</c>：每层开头置真〔GCode.cpp〕，延时摄影 / 缠绕检测时本层第一次进塔先写第 0 块后置假。</summary>
    private bool _t1IsFirstPrint = true;

    /// <summary><c>m_compacted_tower_z</c>（只在跳过稀疏层时求，G-code 坐标 mm）〔GCode.hpp〕。</summary>
    private float[]? _t1CompactedZ;

    /// <summary><c>m_toolchange_count</c>：塔块确实换了刀时加 1；换料模板的 <c>toolchange_count</c> 为它加 1。初始换料已计 1（同 type2 的计数约定）。</summary>
    private int _t1ToolchangeCount = 1;

    /// <summary>最近一次 type1 换料模板求值时原版注入的塔相关变量（<see cref="Type1ChangeVariables"/>）。未接入模板变量注入：宏模块把这些变量登记为不提供，模板引用即 P2
    /// <c>MACRO_UNSUPPORTED_VAR</c> 拒切，U1 模板不引用；这里只留作核对（已知差异）。</summary>
    internal Type1ChangeVariables? Type1LastChangeVariables { get; private set; }

    /// <summary>原版 <c>EPSILON</c> = 1e-4〔libslic3r.h〕。</summary>
    private const double Type1Epsilon = 1e-4;

    /// <summary>正在写的 type1 换刀步骤对应的事件下标（换刀写出 T 行时登记为预热需求的锚点，见 <c>_anchors</c>）。</summary>
    private int? _t1PendingEvent;

    /// <summary>type1 作业的写出前核对：type1 不出起打预挤，初始耗材取 <c>first_extruder()</c>，开打模板之后立即 <c>set_extruder</c>（即 <see
    /// cref="WriteInitialToolchange"/>），<c>finalize</c> 不写最终清料。分道塔与 type1 互斥。</summary>
    private void Type1CheckPlan(Type1WriteInput t1)
    {
        ToolchangePlan plan = _job.Plan!;
        if (plan.Priming is not null)
        {
            throw new InvalidOperationException("type1 wipe tower with start priming (the original primes only for type2, GCode.cpp 4449)");
        }

        if (plan.FinalCp is not null)
        {
            throw new InvalidOperationException("type1 wipe tower with a final purge block (the original writes it only for type2, GCode.cpp 2349)");
        }

        if (plan.Lane is not null || plan.Towers.Length > 0)
        {
            throw new InvalidOperationException("type1 wipe tower together with a type2 / lane tower plan");
        }

        if (t1.Ordering is { } ord && plan.Initial is InitialToolchange init && init.Filament.Value != Type1InitialFilament(ord))
        {
            throw new InvalidOperationException("type1 initial filament differs from first_extruder() (GCode.cpp 3521, 3543)");
        }

        // 跳过稀疏层时压缩塔各层的 Z 先求好〔GCode.hpp〕。
        _t1CompactedZ = t1.SparseLayersSkipped ? Type1TowerText.ComputeCompactedTowerZ(t1.Tower.Layers, t1.ZOffset) : null;
    }

    /// <summary>type1 初始耗材 = <c>tool_ordering.first_extruder()</c>：不论有无塔、是否预挤〔GCode.cpp 的非 type2 一支〕。</summary>
    internal static int Type1InitialFilament(IType1Ordering ordering) => ordering.FirstFilament;

    /// <summary>占位符 <c>has_single_extruder_multi_material_priming</c>：type1 恒假〔GCode.cpp〕。宏模块不提供此变量（引用即拒切）。</summary>
    internal static bool Type1HasSemmPriming => false;

    /// <summary>
    /// 层开头：<c>set_is_first_print(true)</c>；本层有塔（<c>layer_tools.has_wipe_tower</c>）时 <c>next_layer()</c>。返回本层是否有塔。
    /// 有工具次序时按 print_z 找本层（差 &lt; EPSILON）；没有时按塔块层数顺序取（流水线恒给出工具次序，ToolchangePlanStage.Type1；没有只出现在直接构造的输入）。
    /// </summary>
    private bool Type1BeginLayer(Type1WriteInput t1, OutputLayer layer)
    {
        _t1IsFirstPrint = true;
        bool has;
        if (t1.Ordering is { } ord)
        {
            double z = layer.ZNm / 1e6;
            has = false;
            foreach (Type1LayerTools lt in ord.Layers)
            {
                if (Math.Abs(lt.PrintZ - z) < Type1Epsilon)
                {
                    has = lt.HasWipeTower;
                    break;
                }
            }
        }
        else
        {
            has = _t1LayerIdx + 1 < t1.Tower.Layers.Count;
        }

        if (has)
        {
            _t1LayerIdx++;
            _t1ToolChangeIdx = 0;
        }

        return has;
    }

    /// <summary>一次塔步骤（原版 process_layer 对层内每个耗材：<c>is_empty_wipe_tower_gcode</c> 为假时 <c>tool_change(extruder_id,
    /// finish_layer)</c>）。<paramref name="finishLayer"/> = 本层最后一个塔步骤。</summary>
    private void WriteType1Step(Type1WriteInput t1, int filamentId, bool finishLayer, OutputLayer layer)
    {
        if (Type1IsEmptyTowerGcode(t1, filamentId, finishLayer))
        {
            return;
        }

        Type1ToolChange(t1, filamentId, finishLayer, layer);
    }

    /// <summary>本步骤是 type1 塔换刀：经塔的换刀（<see cref="PurgeDest.Tower"/>）。离网格层上的换刀没有塔片，照原版走普通换刀路径，不取塔块。</summary>
    internal static bool Type1TowerToolchange(LayerStep s, ReadOnlySpan<ToolchangeEvent> events) =>
        s.Kind == LayerStepKind.Toolchange && events[s.Index].Dest == PurgeDest.Tower;

    /// <summary>本层有 type1 塔步骤（经塔的换刀或收层）。</summary>
    internal static bool Type1HasTowerStep(ReadOnlySpan<LayerStep> steps, ReadOnlySpan<ToolchangeEvent> events)
    {
        foreach (LayerStep s in steps)
        {
            if (s.Kind == LayerStepKind.TowerClosure || Type1TowerToolchange(s, events))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>第 <paramref name="i"/> 步之后本层再无塔步骤（经塔的换刀或单独的收层）：原版 <c>extruder_id == layer_extruders.back()</c> 的 finish_layer。</summary>
    internal static bool Type1LastTowerStep(ReadOnlySpan<LayerStep> steps, ReadOnlySpan<ToolchangeEvent> events, int i)
    {
        bool separate = Type1ClosureIsSeparate(steps, events);
        for (int k = i + 1; k < steps.Length; k++)
        {
            if (Type1TowerToolchange(steps[k], events) || (separate && steps[k].Kind == LayerStepKind.TowerClosure))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>本层的收层步骤单独成一次 tool_change：本层没有经塔的换刀时为真。有换刀时原版的收层并在最后一次换刀的塔块里，规划给出的收层步骤不写。</summary>
    internal static bool Type1ClosureIsSeparate(ReadOnlySpan<LayerStep> steps, ReadOnlySpan<ToolchangeEvent> events)
    {
        foreach (LayerStep s in steps)
        {
            if (Type1TowerToolchange(s, events))
            {
                return false;
            }
        }

        return true;
    }

    private bool Type1NeedToolchange(int filamentId) => _tool.Value != filamentId;

    /// <summary><c>is_empty_wipe_tower_gcode</c>〔GCode.cpp〕：本次调用不写塔段时为真。塔块不够时照原版报错。</summary>
    private bool Type1IsEmptyTowerGcode(Type1WriteInput t1, int filamentId, bool finishLayer)
    {
        IReadOnlyList<IReadOnlyList<Type1ToolChangeResult>> tc = t1.Tower.Layers;
        if (_t1LayerIdx < 0)
        {
            throw new InvalidOperationException("type1 tower step before the first tower layer (m_layer_idx < 0)");
        }

        if (_t1LayerIdx >= tc.Count)
        {
            return true;
        }

        bool ignoreSparse = Type1LayerIgnored(t1, tc[_t1LayerIdx]);
        if (Type1FirstPrintForced(t1) && _t1IsFirstPrint)
        {
            return false;
        }

        if (Type1NeedToolchange(filamentId) || finishLayer)
        {
            if (!(_t1ToolChangeIdx < tc[_t1LayerIdx].Count))
            {
                throw new InvalidOperationException("Wipe tower generation failed, possibly due to empty first layer.");
            }

            if (!ignoreSparse)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>本塔层的塔块不写（<c>ignore_sparse</c>）：开 <c>wipe_tower_no_sparse_layers</c> 时为稀疏层，否则为并入上面较厚层的层。写出器与层时间模型共用（跳过的塔块不计层时间）。</summary>
    internal static bool Type1LayerIgnored(Type1WriteInput t1, IReadOnlyList<Type1ToolChangeResult> layer) =>
        t1.SparseLayersSkipped ? Type1TowerText.LayerIsSparse(layer) : Type1TowerText.LayerIsCombinedAway(layer);

    /// <summary>延时摄影或缠绕检测开着：每层第一次塔调用照写本层第 0 块，不论是否跳层〔GCode.cpp〕。</summary>
    internal static bool Type1FirstPrintForced(Type1WriteInput t1) => t1.EnableTimelapsePrint || t1.EnableWrappingDetection;

    /// <summary><c>tool_change</c> 的 type1 一支〔GCode.cpp〕。Local-Z 未规划换刀不在本块。</summary>
    private void Type1ToolChange(Type1WriteInput t1, int filamentId, bool finishLayer, OutputLayer layer)
    {
        IReadOnlyList<IReadOnlyList<Type1ToolChangeResult>> tc = t1.Tower.Layers;
        if (_t1LayerIdx >= tc.Count)
        {
            return;
        }

        IReadOnlyList<Type1ToolChangeResult> layerTc = tc[_t1LayerIdx];

        // 塔层在哪个 Z 打：−1 为不改 Z（稀疏层的塔跟着物体层）。
        double wipeTowerZ = -1;
        bool ignoreSparse = Type1LayerIgnored(t1, layerTc);   // 稀疏层（开不留稀疏层）或并入上面较厚的层：本层塔块不写
        if (t1.SparseLayersSkipped)
        {
            wipeTowerZ = _t1CompactedZ![_t1LayerIdx];
        }

        if (Type1FirstPrintForced(t1) && _t1IsFirstPrint)
        {
            WriteType1Tcr(t1, layerTc[0], layerTc[0].NewTool, wipeTowerZ, layer);
            _t1ToolChangeIdx++;
            _t1IsFirstPrint = false;
        }

        if (Type1NeedToolchange(filamentId) || finishLayer)
        {
            if (!(_t1ToolChangeIdx < layerTc.Count))
            {
                throw new InvalidOperationException("Wipe tower generation failed, possibly due to empty first layer.");
            }

            if (!ignoreSparse)
            {
                Type1RealignToolChangeIdx(layerTc, filamentId);
                WriteType1Tcr(t1, layerTc[_t1ToolChangeIdx++], filamentId, wipeTowerZ, layer);
            }
        }
    }

    /// <summary><c>realign_nominal_toolchange_idx</c>〔GCode.cpp〕：当前塔块换入的不是所求耗材时，从当前位置往后、再从头找第一块换入该耗材的塔块。</summary>
    private void Type1RealignToolChangeIdx(IReadOnlyList<Type1ToolChangeResult> toolchanges, int requested)
    {
        if (requested < 0 || _t1LayerIdx < 0 || toolchanges.Count == 0)
        {
            return;
        }

        if (_t1ToolChangeIdx < toolchanges.Count && toolchanges[_t1ToolChangeIdx].NewTool == requested)
        {
            return;
        }

        int Find(int start)
        {
            for (int i = Math.Min(start, toolchanges.Count); i < toolchanges.Count; i++)
            {
                if (toolchanges[i].NewTool == requested)
                {
                    return i;
                }
            }

            return -1;
        }

        int m = Find(Math.Max(0, _t1ToolChangeIdx));
        if (m < 0)
        {
            m = Find(0);
        }

        if (m >= 0)
        {
            _t1ToolChangeIdx = m;
        }
    }

    /// <summary>
    /// 写一块 type1 塔结果（原版 <c>append_tcr</c>）。<paramref name="z"/> 为塔层的 G-code Z（含 <c>z_offset</c>），−1 为按当前 Z。
    /// </summary>
    private void WriteType1Tcr(Type1WriteInput t1, Type1ToolChangeResult tcr, int newFilamentId, double z, OutputLayer layer)
    {
        if (newFilamentId != -1 && newFilamentId != tcr.NewTool)
        {
            throw new InvalidOperationException(string.Format(CultureInfo.InvariantCulture,
                "Error: WipeTowerIntegration::append_tcr unexpected toolchange: layer_idx={0} tool_change_idx={1} requested={2} expected={3} initial={4}",
                _t1LayerIdx, _t1ToolChangeIdx, newFilamentId, tcr.NewTool, tcr.InitialTool));
        }

        bool isNozzleChange = tcr.NozzleChange.Gcode.Length > 0 && t1.ExtruderCount > 1;

        // 塔块文本以塔角为原点（预挤线除外）：旋转并平移全部挤出（后处理），起止点同样变换。
        float alpha = t1.RotationDeg / 180f * (float)Math.PI;
        Vector2 Transform(Vector2 pt) => Type1TowerText.TransformWtPt(pt, alpha, t1.Position, t1.Tower.RibOffset);

        Vector2 startPos = tcr.StartPos;
        Vector2 endPos = tcr.EndPos;
        Vector2 toolChangeStartPos = startPos;
        if (tcr.IsToolChange)
        {
            toolChangeStartPos = tcr.ToolChangeStartPos;
        }

        if (!tcr.Priming)
        {
            startPos = Transform(startPos);
            endPos = Transform(endPos);
            toolChangeStartPos = Transform(toolChangeStartPos);
        }

        Vector2 basePos = tcr.Priming ? Vector2.Zero : t1.Position;
        var wipeTowerOffset = new Vector2(basePos.X + t1.Tower.RibOffset.X, basePos.Y + t1.Tower.RibOffset.Y);
        float wipeTowerRotation = tcr.Priming ? 0f : alpha;
        string tcrRotatedGcode = Type1TowerText.PostProcessWipeTowerMoves(tcr, wipeTowerOffset, wipeTowerRotation, t1.ExtruderOffsets, t1.SingleExtruderMultiMaterial);

        // 进塔前的对象片段出口一律回抽（同 type2 第 1 步；原版由 retract() / 换刀回抽完成，标签结束在其后的 add_object_end_labels）。
        CheckOutsideObject(_openSegment is not null, _segmentStopWritten, "type1 tower block");
        // 空驶加速度不在此写：原版由 travel_to 开头写〔GCode.cpp〕，在换刀回抽、擦嘴、抬升之后（见 Type1EnterTower / Type1RouteHead / Type1RouteTail）。
        bool travelFirst = !tcr.Priming && tcr.IsFinishFirst;
        if (!travelFirst && _openSegment is null && _deferredLift is { LayerChange: true } && tcrRotatedGcode.Contains("[filament_end_gcode]", StringComparison.Ordinal))
        {
            // 换层出口推迟的抬升交给本塔块：原版换层只把写出器 Z 设为新层，不写行；塔块 filament_end 段的换刀回抽带立即抬升，自新层层顶抬起〔Lix 3bd21e04 GCode.cpp change_layer〕。换层出口的区间到此为止，推迟的纯 Z 不补写。
            _deferredLift = null;
            _afterExit = false;
            _t1LayerLiftBase = layer.ZNm;
            Stream.MarkTowerlessToolchangeStart();
        }
        else if (!travelFirst && _openSegment is not null && _deferredLift is null && tcrRotatedGcode.Contains("[filament_end_gcode]", StringComparison.Ordinal))
        {
            // 层内换刀块：原版在片段内 retract(换刀, …, 立即抬升)（含擦嘴，回抽到 r_tc）之后才写结束标签，照此写；filament_end 段的换刀回抽与立即抬升随之为空。
            bool spiralLiftAtEntry = _s.Filament(_tool).ZHopType is ZHopType.Auto or ZHopType.Spiral or ZHopType.Slope;
            Type1CloseForToolchangeBlock(_s.Filament(_tool), tcr.IsToolChange && !isNozzleChange, layer, spiralLiftAtEntry);
        }
        else
        {
            ExitSegment(ExitKind.Forced, _subZ ?? _passZ ?? layer.ZNm, null, null, deferLift: travelFirst && DeferTowerLift());
            Stream.MarkTowerBlockStart();
        }

        int w1BlockStart = Stream.Lines.Count;
        FilamentSettings fil = _s.Filament(_tool);

        // 换刀块自己会到起点：只有先打稀疏区（is_finish_first）时才在这里移到塔上。
        if (travelFirst)
        {
            WriteAccel(null, layer.Index == 0);                          // EnterTower 内回抽在前，加速度仍写在其前（同 type2）
            EnterTower(Type1Internal(startPos), layer, fil);              // retract() + travel_to(start_pos, "Travel to a Wipe Tower")
            DeretractCurrent(fil);                                       // unretract()
        }

        long curNm = _m.Z ?? throw new InvalidOperationException("type1 tower block with unknown Z");
        if (_t1LayerLiftBase is long lb && lb > curNm)
        {
            curNm = lb;                                                  // 原版写出器 Z 已是新层（换层只改位置不写行）
        }
        double currentZ = (curNm + _s.ZOffsetNm) / 1e6;
        if (z == -1.0)
        {
            z = currentZ;
        }

        // 跳过稀疏层的防撞：喷嘴还在物体上方时不降到压缩塔，推迟到移到塔上之后。
        bool deferCompactedDescend = t1.SparseLayersSkipped && !tcr.Priming && !tcr.IsFinishFirst && (currentZ - z) > Type1Epsilon;
        if (!Type1IsApprox(z, currentZ) && !deferCompactedDescend)
        {
            RetractInPlace(fil);
            Emit(_m.TryZ(_buf, Type1ZNm(z), Type1TravelZFeed(), out int dn), dn, "Travel down to the last wipe tower layer.");
            DeretractCurrent(fil);
        }

        // 塔压缩到物体之下：不带 Z 的挤出之前都要先降回去。
        bool compactedBelowObject = t1.SparseLayersSkipped && z >= 0.0 && ((double)tcr.PrintZ - z) > Type1Epsilon;
        bool spiralLift = fil.ZHopType is ZHopType.Auto or ZHopType.Spiral or ZHopType.Slope;
        bool usedTravelAvoidPerimeter = t1.PrimeTowerSkipPoints;
        if (isNozzleChange && !tcr.NozzleChange.IsExtruderChange)
        {
            usedTravelAvoidPerimeter = false;
        }

        // 塔块高度标记（合并稀疏层时）在塔块文本之前：先留一行占位，占位替换完后按整块文本判定，写成标记或删去。
        int heightTagLine = Type1HeightTagNeeded(t1, tcr) ? Stream.Lines.Count : -1;
        if (heightTagLine >= 0)
        {
            _e.Blank();
        }

        // 塔块文本逐行写入；占位行处写对应片段，片段之后留一行空行（替换后剩下的换行）。
        var change = new Type1ChangeState { From = _tool };
        foreach (string line in Type1TowerText.Lines(tcrRotatedGcode))
        {
            switch (line)
            {
                case "[filament_end_gcode]":
                    WriteType1EndSection(t1, tcr, layer, z, compactedBelowObject, isNozzleChange, spiralLift, wipeTowerOffset, wipeTowerRotation, Transform);
                    _e.Blank();
                    break;
                case "[change_filament_gcode]":
                    WriteType1ChangeSection(t1, tcr, newFilamentId, layer, z, toolChangeStartPos, usedTravelAvoidPerimeter, change);
                    _e.Blank();
                    break;
                case "[filament_start_gcode]":
                    WriteType1StartSection(t1, tcr, newFilamentId, layer, z, toolChangeStartPos, usedTravelAvoidPerimeter, compactedBelowObject, change);
                    _e.Blank();
                    break;
                default:
                    Type1EngineText(Type1TowerText.UnescapeCStyle(line) + "\n");
                    break;
            }
        }

        if (_t1LayerLiftBase is not null && _m.Z is long zNow && zNow < curNm)
        {
            // 交给本塔块的换层抬升没有写出（不可抬升）：塔块挤出会落在上一层层顶，fail-closed。
            throw new InvalidOperationException("type1 tower block took over the layer-change lift but never moved to the new layer");
        }

        _t1LayerLiftBase = null;
        if (heightTagLine >= 0)
        {
            Type1TowerHeightTag(tcr, heightTagLine);
        }

        if (change.ToolWritten)
        {
            _t1ToolchangeCount++;
        }

        if (newFilamentId >= 0)
        {
            WriteFilamentPressureAdvance(new FilamentId(newFilamentId));
        }

        // 虚移到塔块终点：只改写出器位置，不写行。
        Point2 endBed = Type1Bed(endPos);
        _m.AssumeXy(endBed.X, endBed.Y);
        fil = _s.Filament(_tool);
        if (!Type1IsApprox(z, currentZ))
        {
            RetractInPlace(fil);                                         // writer().retract()
            Emit(_m.TryZ(_buf, curNm, Type1TravelZFeed(), out int un), un, "Travel back up to the topmost object layer.");
            DeretractCurrent(fil);                                       // writer().unretract()
        }
        else
        {
            // 准备之后的擦嘴：沿塔块的擦嘴路径（不加盘原点），随即 retract(false, false, auto_lift_type, true)：擦嘴、回抽、立即抬升。
            var path = new Point2[tcr.WipePath.Count];
            for (int i = 0; i < path.Length; i++)
            {
                path[i] = Type1Internal(Transform(tcr.WipePath[i]));
            }

            _towerExit = path;
            _towerExitTowerFeed = 0;
            Type1RetractLeavingTower(t1, fil, false);
            Type1EagerLift(layer, fil, spiralLift);
        }

        // 离塔：塔路径不作擦嘴路径，之后的物体路径照写类型标记（use_external_mp_once）。
        _lastPath = null;
        _lastRole = ExtrusionRole.PrimeTower;
        _inTower = true;
        CrossingAfterTower();
        Type1RecordTowerPaths(w1BlockStart, layer, tcr);
    }

    // 换层出口推迟的抬升交给本塔块时的新层层顶（打印坐标 nm）：第一次立即抬升自此抬起，用后清除。
    private long? _t1LayerLiftBase;

    // W-1 用：type1 塔块挤出段的解析游标（整条写出流只解析一遍）。
    private GcodeTextParser.State _t1W1State;
    private int _t1W1Parsed;

    /// <summary>W-1 守恒检查并入 type1 塔块的挤出段（同分道塔 <see cref="LanePaths"/>：塔块不在 P7t 塔计划中）：照 W-1 的同一解析与坐标换算登记本块（<paramref name="blockStart"/>
    /// 起）每条带 E 的直线段，归属塔 0。type1 与分道塔互斥，共用同一张表。</summary>
    private void Type1RecordTowerPaths(int blockStart, OutputLayer layer, Type1ToolChangeResult tcr)
    {
        // 线宽只作索引的段属性（W-1 只比几何）：取本块挤出的线宽，没有时取塔层高。
        long width = layer.ThicknessNm;
        foreach (Type1Extrusion x in tcr.Extrusions)
        {
            if (x.Width > 0)
            {
                width = Type1Nm(x.Width);
                break;
            }
        }

        TaskTranslation t = _job.Objects.Translation;
        GcStream.LineList lines = Stream.Lines;
        for (; _t1W1Parsed < lines.Count; _t1W1Parsed++)
        {
            GcStreamLine l = lines[_t1W1Parsed];
            bool record = _t1W1Parsed >= blockStart && l.Section == StreamSection.Layers && l.Origin == LineOrigin.Engine;
            Record(l, l.Text, record);
            foreach (byte[] after in l.After)
            {
                Record(l, after, record);
            }
        }

        void Record(GcStreamLine owner, ReadOnlySpan<byte> bytes, bool record)
        {
            GcodeTextParser.Line p = GcodeTextParser.Parse(Encoding.ASCII.GetString(bytes), ref _t1W1State);
            if (!record || p.Kind != GcodeTextParser.LineKind.Motion || !p.HasXy || p.IsArc || p.E is not decimal e || e <= 0
                || p.FromX is not decimal fx || p.FromY is not decimal fy || p.ToX is not decimal tx || p.ToY is not decimal ty)
            {
                return;
            }

            Point2 off = _s.HeadOffset(owner.Tool);
            Point2 a = t.ToInternal(new Point2(WriterConservationCheck.Nm(fx) + off.X, WriterConservationCheck.Nm(fy) + off.Y));
            Point2 b = t.ToInternal(new Point2(WriterConservationCheck.Nm(tx) + off.X, WriterConservationCheck.Nm(ty) + off.Y));
            int outputLayer = owner.OutputLayer;
            if (!_lanePaths.TryGetValue(outputLayer, out List<ExtrusionPath>? written))
            {
                written = [];
                _lanePaths[outputLayer] = written;
            }

            written.Add(new ExtrusionPath([a, b], false, width, layer.ThicknessNm, ExtrusionRole.PrimeTower, outputLayer == 0, default, null));
        }
    }

    /// <summary>append_tcr 中三个占位片段之间传递的状态。</summary>
    private sealed class Type1ChangeState
    {
        public FilamentId From { get; init; }

        /// <summary>换料模板非空（原版 <c>need_travel_after_change_filament_gcode</c>）。</summary>
        public bool NeedTravelAfterChange { get; set; }

        /// <summary>本块写出了换到新耗材的 T（模板自带或引擎补写）。</summary>
        public bool ToolWritten { get; set; }

        /// <summary>接口层换刀的模板温度覆盖。</summary>
        public int? InterfaceTemp { get; set; }

        /// <summary>换料模板展开文本的末位置（原版 <c>get_last_position_from_gcode</c>，内部坐标）；文本不带 XY 时为 null。</summary>
        public Point2? TemplateLastXy { get; set; }

        /// <summary>开跳点绕行写到的最后一个中间点（末点留给 filament_start 之后）；没有中间点时为 null。</summary>
        public Point2? RouteFrom { get; set; }

        /// <summary>绕行写完时的 Z（末点之前核对 filament_start 有没有动过喷嘴）。</summary>
        public long? RouteZ { get; set; }

        /// <summary>绕行第一段抬升后留到末点之后的落 Z。</summary>
        public MotionRequest? RouteDescend { get; set; }
    }

    /// <summary><c>[filament_end_gcode]</c> 片段：换刀回抽（带抬升）→ [换喷嘴] → 旧耗材的 filament_end。已知差异：原版 filament_end 在换刀回抽之前求值，这里在其后求值，U1 模板不引用
    /// position / e_retracted；M624 / M625 分对象标签本库未实现。</summary>
    private void WriteType1EndSection(Type1WriteInput t1, Type1ToolChangeResult tcr, OutputLayer layer, double z, bool compactedBelowObject, bool isNozzleChange,
        bool spiralLift, Vector2 wipeTowerOffset, float wipeTowerRotation, Func<Vector2, Vector2> transform)
    {
        FilamentSettings fil = _s.Filament(_tool);

        Type1Retract(fil, tcr.IsToolChange && !isNozzleChange);
        Type1EagerLift(layer, fil, spiralLift);

        if (isNozzleChange)
        {
            // 换喷嘴前移到其起点：已在压缩塔上时在压缩 Z 空驶，不先抬到物体层。
            bool compactInTowerNcTravel = compactedBelowObject && _m.Z is long mz && ((double)tcr.PrintZ - ((mz + _s.ZOffsetNm) / 1e6)) > Type1Epsilon;
            Type1EnterTower(Type1Internal(transform(tcr.NozzleChange.StartPos)), layer, fil, compactInTowerNcTravel ? Type1ZNm(z) : null);
            if (!compactInTowerNcTravel && compactedBelowObject)
            {
                Emit(_m.TryZ(_buf, Type1ZNm(z), Type1TravelZFeed(), out int nz), nz, "Descend to compacted wipe tower z (no sparse layers)");
            }

            DeretractCurrent(fil);
            Type1EngineText(Type1TowerText.TransformGcode(tcr.NozzleChange.Gcode, tcr.NozzleChange.StartPos, wipeTowerOffset, wipeTowerRotation));
            Point2 ncEnd = Type1Bed(transform(tcr.NozzleChange.EndPos));
            _m.AssumeXy(ncEnd.X, ncEnd.Y);
            var path = new Point2[tcr.NozzleChange.WipePath.Count];
            for (int i = 0; i < path.Length; i++)
            {
                path[i] = Type1Internal(transform(tcr.NozzleChange.WipePath[i]));
            }

            _towerExit = path;
            _towerExitTowerFeed = 0;
            Type1RetractLeavingTower(t1, fil, tcr.IsToolChange);
            Type1EagerLift(layer, fil, spiralLift);
        }

        TakeOver(Evaluate(WriterInsertionPoint.FilamentEnd, ELayer(layer), Type1Nm(tcr.PrintZ), filamentId: _tool, current: _tool));
        _ = t1;
    }

    /// <summary><c>[change_filament_gcode]</c> 片段：换料模板（空时只写 T）、换刀行、风扇恢复；开跳点时换料之后绕塔墙到块起点。换刀前的安全 Z / Y 与 T 时 Z 的复核同 type2（<see
    /// cref="WriteSafeZAndY"/>、<see cref="EvaluateChange"/>）。</summary>
    private void WriteType1ChangeSection(Type1WriteInput t1, Type1ToolChangeResult tcr, int newFilamentId, OutputLayer layer, double z, Vector2 toolChangeStartPos,
        bool usedTravelAvoidPerimeter, Type1ChangeState st)
    {
        FilamentId from = _tool;
        FilamentId to = newFilamentId >= 0 ? new FilamentId(newFilamentId) : _tool;
        FilamentSettings toFil = _s.Filament(to);

        // 接口层换刀：new_filament_temp 取接口温度（-1 时取 nozzle_temperature_range_high）。
        int? ifaceTemp = null;
        if (t1.EnableTowerInterfaceFeatures && tcr.IsContact)
        {
            int it = _job.Plan!.TowerInterface is { } ti && to.Value < ti.TempC.Length ? ti.TempC[to.Value] : -1;
            ifaceTemp = it == -1 ? toFil.NozzleTemperatureRangeHigh : it;
        }

        st.InterfaceTemp = ifaceTemp;
        Type1LastChangeVariables = Type1ChangeVariablesFor(t1, tcr, to, toolChangeStartPos, usedTravelAvoidPerimeter);

        bool needToolchange = tcr.Priming || (newFilamentId >= 0 && Type1NeedToolchange(newFilamentId));
        // 配置的 change_filament_gcode 原文非空才求值，并决定换料后是否回到块起点（不看展开结果）。
        bool hasChangeTemplate = _templates.HasTemplate(new TemplateCall(WriterInsertionPoint.ChangeFilament, from, ELayer(layer), Type1Nm(tcr.PrintZ), _m.GcodePosition(),
            TemplateRetracted(), new long[_retracted.Length], PreviousFilament: from, NextFilament: to));
        long? predicted = WriteSafeZAndY(layer.Index, withTemplate: hasChangeTemplate, ChangeMaxLayerZ(ELayer(layer), Type1Nm(tcr.PrintZ)));
        TemplateOutcome o = hasChangeTemplate
            ? EvaluateChange(from, to, ELayer(layer), Type1Nm(tcr.PrintZ), _t1ToolchangeCount + 1, layer.Index, predicted,
                beforeFirstTool: _s.ManualFilamentChange || !needToolchange ? null : () => WriteFanBeforeTool(from, to, GLayer(layer)), tempOverride: ifaceTemp,
                towerPath: true, contact: tcr.IsContact, allowMissingTool: true)   // 模板没有 T 时不报错，由下面补写 toolchange_command
            : MacroTemplateRunner.Empty(_retracted.Length);
        st.NeedTravelAfterChange = hasChangeTemplate;
        st.TemplateLastXy = o.ExitXyzNm is [long tx, long ty, ..] ? Type1InternalNm(new Point2(tx, ty)) : null;
        bool templateChangesTool = Type1TowerText.CustomGcodeChangesTool(o.Text, "T", to.Value);
        if (needToolchange)
        {
            _tool = to;
            _e.Tool = _tool;
            ReselectForTool();
        }

        int? anchor = templateChangesTool && o.FirstToolLine is int ftl && o.Text.Length > 0 ? _lastTemplateFirst + ftl + _lastToolShift : null;
        TakeOver(o);
        if (needToolchange)
        {
            if (!templateChangesTool || _s.ManualFilamentChange)
            {
                if (!_s.ManualFilamentChange)
                {
                    WriteFanBeforeTool(from, to, GLayer(layer));
                }

                if (hasChangeTemplate && o.Text.Length > 0 && o.FirstToolLine is null)
                {
                    LiftForAppendedTool();
                }

                WriteToolSelect(to);
                AssertToolZ(Stream.Lines.Count - 1, layer.Index);
                anchor ??= Stream.Lines.Count - 1;
                if (hasChangeTemplate && !tcr.Priming && !_s.ManualFilamentChange && o.FirstToolLine is null)
                {
                    NoteTemplateWithoutTool(to, _t1ToolchangeCount + 1, layer.Index);
                }
            }

            if (_t1PendingEvent is int ev && anchor is int a)
            {
                _anchors[ev] = a;
            }

            st.ToolWritten = templateChangesTool || !_s.ManualFilamentChange;
            AfterToolChange();
            SyncSnapshot();
            RecapAccelAfterToolChange(o);

            // 风扇恢复（原版 ;_FORCE_RESUME_FAN_SPEED 经冷却缓冲展开，同 type2 第 13 步）。
            (int part, int aux) = FanTargets(to, GLayer(layer));
            part = MinPwm(part);
            if (_s.AuxiliaryFan)
            {
                _e.CommentedLine("fan.aux", AuxFanComment(aux), GcEmitter.A("s", aux));
                _auxFan = aux;
            }

            _e.CommentedLine("fan.part", PartFanComment(part), GcEmitter.A("s", part));
            _partFan = part;
            _roleFanOn = false;
            ReassertZAfterPreextrude(o);
        }

        // 开跳点：换料之后从模板终点绕塔墙到块起点；绕行的中间点写在本片段末，末点（块起点）写在 filament_start 之后。
        if (st.NeedTravelAfterChange && usedTravelAvoidPerimeter)
        {
            RectNm avoid = Type1AvoidBox(t1);
            Point2 target = Type1Internal(toolChangeStartPos);
            Point2[] waypoints = Type1Route(st.TemplateLastXy ?? Type1RouteStartWithoutTemplateXy(target, avoid), target, avoid);
            Type1RouteHead(waypoints, layer, st);
        }
    }

    /// <summary>绕行的中间点（除末点外逐点 <c>travel_to</c>）：先回抽；换料模板之后位置不明时第一点只走 XY、随后落到层顶，位置已知时第一点照常抬升空驶；其后各点在第一段的抬升高度上平移，不落 Z（原版落 Z 在末点之后的恢复回抽前）。</summary>
    private void Type1RouteHead(Point2[] waypoints, OutputLayer layer, Type1ChangeState st)
    {
        if (waypoints.Length == 0)
        {
            return;                                                    // 直达：只有末点，整段写在 filament_start 之后
        }

        TaskTranslation t = _job.Objects.Translation;
        FilamentSettings fil = LiftFil(_s.Filament(_tool));
        double travelF = SpeedPlanner.FeedMmPerMin(SpeedPlanner.TravelSpeed(layer.Index == 0, _s));
        _travelComment = Type1StartPosComment;
        WriteAccel(null, layer.Index == 0);
        RetractInPlace(fil);
        MarkLift();
        int next = 0;
        Point2 from;
        if (_m.X is long x && _m.Y is long y && _m.Z is not null)
        {
            from = t.ToInternal(new Point2(x, y));
        }
        else
        {
            // 位置不明：同 EnterTower 位置不明一支：首层以上 Z 未知或低于层顶 + z_hop 时先升到该高度再走 XY，不在未知或偏低的高度平移。
            Point2 b = t.ToBed(waypoints[0]);
            long safeZ = layer.ZNm + Math.Max(fil.ZHopNm, 0);
            if (layer.Index > 0 && (_m.Z is not long zNow || zNow < safeZ))
            {
                Emit(_m.TryZ(_buf, safeZ, travelF, out int sz), sz, _travelComment);
            }

            Emit(_m.TryMove(_buf, b.X, b.Y, null, 0, travelF, out int xn), xn, _travelComment);
            Emit(_m.TryZ(_buf, layer.ZNm, null, out int zn), zn, _travelComment);   // 原版：模板高度平移到第一点后落到层顶，再抬升空驶

            from = waypoints[0];
            next = 1;
        }

        if (next < waypoints.Length)
        {
            _requests.Clear();
            TravelPlanner.TravelLift(from, waypoints[next], layer.ZNm, fil, travelF, 0, _requests);
            if (_requests.Count > 0 && _requests[^1].Kind == MotionKind.ZMove)
            {
                st.RouteDescend = _requests[^1];
                _requests.RemoveAt(_requests.Count - 1);
            }

            for (int i = next + 1; i < waypoints.Length; i++)
            {
                _requests.Add(new MotionRequest(MotionKind.Travel, waypoints[i].X, waypoints[i].Y, 0, true, false, 0, travelF));
            }

            EmitRequests(t);
        }

        st.RouteFrom = waypoints[^1];
        st.RouteZ = _m.Z;
    }

    /// <summary>
    /// 绕行的末点（wipe_next_start_point_str，写在 filament_start 之后）：已在绕行高度时平移到块起点再落 Z；
    /// 只经过第一点（未抬升）时照常抬升空驶到块起点、落 Z。
    /// </summary>
    private void Type1RouteTail(Point2 target, OutputLayer layer, FilamentSettings fil, Type1ChangeState st)
    {
        TaskTranslation t = _job.Objects.Translation;
        fil = LiftFil(fil);
        double travelF = SpeedPlanner.FeedMmPerMin(SpeedPlanner.TravelSpeed(layer.Index == 0, _s));
        _travelComment = Type1StartPosComment;
        WriteAccel(null, layer.Index == 0);
        Point2 from = st.RouteFrom!.Value;

        // filament_start 可能动过喷嘴（位置不明、XY 或 Z 与绕行末点不同）：不沿用绕行时的抬升状态，改走一般进塔。
        if (_m.X is not long cx || _m.Y is not long cy || _m.Z is not long cz || t.ToInternal(new Point2(cx, cy)) != from || cz != st.RouteZ)
        {
            Type1EnterTower(target, layer, fil, null);
            return;
        }

        RetractInPlace(fil);
        _requests.Clear();
        if (st.RouteDescend is MotionRequest d)
        {
            _requests.Add(new MotionRequest(MotionKind.Travel, target.X, target.Y, 0, true, false, 0, travelF));
            _requests.Add(d);
        }
        else
        {
            TravelPlanner.TravelLift(from, target, layer.ZNm, fil, travelF, 0, _requests);
        }

        EmitRequests(t);
        if (_m.Z != layer.ZNm)
        {
            Emit(_m.TryZ(_buf, layer.ZNm, null, out int zn), zn, TravelPlanner.RestoreZComment);
        }
    }

    /// <summary>
    /// 塔上的 <c>travel_to</c>：立即抬升之后写出器已在抬起状态（原版 <c>m_lifted</c>），空驶不再抬升，直线到目标再落到塔 Z〔GCodeWriter.cpp travel_to〕；
    /// 否则同 <see cref="EnterTower"/>。
    /// </summary>
    private void Type1EnterTower(Point2 target, OutputLayer layer, FilamentSettings fil, long? towerZ)
    {
        WriteAccel(null, layer.Index == 0);
        long tz = towerZ ?? layer.ZNm;
        if (_m.X is long && _m.Y is long && _m.Z is long z && z > Math.Max(tz, layer.ZNm) && !_inTower)
        {
            RetractInPlace(LiftFil(fil));
            Point2 b = _job.Objects.Translation.ToBed(target);
            double travelF = SpeedPlanner.FeedMmPerMin(SpeedPlanner.TravelSpeed(layer.Index == 0, _s));
            Emit(_m.TryMove(_buf, b.X, b.Y, null, 0, travelF, out int xn), xn, TowerTravelComment);
            if (tz < layer.ZNm)
            {
                DeretractCurrent(fil);                                   // 压缩塔层：同 EnterTower 的 will_go_down
                RetractInPlace(fil);
                double downFeed = SpeedPlanner.FeedMmPerMin(_s.TravelSpeedZ > 0 ? _s.TravelSpeedZ : SpeedPlanner.TravelSpeed(false, _s));
                Emit(_m.TryZ(_buf, tz, downFeed, out int dn), dn, "Travel down to the last wipe tower layer.");
            }
            else
            {
                Emit(_m.TryZ(_buf, tz, null, out int zn), zn, TravelPlanner.RestoreZComment);
            }

            return;
        }

        EnterTower(target, layer, fil, towerZ: towerZ);
    }

    /// <summary>塔块文本逐行写出，F 照原版冷却缓冲处理〔CoolingBuffer.cpp〕：G0 / G1 带 F 时与当前 F 比较，相同且行有移动时删去 F 字（只剩 <c>G1</c>
    /// 时整行不写），相同而行不移动时整行不写；不同时照写并登记（<see cref="MotionState.NoteFeedWritten"/>）。</summary>
    private void Type1EngineText(string text)
    {
        var sb = new StringBuilder(text.Length);
        int start = 0;
        while (start < text.Length)
        {
            int nl = text.IndexOf('\n', start);
            string line = text[start..nl];
            start = nl + 1;
            if (Type1CoolingFeed(line) is string kept)
            {
                sb.Append(kept).Append('\n');
            }
        }

        _e.EngineText(sb.ToString());
    }

    private string? Type1CoolingFeed(string line)
    {
        // G2 / G3 带 F 时同样按 TYPE_HAS_F 处理〔CoolingBuffer.cpp〕；只剩 G1 / G0 时整行不写的特例只对 G1 / G0。
        if (!(line.StartsWith("G1 ", StringComparison.Ordinal) || line.StartsWith("G0 ", StringComparison.Ordinal)
            || line.StartsWith("G2 ", StringComparison.Ordinal) || line.StartsWith("G3 ", StringComparison.Ordinal)))
        {
            return line;
        }

        int end = line.IndexOf(';', StringComparison.Ordinal);
        if (end < 0)
        {
            end = line.Length;
        }

        int fi = line.IndexOf(" F", 2, StringComparison.Ordinal);
        if (fi < 0 || fi >= end)
        {
            return line;
        }

        int fpos = fi + 2;
        long newFeed = Type1Atoi(line, fpos);
        if (_m.FeedValue is not double cur || (long)Math.Truncate(cur) != newFeed)
        {
            _m.NoteFeedWritten(newFeed);
            return line;
        }

        bool moves = false;
        for (int i = 2; i < end; i++)
        {
            if (line[i] is 'X' or 'Y' or 'Z' or 'E' or 'I' or 'J' && line[i - 1] is ' ' or '\t')   // 原版按移动长度判；塔块行带轴字即移动
            {
                moves = true;
                break;
            }
        }

        if (!moves)
        {
            return null;                                               // 不移动且 F 不变：整行不写
        }

        int f = fi;
        while (f > 0 && line[f] is ' ' or '\t')
        {
            f--;
        }

        int after = fpos;
        while (after < end && line[after] is not (' ' or ';'))
        {
            after++;
        }

        string head = line[..(f + 1)];
        string rest = line[after..];
        if (head is "G1" or "G0" && rest.Trim().Length == 0)
        {
            return null;
        }

        return head + rest;
    }

    /// <summary>C <c>atoi</c>：跳过前导空白，可带符号，读到第一个非数字为止。</summary>
    private static long Type1Atoi(string s, int i)
    {
        while (i < s.Length && s[i] is ' ' or '\t')
        {
            i++;
        }

        bool neg = false;
        if (i < s.Length && s[i] is '+' or '-')
        {
            neg = s[i] == '-';
            i++;
        }

        long v = 0;
        while (i < s.Length && s[i] is >= '0' and <= '9')
        {
            v = (v * 10) + (s[i] - '0');
            i++;
        }

        return neg ? -v : v;
    }

    /// <summary>原版换料后到块起点的空驶说明〔"Move to start pos"〕。</summary>
    private const string Type1StartPosComment = "Move to start pos";

    /// <summary>换料模板不带 XY 时绕行的起点。原版此时读到的 <c>gcode_last_pos</c> 未初始化；参照引擎实切（type1，开跳点）的 50 次换刀，绕行第一点都在塔右侧、与块起点同一行，照此取：避让框右边外 3 mm、块起点的
    /// Y（绕行两侧都在避让框外，不影响安全）。</summary>
    private static Point2 Type1RouteStartWithoutTemplateXy(Point2 target, RectNm avoid) => new(avoid.MaxX + 3_000_000, target.Y);

    /// <summary>G-code 坐标 nm（即床坐标，盘原点与 <c>origin()</c> 相消）→ 内部坐标。</summary>
    private Point2 Type1InternalNm(Point2 gcodeNm) => _job.Objects.Translation.ToInternal(gcodeNm);

    /// <summary>开跳点时的避让框：塔外框（<see cref="Type1TowerOutput.Bbx"/>）四角经 scaled / unscale 往返、<c>transform_wt_pt</c>
    /// 变换到盘坐标、再换成物体坐标后的包围盒（内部坐标 nm）。</summary>
    private RectNm Type1AvoidBox(Type1WriteInput t1)
    {
        float alpha = t1.RotationDeg / 180f * (float)Math.PI;
        (float minX, float minY, float maxX, float maxY) = t1.Tower.Bbx;
        long sx0 = (long)Type1TowerText.StdRound((double)minX * 1e6), sy0 = (long)Type1TowerText.StdRound((double)minY * 1e6);
        long sx1 = (long)Type1TowerText.StdRound((double)maxX * 1e6), sy1 = (long)Type1TowerText.StdRound((double)maxY * 1e6);
        (long X, long Y)[] corners = [(sx0, sy0), (sx1, sy0), (sx1, sy1), (sx0, sy1)];   // BoundingBox::polygon() 的角序
        long bx0 = long.MaxValue, by0 = long.MaxValue, bx1 = long.MinValue, by1 = long.MinValue;
        foreach ((long cx, long cy) in corners)
        {
            var pp = new Vector2((float)(cx * 0.000001), (float)(cy * 0.000001));   // unscale(p).cast<float>()
            Point2 q = Type1Internal(Type1TowerText.TransformWtPt(pp, alpha, t1.Position, t1.Tower.RibOffset));
            bx0 = Math.Min(bx0, q.X);
            by0 = Math.Min(by0, q.Y);
            bx1 = Math.Max(bx1, q.X);
            by1 = Math.Max(by1, q.Y);
        }

        return new RectNm(bx0, by0, bx1, by1);
    }

    /// <summary><c>generate_path_to_wipe_tower</c>：绕塔外框到块起点的中间点（不含终点）。不按可打印区夹取避让框、不看塔身（与 type2 的 travel_to_tower_gap 不同）。可打印区按矩形判（同
    /// <see cref="TowerApproach"/>）。</summary>
    private Point2[] Type1Route(Point2 from, Point2 target, RectNm avoid)
    {
        TaskTranslation t = _job.Objects.Translation;
        Point2 b0 = t.ToInternal(_s.SharedAreaBed.Min), b1 = t.ToInternal(_s.SharedAreaBed.Max);
        var bed = new RectNm(Math.Min(b0.X, b1.X), Math.Min(b0.Y, b1.Y), Math.Max(b0.X, b1.X), Math.Max(b0.Y, b1.Y));
        return TowerApproach.Waypoints(from, target, avoid, [], bed, clampToBed: false);
    }

    /// <summary><c>[filament_start_gcode]</c> 片段：新耗材的 filament_start → [到块起点（不开跳点时）] → 恢复回抽（接口层预挤多挤） → [压缩塔：降到塔 Z]。</summary>
    private void WriteType1StartSection(Type1WriteInput t1, Type1ToolChangeResult tcr, int newFilamentId, OutputLayer layer, double z, Vector2 toolChangeStartPos,
        bool usedTravelAvoidPerimeter, bool compactedBelowObject, Type1ChangeState st)
    {
        FilamentId to = newFilamentId >= 0 ? new FilamentId(newFilamentId) : _tool;
        TakeOver(Evaluate(WriterInsertionPoint.FilamentStart, ELayer(layer), layer.ZNm, filamentId: to, tempOverride: st.InterfaceTemp));
        FilamentSettings fil = _s.Filament(_tool);
        if (st.NeedTravelAfterChange && (!usedTravelAvoidPerimeter || st.RouteFrom is null))
        {
            Type1EnterTower(Type1Internal(toolChangeStartPos), layer, fil, Type1TowerZNm(z, layer));
        }
        else if (st.NeedTravelAfterChange)
        {
            Type1RouteTail(Type1Internal(toolChangeStartPos), layer, fil, st);
        }

        // 接口层预挤（及换料器下的 PETG 预挤，本库恒无换料器）：恢复回抽时多挤。
        long extraNm = 0;
        if (tcr.IsContact && t1.EnableTowerInterfaceFeatures && _job.Plan!.TowerInterface is { } ti && tcr.NewTool >= 0 && tcr.NewTool < ti.PreLengthNm.Length)
        {
            extraNm = ti.PreLengthNm[tcr.NewTool];
        }

        if (extraNm > 0 && (_retracted[_tool.Value] > 0 || fil.RetractRestartExtraNm != 0))
        {
            _restartExtraOnce = fil.RetractRestartExtraNm + extraNm;
        }

        DeretractCurrent(fil);
        if (compactedBelowObject)
        {
            Emit(_m.TryZ(_buf, Type1ZNm(z), Type1TravelZFeed(), out int dz), dz, "Descend to compacted wipe tower z (no sparse layers)");
        }
    }

    /// <summary><c>gcodegen.retract(toolchange, …)</c> 的回抽部分：回抽到 r_tc（换刀）或 r，只补差额。擦嘴已由进塔前的出口或 <see cref="RetractLeavingTower"/> 完成。</summary>
    /// <summary>
    /// 层内塔块（带 <c>[filament_end_gcode]</c>）的对象片段出口，出口区间到此为止：回抽到 r（<paramref name="toolchange"/> 为假）时照原版次序 stop → 片段内边擦边回抽 → 立即抬升 →
    /// <c>EXCLUDE_OBJECT_END</c>；
    /// 回抽到 r_tc 时同无塔换刀出口，立即抬升由 filament_end 段写。原版片段以 r_tc 结束，本库 X-STRUCTURE.22 只许片段以 r 结束，故换刀回抽量的出口放在 END 之后。
    /// </summary>
    private void Type1CloseForToolchangeBlock(FilamentSettings fil, bool toolchange, OutputLayer layer, bool spiralLift)
    {
        int f = _tool.Value;
        long have = _retracted[f];
        long target = toolchange ? fil.RetractLengthToolchangeNm : fil.RetractLengthNm;
        StopSegment();
        if (toolchange)
        {
            if (target > have && have == 0 && _lastPath is not null)
            {
                WipeXyOnly(_lastPath, fil);
            }

            _finalWipeArmed = false;
            int? end0 = CloseSegment();
            _lastExitEnd = end0;
            int before = Stream.Lines.Count;
            Type1Retract(fil, true);
            int? retractLine = Stream.Lines.Count > before ? Stream.Lines.Count - 1 : null;
            if (end0 is int e0)
            {
                _exitRecords[e0] = new ExitOrderCheck.ExitRecord(retractLine, retractLine is null ? null : target - have, null, null);
            }

            Stream.MarkTowerlessToolchangeStart();
            _afterExit = false;
            return;
        }

        long? inSegment = null;
        if (have == 0 && target > 0)
        {
            if (_lastPath is { } path && !WipeUsed(path))
            {
                WriterSettings ws = WipeSettings(path);
                double vw = ws.RoleBasedWipeSpeed ? SpeedPlanner.ExtrusionSpeed(path, _lastPathLayer, fil, ws) : ws.WipeSpeed;
                _retractFrom[f] = Stream.Lines.Count;
                _requests.Clear();
                TravelPlanner.Wipe(path, fil, vw, target, _requests, start: LoopWipeStart(path));
                AssertRetractionDepth(_requests, target);
                EmitRequests(_job.Objects.Translation);
                _retracted[f] = target;
            }
            else
            {
                Type1Retract(fil, toolchange);
            }

            inSegment = target;
        }
        else
        {
            Type1Retract(fil, toolchange);
        }

        Type1EagerLift(layer, fil, spiralLift);
        _finalWipeArmed = false;
        int? endLine = CloseSegment();
        _lastExitEnd = endLine;
        if (endLine is int e)
        {
            _exitRecords[e] = new ExitOrderCheck.ExitRecord(null, null, null, null, InSegmentRetractNm: inSegment);
        }

        Stream.MarkTowerlessToolchangeStart();                         // 本出口的区间到此为止，其后是塔块文本与换刀模板
        _afterExit = false;
    }

    /// <summary>塔上的 <c>retract(toolchange, …)</c> 带擦嘴路径（<see cref="_towerExit"/>，用一次）：未回抽时沿路径擦嘴并回抽到 r_tc / r，擦嘴点越出塔外框或没有路径时原地回抽（同 <see
    /// cref="RetractLeavingTower"/> 的安全退化）。塔外框取 <see cref="Type1AvoidBox"/>。</summary>
    private void Type1RetractLeavingTower(Type1WriteInput t1, FilamentSettings fil, bool toolchange)
    {
        Point2[]? path = _towerExit;
        _towerExit = null;
        long target = toolchange ? fil.RetractLengthToolchangeNm : fil.RetractLengthNm;
        if (_retracted[_tool.Value] == 0 && target > 0 && path is { Length: >= 2 })
        {
            double vw = TowerExitSpeed(_s, _wipeSpeedSource, _towerExitTowerFeed);
            _requests.Clear();
            if (TowerExitWipe.TryRequests(path, fil, vw, Type1AvoidBox(t1), _requests, target))
            {
                AssertRetractionDepth(_requests, target);
                _retractFrom[_tool.Value] = Stream.Lines.Count;
                EmitRequests(_job.Objects.Translation);
                _retracted[_tool.Value] = target;
                return;
            }

            _requests.Clear();
        }

        Type1Retract(fil, toolchange);
    }

    private void Type1Retract(FilamentSettings fil, bool toolchange)
    {
        long target = toolchange ? fil.RetractLengthToolchangeNm : fil.RetractLengthNm;
        long have = _retracted[_tool.Value];
        if (target <= have)
        {
            return;
        }

        _retractFrom[_tool.Value] = Stream.Lines.Count;
        long units = _acc.AdvanceIndependent(_tool.Value, -(target - have), ExtrusionAccumulator.PlainUnitNm);
        Emit(_m.TryE(_buf, units, SpeedPlanner.FeedMmPerMin(fil.RetractSpeed), toolchange ? EOnlySource.ToolchangeRetract : EOnlySource.Retract, out int rn), rn,
            toolchange ? ToolchangeRetractComment : RetractComment);
        _retracted[_tool.Value] = target;
    }

    /// <summary><c>retract(…, lift_type, apply_instantly = true)</c> 的立即抬升（<c>eager_lift</c>）：可抬升时螺旋（auto / spiral / slope）或竖直抬
    /// z_hop；已高于当前塔 Z 时不再抬。复用 <see cref="TowerlessLiftRequests"/>。</summary>
    private void Type1EagerLift(OutputLayer layer, FilamentSettings fil, bool spiral)
    {
        if (_m.Z is not long z)
        {
            return;
        }

        // 换层出口交给本塔块时，此刻 Z 仍为上一层层顶：自新层层顶抬起（同无塔换刀出口 DefersLayerExit 的写法）。
        if (_t1LayerLiftBase is long lb)
        {
            z = Math.Max(z, lb);
            _t1LayerLiftBase = null;
        }

        FilamentSettings lf = LiftFil(fil);
        long hop = TowerlessLiftHopNm(z, lf, _s.PrintableHeightNm);
        if (hop == 0 || z > (_subZ ?? _passZ ?? layer.ZNm))
        {
            return;
        }

        TaskTranslation t = _job.Objects.Translation;
        bool xy = spiral && _m.X is long && _m.Y is long;
        if (xy)
        {
            _m.ForgetFeedText();
        }

        _requests.Clear();
        TowerlessLiftRequests(_requests, xy ? t.ToInternal(new Point2(_m.X!.Value, _m.Y!.Value)) : null, z, hop, fil, TowerlessLiftFeed(layer.Index, _s));
        EmitRequests(t);
    }

    /// <summary>原版 <c>;HEIGHT:</c> 标记（<c>GCodeProcessor::reserved_tag(Height)</c>，非 BBL 机型）。</summary>
    private const string Type1HeightTag = ";HEIGHT:";

    /// <summary><c>tower_height_tag</c> 中与塔块文本无关的条件：合并稀疏层，且上次声明的高度与塔块层高之差 &gt; EPSILON。</summary>
    private bool Type1HeightTagNeeded(Type1WriteInput t1, Type1ToolChangeResult tcr) =>
        t1.SparseLayersCombined && Math.Abs((_lastHeight / 1e6) - tcr.LayerHeight) > Type1Epsilon;

    /// <summary><c>tower_height_tag</c> 的其余部分，在占位替换完之后按整块文本判定：块内（<paramref name="placeholder"/> 之后）没有该标记时把占位行写成 <c>;HEIGHT:{%g}</c>
    /// 并把"上次声明的高度"记为塔块层高，否则删去占位行。</summary>
    private void Type1TowerHeightTag(Type1ToolChangeResult tcr, int placeholder)
    {
        byte[] tag = Encoding.ASCII.GetBytes(Type1HeightTag);
        GcStream.LineList lines = Stream.Lines;
        bool found = false;
        for (int i = placeholder + 1; i < lines.Count && !found; i++)
        {
            found = !lines[i].Dropped && lines[i].Text.IndexOf(tag) >= 0;
            foreach (byte[] a in lines[i].After)
            {
                found |= a.AsSpan().IndexOf(tag) >= 0;
            }
        }

        GcStreamLine ph = lines[placeholder];
        if (found)
        {
            ph.Text = [];
            ph.Dropped = true;
            return;
        }

        _lastHeight = (long)Type1TowerText.StdRound((double)tcr.LayerHeight * 1e6);   // m_last_height = tcr.layer_height
        ph.Text = Encoding.ASCII.GetBytes(Type1HeightTag + FileFrame.OstreamG6(tcr.LayerHeight));   // sprintf("%s%g\n")：float 升 double 后 6 位有效数字
    }

    /// <summary>换料模板中原版按塔块求的变量：冲刷长度与分次、塔旁停靠点（<c>wipe_tower_center_pos_*</c>）、换料后位置、绕墙开关与避让 X、接口层标志。</summary>
    private Type1ChangeVariables Type1ChangeVariablesFor(Type1WriteInput t1, Type1ToolChangeResult tcr, FilamentId to, Vector2 toolChangeStartPos, bool usedTravelAvoidPerimeter)
    {
        float alpha = t1.RotationDeg / 180f * (float)Math.PI;
        Vector2 offsetPos = new(t1.Position.X + t1.Tower.RibOffset.X, t1.Position.Y + t1.Tower.RibOffset.Y);
        (float minX, float minY, float maxX, float maxY) = t1.Tower.Bbx;
        Vector2 boxMin = Type1TowerText.TransformWtPt(new Vector2(minX, minY), alpha, t1.Position, t1.Tower.RibOffset);
        Vector2 boxMax = Type1TowerText.TransformWtPt(new Vector2(maxX, maxY), alpha, t1.Position, t1.Tower.RibOffset);
        float wipeAvoidPosX = Type1TowerText.GetWipeAvoidPosX(boxMin, boxMax, 3f);

        // 塔旁加热点：塔块起点向塔外 2 mm，X 夹在各头共同可达区内。原版外框为 double（Bbx 为 float）。
        Vector2 stopPos = toolChangeStartPos;
        double centerX = (((double)minX + offsetPos.X) + ((double)maxX + offsetPos.X)) * 0.5;
        float sx = stopPos.X + ((stopPos.X < centerX) ? -2f : 2f);
        BoundingBox2 printer = _s.SharedAreaBed;
        double pMinX = printer.Min.X * 0.000001, pMaxX = printer.Max.X * 0.000001;   // unscaled()
        if (sx < pMinX)
        {
            sx = (float)pMinX;
        }

        if (sx > pMaxX)
        {
            sx = (float)pMaxX;
        }

        float purgeVolume = tcr.PurgeVolume < Type1Epsilon ? 0f : Math.Max(tcr.PurgeVolume, Type1TowerText.MinPurgeVolume);
        double dia = _s.Filament(to).DiameterNm / 1e6;
        float filamentArea = (float)((Math.PI / 4.0) * Math.Pow(dia, 2));
        float purgeLength = purgeVolume / filamentArea;
        int flushCount = Math.Min(Type1TowerText.MaxFlushCount, (int)Type1TowerText.StdRound(purgeVolume / Type1TowerText.PurgeVolumeOneTime));
        float flushUnit = purgeLength / flushCount;
        var flushLengths = new float[Type1TowerText.MaxFlushCount];
        for (int i = 0; i < flushCount; i++)
        {
            flushLengths[i] = flushUnit;
        }

        return new Type1ChangeVariables(
            FlushLength: purgeLength,
            FirstFlushVolume: purgeLength / 2f,
            SecondFlushVolume: purgeLength / 2f,
            FlushLengths: flushLengths,
            WipeTowerCenterPos: new Vector2(sx, stopPos.Y),
            AfterToolchange: toolChangeStartPos,
            WipeAvoidPerimeter: usedTravelAvoidPerimeter,
            WipeAvoidPosX: wipeAvoidPosX,
            IsPrimeTowerInterface: tcr.IsContact);
    }

    // ---- 坐标与 Z 换算 ----

    /// <summary>塔点（盘坐标 mm，float）→ 床坐标 nm：<c>wipe_tower_point_to_object_point</c> 的 <c>scale_</c> 与 <c>Point(double, double)</c> 的
    /// round〔GCode.cpp〕。</summary>
    private static Point2 Type1Bed(Vector2 p) =>
        new((long)Type1TowerText.StdRound(p.X / 0.000001), (long)Type1TowerText.StdRound(p.Y / 0.000001));

    private Point2 Type1Internal(Vector2 p) => _job.Objects.Translation.ToInternal(Type1Bed(p));

    /// <summary>float mm → nm（四舍五入）。</summary>
    private static long Type1Nm(float mm) => (long)Type1TowerText.StdRound((double)mm * 1e6);

    /// <summary>G-code Z（mm，含 z_offset）→ 打印坐标 nm。</summary>
    private long Type1ZNm(double gcodeZ) => (long)Type1TowerText.StdRound(gcodeZ * 1e6) - _s.ZOffsetNm;

    /// <summary>进塔空驶的塔 Z：塔 Z 低于层顶（压缩）时为塔 Z，否则层顶（<see cref="EnterTower"/> 的 towerZ）。</summary>
    private long Type1TowerZNm(double gcodeZ, OutputLayer layer) => Math.Min(Type1ZNm(gcodeZ), layer.ZNm);

    /// <summary><c>is_approx(a, b)</c>：差 &lt; EPSILON。</summary>
    private static bool Type1IsApprox(double a, double b) => Math.Abs(a - b) < Type1Epsilon;

    private double Type1TravelZFeed() =>
        SpeedPlanner.FeedMmPerMin(_s.TravelSpeedZ > 0 ? _s.TravelSpeedZ : SpeedPlanner.TravelSpeed(false, _s));
}

/// <summary>type1 换料模板中原版按塔块求的变量〔Lix 3bd21e04 GCode.cpp〕。长度为 mm（float，照原版）。</summary>
internal sealed record Type1ChangeVariables(
    float FlushLength,
    float FirstFlushVolume,
    float SecondFlushVolume,
    IReadOnlyList<float> FlushLengths,
    Vector2 WipeTowerCenterPos,
    Vector2 AfterToolchange,
    bool WipeAvoidPerimeter,
    float WipeAvoidPosX,
    bool IsPrimeTowerInterface);

/// <summary>
/// type1 塔块文本的纯函数（照译）：后处理、换喷嘴文本变换、坐标变换、换刀行判定、稀疏层规则、C 风格反转义。
/// 文本格式照原版：<c>std::fixed &lt;&lt; setprecision(3)</c> 即按 float 升 double 的精确值舍入到 3 位、恰在中点取偶。
/// </summary>
internal static class Type1TowerText
{
    /// <summary><c>WipeTower::never_skip_tag()</c>〔WipeTower.hpp〕。</summary>
    internal const string NeverSkipTag = "_GCODE_WIPE_TOWER_NEVER_SKIP_TAG";

    /// <summary><c>g_min_purge_volume</c>〔GCode.cpp〕。</summary>
    internal const float MinPurgeVolume = 100f;

    /// <summary><c>g_purge_volume_one_time</c>〔GCode.cpp〕。</summary>
    internal const float PurgeVolumeOneTime = 135f;

    /// <summary><c>g_max_flush_count</c>〔GCode.cpp〕。</summary>
    internal const int MaxFlushCount = 4;

    /// <summary>
    /// <c>Eigen::Rotation2Df(angle) * p</c>：float 的 sin / cos，矩阵 [c −s; s c] 乘向量〔Eigen Rotation2D::toRotationMatrix〕。
    /// </summary>
    internal static Vector2 Rotate(Vector2 p, float angle)
    {
        float s = MathF.Sin(angle);
        float c = MathF.Cos(angle);
        return new Vector2((c * p.X) + (-s * p.Y), (s * p.X) + (c * p.Y));
    }

    /// <summary>append_tcr 的 <c>transform_wt_pt</c>〔GCode.cpp〕：旋转后加 (塔位 + 肋墙偏移)。</summary>
    internal static Vector2 TransformWtPt(Vector2 pt, float alpha, Vector2 position, Vector2 ribOffset)
    {
        Vector2 o = Rotate(pt, alpha);
        return new Vector2(o.X + (position.X + ribOffset.X), o.Y + (position.Y + ribOffset.Y));
    }

    /// <summary><c>wt_rot * p + translation</c>（后处理与换喷嘴文本变换）。</summary>
    private static Vector2 RotateTranslate(Vector2 p, float angle, Vector2 translation)
    {
        Vector2 r = Rotate(p, angle);
        return new Vector2(r.X + translation.X, r.Y + translation.Y);
    }

    /// <summary><c>extruder_offset_at</c>〔GCode.cpp〕：空表为 0；单头多料取 [0]；越界取 [0]。</summary>
    internal static Vector2 ExtruderOffsetAt(IReadOnlyList<Vector2> offsets, bool semm, int extruderId)
    {
        if (offsets.Count == 0)
        {
            return Vector2.Zero;
        }

        if (semm)
        {
            return offsets[0];
        }

        if (extruderId < 0 || extruderId >= offsets.Count)
        {
            return offsets[0];
        }

        return offsets[extruderId];
    }

    /// <summary><c>post_process_wipe_tower_moves</c>〔GCode.cpp〕：G1 / G2 / G3 行的 X、Y 读出后旋转平移、减去头偏移，只在与上次不同（或带 never-skip
    /// 标记）时写回；换料占位行之后换成新头的偏移，位置记为换刀起点。</summary>
    internal static string PostProcessWipeTowerMoves(Type1ToolChangeResult tcr, Vector2 translation, float angle, IReadOnlyList<Vector2> extruderOffsets, bool semm)
    {
        Vector2 extruderOffset = ExtruderOffsetAt(extruderOffsets, semm, tcr.InitialTool);
        var gcodeOut = new StringBuilder(tcr.Gcode.Length + 256);
        Vector2 pos = tcr.StartPos;
        Vector2 transformedPos = RotateTranslate(pos, angle, translation);
        var oldPos = new Vector2(-1000.1f, -1000.1f);
        foreach (string raw in GetlineLoop(tcr.Gcode))
        {
            string line = raw;
            if (line.StartsWith("G1 ", StringComparison.Ordinal) || line.StartsWith("G2 ", StringComparison.Ordinal) || line.StartsWith("G3 ", StringComparison.Ordinal))
            {
                string curGcodeStart = line.StartsWith("G1 ", StringComparison.Ordinal) ? "G1 " : (line.StartsWith("G2 ", StringComparison.Ordinal) ? "G2 " : "G3 ");
                bool neverSkip = false;
                int it = line.IndexOf(NeverSkipTag, StringComparison.Ordinal);
                if (it >= 0)
                {
                    neverSkip = true;
                    line = EraseCpp(line, it, it + NeverSkipTag.Length);
                }

                line = StripXy(line, ref pos);                           // 位置不变也去掉原塔的 X / Y（防出床移动）
                transformedPos = RotateTranslate(pos, angle, translation);
                if (transformedPos != oldPos || neverSkip)
                {
                    var oss = new StringBuilder(curGcodeStart);
                    if (transformedPos.X != oldPos.X || neverSkip)
                    {
                        oss.Append(" X").Append(Fixed3(transformedPos.X - extruderOffset.X));
                    }

                    if (transformedPos.Y != oldPos.Y || neverSkip)
                    {
                        oss.Append(" Y").Append(Fixed3(transformedPos.Y - extruderOffset.Y));
                    }

                    oss.Append(' ');
                    int at = line.IndexOf(curGcodeStart, StringComparison.Ordinal);
                    line = line[..at] + oss.ToString() + line[(at + 3)..];
                    oldPos = transformedPos;
                }
            }

            gcodeOut.Append(line).Append('\n');

            // 换刀占位行之后改用新头的偏移。
            if (line == "[change_filament_gcode]")
            {
                if (!semm)
                {
                    extruderOffset = ExtruderOffsetAt(extruderOffsets, semm, tcr.NewTool);

                    // 偏移变了：补一行移动，使轨迹连续。
                    if (extruderOffset != ExtruderOffsetAt(extruderOffsets, semm, tcr.InitialTool))
                    {
                        gcodeOut.Append("G1 X").Append(Fixed3(transformedPos.X - extruderOffset.X))
                            .Append(" Y").Append(Fixed3(transformedPos.Y - extruderOffset.Y)).Append('\n');
                    }
                }

                oldPos = new Vector2(-1000.1f, -1000.1f);
                pos = tcr.ToolChangeStartPos;
                transformedPos = RotateTranslate(pos, angle, translation);
            }
        }

        return gcodeOut.ToString();
    }

    /// <summary><c>transform_gcode</c>〔GCode.cpp〕：换喷嘴文本的 G1 行旋转平移（头偏移恒 0）；位置不变时只去掉原 X / Y。</summary>
    internal static string TransformGcode(string gcode, Vector2 pos, Vector2 translation, float angle)
    {
        var gcodeOut = new StringBuilder(gcode.Length + 64);
        var oldPos = new Vector2(-1000.1f, -1000.1f);
        foreach (string raw in GetlineLoop(gcode))
        {
            string line = raw;
            if (line.StartsWith("G1 ", StringComparison.Ordinal))
            {
                bool neverSkip = false;
                int it = line.IndexOf(NeverSkipTag, StringComparison.Ordinal);
                if (it >= 0)
                {
                    neverSkip = true;
                    line = EraseCpp(line, it, it + NeverSkipTag.Length);
                }

                line = StripXy(line, ref pos);
                Vector2 transformedPos = RotateTranslate(pos, angle, translation);
                if (transformedPos != oldPos || neverSkip)
                {
                    var oss = new StringBuilder("G1 ");
                    if (transformedPos.X != oldPos.X || neverSkip)
                    {
                        oss.Append(" X").Append(Fixed3(transformedPos.X - 0f));
                    }

                    if (transformedPos.Y != oldPos.Y || neverSkip)
                    {
                        oss.Append(" Y").Append(Fixed3(transformedPos.Y - 0f));
                    }

                    oss.Append(' ');
                    int at = line.IndexOf("G1 ", StringComparison.Ordinal);
                    line = line[..at] + oss.ToString() + line[(at + 3)..];
                    oldPos = transformedPos;
                }
            }

            gcodeOut.Append(line).Append('\n');
        }

        return gcodeOut.ToString();
    }

    /// <summary>
    /// 按 <c>while (ss) { getline(ss, line); … }</c> 逐行取：以换行结尾的文本最后多出一行空行（getline 失败时 line 为空，循环体仍执行一次）；空文本取出一行空行。
    /// </summary>
    internal static IEnumerable<string> GetlineLoop(string text)
    {
        int pos = 0;
        while (true)
        {
            if (pos >= text.Length)
            {
                yield return string.Empty;                               // getline 失败（未取到字符）：line 清空，置 fail
                yield break;
            }

            int nl = text.IndexOf('\n', pos);
            if (nl < 0)
            {
                yield return text[pos..];                                // 读到文末：置 eof，本次仍处理
                yield break;
            }

            yield return text[pos..nl];
            pos = nl + 1;
        }
    }

    /// <summary>后处理结果（每行以 LF 结尾）按行拆开。</summary>
    internal static IEnumerable<string> Lines(string processed)
    {
        int pos = 0;
        while (pos < processed.Length)
        {
            int nl = processed.IndexOf('\n', pos);
            if (nl < 0)
            {
                yield return processed[pos..];
                yield break;
            }

            yield return processed[pos..nl];
            pos = nl + 1;
        }
    }

    /// <summary>
    /// <c>std::string::erase(pos, count)</c>，照原版把第二个参数（标记终点下标）当作个数传入〔GCode.cpp〕：自 <paramref name="pos"/> 起最多删 <paramref name="count"/> 个字符。
    /// </summary>
    private static string EraseCpp(string s, int pos, int count) => s.Remove(pos, Math.Min(count, s.Length - pos));

    /// <summary>
    /// 逐字符读行：遇 X / Y 时按 <c>istream &gt;&gt; float</c> 读数改写 <paramref name="pos"/> 对应分量，其余字符原样保留（noskipws）。
    /// 读数失败时分量置 0、流失败，其后的字符丢弃（同原版）。
    /// </summary>
    private static string StripXy(string line, ref Vector2 pos)
    {
        var lineOut = new StringBuilder(line.Length);
        int i = 0;
        while (i < line.Length)
        {
            char ch = line[i++];
            if (ch == 'X' || ch == 'Y')
            {
                bool ok = TryReadFloat(line, ref i, out float v);
                if (ch == 'X')
                {
                    pos.X = v;
                }
                else
                {
                    pos.Y = v;
                }

                if (!ok)
                {
                    break;
                }
            }
            else
            {
                lineOut.Append(ch);
            }
        }

        return lineOut.ToString();
    }

    /// <summary>
    /// <c>istream &gt;&gt; float</c>（不跳空白）：[+-]数字[.数字][(e|E)[+-]数字]，按 strtof 正确舍入。失败时值为 0。
    /// 已知简化：libc++ 的 num_get 还会吞入十六进制字母等字符再整体判失败；塔文本数字后总跟空格，不受影响。
    /// </summary>
    private static bool TryReadFloat(string s, ref int i, out float value)
    {
        int start = i;
        int j = i;
        if (j < s.Length && (s[j] == '+' || s[j] == '-'))
        {
            j++;
        }

        int digits = 0;
        while (j < s.Length && char.IsAsciiDigit(s[j]))
        {
            j++;
            digits++;
        }

        if (j < s.Length && s[j] == '.')
        {
            j++;
            while (j < s.Length && char.IsAsciiDigit(s[j]))
            {
                j++;
                digits++;
            }
        }

        if (digits == 0)
        {
            value = 0f;
            i = j;
            return false;
        }

        if (j < s.Length && (s[j] == 'e' || s[j] == 'E'))
        {
            int k = j + 1;
            if (k < s.Length && (s[k] == '+' || s[k] == '-'))
            {
                k++;
            }

            if (k < s.Length && char.IsAsciiDigit(s[k]))
            {
                while (k < s.Length && char.IsAsciiDigit(s[k]))
                {
                    k++;
                }

                j = k;
            }
        }

        value = float.Parse(s.AsSpan(start, j - start), NumberStyles.Float, CultureInfo.InvariantCulture);
        i = j;
        return true;
    }

    /// <summary><c>std::round(double)</c>：中点远离 0（差值 v − trunc(v) 精确，无 floor(v + 0.5) 的进位误差）。</summary>
    internal static double StdRound(double v)
    {
        double r = Math.Truncate(v);
        return Math.Abs(v - r) >= 0.5 ? r + Math.Sign(v) : r;
    }

    /// <summary><c>std::round(float)</c>。</summary>
    internal static float StdRound(float v)
    {
        float r = MathF.Truncate(v);
        return MathF.Abs(v - r) >= 0.5f ? r + MathF.Sign(v) : r;
    }

    /// <summary>float 按 <c>std::fixed &lt;&lt; setprecision(3)</c> 写出（升 double 的精确值舍入到 0.001，中点取偶；负值含 −0 带负号）。</summary>
    internal static string Fixed3(float v)
    {
        bool neg = BitConverter.SingleToInt32Bits(v) < 0;
        long q = Math.Abs(LixTowerFloat.Round3(v));
        string digits = q.ToString(CultureInfo.InvariantCulture).PadLeft(4, '0');
        return (neg ? "-" : string.Empty) + digits[..^3] + "." + digits[^3..];
    }

    /// <summary><c>custom_gcode_changes_tool</c>〔GCode.cpp〕：文本中行首（前面只有空白）有 <paramref name="prefix"/> 且其后的无符号数等于 <paramref
    /// name="nextExtruder"/>（以最后一次为准）。</summary>
    internal static bool CustomGcodeChangesTool(string customGcode, string prefix, int nextExtruder)
    {
        bool ok = false;
        int fromPos = 0;
        int pos;
        while ((pos = customGcode.IndexOf(prefix, fromPos, StringComparison.Ordinal)) >= 0)
        {
            if (pos + 1 == customGcode.Length)
            {
                break;
            }

            fromPos = pos + 1;
            bool onlySpace = true;
            while (--pos >= 0 && customGcode[pos] != '\n')
            {
                if (!IsCSpace(customGcode[pos]))
                {
                    onlySpace = false;
                    break;
                }
            }

            if (!onlySpace)
            {
                continue;
            }

            // istringstream >> unsigned：跳过空白，读十进制数。
            int k = fromPos;
            while (k < customGcode.Length && IsCSpace(customGcode[k]))
            {
                k++;
            }

            if (k < customGcode.Length && customGcode[k] == '+')
            {
                k++;
            }

            long num = 0;
            int nd = 0;
            while (k < customGcode.Length && char.IsAsciiDigit(customGcode[k]) && num <= uint.MaxValue)
            {
                num = (num * 10) + (customGcode[k] - '0');
                k++;
                nd++;
            }

            if (nd > 0 && num <= uint.MaxValue)
            {
                ok = num == nextExtruder;
            }
        }

        return ok;
    }

    private static bool IsCSpace(char c) => c is ' ' or '\t' or '\n' or '\v' or '\f' or '\r';

    /// <summary><c>get_wipe_avoid_pos_x</c>〔GCode.cpp〕。</summary>
    internal static float GetWipeAvoidPosX(Vector2 wtMin, Vector2 wtMax, float offset)
    {
        const float Left = 100, Right = 250;
        const float DefaultValue = 110f;
        float a = wtMax.X + offset;
        float b = wtMin.X - offset;
        if (a > Left && a < Right)
        {
            return a;
        }

        if (b > Left && b < Right)
        {
            return b;
        }

        return DefaultValue;
    }

    /// <summary><c>wipe_tower_layer_is_sparse</c>〔WipeTower.cpp〕：本层只有一块且不换耗材。</summary>
    internal static bool LayerIsSparse(IReadOnlyList<Type1ToolChangeResult> layer) =>
        layer.Count == 1 && layer[0].InitialTool == layer[0].NewTool;

    /// <summary><c>wipe_tower_layer_is_combined_away</c>〔WipeTower.cpp〕。</summary>
    internal static bool LayerIsCombinedAway(IReadOnlyList<Type1ToolChangeResult> layer) =>
        layer.Count > 0 && layer[0].CombinedAway;

    /// <summary><c>compute_compacted_wipe_tower_z</c>〔WipeTower.cpp〕：稀疏层沿用上一层的高度。</summary>
    internal static float[] ComputeCompactedTowerZ(IReadOnlyList<IReadOnlyList<Type1ToolChangeResult>> toolChanges, float baseZ)
    {
        var towerZ = new float[toolChanges.Count];
        float last = baseZ;
        for (int i = 0; i < toolChanges.Count; i++)
        {
            if (toolChanges[i].Count > 0 && !LayerIsSparse(toolChanges[i]))
            {
                last += toolChanges[i][0].LayerHeight;
            }

            towerZ[i] = last;
        }

        return towerZ;
    }

    /// <summary>
    /// <c>unescape_string_cstyle</c> 用于一行塔块文本（原版对替换后的整段文本做一次〔GCode.cpp〕）。读不出（末尾孤立反斜杠）时原样返回。
    /// 已知差异：写出器写出的占位片段不再经过反转义。
    /// </summary>
    internal static string UnescapeCStyle(string line) =>
        ConfigTextCodec.TryUnescapeCStyle(line, out string v) ? v : line;
}
