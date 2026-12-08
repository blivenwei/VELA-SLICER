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

    internal void RebindRolledBackProject(ProjectReadAuthority restored)
    {
        lock (sync)
        {
            if (current.ProjectAuthority is not { } old || old.AuthorityId != restored.AuthorityId
                || restored.PublishedSceneRevision <= revision) throw new InvalidOperationException("Rollback authority binding mismatch.");
            var before = current;
            current = current with { ProjectAuthority = restored };
            revision = restored.PublishedSceneRevision;
            RebindHistory(before, current);
        }
    }
}
