using System.Text.Json;
namespace Vela.Contracts;

/// <summary>Worker "project-assembly-edit": the authority binding and the assembly edit {op, ...}.</summary>
public sealed record ProjectAssemblyEditInput(Guid SessionId, Guid AuthorityId, ulong ExpectedNativeRevision,
    long ExpectedSceneRevision, long PublishedSceneRevision, JsonElement Edit);

/// <summary>The independent assembly model: model mode "assembly-edit" {edit, ownedPath} answers {baselineReset, token}; complete
/// projects use "project-assembly-edit", whose workflowReport carries the same two values.</summary>
public static class AssemblyModelProtocol
{
    public const string Command = "assembly-edit";
    public const string ProjectCommand = "project-assembly-edit";
    public const int MaximumEntries = 4096;
    public const string UnknownSnapshot = "Unknown assembly snapshot.";
}
