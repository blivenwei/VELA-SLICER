using System;
using System.Collections.Generic;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Infill;

/// <summary>
/// 填充线沿边界的连接，照原版行为〔Lix 3bd21e04 `Fill/FillBase.cpp`：线端结构与弧长、沿边界取段、`mark_boundary_segments_touching_infill`、
/// `create_boundary_infill_graph`、`connect_infill`（按弧长从短到长：弧长 &lt; 锚长上限即沿边界连接，否则各伸锚段；剩余线端再与近邻连接或伸锚段）〕。
/// 与原版的差异只在确定性（弧长并列按线端序号定先后；原版排序不稳定）与数值类型（binary64）。坐标 nm。
/// </summary>
internal static partial class BoundaryConnect
{
    private const double Eps = 100;

    private sealed class Cp
    {
        public int Contour = -1;
        public int PointIdx = -1;
        public double Param;
        public Cp? Prev;
        public Cp? Next;
        public double NotTakenPrev = double.MaxValue;
        public double NotTakenNext = double.MaxValue;
        public bool Consumed;
        public bool PrevTrimmed;
        public bool NextTrimmed;
        public int Index;

        public void ConsumePrev()
        {
            NotTakenPrev = 0;
            PrevTrimmed = true;
            Consumed = true;
        }

        public void ConsumeNext()
        {
            NotTakenNext = 0;
            NextTrimmed = true;
            Consumed = true;
        }

        public void TrimPrev(double len)
        {
            if (len < NotTakenPrev)
            {
                NotTakenPrev = len;
                PrevTrimmed = true;
            }
        }

        public void TrimNext(double len)
        {
            if (len < NotTakenNext)
            {
                NotTakenNext = len;
                NextTrimmed = true;
            }
        }

        public bool CouldTakePrev => !Consumed && NotTakenPrev > Eps;

        public bool CouldTakeNext => !Consumed && NotTakenNext > Eps;

        public bool CouldConnectPrev => !Consumed && Prev != this && !Prev!.Consumed && !PrevTrimmed && !Prev.NextTrimmed;

        public bool CouldConnectNext => !Consumed && Next != this && !Next!.Consumed && !NextTrimmed && !Next.PrevTrimmed;
    }

    /// <summary>
    /// 把 <paramref name="infill"/>（已裁剪到边界 <paramref name="boundary"/> 内的开放折线，按生成次序）沿边界连接。
    /// <paramref name="spacing"/> 为线距 s，<paramref name="anchor"/> 为锚长 a，<paramref name="anchorMax"/> 为锚长上限（都为 nm）。
    /// <paramref name="multiline"/> 为 <c>fill_multiline</c>（n，只对稀疏传入；其余为 1）：n &gt; 1 时弧长 &lt; n·s 的相邻线端不沿边界连接
    /// 〔Lix `Fill/FillBase.cpp`〕。
    /// </summary>
    internal static List<Point2[]> Connect(IReadOnlyList<Point2[]> infill, IReadOnlyList<Point2[]> boundary, long spacing, long anchor, long anchorMax, int multiline = 1)
    {
        ArgumentNullException.ThrowIfNull(infill);
        ArgumentNullException.ThrowIfNull(boundary);
        var lines = new List<List<Point2>>(infill.Count);
        foreach (Point2[] l in infill)
        {
            lines.Add([.. l]);
        }

        if (lines.Count == 0)
        {
            return [];
        }

        (List<List<Point2>> contours, List<double[]> parameters, Cp[] cps, List<Cp>[] onContour) = BuildGraph(lines, boundary, spacing);
        var merged = new int[lines.Count];
        for (int i = 0; i < merged.Length; i++)
        {
            merged[i] = i;
        }

        int Merged(int idx)
        {
            for (int last = idx; ;)
            {
                int lower = merged[last];
                if (lower == last)
                {
                    merged[idx] = last;
                    return last;
                }

                last = lower;
            }
        }

        double halfWidth = 0.5 * spacing;

        // 弧：可连的相邻线端对，按弧长升序（并列按线端序号，D-G2）。
        var arcs = new List<(Cp Cp, double Length)>();
        foreach (Cp cp in cps)
        {
            if (cp.Contour >= 0 && cp.Next != cp && cp.CouldConnectNext)
            {
                arcs.Add((cp, Ccw(cp.Param, cp.Next!.Param, parameters[cp.Contour][^1])));
            }
        }

        StableSort.Sort(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(arcs), Comparer<(Cp Cp, double Length)>.Create((x, y) =>
        {
            int c = x.Length.CompareTo(y.Length);
            return c != 0 ? c : x.Cp.Index.CompareTo(y.Cp.Index);
        }));

        foreach ((Cp cp1, double length) in arcs)
        {
            Cp cp2 = cp1.Next!;
            if (cp1.Consumed || cp2.Consumed)
            {
                continue;
            }

            int i1 = Merged(cp1.Index / 2), i2 = Merged(cp2.Index / 2);
            List<Point2> contour = contours[cp1.Contour];
            double[] cparams = parameters[cp1.Contour];
            if (multiline > 1 && length < (double)spacing * multiline)
            {
                continue; // 多线填充：过短的边界连接跳过
            }

            if (i1 == i2)
            {
                continue;
            }

            List<Point2> p1 = lines[i1], p2 = lines[i2];
            if (length < anchorMax)
            {
                if (contour[cp1.PointIdx] == p1[0])
                {
                    p1.Reverse();
                }

                if (contour[cp2.PointIdx] == p2[^1])
                {
                    p2.Reverse();
                }

                Take(p1, p2, contour, cp1, cp2, clockwise: false);
                if (i2 < i1)
                {
                    lines[i2] = p1;
                    lines[i1] = [];
                    merged[i1] = merged[i2];
                }
                else
                {
                    lines[i2] = [];
                    merged[i2] = merged[i1];
                }
            }
            else if (anchor > Eps)
            {
                TakeLimited(p1, contour, cparams, cp1, cp2, clockwise: false, anchor, halfWidth);
                TakeLimited(p2, contour, cparams, cp2, cp1, clockwise: true, anchor, halfWidth);
            }
        }

        // 剩余线端：先试较短一侧、再试较长一侧的邻居；都不行时伸锚段。
        foreach (Cp cp in cps)
        {
            if (cp.Consumed || cp.Contour < 0)
            {
                continue;
            }

            List<Point2> contour = contours[cp.Contour];
            double[] cparams = parameters[cp.Contour];
            double lprev = cp.CouldConnectPrev ? Ccw(cp.Prev!.Param, cp.Param, cparams[^1]) : double.MaxValue;
            double lnext = cp.CouldConnectNext ? Ccw(cp.Param, cp.Next!.Param, cparams[^1]) : double.MaxValue;
            int idx = Merged(cp.Index / 2);
            List<Point2> pl = lines[idx];
            bool connected = false;
            foreach (double l in (double[])[Math.Min(lprev, lnext), Math.Max(lprev, lnext)])
            {
                if (l == double.MaxValue || l > anchorMax)
                {
                    break;
                }

                bool reversed = l == lprev;
                Cp cp2 = reversed ? cp.Prev! : cp.Next!;
                int idx2 = Merged(cp2.Index / 2);
                if (idx == idx2)
                {
                    continue;
                }

                if (contour[cp.PointIdx] == pl[0])
                {
                    pl.Reverse();
                }

                List<Point2> pl2 = lines[idx2];
                if (contour[cp2.PointIdx] == pl2[^1])
                {
                    pl2.Reverse();
                }

                Take(pl, pl2, contour, cp, cp2, reversed);
                if (idx < idx2)
                {
                    merged[idx2] = idx;
                    lines[idx2] = [];
                }
                else
                {
                    merged[idx] = idx2;
                    lines[idx2] = pl;
                    lines[idx] = [];
                }

                connected = true;
                break;
            }

            if (!connected && anchor > Eps)
            {
                double l = Math.Max(cp.NotTakenPrev, cp.NotTakenNext);
                if (l > Eps)
                {
                    if (cp.NotTakenPrev > cp.NotTakenNext)
                    {
                        TakeLimited(pl, contour, cparams, cp, cp.Prev!, clockwise: true, anchor, halfWidth);
                    }
                    else
                    {
                        TakeLimited(pl, contour, cparams, cp, cp.Next!, clockwise: false, anchor, halfWidth);
                    }
                }
            }
        }

        var result = new List<Point2[]>();
        foreach (List<Point2> l in lines)
        {
            if (l.Count >= 2)
            {
                result.Add([.. l]);
            }
        }

        return result;
    }

    private static double Ccw(double p1, double p2, double length)
    {
        double d = p2 - p1;
        return d < 0 ? d + length : d;
    }

    private static double Cw(double p1, double p2, double length) => Ccw(p2, p1, length);

    /// <summary>〔create_boundary_infill_graph〕线端落到边界环（距离 ≤ ε）上，插入环中作为顶点，按环次序连成前后邻居；之后标记被填充线覆盖的边界段。</summary>
    private static (List<List<Point2>> Contours, List<double[]> Params, Cp[] Cps, List<Cp>[] OnContour) BuildGraph(List<List<Point2>> lines, IReadOnlyList<Point2[]> boundary, double spacing)
    {
        var tree = new Walls.EdgeTree(boundary);
        var ringOfEdge = new List<(int Ring, int Vertex)>();
        for (int r = 0; r < boundary.Count; r++)
        {
            for (int i = 0; i < boundary[r].Length; i++)
            {
                ringOfEdge.Add((r, i));
            }
        }

        var cps = new Cp[lines.Count * 2];
        for (int i = 0; i < cps.Length; i++)
        {
            cps[i] = new Cp { Index = i };
        }

        var hits = new List<(int Ring, int Vertex, double T, int Cp)>();
        for (int li = 0; li < lines.Count; li++)
        {
            for (int end = 0; end < 2; end++)
            {
                Point2 pt = end == 0 ? lines[li][0] : lines[li][^1];
                (int edge, double t, double d) = tree.NearestEdge(pt.X, pt.Y);
                if (edge >= 0 && d <= Eps)
                {
                    (int ring, int vertex) = ringOfEdge[edge];
                    hits.Add((ring, vertex, t, (li * 2) + end));
                }
            }
        }

        StableSort.Sort(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(hits), Comparer<(int Ring, int Vertex, double T, int Cp)>.Create((a, b) =>
        {
            int c = a.Ring.CompareTo(b.Ring);
            if (c != 0)
            {
                return c;
            }

            c = a.Vertex.CompareTo(b.Vertex);
            return c != 0 ? c : a.T.CompareTo(b.T);
        }));

        var contours = new List<List<Point2>>(boundary.Count);
        var parameters = new List<double[]>(boundary.Count);
        var onContour = new List<Cp>[boundary.Count];
        int h = 0;
        for (int r = 0; r < boundary.Count; r++)
        {
            Point2[] src = boundary[r];
            var dst = new List<Point2>(src.Length + 4);
            var mine = new List<Cp>();
            Cp? first = null, prev = null;
            for (int i = 0; i < src.Length; i++)
            {
                if (dst.Count == 0 || dst[^1] != src[i])
                {
                    dst.Add(src[i]);
                }

                for (; h < hits.Count && hits[h].Ring == r && hits[h].Vertex == i; h++)
                {
                    int ci = hits[h].Cp;
                    List<Point2> line = lines[ci / 2];
                    Point2 pt = (ci & 1) != 0 ? line[^1] : line[0];
                    int tIdx = 0;
                    if (i + 1 < src.Length || pt != dst[0])
                    {
                        if (pt != dst[^1])
                        {
                            dst.Add(pt);
                        }

                        tIdx = dst.Count - 1;
                    }

                    Cp me = cps[ci];
                    me.Contour = r;
                    me.PointIdx = tIdx;
                    if (prev is not null)
                    {
                        prev.Next = me;
                        me.Prev = prev;
                    }
                    else
                    {
                        first = me;
                    }

                    mine.Add(me);
                    prev = me;
                }

                if (first is not null)
                {
                    prev!.Next = first;
                    first.Prev = prev;
                }
            }

            var cparams = new double[dst.Count + 1];
            for (int i = 1; i < dst.Count; i++)
            {
                cparams[i] = cparams[i - 1] + Dist(dst[i - 1], dst[i]);
            }

            cparams[^1] = cparams[^2] + Dist(dst[^1], dst[0]);
            foreach (Cp cp in mine)
            {
                cp.Param = cparams[cp.PointIdx];
            }

            double len = cparams[^1];
            foreach (Cp cp in mine)
            {
                if (cp.Next == cp)
                {
                    cp.NotTakenPrev = cp.NotTakenNext = len;
                }
                else
                {
                    cp.NotTakenPrev = Ccw(cp.Prev!.Param, cp.Param, len);
                    cp.NotTakenNext = Ccw(cp.Param, cp.Next!.Param, len);
                }
            }

            contours.Add(dst);
            parameters.Add(cparams);
            onContour[r] = mine;
        }

        MarkTouching(contours, parameters, onContour, lines, 1.7 * spacing, 0.8 * spacing);
        return (contours, parameters, cps, onContour);
    }

    /// <summary>〔mark_boundary_segments_touching_infill〕每条线两端各让出 clip 之后的部分，离边界段不到 radius 时，把那段边界标为已占用（修剪两侧线端的可取长度）。</summary>
    private static void MarkTouching(List<List<Point2>> contours, List<double[]> parameters, List<Cp>[] onContour, List<List<Point2>> lines, double clip, double radius)
    {
        var rings = new List<Point2[]>(contours.Count);
        var owner = new List<(int Contour, int Seg)>();
        for (int c = 0; c < contours.Count; c++)
        {
            Point2[] ring = [.. contours[c]];
            rings.Add(ring);
            for (int i = 0; i < ring.Length; i++)
            {
                owner.Add((c, i));
            }
        }

        var tree = new Walls.EdgeTree(rings);
        foreach (List<Point2> line in lines)
        {
            if (line.Count < 2)
            {
                continue;
            }

            (int s0, double sx, double sy, double st) = ClipStart(line, clip);
            (int e0, double ex, double ey, double et) = ClipEnd(line, clip);
            if (s0 < 0 || e0 < 0 || !(s0 < e0 || (s0 == e0 && st < et)))
            {
                continue;
            }

            for (int k = s0; k <= e0; k++)
            {
                double ax = k == s0 ? sx : line[k].X, ay = k == s0 ? sy : line[k].Y;
                double bx = k == e0 ? ex : line[k + 1].X, by = k == e0 ? ey : line[k + 1].Y;
                foreach (int e in tree.EdgesInBox(Math.Min(ax, bx) - radius, Math.Min(ay, by) - radius, Math.Max(ax, bx) + radius, Math.Max(ay, by) + radius))
                {
                    (int c, int seg) = owner[e];
                    List<Cp> inter = onContour[c];
                    if (inter.Count == 0)
                    {
                        continue;
                    }

                    List<Point2> contour = contours[c];
                    Point2 p1 = contour[seg], p2 = contour[(seg + 1) % contour.Count];
                    if (!ThickCollision(p1.X, p1.Y, p2.X, p2.Y, ax, ay, bx, by, radius, out double i0, out double i1))
                    {
                        continue;
                    }

                    double[] cparams = parameters[c];
                    double len = cparams[^1];
                    double ps1 = cparams[seg], ps2 = cparams[seg + 1];
                    double o1 = Math.Min(ps2, ps1 + i0), o2 = Math.Min(ps2, ps1 + i1);
                    Cp low, high;
                    if (inter.Count == 1)
                    {
                        low = high = inter[0];
                    }
                    else
                    {
                        int il = LowerBound(inter, o1), ih = LowerBound(inter, o2);
                        low = il == inter.Count ? inter[0] : inter[il];
                        high = ih == inter.Count ? inter[0] : inter[ih];
                        if (low.Param != o1)
                        {
                            low = low.Prev!;
                        }
                    }

                    if (low.Next != high)
                    {
                        for (Cp ip = low.Next!; ip != high; ip = ip.Next!)
                        {
                            ip.ConsumePrev();
                            ip.ConsumeNext();
                        }
                    }

                    low.TrimNext(Ccw(low.Param, o1, len));
                    high.TrimPrev(Ccw(o2, high.Param, len));
                }
            }
        }
    }

    private static int LowerBound(List<Cp> list, double value)
    {
        int lo = 0, hi = list.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (list[mid].Param < value)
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

    private static (int Seg, double X, double Y, double T) ClipStart(List<Point2> pl, double distance)
    {
        double px = pl[0].X, py = pl[0].Y;
        for (int i = 1; i < pl.Count; i++)
        {
            double vx = pl[i].X - px, vy = pl[i].Y - py;
            double l = Math.Sqrt((vx * vx) + (vy * vy));
            if (l > distance)
            {
                double t = distance / l;
                return (i - 1, px + (t * vx), py + (t * vy), t);
            }

            distance -= l;
            px = pl[i].X;
            py = pl[i].Y;
        }

        return (-1, 0, 0, 0);
    }

    private static (int Seg, double X, double Y, double T) ClipEnd(List<Point2> pl, double distance)
    {
        double px = pl[^1].X, py = pl[^1].Y;
        for (int i = pl.Count - 2; i >= 0; i--)
        {
            double vx = pl[i].X - px, vy = pl[i].Y - py;
            double l = Math.Sqrt((vx * vx) + (vy * vy));
            if (l > distance)
            {
                double t = distance / l;
                return (i, px + (t * vx), py + (t * vy), 1 - t);
            }

            distance -= l;
            px = pl[i].X;
            py = pl[i].Y;
        }

        return (-1, 0, 0, 0);
    }

    /// <summary>
    /// 〔line_rounded_thick_segment_collision〕边界段 la→lb 上离线段 sa→sb 不到 r 的部分（沿边界段的弧长区间 [i0, i1]）。该集合为凸，取端点圆与带状矩形三部分区间之并。
    /// </summary>
    private static bool ThickCollision(double lax, double lay, double lbx, double lby, double sax, double say, double sbx, double sby, double r, out double i0, out double i1)
    {
        i0 = 0;
        i1 = 0;
        double vx = lbx - lax, vy = lby - lay;
        double lv2 = (vx * vx) + (vy * vy);
        double sx = sbx - sax, sy = sby - say;
        double sl = Math.Sqrt((sx * sx) + (sy * sy));
        if (lv2 < Eps * Eps)
        {
            double mx = 0.5 * (lax + lbx), my = 0.5 * (lay + lby);
            bool hit = sl > Eps ? SegDist2(mx, my, sax, say, sbx, sby) < r * r : Sq((0.5 * (sax + sbx)) - mx, (0.5 * (say + sby)) - my) < r * r;
            if (hit)
            {
                i1 = Math.Sqrt(lv2);
            }

            return hit;
        }

        double tmin = double.MaxValue, tmax = -double.MaxValue;
        void Circle(double cx, double cy, double rr)
        {
            // 射线 la + t·v 与圆 (c, rr) 的交，t 限于 [0, 1]。
            double px = lax - cx, py = lay - cy;
            double b = 2 * ((px * vx) + (py * vy));
            double c = (px * px) + (py * py) - (rr * rr);
            double disc = (b * b) - (4 * lv2 * c);
            if (disc < 0)
            {
                return;
            }

            double sq = Math.Sqrt(disc);
            double t0 = Math.Max((-b - sq) / (2 * lv2), 0), t1 = Math.Min((-b + sq) / (2 * lv2), 1);
            if (t0 <= t1)
            {
                tmin = Math.Min(tmin, t0);
                tmax = Math.Max(tmax, t1);
            }
        }

        if (sl > Eps)
        {
            Circle(sax, say, r);
            Circle(sbx, sby, r);
            double dx = sx / sl, dy = sy / sl;
            double ox = lax - sax, oy = lay - say;
            double p0x = (ox * dx) + (oy * dy), p0y = (ox * -dy) + (oy * dx);
            double d0x = (vx * dx) + (vy * dy), d0y = (vx * -dy) + (vy * dx);
            if (LiangBarsky(p0x, p0y, d0x, d0y, 0, -r, sl, r, out double a, out double bb))
            {
                tmin = Math.Min(tmin, a);
                tmax = Math.Max(tmax, bb);
            }
        }
        else
        {
            Circle(0.5 * (sax + sbx), 0.5 * (say + sby), r);
        }

        if (tmin > tmax)
        {
            return false;
        }

        double lv = Math.Sqrt(lv2);
        i0 = tmin * lv;
        i1 = tmax * lv;
        return true;
    }

    private static bool LiangBarsky(double px, double py, double dx, double dy, double minX, double minY, double maxX, double maxY, out double t0, out double t1)
    {
        t0 = 0;
        t1 = 1;
        double[] p = [-dx, dx, -dy, dy];
        double[] q = [px - minX, maxX - px, py - minY, maxY - py];
        for (int i = 0; i < 4; i++)
        {
            if (p[i] == 0)
            {
                if (q[i] < 0)
                {
                    return false;
                }

                continue;
            }

            double t = q[i] / p[i];
            if (p[i] < 0)
            {
                t0 = Math.Max(t0, t);
            }
            else
            {
                t1 = Math.Min(t1, t);
            }

            if (t0 > t1)
            {
                return false;
            }
        }

        return true;
    }

    private static double SegDist2(double x, double y, double ax, double ay, double bx, double by)
    {
        double dx = bx - ax, dy = by - ay;
        double len2 = (dx * dx) + (dy * dy);
        double t = len2 == 0 ? 0 : Math.Clamp((((x - ax) * dx) + ((y - ay) * dy)) / len2, 0, 1);
        return Sq(ax + (t * dx) - x, ay + (t * dy) - y);
    }

    private static double Sq(double x, double y) => (x * x) + (y * y);

    private static double Dist(Point2 a, Point2 b) => Math.Sqrt(Sq(b.X - (double)a.X, b.Y - (double)a.Y));

    // ---- 沿边界取段〔FillBase.cpp〕 ----

    private static void TakeCwFull(List<Point2> pl, List<Point2> contour, int start, int end)
    {
        int i = start == 0 ? contour.Count - 1 : start - 1;
        while (i != end)
        {
            pl.Add(contour[i]);
            i = i == 0 ? contour.Count - 1 : i - 1;
        }

        pl.Add(contour[i]);
    }

    private static void TakeCcwFull(List<Point2> pl, List<Point2> contour, int start, int end)
    {
        int i = start + 1 == contour.Count ? 0 : start + 1;
        while (i != end)
        {
            pl.Add(contour[i]);
            i = i + 1 == contour.Count ? 0 : i + 1;
        }

        pl.Add(contour[i]);
    }

    private static void TakeCwLimited(List<Point2> pl, List<Point2> contour, double[] cparams, int start, int end, double lengthToTake, bool lixLerp = false)
    {
        double length = cparams[^1], p0 = cparams[start];
        int i = start == 0 ? contour.Count - 1 : start - 1;
        int iprev = start;
        double lprev = 0;
        while (true)
        {
            double l = Cw(p0, cparams[i], length);
            if (l >= lengthToTake)
            {
                pl.Add(lixLerp ? LixLerp(contour[iprev], contour[i], (lengthToTake - lprev) / (l - lprev)) : Lerp(contour[iprev], contour[i], (lengthToTake - lprev) / (l - lprev)));
                return;
            }

            pl.Add(contour[i]);
            if (i == end)
            {
                return;
            }

            iprev = i;
            lprev = l;
            i = i == 0 ? contour.Count - 1 : i - 1;
        }
    }

    private static void TakeCcwLimited(List<Point2> pl, List<Point2> contour, double[] cparams, int start, int end, double lengthToTake, bool lixLerp = false)
    {
        double length = cparams[^1], p0 = cparams[start];
        int i = start + 1 == contour.Count ? 0 : start + 1;
        int iprev = start;
        double lprev = 0;
        while (true)
        {
            double l = Ccw(p0, cparams[i], length);
            if (l >= lengthToTake)
            {
                pl.Add(lixLerp ? LixLerp(contour[iprev], contour[i], (lengthToTake - lprev) / (l - lprev)) : Lerp(contour[iprev], contour[i], (lengthToTake - lprev) / (l - lprev)));
                return;
            }

            pl.Add(contour[i]);
            if (i == end)
            {
                return;
            }

            iprev = i;
            lprev = l;
            i = i + 1 == contour.Count ? 0 : i + 1;
        }
    }

    private static void Take(List<Point2> pl1, List<Point2> pl2, List<Point2> contour, Cp start, Cp end, bool clockwise)
    {
        if (clockwise)
        {
            TakeCwFull(pl1, contour, start.PointIdx, end.PointIdx);
        }
        else
        {
            TakeCcwFull(pl1, contour, start.PointIdx, end.PointIdx);
        }

        for (int i = 1; i < pl2.Count; i++)
        {
            pl1.Add(pl2[i]);
        }

        if (clockwise)
        {
            (start, end) = (end, start);
        }

        if (start.Next != end)
        {
            for (Cp cp = start.Next!; cp.Next != end; cp = cp.Next!)
            {
                cp.ConsumePrev();
                cp.ConsumeNext();
            }
        }

        start.ConsumeNext();
        end.ConsumePrev();
    }

    private static void TakeLimited(List<Point2> pl1, List<Point2> contour, double[] cparams, Cp start, Cp end, bool clockwise, double takeMax, double halfWidth, bool lixLerp = false)
    {
        if (!(clockwise ? start.CouldTakePrev : start.CouldTakeNext) || pl1.Count == 0)
        {
            return;
        }

        bool atStart = pl1[0] == contour[start.PointIdx];
        List<Point2>? tmp = null;
        if (atStart)
        {
            tmp = [.. pl1];
            pl1.Clear();
        }

        double length = cparams[^1];
        double toGo = takeMax;
        start.Consumed = true;
        if (start == end)
        {
            toGo = Math.Max(0, Math.Min(toGo, length - halfWidth));
            toGo = Math.Min(toGo, clockwise ? start.NotTakenPrev : start.NotTakenNext);
            start.ConsumePrev();
            start.ConsumeNext();
            if (toGo > Eps)
            {
                if (clockwise)
                {
                    TakeCwLimited(pl1, contour, cparams, start.PointIdx, start.PointIdx, toGo, lixLerp);
                }
                else
                {
                    TakeCcwLimited(pl1, contour, cparams, start.PointIdx, start.PointIdx, toGo, lixLerp);
                }
            }
        }
        else if (clockwise)
        {
            for (Cp cp = start; cp != end; cp = cp.Prev!)
            {
                double l = Cw(cp.Param, cp.Prev!.Param, length);
                toGo = Math.Min(toGo, cp.NotTakenPrev);
                toGo = Math.Max(0, Math.Min(toGo, l - halfWidth));
                cp.ConsumePrev();
                if (l >= toGo)
                {
                    if (toGo > Eps)
                    {
                        cp.Prev.TrimNext(l - toGo);
                        TakeCwLimited(pl1, contour, cparams, cp.PointIdx, cp.Prev.PointIdx, toGo, lixLerp);
                    }

                    break;
                }

                cp.Prev.TrimNext(0);
                TakeCwFull(pl1, contour, cp.PointIdx, cp.Prev.PointIdx);
                toGo -= l;
            }
        }
        else
        {
            for (Cp cp = start; cp != end; cp = cp.Next!)
            {
                double l = Ccw(cp.Param, cp.Next!.Param, length);
                toGo = Math.Min(toGo, cp.NotTakenNext);
                toGo = Math.Max(0, Math.Min(toGo, l - halfWidth));
                cp.ConsumeNext();
                if (l >= toGo)
                {
                    if (toGo > Eps)
                    {
                        cp.Next.TrimPrev(l - toGo);
                        TakeCcwLimited(pl1, contour, cparams, cp.PointIdx, cp.Next.PointIdx, toGo, lixLerp);
                    }

                    break;
                }

                cp.Next.TrimPrev(0);
                TakeCcwFull(pl1, contour, cp.PointIdx, cp.Next.PointIdx);
                toGo -= l;
            }
        }

        if (atStart)
        {
            pl1.Reverse();
            pl1.AddRange(tmp!);
        }
    }

    /// <summary>原版 <c>lerp(Point, Point, t)</c>：((1 − t)·a + t·b) 按 double 求后向零截断（Eigen cast&lt;coord_t&gt;）〔Lix 3bd21e04 Point.hpp〕。</summary>
    private static Point2 LixLerp(Point2 a, Point2 b, double t) =>
        new((long)(((1.0 - t) * a.X) + (t * b.X)), (long)(((1.0 - t) * a.Y) + (t * b.Y)));

    private static Point2 Lerp(Point2 a, Point2 b, double t) =>
        new((long)Math.Floor(a.X + (t * (b.X - a.X)) + 0.5), (long)Math.Floor(a.Y + (t * (b.Y - a.Y)) + 0.5));
}
