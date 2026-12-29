using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using Vela.Application;

namespace Vela.Desktop;

// The object list's multi-selection (D-UI-028), as Bambu Studio 2.9.2.62 / OrcaSlicer 2.5.2 GUI_ObjectList.cpp: Ctrl + click adds or
// removes a row, Shift + click selects every row from the anchor (the last row clicked without Shift) to the clicked one. Objects and
// instances mix, parts only with parts of one object; a click that would mix them shows Bambu's "Selection conflicts" information
// (check_last_selection, fix_multiselection_conflicts). Plate headers in a Shift range are passed over: their objects stay selected.
public sealed partial class MainWindow
{
    internal const string SelectionConflictsText = "Selection conflicts";
    internal const string ObjectConflictText = "If the first selected item is an object, the second should also be an object.";
    internal const string PartConflictText = "If the first selected item is a part, the second should be a part in the same object.";
    private ListRow? objectListAnchor;
    /// <summary>The "Selection conflicts" information last shown (tests and slicer-cli read it).</summary>
    internal string? LastSelectionConflict { get; private set; }
    internal Task? SelectionConflictOperation { get; private set; }
    internal string? TakeSelectionConflict() { var text = LastSelectionConflict; LastSelectionConflict = null; return text; }

    /// <summary>A left click on an object, part or instance row: Shift selects the range from the anchor, Ctrl toggles the row, a plain
    /// click runs <paramref name="plain"/> (the row alone). With a tool open that works on one object every click is a plain one.</summary>
    private void ListRowPressed(ListRow clicked, KeyModifiers modifiers, Action plain)
    {
        var shift = ListMultiSelectAllowed && (modifiers & KeyModifiers.Shift) != 0;
        var ctrl = ListMultiSelectAllowed && (modifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0;
        QueueProcessObjectSelection(() => PickInList(() =>
        {
            layerRangeSelection = null;
            if (shift)
            {
                var rows = VisibleListRows();
                var b = rows.FindIndex(r => r.Row == clicked);
                if (ListAnchor(rows) is { } anchor && rows.FindIndex(r => r.Row == anchor) is var a and >= 0 && b >= 0)
                {
                    var range = rows.GetRange(Math.Min(a, b), Math.Abs(a - b) + 1).Select(r => r.Row).ToList();
                    objectListAnchor = anchor;
                    ReportListPick(editor.SelectListRange(range, anchor, clicked));
                    return;
                }
            }
            if (ctrl)
            {
                var outcome = editor.ToggleListRow(clicked);
                if (outcome == ListPickOutcome.Applied) objectListAnchor = clicked;
                ReportListPick(outcome);
                return;
            }
            objectListAnchor = clicked;
            plain();
        }));
    }

    /// <summary>The anchor of a Shift range: the last row clicked without Shift while it is still selected (a plate header while its
    /// plate is the selected node), else the first selected row of the list.</summary>
    private ListRow? ListAnchor(IReadOnlyList<(ListRow Row, string Name)> rows)
    {
        var selection = editor.PrepareMirror(editor.Selection);
        bool Selected((ListRow Row, string Name) r) => r.Row.Kind == ListRowKind.Plate ? PlateRowSelected(r.Row.Object) : TreeRowSelected(selection, r.Name);
        if (objectListAnchor is { } anchor && rows.FirstOrDefault(r => r.Row == anchor) is { Name: not null } kept && Selected(kept)) return anchor;
        return rows.FirstOrDefault(r => r.Row.Kind != ListRowKind.Plate && Selected(r)) is { Name: not null } first ? first.Row : null;
    }

    /// <summary>The list's plate, object, part and instance rows in display order (collapsed rows are not built).</summary>
    internal List<(ListRow Row, string Name)> VisibleListRows()
    {
        Visual host = processObjectTree is { } tree && tree.GetVisualRoot() is not null ? tree : workspaceRoot;
        var rows = new List<(ListRow, string)>();
        foreach (var grid in host.GetVisualDescendants().OfType<Grid>())
            if (grid.Classes.Contains(ObjectTreeRowClass) && grid.Name is { } name && ParseListRow(name) is { } row && !rows.Any(r => r.Item1 == row))
                rows.Add((row, name));
        return rows;
    }

    internal static ListRow? ParseListRow(string name)
    {
        static int[]? Ids(string text) => text.Split('_') is var parts && parts.All(p => int.TryParse(p, System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out _)) ? parts.Select(p => int.Parse(p, System.Globalization.CultureInfo.InvariantCulture)).ToArray() : null;
        if (name.StartsWith("ProcessPlate_", StringComparison.Ordinal))
            return Ids(name["ProcessPlate_".Length..]) is [var plate] ? new(ListRowKind.Plate, plate) : null;
        if (name.StartsWith(InstanceRowPrefix, StringComparison.Ordinal))
            return Ids(name[InstanceRowPrefix.Length..]) is [var io, var ii] ? new(ListRowKind.Instance, io, Instance: ii) : null;
        if (name.StartsWith("ObjectRow_", StringComparison.Ordinal))
            return Ids(name["ObjectRow_".Length..]) switch
            {
                [var o] => new(ListRowKind.Object, o),
                [var o, var v] => new(ListRowKind.Part, o, v),
                _ => null,
            };
        return null;
    }

    /// <summary>The part rows the list shows for an object (Ctrl+A on a selected part).</summary>
    private IReadOnlyList<int> ListedParts(int objectIndex)
    {
        var snapshot = editor.Document.Snapshot();
        return ObjectListRows(snapshot.Geometry?.Json, editor.DecalScene.Revision == snapshot.Revision ? editor.DecalScene : null)
            .Where(r => r.ObjectIndex == objectIndex && r.VolumeIndex >= 0 && r.DecalKey is null).Select(r => r.VolumeIndex).Distinct().ToList();
    }

    /// <summary>Bambu's information on a refused or trimmed pick (show_info, "Info").</summary>
    private void ReportListPick(ListPickOutcome outcome)
    {
        if (outcome is not (ListPickOutcome.ObjectConflict or ListPickOutcome.PartConflict)) return;
        var text = LocalText.Get(SelectionConflictsText) + "\n\n" + LocalText.Get(outcome == ListPickOutcome.ObjectConflict ? ObjectConflictText : PartConflictText);
        LastSelectionConflict = text;
        // Not awaited: the open dialog must not hold the selection queue (the next click).
        if (!closing) SelectionConflictOperation = ShowMessageAsync(LocalText.Get("Info"), text);
    }
}
