using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Vela.Application;

namespace Vela.Desktop;

// Object selection in the Prepare view (state: EditorSession.Selection). The viewport picks and draws, the object list
// mirrors it and sends row clicks to it. Esc clears, Ctrl+A selects every object (in the list: the selected row's siblings).
public sealed partial class MainWindow
{
    private static readonly IBrush SelectedRowBrush = ShellStyles.AccentSoft;
    private bool selectionAttached;

    private void AttachSelection()
    {
        if (selectionAttached) return;
        selectionAttached = true;
        // What a click does with a tool open: MainWindow.ToolView.cs. A Ctrl click is ignored there (GLCanvas3D.cpp 6023, 6111).
        viewport.ModelPicked += (hit, add, part) =>
        {
            if (!closing && !IsPreviewMode && !PaintModeActive && (!add || MultiSelectAllowed)) QueueProcessObjectSelection(() => SelectPicked(hit, add, part || AssemblyPartPicks, leftClick: true));
        };
        viewport.EmptyClicked += () => { if (!closing && !IsPreviewMode && !EmptyClickKeepsTool) QueueProcessObjectSelection(editor.ClearSelection); };
        viewport.EmptyDoubleClicked += OnEmptyDoubleClicked;
        // Volumes a decal generated (an engraved text's negative volume, an inlay's modifier) are drawn like every other modifier-like
        // volume, as Orca draws a text volume after its tool closes. While the tool edits, its preview hides or moves them
        // (SetMeshPreview); a click on one selects its object (SelectPicked).
        viewport.HiddenVolume = null;
        editor.SelectionChanged += _ => { if (Dispatcher.UIThread.CheckAccess()) SelectionMoved(); else Dispatcher.UIThread.Post(SelectionMoved); };
    }

    // The object list follows a selection made elsewhere (Bambu Studio ObjectList::update_selections, GUI_ObjectList.cpp 5401-5625): it
    // opens the plate and the object the selected row is under and scrolls just as far as that row needs. A pick in the list itself
    // leaves the list as it is.
    private bool pickingInList, selectionToReveal;
    private (int Object, int Instance, int Volume)[] followedSelection = [];
    /// <summary>The row to scroll to once the list is built with it.</summary>
    private string? awaitedTreeRow;

    private void PickInList(Action pick)
    {
        pickingInList = true;
        try { pick(); } finally { pickingInList = false; }
    }

    private void SelectionMoved()
    {
        var items = editor.Selection.Items.Select(x => (x.ObjectIndex, x.InstanceIndex, x.VolumeIndex)).ToArray();
        // The same selection set again by an edit does not bring back a list the user scrolled on.
        if (pickingInList) { selectionToReveal = false; awaitedTreeRow = null; }
        else if (!items.SequenceEqual(followedSelection)) selectionToReveal = true;
        followedSelection = items;
        ApplySelection();
    }

    private void RevealInList(SceneSelection selection)
    {
        awaitedTreeRow = null;
        if (selection.IsEmpty) return;
        var snapshot = editor.Document.Snapshot();
        var rows = ObjectListRows(snapshot.Geometry?.Json, editor.DecalScene.Revision == snapshot.Revision ? editor.DecalScene : null);
        var ids = ObjectIds(snapshot.Geometry?.Json);
        var opened = false;
        foreach (var (o, i, v) in selection.Items.Select(x => (x.ObjectIndex, x.InstanceIndex, x.VolumeIndex)))
        {
            // An object with copies on several plates is listed on each of them: one open plate is enough.
            var plates = editor.Plates.Where(p => p.Members.Any(m => m.ObjectIndex == o && (i < 0 || m.InstanceIndex == i))).Select(p => p.Index).ToArray();
            if (plates.Length > 0 && plates.All(collapsedPlates.Contains)) opened |= collapsedPlates.Remove(plates[0]);
            var part = v >= 0 && rows.Any(r => r.ObjectIndex == o && r.VolumeIndex == v);
            var copy = v < 0 && i >= 0 && EditorSession.InstanceCount(snapshot.Geometry?.Json, o) > 1;
            if ((part || copy) && o < ids.Count) opened |= expandedObjects.Add(ids[o]);
            awaitedTreeRow = part ? $"ObjectRow_{o}_{v}" : copy ? InstanceRowName(o, i) : $"ObjectRow_{o}";
        }
        // A list of an older scene, or none (the "Global" side), is built later with what was opened here.
        if (opened && readonlyPlateObjectsMode && processObjectBody is not null && processObjectRevision == snapshot.Revision
            && !buildingObjectList && !rebuildingSidebar) BuildProcessObjectSurface(snapshot);
        else ShowAwaitedTreeRow();
    }

    /// <summary>What a click in the 3D view selects. A part a decal generated is not selected itself: a plain click on one selects its
    /// instance, a part click its object (RedirectDerivedPick).</summary>
    private void SelectPicked(Vela.Contracts.PaintHit hit, bool add, bool part, bool leftClick)
    {
        if (part && RedirectDerivedPick(hit.ObjectIndex, hit.VolumeIndex)) return;
        var volume = !part && IsDerivedPart(hit.ObjectIndex, hit.VolumeIndex) ? -1 : hit.VolumeIndex;
        editor.SelectFromView(hit.ObjectIndex, hit.InstanceIndex, volume, add, part, leftClick);
    }

    /// <summary>The selection drawn in the viewport and on the object list rows.</summary>
    internal void ApplySelection()
    {
        if (!IsPresentationActive) { workspaceSelectionDirty = true; return; }
        var selection = editor.Selection;
        viewport.SetSelection(selection.IsEmpty ? null : selection.Contains);
        var listSelection = editor.PrepareMirror(selection);
        if (selectionToReveal) { selectionToReveal = false; RevealInList(listSelection); }
        foreach (var row in workspaceRoot.GetVisualDescendants().OfType<Grid>().Where(g => g.Name is { } n
            && (n.StartsWith("ObjectRow_", StringComparison.Ordinal) || n.StartsWith(InstanceRowPrefix, StringComparison.Ordinal) || n.StartsWith(InstanceRootPrefix, StringComparison.Ordinal))))
            MarkRow(row, TreeRowSelected(listSelection, row.Name!));
        MarkLayerRows();
        foreach (var plate in workspaceRoot.GetVisualDescendants().OfType<Grid>().Where(g => g.Name?.StartsWith("ProcessPlate_", StringComparison.Ordinal) == true))
            if (int.TryParse(plate.Name!["ProcessPlate_".Length..], System.Globalization.CultureInfo.InvariantCulture, out var index)) MarkRow(plate, PlateRowSelected(index));
        if (!selection.IsEmpty) viewport.WipeTowerSelected = false;   // the tower is selected alone
        if (ActiveGizmo == GizmoKind.Rotate && editor.SceneJson is { } scene && !selection.IsEmpty && !busy) RememberRotation(scene, selection);
        RefreshGizmoAvailability();
        RefreshGizmoPanel();
        ShowObjectInfo();
        // The measure button follows the selection like the move / rotate / scale buttons, and an open measure tool takes the new
        // selection at once.
        RefreshSurfaceToolAvailability();
        RefreshMeshBooleanAvailability();
        RefreshSurgeryAvailability();
        // Every toolbar icon follows the selection (Bambu's enabling callbacks run on each render); otherwise they kept a stale state
        // until the next busy change.
        RefreshPaintAvailability();
        RefreshAdditionalModelTools();
        RefreshProcessObjectDetails();
    }

    private static void MarkRow(Grid row, bool selected)
    {
        // A row of the object list's tree takes its colours from the list's styles (hover, selection).
        if (row.Classes.Contains(ObjectTreeRowClass)) row.Classes.Set("selected", selected);
        else row.Background = selected ? SelectedRowBrush : Brushes.Transparent;
        Avalonia.Automation.AutomationProperties.SetItemStatus(row, selected ? "selected" : "");
    }

    /// <summary>An object row is not marked while its "Layers" or range row is the selected node.</summary>
    private bool TreeRowSelected(SceneSelection selection, string rowName) => RowSelected(selection, rowName, InstanceRowsShown)
        && !(ActiveLayerRow() is { } layer && rowName == "ObjectRow_" + layer.Object.ToString(System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>"ObjectRow_o" is selected when the object is selected as a whole instance (with
    /// <paramref name="instanceRowsShown"/>, an object whose instance rows are on the list marks that instance row instead);
    /// "ObjectRow_o_v" when that part is; "InstanceRow_o_i" when that instance is. The "Instances" row is never marked.</summary>
    internal static bool RowSelected(SceneSelection selection, string rowName, Func<int, bool>? instanceRowsShown = null)
    {
        if (rowName.StartsWith(InstanceRootPrefix, StringComparison.Ordinal)) return false;
        if (rowName.StartsWith(InstanceRowPrefix, StringComparison.Ordinal))
        {
            var ids = rowName[InstanceRowPrefix.Length..].Split('_');
            return ids.Length == 2 && int.TryParse(ids[0], out var io) && int.TryParse(ids[1], out var ii)
                && selection.Items.Any(x => x.ObjectIndex == io && x.InstanceIndex == ii && x.VolumeIndex < 0);
        }
        var parts = rowName["ObjectRow_".Length..].Split('_');
        if (!int.TryParse(parts[0], out var o)) return false;
        if (parts.Length == 1)
            return selection.Items.Any(x => x.ObjectIndex == o && x.VolumeIndex < 0 && (x.InstanceIndex < 0 || instanceRowsShown?.Invoke(o) != true));
        return int.TryParse(parts[1], out var v) && selection.Items.Any(x => x.ObjectIndex == o && x.VolumeIndex == v);
    }

    /// <summary>A click on an object / part row (not on its filament combo or expand button). Ctrl adds or removes the row, Shift
    /// selects the rows from the anchor to it (MainWindow.ListMultiSelect.cs).</summary>
    private void ObjectRowPressed(ObjectListRow row, PointerPressedEventArgs e)
    {
        if (IsPreviewMode || e.Source is Visual source && (source.FindAncestorOfType<ComboBox>(true) is not null || source.FindAncestorOfType<Button>(true) is not null
            || source.FindAncestorOfType<TextBox>(true) is not null)) return;
        if (!e.GetCurrentPoint(null).Properties.IsLeftButtonPressed) return;
        var clicked = row.VolumeIndex >= 0 ? new ListRow(ListRowKind.Part, row.ObjectIndex, row.VolumeIndex) : new ListRow(ListRowKind.Object, row.ObjectIndex);
        ListRowPressed(clicked, e.KeyModifiers, () =>
        {
            if (row.VolumeIndex >= 0) editor.SelectPart(row.ObjectIndex, row.VolumeIndex);
            else editor.SelectObjects([row.ObjectIndex]);
        });
    }

    private bool TryHandleSelectionKey(KeyEventArgs e)
    {
        if (IsPreviewMode || e.Source is TextBox || DialogOwner.FocusManager?.GetFocusedElement() is TextBox) return false;
        if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None) { QueueProcessObjectSelection(editor.ClearSelection); e.Handled = true; return true; }
        // Ctrl+A in the list selects the siblings of the one selected row (Bambu select_item_all_children), in the 3D view every object;
        // neither with a tool open that works on one object (GLCanvas3D.cpp 3450, GUI_ObjectList.cpp 5880).
        if (e.Key == Key.A && e.KeyModifiers == KeyModifiers.Control)
        {
            if (!MultiSelectAllowed) { e.Handled = true; return true; }
            var inList = processObjectTree?.IsKeyboardFocusWithin == true;
            QueueProcessObjectSelection(() => { if (inList) { layerRangeSelection = null; PickInList(() => editor.SelectAllListSiblings(ListedParts)); } else editor.SelectAll(); });
            e.Handled = true; return true;
        }
        return false;
    }
}
