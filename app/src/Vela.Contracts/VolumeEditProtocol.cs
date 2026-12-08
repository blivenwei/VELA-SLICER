using System.Text.Json;
namespace Vela.Contracts;

/// <summary>Volume types, numbered as the original ModelVolumeType and the scene summary "type".</summary>
public enum VolumeType { Part = 0, NegativePart = 1, Modifier = 2, SupportBlocker = 3, SupportEnforcer = 4 }

/// <summary>Worker "project-volume-edit": the authority binding and the edit {op:"add", objectId, instanceId, type, source} or
/// {op:"type", objectId, volumeId, type} (entity ids).</summary>
public sealed record ProjectVolumeEditInput(Guid SessionId, Guid AuthorityId, ulong ExpectedNativeRevision,
    long ExpectedSceneRevision, long PublishedSceneRevision, JsonElement Edit);

/// <summary>Add a part / negative part / modifier / support blocker / support enforcer to an object, or change a volume's type.
/// Model mode "volume-edit" {op:"add", object, instance, type, source, ownedPath} or {op:"type", object, volume, type, ownedPath}
/// (scene summary indices) answers {sceneValidation, volumes (new or changed volume ids), changed}; complete projects use
/// "project-volume-edit". Source: {kind:"primitive", shape} (one of <see cref="Shapes"/>) or {kind:"files", paths} (1..
/// <see cref="MaximumPaths"/> absolute paths, one volume per file, in order). Both are accepted and cancellable.</summary>
public static class VolumeEditProtocol
{
    public const string Command = "volume-edit";
    public const string ProjectCommand = "project-volume-edit";
    public const int MaximumPaths = 64;

    /// <summary>Primitive names, in menu order.</summary>
    public static readonly IReadOnlyList<string> Shapes = ["Cube", "Cylinder", "Sphere", "Cone", "Disc", "Torus"];
}
