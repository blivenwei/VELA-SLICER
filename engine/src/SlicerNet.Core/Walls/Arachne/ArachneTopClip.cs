using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo.Region;
using SlicerNet.Core.Geo.SegmentVoronoi;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.Walls.Arachne;

/// <summary>顶面填充替代内墙（<c>top_surface_expansion</c> 与单顶墙同开）的变线宽墙一支，照 OrcaSlicer 2.5.2 翻译〔`PerimeterGenerator.cpp`
/// clip_inner_walls_over_top〕：已出的内墙按中心线剪去越入顶面的部分，剪口向外退半个内墙线宽；剪掉的长度不到两个线宽的墙线整条保留，其覆盖带交回调用方从顶面区扣除；剪剩的短于一个线宽的碎段丢弃。</summary>
internal static class ArachneTopClip
{
    private const double ScaledEpsilon = ArachneMath.ScaledEpsilon;

    /// <summary>就地剪 <paramref name="innerPerimeters"/>；返回整条保留、但擦到顶面的墙线的覆盖带（原版 kept_over_top）。</summary>
    internal static List<Point2[]> ClipInnerWallsOverTop(List<List<ExtrusionLine>> innerPerimeters, PolygonSet top, long perimeterWidth, in RegionOptions ro, CancellationToken ct)
    {
        var keptOverTop = new List<Point2[]>();
        if (top.Count == 0)
        {
            return keptOverTop;
        }

        BoundingBox2 tb = Infill.InfillGeometry.Box(top);
        long e = (long)ScaledEpsilon;
        var topBox = new BoundingBox2(new Point2(tb.Min.X - e, tb.Min.Y - e), new Point2(tb.Max.X + e, tb.Max.Y + e));
        var miter = new OffsetOptions { Join = JoinKind.Miter, MiterLimit = 3.0, Region = ro };
        PolygonSet grown = RegionOps.Offset(RingInput.FromSet(top), MedialAxisGeometry.RoundHalfAway(perimeterWidth / 2.0), miter);
        var cut = new EdgeTree(grown);
        var square = new OffsetOptions { Join = JoinKind.Square, Region = ro };

        foreach (List<ExtrusionLine> group in innerPerimeters)
        {
            ct.ThrowIfCancellationRequested();
            var kept = new List<ExtrusionLine>(group.Count);
            foreach (ExtrusionLine el in group)
            {
                if (el.Count == 0)
                {
                    continue;
                }

                Point2[] centerline = el.Points();
                double over = OverTopLength(centerline, top, topBox, ro);
                if (over <= 0)
                {
                    kept.Add(el);
                    continue;
                }

                double total = PathLength(el.Junctions);
                if (over >= total - ScaledEpsilon)
                {
                    continue; // 整条在顶面上
                }

                List<List<Junction>> pieces = Stitch(ClipOutside(el, cut));
                double keptLength = 0;
                foreach (List<Junction> piece in pieces)
                {
                    keptLength += PathLength(piece);
                }

                if (total - keptLength < 2.0 * perimeterWidth)
                {
                    long width = 0;
                    foreach (Junction j in el.Junctions)
                    {
                        width = Math.Max(width, j.W);
                    }

                    if (centerline.Length >= 2 && width > 0)
                    {
                        PolygonSet band = RegionOps.OffsetPolylines(PolylineInput.FromLines([centerline]), MedialAxisGeometry.RoundHalfAway(width / 2.0), EndKind.Butt, square);
                        keptOverTop.AddRange(WallGenerator.RingsOf(band));
                    }

                    kept.Add(el);
                    continue;
                }

                foreach (List<Junction> piece in pieces)
                {
                    var clipped = new ExtrusionLine(el.InsetIdx, el.IsOdd);
                    foreach (Junction j in piece)
                    {
                        clipped.Junctions.Add(new Junction(j.P, j.W, el.InsetIdx));
                    }

                    if (clipped.Count >= 2 && clipped.Length() >= perimeterWidth)
                    {
                        kept.Add(clipped); // 碎段丢弃
                    }
                }
            }

            group.Clear();
            group.AddRange(kept);
        }

        return keptOverTop;
    }

    /// <summary>原版 over_top_length：中心线落在顶面区内的长度（包围盒不相交时为 0）。</summary>
    private static double OverTopLength(Point2[] centerline, PolygonSet top, BoundingBox2 topBox, in RegionOptions ro)
    {
        if (centerline.Length < 2)
        {
            return 0;
        }

        BoundingBox2 b = BoundingBox2.Of(centerline);
        if (b.Max.X < topBox.Min.X || topBox.Max.X < b.Min.X || b.Max.Y < topBox.Min.Y || topBox.Max.Y < b.Min.Y)
        {
            return 0;
        }

        PolylineSet inside = RegionOps.ClipPolylines(PolylineInput.FromLines([centerline]), RingInput.FromSet(top), FillRule.NonZero, ClipKeep.Inside, ro);
        double length = 0;
        for (int c = 0; c < inside.Count; c++)
        {
            ReadOnlySpan<Point2> pts = inside[c];
            for (int t = 1; t < pts.Length; t++)
            {
                length += Dist(pts[t - 1], pts[t]);
            }
        }

        return length;
    }

    private static double Dist(Point2 a, Point2 b)
    {
        double dx = b.X - (double)a.X, dy = b.Y - (double)a.Y;
        return Math.Sqrt((dx * dx) + (dy * dy));
    }

    /// <summary>原版 clipper_z_path_length：结点间直线长度之和（不加闭合边，闭合线首末结点相同）。</summary>
    private static double PathLength(List<Junction> js)
    {
        double len = 0;
        for (int k = 1; k < js.Count; k++)
        {
            len += Dist(js[k - 1].P, js[k].P);
        }

        return len;
    }

    /// <summary>原版 clip_extrusion(subject, top ⊕ w/2, ctDifference)：墙线在剪区边界处插点（线宽按位置线性插值），按段中点留下剪区外的连续段，次序与走向同墙线。</summary>
    private static List<List<Junction>> ClipOutside(ExtrusionLine el, EdgeTree cut)
    {
        var pts = new List<Point2> { el.Junctions[0].P };
        var ws = new List<double> { el.Junctions[0].W };
        for (int i = 0; i + 1 < el.Junctions.Count; i++)
        {
            Point2 a = el.Junctions[i].P, b = el.Junctions[i + 1].P;
            double wa = el.Junctions[i].W, wb = el.Junctions[i + 1].W;
            if (!cut.IsEmpty && a != b)
            {
                List<double> ts = cut.Crossings(a, b);
                StableSort.Sort(ts);
                foreach (double t in ts)
                {
                    var q = new Point2(MedialAxisGeometry.RoundHalfAway(a.X + (t * (b.X - a.X))), MedialAxisGeometry.RoundHalfAway(a.Y + (t * (b.Y - a.Y))));
                    if (q != pts[^1] && q != b)
                    {
                        pts.Add(q);
                        ws.Add(wa + (t * (wb - wa)));
                    }
                }
            }

            pts.Add(b);
            ws.Add(wb);
        }

        var result = new List<List<Junction>>();
        List<Junction>? run = null;
        for (int i = 0; i + 1 < pts.Count; i++)
        {
            double mx = (pts[i].X + (double)pts[i + 1].X) / 2, my = (pts[i].Y + (double)pts[i + 1].Y) / 2;
            bool outside = cut.IsEmpty || !cut.Contains(mx, my);
            if (!outside)
            {
                run = null;
                continue;
            }

            if (run is null)
            {
                run = [new Junction(pts[i], MedialAxisGeometry.RoundHalfAway(ws[i]), el.InsetIdx)];
                result.Add(run);
            }

            run.Add(new Junction(pts[i + 1], MedialAxisGeometry.RoundHalfAway(ws[i + 1]), el.InsetIdx));
        }

        return result;
    }

    /// <summary>原版把首尾相接的剪段重新接起（闭合墙线在起点被当作开放线切开）：两段端点在 SCALED_EPSILON 内相同即接成一段（必要时反向），直到不能再接。</summary>
    private static List<List<Junction>> Stitch(List<List<Junction>> pieces)
    {
        static bool Same(Point2 p, Point2 q) => Math.Abs(p.X - q.X) <= ScaledEpsilon && Math.Abs(p.Y - q.Y) <= ScaledEpsilon;
        for (int i = 0; i < pieces.Count; ++i)
        {
            for (int j = i + 1; j < pieces.Count;)
            {
                List<Junction> a = pieces[i], b = pieces[j];
                if (Same(a[0].P, b[0].P) || Same(a[0].P, b[^1].P))
                {
                    a.Reverse();
                }

                if (Same(a[^1].P, b[^1].P))
                {
                    b.Reverse();
                }

                if (Same(a[^1].P, b[0].P))
                {
                    a.AddRange(b.GetRange(1, b.Count - 1));
                    pieces.RemoveAt(j);
                    j = i + 1;
                }
                else
                {
                    ++j;
                }
            }
        }

        return pieces;
    }
}
