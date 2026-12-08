using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Vela.Application;
using Vela.Application.Device;
using Vela.Application.FilamentSync;
using Vela.Contracts;
namespace Vela.Desktop;

// Filament section entry "Sync Filament Information" and its flow: printer connected (the device monitor, read-only; no other
// network access), heads with filament, the dialog (an empty plate goes straight to 直接覆盖 without it), then the project slots
// take the heads' presets and colours.
public sealed partial class MainWindow
{
    internal const string SyncFilamentText = "Sync Filament Information";
    internal const string SyncNoPrinterText = "No printer is connected. Please connect your U1 from the Device page before syncing.";
    internal const string SyncNoFilamentText = "No filaments detected on the printer. Please preload the filaments before syncing.";
    internal const string SyncDoneText = "Filament types and colors have been successfully synced from the printer.";
    internal const string SyncConnectingText = "Connecting to the printer…";
    // Every way a sync can end without syncing says why.
    internal const string SyncBusyText = "Filaments cannot be synced while the project is busy. Please try again when it has finished.";
    internal const string SyncProjectChangedText = "The project changed while syncing. Nothing was synced; please try again.";
    internal const string SyncPrinterChangedText = "The printer's filaments changed while syncing. Nothing was synced; please try again.";
    internal const string SyncNothingText = "The sync leaves no filament slot. Nothing was synced.";
    internal const string SyncNoPresetsText = "Printer presets are unavailable. Nothing was synced.";

    internal TimeSpan FilamentSyncConnectTimeout { get; set; } = TimeSpan.FromSeconds(10);
    internal Func<FilamentSyncRequest, Task<FilamentSyncChoice?>>? FilamentSyncDialogAction { get; set; }
    internal Func<string, bool, Task>? FilamentSyncNoticeAction { get; set; }
    internal Task? FilamentSyncOperation { get; private set; }
    private Button? filamentSyncButton;
    private bool filamentSyncEditable;
    private string? filamentSyncAvailability;

    private Button FilamentSyncButton(bool editable)
    {
        filamentSyncEditable = editable;
        var button = HeaderTool("FilamentSync", "sync_filament", LocalText.Get(SyncFilamentText), false);
        button.Click += (_, _) => { if (FilamentSyncOperation is not { IsCompleted: false }) FilamentSyncOperation = SyncFilamentsAsync(); };
        filamentSyncButton = button;
        filamentSyncAvailability = null;
        UpdateFilamentSyncButton();
        return button;
    }

    /// <summary>Enabled with a printer address whose monitor is connected (or not started yet: the click connects); disabled without an
    /// address, while the monitor cannot reach the printer, or while the list cannot change.</summary>
    internal (bool Enabled, string Tip) FilamentSyncState()
    {
        if (!filamentSyncEditable || busy || closing) return (false, LocalText.Get(SyncFilamentText));
        var monitor = deviceMonitor;
        if (monitor is null) return LoadDeviceAddress() is null ? (false, LocalText.Get(SyncNoPrinterText)) : (true, LocalText.Get(SyncFilamentText));
        return monitor.Current is { Connection: DeviceConnectionState.Connected, Status: not null }
            ? (true, LocalText.Get(SyncFilamentText)) : (false, LocalText.Get(SyncNoPrinterText));
    }

    internal void UpdateFilamentSyncButton()
    {
        if (filamentSyncButton is not { } button) return;
        var (enabled, tip) = FilamentSyncState();
        var key = enabled + "|" + tip;
        if (key == filamentSyncAvailability) return;
        filamentSyncAvailability = key;
        button.IsEnabled = enabled;
        ToolTip.SetTip(button, tip);
    }

    /// <summary>The sync flow. The live colour preview of the Prepare view ends with the flow: after a sync the scene already has the new
    /// colours, otherwise the old ones return.</summary>
    internal async Task SyncFilamentsAsync()
    {
        try { await SyncFilamentsFlowAsync(); }
        // The click does not await this task: a failure must not vanish with it. A command-line flow stopped for an unanswered dialog is
        // already in the log.
        catch (OperationCanceledException) when (Cli.CliCall.Current?.NeedsAnswer is not null) { }
        catch (Exception ex) when (!closing)
        {
            Vela.Application.Diagnostics.AppLog.Warning("filament-sync", "sync failed: " + ex);
            ReportPresentationError(new(ErrorCode.InternalError, ex.Message));
        }
        finally { syncPreviewDialog = null; if (syncColourPreview) PreviewSyncColours(null); }
    }

    private bool syncColourPreview;
    /// <summary>The dialog the Prepare view previews; a late recolour (its thumbnail finishing) after the flow is ignored.</summary>
    private FilamentSyncDialog? syncPreviewDialog;

    /// <summary>While the sync dialog is open the Prepare view shows the "after sync" colours (index = 0-based filament slot). Only the
    /// viewport changes; the project is untouched until Sync Now. Null puts the project's colours back. Recolouring must not hold the UI
    /// thread: the colours go to the viewport as a palette the shader applies per draw range, with no mesh, bounds or vertex buffer
    /// rebuild.</summary>
    internal void PreviewSyncColours(IReadOnlyList<string>? colours)
    {
        if (closing) return;
        syncColourPreview = colours is not null;
        viewport.SetPalette(colours is null ? null : SyncPalette(colours, VisiblePaintTarget == PaintTarget.Color));
    }

    /// <summary>"#RRGGBB" per 0-based slot -> the viewport palette: meshes by slot, colour paint state s by slot s - 1. A slot without a
    /// colour keeps its drawn colour.</summary>
    internal static Vela.Rendering.ScenePalette SyncPalette(IReadOnlyList<string> colours, bool colourPaint)
    {
        var slots = new uint?[colours.Count];
        for (var slot = 0; slot < colours.Count; slot++)
            if (FilamentSlots.IsColour(colours[slot]))
            {
                var (r, g, b) = FilamentSyncAlgorithm.MainColour(colours[slot]);
                slots[slot] = (uint)r << 16 | (uint)g << 8 | b;
            }
        return new(slots, colourPaint ? [null, .. slots] : []);
    }

    internal FilamentSyncDialog CreateFilamentSyncDialog(FilamentSyncRequest request)
    {
        var dialog = new FilamentSyncDialog(request);
        syncPreviewDialog = dialog;
        dialog.MappedColoursChanged += colours => { if (syncPreviewDialog == dialog) PreviewSyncColours(colours); };
        PreviewSyncColours(dialog.MappedColours);
        return dialog;
    }

    private async Task SyncFilamentsFlowAsync()
    {
        if (closing) return;
        if (busy) { await SyncNotice(LocalText.Get(SyncBusyText), offerConnect: false); return; }
        var status = await ConnectedStatusAsync();
        if (closing) return;
        if (status is null) { await SyncNotice(LocalText.Get(SyncNoPrinterText), offerConnect: true); return; }
        var machine = FilamentSyncService.MachineEntries(status);
        if (!FilamentSyncService.HasFilament(machine)) { await SyncNotice(LocalText.Get(SyncNoFilamentText), offerConnect: false); return; }
        var snapshot = editor.Document.Snapshot();
        var design = FilamentSyncService.DesignEntries(snapshot.ConfigurationJson);
        DeviceRecipeLibrary? targetLibrary = null;
        FilamentSyncChoice? choice;
        // An empty plate syncs straight away in 直接覆盖.
        if (snapshot.Geometry is not { Meshes.Count: > 0 }) choice = new(FilamentSyncMode.Overwrite, [], false);
        else
        {
            var mixed = await editor.GetMixedFilamentsAsync();
            if (closing) return;
            if (editor.Document.Revision != snapshot.Revision) { await SyncNotice(LocalText.Get(SyncProjectChangedText), offerConnect: false); return; }
            if (machine.Count == 4 && machine.All(m => !m.IsNone) && mixed.IsSuccess && mixed.Value is { PhysicalCount: 4 })
            {
                if (!await EnsureDeviceRecipeLibraryAsync(editor, machine) || deviceRecipeLibrary is not { } library) return;
                targetLibrary = library;
                // Source virtual recipes belong to the model too. Keep their original colours and identities on the reference side; device recipes
                // form a separate target palette.
                design = design.Concat(mixed.Value.Recipes.Where(r => r.Enabled && !r.Deleted).OrderBy(r => r.VirtualId)
                    .Select(r => new FilamentSyncEntry(r.VirtualId - 1, LocalText.Get("Model recipe") + " " + r.VirtualId,
                        LocalText.Get("Mixed filament"), r.DisplayColor))).ToArray();
            }
            var request = new FilamentSyncRequest(design, machine, SyncPlates(snapshot),
                MixedRecipes: targetLibrary?.State.Recipes.Where(r => r.Enabled && !r.Deleted).ToArray()
                    ?? (mixed.IsSuccess ? mixed.Value?.Recipes.Where(r => r.Enabled && !r.Deleted).ToArray() : null));
            choice = await (FilamentSyncDialogAction ?? (r => { var dialog = CreateFilamentSyncDialog(r); return ShowModal((dialog.Window, dialog.Result)); }))(request);
        }
        if (choice is null || closing) return;
        var latest = editor.Document.Snapshot();
        if (targetLibrary is { } deviceLibrary && choice.Mode == FilamentSyncMode.Mapping)
        {
            if (latest.ContentKey != snapshot.ContentKey || latest.Revision != snapshot.Revision || !DeviceLibraryIsCurrent(deviceLibrary, editor))
            { ReportPresentationError(new(ErrorCode.Cancelled, LocalText.Get("Nozzle filaments changed. Reopen the device recipe library."))); return; }
            var devicePrinter = CurrentPrinterName(snapshot);
            var names = deviceLibrary.Sources.Select(m => FilamentSyncService.ResolvePreset(presetCatalog, devicePrinter, m.Name, m.Type)).ToArray();
            if (names.Any(string.IsNullOrWhiteSpace))
            { ReportPresentationError(new(ErrorCode.ConfigurationInvalid, LocalText.Get("A compatible preset is required for every nozzle filament."))); return; }
            var assignments = new Dictionary<int, int>();
            for (var i = 0; i < design.Count; i++)
            {
                if (choice.RecipeAssignments?.TryGetValue(i + 1, out var virtualId) == true) assignments[design[i].Index + 1] = virtualId;
                else if (i < choice.Chosen.Count && !choice.Chosen[i].IsNone) assignments[design[i].Index + 1] = choice.Chosen[i].Index + 1;
                else { ReportPresentationError(new(ErrorCode.InvalidArgument, LocalText.Get("Assign a filament to every source slot before syncing."))); return; }
            }
            busy = true; UpdateAvailability();
            KernelResult result;
            try
            {
                result = await editor.SynchronizeMixedFilamentLibraryAsync(new(names.Select(n => n!).ToArray(),
                    deviceLibrary.Sources.Select(m => m.Colour).ToArray(), deviceLibrary.State.Definitions, assignments), snapshot.Revision);
            }
            catch (Exception ex) { result = new(ErrorCode.InternalError, ex.Message); }
            finally { busy = false; }
            if (closing) return;
            RefreshScene();
            if (!result.IsSuccess) ReportPresentationError(result); else this.status.Text = LocalText.Get(SyncDoneText);
            return;
        }
        if (choice.RecipeAssignments is { Count: > 0 } recipeAssignments)
        {
            // A virtual choice changes model references, never the four physical nozzle/preset slots. The dialog makes this mode exclusive
            // with physical synchronisation; commit the whole mapping once.
            if (latest.ContentKey != snapshot.ContentKey || latest.Revision != snapshot.Revision)
            { ReportPresentationError(new(ErrorCode.Cancelled, LocalText.Get("The mixed recipe has changed. Reopen the editor."))); return; }
            busy = true; UpdateAvailability();
            KernelResult result;
            try { result = await editor.ApplyMixedFilamentMappingAsync(recipeAssignments, snapshot.Revision); }
            catch (Exception ex) { result = new(ErrorCode.InternalError, ex.Message); }
            finally { busy = false; }
            if (closing) return;
            RefreshScene();
            if (!result.IsSuccess) ReportPresentationError(result);
            return;
        }
        // The project may have changed while the dialog was open: plan on the latest slots.
        var latestDesign = FilamentSyncService.DesignEntries(latest.ConfigurationJson);
        var chosen = choice.Mode == FilamentSyncMode.Mapping && choice.Chosen.Count != latestDesign.Count
            ? FilamentSyncService.AutoMatch(latestDesign, machine) : choice.Chosen;
        var plan = FilamentSyncService.Plan(choice.Mode, latestDesign, machine, chosen, choice.AddUnused);
        // The number of filaments cannot be reduced to zero (the original returns silently; here it says so).
        if (plan.Slots.Count == 0) { await SyncNotice(LocalText.Get(SyncNothingText), offerConnect: false); return; }
        if (latest.ProjectAuthority is not null) { await ApplyProjectSyncAsync(latest, plan); return; }
        if (latest.Presets is null) { await SyncNotice(LocalText.Get(SyncNoPresetsText), offerConnect: false); return; }
        var printer = latest.Presets.Request.Printer;
        var edit = FilamentSyncService.ModelEdit(latest.Presets.Request, latest.ConfigurationJson, presetCatalog, plan,
            FilamentSlots.Maximum(presetCatalog, printer, latest.ConfigurationJson));
        // Only colours change: the parameter edits stay without asking; another preset asks keep / discard first.
        if (edit.Selection.Filaments.SequenceEqual(latest.Presets.Request.Filaments, StringComparer.Ordinal))
            await CommitFilamentSlotsAsync(edit, true, LocalText.Get(SyncDoneText));
        else await SwitchWithEditsAsync(LocalText.Get(SwitchFilamentTitle), latest, carry => CommitFilamentSlotsAsync(edit, carry, LocalText.Get(SyncDoneText)));
    }

    internal static (Window Window, Task<FilamentSyncChoice?> Result) BuildFilamentSyncDialog(FilamentSyncRequest request)
    {
        var dialog = new FilamentSyncDialog(request);
        return (dialog.Window, dialog.Result);
    }

    /// <summary>The plates of the previews: model mode has one plate; a complete project shows its current plate under its own number.</summary>
    private IReadOnlyList<FilamentSyncPlate> SyncPlates(SceneSnapshot snapshot)
    {
        var meshes = (snapshot.Geometry?.Meshes ?? []).Where(m => m.IsModelPart).ToArray();   // printed parts only
        var overlays = editor.PaintOverlays();
        var number = 1;
        if (snapshot.ProjectAuthority is { } authority && authority.Summary.TryGetProperty("plates", out var plates) && plates.ValueKind == JsonValueKind.Array)
        {
            var i = 0;
            foreach (var p in plates.EnumerateArray())
            {
                i++;
                if (p.TryGetProperty("id", out var id) && id.TryGetUInt64(out var value) && value == authority.ActivePlateId) { number = i; break; }
            }
        }
        return [new(number, () => Task.Run<FilamentSlotRaster?>(() => FilamentSyncPreview.Rasterize(meshes, overlays, FilamentSyncDialog.RightPreview)))];
    }

    /// <summary>The monitor's status once connected; starts the monitor of the saved address when it is not running (the same read-only
    /// polling the Device tab starts) and waits for it.</summary>
    private async Task<PrinterStatusSnapshot?> ConnectedStatusAsync()
    {
        if (deviceMonitor is null)
        {
            if (LoadDeviceAddress() is not { } address) return null;
            RestartDeviceMonitor(address);
            status.Text = LocalText.Get(SyncConnectingText);
        }
        var deadline = DateTime.UtcNow + FilamentSyncConnectTimeout;
        while (!closing)
        {
            if (deviceMonitor?.Current is { Connection: DeviceConnectionState.Connected, Status: { } current }) { status.Text = ""; return current; }
            if (deviceMonitor is null || DateTime.UtcNow > deadline) break;
            await Task.Delay(100);
        }
        status.Text = "";
        return null;
    }

    private Task SyncNotice(string text, bool offerConnect) =>
        (FilamentSyncNoticeAction ?? ((t, connect) => ShowModal(BuildSyncNotice(t, connect, ShowDevicePage))))(text, offerConnect);

    /// <summary>The message, "Connect Now" (to the Device page) / "Later", or "Got it".</summary>
    internal static Window BuildSyncNotice(string text, bool offerConnect, Action connect)
    {
        var window = new Window { Title = LocalText.Get(SyncFilamentText), Name = "FilamentSyncNotice", Width = 420, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = ShellStyles.SourceFont, FontSize = 12 };
        var panel = new StackPanel { Margin = new Thickness(20), Spacing = 16 };
        panel.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Name = "FilamentSyncNoticeText" });
        var buttons = ShellStyles.DialogButtonRow(8);
        if (offerConnect)
        {
            var now = new Button { Content = LocalText.Get("Connect Now"), IsDefault = true, Name = "FilamentSyncConnectNow" };
            now.Click += (_, _) => { window.Close(); connect(); };
            var later = new Button { Content = LocalText.Get("Later"), IsCancel = true, Name = "FilamentSyncLater" };
            later.Click += (_, _) => window.Close();
            buttons.Children.Add(now); buttons.Children.Add(later);
        }
        else
        {
            var ok = new Button { Content = LocalText.Get("Got it"), IsDefault = true, IsCancel = true, Name = "FilamentSyncGotIt" };
            ok.Click += (_, _) => window.Close();
            buttons.Children.Add(ok);
        }
        panel.Children.Add(buttons);
        window.Content = panel;
        return window;
    }

    /// <summary>Complete project: slots added for the other heads, slots folded by 直接覆盖 removed onto their remap target, the changed
    /// presets (asking once when a changed slot has edits), then the colours as one edit. Several history steps: the project paths
    /// have no batch.</summary>
    private async Task ApplyProjectSyncAsync(SceneSnapshot snapshot, FilamentSyncPlan plan)
    {
        if (closing) return;
        if (busy) { await SyncNotice(LocalText.Get(SyncBusyText), offerConnect: false); return; }
        var count = FilamentSlots.Count(snapshot.ConfigurationJson);
        var printer = CurrentPrinterName(snapshot);
        var slots = FilamentSyncService.Effective(plan, count, FilamentSlots.Maximum(presetCatalog, printer, snapshot.ConfigurationJson));
        if (slots is null) { await SyncNotice(LocalText.Get(SyncNothingText), offerConnect: false); return; }
        var names = Config("filament_settings_id").Split(';', StringSplitOptions.TrimEntries).Select(x => x.Trim('"')).ToArray();
        var presets = slots.Select((s, i) => FilamentSyncService.ResolvePreset(presetCatalog, printer, s.Name, s.Type)).ToArray();
        var changed = Enumerable.Range(0, Math.Min(count, slots.Count)).Where(i => presets[i] is { } p && (i >= names.Length || names[i] != p)).ToArray();
        var keep = false;
        foreach (var i in changed)
            if (await editor.ProjectSlotHasEditsAsync(i))
            {
                var answer = await AskKeepEditsAsync(LocalText.Get(SwitchFilamentTitle), editor.Document.Snapshot());
                if (answer == HeadChangeChoice.Cancel) { RefreshScene(); return; }
                keep = answer == HeadChangeChoice.Keep;
                break;
            }
        busy = true; UpdateAvailability();
        KernelResult result = new(ErrorCode.Success);
        try
        {
            for (var i = count; i < slots.Count && result.IsSuccess; i++)
                result = await (ProjectFilamentCountCommitter is { } add ? add(null) : editor.AddProjectFilamentAsync(Hex(slots[i].Colour), presets[i]));
            for (var i = count - 1; i >= slots.Count && result.IsSuccess; i--)
                result = await (ProjectFilamentCountCommitter is { } remove ? remove(i) : editor.RemoveProjectFilamentAsync(i, plan.Remap is { } r && i + 1 < r.Count && r[i + 1] > 0 ? r[i + 1] - 1 : -1));
            foreach (var i in changed)
            {
                if (!result.IsSuccess) break;
                result = await (ProjectFilamentPresetCommitter ?? ((s, p, k) => editor.SetProjectFilamentPresetAsync(s, p, k)))(i, presets[i]!, keep);
            }
            if (result.IsSuccess)
            {
                var colours = string.Join(';', slots.Select(s => Hex(s.Colour)));
                result = await (ParameterCommitter ?? (changes => editor.SetParametersAsync(changes)))(new Dictionary<string, string> { ["filament_colour"] = colours });
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException) { result = new(ErrorCode.WorkerExited, ex.Message); }
        finally { busy = false; }
        if (closing) return;
        RefreshScene();
        if (!result.IsSuccess) { status.Text = result.ErrorCode + ": " + result.Message; await ShowError(result.ErrorCode, result.Message); return; }
        status.Text = LocalText.Get(SyncDoneText);
    }

    private static string Hex(string colour)
    {
        var (r, g, b) = FilamentSyncAlgorithm.MainColour(colour);
        return "#" + r.ToString("X2", CultureInfo.InvariantCulture) + g.ToString("X2", CultureInfo.InvariantCulture) + b.ToString("X2", CultureInfo.InvariantCulture);
    }
}
