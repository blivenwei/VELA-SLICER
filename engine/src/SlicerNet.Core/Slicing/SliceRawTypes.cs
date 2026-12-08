using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;

namespace SlicerNet.Core.Slicing;

public enum PartRole : byte
{
    Printable = 0,
    Negative = 1,

    Modifier = 2,
}

public sealed class PartSection : ICanonicalWritable
{
    public PartSection(PartIndex part, PartRole role, PolygonSet section)
    {
        ArgumentNullException.ThrowIfNull(section);
        Part = part;
        Role = role;
        Section = section;
    }

    public PartIndex Part { get; }

    public PartRole Role { get; }

    public PolygonSet Section { get; }

    public void WriteCanonical(CanonicalWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteInt32(Part.Value);
        writer.WriteByte((byte)Role);
        writer.WritePolygonSet(Section);
    }
}

/// <summary>
/// 子高度截面：让出单元在较薄层切片高度上的本组零件截面，按零件存放，
/// 只供 P5a 在同一高度上判原始零件重叠，P4 不读。高度为网格坐标中的打印高度（相对 z_b）。
/// </summary>
public sealed class SubSection : ICanonicalWritable
{
    public SubSection(long sliceZNm, PartIndex part, PartRole role, PolygonSet section)
    {
        ArgumentNullException.ThrowIfNull(section);
        SliceZNm = sliceZNm;
        Part = part;
        Role = role;
        Section = section;
    }

    public long SliceZNm { get; }

    public PartIndex Part { get; }

    public PartRole Role { get; }

    public PolygonSet Section { get; }

    public void WriteCanonical(CanonicalWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteInt64(SliceZNm);
        writer.WriteInt32(Part.Value);
        writer.WriteByte((byte)Role);
        writer.WritePolygonSet(Section);
    }
}

/// <summary>
/// P3 槽位内容，每个工作单元 (r, i) 一个。<see cref="Parts"/> 含该组的可打印零件
/// 与该实例的全部负体积零件（以本组切片高度切得），按 <see cref="PartIndex"/> 升序。
/// 层报告与未截到分量的字段只要求可规范序列化。
/// </summary>
public sealed class SliceRawResult : ICanonicalWritable
{
    private readonly PartSection[] _parts;
    private readonly ICanonicalWritable[] _uncut;
    private readonly SubSection[] _subSections;

    public SliceRawResult(IReadOnlyList<PartSection> parts, ICanonicalWritable meshReport, IReadOnlyList<ICanonicalWritable> uncut, IReadOnlyList<SubSection>? subSections = null)
    {
        ArgumentNullException.ThrowIfNull(parts);
        ArgumentNullException.ThrowIfNull(meshReport);
        ArgumentNullException.ThrowIfNull(uncut);
        _parts = new PartSection[parts.Count];
        for (int i = 0; i < _parts.Length; i++)
        {
            _parts[i] = parts[i];
            if (i > 0 && _parts[i - 1].Part.CompareTo(_parts[i].Part) >= 0)
            {
                throw new ArgumentException("part sections must be strictly ascending by part index", nameof(parts));
            }
        }

        MeshReport = meshReport;
        _uncut = new ICanonicalWritable[uncut.Count];
        for (int i = 0; i < _uncut.Length; i++)
        {
            _uncut[i] = uncut[i];
        }

        _subSections = subSections is null ? [] : new SubSection[subSections.Count];
        for (int i = 0; i < _subSections.Length; i++)
        {
            _subSections[i] = subSections![i];
            if (i > 0)
            {
                SubSection a = _subSections[i - 1], b = _subSections[i];
                int c = a.SliceZNm.CompareTo(b.SliceZNm);
                if ((c != 0 ? c : a.Part.CompareTo(b.Part)) >= 0)
                {
                    throw new ArgumentException("sub-sections must be strictly ascending by (height, part index)", nameof(subSections));
                }
            }
        }
    }

    public ReadOnlySpan<PartSection> Parts => _parts;

    public ICanonicalWritable MeshReport { get; }

    public ReadOnlySpan<ICanonicalWritable> Uncut => _uncut;

    /// <summary>子高度截面（追加字段），按（高度，零件）升序；M4 与只有一种层集合时为空。</summary>
    public ReadOnlySpan<SubSection> SubSections => _subSections;

    public void WriteCanonical(CanonicalWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteCount(_parts.Length);
        foreach (PartSection p in _parts)
        {
            p.WriteCanonical(writer);
        }

        MeshReport.WriteCanonical(writer);
        writer.WriteCount(_uncut.Length);
        foreach (ICanonicalWritable u in _uncut)
        {
            u.WriteCanonical(writer);
        }

        // 追加字段写在末尾，空时也写长度 0（同一类型只有一种字节格式）。
        writer.WriteCount(_subSections.Length);
        foreach (SubSection sub in _subSections)
        {
            sub.WriteCanonical(writer);
        }
    }
}
