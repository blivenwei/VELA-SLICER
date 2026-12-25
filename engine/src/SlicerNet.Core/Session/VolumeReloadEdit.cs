using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using SlicerNet.Core.Mdl;
using SlicerNet.Core.Mesh;

namespace SlicerNet.Core.Session;

/// <summary>替换、重新加载请求里的一个文件：<see cref="Path"/> 为应用复制出的副本（引擎只读它），<see cref="SourceFile"/> 为用户文件的真实路径（只当作记录用的文字）。</summary>
public sealed record ReloadFile(string Path, string SourceFile);

public readonly record struct ReloadTarget(int ObjectIndex, int VolumeIndex, int File);

/// <summary>一次替换、重新加载请求（已过形状检查）：<see cref="Targets"/> 为重新加载，<see cref="Replacements"/> 为替换（"替换为 STL" 是只有一项替换的请求）。<see
/// cref="OwnedPath"/> 只在模型模式有。</summary>
public sealed record VolumeReloadRequest(ImmutableArray<ReloadFile> Files, ImmutableArray<ReloadTarget> Targets, ImmutableArray<ReloadTarget> Replacements, string OwnedPath);

/// <summary>请求的结果（成功时）：<see cref="Failed"/> 为没匹配到的重新加载目标，<see cref="MultiVolume"/> 为多于一个零件、不能替换的文件，<see cref="Notices"/> 为提示，<see
/// cref="Changed"/> 为是否有零件变了。</summary>
public sealed record VolumeReloadReport(ImmutableArray<string> Failed, ImmutableArray<string> MultiVolume, ImmutableArray<string> Notices, bool Changed)
{
    public static VolumeReloadReport None { get; } = new([], [], [], false);
}

/// <summary>
/// 替换为 STL、从磁盘重新加载。照官方 Snapmaker Orca 2.4.1 Plater.cpp（<c>reload_from_disk</c>、<c>replace_volume_with_stl</c>）：
/// 重新加载按来源序号、再按零件名匹配（不分大小写），同名对象取全部实体零件合并；新零件取新网格，配置叠旧的，类型、变换、换算标记取旧的。
/// 替换要求文件恰好一个对象一个零件；涂色按三角形序号搬，某种涂色超出新三角形数就整种丢（同原版切片时 <c>TriangleSelector::deserialize</c>）。
/// 每个改过的对象：原来没沉床就落床（<c>ensure_on_bed</c>），再排序（有替换时按类型完整排，只重新加载时粗排）。
/// 与原版的差异：先全部读入、任一读失败整次失败；每个目标只和自己的文件匹配；先换成零件 ID、最后统一排序；有贴花的对象、贴花零件、锁定盘上的对象拒绝。只建候选，不发布。
/// </summary>
public static class VolumeReloadEdit
{
    public const string Command = "model-reload-volumes";

    public const string ProjectCommand = "project-reload-volumes";

    public const string ShapeMessage =
        "model-reload-volumes takes files [{path, sourceFile}] (1..256), targets and replacements [{object, volume, file}] (1..4096 in all) and ownedPath.";

    public const string ProjectShapeMessage =
        "project-reload-volumes takes files [{path, sourceFile}] (1..256), targets and replacements [{objectId, volumeId, file}] (1..4096 in all).";

    public const string FileMessage = "Reload files must be existing absolute model paths with absolute source files.";

    public const string OutsideMessage = "Reload target outside model";

    public const string DuplicateMessage = "A part is named more than once in the reload request.";

    public const string NotReloadableMessage = "The part has no source file to reload from.";

    public const string PathMessage = "model-reload-volumes requires a new absolute owned .3mf path.";

    /// <summary>替换时涂色按三角形序号保留，三角形数不同时提示。</summary>
    public const string PaintNotice = "Painting was kept by triangle index and may be misplaced; please check.";

    public const int MaxFiles = 256;

    public const int MaxTargets = 4096;

    private const int MaxPayloadBytes = 4 * 1024 * 1024;

    private const double SinkingZThreshold = -0.001;

    private static readonly string[] Fields = ["files", "targets", "replacements", "ownedPath"];

    private static readonly string[] ProjectFields = ["files", "targets", "replacements"];

    private static readonly string[] FileFields = ["path", "sourceFile"];

    private static readonly string[] TargetFields = ["object", "volume", "file"];

    private static readonly string[] ProjectTargetFields = ["objectId", "volumeId", "file"];

    private static readonly string[] PaintKinds = ["paint_supports", "paint_seam", "paint_fuzzy_skin"];

    // ---------------------------------------------------------------- 载荷

    /// <summary>模型模式载荷：恰为 <c>files</c>、<c>targets</c>、<c>replacements</c>、<c>ownedPath</c>。文件 1～256 个，各为 <c>{path,
    /// sourceFile}</c>（绝对路径）；目标与替换合计 1～4096 个，各为 <c>{object, volume, file}</c>。owned 路径须是新的绝对 .3mf 路径。</summary>
    public static VolumeReloadRequest? Parse(JsonElement payload, out string? error)
    {
        error = ShapeMessage;
        if (!Exact(payload, Fields) || Encoding.UTF8.GetByteCount(payload.GetRawText()) > MaxPayloadBytes)
        {
            return null;
        }

        if (Lists(payload, TargetFields, out ImmutableArray<ReloadFile> files, out List<(long, long, int)>? targets, out List<(long, long, int)>? replacements, out error) is false)
        {
            return null;
        }

        if (payload.GetProperty("ownedPath") is not { ValueKind: JsonValueKind.String } owned || owned.GetString() is not { } text
            || string.IsNullOrWhiteSpace(text) || text.Length > 32768 || text.Contains('\0', StringComparison.Ordinal) || !Path.IsPathFullyQualified(text)
            || InstanceTransformEdit.CheckOwnedPath(text, out string? full) is not null)
        {
            error = PathMessage;
            return null;
        }

        error = null;
        return new VolumeReloadRequest(files, ToTargets(targets!), ToTargets(replacements!), full!);

        static ImmutableArray<ReloadTarget> ToTargets(List<(long O, long V, int F)> list) =>
            [.. list.Select(t => new ReloadTarget(t.O is < 0 or > int.MaxValue ? -1 : (int)t.O, t.V is < 0 or > int.MaxValue ? -1 : (int)t.V, t.F))];
    }

    /// <summary>模型模式：盘成员按位置算；目标对象任一实例在锁定盘上时拒绝。其余检查与施行见 <see cref="Build"/>。</summary>
    public static SessionOutcome Apply(DocumentState current, VolumeReloadRequest request, CancellationToken cancel, out VolumeReloadReport report)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(request);
        report = VolumeReloadReport.None;
        if (Check(current, request) is { } refused)
        {
            return refused;
        }

        PlateLayout? layout = PlateLayout.TryCreate(current.Config, current.Plates.Length);
        foreach (int o in Touched(request))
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

        return Build(current, request, cancel, out report);
    }

    // ---- 工程模式 ----

    /// <summary>工程模式（<c>project-reload-volumes</c>）：对象任一实例没有唯一的成员盘或在锁定盘上时拒绝；盘成员不变，最后做各盘设置校验。<c>workflowReport</c> 为 <c>{changed,
    /// failed, multiVolume, notices}</c>。</summary>
    public static ProjectGeomOutcome Project(DocumentState state, ProjectFacts facts, JsonElement payload, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(facts);
        if (!facts.MembershipVerified || !facts.ConfigurationSupported)
        {
            return ProjectGeomOutcome.Fail("Unsupported", ProjectGeomEdit.Unsupported);
        }

        if (Lists(payload, ProjectTargetFields, out ImmutableArray<ReloadFile> files, out List<(long, long, int)>? rawTargets, out List<(long, long, int)>? rawReplacements, out string? error) is false)
        {
            return ProjectGeomOutcome.Fail("InvalidArgument", error ?? ProjectShapeMessage);
        }

        if (Resolve(state, rawTargets!) is not { } targets || Resolve(state, rawReplacements!) is not { } replacements)
        {
            return ProjectGeomOutcome.Fail("InvalidArgument", ProjectGeomEdit.UnknownIdentity);
        }

        var request = new VolumeReloadRequest(files, targets, replacements, string.Empty);
        if (Check(state, request) is { } refused)
        {
            return ProjectGeomOutcome.Fail(refused);
        }

        foreach (int o in Touched(request))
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

        SessionOutcome built = Build(state, request, cancel, out VolumeReloadReport report);
        if (!built.Succeeded || built.State is not { } candidate)
        {
            return ProjectGeomOutcome.Fail(built);
        }

        if (ProjectGeomEdit.ValidatePlates(candidate, facts, "ConfigurationInvalid") is { } invalid)
        {
            return invalid;
        }

        return ProjectGeomOutcome.Ok(candidate, report: ReportJson(report));
    }

    /// <summary>工程模式的结果报告（<c>workflowReport</c>）：<c>{changed, failed, multiVolume, notices}</c>。</summary>
    public static string ReportJson(VolumeReloadReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer))
        {
            WriteReport(w, report);
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>写结果的四个字段（外层对象由调用方开）：不开对象时用于模型模式应答。</summary>
    public static void WriteReportFields(Utf8JsonWriter w, VolumeReloadReport report)
    {
        ArgumentNullException.ThrowIfNull(w);
        ArgumentNullException.ThrowIfNull(report);
        w.WriteBoolean("changed", report.Changed);
        Strings(w, "failed", report.Failed);
        Strings(w, "multiVolume", report.MultiVolume);
        Strings(w, "notices", report.Notices);

        static void Strings(Utf8JsonWriter w, string name, ImmutableArray<string> list)
        {
            w.WriteStartArray(name);
            foreach (string s in list)
            {
                w.WriteStringValue(s);
            }

            w.WriteEndArray();
        }
    }

    private static void WriteReport(Utf8JsonWriter w, VolumeReloadReport report)
    {
        w.WriteStartObject();
        WriteReportFields(w, report);
        w.WriteEndObject();
    }

    private static ImmutableArray<ReloadTarget>? Resolve(DocumentState state, List<(long ObjectId, long VolumeId, int File)> raw)
    {
        var b = ImmutableArray.CreateBuilder<ReloadTarget>(raw.Count);
        foreach ((long objectId, long volumeId, int file) in raw)
        {
            int o = -1, v = -1;
            for (int k = 0; k < state.Objects.Length && o < 0; k++)
            {
                o = objectId > 0 && state.Objects[k].Id == (ulong)objectId ? k : -1;
            }

            if (o < 0)
            {
                return null;
            }

            ImmutableArray<DocumentVolume> vols = state.Objects[o].Volumes;
            for (int k = 0; k < vols.Length && v < 0; k++)
            {
                v = volumeId > 0 && vols[k].Id == (ulong)volumeId ? k : -1;
            }

            if (v < 0)
            {
                return null;
            }

            b.Add(new ReloadTarget(o, v, file));
        }

        return b.MoveToImmutable();
    }

    // ---------------------------------------------------------------- 检查

    /// <summary>读文件之前的检查：序号越界、同一零件出现两次、对象带贴花、贴花零件、重新加载的零件没有来源。</summary>
    internal static SessionOutcome? Check(DocumentState current, VolumeReloadRequest request)
    {
        var seen = new HashSet<(int, int)>();
        foreach (ReloadTarget t in request.Targets.Concat(request.Replacements))
        {
            if (t.ObjectIndex < 0 || t.ObjectIndex >= current.Objects.Length || t.VolumeIndex < 0 || t.VolumeIndex >= current.Objects[t.ObjectIndex].Volumes.Length
                || t.File < 0 || t.File >= request.Files.Length)
            {
                return SessionOutcome.Fail("InvalidArgument", OutsideMessage);
            }

            if (!seen.Add((t.ObjectIndex, t.VolumeIndex)))
            {
                return SessionOutcome.Fail("InvalidArgument", DuplicateMessage);
            }

            DocumentObject obj = current.Objects[t.ObjectIndex];
            if (obj.Volumes[t.VolumeIndex].Derived is not null)
            {
                return SessionOutcome.Fail("InvalidArgument", DecalGuards.DerivedPartMessage);
            }

            if (DecalGuards.HasDecals(obj))
            {
                return SessionOutcome.Fail("InvalidArgument", DecalGuards.StructuralMessage);
            }
        }

        foreach (ReloadTarget t in request.Targets)
        {
            if (!Reloadable(current.Objects[t.ObjectIndex].Volumes[t.VolumeIndex]))
            {
                return SessionOutcome.Fail("InvalidArgument", NotReloadableMessage);
            }
        }

        return null;
    }

    /// <summary>照原版 <c>reloadable_volumes</c>：不是内置生成的（本库为来源清空的）、来源路径非空、有扩展名。</summary>
    public static bool Reloadable(DocumentVolume v)
    {
        ArgumentNullException.ThrowIfNull(v);
        return !v.SourceCleared && !string.IsNullOrEmpty(v.SourceFile) && Path.GetExtension(v.SourceFile).Length > 0;
    }

    private static SortedSet<int> Touched(VolumeReloadRequest request) => [.. request.Targets.Concat(request.Replacements).Select(t => t.ObjectIndex)];

    // ---------------------------------------------------------------- 施行

    /// <summary>检查、全部读入、换成零件 ID、重新加载、替换、每个对象收尾。任何文件读失败整次失败，状态不变。没有零件变了时状态不变、<see cref="VolumeReloadReport.Changed"/> 为假。</summary>
    internal static SessionOutcome Build(DocumentState current, VolumeReloadRequest request, CancellationToken cancel, out VolumeReloadReport report)
    {
        report = VolumeReloadReport.None;
        if (Check(current, request) is { } refused)
        {
            return refused;
        }

        // 1. 先全部读入（只读请求里用到的文件）。
        var used = new SortedSet<int>(request.Targets.Concat(request.Replacements).Select(t => t.File));
        var loaded = new Dictionary<int, ImmutableArray<DocumentObject>>();
        foreach (int f in used)
        {
            cancel.ThrowIfCancellationRequested();
            if (Load(request.Files[f], cancel, out ImmutableArray<DocumentObject> read) is { } failed)
            {
                return failed;
            }

            loaded[f] = read;
        }

        // 2. 目标换成零件 ID；改动前的对象（判断沉床用）。
        var before = current.Objects;
        var objects = current.Objects.ToBuilder();
        var reloadIds = request.Targets.Select(t => (Object: t.ObjectIndex, Id: before[t.ObjectIndex].Volumes[t.VolumeIndex].Id, t.File)).ToList();
        var replaceIds = request.Replacements.Select(t => (Object: t.ObjectIndex, Id: before[t.ObjectIndex].Volumes[t.VolumeIndex].Id, t.File)).ToList();
        ulong next = current.NextId;
        var failedList = new List<string>();
        var multi = new List<string>();
        var notices = new List<string>();
        var changedObjects = new SortedSet<int>();
        // 换掉网格的零件（按 GUID）与它的装配位置要补的位移：给装配模型当场跟上用。
        var leafShifts = new Dictionary<string, MeshOffset>(StringComparer.Ordinal);
        var replacedObjects = new SortedSet<int>();

        // 3. 重新加载：按用户路径排序后逐个文件，只匹配指向它的目标。
        foreach (int f in used.OrderBy(f => request.Files[f].SourceFile, StringComparer.Ordinal).ThenBy(f => f))
        {
            ReloadFile file = request.Files[f];
            string fileName = Path.GetFileName(file.SourceFile);
            foreach ((int o, ulong id, int tf) in reloadIds)
            {
                if (tf != f)
                {
                    continue;
                }

                cancel.ThrowIfCancellationRequested();
                DocumentObject obj = objects[o];
                int v = IndexOf(obj, id);
                DocumentVolume old = obj.Volumes[v];
                if (Match(old, fileName, loaded[f], file.SourceFile, out string? failedName) is not { } fresh)
                {
                    failedList.Add(failedName!);
                    continue;
                }

                DocumentVolume volume = Merge(fresh, old) with
                {
                    Id = next++,
                    Type = old.Type,
                    SourceOffset = old.SourceOffset,
                    SourceObjectIndex = old.SourceObjectIndex,
                    SourceVolumeIndex = old.SourceVolumeIndex,
                    Transform = old.Transform,
                    // 还是同一个零件：GUID 与装配位置照旧（原版换上去的是没有这两样的新零件；D-UI-024 第 13 节）。
                    PartGuid = old.PartGuid,
                    Assemble = old.Assemble,
                };
                volume = ConvertUnits(volume, old);
                if (old.PartGuid is { Length: > 0 } reloaded)
                {
                    leafShifts[reloaded] = default; // 重新加载不挪网格的坐标系
                }

                objects[o] = obj with { Volumes = obj.Volumes.SetItem(v, volume) };
                changedObjects.Add(o);
            }
        }

        // 4. 替换：逐条；文件不是恰好一个对象一个零件时这一条不做，指向同一文件的后面条目也不做（原版"跳出这一组"）。
        var skipped = new HashSet<int>();
        foreach ((int o, ulong id, int f) in replaceIds)
        {
            cancel.ThrowIfCancellationRequested();
            if (skipped.Contains(f))
            {
                continue;
            }

            ImmutableArray<DocumentObject> fileObjects = loaded[f];
            if (fileObjects.Length != 1 || fileObjects[0].Volumes.Length != 1)
            {
                skipped.Add(f);
                multi.Add(request.Files[f].SourceFile);
                continue;
            }

            DocumentObject obj = objects[o];
            int v = IndexOf(obj, id);
            DocumentVolume old = obj.Volumes[v];
            DocumentVolume fresh = fileObjects[0].Volumes[0];
            MeshOffset shift = (fresh.SourceOffset ?? default).Minus(old.SourceOffset ?? default);
            Affine34 t = old.Transform;
            DocumentVolume volume = Merge(fresh, old) with
            {
                Id = next++,
                Type = old.Type,
                Transform = t with
                {
                    A03 = t.A03 + (t.A00 * shift.X) + (t.A01 * shift.Y) + (t.A02 * shift.Z),
                    A13 = t.A13 + (t.A10 * shift.X) + (t.A11 * shift.Y) + (t.A12 * shift.Z),
                    A23 = t.A23 + (t.A20 * shift.X) + (t.A21 * shift.Y) + (t.A22 * shift.Z),
                },
                // 还是同一个零件：GUID 不变；记过的装配位置补上同一个中心差，零件在装配视图里也原地不动。没记过的仍然不记
                // （未记录时取零件变换，上面已经补过）。原版换上去的是没有这两样的新零件（D-UI-024 第 13 节）。
                PartGuid = old.PartGuid,
                Assemble = old.Assemble is { } a ? AssemblePose.Shifted(a, shift.X, shift.Y, shift.Z) : null,
            };
            volume = ConvertUnits(volume, old);
            if (old.PartGuid is { Length: > 0 } replaced)
            {
                // 装配模型里的那一份补同一个中心差；换算过单位的零件装配位置停在原处（ConvertUnits），不补。
                leafShifts[replaced] = old.SourceInInches || old.SourceInMeters ? default : shift;
            }

            volume = CarryPaint(volume, old, out bool remapped);
            if (remapped && !notices.Contains(PaintNotice))
            {
                notices.Add(PaintNotice);
            }

            obj = obj with { Volumes = obj.Volumes.SetItem(v, volume) };
            if (obj.Volumes.Length == 1)
            {
                obj = obj with { Name = volume.Name };
            }

            objects[o] = obj;
            changedObjects.Add(o);
            replacedObjects.Add(o);
        }

        report = new VolumeReloadReport([.. failedList], [.. multi], [.. notices], changedObjects.Count > 0);
        if (changedObjects.Count == 0)
        {
            return SessionOutcome.Ok(current);
        }

        // 5. 每个改过的对象收尾：落床、排序。
        foreach (int o in changedObjects)
        {
            DocumentObject obj = objects[o];
            if (!Sinking(before[o]))
            {
                obj = EnsureOnBed(obj);
            }

            var list = obj.Volumes.ToList();
            if (replacedObjects.Contains(o))
            {
                DecalDerivation.SortVolumes(list);
            }
            else
            {
                CoarseSort(list);
            }

            objects[o] = obj with { Volumes = [.. list] };
        }

        // 三角形数不设上限（负责人 2026-12-18 选甲，照原版：原版导入、粘贴、克隆、铺满打印板都不按三角形数拒绝）；内存不够时报 "Not enough memory"（MemoryCheck）。
        // 装配模型里指着这些零件的那一份当场跟上新网格（D-UI-024 13.3 第 2 条）。
        return SessionOutcome.Ok(AssemblyEdit.PropagateMeshes(current, current with { Objects = objects.ToImmutable(), NextId = next }, leafShifts));
    }

    private static int IndexOf(DocumentObject obj, ulong id)
    {
        for (int k = 0; k < obj.Volumes.Length; k++)
        {
            if (obj.Volumes[k].Id == id)
            {
                return k;
            }
        }

        throw new InvalidOperationException("reload target volume vanished");
    }

    /// <summary>
    /// 读一个文件（同 Load...、追加的读入）：网格格式的零件居中并记源偏移；<see cref="ReloadFile.SourceFile"/> 作为来源路径补进零件。
    /// 原版读入后的 <c>center_around_origin</c>、<c>ensure_on_bed</c> 只动零件与实例的平移，新零件的变换随后取旧零件的，所以这里不做。
    /// </summary>
    private static SessionOutcome? Load(ReloadFile file, CancellationToken cancel, out ImmutableArray<DocumentObject> objects)
    {
        objects = [];
        if (DocumentImport.TryLoad(file.Path, cancel, out DocumentImport.LoadedModel? loaded) is { } loadFailed)
        {
            return SessionOutcome.Fail(loadFailed.ErrorCode, loadFailed.Message + ": " + Path.GetFileName(file.SourceFile));
        }

        Scene scene = loaded!.Scene;
        bool calibration = false;
        ImmutableArray<DocumentObject>.Builder b = DocumentImport.CollectObjects(scene, null, sourceIndex: false, ref calibration, cancel, sourceFile: file.SourceFile);
        if (scene.Features.MeshFileInput)
        {
            for (int o = 0; o < b.Count; o++)
            {
                b[o] = DocumentImport.CenterVolumeGeometry(b[o], recordOffset: true);
            }
        }

        if (b.Count == 0)
        {
            return SessionOutcome.Fail("ImportFailed", VolumeEdit.NoGeometryMessage + ": " + Path.GetFileName(file.SourceFile));
        }

        objects = b.ToImmutable();
        return null;
    }

    /// <summary>重新加载的匹配；没匹配到时 <paramref name="failedName"/> 为来源路径（有来源时）或零件名。</summary>
    private static DocumentVolume? Match(DocumentVolume old, string fileName, ImmutableArray<DocumentObject> objects, string sourceFile, out string? failedName)
    {
        bool hasSource = !string.IsNullOrEmpty(old.SourceFile) && string.Equals(Path.GetFileName(old.SourceFile), fileName, StringComparison.OrdinalIgnoreCase);
        bool hasName = !string.IsNullOrEmpty(old.Name) && string.Equals(old.Name, fileName, StringComparison.OrdinalIgnoreCase);
        failedName = hasSource || string.IsNullOrEmpty(old.Name) ? old.SourceFile ?? string.Empty : old.Name;
        if (!hasSource && !hasName)
        {
            return null;
        }

        // 按序号：新文件里该零件的来源路径须与旧的逐字相同。
        if (hasSource && old.SourceObjectIndex >= 0 && old.SourceObjectIndex < objects.Length)
        {
            DocumentObject o = objects[old.SourceObjectIndex];
            if (old.SourceVolumeIndex >= 0 && old.SourceVolumeIndex < o.Volumes.Length
                && string.Equals(o.Volumes[old.SourceVolumeIndex].SourceFile, old.SourceFile, StringComparison.Ordinal))
            {
                return o.Volumes[old.SourceVolumeIndex];
            }
        }

        if (!hasName)
        {
            return null;
        }

        // 按名字：第一个同名零件；同一循环里对象名相同时取该对象全部实体零件合并（原版为 STEP 整个对象读成一个零件的情况）。
        foreach (DocumentObject o in objects)
        {
            foreach (DocumentVolume v in o.Volumes)
            {
                if (string.Equals(v.Name, old.Name, StringComparison.Ordinal))
                {
                    return v;
                }
            }

            if (string.Equals(o.Name, old.Name, StringComparison.Ordinal))
            {
                return Merged(o, sourceFile);
            }
        }

        return null;
    }

    /// <summary>原版 <c>ModelObject::mesh()</c> 再 <c>add_volume</c>：全部实例 · 实体零件合并（左手变换翻转三角形），居中；名字为对象名，来源为文件。</summary>
    private static DocumentVolume? Merged(DocumentObject o, string sourceFile)
    {
        var coords = new List<float>();
        var tris = new List<int>();
        foreach (DocumentInstance inst in o.Instances)
        {
            foreach (DocumentVolume v in o.Volumes)
            {
                if (v.Type != DocumentVolumeType.ModelPart)
                {
                    continue;
                }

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

                bool flip = VolumeEdit.Determinant(m) < 0;
                int[] t = v.Mesh.Triangles;
                for (int k = 0; k + 2 < t.Length; k += 3)
                {
                    tris.Add(baseIndex + t[k]);
                    tris.Add(baseIndex + (flip ? t[k + 2] : t[k + 1]));
                    tris.Add(baseIndex + (flip ? t[k + 1] : t[k + 2]));
                }
            }
        }

        if (tris.Count == 0)
        {
            return null;
        }

        (DocumentMesh mesh, MeshOffset shift) = VolumeEdit.Centre([.. coords], [.. tris]);
        return new DocumentVolume(0, o.Name, DocumentVolumeType.ModelPart, mesh, Affine34.Identity, DocumentState.EmptySettings, [])
        {
            SourceFile = sourceFile,
            SourceOffset = shift,
        };
    }

    /// <summary>新零件叠旧配置（<c>config.apply</c>，旧键覆盖）：<c>Config</c> 与原文 <c>Exact</c> 成对合并（同删除并入对象设置）。</summary>
    private static DocumentVolume Merge(DocumentVolume fresh, DocumentVolume old) => fresh with
    {
        Config = fresh.Config.SetItems(old.Config),
        Exact = fresh.Exact.RemoveRange(old.Config.Keys).SetItems(old.Exact),
        Derived = null,
        SourceCleared = false,
        BasePaintColor = [],
    };

    /// <summary>
    /// 照原版 <c>convert_from_imperial_units</c> / <c>convert_from_meters</c>：网格按单精度放大 25.4 / 1000 倍，零件偏移置零，记标记。
    /// 两个标记都为真时两个都乘（先 1000 再 25.4）；原版 <c>if / else if</c> 只乘英寸，重新加载后零件缩小 1000 倍，这里不照搬。
    /// </summary>
    private static DocumentVolume ConvertUnits(DocumentVolume volume, DocumentVolume old)
    {
        if (!old.SourceInInches && !old.SourceInMeters)
        {
            return volume;
        }

        double[] c = volume.Mesh.CoordinatesMm;
        double[] scaled = new double[c.Length];
        for (int k = 0; k < c.Length; k++)
        {
            float x = (float)c[k];
            x = old.SourceInMeters ? x * 1000f : x;
            x = old.SourceInInches ? x * 25.4f : x;
            scaled[k] = x;
        }

        return volume with
        {
            Mesh = new DocumentMesh(scaled, volume.Mesh.Triangles),
            Transform = volume.Transform with { A03 = 0, A13 = 0, A23 = 0 },
            // 零件偏移清零是原版对打印变换的规则；装配位置没有对应的规则，停在原处（D-UI-024 13.3 第 1 条）。
            Assemble = AssemblePose.Volume(old),
            SourceInInches = old.SourceInInches || volume.SourceInInches,
            SourceInMeters = old.SourceInMeters || volume.SourceInMeters,
        };
    }

    /// <summary>
    /// 替换时的涂色：四种涂色各自按三角形序号搬到新零件。原版切片时某种涂色有涂过的序号超出新三角形数就整种作废，否则按序号套用；这里直接存这个结果。
    /// 旧零件有涂色、三角形数又不同时 <paramref name="remapped"/> 为真（用于提示）。
    /// </summary>
    internal static DocumentVolume CarryPaint(DocumentVolume volume, DocumentVolume old, out bool remapped)
    {
        int n = volume.Mesh.TriangleCount;
        bool painted = Any(old.PaintColor) || old.OtherPaint.Values.Any(Any);
        remapped = painted && n != old.Mesh.TriangleCount;
        ImmutableSortedDictionary<string, ImmutableArray<string?>>.Builder other = ImmutableSortedDictionary.CreateBuilder<string, ImmutableArray<string?>>(StringComparer.Ordinal);
        foreach (string kind in PaintKinds)
        {
            if (old.OtherPaint.TryGetValue(kind, out ImmutableArray<string?> strings) && Carry(strings, n) is { IsDefaultOrEmpty: false } carried)
            {
                other[kind] = carried;
            }
        }

        // 本库另有的涂色键（若有）原样照同一规则搬。
        foreach (KeyValuePair<string, ImmutableArray<string?>> kv in old.OtherPaint)
        {
            if (Array.IndexOf(PaintKinds, kv.Key) < 0 && Carry(kv.Value, n) is { IsDefaultOrEmpty: false } carried)
            {
                other[kv.Key] = carried;
            }
        }

        return volume with { PaintColor = Carry(old.PaintColor, n), OtherPaint = other.ToImmutable() };

        static bool Any(ImmutableArray<string?> a) => !a.IsDefaultOrEmpty && a.Any(s => !string.IsNullOrEmpty(s));
    }

    /// <summary>一种涂色按序号搬到 <paramref name="n"/> 个三角形：序号 ≥ n 处有值则整种丢（空），否则取前 n 个、不够补空；没有任何值时为空。</summary>
    internal static ImmutableArray<string?> Carry(ImmutableArray<string?> strings, int n)
    {
        if (strings.IsDefaultOrEmpty || !strings.Any(s => !string.IsNullOrEmpty(s)))
        {
            return [];
        }

        for (int k = n; k < strings.Length; k++)
        {
            if (!string.IsNullOrEmpty(strings[k]))
            {
                return [];
            }
        }

        var b = ImmutableArray.CreateBuilder<string?>(n);
        for (int k = 0; k < n; k++)
        {
            b.Add(k < strings.Length ? strings[k] : null);
        }

        return b.MoveToImmutable();
    }

    private static bool Sinking(DocumentObject o) =>
        !o.Instances.IsDefaultOrEmpty && PlateLayout.WorldBounds(o, o.Instances[0]) is { } w && w.MinZ < SinkingZThreshold;

    /// <summary>照原版 <c>ensure_on_bed()</c>：按第一个实例的最低点把全部实例一起平移到 Z = 0。</summary>
    internal static DocumentObject EnsureOnBed(DocumentObject o)
    {
        if (o.Instances.IsDefaultOrEmpty || PlateLayout.WorldBounds(o, o.Instances[0]) is not { } w || w.MinZ == 0)
        {
            return o;
        }

        return DocumentImport.Translate(o, 0, 0, -w.MinZ);
    }

    /// <summary>原版 <c>sort_volumes(false)</c>：类型大于修改器的按类型，其余一律当作修改器（实体、负零件、修改器同一组保持原次序），稳定排序。</summary>
    internal static void CoarseSort(List<DocumentVolume> volumes)
    {
        static int Key(DocumentVolume v) => Math.Max(DecalDerivation.SortKey(v.Type), (int)DocumentVolumeType.ParameterModifier);
        var order = volumes.Select((v, i) => (Key: Key(v), Index: i, V: v)).OrderBy(x => x.Key).ThenBy(x => x.Index).ToList();
        for (int i = 0; i < order.Count; i++)
        {
            volumes[i] = order[i].V;
        }
    }

    // ---- 小工具 ----

    private static bool Lists(JsonElement payload, string[] targetFields, out ImmutableArray<ReloadFile> files, out List<(long, long, int)>? targets,
        out List<(long, long, int)>? replacements, out string? error)
    {
        files = [];
        targets = null;
        replacements = null;
        bool project = targetFields == ProjectTargetFields;
        error = project ? ProjectShapeMessage : ShapeMessage;
        if (payload.ValueKind != JsonValueKind.Object
            || !payload.TryGetProperty("files", out JsonElement f) || f.ValueKind != JsonValueKind.Array || f.GetArrayLength() is 0 or > MaxFiles
            || !payload.TryGetProperty("targets", out JsonElement t) || t.ValueKind != JsonValueKind.Array
            || !payload.TryGetProperty("replacements", out JsonElement r) || r.ValueKind != JsonValueKind.Array
            || t.GetArrayLength() + r.GetArrayLength() is 0 or > MaxTargets)
        {
            return false;
        }

        var fb = ImmutableArray.CreateBuilder<ReloadFile>(f.GetArrayLength());
        foreach (JsonElement item in f.EnumerateArray())
        {
            if (!Exact(item, FileFields) || FullPath(item.GetProperty("path")) is not { } path || FullPath(item.GetProperty("sourceFile")) is not { } source
                || !File.Exists(path))
            {
                error = FileMessage;
                return false;
            }

            fb.Add(new ReloadFile(path, source));
        }

        files = fb.MoveToImmutable();
        if (Entries(t, targetFields, project) is not { } tl || Entries(r, targetFields, project) is not { } rl)
        {
            return false;
        }

        targets = tl;
        replacements = rl;
        error = null;
        return true;
    }

    private static List<(long, long, int)>? Entries(JsonElement list, string[] fields, bool project)
    {
        var result = new List<(long, long, int)>(list.GetArrayLength());
        foreach (JsonElement e in list.EnumerateArray())
        {
            if (!Exact(e, fields) || !e.GetProperty(fields[0]).TryGetInt64(out long a) || !e.GetProperty(fields[1]).TryGetInt64(out long b)
                || !e.GetProperty("file").TryGetInt32(out int file) || (project ? a <= 0 || b <= 0 : a < 0 || b < 0) || file < 0)
            {
                return null;
            }

            result.Add((a, b, file));
        }

        return result;
    }

    private static string? FullPath(JsonElement value)
    {
        string? text = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        if (string.IsNullOrWhiteSpace(text) || text.Length > 32768 || text.Contains('\0', StringComparison.Ordinal) || !Path.IsPathFullyQualified(text))
        {
            return null;
        }

        try
        {
            return Path.GetFullPath(text);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static bool Exact(JsonElement value, string[] fields)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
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
