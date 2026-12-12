using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;

namespace SlicerNet.Core.Slicing.MultiMaterial;

/// <summary>
/// 同一物体实例内可打印零件的打印区域号与包围盒。P3 规划时按顺序代码一次求出：区域号照原版 PrintRegion 编号〔Lix PrintApply.cpp：按体积次序逐个取配置，相同复用、否则新建〕。
/// 可打印零件的区域配置由耗材决定，所以区域号 = 该零件的耗材在 π（零件序）中首次出现的名次，不是耗材号；组合物体同一耗材而配置不同时原版另建区域，这里仍按耗材计（已知差异）。
/// 同层归属的胜负按每层面积在 <see cref="SameLayerAttribution"/> 判定；<see cref="Beats"/> 是不看面积的静态次序（区域号小者胜，同区域后出现者胜），只供层集合不同时等厚错开 (B) 的数值兜底。
/// </summary>
public sealed class OwnershipTable
{
    private readonly Dictionary<(int Object, int Instance, int Part), (int Region, BoundingBox3 Box)> _parts;

    private readonly Dictionary<(int Object, int Instance), List<PartIndex>> _byInstance;

    private OwnershipTable(Dictionary<(int, int, int), (int, BoundingBox3)> parts, Dictionary<(int, int), List<PartIndex>> byInstance)
    {
        _parts = parts;
        _byInstance = byInstance;
    }

    /// <summary>同层重叠按面积判归属（<c>enable_overlap_area_carving</c> = 1，2.4.1 / Lix 规则）；false 时排在后面的零件得（2.4.2 缺省、OrcaSlicer 2.5.2，D-CFG-015 2.4）。</summary>
    public bool AreaCarving { get; private init; }

    /// <summary>登记的零件数。</summary>
    public int PartCount => _parts.Count;

    /// <summary>由 P0 的规范化零件求出；只看可打印实例中的可打印零件。<paramref name="filamentOf"/> 给出零件的逻辑耗材（同 P3 规划的分组）。</summary>
    public static OwnershipTable Build(IReadOnlyList<PreparedPart> parts, Func<PreparedPart, FilamentId?> filamentOf, bool areaCarving = false)
    {
        ArgumentNullException.ThrowIfNull(parts);
        ArgumentNullException.ThrowIfNull(filamentOf);
        var entries = new List<(int Object, int Instance, int Part, int Region, BoundingBox3 Box)>();
        var firstSeen = new Dictionary<(int Object, int Instance), List<FilamentId?>>();
        var sorted = new List<PreparedPart>(parts.Count);
        foreach (PreparedPart p in parts)
        {
            if (p.Kind == ScenePartKind.Printable && p.InstancePrintable)
            {
                sorted.Add(p);
            }
        }

        Collections.StableSort.Sort(sorted, Comparer<PreparedPart>.Create((a, b) => a.ObjectIndex != b.ObjectIndex ? a.ObjectIndex.Value.CompareTo(b.ObjectIndex.Value)
            : a.InstanceIndex != b.InstanceIndex ? a.InstanceIndex.Value.CompareTo(b.InstanceIndex.Value) : a.PartIndex.CompareTo(b.PartIndex)));
        foreach (PreparedPart p in sorted)
        {
            if (!firstSeen.TryGetValue((p.ObjectIndex.Value, p.InstanceIndex.Value), out List<FilamentId?>? seen))
            {
                seen = [];
                firstSeen[(p.ObjectIndex.Value, p.InstanceIndex.Value)] = seen;
            }

            FilamentId? f = filamentOf(p);
            int region = seen.IndexOf(f);
            if (region < 0)
            {
                region = seen.Count;
                seen.Add(f);
            }

            entries.Add((p.ObjectIndex.Value, p.InstanceIndex.Value, p.PartIndex.Value, region, p.Mesh.Bounds()));
        }

        return FromRegions(entries, areaCarving);
    }

    /// <summary>由（物体，实例，零件，区域号，包围盒）直接建表（单元测试与 <see cref="Build"/> 共用）。</summary>
    public static OwnershipTable FromRegions(IReadOnlyList<(int Object, int Instance, int Part, int Region, BoundingBox3 Box)> entries, bool areaCarving = true)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var parts = new Dictionary<(int, int, int), (int, BoundingBox3)>();
        var byInstance = new Dictionary<(int, int), List<PartIndex>>();
        var lists = new List<List<PartIndex>>();
        foreach (var e in entries)
        {
            if (parts.TryAdd((e.Object, e.Instance, e.Part), (e.Region, e.Box)))
            {
                if (!byInstance.TryGetValue((e.Object, e.Instance), out List<PartIndex>? list))
                {
                    list = [];
                    byInstance[(e.Object, e.Instance)] = list;
                    lists.Add(list);
                }

                list.Add(new PartIndex(e.Part));
            }
            else
            {
                parts[(e.Object, e.Instance, e.Part)] = (e.Region, e.Box);
            }
        }

        foreach (List<PartIndex> list in lists)
        {
            Collections.StableSort.Sort(list);
        }

        return new OwnershipTable(parts, byInstance) { AreaCarving = areaCarving };
    }

    /// <summary>零件的打印区域号（照原版 print_object_region_id 的次序）；未登记的零件为 −1。</summary>
    public int RegionOf(ObjectIndex obj, InstanceIndex instance, PartIndex part) =>
        _parts.TryGetValue((obj.Value, instance.Value, part.Value), out (int Region, BoundingBox3 _) e) ? e.Region : -1;

    /// <summary>实例中登记的可打印零件，按零件序（π）升序。</summary>
    public IReadOnlyList<PartIndex> PartsOf(ObjectIndex obj, InstanceIndex instance) =>
        _byInstance.TryGetValue((obj.Value, instance.Value), out List<PartIndex>? list) ? list : [];

    /// <summary>两零件的包围盒是否相交（原版 overlap_in_xy 之前先按体积包围盒筛）；任一未登记为假。</summary>
    public bool BoxesIntersect(ObjectIndex obj, InstanceIndex instance, PartIndex a, PartIndex b) =>
        _parts.TryGetValue((obj.Value, instance.Value, a.Value), out (int _, BoundingBox3 Box) x)
        && _parts.TryGetValue((obj.Value, instance.Value, b.Value), out (int _, BoundingBox3 Box) y) && BoxesIntersect(x.Box, y.Box);

    /// <summary>不看面积的静态胜负（等厚错开 (B) 的残余让出用）：包围盒相交时，区域号小者胜；同区域时后出现（零件序大）者胜。包围盒不相交的对按"不胜"处理（二者不会重叠）。</summary>
    public bool Beats(ObjectIndex obj, InstanceIndex instance, PartIndex q, PartIndex p)
    {
        if (q == p || !_parts.TryGetValue((obj.Value, instance.Value, q.Value), out (int Region, BoundingBox3 Box) a)
            || !_parts.TryGetValue((obj.Value, instance.Value, p.Value), out (int Region, BoundingBox3 Box) b) || !BoxesIntersect(a.Box, b.Box))
        {
            return false;
        }

        return a.Region != b.Region ? a.Region < b.Region : q.Value > p.Value;
    }

    private static bool BoxesIntersect(BoundingBox3 a, BoundingBox3 b) =>
        !a.IsEmpty && !b.IsEmpty && a.Min.X <= b.Max.X && b.Min.X <= a.Max.X && a.Min.Y <= b.Max.Y && b.Min.Y <= a.Max.Y && a.Min.Z <= b.Max.Z && b.Min.Z <= a.Max.Z;
}
