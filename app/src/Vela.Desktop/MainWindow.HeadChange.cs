using System.Globalization;
using System.Text;
using Avalonia.Controls;
using Vela.Application;
using Vela.Application.Device;
using Vela.Application.Device.Agents;
using Vela.Application.Device.Control;
using Vela.Application.FilamentSync;
using Vela.Application.Upload;
using Vela.Desktop.Device;
using Vela.Desktop.Notifications;
namespace Vela.Desktop;

/// <summary>Other heads for the print running now (D-DEV-007): the device page's button opens the sync window in its second use, where
/// changes are planned for now or for a layer; the printer's <see cref="HeadChangeRunner"/> makes them. Also the notice that the printer
/// took another head by itself when one ran out.</summary>
public sealed partial class MainWindow
{
    internal const string HeadChangeTitle = "Change Heads";
    internal static HeadChangeStore HeadChanges { get; set; } = HeadChangeStore.Default();
    internal Task? HeadChangeTask { get; private set; }
    /// <summary>The one open panel, whichever window opened it.</summary>
    internal static FilamentSyncDialog? OpenHeadChangeDialog { get; private set; }
    private static MainWindow? headChangeOwner;
    /// <summary>Test seam: shows the dialog. Default: modal over the workspace.</summary>
    internal Func<FilamentSyncDialog, Task>? HeadChangeDialogHost { get; set; }
    private IReadOnlyList<PrintJobFilament> headChangeFilaments = [];
    private string? headChangeFile;
    private double headChangeTop;
    private string? headRefilledClosed, headRefilledShown, headPlanCard;
    private HeadChangeRunner? headChangeRunner;

    private static int HeadOf(PrinterStatusSnapshot status, int filament) => filament < status.ExtruderMap.Length ? status.ExtruderMap[filament] : filament;

    private void ShowHeadChange()
    {
        if (OpenHeadChangeDialog is { } open) { open.Window.Activate(); return; }
        if (HeadChangeTask is not { IsCompleted: false }) HeadChangeTask = OpenHeadChangeAsync();
    }

    private async Task OpenHeadChangeAsync()
    {
        if (closing || deviceMonitor is not { } monitor || sharedDevice is not { Changes: { } changes } connection || monitor.Current.Status is not { } status
            || !DevicePage.HeadChangeAvailable(status).Allowed) return;
        var file = status.Filename!;
        var filaments = await PrintedFilamentsAsync(monitor.Address, file, status.FileSize ?? 0);
        if (closing || !ReferenceEquals(deviceMonitor, monitor) || monitor.Current.Status is not { } now || now.Filename != file) return;
        if (filaments.Count == 0) { devicePage?.SetCommandStatus(LocalText.Get("The colors of this file could not be read from the printer."), true); return; }
        headChangeFilaments = filaments; headChangeFile = file;
        var (plates, parts) = HeadChangePlate(file);
        headChangeTop = await Task.Run(() => ModelTop(parts));
        if (closing || !ReferenceEquals(deviceMonitor, monitor)) return;
        // Opened in another window meanwhile.
        if (OpenHeadChangeDialog is { } open) { open.Window.Activate(); return; }
        var assignments = filaments.Select(f => new HeadAssignment(f.Index, f.Type, HeadOf(now, f.Index))).ToArray();
        var request = new FilamentSyncRequest([.. filaments.Select((f, i) => new FilamentSyncEntry(i, "", f.Type, Hex(f.Color)))], FilamentSyncService.MachineEntries(now), plates)
        {
            HeadChange = new(assignments, HeadChangeViewOf(now, changes.State), (card, head) => HeadChangeProblem(monitor, card, head),
                task => changes.Add(file, assignments, task) is { } refusal ? DeviceControlPanel.RefusalText(refusal) : null,
                layer => changes.Remove(layer), changes.Retry, () => ResumeForHeadChangeAsync(monitor, file), plates.Count > 0 ? LayerBottom : null),
        };
        var dialog = new FilamentSyncDialog(request);
        OpenHeadChangeDialog = dialog; headChangeOwner = this;
        // While the user chooses, the app's own refill keeps its hands off.
        using var hold = connection.Refill?.Hold();
        RenderHeadChange(monitor.Current);
        RefreshSharedDevicePresentation();   // the status is read at the device page's rate while the window is open
        try
        {
            if (HeadChangeDialogHost is { } host) await host(dialog); else await ShowWorkspaceDialogAsync(dialog.Window);
        }
        finally { OpenHeadChangeDialog = null; headChangeOwner = null; if (!closing) RefreshSharedDevicePresentation(); }
    }

    /// <summary>The filaments the file uses: from the print history for a print sent by this app, else from the end of the file on the
    /// printer.</summary>
    private async Task<IReadOnlyList<PrintJobFilament>> PrintedFilamentsAsync(PrinterAddress address, string file, long size)
    {
        var name = file[(file.LastIndexOf('/') + 1)..];
        if (PrintHistory.Items.FirstOrDefault(e => e.PrinterKey == address.PrinterKey && e.RemoteFileName == name) is { Filaments.IsDefaultOrEmpty: false } entry)
            return [.. entry.Filaments.Select(f => new PrintJobFilament(f.Index, f.Type, f.Color, f.Grams, 0)).OrderBy(f => f.Index)];
        try
        {
            using var printer = PrinterAgents.For(address).CreateFileLookup(address);
            int count = (int)Math.Min(size, 1024 * 1024);
            if (count <= 0 || await printer.ReadPieceAsync(file, size - count, count) is not { } tail) return [];
            return [.. PrintJobSummary.Parse("", Encoding.UTF8.GetString(tail), 0).UsedFilaments];
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or IOException or InvalidOperationException)
        {
            Vela.Application.Diagnostics.AppLog.Warning("head-change", "file on the printer not read: " + ex.Message);
            return [];
        }
    }

    private static bool IsSliceOf(SliceSnapshot? slice, string file) => slice is not null && PrintTimeTableStore.JobKeyOf(file) == PrintTimeTableStore.JobKeyOf(slice.Preview.JobId);

    /// <summary>The preview shows the plate being printed, and only that one, whichever plate the workspace shows; nothing when the printing
    /// file is no current slice of the open project.</summary>
    internal (IReadOnlyList<FilamentSyncPlate> Plates, IReadOnlyList<Vela.Contracts.RenderMesh> Parts) HeadChangePlate(string file)
    {
        var printed = editor.PlateResults.FirstOrDefault(r => IsSliceOf(r.Slice, file))?.Plate;
        if (printed is null && !IsSliceOf(editor.CurrentSlice, file)) return ([], []);
        var parts = editor.PlateMeshes(editor.Document.Snapshot(), printed?.Index);
        return parts.Count > 0 ? ([SyncPlate((printed?.Index ?? 0) + 1, parts)], parts) : ([], []);
    }

    /// <summary>Where a layer (1-based) begins, in mm: from the slice's own layers, else by the share of the layers.</summary>
    private double LayerBottom(int layer)
    {
        if (layer <= 1) return 0;
        int? total = deviceMonitor?.Current.Status?.TotalLayers;
        if (headChangeFile is { } file && IsSliceOf(editor.CurrentSlice, file) && viewport.PreviewSummary is { } summary && summary.TryGetProperty("layersZ", out var tops) && tops.ValueKind == System.Text.Json.JsonValueKind.Array && tops.GetArrayLength() == total)
            return tops[Math.Min(layer - 1, tops.GetArrayLength()) - 1].GetDouble();
        return total is > 0 and var layers ? headChangeTop * Math.Min(layer - 1, layers) / layers : 0;
    }

    /// <summary>Height of the plate's parts in mm.</summary>
    private static double ModelTop(IReadOnlyList<Vela.Contracts.RenderMesh> meshes)
    {
        double top = 0;
        foreach (var mesh in meshes)
        {
            if (!mesh.IsModelPart) continue;
            var v = mesh.Mesh.Vertices.AsSpan(); var m = mesh.Transform;
            for (int i = 0; i + 2 < v.Length; i += 3) top = Math.Max(top, m[8] * v[i] + m[9] * v[i + 1] + m[10] * v[i + 2] + m[11]);
        }
        return top;
    }

    private string? HeadChangeProblem(IPrinterMonitor monitor, int card, int head)
    {
        if (card >= headChangeFilaments.Count || monitor.Current.Status is not { } status) return DeviceControlPanel.RefusalText(GateRefusal.Disconnected);
        var filament = headChangeFilaments[card];
        var refusal = HeadRefill.Check(status, filament.Type, HeadOf(status, filament.Index), head);
        return refusal == GateRefusal.None ? null : DeviceVisuals.HeadLabel(head) + ": " + DeviceControlPanel.RefusalText(refusal);
    }

    private async Task<string?> ResumeForHeadChangeAsync(IPrinterMonitor monitor, string file)
    {
        if (closing || !ReferenceEquals(deviceMonitor, monitor) || monitor.Current.Status?.Filename != file) return DeviceControlPanel.RefusalText(GateRefusal.JobChanged);
        var run = RunDeviceCommandAsync(DeviceCommand.Resume());
        DeviceCommandTask = run;
        return await run switch
        {
            null => DeviceControlPanel.RefusalText(GateRefusal.Disconnected),
            { Outcome: DeviceCommandOutcome.Sent } or { NoAnswer: true } => null,
            { Outcome: DeviceCommandOutcome.Refused } refused => DeviceControlPanel.RefusalText(refused.Refusal),
            var failed => string.Format(CultureInfo.CurrentCulture, LocalText.Get("The printer did not accept the command: {0}"), failed.Detail),
        };
    }

    private HeadChangeView HeadChangeViewOf(PrinterStatusSnapshot status, HeadChangeState? state)
    {
        bool mine = status.IsJobActive && status.Filename == headChangeFile || state is { Activity: HeadChangeActivity.Changing or HeadChangeActivity.Failed };
        return new(!mine, status.State == PrintJobState.Paused, status.CurrentLayer, status.TotalLayers, [.. headChangeFilaments.Select(f => HeadOf(status, f.Index))],
            FilamentSyncService.MachineEntries(status), state, HeadPlanProblem(status, state))
        { PausesByItself = status.PausesAtLayer is not null, Made = headChangeFile is { } file ? sharedDevice?.Changes?.MadeOf(file) ?? [] : [] };
    }

    /// <summary>Why the next planned change was not made, or could not be made with what the heads hold now.</summary>
    private static string? HeadPlanProblem(PrinterStatusSnapshot status, HeadChangeState? state)
    {
        if (state is null || state.Refusal == GateRefusal.None && state.Activity != HeadChangeActivity.Failed) return null;
        var why = state.Refusal != GateRefusal.None ? DeviceControlPanel.RefusalText(state.Refusal)
            : string.Format(CultureInfo.CurrentCulture, LocalText.Get("The printer did not accept the command: {0}"), state.Detail);
        if (state.Refusal is GateRefusal.FilamentNotLoaded or GateRefusal.OtherMaterial or GateRefusal.OtherNozzle && state.Task is { } task
            && task.Heads.FirstOrDefault(h => HeadRefill.Check(status, h.Type, HeadOf(status, h.Filament), h.Head) != GateRefusal.None) is { } bad) why = DeviceVisuals.HeadLabel(bad.Head) + ": " + why;
        return state.Activity == HeadChangeActivity.Failed ? why + "\n" + LocalText.Get("The print stays paused. Do not press Stop.") : why;
    }

    /// <summary>The open panel, the line under the progress and the notices follow the printer and its planned changes.</summary>
    private void RenderHeadChange(DeviceSnapshot? snapshot)
    {
        FollowHeadChanges();
        var status = snapshot is { Connection: DeviceConnectionState.Connected } ? snapshot.Status : null;
        var state = sharedDevice?.Changes?.State;
        if (OpenHeadChangeDialog is { } dialog && ReferenceEquals(headChangeOwner, this) && status is not null) dialog.UpdatePrint(HeadChangeViewOf(status, state));
        RenderHeadPlan(status, state);
        RenderHeadRefilled(status);
    }

    /// <summary>The runner reports between two readings of the printer too.</summary>
    private void FollowHeadChanges()
    {
        var changes = sharedDevice?.Changes;
        if (ReferenceEquals(changes, headChangeRunner)) return;
        if (headChangeRunner is { } before) before.Changed -= HeadChangesChanged;
        headChangeRunner = changes;
        if (changes is not null) changes.Changed += HeadChangesChanged;
    }

    private void HeadChangesChanged() => Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (!closing && IsPresentationActive) RenderHeadChange(deviceMonitor?.Current); });

    private void RenderHeadPlan(PrinterStatusSnapshot? status, HeadChangeState? state)
    {
        if (status is null) return;
        var problem = HeadPlanProblem(status, state);
        bool failed = state?.Activity == HeadChangeActivity.Failed;
        string? text = state?.Task is not { } task ? null
            : string.Format(CultureInfo.CurrentCulture, LocalText.Get(failed ? "The nozzle was not changed at layer {0}." : task.AtOnce || state.Activity != HeadChangeActivity.Waiting ? "Changing the nozzle…" : "Next change of nozzle: layer {0}, {1} planned."),
                task.AtOnce ? status.CurrentLayer : task.Layer, state.Schedule.Tasks.Length) + (problem is null ? "" : " " + problem);
        devicePage?.ShowHeadPlan(text, problem is not null);
        // Told where the user is, not only on the device page: before the layer comes, and when the print waits for them.
        var card = problem is null ? null : text;
        if (card == headPlanCard) return;
        headPlanCard = card;
        foreach (var old in Notifications.All.Where(n => n.Key == HeadPlanCard).ToArray()) Notifications.Close(old.Id);
        if (card is not null)
            Notifications.Push(new Notification
            {
                Kind = NotificationKind.Custom, Level = failed ? NotificationLevel.Error : NotificationLevel.Warning, Key = HeadPlanCard, DurationSeconds = 0, Text = card,
                Hypertext = LocalText.Get(HeadChangeTitle), Action = () => { ShowHeadChange(); return false; },
            });
    }

    private const string HeadPlanCard = "head-plan";

    /// <summary>The printer reports which head took over from an empty one, also from an earlier print: it counts only while a print runs
    /// and no colour is printed with the empty head any more.</summary>
    internal static (int Empty, int By)? HeadRefilled(PrinterStatusSnapshot? status)
    {
        if (status is not { IsJobActive: true } || status.RefilledBy.IsDefaultOrEmpty || status.ExtruderMap.IsDefaultOrEmpty) return null;
        for (int head = 0; head < status.RefilledBy.Length; head++)
            if (status.RefilledBy[head] != head && !status.ExtruderMap.Contains(head)) return (head, status.RefilledBy[head]);
        return null;
    }

    private void RenderHeadRefilled(PrinterStatusSnapshot? status)
    {
        var refilled = HeadRefilled(status);
        var key = refilled is { } r ? status!.Filename + "|" + r.Empty + ">" + r.By : null;
        if (key is not null && key == headRefilledClosed) { devicePage?.ShowHeadRefilled(null); return; }
        if (key is null) { if (status is null) return; headRefilledClosed = null; }
        var text = refilled is { } taken ? string.Format(CultureInfo.CurrentCulture, LocalText.Get("{0} ran out of filament. The printer went on with {1} by itself; the color can differ from the sliced one."),
            DeviceVisuals.HeadLabel(taken.Empty), DeviceVisuals.HeadLabel(taken.By)) : null;
        devicePage?.ShowHeadRefilled(text);
        if (key == headRefilledShown) return;
        headRefilledShown = key;
        foreach (var card in Notifications.All.Where(n => n.Key == HeadRefilledCard).ToArray()) Notifications.Close(card.Id);
        // It stays until it is closed or no longer true: the wrong colour goes on until someone acts.
        if (text is not null)
            Notifications.Push(new Notification
            {
                Kind = NotificationKind.Custom, Level = NotificationLevel.Warning, Key = HeadRefilledCard, DurationSeconds = 0, Text = text, Hypertext = LocalText.Get(HeadChangeTitle),
                Action = () => { ShowHeadChange(); return false; },
            });
    }

    private const string HeadRefilledCard = "head-refilled";

    private void CloseHeadRefilled()
    {
        headRefilledClosed = headRefilledShown;
        foreach (var card in Notifications.All.Where(n => n.Key == HeadRefilledCard).ToArray()) Notifications.Close(card.Id);
        devicePage?.ShowHeadRefilled(null);
    }
}
