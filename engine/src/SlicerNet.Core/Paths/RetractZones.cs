using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.Paths;

/// <summary>
/// 一个输出层的回抽免判几何（原版 needs_retraction、RetractWhenCrossingPerimeters）：按实例给出内部块（各区域 R^xy 减去未外扩顶底面后的连通块，逐块、不跨区域合并）与支撑岛
/// （本层该实例已出路径的支撑面之并的连通块），每块带外包盒；另给"区域 → 稀疏密度 &gt; 0"表。任务坐标（与路径同一套）。P7 构造后只读；不进规范字节。
/// </summary>
public sealed class RetractZones
{
    private readonly Dictionary<ObjectRef, InstanceZones> _byOwner;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(ObjectRef, Point2, Point2, bool), (bool Inside, PathSource? Region)> _memo = new();
    private readonly HashSet<(int Group, int GroupLayer, int Region, int Config)> _densityPositive;

    private RetractZones(Dictionary<ObjectRef, InstanceZones> byOwner, HashSet<(int, int, int, int)> densityPositive)
    {
        _byOwner = byOwner;
        _densityPositive = densityPositive;
    }

    /// <summary>没有任何块（测试图、无填充无支撑）。</summary>
    public static RetractZones Empty { get; } = new([], []);

    private sealed class Zone(PolygonSet shape, (int, int, int, int)? region)
    {
        public PolygonSet Shape { get; } = shape;

        public (int Group, int GroupLayer, int Region, int Config)? Region { get; } = region;

        public long MinX { get; } = Bounds(shape).MinX;

        public long MinY { get; } = Bounds(shape).MinY;

        public long MaxX { get; } = Bounds(shape).MaxX;

        public long MaxY { get; } = Bounds(shape).MaxY;
    }

    private sealed class InstanceZones
    {
        public List<Zone> Internal { get; } = [];

        public List<Zone> Support { get; } = [];
    }

    internal static RetractZones Build(IReadOnlyList<LayerPathUnit> units, IReadOnlyDictionary<ObjectRef, PolygonSet>? support)
    {
        ArgumentNullException.ThrowIfNull(units);
        var byOwner = new Dictionary<ObjectRef, InstanceZones>();
        var density = new HashSet<(int, int, int, int)>();
        InstanceZones Of(ObjectRef o)
        {
            if (!byOwner.TryGetValue(o, out InstanceZones? z))
            {
                z = new InstanceZones();
                byOwner.Add(o, z);
            }

            return z;
        }

        foreach (LayerPathUnit unit in units)
        {
            IReadOnlyList<IReadOnlyList<Infill.InternalBlock>> areas = unit.Infill.InternalAreas;
            if (areas.Count != unit.Regions.Length)
            {
                continue;
            }

            for (int j = 0; j < areas.Count; j++)
            {
                RegionDescriptor d = unit.Regions[j];
                foreach (Infill.InternalBlock block in areas[j])
                {
                    // 只含稀疏密度 > 0 的区域 / 墙组成员（P6 已筛）；成员各自成块、各自一个密度键（原版每个成员是单独的打印区域）。
                    var key = (unit.Unit.Group.Value, unit.Unit.GroupLayer, j, (block.Config ?? d.Config).Index); // 与路径来源同一表项：成员填充为成员表项，其余为区域领头表项
                    density.Add(key);
                    InstanceZones z = Of(new ObjectRef(d.ObjectIndex, d.Instance));
                    for (int c = 0; c < block.Area.Count; c++)
                    {
                        z.Internal.Add(new Zone(PolygonSet.Create([block.Area[c]]), key));
                    }
                }
            }
        }

        if (support is not null)
        {
            foreach ((ObjectRef o, PolygonSet set) in support)
            {
                InstanceZones z = Of(o);
                for (int c = 0; c < set.Count; c++)
                {
                    z.Support.Add(new Zone(PolygonSet.Create([set[c]]), null));
                }
            }
        }

        return byOwner.Count == 0 && density.Count == 0 ? Empty : new RetractZones(byOwner, density);
    }

    /// <summary>放掉逐空驶的记忆表：输出留给下一次切片时（D-PERF-012）不带着它，免得每切一次多一批端点。</summary>
    internal void ForgetTravels() => _memo.Clear();

    /// <summary>本层自动抬升的悬垂区（各实例层顶在原版 z 范围内各层的 loverhangs），按需求出；null 时没有。</summary>
    private Lazy<IReadOnlyList<PolygonSet>>? _liftOverhangs;

    /// <summary>带上本层自动抬升悬垂区（<see cref="ThroughOverhang"/>）的副本；悬垂区第一次用到时才求。</summary>
    internal RetractZones WithLiftOverhangs(Func<IReadOnlyList<PolygonSet>> overhangs) =>
        new(_byOwner, _densityPositive) { _liftOverhangs = new Lazy<IReadOnlyList<PolygonSet>>(overhangs) };

    /// <summary>先行求出本层自动抬升悬垂区（写出阶段的先行线程调用）：与第一次用到时求出的是同一结果（<see cref="Lazy{T}"/> 只求一次）；求值失败时异常留在 <see cref="Lazy{T}"/> 里，写出线程用到时照原样抛出。</summary>
    internal void PrefetchLiftOverhangs()
    {
        if (_liftOverhangs is { IsValueCreated: false } lazy)
        {
            try
            {
                _ = lazy.Value;
            }
#pragma warning disable CA1031 // 先行只是调度：异常已缓存在 Lazy 中，写出线程用到时在原处抛出。
            catch (Exception)
#pragma warning restore CA1031
            {
            }
        }
    }

    /// <summary>
    /// 自动抬升（Auto Lift）是否改走螺旋（原版 needs_retraction 的 is_through_overhang）：线段 a → b（空驶第一段截到 z_hop ÷ tan(travel_slope) 之后）
    /// 与本层悬垂区（各物体层顶在 [z − 0.4, z] 内各层的 loverhangs）有交即为真。
    /// </summary>
    public bool ThroughOverhang(Point2 a, Point2 b)
    {
        if (_liftOverhangs is null || a == b)
        {
            return false;
        }

        long sx0 = Math.Min(a.X, b.X), sx1 = Math.Max(a.X, b.X), sy0 = Math.Min(a.Y, b.Y), sy1 = Math.Max(a.Y, b.Y);
        foreach (PolygonSet set in _liftOverhangs.Value)
        {
            for (int i = 0; i < set.Count; i++)
            {
                long minX = long.MaxValue, minY = long.MaxValue, maxX = long.MinValue, maxY = long.MinValue;
                foreach (Point2 p in set[i].Outer)
                {
                    minX = Math.Min(minX, p.X);
                    minY = Math.Min(minY, p.Y);
                    maxX = Math.Max(maxX, p.X);
                    maxY = Math.Max(maxY, p.Y);
                }

                if (maxX < sx0 || minX > sx1 || maxY < sy0 || minY > sy1)
                {
                    continue;
                }

                PolylineSet inside = RegionOps.ClipPolylines(PolylineInput.FromLines([[a, b]]), RingInput.FromSet(PolygonSet.Create([set[i]])), FillRule.NonZero, ClipKeep.Inside, default);
                if (inside.Count > 0)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>区域（P6 单元的区域下标；有墙组成员时按成员配置）的稀疏密度是否 &gt; 0。</summary>
    public bool DensityPositive(PathSource source) => _densityPositive.Contains((source.Group.Value, source.GroupLayer, source.Region, source.Config?.Index ?? -1));

    /// <summary>空驶 a → b 是否整条落在实例 <paramref name="owner"/> 的某个内部块内；是时给出该块所属区域。外包盒只做必要条件筛选，判定为"线段减去该块为空"（精确几何，边界上的部分算在内）。</summary>
    public bool InsideInternal(ObjectRef owner, Point2 a, Point2 b, out PathSource? region)
    {
        region = null;
        if (!_byOwner.TryGetValue(owner, out InstanceZones? z))
        {
            return false;
        }

        // 写出器与层时间模型对同一次空驶各问一次，记下结果（纯函数，结果只取决于几何）。
        if (_memo.TryGetValue((owner, a, b, false), out (bool Inside, PathSource? Region) hit))
        {
            region = hit.Region;
            return hit.Inside;
        }

        bool inside = InsideInternalCore(z, a, b, out region);
        _memo.TryAdd((owner, a, b, false), (inside, region));
        return inside;
    }

    private static bool InsideInternalCore(InstanceZones z, Point2 a, Point2 b, out PathSource? region)
    {
        region = null;

        foreach (Zone zone in z.Internal)
        {
            if (Contains(zone, a, b))
            {
                (int g, int gl, int r, int cfg) = zone.Region!.Value;
                region = new PathSource(new RegionGroupId(g), gl, r) { Config = new RegionConfigRef(cfg) };
                return true;
            }
        }

        return false;
    }

    /// <summary>折线空驶（避免跨墙空驶规划的结果）是否整条落在实例 <paramref name="owner"/> 的某一个内部块内（原版 travel_inside_internal_regions：diff_pl(折线, 块)
    /// 为空）；是时给出该块所属区域。</summary>
    public bool InsideInternal(ObjectRef owner, IReadOnlyList<Point2> path, out PathSource? region)
    {
        ArgumentNullException.ThrowIfNull(path);
        region = null;
        if (!_byOwner.TryGetValue(owner, out InstanceZones? z))
        {
            return false;
        }

        foreach (Zone zone in z.Internal)
        {
            if (ContainsAll(zone, path))
            {
                (int g, int gl, int r, int cfg) = zone.Region!.Value;
                region = new PathSource(new RegionGroupId(g), gl, r) { Config = new RegionConfigRef(cfg) };
                return true;
            }
        }

        return false;
    }

    /// <summary>折线空驶是否整条落在实例 <paramref name="owner"/> 的某一个支撑岛内（原版 <c>support_island.contains(travel)</c>）。</summary>
    public bool InsideSupport(ObjectRef owner, IReadOnlyList<Point2> path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!_byOwner.TryGetValue(owner, out InstanceZones? z))
        {
            return false;
        }

        foreach (Zone zone in z.Support)
        {
            if (ContainsAll(zone, path))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsAll(Zone zone, IReadOnlyList<Point2> path)
    {
        for (int i = 1; i < path.Count; i++)
        {
            if (!Contains(zone, path[i - 1], path[i]))
            {
                return false;
            }
        }

        return path.Count > 1;
    }

    /// <summary>空驶 a → b 是否整条落在实例 <paramref name="owner"/> 的某个支撑岛内。</summary>
    public bool InsideSupport(ObjectRef owner, Point2 a, Point2 b)
    {
        if (!_byOwner.TryGetValue(owner, out InstanceZones? z) || z.Support.Count == 0)
        {
            return false;
        }

        if (_memo.TryGetValue((owner, a, b, true), out (bool Inside, PathSource? Region) hit))
        {
            return hit.Inside;
        }

        bool inside = false;
        foreach (Zone zone in z.Support)
        {
            if (Contains(zone, a, b))
            {
                inside = true;
                break;
            }
        }

        _memo.TryAdd((owner, a, b, true), (inside, null));
        return inside;
    }

    private static bool Contains(Zone zone, Point2 a, Point2 b)
    {
        if (Math.Min(a.X, b.X) < zone.MinX || Math.Max(a.X, b.X) > zone.MaxX || Math.Min(a.Y, b.Y) < zone.MinY || Math.Max(a.Y, b.Y) > zone.MaxY)
        {
            return false;
        }

        // 快判（精确整数谓词）：线段与块边界没有任何公共点时，整条在内 ⇔ 起点在内。与边有公共点（交叉、端点落在边上、
        // 顶点落在线段上、共线重叠）时一律交给库的开放路径差集（与原版 diff_pl 同一语义：零宽毛刺处的交叉按库的结果，不按几何交叉判）。
        Polygon poly = zone.Shape[0];
        bool touch = a == b; // 退化线段交给库（库丢弃零长开放路径，结果为空差集），与库的结果一致
        for (int r = -1; r < poly.HoleCount && !touch; r++)
        {
            touch = SegmentTouchesRing(a, b, r < 0 ? poly.Outer : poly.Hole(r));
        }

        if (!touch)
        {
            if (Predicates.PointInRing(a, poly.Outer, FillRule.NonZero) != Containment.Inside)
            {
                return false;
            }

            for (int h = 0; h < poly.HoleCount; h++)
            {
                if (Predicates.PointInRing(a, poly.Hole(h), FillRule.NonZero) != Containment.Outside)
                {
                    return false;
                }
            }

            return true;
        }

        // 端点明确在块外：库的差集至少留下端点到第一个交点那一段（长度 > 余量，取整后仍是两个不同的点），结果必不为空，不必过库。
        // 只省去库调用，判定与库的结果相同；端点在边上、离边太近或在块内时照旧交给库。只在坐标域内用快判：域外的输入照旧交给库，由库按原样报域错误。
        if (a != b && CoordinateDomain.Contains(a) && CoordinateDomain.Contains(b) && (ClearlyOutside(poly, a) || ClearlyOutside(poly, b)))
        {
            return false;
        }

        PolylineSet outside = RegionOps.ClipPolylines(PolylineInput.FromLines([[a, b]]), RingInput.FromSet(zone.Shape), FillRule.NonZero, ClipKeep.Outside, default);
        return outside.Count == 0;
    }

    /// <summary>点到块边界的最小距离须大于此值（nm）才算"明确在块外"：库求交点后取整最多偏 √2/2 nm，余量取 4 nm。</summary>
    private const long ClearanceNm = 4;

    /// <summary>
    /// 点 <paramref name="p"/> 是否明确在块外：各环（库只装入不少于 3 点的环，这里全部计入，只会更保守）的卷绕数之和为 0（NonZero 规则下在外），
    /// 不在任何边上，且到每条边的距离都大于 <see cref="ClearanceNm"/>（精确整数运算）；环有顶点在坐标域外时为假。调用方另保证 <paramref name="p"/> 在域内。
    /// </summary>
    internal static bool ClearlyOutside(Polygon poly, Point2 p)
    {
        int total = 0;
        for (int r = -1; r < poly.HoleCount; r++)
        {
            ReadOnlySpan<Point2> ring = r < 0 ? poly.Outer : poly.Hole(r);
            if (!FarFromRing(p, ring) || Predicates.Winding(p, ring, out int w)) // 先查距离与坐标域，域外的环不进卷绕数
            {
                return false;
            }

            total += w;
        }

        return total == 0;
    }

    /// <summary>
    /// 点到闭合环每条边（线段）的距离都大于 <see cref="ClearanceNm"/>：距离平方与余量平方按整数比较，全部乘积用 <see cref="Int128"/>（坐标差可近 2^32）；
    /// 叉积绝对值超过 2^62 时必远大于余量 × 边长（边长 &lt; 2^34），不再平方（避免 Int128 溢出）。
    /// </summary>
    private static bool FarFromRing(Point2 p, ReadOnlySpan<Point2> ring)
    {
        const long c2 = ClearanceNm * ClearanceNm;
        Int128 crossLimit = Int128.One << 62;
        int n = ring.Length;
        for (int i = 0; i < n; i++)
        {
            Point2 u = ring[i];
            Point2 v = ring[i + 1 == n ? 0 : i + 1];
            if (!CoordinateDomain.Contains(u))
            {
                return false; // 域外的块照旧交给库（由库按原样报域错误）
            }

            Int128 dx = (Int128)v.X - u.X, dy = (Int128)v.Y - u.Y, px = (Int128)p.X - u.X, py = (Int128)p.Y - u.Y;
            Int128 dot = (px * dx) + (py * dy);
            Int128 len2 = (dx * dx) + (dy * dy);
            if (dot <= 0 || len2 == 0)
            {
                if ((px * px) + (py * py) <= c2)
                {
                    return false;
                }
            }
            else if (dot >= len2)
            {
                Int128 qx = (Int128)p.X - v.X, qy = (Int128)p.Y - v.Y;
                if ((qx * qx) + (qy * qy) <= c2)
                {
                    return false;
                }
            }
            else
            {
                Int128 cross = (dx * py) - (dy * px);
                if (Int128.Abs(cross) <= crossLimit && cross * cross <= c2 * len2)
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>线段 a–b 与闭合环的某条边是否可能有公共点（精确谓词；外包盒相交且两两定向不能排除时为真，保守）。</summary>
    private static bool SegmentTouchesRing(Point2 a, Point2 b, ReadOnlySpan<Point2> ring)
    {
        long sx0 = Math.Min(a.X, b.X), sx1 = Math.Max(a.X, b.X), sy0 = Math.Min(a.Y, b.Y), sy1 = Math.Max(a.Y, b.Y);
        int n = ring.Length;
        for (int i = 0; i < n; i++)
        {
            Point2 p = ring[i];
            Point2 q = ring[i + 1 == n ? 0 : i + 1];
            if (Math.Max(p.X, q.X) < sx0 || Math.Min(p.X, q.X) > sx1 || Math.Max(p.Y, q.Y) < sy0 || Math.Min(p.Y, q.Y) > sy1)
            {
                continue;
            }

            int o1 = Predicates.Orient(a, b, p);
            int o2 = Predicates.Orient(a, b, q);
            if (o1 != 0 && o1 == o2)
            {
                continue;
            }

            int o3 = Predicates.Orient(p, q, a);
            int o4 = Predicates.Orient(p, q, b);
            if (o3 != 0 && o3 == o4)
            {
                continue;
            }

            return true; // 交叉、接触或共线
        }

        return false;
    }

    private static (long MinX, long MinY, long MaxX, long MaxY) Bounds(PolygonSet set)
    {
        long minX = long.MaxValue, minY = long.MaxValue, maxX = long.MinValue, maxY = long.MinValue;
        for (int i = 0; i < set.Count; i++)
        {
            foreach (Point2 p in set[i].Outer)
            {
                minX = Math.Min(minX, p.X);
                minY = Math.Min(minY, p.Y);
                maxX = Math.Max(maxX, p.X);
                maxY = Math.Max(maxY, p.Y);
            }
        }

        return (minX, minY, maxX, maxY);
    }
}
