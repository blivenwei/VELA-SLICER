using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace SlicerNet.Core.Geo.Scan;

/// <summary>扫描器工作区的数组部分（与载荷类型无关；状态结构只依赖它）。只增不减；池化模式下数组取自 ArrayPool，用完由 <see cref="ReturnPooled"/> 归还。</summary>
internal abstract class ScanBuffers
{
    private readonly bool _pooled;
    private readonly List<Action> _returns = [];

    protected ScanBuffers(bool pooled) => _pooled = pooled;

    internal Point2[] Pts = [];
    internal int[] Next = [];
    internal int[] Prev = [];
    internal int[] RingOf = [];
    internal int[] Ev = [];
    internal int[] SortScratch = [];

    /// <summary>事件排序的打包键（Sort 按需增长，不经池；只存本次排序的中间值）。</summary>
    internal ulong[] SortKeys = [];
    internal int[] Grp = [];
    internal int[] GroupStart = [];
    internal DirEntry[] Dirs = [];
    internal DirEntry[] DirScratch = [];
    internal int[] DirPos = [];
    internal int[] TreeLeft = [];
    internal int[] TreeRight = [];
    internal int[] TreeParent = [];
    internal int[] TreeHeight = [];
    internal sbyte[] WindingRight = [];
    internal int[] Stack = [];
    internal int[] EdgeBuf = [];
    internal int[] UpBuf = [];
    internal int[] DownBuf = [];
    internal int[] RingStart = [];
    internal int[] RingLen = [];
    internal int[] RingAreaSign = [];
    internal ScanRingRole[] Roles = [];
    internal int[] Components = [];
    internal bool[] RingSeen = [];
    internal int StatusRoot = -1;
    internal int StatusCount;

    /// <summary>同坐标组数（扫描之后有效）。</summary>
    internal int Groups;

    internal int CapacityN { get; private set; }

    internal int CapacityRings { get; private set; }

    internal bool Pooled => _pooled;

    internal T[] Alloc<T>(int length)
    {
        if (!_pooled)
        {
            return new T[length];
        }

        T[] a = ArrayPool<T>.Shared.Rent(length);
        _returns.Add(() => ArrayPool<T>.Shared.Return(a));
        return a;
    }

    internal void ReturnPooled()
    {
        foreach (Action r in _returns)
        {
            r();
        }

        _returns.Clear();
    }

    internal virtual void Ensure(int n, int rings)
    {
        if (n > CapacityN)
        {
            int cap = Math.Max(16, CapacityN);
            while (cap < n)
            {
                cap = cap > (int.MaxValue / 2) ? n : cap * 2;
            }

            if (_pooled)
            {
                cap = n;
            }

            Pts = Alloc<Point2>(cap);
            Next = Alloc<int>(cap);
            Prev = Alloc<int>(cap);
            RingOf = Alloc<int>(cap);
            Ev = Alloc<int>(cap);
            SortScratch = Alloc<int>(cap);
            Grp = Alloc<int>(cap);
            GroupStart = Alloc<int>(cap + 1);
            Dirs = Alloc<DirEntry>(2 * cap);
            DirScratch = Alloc<DirEntry>(2 * cap);
            DirPos = Alloc<int>(2 * cap);
            TreeLeft = Alloc<int>(cap);
            TreeRight = Alloc<int>(cap);
            TreeParent = Alloc<int>(cap);
            TreeHeight = Alloc<int>(cap);
            WindingRight = Alloc<sbyte>(cap);
            Stack = Alloc<int>(2 * cap);
            EdgeBuf = Alloc<int>(cap);
            UpBuf = Alloc<int>(2 * cap);
            DownBuf = Alloc<int>(2 * cap);
            CapacityN = cap;
            OnGrowN(cap);
        }

        if (rings > CapacityRings)
        {
            int cap = Math.Max(4, CapacityRings);
            while (cap < rings)
            {
                cap *= 2;
            }

            RingStart = Alloc<int>(cap + 1);
            RingLen = Alloc<int>(cap);
            RingAreaSign = Alloc<int>(cap);
            Roles = Alloc<ScanRingRole>(cap);
            Components = Alloc<int>(cap);
            RingSeen = Alloc<bool>(cap);
            CapacityRings = cap;
        }
    }

    protected virtual void OnGrowN(int cap)
    {
    }

    internal virtual void Poison()
    {
        Array.Fill(Pts, new Point2(long.MinValue, long.MaxValue));
        foreach (int[] a in new[] { Next, Prev, RingOf, Ev, SortScratch, Grp, GroupStart, DirPos, TreeLeft, TreeRight, TreeParent, TreeHeight, Stack, EdgeBuf, UpBuf, DownBuf, RingStart, RingLen, RingAreaSign, Components })
        {
            Array.Fill(a, int.MinValue + 7);
        }

        Array.Fill(Dirs, new DirEntry(-9, true, -9, -9, new Point2(77, 77)));
        Array.Fill(WindingRight, sbyte.MinValue);
        Array.Fill(RingSeen, true);
        StatusRoot = 12345;
        StatusCount = 999;
    }
}

/// <summary>共享前置扫描器的工作区：每线程只增不减；含节点池与每边载荷槽。扫描结束后，RingAreaSign、WindingRight 与各组方向表留作输出数据。</summary>
internal sealed class ScanWorkspace<TPayload> : ScanBuffers
    where TPayload : unmanaged
{
    public ScanWorkspace(bool pooled = false)
        : base(pooled)
    {
    }

    /// <summary>每边载荷槽（以全局边号索引）；扫描开始时前 n 项清为 default。</summary>
    internal TPayload[] Payload = [];

    protected override void OnGrowN(int cap) => Payload = Alloc<TPayload>(cap);

    internal override void Poison()
    {
        base.Poison();
        MemoryMarshal.AsBytes(Payload.AsSpan()).Fill(0xAB);
    }
}
