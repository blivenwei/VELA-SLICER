using System;
using System.Collections;
using System.Collections.Generic;

namespace SlicerNet.Core.Estimate;

/// <summary>
/// ScanTrace 草稿条目：以第一遍的行下标 k 为键（第二遍写出时换算为定稿行号）。由 <see cref="TraceTable"/> 按下标即时给出：
/// 各段耗时与峰值速度是表中连续存放的同一批数值的只读视图。
/// </summary>
internal readonly record struct TraceDraftEntry(int K, TraceKind Kind, ReadOnlyMemory<double> SegmentSeconds, ReadOnlyMemory<double> SegmentPeakSpeed, int Layer);

/// <summary>估时轨迹的平铺表：条目（k、种类、层、段数、段数据位置）存分页的定长结构，各段秒数与峰速存分页的 <c>double</c> 区，一条的各段连续、不跨页。只在计时线程上追加，计时结束后只读。</summary>
internal sealed class TraceTable : IReadOnlyList<TraceDraftEntry>
{
    private const int EntryPageBits = 14;
    private const int EntryPageSize = 1 << EntryPageBits;
    private const int DataPageSize = 1 << 16;

    private Entry[][] _entries;
    private int _count;
    private readonly List<double[]> _seconds;
    private readonly List<double[]> _peaks;
    private int _dataUsed = DataPageSize;

    private struct Entry
    {
        public int K;
        public int Layer;
        public int Page;
        public int Offset;
        public int Segments;
        public TraceKind Kind;
    }

    public TraceTable()
    {
        _entries = new Entry[16][];
        _seconds = [];
        _peaks = [];
    }

    private TraceTable(TraceTable data, int entryPages)
    {
        _entries = new Entry[Math.Max(1, entryPages)][];
        _seconds = data._seconds;
        _peaks = data._peaks;
        _dataUsed = data._dataUsed;
    }

    public int Count => _count;

    public TraceDraftEntry this[int index]
    {
        get
        {
            ref Entry e = ref At(index);
            return new TraceDraftEntry(e.K, e.Kind, new ReadOnlyMemory<double>(_seconds[e.Page], e.Offset, e.Segments), new ReadOnlyMemory<double>(_peaks[e.Page], e.Offset, e.Segments), e.Layer);
        }
    }

    /// <summary>第 <paramref name="index"/> 条的第一遍行下标。</summary>
    public int KAt(int index) => At(index).K;

    /// <summary>第 <paramref name="index"/> 条所在的层（0 为开打区）。</summary>
    public int LayerAt(int index) => At(index).Layer;

    /// <summary>追加一条：各段耗时 <paramref name="seconds"/> 与峰值速度 <paramref name="peaks"/>（等长、至少一段）。</summary>
    public void Add(int k, TraceKind kind, ReadOnlySpan<double> seconds, ReadOnlySpan<double> peaks, int layer)
    {
        if (seconds.Length != peaks.Length)
        {
            throw new ArgumentException("segment seconds and peak speeds must have the same length", nameof(peaks));
        }

        (int page, int offset) = Reserve(seconds.Length);
        seconds.CopyTo(_seconds[page].AsSpan(offset));
        peaks.CopyTo(_peaks[page].AsSpan(offset));
        Append(new Entry { K = k, Kind = kind, Layer = layer, Page = page, Offset = offset, Segments = seconds.Length });
    }

    /// <summary>追加一条各段耗时为 0 的条目（开打区），峰值速度照给。</summary>
    public void AddZeroSeconds(int k, TraceKind kind, ReadOnlySpan<double> peaks, int layer)
    {
        (int page, int offset) = Reserve(peaks.Length);
        _seconds[page].AsSpan(offset, peaks.Length).Clear();
        peaks.CopyTo(_peaks[page].AsSpan(offset));
        Append(new Entry { K = k, Kind = kind, Layer = layer, Page = page, Offset = offset, Segments = peaks.Length });
    }

    /// <summary>同一批段数据、各条 k 换成 <paramref name="map"/>[k] 的新表（预热回扫的换算）；有条目映射不到（&lt; 0）时为 null。</summary>
    public TraceTable? WithK(int[] map)
    {
        ArgumentNullException.ThrowIfNull(map);
        var t = new TraceTable(this, (_count >> EntryPageBits) + 1);
        for (int i = 0; i < _count; i++)
        {
            Entry e = At(i);
            int k = map[e.K];
            if (k < 0)
            {
                return null;
            }

            e.K = k;
            t.Append(e);
        }

        return t;
    }

    public IEnumerator<TraceDraftEntry> GetEnumerator()
    {
        for (int i = 0; i < _count; i++)
        {
            yield return this[i];
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private ref Entry At(int index)
    {
        if ((uint)index >= (uint)_count)
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        return ref _entries[index >> EntryPageBits][index & (EntryPageSize - 1)];
    }

    private void Append(Entry e)
    {
        int page = _count >> EntryPageBits;
        if ((_count & (EntryPageSize - 1)) == 0)
        {
            if (page == _entries.Length)
            {
                Array.Resize(ref _entries, _entries.Length * 2);
            }

            _entries[page] = new Entry[EntryPageSize];
        }

        _entries[page][_count & (EntryPageSize - 1)] = e;
        _count++;
    }

    private (int Page, int Offset) Reserve(int segments)
    {
        if (segments < 1)
        {
            throw new ArgumentException("a trace entry has at least one segment", nameof(segments));
        }

        if (_dataUsed + segments > (_seconds.Count == 0 ? 0 : _seconds[^1].Length))
        {
            int size = Math.Max(DataPageSize, segments);
            _seconds.Add(new double[size]);
            _peaks.Add(new double[size]);
            _dataUsed = 0;
        }

        int offset = _dataUsed;
        _dataUsed += segments;
        return (_seconds.Count - 1, offset);
    }
}
