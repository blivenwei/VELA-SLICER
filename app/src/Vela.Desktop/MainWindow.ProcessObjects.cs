using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using Vela.Application;
using Vela.Contracts;

namespace Vela.Desktop;

public sealed partial class MainWindow
{
    private StackPanel? processObjectBody;
    private ContentControl? processObjectDetails;
    private ObjectParameterTarget? processParameterTarget;
    private JsonElement? objectParameterConfiguration;
    private long processObjectRevision;
    private int processObjectPlate;
    /// <summary>The tree was built without the decal list of its scene's revision (the list had not been read yet): it has no decal
    /// rows, no expand arrow for them, and lists the parts a decal generated as ordinary parts. The read that brings the list builds
    /// it again (<see cref="ReadDecalsForToolAsync"/>).</summary>
    private bool processObjectBuiltWithoutDecals;
    private bool processObjectDetailsBuilding;
    private Task? processObjectSelection;
    /// <summary>The object list's own scroll area. It stays over the rebuilds of the list, which only replace the tree in it, so the list
    /// keeps its position: a new one for each rebuild put the list back at its top after every edit.</summary>
    private readonly ScrollViewer processObjectScroll = new() { Name = "ProcessObjectScroll", Content = new Border(), MaxHeight = 280,
        HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };

    private void BuildProcessObjectSurface(SceneSnapshot snapshot)
    {
        processObjectRevision = snapshot.Revision; processObjectPlate = editor.ActivePlateIndex;
        var choices = FilamentChoices();
        var treeFocused = processObjectTree?.IsKeyboardFocusWithin == true;
        // The object list as Bambu Studio's: search box with its result list, column header, a tree of plates, objects and their
        // sub-items with the icon columns.
        var decals = editor.DecalScene.Revision == snapshot.Revision ? editor.DecalScene : null;
        processObjectBuiltWithoutDecals = decals is null;
        var rows = ObjectListRows(snapshot.Geometry?.Json, decals);
        var objectCount = rows.Where(x => x.VolumeIndex < 0 && x.DecalKey is null).Select(x => x.ObjectIndex).Distinct().Count();
        objectTreeLayout = ObjectTreeLayoutOf(snapshot, choices.Count, AnyObjectSinking(objectCount));
        var body = processObjectBody = new StackPanel { Spacing = 6, Name = "ProcessObjects" };
        var tree = processObjectTree = new StackPanel { Spacing = 0, Name = "ProcessObjectTree", Background = ShellStyles.Surface }; AttachObjectListContextMenu(tree);
        tree.Styles.Add(ObjectTreeStyles());
        AttachObjectTreeFocus(tree);
        var objectIds = ObjectIds(snapshot.Geometry?.Json);
        PruneRetained();
        var assigned = new HashSet<int>();
        buildingObjectList = true;
        try
        {
            foreach (var plate in editor.Plates)
            {
                var objects = plate.Members.Select(x => x.ObjectIndex).ToHashSet(); assigned.UnionWith(objects);
                var expanded = !collapsedPlates.Contains(plate.Index);
                tree.Children.Add(ObjectTreePlateRow(plate, expanded, objects.Count != 0));
                if (expanded) ObjectRows(tree, objects, !plate.Locked);
            }
            var outside = rows.Where(x => x.VolumeIndex < 0 && x.DecalKey is null && !assigned.Contains(x.ObjectIndex)).Select(x => x.ObjectIndex).ToHashSet();
            if (outside.Count != 0)
            {
                var header = ObjectTreeGrid("ProcessPlate_Outside", 0);
                AddAt(header, ObjectTreeText(LocalText.Get("Outside"), ShellStyles.Ink, 2), column: 1);
                tree.Children.Add(header);
                ObjectRows(tree, outside, true);
            }
        }
        finally { buildingObjectList = false; }
        void ObjectRows(Panel children, IReadOnlySet<int> objects, bool editable)
        {
            var filament = 1;
            var listed = rows.Where(x => objects.Contains(x.ObjectIndex)).ToArray();
            for (var i = 0; i < listed.Length; i++)
            {
                var row = listed[i];
                var id = row.ObjectIndex < objectIds.Count ? objectIds[row.ObjectIndex] : (ulong)row.ObjectIndex;
                if (row.DecalKey is not null)
                {
                    // The object's decals among its volumes (Bambu lists text / SVG volumes as volume rows).
                    if (expandedObjects.Contains(id)) children.Children.Add(CreateTreeDecalRow(row, choices));
                }
                else
                {
                    if (row.VolumeIndex < 0) filament = row.Selected;
                    if (row.VolumeIndex < 0 || expandedObjects.Contains(id))
                    {
                        children.Children.Add(CreateObjectRow(row, id, choices, true, filament, editable));
                        // A new text on this object that was not generated, under the object row.
                        if (row.VolumeIndex < 0) foreach (var kept in RetainedForObject(id)) children.Children.Add(CreateRetainedDecalRow(kept));
                    }
                }
                // "Layers" and the range rows after the object's volume rows, then "Instances" and the instance rows (2.4.1 keeps the instance
                // root last).
                if (expandedObjects.Contains(id) && (i + 1 == listed.Length || listed[i + 1].ObjectIndex != row.ObjectIndex))
                {
                    foreach (var layerRow in CreateLayerRows(row.ObjectIndex, choices, editable)) children.Children.Add(layerRow);
                    foreach (var instanceRow in CreateInstanceRows(row.ObjectIndex)) children.Children.Add(instanceRow);
                }
            }
        }
        var listBlock = new StackPanel { Spacing = 0, Children = { ObjectTreeSearchBox() } };
        body.Children.Add(listBlock);
        var list = new StackPanel { Name = "ProcessObjectList" };
        list.Children.Add(ObjectTreeHeader());
        (processObjectScroll.Parent as Panel)?.Children.Remove(processObjectScroll);
        ((Border)processObjectScroll.Content!).Child = tree;
        list.Children.Add(processObjectScroll);
        listBlock.Children.Add(new Border { Child = list, BorderBrush = ObjectTreeLine, BorderThickness = new Thickness(1), Background = ShellStyles.Surface });
        processObjectDetails = new ContentControl { Name = "ProcessObjectSettings" }; body.Children.Add(processObjectDetails);
        if (readonlyPlateScopeHost is not null) readonlyPlateScopeHost.Content = body;
        if (treeFocused) Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (processObjectTree == tree) tree.Focus(NavigationMethod.Pointer); });
        RefreshProcessObjectDetails(force: true);
        ShowAwaitedTreeRow();
    }

    private void ShowAwaitedTreeRow() { if (awaitedTreeRow is { } name) ShowObjectTreeRow(name); }

    /// <summary>Scrolls the object list just as far as the row <paramref name="name"/> needs to be in view, once the list is laid out. The
    /// sidebar around the list stays where it is.</summary>
    internal void ShowObjectTreeRow(string name) => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
    {
        if (processObjectTree is not { IsEffectivelyVisible: true } tree || tree.Children.FirstOrDefault(c => c.Name == name) is not { } row) return;
        if (awaitedTreeRow == name) awaitedTreeRow = null;
        var (top, shown) = (row.Bounds.Top, processObjectScroll.Offset.Y);
        var offset = Math.Min(top, Math.Max(shown, row.Bounds.Bottom - processObjectScroll.Viewport.Height));
        if (offset != shown) processObjectScroll.Offset = new Vector(processObjectScroll.Offset.X, offset);
    }, Avalonia.Threading.DispatcherPriority.Background);

    private void QueueProcessObjectSelection(Action action) => QueueProcessObjectSelection(() => { action(); return Task.CompletedTask; });
    private void QueueProcessObjectSelection(Func<Task> action)
    {
        if (processObjectSelection is { IsCompleted: false } || closing) return;
        var source = editor.Document.Snapshot();
        processObjectSelection = SelectAsync();
        async Task SelectAsync()
        {
            try
            {
                var ready = await PrepareWorkspaceNavigationAsync();
                if (!ready.IsSuccess) { ReportPresentationError(ready); return; }
                var current = editor.Document.Snapshot();
                if (closing || current.KernelInputPath != source.KernelInputPath || current.ProjectAuthority?.AuthorityId != source.ProjectAuthority?.AuthorityId) return;
                await action();
            }
            catch (Exception ex) { if (!closing) ReportPresentationError(new(ErrorCode.InternalError, ex.Message)); }
        }
    }

    private void RefreshProcessObjectDetails(bool force = false)
    {
        if (!readonlyPlateObjectsMode || processObjectDetails is null || processObjectDetailsBuilding) return;
        var scene = editor.Document.Snapshot();
        var selected = editor.Selection.Items;
        // A selected "Layers" row shows the range panel, a range row also that range's settings.
        var layerRow = ActiveLayerRow();
        var target = layerRow is { Range: >= 0 } lr ? EditorSession.RangeParameterTarget(scene, lr.Object, lr.Range)
            : layerRow is null && selected.Length == 1 ? EditorSession.ParameterTarget(scene, selected[0].ObjectIndex, selected[0].VolumeIndex) : null;
        if (!force && target == processParameterTarget && target is not null) return;
        processParameterTarget = target; objectParameterConfiguration = null;
        var content = new StackPanel { Spacing = 6 };
        processObjectDetailsBuilding = true;
        try
        {
            if (layerRow is { } layers)
            {
                content.Children.Add(new TextBlock { Text = LocalText.Get(layers.Range < 0 ? "Height ranges" : "Settings for height range"), FontWeight = FontWeight.SemiBold });
                content.Children.Add(CreateLayerRangesPanel(layers.Object, layers.Range));
                if (target is not null) AddRangeParameterTabs(content, scene, target);
            }
            else if (target is null)
            {
                if (selected.Length > 1) content.Children.Add(new TextBlock { Text = LocalText.Get("Select one object or part to edit its print settings."), TextWrapping = TextWrapping.Wrap });
                // The plate row selected shows the plate's settings here, edited in place; the dialog stays on the plate's icon in the 3D view.
                else content.Children.Add(CreatePlateSettingsPanel(editor.ActivePlateIndex));
            }
            else
            {
                using var current = JsonDocument.Parse(EditorSession.ObjectParameterConfiguration(scene, target));
                using var inherited = JsonDocument.Parse(EditorSession.ObjectParameterConfiguration(scene, target, inherited: true));
                objectParameterConfiguration = current.RootElement.Clone();
                var obj = scene.Geometry!.Json.GetProperty("objects")[target.ObjectIndex];
                var item = target.VolumeIndex < 0 ? obj : obj.GetProperty("volumes")[target.VolumeIndex];
                var name = item.TryGetProperty("name", out var label) ? label.GetString() : "";
                content.Children.Add(new TextBlock { Text = name, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeight.SemiBold });
                content.Children.Add(new TextBlock { Text = LocalText.Get("These settings apply to all instances of this object."), TextWrapping = TextWrapping.Wrap,
                    Foreground = ShellStyles.MutedInk, FontSize = ShellStyles.SmallFontSize });
                var tabs = new TabControl { Name = "ObjectParameterTabs", FontSize = ShellStyles.SidebarFontSize,
                    IsEnabled = !editor.Plates.Any(p => p.Locked && p.Members.Any(m => m.ObjectIndex == target.ObjectIndex)) };
                tabs.Classes.Add("parameter-tabs"); tabs.Classes.Add(SettingsControls.CheckScope);
                tabs.ItemsPanel = new Avalonia.Controls.Templates.FuncTemplate<Panel?>(() => new WrapPanel { ItemSpacing = 2 });
                AddLazyParameterPages(tabs, scene, inherited.RootElement, objects: true);
                content.Children.Add(tabs);
            }
            ReplaceProcessObjectDetails(content);
        }
        finally { processObjectDetailsBuilding = false; }
    }

    /// <summary>Shows new settings below the object list without moving the sidebar. The plate's settings are much shorter than an
    /// object's; when the whole sidebar then fits, its ScrollViewer has nothing left to scroll and the offset drops to zero. Bambu
    /// keeps the list in place (its sidebar does not scroll; a short page leaves blank space). Here the settings area keeps just the
    /// height that holds the sidebar where it was; the next change of the settings works it out again from the offset then.</summary>
    private void ReplaceProcessObjectDetails(Control content)
    {
        var details = processObjectDetails!;
        var scroll = sidebar.GetVisualAncestors().OfType<ScrollViewer>().FirstOrDefault();
        var keep = scroll?.Offset ?? default;
        details.MinHeight = 0;
        details.Content = content;
        if (scroll is null || keep.Y <= 0 || !scroll.IsEffectivelyVisible || !details.IsAttachedToVisualTree()) return;
        scroll.UpdateLayout();
        if (!details.IsEffectivelyVisible) return;
        // The content's own height: a content shorter than the sidebar is stretched to it, so the extent would hide the shortfall.
        var missing = keep.Y + scroll.Viewport.Height - (scroll.Content is Layoutable inner ? inner.DesiredSize.Height : double.PositiveInfinity);
        if (missing > 0) { details.MinHeight = details.Bounds.Height + missing; scroll.UpdateLayout(); }
        if (scroll.Offset != keep) scroll.Offset = keep;
    }

    // The settings page of a height range: layer_height and the part keys over the object's settings.
    private void AddRangeParameterTabs(StackPanel content, SceneSnapshot scene, ObjectParameterTarget target)
    {
        using var current = JsonDocument.Parse(EditorSession.ObjectParameterConfiguration(scene, target));
        using var inherited = JsonDocument.Parse(EditorSession.ObjectParameterConfiguration(scene, target, inherited: true));
        objectParameterConfiguration = current.RootElement.Clone();
        var tabs = new TabControl { Name = "ObjectParameterTabs", FontSize = ShellStyles.SidebarFontSize,
            IsEnabled = !editor.Plates.Any(p => p.Locked && p.Members.Any(m => m.ObjectIndex == target.ObjectIndex)) };
        tabs.Classes.Add("parameter-tabs"); tabs.Classes.Add(SettingsControls.CheckScope);
        tabs.ItemsPanel = new Avalonia.Controls.Templates.FuncTemplate<Panel?>(() => new WrapPanel { ItemSpacing = 2 });
        AddLazyParameterPages(tabs, scene, inherited.RootElement, objects: true);
        content.Children.Add(tabs);
    }

    private string ParameterConfig(string key) => objectParameterConfiguration is { } config && processParameterTarget is not null
        ? config.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : ""
        : Config(key);
}
