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

    private Control CreateAddPlateButton()
    {
        addPlateButton = Tool("toolbar_add_plate", "Add plate", enabled: true, size: 32);
        addPlateButton.Name = "AddPlateButton";
        addPlateButton.Click += (_, _) => { if (CloseOtherModelTools(retry: () => PreparePlateOperation = RunPlateEditAsync(() => editor.AddPlateAsync()))) PreparePlateOperation = RunPlateEditAsync(() => editor.AddPlateAsync()); };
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
        && editor.Document.Snapshot() is { ProjectAuthority: null, Geometry: not null } && EngineReason("model-plate-op") is null;

    // Arranging one plate also works on complete projects; the other plate edits stay model-only.
    private bool PlateArrangeAvailable => !closing && !busy && !IsPreviewMode && !PaintModeActive && !CutToolActive
        && editor.Document.Snapshot() is { } snapshot && (snapshot.ProjectAuthority is not null || snapshot.Geometry is not null) && EngineReason(ArrangeProtocol.Command, ProjectWorkflowProtocol.ArrangeCommand) is null;

    private bool PlateSettingsAvailable => !closing && !busy && !IsPreviewMode && !PaintModeActive && !CutToolActive
        && editor.Document.Snapshot() is { } snapshot && (snapshot.ProjectAuthority is not null || snapshot.Geometry is not null);

    private void RefreshPreparePlateControls()
    {
        if (preparePlateControls is null) return;
        var plates = editor.Plates; var editable = PlateEditingAvailable; var arrangeable = PlateArrangeAvailable;
        if (addPlateButton is not null)
        {
            addPlateButton.IsEnabled = editable && plates.Count < PlateOpProtocol.MaximumPlates;
            ToolTip.SetTip(addPlateButton, LocalText.Get(plates.Count >= PlateOpProtocol.MaximumPlates ? EditorSession.PlateLimitReached : "Add plate"));
        }
        if (closing || IsPreviewMode || viewport.BedBounds is not { } bed || plates.Count == 0)
        { viewport.SetPlateControls(null, []); plateSurfaceSignature = null; return; }
        var signature = editable + ":" + arrangeable + ":" + PlateSettingsAvailable + ":" + busy + ":" + PaintModeActive + ":" + LocalText.Get("Plate") + ":" + bed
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
            Icon("plate_close", "Delete plate", PlateSurfaceAction.Delete, editable && plates.Count > 1 && plate.Members.Count == 0);
            Icon("plate_orient", "Auto orient objects on this plate", PlateSurfaceAction.Orient, editable && !plate.Locked && plate.Members.Count > 0);
            Icon("plate_arrange", "Arrange objects on this plate", PlateSurfaceAction.Arrange, arrangeable && !plate.Locked && plate.Members.Count > 0);
            Icon(plate.Locked ? "plate_locked" : "plate_unlocked", plate.Locked ? "Unlock plate" : "Lock plate", PlateSurfaceAction.Lock, editable);
            Icon("plate_settings", "Plate Settings", PlateSurfaceAction.Settings, PlateSettingsAvailable);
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
                    atlas.AddIcon("toolbar_add_plate.svg", editable), editable, LocalText.Get("Add plate"), -1));

            void Icon(string asset, string label, PlateSurfaceAction action, bool enabled)
            {
                var top = maxY + oy - gapTop - row++ * (size + gapY);
                var tip = LocalText.Get(label);
                if (busy) tip += "\n" + LocalText.Get("An operation is running. Please wait.");
                else if (!editable && action is not (PlateSurfaceAction.Settings or PlateSurfaceAction.Arrange) && editor.Document.Snapshot().ProjectAuthority is not null) tip += "\n" + LocalText.Get(EditorSession.ProjectPlateEditUnsupported);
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
        if (!item.Enabled || !(item.Action switch { PlateSurfaceAction.Settings => PlateSettingsAvailable, PlateSurfaceAction.Arrange => PlateArrangeAvailable, _ => PlateEditingAvailable })) return;
        var index = item.Plate;
        Vela.Application.Diagnostics.AppLog.Info("plates", "plate " + (index + 1) + " action " + item.Action);
        PreparePlateOperation = item.Action switch
        {
            PlateSurfaceAction.Delete => RunPlateEditAsync(() => editor.DeletePlateAsync(index)),
            PlateSurfaceAction.Orient => RunPlateEditAsync(() => editor.OrientPlateAsync(index), "Auto-orienting..."),
            PlateSurfaceAction.Arrange => RunArrangeAsync(ArrangeScope.Plate, index),
            PlateSurfaceAction.Lock => RunPlateEditAsync(() => editor.LockPlateAsync(index, !editor.Plates[index].Locked)),
            PlateSurfaceAction.Rename => RenamePlateAsync(index),
            PlateSurfaceAction.MoveFront => RunPlateEditAsync(() => editor.MovePlateAsync(index, 0)),
            PlateSurfaceAction.Add => RunPlateEditAsync(() => editor.AddPlateAsync()),
            PlateSurfaceAction.Settings => OpenPlateSettingsAsync(index),
            _ => Task.CompletedTask
        };
    }

    private async Task RunPlateEditAsync(Func<Task<KernelResult<PlateOpOutcome>>> edit, string? operationText = null)
    {
        if (!PlateEditingAvailable) return;
        var timer = System.Diagnostics.Stopwatch.StartNew();
        busy = true; UpdateAvailability();
        KernelResult<PlateOpOutcome> result;
        try { result = await SceneWorkAsync(operationText ?? ApplyingEditText, edit, r => r.IsSuccess); }
        catch (Exception ex) { result = new(ErrorCode.InternalError, null, ex.Message); }
        finally { busy = false; }
        if (closing) return;
        if (result.IsSuccess) { ApplySceneChange(); status.Text = operationText is null ? "" : LocalText.Get("Auto-orienting done."); }
        else { UpdateAvailability(); await ShowError(result.ErrorCode, result.Message, operation: operationText is null ? SceneOperation.Plate : SceneOperation.Orient); }
        Vela.Application.Diagnostics.AppLog.Info("plates", $"plate edit UI completed in {timer.ElapsedMilliseconds} ms; {result.ErrorCode}");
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
        if (name is not null && editor.Document.Revision == snapshot.Revision) await RunPlateEditAsync(() => editor.RenamePlateAsync(index, name));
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
