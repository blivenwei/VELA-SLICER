using System;
using System.Collections;
using System.Collections.Generic;

namespace SlicerNet.Core.Estimate;

/// <summary><see cref="ScanTraceEntry"/> 对应命令的种类。</summary>
internal enum TraceKind : byte
{
    Move,
    Toolchange,
}

/// <summary>一条会生成预览记录的命令的计时：定稿物理行号（从 1 起）、种类、每段（G0/G1 与 <c>T</c> 一段，G2/G3 按圆弧分段）的耗时与峰值速度，以及所在层的时长。由 <see cref="ScanTrace"/> 按下标即时给出。</summary>
internal readonly record struct ScanTraceEntry(long Line, TraceKind Kind, ReadOnlyMemory<double> SegmentSeconds, ReadOnlyMemory<double> SegmentPeakSpeed, double LayerSeconds)
{
    public int Segments => SegmentSeconds.Length;
}

/// <summary>P9 发布给 P10 的时间表：条目按行号严格递增。条目不逐条建对象，存估时轨迹表、各条的定稿行号与层时长的来源，按下标即时给出。</summary>
internal sealed class ScanTrace
{
    public ScanTrace(IReadOnlyList<ScanTraceEntry> entries, double startSequenceSeconds, double totalSeconds)
    {
        ArgumentNullException.ThrowIfNull(entries);
        Validate(entries);
        Entries = entries;
        StartSequenceSeconds = startSequenceSeconds;
        TotalSeconds = totalSeconds;
    }

    /// <summary>由估时轨迹表与各条的定稿行号建：第 n 条的所在层时长 = 层 0（开打区）取 <paramref name="startSequenceSeconds"/>，其余取 <paramref name="layers"/>[层 − 1] 的时长。</summary>
    internal ScanTrace(TraceTable table, long[] lines, double startSequenceSeconds, IReadOnlyList<(double Start, double Duration)> layers, double totalSeconds)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(lines);
        ArgumentNullException.ThrowIfNull(layers);
        if (lines.Length != table.Count)
        {
            throw new ArgumentException("one final line per trace entry", nameof(lines));
        }

        var entries = new TableEntries(table, lines, startSequenceSeconds, layers);
        Validate(entries);
        Entries = entries;
        StartSequenceSeconds = startSequenceSeconds;
        TotalSeconds = totalSeconds;
    }

    public IReadOnlyList<ScanTraceEntry> Entries { get; }

    public double StartSequenceSeconds { get; }

    public double TotalSeconds { get; }

    private static void Validate(IReadOnlyList<ScanTraceEntry> entries)
    {
        long previous = 0;
        for (int i = 0; i < entries.Count; i++)
        {
            ScanTraceEntry e = entries[i];
            if (e.Segments < 1 || e.SegmentPeakSpeed.Length != e.Segments || (i > 0 && e.Line <= previous))
            {
                throw new ArgumentException("scan trace entries must have ≥ 1 segment and strictly increasing line numbers", nameof(entries));
            }

            previous = e.Line;
        }
    }

    private sealed class TableEntries(TraceTable table, long[] lines, double start, IReadOnlyList<(double Start, double Duration)> layers) : IReadOnlyList<ScanTraceEntry>
    {
        public int Count => lines.Length;

        public ScanTraceEntry this[int index]
        {
            get
            {
                TraceDraftEntry e = table[index];
                double layerSeconds = e.Layer == 0 ? start : layers[e.Layer - 1].Duration;
                return new ScanTraceEntry(lines[index], e.Kind, e.SegmentSeconds, e.SegmentPeakSpeed, layerSeconds);
            }
        }

        public IEnumerator<ScanTraceEntry> GetEnumerator()
        {
            for (int i = 0; i < lines.Length; i++)
            {
                yield return this[i];
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
