using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Session;

/// <summary>
/// 叶裁切：照 Clay <c>clip_leaves</c>〔PaintClay.hpp〕——轮廓与叶边的交点在三维边上按端点（焊合序号小者在前）的固定次序求，相邻叶求得同一点；"点在边上算外侧"按角线判定。
/// 改动：按全部分区边一次裁切（多区域），叶内各段与叶边围成的平面图按半边结构取面，每个面的格标签取自围成它的分区线段的一侧；
/// Clay 的"荒谬线段跳过"与"裁切失败退回重心判定"改为抛出（派生失败）。
/// </summary>
internal static partial class DecalSolid
{
    private sealed class LeafClipper(Ctx c, Cover cover, Weld w, Partition pt)
    {
        private readonly List<int> _cand = [];
        private readonly List<double> _uv = [];
        private readonly List<int> _sideOf = [];

        // 平面图
        private readonly Dictionary<int, int> _node = [];
        private readonly List<int> _nodeId = [];
        private readonly List<int> _from = [], _to = [], _label = [];
        private readonly List<bool> _outer = [];
        private readonly Dictionary<(int, int), int> _edge = [];
        private readonly List<List<int>> _out = [];

        // 外圈（窗口边按交点切开后的环）的两倍有向面积，以叶的第一个角 (_ox, _oy) 为原点累加（减小大坐标下的抵消误差）。
        private double _ox, _oy, _ringArea2;
        private readonly List<int> _ring = [];

        // 外圈点列追加一点：与末点相同不加；与倒数第二点相同（折返尖刺 p, q, p）时去掉 q。
        private void RingAdd(int id)
        {
            if (_ring.Count > 0 && _ring[^1] == id)
            {
                return;
            }

            if (_ring.Count >= 2 && _ring[^2] == id)
            {
                _ring.RemoveAt(_ring.Count - 1);
                return;
            }

            _ring.Add(id);
        }

        public void Clip(Work t, List<int> window, Action<Work, int> fan)
        {
            double c0x = w.U(t.A), c0y = w.V(t.A), c1x = w.U(t.B), c1y = w.V(t.B), c2x = w.U(t.C), c2y = w.V(t.C);
            double area = Cross2(c0x, c0y, c1x, c1y, c2x, c2y);
            if (Math.Abs(area) < 1e-16)
            {
                CentreRule(t, fan, c0x, c0y, c1x, c1y, c2x, c2y);
                return;
            }

            // 窗口逆时针（卡片平面）；顺时针时反转并记下，输出时翻回三维绕向。
            bool flip = area < 0;
            var win = new List<int>(window);
            if (flip)
            {
                win.Reverse();
                win.Insert(0, win[^1]);
                win.RemoveAt(win.Count - 1);
            }

            int nw = win.Count;
            Span<double> k = stackalloc double[6];
            k[0] = c0x;
            k[1] = c0y;
            k[2] = flip ? c2x : c1x;
            k[3] = flip ? c2y : c1y;
            k[4] = flip ? c1x : c2x;
            k[5] = flip ? c1y : c2y;
            _sideOf.Clear();
            int sd = -1;
            for (int i = 0; i < nw; i++)
            {
                if (win[i] == t.A || win[i] == t.B || win[i] == t.C)
                {
                    sd++;
                }

                _sideOf.Add(Math.Clamp(sd, 0, 2));
            }

            double lx = Math.Min(c0x, Math.Min(c1x, c2x)), hx = Math.Max(c0x, Math.Max(c1x, c2x));
            double ly = Math.Min(c0y, Math.Min(c1y, c2y)), hy = Math.Max(c0y, Math.Max(c1y, c2y));
            pt.All.Candidates(lx, ly, hx, hy, _cand);
            if (_cand.Count == 0)
            {
                CentreRule(t, fan, c0x, c0y, c1x, c1y, c2x, c2y);
                return;
            }

            ResetGraph();
            (_ox, _oy) = (c0x, c0y);
            var onSide = new List<(double Tw, int Id)>[nw];
            for (int i = 0; i < nw; i++)
            {
                onSide[i] = [];
            }

            var pieces = new List<(int U, int V, int Seg)>();
            foreach (int s in _cand)
            {
                double sax = pt.Seg[4 * s], say = pt.Seg[(4 * s) + 1], sbx = pt.Seg[(4 * s) + 2], sby = pt.Seg[(4 * s) + 3];
                // 线段与叶（凸）的交是一个区间：每条角线给出 L > 0 的参数区间（点在角线上算外侧，同 Clay），三者求交；
                // 进、出点各落在决定区间端点的那条角线上，按其在角线上的参数 τ 归到恰好一条窗口子边。这样进出与端点在内与否自洽，
                // 环顶点恰在叶角或 T 形接点上时不会重计或漏计（Clay 按子边逐条求交在这里会出错）。
                double tIn = 0, tOut = 1;
                int lineIn = -1, lineOut = -1;
                bool empty = false;
                for (int l0 = 0; l0 < 3 && !empty; l0++)
                {
                    int l1 = (l0 + 1) % 3;
                    double ca = Cross2(k[2 * l0], k[(2 * l0) + 1], k[2 * l1], k[(2 * l1) + 1], sax, say);
                    double cb = Cross2(k[2 * l0], k[(2 * l0) + 1], k[2 * l1], k[(2 * l1) + 1], sbx, sby);
                    bool pa = ca > 0, pb = cb > 0;
                    if (pa && pb)
                    {
                        continue;
                    }

                    if (!pa && !pb)
                    {
                        empty = true;
                        continue;
                    }

                    double ts = ca / (ca - cb);
                    if (pb && ts >= tIn)
                    {
                        (tIn, lineIn) = (ts, l0);
                    }
                    else if (pa && ts <= tOut)
                    {
                        (tOut, lineOut) = (ts, l0);
                    }
                }

                if (empty || !(tIn < tOut))
                {
                    continue;
                }

                int startId = lineIn < 0 ? Lift(t, sax, say, area) : Crossing(t, win, k, lineIn, sax, say, sbx, sby, tIn, onSide);
                int endId = lineOut < 0 ? Lift(t, sbx, sby, area) : Crossing(t, win, k, lineOut, sax, say, sbx, sby, tOut, onSide);
                if (startId != endId)
                {
                    pieces.Add((startId, endId, s));
                }
            }

            // 整个落在一片叶内的环（碎屑）不与叶边相交：照 Clay 忽略（344 行）；只保留与叶边交点连通的段。
            DropInteriorLoops(pieces, onSide);
            if (pieces.Count == 0)
            {
                CentreRule(t, fan, c0x, c0y, c1x, c1y, c2x, c2y);
                return;
            }

            // 窗口边（逆时针，内侧在左）按交点切开；其孪生为外侧。
            // 外圈先排成点列再连边：相邻重复的点（交点焊到角上）只留一个；"p, q, p" 的折返尖刺去掉 q 与一个 p。
            // 尖刺来自细长叶的锐角：分区线段切过角尖时，进、出两个交点相距不到焊合精度（1e-7 mm），焊成同一点，切下的角尖面积为零，同一条边走两遍。
            // 去掉后角尖归给两侧的邻叶，网格仍然闭合。其他重复（外圈在别处自相接触）照旧拒绝。
            _ring.Clear();
            for (int side = 0; side < nw; side++)
            {
                Collections.StableSort.Sort(onSide[side], Comparer<(double Tw, int Id)>.Create((x, y) => x.Tw != y.Tw ? x.Tw.CompareTo(y.Tw) : x.Id.CompareTo(y.Id)));
                RingAdd(win[side]);
                foreach ((double _, int id) in onSide[side])
                {
                    RingAdd(id);
                }
            }

            while (_ring.Count >= 2)
            {
                if (_ring[^1] == _ring[0])
                {
                    _ring.RemoveAt(_ring.Count - 1);
                }
                else if (_ring.Count >= 3 && _ring[^1] == _ring[1])
                {
                    _ring.RemoveAt(0);
                }
                else if (_ring.Count >= 3 && _ring[^2] == _ring[0])
                {
                    _ring.RemoveAt(_ring.Count - 1);
                }
                else
                {
                    break;
                }
            }

            if (_ring.Count < 3)
            {
                throw new DecalDeriveException(ClipMessage, c.Decal.Key);
            }

            for (int i = 0; i < _ring.Count; i++)
            {
                AddBoundary(_ring[i], _ring[(i + 1) % _ring.Count]);
            }

            foreach ((int u, int v, int s) in pieces)
            {
                AddPiece(u, v, s);
            }

            Faces(t, flip, area);
        }

        // 线段在参数 ts 处穿过角线 l0：按角线上的参数 τ（截到 [0, 1]）归到该角线上起点 τ ≤ 它的最后一条窗口子边，交点在该子边的三维边上求。
        private int Crossing(Work t, List<int> win, ReadOnlySpan<double> k, int l0, double sax, double say, double sbx, double sby, double ts, List<(double Tw, int Id)>[] onSide)
        {
            int l1 = (l0 + 1) % 3;
            double kx0 = k[2 * l0], ky0 = k[(2 * l0) + 1], kx1 = k[2 * l1], ky1 = k[(2 * l1) + 1];
            double qx = sax + ((sbx - sax) * ts), qy = say + ((sby - say) * ts);
            double len2 = ((kx1 - kx0) * (kx1 - kx0)) + ((ky1 - ky0) * (ky1 - ky0));
            double tau = Math.Clamp((((qx - kx0) * (kx1 - kx0)) + ((qy - ky0) * (ky1 - ky0))) / len2, 0.0, 1.0);
            int side = -1;
            for (int i = 0; i < win.Count; i++)
            {
                if (_sideOf[i] != l0)
                {
                    continue;
                }

                int wi = win[i];
                bool corner = wi == t.A || wi == t.B || wi == t.C;
                double from = corner ? 0 : (((w.U(wi) - kx0) * (kx1 - kx0)) + ((w.V(wi) - ky0) * (ky1 - ky0))) / len2;
                if (from <= tau)
                {
                    side = i;
                }
            }

            if (side < 0)
            {
                throw new DecalDeriveException(ClipMessage, c.Decal.Key);
            }

            int wa = win[side], wb = win[(side + 1) % win.Count];
            int id = EdgeCross(Math.Min(wa, wb), Math.Max(wa, wb), sax, say, sbx, sby, t.F);
            onSide[side].Add((tau, id));
            return id;
        }

        private static void DropInteriorLoops(List<(int U, int V, int Seg)> pieces, List<(double Tw, int Id)>[] onSide)
        {
            var parent = new Dictionary<int, int>();
            int Find(int x)
            {
                if (!parent.TryGetValue(x, out int p))
                {
                    parent[x] = x;
                    return x;
                }

                while (p != x)
                {
                    int g = parent[p];
                    parent[x] = g;
                    x = p;
                    p = g;
                }

                return x;
            }

            foreach ((int u, int v, int _) in pieces)
            {
                int ru = Find(u), rv = Find(v);
                if (ru != rv)
                {
                    parent[Math.Max(ru, rv)] = Math.Min(ru, rv);
                }
            }

            var anchored = new HashSet<int>();
            foreach (List<(double Tw, int Id)> side in onSide)
            {
                foreach ((double _, int id) in side)
                {
                    anchored.Add(Find(id));
                }
            }

            pieces.RemoveAll(x => !anchored.Contains(Find(x.U)));
        }

        // 叶内一点按重心坐标抬到叶的三维平面上（同 Clay），来源为宿主面内部。
        // 透视：卡片坐标是三维平面的射影像，卡片重心 λ 对应三维重心 μᵢ ∝ λᵢ / wᵢ（wᵢ 为顶点的齐次分量），抬起的点恰好投回 q；
        // 叶放大后线性抬起的偏差随叶长平方增长。平行投影 w 为常数，与线性相同（不走这一支）。
        private int Lift(Work t, double qx, double qy, double area)
        {
            double c0x = w.U(t.A), c0y = w.V(t.A), c1x = w.U(t.B), c1y = w.V(t.B), c2x = w.U(t.C), c2y = w.V(t.C);
            double l0 = Cross2(c1x, c1y, c2x, c2y, qx, qy) / area, l1 = Cross2(c2x, c2y, c0x, c0y, qx, qy) / area, l2 = 1 - l0 - l1;
            if (c.Perspective && c.Frame is { } frame)
            {
                double w0 = frame.Weight(w.X(t.A), w.Y(t.A), w.Z(t.A)), w1 = frame.Weight(w.X(t.B), w.Y(t.B), w.Z(t.B)), w2 = frame.Weight(w.X(t.C), w.Y(t.C), w.Z(t.C));
                if (w0 > 0 && w1 > 0 && w2 > 0)
                {
                    double m0 = l0 / w0, m1 = l1 / w1, m2 = l2 / w2, sum = m0 + m1 + m2;
                    if (double.IsFinite(sum) && sum != 0)
                    {
                        (l0, l1, l2) = (m0 / sum, m1 / sum, m2 / sum);
                    }
                }
            }

            return w.Id((w.X(t.A) * l0) + (w.X(t.B) * l1) + (w.X(t.C) * l2), (w.Y(t.A) * l0) + (w.Y(t.B) * l1) + (w.Y(t.C) * l2),
                (w.Z(t.A) * l0) + (w.Z(t.B) * l1) + (w.Z(t.C) * l2), Src.OfFace(t.F));
        }

        // 线段 (sa, sb) 与三维边 e0 → e1（e0 < e1）的交点：在卡片平面对 cross2(sa, sb, q(t)) 做 6 次割线迭代（同 Clay）。
        private int EdgeCross(int e0, int e1, double sax, double say, double sbx, double sby, int face)
        {
            double x0 = w.X(e0), y0 = w.Y(e0), z0 = w.Z(e0), dx = w.X(e1) - x0, dy = w.Y(e1) - y0, dz = w.Z(e1) - z0;
            double G(double t)
            {
                (double u, double v) = c.Card(x0 + (dx * t), y0 + (dy * t), z0 + (dz * t));
                return Cross2(sax, say, sbx, sby, u, v);
            }

            double t0 = 0, t1 = 1, g0 = G(t0), g1 = G(t1);
            for (int it = 0; it < 6 && Math.Abs(g1 - g0) > 1e-300; it++)
            {
                double t2 = t1 - (g1 * (t1 - t0) / (g1 - g0));
                t0 = t1;
                g0 = g1;
                t1 = t2;
                g1 = G(t1);
            }

            if (!double.IsFinite(t1))
            {
                throw new DecalDeriveException(ClipMessage, c.Decal.Key);
            }

            t1 = Math.Clamp(t1, 0.0, 1.0);
            return w.Id(x0 + (dx * t1), y0 + (dy * t1), z0 + (dz * t1), Between(w.SourceOf(e0), w.SourceOf(e1), face, c.Host));
        }

        /// <summary><see cref="Probe"/> 的结果。</summary>
        public enum LeafProbe : byte
        {
            /// <summary>须再细分。</summary>
            Split,

            /// <summary>没有分区线段与叶相交：整片在一个格内。</summary>
            Single,

            /// <summary>可就此收叶。</summary>
            Leaf,
        }

        private readonly List<int> _probeCand = [];
        private readonly Dictionary<(double X, double Y), int> _probeNode = [];
        private readonly List<List<(double Dx, double Dy, int Seg, bool Forward)>> _probeDirs = [];
        private readonly List<int> _probeSlot = [];
        private readonly List<int> _probeParent = [];
        private readonly List<bool> _probeAnchor = [];
        private readonly List<(int U, int V)> _probePieces = [];

        /// <summary>
        /// 投影边长 &gt; ε_h 的跨轮廓三角形能否就此收叶（卡片平面判定，不写焊合）：与叶相交的分区线段 ≤ <see cref="LeafSegmentLimit"/> 条、
        /// 每段都连到叶边（整个落在叶内的环会被裁切丢掉，见 <see cref="DropInteriorLoops"/>）、裁出的有格面（格 ≥ 0）都凸。
        /// 分区线段只在端点相交，所以有格面的角只有叶角、叶边上的交点（都 &lt; π）与落在叶内的线段端点——在那里按方向角排序，相邻两段之间的角是该面的内角，
        /// &gt; π 即不凸（只连一段时为 2π）。在卡片平面上判凸（不用裁切器的半边面结构），不往焊合里写点。
        /// 另加两条（裁切器对非简单面会拒绝）：叶内端点只许恰连两段，线段端点不许贴在叶边上（1e-5 mm 内）；否则照旧细分到 ε_h。
        /// </summary>
        public LeafProbe Probe(Work t, out bool carved)
        {
            carved = false;
            double c0x = w.U(t.A), c0y = w.V(t.A), c1x = w.U(t.B), c1y = w.V(t.B), c2x = w.U(t.C), c2y = w.V(t.C);
            double area = Cross2(c0x, c0y, c1x, c1y, c2x, c2y);
            if (Math.Abs(area) < 1e-16)
            {
                return LeafProbe.Split;
            }

            bool flip = area < 0;
            Span<double> k = stackalloc double[6];
            k[0] = c0x;
            k[1] = c0y;
            k[2] = flip ? c2x : c1x;
            k[3] = flip ? c2y : c1y;
            k[4] = flip ? c1x : c2x;
            k[5] = flip ? c1y : c2y;
            double lx = Math.Min(c0x, Math.Min(c1x, c2x)), hx = Math.Max(c0x, Math.Max(c1x, c2x));
            double ly = Math.Min(c0y, Math.Min(c1y, c2y)), hy = Math.Max(c0y, Math.Max(c1y, c2y));
            pt.All.Candidates(lx, ly, hx, hy, _probeCand);
            _probeNode.Clear();
            _probeSlot.Clear();
            _probeParent.Clear();
            _probeAnchor.Clear();
            _probePieces.Clear();
            int used = 0;
            foreach (int s in _probeCand)
            {
                double sax = pt.Seg[4 * s], say = pt.Seg[(4 * s) + 1], sbx = pt.Seg[(4 * s) + 2], sby = pt.Seg[(4 * s) + 3];
                double tIn = 0, tOut = 1;
                int lineIn = -1, lineOut = -1;
                bool empty = false;
                for (int l0 = 0; l0 < 3 && !empty; l0++)
                {
                    int l1 = (l0 + 1) % 3;
                    double ca = Cross2(k[2 * l0], k[(2 * l0) + 1], k[2 * l1], k[(2 * l1) + 1], sax, say);
                    double cb = Cross2(k[2 * l0], k[(2 * l0) + 1], k[2 * l1], k[(2 * l1) + 1], sbx, sby);
                    bool pa = ca > 0, pb = cb > 0;
                    if (pa && pb)
                    {
                        continue;
                    }

                    if (!pa && !pb)
                    {
                        empty = true;
                        continue;
                    }

                    double ts = ca / (ca - cb);
                    if (pb && ts >= tIn)
                    {
                        (tIn, lineIn) = (ts, l0);
                    }
                    else if (pa && ts <= tOut)
                    {
                        (tOut, lineOut) = (ts, l0);
                    }
                }

                if (empty || !(tIn < tOut))
                {
                    continue;
                }

                if (++used > LeafSegmentLimit)
                {
                    return LeafProbe.Split;
                }

                // 线段端点贴在叶边上（如轮廓顶点恰在宿主三角形的对角线上）：交点与端点焊成一点，裁出的面可能在该点自相接触（非简单多边形），留给 ε_h 的细叶。
                if (NearEdge(k, sax, say) || NearEdge(k, sbx, sby))
                {
                    return LeafProbe.Split;
                }

                carved |= c.Carved(pt.Left[s]) || c.Carved(pt.Right[s]);
                double dx = sbx - sax, dy = sby - say;
                int u = lineIn < 0 ? Node(sax, say, dx, dy, s, true) : Slot(true);
                int v = lineOut < 0 ? Node(sbx, sby, -dx, -dy, s, false) : Slot(true);
                _probePieces.Add((u, v));
            }

            if (used == 0)
            {
                return LeafProbe.Single;
            }

            // 每段都连到叶边。
            foreach ((int u, int v) in _probePieces)
            {
                int ru = Find(u), rv = Find(v);
                if (ru != rv)
                {
                    int lo = Math.Min(ru, rv), hi = Math.Max(ru, rv);
                    _probeParent[hi] = lo;
                    _probeAnchor[lo] |= _probeAnchor[hi];
                }
            }

            foreach ((int u, int _) in _probePieces)
            {
                if (!_probeAnchor[Find(u)])
                {
                    return LeafProbe.Split;
                }
            }

            // 叶内端点处的有格面都凸。
            for (int n = 0; n < _probeNode.Count; n++)
            {
                // 只收简单折线经过的端点（恰连两段）：连一段是悬挂端（2π 的角），连三段以上是多个格的交汇点——交汇点连着的环可能只在这一点挂到叶边上，
                // 绕它的面会两次经过该点（非简单多边形，裁切器拒绝）。这两种都留给 ε_h 的细叶。
                List<(double Dx, double Dy, int Seg, bool Forward)> dirs = _probeDirs[n];
                if (dirs.Count != 2)
                {
                    return LeafProbe.Split;
                }

                Collections.StableSort.Sort(dirs, Comparer<(double Dx, double Dy, int Seg, bool Forward)>.Create((a, b) =>
                {
                    int ha = a.Dy > 0 || (a.Dy == 0 && a.Dx > 0) ? 0 : 1, hb = b.Dy > 0 || (b.Dy == 0 && b.Dx > 0) ? 0 : 1;
                    if (ha != hb)
                    {
                        return ha - hb;
                    }

                    double cr = (a.Dx * b.Dy) - (a.Dy * b.Dx);
                    return cr > 0 ? -1 : cr < 0 ? 1 : a.Seg.CompareTo(b.Seg);
                }));
                for (int i = 0; i < dirs.Count; i++)
                {
                    (double ax, double ay, int sa, bool fa) = dirs[i];
                    (double bx, double by, int _, bool _) = dirs[(i + 1) % dirs.Count];

                    // 由 a 逆时针转到 b 之间的面在 a 的左侧：a 沿线段正向时为该段的 Left，反向时为 Right。
                    if (Side(sa, fa) < 0)
                    {
                        continue;
                    }

                    double cr = (ax * by) - (ay * bx);
                    if (cr < -1e-12 * Math.Sqrt(((ax * ax) + (ay * ay)) * ((bx * bx) + (by * by))))
                    {
                        return LeafProbe.Split;
                    }
                }
            }

            return LeafProbe.Leaf;

            int Side(int s, bool forward) => forward ? pt.Left[s] : pt.Right[s];

            static bool NearEdge(ReadOnlySpan<double> k, double px, double py)
            {
                const double tol = 1e-5; // mm，远大于焊合的 1e-7
                for (int e = 0; e < 3; e++)
                {
                    double ax = k[2 * e], ay = k[(2 * e) + 1], bx = k[(2 * ((e + 1) % 3))], by = k[(2 * ((e + 1) % 3)) + 1];
                    double ex = bx - ax, ey = by - ay, len2 = (ex * ex) + (ey * ey);
                    double u = len2 > 0 ? Math.Clamp((((px - ax) * ex) + ((py - ay) * ey)) / len2, 0.0, 1.0) : 0;
                    double qx = px - (ax + (u * ex)), qy = py - (ay + (u * ey));
                    if ((qx * qx) + (qy * qy) < tol * tol)
                    {
                        return true;
                    }
                }

                return false;
            }

            int Slot(bool anchor)
            {
                int id = _probeParent.Count;
                _probeParent.Add(id);
                _probeAnchor.Add(anchor);
                return id;
            }

            int Node(double x, double y, double dx, double dy, int s, bool forward)
            {
                if (!_probeNode.TryGetValue((x, y), out int n))
                {
                    n = _probeNode.Count;
                    _probeNode.Add((x, y), n);
                    _probeSlot.Add(Slot(false));
                    if (_probeDirs.Count <= n)
                    {
                        _probeDirs.Add([]);
                    }

                    _probeDirs[n].Clear();
                }

                _probeDirs[n].Add((dx, dy, s, forward));
                return _probeSlot[n];
            }

            int Find(int x)
            {
                while (_probeParent[x] != x)
                {
                    _probeParent[x] = _probeParent[_probeParent[x]];
                    x = _probeParent[x];
                }

                return x;
            }
        }

        private void CentreRule(Work t, Action<Work, int> fan, double c0x, double c0y, double c1x, double c1y, double c2x, double c2y)
        {
            int cell = pt.Regions.Cell((c0x + c1x + c2x) / 3, (c0y + c1y + c2y) / 3);
            if (cell >= 0)
            {
                fan(t, cell);
            }
        }

        private void ResetGraph()
        {
            _node.Clear();
            _nodeId.Clear();
            _from.Clear();
            _to.Clear();
            _label.Clear();
            _outer.Clear();
            _edge.Clear();
            _out.Clear();
            _ringArea2 = 0;
        }

        private int Node(int id)
        {
            if (!_node.TryGetValue(id, out int n))
            {
                n = _nodeId.Count;
                _node.Add(id, n);
                _nodeId.Add(id);
                _out.Add([]);
            }

            return n;
        }

        private int Half(int u, int v, bool outer, int label)
        {
            int h = _from.Count;
            _from.Add(Node(u));
            _to.Add(Node(v));
            _outer.Add(outer);
            _label.Add(label);
            _edge.Add((u, v), h);
            _out[Node(u)].Add(h);
            return h;
        }

        private void AddBoundary(int u, int v)
        {
            if (_edge.ContainsKey((u, v)) || _edge.ContainsKey((v, u)))
            {
                throw new DecalDeriveException(ClipMessage, c.Decal.Key);
            }

            Half(u, v, false, int.MinValue);
            Half(v, u, true, int.MinValue);
            _ringArea2 += Cross2(_ox, _oy, w.U(u), w.V(u), w.U(v), w.V(v));
        }

        private void AddPiece(int u, int v, int s)
        {
            if (u == v)
            {
                return;
            }

            if (_edge.TryGetValue((u, v), out int h))
            {
                // 与已有边重合（分区线段沿叶边或另一段）：只补该侧的标签。
                if (_label[h] == int.MinValue && !_outer[h])
                {
                    _label[h] = pt.Left[s];
                }

                if (_edge.TryGetValue((v, u), out int r) && _label[r] == int.MinValue && !_outer[r])
                {
                    _label[r] = pt.Right[s];
                }

                return;
            }

            if (_edge.TryGetValue((v, u), out int back))
            {
                if (_label[back] == int.MinValue && !_outer[back])
                {
                    _label[back] = pt.Right[s];
                }

                return;
            }

            Half(u, v, false, pt.Left[s]);
            Half(v, u, false, pt.Right[s]);
        }

        private (double X, double Y) P(int node) => (w.U(_nodeId[node]), w.V(_nodeId[node]));

        private void Faces(Work t, bool flip, double windowArea)
        {
            // 每个点的出边按方向角逆时针排序（半平面 + 叉积，只用基本运算）。
            for (int n = 0; n < _out.Count; n++)
            {
                (double ox, double oy) = P(n);
                Collections.StableSort.Sort(_out[n], Comparer<int>.Create((a, b) =>
                {
                    (double ax, double ay) = P(_to[a]);
                    (double bx, double by) = P(_to[b]);
                    double dax = ax - ox, day = ay - oy, dbx = bx - ox, dby = by - oy;
                    int ha = day > 0 || (day == 0 && dax > 0) ? 0 : 1, hb = dby > 0 || (dby == 0 && dbx > 0) ? 0 : 1;
                    if (ha != hb)
                    {
                        return ha - hb;
                    }

                    double cr = (dax * dby) - (day * dbx);
                    return cr > 0 ? -1 : cr < 0 ? 1 : a.CompareTo(b);
                }));
            }

            var used = new bool[_from.Count];
            var face = new List<int>();
            double total = 0;
            for (int h0 = 0; h0 < _from.Count; h0++)
            {
                if (used[h0] || _outer[h0])
                {
                    continue;
                }

                face.Clear();
                int label = int.MinValue;
                int h = h0;
                int steps = 0;
                while (true)
                {
                    if (used[h] || _outer[h] || ++steps > _from.Count)
                    {
                        throw new DecalDeriveException(ClipMessage, c.Decal.Key);
                    }

                    used[h] = true;
                    face.Add(_nodeId[_from[h]]);
                    if (_label[h] != int.MinValue)
                    {
                        if (label != int.MinValue && label != _label[h])
                        {
                            throw new DecalDeriveException(ClipMessage, c.Decal.Key);
                        }

                        label = _label[h];
                    }

                    int v = _to[h];
                    List<int> outs = _out[v];
                    int twin = _edge[(_nodeId[_to[h]], _nodeId[_from[h]])];
                    int i = outs.IndexOf(twin);
                    h = outs[(i - 1 + outs.Count) % outs.Count];
                    if (h == h0)
                    {
                        break;
                    }
                }

                double a = 0;
                for (int i = 0; i < face.Count; i++)
                {
                    int p = face[i], q = face[(i + 1) % face.Count];
                    a += Cross2(_ox, _oy, w.U(p), w.V(p), w.U(q), w.V(q));
                }

                a /= 2;
                total += a;
                List<(int A, int B, int C)> tris = EarClip(face);
                if (label == int.MinValue)
                {
                    // 只由叶边围成的面（分区线段与叶边重合、或两交点焊成一点）：按面内一点（面积最大的耳的重心）判格。
                    double best = double.NegativeInfinity, px = 0, py = 0;
                    foreach ((int x, int y, int z) in tris)
                    {
                        double ar = Cross2(w.U(x), w.V(x), w.U(y), w.V(y), w.U(z), w.V(z));
                        if (ar > best)
                        {
                            (best, px, py) = (ar, (w.U(x) + w.U(y) + w.U(z)) / 3, (w.V(x) + w.V(y) + w.V(z)) / 3);
                        }
                    }

                    label = pt.Regions.Cell(px, py);
                }

                if (label >= 0)
                {
                    foreach ((int x, int y, int z) in tris)
                    {
                        Out(x, y, z, label, t.F, flip);
                    }
                }
            }

            // 各面须恰好铺满外圈：内部边两侧各算一次、互相抵消，面积和等于外圈面积。比的是外圈（窗口角 + 落在窗口边上的交点，用焊合后的实际坐标），
            // 不是窗口三角形本身：交点按 1e-7 mm 焊合（Weld），可能并到一个离叶边几纳米的已有点上，外圈因此与窗口差 位移 × 边长；
            // 在细长叶（高不到 1 µm）上这个差超过窗口面积的 1e-6，而面的划分并没有错。漏面、重面、面越出外圈仍照样拒绝。
            double expect = Math.Abs(windowArea) / 2, ring = _ringArea2 / 2;
            if (!(Math.Abs(total - ring) <= (1e-6 * expect) + 1e-14))
            {
                throw new DecalDeriveException(ClipMessage, c.Decal.Key);
            }
        }

        // 二维耳切（卡片平面，改自 Clay ear_clip：不丢共线点，避免与邻面形成 T 形接点；找不到耳时取面积最大的角）。
        private List<(int A, int B, int C)> EarClip(List<int> face)
        {
            var result = new List<(int, int, int)>(face.Count);
            var poly = new List<int>(face);
            var seen = new HashSet<int>();
            foreach (int id in poly)
            {
                if (!seen.Add(id))
                {
                    throw new DecalDeriveException(ClipMessage, c.Decal.Key);
                }
            }

            while (poly.Count > 3)
            {
                int n = poly.Count, best = -1;
                for (int pass = 0; pass < 2 && best < 0; pass++)
                {
                    for (int i = 0; i < n && best < 0; i++)
                    {
                        int a = poly[(i + n - 1) % n], b = poly[i], cc = poly[(i + 1) % n];
                        double ar = Cross2(w.U(a), w.V(a), w.U(b), w.V(b), w.U(cc), w.V(cc));
                        if (ar <= 1e-18)
                        {
                            continue;
                        }

                        bool clean = true;
                        for (int j = 0; j < n && clean; j++)
                        {
                            int q = poly[j];
                            if (q == a || q == b || q == cc)
                            {
                                continue;
                            }

                            double qx = w.U(q), qy = w.V(q);
                            double s0 = Cross2(w.U(a), w.V(a), w.U(b), w.V(b), qx, qy), s1 = Cross2(w.U(b), w.V(b), w.U(cc), w.V(cc), qx, qy), s2 = Cross2(w.U(cc), w.V(cc), w.U(a), w.V(a), qx, qy);
                            clean = pass == 0 ? !(s0 >= 0 && s1 >= 0 && s2 >= 0) : !(s0 > 0 && s1 > 0 && s2 > 0);
                        }

                        if (clean)
                        {
                            best = i;
                        }
                    }
                }

                if (best < 0)
                {
                    double most = double.NegativeInfinity;
                    for (int i = 0; i < n; i++)
                    {
                        int a = poly[(i + n - 1) % n], b = poly[i], cc = poly[(i + 1) % n];
                        double ar = Cross2(w.U(a), w.V(a), w.U(b), w.V(b), w.U(cc), w.V(cc));
                        if (ar > most)
                        {
                            (most, best) = (ar, i);
                        }
                    }
                }

                result.Add((poly[(best + n - 1) % n], poly[best], poly[(best + 1) % n]));
                poly.RemoveAt(best);
            }

            result.Add((poly[0], poly[1], poly[2]));
            return result;
        }

        private void Out(int a, int b, int cc, int label, int f, bool flip)
        {
            cover.Tri.Add(a);
            cover.Tri.Add(flip ? cc : b);
            cover.Tri.Add(flip ? b : cc);
            cover.Cell.Add(label);
            cover.Face.Add(f);
        }
    }
}
