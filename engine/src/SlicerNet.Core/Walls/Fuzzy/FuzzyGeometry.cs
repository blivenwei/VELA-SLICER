using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Support;

namespace SlicerNet.Core.Walls.Fuzzy;

/// <summary>
/// 绒毛皮的区域运算（<see cref="IFuzzyGeometry"/>）：照原版 <c>ClipperUtils</c> 的 ExPolygons 口径，一律走 Clipper1（<see cref="ClassicGeo"/>，
/// <c>*_ex</c> 求路径后求并一次取孔洞树；<c>offset_ex</c> 逐块偏置后整体求并；缺省斜接、斜接限 3）〔Lix 3bd21e04 `ClipperUtils.cpp`〕；
/// <c>split_line</c> 见 <see cref="FuzzyLineSplit"/>。带孔多边形表次序即 Clipper 孔洞树的深度优先次序（原版容器次序），不做规范排序。无状态，可共用。
/// </summary>
internal sealed class FuzzyGeometry : IFuzzyGeometry
{
    public static FuzzyGeometry Instance { get; } = new();

    public List<Polygon> OffsetEx(IReadOnlyList<Polygon> expolygons, float delta) => ToList(ClassicGeo.OffsetEx(ToSet(expolygons), delta));

    public List<Polygon> UnionEx(IReadOnlyList<Polygon> expolygons) => ToList(ClassicGeo.UnionEx(ToSet(expolygons)));

    public List<Polygon> DiffEx(IReadOnlyList<Polygon> subject, IReadOnlyList<Polygon> clip) => ToList(ClassicGeo.DifferenceEx(ToSet(subject), ToSet(clip)));

    public List<Polygon> IntersectionEx(IReadOnlyList<Polygon> subject, IReadOnlyList<Polygon> clip) => ToList(ClassicGeo.IntersectEx(ToSet(subject), ToSet(clip)));

    public List<SplitLineJunction> SplitLine(IReadOnlyList<Point2> path, IReadOnlyList<Polygon> clip, bool closed) => FuzzyLineSplit.SplitLine(path, clip, closed);

    /// <summary>按给定次序成集合（不规范化、不排序：与 Clipper 孔洞树出块同一口径）。</summary>
    internal static PolygonSet ToSet(IReadOnlyList<Polygon> list)
    {
        if (list.Count == 0)
        {
            return PolygonSet.Empty;
        }

        var arr = new Polygon[list.Count];
        for (int i = 0; i < arr.Length; i++)
        {
            arr[i] = list[i];
        }

        return PolygonSet.CreateTrusted(arr, null);
    }

    internal static List<Polygon> ToList(PolygonSet set)
    {
        var o = new List<Polygon>(set.Count);
        for (int i = 0; i < set.Count; i++)
        {
            o.Add(set[i]);
        }

        return o;
    }
}
