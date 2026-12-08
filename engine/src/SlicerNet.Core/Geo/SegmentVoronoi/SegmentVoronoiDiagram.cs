using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Collections;

namespace SlicerNet.Core.Geo.SegmentVoronoi;

internal enum VoronoiSourceCategory : byte
{
    /// <summary>线段的起点（输入顺序的第一个端点）。</summary>
    SegmentStartPoint = 1,

    /// <summary>线段的终点。</summary>
    SegmentEndPoint = 2,

    /// <summary>线段本身（开线段）。</summary>
    Segment = 3,
}

/// <summary>原版 <c>VoronoiDiagram::State</c>〔Lix Geometry/Voronoi.hpp〕；托管扫描的结果为 <see cref="Unknown"/>。</summary>
internal enum VoronoiRepairState
{
    /// <summary>原图无已知问题。</summary>
    NotNeeded = 0,

    /// <summary>原图有问题，旋转输入后修好。</summary>
    Successful = 1,

    Unsuccessful = 2,

    /// <summary>未检出（托管扫描）。</summary>
    Unknown = 3,
}

/// <summary>原版 <c>VoronoiDiagram::IssueType</c>〔Lix Geometry/Voronoi.hpp〕。</summary>
internal enum VoronoiIssue
{
    NoIssueDetected = 0,
    FiniteEdgeWithNonFiniteVertex = 1,
    MissingVoronoiVertex = 2,
    NonPlanarVoronoiDiagram = 3,
    VoronoiEdgeIntersectingInputSegment = 4,
    ParabolicVoronoiEdgeWithoutFocusPoint = 5,
    Unknown = 6,
}

/// <summary>
/// 线段 Voronoi 图（中轴线 / 间隙填充用）。输入为整数坐标线段（多边形外环与孔的边），线段之间除共享端点外不相交、不重叠。输出与 boost::polygon::voronoi_diagram 同语义：
/// <list type="bullet">
/// <item>单元：每条线段一个"线段单元"；每个不同的端点一个"点单元"（多条线段共享同一端点时只建一个，源取输入次序中第一条提供该点的线段及其起点 / 终点类别）。</item>
/// <item>半边：<see cref="EdgeCount"/> 为偶数，半边 e 与 <see cref="Twin"/>(e) = e ^ 1 互为孪生；<see cref="Vertex0"/>(e) 为起点（无穷远为 −1），
/// <see cref="Vertex1"/>(e) = <see cref="Vertex0"/>(Twin(e))；<see cref="Cell"/>(e) 为左侧单元；<see cref="Next"/> / <see cref="Prev"/> 为同一单元边界上的逆时针下一 / 上一条半边，
/// <see cref="RotNext"/>(e) = Twin(Prev(e))（绕起点逆时针的下一条出边，boost rot_next）。</item>
/// <item>主边（primary）：两侧单元的源不是"线段与其自身端点"的关系；次边（secondary）为线段单元与其端点单元之间的边（长度为零或沿法线）。</item>
/// <item>曲边（curved）：一侧为点单元、另一侧为线段单元且点不是该线段端点时为抛物线段，否则为直线段。</item>
/// </list>
/// 结果确定（与线程无关），坐标为 nm（double）。
/// 实现：输入先按勾股数旋转（相似变换，Voronoi 结构不变）使各点 x 互异，再以自写扫描线构造；构造后自检（孪生 / 环 / 顶点等距），不通过时换下一个旋转角重算（同原版"检测 + 旋转重算"思路）。
/// 长度为零的边（重合顶点之间）按 boost 的做法删除并合并顶点；无边的单元 <see cref="IncidentEdge"/> 为 −1。
/// </summary>
internal sealed class SegmentVoronoiDiagram
{
    // 旋转用勾股数 (a, b, c)：x' = a·x − b·y，y' = b·x + a·y（放大 c 倍）。a + b ≤ 255，坐标 < 2^31 时旋转后 < 2^39。
    private static readonly (long A, long B, long C)[] Rotations = BuildRotations();

    /// <summary>候选旋转：先是原来的 8 组（常见输入结果不变），再接 a + b ≤ 255 的其余全部本原勾股数，各取 (a, b)、(b, a)、(a, −b)、(b, −a) 四个朝向（每组只排除一个差向量方向，固定 8 组可被特意构造的轮廓全部排除）。</summary>
    private static (long A, long B, long C)[] BuildRotations()
    {
        var list = new List<(long A, long B, long C)>
        {
            (20, 21, 29), (33, 56, 65), (48, 55, 73), (65, 72, 97), (28, 45, 53), (39, 80, 89), (13, 84, 85), (119, 120, 169),
        };
        var seen = new HashSet<(long, long)>();
        foreach ((long a, long b, _) in list)
        {
            seen.Add((a, b));
        }

        for (long m = 2; m < 16; m++)
        {
            for (long n = 1; n < m; n++)
            {
                if (((m - n) & 1) == 0 || Gcd(m, n) != 1)
                {
                    continue;
                }

                long a = (m * m) - (n * n);
                long b = 2 * m * n;
                long c = (m * m) + (n * n);
                if (a + b > 255)
                {
                    continue;
                }

                foreach ((long x, long y) in (ReadOnlySpan<(long, long)>)[(a, b), (b, a), (a, -b), (b, -a)])
                {
                    if (seen.Add((x, y)))
                    {
                        list.Add((x, y, c));
                    }
                }
            }
        }

        return [.. list];
    }

    private static long Gcd(long a, long b)
    {
        while (b != 0)
        {
            (a, b) = (b, a % b);
        }

        return a;
    }

    private readonly double[] vertX;
    private readonly double[] vertY;
    private readonly int[] edgeV0;
    private readonly int[] edgeCell;
    private readonly int[] edgeNext;
    private readonly int[] edgePrev;
    private readonly byte[] pairFlags;
    private readonly int[] cellSource;
    private readonly VoronoiSourceCategory[] cellCategory;
    private readonly int[] cellIncident;
    private readonly IReadOnlyList<(Point2 A, Point2 B)> input;

    private SegmentVoronoiDiagram(
        double[] vertX,
        double[] vertY,
        int[] edgeV0,
        int[] edgeCell,
        int[] edgeNext,
        int[] edgePrev,
        byte[] pairFlags,
        int[] cellSource,
        VoronoiSourceCategory[] cellCategory,
        int[] cellIncident,
        IReadOnlyList<(Point2 A, Point2 B)> input)
    {
        this.vertX = vertX;
        this.vertY = vertY;
        this.edgeV0 = edgeV0;
        this.edgeCell = edgeCell;
        this.edgeNext = edgeNext;
        this.edgePrev = edgePrev;
        this.pairFlags = pairFlags;
        this.cellSource = cellSource;
        this.cellCategory = cellCategory;
        this.cellIncident = cellIncident;
        this.input = input;
        VertexCount = vertX.Length;
        EdgeCount = edgeV0.Length;
        CellCount = cellSource.Length;
    }

    /// <summary>
    /// 同原版 <c>VoronoiDiagram::construct_voronoi(…, try_to_repair_if_needed = true)</c>〔Lix 3bd21e04 Geometry/Voronoi.cpp〕：原生后端可用时
    /// 以 boost 构造（边、顶点、单元次序与半边走向同原版），检出已知问题时旋转输入重算（π/6、π/5、π/7、π/11），结果照原版直接采用
    /// （<see cref="RepairState"/> 记修复结果，修不好也返回最后一次旋转的图）。原生后端不可用时走托管扫描（<see cref="RepairState"/> = Unknown）。
    /// 中轴线、Arachne、涂色图共用。<paramref name="frameOrigin"/> 为原版物体坐标系原点（见 <see cref="NativeVoronoi.TryBuild"/>；未知时取 0）。
    /// 线段相交或重叠（共享端点除外）、退化为点时抛 <see cref="ArgumentException"/>；托管扫描全部旋转角都未通过自检时抛 <see cref="InvalidOperationException"/>。
    /// </summary>
    public static SegmentVoronoiDiagram BuildRepaired(IReadOnlyList<(Point2 A, Point2 B)> segments, Point2 frameOrigin, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(segments);
        const long Limit = 1L << 31;
        int ns = segments.Count;
        var copy = new (Point2 A, Point2 B)[ns];
        for (int k = 0; k < ns; k++)
        {
            (Point2 a, Point2 b) = segments[k];
            if (a == b)
            {
                throw new ArgumentException("degenerate segment (zero length) at index " + k.ToString(System.Globalization.CultureInfo.InvariantCulture), nameof(segments));
            }

            if (Math.Abs(a.X) >= Limit || Math.Abs(a.Y) >= Limit || Math.Abs(b.X) >= Limit || Math.Abs(b.Y) >= Limit)
            {
                throw new ArgumentException("segment coordinate out of range (|x|, |y| < 2^31)", nameof(segments));
            }

            copy[k] = (a, b);
        }

        if (ns == 0)
        {
            return new SegmentVoronoiDiagram([], [], [], [], [], [], [], [], [], [], copy);
        }

        // 不同端点去重；源取输入次序中第一条提供该点的线段（稳定排序保证）。
        var ends = new int[2 * ns];
        for (int i = 0; i < ends.Length; i++)
        {
            ends[i] = i;
        }

        StableSort.Sort(ends, Comparer<int>.Create((i, j) => EndPoint(copy, i).CompareTo(EndPoint(copy, j))));
        var endId = new int[2 * ns];
        var ptX = new List<long>();
        var ptY = new List<long>();
        var ptSource = new List<int>();
        for (int i = 0; i < ends.Length; i++)
        {
            Point2 p = EndPoint(copy, ends[i]);
            if (i == 0 || p != EndPoint(copy, ends[i - 1]))
            {
                ptX.Add(p.X);
                ptY.Add(p.Y);
                ptSource.Add(ends[i]);
            }

            endId[ends[i]] = ptX.Count - 1;
        }

        int np = ptX.Count;
        bool validated = false;
        foreach ((long ra, long rb, long rc) in Rotations)
        {
            ct.ThrowIfCancellationRequested();
            var rx = new long[np];
            var ry = new long[np];
            for (int i = 0; i < np; i++)
            {
                rx[i] = (ra * ptX[i]) - (rb * ptY[i]);
                ry[i] = (rb * ptX[i]) + (ra * ptY[i]);
            }

            var order = new int[np];
            for (int i = 0; i < np; i++)
            {
                order[i] = i;
            }

            StableSort.Sort(order, Comparer<int>.Create((i, j) => rx[i].CompareTo(rx[j])));
            bool distinct = true;
            for (int i = 1; i < np; i++)
            {
                if (rx[order[i]] == rx[order[i - 1]])
                {
                    distinct = false;
                    break;
                }
            }

            if (!distinct)
            {
                continue;
            }

            var rank = new int[np];
            var px = new long[np];
            var py = new long[np];
            for (int j = 0; j < np; j++)
            {
                rank[order[j]] = j;
                px[j] = rx[order[j]];
                py[j] = ry[order[j]];
            }

            var segA = new int[ns];
            var segB = new int[ns];
            for (int k = 0; k < ns; k++)
            {
                int j0 = rank[endId[2 * k]];
                int j1 = rank[endId[(2 * k) + 1]];
                if (px[j0] < px[j1])
                {
                    segA[k] = j0;
                    segB[k] = j1;
                }
                else
                {
                    segA[k] = j1;
                    segB[k] = j0;
                }
            }

            BuildIncidence(px, py, segA, segB, out int[] startOff, out int[] startList, out int[] endOff, out int[] endList);
            if (!validated)
            {
                VoronoiInputCheck.Check(px, py, segA, segB, startOff, startList, endOff, endList, ct);
                validated = true;

                // 原版用 boost 构造器加检出与旋转修复；输入检查通过后（boost 要求线段除端点外不相交），原生后端可用时照原版直接采用
                // （原版不另做自检；修复后的顶点按旋转取整后的输入算出，不再满足托管自检的等距容差），否则继续托管扫描。
                if (NativeVoronoi.Enabled && NativeVoronoi.TryBuild(copy, frameOrigin) is SegmentVoronoiDiagram nd)
                {
                    return nd;
                }
            }

            var sweep = new VoronoiSweep(px, py, segA, segB, startOff, startList, endOff, endList);
            try
            {
                sweep.Run(ct);
            }
            catch (InvalidOperationException)
            {
                // 扫描中检出不一致（数值退化）：换下一个旋转角重算。
                continue;
            }

            SegmentVoronoiDiagram? d = Finish(sweep, copy, (ra, rb, rc), order, endId, ptSource, segA, segB);
            if (d is not null)
            {
                return d;
            }
        }

        throw new InvalidOperationException("segment Voronoi construction failed the consistency check for every rotation");
    }

    /// <summary>由原生后端的平铺数组建图（<see cref="NativeVoronoi"/>）。</summary>
    internal static SegmentVoronoiDiagram FromArrays(double[] vertX, double[] vertY, int[] edgeV0, int[] edgeCell, int[] edgeNext, int[] edgePrev, byte[] pairFlags,
        int[] cellSource, VoronoiSourceCategory[] cellCategory, int[] cellIncident, IReadOnlyList<(Point2 A, Point2 B)> input) =>
        new(vertX, vertY, edgeV0, edgeCell, edgeNext, edgePrev, pairFlags, cellSource, cellCategory, cellIncident, input);

    public VoronoiRepairState RepairState { get; internal set; } = VoronoiRepairState.Unknown;

    public VoronoiIssue Issue { get; internal set; } = VoronoiIssue.Unknown;

    public bool IsValid => RepairState != VoronoiRepairState.Unsuccessful;

    /// <summary>单元、半边、顶点按 boost 的存储次序（原生后端）；托管扫描为假。</summary>
    public bool IsBoostOrder { get; internal set; }

    public int VertexCount { get; }

    /// <summary>顶点坐标（nm）。</summary>
    public (double X, double Y) Vertex(int v) => (vertX[v], vertY[v]);

    public int EdgeCount { get; }

    public static int Twin(int e) => e ^ 1;

    /// <summary>半边起点；无穷远为 −1。</summary>
    public int Vertex0(int e) => edgeV0[e];

    public int Vertex1(int e) => Vertex0(Twin(e));

    /// <summary>半边左侧的单元。</summary>
    public int Cell(int e) => edgeCell[e];

    public int Next(int e) => edgeNext[e];

    public int Prev(int e) => edgePrev[e];

    /// <summary>绕起点逆时针的下一条出边：Twin(Prev(e))。</summary>
    public int RotNext(int e) => Twin(Prev(e));

    public bool IsPrimary(int e) => (pairFlags[e >> 1] & 1) != 0;

    public bool IsCurved(int e) => (pairFlags[e >> 1] & 2) != 0;

    public bool IsInfinite(int e) => Vertex0(e) < 0 || Vertex1(e) < 0;

    public int CellCount { get; }

    /// <summary>单元的源线段下标（输入次序）。</summary>
    public int SourceIndex(int c) => cellSource[c];

    public VoronoiSourceCategory SourceCategory(int c) => cellCategory[c];

    public bool ContainsPoint(int c) => SourceCategory(c) != VoronoiSourceCategory.Segment;

    public bool ContainsSegment(int c) => SourceCategory(c) == VoronoiSourceCategory.Segment;

    /// <summary>单元边界上的任一条半边（单元为空时 −1）。</summary>
    public int IncidentEdge(int c) => cellIncident[c];

    /// <summary>自检（调试用，O(E)）：孪生、Next / Prev 互逆、环上单元一致、相邻半边首尾顶点相接、两侧单元不同、有限顶点到两侧源等距。通过返回 null，否则返回首个问题的描述。</summary>
    internal string? CheckConsistency()
    {
        int ne = EdgeCount;
        for (int e = 0; e < ne; e++)
        {
            int n = edgeNext[e];
            if (n < 0 || n >= ne || edgePrev[n] != e)
            {
                return "next/prev mismatch at half-edge " + e.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            if (edgeCell[n] != edgeCell[e])
            {
                return "cell mismatch along next at half-edge " + e.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            if (edgeCell[e] == edgeCell[e ^ 1])
            {
                return "twin in same cell at half-edge " + e.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            int v1 = edgeV0[e ^ 1];
            if (v1 >= 0 && edgeV0[n] != v1)
            {
                return "vertex chain broken at half-edge " + e.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            if (v1 < 0 && edgeV0[n] >= 0)
            {
                return "infinite chain broken at half-edge " + e.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
        }

        for (int e = 0; e < ne; e++)
        {
            int v = edgeV0[e];
            if (v < 0)
            {
                continue;
            }

            double x = vertX[v];
            double y = vertY[v];
            if (!double.IsFinite(x) || !double.IsFinite(y))
            {
                return "non-finite vertex " + v.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            double d1 = SourceDistance(edgeCell[e], x, y);
            double d2 = SourceDistance(edgeCell[e ^ 1], x, y);
            double tol = 1e-3 + (1e-9 * (Math.Abs(x) + Math.Abs(y) + Math.Max(d1, d2)));
            if (Math.Abs(d1 - d2) > tol)
            {
                return "vertex not equidistant to its sources at half-edge " + e.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
        }

        return null;
    }

    private double SourceDistance(int c, double x, double y)
    {
        (Point2 a, Point2 b) = input[cellSource[c]];
        switch (cellCategory[c])
        {
            case VoronoiSourceCategory.SegmentStartPoint:
                return Math.Sqrt(((x - a.X) * (x - a.X)) + ((y - a.Y) * (y - a.Y)));
            case VoronoiSourceCategory.SegmentEndPoint:
                return Math.Sqrt(((x - b.X) * (x - b.X)) + ((y - b.Y) * (y - b.Y)));
            default:
                double ux = b.X - a.X;
                double uy = b.Y - a.Y;
                double t = (((x - a.X) * ux) + ((y - a.Y) * uy)) / ((ux * ux) + (uy * uy));
                t = Math.Clamp(t, 0.0, 1.0);
                double fx = a.X + (t * ux) - x;
                double fy = a.Y + (t * uy) - y;
                return Math.Sqrt((fx * fx) + (fy * fy));
        }
    }

    private static Point2 EndPoint((Point2 A, Point2 B)[] s, int i) => (i & 1) == 0 ? s[i >> 1].A : s[i >> 1].B;

    private static void BuildIncidence(long[] px, long[] py, int[] segA, int[] segB, out int[] startOff, out int[] startList, out int[] endOff, out int[] endList)
    {
        int np = px.Length;
        int ns = segA.Length;
        startOff = new int[np + 1];
        endOff = new int[np + 1];
        for (int k = 0; k < ns; k++)
        {
            startOff[segA[k] + 1]++;
            endOff[segB[k] + 1]++;
        }

        for (int i = 0; i < np; i++)
        {
            startOff[i + 1] += startOff[i];
            endOff[i + 1] += endOff[i];
        }

        startList = new int[ns];
        endList = new int[ns];
        var sFill = new int[np];
        var eFill = new int[np];
        for (int k = 0; k < ns; k++)
        {
            startList[startOff[segA[k]] + sFill[segA[k]]++] = k;
            endList[endOff[segB[k]] + eFill[segB[k]]++] = k;
        }

        // 同一点出发的线段按方向角自下而上（dx > 0，比较斜率）。
        var cmp = Comparer<int>.Create((s, t) =>
        {
            long dxs = px[segB[s]] - px[segA[s]];
            long dys = py[segB[s]] - py[segA[s]];
            long dxt = px[segB[t]] - px[segA[t]];
            long dyt = py[segB[t]] - py[segA[t]];
            return ((Int128)dys * dxt).CompareTo((Int128)dyt * dxs);
        });
        for (int p = 0; p < np; p++)
        {
            int len = startOff[p + 1] - startOff[p];
            if (len > 1)
            {
                StableSort.Sort(startList.AsSpan(startOff[p], len), cmp);
            }
        }
    }

    private static SegmentVoronoiDiagram? Finish(
        VoronoiSweep sweep,
        (Point2 A, Point2 B)[] input,
        (long A, long B, long C) rot,
        int[] order,
        int[] endId,
        List<int> ptSource,
        int[] segA,
        int[] segB)
    {
        int nh = sweep.HalfCell.Count;
        int[] cell = [.. sweep.HalfCell];
        int[] v0 = [.. sweep.HalfV0];
        int[] next = [.. sweep.HalfNext];
        int nv = sweep.Vertices.Count;
        var vx = new double[nv];
        var vy = new double[nv];
        double c2 = (double)(rot.C * rot.C);
        for (int i = 0; i < nv; i++)
        {
            VoronoiSweepVertex w = sweep.Vertices[i];
            if (w.Point >= 0)
            {
                int pid = order[w.Point];
                Point2 p = EndPoint(input, ptSource[pid]);
                vx[i] = p.X;
                vy[i] = p.Y;
            }
            else
            {
                VDoubleDouble x = VDoubleDouble.FromDouble(w.XHi) + VDoubleDouble.FromDouble(w.XLo);
                VDoubleDouble y = VDoubleDouble.FromDouble(w.YHi) + VDoubleDouble.FromDouble(w.YLo);
                VDoubleDouble a = VDoubleDouble.FromLong(rot.A);
                VDoubleDouble b = VDoubleDouble.FromLong(rot.B);
                vx[i] = VDoubleDouble.Hi(((a * x) + (b * y)) / VDoubleDouble.FromDouble(c2));
                vy[i] = VDoubleDouble.Hi(((a * y) - (b * x)) / VDoubleDouble.FromDouble(c2));
            }
        }

        // 1. 无穷远链：每个单元中从无穷远来的半边（无 prev）沿 next 走到去往无穷远的半边（无 next），再把各链首尾相接。
        var prev = new int[nh];
        Array.Fill(prev, -1);
        for (int e = 0; e < nh; e++)
        {
            int n = next[e];
            if (n < 0)
            {
                continue;
            }

            if (prev[n] >= 0 || cell[n] != cell[e])
            {
                return null;
            }

            prev[n] = e;
        }

        var chains = new List<(int Cell, int In, int Out)>();
        for (int e = 0; e < nh; e++)
        {
            if (prev[e] >= 0)
            {
                continue;
            }

            int f = e;
            int steps = 0;
            while (next[f] >= 0)
            {
                f = next[f];
                if (++steps > nh)
                {
                    return null;
                }
            }

            chains.Add((cell[e], e, f));
        }

        var chainArr = chains.ToArray();
        StableSort.Sort(chainArr, Comparer<(int Cell, int In, int Out)>.Create((p, q) => p.Cell.CompareTo(q.Cell)));
        for (int i = 0; i < chainArr.Length;)
        {
            int j = i;
            while (j < chainArr.Length && chainArr[j].Cell == chainArr[i].Cell)
            {
                j++;
            }

            for (int t = i; t < j; t++)
            {
                int u = t + 1 < j ? t + 1 : i;
                next[chainArr[t].Out] = chainArr[u].In;
            }

            i = j;
        }

        for (int e = 0; e < nh; e++)
        {
            if (next[e] < 0)
            {
                return null;
            }

            prev[next[e]] = e;
        }

        // 2. 零长边：两端顶点重合（同号或坐标在容差内）的边删除，两端顶点合并。
        var parent = new int[nv];
        for (int i = 0; i < nv; i++)
        {
            parent[i] = i;
        }

        var removed = new bool[nh];
        for (int e = 0; e < nh; e += 2)
        {
            int a = v0[e];
            int b = v0[e + 1];
            if (a < 0 || b < 0)
            {
                continue;
            }

            int ra = Find(parent, a);
            int rb = Find(parent, b);
            bool same = ra == rb;
            if (!same)
            {
                double tol = 1e-6 + (1e-12 * Math.Max(Math.Max(Math.Abs(vx[a]), Math.Abs(vy[a])), Math.Max(Math.Abs(vx[b]), Math.Abs(vy[b]))));
                same = Math.Abs(vx[a] - vx[b]) <= tol && Math.Abs(vy[a] - vy[b]) <= tol;
            }

            if (!same)
            {
                continue;
            }

            RemoveHalf(e, next, prev);
            RemoveHalf(e + 1, next, prev);
            removed[e] = true;
            removed[e + 1] = true;
            if (ra != rb)
            {
                if (ra < rb)
                {
                    parent[rb] = ra;
                }
                else
                {
                    parent[ra] = rb;
                }
            }
        }

        // 3. 压缩编号。
        var newEdge = new int[nh];
        int ne = 0;
        for (int e = 0; e < nh; e++)
        {
            newEdge[e] = removed[e] ? -1 : ne++;
        }

        var newVert = new int[nv];
        Array.Fill(newVert, -1);
        var used = new bool[nv];
        for (int e = 0; e < nh; e++)
        {
            if (!removed[e] && v0[e] >= 0)
            {
                used[Find(parent, v0[e])] = true;
            }
        }

        int nvOut = 0;
        for (int i = 0; i < nv; i++)
        {
            if (used[i])
            {
                newVert[i] = nvOut++;
            }
        }

        var outX = new double[nvOut];
        var outY = new double[nvOut];
        for (int i = 0; i < nv; i++)
        {
            if (newVert[i] >= 0)
            {
                outX[newVert[i]] = vx[i];
                outY[newVert[i]] = vy[i];
            }
        }

        var eV0 = new int[ne];
        var eCell = new int[ne];
        var eNext = new int[ne];
        var ePrev = new int[ne];
        for (int e = 0; e < nh; e++)
        {
            int k = newEdge[e];
            if (k < 0)
            {
                continue;
            }

            eV0[k] = v0[e] >= 0 ? newVert[Find(parent, v0[e])] : -1;
            eCell[k] = cell[e];
            eNext[k] = newEdge[next[e]];
            ePrev[k] = newEdge[prev[e]];
            if (eNext[k] < 0 || ePrev[k] < 0)
            {
                return null;
            }
        }

        // 4. 单元源与主 / 曲标志。
        int ncell = sweep.CellCount;
        var cSource = new int[ncell];
        var cCat = new VoronoiSourceCategory[ncell];
        var cPoint = new int[ncell];
        var cSeg = new int[ncell];
        for (int j = 0; j < sweep.PointCell.Length; j++)
        {
            int c = sweep.PointCell[j];
            int pid = order[j];
            int src = ptSource[pid];
            cSource[c] = src >> 1;
            cCat[c] = (src & 1) == 0 ? VoronoiSourceCategory.SegmentStartPoint : VoronoiSourceCategory.SegmentEndPoint;
            cPoint[c] = j;
            cSeg[c] = -1;
        }

        for (int k = 0; k < sweep.SegCell.Length; k++)
        {
            int c = sweep.SegCell[k];
            cSource[c] = k;
            cCat[c] = VoronoiSourceCategory.Segment;
            cPoint[c] = -1;
            cSeg[c] = k;
        }

        var flags = new byte[ne / 2];
        for (int e = 0; e < ne; e += 2)
        {
            int ca = eCell[e];
            int cb = eCell[e + 1];
            int pc = cSeg[ca] < 0 ? ca : cb;
            int sc = cSeg[ca] < 0 ? cb : ca;
            byte f = 1;
            if (cSeg[pc] < 0 && cSeg[sc] >= 0)
            {
                int pj = cPoint[pc];
                int k = cSeg[sc];
                bool own = segA[k] == pj || segB[k] == pj;
                f = own ? (byte)0 : (byte)3;
            }

            flags[e >> 1] = f;
        }

        var incident = new int[ncell];
        Array.Fill(incident, -1);
        for (int e = 0; e < ne; e++)
        {
            if (incident[eCell[e]] < 0)
            {
                incident[eCell[e]] = e;
            }
        }

        var d = new SegmentVoronoiDiagram(outX, outY, eV0, eCell, eNext, ePrev, flags, cSource, cCat, incident, input);
        return d.CheckConsistency() is null ? d : null;
    }

    private static void RemoveHalf(int e, int[] next, int[] prev)
    {
        int p = prev[e];
        int n = next[e];
        if (p != e)
        {
            next[p] = n;
            prev[n] = p;
        }

        next[e] = e;
        prev[e] = e;
    }

    private static int Find(int[] parent, int i)
    {
        while (parent[i] != i)
        {
            parent[i] = parent[parent[i]];
            i = parent[i];
        }

        return i;
    }
}
