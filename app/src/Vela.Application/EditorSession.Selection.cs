using System.Collections.Immutable;

namespace Vela.Application;

// Object selection: a click selects an instance alone, Ctrl+click toggles it, Alt+click selects a single part (Volume mode). The
// selection is kept in summary indices with native ids; a document change keeps what is still there and drops what is gone.
public sealed partial class EditorSession
{
    private SceneSelection selection = SceneSelection.Empty;
    private readonly object selectionGate = new();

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

    /// <summary>A move / rotate / scale / arrange keeps the objects; the edited model comes back from the engine with new native
    /// ids, so the selected items take the new ids of the same objects.</summary>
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
        lock (selectionGate) selection = PruneLockedSelection(next, Document.Snapshot());
        SelectionChanged?.Invoke(Selection);
    }

    /// <summary>A click on the model: <paramref name="part"/> (Alt) selects the part <paramref name="volumeIndex"/>, else the instance;
    /// <paramref name="add"/> (Ctrl) adds, or removes the item when already selected.</summary>
    /// <remarks><paramref name="leftClick"/> (a left press in the 3D view) adds Bambu Studio's part rules: a plain click on a selected
    /// part keeps the parts (so a drag moves only them), on another part of the same object selects that part alone; Alt+click adds a
    /// part of the same instance or removes a selected one.</remarks>
    public void SelectFromView(int objectIndex, int instanceIndex, int volumeIndex, bool add, bool part, bool leftClick = false)
    {
        var mode = part ? SelectionMode.Volume : SelectionMode.Instance;
        var item = Item(objectIndex, instanceIndex, part ? volumeIndex : -1);
        var current = Selection;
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

    public void SelectObjects(IEnumerable<int> objectIndices)
    {
        // The list names prepare objects; in the assembly view they select the assembly objects made from them.
        if (AssemblySelectionActive && AssemblyModel is { } model) objectIndices = objectIndices.SelectMany(model.ObjectsFrom).ToArray();
        SetSelection(new(SelectionMode.Instance, objectIndices.Distinct().Select(o => Item(o, -1, -1)).ToImmutableArray()));
    }

    public void SelectPart(int objectIndex, int volumeIndex)
    {
        if (AssemblySelectionActive && AssemblyModel is { } model)
        {
            SetSelection(new(SelectionMode.Volume, [.. model.Parts.Where(p => p.SourceObject == objectIndex && p.SourceVolume == volumeIndex).Select(p => Item(p.Object, 0, p.Volume))]));
            return;
        }
        SetSelection(new(SelectionMode.Volume, [Item(objectIndex, 0, volumeIndex)]));
    }

    /// <summary>Several parts of one object, like Ctrl+clicks on their rows in the object list (the list keeps a part selection inside
    /// one object).</summary>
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
