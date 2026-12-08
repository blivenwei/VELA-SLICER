using System.Text.Json.Nodes;
using Vela.Contracts;
namespace Vela.Application;

public sealed partial class EditorSession
{
    public const string ProjectProcessPresetCommand = "project-process-preset";

    /// <summary>The engine switches the process of a complete project (<c>project-process-preset</c>); older engines keep it read-only.</summary>
    public bool ProjectProcessSupported => SliceCoreServes(ProjectProcessPresetCommand);

    /// <summary>The project takes process preset <paramref name="process"/>; <paramref name="transfer"/> keeps the global layer's
    /// process edits on it, else they are dropped. The same name does nothing. Undo/redo restore native snapshots
    /// (<see cref="NeedsRestorePoint"/> compares print_settings_id).</summary>
    public Task<KernelResult> SetProjectProcessPresetAsync(string process, bool transfer, CancellationToken ct = default) =>
        ChangeWithRestorePointsAsync((scene, authority) =>
        {
            if (string.IsNullOrWhiteSpace(process)) return (null, null, new(ErrorCode.InvalidArgument, "A process preset name is required."));
            if (ActiveValue(authority, "print_settings_id") == process) return (null, null, new(ErrorCode.Success));
            return (ProjectProcessPresetCommand, new ProjectProcessPresetInput(SessionId, authority.AuthorityId, authority.NativeRevision,
                scene.Revision, checked(scene.Revision + 1), process, UserPresetDirectory, transfer), null);
        }, rebaseline: true, ct);

    /// <summary>True when the global layer holds a process ("print") option: switching the process then asks Transfer / Discard.
    /// Without a readable schema every layer key counts.</summary>
    public async Task<bool> ProjectProcessHasEditsAsync(CancellationToken ct = default)
    {
        var snapshot = Document.Snapshot();
        if (snapshot.ProjectAuthority is not { } authority || JsonNode.Parse(authority.GlobalOverridesJson) is not JsonObject layer || layer.Count == 0) return false;
        var schema = await GetOptionSchemaAsync(layer.Select(x => x.Key).ToArray(), ct);
        return !schema.IsSuccess || schema.Value!.Any(x => x.Preset == "print");
    }
}
