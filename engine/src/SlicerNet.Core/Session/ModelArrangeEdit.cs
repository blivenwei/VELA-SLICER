using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using SlicerNet.Core.Arrange;
using SlicerNet.Core.Arrange.Nest;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.Region;
using SlicerNet.Core.Macro;
using SlicerNet.Core.Mdl;
using SlicerNet.Core.Mesh;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.Session;

/// <summary>arrange-model 的一个请求（已过应用 Worker 一层的形状检查）。<see cref="Plate"/> 没给时为 -1。</summary>
public sealed record ArrangeModelRequest(
    string Scope,
    double Spacing,
    bool Rotation,
    bool MultiMaterials,
    bool? AlignToYAxis,
    int Plate,
    bool CreatePlates,
    string OwnedPath);

/// <summary>
/// arrange-model：模型模式场景的"排布"。只建候选，不发布；由调用方写 owned 3MF 后 CAS 换入。照译〔RC2 model_arrange.inc、model_append.inc〕，规则出自〔Lix ArrangeJob.cpp
/// 、PartPlate.cpp、ModelArrange.cpp、Model.cpp〕。排样本身为 <see cref="Arrangement"/>（Lix Arrange.cpp + libnest2d）。
/// </summary>
public static class ModelArrangeEdit
{
    public const string Command = "arrange-model";

    /// <summary>Worker 一层的形状不合。</summary>
    public const string ShapeMessage = "arrange-model takes scope, spacing, rotation, multiMaterials, alignToYAxis, plate, createPlates and ownedPath.";

    /// <summary>ownedPath 不合。</summary>
    public const string OwnedMessage = "arrange-model ownedPath must be a new owned .3mf path.";

    /// <summary>原版 ArrangeProtocol.MaximumSpacing。</summary>
    public const double MaximumSpacing = 1000;

    private static readonly string[] Fields = ["scope", "spacing", "rotation", "multiMaterials", "alignToYAxis", "plate", "createPlates", "ownedPath"];

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    /// <summary>
    /// 应用 Worker 的形状检查：只收八个键；scope 为 "all" / "plate"；spacing 为 0..1000 的有限数；rotation、multiMaterials 为布尔（必填）；alignToYAxis 缺省、布尔或 null（
    /// null 同缺省）；plate 为 0..35 的整数；createPlates 为布尔；ownedPath 为合格路径串（形状另由 <see cref="Run"/> 照原版查）。
    /// </summary>
    public static SessionOutcome Parse(JsonElement p, out ArrangeModelRequest? request)
    {
        request = null;
        if (p.ValueKind != JsonValueKind.Object)
        {
            return Invalid(ShapeMessage);
        }

        foreach (JsonProperty x in p.EnumerateObject())
        {
            if (Array.IndexOf(Fields, x.Name) < 0)
            {
                return Invalid(ShapeMessage);
            }
        }

        if (!p.TryGetProperty("scope", out JsonElement scope) || scope.ValueKind != JsonValueKind.String || !(scope.ValueEquals("all") || scope.ValueEquals("plate"))
            || !p.TryGetProperty("spacing", out JsonElement spacing) || spacing.ValueKind != JsonValueKind.Number || !spacing.TryGetDouble(out double spacingValue)
            || !(double.IsFinite(spacingValue) && spacingValue >= 0 && spacingValue <= MaximumSpacing)
            || !p.TryGetProperty("rotation", out JsonElement rotation) || rotation.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !p.TryGetProperty("multiMaterials", out JsonElement multi) || multi.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            return Invalid(ShapeMessage);
        }

        bool? align = null;
        if (p.TryGetProperty("alignToYAxis", out JsonElement alignElement))
        {
            if (alignElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null))
            {
                return Invalid(ShapeMessage);
            }

            align = alignElement.ValueKind == JsonValueKind.Null ? null : alignElement.GetBoolean();
        }

        int plate = -1;
        if (p.TryGetProperty("plate", out JsonElement plateElement))
        {
            if (plateElement.ValueKind != JsonValueKind.Number || !plateElement.TryGetInt32(out plate) || plate < 0 || plate >= ModelPlates.MaxPlates)
            {
                return Invalid(ShapeMessage);
            }
        }

        bool create = false;
        if (p.TryGetProperty("createPlates", out JsonElement createElement))
        {
            if (createElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                return Invalid(ShapeMessage);
            }

            create = createElement.GetBoolean();
        }

        if (!p.TryGetProperty("ownedPath", out JsonElement owned) || owned.ValueKind != JsonValueKind.String || !TryText(owned, out string? ownedText) || !ValidPath(ownedText))
        {
            return Invalid(OwnedMessage);
        }

        request = new ArrangeModelRequest(scope.GetString()!, spacingValue, rotation.GetBoolean(), multi.GetBoolean(), align, plate, create, ownedText!);
        return new SessionOutcome(SessionOutcome.Success, null);
    }

    /// <summary>
    /// 原版 orca_arrange_model_json_with_progress 的内核部分：ownedPath 形状、空场景、盘布局，然后排布。成功时 <see cref="SessionOutcome.State"/> 为候选状态（盘不够时已补空盘
    /// 记录），<see cref="SessionOutcome.ReportJson"/> 为报告，<paramref name="ownedPath"/> 为绝对路径。<paramref name="progress"/> 收 0..89 的百分比与阶段
    /// 文字。
    /// </summary>
    public static SessionOutcome Run(DocumentState current, ArrangeModelRequest request, Action<int, string> progress, out string? ownedPath)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(progress);
        ownedPath = null;
        progress(0, "Preparing arrangement");
        if (InstanceTransformEdit.CheckOwnedPath(request.OwnedPath, out string? full) is { } shape)
        {
            return Invalid(shape);
        }

        if (current.Objects.IsEmpty)
        {
            return SessionOutcome.Fail("ImportFailed", "Import a model before arranging");
        }

        progress(5, "Arranging objects");
        PlateLayout? layout = PlateLayout.TryCreate(current.Config, current.Plates.Length, out string? layoutError);
        if (layout is null)
        {
            return SessionOutcome.Fail("ConfigurationInvalid", layoutError!);
        }

        bool[] locked = ModelPlates.Locks(current, layout.PlateCount);
        ImmutableArray<DocumentObject> objects;
        string report;
        int finalPlates;
        try
        {
            (objects, report, finalPlates) = ArrangeScene(current, request, layout, locked, progress);
        }
        catch (ArrangeRefusedException e)
        {
            return Invalid(e.Message);
        }
        catch (Exception e) when (e is ArgumentException or DivideByZeroException or ArithmeticException)
        {
            // libnest2d 的几何异常。
            return SessionOutcome.Fail("ImportFailed", "Arrange failed. Found some exceptions when processing object geometries.");
        }

        // 不够的盘补空记录（原版 model_plate_set + model_adopt_plates）；不增盘时盘记录不动。
        ImmutableArray<DocumentPlate> plates = current.Plates;
        ulong nextId = current.NextId;
        if (finalPlates > layout.PlateCount)
        {
            plates = ModelPlates.PlateSet(current, finalPlates, ref nextId).ToImmutable();
        }

        ownedPath = full;
        DocumentState next = current with { Objects = objects, Plates = plates, NextId = nextId };
        return SessionOutcome.Ok(next) with { ReportJson = report };
    }

    /// <summary>场景满足不了的请求（锁定或不存在的盘）：什么都不改即拒绝。</summary>
    internal sealed class ArrangeRefusedException(string message) : Exception(message);

    private sealed class Record
    {
        public int Object;
        public int Instance;
        public string Status = "kept";
        public int Plate;
        public int OldPlate = -1;
        public bool Applied;
        public double BeforeX;
        public double BeforeY;
        public Affine34 Transform;
    }

    /// <summary>返回排好的对象、报告与排后的盘数。<paramref name="membership"/> 为原生的显式成员表参数（工程工作流传全 0，盘外成员也算在盘上）；为 null 时按位置判定（模型模式）。</summary>
    internal static (ImmutableArray<DocumentObject> Objects, string Report, int Plates) ArrangeScene(
        DocumentState state, ArrangeModelRequest request, PlateLayout layout, bool[] locked, Action<int, string> progress,
        int?[][]? membership = null)
    {
        SessionConfig cfg = state.Config;
        ImmutableArray<DocumentObject> objects = state.Objects;
        bool scopePlate = request.Scope == "plate";
        bool create = request.CreatePlates || layout.PlateCount > 1;
        int?[][] plateOf = membership ?? ModelPlates.Membership(objects, layout);
        int count = layout.PlateCount;
        int target = 0;
        if (scopePlate)
        {
            target = Math.Max(0, request.Plate);
            if (target >= count)
            {
                throw new ArrangeRefusedException("Plate index outside the scene's plates");
            }

            if (locked[target])
            {
                throw new ArrangeRefusedException("This plate is locked.\nCannot auto-arrange on this plate.");
            }
        }

        var records = new List<Record>();
        for (int o = 0; o < objects.Length; o++)
        {
            for (int i = 0; i < objects[o].Instances.Length; i++)
            {
                Affine34 t = objects[o].Instances[i].Transform;
                records.Add(new Record { Object = o, Instance = i, OldPlate = plateOf[o][i] ?? -1, BeforeX = t.A03, BeforeY = t.A13, Transform = t });
            }
        }

        ArrangeParams p = InitArrangeParams(cfg, objects, request.Spacing, request.Rotation, request.MultiMaterials, request.AlignToYAxis);
        bool seq = p.IsSeqPrint;

        // prepare_all / prepare_partplate。
        bool bedDefined = cfg.TryGetPoints("printable_area", out (double X, double Y)[] area) && area.Length > 0;
        double bx0 = double.PositiveInfinity, by0 = double.PositiveInfinity, bx1 = double.NegativeInfinity, by1 = double.NegativeInfinity;
        if (bedDefined)
        {
            foreach ((double x, double y) in area)
            {
                bx0 = Math.Min(bx0, x);
                by0 = Math.Min(by0, y);
                bx1 = Math.Max(bx1, x);
                by1 = Math.Max(by1, y);
            }
        }

        // 盘局部坐标：排样把每块盘都看成在原点（PartPlateList::preprocess_arrange_polygon）。
        (double X, double Y, double Z) scopeOrigin = scopePlate ? layout.Origin(target) : (0, 0, 0);
        double ax0 = bx0 + scopeOrigin.X, ay0 = by0 + scopeOrigin.Y, ax1 = bx1 + scopeOrigin.X, ay1 = by1 + scopeOrigin.Y;

        var selected = new List<ArrangePolygon>();
        var unselected = new List<ArrangePolygon>();
        var unprintable = new List<ArrangePolygon>();
        var selectedRecords = new List<int>();
        var unprintableRecords = new List<int>();
        var usedFilaments = new SortedSet<int>();
        for (int r = 0; r < records.Count; r++)
        {
            Record record = records[r];
            DocumentObject obj = objects[record.Object];
            DocumentInstance inst = obj.Instances[record.Instance];
            ArrangePolygon ap = InstanceArrangePoly(cfg, obj, inst);
            usedFilaments.UnionWith(ap.ExtrudeIds);
            if (!scopePlate && create && record.OldPlate >= 0 && locked[record.OldPlate])
            {
                continue; // 锁定的盘保留其物体
            }

            (double X, double Y, double Z) shift = scopePlate ? scopeOrigin : record.OldPlate >= 0 ? layout.Origin(record.OldPlate) : (0, 0, 0);
            ap.Translation = new Point2(ap.Translation.X - Arrangement.Scaled(shift.X), ap.Translation.Y - Arrangement.Scaled(shift.Y));
            if (scopePlate)
            {
                // PartPlate::contain_instance || intersect_instance：实例凸包包围盒与盘盒相交。
                (double MinX, double MinY, double MinZ, double MaxX, double MaxY, double MaxZ) box = PlateLayout.WorldBounds(obj, inst) ?? (0, 0, 0, 0, 0, 0);
                bool inPlate = bedDefined && box.MinX <= ax1 && box.MaxX >= ax0 && box.MinY <= ay1 && box.MaxY >= ay0;
                if (!inPlate)
                {
                    continue; // preprocess_arrange_polygon_other_locked：留在原处
                }
            }

            if (inst.Printable)
            {
                selected.Add(ap);
                selectedRecords.Add(r);
            }
            else
            {
                record.Status = "unprintable";
                unprintable.Add(ap);
                unprintableRecords.Add(r);
            }
        }

        // 要塔：平滑延时摄影，或某件用多于一个耗材，或（允许同盘多材料时）同一热床温度下有多于一个耗材。混色（虚拟）耗材不展开成物理耗材（已知差异）。
        bool smooth = SessionLookup.Text(cfg, "timelapse_type") is string tl && NativeOptionCodec.TrimC(tl) is "1" or "smooth";
        bool needTower = smooth;
        foreach (ArrangePolygon ap in selected)
        {
            if (new SortedSet<int>(ap.ExtrudeIds).Count > 1)
            {
                needTower = true;
                break;
            }
        }

        if (p.AllowMultiMaterialsOnSamePlate)
        {
            var byBedTemp = new SortedDictionary<int, SortedSet<int>>();
            foreach (ArrangePolygon ap in selected)
            {
                if (!byBedTemp.TryGetValue(ap.BedTemp, out SortedSet<int>? ids))
                {
                    byBedTemp[ap.BedTemp] = ids = [];
                }

                ids.UnionWith(ap.ExtrudeIds);
            }

            foreach (SortedSet<int> ids in byBedTemp.Values)
            {
                if (ids.Count > 1)
                {
                    needTower = true;
                }
            }
        }

        // 固定障碍区（arrange_obstacles）：塔高取场景全部实例的最高者，层高取全部对象的最薄者。
        double sceneHeight = 0;
        foreach (DocumentObject o in objects)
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
        AppendPlacement.Obstacles(cfg, p.IsSeqPrint, usedFilaments, objects, sceneHeight, scopePlate ? target : 0, needTower, regions);
        var obstacles = new List<(string Name, double MinX, double MinY, double MaxX, double MaxY)>();
        int beds = Math.Clamp(selected.Count, 1, ModelPlates.MaxPlates);
        foreach ((string name, Point2[] ring) in regions)
        {
            (long MinX, long MinY, long MaxX, long MaxY) b = Box(ring);
            obstacles.Add((name, b.MinX * Arrangement.ScalingFactor, b.MinY * Arrangement.ScalingFactor, b.MaxX * Arrangement.ScalingFactor, b.MaxY * Arrangement.ScalingFactor));
            bool tower = name == "WipeTower";
            var region = new ArrangePolygon
            {
                Contour = ring,
                Translation = new Point2(0, 0),
                Rotation = 0,
                IsVirtObject = true,
                IsWipeTower = tower,
                BedIdx = 0,
                Height = 1,
                Name = name,
                ExtrudeIds = [1],
            };

            // 排除区另作 params.excluded_regions（0 号盘，外扩 1 mm）。
            if (!tower)
            {
                ArrangePolygon excluded = region.Clone();
                excluded.Inflation = (long)(1 / Arrangement.ScalingFactor);
                p.ExcludedRegions.Add(excluded);
            }

            for (int b2 = 0; b2 < beds; b2++)
            {
                ArrangePolygon copy = region.Clone();
                copy.BedIdx = b2;
                unselected.Add(copy);
            }
        }

        for (int k = 0; k < selected.Count;)
        {
            double a = SignedArea(selected[k].Contour);
            if (a < 0.001 || selected[k].Height > p.PrintableHeight)
            {
                records[selectedRecords[k]].Status = a < 0.001 ? "zeroSize" : "tooTall";
                unprintable.Add(selected[k]);
                unprintableRecords.Add(selectedRecords[k]);
                selected.RemoveAt(k);
                selectedRecords.RemoveAt(k);
            }
            else
            {
                k++;
            }
        }

        Point2[] bedShape = BedShape(cfg);
        Arrangement.UpdateArrangeParams(p, (float)AppendPlacement.RealSkirtDistance(cfg));
        Arrangement.UpdateSelectedItemsInflation(selected, bedShape, p);
        Arrangement.UpdateUnselectedItemsInflation(unselected, p);
        Arrangement.UpdateSelectedItemsAxisAlign(selected, p);
        Point2[] bed = Arrangement.GetShrinkBedPoints(bedShape, p);

        // 回调给的是已完成件数，不是百分比（照 Lix）。
        int progressRange = selected.Count + unprintable.Count + 1;
        p.ProgressInd = (finished, text) => progress(5 + (Math.Min(finished, progressRange) * 75 / progressRange), text);
        if (selected.Count > 0)
        {
            Arrangement.Arrange(selected, unselected, bed, p);
        }

        progress(80, "Checking arranged placements");

        // 逐件核验（按排放次序 itemid）：不得压到固定区与先放的件，原始轮廓须在收缩后的床内；有盘时每块盘都核验。
        var order = new int[selected.Count];
        for (int k = 0; k < order.Length; k++)
        {
            order[k] = k;
        }

        StableSort.SortBy<int, int>(order, k => selected[k].ItemId);
        var checks = new SortedDictionary<int, PlacementCheck>();
        PlacementCheck CheckFor(int bedIndex)
        {
            if (!checks.TryGetValue(bedIndex, out PlacementCheck? check))
            {
                check = new PlacementCheck(bed, p.AlignCenter);
                foreach (ArrangePolygon ap in unselected)
                {
                    if (ap.BedIdx == bedIndex)
                    {
                        check.OccupyFixed(ap);
                    }
                }

                checks[bedIndex] = check;
            }

            return check;
        }

        int checkedCount = 0;
        foreach (int k in order)
        {
            ArrangePolygon ap = selected[k];
            Record record = records[selectedRecords[k]];
            if (ap.BedIdx == 0 || (create && ap.BedIdx > 0))
            {
                PlacementCheck check = CheckFor(ap.BedIdx);
                if (check.Valid(ap, ap.Translation) || (selected.Count <= 500 && check.FindFree(ap)))
                {
                    check.OccupyPlaced(ap);
                    record.Status = "placed";
                }
                else
                {
                    ap.BedIdx = Arrangement.Unarranged;
                    record.Status = "unfit";
                }
            }
            else
            {
                record.Status = ap.BedIdx > 0 ? "overflow" : "unfit";
            }

            progress(80 + (++checkedCount * 9 / Math.Max(1, order.Length)), "Checking arranged placements");
        }

        // 盘 n 在第 n % 列 列、第 n / 列 行。有盘时一个床就是一块盘：先是未锁定的盘（依次），再是末尾之后的新盘。
        var unlocked = new List<int>();
        for (int k = 0; k < count; k++)
        {
            if (!locked[k])
            {
                unlocked.Add(k);
            }
        }

        int PlateForBed(int bedIndex)
        {
            if (!create)
            {
                return bedIndex;
            }

            if (scopePlate)
            {
                return bedIndex == 0 ? target : count + bedIndex - 1;
            }

            return bedIndex < unlocked.Count ? unlocked[bedIndex] : count + (bedIndex - unlocked.Count);
        }

        const int MaxPlates = ModelPlates.MaxPlates;

        // 第 36 块盘之后的床没有盘：那件留在原处。
        var noPlateFor = new bool[selected.Count];
        int last = create ? count - 1 : 0;
        for (int k = 0; k < selected.Count; k++)
        {
            if (selected[k].BedIdx < 0)
            {
                continue;
            }

            if (create && PlateForBed(selected[k].BedIdx) >= MaxPlates)
            {
                noPlateFor[k] = true;
                continue;
            }

            last = Math.Max(last, PlateForBed(selected[k].BedIdx));
        }

        bool extra = unprintable.Count > 0;
        foreach (ArrangePolygon ap in selected)
        {
            extra |= ap.BedIdx < 0;
        }

        bool extraFits = !create || last + 1 < MaxPlates;
        int plates = last + 1 + (extra && extraFits ? 1 : 0);
        int columns = PlateColumns(plates);
        int finalPlates = create ? plates : count;
        PlateLayout afterLayout = create ? PlateLayout.TryCreate(cfg, plates)! : layout;
        double strideX = bedDefined ? (bx1 - bx0) * 1.2 : 0, strideY = bedDefined ? (by1 - by0) * 1.2 : 0;
        double plateDepth = layout.BedMax.Y - layout.BedMin.Y;

        ImmutableArray<DocumentObject>.Builder result = objects.ToBuilder();
        void Place(ArrangePolygon ap, Record record, bool allowed)
        {
            if (!allowed)
            {
                record.Status = "unfit"; // 没有盘了：留在原处
                return;
            }

            bool newPlate = false;
            if (ap.BedIdx < 0)
            {
                // 比盘还大的件：新盘，件放在其左上角。平移直接取包围盒尺寸的一半，不减轮廓相对实例原点的偏心：照原版〔Lix PartPlate.cpp postprocess_arrange_polygon〕，偏心的件可能落出该盘，由 scene-validation
                // 报警。
                newPlate = true;
                if (!create)
                {
                    ap.BedIdx = last + 1;
                }

                (long MinX, long MinY, long MaxX, long MaxY) e = Box(Rotated(ap.Contour, ap.Rotation, ap.Translation));
                double sx = e.MaxX - e.MinX, sy = e.MaxY - e.MinY;
                ap.Translation = new Point2((long)(0.5 * sx), (long)(Arrangement.Scaled(plateDepth) - (0.5 * sy)));
            }

            int plate = create ? (newPlate ? last + 1 : PlateForBed(ap.BedIdx)) : ap.BedIdx;
            record.Plate = plate;
            if (create)
            {
                ap.BedIdx = plate; // 原版的 setter 只应用已排的件（ArrangePolygon::is_arranged）
                (double ox, double oy, _) = afterLayout.Origin(plate);
                ap.Translation = new Point2(ap.Translation.X + Arrangement.Scaled(ox), ap.Translation.Y + Arrangement.Scaled(oy));
            }
            else
            {
                ap.Translation = new Point2(ap.Translation.X + Arrangement.Scaled(strideX * (ap.BedIdx % columns)), ap.Translation.Y - Arrangement.Scaled(strideY * (ap.BedIdx / columns)));
            }

            // ap.apply() → ModelInstance::apply_arrange_result：set_rotation(Z, rotation)，偏移 X / Y = unscale(translation)。
            record.Transform = ApplyArrangeResult(record.Transform, ap.Translation, ap.Rotation);
            record.Applied = true;
        }

        for (int k = 0; k < selected.Count; k++)
        {
            Place(selected[k], records[selectedRecords[k]], !noPlateFor[k] && (selected[k].BedIdx >= 0 || extraFits));
        }

        // 不能排的件放到最后一块之后的盘，从原处移过去。
        for (int k = 0; k < unprintable.Count; k++)
        {
            unprintable[k].BedIdx = create ? -1 : last + 1;
            Place(unprintable[k], records[unprintableRecords[k]], extraFits);
        }

        // 盘网格变了时，留下的盘带着其物体跟到新格。
        if (create && plates != count)
        {
            foreach (Record record in records)
            {
                if (record.Applied)
                {
                    continue;
                }

                double dx, dy;
                if (record.OldPlate >= 0)
                {
                    (double nx, double ny, _) = afterLayout.Origin(record.OldPlate);
                    (double ox, double oy, _) = layout.Origin(record.OldPlate);
                    dx = nx - ox;
                    dy = ny - oy;
                }
                else if (layout.InParking(objects[record.Object], objects[record.Object].Instances[record.Instance]))
                {
                    // 停放格里的物体跟到新的停放格，不落进新盘（D-MPL-005）。
                    dx = afterLayout.Parking.X - layout.Parking.X;
                    dy = afterLayout.Parking.Y - layout.Parking.Y;
                }
                else
                {
                    continue;
                }

                if (dx == 0 && dy == 0)
                {
                    continue;
                }

                Affine34 t = record.Transform;
                record.Transform = t with { A03 = t.A03 + dx, A13 = t.A13 + dy };
            }
        }

        if (create)
        {
            foreach (Record record in records)
            {
                if (!record.Applied)
                {
                    record.Plate = Math.Max(0, record.OldPlate);
                }
            }
        }

        // 写回变换（没变的实例与对象保持同一引用）。
        foreach (Record record in records)
        {
            DocumentObject obj = result[record.Object];
            DocumentInstance inst = obj.Instances[record.Instance];
            if (inst.Transform != record.Transform)
            {
                result[record.Object] = obj with { Instances = obj.Instances.SetItem(record.Instance, inst with { Transform = record.Transform }) };
            }
        }

        ImmutableArray<DocumentObject> arranged = result.ToImmutable();
        int placed = 0;
        foreach (Record record in records)
        {
            if (record.Status == "placed")
            {
                placed++;
            }
        }

        int arrangedCount = selected.Count + unprintable.Count;

        // 报告：nlohmann 对象按键名字节序输出。
        string report = ModelPlates.Report(w =>
        {
            w.WriteStartObject();
            w.WriteBoolean("alignToYAxis", p.AlignToYAxis);
            w.WriteNumber("createdPlates", create ? plates - count : 0);
            w.WriteStartArray("items");
            foreach (Record record in records)
            {
                w.WriteStartObject();
                w.WriteNumber("afterX", record.Transform.A03);
                w.WriteNumber("afterY", record.Transform.A13);
                w.WriteNumber("beforeX", record.BeforeX);
                w.WriteNumber("beforeY", record.BeforeY);
                w.WriteNumber("instance", record.Instance);
                w.WriteString("name", arranged[record.Object].Name);
                w.WriteNumber("object", record.Object);
                w.WriteNumber("plate", record.Plate);
                w.WriteNumber("rotation", EulerZ(record.Transform) * 180.0 / Math.PI);
                w.WriteString("status", record.Status);
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteBoolean("multiMaterials", p.AllowMultiMaterialsOnSamePlate);
            w.WriteNumber("notPlaced", arrangedCount - placed);
            w.WriteStartArray("obstacles");
            foreach ((string name, double minX, double minY, double maxX, double maxY) in obstacles)
            {
                w.WriteStartObject();
                w.WriteNumber("maxX", maxX);
                w.WriteNumber("maxY", maxY);
                w.WriteNumber("minX", minX);
                w.WriteNumber("minY", minY);
                w.WriteString("name", name);
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteNumber("placed", placed);
            w.WriteNumber("plates", plates);
            w.WriteBoolean("rotation", p.AllowRotations);
            w.WriteString("scope", request.Scope);
            w.WriteNumber("selected", arrangedCount);
            w.WriteBoolean("sequential", p.IsSeqPrint);
            w.WriteNumber("spacing", request.Spacing);
            w.WriteNumber("targetPlate", scopePlate ? target : -1);
            w.WriteEndObject();
        });

        return (arranged, report, finalPlates);
    }

    /// <summary>
    /// init_arrange_params〔Lix ArrangeJob.cpp〕：排布参数（避让半径、杆 / 盖高度、可打印高度、喷嘴高度、best_object_pos、旋转、同盘多材料、逐件打印与其床收缩、最小件距、对齐 Y 轴）。排布与铺满打印板（
    /// <see cref="FillBedPlan"/>）共用。
    /// </summary>
    internal static ArrangeParams InitArrangeParams(SessionConfig cfg, ImmutableArray<DocumentObject> objects, double spacing, bool rotation, bool multiMaterials, bool? alignToYAxis)
    {
        var p = new ArrangeParams();
        float skirtOffset = ObjectSkirtOffset(cfg, objects);
        bool seq = SessionLookup.Text(cfg, "print_sequence") is string ps && NativeOptionCodec.TrimC(ps) == "by object";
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
            p.ClearanceRadius = (float)radius + (skirtOffset * 2);
        }

        p.ObjectSkirtOffset = skirtOffset;
        if (cfg.TryGetDouble("printable_height", out double printableHeight))
        {
            p.PrintableHeight = (float)printableHeight;
        }

        p.AllowRotations = rotation;
        if (cfg.TryGetDouble("nozzle_height", out double nozzleHeight))
        {
            p.NozzleHeight = (float)nozzleHeight;
        }

        if (SessionLookup.Text(cfg, "best_object_pos") is not null)
        {
            p.AlignCenter = AppendPlacement.AlignCenter(cfg);
        }

        p.AllowMultiMaterialsOnSamePlate = multiMaterials;
        p.AvoidExtrusionCaliRegion = false; // 只在带激光雷达的 Bambu 机型上提供
        p.IsSeqPrint = seq;
        p.MinObjDistance = Arrangement.Scaled(spacing);

        // i3 结构缺省对齐 Y 轴；开旋转时关。
        bool i3 = SessionLookup.Text(cfg, "printer_structure") is string structure && NativeOptionCodec.TrimC(structure) == "i3";
        p.AlignToYAxis = !rotation && (alignToYAxis ?? i3);
        if (p.IsSeqPrint)
        {
            p.BedShrinkX = Arrangement.BedShrinkSeqPrint;
            p.BedShrinkY = Arrangement.BedShrinkSeqPrint;
        }

        return p;
    }

    // ---------------------------------------------------------------- 排布件

    /// <summary>
    /// get_instance_arrange_poly〔Lix ModelArrange.cpp〕：轮廓 = 模型部件顶点在"去掉绕 Z 的转角、XY 偏移为零"的实例变换下的 XY 凸包；平移 = 实例 XY 偏移；转角 = 实例绕 Z 的欧拉角；盘号
    /// 0；耗材、温度、耗材温度类型、brim（1 / 6 / 24 mm）、树状支撑、高度、名字。
    /// </summary>
    internal static ArrangePolygon InstanceArrangePoly(SessionConfig cfg, DocumentObject obj, DocumentInstance inst)
    {
        Affine34 m = inst.Transform;
        double theta = EulerZ(m);
        double c = Math.Cos(-theta), s = Math.Sin(-theta);

        // Rz(−θ)·L 的前两行（第三行与 z 偏移不影响 XY 凸包）。
        double r00 = (c * m.A00) - (s * m.A10), r01 = (c * m.A01) - (s * m.A11), r02 = (c * m.A02) - (s * m.A12);
        double r10 = (s * m.A00) + (c * m.A10), r11 = (s * m.A01) + (c * m.A11), r12 = (s * m.A02) + (c * m.A12);
        var pts = new List<Point2>();
        foreach (DocumentVolume v in obj.Volumes)
        {
            if (v.Type == DocumentVolumeType.ModelPart)
            {
                pts.AddRange(VolumeHull(v, new HullProjection(r00, r01, r02, r10, r11, r12)));
            }
        }

        var ap = new ArrangePolygon
        {
            Contour = pts.Count > 0 ? SlicePreparation.ConvexHull(HullCandidates(pts)) : [],
            Translation = new Point2(Arrangement.Scaled(m.A03), Arrangement.Scaled(m.A13)),
            Rotation = theta,
            BedIdx = 0, // 原版总置 0：不排的件保持原变换
            Name = obj.Name,
        };

        // 耗材：各模型部件的 get_extruders（涂色状态在前、未涂部分的耗材在后），开支撑时加支撑 / 接触面耗材（> 0），相邻去重，空为 {1}。
        var ids = new List<int>();
        int filamentCount = cfg.FilamentCount;
        foreach (DocumentVolume v in obj.Volumes)
        {
            if (v.Type == DocumentVolumeType.ModelPart)
            {
                AddVolumeExtruders(obj, v, filamentCount, ids);
            }
        }

        bool support = SessionLookup.Bool(cfg, "enable_support", obj.ExactConfig);
        if (support)
        {
            foreach (string key in (ReadOnlySpan<string>)["support_filament", "support_interface_filament"])
            {
                int id = (int)SessionLookup.Number(cfg, key, 0, obj.ExactConfig);
                if (id > 0)
                {
                    ids.Add(id);
                }
            }
        }

        var unique = new List<int>(ids.Count);
        foreach (int id in ids)
        {
            if (unique.Count == 0 || unique[^1] != id)
            {
                unique.Add(id);
            }
        }

        if (unique.Count == 0)
        {
            unique.Add(1);
        }

        ap.ExtrudeIds = [.. unique];
        int front = unique[0] - 1;

        if (SessionLookup.Text(cfg, "curr_bed_type") is string bedType)
        {
            ap.BedTemp = 0;
            ap.FirstBedTemp = 0;
            if (BedTypeTable.TryGetKeys(NativeOptionCodec.TrimC(bedType), out string tempKey, out string firstKey))
            {
                if (IntAt(cfg, tempKey, front) is int bt)
                {
                    ap.BedTemp = bt;
                }

                if (IntAt(cfg, firstKey, front) is int ft)
                {
                    ap.FirstBedTemp = ft;
                }
            }
        }

        if (IntAt(cfg, "nozzle_temperature", front) is int pt)
        {
            ap.PrintTemp = pt;
        }

        if (IntAt(cfg, "nozzle_temperature_initial_layer", front) is int fpt)
        {
            ap.FirstPrintTemp = fpt;
        }

        if (IntAt(cfg, "temperature_vitrification", front) is int vt)
        {
            ap.VitrifyTemp = vt;
        }

        if (Items(cfg, "filament_type") is { Length: > 0 } types)
        {
            var tempTypes = new SortedSet<int>();
            foreach (int id in ap.ExtrudeIds)
            {
                int idx = id - 1;
                string type = NativeOptionCodec.TrimC(idx >= 0 && idx < types.Length ? types[idx] : types[0]);
                tempTypes.Add(FilamentTempType(type));
            }

            ap.FilamentTempType = Arrangement.GetCompatibleFilamentType(tempTypes);
        }

        // brim：普通支撑 6 mm，其他支撑 24 mm（2 × MAX_BRANCH_RADIUS_FIRST_LAYER），无支撑 1 mm。
        ap.BrimWidth = 1.0;
        if (support)
        {
            string type = SessionLookup.Text(cfg, "support_type", obj.ExactConfig) is string t ? NativeOptionCodec.TrimC(t) : "normal(auto)";
            if (type is "normal(auto)" or "normal(manual)")
            {
                ap.BrimWidth = 6.0;
            }
            else
            {
                ap.BrimWidth = 24.0;
                ap.HasTreeSupport = true;
            }
        }

        ap.Height = PlateLayout.WorldBounds(obj, inst) is { } b ? b.MaxZ - b.MinZ : 0;
        return ap;
    }

    /// <summary>
    /// 凸包候选点（Akl–Toussaint 预筛）：取 x、y、x+y、x−y 的最小、最大点围成的凸多边形，丢掉严格在其内部的点。严格内点必在凸包内部，既不是凸包顶点也不在凸包边上，
    /// 单调链凸包（<see cref="SlicePreparation.ConvexHull"/>）的结果只取决于凸包上的点，所以结果与不筛逐点相同；只是排序的点从几十万降到几千。原版不逐顶点求：
    /// 用部件缓存的三维凸包顶点〔Snapmaker Orca 2.4.1 Model.cpp:1762-1780 ModelObject::convex_hull_2d、2813-2840 calculate_convex_hull / calculate_convex_hull_2d〕；
    /// 这里保持逐顶点的精确结果，只去掉不可能在凸包上的点（负责人 2026-12-17：上色大模型摆盘慢）。
    /// </summary>
    /// <summary>部件网格经部件矩阵与实例的旋转缩放投到 XY 的六个系数。</summary>
    private readonly record struct HullProjection(double R00, double R01, double R02, double R10, double R11, double R12);

    /// <summary>一个网格最近用过的投影凸包（部件矩阵、投影系数 → 凸包顶点）。</summary>
    private sealed class MeshHulls
    {
        public readonly List<(Affine34 Volume, HullProjection Projection, Point2[] Hull)> Items = [];
    }

    private const int HullsPerMesh = 8;

    private static readonly ConditionalWeakTable<DocumentMesh, MeshHulls> HullCache = new();

    /// <summary>
    /// 部件全部顶点经部件矩阵、投影系数取整后的凸包顶点：对象的排布轮廓是各部件这些点合起来的凸包，与直接取全部顶点相同（凸包外的点不影响结果）。
    /// 按网格对象（不可变）缓存最近几种变换：克隆、粘贴的物体共用网格，摆盘不转动时变换不变，不再逐件投影全部顶点。原版同样缓存部件凸包
    /// （<c>ModelVolume::m_convex_hull</c> 与网格一起共享，Snapmaker Orca 2.4.1 Model.hpp 1119–1125），排布多边形由凸包求〔Model.cpp ModelInstance::get_arrange_polygon〕。
    /// 性能：173 万面的模型每件每次投影约 0.4 s（D-PERF-010 第 3 期）。
    /// </summary>
    private static Point2[] VolumeHull(DocumentVolume v, HullProjection r)
    {
        MeshHulls hulls = HullCache.GetValue(v.Mesh, static _ => new MeshHulls());
        lock (hulls)
        {
            foreach ((Affine34 volume, HullProjection projection, Point2[] hull) in hulls.Items)
            {
                if (volume == v.Transform && projection == r)
                {
                    return hull;
                }
            }
        }

        Affine34 t = v.Transform;
        List<Point2> pts = ProjectedHull.Project(v.Mesh.CoordinatesMm, (px, py, pz) =>
        {
            (double x, double y, double z) = t.Apply(px, py, pz);
            return new Point2(Arrangement.Scaled((r.R00 * x) + (r.R01 * y) + (r.R02 * z)), Arrangement.Scaled((r.R10 * x) + (r.R11 * y) + (r.R12 * z)));
        });
        Point2[] result = pts.Count > 0 ? [.. SlicePreparation.ConvexHull(pts)] : [];
        lock (hulls)
        {
            hulls.Items.Insert(0, (v.Transform, r, result));
            if (hulls.Items.Count > HullsPerMesh)
            {
                hulls.Items.RemoveAt(hulls.Items.Count - 1);
            }
        }

        return result;
    }

    internal static List<Point2> HullCandidates(List<Point2> pts) => pts.Count < 64 ? pts : ProjectedHull.Candidates([.. pts]);

    /// <summary>ModelVolume::get_extruders：涂色用到的状态（1 起、升序），有未涂（状态 0）的三角形时再加部件的耗材（extruder_id，0 按 1）。</summary>
    private static void AddVolumeExtruders(DocumentObject obj, DocumentVolume v, int filamentCount, List<int> ids)
    {
        bool hasZero = true;
        if (!v.PaintColor.IsDefaultOrEmpty)
        {
            var states = new SortedSet<int>();
            SessionLookup.AddPaintStates(v, filamentCount, states);
            hasZero = PaintHasUnpainted(v.PaintColor);
            ids.AddRange(states);
        }

        if (hasZero)
        {
            int own = SessionLookup.OwnInt(v.Config, "extruder");
            int id = own > 0 ? own : SessionLookup.OwnInt(obj.Config, "extruder");
            ids.Add(id > 0 ? id : 1);
        }
    }

    // 涂色数组是否有未涂（空串、坏串或含状态 0 的叶）的三角形，按涂色数组缓存：涂色串不可变，同一数组只解码一次（同 SessionLookup.PaintStates；原版
    // get_extruders 读设定涂色时算好的 used_states〔Snapmaker Orca 2.4.1 Model.cpp ModelVolume::get_extruders〕）。性能：173 万面的上色模型每件每次摆盘
    // 原要整份重解涂色（负责人 2026-12-17：摆盘慢）。
    private static readonly ConditionalWeakTable<string?[], StrongBox<bool>> UnpaintedCache = new();

    private static bool PaintHasUnpainted(ImmutableArray<string?> paint) =>
        UnpaintedCache.GetValue(ImmutableCollectionsMarshal.AsArray(paint)!, static texts =>
        {
            var leaves = new List<PaintFacet>();
            foreach (string? text in texts)
            {
                if (string.IsNullOrEmpty(text))
                {
                    return new StrongBox<bool>(true);
                }

                leaves.Clear();
                if (!PaintTree.TryDecode(text, default, default, default, leaves))
                {
                    return new StrongBox<bool>(true);
                }

                foreach (PaintFacet f in leaves)
                {
                    if (f.State == 0)
                    {
                        return new StrongBox<bool>(true);
                    }
                }
            }

            return new StrongBox<bool>(false);
        }).Value;

    /// <summary>Print::get_filament_temp_type：≤ 250 低温，&lt; 280 高低温兼容，否则高温；表外为未定义。</summary>
    private static int FilamentTempType(string type)
    {
        if (!MaterialMaxTemp.TryGetValue(type, out int max))
        {
            return Arrangement.FilamentUndefine;
        }

        return max <= 250 ? Arrangement.FilamentLowTemp : max < 280 ? Arrangement.FilamentHighLowCompatible : Arrangement.FilamentHighTemp;
    }

    /// <summary>MaterialType::all() 的 max_temp 列〔Lix MaterialType.cpp〕。</summary>
    private static readonly Dictionary<string, int> MaterialMaxTemp = new(StringComparer.Ordinal)
    {
        ["ABS"] = 300, ["ABS-CF"] = 300, ["ABS-GF"] = 280, ["ASA"] = 300, ["ASA-CF"] = 300, ["ASA-GF"] = 300, ["ASA-AERO"] = 280,
        ["BVOH"] = 240, ["CoPE"] = 240, ["EVA"] = 220, ["FLEX"] = 230, ["HIPS"] = 270, ["PA"] = 280, ["PA-CF"] = 315, ["PA-GF"] = 290,
        ["PA6"] = 300, ["PA6-CF"] = 300, ["PA6-GF"] = 300, ["PA11"] = 295, ["PA11-CF"] = 295, ["PA11-GF"] = 295, ["PA12"] = 270,
        ["PA12-CF"] = 300, ["PA12-GF"] = 270, ["PAHT"] = 310, ["PAHT-CF"] = 310, ["PAHT-GF"] = 310, ["PC"] = 300, ["PC-ABS"] = 270,
        ["PC-CF"] = 295, ["PC-PBT"] = 300, ["PCL"] = 170, ["PCTG"] = 300, ["PE"] = 260, ["PE-CF"] = 260, ["PE-GF"] = 270,
        ["PEI-1010"] = 430, ["PEI-1010-CF"] = 430, ["PEI-1010-GF"] = 430, ["PEI-9085"] = 390, ["PEI-9085-CF"] = 390, ["PEI-9085-GF"] = 390,
        ["PEEK"] = 460, ["PEEK-CF"] = 410, ["PEEK-GF"] = 410, ["PEKK"] = 400, ["PEKK-CF"] = 400, ["PES"] = 390, ["PET"] = 290,
        ["PET-CF"] = 320, ["PET-GF"] = 320, ["PETG"] = 260, ["PETG-CF"] = 290, ["PETG-GF"] = 270, ["PHA"] = 250, ["PI"] = 410,
        ["PLA"] = 240, ["PLA-AERO"] = 270, ["PLA-CF"] = 250, ["POM"] = 250, ["PP"] = 240, ["PP-CF"] = 250, ["PP-GF"] = 260,
        ["PPA-CF"] = 300, ["PPA-GF"] = 290, ["PPS"] = 345, ["PPS-CF"] = 350, ["PPSU"] = 420, ["PSU"] = 380, ["PVA"] = 250,
        ["PVB"] = 250, ["PVDF"] = 265, ["SBS"] = 250, ["TPI"] = 445, ["TPU"] = 260,
    };

    /// <summary>
    /// Print::object_skirt_offset〔Lix Print.cpp〕：逐物体裙边（圈数 &gt; 0）时裙边对物体避让的额外偏移，否则 0。原版另建一个 Print 读其首个打印对象；这里取首个有可打印实例的对象（支撑耗材定喷嘴列，0 按
    /// 第 0 列）。
    /// </summary>
    private static float ObjectSkirtOffset(SessionConfig cfg, ImmutableArray<DocumentObject> objects)
    {
        int loops = (int)SessionLookup.Number(cfg, "skirt_loops", 0);
        if (loops == 0 || !(SessionLookup.Text(cfg, "skirt_type") is string st && NativeOptionCodec.TrimC(st) == "perobject"))
        {
            return 0;
        }

        DocumentObject? first = null;
        bool allShort = true;
        double nozzleHeight = SessionLookup.Number(cfg, "nozzle_height", 0);
        foreach (DocumentObject o in objects)
        {
            if (!SessionLookup.HasPrintableInstance(o))
            {
                continue;
            }

            first ??= o;
            double h = 0;
            foreach (DocumentInstance i in o.Instances)
            {
                if (i.Printable && PlateLayout.WorldBounds(o, i) is { } b)
                {
                    h = b.MaxZ - b.MinZ;
                    break;
                }
            }

            allShort &= h < nozzleHeight;
        }

        if (first is null)
        {
            return 0;
        }

        List<double> maxLayer = SessionLookup.Numbers(cfg, "max_layer_height");
        float maxLayerHeight = 0;
        for (int k = 0; k < maxLayer.Count; k++)
        {
            maxLayerHeight = k == 0 ? (float)maxLayer[k] : Math.Max(maxLayerHeight, (float)maxLayer[k]);
        }

        List<double> nozzles = SessionLookup.Numbers(cfg, "nozzle_diameter");
        float lineWidth = 0;
        for (int head = 0; head < nozzles.Count; head++)
        {
            (double value, bool percent) = WidthAt(cfg, "initial_layer_line_width", head, null);
            lineWidth = Math.Max(lineWidth, (float)(percent ? value * nozzles[head] / 100 : value));
        }

        int supportFilament = (int)SessionLookup.Number(cfg, "support_filament", 0, first.ExactConfig);
        int column = supportFilament >= 1 && supportFilament - 1 < nozzles.Count ? supportFilament - 1 : 0;
        (double wv, bool wp) = WidthAt(cfg, "initial_layer_line_width", column, null);
        if (!wp && wv <= 0)
        {
            (wv, wp) = WidthAt(cfg, "line_width", column, first.ExactConfig);
        }

        float nozzle = nozzles.Count == 0 ? 0.4f : (float)(supportFilament - 1 >= 0 && supportFilament - 1 < nozzles.Count ? nozzles[supportFilament - 1] : nozzles[0]);
        float width = !wp && wv <= 0 ? 1.125f * nozzle : (float)(wp ? wv * nozzle / 100 : wv);
        float height = (float)SessionLookup.Number(cfg, "initial_layer_print_height", 0.2);
        float spacing = width - (height * (float)(1.0 - (0.25 * Math.PI)));
        float skirtWidth = width + ((loops - 1) * spacing);
        float distance = (float)SessionLookup.Number(cfg, "skirt_distance", 0);
        float skirtHeight = (float)SessionLookup.Number(cfg, "skirt_height", 0);
        float clearance = (float)SessionLookup.Number(cfg, "extruder_clearance_radius", 0);
        bool shield = SessionLookup.Text(cfg, "draft_shield") is string ds && NativeOptionCodec.TrimC(ds) == "enabled";
        if (allShort)
        {
            return distance + skirtWidth;
        }

        if (shield || skirtHeight * maxLayerHeight > nozzleHeight)
        {
            return distance + lineWidth;
        }

        if (distance + skirtWidth > clearance / 2)
        {
            return distance + skirtWidth - (clearance / 2);
        }

        return 0;
    }

    /// <summary>浮点或百分比的逐头列（Flow::width_at）：(数值, 是否百分比)。</summary>
    private static (double Value, bool Percent) WidthAt(SessionConfig cfg, string key, int head, ImmutableSortedDictionary<string, string>? scope)
    {
        string? text = SessionLookup.Text(cfg, key, scope);
        if (text is null)
        {
            return (0, false);
        }

        string item = NativeOptionCodec.TrimC(text);
        if (NativeOptionCodec.TryGetSpec(key, out NativeOptionSpec spec) && spec.IsVector && NativeOptionCodec.TryGetExactItems(key, text, out string[] items) && items.Length > 0)
        {
            item = NativeOptionCodec.TrimC(head >= 0 && head < items.Length ? items[head] : items[0]);
        }

        bool percent = item.EndsWith('%');
        string number = percent ? item[..^1] : item;
        return NativeOptionCodec.TryNumber(number, true, out double v, out _) ? (v, percent) : (0, false);
    }

    /// <summary>向量键的各元素；读不到为 null。</summary>
    private static string[]? Items(SessionConfig cfg, string key) =>
        cfg.TryGetExact(key, out string t) && NativeOptionCodec.TryGetExactItems(key, t, out string[] items) ? items : null;

    /// <summary>整数向量的 get_at（越界取首项）；键不在配置中为 null。</summary>
    private static int? IntAt(SessionConfig cfg, string key, int index)
    {
        if (Items(cfg, key) is not { Length: > 0 } items)
        {
            return null;
        }

        string item = NativeOptionCodec.TrimC(index >= 0 && index < items.Length ? items[index] : items[0]);
        return NativeOptionCodec.TryNumber(item, true, out double v, out _) ? (int)v : 0;
    }

    /// <summary>get_bed_shape〔Lix PrintConfig.cpp〕：printable_area 改为逆时针后取整数坐标；缺失时为空（无限床）。</summary>
    internal static Point2[] BedShape(SessionConfig cfg)
    {
        if (!cfg.TryGetPoints("printable_area", out (double X, double Y)[] area) || area.Length == 0)
        {
            return [];
        }

        double twiceArea = 0;
        for (int i = 0; i < area.Length; i++)
        {
            (double X, double Y) a = area[i], b = area[(i + 1) % area.Length];
            twiceArea += (a.X * b.Y) - (b.X * a.Y);
        }

        var pts = new Point2[area.Length];
        for (int i = 0; i < area.Length; i++)
        {
            pts[i] = new Point2(Arrangement.Scaled(area[i].X), Arrangement.Scaled(area[i].Y));
        }

        if (twiceArea < 0)
        {
            Array.Reverse(pts);
        }

        return pts;
    }

    internal static int PlateColumns(int count)
    {
        float value = MathF.Sqrt(count), rounded = (float)NestGeo.RoundAway(value); // std::round（半数远离零）
        return value > rounded ? (int)rounded + 1 : (int)rounded;
    }

    // ---------------------------------------------------------------- 变换

    /// <summary>
    /// 实例绕 Z 的转角 = Transformation::get_rotation().z()〔Lix Geometry.cpp〕：先取变换线性部分的旋转因子（Eigen computeRotationScaling，即 SVD 的 U·diag(1,
    /// 1, det)·Vᵀ），再按 Eigen eulerAngles(2, 1, 0) 取第一角（落在 [0, π]）。
    /// </summary>
    internal static double EulerZ(Affine34 m)
    {
        (double R00, double R10) = RotationFirstColumn(m);
        double a = Math.Atan2(R10, R00);
        if (a < 0)
        {
            a += Math.PI;
        }

        return a;
    }

    /// <summary>
    /// ModelInstance::apply_arrange_result：绕 Z 的欧拉角换成 <paramref name="rotation"/>（其余角与缩放、镜像不变），偏移 X / Y = unscale(
    /// <paramref name="translation"/>)。旋转部分为 R = Rz(θ)·Ry·Rx，换角即左乘 Rz(rotation − θ)。
    /// </summary>
    internal static Affine34 ApplyArrangeResult(Affine34 m, Point2 translation, double rotation)
    {
        double theta = EulerZ(m);
        Affine34 t = m;
        if (m.A02 == 0 && m.A12 == 0 && m.A20 == 0 && m.A21 == 0 && m.A22 == 1 && Math.Abs((m.A00 * m.A11) - (m.A01 * m.A10) - 1) < 1e-12
            && Math.Abs((m.A00 * m.A00) + (m.A10 * m.A10) - 1) < 1e-12 && Math.Abs((m.A01 * m.A01) + (m.A11 * m.A11) - 1) < 1e-12
            && Math.Abs((m.A00 * m.A01) + (m.A10 * m.A11)) < 1e-12 && !(Math.Atan2(m.A10, m.A00) < 0))
        {
            // 原角 atan2 < 0 时 Eigen eulerAngles 给 X、Y = ±π（z 加 π），原版保留这两角，不走此分支。只绕 Z 转、无缩放：照原版 set_rotation 由角重建（angle_to_0_2PI →
            // rotation_transform）。
            double r = rotation;
            while (r < 0)
            {
                r += 2.0 * Math.PI;
            }

            while (2.0 * Math.PI < r)
            {
                r -= 2.0 * Math.PI;
            }

            if (Math.Abs(Math.Abs(r) - (2.0 * Math.PI)) < 1e-4) // is_approx，EPSILON
            {
                r = 0.0;
            }

            double ha = r * 0.5;
            double qw = Math.Cos(ha), qz = Math.Sin(ha);
            double tz = 2 * qz;
            double twz = tz * qw, tzz = tz * qz;
            t = m with { A00 = 1 - tzz, A01 = -twz, A10 = twz, A11 = 1 - tzz };
        }
        else if (rotation != theta)
        {
            double c = Math.Cos(rotation - theta), s = Math.Sin(rotation - theta);
            t = m with
            {
                A00 = (c * m.A00) - (s * m.A10), A01 = (c * m.A01) - (s * m.A11), A02 = (c * m.A02) - (s * m.A12),
                A10 = (s * m.A00) + (c * m.A10), A11 = (s * m.A01) + (c * m.A11), A12 = (s * m.A02) + (c * m.A12),
            };
        }

        return t with { A03 = translation.X * Arrangement.ScalingFactor, A13 = translation.Y * Arrangement.ScalingFactor };
    }

    /// <summary>
    /// 线性部分 L 的旋转因子的第一列。det(L) &gt; 0 时为极分解的正交因子（牛顿迭代 X ← (X + X⁻ᵀ) / 2，与 SVD 的 U·Vᵀ 相同）；
    /// det(L) &lt; 0（镜像）时 Eigen 取 U·diag(1, 1, −1)·Vᵀ = Q·(I − 2·v·vᵀ)，v 为最小奇异值的右奇异向量（LᵀL 的最小特征向量）。
    /// </summary>
    private static (double R00, double R10) RotationFirstColumn(Affine34 m)
    {
        double[] l = [m.A00, m.A01, m.A02, m.A10, m.A11, m.A12, m.A20, m.A21, m.A22];
        double det = Det(l);
        if (!(Math.Abs(det) > 0) || !double.IsFinite(det))
        {
            return (l[0], l[3]);
        }

        double[] x = (double[])l.Clone();
        for (int iter = 0; iter < 100; iter++)
        {
            double[] inv = Inverse(x);
            double diff = 0;
            var next = new double[9];
            for (int r = 0; r < 3; r++)
            {
                for (int c = 0; c < 3; c++)
                {
                    next[(r * 3) + c] = 0.5 * (x[(r * 3) + c] + inv[(c * 3) + r]);
                    diff = Math.Max(diff, Math.Abs(next[(r * 3) + c] - x[(r * 3) + c]));
                }
            }

            x = next;
            if (diff < 1e-15)
            {
                break;
            }
        }

        if (det > 0)
        {
            return (x[0], x[3]);
        }

        double[] v = SmallestEigenvectorOfGram(l);

        // R[:,0] = Q[:,0] − 2·v0·(Q·v)
        double qv0 = (x[0] * v[0]) + (x[1] * v[1]) + (x[2] * v[2]);
        double qv1 = (x[3] * v[0]) + (x[4] * v[1]) + (x[5] * v[2]);
        return (x[0] - (2 * v[0] * qv0), x[3] - (2 * v[0] * qv1));
    }

    private static double Det(double[] a) =>
        (a[0] * ((a[4] * a[8]) - (a[5] * a[7]))) - (a[1] * ((a[3] * a[8]) - (a[5] * a[6]))) + (a[2] * ((a[3] * a[7]) - (a[4] * a[6])));

    private static double[] Inverse(double[] a)
    {
        double d = Det(a);
        return
        [
            ((a[4] * a[8]) - (a[5] * a[7])) / d, ((a[2] * a[7]) - (a[1] * a[8])) / d, ((a[1] * a[5]) - (a[2] * a[4])) / d,
            ((a[5] * a[6]) - (a[3] * a[8])) / d, ((a[0] * a[8]) - (a[2] * a[6])) / d, ((a[2] * a[3]) - (a[0] * a[5])) / d,
            ((a[3] * a[7]) - (a[4] * a[6])) / d, ((a[1] * a[6]) - (a[0] * a[7])) / d, ((a[0] * a[4]) - (a[1] * a[3])) / d,
        ];
    }

    /// <summary>LᵀL 最小特征值的单位特征向量（对称阵 Jacobi 迭代）。</summary>
    private static double[] SmallestEigenvectorOfGram(double[] l)
    {
        var s = new double[3, 3];
        for (int r = 0; r < 3; r++)
        {
            for (int c = 0; c < 3; c++)
            {
                s[r, c] = (l[r] * l[c]) + (l[3 + r] * l[3 + c]) + (l[6 + r] * l[6 + c]);
            }
        }

        var v = new double[3, 3] { { 1, 0, 0 }, { 0, 1, 0 }, { 0, 0, 1 } };
        for (int sweep = 0; sweep < 50; sweep++)
        {
            double off = Math.Abs(s[0, 1]) + Math.Abs(s[0, 2]) + Math.Abs(s[1, 2]);
            if (off < 1e-300)
            {
                break;
            }

            for (int pi = 0; pi < 2; pi++)
            {
                for (int q = pi + 1; q < 3; q++)
                {
                    if (s[pi, q] == 0)
                    {
                        continue;
                    }

                    double theta = (s[q, q] - s[pi, pi]) / (2 * s[pi, q]);
                    double t = Math.Sign(theta) / (Math.Abs(theta) + Math.Sqrt((theta * theta) + 1));
                    if (theta == 0)
                    {
                        t = 1;
                    }

                    double c = 1 / Math.Sqrt((t * t) + 1), sn = t * c;
                    for (int k = 0; k < 3; k++)
                    {
                        double skp = s[k, pi], skq = s[k, q];
                        s[k, pi] = (c * skp) - (sn * skq);
                        s[k, q] = (sn * skp) + (c * skq);
                    }

                    for (int k = 0; k < 3; k++)
                    {
                        double spk = s[pi, k], sqk = s[q, k];
                        s[pi, k] = (c * spk) - (sn * sqk);
                        s[q, k] = (sn * spk) + (c * sqk);
                    }

                    for (int k = 0; k < 3; k++)
                    {
                        double vkp = v[k, pi], vkq = v[k, q];
                        v[k, pi] = (c * vkp) - (sn * vkq);
                        v[k, q] = (sn * vkp) + (c * vkq);
                    }
                }
            }
        }

        // 同值时取下标最大者（JacobiSVD 把奇异值降序排列，最小者在最后一列）。
        int min = 2;
        for (int k = 1; k >= 0; k--)
        {
            if (s[k, k] < s[min, min])
            {
                min = k;
            }
        }

        return [v[0, min], v[1, min], v[2, min]];
    }

    // ---------------------------------------------------------------- 核验

    /// <summary>排后核验：件的轮廓带外扩不得与已占区域相交（固定件带其外扩，先放的件按原始轮廓），原始轮廓须在收缩后的床内；不合的件在床上的网格中取离排布中心最近的空位（轮廓包围盒中心落到网格点上）。
    /// 外扩与排样器同一种做法（方角，<see cref="NestGeo.Offset"/>）：换成斜接，外扩后的角会多出一小块，排样器贴着放好的件会被误判为相交。</summary>
    internal sealed class PlacementCheck
    {
        private readonly List<Point2[]> _occupied = [];
        private readonly List<(long MinX, long MinY, long MaxX, long MaxY)> _boxes = [];

        // 与 _occupied 一一对应：单环区域的凸包信息，供免求交的判定（OverlapProof）；多环（可能带孔）为 null，照常求交。
        private readonly List<OverlapProof.Shape?> _shapes = [];

        private readonly Point2[] _bed;
        private readonly (long MinX, long MinY, long MaxX, long MaxY) _bedBox;
        private readonly bool _rectangular;
        private readonly (double X, double Y)[] _grid;

        public PlacementCheck(Point2[] bed, (double X, double Y) align)
        {
            _bed = bed;
            _bedBox = bed.Length > 0 ? Box(bed) : (0, 0, 0, 0);

            // 轴对齐矩形床：包含包围盒即精确的床内判断。要求四个不同角点、各边轴对齐且非零；其他床形用多边形差。
            int corners = 0;
            bool rect = bed.Length == 4 && _bedBox.MinX < _bedBox.MaxX && _bedBox.MinY < _bedBox.MaxY;
            for (int i = 0; rect && i < bed.Length; i++)
            {
                Point2 pt = bed[i], n = bed[(i + 1) % bed.Length];
                if ((pt.X != _bedBox.MinX && pt.X != _bedBox.MaxX) || (pt.Y != _bedBox.MinY && pt.Y != _bedBox.MaxY) || ((pt.X == n.X) == (pt.Y == n.Y)))
                {
                    rect = false;
                }

                corners |= 1 << ((pt.X == _bedBox.MaxX ? 1 : 0) + (pt.Y == _bedBox.MaxY ? 2 : 0));
            }

            _rectangular = rect && corners == 15;
            double minX = _bedBox.MinX * Arrangement.ScalingFactor, minY = _bedBox.MinY * Arrangement.ScalingFactor;
            double sizeX = (_bedBox.MaxX - _bedBox.MinX) * Arrangement.ScalingFactor, sizeY = (_bedBox.MaxY - _bedBox.MinY) * Arrangement.ScalingFactor;
            double maxX = _bedBox.MaxX * Arrangement.ScalingFactor, maxY = _bedBox.MaxY * Arrangement.ScalingFactor;
            double step = Math.Max(1.0, Math.Max(sizeX, sizeY) / 200.0);
            double cx = minX + (sizeX * align.X), cy = minY + (sizeY * align.Y);
            var grid = new List<(double Distance, double X, double Y)>();
            for (double y = minY; y <= maxY; y += step)
            {
                for (double x = minX; x <= maxX; x += step)
                {
                    grid.Add((Math.Sqrt(((x - cx) * (x - cx)) + ((y - cy) * (y - cy))), x, y));
                }
            }

            (double Distance, double X, double Y)[] sorted = [.. grid];
            StableSort.SortBy<(double Distance, double X, double Y), double>(sorted, g => g.Distance);
            _grid = new (double X, double Y)[sorted.Length];
            for (int k = 0; k < sorted.Length; k++)
            {
                _grid[k] = (sorted[k].X, sorted[k].Y);
            }
        }

        /// <summary>固定件外扩的让量（nm）：排样器把固定件收 0.2 µm，贴着固定件放的件按原外扩量会重叠这一点。</summary>
        private const long FixedSlack = 1000;

        private static List<Point2[]> Inflated(Point2[] ring, long inflation)
        {
            if (inflation <= 0 || ring.Length < 3)
            {
                return [ring];
            }

            Point2[] clockwise = ring;
            if (NestGeo.PathArea(ring) >= 0)
            {
                clockwise = (Point2[])ring.Clone();
                Array.Reverse(clockwise);
            }

            return [NestGeo.Offset(new NShape(clockwise), inflation).Contour];
        }

        private void Occupy(List<Point2[]> rings)
        {
            foreach (Point2[] r in rings)
            {
                _occupied.Add(r);
                _boxes.Add(Box(r));
                _shapes.Add(rings.Count == 1 ? new OverlapProof.Shape(r) : null);
            }
        }

        public void OccupyFixed(ArrangePolygon ap) => Occupy(Inflated(Rotated(ap.Contour, ap.Rotation, ap.Translation), ap.Inflation - FixedSlack));

        public void OccupyPlaced(ArrangePolygon ap) => Occupy([Rotated(ap.Contour, ap.Rotation, ap.Translation)]);

        private sealed class Prepared
        {
            public Prepared(ArrangePolygon ap)
            {
                Raw = Rotated(ap.Contour, ap.Rotation, default);
                Padded = Inflated(Raw, ap.Inflation);
                PaddedShape = Padded.Count == 1 ? new OverlapProof.Shape(Padded[0]) : null;
                RawBox = Box(Raw);
                PaddedBox = (long.MaxValue, long.MaxValue, long.MinValue, long.MinValue);
                foreach (Point2[] r in Padded)
                {
                    (long MinX, long MinY, long MaxX, long MaxY) b = Box(r);
                    PaddedBox = (Math.Min(PaddedBox.MinX, b.MinX), Math.Min(PaddedBox.MinY, b.MinY), Math.Max(PaddedBox.MaxX, b.MaxX), Math.Max(PaddedBox.MaxY, b.MaxY));
                }
            }

            public Point2[] Raw { get; }

            public List<Point2[]> Padded { get; }

            public OverlapProof.Shape? PaddedShape { get; }

            public (long MinX, long MinY, long MaxX, long MaxY) RawBox { get; }

            public (long MinX, long MinY, long MaxX, long MaxY) PaddedBox { get; }
        }

        private bool Valid(Prepared prepared, Point2 t)
        {
            (long MinX, long MinY, long MaxX, long MaxY) raw = prepared.RawBox;
            if (raw.MinX + t.X < _bedBox.MinX || raw.MinX + t.X > _bedBox.MaxX || raw.MinY + t.Y < _bedBox.MinY || raw.MinY + t.Y > _bedBox.MaxY
                || raw.MaxX + t.X < _bedBox.MinX || raw.MaxX + t.X > _bedBox.MaxX || raw.MaxY + t.Y < _bedBox.MinY || raw.MaxY + t.Y > _bedBox.MaxY)
            {
                return false;
            }

            if (prepared.Padded.Count > 0 && _occupied.Count > 0)
            {
                (long MinX, long MinY, long MaxX, long MaxY) box = (prepared.PaddedBox.MinX + t.X, prepared.PaddedBox.MinY + t.Y, prepared.PaddedBox.MaxX + t.X, prepared.PaddedBox.MaxY + t.Y);
                List<Point2[]>? nearby = null;
                List<OverlapProof.Shape>? shapes = prepared.PaddedShape is null ? null : [];
                for (int i = 0; i < _occupied.Count; i++)
                {
                    (long MinX, long MinY, long MaxX, long MaxY) o = _boxes[i];
                    if (box.MinX <= o.MaxX && o.MinX <= box.MaxX && box.MinY <= o.MaxY && o.MinY <= box.MaxY)
                    {
                        (nearby ??= []).Add(_occupied[i]);
                        if (_shapes[i] is { } shape)
                        {
                            shapes?.Add(shape);
                        }
                        else
                        {
                            shapes = null;
                        }
                    }
                }

                // 能证明有无正面积交集时不求交（结果与求交相同，见 OverlapProof）。
                bool? proven = nearby is not null && shapes is not null ? OverlapProof.Overlaps([prepared.PaddedShape!], t, shapes) : null;
                if (proven == true)
                {
                    return false;
                }

                if (nearby is not null && proven is null)
                {
                    var moved = new List<Point2[]>(prepared.Padded.Count);
                    foreach (Point2[] r in prepared.Padded)
                    {
                        moved.Add(Translate(r, t));
                    }

                    if (RegionOps.Intersection(RingInput.FromRings(moved), FillRule.NonZero, RingInput.FromRings(nearby), FillRule.NonZero, default).Count > 0)
                    {
                        return false;
                    }
                }
            }

            if (_rectangular)
            {
                return true;
            }

            return RegionOps.Difference(RingInput.FromRings([Translate(prepared.Raw, t)]), FillRule.NonZero, RingInput.FromRings([_bed]), FillRule.NonZero, default).Count == 0;
        }

        public bool Valid(ArrangePolygon ap, Point2 t) => Valid(new Prepared(ap), t);

        public bool FindFree(ArrangePolygon ap, CancellationToken cancel = default)
        {
            var prepared = new Prepared(ap);
            (long MinX, long MinY, long MaxX, long MaxY) local = prepared.RawBox;
            double hx = (local.MinX + local.MaxX) * Arrangement.ScalingFactor / 2, hy = (local.MinY + local.MaxY) * Arrangement.ScalingFactor / 2;
            foreach ((double x, double y) in _grid)
            {
                cancel.ThrowIfCancellationRequested();
                var t = new Point2(Arrangement.Scaled(x - hx), Arrangement.Scaled(y - hy));
                if (Valid(prepared, t))
                {
                    ap.Translation = t;
                    return true;
                }
            }

            return false;
        }
    }

    // ---- 几何小件 ----

    /// <summary>Slic3r Polygon::rotate（各点 round(c·x − s·y), round(c·y + s·x)）后平移。</summary>
    internal static Point2[] Rotated(Point2[] ring, double angle, Point2 t)
    {
        double c = Math.Cos(angle), s = Math.Sin(angle);
        var r = new Point2[ring.Length];
        for (int i = 0; i < ring.Length; i++)
        {
            double x = ring[i].X, y = ring[i].Y;
            r[i] = new Point2(NestGeo.RoundAway((c * x) - (s * y)) + t.X, NestGeo.RoundAway((c * y) + (s * x)) + t.Y);
        }

        return r;
    }

    private static Point2[] Translate(Point2[] ring, Point2 t)
    {
        var r = new Point2[ring.Length];
        for (int i = 0; i < ring.Length; i++)
        {
            r[i] = new Point2(ring[i].X + t.X, ring[i].Y + t.Y);
        }

        return r;
    }

    /// <summary>Slic3r Polygon::area()（有符号，逆时针为正）。</summary>
    internal static double SignedArea(Point2[] ring)
    {
        double a = 0;
        for (int i = 0, j = ring.Length - 1; i < ring.Length; j = i++)
        {
            a += ((double)ring[j].X + ring[i].X) * ((double)ring[j].Y - ring[i].Y);
        }

        return -a * 0.5;
    }

    internal static (long MinX, long MinY, long MaxX, long MaxY) Box(Point2[] ring)
    {
        (long MinX, long MinY, long MaxX, long MaxY) b = (long.MaxValue, long.MaxValue, long.MinValue, long.MinValue);
        foreach (Point2 pt in ring)
        {
            b = (Math.Min(b.MinX, pt.X), Math.Min(b.MinY, pt.Y), Math.Max(b.MaxX, pt.X), Math.Max(b.MaxY, pt.Y));
        }

        return ring.Length == 0 ? (0, 0, 0, 0) : b;
    }

    private static SessionOutcome Invalid(string message) => SessionOutcome.Fail("InvalidArgument", message);

    private static bool ValidPath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 32768 || value.Contains('\0', StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            _ = StrictUtf8.GetByteCount(value);
            return true;
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
    }

    private static bool TryText(JsonElement e, out string? text)
    {
        try
        {
            text = e.GetString();
            return text is not null;
        }
        catch (InvalidOperationException)
        {
            text = null;
            return false;
        }
    }
}
