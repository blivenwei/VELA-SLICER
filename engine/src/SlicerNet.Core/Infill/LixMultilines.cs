using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.SegmentVoronoi;
using C1 = SlicerNet.Core.Geo.Region.Clipper.Clipper1;
using C1Ops = SlicerNet.Core.Geo.Region.Clipper.Clipper1Ops;

namespace SlicerNet.Core.Infill;

/// <summary>
/// 原版 <c>FillRectilinear::fill_surface_by_multilines</c> 单线一支的出线，逐句照原版的整数与浮点运算
/// 〔照 Lix FillRectilinear.cpp、FillBase.cpp _infill_direction、ClipperUtils.cpp、MultiPoint.cpp rotate〕：
/// 原点为实例锚点 P_I，偏置与旋转在相对坐标中做；线宽 w = (coord_t)scale_(s)，线距 S = (coord_t)(scale_(s)·n ÷ ρ)，ρ 为 float 密度按族数均分；
/// 弦取自 A ⊕ (coord_t)float(scale_(0.5·n·s))（Clipper1 斜接 3），族角 α = float(基准角) + float(π/2) + float(族角)，面逐点转 −α（四舍五入远离零）；
/// 竖线 x_min / x_max 内收 w + SCALED_EPSILON，包围盒并上 align_to_grid(左下角, S, 0)，交点为有理数 pos_p / pos_q，按原版规则定类型、去重，每对 OUTER_LOW → OUTER_HIGH 出一条弦；
/// 各族的弦依次拼接，一次 Clipper1 开放路径求交（NonZero）裁剪到 C = offset_ex(A, −float(scale_(0.5·s)))（为空时用 A）；PolyTree 递归次序即输出次序。
/// 原版交点不成对时抛 InfillFailedException、该面不出线；本函数此时返回 null，由调用方退回本引擎的精确出线（已登记的已知差异）。
/// </summary>
internal static class LixMultilines
{
    private const double ScalingFactor = 0.000001;
    private const double Epsilon = 1e-4;

    internal struct Hit
    {
        public int Contour;
        public int Segment;
        public long P;
        public long Q;
        public bool Low;

        public readonly long Pos()
        {
            long p = P;
            p = p < 0 ? p - (Q >> 1) : p + (Q >> 1);
            return p / Q;
        }

        public static int Compare(Hit a, Hit b) => ((Int128)a.P * b.Q).CompareTo((Int128)b.P * a.Q);
    }

    internal static (List<Point2[]> Lines, List<Point2[]> Boundary)? Lines(
        Polygon comp, double spacingMm, double densityPercent, double baseDeg, double[] familyDeg, Point2 origin, CancellationToken ct)
    {
        var src = new List<C1.IntPoint>[1 + comp.HoleCount];
        src[0] = Relative(comp.Outer, origin);
        for (int h = 0; h < comp.HoleCount; h++)
        {
            src[1 + h] = Relative(comp.Hole(h), origin);
        }

        var holes = new List<List<C1.IntPoint>>(comp.HoleCount);
        for (int h = 1; h < src.Length; h++)
        {
            holes.Add(src[h]);
        }

        float density = (float)(0.01 * densityPercent);
        density = (float)(density / (double)familyDeg.Length);
        double scaledSpacing = spacingMm / ScalingFactor;
        long lineWidth = (long)scaledSpacing;
        long lineSpacing = (long)(scaledSpacing * 1 / density);
        if (lineSpacing <= 0)
        {
            return null;
        }

        long aoffset1 = (long)(float)((0.0 + (0.5 * 1 * spacingMm)) / ScalingFactor);
        var outer = new List<List<C1.IntPoint>>();
        C1Ops.OffsetOneEx(src[0], holes, (float)aoffset1, C1.JoinType.jtMiter, C1Ops.DefaultMiterLimit, outer);
        for (int i = outer.Count - 1; i >= 0; i--)
        {
            RemoveDuplicatePoints(outer[i]);
        }

        float alpha = LixFillFrame.Angle(baseDeg, alternate: false, 0);
        long xMargin = lineWidth + (long)(Epsilon / ScalingFactor);
        var fillLines = new List<List<C1.IntPoint>>();
        foreach (double fam in familyDeg)
        {
            ct.ThrowIfCancellationRequested();
            float angle = alpha + (float)(fam * Math.PI / 180.0);
            if (!MakeFillLines(src, outer, angle, xMargin, lineSpacing, fillLines))
            {
                return null;
            }
        }

        // C = offset_ex(A, −float(scale_(0.5·s)))：单个带孔多边形偏置后 EvenOdd 求并取孔洞树。
        var raw = new List<List<C1.IntPoint>>();
        C1Ops.OffsetOneEx(src[0], holes, -(float)(0.5 * spacingMm / ScalingFactor), C1.JoinType.jtMiter, C1Ops.DefaultMiterLimit, raw);
        var clip = new List<List<C1.IntPoint>>();
        if (raw.Count > 0)
        {
            C1.PolyTree tree = C1Ops.UnionTree(raw, C1.PolyFillType.pftEvenOdd);
            foreach (C1.PolyNode top in tree.Childs)
            {
                ExPolygonRings(top, clip);
            }
        }

        if (clip.Count == 0)
        {
            clip.AddRange(src); // 内缩为空时用原面
        }

        var lines = new List<Point2[]>();
        if (fillLines.Count > 0)
        {
            var clipper = new C1.Clipper();
            clipper.AddPaths(fillLines, C1.PolyType.ptSubject, false);
            clipper.AddPaths(clip, C1.PolyType.ptClip, true);
            var pt = new C1.PolyTree();
            clipper.Execute(C1.ClipType.ctIntersection, pt, C1.PolyFillType.pftNonZero, C1.PolyFillType.pftNonZero);
            AddPolylines(pt, origin, lines);
        }

        var boundary = new List<Point2[]>(clip.Count);
        foreach (List<C1.IntPoint> r in clip)
        {
            boundary.Add(Absolute(r, origin));
        }

        return (lines, boundary);
    }

    private static bool MakeFillLines(List<C1.IntPoint>[] src, List<List<C1.IntPoint>> outer, float angle, long xMargin, long lineSpacing, List<List<C1.IntPoint>> output)
    {
        double rot = -(double)angle;
        long minX = long.MaxValue, maxX = long.MinValue;
        foreach (C1.IntPoint q in Rotate(src[0], rot))
        {
            minX = Math.Min(minX, q.X);
            maxX = Math.Max(maxX, q.X);
        }

        var contours = new List<C1.IntPoint[]>(outer.Count);
        foreach (List<C1.IntPoint> o in outer)
        {
            contours.Add(Rotate(o, rot));
        }

        long xMin = minX + xMargin;
        long xMax = maxX - xMargin;
        minX = Math.Min(minX, LixFillFrame.AlignToGrid(minX, lineSpacing, 0)); // refpt 为原点，转后仍为原点；pattern_shift = 0
        long n = (maxX - minX + lineSpacing - 1) / lineSpacing;
        if (n <= 0)
        {
            return true;
        }

        List<Hit>[]? segs = Slice(contours, (int)n, minX, lineSpacing);
        if (segs is null)
        {
            return false;
        }

        double cosA = Math.Cos(angle), sinA = Math.Sin(angle);
        for (int i = 0; i < segs.Length; i++)
        {
            long pos = minX + (i * lineSpacing);
            if (pos < xMin)
            {
                continue;
            }

            if (pos > xMax)
            {
                break;
            }

            List<Hit> hits = segs[i];
            for (int k = 0; k < hits.Count;)
            {
                Hit low = hits[k++];
                if (!low.Low || k >= hits.Count)
                {
                    continue;
                }

                Hit high = hits[k];
                if (!high.Low)
                {
                    output.Add([RotatePoint(pos, low.Pos(), angle, cosA, sinA), RotatePoint(pos, high.Pos(), angle, cosA, sinA)]);
                    k++;
                }
            }
        }

        return true;
    }

    /// <summary>原版 slice_region_by_vertical_lines（只有外圈，aoffset2 = 0）：交点、排序、定类型与去重、成对校验。支撑基体写法共用。</summary>
    internal static List<Hit>[]? Slice(List<C1.IntPoint[]> contours, int nLines, long x0, long lineSpacing)
    {
        var segs = new List<Hit>[nLines];
        for (int i = 0; i < nLines; i++)
        {
            segs[i] = [];
        }

        for (int c = 0; c < contours.Count; c++)
        {
            C1.IntPoint[] contour = contours[c];
            int m = contour.Length;
            if (m < 2)
            {
                continue;
            }

            for (int s = 0; s < m; s++)
            {
                int sp = (s == 0 ? m : s) - 1;
                C1.IntPoint p1 = contour[sp], p2 = contour[s];
                long l = p1.X, r = p2.X;
                if (l > r)
                {
                    (l, r) = (r, l);
                }

                long il = (l - x0) / lineSpacing;
                while ((il * lineSpacing) + x0 < l)
                {
                    il++;
                }

                il = Math.Max(0, il);
                long ir = (r - x0 + lineSpacing) / lineSpacing;
                while ((ir * lineSpacing) + x0 > r)
                {
                    ir--;
                }

                ir = Math.Min(nLines - 1, ir);
                for (long i = il; i <= ir; i++)
                {
                    long x = x0 + (i * lineSpacing);
                    var hit = new Hit { Contour = c, Segment = s };
                    if (p1.X == x)
                    {
                        if (p2.X == x)
                        {
                            continue; // 竖直边不计
                        }

                        C1.IntPoint p0 = contour[(sp == 0 ? m : sp) - 1];
                        if ((p0.X - p1.X) * (p2.X - p1.X) > 0)
                        {
                            continue; // 顶点从一侧碰线
                        }

                        hit.P = p1.Y;
                        hit.Q = 1;
                    }
                    else if (p2.X == x)
                    {
                        C1.IntPoint p3 = contour[(s + 1) % m];
                        if ((p3.X - p2.X) * (p1.X - p2.X) > 0)
                        {
                            continue;
                        }

                        hit.P = p2.Y;
                        hit.Q = 1;
                    }
                    else
                    {
                        if (p2.X > p1.X)
                        {
                            hit.P = x - p1.X;
                            hit.Q = p2.X - p1.X;
                        }
                        else
                        {
                            hit.P = p1.X - x;
                            hit.Q = p1.X - p2.X;
                        }

                        hit.P *= p2.Y - p1.Y;
                        hit.P += p1.Y * hit.Q;
                    }

                    segs[i].Add(hit);
                }
            }
        }

        foreach (List<Hit> sil in segs)
        {
            Collections.StableSort.Sort(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(sil), Comparer<Hit>.Create(Hit.Compare));
            int j = 0;
            for (int i = 0; i < sil.Count; i++)
            {
                Hit hit = sil[i];
                C1.IntPoint[] contour = contours[hit.Contour];
                int prev = hit.Segment == 0 ? contour.Length - 1 : hit.Segment - 1;
                bool low = contour[hit.Segment].X - contour[prev].X > 0;
                hit.Low = low;
                sil[i] = hit;
                bool takeNext = true;
                if (j > 0)
                {
                    Hit h2 = sil[j - 1];
                    if (hit.Contour == h2.Contour && hit.Q == 1 && h2.Q == 1)
                    {
                        if (hit.P == h2.P)
                        {
                            takeNext = false; // 两条同向边恰在线上相接：去掉后一个
                        }
                        else if (hit.Low == h2.Low)
                        {
                            if (!low)
                            {
                                sil[j - 1] = hit; // Z 形中段与线重合：留使竖段最长的一个
                            }

                            takeNext = false;
                        }
                    }
                }

                if (takeNext)
                {
                    if (j < i)
                    {
                        sil[j] = hit;
                    }

                    j++;
                }
            }

            if (j < sil.Count)
            {
                sil.RemoveRange(j, sil.Count - j);
            }

            if ((sil.Count & 1) != 0)
            {
                return null;
            }

            for (int i = 0; i < sil.Count; i += 2)
            {
                if (!sil[i].Low || sil[i + 1].Low)
                {
                    return null;
                }
            }
        }

        return segs;
    }

    private static C1.IntPoint RotatePoint(long x, long y, float angle, double cosA, double sinA)
    {
        if (angle == 0f)
        {
            return new C1.IntPoint(x, y);
        }

        double cx = x, cy = y;
        return new C1.IntPoint(MedialAxisGeometry.RoundHalfAway((cosA * cx) - (sinA * cy)), MedialAxisGeometry.RoundHalfAway((cosA * cy) + (sinA * cx)));
    }

    private static C1.IntPoint[] Rotate(List<C1.IntPoint> pts, double angle)
    {
        double s = Math.Sin(angle), c = Math.Cos(angle);
        var r = new C1.IntPoint[pts.Count];
        for (int i = 0; i < r.Length; i++)
        {
            double x = pts[i].X, y = pts[i].Y;
            r[i] = new C1.IntPoint(MedialAxisGeometry.RoundHalfAway((c * x) - (s * y)), MedialAxisGeometry.RoundHalfAway((c * y) + (s * x)));
        }

        return r;
    }

    private static void RemoveDuplicatePoints(List<C1.IntPoint> pts)
    {
        int j = 0;
        for (int i = 0; i < pts.Count; i++)
        {
            if (j == 0 || pts[i].X != pts[j - 1].X || pts[i].Y != pts[j - 1].Y)
            {
                pts[j++] = pts[i];
            }
        }

        while (j > 1 && pts[j - 1].X == pts[0].X && pts[j - 1].Y == pts[0].Y)
        {
            j--;
        }

        pts.RemoveRange(j, pts.Count - j);
    }

    /// <summary>原版 PolyTreeToExPolygons 的次序展开成 to_polygons 的环表：外轮廓、各孔，孔内的外轮廓随孔递归。</summary>
    private static void ExPolygonRings(C1.PolyNode node, List<List<C1.IntPoint>> rings)
    {
        rings.Add(node.Contour);
        foreach (C1.PolyNode hole in node.Childs)
        {
            rings.Add(hole.Contour);
        }

        foreach (C1.PolyNode hole in node.Childs)
        {
            foreach (C1.PolyNode inner in hole.Childs)
            {
                ExPolygonRings(inner, rings);
            }
        }
    }

    private static void AddPolylines(C1.PolyNode node, Point2 origin, List<Point2[]> output)
    {
        if (node.Contour.Count >= 2)
        {
            Point2[] pl = Absolute(node.Contour, origin);
            if (pl.Length > 2 || pl[0] != pl[1])
            {
                output.Add(pl);
            }
        }

        foreach (C1.PolyNode child in node.Childs)
        {
            AddPolylines(child, origin, output);
        }
    }

    private static List<C1.IntPoint> Relative(ReadOnlySpan<Point2> ring, Point2 origin)
    {
        var r = new List<C1.IntPoint>(ring.Length);
        foreach (Point2 q in ring)
        {
            r.Add(new C1.IntPoint(q.X - origin.X, q.Y - origin.Y));
        }

        return r;
    }

    private static Point2[] Absolute(List<C1.IntPoint> ring, Point2 origin)
    {
        var r = new Point2[ring.Count];
        for (int i = 0; i < r.Length; i++)
        {
            r[i] = new Point2(ring[i].X + origin.X, ring[i].Y + origin.Y);
        }

        return r;
    }
}
