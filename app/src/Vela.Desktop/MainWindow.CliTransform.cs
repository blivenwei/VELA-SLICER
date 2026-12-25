using System.Globalization;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Input;
using Vela.Application;
using Vela.Contracts;
using Vela.Desktop.ContextMenus;
namespace Vela.Desktop;

/// <summary>The user's own steps, done by the command line: an object row click selects, the toolbar item opens the Move / Rotate /
/// Scale panel, a value typed into a panel field and Enter applies it (the panel's own handler); mirror is the context menu row.</summary>
public sealed partial class MainWindow
{
    /// <summary>One panel field: row 0 / 1, axis 0..2, the value typed. <c>ByPosition</c>: the value is added to the position the
    /// panel shows (move --by).</summary>
    internal readonly record struct CliGizmoField(int Row, int Axis, double Value, bool ByPosition = false);

    /// <summary>A panel field holds text the user typed and has not applied.</summary>
    internal bool CliGizmoHasOwnerDraft
    {
        get
        {
            if (ActiveGizmo == GizmoKind.None || GizmoPanel is not { IsVisible: true }) return false;
            for (var r = 0; r < 2; r++)
                for (var a = 0; a < 3; a++)
                    if (gizmoBoxes[r][a] is { IsEffectivelyVisible: true } box && box.Text != gizmoFilled[r][a]) return true;
            return false;
        }
    }

    internal KernelResult CliCheckTarget(int obj, int? part)
    {
        if (ShownSceneJson is not { } scene || !scene.TryGetProperty("objects", out var objects) || obj < 0 || obj >= objects.GetArrayLength())
            return new(ErrorCode.InvalidArgument, "No object " + obj + ".");
        if (part is { } p && (!objects[obj].TryGetProperty("volumes", out var volumes) || p < 0 || p >= volumes.GetArrayLength()))
            return new(ErrorCode.InvalidArgument, "Object " + obj + " has no part " + p + ".");
        if (editor.Plates.Any(x => x.Locked && x.Members.Any(m => m.ObjectIndex == obj)))
            return new(ErrorCode.Unsupported, LocalText.Get(TransformLockedText));
        return new(ErrorCode.Success);
    }

    private bool CliSelected(int obj, int? part)
    {
        var s = editor.Selection;
        if (s.Items.Length != 1) return false;
        var item = s.Items[0];
        return part is { } p
            ? s.Mode == Vela.Application.SelectionMode.Volume && item.ObjectIndex == obj && item.InstanceIndex == 0 && item.VolumeIndex == p
            : s.Mode == Vela.Application.SelectionMode.Instance && item.ObjectIndex == obj && item.InstanceIndex < 0 && item.VolumeIndex < 0;
    }

    /// <summary>Selects the object (or part) like a click on its object list row (the same queue: values typed in the sidebar stop it
    /// with pending_edits). A part always on the first copy: a command does not depend on what was selected before it.</summary>
    internal async Task<KernelResult> CliSelectAsync(int obj, int? part)
    {
        for (var attempt = 0; attempt < 3 && !CliSelected(obj, part); attempt++)
        {
            if (processObjectSelection is { IsCompleted: false } running) await running;
            QueueProcessObjectSelection(() =>
            {
                layerRangeSelection = null;
                if (part is { } p) editor.SelectPart(obj, p, copy: 0); else editor.SelectObjects([obj]);
            });
            if (processObjectSelection is { } selecting) await selecting;
            if (Cli.CliCall.Current?.NeedsAnswer is not null) return new(ErrorCode.Cancelled, "pending_edits");
            if (closing) return new(ErrorCode.Cancelled, "closing");
        }
        return CliSelected(obj, part) ? new(ErrorCode.Success) : new(ErrorCode.Busy, "The selection could not be changed.");
    }

    /// <summary>Several objects, or several parts of one object (<paramref name="parts"/> with one object), like Ctrl+clicks on their
    /// object list rows (the same queue as <see cref="CliSelectAsync"/>).</summary>
    internal async Task<KernelResult> CliSelectManyAsync(IReadOnlyList<int> objects, IReadOnlyList<int>? parts)
    {
        bool Done()
        {
            var s = editor.Selection;
            return parts is null
                ? s.Mode == Vela.Application.SelectionMode.Instance && s.Items.Length == objects.Count
                    && s.Items.All(x => x.InstanceIndex < 0 && x.VolumeIndex < 0) && s.Items.Select(x => x.ObjectIndex).ToHashSet().SetEquals(objects)
                : s.Mode == Vela.Application.SelectionMode.Volume && s.Items.Length == parts.Count
                    && s.Items.All(x => x.ObjectIndex == objects[0]) && s.Items.Select(x => x.VolumeIndex).ToHashSet().SetEquals(parts);
        }
        for (var attempt = 0; attempt < 3 && !Done(); attempt++)
        {
            if (processObjectSelection is { IsCompleted: false } running) await running;
            QueueProcessObjectSelection(() =>
            {
                layerRangeSelection = null;
                if (parts is not null) editor.SelectParts(objects[0], parts); else editor.SelectObjects(objects);
            });
            if (processObjectSelection is { } selecting) await selecting;
            if (Cli.CliCall.Current?.NeedsAnswer is not null) return new(ErrorCode.Cancelled, "pending_edits");
            if (closing) return new(ErrorCode.Cancelled, "closing");
        }
        return Done() ? new(ErrorCode.Success) : new(ErrorCode.Busy, "The selection could not be changed.");
    }

    internal async Task<KernelResult> CliOpenGizmoAsync(GizmoKind kind)
    {
        if (ActiveGizmo == kind) return new(ErrorCode.Success);
        if (!GizmoActivatable(kind))
            return new(ErrorCode.Unsupported, (IsPreviewMode || PaintModeActive || CutToolActive ? LocalText.Get("Return to Prepare and finish the active tool first.")
                : TransformSelectionLocked() ? LocalText.Get(TransformLockedText) : "The " + kind + " tool cannot be opened now."));
        ToggleGizmo(kind);
        for (var i = 0; i < 40 && ActiveGizmo != kind && !closing; i++) await Task.Delay(50);
        if (Cli.CliCall.Current?.NeedsAnswer is not null) return new(ErrorCode.Cancelled, "needs_answer");
        return ActiveGizmo == kind ? new(ErrorCode.Success) : new(ErrorCode.Unsupported, "The " + kind + " tool did not open (another tool is still open).");
    }

    internal KernelResult CliChooseCoordinates(string name)
    {
        TransformCoordinateSystem? wanted = name switch
        {
            "world" => TransformCoordinateSystem.World, "object" => TransformCoordinateSystem.Object, "part" => TransformCoordinateSystem.Local, _ => null,
        };
        var offered = gizmoCoordinateChoice.Items.OfType<ComboBoxItem>().ToArray();
        string Name(object? tag) => tag switch { TransformCoordinateSystem.Object => "object", TransformCoordinateSystem.Local => "part", _ => "world" };
        if (wanted is null || offered.FirstOrDefault(i => i.Tag is TransformCoordinateSystem t && t == wanted) is not { } item)
            return new(ErrorCode.InvalidArgument, "The panel offers --coords " + string.Join(" | ", offered.Select(i => Name(i.Tag))) + " for this selection.");
        if (gizmoCoordinateSystem != wanted) gizmoCoordinateChoice.SelectedItem = item;
        return gizmoCoordinateSystem == wanted ? new(ErrorCode.Success) : new(ErrorCode.Busy, "The coordinate system could not be changed now.");
    }

    internal string CliCoordinates => gizmoCoordinateSystem switch { TransformCoordinateSystem.Object => "object", TransformCoordinateSystem.Local => "part", _ => "world" };

    internal void CliSetUniformScale(bool on) => uniformScale.IsChecked = on;

    /// <summary>Types the value into the panel field and presses Enter. Changed: a new undo step; Refused: the status line's reason
    /// when the application put the object back.</summary>
    internal (bool Changed, string? Refused) CliEnterGizmoField(CliGizmoField field)
    {
        var box = gizmoBoxes[field.Row][field.Axis];
        if (!box.IsEffectivelyVisible || !box.IsEffectivelyEnabled)
            return (false, "Field " + "XYZ"[field.Axis] + " of row " + field.Row + " cannot be edited for this selection.");
        var value = field.Value;
        if (field.ByPosition && gizmoPose is { } pose) value += field.Axis switch { 0 => pose.Position.X, 1 => pose.Position.Y, _ => pose.Position.Z };
        var before = editor.Document.Snapshot().Transforms;
        var revision = editor.Document.Revision;
        status.Text = "";
        box.Text = value.ToString("R", CultureInfo.InvariantCulture);
        box.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        var snapshot = editor.Document.Snapshot();
        var changed = !ReferenceEquals(before, snapshot.Transforms) || snapshot.Revision != revision;
        if (changed) return (true, null);
        var text = status.Text;
        return (false, text is { Length: > 0 } && (text == LocalText.Get(TransformRevertedText) || text == LocalText.Get(TransformLockedText)
            || text == LocalText.Get(TransformEngineStoppedText)) ? text : null);
    }

    /// <summary>A batch of transform edits (absolute targets on the shown scene) applied as one gesture: one undo step, the bed rule of a
    /// move (the panel's ensure-not-below-bed lift, then the drop of an object above the bed). Changed: the document moved; Refused:
    /// the status line's reason when the application refused the whole batch.</summary>
    internal (bool Changed, string? Refused) CliApplyTransforms(IReadOnlyList<TransformEdit> edits)
    {
        if (ShownSceneJson is not { } scene) return (false, "No model is loaded.");
        if (!GizmoLegacy) edits = TransformGizmoGeometry.KeepAboveBed(scene, ShownMeshes, edits);
        var before = editor.Document.Snapshot().Transforms;
        var revision = editor.Document.Revision;
        status.Text = "";
        _ = QueueTransforms(edits, TransformDrop.Move);
        var snapshot = editor.Document.Snapshot();
        if (!ReferenceEquals(before, snapshot.Transforms) || snapshot.Revision != revision) return (true, null);
        return (false, status.Text is { Length: > 0 } text ? text : null);
    }

    internal async Task<KernelResult> CliMirrorAsync(int axis)
    {
        if (SurgerySelectionReason(false) is { } reason) return new(ErrorCode.Unsupported, reason);
        if (CutToolActive) return new(ErrorCode.Unsupported, LocalText.Get("Return to Prepare and finish the active tool first."));
        var revision = editor.Document.Revision;
        var id = axis switch { 0 => ContextMenuTables.MirrorX, 1 => ContextMenuTables.MirrorY, _ => ContextMenuTables.MirrorZ };
        var run = RunContextCommand(id, axis, new ContextCall(ContextMenuKind.Object, editor.ActivePlateIndex, editor.Selection, null));
        ContextMenuOperation = run;
        await run;
        for (var i = 0; i < 40 && editor.Document.Revision == revision && !closing && Cli.CliCall.Current?.NeedsAnswer is null; i++)
        {
            if (ModelEditOperation is { IsCompleted: false } op) await op; else await Task.Delay(50);
        }
        if (ModelEditOperation is { IsCompleted: false } last) await last;
        if (Cli.CliCall.Current?.NeedsAnswer is not null) return new(ErrorCode.Cancelled, "needs_answer");
        return editor.Document.Revision != revision ? new(ErrorCode.Success) : new(ErrorCode.InternalError, status.Text is { Length: > 0 } s ? s : "The mirror was not applied.");
    }

    internal JsonObject CliShownBounds(int obj, int? part)
    {
        double[] min = [double.MaxValue, double.MaxValue, double.MaxValue], max = [double.MinValue, double.MinValue, double.MinValue];
        foreach (var mesh in ShownMeshes.Where(m => m.ObjectIndex == obj && (part is { } p ? m.VolumeIndex == p : m.IsModelPart)))
        {
            var t = mesh.Transform; var v = mesh.Mesh.Vertices;
            for (var i = 0; i + 2 < v.Length; i += 3)
                for (var a = 0; a < 3; a++)
                {
                    var w = t[a * 4] * v[i] + t[a * 4 + 1] * v[i + 1] + t[a * 4 + 2] * v[i + 2] + t[a * 4 + 3];
                    min[a] = Math.Min(min[a], w); max[a] = Math.Max(max[a], w);
                }
        }
        if (min[0] > max[0]) return new JsonObject { ["min"] = null, ["max"] = null, ["size"] = null };
        JsonArray Box(IEnumerable<double> values) => new(values.Select(x => (JsonNode?)Math.Round(x, 3)).ToArray());
        return new JsonObject { ["min"] = Box(min), ["max"] = Box(max), ["size"] = Box(Enumerable.Range(0, 3).Select(a => max[a] - min[a])) };
    }

    internal JsonObject CliGizmoPanel()
    {
        JsonArray Row(int r) => new(gizmoBoxes[r].Select(b => (JsonNode?)b.Text).ToArray());
        return new JsonObject
        {
            ["tool"] = ActiveGizmo.ToString().ToLowerInvariant(), ["title"] = gizmoTitle.Text, ["coords"] = CliCoordinates,
            ["row0"] = Row(0), ["row1"] = gizmoSecondRow.IsVisible ? Row(1) : null,
            ["uniform"] = ActiveGizmo == GizmoKind.Scale ? uniformScale.IsChecked == true : null,
        };
    }
}
