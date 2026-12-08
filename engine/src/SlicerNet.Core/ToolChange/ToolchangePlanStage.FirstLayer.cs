using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Paths;
using SlicerNet.Core.Pipeline;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.ToolChange;

/// <summary>
/// 首层凸包点（打印坐标 nm）与不含塔的首层包围盒，供模板变量 <c>first_layer_print_*</c>、<c>adaptive_bed_mesh_*</c>、<c>first_layer_center_no_wipe_tower</c>。
/// <see cref="Unsupported"/> 非空时这组不能照原版算准（英文原因），模板引用即按"本引擎不提供"失败。
/// </summary>
internal sealed record FirstLayerHull(IReadOnlyList<Point2> BedPointsNm, string? Unsupported, (long MinX, long MinY, long MaxX, long MaxY)? NoTowerBoxNm, string? NoTowerUnsupported);

public sealed partial class ToolchangePlanStage
{
    /// <summary>
    /// 照原版 2.5.2 的首层凸包取点〔Print.cpp 的 process（psSkirtBrim 段）、finalize_first_layer_convex_hull、first_layer_islands、first_layer_wipe_tower_corners〕。
    /// 凸包与其点集的包围盒相同，这里只收点：
    /// <list type="number">
    /// <item>有 brim（<c>has_brim</c>）：brim 区域外轮廓（按 SCALED_RESOLUTION 道格拉斯–普克简化）与首层岛（各物体首层 lslices 外轮廓，逐实例）；</item>
    /// <item>出裙边（<c>has_skirt ∨ has_infinite_skirt ∨ has_brim</c> 时的 <c>_make_skirt</c>）收集的裙边占地凸包外扩点（与 S9 同一求法）；</item>
    /// <item>以上皆空时取首层岛；</item>
    /// <item>塔首层四角与锥包络（锥只在 type2 且墙型为 cone 时用锥角，否则锥角按 0）。</item>
    /// </list>
    /// 首层支撑（含筏）在原版按挤出覆盖区计入首层岛（<c>polygons_covered_by_spacing</c> 或树支撑首层 lslices），本引擎只有出线点：首层有支撑、且其出线点外扩一个线宽后
    /// 可能越出其余点的包围盒时，判不能算准（不给近似值）；否则照用其余点（支撑覆盖区不改包围盒）。
    /// </summary>
    private FirstLayerHull FirstLayerHullOf(SkirtSources src, ToolchangePlan planned, ToolChangeSettings settings, OutputLayerPlan output, SortedSet<int> usedHeads,
        LayerToolpaths[] layers, Slicing.TaskTranslation translation, ObjectTable objects)
    {
        var pts = new List<Point2>();
        Slicing.LayerSlices lslices = Slicing.LayerSlices.For(src.Regions, src.Slice.Plan);
        var islands = new List<Point2>();
        long? nbMinX = null, nbMinY = null, nbMaxX = null, nbMaxY = null;
        foreach (ObjectInfo obj in objects.Objects)
        {
            bool firstInstance = true;
            foreach (ObjectInstanceInfo inst in obj.Instances)
            {
                if (!inst.Printable)
                {
                    continue;
                }

                List<PolygonSet> all = lslices.AllLayers(new Model.ObjectRef(obj.Index, inst.Instance));
                if (all.Count == 0)
                {
                    continue;
                }

                PolygonSet first = all[0];
                for (int p = 0; p < first.Count; p++)
                {
                    foreach (Point2 q in first[p].Outer)
                    {
                        islands.Add(q);
                        if (firstInstance)
                        {
                            // 不含塔的首层中心只取各物体第一个实例的首层岛包围盒〔GCode.cpp；Print.cpp get_first_layer_bbox〕。
                            Point2 b = translation.ToBed(q);
                            nbMinX = Math.Min(nbMinX ?? b.X, b.X);
                            nbMinY = Math.Min(nbMinY ?? b.Y, b.Y);
                            nbMaxX = Math.Max(nbMaxX ?? b.X, b.X);
                            nbMaxY = Math.Max(nbMaxY ?? b.Y, b.Y);
                        }
                    }
                }

                firstInstance = false;
            }
        }

        bool hasBrim = HasBrim() || src.Brim is { Instances.Length: > 0 };   // PaintedBrim 的同一判法
        if (hasBrim && src.Brim is { } brim)
        {
            foreach (Brim.InstanceBrim b in brim.Instances)
            {
                for (int p = 0; p < b.Zone.Count; p++)
                {
                    pts.AddRange(Brim.BrimGeometry.DpRing(b.Zone[p].Outer) ?? b.Zone[p].Outer.ToArray());
                }
            }

            pts.AddRange(islands);
        }

        if (planned.Skirt is { } skirt)
        {
            foreach (SkirtGroup g in skirt.Groups)
            {
                pts.AddRange(SkirtPlanner.SkirtHullPoints(g, exactSpacing: true));
            }
        }
        else if (output.Count > 0 && (Ok(_view.GetInt("skirt_height"), "skirt_height") > 0 || hasBrim
            || (settings.SkirtLoops > 0 && Ok(_view.GetEnum("draft_shield"), "draft_shield") == "enabled")))
        {
            pts.AddRange(SkirtPlanner.HullOnlyPoints(SkirtInput(src, planned, settings, output, usedHeads, layers), exactSpacing: true));
        }

        bool islandsOnly = pts.Count == 0;
        if (islandsOnly)
        {
            pts.AddRange(islands);
        }

        string? unsupported = null;
        if (planned.Lane is not null)
        {
            unsupported = "the lane tower footprint is not the original's wipe tower";
        }
        else if (planned.Type1Tower is { } t1)
        {
            pts.AddRange(Type1TowerHullPoints(t1, settings.PrimeTowerWidthNm, 0, translation));   // type1 不打锥（2.5.2 Print.cpp）
        }
        else if (planned.Towers.Length > 0)
        {
            TowerPlan tower = planned.Towers[0];
            bool cone = Ok(_view.GetEnum("wipe_tower_wall_type"), "wipe_tower_wall_type") == "cone";
            pts.AddRange(SkirtPlanner.TowerHullPoints(tower, settings.PrimeTowerWidthNm, TowerFootprint.BrimWidthNm(settings, tower.HeightNm),
                cone ? Ok(_view.GetNumber("wipe_tower_cone_angle"), "wipe_tower_cone_angle").Value : 0));
        }

        var bed = new List<Point2>(pts.Count);
        foreach (Point2 p in pts)
        {
            bed.Add(translation.ToBed(p));
        }

        // 首层支撑：原版计入覆盖区，本引擎只有出线点。外扩一个线宽仍在包围盒内则不影响结果，否则判不能算准。
        bool supportNearEdge = false;
        if (layers.Length > 0 && bed.Count > 0 && (hasBrim || islandsOnly))
        {
            (long minX, long minY, long maxX, long maxY) = Box(bed);
            foreach ((long w, Point2 q) in FirstLayerSupportPoints(layers[0]))
            {
                Point2 b = translation.ToBed(q);
                if (b.X - w < minX || b.Y - w < minY || b.X + w > maxX || b.Y + w > maxY)
                {
                    supportNearEdge = true;
                    break;
                }
            }
        }

        if (unsupported is null && supportNearEdge)
        {
            unsupported = "first-layer support reaches the edge of the first-layer footprint (the original counts its covered area, not its centre lines)";
        }

        if (unsupported is null && bed.Count == 0)
        {
            unsupported = "the first layer has no footprint";
        }

        string? noTower = hasBrim ? "the original takes each object's brim bounding box here" : nbMinX is null ? "no object has a first layer" : null;
        return new FirstLayerHull(bed, unsupported, noTower is null ? (nbMinX!.Value, nbMinY!.Value, nbMaxX!.Value, nbMaxY!.Value) : null, noTower);
    }

    private static (long MinX, long MinY, long MaxX, long MaxY) Box(List<Point2> pts)
    {
        long minX = long.MaxValue, minY = long.MaxValue, maxX = long.MinValue, maxY = long.MinValue;
        foreach (Point2 p in pts)
        {
            minX = Math.Min(minX, p.X);
            minY = Math.Min(minY, p.Y);
            maxX = Math.Max(maxX, p.X);
            maxY = Math.Max(maxY, p.Y);
        }

        return (minX, minY, maxX, maxY);
    }

    /// <summary>首层支撑（含筏、支撑接触面）出线点与线宽。</summary>
    private static List<(long WidthNm, Point2 Point)> FirstLayerSupportPoints(LayerToolpaths layer)
    {
        var list = new List<(long, Point2)>();
        foreach (ToolBlock b in layer.Blocks)
        {
            foreach (PathSegment seg in b.Segments)
            {
                foreach (ExtrusionPath p in seg.Paths)
                {
                    if (p.Role is ExtrusionRole.Support or ExtrusionRole.SupportInterface or ExtrusionRole.SupportTransition)
                    {
                        foreach (Point2 q in p.Points)
                        {
                            list.Add((Math.Max(p.WidthNm, 0), q));
                        }
                    }
                }
            }
        }

        return list;
    }
}
