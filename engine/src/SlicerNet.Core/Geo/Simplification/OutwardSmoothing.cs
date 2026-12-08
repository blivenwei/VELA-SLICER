using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Geo.Simplification;

/// <summary>
/// 向外平滑〔Lix / Cura 行为：libslic3r `smooth_outward`〕：
/// 逐环削去夹角小于 135° 的凹角，使区域只向外长、不内缩；两侧邻点距离小于平滑量的窄缝沿两侧走到弦长达平滑量再截平。
/// 按文字算法自写，结构与原版无关；原版的一处端点选取（一侧受阻、一侧过远时移动的是另一端）照原样保留。
/// 坐标为 nm；长度平方用 64 位整数，比例与开方用 binary64，新点按分量向零截断（同原版）。
/// </summary>
internal static class OutwardSmoothing
{
    private const long Eps = 100;            // 原版 SCALED_EPSILON（1e-4 mm）
    private const double DuplicateNm = 10_000; // 先去 10 µm 以内的近重复点

    /// <summary>逐环平滑；平滑后不足 3 点或被填平的环丢弃。输出环与输入同向，起点为平滑后链表的头（输入首点，删除时后移）。</summary>
    public static List<Point2[]> Smooth(IEnumerable<Point2[]> rings, long distanceNm)
    {
        var result = new List<Point2[]>();
        var ring = new LinkedRing();
        foreach (Point2[] r in rings)
        {
            ring.Load(r);
            Run(ring, distanceNm);
            if (ring.Count >= 3)
            {
                result.Add(ring.ToArray());
            }
        }

        return result;
    }

    private enum Side : byte
    {
        Free,
        Blocked,
        Far,
    }

    private static void Run(LinkedRing ring, long l)
    {
        ring.RemoveNearDuplicates(DuplicateNm * DuplicateNm);
        long l2 = l * l;
        long l2Eps = (l + Eps) * (l + Eps);
        long foot2 = Eps * Eps;
        var pending = new Pending(ring);
        while (!pending.Empty && ring.Count > 2)
        {
            int n1 = pending.TakeFront();
            int n0 = ring.Prev[n1], n2 = ring.Next[n1];
            Point2 p0 = ring.Pt[n0], p1 = ring.Pt[n1], p2 = ring.Pt[n2];
            long v1x = p0.X - p1.X, v1y = p0.Y - p1.Y, v2x = p2.X - p1.X, v2y = p2.Y - p1.Y;
            if ((v1x * v2y) - (v1y * v2x) <= 0)
            {
                continue; // 凸角或共线
            }

            long dot = (v1x * v2x) + (v1y * v2y);
            double s1 = (double)((v1x * v1x) + (v1y * v1y));
            double s2 = (double)((v2x * v2x) + (v2y * v2y));
            if (!(dot > 0 || ((double)dot * dot * 2.0) < s1 * s2))
            {
                continue; // 两臂夹角不小于 135°
            }

            ring.Remove(n1);
            long cx = p2.X - p0.X, cy = p2.Y - p0.Y;
            long c2 = (cx * cx) + (cy * cy);
            if (c2 < l2)
            {
                if (NarrowCorner(ring, pending, p1, n0, n2, c2, l))
                {
                    return;
                }
            }
            else if (c2 > l2Eps)
            {
                ObtuseCorner(ring, n2, p1, v1x, v1y, v2x, v2y, s1, s2, l2, foot2);
            }
        }

        if (ring.Count == 3)
        {
            FillThinTriangle(ring, l2);
        }
        else if (ring.Count < 3)
        {
            ring.Clear();
        }
    }

    // 钝角：较短臂整段削去、较长臂截到距短臂端点为平滑量处；或以垂直于角平分线的弦截角。新点插在 P0 与 P2 之间。
    private static void ObtuseCorner(LinkedRing ring, int n2, Point2 p1, long v1x, long v1y, long v2x, long v2y, double s1, double s2, long l2, long foot2)
    {
        double ax = v1x, ay = v1y, bx = v2x, by = v2y; // a 为较短臂，b 为较长臂
        double sa = s1, sb = s2;
        bool swapped = s1 > s2;
        if (swapped)
        {
            (ax, ay, bx, by) = (bx, by, ax, ay);
            (sa, sb) = (sb, sa);
        }

        double la = Math.Sqrt(sa), lb = Math.Sqrt(sb);
        double ux = (ax / la) + (bx / lb), uy = (ay / la) + (by / lb);
        double au = (ax * ux) + (ay * uy);
        double h2 = sa - (au * au / ((ux * ux) + (uy * uy))); // 短臂端点到平分线距离的平方
        if (h2 < foot2)
        {
            return; // 三角形极扁，只删顶点
        }

        if (h2 < (0.25 * l2) + Eps)
        {
            // 长臂上距短臂端点恰为平滑量的点（取靠外的根）。
            double b = -2.0 * ((ax * bx) + (ay * by));
            double disc = (b * b) - (4.0 * sb * (sa - l2));
            double t = (-b + Math.Sqrt(disc)) / (2.0 * sb);
            ring.InsertBefore(n2, new Point2(p1.X + (long)(t * bx), p1.Y + (long)(t * by)));
        }
        else
        {
            double t = Math.Sqrt(0.25 * l2 / h2);
            double t2 = t * la / lb;
            var qa = new Point2(p1.X + (long)(ax * t), p1.Y + (long)(ay * t));
            var qb = new Point2(p1.X + (long)(bx * t2), p1.Y + (long)(by * t2));
            if (swapped)
            {
                (qa, qb) = (qb, qa);
            }

            // qa 在 P0 一侧、qb 在 P2 一侧：次序 P0, qa, qb, P2。
            int nb = ring.InsertBefore(n2, qb);
            ring.InsertBefore(nb, qa);
        }
    }

    // 窄缝：弦 (A, C) 短于平滑量。向两侧交替推进端点（保持弦在环内、弦长不超过平滑量），停下后把最后的梯形截到弦长为平滑量。
    // 返回 true 表示本环已处理完（填平成空，或只剩一个保留的三角形）。
    private static bool NarrowCorner(LinkedRing ring, Pending pending, Point2 p1, int a, int c, long chord2, long l)
    {
        long l2 = l * l;
        Side fwd = Side.Free, bwd = Side.Free;
        Point2 pa = ring.Pt[a], pc = ring.Pt[c];
        Point2 pa2 = default, pc2 = default; // A 之前、C 之后的点（最后一次取到的）
        long next2 = 0;
        while (ring.Count >= 3)
        {
            if (fwd == Side.Far && bwd == Side.Far)
            {
                pa2 = ring.Pt[ring.Prev[a]];
                pc2 = ring.Pt[ring.Next[c]];
                long d2 = Dist2(pc2, pa2);
                if (d2 <= l2)
                {
                    // 仍窄：两端各退一点。
                    a = ring.Prev[pending.RemoveBack(a)];
                    c = pending.RemoveFront(c);
                    if (ring.Count <= 2)
                    {
                        return true;
                    }

                    fwd = Side.Free;
                    bwd = Side.Free;
                    chord2 = d2;
                    pa = pa2;
                    pc = pc2;
                }
                else
                {
                    next2 = d2; // 开始变宽
                    break;
                }
            }
            else if (fwd != Side.Free && bwd != Side.Free)
            {
                break;
            }

            if (fwd == Side.Free && (bwd != Side.Free || Dist2(pc, p1) < Dist2(pa, p1)))
            {
                pc2 = ring.Pt[ring.Next[c]];
                if (Cross(pa, pc, pc2) > 0)
                {
                    fwd = Side.Blocked;
                }
                else
                {
                    long d2 = Dist2(pc2, pa);
                    if (d2 > l2)
                    {
                        fwd = Side.Far;
                        next2 = d2;
                    }
                    else
                    {
                        fwd = Side.Free;
                        c = pending.RemoveFront(c);
                        pc = pc2;
                        chord2 = d2;
                    }
                }
            }
            else
            {
                pa2 = ring.Pt[ring.Prev[a]];
                if (Cross(pc, pa2, pa) > 0)
                {
                    bwd = Side.Blocked;
                }
                else
                {
                    long d2 = Dist2(pc, pa2);
                    if (d2 > l2)
                    {
                        bwd = Side.Far;
                        next2 = d2;
                    }
                    else
                    {
                        bwd = Side.Free;
                        a = ring.Prev[pending.RemoveBack(a)];
                        pa = pa2;
                        chord2 = d2;
                    }
                }
            }
        }

        if (ring.Count <= 3)
        {
            // 填平成空，或剩一个三角形：两侧都过远时删去，否则保留。
            if (ring.Count < 3 || (fwd == Side.Far && bwd == Side.Far))
            {
                ring.Clear();
            }

            return true;
        }

        long lessEps2 = (l - Eps) * (l - Eps);
        if ((fwd == Side.Blocked && bwd == Side.Blocked) || chord2 > lessEps2)
        {
            // 缝已填满，保留最后的弦。
        }
        else if (next2 < lessEps2)
        {
            // 下一条弦也只略长：删去过远一侧的端点，免得留下极短边（原版：前向过远删 A 端，后向过远删 C 端）。
            if (fwd == Side.Far)
            {
                a = ring.Prev[pending.RemoveBack(a)];
            }

            if (bwd == Side.Far)
            {
                c = pending.RemoveFront(c);
            }

            if (ring.Count <= 2)
            {
                return true;
            }
        }
        else if (fwd == Side.Blocked || bwd == Side.Blocked)
        {
            // 一侧受阻、一侧过远：沿过远一侧的边 (E, E') 取参数 t，使 E + t·(E' − E) 到另一端的距离为平滑量；
            // 原版把这一位移加在另一端（后向过远时移 C，前向过远时移 A），照原样。
            Point2 e, e2, o;
            if (fwd == Side.Far)
            {
                (e, e2, o) = (pc, pc2, pa);
            }
            else
            {
                (e, e2, o) = (pa, pa2, pc);
            }

            double vx = e2.X - e.X, vy = e2.Y - e.Y;
            double dx = e.X - o.X, dy = e.Y - o.Y;
            double qa = (vx * vx) + (vy * vy);
            double qb = 2.0 * ((dx * vx) + (dy * vy));
            double u = Math.Sqrt((qb * qb) - (4.0 * qa * (((dx * dx) + (dy * dy)) - l2)));
            double t = (-qb + u) / (2.0 * qa);
            int moved = bwd == Side.Far ? c : a;
            Point2 m = ring.Pt[moved];
            ring.Pt[moved] = new Point2(m.X + (long)(vx * t), m.Y + (long)(vy * t));
        }
        else
        {
            // 两侧都过远、开始变宽：两端各沿外侧边推进到弦长为平滑量（按两条弦长线性插值）。
            double dc = Math.Sqrt(chord2);
            double t = (l - dc) / (Math.Sqrt(next2) - dc);
            ring.Pt[a] = new Point2(pa.X + (long)((pa2.X - pa.X) * t), pa.Y + (long)((pa2.Y - pa.Y) * t));
            ring.Pt[c] = new Point2(pc.X + (long)((pc2.X - pc.X) * t), pc.Y + (long)((pc2.Y - pc.Y) * t));
        }

        return false;
    }

    // 剩三个点且为顺时针（孔）时，以最长边为底量高；高小于平滑量则填平。
    private static void FillThinTriangle(LinkedRing ring, long l2)
    {
        int n1 = ring.Head;
        Point2 p0 = ring.Pt[ring.Prev[n1]], p1 = ring.Pt[n1], p2 = ring.Pt[ring.Next[n1]];
        long ax = p0.X - p1.X, ay = p0.Y - p1.Y, bx = p2.X - p1.X, by = p2.Y - p1.Y;
        if ((ax * by) - (ay * bx) <= 0)
        {
            return;
        }

        long cx = p2.X - p0.X, cy = p2.Y - p0.Y;
        long la = (ax * ax) + (ay * ay), lb = (bx * bx) + (by * by), lc = (cx * cx) + (cy * cy);
        if (lb > la && lb > lc)
        {
            (ax, ay, bx, by) = (bx, by, ax, ay);
            (la, lb) = (lb, la);
        }
        else if (lc > la && lc > lb)
        {
            (ax, ay) = (cx, cy);
            la = lc;
        }

        double dot = (double)((ax * bx) + (ay * by));
        double h2 = lb - (dot * dot / la);
        if (h2 < l2)
        {
            ring.Clear();
        }
    }

    private static long Dist2(Point2 a, Point2 b)
    {
        long dx = a.X - b.X, dy = a.Y - b.Y;
        return (dx * dx) + (dy * dy);
    }

    // (b − o) × (c − o)
    private static long Cross(Point2 o, Point2 b, Point2 c) => ((b.X - o.X) * (c.Y - o.Y)) - ((b.Y - o.Y) * (c.X - o.X));

    /// <summary>
    /// 双向链表环：删除时头指向下一点；插入不改头。删去的节点进空闲表（其后继改指空闲表的下一项，前驱不动），插入先复用空闲节点。
    /// 未处理段的端点可能停在已删节点上，此后沿这些链接走；空闲表的次序照原版，使这种情形下的处理次序相同。
    /// </summary>
    private sealed class LinkedRing
    {
        public readonly List<Point2> Pt = [];
        public readonly List<int> Prev = [];
        public readonly List<int> Next = [];

        public int Head { get; private set; } = -1;

        public int Count { get; private set; }

        private int _free = -1;


        public void Load(Point2[] r)
        {
            Pt.Clear();
            Prev.Clear();
            Next.Clear();
            Count = r.Length;
            Head = r.Length > 0 ? 0 : -1;
            _free = -1;
            for (int i = 0; i < r.Length; i++)
            {
                Pt.Add(r[i]);
                Prev.Add(i == 0 ? r.Length - 1 : i - 1);
                Next.Add(i == r.Length - 1 ? 0 : i + 1);
            }
        }

        public void Clear()
        {
            Count = 0;
            Head = -1;
        }

        /// <summary>删去节点，返回其后继（环空时为 −1）。</summary>
        public int Remove(int i)
        {
            int p = Prev[i], n = Next[i];
            Next[i] = _free;
            _free = i;
            Count--;
            if (Count == 0)
            {
                Head = -1;
                return -1;
            }

            if (Head == i)
            {
                Head = n;
            }

            Next[p] = n;
            Prev[n] = p;
            return n;
        }

        /// <summary>在节点 <paramref name="i"/> 之前插入一点，返回新节点。</summary>
        public int InsertBefore(int i, Point2 q)
        {
            int p = Prev[i];
            int k;
            if (_free >= 0)
            {
                k = _free;
                _free = Next[k];
                Pt[k] = q;
                Prev[k] = p;
                Next[k] = i;
            }
            else
            {
                k = Pt.Count;
                Pt.Add(q);
                Prev.Add(p);
                Next.Add(i);
            }

            Next[p] = k;
            Prev[i] = k;
            Count++;
            return k;
        }

        /// <summary>从第二点起到末点，与当前前驱距离平方小于 <paramref name="eps2"/>（binary64）的点删去；头不删，末点不与头比。</summary>
        public void RemoveNearDuplicates(double eps2)
        {
            if (Count == 0)
            {
                return;
            }

            int i = Next[Head];
            while (i != Head)
            {
                Point2 a = Pt[i], b = Pt[Prev[i]];
                double dx = a.X - b.X, dy = a.Y - b.Y;
                i = (dx * dx) + (dy * dy) < eps2 ? Remove(i) : Next[i];
            }
        }

        public Point2[] ToArray()
        {
            var r = new Point2[Count];
            int i = Head;
            for (int k = 0; k < Count; k++)
            {
                r[k] = Pt[i];
                i = Next[i];
            }

            return r;
        }
    }

    /// <summary>未处理段：从前端到后端（含）的一段连续节点；初始为整环（头到头的前驱）。</summary>
    private sealed class Pending(LinkedRing ring)
    {
        private int _front = ring.Head;
        private int _back = ring.Count > 0 ? ring.Prev[ring.Head] : -1;

        public bool Empty => _front < 0;

        /// <summary>取出前端节点，前端后移（前后端相同时段变空）。</summary>
        public int TakeFront()
        {
            int f = _front;
            Advance();
            return f;
        }

        /// <summary>删去节点；若它是前端，先把前端后移。返回其后继。</summary>
        public int RemoveFront(int i)
        {
            if (!Empty && _front == i)
            {
                Advance();
            }

            return ring.Remove(i);
        }

        /// <summary>删去节点；若它是后端，先把后端前移。返回其后继。</summary>
        public int RemoveBack(int i)
        {
            if (!Empty && _back == i)
            {
                if (_front == _back)
                {
                    MakeEmpty();
                }
                else
                {
                    _back = ring.Prev[_back];
                }
            }

            return ring.Remove(i);
        }

        private void Advance()
        {
            if (_front == _back)
            {
                MakeEmpty();
            }
            else
            {
                _front = ring.Next[_front];
            }
        }

        private void MakeEmpty()
        {
            _front = -1;
            _back = -1;
        }
    }
}
