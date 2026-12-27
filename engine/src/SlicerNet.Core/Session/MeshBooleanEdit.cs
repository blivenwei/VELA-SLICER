using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using SlicerNet.Core.Mesh;
using SlicerNet.Core.Mesh.Boolean;

namespace SlicerNet.Core.Session;

/// <summary>model-mesh-boolean 的一次请求（已过形状检查）。零件模式 <see cref="ObjectIndex"/> / <see cref="InstanceIndex"/> 为对象与所选实例、
/// <see cref="A"/> / <see cref="B"/> 为零件下标；对象模式二者为 −1、A / B 为对象下标。</summary>
public sealed record MeshBooleanRequest(string Operation, string Target, int ObjectIndex, int InstanceIndex, ImmutableArray<int> A, ImmutableArray<int> B,
    bool KeepOriginal, bool EntityOnly, bool KeepPaint, string OwnedPath);

/// <summary>
/// 布尔运算面板，照 Bambu Studio 的 <c>GLGizmoMeshBoolean.cpp</c>、<c>MeshBoolean.cpp</c> 的 mcut 退回路径与 <c>Model.cpp delete_volume</c>：
/// 零件模式取一个对象的若干零件，对象模式取若干整对象；
/// 运算体按"实体在前、再按零件 ID"稳定排序，体内依次 UNION，再按次序折叠 UNION / INTERSECTION；差集每个 A 零件分别减去全部 B 的并。
/// 本库的不同：保留绘制且参与者有涂色或料不同时拒绝（第一期）；切割对象、贴花对象拒绝；差集结果按源零件逐一对位；非实体零件按对象只挂一份。只建候选，不发布。
/// </summary>
public static class MeshBooleanEdit
{
    public const string Command = "model-mesh-boolean";

    public const string ProjectCommand = "project-mesh-boolean";

    public const string ShapeMessage =
        "model-mesh-boolean takes operation (union | intersection | difference), target (part | object), object, instance, a, b, keepOriginal, entityOnly, keepPaint and ownedPath.";

    public const string ProjectShapeMessage =
        "project-mesh-boolean takes operation (union | intersection | difference), target (part | object), objectId, instanceId, a, b, keepOriginal, entityOnly and keepPaint.";

    public const string PathMessage = "model-mesh-boolean requires a new absolute owned .3mf path.";

    public const string OutsideMessage = "Mesh Boolean target outside model";

    public const string ListMessage = "Mesh Boolean lists must not repeat an item or share one between A and B; union and intersection take list A only.";

    public const string PartModeMessage = "- Part mode: Please select one object with at least two meshes.";

    public const string ObjectModeMessage = "- Object mode: Please select at least two objects.";

    public const string CutMessage = "Cut objects cannot be used in a Boolean operation.";

    public const string UnavailableMessage = "Mesh booleans are not available in this engine yet";

    public const string LockedResultMessage = "Result enters a locked plate";

    // 原版提示文字。
    public const string CommonMessage = "Unable to perform boolean operation on selected parts.";

    public const string FailedMessage = "Operation Failed.";

    public const string MinVolumesUnion = "Union operation requires at least two volumes.";

    public const string MinVolumesIntersection = "Intersection operation requires at least two volumes.";

    public const string MinVolumesDifference = "Difference operation requires at least one volume in both A and B lists.";

    public const string MinObjectsIntersection = "Intersection operation requires at least two objects.";

    public const string OverlapMessage = "No overlapping region found. Boolean intersection failed.";

    public const string DefectMessage = "Unable to perform boolean operation on model meshes. You may fix the meshes and try again.";

    public const string DefectReason = "Reason: part \"{0}\" does not bound a volume.";

    /// <summary>本库第一期：保留绘制的重投影未做。</summary>
    public const string KeepPaintMessage = "Keeping painting through a Boolean operation is not available yet. Uncheck \"Keep all painting\" to run it without painting.";

    public const string BooleanSuffix = "_Boolean";

    public const int MaxItems = 4096;

    private const int MaxPayloadBytes = 1024 * 1024;

    private const string ExtruderKey = "extruder";

    private static readonly string[] Fields = ["operation", "target", "object", "instance", "a", "b", "keepOriginal", "entityOnly", "keepPaint", "ownedPath"];

    /// <summary>运算规格（下标形式）。</summary>
    internal sealed record Spec(string Operation, bool ObjectMode, int ObjectIndex, int InstanceIndex, IReadOnlyList<int> A, IReadOnlyList<int> B,
        bool KeepOriginal, bool EntityOnly, bool KeepPaint)
    {
        public bool Difference => Operation == "difference";
    }

    /// <summary>
    /// 施行的结果：候选；删掉的对象 ID；原地改动的对象 ID（零件模式不保留，否则 0）；新对象 ID（没有为 0，新对象在列表末尾）；
    /// 新对象各实例的来源（源对象 ID、源实例 ID，工程模式放盘用）。
    /// </summary>
    internal sealed record Built(DocumentState State, IReadOnlySet<ulong> Removed, ulong Modified, ulong Created, IReadOnlyList<(ulong Object, ulong Instance)> Origins);

    /// <summary>一个运算体零件：所在对象、实例、零件下标与世界矩阵（实例 × 零件）。</summary>
    private sealed record Operand(int Object, int Instance, int Volume, DocumentObject Owner, DocumentVolume V, Affine34 World);

    // ---- 模型模式 ----

    /// <summary>载荷恰为十个字段（见 <see cref="ShapeMessage"/>）；数组 0..4096 项、下标 ≥ 0；object / instance ≥ −1。</summary>
    public static MeshBooleanRequest? Parse(JsonElement payload, out string? error)
    {
        error = ShapeMessage;
        if (!InstanceSplitEdit.ExactFields(payload, Fields) || Encoding.UTF8.GetByteCount(payload.GetRawText()) > MaxPayloadBytes
            || !Text(payload, "operation", out string? operation) || operation is not ("union" or "intersection" or "difference")
            || !Text(payload, "target", out string? target) || target is not ("part" or "object")
            || !Int(payload.GetProperty("object"), -1, out int o) || !Int(payload.GetProperty("instance"), -1, out int i)
            || Indices(payload.GetProperty("a")) is not { } a || Indices(payload.GetProperty("b")) is not { } b
            || !Bool(payload, "keepOriginal", out bool keep) || !Bool(payload, "entityOnly", out bool entityOnly) || !Bool(payload, "keepPaint", out bool keepPaint)
            || payload.GetProperty("ownedPath") is not { ValueKind: JsonValueKind.String } owned)
        {
            return null;
        }

        string text = owned.GetString()!;
        error = PathMessage;
        if (string.IsNullOrWhiteSpace(text) || text.Length > 32768 || text.Contains('\0', StringComparison.Ordinal) || !Path.IsPathFullyQualified(text)
            || InstanceTransformEdit.CheckOwnedPath(text, out string? full) is not null)
        {
            return null;
        }

        error = null;
        return new MeshBooleanRequest(operation!, target!, o, i, a, b, keep, entityOnly, keepPaint, full!);
    }

    /// <summary>模型模式：盘成员按位置算；被删或被改的对象有实例在锁定盘上、或新对象落在锁定盘上时拒绝。</summary>
    public static SessionOutcome Apply(DocumentState current, MeshBooleanRequest r)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(r);
        var spec = new Spec(r.Operation, r.Target == "object", r.ObjectIndex, r.InstanceIndex, r.A, r.B, r.KeepOriginal, r.EntityOnly, r.KeepPaint);
        if (Build(current, spec, out Built? built) is { } refused)
        {
            return refused;
        }

        PlateLayout? layout = PlateLayout.TryCreate(current.Config, current.Plates.Length);
        int?[][] membership = InstanceTransformEdit.Membership(current.Objects, layout);
        for (int o = 0; o < current.Objects.Length; o++)
        {
            DocumentObject obj = current.Objects[o];
            if (!built!.Removed.Contains(obj.Id) && built.Modified != obj.Id)
            {
                continue;
            }

            for (int i = 0; i < obj.Instances.Length; i++)
            {
                if (InstanceTransformEdit.IsLocked(current, layout, membership[o][i]))
                {
                    return SessionOutcome.Fail("InvalidArgument", InstanceTransformEdit.LockedPlateMessage);
                }
            }
        }

        DocumentState candidate = built!.State;
        if (built.Created != 0)
        {
            int last = candidate.Objects.Length - 1;
            int?[][] after = InstanceTransformEdit.Membership(candidate.Objects, PlateLayout.TryCreate(candidate.Config, candidate.Plates.Length));
            for (int i = 0; i < candidate.Objects[last].Instances.Length; i++)
            {
                if (InstanceTransformEdit.IsLocked(candidate, layout, after[last][i]))
                {
                    return SessionOutcome.Fail("InvalidArgument", LockedResultMessage);
                }
            }
        }

        return SessionOutcome.Ok(candidate);
    }

    // ---- 工程模式 ----

    /// <summary>工程模式（<c>project-mesh-boolean</c>）：被删或被改的实例的盘取存储的成员表（须唯一），锁定时拒绝；新对象的每个实例放进它的来源实例所在的盘（锁定时拒绝）。零件模式 <paramref name="objectId"/>
    /// / <paramref name="instanceId"/> 为对象与所选实例、A / B 为零件 ID；对象模式二者为 0、A / B 为对象 ID。</summary>
    public static ProjectGeomOutcome Project(DocumentState state, ProjectFacts facts, JsonElement operation, JsonElement target, JsonElement objectId,
        JsonElement instanceId, JsonElement a, JsonElement b, JsonElement keepOriginal, JsonElement entityOnly, JsonElement keepPaint)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(facts);
        if (!facts.MembershipVerified || !facts.ConfigurationSupported)
        {
            return ProjectGeomOutcome.Fail("Unsupported", ProjectGeomEdit.Unsupported);
        }

        if (operation.ValueKind != JsonValueKind.String || operation.GetString() is not ("union" or "intersection" or "difference") || target.ValueKind != JsonValueKind.String
            || target.GetString() is not ("part" or "object") || !InstanceSplitEdit.UInt(objectId, out ulong oid) || !InstanceSplitEdit.UInt(instanceId, out ulong iid)
            || Ids(a) is not { } aIds || Ids(b) is not { } bIds
            || keepOriginal.ValueKind is not (JsonValueKind.True or JsonValueKind.False) || entityOnly.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || keepPaint.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            return ProjectGeomOutcome.Fail("InvalidArgument", ProjectShapeMessage);
        }

        bool objectMode = target.GetString() == "object";
        int o = -1, i = -1;
        List<int> aIdx, bIdx;
        if (objectMode)
        {
            if (oid != 0 || iid != 0)
            {
                return ProjectGeomOutcome.Fail("InvalidArgument", ProjectShapeMessage);
            }

            aIdx = [.. aIds.Select(id => InstanceSplitEdit.IndexOf(state, id))];
            bIdx = [.. bIds.Select(id => InstanceSplitEdit.IndexOf(state, id))];
        }
        else
        {
            o = InstanceSplitEdit.IndexOf(state, oid);
            i = o < 0 ? -1 : state.Objects[o].Instances.ToList().FindIndex(x => x.Id == iid);
            if (o < 0 || i < 0)
            {
                return ProjectGeomOutcome.Fail("InvalidArgument", ProjectGeomEdit.UnknownIdentity);
            }

            ImmutableArray<DocumentVolume> volumes = state.Objects[o].Volumes;
            aIdx = [.. aIds.Select(id => volumes.ToList().FindIndex(v => v.Id == id))];
            bIdx = [.. bIds.Select(id => volumes.ToList().FindIndex(v => v.Id == id))];
        }

        if (aIdx.Contains(-1) || bIdx.Contains(-1))
        {
            return ProjectGeomOutcome.Fail("InvalidArgument", ProjectGeomEdit.UnknownIdentity);
        }

        var spec = new Spec(operation.GetString()!, objectMode, o, i, aIdx, bIdx, keepOriginal.GetBoolean(), entityOnly.GetBoolean(), keepPaint.GetBoolean());
        if (Build(state, spec, out Built? built) is { } refused)
        {
            return ProjectGeomOutcome.Fail(refused);
        }

        foreach (DocumentObject obj in state.Objects)
        {
            if (!built!.Removed.Contains(obj.Id) && built.Modified != obj.Id)
            {
                continue;
            }

            foreach (DocumentInstance inst in obj.Instances)
            {
                if (ProjectGeomEdit.EditRefusal(state, obj.Id, inst.Id) is { } blocked)
                {
                    return ProjectGeomOutcome.Fail("InvalidArgument", blocked);
                }
            }
        }

        DocumentState candidate = built!.State;
        var additions = new List<(ulong Plate, (ulong, ulong) Member)>();
        if (built.Created != 0)
        {
            DocumentObject created = candidate.Objects[^1];
            for (int k = 0; k < created.Instances.Length; k++)
            {
                (ulong so, ulong si) = built.Origins[k];
                DocumentPlate? destination = ProjectGeomEdit.StoredPlate(state, so, si, out string? destinationError).Plate;
                if (destinationError is not null)
                {
                    return ProjectGeomOutcome.Fail("InvalidArgument", destinationError);
                }

                destination ??= ProjectGeomEdit.PlateAt(state, created, created.Instances[k]);
                if (destination is null)
                {
                    continue; // 来源与结果都不在任何盘上（D-MPL-005）
                }

                if (destination.Locked)
                {
                    return ProjectGeomOutcome.Fail("InvalidArgument", LockedResultMessage);
                }

                additions.Add((destination.EntityId, (created.Id, created.Instances[k].Id)));
            }
        }

        ImmutableArray<DocumentPlate>.Builder plates = candidate.Plates.ToBuilder();
        for (int k = 0; k < plates.Count; k++)
        {
            var members = ImmutableArray.CreateBuilder<(ulong, ulong)>();
            foreach ((ulong, ulong) m in plates[k].Members ?? [])
            {
                if (!built.Removed.Contains(m.Item1))
                {
                    members.Add(m);
                }
            }

            foreach ((ulong plate, (ulong, ulong) member) in additions)
            {
                if (plate == plates[k].EntityId)
                {
                    members.Add(member);
                }
            }

            plates[k] = plates[k] with { Members = members.ToImmutable() };
        }

        candidate = candidate with { Plates = plates.ToImmutable() };
        return ProjectGeomEdit.ValidatePlates(candidate, facts, "ConfigurationInvalid") is { } invalid ? invalid : ProjectGeomOutcome.Ok(candidate);
    }

    // ---------------------------------------------------------------- 施行

    /// <summary>前提 → 收运算体 → 数量 → 网格缺陷 → 保留绘制（第一期）→ 运算 → 写回。</summary>
    internal static SessionOutcome? Build(DocumentState current, Spec spec, out Built? built)
    {
        built = null;
        if (Prerequisites(current, spec) is { } refused)
        {
            return refused;
        }

        List<Operand> a = Collect(current, spec, spec.A);
        List<Operand> b = Collect(current, spec, spec.B);
        if (CountError(spec, a, b) is { } count)
        {
            return SessionOutcome.Fail("InvalidArgument", count);
        }

        // 有开放边或非流形边的运算体不做（只报第一个）。
        var checkedIds = new HashSet<ulong>();
        foreach (Operand x in a.Concat(b))
        {
            if (!checkedIds.Add(x.V.Id))
            {
                continue;
            }

            (long boundary, _, long nonManifold) = MeshStats.CountEdges(x.V.Mesh.Triangles);
            if (boundary != 0 || nonManifold != 0)
            {
                return SessionOutcome.Fail("InvalidArgument", DefectMessage + " " + DefectReason.Replace("{0}", x.V.Name, StringComparison.Ordinal));
            }
        }

        // 第一期：原版在这里把 A 组的涂色与料号重投影到结果上；未做时拒绝，不静默丢掉。
        if (spec.KeepPaint && (a.Any(x => GeometryToolsEdit.IsPainted(x.V)) || a.Select(x => Extruder(x.Owner, x.V)).Distinct().Count() > 1))
        {
            return SessionOutcome.Fail("Unsupported", KeepPaintMessage);
        }

        if (!McutBoolean.Available)
        {
            return SessionOutcome.Fail("Unsupported", UnavailableMessage);
        }

        List<(float[] Vertices, int[] Triangles, Operand Source)> results;
        try
        {
            results = Compute(spec, a, b);
        }
        catch (InvalidOperationException e)
        {
            return SessionOutcome.Fail("ImportFailed", e.Message);
        }

        ulong next = current.NextId;
        try
        {
            built = spec.ObjectMode ? WriteObjectMode(current, spec, a, b, results, ref next)
                : spec.KeepOriginal ? WriteKeptPart(current, spec, results, ref next)
                : WritePartInPlace(current, spec, a, b, results, ref next);
        }
        catch (InvalidOperationException e)
        {
            return SessionOutcome.Fail("ImportFailed", e.Message);
        }

        return null;
    }

    /// <summary>下标、列表形状、对象数与零件数、贴花与切割对象。</summary>
    private static SessionOutcome? Prerequisites(DocumentState s, Spec spec)
    {
        if (spec.A.Count > MaxItems || spec.B.Count > MaxItems || spec.A.Concat(spec.B).Distinct().Count() != spec.A.Count + spec.B.Count
            || (!spec.Difference && spec.B.Count != 0))
        {
            return SessionOutcome.Fail("InvalidArgument", ListMessage);
        }

        List<int> objects;
        if (spec.ObjectMode)
        {
            if (spec.ObjectIndex != -1 || spec.InstanceIndex != -1 || spec.A.Concat(spec.B).Any(o => o < 0 || o >= s.Objects.Length))
            {
                return SessionOutcome.Fail("InvalidArgument", OutsideMessage);
            }

            objects = [.. spec.A.Concat(spec.B)];
            if (objects.Count < 2)
            {
                return SessionOutcome.Fail("InvalidArgument", ObjectModeMessage.TrimStart('-', ' '));
            }
        }
        else
        {
            if (spec.ObjectIndex < 0 || spec.ObjectIndex >= s.Objects.Length || spec.InstanceIndex < 0 || spec.InstanceIndex >= s.Objects[spec.ObjectIndex].Instances.Length
                || spec.A.Concat(spec.B).Any(v => v < 0 || v >= s.Objects[spec.ObjectIndex].Volumes.Length))
            {
                return SessionOutcome.Fail("InvalidArgument", OutsideMessage);
            }

            if (s.Objects[spec.ObjectIndex].Volumes.Length < 2)
            {
                return SessionOutcome.Fail("InvalidArgument", PartModeMessage.TrimStart('-', ' '));
            }

            objects = [spec.ObjectIndex];
        }

        foreach (int o in objects)
        {
            DocumentObject obj = s.Objects[o];
            if (DecalGuards.RefuseStructural(obj) is { } decals)
            {
                return decals;
            }

            if (CutInfo.Of(s, obj, out bool unreadable) is not null)
            {
                return SessionOutcome.Fail("InvalidArgument", CutMessage);
            }

            if (unreadable)
            {
                return SessionOutcome.Fail("IoError", CutInfo.UnreadableMessage);
            }
        }

        return null;
    }

    /// <summary>原版 <c>collect_operands</c> 与排序：零件模式取所选实例下的这些零件；对象模式取这些对象各实例的全部零件。空网格不收；仅实体时只收实体零件。按"实体在前、再按零件 ID"稳定排序。</summary>
    private static List<Operand> Collect(DocumentState s, Spec spec, IReadOnlyList<int> list)
    {
        var result = new List<Operand>();
        void Add(int o, int i, int v)
        {
            DocumentObject obj = s.Objects[o];
            DocumentVolume vol = obj.Volumes[v];
            if (vol.Mesh.TriangleCount == 0 || vol.Mesh.VertexCount == 0 || (spec.EntityOnly && vol.Type != DocumentVolumeType.ModelPart))
            {
                return;
            }

            result.Add(new Operand(o, i, v, obj, vol, obj.Instances[i].Transform.Then(vol.Transform)));
        }

        if (spec.ObjectMode)
        {
            foreach (int o in list)
            {
                for (int i = 0; i < s.Objects[o].Instances.Length; i++)
                {
                    for (int v = 0; v < s.Objects[o].Volumes.Length; v++)
                    {
                        Add(o, i, v);
                    }
                }
            }
        }
        else
        {
            foreach (int v in list)
            {
                Add(spec.ObjectIndex, spec.InstanceIndex, v);
            }
        }

        return [.. result.Select((x, k) => (x, k)).OrderBy(t => t.x.V.Type == DocumentVolumeType.ModelPart ? 0 : 1).ThenBy(t => t.x.V.Id).ThenBy(t => t.k).Select(t => t.x)];
    }

    private static string? CountError(Spec spec, List<Operand> a, List<Operand> b)
    {
        if (spec.Difference)
        {
            return a.Count == 0 || b.Count == 0 ? MinVolumesDifference : null;
        }

        if (a.Count < 2)
        {
            return spec.Operation == "union" ? MinVolumesUnion : MinVolumesIntersection;
        }

        return spec.Operation == "intersection" && spec.ObjectMode && a.All(x => x.Object == a[0].Object) ? MinObjectsIntersection : null;
    }

    /// <summary>原版 <c>ModelVolume::extruder_id</c>：零件自己的 <c>extruder</c>，没有（或 0）时取对象的。</summary>
    private static int Extruder(DocumentObject o, DocumentVolume v)
    {
        int own = SessionLookup.OwnInt(v.Config, ExtruderKey);
        return own > 0 ? own : SessionLookup.OwnInt(o.Config, ExtruderKey);
    }

    // ---------------------------------------------------------------- 运算

    /// <summary>并 / 交：各运算体依次 UNION 再按次序折叠，得一个结果，源为 A 第一个零件。差集：每个 A 零件分别减去全部 B 的并（零件模式按三角形数从小到大），空结果略去，全部为空时失败。</summary>
    private static List<(float[] Vertices, int[] Triangles, Operand Source)> Compute(Spec spec, List<Operand> a, List<Operand> b)
    {
        var results = new List<(float[], int[], Operand)>();
        if (!spec.Difference)
        {
            var operands = new List<List<(float[], int[])>>();
            if (spec.ObjectMode)
            {
                var byObject = new Dictionary<int, int>();
                foreach (Operand x in a)
                {
                    if (!byObject.TryGetValue(x.Object, out int k))
                    {
                        byObject[x.Object] = k = operands.Count;
                        operands.Add([]);
                    }

                    operands[k].Add(World(x));
                }
            }
            else
            {
                operands.AddRange(a.Select(x => new List<(float[], int[])> { World(x) }));
            }

            string op = spec.Operation == "union" ? "UNION" : "INTERSECTION";
            if (Fold(operands, op) is not { } mesh)
            {
                // 原版缺省后端（OpenMeshCraft）交集为空时报"未找到重叠区域"，其余失败报"操作失败"。
                throw new InvalidOperationException(spec.Operation == "intersection" ? OverlapMessage : FailedMessage);
            }

            results.Add((mesh.Vertices, mesh.Triangles, a[0]));
            return results;
        }

        List<(float[], int[])> allB = [.. b.Select(World)];
        IEnumerable<Operand> order = spec.ObjectMode ? a : a.Select((x, k) => (x, k)).OrderBy(t => t.x.V.Mesh.TriangleCount).ThenBy(t => t.k).Select(t => t.x);
        foreach (Operand x in order)
        {
            if (Fold([[World(x)], allB], "A_NOT_B") is { } mesh)
            {
                results.Add((mesh.Vertices, mesh.Triangles, x));
            }
        }

        if (results.Count == 0)
        {
            throw new InvalidOperationException(FailedMessage);
        }

        return results;
    }

    /// <summary>每个运算体先依次 UNION，再把运算体按次序做 <paramref name="op"/>；任一步为空即无结果。结果去掉退化面、压缩顶点。</summary>
    private static (float[] Vertices, int[] Triangles)? Fold(List<List<(float[] Vertices, int[] Triangles)>> operands, string op)
    {
        var merged = new List<(float[] Vertices, int[] Triangles)>();
        foreach (List<(float[] Vertices, int[] Triangles)> operand in operands)
        {
            if (operand.Count == 0)
            {
                continue;
            }

            (float[] Vertices, int[] Triangles)? acc = operand[0];
            for (int i = 1; acc is not null && i < operand.Count; i++)
            {
                acc = Step(acc.Value, operand[i], "UNION");
            }

            if (acc is null)
            {
                return null;
            }

            merged.Add(acc.Value);
        }

        if (merged.Count == 0)
        {
            return null;
        }

        (float[] Vertices, int[] Triangles)? result = merged[0];
        for (int i = 1; result is not null && i < merged.Count; i++)
        {
            result = Step(result.Value, merged[i], op);
        }

        if (result is not { } r || r.Triangles.Length == 0)
        {
            return null;
        }

        return Clean(r.Vertices, r.Triangles);
    }

    private static (float[] Vertices, int[] Triangles)? Step((float[] Vertices, int[] Triangles) acc, (float[] Vertices, int[] Triangles) next, string op)
    {
        List<(float[] Vertices, int[] Triangles)> r = McutBoolean.MakeBoolean(acc.Vertices, acc.Triangles, next.Vertices, next.Triangles, op);
        return r.Count == 0 ? null : r[0];
    }

    /// <summary>原版 <c>its_remove_degenerate_faces</c>（两下标相同的面）与 <c>its_compactify_vertices</c>。</summary>
    internal static (float[] Vertices, int[] Triangles) Clean(float[] v, int[] t)
    {
        var faces = new List<int>(t.Length);
        for (int k = 0; k + 2 < t.Length; k += 3)
        {
            if (t[k] != t[k + 1] && t[k] != t[k + 2] && t[k + 1] != t[k + 2])
            {
                faces.Add(t[k]);
                faces.Add(t[k + 1]);
                faces.Add(t[k + 2]);
            }
        }

        int n = v.Length / 3;
        var map = new int[n];
        foreach (int f in faces)
        {
            map[f] = 1;
        }

        int last = 0;
        var verts = new List<float>(v.Length);
        for (int i = 0; i < n; i++)
        {
            if (map[i] != 0)
            {
                verts.Add(v[3 * i]);
                verts.Add(v[(3 * i) + 1]);
                verts.Add(v[(3 * i) + 2]);
                map[i] = last++;
            }
        }

        int[] tris = [.. faces.Select(f => map[f])];
        return ([.. verts], tris);
    }

    /// <summary>原版 <c>TriangleMesh::transform(t, fix_left_handed = true)</c>：顶点按 double 施加变换后截为 float，行列式为负时翻转三角形（交换第 2、3 个下标）。</summary>
    internal static (float[] Vertices, int[] Triangles) Transform(float[] v, int[] t, Affine34 m)
    {
        float[] verts = GeometryToolsEdit.Transformed(v, m);
        if (Determinant(m) >= 0)
        {
            return (verts, t);
        }

        var flipped = new int[t.Length];
        for (int k = 0; k + 2 < t.Length; k += 3)
        {
            flipped[k] = t[k];
            flipped[k + 1] = t[k + 2];
            flipped[k + 2] = t[k + 1];
        }

        return (verts, flipped);
    }

    internal static double Determinant(Affine34 m) =>
        (m.A00 * ((m.A11 * m.A22) - (m.A12 * m.A21))) - (m.A01 * ((m.A10 * m.A22) - (m.A12 * m.A20))) + (m.A02 * ((m.A10 * m.A21) - (m.A11 * m.A20)));

    private static (float[] Vertices, int[] Triangles) World(Operand x) => Transform(GeometryToolsEdit.Floats(x.V.Mesh), x.V.Mesh.Triangles, x.World);

    // ---------------------------------------------------------------- 写回

    /// <summary><c>create_result_volume</c>：网格 = <paramref name="frame"/>⁻¹ × 世界网格；实体零件；名字 = 源名 + "_Boolean"；变换 = 源零件变换；
    /// <paramref name="copyConfig"/> 时带源零件配置。来源清空、无涂色、无文字元数据。结果须非空、封闭、顶点有限。</summary>
    private static DocumentVolume ResultVolume(DocumentVolume source, (float[] Vertices, int[] Triangles) world, Affine34 frame, bool copyConfig, ref ulong next)
    {
        (float[] verts, int[] tris) = Transform(world.Vertices, world.Triangles, GeometryToolsEdit.Inverse(frame));
        return NewVolume(next++, source.Name + BooleanSuffix, DocumentVolumeType.ModelPart, verts, tris, source.Transform,
            copyConfig ? source.Config : DocumentState.EmptySettings, copyConfig ? source.Exact : DocumentState.EmptySettings);
    }

    private static DocumentVolume NewVolume(ulong id, string name, DocumentVolumeType type, float[] verts, int[] tris, Affine34 transform,
        ImmutableSortedDictionary<string, string> config, ImmutableSortedDictionary<string, string> exact)
    {
        if (tris.Length == 0 || MeshSplit.OpenEdges(verts.Length / 3, tris) != 0)
        {
            throw new InvalidOperationException("Operation produced an empty or open mesh; original kept");
        }

        var coords = new double[verts.Length];
        for (int k = 0; k < verts.Length; k++)
        {
            if (!float.IsFinite(verts[k]))
            {
                throw new InvalidOperationException("Operation produced invalid vertices");
            }

            coords[k] = verts[k];
        }

        return new DocumentVolume(id, name, type, new DocumentMesh(coords, tris), transform, config, []) { Exact = exact, SourceCleared = true };
    }

    /// <summary>零件模式、不保留：结果零件追加到对象，源零件删去，再删其余（差集删 B，并 / 交删 A 第 2 个起；仅实体时不删非实体源）；照 <c>delete_volume</c> 只剩一个零件时把它的变换并进各实例、零件变换归一、换新 ID；按类型重排；
    /// 落床。</summary>
    private static Built WritePartInPlace(DocumentState s, Spec spec, List<Operand> a, List<Operand> b, List<(float[] Vertices, int[] Triangles, Operand Source)> results, ref ulong next)
    {
        DocumentObject o = s.Objects[spec.ObjectIndex];
        var volumes = new List<DocumentVolume>(o.Volumes);
        var gone = new HashSet<ulong>();
        foreach ((float[] verts, int[] tris, Operand src) in results)
        {
            volumes.Add(ResultVolume(src.V, (verts, tris), src.World, copyConfig: true, ref next));
            if (!(spec.EntityOnly && src.V.Type != DocumentVolumeType.ModelPart))
            {
                gone.Add(src.V.Id);
            }
        }

        IEnumerable<Operand> others = spec.Difference ? b : a.Skip(1);
        foreach (Operand x in others)
        {
            if (!(spec.EntityOnly && x.V.Type != DocumentVolumeType.ModelPart))
            {
                gone.Add(x.V.Id);
            }
        }

        int before = volumes.Count;
        volumes.RemoveAll(v => gone.Contains(v.Id));
        ImmutableArray<DocumentInstance> instances = o.Instances;
        if (volumes.Count == 1 && volumes.Count < before)
        {
            DocumentVolume only = volumes[0];
            instances = [.. instances.Select(i => i with { Transform = i.Transform.Then(only.Transform) })];
            volumes[0] = only with { Transform = Affine34.Identity, Id = next++ };
        }

        DecalDerivation.SortVolumes(volumes);
        DocumentObject obj = VolumeReloadEdit.EnsureOnBed(o with { Volumes = [.. volumes], Instances = instances });
        return new Built(s with { Objects = s.Objects.SetItem(spec.ObjectIndex, obj), NextId = next }, new HashSet<ulong>(), o.Id, 0, []);
    }

    /// <summary>零件模式、保留原模型：新对象"原对象名_Boolean"，复制原对象配置与全部实例，结果零件按所选实例的世界矩阵放并带源零件配置；原对象不动；落床；新对象在列表末尾。</summary>
    private static Built WriteKeptPart(DocumentState s, Spec spec, List<(float[] Vertices, int[] Triangles, Operand Source)> results, ref ulong next)
    {
        DocumentObject o = s.Objects[spec.ObjectIndex];
        var volumes = new List<DocumentVolume>();
        foreach ((float[] verts, int[] tris, Operand src) in results)
        {
            volumes.Add(ResultVolume(src.V, (verts, tris), src.World, copyConfig: true, ref next));
        }

        var instances = new List<DocumentInstance>();
        var origins = new List<(ulong, ulong)>();
        foreach (DocumentInstance inst in o.Instances)
        {
            ulong id = next++;
            instances.Add(new DocumentInstance(id, inst.Transform, inst.Printable, inst.AutoDrop) { LoadedId = id });
            origins.Add((o.Id, inst.Id));
        }

        DecalDerivation.SortVolumes(volumes);
        var created = new DocumentObject(next++, o.Name + BooleanSuffix, o.Config, [], [.. volumes], [.. instances]) { Exact = o.Exact };
        created = AssemblePose.Initialize(VolumeReloadEdit.EnsureOnBed(created));
        return new Built(s with { Objects = s.Objects.Add(created), NextId = next }, new HashSet<ulong>(), 0, created.Id, origins);
    }

    /// <summary>对象模式：新对象"第一个 A 对象名_Boolean"，复制该对象配置与第 1 个实例；结果零件按"新实例 × 源零件"放；仅实体时挂非实体零件（本库每个对象只挂一份）；不保留时删 A 组对象（差集再删 B 组）；落床；新对象在列表末尾。
    /// </summary>
    private static Built WriteObjectMode(DocumentState s, Spec spec, List<Operand> a, List<Operand> b, List<(float[] Vertices, int[] Triangles, Operand Source)> results, ref ulong next)
    {
        DocumentObject first = a[0].Owner;
        DocumentInstance firstInstance = first.Instances[0];
        var volumes = new List<DocumentVolume>();
        foreach ((float[] verts, int[] tris, Operand src) in results)
        {
            Affine34 frame = firstInstance.Transform.Then(src.V.Transform);
            volumes.Add(ResultVolume(src.V, (verts, tris), frame, copyConfig: src.V.Type != DocumentVolumeType.ModelPart, ref next));
        }

        if (spec.EntityOnly && (spec.Difference || !spec.KeepOriginal))
        {
            foreach (int oi in spec.A.Distinct())
            {
                DocumentObject owner = s.Objects[oi];
                if (owner.Instances.IsDefaultOrEmpty)
                {
                    continue;
                }

                Affine34 sourceInstance = owner.Instances[0].Transform;
                foreach (DocumentVolume v in owner.Volumes.Where(v => v.Type != DocumentVolumeType.ModelPart && v.Mesh.TriangleCount != 0))
                {
                    // pre = vol⁻¹ · tgt⁻¹ · src · vol，网格按 pre 烘焙（fix_left_handed），零件变换照旧。
                    Affine34 pre = GeometryToolsEdit.Inverse(v.Transform).Then(GeometryToolsEdit.Inverse(firstInstance.Transform)).Then(sourceInstance).Then(v.Transform);
                    (float[] verts, int[] tris) = Transform(GeometryToolsEdit.Floats(v.Mesh), v.Mesh.Triangles, pre);
                    volumes.Add(NewVolume(next++, v.Name, v.Type, verts, tris, v.Transform, v.Config, v.Exact));
                }
            }
        }

        DecalDerivation.SortVolumes(volumes);
        ulong instanceId = next++;
        var created = new DocumentObject(next++, first.Name + BooleanSuffix, first.Config, [], [.. volumes],
            [new DocumentInstance(instanceId, firstInstance.Transform, firstInstance.Printable, firstInstance.AutoDrop) { LoadedId = instanceId }]) { Exact = first.Exact };
        created = AssemblePose.Initialize(VolumeReloadEdit.EnsureOnBed(created));

        var removed = new HashSet<ulong>();
        if (!spec.KeepOriginal)
        {
            foreach (int oi in spec.Difference ? spec.A.Concat(spec.B) : spec.A)
            {
                removed.Add(s.Objects[oi].Id);
            }
        }

        ImmutableArray<DocumentObject> objects = [.. s.Objects.Where(x => !removed.Contains(x.Id)), created];
        return new Built(s with { Objects = objects, NextId = next }, removed, 0, created.Id, [(first.Id, firstInstance.Id)]);
    }

    // ---- 小工具 ----

    private static bool Text(JsonElement payload, string key, out string? value)
    {
        JsonElement v = payload.GetProperty(key);
        value = v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        return value is not null;
    }

    private static bool Bool(JsonElement payload, string key, out bool value)
    {
        JsonElement v = payload.GetProperty(key);
        value = v.ValueKind == JsonValueKind.True;
        return v.ValueKind is JsonValueKind.True or JsonValueKind.False;
    }

    private static bool Int(JsonElement v, int min, out int n)
    {
        n = 0;
        return v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out n) && n >= min;
    }

    private static ImmutableArray<int>? Indices(JsonElement list)
    {
        if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() > MaxItems)
        {
            return null;
        }

        var b = ImmutableArray.CreateBuilder<int>(list.GetArrayLength());
        foreach (JsonElement e in list.EnumerateArray())
        {
            if (!Int(e, 0, out int n))
            {
                return null;
            }

            b.Add(n);
        }

        return b.MoveToImmutable();
    }

    private static List<ulong>? Ids(JsonElement list)
    {
        if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() > MaxItems)
        {
            return null;
        }

        var ids = new List<ulong>(list.GetArrayLength());
        foreach (JsonElement e in list.EnumerateArray())
        {
            if (!InstanceSplitEdit.UInt(e, out ulong id) || id == 0)
            {
                return null;
            }

            ids.Add(id);
        }

        return ids;
    }
}
