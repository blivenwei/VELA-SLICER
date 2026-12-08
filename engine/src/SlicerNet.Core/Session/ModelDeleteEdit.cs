using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using SlicerNet.Core.Mesh;

namespace SlicerNet.Core.Session;

/// <summary>
/// 删除的一个目标（场景摘要下标）：<see cref="InstanceIndex"/> 为 -1 指该对象全部实例，<see cref="VolumeIndex"/> 为 -1 指该实例全部部件。
/// 与应用选区的一项同形（SelectionItem：对象行 = (o, -1, -1)，实例 = (o, i, -1)，部件 = (o, i, v)）。
/// </summary>
public readonly record struct DeleteTarget(int ObjectIndex, int InstanceIndex, int VolumeIndex);

/// <summary>model-delete 的一次请求（已过形状检查）。</summary>
public sealed record ModelDeleteRequest(ImmutableArray<DeleteTarget> Targets, string OwnedPath);

/// <summary>
/// 删除选中的对象 / 实例 / 部件。照官方 Snapmaker Orca 2.4.1：选区先按 <c>Selection::update_type</c> 定类型（整对象 / 整实例 / 多部件 / 混合），再按 <c>Selection::erase
/// </c> 拆成删对象、删实例、删部件；删部件的规则照 <c>ObjectList::del_subobject_from_object</c>（不许删最后一个实体部件；只剩一个部件时把它的设置并入对象）与 <c>
/// ModelObject::delete_volume</c>（只剩一个部件时部件变换并入各实例、部件变换归一、部件换新 ID）。有意的不同：原版逐项删除、遇到"最后一个实体部件"时停下并保留已删的项；本库整次原子，任何一项被拒则全部不删。只建候选，不发
/// 布；模型模式由命令写 owned 3MF 后换入，工程模式经 <see cref="Project"/> 改写盘成员表后提交。
/// </summary>
public static class ModelDeleteEdit
{
    public const string Command = "model-delete";

    public const string ProjectCommand = "project-delete";

    /// <summary>原版文字。</summary>
    public const string LastSolidPartMessage = "Deleting the last solid part is not allowed.";

    /// <summary>原版删最后一个实例时的提示为空串；本库给出文字。</summary>
    public const string LastInstanceMessage = "The last instance of an object cannot be deleted.";

    public const string ShapeMessage = "model-delete takes targets [{object, instance, volume}] and ownedPath.";

    public const string PathMessage = "model-delete requires a new absolute owned .3mf path.";

    public const string OutsideMessage = "Delete target outside model";

    public const string EmptyMessage = "Nothing selected to delete.";

    /// <summary>一次最多的目标数（同 <see cref="ProjectGeomEdit.MaxTransforms"/>）。</summary>
    public const int MaxTargets = 4096;

    private const int MaxPayloadBytes = 1024 * 1024;

    private static readonly string[] Fields = ["targets", "ownedPath"];

    private static readonly string[] TargetFields = ["object", "instance", "volume"];

    private static readonly string[] ProjectTargetFields = ["objectId", "instanceId", "volumeId"];

    /// <summary>选区拆出的删除计划：删整对象、删实例 (对象, 实例)、删部件 (对象, 部件)，都是下标。</summary>
    internal sealed record Plan(SortedSet<int> Objects, SortedSet<(int Object, int Instance)> Instances, SortedSet<(int Object, int Volume)> Volumes);

    // ---------------------------------------------------------------- 模型模式

    /// <summary>载荷检查：恰为 targets、ownedPath；目标 1..4096 个，各为 {object ≥ 0, instance ≥ -1, volume ≥ -1}；owned 路径须是新的绝对 .3mf 路径。</summary>
    public static ModelDeleteRequest? Parse(JsonElement payload, out string? error)
    {
        error = ShapeMessage;
        if (!ExactFields(payload, Fields) || Encoding.UTF8.GetByteCount(payload.GetRawText()) > MaxPayloadBytes
            || payload.GetProperty("targets") is not { ValueKind: JsonValueKind.Array } list || list.GetArrayLength() is 0 or > MaxTargets
            || payload.GetProperty("ownedPath") is not { ValueKind: JsonValueKind.String } p)
        {
            return null;
        }

        var targets = ImmutableArray.CreateBuilder<DeleteTarget>(list.GetArrayLength());
        foreach (JsonElement t in list.EnumerateArray())
        {
            if (!ExactFields(t, TargetFields) || !Int(t, "object", 0, out int o) || !Int(t, "instance", -1, out int i) || !Int(t, "volume", -1, out int v))
            {
                return null;
            }

            targets.Add(new DeleteTarget(o, i, v));
        }

        string? path = p.GetString();
        error = PathMessage;
        if (string.IsNullOrWhiteSpace(path) || path.Length > 32768 || path.Contains('\0', StringComparison.Ordinal) || !Path.IsPathFullyQualified(path)
            || !string.Equals(Path.GetExtension(path), ".3mf", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = e.Message;
            return null;
        }

        error = GeometryToolsEdit.OwnedMessage;
        if (File.Exists(full) || Directory.Exists(full) || !Directory.Exists(Path.GetDirectoryName(full)))
        {
            return null;
        }

        error = null;
        return new ModelDeleteRequest(targets.ToImmutable(), full);
    }

    /// <summary>
    /// 模型模式：在 <paramref name="current"/> 上删除 <paramref name="targets"/>。盘成员按位置算；所涉实例在锁定盘上时拒绝
    /// （本产品规则：锁定盘上的对象不能选、不能改，同 <see cref="InstanceTransformEdit.LockedPlateMessage"/>）。
    /// </summary>
    public static SessionOutcome Apply(DocumentState current, IReadOnlyList<DeleteTarget> targets)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(targets);
        if (Resolve(current.Objects, targets, out Plan? plan) is { } refused)
        {
            return refused;
        }

        PlateLayout? layout = PlateLayout.TryCreate(current.Config, current.Plates.Length);
        int?[][] membership = InstanceTransformEdit.Membership(current.Objects, layout);
        foreach ((int o, int i) in Touched(current.Objects, plan!))
        {
            if (InstanceTransformEdit.IsLocked(current, layout, membership[o][i]))
            {
                return SessionOutcome.Fail("InvalidArgument", InstanceTransformEdit.LockedPlateMessage);
            }
        }

        return Build(current, plan!);
    }

    // ---------------------------------------------------------------- 工程模式

    /// <summary>
    /// 工程模式（<c>project-delete</c>）：<paramref name="targets"/> 为 [{objectId, instanceId, volumeId}]，instanceId / volumeId 为 0 指全部；
    /// 实体 ID 换成下标后同模型模式拆计划。所涉实例的盘取存储的成员表（须唯一），锁定时拒绝；删去的对象与实例从各盘成员表移除；最后做各盘设置校验。
    /// </summary>
    public static ProjectGeomOutcome Project(DocumentState state, ProjectFacts facts, JsonElement targets)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(facts);
        if (!facts.MembershipVerified || !facts.ConfigurationSupported)
        {
            return ProjectGeomOutcome.Fail("Unsupported", ProjectGeomEdit.Unsupported);
        }

        if (targets.ValueKind != JsonValueKind.Array || targets.GetArrayLength() is 0 or > MaxTargets)
        {
            return ProjectGeomOutcome.Fail("InvalidArgument", "Project delete requires 1 to " + MaxTargets + " targets.");
        }

        var list = new List<DeleteTarget>(targets.GetArrayLength());
        foreach (JsonElement t in targets.EnumerateArray())
        {
            if (!ExactFields(t, ProjectTargetFields) || !UInt(t, "objectId", out ulong objectId) || !UInt(t, "instanceId", out ulong instanceId)
                || !UInt(t, "volumeId", out ulong volumeId) || objectId == 0)
            {
                return ProjectGeomOutcome.Fail("InvalidArgument", "Project delete targets are {objectId, instanceId, volumeId} unsigned integers.");
            }

            if (Locate(state, objectId, instanceId, volumeId) is not { } target)
            {
                return ProjectGeomOutcome.Fail("InvalidArgument", ProjectGeomEdit.UnknownIdentity);
            }

            list.Add(target);
        }

        if (Resolve(state.Objects, list, out Plan? plan) is { } refused)
        {
            return ProjectGeomOutcome.Fail(refused);
        }

        foreach ((int o, int i) in Touched(state.Objects, plan!))
        {
            DocumentObject obj = state.Objects[o];
            if (ProjectGeomEdit.MemberPlate(state, obj.Id, obj.Instances[i].Id, out string? memberError) is not { } plate)
            {
                return ProjectGeomOutcome.Fail("InvalidArgument", memberError);
            }

            if (plate.Locked)
            {
                return ProjectGeomOutcome.Fail("InvalidArgument", InstanceTransformEdit.LockedPlateMessage);
            }
        }

        SessionOutcome built = Build(state, plan!);
        if (!built.Succeeded || built.State is not { } candidate)
        {
            return ProjectGeomOutcome.Fail(built);
        }

        var removed = new HashSet<(ulong, ulong)>();
        foreach (int o in plan!.Objects)
        {
            foreach (DocumentInstance inst in state.Objects[o].Instances)
            {
                removed.Add((state.Objects[o].Id, inst.Id));
            }
        }

        foreach ((int o, int i) in plan.Instances)
        {
            removed.Add((state.Objects[o].Id, state.Objects[o].Instances[i].Id));
        }

        ImmutableArray<DocumentPlate>.Builder plates = candidate.Plates.ToBuilder();
        for (int k = 0; k < plates.Count; k++)
        {
            if (plates[k].Members is not { } members)
            {
                continue;
            }

            ImmutableArray<(ulong, ulong)> kept = members.Where(m => !removed.Contains(m)).ToImmutableArray();
            if (kept.Length != members.Length)
            {
                plates[k] = plates[k] with { Members = kept };
            }
        }

        candidate = candidate with { Plates = plates.ToImmutable() };
        return ProjectGeomEdit.ValidatePlates(candidate, facts, "ConfigurationInvalid") is { } invalid ? invalid : ProjectGeomOutcome.Ok(candidate);
    }

    // ---------------------------------------------------------------- 选区 → 计划（照 Selection::update_type + Selection::erase）

    /// <summary>
    /// 把目标拆成删除计划；目标越界时回 InvalidArgument。覆盖关系按"实例 × 部件"算（原版每个实例的每个部件是一个 GLVolume，部件含修改器、负体积等，<c>is_modifier = !is_model_part()</c>）。
    /// </summary>
    internal static SessionOutcome? Resolve(ImmutableArray<DocumentObject> objects, IReadOnlyList<DeleteTarget> targets, out Plan? plan)
    {
        plan = null;
        if (targets.Count == 0)
        {
            return SessionOutcome.Fail("InvalidArgument", EmptyMessage);
        }

        var cover = new SortedDictionary<int, SortedSet<(int Instance, int Volume)>>();
        foreach (DeleteTarget t in targets)
        {
            if (t.ObjectIndex < 0 || t.ObjectIndex >= objects.Length || t.InstanceIndex < -1 || t.VolumeIndex < -1
                || t.InstanceIndex >= objects[t.ObjectIndex].Instances.Length || t.VolumeIndex >= objects[t.ObjectIndex].Volumes.Length)
            {
                return SessionOutcome.Fail("InvalidArgument", OutsideMessage);
            }

            DocumentObject obj = objects[t.ObjectIndex];
            if (!cover.TryGetValue(t.ObjectIndex, out SortedSet<(int, int)>? set))
            {
                cover[t.ObjectIndex] = set = [];
            }

            for (int i = t.InstanceIndex < 0 ? 0 : t.InstanceIndex; i <= (t.InstanceIndex < 0 ? obj.Instances.Length - 1 : t.InstanceIndex); i++)
            {
                for (int v = t.VolumeIndex < 0 ? 0 : t.VolumeIndex; v <= (t.VolumeIndex < 0 ? obj.Volumes.Length - 1 : t.VolumeIndex); v++)
                {
                    set.Add((i, v));
                }
            }
        }

        var p = new Plan([], [], []);
        if (cover.Count == 1)
        {
            (int o, SortedSet<(int Instance, int Volume)> set) = cover.First();
            DocumentObject obj = objects[o];
            int volumes = obj.Volumes.Length;
            int[] touched = set.Select(x => x.Instance).Distinct().ToArray();
            if (set.Count == volumes * obj.Instances.Length)
            {
                p.Objects.Add(o); // SingleFullObject
            }
            else if (touched.Length == 1)
            {
                if (set.Count == volumes)
                {
                    p.Instances.Add((o, touched[0])); // SingleFullInstance
                }
                else
                {
                    int modifiers = set.Count(x => obj.Volumes[x.Volume].Type != DocumentVolumeType.ModelPart);
                    if (modifiers == 0 || modifiers == set.Count)
                    {
                        foreach ((_, int v) in set)
                        {
                            p.Volumes.Add((o, v)); // SingleVolume / MultipleVolume / SingleModifier / MultipleModifier
                        }
                    }
                    else
                    {
                        Mixed(objects, cover, p);
                    }
                }
            }
            else if (set.Count == touched.Length * volumes)
            {
                foreach (int i in touched)
                {
                    p.Instances.Add((o, i)); // MultipleFullInstance
                }
            }
            else
            {
                Mixed(objects, cover, p);
            }
        }
        else if (cover.All(kv => kv.Value.Count == objects[kv.Key].Volumes.Length * objects[kv.Key].Instances.Length))
        {
            p.Objects.UnionWith(cover.Keys); // MultipleFullObject
        }
        else
        {
            Mixed(objects, cover, p);
        }

        p.Instances.RemoveWhere(x => p.Objects.Contains(x.Object));
        p.Volumes.RemoveWhere(x => p.Objects.Contains(x.Object));
        plan = p;
        return null;
    }

    /// <summary><c>Selection::erase</c> 的 is_mixed 分支：单实例对象删所选部件（所选部件覆盖全部部件时删对象，只有一个部件的对象直接删对象）；多实例对象若所选涉及它的全部实例则删对象，否则删所涉实例。</summary>
    private static void Mixed(ImmutableArray<DocumentObject> objects, SortedDictionary<int, SortedSet<(int Instance, int Volume)>> cover, Plan p)
    {
        var volumeItems = new SortedSet<(int Object, int Volume)>();
        foreach ((int o, SortedSet<(int Instance, int Volume)> set) in cover)
        {
            DocumentObject obj = objects[o];
            int touched = set.Select(x => x.Instance).Distinct().Count();
            foreach ((int i, int v) in set)
            {
                if (obj.Instances.Length == 1)
                {
                    if (obj.Volumes.Length == 1)
                    {
                        p.Objects.Add(o);
                    }
                    else
                    {
                        volumeItems.Add((o, v));
                    }

                    continue;
                }

                if (touched == obj.Instances.Length)
                {
                    p.Objects.Add(o);
                }
                else
                {
                    p.Instances.Add((o, i));
                }
            }
        }

        foreach ((int o, int v) in volumeItems)
        {
            if (volumeItems.Count(x => x.Object == o) == objects[o].Volumes.Length)
            {
                p.Objects.Add(o);
            }
            else
            {
                p.Volumes.Add((o, v));
            }
        }
    }

    /// <summary>计划所涉的实例（锁盘检查用）：删对象与删部件涉及该对象全部实例（部件为各实例共有），删实例只涉及该实例。</summary>
    private static IEnumerable<(int Object, int Instance)> Touched(ImmutableArray<DocumentObject> objects, Plan plan)
    {
        var whole = new SortedSet<int>(plan.Objects);
        whole.UnionWith(plan.Volumes.Select(x => x.Object));
        foreach (int o in whole)
        {
            for (int i = 0; i < objects[o].Instances.Length; i++)
            {
                yield return (o, i);
            }
        }

        foreach ((int o, int i) in plan.Instances)
        {
            yield return (o, i);
        }
    }

    // ---------------------------------------------------------------- 施行

    /// <summary>
    /// 按计划删除。删部件的检查照 <c>del_subobject_from_object</c>，按部件下标从大到小（原版倒序处理）逐个核对：派生（贴花）部件不能删；带贴花的对象不删部件（同切割与几何工具）；删的是实体部件且它是对象最后一个实体部件时拒绝。
    /// 删实例不许删光（原版"最后一个实例"）。
    /// </summary>
    internal static SessionOutcome Build(DocumentState current, Plan plan)
    {
        ImmutableArray<DocumentObject> objects = current.Objects;
        ulong next = current.NextId;
        var edited = new Dictionary<int, DocumentObject>();
        foreach (IGrouping<int, (int Object, int Volume)> group in plan.Volumes.GroupBy(x => x.Object))
        {
            DocumentObject obj = objects[group.Key];
            if (DecalGuards.HasDecals(obj))
            {
                return SessionOutcome.Fail("InvalidArgument", DecalGuards.StructuralMessage);
            }

            ImmutableArray<DocumentVolume> volumes = obj.Volumes;
            foreach (int v in group.Select(x => x.Volume).OrderDescending())
            {
                DocumentVolume volume = volumes[v];
                if (volume.Derived is not null)
                {
                    return SessionOutcome.Fail("InvalidArgument", DecalGuards.DerivedPartMessage);
                }

                if (volume.Type == DocumentVolumeType.ModelPart && volumes.Count(x => x.Type == DocumentVolumeType.ModelPart) == 1)
                {
                    return SessionOutcome.Fail("InvalidArgument", LastSolidPartMessage);
                }

                volumes = volumes.RemoveAt(v);
            }

            edited[group.Key] = Collapse(obj with { Volumes = volumes }, ref next);
        }

        foreach (IGrouping<int, (int Object, int Instance)> group in plan.Instances.GroupBy(x => x.Object))
        {
            DocumentObject obj = edited.TryGetValue(group.Key, out DocumentObject? e) ? e : objects[group.Key];
            ImmutableArray<DocumentInstance> instances = obj.Instances;
            foreach (int i in group.Select(x => x.Instance).OrderDescending())
            {
                if (instances.Length == 1)
                {
                    return SessionOutcome.Fail("InvalidArgument", LastInstanceMessage);
                }

                instances = instances.RemoveAt(i);
            }

            edited[group.Key] = obj with { Instances = instances };
        }

        ImmutableArray<DocumentObject>.Builder kept = ImmutableArray.CreateBuilder<DocumentObject>(objects.Length - plan.Objects.Count);
        for (int o = 0; o < objects.Length; o++)
        {
            if (!plan.Objects.Contains(o))
            {
                kept.Add(edited.TryGetValue(o, out DocumentObject? e) ? e : objects[o]);
            }
        }

        // 删除传到独立装配模型（原版 propagate_delete_to_assemble / propagate_volume_delete_to_assemble）：删的零件只删对应装配零件，删的对象删掉引用它任一零件的装配对象。
        DocumentState candidate = current with { Objects = kept.ToImmutable(), NextId = next };
        var deletedParts = new List<string>();
        foreach ((int o, int v) in plan.Volumes)
        {
            if (objects[o].Volumes[v] is { Type: DocumentVolumeType.ModelPart, PartGuid: { Length: > 0 } g })
            {
                deletedParts.Add(g);
            }
        }

        candidate = AssemblyEdit.PropagateVolumeDelete(deletedParts, candidate);
        return SessionOutcome.Ok(AssemblyEdit.PropagateObjectDelete(objects, candidate));
    }

    /// <summary>
    /// 只剩一个部件时〔<c>ModelObject::delete_volume</c>〕：部件变换并入各实例（实例 · 部件），部件变换归一并换新 ID；再照 <c>del_subobject_from_object</c> 把该部件的设置叠到对象设置上、
    /// 部件设置清空。
    /// </summary>
    private static DocumentObject Collapse(DocumentObject obj, ref ulong next)
    {
        if (obj.Volumes.Length != 1)
        {
            return obj;
        }

        DocumentVolume only = obj.Volumes[0];
        ImmutableArray<DocumentInstance> instances = obj.Instances.Select(i => i with { Transform = i.Transform.Then(only.Transform) }).ToImmutableArray();
        only = only with { Transform = Affine34.Identity, Id = next++ };
        if (only.Config.Count > 0)
        {
            obj = obj with { Config = obj.Config.SetItems(only.Config), Exact = obj.Exact.RemoveRange(only.Config.Keys).SetItems(only.Exact) };
            only = only with { Config = DocumentState.EmptySettings, Exact = DocumentState.EmptySettings };
        }

        return obj with { Volumes = [only], Instances = instances };
    }

    // ---------------------------------------------------------------- 小工具

    /// <summary>实体 ID → 目标下标；instanceId / volumeId 为 0 时为 -1（全部）。找不到为 null。</summary>
    internal static DeleteTarget? Locate(DocumentState state, ulong objectId, ulong instanceId, ulong volumeId)
    {
        for (int o = 0; o < state.Objects.Length; o++)
        {
            DocumentObject obj = state.Objects[o];
            if (obj.Id != objectId)
            {
                continue;
            }

            int i = instanceId == 0 ? -1 : -2;
            for (int k = 0; i == -2 && k < obj.Instances.Length; k++)
            {
                i = obj.Instances[k].Id == instanceId ? k : -2;
            }

            int v = volumeId == 0 ? -1 : -2;
            for (int k = 0; v == -2 && k < obj.Volumes.Length; k++)
            {
                v = obj.Volumes[k].Id == volumeId ? k : -2;
            }

            return i == -2 || v == -2 ? null : new DeleteTarget(o, i, v);
        }

        return null;
    }

    internal static bool Int(JsonElement value, string key, int minimum, out int n) =>
        (n = 0) == 0 && value.GetProperty(key).ValueKind == JsonValueKind.Number && value.GetProperty(key).TryGetInt32(out n) && n >= minimum;

    internal static bool UInt(JsonElement value, string key, out ulong n)
    {
        n = 0;
        JsonElement v = value.GetProperty(key);
        return v.ValueKind == JsonValueKind.Number && v.GetRawText().All(c => c is >= '0' and <= '9') && v.TryGetUInt64(out n);
    }

    internal static bool ExactFields(JsonElement value, string[] fields)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var seen = new SortedSet<string>(StringComparer.Ordinal);
        foreach (JsonProperty p in value.EnumerateObject())
        {
            if (Array.IndexOf(fields, p.Name) < 0 || !seen.Add(p.Name))
            {
                return false;
            }
        }

        return seen.Count == fields.Length;
    }
}
