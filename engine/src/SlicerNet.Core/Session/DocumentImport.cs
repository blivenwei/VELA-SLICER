using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Text.Json;
using System.Threading;
using SlicerNet.Core.Config;
using SlicerNet.Core.Mdl;
using SlicerNet.Core.Mdl.Stl;
using SlicerNet.Core.Mdl.ThreeMf;
using SlicerNet.Core.Mdl.Zip;
using SlicerNet.Core.Mesh;

namespace SlicerNet.Core.Session;

/// <summary>一次会话操作的结果：错误码取应用 <c>WorkerErrorCode</c> 的名字，消息为固定英文。</summary>
public sealed record SessionOutcome(string ErrorCode, string? Message, DocumentState? State = null)
{
    public const string Success = "Success";

    public bool Succeeded => ErrorCode == Success;

    public static SessionOutcome Ok(DocumentState state) => new(Success, null, state);

    public static SessionOutcome Fail(string code, string message) => new(code, message);

    /// <summary>import：所读文件只含几何（保留现有配置、居中落床）；只有这时才写 owned 3MF〔RC2 orca_bridge.cpp〕。</summary>
    public bool GeometryOnly { get; init; }

    /// <summary>盘编辑与排布的报告（原版 orca_get_arrange_report_json 读回的 JSON 文本）；其余命令为 null。</summary>
    public string? ReportJson { get; init; }

    /// <summary>成功的编辑是否改变切片输入（盘的 lock / rename 不改）。</summary>
    public bool ChangesSliceInput { get; init; } = true;

    /// <summary>import 读了整份 3MF：文件里各对象、零件、副本、贴花拿到的编号，按文件里的次序（贴花派生刷新之前）；调用方换入之后记下（D-SES-001 第 10 节）。其余为 null。</summary>
    public DocumentNumbers? Numbers { get; init; }
}

/// <summary>import 的请求（S-WRK-001）。<see cref="PlateIndex"/> 为 -1 表示全部盘。</summary>
public sealed record ImportRequest(string Path, int PlateIndex)
{
    /// <summary>工程模式的载入：全部盘、保持文件坐标（只含几何的文件也不居中落床）、盘层配置不并入配置（按盘的有效配置由派生时叠放）。</summary>
    public bool ProjectAuthority { get; init; }

    /// <summary>宿主开关"自动生成混色渐变"（<c>u1tco_auto_generate_gradients</c>）：3MF 读入后规整耗材号时，最大耗材号按原版 GUI 含 <c>auto_generate</c> 的配对行（关时同原版命令行只数自定义行）。
    /// </summary>
    public bool AutoGenerateGradients { get; init; }

    /// <summary>用户文件的真实路径（应用读的是自己复制出的副本）：只当作来源记录的文字，不打开。null 时只读 3MF 元数据，不补任何来源。</summary>
    public string? SourceFile { get; init; }

    /// <summary>同一个文档再读一遍（切片按请求重建会话、撤销 / 重做后重新载入）：按文件内容的 SHA-256 查它在本会话里的编号，查到就用原来的编号，查不到（null）全部换新。
    /// 不给时是打开文件，全部换新（D-SES-001 第 10 节）。只问 3MF。</summary>
    public Func<string, DocumentNumbers?>? NumbersOf { get; init; }
}

/// <summary>工程模式载入另要的读入结果：读入的场景与文件的工程配置原文（没有为 null）。</summary>
internal sealed record ImportSource(Scene Scene, List<KeyValuePair<string, string>>? ProjectSettings);

/// <summary>import（S-WRK-001）：读入文件，建出新的文档状态；只建候选，不发布，由调用方 CAS 换入。行为照原版模型模式导入〔RC2 orca_bridge.cpp〕：只含几何的文件保留现有配置与预设选择、居中后落床；带设置的文件换成"缺省 +
/// 文件配置 + 所选盘配置"，预设选择清空，保持文件坐标。</summary>
public static class DocumentImport
{
    /// <summary>文件大小只剩容量上限：整份读进一个字节数组（<see cref="File.ReadAllBytes(string)"/>）能放下的最大字节数（Array.MaxLength，约 2 GB）。
    /// 原版不限文件大小；负责人 2026-12-18 选甲撤掉原来的 500,000,000，超过容量时回看得懂的"文件太大"（应用按 "Import budget exceeded: fileBytes " 换成白话）。</summary>
    public const long MaxFileBytes = 0x7FFFFFC7;
    public const int MaxObjects = 2000;

    private const string ProjectSettingsEntryFolded = "metadata/project_settings.config";
    internal const string CalibrationKey = "u1tco_machine_calibration";

    /// <summary>盘 metadata 中不是配置的键（盘的身份与附件），其余已知键进盘层配置。</summary>
    private static readonly HashSet<string> PlateMetaKeys = new(StringComparer.Ordinal)
    {
        "plater_id", "plater_name", "locked", "thumbnail_file", "thumbnail_no_light_file", "top_file", "pick_file", "gcode_file", "pattern_bbox_file",
    };

    /// <summary>盘 metadata 里改了名的配置键〔Lix bbs_3mf.cpp 盘段的 bed_type / filament_maps / filament_volume_maps〕。</summary>
    private static readonly Dictionary<string, string> PlateKeyAliases = new(StringComparer.Ordinal)
    {
        ["bed_type"] = "curr_bed_type",
        ["filament_maps"] = "filament_map",
        ["filament_volume_maps"] = "filament_volume_map",
    };

    /// <summary>盘 metadata 的一项换成 配置键 → 原版序列化文本（改名键换回配置键，布尔与整数向量换回原版写法，与 ModelSettingsParts 互逆）；不是已知选项时 null。</summary>
    private static (string Key, string Text)? PlateSetting(string metaKey, string value)
    {
        string key = PlateKeyAliases.TryGetValue(metaKey, out string? alias) ? alias : metaKey;
        if (!NativeOptionCodec.TryGetSpec(key, out NativeOptionSpec spec))
        {
            return null;
        }

        string text = spec.Kind switch
        {
            NativeKind.Bool when value is "true" => "1",
            NativeKind.Bool when value is "false" => "0",
            NativeKind.Ints => string.Join(',', value.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries)),
            _ => value,
        };
        return (key, text);
    }

    public static SessionOutcome Run(DocumentState current, ImportRequest request, CancellationToken cancel) => Run(current, request, cancel, out _);

    /// <summary>同 <see cref="Run(DocumentState, ImportRequest, CancellationToken)"/>；成功读入文件后 <paramref name="read"/> 为场景与工程配置原文（工程模式载入用）。
    /// </summary>
    internal static SessionOutcome Run(DocumentState current, ImportRequest request, CancellationToken cancel, out ImportSource? read)
    {
        try
        {
            return RunCore(current, request, cancel, out read);
        }
        catch (OutOfMemoryException)
        {
            // 内存不够（MemoryCheck）：建到一半的状态随之丢弃，会话不变。
            read = null;
            return MemoryCheck.Fail("to read the model file.");
        }
    }

    private static SessionOutcome RunCore(DocumentState current, ImportRequest request, CancellationToken cancel, out ImportSource? read)
    {
        read = null;
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(request);
        if (request.PlateIndex < -1)
        {
            return SessionOutcome.Fail("InvalidArgument", "Invalid UTF-8 path or plate index");
        }

        if (TryLoad(request.Path, cancel, out LoadedModel? loaded) is { } loadFailed)
        {
            return loadFailed;
        }

        byte[] bytes = loaded!.Bytes;
        MemorySource source = loaded.Source;
        Scene scene = loaded.Scene;
        cancel.ThrowIfCancellationRequested();
        if (scene.Objects.Count > MaxObjects)
        {
            return Budget("objects", scene.Objects.Count, MaxObjects);
        }

        // 三角形数不设上限（负责人 2026-12-18 选甲，照原版：原版导入、粘贴、克隆、铺满打印板都不按三角形数拒绝）；内存不够时报 "Not enough memory"（MemoryCheck）。

        // 工程配置（只有 3MF 有）。
        List<KeyValuePair<string, string>>? projectConfig = null;
        if (!scene.Features.MeshFileInput && !TryReadProjectSettings(source, out projectConfig))
        {
            // 工程配置读不出时不得悄悄换成默认值：整次导入失败，会话不变。
            return SessionOutcome.Fail("ImportFailed", "Project settings could not be read");
        }

        // 宿主开关"自动生成混色渐变"关时，照原版 GUI 读入工程后的侧栏同步把定义串换成管理器的序列化：auto_generate（关）+ load_custom_entries 只留自定义行，
        // 自动行（custom = 0）丢掉〔Snapmaker Orca 2.4.1 Plater.cpp 7397–7427、MixedFilament.cpp 1714–1745 与 load_custom_entries 2410–2480〕。之后选盘、切片、场景检查都见不到自动行。
        if (projectConfig is not null && !(request.AutoGenerateGradients || SceneValidation.AutoGenerateOn(current.Config)))
        {
            projectConfig = WithoutAutoMixRows(projectConfig);
        }

        read = new ImportSource(scene, projectConfig);

        // 文件自己的盘只看盘 metadata（model_settings 中的 plate）；网格文件与没有盘记录的 3MF，读入器合成的那块盘不算。
        int filePlates = FilePlates(scene);
        bool geometryOnly = (projectConfig is null || projectConfig.Count == 0) && filePlates == 0; // 空的工程配置 {} 等同没有
        if (request.PlateIndex >= 0 && request.PlateIndex > 0 && filePlates == 0)
        {
            return SessionOutcome.Fail("ImportFailed", "Geometry model has only one plate");
        }

        if (request.PlateIndex >= Math.Max(1, filePlates))
        {
            return SessionOutcome.Fail("ImportFailed", "Plate index outside project");
        }

        var changes = new List<CompatibilityChange>();
        bool calibrationStripped = false;
        SessionConfig config = current.Config;
        if (!geometryOnly)
        {
            config = SessionConfig.FromFileConfig(projectConfig ?? [], changes, out calibrationStripped, projectJson: true);
        }

        // 盘记录与所选盘的盘层配置。
        var plateRecords = ImmutableArray.CreateBuilder<DocumentPlate>();
        ulong nextId = current.NextId;
        for (int i = 0; i < filePlates; i++)
        {
            if (request.PlateIndex >= 0 && i != request.PlateIndex)
            {
                continue;
            }

            Plate plate = scene.Plates[i];
            IReadOnlyList<KeyValuePair<string, string>> meta = scene.PlateSettings.TryGetValue(plate.Number, out IReadOnlyList<KeyValuePair<string, string>>? m) ? m : [];
            string name = string.Empty;
            bool locked = false;
            var plateConfig = new List<KeyValuePair<string, string>>();
            foreach (KeyValuePair<string, string> kv in meta)
            {
                if (kv.Key == "plater_name")
                {
                    name = kv.Value;
                }
                else if (kv.Key == "locked")
                {
                    locked = kv.Value == "true" || kv.Value == "1";
                }
                else if (kv.Key == CalibrationKey)
                {
                    calibrationStripped = true;
                }
                else if (!PlateMetaKeys.Contains(kv.Key) && PlateSetting(kv.Key, kv.Value) is var (key, text)
                    && NativeOptionCodec.TryCanonicalize(key, text, out string canonical, out _))
                {
                    plateConfig.Add(new(key, canonical));
                }
            }

            // 逐层自定义 G-code 随盘记录走；盘号超出盘数的条目不挂到任何盘上。
            plateRecords.Add(new DocumentPlate(nextId++, name, locked, DocumentState.Settings(plateConfig))
            {
                CustomGcodes = scene.CustomGcodes.TryGetValue(plate.Number, out CustomGcodeInfo? custom) ? custom : null,
            });
        }

        // 所选盘（或文件恰好一块盘时）的盘层配置并入配置（原版：盘配置覆盖在工程配置之上）。
        if (!geometryOnly && !request.ProjectAuthority && plateRecords.Count == 1 && (request.PlateIndex >= 0 || filePlates == 1))
        {
            config = config.Overlay(plateRecords[0].Config);
        }

        // 文件的板型不是该机所列板型时换成该机缺省板型，缺省板型也不在表里时取表中第一种；"Default Plate" 不动。排在兼容性变更最前〔RC2 correct_bed_type〕。
        if (!geometryOnly && CorrectBedType(config) is { } bed)
        {
            config = config.With("curr_bed_type", bed.NewValue!);
            changes.Insert(0, bed);
        }

        // 要导入的成员：选了一块盘时只取该盘的实例。
        HashSet<(int, int)>? members = null;
        if (request.PlateIndex >= 0 && filePlates > 0)
        {
            members = [.. scene.Plates[request.PlateIndex].Members];
            if (members.Count == 0)
            {
                return SessionOutcome.Fail("ImportFailed", "3MF project has no geometry on selected plate");
            }
        }

        cancel.ThrowIfCancellationRequested();
        var ordinals = new List<int>();
        ImmutableArray<DocumentObject>.Builder objects = CollectObjects(
            scene, members is null ? null : (oi, inst, _) => members.Contains((oi, inst.Index)), sourceIndex: true, ref calibrationStripped, cancel, projectConfig,
            request.AutoGenerateGradients || SceneValidation.AutoGenerateOn(current.Config), ordinals, request.SourceFile, initializeAssemble: false); // 请求或当前配置带开关即开

        // 贴花条目：读完零件后挂到对象上；挂不上的整条目脱钩、原字节保留。
        if (AttachDecals(scene, source, objects, ordinals, out ImmutableArray<DetachedDecalEntry> detached, out ImmutableArray<string> decalNotices) is { } decalFailed)
        {
            return decalFailed;
        }

        // 选一块盘时，该盘成为唯一的盘（编号 0），实例移回第 0 块盘的原点。
        if (request.PlateIndex > 0 && PlateLayout.TryCreate(config, filePlates) is { } layout)
        {
            (double ox, double oy, _) = layout.Origin(request.PlateIndex);
            for (int i = 0; i < objects.Count; i++)
            {
                objects[i] = Translate(objects[i], -ox, -oy, 0);
            }
        }

        bool meshFile = scene.SourceFormat is SourceFormat.StlBinary or SourceFormat.StlAscii or SourceFormat.Obj or SourceFormat.Drc or SourceFormat.Svg;
        bool place = geometryOnly && !request.ProjectAuthority;
        if (!(place && meshFile)) // 网格文件的摆放自己居中
        {
            CentreVolumeMeshes(scene.SourceFormat, objects);
        }

        ImmutableArray<DocumentObject> placed = objects.ToImmutable();
        if (place)
        {
            placed = PlaceGeometryOnly(placed, config, meshFile);
        }

        // 装配位置：文件里没有的，取摆上床之后的位置（原版 load_model_objects 在 ensure_on_bed 之后记）。
        placed = [.. System.Linq.Enumerable.Select(placed, AssemblePose.Initialize)];

        // 分量各自有限、合成后溢出的变换（如层层 1e200 缩放）不得进会话：整次导入失败，会话不变。
        if (!AllTransformsFinite(placed))
        {
            return SessionOutcome.Fail("ImportFailed", "Model contains a non-finite transform");
        }

        // 只有 3MF 记源文件（写出器拷贝其未认领的条目）；其他格式清掉上一个文档的源。
        DocumentSource? file = scene.SourceFormat == SourceFormat.ThreeMf
            ? new DocumentSource(Path.GetFullPath(request.Path), bytes.LongLength, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)))
            : null;
        // 编号按整份文件记：只读其中一块盘时不取也不记。
        bool whole = file is not null && (request.PlateIndex < 0 || filePlates <= 1);
        placed = AssignIds(placed, ref nextId, whole ? request.NumbersOf?.Invoke(file!.Sha256Hex) : null);
        DocumentNumbers? numbers = whole ? DocumentNumbers.Of(placed) : null;
        // 独立装配模型：零件补 GUID；工程带 assembly_model.json 时读工程即派生（原版 Plater.cpp）。
        placed = AssemblyModel.EnsurePartGuids(placed);
        string? assemblyJson = scene.AssemblyModelJson;
        ImmutableArray<DocumentObject>? assembly = string.IsNullOrEmpty(assemblyJson) ? null : AssemblyModel.Derive(assemblyJson, placed, ref nextId);
        // 爆炸方案条目不能用时报告里带一句提示（应用记进日志）；其余时候报告不变。
        string report = ImportReportJson(bytes.LongLength, placed, calibrationStripped, changes, decalNotices: (decalNotices.IsDefault ? [] : decalNotices).AddRange(scene.EmbossNotices),
            extra: scene.ExplosionPlanNotice is { } planNotice ? w => w.WriteString("explosionPlanNotice", planNotice) : null);
        DocumentState next = current with
        {
            Objects = placed,
            Plates = plateRecords.ToImmutable(),
            SyntheticPlateGcodes = plateRecords.Count == 0 && scene.CustomGcodes.TryGetValue(1, out CustomGcodeInfo? synthetic) ? synthetic : null,
            Config = config,
            Presets = geometryOnly ? current.Presets : null,
            ImportReportJson = report,
            Source = file,
            // 原版 curr_plate_index：全部盘时 0，选一块盘时为请求的盘号（盘记录本身重新编为 0）〔RC2 orca_bridge.cpp〕。
            PlateIndex = request.PlateIndex < 0 ? 0 : request.PlateIndex,
            NextId = nextId,
            DetachedDecalEntries = detached,
            AssemblyJson = string.IsNullOrEmpty(assemblyJson) ? null : assemblyJson,
            Assembly = assembly,
            ExplosionPlan = scene.ExplosionPlanJson,
            // 模型文档按读入时的宿主开关固定（DocumentState.MixConfig，D-MIX-008）。
            AutoGenerateGradients = request.AutoGenerateGradients,
        };

        // 读完后刷新贴花派生：清单命中时对象原样；在记 Origin 之前做，写出器按引用判断的"未改"仍成立。
        next = DecalDerivation.Refresh(next);
        // Origin 本身不再带 Origin：连续导入不串起历代状态。
        return SessionOutcome.Ok(next with { Origin = geometryOnly ? null : next with { Origin = null } }) with { GeometryOnly = geometryOnly, Numbers = numbers };
    }

    /// <summary>import / append 读入的模型文件：字节数、原字节、包装源、读入的场景。</summary>
    internal sealed record LoadedModel(byte[] Bytes, MemorySource Source, Scene Scene);

    /// <summary>读模型文件（import / append 共用）：文件须存在、不超过 <see cref="MaxFileBytes"/>，并能被读入器读出。失败返回固定消息的结果，成功返回 null。</summary>
    internal static SessionOutcome? TryLoad(string path, CancellationToken cancel, out LoadedModel? loaded)
    {
        loaded = null;
        if (!File.Exists(path))
        {
            return SessionOutcome.Fail("IoError", "Model file does not exist");
        }

        byte[] bytes;
        try
        {
            long length = new FileInfo(path).Length;
            if (length > MaxFileBytes)
            {
                return Budget("fileBytes", length, MaxFileBytes);
            }

            MemoryCheck.Reserve(length);
            bytes = File.ReadAllBytes(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return SessionOutcome.Fail("IoError", "Model file could not be read");
        }
        catch (OutOfMemoryException)
        {
            return MemoryCheck.Fail("to read the model file.");
        }

        cancel.ThrowIfCancellationRequested();
        var source = new MemorySource(bytes);
        try
        {
            Scene? scene = ModelImporter.TryImport(source, Path.GetFileName(path), out ImportError? error);
            if (scene is null)
            {
                return SessionOutcome.Fail("ImportFailed", "Model file could not be imported (" + (error?.Code ?? "unknown") + ")");
            }

            loaded = new LoadedModel(bytes, source, scene);
            return null;
        }
        catch (ImportException e)
        {
            return SessionOutcome.Fail("ImportFailed", "Model file could not be imported (" + e.Error.Code + ")");
        }
        catch (OutOfMemoryException)
        {
            return MemoryCheck.Fail("to read the model file.");
        }
    }

    /// <summary>文件自己的盘数：只看盘 metadata；网格文件与没有盘记录的 3MF，读入器合成的那块盘不算。</summary>
    internal static int FilePlates(Scene scene) =>
        scene.Features.MeshFileInput || (scene.Plates.Count == 1 && scene.Plates[0].Synthesized) ? 0 : scene.Plates.Count;

    /// <summary>按文件次序建出会话对象：<paramref name="keep"/>（对象下标、实例、实例在对象中的位置）为 null 时取全部实例，否则只取它认可的；没有实例留下的对象不建。<paramref name="sourceIndex"/> 时记源
    /// 3MF 的对象序号（import），否则为 0（append）。</summary>
    internal static ImmutableArray<DocumentObject>.Builder CollectObjects(
        Scene scene, Func<int, Instance, int, bool>? keep, bool sourceIndex, ref bool calibrationStripped, CancellationToken cancel,
        IReadOnlyList<KeyValuePair<string, string>>? projectConfig = null, bool autoGenerateGradients = false, List<int>? ordinals = null, string? sourceFile = null,
        bool initializeAssemble = true)
    {
        ArgumentNullException.ThrowIfNull(scene);
        int maxFilament = scene.SourceFormat == SourceFormat.ThreeMf ? MaxFilamentId(projectConfig, autoGenerateGradients) : int.MaxValue;
        var objects = ImmutableArray.CreateBuilder<DocumentObject>(scene.Objects.Count);
        for (int oi = 0; oi < scene.Objects.Count; oi++)
        {
            ModelObject o = scene.Objects[oi];
            var instances = ImmutableArray.CreateBuilder<DocumentInstance>();
            for (int k = 0; k < o.Instances.Count; k++)
            {
                Instance inst = o.Instances[k];
                if (keep is not null && !keep(oi, inst, k))
                {
                    continue;
                }

                instances.Add(WithAssemble(new DocumentInstance(0, ToMm(inst.Transform.ToColumnForm(), UnitScale(o), TranslationInMm(o)), inst.Printable, inst.AutoDrop), scene, o, k));
            }

            if (instances.Count == 0)
            {
                continue;
            }

            DocumentObject obj = BuildObject(o, instances.ToImmutable(), DefaultExtruderZero(scene.SourceFormat), scene.SourceFormat == SourceFormat.ThreeMf, ref calibrationStripped) with
            {
                SourceObject = sourceIndex && scene.SourceFormat == SourceFormat.ThreeMf ? oi + 1 : 0,
                LayerRanges = SessionLayerRanges(scene, o),
            };
            obj = FillSource(obj, scene.SourceFormat, sourceFile, oi);
            if (scene.SourceFormat == SourceFormat.ThreeMf)
            {
                // 原版 3MF 读入器：部件网格经 add_volume 绕自身包围盒中心居中，再合上组件变换；单部件对象的部件偏移移到实例上〔Lix bbs_3mf.cpp〕。
                obj = NormalizeExtruders(NameVolumes(SingleVolumeOffsetToInstances(CenterVolumeGeometry(obj, recordOffset: false))), maxFilament);
                obj = WithVolumeAssemble(obj, scene, o);
            }

            // 没有装配位置的实例与零件取读入时的位置；导入与加模型在摆上床之后再记（initializeAssemble: false，由调用方做）。
            if (initializeAssemble)
            {
                obj = AssemblePose.Initialize(obj);
            }

            objects.Add(obj);
            ordinals?.Add(oi);
            cancel.ThrowIfCancellationRequested();
        }

        return objects;
    }

    /// <summary>3MF <c>assemble_item</c> 的实例条目（<c>instance_id</c> 为该对象第 <paramref name="k"/> 个构建项）：记下装配矩阵与 <c>offset</c>。同一实例多条时后者胜（原版依次覆盖）。
    /// </summary>
    private static DocumentInstance WithAssemble(DocumentInstance instance, Scene scene, ModelObject o, int k)
    {
        if (scene.AssembleItems.Count == 0 || !int.TryParse(o.Id, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int id))
        {
            return instance;
        }

        foreach (Mdl.ThreeMf.StyleAAssembleItem item in scene.AssembleItems)
        {
            if (item.VolumeId is null && item.ObjectId == id && item.InstanceId == k)
            {
                instance = instance with
                {
                    Assemble = item.Transform.ToColumnForm(),
                    AssembleInitialized = true,
                    OffsetToAssembly = new MeshOffset(item.Offset.X, item.Offset.Y, item.Offset.Z),
                };
            }
        }

        return instance;
    }

    /// <summary>3MF <c>assemble_item</c> 的零件条目（<c>volume_id</c> 为对象内零件序号，越界不用）：记下零件的装配矩阵〔bbs_3mf.cpp〕。</summary>
    private static DocumentObject WithVolumeAssemble(DocumentObject obj, Scene scene, ModelObject o)
    {
        if (scene.AssembleItems.Count == 0 || !int.TryParse(o.Id, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int id))
        {
            return obj;
        }

        ImmutableArray<DocumentVolume>.Builder? volumes = null;
        foreach (Mdl.ThreeMf.StyleAAssembleItem item in scene.AssembleItems)
        {
            if (item.VolumeId is int v && item.ObjectId == id && v >= 0 && v < obj.Volumes.Length)
            {
                volumes ??= obj.Volumes.ToBuilder();
                volumes[v] = volumes[v] with { Assemble = item.Transform.ToColumnForm() };
            }
        }

        return volumes is null ? obj : obj with { Volumes = volumes.ToImmutable() };
    }

    /// <summary>读入的高度范围成为会话数据：取读入器解析的原值（<see cref="HeightRange.Raw"/>），次序照文件，同键去重后照原文。风格 B 的 3MF 原版不解析这个条目，为 null（写出时照旧拷贝源包条目）；其他格式为空表。
    /// </summary>
    internal static ImmutableArray<DocumentLayerRange>? SessionLayerRanges(Scene scene, ModelObject o)
    {
        if (scene.SourceFormat == SourceFormat.ThreeMf && scene.Style == ProjectStyle.StyleB)
        {
            return null;
        }

        var ranges = ImmutableArray.CreateBuilder<DocumentLayerRange>(o.HeightRanges.Count);
        foreach (HeightRange r in o.HeightRanges)
        {
            (double min, double max, IReadOnlyList<KeyValuePair<string, string>> settings) = r.Raw ?? (r.MinNm / 1e6, r.MaxNm / 1e6, r.Settings);
            var config = ImmutableSortedDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, string> kv in settings)
            {
                config[kv.Key] = kv.Value;
            }

            ranges.Add(new DocumentLayerRange(min, max, config.ToImmutable()));
        }

        return ranges.MoveToImmutable();
    }

    /// <summary>读入时补来源：<paramref name="sourceFile"/> 为 null 时不补。网格文件每个部件记文件路径与对象、零件序号；3MF、AMF 只给没有 <c>source_file</c> 的实体零件补文件路径，序号为 −1
    /// 时补包内序号；SVG 不补。</summary>
    internal static DocumentObject FillSource(DocumentObject o, SourceFormat format, string? sourceFile, int objectIndex)
    {
        if (string.IsNullOrEmpty(sourceFile) || format == SourceFormat.Svg)
        {
            return o;
        }

        bool mesh = format is SourceFormat.StlBinary or SourceFormat.StlAscii or SourceFormat.Obj or SourceFormat.Drc;
        var vols = o.Volumes.ToBuilder();
        bool changed = false;
        for (int v = 0; v < vols.Count; v++)
        {
            DocumentVolume vol = vols[v];
            if (mesh)
            {
                vols[v] = vol with { SourceFile = sourceFile, SourceObjectIndex = objectIndex, SourceVolumeIndex = v };
                changed = true;
            }
            else if (string.IsNullOrEmpty(vol.SourceFile) && vol.Type == DocumentVolumeType.ModelPart)
            {
                vols[v] = vol with
                {
                    SourceFile = sourceFile,
                    SourceVolumeIndex = vol.SourceVolumeIndex == -1 ? v : vol.SourceVolumeIndex,
                    SourceObjectIndex = vol.SourceObjectIndex == -1 ? objectIndex : vol.SourceObjectIndex,
                };
                changed = true;
            }
        }

        return changed ? o with { Volumes = vols.ToImmutable() } : o;
    }

    /// <summary>原版 <c>::atoi</c>：跳过前导空白，可选符号，取到第一个非数字为止；读不出为 0，溢出时截断为 int 边界。</summary>
    internal static int Atoi(string text)
    {
        int i = 0;
        while (i < text.Length && char.IsWhiteSpace(text[i]) && text[i] <= ' ')
        {
            i++;
        }

        bool negative = false;
        if (i < text.Length && text[i] is '+' or '-')
        {
            negative = text[i] == '-';
            i++;
        }

        long value = 0;
        for (; i < text.Length && text[i] is >= '0' and <= '9'; i++)
        {
            value = Math.Min((value * 10) + (text[i] - '0'), (long)int.MaxValue + 1);
        }

        value = negative ? -value : value;
        return (int)Math.Clamp(value, int.MinValue, int.MaxValue);
    }

    internal static bool AllTransformsFinite(ImmutableArray<DocumentObject> objects)
    {
        foreach (DocumentObject o in objects)
        {
            foreach (DocumentInstance i in o.Instances)
            {
                if (!i.Transform.IsFinite)
                {
                    return false;
                }
            }

            foreach (DocumentVolume v in o.Volumes)
            {
                if (!v.Transform.IsFinite)
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>文件超过 <see cref="MaxFileBytes"/> 时的固定消息（import、project-open 与切片输入共用）。</summary>
    public static string FileTooLarge(long bytes) => Budget("fileBytes", bytes, MaxFileBytes).Message!;

    internal static SessionOutcome Budget(string field, long n, long limit) =>
        SessionOutcome.Fail("Unsupported", "Import budget exceeded: " + field + " " + n.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + " > limit " + limit.ToString(System.Globalization.CultureInfo.InvariantCulture));

    private static double UnitScale(ModelObject o) => o.Parts.Count == 0 ? 1.0 : o.Parts[0].Mesh.NmPerUnit / 1e6;

    private static bool TranslationInMm(ModelObject o) => o.Parts.Count != 0 && o.Parts[0].Mesh.TranslationInMm;

    /// <summary>文件单位的变换换成毫米：线性部分不变，平移乘单位比（平移已是毫米时不乘）。</summary>
    private static Affine34 ToMm(Affine34 a, double scale, bool translationInMm)
    {
        if (scale == 1.0 || translationInMm)
        {
            return a;
        }

        return a with { A03 = a.A03 * scale, A13 = a.A13 * scale, A23 = a.A23 * scale };
    }

    /// <summary>网格格式（STL、OBJ、DRC）读入的对象带对象设置 <c>extruder = 0</c>（继承）：原版这些读入器走 <c>Model::add_object(name, path, mesh)</c>，3MF、SVG、STEP 走无参的
    /// <c>add_object()</c>，不加。</summary>
    private static bool DefaultExtruderZero(SourceFormat f) => f is SourceFormat.StlBinary or SourceFormat.StlAscii or SourceFormat.Obj or SourceFormat.Drc;

    /// <param name="threeMf">3MF：部件随后由 <see cref="CenterVolumeGeometry"/> 居中，源偏移取居中位移，零件带 <c>source_offset_x/y/z</c> 时逐键取它；其他格式此时网格未居中，
    /// 源偏移为零（居中时再加）。</param>
    private static DocumentObject BuildObject(ModelObject o, ImmutableArray<DocumentInstance> instances, bool defaultExtruderZero, bool threeMf, ref bool calibrationStripped)
    {
        var volumes = ImmutableArray.CreateBuilder<DocumentVolume>(o.Parts.Count);
        foreach (Part p in o.Parts)
        {
            double scale = p.Mesh.NmPerUnit / 1e6;
            Affine34 t = ToMm(Placement.Compose(p.ComponentChain()), scale, p.Mesh.TranslationInMm);
            (DocumentMesh mesh, ImmutableArray<string?> paint, int[] used) = Compact(p, scale);
            var cfg = new List<KeyValuePair<string, string>>();
            string? sourceFile = null;
            double? offsetX = null, offsetY = null, offsetZ = null;
            int sourceObject = -1, sourceVolume = -1;
            bool inches = false, meters = false;
            string? partGuid = null, assemblySource = null;
            foreach (KeyValuePair<string, string> kv in p.Settings)
            {
                if (kv.Key == "uuid")
                {
                    partGuid = kv.Value; // 零件 GUID〔Bambu Studio bbs_3mf.cpp：后到的胜〕
                }
                else if (kv.Key == "assembly_src_guid")
                {
                    assemblySource = kv.Value;
                }
                else if (kv.Key == "source_file")
                {
                    sourceFile = kv.Value;
                }
                else if (kv.Key == "source_object_id")
                {
                    sourceObject = Atoi(kv.Value); // 〔2.4.1 bbs_3mf.cpp：::atoi〕
                }
                else if (kv.Key == "source_volume_id")
                {
                    sourceVolume = Atoi(kv.Value);
                }
                else if (kv.Key == "source_in_inches")
                {
                    inches = kv.Value == "1";
                }
                else if (kv.Key == "source_in_meters")
                {
                    meters = kv.Value == "1";
                }
                else if (kv.Key is "source_offset_x" or "source_offset_y" or "source_offset_z")
                {
                    // 原版 ::atof：读不出为 0；同一键后出现的胜。
                    double value = ConfigNumber.TryParseDouble(kv.Value.Trim(), out double parsed) && double.IsFinite(parsed) ? parsed : 0;
                    if (kv.Key[^1] == 'x')
                    {
                        offsetX = value;
                    }
                    else if (kv.Key[^1] == 'y')
                    {
                        offsetY = value;
                    }
                    else
                    {
                        offsetZ = value;
                    }
                }
                else if (kv.Key == CalibrationKey)
                {
                    calibrationStripped = true; // 标定键不进会话，剥离要报出
                }
                else if (ModelSettingsKeys.IsOverride(kv.Key))
                {
                    cfg.Add(kv);
                }
            }

            ImmutableSortedDictionary<string, ImmutableArray<string?>> other = OtherPaint(p.Mesh, used);
            if (other.TryGetValue(PrusaColourKey, out ImmutableArray<string?> prusaColour))
            {
                // PrusaSlicer 的多色涂色并进 paint_color（该三角形没有 paint_color 时），写回时用 bbs 名〔Lix 3mf.cpp〕。
                paint = MergeColour(paint, prusaColour);
                other = other.Remove(PrusaColourKey);
            }

            MeshOffset sourceOffset = default;
            if (threeMf)
            {
                // Bambu 文字零件读入不居中，源偏移不设（add_volume(mesh, false) 不调 center_geometry_after_creation）〔Bambu 2.9.2.62 bbs_3mf.cpp:5803–5804，Model.cpp:1475–1486〕。
                (double cx, double cy, double cz) = BambuTextEdit.IsText(p.Emboss) ? (0, 0, 0) : ImportCentre(mesh.CoordinatesMm);
                sourceOffset = new MeshOffset(offsetX ?? cx, offsetY ?? cy, offsetZ ?? cz);
            }

            volumes.Add(new DocumentVolume(0, p.Name, VolumeType(p.Kind), mesh, t, DocumentState.Settings(cfg), paint)
            {
                OtherPaint = other,
                SourceFile = sourceFile,
                SourceOffset = sourceOffset,
                SourceObjectIndex = sourceObject,
                SourceVolumeIndex = sourceVolume,
                SourceInInches = inches,
                SourceInMeters = meters,
                Emboss = p.Emboss, // 浮雕元素原文与 SVG 条目透传
                PartGuid = string.IsNullOrEmpty(partGuid) ? null : partGuid,
                AssemblySource = string.IsNullOrEmpty(assemblySource) ? null : assemblySource,
            });
        }

        var objCfg = new List<KeyValuePair<string, string>>();
        ImmutableSortedDictionary<string, string> opaque = DocumentObject.NoOpaqueMetadata;
        foreach (KeyValuePair<string, string> kv in o.Settings)
        {
            if (kv.Key == CalibrationKey)
            {
                calibrationStripped = true;
            }
            else if (DocumentObject.IsOpaqueMetadataKey(kv.Key))
            {
                opaque = opaque.SetItem(kv.Key, kv.Value); // 白名单键原样透传，同一键后出现的胜
            }
            else if (ModelSettingsKeys.IsOverride(kv.Key))
            {
                objCfg.Add(kv);
            }
        }

        if (defaultExtruderZero)
        {
            int at = objCfg.FindLastIndex(kv => kv.Key == "extruder");
            if (at < 0 || ConfigNumber.TryParseDouble(objCfg[at].Value, out double ev) && ev == 0)
            {
                objCfg.RemoveAll(kv => kv.Key == "extruder");
                objCfg.Add(new("extruder", "0"));
            }
        }

        var profile = ImmutableArray.CreateBuilder<double>(o.LayerHeightProfile.Count);
        foreach (long nm in o.LayerHeightProfile)
        {
            profile.Add(nm / 1e6);
        }

        return new DocumentObject(0, o.Name, DocumentState.Settings(objCfg), profile.ToImmutable(), volumes.ToImmutable(), instances) { OpaqueMetadata = opaque };
    }

    private static DocumentVolumeType VolumeType(PartKind kind) => kind switch
    {
        PartKind.Modifier => DocumentVolumeType.ParameterModifier,
        PartKind.SupportBlocker => DocumentVolumeType.SupportBlocker,
        PartKind.SupportEnforcer => DocumentVolumeType.SupportEnforcer,
        PartKind.NegativeVolume => DocumentVolumeType.NegativeVolume,
        PartKind.PreciseSeamCenter => DocumentVolumeType.PreciseSeamCenter,
        PartKind.PreciseSeamLeft => DocumentVolumeType.PreciseSeamLeft,
        PartKind.PreciseSeamRight => DocumentVolumeType.PreciseSeamRight,
        PartKind.PreciseSeamEnforced => DocumentVolumeType.PreciseSeamEnforced,
        PartKind.PreciseSeamBlocked => DocumentVolumeType.PreciseSeamBlocked,
        PartKind.PreciseSeamNeutral => DocumentVolumeType.PreciseSeamNeutral,
        _ => DocumentVolumeType.ModelPart,
    };

    /// <summary>取部件用到的三角形，顶点重编号为只含本部件的顶点；坐标换成毫米。</summary>
    private const string PrusaColourKey = "mmu_segmentation";

    private static ImmutableArray<string?> MergeColour(ImmutableArray<string?> paint, ImmutableArray<string?> prusa)
    {
        var merged = new string?[prusa.Length];
        for (int t = 0; t < merged.Length; t++)
        {
            merged[t] = paint.Length == prusa.Length && paint[t] is not null ? paint[t] : prusa[t];
        }

        return [.. merged];
    }

    /// <summary>其余涂色按部件用到的三角形取出（次序同 <see cref="Compact"/>）。</summary>
    private static ImmutableSortedDictionary<string, ImmutableArray<string?>> OtherPaint(MeshSource src, int[] used)
    {
        ImmutableSortedDictionary<string, ImmutableArray<string?>>.Builder b = ImmutableSortedDictionary.CreateBuilder<string, ImmutableArray<string?>>(StringComparer.Ordinal);
        if (src.OtherPaint is not null)
        {
            foreach (KeyValuePair<string, string?[]> kv in src.OtherPaint)
            {
                var arr = new string?[used.Length];
                bool any = false;
                for (int t = 0; t < used.Length; t++)
                {
                    arr[t] = kv.Value[used[t]];
                    any |= arr[t] is not null;
                }

                if (any)
                {
                    b[kv.Key] = [.. arr];
                }
            }
        }

        return b.ToImmutable();
    }

    private static (DocumentMesh Mesh, ImmutableArray<string?> Paint, int[] Used) Compact(Part p, double scale)
    {
        MeshSource src = p.Mesh;
        int[] tris = p.Subset.IsAll ? AllTriangles(src.TriangleCount) : p.Subset.Resolve(src.TriangleCount);
        int[] order = FirstUseOrder(src.Triangles, tris, src.VertexCount, out int[] outTris);
        double[] coords = new double[order.Length * 3];
        for (int i = 0; i < order.Length; i++)
        {
            int v = order[i];
            coords[i * 3] = src.Coordinates[v * 3] * scale;
            coords[(i * 3) + 1] = src.Coordinates[(v * 3) + 1] * scale;
            coords[(i * 3) + 2] = src.Coordinates[(v * 3) + 2] * scale;
        }

        string?[]? paint = null;
        if (src.PaintColor is not null)
        {
            paint = new string?[tris.Length];
            for (int t = 0; t < tris.Length; t++)
            {
                paint[t] = src.PaintColor[tris[t]];
            }
        }

        return (new DocumentMesh(coords, outTris), paint is null ? [] : [.. paint], tris);
    }

    /// <summary>读入的顶点重编号（<see cref="Compact"/>）：按 <paramref name="selected"/> 中三角形与角点的次序，顶点首次用到时依次编号，未用到的去掉。返回新编号次序下的原顶点下标；
    /// <paramref name="outTris"/> 为重编号后的三角形。</summary>
    internal static int[] FirstUseOrder(int[] triangles, int[] selected, int vertexCount, out int[] outTris)
    {
        ArgumentNullException.ThrowIfNull(triangles);
        ArgumentNullException.ThrowIfNull(selected);
        int[] map = ArrayPool<int>.Shared.Rent(vertexCount);
        try
        {
            Array.Fill(map, -1, 0, vertexCount);
            var order = new List<int>();
            outTris = new int[selected.Length * 3];
            for (int t = 0; t < selected.Length; t++)
            {
                int tri = selected[t];
                for (int k = 0; k < 3; k++)
                {
                    int v = triangles[(tri * 3) + k];
                    if (map[v] < 0)
                    {
                        map[v] = order.Count;
                        order.Add(v);
                    }

                    outTris[(t * 3) + k] = map[v];
                }
            }

            return [.. order];
        }
        finally
        {
            ArrayPool<int>.Shared.Return(map);
        }
    }

    /// <summary>读入不动点：读入的两步对这个网格都是恒等——顶点编号已是 <see cref="FirstUseOrder"/> 的结果，且 <see cref="ImportCentre"/> 求出的中心恰为零。不要求坐标本身是单精度值。
    /// </summary>
    /// <param name="centre">读入会居中这个网格（Bambu 文字零件读入不居中，传 false 时只查顶点编号）。</param>
    internal static bool IsImportFixedPoint(DocumentMesh mesh, bool centre = true)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        int vertices = mesh.CoordinatesMm.Length / 3;
        int[] order = FirstUseOrder(mesh.Triangles, AllTriangles(mesh.Triangles.Length / 3), vertices, out _);
        if (order.Length != vertices)
        {
            return false;
        }

        for (int i = 0; i < order.Length; i++)
        {
            if (order[i] != i)
            {
                return false;
            }
        }

        return !centre || ImportCentre(mesh.CoordinatesMm) == (0, 0, 0);
    }

    /// <summary>归一到读入不动点：顶点按 <see cref="FirstUseOrder"/> 重编号，坐标取单精度值，每轴平移 (min + max) / 2（双精度精确）；平移后 <see cref="ImportCentre"/> 恰为零，再归一不变。
    /// 返回归一后的网格与平移量。</summary>
    /// <param name="centre">false：只重编号、取单精度，不平移（Bambu 文字零件，读入不居中）。</param>
    internal static (DocumentMesh Mesh, double X, double Y, double Z) NormalizeToFixedPoint(double[] coordinates, int[] triangles, bool centre = true)
    {
        ArgumentNullException.ThrowIfNull(coordinates);
        ArgumentNullException.ThrowIfNull(triangles);
        int[] order = FirstUseOrder(triangles, AllTriangles(triangles.Length / 3), coordinates.Length / 3, out int[] tris);
        double[] c = new double[order.Length * 3];
        for (int i = 0; i < order.Length; i++)
        {
            for (int axis = 0; axis < 3; axis++)
            {
                c[(i * 3) + axis] = (float)coordinates[(order[i] * 3) + axis];
            }
        }

        Span<double> shift = stackalloc double[3];
        for (int axis = 0; axis < 3; axis++)
        {
            double min = double.PositiveInfinity, max = double.NegativeInfinity;
            for (int i = axis; i < c.Length; i += 3)
            {
                min = Math.Min(min, c[i]);
                max = Math.Max(max, c[i]);
            }

            double t = c.Length == 0 || !centre ? 0 : (min + max) / 2;
            if (t != 0)
            {
                for (int i = axis; i < c.Length; i += 3)
                {
                    c[i] -= t;
                }
            }

            shift[axis] = t;
        }

        return (new DocumentMesh(c, tris), shift[0], shift[1], shift[2]);
    }

    private static int[] AllTriangles(int n)
    {
        int[] a = new int[n];
        for (int i = 0; i < n; i++)
        {
            a[i] = i;
        }

        return a;
    }

    /// <summary>只含几何的文件的摆放〔RC2 orca_bridge.cpp〕：STL / OBJ / DRC / SVG 每个对象先绕自身包围盒中心居中，再把各实例 XY 移到可打印区中心；3MF / AMF 按整组居中（保持对象间相对位置）。之后全部落床，
    /// 不做排布。</summary>
    internal static ImmutableArray<DocumentObject> PlaceGeometryOnly(ImmutableArray<DocumentObject> objects, SessionConfig config, bool meshFile)
    {
        if (objects.IsEmpty || PlateLayout.TryCreate(config, 1) is not { } layout)
        {
            return DropAll(objects);
        }

        double cx = (layout.BedMin.X + layout.BedMax.X) / 2;
        double cy = (layout.BedMin.Y + layout.BedMax.Y) / 2;
        var b = objects.ToBuilder();
        if (meshFile)
        {
            for (int i = 0; i < b.Count; i++)
            {
                DocumentObject o = CenterVolumeGeometry(b[i], recordOffset: true);
                if (ObjectBounds(o) is not { } ob)
                {
                    b[i] = o;
                    continue;
                }

                double ox = (ob.MinX + ob.MaxX) / 2, oy = (ob.MinY + ob.MaxY) / 2, oz = (ob.MinZ + ob.MaxZ) / 2;
                var vols = o.Volumes.ToBuilder();
                for (int v = 0; v < vols.Count; v++)
                {
                    Affine34 t = vols[v].Transform;
                    vols[v] = vols[v] with { Transform = t with { A03 = t.A03 - ox, A13 = t.A13 - oy, A23 = t.A23 - oz } };
                }

                var insts = o.Instances.ToBuilder();
                for (int k = 0; k < insts.Count; k++)
                {
                    // 对象已绕自身中心居中，实例平移的 XY 即对象中心所在；Z 由随后的落床决定。
                    insts[k] = insts[k] with { Transform = insts[k].Transform with { A03 = cx, A13 = cy } };
                }

                b[i] = o with { Volumes = vols.ToImmutable(), Instances = insts.ToImmutable() };
            }
        }
        else
        {
            double minX = double.PositiveInfinity, minY = double.PositiveInfinity, maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
            foreach (DocumentObject o in objects)
            {
                foreach (DocumentInstance inst in o.Instances)
                {
                    if (PlateLayout.WorldBounds(o, inst) is { } w)
                    {
                        minX = Math.Min(minX, w.MinX);
                        minY = Math.Min(minY, w.MinY);
                        maxX = Math.Max(maxX, w.MaxX);
                        maxY = Math.Max(maxY, w.MaxY);
                    }
                }
            }

            if (double.IsFinite(minX))
            {
                double dx = cx - ((minX + maxX) / 2), dy = cy - ((minY + maxY) / 2);
                for (int i = 0; i < b.Count; i++)
                {
                    b[i] = Translate(b[i], dx, dy, 0);
                }
            }
        }

        return DropAll(b.ToImmutable());
    }

    /// <summary>部件网格绕自身包围盒中心居中，部件变换补上同样的平移〔Lix <c>center_geometry_after_creation</c>〕。顶点按单精度减去单精度的中心，部件平移按双精度加中心；中心恰为零时不动，mesh
    /// 快照因此与原版同为居中后的顶点。</summary>
    /// <summary>没有名字的部件取对象名，同一对象里第二个起加 "_2"、"_3"……〔Lix bbs_3mf.cpp〕。</summary>
    internal static DocumentObject NameVolumes(DocumentObject o)
    {
        int renamed = 0;
        var vols = o.Volumes.ToBuilder();
        for (int v = 0; v < vols.Count; v++)
        {
            if (string.IsNullOrEmpty(vols[v].Name))
            {
                vols[v] = vols[v] with { Name = renamed > 0 ? o.Name + "_" + (renamed + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) : o.Name };
                renamed++;
            }
        }

        return renamed == 0 ? o : o with { Volumes = vols.ToImmutable() };
    }

    /// <summary>3MF 读入后的耗材号规整〔Lix bbs_3mf.cpp〕：对象 <c>extruder</c> 缺省、为 0 或大于最大耗材号时写 "0"；单部件对象去掉部件的 <c>extruder</c>；多部件时部件为 0 的去掉、大于最大耗材号的写
    /// "0"。</summary>
    internal static DocumentObject NormalizeExtruders(DocumentObject o, int maxFilament)
    {
        int own = SoleVolumeFilament.Number(o.Config);
        ImmutableSortedDictionary<string, string> cfg = own == 0 || own > maxFilament ? o.Config.SetItem("extruder", "0") : o.Config;

        // 单部件对象上部件自带的号：读入只删不挪（外来文件，同原版）；提交把它挪到对象上（SoleVolumeFilament.MoveToObject）。两处共用这一个判定与同一种整数读法。
        bool sole = SoleVolumeFilament.Applies(o);
        var vols = o.Volumes.ToBuilder();
        for (int v = 0; v < vols.Count; v++)
        {
            ImmutableSortedDictionary<string, string> vc = vols[v].Config;
            if (!vc.ContainsKey("extruder"))
            {
                continue;
            }

            int e = SoleVolumeFilament.Number(vc);
            vols[v] = vols[v] with { Config = sole || e == 0 ? vc.Remove("extruder") : e > maxFilament ? vc.SetItem("extruder", "0") : vc };
        }

        return o with { Config = cfg, Volumes = vols.ToImmutable() };
    }

    /// <summary>3MF 工程配置给出的最大耗材号〔Lix bbs_3mf.cpp〕：<c>filament_colour</c>（其次 <c>default_filament_colour</c>）的项数；都没有时依次取
    /// <c>filament_settings_id</c>、<c>filament_ids</c>、<c>nozzle_diameter</c> 的项数；有混色定义时加上启用的混色行。都没有为不限。</summary>
    /// <summary>原版 correct_bed_type〔RC2 orca_bridge.cpp〕：curr_bed_type 不是 "Default Plate"、也不在该机板型表中时，换成 default_bed_type 所指板型（须在表中），否则取表中第一种。
    /// 不用换时为 null。</summary>
    internal static CompatibilityChange? CorrectBedType(SessionConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (!config.TryGet("curr_bed_type", out string current) || current == "Default Plate")
        {
            return null;
        }

        string[] plates = SessionConfigValidation.PlatesOf(config.Map);
        if (Array.IndexOf(plates, current) >= 0 || plates.Length == 0)
        {
            return null;
        }

        string fallback = config.TryGet("default_bed_type", out string d) && d != "Default Plate" && Array.IndexOf(AllBedTypes, d) >= 0 ? d : string.Empty;
        if (Array.IndexOf(plates, fallback) < 0)
        {
            fallback = plates[0];
        }

        return new CompatibilityChange("curr_bed_type", current, fallback, "Replaced");
    }

    private static readonly string[] AllBedTypes =
        ["Cool Plate", "Engineering Plate", "High Temp Plate", "Textured PEI Plate", "Textured Cool Plate", "Supertack Plate", "Graphic Effect Plate"];

    /// <summary>源文件工程配置里的物理耗材数与各槽颜色（开关关时的读法）：<c>filament_colour</c> 的项数，没有时依次取 <c>default_filament_colour</c>、<c>filament_settings_id</c> /
    /// <c>filament_ids</c> / <c>nozzle_diameter</c> 的项数（颜色补 #FFFFFF）；都没有时为 0。同名键取最后一个。</summary>
    internal static int PhysicalFilaments(IReadOnlyList<KeyValuePair<string, string>>? config, out string[] colours)
    {
        colours = ConfigItems(config, "filament_colour");
        if (colours.Length == 0)
        {
            colours = ConfigItems(config, "default_filament_colour");
        }

        int physical = colours.Length;
        if (physical == 0)
        {
            foreach (string key in (ReadOnlySpan<string>)["filament_settings_id", "filament_ids", "nozzle_diameter"])
            {
                if (ConfigItems(config, key) is { Length: > 0 } found)
                {
                    physical = found.Length;
                    break;
                }
            }

            colours = [.. System.Linq.Enumerable.Repeat("#FFFFFF", physical)];
        }

        return physical;
    }

    /// <summary>工程配置（键值表，同名取最后一个）里一个向量键的各项；没有或读不出时为空。</summary>
    internal static string[] ConfigItems(IReadOnlyList<KeyValuePair<string, string>>? config, string key) =>
        LastValue(config, key) is { } t && NativeOptionCodec.TryGetItems(key, t, out string[] items) ? items : [];

    private static string? LastValue(IReadOnlyList<KeyValuePair<string, string>>? config, string key)
    {
        string? text = null;
        foreach (KeyValuePair<string, string> kv in config ?? [])
        {
            if (kv.Key == key)
            {
                text = kv.Value;
            }
        }

        return text;
    }

    /// <summary>
    /// 开关关时的定义串（D-MIX-002 第 9 节补 0.2）：定义串带自动行（第 4 个字段为 0）且物理料不少于 2 时，换成 <c>AutoGenerate(关)</c> + <c>LoadCustomEntries</c> 后的
    /// <c>SerializeCustomEntries</c>，同原版 GUI 读入工程后的同步〔Snapmaker Orca 2.4.1 Plater.cpp 7397–7427〕。没有自动行时原样返回。
    /// </summary>
    internal static List<KeyValuePair<string, string>> WithoutAutoMixRows(List<KeyValuePair<string, string>> config)
    {
        string? defs = LastValue(config, "mixed_filament_definitions");
        if (defs is null || !HasAutoRow(defs) || PhysicalFilaments(config, out string[] colours) < 2)
        {
            return config;
        }

        var manager = new Mixed.MixedFilamentManager();
        manager.AutoGenerate(colours, false);
        manager.LoadCustomEntries(defs, colours);
        string kept = manager.SerializeCustomEntries();
        var result = new List<KeyValuePair<string, string>>(config.Count);
        foreach (KeyValuePair<string, string> kv in config)
        {
            result.Add(kv.Key == "mixed_filament_definitions" ? new KeyValuePair<string, string>(kv.Key, kept) : kv);
        }

        return result;
    }

    /// <summary>定义串有一行的第 4 个逗号字段为 0（非自定义行；同 <see cref="SceneValidation.HasAutoMixRecipe"/> 的判法）。</summary>
    internal static bool HasAutoRow(string defs)
    {
        foreach (string row in defs.Trim('"').Split(';'))
        {
            string[] f = row.Split(',');
            if (f.Length >= 5 && f[3].Trim() == "0")
            {
                return true;
            }
        }

        return false;
    }

    internal static int MaxFilamentId(IReadOnlyList<KeyValuePair<string, string>>? config, bool autoGenerateGradients = false)
    {
        string? Get(string key) => LastValue(config, key);

        string[] Items(string key) => ConfigItems(config, key);

        int physical = PhysicalFilaments(config, out string[] colours);
        if (physical == 0)
        {
            return int.MaxValue;
        }

        // 开关开时物理耗材数与切片建表同源（filament_map 的项数），颜色按它截补（MixedFilamentSetup 同法）；
        // 开关关时照原版读入（颜色项数）。
        if (autoGenerateGradients && Items("filament_map") is { Length: > 0 } map && map.Length != physical)
        {
            physical = map.Length;
            colours = [.. System.Linq.Enumerable.Concat(System.Linq.Enumerable.Take(colours, physical), System.Linq.Enumerable.Repeat("#26A69A", Math.Max(0, physical - colours.Length)))];
        }

        // 原版次序 auto_generate → load_custom_entries〔Lix PrintApply.cpp〕；宿主开关开时定义串为空也有配对行。
        string defs = Get("mixed_filament_definitions") ?? string.Empty;
        if (physical >= 2 && (defs.Length > 0 || autoGenerateGradients))
        {
            var manager = new Mixed.MixedFilamentManager();
            manager.AutoGenerate(colours, autoGenerateGradients);
            manager.LoadCustomEntries(defs, colours);
            return manager.TotalFilaments(physical);
        }

        return physical;
    }

    /// <summary>单部件对象：部件的世界偏移与第一个实例的偏移不同（Eigen isApprox，相对精度 1e-12）时，各实例偏移改为（实例 × 部件）的偏移，部件偏移清零，部件的线性部分不变〔Lix bbs_3mf.cpp〕。</summary>
    internal static DocumentObject SingleVolumeOffsetToInstances(DocumentObject o)
    {
        if (o.Volumes.Length != 1 || o.Instances.Length == 0)
        {
            return o;
        }

        Affine34 vol = o.Volumes[0].Transform;
        Affine34 first = o.Instances[0].Transform;
        (double wx, double wy, double wz) = Offset(first, vol);
        double dx = wx - first.A03, dy = wy - first.A13, dz = wz - first.A23;
        double na = Math.Sqrt(wx * wx + wy * wy + wz * wz), nb = Math.Sqrt(first.A03 * first.A03 + first.A13 * first.A13 + first.A23 * first.A23);
        if (Math.Sqrt(dx * dx + dy * dy + dz * dz) <= 1e-12 * Math.Min(na, nb))
        {
            return o;
        }

        var insts = o.Instances.ToBuilder();
        for (int k = 0; k < insts.Count; k++)
        {
            Affine34 it = insts[k].Transform;
            (double x, double y, double z) = Offset(it, vol);
            insts[k] = insts[k] with { Transform = it with { A03 = x, A13 = y, A23 = z } };
        }

        return o with
        {
            Instances = insts.ToImmutable(),
            Volumes = [o.Volumes[0] with { Transform = vol with { A03 = 0, A13 = 0, A23 = 0 } }],
        };

        static (double X, double Y, double Z) Offset(Affine34 i, Affine34 v) =>
            (i.A00 * v.A03 + i.A01 * v.A13 + i.A02 * v.A23 + i.A03,
             i.A10 * v.A03 + i.A11 * v.A13 + i.A12 * v.A23 + i.A13,
             i.A20 * v.A03 + i.A21 * v.A13 + i.A22 * v.A23 + i.A23);
    }

    /// <summary>3MF 以外读入的对象：部件网格绕自身包围盒中心居中（位移记进源偏移），单部件对象的部件偏移移到实例上，世界位置不变。原版读入任何格式后部件网格都是居中的：
    /// load_files 对非 3MF / AMF 调 center_around_origin，add_volume 调 center_geometry_after_creation，AMF 读入器同样居中〔Snapmaker Orca 2.4.1 Plater.cpp 12419，
    /// Model.cpp 1344、1386、1812、2795，AMF.cpp 664–667〕。会话因此是写出的 3MF 重新读入的不动点：模型模式切片换入、撤销重读时部件局部坐标不变，应用按部件局部坐标发的
    /// 笔刷、填充才命中原处。3MF 由 <see cref="CollectObjects"/> 自己居中，不经这里。</summary>
    internal static void CentreVolumeMeshes(SourceFormat format, ImmutableArray<DocumentObject>.Builder objects)
    {
        if (format == SourceFormat.ThreeMf)
        {
            return;
        }

        for (int o = 0; o < objects.Count; o++)
        {
            objects[o] = SingleVolumeOffsetToInstances(CenterVolumeGeometry(objects[o], recordOffset: true));
        }
    }

    /// <param name="recordOffset">把居中位移加进部件的源偏移（网格格式；3MF 的源偏移在建对象时已定）。</param>
    /// <remarks>Bambu 文字零件（<see cref="BambuTextEdit.IsText"/>）不居中：网格在文字坐标系里，零件变换就是文字坐标系，重读后再编辑才不挪位
    /// 〔Bambu 2.9.2.62 bbs_3mf.cpp:5803–5804〕。</remarks>
    internal static DocumentObject CenterVolumeGeometry(DocumentObject o, bool recordOffset)
    {
        var vols = o.Volumes.ToBuilder();
        for (int v = 0; v < vols.Count; v++)
        {
            if (BambuTextEdit.IsText(vols[v].Emboss))
            {
                continue;
            }

            double[] c = vols[v].Mesh.CoordinatesMm;
            (double sx, double sy, double sz) = ImportCentre(c);
            if (sx == 0 && sy == 0 && sz == 0)
            {
                continue;
            }

            float fx = (float)sx, fy = (float)sy, fz = (float)sz;
            var moved = new double[c.Length];
            for (int i = 0; i < c.Length; i += 3)
            {
                moved[i] = (float)c[i] - fx;
                moved[i + 1] = (float)c[i + 1] - fy;
                moved[i + 2] = (float)c[i + 2] - fz;
            }

            vols[v] = vols[v] with
            {
                Mesh = new DocumentMesh(moved, vols[v].Mesh.Triangles),
                Transform = ShiftOffset(vols[v].Transform, sx, sy, sz),
                SourceOffset = recordOffset ? (vols[v].SourceOffset ?? default).Plus(new MeshOffset(sx, sy, sz)) : vols[v].SourceOffset,
            };
        }

        return o with { Volumes = vols.ToImmutable() };
    }

    /// <summary><see cref="CenterVolumeGeometry"/> 的中心（读入不动点判定共用）：顶点转单精度、取每轴 min 与 max，双精度求中点（原版 BoundingBoxf3(单精度角点).center()）。没有顶点时为零。
    /// </summary>
    internal static (double X, double Y, double Z) ImportCentre(double[] c)
    {
        ArgumentNullException.ThrowIfNull(c);
        if (c.Length == 0)
        {
            return (0, 0, 0);
        }

        float minX = float.PositiveInfinity, minY = float.PositiveInfinity, minZ = float.PositiveInfinity;
        float maxX = float.NegativeInfinity, maxY = float.NegativeInfinity, maxZ = float.NegativeInfinity;
        for (int i = 0; i < c.Length; i += 3)
        {
            float x = (float)c[i], y = (float)c[i + 1], z = (float)c[i + 2];
            minX = Math.Min(minX, x); maxX = Math.Max(maxX, x);
            minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
            minZ = Math.Min(minZ, z); maxZ = Math.Max(maxZ, z);
        }

        return (((double)minX + maxX) / 2, ((double)minY + maxY) / 2, ((double)minZ + maxZ) / 2);
    }

    /// <summary>网格平移 (sx, sy, sz) 后零件变换的补偿：原版 add_volume 时部件变换为单位阵，translate(shift) 加到偏移上；3MF 随后左乘组件变换，合起来即偏移加上组件线性部分乘 shift（网格格式的组件变换为单位阵，
    /// 同直接相加）。</summary>
    internal static Affine34 ShiftOffset(Affine34 t, double sx, double sy, double sz) => t with
    {
        A03 = t.A03 + (t.A00 * sx + t.A01 * sy + t.A02 * sz),
        A13 = t.A13 + (t.A10 * sx + t.A11 * sy + t.A12 * sz),
        A23 = t.A23 + (t.A20 * sx + t.A21 * sy + t.A22 * sz),
    };

    /// <summary>每个实例落床：世界最低点（只算模型部件）移到 Z = 0。</summary>
    internal static ImmutableArray<DocumentObject> DropAll(ImmutableArray<DocumentObject> objects)
    {
        var b = objects.ToBuilder();
        for (int i = 0; i < b.Count; i++)
        {
            DocumentObject o = b[i];
            var insts = o.Instances.ToBuilder();
            for (int k = 0; k < insts.Count; k++)
            {
                if (PlateLayout.WorldBounds(o, insts[k]) is { } w && w.MinZ != 0)
                {
                    Affine34 t = insts[k].Transform;
                    insts[k] = insts[k] with { Transform = t with { A23 = t.A23 - w.MinZ } };
                }
            }

            b[i] = o with { Instances = insts.ToImmutable() };
        }

        return b.ToImmutable();
    }

    internal static DocumentObject Translate(DocumentObject o, double dx, double dy, double dz)
    {
        var insts = o.Instances.ToBuilder();
        for (int k = 0; k < insts.Count; k++)
        {
            Affine34 t = insts[k].Transform;
            insts[k] = insts[k] with { Transform = t with { A03 = t.A03 + dx, A13 = t.A13 + dy, A23 = t.A23 + dz } };
        }

        return o with { Instances = insts.ToImmutable() };
    }

    /// <summary>对象坐标系（部件变换之后、实例变换之前）中模型部件的包围盒。</summary>
    private static (double MinX, double MinY, double MinZ, double MaxX, double MaxY, double MaxZ)? ObjectBounds(DocumentObject o)
    {
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity, minZ = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity, maxZ = double.NegativeInfinity;
        foreach (DocumentVolume v in o.Volumes)
        {
            if (v.Type != DocumentVolumeType.ModelPart)
            {
                continue;
            }

            double[] c = v.Mesh.CoordinatesMm;
            for (int i = 0; i < c.Length; i += 3)
            {
                (double x, double y, double z) = v.Transform.Apply(c[i], c[i + 1], c[i + 2]);
                minX = Math.Min(minX, x);
                minY = Math.Min(minY, y);
                minZ = Math.Min(minZ, z);
                maxX = Math.Max(maxX, x);
                maxY = Math.Max(maxY, y);
                maxZ = Math.Max(maxZ, z);
            }
        }

        return double.IsFinite(minX) ? (minX, minY, minZ, maxX, maxY, maxZ) : null;
    }

    /// <summary>按对象、部件、实例、贴花的顺序分配会话 ID。贴花的 Key 原样保留；清单 LastGood 里的零件 ID 按派生标记改成所标零件的新 ID，没有对应零件的为 0。
    /// <paramref name="numbers"/> 与 <paramref name="objects"/> 对得上时用它的 ID，计数越过它们（D-SES-001 第 10 节）；没有或对不上时全部换新。</summary>
    internal static ImmutableArray<DocumentObject> AssignIds(ImmutableArray<DocumentObject> objects, ref ulong nextId, DocumentNumbers? numbers = null)
    {
        ImmutableArray<ulong> known = numbers?.For(objects) ?? [];
        int taken = 0;
        ulong next = nextId;
        ulong NewId()
        {
            if (taken >= known.Length)
            {
                return next++;
            }

            ulong id = known[taken++];
            next = Math.Max(next, id + 1);
            return id;
        }

        var b = objects.ToBuilder();
        for (int i = 0; i < b.Count; i++)
        {
            DocumentObject o = b[i];
            ulong objectId = NewId();
            var vols = o.Volumes.ToBuilder();
            var derived = new Dictionary<DecalOrigin, ulong>();
            for (int v = 0; v < vols.Count; v++)
            {
                vols[v] = vols[v] with { Id = NewId() };
                if (vols[v].Derived is { } origin)
                {
                    derived.TryAdd(origin, vols[v].Id);
                }
            }

            var insts = o.Instances.ToBuilder();
            for (int k = 0; k < insts.Count; k++)
            {
                insts[k] = insts[k] with { Id = NewId() };
            }

            ImmutableArray<DocumentDecal> decals = o.Decals;
            if (!decals.IsDefaultOrEmpty)
            {
                var db = decals.ToBuilder();
                for (int k = 0; k < db.Count; k++)
                {
                    db[k] = db[k] with { Id = NewId() };
                }

                decals = db.ToImmutable();
            }

            DecalManifest? manifest = o.Manifest;
            if (manifest?.LastGood is { } last)
            {
                var parts = last.Parts.ToBuilder();
                for (int k = 0; k < parts.Count; k++)
                {
                    parts[k] = parts[k] with { VolumeId = derived.TryGetValue(new DecalOrigin(parts[k].DecalKey, parts[k].Seq), out ulong id) ? id : 0 };
                }

                // 着色宿主的条目：读入时按序号（part）换成该零件的新 ID；待确认（part 为 −1）记 0。
                var paint = last.Paint.ToBuilder();
                for (int k = 0; k < paint.Count; k++)
                {
                    int at = paint[k].Part;
                    paint[k] = paint[k] with { VolumeId = at >= 0 && at < vols.Count ? vols[at].Id : 0 };
                }

                manifest = manifest with { LastGood = last with { Parts = parts.ToImmutable(), Paint = paint.ToImmutable() } };
            }

            b[i] = o with { Id = objectId, Volumes = vols.ToImmutable(), Instances = insts.ToImmutable(), Decals = decals, Manifest = manifest };
        }

        nextId = next;
        return b.ToImmutable();
    }

    /// <summary>读入报告的贴花提示：包在写出后被其他程序改过（封印不等），贴花与零件脱钩。</summary>
    internal const string DecalSealNotice = "This file was changed in another program; its decals were detached from the parts. The original decal data is kept in the file.";

    /// <summary>读入报告的贴花提示：条目版本不认识或已损坏，原样保留。</summary>
    internal const string DecalUnreadableNotice = "Decal data in this file is from another version or is damaged; it is kept in the file unchanged.";

    /// <summary>
    /// 读源 3MF 的贴花条目并挂到 <paramref name="objects"/> 上（<paramref name="ordinals"/> 为各对象在包内的序号）。原位置条目先校验包封印：不等、版本不认识或损坏时整条目不挂载，以原字节进
    /// <paramref name="detached"/> 并记一条提示；
    /// 封印相等时逐对象挂载（不合的对象降为待确认）。不是 3MF 时什么都不做。条目或封印读不出时返回 ImportFailed（不得悄悄丢掉贴花数据），否则 null。
    /// </summary>
    internal static SessionOutcome? AttachDecals(Scene scene, IPackageSource source, ImmutableArray<DocumentObject>.Builder objects, List<int> ordinals,
        out ImmutableArray<DetachedDecalEntry> detached, out ImmutableArray<string> notices)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(objects);
        ArgumentNullException.ThrowIfNull(ordinals);
        detached = [];
        notices = [];
        if (scene.SourceFormat != SourceFormat.ThreeMf)
        {
            return null;
        }

        byte[]? main;
        List<byte[]> others;
        string? seal = null;
        try
        {
            (main, others) = DecalPersistence.ReadEntries(source);
            if (main is not null)
            {
                seal = DecalPersistence.PackageSeal(source);
            }
        }
        catch (Exception e) when (e is ImportException or IOException or InvalidDataException)
        {
            return SessionOutcome.Fail("ImportFailed", "Decal data could not be read");
        }

        var list = ImmutableArray.CreateBuilder<DetachedDecalEntry>();
        foreach (byte[] bytes in others)
        {
            list.Add(new DetachedDecalEntry(bytes, FromMainPath: false));
        }

        if (main is not null)
        {
            DecalPersistence.AttachResult result = DecalPersistence.TryAttach(main, seal!, objects, ordinals);
            if (result != DecalPersistence.AttachResult.Attached)
            {
                list.Add(new DetachedDecalEntry(main, FromMainPath: true));
                notices = [result == DecalPersistence.AttachResult.SealMismatch ? DecalSealNotice : DecalUnreadableNotice];
            }
        }

        detached = list.ToImmutable();
        return null;
    }

    /// <summary>读 3MF 的工程配置为 键 → 原版序列化文本（JSON 数组按选项类型拼成向量文本）；没有工程配置时 <paramref name="settings"/> 为 null。部件名按 ASCII 不区分大小写匹配、去 UTF-8 BOM；
    /// 有配置却读不出时返回 false。</summary>
    internal static bool TryReadProjectSettings(IPackageSource source, out List<KeyValuePair<string, string>>? settings)
    {
        settings = null;
        ZipEntry? entry = null;
        try
        {
            foreach (ZipEntry e in ZipDirectory.Read(source).Entries)
            {
                if (string.Equals(PartNames.FoldAscii(e.Name), ProjectSettingsEntryFolded, StringComparison.Ordinal))
                {
                    entry = e;
                }
            }

            if (entry is null)
            {
                return true;
            }

            using var s = new ZipEntryStream(source, entry, ZipLimits.Default, 0, false);
            ReadOnlyMemory<byte> bytes = s.ReadAllBytes();
            if (bytes.Span.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
            {
                bytes = bytes[3..];
            }

            settings = ParseSettingsJson(bytes);
            return settings is not null;
        }
        catch (Exception e) when (e is JsonException or ImportException or IOException or InvalidDataException)
        {
            return false;
        }
    }

    /// <summary>配置 JSON（工程配置、内嵌预设）读成键值：字符串照原文，数组按原版 load_from_json 拼成序列化写法；不是 JSON 对象时为 null，JSON 坏时抛 <see cref="JsonException"/>。</summary>
    internal static List<KeyValuePair<string, string>>? ParseSettingsJson(ReadOnlyMemory<byte> bytes)
    {
        using JsonDocument doc = JsonDocument.Parse(bytes);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var list = new List<KeyValuePair<string, string>>();
        foreach (JsonProperty p in doc.RootElement.EnumerateObject())
        {
            switch (p.Value.ValueKind)
            {
                case JsonValueKind.String:
                    list.Add(new(p.Name, p.Value.GetString()!));
                    break;
                case JsonValueKind.Array:
                    var items = new List<string>();
                    foreach (JsonElement x in p.Value.EnumerateArray())
                    {
                        items.Add(x.ValueKind == JsonValueKind.String ? x.GetString()! : x.GetRawText());
                    }

                    if (NativeOptionCodec.TryGetSpec(p.Name, out NativeOptionSpec spec) && !spec.IsVector && items.Count > 0 && items.TrueForAll(x => x == items[0]))
                    {
                        // 标量写成等值数组时折成一个值（同 ConfigJsonFormat 对工程配置的处理）。
                        list.Add(new(p.Name, items[0]));
                        break;
                    }

                    bool strings = LixDefaults.TryGet(p.Name, out LixDefaults.Entry? def) && def.Type == "coStrings";
                    list.Add(new(p.Name, strings ? ConfigTextCodec.EncodeStringVector(items) : string.Join(',', items)));
                    break;
                default:
                    list.Add(new(p.Name, p.Value.GetRawText()));
                    break;
            }
        }

        return list;
    }

    /// <summary>导入报告末尾加 <c>placedInput</c>（只在请求带 ownedPath 时出现）。</summary>
    public static string WithPlacedInput(string reportJson, bool placed)
    {
        ArgumentNullException.ThrowIfNull(reportJson);
        int end = reportJson.LastIndexOf('}');
        return string.Concat(reportJson.AsSpan(0, end), placed ? ",\"placedInput\":true}" : ",\"placedInput\":false}");
    }

    /// <summary>导入报告（应用形状，S-WRK-001）；<paramref name="extra"/> 在末尾写附加字段。</summary>
    internal static string ImportReportJson(long fileBytes, ImmutableArray<DocumentObject> objects, bool calibrationStripped, List<CompatibilityChange> changes,
        Action<Utf8JsonWriter>? extra = null, ImmutableArray<string> decalNotices = default)
    {
        long triangles = 0;
        foreach (DocumentObject o in objects)
        {
            foreach (DocumentVolume v in o.Volumes)
            {
                triangles += v.Mesh.TriangleCount;
            }
        }

        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            w.WriteNumber("fileBytes", fileBytes);
            w.WriteNumber("objectCount", objects.Length);
            w.WriteNumber("triangleCount", triangles);
            w.WriteBoolean("calibrationStripped", calibrationStripped);
            w.WriteStartArray("compatibilityChanges");
            foreach (CompatibilityChange c in changes)
            {
                w.WriteStartObject();
                w.WriteString("key", c.Key);
                WriteNullable(w, "oldValue", c.OldValue);
                WriteNullable(w, "newValue", c.NewValue);
                w.WriteString("kind", c.Kind);
                if (c.ObjectName is not null)
                {
                    w.WriteString("objectName", c.ObjectName);
                }

                if (c.PartName is not null)
                {
                    w.WriteString("partName", c.PartName);
                }

                if (c.Unsupported)
                {
                    w.WriteBoolean("unsupported", true); // 较新版本工程的兜底：不认识的键或读不出的值（D-CFG-015 3.2），只在为真时写
                    if (Config.NewerProjectSettings.IsSafetyRelated(c.Key))
                    {
                        w.WriteBoolean("safetyRelated", true); // 与温度、高度、换头、挤出量等有关，提示更醒目
                    }
                }

                w.WriteEndObject();
            }

            w.WriteEndArray();

            // 贴花条目脱钩的提示：只在有提示时写，其余报告不变。
            if (!decalNotices.IsDefaultOrEmpty)
            {
                w.WriteStartArray("decalNotices");
                foreach (string n in decalNotices)
                {
                    w.WriteStringValue(n);
                }

                w.WriteEndArray();
            }

            extra?.Invoke(w); // append 的附加字段
            w.WriteEndObject();
        }

        return System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteNullable(Utf8JsonWriter w, string name, string? value)
    {
        if (value is null)
        {
            w.WriteNull(name);
        }
        else
        {
            w.WriteString(name, value);
        }
    }
}
