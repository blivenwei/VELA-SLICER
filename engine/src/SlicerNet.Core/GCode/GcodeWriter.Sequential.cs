using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Paths;
using SlicerNet.Core.Slicing;
using SlicerNet.Core.ToolChange;

namespace SlicerNet.Core.GCode;

/// <summary>
/// 逐件打印（<c>print_sequence</c> = by object）的单耗材写出，照原版〔Lix GCode.cpp〕：实例按物体序号、同一物体按实例次序逐个打完，每个实例只写它自己的层（层头、首层与第 2 层的事按该实例的层号）；
/// 实例之间写对象间序列（<see cref="WriteObjectTransition"/>）。模板 <c>layer_num</c> 为全程累计的 G-code 层号〔原版 m_layer_index 不清零〕。
/// </summary>
internal sealed partial class GcodeWriter
{
    /// <summary>逐件写出时当前层的 G-code 层号（模板 <c>layer_num</c>，全程累计）；不是逐件写出时为 −1。</summary>
    private int _seqLayer = -1;

    /// <summary>逐件写出时同一实例的下一物体层先打共用裙边（第一个实例、物体层号在裙边层内）：层末延时摄影的出口不按其后的无塔换刀回抽。</summary>
    private bool _seqNextMergedSkirt;

    /// <summary>逐件写出时已写各层层顶的最大值（原版 m_max_layer_z，物体间不清零；打印坐标，不含 z_offset）。</summary>
    private long _seqMaxZ;

    /// <summary>逐件写出多耗材无塔（扁平计划）时下一层的扁平计划项序号（全件最后一层或不是扁平计划时为 −1）与该层输出层号；
    /// <see cref="_seqNextIsBoundary"/> 为下一层属下一个实例（其首步换刀在对象间序列里写）。</summary>
    private int _seqNextFlat = -1;
    private int _seqNextOut = -1;
    private bool _seqNextIsBoundary;

    /// <summary>共用裙边已在第一个实例打过（原版 skirt_done 只在开头清空：之后的实例不再打）。</summary>
    private bool _mergedSkirtDone;

    /// <summary>下一层的风扇行强制写出（原版每个实例重置冷却缓冲区，风扇状态记为未知）。</summary>
    private bool _forceFanNext;

    /// <summary>对象间换刀后下一次恢复回抽的额外量（换刀的 restart_extra）：对象间换刀不在换刀处恢复，留到新实例首次挤出。用过即清；为 null 时按普通回抽的额外量。</summary>
    private long? _restartExtraOnce;

    private int _seqOut;

    private int _seqFlat = -1;

    private int _currentObjectIdx;

    /// <summary>逐件时已开始写的实例所属对象号（原版 m_printed_objects，每个实例追加一次，末项为当前对象；延时摄影取位用）。</summary>
    private readonly List<int> _printedObjects = [];

    /// <summary>逐件时当前对象的最常用头（原版逐件对每个物体的 tool_ordering 各算一次 cal_most_used_extruder）；null 为按全作业。</summary>
    private int? _seqMostUsed;

    /// <summary>对象间换刀为首次换入（料架起挤后未回抽）：新实例首层层头不按换层回抽（<see cref="WriteObjectTransition"/>）。</summary>
    private bool _primedAtBoundary;

    /// <summary>
    /// 逐件写出的实例次序与各实例写出的层数：实例按物体序号、同一物体按实例次序〔原版 arrange_order〕，只列有路径的实例。实例 k 依次写它有片段的各输出层
    /// （<c>Layers</c> 升序，第 j 项即该实例的第 j 层；物体层网格不同时中间可隔着别的物体的层）。有路径的实例不多于一个时返回 null（按逐层写出）。
    /// 层中有塔或换刀步骤、有无归属的片段，或某实例的首层不是第 0 个输出层时判"不支持"（<c>PRINT_SEQUENCE_BY_OBJECT.gc</c>）。写出器与 <see cref="GcodeWriteStage"/> 共用（总层数）。
    /// </summary>
    internal static List<(ObjectRef Instance, int[] Layers)>? SequentialSchedule(IReadOnlyList<OutputLayer> layers, IReadOnlyList<LayerToolpaths> paths, ToolchangePlan? plan, ObjectTable objects)
    {
        ArgumentNullException.ThrowIfNull(layers);
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(objects);
        var seen = new Dictionary<ObjectRef, List<int>>();
        string? unsupported = null; // 只在有路径的实例多于一个时判（只有一个时按逐层写出）
        for (int i = 0; i < layers.Count; i++)
        {
            LayerToolpaths tp = plan is null ? paths[i] : plan.Layers[i].Layer;
            if (plan is not null)
            {
                foreach (LayerStep st in plan.Layers[i].Steps)
                {
                    if (st.Kind != LayerStepKind.Block)
                    {
                        unsupported ??= "a tower or toolchange step";
                    }
                }
            }

            // 槽位式混色子层：槽块已取下、几何只在子层路径里，实例在该层打印也要从子层路径看出（P7t 之后子层块已并入块序）。
            var segments = new List<PathSegment>();
            foreach (ToolBlock b in tp.Blocks)
            {
                foreach (PathSegment seg in b.Segments)
                {
                    segments.Add(seg);
                }
            }

            if (plan is null && tp.LocalZPasses is { } passes)
            {
                foreach (LocalZPass p in passes)
                {
                    foreach ((FilamentId _, ToolId _, IReadOnlyList<PathSegment> segs) in p.ByFilament)
                    {
                        segments.AddRange(segs);
                    }
                }
            }

            foreach (PathSegment seg in segments)
            {
                if (seg.Paths.Length == 0)
                {
                    continue;
                }

                if (seg.Attribution is not ObjectRef o)
                {
                    unsupported ??= "a path segment without an instance";
                    continue;
                }

                if (!seen.TryGetValue(o, out List<int>? list))
                {
                    seen[o] = list = [];
                }

                if (list.Count == 0 || list[^1] != i)
                {
                    list.Add(i);
                }
            }
        }

        var schedule = new List<(ObjectRef, int[])>();
        foreach (ObjectInfo obj in objects.Objects)
        {
            foreach (ObjectInstanceInfo inst in obj.Instances)
            {
                var r = new ObjectRef(obj.Index, inst.Instance);
                if (!seen.TryGetValue(r, out List<int>? list))
                {
                    continue;
                }

                if (list[0] != 0)
                {
                    unsupported ??= "an instance whose first layer is not the first output layer";
                }

                schedule.Add((r, [.. list]));
            }
        }

        if (schedule.Count <= 1)
        {
            return null;
        }

        return unsupported is null ? schedule : throw SequentialUnsupported(unsupported);
    }

    /// <summary>R2 原因码：逐件打印、物体层网格不同且开防风墙。</summary>
    internal const string DraftShieldEnclosedCode = "SEQ_DRAFT_SHIELD_ENCLOSED";

    /// <summary>
    /// 逐件 + 防风墙的 R2 原因：原版防风墙与第一个物体同高、围住全部物体，其后的物体在墙内打，头部扫过墙体（碰撞链）；回退同样照写，安全拒绝、不回退。
    /// </summary>
    private static Pipeline.SupportReason SequentialDraftShield() =>
        Pipeline.SupportReason.Of("config", "draft_shield", "enabled", DraftShieldEnclosedCode) with
        {
            Hint = Pipeline.SafetyHints.Build(Pipeline.SafetyHints.SeqDraftShieldEnclosed, new System.Collections.Generic.Dictionary<string, string>()),
        };

    private static Pipeline.PipelineFailureException SequentialUnsupported(string what)
    {
        Pipeline.SupportReason reason = Pipeline.SupportReason.Of("config", "print_sequence", "by object (" + what + ")", "PRINT_SEQUENCE_BY_OBJECT.gc");
        return Pipeline.PipelineFailureException.Unsupported("E-SUP-CONFIG", reason);
    }

    /// <summary>输出层中只归属 <paramref name="instance"/> 的片段（块数与块次序不变，块步骤的下标照旧有效）。</summary>
    private static LayerToolpaths OnlyInstance(LayerToolpaths tp, ObjectRef instance)
    {
        var blocks = new ToolBlock[tp.Blocks.Length];
        for (int b = 0; b < blocks.Length; b++)
        {
            ToolBlock src = tp.Blocks[b];
            var segs = new List<PathSegment>(src.Segments.Length);
            foreach (PathSegment seg in src.Segments)
            {
                if (seg.Attribution == instance)
                {
                    segs.Add(seg);
                }
            }

            blocks[b] = new ToolBlock(src.Filament, src.Tool, segs) { Reserved = src.Reserved, TowerInsert = src.TowerInsert };
        }

        return tp.WithBlocks(blocks);
    }

    private static bool SameOrder(IReadOnlyList<(ObjectRef Instance, int[] Layers)> a, List<(ObjectRef Instance, int[] Layers)> b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        for (int k = 0; k < a.Count; k++)
        {
            if (a[k].Instance != b[k].Instance || !a[k].Layers.AsSpan().SequenceEqual(b[k].Layers))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>逐件写出全部层（<see cref="WriteCore"/> 的逐件分支）；返回最后写出的输出层。</summary>
    private OutputLayer WriteSequentialLayers(IReadOnlyList<OutputLayer> layers, IReadOnlyList<LayerToolpaths> paths, ToolchangePlan? plan, List<(ObjectRef Instance, int[] Layers)> schedule)
    {
        OutputLayer last = layers[0];
        _seqLayer = 0;
        if (plan?.Skirt?.SequentialOrder is { } skirtOrder && !SameOrder(skirtOrder, schedule))
        {
            throw new InvalidOperationException("sequential skirt table was planned for another by-object order (D-RFT-001 section 20)");
        }
        bool flat = plan?.Sequential is not null; // 多耗材无塔：P7t 的扁平计划逐项对应
        // 螺旋花瓶〔Lix GCode.cpp〕：原版逐件对每个实例各调一次 process_layers，花瓶后处理器全程一个（启用状态与平滑用的上一层折线跨实例保留），每次调用的末层为过渡出层。
        SpiralVasePass? spiral = _s.Spiral is { } sp ? new SpiralVasePass(sp, _s.Filament(_tool).NozzleDiameterNm / 1e6, _s.ZOffsetNm / 1e6) : null;
        long spiralPrevZ = 0;
        int v = 0;
        foreach ((ObjectRef _, int[] scheduled) in schedule)
        {
            _progressTotal += scheduled.Length;
        }

        for (int k = 0; k < schedule.Count; k++)
        {
            (ObjectRef inst, int[] outs) = schedule[k];
            int count = outs.Length;
            PlannedLayer? first = flat ? plan!.Layers[v] : null;
            int transitionFrom = Stream.Lines.Count;
            if (k > 0)
            {
                first = WriteObjectTransition(inst, layers[0], first, k);
            }

            _printedObjects.Add(inst.ObjectIndex.Value);
            if (_job.Timelapse is { Mode: TimelapseMode.Traditional } tl)
            {
                _seqMostUsed = MostUsedHead(tl, paths, outs, inst);
            }

            for (int i = 0; i < count; i++, v++)
            {
                int o = outs[i];
                _seqOut = o;
                _seqFlat = v;
                ReportLayer(i + 1); // 逐件：每个物体从 1 数起（原版每件一次 process_layers）
                (_seqNextFlat, _seqNextOut, _seqNextIsBoundary) = !flat ? (-1, -1, false)
                    : i + 1 < count ? (v + 1, outs[i + 1], false)
                    : k + 1 < schedule.Count ? (v + 1, schedule[k + 1].Layers[0], true)
                    : (-1, -1, false);
                _seqNextMergedSkirt = i + 1 < count && plan?.Skirt?.MergedAt(i + 1, 0, v + 1, _mergedSkirtDone).Print == true;
                OutputLayer real = layers[o];
                OutputLayer layer = ObjectLayer(layers, outs, i);
                LayerToolpaths tp;
                PlannedLayer? planned;
                if (flat)
                {
                    planned = i == 0 ? first! : plan!.Layers[v];
                    tp = planned.Layer;
                    if (tp.OutputLayer != o)
                    {
                        throw new InvalidOperationException("flattened toolchange plan does not follow the sequential schedule");
                    }
                }
                else
                {
                    tp = OnlyInstance(plan is null ? paths[o] : plan.Layers[o].Layer, inst);
                    planned = plan is null ? null : new PlannedLayer(tp, plan.Layers[o].Steps.ToArray());
                }

                bool lastLayer = k == schedule.Count - 1 && i == count - 1;

                // 层开头切到本实例所属物体的设置（原版逐件时每层只有这一个物体）。
                if (_job.ObjectSettings is { } os)
                {
                    _selected = (real, inst.ObjectIndex, null);
                    _s = os.ForFilament(_tool).For(inst.ObjectIndex);
                }

                // 后续实例的首层不按花瓶写（偏安全）：原版这一层的换层 Z 从对象间净空高度落下，后处理会把整圈挤出从净空高度斜着降到层顶。
                _spiralLayer = spiral is not null && !(k > 0 && i == 0) && SpiralEnabled(layer, tp, planned);
                if (_spiralLayer)
                {
                    _spiralLayers[o] = true; // 守恒检查按输出层豁免：同一输出层任一实例启用即豁免
                }

                UpdateCalibrationState(layer, _seqLayer >= 0 ? _seqOut : layer.Index);
                _cooling = BuildCoolingPlan(layer, tp, planned, lastLayer);
                CoolingPlanObserver.Value?.Invoke(_cooling);
                int layerFrom = i == 0 ? transitionFrom : Stream.Lines.Count; // 对象间序列也交给读行器（未启用层只更新位置）
                _layerContoured = false;
                spiral?.Enable(_spiralLayer);
                WriteLayer(layer, tp, planned, lastLayer);
                if (spiral is not null)
                {
                    int tailFrom = Stream.Lines.Count;
                    spiral.ProcessLayer(Stream, layerFrom, i == count - 1, (spiralPrevZ + _s.ZOffsetNm) / 1e6, (layer.ZNm + _s.ZOffsetNm) / 1e6, _layerContoured);
                    for (int t = tailFrom; t < Stream.Lines.Count; t++)
                    {
                        // 过渡出整圈抄了末层层头的 END（同逐层）：按螺旋出口登记，只查结构。
                        if (Stream.Lines[t].Text.StartsWith("EXCLUDE_OBJECT_END"u8))
                        {
                            _exitRecords[t] = new ExitOrderCheck.ExitRecord(null, null, null, null, Spiral: true);
                        }
                    }
                }

                spiralPrevZ = layer.ZNm;
                _seqMaxZ = Math.Max(_seqMaxZ, layer.ZNm);
                last = real;
                StreamLayerDone();
                if (!lastLayer)
                {
                    _seqLayer++;
                }
            }
        }

        return last;
    }

    /// <summary>
    /// 实例第 <paramref name="i"/> 层的物体层视图〔Lix GCode.cpp collect_layers_to_print(object)：逐件按物体自己的层表写〕：层号为 <paramref
    /// name="i"/>，层顶同输出层，层厚为与该实例上一层层顶之差（首层为层顶）。
    /// 物体层网格相同时即该输出层本身。写出流的输出层标记仍取真实输出层号（<see cref="_seqOut"/>）。
    /// </summary>
    private static OutputLayer ObjectLayer(IReadOnlyList<OutputLayer> layers, int[] outs, int i)
    {
        OutputLayer real = layers[outs[i]];
        if (outs[i] == i)
        {
            return real;
        }

        long thickness = real.ZNm - layers[outs[i - 1]].ZNm;
        return new OutputLayer(i, real.ZNm, thickness, real.Units.ToArray()) { FirstObject = real.FirstObject };
    }

    /// <summary>
    /// 对象间序列〔Lix GCode.cpp〕：上一实例最后的对象片段按出口结束（擦嘴只走 XY → END → 原地回抽），纯 Z 抬到已打印最高层顶 + <c>z_hop</c>，在该高度只走 XY 到新实例原点（包围盒中心）；
    /// 写首层热床（与上次相同时不写）与各已用耗材的首层喷嘴温度（不等待）。其后第一次空驶只走 XY 到首个起点、再竖直落到层顶（原版斜线下降，本库偏安全）。
    /// 共用裙边不再打；下一层风扇行强制写；层头层高按新实例首层。
    /// </summary>
    private PlannedLayer? WriteObjectTransition(ObjectRef next, OutputLayer firstLayer, PlannedLayer? first, int finished)
    {
        // 多耗材：新实例首层第一步是换刀时照原版在移到原点之前换刀〔Lix GCode.cpp〕，用无塔换刀序列（出口、模板、等温），不定位到首块、不恢复回抽（留到首次挤出）；
        // 该步从首层步骤中去掉（原版此段不进冷却缓冲区）。之后照常抬到 m_max_layer_z + z_hop 并移到原点。
        bool toolchanged = false;
        if (first is not null && first.Steps.Length > 0 && first.Steps[0].Kind == LayerStepKind.Toolchange)
        {
            _seqLayer--; // 原版此刻 layer_num 仍为上一实例最后一层（m_layer_index 在下一层开头才加）
            WriteTowerlessToolchange(_job.Plan!.Events[first.Steps[0].Index], firstLayer, default, boundary: true);
            _seqLayer++;
            first = new PlannedLayer(first.Layer, first.Steps[1..].ToArray());
            toolchanged = true;
            _primedAtBoundary = _retracted[_tool.Value] == 0;
            _lastPath = null; // 上一实例、换出头的路径，不再用于擦嘴
        }

        FilamentSettings fil = _s.Filament(_tool);
        // 原版写出的高度为 m_max_layer_z + 2·z_hop（可抬升时）：回抽登记的抬升先执行一次，travel_to_z(m_max_layer_z + z_hop) 不再动，
        // 移到原点时登记的抬升再叠加一次〔Lix GCode.cpp、GCodeWriter.cpp；原版输出 G1 Z25.85 = 25.05 + 2 × 0.4〕。照写出的高度（偏高、偏安全）。
        long hop = Math.Max(fil.ZHopNm, 0);
        long clearZ = _seqMaxZ + hop + (hop > 0 && TravelPlanner.CanLift(_seqMaxZ, fil) ? hop : 0);
        if (!toolchanged)
        {
            ExitSegment(ExitKind.NextObject, _m.Z ?? _seqMaxZ, clearZ, null);
            if (_retracted[_tool.Value] == 0 && fil.RetractLengthNm > 0)
            {
                RetractInPlace(fil);
            }
        }

        // 换刀之后不再回抽（与原版的已知差异）：原版首次换入时料架起挤后再写一次普通回抽；本库同无塔换刀（不回抽），
        // 否则 END 之后连续两次回抽而无恢复。非首次换入时换入头本就处于换刀回抽，留到首次挤出恢复。

        double travelF = SpeedPlanner.FeedMmPerMin(SpeedPlanner.TravelSpeed(false, _s));
        if (_m.Z is not long z || z < clearZ)
        {
            Emit(_m.TryZ(_buf, clearZ, null, out int zn), zn);
        }

        BoundingBox2 box = _job.Objects[next.ObjectIndex].Instances[next.Instance.Value].Bounds;
        Point2 origin = _job.Objects.Translation.ToBed(new Point2(box.Min.X + ((box.Max.X - box.Min.X) / 2), box.Min.Y + ((box.Max.Y - box.Min.Y) / 2)));
        Emit(_m.TryMove(_buf, origin.X, origin.Y, null, 0, travelF, out int mn), mn);
        _afterExit = true; // 下一次空驶只走 XY 再落 Z

        // printing_by_object_gcode〔Lix GCode.cpp〕：current_object_idx 置已完成实例数后求值，首层温度写在展开文本之前；
        // 展开文本自设热床（M140 / M190）或喷嘴温度（M104 / M109）时不写对应的引擎温度行。模板为空时不求值。
        _currentObjectIdx = finished;
        var byObject = new TemplateCall(WriterInsertionPoint.PrintingByObject, _tool, 0, 0, _m.GcodePosition(), TemplateRetracted(), new long[_retracted.Length]);
        if (_templates.HasTemplate(byObject))
        {
            TemplateOutcome o = Run(byObject, beforeText: FirstLayerTemps);
            TakeOver(o);
        }
        else
        {
            FirstLayerTemps(string.Empty);
        }

        _lastLayerZ = 0;
        _mergedSkirtDone = true;
        _forceFanNext = true;
        return first;
    }

    /// <summary>新实例的首层温度（原版 _print_first_layer_bed_temperature / _print_first_layer_extruder_temperatures，wait = false）。<paramref
    /// name="text"/> 为 <c>printing_by_object_gcode</c> 的展开文本（模板为空时为空串）。</summary>
    private void FirstLayerTemps(string text)
    {
        // 热床：文本自设时不写，状态照记（原版总调 set_bed_temperature 记下当前值）。
        if (_s.BedTemperatureInitialLayer > 0 && _lastBedTemp != _s.BedTemperatureInitialLayer)
        {
            if (!SetsTemperature(text, 140, 190, out _))
            {
                _e.Line("temp.bed", GcEmitter.A("t", _s.BedTemperatureInitialLayer));
            }

            _lastBedTemp = _s.BedTemperatureInitialLayer;
        }

        // 喷嘴：文本自设时不写，当前耗材的温度状态取文本里最后一个 S 值（0–999 之外取首层温度）。
        if (SetsTemperature(text, 104, 109, out int byText))
        {
            int t = byText is >= 0 and < 1000 ? byText : _s.Filament(_tool).NozzleTemperatureInitialLayer;
            NoteTemp(_tool, t, confirms: false);
            return;
        }

        int maxUsed = -1;
        for (int f = 0; f < _used.Length; f++)
        {
            if (_used[f])
            {
                maxUsed = f;
            }
        }

        // 各已用耗材按号写首层温度；ooze_prevention 开时非当前耗材取停放值（idle_temperature，没有时首层温度 + standby_temperature_delta），
        // 当前耗材（新实例的首个耗材）放到最后写。
        int activeTemp = -1;
        for (int f = 0; f < _used.Length; f++)
        {
            if (!_used[f])
            {
                continue;
            }

            var id = new FilamentId(f);
            int t = _s.Filament(id).NozzleTemperatureInitialLayer;
            bool active = !_s.OozePrevention || id == _tool;
            if (!active)
            {
                int idle = f < _job.IdleTemperatures.Count ? _job.IdleTemperatures[f] : 0;
                t = f < _job.MaterialParked.Count && _job.MaterialParked[f] is double parked ? Machine.CalibrationMaterials.LRound(parked)
                    : idle == 0 ? t + _job.StandbyTemperatureDelta : idle;
            }

            if (t <= 0)
            {
                continue;
            }

            if (active && _s.OozePrevention)
            {
                activeTemp = t;
                continue;
            }

            FirstLayerTemp(id, t, maxUsed);
        }

        if (activeTemp > 0)
        {
            FirstLayerTemp(_tool, activeTemp, maxUsed);
        }
    }

    /// <summary>原版 custom_gcode_sets_temperature（G10 不看）：某行（跳过行首空格与制表符）以 <c>M</c> 起头、其后 strtol 读出的整数为 <paramref name="noWait"/> 或
    /// <paramref name="wait"/> 时为真；<paramref name="temp"/> 为这些行里最后一个 <c>S</c> 字的整数值（没有为 −1）。</summary>
    internal static bool SetsTemperature(string text, int noWait, int wait, out int temp)
    {
        temp = -1;
        bool sets = false;
        foreach (string raw in text.Split('\n'))
        {
            ReadOnlySpan<char> t = raw.AsSpan().TrimStart(" \t");
            if (t.Length == 0 || t[0] != 'M')
            {
                continue;
            }

            t = t[1..];
            if (StrToL(ref t) is not long code || (code != noWait && code != wait))
            {
                continue;
            }

            sets = true;
            while (t.Length > 0 && t[0] is not (';' or '\r'))
            {
                t = t.TrimStart(" \t");
                if (t.Length > 0 && t[0] == 'S')
                {
                    t = t[1..].TrimStart(" \t");
                    if (StrToL(ref t) is long s)
                    {
                        temp = (int)s;
                    }
                }
                else
                {
                    int w = 0;
                    while (w < t.Length && t[w] is not (' ' or '\t' or ';' or '\r'))
                    {
                        w++;
                    }

                    t = t[w..];
                }
            }
        }

        return sets;
    }

    /// <summary>strtol（十进制）：跳过前导空白、可带符号；读不出数字时返回 null 且不前移。值按 long 饱和（温度行不会越界）。</summary>
    private static long? StrToL(ref ReadOnlySpan<char> t)
    {
        ReadOnlySpan<char> u = t.TrimStart(" \t\r\v\f");
        int sign = 1;
        if (u.Length > 0 && (u[0] == '+' || u[0] == '-'))
        {
            sign = u[0] == '-' ? -1 : 1;
            u = u[1..];
        }

        int d = 0;
        long n = 0;
        while (d < u.Length && char.IsAsciiDigit(u[d]))
        {
            n = n < 100_000_000_000L ? (n * 10) + (u[d] - '0') : n;
            d++;
        }

        if (d == 0)
        {
            return null;
        }

        t = u[d..];
        return sign * n;
    }

    /// <summary>当前实例的最常用头（原版 cal_most_used_extruder 按该物体自己的层表）：逐层把该实例用到的耗材换成头、每层每头计一次，取次数最多的头，并列取编号大的。</summary>
    private static int MostUsedHead(TimelapseJob tl, IReadOnlyList<LayerToolpaths> paths, int[] outs, ObjectRef inst)
    {
        var count = new int[tl.NozzleCount];
        var seen = new bool[tl.NozzleCount];
        foreach (int o in outs)
        {
            Array.Clear(seen);
            foreach (ToolBlock b in OnlyInstance(paths[o], inst).Blocks)
            {
                if (b.Segments.Length == 0)
                {
                    continue; // 只有别的实例片段的块：该物体的 tool_ordering 没有这个耗材
                }

                int f = b.Filament.Value;
                int head = f < tl.FilamentHead.Count ? tl.FilamentHead[f] : -1;
                if (head >= 0 && head < count.Length && !seen[head])
                {
                    seen[head] = true;
                    count[head]++;
                }
            }
        }

        int mostUsed = 0;
        for (int e = 1; e < count.Length; e++)
        {
            if (count[e] >= count[mostUsed])
            {
                mostUsed = e;
            }
        }

        return mostUsed;
    }

    private void FirstLayerTemp(FilamentId id, int t, int maxUsed)
    {
        CheckNozzleTemp(id, t);
        NoteTemp(id, t, confirms: false);
        if (TempWithTool(maxUsed))
        {
            _e.Line("temp.layer2", GcEmitter.A("t", t), GcEmitter.A("n", id.Value));
        }
        else
        {
            _e.Line("temp.layer2_single", GcEmitter.A("t", t));
        }
    }

    /// <summary>引擎设温行带不带 T（原版 <c>GCodeWriter::set_temperature</c>）：用到的耗材号最大值 &gt; 0，且没开 <c>single_extruder_multi_material</c>（SEMM
    /// 时原版一律不带 T；SEMM 只在用 1 种耗材时放行）。</summary>
    private bool TempWithTool(int maxUsed) => maxUsed > 0 && !_s.SingleExtruderMultiMaterial;
}
