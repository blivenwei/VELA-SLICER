using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using SlicerNet.Core.Mesh;
using SlicerNet.Core.Mesh.Repair;

namespace SlicerNet.Core.Session;

/// <summary>修复的一个失败项：对象名（选零件时为零件名）与原版原因文字。</summary>
public sealed record RepairFailure(string Name, string Reason);

/// <summary>修复的结果（成功时）：<see cref="Repaired"/> 为修好的对象名（选零件时为零件名），<see cref="Failed"/> 为失败项，<see cref="Notices"/> 为提示（涂色可能错位），
/// <see cref="Changed"/> 为是否有网格换了。</summary>
public sealed record MeshRepairReport(ImmutableArray<string> Repaired, ImmutableArray<RepairFailure> Failed, ImmutableArray<string> Notices, bool Changed)
{
    public static MeshRepairReport None { get; } = new([], [], [], false);
}

/// <summary>model-repair-volumes 的一次请求（已过形状检查）：目标与删除同形（对象行 = (o, -1, -1)，实例 = (o, i, -1)，零件 = (o, i, v)）。</summary>
public sealed record MeshRepairRequest(ImmutableArray<DeleteTarget> Targets, string OwnedPath);

/// <summary>
/// 修复模型，照官方 Snapmaker Orca 2.4.1 <c>fix_through_netfabb</c> / <c>fix_model_by_win10_sdk_gui</c>：每个零件的网格（变换置为单位）存成临时 3MF → Windows 修复 →
/// 读回，读回须恰好一个对象、一个零件，否则这件失败（原版文字）；
/// 一件的零件全部修好才一起换网格（变换、配置、来源、浮雕元数据不动），换完对象落床；一件失败不影响后面的。
/// 本库的不同：四种涂色按几何位置映射到新网格（<see cref="KeepPaint"/>，照 Bambu Studio 2.9.2.62，D-PNT-003）；取消时整次什么都不改；有贴花的对象、贴花零件、锁定盘上的对象拒绝。只建候选，不发布。
/// </summary>
public static class MeshRepairEdit
{
    public const string Command = "model-repair-volumes";

    public const string ProjectCommand = "project-repair-volumes";

    public const string ShapeMessage = "model-repair-volumes takes targets [{object, instance, volume}] (1..4096) and ownedPath.";

    public const string ProjectShapeMessage = "project-repair-volumes takes targets [{objectId, instanceId, volumeId}] (1..4096) unsigned integers.";

    public const string PathMessage = "model-repair-volumes requires a new absolute owned .3mf path.";

    public const string OutsideMessage = "Repair target outside model";

    /// <summary>零件目标跨对象，或零件与对象混选（原版对象列表不许跨对象多选零件）。</summary>
    public const string MixedMessage = "Repair parts must belong to one object.";

    /// <summary>原版文字〔FixModelByWin10.cpp〕。</summary>
    public const string ExportFailedMessage = "Exporting 3mf file failed";

    /// <summary>原版文字。</summary>
    public const string ImportFailedMessage = "Import 3mf file failed";

    public const string NoObjectMessage = "Repaired 3mf file does not contain any object";

    public const string ManyObjectsMessage = "Repaired 3mf file contains more than one object";

    public const string NoVolumeMessage = "Repaired 3mf file does not contain any volume";

    public const string ManyVolumesMessage = "Repaired 3mf file contains more than one volume";

    public const int MaxTargets = 4096;

    private const int MaxPayloadBytes = 1024 * 1024;

    private static readonly string[] Fields = ["targets", "ownedPath"];

    private static readonly string[] TargetFields = ["object", "instance", "volume"];

    private static readonly string[] ProjectTargetFields = ["objectId", "instanceId", "volumeId"];

    /// <summary>（测试用）换掉修复服务；null 时用 <see cref="WindowsMeshRepair.Service"/>。</summary>
    internal static IMeshRepairService? ServiceOverride { get; set; }

    /// <summary>当前用的修复服务。</summary>
    public static IMeshRepairService Service => ServiceOverride ?? WindowsMeshRepair.Service;

    // ---------------------------------------------------------------- 载荷

    /// <summary>模型模式载荷：恰为 <c>targets</c>、<c>ownedPath</c>；目标 1～4096 个，各为 <c>{object ≥ 0, instance ≥ −1, volume ≥ −1}</c>；owned 路径须是新的绝对 .3mf 路径。</summary>
    public static MeshRepairRequest? Parse(JsonElement payload, out string? error)
    {
        error = ShapeMessage;
        if (!ModelDeleteEdit.ExactFields(payload, Fields) || Encoding.UTF8.GetByteCount(payload.GetRawText()) > MaxPayloadBytes
            || payload.GetProperty("targets") is not { ValueKind: JsonValueKind.Array } list || list.GetArrayLength() is 0 or > MaxTargets)
        {
            return null;
        }

        var targets = ImmutableArray.CreateBuilder<DeleteTarget>(list.GetArrayLength());
        foreach (JsonElement t in list.EnumerateArray())
        {
            if (!ModelDeleteEdit.ExactFields(t, TargetFields) || !ModelDeleteEdit.Int(t, "object", 0, out int o) || !ModelDeleteEdit.Int(t, "instance", -1, out int i)
                || !ModelDeleteEdit.Int(t, "volume", -1, out int v))
            {
                return null;
            }

            targets.Add(new DeleteTarget(o, i, v));
        }

        if (payload.GetProperty("ownedPath") is not { ValueKind: JsonValueKind.String } owned || owned.GetString() is not { } text
            || string.IsNullOrWhiteSpace(text) || text.Length > 32768 || text.Contains('\0', StringComparison.Ordinal) || !Path.IsPathFullyQualified(text)
            || InstanceTransformEdit.CheckOwnedPath(text, out string? full) is not null)
        {
            error = PathMessage;
            return null;
        }

        error = null;
        return new MeshRepairRequest(targets.MoveToImmutable(), full!);
    }

    // ---- 模型模式 ----

    /// <summary>模型模式：盘成员按位置算；所涉对象任一实例在锁定盘上时拒绝。其余见 <see cref="Build"/>。</summary>
    public static SessionOutcome Apply(DocumentState current, MeshRepairRequest request, CancellationToken cancel, out MeshRepairReport report, Action<int>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(request);
        report = MeshRepairReport.None;
        if (Resolve(current, request.Targets, out List<Unit>? units) is { } refused)
        {
            return refused;
        }

        PlateLayout? layout = PlateLayout.TryCreate(current.Config, current.Plates.Length);
        foreach (int o in units!.Select(u => u.Object).Distinct())
        {
            DocumentObject obj = current.Objects[o];
            foreach (DocumentInstance inst in obj.Instances)
            {
                if (InstanceTransformEdit.IsLocked(current, layout, layout?.PlateOf(obj, inst)))
                {
                    return SessionOutcome.Fail("InvalidArgument", InstanceTransformEdit.LockedPlateMessage);
                }
            }
        }

        return Build(current, units!, Service, cancel, out report, progress);
    }

    // ---- 工程模式 ----

    /// <summary>工程模式（<c>project-repair-volumes</c>）：<paramref name="targets"/> 为 <c>[{objectId, instanceId, volumeId}]</c>（0 = 全部实例 / 整个对象）。
    /// 对象任一实例没有唯一的成员盘或在锁定盘上时拒绝；盘成员不变。</summary>
    public static ProjectGeomOutcome Project(DocumentState state, ProjectFacts facts, JsonElement targets, CancellationToken cancel, Action<int>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(facts);
        if (!facts.MembershipVerified || !facts.ConfigurationSupported)
        {
            return ProjectGeomOutcome.Fail("Unsupported", ProjectGeomEdit.Unsupported);
        }

        if (targets.ValueKind != JsonValueKind.Array || targets.GetArrayLength() is 0 or > MaxTargets)
        {
            return ProjectGeomOutcome.Fail("InvalidArgument", ProjectShapeMessage);
        }

        var list = new List<DeleteTarget>(targets.GetArrayLength());
        foreach (JsonElement t in targets.EnumerateArray())
        {
            if (!ModelDeleteEdit.ExactFields(t, ProjectTargetFields) || !ModelDeleteEdit.UInt(t, "objectId", out ulong objectId)
                || !ModelDeleteEdit.UInt(t, "instanceId", out ulong instanceId) || !ModelDeleteEdit.UInt(t, "volumeId", out ulong volumeId) || objectId == 0)
            {
                return ProjectGeomOutcome.Fail("InvalidArgument", ProjectShapeMessage);
            }

            if (ModelDeleteEdit.Locate(state, objectId, instanceId, volumeId) is not { } target)
            {
                return ProjectGeomOutcome.Fail("InvalidArgument", ProjectGeomEdit.UnknownIdentity);
            }

            list.Add(target);
        }

        if (Resolve(state, list, out List<Unit>? units) is { } refused)
        {
            return ProjectGeomOutcome.Fail(refused);
        }

        foreach (int o in units!.Select(u => u.Object).Distinct())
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

        SessionOutcome built = Build(state, units!, Service, cancel, out MeshRepairReport report, progress);
        if (!built.Succeeded || built.State is not { } candidate)
        {
            return ProjectGeomOutcome.Fail(built);
        }

        if (report.Changed && ProjectGeomEdit.ValidatePlates(candidate, facts, "ConfigurationInvalid") is { } invalid)
        {
            return invalid;
        }

        return ProjectGeomOutcome.Ok(candidate, report: ReportJson(report));
    }

    // ---------------------------------------------------------------- 应答

    /// <summary>工程模式的结果报告（<c>workflowReport</c>）：<c>{changed, repaired, failed, notices}</c>。</summary>
    public static string ReportJson(MeshRepairReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            WriteReportFields(w, report);
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>写结果的四个字段（外层对象由调用方开）：<c>changed</c>、<c>repaired</c>（名字）、<c>failed</c>（<c>[{name, reason}]</c>）、<c>notices</c>。</summary>
    public static void WriteReportFields(Utf8JsonWriter w, MeshRepairReport report)
    {
        ArgumentNullException.ThrowIfNull(w);
        ArgumentNullException.ThrowIfNull(report);
        w.WriteBoolean("changed", report.Changed);
        w.WriteStartArray("repaired");
        foreach (string s in report.Repaired)
        {
            w.WriteStringValue(s);
        }

        w.WriteEndArray();
        w.WriteStartArray("failed");
        foreach (RepairFailure f in report.Failed)
        {
            w.WriteStartObject();
            w.WriteString("name", f.Name);
            w.WriteString("reason", f.Reason);
            w.WriteEndObject();
        }

        w.WriteEndArray();
        w.WriteStartArray("notices");
        foreach (string s in report.Notices)
        {
            w.WriteStringValue(s);
        }

        w.WriteEndArray();
    }

    // ---------------------------------------------------------------- 目标

    /// <summary>一件：对象下标与它要修的零件下标（选零件时只有一个零件），名字为对象名或零件名。</summary>
    internal sealed record Unit(int Object, ImmutableArray<int> Volumes, string Name);

    /// <summary>
    /// 目标换成逐件的计划〔<c>get_selection_indexes</c>〕，并做检查（<c>InvalidArgument</c>）：越界；第一项是零件时全部须是同一对象的零件；所涉对象带贴花；
    /// 所修零件是贴花派生零件。重复的项只算一次。
    /// </summary>
    internal static SessionOutcome? Resolve(DocumentState state, IReadOnlyList<DeleteTarget> targets, out List<Unit>? units)
    {
        units = null;
        foreach (DeleteTarget t in targets)
        {
            if (t.ObjectIndex < 0 || t.ObjectIndex >= state.Objects.Length || t.InstanceIndex >= state.Objects[t.ObjectIndex].Instances.Length
                || t.VolumeIndex >= state.Objects[t.ObjectIndex].Volumes.Length)
            {
                return SessionOutcome.Fail("InvalidArgument", OutsideMessage);
            }
        }

        var list = new List<Unit>();
        if (targets.Count > 0 && targets[0].VolumeIndex >= 0)
        {
            int o = targets[0].ObjectIndex;
            var seen = new HashSet<int>();
            foreach (DeleteTarget t in targets)
            {
                if (t.VolumeIndex < 0 || t.ObjectIndex != o)
                {
                    return SessionOutcome.Fail("InvalidArgument", MixedMessage);
                }

                if (seen.Add(t.VolumeIndex))
                {
                    list.Add(new Unit(o, [t.VolumeIndex], state.Objects[o].Volumes[t.VolumeIndex].Name));
                }
            }
        }
        else
        {
            foreach (int o in new SortedSet<int>(targets.Select(t => t.ObjectIndex)))
            {
                DocumentObject obj = state.Objects[o];
                list.Add(new Unit(o, [.. Enumerable.Range(0, obj.Volumes.Length)], obj.Name));
            }
        }

        foreach (Unit u in list)
        {
            DocumentObject obj = state.Objects[u.Object];
            if (u.Volumes.Any(v => obj.Volumes[v].Derived is not null))
            {
                return SessionOutcome.Fail("InvalidArgument", DecalGuards.DerivedPartMessage);
            }

            if (DecalGuards.HasDecals(obj))
            {
                return SessionOutcome.Fail("InvalidArgument", DecalGuards.StructuralMessage);
            }
        }

        units = list;
        return null;
    }

    // ---------------------------------------------------------------- 施行

    /// <summary>
    /// 逐件修复。服务不支持本机时 <c>Unsupported</c> "Only Windows 10 is supported."；服务初始化失败时整次 <c>Unsupported</c>（原版文字）；写、读临时文件出 IO 错时
    /// 整次 <c>IoError</c>；取消时抛 <see cref="OperationCanceledException"/>（什么都不改）。一件也没修好时状态不变、<see cref="MeshRepairReport.Changed"/> 为假。
    /// </summary>
    internal static SessionOutcome Build(DocumentState current, List<Unit> units, IMeshRepairService service, CancellationToken cancel, out MeshRepairReport report, Action<int>? progress = null)
    {
        report = MeshRepairReport.None;
        if (!service.Supported)
        {
            return SessionOutcome.Fail("Unsupported", WindowsMeshRepair.OnlyWindows10Message);
        }

        var objects = current.Objects.ToBuilder();
        var repaired = new List<string>();
        var failed = new List<RepairFailure>();
        var notices = new List<string>();
        var changedObjects = new SortedSet<int>();
        int reported = -1;
        void Report(double fraction)
        {
            int percent = Math.Clamp((int)(fraction * 100), 0, 99);
            if (percent > reported)
            {
                reported = percent;
                progress?.Invoke(percent);
            }
        }

        for (int u = 0; u < units.Count; u++)
        {
            Unit unit = units[u];
            cancel.ThrowIfCancellationRequested();
            DocumentObject obj = objects[unit.Object];
            var meshes = new List<DocumentMesh>(unit.Volumes.Length);
            string? reason = null;
            foreach (int v in unit.Volumes)
            {
                cancel.ThrowIfCancellationRequested();
                SessionOutcome? fatal = RepairOne(obj.Volumes[v], service, cancel, out DocumentMesh? mesh, out reason);
                if (fatal is not null)
                {
                    return fatal;
                }

                if (mesh is null)
                {
                    break;
                }

                meshes.Add(mesh);
            }

            if (reason is not null)
            {
                failed.Add(new RepairFailure(unit.Name, reason));
                continue;
            }

            // 这一件的零件都修好了：一起换网格（只换网格），涂色按几何位置映射到新网格。进度：修复占一件的前 70%，涂色映射占后 30%。
            Report((u + 0.7) / units.Count);
            var volumes = obj.Volumes.ToBuilder();
            for (int k = 0; k < unit.Volumes.Length; k++)
            {
                DocumentVolume old = volumes[unit.Volumes[k]];
                double from = (u + 0.7 + (0.3 * k / unit.Volumes.Length)) / units.Count, width = 0.3 / unit.Volumes.Length / units.Count;
                volumes[unit.Volumes[k]] = KeepPaint(old, meshes[k], obj, p => Report(from + (width * p / 100.0)), cancel);
            }

            // 原版每修完一件就 ensure_on_bed()（allow_negative_z = false：无条件把最低点移到 z = 0）。
            objects[unit.Object] = VolumeReloadEdit.EnsureOnBed(obj with { Volumes = volumes.ToImmutable() });
            changedObjects.Add(unit.Object);
            repaired.Add(unit.Name);
            Report((u + 1.0) / units.Count);
        }

        report = new MeshRepairReport([.. repaired], [.. failed], [.. notices], changedObjects.Count > 0);
        if (changedObjects.Count == 0)
        {
            return SessionOutcome.Ok(current);
        }

        long triangles = objects.Sum(o => o.Volumes.Sum(v => (long)v.Mesh.TriangleCount));
        if (triangles > DocumentImport.MaxTriangles)
        {
            report = MeshRepairReport.None;
            return DocumentImport.Budget("triangles", triangles, DocumentImport.MaxTriangles);
        }

        return SessionOutcome.Ok(current with { Objects = objects.ToImmutable() });
    }

    /// <summary>修复时各种涂色的读写次序（多色、支撑、Z 缝、绒毛表面），其后是本库另有的涂色键。</summary>
    private static readonly PaintTarget[] PaintTargets = [PaintTarget.Color, PaintTarget.Support, PaintTarget.Seam, PaintTarget.FuzzySkin];

    private static readonly string[] OtherTargetKeys = ["paint_supports", "paint_seam", "paint_fuzzy_skin"];

    /// <summary>
    /// 换上修好的网格，并把旧网格上的四种涂色（及本库另有的涂色键）按几何位置映射过去（<see cref="RepairPaintRemap"/>）。没有涂色时只换网格。
    /// 量 0.2 mm 用第一个实例 · 零件变换的最大缩放。
    /// </summary>
    internal static DocumentVolume KeepPaint(DocumentVolume old, DocumentMesh mesh, DocumentObject obj, Action<int>? progress, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(old);
        ArgumentNullException.ThrowIfNull(mesh);
        ArgumentNullException.ThrowIfNull(obj);
        var channels = new List<ImmutableArray<string?>>();
        foreach (PaintTarget t in PaintTargets)
        {
            channels.Add(PaintEdit.Strings(old, t));
        }

        string[] extra = [.. old.OtherPaint.Keys.Where(k => Array.IndexOf(OtherTargetKeys, k) < 0)];
        foreach (string key in extra)
        {
            ImmutableArray<string?> a = old.OtherPaint[key];
            channels.Add(a.IsDefault || a.Length != old.Mesh.TriangleCount ? [] : a);
        }

        DocumentVolume fresh = old with { Mesh = mesh, PaintColor = [], BasePaintColor = [], OtherPaint = old.OtherPaint.Clear() };
        if (channels.All(c => c.IsDefaultOrEmpty || !c.Any(s => !string.IsNullOrEmpty(s))))
        {
            return fresh;
        }

        Affine34 m = obj.Instances.IsDefaultOrEmpty ? old.Transform : obj.Instances[0].Transform.Then(old.Transform);
        double scale = Math.Max(Math.Sqrt((m.A00 * m.A00) + (m.A10 * m.A10) + (m.A20 * m.A20)),
            Math.Max(Math.Sqrt((m.A01 * m.A01) + (m.A11 * m.A11) + (m.A21 * m.A21)), Math.Sqrt((m.A02 * m.A02) + (m.A12 * m.A12) + (m.A22 * m.A22))));
        ImmutableArray<string?>[] mapped = RepairPaintRemap.Remap(
            GeometryToolsEdit.Floats(old.Mesh), old.Mesh.Triangles, channels, GeometryToolsEdit.Floats(mesh), mesh.Triangles, scale, progress, cancel, out _);
        for (int c = 0; c < PaintTargets.Length; c++)
        {
            fresh = PaintEdit.WithStrings(fresh, PaintTargets[c], mapped[c]);
        }

        for (int k = 0; k < extra.Length; k++)
        {
            if (!mapped[PaintTargets.Length + k].IsDefaultOrEmpty)
            {
                fresh = fresh with { OtherPaint = fresh.OtherPaint.SetItem(extra[k], mapped[PaintTargets.Length + k]) };
            }
        }

        return fresh;
    }

    /// <summary>
    /// 修一个零件：网格（不带变换）存成临时 3MF → 服务修复 → 读回。成功时 <paramref name="mesh"/> 为修好的网格；这件失败时 <paramref name="reason"/> 为原版原因；
    /// 整次失败（服务不可用、临时文件 IO 错）时返回结局。两个临时文件无论成败都删掉。
    /// </summary>
    private static SessionOutcome? RepairOne(DocumentVolume volume, IMeshRepairService service, CancellationToken cancel, out DocumentMesh? mesh, out string? reason)
    {
        mesh = null;
        reason = null;
        string temp = Path.GetTempPath();
        string source = Path.Combine(temp, "slicecore-repair-" + Guid.NewGuid().ToString("N") + ".3mf");
        string destination = Path.Combine(temp, "slicecore-repair-" + Guid.NewGuid().ToString("N") + ".3mf");
        try
        {
            try
            {
                PrimitiveModel.WritePackage(PrimitiveModel.ModelXml(volume.Mesh, string.IsNullOrEmpty(volume.Name) ? "part" : volume.Name, 0), source);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return SessionOutcome.Fail("IoError", e.Message);
            }

            MeshRepairResult result = service.Repair(source, destination, cancel);
            cancel.ThrowIfCancellationRequested();
            switch (result.Status)
            {
                case MeshRepairStatus.Unavailable:
                    return SessionOutcome.Fail("Unsupported", result.Message ?? WindowsMeshRepair.InitializeFailedMessage);
                case MeshRepairStatus.Failed:
                    reason = result.Message ?? WindowsMeshRepair.RepairFailedMessage;
                    return null;
            }

            mesh = ReadBack(destination, cancel, out reason);
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return SessionOutcome.Fail("IoError", e.Message);
        }
        finally
        {
            Delete(source);
            Delete(destination);
        }
    }

    /// <summary>读回修好的 3MF：用现有读入器读，须恰好一个对象、一个零件，网格非空、坐标都是有限值。网格取文件里的坐标（实例 · 零件变换乘回去，读入器的居中不影响结果；行列式为负时翻转三角形）。</summary>
    internal static DocumentMesh? ReadBack(string path, CancellationToken cancel, out string? reason)
    {
        reason = ImportFailedMessage;
        if (!File.Exists(path) || DocumentImport.TryLoad(path, cancel, out DocumentImport.LoadedModel? loaded) is not null)
        {
            return null;
        }

        bool calibration = false;
        ImmutableArray<DocumentObject>.Builder objects = DocumentImport.CollectObjects(loaded!.Scene, null, sourceIndex: false, ref calibration, cancel);
        if (objects.Count == 0)
        {
            reason = NoObjectMessage;
            return null;
        }

        if (objects.Count > 1)
        {
            reason = ManyObjectsMessage;
            return null;
        }

        DocumentObject o = objects[0];
        if (o.Volumes.Length == 0)
        {
            reason = NoVolumeMessage;
            return null;
        }

        if (o.Volumes.Length > 1)
        {
            reason = ManyVolumesMessage;
            return null;
        }

        DocumentVolume v = o.Volumes[0];
        Affine34 m = o.Instances.IsDefaultOrEmpty ? v.Transform : o.Instances[0].Transform.Then(v.Transform);
        double[] c = v.Mesh.CoordinatesMm;
        int[] t = v.Mesh.Triangles;
        if (t.Length == 0)
        {
            reason = NoVolumeMessage;
            return null;
        }

        double[] coords = new double[c.Length];
        for (int k = 0; k + 2 < c.Length; k += 3)
        {
            (double x, double y, double z) = m.Apply(c[k], c[k + 1], c[k + 2]);
            if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z))
            {
                reason = ImportFailedMessage;
                return null;
            }

            coords[k] = x;
            coords[k + 1] = y;
            coords[k + 2] = z;
        }

        int[] tris = (int[])t.Clone();
        if (VolumeEdit.Determinant(m) < 0)
        {
            for (int k = 0; k + 2 < tris.Length; k += 3)
            {
                (tris[k + 1], tris[k + 2]) = (tris[k + 2], tris[k + 1]);
            }
        }

        reason = null;
        return new DocumentMesh(coords, tris);
    }

    private static void Delete(string path)
    {
        try
        {
            File.Delete(path);
            File.Delete(path + ".part");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 系统临时目录里的残留不影响结果。
        }
    }
}
