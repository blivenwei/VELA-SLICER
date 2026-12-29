using System.Collections.Immutable;

namespace Vela.Application;

// Object selection: a click selects an instance alone, Ctrl+click toggles it, Alt+click selects a single part (Volume mode); a click on
// a volume that is no model part (negative part, modifier, support blocker or enforcer) selects that volume. The
// selection is kept in summary indices with native ids; a document change keeps what is still there and drops what is gone.
public sealed partial class EditorSession
{
    private SceneSelection selection = SceneSelection.Empty;
    private readonly object selectionGate = new();
    private long selectionRevision;   // the document revision the selection was made on: its part indices count in that scene's order

    public event Action<SceneSelection>? SelectionChanged;

    public SceneSelection Selection
    {
        get
        {
            SceneSelection current, pruned;
            lock (selectionGate)
            {
                current = selection;
                pruned = PruneLockedSelection(current, Document.Snapshot());
                selection = pruned;
            }
            if (!ReferenceEquals(current, pruned)) SelectionChanged?.Invoke(pruned);
            return pruned;
        }
    }

    private SelectionItem Item(int objectIndex, int instanceIndex, int volumeIndex) =>
        new(objectIndex, instanceIndex, volumeIndex, SceneSelection.ObjectIdOf(SelectionGeometry(Document.Snapshot())?.Json, objectIndex));

    /// <summary>The meshes the selection names: the assembly model's in the assembly view.</summary>
    private IReadOnlyList<Vela.Contracts.RenderMesh> SelectionMeshes => SelectionGeometry(Document.Snapshot())?.Meshes ?? Array.Empty<Vela.Contracts.RenderMesh>();

    /// <summary>For an edit that keeps the objects and their order (move / rotate / scale / arrange, an edit of an object's parts): a
    /// restarted engine numbers the model anew, so the selected items take the ids the same objects have now.</summary>
    private void KeepSelection(SceneGeometry before, SceneGeometry after)
    {
        lock (selectionGate)
        {
            if (selection.IsEmpty) return;
            selection = selection with { Items = selection.Items.Select(item =>
                item.ObjectId is { } id && SceneSelection.ObjectIdOf(before.Json, item.ObjectIndex) == id
                    ? item with { ObjectId = SceneSelection.ObjectIdOf(after.Json, item.ObjectIndex) } : item).ToImmutableArray() };
        }
    }

    private void SetSelection(SceneSelection next)
    {
        lock (selectionGate)
        {
            var scene = Document.Snapshot();
            (selection, selectionRevision) = (PruneLockedSelection(next, scene), scene.Revision);
        }
        SelectionChanged?.Invoke(Selection);
    }

    /// <summary>A click on the model: <paramref name="part"/> (Alt) selects the part <paramref name="volumeIndex"/>, else the instance;
    /// <paramref name="add"/> (Ctrl) adds, or removes the item when already selected. Without either, a volume that is no model part is
    /// selected alone, also when its whole object is selected already; it stays selected with others of its kind (Bambu Studio
    /// Selection::add, Selection.cpp 245-311: a GLVolume with is_modifier always selects in Volume mode).</summary>
    /// <remarks><paramref name="leftClick"/> (a left press in the 3D view) adds Bambu Studio's part rules: a plain click on a selected
    /// part keeps the parts (so a drag moves only them), on another part of the same object selects that part alone; Alt+click adds a
    /// part of the same instance or removes a selected one.</remarks>
    public void SelectFromView(int objectIndex, int instanceIndex, int volumeIndex, bool add, bool part, bool leftClick = false)
    {
        var mode = part ? SelectionMode.Volume : SelectionMode.Instance;
        var item = Item(objectIndex, instanceIndex, part ? volumeIndex : -1);
        var current = Selection;
        if (!add && !part && NoModelPart(objectIndex, volumeIndex))
        {
            if (current.Mode != SelectionMode.Volume || !current.Items.Any(x => x.ObjectIndex == objectIndex && Math.Max(0, x.InstanceIndex) == instanceIndex && x.VolumeIndex == volumeIndex)
                || !current.Items.All(x => NoModelPart(x.ObjectIndex, x.VolumeIndex))) SetSelection(new(SelectionMode.Volume, [Item(objectIndex, instanceIndex, volumeIndex)]));
            return;
        }
        if (leftClick && !add && volumeIndex >= 0)
        {
            var partItem = Item(objectIndex, instanceIndex, volumeIndex);
            var parts = current.Mode == SelectionMode.Volume && !current.IsEmpty;
            var sameInstance = parts && current.Items.All(x => x.ObjectIndex == objectIndex && Math.Max(0, x.InstanceIndex) == instanceIndex);
            var contained = parts && current.Items.Any(x => x.ObjectIndex == objectIndex && Math.Max(0, x.InstanceIndex) == instanceIndex && x.VolumeIndex == volumeIndex);
            if (!part)
            {
                if (contained) return;   // already contained, the mode is kept
                if (parts && current.Items[0].ObjectIndex == objectIndex) { SetSelection(new(SelectionMode.Volume, [partItem])); return; }
            }
            else if (sameInstance)
            {
                var kept = current.Items.RemoveAll(x => x.ObjectIndex == objectIndex && Math.Max(0, x.InstanceIndex) == instanceIndex && x.VolumeIndex == volumeIndex);
                SetSelection(contained ? (kept.IsEmpty ? SceneSelection.Empty : current with { Items = kept }) : current with { Items = current.Items.Add(partItem) });
                return;
            }
        }
        if (!add || current.Mode != mode) { SetSelection(new(mode, [item])); return; }
        var existing = current.Items.FirstOrDefault(x => x.SameTarget(item));
        var covered = current.Items.Any(x => x.ObjectIndex == objectIndex && x.InstanceIndex < 0 && x.VolumeIndex < 0);
        if (current.Items.Any(x => x.SameTarget(item)))
            SetSelection(current with { Items = current.Items.Remove(existing) });
        else if (covered && !part)
            SetSelection(current with { Items = current.Items.RemoveAll(x => x.ObjectIndex == objectIndex)
                .AddRange(InstancesOf(objectIndex).Where(i => i != instanceIndex).Select(i => Item(objectIndex, i, -1))) });
        else SetSelection(current with { Items = current.Items.Add(item) });
    }

    /// <summary>A negative part, modifier, support blocker or support enforcer: a text of one of these types too.</summary>
    private bool NoModelPart(int objectIndex, int volumeIndex) =>
        volumeIndex >= 0 && SelectionMeshes.FirstOrDefault(m => m.ObjectIndex == objectIndex && m.VolumeIndex == volumeIndex) is { IsModelPart: false };

    public void SelectObjects(IEnumerable<int> objectIndices)
    {
        // The list names prepare objects; in the assembly view they select the assembly objects made from them.
        if (AssemblySelectionActive && AssemblyModel is { } model) objectIndices = objectIndices.SelectMany(model.ObjectsFrom).ToArray();
        SetSelection(new(SelectionMode.Instance, objectIndices.Distinct().Select(o => Item(o, -1, -1)).ToImmutableArray()));
    }

    /// <summary>One part, as a click on its row in the object list selects it.</summary>
    /// <param name="copy">The instance it is selected on; null: <see cref="CopyForParts"/>.</param>
    public void SelectPart(int objectIndex, int volumeIndex, int? copy = null)
    {
        if (AssemblySelectionActive && AssemblyModel is { } model)
        {
            SetSelection(new(SelectionMode.Volume, [.. model.Parts.Where(p => p.SourceObject == objectIndex && p.SourceVolume == volumeIndex).Select(p => Item(p.Object, 0, p.Volume))]));
            return;
        }
        SetSelection(new(SelectionMode.Volume, [Item(objectIndex, copy ?? CopyForParts(objectIndex), volumeIndex)]));
    }

    /// <summary>A part's row in the object list does not say which copy of the object is meant: the one that is selected already, else the
    /// first (update_selections_on_canvas keeps the selection's instance, GUI_ObjectList.cpp 5649 and 5694).</summary>
    private int CopyForParts(int objectIndex) =>
        Selection.Items.Select(x => (x.ObjectIndex, x.InstanceIndex)).Distinct().ToArray() is [var (o, copy)] && o == objectIndex ? Math.Max(0, copy) : 0;

    /// <summary>Several parts of one object on its first copy, like Ctrl+clicks on their rows in the object list (the list keeps a part
    /// selection inside one object).</summary>
    public void SelectParts(int objectIndex, IEnumerable<int> volumeIndices)
    {
        var volumes = volumeIndices.Distinct().ToArray();
        if (AssemblySelectionActive && AssemblyModel is { } model)
        {
            SetSelection(new(SelectionMode.Volume, [.. model.Parts.Where(p => p.SourceObject == objectIndex && volumes.Contains(p.SourceVolume)).Select(p => Item(p.Object, 0, p.Volume))]));
            return;
        }
        SetSelection(new(SelectionMode.Volume, [.. volumes.Select(v => Item(objectIndex, 0, v))]));
    }

    public void SelectAll() =>
        SetSelection(new(SelectionMode.Instance, SelectionMeshes.Select(m => m.ObjectIndex).Distinct().Order().Select(o => Item(o, -1, -1)).ToImmutableArray()));

    /// <summary>Puts back a selection taken earlier (the text tool's, after a close it caused failed).</summary>
    public void RestoreSelection(SceneSelection previous) => SetSelection(previous);

    public void ClearSelection()
    {
        if (Selection.IsEmpty) return;
        SetSelection(SceneSelection.Empty);
    }

    private IEnumerable<int> InstancesOf(int objectIndex) =>
        SelectionMeshes.Where(m => m.ObjectIndex == objectIndex).Select(m => m.InstanceIndex).Distinct().Order();
}
