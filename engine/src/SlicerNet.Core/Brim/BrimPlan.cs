using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;

namespace SlicerNet.Core.Brim;

/// <summary>一圈物体 brim：闭合环，逆时针，终点不重复首点；<see cref="Parent"/> 为严格包含它的最小一圈（-1 为根）；圈序即出线顺序（原版 union_pt_chained_outside_in）。</summary>
public sealed class BrimLoop
{
    private readonly Point2[] _points;

    public BrimLoop(Point2[] points, int parent)
    {
        ArgumentNullException.ThrowIfNull(points);
        _points = points;
        Parent = parent;
    }

    public ReadOnlySpan<Point2> Points => _points;

    /// <summary>同一实例内包含本圈的最小一圈的下标；-1 表示没有（嵌套链的最外圈）。</summary>
    public int Parent { get; }
}

/// <summary>一个实例的物体 brim：归属实例 <see cref="Owner"/> 随 brim 区一起产出（扣除重叠时定），耗材为该物体唯一的 brim 耗材。</summary>
public sealed class InstanceBrim
{
    private readonly BrimLoop[] _loops;

    public InstanceBrim(ObjectRef owner, FilamentId filament, PolygonSet zone, IReadOnlyList<BrimLoop> loops, Int128 clippedArea2)
    {
        ArgumentNullException.ThrowIfNull(zone);
        ArgumentNullException.ThrowIfNull(loops);
        Owner = owner;
        Filament = filament;
        Zone = zone;
        _loops = new BrimLoop[loops.Count];
        for (int i = 0; i < _loops.Length; i++)
        {
            _loops[i] = loops[i];
        }

        ClippedArea2 = clippedArea2;
    }

    public ObjectRef Owner { get; }

    public FilamentId Filament { get; }

    /// <summary>扣除重叠、剔除孤立块与可打印区裁剪之后的 brim 区（任务坐标）。</summary>
    public PolygonSet Zone { get; }

    public ReadOnlySpan<BrimLoop> Loops => _loops;

    /// <summary>被可打印区裁掉的面积（2 倍，nm²）；&gt; 0 时报 <c>W-BRIM-CLIPPED</c>。</summary>
    public Int128 ClippedArea2 { get; }

    /// <summary>
    /// 这份 brim 所属的实例（升序，首个即 <see cref="Owner"/>）；<c>combine_brims</c> 合并时多于一个，在其中第一个来访的实例首次访问时打一次
    /// （照 Lix GCode.cpp：一份合并 brim 打过即全部实例记为已打）。
    /// </summary>
    public IReadOnlyList<ObjectRef> Members
    {
        get => _members ?? [Owner];
        init => _members = value is { Count: > 0 } ? value : null;
    }

    private readonly IReadOnlyList<ObjectRef>? _members;

    /// <summary>合并 brim（多于一个实例）。</summary>
    public bool Combined => Members.Count > 1;
}

/// <summary>PB 阶段的输出：按实例 ID 升序，不需要 brim 的实例不出项。线宽、线距、层厚全盘统一。</summary>
public sealed class BrimPlan : ICanonicalWritable
{
    private readonly InstanceBrim[] _instances;

    public BrimPlan(long lineWidthNm, long spacingNm, long heightNm, IReadOnlyList<InstanceBrim> instances)
    {
        ArgumentNullException.ThrowIfNull(instances);
        LineWidthNm = lineWidthNm;
        SpacingNm = spacingNm;
        HeightNm = heightNm;
        _instances = new InstanceBrim[instances.Count];
        for (int i = 0; i < _instances.Length; i++)
        {
            _instances[i] = instances[i];
            if (i > 0 && _instances[i - 1].Owner.CompareTo(_instances[i].Owner) >= 0)
            {
                throw new ArgumentException("brim instances must be in ascending instance order (D-BRIM-001 2.1)", nameof(instances));
            }
        }
    }

    /// <summary>没有任何 brim（<c>no_brim</c>，或全部实例宽度为 0）。</summary>
    public static BrimPlan Empty { get; } = new(0, 0, 0, []);

    public long LineWidthNm { get; }

    public long SpacingNm { get; }

    /// <summary>brim 路径的层厚 h₀（首层层厚）。</summary>
    public long HeightNm { get; }

    /// <summary>每圈末端剪去的长度（<c>seam_gap</c> 的绝对值，nm）〔Lix GCode.cpp extrude_loop 的 clip_end〕。</summary>
    public long LoopClipNm { get; init; }

    public ReadOnlySpan<InstanceBrim> Instances => _instances;

    /// <summary>某实例的 brim（合并 brim 对其每个实例都返回同一份）；没有返回 null。</summary>
    public InstanceBrim? Of(ObjectRef owner)
    {
        foreach (InstanceBrim b in _instances)
        {
            if (b.Owner == owner)
            {
                return b;
            }

            if (b.Combined)
            {
                foreach (ObjectRef m in b.Members)
                {
                    if (m == owner)
                    {
                        return b;
                    }
                }
            }
        }

        return null;
    }

    /// <summary>合并 brim 的实例分组（实例 → 同组全部实例）；没有合并 brim 时为空。</summary>
    public IReadOnlyDictionary<ObjectRef, IReadOnlyList<ObjectRef>> CombinedGroups()
    {
        var d = new Dictionary<ObjectRef, IReadOnlyList<ObjectRef>>();
        foreach (InstanceBrim b in _instances)
        {
            if (b.Combined)
            {
                foreach (ObjectRef m in b.Members)
                {
                    d[m] = b.Members;
                }
            }
        }

        return d;
    }

    /// <summary>两份计划逐项相同（规范字节加不进规范字节的裁掉面积）。</summary>
    internal bool SameAs(BrimPlan other)
    {
        if (_instances.Length != other._instances.Length)
        {
            return false;
        }

        for (int i = 0; i < _instances.Length; i++)
        {
            if (_instances[i].ClippedArea2 != other._instances[i].ClippedArea2)
            {
                return false;
            }
        }

        return Bytes(this).AsSpan().SequenceEqual(Bytes(other));

        static byte[] Bytes(BrimPlan p)
        {
            var buffer = new System.Buffers.ArrayBufferWriter<byte>();
            p.WriteCanonical(new CanonicalWriter(buffer));
            return buffer.WrittenSpan.ToArray();
        }
    }

    public void WriteCanonical(CanonicalWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteInt64(LineWidthNm);
        writer.WriteInt64(SpacingNm);
        writer.WriteInt64(HeightNm);
        writer.WriteInt64(LoopClipNm);
        writer.WriteCount(_instances.Length);
        foreach (InstanceBrim b in _instances)
        {
            writer.WriteInt32(b.Owner.ObjectIndex.Value);
            writer.WriteInt32(b.Owner.Instance.Value);
            writer.WriteInt32(b.Filament.Value);
            writer.WritePolygonSet(b.Zone);
            writer.WriteCount(b.Loops.Length);
            foreach (BrimLoop l in b.Loops)
            {
                writer.WritePoints(l.Points);
                writer.WriteInt32(l.Parent);
            }

            if (b.Combined)
            {
                // 合并 brim 才写实例表（不合并时字节与原格式相同）。
                writer.WriteCount(b.Members.Count);
                foreach (ObjectRef m in b.Members)
                {
                    writer.WriteInt32(m.ObjectIndex.Value);
                    writer.WriteInt32(m.Instance.Value);
                }
            }
        }
    }
}
