using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Primitives.PopupPositioning;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using Vela.Application;
using Vela.Contracts;
using Vela.Desktop.ContextMenus;
using Vela.Rendering;

namespace Vela.Desktop;

// The right-click menus of the 3D view and the object list. The tables live in ContextMenus/ (no Avalonia); this file applies the
// selection rules, picks the menu, shows it at the pointer and runs the chosen row through the commands the toolbar and plate
// controls already use (busy card, one operation at a time).
public sealed partial class MainWindow
{
    /// <summary>What a shown menu acts on, captured when it opened.</summary>
    /// <param name="Hit">The surface under the pointer of a 3D view right click (where Add ... > Text places the new text); null from
    /// the object list.</param>
    internal sealed record ContextCall(ContextMenuKind Kind, int Plate, SceneSelection Selection, ContextTextTarget? Text, PaintHit? Hit = null);
    /// <summary>The text an "Edit text" opens: an old text part (converted, then edited in the text tool) or a standalone text decal
    /// object.</summary>
    internal sealed record ContextTextTarget(int Object, DecalTextPart? Part, bool Svg);

    private ContextMenu? openContextMenu;
    private ContextCall? openContextCall;
    internal ContextMenuKind? LastContextMenuKind { get; private set; }
    internal IReadOnlyList<ContextMenuEntry> LastContextMenuEntries { get; private set; } = [];
    internal int ContextMenuRequests { get; private set; }
    internal ContextMenu? OpenContextMenu => openContextMenu;
    internal Task? ContextMenuPending => processObjectSelection;
    internal Task? ContextMenuOperation { get; private set; }
    /// <summary>Plugin rows (place: model) for the object, part and multi-selection menus; they follow the app's rows after a
    /// separator. Their ids are run by <see cref="PluginContextCommand"/>.</summary>
    internal Func<ContextMenuKind, IReadOnlyList<ContextMenuRow>>? PluginContextItems { get; set; }
    internal Func<string, int, Task>? PluginContextCommand { get; set; }
    internal Func<IReadOnlyList<ObjectFilamentAssignment>, Task<KernelResult>>? ObjectFilamentsCommitter { get; set; }

    private void AttachContextMenus()
    {
        viewport.ModelContextRequested += request => { if (!closing) OnViewportContextRequested(request); };
    }

    /// <summary>Any model tool is open.</summary>
    internal bool AnyModelToolOpen => ActiveGizmo != GizmoKind.None || CutToolActive || PaintModeActive || SurfaceToolActive || AssemblyToolActive
        || DecalToolOpen || TextToolOpen || layerHeightPanel?.IsVisible == true || geometryFlyout is not null || simplifyOpen || booleanOpen || arrangePopup?.IsOpen == true;

    /// <summary>A right click must not change the selection or show a menu.</summary>
    private bool ContextMenuBlocked => closing || busy || IsPreviewMode || AnyModelToolOpen;

    /// <summary>Why a right click shows no menu now (<see cref="ContextMenuBlocked"/>): reason and, with a tool open, the tool; null
    /// when it is not blocked. For the command line's ui.context.</summary>
    internal (string Reason, string? Tool)? ContextMenuBlockedReason
    {
        get
        {
            if (closing) return ("closing", null);
            if (busy) return ("busy", null);
            if (IsPreviewMode) return ("preview", null);
            string? tool = ActiveGizmo != GizmoKind.None ? ActiveGizmo.ToString().ToLowerInvariant() : CliOpenToolBesidesTransform;
            return tool is null ? null : ("tool_open", tool);
        }
    }

    /// <summary>The open model tool other than the Move / Rotate / Scale panel, by the name <see cref="ContextMenuBlockedReason"/> gives
    /// it; null when none. The command line's object.part_add is refused by these: object.move / rotate / scale leave their panel open
    /// like the user does, and that panel follows the selection, so it does not keep a part from being added.</summary>
    internal string? CliOpenToolBesidesTransform =>
        CutToolActive ? (StretchToolActive ? "stretch" : "cut") : PaintModeActive ? "paint" : SurfaceToolActive ? "surface:" + surfaceTool.ToString().ToLowerInvariant()
        : AssemblyToolActive ? "assemble" : DecalToolOpen ? "decal" : TextToolOpen ? "text" : layerHeightPanel?.IsVisible == true ? "layer_height"
        : geometryFlyout is not null ? "geometry" : simplifyOpen ? "simplify" : booleanOpen ? "mesh_boolean" : arrangePopup?.IsOpen == true ? "arrange" : null;

    // ---- the 3D view ----

    internal void OnViewportContextRequested(ViewportContextRequest request)
    {
        ContextMenuRequests++;
        LastContextMenuKind = null; LastContextMenuEntries = [];
        if (ContextMenuBlocked || request.Target == ViewportContextTarget.WipeTower) return;   // no menu for the wipe tower
        QueueProcessObjectSelection(() => ShowViewContextMenu(request));
    }

    private async Task ShowViewContextMenu(ViewportContextRequest request)
    {
        if (ContextMenuBlocked) return;
        var hit = ContextHitTarget.Empty;
        int? plate = null;
        if (request is { Target: ViewportContextTarget.Model, Model: { } model })
        {
            hit = ContextHitTarget.Model;
            // a volume already selected keeps the selection, another one is selected alone (Alt at the press: the part); one that is no
            // model part is selected although its whole object is
            var derived = IsDerivedPart(model.ObjectIndex, model.VolumeIndex);
            if (!SelectionCovers(editor.Selection, model.ObjectIndex, model.InstanceIndex, model.VolumeIndex)
                || !request.Alt && !derived && !ModelPartAt(model.ObjectIndex, model.VolumeIndex))
                SelectPicked(model, add: false, part: request.Alt, leftClick: false);
        }
        else
        {
            plate = request.Plate ?? PlateAt(request.BedPoint);
            // On a plate: that plate is selected and, nothing being under the cursor, the selection cleared; on nothing: the selection cleared.
            editor.ClearSelection();
            if (plate is { } p)
            {
                hit = ContextHitTarget.Plate;
                if (p != editor.ActivePlateIndex && editor.Plates.Count > 1) await SelectPlate(p);
                if (ContextMenuBlocked) return;
            }
        }
        var kind = ContextMenuChooser.ForView(hit, CurrentContextSelection());
        if (kind is { } chosen) ShowContextMenu(chosen, viewport, request.Position, plate ?? editor.ActivePlateIndex, request.Model);
    }

    private bool ModelPartAt(int objectIndex, int volumeIndex) =>
        viewport.SceneMeshes.FirstOrDefault(m => m.ObjectIndex == objectIndex && m.VolumeIndex == volumeIndex) is not { IsModelPart: false };

    internal static bool SelectionCovers(SceneSelection selection, int objectIndex, int instanceIndex, int volumeIndex) =>
        selection.Items.Any(x => x.ObjectIndex == objectIndex && (x.InstanceIndex < 0 || x.InstanceIndex == instanceIndex)
            && (x.VolumeIndex < 0 || x.VolumeIndex == volumeIndex));

    private int? PlateAt(System.Numerics.Vector2? point)
    {
        if (point is not { } p || viewport.BedBounds is not { } active) return null;
        var plates = editor.Plates;
        if (plates.Count == 0)
            return p.X >= active.Minimum.X && p.X <= active.Maximum.X && p.Y >= active.Minimum.Y && p.Y <= active.Maximum.Y ? 0 : null;
        var current = plates[Math.Clamp(editor.ActivePlateIndex, 0, plates.Count - 1)];
        float minX = active.Minimum.X - (float)current.OriginX, minY = active.Minimum.Y - (float)current.OriginY;
        float maxX = active.Maximum.X - (float)current.OriginX, maxY = active.Maximum.Y - (float)current.OriginY;
        foreach (var plate in plates)
            if (p.X >= minX + plate.OriginX && p.X <= maxX + plate.OriginX && p.Y >= minY + plate.OriginY && p.Y <= maxY + plate.OriginY)
                return plate.Index;
        return null;
    }

    // ---- the object list ----

    /// <summary>Right clicks on the object list: the row is selected unless already selected (the native list's right click), then the
    /// menu is picked.</summary>
    private void AttachObjectListContextMenu(Control list)
    {
        list.AddHandler(PointerReleasedEvent, (_, e) =>
        {
            if (e.InitialPressMouseButton != MouseButton.Right || e.Handled) return;
            e.Handled = true;
            OnObjectListContextRequested(ListRowAt(e.Source as Visual), list, e.GetPosition(list));
        }, RoutingStrategies.Bubble);
    }

    internal static (ContextListRow Row, int Plate, int Object, int Volume) ListRowAt(Visual? source)
    {
        for (var visual = source; visual is not null; visual = visual.GetVisualParent())
        {
            if (visual is not Control { Name: { } name }) continue;
            if (name.StartsWith("DecalRow_", StringComparison.Ordinal) || name.StartsWith("DecalRetainedRow_", StringComparison.Ordinal)) return (ContextListRow.Decal, -1, -1, -1);
            if (name.StartsWith("LayerRow_", StringComparison.Ordinal)) return (ContextListRow.Layer, -1, -1, -1);
            if (name.StartsWith(InstanceRootPrefix, StringComparison.Ordinal)) return (ContextListRow.InstanceRoot, -1, -1, -1);
            // an instance row, its instance index in the last slot
            if (name.StartsWith(InstanceRowPrefix, StringComparison.Ordinal))
            {
                var ids = name[InstanceRowPrefix.Length..].Split('_');
                if (ids.Length == 2 && int.TryParse(ids[0], CultureInfo.InvariantCulture, out var io) && int.TryParse(ids[1], CultureInfo.InvariantCulture, out var ii))
                    return (ContextListRow.Instance, -1, io, ii);
                break;
            }
            if (name.StartsWith("ProcessPlate_", StringComparison.Ordinal) && int.TryParse(name["ProcessPlate_".Length..], CultureInfo.InvariantCulture, out var plate))
                return (ContextListRow.Plate, plate, -1, -1);
            if (name.StartsWith("ObjectRow_", StringComparison.Ordinal))
            {
                var parts = name["ObjectRow_".Length..].Split('_');
                if (!int.TryParse(parts[0], CultureInfo.InvariantCulture, out var o)) break;
                if (parts.Length == 1) return (ContextListRow.Object, -1, o, -1);
                if (int.TryParse(parts[1], CultureInfo.InvariantCulture, out var v)) return (ContextListRow.Part, -1, o, v);
                break;
            }
        }
        return (ContextListRow.Blank, -1, -1, -1);
    }

    internal void OnObjectListContextRequested((ContextListRow Row, int Plate, int Object, int Volume) row, Control target, Point position)
    {
        ContextMenuRequests++;
        LastContextMenuKind = null; LastContextMenuEntries = [];
        if (ContextMenuBlocked || row.Row is ContextListRow.Decal or ContextListRow.Layer or ContextListRow.InstanceRoot) return;
        QueueProcessObjectSelection(async () =>
        {
            if (ContextMenuBlocked) return;
            var plate = editor.ActivePlateIndex;
            switch (row.Row)
            {
                case ContextListRow.Object:
                    if (!editor.Selection.Items.Any(x => x.ObjectIndex == row.Object && x.InstanceIndex < 0 && x.VolumeIndex < 0)) editor.SelectObjects([row.Object]);
                    break;
                case ContextListRow.Part:
                    if (!editor.Selection.Items.Any(x => x.ObjectIndex == row.Object && x.VolumeIndex == row.Volume)) editor.SelectPart(row.Object, row.Volume);
                    break;
                case ContextListRow.Instance:   // row.Volume carries the instance index
                    if (!editor.Selection.Items.Any(x => x.ObjectIndex == row.Object && x.InstanceIndex == row.Volume && x.VolumeIndex < 0))
                        editor.SelectInstanceRow(row.Object, row.Volume, add: false);
                    break;
                case ContextListRow.Plate:
                    plate = row.Plate;
                    if (plate != editor.ActivePlateIndex && editor.Plates.Count > 1) await SelectPlate(plate);
                    if (IsPreviewMode) await LookAtPickedPlate(plate);
                    editor.ClearSelection();
                    if (ContextMenuBlocked) return;
                    break;
            }
            if (ContextMenuChooser.ForList(row.Row, CurrentContextSelection(), IsPreviewMode) is { } kind) ShowContextMenu(kind, target, position, plate);
        });
    }

    // ---- the menu ----

    private ContextSelection CurrentContextSelection() => ContextSelection.Of(editor.Selection, (o, v) =>
        TextPartAt(o, v) is { } part ? (string.Equals(part.Kind, "svg", StringComparison.OrdinalIgnoreCase) ? SelectedVolumeKind.Svg : SelectedVolumeKind.Text) : SelectedVolumeKind.Part);

    private DecalTextPart? TextPartAt(int objectIndex, int volumeIndex) =>
        VolumeId(editor.SceneJson, objectIndex, volumeIndex) is { } id ? editor.DecalScene.TextParts.GetValueOrDefault(objectIndex)?.FirstOrDefault(t => t.Part == id) : null;

    /// <summary>A selected old text part, an object whose only part is one, or a standalone text decal object.</summary>
    private ContextTextTarget? TextTarget(SceneSelection selection)
    {
        if (selection.Items is not [var item]) return null;
        if (item.VolumeIndex >= 0) return TextPartAt(item.ObjectIndex, item.VolumeIndex) is { } part ? new(item.ObjectIndex, part, IsSvgPart(part)) : null;
        var volumes = VolumeCount(item.ObjectIndex);
        if (volumes == 1 && TextPartAt(item.ObjectIndex, 0) is { } only) return new(item.ObjectIndex, only, IsSvgPart(only));
        if (editor.DecalScene.Object(item.ObjectIndex) is { Decals: [{ Projection: null } decal] }) return new(item.ObjectIndex, null, decal.IsSvg);
        return null;
        static bool IsSvgPart(DecalTextPart part) => string.Equals(part.Kind, "svg", StringComparison.OrdinalIgnoreCase);
    }

    private int VolumeCount(int objectIndex) =>
        editor.SceneJson is { } scene && scene.TryGetProperty("objects", out var objects) && objectIndex >= 0 && objectIndex < objects.GetArrayLength()
        && objects[objectIndex].TryGetProperty("volumes", out var volumes) ? volumes.GetArrayLength() : 0;

    private int VolumeType(int objectIndex, int volumeIndex) =>
        editor.SceneJson is { } scene && scene.TryGetProperty("objects", out var objects) && objectIndex >= 0 && objectIndex < objects.GetArrayLength()
        && objects[objectIndex].TryGetProperty("volumes", out var volumes) && volumeIndex >= 0 && volumeIndex < volumes.GetArrayLength()
        && volumes[volumeIndex].TryGetProperty("type", out var type) && type.TryGetInt32(out var kind) ? kind : 0;

    /// <summary>The state the rows read. Each row is enabled when the original enables it AND the app's command can run it now (busy,
    /// complete project, plate lock...).</summary>
    internal ContextMenuFacts ContextFacts(int plateIndex, ContextMenuKind? kind = null)
    {
        var selection = editor.Selection;
        var text = TextTarget(selection);
        var filaments = ContextFilamentChoices();
        var single = selection.Items is [{ VolumeIndex: >= 0 } part] ? VolumeType(part.ObjectIndex, part.VolumeIndex) : 0;
        var snapshot = editor.Document.Snapshot();
        var plates = editor.Plates;
        var plate = plateIndex >= 0 && plateIndex < plates.Count ? plates[plateIndex] : null;
        var (center, drop) = CenterDropEnabled();
        var objectPanel = ObjectParametersAvailable;
        return InstanceAssembleFacts(UnitCutFacts(MenuMiscFacts(new ContextMenuFacts
        {
            SelectionCount = selection.Items.Length,
            CanAddModel = !busy && !closing && !editor.IsSlicing,
            CanSimplify = SimplifyReason() is null,
            CanMeshBoolean = booleanOpen || MeshBooleanReason() is null,
            CanSplitToObjects = GeometryToolReason("splitObjects") is null,
            CanSplitToParts = GeometryToolReason("splitParts") is null,
            CanMirror = SurgerySelectionReason(false) is null && !CutToolActive,
            LocalStretchShown = StretchMenuShown,
            CanLocalStretch = StretchMenuEnabled,
            CanDelete = !busy && !closing && editor.CanDeleteSelection,
            CanCenter = center,
            CanDrop = drop,
            CanClone = CloneAvailable,
            CanFillBed = FillBedAvailable,
            CanEditProcessSettings = objectPanel && !selection.IsEmpty,
            CanEditParameterTable = objectPanel && selection.Items.Length == 1,
            // is_instance_or_object_selected for the add submenus, any selection for Change type, and the volume command can run now; Text: the
            // text tool can open on that object.
            CanAddVolume = editor.VolumeAddTarget is not null && ModelEditAvailable(),
            CanAddText = editor.VolumeAddTarget is not null && (UseOldTextTool ? DecalToolReason() : TextToolReason()) is null,
            CanPaintText = FilamentChoices().Count > 1,
            CanChangeType = !selection.IsEmpty && ModelEditAvailable() && editor.VolumeEditServed,
            CanAddHeightRange = editor.LayerRangeTarget is not null && ModelEditAvailable(),
            CanDeletePlateObjects = !busy && !closing && editor.DeleteServed && snapshot.Geometry is not null,
            // the text tool: a text part (text-list); the old tool: its decal / old text part rows
            SelectionIsText = UseOldTextTool ? text is { Svg: false } && editor.DecalToolServed(snapshot.ProjectAuthority is not null) : editor.SelectedTextPart() is not null,
            SelectionIsSvg = UseOldTextTool && text is { Svg: true },
            // more than one filament, a selection, a single volume only when it is a part or a modifier
            FilamentMenuShown = filaments.Count > 2 && !selection.IsEmpty && single is 0 or 2,
            CanChangeFilament = !busy && !closing && (snapshot.ProjectAuthority is null || ParameterReadOnlyReason(snapshot) is null),
            CanExportStl = !busy && !closing && editor.CanExportStl(multi: false),
            CanExportStls = !busy && !closing && editor.CanExportStl(multi: true),
            CanReloadFromDisk = !busy && !closing && editor.CanReloadFromDisk,
            CanReplaceWithStl = !busy && !closing && editor.CanReplaceWithStl,
            CanReloadAll = !busy && !closing && editor.ReloadServed && !editor.IsSlicing,
            // Fix model: enabled by a selection when the repair can run.
            FixModelShown = EditorSession.RepairShown,
            CanFixModel = !busy && !closing && editor.CanRepair,
            Filaments = filaments,
            Plate = plateIndex,
            PlateHasObjects = plate?.Members.Count > 0,
            PlateLocked = plate?.Locked == true,
            CanArrangePlate = plate is { Locked: false } && PlateArrangeAvailable,
            CanOrientPlate = plate is { Locked: false } && PlateEditingAvailable,
            CanDeletePlate = plate is not null && plates.Count > 1 && PlateEditingAvailable,
            CanEditPlate = plate is not null && PlateEditingAvailable,
        }, kind)));
    }

    /// <summary>Default, the filaments by slot (the preset name, else "Filament %d"), then "Mixed Filament %d" numbered by position.</summary>
    private IReadOnlyList<FilamentMenuChoice> ContextFilamentChoices()
    {
        var names = Config("filament_settings_id").Split(';', StringSplitOptions.TrimEntries).Select(x => x.Trim('"')).ToArray();
        var physical = Config("filament_colour").Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length;
        var choices = new List<FilamentMenuChoice> { new(0, LocalText.Get("Default"), null) };
        var position = 0;
        foreach (var choice in FilamentChoices())
        {
            position++;
            var label = choice.Index <= physical
                ? choice.Index <= names.Length && names[choice.Index - 1] is { Length: > 0 } preset ? preset
                    : LocalText.Get("Filament %d").Replace("%d", choice.Index.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
                : LocalText.Get("Mixed Filament %d").Replace("%d", position.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
            choices.Add(new(choice.Index, label, choice.Color.ToUInt32()));
        }
        return choices;
    }

    private void ShowContextMenu(ContextMenuKind kind, Control target, Point position, int plate, PaintHit? hit = null)
    {
        var facts = ContextFacts(plate, kind);
        var entries = ContextMenuBuilder.Build(kind, facts, pluginItems: PluginContextItems?.Invoke(kind));
        LastContextMenuKind = kind; LastContextMenuEntries = entries;
        openContextMenu?.Close();
        if (entries.Count == 0) return;
        var call = new ContextCall(kind, plate, editor.Selection, TextTarget(editor.Selection), hit);
        var menu = new ContextMenu
        {
            Name = "ModelContextMenu",
            Placement = PlacementMode.AnchorAndGravity, PlacementAnchor = PopupAnchor.TopLeft, PlacementGravity = PopupGravity.BottomRight,
            PlacementRect = new Rect(position, new Size(1, 1)),
        };
        menu.ItemsSource = entries.Select(entry => ContextMenuItem(entry, call)).ToArray();
        menu.Closed += (_, _) => { if (ReferenceEquals(openContextMenu, menu)) { openContextMenu = null; openContextCall = null; } };
        openContextMenu = menu; openContextCall = call;
        Vela.Application.Diagnostics.AppLog.Info("context-menu", kind + ": " + string.Join(", ", entries.Select(e => e.Id)));
        menu.Open(target);
    }

    private object ContextMenuItem(ContextMenuEntry entry, ContextCall call)
    {
        if (entry.IsSeparator) return new Separator();
        var item = new MenuItem
        {
            Name = "ContextMenu_" + entry.Id + (ContextMenuTables.IdTakesArgument(entry.Id) ? "_" + entry.Argument.ToString(CultureInfo.InvariantCulture) : ""),
            Header = entry.Verbatim ? entry.Label : LocalText.Get(entry.Label),
            IsEnabled = entry.Enabled,
        };
        if (entry.Shortcut is { } shortcut)
            try { item.InputGesture = KeyGesture.Parse(shortcut == "Del" ? "Delete" : shortcut); } catch (ArgumentException) { }
        if (entry.Checked is { } isChecked) { item.ToggleType = MenuItemToggleType.CheckBox; item.IsChecked = isChecked; }
        if (entry.Color is { } color)
            item.Icon = new Border { Width = 14, Height = 14, CornerRadius = new CornerRadius(3), Background = new SolidColorBrush(Color.FromUInt32(color)),
                BorderBrush = ThemePalette.Brush("#9A9A9A"), BorderThickness = new Thickness(1) };
        if (entry.Children.Count > 0) item.ItemsSource = entry.Children.Select(child => ContextMenuItem(child, call)).ToArray();
        else item.Click += (_, _) => { openContextMenu?.Close(); ContextMenuOperation = RunContextCommand(entry.Id, entry.Argument, call); };
        return item;
    }

    /// <summary>Runs a menu row through the command the toolbar / plate controls / object list use. A row whose id is not handled here
    /// must stay unimplemented in ContextMenuTables.</summary>
    internal Task RunContextCommand(string id, int argument, ContextCall call)
    {
        if (closing) return Task.CompletedTask;
        Vela.Application.Diagnostics.AppLog.Info("context-menu", "run " + id + (argument != 0 ? " " + argument.ToString(CultureInfo.InvariantCulture) : ""));
        var plate = call.Plate;
        switch (id)
        {
            case ContextMenuTables.AddModels:
                if (CloseOtherModelTools(retry: () => InputOperation = AddModel())) return InputOperation = AddModel();
                return Task.CompletedTask;
            case ContextMenuTables.SplitToObjects: OpenGeometryTool("splitObjects", "Split to objects", GeometryAnchor("splitObjects")); return ModelEditOperation ?? Task.CompletedTask;
            case ContextMenuTables.SplitToParts: OpenGeometryTool("splitParts", "Split to parts", GeometryAnchor("splitParts")); return ModelEditOperation ?? Task.CompletedTask;
            case ContextMenuTables.Simplify: OpenSimplify(); return Task.CompletedTask;
            case ContextMenuTables.MeshBoolean: if (!booleanOpen) ToggleMeshBoolean(); return Task.CompletedTask;
            case ContextMenuTables.MirrorX or ContextMenuTables.MirrorY or ContextMenuTables.MirrorZ:
                if (CloseOtherModelTools(retry: () => ModelEditOperation = MirrorModelAsync(argument))) return ModelEditOperation = MirrorModelAsync(argument);
                return Task.CompletedTask;
            case ContextMenuTables.FilamentChoice: return ObjectFilamentOperation = SetSelectionFilamentAsync(call.Selection, argument);
            case ContextMenuTables.EditText when !UseOldTextTool:
                return OpenTextToolAsync();
            case ContextMenuTables.EditText:
                if (call.Text is { Part: { } part } text) return ModelEditOperation = ConvertTextPartAsync(text.Object, part);
                if (call.Text is { Part: null }) { editor.SelectObjects([call.Text.Object]); OpenDecalTool(); }
                return Task.CompletedTask;
            case ContextMenuTables.Arrange: return PreparePlateOperation = RunArrangeAsync(ArrangeScope.Plate, plate);
            case ContextMenuTables.AutoRotate: return PreparePlateOperation = RunPlateEditAsync(() => editor.OrientPlateAsync(plate), "Auto-orienting...");
            case ContextMenuTables.DeletePlate: return PreparePlateOperation = RunPlateEditAsync(() => editor.DeletePlateAsync(plate), reorder: (plate, null));
            case ContextMenuTables.LockPlate:
                if (plate < 0 || plate >= editor.Plates.Count) return Task.CompletedTask;
                var locked = editor.Plates[plate].Locked;
                return PreparePlateOperation = RunPlateEditAsync(() => editor.LockPlateAsync(plate, !locked));
            case ContextMenuTables.EditPlateName: return PreparePlateOperation = RenamePlateAsync(plate);
            case ContextMenuTables.Delete: return ModelEditOperation = DeleteSelectionAsync();
            case ContextMenuTables.Center: return ModelEditOperation = CenterOrDropSelectionAsync(center: true);
            case ContextMenuTables.Drop: return ModelEditOperation = CenterOrDropSelectionAsync(center: false);
            case ContextMenuTables.Clone: return ModelEditOperation = CloneSelectionAsync();
            case ContextMenuTables.FillBed: return ModelEditOperation = FillBedAsync();
            case ContextMenuTables.SelectAll: SelectPlateObjects(plate); return ContextMenuPending ?? Task.CompletedTask;
            case ContextMenuTables.EditProcessSettings or ContextMenuTables.EditInParameterTable: return OpenObjectParametersAsync();
            case ContextMenuTables.AddVolumeLoad: return ModelEditOperation = LoadVolumesAsync(argument);
            case ContextMenuTables.AddVolumeText when argument == ContextMenuTables.NewObject: return AddStandaloneText();
            case ContextMenuTables.AddVolumeText: return AddTextVolume(argument, call);
            case ContextMenuTables.ChangeType: return ModelEditOperation = ChangeVolumeTypeAsync(call.Selection);
            case ContextMenuTables.HeightRangeModifier: return ModelEditOperation = AddHeightRangeModifierAsync();
            case var shape when ContextMenuTables.AddVolumeShapes.TryGetValue(shape, out var name) && argument == ContextMenuTables.NewObject:
                return ModelEditOperation = AddPrimitiveObjectAsync(name);
            case var shape when ContextMenuTables.AddVolumeShapes.TryGetValue(shape, out var name): return ModelEditOperation = AddPrimitiveVolumeAsync(argument, name);
            case ContextMenuTables.AddHandyModel: return InputOperation = AddHandyModelAsync(argument);
            case ContextMenuTables.Printable: return ModelEditOperation = SetPrintableFromMenuAsync(call);
            case ContextMenuTables.FlushIntoInfill or ContextMenuTables.FlushIntoObjects or ContextMenuTables.FlushIntoSupport:
                return ParameterOperation = SetFlushOptionAsync(id, call);
            case ContextMenuTables.ShowLabels: ToggleObjectLabels(); return Task.CompletedTask;
            case ContextMenuTables.DeleteAll: return PreparePlateOperation = RunContextSceneEditAsync(DeletingText, () => editor.DeletePlateObjectsAsync(plate), SceneOperation.Delete);
            case ContextMenuTables.ExportAsOneStl: return ModelFileOperation = ExportStlFromMenuAsync(each: false);
            case ContextMenuTables.ExportAsStls: return ModelFileOperation = ExportStlFromMenuAsync(each: true);
            case ContextMenuTables.ReplaceWithStl: return ModelFileOperation = ReplaceWithStlFromMenuAsync();
            case ContextMenuTables.ReloadFromDisk: return ModelFileOperation = ReloadFromMenuAsync(all: false);
            case ContextMenuTables.ReloadAll: return ModelFileOperation = ReloadFromMenuAsync(all: true);
            case ContextMenuTables.FixModel: return ModelFileOperation = RepairFromMenuAsync();
            case ContextMenuTables.ConvertFromInches: return ModelEditOperation = ConvertUnitsFromMenuAsync(UnitConversion.FromInches);
            case ContextMenuTables.RestoreToInches: return ModelEditOperation = ConvertUnitsFromMenuAsync(UnitConversion.ToInches);
            case ContextMenuTables.ConvertFromMeters: return ModelEditOperation = ConvertUnitsFromMenuAsync(UnitConversion.FromMeters);
            case ContextMenuTables.RestoreToMeters: return ModelEditOperation = ConvertUnitsFromMenuAsync(UnitConversion.ToMeters);
            case ContextMenuTables.InvalidateCutInfo: return ModelEditOperation = InvalidateCutFromMenuAsync();
            // opens the local stretch panel (the edit runs from its Apply)
            case ContextMenuTables.LocalStretch: return OpenStretchFromMenuAsync();
            case ContextMenuTables.SetAsIndividualObject: return ModelEditOperation = SplitInstancesFromMenuAsync();
            case ContextMenuTables.Assemble: return ModelEditOperation = AssembleFromMenuAsync();
            default: return PluginContextCommand?.Invoke(id, argument) ?? Task.CompletedTask;
        }
    }

    /// <summary>A scene edit started from a menu row that has no window wrapper (busy card, one operation at a time).</summary>
    private async Task RunContextSceneEditAsync(string card, Func<Task<KernelResult>> edit, SceneOperation operation)
    {
        if (busy || closing || !(await PrepareWorkspaceNavigationAsync()).IsSuccess || busy || closing) return;
        busy = true; UpdateAvailability();
        KernelResult result;
        try { result = await SceneWorkAsync(card, edit); }
        catch (Exception ex) { result = new(ErrorCode.InternalError, ex.Message); }
        finally { busy = false; }
        if (closing) return;
        if (result.IsSuccess) ApplySceneChange();
        else { UpdateAvailability(); await ShowError(result.ErrorCode, result.Message, operation: operation); }
    }

    private Control GeometryAnchor(string operation) =>
        geometryButtons.FirstOrDefault(x => x.Operation == operation).Button is { IsEffectivelyVisible: true } button ? button : prepareToolbar ?? (Control)viewport;

    /// <summary>Objects (an instance stands for its object) and parts / modifiers; other volumes are skipped. "Default" (0) is filament 1
    /// on an object and "follows the object" on a part. One item uses the list's command; several use the batch command (one undo
    /// step, all or nothing).</summary>
    private Task SetSelectionFilamentAsync(SceneSelection selection, int filament)
    {
        var targets = new List<ObjectFilamentAssignment>();
        foreach (var item in selection.Items)
        {
            if (item.VolumeIndex >= 0 && VolumeType(item.ObjectIndex, item.VolumeIndex) is not (0 or 2)) continue;
            var volume = Math.Max(-1, item.VolumeIndex);
            if (targets.Any(t => t.ObjectIndex == item.ObjectIndex && t.VolumeIndex == volume)) continue;
            targets.Add(new(item.ObjectIndex, volume, volume < 0 ? Math.Max(1, filament) : filament));
        }
        if (targets.Count == 0) return Task.CompletedTask;
        if (selection.Items.Length == 1) return CommitObjectFilament(targets[0].ObjectIndex, targets[0].VolumeIndex, targets[0].Filament);
        return CommitObjectFilamentsAsync(targets);
    }

    private async Task CommitObjectFilamentsAsync(IReadOnlyList<ObjectFilamentAssignment> targets)
    {
        if (busy || closing) return;
        busy = true; UpdateAvailability();
        KernelResult result;
        try { result = await SceneWorkAsync(ApplyingEditText, () => ObjectFilamentsCommitter is { } committer ? committer(targets) : editor.SetObjectFilamentsAsync(targets)); }
        catch (Exception ex) { result = new(ErrorCode.InternalError, ex.Message); }
        finally { busy = false; }
        if (closing) return;
        ApplySceneChange();
        if (result.IsSuccess) { status.Text = ""; return; }
        if (result.ErrorCode == ErrorCode.Cancelled) return;
        status.Text = OperationFailureText.Line(SceneOperation.ObjectFilament, result.ErrorCode, result.Message);
        await ShowError(result.ErrorCode, result.Message, operation: SceneOperation.ObjectFilament);
    }
}
