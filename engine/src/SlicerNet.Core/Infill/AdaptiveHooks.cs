using System;
using System.Collections.Generic;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Infill;

/// <summary>
/// 自适应立方的 T 型接头接钩〔Lix 3bd21e04 `Fill/FillAdaptive.cpp`，读码后自写〕。输入为裁剪后的两点线；输出为接钩、连接之后的折线。
/// 原版用 R*-树做最近与相交查询，本实现逐项查：最近按 binary64 距离、并列取下标小者；相交按整数线段含端点相交。
/// </summary>
internal static class AdaptiveHooks
{
    private const double ScaledEps = 100;

    private const double Eps = 1e-4;

    private sealed class Joint
    {
        public required int Closest { get; init; }

        public required int Line { get; init; }

        public int Poly;

        public required Point2 Point { get; init; }

        public bool Front;

        public bool Left;

        public bool Used;
    }

    /// <param name="lines">两点线（顺序即原版的输入顺序）。</param>
    /// <param name="boundary">该 ExPolygon 的各环（外环在前）。</param>
    /// <param name="spacingNm">稀疏线距 s（nm）。</param>
    /// <param name="hookNm">锚长 a = min(<c>infill_anchor</c>, <c>infill_anchor_max</c>)。</param>
    /// <param name="hookMaxNm"><c>infill_anchor_max</c>。</param>
    public static List<Point2[]> Connect(IReadOnlyList<Point2[]> lines, IReadOnlyList<Point2[]> boundary, double spacingNm, double hookNm, double hookMaxNm)
    {
        float offset = (float)(spacingNm * 0.81); // 19% 重叠
        float trim = (float)(spacingNm * 0.5 * 0.75); // 25% 重叠
        int n = lines.Count;
        var polys = new List<Point2>[n];
        var segA = new List<Point2>(n);
        var segB = new List<Point2>(n);
        var alive = new List<bool>(n);
        var touching = new List<(int Lo, int Hi)>();

        // 1. 依次入索引；入索引前把与已有线端点相距 < 1200 nm 的共线线并入本线，不共线的记为端点相接。
        const double CloseSq = 1200.0 * 1200.0;
        for (int i = 0; i < n; i++)
        {
            polys[i] = [lines[i][0], lines[i][^1]];
            if (i > 0)
            {
                (int Other, bool Back)? front = Collinear(polys, segA, segB, alive, i, polys[i][0], polys[i][^1], CloseSq, touching);
                (int Other, bool Back)? back = Collinear(polys, segA, segB, alive, i, polys[i][^1], polys[i][0], CloseSq, touching);
                if (front is { } f)
                {
                    polys[i][0] = f.Back ? polys[f.Other][^1] : polys[f.Other][0];
                    polys[f.Other].Clear();
                }

                if (back is { } b)
                {
                    polys[i][^1] = b.Back ? polys[b.Other][^1] : polys[b.Other][0];
                    polys[b.Other].Clear();
                }
            }

            segA.Add(polys[i][0]);
            segB.Add(polys[i][^1]);
            alive.Add(true);
        }

        // 并入之后的线（空的记为零长线）。
        var src = new (Point2 A, Point2 B)[n];
        for (int i = 0; i < n; i++)
        {
            src[i] = polys[i].Count == 0 ? (default, default) : (polys[i][0], polys[i][^1]);
        }

        touching = SortUnique(touching);

        // 2. T 型接头：丢弃过短的线、记接头或内收线端。
        var joints = new List<Joint>();
        double dropBoth = (offset * ((2.0 / Math.Cos(Math.PI / 6.0)) + 0.5)) + ScaledEps;
        double anchorBoth = dropBoth + offset;
        double dropSingle = (offset * ((1.0 / Math.Cos(Math.PI / 6.0)) + 1.5)) + ScaledEps;
        double anchorSingle = dropSingle + offset;
        for (int i = 0; i < n; i++)
        {
            List<Point2> line = polys[i];
            if (line.Count == 0)
            {
                continue;
            }

            int? tf = NotTouching(touching, i, TJoint(polys, segA, segB, alive, src, i, line[0]));
            int? tb = NotTouching(touching, i, TJoint(polys, segA, segB, alive, src, i, line[^1]));
            int count = (tf is null ? 0 : 1) + (tb is null ? 0 : 1);
            if (count == 0)
            {
                continue;
            }

            double len = Length(line);
            bool drop = count == 1 ? len < dropSingle : len < dropBoth;
            bool anchor = count == 1 ? len > anchorSingle : len > anchorBoth;
            if (drop)
            {
                line.Clear();
            }
            else if (anchor)
            {
                if (tf is { } cf)
                {
                    joints.Add(NewJoint(src, cf, i, line[0], true));
                }

                if (tb is { } cb)
                {
                    joints.Add(NewJoint(src, cb, i, line[^1], false));
                }
            }
            else
            {
                if (tf is not null)
                {
                    line[0] = Add(line[0], Truncate(Scale(Normalized(Sub(line[^1], line[0])), trim * 1.155)));
                }

                if (tb is not null)
                {
                    line[^1] = Add(line[^1], Truncate(Scale(Normalized(Sub(line[0], line[^1])), trim * 1.155)));
                }
            }
        }

        // 指向已丢线的接头删去（原版以末项填补删除位）。
        for (int k = 0; k < joints.Count;)
        {
            if (polys[joints[k].Closest].Count == 0)
            {
                joints[k] = joints[^1];
                joints.RemoveAt(joints.Count - 1);
            }
            else
            {
                k++;
            }
        }

        // 3. 按（被接线，左右侧）排序；边界各边入索引；端点相接的线按逆序合并。
        StableSort.Sort(joints, Comparer<Joint>.Create(static (p, q) => p.Closest != q.Closest ? p.Closest.CompareTo(q.Closest) : p.Left.CompareTo(q.Left)));
        foreach (Point2[] ring in boundary)
        {
            Point2 prev = ring[^1];
            foreach (Point2 pt in ring)
            {
                segA.Add(prev);
                segB.Add(pt);
                alive.Add(true);
                prev = pt;
            }
        }

        var merged = new int[n];
        for (int i = 0; i < n; i++)
        {
            merged[i] = i;
        }

        for (int k = touching.Count - 1; k >= 0; k--)
        {
            int p1 = touching[k].Lo;
            int p2 = Find(merged, touching[k].Hi);
            if (p1 == p2 || polys[p1].Count == 0 || polys[p2].Count == 0)
            {
                continue;
            }

            List<Point2> l1 = polys[p1], l2 = polys[p2];
            double d11 = Dist2(l1[0], l2[0]), d12 = Dist2(l1[0], l2[^1]), d21 = Dist2(l1[^1], l2[0]), d22 = Dist2(l1[^1], l2[^1]);
            double d1 = Math.Min(d11, d12), d2 = Math.Min(d21, d22);
            if (d1 < d2)
            {
                l1.Reverse();
                if (d12 == d1)
                {
                    l2.Reverse();
                }
            }
            else if (d22 == d2)
            {
                l2.Reverse();
            }

            l1[^1] = new Point2((l1[^1].X + l2[0].X) / 2, (l1[^1].Y + l2[0].Y) / 2);
            l1.AddRange(l2.GetRange(1, l2.Count - 1));
            l2.Clear();
            merged[p2] = p1;
        }

        // 4. 同一被接线同侧的接头：配对连接，否则接钩。
        var group = new List<(Joint J, double T)>();
        for (int lo = 0; lo < joints.Count;)
        {
            group.Clear();
            (double dx, double dy) dir = (src[joints[lo].Closest].B.X - src[joints[lo].Closest].A.X, src[joints[lo].Closest].B.Y - src[joints[lo].Closest].A.Y);
            int hi = lo;
            for (; hi < joints.Count && joints[hi].Closest == joints[lo].Closest && joints[hi].Left == joints[lo].Left; hi++)
            {
                group.Add((joints[hi], (dir.dx * joints[hi].Point.X) + (dir.dy * joints[hi].Point.Y)));
            }

            lo = hi;
            StableSort.Sort(group, Comparer<(Joint J, double T)>.Create(static (p, q) => p.T.CompareTo(q.T)));
            if (group.Count == 1)
            {
                Joint only = group[0].J;
                Refresh(polys, merged, only);
                if (Fresh(polys, only))
                {
                    Hook(polys, src, segA, segB, alive, n, only, offset, hookNm, trim);
                    only.Used = true;
                }

                continue;
            }

            for (int fi = 0; fi < group.Count; fi++)
            {
                Joint first = group[fi].J;
                Refresh(polys, merged, first);
                if (!Fresh(polys, first))
                {
                    continue;
                }

                if (fi > 0)
                {
                    Refresh(polys, merged, group[fi - 1].J);
                }

                if (fi + 1 < group.Count)
                {
                    Refresh(polys, merged, group[fi + 1].J);
                }

                Joint near = Nearest(polys, group, fi);
                (Point2 A, Point2 B) off = OffsetLine((first.Point, near.Point), src[first.Closest], first.Left, offset);
                Point2 fp = default, np = default;
                bool can = false;
                if (Fresh(polys, near))
                {
                    can = Intersect(src[first.Line], off, out fp) && Intersect(src[near.Line], off, out np);
                }

                can &= Dist2(np, fp) <= hookMaxNm * hookMaxNm;
                if (can)
                {
                    // 连线不得与其他线或边界相交（两条被接线本身除外）。
                    can = !AnyHit(segA, segB, alive, fp, np, first.Line, near.Line);
                }

                if (can)
                {
                    List<Point2> a = polys[first.Poly], b = polys[near.Poly];
                    if (first.Poly == near.Poly)
                    {
                        // 同一折线：闭环。
                        if (!first.Front)
                        {
                            (fp, np) = (np, fp);
                        }

                        a[0] = fp;
                        a[^1] = np;
                        a.Insert(0, np);
                    }
                    else
                    {
                        (double px, double py) = Perp(Normalized(Sub(src[first.Closest].B, src[first.Closest].A)));
                        Point2 shift = Truncate((px * (first.Left ? trim : -trim), py * (first.Left ? trim : -trim)));
                        (Point2 A, Point2 B) l = (Add(fp, shift), Add(np, shift));
                        Point2 ps = default, pe = default;
                        bool trimStart = a.Count == 3 && OtherHook(a, first.Front) is { } h1 && Intersect(h1, l, out ps);
                        bool trimEnd = b.Count == 3 && OtherHook(b, near.Front) is { } h2 && Intersect(h2, l, out pe);
                        if (first.Front)
                        {
                            a.Reverse();
                        }

                        if (trimStart)
                        {
                            a[0] = ps;
                        }

                        a[^1] = fp;
                        a.Add(np);
                        if (near.Front)
                        {
                            a.AddRange(b.GetRange(1, b.Count - 1));
                        }
                        else
                        {
                            for (int k = b.Count - 2; k >= 0; k--)
                            {
                                a.Add(b[k]);
                            }
                        }

                        if (trimEnd)
                        {
                            a[^1] = pe;
                        }

                        // 留在下标小的一格。
                        if (first.Poly < near.Poly)
                        {
                            b.Clear();
                            merged[near.Poly] = first.Poly;
                        }
                        else
                        {
                            polys[near.Poly] = a;
                            polys[first.Poly] = [];
                            merged[first.Poly] = near.Poly;
                        }
                    }

                    near.Used = true;
                }
                else
                {
                    Hook(polys, src, segA, segB, alive, n, first, offset, hookNm, trim);
                }

                first.Used = true;
            }
        }

        var result = new List<Point2[]>();
        foreach (List<Point2> p in polys)
        {
            if (p.Count > 0)
            {
                result.Add([.. p]);
            }
        }

        return result;
    }

    /// <summary>端点 <paramref name="pt"/> 最近的已入索引线：端点相距 &lt; 1200 nm 且对端更远时，共线（余弦 &gt; 0.99）则返回该线以并入，否则记端点相接。</summary>
    private static (int Other, bool Back)? Collinear(
        List<Point2>[] polys, List<Point2> segA, List<Point2> segB, List<bool> alive, int self, Point2 pt, Point2 ptOther, double closeSq, List<(int, int)> touching)
    {
        int other = NearestSegment(segA, segB, alive, pt, null);
        if (other < 0)
        {
            return null;
        }

        List<Point2> o = polys[other];
        double df = Dist2(o[0], pt), db = Dist2(o[^1], pt);
        double dmin = Math.Min(df, db);
        if (dmin >= closeSq)
        {
            return null;
        }

        double dminOther = Math.Min(Dist2(o[0], ptOther), Dist2(o[^1], ptOther));
        if (dminOther <= dmin)
        {
            return null;
        }

        (double x1, double y1) = Normalized(Sub(ptOther, pt));
        (double x2, double y2) = Normalized(Sub(o[^1], o[0]));
        if (Math.Abs((x1 * x2) + (y1 * y2)) > 0.99f)
        {
            alive[other] = false;
            return (other, dmin == df);
        }

        touching.Add(self < other ? (self, other) : (other, self));
        return null;
    }

    /// <summary>端点的 T 型接头：投影严格落在线内部（ε）的最近另一条线，该线未丢且端点到它的距离 ≤ 1000 nm。</summary>
    private static int? TJoint(List<Point2>[] polys, List<Point2> segA, List<Point2> segB, List<bool> alive, (Point2 A, Point2 B)[] src, int self, Point2 pt)
    {
        int c = NearestSegment(segA, segB, alive, pt, k =>
        {
            if (k == self)
            {
                return false;
            }

            (double vx, double vy) = (src[k].B.X - (double)src[k].A.X, src[k].B.Y - (double)src[k].A.Y);
            (double ax, double ay) = (pt.X - (double)src[k].A.X, pt.Y - (double)src[k].A.Y);
            double l2 = (vx * vx) + (vy * vy);
            if (l2 <= 0)
            {
                return false;
            }

            double t = (ax * vx) + (ay * vy);
            return t > ScaledEps && t < l2 - ScaledEps;
        });
        if (c < 0)
        {
            return null;
        }

        List<Point2> pl = polys[c];
        return pl.Count >= 2 && SegmentDist2(pt, pl[0], pl[^1]) <= 1000.0 * 1000.0 ? c : null;
    }

    private static int? NotTouching(List<(int Lo, int Hi)> touching, int self, int? other)
    {
        if (other is not { } o)
        {
            return null;
        }

        (int, int) key = self < o ? (self, o) : (o, self);
        return touching.BinarySearch(key) >= 0 ? null : o;
    }

    private static Joint NewJoint((Point2 A, Point2 B)[] src, int closest, int line, Point2 pt, bool front)
    {
        (double v1x, double v1y) = (src[closest].B.X - (double)src[closest].A.X, src[closest].B.Y - (double)src[closest].A.Y);
        (double v2x, double v2y) = LineDir(src[line], pt);
        return new Joint { Closest = closest, Line = line, Poly = line, Point = pt, Front = front, Left = (v1x * v2y) - (v1y * v2x) > 0 };
    }

    /// <summary>指向接头点的方向（接头点为线的 a 端时 b − a，否则 a − b）。</summary>
    private static (double X, double Y) LineDir((Point2 A, Point2 B) line, Point2 pt) =>
        pt == line.A ? (line.B.X - (double)line.A.X, line.B.Y - (double)line.A.Y) : (line.A.X - (double)line.B.X, line.A.Y - (double)line.B.Y);

    private static bool Fresh(List<Point2>[] polys, Joint j) => !j.Used && polys[j.Poly].Count > 0;

    /// <summary>折线合并后把接头改指到合并结果，并按接头点在首或尾更新方向。</summary>
    private static void Refresh(List<Point2>[] polys, int[] merged, Joint j)
    {
        j.Poly = Find(merged, j.Poly);
        if (Fresh(polys, j))
        {
            j.Front = polys[j.Poly][0] == j.Point;
        }
    }

    private static int Find(int[] merged, int idx)
    {
        int last = idx;
        while (merged[last] != last)
        {
            last = merged[last];
        }

        merged[idx] = last;
        return last;
    }

    private static Joint Nearest(List<Point2>[] polys, List<(Joint J, double T)> group, int i)
    {
        bool next;
        if (i == 0)
        {
            next = true;
        }
        else if (i + 1 == group.Count)
        {
            next = false;
        }
        else
        {
            (Joint pj, double pt) = group[i - 1];
            (Joint nj, double nt) = group[i + 1];
            next = Fresh(polys, pj) && Fresh(polys, nj) ? nt - group[i].T < group[i].T - pt : Fresh(polys, nj);
        }

        return group[next ? i + 1 : i - 1].J;
    }

    /// <summary>接头另一端已有的钩（折线 ≥ 3 点时，接头端往里的第二、三点）。</summary>
    private static (Point2 A, Point2 B)? OtherHook(List<Point2> pts, bool front) =>
        pts.Count >= 3 ? (front ? (pts[1], pts[2]) : (pts[^2], pts[^3])) : null;

    private static (Point2 A, Point2 B) OffsetLine((Point2 A, Point2 B) line, (Point2 A, Point2 B) closest, bool left, double offset)
    {
        (double px, double py) = Perp(Normalized(Sub(closest.B, closest.A)));
        Point2 t = Truncate((px * (left ? offset : -offset), py * (left ? offset : -offset)));
        Point2 a = Add(line.A, t), b = Add(line.B, t);
        Point2 ext = Truncate(Scale(Normalized(Sub(b, a)), offset * 1.16));
        return (Sub2(a, ext), Add(b, ext));
    }

    /// <summary>接钩（原版 add_hook）：沿被接线前后各试，长度 ≤ a，被其他线、边界与自身另一钩截短，取较长的一侧。</summary>
    private static void Hook(
        List<Point2>[] polys, (Point2 A, Point2 B)[] src, List<Point2> segA, List<Point2> segB, List<bool> alive, int lineCount, Joint j, double offset, double hook, double trim)
    {
        if (hook < ScaledEps)
        {
            return; // 不接开放的钩
        }

        if (!Intersect(src[j.Line], OffsetLine(src[j.Closest], src[j.Closest], j.Left, offset), out Point2 start))
        {
            return; // 原版此处只断言相交（不相交时交点未定义）；本实现不接钩
        }

        List<Point2> pl = polys[j.Poly];
        (Point2 A, Point2 B)? other = OtherHook(pl, j.Front);
        (double nx, double ny) = Normalized(Sub(src[j.Closest].B, src[j.Closest].A));
        Point2 vec = Truncate(Scale((nx, ny), hook + (1.16 * trim)));
        double forward = MaxLength(segA, segB, alive, lineCount, j.Line, start, (Add(start, vec)), (nx, ny), other, hook, trim);
        double backward = 0;
        if (forward < hook - ScaledEps)
        {
            backward = MaxLength(segA, segB, alive, lineCount, j.Line, start, Sub2(start, vec), (-nx, -ny), other, hook, trim);
        }

        double len = forward > backward ? forward : -backward;
        Point2 end = Add(start, Truncate((len * nx, len * ny)));
        if (j.Front)
        {
            pl[0] = start;
            pl.Insert(0, end);
        }
        else
        {
            pl[^1] = start;
            pl.Add(end);
        }
    }

    private static double MaxLength(
        List<Point2> segA, List<Point2> segB, List<bool> alive, int lineCount, int self, Point2 start, Point2 end, (double X, double Y) dir,
        (Point2 A, Point2 B)? other, double hook, double trim)
    {
        double ShiftFrom((double X, double Y) d2)
        {
            (double ux, double uy) = Normalized(d2);
            return trim * Math.Abs((dir.X * uy) - (dir.Y * ux));
        }

        double max = hook;
        for (int k = 0; k < segA.Count; k++)
        {
            if (k == self || !alive[k] || !SegmentsTouch(start, end, segA[k], segB[k]))
            {
                continue;
            }

            (double x2, double y2) = (segA[k].X, segA[k].Y);
            (double dx2, double dy2) = (segB[k].X - x2, segB[k].Y - y2);
            double denom = (dir.X * dy2) - (dir.Y * dx2);
            double t = (((x2 - start.X) * dy2) - ((y2 - start.Y) * dx2)) / denom;
            if (k < lineCount)
            {
                t -= ShiftFrom((dx2, dy2)); // 被另一条填充线截短：减少重叠
            }

            if (t < max)
            {
                max = t; // 照原版比较：平行线段得出的 NaN 不参与
            }
        }

        if (other is { } h && Intersect(h, (start, end), out Point2 sp))
        {
            double t = (((sp.X - (double)start.X) * dir.X) + ((sp.Y - (double)start.Y) * dir.Y)) - ShiftFrom((h.B.X - (double)h.A.X, h.B.Y - (double)h.A.Y));
            if (t < max)
            {
                max = t;
            }
        }

        return max > 0.0 ? max : 0.0;
    }

    /// <summary>线段 (a, b) 是否与索引中除两条被接线外的任何线段（含边界）相交。</summary>
    private static bool AnyHit(List<Point2> segA, List<Point2> segB, List<bool> alive, Point2 a, Point2 b, int skip1, int skip2)
    {
        for (int k = 0; k < segA.Count; k++)
        {
            if (k != skip1 && k != skip2 && alive[k] && SegmentsTouch(a, b, segA[k], segB[k]))
            {
                return true;
            }
        }

        return false;
    }

    private static int NearestSegment(List<Point2> segA, List<Point2> segB, List<bool> alive, Point2 pt, Func<int, bool>? filter)
    {
        int best = -1;
        double bestD = double.MaxValue;
        for (int k = 0; k < segA.Count; k++)
        {
            if (!alive[k] || (filter is not null && !filter(k)))
            {
                continue;
            }

            double d = SegmentDist2(pt, segA[k], segB[k]);
            if (d < bestD)
            {
                bestD = d;
                best = k;
            }
        }

        return best;
    }

    private static double SegmentDist2(Point2 p, Point2 a, Point2 b)
    {
        double vx = b.X - (double)a.X, vy = b.Y - (double)a.Y;
        double ax = p.X - (double)a.X, ay = p.Y - (double)a.Y;
        double l2 = (vx * vx) + (vy * vy);
        if (l2 == 0.0)
        {
            return (ax * ax) + (ay * ay);
        }

        double t = ((ax * vx) + (ay * vy)) / l2;
        if (t <= 0.0)
        {
            return (ax * ax) + (ay * ay);
        }

        if (t >= 1.0)
        {
            return Dist2(p, b);
        }

        double ex = (t * vx) - ax, ey = (t * vy) - ay;
        return (ex * ex) + (ey * ey);
    }

    /// <summary>两条线段（含端点）是否相交：整数叉积符号判定。</summary>
    private static bool SegmentsTouch(Point2 p1, Point2 p2, Point2 q1, Point2 q2)
    {
        int d1 = Orient(q1, q2, p1), d2 = Orient(q1, q2, p2), d3 = Orient(p1, p2, q1), d4 = Orient(p1, p2, q2);
        if (d1 * d2 < 0 && d3 * d4 < 0)
        {
            return true;
        }

        return (d1 == 0 && OnSegment(q1, q2, p1)) || (d2 == 0 && OnSegment(q1, q2, p2)) || (d3 == 0 && OnSegment(p1, p2, q1)) || (d4 == 0 && OnSegment(p1, p2, q2));
    }

    private static int Orient(Point2 a, Point2 b, Point2 c)
    {
        Int128 v = ((Int128)(b.X - a.X) * (c.Y - a.Y)) - ((Int128)(b.Y - a.Y) * (c.X - a.X));
        return v > 0 ? 1 : v < 0 ? -1 : 0;
    }

    private static bool OnSegment(Point2 a, Point2 b, Point2 p) =>
        Math.Min(a.X, b.X) <= p.X && p.X <= Math.Max(a.X, b.X) && Math.Min(a.Y, b.Y) <= p.Y && p.Y <= Math.Max(a.Y, b.Y);

    /// <summary>两线段求交（原版 line_alg::intersection：叉积 &lt; ε 视为平行不交；交点 a + t·v 向零截断）。</summary>
    private static bool Intersect((Point2 A, Point2 B) l1, (Point2 A, Point2 B) l2, out Point2 pt)
    {
        pt = default;
        double v1x = l1.B.X - (double)l1.A.X, v1y = l1.B.Y - (double)l1.A.Y;
        double v2x = l2.B.X - (double)l2.A.X, v2y = l2.B.Y - (double)l2.A.Y;
        double denom = (v1x * v2y) - (v1y * v2x);
        if (Math.Abs(denom) < Eps)
        {
            return false;
        }

        double wx = l1.A.X - (double)l2.A.X, wy = l1.A.Y - (double)l2.A.Y;
        double t1 = ((v2x * wy) - (v2y * wx)) / denom;
        double t2 = ((v1x * wy) - (v1y * wx)) / denom;
        if (t1 >= 0 && t1 <= 1.0f && t2 >= 0 && t2 <= 1.0f)
        {
            pt = new Point2((long)(l1.A.X + (t1 * v1x)), (long)(l1.A.Y + (t1 * v1y)));
            return true;
        }

        return false;
    }

    private static List<(int Lo, int Hi)> SortUnique(List<(int Lo, int Hi)> pairs)
    {
        StableSort.Sort(pairs, Comparer<(int Lo, int Hi)>.Create(static (p, q) => p.Lo != q.Lo ? p.Lo.CompareTo(q.Lo) : p.Hi.CompareTo(q.Hi)));
        var result = new List<(int, int)>(pairs.Count);
        foreach ((int, int) p in pairs)
        {
            if (result.Count == 0 || result[^1] != p)
            {
                result.Add(p);
            }
        }

        return result;
    }

    private static double Length(List<Point2> line)
    {
        double s = 0;
        for (int i = 1; i < line.Count; i++)
        {
            s += Math.Sqrt(Dist2(line[i - 1], line[i]));
        }

        return s;
    }

    private static double Dist2(Point2 a, Point2 b)
    {
        double dx = a.X - (double)b.X, dy = a.Y - (double)b.Y;
        return (dx * dx) + (dy * dy);
    }

    private static (double X, double Y) Sub(Point2 a, Point2 b) => (a.X - (double)b.X, a.Y - (double)b.Y);

    private static Point2 Sub2(Point2 a, Point2 b) => new(a.X - b.X, a.Y - b.Y);

    private static Point2 Add(Point2 a, Point2 b) => new(a.X + b.X, a.Y + b.Y);

    private static (double X, double Y) Normalized((double X, double Y) v)
    {
        double l = Math.Sqrt((v.X * v.X) + (v.Y * v.Y));
        return l > 0 ? (v.X / l, v.Y / l) : v;
    }

    private static (double X, double Y) Scale((double X, double Y) v, double s) => (v.X * s, v.Y * s);

    private static (double X, double Y) Perp((double X, double Y) v) => (-v.Y, v.X);

    private static Point2 Truncate((double X, double Y) v) => new((long)v.X, (long)v.Y);
}
