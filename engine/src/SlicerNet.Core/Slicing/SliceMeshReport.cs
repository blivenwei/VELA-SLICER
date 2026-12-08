using System;
using System.Collections.Generic;
using SlicerNet.Core.Model;

namespace SlicerNet.Core.Slicing;

/// <summary>
/// 一个未截到的流形连通分量（<c>SliceRawResult.Uncut</c> 的元素）。槽位内按（PartIndex，分量号）排列。
/// </summary>
public sealed class UncutComponent : ICanonicalWritable
{
    public UncutComponent(PartIndex part, int component, long zLowNm, long zHighNm)
    {
        Part = part;
        Component = component;
        ZLowNm = zLowNm;
        ZHighNm = zHighNm;
    }

    public PartIndex Part { get; }

    /// <summary>规范化后的分量号（按分量内最小三角形序号编号）。</summary>
    public int Component { get; }

    /// <summary>分量的 z 范围（网格坐标，任务平移后）。</summary>
    public long ZLowNm { get; }

    public long ZHighNm { get; }

    public void WriteCanonical(CanonicalWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteInt32(Part.Value);
        writer.WriteInt32(Component);
        writer.WriteInt64(ZLowNm);
        writer.WriteInt64(ZHighNm);
    }
}

public sealed record PartLayerReport(PartIndex Part, long MeshZNm, LayerReport Report);

public sealed class SliceMeshReport : ICanonicalWritable
{
    private readonly PartLayerReport[] parts;

    public SliceMeshReport(IReadOnlyList<PartLayerReport> parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        this.parts = new PartLayerReport[parts.Count];
        for (int i = 0; i < this.parts.Length; i++)
        {
            this.parts[i] = parts[i];
        }
    }

    public ReadOnlySpan<PartLayerReport> Parts => parts;

    public void WriteCanonical(CanonicalWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteCount(parts.Length);
        foreach (PartLayerReport p in parts)
        {
            LayerReport r = p.Report;
            writer.WriteInt32(p.Part.Value);
            writer.WriteInt64(p.MeshZNm);
            writer.WriteInt32(r.Segments);
            writer.WriteInt32(r.RawRings);
            writer.WriteInt32(r.OpenChainsAfterL0);
            writer.WriteInt32(r.L1Connections);
            writer.WriteInt64(r.L1Length);
            writer.WriteInt32(r.L2Dropped);
            writer.WriteInt64(r.L2DroppedLength);
            writer.WriteInt32(r.L2Closed);
            writer.WriteInt64(r.L2ClosedLength);
            writer.WriteInt32(r.UntrustedRings);
            writer.WriteInt32(r.PatchRings);
            writer.WriteBool(r.Overlap);
        }
    }
}
