using System.Text.Json;
namespace Vela.Contracts;

/// <summary>Worker "project-mesh-boolean": the authority binding, the operation ("union" | "intersection" | "difference"), the target
/// ("part" | "object"), the part mode's object and selected instance entity ids (0 in object mode), the lists A and B (part entity ids
/// in part mode, object entity ids in object mode) and the three options of the panel.</summary>
public sealed record ProjectMeshBooleanInput(Guid SessionId, Guid AuthorityId, ulong ExpectedNativeRevision,
    long ExpectedSceneRevision, long PublishedSceneRevision, string Operation, string Target, ulong ObjectId, ulong InstanceId,
    JsonElement A, JsonElement B, bool KeepOriginal, bool EntityOnly, bool KeepPaint);

/// <summary>Mesh Boolean. Model mode "model-mesh-boolean" {operation, target, object, instance (scene summary indices; -1 in object
/// mode), a, b (part indices in part mode, object indices in object mode), keepOriginal, entityOnly, keepPaint, ownedPath} answers
/// {sceneValidation, changed}; complete projects use "project-mesh-boolean". A result object (kept originals, object mode) is
/// appended at the end of the list.</summary>
public static class MeshBooleanProtocol
{
    public const string Command = "model-mesh-boolean";
    public const string ProjectCommand = "project-mesh-boolean";
    public const int MaximumItems = 4096;
}
