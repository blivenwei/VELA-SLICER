using System.Globalization;
using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Vela.Application;
using Vela.Contracts;
using Vela.Rendering;
namespace Vela.Desktop;

// Textured XY-plane geometry for icons, number and name at GROUND_Z. Rendering and ray picking share the same world bounds; the
// icon layer has no screen-sized buttons.
public sealed partial class MainWindow
{
    private Canvas? preparePlateControls;
    private Button? addPlateButton;
    private string? plateSurfaceSignature;
    internal Task? PreparePlateOperation { get; private set; }
    /// <summary>Stand-ins for the engine's side of Add plate and of a plate rename (tests).</summary>
    internal Func<Task<KernelResult<PlateOpOutcome>>>? PlateAdder { get; set; }
    internal Func<int, string, Task<KernelResult<PlateOpOutcome>>>? PlateRenamer { get; set; }

    private Task<KernelResult<PlateOpOutcome>> AddPlate() => PlateAdder is { } add ? add() : editor.AddPlateAsync();
    private Task<KernelResult<PlateOpOutcome>> RenamePlate(int index, string name) => PlateRenamer is { } rename ? rename(index, name) : editor.RenamePlateAsync(index, name);

    private Control CreateAddPlateButton()
    {
        addPlateButton = Tool("toolbar_add_plate", "Add plate", enabled: true, size: 32);
        addPlateButton.Name = "AddPlateButton";
        addPlateButton.Click += (_, _) => { if (CloseOtherModelTools(retry: () => PreparePlateOperation = RunPlateEditAsync(AddPlate, add: true))) PreparePlateOperation = RunPlateEditAsync(AddPlate, add: true); };
        return addPlateButton;
    }
    private Control CreatePreparePlateControls()
    {
        preparePlateControls = new Canvas { Name = "PreparePlateControls", IsHitTestVisible = false };
        viewport.PlateControlClicked += OnPlateSurfaceClicked;
        viewport.PlateControlHovered += item => { ToolTip.SetTip(viewport, item?.Label); ToolTip.SetIsOpen(viewport, item is not null); };
        return preparePlateControls;
    }
    private bool PlateEditingAvailable => !closing && !busy && !IsPreviewMode && !PaintModeActive && !CutToolActive
        && editor.Document.Snapshot() is { } snapshot && (snapshot.ProjectAuthority is not null
            ? editor.EngineServes(ProjectWorkflowProtocol.PlateEditCommand)
            : snapshot.Geometry is not null && EngineReason("model-plate-op") is null);

    // Adding a plate also works on complete projects (the original adds plates to any project: OrcaSlicer 2.5.2 Plater::add_plate), through
    // SliceCore's project-plate-add.
    private bool PlateAddAvailable => !closing && !busy && !IsPreviewMode && !PaintModeActive && !CutToolActive
        && editor.Document.Snapshot() is { } snapshot && (snapshot.ProjectAuthority is not null
            ? editor.EngineServes(ProjectWorkflowProtocol.PlateAddCommand)
            : snapshot.Geometry is not null && EngineReason("model-plate-op") is null);

    // Arranging one plate needs only the arrange command of the project's mode.
    private bool PlateArrangeAvailable => !closing && !busy && !IsPreviewMode && !PaintModeActive && !CutToolActive
        && editor.Document.Snapshot() is { } snapshot && (snapshot.ProjectAuthority is not null || snapshot.Geometry is not null) && EngineReason(ArrangeProtocol.Command, ProjectWorkflowProtocol.ArrangeCommand) is null;

    private bool PlateSettingsAvailable => !closing && !busy && !IsPreviewMode && !PaintModeActive && !CutToolActive
        && editor.Document.Snapshot() is { } snapshot && (snapshot.ProjectAuthority is not null || snapshot.Geometry is not null);

    private void RefreshPreparePlateControls()
    {
        if (preparePlateControls is null) return;
        var plates = editor.Plates; var editable = PlateEditingAvailable; var arrangeable = PlateArrangeAvailable; var addable = PlateAddAvailable;
        if (addPlateButton is not null)
        {
            addPlateButton.IsEnabled = addable && plates.Count < PlateOpProtocol.MaximumPlates;
            ToolTip.SetTip(addPlateButton, LocalText.Get(plates.Count >= PlateOpProtocol.MaximumPlates ? EditorSession.PlateLimitReached : "Add plate"));
        }
        if (closing || IsPreviewMode || viewport.BedBounds is not { } bed || plates.Count == 0)
        { viewport.SetPlateControls(null, []); plateSurfaceSignature = null; return; }
        // the icons on the plates do not answer while a tool is open that a click on empty space leaves alone; the toolbar's button does
        var answers = !EmptyClickKeepsTool; var settings = answers && PlateSettingsAvailable;
        editable &= answers; arrangeable &= answers; addable &= answers;
        var signature = editable + ":" + arrangeable + ":" + addable + ":" + settings + ":" + busy + ":" + PaintModeActive + ":" + LocalText.Get("Plate") + ":" + bed
            + ":" + string.Join(";", plates.Select(p => $"{p.Index},{p.OriginX},{p.OriginY},{p.Name},{p.Locked},{p.Members.Count}"));
        if (signature == plateSurfaceSignature) return;
        plateSurfaceSignature = signature;
        var active = plates[Math.Clamp(editor.ActivePlateIndex, 0, plates.Count - 1)];
        var minX = (float)(bed.Minimum.X - active.OriginX); var maxX = (float)(bed.Maximum.X - active.OriginX);
        var minY = (float)(bed.Minimum.Y - active.OriginY); var maxY = (float)(bed.Maximum.Y - active.OriginY);
        var factor = (maxY - minY) / 200f;
        var size = 16 * factor; var gapLeft = 3 * factor; var gapY = 5 * factor; var gapTop = 3 * factor;
        using var atlas = new PlateControlAtlas();
        var pending = new List<(int Plate, PlateSurfaceAction Action, Vector2 Minimum, float Height, int Texture, bool Enabled, string Label, int AfterText)>();
        foreach (var plate in plates)
        {
            var index = plate.Index; var ox = (float)plate.OriginX; var oy = (float)plate.OriginY; var row = 0;
            Icon("plate_close", "Delete plate", PlateSurfaceAction.Delete, editable && plates.Count > 1);
            Icon("plate_orient", "Auto orient objects on this plate", PlateSurfaceAction.Orient, editable && !plate.Locked && plate.Members.Count > 0);
            Icon("plate_arrange", "Arrange objects on this plate", PlateSurfaceAction.Arrange, arrangeable && !plate.Locked && plate.Members.Count > 0);
            Icon(plate.Locked ? "plate_locked" : "plate_unlocked", plate.Locked ? "Unlock plate" : "Lock plate", PlateSurfaceAction.Lock, editable);
            Icon("plate_settings", "Plate Settings", PlateSurfaceAction.Settings, settings);
            Icon("plate_move_front", "Move plate to front", PlateSurfaceAction.MoveFront, editable && index > 0);
            pending.Add((index, PlateSurfaceAction.None, new(maxX + ox + gapLeft + factor, minY + oy + factor), size - 2 * factor,
                atlas.AddText((index + 1).ToString("00", CultureInfo.InvariantCulture), true), false, (index + 1).ToString("00", CultureInfo.InvariantCulture), -1));
            var name = string.IsNullOrWhiteSpace(plate.Name) ? LocalText.Get("Untitled") : plate.Name;
            var nameHandle = atlas.AddText(name, true); var nameHeight = 9 * factor;
            pending.Add((index, PlateSurfaceAction.None, new(minX + ox, maxY + oy + factor), nameHeight, nameHandle, false, name, -1));
            pending.Add((index, PlateSurfaceAction.Rename, new(minX + ox + factor, maxY + oy + factor), nameHeight,
                atlas.AddIcon("plate_name_edit.svg", editable), editable, LocalText.Get("Rename plate"), nameHandle));
            if (index == plates.Count - 1 && plates.Count < PlateOpProtocol.MaximumPlates)
                pending.Add((index, PlateSurfaceAction.Add, new(maxX + ox + gapLeft, minY + oy - size - gapY), size,
                    atlas.AddIcon("toolbar_add_plate.svg", addable), addable, LocalText.Get("Add plate"), -1));

            void Icon(string asset, string label, PlateSurfaceAction action, bool enabled)
            {
                var top = maxY + oy - gapTop - row++ * (size + gapY);
                var tip = LocalText.Get(label);
                if (busy) tip += "\n" + LocalText.Get("An operation is running. Please wait.");
                else if (!editable && action is not (PlateSurfaceAction.Settings or PlateSurfaceAction.Arrange) && editor.Document.Snapshot().ProjectAuthority is not null
                    && !editor.EngineServes(ProjectWorkflowProtocol.PlateEditCommand)) tip += "\n" + LocalText.Get(EditorSession.ProjectPlateEditUnsupported);
                else if (plate.Locked && action is PlateSurfaceAction.Orient or PlateSurfaceAction.Arrange) tip += "\n" + LocalText.Get(EditorSession.PlateObjectsLocked);
                pending.Add((index, action, new(maxX + ox + gapLeft, top - size), size, atlas.AddIcon(asset + ".svg", enabled), enabled, tip, -1));
            }
        }
        try
        {
            var built = atlas.Build();
            var items = pending.Select(p =>
            {
                var region = built.Regions[p.Texture];
                var minimum = p.Minimum + (p.AfterText < 0 ? Vector2.Zero : new Vector2(p.Height * built.Regions[p.AfterText].Aspect, 0));
                return new PlateSurfaceItem(p.Plate, p.Action, minimum, minimum + new Vector2(p.Height * region.Aspect, p.Height), region.Uv, p.Enabled, p.Label);
            }).ToArray();
            viewport.SetPlateControls(built.Texture, items);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or ArgumentException)
        { plateSurfaceSignature = null; Vela.Application.Diagnostics.AppLog.Warning("plates", "plate controls: " + ex.Message); }
    }

    private void OnPlateSurfaceClicked(PlateSurfaceItem item)
    {
        if (!item.Enabled || EmptyClickKeepsTool || !(item.Action switch { PlateSurfaceAction.Settings => PlateSettingsAvailable, PlateSurfaceAction.Arrange => PlateArrangeAvailable,
            PlateSurfaceAction.Add => PlateAddAvailable, _ => PlateEditingAvailable })) return;
        var index = item.Plate;
        Vela.Application.Diagnostics.AppLog.Info("plates", "plate " + (index + 1) + " action " + item.Action);
        PreparePlateOperation = item.Action switch
        {
            PlateSurfaceAction.Delete => RunPlateEditAsync(() => editor.DeletePlateAsync(index), reorder: (index, null)),
            PlateSurfaceAction.Orient => RunPlateEditAsync(() => editor.OrientPlateAsync(index), "Auto-orienting..."),
            PlateSurfaceAction.Arrange => RunArrangeAsync(ArrangeScope.Plate, index),
            PlateSurfaceAction.Lock => RunPlateEditAsync(() => editor.LockPlateAsync(index, !editor.Plates[index].Locked)),
            PlateSurfaceAction.Rename => RenamePlateAsync(index),
            PlateSurfaceAction.MoveFront => RunPlateEditAsync(() => editor.MovePlateAsync(index, 0), reorder: (index, 0)),
            PlateSurfaceAction.Add => RunPlateEditAsync(AddPlate, add: true),
            PlateSurfaceAction.Settings => OpenPlateSettingsAsync(index),
            _ => Task.CompletedTask
        };
    }

    private async Task RunPlateEditAsync(Func<Task<KernelResult<PlateOpOutcome>>> edit, string? operationText = null, bool add = false,
        (int From, int? To)? reorder = null)
    {
        if (!(add ? PlateAddAvailable : PlateEditingAvailable)) return;
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var result = await PlateEditAsync(edit, operationText, reorder);
        if (closing) return;
        if (!result.IsSuccess) await ShowError(result.ErrorCode, result.Message, operation: operationText is null ? SceneOperation.Plate : SceneOperation.Orient);
        Vela.Application.Diagnostics.AppLog.Info("plates", $"plate edit UI completed in {timer.ElapsedMilliseconds} ms; {result.ErrorCode}");
    }

    /// <summary>One plate edit on the busy card; a success redraws the scene. The caller has tested that the edit can run now and
    /// reports a failure (the window in a dialog, the command line in its reply). <paramref name="reorder"/> names the plate the edit
    /// moves and where to (null: deletes).</summary>
    private async Task<KernelResult<PlateOpOutcome>> PlateEditAsync(Func<Task<KernelResult<PlateOpOutcome>>> edit, string? operationText = null,
        (int From, int? To)? reorder = null)
    {
        busy = true; UpdateAvailability();
        KernelResult<PlateOpOutcome> result;
        try { result = await SceneWorkAsync(operationText ?? ApplyingEditText, edit, r => r.IsSuccess); }
        catch (Exception ex) { result = new(ErrorCode.InternalError, null, ex.Message); }
        finally { busy = false; }
        if (closing) return result;
        if (result.IsSuccess && reorder is { } r) ReorderPlateMarks(r.From, r.To);
        if (result.IsSuccess) { ApplySceneChange(); status.Text = operationText is null ? "" : LocalText.Get("Auto-orienting done."); }
        else UpdateAvailability();
        return result;
    }

    // ---- the command line's plate.add and plate.rename: the edits of the Add plate button and of the plate name editors, through the
    // same calls and on the same busy card; a failure goes back to the caller instead of into a dialog ----

    /// <summary>Why no plate can be added to this project, whatever is open or running (the Add plate button is then grey or, at the
    /// plate limit, says so); null when one can.</summary>
    internal (ErrorCode Code, string Reason, string Message)? CliPlateAddRefusal
    {
        get
        {
            var snapshot = editor.Document.Snapshot();
            if (snapshot.ProjectAuthority is not null)
            { if (!editor.EngineServes(ProjectWorkflowProtocol.PlateAddCommand)) return (ErrorCode.Unsupported, "unsupported", EditorSession.ProjectPlateEditUnsupported); }
            else if (snapshot.Geometry is null) return (ErrorCode.Unsupported, "no_model", "The project has no model: a plate is added once a model is loaded.");
            else if (!editor.EngineServes("model-plate-op")) return (ErrorCode.Unsupported, "unsupported", "This engine cannot edit plates.");
            return editor.Plates.Count >= PlateOpProtocol.MaximumPlates ? (ErrorCode.InvalidArgument, "plate_limit", EditorSession.PlateLimitReached) : null;
        }
    }

    /// <summary>Add plate, as the button: the new plate goes last and the active plate stays. Busy when the button could not run now.</summary>
    internal async Task<KernelResult<PlateOpOutcome>> CliAddPlateAsync() =>
        PlateAddAvailable ? await PlateEditAsync(AddPlate) : new(ErrorCode.Busy, null, "The project is busy.");

    /// <summary>Whether the open project is a complete 3MF project: its plate name is one of its plate settings (the Plate Settings
    /// dialog's "Plate name"); a model-mode project has the plate rename of the plate's pencil, its menu and its object list row.</summary>
    internal bool CliPlateNameIsPlateSetting => editor.Document.Snapshot().ProjectAuthority is not null;

    /// <summary>Why the plate's name cannot be changed in this project, whatever is open or running; null when it can.</summary>
    internal (ErrorCode Code, string Reason, string Message)? CliPlateRenameRefusal
    {
        get
        {
            var snapshot = editor.Document.Snapshot();
            if (snapshot.ProjectAuthority is not null) return null;
            if (snapshot.Geometry is null) return (ErrorCode.Unsupported, "no_model", "The project has no model: a plate is renamed once a model is loaded.");
            return editor.EngineServes("model-plate-op") ? null : (ErrorCode.Unsupported, "unsupported", "This engine cannot edit plates.");
        }
    }

    /// <summary>The plate's new name: in a model-mode project the rename of the plate name editors; in a complete project the plate
    /// settings step of the Plate Settings dialog with only the name changed (every other value as read). Busy when that could not run now.</summary>
    internal async Task<KernelResult> CliRenamePlateAsync(int index, string name)
    {
        if (!CliPlateNameIsPlateSetting)
        {
            if (!PlateEditingAvailable) return new(ErrorCode.Busy, "The project is busy.");
            var renamed = await PlateEditAsync(() => RenamePlate(index, name));
            return new(renamed.ErrorCode, renamed.Message);
        }
        if (!PlateSettingsAvailable) return new(ErrorCode.Busy, "The project is busy.");
        var captured = editor.GetPlateSettings(index);
        if (!captured.IsSuccess || captured.Value is not { } settings) return new(captured.ErrorCode, captured.Message);
        return await ApplyPlateSettingsAsync(index, settings.Values with { Name = name }, settings.SceneRevision);
    }

    private async Task RenamePlateAsync(int index)
    {
        if (!PlateEditingAvailable || index >= editor.Plates.Count) return;
        var snapshot = editor.Document.Snapshot();
        var input = new TextBox { Text = editor.Plates[index].Name, Watermark = LocalText.Get("Plate name") };
        var dialog = new Window { Title = LocalText.Get("Rename plate"), Width = 380, SizeToContent = SizeToContent.Height,
            CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var ok = new Button { Content = LocalText.Get("OK"), IsDefault = true };
        var cancel = new Button { Content = LocalText.Get("Cancel"), IsCancel = true };
        ok.Click += (_, _) => dialog.Close(input.Text ?? ""); cancel.Click += (_, _) => dialog.Close();
        dialog.Content = new StackPanel { Margin = new Thickness(16), Spacing = 12, Children = { input,
            new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, HorizontalAlignment = HorizontalAlignment.Right, Children = { ok, cancel } } } };
        var name = await ShowWorkspaceDialogAsync<string?>(dialog);
        if (name is not null && editor.Document.Revision == snapshot.Revision) await RunPlateEditAsync(() => RenamePlate(index, name));
    }
    private async Task OpenPlateSettingsAsync(int index)
    {
        if (!PlateSettingsAvailable) return;
        var captured = editor.GetPlateSettings(index);
        if (!captured.IsSuccess || captured.Value is not { } settings)
        { await ShowError(captured.ErrorCode, captured.Message, operation: SceneOperation.Plate); return; }
        var snapshot = editor.Document.Snapshot();
        KernelResult<IReadOnlyList<OptionDefinition>> schema;
        busy = true; UpdateAvailability();
        try { schema = await (OptionSchemaSource ?? (keys => editor.GetOptionSchemaAsync(keys)))(["curr_bed_type"]); }
        catch (Exception ex) { schema = new(ErrorCode.InternalError, null, ex.Message); }
        finally { busy = false; UpdateAvailability(); }
        if (closing) return;
        if (editor.Document.Revision != settings.SceneRevision)
        { await ShowError(ErrorCode.Cancelled, "Scene changed while editing plate settings.", operation: SceneOperation.Plate); return; }
        if (!schema.IsSuccess)
        { await ShowError(schema.ErrorCode, schema.Message, operation: SceneOperation.Plate); return; }
        var beds = schema.Value?.FirstOrDefault(x => x.Key == "curr_bed_type")?.Enum ?? [];
        var dialog = new PlateSettingsDialog(settings, beds, FilamentSlots.Colours(snapshot.ConfigurationJson), FilamentSlots.Count(snapshot.ConfigurationJson));
        var edit = await ShowWorkspaceDialogAsync<PlateSettingsEdit?>(dialog);
        if (edit is null || closing) return;
        if (!PlateSettingsAvailable || editor.Document.Revision != settings.SceneRevision)
        { await ShowError(ErrorCode.Cancelled, "Scene changed while editing plate settings.", operation: SceneOperation.Plate); return; }
        KernelResult result;
        busy = true; UpdateAvailability();
        try { result = await editor.SetPlateSettingsAsync(index, edit, settings.SceneRevision); }
        catch (Exception ex) { result = new(ErrorCode.InternalError, ex.Message); }
        finally { busy = false; }
        if (closing) return;
        if (result.IsSuccess) { RefreshScene(); status.Text = ""; }
        else { UpdateAvailability(); await ShowError(result.ErrorCode, result.Message, operation: SceneOperation.Plate); }
    }
}
