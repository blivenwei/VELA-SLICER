using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading;
using SlicerNet.Core.Arrange;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.Region;
using SlicerNet.Core.Mesh;
using SlicerNet.Core.Slicing;
using SlicerNet.Core.ToolChange;

namespace SlicerNet.Core.Session;

/// <summary>append 报告中的一个固定障碍区（<c>arrangeObstacles[]</c>）：名字与盘局部坐标下的包围盒（mm）。</summary>
public sealed record ArrangeObstacle(string Name, double MinX, double MinY, double MaxX, double MaxY);

/// <summary>
/// append-model 的摆放，在目标盘的局部坐标（盘原点为 0）中进行，目标盘上已有的实例不动。
/// 目标盘为空：多盘或粘贴时整组在床上居中、最低点落到 Z = 0，否则保持文件坐标（<c>kept</c>）。
/// 目标盘不空：新件为选中件、已有件为固定件交给排布器，位置逐件核验（<c>arranged</c>）；不合或没排上的取离排布中心最近的网格空位（≤ 500 件，<c>free-space</c>）；
/// 仍放不下的排到床右侧一排，间距 6 mm（<c>row</c>）。超出床尺寸的实例最后居中（<c>oversize</c>）。
/// 间距照原版"自动"间距：新件按自身 brim / 支撑外扩，再加已有件中最大的外扩量（已有件本身不外扩）；固定障碍区外扩 1 mm。
/// </summary>
internal static class AppendPlacement
{
    public const string Kept = "kept";
    public const string Arranged = "arranged";
    public const string FreeSpace = "free-space";
    public const string Row = "row";
    public const string Oversize = "oversize";

    /// <summary>克隆不排列：照原版放到离源最近的空格（<see cref="NearestCellPlacement"/>）。</summary>
    public const string NearestCell = "nearest-cell";

    /// <summary>原版 SCALING_FACTOR：1 个整数单位 = 1e-6 mm。</summary>
    private const double ScalingFactor = 0.000001;

    private const double RowGap = 6;

    private const int SearchLimit = 500;

    /// <summary>
    /// 摆放 <paramref name="appended"/>（就地改其实例变换；盘局部坐标）。<paramref name="fixedItems"/> 为目标盘上已有的实例，
    /// <paramref name="fixedShift"/> 加到其世界坐标上得盘局部坐标。返回 <c>placement</c>；目标盘不空时把障碍区写进 <paramref name="obstacles"/>。
    /// </summary>
    public static string Place(
        SessionConfig cfg,
        PlateLayout? layout,
        IReadOnlyList<(DocumentObject Object, DocumentInstance Instance)> fixedItems,
        (double X, double Y) fixedShift,
        ImmutableArray<DocumentObject>.Builder appended,
        bool centreGroup,
        int towerPlate,
        List<ArrangeObstacle> obstacles,
        CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        ArgumentNullException.ThrowIfNull(fixedItems);
        ArgumentNullException.ThrowIfNull(appended);
        ArgumentNullException.ThrowIfNull(obstacles);
        if (layout is null)
        {
            // 没有床形（printable_area 无效）时无从摆放，保持文件坐标。
            return Kept;
        }

        string placement = Kept;
        if (fixedItems.Count == 0)
        {
            if (centreGroup)
            {
                CentreGroup(layout, appended);
            }
        }
        else
        {
            placement = Arrange(cfg, fixedItems, fixedShift, appended, towerPlate, obstacles, cancel);
        }

        // 超出床尺寸的实例在床上居中（仍属目标盘，由 scene-validation 报警）。
        double bedW = layout.BedMax.X - layout.BedMin.X, bedH = layout.BedMax.Y - layout.BedMin.Y;
        double cx = (layout.BedMin.X + layout.BedMax.X) / 2, cy = (layout.BedMin.Y + layout.BedMax.Y) / 2;
        for (int o = 0; o < appended.Count; o++)
        {
            DocumentObject obj = appended[o];
            ImmutableArray<DocumentInstance>.Builder insts = obj.Instances.ToBuilder();
            bool moved = false;
            for (int i = 0; i < insts.Count; i++)
            {
                if (PlateLayout.WorldBounds(obj, insts[i]) is { } b && (b.MaxX - b.MinX > bedW || b.MaxY - b.MinY > bedH))
                {
                    insts[i] = Shift(insts[i], cx - ((b.MinX + b.MaxX) / 2), cy - ((b.MinY + b.MaxY) / 2), 0);
                    moved = true;
                    placement = Oversize;
                }
            }

            if (moved)
            {
                appended[o] = obj with { Instances = insts.ToImmutable() };
            }
        }

        return placement;
    }

    private static void CentreGroup(PlateLayout layout, ImmutableArray<DocumentObject>.Builder appended)
    {
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity, minZ = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        foreach (DocumentObject o in appended)
        {
            foreach (DocumentInstance i in o.Instances)
            {
                if (PlateLayout.WorldBounds(o, i) is { } b)
                {
                    minX = Math.Min(minX, b.MinX);
                    minY = Math.Min(minY, b.MinY);
                    minZ = Math.Min(minZ, b.MinZ);
                    maxX = Math.Max(maxX, b.MaxX);
                    maxY = Math.Max(maxY, b.MaxY);
                }
            }
        }

        if (!double.IsFinite(minX))
        {
            return;
        }

        double dx = ((layout.BedMin.X + layout.BedMax.X) / 2) - ((minX + maxX) / 2);
        double dy = ((layout.BedMin.Y + layout.BedMax.Y) / 2) - ((minY + maxY) / 2);
        for (int k = 0; k < appended.Count; k++)
        {
            appended[k] = DocumentImport.Translate(appended[k], dx, dy, -minZ);
        }
    }

    /// <summary>
    /// 目标盘不空时的摆放：排出的位置逐件核验（<see cref="ModelArrangeEdit.PlacementCheck"/>）；不合或没排上的取网格空位（≤ 500 件），
    /// 仍放不下的排到床右侧一排。返回 <c>arranged</c>、<c>free-space</c> 或 <c>row</c>。
    /// </summary>
    private static string Arrange(
        SessionConfig cfg,
        IReadOnlyList<(DocumentObject Object, DocumentInstance Instance)> fixedItems,
        (double X, double Y) fixedShift,
        ImmutableArray<DocumentObject>.Builder appended,
        int towerPlate,
        List<ArrangeObstacle> obstacles,
        CancellationToken cancel)
    {
        // 排布件（get_instance_arrange_poly）：已有件为固定件（盘局部坐标），新件按对象、实例次序为选中件。
        var fixedList = new List<ArrangePolygon>(fixedItems.Count);
        var layerObjects = new List<DocumentObject>();
        var seen = new HashSet<DocumentObject>(ReferenceEqualityComparer.Instance);
        foreach ((DocumentObject o, DocumentInstance i) in fixedItems)
        {
            ArrangePolygon ap = ModelArrangeEdit.InstanceArrangePoly(cfg, o, i);
            ap.Translation = new Point2(ap.Translation.X + Scaled(fixedShift.X), ap.Translation.Y + Scaled(fixedShift.Y));
            ap.ItemId = fixedList.Count;
            fixedList.Add(ap);
            if (seen.Add(o))
            {
                layerObjects.Add(o);
            }
        }

        var selected = new List<ArrangePolygon>();
        var targets = new List<(int Object, int Instance)>();
        for (int o = 0; o < appended.Count; o++)
        {
            DocumentObject obj = appended[o];
            for (int i = 0; i < obj.Instances.Length; i++)
            {
                ArrangePolygon ap = ModelArrangeEdit.InstanceArrangePoly(cfg, obj, obj.Instances[i]);
                ap.ItemId = selected.Count;
                selected.Add(ap);
                targets.Add((o, i));
            }

            layerObjects.Add(obj);
        }

        var p = new ArrangeParams
        {
            StopCondition = () => cancel.IsCancellationRequested,
            MinObjDistance = 0,
            AllowRotations = false,
            AllowMultiMaterialsOnSamePlate = true,
            AvoidExtrusionCaliRegion = false,
        };
        if (cfg.TryGetDouble("extruder_clearance_height_to_rod", out double rod))
        {
            p.ClearanceHeightToRod = (float)rod;
        }

        if (cfg.TryGetDouble("extruder_clearance_height_to_lid", out double lid))
        {
            p.ClearanceHeightToLid = (float)lid;
        }

        if (cfg.TryGetDouble("extruder_clearance_radius", out double radius))
        {
            p.ClearanceRadius = (float)radius;
        }

        if (cfg.TryGetDouble("printable_height", out double printableHeight))
        {
            p.PrintableHeight = (float)printableHeight;
        }

        if (cfg.TryGetDouble("nozzle_height", out double nozzleHeight))
        {
            p.NozzleHeight = (float)nozzleHeight;
        }

        if (SessionLookup.Text(cfg, "best_object_pos") is not null)
        {
            p.AlignCenter = AlignCenter(cfg);
        }

        p.IsSeqPrint = SessionLookup.Text(cfg, "print_sequence") is string ps && NativeOptionCodec.TrimC(ps) == "by object";
        if (p.IsSeqPrint)
        {
            p.BedShrinkX = Arrangement.BedShrinkSeqPrint;
            p.BedShrinkY = Arrangement.BedShrinkSeqPrint;
        }

        var usedFilaments = new SortedSet<int>();
        double height = 0;
        foreach (List<ArrangePolygon> list in (ReadOnlySpan<List<ArrangePolygon>>)[selected, fixedList])
        {
            foreach (ArrangePolygon ap in list)
            {
                usedFilaments.UnionWith(ap.ExtrudeIds);
                height = Math.Max(height, ap.Height);
            }
        }

        var regions = new List<(string Name, Point2[] Ring)>();
        Obstacles(cfg, p.IsSeqPrint, usedFilaments, layerObjects, height, towerPlate, null, regions);
        foreach ((string name, Point2[] ring) in regions)
        {
            (long MinX, long MinY, long MaxX, long MaxY) b = Box(ring);
            obstacles.Add(new ArrangeObstacle(name, b.MinX * ScalingFactor, b.MinY * ScalingFactor, b.MaxX * ScalingFactor, b.MaxY * ScalingFactor));
            fixedList.Add(new ArrangePolygon
            {
                Contour = ring,
                Translation = new Point2(0, 0),
                Rotation = 0,
                IsVirtObject = true,
                IsWipeTower = name == "WipeTower",
                BedIdx = 0,
                Height = 1,
                Name = name,
                ExtrudeIds = [1],
            });
        }

        // 已有实件不外扩（原版的排布器会丢掉外扩后出床的固定件），其最大外扩量加到新件上；虚拟区（塔、排除区）带 1 mm 间隙作普通障碍。
        Point2[] bedShape = ModelArrangeEdit.BedShape(cfg);
        Arrangement.UpdateArrangeParams(p, (float)RealSkirtDistance(cfg));
        Arrangement.UpdateSelectedItemsInflation(selected, bedShape, p);
        Arrangement.UpdateUnselectedItemsInflation(fixedList, p);
        long moved = 0;
        foreach (ArrangePolygon ap in fixedList)
        {
            if (!ap.IsVirtObject)
            {
                moved = Math.Max(moved, ap.Inflation);
                ap.Inflation = 0;
            }
        }

        foreach (ArrangePolygon ap in selected)
        {
            ap.Inflation += moved;
        }

        foreach (ArrangePolygon ap in fixedList)
        {
            ap.IsVirtObject = false;
        }

        Point2[] bed = Arrangement.GetShrinkBedPoints(bedShape, p);

        // 没有模型部件顶点的实例不占地，不交排布器、原地不动（原版把空轮廓也交给排布器，我方排布器与核验不收空轮廓）。
        // 退化轮廓（不足 3 点）照原版交排布器（排布器内部跳过、留在原位）并照常核验。
        var nested = new List<ArrangePolygon>(selected.Count);
        foreach (ArrangePolygon ap in selected)
        {
            if (ap.Contour.Length > 0)
            {
                nested.Add(ap);
            }
        }

        if (nested.Count > 0)
        {
            Arrangement.Arrange(nested, fixedList, bed, p);
        }

        cancel.ThrowIfCancellationRequested();

        var check = new ModelArrangeEdit.PlacementCheck(bed, p.AlignCenter);
        foreach (ArrangePolygon ap in fixedList)
        {
            check.OccupyFixed(ap);
        }

        bool searched = false;
        var unfit = new List<int>();
        for (int s = 0; s < selected.Count; s++)
        {
            ArrangePolygon ap = selected[s];
            if (ap.Contour.Length == 0)
            {
                continue;
            }

            bool placed = ap.BedIdx == 0 && check.Valid(ap, ap.Translation);
            cancel.ThrowIfCancellationRequested();
            if (!placed && selected.Count <= SearchLimit && check.FindFree(ap, cancel))
            {
                placed = true;
                searched = true;
            }

            if (placed)
            {
                check.OccupyPlaced(ap);
                (int o, int i) = targets[s];
                DocumentObject obj = appended[o];
                DocumentInstance inst = obj.Instances[i];
                Affine34 t = ModelArrangeEdit.ApplyArrangeResult(inst.Transform, ap.Translation, ap.Rotation);
                appended[o] = obj with { Instances = obj.Instances.SetItem(i, inst with { Transform = t }) };
            }
            else
            {
                unfit.Add(s);
            }
        }

        if (unfit.Count == 0)
        {
            return searched ? FreeSpace : Arranged;
        }

        var unfitSet = new HashSet<int>(unfit);
        double pMinY = double.PositiveInfinity, pMaxX = double.NegativeInfinity;
        foreach ((DocumentObject o, DocumentInstance i) in fixedItems)
        {
            if (PlateLayout.WorldBounds(o, i) is { } b)
            {
                pMinY = Math.Min(pMinY, b.MinY + fixedShift.Y);
                pMaxX = Math.Max(pMaxX, b.MaxX + fixedShift.X);
            }
        }

        for (int s = 0; s < selected.Count; s++)
        {
            (int o, int i) = targets[s];
            if (!unfitSet.Contains(s) && PlateLayout.WorldBounds(appended[o], appended[o].Instances[i]) is { } b)
            {
                pMinY = Math.Min(pMinY, b.MinY);
                pMaxX = Math.Max(pMaxX, b.MaxX);
            }
        }

        (long MinX, long MinY, long MaxX, long MaxY) bedBox = Box(bed);
        if (!double.IsFinite(pMinY))
        {
            pMinY = bedBox.MinY * ScalingFactor;
        }

        double x = Math.Max(pMaxX, bedBox.MaxX * ScalingFactor) + RowGap;
        foreach (int s in unfit)
        {
            (int o, int i) = targets[s];
            if (PlateLayout.WorldBounds(appended[o], appended[o].Instances[i]) is not { } b)
            {
                continue;
            }

            MoveInstance(appended, o, i, x - b.MinX, pMinY - b.MinY);
            x += (b.MaxX - b.MinX) + RowGap;
        }

        return Row;
    }

    /// <summary>
    /// 固定障碍区，append 与 arrange-model 共用。<paramref name="height"/> 为场景最高实例的高（塔的占地估算用），
    /// <paramref name="needTower"/> 不为 null 时代替"用到多于一个耗材或平滑延时摄影"的判断；<paramref name="towerPlaced"/> 收夹取后的塔位与占地估算。
    /// </summary>
    internal static void Obstacles(
        SessionConfig cfg,
        bool seq,
        SortedSet<int> used,
        IReadOnlyList<DocumentObject> layerObjects,
        double height,
        int towerPlate,
        bool? needTower,
        List<(string Name, Point2[] Ring)> output,
        Action<float, float, TowerFootprintEstimate>? towerPlaced = null)
    {
        bool smooth = SessionLookup.Text(cfg, "timelapse_type") is string tl && NativeOptionCodec.TrimC(tl) is "1" or "smooth";
        if (SessionLookup.Bool(cfg, "enable_prime_tower") && !seq && (needTower ?? (used.Count > 1 || smooth)))
        {
            var ids = new List<int>();
            foreach (int id in used)
            {
                if (id > 0)
                {
                    ids.Add(id - 1);
                }
            }

            int towerFilament = (int)SessionLookup.Number(cfg, "wipe_tower_filament", 0);
            if (towerFilament > 0 && used.Count > 1 && !used.Contains(towerFilament))
            {
                ids.Add(towerFilament - 1);
            }

            double globalLayer = SessionLookup.Number(cfg, "layer_height", 0.08);
            double layer = double.MaxValue;
            foreach (DocumentObject o in layerObjects)
            {
                double own = o.ExactConfig.TryGetValue("layer_height", out string? lt) && NativeOptionCodec.TryNumber(NativeOptionCodec.TrimC(lt), false, out double lv, out _) ? lv : globalLayer;
                layer = Math.Min(layer, own);
            }

            if (layer == double.MaxValue)
            {
                layer = globalLayer;
            }

            TowerEstimateInputs inputs = WipeTowerEstimate.Inputs(cfg, ids, layer, height, smooth, SessionLookup.Bool(cfg, "enable_wrapping_detection"));
            TowerFootprintEstimate f2 = TowerEstimate.Footprint(inputs);
            List<double> xs = SessionLookup.Numbers(cfg, "wipe_tower_x");
            List<double> ys = SessionLookup.Numbers(cfg, "wipe_tower_y");
            if (f2.Depth > 0 && xs.Count > 0 && ys.Count > 0 && cfg.TryGetPoints("printable_area", out (double X, double Y)[] area) && area.Length >= 3)
            {
                double bx0 = double.PositiveInfinity, by0 = double.PositiveInfinity, bx1 = double.NegativeInfinity, by1 = double.NegativeInfinity;
                foreach ((double px, double py) in area)
                {
                    bx0 = Math.Min(bx0, px);
                    by0 = Math.Min(by0, py);
                    bx1 = Math.Max(bx1, px);
                    by1 = Math.Max(by1, py);
                }

                // 每盘一项的向量较短时取首项（原版 ConfigOptionVector::get_at）。
                double tx = towerPlate < xs.Count ? xs[towerPlate] : xs[0];
                double ty = towerPlate < ys.Count ? ys[towerPlate] : ys[0];
                (float x, float y, float brim) = TowerEstimate.Place((float)tx, (float)ty, f2, (float)(bx1 - bx0), (float)(by1 - by0), inputs.OutlineWall, inputs.ConeAngle);
                float w = (float)f2.Width, d = (float)f2.Depth;
                output.Add(("WipeTower", Rectangle(x - brim, y - brim, x + w + brim, y + d + brim)));
                towerPlaced?.Invoke(x, y, f2);
            }
        }

        if (cfg.TryGetPoints("bed_exclude_area", out (double X, double Y)[] exclude))
        {
            for (int i = 0; i + 3 < exclude.Length; i += 4)
            {
                double x0 = double.PositiveInfinity, y0 = double.PositiveInfinity, x1 = double.NegativeInfinity, y1 = double.NegativeInfinity;
                for (int k = i; k < i + 4; k++)
                {
                    x0 = Math.Min(x0, exclude[k].X);
                    y0 = Math.Min(y0, exclude[k].Y);
                    x1 = Math.Max(x1, exclude[k].X);
                    y1 = Math.Max(y1, exclude[k].Y);
                }

                if (x1 - x0 > 0 && y1 - y0 > 0)
                {
                    output.Add(("ExcludedRegion" + (i / 4).ToString(System.Globalization.CultureInfo.InvariantCulture), Rectangle(x0, y0, x1, y1)));
                }
            }
        }

        if (SessionLookup.Bool(cfg, "enable_wrapping_detection") && cfg.TryGetPoints("wrapping_exclude_area", out (double X, double Y)[] wrap) && wrap.Length >= 3)
        {
            var ring = new Point2[wrap.Length];
            for (int k = 0; k < wrap.Length; k++)
            {
                ring[k] = new Point2(Scaled(wrap[k].X), Scaled(wrap[k].Y));
            }

            output.Add(("WrappingRegion", ring));
        }
    }

    /// <summary>
    /// 原版 get_real_skirt_dist：有裙边（高度与圈数都 &gt; 0，或开了防风罩）时为 裙边距离 + 圈数 × 线宽；
    /// 线宽依次取首层线宽、线宽（各取第一列的数值）、最大喷嘴直径、0.4。
    /// </summary>
    internal static double RealSkirtDistance(SessionConfig cfg)
    {
        double height = SessionLookup.Number(cfg, "skirt_height", 0), loops = SessionLookup.Number(cfg, "skirt_loops", 0);
        bool shield = SessionLookup.Text(cfg, "draft_shield") is string ds && NativeOptionCodec.TrimC(ds) is not ("disabled" or "0");
        if (!((height > 0 && loops > 0) || shield))
        {
            return 0;
        }

        double dist = SessionLookup.Number(cfg, "skirt_distance", 0);
        if (shield && loops == 0)
        {
            loops = 1;
        }

        double width = (float)SessionLookup.Number(cfg, "initial_layer_line_width", 0);
        if (width <= 0)
        {
            width = (float)SessionLookup.Number(cfg, "line_width", 0);
        }

        if (width <= 0)
        {
            List<double> nd = SessionLookup.Numbers(cfg, "nozzle_diameter");
            width = 0.4;
            if (nd.Count > 0)
            {
                width = nd[0];
                foreach (double d in nd)
                {
                    width = Math.Max(width, d);
                }
            }
        }

        return (float)(dist + (loops * width));
    }

    /// <summary>原版 best_object_pos（缺省 0.5x0.5）：排布中心在床包围盒中的相对位置。</summary>
    internal static (double X, double Y) AlignCenter(SessionConfig cfg)
    {
        if (SessionLookup.Text(cfg, "best_object_pos") is string t)
        {
            string s = NativeOptionCodec.TrimC(t);
            int x = s.IndexOf('x', StringComparison.Ordinal);
            if (x > 0 && NativeOptionCodec.TryNumber(s[..x], false, out double ax, out _) && NativeOptionCodec.TryNumber(s[(x + 1)..], false, out double ay, out _)
                && double.IsFinite(ax) && double.IsFinite(ay))
            {
                return (ax, ay);
            }
        }

        return (0.5, 0.5);
    }

    /// <summary>斜接外扩（斜接限 3，同原版 offset 缺省）；返回外环。</summary>
    internal static List<Point2[]> Inflate(Point2[] ring, long delta)
    {
        var result = new List<Point2[]>();
        if (ring.Length < 3)
        {
            return result;
        }

        PolygonSet set = RegionOps.Offset(RingInput.FromRings([ring]), delta, new OffsetOptions { Join = JoinKind.Miter, MiterLimit = 3.0 });
        for (int i = 0; i < set.Count; i++)
        {
            result.Add(set[i].Outer.ToArray());
        }

        return result;
    }

    private static Point2[] Rectangle(double x0, double y0, double x1, double y1) =>
        [new(Scaled(x0), Scaled(y0)), new(Scaled(x1), Scaled(y0)), new(Scaled(x1), Scaled(y1)), new(Scaled(x0), Scaled(y1))];

    private static (long MinX, long MinY, long MaxX, long MaxY) Box(Point2[] ring)
    {
        (long MinX, long MinY, long MaxX, long MaxY) b = (long.MaxValue, long.MaxValue, long.MinValue, long.MinValue);
        foreach (Point2 p in ring)
        {
            b = (Math.Min(b.MinX, p.X), Math.Min(b.MinY, p.Y), Math.Max(b.MaxX, p.X), Math.Max(b.MaxY, p.Y));
        }

        return b;
    }

    /// <summary>原版 scaled()：mm 换成整数单位（向零截断）。</summary>
    private static long Scaled(double mm) => (long)(mm / ScalingFactor);

    private static DocumentInstance Shift(DocumentInstance i, double dx, double dy, double dz)
    {
        Affine34 t = i.Transform;
        return i with { Transform = t with { A03 = t.A03 + dx, A13 = t.A13 + dy, A23 = t.A23 + dz } };
    }

    private static void MoveInstance(ImmutableArray<DocumentObject>.Builder appended, int o, int i, double dx, double dy)
    {
        DocumentObject obj = appended[o];
        appended[o] = obj with { Instances = obj.Instances.SetItem(i, Shift(obj.Instances[i], dx, dy, 0)) };
    }
}
