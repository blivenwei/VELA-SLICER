using System;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Paths;
using SlicerNet.Core.ToolChange;

namespace SlicerNet.Core.GCode;

/// <summary>写出器的裙边部分，照原版〔Lix GCode.cpp〕：打裙边的层在层头之后、第一次换刀之前，用当前已激活的工具由外向内打全部圈；第 0 层最外圈从 P7t 定好的起点起，其余从当前位置最近的顶点起。线宽按当前工具所在头的
/// <c>initial_layer_line_width</c>，写在对象片段之外。</summary>
internal sealed partial class GcodeWriter
{
    private (int Count, int LastLayer, long LastZNm)[]? _skirtGroupDone;

    private void WriteSkirt(OutputLayer layer, LayerCoolingPlan cooling)
    {
        if (_job.Plan?.Skirt is not { PerObject: false } skirt || skirt.MergedAt(layer.Index, layer.ThicknessNm, _seqLayer >= 0 ? _seqFlat : -1, _mergedSkirtDone) is not (true, long height))
        {
            return;
        }

        WriteSkirtLoops(skirt, skirt.Groups[0], null, layer, height, CoolingCap(cooling, _tool));
    }

    /// <summary>
    /// 逐件写出时本物体层先打共用裙边（第一个实例、层视图号在裙边层内）：换层出口不交给无塔换刀（<see cref="DefersLayerExit"/> 按输出层号查裙边，物体层网格不同时两者不同）。
    /// </summary>
    private bool SequentialMergedSkirtHere(OutputLayer layer) => _job.Plan?.Skirt is { PerObject: false } skirt && skirt.MergedAt(layer.Index, 0, _seqFlat, _mergedSkirtDone).Print;

    /// <summary>逐物体模式〔Lix GCode.cpp〕：本块第一次访问实例时，若其所在组本层还没打、已打层数未到 <c>skirt_height</c>（防风墙不限），由当前工具在该实例的 brim 与对象片段之前打该组全部圈；第 0
    /// 层没打过的组以后不再打。层高按本组上次打裙边的层顶到本层层顶（第一次为本层层厚）。</summary>
    private void WriteObjectSkirtGroup(ObjectRef instance, OutputLayer layer, CoolingFeed? cap)
    {
        if (_job.Plan?.Skirt is not { PerObject: true } skirt)
        {
            return;
        }

        int g = DueSkirtGroup(skirt, instance, layer);
        if (g < 0)
        {
            return;
        }

        (int count, int _, long lastZ) = _skirtGroupDone![g];
        bool first = count == 0;
        long height = first ? layer.ThicknessNm : layer.ZNm - lastZ;
        WriteSkirtLoops(skirt, skirt.Groups[g], instance, layer, height, cap);
        _skirtGroupDone[g] = (count + 1, layer.Index, layer.ZNm);
    }

    /// <summary>逐物体模式：实例所在组本层是否该打（返回组号，不该打为 −1）；条件见 <see cref="WriteObjectSkirtGroup"/>。</summary>
    private int DueSkirtGroup(SkirtPlan skirt, ObjectRef instance, OutputLayer layer)
    {
        _skirtGroupDone ??= new (int, int, long)[skirt.Groups.Length];
        return DueSkirtGroup(skirt, _skirtGroupDone, instance, layer.Index);
    }

    /// <summary><see cref="DueSkirtGroup(SkirtPlan, ObjectRef, OutputLayer)"/> 的纯函数形式（写出器与层时间模型共用）：<paramref name="done"/>
    /// 为各组（已打层数，上次层号，上次层顶），null 视为都没打过。</summary>
    internal static int DueSkirtGroup(SkirtPlan skirt, (int Count, int LastLayer, long LastZNm)[]? done, ObjectRef instance, int layerIndex)
    {
        int g = skirt.GroupOf(instance);
        if (g < 0 || (skirt.SkirtLayerMarks is bool[] mk ? !mk[layerIndex] : skirt.SupportOnlyLayers is bool[] so && so[layerIndex]))
        {
            return -1; // 只有支撑的层不打（原版 has_skirt 只在物体层上）；有筏时按 mark_skirt_layers 的标记，筏层可打
        }

        (int count, int lastLayer, long _) = done is null ? default : done[g];
        bool first = count == 0;
        return (!first && lastLayer == layerIndex) || (first && layerIndex != 0) || (!skirt.Infinite && count >= skirt.Height) ? -1 : g;
    }

    /// <summary>
    /// 本层若先打裙边，其第一圈的起点（换层出口判回抽用）；否则 null。合并模式看本层是否打裙边；逐物体模式看本层第一块第一段的实例所在组是否该打。
    /// </summary>
    private Point2? SkirtStartPoint(ReadOnlySpan<LayerStep> steps, LayerToolpaths tp, OutputLayer layer) =>
        SkirtStartPoint(_job.Plan?.Skirt, _skirtGroupDone, steps, tp, layer.Index, Here(), _mergedSkirtDone, _seqLayer >= 0 ? _seqFlat : -1);

    /// <summary><see cref="SkirtStartPoint(ReadOnlySpan{LayerStep}, LayerToolpaths, OutputLayer)"/> 的纯函数形式（写出器与层时间模型共用）：<paramref
    /// name="here"/> 为当前位置（内部坐标，未知为 null），<paramref name="done"/> 同 <see cref="DueSkirtGroup(SkirtPlan, ValueTuple{int, int, long}[],
    /// ObjectRef, int)"/>。</summary>
    /// <param name="mergedDone">逐件打印时共用裙边已在第一个实例打过（不再打）。</param>
    /// <param name="flat">逐件写出时本层的扁平序列位置（有逐件合并裙边表时查表）；非逐件为 −1。</param>
    internal static Point2? SkirtStartPoint(SkirtPlan? skirt, (int Count, int LastLayer, long LastZNm)[]? done, ReadOnlySpan<LayerStep> steps, LayerToolpaths tp, int layerIndex, Point2? here, bool mergedDone = false, int flat = -1)
    {
        if (skirt is null)
        {
            return null;
        }

        SkirtGroup? group = null;
        ObjectRef? visitor = null;
        if (!skirt.PerObject && skirt.MergedAt(layerIndex, 0, flat, mergedDone).Print)
        {
            group = skirt.Groups[0];
        }
        else if (skirt.PerObject && steps.Length > 0 && steps[0].Kind == LayerStepKind.Block)
        {
            foreach (PathSegment seg in tp.Blocks[steps[0].Index].Segments)
            {
                if (seg.Paths.Length == 0)
                {
                    continue;
                }

                if (seg.Attribution is ObjectRef o && DueSkirtGroup(skirt, done, o, layerIndex) is int g and >= 0)
                {
                    group = skirt.Groups[g];
                    visitor = o;
                }

                break;
            }
        }

        if (group is null)
        {
            return null;
        }

        ReadOnlySpan<Point2[]> loops = group.Loops;
        int i = layerIndex != 0 && skirt.SingleLoopAfterFirst ? loops.Length - 1 : 0;
        return layerIndex == 0 && i == 0 ? group.FirstLoop(visitor)[0] : FromNearest(loops[i], here)[0];
    }

    /// <summary>
    /// 打一组的圈（由外向内）：第 0 层最外圈从 P7t 定好的起点起，其余从当前位置最近的顶点起；<c>single_loop_draft_shield</c> 时第 0 层之后只打最内一圈。
    /// 线宽按当前工具所在头的 <c>initial_layer_line_width</c>，写在对象片段之外；之前若有打开的对象片段先按层内出口结束。
    /// 逐物体模式第 0 层最外圈按先打到本组的实例 <paramref name="visitor"/> 取（<see cref="SkirtGroup.FirstLoop"/>），合并模式为 null。
    /// </summary>
    private void WriteSkirtLoops(SkirtPlan skirt, SkirtGroup group, ObjectRef? visitor, OutputLayer layer, long heightNm, CoolingFeed? cap)
    {
        FilamentSettings fil = _s.Filament(_tool);
        long width = fil.SkirtWidthNm > 0 ? fil.SkirtWidthNm : skirt.LineWidthNm;
        ReadOnlySpan<Point2[]> loops = group.Loops;
        int start = layer.Index != 0 && skirt.SingleLoopAfterFirst ? loops.Length - 1 : 0;
        for (int i = start; i < loops.Length; i++)
        {
            Point2[] ring = layer.Index == 0 && i == 0 ? group.FirstLoop(visitor) : FromNearest(loops[i], Here());
            var path = new ExtrusionPath(ring, true, width, heightNm, ExtrusionRole.Skirt, layer.Index == 0, default, null);
            if (_openSegment is not null)
            {
                WriteTravelAccel(path, layer);
            }

            ExitSegment(ExitKind.InLayer, _subZ ?? layer.ZNm, null, ring[0], crossingRole: ExtrusionRole.Skirt);
            _segSubZ = null;
            WritePath(path, layer, cap, _firstPathOfLayer);
            _firstPathOfLayer = false;
        }

        if (layer.Index == 0)
        {
            _crossing.DisableOnce(); // 首层裙边之后到物体第一点的空驶不规划〔Lix GCode.cpp〕
        }
    }

    /// <summary>当前位置（内部坐标）；未知为 null。</summary>
    private Point2? Here() =>
        _m.X is long x && _m.Y is long y ? _job.Objects.Translation.ToInternal(new Point2(x, y)) : null;

    /// <summary>环旋转到离 <paramref name="here"/>（内部坐标）最近的顶点起；位置未知时原样（写出器与层时间模型共用）。</summary>
    internal static Point2[] FromNearest(Point2[] ring, Point2? here)
    {
        if (here is not Point2 h)
        {
            return ring;
        }

        int best = 0;
        Int128 bestD = Int128.MaxValue;
        for (int i = 0; i < ring.Length; i++)
        {
            Int128 dx = ring[i].X - h.X, dy = ring[i].Y - h.Y;
            Int128 d = (dx * dx) + (dy * dy);
            if (d < bestD)
            {
                bestD = d;
                best = i;
            }
        }

        var r = new Point2[ring.Length];
        for (int i = 0; i < ring.Length; i++)
        {
            r[i] = ring[(best + i) % ring.Length];
        }

        return r;
    }
}
