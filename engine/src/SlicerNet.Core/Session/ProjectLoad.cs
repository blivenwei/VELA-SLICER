using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using SlicerNet.Core.Config;
using SlicerNet.Core.Mdl;
using SlicerNet.Core.Mesh;

namespace SlicerNet.Core.Session;

/// <summary>
/// 一块盘载入时定下的东西：3MF 中的序号、盘原点、该盘按自己的耗材映射组合出的配置（不含盘层配置；与全局相同时为同一引用）与其预设选择元数据、
/// 组合失败的原因、盘记录里的切片产物路径（摘要 <c>artifactState</c>）。
/// </summary>
public sealed record ProjectPlatePlan(int FileIndex, double OriginX, double OriginY, SessionConfig? Composed, string? ResolvedJson, string? ComposeError,
    string GcodePath, string ThumbnailPath)
{
    /// <summary>源包里该盘的序号（0 起，照写盘图时按它取）；-1 为工作流新加的盘，源包里没有。null 时同 <see cref="FileIndex"/>（盘次序没变过）。</summary>
    public int? SourceFileIndex { get; init; }

    /// <summary>源包里的序号，没有时 -1。</summary>
    public int SourceIndex => SourceFileIndex ?? FileIndex;

    /// <summary>盘次序变后的新序号；源包里的序号记住不变。</summary>
    public ProjectPlatePlan Renumbered(int index) => index == FileIndex ? this : this with { SourceFileIndex = SourceIndex, FileIndex = index };
}

/// <summary>工程载入时的事实：预设能否重建（<c>configurationSupported</c>，不能时 <see cref="ConfigurationError"/>
/// 为原因或空串）、成员表是否可验证、文件的工程配置（只含文件里有的键）、源路径与哈希、各盘的载入计划（按盘实体 ID）。</summary>
public sealed record ProjectFacts(
    bool ConfigurationSupported,
    string ConfigurationError,
    bool MembershipVerified,
    bool HasProjectSettings,
    ImmutableSortedDictionary<string, string> GlobalConfig,
    string SourcePath,
    string SourceArchiveSha256,
    string ProjectUuid,
    ImmutableDictionary<ulong, ProjectPlatePlan> Plates)
{
    /// <summary>实例 ID → 源 3MF 的对象资源号（摘要 <c>members[].sourceObjectId</c>；不是十进制整数时为 0）。</summary>
    public ImmutableDictionary<ulong, int> SourceObjectIds { get; init; } = ImmutableDictionary<ulong, int>.Empty;

    /// <summary>打开时的两个逐头组合开关（<c>processFollowsNozzle</c> / <c>nozzleFilamentEnabled</c>）：project-save 照原版以同样的开关重开所存文件再比较。</summary>
    public bool ProcessFollowsNozzle { get; init; } = true;

    /// <inheritdoc cref="ProcessFollowsNozzle"/>
    public bool NozzleFilamentEnabled { get; init; } = true;

    /// <summary>打开时的宿主开关"自动生成混色渐变"（project-open 的 <c>autoGenerateGradients</c>）：工程按打开时的取值固定。开时混色行照原版生成配对行，带自动行的工程照常打开、编辑与切片；关时照旧拒绝。</summary>
    public bool AutoGenerateGradients { get; init; }

    /// <summary>
    /// 载入时的 <see cref="GlobalConfig"/>（之后不再改）：project-save 据此认出工作流、换预设等改过的文件键，其余键照源包原文写回。
    /// 不经载入建的事实为 null（全部按 <see cref="GlobalConfig"/> 写）。
    /// </summary>
    public ImmutableSortedDictionary<string, string>? LoadedGlobalConfig { get; init; }

    /// <summary>载入时的盘实体 ID（盘记录次序）：project-save 据此判断盘集是否加、删、改号过（拒绝条件）。不经载入建的事实为 null（视为改过）。</summary>
    public ImmutableArray<ulong>? LoadedPlateIds { get; init; }

    /// <summary>全局编辑层（<c>project-set-configuration</c> 整层替换）：键 → 请求原文（已校验读得成）。叠在每块盘的组合结果之上、盘配置之下；载入时为空。</summary>
    public ImmutableSortedDictionary<string, string> GlobalOverrides { get; init; } = DocumentState.EmptySettings;

    /// <summary>工程状态的告警（摘要 <c>importWarnings</c>，每项为一个 JSON 值的紧凑写法、对象键按字节序）：打开时不在任何盘上的实例 <c>unassignedInstance</c>；追加、排布每作废一块盘的产物追加
    /// <c>projectWorkflowEdit</c>。随状态复制。</summary>
    public ImmutableArray<string> ImportWarnings { get; init; } = [];

    /// <summary>源包的清单、内嵌预设、模型元数据与生成程序（摘要 <c>assets</c>、<c>embeddedPresets</c>、<c>metadata</c>、<c>vendor</c>）。</summary>
    public ProjectArchiveFacts Archive { get; init; } = ProjectArchiveFacts.Empty;

    /// <summary>实例 ID → 载入时的 identify_id（摘要 <c>loadedId</c> / <c>members[].identifyId</c>；之后新建的实例没有，为 0）。</summary>
    public ImmutableDictionary<ulong, ulong> LoadedIds { get; init; } = ImmutableDictionary<ulong, ulong>.Empty;

    /// <summary>工程状态经过 <c>clone_project_state</c>：原版盘配置、耗材预设、换机、涂色、几何 / 文字工具、切割、变换、摆放、层高、混色编辑与快照恢复 / 候选都在副本上做，之后摘要的
    /// <c>processSources</c> 照原版实测为空数组；全局编辑层与对象配置原地改，不置此位。换机在副本上重新选中打印机，之后摘要的每头来源照原版实测恢复，清掉此位。</summary>
    public bool BundleCloned { get; init; }

    /// <summary>应用自有副本的目录 <c>&lt;profile&gt;/projects/&lt;uuid&gt;</c>；没有配置文件夹（<c>ORCA_PROFILE_DATA_DIR</c> 未设）或重开比较的临时载入为 null（直接读
    /// <see cref="SourcePath"/>）。最后一个引用它的权威与快照释放时删除。</summary>
    public string? OwnedRoot { get; init; }

    /// <summary>会话读的源包：自有副本 <c>source.3mf</c>，没有副本时为 <see cref="SourcePath"/>。</summary>
    public string ArchivePath => OwnedRoot is null ? SourcePath : Path.Combine(OwnedRoot, ProjectLoad.OwnedArchiveName);

    /// <summary>显示名（原文件名）：内嵌耗材预设改名 <c>"&lt;原名&gt;(&lt;文件名&gt;)"</c> 用它。</summary>
    public string DisplayName { get; init; } = string.Empty;
}

public sealed record ProjectLoadOutcome(string ErrorCode, string? Message, DocumentState? State = null, ProjectFacts? Facts = null)
{
    public bool Succeeded => ErrorCode == SessionOutcome.Success;

    internal static ProjectLoadOutcome Fail(string code, string message) => new(code, message);
}

/// <summary>工程模式的载入与按盘派生。载入照原版 <c>load_full_project</c> 的次序：读 3MF（全部盘、保持文件坐标）→ 预设重建（<see
/// cref="ProjectOpen.Compose"/>，组合不了时照原版"打开成功、<c>configurationSupported</c> = false"）→ 盘成员恢复 → 盘原点。派生：只留该盘成员，配置为该盘的有效配置。</summary>
public static class ProjectLoad
{
    private const string FilamentMapKey = "filament_map";
    private const string FilamentVolumeMapKey = "filament_volume_map";

    public const string OwnedArchiveName = "source.3mf";

    /// <summary>
    /// 新自有副本目录 <c>weakly_canonical(&lt;profile&gt;)/projects/&lt;uuid&gt;</c>（不建，只取路径）：配置文件夹取 <c>ORCA_PROFILE_DATA_DIR</c>；
    /// 未设时为 null（不复制，直接读源文件）。
    /// </summary>
    public static string? FreshOwnedRoot()
    {
        if (Environment.GetEnvironmentVariable("ORCA_PROFILE_DATA_DIR") is not { Length: > 0 } profile)
        {
            return null;
        }

        return Path.Combine(WeaklyCanonical(Path.GetFullPath(profile)), "projects", Guid.NewGuid().ToString("D"));
    }

    /// <summary>删去自有副本目录（尽力而为，错误忽略）。</summary>
    public static void DeleteOwned(string? root)
    {
        if (root is null)
        {
            return;
        }

        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>std::filesystem::weakly_canonical：存在的前缀逐段解开符号链接，其余照抄（macOS 上 /var → /private/var）。</summary>
    private static string WeaklyCanonical(string full)
    {
        string root = Path.GetPathRoot(full) ?? string.Empty;
        string current = root;
        string[] parts = full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length; i++)
        {
            string next = Path.Combine(current, parts[i]);
            FileSystemInfo info = new DirectoryInfo(next);
            if (!info.Exists)
            {
                return Path.Combine([current, .. parts[i..]]);
            }

            for (int hops = 0; hops < 40 && info.LinkTarget is { } target; hops++)
            {
                next = Path.GetFullPath(target, Path.GetDirectoryName(next) ?? current);
                info = new DirectoryInfo(next);
            }

            current = next;
        }

        return current;
    }

    /// <summary>
    /// 载入 <paramref name="path"/>。<paramref name="ownedRoot"/> 非 null 时照原版先在原文件上判存在、预算、扩展名，再新建该目录、把源文件复制为 <c>source.3mf</c> 并只从副本载入；
    /// 载入失败时删去该目录，成功时目录归返回的事实（<see cref="ProjectFacts.OwnedRoot"/>），由调用方在最后一个引用释放时删除。失败时的码与文字照原版（读入器本身的拒绝沿用 import 的码与文字）。
    /// </summary>
    public static ProjectLoadOutcome Run(string path, bool processFollowsNozzle, bool nozzleFilamentEnabled, PresetLibrary library, CancellationToken cancel,
        string? ownedRoot = null, string? displayName = null, bool autoGenerateGradients = false, string? sourceFile = null, ProjectUserFilaments? userFilaments = null,
        IReadOnlyDictionary<string, string>? switchDefaults = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(library);

        // 原版次序：文件存在 → 文件预算 → 扩展名。
        if (!File.Exists(path))
        {
            return ProjectLoadOutcome.Fail("IoError", "Project source not found");
        }

        long length;
        try
        {
            length = new FileInfo(path).Length;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return ProjectLoadOutcome.Fail("IoError", "Project source not found");
        }

        if (length > DocumentImport.MaxFileBytes) // 只剩容量上限（DocumentImport.MaxFileBytes，负责人 2026-12-18 选甲撤掉 500 MB）
        {
            return ProjectLoadOutcome.Fail("Unsupported", "Import budget exceeded: fileBytes " + length.ToString(CultureInfo.InvariantCulture) + " > limit "
                + DocumentImport.MaxFileBytes.ToString(CultureInfo.InvariantCulture));
        }

        if (!string.Equals(Path.GetExtension(path), ".3mf", StringComparison.OrdinalIgnoreCase))
        {
            return ProjectLoadOutcome.Fail("Unsupported", "Complete project open requires a 3MF archive");
        }

        string name = displayName ?? Path.GetFileName(path);
        if (ownedRoot is null)
        {
            return Load(path, Path.GetFullPath(path), name, null, processFollowsNozzle, nozzleFilamentEnabled, autoGenerateGradients, library, cancel, sourceFile, userFilaments, switchDefaults);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(ownedRoot)!);
        if (Directory.Exists(ownedRoot) || File.Exists(ownedRoot))
        {
            return ProjectLoadOutcome.Fail("InternalError", "Fresh owned project directory already exists");
        }

        Directory.CreateDirectory(ownedRoot);
        bool kept = false;
        try
        {
            string archive = Path.Combine(ownedRoot, OwnedArchiveName);
            File.Copy(path, archive);
            ProjectLoadOutcome outcome = Load(archive, Path.GetFullPath(path), name, ownedRoot, processFollowsNozzle, nozzleFilamentEnabled, autoGenerateGradients, library, cancel, sourceFile,
                userFilaments, switchDefaults);
            kept = outcome.Succeeded;
            return outcome;
        }
        finally
        {
            if (!kept)
            {
                DeleteOwned(ownedRoot);
            }
        }
    }

    /// <summary>从 <paramref name="path"/>（自有副本或源文件）载入；事实的 <see cref="ProjectFacts.SourcePath"/> 为 <paramref name="sourcePath"/>（原文件）。</summary>
    private static ProjectLoadOutcome Load(string path, string sourcePath, string displayName, string? ownedRoot, bool processFollowsNozzle,
        bool nozzleFilamentEnabled, bool autoGenerateGradients, PresetLibrary library, CancellationToken cancel, string? sourceFile = null, ProjectUserFilaments? userFilaments = null,
        IReadOnlyDictionary<string, string>? switchDefaults = null)
    {
        DocumentState empty = DocumentState.Empty(DocumentMode.Project);
        SessionOutcome imported = DocumentImport.Run(empty, new ImportRequest(path, -1) { ProjectAuthority = true, AutoGenerateGradients = autoGenerateGradients, SourceFile = sourceFile },
            cancel, out ImportSource? read);
        if (!imported.Succeeded || imported.State is not { } state || read is null)
        {
            return ProjectLoadOutcome.Fail(imported.ErrorCode, BudgetText(imported.Message ?? "Native full 3MF loader rejected project"));
        }

        cancel.ThrowIfCancellationRequested();
        Scene scene = read.Scene;

        // 盘成员：读入器已按 model_settings.config 的盘记录（plater_id、object_id、instance_id）恢复成员并拒收对不上的记录；没有盘记录时只一块盘，
        // 全部实例都在其上。盘按 plater_id 排序，序号即 fileIndex。
        var map = new Dictionary<(int, int), (ulong ObjectId, ulong InstanceId)>();
        var sourceIds = ImmutableDictionary.CreateBuilder<ulong, int>();
        var instanceKeys = new List<(ulong InstanceId, int Resource, int Index)>();
        for (int oi = 0, j = 0; oi < scene.Objects.Count; oi++)
        {
            if (scene.Objects[oi].Instances.Count == 0)
            {
                continue;
            }

            DocumentObject obj = state.Objects[j++];
            for (int k = 0; k < obj.Instances.Length; k++)
            {
                map[(oi, k)] = (obj.Id, obj.Instances[k].Id);
                sourceIds[obj.Instances[k].Id] = int.TryParse(scene.Objects[oi].Id, NumberStyles.Integer, CultureInfo.InvariantCulture, out int resource) ? resource : 0;
                instanceKeys.Add((obj.Instances[k].Id, sourceIds[obj.Instances[k].Id], k));
            }
        }

        int filePlates = DocumentImport.FilePlates(scene);
        var order = new List<int>(Math.Max(1, filePlates));
        for (int i = 0; i < filePlates; i++)
        {
            order.Add(i);
        }

        SlicerNet.Core.Collections.StableSort.Sort(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(order),
            Comparer<int>.Create((a, b) => scene.Plates[a].Number.CompareTo(scene.Plates[b].Number)));
        var plates = ImmutableArray.CreateBuilder<DocumentPlate>(Math.Max(1, filePlates));
        var artifacts = new List<(string Gcode, string Thumbnail)>();
        if (filePlates == 0)
        {
            var all = ImmutableArray.CreateBuilder<(ulong, ulong)>();
            foreach (DocumentObject o in state.Objects)
            {
                foreach (DocumentInstance inst in o.Instances)
                {
                    all.Add((o.Id, inst.Id));
                }
            }

            // 读入器把没有盘记录的文件的逐层自定义 G-code 归第 1 盘（原版第 0 盘），挂到这块唯一的盘上。
            plates.Add(new DocumentPlate(ProjectAuthorities.NextPlateEntity(), string.Empty, false, DocumentState.EmptySettings)
            {
                Members = all.ToImmutable(),
                CustomGcodes = scene.CustomGcodes.TryGetValue(1, out CustomGcodeInfo? custom) ? custom : null,
            });
            artifacts.Add((string.Empty, string.Empty));
        }
        else
        {
            foreach (int i in order)
            {
                Plate p = scene.Plates[i];
                var members = ImmutableArray.CreateBuilder<(ulong, ulong)>(p.Members.Count);
                foreach ((int o, int k) in p.Members)
                {
                    if (map.TryGetValue((o, k), out (ulong, ulong) m))
                    {
                        members.Add(m);
                    }
                }

                plates.Add(state.Plates[i] with { EntityId = ProjectAuthorities.NextPlateEntity(), Members = members.ToImmutable() });
                IReadOnlyList<KeyValuePair<string, string>> meta = scene.PlateSettings.TryGetValue(p.Number, out IReadOnlyList<KeyValuePair<string, string>>? m2) ? m2 : [];
                artifacts.Add((Meta(meta, "gcode_file"), Meta(meta, "thumbnail_file")));
            }
        }

        // 不在任何盘记录上的实例照原版记一条告警（对象、实例次序）；没有盘记录时全部实例都在唯一的盘上，不记。
        var importWarnings = ImmutableArray.CreateBuilder<string>();
        if (filePlates > 0)
        {
            var assigned = new HashSet<(ulong, ulong)>(plates.SelectMany(x => x.Members ?? []));
            foreach (DocumentObject o in state.Objects)
            {
                foreach (DocumentInstance inst in o.Instances)
                {
                    if (!assigned.Contains((o.Id, inst.Id)))
                    {
                        importWarnings.Add(string.Create(CultureInfo.InvariantCulture,
                            $"{{\"instanceId\":{inst.Id},\"kind\":\"unassignedInstance\",\"objectId\":{o.Id}}}"));
                    }
                }
            }
        }

        // 盘原点：缺省 + 文件工程配置的 printable_area；宽、深取包围盒尺寸的整数部分，列数 ceil(sqrt(盘数))，原点 ((i % 列) · 宽 · 1.2, −(i / 列) · 深 · 1.2, 0)。
        if (!state.Config.TryGetPoints("printable_area", out (double X, double Y)[] area) || area.Length < 3)
        {
            return ProjectLoadOutcome.Fail("InvalidArgument", "Project printer has no valid bed polygon");
        }

        double minX = double.PositiveInfinity, minY = double.PositiveInfinity, maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        foreach ((double x, double y) in area)
        {
            if (!double.IsFinite(x) || !double.IsFinite(y))
            {
                return ProjectLoadOutcome.Fail("InvalidArgument", "Nonfinite project printable area");
            }

            minX = Math.Min(minX, x);
            minY = Math.Min(minY, y);
            maxX = Math.Max(maxX, x);
            maxY = Math.Max(maxY, y);
        }

        int width = (int)(maxX - minX), depth = (int)(maxY - minY);
        if (width <= 0 || depth <= 0)
        {
            return ProjectLoadOutcome.Fail("InvalidArgument", "Invalid plate dimensions");
        }

        int cols = (int)Math.Ceiling(Math.Sqrt(plates.Count));

        // 文件的工程配置（摘要 globalConfig）：只含文件里有的键，值为规范写法；没有工程配置时为空。
        var fileKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> kv in read.ProjectSettings ?? [])
        {
            // load_from_json 之后配置里的键：元字段与 handle_legacy 丢掉的键不在其中（照 Lix Config.cpp）。
            if (!SessionConfig.JsonMetaKeys.Contains(kv.Key) && !Mdl.ThreeMf.Write.ProjectSettingsWriteback.LegacyDropped(kv.Key))
            {
                fileKeys.Add(kv.Key);
            }
        }

        var global = new List<KeyValuePair<string, string>>();
        foreach (KeyValuePair<string, string> kv in state.Config.Entries)
        {
            if (fileKeys.Contains(kv.Key))
            {
                global.Add(kv);
            }
        }

        bool hasSettings = fileKeys.Count > 0;

        // 预设重建：照原版先判槽结构（filament_colour 与 filament_settings_id / inherits_group 的项数），再组合；任一不成时打开照样成功，configurationSupported = false。
        bool supported = true;
        string error = string.Empty;
        DocumentState composedState = state;
        if (hasSettings && !SlotStructureConsistent(state.Config, fileKeys))
        {
            supported = false;
        }
        else if (hasSettings)
        {
            SessionOutcome composed = ProjectOpen.Compose(imported, path, processFollowsNozzle, nozzleFilamentEnabled, library, overlayPlate: false, displayName, userFilaments, switchDefaults);
            cancel.ThrowIfCancellationRequested();
            if (composed.Succeeded && composed.State is { } next)
            {
                composedState = next;
            }
            else
            {
                supported = false;
                error = composed.Message ?? string.Empty;
            }
        }

        // 各盘的组合（耗材映射取 缺省 + 工程 + 盘配置，再 full_config_for_print）：盘配置改了 filament_map / filament_volume_map 时按该盘的映射重新组合，否则与全局共用同一结果。
        var plans = ImmutableDictionary.CreateBuilder<ulong, ProjectPlatePlan>();
        for (int i = 0; i < plates.Count; i++)
        {
            DocumentPlate plate = plates[i];
            SessionConfig? composedConfig = supported ? composedState.Config : null;
            string? resolved = supported ? composedState.Presets?.ResolvedJson : null;
            string? plateError = null;
            if (supported && hasSettings && MapsDiffer(plate.Config, composedState.Config))
            {
                SessionOutcome own = ProjectOpen.Compose(imported with { State = state with { Config = state.Config.Overlay(plate.Config) } }, path,
                    processFollowsNozzle, nozzleFilamentEnabled, library, overlayPlate: false, displayName, userFilaments, switchDefaults);
                cancel.ThrowIfCancellationRequested();
                if (own.Succeeded && own.State is { } plateState)
                {
                    composedConfig = plateState.Config;
                    resolved = plateState.Presets?.ResolvedJson;
                }
                else
                {
                    composedConfig = null;
                    resolved = null;
                    plateError = own.Message ?? "Project plate configuration could not be composed";
                }
            }

            plans[plate.EntityId] = new ProjectPlatePlan(i, (i % cols) * width * 1.2, -(i / cols) * depth * 1.2, composedConfig, resolved, plateError,
                artifacts[i].Gcode, artifacts[i].Thumbnail);
        }

        ProjectArchiveFacts archive = ProjectArchiveFacts.Read(path);
        var loadedIds = ImmutableDictionary.CreateBuilder<ulong, ulong>();
        foreach ((ulong id, int resource, int index) in instanceKeys)
        {
            if (archive.IdentifyIds.TryGetValue((resource, index), out ulong identify))
            {
                loadedIds[id] = identify;
            }
        }

        DocumentState loaded = composedState with { Plates = plates.ToImmutable(), SyntheticPlateGcodes = null, PlateIndex = 0 };
        // 文件里没有的 U1-TCO 开关：带了本机默认时，组合用上的值写进文件配置（载入记录不含），下次保存照"载入后改过"写出，从此显式。
        var fileGlobal = new List<KeyValuePair<string, string>>(global);
        if (switchDefaults is not null && supported && hasSettings)
        {
            foreach (U1tcoSwitches.Switch sw in U1tcoSwitches.All)
            {
                if (!fileKeys.Contains(sw.Key) && composedState.Config.TryGet(sw.Key, out string value))
                {
                    global.Add(new(sw.Key, value));
                }
            }
        }

        var facts = new ProjectFacts(supported, error, MembershipVerified: true, hasSettings, DocumentState.Settings(global), sourcePath,
            state.Source?.Sha256Hex ?? string.Empty, ownedRoot is null ? Guid.NewGuid().ToString("D") : Path.GetFileName(ownedRoot), plans.ToImmutable())
        {
            OwnedRoot = ownedRoot,
            DisplayName = displayName,
            SourceObjectIds = sourceIds.ToImmutable(),
            LoadedGlobalConfig = DocumentState.Settings(fileGlobal),
            LoadedPlateIds = [.. plates.Select(x => x.EntityId)],
            ProcessFollowsNozzle = processFollowsNozzle,
            NozzleFilamentEnabled = nozzleFilamentEnabled,
            AutoGenerateGradients = autoGenerateGradients,
            Archive = archive,
            LoadedIds = loadedIds.ToImmutable(),
            ImportWarnings = importWarnings.ToImmutable(),
        };
        return new ProjectLoadOutcome(SessionOutcome.Success, null, loaded, facts);
    }

    /// <summary>盘实体 ID 对应的盘记录；没有为 null。</summary>
    public static DocumentPlate? FindPlate(DocumentState state, ulong plateEntityId)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (plateEntityId == 0)
        {
            return null;
        }

        foreach (DocumentPlate p in state.Plates)
        {
            if (p.EntityId == plateEntityId)
            {
                return p;
            }
        }

        return null;
    }

    /// <summary>
    /// 该盘的有效配置（<c>project-configuration</c>）：失败时 <paramref name="code"/> / <paramref name="message"/> 照原版（未知盘、预设不可重建）；
    /// 该盘按自己的映射组合失败时回 ConfigurationInvalid（原版异常码 InvalidConfiguration）。结果为 组合结果（不含盘层）+ 盘配置；标定键由 <see cref="SessionConfig.ToJson"/> 去掉。
    /// </summary>
    public static SessionConfig? PlateConfiguration(DocumentState state, ProjectFacts facts, ulong plateEntityId, out string code, out string? message)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(facts);
        if (FindPlate(state, plateEntityId) is not { } plate)
        {
            code = "InvalidArgument";
            message = "Unknown plate entity";
            return null;
        }

        if (!facts.ConfigurationSupported)
        {
            code = "Unsupported";
            message = facts.ConfigurationError.Length == 0 ? "Project preset reconstruction unsupported" : "Project preset reconstruction unsupported: " + facts.ConfigurationError;
            return null;
        }

        return Effective(state, facts, plate, out code, out message, planned: true);
    }

    /// <summary>实例所用的有效配置：所在盘的（<see cref="PlateConfiguration"/>）；<paramref name="plate"/> 为 null（不在任何盘上）时为全局的。</summary>
    internal static SessionConfig? InstanceConfiguration(DocumentState state, ProjectFacts facts, DocumentPlate? plate, out string code, out string? message) =>
        plate is not null ? PlateConfiguration(state, facts, plate.EntityId, out code, out message)
            : Effective(state, facts, OffPlate, out code, out message, planned: true);

    /// <summary>不在任何盘上的实例所用的盘记录：没有盘设置、没有载入计划，有效配置即全局的。实体 ID 0 不属于任何盘。</summary>
    private static readonly DocumentPlate OffPlate = new(0, string.Empty, false, DocumentState.EmptySettings);

    private static ImmutableArray<(ulong ObjectId, ulong InstanceId)> UnassignedMembers(DocumentState state)
    {
        var assigned = new HashSet<(ulong, ulong)>(state.Plates.SelectMany(p => p.Members ?? []));
        return [.. state.Objects.SelectMany(o => o.Instances.Select(i => (o.Id, i.Id))).Where(m => !assigned.Contains(m))];
    }

    /// <summary>按盘派生（project-scene / project-mesh / project-paint-export / project-scene-validation 与 open
    /// 的场景检查）：判定次序与文字照原版；成功时为只含该盘成员的状态（ID 与世界坐标不变，没有成员的对象去掉），配置为该盘的有效配置（塔位向量只留本盘那一项），盘记录为空，<c>plate_index</c> 为盘序号。<paramref name="plan"/>
    /// 为该盘的载入计划（场景检查用原点）。<paramref name="plateEntityId"/> 为 0 时派生不在任何盘上的实例（D-MPL-005），配置为全局的有效配置。</summary>
    public static DocumentState? Derive(DocumentState state, ProjectFacts facts, ulong plateEntityId, out string code, out string? message, out ProjectPlatePlan? plan)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(facts);
        plan = null;
        ProjectPlatePlan? p = null;
        if (plateEntityId == 0)
        {
            p = new ProjectPlatePlan(0, 0, 0, null, null, null, string.Empty, string.Empty);
        }

        DocumentPlate? plate = plateEntityId == 0 ? OffPlate with { Members = UnassignedMembers(state) } : FindPlate(state, plateEntityId);
        if (plate is null || (p is null && !facts.Plates.TryGetValue(plateEntityId, out p)))
        {
            code = "InvalidArgument";
            message = "Unknown plate entity";
            return null;
        }

        if (!facts.ConfigurationSupported)
        {
            code = "Unsupported";
            message = facts.ConfigurationError.Length == 0
                ? "Project embedded presets could not be reconstructed with original native parents"
                : "Project presets could not be reconstructed: " + facts.ConfigurationError;
            return null;
        }

        if (!facts.MembershipVerified)
        {
            code = "Unsupported";
            message = "Original source membership cannot be verified after native normalization";
            return null;
        }

        ImmutableArray<(ulong ObjectId, ulong InstanceId)> members = plate.Members ?? [];
        if (members.IsEmpty)
        {
            code = "ImportFailed";
            message = "Selected plate has no model instances";
            return null;
        }

        if (Effective(state, facts, plate, out code, out message) is not { } config)
        {
            return null;
        }

        // 宿主开关开时派生配置带上开关（切片、场景检查照原版 GUI 生成配对行）；关时带自动行照旧拒绝。
        config = WithAutoGenerate(config, facts);

        // 盘向量 wipe_tower_x / wipe_tower_y 只留本盘那一项（D-TWC-009）：派生状态只有这一块盘，暂存 3MF 写成第 1 盘（plater_id 1），引擎、场景检查都取第 0 项；
        // 不收窄时每块盘都用第 1 盘的塔位。原版按盘取 wipe_tower_x[plate_idx]〔官方 2.4.1 PartPlate.cpp / Print 按盘配置〕。
        config = config.Overlay(ProjectWorkflow.TowerAt(config, p.FileIndex));
        if (SceneValidation.HasAutoMixRecipe(config))
        {
            code = "Unsupported";
            message = AutoMixRefusal;
            return null;
        }

        var keep = new HashSet<(ulong, ulong)>(members);
        var objects = ImmutableArray.CreateBuilder<DocumentObject>();
        foreach (DocumentObject o in state.Objects)
        {
            var insts = ImmutableArray.CreateBuilder<DocumentInstance>();
            foreach (DocumentInstance inst in o.Instances)
            {
                if (keep.Contains((o.Id, inst.Id)))
                {
                    insts.Add(inst);
                }
            }

            if (insts.Count == o.Instances.Length)
            {
                objects.Add(o);
            }
            else if (insts.Count > 0)
            {
                objects.Add(o with { Instances = insts.ToImmutable() });
            }
        }

        plan = p;
        code = SessionOutcome.Success;
        message = null;
        return state with { Objects = objects.ToImmutable(), Plates = [], Config = config, PlateIndex = p.FileIndex, Origin = null };
    }

    /// <summary>带自动混色行而宿主开关关时的拒绝文字（应用据此提示开启偏好"自动生成混色渐变"）。</summary>
    public const string AutoMixRefusal = "Persisted automatic mixed recipes are unsupported by this engine slicing pipeline; original project retained";

    /// <summary>
    /// 工程按打开时的"自动生成混色渐变"取值固定：配置叠上 <c>u1tco_auto_generate_gradients</c> = 1 或 0，关时也明确写 0，不让工程配置或全局覆盖里的 1 漏进派生与混色编辑。
    /// </summary>
    internal static SessionConfig WithAutoGenerate(SessionConfig config, ProjectFacts facts) =>
        config.With(Mixed.MixedFilamentManager.AutoGenerateKey, facts.AutoGenerateGradients ? "1" : "0");

    /// <summary>
    /// 派生状态的场景检查视图：实例平移到第 0 块盘（减去盘原点的 x、y）。原版派生的 Context 带 <c>plate_origin</c>，出界检查按该盘的盒子判；
    /// 本库场景检查按原点为 0 的床判，平移后等价。
    /// </summary>
    public static DocumentState ValidationView(DocumentState derived, ProjectPlatePlan plan)
    {
        ArgumentNullException.ThrowIfNull(derived);
        ArgumentNullException.ThrowIfNull(plan);
        if (plan.OriginX == 0 && plan.OriginY == 0)
        {
            return derived;
        }

        var b = derived.Objects.ToBuilder();
        for (int i = 0; i < b.Count; i++)
        {
            var insts = b[i].Instances.ToBuilder();
            for (int k = 0; k < insts.Count; k++)
            {
                Affine34 t = insts[k].Transform;
                insts[k] = insts[k] with { Transform = t with { A03 = t.A03 - plan.OriginX, A13 = t.A13 - plan.OriginY } };
            }

            b[i] = b[i] with { Instances = insts.ToImmutable() };
        }

        return derived with { Objects = b.ToImmutable() };
    }

    /// <summary>
    /// 组合结果 + 全局编辑层 + 盘配置。<paramref name="layer"/> 为 null 时用 <paramref name="facts"/> 的编辑层；
    /// 编辑层叠不上（向量长度与列数不合等，原版 <c>apply_global_overrides</c> 抛异常）时回 ConfigurationInvalid 与其文字。
    /// </summary>
    internal static SessionConfig? Effective(DocumentState state, ProjectFacts facts, DocumentPlate plate, out string code, out string? message,
        ImmutableSortedDictionary<string, string>? layer = null, bool planned = false)
    {
        ProjectPlatePlan? plan = facts.Plates.GetValueOrDefault(plate.EntityId);
        if (plan?.ComposeError is { } failed)
        {
            code = "ConfigurationInvalid";
            message = failed;
            return null;
        }

        SessionConfig composed = plan?.Composed ?? state.Config;
        if (planned)
        {
            composed = Planned(facts, composed);
        }

        if (WithLayer(composed, layer ?? facts.GlobalOverrides, out string? problem) is not { } layered)
        {
            code = "ConfigurationInvalid";
            message = problem;
            return null;
        }

        code = SessionOutcome.Success;
        message = null;
        return plate.Config.Count == 0 ? layered : layered.Overlay(plate.Config);
    }

    /// <summary>
    /// 组合结果的按头层高规划（照原版 full_config_for_print → apply_extruder_layer_height_plan）：工程有文件配置时，有显式首选层高则置 <c>extruder_layer_height_planned</c> 并写回规划后的
    /// <c>layer_height</c> / <c>extruder_layer_height</c>；编辑层与盘配置在其后叠上。只用于读回；切片仍在 M4Inputs 入口规划（幂等）。输入读不出时原样返回。
    /// </summary>
    internal static SessionConfig Planned(ProjectFacts facts, SessionConfig composed)
    {
        if (facts.GlobalConfig.Count == 0 || Floats(composed, "extruder_layer_height") is not { } stored || Floats(composed, "nozzle_diameter") is not { } nozzles
            || Floats(composed, "min_layer_height") is not { } mins)
        {
            return composed;
        }

        double? baseHeight = null;
        if (composed.TryGetExact("layer_height", out string lh))
        {
            if (!ConfigNumber.TryParseDouble(lh.Trim(), out double b))
            {
                return composed;
            }

            baseHeight = b;
        }

        bool exact = composed.TryGet("extruder_layer_height_exact", out string ex) && ex.Trim() is "1" or "true";
        if (Slicing.MultiHead.ExtruderLayerHeightPlanning.Apply(stored, nozzles, baseHeight, exact, mins) is not { } applied)
        {
            return composed;
        }

        SessionConfig r = composed.With(Slicing.MultiHead.ExtruderLayerHeightPlanning.PlannedKey, "1");
        if (applied.LayerHeight is double grid)
        {
            r = r.With("layer_height", ConfigNumber.FormatGeneratedFloat(grid));
        }

        if (applied.Heights is { } heights)
        {
            r = r.With("extruder_layer_height", string.Join(',', heights.Select(ConfigNumber.FormatGeneratedFloat)));
        }

        return r;

        // 原版 floats_of：键缺失为空表；有元素读不出时为 null。读原文（规范写法只留 6 位有效数字）。
        static List<double>? Floats(SessionConfig c, string key)
        {
            var list = new List<double>();
            if (!c.TryGetExact(key, out string text) || text.Length == 0)
            {
                return list;
            }

            foreach (string part in text.Split(','))
            {
                if (!ConfigNumber.TryParseDouble(part.Trim(), out double v))
                {
                    return null;
                }

                list.Add(v);
            }

            return list;
        }
    }

    /// <summary><paramref name="composed"/> 叠上编辑层（<see cref="SessionConfig.ApplyLayer"/>：同 configure 的规范化与单值展开）；空层原样返回。叠不上时返回
    /// null，<paramref name="problem"/> 为原因。</summary>
    internal static SessionConfig? WithLayer(SessionConfig composed, ImmutableSortedDictionary<string, string> layer, out string? problem)
    {
        problem = null;
        if (layer.Count == 0)
        {
            return composed;
        }

        using JsonDocument doc = JsonDocument.Parse(LayerJson(layer));
        ConfigPatchResult r = SessionConfig.ApplyLayer(composed, doc.RootElement);
        problem = r.Message;
        return r.Config;
    }

    /// <summary>键 → 文本的 JSON 对象（UTF-8）。</summary>
    internal static byte[] LayerJson(IEnumerable<KeyValuePair<string, string>> layer)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            foreach (KeyValuePair<string, string> kv in layer)
            {
                w.WriteString(kv.Key, kv.Value);
            }

            w.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>原版的槽结构检查：filament_colour 为空，或 filament_settings_id 非空而项数不同，或 inherits_group 非空而项数不是耗材数 + 2 时，预设不可重建。只看文件里有的键。</summary>
    private static bool SlotStructureConsistent(SessionConfig config, HashSet<string> fileKeys)
    {
        int colours = Count(config, "filament_colour", fileKeys);
        if (colours <= 0)
        {
            return false;
        }

        int ids = Count(config, "filament_settings_id", fileKeys);
        int parents = Count(config, "inherits_group", fileKeys);
        return !(ids > 0 && ids != colours) && !(parents > 0 && parents != colours + 2);
    }

    /// <summary>文件里该键的项数；文件没有该键为 −1（filament_colour 没有时视为空）。</summary>
    private static int Count(SessionConfig config, string key, HashSet<string> fileKeys)
    {
        if (!fileKeys.Contains(key) || !config.TryGet(key, out string text))
        {
            return key == "filament_colour" ? 0 : -1;
        }

        return text.Length == 0 ? 0 : NativeOptionCodec.TryGetItems(key, text, out string[] items) ? items.Length : 0;
    }

    /// <summary>盘配置里的耗材映射是否与全局组合结果不同。</summary>
    internal static bool MapsDiffer(ImmutableSortedDictionary<string, string> plate, SessionConfig composed)
    {
        foreach (string key in (ReadOnlySpan<string>)[FilamentMapKey, FilamentVolumeMapKey])
        {
            if (plate.TryGetValue(key, out string? v) && (!composed.TryGet(key, out string g) || !string.Equals(v, g, StringComparison.Ordinal)))
            {
                return true;
            }
        }

        return false;
    }

    private static string Meta(IReadOnlyList<KeyValuePair<string, string>> meta, string key)
    {
        foreach (KeyValuePair<string, string> kv in meta)
        {
            if (kv.Key == key)
            {
                return kv.Value;
            }
        }

        return string.Empty;
    }

    /// <summary>读入预算的字段名照原版 <c>orca_import_budget_violation</c>。</summary>
    private static string BudgetText(string message)
    {
        const string Head = "Import budget exceeded: ";
        if (!message.StartsWith(Head, StringComparison.Ordinal))
        {
            return message;
        }

        string rest = message[Head.Length..];
        if (rest.StartsWith("objects ", StringComparison.Ordinal))
        {
            return Head + "objectCount " + rest["objects ".Length..];
        }

        return rest.StartsWith("triangles ", StringComparison.Ordinal) ? Head + "triangleCount " + rest["triangles ".Length..] : message;
    }
}
