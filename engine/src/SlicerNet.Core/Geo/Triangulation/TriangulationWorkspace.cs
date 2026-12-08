using System;
using SlicerNet.Core.Geo.Scan;

namespace SlicerNet.Core.Geo.Triangulation;

/// <summary>
/// 三角化的临时数组。只增不减；每次调用只使用并初始化 [0, 实际长度)，旧内容不进入结果。
/// 不是线程安全的：同一时刻只能被一次调用使用。
/// </summary>
public sealed class TriangulationWorkspace
{
    /// <summary>线程缓存只保留不超过此顶点数的容量；更大的输入在本次调用内从 ArrayPool 租用。</summary>
    internal const int ThreadCacheVertexLimit = 4096;

    [ThreadStatic]
    private static TriangulationWorkspace? t_cached;

    private readonly bool _pooled;

    public TriangulationWorkspace()
        : this(pooled: false)
    {
    }

    private TriangulationWorkspace(bool pooled)
    {
        _pooled = pooled;
        Scan = new ScanWorkspace<TriEdgePayload>(pooled);
    }

    internal ScanWorkspace<TriEdgePayload> Scan { get; }

    internal Point2[] CanonPts = [];
    internal int[] CallerRing = [];
    internal int[] CallerVertex = [];
    internal int[] OutTail = [];
    internal int[] SectorOut = [];
    internal int[] DiagA = [];
    internal int[] DiagB = [];
    internal int[] HeFrom = [];
    internal int[] HeTo = [];
    internal int[] HePos = [];
    internal bool[] HeVisited = [];
    internal int[] VStart = [];
    internal int[] VFill = [];
    internal int[] VSlots = [];
    internal int[] SlotScratch = [];
    internal int[] Face = [];
    internal int[] FacePos = [];
    internal int[] Sorted = [];
    internal byte[] Chain = [];
    internal int[] Stack = [];
    internal Tri3[] Tris = [];
    internal Tri3[] TriScratch = [];

    internal int[] RingOff = [];
    internal int[] RingLen = [];
    internal int[] RingSign = [];
    internal int[] RingStart = [];
    internal bool[] RingForward = [];
    internal int[] RankToRing = [];
    internal int[] RankOff = [];
    internal int[] RankLen = [];
    internal ScanRingRole[] RankRole = [];
    internal int[] RankComponent = [];
    internal sbyte[] RankOrientation = [];
    internal int[] HoleOrder = [];
    internal int[] HoleScratch = [];
    internal Point2[] HoleFirst = [];
    internal Point2[] HoleSecond = [];
    internal int[] CallerOffsets = [];
    internal int[] Selection = [];

    // 分解的可变状态（扩展点回调中更新）。
    internal int Diagonals;
    internal bool DecompositionInvalid;

#if DEBUG
    /// <summary>故障注入（只在调试构建中存在）：删除第 k 条对角线；−1 为不注入。</summary>
    internal int FaultDropDiagonal = -1;

    /// <summary>故障注入：把第 k 条对角线的第二个端点改为第一个端点的出边终点；−1 为不注入。</summary>
    internal int FaultRedirectDiagonal = -1;
#endif

    internal int CapacityN { get; private set; }

    internal int CapacityRings { get; private set; }

    /// <summary>释放本线程缓存的工作区。</summary>
    public static void TrimCurrentThread() => t_cached = null;

    internal static TriangulationWorkspace Take(int n)
    {
        if (n > ThreadCacheVertexLimit)
        {
            return new TriangulationWorkspace(pooled: true);
        }

        TriangulationWorkspace? ws = t_cached;
        if (ws is null)
        {
            return new TriangulationWorkspace();
        }

        t_cached = null;
        return ws;
    }

    internal static void Give(TriangulationWorkspace ws)
    {
        if (ws._pooled)
        {
            ws.Scan.ReturnPooled();
            return;
        }

        if (ws.CapacityN <= ThreadCacheVertexLimit)
        {
            t_cached = ws;
        }
    }

    internal void Poison()
    {
        Scan.Poison();
        foreach (int[] a in new[]
        {
            CallerRing, CallerVertex, OutTail, SectorOut, DiagA, DiagB, HeFrom, HeTo, HePos, VStart, VFill, VSlots, SlotScratch,
            Face, FacePos, Sorted, Stack, RingOff, RingLen, RingSign, RingStart, RankToRing, RankOff, HoleOrder, HoleScratch,
        })
        {
            Array.Fill(a, int.MinValue + 7);
        }

        Array.Fill(HeVisited, true);
        Array.Fill(Chain, (byte)0xAB);
        Array.Fill(Tris, new Tri3(-5, -6, -7));
        Array.Fill(TriScratch, new Tri3(-5, -6, -7));
        Array.Fill(RingForward, true);
        Array.Fill(HoleFirst, new Point2(long.MaxValue, 3));
        Array.Fill(HoleSecond, new Point2(long.MaxValue, 3));
        Diagonals = 77;
        DecompositionInvalid = true;
    }

    internal void EnsureSelection(int rings)
    {
        if (CallerOffsets.Length < rings)
        {
            int cap = Math.Max(4, CallerOffsets.Length);
            while (cap < rings)
            {
                cap *= 2;
            }

            CallerOffsets = new int[cap];
            Selection = new int[cap];
        }
    }

    internal void Ensure(int n, int rings)
    {
        Scan.Ensure(n, rings);
        if (n > CapacityN)
        {
            int cap = Scan.CapacityN;
            CanonPts = Scan.Alloc<Point2>(cap);
            CallerRing = Scan.Alloc<int>(cap);
            CallerVertex = Scan.Alloc<int>(cap);
            OutTail = Scan.Alloc<int>(cap);
            SectorOut = Scan.Alloc<int>(cap);
            DiagA = Scan.Alloc<int>(cap);
            DiagB = Scan.Alloc<int>(cap);
            HeFrom = Scan.Alloc<int>(4 * cap);
            HeTo = Scan.Alloc<int>(4 * cap);
            HePos = Scan.Alloc<int>(4 * cap);
            HeVisited = Scan.Alloc<bool>(4 * cap);
            VStart = Scan.Alloc<int>(cap + 1);
            VFill = Scan.Alloc<int>(cap);
            VSlots = Scan.Alloc<int>(4 * cap);
            SlotScratch = Scan.Alloc<int>(4 * cap);
            Face = Scan.Alloc<int>(cap);
            FacePos = Scan.Alloc<int>(cap);
            Sorted = Scan.Alloc<int>(cap);
            Chain = Scan.Alloc<byte>(cap);
            Stack = Scan.Alloc<int>(cap);
            Tris = Scan.Alloc<Tri3>(2 * cap);
            TriScratch = Scan.Alloc<Tri3>(2 * cap);
            CapacityN = cap;
        }

        if (rings > CapacityRings)
        {
            int cap = Math.Max(4, CapacityRings);
            while (cap < rings)
            {
                cap *= 2;
            }

            RingOff = new int[cap];
            RingLen = new int[cap];
            RingSign = new int[cap];
            RingStart = new int[cap];
            RingForward = new bool[cap];
            RankToRing = new int[cap];
            RankOff = new int[cap + 1];
            RankLen = new int[cap];
            RankRole = new ScanRingRole[cap];
            RankComponent = new int[cap];
            RankOrientation = new sbyte[cap];
            HoleOrder = new int[cap];
            HoleScratch = new int[cap];
            HoleFirst = new Point2[cap];
            HoleSecond = new Point2[cap];
            CapacityRings = cap;
        }
    }
}

/// <summary>每边载荷：helper 扇区顶点号 + 1（0 表示无）与是否为合并顶点。</summary>
internal readonly record struct TriEdgePayload(int HelperPlusOne, bool Merge)
{
    public bool HasHelper => HelperPlusOne > 0;

    public int Helper => HelperPlusOne - 1;

    public static TriEdgePayload Of(int helper, bool merge) => new(helper + 1, merge);
}

/// <summary>工作区内的三角形（三个扇区顶点号）。</summary>
internal readonly record struct Tri3(int A, int B, int C);
