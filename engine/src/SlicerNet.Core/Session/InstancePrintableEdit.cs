using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace SlicerNet.Core.Session;

/// <summary>可打印开关的一个目标（场景摘要下标）：<see cref="InstanceIndex"/> 为 -1 指该对象的全部实例。</summary>
public readonly record struct PrintableTarget(int ObjectIndex, int InstanceIndex);

/// <summary>model-instance-printable 的一次请求（已过形状检查）。</summary>
public sealed record InstancePrintableRequest(ImmutableArray<PrintableTarget> Targets, bool Printable, string OwnedPath);

/// <summary>
/// 实例的可打印开关（右键菜单 Printable），照官方 Snapmaker Orca 2.4.1（<c>toggle_printable_state</c>、<c>Selection::set_printable</c>）。取值与范围由应用算好后发来，
/// 本命令只把 <see cref="InstancePrintableRequest.Targets"/> 的实例置为 <see cref="InstancePrintableRequest.Printable"/>。切片跳过不可打印的实例，3MF 写 build
/// 项的 <c>printable</c>。
/// 本库另加：所涉实例在锁定盘上时拒绝（同 <see cref="InstanceTransformEdit.LockedPlateMessage"/>）；整次原子；全部不变时状态不变（<c>changed: false</c>）。只建候选，不发布。
/// </summary>
public static class InstancePrintableEdit
{
    public const string Command = "model-instance-printable";

    public const string ProjectCommand = "project-instance-printable";

    public const string ShapeMessage = "model-instance-printable takes targets [{object, instance}] (1..4096), printable (boolean) and ownedPath.";

    public const string ProjectShapeMessage = "project-instance-printable takes targets [{objectId, instanceId}] (1..4096, instanceId 0 for all instances) and printable (boolean).";

    public const string PathMessage = "model-instance-printable requires a new absolute owned .3mf path.";

    public const string OutsideMessage = "Printable target outside model";

    public const int MaxTargets = 4096;

    private const int MaxPayloadBytes = 1024 * 1024;

    private static readonly string[] Fields = ["targets", "printable", "ownedPath"];

    private static readonly string[] TargetFields = ["object", "instance"];

    private static readonly string[] ProjectTargetFields = ["objectId", "instanceId"];

    // ---- 模型模式 ----

    /// <summary>载荷：恰为 targets、printable、ownedPath；目标 1..4096 个，各为 {object ≥ 0, instance ≥ -1}；owned 路径须是新的绝对 .3mf 路径、父目录存在。</summary>
    public static InstancePrintableRequest? Parse(JsonElement payload, out string? error)
    {
        error = ShapeMessage;
        if (!ExactFields(payload, Fields) || Encoding.UTF8.GetByteCount(payload.GetRawText()) > MaxPayloadBytes
            || payload.GetProperty("targets") is not { ValueKind: JsonValueKind.Array } list || list.GetArrayLength() is 0 or > MaxTargets
            || payload.GetProperty("printable") is not { ValueKind: JsonValueKind.True or JsonValueKind.False } value
            || payload.GetProperty("ownedPath") is not { ValueKind: JsonValueKind.String } owned)
        {
            return null;
        }

        var targets = ImmutableArray.CreateBuilder<PrintableTarget>(list.GetArrayLength());
        foreach (JsonElement t in list.EnumerateArray())
        {
            if (!ExactFields(t, TargetFields) || !Int(t, "object", 0, out int o) || !Int(t, "instance", -1, out int i))
            {
                return null;
            }

            targets.Add(new PrintableTarget(o, i));
        }

        string text = owned.GetString()!;
        error = PathMessage;
        if (string.IsNullOrWhiteSpace(text) || text.Length > 32768 || text.Contains('\0', StringComparison.Ordinal) || !Path.IsPathFullyQualified(text)
            || InstanceTransformEdit.CheckOwnedPath(text, out string? full) is not null)
        {
            return null;
        }

        error = null;
        return new InstancePrintableRequest(targets.ToImmutable(), value.ValueKind == JsonValueKind.True, full!);
    }

    /// <summary>模型模式：把 <paramref name="request"/> 的实例置为其值。盘成员按位置算；所涉实例在锁定盘上时拒绝。没有实例的值变化时 <paramref name="changed"/> 为 false。</summary>
    public static SessionOutcome Apply(DocumentState current, IReadOnlyList<PrintableTarget> targets, bool printable, out bool changed)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(targets);
        changed = false;
        if (Resolve(current.Objects, targets) is not { } touched)
        {
            return SessionOutcome.Fail("InvalidArgument", OutsideMessage);
        }

        PlateLayout? layout = PlateLayout.TryCreate(current.Config, current.Plates.Length);
        int?[][] membership = InstanceTransformEdit.Membership(current.Objects, layout);
        foreach ((int o, int i) in touched)
        {
            if (InstanceTransformEdit.IsLocked(current, layout, membership[o][i]))
            {
                return SessionOutcome.Fail("InvalidArgument", InstanceTransformEdit.LockedPlateMessage);
            }
        }

        DocumentState next = Build(current, touched, printable);
        changed = !ReferenceEquals(next, current);
        return SessionOutcome.Ok(next);
    }

    // ---- 工程模式 ----

    /// <summary>工程模式（<c>project-instance-printable</c>）：<paramref name="targets"/> 为 [{objectId, instanceId}]，instanceId 为 0 指全部实例。
    /// 盘取存储的成员表（须唯一），锁定时拒绝；没有变化时也提交（修订号照常 +1）。</summary>
    public static ProjectGeomOutcome Project(DocumentState state, ProjectFacts facts, JsonElement targets, JsonElement printable)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(facts);
        if (!facts.MembershipVerified || !facts.ConfigurationSupported)
        {
            return ProjectGeomOutcome.Fail("Unsupported", ProjectGeomEdit.Unsupported);
        }

        if (targets.ValueKind != JsonValueKind.Array || targets.GetArrayLength() is 0 or > MaxTargets
            || printable.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            return ProjectGeomOutcome.Fail("InvalidArgument", ProjectShapeMessage);
        }

        var list = new List<PrintableTarget>(targets.GetArrayLength());
        foreach (JsonElement t in targets.EnumerateArray())
        {
            if (!ExactFields(t, ProjectTargetFields) || !UInt(t, "objectId", out ulong objectId) || !UInt(t, "instanceId", out ulong instanceId) || objectId == 0)
            {
                return ProjectGeomOutcome.Fail("InvalidArgument", ProjectShapeMessage);
            }

            int o = -1, i = -1;
            for (int k = 0; k < state.Objects.Length && o < 0; k++)
            {
                o = state.Objects[k].Id == objectId ? k : -1;
            }

            if (o >= 0 && instanceId != 0)
            {
                i = -2;
                for (int k = 0; k < state.Objects[o].Instances.Length && i < 0; k++)
                {
                    i = state.Objects[o].Instances[k].Id == instanceId ? k : -2;
                }
            }

            if (o < 0 || i < -1)
            {
                return ProjectGeomOutcome.Fail("InvalidArgument", ProjectGeomEdit.UnknownIdentity);
            }

            list.Add(new PrintableTarget(o, i));
        }

        SortedSet<(int Object, int Instance)> touched = Resolve(state.Objects, list)!;
        foreach ((int o, int i) in touched)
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

        DocumentState candidate = Build(state, touched, printable.ValueKind == JsonValueKind.True);
        return ProjectGeomEdit.ValidatePlates(candidate, facts, "ConfigurationInvalid") is { } invalid ? invalid : ProjectGeomOutcome.Ok(candidate);
    }

    // ---------------------------------------------------------------- 施行

    /// <summary>目标展开为 (对象, 实例) 集合；越界时为 null。</summary>
    internal static SortedSet<(int Object, int Instance)>? Resolve(ImmutableArray<DocumentObject> objects, IReadOnlyList<PrintableTarget> targets)
    {
        var touched = new SortedSet<(int, int)>();
        foreach (PrintableTarget t in targets)
        {
            if (t.ObjectIndex < 0 || t.ObjectIndex >= objects.Length || t.InstanceIndex < -1 || t.InstanceIndex >= objects[t.ObjectIndex].Instances.Length)
            {
                return null;
            }

            if (t.InstanceIndex >= 0)
            {
                touched.Add((t.ObjectIndex, t.InstanceIndex));
                continue;
            }

            for (int i = 0; i < objects[t.ObjectIndex].Instances.Length; i++)
            {
                touched.Add((t.ObjectIndex, i));
            }
        }

        return touched;
    }

    /// <summary>把 <paramref name="touched"/> 的实例置为 <paramref name="printable"/>；没有变化时返回 <paramref name="current"/> 本身。实例 ID 与变换不变。</summary>
    internal static DocumentState Build(DocumentState current, SortedSet<(int Object, int Instance)> touched, bool printable)
    {
        ImmutableArray<DocumentObject>.Builder? objects = null;
        foreach (IGrouping<int, (int Object, int Instance)> group in touched.GroupBy(x => x.Object))
        {
            DocumentObject obj = current.Objects[group.Key];
            ImmutableArray<DocumentInstance>.Builder? instances = null;
            foreach ((_, int i) in group)
            {
                if (obj.Instances[i].Printable == printable)
                {
                    continue;
                }

                instances ??= obj.Instances.ToBuilder();
                instances[i] = obj.Instances[i] with { Printable = printable };
            }

            if (instances is null)
            {
                continue;
            }

            objects ??= current.Objects.ToBuilder();
            objects[group.Key] = obj with { Instances = instances.ToImmutable() };
        }

        return objects is null ? current : current with { Objects = objects.ToImmutable() };
    }

    // ---- 小工具 ----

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

    private static bool Int(JsonElement value, string key, int min, out int n)
    {
        n = 0;
        JsonElement v = value.GetProperty(key);
        return v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out n) && n >= min;
    }

    private static bool UInt(JsonElement value, string key, out ulong n)
    {
        n = 0;
        JsonElement v = value.GetProperty(key);
        return v.ValueKind == JsonValueKind.Number && v.GetRawText().All(c => c is >= '0' and <= '9') && v.TryGetUInt64(out n);
    }
}
