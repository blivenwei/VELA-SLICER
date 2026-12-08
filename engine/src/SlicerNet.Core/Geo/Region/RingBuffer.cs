using System;
using System.Diagnostics;

namespace SlicerNet.Core.Geo.Region;

/// <summary>CSR 布局的环缓冲：全部顶点连续存放在 <see cref="V"/>，第 r 个环为 V[Start[r] .. Start[r + 1])。不变式：Start[0] = 0，Start 单调；只读写 [0,
/// Start[RingCount])。由 <see cref="GeoWorkspace"/> 持有并跨调用复用（按需增长，不缩小）；不含任何影响结果的状态。</summary>
internal sealed class RingBuffer
{
    private Point2[] _v = new Point2[64];
    private int[] _start = new int[17];
    private int _ringCount;
    private bool _open; // 是否有正在写入的环
    private int _openCount; // 正在写入的环已写入的顶点数

    public int RingCount => _ringCount;

    public int VertexCount => _start[_ringCount];

    /// <summary>全部顶点（只读有效前缀）。</summary>
    public ReadOnlySpan<Point2> V => _v.AsSpan(0, VertexCount);

    public int Start(int ring) => _start[ring];

    public int Length(int ring) => _start[ring + 1] - _start[ring];

    public ReadOnlySpan<Point2> Ring(int ring) => _v.AsSpan(_start[ring], Length(ring));

    public Span<Point2> RingMutable(int ring) => _v.AsSpan(_start[ring], Length(ring));

    public void Clear()
    {
        _ringCount = 0;
        _start[0] = 0;
        _open = false;
        _openCount = 0;
    }

    public void BeginRing()
    {
        Debug.Assert(!_open, "ring already open");
        _open = true;
        _openCount = 0;
    }

    public void Add(Point2 p)
    {
        Debug.Assert(_open, "no open ring");
        int n = _start[_ringCount] + _openCount;
        EnsureVertices(n + 1);
        _v[n] = p;
        _openCount++;
    }

    /// <summary>结束当前环：删除相邻重复点（含首尾），顶点数 &lt; <paramref name="minVertices"/> 时丢弃。返回是否保留。</summary>
    public bool EndRing(int minVertices = 3, bool closed = true)
    {
        Debug.Assert(_open, "no open ring");
        int s = _start[_ringCount];
        int n = _openCount;
        _openCount = 0;
        _open = false;
        Span<Point2> ring = _v.AsSpan(s, n);
        int w = n == 0 ? 0 : 1;
        for (int i = 1; i < n; i++)
        {
            if (ring[i] != ring[w - 1])
            {
                ring[w++] = ring[i];
            }
        }

        while (closed && w > 1 && ring[w - 1] == ring[0])
        {
            w--;
        }

        if (w < minVertices)
        {
            return false;
        }

        EnsureRings(_ringCount + 2);
        _ringCount++;
        _start[_ringCount] = s + w;
        return true;
    }

    /// <summary>整环追加（先去重、再按顶点数筛选，同 <see cref="EndRing"/>）。</summary>
    public bool AddRing(ReadOnlySpan<Point2> ring, int minVertices = 3, bool closed = true)
    {
        BeginRing();
        EnsureVertices(_start[_ringCount] + ring.Length);
        ring.CopyTo(_v.AsSpan(_start[_ringCount]));
        _openCount = ring.Length;
        return EndRing(minVertices, closed);
    }

    public void TruncateLast(int length)
    {
        Debug.Assert(_ringCount > 0 && length <= Length(_ringCount - 1), "invalid truncation");
        if (length == 0)
        {
            _ringCount--;
            return;
        }

        _start[_ringCount] = _start[_ringCount - 1] + length;
    }

    /// <summary>复制另一个缓冲的全部内容。</summary>
    public void CopyFrom(RingBuffer other)
    {
        Clear();
        EnsureVertices(other.VertexCount);
        EnsureRings(other.RingCount + 1);
        other._v.AsSpan(0, other.VertexCount).CopyTo(_v);
        other._start.AsSpan(0, other.RingCount + 1).CopyTo(_start);
        _ringCount = other.RingCount;
    }

    /// <summary>测试用：把有效区之外的全部存储写成哨兵值（"投毒"）。</summary>
    public void Poison()
    {
        _v.AsSpan(VertexCount).Fill(new Point2(long.MinValue / 3, long.MaxValue / 3));
        _start.AsSpan(_ringCount + 1).Fill(int.MinValue);
    }

    private void EnsureVertices(int n)
    {
        if (n > _v.Length)
        {
            Array.Resize(ref _v, Math.Max(n, _v.Length * 2));
        }
    }

    private void EnsureRings(int n)
    {
        if (n > _start.Length)
        {
            Array.Resize(ref _start, Math.Max(n, _start.Length * 2));
        }
    }
}
