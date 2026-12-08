using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Support;

namespace SlicerNet.Core.Paths;

/// <summary>
/// 避免跨墙空驶的逐层几何〔照 Lix `GCode/AvoidCrossingPerimeters.cpp` get_boundary / get_boundary_external、init_layer〕：
/// 一个输出层、一个实例的 lslices、<c>lslices_offset</c> 与内部边界；外部边界取本层共享的 <see cref="CrossingExternal"/>。
/// 边界只取决于本层几何（原版懒建、越出外包盒时重建，多边形不变），这里在第一次用到时求一次并缓存，可并发读。任务坐标。
/// P7 构造后只读；不进规范字节。
/// </summary>
internal sealed class CrossingGeometry
{
    private const long ScaledEpsilon = 100;

    private readonly PolygonSet _lslices;
    private readonly PolygonSet _offset;
    private readonly (long MinX, long MinY, long MaxX, long MaxY)[] _offsetBoxes;
    private readonly CrossingEdgeGrid _offsetGrid;
    private readonly (long MinX, long MinY, long MaxX, long MaxY) _gridBox;
    private readonly PolygonSet _top;
    private readonly PolygonSet? _below;
    private readonly Lazy<CrossingBoundary> _object;
    private readonly Lazy<CrossingBoundary> _support;

    /// <param name="owner">实例。</param>
    /// <param name="hasObjectLayer">本输出层该实例有物体层（否则只有支撑层，原版 <c>layer_to_print.layer()</c> 为支撑层）。</param>
    /// <param name="lslices">物体层的 lslices（各区域 R^xy 之并）；没有物体层时为空。</param>
    /// <param name="top">物体层各区域顶面填充区之并（扣出边界用）。</param>
    /// <param name="spacing">物体层周长间距（float，各非空区域 <c>flow(frPerimeter).scaled_spacing()</c> 的平均；没有区域时为缺省值）。</param>
    /// <param name="externalWidth">物体层外墙线宽平均（float；没有区域时为缺省值）。</param>
    /// <param name="defaultSpacing">物体喷嘴直径平均（float nm，原版 get_default_perimeter_spacing）。</param>
    /// <param name="hasSupport">本输出层该实例打支撑。</param>
    /// <param name="below">原版 <c>get_first_layer_bellow_printz</c>：层顶低于本层层顶 − 100 nm 的最高物体层的 lslices；没有时为 null。</param>
    internal CrossingGeometry(ObjectRef owner, bool hasObjectLayer, PolygonSet lslices, PolygonSet top, float spacing, float externalWidth, float defaultSpacing, bool hasSupport, PolygonSet? below)
    {
        Owner = owner;
        HasObjectLayer = hasObjectLayer;
        HasSupport = hasSupport;
        Spacing = spacing;
        DefaultSpacing = defaultSpacing;
        _lslices = lslices;
        _top = top;
        _below = below;

        // init_layer：lslices 依次按外墙线宽的 0.6、0.5、0.45 倍内缩，取第一个非空的结果；网格范围为 lslices 外包盒外扩 100 nm。
        PolygonSet offset = PolygonSet.Empty;
        foreach (float coeff in (ReadOnlySpan<float>)[0.6f, 0.5f, 0.45f])
        {
            offset = ClassicGeo.OffsetEx(lslices, -externalWidth * coeff);
            if (offset.Count > 0)
            {
                break;
            }
        }

        _offset = offset;
        _offsetBoxes = new (long, long, long, long)[offset.Count];
        var rings = new List<Point2[]>();
        for (int i = 0; i < offset.Count; i++)
        {
            _offsetBoxes[i] = Box(offset[i].Outer);
            rings.AddRange(offset[i].Rings());
        }

        _offsetGrid = new CrossingEdgeGrid([.. rings]);
        (long minX, long minY, long maxX, long maxY) = lslices.Count == 0 ? (0L, 0L, -1L, -1L) : Box(lslices);
        _gridBox = lslices.Count == 0 ? (0, 0, -1, -1) : (minX - ScaledEpsilon, minY - ScaledEpsilon, maxX + ScaledEpsilon, maxY + ScaledEpsilon);

        _object = new Lazy<CrossingBoundary>(() => ObjectBoundary(_lslices, _top, Spacing));
        _support = new Lazy<CrossingBoundary>(() => SupportBoundary(_below, DefaultSpacing));
    }

    public ObjectRef Owner { get; }

    public bool HasObjectLayer { get; }

    public bool HasSupport { get; }

    /// <summary>物体层周长间距（float nm）。</summary>
    public float Spacing { get; }

    /// <summary>支撑层周长间距 = 物体喷嘴直径平均（float nm；原版支撑层没有区域，取缺省值）。</summary>
    public float DefaultSpacing { get; }

    /// <summary><c>lslices_offset</c> 为空（原版此时物体层的空驶不做内部规划）。</summary>
    public bool OffsetEmpty => _offset.Count == 0;

    /// <summary>物体层的内部边界（原版 get_boundary(物体层)）。</summary>
    public CrossingBoundary Object => _object.Value;

    /// <summary>支撑层的内部边界（原版 get_boundary(支撑层)：支撑层 lslices 为空，并入下一物体层的 lslices，无顶面）。</summary>
    public CrossingBoundary Support => _support.Value;

    /// <summary>本层共享的外部数据（<see cref="CrossingLayer"/> 构造时设）。</summary>
    internal CrossingExternal? Shared { get; set; }

    /// <summary>
    /// 外部边界（原版 get_boundary_external）：本层全部实例的孔（<paramref name="supportLayer"/> 时另加各实例下层的孔），外扩半个外部周长间距；
    /// 外部周长间距没有区域可取时用本实例的缺省值。
    /// </summary>
    public CrossingBoundary External(bool supportLayer) => Shared?.Get(supportLayer, DefaultSpacing) ?? CrossingBoundary.Empty;

    /// <summary>
    /// 原版 any_expolygon_contains(lslices_offset, …, Line)：两端都在网格范围内、线段与 <c>lslices_offset</c> 的任何边都不相交（原版 segments_intersect），
    /// 且某一块的外包盒含两端、该块含起点（边上算在内）。
    /// </summary>
    public bool InsideOffset(Point2 a, Point2 b)
    {
        if (!In(_gridBox, a) || !In(_gridBox, b))
        {
            return false;
        }

        foreach (int e in _offsetGrid.EdgesAlong(a, b))
        {
            (Point2 p, Point2 q) = _offsetGrid.Segment(e);
            if (CrossingBoundary.SegmentsIntersect(p, q, a, b))
            {
                return false;
            }
        }

        for (int i = 0; i < _offset.Count; i++)
        {
            if (In(_offsetBoxes[i], a) && In(_offsetBoxes[i], b) && ContainsBorderInside(_offset[i], a))
            {
                return true;
            }
        }

        return false;
    }

    // get_boundary(物体层)：union_ex(inner_offset(lslices, 1.5·ps))，有顶面时减去 offset_ex(union_ex(顶面), −1.2·ps/2)。
    private static CrossingBoundary ObjectBoundary(PolygonSet lslices, PolygonSet top, float spacing)
    {
        PolygonSet boundary = ClassicGeo.UnionRingsEx(CrossingInnerOffset.Apply(lslices, 1.5 * spacing));
        if (top.Count > 0)
        {
            float half = spacing / 2f;
            boundary = ClassicGeo.DifferenceEx(boundary, ClassicGeo.OffsetEx(ClassicGeo.UnionEx(top), (float)(-1.2 * half)));
        }

        return CrossingBoundary.Of(boundary);
    }

    // get_boundary(支撑层)：支撑层自身 lslices 为空；并入下一物体层 lslices 的内缩后 union_ex。
    private static CrossingBoundary SupportBoundary(PolygonSet? below, float spacing)
    {
        if (below is null || below.Count == 0)
        {
            return CrossingBoundary.Empty;
        }

        return CrossingBoundary.Of(ClassicGeo.UnionRingsEx(CrossingInnerOffset.Apply(below, 1.5 * spacing)));
    }

    internal static List<List<Geo.Region.Clipper.Clipper1.IntPoint>> Paths(List<Point2[]> rings)
    {
        var paths = new List<List<Geo.Region.Clipper.Clipper1.IntPoint>>(rings.Count);
        foreach (Point2[] r in rings)
        {
            paths.Add(Geo.Region.Clipper.Clipper1Ops.ToPath(r));
        }

        return paths;
    }

    internal static Point2[] Reversed(Point2[] ring)
    {
        var r = (Point2[])ring.Clone();
        Array.Reverse(r);
        return r;
    }

    private static bool ContainsBorderInside(Polygon poly, Point2 p)
    {
        if (Predicates.PointInRing(p, poly.Outer, FillRule.NonZero) == Containment.Outside)
        {
            return false;
        }

        for (int h = 0; h < poly.HoleCount; h++)
        {
            if (Predicates.PointInRing(p, poly.Hole(h), FillRule.NonZero) == Containment.Inside)
            {
                return false;
            }
        }

        return true;
    }

    private static bool In((long MinX, long MinY, long MaxX, long MaxY) b, Point2 p) =>
        p.X >= b.MinX && p.X <= b.MaxX && p.Y >= b.MinY && p.Y <= b.MaxY;

    private static (long MinX, long MinY, long MaxX, long MaxY) Box(ReadOnlySpan<Point2> ring)
    {
        long minX = long.MaxValue, minY = long.MaxValue, maxX = long.MinValue, maxY = long.MinValue;
        foreach (Point2 p in ring)
        {
            minX = Math.Min(minX, p.X);
            minY = Math.Min(minY, p.Y);
            maxX = Math.Max(maxX, p.X);
            maxY = Math.Max(maxY, p.Y);
        }

        return (minX, minY, maxX, maxY);
    }

    private static (long MinX, long MinY, long MaxX, long MaxY) Box(PolygonSet set)
    {
        (long minX, long minY, long maxX, long maxY) = (long.MaxValue, long.MaxValue, long.MinValue, long.MinValue);
        for (int i = 0; i < set.Count; i++)
        {
            (long a, long b, long c, long d) = Box(set[i].Outer);
            minX = Math.Min(minX, a);
            minY = Math.Min(minY, b);
            maxX = Math.Max(maxX, c);
            maxY = Math.Max(maxY, d);
        }

        return (minX, minY, maxX, maxY);
    }
}

/// <summary>一个输出层的避免跨墙空驶几何：每个实例一份 <see cref="CrossingGeometry"/>，外部边界共享。P7 构造后只读；不进规范字节。</summary>
internal sealed class CrossingLayer
{
    private readonly Dictionary<ObjectRef, CrossingGeometry> _byOwner;

    /// <param name="byOwner">本层每个实例（有物体层或打支撑）的几何。</param>
    /// <param name="external">本层共享的外部数据。</param>
    internal CrossingLayer(SortedDictionary<ObjectRef, CrossingGeometry> byOwner, CrossingExternal external)
    {
        _byOwner = new Dictionary<ObjectRef, CrossingGeometry>(byOwner);
        foreach (CrossingGeometry g in byOwner.Values)
        {
            g.Shared = external;
            Front ??= g;
        }
    }

    /// <summary>原版层头的 <c>m_layer</c>（<c>layers.front()</c>）：物体次序第一个在本层有层（物体层或支撑层）的实例。</summary>
    public CrossingGeometry? Front { get; }

    /// <summary>当前访问实例的几何；<paramref name="owner"/> 为 null 或本层没有它时取 <see cref="Front"/>。</summary>
    public CrossingGeometry? For(ObjectRef? owner) => owner is ObjectRef o && _byOwner.TryGetValue(o, out CrossingGeometry? g) ? g : Front;
}

/// <summary>
/// 本层外部边界的输入（原版 get_boundary_external / get_perimeter_spacing_external）：按 (物体, 实例) 次序，
/// 每个实例本层 lslices 的孔与（本层有支撑时）下层 lslices 的孔；按物体去重的各区域周长间距。边界按（是否支撑层，周长间距）懒求并缓存，可并发读。
/// </summary>
internal sealed class CrossingExternal
{
    private readonly (Point2[][] Layer, Point2[][]? Below)[] _holes;
    private readonly long[] _spacings;
    private readonly ConcurrentDictionary<(bool Support, float Spacing), CrossingBoundary> _cache = new();

    /// <param name="holes">按 (物体, 实例) 次序：本层孔（没有物体层时为空）与下层孔（本层没有支撑时为 null），均为原环方向。</param>
    /// <param name="spacings">本层有物体层的每个物体（取其第一个实例）各非空区域的周长间距（整数 nm），按物体、区域次序。</param>
    internal CrossingExternal((Point2[][] Layer, Point2[][]? Below)[] holes, long[] spacings)
    {
        _holes = holes;
        _spacings = spacings;
    }

    /// <summary>外部边界；<paramref name="fallbackSpacing"/> 为没有区域时的周长间距（当前层物体的缺省值）。</summary>
    public CrossingBoundary Get(bool supportLayer, float fallbackSpacing)
    {
        float spacing = fallbackSpacing;
        if (_spacings.Length > 0)
        {
            spacing = 0f;
            foreach (long v in _spacings)
            {
                spacing += v;
            }

            spacing /= _spacings.Length;
        }

        return _cache.GetOrAdd((supportLayer, spacing), k => Build(k.Support, k.Spacing));
    }

    // 各实例 [本层孔, 支撑层时下层孔] 反向成逆时针，一起外扩 ps/2（斜接 3），再全部反向（法向朝外）。
    private CrossingBoundary Build(bool supportLayer, float spacing)
    {
        var holes = new List<Point2[]>();
        foreach ((Point2[][] layer, Point2[][]? below) in _holes)
        {
            foreach (Point2[] h in layer)
            {
                holes.Add(CrossingGeometry.Reversed(h));
            }

            if (supportLayer && below is not null)
            {
                foreach (Point2[] h in below)
                {
                    holes.Add(CrossingGeometry.Reversed(h));
                }
            }
        }

        if (holes.Count == 0)
        {
            return CrossingBoundary.Empty;
        }

        PolygonSet expanded = Geo.Region.Clipper.Clipper1Ops.FromPaths(Geo.Region.Clipper.Clipper1Ops.Expand(CrossingGeometry.Paths(holes), spacing / 2f, Geo.Region.Clipper.Clipper1.JoinType.jtMiter, 3.0));
        var rings = new List<Point2[]>();
        for (int i = 0; i < expanded.Count; i++)
        {
            foreach (Point2[] r in expanded[i].Rings())
            {
                rings.Add(CrossingGeometry.Reversed(r));
            }
        }

        return new CrossingBoundary([.. rings]);
    }

    /// <summary>集合各块的孔（原环方向）。</summary>
    internal static Point2[][] HolesOf(PolygonSet? set)
    {
        if (set is null)
        {
            return [];
        }

        var holes = new List<Point2[]>();
        for (int i = 0; i < set.Count; i++)
        {
            for (int h = 0; h < set[i].HoleCount; h++)
            {
                holes.Add(set[i].Hole(h).ToArray());
            }
        }

        return [.. holes];
    }
}

/// <summary>P7 求 <see cref="CrossingGeometry"/> 要用的配置：区域的墙线宽与层厚、区域外墙头的喷嘴直径（nm）。只在 <c>reduce_crossing_wall</c> 打开时给出。</summary>
internal sealed record CrossingSettings(Func<Slicing.RegionDescriptor, Walls.WallParameters> Widths, Func<Slicing.RegionDescriptor, long> NozzleNm);
