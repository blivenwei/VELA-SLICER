using Vela.Contracts;
namespace Vela.Application;

public sealed partial class SceneDocument
{
    /// <summary>A model-mode assembly edit published in place (the assembly model stays out of the prepare undo stack): the engine's
    /// owned source and scene become the confirmed scene, no history step. Leaving the view can write colours back to the prepare
    /// model (<paramref name="filaments"/>); only then does the slice revision move. False when the confirmed scene is no longer
    /// <paramref name="expectedBase"/> or something is pending.</summary>
    internal bool PublishAssemblyModel(SceneGeometry expectedBase, string path, SceneGeometry geometry, ProjectPipelineIdentity identity,
        ObjectFilamentMap? filaments, bool sliceInputChanged, Action publish)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(identity);
        var frozen = FreezeGeometry(geometry);
        lock (sync)
        {
            if (!ReferenceEquals(current.Geometry, expectedBase) || current.ProjectAuthority is not null || !current.Transforms.IsEmpty) return false;
            current = current with { KernelInputPath = path, Geometry = frozen, InputIdentity = identity, ObjectFilaments = filaments ?? current.ObjectFilaments,
                ContentKey = Guid.NewGuid(), NativeRestorePoint = Guid.Empty };
            revision = checked(revision + 1);
            if (!sliceInputChanged) assembleOnlyPublishes++;
            publish();
            return true;
        }
    }
}
