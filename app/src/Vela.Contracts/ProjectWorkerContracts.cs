using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text;
namespace Vela.Contracts;

/// <summary>DisplayName: the file name the project's changed presets carry; null: the opened file's own name.
/// AutoGenerateGradients: the "auto_generate_gradients" preference (off by default); the project keeps the value it was opened with.
/// SourceFile: the user's own file the owned InputPath was copied from, recorded as the parts' source; sent only to an engine that
/// takes it (<see cref="ModelFileProtocol"/>). UserPresetDirectory: the user preset folder, so a slot naming a local user filament
/// preset reopens as it; sent only to an engine that declares <see cref="ProjectUserFilament.Capability"/>. Both left out of the JSON
/// when null.</summary>
public sealed record ProjectWorkerOpenInput(ProjectPipelineIdentity Identity, string InputPath,
    bool ProcessFollowsNozzle = true, bool NozzleFilamentEnabled = true, long? PublishedSceneRevision = null,bool RequireLoadProgress=false,
    string? DisplayName = null, bool AutoGenerateGradients = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SourceFile = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? UserPresetDirectory = null,
    // The U1-TCO switch values a project takes when its file does not carry them (this computer's defaults); the engine then writes
    // them into the project's configuration. Older engines ignore the field.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, string>? SwitchDefaults = null);
/// <summary>An engine whose hello declares this capability row takes the user preset folder on project-open and
/// project-filament-preset (user filament presets in a project); without it the app sends null.</summary>
public static class ProjectUserFilament
{
    public const string Capability = "project-user-filament";
}
public sealed record ProjectAuthorityRequest(Guid SessionId, Guid AuthorityId, ulong ExpectedNativeRevision);
public sealed record ProjectPlateRequest(Guid SessionId, Guid AuthorityId, ulong ExpectedNativeRevision, ulong PlateEntityId);
/// <summary>Replaces the edited global parameter layer of an authority. Overrides is the COMPLETE layer (object of native
/// serialized strings; {} removes every edit). The scene revision moves from ExpectedSceneRevision to PublishedSceneRevision.</summary>
public sealed record ProjectGlobalConfigurationInput(Guid SessionId, Guid AuthorityId, ulong ExpectedNativeRevision,
    long ExpectedSceneRevision, long PublishedSceneRevision, JsonElement Overrides);
/// <summary>project-object-config: an object's (VolumeId -1) or a part's own settings, ids from the project summary (objects[].id /
/// volumes[].id). Native PrintObject/PrintRegion whitelist; null removes a process override. "extruder" remains object 1..N,
/// part 0..N. Reply: <see cref="ProjectWorkerConfigured"/>.</summary>
public sealed record ProjectObjectConfigurationInput(Guid SessionId, Guid AuthorityId, ulong ExpectedNativeRevision,
    long ExpectedSceneRevision, long PublishedSceneRevision, ulong ObjectId, long VolumeId, JsonElement Config);
/// <summary>project-filament-preset: slot (0-based) takes filament preset Preset; KeepEdits reapplies the slot's global-layer
/// edits, else they are dropped; AutoFlush recalculates the slot's flush volumes. Reply: <see cref="ProjectWorkerConfigured"/>.</summary>
public sealed record ProjectFilamentPresetInput(Guid SessionId, Guid AuthorityId, ulong ExpectedNativeRevision,
    long ExpectedSceneRevision, long PublishedSceneRevision, int Slot, string Preset, string? UserPresetDirectory, bool KeepEdits, bool AutoFlush = true);
/// <summary>project-filament-count: Op "add" (Colour/Preset optional) or "remove" (Slot 0-based, ReplaceWith 0-based or -1).
/// Reply: <see cref="ProjectWorkerConfigured"/>.</summary>
public sealed record ProjectFilamentCountInput(Guid SessionId, Guid AuthorityId, ulong ExpectedNativeRevision,
    long ExpectedSceneRevision, long PublishedSceneRevision, string Op, string? Colour = null, string? Preset = null, int Slot = -1, int ReplaceWith = -1);
/// <summary>project-snapshot-restore-live: restores a snapshot captured from the same live authority in place (the native
/// revision still moves forward). Reply: <see cref="ProjectWorkerConfigured"/>.</summary>
public sealed record ProjectSnapshotRestoreLiveInput(Guid WorkerGeneration, Guid SessionId, Guid AuthorityId, ulong ExpectedNativeRevision,
    long ExpectedSceneRevision, long PublishedSceneRevision, Guid SnapshotId);
/// <summary>project-printer-preview: what switching to Printer would change (no state change). Reply data: the native preview
/// object (compatible, nozzleCountChange, process, filaments[], slotCount, bedTypes[]).</summary>
public sealed record ProjectPrinterPreviewInput(Guid SessionId, Guid AuthorityId, ulong ExpectedNativeRevision, string Printer);
/// <summary>project-printer-set: the printer switch on the project; Transfer re-applies the edits of replaced presets
/// (all-or-nothing). Reply: <see cref="ProjectWorkerConfigured"/>.</summary>
public sealed record ProjectPrinterInput(Guid SessionId, Guid AuthorityId, ulong ExpectedNativeRevision,
    long ExpectedSceneRevision, long PublishedSceneRevision, string Printer, bool Transfer);
/// <summary>project-process-preset: the project takes another process preset (a system preset, or a user preset of
/// UserPresetDirectory); Transfer keeps the global layer's process edits on it, else they are dropped. Reply:
/// <see cref="ProjectWorkerConfigured"/>.</summary>
public sealed record ProjectProcessPresetInput(Guid SessionId, Guid AuthorityId, ulong ExpectedNativeRevision,
    long ExpectedSceneRevision, long PublishedSceneRevision, string Process, string? UserPresetDirectory, bool Transfer);
public sealed record ProjectWorkerPlateConfiguration(ulong PlateEntityId, JsonElement Configuration);
/// <summary>project-set-configuration reply: the authority at its new revisions, its summary and every plate's effective
/// configuration (same JSON as project-summary / project-configuration).</summary>
public sealed record ProjectWorkerConfigured(Guid AuthorityId, ProjectPipelineIdentity Identity, long PublishedSceneRevision, ulong NativeRevision,
    JsonElement Summary, ProjectWorkerPlateConfiguration[] Plates,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? WorkflowReport = null);
/// <summary>Data of a failed edit reply when native applied the edit but reading the result back failed: the authority already
/// stands at these revisions, so the app reads the project again instead of keeping revisions that no longer bind.</summary>
public sealed record ProjectWorkerReadbackFailed(Guid AuthorityId, ulong NativeRevision, long PublishedSceneRevision, bool ReadbackFailed = true);
public sealed record ProjectWorkerSliceInput(Guid SessionId, Guid AuthorityId, ulong ExpectedNativeRevision,
    ulong PlateEntityId, long SceneRevision, string OutputPath, string? PreviewOutputPath = null, TcoSliceRequest? Tco = null,
    IReadOnlyList<string>? GcodeThumbnails = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DimCalApplyTable? DimensionCalibration = null);
public sealed record ProjectWorkerMeshInput(Guid SessionId, Guid AuthorityId, ulong ExpectedNativeRevision,
    ulong PlateEntityId, uint ObjectIndex, uint VolumeIndex, string OutputPath);
/// <summary>"project-paint-export": the plate's MMU painting ("orca-paint/1", plate scene indices) into OutputPath. Effective: only
/// the multi-colour channel, holding the effective paint with decal colours (display only).</summary>
public sealed record ProjectWorkerPaintInput(Guid SessionId, Guid AuthorityId, ulong ExpectedNativeRevision, ulong PlateEntityId, string OutputPath, bool Effective = false);
public sealed record ProjectWorkerPaintResult(Guid AuthorityId, ProjectPipelineIdentity Identity, long PublishedSceneRevision,
    ulong NativeRevision, ulong PlateEntityId, string OutputPath);
public sealed record ProjectWorkerSceneResult(Guid AuthorityId, ProjectPipelineIdentity Identity, long PublishedSceneRevision,
    ulong NativeRevision, ulong PlateEntityId, JsonElement Scene);
public sealed record ProjectWorkerMeshResult(Guid AuthorityId, ProjectPipelineIdentity Identity, long PublishedSceneRevision,
    ulong NativeRevision, ulong PlateEntityId, uint ObjectIndex, uint VolumeIndex, string OutputPath, int VertexCount, int TriangleCount);
/// <summary>CustomizedPresets: the project's printer and filament preset names that are not system presets (as the original's
/// validate_presets lists them); empty or absent: no prompt.</summary>
public sealed record ProjectWorkerOpened(Guid AuthorityId, ProjectPipelineIdentity Identity, long PublishedSceneRevision,
    ulong NativeRevision, JsonElement Summary, JsonElement? ImportReport = null, JsonElement? SceneValidation = null,
    IReadOnlyList<string>? CustomizedPresets = null);
public sealed record ProjectSnapshotCaptureRequest(Guid WorkerGeneration,Guid SessionId,Guid AuthorityId,
    ulong ExpectedNativeRevision,long ExpectedSceneRevision);
public sealed record ProjectSnapshotReleaseRequest(Guid WorkerGeneration,Guid SessionId,Guid AuthorityId,Guid SnapshotId,Guid CaptureRequestId=default);
public sealed record ProjectWorkerSnapshot(Guid WorkerGeneration,Guid SnapshotId,Guid AuthorityId,ProjectPipelineIdentity Identity,
    long PublishedSceneRevision,ulong CapturedNativeRevision,ulong ActivePlateId,Guid CaptureRequestId);
public sealed record ProjectSnapshotStageRequest(Guid WorkerGeneration,Guid SessionId,Guid TargetAuthorityId,
    ulong ExpectedTargetNativeRevision,long ExpectedSceneRevision,Guid SnapshotAuthorityId,Guid SnapshotId,Guid CaptureRequestId);
public sealed record ProjectSnapshotDiscardRequest(Guid StageRequestId,ProjectSnapshotStageRequest Binding);
public sealed record ProjectWorkerSnapshotStaged(Guid WorkerGeneration,Guid StageRequestId,Guid TargetAuthorityId,
    ulong ExpectedTargetNativeRevision,long ExpectedSceneRevision,Guid SnapshotAuthorityId,Guid SnapshotId,Guid CaptureRequestId,
    ProjectWorkerOpened Candidate);

public static partial class ProjectWorkerProtocol
{
    public const int MaximumAuthorities = 8;
    public const string PreviewLayoutId = "orca.preview.v1.le112.info64.header80";
    public static KernelResult ValidateOpen(ProjectWorkerOpenInput? value, Guid frameId)
    {
        if(value?.Identity is not { } id || id.SessionId==Guid.Empty || id.RequestId!=frameId || id.SceneRevision<0
            || value.PublishedSceneRevision is <0 || !ValidPath(value.InputPath) || !ValidDigest(id.SourceSha256)
            || value.DisplayName is { } name && (!ValidPath(name) || name != Path.GetFileName(name)))
            return new(ErrorCode.InvalidArgument,"Invalid project pipeline identity, digest, revision or input path.");
        return new(ErrorCode.Success);
    }
    private static readonly UTF8Encoding StrictUtf8=new(false,true);
    public static bool ValidPath(string? value)
    {
        if(string.IsNullOrWhiteSpace(value)||value.Length>32768||value.Contains('\0'))return false;
        try{StrictUtf8.GetByteCount(value);return true;}catch(EncoderFallbackException){return false;}
    }
    public static bool ValidDigest(string? value) => value is {Length:64} && value.All(char.IsAsciiHexDigit);
    public static KernelResult ValidateEngine(JsonElement identity)
    {
        try
        {
            var caps=identity.GetProperty("capabilities").EnumerateArray().Select(x=>x.GetString()).ToHashSet(StringComparer.Ordinal);
            if(!new[]{"projectFullLoad","allPlateSummary","derivePlateContext","ownedProjectAssets"}.All(caps.Contains)
                || !identity.TryGetProperty("components",out var components) || !components.TryGetProperty("project",out var project))
                return new(ErrorCode.Unsupported,"Engine does not support project read authority.");
            var preview=components.GetProperty("preview");
            var schema=project.GetProperty("schemaVersion").GetInt32();
            var mode=project.GetProperty("mode").GetString();
            var snapshots=project.GetProperty("snapshots").GetBoolean();
            bool SnapshotCompatible()=>snapshots&&caps.Contains("projectNativeSnapshots")
                &&!project.GetProperty("configurationEdits").GetBoolean()
                &&project.GetProperty("snapshotSchemaVersion").GetInt32()==1
                &&project.GetProperty("snapshotMaxPerOwner").GetInt32()==16
                &&project.GetProperty("snapshotMaxRegistered").GetInt32()==64
                &&project.GetProperty("snapshotItemChargeBytes").GetInt64()==256L*1024*1024
                &&project.GetProperty("snapshotTotalChargeBytes").GetInt64()==512L*1024*1024;
            var projectCompatible=schema switch
            {
                1=>mode=="readAuthority"&&!snapshots,
                2=>mode=="readAuthorityWithSnapshots"&&SnapshotCompatible(),
                3=>mode=="readAuthorityWithSnapshotsAndScopedFullSave"&&SnapshotCompatible()
                    &&ScopedFullSaveCompatible(identity,project),
                _=>false
            };
            if(!projectCompatible || schema!=3&&project.GetProperty("completeSave").GetBoolean()
                || preview.GetProperty("layoutId").GetString()!=PreviewLayoutId || preview.GetProperty("abiVersion").GetInt32()!=1
                || preview.GetProperty("schemaVersion").GetInt32()!=1 || preview.GetProperty("infoSize").GetInt32()!=64
                || preview.GetProperty("recordStride").GetInt32()!=112 || preview.GetProperty("fileHeaderSize").GetInt32()!=80)
                return new(ErrorCode.ProtocolMismatch,"Project/preview component schema is incompatible.");
            return new(ErrorCode.Success);
        }
        catch(Exception ex) when(ex is InvalidOperationException or KeyNotFoundException or FormatException)
        {return new(ErrorCode.ProtocolMismatch,"Invalid project component identity: "+ex.Message);}
    }
    private static bool ScopedFullSaveCompatible(JsonElement identity,JsonElement project)
    {
        // This is an additional scoped protocol shape, never an identity/package acceptance decision.
        if(!FullSaveWorkerProtocol.ValidateCapability(identity).IsSuccess)return false;
        var descriptor=project.GetProperty("fullSave");
        string[] fields=["abiVersion","schemaVersion","comparisonSchemaVersion","unknownEntryPolicyVersion","progressSize","scope"];
        var seen=new HashSet<string>(StringComparer.Ordinal);
        foreach(var property in descriptor.EnumerateObject())
            if(!fields.Contains(property.Name,StringComparer.Ordinal)||!seen.Add(property.Name))return false;
        return seen.Count==fields.Length;
    }
    public static KernelResult ValidateSnapshotEngine(JsonElement identity)
    {
        var compatible=ValidateEngine(identity);
        if(!compatible.IsSuccess)return compatible;
        try
        {
            var project=identity.GetProperty("components").GetProperty("project");
            if(project.GetProperty("schemaVersion").GetInt32()==1)
                return new(ErrorCode.Unsupported,"Engine does not support native project snapshots.");
            if(!project.TryGetProperty("snapshotBudgetPolicyVersion",out var policy)
                || policy.GetInt32()!=3
                || !project.TryGetProperty("snapshotScope",out var scope)
                || scope.GetString()!="canonicalReadonlySupportedCaches")
                return new(ErrorCode.ProtocolMismatch,"Native snapshot retention policy or supported scope is incompatible.");
            return new(ErrorCode.Success);
        }
        catch(Exception ex) when(ex is InvalidOperationException or KeyNotFoundException or FormatException)
        {return new(ErrorCode.ProtocolMismatch,"Invalid native snapshot component identity: "+ex.Message);}
    }

    public static KernelResult ValidateSnapshotCandidateEngine(JsonElement identity)
    {
        var compatible=ValidateSnapshotEngine(identity);if(!compatible.IsSuccess)return compatible;
        try
        {
            if(!identity.GetProperty("capabilities").EnumerateArray().Any(x=>x.GetString()=="projectSnapshotCandidates"))
                return new(ErrorCode.Unsupported,"Engine does not support independent snapshot candidates.");
            var project=identity.GetProperty("components").GetProperty("project");
            if(project.GetProperty("candidateReopen").GetBoolean()||project.GetProperty("candidateSchemaVersion").GetInt32()!=1
                ||project.GetProperty("candidateBudgetPolicyVersion").GetInt32()!=1
                ||project.GetProperty("candidateScope").GetString()!="canonicalReadonlySupportedCaches"
                ||project.GetProperty("candidateMaxPerSource").GetInt32()!=16
                ||project.GetProperty("candidateMaxRegistered").GetInt32()!=64
                ||project.GetProperty("candidateItemChargeBytes").GetInt64()!=256L*1024*1024
                ||project.GetProperty("candidateTotalChargeBytes").GetInt64()!=512L*1024*1024)
                return new(ErrorCode.ProtocolMismatch,"Snapshot candidate retention/schema is incompatible.");
            return new(ErrorCode.Success);
        }
        catch(Exception ex) when(ex is InvalidOperationException or KeyNotFoundException or FormatException)
        {return new(ErrorCode.ProtocolMismatch,"Invalid candidate component identity: "+ex.Message);}
    }
}
