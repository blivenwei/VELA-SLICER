using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using SlicerNet.Core.Mesh;

namespace SlicerNet.Core.Session;

/// <summary>model-instances-to-objects 的一次请求（已过形状检查）：对象下标、实例下标（空表 = 整个对象）与 owned 路径。</summary>
public sealed record InstanceSplitRequest(int ObjectIndex, ImmutableArray<int> Instances, string OwnedPath);

/// <summary>
/// 实例拆成独立对象（右键 Set as an individual object / objects），照官方 Snapmaker Orca 2.4.1〔<c>instances_to_separated_object(s)</c>〕：
/// 整个对象时从最后一个实例往前到第 2 个，每个实例复制出一个新对象追加到末尾，原对象留下第 1 个；部分实例时复制出一个新对象只留这些实例，原对象删掉它们。
/// 复制是整对象复制（<c>assign_copy</c>）：实例保留变换、可打印、自动落床、<c>LoadedId</c>，换新实例 ID；源对象序号与切割状态照带，所以拆出的对象与原对象仍是同一次切割，写出时同一个源序号对应多个对象。
/// 本库另加：有贴花的对象、要移走的实例在锁定盘上时拒绝。只建候选，不发布。
/// </summary>
public static class InstanceSplitEdit
{
    public const string Command = "model-instances-to-objects";

    public const string ProjectCommand = "project-instances-to-objects";

    public const string ShapeMessage = "model-instances-to-objects takes object (scene summary index), instances [index] (0..4096, empty for all) and ownedPath.";

    public const string ProjectShapeMessage = "project-instances-to-objects takes objectId and instanceIds [id] (0..4096, empty for all).";

    public const string PathMessage = "model-instances-to-objects requires a new absolute owned .3mf path.";

    public const string OutsideMessage = "Instance split target outside model";

    public const string SingleInstanceMessage = "The object has only one instance.";

    public const int MaxInstances = 4096;

    private const int MaxPayloadBytes = 256 * 1024;

    private static readonly string[] Fields = ["object", "instances", "ownedPath"];

    // ---- 模型模式 ----

    /// <summary>载荷：恰为 object（≥ 0）、instances（0..4096 个 ≥ 0 的整数）、ownedPath（新的绝对 .3mf 路径、父目录存在）。</summary>
    public static InstanceSplitRequest? Parse(JsonElement payload, out string? error)
    {
        error = ShapeMessage;
        if (!ExactFields(payload, Fields) || Encoding.UTF8.GetByteCount(payload.GetRawText()) > MaxPayloadBytes
            || payload.GetProperty("object") is not { ValueKind: JsonValueKind.Number } o || !o.TryGetInt32(out int index) || index < 0
            || payload.GetProperty("instances") is not { ValueKind: JsonValueKind.Array } list || list.GetArrayLength() > MaxInstances
            || payload.GetProperty("ownedPath") is not { ValueKind: JsonValueKind.String } owned)
        {
            return null;
        }

        var instances = ImmutableArray.CreateBuilder<int>(list.GetArrayLength());
        foreach (JsonElement i in list.EnumerateArray())
        {
            if (i.ValueKind != JsonValueKind.Number || !i.TryGetInt32(out int n) || n < 0)
            {
                return null;
            }

            instances.Add(n);
        }

        string text = owned.GetString()!;
        error = PathMessage;
        if (string.IsNullOrWhiteSpace(text) || text.Length > 32768 || text.Contains('\0', StringComparison.Ordinal) || !Path.IsPathFullyQualified(text)
            || InstanceTransformEdit.CheckOwnedPath(text, out string? full) is not null)
        {
            return null;
        }

        error = null;
        return new InstanceSplitRequest(index, instances.MoveToImmutable(), full!);
    }

    /// <summary>模型模式：盘成员按位置算；要移走的实例在锁定盘上时拒绝（位置不变，结果与来源同盘）。</summary>
    public static SessionOutcome Apply(DocumentState current, int objectIndex, IReadOnlyList<int> instances)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(instances);
        if (Check(current.Objects, objectIndex, instances, out SortedSet<int>? selected) is { } refused)
        {
            return refused;
        }

        PlateLayout? layout = PlateLayout.TryCreate(current.Config, current.Plates.Length);
        int?[][] membership = InstanceTransformEdit.Membership(current.Objects, layout);
        foreach (int i in Moved(current.Objects[objectIndex], selected!))
        {
            if (InstanceTransformEdit.IsLocked(current, layout, membership[objectIndex][i]))
            {
                return SessionOutcome.Fail("InvalidArgument", InstanceTransformEdit.LockedPlateMessage);
            }
        }

        ulong next = current.NextId;
        ImmutableArray<DocumentObject> objects = Split(current.Objects, objectIndex, selected!, ref next, null);
        return SessionOutcome.Ok(current with { Objects = objects, NextId = next });
    }

    // ---- 工程模式 ----

    /// <summary>工程模式（<c>project-instances-to-objects</c>）：<paramref name="objectId"/> 为对象实体 ID，<paramref name="instanceIds"/> 为实例实体 ID 数组（空表
    /// = 整个对象）。要移走的实例的盘取存储的成员表（须唯一），锁定时拒绝；成员表里把（原对象，原实例）换成（新对象，新实例）。</summary>
    public static ProjectGeomOutcome Project(DocumentState state, ProjectFacts facts, JsonElement objectId, JsonElement instanceIds)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(facts);
        if (!facts.MembershipVerified || !facts.ConfigurationSupported)
        {
            return ProjectGeomOutcome.Fail("Unsupported", ProjectGeomEdit.Unsupported);
        }

        if (!UInt(objectId, out ulong id) || id == 0 || instanceIds.ValueKind != JsonValueKind.Array || instanceIds.GetArrayLength() > MaxInstances)
        {
            return ProjectGeomOutcome.Fail("InvalidArgument", ProjectShapeMessage);
        }

        int index = IndexOf(state, id);
        if (index < 0)
        {
            return ProjectGeomOutcome.Fail("InvalidArgument", ProjectGeomEdit.UnknownIdentity);
        }

        DocumentObject obj = state.Objects[index];
        var instances = new List<int>(instanceIds.GetArrayLength());
        foreach (JsonElement e in instanceIds.EnumerateArray())
        {
            if (!UInt(e, out ulong iid) || iid == 0)
            {
                return ProjectGeomOutcome.Fail("InvalidArgument", ProjectShapeMessage);
            }

            int i = obj.Instances.Length - 1;
            while (i >= 0 && obj.Instances[i].Id != iid)
            {
                i--;
            }

            if (i < 0)
            {
                return ProjectGeomOutcome.Fail("InvalidArgument", ProjectGeomEdit.UnknownIdentity);
            }

            instances.Add(i);
        }

        if (Check(state.Objects, index, instances, out SortedSet<int>? selected) is { } refused)
        {
            return ProjectGeomOutcome.Fail(refused);
        }

        foreach (int i in Moved(obj, selected!))
        {
            if (ProjectGeomEdit.MemberPlate(state, obj.Id, obj.Instances[i].Id, out string? memberError) is not { } plate)
            {
                return ProjectGeomOutcome.Fail("InvalidArgument", memberError);
            }

            if (plate.Locked)
            {
                return ProjectGeomOutcome.Fail("InvalidArgument", InstanceTransformEdit.LockedPlateMessage);
            }
        }

        ulong next = state.NextId;
        var moved = new Dictionary<(ulong, ulong), (ulong, ulong)>();
        ImmutableArray<DocumentObject> objects = Split(state.Objects, index, selected!, ref next, moved);
        DocumentState candidate = state with { Objects = objects, NextId = next, Plates = Rename(state.Plates, moved) };
        return ProjectGeomEdit.ValidatePlates(candidate, facts, "ConfigurationInvalid") is { } invalid ? invalid : ProjectGeomOutcome.Ok(candidate);
    }

    // ---- 共用（合并也用）----

    /// <summary>前提：对象在场、实例下标都在场（重复的合一）、对象实例数大于 1（原版 <c>can_set_instance_to_object</c>）、对象没有贴花。<paramref name="selected"/> 为选中的实例下标；
    /// 空表或全部实例时为全部实例。</summary>
    internal static SessionOutcome? Check(ImmutableArray<DocumentObject> objects, int objectIndex, IReadOnlyList<int> instances, out SortedSet<int>? selected)
    {
        selected = null;
        if (objectIndex < 0 || objectIndex >= objects.Length || instances.Any(i => i < 0 || i >= objects[objectIndex].Instances.Length))
        {
            return SessionOutcome.Fail("InvalidArgument", OutsideMessage);
        }

        DocumentObject obj = objects[objectIndex];
        if (obj.Instances.Length < 2)
        {
            return SessionOutcome.Fail("InvalidArgument", SingleInstanceMessage);
        }

        if (DecalGuards.RefuseStructural(obj) is { } decals)
        {
            return decals; // 贴花的派生零件跟着宿主对象（D-DCL-001 4.5，同切割与几何工具）
        }

        selected = instances.Count == 0 ? [.. Enumerable.Range(0, obj.Instances.Length)] : [.. instances];
        return null;
    }

    /// <summary>要移走的实例：整个对象时第 2 个起，否则选中的那些。</summary>
    internal static IEnumerable<int> Moved(DocumentObject obj, SortedSet<int> selected) =>
        selected.Count == obj.Instances.Length ? Enumerable.Range(1, obj.Instances.Length - 1) : selected;

    /// <summary>施行（不查前提）：整个对象时从最后一个实例往前到第 2 个各复制出一个对象；否则复制出一个带着选中实例的对象。新对象依次追加在末尾。<paramref name="moved"/> 不为 null 时记下（原对象 ID，原实例 ID）→（新对象
    /// ID，新实例 ID）。</summary>
    internal static ImmutableArray<DocumentObject> Split(ImmutableArray<DocumentObject> objects, int objectIndex, SortedSet<int> selected, ref ulong next,
        Dictionary<(ulong, ulong), (ulong, ulong)>? moved)
    {
        DocumentObject obj = objects[objectIndex];
        ImmutableArray<DocumentObject>.Builder b = objects.ToBuilder();
        if (selected.Count == obj.Instances.Length)
        {
            for (int i = obj.Instances.Length - 1; i >= 1; i--)
            {
                b.Add(Copy(obj, [i], ref next, moved));
            }

            b[objectIndex] = obj with { Instances = [obj.Instances[0]] };
        }
        else
        {
            b.Add(Copy(obj, selected, ref next, moved));
            b[objectIndex] = obj with { Instances = [.. obj.Instances.Where((_, i) => !selected.Contains(i))] };
        }

        return b.ToImmutable();
    }

    /// <summary>整对象复制（<c>assign_copy</c>），只留 <paramref name="instances"/>（按原次序）；对象、零件、实例都换新 ID。</summary>
    private static DocumentObject Copy(DocumentObject obj, IEnumerable<int> instances, ref ulong next, Dictionary<(ulong, ulong), (ulong, ulong)>? moved)
    {
        ulong oid = next++;
        var volumes = ImmutableArray.CreateBuilder<DocumentVolume>(obj.Volumes.Length);
        foreach (DocumentVolume v in obj.Volumes)
        {
            volumes.Add(v with { Id = next++ });
        }

        var kept = ImmutableArray.CreateBuilder<DocumentInstance>();
        foreach (int i in instances.Order())
        {
            DocumentInstance inst = obj.Instances[i];
            ulong iid = next++;
            kept.Add(inst with { Id = iid });
            moved?.Add((obj.Id, inst.Id), (oid, iid));
        }

        return obj with { Id = oid, Volumes = volumes.MoveToImmutable(), Instances = kept.ToImmutable() };
    }

    /// <summary>盘成员表：被移走的（原对象，原实例）原地换成（新对象，新实例）。</summary>
    internal static ImmutableArray<DocumentPlate> Rename(ImmutableArray<DocumentPlate> plates, IReadOnlyDictionary<(ulong, ulong), (ulong, ulong)> moved)
    {
        if (moved.Count == 0)
        {
            return plates;
        }

        ImmutableArray<DocumentPlate>.Builder b = plates.ToBuilder();
        for (int k = 0; k < b.Count; k++)
        {
            if (b[k].Members is not { } members)
            {
                continue;
            }

            b[k] = b[k] with { Members = [.. members.Select(m => moved.TryGetValue(m, out (ulong, ulong) to) ? to : m)] };
        }

        return b.ToImmutable();
    }

    internal static int IndexOf(DocumentState state, ulong objectId)
    {
        for (int k = 0; k < state.Objects.Length; k++)
        {
            if (state.Objects[k].Id == objectId)
            {
                return k;
            }
        }

        return -1;
    }

    internal static bool UInt(JsonElement value, out ulong n)
    {
        n = 0;
        return value.ValueKind == JsonValueKind.Number && value.GetRawText().All(c => c is >= '0' and <= '9') && value.TryGetUInt64(out n);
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
