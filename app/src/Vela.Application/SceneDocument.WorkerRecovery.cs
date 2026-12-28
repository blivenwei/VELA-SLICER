namespace Vela.Application;

public sealed partial class SceneDocument
{
    internal void RebindRecoveredProject(Guid expectedContentKey, string inputPath, ProjectReadAuthority authority, SceneGeometry geometry)
    {
        var frozen = FreezeGeometry(geometry);
        lock (sync)
        {
            if (current.ProjectAuthority is null || current.ContentKey != expectedContentKey
                || authority.PublishedSceneRevision != checked(revision + 1))
                throw new InvalidOperationException("Recovered project content or revision does not match the retained document.");
            // The reopened project numbers its plates anew, in the same order.
            var plates = current.ProjectAuthority.Plates.Select(p => p.EntityId).Zip(authority.Plates.Select(p => p.EntityId)).ToDictionary(p => p.First, p => p.Second);
            current = current with { KernelInputPath = inputPath, InputIdentity = authority.Identity,
                ProjectAuthority = authority, Geometry = frozen, NativeRestorePoint = Guid.Empty,
                Towers = current.Towers with { Placed = [.. current.Towers.Placed.Where(plates.ContainsKey).Select(p => plates[p])] } };
            revision = authority.PublishedSceneRevision;
            undo.Clear();
            redo.Clear();
            // Recovery reopens an archive only when it holds every assembly edit (EditorSession.RestoreDocumentOnCurrentWorkerAsync):
            // the archive now in use is the assembly model's baseline.
            assemblyEdited = false;
        }
    }
}
