using System.Numerics;
using Avalonia.Threading;
using Vela.Application;
using Vela.Contracts;
using Vela.Desktop.Notifications;
using Vela.Rendering;

namespace Vela.Desktop;

// What the 3D view draws and what a click does while a tool is open, after Bambu Studio 2.9.2.62 (D-UI-031; paths under src/slic3r/GUI).
// RefreshToolView works all of it out from the state the tools are in and hands it to the viewport. A tool sets nothing itself and has
// nothing to take back, so there is no way out of a tool that leaves something hidden; the function may run any number of times.
// - Only the object being edited is drawn and hit: InstancesHider (Gizmos/GLGizmosCommon.cpp 158-198), which the cut tool
//   (GLGizmoAdvancedCut.cpp 744-749), the four painting tools (GLGizmoPainterBase.cpp 1189-1196) and the text tool on a model
//   (GLGizmoText.cpp 2022-2032) ask for in on_get_requirements. The wipe towers go with the other objects
//   (toggle_model_objects_visibility, GLCanvas3D.cpp 2197-2241), and when the model holds more than that one instance a warning that does
//   not fade says so (EWarning::SomethingNotShown, GLCanvas3D.cpp 2236-2237 and 14197). While painting, the object's own modifiers are
//   not drawn either (GLGizmoPainterBase.cpp 88-132). The measure, assemble and boolean tools hide what they do not work on themselves,
//   through the same SceneViewport.ShowOnly and without the warning; the towers go there too (GLCanvas3D.cpp 2157-2204).
// - Plates: none while painting, only the object's with the cut tool and with a text on a model (GLCanvas3D.cpp 3139-3178).
// - No white frame around the selection with any tool open (_render_selection, GLCanvas3D.cpp 9490-9499). The outline of the selection
//   stays, except with the cut tool and while painting.
// - The plate of the object becomes the current plate (GLGizmosManager.cpp 646-684, GLGizmoText.cpp 1964-1973; measure and assemble take
//   the plate nearest to the selection, GLGizmoMeasure.cpp 587-635).
// The viewport hides by its draw layers alone: the scene is the same object, so the scene's picker is not built again.
// Not done: the original also leaves out what lies below the bed while such a tool is open (the clipping planes of on_update).
public sealed partial class MainWindow
{
    internal const string OnlyEditedObjectVisibleText = "Only the object being edited is visible.";

    /// <summary>The instance a tool edits, in the indices of the view on screen (the assembly model's own in the assembly view).</summary>
    private readonly record struct EditedAlone(ModelToolOwner Tool, int Object, int Instance);

    private EditedAlone? editedAlone;                      // null: nothing is hidden by RefreshToolView
    private Func<RenderMesh, bool>? editedAloneFilter;
    private long? editedAloneNotice;
    private bool plateIconsKept;                           // EmptyClickKeepsTool when the plate icons were last drawn
    private (ModelToolOwner Tool, SceneSelection? Selection, int Object, int Instance, int Plate)? toolPlateKey;

    /// <summary>A tool other than Move / Rotate / Scale is open: one that Bambu runs as a gizmo, or this app's local stretch and decal
    /// tool. Not one: variable layer height, arrange, the shape list, the assembly view itself.</summary>
    private bool EditToolOpen => SurfaceToolActive || cutPlane is not null || CutToolActive || booleanOpen || PaintModeActive || textOpen
        || decalOpen || simplifyOpen || assemblyActive;

    /// <summary>The tools a left click on empty space leaves alone: it does not deselect, does not choose the plate under it, and the
    /// icons on the plates do not answer (is_gizmo_click_empty_not_exit, GLGizmosManager.cpp 599-609; GLCanvas3D.cpp 6315). A double
    /// click closes them all the same.</summary>
    private bool EmptyClickKeepsTool => CutToolActive || booleanOpen || PaintModeActive || surfaceTool == SurfaceTool.Measure || assemblyActive;

    /// <summary>Ctrl+A and a Ctrl click in the 3D view (is_allow_select_all, GLGizmosManager.cpp 717-726).</summary>
    private bool MultiSelectAllowed => !EditToolOpen;

    /// <summary>Ctrl and Shift clicks in the object list (GUI_ObjectList.cpp 155-172).</summary>
    private bool ListMultiSelectAllowed => !EditToolOpen || surfaceTool == SurfaceTool.Measure || assemblyActive;

    /// <summary>The viewport draws the cut object alone now (slicer-cli reports it with the cut panel).</summary>
    internal bool CutOnlyObjectShown => editedAlone is { Tool: ModelToolOwner.Cut } && editedAloneFilter is { } mine && viewport.ShowOnly == mine;

    private EditedAlone? EditedObject()
    {
        if (cutPlane is not null && cutSelection is { Items: [var cut, ..] }) return On(ModelToolOwner.Cut, cut);
        if (PaintModeActive && PaintObject(paintTarget) is not null && editor.Selection.Items is [var painted, ..]) return On(ModelToolOwner.Paint, painted);
        return textOpen && !textStandalone ? new EditedAlone(ModelToolOwner.Text, textObject, textInstance) : null;

        // an object selected as a whole has no instance number: the first one stands for it
        EditedAlone On(ModelToolOwner tool, SelectionItem item) => new(tool, item.ObjectIndex, item.InstanceIndex >= 0 ? item.InstanceIndex
            : viewport.SceneMeshes.FirstOrDefault(m => m.ObjectIndex == item.ObjectIndex)?.InstanceIndex ?? 0);
    }

    /// <summary>Brings the 3D view to the tools' state. Runs with every availability and selection refresh and at the end of every open
    /// and close; what has not changed costs nothing.</summary>
    private void RefreshToolView()
    {
        var before = editedAlone; var edited = EditedObject(); var painting = PaintModeActive;
        ShowAlone(edited);
        viewport.WipeTowersHidden = viewport.ShowOnly is not null;
        int? plate = edited is { Tool: ModelToolOwner.Cut or ModelToolOwner.Text } one ? editor.PlateOfInstance(one.Object, one.Instance) : null;
        // an object on no plate: the cut tool draws no plate, the text tool the current one (GLCanvas3D.cpp 3142-3155)
        viewport.PlatesShown = painting ? ShownPlates.None : edited?.Tool switch
        {
            ModelToolOwner.Cut => plate is { } at ? ShownPlates.One(at) : ShownPlates.None,
            ModelToolOwner.Text => ShownPlates.One(plate ?? editor.ActivePlateIndex),
            _ => ShownPlates.All
        };
        viewport.SelectionFrameHidden = ActiveGizmo != GizmoKind.None || EditToolOpen;
        viewport.SelectionPlain = painting;
        // not with the cut tool (GLGizmosManager.cpp 734-740), nor with this app's stretch and decal tools: the fill would tint their preview
        viewport.SilhouetteHidden = cutPlane is not null || CutToolActive || decalOpen;
        viewport.PaintBaseColor = painting && paintTarget != PaintTarget.Color ? UnpaintedColor : null;
        viewport.SurfaceMissSelects = surfaceTool == SurfaceTool.Flatten;
        // Painting goes on with another object: the section keeps its share and direction in the new object's box, the gaps are its own.
        if (before is { Tool: ModelToolOwner.Paint } was && edited is { Tool: ModelToolOwner.Paint } now && was != now)
        {
            ApplyPaintSection();
            if (paintPanelTool == PaintPanelTool.GapFill) _ = RefreshGapPreviewAsync();
        }
        if (plateIconsKept != EmptyClickKeepsTool) { plateIconsKept = EmptyClickKeepsTool; RefreshPreparePlateControls(); }
        FollowToolPlate(edited, plate);
        RefreshReturnButton();
        ReleaseHeldTower();
    }

    /// <summary>What support, seam and fuzzy skin painting draw an unpainted face in: 0.8 grey (GLGizmoPainterBase.hpp 87).</summary>
    private const uint UnpaintedColor = 0xCCCCCC;

    private void ShowAlone(EditedAlone? edited)
    {
        if (edited != editedAlone)
        {
            var mine = editedAloneFilter;
            editedAlone = edited;
            editedAloneFilter = edited is { } only
                ? mesh => mesh.ObjectIndex == only.Object && mesh.InstanceIndex == only.Instance && (only.Tool != ModelToolOwner.Paint || mesh.IsModelPart)
                : null;
            // what another tool hides stays as it is
            if (edited is null && mine is not null && viewport.ShowOnly == mine) viewport.ShowOnly = null;
        }
        if (editedAloneFilter is { } filter && viewport.ShowOnly != filter) viewport.ShowOnly = filter;
        // the original's condition: more than one object, or more than one instance of the only object
        var others = edited is not null && viewport.SceneMeshes.Select(m => (m.ObjectIndex, m.InstanceIndex)).Distinct().Skip(1).Any();
        if (others == editedAloneNotice.HasValue) return;
        if (others)
            editedAloneNotice = Notifications.Push(new Notification { Kind = NotificationKind.Custom, Level = NotificationLevel.Warning,
                Text = LocalText.Get(OnlyEditedObjectVisibleText), Key = "only-edited-object-visible", DurationSeconds = 0 }).Id;   // until the tool closes
        else if (editedAloneNotice is { } id) { editedAloneNotice = null; Notifications.Close(id); }
    }

    /// <summary>The plate of what the tool works on becomes the current plate, once for every opening, new selection or new place: the
    /// user may choose another plate afterwards. The switch runs after the refresh that found it; the view already draws that plate.</summary>
    private void FollowToolPlate(EditedAlone? edited, int? plate)
    {
        var tool = edited?.Tool ?? ModelToolOwner.None;
        SceneSelection? selection = null;
        if (edited is null && (surfaceTool == SurfaceTool.Measure || assemblyActive))
        {
            if (measureSelection.OwnScalePending) return;   // the measure tool's own scaling is no new selection
            tool = assemblyActive ? ModelToolOwner.Assembly : ModelToolOwner.Surface;
            selection = editor.Selection; plate = PlateNearestToSelection();
        }
        if (closing || AssemblyViewActive || tool is ModelToolOwner.None or ModelToolOwner.Paint || plate is not { } target) { toolPlateKey = null; return; }
        var key = (tool, selection, edited?.Object ?? -1, edited?.Instance ?? -1, target);
        if (toolPlateKey == key) return;
        toolPlateKey = key;
        if (target != editor.ActivePlateIndex)
            Dispatcher.UIThread.Post(() => { if (toolPlateKey == key) PlateOperation = SelectToolPlate(target); });
    }

    /// <summary>The plate nearest in XY to the selection's box, the first of several equally near; null without a selection, or with
    /// one plate only.</summary>
    private int? PlateNearestToSelection()
    {
        // the plates as the viewport has them: it takes the bed and the grid in one step, the session's current plate changes before
        var (origins, current) = viewport.BedPlates;
        if (origins.Count <= 1 || viewport.SelectionBounds is not { } box || viewport.BedBounds is not { } bed) return null;
        int? nearest = null; var least = double.MaxValue;
        for (var plate = 0; plate < origins.Count; plate++)
        {
            var offset = new Vector3(origins[plate] - origins[current], 0);
            Vector3 low = bed.Minimum + offset, high = bed.Maximum + offset;
            double x = Math.Max(0, Math.Max(low.X - box.Maximum.X, box.Minimum.X - high.X)), y = Math.Max(0, Math.Max(low.Y - box.Maximum.Y, box.Minimum.Y - high.Y));
            if (x * x + y * y < least) { least = x * x + y * y; nearest = plate; }
        }
        return nearest;
    }

    /// <summary>The plate switch of an open tool. It leaves the tool and the side panel's unfinished entries alone, so it does not run
    /// while there are any, or while something else runs; the current plate then stays as it is.</summary>
    private async Task SelectToolPlate(int index)
    {
        if (busy || closing || parameterTextDrafts.Count > 0 || ParameterOperation is { IsCompleted: false } || parameterNavigation is { IsCompleted: false }) return;
        var result = await (PlateSelector ?? (i => editor.SelectPlateAsync(i)))(index);
        if (closing) return;
        if (!result.IsSuccess)
        {
            if (result.ErrorCode != ErrorCode.Busy) Vela.Application.Diagnostics.AppLog.Warning("plates", "plate of the edited object: " + result.ErrorCode + " " + result.Message);
            return;
        }
        if (PlateSelector is not null) OnActivePlateChanged();
    }

    /// <summary>A double click on nothing deselects everything and so closes whatever tool is open (deselect_all, GLCanvas3D.cpp
    /// 5965-5985). The assembly view stays.</summary>
    private void OnEmptyDoubleClicked() => CloseToolsAndDeselect(null);

    /// <param name="saved">The decal tool saves before it closes, then this runs again with what was selected at the double click:
    /// anything selected since then stays selected.</param>
    private void CloseToolsAndDeselect(SceneSelection? saved)
    {
        if (closing || busy || IsPreviewMode || saved is not null && !saved.SameTargets(editor.Selection)) return;
        if (AssemblyViewActive) { CloseAssemblyTool(); CloseGizmo(); CloseSurfaceTool(); if (PaintModeActive) SetPaintMode(false); }
        else
        {
            var selected = editor.Selection;
            if (!CloseOtherModelTools(retry: () => CloseToolsAndDeselect(selected))) return;
        }
        viewport.WipeTowerSelected = false;
        QueueProcessObjectSelection(editor.ClearSelection);
        UpdateAvailability();
    }
}
