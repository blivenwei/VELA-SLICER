using System.Text.Json;
namespace Vela.Contracts;

/// <summary>Worker "project-delete": the authority binding and the targets [{objectId, instanceId, volumeId}] (entity ids;
/// instanceId / volumeId 0 = all).</summary>
public sealed record ProjectDeleteInput(Guid SessionId, Guid AuthorityId, ulong ExpectedNativeRevision,
    long ExpectedSceneRevision, long PublishedSceneRevision, JsonElement Targets);

/// <summary>Delete selected objects, instances or parts. Model mode "model-delete" {targets [{object, instance, volume}] (scene
/// summary indices, -1 = all), ownedPath} writes the edited model as a geometry-only 3MF; complete projects use "project-delete".</summary>
public static class ModelDeleteProtocol
{
    public const string Command = "model-delete";
    public const string ProjectCommand = "project-delete";
    public const int MaximumTargets = 4096;
}
