using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Walls.Seams;

namespace SlicerNet.Core.Infill;

/// <summary>
/// monotonic 的区域串链，照原版行为自写〔照 Lix FillRectilinear.cpp：pinch_contours_insert_phony_outer_intersections、chain_monotonic_regions、polylines_from_paths〕：
/// 交点与链接同 traverse（<see cref="BuildLines"/>、<see cref="ConnectByContours"/>）；被外圈夹断的内圈处插一对假外圈交点；
/// 从内圈起点生成单调区域，求左右邻接与两向长度，以蚁群法（std::mt19937_64 缺省种子，MSVC STL 的分布算法）定区域次序与翻转，再逐区域出线，自由端延到外圈。
/// 浮点运算照原版用 binary32；坐标不旋转，长度按世界坐标求（旋转不变，末位可能不同；100 nm 判据在世界系中）。
/// 调用方已在原版旋转系中出线时（GenerateSolid）以 <c>integerLengths</c> 调用：长度照原版取整数点 P，复现原版的取整残差。
/// </summary>
internal static partial class TraverseConnect
{
    /// <summary>std::mt19937_64 的缺省种子。</summary>
    private const ulong DefaultSeed = 5489;

    private const float AntEpsilon = 1e-4f;

    private const float UnscaleF = 1e-6f;

    private const int AntRounds = 25;
    private const int AntRoundsNoChangeExit = 8;
    private const int AntMaxAnts = 10;
    private const float AntEvaporation = 0.1f;
    private const float AntDiversification = 0.1f;
    private const float AntTakeBest = 0.9f;

    private sealed class Region
    {
        public int LeftLine;
        public int LeftLow;
        public int LeftHigh;
        public int RightLine;
        public int RightLow;
        public int RightHigh;

        /// <summary>从左线低端起的长度（求差后）。</summary>
        public float Len1;

        /// <summary>从左线高端起的长度（求差后）。</summary>
        public float Len2;

        /// <summary>线数为奇数：从低端起则止于右线高端。</summary>
        public bool Flips;

        public List<int> LeftN = [];
        public List<int> RightN = [];

        public float Length(bool flipped) => flipped ? Len2 : Len1;

        public int LeftPoint(bool flipped) => flipped ? LeftHigh : LeftLow;

        public int RightPoint(bool flipped) => flipped == Flips ? RightLow : RightHigh;
    }

    private struct Step
    {
        public int Region;
        public bool Flipped;

        /// <summary>到下一区域所走链接（照本步与下步的翻转）。原版另记两步都取反时的链接，只供未实现的 3-opt 用，此处不记。</summary>
        public int Next;
    }

    private struct Candidate
    {
        public int Region;
        public int Link;
        public float Probability;
        public bool Flipped;
    }

    /// <summary>
    /// monotonic / monotonicline 一族线的路径（打印次序即列表次序）。<paramref name="linkMaxNm"/>、<paramref name="dontConnect"/> 同 <see cref="Connect"/>；
    /// monotonicline 照原版以 dont_connect 调用（anchor_length_max = 0）。
    /// <paramref name="integerLengths"/>：两向长度与链接长度照原版取整数点 P（只在原版旋转系中出线时用）；否则取未取整位置。
    /// </summary>
    internal static List<Point2[]> ConnectMonotonic(
        IReadOnlyList<Point2[]> outer,
        IReadOnlyList<Point2[]> inner,
        in FillDirection dir,
        IReadOnlyList<LineLevel> levels,
        long linkMaxNm,
        bool dontConnect,
        CancellationToken ct,
        bool integerLengths = false)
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
        InsertPinchPairs(lines);
        ct.ThrowIfCancellationRequested();
        List<Region> regions = BuildRegions(lines);
        if (regions.Count == 0)
        {
            return result;
        }

        ct.ThrowIfCancellationRequested();
        LinkRegions(regions, lines, rings, integerLengths);
        ct.ThrowIfCancellationRequested();
        List<Step> path = new AntChain(regions, lines, rings, integerLengths).Run(ct);
        ct.ThrowIfCancellationRequested();
        EmitPath(path, regions, lines, rings, result);
        ct.ThrowIfCancellationRequested();
        return result;
    }

    private static bool IsInnerLow(Node n) => n.Inner && n.Low;

    private static bool IsInnerHigh(Node n) => n.Inner && !n.Low;

    // ---- 夹断处的假外圈交点 ----

    /// <summary>
    /// 同一 O 段内 INNER_HIGH 紧跟 INNER_LOW、而两者不经内圈竖向链接相连（外圈从两侧夹断内圈）时，在两者中点插入一对假 OUTER_HIGH / OUTER_LOW，
    /// 并改写本线竖向链接与左右邻线横向链接的下标。照原版从第 1 条线起（第 0 条线不处理）。
    /// </summary>
    private static void InsertPinchPairs(List<Node>[] lines)
    {
        var after = new List<int>();
        for (int li = 1; li < lines.Length; li++)
        {
            List<Node> il = lines[li];
            if (il.Count == 0)
            {
                continue;
            }

            after.Clear();
            int last = il.Count - 1;
            int k = 1;
            while (k < last)
            {
                if (il[k].OuterHigh)
                {
                    k += 2; // OUTER_HIGH 后必为 OUTER_LOW
                    continue;
                }

                int hi = k + 1;
                int lo2 = k + 2;
                k = lo2;
                if (IsInnerLow(il[lo2]) && il[lo2].VerticalDown + 1 != il[hi].VerticalUp)
                {
                    after.Add(hi);
                }
            }

            if (after.Count == 0)
            {
                continue;
            }

            var map = new int[il.Count];
            var rebuilt = new List<Node>(il.Count + (2 * after.Count));
            int src = 0;
            foreach (int h in after)
            {
                for (; src <= h; src++)
                {
                    map[src] = rebuilt.Count;
                    rebuilt.Add(il[src]);
                }

                Point2 a = rebuilt[^1].P;
                Point2 b = il[src].P;
                var mid = new Point2((a.X + b.X) / 2, (a.Y + b.Y) / 2); // 世界系逐分量取中点，与原版差 ≤ 1 nm
                rebuilt.Add(Phony(mid, low: false));
                rebuilt.Add(Phony(mid, low: true));
            }

            for (; src < il.Count; src++)
            {
                map[src] = rebuilt.Count;
                rebuilt.Add(il[src]);
            }

            foreach (Node x in rebuilt)
            {
                if (x.HasLeftVertical)
                {
                    x.Prev = map[x.Prev];
                }

                if (x.HasRightVertical)
                {
                    x.Next = map[x.Next];
                }
            }

            foreach (Node x in lines[li - 1])
            {
                if (x.RightHorizontal != -1)
                {
                    x.Next = map[x.Next];
                }
            }

            if (li + 1 < lines.Length)
            {
                foreach (Node x in lines[li + 1])
                {
                    if (x.LeftHorizontal != -1)
                    {
                        x.Prev = map[x.Prev];
                    }
                }
            }

            lines[li] = rebuilt;
        }
    }

    private static Node Phony(Point2 p, bool low) => new()
    {
        Ring = -1,
        Pos = new RingPos(-1, 0, 0, 1),
        P = p,
        Low = low,
        Inner = false,
    };

    // ---- 竖向游程与重叠 ----

    /// <summary>从 INNER_LOW 起到本 O 段末的 INNER_HIGH，再沿有效的竖向向上链接接续（原版 end_of_vertical_run）。</summary>
    private static int EndOfRun(List<Node> il, int start)
    {
        int end = EndOfRunRaw(il, start);
        while (true)
        {
            Node e = il[end];
            int up = e.VerticalUp;
            if (up == -1 || e.VerticalUpQuality != Quality.Valid)
            {
                return end;
            }

            end = EndOfRunRaw(il, up);
        }
    }

    private static int EndOfRunRaw(List<Node> il, int start)
    {
        int it = start;
        do
        {
            it++;
        }
        while (!il[it].OuterHigh);

        return il[it - 1].Inner ? it - 1 : it;
    }

    /// <summary>含该交点的竖向游程的最低 INNER_LOW（跨内圈段与有效竖向链接，原版 vertical_run_bottom）。</summary>
    private static int RunBottom(List<Node> il, int start)
    {
        int it = start;
        while (true)
        {
            while (!IsInnerLow(il[it]))
            {
                it--;
            }

            if (IsInnerHigh(il[it - 1]))
            {
                it--;
                continue;
            }

            Node x = il[it];
            int down = x.VerticalDown;
            if (down == -1 || x.VerticalDownQuality != Quality.Valid)
            {
                return it;
            }

            it = down;
        }
    }

    /// <summary>含该交点的竖向游程的最高 INNER_HIGH（原版 vertical_run_top）。</summary>
    private static int RunTop(List<Node> il, int start)
    {
        int it = start;
        while (true)
        {
            while (!IsInnerHigh(il[it]))
            {
                it++;
            }

            if (IsInnerLow(il[it + 1]))
            {
                it++;
                continue;
            }

            Node x = il[it];
            int up = x.VerticalUp;
            if (up == -1 || x.VerticalUpQuality != Quality.Valid)
            {
                return it;
            }

            it = up;
        }
    }

    /// <summary>
    /// 游程 [start, end] 在邻线（<paramref name="right"/> 为右邻线）上横向重叠的范围：自下而上第一个带横向链接的内圈交点所指游程的底，
    /// 与自上而下第一个所指游程的顶（原版 left_overlap / right_overlap）；无重叠时为 (−1, −1)。
    /// </summary>
    private static (int Low, int High) Overlap(List<Node> self, int start, int end, List<Node> other, bool right)
    {
        int bottom = -1;
        int it = start;
        while (true)
        {
            Node x = self[it];
            if (x.Inner)
            {
                int h = right ? x.RightHorizontal : x.LeftHorizontal;
                if (h != -1)
                {
                    bottom = h;
                    break;
                }

                if (it == end)
                {
                    break;
                }
            }

            if (!IsInnerHigh(x))
            {
                it++;
            }
            else if (IsInnerLow(self[it + 1]))
            {
                it++;
            }
            else
            {
                int up = x.VerticalUp;
                if (up == -1 || x.VerticalUpQuality != Quality.Valid)
                {
                    break;
                }

                it = up;
            }
        }

        if (bottom == -1)
        {
            return (-1, -1);
        }

        int top = -1;
        it = end;
        while (true)
        {
            Node x = self[it];
            if (x.Inner)
            {
                int h = right ? x.RightHorizontal : x.LeftHorizontal;
                if (h != -1)
                {
                    top = h;
                    break;
                }

                if (it == start)
                {
                    break;
                }
            }

            if (!IsInnerLow(x))
            {
                it--;
            }
            else if (IsInnerHigh(self[it - 1]))
            {
                it--;
            }
            else
            {
                int down = x.VerticalDown;
                if (down == -1 || x.VerticalDownQuality != Quality.Valid)
                {
                    break;
                }

                it = down;
            }
        }

        // 自下而上找到时自上而下也应找到（同一游程）；原版只断言，此处找不到按无重叠处理。
        return top == -1 ? (-1, -1) : (RunBottom(other, bottom), RunTop(other, top));
    }

    // ---- 单调区域 ----

    /// <summary>
    /// 从左到右、每线自下而上，取未用的 INNER_LOW 作区域左边界（游程至 <see cref="EndOfRun"/>）；右邻线上只与它重叠、且只被它重叠的唯一游程
    /// 并入区域，直到不满足为止（原版 generate_montonous_regions）。
    /// </summary>
    private static List<Region> BuildRegions(List<Node>[] lines)
    {
        var regions = new List<Region>();
        for (int seed = 0; seed < lines.Length; seed++)
        {
            List<Node> vs = lines[seed];
            for (int i = 1; i + 1 < vs.Count;)
            {
                while (i < vs.Count && !IsInnerLow(vs[i]))
                {
                    i++;
                }

                if (i == vs.Count)
                {
                    break;
                }

                int start = i;
                int end = EndOfRun(vs, start);
                if (!vs[start].UsedUp)
                {
                    var r = new Region { LeftLine = seed, LeftLow = start, LeftHigh = end, RightLine = seed, RightLow = start, RightHigh = end };
                    vs[start].UsedUp = true;
                    int count = 1;
                    (int Low, int High) left = (start, end);
                    for (int lv = seed + 1; lv < lines.Length; lv++)
                    {
                        List<Node> vl = lines[lv - 1];
                        List<Node> vr = lines[lv];
                        (int Low, int High) right = Overlap(vl, left.Low, left.High, vr, right: true);
                        if (right.Low == -1 || RunTop(vr, right.Low) != right.High)
                        {
                            break; // 右侧无邻段，或与右侧多段重叠
                        }

                        if (Overlap(vr, right.Low, right.High, vl, right: false) != left)
                        {
                            break; // 右段还与左侧其他段重叠
                        }

                        r.RightLine = lv;
                        r.RightLow = right.Low;
                        r.RightHigh = right.High;
                        vr[right.Low].UsedUp = true;
                        count++;
                        left = right;
                    }

                    r.Flips = (count & 1) != 0;
                    regions.Add(r);
                }

                i = end + 1;
            }
        }

        return regions;
    }

    private static void LinkRegions(List<Region> regions, List<Node>[] lines, List<Point2[]> rings, bool integerLengths)
    {
        var byLeft = new Dictionary<(int Line, int Index), int>(regions.Count);
        var byRight = new Dictionary<(int Line, int Index), int>(regions.Count);
        for (int ri = 0; ri < regions.Count; ri++)
        {
            Region r = regions[ri];
            byLeft.TryAdd((r.LeftLine, r.LeftLow), ri);
            byRight.TryAdd((r.RightLine, r.RightLow), ri);
        }

        for (int ri = 0; ri < regions.Count; ri++)
        {
            Region r = regions[ri];
            if (r.LeftLine > 0)
            {
                List<Node> vl = lines[r.LeftLine - 1];
                (int b, int e) = Overlap(lines[r.LeftLine], r.LeftLow, r.LeftHigh, vl, right: false);
                while (b != -1)
                {
                    // 原版此处断言对端必为某区域的右边界；找不到时不加（原版 Release 下为未定义行为）。
                    if (byRight.TryGetValue((r.LeftLine - 1, b), out int q))
                    {
                        regions[q].RightN.Add(ri);
                    }

                    int nx = RunTop(vl, b);
                    if (nx == e)
                    {
                        break;
                    }

                    while (!IsInnerLow(vl[nx]))
                    {
                        nx++;
                    }

                    b = nx;
                }
            }

            if (r.RightLine + 1 < lines.Length)
            {
                List<Node> vr = lines[r.RightLine + 1];
                (int b, int e) = Overlap(lines[r.RightLine], r.RightLow, r.RightHigh, vr, right: true);
                while (b != -1)
                {
                    if (byLeft.TryGetValue((r.RightLine + 1, b), out int q))
                    {
                        regions[q].LeftN.Add(ri);
                    }

                    int nx = RunTop(vr, b);
                    if (nx == e)
                    {
                        break;
                    }

                    while (!IsInnerLow(vr[nx]))
                    {
                        nx++;
                    }

                    b = nx;
                }
            }
        }

        // 一侧记了邻接、另一侧没记时补齐（原版先排序，再按有序插入补齐）。
        foreach (Region r in regions)
        {
            StableSort.Sort(r.LeftN);
            StableSort.Sort(r.RightN);
        }

        for (int ri = 0; ri < regions.Count; ri++)
        {
            Region r = regions[ri];
            foreach (int q in r.LeftN)
            {
                InsertSorted(regions[q].RightN, ri);
            }

            foreach (int q in r.RightN)
            {
                InsertSorted(regions[q].LeftN, ri);
            }
        }

        foreach (Region r in regions)
        {
            float l1 = PathLength(r, false, lines, rings, integerLengths);
            float l2 = PathLength(r, true, lines, rings, integerLengths);
            if (l1 > l2)
            {
                r.Len1 = l1 - l2;
                r.Len2 = 0;
            }
            else
            {
                r.Len1 = 0;
                r.Len2 = l2 - l1;
            }
        }
    }

    private static void InsertSorted(List<int> list, int value)
    {
        int at = list.BinarySearch(value);
        if (at < 0)
        {
            list.Insert(~at, value);
        }
    }

    /// <summary>
    /// 区域按给定起端走完的长度（mm，binary32）：区内相连处计沿环长度的一半，断开处计到下一条线外圈起点的直线距离（原版 montonous_region_path_length）。
    /// <paramref name="integerLengths"/> 时照原版：端点取整数点 P，沿环长度为 binary64 逐段累加（segment_length），断开处直线距离先把两点坐标转 binary32 再相减（Vec2f）。
    /// </summary>
    private static float PathLength(Region r, bool flipped, List<Node>[] lines, List<Point2[]> rings, bool integerLengths)
    {
        int ii = r.LeftPoint(flipped);
        int li = r.LeftLine;
        float total = 0;
        bool jump = false;
        (double X, double Y) last = default;
        while (true)
        {
            List<Node> vl = lines[li];
            int it = ii;
            bool goingUp = vl[it].Low;
            if (jump)
            {
                Node start = vl[goingUp ? it - 1 : it + 1];
                total += integerLengths ? DistF32(last, (start.P.X, start.P.Y)) : DistF(last, ExactPoint(start, rings));
            }

            int iright = vl[it].RightHorizontal;
            it = WalkRun(vl, it, goingUp, ref iright);
            if (li == r.RightLine)
            {
                break;
            }

            int inext = vl[it].RightHorizontal;
            List<Node> vr = lines[li + 1];
            ii = goingUp ? RunTop(vr, iright) : RunBottom(vr, iright);
            if (inext == ii && vl[it].NextQ == Quality.Valid)
            {
                total += 0.5f * (float)(integerLengths ? HorizontalLength(rings, vl[it], vr[ii]) : ExactHorizontalLength(rings, vl[it], vr[ii]));
                jump = false;
            }
            else
            {
                Node end = vl[goingUp ? it + 1 : it - 1];
                last = integerLengths ? (end.P.X, end.P.Y) : ExactPoint(end, rings);
                jump = true;
            }

            li++;
        }

        return total * UnscaleF;
    }

    /// <summary>
    /// 从游程一端走到另一端（沿有效竖向链接接续），返回止点；<paramref name="iright"/> 照原版取右侧横向链接（向上取最大，向下取最后遇到的）。
    /// </summary>
    private static int WalkRun(List<Node> vl, int it, bool goingUp, ref int iright)
    {
        if (goingUp)
        {
            while (true)
            {
                do
                {
                    it++;
                    iright = Math.Max(iright, vl[it].RightHorizontal);
                }
                while (!(IsInnerHigh(vl[it]) && vl[it + 1].OuterHigh));

                int up = vl[it].VerticalUp;
                if (up == -1 || vl[it].VerticalUpQuality != Quality.Valid)
                {
                    return it;
                }

                it = up;
            }
        }

        while (true)
        {
            do
            {
                it--;
                int r = vl[it].RightHorizontal;
                if (r != -1)
                {
                    iright = r;
                }
            }
            while (!(IsInnerLow(vl[it]) && vl[it - 1].OuterLow));

            int down = vl[it].VerticalDown;
            if (down == -1 || vl[it].VerticalDownQuality != Quality.Valid)
            {
                return it;
            }

            it = down;
        }
    }

    private static float DistF((double X, double Y) a, (double X, double Y) b)
    {
        float dx = (float)(b.X - a.X);
        float dy = (float)(b.Y - a.Y);
        return MathF.Sqrt((dx * dx) + (dy * dy));
    }

    private static float DistF32((double X, double Y) a, (double X, double Y) b)
    {
        float dx = (float)b.X - (float)a.X;
        float dy = (float)b.Y - (float)a.Y;
        return MathF.Sqrt((dx * dx) + (dy * dy));
    }

    /// <summary>
    /// 交点的未取整位置（binary64，按边参数 τ 在所在边上插值；假交点取其坐标）。长度只用于比较两向与候选，用未取整位置使几何对称的区域两向长度相等
    /// （取整后的整数点会在对称件上造成末位差）。
    /// </summary>
    private static (double X, double Y) ExactPoint(Node x, List<Point2[]> rings)
    {
        if (x.Ring < 0 || x.Pos.TauNum == 0)
        {
            return (x.P.X, x.P.Y);
        }

        Point2[] ring = rings[x.Ring];
        Point2 a = ring[x.Pos.Edge];
        Point2 b = ring[x.Pos.Edge + 1 == ring.Length ? 0 : x.Pos.Edge + 1];
        double t = (double)x.Pos.TauNum / (double)x.Pos.TauDen;
        return (a.X + (t * ((double)b.X - a.X)), a.Y + (t * ((double)b.Y - a.Y)));
    }

    /// <summary>同 <see cref="HorizontalLength"/>，端点取未取整位置。</summary>
    private static double ExactHorizontalLength(List<Point2[]> rings, Node a, Node b)
    {
        Point2[] ring = rings[a.Ring];
        if (!a.Fwd)
        {
            (a, b) = (b, a);
        }

        int n = ring.Length;
        int e1 = a.Pos.Edge;
        int e2 = b.Pos.Edge;
        double len = 0;
        (double X, double Y) prev = ExactPoint(a, rings);
        if (e1 != e2)
        {
            int v = e1;
            do
            {
                v = v + 1 == n ? 0 : v + 1;
                len += Hypot(prev, (ring[v].X, ring[v].Y));
                prev = (ring[v].X, ring[v].Y);
            }
            while (v != e2);
        }

        return len + Hypot(prev, ExactPoint(b, rings));
    }

    private static double Hypot((double X, double Y) a, (double X, double Y) b)
    {
        double dx = b.X - a.X;
        double dy = b.Y - a.Y;
        return Math.Sqrt((dx * dx) + (dy * dy));
    }

    // ---- 蚁群串链 ----

    /// <summary>
    /// 区域次序与翻转（原版 chain_monotonic_regions）：先贪心走一遍定初始信息素 0.1 / 长度；再 25 轮（连续 8 轮无改进即停）、每轮 min(区域数, 10) 只蚂蚁，
    /// 每只从无左邻的队列中随机取起点与翻转，按 0.9 概率取最优候选、否则按概率抽取，取最短者。链接长度一律取两端点直线距离
    /// （原版沿环长度的分支条件写作 from.right + 1 == from.left，恒不成立）。
    /// </summary>
    private sealed class AntChain
    {
        private readonly List<Region> _regions;
        private readonly List<Node>[] _lines;
        private readonly List<Point2[]> _rings;
        private readonly bool _integerLengths;
        private readonly Dictionary<long, int> _index = [];
        private readonly List<float> _length = [];
        private readonly List<float> _visibility = [];
        private readonly List<float> _pheromone = [];
        private readonly MersenneTwister64 _rng = new(DefaultSeed);
        private float _initial = 0.5f;

        public AntChain(List<Region> regions, List<Node>[] lines, List<Point2[]> rings, bool integerLengths)
        {
            _regions = regions;
            _lines = lines;
            _rings = rings;
            _integerLengths = integerLengths;
        }

        private (double X, double Y) End(Node x) => _integerLengths ? (x.P.X, x.P.Y) : ExactPoint(x, _rings);

        private int Link(int from, bool fromFlipped, int to, bool toFlipped)
        {
            long n2 = 2L * _regions.Count;
            long key = (((2L * from) + (fromFlipped ? 1 : 0)) * n2) + (2L * to) + (toFlipped ? 1 : 0);
            if (_index.TryGetValue(key, out int id))
            {
                return id;
            }

            Region a = _regions[from];
            Region b = _regions[to];
            float len = DistF(End(_lines[a.RightLine][a.RightPoint(fromFlipped)]), End(_lines[b.LeftLine][b.LeftPoint(toFlipped)])) * UnscaleF;
            id = _length.Count;
            _length.Add(len);
            _visibility.Add(1f / (len + AntEpsilon));
            _pheromone.Add(_initial);
            _index.Add(key, id);
            return id;
        }

        private float Probability(int link)
        {
            float v = _visibility[link];
            return _pheromone[link] * (v * v); // pow(pheromone, 1) · pow(visibility, 2)
        }

        public List<Step> Run(CancellationToken ct)
        {
            int n = _regions.Count;
            var unprocessedInit = new int[n];
            var queueInit = new List<int>();
            for (int i = 0; i < n; i++)
            {
                unprocessedInit[i] = 1 + _regions[i].LeftN.Count;
                if (_regions[i].LeftN.Count == 0)
                {
                    queueInit.Add(i);
                }
            }

            if (queueInit.Count == 0)
            {
                return []; // 原版不会出现（最左的区域没有左邻）
            }

            Greedy(unprocessedInit, queueInit);

            var path = new List<Step>(n);
            var best = new List<Step>(n);
            float bestLength = float.MaxValue;
            var candidates = new List<Candidate>();
            int ants = Math.Min(n, AntMaxAnts);
            float rngMax = ToFloat(ulong.MaxValue);
            int noChange = 0;
            for (int round = 0; round < AntRounds && noChange < AntRoundsNoChangeExit; round++)
            {
                ct.ThrowIfCancellationRequested();
                bool improved = false;
                for (int ant = 0; ant < ants; ant++)
                {
                    ct.ThrowIfCancellationRequested();
                    path.Clear();
                    var queue = new List<int>(queueInit);
                    var unprocessed = (int[])unprocessedInit.Clone();
                    int first = UniformInt(queue.Count);
                    path.Add(new Step { Region = queue[first], Flipped = _rng.Next() > ulong.MaxValue / 2, Next = -1 });
                    queue[first] = queue[^1];
                    queue.RemoveAt(queue.Count - 1);
                    unprocessed[path[^1].Region]--;
                    while (queue.Count > 0 || _regions[path[^1].Region].RightN.Count > 0)
                    {
                        int cur = path[^1].Region;
                        bool dir = path[^1].Flipped;
                        candidates.Clear();
                        foreach (int next in _regions[cur].RightN)
                        {
                            if (--unprocessed[next] == 1)
                            {
                                AddCandidates(candidates, cur, dir, next);
                            }
                        }

                        int direct = candidates.Count;
                        if (direct == 0)
                        {
                            foreach (int next in queue)
                            {
                                AddCandidates(candidates, cur, dir, next);
                            }
                        }

                        if (candidates.Count == 0)
                        {
                            break; // 原版不会出现（右邻必依赖本区域）
                        }

                        int take;
                        float dice = ToFloat(_rng.Next()) / rngMax;
                        if (dice < AntTakeBest)
                        {
                            take = 0;
                            for (int c = 1; c < candidates.Count; c++)
                            {
                                if (candidates[take].Probability < candidates[c].Probability)
                                {
                                    take = c;
                                }
                            }
                        }
                        else
                        {
                            float total = 0f;
                            foreach (Candidate c in candidates)
                            {
                                total += c.Probability;
                            }

                            float threshold = ToFloat(_rng.Next()) * total / rngMax;
                            take = candidates.Count - 1;
                            for (int c = 0; c < candidates.Count; c++)
                            {
                                threshold -= candidates[c].Probability;
                                if (threshold <= 0)
                                {
                                    take = c;
                                    break;
                                }
                            }
                        }

                        Candidate chosen = candidates[take];
                        for (int c = 0; c < direct; c++)
                        {
                            int r = candidates[c].Region;
                            if ((queue.Count == 0 || r != queue[^1]) && r != chosen.Region)
                            {
                                queue.Add(r);
                            }
                        }

                        if (take >= direct)
                        {
                            int at = queue.IndexOf(chosen.Region);
                            queue[at] = queue[^1];
                            queue.RemoveAt(queue.Count - 1);
                        }

                        Step prev = path[^1];
                        prev.Next = chosen.Link;
                        path[^1] = prev;
                        path.Add(new Step { Region = chosen.Region, Flipped = chosen.Flipped, Next = -1 });
                        unprocessed[chosen.Region] = 0;
                        _pheromone[chosen.Link] = ((1f - AntDiversification) * _pheromone[chosen.Link]) + (AntDiversification * _initial);
                    }

                    float length = PathLength(path);
                    if (length < bestLength)
                    {
                        bestLength = length;
                        (best, path) = (path, best);
                        if (length == 0)
                        {
                            return best;
                        }

                        improved = true;
                    }
                }

                // 照原版用 path（改进时为换出的上一最优，否则为最后一只蚂蚁的路径）上的链接加强信息素。
                float cost = bestLength + AntEpsilon;
                for (int i = 0; i + 1 < path.Count; i++)
                {
                    int link = path[i].Next;
                    _pheromone[link] = ((1f - AntEvaporation) * _pheromone[link]) + (AntEvaporation / cost);
                }

                noChange = improved ? 0 : noChange + 1;
            }

            return best;
        }

        private void AddCandidates(List<Candidate> candidates, int cur, bool dir, int next)
        {
            int a = Link(cur, dir, next, false);
            int b = Link(cur, dir, next, true);
            candidates.Add(new Candidate { Region = next, Link = a, Probability = Probability(a), Flipped = false });
            candidates.Add(new Candidate { Region = next, Link = b, Probability = Probability(b), Flipped = true });
        }

        private float PathLength(List<Step> path)
        {
            float l = _regions[path[^1].Region].Length(path[^1].Flipped);
            for (int i = 0; i + 1 < path.Count; i++)
            {
                Step s = path[i];
                Step t = path[i + 1];
                l = l + _regions[s.Region].Length(s.Flipped) + _length[Link(s.Region, s.Flipped, t.Region, t.Flipped)];
            }

            return l;
        }

        /// <summary>贪心路径：每步取可见度最大的已满足依赖的右邻（无则取队列），总长定初始信息素 0.1 / 总长。</summary>
        private void Greedy(int[] unprocessedInit, List<int> queueInit)
        {
            var queue = new List<int>(queueInit);
            var unprocessed = (int[])unprocessedInit.Clone();
            int cur = queue[^1];
            bool dir = false;
            queue.RemoveAt(queue.Count - 1);
            unprocessed[cur]--;
            float total = _regions[cur].Length(false);
            while (queue.Count > 0 || _regions[cur].RightN.Count > 0)
            {
                int pick = -1;
                bool pickFlipped = false;
                float best = 0;
                foreach (int next in _regions[cur].RightN)
                {
                    if (unprocessed[next] == 2)
                    {
                        Consider(cur, dir, next, ref pick, ref pickFlipped, ref best);
                    }
                }

                bool fromQueue = best == 0;
                if (fromQueue)
                {
                    foreach (int next in queue)
                    {
                        Consider(cur, dir, next, ref pick, ref pickFlipped, ref best);
                    }
                }

                foreach (int next in _regions[cur].RightN)
                {
                    if (--unprocessed[next] == 1 && pick != next)
                    {
                        queue.Add(next);
                    }
                }

                if (pick == -1)
                {
                    break; // 原版不会出现
                }

                if (fromQueue)
                {
                    int at = queue.IndexOf(pick);
                    queue[at] = queue[^1];
                    queue.RemoveAt(queue.Count - 1);
                }

                total += _regions[pick].Length(pickFlipped) + _length[Link(cur, dir, pick, pickFlipped)];
                cur = pick;
                dir = pickFlipped;
                unprocessed[pick] = 0;
            }

            _initial = 0.1f / total;
            for (int i = 0; i < _pheromone.Count; i++)
            {
                _pheromone[i] = _initial;
            }
        }

        private void Consider(int cur, bool dir, int next, ref int pick, ref bool pickFlipped, ref float best)
        {
            int a = Link(cur, dir, next, false);
            int b = Link(cur, dir, next, true);
            if (_visibility[a] > best)
            {
                pick = next;
                pickFlipped = false;
                best = _visibility[a];
            }

            if (_visibility[b] > best)
            {
                pick = next;
                pickFlipped = true;
                best = _visibility[b];
            }
        }

        /// <summary>
        /// std::uniform_int_distribution&lt;int&gt;(0, n − 1) 配 mt19937_64，照比对基准官方 2.4.1 / Lix 的 Windows 构建（MSVC STL <c>_Rng_from_urng_v2</c>，
        /// Lemire 乘法法）：每次至少取一个数 x（n = 1 时也取），积 x·n 取 128 位，低 64 位小于 (2^64 − n) mod n 时重取，返回高 64 位。
        /// 原照 libc++（n = 1 时不取数，取低位后拒绝），单区域时首只蚂蚁的翻转随之差一个数，单调线的走向整体相反。
        /// </summary>
        private int UniformInt(int n)
        {
            ulong index = (ulong)n;
            ulong high = Math.BigMul(_rng.Next(), index, out ulong low);
            if (low < index)
            {
                ulong threshold = (0UL - index) % index;
                while (low < threshold)
                {
                    high = Math.BigMul(_rng.Next(), index, out low);
                }
            }

            return (int)high;
        }
    }

    private static float ToFloat(ulong v)
    {
        if (v < (1UL << 24))
        {
            return v;
        }

        int shift = 64 - BitOperations.LeadingZeroCount(v) - 24;
        ulong m = v >> shift;
        ulong rem = v & ((1UL << shift) - 1);
        ulong half = 1UL << (shift - 1);
        if (rem > half || (rem == half && (m & 1) != 0))
        {
            m++;
        }

        return MathF.ScaleB(m, shift);
    }

    // ---- 出线 ----

    /// <summary>
    /// 按串链次序逐区域出线（原版 polylines_from_paths）：区内相邻线在有效横向链接处沿 ∂C 相连，否则断开；前后区域在相邻线上且有有效横向链接时相连。
    /// 新路径的起点与断开处的末点取所在 O 段的外圈交点（自由端延到外圈）。收尾去重复点，近零长度的两点路径删去，首点与前一路径末点相距 &lt; 100 nm 时并入前一路径。
    /// </summary>
    private static void EmitPath(List<Step> path, List<Region> regions, List<Node>[] lines, List<Point2[]> rings, List<Point2[]> output)
    {
        var done = new List<List<Point2>>();
        List<Point2>? current = null;

        void Finish()
        {
            var pts = new List<Point2>(current!.Count);
            foreach (Point2 p in current)
            {
                if (pts.Count == 0 || pts[^1] != p)
                {
                    pts.Add(p);
                }
            }

            current = null;
            if (pts.Count <= 1 ||
                (pts.Count == 2 && Math.Abs(pts[0].X - pts[1].X) < ScaledEpsilonNm && Math.Abs(pts[0].Y - pts[1].Y) < ScaledEpsilonNm))
            {
                return;
            }

            if (done.Count > 0)
            {
                List<Point2> prev = done[^1];
                Point2 a = prev[^1];
                Point2 b = pts[0];
                if (Math.Abs(b.X - a.X) < ScaledEpsilonNm && Math.Abs(b.Y - a.Y) < ScaledEpsilonNm)
                {
                    prev[^1] = new Point2((a.X + b.X) / 2, (a.Y + b.Y) / 2);
                    for (int k = 1; k < pts.Count; k++)
                    {
                        prev.Add(pts[k]);
                    }

                    return;
                }
            }

            done.Add(pts);
        }

        for (int si = 0; si < path.Count; si++)
        {
            Region r = regions[path[si].Region];
            bool flipped = path[si].Flipped;
            int ii = r.LeftPoint(flipped);
            int li = r.LeftLine;
            if (current != null && si > 0)
            {
                Region rp = regions[path[si - 1].Region];
                int lp = rp.RightLine;
                List<Node> vp = lines[lp];
                int ip = rp.RightPoint(path[si - 1].Flipped);
                Node np = vp[ip];
                bool joined = false;
                if (lp + 1 == li && np.RightHorizontal == ii && np.NextQ == Quality.Valid)
                {
                    Emit(current, rings[np.Ring], np, lines[li][ii], np.Fwd);
                    joined = true;
                }

                if (!joined)
                {
                    current[^1] = vp[np.Low ? ip - 1 : ip + 1].P;
                    Finish();
                }
            }

            while (true)
            {
                List<Node> vl = lines[li];
                int it = ii;
                bool goingUp = vl[it].Low;
                if (current == null)
                {
                    current = [vl[goingUp ? it - 1 : it + 1].P];
                }
                else
                {
                    current.Add(vl[it].P);
                }

                int iright = vl[it].RightHorizontal;
                it = EmitRun(current, vl, rings, it, goingUp, ref iright);
                if (li == r.RightLine)
                {
                    break;
                }

                int inext = vl[it].RightHorizontal;
                List<Node> vr = lines[li + 1];
                ii = goingUp ? RunTop(vr, iright) : RunBottom(vr, iright);
                if (inext == ii && vl[it].NextQ == Quality.Valid)
                {
                    Emit(current, rings[vl[it].Ring], vl[it], vr[ii], vl[it].Fwd);
                }
                else
                {
                    current[^1] = vl[goingUp ? it + 1 : it - 1].P;
                    Finish();
                }

                li++;
            }
        }

        if (current != null)
        {
            Region r = regions[path[^1].Region];
            List<Node> vl = lines[r.RightLine];
            int ip = r.RightPoint(path[^1].Flipped);
            current[^1] = vl[vl[ip].Low ? ip - 1 : ip + 1].P;
            Finish();
        }

        foreach (List<Point2> pl in done)
        {
            output.Add([.. pl]);
        }
    }

    /// <summary>同 <see cref="WalkRun"/>，沿途写出游程终点与竖向链接的 ∂C 段。</summary>
    private static int EmitRun(List<Point2> output, List<Node> vl, List<Point2[]> rings, int it, bool goingUp, ref int iright)
    {
        while (true)
        {
            if (goingUp)
            {
                do
                {
                    it++;
                    iright = Math.Max(iright, vl[it].RightHorizontal);
                }
                while (!(IsInnerHigh(vl[it]) && vl[it + 1].OuterHigh));
            }
            else
            {
                do
                {
                    it--;
                    int r = vl[it].RightHorizontal;
                    if (r != -1)
                    {
                        iright = r;
                    }
                }
                while (!(IsInnerLow(vl[it]) && vl[it - 1].OuterLow));
            }

            Node x = vl[it];
            output.Add(x.P);
            int link = goingUp ? x.VerticalUp : x.VerticalDown;
            Quality q = goingUp ? x.VerticalUpQuality : x.VerticalDownQuality;
            if (link == -1 || q != Quality.Valid)
            {
                return it;
            }

            // 走 prev 一侧为逆着本交点的走向，走 next 一侧为顺着（同 traverse）。
            bool viaPrev = x.PrevType == (goingUp ? Link.Up : Link.Down);
            Emit(output, rings[x.Ring], x, vl[link], viaPrev ? !x.Fwd : x.Fwd);
            it = link;
        }
    }
}
