using System;
using System.Buffers;
using System.Collections.Generic;
using SlicerNet.Core.Brim;
using SlicerNet.Core.Infill;
using SlicerNet.Core.Model;
using SlicerNet.Core.Paths;
using SlicerNet.Core.Slicing;
using SlicerNet.Core.Support;
using SlicerNet.Core.Walls;

namespace SlicerNet.Core.Pipeline;

/// <summary>
/// 阶段输出占用内存的估计（D-PERF-012 3.5）：按层均匀抽样，数规范字节，乘以各类输出的倍数、再加每个单元的固定开销（对象头、数组头、不进规范字节的附属数据）。
/// 倍数与固定开销由两块盘实测定出（25 个小零件、3 个瓶子）。
/// 只用来决定留不留，不影响切片结果。
/// </summary>
internal static class StageBytes
{
    private const int Samples = 64;

    internal static long Of(object output) => output switch
    {
        SliceStageOutput s => Sample(s.Slots, 2.0, 512),
        UnitSlot<SliceUnitResult>[] s => Sample<SliceUnitResult>(s, 1.3, 2560),
        UnitSlot<WallUnitResult>[] s => Sample<WallUnitResult>(s, 1.3, 768),
        UnitSlot<InfillUnitResult>[] s => Sample<InfillUnitResult>(s, 1.9, 512),
        UnitSlot<LayerToolpaths>[] s => Sample<LayerToolpaths>(s, 3.1, 0),
        SupportPlan p => OfSupport(p) * 7 / 4,
        BrimPlan b => Count(b),
        PreparedScene s => OfScene(s),
        _ => 0,
    };

    private static long Sample<T>(ReadOnlySpan<UnitSlot<T>> slots, double factor, long perSlot)
        where T : class, ICanonicalWritable
    {
        int n = Math.Min(Samples, slots.Length);
        var count = new Counter();
        var writer = new CanonicalWriter(count);
        for (int k = 0; k < n; k++)
        {
            slots[(int)((long)k * slots.Length / n)].Value?.WriteCanonical(writer);
        }

        return n == 0 ? 0 : (long)(count.Bytes * factor * slots.Length / n) + (perSlot * slots.Length);
    }

    private static long Count(BrimPlan value)
    {
        var count = new Counter();
        value.WriteCanonical(new CanonicalWriter(count));
        return count.Bytes;
    }

    private static long OfSupport(SupportPlan plan)
    {
        long total = 0;
        foreach (InstanceSupport inst in plan.Instances)
        {
            int n = Math.Min(Samples, inst.Layers.Count);
            var count = new Counter();
            var writer = new CanonicalWriter(count);
            for (int k = 0; k < n; k++)
            {
                SupportLayer layer = inst.Layers[(int)((long)k * inst.Layers.Count / n)];
                foreach (SupportArea a in layer.Areas)
                {
                    writer.WritePolygonSet(a.Region);
                }

                foreach (SupportPathUnit u in layer.Units)
                {
                    foreach (ExtrusionPath p in u.Paths)
                    {
                        p.WriteCanonical(writer);
                    }
                }
            }

            total += n == 0 ? 0 : count.Bytes * inst.Layers.Count / n;
        }

        return total;
    }

    // 同一网格的副本只算一次。
    private static long OfScene(PreparedScene scene)
    {
        long total = 0;
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (PreparedPart p in scene.Parts)
        {
            if (seen.Add(p.Mesh))
            {
                total += (p.Mesh.Vertices.Length * 48L) + (p.Mesh.Triangles.Length * 40L);
            }
        }

        return total;
    }

    /// <summary>只数字节，不留内容。</summary>
    private sealed class Counter : IBufferWriter<byte>
    {
        private byte[] _buffer = new byte[4096];

        public long Bytes { get; private set; }

        public void Advance(int count) => Bytes += count;

        public Memory<byte> GetMemory(int sizeHint = 0) => Room(sizeHint);

        public Span<byte> GetSpan(int sizeHint = 0) => Room(sizeHint);

        private byte[] Room(int sizeHint) => sizeHint <= _buffer.Length ? _buffer : _buffer = new byte[sizeHint];
    }
}
