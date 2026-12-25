using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using SlicerNet.Core.Mesh;

namespace SlicerNet.Core.Session;

/// <summary>
/// 一次工程几何编辑的结果：失败时 <see cref="Code"/> / <see cref="Message"/>；成功时待提交的状态、换新的工程事实（不变为 null）与工作流报告（只有 project-append /
/// project-arrange 有；<c>revision</c> 已写成提交后的修订号）。
/// </summary>
public sealed record ProjectGeomOutcome(string Code, string? Message, DocumentState? State = null, ProjectFacts? Facts = null, string? WorkflowReport = null)
{
    public bool Succeeded => Code == SessionOutcome.Success;

    internal static ProjectGeomOutcome Fail(string code, string? message) => new(code, message);

    internal static ProjectGeomOutcome Fail(SessionOutcome failed) => new(failed.ErrorCode, failed.Message);

    internal static ProjectGeomOutcome Ok(DocumentState state, ProjectFacts? facts = null, string? report = null) => new(SessionOutcome.Success, null, state, facts, report);
}

/// <summary>
/// 工程模式的几何编辑：project-transforms、project-cut、project-geometry-tools、layer-height-project。照原生〔RC2 project_cut.inc、
/// project_geometry_tools.inc、project_layer_tools.inc〕：目标按实体 ID 找，成员关系取存储的盘成员表（唯一），所在盘锁定时拒绝；几何本身复用模型模式的内核（
/// <see cref="InstanceTransformEdit"/>、<see cref="CutModelEdit"/>、<see cref="GeometryToolsEdit"/>、<see cref="LayerHeightEdit"/>）。
/// 只建候选，由调用方按修订号提交。各判定的次序与文字照原生入口。
/// </summary>
public static class ProjectGeomEdit
{
    /// <summary>原生 transforms 请求的字节上限。</summary>
    public const int MaxTransformBytes = 1024 * 1024;

    public const int MaxTransforms = 4096;

    internal const string Unsupported = "Project membership or configuration reconstruction unsupported";
    internal const string UnknownIdentity = "Unknown project object or instance identity";
    internal const string EnteredLocked = "Edited result would enter a locked plate";

    // ---- project-transforms ----

    /// <summary>
    /// project-transforms：<paramref name="transforms"/> 为 <c>{instances, volumes?, drop}</c>。实例与部件换成新矩阵后只对受影响的实例落床（部件编辑波及该对象全部实例）；
    /// 受影响的实例按位置重新归盘（D-MPL-004，照原版 <c>PartPlateList::notify_instance_update</c>）：仍与原盘相交的留在原盘，否则移到第一块相交的盘，都不相交时留在原盘（K-MPL-11）。
    /// 所在盘锁定的实例不得编辑，换盘不得进入锁定盘（本库沿用的盘锁规则）。
    /// </summary>
    public static ProjectGeomOutcome Transforms(DocumentState state, ProjectFacts facts, JsonElement transforms)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(facts);
        if (!facts.MembershipVerified || !facts.ConfigurationSupported)
        {
            return ProjectGeomOutcome.Fail("Unsupported", Unsupported);
        }

        if (Encoding.UTF8.GetByteCount(transforms.GetRawText()) > MaxTransformBytes)
        {
            return Invalid("Transform request must be bounded UTF-8 JSON");
        }

        if (transforms.ValueKind != JsonValueKind.Object || !transforms.TryGetProperty("instances", out JsonElement list))
        {
            return Invalid("Transform request requires instances");
        }

        string drop = "rotate";
        JsonElement parts = default;
        bool assemble = false;
        foreach (JsonProperty p in transforms.EnumerateObject())
        {
            switch (p.Name)
            {
                case "instances":
                    break;
                case "assemble":
                    // 装配视图：只改装配矩阵。
                    if (p.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    {
                        return Invalid("Unknown project transform field");
                    }

                    assemble = p.Value.ValueKind == JsonValueKind.True;
                    break;
                case "volumes":
                    parts = p.Value;
                    break;
                case "drop":
                    // nlohmann value("drop", "rotate")：不是字符串时抛 type_error（原生回 ModelError）；应用 Worker 已挡住，这里按无效处理。
                    drop = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString()! : string.Empty;
                    break;
                default:
                    return Invalid("Unknown project transform field");
            }
        }

        if (drop is not ("rotate" or "move" or "none"))
        {
            return Invalid("Invalid project transform drop mode");
        }

        int partCount = parts.ValueKind == JsonValueKind.Array ? parts.GetArrayLength() : 0;
        if (list.ValueKind != JsonValueKind.Array || (parts.ValueKind != JsonValueKind.Undefined && parts.ValueKind != JsonValueKind.Array)
            || list.GetArrayLength() + partCount is < 1 or > MaxTransforms)
        {
            return Invalid("Project transforms require 1..4096 distinct instance or part entries");
        }

        var instances = new List<InstanceTransformEdit.Edit>();
        var volumes = new List<InstanceTransformEdit.Edit>();
        var seen = new HashSet<(int, int)>();
        var seenParts = new HashSet<(int, int)>();
        var affected = new SortedSet<(int Object, int Instance)>();
        var instanceObjects = new HashSet<int>();
        foreach (JsonElement item in list.EnumerateArray())
        {
            if (!Entry(item, "instanceId", out ulong objectId, out ulong instanceId, out JsonElement matrix))
            {
                return Invalid("Each instance requires objectId, instanceId and transform");
            }

            if (Locate(state, objectId, instanceId) is not { } target)
            {
                return Invalid(UnknownIdentity);
            }

            if (!seen.Add(target))
            {
                return Invalid("Duplicate project instance transform");
            }

            // 不在任何盘上的实例（盘外）照原版可以移动；成员表有歧义时拒绝。
            DocumentPlate? plate = StoredPlate(state, objectId, instanceId, out string? memberError).Plate;
            if (memberError is not null)
            {
                return Invalid(memberError);
            }

            if (plate is { Locked: true } && !assemble)
            {
                return Invalid(InstanceTransformEdit.LockedPlateMessage);
            }

            if (Matrix(matrix, out Affine34 m) is { } matrixError)
            {
                return Invalid(matrixError);
            }

            instances.Add(new InstanceTransformEdit.Edit(target.Object, target.Instance, m));
            instanceObjects.Add(target.Object);
            affected.Add(target);
        }

        IEnumerable<JsonElement> partItems = partCount > 0 ? parts.EnumerateArray() : [];
        foreach (JsonElement item in partItems)
        {
            if (!Entry(item, "volumeId", out ulong objectId, out ulong volumeId, out JsonElement matrix))
            {
                return Invalid("Each part requires objectId, volumeId and transform");
            }

            int obj = -1, volume = -1;
            for (int o = 0; o < state.Objects.Length; o++)
            {
                if (state.Objects[o].Id == objectId)
                {
                    obj = o;
                    for (int v = 0; v < state.Objects[o].Volumes.Length; v++)
                    {
                        if (state.Objects[o].Volumes[v].Id == volumeId)
                        {
                            volume = v;
                            break;
                        }
                    }

                    break;
                }
            }

            if (obj < 0 || volume < 0)
            {
                return Invalid("Unknown project object or part identity");
            }

            if (instanceObjects.Contains(obj) || !seenParts.Add((obj, volume)))
            {
                return Invalid("Overlapping project transform targets");
            }

            // 部件属于该对象的每个实例：任一实例在锁定盘上都不得改。
            DocumentObject owner = state.Objects[obj];
            for (int i = 0; i < owner.Instances.Length; i++)
            {
                DocumentPlate? plate = StoredPlate(state, owner.Id, owner.Instances[i].Id, out string? memberError).Plate;
                if (memberError is not null)
                {
                    return Invalid(memberError);
                }

                if (plate is { Locked: true } && !assemble)
                {
                    return Invalid(InstanceTransformEdit.LockedPlateMessage);
                }

                affected.Add((obj, i));
            }

            if (Matrix(matrix, out Affine34 m) is { } matrixError)
            {
                return Invalid(matrixError);
            }

            volumes.Add(new InstanceTransformEdit.Edit(obj, volume, m));
        }

        if (DecalGuards.TouchesDerived(state.Objects, volumes))
        {
            return Invalid(DecalGuards.DerivedPartMessage); // 派生零件只读
        }

        // 装配视图里的移动、旋转：只改装配矩阵，不落床、不看盘锁与归盘，打印位置不变（同 set-instance-transforms 的 assemble）。
        if (assemble)
        {
            return drop == "none"
                ? ProjectGeomOutcome.Ok(state with { Objects = InstanceTransformEdit.ApplyAssemble(state.Objects, instances, volumes) })
                : Invalid(InstanceTransformEdit.AssembleDropMessage);
        }

        TransformDrop mode = drop switch { "move" => TransformDrop.Move, "none" => TransformDrop.None, _ => TransformDrop.Rotate };
        ImmutableArray<DocumentObject> next = InstanceTransformEdit.ApplyTransforms(state.Objects, instances, volumes, mode, (o, i) => affected.Contains((o, i)));

        DocumentState candidate = state with { Objects = next };
        if (Reassign(candidate, affected, out ImmutableArray<DocumentPlate> plates, out HashSet<ulong> gained) is { } refused)
        {
            return refused;
        }

        candidate = candidate with { Plates = plates };
        if (gained.Count == 0)
        {
            return ProjectGeomOutcome.Ok(candidate);
        }

        return ValidatePlates(candidate, facts, "ConfigurationInvalid", gained) is { } invalid ? invalid : ProjectGeomOutcome.Ok(candidate);
    }

    /// <summary>
    /// 移动后按位置重新归盘〔OrcaSlicer 2.5.2 <c>PartPlate.cpp</c> 7257–7389 <c>PartPlateList::notify_instance_update</c>，Snapmaker Orca 2.4.1 同〕：存储的所在盘仍与实例相交时
    /// 不动；否则从原盘移出，加到第一块（盘序）与之相交的盘。都不相交时原版归"不可打印盘"，本库留在原盘（K-MPL-11），原本不在任何盘上的仍不在。相交同 <see cref="PlateLayout.PlateOf"/>（盘盒外扩
    /// 1e-4、z 到 printable_height、只计模型部件）。新成员按（对象、实例）次序插入目标盘的成员表（原版 <c>obj_to_instance_set</c> 为有序集合）。目标盘锁定时拒绝
    /// （<see cref="EnteredLocked"/>）。<paramref name="gained"/> 为新进了实例的盘实体 ID；盘布局建不成时不改成员表。
    /// </summary>
    private static ProjectGeomOutcome? Reassign(DocumentState state, IEnumerable<(int Object, int Instance)> affected, out ImmutableArray<DocumentPlate> plates,
        out HashSet<ulong> gained)
    {
        plates = state.Plates;
        gained = [];
        PlateLayout? layout = PlateLayout.TryCreate(state.Config, state.Plates.Length);
        if (layout is null)
        {
            return null;
        }

        var order = new Dictionary<ulong, int>();
        for (int o = 0; o < state.Objects.Length; o++)
        {
            order[state.Objects[o].Id] = o;
        }

        var lists = new List<(ulong ObjectId, ulong InstanceId)>[state.Plates.Length];
        for (int k = 0; k < lists.Length; k++)
        {
            lists[k] = [.. state.Plates[k].Members ?? []];
        }

        bool changed = false;
        foreach ((int o, int i) in affected)
        {
            DocumentObject obj = state.Objects[o];
            DocumentInstance inst = obj.Instances[i];
            (ulong, ulong) key = (obj.Id, inst.Id);
            int stored = Array.FindIndex(lists, l => l.Contains(key));
            if (stored >= 0 && layout.Intersects(stored, obj, inst))
            {
                continue;
            }

            // 移到所有盘外：原版归"不可打印盘"（不属于任何盘）；本库留在原盘（K-MPL-11：应用只画盘成员，不在任何盘上的实例画不出来）。
            int? destination = layout.PlateOf(obj, inst);
            if (destination is null || destination == stored)
            {
                continue;
            }

            if (destination is int d && d < state.Plates.Length && state.Plates[d].Locked)
            {
                return Invalid(EnteredLocked);
            }

            if (stored >= 0)
            {
                lists[stored].Remove(key);
            }

            if (destination is int target && target < lists.Length)
            {
                List<(ulong ObjectId, ulong InstanceId)> list = lists[target];
                int at = list.FindIndex(m => Rank(state, order, m).CompareTo((o, i)) > 0);
                list.Insert(at < 0 ? list.Count : at, key);
                gained.Add(state.Plates[target].EntityId);
            }

            changed = true;
        }

        if (changed)
        {
            ImmutableArray<DocumentPlate>.Builder b = state.Plates.ToBuilder();
            for (int k = 0; k < b.Count; k++)
            {
                b[k] = b[k] with { Members = [.. lists[k]] };
            }

            plates = b.ToImmutable();
        }

        return null;
    }

    /// <summary>成员的（对象下标、实例下标）；找不到的排最后。</summary>
    private static (int, int) Rank(DocumentState state, Dictionary<ulong, int> order, (ulong ObjectId, ulong InstanceId) member)
    {
        if (!order.TryGetValue(member.ObjectId, out int o))
        {
            return (int.MaxValue, int.MaxValue);
        }

        ImmutableArray<DocumentInstance> instances = state.Objects[o].Instances;
        for (int i = 0; i < instances.Length; i++)
        {
            if (instances[i].Id == member.InstanceId)
            {
                return (o, i);
            }
        }

        return (o, int.MaxValue);
    }

    // ---- project-cut ----

    /// <summary>
    /// project-cut：切 <paramref name="objectId"/> / <paramref name="instanceId"/> 所指的整个对象；源对象的成员从各盘删去，切出的对象（各一个实例）加到源盘末尾；结果不得进入锁定盘，各盘配
    /// 置照盘设置校验。成功时带结果报告（<c>workflowReport</c>，见 <see cref="CutReport"/>）。
    /// </summary>
    public static ProjectGeomOutcome Cut(DocumentState state, ProjectFacts facts, ulong objectId, ulong instanceId, JsonElement cut) =>
        Cut(state, facts, objectId, instanceId, cut, null, CancellationToken.None);

    /// <summary>同上，带进度与取消：<paramref name="progress"/> 收切割的 0～100；<paramref name="cancel"/> 在切割的检查点上查，取消时抛 <see cref="OperationCanceledException"/>。</summary>
    public static ProjectGeomOutcome Cut(
        DocumentState state, ProjectFacts facts, ulong objectId, ulong instanceId, JsonElement cut, Action<int>? progress, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(facts);
        if (!facts.MembershipVerified || !facts.ConfigurationSupported)
        {
            return ProjectGeomOutcome.Fail("Unsupported", Unsupported);
        }

        if (CutModelEdit.ParseCut(cut, 0, 0, out string? grooveError) is not { } request)
        {
            return Invalid(grooveError ?? "Cut request must be an object");
        }

        if (Locate(state, objectId, instanceId) is not { } target)
        {
            return Invalid(UnknownIdentity);
        }

        request = request with { ObjectIndex = target.Object, InstanceIndex = target.Instance };
        if (CutModelEdit.Precheck(state, request) is { } refused)
        {
            return ProjectGeomOutcome.Fail(refused);
        }

        List<int> pieces = [];
        ProjectGeomOutcome outcome = Topology(state, facts, objectId, instanceId, splitsObject: true, s =>
        {
            SessionOutcome built = CutModelEdit.Build(s, request, out List<int> added, progress, cancel);
            pieces = added;
            return (built, added);
        });
        return outcome.Succeeded && outcome.State is { } cutState ? outcome with { WorkflowReport = CutReport(cutState, pieces) } : outcome;
    }

    /// <summary>
    /// project-cut 的结果报告（<c>workflowReport</c>）：<c>{results: [{objectId, openEdges}]}</c>，切出的各对象的实体 ID 与开边数
    /// （<see cref="CutModelEdit.OpenEdges"/>），次序同结果（上半、下半）。封口没合上的结果照原版保留，数目报给调用方（D-CUT-002 7.6）。
    /// </summary>
    internal static string CutReport(DocumentState state, IReadOnlyList<int> added)
    {
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteStartArray("results");
            foreach (int o in added)
            {
                w.WriteStartObject();
                w.WriteNumber("objectId", state.Objects[o].Id);
                w.WriteNumber("openEdges", CutModelEdit.OpenEdges(state.Objects[o]));
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    // ---- project-geometry-tools ----

    /// <summary>project-geometry-tools：同 project-cut，只有拆成对象（splitObjects）改盘成员表；拆成部件、简化与布尔运算保留对象与实例 ID。</summary>
    public static ProjectGeomOutcome GeometryTools(DocumentState state, ProjectFacts facts, ulong objectId, ulong instanceId, JsonElement options)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(facts);
        if (!facts.MembershipVerified || !facts.ConfigurationSupported)
        {
            return ProjectGeomOutcome.Fail("Unsupported", Unsupported);
        }

        if (GeometryToolsEdit.ParseOptions(options, 0, 0) is not { } request)
        {
            return Invalid("Geometry request must be an object");
        }

        if (Locate(state, objectId, instanceId) is not { } target)
        {
            return Invalid(UnknownIdentity);
        }

        request = request with { ObjectIndex = target.Object, InstanceIndex = target.Instance };
        if (GeometryToolsEdit.Precheck(state, request) is { } refused)
        {
            return ProjectGeomOutcome.Fail(refused);
        }

        return Topology(state, facts, objectId, instanceId, splitsObject: request.Operation == "splitObjects", s =>
        {
            SessionOutcome built = GeometryToolsEdit.Build(s, request, out List<int> changed);
            return (built, changed);
        });
    }

    /// <summary>切割与拓扑工具共用的后段：成员关系与盘锁 → 候选 → 盘成员表改写 → 结果不进锁定盘 → 各盘设置校验。</summary>
    private static ProjectGeomOutcome Topology(DocumentState state, ProjectFacts facts, ulong objectId, ulong instanceId, bool splitsObject,
        Func<DocumentState, (SessionOutcome Built, List<int> Added)> build)
    {
        if (MemberPlate(state, objectId, instanceId, out string? memberError) is not { } source)
        {
            return Invalid(memberError!);
        }

        if (source.Locked)
        {
            return Invalid(InstanceTransformEdit.LockedPlateMessage);
        }

        (SessionOutcome built, List<int> added) = build(state);
        if (!built.Succeeded || built.State is not { } candidate)
        {
            return ProjectGeomOutcome.Fail(built);
        }

        if (splitsObject)
        {
            ImmutableArray<DocumentPlate>.Builder plates = candidate.Plates.ToBuilder();
            for (int k = 0; k < plates.Count; k++)
            {
                var members = ImmutableArray.CreateBuilder<(ulong, ulong)>();
                foreach ((ulong o, ulong i) in plates[k].Members ?? [])
                {
                    if (o != objectId)
                    {
                        members.Add((o, i));
                    }
                }

                if (plates[k].EntityId == source.EntityId)
                {
                    foreach (int o in added)
                    {
                        DocumentObject obj = candidate.Objects[o];
                        members.Add((obj.Id, obj.Instances[0].Id));
                    }
                }

                plates[k] = plates[k] with { Members = members.ToImmutable() };
            }

            candidate = candidate with { Plates = plates.ToImmutable() };
        }

        if (RejectLockedDestination(candidate, added) is { } entered)
        {
            return entered;
        }

        return ValidatePlates(candidate, facts, "ConfigurationInvalid") is { } invalid ? invalid : ProjectGeomOutcome.Ok(candidate);
    }

    // ---- layer-height-project ----

    /// <summary>
    /// layer-height-project：按对象首个实例所在盘的有效配置生成（或清除）可变层高曲线。原生把各种异常都回 InvalidArgument。<paramref name="options"/> 已由调用方查过形状（quality、
    /// smoothing、reset）。
    /// </summary>
    public static ProjectGeomOutcome LayerHeight(DocumentState state, ProjectFacts facts, ulong objectId, double quality, int smoothing, bool reset)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(facts);
        if (!facts.MembershipVerified || !facts.ConfigurationSupported)
        {
            return ProjectGeomOutcome.Fail("Unsupported", "Project membership/configuration reconstruction unsupported");
        }

        int index = -1;
        for (int o = 0; o < state.Objects.Length; o++)
        {
            if (state.Objects[o].Id == objectId)
            {
                index = o;
                break;
            }
        }

        if (index < 0)
        {
            return Invalid("Unknown project object");
        }

        DocumentObject obj = state.Objects[index];
        ulong firstInstance = obj.Instances.IsEmpty ? 0 : obj.Instances[0].Id;
        if (MemberPlate(state, objectId, firstInstance, out string? memberError) is not { } plate)
        {
            return Invalid(memberError!);
        }

        if (plate.Locked)
        {
            return Invalid(InstanceTransformEdit.LockedPlateMessage);
        }

        if (ProjectLoad.PlateConfiguration(state, facts, plate.EntityId, out string code, out string? message) is not { } config)
        {
            return ProjectGeomOutcome.Fail(code, message);
        }

        if (LayerHeightEdit.Profile(config, obj, quality, smoothing, reset, out DocumentObject? edited) is { } error)
        {
            return Invalid(error);
        }

        return ProjectGeomOutcome.Ok(state with { Objects = state.Objects.SetItem(index, edited!) });
    }

    // ---------------------------------------------------------------- 共用

    /// <summary>对象 ID、实例 ID → 下标；找不到为 null。</summary>
    internal static (int Object, int Instance)? Locate(DocumentState state, ulong objectId, ulong instanceId)
    {
        for (int o = 0; o < state.Objects.Length; o++)
        {
            if (state.Objects[o].Id != objectId)
            {
                continue;
            }

            ImmutableArray<DocumentInstance> instances = state.Objects[o].Instances;
            for (int i = 0; i < instances.Length; i++)
            {
                if (instances[i].Id == instanceId)
                {
                    return (o, i);
                }
            }
        }

        return null;
    }

    /// <summary>实例在存储成员表里的盘（下标、记录）：不在任何盘上为 (-1, null)、<paramref name="error"/> 为 null；在多块盘上时 <paramref name="error"/> 为原版文字。</summary>
    internal static (int Index, DocumentPlate? Plate) StoredPlate(DocumentState state, ulong objectId, ulong instanceId, out string? error)
    {
        error = null;
        (int, DocumentPlate?) found = (-1, null);
        for (int k = 0; k < state.Plates.Length; k++)
        {
            foreach ((ulong o, ulong i) in state.Plates[k].Members ?? [])
            {
                if (o == objectId && i == instanceId)
                {
                    if (found.Item1 >= 0)
                    {
                        error = "Project instance has ambiguous plate membership";
                        return (-1, null);
                    }

                    found = (k, state.Plates[k]);
                }
            }
        }

        return found;
    }

    /// <summary>实例所在的盘（存储的成员表，须唯一）；不唯一或没有时 null 与原版文字。</summary>
    internal static DocumentPlate? MemberPlate(DocumentState state, ulong objectId, ulong instanceId, out string? error)
    {
        DocumentPlate? found = null;
        foreach (DocumentPlate p in state.Plates)
        {
            foreach ((ulong o, ulong i) in p.Members ?? [])
            {
                if (o == objectId && i == instanceId)
                {
                    if (found is not null)
                    {
                        error = "Project instance has ambiguous plate membership";
                        return null;
                    }

                    found = p;
                }
            }
        }

        error = found is null ? "Project instance has no verified plate membership" : null;
        return found;
    }

    /// <summary>结果不得进入锁定盘：<paramref name="objects"/> 的各实例按位置归盘（盘数为盘记录数），落在锁定盘上时拒绝。</summary>
    internal static ProjectGeomOutcome? RejectLockedDestination(DocumentState state, IEnumerable<int> objects)
    {
        PlateLayout? layout = PlateLayout.TryCreate(state.Config, state.Plates.Length);
        if (layout is null)
        {
            return null;
        }

        foreach (int o in objects)
        {
            foreach (DocumentInstance inst in state.Objects[o].Instances)
            {
                if (InstanceTransformEdit.IsLocked(state, layout, layout.PlateOf(state.Objects[o], inst)))
                {
                    return Invalid(EnteredLocked);
                }
            }
        }

        return null;
    }

    /// <summary>
    /// 各盘的盘设置校验：该盘的有效配置，叠上盘上对象的设置（螺旋花瓶时）；第一条问题 "&lt;key&gt;: &lt;message&gt;" 以 <paramref name="code"/> 回（切割 / 拓扑为
    /// InvalidConfiguration →ConfigurationInvalid，工作流为 InvalidArgument）。有效配置组合失败时回 <c>project-configuration</c> 的码与文字。<paramref name="only"/> 不为 null 时只查其中的盘
    /// （实体 ID）。
    /// </summary>
    internal static ProjectGeomOutcome? ValidatePlates(DocumentState state, ProjectFacts facts, string code, IReadOnlySet<ulong>? only = null)
    {
        var index = new Dictionary<ulong, int>();
        for (int o = 0; o < state.Objects.Length; o++)
        {
            index[state.Objects[o].Id] = o;
        }

        foreach (DocumentPlate plate in state.Plates)
        {
            if (only is not null && !only.Contains(plate.EntityId))
            {
                continue;
            }

            if (ProjectLoad.PlateConfiguration(state, facts, plate.EntityId, out string failed, out string? message) is not { } config)
            {
                return ProjectGeomOutcome.Fail(failed, message);
            }

            var selected = new SortedSet<int>();
            foreach ((ulong o, _) in plate.Members ?? [])
            {
                if (index.TryGetValue(o, out int k))
                {
                    selected.Add(k);
                }
            }

            if (ModelPlateEdit.ValidatePlateSettings(config.ExactMap.ToBuilder(), state.Objects, selected) is { } problem)
            {
                return ProjectGeomOutcome.Fail(code, problem);
            }
        }

        return null;
    }

    private static ProjectGeomOutcome Invalid(string message) => ProjectGeomOutcome.Fail("InvalidArgument", message);

    /// <summary>条目恰为 objectId、<paramref name="key"/>、transform 三键，两个 ID 为 JSON 无符号整数（原版 <c>is_number_unsigned</c>）。</summary>
    private static bool Entry(JsonElement item, string key, out ulong objectId, out ulong id, out JsonElement matrix)
    {
        objectId = 0;
        id = 0;
        matrix = default;
        if (item.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        int n = 0;
        foreach (JsonProperty _ in item.EnumerateObject())
        {
            n++;
        }

        return n == 3 && item.TryGetProperty("objectId", out JsonElement o) && item.TryGetProperty(key, out JsonElement i) && item.TryGetProperty("transform", out matrix)
            && Unsigned(o, out objectId) && Unsigned(i, out id);
    }

    private static bool Unsigned(JsonElement v, out ulong value)
    {
        value = 0;
        if (v.ValueKind != JsonValueKind.Number)
        {
            return false;
        }

        foreach (char c in v.GetRawText())
        {
            if (c is < '0' or > '9')
            {
                return false;
            }
        }

        return v.TryGetUInt64(out value);
    }

    /// <summary>原生 <c>bridge_matrix(value, false)</c>：行主序 4×4、有限且 |v| ≤ 1e6、末行 0 0 0 1、|det| &gt; 1e-12。</summary>
    private static string? Matrix(JsonElement value, out Affine34 matrix)
    {
        matrix = Affine34.Identity;
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != 16)
        {
            return "Matrix requires 16 row-major numbers";
        }

        double[] m = new double[16];
        int k = 0;
        foreach (JsonElement v in value.EnumerateArray())
        {
            if (v.ValueKind != JsonValueKind.Number || !v.TryGetDouble(out double d) || !double.IsFinite(d) || Math.Abs(d) > 1e6)
            {
                return "Matrix values must be finite and bounded";
            }

            m[k++] = d;
        }

        double det = (m[0] * ((m[5] * m[10]) - (m[6] * m[9]))) - (m[1] * ((m[4] * m[10]) - (m[6] * m[8]))) + (m[2] * ((m[4] * m[9]) - (m[5] * m[8])));
        if (m[12] != 0 || m[13] != 0 || m[14] != 0 || m[15] != 1 || Math.Abs(det) <= 1e-12)
        {
            return "Matrix must be affine and invertible";
        }

        matrix = new Affine34(m[0], m[1], m[2], m[3], m[4], m[5], m[6], m[7], m[8], m[9], m[10], m[11]);
        return null;
    }
}
