using Vela.Contracts;
namespace Vela.Application;

public sealed partial class SceneDocument
{
    // The assembly model is a second model beside the prepare model, with an undo stack of its own (the view's): a prepare undo /
    // redo never takes an assembly edit back. So an assembly edit cannot be read off the content key of the current history state
    // (after an undo to the saved state that key is the saved one again). It has a mark of its own, as Bambu Studio's
    // m_assemble_project_dirty (Plater.cpp 24072-24075, read 24218-24219, cleared on save 24207): set by a real assembly edit,
    // cleared by a save or by another project, never by an undo. assemblyEdited: the same since the project was loaded (a save
    // does not clear it); the archive read at the load does not hold the assembly model any more.
    private bool assemblyUnsaved, assemblyEdited;
    private long historyMoves;

    /// <summary>A real assembly edit happened (a move, a filament, the explosion plan, the view's undo / redo to another model): the
    /// project is unsaved until it is saved, whatever the prepare history does.</summary>
    internal void MarkAssemblyUnsaved() { lock (sync) { assemblyUnsaved = true; assemblyEdited = true; } }

    internal bool AssemblyEditedSinceLoad { get { lock (sync) return assemblyEdited; } }

    /// <summary>Counts the steps that put another prepare state in place of the current one: undo, redo, a rollback to a mark, a
    /// history replay that stopped part-way. The engine keeps the assembly model and the explosion plan in its document state, so
    /// after such a step they may be those of the restored state, not the ones the user last saw (EditorSession puts its assembly
    /// snapshot back before the engine's model is used).</summary>
    internal long HistoryMoves { get { lock (sync) return historyMoves; } }

    /// <summary>A model-mode assembly edit published in place (the assembly model stays out of the prepare undo stack): the engine's
    /// owned source and scene become the confirmed scene, no history step. Leaving the view can write colours back to the prepare
    /// model (<paramref name="filaments"/>); only then does the slice revision move. <paramref name="derivedOnly"/>: the engine
    /// reported that the step changed nothing in the project (it only derived or synchronised data that the next visit builds
    /// again); the content key then stays, so the document is as saved as it was. False when the confirmed scene is no longer
    /// <paramref name="expectedBase"/> or something is pending.</summary>
    internal bool PublishAssemblyModel(SceneGeometry expectedBase, string path, SceneGeometry geometry, ProjectPipelineIdentity identity,
        ObjectFilamentMap? filaments, bool sliceInputChanged, bool derivedOnly, Action publish)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(identity);
        var frozen = FreezeGeometry(geometry);
        lock (sync)
        {
            if (!ReferenceEquals(current.Geometry, expectedBase) || current.ProjectAuthority is not null || !current.Transforms.IsEmpty) return false;
            current = current with { KernelInputPath = path, Geometry = frozen, InputIdentity = identity, ObjectFilaments = filaments ?? current.ObjectFilaments,
                ContentKey = derivedOnly ? current.ContentKey : Guid.NewGuid(), NativeRestorePoint = Guid.Empty };
            revision = checked(revision + 1);
            if (!sliceInputChanged) assembleOnlyPublishes++;
            publish();
            return true;
        }
    }
}
