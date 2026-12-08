using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using SlicerNet.Core.Mesh;

namespace SlicerNet.Core.Session;

/// <summary>右键菜单的四种单位换算（原版 <c>ConversionType</c>）。</summary>
public enum UnitConversion
{
    /// <summary>Convert from inches：放大 25.4 倍，设英寸标记。</summary>
    FromInches,

    /// <summary>Restore to inches：缩小到 0.0393700787 倍，清英寸标记。</summary>
    ToInches,

    /// <summary>Convert from meters：放大 1000 倍，设米标记。</summary>
    FromMeters,

    /// <summary>Restore to meters：缩小到 0.001 倍，清米标记。</summary>
    ToMeters,
}

/// <summary>model-convert-units 的一次请求（已过形状检查）。目标写法同删除（<see cref="DeleteTarget"/>）。</summary>
public sealed record UnitConvertRequest(UnitConversion Conversion, ImmutableArray<DeleteTarget> Targets, string OwnedPath);

/// <summary>
/// 单位换算（右键菜单的四种换算）。照官方 Snapmaker Orca 2.4.1：有零件目标时换算这几个零件，否则换算各对象（去重升序）的全部零件；要检查的零件里没有一个"已是目标状态"（见 <see cref="Applies"/>）；
/// 网格按单精度乘系数，零件偏移乘系数，按换算种类设或清对应标记、另一标记不动；零件按类型完整排序；对象无条件落床并移到列表末尾（多个对象按原相对次序）。
/// 本库的不同：零件的旋转、缩放、镜像保留，不换算的零件原样保留；不弹"对象太大"的提示；有贴花的对象、锁定盘上的对象拒绝；对象、实例、零件 ID 不变。
/// 换算的零件清掉文字 / SVG 元数据与源偏移、切割对象标成 <see cref="CutState.ConnectorsDropped"/>（同原版：重建的零件不带这两样与连接件标记）。只建候选，不发布。
/// </summary>
public static class UnitConvertEdit
{
    public const string Command = "model-convert-units";

    public const string ProjectCommand = "project-convert-units";

    public const string ShapeMessage =
        "model-convert-units takes conversion (fromInches|toInches|fromMeters|toMeters), targets [{object, instance, volume}] (1..4096) and ownedPath.";

    public const string ProjectShapeMessage =
        "project-convert-units takes conversion (fromInches|toInches|fromMeters|toMeters) and targets [{objectId, instanceId, volumeId}] (1..4096, 0 for all).";

    public const string PathMessage = "model-convert-units requires a new absolute owned .3mf path.";

    public const string OutsideMessage = "Unit conversion target outside model";

    public const string NotApplicableMessage = "Unit conversion does not apply to the selection.";

    public const int MaxTargets = 4096;

    private const int MaxPayloadBytes = 1024 * 1024;

    private static readonly string[] Fields = ["conversion", "targets", "ownedPath"];

    private static readonly string[] TargetFields = ["object", "instance", "volume"];

    private static readonly string[] ProjectTargetFields = ["objectId", "instanceId", "volumeId"];

    /// <summary>换算计划：要换算的对象（下标升序）与每个对象要换算的零件下标（整对象时为全部零件）。</summary>
    internal sealed record Plan(SortedSet<int> Objects, Dictionary<int, SortedSet<int>> Volumes);

    // ---- 原版规则 ----

    /// <summary>系数（单精度）。</summary>
    public static float Factor(UnitConversion conversion) => conversion switch
    {
        UnitConversion.FromInches => 25.4f,
        UnitConversion.ToInches => 0.0393700787f,
        UnitConversion.FromMeters => 1000f,
        UnitConversion.ToMeters => 0.001f,
        _ => throw new ArgumentOutOfRangeException(nameof(conversion)),
    };

    /// <summary>
    /// 这一行对这些零件可用（原版 <c>can_append</c>）：没有一个零件"已是目标状态"——换入英寸时没有已标英寸的、换回英寸时没有未标英寸的，米同理。
    /// 普通零件只给"从英寸""从米"；英寸换算过的给"换回英寸""从米"。
    /// </summary>
    public static bool Applies(IEnumerable<DocumentVolume> volumes, UnitConversion conversion)
    {
        ArgumentNullException.ThrowIfNull(volumes);
        foreach (DocumentVolume v in volumes)
        {
            bool respects = conversion switch
            {
                UnitConversion.FromInches => v.SourceInInches,
                UnitConversion.ToInches => !v.SourceInInches,
                UnitConversion.FromMeters => v.SourceInMeters,
                _ => !v.SourceInMeters,
            };
            if (respects)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>载荷 <c>conversion</c> 的写法。</summary>
    public static UnitConversion? ParseConversion(string? text) => text switch
    {
        "fromInches" => UnitConversion.FromInches,
        "toInches" => UnitConversion.ToInches,
        "fromMeters" => UnitConversion.FromMeters,
        "toMeters" => UnitConversion.ToMeters,
        _ => null,
    };

    // ---- 模型模式 ----

    /// <summary>载荷：恰为 conversion、targets、ownedPath；目标 1..4096 个，各为 {object ≥ 0, instance ≥ -1, volume ≥ -1}；owned 路径须是新的绝对 .3mf 路径、父目录存在。</summary>
    public static UnitConvertRequest? Parse(JsonElement payload, out string? error)
    {
        error = ShapeMessage;
        if (!ExactFields(payload, Fields) || Encoding.UTF8.GetByteCount(payload.GetRawText()) > MaxPayloadBytes
            || payload.GetProperty("conversion") is not { ValueKind: JsonValueKind.String } kind || ParseConversion(kind.GetString()) is not { } conversion
            || payload.GetProperty("targets") is not { ValueKind: JsonValueKind.Array } list || list.GetArrayLength() is 0 or > MaxTargets
            || payload.GetProperty("ownedPath") is not { ValueKind: JsonValueKind.String } owned)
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

        string text = owned.GetString()!;
        error = PathMessage;
        if (string.IsNullOrWhiteSpace(text) || text.Length > 32768 || text.Contains('\0', StringComparison.Ordinal) || !Path.IsPathFullyQualified(text)
            || InstanceTransformEdit.CheckOwnedPath(text, out string? full) is not null)
        {
            return null;
        }

        error = null;
        return new UnitConvertRequest(conversion, targets.ToImmutable(), full!);
    }

    /// <summary>模型模式：盘成员按位置算；所涉对象任一实例在锁定盘上时拒绝。其余见 <see cref="Build"/>。</summary>
    public static SessionOutcome Apply(DocumentState current, UnitConversion conversion, IReadOnlyList<DeleteTarget> targets)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(targets);
        if (Resolve(current.Objects, targets, conversion, out Plan? plan) is { } refused)
        {
            return refused;
        }

        PlateLayout? layout = PlateLayout.TryCreate(current.Config, current.Plates.Length);
        int?[][] membership = InstanceTransformEdit.Membership(current.Objects, layout);
        foreach (int o in plan!.Objects)
        {
            for (int i = 0; i < current.Objects[o].Instances.Length; i++)
            {
                if (InstanceTransformEdit.IsLocked(current, layout, membership[o][i]))
                {
                    return SessionOutcome.Fail("InvalidArgument", InstanceTransformEdit.LockedPlateMessage);
                }
            }
        }

        return Build(current, plan, conversion);
    }

    // ---- 工程模式 ----

    /// <summary>
    /// 工程模式（<c>project-convert-units</c>）：<paramref name="targets"/> 为 [{objectId, instanceId, volumeId}]，instanceId / volumeId 为 0 指全部；
    /// 实体 ID 换成下标后同模型模式。所涉对象的实例的盘取存储的成员表（须唯一），锁定时拒绝；ID 不变，盘成员表不变；最后做各盘设置校验。
    /// </summary>
    public static ProjectGeomOutcome Project(DocumentState state, ProjectFacts facts, JsonElement conversion, JsonElement targets)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(facts);
        if (!facts.MembershipVerified || !facts.ConfigurationSupported)
        {
            return ProjectGeomOutcome.Fail("Unsupported", ProjectGeomEdit.Unsupported);
        }

        if (conversion.ValueKind != JsonValueKind.String || ParseConversion(conversion.GetString()) is not { } kind
            || targets.ValueKind != JsonValueKind.Array || targets.GetArrayLength() is 0 or > MaxTargets)
        {
            return ProjectGeomOutcome.Fail("InvalidArgument", ProjectShapeMessage);
        }

        var list = new List<DeleteTarget>(targets.GetArrayLength());
        foreach (JsonElement t in targets.EnumerateArray())
        {
            if (!ExactFields(t, ProjectTargetFields) || !UInt(t, "objectId", out ulong objectId) || !UInt(t, "instanceId", out ulong instanceId)
                || !UInt(t, "volumeId", out ulong volumeId) || objectId == 0)
            {
                return ProjectGeomOutcome.Fail("InvalidArgument", ProjectShapeMessage);
            }

            if (ModelDeleteEdit.Locate(state, objectId, instanceId, volumeId) is not { } target)
            {
                return ProjectGeomOutcome.Fail("InvalidArgument", ProjectGeomEdit.UnknownIdentity);
            }

            list.Add(target);
        }

        if (Resolve(state.Objects, list, kind, out Plan? plan) is { } refused)
        {
            return ProjectGeomOutcome.Fail(refused);
        }

        foreach (int o in plan!.Objects)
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

        SessionOutcome built = Build(state, plan, kind);
        if (!built.Succeeded || built.State is not { } candidate)
        {
            return ProjectGeomOutcome.Fail(built);
        }

        return ProjectGeomEdit.ValidatePlates(candidate, facts, "ConfigurationInvalid") is { } invalid ? invalid : ProjectGeomOutcome.Ok(candidate);
    }

    // ---- 选区 → 计划 ----

    /// <summary>
    /// 目标 → 计划（<c>get_selection_indexes</c>）：有零件目标时全部目标须是同一对象的零件（原版对象列表不能跨对象多选零件），换算这几个零件；否则换算各对象的全部零件。
    /// 越界、混选回 InvalidArgument；条件（<see cref="Applies"/>）不满足回 InvalidArgument（应用菜单已挡）；有贴花的对象拒绝。
    /// </summary>
    internal static SessionOutcome? Resolve(ImmutableArray<DocumentObject> objects, IReadOnlyList<DeleteTarget> targets, UnitConversion conversion, out Plan? plan)
    {
        plan = null;
        if (targets.Count == 0)
        {
            return SessionOutcome.Fail("InvalidArgument", NotApplicableMessage);
        }

        foreach (DeleteTarget t in targets)
        {
            if (t.ObjectIndex < 0 || t.ObjectIndex >= objects.Length || t.InstanceIndex < -1 || t.VolumeIndex < -1
                || t.InstanceIndex >= objects[t.ObjectIndex].Instances.Length || t.VolumeIndex >= objects[t.ObjectIndex].Volumes.Length)
            {
                return SessionOutcome.Fail("InvalidArgument", OutsideMessage);
            }
        }

        var p = new Plan([], []);
        bool parts = targets.Any(t => t.VolumeIndex >= 0);
        if (parts)
        {
            int o = targets[0].ObjectIndex;
            if (targets.Any(t => t.VolumeIndex < 0 || t.ObjectIndex != o))
            {
                return SessionOutcome.Fail("InvalidArgument", NotApplicableMessage);
            }

            p.Objects.Add(o);
            p.Volumes[o] = [.. targets.Select(t => t.VolumeIndex)];
        }
        else
        {
            foreach (DeleteTarget t in targets)
            {
                if (p.Objects.Add(t.ObjectIndex))
                {
                    p.Volumes[t.ObjectIndex] = [.. Enumerable.Range(0, objects[t.ObjectIndex].Volumes.Length)];
                }
            }
        }

        foreach (int o in p.Objects)
        {
            if (!Applies(p.Volumes[o].Select(v => objects[o].Volumes[v]), conversion))
            {
                return SessionOutcome.Fail("InvalidArgument", NotApplicableMessage);
            }

            if (DecalGuards.RefuseStructural(objects[o]) is { } decals)
            {
                return decals; // 贴花的投影依赖宿主网格（同切割与几何工具）
            }
        }

        plan = p;
        return null;
    }

    // ---------------------------------------------------------------- 施行

    /// <summary>
    /// 换算计划里的零件，收尾各对象（完整排序、切割对象标连接件已丢、无条件落床），再把这些对象按原相对次序移到列表末尾。
    /// 需要判断切割对象而源包读不出时回 IoError，状态不变。
    /// </summary>
    internal static SessionOutcome Build(DocumentState current, Plan plan, UnitConversion conversion)
    {
        IReadOnlyDictionary<int, CutId>? cuts = null;
        if (plan.Objects.Any(o => current.Objects[o] is { SourceObject: > 0, CutState: not CutState.Invalidated }) && current.Source is not null)
        {
            cuts = CutInfo.Table(current, out bool unreadable);
            if (unreadable)
            {
                return SessionOutcome.Fail("IoError", CutInfo.UnreadableMessage);
            }
        }

        float factor = Factor(conversion);
        var converted = new List<DocumentObject>(plan.Objects.Count);
        foreach (int o in plan.Objects)
        {
            DocumentObject obj = current.Objects[o];
            var volumes = obj.Volumes.ToList();
            foreach (int v in plan.Volumes[o])
            {
                volumes[v] = Convert(volumes[v], conversion, factor);
            }

            DecalDerivation.SortVolumes(volumes);
            obj = obj with { Volumes = [.. volumes] };
            if (obj.CutState == CutState.FromSource && cuts is not null && cuts.ContainsKey(obj.SourceObject))
            {
                obj = obj with { CutState = CutState.ConnectorsDropped };
            }

            converted.Add(VolumeReloadEdit.EnsureOnBed(obj));
        }

        ImmutableArray<DocumentObject>.Builder objects = ImmutableArray.CreateBuilder<DocumentObject>(current.Objects.Length);
        for (int o = 0; o < current.Objects.Length; o++)
        {
            if (!plan.Objects.Contains(o))
            {
                objects.Add(current.Objects[o]);
            }
        }

        objects.AddRange(converted);
        return SessionOutcome.Ok(current with { Objects = objects.MoveToImmutable() });
    }

    /// <summary>一个零件：网格按单精度乘系数（<c>scale_geometry_after_creation</c>），零件偏移乘系数（旋转、缩放、镜像保留），设 / 清对应标记，另一标记不动；文字 / SVG
    /// 元数据与源偏移清掉（原版重建的零件不带这两样）。ID、配置、涂色、来源路径不变。</summary>
    internal static DocumentVolume Convert(DocumentVolume volume, UnitConversion conversion, float factor)
    {
        double[] c = volume.Mesh.CoordinatesMm;
        double[] scaled = new double[c.Length];
        for (int k = 0; k < c.Length; k++)
        {
            scaled[k] = (float)((float)c[k] * factor);
        }

        Affine34 t = volume.Transform;
        DocumentVolume result = volume with
        {
            Mesh = new DocumentMesh(scaled, volume.Mesh.Triangles),
            Transform = t with { A03 = t.A03 * factor, A13 = t.A13 * factor, A23 = t.A23 * factor },
            Emboss = null,
            SourceOffset = null,
        };
        return conversion switch
        {
            UnitConversion.FromInches or UnitConversion.ToInches => result with { SourceInInches = conversion == UnitConversion.FromInches },
            _ => result with { SourceInMeters = conversion == UnitConversion.FromMeters },
        };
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
