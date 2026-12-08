using System.Collections.Generic;
using System.Globalization;
using SlicerNet.Core.Pipeline;
using SlicerNet.Core.Pipeline.Stages;

namespace SlicerNet.Core.GCode;

/// <summary>
/// 写完后按头查挤出范围与限高〔Lix GCodeProcessor.cpp check_multi_extruder_gcode_valid〕：按耗材汇总写出器自己的挤出行终点（模板里的挤出不算）的包围盒与最高 Z。
/// 多头机上该耗材所在头的不可打印区（<c>printable_area</c> − 该头区域）任一连通块的包围盒与之相交（含边界），或最高 Z 高于该头非 0 的 <c>extruder_printable_height</c>，
/// 即 <c>EXTRUDER_AREA_GCODE</c>（R2，<c>E-SAFETY-REJECT</c>，退出码 3，不回退；原版退出码 −102 映射为 3）。限高为 0 或 nil 时不判。
/// </summary>
internal sealed partial class GcodeWriter
{
    internal const string ExtruderAreaGcodeCode = "EXTRUDER_AREA_GCODE";

    private readonly SortedDictionary<int, Extent> _extents = [];

    private bool _trackExtents;

    private bool _trackExtentsSet;

    private bool TrackExtents
    {
        get
        {
            if (!_trackExtentsSet)
            {
                _trackExtents = _s.ExtruderAreas.MultiHead && _s.ExtruderAreas.Configured;
                _trackExtentsSet = true;
            }

            return _trackExtents;
        }
    }

    private void RecordExtrusion(long x, long y, long z)
    {
        int f = _tool.Value;
        _extents[f] = _extents.TryGetValue(f, out Extent e) ? e.With(x, y, z) : new Extent(x, y, x, y, z);
    }

    private void CheckExtruderAreas()
    {
        if (!TrackExtents || _extents.Count == 0)
        {
            return;
        }

        var problems = new List<string>();
        foreach ((int f, Extent e) in _extents)
        {
            int head = _s.Head(new Model.FilamentId(f));
            foreach (Geo.BoundingBox2 u in _s.ExtruderAreas.UnprintableBoxes(head, _s.PrintableAreaBed))
            {
                if (u.Min.X <= e.MaxX && e.MinX <= u.Max.X && u.Min.Y <= e.MaxY && e.MinY <= u.Max.Y)
                {
                    problems.Add(string.Create(CultureInfo.InvariantCulture,
                        $"filament {f + 1} (extruder {head + 1}): extrusions X {FormatMm(e.MinX)}..{FormatMm(e.MaxX)} Y {FormatMm(e.MinY)}..{FormatMm(e.MaxY)} reach the area this extruder cannot print (X {FormatMm(u.Min.X)}..{FormatMm(u.Max.X)} Y {FormatMm(u.Min.Y)}..{FormatMm(u.Max.Y)})"));
                    break;
                }
            }

            if (_s.ExtruderAreas.HasOwnHeight(head) && e.MaxZ > _s.ExtruderAreas.HeightNm(head, _s.PrintableHeightNm))
            {
                problems.Add(string.Create(CultureInfo.InvariantCulture,
                    $"filament {f + 1} (extruder {head + 1}): extrusions reach Z {FormatMm(e.MaxZ)} above the extruder printable height {FormatMm(_s.ExtruderAreas.HeightNm(head, _s.PrintableHeightNm))}"));
            }
        }

        if (problems.Count == 0)
        {
            return;
        }

        // 原版 CLI 文本：Found G-code in unprintable area of multi-extruder printers after slicing.（退出码 −102）
        string value = "Found G-code in unprintable area of multi-extruder printers after slicing (original exit code -102): " + string.Join("; ", problems);
        throw new WriterSafetyRejectException(SupportReason.Of("model", ExtruderAreaGcodeCode, value, ExtruderAreaGcodeCode) with
        {
            Hint = SafetyHints.Build(SafetyHints.ExtruderAreaGcode, new Dictionary<string, string>()),
        });
    }

    /// <summary>一个耗材的挤出终点包围盒与最高 Z（热床坐标 nm）。</summary>
    private readonly record struct Extent(long MinX, long MinY, long MaxX, long MaxY, long MaxZ)
    {
        public Extent With(long x, long y, long z) =>
            new(System.Math.Min(MinX, x), System.Math.Min(MinY, y), System.Math.Max(MaxX, x), System.Math.Max(MaxY, y), System.Math.Max(MaxZ, z));
    }
}
