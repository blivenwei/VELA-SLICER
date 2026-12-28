using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Config;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Pipeline;

namespace SlicerNet.Core.Slicing;

/// <summary>
/// 孔转多边形孔：逐行移植原版 <c>_transform_hole_to_polyholes</c> 与 <c>create_polyholes</c>〔Lix PrintObject.cpp〕。原版在 <c>PrintObject::slice()</c> 里
/// <c>fix_slicing_errors</c> 之后、<c>apply_extruder_layer_heights</c> 之前调用，
/// 对应本库 P4 全部单元求出之后、发布之前（补偿之后的区域）。原版按打印物体做；本库各实例分别切片，故按（物体，实例）做，几何在原版物体坐标系（<see cref="SlicePlan.FrameOrigin"/>）里求，圆心取整与 float 顶点的舍入才与原版相同。
/// </summary>
internal static class Polyholes
{
    private const double ScalingFactor = 0.000001;

    private const double Epsilon = 1e-4;

    /// <summary>原版的候选键 std::tuple&lt;Point center, float diameter_max, int extruder_id, coord_t max_variation, bool twist, int max_edges&gt;。</summary>
    private readonly record struct HoleId(long Cx, long Cy, float Diameter, int Extruder, long MaxVariation, bool Twist, int MaxEdges);

    /// <summary>一个孔的位置：槽位、单元内区域号、区域补偿后截面中的多边形号与孔号；连同该区域的视图与原版物体坐标系原点。</summary>
    private sealed record HoleRef(int Slot, int Region, int Polygon, int Hole, Point2[] Original, ConfigView View, Point2 Origin);

    private sealed class HoleIdComparer : IComparer<HoleId>
    {
        public static HoleIdComparer Instance { get; } = new();

        public int Compare(HoleId a, HoleId b)
        {
            if (a.Cx < b.Cx || (a.Cx == b.Cx && a.Cy < b.Cy))
            {
                return -1;
            }

            if (b.Cx < a.Cx || (b.Cx == a.Cx && b.Cy < a.Cy))
            {
                return 1;
            }

            if (a.Diameter < b.Diameter)
            {
                return -1;
            }

            if (b.Diameter < a.Diameter)
            {
                return 1;
            }

            int c = a.Extruder.CompareTo(b.Extruder);
            if (c != 0)
            {
                return c;
            }

            c = a.MaxVariation.CompareTo(b.MaxVariation);
            if (c != 0)
            {
                return c;
            }

            c = a.Twist.CompareTo(b.Twist);
            return c != 0 ? c : a.MaxEdges.CompareTo(b.MaxEdges);
        }
    }

    /// <summary>
    /// 对 P4 槽位就地做孔转多边形孔：没有区域开 <c>hole_to_polyhole</c> 时不读其余三键、不改任何槽位（输出逐字节不变）。
    /// <paramref name="viewOf"/> 给出区域所在区域表项的 P4 视图。
    /// </summary>
    internal static void Apply(SlicePlan plan, UnitSlot<SliceUnitResult>[] slots, Func<RegionDescriptor, ConfigView> viewOf, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(slots);
        ArgumentNullException.ThrowIfNull(viewOf);

        // 按（物体，实例）收集各层（层顶升序）的槽位；同层内槽位升序（即区域组序），单元内按区域序——对应原版 layer->m_regions 的次序。
        var instances = new SortedDictionary<(int Obj, int Inst), SortedDictionary<long, (long Bottom, List<int> Slots)>>();
        var enabled = new Dictionary<ConfigView, bool>(ReferenceEqualityComparer.Instance);
        bool any = false;
        for (int t = 0; t < slots.Length; t++)
        {
            if (slots[t].State == SlotState.Failed || slots[t].Value is not { } r)
            {
                return; // 有失败单元时阶段整体失败，不做
            }

            if (plan.Copies?.SourceOf(t) >= 0)
            {
                continue; // 副本单元在末尾按改写后的来源重填
            }

            RegionGroupKey key = plan.Layers.GroupKey(plan.Layers.UnitOfSlot(t).Group);
            LayerSpec l = plan.Layers.LayerOfSlot(t);
            if (!instances.TryGetValue((key.ObjectIndex.Value, key.Instance.Value), out var layers))
            {
                layers = [];
                instances[(key.ObjectIndex.Value, key.Instance.Value)] = layers;
            }

            if (!layers.TryGetValue(l.TopNm, out var layer))
            {
                layer = (l.BottomNm, []);
                layers[l.TopNm] = layer;
            }
            else if (l.BottomNm < layer.Bottom)
            {
                layers[l.TopNm] = layer = (l.BottomNm, layer.Slots);
            }

            layer.Slots.Add(t);
            foreach (LayerRegion lr in r.Regions)
            {
                any |= Enabled(viewOf(lr.Descriptor), enabled);
            }
        }

        if (!any)
        {
            return;
        }

        var compReplace = new Dictionary<(int Slot, int Region), Dictionary<(int Polygon, int Hole), Point2[]>>();
        var equalReplace = new Dictionary<(int Slot, int Region), List<(Point2[] Original, Point2[] Polyhole)>>();
        var efReplace = new Dictionary<int, List<(Point2[] Original, Point2[] Polyhole)>>(); // 按槽位：本层 lslices 中与原孔逐点相同的孔
        foreach (KeyValuePair<(int Obj, int Inst), SortedDictionary<long, (long Bottom, List<int> Slots)>> inst in instances)
        {
            ct.ThrowIfCancellationRequested();
            Transform(plan, slots, viewOf, enabled, inst.Value, compReplace, equalReplace, efReplace, ct);
        }

        if (compReplace.Count == 0)
        {
            return;
        }

        // 写回：区域补偿后截面按位置换孔；R^xy、未补偿截面与象脚层 lslices 中与原孔逐点相同的孔一并换（原版"search the clone in layers->slices"）。
        var changed = new HashSet<int>();
        var efShared = new Dictionary<PolygonSet, PolygonSet>(ReferenceEqualityComparer.Instance);
        for (int t = 0; t < slots.Length; t++)
        {
            SliceUnitResult r = slots[t].Value!;
            ReadOnlySpan<LayerRegion> src = r.Regions;
            bool hit = false;
            for (int k = 0; k < src.Length && !hit; k++)
            {
                hit = compReplace.ContainsKey((t, k));
            }

            if (!hit)
            {
                continue;
            }

            var regions = new LayerRegion[src.Length];
            for (int k = 0; k < src.Length; k++)
            {
                LayerRegion lr = src[k];
                if (!compReplace.TryGetValue((t, k), out Dictionary<(int Polygon, int Hole), Point2[]>? byPos))
                {
                    regions[k] = lr;
                    continue;
                }

                List<(Point2[] Original, Point2[] Polyhole)> eq = equalReplace[(t, k)];
                PolygonSet comp = ReplaceAt(lr.Compensated, byPos);
                PolygonSet xy = ReferenceEquals(lr.XyCompensated, lr.Compensated) ? comp : ReplaceEqual(lr.XyCompensated, eq);
                PolygonSet unc = ReferenceEquals(lr.Uncompensated, lr.Compensated) ? comp
                    : ReferenceEquals(lr.Uncompensated, lr.XyCompensated) ? xy : ReplaceEqual(lr.Uncompensated, eq);
                regions[k] = new LayerRegion(lr.Descriptor, comp, xy, unc) { FillParts = lr.FillParts };
            }

            changed.Add(t);
            slots[t].Value = new SliceUnitResult(regions, r.YieldSet.ToArray(), r.YieldedDomain) { LocalZ = r.LocalZ, ElephantFootLslices = r.ElephantFootLslices };
        }

        // 象脚层多区域的 lslices 同（实例，层）各单元共用一份：换一次，各单元指向同一新对象（efReplace 已列入该层全部带 lslices 的单元）。
        if (efReplace.Count > 0)
        {
            for (int t = 0; t < slots.Length; t++)
            {
                SliceUnitResult r = slots[t].Value!;
                if (r.ElephantFootLslices is not { } ef || !efReplace.TryGetValue(t, out List<(Point2[] Original, Point2[] Polyhole)>? eq))
                {
                    continue;
                }

                if (!efShared.TryGetValue(ef, out PolygonSet? replaced))
                {
                    replaced = ReplaceEqual(ef, eq);
                    efShared[ef] = replaced;
                }

                if (!ReferenceEquals(replaced, ef))
                {
                    changed.Add(t);
                    slots[t].Value = new SliceUnitResult(r.Regions.ToArray(), r.YieldSet.ToArray(), r.YieldedDomain) { LocalZ = r.LocalZ, ElephantFootLslices = replaced };
                }
            }
        }

        for (int t = 0; plan.Copies is { } copies && t < slots.Length; t++)
        {
            if (changed.Contains(copies.SourceOf(t)))
            {
                slots[t].Value = copies.ShiftOf(t).Move(slots[copies.SourceOf(t)].Value!);
            }
        }
    }

    private static bool Enabled(ConfigView view, Dictionary<ConfigView, bool> cache)
    {
        if (!cache.TryGetValue(view, out bool on))
        {
            on = SliceParameters.Require(view.GetBool("hole_to_polyhole"), "hole_to_polyhole");
            cache[view] = on;
        }

        return on;
    }

    /// <summary>一个（物体，实例）的原版 _transform_hole_to_polyholes 主体。</summary>
    private static void Transform(SlicePlan plan, UnitSlot<SliceUnitResult>[] slots, Func<RegionDescriptor, ConfigView> viewOf, Dictionary<ConfigView, bool> enabled,
        SortedDictionary<long, (long Bottom, List<int> Slots)> byTop,
        Dictionary<(int Slot, int Region), Dictionary<(int Polygon, int Hole), Point2[]>> compReplace,
        Dictionary<(int Slot, int Region), List<(Point2[] Original, Point2[] Polyhole)>> equalReplace,
        Dictionary<int, List<(Point2[] Original, Point2[] Polyhole)>> efReplace,
        CancellationToken ct)
    {
        int layerCount = byTop.Count;
        var printZ = new double[layerCount];
        var height = new double[layerCount];
        var layerSlots = new List<int>[layerCount];
        int li = 0;
        foreach (KeyValuePair<long, (long Bottom, List<int> Slots)> e in byTop)
        {
            printZ[li] = e.Key * ScalingFactor;
            height[li] = (e.Key - e.Value.Bottom) * ScalingFactor;
            layerSlots[li] = e.Value.Slots;
            li++;
        }

        // 第 1 步：每层的近圆孔。
        var layerid2center = new List<(HoleId Id, HoleRef Ref)>[layerCount];
        for (int layerIdx = 0; layerIdx < layerCount; layerIdx++)
        {
            ct.ThrowIfCancellationRequested();
            var found = new List<(HoleId, HoleRef)>();
            foreach (int t in layerSlots[layerIdx])
            {
                ReadOnlySpan<LayerRegion> regions = slots[t].Value!.Regions;
                for (int k = 0; k < regions.Length; k++)
                {
                    RegionDescriptor d = regions[k].Descriptor;
                    ConfigView view = viewOf(d);
                    if (!Enabled(view, enabled))
                    {
                        continue;
                    }

                    Point2 origin = plan.FrameOrigin(plan.Layers.GroupKey(plan.Layers.UnitOfSlot(t).Group));
                    PolygonSet surf = regions[k].Compensated;
                    ConfigNumberValue threshold = default;
                    bool twist = false;
                    int maxEdges = 0;
                    bool keysRead = false;
                    for (int p = 0; p < surf.Count; p++)
                    {
                        for (int h = 0; h < surf[p].HoleCount; h++)
                        {
                            ReadOnlySpan<Point2> ring = surf[p].Hole(h);
                            var hole = new Point2[ring.Length];
                            for (int i = 0; i < hole.Length; i++)
                            {
                                hole[i] = new Point2(ring[i].X - origin.X, ring[i].Y - origin.Y);
                            }

                            // test if convex (as it's clockwise bc it's a hole, we have to do the opposite)
                            if (!ConvexPointsPiEmpty(hole) || hole.Length <= 8)
                            {
                                continue;
                            }

                            Point2 center = Centroid(hole);
                            double diameterMin = float.MaxValue, diameterMax = 0;
                            double diameterSum = 0;
                            for (int i = 0; i < hole.Length; i++)
                            {
                                double dist = Distance(hole[i], center);
                                diameterMin = Math.Min(diameterMin, dist);
                                diameterMax = Math.Max(diameterMax, dist);
                                diameterSum += dist;
                            }

                            // also use center of lines to check it's not a rectangle
                            double diameterLineMin = float.MaxValue, diameterLineMax = 0;
                            for (int i = 0; i < hole.Length; i++)
                            {
                                Point2 a = hole[i], b = hole[i + 1 == hole.Length ? 0 : i + 1];
                                var midline = new Point2((a.X + b.X) / 2, (a.Y + b.Y) / 2);
                                double dist = Distance(midline, center);
                                diameterLineMin = Math.Min(diameterLineMin, dist);
                                diameterLineMax = Math.Max(diameterLineMax, dist);
                            }

                            if (!keysRead)
                            {
                                threshold = SliceParameters.Require(view.GetNumber("hole_to_polyhole_threshold"), "hole_to_polyhole_threshold");
                                twist = SliceParameters.Require(view.GetBool("hole_to_polyhole_twisted"), "hole_to_polyhole_twisted");
                                maxEdges = SliceParameters.Require(view.GetInt("hole_to_polyhole_max_edges"), "hole_to_polyhole_max_edges");
                                keysRead = true;
                            }

                            // coord_t max_variation = std::max(SCALED_EPSILON, scale_(threshold.get_abs_value(unscaled(diameter_sum / hole.points.size()))))
                            double ratio = diameterSum / hole.Length * ScalingFactor;
                            double abs = threshold.IsPercent ? ratio * threshold.Value / 100 : threshold.Value;
                            double scaledEpsilon = Epsilon / ScalingFactor;
                            double scaled = abs / ScalingFactor;
                            long maxVariation = (long)(scaledEpsilon < scaled ? scaled : scaledEpsilon);
                            if (diameterMax - diameterMin < maxVariation * 2 && diameterLineMax - diameterLineMin < maxVariation * 2)
                            {
                                int extruder = d.FilamentOf(FilamentRole.OuterWall).Value;
                                found.Add((new HoleId(center.X, center.Y, (float)diameterMax, extruder, maxVariation, twist, maxEdges),
                                    new HoleRef(t, k, p, h, ring.ToArray(), view, origin)));
                            }
                        }
                    }
                }
            }

            layerid2center[layerIdx] = found;
        }

        // 第 2 步：跨层找同一孔。
        var id2layerz2hole = new SortedDictionary<HoleId, List<(HoleRef Hole, int Layer)>>(HoleIdComparer.Instance);
        const int MinNbLayers = 2;
        for (int layerIdx = 0; layerIdx < layerCount; layerIdx++)
        {
            for (int holeIdx = 0; holeIdx < layerid2center[layerIdx].Count; holeIdx++)
            {
                HoleId id = layerid2center[layerIdx][holeIdx].Id;
                float maxZ = (float)printZ[layerIdx];
                var holes = new List<(HoleRef, int)> { (layerid2center[layerIdx][holeIdx].Ref, layerIdx) };
                for (int searchLayerIdx = layerIdx + 1; searchLayerIdx < layerCount; searchLayerIdx++)
                {
                    if (printZ[searchLayerIdx] - height[searchLayerIdx] - maxZ > Epsilon)
                    {
                        break;
                    }

                    List<(HoleId Id, HoleRef Ref)> search = layerid2center[searchLayerIdx];
                    for (int searchHoleIdx = 0; searchHoleIdx < search.Count; searchHoleIdx++)
                    {
                        HoleId searchId = search[searchHoleIdx].Id;
                        if (id.Extruder == searchId.Extruder
                            && Distance(new Point2(id.Cx, id.Cy), new Point2(searchId.Cx, searchId.Cy)) < id.MaxVariation
                            && MathF.Abs(id.Diameter - searchId.Diameter) < id.MaxVariation)
                        {
                            maxZ = (float)printZ[searchLayerIdx];
                            holes.Add((search[searchHoleIdx].Ref, searchLayerIdx));
                            search.RemoveAt(searchHoleIdx);
                            break;
                        }
                    }
                }

                // check if strait hole or first layer hole (cause of first layer compensation)
                if (holes.Count >= MinNbLayers || (holes.Count == 1 && holes[0].Item2 == 0))
                {
                    id2layerz2hole.TryAdd(id, holes); // std::map::emplace：键已在则不插入
                }
            }
        }

        // 第 3 步：每个键一组多边形孔，按层号取一个换掉原孔。
        foreach (KeyValuePair<HoleId, List<(HoleRef Hole, int Layer)>> entry in id2layerz2hole)
        {
            HoleId id = entry.Key;
            ConfigView view = entry.Value[0].Hole.View;
            long nozzle = NozzleScaled(view, id.Extruder);
            List<Point2[]> polyholes = CreatePolyholes(id.Cx, id.Cy, (long)id.Diameter, nozzle, id.Twist, id.MaxEdges);
            foreach ((HoleRef hole, int layer) in entry.Value)
            {
                Point2[] local = polyholes[layer % polyholes.Count];
                var points = new Point2[local.Length];
                for (int i = 0; i < points.Length; i++)
                {
                    points[i] = new Point2(local[i].X + hole.Origin.X, local[i].Y + hole.Origin.Y);
                }

                if (!compReplace.TryGetValue((hole.Slot, hole.Region), out Dictionary<(int Polygon, int Hole), Point2[]>? byPos))
                {
                    byPos = [];
                    compReplace[(hole.Slot, hole.Region)] = byPos;
                    equalReplace[(hole.Slot, hole.Region)] = [];
                }

                byPos[(hole.Polygon, hole.Hole)] = points;
                equalReplace[(hole.Slot, hole.Region)].Add((hole.Original, points));
                foreach (int t in layerSlots[layer])
                {
                    if (slots[t].Value!.ElephantFootLslices is not null)
                    {
                        if (!efReplace.TryGetValue(t, out List<(Point2[] Original, Point2[] Polyhole)>? list))
                        {
                            list = [];
                            efReplace[t] = list;
                        }

                        list.Add((hole.Original, points));
                    }
                }
            }
        }
    }

    /// <summary>scale_(print_config.nozzle_diameter.get_at(extruder_id − 1))：下标越界取第一个（ConfigOptionVector::get_at），coord_t 向零截断。</summary>
    private static long NozzleScaled(ConfigView view, int extruder)
    {
        int index = extruder - 1;
        if (index < 0 || index >= view.HeadCount)
        {
            index = 0;
        }

        double mm = SliceParameters.Require(view.GetLengthMm("nozzle_diameter", index), "nozzle_diameter").Value;
        return (long)(mm / ScalingFactor);
    }

    /// <summary>
    /// 原版 <c>create_polyholes</c>：边数 n = min(max_edges, max(3, round(4·r·0.4 / d)))，外接半径 r / cos(π/n)；
    /// twist 时 5 个依次转 2π/(5n) 的多边形，按 0、3、1、4、2 存放；角度与半径为 float，顶点 round 到整数，最后转为顺时针。
    /// </summary>
    internal static List<Point2[]> CreatePolyholes(long cx, long cy, long radius, long nozzleDiameter, bool multiple, int maxEdges)
    {
        // n = max(round(2 * d), 3); // for 0.4mm nozzle
        int rounded = (int)Geo.SegmentVoronoi.MedialAxisGeometry.RoundHalfAway(4.0 * (radius * ScalingFactor) * 0.4 / (nozzleDiameter * ScalingFactor));
        ulong nbEdges = (ulong)(long)Math.Min(maxEdges, Math.Max(3, rounded));
        int nbPolyhole = 1;
        float rotation = 0;
        if (multiple)
        {
            nbPolyhole = 5;
            rotation = 2 * (float)Math.PI / (float)(nbEdges * (ulong)nbPolyhole);
        }

        var list = new Point2[nbPolyhole][];
        for (int iPoly = 0; iPoly < nbPolyhole; iPoly++)
        {
            int slot = (iPoly % 2) == 0 ? iPoly / 2 : ((nbPolyhole + 1) / 2) + (iPoly / 2);
            float newRadius = (float)radius / (float)Math.Cos(Math.PI / nbEdges);
            var pts = new Point2[(int)nbEdges];
            for (ulong iEdge = 0; iEdge < nbEdges; ++iEdge)
            {
                float angle = (rotation * iPoly) + ((float)Math.PI * 2 * (float)iEdge / (float)nbEdges);
                float x = (float)cx + (newRadius * MathF.Cos(angle));
                float y = (float)cy + (newRadius * MathF.Sin(angle));
                pts[(int)iEdge] = new Point2(StdRound(x), StdRound(y));
            }

            if (IsCounterClockwise(pts))
            {
                Array.Reverse(pts); // make_clockwise
            }

            list[slot] = pts;
        }

        return [.. list];
    }

    /// <summary>ClipperLib::Orientation：面积 ≥ 0。</summary>
    private static bool IsCounterClockwise(Point2[] pts)
    {
        Int128 a = 0;
        for (int i = 0, j = pts.Length - 1; i < pts.Length; j = i++)
        {
            a += ((Int128)pts[j].X + pts[i].X) * ((Int128)pts[j].Y - pts[i].Y);
        }

        return -a >= 0;
    }

    /// <summary>
    /// <c>hole.convex_points(PI).empty()</c>：cross2(v1, v2) &gt; 0 且两单位向量点积 &lt; cos(nextafter(π, +∞)) 的点为凸点。
    /// </summary>
    private static bool ConvexPointsPiEmpty(Point2[] poly)
    {
        if (poly.Length < 2)
        {
            return true;
        }

        double cosThreshold = Math.Cos(Math.BitIncrement(Math.PI));
        Point2 p1 = poly[^1];
        double v1x = p1.X - poly[^2].X, v1y = p1.Y - poly[^2].Y;
        foreach (Point2 p2 in poly)
        {
            double v2x = p2.X - p1.X, v2y = p2.Y - p1.Y;
            if ((v1x * v2y) - (v1y * v2x) > 0.0)
            {
                (double ax, double ay) = Normalized(v1x, v1y);
                (double bx, double by) = Normalized(v2x, v2y);
                if ((ax * bx) + (ay * by) < cosThreshold)
                {
                    return false;
                }
            }

            v1x = v2x;
            v1y = v2y;
            p1 = p2;
        }

        return true;
    }

    /// <summary>Eigen normalized()：平方模 &gt; 0 时除以其平方根。</summary>
    private static (double X, double Y) Normalized(double x, double y)
    {
        double n = (x * x) + (y * y);
        if (n > 0.0)
        {
            n = Math.Sqrt(n);
            return (x / n, y / n);
        }

        return (x, y);
    }

    /// <summary>Polygon::centroid：Σ cross2(p1, p2)·(p1 + p2) / (3·Σ cross2)，Point(Vec2d) 按 std::round。</summary>
    private static Point2 Centroid(Point2[] points)
    {
        double areaSum = 0, cx = 0, cy = 0;
        if (points.Length >= 3)
        {
            double p1x = points[^1].X, p1y = points[^1].Y;
            foreach (Point2 p in points)
            {
                double p2x = p.X, p2y = p.Y;
                double a = (p1x * p2y) - (p1y * p2x);
                areaSum += a;
                cx += (p1x + p2x) * a;
                cy += (p1y + p2y) * a;
                p1x = p2x;
                p1y = p2y;
            }
        }

        double div = 3.0 * areaSum;
        return new Point2(StdRound(cx / div), StdRound(cy / div));
    }

    /// <summary>coord_t(std::round(v))。</summary>
    private static long StdRound(double v) => Geo.SegmentVoronoi.MedialAxisGeometry.RoundHalfAway(v);

    private static double Distance(Point2 a, Point2 b)
    {
        double dx = b.X - a.X, dy = b.Y - a.Y;
        return Math.Sqrt((dx * dx) + (dy * dy));
    }

    /// <summary>按（多边形号，孔号）换孔。</summary>
    private static PolygonSet ReplaceAt(PolygonSet set, Dictionary<(int Polygon, int Hole), Point2[]> byPos) =>
        Rebuild(set, (p, h) => byPos.TryGetValue((p, h), out Point2[]? r) ? r : null);

    /// <summary>与某原孔逐点相同（poly_slice.points == poly_to_replace.first->points）的孔换成对应的多边形孔（取替换次序中第一个相同者）。</summary>
    private static PolygonSet ReplaceEqual(PolygonSet set, List<(Point2[] Original, Point2[] Polyhole)> pairs) =>
        Rebuild(set, (p, h) =>
        {
            ReadOnlySpan<Point2> ring = set[p].Hole(h);
            foreach ((Point2[] original, Point2[] polyhole) in pairs)
            {
                if (ring.SequenceEqual(original))
                {
                    return polyhole;
                }
            }

            return null;
        });

    private static PolygonSet Rebuild(PolygonSet set, Func<int, int, Point2[]?> replacement)
    {
        Polygon[]? polys = null;
        for (int p = 0; p < set.Count; p++)
        {
            Polygon poly = set[p];
            Point2[][]? holes = null;
            for (int h = 0; h < poly.HoleCount; h++)
            {
                if (replacement(p, h) is { } r)
                {
                    if (holes is null)
                    {
                        holes = new Point2[poly.HoleCount][];
                        for (int k = 0; k < holes.Length; k++)
                        {
                            holes[k] = poly.Hole(k).ToArray();
                        }
                    }

                    holes[h] = (Point2[])r.Clone();
                }
            }

            if (holes is not null)
            {
                polys ??= Copy(set);
                polys[p] = Polygon.CreateTrusted(poly.Outer.ToArray(), holes);
            }
        }

        if (polys is null)
        {
            return set;
        }

        if (GeoBackendSelection.IsLibrary)
        {
            return PolygonSet.CreateTrusted(polys, null); // 库直调后端：保持原版的环与次序
        }

        return PolygonSet.Create(polys); // 精确后端：重新规范化
    }

    private static Polygon[] Copy(PolygonSet set)
    {
        var a = new Polygon[set.Count];
        for (int i = 0; i < a.Length; i++)
        {
            a[i] = set[i];
        }

        return a;
    }
}
