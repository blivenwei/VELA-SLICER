using Vela.Contracts;
namespace Vela.Application;

public sealed partial class SceneDocument
{
    internal void EditModelGeometry(string path, SceneGeometry geometry, ProjectPipelineIdentity identity,
        ObjectFilamentMap? filaments, PaintMap? paint, PaintMap? effectivePaint = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(identity);
        var frozen = FreezeGeometry(geometry);
        lock (sync)
        {
            EnsureEditable();
            Commit(current with { KernelInputPath = path, Geometry = frozen, InputIdentity = identity,
                ObjectFilaments = filaments, Paint = paint, EffectivePaint = effectivePaint });
        }
    }

    /// <summary>The engine moved to newer revisions and holds the scene the Document shows: the current state binds to
    /// <paramref name="restored"/> in place, no history step. <paramref name="sliceInputUnchanged"/>: the engine's commands changed
    /// nothing at all (a filament command that left every number as it was), so the slice revision does not move with the scene
    /// revision and the plate results stay current; a rollback leaves it false.</summary>
    internal void RebindRolledBackProject(ProjectReadAuthority restored, bool sliceInputUnchanged = false)
    {
        lock (sync)
        {
            if (current.ProjectAuthority is not { } old || old.AuthorityId != restored.AuthorityId
                || restored.PublishedSceneRevision <= revision) throw new InvalidOperationException("Rollback authority binding mismatch.");
            var before = current;
            current = current with { ProjectAuthority = restored };
            if (sliceInputUnchanged) assembleOnlyPublishes += restored.PublishedSceneRevision - revision;
            revision = restored.PublishedSceneRevision;
            RebindHistory(before, current);
        }
    }
}
