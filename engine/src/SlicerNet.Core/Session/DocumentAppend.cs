using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using SlicerNet.Core.Mdl;
using SlicerNet.Core.Mdl.ThreeMf;
using SlicerNet.Core.Mdl.ThreeMf.Write;
using SlicerNet.Core.Mdl.Zip;

namespace SlicerNet.Core.Session;

/// <summary>append-model 的请求：模型文件、目标盘、粘贴时要保留的实例（文件中的对象下标与实例在对象中的位置；null 为非粘贴）。</summary>
public sealed record AppendRequest(string Path, int Plate, IReadOnlyList<(int ObjectIndex, int InstanceIndex)>? Members)
{
    /// <summary>用户文件的真实路径，同 <see cref="ImportRequest.SourceFile"/>；null 时不补来源。</summary>
    public string? SourceFile { get; init; }

    /// <summary>源 → 目标耗材映射：第 i 项（0 基）是源号 i+1 的目标号（1 基）；1～64 项，每项在 1..目标物理耗材数之内（读文件前校验）。null 时照现行越界复位；映射之外的号按越界处理。</summary>
    public IReadOnlyList<int>? FilamentMap { get; init; }

    /// <summary>成员表里重复的项每份都按粘贴摆进空位（克隆一次粘贴多份，同逐份粘贴）；false 时只摆第一份、其余同位置（铺满打印板随后自己摆）。</summary>
    public bool PlaceCopies { get; init; }

    /// <summary>克隆不勾排列（D-PERF-010 第 6 期 I2b）：粘贴的每份照原版放到离源最近的空格（<see cref="NearestCellPlacement"/>），成员表里重复的项按逐份粘贴的次序摆。只用于模型模式的粘贴，优先于 <see cref="PlaceCopies"/>。</summary>
    public bool NearestCell { get; init; }

    /// <summary>
    /// 粘贴时 <see cref="Path"/> 这份文件是本会话复制时写出的剪贴板快照：写出它时的会话状态（调用方按文件内容的 SHA-256 认出）。非 null 且可用时不解析文件，
    /// 直接取状态里的对象（网格、涂色对象共用），见 <see cref="DocumentAppend"/>（D-PERF-010 4.4）。
    /// </summary>
    public DocumentState? Clipboard { get; init; }
}

/// <summary>追加对象用到的一个耗材号：模型零件数与面数（未涂的面计入零件的号，涂了的面按其出现的每个状态计一次）。</summary>
public readonly record struct AppendFilamentUse(int Id, int Parts, long Faces);

/// <summary>源文件的一个物理耗材：颜色、类型、预设（缺项为空）。</summary>
public readonly record struct AppendSourceFilament(string Colour, string Type, string Preset);

/// <summary><c>append-filament-usage</c> 的结果：源物理耗材数与耗材表（没有工程配置时 0 与空表），追加对象用到的号（升序）。</summary>
public sealed record AppendFilamentUsage(int Physical, IReadOnlyList<AppendSourceFilament> Sources, IReadOnlyList<AppendFilamentUse> Filaments);

/// <summary>
/// append-model（S-WRK-001）：把文件中的对象追加到当前场景末尾，只建候选，不发布；由调用方 CAS 换入。行为照原版〔RC2 model_append.inc〕：
/// 不粘贴时读全部对象（不分盘）并清空对象与部件自带参数、只留 <c>extruder</c>；粘贴时只留列出的实例并保留参数。文件自身配置不进会话（每个键记 <c>Discarded</c>，标定键四层剥离）。
/// 越界耗材号复位并各记一条 <c>Replaced</c>（排在 Discarded 之前），带 <see cref="AppendRequest.FilamentMap"/> 时先按映射改号；不给目标补耗材。预算按追加后的整个场景检查。
/// 现有对象、盘记录、配置、预设选择不变；新对象 ID 从会话计数续分，<see cref="DocumentObject.SourceObject"/> 为 0。
/// </summary>
public static class DocumentAppend
{
    public static SessionOutcome Run(DocumentState current, AppendRequest request, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(request);

        // 目标盘：盘数照场景摘要的盘布局（无床形时只有第 0 块）；盘记录标了锁定的盘不收〔RC2 model_append.inc〕。
        PlateLayout? layout = PlateLayout.TryCreate(current.Config, current.Plates.Length);
        int plateCount = layout?.PlateCount ?? 1;
        if (request.Plate < 0 || request.Plate >= plateCount)
        {
            return SessionOutcome.Fail("InvalidArgument", "Unknown target plate");
        }

        if (request.Plate < current.Plates.Length && current.Plates[request.Plate].Locked)
        {
            return SessionOutcome.Fail("InvalidArgument", "Target plate is locked");
        }

        (double ox, double oy, _) = layout?.Origin(request.Plate) ?? (0, 0, 0);
        var fixedItems = new List<(DocumentObject, DocumentInstance)>();
        if (layout is not null)
        {
            foreach (DocumentObject o in current.Objects)
            {
                foreach (DocumentInstance i in o.Instances)
                {
                    if (layout.PlateOf(o, i) == request.Plate)
                    {
                        fixedItems.Add((o, i));
                    }
                }
            }
        }

        var plan = new AppendPlan(current.Config, layout, fixedItems, ox, oy, plateCount > 1 || request.Members is not null, request.Plate, Project: false);
        SessionOutcome built = Build(current, request, plan, null, cancel, out ImmutableArray<DocumentObject> placed, out string? report);
        if (!built.Succeeded)
        {
            return built;
        }

        DocumentState next = current with
        {
            Objects = current.Objects.AddRange(placed),
            ImportReportJson = report,
            NextId = built.State!.NextId,
            DetachedDecalEntries = built.State.DetachedDecalEntries,
        };
        return SessionOutcome.Ok(next);
    }

    /// <summary>追加的摆放计划：配置、盘布局、目标盘上已有的实例（障碍）、目标盘原点、目标盘空时是否居中、塔所在的盘号；<see cref="Project"/> 为工程模式（原版另核对 <c>workflow_materials</c>，本库不核对、
    /// 越界号同模型模式复位）。</summary>
    internal sealed record AppendPlan(SessionConfig Config, PlateLayout? Layout, IReadOnlyList<(DocumentObject Object, DocumentInstance Instance)> FixedItems,
        double OriginX, double OriginY, bool Centre, int TowerPlate, bool Project);

    /// <summary>读文件、读工程配置、定要追加的实例（模型模式、工程模式与用量分析共用）。</summary>
    private static SessionOutcome? Gather(AppendRequest request, Action<int>? progress, CancellationToken cancel, out DocumentImport.LoadedModel? loaded,
        out List<KeyValuePair<string, string>>? projectConfig, out Func<int, Instance, int, bool>? keep)
    {
        projectConfig = null;
        keep = null;
        if (DocumentImport.TryLoad(request.Path, cancel, out loaded) is { } loadFailed)
        {
            return loadFailed;
        }

        progress?.Invoke(25);

        Scene scene = loaded!.Scene;
        cancel.ThrowIfCancellationRequested();
        if (!scene.Features.MeshFileInput && !DocumentImport.TryReadProjectSettings(loaded.Source, out projectConfig))
        {
            return SessionOutcome.Fail("ImportFailed", "Project settings could not be read");
        }

        // 要追加的实例。
        if (request.Members is not null)
        {
            if (request.Members.Count == 0)
            {
                return SessionOutcome.Fail("InvalidArgument", "No clipboard instances");
            }

            var selected = new HashSet<(int, int)>();
            foreach ((int o, int i) in request.Members)
            {
                if (o < 0 || o >= scene.Objects.Count || i < 0 || i >= scene.Objects[o].Instances.Count)
                {
                    return SessionOutcome.Fail("InvalidArgument", "Invalid clipboard instance");
                }

                selected.Add((o, i));
            }

            keep = (o, _, k) => selected.Contains((o, k));
        }

        // 不粘贴：取文件的全部对象，不按盘取（盘记录不进当前工程），摆放照追加规则排到目标盘。
        return null;
    }

    /// <summary>重复的粘贴项不能带贴花。</summary>
    public const string RepeatedDecalMessage = "Repeated clipboard instances cannot carry decals";

    /// <summary>成员表里出现多于一次的项：源对象号 → 它的各项出现次数的最大值；没有重复时为 null。</summary>
    /// <summary>两次摆放的结果取更差的一个（同一次摆放内的次序：oversize、row、free-space、arranged、kept）。</summary>
    private static string Worse(string a, string b)
    {
        static int Rank(string p) => p switch
        {
            AppendPlacement.Oversize => 4,
            AppendPlacement.Row => 3,
            AppendPlacement.FreeSpace => 2,
            AppendPlacement.Arranged => 1,
            _ => 0,
        };

        return Rank(b) > Rank(a) ? b : a;
    }

    /// <summary>每个对象按 <paramref name="copiesOf"/> 的份数连排（同一对象记录，编号随后重分配）。</summary>
    private static ImmutableArray<DocumentObject>.Builder Expand(ImmutableArray<DocumentObject>.Builder appended, int[] copiesOf)
    {
        var expanded = ImmutableArray.CreateBuilder<DocumentObject>(copiesOf.Sum());
        for (int o = 0; o < appended.Count; o++)
        {
            for (int k = 0; k < copiesOf[o]; k++)
            {
                expanded.Add(appended[o]);
            }
        }

        return expanded;
    }

    private static Dictionary<int, int>? RepeatedMembers(IReadOnlyList<(int ObjectIndex, int InstanceIndex)> members)
    {
        var counts = new Dictionary<(int, int), int>();
        foreach ((int, int) m in members)
        {
            counts[m] = counts.GetValueOrDefault(m) + 1;
        }

        Dictionary<int, int>? result = null;
        foreach (KeyValuePair<(int ObjectIndex, int InstanceIndex), int> kv in counts)
        {
            if (kv.Value > 1)
            {
                result ??= [];
                result[kv.Key.ObjectIndex] = Math.Max(result.GetValueOrDefault(kv.Key.ObjectIndex, 1), kv.Value);
            }
        }

        return result;
    }

    /// <summary>映射的校验：1～64 项，每项在 1..目标物理耗材数（<see cref="SessionConfig.FilamentCount"/>）之内。</summary>
    private static SessionOutcome? CheckFilamentMap(IReadOnlyList<int>? map, SessionConfig target)
    {
        if (map is null)
        {
            return null;
        }

        if (map.Count is 0 or > SlicerNet.Core.Model.FilamentId.MaxCount)
        {
            return SessionOutcome.Fail("InvalidArgument", "Filament map must have 1.." + SlicerNet.Core.Model.FilamentId.MaxCount.ToString(CultureInfo.InvariantCulture) + " entries");
        }

        int count = target.FilamentCount;
        for (int i = 0; i < map.Count; i++)
        {
            if (map[i] < 1 || map[i] > count)
            {
                return SessionOutcome.Fail("InvalidArgument", "Filament map target " + map[i].ToString(CultureInfo.InvariantCulture) + " of filament "
                    + (i + 1).ToString(CultureInfo.InvariantCulture) + " is outside 1.." + count.ToString(CultureInfo.InvariantCulture));
            }
        }

        return null;
    }

    /// <summary><c>append-filament-usage</c>：按追加同一读法读文件，数追加对象用到的耗材号；只读，不碰会话。读出的对象为空时回空表。成功时 <see cref="SessionOutcome.State"/> 无意义。
    /// </summary>
    public static SessionOutcome Usage(AppendRequest request, CancellationToken cancel, out AppendFilamentUsage? usage)
    {
        ArgumentNullException.ThrowIfNull(request);
        usage = null;
        if (Gather(request, null, cancel, out DocumentImport.LoadedModel? loaded, out List<KeyValuePair<string, string>>? projectConfig, out Func<int, Instance, int, bool>? keep)
            is { } failed)
        {
            return failed;
        }

        Scene scene = loaded!.Scene;
        bool calibrationStripped = false;
        var ordinals = new List<int>();
        ImmutableArray<DocumentObject>.Builder objects = DocumentImport.CollectObjects(scene, keep, sourceIndex: false, ref calibrationStripped, cancel, projectConfig,
            ordinals: ordinals);
        if (DocumentImport.AttachDecals(scene, loaded.Source, objects, ordinals, out _, out _) is { } decalFailed)
        {
            return decalFailed;
        }

        cancel.ThrowIfCancellationRequested();
        var sources = new List<AppendSourceFilament>();
        int physical = 0;
        if (projectConfig is not null)
        {
            physical = DocumentImport.PhysicalFilaments(projectConfig, out string[] colours);
            string[] types = DocumentImport.ConfigItems(projectConfig, "filament_type");
            string[] presets = DocumentImport.ConfigItems(projectConfig, "filament_settings_id");
            for (int i = 0; i < physical; i++)
            {
                sources.Add(new AppendSourceFilament(i < colours.Length ? colours[i] : string.Empty, i < types.Length ? types[i] : string.Empty,
                    i < presets.Length ? presets[i] : string.Empty));
            }
        }

        var uses = new SortedDictionary<int, (int Parts, long Faces)>();
        foreach (DocumentObject o in objects)
        {
            CountUses(o, uses, cancel);
        }

        usage = new AppendFilamentUsage(physical, sources, [.. uses.Select(kv => new AppendFilamentUse(kv.Key, kv.Value.Parts, kv.Value.Faces))]);
        return SessionOutcome.Ok(DocumentState.Empty(DocumentMode.Model));
    }

    private static void CountUses(DocumentObject o, SortedDictionary<int, (int Parts, long Faces)> uses, CancellationToken cancel)
    {
        void Use(int id, int parts = 0, long faces = 0)
        {
            if (id < 1)
            {
                return;
            }

            uses.TryGetValue(id, out (int Parts, long Faces) c);
            uses[id] = (c.Parts + parts, c.Faces + faces);
        }

        void Features(ImmutableSortedDictionary<string, string> config)
        {
            foreach (string key in FeatureFilamentKeys)
            {
                Use(SessionLookup.OwnInt(config, key));
            }
        }

        const string Key = "extruder";
        int own = SessionLookup.OwnInt(o.Config, Key);
        int objectFilament = own >= 1 ? own : 1;
        Use(objectFilament);
        Features(o.Config);
        var states = new SortedSet<int>();
        foreach (DocumentVolume v in o.Volumes)
        {
            cancel.ThrowIfCancellationRequested();
            int part = SessionLookup.OwnInt(v.Config, Key);
            Use(part);
            Features(v.Config);
            int effective = part >= 1 ? part : objectFilament;
            bool model = v.Type == DocumentVolumeType.ModelPart;
            if (model)
            {
                Use(effective, parts: 1);
            }

            int triangles = v.Mesh.TriangleCount;
            for (int t = 0; t < triangles; t++)
            {
                string? text = !v.PaintColor.IsDefaultOrEmpty && t < v.PaintColor.Length ? v.PaintColor[t] : null;
                if (text is not { Length: > 0 })
                {
                    if (model)
                    {
                        Use(effective, faces: 1);
                    }

                    continue;
                }

                states.Clear();
                PaintStates.Collect(text, states);
                foreach (int st in states)
                {
                    Use(st == 0 ? (model ? effective : 0) : st, faces: model ? 1 : 0);
                }
            }

            foreach (string? text in v.BasePaintColor.IsDefault ? [] : v.BasePaintColor)
            {
                if (text is { Length: > 0 })
                {
                    states.Clear();
                    PaintStates.Collect(text, states);
                    foreach (int st in states)
                    {
                        Use(st);
                    }
                }
            }
        }

        foreach (DocumentLayerRange r in o.LayerRanges ?? [])
        {
            Use(SessionLookup.OwnInt(r.Config, Key));
            Features(r.Config);
        }

        foreach (DocumentDecal d in o.Decals.IsDefault ? [] : o.Decals)
        {
            foreach (DecalGroup g in d.Groups.IsDefault ? [] : d.Groups)
            {
                Use(g.Filament);
            }
        }
    }

    /// <summary>
    /// 粘贴本会话的剪贴板快照（<see cref="AppendRequest.Clipboard"/>）：取快照状态里的对象，不解析文件。原版复制、粘贴都在内存里拷 ModelObject，部件网格是共享指针
    /// 〔Snapmaker Orca 2.4.1 Selection.cpp 2038–2085、3130–3159，Model.hpp 1119–1125〕，于是克隆出的物体与原物体共用网格，owned 包按共用网格只写一份（D-PERF-010 4.4）。
    /// 文件只读工程配置一项（照文件路径记 Discarded）。对象带贴花、浮雕或成员不合规时返回 false，调用方照常读文件。
    /// </summary>
    private static bool TryClipboardObjects(AppendRequest request, AppendPlan plan, CancellationToken cancel, out ImmutableArray<DocumentObject>.Builder appended,
        out List<int> ordinals, out List<KeyValuePair<string, string>>? projectConfig, out long fileBytes)
    {
        appended = ImmutableArray.CreateBuilder<DocumentObject>();
        ordinals = [];
        projectConfig = null;
        fileBytes = 0;
        if (request.Clipboard is not { } clip || request.Members is not { Count: > 0 } members || plan.Project)
        {
            return false;
        }

        try
        {
            using var source = new FileSource(request.Path);
            fileBytes = source.Length;
            if (!DocumentImport.TryReadProjectSettings(source, out projectConfig))
            {
                return false;
            }
        }
        catch (ImportException)
        {
            return false;
        }

        int maxFilament = DocumentImport.MaxFilamentId(projectConfig);
        if (!clip.DetachedDecalEntries.IsDefaultOrEmpty || clip.Objects.Any(o => !o.Decals.IsDefaultOrEmpty))
        {
            return false; // 贴花条目（含脱钩的）随文件整包读入：照常读文件
        }

        var selected = new HashSet<(int, int)>();
        foreach ((int o, int i) in members)
        {
            if (o < 0 || o >= clip.Objects.Length || i < 0 || i >= clip.Objects[o].Instances.Length)
            {
                return false; // 照文件路径报错
            }

            selected.Add((o, i));
        }

        for (int oi = 0; oi < clip.Objects.Length; oi++)
        {
            DocumentObject o = clip.Objects[oi];
            var instances = ImmutableArray.CreateBuilder<DocumentInstance>();
            for (int k = 0; k < o.Instances.Length; k++)
            {
                if (!selected.Contains((oi, k)))
                {
                    continue;
                }

                // 读回的实例只带写出的东西：变换、可打印、自动落床，已记录的装配位置与偏移（ModelSettingsParts.WriteAssemble）。
                DocumentInstance inst = o.Instances[k];
                instances.Add(new DocumentInstance(0, inst.Transform, inst.Printable, inst.AutoDrop)
                {
                    Assemble = inst.AssembleInitialized ? AssemblePose.Instance(inst) : null,
                    AssembleInitialized = inst.AssembleInitialized,
                    OffsetToAssembly = inst.AssembleInitialized ? inst.OffsetToAssembly : default,
                });
            }

            if (instances.Count == 0)
            {
                continue;
            }

            if (o.Manifest is not null || o.Volumes.Any(v => v.Emboss is not null))
            {
                return false; // 浮雕条目、装配清单随文件读入：照常读文件
            }

            appended.Add(AsReadBack(o with { Instances = instances.ToImmutable(), SourceObject = 0 }, request.SourceFile, oi, maxFilament));
            ordinals.Add(oi);
            cancel.ThrowIfCancellationRequested();
        }

        return true;
    }

    /// <summary>
    /// 快照里的对象按"写出再读回"整理，使内存粘贴与读文件结果相同：写出不带的 <c>Exact</c> 去掉；来源照 <c>ModelSettingsParts.WriteSource</c> 写出、读回的样子（清空的来源读回为
    /// 未记录）；再照读文件补 <paramref name="sourceFile"/>（<see cref="DocumentImport.FillSource"/>）、规整耗材号（<see cref="DocumentImport.NormalizeExtruders"/>）。
    /// </summary>
    private static DocumentObject AsReadBack(DocumentObject o, string? sourceFile, int objectIndex, int maxFilament)
    {
        var vols = o.Volumes.ToBuilder();
        for (int v = 0; v < vols.Count; v++)
        {
            DocumentVolume vol = vols[v];
            bool hasFile = !vol.SourceCleared && !string.IsNullOrEmpty(vol.SourceFile);
            vols[v] = vol with
            {
                Exact = vol.Exact.Clear(),
                SourceCleared = false,
                SourceFile = hasFile ? vol.SourceFile : null,
                SourceObjectIndex = hasFile ? vol.SourceObjectIndex : -1,
                SourceVolumeIndex = hasFile ? vol.SourceVolumeIndex : -1,
                SourceOffset = vol.SourceCleared ? null : hasFile ? vol.SourceOffset ?? default(MeshOffset) : vol.SourceOffset,
            };
        }

        DocumentObject plain = o with { Exact = o.Exact.Clear(), Volumes = vols.ToImmutable() };
        return DocumentImport.NormalizeExtruders(DocumentImport.FillSource(plain, SourceFormat.ThreeMf, sourceFile, objectIndex), maxFilament);
    }

    /// <summary>读文件、收对象、核对与摆放（模型模式与工程模式共用）：成功时 <paramref name="placed"/> 为摆好并已分配 ID 的新对象（世界坐标），<paramref name="report"/> 为导入报告。
    /// <paramref name="progress"/> 收原版工程追加的进度点（5、25、85），模型模式为 null。</summary>
    internal static SessionOutcome Build(DocumentState current, AppendRequest request, AppendPlan plan, Action<int>? progress, CancellationToken cancel,
        out ImmutableArray<DocumentObject> placed, out string? report)
    {
        placed = [];
        report = null;
        if (CheckFilamentMap(request.FilamentMap, plan.Config) is { } badMap)
        {
            return badMap;
        }

        progress?.Invoke(5);
        bool fromClipboard = TryClipboardObjects(request, plan, cancel, out ImmutableArray<DocumentObject>.Builder appended, out List<int> ordinals,
            out List<KeyValuePair<string, string>>? projectConfig, out long fileBytes);
        Scene? scene = null;
        IPackageSource? source = null;
        Func<int, Instance, int, bool>? keep = null;
        if (!fromClipboard)
        {
            if (Gather(request, progress, cancel, out DocumentImport.LoadedModel? loaded, out projectConfig, out keep) is { } gatherFailed)
            {
                return gatherFailed;
            }

            scene = loaded!.Scene;
            source = loaded.Source;
            fileBytes = loaded.Bytes.LongLength;
        }

        // 标定键：工程与盘层在这里判断，对象与部件层在建对象时剥离（G5）。
        bool calibrationStripped = false;
        var discarded = new SortedSet<string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> kv in projectConfig ?? [])
        {
            if (kv.Key == DocumentImport.CalibrationKey)
            {
                calibrationStripped = true;
            }
            else if (!SessionConfig.JsonMetaKeys.Contains(kv.Key))
            {
                // 原版报的是 load_from_json 之后配置里的键与未认的键：JSON 元字段（from、name、version 等）不在其中。
                discarded.Add(kv.Key);
            }
        }

        foreach (KeyValuePair<int, IReadOnlyList<KeyValuePair<string, string>>> plate in scene?.PlateSettings ?? new Dictionary<int, IReadOnlyList<KeyValuePair<string, string>>>())
        {
            foreach (KeyValuePair<string, string> kv in plate.Value)
            {
                calibrationStripped |= kv.Key == DocumentImport.CalibrationKey;
            }
        }

        if (scene is not null)
        {
            appended = DocumentImport.CollectObjects(scene, keep, sourceIndex: false, ref calibrationStripped, cancel, projectConfig,
                ordinals: ordinals, sourceFile: request.SourceFile, initializeAssemble: false);

            // 加入的 STL / OBJ / AMF 等部件网格同导入一样居中：否则模型模式切片换入重读 3MF 时网格被居中，应用按旧的部件局部坐标涂色落空。
            DocumentImport.CentreVolumeMeshes(scene.SourceFormat, appended);
        }

        // 加模型文件（不是粘贴）只带几何：对象与部件自带的参数清空、只留 extruder（照 Bambu Plater.cpp）；粘贴照原样。
        if (request.Members is null)
        {
            for (int o = 0; o < appended.Count; o++)
            {
                appended[o] = KeepOnlyExtruder(appended[o]);
            }
        }
        else
        {
            // 粘贴：原版复制对象时实例的装配矩阵照抄、"已记录"清掉，随后 set_assembly_pos 摆到装配场景右侧；零件的装配矩阵照抄。提交时由 AssemblePose.Heal 摆放。
            for (int o = 0; o < appended.Count; o++)
            {
                appended[o] = appended[o] with
                {
                    Instances = [.. appended[o].Instances.Select(i => i with { AssembleInitialized = false })],
                    Volumes = [.. appended[o].Volumes.Select(v => v with { PartGuid = null })],
                };
            }
        }

        // 贴花条目挂到追加的对象上（Key 原样保留、ID 随后重分配）；脱钩条目加进会话列表。
        ImmutableArray<DetachedDecalEntry> detached = [];
        ImmutableArray<string> decalNotices = [];
        if (scene is not null && DocumentImport.AttachDecals(scene, source!, appended, ordinals, out detached, out decalNotices) is { } decalFailed)
        {
            return decalFailed;
        }

        // 粘贴成员表里重复的项（铺满打印板、克隆：一次粘贴 n 份）：对象追加 n 份，n 为各项在成员表里出现次数的最大值；带贴花的对象不重复。PlaceCopies 时每份都摆放（先展开再摆），
        // 否则只摆放第一份，其余同位置（调用方随后移走）。
        var copiesOf = new int[appended.Count];
        long extraObjects = 0, extraTriangles = 0;
        Dictionary<int, int>? repeats = request.Members is null ? null : RepeatedMembers(request.Members);
        for (int o = 0; o < appended.Count; o++)
        {
            copiesOf[o] = repeats?.GetValueOrDefault(ordinals[o], 1) ?? 1;
            if (copiesOf[o] > 1 && !appended[o].Decals.IsDefaultOrEmpty)
            {
                return SessionOutcome.Fail("InvalidArgument", RepeatedDecalMessage);
            }

            extraObjects += copiesOf[o] - 1;
            extraTriangles += (copiesOf[o] - 1) * Triangles([appended[o]]);
        }

        if (appended.Count == 0)
        {
            return plan.Project ? SessionOutcome.Fail("InvalidArgument", "Input has no objects") : SessionOutcome.Fail("ImportFailed", "Model file has no objects");
        }

        // 浮雕 SVG 条目：与现有状态占用的同名条目字节不同者改名，读入提示一并报出。
        var embossNotices = new List<string>(scene?.EmbossNotices ?? []);
        ResolveEmbossFiles(current, appended, embossNotices);
        decalNotices = (decalNotices.IsDefault ? [] : decalNotices).AddRange(embossNotices);

        // 预算按追加后的整个场景（G6）。
        long appendedTriangles = Triangles(appended) + extraTriangles;
        long sceneTriangles = Triangles(current.Objects) + appendedTriangles;
        long sceneObjects = current.Objects.Length + appended.Count + extraObjects;
        if (sceneObjects > DocumentImport.MaxObjects)
        {
            return DocumentImport.Budget("objects", sceneObjects, DocumentImport.MaxObjects);
        }

        if (sceneTriangles > DocumentImport.MaxTriangles)
        {
            return DocumentImport.Budget("triangles", sceneTriangles, DocumentImport.MaxTriangles);
        }

        // 越界耗材复位（先于 Discarded 报出）：会话耗材槽数之外或为负的，对象复位为 1，部件删除该键。
        var changes = new List<CompatibilityChange>();
        int filaments = MixedFilamentEdit.FilamentIdLimit(plan.Config); // bridge_material_count：混色虚拟号不算越界
        // 带映射时按映射改号，映射之外的号按越界复位；映射在读文件前已校验。
        var rule = new FilamentRule(filaments, request.FilamentMap);
        // 工程模式（加模型文件与粘贴）照上游不核对源文件的耗材颜色 / 混色配方，越界号同模型模式复位。
        for (int o = 0; o < appended.Count; o++)
        {
            appended[o] = ResetExtruders(appended[o], rule, changes);
        }

        foreach (string key in discarded)
        {
            changes.Add(new CompatibilityChange(key, null, null, "Discarded"));
        }

        if (!DocumentImport.AllTransformsFinite(appended.ToImmutable()))
        {
            return SessionOutcome.Fail("ImportFailed", "Model contains a non-finite transform");
        }

        var obstacles = new List<ArrangeObstacle>();
        double ox = plan.OriginX, oy = plan.OriginY;
        // 装配位置：加模型时文件里没有的取自动摆放之前的位置（原版先记、随后才排布），换到世界坐标；粘贴的实例留给提交时补位。
        if (request.Members is null)
        {
            for (int o = 0; o < appended.Count; o++)
            {
                DocumentObject before = appended[o];
                DocumentObject initialized = AssemblePose.Initialize(before);
                appended[o] = initialized with
                {
                    Instances = [.. initialized.Instances.Select((inst, k) => before.Instances[k].AssembleInitialized || inst.Assemble is not { } a
                        ? inst : inst with { Assemble = a with { A03 = a.A03 + ox, A13 = a.A13 + oy } })],
                };
            }
        }

        string placement;
        if (request.NearestCell && request.Members is not null && plan.Layout is not null && !plan.Project)
        {
            // 克隆不排列：每份照原版放到离源最近的空格（D-PERF-010 第 6 期 I2b），算出的是世界坐标，换回盘局部坐标交给下面统一平移。
            appended = NearestCellPlacement.Place(current, plan.Config, plan.Layout, request.Plate, appended, copiesOf, cancel);
            for (int o = 0; o < appended.Count; o++)
            {
                appended[o] = DocumentImport.Translate(appended[o], -ox, -oy, 0);
            }

            extraObjects = 0;
            placement = AppendPlacement.NearestCell;
        }
        else
        {
            placement = AppendPlacement.Place(plan.Config, plan.Layout, plan.FixedItems, (-ox, -oy), appended, plan.Centre, plan.TowerPlate, obstacles, cancel);
        }

        if (extraObjects > 0 && request.PlaceCopies)
        {
            // 其余份数再摆一次：已有件与刚摆好的第一份都当固定件（目标盘为空时第一份按整组居中，其余照粘贴摆进空位）。
            var fixedItems = new List<(DocumentObject Object, DocumentInstance Instance)>(plan.FixedItems);
            foreach (DocumentObject first in appended)
            {
                DocumentObject world = DocumentImport.Translate(first, ox, oy, 0);
                fixedItems.AddRange(world.Instances.Select(i => (world, i)));
            }

            var extras = ImmutableArray.CreateBuilder<DocumentObject>((int)extraObjects);
            for (int o = 0; o < appended.Count; o++)
            {
                for (int k = 1; k < copiesOf[o]; k++)
                {
                    extras.Add(appended[o]);
                }
            }

            string copies = AppendPlacement.Place(plan.Config, plan.Layout, fixedItems, (-ox, -oy), extras, false, plan.TowerPlate, obstacles.Count == 0 ? obstacles : [], cancel);
            placement = Worse(placement, copies);
            var expanded = ImmutableArray.CreateBuilder<DocumentObject>(appended.Count + extras.Count);
            int next = 0;
            for (int o = 0; o < appended.Count; o++)
            {
                expanded.Add(appended[o]);
                for (int k = 1; k < copiesOf[o]; k++)
                {
                    expanded.Add(extras[next++]);
                }
            }

            appended = expanded;
            extraObjects = 0;
        }

        progress?.Invoke(85);
        for (int o = 0; o < appended.Count; o++)
        {
            appended[o] = DocumentImport.Translate(appended[o], ox, oy, 0);
        }

        if (extraObjects > 0)
        {
            appended = Expand(appended, copiesOf);
        }

        placed = appended.ToImmutable();
        if (!DocumentImport.AllTransformsFinite(placed))
        {
            return SessionOutcome.Fail("ImportFailed", "Model contains a non-finite transform");
        }

        ulong nextId = current.NextId;
        placed = DocumentImport.AssignIds(placed, ref nextId);
        int firstObjectIndex = current.Objects.Length;
        int sourcePlates = scene is null ? 0 : DocumentImport.FilePlates(scene);
        report = DocumentImport.ImportReportJson(fileBytes, placed, calibrationStripped, changes, decalNotices: decalNotices, extra: w =>
        {
            w.WriteString("mode", "append");
            if (request.FilamentMap is { } filamentMap)
            {
                w.WriteStartArray("filamentMap");
                foreach (int target in filamentMap)
                {
                    w.WriteNumberValue(target);
                }

                w.WriteEndArray();
            }

            if (plan.Project)
            {
                // 源文件取全部对象（原 RC2 只取第 1 块盘）；粘贴只取列出的实例。
                w.WriteString("sourcePlatePolicy", request.Members is null ? "allObjects" : "members");
                w.WriteNumber("sourcePlateCount", sourcePlates);
            }

            w.WriteNumber("firstObjectIndex", firstObjectIndex);
            w.WriteNumber("sceneObjectCount", sceneObjects);
            w.WriteNumber("sceneTriangleCount", sceneTriangles);
            w.WriteString("placement", placement);
            w.WriteStartArray("arrangeObstacles");
            foreach (ArrangeObstacle a in obstacles)
            {
                w.WriteStartObject();
                w.WriteString("name", a.Name);
                w.WriteNumber("minX", a.MinX);
                w.WriteNumber("minY", a.MinY);
                w.WriteNumber("maxX", a.MaxX);
                w.WriteNumber("maxY", a.MaxY);
                w.WriteEndObject();
            }

            w.WriteEndArray();
        });

        return SessionOutcome.Ok(current with { NextId = nextId, DetachedDecalEntries = current.DetachedDecalEntries.AddRange(detached) });
    }

    /// <summary>追加时的耗材号规则。无映射时号 &gt; <c>limit</c>（<c>FilamentIdLimit</c>）为越界、其余不动；有映射时号 v（≥ 1）在映射内改成 map[v-1]，在映射外（源虚拟号等）为越界。</summary>
    private readonly struct FilamentRule(int limit, IReadOnlyList<int>? map)
    {
        /// <summary>带映射。</summary>
        public bool Mapping => map is not null;

        /// <summary>对象没有自己的号时（0 / 缺键，按 1 号打印）的目标号：有映射时 map[0]，否则 1。</summary>
        public int First => map is null ? 1 : map[0];

        /// <summary>号 <paramref name="v"/>（≥ 1）的目标号；越界时为 null。</summary>
        public int? Target(int v) => map is null ? (v > limit ? null : v) : (v <= map.Count ? map[v - 1] : null);
    }

    /// <summary>按 <paramref name="rule"/> 改追加对象的耗材号：对象 / 部件 / 高度范围越界或为负改成 1（部件删键跟随对象），对象为 0 时有映射改成 map[0]；支撑与用途耗材号越界改成 1；多色涂色越界状态改成 0；
    /// 贴花组越界改成 0。映射内的号改成目标号，不记 Replaced；每次越界复位记一条 Replaced。</summary>
    /// <summary>Bambu "只导入几何"：对象与每个部件的参数表清空，只留各自的 <c>extruder</c>；规范写法外的原文（Exact）随之作废。高度范围、层高曲线、涂色不动。</summary>
    internal static DocumentObject KeepOnlyExtruder(DocumentObject o)
    {
        static ImmutableSortedDictionary<string, string> Only(ImmutableSortedDictionary<string, string> config) =>
            config.TryGetValue("extruder", out string? e)
                ? ImmutableSortedDictionary.Create<string, string>(StringComparer.Ordinal).Add("extruder", e)
                : ImmutableSortedDictionary.Create<string, string>(StringComparer.Ordinal);
        ImmutableSortedDictionary<string, string> empty = ImmutableSortedDictionary.Create<string, string>(StringComparer.Ordinal);
        return o with
        {
            Config = Only(o.Config),
            Exact = empty,
            Volumes = [.. o.Volumes.Select(v => v with { Config = Only(v.Config), Exact = empty })],
        };
    }

    private static DocumentObject ResetExtruders(DocumentObject o, FilamentRule rule, List<CompatibilityChange> changes)
    {
        const string Key = "extruder";
        int own = SessionLookup.OwnInt(o.Config, Key);
        if (own < 0 || own > 0 && rule.Target(own) is null)
        {
            o = o with { Config = o.Config.SetItem(Key, "1") };
            changes.Add(new CompatibilityChange(Key, own.ToString(CultureInfo.InvariantCulture), "1", "Replaced", o.Name));
        }
        else if (own == 0 ? rule.Mapping && rule.First != 1 : rule.Target(own) != own)
        {
            o = o with { Config = o.Config.SetItem(Key, (own == 0 ? rule.First : rule.Target(own)!.Value).ToString(CultureInfo.InvariantCulture)) };
        }

        o = o with { Config = ResetFeatureFilaments(o.Config, rule, changes, o.Name, null) };

        ImmutableArray<DocumentVolume>.Builder? vols = null;
        for (int v = 0; v < o.Volumes.Length; v++)
        {
            DocumentVolume vol = o.Volumes[v];
            ImmutableSortedDictionary<string, string> config = vol.Config;
            int value = SessionLookup.OwnInt(config, Key);
            if (value < 0 || value > 0 && rule.Target(value) is null)
            {
                config = config.Remove(Key);
                changes.Add(new CompatibilityChange(Key, value.ToString(CultureInfo.InvariantCulture), "0", "Replaced", o.Name, vol.Name));
            }
            else if (value > 0 && rule.Target(value) is int mapped && mapped != value)
            {
                config = config.SetItem(Key, mapped.ToString(CultureInfo.InvariantCulture));
            }

            config = ResetFeatureFilaments(config, rule, changes, o.Name, vol.Name);
            if (config != vol.Config)
            {
                vols ??= o.Volumes.ToBuilder();
                vols[v] = vol with { Config = config };
            }
        }

        // 多色涂色：每个部件（含派生零件与贴花宿主）的有效涂色与基础涂色都改，只动含要改状态的三角形串；带贴花的对象由提交时的贴花刷新重新派生。
        for (int v = 0; v < o.Volumes.Length; v++)
        {
            DocumentVolume vol = vols?[v] ?? o.Volumes[v];
            int highest = 0;
            bool changed = false;
            ImmutableArray<string?> paint = MapPaintStates(vol.PaintColor, rule, ref highest, ref changed);
            ImmutableArray<string?> basePaint = MapPaintStates(vol.BasePaintColor, rule, ref highest, ref changed);
            if (!changed)
            {
                continue;
            }

            if (vol.Derived is null && basePaint.IsDefaultOrEmpty && !paint.IsDefaultOrEmpty && paint.All(t => t is null))
            {
                paint = []; // 同 DecalDerivation.NormalizePlainPart：普通零件全未涂即没有涂色
            }

            vols ??= o.Volumes.ToBuilder();
            vols[v] = vol with { PaintColor = paint, BasePaintColor = basePaint };
            if (highest > 0)
            {
                changes.Add(new CompatibilityChange("paint_color", highest.ToString(CultureInfo.InvariantCulture), "0", "Replaced", o.Name, vol.Name));
            }
        }

        o = vols is null ? o : o with { Volumes = vols.ToImmutable() };

        // 高度范围：越界号改成 1，与切片区域表的夹取同一结果（RegionConfigTable.ParseExtruder），会话里读范围耗材的地方也只见界内号。
        if (o.LayerRanges is { } ranges)
        {
            ImmutableArray<DocumentLayerRange>.Builder? rs = null;
            for (int r = 0; r < ranges.Length; r++)
            {
                ImmutableSortedDictionary<string, string> config = ranges[r].Config;
                int value = SessionLookup.OwnInt(config, Key);
                if (value < 0 || value > 0 && rule.Target(value) is null)
                {
                    config = config.SetItem(Key, "1");
                    changes.Add(new CompatibilityChange(Key, value.ToString(CultureInfo.InvariantCulture), "1", "Replaced", o.Name));
                }
                else if (value > 0 && rule.Target(value) is int mapped && mapped != value)
                {
                    config = config.SetItem(Key, mapped.ToString(CultureInfo.InvariantCulture));
                }

                config = ResetFeatureFilaments(config, rule, changes, o.Name, null);
                if (config != ranges[r].Config)
                {
                    rs ??= ranges.ToBuilder();
                    rs[r] = ranges[r] with { Config = config };
                }
            }

            if (rs is not null)
            {
                o = o with { LayerRanges = rs.ToImmutable() };
            }
        }

        // 贴花组的耗材号：越界的改成 0，同删耗材槽；映射内的改成目标号。宿主已画出的涂色由 MapPaintStates 改好，已派生零件的 extruder 由部件规则改；这里只保证之后重新派生得到同一结果。
        if (!o.Decals.IsDefaultOrEmpty)
        {
            foreach (DocumentDecal d in o.Decals)
            {
                foreach (DecalGroup g in d.Groups.IsDefault ? [] : d.Groups)
                {
                    if (g.Filament > 0 && rule.Target(g.Filament) is null)
                    {
                        changes.Add(new CompatibilityChange("decal_filament", g.Filament.ToString(CultureInfo.InvariantCulture), "0", "Replaced", o.Name));
                    }
                }
            }

            FilamentRule r = rule;
            ImmutableArray<DocumentDecal> decals = DecalGuards.RemapFilaments(o.Decals, f => f > 0 ? r.Target(f) ?? 0 : f);
            if (decals != o.Decals)
            {
                o = o with { Decals = decals };
            }
        }

        return o;
    }

    private static readonly string[] FeatureFilamentKeys = ["support_filament", "support_interface_filament", .. Slicing.RoleFilaments.Keys];

    /// <summary>按用途耗材号的键越界（无映射时 &gt; <c>FilamentIdLimit</c>）时改成 1，各记一条 Replaced；映射内的改成目标号；≤ 0 的不动。无映射时指向有效混色虚拟号的支撑号在界内、不改，切片照旧由混色守卫判不支持。
    /// </summary>
    private static ImmutableSortedDictionary<string, string> ResetFeatureFilaments(ImmutableSortedDictionary<string, string> config, FilamentRule rule,
        List<CompatibilityChange> changes, string objectName, string? partName)
    {
        foreach (string key in FeatureFilamentKeys)
        {
            int value = SessionLookup.OwnInt(config, key);
            if (value <= 0)
            {
                continue;
            }

            if (rule.Target(value) is not int mapped)
            {
                config = config.SetItem(key, "1");
                changes.Add(new CompatibilityChange(key, value.ToString(CultureInfo.InvariantCulture), "1", "Replaced", objectName, partName));
            }
            else if (mapped != value)
            {
                config = config.SetItem(key, mapped.ToString(CultureInfo.InvariantCulture));
            }
        }

        return config;
    }

    /// <summary>按 <paramref name="rule"/> 改各三角形串的状态：越界的改成 0（未涂），映射内的改成目标号；没有要改的串逐字不动，全无改动时返回原数组。改完只剩一个未分割 0 叶的串写成 null（原版 serialize 不写）。
    /// <paramref name="highest"/> 收被改成 0 的最大状态，<paramref name="changed"/> 在有串被改时置真。</summary>
    private static ImmutableArray<string?> MapPaintStates(ImmutableArray<string?> paint, FilamentRule rule, ref int highest, ref bool changed)
    {
        if (paint.IsDefaultOrEmpty)
        {
            return paint;
        }

        // 同一涂色数组（粘贴本会话剪贴板时与原物体共用）再次追加：用过的状态已记下，全在规则下不变时不再逐串解析（D-PERF-010 第 6 期 I4）。
        string?[] array = ImmutableCollectionsMarshal.AsArray(paint)!;
        if (UsedPaintStates.TryGetValue(array, out int[]? used) && Unchanged(used, rule))
        {
            return paint;
        }

        ImmutableArray<string?>.Builder? b = null;
        var states = new SortedSet<int>();
        var all = new SortedSet<int>();
        var map = new Dictionary<int, int>();
        for (int t = 0; t < paint.Length; t++)
        {
            if (paint[t] is not { Length: > 0 } text)
            {
                continue;
            }

            states.Clear();
            PaintStates.Collect(text, states);
            all.UnionWith(states);
            map.Clear();
            foreach (int st in states)
            {
                if (st <= 0)
                {
                    continue;
                }

                if (rule.Target(st) is not int to)
                {
                    map[st] = 0;
                    highest = Math.Max(highest, st);
                }
                else if (to != st)
                {
                    map[st] = to;
                }
            }

            if (map.Count == 0)
            {
                continue;
            }

            string mapped = PaintStates.Remap(text, map);
            b ??= paint.ToBuilder();
            b[t] = mapped == "0" ? null : mapped;
            changed = true;
        }

        UsedPaintStates.AddOrUpdate(array, [.. all]);
        return b is null ? paint : b.MoveToImmutable();
    }

    /// <summary>涂色数组（按底层数组认，数组不可变）用到的全部状态，<see cref="MapPaintStates"/> 解析过一次后记下；数组不再被引用时随之回收。</summary>
    private static readonly ConditionalWeakTable<string?[], int[]> UsedPaintStates = [];

    /// <summary>先记下部件涂色数组（有效与基础两份）用到的状态，粘贴时 <see cref="MapPaintStates"/> 不必再解析（打开后在后台预热，D-PERF-010 第 6 期 I3）。</summary>
    internal static void WarmPaintStates(DocumentVolume volume)
    {
        foreach (ImmutableArray<string?> paint in (ReadOnlySpan<ImmutableArray<string?>>)[volume.PaintColor, volume.BasePaintColor])
        {
            if (paint.IsDefaultOrEmpty)
            {
                continue;
            }

            string?[] array = ImmutableCollectionsMarshal.AsArray(paint)!;
            if (UsedPaintStates.TryGetValue(array, out _))
            {
                continue;
            }

            var all = new SortedSet<int>();
            foreach (string? text in array)
            {
                if (text is { Length: > 0 })
                {
                    PaintStates.Collect(text, all);
                }
            }

            UsedPaintStates.AddOrUpdate(array, [.. all]);
        }
    }

    /// <summary>用到的状态在 <paramref name="rule"/> 下都映射到自身（不越界、映射不改号）：<see cref="MapPaintStates"/> 什么都不会改。</summary>
    private static bool Unchanged(int[] used, FilamentRule rule)
    {
        foreach (int st in used)
        {
            if (st > 0 && rule.Target(st) != st)
            {
                return false;
            }
        }

        return true;
    }

    private static long Triangles(IEnumerable<DocumentObject> objects)
    {
        long n = 0;
        foreach (DocumentObject o in objects)
        {
            foreach (DocumentVolume v in o.Volumes)
            {
                n += v.Mesh.TriangleCount;
            }
        }

        return n;
    }

    /// <summary>追加零件的浮雕 SVG 条目：与现有状态占用的路径（<see cref="EmbossFileParts.Occupied"/>）按写出器的折叠名同名时，字节相同则共用该条目，名字只差大小写时改成已占用条目的实际名字，字节不同则改到在扩展名前加
    /// <c>-n</c>（n 从 2 起）的第一个未占用路径，只改 shape 元素的 <c>filepath3mf</c>（按 XML 转义写）并记一条提示。</summary>
    internal static void ResolveEmbossFiles(DocumentState current, ImmutableArray<DocumentObject>.Builder appended, List<string> notices)
    {
        bool any = false;
        foreach (DocumentObject o in appended)
        {
            any |= o.Volumes.Any(v => v.Emboss is { Files.IsDefaultOrEmpty: false });
        }

        if (!any)
        {
            return;
        }

        Dictionary<string, (string Name, Func<byte[]?> Bytes)> occupied = EmbossFileParts.Occupied(current);
        var chosen = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int oi = 0; oi < appended.Count; oi++)
        {
            DocumentObject o = appended[oi];
            ImmutableArray<DocumentVolume>.Builder? volumes = null;
            for (int vi = 0; vi < o.Volumes.Length; vi++)
            {
                if (o.Volumes[vi].Emboss is not { Files.IsDefaultOrEmpty: false } e)
                {
                    continue;
                }

                ImmutableArray<EmbossFile>.Builder files = e.Files.ToBuilder();
                var renamed = new Dictionary<string, string>(StringComparer.Ordinal); // 原路径（折叠）→ 新名：先定全表，再按各元素的原始引用一次改写
                for (int fi = 0; fi < files.Count; fi++)
                {
                    EmbossFile f = files[fi];
                    string fold = PartNames.FoldAscii(f.Path);
                    byte[] bytes = [.. f.Bytes];
                    string key = fold + "|" + Convert.ToHexStringLower(SHA256.HashData(bytes));
                    if (!chosen.TryGetValue(key, out string? name))
                    {
                        if (!occupied.TryGetValue(fold, out (string Name, Func<byte[]?> Bytes) taken))
                        {
                            name = f.Path;
                            occupied[fold] = (name, () => bytes);
                        }
                        else if (taken.Bytes() is { } existing && existing.AsSpan().SequenceEqual(bytes))
                        {
                            name = taken.Name;
                        }
                        else
                        {
                            name = FreeName(f.Path, occupied);
                            occupied[PartNames.FoldAscii(name)] = (name, () => bytes);
                            notices.Add("SVG file '" + f.Path + "' of an appended part was renamed to '" + name
                                + "' because a different file with that name is already in the project.");
                        }

                        chosen[key] = name;
                    }

                    if (string.Equals(name, f.Path, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    renamed[fold] = name;
                    files[fi] = new EmbossFile(name, f.Bytes);
                }

                if (renamed.Count > 0)
                {
                    // 逐文件改写会连锁：a.svg → a-2.svg 之后，a-2.svg → a-2-2.svg 会把刚改过的引用再改一次。按原始引用查表，每个元素只改一次。
                    ImmutableArray<string> elements = [.. e.Elements.Select(x => RewriteSvgPath(x, renamed))];
                    volumes ??= o.Volumes.ToBuilder();
                    volumes[vi] = o.Volumes[vi] with { Emboss = new EmbossPassthrough(elements, files.ToImmutable()) };
                }
            }

            if (volumes is not null)
            {
                appended[oi] = o with { Volumes = volumes.ToImmutable() };
            }
        }
    }

    // shape 元素里 filepath3mf（解码、去掉前导 '/' 后按折叠名）在 renamed 中时改成对应新名。
    private static string RewriteSvgPath(string element, Dictionary<string, string> renamed)
    {
        if (!element.StartsWith("<slic3rpe:shape", StringComparison.Ordinal))
        {
            return element;
        }

        foreach ((string attr, int vs, int ve, char _) in EmbossXml.Attributes(element))
        {
            if (attr == "filepath3mf" && renamed.TryGetValue(PartNames.FoldAscii(System.Net.WebUtility.HtmlDecode(element[vs..ve]).TrimStart('/')), out string? name))
            {
                return EmbossXml.ReplaceAttribute(element, "filepath3mf", name);
            }
        }

        return element;
    }

    // 扩展名前加 -n（n 从 2 起）的第一个未占用路径：3D/a.svg → 3D/a-2.svg。
    private static string FreeName(string path, Dictionary<string, (string Name, Func<byte[]?> Bytes)> occupied)
    {
        string ext = System.IO.Path.GetExtension(path);
        string stem = path[..^ext.Length];
        for (int n = 2; ; n++)
        {
            string candidate = stem + "-" + n.ToString(CultureInfo.InvariantCulture) + ext;
            if (!occupied.ContainsKey(PartNames.FoldAscii(candidate)))
            {
                return candidate;
            }
        }
    }
}
