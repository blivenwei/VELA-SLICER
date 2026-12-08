using System;
using System.Collections.Generic;
using System.Linq;
using SlicerNet.Core.Collections;
using SlicerNet.Core.GCode;
using SlicerNet.Core.Geo.Region.Clipper;
using SlicerNet.Core.Model;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Pipeline;
using SlicerNet.Core.Slicing;
using C1 = SlicerNet.Core.Geo.Region.Clipper.Clipper1;

namespace SlicerNet.Core.ToolChange;

/// <summary>
/// 裙边几何，照原版行为〔Lix 3bd21e04 `Print.cpp`（z_s、外轮廓点凸包、圈距 skirt_distance − s/2 + i·s、round 外扩、0.05 mm 简化、
/// min_skirt_length 逐耗材记账）与 `GCode/WipeTower2.cpp`（塔首层四角与锥包络 40 点）〕。在 P7t 求出（塔最终占地已知），圈序由外向内。
/// 纯函数；坐标为打印内部坐标 nm。
/// </summary>
internal static class SkirtPlanner
{
    /// <summary>输入：裙边配置与几何来源。</summary>
    internal sealed record Input(
        int Loops,
        long DistanceNm,
        int SkirtHeight,
        double MinSkirtLengthMm,
        double StartAngleDeg,
        long LineWidthNm,
        long FirstLayerThicknessNm,
        IReadOnlyList<(ObjectRef Owner, long TopNm, PolygonSet Area)> ObjectLayers,
        IReadOnlyList<(ObjectRef Owner, PolygonSet Zone)> BrimZones,
        TowerPlan? Tower,
        long PrimeTowerWidthNm,
        long TowerBrimWidthNm,
        double ConeAngleDeg,
        IReadOnlyList<double> FilamentAreaMm2,
        int OutputLayerCount)
    {
        /// <summary><c>skirt_type</c> = <c>perobject</c>。</summary>
        public bool PerObject { get; init; }

        /// <summary>type1 塔的首层四角与锥包络点（任务坐标，已旋转平移；<see cref="Tower"/> 为 null 时用）〔Lix 3bd21e04 Print.cpp
        /// first_layer_wipe_tower_corners〕。非 type1 为 null。</summary>
        public IReadOnlyList<Point2>? Type1TowerPoints { get; init; }

        /// <summary><c>draft_shield</c> = <c>enabled</c>：裙边与最高物体同高（原版 has_infinite_skirt）。</summary>
        public bool DraftShield { get; init; }

        /// <summary><c>single_loop_draft_shield</c>：第 0 层之后每层只打最内一圈。</summary>
        public bool SingleLoopAfterFirst { get; init; }

        /// <summary>写在物体上、不同于全局的 <c>skirt_start_angle</c>（物体号 → 角度）；没有为 null。</summary>
        public IReadOnlyDictionary<int, double>? ObjectStartAngles { get; init; }

        /// <summary>
        /// 只有支撑的输出层（普通支撑自由层高）：原版裙边只打在物体层上〔Lix：GCode.cpp `layer_tools.has_skirt`〕，
        /// 合并模式取前 <c>skirt_height</c> 个有物体的层（防风墙为全部有物体的层），逐物体模式跳过这些层。null 为没有。
        /// </summary>
        public bool[]? SupportOnlyLayers { get; init; }

        /// <summary>
        /// 有物体带筏时为塔片可跨高度（原版 calc_max_layer_height：所用头 <c>max_layer_height</c> 取小、0 取 0.75 × 喷嘴，再与物体层高取大）：
        /// 合并模式的裙边层改按原版 <c>mark_skirt_layers</c> 排（层 0、各物体层，以及两物体层之间为不超此高而补的层），筏层计入 <c>skirt_height</c>。
        /// </summary>
        public long? RaftMaxLayerNm { get; init; }

        /// <summary>
        /// 支撑出线点（实例，层顶 Z，点列）：按 z_s 取其下各层（只拷贝用到的层），并入凸包，有无筏都并（合并裙边并入整组，逐物体裙边并入所属实例）
        /// 〔Lix：Print.cpp support_fills.collect_points〕；null 为不并入。
        /// </summary>
        public Func<long, IReadOnlyList<(ObjectRef Owner, long PrintZNm, Point2[] Points)>>? SupportPoints { get; init; }

        /// <summary>各输出层的 Z（有只有支撑的层时给出，合并裙边的层高取与上一裙边层的 Z 差）。</summary>
        public long[]? OutputLayerZ { get; init; }

        /// <summary>第 0 输出层的第一个物体（<see cref="Paths.OutputLayer.FirstObject"/>）；未知为 −1。合并裙边的起点角度取它的值〔Lix：GCode.cpp layer.object()〕。</summary>
        public int FirstObject { get; init; } = -1;

        /// <summary>物体 <paramref name="objectIndex"/> 的起点角度：物体上写了取物体值，否则取全局值。</summary>
        public double StartAngleOf(int objectIndex) =>
            ObjectStartAngles is not null && ObjectStartAngles.TryGetValue(objectIndex, out double a) ? a : StartAngleDeg;
    }

    /// <summary>求裙边；不生成（圈数为 0、层数为 0 且无防风墙、没有任何点）时为 null。</summary>
    internal static SkirtPlan? Plan(Input s)
    {
        ArgumentNullException.ThrowIfNull(s);
        if (s.Loops <= 0 || (s.SkirtHeight <= 0 && !s.DraftShield) || s.OutputLayerCount == 0)
        {
            return null;
        }

        long zs = SkirtTopZ(s, s.DraftShield);
        long spacing = InfillSpacingNm(s.LineWidthNm, s.FirstLayerThicknessNm);
        var groups = new List<SkirtGroup>();
        if (s.PerObject)
        {
            foreach ((Point2[] hull, ObjectRef[] instances) in PerObjectGroups(s, zs, spacing))
            {
                if (MakeLoops(hull, s, spacing, out int steps) is { } loops)
                {
                    // 逐物体裙边随先打到组内实例的物体打，起点角度取该物体的值〔Lix：GCode.cpp object.config()〕：
                    // 主圈按组内最小物体号的角度定起点，组内角度不同的其余物体另备第 0 层最外圈，写出时按实际先打到的物体取用。
                    Point2[] raw = loops[0];
                    int baseObject = instances.Min(o => o.ObjectIndex.Value);
                    double baseAngle = s.StartAngleOf(baseObject);
                    loops[0] = RotateToStart(raw, baseAngle);
                    Dictionary<int, Point2[]>? firsts = null;
                    foreach (int obj in instances.Select(o => o.ObjectIndex.Value).Distinct())
                    {
                        if (s.StartAngleOf(obj) is double a && a != baseAngle)
                        {
                            (firsts ??= [])[obj] = RotateToStart(raw, a);
                        }
                    }

                    groups.Add(new SkirtGroup(loops, instances, firsts) { SourceHull = hull, Steps = steps, DistanceNm = s.DistanceNm, SpacingNm = spacing, SpacingMmF = OrcaSpacingMm(s.LineWidthNm, s.FirstLayerThicknessNm) });
                }
            }
        }
        else
        {
            Point2[] combinedHull = CombinedHull(s, zs, out SortedSet<ObjectRef> instances);
            if (MakeLoops(combinedHull, s, spacing, out int steps) is { } loops)
            {
                loops[0] = RotateToStart(loops[0], s.FirstObject >= 0 ? s.StartAngleOf(s.FirstObject) : s.StartAngleDeg);
                groups.Add(new SkirtGroup(loops, [.. instances]) { SourceHull = combinedHull, Steps = steps, DistanceNm = s.DistanceNm, SpacingNm = spacing, SpacingMmF = OrcaSpacingMm(s.LineWidthNm, s.FirstLayerThicknessNm) });
            }
        }

        if (groups.Count == 0)
        {
            return null;
        }

        // 合并模式打裙边的输出层：前 skirt_height 层，防风墙为全部层；逐物体模式由写出器按各组实际打到的层计数。
        // 只有支撑的层不计（原版按物体层计 skirt_done）。
        var picked = new List<int>();
        bool[]? marks = null;
        if (s.RaftMaxLayerNm is long maxLayer && s.SupportOnlyLayers is bool[] supportOnly && s.OutputLayerZ is long[] layerZ)
        {
            bool[] marked = MarkSkirtLayers(supportOnly, layerZ, maxLayer);
            marks = marked;
            for (int j = 0; j < s.OutputLayerCount && (s.DraftShield || picked.Count < s.SkirtHeight); j++)
            {
                if (marked[j])
                {
                    picked.Add(j);
                }
            }
        }
        else
        {
            for (int j = 0; j < s.OutputLayerCount && (s.DraftShield || picked.Count < s.SkirtHeight); j++)
            {
                if (s.SupportOnlyLayers is null || !s.SupportOnlyLayers[j])
                {
                    picked.Add(j);
                }
            }
        }

        int[] layers = [.. picked];
        return new SkirtPlan(groups, layers, s.LineWidthNm)
        {
            SupportOnlyLayers = s.SupportOnlyLayers,
            SkirtLayerMarks = marks,
            OutputLayerZ = s.OutputLayerZ,
            PerObject = s.PerObject,
            Infinite = s.DraftShield,
            Height = s.SkirtHeight,
            SingleLoopAfterFirst = s.SingleLoopAfterFirst,
        };
    }

    /// <summary>
    /// 逐物体分组：每个实例为一项（z_s 以下外轮廓点与本实例 brim 外轮廓点），塔首层占地为只占位、不出裙边的一项；
    /// 出裙边的组凸包外扩 skirt_distance + 圈数·s（round，弧容差 0.1 mm），只占位的组不外扩；任意两组外包络相交即合并，反复直到不再变化。
    /// 返回出裙边的各组（凸包，组内实例），按组内最小项号排序。
    /// </summary>
    /// <summary>
    /// 原版 <c>mark_skirt_layers</c>〔Lix：ToolOrdering.cpp〕：层 0 与各有物体的层标记；两相邻物体层之间，下一层与上一标记层的 Z 差大于
    /// <paramref name="maxLayerNm"/> + ε 时标记当前层（原版跳过无挤出头的层，我方输出层都有挤出或塔片）。末个物体层之上不标。
    /// </summary>
    private static bool[] MarkSkirtLayers(bool[] supportOnly, long[] z, long maxLayerNm)
    {
        const long Eps = 100;
        var marked = new bool[z.Length];
        int i = 0;
        while (true)
        {
            marked[i] = true;
            int j = i + 1;
            while (j < z.Length && supportOnly[j])
            {
                j++;
            }

            if (j == z.Length)
            {
                break;
            }

            long last = z[i];
            for (int k = i + 1; k < j; k++)
            {
                if (z[k + 1] - last > maxLayerNm + Eps)
                {
                    if (marked[k])
                    {
                        break;
                    }

                    marked[k] = true;
                    last = z[k];
                }
            }

            i = j;
        }

        return marked;
    }

    /// <summary>
    /// 逐件合并裙边表〔Lix 3bd21e04：GCode/ToolOrdering.cpp、GCode.cpp〕：按逐件次序逐实例模拟原版——
    /// 每个实例按自己的层表（Z、本层有无物体，筏层与只有支撑的层为无）与层高上限调 <c>mark_skirt_layers</c>；合并裙边的 <c>skirt_done</c> 跨实例共用：
    /// 实例首层只在 done 为空时打，其余标记层在 done 未满 <paramref name="height"/> 且 Z 高于 done 末项 + ε 时打。返回按扁平序列位置的层高（不打为 0），
    /// 层高 = 本次 Z − 上一次（第一次为本次 Z）。
    /// </summary>
    internal static long[] SequentialMerged(IReadOnlyList<(long[] Z, bool[] HasObject, long MaxLayerNm)> instances, int height)
    {
        ArgumentNullException.ThrowIfNull(instances);
        const long Eps = 100;
        int total = 0;
        foreach ((long[] z, bool[] _, long _) in instances)
        {
            total += z.Length;
        }

        var result = new long[total];
        var done = new List<long>();
        int flat = 0;
        foreach ((long[] z, bool[] hasObject, long maxLayer) in instances)
        {
            bool[] supportOnly = Array.ConvertAll(hasObject, h => !h);
            bool[] marked = z.Length == 0 ? [] : MarkSkirtLayers(supportOnly, z, maxLayer);
            for (int i = 0; i < z.Length; i++, flat++)
            {
                bool due = marked[i] && (i == 0 ? done.Count == 0 : done.Count < height && z[i] > done[^1] + Eps);
                if (due)
                {
                    result[flat] = done.Count == 0 ? z[i] : z[i] - done[^1];
                    done.Add(z[i]);
                }
            }
        }

        return result;
    }

    /// <summary>z_s：各物体第 skirt_height 层（不足取末层）层顶的最大值；<paramref name="allLayers"/>（防风墙，或原版不生成裙边时）取全部层。</summary>
    private static long SkirtTopZ(Input s, bool allLayers)
    {
        long zs = allLayers ? long.MaxValue : long.MinValue;
        if (!allLayers)
        {
            var tops = new SortedDictionary<int, SortedSet<long>>();
            foreach ((ObjectRef owner, long top, PolygonSet _) in s.ObjectLayers)
            {
                if (!tops.TryGetValue(owner.ObjectIndex.Value, out SortedSet<long>? set))
                {
                    set = [];
                    tops[owner.ObjectIndex.Value] = set;
                }

                set.Add(top);
            }

            foreach (SortedSet<long> set in tops.Values)
            {
                int k = Math.Min(s.SkirtHeight, set.Count) - 1;
                int i = 0;
                foreach (long t in set)
                {
                    if (i++ == k)
                    {
                        zs = Math.Max(zs, t);
                        break;
                    }
                }
            }
        }

        return zs;
    }

    /// <summary>合并模式的组凸包：z_s 以下各层的外轮廓（忽略孔）、brim、支撑出线点、塔首层四角与锥包络；全部实例合为一组。</summary>
    private static Point2[] CombinedHull(Input s, long zs, out SortedSet<ObjectRef> instances)
    {
        var pts = new List<Point2>();
        instances = [];
        foreach ((ObjectRef owner, long top, PolygonSet area) in s.ObjectLayers)
        {
            if (top <= zs)
            {
                AddOuters(pts, area);
                instances.Add(owner);
            }
        }

        foreach ((ObjectRef owner, PolygonSet z) in s.BrimZones)
        {
            AddOuters(pts, z);
            instances.Add(owner);
        }

        foreach ((ObjectRef owner, long top, Point2[] points) in s.SupportPoints?.Invoke(zs) ?? [])
        {
            if (top <= zs)
            {
                pts.AddRange(points);
                instances.Add(owner);
            }
        }

        if (s.Tower is { } tower)
        {
            AddTower(pts, tower, s);
        }
        else if (s.Type1TowerPoints is { } t1)
        {
            pts.AddRange(t1);
        }

        return ConvexHull(pts);
    }

    /// <summary>
    /// 不出裙边圈时原版仍收集的裙边占地凸包点（S9 首层凸包用）〔源码 U1-TCO Core RC1 Print.cpp：有 brim 或 skirt_height &gt; 0 即调 _make_skirt；
    /// 圈数为 0 时 distance = skirt_distance − s/2，凸包按 distance + s/2 = skirt_distance 外扩收集〕。
    /// 原版不生成裙边（skirt_height = 0 且无防风墙）时物体凸包取全部层。只在 <see cref="Plan"/> 没有给出裙边时调用。
    /// </summary>
    /// <param name="exactSpacing">
    /// 为真时外扩用原版 float 圈距（<see cref="OrcaSpacingMm"/>），供模板变量 <c>first_layer_print_*</c>；S9 照旧用整 nm 圈距（不改其输出）。
    /// </param>
    internal static List<Point2> HullOnlyPoints(Input s, bool exactSpacing = false)
    {
        ArgumentNullException.ThrowIfNull(s);
        var pts = new List<Point2>();
        bool generate = s.SkirtHeight > 0 || (s.DraftShield && s.Loops > 0);
        long zs = SkirtTopZ(s, !generate || (s.DraftShield && s.Loops > 0));
        long spacing = InfillSpacingNm(s.LineWidthNm, s.FirstLayerThicknessNm);
        IEnumerable<Point2[]> hulls = s.PerObject ? PerObjectGroups(s, zs, spacing).Select(g => g.Hull) : [CombinedHull(s, zs, out _)];
        foreach (Point2[] hull in hulls)
        {
            AddCoreHullOffset(pts, hull, s.DistanceNm, spacing, Math.Max(s.Loops, 0), exactSpacing ? OrcaSpacingMm(s.LineWidthNm, s.FirstLayerThicknessNm) : null);
        }

        return pts;
    }

    private static List<(Point2[] Hull, ObjectRef[] Instances)> PerObjectGroups(Input s, long zs, long spacing)
    {
        var byInstance = new SortedDictionary<ObjectRef, List<Point2>>();
        foreach ((ObjectRef owner, long top, PolygonSet area) in s.ObjectLayers)
        {
            if (top > zs)
            {
                continue;
            }

            if (!byInstance.TryGetValue(owner, out List<Point2>? list))
            {
                list = [];
                byInstance[owner] = list;
            }

            AddOuters(list, area);
        }

        // 支撑出线点并入所属实例（原版物体凸包点含 support_fills）；实例没有 z_s 以下的物体层时不单独成项。
        foreach ((ObjectRef owner, long top, Point2[] points) in s.SupportPoints?.Invoke(zs) ?? [])
        {
            if (top <= zs && byInstance.TryGetValue(owner, out List<Point2>? list))
            {
                list.AddRange(points);
            }
        }

        var items = new List<(List<Point2> Points, ObjectRef? Owner)>();
        foreach ((ObjectRef owner, List<Point2> list) in byInstance)
        {
            // 实例凸包不足 3 点不成项（brim 也不并入）。
            if (ConvexHull(list).Length < 3)
            {
                continue;
            }

            foreach ((ObjectRef bo, PolygonSet z) in s.BrimZones)
            {
                if (bo == owner)
                {
                    AddOuters(list, z);
                }
            }

            items.Add((list, owner));
        }

        if (s.Tower is { } tower)
        {
            var tp = new List<Point2>();
            AddTower(tp, tower, s);
            if (tp.Count >= 3)
            {
                items.Add((tp, null));
            }
        }
        else if (s.Type1TowerPoints is { Count: >= 3 } t1)
        {
            items.Add(([.. t1], null));
        }

        var parent = new int[items.Count];
        for (int i = 0; i < parent.Length; i++)
        {
            parent[i] = i;
        }

        int Find(int i)
        {
            while (parent[i] != i)
            {
                parent[i] = parent[parent[i]];
                i = parent[i];
            }

            return i;
        }

        long grouping = s.DistanceNm + (s.Loops * spacing);
        var oo = new OffsetOptions { Join = JoinKind.Round, ArcTolerance = 100_000, Region = new RegionOptions() };
        bool changed = true;
        while (changed)
        {
            changed = false;
            var envelopes = new List<(int Root, Point2[] Ring)>();
            foreach ((int root, List<Point2> pts, bool emits) in Collect(items, Find))
            {
                Point2[] hull = ConvexHull(pts);
                if (hull.Length < 3)
                {
                    continue;
                }

                if (emits)
                {
                    PolygonSet off = RegionOps.Offset(RingInput.FromRings([hull]), grouping, oo);
                    if (off.Count == 0)
                    {
                        continue;
                    }

                    hull = off[0].Outer.ToArray();
                }

                envelopes.Add((root, hull));
            }

            for (int i = 0; i < envelopes.Count; i++)
            {
                for (int j = i + 1; j < envelopes.Count; j++)
                {
                    int ri = Find(envelopes[i].Root), rj = Find(envelopes[j].Root);
                    if (ri != rj && RegionOps.Intersection(
                            RingInput.FromRings([envelopes[i].Ring]), FillRule.NonZero,
                            RingInput.FromRings([envelopes[j].Ring]), FillRule.NonZero, new RegionOptions()).Count > 0)
                    {
                        parent[rj] = ri;
                        changed = true;
                    }
                }
            }
        }

        var result = new List<(Point2[], ObjectRef[])>();
        foreach ((int root, List<Point2> pts, bool emits) in Collect(items, Find))
        {
            if (!emits || pts.Count < 3)
            {
                continue;
            }

            var owners = new List<ObjectRef>();
            for (int i = 0; i < items.Count; i++)
            {
                if (Find(i) == root && items[i].Owner is ObjectRef o)
                {
                    owners.Add(o);
                }
            }

            result.Add((ConvexHull(pts), [.. owners]));
        }

        return result;
    }

    /// <summary>按当前并查集收集各组（根、点、是否出裙边），按组内最小项号排序。</summary>
    private static List<(int Root, List<Point2> Points, bool Emits)> Collect(List<(List<Point2> Points, ObjectRef? Owner)> items, Func<int, int> find)
    {
        var order = new List<int>();
        var byRoot = new Dictionary<int, (List<Point2> Points, bool Emits)>();
        for (int i = 0; i < items.Count; i++)
        {
            int r = find(i);
            if (!byRoot.TryGetValue(r, out (List<Point2> Points, bool Emits) g))
            {
                g = ([], false);
                order.Add(r);
            }

            g.Points.AddRange(items[i].Points);
            byRoot[r] = (g.Points, g.Emits || items[i].Owner.HasValue);
        }

        var list = new List<(int, List<Point2>, bool)>(order.Count);
        foreach (int r in order)
        {
            list.Add((r, byRoot[r].Points, byRoot[r].Emits));
        }

        return list;
    }

    /// <summary>
    /// 一组的各圈：中心线 = 凸包外扩 skirt_distance − s/2 + i·s（round，弧容差 0.1 mm，按 0.05 mm 简化，取第一个环）；
    /// min_skirt_length 按耗材列表逐个记账（每组重新记）。圈序由外向内；第 0 层最外圈的起点由调用方按 skirt_start_angle 定。
    /// </summary>
    private static List<Point2[]>? MakeLoops(Point2[] hull, Input s, long spacing, out int steps)
    {
        steps = 0;
        if (hull.Length < 3)
        {
            return null;
        }

        double ePerMm = ExtrusionMath.CrossSectionMm2(s.LineWidthNm, s.FirstLayerThicknessNm);
        var loops = new List<Point2[]>();
        var extruded = new double[Math.Max(1, s.FilamentAreaMm2.Count)];
        int fil = 0;
        long distance = s.DistanceNm - (spacing / 2);
        // 外扩不简化，再对环做 0.05 mm 的 Douglas–Peucker〔Lix：Print.cpp Geometry::simplify_polygons〕。
        // 0.05 mm 超出区域管线简化容差的 [0, 1000] nm 范围，不能交给它（会退出码 5）。
        OffsetOptions oo = LoopOffset;
        for (int i = s.Loops; i > 0; i--)
        {
            distance += spacing;
            steps++;
            PolygonSet off = RegionOps.Offset(RingInput.FromRings([hull]), distance, oo);
            if (off.Count == 0)
            {
                break;
            }

            Point2[] ring = SimplifyRing(off[0].Outer.ToArray(), 50_000);
            loops.Add(ring);
            if (s.MinSkirtLengthMm > 0 && s.FilamentAreaMm2.Count > 0)
            {
                extruded[fil] += Perimeter(ring) / 1e6 * ePerMm / s.FilamentAreaMm2[fil];
                if (extruded[fil] < s.MinSkirtLengthMm)
                {
                    if (i == 1)
                    {
                        i++; // 当前耗材还不够长：再加一圈
                    }
                }
                else if (fil + 1 < s.FilamentAreaMm2.Count)
                {
                    fil++;
                }
            }
        }

        if (loops.Count == 0)
        {
            return null;
        }

        loops.Reverse(); // 由外向内打
        return loops;
    }

    private static readonly OffsetOptions LoopOffset = new() { Join = JoinKind.Round, ArcTolerance = 100_000, Region = new RegionOptions { SimplifyTolerance = 0 } };

    /// <summary>
    /// 一组裙边的占地凸包点〔源码 U1-TCO Core RC1 Print.cpp m_skirt_convex_hull〕：组凸包按最外一圈的中心线距离再加半个圈距外扩（round，弧容差 0.1 mm），
    /// 取全部环的点。供 S9 的首层凸包（finalize_first_layer_convex_hull）。
    /// </summary>
    internal static List<Point2> SkirtHullPoints(SkirtGroup group, bool exactSpacing = false)
    {
        ArgumentNullException.ThrowIfNull(group);
        var pts = new List<Point2>();
        AddCoreHullOffset(pts, group.SourceHull, group.DistanceNm, group.SpacingNm, group.Steps, exactSpacing && group.SpacingMmF > 0 ? group.SpacingMmF : null);
        return pts;
    }

    /// <summary>原版裙边圈距（float）〔2.5.2 Flow.cpp rounded_rectangle_extrusion_spacing：width − height·float(1 − π/4)，两者均为 float〕。</summary>
    internal static float OrcaSpacingMm(long widthNm, long heightNm) => (float)(widthNm * 1e-6) - ((float)(heightNm * 1e-6) * (float)(1.0 - (0.25 * Math.PI)));

    /// <summary>
    /// 原版的占地凸包外扩〔源码 U1-TCO Core RC1 Print.cpp〕：float distance = scale(skirt_distance − s/2)，每圈加 scale(s)，
    /// 最后按 distance + 0.5·scale(s) 经 ClipperLib 圆角外扩（弧容差 0.1 mm），走 Clipper1 兼容通道，点与原版一致。
    /// </summary>
    private static void AddCoreHullOffset(List<Point2> pts, Point2[] hull, long distanceNm, long spacingNm, int steps, float? spacingMmF = null)
    {
        if (hull.Length < 3)
        {
            return;
        }

        double spacingMm = spacingMmF ?? (float)(spacingNm * 1e-6);
        float distance = (float)(((distanceNm * 1e-6) - (spacingMm / 2.0)) / 1e-6);
        for (int i = 0; i < steps; i++)
        {
            distance += (float)(spacingMm / 1e-6);
        }

        var path = new List<C1.IntPoint>(hull.Length);
        foreach (Point2 p in hull)
        {
            path.Add(new C1.IntPoint(p.X, p.Y));
        }

        foreach (List<C1.IntPoint> ring in Clipper1Ops.Offset([path], distance + (0.5f * (float)(spacingMm / 1e-6)), C1.JoinType.jtRound, 100_000))
        {
            foreach (C1.IntPoint q in ring)
            {
                pts.Add(new Point2(q.X, q.Y));
            }
        }
    }

    /// <summary>塔首层四角与锥包络（已旋转）〔源码 Print.cpp first_layer_wipe_tower_corners〕；与裙边凸包同一组点。</summary>
    internal static List<Point2> TowerHullPoints(TowerPlan tower, long primeTowerWidthNm, long towerBrimWidthNm, double coneAngleDeg)
    {
        ArgumentNullException.ThrowIfNull(tower);
        var pts = new List<Point2>();
        AddTower(pts, tower, primeTowerWidthNm, towerBrimWidthNm, coneAngleDeg);
        return pts;
    }

    private static void AddOuters(List<Point2> pts, PolygonSet set)
    {
        for (int p = 0; p < set.Count; p++)
        {
            foreach (Point2 q in set[p].Outer)
            {
                pts.Add(q);
            }
        }
    }

    private static void AddTower(List<Point2> pts, TowerPlan tower, Input s) =>
        AddTower(pts, tower, s.PrimeTowerWidthNm, s.TowerBrimWidthNm, s.ConeAngleDeg);

    /// <summary>锥底半径与 X 向缩放〔WipeTower2::get_wipe_tower_cone_base〕；type2 与 type1 的裙边包络共用。</summary>
    internal static (double R, double Kx) ConeBase(long primeTowerWidthNm, double heightMm, double depthMm, double coneAngleDeg)
    {
        double ht = heightMm;
        double cone = coneAngleDeg;
        double wPrime = 0.66 * (primeTowerWidthNm / 1e6);
        double depth = depthMm;
        double rCone = cone > 0 ? Math.Tan(cone * Math.PI / 360.0) * ht : 0;
        double kx = 1;
        if (cone > 0 && ht > 0 && wPrime > 0 && depth > 0)
        {
            double diag = Math.Sqrt(((wPrime / 2) * (wPrime / 2)) + ((depth / 2) * (depth / 2)));
            if (rCone > diag)
            {
                double sin = (depth / 2) / diag, tan = depth / wPrime, t = (rCone - diag) * sin;
                kx = ((wPrime / 2) + (t / tan) + (t * tan)) / (wPrime / 2);
            }
        }

        return (rCone, kx);
    }

    private static void AddTower(List<Point2> pts, TowerPlan tower, long primeTowerWidthNm, long towerBrimWidthNm, double coneAngleDeg)
    {
        // 塔四角与锥按塔的旋转变换〔Lix Print.cpp〕；OuterEdge 为旋转前的局部矩形。
        // 四角取首层实际外轮廓的包围盒（含塔 brim）〔Lix：WipeTower2.cpp m_first_layer_bbx〕；锥包络仍按 OuterEdge 求。
        RectNm r = tower.OuterEdge;
        pts.AddRange(tower.Rotation.Corners(FirstLayerBox(tower)));

        // 锥包络〔WipeTower2.cpp〕：半径 tan(锥角/2)·H_t + 塔 brim 宽度，X 向再除以 k_x，40 点。
        (double rCone, double kx) = ConeBase(primeTowerWidthNm, tower.HeightNm / 1e6, r.Depth / 1e6, coneAngleDeg);

        double radius = rCone + (towerBrimWidthNm / 1e6);
        if (radius <= 0)
        {
            return;
        }

        double cx = (r.MinX + (double)r.MaxX) / 2, cy = (r.MinY + (double)r.MaxY) / 2;
        for (int i = 0; i < 40; i++)
        {
            double a = i * Math.PI / 20;
            pts.Add(tower.Rotation.Apply(new Point2(Round(cx + (radius * 1e6 * Math.Cos(a) / kx)), Round(cy + (radius * 1e6 * Math.Sin(a))))));
        }
    }

    /// <summary>
    /// 塔首层外轮廓的局部包围盒：最外一圈墙的中心线（旋转前）外扩 brim 圈数 × 圈距。原版逐圈把轮廓外扩一个圈距，取最外一圈（无 brim 时为墙）的包围盒。
    /// 必须含塔 brim：否则塔 brim 落在裙边包络之外，缺省裙边距离下裙边圈会与塔占地相交。
    /// </summary>
    private static RectNm FirstLayerBox(TowerPlan tower)
    {
        TowerLayer l0 = tower.Layers[0];
        var wall = new List<Point2>();
        foreach (TowerItem i in l0.Walls)
        {
            if (i.Path is Paths.ExtrusionPath p)
            {
                wall.AddRange(p.Points.ToArray());
            }
        }

        if (wall.Count == 0)
        {
            return tower.OuterEdge;
        }

        // 层内的点已旋转，按反向旋转回到局部坐标再取包围盒。
        Point2[] local = tower.Rotation.IsIdentity ? [.. wall] : new TowerRotation(tower.Rotation.Pivot, -tower.Rotation.Degrees).Apply(wall.ToArray());
        long pitch = TowerFootprint.BrimPitch(l0.ClosureWidthNm, l0.ThicknessNm);
        return TowerOutline.Bounds(local).Expand(l0.BrimLoops * pitch);
    }

    /// <summary>凸包（Andrew 单调链，整数精确叉积；逆时针，去共线点）。</summary>
    internal static Point2[] ConvexHull(List<Point2> input)
    {
        Point2[] p = [.. input];
        StableSort.Sort(p, Comparer<Point2>.Create((a, b) => a.X != b.X ? a.X.CompareTo(b.X) : a.Y.CompareTo(b.Y)));
        var uniq = new List<Point2>(p.Length);
        foreach (Point2 q in p)
        {
            if (uniq.Count == 0 || uniq[^1] != q)
            {
                uniq.Add(q);
            }
        }

        if (uniq.Count < 3)
        {
            return [.. uniq];
        }

        var h = new Point2[2 * uniq.Count];
        int k = 0;
        for (int i = 0; i < uniq.Count; i++)
        {
            while (k >= 2 && Cross(h[k - 2], h[k - 1], uniq[i]) <= 0)
            {
                k--;
            }

            h[k++] = uniq[i];
        }

        for (int i = uniq.Count - 2, t = k + 1; i >= 0; i--)
        {
            while (k >= t && Cross(h[k - 2], h[k - 1], uniq[i]) <= 0)
            {
                k--;
            }

            h[k++] = uniq[i];
        }

        return h[..(k - 1)];
    }

    private static Int128 Cross(Point2 o, Point2 a, Point2 b) =>
        ((Int128)(a.X - o.X) * (b.Y - o.Y)) - ((Int128)(a.Y - o.Y) * (b.X - o.X));

    /// <summary>闭合环的 Douglas–Peucker：首点重复一次作端点，化简后去掉重复的末点。</summary>
    private static Point2[] SimplifyRing(Point2[] ring, double toleranceNm)
    {
        var closed = new Point2[ring.Length + 1];
        ring.CopyTo(closed, 0);
        closed[^1] = ring[0];
        Point2[] dp = Infill.GyroidOptimized.DouglasPeucker(closed, toleranceNm);
        return dp.Length >= 4 ? dp[..^1] : ring;
    }

    /// <summary>第 0 层最外圈的起点：包围盒中心沿 skirt_start_angle 方向、中心到角点距离处的期望点，取环上最近点〔GCode.cpp Skirt::find_start_point〕。</summary>
    private static Point2[] RotateToStart(Point2[] ring, double angleDeg)
    {
        long minX = long.MaxValue, minY = long.MaxValue, maxX = long.MinValue, maxY = long.MinValue;
        foreach (Point2 q in ring)
        {
            minX = Math.Min(minX, q.X);
            maxX = Math.Max(maxX, q.X);
            minY = Math.Min(minY, q.Y);
            maxY = Math.Max(maxY, q.Y);
        }

        double cx = (minX + (double)maxX) / 2, cy = (minY + (double)maxY) / 2;
        double rad = Math.Sqrt(((maxX - cx) * (maxX - cx)) + ((maxY - cy) * (maxY - cy)));
        double a = angleDeg * Math.PI / 180.0;
        double dx = cx + (rad * Math.Cos(a)), dy = cy + (rad * Math.Sin(a));

        int bestEdge = 0;
        double best = double.PositiveInfinity, bestT = 0;
        for (int i = 0; i < ring.Length; i++)
        {
            Point2 p = ring[i], q = ring[(i + 1) % ring.Length];
            double ex = q.X - (double)p.X, ey = q.Y - (double)p.Y;
            double len2 = (ex * ex) + (ey * ey);
            double t = len2 == 0 ? 0 : Math.Clamp((((dx - p.X) * ex) + ((dy - p.Y) * ey)) / len2, 0, 1);
            double px = p.X + (t * ex) - dx, py = p.Y + (t * ey) - dy;
            double d = (px * px) + (py * py);
            if (d < best)
            {
                best = d;
                bestEdge = i;
                bestT = t;
            }
        }

        Point2 a0 = ring[bestEdge], b0 = ring[(bestEdge + 1) % ring.Length];
        var start = new Point2(Round(a0.X + (bestT * (b0.X - a0.X))), Round(a0.Y + (bestT * (b0.Y - a0.Y))));
        var outRing = new List<Point2>(ring.Length + 1) { start };
        for (int k = 1; k <= ring.Length; k++)
        {
            Point2 v = ring[(bestEdge + k) % ring.Length];
            if (v != outRing[^1] && !(k == ring.Length && v == start))
            {
                outRing.Add(v);
            }
        }

        return [.. outRing];
    }

    private static double Perimeter(Point2[] ring)
    {
        double sum = 0;
        for (int i = 0; i < ring.Length; i++)
        {
            Point2 a = ring[i], b = ring[(i + 1) % ring.Length];
            double dx = b.X - (double)a.X, dy = b.Y - (double)a.Y;
            sum += Math.Sqrt((dx * dx) + (dy * dy));
        }

        return sum;
    }

    private static long InfillSpacingNm(long w, long h) => Infill.InfillSpacing.LineSpacingNm(w, h);

    private static long Round(double v) => (long)Math.Floor(v + 0.5);
}

/// <summary>裙边计划（P7t 输出）：各组（合并模式只一组）、合并模式打裙边的输出层、生成所用线宽，以及逐物体 / 防风墙 / 单圈开关。</summary>
public sealed class SkirtPlan : ICanonicalWritable
{
    private readonly SkirtGroup[] _groups;
    private readonly int[] _layers;

    internal SkirtPlan(IReadOnlyList<SkirtGroup> groups, int[] layers, long lineWidthNm)
    {
        _groups = [.. groups];
        _layers = layers;
        LineWidthNm = lineWidthNm;
    }

    /// <summary>各组；合并模式只有一组，逐物体模式按组内最小实例排序。</summary>
    public ReadOnlySpan<SkirtGroup> Groups => _groups;

    /// <summary>合并模式打裙边的输出层（逐物体模式不用）。</summary>
    public ReadOnlySpan<int> Layers => _layers;

    /// <summary>生成圈距所用的线宽（第 0 层起始工具所在头）。写出时线宽按实际打裙边的工具。</summary>
    public long LineWidthNm { get; }

    /// <summary><c>skirt_type</c> = <c>perobject</c>：各组随第一个打到组内实例的工具打。</summary>
    public bool PerObject { get; init; }

    /// <summary>防风墙：每层都打，不受 <see cref="Height"/> 限制。</summary>
    public bool Infinite { get; init; }

    /// <summary>只有支撑的输出层（逐物体模式不在这些层上打）；null 为没有。由输出层表导出，不进规范序列化。</summary>
    public bool[]? SupportOnlyLayers { get; init; }

    /// <summary>
    /// 有物体带筏时原版 <c>mark_skirt_layers</c> 标出的裙边层（层 0、各物体层、两物体层之间为不超层高上限而补的层，含筏层）；
    /// 逐物体模式按它判本层可打，代替 <see cref="SupportOnlyLayers"/>〔Lix：GCode.cpp <c>layer_tools.has_skirt</c>〕。null 为无筏。不进规范序列化。
    /// </summary>
    public bool[]? SkirtLayerMarks { get; init; }

    /// <summary>各输出层的 Z（只在有只有支撑的层时给出）；不进规范序列化。</summary>
    public long[]? OutputLayerZ { get; init; }

    /// <summary>
    /// 合并模式本层裙边的层高：与上一裙边层的 Z 差〔Lix：GCode.cpp skirt_done 相邻两项之差〕；第一个裙边层与没有只有支撑的层时为本层层厚
    /// （此时上一裙边层就是上一输出层，两者相同）。
    /// </summary>
    public long MergedHeight(int outputLayer, long thicknessNm)
    {
        int i = Array.IndexOf(_layers, outputLayer);
        return OutputLayerZ is long[] z && i > 0 ? z[outputLayer] - z[_layers[i - 1]] : thicknessNm;
    }

    /// <summary><c>skirt_height</c>（逐物体模式每组计数上限）。</summary>
    public int Height { get; init; }

    /// <summary><c>single_loop_draft_shield</c>：第 0 层之后只打最内一圈。</summary>
    public bool SingleLoopAfterFirst { get; init; }

    /// <summary>合并模式本层是否打裙边。</summary>
    public bool PrintsOn(int outputLayer) => !PerObject && Array.IndexOf(_layers, outputLayer) >= 0;

    /// <summary>
    /// 逐件合并裙边表：按扁平序列位置（逐件次序第 k 个实例的第 i 层）的层高，不打为 0；只在逐件、物体层网格不同、
    /// 合并裙边多层且有筏或只有支撑的层时给出，其余为 null（照旧按物体层号查 <see cref="PrintsOn"/>）。不进规范序列化。
    /// </summary>
    public long[]? SequentialHeights { get; internal set; }

    /// <summary>求 <see cref="SequentialHeights"/> 所用的逐件次序（写出器核对与自己的次序相同）。</summary>
    public IReadOnlyList<(ObjectRef Instance, int[] Layers)>? SequentialOrder { get; internal set; }

    /// <summary>
    /// 合并裙边本层打不打与层高：有逐件表且 <paramref name="flat"/> ≥ 0 时查表；否则按物体层号 <paramref name="layerIndex"/> 查 <see cref="PrintsOn"/>
    /// （逐件已由第一个实例打过即 <paramref name="mergedDone"/> 时不打）与 <see cref="MergedHeight"/>。
    /// </summary>
    public (bool Print, long HeightNm) MergedAt(int layerIndex, long thicknessNm, int flat, bool mergedDone)
    {
        if (SequentialHeights is long[] h && flat >= 0)
        {
            return (h[flat] > 0, h[flat]);
        }

        return (PrintsOn(layerIndex) && !mergedDone, MergedHeight(layerIndex, thicknessNm));
    }

    /// <summary>实例所在组号；不在任何组为 −1。</summary>
    public int GroupOf(ObjectRef instance)
    {
        for (int g = 0; g < _groups.Length; g++)
        {
            if (_groups[g].Contains(instance))
            {
                return g;
            }
        }

        return -1;
    }

    public void WriteCanonical(CanonicalWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteCount(_groups.Sum(g => g.Loops.Length));
        foreach (SkirtGroup g in _groups)
        {
            foreach (Point2[] l in g.Loops)
            {
                writer.WritePoints(l);
            }
        }

        writer.WriteCount(_layers.Length);
        foreach (int l in _layers)
        {
            writer.WriteInt32(l);
        }

        writer.WriteInt64(LineWidthNm);
        if (PerObject || Infinite || SingleLoopAfterFirst)
        {
            // 只在用到逐物体 / 防风墙 / 单圈时追加，合并模式的规范字节不变。
            writer.WriteBool(PerObject);
            writer.WriteBool(Infinite);
            writer.WriteBool(SingleLoopAfterFirst);
            writer.WriteInt32(Height);
            writer.WriteCount(_groups.Length);
            foreach (SkirtGroup g in _groups)
            {
                writer.WriteCount(g.Loops.Length);
                writer.WriteCount(g.Instances.Length);
                foreach (ObjectRef o in g.Instances)
                {
                    writer.WriteInt32(o.ObjectIndex.Value);
                    writer.WriteInt32(o.Instance.Value);
                }
            }

            // 只在有物体另备第 0 层最外圈时追加，其余情形的规范字节不变。
            if (_groups.Any(g => g.FirstLoops.Count > 0))
            {
                foreach (SkirtGroup g in _groups)
                {
                    writer.WriteCount(g.FirstLoops.Count);
                    foreach (KeyValuePair<int, Point2[]> kv in g.FirstLoops.OrderBy(kv => kv.Key))
                    {
                        writer.WriteInt32(kv.Key);
                        writer.WritePoints(kv.Value);
                    }
                }
            }
        }
    }
}

/// <summary>一组裙边：各圈（由外向内，闭合环，首圈首点为第 0 层起点）与组内实例。</summary>
public sealed class SkirtGroup
{
    private readonly Point2[][] _loops;
    private readonly ObjectRef[] _instances;

    internal SkirtGroup(IReadOnlyList<Point2[]> loops, ObjectRef[] instances, IReadOnlyDictionary<int, Point2[]>? firstLoops = null)
    {
        _loops = [.. loops];
        _instances = instances;
        FirstLoops = firstLoops ?? new Dictionary<int, Point2[]>();
    }

    public ReadOnlySpan<Point2[]> Loops => _loops;

    /// <summary>逐物体模式：起点角度与主圈不同的物体另备的第 0 层最外圈（物体号 → 环）；通常为空。</summary>
    public IReadOnlyDictionary<int, Point2[]> FirstLoops { get; }

    /// <summary>第 0 层最外圈：由 <paramref name="visitor"/> 先打到本组时取该物体另备的环，否则取主圈。</summary>
    public Point2[] FirstLoop(ObjectRef? visitor) =>
        visitor is { } o && FirstLoops.TryGetValue(o.ObjectIndex.Value, out Point2[]? r) ? r : _loops[0];

    public ReadOnlySpan<ObjectRef> Instances => _instances;

    /// <summary>本组的占地凸包（各圈由它外扩）；S9 的首层凸包用（<see cref="SkirtPlanner.SkirtHullPoints"/>）。不进规范输出。</summary>
    internal Point2[] SourceHull { get; init; } = [];

    /// <summary>外扩的圈数（含 min_skirt_length 追加的圈）。</summary>
    internal int Steps { get; init; }

    /// <summary>skirt_distance（nm）。</summary>
    internal long DistanceNm { get; init; }

    /// <summary>原版 float 圈距（mm，<see cref="SkirtPlanner.OrcaSpacingMm"/>）；模板变量的首层凸包用，不进规范输出。</summary>
    internal float SpacingMmF { get; init; }

    /// <summary>圈距（nm）。</summary>
    internal long SpacingNm { get; init; }

    public bool Contains(ObjectRef instance) => Array.IndexOf(_instances, instance) >= 0;
}
