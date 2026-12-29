using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using Vela.Application;
using Vela.Contracts;

namespace Vela.Desktop;

// The rows that only needed the window. Center and Drop move the selection through the move path (one undo step); Clone asks for
// the number of copies and runs on the busy card (one undo step, Cancel puts the scene back).
public sealed partial class MainWindow
{
    /// <summary>What the clone dialog returns: copies 1..1000 and "Auto arrange plate after cloning"; Fill: the dialog's Fill button
    /// instead of a clone.</summary>
    internal sealed record CloneChoice(int Copies, bool Arrange, bool Fill = false);

    internal Func<Task<CloneChoice?>>? ClonePrompt { get; set; }
    internal Func<int, ArrangeOptions?, Action<int>, CancellationToken, Task<KernelResult<ArrangeOutcome>>>? Cloner { get; set; }

    /// <summary>Center / Drop compare the selection box with the plate and the bed to this precision (mm): the box comes from float
    /// meshes, so an exact compare would leave both rows on after they ran.</summary>
    internal const double CenterDropTolerance = 0.001;

    // ---- Center, Drop ----

    /// <summary>The selection box (world) and the centre of the selected plate's printable area box. Null without a selection, a
    /// model, or a bed.</summary>
    private (SelectionPose Pose, double PlateX, double PlateY)? CenterDropBox(JsonElement scene)
    {
        if (editor.Selection.IsEmpty || viewport.BedBounds is not { } bed) return null;
        SelectionPose? pose;
        try { pose = SelectionPose.Of(scene, ShownMeshes, editor.Selection); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or IndexOutOfRangeException or InvalidDataException)
        { return null; }
        return pose is null ? null : (pose, (bed.Minimum.X + bed.Maximum.X) / 2.0, (bed.Minimum.Y + bed.Maximum.Y) / 2.0);
    }

    /// <summary>The 3D view (not the preview), Center when the box centre is not at the plate centre in X / Y, Drop when the box
    /// bottom is not at z = 0; and a move can run now.</summary>
    internal (bool Center, bool Drop) CenterDropEnabled()
    {
        if (!ModelEditAvailable() || ShownSceneJson is not { } scene || CenterDropBox(scene) is not { } box) return (false, false);
        var (pose, plateX, plateY) = box;
        var bottom = pose.Center.Z - pose.Size.Z / 2;
        return (Math.Abs(pose.Center.X - plateX) > CenterDropTolerance || Math.Abs(pose.Center.Y - plateY) > CenterDropTolerance,
            Math.Abs(bottom) > CenterDropTolerance);
    }

    /// <summary>Center: moved by (plate centre - box centre) in X / Y; Drop: moved by -bottom in Z. Both go through the move path (one
    /// undo step).</summary>
    internal Task CenterOrDropSelectionAsync(bool center)
    {
        if (closing) return Task.CompletedTask;
        var (canCenter, canDrop) = CenterDropEnabled();
        if (!(center ? canCenter : canDrop) || ShownSceneJson is not { } scene || CenterDropBox(scene) is not { } box) return Task.CompletedTask;
        var (pose, plateX, plateY) = box;
        IReadOnlyList<TransformEdit> edits;
        try
        {
            edits = center
                ? ModelTransforms.Translate(scene, editor.Selection, plateX - pose.Center.X, plateY - pose.Center.Y, 0)
                : ModelTransforms.Translate(scene, editor.Selection, 0, 0, -(pose.Center.Z - pose.Size.Z / 2));
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or KeyNotFoundException or IndexOutOfRangeException)
        { ReportEditFailure("move", ErrorCode.ProtocolMismatch, ex.Message); return Task.CompletedTask; }
        return edits.Count == 0 ? Task.CompletedTask : RunTransformAsync(edits, TransformDrop.Move);
    }

    // ---- Clone ----

    /// <summary>Clone can run: something is selected (objects, instances or parts) and nothing else is running. Complete projects
    /// clone too.</summary>
    internal bool CloneAvailable => ClipboardAvailable && !editor.Selection.IsEmpty;

    /// <summary>Nothing selected, nothing; otherwise the dialog, then copy once, paste N times and, when ticked, arrange the plate - one
    /// undo step, on the scene card at the lower right with a bar and Cancel (scene operations do not cover the scene).</summary>
    internal async Task CloneSelectionAsync()
    {
        if (closing || editor.Selection.IsEmpty || !CloneAvailable) return;
        var choice = await (ClonePrompt ?? ShowCloneDialogAsync)();
        if (choice is { Fill: true }) { if (!closing) await FillBedAsync(); return; }
        if (choice is null || closing || !CloneAvailable) return;
        var result = await CloneAsync(choice.Copies, choice.Arrange);
        if (closing || result.IsSuccess || result.ErrorCode == ErrorCode.Cancelled) return;
        await ShowError(result.ErrorCode, result.Message, operation: SceneOperation.Paste);
    }

    /// <summary>The clone itself for the current selection: copy once, paste <paramref name="copies"/> times on the active plate and,
    /// with <paramref name="arrangePlate"/>, arrange that plate; one undo step on the scene card. The scene is drawn again after it
    /// (after a failure too: it is back where it was) and a failure is logged and named in the status line. The caller has tested
    /// <see cref="CloneAvailable"/> and reports a failure (the window in a dialog, the command line in its reply).</summary>
    private async Task<KernelResult<ArrangeOutcome>> CloneAsync(int copies, bool arrangePlate)
    {
        copies = Math.Clamp(copies, 1, EditorSession.MaximumCloneCopies);
        var arrange = arrangePlate ? CurrentArrangeOptions(ArrangeScope.Plate) with { Plate = editor.ActivePlateIndex } : null;
        using var cancel = new CancellationTokenSource();
        busy = true; UpdateAvailability();
        var generation = plateProgressGeneration + 1;
        void Pasted(int done) => Dispatcher.UIThread.Post(() => { if (generation == plateProgressGeneration) SetPlateProgressValue(100.0 * done / copies); });
        KernelResult<ArrangeOutcome> result;
        try { result = await SceneWorkAsync("Clone", () => (Cloner ?? editor.CloneSelectionAsync)(copies, arrange, Pasted, cancel.Token), r => r.IsSuccess, cancel.Cancel); }
        catch (Exception ex) { result = new(ErrorCode.InternalError, null, ex.Message); }
        finally { busy = false; }
        if (closing) return result;
        ApplySceneChange();   // after a failure too: the scene is back where it was
        if (result.IsSuccess)
        {
            // Copies without a place are beside the plates and are not printed: name them.
            status.Text = result.Value is { } arranged && arranged.Items.Any(x => x.Missing) ? ArrangeStatus(ArrangeScope.Plate, arranged) : "";
            return result;
        }
        if (result.ErrorCode == ErrorCode.Cancelled) return result;
        Vela.Application.Diagnostics.AppLog.Warning("model-edit", "clone failed: " + result.ErrorCode + (string.IsNullOrWhiteSpace(result.Message) ? "" : ": " + result.Message));
        status.Text = OperationFailureText.Line(SceneOperation.Paste, result.ErrorCode, result.Message);
        return result;
    }

    /// <summary>The command line's object.duplicate: the Clone row's run for the current selection with the dialog's two answers given
    /// by the caller. Busy when the row could not run now.</summary>
    internal async Task<KernelResult<ArrangeOutcome>> CliCloneSelectionAsync(int copies, bool arrange) =>
        CloneAvailable ? await CloneAsync(copies, arrange) : new(ErrorCode.Busy, null, "The project is busy.");

    /// <summary>"Number of copies:" 1..1000 (1), "Auto arrange plate after cloning:" (preference auto_arrange, on by default), Fill (grey
    /// when the fill cannot run), OK and Cancel.</summary>
    private async Task<CloneChoice?> ShowCloneDialogAsync()
    {
        var count = new NumericUpDown { Name = "CloneCount", Minimum = 1, Maximum = EditorSession.MaximumCloneCopies, Value = 1, Increment = 1,
            FormatString = "0", Width = 120, VerticalAlignment = VerticalAlignment.Center };
        var arrange = new CheckBox { Name = "CloneArrange", IsChecked = true, VerticalAlignment = VerticalAlignment.Center };
        var dialog = new Window { Name = "CloneDialog", Title = LocalText.Get("Clone"), SizeToContent = SizeToContent.WidthAndHeight,
            CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var ok = new Button { Name = "CloneOk", Content = LocalText.Get("OK"), IsDefault = true };
        var cancel = new Button { Name = "CloneCancel", Content = LocalText.Get("Cancel"), IsCancel = true };
        ok.Click += (_, _) => dialog.Close(new CloneChoice((int)Math.Clamp(count.Value ?? 1, 1, EditorSession.MaximumCloneCopies), arrange.IsChecked == true));
        cancel.Click += (_, _) => dialog.Close();
        var fill = new Button { Name = "CloneFill", Content = LocalText.Get("Fill"), IsEnabled = FillBedAvailable };
        ToolTip.SetTip(fill, LocalText.Get("Fill bed with copies"));
        fill.Click += (_, _) => dialog.Close(new CloneChoice(0, false, Fill: true));
        var fields = new Grid { ColumnDefinitions = new("Auto,Auto"), RowDefinitions = new("Auto,Auto"), ColumnSpacing = 20, RowSpacing = 6 };
        void Add(Control control, int row, int column) { Grid.SetRow(control, row); Grid.SetColumn(control, column); fields.Children.Add(control); }
        Add(new TextBlock { Text = LocalText.Get("Number of copies:"), VerticalAlignment = VerticalAlignment.Center }, 0, 0);
        Add(count, 0, 1);
        Add(new TextBlock { Text = LocalText.Get("Auto arrange plate after cloning") + ":", VerticalAlignment = VerticalAlignment.Center, MaxWidth = 300,
            TextWrapping = Avalonia.Media.TextWrapping.Wrap }, 1, 0);
        Add(arrange, 1, 1);
        var buttons = new DockPanel { LastChildFill = false };
        DockPanel.SetDock(fill, Dock.Left);
        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { ok, cancel } };
        DockPanel.SetDock(right, Dock.Right);
        buttons.Children.Add(fill);
        buttons.Children.Add(right);
        dialog.Content = new StackPanel { Margin = new Thickness(16), Spacing = 14, Children = { fields, buttons } };
        dialog.Opened += (_, _) => count.Focus();
        return await ShowWorkspaceDialogAsync<CloneChoice?>(dialog);
    }

    // ---- Fill bed with copies ----

    internal Func<CancellationToken, Task<KernelResult<FillBedOutcome>>>? FillBedRunner { get; set; }

    /// <summary>No job running, no tool open, one object selected that is not cut and has every instance printable; and the copy and
    /// paste it uses can run now.</summary>
    internal bool FillBedAvailable => ModelEditAvailable() && ClipboardAvailable && editor.FillBedServed && editor.FillBedTemplate() is not null;

    /// <summary>The selected object's plate filled with copies, one undo step ("Fill bed"), on the scene card with a bar and Cancel
    /// (Cancel puts the scene back).</summary>
    internal async Task FillBedAsync()
    {
        if (closing || !FillBedAvailable) return;
        var settings = CurrentArrangeOptions(ArrangeScope.Plate);
        using var cancel = new CancellationTokenSource();
        busy = true; UpdateAvailability();
        var generation = plateProgressGeneration + 1;
        void Progress(double percent) => Dispatcher.UIThread.Post(() => { if (generation == plateProgressGeneration) SetPlateProgressValue(percent); });
        editor.FillBedProgress += Progress;
        KernelResult<FillBedOutcome> result;
        try
        {
            result = await SceneWorkAsync("Filling", () => (FillBedRunner ?? (ct => editor.FillBedAsync(settings, ct)))(cancel.Token),
                r => r.IsSuccess, cancel.Cancel);
        }
        catch (Exception ex) { result = new(ErrorCode.InternalError, null, ex.Message); }
        finally { editor.FillBedProgress -= Progress; busy = false; }
        if (closing) return;
        ApplySceneChange();   // after a failure too: the scene is back where it was
        if (result.IsSuccess)
        {
            status.Text = LocalText.Get(result.Value is { Copies: 0 } ? "No room for another copy on this plate." : "Bed filling done.");
            return;
        }
        if (result.ErrorCode == ErrorCode.Cancelled) { status.Text = LocalText.Get("Bed filling canceled."); return; }
        Vela.Application.Diagnostics.AppLog.Warning("model-edit", "fill bed failed: " + result.ErrorCode + (string.IsNullOrWhiteSpace(result.Message) ? "" : ": " + result.Message));
        status.Text = OperationFailureText.Line(SceneOperation.Paste, result.ErrorCode, result.Message);
        await ShowError(result.ErrorCode, result.Message, operation: SceneOperation.Paste);
    }

    // ---- the plate's Select All ----

    /// <summary>The objects whose first instance is on the plate, as whole objects (Instance mode); not the other plates'.</summary>
    internal void SelectPlateObjects(int plateIndex)
    {
        var plates = editor.Plates;
        if (plateIndex < 0 || plateIndex >= plates.Count) return;
        var objects = plates[plateIndex].Members.Where(m => m.InstanceIndex == 0).Select(m => m.ObjectIndex).Distinct().Order().ToArray();
        if (objects.Length == 0) return;
        QueueProcessObjectSelection(() => editor.SelectObjects(objects));
    }

    // ---- Edit Process Settings / Edit in Parameter Table ----

    private bool ObjectParametersAvailable => !closing && !busy && !IsPreviewMode && editor.Document.Snapshot().Geometry is not null;

    /// <summary>The process panel in object mode, showing the selected object's or part's settings. Edit in Parameter Table comes here
    /// too (no table dialog).</summary>
    internal async Task OpenObjectParametersAsync()
    {
        if (!ObjectParametersAvailable) return;
        ExpandSection(ProcessSection);
        if (!readonlyPlateObjectsMode)
        {
            var result = await SetReadonlyPlateObjectsModeAsync(true);
            if (!result.IsSuccess) { if (!closing && result.ErrorCode != ErrorCode.Cancelled) ReportPresentationError(result); return; }
        }
        if (!closing) RefreshProcessObjectDetails(force: true);
    }

    internal bool ObjectParametersShown => readonlyPlateObjectsMode;
}
