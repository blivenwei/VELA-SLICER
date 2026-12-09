using System;
using System.Buffers.Text;
using System.Text;
using System.Text.Json;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// 工程命令载荷的原版契约记录（RC2 <c>Orca.Contracts</c>）与其反序列化的拒绝文本。原版用 <c>request.Payload.Deserialize&lt;T&gt;(WorkerProtocol.JsonOptions)</c>（Web
/// 缺省：属性名不分大小写、数字可写成字符串；.NET 10），
/// 收不下时把 <c>JsonException</c> 的原文回 InvalidArgument："The JSON value could not be converted to {类型}. Path: {路径} | LineNumber: {行} |
/// BytePositionInLine: {位置}."。
/// 照 System.Text.Json 的做法：按载荷原文逐个读属性（未知属性跳过），第一个收不下的值报错；位置为读完该值首个记号后的字节数。类型名：位置记录的构造参数记记录名，init 属性记属性类型，数组元素记元素类型；记录、数组本身的记号不对记其自身类型。
/// </summary>
internal sealed class ProjectContract
{
    private enum Kind
    {
        Record,
        Guid,
        UInt64,
        Int64,
        Int32,
        UInt32,
        Double,
        Bool,
        Enum,
        String,
        Element,
        Array,
        IntMap,
    }

    private readonly Kind kind;

    private readonly string type;

    private readonly bool nullable;

    private readonly bool positional;

    private readonly (string Name, ProjectContract Type)[] fields;

    private readonly ProjectContract? element;

    private ProjectContract(Kind kind, string type, bool nullable = false, bool positional = true, (string, ProjectContract)[]? fields = null, ProjectContract? element = null)
    {
        this.kind = kind;
        this.type = type;
        this.nullable = nullable;
        this.positional = positional;
        this.fields = fields ?? [];
        this.element = element;
    }

    // ---- 值类型 ----

    private static readonly ProjectContract G = new(Kind.Guid, "System.Guid");
    private static readonly ProjectContract U64 = new(Kind.UInt64, "System.UInt64");
    private static readonly ProjectContract U64N = new(Kind.UInt64, "System.UInt64", nullable: true);
    private static readonly ProjectContract I64 = new(Kind.Int64, "System.Int64");
    private static readonly ProjectContract I64N = new(Kind.Int64, "System.Int64", nullable: true);
    private static readonly ProjectContract I32 = new(Kind.Int32, "System.Int32");
    private static readonly ProjectContract U32 = new(Kind.UInt32, "System.UInt32");
    private static readonly ProjectContract F64 = new(Kind.Double, "System.Double");
    private static readonly ProjectContract B = new(Kind.Bool, "System.Boolean");
    private static readonly ProjectContract BN = new(Kind.Bool, "System.Boolean", nullable: true);
    private static readonly ProjectContract S = new(Kind.String, "System.String", nullable: true);
    private static readonly ProjectContract E = new(Kind.Element, "System.Text.Json.JsonElement", nullable: true);
    private static readonly ProjectContract Texts = new(Kind.Array, "System.String[]", nullable: true, element: S);
    private static readonly ProjectContract IntMap = new(Kind.IntMap, "System.Collections.Generic.Dictionary`2[System.Int32,System.Int32]", nullable: true, element: I32);

    private static ProjectContract Record(string name, params (string, ProjectContract)[] fields) =>
        new(Kind.Record, "Orca.Contracts." + name, nullable: true, fields: fields);

    /// <summary>五项编辑绑定（sessionId、authorityId、expectedNativeRevision、expectedSceneRevision、publishedSceneRevision）之后接 <paramref name="rest"/>。</summary>
    private static ProjectContract Edit(string name, params (string, ProjectContract)[] rest) =>
        Record(name, [("sessionId", G), ("authorityId", G), ("expectedNativeRevision", U64), ("expectedSceneRevision", I64), ("publishedSceneRevision", I64), .. rest]);

    /// <summary>三项绑定（sessionId、authorityId、expectedNativeRevision）之后接 <paramref name="rest"/>。</summary>
    private static ProjectContract Bound(string name, params (string, ProjectContract)[] rest) =>
        Record(name, [("sessionId", G), ("authorityId", G), ("expectedNativeRevision", U64), .. rest]);

    // ---- 契约记录（RC2 Orca.Contracts） ----

    public static readonly ProjectContract AuthorityRequest = Bound("ProjectAuthorityRequest");

    public static readonly ProjectContract WorkerOpenInput = Record("ProjectWorkerOpenInput",
        ("identity", Record("ProjectPipelineIdentity", ("sessionId", G), ("requestId", G), ("sceneRevision", I64), ("sourceSha256", S))),
        ("inputPath", S), ("processFollowsNozzle", B), ("nozzleFilamentEnabled", B), ("publishedSceneRevision", I64N), ("requireLoadProgress", B), ("displayName", S),
        ("autoGenerateGradients", B), ("sourceFile", S), ("userPresetDirectory", S), // 用户预设目录（我方扩展）
        ("switchDefaults", E)); // U1-TCO 开关的本机默认（我方扩展）

    public static readonly ProjectContract WorkerSliceInput = Bound("ProjectWorkerSliceInput",
        ("plateEntityId", U64), ("sceneRevision", I64), ("outputPath", S), ("previewOutputPath", S),
        ("tco", Record("TcoSliceRequest", ("calibrationBase", E), ("calibrationBaseSha256", S), ("materials", E), ("configurationOverridesJson", S), ("sessionId", G))),
        ("dimensionCalibration", E)); // 尺寸校准套用表（我方扩展）：任何 JSON 值，契约这一步不因它拒收

    public static readonly ProjectContract WorkerMeshInput = Bound("ProjectWorkerMeshInput",
        ("plateEntityId", U64), ("objectIndex", U32), ("volumeIndex", U32), ("outputPath", S));

    public static readonly ProjectContract ExportStlInput = Bound("ProjectExportStlInput", ("targets", E), ("each", B), ("outputs", Texts));

    public static readonly ProjectContract WorkerPaintInput = Bound("ProjectWorkerPaintInput", ("plateEntityId", U64), ("outputPath", S), ("effective", B));

    public static readonly ProjectContract PrinterPreviewInput = Bound("ProjectPrinterPreviewInput", ("printer", S));

    public static readonly ProjectContract SaveInput = Bound("ProjectSaveInput", ("outputPath", S), ("overwrite", B),
        ("compatibility", Record("Snapmaker24ExportOptions", ("acceptAdjustments", B), ("filamentIdentity", new ProjectContract(Kind.Enum, "Orca.Contracts.FilamentIdentityMode")))),
        ("colourSource", Record("ProjectColourSource", ("schemaVersion", I32), ("printer", S),
            ("filaments", new ProjectContract(Kind.Array, "Orca.Contracts.ColourSourceFilament[]", nullable: true,
                element: Record("ColourSourceFilament", ("name", S), ("type", S), ("colour", S), ("vendor", S)))),
            ("junctionWasSpecified", B))));

    public static readonly ProjectContract GlobalConfigurationInput = Edit("ProjectGlobalConfigurationInput", ("overrides", E));

    public static readonly ProjectContract ObjectConfigurationInput = Edit("ProjectObjectConfigurationInput", ("objectId", U64), ("volumeId", I64), ("config", E));

    public static readonly ProjectContract FilamentPresetInput = Edit("ProjectFilamentPresetInput",
        ("slot", I32), ("preset", S), ("userPresetDirectory", S), ("keepEdits", B), ("autoFlush", B));

    public static readonly ProjectContract FilamentCountInput = Edit("ProjectFilamentCountInput",
        ("op", S), ("colour", S), ("preset", S), ("slot", I32), ("replaceWith", I32));

    public static readonly ProjectContract PrinterInput = Edit("ProjectPrinterInput", ("printer", S), ("transfer", B));

    public static readonly ProjectContract ProcessPresetInput = Edit("ProjectProcessPresetInput", ("process", S), ("userPresetDirectory", S), ("transfer", B));

    public static readonly ProjectContract PlateConfigurationInput = Edit("ProjectPlateConfigurationInput", ("plateEntityId", U64), ("settings", E));

    public static readonly ProjectContract CutInput = Edit("ProjectCutInput", ("objectId", U64), ("instanceId", U64), ("cut", E));

    public static readonly ProjectContract TransformsInput = Edit("ProjectTransformsInput", ("transforms", E));

    public static readonly ProjectContract GeometryToolsInput = Edit("ProjectGeometryToolsInput", ("objectId", U64), ("instanceId", U64), ("options", E));

    public static readonly ProjectContract LayerHeightInput = Edit("ProjectLayerHeightInput", ("objectId", U64), ("options", E));

    public static readonly ProjectContract OrientInput = Edit("ProjectOrientInput", ("targets", E));

    /// <summary><c>ProjectDeleteInput</c>：目标 [{objectId, instanceId, volumeId}]，形状由 <see
    /// cref="SlicerNet.Core.Session.ModelDeleteEdit.Project"/> 查。</summary>
    public static readonly ProjectContract DeleteInput = Edit("ProjectDeleteInput", ("targets", E));

    /// <summary><c>ProjectVolumeEditInput</c>：<c>edit</c> 的形状由 <see cref="SlicerNet.Core.Session.VolumeEdit.Project"/> 查。</summary>
    public static readonly ProjectContract VolumeEditInput = Edit("ProjectVolumeEditInput", ("edit", E));

    /// <summary><c>ProjectTextEditInput</c>（D-TXT-002）：<c>edit</c> 的形状由 <see cref="SlicerNet.Core.Session.BambuTextEdit.Project"/> 查。</summary>
    public static readonly ProjectContract TextEditInput = Edit("ProjectTextEditInput", ("edit", E));

    /// <summary><c>ProjectLayerRangesEditInput</c>：<c>edit</c> 的形状由 <see cref="SlicerNet.Core.Session.LayerRangesEdit.Project"/> 查。</summary>
    public static readonly ProjectContract LayerRangesEditInput = Edit("ProjectLayerRangesEditInput", ("edit", E));

    /// <summary><c>ProjectReloadVolumesInput</c>：三个数组的形状由 <see cref="SlicerNet.Core.Session.VolumeReloadEdit.Project"/> 查。</summary>
    public static readonly ProjectContract ReloadVolumesInput = Edit("ProjectReloadVolumesInput", ("files", E), ("targets", E), ("replacements", E));

    /// <summary><c>ProjectRepairVolumesInput</c>：<c>targets</c> 的形状由 <see cref="SlicerNet.Core.Session.MeshRepairEdit.Project"/> 查。</summary>
    public static readonly ProjectContract RepairVolumesInput = Edit("ProjectRepairVolumesInput", ("targets", E));

    public static readonly ProjectContract AnnotationInput = Edit("ProjectAnnotationInput", ("paintPath", S), ("stroke", E));

    /// <summary><c>ProjectAppendInput</c>：<c>members</c>（粘贴，可缺）与 <c>filamentMap</c>（可缺）的形状由 <see cref="ProjectAppendCommand"/> 查。</summary>
    public static readonly ProjectContract AppendInput = Edit("ProjectAppendInput", ("inputPath", S), ("plateEntityId", U64), ("sourceFile", S), ("members", E), ("filamentMap", E));

    public static readonly ProjectContract ArrangeInput = Edit("ProjectArrangeInput",
        ("scope", S), ("plateEntityId", U64N), ("spacing", F64), ("rotation", B), ("multiMaterials", B), ("alignToYAxis", BN), ("createPlates", B));

    /// <summary><c>ProjectMixedFilamentInput</c>：<c>MixedFilamentRecipe</c> 是 init 属性记录（报属性类型），其余为位置记录。</summary>
    public static readonly ProjectContract MixedFilamentInput = Edit("ProjectMixedFilamentInput",
        ("edit", Record("MixedFilamentEdit",
            ("operation", S),
            ("recipe", new ProjectContract(Kind.Record, "Orca.Contracts.MixedFilamentRecipe", nullable: true, positional: false, fields:
            [
                ("stableId", U64), ("virtualId", I32), ("uiMode", I32), ("componentA", I32), ("componentB", I32), ("ratioA", I32), ("ratioB", I32),
                ("mixBPercent", I32), ("manualPattern", S), ("gradientComponentIds", S), ("gradientComponentWeights", S), ("distributionMode", I32),
                ("localZMaxSublayers", I32), ("gradientEnabled", B), ("gradientStart", F64), ("gradientEnd", F64), ("componentASurfaceOffset", F64),
                ("componentBSurfaceOffset", F64), ("enabled", B), ("deleted", B), ("custom", B), ("originAuto", B), ("pointillismAllFilaments", B),
                ("displayColor", S),
            ])),
            ("stableId", U64), ("targetColor", S), ("minimumMixPercent", I32), ("sourceAssignments", IntMap),
            ("synchronization", Record("MixedFilamentSynchronization", ("presets", Texts), ("colors", Texts), ("definitions", S), ("assignments", IntMap))))));

    public static readonly ProjectContract SnapshotCaptureRequest = Record("ProjectSnapshotCaptureRequest",
        ("workerGeneration", G), ("sessionId", G), ("authorityId", G), ("expectedNativeRevision", U64), ("expectedSceneRevision", I64));

    public static readonly ProjectContract SnapshotReleaseRequest = Record("ProjectSnapshotReleaseRequest",
        ("workerGeneration", G), ("sessionId", G), ("authorityId", G), ("snapshotId", G), ("captureRequestId", G));

    public static readonly ProjectContract SnapshotStageRequest = Record("ProjectSnapshotStageRequest",
        ("workerGeneration", G), ("sessionId", G), ("targetAuthorityId", G), ("expectedTargetNativeRevision", U64), ("expectedSceneRevision", I64),
        ("snapshotAuthorityId", G), ("snapshotId", G), ("captureRequestId", G));

    public static readonly ProjectContract SnapshotDiscardRequest = Record("ProjectSnapshotDiscardRequest", ("stageRequestId", G), ("binding", SnapshotStageRequest));

    public static readonly ProjectContract SnapshotRestoreLiveInput = Record("ProjectSnapshotRestoreLiveInput",
        ("workerGeneration", G), ("sessionId", G), ("authorityId", G), ("expectedNativeRevision", U64), ("expectedSceneRevision", I64),
        ("publishedSceneRevision", I64), ("snapshotId", G));

    /// <summary><c>ProjectInstancePrintableInput</c>：<c>targets</c> 的形状由 <see
    /// cref="SlicerNet.Core.Session.InstancePrintableEdit.Project"/> 查。</summary>
    public static readonly ProjectContract InstancePrintableInput = Edit("ProjectInstancePrintableInput", ("targets", E), ("printable", B));

    /// <summary><c>ProjectConvertUnitsInput</c>：<c>conversion</c> 与 <c>targets</c> 的取值由 <see
    /// cref="SlicerNet.Core.Session.UnitConvertEdit.Project"/> 查。</summary>
    public static readonly ProjectContract ConvertUnitsInput = Edit("ProjectConvertUnitsInput", ("conversion", S), ("targets", E));

    /// <summary><c>ProjectLocalStretchInput</c>：<c>stretch</c> 的取值由 <see cref="SlicerNet.Core.Session.LocalStretchEdit.Project"/> 查。</summary>
    public static readonly ProjectContract LocalStretchInput = Edit("ProjectLocalStretchInput", ("objectId", U64), ("stretch", E));

    public static readonly ProjectContract InvalidateCutInput = Edit("ProjectInvalidateCutInput", ("objectId", U64));

    /// <summary><c>ProjectInstancesToObjectsInput</c>：<c>instanceIds</c> 的取值由 <see
    /// cref="SlicerNet.Core.Session.InstanceSplitEdit.Project"/> 查。</summary>
    public static readonly ProjectContract InstancesToObjectsInput = Edit("ProjectInstancesToObjectsInput", ("objectId", U64), ("instanceIds", E));

    /// <summary><c>ProjectAssembleInput</c>：<c>targets</c> 与 <c>name</c> 的取值由 <see cref="SlicerNet.Core.Session.AssembleEdit.Project"/> 查。</summary>
    public static readonly ProjectContract AssembleInput = Edit("ProjectAssembleInput", ("targets", E), ("name", S));

    /// <summary><c>ProjectMeshBooleanInput</c>：取值由 <see cref="SlicerNet.Core.Session.MeshBooleanEdit.Project"/> 查。</summary>
    public static readonly ProjectContract MeshBooleanInput = Edit("ProjectMeshBooleanInput", ("operation", S), ("target", S), ("objectId", U64), ("instanceId", U64),
        ("a", E), ("b", E), ("keepOriginal", B), ("entityOnly", B), ("keepPaint", B));

    // ---- 反序列化 ----

    /// <summary>载荷按本记录反序列化：收得下返回 null，否则返回原版 <c>JsonException</c> 的原文。</summary>
    public string? Refusal(JsonElement payload)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(payload.GetRawText());
        var reader = new Utf8JsonReader(utf8);
        if (!reader.Read())
        {
            return null;
        }

        if (Walk(ref reader, this, "$", type) is not { } failed)
        {
            return null;
        }

        long consumed = reader.BytesConsumed;
        int line = 0;
        long start = 0;
        for (int i = 0; i < consumed; i++)
        {
            if (utf8[i] == (byte)'\n')
            {
                line++;
                start = i + 1;
            }
        }

        return "The JSON value could not be converted to " + failed.Type + ". Path: " + failed.Path + " | LineNumber: " + line
            + " | BytePositionInLine: " + (consumed - start) + ".";
    }

    /// <summary>读当前值（读取器在值的首个记号上）；收不下返回（类型名, 路径），读取器停在出错的记号上。<paramref name="frame"/> 为记号转换失败时报的类型名。</summary>
    private static (string Type, string Path)? Walk(ref Utf8JsonReader reader, ProjectContract t, string path, string frame)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return t.nullable ? null : (frame, path);
        }

        switch (t.kind)
        {
            case Kind.Record:
                if (reader.TokenType != JsonTokenType.StartObject)
                {
                    return (t.type, path);
                }

                while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
                {
                    string name = reader.GetString()!;
                    ProjectContract? member = null;
                    foreach ((string n, ProjectContract f) in t.fields)
                    {
                        if (string.Equals(n, name, StringComparison.OrdinalIgnoreCase))
                        {
                            member = f;
                            break;
                        }
                    }

                    reader.Read();
                    if (member is null)
                    {
                        reader.Skip();
                    }
                    else if (Walk(ref reader, member, path + "." + name, t.positional ? t.type : member.type) is { } failed)
                    {
                        return failed;
                    }
                }

                return null;

            case Kind.Array:
                if (reader.TokenType != JsonTokenType.StartArray)
                {
                    return (t.type, path);
                }

                for (int i = 0; reader.Read() && reader.TokenType != JsonTokenType.EndArray; i++)
                {
                    if (Walk(ref reader, t.element!, path + "[" + i + "]", t.element!.type) is { } failed)
                    {
                        return failed;
                    }
                }

                return null;

            case Kind.IntMap:
                if (reader.TokenType != JsonTokenType.StartObject)
                {
                    return (t.type, path);
                }

                while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
                {
                    string key = reader.GetString()!;
                    if (!Utf8Parser.TryParse(Encoding.UTF8.GetBytes(key), out int _, out int used) || used != Encoding.UTF8.GetByteCount(key))
                    {
                        return (t.element!.type, path + Segment(key));
                    }

                    reader.Read();
                    if (Walk(ref reader, t.element!, path + Segment(key), t.element!.type) is { } failed)
                    {
                        return failed;
                    }
                }

                return null;

            case Kind.Element:
                reader.Skip();
                return null;

            default:
                return Scalar(ref reader, t.kind) ? null : (frame, path);
        }
    }

    /// <summary>路径的属性段（System.Text.Json <c>ReadStack</c>）：名字带特殊字符时写成 <c>['名']</c>，否则 <c>.名</c>。</summary>
    private static string Segment(string name) => name.AsSpan().IndexOfAny(PathSpecials) >= 0 ? "['" + name + "']" : "." + name;

    private static readonly System.Buffers.SearchValues<char> PathSpecials = System.Buffers.SearchValues.Create(". '/\"[]()\t\n\r\f\b\\\u0085\u2028\u2029");

    /// <summary>值类型与字符串的记号转换（System.Text.Json 的转换器）：数也收数字串（AllowReadingFromString，串须整段可解析）。</summary>
    private static bool Scalar(ref Utf8JsonReader reader, Kind kind)
    {
        switch (kind)
        {
            case Kind.String:
                return reader.TokenType == JsonTokenType.String;
            case Kind.Bool:
                return reader.TokenType is JsonTokenType.True or JsonTokenType.False;
            case Kind.Guid:
                return reader.TokenType == JsonTokenType.String && reader.TryGetGuid(out _);
            case Kind.Enum:
                return reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out _);
        }

        if (reader.TokenType == JsonTokenType.Number)
        {
            return kind switch
            {
                Kind.UInt64 => reader.TryGetUInt64(out _),
                Kind.Int64 => reader.TryGetInt64(out _),
                Kind.Int32 => reader.TryGetInt32(out _),
                Kind.UInt32 => reader.TryGetUInt32(out _),
                _ => reader.TryGetDouble(out double d) && double.IsFinite(d),
            };
        }

        if (reader.TokenType != JsonTokenType.String)
        {
            return false;
        }

        ReadOnlySpan<byte> text = Encoding.UTF8.GetBytes(reader.GetString()!);
        int used;
        bool ok = kind switch
        {
            Kind.UInt64 => Utf8Parser.TryParse(text, out ulong _, out used),
            Kind.Int64 => Utf8Parser.TryParse(text, out long _, out used),
            Kind.Int32 => Utf8Parser.TryParse(text, out int _, out used),
            Kind.UInt32 => Utf8Parser.TryParse(text, out uint _, out used),
            // 带引号的 "NaN"、"Infinity" 原版收下（W 第 2 期探针），之后由各命令的取值检查拒。
            _ => Utf8Parser.TryParse(text, out double _, out used),
        };
        return ok && used == text.Length;
    }
}
