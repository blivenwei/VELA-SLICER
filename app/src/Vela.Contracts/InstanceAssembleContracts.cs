using System.Text.Json;
namespace Vela.Contracts;

/// <summary>Worker "project-instances-to-objects": the authority binding, the object's entity id and the instance entity ids to move
/// out ([] = the whole object).</summary>
public sealed record ProjectInstancesToObjectsInput(Guid SessionId, Guid AuthorityId, ulong ExpectedNativeRevision,
    long ExpectedSceneRevision, long PublishedSceneRevision, ulong ObjectId, JsonElement InstanceIds);

/// <summary>Worker "project-assemble": the authority binding, the targets [{objectId, instanceId}] (entity ids; instanceId 0 = the
/// object row) in selection order and the new object's name.</summary>
public sealed record ProjectAssembleInput(Guid SessionId, Guid AuthorityId, ulong ExpectedNativeRevision,
    long ExpectedSceneRevision, long PublishedSceneRevision, JsonElement Targets, string Name);

/// <summary>Set as individual object(s). Model mode "model-instances-to-objects" {object (scene summary index), instances [index]
/// ([] = the whole object), ownedPath} answers {sceneValidation, changed}; complete projects use "project-instances-to-objects".
/// The new objects are appended at the end of the list.</summary>
public static class InstanceSplitProtocol
{
    public const string Command = "model-instances-to-objects";
    public const string ProjectCommand = "project-instances-to-objects";
    public const int MaximumInstances = 4096;
}

/// <summary>Assemble (multi-selection). Model mode "model-assemble" {targets [{object, instance}] (scene summary indices, instance
/// -1 = the object row), name, ownedPath} answers {sceneValidation, changed}; complete projects use "project-assemble". The merged
/// object is appended at the end of the list.</summary>
public static class AssembleProtocol
{
    public const string Command = "model-assemble";
    public const string ProjectCommand = "project-assemble";
    public const int MaximumTargets = 4096;
}
