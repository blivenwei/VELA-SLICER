using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using SlicerNet.Core.Geometry;
using SlicerNet.Core.Mdl;
using SlicerNet.Core.Mesh;

namespace SlicerNet.Core.Session;

/// <summary>体编辑的操作：新增一个或多个体，或改一个体的类型；改对象或体的名字。</summary>
public enum VolumeEditOp
{
    Add,
    Type,
    Name,
}

/// <summary>
/// 一次体编辑（已过形状检查）。<see cref="Add"/>：<see cref="ObjectIndex"/>、<see cref="InstanceIndex"/>，来源为 <see cref="Shape"/>（基本体）或 <see cref="Paths"/>（文件）；
/// <see cref="VolumeEditOp.Type"/>：<see cref="ObjectIndex"/>、<see cref="VolumeIndex"/>。<see cref="OwnedPath"/> 只在模型模式有。
/// </summary>
public sealed record VolumeEditRequest(
    VolumeEditOp Op, int ObjectIndex, int InstanceIndex, int VolumeIndex, DocumentVolumeType Type, string? Shape, ImmutableArray<string> Paths, string OwnedPath)
{
    public bool Add => Op == VolumeEditOp.Add;

    /// <summary>与 <see cref="Paths"/> 同序的用户文件真实路径（可选字段 <c>sourceFiles</c>，应用读的是自己的副本时给）；缺省为空，此时来源路径与名字取 <see cref="Paths"/>。</summary>
    public ImmutableArray<string> SourceFiles { get; init; } = [];

    /// <summary>粘贴零件：剪贴板快照里要复制的零件；有它时 <see cref="Shape"/> 为 null、<see cref="Paths"/> 为空，<see cref="Type"/> 不用。</summary>
    public VolumeClipboard? Clipboard { get; init; }

    /// <summary>改名：新名字；<see cref="VolumeIndex"/> 为 -1 时改对象。</summary>
    public string? NewName { get; init; }
}

/// <summary>粘贴零件的来源（官方 2.4.1 <c>Selection::paste_volumes_from_clipboard</c>）：快照 3MF 的绝对路径、其中的对象与实例序号、该对象的零件序号（1..64
/// 个、不重复），以及应用给的"剪贴板源对象就是目标对象"。</summary>
public sealed record VolumeClipboard(string Path, int ObjectIndex, int InstanceIndex, ImmutableArray<int> Volumes, bool SameObject)
{
    /// <summary>粘进来的零件耗材号上限：工程模式为目标对象各实例所在盘的 <c>FilamentIdLimit</c> 最小值；null 时按会话配置。</summary>
    public int? FilamentLimit { get; init; }
}

/// <summary>
/// 新增体与改体类型。照官方 Snapmaker Orca 2.4.1 GUI_ObjectList.cpp：
/// <list type="bullet">
/// <item>基本体：边长 0.1 × 床包围盒长边；网格绕自身包围盒中心居中；体变换为所选实例线性部分的逆，中心放在 (实例包围盒.max.x + 半宽, .min.y + 半深, .min.z + 半高)（包围盒只算模型零件）；名称
/// <c>Generic-&lt;名称&gt;</c>；不烘焙实例变换。</item>
/// <item>Load...：每个文件里全部对象、全部实例的模型零件合成一个网格成为一个体，居中；名称为文件名；体偏移 = 新体源偏移 − 对象第一个体源偏移；文件只有一个对象一个体时源偏移取该体的，否则取合并网格的居中位移。任一文件读不出整条失败。</item>
/// <item>耗材：零件取对象的 <c>extruder</c>（对象有该键时），否则 0；非零件为 0。改类型：最后一个模型零件不能改；文字 / SVG 体只能在 0–2 之间；只改类型、不清参数。完成后体列表按类型稳定排序。</item>
/// </list>
/// 本库另加的拒绝：带贴花的对象、锁定盘上的对象、精确接缝体与贴花派生体改类型。只建候选，不发布。
/// </summary>
public static class VolumeEdit
{
    public const string Command = "volume-edit";

    public const string ProjectCommand = "project-volume-edit";

    public const string ShapeMessage =
        "volume-edit takes op \"add\" with object, instance, type 0..4 and source, or op \"type\" with object, volume and type 0..4, and ownedPath.";

    public const string ProjectShapeMessage =
        "project-volume-edit edit takes op \"add\" with objectId, instanceId, type 0..4 and source, or op \"type\" with objectId, volumeId and type 0..4.";

    public const string SourceMessage =
        "Volume source must be {kind:\"primitive\", shape: Cube|Cylinder|Sphere|Cone|Disc|Torus} or {kind:\"files\", paths: 1..64 absolute paths, optional sourceFiles: as many absolute paths}"
        + " or {kind:\"clipboard\", path, object, instance, volumes: 1..64 distinct part indices, sameObject}.";

    /// <summary>剪贴板快照里找不到所指的对象、实例或零件。</summary>
    public const string ClipboardMessage = "Clipboard parts are not in the clipboard snapshot";

    public const string OutsideMessage = "Volume edit target outside model";

    /// <summary>原版文字。</summary>
    public const string LastSolidPartMessage = "The type of the last solid object part is not to be changed.";

    public const string TextTypeMessage = "A text or SVG part can only be a part, a negative part or a modifier.";

    public const string SeamTypeMessage = "Precise seam volumes cannot change type.";

    public const string NoBedMessage = "Printer has no valid bed polygon";

    public const string NoGeometryMessage = "Model file has no objects";

    public const int MaxPaths = 64;

    /// <summary>改名的名字不合（原版 <c>Plater::show_illegal_characters_warning</c> 的英文部分）。</summary>
    public const string NameMessage = "Invalid name, the following characters are not allowed: <>:/\\|?*\"";

    /// <summary>名字的长度上限（UTF-16 单元）。</summary>
    public const int MaxNameLength = 1024;

    private const int MaxPayloadBytes = 1024 * 1024;

    private static readonly string[] AddFields = ["op", "object", "instance", "type", "source", "ownedPath"];

    private static readonly string[] TypeFields = ["op", "object", "volume", "type", "ownedPath"];

    private static readonly string[] ProjectAddFields = ["op", "objectId", "instanceId", "type", "source"];

    private static readonly string[] ProjectTypeFields = ["op", "objectId", "volumeId", "type"];

    private static readonly string[] NameObjectFields = ["op", "object", "name", "ownedPath"];

    private static readonly string[] NameVolumeFields = ["op", "object", "volume", "name", "ownedPath"];

    private static readonly string[] ProjectNameObjectFields = ["op", "objectId", "name"];

    private static readonly string[] ProjectNameVolumeFields = ["op", "objectId", "volumeId", "name"];

    // ---------------------------------------------------------------- 载荷

    /// <summary>
    /// 模型模式载荷：<c>{op:"add", object, instance, type, source, ownedPath}</c> 或 <c>{op:"type", object, volume, type, ownedPath}</c>（下标为场景摘要下标）。
    /// 字段恰好这些、不重复；owned 路径须是新的绝对 .3mf 路径（同 <c>model-delete</c>）。
    /// </summary>
    public static VolumeEditRequest? Parse(JsonElement payload, out string? error)
    {
        error = ShapeMessage;
        if (payload.ValueKind != JsonValueKind.Object || Encoding.UTF8.GetByteCount(payload.GetRawText()) > MaxPayloadBytes
            || !payload.TryGetProperty("op", out JsonElement opValue) || opValue.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        bool add = opValue.ValueEquals("add");
        if (opValue.ValueEquals("name"))
        {
            return ParseName(payload, out error);
        }

        if (!add && !opValue.ValueEquals("type"))
        {
            return null;
        }

        if (!ExactFields(payload, add ? AddFields : TypeFields) || !Int(payload, "object", out int o) || !Type(payload, out DocumentVolumeType type)
            || payload.GetProperty("ownedPath") is not { ValueKind: JsonValueKind.String } owned)
        {
            return null;
        }

        int i = -1, v = -1;
        string? shape = null;
        ImmutableArray<string> paths = [], sourceFiles = [];
        VolumeClipboard? clipboard = null;
        if (add)
        {
            if (!Int(payload, "instance", out i))
            {
                return null;
            }

            if (!Source(payload.GetProperty("source"), out shape, out paths, out sourceFiles, out clipboard))
            {
                error = SourceMessage;
                return null;
            }
        }
        else if (!Int(payload, "volume", out v))
        {
            return null;
        }

        string text = owned.GetString()!;
        if (string.IsNullOrWhiteSpace(text) || text.Length > 32768 || text.Contains('\0', StringComparison.Ordinal) || !Path.IsPathFullyQualified(text)
            || InstanceTransformEdit.CheckOwnedPath(text, out string? full) is { } bad)
        {
            error = "volume-edit requires a new absolute owned .3mf path.";
            return null;
        }

        error = null;
        return new VolumeEditRequest(add ? VolumeEditOp.Add : VolumeEditOp.Type, o, i, v, type, shape, paths, full!) { SourceFiles = sourceFiles, Clipboard = clipboard };
    }

    /// <summary>模型模式改名：<c>{op:"name", object, name, ownedPath}</c> 或 <c>{op:"name", object, volume, name, ownedPath}</c>。</summary>
    private static VolumeEditRequest? ParseName(JsonElement payload, out string? error)
    {
        error = ShapeMessage;
        bool volume = payload.TryGetProperty("volume", out _);
        int v = -1;
        if (!ExactFields(payload, volume ? NameVolumeFields : NameObjectFields) || !Int(payload, "object", out int o) || (volume && !Int(payload, "volume", out v))
            || payload.GetProperty("name") is not { ValueKind: JsonValueKind.String } nameValue
            || payload.GetProperty("ownedPath") is not { ValueKind: JsonValueKind.String } owned)
        {
            return null;
        }

        string name = nameValue.GetString()!;
        if (!ValidName(name))
        {
            error = NameMessage;
            return null;
        }

        string text = owned.GetString()!;
        if (string.IsNullOrWhiteSpace(text) || text.Length > 32768 || text.Contains('\0', StringComparison.Ordinal) || !Path.IsPathFullyQualified(text)
            || InstanceTransformEdit.CheckOwnedPath(text, out string? full) is not null)
        {
            error = "volume-edit requires a new absolute owned .3mf path.";
            return null;
        }

        error = null;
        return new VolumeEditRequest(VolumeEditOp.Name, o, -1, v, DocumentVolumeType.ModelPart, null, [], full!) { NewName = name };
    }

    /// <summary>名字可用：不全是空白、不含 NUL、不超过 <see cref="MaxNameLength"/>，不含原版 <c>has_illegal_filename_characters</c> 的字符
    /// <c>&lt;&gt;:/\|?*"</c> 与五个转义串。</summary>
    public static bool ValidName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > MaxNameLength || name.Contains('\0', StringComparison.Ordinal)
            || name.IndexOfAny(['<', '>', ':', '/', '\\', '|', '?', '*', '"']) >= 0)
        {
            return false;
        }

        foreach (string escape in IllegalEscapes)
        {
            if (name.Contains(escape, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static readonly string[] IllegalEscapes = ["&lt;", "&gt;", "&amp;", "&quot;", "&apos;"];

    // ---- 模型模式 ----

    /// <summary>
    /// 模型模式：对 <paramref name="current"/> 施行 <paramref name="request"/>。所涉对象的任一实例在锁定盘上时拒绝（盘成员按位置算）。
    /// 成功时 <paramref name="volumes"/> 为新体（新增）或所改体（改类型）的会话 ID；改类型而类型相同时 <paramref name="changed"/> 为 false、状态不变。
    /// </summary>
    public static SessionOutcome Apply(DocumentState current, VolumeEditRequest request, CancellationToken cancel, out ImmutableArray<ulong> volumes, out bool changed)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(request);
        volumes = [];
        changed = false;
        if (Target(current.Objects, request) is { } outside)
        {
            return outside;
        }

        PlateLayout? layout = PlateLayout.TryCreate(current.Config, current.Plates.Length);
        DocumentObject obj = current.Objects[request.ObjectIndex];
        foreach (DocumentInstance inst in obj.Instances)
        {
            // 改名不看盘锁（原版改名不受锁定盘限制）。
            if (request.Op != VolumeEditOp.Name && InstanceTransformEdit.IsLocked(current, layout, layout?.PlateOf(obj, inst)))
            {
                return SessionOutcome.Fail("InvalidArgument", InstanceTransformEdit.LockedPlateMessage);
            }
        }

        return Build(current, request, cancel, out volumes, out changed);
    }

    // ---- 工程模式 ----

    /// <summary>
    /// 工程模式（<c>project-volume-edit</c>）：<paramref name="edit"/> 为 <c>{op:"add", objectId, instanceId, type, source}</c> 或 <c>{op:"type", objectId, volumeId, type}</c>（实体 ID）。
    /// 实体换成下标后同模型模式；对象任一实例没有唯一的成员盘或在锁定盘上时拒绝。盘成员不变（实例不变），最后做各盘设置校验。
    /// </summary>
    public static ProjectGeomOutcome Project(DocumentState state, ProjectFacts facts, JsonElement edit, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(facts);
        if (!facts.MembershipVerified || !facts.ConfigurationSupported)
        {
            return ProjectGeomOutcome.Fail("Unsupported", ProjectGeomEdit.Unsupported);
        }

        if (ParseProject(state, edit, out string? error) is not { } request)
        {
            return ProjectGeomOutcome.Fail("InvalidArgument", error);
        }

        DocumentObject obj = state.Objects[request.ObjectIndex];
        if (request.Op == VolumeEditOp.Name)
        {
            // 改名只改名字：不看盘成员与盘锁，盘设置不受影响。
            SessionOutcome renamed = Build(state, request, cancel, out _, out _);
            return renamed.Succeeded && renamed.State is { } named ? ProjectGeomOutcome.Ok(named) : ProjectGeomOutcome.Fail(renamed);
        }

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

        // 粘贴零件的耗材号上限：零件属于对象，各实例共用，取各实例所在盘的盘配置的最小值。
        if (request.Clipboard is { } clip)
        {
            int limit = int.MaxValue;
            foreach (DocumentInstance inst in obj.Instances)
            {
                DocumentPlate plate = ProjectGeomEdit.MemberPlate(state, obj.Id, inst.Id, out _)!;
                if (ProjectLoad.PlateConfiguration(state, facts, plate.EntityId, out string code, out string? message) is not { } config)
                {
                    return ProjectGeomOutcome.Fail(code, message);
                }

                limit = Math.Min(limit, MixedFilamentEdit.FilamentIdLimit(config));
            }

            request = request with { Clipboard = clip with { FilamentLimit = limit == int.MaxValue ? null : limit } };
        }

        SessionOutcome built = Build(state, request, cancel, out _, out _);
        if (!built.Succeeded || built.State is not { } candidate)
        {
            return ProjectGeomOutcome.Fail(built);
        }

        return ProjectGeomEdit.ValidatePlates(candidate, facts, "ConfigurationInvalid") is { } invalid ? invalid : ProjectGeomOutcome.Ok(candidate);
    }

    /// <summary>工程载荷的 <c>edit</c>：字段恰好为该 op 的那些；实体 ID 为非零无符号整数，找不到回 <see cref="ProjectGeomEdit.UnknownIdentity"/>。</summary>
    private static VolumeEditRequest? ParseProject(DocumentState state, JsonElement edit, out string? error)
    {
        error = ProjectShapeMessage;
        if (edit.ValueKind != JsonValueKind.Object || !edit.TryGetProperty("op", out JsonElement opValue) || opValue.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        bool add = opValue.ValueEquals("add");
        if (opValue.ValueEquals("name"))
        {
            return ParseProjectName(state, edit, out error);
        }

        if ((!add && !opValue.ValueEquals("type")) || !ExactFields(edit, add ? ProjectAddFields : ProjectTypeFields)
            || !UInt(edit, "objectId", out ulong objectId) || !Type(edit, out DocumentVolumeType type))
        {
            return null;
        }

        ulong subId;
        string? shape = null;
        ImmutableArray<string> paths = [], sourceFiles = [];
        VolumeClipboard? clipboard = null;
        if (add)
        {
            if (!UInt(edit, "instanceId", out subId))
            {
                return null;
            }

            if (!Source(edit.GetProperty("source"), out shape, out paths, out sourceFiles, out clipboard))
            {
                error = SourceMessage;
                return null;
            }
        }
        else if (!UInt(edit, "volumeId", out subId))
        {
            return null;
        }

        error = ProjectGeomEdit.UnknownIdentity;
        for (int o = 0; o < state.Objects.Length; o++)
        {
            DocumentObject obj = state.Objects[o];
            if (obj.Id != objectId)
            {
                continue;
            }

            int sub = -1;
            int count = add ? obj.Instances.Length : obj.Volumes.Length;
            for (int k = 0; k < count && sub < 0; k++)
            {
                sub = (add ? obj.Instances[k].Id : obj.Volumes[k].Id) == subId ? k : -1;
            }

            if (sub < 0)
            {
                return null;
            }

            error = null;
            return new VolumeEditRequest(add ? VolumeEditOp.Add : VolumeEditOp.Type, o, add ? sub : -1, add ? -1 : sub, type, shape, paths, string.Empty)
            {
                SourceFiles = sourceFiles,
                Clipboard = clipboard,
            };
        }

        return null;
    }

    /// <summary>工程改名：<c>{op:"name", objectId, name}</c> 或 <c>{op:"name", objectId, volumeId, name}</c>。</summary>
    private static VolumeEditRequest? ParseProjectName(DocumentState state, JsonElement edit, out string? error)
    {
        error = ProjectShapeMessage;
        bool volume = edit.TryGetProperty("volumeId", out _);
        ulong volumeId = 0;
        if (!ExactFields(edit, volume ? ProjectNameVolumeFields : ProjectNameObjectFields) || !UInt(edit, "objectId", out ulong objectId)
            || (volume && !UInt(edit, "volumeId", out volumeId)) || edit.GetProperty("name") is not { ValueKind: JsonValueKind.String } nameValue)
        {
            return null;
        }

        string name = nameValue.GetString()!;
        if (!ValidName(name))
        {
            error = NameMessage;
            return null;
        }

        error = ProjectGeomEdit.UnknownIdentity;
        for (int o = 0; o < state.Objects.Length; o++)
        {
            DocumentObject obj = state.Objects[o];
            if (obj.Id != objectId)
            {
                continue;
            }

            int v = -1;
            if (volume)
            {
                for (int k = 0; k < obj.Volumes.Length && v < 0; k++)
                {
                    v = obj.Volumes[k].Id == volumeId ? k : -1;
                }

                if (v < 0)
                {
                    return null;
                }
            }

            error = null;
            return new VolumeEditRequest(VolumeEditOp.Name, o, -1, v, DocumentVolumeType.ModelPart, null, [], string.Empty) { NewName = name };
        }

        return null;
    }

    // ---------------------------------------------------------------- 施行

    private static SessionOutcome? Target(ImmutableArray<DocumentObject> objects, VolumeEditRequest r)
    {
        if (r.ObjectIndex < 0 || r.ObjectIndex >= objects.Length)
        {
            return SessionOutcome.Fail("InvalidArgument", OutsideMessage);
        }

        DocumentObject obj = objects[r.ObjectIndex];
        if (r.Op == VolumeEditOp.Name)
        {
            return r.VolumeIndex >= obj.Volumes.Length ? SessionOutcome.Fail("InvalidArgument", OutsideMessage) : null;
        }

        return r.Add
            ? r.InstanceIndex < 0 || r.InstanceIndex >= obj.Instances.Length ? SessionOutcome.Fail("InvalidArgument", OutsideMessage) : null
            : r.VolumeIndex < 0 || r.VolumeIndex >= obj.Volumes.Length ? SessionOutcome.Fail("InvalidArgument", OutsideMessage) : null;
    }

    internal static SessionOutcome Build(DocumentState current, VolumeEditRequest request, CancellationToken cancel, out ImmutableArray<ulong> volumes, out bool changed)
    {
        volumes = [];
        changed = false;
        if (Target(current.Objects, request) is { } outside)
        {
            return outside;
        }

        DocumentObject obj = current.Objects[request.ObjectIndex];
        if (request.Op == VolumeEditOp.Name)
        {
            return Rename(current, request, out volumes, out changed);
        }

        if (DecalGuards.HasDecals(obj))
        {
            return SessionOutcome.Fail("InvalidArgument", DecalGuards.StructuralMessage);
        }

        return request.Add ? Add(current, request, cancel, out volumes, out changed) : ChangeType(current, request, out volumes, out changed);
    }

    /// <summary>改名（原版 <c>ObjectList::update_name_in_model</c>）：对象改名时它只有一个体则体同名；贴花派生零件不能改；名字相同时什么也不做。</summary>
    private static SessionOutcome Rename(DocumentState current, VolumeEditRequest request, out ImmutableArray<ulong> volumes, out bool changed)
    {
        DocumentObject obj = current.Objects[request.ObjectIndex];
        string name = request.NewName!;
        volumes = [];
        changed = false;
        DocumentObject edited;
        if (request.VolumeIndex < 0)
        {
            if (obj.Name == name && (obj.Volumes.Length != 1 || obj.Volumes[0].Name == name))
            {
                return SessionOutcome.Ok(current);
            }

            edited = obj with { Name = name };
            if (obj.Volumes.Length == 1)
            {
                edited = edited with { Volumes = [obj.Volumes[0] with { Name = name }] };
            }
        }
        else
        {
            DocumentVolume volume = obj.Volumes[request.VolumeIndex];
            volumes = [volume.Id];
            if (volume.Derived is not null)
            {
                return SessionOutcome.Fail("InvalidArgument", DecalGuards.DerivedPartMessage);
            }

            if (volume.Name == name)
            {
                return SessionOutcome.Ok(current);
            }

            edited = obj with { Volumes = obj.Volumes.SetItem(request.VolumeIndex, volume with { Name = name }) };
            changed = true;
            // 零件改名同步到装配模型（原版 sync_assemble_volume_name）。
            return SessionOutcome.Ok(AssemblyEdit.PropagateVolumeName(volume.PartGuid, name, current with { Objects = current.Objects.SetItem(request.ObjectIndex, edited) }));
        }

        changed = true;
        return SessionOutcome.Ok(current with { Objects = current.Objects.SetItem(request.ObjectIndex, edited) });
    }

    private static SessionOutcome ChangeType(DocumentState current, VolumeEditRequest request, out ImmutableArray<ulong> volumes, out bool changed)
    {
        DocumentObject obj = current.Objects[request.ObjectIndex];
        DocumentVolume volume = obj.Volumes[request.VolumeIndex];
        volumes = [volume.Id];
        changed = false;
        if (volume.Derived is not null)
        {
            return SessionOutcome.Fail("InvalidArgument", DecalGuards.DerivedPartMessage);
        }

        if (volume.Type > DocumentVolumeType.SupportEnforcer)
        {
            return SessionOutcome.Fail("InvalidArgument", SeamTypeMessage);
        }

        // 原版先查"最后一个模型零件"，再给选项（文字 / SVG 体没有支撑两项），选的与原来相同时什么也不做。
        if (volume.Type == DocumentVolumeType.ModelPart && obj.Volumes.Count(x => x.Type == DocumentVolumeType.ModelPart) == 1
            && request.Type != DocumentVolumeType.ModelPart)
        {
            return SessionOutcome.Fail("InvalidArgument", LastSolidPartMessage);
        }

        if (volume.Emboss is not null && request.Type > DocumentVolumeType.ParameterModifier)
        {
            return SessionOutcome.Fail("InvalidArgument", TextTypeMessage);
        }

        if (request.Type == volume.Type)
        {
            return SessionOutcome.Ok(current);
        }

        var list = obj.Volumes.ToList();
        list[request.VolumeIndex] = volume with { Type = request.Type };
        DecalDerivation.SortVolumes(list);
        changed = true;
        DocumentObject edited = obj with { Volumes = [.. list] };
        return SessionOutcome.Ok(current with { Objects = current.Objects.SetItem(request.ObjectIndex, edited) });
    }

    private static SessionOutcome Add(DocumentState current, VolumeEditRequest request, CancellationToken cancel, out ImmutableArray<ulong> volumes, out bool changed)
    {
        volumes = [];
        changed = false;
        DocumentObject obj = current.Objects[request.ObjectIndex];
        ulong next = current.NextId;
        var added = new List<DocumentVolume>();
        if (request.Shape is { } shape)
        {
            if (PlateLayout.TryCreate(current.Config, current.Plates.Length) is not { } layout)
            {
                return SessionOutcome.Fail("InvalidArgument", NoBedMessage);
            }

            double side = 0.1 * Math.Max(layout.BedMax.X - layout.BedMin.X, layout.BedMax.Y - layout.BedMin.Y);
            if (Primitive(obj, obj.Instances[request.InstanceIndex], shape, side, request.Type, next++) is not { } primitive)
            {
                return SessionOutcome.Fail("InvalidArgument", OutsideMessage);
            }

            added.Add(primitive);
        }
        else if (request.Clipboard is { } clip)
        {
            if (Paste(current, obj, obj.Instances[request.InstanceIndex], clip, added, ref next, cancel) is { } failed)
            {
                return failed;
            }
        }
        else
        {
            MeshOffset first = obj.Volumes[0].SourceOffset ?? default;
            for (int k = 0; k < request.Paths.Length; k++)
            {
                cancel.ThrowIfCancellationRequested();
                string path = request.Paths[k];
                string source = request.SourceFiles.IsDefaultOrEmpty ? path : request.SourceFiles[k];

                // 原版记来源：路径、目标对象序号、新零件加入后的序号（volumes.size() − 1）。
                if (Load(path, source, request.ObjectIndex, obj.Volumes.Length + k, obj, first, request.Type, next++, cancel, out DocumentVolume? loaded) is { } failed)
                {
                    return failed;
                }

                added.Add(loaded!);
            }
        }

        long triangles = added.Sum(v => (long)v.Mesh.TriangleCount);
        foreach (DocumentObject o in current.Objects)
        {
            triangles += o.Volumes.Sum(v => (long)v.Mesh.TriangleCount);
        }

        if (triangles > DocumentImport.MaxTriangles)
        {
            return DocumentImport.Budget("triangles", triangles, DocumentImport.MaxTriangles);
        }

        var list = obj.Volumes.ToList();
        list.AddRange(added);
        DecalDerivation.SortVolumes(list);
        volumes = [.. added.Select(v => v.Id)];
        changed = true;
        DocumentObject edited = obj with { Volumes = [.. list] };
        return SessionOutcome.Ok(current with { Objects = current.Objects.SetItem(request.ObjectIndex, edited), NextId = next });
    }

    /// <summary>基本体（原版 <c>load_generic_subobject</c>）：<paramref name="instance"/> 的世界包围盒（只算模型零件，含平移）先取；网格居中；体变换 = [L⁻¹ | L⁻¹ · (中心 −
    /// 实例平移)]，L 为实例变换的线性部分，中心 = (bb.max.x, bb.min.y, bb.min.z) + 网格包围盒尺寸 / 2。</summary>
    internal static DocumentVolume? Primitive(DocumentObject obj, DocumentInstance instance, string shape, double side, DocumentVolumeType type, ulong id)
    {
        if (PlateLayout.WorldBounds(obj, instance) is not { } bb || Primitives.Create(shape, side) is not { } its)
        {
            return null;
        }

        (DocumentMesh mesh, MeshOffset shift) = Centre(its.Vertices, its.Triangles);
        (double sx, double sy, double sz) = FloatBoxSize(mesh.CoordinatesMm);
        Affine34 inst = instance.Transform;
        if (Inverse(inst) is not { } inv)
        {
            return null;
        }

        double ox = bb.MaxX + (0.5 * sx) - inst.A03, oy = bb.MinY + (0.5 * sy) - inst.A13, oz = bb.MinZ + (0.5 * sz) - inst.A23;
        Affine34 t = inv with
        {
            A03 = (inv.A00 * ox) + (inv.A01 * oy) + (inv.A02 * oz),
            A13 = (inv.A10 * ox) + (inv.A11 * oy) + (inv.A12 * oz),
            A23 = (inv.A20 * ox) + (inv.A21 * oy) + (inv.A22 * oz),
        };
        return new DocumentVolume(id, "Generic-" + shape, type, mesh, t, Extruder(obj, type), [])
        {
            SourceCleared = true, // 原版 source.is_from_builtin_objects，没有源文件
            SourceOffset = shift,
        };
    }

    /// <summary>Load... 的一个文件（原版 <c>load_modifier</c>）：照 <c>append-model</c> 读入（同样的格式与读失败文字）；网格格式的部件先照原版读入器居中（源偏移 =
    /// 居中位移）；全部对象、全部实例的模型零件按 实例 · 部件 变换合成一个网格（左手变换翻转三角形），居中。</summary>
    private static SessionOutcome? Load(string path, string sourceFile, int objectIndex, int volumeIndex, DocumentObject obj, MeshOffset first, DocumentVolumeType type,
        ulong id, CancellationToken cancel, out DocumentVolume? volume)
    {
        volume = null;
        if (DocumentImport.TryLoad(path, cancel, out DocumentImport.LoadedModel? loaded) is { } loadFailed)
        {
            return loadFailed;
        }

        Scene scene = loaded!.Scene;
        bool calibration = false;
        ImmutableArray<DocumentObject>.Builder objects = DocumentImport.CollectObjects(scene, null, sourceIndex: false, ref calibration, cancel);
        if (scene.Features.MeshFileInput)
        {
            for (int o = 0; o < objects.Count; o++)
            {
                objects[o] = DocumentImport.CenterVolumeGeometry(objects[o], recordOffset: true);
            }
        }

        var coords = new List<double>();
        var tris = new List<int>();
        foreach (DocumentObject o in objects)
        {
            foreach (DocumentInstance inst in o.Instances)
            {
                foreach (DocumentVolume v in o.Volumes)
                {
                    if (v.Type != DocumentVolumeType.ModelPart)
                    {
                        continue;
                    }

                    cancel.ThrowIfCancellationRequested();
                    Affine34 m = inst.Transform.Then(v.Transform);
                    int baseIndex = coords.Count / 3;
                    double[] c = v.Mesh.CoordinatesMm;
                    for (int k = 0; k + 2 < c.Length; k += 3)
                    {
                        (double x, double y, double z) = m.Apply(c[k], c[k + 1], c[k + 2]);
                        coords.Add((float)x);
                        coords.Add((float)y);
                        coords.Add((float)z);
                    }

                    bool flip = Determinant(m) < 0;
                    int[] t = v.Mesh.Triangles;
                    for (int k = 0; k + 2 < t.Length; k += 3)
                    {
                        tris.Add(baseIndex + t[k]);
                        tris.Add(baseIndex + (flip ? t[k + 2] : t[k + 1]));
                        tris.Add(baseIndex + (flip ? t[k + 1] : t[k + 2]));
                    }
                }
            }
        }

        if (tris.Count == 0)
        {
            return SessionOutcome.Fail("ImportFailed", NoGeometryMessage);
        }

        float[] floats = new float[coords.Count];
        for (int k = 0; k < floats.Length; k++)
        {
            floats[k] = (float)coords[k];
        }

        (DocumentMesh mesh, MeshOffset shift) = Centre(floats, [.. tris]);
        MeshOffset offset = objects.Count == 1 && objects[0].Volumes.Length == 1 ? objects[0].Volumes[0].SourceOffset ?? default : shift;
        MeshOffset at = offset.Minus(first);
        volume = new DocumentVolume(id, Path.GetFileName(sourceFile), type, mesh, Affine34.Identity with { A03 = at.X, A13 = at.Y, A23 = at.Z }, Extruder(obj, type), [])
        {
            SourceFile = sourceFile,
            SourceObjectIndex = objectIndex,
            SourceVolumeIndex = volumeIndex,
            SourceOffset = offset,
        };
        return null;
    }

    /// <summary>粘贴零件（官方 2.4.1 <c>paste_volumes_from_clipboard</c>）：从剪贴板快照读出所指零件，各自整体复制，分配新 ID 加到 <paramref
    /// name="added"/>。同源（应用说源对象就是目标对象，且快照里源实例与目标实例的线性部分 isApprox 相同）时保持局部变换；否则零件组按整体包围盒放到目标实例包围盒（只算模型零件）右侧、前沿与底面对齐。读法同
    /// <c>append-model</c>。贴花派生零件不收。</summary>
    private static SessionOutcome? Paste(DocumentState current, DocumentObject target, DocumentInstance targetInstance, VolumeClipboard clip, List<DocumentVolume> added,
        ref ulong next, CancellationToken cancel)
    {
        if (DocumentImport.TryLoad(clip.Path, cancel, out DocumentImport.LoadedModel? loaded) is { } loadFailed)
        {
            return loadFailed;
        }

        Scene scene = loaded!.Scene;
        bool calibration = false;
        List<KeyValuePair<string, string>>? projectConfig = null;
        if (!scene.Features.MeshFileInput && !DocumentImport.TryReadProjectSettings(loaded.Source, out projectConfig))
        {
            return SessionOutcome.Fail("ImportFailed", "Project settings could not be read");
        }

        var ordinals = new List<int>();
        ImmutableArray<DocumentObject>.Builder objects = DocumentImport.CollectObjects(scene, null, sourceIndex: false, ref calibration, cancel, projectConfig, ordinals: ordinals);

        // 贴花条目挂回对象后派生零件才带 Derived 标记（同 append-model），之后才能拒绝派生零件。
        if (DocumentImport.AttachDecals(scene, loaded.Source, objects, ordinals, out _, out _) is { } decalFailed)
        {
            return decalFailed;
        }

        if (clip.ObjectIndex >= objects.Count || clip.InstanceIndex >= objects[clip.ObjectIndex].Instances.Length
            || clip.Volumes.Any(v => v >= objects[clip.ObjectIndex].Volumes.Length))
        {
            return SessionOutcome.Fail("InvalidArgument", ClipboardMessage);
        }

        DocumentObject source = objects[clip.ObjectIndex];
        var picked = new List<DocumentVolume>();
        foreach (int v in clip.Volumes.Order())
        {
            DocumentVolume volume = source.Volumes[v];
            if (volume.Derived is not null)
            {
                return SessionOutcome.Fail("InvalidArgument", DecalGuards.DerivedPartMessage);
            }

            picked.Add(volume);
        }

        // 浮雕 SVG 条目：与现有状态占用的同名条目字节不同者改名（同 append-model）。
        var holder = ImmutableArray.CreateBuilder<DocumentObject>(1);
        holder.Add(source with { Volumes = [.. picked] });
        DocumentAppend.ResolveEmbossFiles(current, holder, []);
        picked = [.. holder[0].Volumes];

        Affine34 dst = targetInstance.Transform;
        bool same = clip.SameObject && IsApprox(Linear(source.Instances[clip.InstanceIndex].Transform), Linear(dst));
        if (!same)
        {
            // 组包围盒：各零件网格包围盒经零件变换后的包围盒之并。
            double minX = double.PositiveInfinity, minY = double.PositiveInfinity, minZ = double.PositiveInfinity;
            double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity, maxZ = double.NegativeInfinity;
            foreach (DocumentVolume v in picked)
            {
                (double x0, double y0, double z0, double x1, double y1, double z1) = MeshBox(v.Mesh.CoordinatesMm);
                foreach (double x in (ReadOnlySpan<double>)[x0, x1])
                {
                    foreach (double y in (ReadOnlySpan<double>)[y0, y1])
                    {
                        foreach (double z in (ReadOnlySpan<double>)[z0, z1])
                        {
                            (double tx, double ty, double tz) = v.Transform.Apply(x, y, z);
                            minX = Math.Min(minX, tx);
                            minY = Math.Min(minY, ty);
                            minZ = Math.Min(minZ, tz);
                            maxX = Math.Max(maxX, tx);
                            maxY = Math.Max(maxY, ty);
                            maxZ = Math.Max(maxZ, tz);
                        }
                    }
                }
            }

            if (PlateLayout.WorldBounds(target, targetInstance) is not { } bb || Inverse(dst) is not { } inv
                || !double.IsFinite(minX) || !double.IsFinite(maxX) || !double.IsFinite(minY) || !double.IsFinite(maxY) || !double.IsFinite(minZ) || !double.IsFinite(maxZ))
            {
                return SessionOutcome.Fail("InvalidArgument", OutsideMessage);
            }

            // 偏移 = (零件偏移 − 组中心) + 目标线性⁻¹ · ((bb.max.x, bb.min.y, bb.min.z) + 组尺寸 / 2 − 目标实例偏移)。
            double cx = (minX + maxX) / 2, cy = (minY + maxY) / 2, cz = (minZ + maxZ) / 2;
            (double ox, double oy, double oz) = inv.Apply(
                bb.MaxX + (0.5 * (maxX - minX)) - dst.A03,
                bb.MinY + (0.5 * (maxY - minY)) - dst.A13,
                bb.MinZ + (0.5 * (maxZ - minZ)) - dst.A23);
            for (int k = 0; k < picked.Count; k++)
            {
                Affine34 t = picked[k].Transform;
                picked[k] = picked[k] with { Transform = t with { A03 = t.A03 - cx + ox, A13 = t.A13 - cy + oy, A23 = t.A23 - cz + oz } };
            }
        }

        // 越界耗材号（跨工程粘贴）：删该零件的 extruder 键，跟随目标对象（同 DocumentAppend.ResetExtruders 的零件规则）。
        int filaments = clip.FilamentLimit ?? MixedFilamentEdit.FilamentIdLimit(current.Config);
        foreach (DocumentVolume v in picked)
        {
            cancel.ThrowIfCancellationRequested();
            int extruder = SessionLookup.OwnInt(v.Config, "extruder");
            DocumentVolume kept = extruder < 0 || extruder > filaments ? v with { Config = v.Config.Remove("extruder") } : v;
            added.Add(kept with { Id = next++, PartGuid = null }); // 粘贴的零件换新 GUID
        }

        return null;
    }

    private static (double MinX, double MinY, double MinZ, double MaxX, double MaxY, double MaxZ) MeshBox(double[] c)
    {
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity, minZ = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity, maxZ = double.NegativeInfinity;
        for (int k = 0; k + 2 < c.Length; k += 3)
        {
            minX = Math.Min(minX, c[k]);
            maxX = Math.Max(maxX, c[k]);
            minY = Math.Min(minY, c[k + 1]);
            maxY = Math.Max(maxY, c[k + 1]);
            minZ = Math.Min(minZ, c[k + 2]);
            maxZ = Math.Max(maxZ, c[k + 2]);
        }

        return (minX, minY, minZ, maxX, maxY, maxZ);
    }

    private static Affine34 Linear(Affine34 m) => m with { A03 = 0, A13 = 0, A23 = 0 };

    /// <summary>Eigen <c>isApprox</c>（双精度 1e-12）比两个 4×4 变换（末行 0 0 0 1）：‖a − b‖² ≤ p² · min(‖a‖², ‖b‖²)。</summary>
    internal static bool IsApprox(Affine34 a, Affine34 b)
    {
        double[] x = [a.A00, a.A01, a.A02, a.A03, a.A10, a.A11, a.A12, a.A13, a.A20, a.A21, a.A22, a.A23];
        double[] y = [b.A00, b.A01, b.A02, b.A03, b.A10, b.A11, b.A12, b.A13, b.A20, b.A21, b.A22, b.A23];
        double d = 0, nx = 1, ny = 1;
        for (int k = 0; k < x.Length; k++)
        {
            d += (x[k] - y[k]) * (x[k] - y[k]);
            nx += x[k] * x[k];
            ny += y[k] * y[k];
        }

        const double p = 1e-12;
        return d <= p * p * Math.Min(nx, ny);
    }

    /// <summary>新体的 <c>extruder</c>：零件取对象的（对象有该键时），否则 0。</summary>
    private static ImmutableSortedDictionary<string, string> Extruder(DocumentObject obj, DocumentVolumeType type)
    {
        int value = type == DocumentVolumeType.ModelPart && obj.Config.ContainsKey("extruder") ? SessionLookup.OwnInt(obj.Config, "extruder") : 0;
        return DocumentState.EmptySettings.Add("extruder", value.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>原版 <c>add_volume</c> 的居中（<c>center_geometry_after_creation</c>）：中心为单精度顶点包围盒中心，顶点按单精度减去单精度的中心；返回网格与居中位移（源偏移）。</summary>
    internal static (DocumentMesh Mesh, MeshOffset Shift) Centre(float[] vertices, int[] triangles)
    {
        double[] c = new double[vertices.Length];
        for (int k = 0; k < c.Length; k++)
        {
            c[k] = vertices[k];
        }

        (double sx, double sy, double sz) = DocumentImport.ImportCentre(c);
        float fx = (float)sx, fy = (float)sy, fz = (float)sz;
        for (int k = 0; k + 2 < c.Length; k += 3)
        {
            c[k] = vertices[k] - fx;
            c[k + 1] = vertices[k + 1] - fy;
            c[k + 2] = vertices[k + 2] - fz;
        }

        return (new DocumentMesh(c, triangles), new MeshOffset(sx, sy, sz));
    }

    private static (double X, double Y, double Z) FloatBoxSize(double[] c)
    {
        float minX = float.PositiveInfinity, minY = float.PositiveInfinity, minZ = float.PositiveInfinity;
        float maxX = float.NegativeInfinity, maxY = float.NegativeInfinity, maxZ = float.NegativeInfinity;
        for (int k = 0; k + 2 < c.Length; k += 3)
        {
            float x = (float)c[k], y = (float)c[k + 1], z = (float)c[k + 2];
            minX = Math.Min(minX, x);
            maxX = Math.Max(maxX, x);
            minY = Math.Min(minY, y);
            maxY = Math.Max(maxY, y);
            minZ = Math.Min(minZ, z);
            maxZ = Math.Max(maxZ, z);
        }

        return ((double)maxX - minX, (double)maxY - minY, (double)maxZ - minZ);
    }

    internal static double Determinant(Affine34 m) =>
        (m.A00 * ((m.A11 * m.A22) - (m.A12 * m.A21))) - (m.A01 * ((m.A10 * m.A22) - (m.A12 * m.A20))) + (m.A02 * ((m.A10 * m.A21) - (m.A11 * m.A20)));

    /// <summary>线性部分的逆（Eigen 3×3 余子式求逆），平移为零；不可逆或不有限时为 null。</summary>
    internal static Affine34? Inverse(Affine34 m)
    {
        double c00 = (m.A11 * m.A22) - (m.A12 * m.A21);
        double c10 = (m.A12 * m.A20) - (m.A10 * m.A22);
        double c20 = (m.A10 * m.A21) - (m.A11 * m.A20);
        double det = (m.A00 * c00) + (m.A01 * c10) + (m.A02 * c20);
        if (det == 0 || !double.IsFinite(det))
        {
            return null;
        }

        double d = 1.0 / det;
        var r = new Affine34(
            c00 * d, ((m.A02 * m.A21) - (m.A01 * m.A22)) * d, ((m.A01 * m.A12) - (m.A02 * m.A11)) * d, 0,
            c10 * d, ((m.A00 * m.A22) - (m.A02 * m.A20)) * d, ((m.A02 * m.A10) - (m.A00 * m.A12)) * d, 0,
            c20 * d, ((m.A01 * m.A20) - (m.A00 * m.A21)) * d, ((m.A00 * m.A11) - (m.A01 * m.A10)) * d, 0);
        return r.IsFinite ? r : null;
    }

    // ---- 小工具 ----

    private static bool Source(JsonElement source, out string? shape, out ImmutableArray<string> paths, out ImmutableArray<string> sourceFiles, out VolumeClipboard? clipboard)
    {
        shape = null;
        paths = [];
        sourceFiles = [];
        clipboard = null;
        if (source.ValueKind != JsonValueKind.Object || !source.TryGetProperty("kind", out JsonElement kind) || kind.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        if (kind.ValueEquals("clipboard"))
        {
            // 来源：{kind, path, object, instance, volumes, sameObject}。
            if (!ExactFields(source, ["kind", "path", "object", "instance", "volumes", "sameObject"]) || !Int(source, "object", out int co) || !Int(source, "instance", out int ci)
                || source.GetProperty("path") is not { ValueKind: JsonValueKind.String } pathValue || source.GetProperty("volumes") is not { ValueKind: JsonValueKind.Array } picks
                || picks.GetArrayLength() is 0 or > MaxPaths || source.GetProperty("sameObject").ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                return false;
            }

            string? clipPath = pathValue.GetString();
            if (string.IsNullOrWhiteSpace(clipPath) || clipPath.Length > 32768 || clipPath.Contains('\0', StringComparison.Ordinal) || !Path.IsPathFullyQualified(clipPath))
            {
                return false;
            }

            var indices = ImmutableArray.CreateBuilder<int>(picks.GetArrayLength());
            foreach (JsonElement e in picks.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Number || !e.TryGetInt32(out int n) || n < 0 || indices.Contains(n))
                {
                    return false;
                }

                indices.Add(n);
            }

            clipboard = new VolumeClipboard(clipPath, co, ci, indices.MoveToImmutable(), source.GetProperty("sameObject").ValueKind == JsonValueKind.True);
            return true;
        }

        if (kind.ValueEquals("primitive"))
        {
            if (!ExactFields(source, ["kind", "shape"]) || source.GetProperty("shape") is not { ValueKind: JsonValueKind.String } s
                || !Primitives.Shapes.Contains(s.GetString()!, StringComparer.Ordinal))
            {
                return false;
            }

            shape = s.GetString();
            return true;
        }

        bool withSources = source.TryGetProperty("sourceFiles", out JsonElement sources);
        if (!kind.ValueEquals("files") || !ExactFields(source, withSources ? ["kind", "paths", "sourceFiles"] : ["kind", "paths"])
            || source.GetProperty("paths") is not { ValueKind: JsonValueKind.Array } list || list.GetArrayLength() is 0 or > MaxPaths)
        {
            return false;
        }

        var b = ImmutableArray.CreateBuilder<string>(list.GetArrayLength());
        foreach (JsonElement p in list.EnumerateArray())
        {
            string? text = p.ValueKind == JsonValueKind.String ? p.GetString() : null;
            if (string.IsNullOrWhiteSpace(text) || text.Length > 32768 || text.Contains('\0', StringComparison.Ordinal) || !Path.IsPathFullyQualified(text))
            {
                return false;
            }

            b.Add(text);
        }

        paths = b.MoveToImmutable();
        if (!withSources)
        {
            return true;
        }

        // 用户文件的真实路径：与 paths 同数，各为绝对路径，规范化为完整路径；只当作来源记录的文字。
        if (sources.ValueKind != JsonValueKind.Array || sources.GetArrayLength() != paths.Length)
        {
            return false;
        }

        var sb = ImmutableArray.CreateBuilder<string>(paths.Length);
        foreach (JsonElement p in sources.EnumerateArray())
        {
            string? text = p.ValueKind == JsonValueKind.String ? p.GetString() : null;
            if (string.IsNullOrWhiteSpace(text) || text.Length > 32768 || text.Contains('\0', StringComparison.Ordinal) || !Path.IsPathFullyQualified(text))
            {
                return false;
            }

            try
            {
                sb.Add(Path.GetFullPath(text));
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return false;
            }
        }

        sourceFiles = sb.MoveToImmutable();
        return true;
    }

    private static bool Type(JsonElement value, out DocumentVolumeType type)
    {
        type = DocumentVolumeType.ModelPart;
        JsonElement t = value.GetProperty("type");
        if (t.ValueKind != JsonValueKind.Number || !t.TryGetInt32(out int n) || n < 0 || n > (int)DocumentVolumeType.SupportEnforcer)
        {
            return false;
        }

        type = (DocumentVolumeType)n;
        return true;
    }

    private static bool Int(JsonElement value, string key, out int n)
    {
        n = 0;
        JsonElement v = value.GetProperty(key);
        return v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out n) && n >= 0;
    }

    private static bool UInt(JsonElement value, string key, out ulong n)
    {
        n = 0;
        JsonElement v = value.GetProperty(key);
        return v.ValueKind == JsonValueKind.Number && v.GetRawText().All(c => c is >= '0' and <= '9') && v.TryGetUInt64(out n) && n != 0;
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
