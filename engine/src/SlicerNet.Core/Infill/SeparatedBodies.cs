using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Mdl;
using SlicerNet.Core.Model;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.Infill;

/// <summary>
/// 分离填充的三维连通体〔照 Lix PrintObject.cpp prepare_infill〕：实例逐层的 lslices 岛之间，
/// 相邻两层包围盒相交且多边形之交非空的岛并为一体（并查集）；每体的包围盒为其全部岛包围盒（外环）之并，每个岛记下所在体的包围盒
/// （原版 <c>lslices_separated_component_bboxes</c>）。快路径：物体的可打印零件不多于一个且该零件网格不可拆时不求，填充原点照旧。
/// 按实例惰性求一次，线程安全。
/// </summary>
internal sealed class SeparatedBodies
{
    private readonly LayerSlices _lslices;
    private readonly Func<int, bool>? _multiBody;
    private readonly CancellationToken _ct;
    private readonly ConcurrentDictionary<(int Obj, int Inst), Lazy<Dictionary<PolygonSet, BodyLayer>>> _tables = new();

    internal SeparatedBodies(LayerSlices lslices, Func<int, bool>? multiBody, CancellationToken ct)
    {
        _lslices = lslices;
        _multiBody = multiBody;
        _ct = ct;
    }

    /// <summary>
    /// 原版 <c>is_separable_infill_pattern</c>〔照 Lix PrintConfig.hpp〕：对齐原点随填充包围盒的图案。
    /// 按绝对坐标求值（gyroid、TPMS、蜂窝、交叉等）或按形状自身（同心）的图案不在内。
    /// </summary>
    internal static bool IsSeparable(InfillPattern pattern) => pattern is
        InfillPattern.Rectilinear or InfillPattern.AlignedRectilinear or InfillPattern.ZigZag or InfillPattern.CrossZag or InfillPattern.LockedZag
        or InfillPattern.Grid or InfillPattern.Triangles or InfillPattern.Stars or InfillPattern.Cubic or InfillPattern.QuarterCubic
        or InfillPattern.LateralHoneycomb or InfillPattern.LateralLattice or InfillPattern.HilbertCurve or InfillPattern.ArchimedeanChords
        or InfillPattern.OctagramSpiral;

    /// <summary>
    /// 原版快路径的判据〔照 Lix PrintObject.cpp〕：可打印零件（未知类型计入）多于一个，或只有一个而其网格可拆（<c>is_splittable</c>）。
    /// </summary>
    internal static bool IsMultiBody(ModelObject o)
    {
        ArgumentNullException.ThrowIfNull(o);
        Part? first = null;
        int parts = 0;
        foreach (Part p in o.Parts)
        {
            if (p.Kind is PartKind.Printable or PartKind.Unknown)
            {
                parts++;
                first = p;
            }
        }

        return parts > 1 || (first is not null && MeshSplit.IsSplittable(first));
    }

    /// <summary>
    /// 实例 <paramref name="inst"/> 在层顶 <paramref name="topNm"/> 的岛与所在体包围盒；物体只有一块（快路径）、没有该层或该层不在表中时为 null。
    /// </summary>
    internal BodyLayer? At(ObjectRef inst, long topNm)
    {
        if (_multiBody is not null && !_multiBody(inst.ObjectIndex.Value))
        {
            return null;
        }

        if (_lslices.At(inst, topNm) is not { } ls)
        {
            return null;
        }

        Dictionary<PolygonSet, BodyLayer> table = _tables.GetOrAdd(
            (inst.ObjectIndex.Value, inst.Instance.Value),
            _ => new Lazy<Dictionary<PolygonSet, BodyLayer>>(() => Build(inst), LazyThreadSafetyMode.ExecutionAndPublication)).Value;
        return table.TryGetValue(ls, out BodyLayer? layer) ? layer : null;
    }

    private Dictionary<PolygonSet, BodyLayer> Build(ObjectRef inst)
    {
        List<PolygonSet> layers = _lslices.AllLayers(inst);
        int nl = layers.Count;
        var offset = new int[nl + 1]; // 每层第一个岛的扁平序号（原版 offset）
        var boxes = new BoundingBox2[nl][];
        for (int i = 0; i < nl; i++)
        {
            offset[i + 1] = offset[i] + layers[i].Count;
            boxes[i] = new BoundingBox2[layers[i].Count];
            for (int a = 0; a < layers[i].Count; a++)
            {
                boxes[i][a] = BoundingBox2.Of(layers[i][a].Outer); // 原版 lslices_bboxes = get_extents(ExPolygon)，即外环包围盒
            }
        }

        int nreg = offset[nl];
        var parent = new int[nreg];
        for (int i = 0; i < nreg; i++)
        {
            parent[i] = i;
        }

        int Find(int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }

            return x;
        }

        // 相邻两层：包围盒相交（含相接，原版 BoundingBox::overlap）、尚未同体、且多边形之交非空时并为一体。
        var geo = new InfillGeometry(null, _ct);
        for (int i = 0; i + 1 < nl; i++)
        {
            _ct.ThrowIfCancellationRequested();
            for (int a = 0; a < layers[i].Count; a++)
            {
                for (int b = 0; b < layers[i + 1].Count; b++)
                {
                    if (!InfillGeometry.BoxesOverlap(boxes[i][a], boxes[i + 1][b]))
                    {
                        continue;
                    }

                    int ra = Find(offset[i] + a), rb = Find(offset[i + 1] + b);
                    if (ra != rb && geo.Inter(InfillGeometry.Island(layers[i], a), InfillGeometry.Island(layers[i + 1], b)).Count > 0)
                    {
                        parent[ra] = rb;
                    }
                }
            }
        }

        // 每体的包围盒（按并查集根）与每岛所在体的包围盒。
        var body = new BoundingBox2[nreg];
        Array.Fill(body, BoundingBox2.Empty);
        for (int i = 0; i < nl; i++)
        {
            for (int a = 0; a < layers[i].Count; a++)
            {
                int r = Find(offset[i] + a);
                body[r] = Merge(body[r], boxes[i][a]);
            }
        }

        var table = new Dictionary<PolygonSet, BodyLayer>(nl, ReferenceEqualityComparer.Instance);
        for (int i = 0; i < nl; i++)
        {
            var bodies = new BoundingBox2[layers[i].Count];
            for (int a = 0; a < bodies.Length; a++)
            {
                bodies[a] = body[Find(offset[i] + a)];
            }

            table.TryAdd(layers[i], new BodyLayer(layers[i], boxes[i], bodies));
        }

        return table;
    }

    private static BoundingBox2 Merge(BoundingBox2 a, BoundingBox2 b) => b.IsEmpty ? a : a.Include(b.Min).Include(b.Max);
}

/// <summary>一层的 lslices 岛、各岛包围盒与所在体的包围盒（同序）。</summary>
internal sealed class BodyLayer(PolygonSet islands, BoundingBox2[] islandBoxes, BoundingBox2[] bodyBoxes)
{
    internal PolygonSet Islands { get; } = islands;

    internal BoundingBox2[] IslandBoxes { get; } = islandBoxes;

    internal BoundingBox2[] BodyBoxes { get; } = bodyBoxes;
}

/// <summary>
/// 一个单元（层）的分离填充原点〔照 Lix Fill.cpp infill_bounding_box〕：
/// 填充块取与之相交面积最大的 lslices 岛（面积严格更大才替换，次序同岛序），原点取该岛所在体包围盒的中心。原版把物体包围盒平移到该中心，
/// 宽高不变；本引擎的填充坐标系以实例锚点 P_I（原版物体坐标系原点）为原点，所以新原点 = P_I + trunc((min − P_I + max − P_I) / 2)
/// （原版 <c>BoundingBox::center</c> 整数除法向零截断）。没有相交的岛时原点不变。
/// </summary>
internal sealed class SeparatedOrigin(BodyLayer layer, Point2 objectOrigin)
{
    internal Point2 For(InfillGeometry geo, PolygonSet comp, Point2 fallback)
    {
        BoundingBox2 cb = InfillGeometry.Box(comp);
        Int128 best = 0;
        Point2 result = fallback;
        for (int i = 0; i < layer.Islands.Count; i++)
        {
            if (!InfillGeometry.BoxesOverlap(cb, layer.IslandBoxes[i]))
            {
                continue; // 包围盒不相交则交为空，面积 0 不替换
            }

            Int128 overlap = Exact.Area2(geo.Inter(InfillGeometry.Island(layer.Islands, i), comp));
            if (overlap > best)
            {
                best = overlap;
                BoundingBox2 b = layer.BodyBoxes[i];
                result = new Point2(
                    objectOrigin.X + (((b.Min.X - objectOrigin.X) + (b.Max.X - objectOrigin.X)) / 2),
                    objectOrigin.Y + (((b.Min.Y - objectOrigin.Y) + (b.Max.Y - objectOrigin.Y)) / 2));
            }
        }

        return result;
    }
}
