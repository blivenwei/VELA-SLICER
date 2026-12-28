using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading;
using SlicerNet.Core.Arrange;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Mesh;

namespace SlicerNet.Core.Session;

/// <summary>铺满打印板的选项：最小件距（mm，0 = 自动）、允许旋转、对齐 Y 轴（null = 按打印机）。取自应用的排列设置。</summary>
public sealed record FillBedOptions(double Spacing, bool Rotation, bool? AlignToYAxis);

/// <summary>一份新副本：实例变换（世界坐标，行主序 3×4）。</summary>
public sealed record FillBedCopy(Affine34 Transform);

/// <summary>排样挪动了的原有实例（只在排样路径出现，Bambu 的模板实例也参加排样）。</summary>
public sealed record FillBedMove(int ObjectIndex, int InstanceIndex, Affine34 Transform);

/// <summary>计划：<see cref="Path"/> 为 "grid" 或 "nest"；<see cref="Requested"/> 为按面积估的上限；<see cref="Copies"/> 为放下的新副本，<see cref="Moved"/>
/// 为排样挪动的原有实例。</summary>
/// <summary>计划的输入：目标盘的有效配置、整个场景（世界坐标）、实例是否在目标盘上、目标盘原点（mm）、塔位置向量的下标、模板对象与实例。</summary>
public sealed record FillBedTarget(SessionConfig Config, ImmutableArray<DocumentObject> Objects, Func<int, int, bool> OnPlate, (double X, double Y) Origin, int TowerPlate,
    int TemplateObject, int TemplateInstance);

public sealed record FillBedResult(string Path, int Requested, IReadOnlyList<FillBedCopy> Copies, IReadOnlyList<FillBedMove> Moved);

/// <summary>
/// 铺满打印板：选中对象的一个实例为模板，在一块盘的剩余空间里放尽量多的副本。只算位置，不改场景；副本由应用按复制、粘贴加入，再移到这里给的位置。
/// 照〔Bambu Studio FillBedJob.cpp、Plater.cpp <c>get_empty_cells</c>〕，排样参数、轮廓、障碍区与排样器沿用 <see cref="ModelArrangeEdit"/>。
/// 份数上限按面积估；自动件距（最小件距 0）时外扩至少 0.5 mm。可排下的格数 &gt; 50 走网格路径（格子居中、余量两侧均分，按列再按行填，与其他件、障碍区、模板实例包围盒严格相交的格子去掉，模板不动）；
/// 否则走排样路径（模板实例优先与副本一起交给排样器，不做最终对齐，第一份副本落到 0 号床以外即停，0 号床上的副本另按放后核验去掉相交或出床的）。
/// </summary>
public static class FillBedPlan
{
    /// <summary>Bambu FILL_BED_GRID_PATH_MIN_CAPACITY。</summary>
    public const long GridPathMinCapacity = 50;

    /// <summary>Bambu FillBedJob：自动件距时外扩下限 0.5 mm。</summary>
    public const double MinInflationFloor = 0.5;

    /// <summary>锁定盘的拒绝文字（同其他编辑命令）。</summary>
    public const string LockedMessage = "Objects on a locked plate cannot be selected or edited.";

    /// <summary>模板与目标盘。<paramref name="facts"/> 为 null 时为模型模式（盘按位置归属，配置为会话配置）；否则为工程模式（盘为 <c>state.Plates[plate]</c>，按成员表归属，配置为该盘的有效配置，
    /// 原点取工程事实）。失败回 <c>InvalidArgument</c>、<see cref="LockedMessage"/> 或 <c>ConfigurationInvalid</c>。</summary>
    public static FillBedTarget? Target(DocumentState state, ProjectFacts? facts, int templateObject, int templateInstance, int plate, out string code, out string? message)
    {
        ArgumentNullException.ThrowIfNull(state);
        code = "InvalidArgument";
        message = null;
        if (state.Objects.IsEmpty)
        {
            message = "Import a model before filling the bed";
            return null;
        }

        if (templateObject < 0 || templateObject >= state.Objects.Length || templateInstance < 0 || templateInstance >= state.Objects[templateObject].Instances.Length)
        {
            message = "Fill bed template outside the scene";
            return null;
        }

        ImmutableArray<DocumentObject> objects = state.Objects;
        if (facts is not null)
        {
            if (plate < 0 || plate >= state.Plates.Length)
            {
                message = "Unknown plate";
                return null;
            }

            DocumentPlate p = state.Plates[plate];
            if (p.Locked)
            {
                message = LockedMessage;
                return null;
            }

            if (ProjectLoad.PlateConfiguration(state, facts, p.EntityId, out code, out message) is not { } config)
            {
                return null;
            }

            ProjectPlatePlan? planned = facts.Plates.GetValueOrDefault(p.EntityId);
            var members = new HashSet<(ulong, ulong)>(p.Members ?? []);
            code = SessionOutcome.Success;
            return new FillBedTarget(config.Overlay(ProjectWorkflow.TowerAt(config, plate)), objects,
                (o, i) => members.Contains((objects[o].Id, objects[o].Instances[i].Id)), (planned?.OriginX ?? 0, planned?.OriginY ?? 0), 0, templateObject, templateInstance);
        }

        PlateLayout? layout = PlateLayout.TryCreate(state.Config, state.Plates.Length, out string? layoutError);
        if (layout is null)
        {
            code = "ConfigurationInvalid";
            message = layoutError;
            return null;
        }

        if (plate < 0 || plate >= layout.PlateCount)
        {
            message = "Unknown plate";
            return null;
        }

        if (ModelPlates.Locks(state, layout.PlateCount)[plate])
        {
            message = LockedMessage;
            return null;
        }

        (double ox, double oy, _) = layout.Origin(plate);
        code = SessionOutcome.Success;
        return new FillBedTarget(state.Config, objects, (o, i) => layout.PlateOf(objects[o], objects[o].Instances[i]) == plate, (ox, oy), plate, templateObject, templateInstance);
    }

    /// <summary>算计划（见类说明）。</summary>
    public static FillBedResult Plan(FillBedTarget target, FillBedOptions options, Action<int>? progress, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(target);
        return Plan(target.Config, target.Objects, target.OnPlate, target.Origin, target.TemplateObject, target.TemplateInstance, target.TowerPlate, options, progress, cancel);
    }

    /// <summary>算计划。<paramref name="objects"/> 为整个场景（世界坐标）；<paramref name="onPlate"/> 判断实例是否在目标盘上；<paramref name="origin"/> 为目标盘原点（mm）；
    /// <paramref name="towerPlate"/> 为塔位置向量的下标。模板实例不可打印时返回空计划。</summary>
    internal static FillBedResult Plan(SessionConfig cfg, ImmutableArray<DocumentObject> objects, Func<int, int, bool> onPlate, (double X, double Y) origin,
        int templateObject, int templateInstance, int towerPlate, FillBedOptions options, Action<int>? progress, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        ArgumentNullException.ThrowIfNull(onPlate);
        ArgumentNullException.ThrowIfNull(options);
        if (templateObject < 0 || templateObject >= objects.Length || templateInstance < 0 || templateInstance >= objects[templateObject].Instances.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(templateObject), "Fill bed template outside the scene");
        }

        var empty = new FillBedResult("none", 0, [], []);
        DocumentObject mo = objects[templateObject];

        // can_increase_instances：对象的实例都可打印。
        foreach (DocumentInstance inst in mo.Instances)
        {
            if (!inst.Printable)
            {
                return empty;
            }
        }

        progress?.Invoke(0);
        ArrangeParams p = ModelArrangeEdit.InitArrangeParams(cfg, objects, options.Spacing, options.Rotation, true, options.AlignToYAxis);
        long ox = Arrangement.Scaled(origin.X), oy = Arrangement.Scaled(origin.Y);
        ArrangePolygon Local(DocumentObject o, DocumentInstance i)
        {
            ArrangePolygon ap = ModelArrangeEdit.InstanceArrangePoly(cfg, o, i);
            ap.Translation = new Point2(ap.Translation.X - ox, ap.Translation.Y - oy);
            ap.Height = 1; // FillBedJob::prepare：ap.height = 1
            ap.BedIdx = 0;
            return ap;
        }

        // prepare：选中对象的实例为模板（优先，盘上的与模板实例本身），盘上其他实例为固定件。
        var selected = new List<ArrangePolygon>();
        var selectedInstances = new List<int>();
        var unselected = new List<ArrangePolygon>();
        var used = new SortedSet<int>();
        var plateObjects = new List<DocumentObject>();
        ArrangePolygon? template = null;
        for (int o = 0; o < objects.Length; o++)
        {
            bool any = false;
            for (int i = 0; i < objects[o].Instances.Length; i++)
            {
                bool mine = o == templateObject;
                bool here = onPlate(o, i);
                if (!here && !(mine && i == templateInstance))
                {
                    continue;
                }

                any = true;
                ArrangePolygon ap = Local(objects[o], objects[o].Instances[i]);
                used.UnionWith(ap.ExtrudeIds);
                if (mine)
                {
                    ap.Priority++;
                    ap.ItemId = selected.Count;
                    selected.Add(ap);
                    selectedInstances.Add(i);
                    if (i == templateInstance)
                    {
                        template = ap;
                    }
                }
                else
                {
                    ap.ItemId = unselected.Count;
                    unselected.Add(ap);
                }
            }

            if (any)
            {
                plateObjects.Add(objects[o]);
            }
        }

        if (template is null || ModelArrangeEdit.SignedArea(template.Contour) < 0.001)
        {
            return empty;
        }

        // 固定障碍区（擦料塔、排除区；排列的 arrange_obstacles）：在 0 号床上作固定件，非塔的另作排除区（外扩 1 mm）。
        double sceneHeight = 0;
        foreach (DocumentObject o in plateObjects)
        {
            foreach (DocumentInstance i in o.Instances)
            {
                if (PlateLayout.WorldBounds(o, i) is { } b)
                {
                    sceneHeight = Math.Max(sceneHeight, b.MaxZ - b.MinZ);
                }
            }
        }

        var regions = new List<(string Name, Point2[] Ring)>();
        AppendPlacement.Obstacles(cfg, p.IsSeqPrint, used, plateObjects, sceneHeight, towerPlate, null, regions);
        foreach ((string name, Point2[] ring) in regions)
        {
            bool tower = name == "WipeTower";
            var region = new ArrangePolygon
            {
                Contour = ring,
                Translation = new Point2(0, 0),
                IsVirtObject = true,
                IsWipeTower = tower,
                BedIdx = 0,
                Height = 1,
                Name = name,
                ExtrudeIds = [1],
            };
            if (!tower)
            {
                ArrangePolygon excluded = region.Clone();
                excluded.Inflation = (long)(1 / Arrangement.ScalingFactor);
                p.ExcludedRegions.Add(excluded);
            }

            region.ItemId = unselected.Count;
            unselected.Add(region);
        }

        // 份数上限（FillBedJob::prepare）。
        Point2[] bedShape = ModelArrangeEdit.BedShape(cfg);
        if (bedShape.Length < 3)
        {
            return empty;
        }

        const double Sc = 1.0 / (Arrangement.ScalingFactor * Arrangement.ScalingFactor);
        double polyArea = template.Contour.Length >= 3 ? AreaOf(template.Contour, p.MinObjDistance / 2) : 0;
        if (polyArea <= 0)
        {
            return empty;
        }

        double unselArea = 0;
        foreach (ArrangePolygon ap in unselected)
        {
            unselArea += Math.Abs(Arrangement.PolygonArea(ap.Contour));
        }

        double fixedArea = (unselArea / Sc) + (selected.Count * polyArea / Sc);
        double bedArea = Math.Abs(Arrangement.PolygonArea(bedShape)) / Sc;
        int needed = (int)Math.Max(0, Math.Min(10000, Math.Floor((bedArea - fixedArea) / (polyArea / Sc))));
        if (needed == 0)
        {
            return new FillBedResult("none", 0, [], []);
        }

        var copies = new List<ArrangePolygon>(needed);
        for (int k = 0; k < needed; k++)
        {
            ArrangePolygon ap = template.Clone();
            ap.Priority = 0;
            ap.BedIdx = Arrangement.MaxNumPlates; // 同 Bambu：排样提前停下时没轮到的件保持这个床号，不算放下
            ap.ItemId = -1;
            copies.Add(ap);
        }

        Arrangement.UpdateArrangeParams(p, (float)AppendPlacement.RealSkirtDistance(cfg));
        var all = new List<ArrangePolygon>(selected.Count + copies.Count);
        all.AddRange(selected);
        all.AddRange(copies);
        Arrangement.UpdateSelectedItemsInflation(all, bedShape, p);
        if (p.MinObjDistance == 0)
        {
            long floor = Arrangement.Scaled(MinInflationFloor);
            foreach (ArrangePolygon ap in all)
            {
                ap.Inflation = Math.Max(ap.Inflation, floor);
            }
        }

        Arrangement.UpdateUnselectedItemsInflation(unselected, p);
        Point2[] bed = Arrangement.GetShrinkBedPoints(bedShape, p);
        cancel.ThrowIfCancellationRequested();
        progress?.Invoke(10);

        // 网格路径的格数：步距 = 模板（按其转角）轮廓包围盒 + 2 × 外扩。
        (long MinX, long MinY, long MaxX, long MaxY) tbox = ModelArrangeEdit.Box(ModelArrangeEdit.Rotated(template.Contour, template.Rotation, default));
        double inflationMm = template.Inflation * Arrangement.ScalingFactor;
        double stepX = ((tbox.MaxX - tbox.MinX) * Arrangement.ScalingFactor) + (2 * inflationMm);
        double stepY = ((tbox.MaxY - tbox.MinY) * Arrangement.ScalingFactor) + (2 * inflationMm);
        (long MinX, long MinY, long MaxX, long MaxY) bedBox = ModelArrangeEdit.Box(bed);
        double bedW = (bedBox.MaxX - bedBox.MinX) * Arrangement.ScalingFactor, bedH = (bedBox.MaxY - bedBox.MinY) * Arrangement.ScalingFactor;
        long cellsX = stepX > 0 ? (long)Math.Floor(bedW / stepX) : 0;
        long cellsY = stepY > 0 ? (long)Math.Floor(bedH / stepY) : 0;
        var placedCopies = new List<FillBedCopy>();
        var moved = new List<FillBedMove>();
        Affine34 templateTransform = mo.Instances[templateInstance].Transform;
        if (cellsX * cellsY > GridPathMinCapacity)
        {
            List<(double X, double Y)> cells = EmptyCells(bed, bedBox, stepX, stepY, unselected, selected);
            double cx = (tbox.MinX + tbox.MaxX) * Arrangement.ScalingFactor / 2, cy = (tbox.MinY + tbox.MaxY) * Arrangement.ScalingFactor / 2;
            for (int k = 0; k < copies.Count && k < cells.Count; k++)
            {
                cancel.ThrowIfCancellationRequested();
                var t = new Point2(Arrangement.Scaled(cells[k].X - cx + origin.X), Arrangement.Scaled(cells[k].Y - cy + origin.Y));
                placedCopies.Add(new FillBedCopy(ModelArrangeEdit.ApplyArrangeResult(templateTransform, t, template.Rotation)));
            }

            progress?.Invoke(100);
            return new FillBedResult("grid", needed, placedCopies, moved);
        }

        // 排样路径。
        bool stop = false;
        p.DoFinalAlign = false; // FillBedJob::process：有固定件时最终对齐找的参考点可能不对
        p.StopCondition = () => stop || cancel.IsCancellationRequested;
        p.OnPacked = ap => stop = ap.BedIdx > 0 && ap.Priority == 0;
        int total = all.Count;
        p.ProgressInd = (finished, _) => progress?.Invoke(10 + (Math.Min(finished, total) * 80 / Math.Max(1, total)));
        Arrangement.Arrange(all, unselected, bed, p);
        cancel.ThrowIfCancellationRequested();

        // 放后核验（排列的 PlacementCheck）：按排放次序，相交或出床的件不要。
        var check = new ModelArrangeEdit.PlacementCheck(bed, p.AlignCenter);
        foreach (ArrangePolygon ap in unselected)
        {
            check.OccupyFixed(ap);
        }

        var order = new List<int>();
        for (int k = 0; k < all.Count; k++)
        {
            if (all[k].BedIdx == 0)
            {
                order.Add(k);
            }
        }

        int[] sorted = [.. order];
        StableSort.SortBy<int, (int, int)>(sorted, k => (-all[k].Priority, all[k].ItemId));
        foreach (int k in sorted)
        {
            ArrangePolygon ap = all[k];
            bool isTemplate = k < selected.Count;
            if (!check.Valid(ap, ap.Translation))
            {
                if (!isTemplate)
                {
                    continue;
                }

                // 模板件放不下时留在原处（不挪），照原处占位。
                ArrangePolygon stay = Local(mo, mo.Instances[selectedInstances[k]]);
                check.OccupyPlaced(stay);
                continue;
            }

            check.OccupyPlaced(ap);
            var world = new Point2(ap.Translation.X + ox, ap.Translation.Y + oy);
            if (isTemplate)
            {
                int inst = selectedInstances[k];
                Affine34 before = mo.Instances[inst].Transform;
                Affine34 after = ModelArrangeEdit.ApplyArrangeResult(before, world, ap.Rotation);
                if (after != before)
                {
                    moved.Add(new FillBedMove(templateObject, inst, after));
                }
            }
            else
            {
                placedCopies.Add(new FillBedCopy(ModelArrangeEdit.ApplyArrangeResult(templateTransform, world, ap.Rotation)));
            }
        }

        progress?.Invoke(100);
        if (placedCopies.Count == 0)
        {
            moved.Clear(); // FillBedJob::finalize：一份都没放下时不动模板
        }

        return new FillBedResult("nest", needed, placedCopies, moved);
    }

    /// <summary>Plater::get_empty_cells（安全区为收缩后的床的包围盒）：cols = ⌊宽 / 步距⌋、rows 同理，余量两侧均分，格心按列（X）外层、行（Y）内层；再去掉与固定件（含障碍区）、模板实例的包围盒严格相交的格子。盘局部坐标，
    /// mm。</summary>
    private static List<(double X, double Y)> EmptyCells(Point2[] bed, (long MinX, long MinY, long MaxX, long MaxY) bedBox, double stepX, double stepY,
        List<ArrangePolygon> unselected, List<ArrangePolygon> templates)
    {
        var cells = new List<(double X, double Y)>();
        double minX = bedBox.MinX * Arrangement.ScalingFactor, minY = bedBox.MinY * Arrangement.ScalingFactor;
        double width = (bedBox.MaxX - bedBox.MinX) * Arrangement.ScalingFactor, height = (bedBox.MaxY - bedBox.MinY) * Arrangement.ScalingFactor;
        if (stepX <= 0 || stepY <= 0 || width < stepX || height < stepY)
        {
            return cells;
        }

        int cols = (int)Math.Floor(width / stepX), rows = (int)Math.Floor(height / stepY);
        double hx = stepX / 2, hy = stepY / 2;
        double startX = minX + ((width - (cols * stepX)) / 2) + hx, startY = minY + ((height - (rows * stepY)) / 2) + hy;
        var occupied = new List<(double MinX, double MinY, double MaxX, double MaxY)>();
        foreach (ArrangePolygon ap in unselected)
        {
            occupied.Add(BoxMm(ModelArrangeEdit.Box(ModelArrangeEdit.Rotated(ap.Contour, ap.Rotation, ap.Translation))));
        }

        foreach (ArrangePolygon ap in templates)
        {
            occupied.Add(BoxMm(ModelArrangeEdit.Box(ModelArrangeEdit.Rotated(ap.Contour, ap.Rotation, ap.Translation))));
        }

        const double Eps = 1e-6; // Slic3r EPSILON
        for (int i = 0; i < cols; i++)
        {
            double x = startX + (i * stepX);
            for (int j = 0; j < rows; j++)
            {
                double y = startY + (j * stepY);
                bool blocked = false;
                foreach ((double bx0, double by0, double bx1, double by1) in occupied)
                {
                    double ix = Math.Min(x + hx, bx1) - Math.Max(x - hx, bx0);
                    double iy = Math.Min(y + hy, by1) - Math.Max(y - hy, by0);
                    if (ix > Eps && iy > Eps)
                    {
                        blocked = true;
                        break;
                    }
                }

                if (!blocked)
                {
                    cells.Add((x, y));
                }
            }
        }

        return cells;
    }

    private static (double MinX, double MinY, double MaxX, double MaxY) BoxMm((long MinX, long MinY, long MaxX, long MaxY) b) =>
        (b.MinX * Arrangement.ScalingFactor, b.MinY * Arrangement.ScalingFactor, b.MaxX * Arrangement.ScalingFactor, b.MaxY * Arrangement.ScalingFactor);

    /// <summary>offset_ex(poly, delta) 的面积（nm²；delta ≤ 0 时为原轮廓面积）。</summary>
    private static double AreaOf(Point2[] contour, long delta)
    {
        if (delta <= 0)
        {
            return Math.Abs(Arrangement.PolygonArea(contour));
        }

        List<Point2[]> rings = AppendPlacement.Inflate(contour, delta);
        return rings.Count == 0 ? Math.Abs(Arrangement.PolygonArea(contour)) : Math.Abs(Arrangement.PolygonArea(rings[0]));
    }
}
