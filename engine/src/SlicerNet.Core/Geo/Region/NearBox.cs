using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Geo;

/// <summary>
/// 逐岛对整层求布尔前的预筛：只留外轮廓包围盒与给定盒相交的多边形，并去掉其中包围盒与盒不相交的孔。被去掉的环与盒内的被裁者不相交，
/// 点集结果不变；库的输出仍可有取整量级的差（实测 18000 次中 5 次，面积差 &lt; 0.02 µm²，判定无一改变），只给只看面积或空否的调用方用。
/// 不照〔Lix `ClipperUtils.cpp` clip_clipper_polygon_with_subject_bbox〕换弦：换弦后取整差更多（同一实测 11 次）。
/// </summary>
internal static class NearBox
{
    public static PolygonSet Select(PolygonSet s, BoundingBox2 box)
    {
        ArgumentNullException.ThrowIfNull(s);
        if (box.IsEmpty)
        {
            return PolygonSet.Empty;
        }

        List<Polygon>? kept = null;
        for (int i = 0; i < s.Count; i++)
        {
            Polygon p = s[i];
            Polygon? q = Disjoint(BoundingBox2.Of(p.Outer), box) ? null : WithoutFarHoles(p, box);
            if (kept is null && !ReferenceEquals(q, p))
            {
                kept = new List<Polygon>(s.Count);
                for (int j = 0; j < i; j++)
                {
                    kept.Add(s[j]);
                }
            }

            if (kept is not null && q is not null)
            {
                kept.Add(q);
            }
        }

        return kept is null ? s : kept.Count == 0 ? PolygonSet.Empty : PolygonSet.Create(kept);
    }

    private static Polygon WithoutFarHoles(Polygon p, BoundingBox2 box)
    {
        List<Point2[]>? holes = null;
        for (int h = 0; h < p.HoleCount; h++)
        {
            bool far = Disjoint(BoundingBox2.Of(p.Hole(h)), box);
            if (far && holes is null)
            {
                holes = new List<Point2[]>(p.HoleCount);
                for (int j = 0; j < h; j++)
                {
                    holes.Add(p.Hole(j).ToArray());
                }
            }
            else if (!far && holes is not null)
            {
                holes.Add(p.Hole(h).ToArray());
            }
        }

        if (holes is null)
        {
            return p;
        }

        return GeoBackendSelection.IsLibrary ? Polygon.CreateLight(p.Outer, holes) : Polygon.Create(p.Outer, holes);
    }

    private static bool Disjoint(BoundingBox2 a, BoundingBox2 b) =>
        a.Max.X < b.Min.X || b.Max.X < a.Min.X || a.Max.Y < b.Min.Y || b.Max.Y < a.Min.Y;
}
