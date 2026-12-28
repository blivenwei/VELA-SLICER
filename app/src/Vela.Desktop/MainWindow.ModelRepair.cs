using Avalonia.Threading;
using Vela.Application;
using Vela.Contracts;
using Vela.Desktop.Notifications;
namespace Vela.Desktop;

// "Fix model" of the object, part and multi-selection menus. The engine worker repairs the meshes through the Windows 3D
// printing repair service off the UI thread; the window shows the centred busy card, cancellable, one at a time, and at the end
// a notification: the repaired list, the failed list with the reasons, or "Repairing was canceled".
public sealed partial class MainWindow
{
    internal const string RepairingText = "Repairing model object";

    internal string? LastRepairNotice { get; private set; }

    internal const string RepairQueuedText = "Another operation is running. The repair starts when it finishes.";
    internal const string RepairNothingSelectedText = "Select the object to repair first.";
    internal const string RepairUnavailableText = "This engine cannot repair models.";
    /// <summary>The longest a queued repair waits for the running operation (a save, a slice) before it is dropped.</summary>
    internal static TimeSpan RepairQueueLimit { get; set; } = TimeSpan.FromMinutes(30);
    private long repairRequest;
    internal Func<CancellationToken, Task<KernelResult<RepairOutcome>>>? Repairer { get; set; }
    private bool repairRunning;

    /// <summary>The object info card's "(Repair)" link and the menu row. A request while another operation runs (a save, a slice, an
    /// arrange) waits for it (the selection must stay the same) and says so; one that cannot run at all says why.</summary>
    private async Task RepairFromMenuAsync()
    {
        if (closing || repairRunning) return;   // the running repair's card is on screen
        var selection = editor.Selection;
        if (!await RepairTurnAsync(() => editor.Selection.Items.SequenceEqual(selection.Items))) return;
        if (!editor.CanRepair)
        {
            Vela.Application.Diagnostics.AppLog.Info("repair", "not started: " + (editor.Selection.IsEmpty ? "nothing selected" : "the engine does not repair"));
            PushRepairState(LocalText.Get(editor.Selection.IsEmpty ? RepairNothingSelectedText : RepairUnavailableText));
            return;
        }
        if (!(await PrepareWorkspaceNavigationAsync()).IsSuccess || busy || closing) return;
        await RunRepairAsync(Repairer ?? editor.RepairAsync, editor.RepairNames(), quietWhenAllRepaired: false);
    }

    /// <summary>The repair's turn: at once while nothing else runs; else it waits for the running operation (a save, a slice, an
    /// arrange) under the notice that says so. False: the window is closing, a later request took over, <paramref name="unchanged"/>
    /// turned false (what was to be repaired is no longer the same) or the wait passed <see cref="RepairQueueLimit"/>.</summary>
    private async Task<bool> RepairTurnAsync(Func<bool> unchanged)
    {
        var request = ++repairRequest;
        if (!busy && !editor.IsSlicing) return true;
        Vela.Application.Diagnostics.AppLog.Info("repair", "queued until the running operation ends");
        PushRepairState(LocalText.Get(RepairQueuedText), stays: true);
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (busy || editor.IsSlicing)
        {
            await Task.Delay(200);
            if (closing || request != repairRequest) return false;
            if (!unchanged() || waited.Elapsed > RepairQueueLimit)
            {
                CloseRepairState();
                return false;
            }
        }
        CloseRepairState();
        return true;
    }

    /// <summary>One repair on the centred busy card (the names under the title, Cancel, the engine's percent) and what follows it:
    /// the scene refreshed and the result notice, "Repairing was canceled", or the failure dialog. The caller has checked that
    /// nothing else runs. <paramref name="quietWhenAllRepaired"/>: no notice when nothing failed (the repair a cut offers; the
    /// original shows no result there).</summary>
    private async Task<KernelResult<RepairOutcome>> RunRepairAsync(Func<CancellationToken, Task<KernelResult<RepairOutcome>>> repair, IReadOnlyList<string> names,
        bool quietWhenAllRepaired)
    {
        busy = true; repairRunning = true; UpdateAvailability();
        using var cancel = new CancellationTokenSource();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Vela.Application.Diagnostics.AppLog.Info("repair", "started: " + string.Join(", ", names));
        var task = BeginBusyTask(LocalText.Get(RepairingText), string.Join(", ", names), cancel: () => cancel.Cancel(), showAfter: TimeSpan.FromMilliseconds(300));
        KernelResult<RepairOutcome> result = new(ErrorCode.InternalError, null);
        // The engine reports a percentage once a part is back from the repair service and while it maps the paint onto the new mesh.
        void Progress(double percent) => Dispatcher.UIThread.Post(() => { if (!closing) UpdateBusyTask(task, percent / 100); });
        editor.RepairProgress += Progress;
        try
        {
            await SceneWorkAsync<KernelResult>(null, async () =>
            {
                result = await repair(cancel.Token);
                return new(result.ErrorCode, result.Message);
            }, r => r.IsSuccess && result.Value?.Changed == true);
        }
        catch (Exception ex) { result = new(ErrorCode.InternalError, null, ex.Message); }
        finally { editor.RepairProgress -= Progress; EndBusyTask(task); busy = false; repairRunning = false; }
        Vela.Application.Diagnostics.AppLog.Info("repair", "ended after " + clock.ElapsedMilliseconds.ToString(System.Globalization.CultureInfo.InvariantCulture) + " ms: "
            + result.ErrorCode + (result.Value is { } done ? ", repaired " + done.Repaired.Count + ", failed " + done.Failed.Count : "") + (result.Message is { } m ? " (" + m + ")" : ""));
        if (closing) return result;
        if (result.IsSuccess && result.Value is { } outcome)
        {
            if (outcome.Changed) ApplySceneChange(); else UpdateAvailability();
            if (!quietWhenAllRepaired || outcome.Failed.Count > 0) PushRepairNotice(RepairNotice(outcome), stays: true);
            foreach (var notice in outcome.Notices)
                Notifications.Push(new Notification { Kind = NotificationKind.Custom, Level = NotificationLevel.PrintInfo, Text = LocalText.Get(notice), Key = "repair-paint",
                    DurationSeconds = NotificationCenter.StandardDuration(NotificationLevel.PrintInfo) });
            LayoutNotificationStack();
        }
        else if (result.ErrorCode == ErrorCode.Cancelled)
        {
            UpdateAvailability();
            PushRepairNotice(LocalText.Get("Repairing was canceled"));
            LayoutNotificationStack();
        }
        else
        {
            UpdateAvailability();
            await ShowError(result.ErrorCode, result.Message, operation: SceneOperation.Repair);
        }
        return result;
    }

    private long repairStateId;

    private void PushRepairState(string text, bool stays = false)
    {
        LastRepairNotice = text;
        repairStateId = Notifications.Push(new Notification { Kind = NotificationKind.Custom, Level = NotificationLevel.PrintInfoShort, Text = text, Key = "repair-state",
            DurationSeconds = stays ? 0 : NotificationCenter.StandardDuration(NotificationLevel.PrintInfoShort) }).Id;
        LayoutNotificationStack();
    }

    private void CloseRepairState()
    {
        if (repairStateId != 0) Notifications.Close(repairStateId);
        repairStateId = 0;
    }

    /// <summary>The finished notice. A repair of a large model runs for minutes, so the result (repaired, partly repaired, failed:
    /// <paramref name="stays"/>) stays until the user closes it (known difference); "Repairing was canceled" fades after 5 s.</summary>
    private void PushRepairNotice(string text, bool stays = false)
    {
        CloseRepairState();
        LastRepairNotice = text;
        Notifications.Push(new Notification { Kind = NotificationKind.Custom, Level = NotificationLevel.PrintInfoShort, Text = text, Key = "netfabb-finished",
            DurationSeconds = stays ? 0 : NotificationCenter.StandardDuration(NotificationLevel.PrintInfoShort) });
    }

    /// <summary>The repair message: the repaired list, the failed list with the translated reasons, or "Repairing was canceled" when
    /// both are empty. The singular / plural English text is picked by count and then translated.</summary>
    internal static string RepairNotice(RepairOutcome outcome)
    {
        const string Bullet = "\n   - ";
        var msg = "";
        if (outcome.Repaired.Count > 0)
        {
            msg = LocalText.Get(outcome.Repaired.Count == 1 ? "Following model object has been repaired" : "Following model objects have been repaired") + ":";
            foreach (var name in outcome.Repaired) msg += Bullet + name;
            msg += "\n\n";
        }
        if (outcome.Failed.Count > 0)
        {
            msg += LocalText.Get(outcome.Failed.Count == 1 ? "Failed to repair following model object" : "Failed to repair following model objects") + ":\n";
            foreach (var failure in outcome.Failed) msg += Bullet + failure.Name + ": " + LocalText.Get(failure.Reason);
        }
        return msg.Length == 0 ? LocalText.Get("Repairing was canceled") : msg;
    }
}
