using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Infill;

/// <summary>
/// 单方向直线填充的连接，照原版行为自写〔照 Lix
/// FillRectilinear.cpp：slice_region_by_vertical_lines、connect_segment_intersections_by_contours、traverse_graph_generate_polylines〕：
/// 每条线与外圈 O、内圈 C 的交点排成 OUTER_LOW (INNER_LOW INNER_HIGH)* OUTER_HIGH；每个交点沿所在环找前后最近的交点，按质量（Valid / TooLong / Invalid）游走成开放折线。自由端在 O 上，相连端在 C 上，连接段沿 ∂C。
/// 与原版的差异：不旋转，交点为精确交点一次取整（<see cref="LineClipper"/>）；同位置交点按（环，边）定序；C 的线段不落在任何 O 线段内时舍去该段（原版此时整区抛异常不出线）；
/// 左右两条线都可连时比较沿 C 的长度，差不超过 2 nm 视作相等、取前一条线（原版在旋转整数坐标里对称几何两侧长度逐位相等，严格小于才取后一条）。
/// "环正向是否朝 λ 增大"按交点所在边的 λ 走向判定，与环的存储走向无关。
/// </summary>
internal static partial class TraverseConnect
{
    private const int CancelEveryLines = 1024;
    private const long ScaledEpsilonNm = 100;

    /// <summary>左右连接长度视作相等的容差（D-T4）：精确交点逐个取整带来的差在 2 nm 以内。</summary>
    private const double TieToleranceNm = 2.0;

    private enum Link : byte
    {
        Horizontal,
        Up,
        Down,
    }

    private enum Quality : byte
    {
        Invalid,
        Valid,
        TooLong,
    }

    private sealed class Node
    {
        public int Ring;
        public RingPos Pos;
        public Point2 P;
        public bool Low;
        public bool Inner;

        /// <summary>沿环正向走时 λ 增大（原版 LOW 交点的"正向"）。</summary>
        public bool Fwd;

        public int Prev = -1;
        public int Next = -1;
        public Link PrevType;
        public Link NextType;
        public Quality PrevQ = Quality.Valid;
        public Quality NextQ = Quality.Valid;
        public bool UsedUp;
        public bool UsedRight;

        public bool OuterLow => Low && !Inner;

        public bool OuterHigh => !Low && !Inner;

        public bool HasLeftVertical => PrevType != Link.Horizontal;

        public bool HasRightVertical => NextType != Link.Horizontal;

        public int LeftHorizontal => PrevType == Link.Horizontal ? Prev : -1;

        public int RightHorizontal => NextType == Link.Horizontal ? Next : -1;

        public int VerticalUp => PrevType == Link.Up ? Prev : NextType == Link.Up ? Next : -1;

        public int VerticalDown => PrevType == Link.Down ? Prev : NextType == Link.Down ? Next : -1;

        public Quality VerticalUpQuality => PrevType == Link.Up ? PrevQ : NextQ;

        public Quality VerticalDownQuality => PrevType == Link.Down ? PrevQ : NextQ;

        public int VerticalOutside => Low ? VerticalDown : VerticalUp;

        public Quality VerticalOutsideQuality => Low ? VerticalDownQuality : VerticalUpQuality;

        /// <summary>竖向外侧链接是否走 prev 一侧。</summary>
        public bool VerticalOutsideViaPrev => Low ? PrevType == Link.Down : PrevType == Link.Up;
    }

    /// <summary>
    /// 一族线（<paramref name="levels"/> 按 λ 升序、相邻即相邻线）在外圈 <paramref name="outer"/>、内圈 <paramref name="inner"/> 上的连接结果。
    /// <paramref name="linkMaxNm"/> &gt; 0 时沿环长度超过它的链接为 TooLong（原版 `link_max_length`）；<paramref name="dontConnect"/> 时全部链接为 TooLong
    /// （原版 `dont_connect`）。路径以字典序较小的端点为起点存储。
    /// <paramref name="consistentBase"/> 非空时为层间一致的写法（zig-zag，原版 has_consistent_pattern）〔照 Lix FillRectilinear.cpp〕：
    /// 找起点时第 k 条线（<see cref="LineLevel.Index"/> − 基准为偶数正向、奇数反向）按交点次序正向或反向找第一个未用的外圈交点；连接只连下一条线、不回连前一条线。
    /// </summary>
    internal static List<Point2[]> Connect(
        IReadOnlyList<Point2[]> outer,
        IReadOnlyList<Point2[]> inner,
        in FillDirection dir,
        IReadOnlyList<LineLevel> levels,
        long linkMaxNm,
        bool dontConnect,
        CancellationToken ct,
        long? consistentBase = null)
    {
        var result = new List<Point2[]>();
        if (inner.Count == 0 || outer.Count == 0 || levels.Count == 0)
        {
            return result;
        }

        var rings = new List<Point2[]>(outer.Count + inner.Count);
        rings.AddRange(outer);
        rings.AddRange(inner);
        List<Node>[] lines = BuildLines(outer, inner, dir, levels, ct);
        ConnectByContours(lines, rings, linkMaxNm, dontConnect, ct);
        bool[]? backward = null;
        if (consistentBase is long cb)
        {
            backward = new bool[levels.Count];
            for (int i = 0; i < levels.Count; i++)
            {
                backward[i] = ((levels[i].Index - cb) & 1) != 0;
            }
        }

        Traverse(lines, rings, result, backward);
        for (int i = 0; i < result.Count; i++)
        {
            Point2[] path = result[i];
            if (path[^1].CompareTo(path[0]) < 0)
            {
                Array.Reverse(path);
            }
        }

        return result;
    }

    /// <summary>每条线的交点序列：O 的每段为 OUTER_LOW…OUTER_HIGH，其内按沿线次序插入 C 的各段。</summary>
    private static List<Node>[] BuildLines(IReadOnlyList<Point2[]> outer, IReadOnlyList<Point2[]> inner, in FillDirection dir, IReadOnlyList<LineLevel> levels, CancellationToken ct)
    {
        var position = new Dictionary<int, int>(levels.Count);
        for (int i = 0; i < levels.Count; i++)
        {
            position[levels[i].Index] = i;
        }

        var lines = new List<Node>[levels.Count];
        var outerSegs = new List<ClippedSegment>[levels.Count];
        var innerSegs = new List<ClippedSegment>[levels.Count];
        for (int i = 0; i < levels.Count; i++)
        {
            lines[i] = [];
            outerSegs[i] = [];
            innerSegs[i] = [];
        }

        foreach (ClippedSegment s in LineClipper.Clip(outer, dir, 0, levels, 0, ct))
        {
            outerSegs[position[s.Line]].Add(s);
        }

        foreach (ClippedSegment s in LineClipper.Clip(inner, dir, 0, levels, 0, ct))
        {
            innerSegs[position[s.Line]].Add(s);
        }

        int nOuter = outer.Count;
        for (int i = 0; i < levels.Count; i++)
        {
            List<Node> line = lines[i];
            List<ClippedSegment> inSegs = innerSegs[i];
            int k = 0;
            foreach (ClippedSegment o in outerSegs[i])
            {
                Int128 oa = dir.Mu(o.A);
                Int128 ob = dir.Mu(o.B);
                line.Add(MakeNode(outer, dir, o.FromA, 0, o.A, low: true, isInner: false));
                while (k < inSegs.Count && dir.Mu(inSegs[k].B) <= ob)
                {
                    ClippedSegment c = inSegs[k++];
                    if (dir.Mu(c.A) < oa)
                    {
                        continue; // D-T3：不在本 O 段内
                    }

                    line.Add(MakeNode(inner, dir, c.FromA, nOuter, c.A, low: true, isInner: true));
                    line.Add(MakeNode(inner, dir, c.FromB, nOuter, c.B, low: false, isInner: true));
                }

                line.Add(MakeNode(outer, dir, o.FromB, 0, o.B, low: false, isInner: false));
            }

            // 原版旋转系的沿线方向 y′ = −t（o = θ + π/2，区域转 −o〔照 Lix FillBase.cpp、FillRectilinear.cpp〕），μ = t·p 与之相反：
            // 交点改按 −μ 升序，LOW 为 μ 较大端，起链端与原版相同（原按 μ 升序等于原版的镜像）。
            line.Reverse();
            foreach (Node node in line)
            {
                node.Low = !node.Low;
            }
        }

        return lines;
    }

    private static Node MakeNode(IReadOnlyList<Point2[]> rings, in FillDirection dir, RingPos pos, int ringOffset, Point2 p, bool low, bool isInner)
    {
        Point2[] ring = rings[pos.Ring];
        int n = ring.Length;
        int e = pos.Edge;
        Int128 dl = 0;
        if (pos.TauNum != 0)
        {
            dl = dir.Lambda(ring[e + 1 == n ? 0 : e + 1]) - dir.Lambda(ring[e]);
        }
        else
        {
            // 交点在顶点上：取进入该顶点的边，λ 不变时继续向前找；仍无则取离开该顶点的边。
            for (int step = 1; step <= n && dl == 0; step++)
            {
                int a = ((e - step) % n + n) % n;
                int b = a + 1 == n ? 0 : a + 1;
                dl = dir.Lambda(ring[b]) - dir.Lambda(ring[a]);
            }
        }

        return new Node
        {
            Ring = ringOffset + pos.Ring,
            Pos = new RingPos(ringOffset + pos.Ring, pos.Edge, pos.TauNum, pos.TauDen),
            P = p,
            Low = low,
            Inner = isInner,
            Fwd = dl > 0,
        };
    }

    private static int EdgeDistance(int n, int e1, int e2, bool forward)
    {
        int d = forward ? e2 - e1 : e1 - e2;
        return d < 0 ? d + n : d;
    }

    private static double ForwardLength(Point2[] ring, Node a, Node b)
    {
        int n = ring.Length;
        int e1 = a.Pos.Edge;
        int e2 = b.Pos.Edge;
        double len = 0;
        Point2 prev = a.P;
        if (e1 != e2)
        {
            int v = e1;
            do
            {
                v = v + 1 == n ? 0 : v + 1;
                len += Dist(prev, ring[v]);
                prev = ring[v];
            }
            while (v != e2);
        }

        return len + Dist(prev, b.P);
    }

    private static double WalkLength(Point2[] ring, Node a, Node b, bool forward) => forward ? ForwardLength(ring, a, b) : ForwardLength(ring, b, a);

    private static double Dist(Point2 a, Point2 b)
    {
        double dx = b.X - (double)a.X;
        double dy = b.Y - (double)a.Y;
        return Math.Sqrt((dx * dx) + (dy * dy));
    }

    private static void Emit(List<Point2> output, Point2[] ring, Node a, Node b, bool forward)
    {
        int n = ring.Length;
        int e1 = a.Pos.Edge;
        int e2 = b.Pos.Edge;
        if (e1 != e2)
        {
            if (forward)
            {
                int v = e1;
                do
                {
                    v = v + 1 == n ? 0 : v + 1;
                    output.Add(ring[v]);
                }
                while (v != e2);
            }
            else
            {
                int v = e1;
                while (v != e2)
                {
                    output.Add(ring[v]);
                    v = v == 0 ? n - 1 : v - 1;
                }
            }
        }

        output.Add(b.P);
    }

    /// <summary>
    /// 交点之间的链接：前后最近交点（按沿环边数），候选为左邻线 / 右邻线上同环同类型的交点与本线上同环反类型的交点；
    /// 再定质量。
    /// </summary>
    private static void ConnectByContours(List<Node>[] lines, List<Point2[]> rings, long linkMaxNm, bool dontConnect, CancellationToken ct)
    {
        int counter = 0;
        for (int li = 0; li < lines.Length; li++)
        {
            if (++counter >= CancelEveryLines)
            {
                counter = 0;
                ct.ThrowIfCancellationRequested();
            }

            List<Node> il = lines[li];
            List<Node>? prevLine = li > 0 ? lines[li - 1] : null;
            List<Node>? nextLine = li + 1 < lines.Length ? lines[li + 1] : null;
            for (int i = 0; i < il.Count; i++)
            {
                Node x = il[i];
                Point2[] ring = rings[x.Ring];
                int n = ring.Length;
                bool fwd = x.Fwd;
                int iprev = -1;
                int dPrev = int.MaxValue;
                if (prevLine != null)
                {
                    for (int j = 0; j < prevLine.Count; j++)
                    {
                        Node y = prevLine[j];
                        if (y.Ring == x.Ring && y.Low == x.Low)
                        {
                            int d = EdgeDistance(n, y.Pos.Edge, x.Pos.Edge, fwd);
                            if (d < dPrev)
                            {
                                iprev = j;
                                dPrev = d;
                            }
                        }
                    }
                }

                int inext = -1;
                int dNext = int.MaxValue;
                if (nextLine != null)
                {
                    for (int j = 0; j < nextLine.Count; j++)
                    {
                        Node y = nextLine[j];
                        if (y.Ring == x.Ring && y.Low == x.Low)
                        {
                            int d = EdgeDistance(n, x.Pos.Edge, y.Pos.Edge, fwd);
                            if (d < dNext)
                            {
                                inext = j;
                                dNext = d;
                            }
                        }
                    }
                }

                bool samePrev = false;
                bool sameNext = false;
                for (int j = 0; j < il.Count; j++)
                {
                    Node y = il[j];
                    if (j == i || y.Ring != x.Ring || y.Low == x.Low)
                    {
                        continue;
                    }

                    int d = EdgeDistance(n, y.Pos.Edge, x.Pos.Edge, fwd);
                    if (d < dPrev)
                    {
                        iprev = j;
                        dPrev = d;
                        samePrev = true;
                    }

                    d = EdgeDistance(n, x.Pos.Edge, y.Pos.Edge, fwd);
                    if (d < dNext)
                    {
                        inext = j;
                        dNext = d;
                        sameNext = true;
                    }
                }

                x.Prev = iprev;
                x.PrevType = samePrev ? (iprev < i ? Link.Down : Link.Up) : Link.Horizontal;
                x.Next = inext;
                x.NextType = sameNext ? (inext < i ? Link.Down : Link.Up) : Link.Horizontal;

                // 竖向链接只跨过外圈交点；中间夹有内圈交点时不可走。
                if (samePrev && SkipsInner(il, i, iprev))
                {
                    x.PrevQ = Quality.Invalid;
                }

                if (sameNext && SkipsInner(il, i, inext))
                {
                    x.NextQ = Quality.Invalid;
                }

                // 前后都落在本线、且在同一侧：都不走。
                if (samePrev && sameNext && (iprev > i) == (inext > i))
                {
                    x.PrevQ = Quality.Invalid;
                    x.NextQ = Quality.Invalid;
                }

                if (dontConnect)
                {
                    if (x.PrevQ == Quality.Valid)
                    {
                        x.PrevQ = Quality.TooLong;
                    }

                    if (x.NextQ == Quality.Valid)
                    {
                        x.NextQ = Quality.TooLong;
                    }
                }
                else if (linkMaxNm > 0)
                {
                    if (x.PrevQ == Quality.Valid && iprev >= 0)
                    {
                        double len = samePrev
                            ? WalkLength(ring, il[iprev], x, fwd)
                            : HorizontalLength(rings, prevLine![iprev], x);
                        if (len > linkMaxNm)
                        {
                            x.PrevQ = Quality.TooLong;
                        }
                    }

                    if (x.NextQ == Quality.Valid && inext >= 0)
                    {
                        double len = sameNext
                            ? WalkLength(ring, x, il[inext], fwd)
                            : HorizontalLength(rings, x, nextLine![inext]);
                        if (len > linkMaxNm)
                        {
                            x.NextQ = Quality.TooLong;
                        }
                    }
                }
            }

            // 竖向 Invalid 对称。
            for (int i = 0; i < il.Count; i++)
            {
                Node x = il[i];
                if (x.HasLeftVertical && x.PrevQ == Quality.Invalid)
                {
                    il[x.Prev].PrevQ = Quality.Invalid;
                }

                if (x.HasRightVertical && x.NextQ == Quality.Invalid)
                {
                    il[x.Next].NextQ = Quality.Invalid;
                }
            }
        }
    }

    private static bool SkipsInner(List<Node> il, int a, int b)
    {
        int lo = Math.Min(a, b);
        int hi = Math.Max(a, b);
        for (int k = lo + 1; k < hi; k++)
        {
            if (il[k].Inner)
            {
                return true;
            }
        }

        return false;
    }

    private static double HorizontalLength(List<Point2[]> rings, Node a, Node b) => WalkLength(rings[a.Ring], a, b, a.Fwd);

    private static bool SideValid(List<Node>[] lines, int li, int i, bool right)
    {
        Node x = lines[li][i];
        if (right ? x.HasRightVertical : x.HasLeftVertical)
        {
            return false;
        }

        int j = right ? x.RightHorizontal : x.LeftHorizontal;
        if (j == -1)
        {
            return false;
        }

        List<Node> other = lines[right ? li + 1 : li - 1];
        Node y = other[j];
        if (other[y.Low ? j - 1 : j + 1].Inner)
        {
            return false; // 只走到对端竖段的端头，不走进竖段中间
        }

        if ((right ? x.NextQ : x.PrevQ) != Quality.Valid)
        {
            return false;
        }

        if (right ? x.UsedRight : y.UsedRight)
        {
            return false;
        }

        return !(y.Low ? y.UsedUp : other[j - 1].UsedUp);
    }

    private static void Traverse(List<Node>[] lines, List<Point2[]> rings, List<Point2[]> output, bool[]? backward)
    {
        // 没碰到 C 的竖段（OUTER_LOW 紧跟 OUTER_HIGH）不出线。
        foreach (List<Node> il in lines)
        {
            for (int i = 0; i + 1 < il.Count; i++)
            {
                if (il[i].OuterLow && il[i + 1].OuterHigh)
                {
                    il[i].UsedUp = true;
                }
            }
        }

        int li = 0;
        int ii = -1;
        List<Point2>? current = null;
        var pending = new List<List<Point2>>();
        while (true)
        {
            if (ii == -1)
            {
                bool found = false;
                for (int l2 = 0; l2 < lines.Length && !found; l2++)
                {
                    List<Node> vl = lines[l2];
                    bool reverse = backward is not null && backward[l2];
                    for (int t = 0; t < vl.Count; t++)
                    {
                        int i = reverse ? vl.Count - 1 - t : t;
                        Node s = vl[i];
                        if (s.Inner)
                        {
                            continue;
                        }

                        bool used = s.Low ? s.UsedUp : vl[i - 1].UsedUp;
                        if (!used)
                        {
                            li = l2;
                            ii = i;
                            found = true;
                            break;
                        }
                    }
                }

                if (!found)
                {
                    break;
                }

                current = [lines[li][ii].P];
                pending.Add(current);
            }

            List<Node> line = lines[li];
            Node it = line[ii];
            bool goingUp = it.Low;
            bool tryConnect = false;
            if (goingUp)
            {
                if (it.Inner)
                {
                    ii--;
                }

                do
                {
                    line[ii].UsedUp = true;
                    ii++;
                }
                while (!line[ii].OuterHigh);

                if (line[ii - 1].Inner)
                {
                    ii--;
                    tryConnect = true;
                }
            }
            else
            {
                if (it.Inner)
                {
                    it.UsedUp = true;
                }

                do
                {
                    ii--;
                    line[ii].UsedUp = true;
                }
                while (!line[ii].OuterLow);

                if (line[ii + 1].Inner)
                {
                    ii++;
                    tryConnect = true;
                }
            }

            if (tryConnect)
            {
                it = line[ii];
                int iPrev = it.LeftHorizontal;
                int iNext = it.RightHorizontal;
                bool prevValid = backward is null && li > 0 && SideValid(lines, li, ii, right: false); // 层间一致写法不回连前一条线
                bool nextValid = li + 1 < lines.Length && SideValid(lines, li, ii, right: true);
                if (iPrev != -1)
                {
                    lines[li - 1][iPrev].UsedRight = true;
                }

                if (iNext != -1)
                {
                    it.UsedRight = true;
                }

                if (prevValid || nextValid)
                {
                    bool takeNext = nextValid;
                    if (prevValid && nextValid)
                    {
                        double distPrev = HorizontalLength(rings, lines[li - 1][iPrev], it);
                        double distNext = HorizontalLength(rings, it, lines[li + 1][iNext]);
                        // 原版 dist_next < dist_prev，相等时取前一条线；原版在旋转后的整数坐标里求长，对称几何两侧逐位相等，
                        // 本库精确交点各自取整，两侧差 1～2 nm，视作相等〔照 Lix FillRectilinear.cpp〕。
                        takeNext = distNext < distPrev - TieToleranceNm;
                    }

                    Node target = takeNext ? lines[li + 1][iNext] : lines[li - 1][iPrev];
                    current!.Add(it.P);
                    Emit(current, rings[it.Ring], it, target, takeNext ? it.Fwd : !it.Fwd);
                    if (takeNext)
                    {
                        li++;
                        ii = iNext;
                    }
                    else
                    {
                        li--;
                        ii = iPrev;
                    }

                    continue;
                }

                int iVertical = it.VerticalOutside;
                Quality q = iVertical == -1 || line[iVertical + (goingUp ? 0 : -1)].UsedUp ? Quality.Invalid : it.VerticalOutsideQuality;
                if (q != Quality.Invalid)
                {
                    current!.Add(it.P);
                    if (q == Quality.Valid)
                    {
                        // 走 prev 一侧为逆着本交点的走向，走 next 一侧为顺着。
                        bool forward = it.VerticalOutsideViaPrev ? !it.Fwd : it.Fwd;
                        Emit(current, rings[it.Ring], it, line[iVertical], forward);
                    }
                    else
                    {
                        current = [line[iVertical].P];
                        pending.Add(current);
                    }

                    if (goingUp)
                    {
                        for (int i = ii; i < iVertical; i++)
                        {
                            line[i].UsedUp = true;
                        }
                    }
                    else
                    {
                        for (int i = iVertical; i < ii; i++)
                        {
                            line[i].UsedUp = true;
                        }
                    }

                    it.UsedRight = true;
                    line[goingUp ? ii + 1 : ii - 1].UsedRight = true;
                    ii = iVertical;
                    continue;
                }

                ii += goingUp ? 1 : -1;
            }

            current!.Add(line[ii].P);
            current = null;
            ii = -1;
        }

        foreach (List<Point2> pl in pending)
        {
            var pts = new List<Point2>(pl.Count);
            foreach (Point2 p in pl)
            {
                if (pts.Count == 0 || pts[^1] != p)
                {
                    pts.Add(p);
                }
            }

            if (pts.Count <= 1 ||
                (pts.Count == 2 && Math.Abs(pts[0].X - pts[1].X) < ScaledEpsilonNm && Math.Abs(pts[0].Y - pts[1].Y) < ScaledEpsilonNm))
            {
                continue;
            }

            output.Add([.. pts]);
        }
    }
}
