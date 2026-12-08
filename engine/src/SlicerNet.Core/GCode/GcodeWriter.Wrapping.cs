using System;
using System.Collections.Generic;
using SlicerNet.Core.Paths;

namespace SlicerNet.Core.GCode;

/// <summary>缠绕检测的作业级输入：原版 <c>most_used_extruder</c>、<c>physical_extruder_map</c>（越界取第 0 个）与各耗材所在头，与延时摄影同一求法（<see cref="TimelapseJob"/>）。</summary>
internal sealed record WrappingJob(int MostUsedExtruder, IReadOnlyList<int> PhysicalExtruderMap, IReadOnlyList<int> FilamentHead);

internal sealed partial class GcodeWriter
{
    private bool _wrappingInserted;   // 本层是否已插入（原版 has_insert_wrapping_detection_gcode，逐层复位）

    /// <summary>每层一次的缠绕检测插入〔Lix 3bd21e04 GCode.cpp〕：有塔片的层在第一个塔步骤之前（延时摄影之后），没有塔片的层在第一个块之前（裙边之后）。回抽（含抬升）照延时摄影传统路径；之后 XY 视为未知，Z 取模板最后的
    /// Z（由 <see cref="TakeOver"/> 接管）。</summary>
    private void WrappingDetection(OutputLayer layer)
    {
        if (_job.Wrapping is not { } wj || _wrappingInserted)
        {
            return;
        }

        FilamentSettings fil = _s.Filament(_tool);
        if (_openSegment is not null)
        {
            ExitSegment(ExitKind.Forced, _m.Z ?? layer.ZNm, null, null);
        }
        else if (_retracted[_tool.Value] == 0 && fil.RetractLengthNm > 0)
        {
            RetractInPlace(fil);
        }

        int cur = _tool.Value < wj.FilamentHead.Count ? wj.FilamentHead[_tool.Value] : 0;
        FlushDeferredLift(); // 推迟的出口抬升（换层出口已清 _openSegment）：插入块会走 XY，先补写原来的纯 Z
        Stream.MarkTemplateBlockStart();
        TemplateOutcome o = Run(new TemplateCall(WriterInsertionPoint.WrappingDetection, _tool, ELayer(layer), layer.ZNm, _m.GcodePosition(),
            TemplateRetracted(), new long[_retracted.Length], MaxLayerZNm: _timelapseMaxZ,
            PhysicalExtruders: (Physical(wj.PhysicalExtruderMap, wj.MostUsedExtruder), Physical(wj.PhysicalExtruderMap, cur))));
        TakeOver(o);
        _m.RequireXy();
        _wrappingInserted = true;
    }

    private static int Physical(IReadOnlyList<int> map, int extruder) =>
        map.Count == 0 ? 0 : extruder >= 0 && extruder < map.Count ? map[extruder] : map[0];
}
