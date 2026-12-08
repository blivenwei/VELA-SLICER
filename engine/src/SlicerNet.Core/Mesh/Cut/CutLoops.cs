using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using SlicerNet.Core.Collections;

namespace SlicerNet.Core.Mesh.Cut;

/// <summary>
/// 切割面交线连环、分外轮廓与孔，逐函数翻译自 Lix〔Lix TriangleMeshSlicer.cpp：<c>OpenPolyline</c>、<c>chain_lines_by_triangle_connectivity</c>、
/// <c>chain_open_polylines_exact</c> / <c>_close_gaps</c>、<c>make_loops</c>、<c>make_expolygons_simple</c>；Point.hpp、Polygon.cpp、MultiPoint.hpp〕。
/// </summary>
/// <remarks>
/// cut_mesh 走 <c>make_loops(lines, {})</c>：共面边表为空，原版两处共面跳点判断恒不成立，这里不翻译。
/// 原版 std::sort 不稳定，这里统一用 <see cref="StableSort"/>；仅在键相等（非流形、重复边）时次序可能与原版不同。
/// 原版 unordered_multimap 同键元素的遍历次序由实现决定，这里按插入次序；仅在距离完全相等时可能选中不同端点。
/// </remarks>
internal static class CutLoops
{
    /// <summary>SCALING_FACTOR（SCALING_FACTOR_INTERNAL；非大床）〔Lix libslic3r.h〕。</summary>
    internal const double ScalingFactor = 0.000001;

    private sealed class OpenPolyline
    {
        public OpenPolyline(CutReference start, CutReference end, List<CutPoint> points)
        {
            Start = start;
            End = end;
            Points = points;
            Length = PolylineLength(points);
        }

        public CutReference Start;
        public CutReference End;
        public List<CutPoint> Points;
        public double Length;
        public bool Consumed;
    }

    /// <summary>chain_open_polylines_exact 的 OpenPolylineEnd。</summary>
    private readonly record struct ExactEnd(OpenPolyline Polyline, bool Start)
    {
        public int Id()
        {
            CutReference r = Start ? Polyline.Start : Polyline.End;
            return r.PointId >= 0 ? r.PointId : -r.EdgeId;
        }
    }

    /// <summary>chain_open_polylines_close_gaps 的 OpenPolylineEnd。</summary>
    private readonly record struct GapEnd(OpenPolyline Polyline, bool Start)
    {
        public CutPoint Point() => Start ? Polyline.Points[0] : Polyline.Points[^1];

        /// <summary>OpenPolylineEndAccessor：已消耗返回 false（原版返回 nullptr）。</summary>
        public bool TryPoint(out CutPoint pt)
        {
            if (Polyline.Consumed)
            {
                pt = default;
                return false;
            }

            pt = Point();
            return true;
        }
    }

    /// <summary>make_expolygons_simple（两段 #if 0 不翻译）。</summary>
    public static List<CutExPolygon> MakeExPolygonsSimple(CutLine[] lines)
    {
        var slices = new List<CutExPolygon>();
        var holes = new List<List<CutPoint>>();
        foreach (List<CutPoint> loop in MakeLoops(lines))
        {
            if (PolygonArea(loop) >= 0.0)
            {
                slices.Add(new CutExPolygon(loop));
            }
            else
            {
                holes.Add(loop);
            }
        }

        if (slices.Count != 0)
        {
            foreach (List<CutPoint> hole in holes)
            {
                int sliceIdx = -1;
                double currentContourArea = double.MaxValue;
                for (int s = 0; s < slices.Count; s++)
                {
                    // contains(..., border_result = true)〔Polygon.hpp〕
                    int inside = PointInPolygon(hole[0], slices[s].Contour);
                    if (inside == -1 || (inside % 2) == 1)
                    {
                        double a = PolygonArea(slices[s].Contour);
                        if (a < currentContourArea)
                        {
                            sliceIdx = s;
                            currentContourArea = a;
                        }
                    }
                }

                if (sliceIdx == -1)
                {
                    continue;
                }

                slices[sliceIdx].Holes.Add(hole);
            }
        }

        return slices;
    }

    /// <summary>make_loops。lines 的标志被修改。</summary>
    private static List<List<CutPoint>> MakeLoops(CutLine[] lines)
    {
        var loops = new List<List<CutPoint>>();
        var openPolylines = new List<OpenPolyline>();
        ChainLinesByTriangleConnectivity(lines, loops, openPolylines);
        ChainOpenPolylinesExact(openPolylines, loops, false);
        ChainOpenPolylinesExact(openPolylines, loops, true);
        const double maxGap = 2.0; // mm
        ChainOpenPolylinesCloseGaps(openPolylines, loops, maxGap, false);
        ChainOpenPolylinesCloseGaps(openPolylines, loops, maxGap, true);
        return loops;
    }

    private static void ChainLinesByTriangleConnectivity(CutLine[] lines, List<List<CutPoint>> loops, List<OpenPolyline> openPolylines)
    {
        var byEdgeAId = new List<int>(lines.Length);
        var byAId = new List<int>(lines.Length);
        for (int i = 0; i < lines.Length; i++)
        {
            if (!lines[i].IsSkipped)
            {
                if (lines[i].EdgeAId != -1)
                {
                    byEdgeAId.Add(i);
                }

                if (lines[i].AId != -1)
                {
                    byAId.Add(i);
                }
            }
        }

        StableSort.Sort(CollectionsMarshal.AsSpan(byEdgeAId), Comparer<int>.Create((l, r) => lines[l].EdgeAId.CompareTo(lines[r].EdgeAId)));
        StableSort.Sort(CollectionsMarshal.AsSpan(byAId), Comparer<int>.Create((l, r) => lines[l].AId.CompareTo(lines[r].AId)));

        int seed = 0;
        for (; ; )
        {
            int first = -1;
            for (; seed < lines.Length; seed++)
            {
                // is_seed_candidate()：NO_SEED 切割路径不置位，只看 SKIP。
                if (!lines[seed].IsSkipped)
                {
                    first = seed++;
                    break;
                }
            }

            if (first == -1)
            {
                break;
            }

            lines[first].Flags |= CutLine.Skip;
            var loopPts = new List<CutPoint> { lines[first].A };
            int last = first;
            for (; ; )
            {
                int next = -1;
                if (lines[last].EdgeBId != -1)
                {
                    next = FirstUnskipped(lines, byEdgeAId, lines[last].EdgeBId, byEdge: true);
                }

                if (next == -1 && lines[last].BId != -1)
                {
                    next = FirstUnskipped(lines, byAId, lines[last].BId, byEdge: false);
                }

                if (next == -1)
                {
                    if ((lines[first].EdgeAId != -1 && lines[first].EdgeAId == lines[last].EdgeBId) ||
                        (lines[first].AId != -1 && lines[first].AId == lines[last].BId))
                    {
                        // 闭合；共面跳点（1214–1220）在空共面表下不发生。
                        loops.Add(loopPts);
                    }
                    else
                    {
                        loopPts.Add(lines[last].B);
                        openPolylines.Add(new OpenPolyline(
                            new CutReference(lines[first].AId, lines[first].EdgeAId),
                            new CutReference(lines[last].BId, lines[last].EdgeBId),
                            loopPts));
                    }

                    break;
                }

                // 共面边判断（1244–1246）在空共面表下恒为真：总是加点。
                loopPts.Add(lines[next].A);
                last = next;
                lines[next].Flags |= CutLine.Skip;
            }
        }
    }

    /// <summary>std::lower_bound / upper_bound 区间内第一条未跳过的线。</summary>
    private static int FirstUnskipped(CutLine[] lines, List<int> sorted, int key, bool byEdge)
    {
        int lo = 0;
        int hi = sorted.Count;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            int v = byEdge ? lines[sorted[mid]].EdgeAId : lines[sorted[mid]].AId;
            if (v < key)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        for (int k = lo; k < sorted.Count; k++)
        {
            int v = byEdge ? lines[sorted[k]].EdgeAId : lines[sorted[k]].AId;
            if (v != key)
            {
                break;
            }

            if (!lines[sorted[k]].IsSkipped)
            {
                return sorted[k];
            }
        }

        return -1;
    }

    /// <summary>open_polylines_sorted：按长度降序。</summary>
    private static List<OpenPolyline> OpenPolylinesSorted(List<OpenPolyline> openPolylines, bool updateLengths)
    {
        var outList = new List<OpenPolyline>(openPolylines.Count);
        foreach (OpenPolyline opl in openPolylines)
        {
            if (!opl.Consumed)
            {
                if (updateLengths)
                {
                    opl.Length = PolylineLength(opl.Points);
                }

                outList.Add(opl);
            }
        }

        StableSort.Sort(CollectionsMarshal.AsSpan(outList), Comparer<OpenPolyline>.Create((l, r) => r.Length.CompareTo(l.Length)));
        return outList;
    }

    private static void ChainOpenPolylinesExact(List<OpenPolyline> openPolylines, List<List<CutPoint>> loops, bool tryConnectReversed)
    {
        var byId = new List<ExactEnd>(2 * openPolylines.Count);
        foreach (OpenPolyline opl in openPolylines)
        {
            if (opl.Start.PointId != -1 || opl.Start.EdgeId != -1)
            {
                byId.Add(new ExactEnd(opl, true));
            }

            if (tryConnectReversed && (opl.End.PointId != -1 || opl.End.EdgeId != -1))
            {
                byId.Add(new ExactEnd(opl, false));
            }
        }

        StableSort.Sort(CollectionsMarshal.AsSpan(byId), Comparer<ExactEnd>.Create((l, r) => l.Id().CompareTo(r.Id())));

        int LowerBound(int id)
        {
            int lo = 0;
            int hi = byId.Count;
            while (lo < hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                if (byId[mid].Id() < id)
                {
                    lo = mid + 1;
                }
                else
                {
                    hi = mid;
                }
            }

            return lo;
        }

        int FindPolylineEnd(ExactEnd end)
        {
            int id = end.Id();
            for (int it = LowerBound(id); it < byId.Count && byId[it].Id() == id; it++)
            {
                if (byId[it] == end)
                {
                    return it;
                }
            }

            return byId.Count;
        }

        List<OpenPolyline> sortedByLength = OpenPolylinesSorted(openPolylines, false);
        foreach (OpenPolyline opl in sortedByLength)
        {
            if (opl.Consumed)
            {
                continue;
            }

            opl.Consumed = true;
            var end = new ExactEnd(opl, false);
            for (; ; )
            {
                int endId = end.Id();
                int itNextStart = LowerBound(endId);
                bool found = false;
                for (; itNextStart < byId.Count && byId[itNextStart].Id() == endId; itNextStart++)
                {
                    if (!byId[itNextStart].Polyline.Consumed)
                    {
                        found = true;
                        break;
                    }
                }

                if (!found)
                {
                    opl.Consumed = false;
                    break;
                }

                ExactEnd nextStart = byId[itNextStart];
                OpenPolyline nextPl = nextStart.Polyline;
                if (nextStart.Start)
                {
                    for (int k = 1; k < nextPl.Points.Count; k++)
                    {
                        opl.Points.Add(nextPl.Points[k]);
                    }
                }
                else
                {
                    for (int k = nextPl.Points.Count - 2; k >= 0; k--)
                    {
                        opl.Points.Add(nextPl.Points[k]);
                    }
                }

                opl.Length += nextPl.Length;
                nextPl.Points.Clear();
                nextPl.Length = 0.0;
                nextPl.Consumed = true;
                if (tryConnectReversed)
                {
                    int itEnd = FindPolylineEnd(end);
                    int itNextEnd = FindPolylineEnd(new ExactEnd(nextPl, !nextStart.Start));
                    // std::swap(opl->end, next 的另一端)：只换端点引用，不换 polyline 指针与 start 标志。
                    ExactEnd ne = byId[itNextEnd];
                    CutReference tmp = opl.End;
                    if (ne.Start)
                    {
                        opl.End = ne.Polyline.Start;
                        ne.Polyline.Start = tmp;
                    }
                    else
                    {
                        opl.End = ne.Polyline.End;
                        ne.Polyline.End = tmp;
                    }

                    (byId[itEnd], byId[itNextEnd]) = (byId[itNextEnd], byId[itEnd]);
                }

                if ((opl.Start.EdgeId != -1 && opl.Start.EdgeId == opl.End.EdgeId) ||
                    (opl.Start.PointId != -1 && opl.Start.PointId == opl.End.PointId))
                {
                    opl.Points.RemoveAt(opl.Points.Count - 1);
                    if (opl.Points.Count >= 3)
                    {
                        if (tryConnectReversed && Area2(opl.Points) < 0)
                        {
                            opl.Points.Reverse();
                        }

                        loops.Add(opl.Points);
                    }

                    opl.Points = [];
                    break;
                }
            }
        }
    }

    private static void ChainOpenPolylinesCloseGaps(List<OpenPolyline> openPolylines, List<List<CutPoint>> loops, double maxGap, bool tryConnectReversed)
    {
        long maxGapScaled = (long)(maxGap / ScalingFactor);
        List<OpenPolyline> sortedByLength = OpenPolylinesSorted(openPolylines, true);
        var lookup = new ClosestEndLookup(maxGapScaled);
        foreach (OpenPolyline opl in sortedByLength)
        {
            lookup.Insert(new GapEnd(opl, true));
            if (tryConnectReversed)
            {
                lookup.Insert(new GapEnd(opl, false));
            }
        }

        foreach (OpenPolyline opl in sortedByLength)
        {
            if (opl.Consumed)
            {
                continue;
            }

            var end = new GapEnd(opl, false);
            if (tryConnectReversed)
            {
                lookup.Erase(end);
            }

            opl.Consumed = true;
            int segmentsJoined = 1;
            for (; ; )
            {
                (GapEnd? nextStart, double nextDist) = lookup.Find(end.Point());
                CutPoint back = opl.Points[^1];
                CutPoint front = opl.Points[0];
                double dx = back.X - front.X;
                double dy = back.Y - front.Y;
                double closing2 = (dx * dx) + (dy * dy);
                bool loopClosed = closing2 < (double)maxGapScaled * (double)maxGapScaled;
                if (nextStart != null && loopClosed && closing2 < nextDist)
                {
                    loopClosed = Math.Sqrt(closing2) < 0.3 * PolylineLength(opl.Points);
                }

                if (loopClosed)
                {
                    opl.Consumed = false;
                    lookup.Erase(new GapEnd(opl, true));
                    if (closing2 == 0.0)
                    {
                        opl.Points.RemoveAt(opl.Points.Count - 1);
                    }

                    if (opl.Points.Count >= 3)
                    {
                        if (tryConnectReversed && segmentsJoined > 1 && Area2(opl.Points) < 0)
                        {
                            opl.Points.Reverse();
                        }

                        loops.Add(opl.Points);
                    }

                    opl.Points = [];
                    opl.Consumed = true;
                    break;
                }

                if (nextStart == null)
                {
                    opl.Consumed = false;
                    if (tryConnectReversed)
                    {
                        lookup.Insert(new GapEnd(opl, false));
                    }

                    break;
                }

                GapEnd ns = nextStart.Value;
                OpenPolyline opl2 = ns.Polyline;
                if (ns.Start)
                {
                    int k = 0;
                    if (opl2.Points[k] == opl.Points[^1])
                    {
                        k++;
                    }

                    for (; k < opl2.Points.Count; k++)
                    {
                        opl.Points.Add(opl2.Points[k]);
                    }
                }
                else
                {
                    int k = opl2.Points.Count - 1;
                    if (opl2.Points[k] == opl.Points[^1])
                    {
                        k--;
                    }

                    for (; k >= 0; k--)
                    {
                        opl.Points.Add(opl2.Points[k]);
                    }
                }

                segmentsJoined++;
                lookup.Erase(new GapEnd(opl2, true));
                if (tryConnectReversed)
                {
                    lookup.Erase(new GapEnd(opl2, false));
                }

                opl2.Points = [];
                opl2.Consumed = true;
            }
        }
    }

    private sealed class ClosestEndLookup
    {
        private readonly long _searchRadius;
        private readonly int _gridLog2;
        private readonly long _gridResolution;
        private readonly Dictionary<(long, long), List<GapEnd>> _map = [];

        public ClosestEndLookup(long searchRadius)
        {
            _searchRadius = searchRadius;
            long gridres = (2 * _searchRadius) + 4;
            long res = gridres;
            int log2 = 0;
            if (res > 32767)
            {
                res >>= 16;
                log2 += 16;
            }

            if (res > 127)
            {
                res >>= 8;
                log2 += 8;
            }

            if (res > 7)
            {
                res >>= 4;
                log2 += 4;
            }

            if (res > 1)
            {
                res >>= 2;
                log2 += 2;
            }

            if (res > 0)
            {
                ++log2;
            }

            _gridLog2 = log2;
            _gridResolution = 1L << log2;
        }

        public void Insert(GapEnd value)
        {
            if (value.TryPoint(out CutPoint pt))
            {
                var key = (pt.X >> _gridLog2, pt.Y >> _gridLog2);
                if (!_map.TryGetValue(key, out List<GapEnd>? bucket))
                {
                    bucket = [];
                    _map.Add(key, bucket);
                }

                bucket.Add(value);
            }
        }

        public bool Erase(GapEnd value)
        {
            if (value.TryPoint(out CutPoint pt) && _map.TryGetValue((pt.X >> _gridLog2, pt.Y >> _gridLog2), out List<GapEnd>? bucket))
            {
                int i = bucket.IndexOf(value);
                if (i >= 0)
                {
                    bucket.RemoveAt(i);
                    return true;
                }
            }

            return false;
        }

        public (GapEnd? Value, double Dist2) Find(CutPoint pt)
        {
            GapEnd? valueMin = null;
            double distMin = double.MaxValue;
            long cx = (pt.X + (_gridResolution >> 1)) >> _gridLog2;
            long cy = (pt.Y + (_gridResolution >> 1)) >> _gridLog2;
            for (long ny = -1; ny < 1; ++ny)
            {
                for (long nx = -1; nx < 1; ++nx)
                {
                    if (!_map.TryGetValue((cx + nx, cy + ny), out List<GapEnd>? bucket))
                    {
                        continue;
                    }

                    foreach (GapEnd value in bucket)
                    {
                        if (value.TryPoint(out CutPoint pt2))
                        {
                            double dx = pt.X - pt2.X;
                            double dy = pt.Y - pt2.Y;
                            double d2 = (dx * dx) + (dy * dy);
                            if (d2 < distMin)
                            {
                                distMin = d2;
                                valueMin = value;
                            }
                        }
                    }
                }
            }

            return valueMin != null && distMin < (double)_searchRadius * (double)_searchRadius
                ? (valueMin, distMin)
                : (null, double.MaxValue);
        }
    }

    private static double PolylineLength(List<CutPoint> pts)
    {
        double total = 0;
        for (int i = 1; i < pts.Count; i++)
        {
            double dx = pts[i].X - pts[i - 1].X;
            double dy = pts[i].Y - pts[i - 1].Y;
            total += Math.Sqrt((dx * dx) + (dy * dy));
        }

        return total;
    }

    internal static double PolygonArea(List<CutPoint> points)
    {
        double a = 0.0;
        if (points.Count >= 3)
        {
            double p1x = points[^1].X;
            double p1y = points[^1].Y;
            foreach (CutPoint p in points)
            {
                double p2x = p.X;
                double p2y = p.Y;
                a += (p1x * p2y) - (p1y * p2x);
                p1x = p2x;
                p1y = p2y;
            }
        }

        return 0.5 * a;
    }

    private static double Area2(List<CutPoint> polygon)
    {
        double area = 0.0;
        for (int i = 0, j = polygon.Count - 1; i < polygon.Count; j = i++)
        {
            area += (double)(polygon[i].X + polygon[j].X) * (double)(polygon[i].Y - polygon[j].Y);
        }

        return area;
    }

    /// <summary>ClipperLib::PointInPolygon：0 外、1 内、−1 在边上（Hormann &amp; Agathos）。</summary>
    private static int PointInPolygon(CutPoint pt, List<CutPoint> path)
    {
        int result = 0;
        int cnt = path.Count;
        if (cnt < 3)
        {
            return 0;
        }

        CutPoint ip = path[0];
        for (int i = 1; i <= cnt; ++i)
        {
            CutPoint ipNext = i == cnt ? path[0] : path[i];
            if (ipNext.Y == pt.Y)
            {
                if ((ipNext.X == pt.X) || (ip.Y == pt.Y && ((ipNext.X > pt.X) == (ip.X < pt.X))))
                {
                    return -1;
                }
            }

            if ((ip.Y < pt.Y) != (ipNext.Y < pt.Y))
            {
                if (ip.X >= pt.X)
                {
                    if (ipNext.X > pt.X)
                    {
                        result = 1 - result;
                    }
                    else
                    {
                        double d = ((double)(ip.X - pt.X) * (ipNext.Y - pt.Y)) - ((double)(ipNext.X - pt.X) * (ip.Y - pt.Y));
                        if (d == 0)
                        {
                            return -1;
                        }

                        if ((d > 0) == (ipNext.Y > ip.Y))
                        {
                            result = 1 - result;
                        }
                    }
                }
                else if (ipNext.X > pt.X)
                {
                    double d = ((double)(ip.X - pt.X) * (ipNext.Y - pt.Y)) - ((double)(ipNext.X - pt.X) * (ip.Y - pt.Y));
                    if (d == 0)
                    {
                        return -1;
                    }

                    if ((d > 0) == (ipNext.Y > ip.Y))
                    {
                        result = 1 - result;
                    }
                }
            }

            ip = ipNext;
        }

        return result;
    }
}
