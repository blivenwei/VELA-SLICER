using System.Text.Json;
namespace Vela.Contracts;

/// <summary>Worker "primitive-model": {shape, side, name, output} writes one primitive as a single-object 3MF at <c>output</c> (a
/// new absolute .3mf path); the app then adds it as a new object. Stateless, answered at once; served in model and project mode.</summary>
public static class PrimitiveModelProtocol
{
    public const string Command = "primitive-model";
}

/// <summary>Worker "project-instance-printable": the authority binding, the targets [{objectId, instanceId}] (entity ids;
/// instanceId 0 = every instance of the object) and the value.</summary>
public sealed record ProjectInstancePrintableInput(Guid SessionId, Guid AuthorityId, ulong ExpectedNativeRevision,
    long ExpectedSceneRevision, long PublishedSceneRevision, JsonElement Targets, bool Printable);

/// <summary>Set instances printable or not printable. Model mode "model-instance-printable" {targets [{object, instance}] (scene
/// summary indices, instance -1 = every instance), printable, ownedPath} answers {sceneValidation, changed}; complete projects use
/// "project-instance-printable". The scene summary marks a not printable instance with "printable": false.</summary>
public static class InstancePrintableProtocol
{
    public const string Command = "model-instance-printable";
    public const string ProjectCommand = "project-instance-printable";
    public const int MaximumTargets = 4096;
}
