using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading;
using SlicerNet.Core.Arrange.Nest;
using SlicerNet.Core.Config;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Mdl;
using SlicerNet.Core.Mesh;
using SlicerNet.Core.Session;
using SlicerNet.Core.ToolChange;

namespace SlicerNet.Core.Arrange;

/// <summary>
/// 命令行 <c>--arrange</c> / <c>--allow-rotations</c>。<see cref="Arrange"/> 为 null 时同"其他值"（自动）：
/// 非 3MF 输入排布，3MF 不排〔照 Lix Snapmaker_Orca.cpp〕。
/// </summary>
public sealed record MeshArrangeOptions(int? Arrange, bool AllowRotations)
{
    /// <summary>不给两个选项时：自动、允许旋转。</summary>
    public static MeshArrangeOptions Default { get; } = new(null, true);

    /// <summary>非 3MF 输入是否排布（<c>--arrange 0</c> 关，其余开）。</summary>
    public bool MeshArrange => Arrange != 0;
}

/// <summary>一次 CLI 排布的结果：新场景（盘 1..<see cref="Plates"/>，实例为盘内变换）与夹取后的塔位（要塔时，写回第 0 盘的 wipe_tower_x/y）。</summary>
internal sealed record CliArrangeResult(Scene Scene, (float X, float Y, TowerFootprintEstimate Footprint)? Tower, int Plates);

/// <summary>
/// 命令行非 3MF 输入的全局排布〔照 Lix Snapmaker_Orca.cpp：多边形、塔、参数、排样、施加〕。
/// 排布多边形、施加变换与固定障碍区复用 arrange-model 的移植（<see cref="ModelArrangeEdit"/>、<see cref="AppendPlacement"/>）；参数照命令行一套设，不走 GUI 的 init_arrange_params。
/// </summary>
internal static class CliArrange
{
    /// <summary>排布坐标上限（nm）：Clipper1 hiRange 的 1/4，给排样中的外扩、平移与床坐标相加留余量。</summary>
    private const long ArrangeRangeNm = Geo.Region.Clipper.Clipper1.ClipperBase.hiRange / 4;

    private static bool OutOfArrangeRange(List<ArrangePolygon> polys)
    {
        static bool Out(long v) => v > ArrangeRangeNm || v < -ArrangeRangeNm;
        foreach (ArrangePolygon ap in polys)
        {
            if (Out(ap.Translation.X) || Out(ap.Translation.Y))
            {
                return true;
            }

            foreach (Point2 q in ap.Contour)
            {
                if (Out(q.X) || Out(q.Y))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <param name="cancellation">取消时排样经 <see cref="ArrangeParams.StopCondition"/> 停下，随后抛 <see cref="OperationCanceledException"/>，不交出半排的场景。</param>
    public static CliArrangeResult Apply(Scene scene, EffectiveConfig effective, int filamentCount, bool allowRotations, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(effective);
        SessionConfig cfg = Pipeline.M4Inputs.InputConfigOf(effective);
        Point2[] bedShape = ModelArrangeEdit.BedShape(cfg);
        if (bedShape.Length < 3)
        {
            return new CliArrangeResult(scene, null, Math.Max(1, scene.Plates.Count));
        }

        // 场景物体转成文档物体（mm）：凸包与施加变换都按 mm 算，与 arrange-model 同一套。没有实例的物体不转。
        bool calibrationStripped = false;
        ImmutableArray<DocumentObject> objects = DocumentImport.CollectObjects(scene, null, false, ref calibrationStripped, CancellationToken.None).ToImmutable();
        var sceneIndex = new List<int>(objects.Length);
        for (int o = 0; o < scene.Objects.Count; o++)
        {
            if (scene.Objects[o].Instances.Count > 0)
            {
                sceneIndex.Add(o);
            }
        }

        // 全部实例的排布多边形；不可打印的另排。itemid 取当时 selected 的件数（原版同）。
        var selected = new List<ArrangePolygon>();
        var unprintable = new List<ArrangePolygon>();
        var selectedOf = new List<(int Object, int Instance)>();
        var unprintableOf = new List<(int Object, int Instance)>();
        double sceneHeight = 0;
        for (int o = 0; o < objects.Length; o++)
        {
            for (int i = 0; i < objects[o].Instances.Length; i++)
            {
                DocumentInstance inst = objects[o].Instances[i];
                ArrangePolygon ap = ModelArrangeEdit.InstanceArrangePoly(cfg, objects[o], inst);
                ap.ItemId = selected.Count;
                sceneHeight = Math.Max(sceneHeight, ap.Height);
                if (inst.Printable)
                {
                    selected.Add(ap);
                    selectedOf.Add((o, i));
                }
                else
                {
                    unprintable.Add(ap);
                    unprintableOf.Add((o, i));
                }
            }
        }

        // 坐标越界：Clipper1 排不了，整场景不排、原样交回，由 P0 放置报前置条件错误（E-MESH-PLACEMENT-RANGE 等，退出码 5）。
        if (OutOfArrangeRange(selected) || OutOfArrangeRange(unprintable))
        {
            return new CliArrangeResult(scene, null, Math.Max(1, scene.Plates.Count));
        }

        bool seq = SessionLookup.Text(cfg, "print_sequence") is string ps && NativeOptionCodec.TrimC(ps) == "by object";
        bool smooth = SessionLookup.Text(cfg, "timelapse_type") is string tl && NativeOptionCodec.TrimC(tl) is "1" or "smooth";

        // 塔：命令行没有 --load-filament-ids，from_project 恒真：每盘耗材数照 get_extruders_under_cli；塔开、非逐件（平滑延时摄影例外）、
        // 耗材数 > 1（平滑延时摄影时 > 0）才要塔。耗材读不出（支撑耗材按限制选）时取各件耗材的并集。
        SortedSet<int> used = TowerClampPlanner.PlateFilaments(scene, effective, filamentCount) ?? Union(selected);
        bool towerAllowed = SessionLookup.Bool(cfg, "enable_prime_tower") && (smooth || !seq);
        bool needTower = towerAllowed && (used.Count > 1 || (used.Count > 0 && smooth));

        var regions = new List<(string Name, Point2[] Ring)>();
        (float X, float Y, TowerFootprintEstimate Footprint)? tower = null;
        AppendPlacement.Obstacles(cfg, seq && !smooth, used, objects, sceneHeight, 0, needTower, regions, (x, y, f) => tower = (x, y, f));

        // Step-2（5978–6006）：参数复位后逐项设；clearance 直接取配置（不加裙边偏移），开旋转时不关 Y 轴对齐。
        var p = new ArrangeParams
        {
            AllowRotations = allowRotations,
            AllowMultiMaterialsOnSamePlate = true,
            AvoidExtrusionCaliRegion = false,
            ClearanceHeightToRod = (float)SessionLookup.Number(cfg, "extruder_clearance_height_to_rod", 0),
            ClearanceHeightToLid = (float)SessionLookup.Number(cfg, "extruder_clearance_height_to_lid", 0),
            ClearanceRadius = (float)SessionLookup.Number(cfg, "extruder_clearance_radius", 0),
            NozzleHeight = (float)SessionLookup.Number(cfg, "nozzle_height", 0),
            AlignCenter = AppendPlacement.AlignCenter(cfg),
            PrintableHeight = (float)SessionLookup.Number(cfg, "printable_height", 256),
            MinObjDistance = 0,
            IsSeqPrint = seq,
            AlignToYAxis = SessionLookup.Text(cfg, "printer_structure") is string structure && NativeOptionCodec.TrimC(structure) == "i3",
            StopCondition = () => cancellation.IsCancellationRequested,
        };
        if (p.IsSeqPrint)
        {
            p.BedShrinkX = Arrangement.BedShrinkSeqPrint;
            p.BedShrinkY = Arrangement.BedShrinkSeqPrint;
        }

        var unselected = new List<ArrangePolygon>();
        int beds = Math.Clamp(selected.Count, 1, ModelPlates.MaxPlates);
        foreach ((string name, Point2[] ring) in regions)
        {
            bool isTower = name == "WipeTower";
            var region = new ArrangePolygon
            {
                Contour = ring,
                Translation = new Point2(0, 0),
                Rotation = 0,
                IsVirtObject = true,
                IsWipeTower = isTower,
                BedIdx = 0,
                Height = 1,
                Name = name,
                ExtrudeIds = [1],
            };
            if (isTower)
            {
                region.Priority++; // 5967
            }
            else
            {
                ArrangePolygon excluded = region.Clone();
                excluded.Inflation = (long)(1 / Arrangement.ScalingFactor);
                p.ExcludedRegions.Add(excluded);
            }

            for (int b = 0; b < beds; b++)
            {
                ArrangePolygon copy = region.Clone();
                copy.BedIdx = b;
                unselected.Add(copy);
            }
        }

        Arrangement.UpdateArrangeParams(p, (float)AppendPlacement.RealSkirtDistance(cfg));
        Arrangement.UpdateSelectedItemsInflation(selected, bedShape, p);
        Arrangement.UpdateUnselectedItemsInflation(unselected, p);
        Arrangement.UpdateSelectedItemsAxisAlign(selected, p);
        Point2[] bed = Arrangement.GetShrinkBedPoints(bedShape, p);

        // Step-3（6024–6025）。
        if (selected.Count > 0)
        {
            Arrangement.Arrange(selected, unselected, bed, p);
        }

        if (unprintable.Count > 0)
        {
            Arrangement.Arrange(unprintable, [], bed, p);
        }

        cancellation.ThrowIfCancellationRequested();

        // 第 b 块床 → 盘 b + 1；不可打印的件放到最后一块床之后；
        // 放不下的件（比床大）照原版放到一块新盘的左上角，不留在第 1 盘。
        int bedMax = 0;
        foreach (ArrangePolygon ap in selected)
        {
            bedMax = Math.Max(bedMax, ap.BedIdx);
        }

        foreach (ArrangePolygon ap in unprintable)
        {
            ap.BedIdx = bedMax + 1; // 6083：不论排样结果
        }

        int newPlate = bedMax + 1 + (unprintable.Count > 0 ? 1 : 0);
        double by0 = double.PositiveInfinity, by1 = double.NegativeInfinity;
        foreach (Point2 q in bedShape)
        {
            by0 = Math.Min(by0, q.Y * Arrangement.ScalingFactor);
            by1 = Math.Max(by1, q.Y * Arrangement.ScalingFactor);
        }

        int plateDepth = (int)(by1 - by0); // PartPlate::m_depth（整数 mm）

        // 每个实例的盘号（1 起）与盘内变换。原版按盘阵平移到世界坐标，切某盘时再减该盘原点，两步相抵，这里直接取盘内平移。
        var transforms = new Affine34?[objects.Length][];
        var plateOf = new int[objects.Length][];
        for (int o = 0; o < objects.Length; o++)
        {
            transforms[o] = new Affine34?[objects[o].Instances.Length];
            plateOf[o] = new int[objects[o].Instances.Length];
        }

        int plates = 1;
        void Place(ArrangePolygon ap, (int Object, int Instance) at)
        {
            if (ap.BedIdx < 0)
            {
                (long sx, long sy) = RotatedSize(ap);
                ap.BedIdx = newPlate;
                ap.Translation = new Point2((long)(0.5 * sx), (long)(Arrangement.Scaled(plateDepth) - (0.5 * sy)));
            }

            plateOf[at.Object][at.Instance] = ap.BedIdx + 1;
            plates = Math.Max(plates, ap.BedIdx + 1);
            transforms[at.Object][at.Instance] = ModelArrangeEdit.ApplyArrangeResult(objects[at.Object].Instances[at.Instance].Transform, ap.Translation, ap.Rotation);
        }

        for (int k = 0; k < selected.Count; k++)
        {
            Place(selected[k], selectedOf[k]);
        }

        for (int k = 0; k < unprintable.Count; k++)
        {
            Place(unprintable[k], unprintableOf[k]);
        }

        // 写回场景：mm 平移换回文件单位（线性部分不变）；盘 1..P 按盘号列成员。
        var result = new List<ModelObject>(scene.Objects.Count);
        var members = new List<(int, int)>[plates];
        for (int k = 0; k < plates; k++)
        {
            members[k] = [];
        }

        int next = 0;
        for (int o = 0; o < scene.Objects.Count; o++)
        {
            ModelObject obj = scene.Objects[o];
            if (next >= sceneIndex.Count || sceneIndex[next] != o)
            {
                result.Add(obj);
                continue;
            }

            Affine34?[] placed = transforms[next];
            int[] onPlate = plateOf[next++];
            double scale = obj.Parts.Count == 0 ? 1.0 : obj.Parts[0].Mesh.NmPerUnit / 1e6;
            bool translationInMm = obj.Parts.Count != 0 && obj.Parts[0].Mesh.TranslationInMm;
            var instances = new List<Instance>(obj.Instances.Count);
            for (int i = 0; i < obj.Instances.Count; i++)
            {
                instances.Add(placed[i] is Affine34 m ? obj.Instances[i] with { Transform = ToRaw(m, scale, translationInMm) } : obj.Instances[i]);
                members[onPlate[i] - 1].Add((o, i));
            }

            result.Add(new ModelObject(obj.Id, obj.Name, obj.Parts, instances, obj.Settings, obj.HeightRanges, obj.LayerHeightProfile, obj.BrimPoints));
        }

        var plateList = new List<Plate>(plates);
        for (int k = 0; k < plates; k++)
        {
            plateList.Add(new Plate(k + 1, members[k]) { Synthesized = true });
        }
        var arranged = new Scene(scene.Style, result, plateList, scene.Report, scene.Features, scene.PlateSettings, sourceFormat: scene.SourceFormat);
        return new CliArrangeResult(arranged, needTower ? tower : null, plates);
    }

    /// <summary>transformed_poly 的包围盒尺寸（按转角转后的轮廓，不含平移）。</summary>
    private static (long X, long Y) RotatedSize(ArrangePolygon ap)
    {
        double c = Math.Cos(ap.Rotation), s = Math.Sin(ap.Rotation);
        long x0 = long.MaxValue, y0 = long.MaxValue, x1 = long.MinValue, y1 = long.MinValue;
        foreach (Point2 q in ap.Contour)
        {
            long x = (long)NestGeo.RoundAway((c * q.X) - (s * q.Y)), y = (long)NestGeo.RoundAway((c * q.Y) + (s * q.X));
            x0 = Math.Min(x0, x);
            y0 = Math.Min(y0, y);
            x1 = Math.Max(x1, x);
            y1 = Math.Max(y1, y);
        }

        return x0 > x1 ? (0, 0) : (x1 - x0, y1 - y0);
    }

    private static SortedSet<int> Union(List<ArrangePolygon> items)
    {
        var set = new SortedSet<int>();
        foreach (ArrangePolygon ap in items)
        {
            set.UnionWith(ap.ExtrudeIds);
        }

        return set;
    }

    private static AffineRaw ToRaw(Affine34 m, double scale, bool translationInMm)
    {
        double k = scale == 1.0 || translationInMm ? 1.0 : scale;
        return new AffineRaw(
            m.A00, m.A10, m.A20,
            m.A01, m.A11, m.A21,
            m.A02, m.A12, m.A22,
            m.A03 / k, m.A13 / k, m.A23 / k);
    }
}
