using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace SlicerNet.Core.Session;

/// <summary>model-invalidate-cut 的一次请求（已过形状检查）：对象下标与 owned 路径。</summary>
public sealed record InvalidateCutRequest(int ObjectIndex, string OwnedPath);

/// <summary>
/// 解除切割关联，照官方 Snapmaker Orca 2.4.1 <c>invalidate_cut_info_for_object</c>：目标对象不是切割对象就不做；场景里所有切割号相等的对象一起解除关联
/// （<see cref="CutState.Invalidated"/>），网格、零件、配置都不变，连接件留作普通零件；存盘时不再写切割段。
/// 本库另加：同组任一对象有实例在锁定盘上时整次拒绝，不做部分解除。只建候选，不发布。
/// </summary>
public static class CutInfoEdit
{
    public const string Command = "model-invalidate-cut";

    public const string ProjectCommand = "project-invalidate-cut";

    public const string ShapeMessage = "model-invalidate-cut takes object (scene summary index) and ownedPath.";

    public const string ProjectShapeMessage = "project-invalidate-cut takes objectId.";

    public const string PathMessage = "model-invalidate-cut requires a new absolute owned .3mf path.";

    public const string OutsideMessage = "Invalidate cut target outside model";

    public const string NotCutMessage = "The object has no cut information.";

    private const int MaxPayloadBytes = 64 * 1024;

    private static readonly string[] Fields = ["object", "ownedPath"];

    /// <summary>载荷：恰为 object（≥ 0 的整数）、ownedPath（新的绝对 .3mf 路径、父目录存在）。</summary>
    public static InvalidateCutRequest? Parse(JsonElement payload, out string? error)
    {
        error = ShapeMessage;
        if (!ExactFields(payload, Fields) || Encoding.UTF8.GetByteCount(payload.GetRawText()) > MaxPayloadBytes
            || payload.GetProperty("object") is not { ValueKind: JsonValueKind.Number } o || !o.TryGetInt32(out int index) || index < 0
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
        return new InvalidateCutRequest(index, full!);
    }

    /// <summary>模型模式：盘成员按位置算；同组任一对象的任一实例在锁定盘上时拒绝。</summary>
    public static SessionOutcome Apply(DocumentState current, int objectIndex)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (Group(current, objectIndex, out SortedSet<int>? group) is { } refused)
        {
            return refused;
        }

        PlateLayout? layout = PlateLayout.TryCreate(current.Config, current.Plates.Length);
        int?[][] membership = InstanceTransformEdit.Membership(current.Objects, layout);
        foreach (int o in group!)
        {
            for (int i = 0; i < current.Objects[o].Instances.Length; i++)
            {
                if (InstanceTransformEdit.IsLocked(current, layout, membership[o][i]))
                {
                    return SessionOutcome.Fail("InvalidArgument", InstanceTransformEdit.LockedPlateMessage);
                }
            }
        }

        return SessionOutcome.Ok(Build(current, group));
    }

    /// <summary>
    /// 工程模式（<c>project-invalidate-cut</c>）：<paramref name="objectId"/> 为对象实体 ID。同组各对象的实例的盘取存储的成员表（须唯一），任一锁定时拒绝；
    /// 盘成员表不变；最后做各盘设置校验。
    /// </summary>
    public static ProjectGeomOutcome Project(DocumentState state, ProjectFacts facts, JsonElement objectId)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(facts);
        if (!facts.MembershipVerified || !facts.ConfigurationSupported)
        {
            return ProjectGeomOutcome.Fail("Unsupported", ProjectGeomEdit.Unsupported);
        }

        if (objectId.ValueKind != JsonValueKind.Number || !objectId.GetRawText().All(c => c is >= '0' and <= '9') || !objectId.TryGetUInt64(out ulong id) || id == 0)
        {
            return ProjectGeomOutcome.Fail("InvalidArgument", ProjectShapeMessage);
        }

        int index = -1;
        for (int k = 0; k < state.Objects.Length && index < 0; k++)
        {
            index = state.Objects[k].Id == id ? k : -1;
        }

        if (index < 0)
        {
            return ProjectGeomOutcome.Fail("InvalidArgument", ProjectGeomEdit.UnknownIdentity);
        }

        if (Group(state, index, out SortedSet<int>? group) is { } refused)
        {
            return ProjectGeomOutcome.Fail(refused);
        }

        foreach (int o in group!)
        {
            DocumentObject obj = state.Objects[o];
            foreach (DocumentInstance inst in obj.Instances)
            {
                if (ProjectGeomEdit.MemberPlate(state, obj.Id, inst.Id, out string? memberError) is not { } plate)
                {
                    return ProjectGeomOutcome.Fail("InvalidArgument", memberError);
                }

                if (plate.Locked)
                {
                    return ProjectGeomOutcome.Fail("InvalidArgument", InstanceTransformEdit.LockedPlateMessage);
                }
            }
        }

        DocumentState candidate = Build(state, group);
        return ProjectGeomEdit.ValidatePlates(candidate, facts, "ConfigurationInvalid") is { } invalid ? invalid : ProjectGeomOutcome.Ok(candidate);
    }

    /// <summary>
    /// 目标对象的切割组：切割号与它相等的全部对象（含它自己，下标升序）。越界回 InvalidArgument；不是切割对象回 InvalidArgument（应用菜单已挡）；
    /// 源包读不出或已变时回 IoError。
    /// </summary>
    internal static SessionOutcome? Group(DocumentState state, int objectIndex, out SortedSet<int>? group)
    {
        group = null;
        if (objectIndex < 0 || objectIndex >= state.Objects.Length)
        {
            return SessionOutcome.Fail("InvalidArgument", OutsideMessage);
        }

        IReadOnlyDictionary<int, CutId>? table = CutInfo.Table(state, out bool unreadable);
        if (unreadable)
        {
            return SessionOutcome.Fail("IoError", CutInfo.UnreadableMessage);
        }

        if (Id(state.Objects[objectIndex], table!) is not { } id)
        {
            return SessionOutcome.Fail("InvalidArgument", NotCutMessage);
        }

        var g = new SortedSet<int>();
        for (int o = 0; o < state.Objects.Length; o++)
        {
            if (Id(state.Objects[o], table!) == id)
            {
                g.Add(o);
            }
        }

        group = g;
        return null;

        static CutId? Id(DocumentObject o, IReadOnlyDictionary<int, CutId> table) =>
            o.CutState != CutState.Invalidated && o.SourceObject > 0 && table.TryGetValue(o.SourceObject, out CutId id) ? id : null;
    }

    /// <summary>把 <paramref name="group"/> 的对象标成 <see cref="CutState.Invalidated"/>；其余不变。</summary>
    internal static DocumentState Build(DocumentState state, IEnumerable<int> group)
    {
        ImmutableArray<DocumentObject>.Builder objects = state.Objects.ToBuilder();
        foreach (int o in group)
        {
            objects[o] = objects[o] with { CutState = CutState.Invalidated };
        }

        return state with { Objects = objects.ToImmutable() };
    }

    private static bool ExactFields(JsonElement value, string[] fields)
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
