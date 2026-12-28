using System;
using System.Collections.Generic;
using System.Globalization;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Mdl;
using SlicerNet.Core.Mesh;
using SlicerNet.Core.Model;
using SlicerNet.Core.Pipeline;

namespace SlicerNet.Core.Slicing;

public sealed class PreparedPart
{
    internal PreparedPart(ObjectIndex obj, InstanceIndex instance, PartIndex part, string objectName, string partName, ScenePartKind kind, bool instancePrintable, FilamentId? filament, NormalizedMesh mesh)
    {
        ObjectIndex = obj;
        InstanceIndex = instance;
        PartIndex = part;
        ObjectName = objectName;
        PartName = partName;
        Kind = kind;
        InstancePrintable = instancePrintable;
        Filament = filament;
        Mesh = mesh;
    }

    public ObjectIndex ObjectIndex { get; }

    public InstanceIndex InstanceIndex { get; }

    public PartIndex PartIndex { get; }

    public string ObjectName { get; }

    public string PartName { get; }

    public ScenePartKind Kind { get; }

    /// <summary>构建项的 printable 属性；为 false 的实例进入对象表但不切片。</summary>
    public bool InstancePrintable { get; }

    /// <summary>输入已给出的逻辑耗材（<see cref="SliceScene"/> 路径）；场景路径为 null，由 P3 经 <see cref="IPartFilaments"/> 解析。</summary>
    public FilamentId? Filament { get; }

    public NormalizationReport Normalization => Mesh.Report;

    internal NormalizedMesh Mesh { get; }

    internal string Label => string.Create(CultureInfo.InvariantCulture, $"object {ObjectIndex.Value} '{ObjectName}' instance {InstanceIndex.Value} part {PartIndex.Value} '{PartName}'");
}

public sealed class PreparedScene
{
    internal PreparedScene(IReadOnlyList<PreparedPart> parts, ObjectTable objects, Point3 taskOffset)
    {
        Parts = parts;
        Objects = objects;
        TaskOffset = taskOffset;
    }

    public IReadOnlyList<PreparedPart> Parts { get; }

    public ObjectTable Objects { get; }

    public Point3 TaskOffset { get; }

    /// <summary>
    /// 沉入床面的实例照原版从床面起切：只有 3MF 场景（<see cref="FromScene"/> 且非 STL / OBJ / AMF）为真；
    /// 其余沉入照旧报 E-SLC-SUNK（网格文件读入时已落床）。
    /// </summary>
    public bool SunkFromBed { get; internal set; }

    /// <summary>
    /// 带多色涂色数据（<c>paint_color</c>）的物体的全部零件的来源（按物体、实例、零件序号）。物体任一体积（含修饰体）带涂色即算涂色物体〔原版按体积判定分割
    /// 与 XY 补偿取 0〕；未涂色的零件也列出，顶底投影要用它们的面片。供涂色分割；没有涂色或场景路径以外为 null。
    /// </summary>
    internal IReadOnlyDictionary<(int Obj, int Inst, int Part), (Part Part, Instance Instance)>? PaintSources { get; set; }

    /// <summary>有支撑 / 接缝 / 绒毛涂色（<see cref="MeshSource.OtherPaint"/>）的对象的各零件：（对象、实例、零件）→ 源零件与实例；没有时为 null。</summary>
    internal IReadOnlyDictionary<(int Obj, int Inst, int Part), (Part Part, Instance Instance)>? OtherPaintSources { get; set; }

    /// <summary>3MF 场景各（对象、实例、零件）的源零件与实例：接缝可见度按原版单精度变换链重建遮挡网格用（SeamPlacer）；其他格式为 null。</summary>
    internal IReadOnlyDictionary<(int Obj, int Inst, int Part), (Part Part, Instance Instance)>? PartSources { get; set; }

    /// <summary>
    /// 物体（按场景物体序号）是否可能由多于一块组成（分离填充快路径的判据，<see cref="Infill.SeparatedBodies.IsMultiBody"/>）：按需求值并记住。
    /// 场景路径以外为 null（按可能多于一块计）。
    /// </summary>
    internal Func<int, bool>? MultiBodyObject { get; set; }

    /// <summary>手绘 brim 耳朵：（物体、实例）→ 耳朵圆心（任务坐标）与半径，只列有耳朵点的物体；没有时为 null。</summary>
    internal IReadOnlyDictionary<(int Obj, int Inst), List<Brim.PaintedEar>>? PaintedEars { get; set; }

    /// <summary>相同的对象（D-PERF-011）：各副本的来源与平移；副本的网格是来源网格的精确平移。没有副本、场景路径以外为 null。</summary>
    internal ObjectCopies? Copies { get; init; }
}

/// <summary>
/// P0 加载（阶段 0）：放置（<see cref="Placement"/>）→ 任务平移（<see cref="ScenePlacement"/>）→ 规范化 → 对象表。供 SliceRunner 调用。
/// </summary>
public static class SlicePreparation
{
    /// <summary>
    /// 从导入的场景准备。全部物体、全部实例都进入对象表（ObjectIndex 按场景统一编号）；失败（放置期错误、跨度超域）以 <see cref="PipelineFailureException"/> 抛出，键为 P0 的零件序。
    /// </summary>
    /// <param name="bedDropSkipped">
    /// 只由 M4Inputs 在床形不合格（<c>BED_SHAPE</c>）、未求落床平移时传 true；不从场景推断。STL / OBJ / AMF 场景某实例缺 T 而本参数为假时为内部错误（70）。
    /// </param>
    public static PreparedScene FromScene(Scene scene, RunOptions run, bool bedDropSkipped = false)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(run);
        CheckBedDrop(scene, bedDropSkipped);
        var jobs = new List<(int Obj, int Inst, int Part, ModelObject O, Instance I, Part P)>();
        for (int o = 0; o < scene.Objects.Count; o++)
        {
            ModelObject obj = scene.Objects[o];
            for (int i = 0; i < obj.Instances.Count; i++)
            {
                for (int p = 0; p < obj.Parts.Count; p++)
                {
                    jobs.Add((o, i, p, obj, obj.Instances[i], obj.Parts[p]));
                }
            }
        }

        UnitSlot<PlacedMesh>[] placed = StageExecutor.RunParallel(SlicingStages.LoadStageId, "P0 place", jobs.Count, static k => k, ctx =>
        {
            (int o, int i, int p, ModelObject obj, Instance inst, Part part) = jobs[ctx.Index];
            PlacedMesh? m = Placement.Place(part.Mesh.Coordinates, part.Mesh.Triangles, part.Subset, part.Mesh.NmPerUnit, part.PlacementChain(inst), out PlacementError error, out int vertex, out int axis, translationInMm: part.Mesh.TranslationInMm);
            if (m is null)
            {
                throw PlacementFailure(error, vertex, axis, o, i, p, obj, part);
            }

            return m;
        }, run);
        ThrowMinFailure(placed);

        var meshes = new PlacedMesh[jobs.Count];
        for (int k = 0; k < meshes.Length; k++)
        {
            meshes[k] = placed[k].Value!;
        }

        // STL 落床平移 T：放置量化之后、任务平移之前，整数加法施加；溢出为内部错误。
        // 跨度检查在施加 T 之前：跨度超限按前置条件 E-MESH-PLACEMENT-SPAN（5），不因先加 T 溢出而改报 70。允许域平移本身仍用施加 T 之后的网格（下面的 TryTranslate）。
        if (jobs.Exists(static j => j.I.BedDropNm is not null || j.I.PlateShiftNm is not null))
        {
            BoundingBox3 before = BoundingBox3.Empty;
            foreach (PlacedMesh m in meshes)
            {
                before = before.Union(m.Bounds());
            }

            CheckSpan(before);
        }

        // 手绘 brim 耳朵：有耳朵点的物体，各实例模型零件放置后、落床与盘原点平移之前的包围盒（原版 raw_bounding_box 只并模型零件）。
        Dictionary<int, BoundingBox3[]>? earBounds = null;
        for (int k = 0; k < meshes.Length; k++)
        {
            if (jobs[k].O.BrimPoints.Count > 0 && jobs[k].P.Kind == PartKind.Printable)
            {
                earBounds ??= [];
                if (!earBounds.TryGetValue(jobs[k].Obj, out BoundingBox3[]? perInst))
                {
                    perInst = new BoundingBox3[jobs[k].O.Instances.Count];
                    Array.Fill(perInst, BoundingBox3.Empty);
                    earBounds[jobs[k].Obj] = perInst;
                }

                perInst[jobs[k].Inst] = perInst[jobs[k].Inst].Union(meshes[k].Bounds());
            }
        }

        for (int k = 0; k < meshes.Length; k++)
        {
            if (jobs[k].I.BedDropNm is Point3 t)
            {
                ApplyBedDrop(meshes[k].Vertices, t, "STL bed drop translation overflows a vertex coordinate (S-MDL-001 3.2.6)");
            }

            // 盘原点平移：同一时点、同一整数加法；溢出同为内部错误。
            if (jobs[k].I.PlateShiftNm is Point3 s)
            {
                ApplyBedDrop(meshes[k].Vertices, s, "plate origin translation overflows a vertex coordinate (D-MPL-001)");
            }
        }

        if (!ScenePlacement.TryTranslate(meshes, out Point3 offset, out int spanAxis, out Int128 span))
        {
            throw SpanFailure(spanAxis, span);
        }

        var parts = new List<(ObjectIndex, InstanceIndex, PartIndex, string, string, ScenePartKind, bool, FilamentId?, Point3[], int[], int[], int[])>(jobs.Count);
        for (int k = 0; k < jobs.Count; k++)
        {
            (int o, int i, int p, ModelObject obj, Instance inst, Part part) = jobs[k];
            PlacedMesh m = meshes[k];
            parts.Add((new ObjectIndex(o), new InstanceIndex(i), new PartIndex(p), obj.Name, part.Name, KindOf(part), inst.Printable, null, m.Vertices, m.Triangles, m.TriangleOrdinals, m.VertexOrigins));
        }

        ObjectCopies? copies = ObjectCopies.Find(jobs, meshes, offset);
        PreparedScene prepared = Finish(parts, offset, scene.Objects.Count, run, copies);
        prepared.SunkFromBed = !scene.Features.MeshFileInput;
        AttachCentredFrames(prepared, jobs, offset);

        prepared.Objects.Labels = ExcludeLabels.FromScene(scene);
        var multiBody = new Lazy<bool>[scene.Objects.Count];
        for (int o = 0; o < multiBody.Length; o++)
        {
            ModelObject mo = scene.Objects[o];
            multiBody[o] = new Lazy<bool>(() => Infill.SeparatedBodies.IsMultiBody(mo), System.Threading.LazyThreadSafetyMode.ExecutionAndPublication);
        }

        prepared.MultiBodyObject = o => o < 0 || o >= multiBody.Length || multiBody[o].Value;
        var paintedObjects = new HashSet<int>();
        foreach ((int o, int _, int _, ModelObject _, Instance _, Part part) in jobs)
        {
            if (part.Mesh.PaintColor is not null)
            {
                paintedObjects.Add(o);
            }
        }

        Dictionary<(int, int, int), (Part, Instance)>? paint = null;
        foreach ((int o, int i, int p, ModelObject _, Instance inst, Part part) in jobs)
        {
            if (paintedObjects.Contains(o))
            {
                (paint ??= [])[(o, i, p)] = (part, inst);
            }
        }

        prepared.PaintSources = paint;

        // 支撑、接缝、绒毛涂色：有任一非多色涂色的对象，其全部零件。
        var otherObjects = new HashSet<int>();
        foreach ((int o, int _, int _, ModelObject _, Instance _, Part part) in jobs)
        {
            if (part.Mesh.OtherPaint is { Count: > 0 })
            {
                otherObjects.Add(o);
            }
        }

        Dictionary<(int, int, int), (Part, Instance)>? other = null;
        foreach ((int o, int i, int p, ModelObject _, Instance inst, Part part) in jobs)
        {
            if (otherObjects.Contains(o))
            {
                (other ??= [])[(o, i, p)] = (part, inst);
            }
        }

        prepared.OtherPaintSources = other;

        if (scene.SourceFormat == SourceFormat.ThreeMf)
        {
            var all = new Dictionary<(int, int, int), (Part, Instance)>(jobs.Count);
            foreach ((int o, int i, int p, ModelObject _, Instance inst, Part part) in jobs)
            {
                all[(o, i, p)] = (part, inst);
            }

            prepared.PartSources = all;
        }

        if (earBounds is not null)
        {
            var ears = new Dictionary<(int, int), List<Brim.PaintedEar>>();
            foreach ((int o, BoundingBox3[] b) in earBounds)
            {
                if (Brim.PaintedBrimEars.Compute(scene.Objects[o], b, offset) is { } perInstance)
                {
                    for (int i = 0; i < perInstance.Length; i++)
                    {
                        ears[(o, i)] = perInstance[i];
                    }
                }
            }

            prepared.PaintedEars = ears;
        }

        return prepared;
    }

    /// <summary>P0 放置失败的前置条件错误（退出码 5）；STL 落床求 T 时同一口径。</summary>
    internal static PipelineFailureException PlacementFailure(PlacementError error, int vertex, int axis, int o, int i, int p, ModelObject obj, Part part)
    {
        string code = error switch
        {
            PlacementError.NonFinite => SliceErrorCode.PlacementNonFinite,
            PlacementError.Singular => SliceErrorCode.PlacementSingular,
            PlacementError.Range => SliceErrorCode.PlacementRange,
            _ => SliceErrorCode.PlacementSpan,
        };
        return new PipelineFailureException(
            Geo.GeoErrorCategory.Precondition,
            Messages.MessageTable.Text(
                code + ".placement",
                ("object", obj.Id),
                ("part", part.Id),
                ("instance", i.ToString(CultureInfo.InvariantCulture)),
                ("error", error.ToString()),
                ("vertex", vertex.ToString(CultureInfo.InvariantCulture)),
                ("axis", axis.ToString(CultureInfo.InvariantCulture))),
            new Pipeline.Warnings.WarningLocation(new ObjectIndex(o), new PartIndex(p), new InstanceIndex(i)));
    }

    /// <summary>任务跨度检查（与 <see cref="ScenePlacement.TryTranslate"/> 同一判据）；超限抛前置条件错误（5）。</summary>
    internal static void CheckSpan(BoundingBox3 box)
    {
        if (box.IsEmpty)
        {
            return;
        }

        OffsetResult r = Translation.ChooseOffset(box);
        if (!r.IsOk)
        {
            throw SpanFailure(r.RejectedAxis, r.RejectedSpan);
        }
    }

    // 缺 T 即 70：STL / OBJ / AMF 实例须带 T，除非调用方声明床形不合格而跳过；3MF 实例不得带 T。
    private static void CheckBedDrop(Scene scene, bool bedDropSkipped)
    {
        foreach (ModelObject obj in scene.Objects)
        {
            foreach (Instance inst in obj.Instances)
            {
                if (!scene.Features.MeshFileInput && inst.BedDropNm is not null)
                {
                    throw new PipelineFailureException("a 3MF instance carries a bed drop translation (S-MDL-001 3.2.6 item 7)");
                }

                if (scene.Features.MeshFileInput && inst.BedDropNm is null && !bedDropSkipped)
                {
                    throw new PipelineFailureException("STL / OBJ / AMF instance has no bed drop translation and the bed shape was not declared invalid (S-MDL-001 3.2.6)");
                }
            }
        }
    }

    private static void ApplyBedDrop(Point3[] vertices, Point3 t, string overflowMessage)
    {
        try
        {
            for (int v = 0; v < vertices.Length; v++)
            {
                Point3 a = vertices[v];
                vertices[v] = new Point3(checked(a.X + t.X), checked(a.Y + t.Y), checked(a.Z + t.Z));
            }
        }
        catch (OverflowException)
        {
            throw new PipelineFailureException(overflowMessage);
        }
    }

    /// <summary>从已放置的零件网格准备（测试与 S-MESH 验收；坐标为放置后、任务平移前）。</summary>
    public static PreparedScene FromParts(SliceScene scene, RunOptions run)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(run);
        BoundingBox3 box = BoundingBox3.Empty;
        foreach (ScenePart p in scene.Parts)
        {
            box = box.Union(p.Mesh.Bounds());
        }

        OffsetResult r = Translation.ChooseOffset(box);
        if (!r.IsOk)
        {
            throw SpanFailure(r.RejectedAxis, r.RejectedSpan);
        }

        var parts = new List<(ObjectIndex, InstanceIndex, PartIndex, string, string, ScenePartKind, bool, FilamentId?, Point3[], int[], int[], int[])>();
        int objectCount = 0;
        foreach (ScenePart p in scene.Parts)
        {
            Point3[] v = (Point3[])p.Mesh.VertexArray.Clone();
            Translation.Translate(v, r.Offset);
            parts.Add((p.ObjectIndex, p.InstanceIndex, p.PartIndex, p.ObjectName, p.PartName, p.Kind, true, p.Filament, v, p.Mesh.TriangleArray, p.Mesh.OrdinalArray, p.Mesh.OriginArray));
            objectCount = Math.Max(objectCount, p.ObjectIndex.Value + 1);
        }

        return Finish(parts, r.Offset, objectCount, run);
    }

    /// <summary>
    /// 零件类型映射。负体积的 `part@subtype` 字面值"待补充样例"；暂按 `negative_part`
    /// （与 `normal_part`、`modifier_part` 同一命名形式）与风格 B 的 `NegativeVolume` 识别。
    /// </summary>
    private static ScenePartKind KindOf(Part part) => part.Kind switch
    {
        PartKind.Printable => ScenePartKind.Printable,
        PartKind.Modifier => ScenePartKind.Modifier,
        PartKind.SupportBlocker => ScenePartKind.SupportBlocker,   // 不进可打印零件，P3 不切，只在 P6s 生成支撑时切
        PartKind.SupportEnforcer => ScenePartKind.SupportEnforcer,
        PartKind.NegativeVolume => ScenePartKind.NegativeVolume,
        PartKind.PreciseSeamCenter => ScenePartKind.PreciseSeamCenter, // 不进可打印零件，P3 不切，只在接缝放置时切
        PartKind.PreciseSeamLeft => ScenePartKind.PreciseSeamLeft,
        PartKind.PreciseSeamRight => ScenePartKind.PreciseSeamRight,
        PartKind.PreciseSeamEnforced => ScenePartKind.PreciseSeamEnforced,
        PartKind.PreciseSeamBlocked => ScenePartKind.PreciseSeamBlocked,
        PartKind.PreciseSeamNeutral => ScenePartKind.PreciseSeamNeutral,
        _ => part.KindText is "negative_part" or "NegativeVolume" ? ScenePartKind.NegativeVolume : ScenePartKind.Unknown,
    };

    private static void AttachCentredFrames(PreparedScene prepared, List<(int Obj, int Inst, int Part, ModelObject O, Instance I, Part P)> jobs, Point3 offset)
    {
        var centers = new Dictionary<(int, int), (long X, long Y, long SizeX, long SizeY)?>();
        for (int k = 0; k < jobs.Count; k++)
        {
            (int o, int i, int _, ModelObject obj, Instance inst, Part part) = jobs[k];
            PreparedPart pp = prepared.Parts[k];
            if (o < prepared.Objects.Objects.Length && i < prepared.Objects.Objects[o].Instances.Length && prepared.Objects.Objects[o].Instances[i] is { ModelRotation: null } rotated)
            {
                rotated.ModelRotation = (inst.Transform.M00, inst.Transform.M01);
            }
            if (o < prepared.Objects.Objects.Length && i < prepared.Objects.Objects[o].Instances.Length
                && prepared.Objects.Objects[o].Instances[i] is { OriginalCenterMm: null } info && inst.BedDropNm is null
                && CentredSliceFrame.InstanceCenterMm(obj, inst) is (double wx, double wy))
            {
                // EXCLUDE_OBJECT_DEFINE 的 CENTER（原版 translate_to_print_space：减去盘原点，即加本实例的盘原点平移）。
                double px = inst.PlateShiftNm is Point3 ps0 ? ps0.X * 0.000001 : 0, py = inst.PlateShiftNm is Point3 ps1 ? ps1.Y * 0.000001 : 0;
                info.OriginalCenterMm = (wx + px, wy + py);
            }

            if (inst.BedDropNm is not null || part.Mesh.NmPerUnit != 1_000_000 || pp.ObjectIndex.Value != o || pp.InstanceIndex.Value != i)
            {
                continue;
            }

            if (!centers.TryGetValue((o, i), out (long X, long Y, long SizeX, long SizeY)? c))
            {
                c = CentredSliceFrame.CenterOffset(obj, inst);
                centers[(o, i)] = c;
            }

            if (c is (long, long, long, long) center)
            {
                pp.Mesh.Frame = CentredSliceFrame.Build(obj, part, inst, center, pp.Mesh.VertexOrigins, CentredSliceFrame.TaskShift(inst, offset));
            }
        }
    }

    private static PreparedScene Finish(List<(ObjectIndex Obj, InstanceIndex Inst, PartIndex Part, string ObjName, string PartName, ScenePartKind Kind, bool Printable, FilamentId? Filament, Point3[] V, int[] T, int[] Ord, int[] Org)> parts, Point3 offset, int objectCount, RunOptions run, ObjectCopies? copies = null)
    {
        // 副本的网格取来源规范化结果的平移：副本从此是来源的精确整数平移（与自己放置的顶点差不超过 2 nm）。
        CopiedSlots<NormalizedMesh>? copied = null;
        if (copies is not null)
        {
            var indexOf = new Dictionary<(int, int, int), int>(parts.Count);
            for (int k = 0; k < parts.Count; k++)
            {
                indexOf.Add((parts[k].Obj.Value, parts[k].Inst.Value, parts[k].Part.Value), k);
            }

            copied = new CopiedSlots<NormalizedMesh>(
                k => copies.SourceOf(parts[k].Obj.Value, parts[k].Inst.Value) is { } s ? indexOf[(s.Obj, s.Inst, parts[k].Part.Value)] : -1,
                (k, mesh) =>
                {
                    CopySource s = copies.SourceOf(parts[k].Obj.Value, parts[k].Inst.Value)!.Value;
                    return mesh.Translated(s.Dx, s.Dy);
                });
        }

        UnitSlot<NormalizedMesh>[] norm = StageExecutor.RunParallel(SlicingStages.LoadStageId, "P0 normalize", parts.Count, static k => k, ctx =>
        {
            var p = parts[ctx.Index];
            return MeshNormalizer.Normalize(p.V, p.T, p.Ord, p.Org, ctx.Cancellation);
        }, run, copied);
        ThrowMinFailure(norm);

        var prepared = new PreparedPart[parts.Count];
        for (int k = 0; k < prepared.Length; k++)
        {
            var p = parts[k];
            prepared[k] = new PreparedPart(p.Obj, p.Inst, p.Part, p.ObjName, p.PartName, p.Kind, p.Printable, p.Filament, norm[k].Value!);
        }

        StableSort.Sort(prepared, Comparer<PreparedPart>.Create(static (a, b) =>
        {
            int c = a.ObjectIndex.CompareTo(b.ObjectIndex);
            if (c != 0)
            {
                return c;
            }

            c = a.InstanceIndex.CompareTo(b.InstanceIndex);
            return c != 0 ? c : a.PartIndex.CompareTo(b.PartIndex);
        }));
        return new PreparedScene(prepared, BuildObjectTable(prepared, objectCount, offset), offset) { Copies = copies };
    }

    // 对象表：每实例可打印零件的 XY 凸包与包围盒（任务坐标）；物体、实例须从 0 连续编号。
    private static ObjectTable BuildObjectTable(PreparedPart[] parts, int objectCount, Point3 offset)
    {
        var objects = new ObjectInfo[objectCount];
        int k = 0;
        for (int o = 0; o < objectCount; o++)
        {
            var instances = new List<ObjectInstanceInfo>();
            string name = string.Empty;
            long? firstHeight = null;
            while (k < parts.Length && parts[k].ObjectIndex.Value == o)
            {
                InstanceIndex inst = parts[k].InstanceIndex;
                if (inst.Value != instances.Count)
                {
                    throw new PipelineFailureException(Geo.GeoErrorCategory.Precondition, Messages.MessageTable.Text(SliceErrorCode.Input + ".instances", ("label", parts[k].Label)));
                }

                name = parts[k].ObjectName;
                bool printable = parts[k].InstancePrintable;
                var points = new List<Point2>();
                BoundingBox2 box = BoundingBox2.Empty;
                long zMin = long.MaxValue, zMax = long.MinValue;
                for (; k < parts.Length && parts[k].ObjectIndex.Value == o && parts[k].InstanceIndex == inst; k++)
                {
                    if (parts[k].Kind != ScenePartKind.Printable)
                    {
                        continue;
                    }

                    NormalizedMesh m = parts[k].Mesh;
                    foreach (int v in m.Triangles)
                    {
                        Point3 p3 = m.Vertices[v];
                        var q = new Point2(p3.X, p3.Y);
                        points.Add(q);
                        box = box.Include(q);
                        zMin = Math.Min(zMin, p3.Z);
                        zMax = Math.Max(zMax, p3.Z);
                    }
                }

                // 高度 = 可打印零件最高 z − z_b（打印坐标；P2 的超高校验）。
                // 负体积与修饰体不计入；实例没有可打印几何时为 null（P3 规划以 E-SLC-NO-PRINTABLE 报告）。
                // 3MF 沉入的实例 z_b = 床面，只计床面以上，全在床面以下为 0；层规划高度各实例共用第一个实例的（SlicingStages.PlanHeight）：
                // 无悬空实例时即原版"第一个实例的世界 max_z"；悬空实例我方落床，共用高度不截短落床后的实例。
                long? height = null, planHeight = null;
                long below = 0;
                if (zMax >= zMin)
                {
                    long zb = Math.Max(zMin, offset.Z);
                    below = zb - zMin;
                    height = Math.Max(0, zMax - zb);
                    firstHeight ??= height;
                    planHeight = firstHeight;
                }

                instances.Add(new ObjectInstanceInfo(inst, ConvexHull(points), box, height, printable) { BelowBedNm = below, PlanHeightNm = planHeight });
            }

            objects[o] = new ObjectInfo(new ObjectIndex(o), name, instances);
        }

        if (k != parts.Length)
        {
            throw new PipelineFailureException(Geo.GeoErrorCategory.Precondition, Messages.MessageTable.Text(SliceErrorCode.Input + ".objects"));
        }

        return new ObjectTable(objects, new TaskTranslation(offset.X, offset.Y, offset.Z));
    }

    /// <summary>XY 凸包（Andrew 单调链，精确 orient，严格凸，逆时针，起点为字典序最小顶点）。</summary>
    internal static Point2[] ConvexHull(List<Point2> points)
    {
        var pts = new List<Point2>(points);
        StableSort.Sort(pts);
        var unique = new List<Point2>(pts.Count);
        foreach (Point2 p in pts)
        {
            if (unique.Count == 0 || unique[^1] != p)
            {
                unique.Add(p);
            }
        }

        if (unique.Count < 3)
        {
            return [.. unique];
        }

        var hull = new List<Point2>(unique.Count * 2);
        foreach (Point2 p in unique)
        {
            while (hull.Count >= 2 && Predicates.Orient(hull[^2], hull[^1], p) <= 0)
            {
                hull.RemoveAt(hull.Count - 1);
            }

            hull.Add(p);
        }

        int lowerCount = hull.Count;
        for (int i = unique.Count - 2; i >= 0; i--)
        {
            Point2 p = unique[i];
            while (hull.Count > lowerCount && Predicates.Orient(hull[^2], hull[^1], p) <= 0)
            {
                hull.RemoveAt(hull.Count - 1);
            }

            hull.Add(p);
        }

        hull.RemoveAt(hull.Count - 1);
        return [.. hull];
    }

    private static PipelineFailureException SpanFailure(int axis, Int128 span) =>
        new(Geo.GeoErrorCategory.Precondition, Messages.MessageTable.Text(
            SliceErrorCode.PlacementSpan + ".task",
            ("axis", axis == 0 ? "x" : axis == 1 ? "y" : "z"),
            ("span", span.ToString(CultureInfo.InvariantCulture)),
            ("max", Translation.MaxSpan.ToString(CultureInfo.InvariantCulture))));

    internal static void ThrowMinFailure<T>(UnitSlot<T>[] slots)
        where T : class
    {
        FailureRecord? f = StageExecutor.MinFailure<T>(slots, null);
        if (f is not null)
        {
            throw new SliceStageException(f);
        }
    }
}

public sealed class SliceStageException : Exception
{
    public SliceStageException()
        : this("slice stage failed")
    {
    }

    public SliceStageException(string message)
        : base(message)
    {
        Failure = new FailureRecord(Geo.GeoErrorCategory.Internal, Messages.MessageTable.Text("E-INTERNAL.detail", ("detail", message)), 0, default);
    }

    public SliceStageException(string message, Exception innerException)
        : base(message, innerException)
    {
        Failure = new FailureRecord(Geo.GeoErrorCategory.Internal, Messages.MessageTable.Text("E-INTERNAL.detail", ("detail", message)), 0, default);
    }

    public SliceStageException(FailureRecord failure)
        : base((failure ?? throw new ArgumentNullException(nameof(failure))).Message)
    {
        Failure = failure;
    }

    public FailureRecord Failure { get; }
}
