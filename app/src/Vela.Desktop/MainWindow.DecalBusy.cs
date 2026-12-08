using Avalonia.Threading;
using Vela.Application.Decals;
using Vela.Contracts;
using Vela.Localization;
namespace Vela.Desktop;

// The progress card of the text and shapes tool: follows the submit queue, shown only when generating takes longer than 0.5 s,
// without the dim (the view stays usable; the next change withdraws the request in flight). The queue keeps at most one request
// in flight and one pending, so a new submit only changes the card's text.
public sealed partial class MainWindow
{
    /// <summary>Generating shorter than this shows no card.</summary>
    internal static readonly TimeSpan DecalBusyShowAfter = TimeSpan.FromMilliseconds(500);
    /// <summary>Whether the decal card dims the view. Off (it did not look good, and Orca does not dim while text is computed); kept
    /// as a switch.</summary>
    internal const bool DecalBusyDim = false;
    internal const string DecalBusyTitle = "Generating text and shapes";
    internal const string DecalBusyRegenerating = "Regenerating with the latest change";
    internal const string DecalBusyCancelled = "Cancelled: the change was not generated. Pause or press Enter to generate it again.";

    private enum DecalWithdrawal { None, Superseded, Esc, Card }
    private BusyTask? decalBusy;
    private DecalSubmitQueue? decalBusyQueue;
    private DecalWithdrawal decalWithdrawal;
    /// <summary>The request Esc withdrew (until its outcome arrives) and the state's values right after the Esc: what differs
    /// from them later was edited after the Esc.</summary>
    private DecalEditRequest? decalEscRequest;
    private DecalFields? decalEscBase;

    private sealed record DecalFields(DecalTextSource Text, string? Font, DecalShapeParams Params, DecalProjectionPlacement? Placement,
        string Rows, (int Filament, string Effect) Main, int? PlateFilament)
    {
        public static DecalFields Of(DecalEditState s) => new(s.Text, s.FontPath, s.Params, s.Placement,
            string.Join(";", s.Rows.Select(r => r.Row + "/" + r.Filament + "/" + r.Effect)), (s.MainRow.Filament, s.MainRow.Effect), s.PlateRow?.Filament);
    }

    /// <summary>The request Esc withdrew published after all (the cancel came too late): the state goes to the saved values and only
    /// the field groups edited after the Esc are applied again, then the pause starts. <paramref name="resendNow"/>: a change was
    /// already waiting; the request is assembled from the rebased state and submitted at once.</summary>
    private void RebaseAfterLateWithdrawal(bool resendNow)
    {
        if (decalState is not { } state || decalEscBase is not { } before) { if (resendNow) SubmitDecal(); return; }
        decalEscBase = null;
        var after = DecalFields.Of(state);
        state.Revert(null);
        decalSentEdit = decalCommittedEdit = state.EditNumber;
        var changed = false;
        if (after.Text != before.Text || after.Font != before.Font) { state.Text = after.Text; state.FontPath = after.Font; state.MarkText(); changed = true; }
        if (after.Params != before.Params) { state.Params = after.Params; state.MarkOther(); changed = true; }
        if (after.Placement != before.Placement) { state.Placement = after.Placement; state.MarkPlacement(); changed = true; }
        if (after.Rows != before.Rows)
        {
            state.SetEffect(after.Main.Effect); state.SetFilament(after.Main.Filament);
            if (after.PlateFilament is { } plate) state.AddPlate(plate); else state.RemovePlate();
            changed = true;
        }
        decalFillResets = true; FillDecalPanel(); RefreshDecalOverlay();
        if (resendNow) { decalQuiet.Cancel(); decalDebounce?.Stop(); SubmitDecal(); }
        else if (changed) ReportDecalChange();
    }

    internal BusyTask? DecalBusyTask => decalBusy;

    private void BeginDecalBusy(DecalSubmitQueue queue, bool superseding)
    {
        if (decalBusy is { CancelRequested: true } || !ReferenceEquals(decalBusyQueue, queue)) EndDecalBusy();
        if (decalBusy is null)
        {
            decalBusyQueue = queue;
            decalBusy = BeginBusyTask(LocalText.Get(DecalBusyTitle), null, () => CancelDecalBusy(queue), DecalBusyShowAfter, dim: DecalBusyDim);
        }
        if (superseding)
        {
            decalWithdrawal = DecalWithdrawal.Superseded;
            UpdateBusyStage(decalBusy, LocalText.Get(DecalBusyRegenerating), null, cancelAvailable: true);
        }
    }

    /// <summary>The card's Cancel: the request in flight is withdrawn and the pending one dropped; the panel keeps the change
    /// (not sent) until the next pause or Enter.</summary>
    private void CancelDecalBusy(DecalSubmitQueue queue)
    {
        if (!ReferenceEquals(queue, decalQueue)) { queue.Withdraw(); return; }
        decalWithdrawal = DecalWithdrawal.Card;
        decalQuiet.Cancel(); decalDebounce?.Stop();
        queue.Withdraw();
    }

    private void WithdrawDecalBusyByEsc()
    {
        decalWithdrawal = DecalWithdrawal.Esc;
        if (decalBusy is { } task) UpdateBusyStage(task, LocalText.Get(CancellingText), task.Fraction, cancelAvailable: false);
    }

    private void EndDecalBusy()
    {
        if (decalBusy is { } task) EndBusyTask(task);
        decalBusy = null; decalBusyQueue = null;
    }

    /// <summary>A progress frame of the request in flight (worker thread).</summary>
    private void OnDecalProgress(int percent) => Dispatcher.UIThread.Post(() =>
    {
        if (decalBusy is { CancelRequested: false } task && decalWithdrawal != DecalWithdrawal.Esc)
            UpdateBusyStage(task, task.Stage, percent / 100.0, cancelAvailable: true);
        // the card of a closed tool's generation follows the same frames
        if (decalSettleBusy is { CancelRequested: false } settle && settle.CancelAvailable)
            UpdateBusyStage(settle, settle.Stage, percent / 100.0, cancelAvailable: true);
    });

    private void DecalBusyCompleted(DecalSubmitQueue queue)
    {
        if (!queue.Busy && ReferenceEquals(queue, decalBusyQueue)) EndDecalBusy();
    }

    /// <summary>A withdrawn request did not publish: no revision, no undo step, no failure text. When nothing follows it, Esc
    /// puts the panel back to the committed values; the card's Cancel keeps the change.</summary>
    private void OnDecalWithdrawn(DecalSubmitQueue queue, bool current)
    {
        if (!current) return;
        // Confirmed unpublished: an Esc already put the state back when it was pressed; edits made since go out as usual.
        if (queue.Busy) return;
        var reason = decalWithdrawal; decalWithdrawal = DecalWithdrawal.None;
        if (reason == DecalWithdrawal.Esc) SetDecalStatus("");
        else SetDecalStatus(reason == DecalWithdrawal.Card ? LocalText.Get(DecalBusyCancelled) : "");
        if (decalClosing && !DecalCompletionsWaiting) { decalClosing = false; decalAfterClose.Drop(); if (status.Text == LocalText.Get(DecalClose.Saving)) status.Text = ""; }
        UpdateAvailability();
        FillDecalPanel(); RefreshDecalOverlay();
        if (decalReloadWanted) ReloadDecalAfterRevision();
        // a selection made while "Place on plate" was on its way is handled now
        if (decalCloseMode && decalOpen) OnDecalSelectionChanged();
    }
}
