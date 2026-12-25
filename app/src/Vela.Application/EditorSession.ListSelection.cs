using System.Collections.Immutable;

namespace Vela.Application;

/// <summary>A row of the object list as the multi-selection sees it: a plate header (<see cref="ListRow.Object"/> holds the plate
/// index), an object, a part (volume) or an instance row. Other rows ("Layers", ranges, "Instances", decals) take no part in it.</summary>
public enum ListRowKind { Plate, Object, Part, Instance }

public readonly record struct ListRow(ListRowKind Kind, int Object, int Volume = -1, int Instance = -1);

/// <summary>How a Ctrl / Shift click on the list ended: applied, refused with Bambu's "Selection conflicts" information (the selection
/// before stays, or the range was trimmed), or ignored without a word (Ctrl on an object row while parts are selected).</summary>
public enum ListPickOutcome { Applied, ObjectConflict, PartConflict, Ignored }

// The object list's multi-selection (D-UI-028), as Bambu Studio 2.9.2.62 / OrcaSlicer 2.5.2 GUI_ObjectList.cpp check_last_selection and
// fix_multiselection_conflicts: objects and instances mix, parts only with parts of the same object, never parts with objects.
public sealed partial class EditorSession
{
    /// <summary>Ctrl + click on a list row. Nothing selected: the row alone. An object row while parts are selected is ignored (Bambu
    /// keeps the parts); a part row while objects are selected, a part of another object, or an instance row while parts are selected
    /// is refused (the selection stays; Bambu unselects the clicked row and shows "Selection conflicts").</summary>
    public ListPickOutcome ToggleListRow(ListRow row)
    {
        var current = Selection;
        if (AssemblySelectionActive)
        {
            if (row.Kind == ListRowKind.Part) SelectPart(row.Object, row.Volume); else if (row.Kind == ListRowKind.Object) ToggleObjectRow(row.Object);
            return ListPickOutcome.Applied;
        }
        var parts = !current.IsEmpty && current.Mode == SelectionMode.Volume;
        switch (row.Kind)
        {
            case ListRowKind.Object:
                if (parts) return ListPickOutcome.Ignored;
                ToggleObjectRow(row.Object);
                return ListPickOutcome.Applied;
            case ListRowKind.Instance:
                if (parts) return ListPickOutcome.PartConflict;
                SelectInstanceRow(row.Object, row.Instance, add: true);
                return ListPickOutcome.Applied;
            case ListRowKind.Part:
                if (current.IsEmpty) { SelectPart(row.Object, row.Volume); return ListPickOutcome.Applied; }
                if (!parts) return ListPickOutcome.ObjectConflict;
                if (current.Items.Any(x => x.ObjectIndex != row.Object)) return ListPickOutcome.PartConflict;
                var kept = current.Items.RemoveAll(x => x.VolumeIndex == row.Volume);
                SetSelection(kept.Length != current.Items.Length
                    ? kept.IsEmpty ? SceneSelection.Empty : current with { Items = kept }
                    : current with { Items = [.. current.Items.Add(Item(row.Object, CopyForParts(row.Object), row.Volume)).OrderBy(x => x.VolumeIndex)] });
                return ListPickOutcome.Applied;
            default:
                return ListPickOutcome.Ignored;
        }
    }

    /// <summary>Shift + click: <paramref name="range"/> is every listed row from the anchor to the clicked row in display order. The
    /// anchor decides the kind: a part anchor selects the parts of its object in the range; an object, instance or plate anchor the
    /// object rows in the range, and the instance rows whose object row is not in it (plate headers are passed over). A clicked row of
    /// the other kind reports the conflict after the range is trimmed, as Bambu with Shift held.</summary>
    public ListPickOutcome SelectListRange(IReadOnlyList<ListRow> range, ListRow anchor, ListRow clicked)
    {
        if (AssemblySelectionActive) return ListPickOutcome.Ignored;
        if (anchor.Kind == ListRowKind.Part)
        {
            var volumes = range.Where(r => r.Kind == ListRowKind.Part && r.Object == anchor.Object).Select(r => r.Volume).Distinct().Order().ToArray();
            var copy = CopyForParts(anchor.Object);
            SetSelection(new(SelectionMode.Volume, [.. volumes.Select(v => Item(anchor.Object, copy, v))]));
            return clicked.Kind == ListRowKind.Instance || clicked.Kind == ListRowKind.Part && clicked.Object != anchor.Object
                ? ListPickOutcome.PartConflict : ListPickOutcome.Applied;
        }
        var objects = range.Where(r => r.Kind == ListRowKind.Object).Select(r => r.Object).ToHashSet();
        var items = objects.Select(o => Item(o, -1, -1))
            .Concat(range.Where(r => r.Kind == ListRowKind.Instance && !objects.Contains(r.Object)).Select(r => Item(r.Object, r.Instance, -1)))
            .DistinctBy(x => (x.ObjectIndex, x.InstanceIndex)).OrderBy(x => x.ObjectIndex).ThenBy(x => x.InstanceIndex);
        SetSelection(new(SelectionMode.Instance, [.. items]));
        return clicked.Kind == ListRowKind.Part ? ListPickOutcome.ObjectConflict : ListPickOutcome.Applied;
    }

    /// <summary>Ctrl+A in the list (Bambu select_item_all_children): one part selected, every listed part of its object
    /// (<paramref name="listedParts"/>); one instance row, every instance of its object; otherwise every object.</summary>
    public void SelectAllListSiblings(Func<int, IReadOnlyList<int>> listedParts)
    {
        var current = Selection;
        if (!AssemblySelectionActive && current.Items.Length == 1 && current.Items[0] is var one)
        {
            if (current.Mode == SelectionMode.Volume && one.VolumeIndex >= 0 && listedParts(one.ObjectIndex) is { Count: > 1 } parts)
            {
                SetSelection(new(SelectionMode.Volume, [.. parts.Order().Select(v => Item(one.ObjectIndex, Math.Max(0, one.InstanceIndex), v))]));
                return;
            }
            if (current.Mode == SelectionMode.Instance && one.VolumeIndex < 0 && one.InstanceIndex >= 0
                && InstanceCount(Document.Snapshot().Geometry?.Json, one.ObjectIndex) is > 1 and var count)
            {
                SetSelection(new(SelectionMode.Instance, [.. Enumerable.Range(0, count).Select(i => Item(one.ObjectIndex, i, -1))]));
                return;
            }
        }
        SelectAll();
    }
}
