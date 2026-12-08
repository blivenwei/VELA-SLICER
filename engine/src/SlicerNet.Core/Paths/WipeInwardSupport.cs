using System.Collections.Generic;
using System.Runtime.InteropServices;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Paths;

internal readonly record struct WipeLine(Point2 A, Point2 B);

/// <summary>内收擦嘴的支撑（<c>wipe_inward</c>）〔Lix 3bd21e04 <c>WipePathHelpers.cpp</c>、<c>GCode.cpp</c>
/// extrude_perimeters〕：本区域本岛在这条外墙环之前写出的墙（按写出次序）。<paramref name="Inner"/> 为其中带内墙段的墙（整条，原版 any_of
/// is_internal_perimeter）；<paramref name="FrontWidthNm"/> 为本环第一条路径的线宽。</summary>
internal sealed record WipeInwardSupport(List<WipeLine> PrintedAll, int PrintedCount, List<WipeLine> InnerAll, int InnerCount, long FrontWidthNm)
{
    public WipeLine[] Printed => [.. CollectionsMarshal.AsSpan(PrintedAll)[..PrintedCount]];

    public WipeLine[] Inner => [.. CollectionsMarshal.AsSpan(InnerAll)[..InnerCount]];
}
