using System.Text.Json;
using System.Text.Json.Serialization;

namespace Vela.Contracts;

/// <summary>SourceFile: the user's own file the owned InputPath was copied from, recorded as the parts' source; sent only to an
/// engine that takes it (<see cref="ModelFileProtocol"/>), left out of the JSON when null.</summary>
public sealed record ProjectAppendInput(Guid SessionId, Guid AuthorityId, ulong ExpectedNativeRevision,
    long ExpectedSceneRevision, long PublishedSceneRevision, string InputPath, ulong PlateEntityId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SourceFile = null)
{
    /// <summary>A paste: only these instances of the clipboard snapshot are added (SliceCore reads all its plates); left out of the
    /// JSON when null (an added model file: the file's first plate).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProjectAppendMember[]? Members { get; init; }

    /// <summary>The colour mapping the user confirmed: entry i is the project filament (1-based) source filament i+1 prints with; left
    /// out of the JSON when null (no mapping: out-of-range filaments reset as before). Only sent to an engine that serves
    /// <see cref="ProjectWorkflowProtocol.FilamentUsageCommand"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int[]? FilamentMap { get; init; }
}

public sealed record ProjectAppendMember(int ObjectIndex, int InstanceIndex);

/// <summary>SliceCore "project-plate-add": an empty plate at the end of a complete project (the binding only).</summary>
public sealed record ProjectPlateAddInput(Guid SessionId, Guid AuthorityId, ulong ExpectedNativeRevision, long ExpectedSceneRevision, long PublishedSceneRevision);
/// <summary>SliceCore "project-plate-edit": <paramref name="Op"/> is "delete", "move" (<paramref name="Target"/>: the plate's new index) or
/// "lock" (<paramref name="Locked"/>). The fields an operation does not use are sent as null.</summary>
public sealed record ProjectPlateEditInput(Guid SessionId, Guid AuthorityId, ulong ExpectedNativeRevision, long ExpectedSceneRevision, long PublishedSceneRevision,
    ulong PlateEntityId, string Op, int? Target, bool? Locked);
public sealed record ProjectArrangeInput(Guid SessionId, Guid AuthorityId, ulong ExpectedNativeRevision,
    long ExpectedSceneRevision, long PublishedSceneRevision, string Scope, ulong? PlateEntityId, double Spacing,
    bool Rotation, bool MultiMaterials, bool? AlignToYAxis, bool CreatePlates);

/// <summary>Atomic complete-project operations. Binding is checked by the Worker; native receives only operation options. A
/// committed workflow report is bound to the resulting native revision, never a previous operation.</summary>
public static class ProjectWorkflowProtocol
{
    public const string AppendCommand = "project-append", ArrangeCommand = "project-arrange";
    /// <summary>SliceCore only: adds an empty plate to a complete project; its report is {operation "plate-add", revision, plateReport
    /// {plate, plateCount, plateId}}.</summary>
    public const string PlateAddCommand = "project-plate-add";
    /// <summary>SliceCore only: deletes, moves or locks a plate of a complete project; its report is {operation "plate-edit", revision,
    /// plateReport {op, plate, plateCount, plateId}}. An engine that serves it also reads the instances on no plate as plate id 0
    /// (project-scene, project-mesh, project-paint-export).</summary>
    public const string PlateEditCommand = "project-plate-edit";
    /// <summary>SliceCore "append-filament-usage": {path, members?} -> {physical, sources [{colour, type, preset}], filaments [{id,
    /// parts, faces}]}, read-only, accepted and cancellable; model mode and complete projects alike. An engine that serves it takes
    /// "filamentMap" on append-model and project-append.</summary>
    public const string FilamentUsageCommand = "append-filament-usage";
    public static readonly string[] AppendFields = ["sessionId", "authorityId", "expectedNativeRevision", "expectedSceneRevision", "publishedSceneRevision", "inputPath", "plateEntityId"];
    public static readonly string[] ArrangeFields = ["sessionId", "authorityId", "expectedNativeRevision", "expectedSceneRevision", "publishedSceneRevision", "scope", "plateEntityId", "spacing", "rotation", "multiMaterials", "alignToYAxis", "createPlates"];
    public static bool IsCommand(string command) => command is AppendCommand or ArrangeCommand or PlateAddCommand or PlateEditCommand;
    public static bool Valid(ProjectAppendInput input) => ModelCutProtocol.ValidBinding(input.SessionId, input.AuthorityId,
        input.ExpectedNativeRevision, input.ExpectedSceneRevision, input.PublishedSceneRevision)
        && ProjectWorkerProtocol.ValidPath(input.InputPath) && input.PlateEntityId != 0;
    public static bool Valid(ProjectArrangeInput input) => ModelCutProtocol.ValidBinding(input.SessionId, input.AuthorityId,
        input.ExpectedNativeRevision, input.ExpectedSceneRevision, input.PublishedSceneRevision)
        && ArrangeProtocol.ValidSpacing(input.Spacing)
        && (input.Scope == "all" && input.PlateEntityId is null || input.Scope == "plate" && input.PlateEntityId is > 0);
    public static bool ValidReport(JsonElement report, string command, ulong revision) => report.ValueKind == JsonValueKind.Object
        && report.TryGetProperty("operation", out var op) && op.ValueKind == JsonValueKind.String
        && op.GetString() == (command == AppendCommand ? "append" : command == ArrangeCommand ? "arrange" : command == PlateAddCommand ? "plate-add" : command == PlateEditCommand ? "plate-edit" : null)
        && report.TryGetProperty("revision", out var r) && r.ValueKind == JsonValueKind.Number && r.TryGetUInt64(out var value) && value == revision
        && report.TryGetProperty(command == AppendCommand ? "importReport" : command == ArrangeCommand ? "arrangeReport" : "plateReport", out var details)
        && details.ValueKind == JsonValueKind.Object;
}
