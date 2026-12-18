using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.IO;
using SlicerNet.Core.Config;
using SlicerNet.Core.GCode;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Machine;
using SlicerNet.Core.Mdl;
using SlicerNet.Core.Mdl.Stl;
using SlicerNet.Core.Mdl.ThreeMf;
using SlicerNet.Core.Mdl.Zip;
using SlicerNet.Core.Mesh;
using SlicerNet.Core.Model;
using SlicerNet.Core.Numerics;
using SlicerNet.Core.Pipeline.Stages;
using SlicerNet.Core.Pipeline.Warnings;
using SlicerNet.Core.Slicing;
using SlicerNet.Core.ToolChange;
using ImportReport = SlicerNet.Core.Config.ImportReport;

namespace SlicerNet.Core.Pipeline;

/// <summary><c>SliceRequest.ConfigOutput</c> of the M4 backend: every field is required.</summary>
public sealed class M4ConfigOutput
{
    /// <summary>The effective configuration of the run: base layer, <c>--set</c>, plate layer (S-CLI-001 v0.8b 3.2.5a).</summary>
    public required ExpandedConfig Config { get; init; }

    /// <summary>The project-level configuration without the plate layer, for the G-code CONFIG_BLOCK: plate overrides do not enter
    /// the configuration block.</summary>
    public required ExpandedConfig ProjectConfig { get; init; }

    public OutputNameInputs? OutputName { get; init; }

    public required FilamentMap Filaments { get; init; }

    public required IPartFilaments PartFilaments { get; init; }

    public required SupportInputs Support { get; init; }

    public required ConfirmedDimensions Dimensions { get; init; }

    public required GcodeTaskInputs Task { get; init; }

    internal RegionConfigTable? RegionConfigs { get; init; }

    internal Mixed.MixedSlicing? Mixed { get; init; }

    internal Mixed.MixedSlotSetup? MixedSlots { get; init; }

    public Slicing.LayerToolChanges? ToolChanges { get; init; }

    public NativeStatus? NativeStatus { get; init; }

    public required PlateContext Plate { get; init; }
}

public sealed record ShrinkReport(double XyPercent, double ZPercent, bool Mismatch)
{
    public double XyFactor => 100.0 / XyPercent;

    public double ZFactor => 100.0 / ZPercent;
}

public enum M4ConfigBase
{
    ConfigFile,

    ProjectSettings,

    Presets,
}

public sealed class M4InputsResult
{
    private M4InputsResult(int exitCode, IReadOnlyList<(string Code, Messages.MessageText Message)> errors, PreparedScene? scene, M4ConfigOutput? config, IReadOnlyList<(string Code, Messages.MessageText Message)> diagnostics, ImportReport? configImport)
    {
        ExitCode = exitCode;
        Errors = errors;
        Scene = scene;
        Config = config;
        Diagnostics = diagnostics;
        ConfigImport = configImport;
        Warnings = exitCode == 0 ? ToWarnings(diagnostics) : [];
    }

    internal static WarningRecord[] ToWarnings(IReadOnlyList<(string Code, Messages.MessageText Message)> diagnostics)
    {
        var records = new List<WarningRecord>(diagnostics.Count);
        foreach ((string code, Messages.MessageText message) in diagnostics)
        {
            WarningCode? c = code switch
            {
                M4Inputs.NoKeysCode => CliWarnings.NoKeys,
                "W-CFG-ASSUMED" => ConfigWarnings.Assumed,
                "W-CFG-UNPARSED" => ConfigWarnings.Unparsed,
                KeyCatalog.WarningCode => ConfigWarnings.NotApplied,
                _ => null,
            };
            if (c is not null)
            {
                long key = c.IsCliEmitted ? 0 : Pipeline.UnitKey.StageLevel(StageIds.ConfigCompose);
                records.Add(WarningRecord.Of(c, key, records.Count, default, null, message));
            }
        }

        return [.. records];
    }

    public bool IsOk => ExitCode == 0;

    public int ExitCode { get; }

    /// <summary>Error records for report.json <c>errors</c> (empty on success).</summary>
    public IReadOnlyList<(string Code, Messages.MessageText Message)> Errors { get; }

    public PreparedScene? Scene { get; }

    public M4ConfigOutput? Config { get; }

    public IReadOnlyList<WarningRecord> Warnings { get; } = [];

    /// <summary>CLI / configuration diagnostics: <c>W-CLI-001</c>, W-CFG-ASSUMED / W-CFG-UNPARSED records and the information code
    /// I-CFG-UNUSED-INVALID (never a warning record). Present on success and on failure.</summary>
    public IReadOnlyList<(string Code, Messages.MessageText Message)> Diagnostics { get; }

    public ImportReport? ConfigImport { get; }

    /// <summary>本次运行的 ObjectIndex k → 报给调用方的物体序号：照原版切片上下文的场景摘要〔RC2 Orca.Contracts WorkerProtocol.cs
    /// WithObjectIndices〕——不限盘时为所选盘内、去物体之前的序号，限盘时为整个场景的序号。只在成功时有值。由 <see cref="TableProjects"/>、<see cref="FinalProjects"/>
    /// 求出，不另存。</summary>
    public IReadOnlyList<int> ProjectObjects => projectObjects ??= [.. FinalProjects.Select(DimensionCalibrationPlanner.TableIndexOrSelf(TableProjects))];

    private int[]? projectObjects;

    public Mdl.ImportReport? ModelImport { get; private init; }

    public int? ObjectCount { get; private init; }

    /// <summary>Triangles of all parts in the imported 3MF (all plates; <c>import.triangleCount</c>); null when not imported.</summary>
    public long? TriangleCount { get; private init; }

    internal M4InputsResult WithModelImport(Mdl.Scene? imported) =>
        new(ExitCode, Errors, Scene, Config, Diagnostics, ConfigImport)
        {
            ModelImport = imported?.Report,
            ObjectCount = imported?.Objects.Count,
            TriangleCount = imported is null ? null : TrianglesOf(imported),
            SafetyReasons = SafetyReasons,
            ShrinkKept = ShrinkKept,
            DimCalPlan = DimCalPlan,
            DimCalFacts = DimCalFacts,
            DimCalInternalMismatch = DimCalInternalMismatch,
            TableProjects = TableProjects,
            FinalProjects = FinalProjects,
        };

    internal M4InputsResult WithDimCal(DimensionCalibrationPlan? plan) =>
        new(ExitCode, Errors, Scene, Config, Diagnostics, ConfigImport)
        {
            ModelImport = ModelImport,
            ObjectCount = ObjectCount,
            TriangleCount = TriangleCount,
            SafetyReasons = SafetyReasons,
            ShrinkKept = ShrinkKept,
            DimCalPlan = plan,
            DimCalFacts = DimCalFacts,
            DimCalInternalMismatch = DimCalInternalMismatch,
            TableProjects = TableProjects,
            FinalProjects = FinalProjects,
        };

    internal static M4InputsResult FailDimCal(string detail, IReadOnlyList<(string, Messages.MessageText)> diagnostics, ImportReport? configImport) =>
        new(70, [("E-INTERNAL", Messages.MessageTable.Text("E-INTERNAL.detail", ("detail", "dimension calibration: " + detail)))], null, null, diagnostics, configImport)
        {
            DimCalInternalMismatch = true,
        };

    /// <summary>尺寸校准计划（带表且第一遍成功时；第二遍成功后附上第一遍的计划）；没带表为 null。</summary>
    internal DimensionCalibrationPlan? DimCalPlan { get; private init; }

    internal string? DimCalFacts { get; private init; }

    /// <summary>见 <see cref="FailDimCal"/>。</summary>
    internal bool DimCalInternalMismatch { get; private init; }

    /// <summary>表的序号空间（同 <c>objectConfigs</c>）→ 工程物体号；限盘时为整个场景的恒等表。成功时总有值。</summary>
    public IReadOnlyList<int> TableProjects { get; private init; } = [];

    /// <summary>最终场景各物体的工程物体号（导入场景序号；越床筛选、去物体之后）。成功时总有值。</summary>
    public IReadOnlyList<int> FinalProjects { get; private init; } = [];

    public DimensionCalibrationReport? DimensionCalibration => DimCalPlan?.Report;

    public bool DimensionCalibrationProvenUnchanged => DimCalPlan is { ChangesNothing: true };

    /// <summary>尺寸校准路径自身内部不一致（兜底原因 <c>internal-mismatch</c>）。</summary>
    public bool DimensionCalibrationInternalMismatch => DimCalInternalMismatch;

    private static long TrianglesOf(Mdl.Scene scene)
    {
        long n = 0;
        foreach (ModelObject o in scene.Objects)
        {
            foreach (Mdl.Part p in o.Parts)
            {
                n += p.TriangleCount;
            }
        }

        return n;
    }

    internal static M4InputsResult Fail(int exitCode, IReadOnlyList<(string, Messages.MessageText)> errors, IReadOnlyList<(string, Messages.MessageText)> diagnostics, ImportReport? configImport = null) =>
        new(exitCode, errors, null, null, diagnostics, configImport);

    /// <summary>P1 早退的 <c>E-SAFETY-REJECT</c>：<paramref name="safety"/> 为全部命中的静态 R2 原因（登记次序），主原因取第一条，全部列入 <c>support.reasons</c>。</summary>
    internal static M4InputsResult FailSafety(IReadOnlyList<(string, Messages.MessageText)> errors, IReadOnlyList<SupportReason> safety, IReadOnlyList<(string, Messages.MessageText)> diagnostics, ImportReport? configImport) =>
        new(3, errors, null, null, diagnostics, configImport) { SafetyReasons = safety };

    public IReadOnlyList<SupportReason> SafetyReasons { get; private init; } = [];

    internal static M4InputsResult Ok(PreparedScene scene, M4ConfigOutput config, IReadOnlyList<(string, Messages.MessageText)> diagnostics, ImportReport configImport, IReadOnlyList<int> projectObjects,
        IReadOnlyList<(int Object, int Instance)> shrinkKept, IReadOnlyList<int>? tableProjects = null, DimensionCalibrationPlan? dimCalPlan = null, string? dimCalFacts = null) =>
        new(0, [], scene, config, diagnostics, configImport)
        {
            ShrinkKept = shrinkKept, TableProjects = tableProjects ?? [], FinalProjects = [.. projectObjects],
            DimCalPlan = dimCalPlan, DimCalFacts = dimCalFacts,
        };

    internal IReadOnlyList<(int Object, int Instance)> ShrinkKept { get; private init; } = [];

    public ShrinkReport? Shrinkage => Config?.Support is { } s ? new ShrinkReport(
        s.ShrinkApplied?.XyPercent ?? 100, s.ShrinkApplied?.ZPercent ?? 100, s.ShrinkDecided is { Mismatch: true }) : null;
}

/// <summary>P0/P1 input adapter of the M4 backend: 3MF import, plate selection, then the configuration layers (<c>--config</c>
/// or project settings, <c>--set</c>). Configuration-level unsupported reasons do not end the run here; they go to
/// <see cref="SupportInputs.ConfigReasons"/> for P2.</summary>
public static class M4Inputs
{
    public const string ProjectSettingsEntry = "Metadata/project_settings.config";

    public const string NoKeysCode = "W-CLI-001";

    /// <summary>Error code of a configuration that cannot give the filament map / head count.</summary>
    public const string FilamentMapCode = "E-SUP-CONFIG";

    private const string ProjectScope = "project";

    private static readonly string[] CliForcedOffKeys = ["enable_filament_dynamic_map", "has_filament_switcher"];
    private const string ExtruderKey = "extruder";
    private const string ConfigReasonCode = "CONFIG_UNSUPPORTED";
    private const string PartExtruderCode = "PART_EXTRUDER_INVALID";

    public const string CalibrationFileCode = "CALIBRATION_FILE_UNSUPPORTED";

    /// <summary>出厂表的收表判定（<see cref="MachineCalibration.Check"/>）：可收时 null；否则 <c>CALIBRATION_FILE_UNSUPPORTED</c> 的原因行（键名
    /// <c>--machine-calibration</c>，值为第一个不合的字段，读不出 JSON 时为 <c>calibrationBase</c>）。</summary>
    public static SupportReason? CalibrationFileReason(byte[] machineCalibration, EffectiveConfig effective)
    {
        ArgumentNullException.ThrowIfNull(machineCalibration);
        ArgumentNullException.ThrowIfNull(effective);
        System.Text.Json.JsonDocument doc;
        try
        {
            doc = System.Text.Json.JsonDocument.Parse(machineCalibration);
        }
        catch (System.Text.Json.JsonException)
        {
            return SupportReason.Of("config", "--machine-calibration", "calibrationBase", CalibrationFileCode);
        }

        using (doc)
        {
            (string Field, string Message)? refused = MachineCalibration.Check(doc.RootElement, k => effective.Get(k)?.LineText());
            return refused is { } r ? SupportReason.Of("config", "--machine-calibration", r.Field, CalibrationFileCode) : null;
        }
    }

    public const string MaterialsCode = "E-TCO-MATERIALS";

    /// <summary>materials 块按作业输入配置核对（<see cref="Machine.CalibrationMaterials.Parse"/>）：输入配置为生效配置叠在原版全部缺省上（同原版新 context
    /// 写入配置，求指纹的同一份）；表读不成 JSON 或没有块时 null。</summary>
    internal static Messages.MessageText? MaterialsError(byte[] machineCalibration, EffectiveConfig effective)
    {
        System.Text.Json.JsonDocument doc;
        try
        {
            doc = System.Text.Json.JsonDocument.Parse(machineCalibration);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object || !Machine.CalibrationMaterials.HasBlock(doc.RootElement))
            {
                return null;
            }

            try
            {
                Machine.CalibrationMaterials.Parse(doc.RootElement, InputConfigOf(effective));
                return null;
            }
            catch (Machine.CalibrationMaterialsException e)
            {
                return e.Text;
            }
        }
    }

    internal static Session.SessionConfig InputConfigOf(EffectiveConfig effective)
    {
        var raw = new List<KeyValuePair<string, string>>();
        foreach (EffectiveValue v in effective.Values)
        {
            if (!v.IsUnparsed && !v.HasMissingSlots)
            {
                raw.Add(new KeyValuePair<string, string>(v.Key, v.LineText()));
            }
        }

        return Session.SessionConfig.FromFileConfig(raw, [], out _);
    }

    /// <summary>测试装配专用：为真时只给工程配置的路径不做按系统预设改写，不判 <c>PROJECT_PRESET_LOAD</c>。生产代码从不设置。</summary>
    internal static bool TestProjectSettingsVerbatim { get; set; }

    /// <summary>Runs P0/P1 for one CLI invocation. <paramref name="configBase"/> states the base layer explicitly (a presets
    /// failure is exit code 5 and never replaced by the project configuration); <paramref name="configFile"/> is given exactly for
    /// <see cref="M4ConfigBase.ConfigFile"/>, <paramref name="presets"/> exactly for <see cref="M4ConfigBase.Presets"/>.
    /// <paramref name="machineCalibration"/> is the bytes of a given <c>--machine-calibration</c> file;
    /// <paramref name="projectSystemPresets"/> is the <c>--preset-root</c> tree, only for
    /// <see cref="M4ConfigBase.ProjectSettings"/>; <paramref name="objectConfigs"/> is applied in order to the plate-selected
    /// scene.</summary>
    public static M4InputsResult Prepare(
        byte[] model,
        string modelFileName,
        M4ConfigBase configBase,
        byte[]? configFile,
        IReadOnlyList<KeyValuePair<string, string>> overrides,
        int plate,
        GcodeTaskInputs task,
        RunOptions runOptions,
        ConfirmedDimensions dimensions,
        byte[]? machineCalibration = null,
        PresetRequest? presets = null,
        IReadOnlyList<PresetSource>? projectSystemPresets = null,
        int? restrictPlate = null,
        IReadOnlyList<ObjectConfigEdit>? objectConfigs = null,
        bool sessionOwnedInput = false,
        Arrange.MeshArrangeOptions? meshArrange = null,
        bool clampTower = true,
        bool avoidTower = false,
        ToolChange.TowerRelocation? towerRelocation = null,
        DimensionCalibrationTable? dimensionCalibration = null,
        bool importSpaceIndices = false,
        bool? fitTower = null,
        bool appSlice = false)
    {
        DimCalPass? firstDimCal = dimensionCalibration is null ? null : new DimCalPass(dimensionCalibration, null);
        M4InputsResult r = PrepareCore(model, modelFileName, configBase, configFile, overrides, plate, task, runOptions, dimensions, machineCalibration, presets, projectSystemPresets, null, out Mdl.Scene? imported, restrictPlate, objectConfigs, sessionOwnedInput, meshArrange, clampTower, avoidTower, towerRelocation, null, firstDimCal, importSpaceIndices, fitTower, appSlice);

        // 尺寸校准：表可用且第一遍求出了计划时，第二遍沿用这份计划注入物体级三项、取它的整板判定（非 100% 时同时缩放），只重算事实部分比较。
        if (r.DimCalPlan is { Report.Table: DimensionCalibrationReport.Used } plan)
        {
            ShrinkCompensation.Decision d = plan.Decided;
            bool scale = d is { ProblemKey: null, Mismatch: false, IsIdentity: false };
            if (scale || plan.HasWrites)
            {
                ShrinkPass? scaled = scale ? new ShrinkPass(d, UnscaledHeights(r.Scene!)) : null;
                M4InputsResult second = PrepareCore(model, modelFileName, configBase, configFile, overrides, plate, task, runOptions, dimensions, machineCalibration, presets, projectSystemPresets, null, out imported, restrictPlate, objectConfigs, sessionOwnedInput, meshArrange, clampTower, avoidTower, towerRelocation, scaled, new DimCalPass(dimensionCalibration!, plan), importSpaceIndices, fitTower, appSlice);

                // 失败结局只在能证明表没改变作业时附上计划（CLI 据此不重切）。
                DimensionCalibrationPlan? proof = plan.ChangesNothing ? plan : null;
                r = !second.IsOk ? (second.DimCalInternalMismatch ? second : second.WithDimCal(proof))
                    : !second.ShrinkKept.SequenceEqual(r.ShrinkKept) ? M4InputsResult.Fail(5, [("E-SLC-SHRINK-OUTSIDE", Messages.MessageTable.Text("E-SLC-SHRINK-OUTSIDE"))], r.Diagnostics, r.ConfigImport).WithDimCal(proof)
                    : !string.Equals(second.DimCalFacts, plan.Facts, StringComparison.Ordinal) ? M4InputsResult.FailDimCal("facts differ in the second pass of P0/P1", r.Diagnostics, r.ConfigImport)
                    : second.WithDimCal(plan);
            }

            return r.WithModelImport(imported);
        }

        DimensionCalibrationPlan? invalidPlan = r.DimCalPlan;

        // 收缩补偿：U_all 要到 P1 末尾才定，而缩放须在越床筛选与 P0 放置之前。第一遍判定为施加且不为 100% 时按该值缩放重做一遍；
        // 第一遍失败直接返回（不缩放）。第二遍越床筛选后保留的实例（按筛选前的原始物体号、实例号）与第一遍不同时拒切 E-SLC-SHRINK-OUTSIDE，不做第三遍。
        if (r.IsOk && r.Config!.Support.ShrinkDecided is { ProblemKey: null, Mismatch: false, IsIdentity: false } shrink)
        {
            var pass = new ShrinkPass(shrink, UnscaledHeights(r.Scene!));
            M4InputsResult second = PrepareCore(model, modelFileName, configBase, configFile, overrides, plate, task, runOptions, dimensions, machineCalibration, presets, projectSystemPresets, null, out imported, restrictPlate, objectConfigs, sessionOwnedInput, meshArrange, clampTower, avoidTower, towerRelocation, pass, null, importSpaceIndices, fitTower, appSlice);
            r = !second.IsOk ? second
                : !second.ShrinkKept.SequenceEqual(r.ShrinkKept) ? M4InputsResult.Fail(5, [("E-SLC-SHRINK-OUTSIDE", Messages.MessageTable.Text("E-SLC-SHRINK-OUTSIDE"))], r.Diagnostics, r.ConfigImport)
                : second.Config!.Support.ShrinkDecided != shrink
                    ? M4InputsResult.Fail(70, [("E-INTERNAL", Messages.MessageTable.Text("E-INTERNAL.detail", ("detail", "shrinkage compensation decided differently in the scaled pass of P0/P1")))], r.Diagnostics, r.ConfigImport)
                : second;
        }

        // 表作废（第一遍判出）：作业与不带表相同，回报 table-invalid。
        return (invalidPlan is null ? r : r.WithDimCal(invalidPlan)).WithModelImport(imported);
    }

    internal static readonly System.Threading.AsyncLocal<Action?> DimCalPlanFault = new();

    internal static readonly System.Threading.AsyncLocal<bool> DimCalFactsFault = new();

    internal sealed record DimCalPass(DimensionCalibrationTable Table, DimensionCalibrationPlan? Inject);

    internal sealed record ShrinkPass(ShrinkCompensation.Decision Applied, long?[][] UnscaledHeightsNm);

    /// <summary>第一遍各实例的规划高度（<see cref="ObjectInstanceInfo.PlanHeightNm"/>，原版 <c>object_print_z_uncompensated_max</c> 的物体原高）。</summary>
    private static long?[][] UnscaledHeights(PreparedScene scene)
    {
        ReadOnlySpan<ObjectInfo> objects = scene.Objects.Objects;
        var heights = new long?[objects.Length][];
        for (int o = 0; o < objects.Length; o++)
        {
            ReadOnlySpan<ObjectInstanceInfo> instances = objects[o].Instances;
            heights[o] = new long?[instances.Length];
            for (int i = 0; i < instances.Length; i++)
            {
                heights[o][i] = instances[i].PlanHeightNm;
            }
        }

        return heights;
    }

    internal static M4InputsResult Prepare(
        byte[] model,
        string modelFileName,
        M4ConfigBase configBase,
        byte[]? configFile,
        IReadOnlyList<KeyValuePair<string, string>> overrides,
        int plate,
        GcodeTaskInputs task,
        RunOptions runOptions,
        ConfirmedDimensions dimensions,
        byte[]? machineCalibration,
        Action? afterConfigFault)
    {
        M4InputsResult r = PrepareCore(model, modelFileName, configBase, configFile, overrides, plate, task, runOptions, dimensions, machineCalibration, null, null, afterConfigFault, out Mdl.Scene? imported, null);
        return r.WithModelImport(imported);
    }

    private static M4InputsResult PrepareCore(
        byte[] model,
        string modelFileName,
        M4ConfigBase configBase,
        byte[]? configFile,
        IReadOnlyList<KeyValuePair<string, string>> overrides,
        int plate,
        GcodeTaskInputs task,
        RunOptions runOptions,
        ConfirmedDimensions dimensions,
        byte[]? machineCalibration,
        PresetRequest? presets,
        IReadOnlyList<PresetSource>? projectSystemPresets,
        Action? afterConfigFault,
        out Mdl.Scene? importedScene,
        int? restrictPlate,
        IReadOnlyList<ObjectConfigEdit>? objectConfigs = null,
        bool sessionOwnedInput = false,
        Arrange.MeshArrangeOptions? meshArrange = null,
        bool clampTower = true,
        bool avoidTower = false,
        ToolChange.TowerRelocation? towerRelocation = null,
        ShrinkPass? shrink = null,
        DimCalPass? dimcal = null,
        bool importSpaceIndices = false,
        bool? fitTower = null,
        bool appSlice = false)
    {
        importedScene = null;
        meshArrange ??= Arrange.MeshArrangeOptions.Default;
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(modelFileName);
        ArgumentNullException.ThrowIfNull(overrides);
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(runOptions);
        if ((configBase == M4ConfigBase.Presets) != (presets is not null))
        {
            throw new ArgumentException("presets must be given exactly when configBase is Presets", nameof(presets));
        }

        if ((configBase == M4ConfigBase.ConfigFile) != (configFile is not null))
        {
            throw new ArgumentException("configFile must be given exactly when configBase is ConfigFile", nameof(configFile));
        }

        if (projectSystemPresets is not null && configBase != M4ConfigBase.ProjectSettings)
        {
            throw new ArgumentException("projectSystemPresets is given only when configBase is ProjectSettings", nameof(projectSystemPresets));
        }

        ArgumentNullException.ThrowIfNull(dimensions);
        var diagnostics = new List<(string, Messages.MessageText)>();

        // 读入可取消（作业或切片前检查被取消时不读完整个包再停）；未取消时读入不变。
        IPackageSource source = runOptions.Cancellation.CanBeCanceled ? new CancellableSource(new MemorySource(model), runOptions.Cancellation) : new MemorySource(model);
        Scene? imported = ModelImporter.TryImport(source, modelFileName, out ImportError? importError);
        if (imported is null)
        {
            return M4InputsResult.Fail(ExitCode4, [(importError!.Code, importError.Text)], diagnostics);
        }

        importedScene = imported;

        // STL / OBJ / AMF 没有工程包，不读 zip（压缩 AMF 同样没有工程配置）：配置只能来自 --config（或 --printer）。分支按特征标志，不按扩展名。
        bool meshFile = imported.Features.MeshFileInput;

        if (!meshFile && meshArrange.Arrange == 1)
        {
            return M4InputsResult.Fail(2, [("E-CLI-USAGE", Messages.MessageTable.Text("E-CLI-USAGE.arrange"))], diagnostics);
        }

        ZipEntry? projectEntry = null;
        if (!meshFile)
        {
            ZipDirectory dir = ZipDirectory.Read(source);
            foreach (ZipEntry e in dir.Entries)
            {
                if (string.Equals(e.Name, ProjectSettingsEntry, StringComparison.Ordinal))
                {
                    projectEntry = e;
                }
            }
        }

        ConfigDocument? baseDoc;
        ConfigDocument? projectDoc = null; // 3MF 工程配置原文（盘原点的"旧床"）；给了 --config 时到选盘处按需再读
        bool projectDocRead = false;
        string? projectSchemaVersion = null; // 只给工程配置时工程配置的 project_schema_version，配置块照写（原版的配置键）
        (string Value, string What)? projectPresetLoad = null; // 按系统预设改写做不了时的 R1（PROJECT_PRESET_LOAD）
        if (configFile is not null)
        {
            baseDoc = ReadConfigFile(configFile, out List<(string, Messages.MessageText)> errors, diagnostics);
            if (baseDoc is null)
            {
                return M4InputsResult.Fail(ExitCode4, errors, diagnostics);
            }
        }
        else if (presets is not null)
        {
            // 照原版命令行，3MF 工程配置为底、预设逐键叠上；组合失败为前置条件不满足（5）。
            ConfigDocument? project = null;
            if (projectEntry is not null)
            {
                ConfigReadResult r = ConfigJsonFormat.Read(ReadEntry(source, projectEntry), JsonDocumentKind.Project, ParseMode.Import, ProjectScope);
                AddConfigWarnings(r.Diagnostics, diagnostics);
                if (r.Document is null || r.Diagnostics.HasErrors)
                {
                    return M4InputsResult.Fail(ExitCode4, ErrorsOf(r.Diagnostics), diagnostics);
                }

                // Snapmaker Orca 2.4 工程先改写成本版的列与冲刷表（D-CFG-014，照 Lix 命令行读入后即改写）；盘原点的"旧床"仍取原文。
                project = Snapmaker24Project.Normalize(r.Document);
                projectDoc = r.Document;
                projectDocRead = true;
                if (r.Document.GetMeta(ConfigTables.ProjectSchemaVersion) is { } schema)
                {
                    string schemaText = ConfigTables.ProjectSchemaVersionText(schema).Trim();
                    projectSchemaVersion = ConfigNumber.TryParseInt(schemaText, out int schemaInt) ? schemaInt.ToString(CultureInfo.InvariantCulture) : schemaText;
                }
            }

            var cd = new ConfigDiagnostics();
            var errors = new List<(string, Messages.MessageText)>();
            ConfigDocument? combined = PresetComposition.Compose(presets, project, cd, errors);
            AddConfigWarnings(cd, diagnostics);
            if (combined is null)
            {
                return M4InputsResult.Fail(5, errors, diagnostics);
            }

            baseDoc = combined;
        }
        else
        {
            if (projectEntry is null)
            {
                // neither --config nor a project configuration is a usage error (the CLI checks first).
                return M4InputsResult.Fail(2, [("E-CLI-USAGE", Messages.MessageTable.Text("E-CLI-USAGE.no_project_settings", ("entry", ProjectSettingsEntry)))], diagnostics);
            }

            byte[] bytes = ReadEntry(source, projectEntry);
            ConfigReadResult r = ConfigJsonFormat.Read(bytes, JsonDocumentKind.Project, ParseMode.Import, ProjectScope);
            AddConfigWarnings(r.Diagnostics, diagnostics);
            if (r.Document is null || r.Diagnostics.HasErrors)
            {
                return M4InputsResult.Fail(ExitCode4, ErrorsOf(r.Diagnostics), diagnostics);
            }

            // Snapmaker Orca 2.4 工程先改写（D-CFG-014）；盘原点的"旧床"仍取原文。
            baseDoc = Snapmaker24Project.Normalize(r.Document);
            projectDoc = r.Document;
            projectDocRead = true;
            if (r.Document.GetMeta(ConfigTables.ProjectSchemaVersion) is { } schema)
            {
                string schemaText = ConfigTables.ProjectSchemaVersionText(schema).Trim();
                projectSchemaVersion = ConfigNumber.TryParseInt(schemaText, out int schemaInt) ? schemaInt.ToString(CultureInfo.InvariantCulture) : schemaText;
            }

            // 本家 3MF 只给工程配置时，原版 CLI 按系统预设改写打印机、工艺两类（published 工程不带标签，原版按无标签处理，不改写）。
            // 资源树取自 --preset-root；没给或结构异常时本引擎做不了原版的读法，判 R1 回退。盘原点的"旧床"仍取工程原文：原版在改写之前记下旧床〔Lix：Snapmaker_Orca.cpp〕。
            if (!TestProjectSettingsVerbatim && PlateOrigin.IsHomeProject(imported.GeneratorApplication, imported.GeneratorOrcaSlicer, out _))
            {
                if (projectSystemPresets is null)
                {
                    projectPresetLoad = ("preset_root_missing", "the original rewrites the project configuration from its system presets; give --preset-root");
                }
                else
                {
                    var cd = new ConfigDiagnostics();
                    ProjectPresetLoad.Outcome o = ProjectPresetLoad.Apply(baseDoc, PresetResolver.Resolve(projectSystemPresets), cd);
                    AddConfigWarnings(cd, diagnostics);
                    if (o.Structure is { } structure)
                    {
                        projectPresetLoad = ("structure:" + structure, "the original's reading of this project configuration is not covered: " + o.Detail);
                    }
                    else
                    {
                        baseDoc = o.Document!;
                    }
                }
            }
        }

        var importReport = new ImportReport();
        ConfigDocument? plateDoc = null;
        var layers = new List<ConfigLayer> { new(ConfigLevel.Project, ProjectScope, ConfigImport.Import(baseDoc, ProjectScope, importReport), LayerOrigin.Import) };
        ConfigDocument? setDoc = null;

        // 原版命令行在用户没写时把两个换料器开关置 0，叠在载入的配置与盘配置之上〔Lix 3bd21e04：Snapmaker_Orca.cpp〕：三种基础层都照做，作为 --set 的一部分。
        var cliOverrides = new List<KeyValuePair<string, string>>(overrides);
        foreach (string key in CliForcedOffKeys)
        {
            if (!overrides.Any(kv => kv.Key == key))
            {
                cliOverrides.Add(new(key, "0"));
            }
        }

        {
            var od = new ConfigDiagnostics();
            ConfigDocument.Builder b = ConfigDocument.CreateBuilder();
            foreach (KeyValuePair<string, string> kv in cliOverrides)
            {
                // 旧键读入改名或改写（任何读入的配置文本都先施加，--set 同样）；原版丢弃的不收。
                (string key, string text) = (kv.Key, kv.Value);
                if (ConfigTables.RewriteLegacy(key, text) is { } legacy)
                {
                    if (legacy.Key.Length == 0)
                    {
                        continue;
                    }

                    (key, text) = legacy;
                }

                b.Set(key, ConfigLineFormat.ParseValue(key, text, ParseMode.Import, ProjectScope, od));
            }

            ConfigDocument overrideDoc = b.Build();
            setDoc = overrideDoc;
            var writable = new ConfigDiagnostics();
            ConfigImport.CheckWritable(overrideDoc, ProjectScope, writable);
            if (writable.HasErrors)
            {
                // u1tco_machine_calibration via --set is a usage error (the CLI checks first).
                return M4InputsResult.Fail(2, ErrorsOf(writable), diagnostics, importReport);
            }

            AddConfigWarnings(od, diagnostics);
            layers.Add(new ConfigLayer(ConfigLevel.Project, ProjectScope, ConfigImport.Import(overrideDoc, ProjectScope, importReport), LayerOrigin.CombineRequest));
        }

        // 配置块用的工程级配置：只含基础层与 --set，盘级覆盖不进配置块。
        var projectLayers = new List<ConfigLayer>(layers);

        // 盘级层：基础层 → --set → 盘级 → 逐物体 / 零件。盘元数据原样传入（同键取最后一次；重复键已由 MDL 记为不确定），
        // 键的取舍与未知键的判定由 PlateLayer 负责；--set 与盘级同键为用法错误（2）。盘号越界由 SelectPlate 判。
        // 所选盘即使没有任何盘级元数据（含 STL / OBJ / AMF 输入），也照原版带盘的缺省模式 Auto For Flush：原版命令行对任何输入都按盘切片，盘配置叠在整份配置之上。
        {
            IReadOnlyList<KeyValuePair<string, string>> plateKv = imported.PlateSettings.TryGetValue(plate, out IReadOnlyList<KeyValuePair<string, string>>? kvs) ? kvs : [];
            var meta = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, string> kv in plateKv)
            {
                // 命令行键压过盘配置（照原版）；两个换料器开关总在命令行键里，盘上的不收。
                if (!CliForcedOffKeys.Contains(kv.Key))
                {
                    meta[kv.Key] = kv.Value;
                }
            }

            var pd = new ConfigDiagnostics();
            ConfigLayer? plateLayer;
            try
            {
                plateLayer = ConfigLayering.PlateLayer(plate, meta, setDoc, pd);
            }
            catch (ConfigUsageException e)
            {
                return M4InputsResult.Fail(2, [("E-CLI-SET-PLATE", Messages.MessageTable.Text("E-CLI-SET-PLATE.conflict", ("key", e.Key), ("plate", e.Plate.ToString(CultureInfo.InvariantCulture))))], diagnostics, importReport);
            }

            AddConfigWarnings(pd, diagnostics);
            if (pd.HasErrors)
            {
                return M4InputsResult.Fail(ExitCode4, ErrorsOf(pd), diagnostics, importReport);
            }

            if (plateLayer is not null)
            {
                // 盘级层同样在读入时换掉原版不认的枚举值。
                layers.Add(plateLayer with { Document = LixDefaults.ReplaceUnknownEnums(plateLayer.Document, plateLayer.Scope, importReport) });
                plateDoc = layers[^1].Document;
            }
        }

        // 整键缺省取原版缺省：全局各层都没写的已知键补在基础层，配置块用的工程级配置同步。
        var fillDiags = new ConfigDiagnostics();
        var upperDocs = new List<ConfigDocument>();
        for (int i = 1; i < layers.Count; i++)
        {
            upperDocs.Add(layers[i].Document);
        }

        ConfigDocument requestDoc = layers[0].Document; // 补缺省之前的基础层：逐对象设置整体校验的底
        layers[0] = layers[0] with { Document = LixDefaults.FillMissing(layers[0].Document, upperDocs, ProjectScope, fillDiags) };
        projectLayers[0] = layers[0];
        AddConfigWarnings(fillDiags, diagnostics);

        EffectiveConfig effective = ConfigLayering.Resolve(layers);

        // 自动映射照原版：非 BBL 多头机在自动模式下耗材号 = 喷头号，结果写回 filament_map〔Lix GCode/ToolOrdering.cpp〕。耗材不多于喷头时，在两组层的最上面各加一层
        // filament_map = 1…N，读 filament_map 的各处（映射、写出器、配置块、估算）一律看到恒等映射。原版自动分组改写整份配置的映射，
        // 盘级 filament_maps 在自动模式下不起作用，所以恒等层叠在盘级层之上。
        // 喷嘴簇 Manual 改写之前的用户映射：P2 NOZZLE_COUNT_MANUAL_REMAP 按它判所用耗材是否换头。
        string[]? manualMapBeforeRegroup = null;
        if (AutoIdentityMapText(effective, imported.Objects.Count) is { } identityText
            && MapLayer(identityText, layers[^1]) is { } identityLayer && MapLayer(identityText, projectLayers[^1]) is { } projectIdentityLayer)
        {
            if (effective.Get("filament_map_mode") is { IsUnparsed: false, Count: 1 } remapMode && remapMode.Texts[0].Trim() == "Manual")
            {
                manualMapBeforeRegroup = effective.Get(ConfigTables.FilamentMap) is { IsUnparsed: false } userMap ? [.. userMap.Texts] : [];
            }

            layers.Add(identityLayer);
            projectLayers.Add(projectIdentityLayer);
            effective = ConfigLayering.Resolve(layers);
        }

        // 螺旋花瓶的配置归一〔Lix `PrintConfig.cpp` normalize_fdm〕：spiral_mode 为真时在两组层的最上面各加一层，
        // 强制 retract_when_changing_layer（各头）、filament_retract_when_changing_layer（各耗材）= 0，wall_loops = 1、alternate_extra_wall = 0、
        // top_shell_layers = 0、sparse_infill_density = 0。原版归一整份配置后照写配置块，所以工程层组同样加。逐物体 / 零件层在其后，不受归一（原版同）。
        if (SpiralNormalizeLayer(effective, layers[^1]) is { } spiralLayer && SpiralNormalizeLayer(effective, projectLayers[^1]) is { } projectSpiralLayer)
        {
            layers.Add(spiralLayer);
            projectLayers.Add(projectSpiralLayer);
            effective = ConfigLayering.Resolve(layers);
        }

        // 工程级缺 filament_map、映射只由盘级层给出时（盘级 filament_maps，手动模式），配置块视图（不含盘级层）也要见到切片所用映射：原版
        // filament_map 是 FullPrintConfig 成员，盘级映射写入整份配置后由配置块照写〔Lix：PrintConfig.hpp FullPrintConfig〕。
        // 只给工程层组加一层 filament_map = 生效映射；不然配置块视图耗材数为 0，配置块缺 filament_map 行，P8 自查以 70 结束。
        bool projectMapAdded = false;
        if (PlateMapLayer(effective, projectLayers) is { } plateMapLayer)
        {
            projectLayers.Add(plateMapLayer);
            projectMapAdded = true;
        }

        // 映射补齐照原版：叠加盘级层与命令行附加配置之后，filament_map 元素少于耗材数时按 1 补齐，只有一个头时全部为 1〔Lix：Snapmaker_Orca.cpp〕。两组层各补一次，补在最上层。
        if (PadMapLayer(effective, layers[^1]) is { } padLayer)
        {
            layers.Add(padLayer);
            effective = ConfigLayering.Resolve(layers);
        }

        if (PadMapLayer(ConfigLayering.Resolve(projectLayers), projectLayers[^1]) is { } projectPadLayer)
        {
            projectLayers.Add(projectPadLayer);
            projectMapAdded = true;
        }

        // 按头首选层高的规划照原版〔Lix 3bd21e04：Snapmaker_Orca.cpp、PresetBundle.cpp：全部切片入口在 Print::apply 之前执行 apply_extruder_layer_height_plan〕：
        // 有显式首选层高时在两组层的最上面各加一层，写规划后的 layer_height、extruder_layer_height 与规划标记；
        // 配置块照写规划后的值（标记不进配置块，ConfigBlockExclusion）。预设与工程仍存用户输入的值。
        if (ExtruderLayerHeightPlanLayer(effective, layers[^1]) is { } planLayer)
        {
            layers.Add(planLayer);
            effective = ConfigLayering.Resolve(layers);
        }

        if (ExtruderLayerHeightPlanLayer(ConfigLayering.Resolve(projectLayers), projectLayers[^1]) is { } projectPlanLayer)
        {
            projectLayers.Add(projectPlanLayer);
            projectMapAdded = true;
        }

        AddConfigWarnings(effective.Diagnostics, diagnostics);

        // 前置条件类静态错误的次序：塔位向量写坏（E-TC-006）先于一切回退类出口（2、3、70），改以退出码 5 结束、不回退；
        // 已是 5 的失败只追加。盘上下文与塔位判定在 try 内求。
        IReadOnlyList<(string Code, Messages.MessageText Message)> towerPrecondition = [];
        M4InputsResult SafetyFirst(M4InputsResult failed) =>
            towerPrecondition.Count == 0 ? failed : M4InputsResult.Fail(5, [.. towerPrecondition, .. failed.Errors], diagnostics, importReport);

        // 原因记入 extraReasons 之前的不支持出口（3）也带上 PROJECT_PRESET_LOAD；5 与 70 不变。
        List<(string Code, Messages.MessageText Message)> WithProjectPresetLoad(List<(string Code, Messages.MessageText Message)> errors)
        {
            if (projectPresetLoad is { } pending)
            {
                errors.Add(("PROJECT_PRESET_LOAD", Messages.MessageTable.Text("PROJECT_PRESET_LOAD", ("what", pending.What), ("value", pending.Value))));
            }

            return errors;
        }

        try
        {
            PlateContext plateContext = PlateContext.Of(plate);
            towerPrecondition = TowerPositionErrors(effective, plateContext);
            afterConfigFault?.Invoke();
            if (effective.Get("printer_technology") is { IsUnparsed: false, Count: > 0 } technology && technology.Texts[0].Trim() == "SLA")
            {
                // SLA：原版命令行读入配置后只接 FFF，否则以 CLI_INVALID_PRINTER_TECH 结束、不切片〔Lix 3bd21e04 Snapmaker_Orca.cpp〕；本库照此以前置条件错误结束（退出码 5，不回退）。
                return SafetyFirst(M4InputsResult.Fail(5, [("E-SLC-PRINTER-TECHNOLOGY", Messages.MessageTable.Text("E-SLC-PRINTER-TECHNOLOGY"))], diagnostics, importReport));
            }

            if (effective.Diagnostics.HasErrors)
            {
                // E-CMB-OVERRIDE and other combination errors: precondition failed.
                return SafetyFirst(M4InputsResult.Fail(5, ErrorsOf(effective.Diagnostics), diagnostics, importReport));
            }

            // 标定表 materials 块〔Core Calibration.cpp：收表时按作业输入配置核对，不合为 TCO_E_SCHEMA、不切片〕：
            // 不合即输入错误（4）结束，码 E-TCO-MATERIALS（Worker 照原版回 ConfigurationInvalid）。
            if (machineCalibration is not null && MaterialsError(machineCalibration, effective) is { } materialsError)
            {
                return SafetyFirst(M4InputsResult.Fail(ExitCode4, [(MaterialsCode, materialsError)], diagnostics, importReport));
            }

            // 出厂表的间隙收紧〔Core Calibration.cpp：收表时把收紧后的间隙写回配置〕：收下的表在两组层最上面各叠一层
            // 收紧后的 extruder_clearance_* / nozzle_height，重求生效配置；排布、塔避让、S4、分道、顺序打印、配置块与校验器都读收紧后的值。
            if (machineCalibration is not null
                && CalibrationClearanceLayer(machineCalibration, effective, layers[^1]) is { } clearanceLayer
                && CalibrationClearanceLayer(machineCalibration, effective, projectLayers[^1]) is { } projectClearanceLayer)
            {
                layers.Add(clearanceLayer);
                projectLayers.Add(projectClearanceLayer);
                effective = ConfigLayering.Resolve(layers);
            }

            ExpandedConfig config = ConfigExpansion.Build(effective);
            // 补了映射层时两组层数可能相等而内容不同（盘级层不在工程层组），不能按层数判同一份。
            ExpandedConfig projectConfig = !projectMapAdded && projectLayers.Count == layers.Count ? config : ConfigExpansion.Build(ConfigLayering.Resolve(projectLayers));
            int expansionWarningsAt = diagnostics.Count;
            AddConfigWarnings(config.Diagnostics, diagnostics);
            int expansionWarningCount = diagnostics.Count - expansionWarningsAt;
            var configReasons = new List<ConfigUnsupportedReason>(config.UnsupportedReasons);
            configReasons.AddRange(ConfigInterimSupport.Check(config));

            // ---- 非 3MF 输入照原版先全局排布并建盘〔Lix 3bd21e04：Snapmaker_Orca.cpp〕：
            // 实例改为盘内变换，场景为盘 1..P；下面照常按 --plate 选盘（原版 --slice n 只切第 n 盘）。要塔时塔位夹取后写回第 0 盘的 wipe_tower_x/y。
            if (meshFile && meshArrange.MeshArrange)
            {
                Arrange.CliArrangeResult arranged = Arrange.CliArrange.Apply(imported, effective, config.FilamentCount, meshArrange.AllowRotations, runOptions.Cancellation);
                imported = arranged.Scene;
                if (arranged.Tower is { } tw)
                {
                    var placed = new TowerClamp(0, tw.X, tw.Y, tw.X, tw.Y, tw.Footprint);
                    if (TowerClampLayer(placed, effective, layers[^1]) is { } towerLayer
                        && TowerClampLayer(placed, effective, projectLayers[^1]) is { } projectTowerLayer)
                    {
                        layers.Add(towerLayer);
                        projectLayers.Add(projectTowerLayer);
                        effective = ConfigLayering.Resolve(layers);
                        config = ConfigExpansion.Build(effective);
                        projectConfig = ConfigExpansion.Build(ConfigLayering.Resolve(projectLayers));
                        towerPrecondition = TowerPositionErrors(effective, plateContext);
                    }
                }
            }

            // ---- Plate selection（模型场景限盘：盘号越界在下面按盘阵判）----
            if (restrictPlate is null && MissingPlateMessage(imported, plate) is { } missing)
            {
                return SafetyFirst(M4InputsResult.Fail(2, [("E-CLI-USAGE", missing)], diagnostics, importReport));
            }

            // 盘原点：所选盘的实例平移 −原点；床变了时其后再按原版换床平移，原版拒读工程的情形记回退原因，在 P2 合并。
            if (!projectDocRead && projectEntry is not null && PlateOrigin.IsHomeProject(imported.GeneratorApplication, imported.GeneratorOrcaSlicer, out _))
            {
                // 给了 --config：原版仍读 3MF 自带配置作旧床尺寸〔Lix：Snapmaker_Orca.cpp〕。读不出按没有工程配置处理，不另出诊断。
                ConfigReadResult pr = ConfigJsonFormat.Read(ReadEntry(source, projectEntry), JsonDocumentKind.Project, ParseMode.Import, ProjectScope);
                projectDoc = pr.Diagnostics.HasErrors ? null : pr.Document;
            }

            // 切片请求的逐对象设置：按数组顺序应用。带限盘时原版全部盘导入，下标为整个场景的序号，在选盘之前应用；否则下标为所选盘内的序号，在选盘之后应用（见下）。
            // 整体校验的底照原版回放时的上下文配置：给了 --config 时 3MF 工程配置 ← 盘级层 ← 基础层（请求配置，未补缺省）；
            // 没给时基础层就是工程配置（或预设组合），在盘级层之下。带限盘、多于一盘时原版不叠盘级配置。
            Dictionary<string, string> ValidationBase(bool withPlate)
            {
                ConfigDocument? plateBase = withPlate ? plateDoc : null;
                if (configFile is null)
                {
                    return ObjectConfigEdits.BaseMap(requestDoc, plateBase);
                }

                ConfigDocument? project = null;
                if (projectEntry is not null)
                {
                    ConfigReadResult pr = ConfigJsonFormat.Read(ReadEntry(source, projectEntry), JsonDocumentKind.Project, ParseMode.Import, ProjectScope);
                    project = pr.Diagnostics.HasErrors ? null : pr.Document;
                }

                return ObjectConfigEdits.BaseMap(project, plateBase, requestDoc);
            }

            Scene editedScene = imported;
            if (restrictPlate is not null && objectConfigs is { Count: > 0 })
            {
                if (ObjectConfigEdits.Apply(imported, objectConfigs, MixGuard.FilamentIdLimit(effective, PhysicalFilamentSlots(effective)), () => ValidationBase(imported.Plates.Count <= 1), out Messages.MessageText? sceneEditError) is not { } edited)
                {
                    return SafetyFirst(M4InputsResult.Fail(2, [("E-CLI-USAGE", sceneEditError!)], diagnostics, importReport));
                }

                editedScene = edited;
            }

            PlateOrigin.Result origin;
            Scene scene;
            int[] projectObjects;
            int[] tableProjects;
            try
            {
                if (restrictPlate is int k)
                {
                    // 模型场景限盘：盘阵取不含盘级层的生效配置，成员按位置；不看工程配置的旧床，不平移旧工程（那些属工程读入）。
                    ModelScenePlates.Layout? layout = meshFile ? null : ModelScenePlates.Compute(imported.Plates.Count, projectConfig.Effective);
                    int count = layout?.Count ?? Math.Min(Math.Max(1, imported.Plates.Count), 36);
                    if (k >= count)
                    {
                        return SafetyFirst(M4InputsResult.Fail(2, [("E-CLI-USAGE", Messages.MessageTable.Text("E-CLI-USAGE.restrict_plate",
                            ("plate", k.ToString(CultureInfo.InvariantCulture)), ("last", (count - 1).ToString(CultureInfo.InvariantCulture))))], diagnostics, importReport));
                    }

                    // 盘号不是 1..N 的 3MF 已在导入时失败（D-03）。
                    string? detail = !meshFile && layout is null ? "printable_area or printable_height not readable for the model-scene plate layout (K-MPL-03)" : null;
                    (long ox, long oy) = layout is null || detail is not null ? (0L, 0L) : layout.Origin(k);
                    origin = new PlateOrigin.Result(-ox, -oy, detail);

                    // STL / OBJ / AMF 的盘来自排布（不排布时只有盘 0，全部实例）；回退时成员取全部实例，由 P2 合并 PLATE_ORIGIN 转原版。
                    List<(int Object, int Instance)> members = meshFile ? PlateMembers(editedScene, k + 1)
                        : layout is null || detail is not null ? AllInstances(editedScene) : ModelScenePlates.Members(editedScene, layout, k);
                    scene = SelectMembers(editedScene, plate, members, out projectObjects, detail is null && !origin.IsZero ? new Geo.Point3(origin.ShiftXNm, origin.ShiftYNm, 0) : null);
                    tableProjects = [.. Enumerable.Range(0, editedScene.Objects.Count)]; // 限盘：表的序号即整个场景的序号
                }
                else
                {
                    // 文档会话自己写的 owned 3MF（只含几何、没有工程配置）作输入时不比床：原版的模型模式切片不走命令行读工程时的挪床步骤，场景已在当前床上。其他输入照 Snapmaker_Orca.cpp。
                    origin = sessionOwnedInput && projectEntry is null
                        ? new PlateOrigin.Result(0, 0, null)
                        : PlateOrigin.Compute(plate, PlateNumbers(imported), imported.GeneratorApplication, imported.GeneratorOrcaSlicer, projectDoc, effective);
                    if (appSlice)
                    {
                        // 软件发起的切片一律不做换床居中（负责人 2026-12-11，S-WRK-001 9.4.2-10 第 7 条）：3D 视图里的位置就是打印位置，
                        // 输入包里带着别家打印机的工程设置（床不同）也不挪；盘原点照留。命令行直接切别家工程仍照原版居中〔Lix Snapmaker_Orca.cpp shrink_to_new_bed〕。
                        origin = origin with { Bed = null };
                    }
                    scene = PlateScene(imported, plate, origin, meshFile, projectConfig.Effective, out projectObjects);
                    // 选盘后、去物体之前的盘内序号（同 objectConfigs）；project-slice 的暂存输入按导入序号（= 派生视图次序，只这一盘）。
                    tableProjects = importSpaceIndices ? [.. Enumerable.Range(0, imported.Objects.Count)] : [.. projectObjects];
                }
            }
            catch (PipelineFailureException e) when (e.Category is GeoErrorCategory.Precondition or GeoErrorCategory.Unsupported)
            {
                // 按位置求成员时放置失败（奇异矩阵、坐标越界）：与下面 P0 放置同一处理。
                List<(string Code, Messages.MessageText Message)> errors = [(e.ReasonCode, e.Text)];
                return SafetyFirst(M4InputsResult.Fail(
                    e.Category == GeoErrorCategory.Precondition ? 5 : 3, e.Category == GeoErrorCategory.Precondition ? errors : WithProjectPresetLoad(errors), diagnostics, importReport));
            }
            catch (PipelineFailureException e) when (e.Category is GeoErrorCategory.Internal)
            {
                return SafetyFirst(M4InputsResult.Fail(70, [(e.ReasonCode, e.Text)], diagnostics, importReport));
            }
            if (restrictPlate is null && objectConfigs is { Count: > 0 })
            {
                if (ObjectConfigEdits.Apply(scene, objectConfigs, MixGuard.FilamentIdLimit(effective, PhysicalFilamentSlots(effective)), () => ValidationBase(true), out Messages.MessageText? editError) is not { } edited)
                {
                    return SafetyFirst(M4InputsResult.Fail(2, [("E-CLI-USAGE", editError!)], diagnostics, importReport));
                }

                scene = edited;
            }

            // 尺寸校准第二遍：逐对象设置应用之后，按工程物体号把计划要写的物体级三项追加进物体设置（先删同键、再追加）；
            // 不经 ObjectConfigEdits（值已核对），注入后整体校验有问题按内部不一致结束（不带表重做，不让切片失败）。
            if (dimcal?.Inject is { HasWrites: true } inject)
            {
                var injected = new List<ModelObject>(scene.Objects);
                Dictionary<string, string>? validationBase = null;
                for (int k = 0; k < injected.Count; k++)
                {
                    if (k >= projectObjects.Length || !inject.Writes.TryGetValue(projectObjects[k], out IReadOnlyList<KeyValuePair<string, string>>? writes))
                    {
                        continue;
                    }

                    List<KeyValuePair<string, string>> settings = [.. injected[k].Settings];
                    foreach (KeyValuePair<string, string> kv in writes)
                    {
                        settings.RemoveAll(e => e.Key == kv.Key);
                        settings.Add(kv);
                    }

                    validationBase ??= ValidationBase(restrictPlate is null || imported.Plates.Count <= 1);
                    var check = new Dictionary<string, string>(validationBase, StringComparer.Ordinal);
                    foreach (KeyValuePair<string, string> kv in settings)
                    {
                        if (Session.NativeOptionCodec.TryCanonicalize(kv.Key, kv.Value, out _, out _))
                        {
                            check[kv.Key] = kv.Value;
                        }
                    }

                    if (Session.SessionConfigValidation.FirstProblem(check) is { } invalid)
                    {
                        return SafetyFirst(M4InputsResult.FailDimCal("injected object settings do not validate: " + invalid, diagnostics, importReport));
                    }

                    injected[k] = injected[k].With(injected[k].Parts, settings);
                }

                scene = new Scene(scene.Style, injected, scene.Plates, scene.Report, scene.Features, scene.PlateSettings, scene.Package, scene.SourceFormat)
                {
                    GeneratorApplication = scene.GeneratorApplication,
                    GeneratorOrcaSlicer = scene.GeneratorOrcaSlicer,
                    CustomGcodes = scene.CustomGcodes,
                    EmbossNotices = scene.EmbossNotices,
                };
            }

            // 没有模型零件的物体（只有负体积、修饰体或支撑阻断 / 增强体）照原版不入盘、不打印〔Lix 3bd21e04 `PartPlate.cpp`：盘成员按模型零件包围盒定〕；
            // NO_PRINTABLE_PART、NEGATIVE_VOLUME_ONLY 在盘记录、回退与限盘路径仍判。类型未知的零件（PartKind.Unknown）按可能是模型零件保留，仍由 NO_PRINTABLE_PART 判。
            scene = DropObjectsWithoutModelParts(scene, plate, ref projectObjects);

            // 物体自己的层高按规划后的各头层高调匀〔Lix 3bd21e04：PrintApply.cpp fit_object_layer_height〕：只对带规划标记的配置、只对物体设置里写了 layer_height 的物体。
            scene = FitObjectLayerHeights(scene, effective);

            // 换床平移照原版〔Lix Snapmaker_Orca.cpp〕：工程的床与生效床不同时，所选盘的实例与塔位按 shrink_to_new_bed 1（居中）/ 2（含塔包围盒收拢居中）平移，Z 不动；
            // 随后越床判定与塔位夹取都按平移后的位置。
            if (origin.Bed is { } bedChange && origin.FallbackDetail is null)
            {
                try
                {
                    List<int> plateNumbers = PlateNumbers(imported);
                    EffectiveConfig global = projectConfig.Effective;
                    Scene PlateSceneAt(int p) => PlateScene(imported, p, PlateOrigin.Compute(p, plateNumbers, imported.GeneratorApplication, imported.GeneratorOrcaSlicer, projectDoc, effective), meshFile, global, out _);
                    if (BedChangeShift(imported, plate, bedChange, PlateSceneAt, global, config.FilamentCount) is { } bedShift)
                    {
                        scene = ShiftInstances(scene, bedShift.X, bedShift.Y);
                        if (BedChangeTowerLayer(bedShift, effective, layers[^1]) is { } bedTowerLayer
                            && BedChangeTowerLayer(bedShift, effective, projectLayers[^1]) is { } projectBedTowerLayer)
                        {
                            layers.Add(bedTowerLayer);
                            projectLayers.Add(projectBedTowerLayer);
                            effective = ConfigLayering.Resolve(layers);
                            config = ConfigExpansion.Build(effective);
                            projectConfig = ConfigExpansion.Build(ConfigLayering.Resolve(projectLayers));
                            towerPrecondition = TowerPositionErrors(effective, plateContext);
                        }
                    }
                }
                catch (PipelineFailureException e) when (e.Category is GeoErrorCategory.Precondition or GeoErrorCategory.Unsupported)
                {
                    List<(string Code, Messages.MessageText Message)> errors = [(e.ReasonCode, e.Text)];
                    return SafetyFirst(M4InputsResult.Fail(
                        e.Category == GeoErrorCategory.Precondition ? 5 : 3, e.Category == GeoErrorCategory.Precondition ? errors : WithProjectPresetLoad(errors), diagnostics, importReport));
                }
            }

            // 越床判定照原版〔Lix Snapmaker_Orca.cpp〕：逐实例求状态；盘上有完全在床内的实例时，完全越床的实例静默去掉（不进 Print）；
            // 状态交 P2 报"没有可打印的物体" / "部分越床"。床读不出或不合格时不判（P2 报 BED_SHAPE / 不可读）。
            // 收缩补偿的第二遍：排布、选盘与换床平移之后、越床筛选与 P0 放置之前缩放（原版先排布、检查，后施加收缩）。
            if (shrink is not null)
            {
                scene = ShrinkCompensation.Apply(scene, shrink.Applied);
            }

            // 越床筛选后保留的实例按筛选前的原始编号（工程物体号、实例号）记下，供两遍比较（SelectMembers 会重新编号）。
            Scene beforeDrop = scene;
            int[] projectBeforeDrop = projectObjects;
            List<(int Object, int Instance)>? keptMembers = null;
            BedFitSummary? bedFit = null;
            try
            {
                // 缩放后的一遍：XY 按缩放后的几何判，Z 按缩放前判（床高乘 Z 系数），同原版"先检查、后施加收缩"——放大后超高只由 P2 超高报
                // E-SLC-TOO-TALL.shrinkage 一条，不因 Z 被当成越床。XY 越床不放宽。
                if (ReadBuildVolume(config, dimensions, plateContext, shrink?.Applied.ZScale ?? 1) is { } buildVolume)
                {
                    scene = DropOutsideInstances(scene, plate, buildVolume, meshFile, ref projectObjects, out bedFit, out keptMembers);
                }
            }
            catch (PipelineFailureException)
            {
                // 放置失败、床键读不出：留给 P0 / P2 按原有口径报。
                bedFit = null;
                keptMembers = null;
            }

            IReadOnlyList<(int Object, int Instance)> shrinkKept = OriginalInstances(beforeDrop, projectBeforeDrop, keptMembers ?? AllInstances(beforeDrop));

            if (!HasPrintableInstance(scene))
            {
                return SafetyFirst(M4InputsResult.Fail(5, [("E-CLI-EMPTY-PLATE", Messages.MessageTable.Text("E-CLI-EMPTY-PLATE.plate", ("plate", plate.ToString(CultureInfo.InvariantCulture))))], diagnostics, importReport));
            }

            // 混色暂行判定（MIX_UNSUPPORTED_INTERIM）：在用到耗材集合之前判，全部放行且有启用行时 mixed 非空，
            // 此后零件 / 修饰体 / 高度范围 / 用途键与涂色状态按 N + 启用行数收虚拟号，"用到"与喷头集合把虚拟号换成可能解析到的物理耗材。
            // 原因在下方与其他 P1 原因同处记入。混色键与耗材数此后不再变（后面叠加的层只改映射、塔位与塔开关）。
            List<SupportReason> mixReasons = MixGuard.Check(effective, config.FilamentCount, scene, out Mixed.MixedSlicing? mixed, out Mixed.MixedSlotSetup? mixedSlots);
            int idLimit = mixed?.Total ?? config.FilamentCount;
            IReadOnlyList<FilamentId> Logical(FilamentId f) => mixed?.Components(f) ?? [f];

            // 槽位式混色槽：用料与头集合并入其分量（槽号本身保留）〔Lix 3bd21e04：PrintApply.cpp expand_mixed_filaments 并入 used_filament_set〕；
            // 物体的逻辑耗材表（各头范围预查）仍按槽号，预查时再展开。
            IReadOnlyList<FilamentId> Components(FilamentId f) => WithSlotComponents(Logical(f), mixedSlots);

            bool autoMapMode = effective.Get("filament_map_mode") is { IsUnparsed: false, Count: 1 } autoMode && autoMode.Texts[0].Trim() is "Auto For Flush" or "Auto For Match";
            FilamentMap? filaments = BuildFilamentMap(config, dimensions, plateContext, heads => SupportFilamentSets.UsedAll(scene, effective, config.FilamentCount, heads, mixed).All, autoMapMode, out string? remapText, out Messages.MessageText? mapError);
            if (filaments is null)
            {
                var errors = new List<(string, Messages.MessageText)> { (FilamentMapCode, mapError!) };
                foreach (ConfigUnsupportedReason r in ConfigUnsupportedReason.Merge(configReasons))
                {
                    errors.Add((FilamentMapCode, Messages.MessageTable.Text(
                        "E-SUP-CONFIG.config_reason",
                        ("key", r.Key.Length > 0 ? r.Key : "-"),
                        ("slot", r.Slot >= 0 ? r.Slot.ToString(CultureInfo.InvariantCulture) : null),
                        ("detail", r.Detail))));
                }

                return SafetyFirst(M4InputsResult.Fail(3, WithProjectPresetLoad(errors), diagnostics, importReport));
            }

            // 同头映射规整为恒等后（R1 FILAMENT_MAP_SAME_HEAD），或自动模式下本盘用到号不小于喷头数的耗材而改派空头后（D-CFG-003 0.4 第 8 节），
            // 两组层最上面各叠一层 filament_map = 改写后的映射，重求生效配置与展开配置：
            // 读 filament_map 的各处（写出器逐头设置、塔设置、宏的 current_head、配置块、校验器、估算）一律看到同一个物理映射。
            if (remapText is { } identityMap)
            {
                if (MapLayer(identityMap, layers[^1]) is not { } sameHeadLayer || MapLayer(identityMap, projectLayers[^1]) is not { } projectSameHeadLayer)
                {
                    throw new InvalidOperationException("same-head identity map layer could not be built");
                }

                layers.Add(sameHeadLayer);
                projectLayers.Add(projectSameHeadLayer);
                effective = ConfigLayering.Resolve(layers);
                config = ConfigExpansion.Build(effective);
                projectConfig = ConfigExpansion.Build(ConfigLayering.Resolve(projectLayers));

                // 展开告警（如 W-CFG-ASSUMED 的槽位回退）随映射而变：换成规整后展开的告警，位置不变。
                var expansionWarnings = new List<(string, Messages.MessageText)>();
                AddConfigWarnings(config.Diagnostics, expansionWarnings);
                diagnostics.RemoveRange(expansionWarningsAt, expansionWarningCount);
                diagnostics.InsertRange(expansionWarningsAt, expansionWarnings);
            }

            // ---- STL / OBJ / AMF 居中 + 落床：生效配置之后、P0 之前求 T。床多边形读不出：当场以配置不可读结束（3，经 SafetyFirst；不依赖 P2 另一视图的读取结果）。
            // 读出但不合格（BED_SHAPE）：不求 T，显式告知 P0（bedDropSkipped），由 P2 判出。
            bool bedDropSkipped = false;
            string bedText = string.Empty;

            PreparedScene prepared;
            try
            {
                if (meshFile)
                {
                    Geo.Point2[]? bed = ReadBedPolygon(config, dimensions, plateContext, out bedText);
                    if (bed is null)
                    {
                        bedDropSkipped = true;
                    }
                    else
                    {
                        // XY 已在选盘之前由排布定，或 --arrange 0 照原版保持文件 XY：只落 Z（读入时的 ensure_on_bed）。
                        scene = BedDrop.Apply(scene, bed, centreXy: false);
                    }
                }

                prepared = SlicePreparation.FromScene(scene, runOptions, bedDropSkipped);
                CheckSunkAfterBedDrop(prepared, meshFile, bedDropSkipped);
            }
            catch (PipelineFailureException e) when (e.Category is GeoErrorCategory.Precondition or GeoErrorCategory.Unsupported)
            {
                List<(string Code, Messages.MessageText Message)> errors = [(e.ReasonCode, e.Text)];
                return SafetyFirst(M4InputsResult.Fail(
                    e.Category == GeoErrorCategory.Precondition ? 5 : 3, e.Category == GeoErrorCategory.Precondition ? errors : WithProjectPresetLoad(errors), diagnostics, importReport));
            }
            catch (PipelineFailureException e) when (e.Category is GeoErrorCategory.Internal)
            {
                // 缺 T、T 溢出等：内部错误 70，不退化为"不平移继续切"；静态 R2 照常先判。
                return SafetyFirst(M4InputsResult.Fail(70, [(e.ReasonCode, e.Text)], diagnostics, importReport));
            }

            // ---- Per-part filaments, object heads, keys differing across parts.
            var partFilaments = new PartFilaments(scene, idLimit);
            var extraReasons = new List<SupportReason>();

            // STL 输入照原版出件：开放网格照原版切片，不另设判定。

            // 跳过落床（床形不合格）时 BED_SHAPE 当场记入 P1 原因：任何出口（含过渡装配早退）都带着它；P2 见到同一条不再重复记。
            if (bedDropSkipped)
            {
                extraReasons.Add(SupportAndPreSliceStage.BedShapeReason(bedText));
            }

            if (projectPresetLoad is { } pl)
            {
                extraReasons.Add(SupportRuleEval.Reason("model", "project_preset_load", pl.Value, "PROJECT_PRESET_LOAD", ("what", pl.What)));
            }

            if (origin.FallbackDetail is { } originDetail)
            {
                extraReasons.Add(SupportRuleEval.Model("plate_origin", "PLATE_ORIGIN", ("detail", originDetail)));
            }

            // 生效模式与映射照原版逐层叠加：盘上没写 filament_map_mode 时盘级层带盘的缺省模式 Auto For Flush（不落回工程级），--set 给了模式时 --set 胜；
            // 盘级 Manual 而没有 filament_maps 时取工程级映射。生效模式由 P2 的 FILAMENT_MAP_AUTO 行判（自动模式下 P1 已在最上层写恒等映射，耗材多于喷头时多出的取主喷头；P2 按本盘所用耗材判）。
            // 区域配置表：配置组合静态枚举、按 A 类键去重编号；修饰体上的物体级键记 I-MT2-MODIFIER-OBJKEY。
            ProductionDeclarationKeys readKeys = ProductionDeclarationKeys.Of(dimensions);
            // 逐零件渐变的槽：区域表给用到它的零件另建区域。
            SortedSet<int>? perPartSlots = null;
            mixedSlots?.TrackedSlots(out _, out _, out perPartSlots);
            RegionConfigTable BuildRegions(EffectiveConfig eff, ExpandedConfig cfg, ImportReport report, List<(string Code, Messages.MessageText Message)> diag) => RegionConfigTable.Build(new RegionConfigTable.BuildInput(
                scene, prepared, layers, eff, cfg, report,
                (settings, scope) => SettingsDocument(settings, scope, diag),
                (o, p) => partFilaments.Find(o, p, out _),
                cfg.FilamentCount, readKeys.Region, f => f >= 0 && f < idLimit ? filaments.ToolOf(mixed?.Representative(new FilamentId(f)) ?? new FilamentId(f)).Value : 0, diag, PartExtruderCode, mixed, perPartSlots));
            RegionConfigTable regionConfigs = BuildRegions(effective, config, importReport, diagnostics);
            extraReasons.AddRange(regionConfigs.ExtruderReasons);
            extraReasons.AddRange(regionConfigs.RangeReasons);

            var objectHeads = new IReadOnlyList<int>[scene.Objects.Count];
            var printableHeads = new IReadOnlyList<int>[scene.Objects.Count];
            var objectFilaments = new IReadOnlyList<int>[scene.Objects.Count]; // 各头范围的零件预查
            var usedFilaments = new SortedSet<int>();
            for (int o = 0; o < scene.Objects.Count; o++)
            {
                ModelObject obj = scene.Objects[o];
                var heads = new SortedSet<int>();
                bool unknown = false;
                for (int p = 0; p < obj.Parts.Count; p++)
                {
                    FilamentId? f = partFilaments.Find(o, p, out string? text);
                    if (f is null || f.Value.Value >= idLimit)
                    {
                        unknown = true;
                        extraReasons.Add(SupportReason.Of("model", ExtruderKey, text ?? string.Empty, PartExtruderCode, ("object", obj.Name), ("part", obj.Parts[p].Name)));
                        continue;
                    }

                    if (obj.Parts[p].Kind == PartKind.Printable)
                    {
                        foreach (FilamentId c in Components(f.Value))
                        {
                            heads.Add(filaments.ToolOf(c).Value);
                            usedFilaments.Add(c.Value);
                        }
                    }
                }

                // 修饰体可能用到的区域耗材并入"用到"与喷头（H_used 按"可能用到"静态计入）：
                // 否则修饰体耗材的冷却键会被当作未用而放宽（UnusedFilamentCooling 前提），喷头检查也会漏头。
                if (!unknown)
                {
                    foreach (int f0 in regionConfigs.ObjectFilaments[o])
                    {
                        foreach (FilamentId c in WithSlotComponents([new FilamentId(f0)], mixedSlots))
                        {
                            heads.Add(filaments.ToolOf(c).Value);
                            usedFilaments.Add(c.Value);
                        }
                    }
                }

                objectHeads[o] = unknown ? [] : [.. heads];

                // 涂到的颜色所在的头同样计入网格规划用到的头：原版涂色区域按颜色耗材建打印区域、参与独立层高规划与按区域合层
                // 〔Lix 3bd21e04 PrintApply.cpp painting_extruders；PrintObject.cpp region_layer_height_multiplier〕。只用于 H_used（P2 网格规划）。
                var planned = new SortedSet<int>(heads);
                if (!unknown && config.FilamentCount > 1)
                {
                    foreach (Part part in obj.Parts)
                    {
                        if (part.Kind != PartKind.Printable || part.Mesh.PaintColor is null)
                        {
                            continue;
                        }

                        // 只要涂到的状态集合（逐叶求的结果相同），不解出叶的几何
                        IReadOnlyList<bool> usedStates = PaintTree.UsedStates(part);
                        for (int state = 1; state < usedStates.Count && state <= idLimit; state++)
                        {
                            if (usedStates[state])
                            {
                                foreach (FilamentId c in Components(new FilamentId(state - 1)))
                                {
                                    planned.Add(filaments.ToolOf(c).Value);
                                }
                            }
                        }
                    }
                }

                // 各区域按用途六键叠加之后的用途耗材所在头同样计入：原版的区域倍数按用途耗材的首选层高求〔Lix 3bd21e04 PrintObject.cpp〕，
                // 只经用途耗材用到的头有首选层高时同样合层。按"可能用到"计；虚拟混色号不计。
                if (!unknown)
                {
                    foreach (int f in regionConfigs.ObjectRoleFilaments[o])
                    {
                        if (f < config.FilamentCount)
                        {
                            planned.Add(filaments.ToolOf(new FilamentId(f)).Value);
                        }
                    }
                }

                printableHeads[o] = unknown || !HasPrintableInstance(obj) ? [] : [.. planned];

                // 物体用到的逻辑耗材〔Lix Snapmaker_Orca.cpp：各体积 get_extruders()〕：零件、修饰体与涂色的颜色。
                var fils = new SortedSet<int>();
                for (int p = 0; p < obj.Parts.Count; p++)
                {
                    if (partFilaments.Find(o, p, out _) is FilamentId pf && pf.Value < idLimit)
                    {
                        foreach (FilamentId c in Logical(pf))
                        {
                            fils.Add(c.Value);
                        }
                    }

                    if (obj.Parts[p].Kind == PartKind.Printable && obj.Parts[p].Mesh.PaintColor is not null && config.FilamentCount > 1)
                    {
                        IReadOnlyList<bool> usedStates = PaintTree.UsedStates(obj.Parts[p]); // 状态集合，不解几何
                        for (int state = 1; state < usedStates.Count && state <= idLimit; state++)
                        {
                            if (usedStates[state])
                            {
                                foreach (FilamentId c in Logical(new FilamentId(state - 1)))
                                {
                                    fils.Add(c.Value);
                                }
                            }
                        }
                    }
                }

                if (o < regionConfigs.ObjectFilaments.Length)
                {
                    fils.UnionWith(regionConfigs.ObjectFilaments[o]);
                }

                objectFilaments[o] = unknown ? [] : [.. fils];
            }

            // 冷却键中不可解析、且全部属于未用耗材的元素照原文承载，不判为不支持，改记信息码 I-CFG-UNUSED-INVALID（不进 warnings.json；读文档时的 W-CFG-UNPARSED 照旧保留）。
            // 不改写 config 已封定的原因。逐物体 / 零件重新展开的配置同样按各自的展开结果放宽（它们的原因含基础层的原因，不放宽就会把这里去掉的原因加回来）。
            var unusedInfo = new ConfigDiagnostics();
            configReasons = UnusedFilamentCooling.Relax(config, usedFilaments, configReasons, unusedInfo);

            // U_all 与塔高界。喷头检查与 MACRO 按物体的 U_all。
            var filamentHeads = new int[config.FilamentCount];
            for (int f = 0; f < filamentHeads.Length; f++)
            {
                filamentHeads[f] = filaments.ToolOf(new FilamentId(f)).Value;
            }

            (int[] usedAll, int[][] usedPerObject) = SupportFilamentSets.UsedAll(scene, effective, config.FilamentCount, filamentHeads, mixed);
            (usedAll, usedPerObject) = SupportFilamentSets.WithRoles(usedAll, usedPerObject, regionConfigs.ObjectRoleFilaments);

            // 尺寸校准的来源划分：与 U_all 同一遍历、同一次序逐步记（混色展开、用途耗材、混色槽、擦拭塔）。只在带了可用的表时求。
            (int[][] Own, int[][] Other, int[] Plate)? dimSources = null;
            if (dimcal is { Table.Problem: null })
            {
                (int[][] own, int[][] other, int[] plateUse) = SupportFilamentSets.UsedBySource(scene, effective, config.FilamentCount, filamentHeads, mixed);
                for (int o = 0; o < own.Length; o++)
                {
                    if (o < regionConfigs.ObjectOwnRoleFilaments.Length)
                    {
                        own[o] = [.. own[o].Union(regionConfigs.ObjectOwnRoleFilaments[o]).Order()];
                        other[o] = [.. other[o].Union(regionConfigs.ObjectOtherRoleFilaments[o]).Order()];
                    }

                    if (mixedSlots is not null)
                    {
                        own[o] = WithSlotIds(own[o], mixedSlots);
                        other[o] = WithSlotIds(other[o], mixedSlots);
                    }
                }

                dimSources = (own, other, mixedSlots is null ? plateUse : WithSlotIds(plateUse, mixedSlots));
            }
            if (mixedSlots is not null)
            {
                // U_all 与逐物体集合并入混色槽的分量〔Lix 3bd21e04：PrintApply.cpp；逐件 Print.cpp〕：
                // 子层与整层解析都换成分量打印，换刀设置、塔与头检查按分量。槽号本身保留（原版 used_filament_set 同）。
                usedAll = WithSlotIds(usedAll, mixedSlots);
                for (int o = 0; o < usedPerObject.Length; o++)
                {
                    usedPerObject[o] = WithSlotIds(usedPerObject[o], mixedSlots);
                }
            }

            // 物体所用耗材数〔Lix 3bd21e04 Print.cpp object_extruders：各区域的用途耗材、各体积 get_extruders、高度范围的 extruder〕：
            // 零件、修饰体、涂色与用途耗材的并集（用途耗材不看墙数、密度是否为 0）。逐层自定义 G-code 判打印模式用。
            CustomGcodeInfo? customGcodes = scene.SelectedCustomGcodes;
            var objectFilamentSet = new SortedSet<int>();
            for (int o = 0; o < objectFilaments.Length; o++)
            {
                objectFilamentSet.UnionWith(objectFilaments[o] ?? []);
                if (o < regionConfigs.ObjectRoleFilaments.Length)
                {
                    objectFilamentSet.UnionWith(regionConfigs.ObjectRoleFilaments[o]);
                }
            }

            int objectFilamentCount = objectFilamentSet.Count;

            for (int o = 0; o < objectHeads.Length; o++)
            {
                if (objectHeads[o].Count == 0)
                {
                    continue; // 零件耗材无效：保持"喷头未知"（OBJECT_HEADS_UNKNOWN）
                }

                var heads = new SortedSet<int>(objectHeads[o]);
                foreach (int f in usedPerObject[o])
                {
                    heads.Add(filaments.ToolOf(new FilamentId(f)).Value);
                }

                objectHeads[o] = [.. heads];
            }

            (long? h0, long? h) = LayerHeights(config, dimensions, plateContext);
            // 指到虚拟号的零件不算"简单零件"（逐层解析，看不出确定的换刀；H_lo 只会更低）。
            (long? towerUpper, long? towerLower) = SupportFilamentSets.TowerHeights(prepared, scene, effective, h0, h,
                (o, p) => partFilaments.Find(o, p, out _) is FilamentId tf && tf.Value < config.FilamentCount ? tf : null);

            // 塔位夹回可打印区（照原版命令行在切片前改写所选盘的塔位〔Lix：Snapmaker_Orca.cpp〕）：坐标改变时在两组层最上面
            // 各叠一层塔位（只替换所选盘的元素），重求生效配置与展开配置；P2 预查、P7t、P8 配置块都读到夹取后的值。夹取只改塔坐标，此前派生的量与之无关。
            // 原版不论是否移动都写回 float 值，配置块按写回值输出；两组层都以生效配置的向量为底（原版写回整份配置，配置块照它写）。
            // Worker 的 slice 不夹（<paramref name="clampTower"/> 为假）：原版 Worker 切片在桥接层直接 apply → validate → process〔RC2 orca_bridge.cpp〕，
            // 只在 append / 编辑时夹塔位，作业摘要报配置原值〔RC1 JobReport.cpp〕；出界或压排除区由 P7t E-TC-002 与校验器拒切。
            ToolChange.TowerClamp? towerClamp = !clampTower ? null : ToolChange.TowerClampPlanner.Plan(effective, plateContext, scene, prepared.Objects, regionConfigs.ObjectLayers, config.FilamentCount, mixed);
            if (towerClamp is not null
                && TowerClampLayer(towerClamp, effective, layers[^1]) is { } clampLayer
                && TowerClampLayer(towerClamp, effective, projectLayers[^1]) is { } projectClampLayer)
            {
                layers.Add(clampLayer);
                projectLayers.Add(projectClampLayer);
                effective = ConfigLayering.Resolve(layers);
                config = ConfigExpansion.Build(effective);
                projectConfig = ConfigExpansion.Build(ConfigLayering.Resolve(projectLayers));
            }
            else
            {
                towerClamp = null;
            }

            // 擦拭塔自动避让：上一次运行的 P2 选出了新塔位，在夹取之后、关塔之前照夹取的写法叠一层塔位覆盖，
            // 此后 P2 预查、P7t、裙边、P8 配置块都读到新塔位。层建不出（塔位键读不出）时不覆盖，照原塔位切（P2 不再避让）。
            if (towerRelocation is not null
                && TowerPositionLayer(towerRelocation.PlateIndex, towerRelocation.ToX, towerRelocation.ToY, effective, layers[^1]) is { } relocationLayer
                && TowerPositionLayer(towerRelocation.PlateIndex, towerRelocation.ToX, towerRelocation.ToY, effective, projectLayers[^1]) is { } projectRelocationLayer)
            {
                layers.Add(relocationLayer);
                projectLayers.Add(projectRelocationLayer);
                effective = ConfigLayering.Resolve(layers);
                config = ConfigExpansion.Build(effective);
                projectConfig = ConfigExpansion.Build(ConfigLayering.Resolve(projectLayers));
            }
            else
            {
                towerRelocation = null;
            }

            // 原版 normalize_fdm_2 关塔〔Lix 3bd21e04：PrintConfig.cpp、PrintApply.cpp〕：在塔位夹取之后（原版命令行先夹取再 apply），两组层最上面各叠一层 enable_prime_tower = 0，
            // 重求生效配置与展开配置；此后各阶段、模板与配置块都读到关塔后的值。塔位前置判定随之重求。
            int[]? printFilaments = SupportFilamentSets.PrintFilaments(scene, effective, config.FilamentCount, filamentHeads, mixed);
            if (PrimeTowerNormalizedOff(effective, printFilaments, scene.Objects.Count)
                && PrimeTowerOffLayer(layers[^1]) is { } towerOffLayer
                && PrimeTowerOffLayer(projectLayers[^1]) is { } projectTowerOffLayer)
            {
                layers.Add(towerOffLayer);
                projectLayers.Add(projectTowerOffLayer);
                effective = ConfigLayering.Resolve(layers);
                config = ConfigExpansion.Build(effective);
                projectConfig = ConfigExpansion.Build(ConfigLayering.Resolve(projectLayers));
                towerPrecondition = TowerPositionErrors(effective, plateContext);
                // 区域与物体视图按关塔后的配置层重建（单耗材也重建）：enable_prime_tower 是打印级键，原版筏 / 支撑间隙按物体层高取整的判据读关塔后的值
                // 〔Lix 3bd21e04 Slicing.cpp〕；只靠用途键成为多色的件被关塔时 P2（SUPPORT_TOWERLESS 等）与支撑层规划同样读到关塔。
                // 诊断、导入记录与原因已由第一次构建给出，重建只换表（导入记录另用一份，不重复写入 report.json）。
                regionConfigs = BuildRegions(effective, config, new ImportReport(), []);
            }

            // 逐层换料〔Lix 3bd21e04 ToolOrdering.cpp〕：物理耗材数 > 1、物体所用耗材只有 1 个、盘的 mode 为 MultiAsSingle 时起作用；
            // 只在全部物体一起排工具序时（按层，或有塔的逐件）——无塔的逐件用物体自己的 ToolOrdering，不取换料条目。在关塔归一之后判。
            bool byObjectSeq = effective.Get("print_sequence") is { IsUnparsed: false, Count: > 0 } seqKey && seqKey.Texts[0].Trim().Trim('"') == "by object";
            Slicing.LayerToolChanges? toolChanges = config.FilamentCount > 1 && objectFilamentCount == 1 && customGcodes is { Mode: CustomGcodeMode.MultiAsSingle }
                && (!byObjectSeq || WipeTowerPosition.TowerBuilt(WipeTowerPosition.ParseEnable(effective.Get(WipeTowerPosition.EnableKey)?.LineText()), printFilaments?.Length ?? 2,
                    Stages.WrappingDetection.ForcesTower(effective.Get(Stages.WrappingDetection.SwitchKey)?.LineText(), effective.Get(Stages.WrappingArea.Key)?.LineText())))
                ? Slicing.LayerToolChanges.Of(customGcodes, mixed?.Total ?? config.FilamentCount)
                : null;

            // 擦拭塔指定耗材〔Lix：Print.cpp extruders()〕：开塔、1 ≤ w ≤ 耗材数且本件多于 1 个耗材时，U_all 并入 w。
            // P2 塔预检的事件上界、首次使用与初始换刀都按并入后的集合。在关塔归一之后判（归一关塔则不并入）。
            // "是否生效"与"是否插入"分开：生效即记为尺寸校准的盘级来源，不在 U_all 时才插入。
            if (usedAll.Length > 1
                && WipeTowerPosition.ParseEnable(effective.Get(WipeTowerPosition.EnableKey)?.LineText()) == true
                && effective.Get("wipe_tower_filament")?.LineText() is string wtfText
                && int.TryParse(wtfText.Trim().Trim('"'), System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out int wtf)
                && wtf >= 1 && wtf <= config.FilamentCount
                && effective.Get("nozzle_diameter")?.LineText() is string ndText && wtf <= ndText.Split(',').Length)   // w > 头数照原版归零
            {
                if (Array.IndexOf(usedAll, wtf - 1) < 0)
                {
                    var withW = new SortedSet<int>(usedAll) { wtf - 1 };
                    usedAll = [.. withW];
                }

                if (dimSources is { } ds && Array.IndexOf(ds.Plate, wtf - 1) < 0)
                {
                    dimSources = (ds.Own, ds.Other, [.. new SortedSet<int>(ds.Plate) { wtf - 1 }]);
                }
            }

            // 塔位盘向量越界而不用擦拭塔：配置块照原版写第 0 个元素，发信息码 I-TC-WTPOS-FALLBACK（每个越界的键一条，不进 warnings.json）。
            // 用到塔时的 W-TC-014 由 P2 发出；"用到"按 U_all，与 P2 同一判定；按关塔归一后的开关。
            WipeTowerPosition.Reading towerPosition = WipeTowerPosition.Read(effective, plateContext);
            if (!WipeTowerPosition.TowerBuilt(WipeTowerPosition.ParseEnable(effective.Get(WipeTowerPosition.EnableKey)?.LineText()), usedAll.Length,
                Stages.WrappingDetection.ForcesTower(effective.Get(Stages.WrappingDetection.SwitchKey)?.LineText(), effective.Get(Stages.WrappingArea.Key)?.LineText())))
            {
                foreach (Messages.MessageText m in WipeTowerPosition.FallbackInfoMessages(towerPosition))
                {
                    diagnostics.Add((TcCodes.IWtPosFallback, m));
                }
            }

            // 混色暂行判定（MIX_UNSUPPORTED_INTERIM），上方已判；槽位式混色槽用到时不再另拒。
            extraReasons.AddRange(mixReasons);
            // 出厂表：收下的表给 TCO 头的固件标签与 S7 时间模型的参数，其余按内置 U1 档案（作业函数视同无表）；不收即回退。
            if (machineCalibration is not null && CalibrationFileReason(machineCalibration, effective) is { } calibrationReason)
            {
                extraReasons.Add(calibrationReason);
            }

            // 缺键的统一出口：读集 = 正式装配各阶段的声明键 + P8 模板键；
            // 有约定值的记 W-CFG-ASSUMED，(absent) 不记，其余交 P2（判定行 subject 按该行，否则 KEY_MISSING_NO_CONVENTION）。
            // 在 SafetyFirst 的 try 之内、配置读入与静态 R2 判定之后；只往 P2 原因表追加，不新增早退。
            var keyMissingDiags = new ConfigDiagnostics();
            IReadOnlyList<string> missingReadKeys = KeyMissing.Check(config, M4StageBodies.ReadKeys(dimensions), ProjectScope, keyMissingDiags);
            AddConfigWarnings(keyMissingDiags, diagnostics);

            // 键目录检查：取非默认值的"未生效"键出黄色 W-NOTAPPLIED.setting_ignored；未编目键在自检严格模式（测试 / CI）抛内部错误，
            // 生产出黄色 W-NOTAPPLIED.uncatalogued_key、照常切片。只往诊断表追加，不改出件。
            AddCatalogWarnings(KeyCatalog.Check(effective, LocalSettings(scene)), diagnostics);

            // 较新版本工程的兜底（D-CFG-015 第 3 节）：本引擎不认识而丢掉的键逐个出黄色 W-NOTAPPLIED.uncatalogued_key，照常切片、不改退出码。
            AddUnrecognizedWarnings(importReport, effective, diagnostics);

            var differing = new SortedSet<string>(StringComparer.Ordinal);
            configReasons.AddRange(ModelSettingTypeReasons(scene, importReport));
            configReasons.AddRange(PerPartDifferences(scene, layers, effective, importReport, differing, diagnostics, usedFilaments, unusedInfo, readKeys.RegionClassA));

            // 区域配置表各项的展开原因与叠加错误（同逐零件层的收集与放宽口径）；修饰体上不同于父区域的 C 类键判 PER_PART_SETTINGS。
            for (int e = 1; e < regionConfigs.Entries.Count; e++)
            {
                ExpandedConfig x = regionConfigs.Entries[e];
                configReasons.AddRange(UnusedFilamentCooling.Relax(x, usedFilaments, x.UnsupportedReasons, unusedInfo));
            }

            configReasons.AddRange(regionConfigs.LayerErrors);
            differing.UnionWith(regionConfigs.DifferingRegionKeys);
            var infoSeen = new HashSet<string>(StringComparer.Ordinal);
            foreach (ConfigDiagnostic d in unusedInfo.InOrder)
            {
                Messages.MessageText message = d.Message ?? throw new InvalidOperationException("internal error: " + d.Code + " without a message table variant (S-MSG-001)");
                if (infoSeen.Add(message.Text))
                {
                    diagnostics.Add((d.Code, message));
                }
            }

            // 收缩判定；带可用的表时由尺寸校准计划决定整板收缩率，第二遍沿用第一遍的判定。
            ShrinkCompensation.Decision shrinkDecided = ShrinkDecision(config, dimensions, plateContext, filaments, usedAll);
            DimensionCalibrationPlan? dimPlan = null;
            string? dimFacts = null;
            if (dimcal is not null)
            {
                if (dimcal.Table.Problem is { } tableProblem)
                {
                    dimPlan = DimensionCalibrationPlanner.Invalid(tableProblem, shrinkDecided);
                }
                else
                {
                    var dx = new DimensionCalibrationInputs(scene, projectObjects, tableProjects, regionConfigs, mixed, mixedSlots, filaments, config.FilamentCount,
                        effective.Get("nozzle_diameter") is { IsUnparsed: false, Count: > 0 } nozzles ? nozzles.Count : 1, effective, usedAll, usedPerObject,
                        dimSources!.Value.Own, dimSources.Value.Other, dimSources.Value.Plate, ShrinkValues(config, dimensions, plateContext, filaments), shrinkDecided);
                    if (dimcal.Inject is { } secondPass)
                    {
                        dimFacts = DimensionCalibrationPlanner.Facts(dx) + (DimCalFactsFault.Value ? "!" : string.Empty);
                        shrinkDecided = secondPass.Decided;
                    }
                    else
                    {
                        DimCalPlanFault.Value?.Invoke();
                        dimPlan = DimensionCalibrationPlanner.Build(dimcal.Table, dx);
                        if (dimPlan.InternalMismatch)
                        {
                            return SafetyFirst(M4InputsResult.FailDimCal("filament sources do not add up to the used-filament sets", diagnostics, importReport));
                        }

                        dimFacts = dimPlan.Facts;
                        shrinkDecided = dimPlan.Decided;
                    }
                }
            }

            ModelFeatures features = scene.Features;
            bool towerObjectAvoid = SwitchOn(effective, Stages.TowerPreCheck.ObjectAvoidKey);
            var support = new SupportInputs
            {
                ConfigReasons = [.. MapReasons(ConfigUnsupportedReason.Merge(configReasons), effective), .. extraReasons],
                ObjectHeads = objectHeads,
                ObjectPrintableHeads = printableHeads,
                ObjectFilaments = objectFilaments,
                ObjectRegionPitch = [.. Enumerable.Range(0, scene.Objects.Count).Select(o => o < regionConfigs.ObjectRegionPitch.Length ? regionConfigs.ObjectRegionPitch[o] : null)],
                UsedFilaments = [.. usedFilaments],
                FilamentHeads = FilamentHeadsOf(filaments, config.FilamentCount),
                UsedFilamentsAll = usedAll,
                EffectiveFilamentMap = filaments,
                ManualMapBeforeRegroup = manualMapBeforeRegroup,
                TowerHeightUpperNm = towerUpper,
                TowerHeightLowerNm = towerLower,
                KeysDifferingAcrossParts = [.. differing],
                MissingReadKeys = missingReadKeys,
                MachineDockZoneYMinNm = MachineProfileSelection.DockZoneYMinNmForJob(PrinterModel(effective), null),
                MachineMaxAccel = MachineProfileSelection.MaxAccelForJob(PrinterModel(effective), null), // 收下的出厂表视同无表，不收时整单回退；TEMPLATE_ACCEL_OVER_LIMIT 的 P2 静态判
                // 模型特征由导入器给出；整个工程判定，不按盘细分（偏严）。
                HasLayerHeightProfile = features.HasLayerHeightProfile,
                HasLayerConfigRanges = features.HasLayerConfigRanges,
                RangeHeights = regionConfigs.RangeHeights,
                HasUnusableLayerHeightProfile = features.HasUnusableLayerHeightProfile,
                LayerProfiles = regionConfigs.LayerProfiles,
                ProbeMinLayers = regionConfigs.ProbeMinLayers,
                ObjectLayers = regionConfigs.ObjectLayers,
                TowerClamp = towerClamp is { Moved: true } ? towerClamp : null,
                TowerRelocation = towerRelocation,
                // 避让物体缺省不做（照官方 2.4.1）：只在宿主开关 u1tco_tower_object_avoid = 1 时避让。
                TowerAvoidSearch = avoidTower && towerRelocation is null && towerObjectAvoid,
                TowerHeadAvoidSearch = avoidTower && towerRelocation is null,
                TowerObjectAvoid = towerObjectAvoid,
                // 转换工程的一次性挪塔（D-TWC-008 0.2 第 3 节）：挪过一次（towerRelocation 非空）之后不再挪。
                TowerAvoidOnce = avoidTower && towerRelocation is null && SwitchOn(effective, Stages.TowerPreCheck.AvoidOnceKey),
                // P7t 按实际塔移进可打印区：缺省随 avoidTower；P2 避让过物体的那次仍可再移一次。
                TowerFitSearch = (fitTower ?? avoidTower) && (towerRelocation is null || towerRelocation.AllowsFitFollowUp),
                TowerEstimate = towerRelocation is not null && towerClamp is not null ? towerClamp with { ToX = towerRelocation.ToX, ToY = towerRelocation.ToY } : towerClamp, // 缠绕检测按实际塔位
                FeatureEvidence = features.Evidence,
                HasPainting = features.HasPainting,
                HasSupportPainting = features.HasSupportPainting,
                HasFuzzyPainting = features.HasFuzzyPainting,
                HasSeamFeatures = features.HasSeamData,
                HasSupportBlockers = features.HasSupportBlockers,
                HasSupportEnforcers = features.HasSupportEnforcers,
                HasUnknownPartTypes = features.HasUnknownPartTypes,
                HasModifiers = features.HasModifiers,
                ModifierBlockers = regionConfigs.ModifierBlockers,
                SpiralMultiMaterial = SpiralWithSlots(regionConfigs.SpiralMultiMaterial, effective, scene, usedPerObject, mixedSlots),
                MixedSlots = mixedSlots,
                InstanceCount = scene.Objects.Sum(o => o.Instances.Count),
                PrintableInstanceCount = scene.Objects.Sum(o => o.Instances.Count(i => i.Printable)),
                InstancePrintable = [.. scene.Objects.Select(o => (IReadOnlyList<bool>)[.. o.Instances.Select(i => i.Printable)])],
                HasObjectWithOnlyNegativeVolumes = AnyObjectWithoutPrintableOrModifier(scene), // Unknown 零件按"可能是负体积"处理
                HasInstanceWithoutPrintablePart = AnyObjectWithoutPrintable(scene),             // Unknown 零件按"不可打印"处理
                BedFit = bedFit,
                ShrinkDecided = shrinkDecided,
                ShrinkApplied = shrink?.Applied,
                ShrinkUnscaledHeightsNm = shrink?.UnscaledHeightsNm,
                HasPauseEvents = HasCustomGcodeType(customGcodes, CustomGcodeItem.PausePrint),     // 盘上有暂停条目
                HasCustomGcodeEvents = HasCustomGcodeType(customGcodes, CustomGcodeItem.Template), // 有模板条目
            };

            if (mixed is not null)
            {
                // 分组图案的填充取最内墙圈：按区域表项的 wall_loops（原版 region.config().wall_loops.value）。
                RegionConfigTable finalRegions = regionConfigs;
                mixed.SurfaceEmboss = MixGuard.SurfaceEmbossObjects(scene, mixed.Physical, mixed.Total);
                mixed.WallLoopsOf = r => r.Index >= 0 && r.Index < finalRegions.Entries.Count
                    && finalRegions.Entries[r.Index].Effective.Get("wall_loops") is { IsUnparsed: false, Count: > 0 } wl
                    && int.TryParse(wl.Texts[0].Trim().Trim('"'), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int n) ? n : 1;
            }

            var output = new M4ConfigOutput
            {
                Config = config,
                ProjectConfig = projectConfig,
                Filaments = filaments,
                PartFilaments = partFilaments,
                Support = support,
                Dimensions = dimensions,
                Task = task with
                {
                    FirmwareMaxAccel = MachineProfileSelection.MaxAccelForJob(PrinterModel(effective), null), // K_a
                    CustomGcodes = customGcodes,
                    ObjectFilamentCount = objectFilamentCount,
                    ProjectSchemaVersion = projectSchemaVersion,
                },
                Plate = plateContext,
                RegionConfigs = regionConfigs,
                Mixed = mixed,
                MixedSlots = mixedSlots,
                ToolChanges = toolChanges,
                NativeStatus = NativeStatus.FromScene(scene, effective),
                OutputName = OutputNameOf(scene, plate, imported.PlateSettings.TryGetValue(plate, out IReadOnlyList<KeyValuePair<string, string>>? plateMeta) ? plateMeta : []),
            };
            return M4InputsResult.Ok(prepared, output, diagnostics, importReport, projectObjects, shrinkKept, tableProjects, dimPlan, dimFacts);
        }
#pragma warning disable CA1031 // 只为塔位前置条件先报 5；未命中时不捕获（异常过滤器为假，原样传出）。
        catch (Exception ex) when (ex is not OperationCanceledException and not KeyCatalog.UncataloguedKeyException && towerPrecondition.Count > 0) // 键目录严格自检照样抛出
#pragma warning restore CA1031
        {
            return SafetyFirst(M4InputsResult.Fail(70, [("E-INTERNAL", Messages.MessageTable.Text("E-INTERNAL.detail", ("detail", ex.GetType().Name + " in P0/P1")))], diagnostics, importReport));
        }
    }

    private const int ExitCode4 = 4;

    private static ShrinkCompensation.Decision ShrinkDecision(ExpandedConfig config, ConfirmedDimensions dimensions, PlateContext plate, FilamentMap map, IReadOnlyList<int> usedAll)
    {
        ConfigReadDeclaration decl = ConfigReadDeclaration.Create(
            "P1 input adapter", [(ShrinkCompensation.Keys[0], ConfigAccess.Typed), (ShrinkCompensation.Keys[1], ConfigAccess.Typed)], [], dimensions);
        var view = new ConfigView(config, decl, new TaskInputs(RunMode.Cli), 0, plate);
        return ShrinkCompensation.Decide(view, map, usedAll, config.FilamentCount);
    }

    private static (double[] Xy, double[] Z)? ShrinkValues(ExpandedConfig config, ConfirmedDimensions dimensions, PlateContext plate, FilamentMap map)
    {
        ConfigReadDeclaration decl = ConfigReadDeclaration.Create(
            "P1 input adapter", [(ShrinkCompensation.Keys[0], ConfigAccess.Typed), (ShrinkCompensation.Keys[1], ConfigAccess.Typed)], [], dimensions);
        var view = new ConfigView(config, decl, new TaskInputs(RunMode.Cli), 0, plate);
        return ShrinkCompensation.Values(view, map, config.FilamentCount, out _);
    }

    /// <summary>换床平移量：所选盘实例（nm，盘内坐标）与各盘塔位（mm，双精度，原版逐盘的 <c>wipe_offset</c>，下标为盘序号 − 1）。</summary>
    private sealed record BedShift(long X, long Y, (double X, double Y)[] Tower);

    /// <summary>
    /// 换床平移〔Lix Snapmaker_Orca.cpp translate_models、check_plate_wipe_tower〕：逐盘求盘内平移，
    /// 1 为新旧床中心之差（各盘相同），2 为 <see cref="PlateContentShift"/>（各盘按各自内容，与原版同在读入时、按工程配置求）。所选盘两值都为 0 且各盘塔位都不动时 null。
    /// </summary>
    private static BedShift? BedChangeShift(Scene imported, int plate, PlateOrigin.BedChange bed, Func<int, Scene> plateScene, EffectiveConfig global, int filamentCount)
    {
        int count = Math.Max(imported.Plates.Count, plate);
        var tower = new (double X, double Y)[count];
        for (int k = 0; k < count; k++)
        {
            tower[k] = bed.Shrink == 1
                ? ((bed.CurW / 2.0) - (bed.OldW / 2.0), (bed.CurD / 2.0) - (bed.OldD / 2.0))
                : PlateContentShift(plateScene(k + 1), PlateContext.Of(k + 1), bed, global, PlateByObject(imported, k + 1, global), filamentCount);
        }

        (double dx, double dy) = tower[plate - 1];
        if (dx == 0 && dy == 0 && Array.TrueForAll(tower, t => t == default))
        {
            return null;
        }

        ConversionResult nx = LengthConversion.FromMm(dx), ny = LengthConversion.FromMm(dy);
        // 坐标已经过放置检查，平移量超出 nm 范围不会出现；万一出现不平移，交越床判定。
        return !nx.IsOk || !ny.IsOk ? null : new BedShift(nx.Value, ny.Value, tower);
    }

    private static bool PlateByObject(Scene imported, int plate, EffectiveConfig global)
    {
        string? own = null;
        if (imported.PlateSettings.TryGetValue(plate, out IReadOnlyList<KeyValuePair<string, string>>? kvs))
        {
            foreach (KeyValuePair<string, string> kv in kvs)
            {
                own = kv.Key == "print_sequence" ? kv.Value.Trim() : own;
            }
        }

        return own is "by object" or "by layer"
            ? own == "by object"
            : global.Get("print_sequence") is { IsUnparsed: false, Count: > 0 } v && v.LineText().Trim().Trim('"') == "by object";
    }

    /// <summary>
    /// 换床取 2 时一个盘的盘内平移（mm）：目标中心 − 盘内容包围盒中心。包围盒为盘上各实例（不分可打印）模型零件的包围盒并上塔估算盒
    /// （起点 (x − 裙宽, y)、终点 (x + 宽 + 裙宽, y + 深)）；盘上没有实例时照原版取空包围盒（中心与尺寸为 0）。目标中心 ((W′ + 排除区宽)/2, (D′ + 排除区深)/2)，
    /// 各头公共区中心非 0 时取之，否则有排除区而包围盒放不下 W′ − 排除区宽时取 W′/2（深同）。
    /// </summary>
    private static (double X, double Y) PlateContentShift(Scene scene, PlateContext plate, PlateOrigin.BedChange bed, EffectiveConfig effective, bool byObject, int filamentCount)
    {
        double dx, dy;
        {
            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
            var plateObjects = new List<ToolChange.TowerClampPlanner.PlateObject>();
            for (int o = 0; o < scene.Objects.Count; o++)
            {
                ModelObject obj = scene.Objects[o];
                double height = 0;
                for (int i = 0; i < obj.Instances.Count; i++)
                {
                    Instance inst = obj.Instances[i];
                    long sx = inst.PlateShiftNm?.X ?? 0, sy = inst.PlateShiftNm?.Y ?? 0;
                    long zMin = long.MaxValue, zMax = long.MinValue;
                    for (int p = 0; p < obj.Parts.Count; p++)
                    {
                        Part part = obj.Parts[p];
                        if (part.Kind != PartKind.Printable)
                        {
                            continue;
                        }

                        PlacedMesh m = Placement.Place(part.Mesh.Coordinates, part.Mesh.Triangles, part.Subset, part.Mesh.NmPerUnit, part.PlacementChain(inst), out PlacementError error, out int vertex, out int axis, translationInMm: part.Mesh.TranslationInMm)
                            ?? throw SlicePreparation.PlacementFailure(error, vertex, axis, o, i, p, obj, part);
                        foreach (Geo.Point3 v in m.Vertices)
                        {
                            minX = Math.Min(minX, (v.X + sx) / 1e6);
                            minY = Math.Min(minY, (v.Y + sy) / 1e6);
                            maxX = Math.Max(maxX, (v.X + sx) / 1e6);
                            maxY = Math.Max(maxY, (v.Y + sy) / 1e6);
                            zMin = Math.Min(zMin, v.Z);
                            zMax = Math.Max(zMax, v.Z);
                        }
                    }

                    height = zMax < zMin ? height : Math.Max(height, (zMax - zMin) / 1e6);
                }

                long? own = null;
                foreach (KeyValuePair<string, string> kv in obj.Settings)
                {
                    if (kv.Key == "layer_height" && ConfigNumber.TryParseDouble(kv.Value.Trim(), out double lh) && LengthConversion.FromMm(lh) is { IsOk: true } lhNm)
                    {
                        own = lhNm.Value; // 同键取最后一项
                    }
                }

                plateObjects.Add(new ToolChange.TowerClampPlanner.PlateObject(new ObjectIndex(o), obj.Name, height, own));
            }

            // 塔：原版只看 wipe_tower_x 在不在、可打印实例数、逐对象打印与本盘耗材数（或平滑延时摄影），不看 enable_prime_tower。
            if (BedChangeTower(scene, plate, effective, byObject, plateObjects, filamentCount) is var (wx, wy, tw, td, brim))
            {
                minX = Math.Min(minX, wx - brim);
                minY = Math.Min(minY, wy);
                maxX = Math.Max(maxX, wx + tw + brim);
                maxY = Math.Max(maxY, wy + td);
            }

            if (minX > maxX)
            {
                (minX, minY, maxX, maxY) = (0, 0, 0, 0); // 空盘：原版 BoundingBoxf3 缺省值
            }

            double exclW = 0, exclD = 0;
            if (bed.CurrentExclude.Length >= 8)
            {
                exclW = bed.CurrentExclude[4] - bed.CurrentExclude[0];
                exclD = bed.CurrentExclude[5] - bed.CurrentExclude[1];
            }

            (int sharedX, int sharedY) = SharedCenter(effective, bed.CurW, bed.CurD);
            double tx = (bed.CurW + exclW) / 2, ty = (bed.CurD + exclD) / 2;
            if (sharedX != 0)
            {
                tx = sharedX;
            }
            else if (exclW > 0 && maxX - minX > bed.CurW - exclW)
            {
                tx = bed.CurW / 2.0;
            }

            if (sharedY != 0)
            {
                ty = sharedY;
            }
            else if (exclD > 0 && maxY - minY > bed.CurD - exclD)
            {
                ty = bed.CurD / 2.0;
            }

            dx = tx - ((minX + maxX) * 0.5);
            dy = ty - ((minY + maxY) * 0.5);
        }

        return (dx, dy);
    }

    /// <summary>
    /// 换床平移的塔估算盒（mm，盘内坐标）〔Lix Snapmaker_Orca.cpp check_plate_wipe_tower〕：没有 <c>wipe_tower_x</c>、没有可打印实例、
    /// 逐对象打印且多于一个可打印实例、本盘耗材不多于 1 个且不是平滑延时摄影、坐标读不出时没有塔（null）。
    /// </summary>
    private static (double X, double Y, double W, double D, double Brim)? BedChangeTower(Scene scene, PlateContext plate, EffectiveConfig effective, bool byObject, List<ToolChange.TowerClampPlanner.PlateObject> objects, int filamentCount)
    {
        if (effective.Get(WipeTowerPosition.XKey) is not { IsUnparsed: false, Count: > 0 } || effective.Get(WipeTowerPosition.YKey) is not { IsUnparsed: false, Count: > 0 })
        {
            return null;
        }

        int printable = 0;
        foreach (ModelObject o in scene.Objects)
        {
            foreach (Instance i in o.Instances)
            {
                printable += i.Printable ? 1 : 0;
            }
        }

        string? Text(string key) => effective.Get(key) is { IsUnparsed: false, Count: > 0 } v ? v.LineText().Trim().Trim('"') : null;
        if (printable <= 0 || (byObject && printable > 1))
        {
            return null;
        }

        if (ToolChange.TowerClampPlanner.Footprint(effective, scene, objects, filamentCount, null, out int count) is not var (f, _)
            || (count <= 1 && Text("timelapse_type") is not ("1" or "smooth")))
        {
            return null;
        }

        WipeTowerPosition.Reading r = WipeTowerPosition.Read(effective, plate);
        if (!r.Valid || r.X.Mm is not double x || r.Y.Mm is not double y)
        {
            return null;
        }

        return (x, y, f.Width, f.Depth, (float)f.BrimWidth);
    }

    /// <summary>
    /// 各头公共可打印区的中心（整数 mm）〔Lix Snapmaker_Orca.cpp〕：<c>extruder_printable_area</c> 组数与 <c>extruder_printable_height</c> 元素数相等且非 0 时，
    /// 从 {0, 0}–{W′, D′} 起逐组与该组点（取整到整数）的包围盒求交，中心 = (min + max) / 2（整数除法）；否则 (0, 0)。
    /// </summary>
    private static (int X, int Y) SharedCenter(EffectiveConfig effective, int curW, int curD)
    {
        string? area = effective.Get(Stages.ExtruderAreas.AreaKey) is { IsUnparsed: false, Count: > 0 } a ? a.LineText() : null;
        string? height = effective.Get(Stages.ExtruderAreas.HeightKey) is { IsUnparsed: false, Count: > 0 } h ? h.LineText() : null;
        if (string.IsNullOrWhiteSpace(area) || string.IsNullOrWhiteSpace(height))
        {
            return (0, 0);
        }

        string[] groups = area.Split(';', '#');
        int groupCount = groups.Length - (groups[^1].Trim().Trim('"').Length == 0 ? 1 : 0);
        if (groupCount <= 0 || groupCount != height.Split(',').Length)
        {
            return (0, 0);
        }

        long minX = 0, minY = 0, maxX = curW, maxY = curD;
        for (int g = 0; g < groupCount; g++)
        {
            // 空组的包围盒为 {0, 0}–{0, 0}（原版 BoundingBox 缺省值）。
            long gx0 = 0, gy0 = 0, gx1 = 0, gy1 = 0;
            bool first = true;
            foreach (string pt in PlateVector.Elements(groups[g].Trim().Trim('"')))
            {
                if (!ConfigTypes.TryParsePoint(pt, out double px, out double py)
                    || LengthConversion.FromMm(px) is not { IsOk: true } nx || LengthConversion.FromMm(py) is not { IsOk: true } ny)
                {
                    return (0, 0);
                }

                long ix = (long)Rounding.HalfUp(nx.Value, 1_000_000), iy = (long)Rounding.HalfUp(ny.Value, 1_000_000);
                (gx0, gy0, gx1, gy1) = first ? (ix, iy, ix, iy) : (Math.Min(gx0, ix), Math.Min(gy0, iy), Math.Max(gx1, ix), Math.Max(gy1, iy));
                first = false;
            }

            minX = Math.Max(minX, gx0);
            minY = Math.Max(minY, gy0);
            maxX = Math.Min(maxX, gx1);
            maxY = Math.Min(maxY, gy1);
        }

        return ((int)((minX + maxX) / 2), (int)((minY + maxY) / 2));
    }

    private static Scene ShiftInstances(Scene scene, long dx, long dy)
    {
        var objects = new List<ModelObject>(scene.Objects.Count);
        foreach (ModelObject obj in scene.Objects)
        {
            var instances = new List<Instance>(obj.Instances.Count);
            foreach (Instance inst in obj.Instances)
            {
                Geo.Point3 s = inst.PlateShiftNm ?? default;
                instances.Add(inst with { PlateShiftNm = new Geo.Point3(s.X + dx, s.Y + dy, s.Z) });
            }

            objects.Add(new ModelObject(obj.Id, obj.Name, obj.Parts, instances, obj.Settings, obj.HeightRanges, obj.LayerHeightProfile, obj.BrimPoints));
        }

        return new Scene(scene.Style, objects, scene.Plates, scene.Report, scene.Features, scene.PlateSettings, sourceFormat: scene.SourceFormat)
        {
            GeneratorApplication = scene.GeneratorApplication,
            GeneratorOrcaSlicer = scene.GeneratorOrcaSlicer,
            CustomGcodes = scene.CustomGcodes,
        };
    }

    /// <summary>
    /// 换床平移的塔位层〔Lix Snapmaker_Orca.cpp〕：两个盘向量键各写一份。原版逐盘（0 … 盘数 − 1）把 <c>get_at(盘)</c> 加该盘的
    /// 塔位平移后 <c>set_at</c>，照该次序模拟（越界的盘读到已平移的第 0 个元素，向量补到该长度）。层级与来源同 <see cref="MapLayer"/>；向量读不出时 null。
    /// </summary>
    private static ConfigLayer? BedChangeTowerLayer(BedShift shift, EffectiveConfig resolved, ConfigLayer top)
    {
        var od = new ConfigDiagnostics();
        ConfigDocument.Builder b = ConfigDocument.CreateBuilder();
        foreach ((string key, bool isX) in (ReadOnlySpan<(string, bool)>)[(WipeTowerPosition.XKey, true), (WipeTowerPosition.YKey, false)])
        {
            if (resolved.Get(key)?.LineText() is not string text)
            {
                return null;
            }

            var values = new List<double>();
            foreach (string e in PlateVector.Elements(text))
            {
                if (!ConfigNumber.TryParseDouble(e.TrimEnd('%'), out double v))
                {
                    return null;
                }

                values.Add(v);
            }

            if (values.Count == 0)
            {
                return null;
            }

            for (int index = 0; index < shift.Tower.Length; index++)
            {
                double v = (index < values.Count ? values[index] : values[0]) + (isX ? shift.Tower[index].X : shift.Tower[index].Y);
                while (values.Count <= index)
                {
                    values.Add(values[0]);
                }

                values[index] = v;
            }

            var parts = new List<string>(values.Count);
            foreach (double v in values)
            {
                parts.Add(ToolChange.TowerClamp.ElementText(v));
            }

            b.Set(key, ConfigLineFormat.ParseValue(key, string.Join(',', parts), ParseMode.Import, top.Scope, od));
        }

        if (od.HasErrors)
        {
            return null;
        }

        ConfigLevel level = top.Level < ConfigLevel.Project ? ConfigLevel.Project : top.Level;
        LayerOrigin origin = level == ConfigLevel.Project ? LayerOrigin.CombineRequest : LayerOrigin.Import;
        return new ConfigLayer(level, top.Scope, ConfigImport.Import(b.Build(), top.Scope, new ImportReport()), origin);
    }

    /// <summary>
    /// 越床判定用的床：<c>printable_area</c> 不合格（<see cref="BuildVolume.Create"/> 为 null）、读不出时为 null。
    /// <paramref name="zScale"/> 为已施加的 Z 收缩补偿系数：床高乘它，即按缩放前的高度判 Z；<c>printable_height</c> 为 0（不限高）时不变。
    /// </summary>
    private static BuildVolume? ReadBuildVolume(ExpandedConfig config, ConfirmedDimensions dimensions, PlateContext plate, double zScale = 1)
    {
        ConfigReadDeclaration decl = ConfigReadDeclaration.Create("P1 input adapter", [(BedPolygon.Key, ConfigAccess.Typed), ("printable_height", ConfigAccess.Typed)], [], dimensions);
        var view = new ConfigView(config, decl, new TaskInputs(RunMode.Cli), 0, plate);
        if (BedPolygon.ReadRaw(view, out _) is not { IsOk: true, Value: { } area } || view.GetZNm("printable_height") is not { IsOk: true } h)
        {
            return null;
        }

        return BuildVolume.Create(area, zScale == 1 ? h.Value : Geo.SegmentVoronoi.MedialAxisGeometry.RoundHalfAway(h.Value * zScale));
    }

    /// <summary>
    /// 逐实例越床状态与去掉完全越床的实例〔Lix Model.cpp；Snapmaker_Orca.cpp〕。
    /// 放置与 P0 同一函数，加盘原点平移；STL 等按读入时落床（最低点到 z = 0）求。盘上没有 Inside 的实例时不去（交 P2 报"没有可打印的物体"）。
    /// </summary>
    /// <param name="kept">保留的实例（按筛选前 <paramref name="scene"/> 的物体、实例序号）；不去时为全部实例。</param>
    private static Scene DropOutsideInstances(Scene scene, int plate, BuildVolume bv, bool meshFile, ref int[] projectObjects, out BedFitSummary summary, out List<(int Object, int Instance)> kept)
    {
        var keep = new List<(int Object, int Instance)>();
        int inside = 0;
        int partly = -1;
        bool anyDrop = false;
        for (int o = 0; o < scene.Objects.Count; o++)
        {
            ModelObject obj = scene.Objects[o];
            for (int i = 0; i < obj.Instances.Count; i++)
            {
                Instance inst = obj.Instances[i];
                var placed = new List<PlacedMesh>();
                for (int p = 0; p < obj.Parts.Count; p++)
                {
                    Part part = obj.Parts[p];
                    if (part.Kind != PartKind.Printable)
                    {
                        continue;
                    }

                    PlacedMesh? m = Placement.Place(part.Mesh.Coordinates, part.Mesh.Triangles, part.Subset, part.Mesh.NmPerUnit, part.PlacementChain(inst), out PlacementError error, out int vertex, out int axis, translationInMm: part.Mesh.TranslationInMm);
                    placed.Add(m ?? throw SlicePreparation.PlacementFailure(error, vertex, axis, o, i, p, obj, part));
                }

                long dz = 0;
                if (meshFile)
                {
                    long minZ = long.MaxValue;
                    foreach (PlacedMesh m in placed)
                    {
                        foreach (Geo.Point3 v in m.Vertices)
                        {
                            minZ = Math.Min(minZ, v.Z);
                        }
                    }

                    dz = minZ == long.MaxValue ? 0 : -minZ;
                }

                Geo.Point3 shift = inst.PlateShiftNm is Geo.Point3 ps ? new Geo.Point3(ps.X, ps.Y, ps.Z + dz) : new Geo.Point3(0, 0, dz);
                var states = new List<VolumeState?>(placed.Count);
                foreach (PlacedMesh m in placed)
                {
                    var v = new Geo.Point3[m.Vertices.Length];
                    for (int k = 0; k < v.Length; k++)
                    {
                        v[k] = new Geo.Point3(m.Vertices[k].X + shift.X, m.Vertices[k].Y + shift.Y, m.Vertices[k].Z + shift.Z);
                    }

                    states.Add(bv.PartState(v, m.Triangles));
                }

                InstanceVolumeState st = BuildVolume.Combine(states);
                if (st == InstanceVolumeState.Inside)
                {
                    inside++;
                }

                partly = partly < 0 && st == InstanceVolumeState.PartlyOutside ? o : partly;
                if (st == InstanceVolumeState.FullyOutside)
                {
                    anyDrop = true;
                }
                else
                {
                    keep.Add((o, i));
                }
            }
        }

        summary = new BedFitSummary(inside > 0, partly, partly < 0 ? null : scene.Objects[partly].Name);
        if (inside == 0 || !anyDrop)
        {
            kept = AllInstances(scene);
            return scene;
        }

        kept = keep;
        Scene keptScene = SelectMembers(scene, plate, keep, out int[] index);
        var remapped = new int[index.Length];
        for (int k = 0; k < index.Length; k++)
        {
            remapped[k] = projectObjects[index[k]];
            summary = index[k] == partly ? summary with { PartlyOutsideObject = k } : summary;
        }

        projectObjects = remapped;
        return keptScene;
    }

    private static List<(int Object, int Instance)> OriginalInstances(Scene scene, int[] projectObjects, List<(int Object, int Instance)> members)
    {
        var ids = new List<(int Object, int Instance)>(members.Count);
        foreach ((int o, int i) in members)
        {
            ids.Add((o < projectObjects.Length ? projectObjects[o] : o, scene.Objects[o].Instances[i].Index));
        }

        return ids;
    }

    /// <summary>STL 落床用的床多边形（与 P2 越床检查同一读取函数，<see cref="BedPolygon"/>）；不合格时为 null。读不出时抛配置不可读（3），不把"读不出"当作"不合格"跳过落床。</summary>
    private static Geo.Point2[]? ReadBedPolygon(ExpandedConfig config, ConfirmedDimensions dimensions, PlateContext plate, out string text)
    {
        ConfigReadDeclaration decl = ConfigReadDeclaration.Create("P1 input adapter", [(BedPolygon.Key, ConfigAccess.Typed)], [], dimensions);
        var view = new ConfigView(config, decl, new TaskInputs(RunMode.Cli), 0, plate);
        ConfigRead<Geo.Point2[]?> r = BedPolygon.Read(view, out text);
        return r.IsOk ? r.Value : throw SupportAndPreSliceStage.Unreadable(BedPolygon.Key, r.Status);
    }

    internal static ConfigDocument? ReadConfigFile(byte[] bytes, out List<(string, Messages.MessageText)> errors, List<(string, Messages.MessageText)> diagnostics)
    {
        ReadOnlySpan<byte> utf8 = bytes;
        if (utf8.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
        {
            utf8 = utf8[3..];
        }

        int i = 0;
        while (i < utf8.Length && utf8[i] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
        {
            i++;
        }

        ConfigReadResult r = i < utf8.Length && utf8[i] == (byte)'{'
            ? ConfigJsonFormat.Read(utf8, JsonDocumentKind.Configuration, ParseMode.Strict, ProjectScope)
            : ConfigLineFormat.Read(BlankSemicolonComments(utf8), LineStyle.Plain, ParseMode.Strict, ProjectScope);
        AddConfigWarnings(r.Diagnostics, diagnostics);
        if (!r.Succeeded)
        {
            errors = ErrorsOf(r.Diagnostics);
            if (errors.Count == 0)
            {
                errors.Add((ConfigCodes.Parse, ConfigDiagnostic.Of("E-CFG-PARSE.unreadable", "S-CFG-001 3.2.1", string.Empty, ProjectScope, -1, null).Message!));
            }

            return null;
        }

        errors = [];
        if (r.Document!.Count == 0)
        {
            diagnostics.Add((NoKeysCode, Messages.MessageTable.Text(NoKeysCode)));
        }

        return r.Document;
    }

    private static byte[] BlankSemicolonComments(ReadOnlySpan<byte> utf8)
    {
        var o = new List<byte>(utf8.Length);
        bool lineStart = true;
        bool skipping = false;
        foreach (byte c in utf8)
        {
            if (lineStart)
            {
                skipping = c == (byte)';';
            }

            lineStart = c == (byte)'\n';
            if (!skipping || c == (byte)'\n')
            {
                o.Add(c);
            }
        }

        return [.. o];
    }

    private static byte[] ReadEntry(IPackageSource source, ZipEntry entry)
    {
        using var s = new ZipEntryStream(source, entry, ZipLimits.Default, 0, false);
        using var m = new MemoryStream();
        s.CopyTo(m);
        return m.ToArray();
    }

    private static List<(string, Messages.MessageText)> ErrorsOf(ConfigDiagnostics d)
    {
        var list = new List<(string, Messages.MessageText)>();
        foreach (ConfigDiagnostic x in d.InOrder)
        {
            if (x.IsError)
            {
                list.Add((x.Code, x.Message ?? throw new InvalidOperationException("internal error: configuration error " + x.Code + " has no message table entry (D-MSG-001)")));
            }
        }

        return list;
    }

    private static void AddConfigWarnings(ConfigDiagnostics d, List<(string, Messages.MessageText)> diagnostics)
    {
        foreach (ConfigDiagnostic x in d.InOrder)
        {
            if (ConfigWarningDetail.IsConfigWarning(x))
            {
                diagnostics.Add((x.Code, ConfigWarningDetail.Message(x)));
            }
        }
    }

    /// <summary><c>--plate n</c> 指盘元数据 <c>plater_id</c> 的值，不是盘的序号；工程中没有 <c>plater_id</c> = n 的盘时为用法错误（退出码
    /// 2），消息列出工程中存在的盘号（升序），不回落到其他盘。3MF 中没有盘元素时导入器给出一个盘 1。存在时返回 null。</summary>
    internal static Messages.MessageText? MissingPlateMessage(Scene scene, int plate)
    {
        var numbers = new SortedSet<int>();
        foreach (Plate p in scene.Plates)
        {
            numbers.Add(p.Number);
        }

        if (numbers.Contains(plate))
        {
            return null;
        }

        var listed = new List<string>(numbers.Count);
        foreach (int n in numbers)
        {
            listed.Add(n.ToString(CultureInfo.InvariantCulture));
        }

        return Messages.MessageTable.Text("E-CLI-USAGE.plate", ("plate", plate.ToString(CultureInfo.InvariantCulture)), ("plates", string.Join(", ", listed)));
    }

    /// <summary>The instances on <paramref name="plate"/>. Objects without an instance on the plate are dropped; the rest keep
    /// their scene order and are renumbered from 0.</summary>
    internal static Scene SelectPlate(Scene scene, int plate) => SelectPlate(scene, plate, out _);

    internal static Scene SelectPlate(Scene scene, int plate, out int[] projectObjects, Geo.Point3? plateShiftNm = null)
    {
        var listed = new List<(int, int)>();
        foreach (Plate p in scene.Plates)
        {
            if (p.Number == plate)
            {
                listed.AddRange(p.Members);
            }
        }

        return SelectMembers(scene, plate, listed, out projectObjects, plateShiftNm);
    }

    /// <summary>
    /// 只留 <paramref name="listed"/> 中的实例（物体序号，实例序号），物体、实例保持场景次序并从 0 重新编号；结果场景只有一盘，编号为 <paramref name="plate"/>。
    /// 其余同 <see cref="SelectPlate(Scene, int, out int[], Geo.Point3?)"/>。
    /// </summary>
    private static bool HasCustomGcodeType(CustomGcodeInfo? info, int type) => info is not null && info.Items.Any(i => i.Type == type);

    internal static Scene SelectMembers(Scene scene, int plate, IReadOnlyList<(int Object, int Instance)> listed, out int[] projectObjects, Geo.Point3? plateShiftNm = null)
    {
        var projectIndex = new List<int>();
        var members = new HashSet<(int, int)>(listed);

        var objects = new List<ModelObject>();
        var all = new List<(int, int)>();
        for (int o = 0; o < scene.Objects.Count; o++)
        {
            ModelObject obj = scene.Objects[o];
            var instances = new List<Instance>();
            for (int i = 0; i < obj.Instances.Count; i++)
            {
                if (members.Contains((o, i)))
                {
                    all.Add((objects.Count, instances.Count));
                    instances.Add(plateShiftNm is null ? obj.Instances[i] : obj.Instances[i] with { PlateShiftNm = plateShiftNm });
                }
            }

            if (instances.Count > 0)
            {
                objects.Add(new ModelObject(obj.Id, obj.Name, obj.Parts, instances, obj.Settings, obj.HeightRanges, obj.LayerHeightProfile, obj.BrimPoints));
                projectIndex.Add(o);
            }
        }

        projectObjects = [.. projectIndex];

        return new Scene(scene.Style, objects, [new Plate(plate, all)], scene.Report, scene.Features, scene.PlateSettings, sourceFormat: scene.SourceFormat)
        {
            GeneratorApplication = scene.GeneratorApplication,
            GeneratorOrcaSlicer = scene.GeneratorOrcaSlicer,
            CustomGcodes = scene.CustomGcodes.TryGetValue(plate, out CustomGcodeInfo? cg) ? new Dictionary<int, CustomGcodeInfo> { [plate] = cg } : new Dictionary<int, CustomGcodeInfo>(),
        };
    }

    /// <summary>去掉没有模型零件（也没有类型未知的零件）的物体，<paramref name="projectObjects"/> 随之收窄；没有可去的物体时原样返回。</summary>
    private static Scene DropObjectsWithoutModelParts(Scene scene, int plate, ref int[] projectObjects)
    {
        var keep = new List<(int Object, int Instance)>();
        bool dropped = false;
        for (int o = 0; o < scene.Objects.Count; o++)
        {
            ModelObject obj = scene.Objects[o];
            bool model = false;
            foreach (Part p in obj.Parts)
            {
                model |= p.Kind is PartKind.Printable or PartKind.Unknown;
            }

            if (!model)
            {
                dropped = true;
                continue;
            }

            for (int i = 0; i < obj.Instances.Count; i++)
            {
                keep.Add((o, i));
            }
        }

        if (!dropped)
        {
            return scene;
        }

        Scene kept = SelectMembers(scene, plate, keep, out int[] index);
        int[] outer = projectObjects;
        projectObjects = [.. index.Select(i => i < outer.Length ? outer[i] : i)];
        return kept;
    }

    private static List<(int Object, int Instance)> PlateMembers(Scene scene, int plate)
    {
        var listed = new List<(int, int)>();
        foreach (Plate p in scene.Plates)
        {
            if (p.Number == plate)
            {
                listed.AddRange(p.Members);
            }
        }

        return listed;
    }

    private static List<(int Object, int Instance)> AllInstances(Scene scene)
    {
        var all = new List<(int, int)>();
        for (int o = 0; o < scene.Objects.Count; o++)
        {
            for (int i = 0; i < scene.Objects[o].Instances.Count; i++)
            {
                all.Add((o, i));
            }
        }

        return all;
    }

    private static int PhysicalFilamentSlots(EffectiveConfig effective) =>
        effective.Get("filament_settings_id") is { IsUnparsed: false, Count: > 0 } ids ? ids.Count
        : effective.Get("filament_colour") is { IsUnparsed: false, Count: > 0 } colours ? colours.Count
        : 1;

    /// <summary>
    /// 3MF 工程的一个盘的场景（实例平移 −盘原点）。原版命令行读工程后按位置重建盘成员，盘记录的成员只作校验〔Lix 3bd21e04：PartPlate.cpp reload_all_objects〕。
    /// 只在本家工程、不回退、且所求原点与生效床的盘阵一致时照做（旧工程按 W + 1 存放、非本家工程仍取盘记录）。
    /// </summary>
    private static Scene PlateScene(Scene imported, int plate, PlateOrigin.Result origin, bool meshFile, EffectiveConfig projectEffective, out int[] projectObjects)
    {
        Geo.Point3? shift = origin.FallbackDetail is null && !origin.IsZero ? new Geo.Point3(origin.ShiftXNm, origin.ShiftYNm, 0) : null;
        ModelScenePlates.Layout? layout = !meshFile && origin.FallbackDetail is null && PlateOrigin.IsHomeProject(imported.GeneratorApplication, imported.GeneratorOrcaSlicer, out _)
            ? ModelScenePlates.Compute(imported.Plates.Count, projectEffective)
            : null;
        return layout is not null && plate <= layout.Count && layout.Origin(plate - 1) == (-origin.ShiftXNm, -origin.ShiftYNm)
            ? SelectMembers(imported, plate, ModelScenePlates.Members(imported, layout, plate - 1), out projectObjects, shift)
            : SelectPlate(imported, plate, out projectObjects, shift);
    }

    private static List<int> PlateNumbers(Scene scene)
    {
        var numbers = new List<int>(scene.Plates.Count);
        foreach (Plate p in scene.Plates)
        {
            numbers.Add(p.Number);
        }

        return numbers;
    }

    private static bool HasPrintableInstance(Scene scene)
    {
        foreach (ModelObject o in scene.Objects)
        {
            bool printablePart = false;
            foreach (Part p in o.Parts)
            {
                printablePart |= p.Kind == PartKind.Printable;
            }

            foreach (Instance i in o.Instances)
            {
                if (i.Printable && printablePart)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static int[] FilamentHeadsOf(FilamentMap filaments, int filamentCount)
    {
        var heads = new int[filamentCount];
        for (int f = 0; f < filamentCount; f++)
        {
            heads[f] = filaments.ToolOf(new FilamentId(f)).Value;
        }

        return heads;
    }

    internal static IReadOnlyList<(string Code, Messages.MessageText Message)> TowerPositionErrors(EffectiveConfig effective, PlateContext plate)
    {
        bool? enable = WipeTowerPosition.ParseEnable(effective.Get(WipeTowerPosition.EnableKey)?.LineText());
        var list = new List<(string, Messages.MessageText)>();
        foreach (SceneIssue i in WipeTowerPosition.Precondition(enable, WipeTowerPosition.Read(effective, plate)))
        {
            list.Add((i.MessageId, i.Text));
        }

        return list;
    }

    public static IReadOnlyList<(string Code, Messages.MessageText Message)> StaticPreconditionErrors(M4ConfigOutput output)
    {
        ArgumentNullException.ThrowIfNull(output);
        return TowerPositionErrors(output.Config.Effective, output.Plate);
    }

    /// <summary>H₀、H（nm）；读不出时为 null（P2 另报）。</summary>
    internal static (long? First, long? Layer) LayerHeights(ExpandedConfig config, ConfirmedDimensions dimensions, PlateContext plate)
    {
        ConfigReadDeclaration decl = ConfigReadDeclaration.Create(
            "P1 input adapter",
            [("initial_layer_print_height", ConfigAccess.Typed), ("layer_height", ConfigAccess.Typed)],
            [],
            dimensions);
        var view = new ConfigView(config, decl, new TaskInputs(RunMode.Cli), 0, plate);
        ConfigRead<long> h0 = view.GetLengthNm("initial_layer_print_height");
        ConfigRead<long> h = view.GetLengthNm("layer_height");
        return (h0.IsOk ? h0.Value : null, h.IsOk ? h.Value : null);
    }

    /// <summary>所用耗材中是否有两个映射到同一个头。</summary>
    private static bool SharesHead(ToolId[] tools, int[] used)
    {
        for (int a = 0; a < used.Length; a++)
        {
            for (int b = a + 1; b < used.Length; b++)
            {
                if (used[a] < tools.Length && used[b] < tools.Length && tools[used[a]] == tools[used[b]])
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <param name="usedOf">按给定的各耗材头求所用耗材（U_all，0 起）；同头映射规整用。</param>
    /// <param name="autoMapMode">生效 <c>filament_map_mode</c> 为 <c>Auto For Flush</c> / <c>Auto For Match</c>。</param>
    /// <param name="remapText">要叠加的改写映射（1 起，逗号分隔）；不改写时为 null。</param>
    private static FilamentMap? BuildFilamentMap(ExpandedConfig config, ConfirmedDimensions dimensions, PlateContext plate, Func<int[], int[]> usedOf, bool autoMapMode, out string? remapText, out Messages.MessageText? error)
    {
        error = null;
        remapText = null;
        if (config.HeadCount < 1)
        {
            error = Messages.MessageTable.Text("E-SUP-CONFIG.head_count");
            return null;
        }

        if (config.FilamentCount < 1)
        {
            error = Messages.MessageTable.Text("E-SUP-CONFIG.filament_count");
            return null;
        }

        ConfigReadDeclaration decl = ConfigReadDeclaration.Create(
            "P1 input adapter",
            [(ConfigTables.FilamentMap, ConfigAccess.Typed), (ConfigTables.NozzleDiameter, ConfigAccess.Typed)],
            [],
            dimensions);
        var view = new ConfigView(config, decl, new TaskInputs(RunMode.Cli), 0, plate);
        var tools = new ToolId[config.FilamentCount];
        for (int f = 0; f < tools.Length; f++)
        {
            ConfigRead<int> head = view.GetFilamentInt(ConfigTables.FilamentMap, f, 0);
            if (!head.IsOk || head.Value < 1 || head.Value > config.HeadCount)
            {
                error = Messages.MessageTable.Text(
                    "E-SUP-CONFIG.map_element", ("index", f.ToString(CultureInfo.InvariantCulture)), ("heads", config.HeadCount.ToString(CultureInfo.InvariantCulture)), ("status", head.Status.ToString()));
                return null;
            }

            tools[f] = ToolId.FromFilamentMap(head.Value);
        }

        // 同头映射照原版（R1 FILAMENT_MAP_SAME_HEAD）：原版在 U1 上 T 号按耗材号写，映射不把耗材送到别的头
        // （参照引擎 3bd21e04：1,1,3,4 与 1,2,3,4 的运动、T 号、温度全同）。映射使两个耗材同头、且耗材数不多于头数时，物理头按耗材号。
        // G-code 配置块写这个物理恒等映射，与 T 号、校验器、P9 一致（原版配置块照写用户映射，与它自己的 T 号不符；已知差异）。
        // 只看所用耗材：只用一个耗材时补齐出来的 1,1,1,1 照旧。所用耗材按用户映射先求一次（此时还没有按用途的区域表，只在物体级写的用途耗材
        // 不在其中；漏算时映射不规整，由 P2 的 FILAMENT_MAP_SAME_HEAD 照旧拒，不会出错料）。
        int[] heads = new int[tools.Length];
        for (int f = 0; f < tools.Length; f++)
        {
            heads[f] = tools[f].Value;
        }

        if (config.FilamentCount <= config.HeadCount && SharesHead(tools, usedOf(heads)))
        {
            for (int f = 0; f < tools.Length; f++)
            {
                tools[f] = ToolId.FromFilamentMap(f + 1);
            }

            remapText = string.Join(',', Enumerable.Range(1, tools.Length).Select(i => i.ToString(CultureInfo.InvariantCulture)));
        }
        else if (autoMapMode && config.FilamentCount > config.HeadCount && ExtendedHeads(heads, config.HeadCount, usedOf) is { } extended)
        {
            for (int f = 0; f < tools.Length; f++)
            {
                tools[f] = new ToolId(extended[f]);
            }

            remapText = string.Join(',', extended.Select(h => (h + 1).ToString(CultureInfo.InvariantCulture)));
        }

        return new FilamentMap(tools, config.HeadCount);
    }

    /// <summary>
    /// 自动模式、耗材多于喷头（D-CFG-003 0.4 第 8 节，负责人 12-15 决定"对齐原版"）：P1 恒等层已写耗材 i &lt; H → 头 i、其余 → 主喷头。
    /// 本盘用到号不小于 H 的耗材、且它与本盘另一个所用耗材同头时，按耗材号升序改派到本盘没用到的头里号最小的一个；
    /// 所用耗材号小于 H 的保持头 i，没用到的耗材不动。原版 Snapmaker Orca 2.4.1 照写 T4 及以上，物理头由开打时的映射表定
    /// 〔u1-klipper 2.0.0 lava/fluidd.cfg T4–T13 宏、toolhead.py 694–712、print_task_config.py 1143–1178〕；我方在切片时先定一个各头互不相同的映射，
    /// 写进配置块，应用开打时照所用耗材逐个下发映射表。改派后仍同头、或无需改派时返回 null（照旧由 P2 判）。
    /// 所用耗材多于 H 时（D-CFG-003 0.5 第 9 节，负责人 12-15"照原版照切"）：空头按号升序先派完，派不到空头的耗材留在 P1 所写的头（主喷头），
    /// 即两个耗材共用一头，与原版开打时合色同一情形；原版 T 号、温度与换刀照耗材号写，物理头由开打映射表定。
    /// </summary>
    /// <param name="heads">当前各耗材的头（0 起）。</param>
    internal static int[]? ExtendedHeads(int[] heads, int headCount, Func<int[], int[]> usedOf)
    {
        int[] used = [.. usedOf(heads).Where(f => f >= 0 && f < heads.Length).Distinct().Order()];
        if (!used.Any(f => f >= headCount))
        {
            return null;
        }

        bool shared = used.Length > headCount; // 头装不下所用耗材：必有共头，照原版照切

        int[] result = (int[])heads.Clone();
        var taken = new HashSet<int>();
        foreach (int f in used)
        {
            if (f < headCount)
            {
                taken.Add(result[f]);
            }
        }

        bool changed = false;
        foreach (int f in used)
        {
            if (f < headCount)
            {
                continue;
            }

            if (taken.Add(result[f]))
            {
                continue;
            }

            int free = Enumerable.Range(0, headCount).FirstOrDefault(h => !taken.Contains(h), -1);
            if (free < 0)
            {
                continue; // 空头已派完（只在 shared 时）：留在 P1 的头上共用
            }

            result[f] = free;
            taken.Add(free);
            changed = true;
        }

        if (!changed)
        {
            return null;
        }

        if (shared)
        {
            return result;
        }

        // 所用集合可能随头变化（按头取值的键）：改派后重求一次，仍有同头就不改写，由 P2 FILAMENT_MAP_SAME_HEAD 照旧拒。
        int[] after = [.. usedOf(result).Where(f => f >= 0 && f < result.Length).Distinct()];
        var seen = new HashSet<int>();
        foreach (int f in after)
        {
            if (!seen.Add(result[f]))
            {
                return null;
            }
        }

        return result;
    }

    private static List<ConfigUnsupportedReason> PerPartDifferences(Scene scene, List<ConfigLayer> baseLayers, EffectiveConfig baseEffective, ImportReport report, SortedSet<string> differing, List<(string, Messages.MessageText)> diagnostics,
        IReadOnlyCollection<int> usedFilaments, ConfigDiagnostics unusedInfo, IReadOnlySet<string> regionClassA)
    {
        var reasons = new List<ConfigUnsupportedReason>();
        foreach (ModelObject obj in scene.Objects)
        {
            string objScope = "object:" + obj.Id;
            ConfigDocument objDoc = SettingsDocument(obj.Settings, objScope, diagnostics);
            foreach (Part part in obj.Parts)
            {
                if (part.Kind == PartKind.Modifier)
                {
                    continue; // 修饰体的键按 RegionConfigTable 分类，不按零件层比较
                }

                if (part.Kind.IsPreciseSeam())
                {
                    continue; // 精确接缝辅助体不是区域，设置不参与出件
                }

                if (part.Kind == PartKind.NegativeVolume)
                {
                    continue; // 负体积没有打印区域，配置不起作用〔Lix：PrintObjectSlice.cpp 区域号 −1 的切片丢弃〕
                }

                string partScope = "part:" + obj.Id + "/" + part.Id;
                ConfigDocument partDoc = SettingsDocument(part.Settings, partScope, diagnostics);
                if (objDoc.Count == 0 && partDoc.Count == 0)
                {
                    continue;
                }

                var layers = new List<ConfigLayer>(baseLayers)
                {
                    new(ConfigLevel.PerObject, objScope, ConfigImport.Import(objDoc, objScope, report), LayerOrigin.Import),
                    new(ConfigLevel.PerPart, partScope, ConfigImport.Import(partDoc, partScope, report), LayerOrigin.Import),
                };
                EffectiveConfig eff = ConfigLayering.Resolve(layers);
                ExpandedConfig x = ConfigExpansion.Build(eff);
                AddConfigWarnings(eff.Diagnostics, diagnostics);
                reasons.AddRange(UnusedFilamentCooling.Relax(x, usedFilaments, x.UnsupportedReasons, unusedInfo));
                foreach (ConfigDiagnostic d in eff.Diagnostics.InOrder)
                {
                    if (d.IsError)
                    {
                        reasons.Add(new ConfigUnsupportedReason(d.Key, d.Clause, d.Slot, d.Code + " at " + d.Scope + ": " + d.Detail));
                    }
                }

                foreach (string key in Union(objDoc.Keys, partDoc.Keys))
                {
                    string? mine = eff.Get(key)?.LineText() ?? eff.GetUnrecognizedText(key);
                    string? theirs = baseEffective.Get(key)?.LineText() ?? baseEffective.GetUnrecognizedText(key);
                    // 区域 A 类键与逐物体生效的物体类键由区域配置表逐区域承载，不判 PER_PART_SETTINGS；没有阶段读取的物体类键与全局同样不起作用。
                    // 键目录登记为不起作用 / 未生效的键全局值也不起作用，局部值同口径（"未生效"的局部值由 KeyCatalog.Check 提示）。
                    if (!string.Equals(mine, theirs, StringComparison.Ordinal) && !regionClassA.Contains(key) && !RegionKeyClasses.PerObjectKeys.Contains(key)
                        && !RegionKeyClasses.NoEffectObjectKeys.Contains(key) && !KeyCatalog.HasNoEffect(key))
                    {
                        differing.Add(key);
                    }
                }
            }
        }

        return reasons;
    }

    private static bool HasPrintableInstance(ModelObject obj)
    {
        foreach (Instance i in obj.Instances)
        {
            if (i.Printable)
            {
                return true;
            }
        }

        return false;
    }

    private static SortedSet<string> Union(IEnumerable<string> a, IEnumerable<string> b)
    {
        var s = new SortedSet<string>(a, StringComparer.Ordinal);
        s.UnionWith(b);
        return s;
    }

    /// <summary>
    /// 物体、零件、修饰体与高度范围上已登记的键，按原文逐层做类型解析：读不出的值一律记配置不支持（回退），
    /// 不论该键在这一层级是否起作用、是否被上层覆盖。原版读入时对每个键都按类型解析，读不出即读入失败〔Lix：<c>Config.cpp</c>、<c>bbs_3mf.cpp</c>〕。
    /// <c>extruder</c> 另按零件耗材规则判，结构键不进配置，未登记的键另判未识别。
    /// </summary>
    private static List<ConfigUnsupportedReason> ModelSettingTypeReasons(Scene scene, ImportReport importReport)
    {
        var reasons = new List<ConfigUnsupportedReason>();
        void Check(IReadOnlyList<KeyValuePair<string, string>> settings, string scope, bool part)
        {
            if (settings is LixDefaults.StreamedSettings streamed)
            {
                // 读入模型时已照原版读数字前缀换值（Scene 构造）：在此记 Replaced。
                foreach (LixDefaults.StreamedSettings.Change c in streamed.Changes)
                {
                    importReport.Add(new CompatibilityChange("Replaced", c.Key, null, c.OldValue, c.NewValue, scope, "S-CFG-001 3.8.4(f); 〔Lix Config.hpp 831-837, 1023-1029; bbs_3mf.cpp 3083〕"));
                }
            }

            var d = new ConfigDiagnostics();
            foreach (KeyValuePair<string, string> kv in settings)
            {
                if (ModelSettingsKeys.IsStructure(kv.Key, part) || kv.Key == RegionKeyClasses.ExtruderKey || KeyRegistry.Find(kv.Key) is null)
                {
                    continue;
                }

                // 标量 coInt / coFloat 照原版读数字前缀（`2.5` 读作 2、`0.1mm` 读作 0.1）：读得出即不判。
                ConfigValue v = ConfigLineFormat.ParseValue(kv.Key, LixDefaults.StreamScalar(kv.Key, kv.Value.Trim()) ?? kv.Value, ParseMode.Import, scope, d);
                if (v.ShapeUnparsed || v.Shape == ValueShape.Raw || ConfigValidation.FirstInvalid(kv.Key, v, out _, out _, out _))
                {
                    reasons.Add(new ConfigUnsupportedReason(kv.Key, "S-CFG-001 3.8.4(c)", ConfigUnsupportedReason.WholeKey, "'" + kv.Value + "' does not parse at " + scope));
                }
            }
        }

        foreach (ModelObject obj in scene.Objects)
        {
            Check(obj.Settings, "object:" + obj.Id, part: false);
            foreach (Part p in obj.Parts)
            {
                Check(p.Settings, (p.Kind == PartKind.Modifier ? "modifier:" : "part:") + obj.Id + "/" + p.Id, part: true);
            }

            for (int k = 0; k < obj.HeightRanges.Count; k++)
            {
                Check(obj.HeightRanges[k].Settings, "range:" + obj.Id + "/" + (k + 1).ToString(CultureInfo.InvariantCulture), part: true);
            }
        }

        return reasons;
    }

    internal const string KeyNoEffectInfo = "I-SLC-KEY-NOEFFECT";

    /// <summary>
    /// Object / part key-value pairs as a configuration document, without the structure keys.
    /// 照原版只留在该层级起作用的键：物体层为物体类键、区域类键与 <c>extruder</c>，零件层为区域类键与 <c>extruder</c>；
    /// 其余已登记的键去掉并发信息，未登记的键留给配置叠加报未识别〔Lix：<c>PrintObject.cpp</c>〕。
    /// 其他范围（修饰体、高度范围）的文档由调用方先按区域键过滤，这里只去结构键。
    /// </summary>
    /// <summary>
    /// 文件名模板的物体与盘占位〔官方 2.4.1 PrintBase.cpp、Print.cpp〕：按物体次序，有可打印实例的物体计数、记其最后一个可打印实例的缩放
    /// （<c>x:{sx·100}% y:… z:…%</c>，缩放取变换各轴的长度）与第一个这样的物体的名称；盘名取 3MF 盘的 <c>plater_name</c>。
    /// </summary>
    private static OutputNameInputs OutputNameOf(Scene scene, int plate, IReadOnlyList<KeyValuePair<string, string>> plateMeta)
    {
        string? first = null; // 第一个有可打印实例的物体的名称；名称为空也算已选定（官方此时改取其输入文件名，本引擎没有），不往后找
        int objects = 0, instances = 0;
        var scales = new List<string>();
        foreach (ModelObject obj in scene.Objects)
        {
            Instance? printable = null;
            foreach (Instance i in obj.Instances)
            {
                if (i.Printable)
                {
                    printable = i;
                    instances++;
                }
            }

            if (printable is null)
            {
                continue;
            }

            objects++;
            Mesh.AffineRaw m = printable.Transform;
            static string S(double a, double b, double c)
            {
                // 官方 boost::lexical_cast<std::string>(double)：17 位有效数字、去尾零（100 → "100"）。
                Span<byte> buf = stackalloc byte[NumberFormatter.MaxSignificantLength];
                return System.Text.Encoding.ASCII.GetString(buf[..NumberFormatter.FormatSignificant(Math.Sqrt((a * a) + (b * b) + (c * c)) * 100, 17, buf)]);
            }

            scales.Add("x:" + S(m.M00, m.M01, m.M02) + "% y:" + S(m.M10, m.M11, m.M12) + "% z:" + S(m.M20, m.M21, m.M22) + "%");
            if (first is null)
            {
                first = obj.Name;
            }
        }

        string plateName = string.Empty;
        foreach (KeyValuePair<string, string> kv in plateMeta)
        {
            if (kv.Key == "plater_name")
            {
                plateName = kv.Value;
            }
        }

        return new OutputNameInputs(first ?? string.Empty, objects, instances, scales, plateName, plate);
    }

    private static IEnumerable<KeyValuePair<string, string>> LocalSettings(Scene scene)
    {
        foreach (ModelObject obj in scene.Objects)
        {
            foreach (KeyValuePair<string, string> kv in obj.Settings)
            {
                if (RegionKeyClasses.RegionKeys.Contains(kv.Key) || RegionKeyClasses.ObjectKeys.Contains(kv.Key))
                {
                    yield return kv;
                }
            }

            foreach (Part part in obj.Parts)
            {
                foreach (KeyValuePair<string, string> kv in part.Settings)
                {
                    if (RegionKeyClasses.RegionKeys.Contains(kv.Key))
                    {
                        yield return kv;
                    }
                }
            }

            // 高度范围上的区域类键（未生效键不拒切，须照样提示）。
            foreach (HeightRange range in obj.HeightRanges)
            {
                foreach (KeyValuePair<string, string> kv in range.Settings)
                {
                    if (RegionKeyClasses.RegionKeys.Contains(kv.Key))
                    {
                        yield return kv;
                    }
                }
            }
        }
    }

    /// <summary>键目录命中的出口：未编目键在自检严格模式下抛内部错误，其余记 W-NOTAPPLIED 诊断。</summary>
    /// <param name="strict">自检严格模式；null 取 <see cref="Warnings.SelfCheckWarnings.Strict"/>（生产为假、测试装配为真）。</param>
    /// <summary>丢掉的未识别键（工程、预设、--set 各层合并后的最上层原文）各出一条黄色 W-NOTAPPLIED.uncatalogued_key（D-CFG-015 第 3 节）。</summary>
    internal static void AddUnrecognizedWarnings(ImportReport report, EffectiveConfig effective, List<(string, Messages.MessageText)> diagnostics)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (UnrecognizedKey k in report.UnrecognizedKeys)
        {
            // 只报工程（及 --set / 盘层）带来的键；系统预设里的未识别键是预设数据的事，不提示用户。
            if (k.Scope.StartsWith("preset:", StringComparison.Ordinal) || !seen.Add(k.Key))
            {
                continue;
            }

            diagnostics.Add((KeyCatalog.WarningCode, Messages.MessageTable.Text(KeyCatalog.UncataloguedMessage, ("key", k.Key), ("value", effective.GetUnrecognizedText(k.Key) ?? string.Empty))));
        }
    }

    internal static void AddCatalogWarnings(IReadOnlyList<KeyCatalog.Hit> hits, List<(string, Messages.MessageText)> diagnostics, bool? strict = null)
    {
        foreach (KeyCatalog.Hit h in hits)
        {
            if (h.Uncatalogued && (strict ?? Warnings.SelfCheckWarnings.Strict))
            {
                throw new KeyCatalog.UncataloguedKeyException(KeyCatalog.UncataloguedCode + ": " + h.Key + " = " + h.Value + " (S-WRK-001 8.3: the key is neither read nor catalogued as having no effect)");
            }

            diagnostics.Add((KeyCatalog.WarningCode, Messages.MessageTable.Text(h.Uncatalogued ? KeyCatalog.UncataloguedMessage : KeyCatalog.NotAppliedMessage, ("key", h.Key), ("value", h.Value))));
        }
    }

    private static ConfigDocument SettingsDocument(IReadOnlyList<KeyValuePair<string, string>> settings, string scope, List<(string, Messages.MessageText)> diagnostics)
    {
        var d = new ConfigDiagnostics();
        ConfigDocument.Builder b = ConfigDocument.CreateBuilder();
        bool part = scope.StartsWith("part:", StringComparison.Ordinal), obj = scope.StartsWith("object:", StringComparison.Ordinal);
        foreach (KeyValuePair<string, string> kv in settings)
        {
            if (ModelSettingsKeys.IsStructure(kv.Key, part: !obj))
            {
                continue;
            }

            // 读不出的值不论是否起作用都已由 ModelSettingTypeReasons 判不支持。工艺列键写在模型上不起作用。
            bool kept = !RegionKeyClasses.ProcessColumnKeys.Contains(kv.Key)
                && (kv.Key == RegionKeyClasses.ExtruderKey || RegionKeyClasses.RegionKeys.Contains(kv.Key) || (obj && RegionKeyClasses.ObjectKeys.Contains(kv.Key)));
            if ((part || obj || RegionKeyClasses.ProcessColumnKeys.Contains(kv.Key)) && !kept && KeyRegistry.Find(kv.Key) is not null)
            {
                Messages.MessageText info = Messages.MessageTable.Text("I-SLC-KEY-NOEFFECT", ("scope", scope), ("option", kv.Key));
                if (!diagnostics.Exists(x => x.Item1 == KeyNoEffectInfo && x.Item2.Text == info.Text))
                {
                    diagnostics.Add((KeyNoEffectInfo, info)); // 同一范围的设置会被读入多次，只报一次
                }

                continue;
            }

            b.Set(kv.Key, ConfigLineFormat.ParseValue(kv.Key, kv.Value, ParseMode.Import, scope, d));
        }

        AddConfigWarnings(d, diagnostics);
        return b.Build();
    }

    /// <summary>配置块机型标识 <c>printer_model</c> 的生效文本（选档用）；缺失或读不出为 null（匹配不到内置档案）。</summary>
    /// <summary>
    /// 自动映射的恒等层：生效 <c>filament_map_mode</c> 为 <c>Auto For Flush</c> / <c>Auto For Match</c>、
    /// 耗材数 N（取 <c>filament_colour</c> 的元素数，读不出时取 <c>filament_map</c> 的元素数）不多于喷头数、而 <c>filament_map</c> 不是 1…N 时，返回映射文本
    /// <c>1,…,N</c>（由调用方按两组层各建一层）；否则 null
    /// （<c>Manual</c>、<c>Nozzle Manual</c>、读不出时不改，仍由 P2 的 FILAMENT_MAP_AUTO 行判）。
    /// 耗材多于喷头时号不小于喷头数的耗材写 <c>master_extruder_id</c>（照原版非 BBL 分组）；盘上所用耗材都小于喷头数才接受，由 P2 判（D-CFG-003 0.3 第 7 节）。
    /// 原版只改写"用到的"耗材、未用的保留配置值；本层把 N 个全改为恒等。
    /// 喷嘴簇：<c>extruder_max_nozzle_count</c> 某元素大于 1（nil 照原版算大于 1）时 <c>Manual</c> 同样改写——非 BBL 多头机的分组
    /// 跳过手动分支、取耗材号 = 喷头号，号不小于喷头数的耗材取 <c>master_extruder_id</c>，结果写回 <c>filament_map</c>〔Lix 3bd21e04 ToolOrdering.cpp〕；
    /// 逐件打印且多于一个物体时原版不写回，本层只在工程只有一个物体时按逐件改写，
    /// 盘上恰一个物体而工程多于一个物体的逐件作业 P1 不改写，由 P2 <c>NOZZLE_COUNT_MANUAL_REMAP</c> 按原版分组结果判（<paramref name="projectObjects"/>）。
    /// </summary>
    private static string? AutoIdentityMapText(EffectiveConfig effective, int projectObjects)
    {
        if (effective.Get("filament_map_mode") is not { IsUnparsed: false, Count: 1 } mode)
        {
            return null;
        }

        if (mode.Texts[0].Trim() == "Manual")
        {
            return ManualMultiNozzleMapText(effective, projectObjects);
        }

        if (mode.Texts[0].Trim() is not ("Auto For Flush" or "Auto For Match"))
        {
            return null;
        }

        // 耗材数：照原版取 filament_colour 的元素数〔Lix ToolOrdering.cpp〕，与补齐层同一个 N；filament_colour 读不出时取 filament_map 的元素数。
        // 映射比 N 短时也按 N 写恒等（不然补齐层会把 [1] 补成 1,1,…）。
        EffectiveValue? map = effective.Get(ConfigTables.FilamentMap);
        int n = effective.Get("filament_colour") is { IsUnparsed: false, Count: > 0 } colours ? colours.Count
            : map is { IsUnparsed: false } ? map.Count : 0;
        if (map is { IsUnparsed: true })
        {
            n = 0;
        }

        if (n < 1 || effective.Get(ConfigTables.NozzleDiameter) is not { IsUnparsed: false } nozzles)
        {
            return null;
        }

        // 耗材多于喷头（D-CFG-003 0.3 第 7 节）：照原版非 BBL 分组，号不小于喷头数的耗材取主喷头（ret 初值 master_extruder_id − 1）
        // 〔Lix 3bd21e04 ToolOrdering.cpp 2323–2329；OrcaSlicer 2.5.2 ToolOrdering.cpp 1841–1847〕。盘上真用到这些耗材时由 P2 FILAMENT_MAP_AUTO 判。
        // master_extruder_id 读不出时不改写，照旧判。
        string? master = null;
        if (n > nozzles.Count)
        {
            if (effective.Get("master_extruder_id") is not { IsUnparsed: false, Count: > 0 } m)
            {
                return null;
            }

            master = m.Texts[0].Trim();
        }

        var text = new System.Text.StringBuilder();
        bool identity = map is not null && map.Count == n;
        for (int i = 0; i < n; i++)
        {
            string want = i < nozzles.Count ? (i + 1).ToString(CultureInfo.InvariantCulture) : master!;
            identity &= map is not null && i < map.Count && map.Texts[i].Trim() == want;
            text.Append(i == 0 ? string.Empty : ",").Append(want);
        }

        return identity ? null : text.ToString();
    }

    /// <summary>
    /// <c>Manual</c> 模式下喷嘴簇的分组写回〔Lix 3bd21e04 ToolOrdering.cpp〕：<c>extruder_max_nozzle_count</c>
    /// 某元素大于 1 或为 nil、且不是"逐件打印且工程多于一个物体"时，返回映射文本（耗材 i &lt; 喷头数取 i + 1，其余取 <c>master_extruder_id</c>）；
    /// 与现有映射相同、键读不出或耗材多于喷头而 <c>master_extruder_id</c> 读不出时为 null（映射不改）。
    /// </summary>
    private static string? ManualMultiNozzleMapText(EffectiveConfig effective, int projectObjects)
    {
        if (effective.Get("extruder_max_nozzle_count") is not { IsUnparsed: false } counts)
        {
            return null;
        }

        bool multiNozzle = false;
        for (int i = 0; i < counts.Count; i++)
        {
            string c = counts.Texts[i].Trim();
            // nil 为 INT_MAX（原版 any_of(v > 1) 不跳过 nil）。
            multiNozzle |= c == "nil" || (long.TryParse(c, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long v) && v > 1);
        }

        bool byObject = effective.Get("print_sequence") is { IsUnparsed: false, Count: > 0 } seq && seq.Texts[0].Trim().Trim('"') == "by object";
        if (!multiNozzle || (byObject && projectObjects != 1))
        {
            return null;
        }

        EffectiveValue? map = effective.Get(ConfigTables.FilamentMap);
        int n = effective.Get("filament_colour") is { IsUnparsed: false, Count: > 0 } colours ? colours.Count
            : map is { IsUnparsed: false } ? map.Count : 0;
        if (map is { IsUnparsed: true } || n < 1 || effective.Get(ConfigTables.NozzleDiameter) is not { IsUnparsed: false } nozzles)
        {
            return null;
        }

        string? master = null;
        if (n > nozzles.Count)
        {
            // 号不小于喷头数的耗材取主喷头（原版 ret 初值 master_extruder_id − 1）。
            if (effective.Get("master_extruder_id") is not { IsUnparsed: false, Count: > 0 } m)
            {
                return null;
            }

            master = m.Texts[0].Trim();
        }

        var text = new System.Text.StringBuilder();
        bool same = map is not null && map.Count == n;
        for (int i = 0; i < n; i++)
        {
            string want = i < nozzles.Count ? (i + 1).ToString(CultureInfo.InvariantCulture) : master!;
            same &= map is not null && i < map.Count && map.Texts[i].Trim() == want;
            text.Append(i == 0 ? string.Empty : ",").Append(want);
        }

        return same ? null : text.ToString();
    }

    private static ConfigLayer? PlateMapLayer(EffectiveConfig effective, IReadOnlyList<ConfigLayer> projectLayers)
    {
        if (effective.Get(ConfigTables.FilamentMap) is not { IsUnparsed: false, Count: > 0 } map
            || ConfigLayering.Resolve(projectLayers).Get(ConfigTables.FilamentMap) is not null)
        {
            return null;
        }

        var od = new ConfigDiagnostics();
        ConfigDocument.Builder b = ConfigDocument.CreateBuilder();
        b.Set(ConfigTables.FilamentMap, ConfigLineFormat.ParseValue(ConfigTables.FilamentMap, string.Join(',', map.Texts), ParseMode.Import, ProjectScope, od));
        if (od.HasErrors)
        {
            return null;
        }

        return new ConfigLayer(ConfigLevel.Project, ProjectScope, ConfigImport.Import(b.Build(), ProjectScope, new ImportReport()), LayerOrigin.CombineRequest);
    }

    /// <summary>
    /// 映射补齐层：耗材数 N 取 <c>filament_colour</c> 的元素数；生效 <c>filament_map</c> 缺失或元素少于 N 时，
    /// 返回只含 <c>filament_map</c> = 原有元素 + 补足的 1 的一层，只有一个头时全部写 1；多于 N 时截到 N（原版多出的元素不用；切片与配置块的耗材数一致）；
    /// N 读不出、映射写坏或不需改时为 null。新层由 <see cref="MapLayer"/> 叠在 <paramref name="top"/> 之上。
    /// </summary>
    private static ConfigLayer? PadMapLayer(EffectiveConfig effective, ConfigLayer top)
    {
        int n = effective.Get("filament_colour") is { IsUnparsed: false } colours ? colours.Count : 0;
        EffectiveValue? map = effective.Get(ConfigTables.FilamentMap);
        if (n < 1 || map is { IsUnparsed: true })
        {
            return null;
        }

        int have = map?.Count ?? 0;
        bool oneHead = effective.Get(ConfigTables.NozzleDiameter) is { IsUnparsed: false, Count: 1 };
        var texts = new List<string>(n);
        bool changed = have > n;
        for (int i = 0; i < n; i++)
        {
            string t = i < have ? map!.Texts[i] : "1";
            if (oneHead && t.Trim() != "1")
            {
                t = "1";
                changed = true;
            }

            changed |= i >= have;
            texts.Add(t);
        }

        if (!changed)
        {
            return null;
        }

        return MapLayer(string.Join(',', texts), top);
    }

    /// <summary>
    /// 只含 <c>filament_map</c> = <paramref name="mapText"/> 的一层，与 <paramref name="top"/>（该组最上一层）同级同作用域、叠在它之上（层级不得下降）：
    /// 层级不低于工程级；盘级之上只收读入来源的层，工程级沿用合成来源。值读不出时为 null。
    /// </summary>
    /// <summary>
    /// 塔位夹取层：两个盘向量键各写一份，以生效配置的向量为底、只把所选盘的元素换成夹取值（float 的精确文本，向量短时照原版先补齐），其余元素照原文；层级与来源同 <see cref="MapLayer"/>。
    /// </summary>
    private static ConfigLayer? TowerClampLayer(ToolChange.TowerClamp clamp, EffectiveConfig resolved, ConfigLayer top) =>
        TowerPositionLayer(clamp.PlateIndex, clamp.ToX, clamp.ToY, resolved, top);

    private static ConfigLayer? TowerPositionLayer(int plateIndex, float x, float y, EffectiveConfig resolved, ConfigLayer top)
    {
        var od = new ConfigDiagnostics();
        ConfigDocument.Builder b = ConfigDocument.CreateBuilder();
        foreach ((string key, float v) in (ReadOnlySpan<(string, float)>)[(WipeTowerPosition.XKey, x), (WipeTowerPosition.YKey, y)])
        {
            if (resolved.Get(key)?.LineText() is not string text)
            {
                return null;
            }

            b.Set(key, ConfigLineFormat.ParseValue(key, ToolChange.TowerClamp.ReplaceAt(text, plateIndex, v), ParseMode.Import, top.Scope, od));
        }

        if (od.HasErrors)
        {
            return null;
        }

        ConfigLevel level = top.Level < ConfigLevel.Project ? ConfigLevel.Project : top.Level;
        LayerOrigin origin = level == ConfigLevel.Project ? LayerOrigin.CombineRequest : LayerOrigin.Import;
        return new ConfigLayer(level, top.Scope, ConfigImport.Import(b.Build(), top.Scope, new ImportReport()), origin);
    }

    private static ConfigLayer? MapLayer(string mapText, ConfigLayer top)
    {
        var od = new ConfigDiagnostics();
        ConfigDocument.Builder b = ConfigDocument.CreateBuilder();
        b.Set(ConfigTables.FilamentMap, ConfigLineFormat.ParseValue(ConfigTables.FilamentMap, mapText, ParseMode.Import, top.Scope, od));
        if (od.HasErrors)
        {
            return null;
        }

        ConfigLevel level = top.Level < ConfigLevel.Project ? ConfigLevel.Project : top.Level;
        LayerOrigin origin = level == ConfigLevel.Project ? LayerOrigin.CombineRequest : LayerOrigin.Import;
        return new ConfigLayer(level, top.Scope, ConfigImport.Import(b.Build(), top.Scope, new ImportReport()), origin);
    }

    /// <summary>
    /// 原版 <c>normalize_fdm_2</c> 是否关塔〔Lix 3bd21e04：PrintConfig.cpp〕：开塔、所用耗材至少 1 个、<c>timelapse_type</c> 不是平滑、
    /// <c>enable_wrapping_detection</c> 为假，且（所用耗材恰为 1 个并没有混色耗材）或（逐件打印且物体多于 1 个）。
    /// <paramref name="printFilaments"/> 为原版 <c>extruders(true)</c>（<see cref="SupportFilamentSets.PrintFilaments"/>）；null
    /// 时按"不止一个"计（换料条目耗材号 ≤ 0）。
    /// </summary>
    internal static bool PrimeTowerNormalizedOff(EffectiveConfig effective, int[]? printFilaments, int objectCount)
    {
        if (WipeTowerPosition.ParseEnable(effective.Get(WipeTowerPosition.EnableKey)?.LineText()) != true || printFilaments is { Length: 0 })
        {
            return false;
        }

        static bool True(string t) => t.Trim() == "1" || string.Equals(t.Trim(), "true", StringComparison.OrdinalIgnoreCase);
        string? Text(string key) => effective.Get(key) is { IsUnparsed: false, Count: > 0 } v ? v.LineText() : null;
        bool smooth = Text("timelapse_type")?.Trim() is "1" or "smooth";
        bool wrapping = Text("enable_wrapping_detection") is string w && True(w);
        bool anyMixed = Text("filament_is_mixed") is string m && m.Split(',').Any(True);
        bool byObject = Text("print_sequence")?.Trim().Trim('"') == "by object";
        return !smooth && !wrapping && ((printFilaments is { Length: 1 } && !anyMixed) || (byObject && objectCount > 1));
    }

    /// <summary>关塔层：只含 <c>enable_prime_tower</c> = 0。</summary>
    /// <summary>出厂表收紧后的间隙层（<see cref="MachineCalibration.Tightened"/>）：值写表的原文（精确值；不经 6 位有效数字取整，免得收紧值往不安全方向舍入）；不收紧时 null。</summary>
    private static ConfigLayer? CalibrationClearanceLayer(byte[] machineCalibration, EffectiveConfig effective, ConfigLayer top)
    {
        System.Text.Json.JsonDocument doc;
        try
        {
            doc = System.Text.Json.JsonDocument.Parse(machineCalibration);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }

        using (doc)
        {
            Func<string, string?> config = k => effective.Get(k)?.LineText();
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object || MachineCalibration.Check(doc.RootElement, config) is not null)
            {
                return null;
            }

            IReadOnlyList<(string Key, double Value, string Text)> tightened = MachineCalibration.Tightened(doc.RootElement, config);
            if (tightened.Count == 0)
            {
                return null;
            }

            var od = new ConfigDiagnostics();
            ConfigDocument.Builder b = ConfigDocument.CreateBuilder();
            foreach ((string key, double _, string text) in tightened)
            {
                b.Set(key, ConfigLineFormat.ParseValue(key, text, ParseMode.Import, top.Scope, od));
            }

            if (od.HasErrors)
            {
                return null;
            }

            ConfigLevel level = top.Level < ConfigLevel.Project ? ConfigLevel.Project : top.Level;
            LayerOrigin origin = level == ConfigLevel.Project ? LayerOrigin.CombineRequest : LayerOrigin.Import;
            return new ConfigLayer(level, top.Scope, ConfigImport.Import(b.Build(), top.Scope, new ImportReport()), origin);
        }
    }

    private static ConfigLayer? PrimeTowerOffLayer(ConfigLayer top)
    {
        var od = new ConfigDiagnostics();
        ConfigDocument.Builder b = ConfigDocument.CreateBuilder();
        b.Set(WipeTowerPosition.EnableKey, ConfigLineFormat.ParseValue(WipeTowerPosition.EnableKey, "0", ParseMode.Import, top.Scope, od));
        if (od.HasErrors)
        {
            return null;
        }

        ConfigLevel level = top.Level < ConfigLevel.Project ? ConfigLevel.Project : top.Level;
        LayerOrigin origin = level == ConfigLevel.Project ? LayerOrigin.CombineRequest : LayerOrigin.Import;
        return new ConfigLayer(level, top.Scope, ConfigImport.Import(b.Build(), top.Scope, new ImportReport()), origin);
    }

    /// <summary>耗材号表并入其中混色槽的分量（0 起，升序去重，槽号保留）。</summary>
    private static IReadOnlyList<FilamentId> WithSlotComponents(IReadOnlyList<FilamentId> ids, Mixed.MixedSlotSetup? slots)
    {
        if (slots is null)
        {
            return ids;
        }

        var raw = new int[ids.Count];
        for (int i = 0; i < raw.Length; i++)
        {
            raw[i] = ids[i].Value;
        }

        int[] all = WithSlotIds(raw, slots);
        if (all.Length == raw.Length)
        {
            return ids;
        }

        var result = new FilamentId[all.Length];
        for (int i = 0; i < all.Length; i++)
        {
            result[i] = new FilamentId(all[i]);
        }

        return result;
    }

    // 〔FilamentMixer.cpp expand_mixed_filaments〕展开后与原表求并（PrintApply.cpp insert）。
    private static int[] WithSlotIds(int[] ids, Mixed.MixedSlotSetup slots)
    {
        var set = new SortedSet<int>(ids);
        set.UnionWith(Mixed.FilamentMixer.ExpandMixedFilaments(ids, slots.IsMixed, slots.Components));
        return set.Count == ids.Length ? ids : [.. set];
    }

    /// <summary>螺旋花瓶下物体用到混色槽即报错〔Lix 3bd21e04：Print.cpp，同"多于一种材料"的文案〕；与区域表给出的条目合并。</summary>
    private static IReadOnlyList<string> SpiralWithSlots(IReadOnlyList<string> spiral, EffectiveConfig effective, Scene scene, int[][] usedPerObject, Mixed.MixedSlotSetup? slots)
    {
        if (slots is null || effective.Get("spiral_mode") is not { IsUnparsed: false, Count: 1 } sm || sm.Texts[0].Trim() is not ("1" or "true"))
        {
            return spiral;
        }

        var result = new List<string>(spiral);
        for (int o = 0; o < scene.Objects.Count && o < usedPerObject.Length; o++)
        {
            string text = "object '" + scene.Objects[o].Name + "': Spiral (vase) mode does not work when an object contains more than one material.";
            if (Array.Exists(usedPerObject[o], slots.IsMixedSlot) && !result.Contains(text))
            {
                result.Add(text);
            }
        }

        return result;
    }

    private static ConfigLayer? SpiralNormalizeLayer(EffectiveConfig effective, ConfigLayer top)
    {
        if (effective.Get("spiral_mode") is not { IsUnparsed: false, Count: 1 } sm || sm.Texts[0].Trim() is not ("1" or "true"))
        {
            return null;
        }

        var od = new ConfigDiagnostics();
        ConfigDocument.Builder b = ConfigDocument.CreateBuilder();
        void Set(string key, string text) => b.Set(key, ConfigLineFormat.ParseValue(key, text, ParseMode.Import, top.Scope, od));
        string Zeros(string key) => effective.Get(key) is { IsUnparsed: false, Count: > 0 } v ? string.Join(",", Enumerable.Repeat("0", v.Count)) : "0";
        Set("retract_when_changing_layer", Zeros("retract_when_changing_layer"));
        Set("filament_retract_when_changing_layer", Zeros("filament_retract_when_changing_layer"));
        Set("wall_loops", "1");
        Set("alternate_extra_wall", "0");
        Set("top_shell_layers", "0");
        Set("sparse_infill_density", "0%");
        if (od.HasErrors)
        {
            return null;
        }

        ConfigLevel level = top.Level < ConfigLevel.Project ? ConfigLevel.Project : top.Level;
        LayerOrigin origin = level == ConfigLevel.Project ? LayerOrigin.CombineRequest : LayerOrigin.Import;
        return new ConfigLayer(level, top.Scope, ConfigImport.Import(b.Build(), top.Scope, new ImportReport()), origin);
    }

    /// <summary>
    /// 按头层高规划层〔Lix 3bd21e04 Slicing.cpp apply_extruder_layer_height_plan〕：<c>extruder_layer_height</c>
    /// 有一项大于 EPSILON 时返回含规划标记（与要改的 <c>layer_height</c>、<c>extruder_layer_height</c>）的一层；没有显式首选层高，或
    /// 规划的输入键写坏（nil、不可解析；由 P2 照常按 E-CFG-PARSE 等判）时为 null。层级与来源同 <see cref="MapLayer"/>。
    /// </summary>
    private static ConfigLayer? ExtruderLayerHeightPlanLayer(EffectiveConfig effective, ConfigLayer top)
    {
        if (PlanFloats(effective, "extruder_layer_height") is not { } stored || PlanFloats(effective, "nozzle_diameter") is not { } nozzles
            || PlanFloats(effective, "min_layer_height") is not { } mins)
        {
            return null;
        }

        double? baseHeight = null;
        if (effective.Get("layer_height") is { } lh)
        {
            if (lh.IsUnparsed || lh.Count != 1 || !ConfigNumber.TryParseDouble(lh.Texts[0].Trim(), out double b))
            {
                return null;
            }

            baseHeight = b;
        }

        bool exact = effective.Get("extruder_layer_height_exact") is { IsUnparsed: false, Count: 1 } ex && ex.Texts[0].Trim() is "1" or "true";
        if (Slicing.MultiHead.ExtruderLayerHeightPlanning.Apply(stored, nozzles, baseHeight, exact, mins) is not { } applied)
        {
            return null;
        }

        var od = new ConfigDiagnostics();
        ConfigDocument.Builder b2 = ConfigDocument.CreateBuilder();
        void Set(string key, string text) => b2.Set(key, ConfigLineFormat.ParseValue(key, text, ParseMode.Import, top.Scope, od));
        Set(Slicing.MultiHead.ExtruderLayerHeightPlanning.PlannedKey, "1");
        if (applied.LayerHeight is double grid)
        {
            Set("layer_height", ConfigNumber.FormatGeneratedFloat(grid));
        }

        if (applied.Heights is { } heights)
        {
            Set("extruder_layer_height", string.Join(',', heights.Select(ConfigNumber.FormatGeneratedFloat)));
        }

        if (od.HasErrors)
        {
            return null;
        }

        ConfigLevel level = top.Level < ConfigLevel.Project ? ConfigLevel.Project : top.Level;
        LayerOrigin origin = level == ConfigLevel.Project ? LayerOrigin.CombineRequest : LayerOrigin.Import;
        return new ConfigLayer(level, top.Scope, ConfigImport.Import(b2.Build(), top.Scope, new ImportReport()), origin);
    }

    private static double[]? PlanFloats(EffectiveConfig effective, string key)
    {
        if (effective.Get(key) is not { } v)
        {
            return [];
        }

        if (v.IsUnparsed)
        {
            return null;
        }

        var values = new double[v.Count];
        for (int i = 0; i < v.Count; i++)
        {
            if (!ConfigNumber.TryParseDouble(v.Texts[i].Trim(), out values[i]))
            {
                return null;
            }
        }

        return values;
    }

    /// <summary>
    /// 带规划标记时，物体设置里写了 <c>layer_height</c> 的物体按规划后的各头层高调匀该值
    /// 〔Lix 3bd21e04 PrintApply.cpp fit_object_layer_height；Slicing.cpp effective_object_layer_height〕。
    /// 没有物体要改时返回原场景。物体层高读不出时不改（由区域配置表照常报）。
    /// </summary>
    private static Scene FitObjectLayerHeights(Scene scene, EffectiveConfig effective)
    {
        if (effective.Get(Slicing.MultiHead.ExtruderLayerHeightPlanning.PlannedKey) is not { IsUnparsed: false, Count: 1 } marker || marker.Texts[0].Trim() is not ("1" or "true")
            || PlanFloats(effective, "extruder_layer_height") is not { } heights || PlanFloats(effective, "nozzle_diameter") is not { } nozzles)
        {
            return scene;
        }

        List<ModelObject>? objects = null;
        for (int o = 0; o < scene.Objects.Count; o++)
        {
            ModelObject obj = scene.Objects[o];
            string? text = null;
            foreach (KeyValuePair<string, string> kv in obj.Settings)
            {
                if (kv.Key == "layer_height")
                {
                    text = kv.Value; // 同键取最后一项
                }
            }

            if (text is null || !ConfigNumber.TryParseDouble(text.Trim(), out double own))
            {
                continue;
            }

            double fitted = Slicing.MultiHead.ExtruderLayerHeightPlanning.EffectiveObjectLayerHeight(heights, nozzles, own);
            if (Math.Abs(fitted - own) <= Slicing.MultiHead.ExtruderLayerHeightPlanning.Epsilon)
            {
                continue;
            }

            var settings = new List<KeyValuePair<string, string>>(obj.Settings.Count);
            foreach (KeyValuePair<string, string> kv in obj.Settings)
            {
                if (kv.Key != "layer_height")
                {
                    settings.Add(kv);
                }
            }

            settings.Add(new("layer_height", ConfigNumber.FormatGeneratedFloat(fitted)));
            objects ??= [.. scene.Objects];
            objects[o] = obj.With(obj.Parts, settings);
        }

        if (objects is null)
        {
            return scene;
        }

        return new Scene(scene.Style, objects, scene.Plates, scene.Report, scene.Features, scene.PlateSettings, sourceFormat: scene.SourceFormat)
        {
            GeneratorApplication = scene.GeneratorApplication,
            GeneratorOrcaSlicer = scene.GeneratorOrcaSlicer,
            CustomGcodes = scene.CustomGcodes,
        };
    }

    private static bool SwitchOn(EffectiveConfig effective, string key) =>
        effective.Get(key) is { IsUnparsed: false, Count: 1, Definition: { } def } v
        && ConfigTypes.TryParseElement(def, v.Texts[0], false, out TypedElement value, out _)
        && ConfigTypes.TryParseElement(def, "1", false, out TypedElement one, out _)
        && value == one;

    private static string? PrinterModel(EffectiveConfig effective) =>
        effective.Get("printer_model") is { IsUnparsed: false, Count: 1 } v ? v.Texts[0] : null;

    private static IEnumerable<SupportReason> MapReasons(IReadOnlyList<ConfigUnsupportedReason> reasons, EffectiveConfig effective)
    {
        foreach (ConfigUnsupportedReason r in reasons)
        {
            string value = r.Key.Length == 0 ? string.Empty : effective.Get(r.Key)?.LineText() ?? effective.GetUnrecognizedText(r.Key) ?? string.Empty;
            if (ConfigBlockExclusion.IsCredential(r.Key))
            {
                value = ConfigBlockExclusion.RedactedText;
            }

            yield return SupportRuleEval.Config(r.Key, value, ConfigReasonCode,
                ("slot", r.Slot >= 0 ? r.Slot.ToString(CultureInfo.InvariantCulture) : null), ("detail", r.Detail));
        }
    }

    private static bool AnyPart(Scene scene, PartKind kind)
    {
        foreach (ModelObject o in scene.Objects)
        {
            foreach (Part p in o.Parts)
            {
                if (p.Kind == kind)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool AnyObjectWithoutPrintableOrModifier(Scene scene)
    {
        foreach (ModelObject o in scene.Objects)
        {
            bool any = false;
            foreach (Part p in o.Parts)
            {
                any |= p.Kind is PartKind.Printable or PartKind.Modifier;
            }

            if (!any)
            {
                return true;
            }
        }

        return false;
    }

    private static bool AnyObjectWithoutPrintable(Scene scene)
    {
        foreach (ModelObject o in scene.Objects)
        {
            bool any = false;
            foreach (Part p in o.Parts)
            {
                any |= p.Kind == PartKind.Printable;
            }

            if (!any && o.Instances.Count > 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>落床后的沉入断言：STL / OBJ / AMF 施加 T 之后仍沉入说明平移实现错了：内部错误 70；床形不合格未求 T 时不判（任务由 BED_SHAPE 判不支持）。3MF 沉入照原版从床面起切，不判。</summary>
    internal static void CheckSunkAfterBedDrop(PreparedScene prepared, bool meshFile, bool bedDropSkipped)
    {
        if (meshFile && !bedDropSkipped && IsSunk(prepared))
        {
            throw BedDrop.Internal("the instance is still below the bed after the bed drop translation");
        }
    }

    private static bool IsSunk(PreparedScene prepared)
    {
        TaskTranslation t = prepared.Objects.Translation;
        foreach (PreparedPart p in prepared.Parts)
        {
            if (p.Kind != ScenePartKind.Printable)
            {
                continue;
            }

            foreach (Point3 v in p.Mesh.Vertices)
            {
                if (t.ZToBed(v.Z) < 0)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Effective per-part <c>extruder</c>: part settings, then object settings, else 1. The value 0 means
    /// "inherit": a part with 0 takes the object's value, an object with 0 (or none) takes filament 1〔Lix：Model.cpp
    /// <c>ModelVolume::extruder_id</c>〕. Any other value that is not a whole
    /// number 1…max has no meaning: the part has no filament here, P2 is told through a <c>PART_EXTRUDER_INVALID</c> reason, and
    /// <see cref="FilamentOf"/> ends the run as unsupported.
    /// </summary>
    private sealed class PartFilaments(Scene scene, int filamentCount) : IPartFilaments
    {
        public bool UsesDefault(ObjectIndex obj, PartIndex part)
        {
            ModelObject o = scene.Objects[obj.Value];
            return Setting(o.Parts[part.Value].Settings) is null && Setting(o.Settings) is null;   // Setting 已把 0（继承）当作未设
        }

        public FilamentId FilamentOf(ObjectIndex obj, PartIndex part) =>
            Find(obj.Value, part.Value, out string? text)
            ?? throw new PipelineFailureException(GeoErrorCategory.Unsupported, Messages.MessageTable.Text(PartExtruderCode + ".lookup", ("value", text ?? string.Empty)));

        public FilamentId? Find(int obj, int part, out string? text)
        {
            ModelObject o = scene.Objects[obj];
            text = Setting(o.Parts[part].Settings) ?? Setting(o.Settings);
            if (text is null)
            {
                return FilamentId.FromConfigExtruder(1);
            }

            KeyDefinition def = KeyRegistry.Find(ExtruderKey)!;
            if (!ConfigTypes.TryParseElement(def, text, false, out TypedElement e, out _) || e.Kind != TypedKind.Whole)
            {
                return null; // 写不成整数：原版同样加载失败〔Lix bbs_3mf.cpp〕
            }

            // 照原版，≤ 0 为继承（零件 → 物体 → 耗材 1）〔Lix PrintObject.cpp〕，大于耗材数的收回到耗材 1〔Lix PrintObject.cpp clamp_feature_filament_to_valid〕。
            if (e.IntegerValue < 1)
            {
                string? objectText = Setting(o.Settings);
                return text != objectText && objectText is not null ? FindObjectLevel(objectText) : FilamentId.FromConfigExtruder(1);
            }

            if (e.IntegerValue > filamentCount || e.IntegerValue > FilamentId.MaxCount)
            {
                // 多零件物体的零件值超出耗材数时读入改为 0（继承物体）〔Lix bbs_3mf.cpp〕；物体值超出时为耗材 1。
                string? objectText = Setting(o.Settings);
                return text != objectText && objectText is not null ? FindObjectLevel(objectText) : FilamentId.FromConfigExtruder(1);
            }

            return FilamentId.FromConfigExtruder((int)e.IntegerValue);
        }

        private FilamentId? FindObjectLevel(string text)
        {
            KeyDefinition def = KeyRegistry.Find(ExtruderKey)!;
            if (!ConfigTypes.TryParseElement(def, text, false, out TypedElement e, out _) || e.Kind != TypedKind.Whole)
            {
                return null;
            }

            return e.IntegerValue < 1 || e.IntegerValue > filamentCount || e.IntegerValue > FilamentId.MaxCount ? FilamentId.FromConfigExtruder(1) : FilamentId.FromConfigExtruder((int)e.IntegerValue);
        }

        private static string? Setting(IReadOnlyList<KeyValuePair<string, string>> settings)
        {
            string? v = null;
            foreach (KeyValuePair<string, string> kv in settings)
            {
                if (kv.Key == ExtruderKey)
                {
                    v = kv.Value;
                }
            }

            // 0 = 继承上一层（零件 → 物体 → 耗材 1），与未设相同。
            return v is not null && v.Trim() == "0" ? null : v;
        }
    }
}
