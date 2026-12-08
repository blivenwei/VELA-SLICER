using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Vela.Application;
using Vela.Application.Decals;
using Vela.Contracts;
using Vela.Desktop.Notifications;
namespace Vela.Desktop;

/// <summary>The answer to "text changes were not generated": go back to the tool, drop them and go on, or neither.</summary>
internal enum DecalRetainedChoice { Cancel, BackToTool, Discard }

// The text and shapes tool generates once, when it closes or switches to another decal; while open, changes stay in the panel
// and the preview. The window owns the generation once the panel is gone: the request finishes, the scene refreshes and a
// failure keeps the change for a retry. The old path (a commit after every pause) stays behind app.decal_commit = "pause".
public sealed partial class MainWindow
{
    internal const string DecalSettleGenerating = "Generating \"{0}\"…";
    internal const string DecalSettleFailed = "The text \"{0}\" was not generated: {1}";
    internal const string DecalSettleReadBackFailed = "the result could not be read back.";
    internal const string DecalSettleBackToTool = "Back to the text tool";
    internal const string DecalSettleCancelled = "Cancelled: the change was not generated.";
    internal const string DecalSettleListUnread = "The text was generated, but its decal information could not be read; it is read again shortly.";
    internal const string DecalSettleUndoBlocked = "Close the text tool first to undo earlier steps.";
    internal const string DecalSettleParamsNote = "Height and other shape changes take effect when the tool closes.";
    internal const string DecalSettleDiscard = "Discard changes";
    internal const string DecalSettleWait = "The text is being generated; open the tool again when it is done.";
    internal const string DecalSettleObjectChanged = "The text changes were not generated: the object changed.";
    internal const string DecalRetainedRow = "Text not generated: \"{0}\"";
    internal const string DecalRetainedHostGone = "The object of a text that was not generated is gone; that change was dropped.";
    internal const string DecalRetainedTitle = "Text changes not generated";
    internal const string DecalRetainedQuestion = "{0} text change(s) were not generated ({1}). Going on uses the state before the change.";
    internal const string DecalRetainedDiscard = "Discard these changes and go on";

    internal bool? DecalCommitCloseOverride { get; set; }
    internal Func<IReadOnlyList<string>, Task<DecalRetainedChoice>>? DecalRetainedPrompt { get; set; }

    /// <summary>The mode of the open tool session, fixed when the tool opens (a changed preference applies next time).</summary>
    private bool decalCloseMode;
    private DecalSessionHistory<DecalFields>? decalHistory;
    private Guid? decalSessionTemp;
    private DecalSettlement? decalSettling;
    private BusyTask? decalSettleBusy;
    private readonly List<DecalRetained> decalRetained = [];
    private DecalRetained? decalReopening;
    private TextBlock? decalSessionNote;
    private Button? decalDiscard;

    internal bool DecalCloseMode => decalCloseMode;
    internal bool DecalSettling => decalSettling is not null;
    internal int DecalRetainedCount => decalRetained.Count;
    internal Task DecalSettled => decalSettling?.Done.Task ?? Task.CompletedTask;
    internal BusyTask? DecalSettleBusyTask => decalSettleBusy;

    private sealed class DecalSettlement(DecalSubmitQueue queue, DecalEditRequest request, DecalFields fields, string? key, Guid? temp, ulong? objectId,
        int instance, string label, string statusLine)
    {
        public DecalSubmitQueue Queue { get; } = queue;
        public DecalEditRequest Request { get; } = request;
        public DecalFields Fields { get; } = fields;
        public string? Key { get; } = key;
        public Guid? Temp { get; } = temp;
        public ulong? ObjectId { get; } = objectId;
        public int Instance { get; } = instance;
        public string Label { get; } = label;
        public string StatusLine { get; } = statusLine;
        public Action? Next { get; set; }
        public SceneSelection? RestoreSelection { get; set; }
        public int? RestoreObject { get; set; }
        public TaskCompletionSource<bool> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Id => Key ?? Temp?.ToString() ?? "";
    }

    /// <summary>A change kept after its generation failed: by decal key, or for a new decal by its session's temporary identity
    /// with the host object's stable id.</summary>
    private sealed record DecalRetained(string? Key, Guid? Temp, ulong? ObjectId, int Instance, DecalFields Fields, string Label, string Reason)
    {
        public string Id => Key ?? Temp?.ToString() ?? "";
        public long NotificationId { get; set; }
    }

    // ------------------------------------------------------------------ session values

    /// <summary>The panel values compared for "did the session change anything". Unlike <see cref="DecalFields.Of"/> the font path
    /// is the panel's and the group rows are compared without their local row numbers.</summary>
    private static DecalFields SessionFields(DecalEditState s) => new(s.Text with { FontPath = s.FontPath ?? "" }, s.FontPath, s.Params, s.Placement,
        string.Join(";", s.Rows.Select(r => r.Filament + "/" + r.Effect)), (s.MainRow.Filament, s.MainRow.Effect), s.PlateRow?.Filament);

    private static DecalFields? SavedSessionFields(DecalEditState s)
    {
        if (s.SavedValues is not { } v || !v.Rows.Any(r => r.Effect != DecalProtocol.Plate)) return null;
        var main = v.Rows.First(r => r.Effect != DecalProtocol.Plate);
        return new(v.Text with { FontPath = v.FontPath ?? "" }, v.FontPath, v.Params, v.Placement, string.Join(";", v.Rows.Select(r => r.Filament + "/" + r.Effect)),
            (main.Filament, main.Effect), v.Rows.Where(r => r.Effect == DecalProtocol.Plate).Select(r => (int?)r.Filament).FirstOrDefault());
    }

    private static void ApplyDecalFields(DecalEditState state, DecalFields target)
    {
        var now = SessionFields(state);
        if (now.Text != target.Text || now.Font != target.Font) { state.Text = target.Text; state.FontPath = target.Font; state.MarkText(); }
        if (now.Params != target.Params) { state.Params = target.Params; state.MarkOther(); }
        if (now.Placement != target.Placement) { state.Placement = target.Placement; state.MarkPlacement(); }
        if (now.Rows != target.Rows)
        {
            state.SetEffect(target.Main.Effect); state.SetFilament(target.Main.Filament);
            if (target.PlateFilament is { } plate) state.AddPlate(plate); else state.RemovePlate();
        }
    }

    /// <summary>The session holds something to generate: an existing decal whose values differ from the session base, or a
    /// new decal on an object that has been placed. A new standalone text is created only by its own button.</summary>
    private bool DecalSessionChanged => decalState is { } s && (s.Key is null
        ? s.Projected && s.Placement is not null
        : decalHistory is { } h && h.Changed(SessionFields(s)));

    private void ResetDecalSession(DecalEditState state)
    {
        if (!decalCloseMode) { decalHistory = null; return; }
        decalHistory = new(SessionFields(state));
    }

    private void RebaseDecalSessionOnSaved(DecalEditState state)
    {
        if (!decalCloseMode || SavedSessionFields(state) is not { } saved) return;
        decalHistory = new(saved);
        decalHistory.Record(SessionFields(state));
        RefreshDecalSessionUi();
    }

    private void RecordDecalStep()
    {
        if (!decalCloseMode || decalState is not { } s || decalHistory is not { } h) return;
        CommitDecalNumber();
        h.Record(SessionFields(s));
        RefreshDecalSessionUi();
    }

    private void RefreshDecalSessionUi()
    {
        var changed = decalCloseMode && DecalSessionChanged;
        if (decalDiscard is not null)
        {
            decalDiscard.IsVisible = decalOpen && decalCloseMode && decalState is { } ds && (ds.Key is not null || ds.Projected);
            decalDiscard.IsEnabled = changed && !decalReloadWanted && decalState?.Unresolved is null;
        }
        if (decalSessionNote is not null)
        {
            var shape = decalCloseMode && decalState is { } s && decalHistory is { } h && (s.Params != h.Base.Params || SessionFields(s).Rows != h.Base.Rows) && (s.Key is not null || s.Placement is not null);
            decalSessionNote.Text = shape ? LocalText.Get(DecalSettleParamsNote) : "";
            decalSessionNote.IsVisible = shape;
        }
        RefreshHistoryButtons();
    }

    /// <summary>The undo / redo buttons while the tool is open in this mode: a step of the tool's own list, or the document's
    /// when the session changed nothing. Null: the tool does not decide.</summary>
    private (bool Undo, bool Redo)? DecalHistoryAvailability()
    {
        if (!decalOpen || !decalCloseMode || decalState is not { } s || decalHistory is not { } h) return null;
        var now = SessionFields(s);
        var changed = DecalSessionChanged;
        return (h.CanUndo(now) || !changed && editor.Document.CanUndo, h.CanRedo(now) || !changed && editor.Document.CanRedo);
    }

    /// <summary>Undo / redo with the tool open (the start of <see cref="RunHistoryAsync"/>, so every entry point goes through it):
    /// true when the tool handled it (a step of its own list, or refused because the session has changes).</summary>
    private bool TryDecalSessionHistory(SceneHistoryCommand command)
    {
        if (!decalOpen || !decalCloseMode || decalState is not { } state || decalHistory is not { } history || closing) return false;
        // Input not recorded yet (the pause had not come) is recorded first, so the undo takes back exactly that input.
        CommitDecalNumber(); decalQuiet.Cancel(); decalDebounce?.Stop();
        var now = SessionFields(state);
        var target = command == SceneHistoryCommand.Undo ? history.Undo(now) : history.Redo(now);
        if (target is not null)
        {
            ApplyDecalFields(state, target);
            decalPendingNumber = null; decalSizeByPanel = false;
            decalFillResets = true; FillDecalPanel();
            RefreshDecalOverlay(); RefreshDecalSessionUi();
            if (status.Text == LocalText.Get(DecalSettleUndoBlocked)) status.Text = "";
            return true;
        }
        if (DecalSessionChanged)
        {
            status.Text = LocalText.Get(DecalSettleUndoBlocked);
            RefreshDecalSessionUi();
            return true;
        }
        return false;   // nothing changed in the tool: the document's step, the tool reloads after it
    }

    private void RefreshHistoryButtons()
    {
        var tool = DecalHistoryAvailability();
        if (undoButton is not null)
        {
            undoButton.IsEnabled = !busy && !closing && (tool?.Undo ?? editor.Document.CanUndo);
            undoButton.Content = ShellStyles.Icon(undoButton.IsEnabled ? "topbar_undo" : "topbar_undo_inactive");
        }
        if (redoButton is not null)
        {
            redoButton.IsEnabled = !busy && !closing && (tool?.Redo ?? editor.Document.CanRedo);
            redoButton.Content = ShellStyles.Icon(redoButton.IsEnabled ? "topbar_redo" : "topbar_redo_inactive");
        }
    }

    // ---- closing generates ----

    private enum DecalCloseOutcome { ClosedNow, Generating, Refused }

    /// <summary>The user closes the tool in this mode: nothing changed closes at once; otherwise the panel goes now, the last
    /// state goes out as one request and <paramref name="next"/> runs once it has been generated and read back.</summary>
    private DecalCloseOutcome CloseDecalToolGenerating(Action? next)
    {
        if (decalState is not { } state || decalQueue is not { } queue) { FinishDecalClose(keepPreview: false); return DecalCloseOutcome.ClosedNow; }
        if (queue.Saving || state.Unresolved is not null) { RefuseDecalClose(DecalClose.WaitForReadBack); return DecalCloseOutcome.Refused; }
        if (!DecalPanelValid()) { RefuseDecalClose(DecalTexts.FixInvalidFirst); return DecalCloseOutcome.Refused; }
        CommitDecalNumber(); decalQuiet.Cancel(); decalDebounce?.Stop();
        var changed = DecalSessionChanged;
        if (changed && decalReloadWanted) { RefuseDecalClose(DecalClose.WaitForReadBack); return DecalCloseOutcome.Refused; }
        if (!changed || decalLocked || decalSvg)
        {
            ForgetRetained(DecalSessionId());
            FinishDecalClose(keepPreview: false);
            return DecalCloseOutcome.ClosedNow;
        }
        var fields = SessionFields(state);
        var baseFields = decalHistory?.Base ?? fields;
        var textChanged = state.Key is null || fields.Text != baseFields.Text || fields.Font != baseFields.Font;
        if (textChanged && state.FontPath is null)
        {
            var text = string.Format(CultureInfo.InvariantCulture, LocalText.Get(DecalTexts.FontMissing), decalFontFile ?? "?");
            SetDecalStatus(text); status.Text = text;
            return DecalCloseOutcome.Refused;
        }
        var placementChanged = state.Key is null || fields.Placement != baseFields.Placement;
        if (placementChanged && state.Placement is { } p && DecalFrame() is { } frame) state.Placement = DecalPlacementMath.Regularise(p, frame, CameraUp());
        // The flags say what the session changed (content, not edit numbers): an unchanged text keeps its stored outline.
        var request = state.Assemble();
        request = request with { CarriesText = request.CarriesText && textChanged, CarriesPlacement = request.CarriesPlacement && placementChanged };
        if (!queue.Submit(request)) { RefuseDecalClose(DecalTexts.ReadBackPending); return DecalCloseOutcome.Refused; }
        var label = DecalLabel(fields.Text.Text);
        var line = string.Format(CultureInfo.InvariantCulture, LocalText.Get(DecalSettleGenerating), label);
        var settle = decalSettling = new DecalSettlement(queue, request, fields, state.Key, state.Key is null ? decalSessionTemp ?? Guid.NewGuid() : null,
            HostObjectId(decalObject), decalInstance, label, line) { Next = next };
        busy = true;
        decalSettleBusy = BeginBusyTask(LocalText.Get(DecalBusyTitle), null, () => CancelDecalSettle(settle), DecalBusyShowAfter, dim: DecalBusyDim);
        UpdateBusyStage(decalSettleBusy, line, null, cancelAvailable: true);
        // The preview stays on the model as it is now until the result is read back.
        RefreshDecalPreview();
        FinishDecalClose(keepPreview: true);
        status.Text = line;
        UpdateAvailability();
        return DecalCloseOutcome.Generating;
    }

    private static string DecalLabel(string text)
    {
        var first = (text ?? "").Split('\n')[0].Trim();
        return first.Length > 24 ? first[..24] + "…" : first;
    }

    private string DecalSessionId() => decalState?.Key ?? decalSessionTemp?.ToString() ?? "";

    private ulong? HostObjectId(int? objectIndex)
    {
        if (objectIndex is not { } o) return null;
        var ids = ObjectIds(editor.SceneJson);
        return o >= 0 && o < ids.Count ? ids[o] : null;
    }

    /// <summary>A selection change: a deferred open is cancelled; another object selected closes the tool the usual way,
    /// generating its changes (a failure keeps them for a retry). An empty selection and the tool's own object keep it open.</summary>
    private void OnDecalSelectionChanged()
    {
        CancelDeferredDecalOpen();
        if (!decalOpen || !decalCloseMode || closing) return;
        if (editor.Selection.IsEmpty) { decalOwnSelection = editor.Selection; return; }
        if (decalObject is not { } o)
        {
            // A new standalone text: an object selected closes it as the close button does (unplaced text is dropped). Not while its own
            // "Place on plate" is on its way: the engine selects the new object itself.
            if (decalQueue?.Saving == true || decalState?.Creating == true) return;
            CloseDecalTool();
            if (decalOpen) editor.ClearSelection();
            return;
        }
        if (editor.Selection.Items.All(x => x.ObjectIndex == o)) { decalOwnSelection = editor.Selection; return; }
        var before = decalOwnSelection;
        CloseDecalTool();
        // A failure stops the selection: refused here (red entries, a font missing) the selection before goes back at once; a
        // generation that fails puts it back on its result.
        if (decalOpen) RestoreDecalSelection(before, o);
        else if (decalSettling is { } settle) { settle.RestoreSelection = before; settle.RestoreObject = o; }
    }

    private SceneSelection? decalOwnSelection;

    private void RestoreDecalSelection(SceneSelection? before, int objectIndex)
    {
        if (before is { IsEmpty: true }) editor.ClearSelection();
        else if (before is not null) editor.RestoreSelection(before);
        else if (ObjectExists(objectIndex)) editor.SelectObjects([objectIndex]);
    }

    private void CancelDecalSettle(DecalSettlement settle)
    {
        settle.Queue.Withdraw();
        if (decalSettleBusy is { } task) UpdateBusyStage(task, LocalText.Get(CancellingText), task.Fraction, cancelAvailable: false);
    }

    /// <summary>The generation the window carried on has its result.</summary>
    /// <param name="refreshFailed">Published, but preparing the refreshed scene failed: the scene is not refreshed from it.</param>
    private void OnDecalSettleCompleted(DecalSettlement settle, DecalSubmitQueue queue, DecalEditRequest request, DecalSendOutcome outcome, bool refreshFailed = false)
    {
        // Whatever happens below, nothing waits for this generation for ever (saving, closing the project).
        try { ApplyDecalSettleOutcome(settle, queue, request, outcome, refreshFailed); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Vela.Application.Diagnostics.AppLog.Error("decal", "applying a decal generation failed: " + ex.Message);
            if (!closing) { status.Text = ErrorCode.InternalError.ToString(); UpdateAvailability(); }
        }
        finally { settle.Done.TrySetResult(false); }
    }

    private void ApplyDecalSettleOutcome(DecalSettlement settle, DecalSubmitQueue queue, DecalEditRequest request, DecalSendOutcome outcome, bool refreshFailed)
    {
        if (!queue.Busy) busy = false;
        if (decalSettleBusy is { } task) EndBusyTask(task);
        decalSettleBusy = null;
        if (ReferenceEquals(decalSettling, settle)) decalSettling = null;
        // The frozen preview goes with the result: the new parts show, or the old ones again.
        EndDecalPreview();
        if (closing) { settle.Done.TrySetResult(false); return; }
        if (status.Text == settle.StatusLine) status.Text = "";
        var committed = outcome.Result.IsSuccess && !outcome.NotSent;
        if (committed)
        {
            decalSeenRevision = outcome.Revision;
            ForgetRetained(settle.Id);   // published: never kept for a retry, also if refreshing the scene throws below
            if (!refreshFailed) RefreshScene();
            // Published, but the decal list was not read with it. Nothing is kept (it is in the document); read again.
            var unread = outcome.Unresolved || request.Op != DecalEditOp.Delete && outcome.Decal is null || settle.Queue.State.Unresolved is not null;
            if (unread)
            {
                Notifications.Push(new Notification { Kind = NotificationKind.Custom, Level = NotificationLevel.Warning, Text = LocalText.Get(DecalSettleListUnread),
                    Key = "decal-unread", DurationSeconds = NotificationCenter.StandardDuration(NotificationLevel.Important) });
                decalReadFailedRevision = -1;
                RequestDecalRead();
            }
            else status.Text = DecalWarningText(outcome.Decal, outcome.Warnings);
            UpdateAvailability(); RefreshSidebar();
            settle.Done.TrySetResult(true);
            settle.Next?.Invoke();
            return;
        }
        // The selection that closed the tool is taken back: a failure stops there.
        if (settle.RestoreObject is { } restoreObject) RestoreDecalSelection(settle.RestoreSelection, restoreObject);
        if (outcome.Withdrawn)
        {
            var kept = Retain(settle, LocalText.Get(DecalSettleCancelled), notify: false);
            UpdateAvailability(); RefreshSidebar();
            settle.Done.TrySetResult(false);
            ReopenRetained(kept);
            return;
        }
        if (!(outcome.NotSent && outcome.Result.Message == EditorSession.SceneChangedBeforeDecal))
            Vela.Application.Diagnostics.AppLog.Warning("decal", DecalTexts.FailureLog(request.Op.ToString(), outcome.Result.ErrorCode, outcome.Result.Message));
        // Model mode: the engine committed but the read-back failed and nothing was published (the engine is put back).
        var readBack = editor.Document.Snapshot().ProjectAuthority is null && !outcome.NotSent && !outcome.NotPublished;
        var reason = outcome.NotSent && outcome.Result.Message == EditorSession.SceneChangedBeforeDecal ? LocalText.Get(DecalSettleObjectChanged)
            : readBack ? LocalText.Get(DecalSettleReadBackFailed) : DecalErrorText(outcome.Result);
        var retained = Retain(settle, reason, notify: true);
        status.Text = string.Format(CultureInfo.InvariantCulture, LocalText.Get(DecalSettleFailed), retained.Label, reason);
        UpdateAvailability(); RefreshSidebar();
        settle.Done.TrySetResult(false);
    }

    /// <summary>Closes the tool (as its button does) and waits for the generation: true when nothing is left to generate.
    /// The old mode, and a tool that is not open, answer true at once.</summary>
    internal Task<bool> SettleDecalToolAsync()
    {
        if (decalSettling is { } running) return running.Done.Task;
        if (!decalOpen || !decalCloseMode) return Task.FromResult(true);
        CloseDecalTool();
        if (decalSettling is { } started) return started.Done.Task;
        return Task.FromResult(!decalOpen);
    }

    /// <summary>Leaving this workspace (another tab, a new or opened tab, saving): the tool closes and its generation
    /// finishes first; then the parameter drafts as before. A failure keeps the workspace.</summary>
    internal async Task<KernelResult> PrepareWorkspaceLeaveAsync()
    {
        if (!await SettleDecalToolAsync()) return new(ErrorCode.Cancelled, LocalText.Get(DecalRetainedTitle));
        return await PrepareWorkspaceNavigationAsync();
    }

    internal async Task<bool> SettleDecalAndConfirmAsync() => await SettleDecalToolAsync() && await ResolveRetainedDecalEditsAsync();

    // ---- kept changes ----

    private DecalRetained Retain(DecalSettlement settle, string reason, bool notify)
    {
        var entry = new DecalRetained(settle.Key, settle.Temp, settle.ObjectId, settle.Instance, settle.Fields, settle.Label, reason);
        ForgetRetained(entry.Id);
        decalRetained.Add(entry);
        if (notify)
        {
            var id = entry.Id;
            entry.NotificationId = Notifications.Push(new Notification
            {
                Kind = NotificationKind.Custom, Level = NotificationLevel.Error, Key = "decal-retained:" + id,
                Text = string.Format(CultureInfo.InvariantCulture, LocalText.Get(DecalSettleFailed), entry.Label, reason),
                Hypertext = LocalText.Get(DecalSettleBackToTool),
                Action = () => { if (decalRetained.FirstOrDefault(r => r.Id == id) is { } kept) ReopenRetained(kept); return true; },
            }).Id;
        }
        return entry;
    }

    private void ForgetRetained(string? id)
    {
        if (string.IsNullOrEmpty(id)) return;
        foreach (var entry in decalRetained.Where(r => r.Id == id).ToArray())
        {
            decalRetained.Remove(entry);
            if (entry.NotificationId != 0) Notifications.Close(entry.NotificationId);
        }
    }

    private void PruneRetained()
    {
        if (decalRetained.Count == 0) return;
        var ids = ObjectIds(editor.SceneJson);
        var listCurrent = editor.DecalScene.Revision == editor.Document.Revision;
        var hostGone = false;
        foreach (var entry in decalRetained.ToArray())
        {
            if (entry.Key is { } key) { if (listCurrent && editor.DecalScene.Find(key) is null) ForgetRetained(entry.Id); }
            else if (entry.ObjectId is not { } host || !ids.Contains(host)) { ForgetRetained(entry.Id); hostGone = true; }
        }
        if (hostGone) status.Text = LocalText.Get(DecalRetainedHostGone);
    }

    /// <summary>"Back to the text tool": opens the tool on the kept change; the panel holds the kept values and says why they
    /// were not generated.</summary>
    private void ReopenRetained(DecalRetained entry)
    {
        if (decalSettling is not null) { status.Text = LocalText.Get(DecalSettleWait); return; }
        // Another decal is open: it closes the usual way first (generating), then this one opens; on a failure nothing moves.
        if (decalOpen && !(entry.Key is { } same && decalState?.Key == same) && !(entry.Key is null && decalSessionTemp == entry.Temp)
            && !CloseDecalToolFor(() => ReopenRetained(entry))) return;
        if (entry.Key is { } key)
        {
            if (editor.DecalScene.Find(key) is { Object.Object: { } owner }) editor.SelectObjects([owner]);
            OpenDecalTool(key);
            return;
        }
        var index = entry.ObjectId is { } host ? ObjectIds(editor.SceneJson).IndexOf(host) : -1;
        if (index < 0) { ForgetRetained(entry.Id); status.Text = LocalText.Get(DecalRetainedHostGone); RefreshSidebar(); return; }
        if (decalOpen && decalState is { Key: null } open && decalSessionTemp == entry.Temp && decalObject == index) return;
        editor.SelectObjects([index]);
        decalReopening = entry;
        OpenDecalTool();
    }

    private void ApplyRetainedOnOpen()
    {
        var reopening = decalReopening;
        decalReopening = null;
        if (!decalCloseMode || decalState is not { } state || decalHistory is not { } history) return;
        DecalRetained? entry = null;
        if (state.Key is { } key) entry = decalRetained.FirstOrDefault(r => r.Key == key);
        else if (reopening is { Temp: { } temp } && state.Projected && reopening.ObjectId == HostObjectId(decalObject)) { entry = reopening; decalSessionTemp = temp; decalInstance = reopening.Instance; }
        if (entry is null) return;
        ApplyDecalFields(state, entry.Fields);
        history.Record(SessionFields(state));
        decalFillResets = true;
        decalRetainedReason = entry.Reason;
        SetDecalStatus(entry.Reason); status.Text = entry.Reason;
    }

    private string? decalRetainedReason;

    /// <summary>Before slicing, saving, closing the window or replacing the document: kept changes are asked about.
    /// True: go on (none kept, or the user dropped them); false: stop (back to the tool, or the question was closed).</summary>
    internal async Task<bool> ResolveRetainedDecalEditsAsync()
    {
        if (decalRetained.Count == 0) return true;
        var labels = decalRetained.Select(r => r.Label).ToList();
        var choice = await (DecalRetainedPrompt ?? AskRetainedDecalEditsAsync)(labels);
        if (choice == DecalRetainedChoice.Discard)
        {
            foreach (var entry in decalRetained.ToArray()) ForgetRetained(entry.Id);
            RefreshSidebar();
            return true;
        }
        if (choice == DecalRetainedChoice.BackToTool && decalRetained.Count > 0) ReopenRetained(decalRetained[0]);
        return false;
    }

    private async Task<DecalRetainedChoice> AskRetainedDecalEditsAsync(IReadOnlyList<string> labels)
    {
        var choice = DecalRetainedChoice.Cancel;
        var dialog = new Window { Title = LocalText.Get(DecalRetainedTitle), Width = 480, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = ShellStyles.SourceFont };
        var content = new StackPanel { Margin = new Thickness(20), Spacing = 16 };
        var list = string.Join(", ", labels.Select(l => "\"" + l + "\""));
        content.Children.Add(new TextBlock { Text = string.Format(CultureInfo.InvariantCulture, LocalText.Get(DecalRetainedQuestion), labels.Count, list), TextWrapping = TextWrapping.Wrap });
        var buttons = ShellStyles.DialogButtonRow(8);
        var back = TextButton(DecalSettleBackToTool, () => { choice = DecalRetainedChoice.BackToTool; dialog.Close(); return Task.CompletedTask; }); back.IsDefault = true;
        back.Name = "DecalRetainedBack";
        var discard = TextButton(DecalRetainedDiscard, () => { choice = DecalRetainedChoice.Discard; dialog.Close(); return Task.CompletedTask; });
        discard.Name = "DecalRetainedDiscard";
        buttons.Children.Add(back); buttons.Children.Add(discard);
        content.Children.Add(buttons); dialog.Content = content;
        await ShowWorkspaceDialogAsync(dialog);
        return choice;
    }

    private async Task AskRetainedThenAsync(Action next)
    {
        if (await ResolveRetainedDecalEditsAsync()) next();
    }

    private Control CreateRetainedDecalRow(DecalRetained entry)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("18,*"), Height = 28, Margin = new Thickness(18, 0, 4, 0),
            Name = "DecalRetainedRow_" + entry.Id, Background = ThemePalette.Brush("#FDECEA"), Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand) };
        grid.Children.Add(new TextBlock { Text = "T", FontWeight = FontWeight.Bold, Foreground = DecalDanger, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
        var text = string.Format(CultureInfo.InvariantCulture, LocalText.Get(DecalRetainedRow), entry.Label);
        var name = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(4, 0), Foreground = DecalDanger };
        ToolTip.SetTip(name, text + "\n" + entry.Reason + "\n" + LocalText.Get(DecalSettleBackToTool));
        AddAt(grid, name, column: 1);
        grid.PointerPressed += (_, e) => { if (e.GetCurrentPoint(null).Properties.IsLeftButtonPressed) ReopenRetained(entry); };
        return new Border { Child = grid, BorderBrush = ThemePalette.Brush("#EEEEEE"), BorderThickness = new Thickness(0, 1, 0, 0) };
    }

    private IEnumerable<DecalRetained> RetainedForObject(ulong objectId) => decalRetained.Where(r => r.Key is null && r.ObjectId == objectId);
    private DecalRetained? RetainedForKey(string? key) => key is null ? null : decalRetained.FirstOrDefault(r => r.Key == key);

    // ------------------------------------------------------------------ panel parts

    private Button CreateDecalDiscardButton()
    {
        var button = decalDiscard = new Button { Name = "DecalDiscard", Height = 30, HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center, IsVisible = false,
            Background = ShellStyles.Surface, BorderBrush = ThemePalette.Brush("#DCDCDC"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6) };
        DecalLoc(button, b => b.Content = DT(DecalSettleDiscard));
        button.Click += (_, _) => DiscardDecalSession();
        return button;
    }

    internal void DiscardDecalSession()
    {
        if (!decalOpen || !decalCloseMode || !DecalSessionChanged || decalQueue?.Saving == true) return;
        ForgetRetained(DecalSessionId());
        CloseDecalTool(flush: false);
        RefreshSidebar();
    }

    private TextBlock CreateDecalSessionNote() => decalSessionNote = new TextBlock { Name = "DecalSessionNote", TextWrapping = TextWrapping.Wrap,
        Foreground = ShellStyles.MutedInk, FontSize = 12, IsVisible = false, Margin = new Thickness(0, 4, 0, 0) };
}
