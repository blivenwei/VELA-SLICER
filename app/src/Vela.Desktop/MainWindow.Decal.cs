using System.Globalization;
using System.Numerics;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Vela.Application;
using Vela.Application.Decals;
using Vela.Contracts;
using Vela.Rendering;
namespace Vela.Desktop;

// The text and shapes tool: a toolbar button replacing the old text embossing, a panel anchored over the scene (not a Flyout:
// placing keeps clicking the viewport), surface gestures owned by the tool, the outline preview and one submit queue per open
// tool. Only SliceCore serves the decal commands.
public sealed partial class MainWindow
{
    private Button? decalButton;
    private Border? decalPanel;
    private Control? decalSceneHost;
    private bool decalOpen;
    private DecalEditState? decalState;
    private DecalSubmitQueue? decalQueue;
    private int? decalObject;
    private int decalInstance;
    private DecalProjectionPlacement? decalCommitted;
    private double[]? decalBounds;
    private bool decalDragging, decalPressed, decalLoading, decalReading;
    private DecalProjectionPlacement? decalDragStart;
    private TransformGizmoMode decalHandle;
    private long decalSeenRevision = -1, decalReplyRevision = -1, decalReadFailedRevision = -1;
    private IReadOnlyList<DecalWarningInfo>? decalReplyWarnings;
    private DecalFontMatch decalFontMatch = DecalFontMatch.Found;
    private string? decalFontFile;
    /// <summary>The default font that took the place of the decal's missing one on this load; null otherwise. For the preview's source
    /// and the hint only (set by LoadDecal, cleared by another decal or closing); requests ignore it.</summary>
    private DecalFontChoice? decalReplacementFont;
    /// <summary>The hint that the panel uses the default font for the missing one: shown from the load until a request that carried
    /// the text succeeds. Separate from the preview's mark above.</summary>
    private bool decalReplacementHint;
    /// <summary>With <see cref="decalReplacementFont"/>: the text-area values the derived parts were made with as far as the panel
    /// knows, the baseline of the preview's "the shape changed".</summary>
    private DecalTextSource? decalTextBaseline;
    private bool decalSvg, decalLocked;
    private bool decalSymbolFontPicked;
    private string decalSceneSignature = "";
    // one one-shot timer per tool, armed for the quiet timer's due time after each event (not polled)
    private DispatcherTimer? decalDebounce;
    private static readonly System.Diagnostics.Stopwatch DecalClock = System.Diagnostics.Stopwatch.StartNew();
    private readonly DecalQuietTimer decalQuiet = new(() => DecalClock.Elapsed);
    private long decalSentEdit;
    private long decalCommittedEdit;
    /// <summary>A create request of the current state went to the queue.</summary>
    private bool decalCreateAttempted;
    private bool decalClosing;
    /// <summary>Results of the current queue not yet applied on the UI thread.</summary>
    private bool DecalCompletionsWaiting => decalQueue?.UnappliedResults > 0;
    /// <summary>The tool switch waiting for this tool to close.</summary>
    private readonly DecalDeferredSwitch decalAfterClose = new();

    private TextBlock? decalTitle, decalStatus, decalHint, decalNote;
    private TextBox? decalText;
    private ComboBox? decalFont, decalAlignV, decalFilament, decalPlateFilament, decalPlateShape, decalProfile, decalTop;
    private readonly Dictionary<string, NumericUpDown> decalNumbers = [];
    private readonly Dictionary<string, Control> decalRows = [];
    private readonly Dictionary<string, RadioButton> decalEffects = [];
    private CheckBox? decalPlate, decalPerspective;
    private Button? decalPlace, decalFromView, decalDelete, decalRotateHandle, decalScaleHandle;
    private StackPanel? decalTextSection, decalPlacementSection, decalEffectSection, decalShapeSection;
    private DecalFold? decalLayout, decalMore;

    private bool DecalHandleActive => decalOpen && decalHandle != TransformGizmoMode.None;
    /// <summary>A commit waits for its read-back: nothing may change the decal.</summary>
    private bool DecalEditBlocked => decalState?.Unresolved is not null;

    /// <summary>The one guard of every handler that writes the decal state: false while a commit waits for its read-back, even before
    /// the panel has been disabled for it (the queue marks it on its own thread); the panel is then refilled from the state.</summary>
    private bool DecalEditable()
    {
        if (!DecalEditBlocked) return true;
        // A forced refill: the box being typed into must not keep the refused input.
        Dispatcher.UIThread.Post(() => { if (decalOpen) { decalFillResets = true; decalPendingNumber = null; FillDecalPanel(); } });
        return false;
    }
    private bool DecalCommitting => decalQueue?.Busy == true;
    internal bool DecalToolOpen => decalOpen;
    internal DecalEditState? DecalToolState => decalState;

    // ---- availability ----

    private string? DecalToolReason()
    {
        if (busy && !DecalCommitting || closing || editor.IsSlicing) return LocalText.Get("Wait for the current operation to finish.");
        if (IsPreviewMode || PaintModeActive || CutToolActive) return LocalText.Get("Return to Prepare and finish the active tool first.");
        var snapshot = editor.Document.Snapshot();
        if (!editor.DecalToolServed(snapshot.ProjectAuthority is not null)) return LocalText.Get(DecalTexts.EngineMissing);
        int? target = null;
        if (decalOpen) target = decalObject;
        else if (!editor.Selection.IsEmpty)
        {
            if (EditorSession.DecalTarget(snapshot, editor.Selection) is not { } t) return LocalText.Get(DecalTexts.SelectTarget);
            target = t.Object;
        }
        return editor.DecalToolUnavailableReason(target) is { } why ? DecalErrorText(new(ErrorCode.InvalidArgument, why)) : null;
    }

    private Button CreateDecalToolButton(Panel host)
    {
        var button = decalButton = Tool("toolbar_text", DecalTexts.Tool, size: 32);
        button.Name = "DecalToolButton";
        button.Click += (_, _) => { if (decalOpen) CloseDecalTool(); else OpenDecalTool(); };
        viewport.SurfacePointer += OnDecalSurfacePointer;
        viewport.SurfaceTextMove += OnDecalCubePointer;
        // Any selection change cancels a deferred open (select-then-clear is a change too). Raised on the UI thread by list / viewport
        // selection; a selection set just before deferring (object list row) comes first.
        editor.SelectionChanged += _ => { if (Dispatcher.UIThread.CheckAccess()) OnDecalSelectionChanged(); else Dispatcher.UIThread.Post(OnDecalSelectionChanged); };
        viewport.TransformGizmoFinished += OnDecalHandleFinished;
        viewport.TransformGizmoFeedbackChanged += _ => { if (DecalHandleActive) RefreshDecalOverlay(); };
        // Nothing is sent while a handle is held; a release that changed something comes through TransformGizmoFinished.
        viewport.TransformGizmoDraggingChanged += OnDecalHandleDragging;
        host.DetachedFromVisualTree += (_, _) => { decalAfterClose.Drop(); CloseDecalTool(flush: false); };
        return button;
    }

    private void RefreshDecalToolAvailability()
    {
        var why = DecalToolReason();
        if (decalButton is not null)
        {
            decalButton.IsEnabled = why is null || decalOpen;
            ToolTip.SetTip(decalButton, LocalText.Get(DecalTexts.Tool) + (why is null ? "" : "\n" + why));
            ToolTip.SetShowOnDisabled(decalButton, true);
            MarkPaintToggle(decalButton, decalOpen);
        }
        var revision = editor.Document.Revision;
        if (revision != decalSeenRevision)
        {
            decalSeenRevision = revision;
            decalQueue?.RevisionChanged(revision);
            if (decalOpen && !DecalCommitting) ReloadDecalAfterRevision();
        }
        if (decalOpen && !DecalCommitting && (IsPreviewMode || PaintModeActive || CutToolActive || closing)) CloseDecalTool(flush: !closing);
    }

    // ---- open / close ----

    /// <summary>A new decal opened from Add part / negative part / modifier > Text: its preselected effect and the surface under the
    /// right click it is placed at (null: placed by the user's click, as from the toolbar).</summary>
    internal sealed record DecalNewRequest(string Effect, PaintHit? Hit);

    /// <summary>Opens the tool: a selected decal (<paramref name="key"/>), a new decal on the selected object, or a new standalone text
    /// object when nothing is selected. <paramref name="fresh"/>: how a new decal starts; ignored when an existing decal opens.</summary>
    internal void OpenDecalTool(string? key = null, DecalNewRequest? fresh = null)
    {
        // Another decal while the tool is open: the open one closes the usual way first (save, then close; dropped during a read-back; at
        // once after Esc) and the new one opens once it has closed. The same decal is not reopened. While a closed tool's text is being
        // generated no decal opens; a switch that waits for it runs once it is done.
        if (decalSettling is not null) { status.Text = LocalText.Get(DecalSettleWait); return; }
        if (decalOpen)
        {
            if (key is not null && decalState?.Key == key && !decalClosing) return;
            if (!CloseDecalToolFor(() => OpenDecalTool(key, fresh))) return;
        }
        if (!OpenAfterTransformFlush(() => OpenDecalTool(key, fresh))) return;
        CloseOtherModelTools(ModelToolOwner.Decal);
        if (key is null && DecalToolReason() is { } reason) { status.Text = reason; return; }
        var snapshot = editor.Document.Snapshot();
        DecalObjectInfo? owner = null; DecalInfo? loaded = null;
        var listCurrent = editor.DecalScene.Revision == snapshot.Revision;
        var selectedObject = EditorSession.DecalTarget(snapshot, editor.Selection) is { } st ? st.Object : (int?)null;
        // Whether to load an existing decal or start a new one is decided only from a current list; a stale or empty cache waits for it.
        if (!listCurrent && editor.DecalToolServed(snapshot.ProjectAuthority is not null))
        {
            // A cancellable "opening" state: Esc, another tool, a selection change or closing drops it.
            decalOpenAfterRead = key; decalOpenAfterReadNew = key is null; decalOpenAfterReadFresh = fresh;
            ShowDecalWaitingStatus(LocalText.Get(DecalTexts.WaitingForList));
            RequestDecalRead();
            return;
        }
        if (key is not null && editor.DecalScene.Find(key) is { } found) { owner = found.Object; loaded = found.Decal; }
        var target = owner?.Object ?? selectedObject;
        // A selected standalone text object is its own (only) decal: open that one instead of a new decal on it.
        if (loaded is null && target is { } selected && editor.DecalScene.Object(selected) is { } own && own.Decals.Count == 1 && own.Decals[0].Projection is null)
        { owner = own; loaded = own.Decals[0]; }
        if (editor.DecalToolUnavailableReason(target) is { } blocked) { status.Text = DecalErrorText(new(ErrorCode.InvalidArgument, blocked)); return; }
        CloseGizmo(); CloseCutPanel();
        // the Bambu handle shows whenever the text is placed and editable
        decalOpen = true; decalObject = target; decalHandle = TransformGizmoMode.SurfaceText;
        decalCloseMode = DecalCommitCloseOverride ?? DebugSettings.DecalCommitClose;
        decalSessionTemp = loaded is null ? Guid.NewGuid() : null; decalRetainedReason = null; decalOwnSelection = editor.Selection;
        decalReplyWarnings = null; decalReplyRevision = -1; decalSeenRevision = snapshot.Revision;
        decalInstance = WorkingInstanceFor(snapshot, target);
        if (loaded is not null) LoadDecal(loaded, owner!);
        else
        {
            var filament = target is { } o ? ObjectFilament(snapshot, o) : 1;
            // Engrave and the colour effects need a host (projected); a standalone text object is raised only.
            var state = DecalEditState.New(target is not null, target, filament, target is not null && fresh is not null ? fresh.Effect : DecalProtocol.Raise);
            var font = DefaultTextFont(InstalledTextFonts());
            state.FontPath = font?.Path;
            state.Text = new("Text", font?.Path ?? "", 10, Collection: font?.Collection ?? 0);   // a .ttc default: its own face
            state.Params = new() { Height = 1, Depth = 1, Width = 0.6, MinWall = DecalLineWidth.MinWall(configuration, filament) };
            decalFontMatch = DecalFontMatch.Found; decalFontFile = null; decalReplacementFont = null; decalReplacementHint = false; decalTextBaseline = null; decalSvg = false; decalLocked = false;
            decalCommitted = null; decalBounds = null;
            AttachDecalState(state);
        }
        viewport.CancelMove();
        if (decalState is { Projected: true })
        {
            viewport.SurfaceOwner = SurfaceGestureOwner.Decal;
            viewport.SurfacePickFilter = (o, _, v) => o == decalObject && IsDecalHost(o, v);
        }
        ApplyRetainedOnOpen();   // a change kept from a failed generation goes into the panel
        if (decalPanel is not null) decalPanel.IsVisible = true;
        ShowDecalPreviewModeBar(true);
        FillDecalPanel();
        PositionDecalPanel();
        RefreshDecalOverlay();
        RefreshDecalToolAvailability();
        if (loaded is null && fresh?.Hit is { } at) PlaceNewDecalAt(at);
        QueueDecalRead();
    }

    /// <summary>The menu's Text rows: the new decal goes where the right click was, as if the user had clicked there with the tool
    /// open. A point that is not on the decal's host leaves the decal for the user to place.</summary>
    private void PlaceNewDecalAt(PaintHit hit)
    {
        if (decalState is not { Projected: true, Placement: null } state || decalSvg || decalLocked || decalReloadWanted || !DecalEditable()) return;
        if (hit.ObjectIndex != decalObject || !IsDecalHost(hit.ObjectIndex, hit.VolumeIndex)) return;
        decalInstance = hit.InstanceIndex;
        decalQuiet.Press();
        MoveDecalTo(hit);
        var placed = state.Placement is not null;
        if (placed) state.MarkPlacement();
        decalQuiet.Release(placed); ArmDecalQuiet(); RefreshDecalOverlay();
    }

    private void AttachDecalState(DecalEditState state)
    {
        decalState = state;
        // A new state (open, reload) starts without a waiting change.
        decalQuiet.Cancel(); decalDebounce?.Stop(); decalSentEdit = decalCommittedEdit = state.EditNumber; decalSizeByPanel = false; decalCreateAttempted = false; decalSymbolFontPicked = false;
        // A reload replaced the state and the queue while the tool was closing to save: the old queue no longer closes the tool, so the
        // close and the switch kept for it end here.
        if (decalClosing || decalAfterClose.Waiting)
        {
            decalClosing = false; decalAfterClose.Drop();
            status.Text = LocalText.Get(DecalClose.SwitchDropped);
        }
        decalFillResets = true; // a newly loaded state replaces whatever the panel shows, edits in progress included
        decalMetricChange = null;
        var queue = new DecalSubmitQueue(state, DecalSenderOverride ?? editor.SendDecalEditAsync, () => editor.Document.Revision);
        // A result not yet applied on the UI thread counts as still saving: the queue counts it itself, under the lock that clears its
        // request in flight; the panel reports it applied.
        queue.Completed += (request, outcome) => Dispatcher.UIThread.Post(() => decalCompletions = ApplyDecalCompletionAsync(decalCompletions, queue, request, outcome));
        queue.PendingDropped += () => Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(queue, decalQueue)) return;
            // Held for a read-back (unresolved create or an update that added groups): resolve, do not reload over the edits.
            ReloadDecalAfterRevision();
        });
        decalQueue = queue;
        ResetDecalSession(state);   // the new state is the session base
    }

    private void LoadDecal(DecalInfo decal, DecalObjectInfo owner)
    {
        var (match, font) = decal.IsSvg ? (DecalFontMatch.Found, null) : DecalFonts.ForDecal(decal.Source.FontFile, decal.Source.FontSha256, InstalledTextFonts());
        decalFontMatch = match; decalFontFile = decal.Source.FontFile; decalSvg = decal.IsSvg; decalLocked = owner.NeedsConfirmation;
        decalCommitted = decal.Projection; decalBounds = decal.Bounds;
        // A missing font is replaced by the default font when the tool opens; decided again on every load.
        var replacement = !decal.IsSvg && match == DecalFontMatch.Missing ? DefaultTextFont(InstalledTextFonts()) : null;
        decalReplacementFont = replacement; decalReplacementHint = replacement is not null;
        AttachDecalState(DecalEditState.Load(decal, owner.Object, match == DecalFontMatch.Missing ? null : font?.Path, replacement?.Path, replacement?.Collection ?? 0));
        decalTextBaseline = replacement is null ? null : decalState!.Text with { FontPath = decalState.FontPath ?? "" };
    }

    internal bool DecalOpening => decalOpenAfterRead is not null || decalOpenAfterReadNew;

    private void CancelDeferredDecalOpen()
    {
        if (DecalOpening) { decalOpenAfterRead = null; decalOpenAfterReadNew = false; decalOpenAfterReadFresh = null; decalReopening = null; }
        ClearDecalWaitingStatus();
    }

    /// <summary>The exact status bar text the deferred open wrote; null when it wrote none. Only this text is cleared: the same words
    /// written by someone else (a conversion waiting for its read-back) are theirs to clear.</summary>
    private string? decalWaitingStatus;

    private void ShowDecalWaitingStatus(string text) { status.Text = text; decalWaitingStatus = text; }

    /// <summary>Clears the status bar line the deferred open wrote; any other text is kept.</summary>
    private void ClearDecalWaitingStatus()
    {
        if (decalWaitingStatus is { } own && status.Text == own) status.Text = "";
        decalWaitingStatus = null;
    }

    /// <summary>The status bar text a text-part conversion wrote while its read-back is outstanding; null otherwise.</summary>
    private string? decalConvertStatus;

    private void ShowConvertReadBackPending() { status.Text = decalConvertStatus = LocalText.Get(DecalTexts.ReadBackPending); }

    private void ClearConvertReadBackPending()
    {
        if (decalConvertStatus is { } own && status.Text == own) status.Text = "";
        decalConvertStatus = null;
    }

    /// <param name="flush">The user closes it (its button, another tool or page): a change still waiting is saved first and the tool
    /// closes once the queue is idle; while the last commit is being read back it stays open and says so. False when the decal is gone
    /// or deleted, the window closes, or Esc forces it: nothing is sent, the queued change is dropped.</param>
    /// <summary>Closes the tool on the way to <paramref name="next"/> (another tool, page, decal or a conversion): true when it is
    /// closed now and the caller goes on. Otherwise the caller stops and <paramref name="next"/> is kept as the one switch to run once
    /// the tool has closed (dropped during a read-back); a switch kept earlier is replaced, so only the last one runs, once.</summary>
    private bool CloseDecalToolFor(Action next)
    {
        // An open waiting for the current list gives way to this switch. The text of the closed tool is still being generated: the switch
        // waits for it (the last one wins).
        if (decalSettling is { } settling) { settling.Next = next; return false; }
        if (!decalOpen) { CancelDeferredDecalOpen(); return true; }
        // the tool closes now and generates; the switch runs once the result is read back (or not, on a failure)
        if (decalCloseMode && !closing) { CancelDeferredDecalOpen(); return CloseDecalToolGenerating(next) == DecalCloseOutcome.ClosedNow; }
        if (decalClosing)
        {
            decalAfterClose.Defer(next);
            CloseDecalTool();   // closes now when the queue is already idle: it runs next itself
            return false;
        }
        if (CloseDecalTool()) return true;
        if (decalClosing) decalAfterClose.Defer(next);
        return false;
    }

    /// <summary>A close the user did not ask for (the document changed: the decal or its object is gone, or a create can no longer be
    /// identified): a close waiting for the save and its kept switch end here; then the tool closes without sending.</summary>
    private void CloseDecalToolForDocumentChange()
    {
        if (decalClosing || decalAfterClose.Waiting)
        {
            decalClosing = false; decalAfterClose.Drop();
            status.Text = LocalText.Get(DecalClose.SwitchDropped);
        }
        var lost = decalCloseMode && DecalSessionChanged;
        CloseDecalTool(flush: false);
        // nothing is sent; the status says the changes were not generated
        if (lost) status.Text = LocalText.Get(DecalSettleObjectChanged);
    }

    /// <summary>Every condition a user close depends on, in one place: entries marked red, a read-back in progress, a change waiting or
    /// a request in flight / result not yet applied (save first), and edits the state holds that were never saved.</summary>
    private DecalCloseAction DecalCloseDecision(bool flush)
    {
        var queue = decalQueue;
        var user = flush && !closing;
        return DecalClose.Decide(user, decalQuiet.Pending || queue?.Pending is not null, queue?.Busy == true || DecalCompletionsWaiting,
            decalState?.Unresolved is not null, panelValid: !user || DecalPanelValid(), unsaved: DecalUnsaved);
    }

    /// <summary>The state was changed after the last commit or read-back and nothing is on its way: an existing decal, or a new one
    /// whose create was sent. A new decal never sent has nothing to lose and closes as before.</summary>
    private bool DecalUnsaved => decalState is { } s && (s.Key is not null || decalCreateAttempted) && s.EditNumber != decalCommittedEdit;

    private bool RefuseDecalClose(string reason)
    {
        decalClosing = false; decalAfterClose.Drop();
        SetDecalStatus(LocalText.Get(reason)); status.Text = LocalText.Get(reason);
        return false;
    }

    internal bool CloseDecalTool(bool flush = true)
    {
        CancelDeferredDecalOpen();
        if (!decalOpen) return true;
        // a user close generates the session's last state once; the panel goes at once
        if (decalCloseMode && flush && !closing) return CloseDecalToolGenerating(null) != DecalCloseOutcome.Refused;
        switch (DecalCloseDecision(flush))
        {
            case DecalCloseAction.FixEntries: return RefuseDecalClose(DecalTexts.FixInvalidFirst);
            case DecalCloseAction.WaitForReadBack: return RefuseDecalClose(DecalClose.WaitForReadBack);
            case DecalCloseAction.KeepUnsaved: return RefuseDecalClose(DecalClose.Unsaved);
            case DecalCloseAction.SaveThenClose:
                // The waiting change goes out now (queued behind one in flight); the tool closes when the queue is idle.
                if (decalQuiet.Flush()) { decalDebounce?.Stop(); SendDecalEdits(); }
                if (decalQueue?.Busy == true || DecalCompletionsWaiting)
                {
                    decalClosing = true;
                    SetDecalStatus(LocalText.Get(DecalClose.Saving)); status.Text = LocalText.Get(DecalClose.Saving);
                    return false;
                }
                // Nothing could be sent: what the state still holds decides (unsaved edits keep the tool open).
                if (DecalCloseDecision(flush) is DecalCloseAction.KeepUnsaved or DecalCloseAction.FixEntries) return RefuseDecalClose(DecalClose.Unsaved);
                break;
        }
        FinishDecalClose(keepPreview: false);
        return true;
    }

    /// <summary>The tool's panel, gestures and state go. <paramref name="keepPreview"/>: the preview stays on the model until the
    /// generation started by this close has its result.</summary>
    private void FinishDecalClose(bool keepPreview)
    {
        if (decalClosing && status.Text == LocalText.Get(DecalClose.Saving)) status.Text = "";
        decalClosing = false;
        decalOpen = false; decalDragging = decalPressed = false; decalHandle = TransformGizmoMode.None; decalReloadWanted = false; decalReplacementFont = null; decalReplacementHint = false; decalTextBaseline = null;
        if (viewport.SurfaceOwner == SurfaceGestureOwner.Decal) viewport.SurfaceOwner = SurfaceGestureOwner.None;
        viewport.SetOverlaySegments([], Vector3.Zero);
        viewport.SetTransformGizmo(TransformGizmoMode.None, default, editor.Document.Revision);
        decalQuiet.Cancel(); decalDebounce?.Stop();
        // A request in flight finishes on its own (a close does not withdraw it); a forced or internal close drops the queued change.
        decalQueue?.DropPending();
        // Every close ends the tool's progress card now (and its 0.5 s delay): the old queue finishing later shows nothing.
        EndDecalBusy(); decalWithdrawal = DecalWithdrawal.None; decalEscRequest = null; decalEscBase = null;
        decalState = null; decalQueue = null; decalObject = null; decalMetricChange = null;
        ClearDecalWaitingStatus();
        decalHistory = null; decalSessionTemp = null; decalRetainedReason = null;
        if (decalPanel is not null) decalPanel.IsVisible = false;
        if (keepPreview) ShowDecalPreviewModeBar(false); else EndDecalPreview();
        RefreshDecalToolAvailability();
        RefreshTransformHandles();
        RefreshHistoryButtons();
        if (decalAfterClose.Take() is { } next) next();
    }

    /// <summary>Esc: cancels a running drag, then drops the queued change, then closes the tool.</summary>
    private bool TryHandleDecalToolKey(KeyEventArgs e)
    {
        if (e.Key != Key.Escape || !decalOpen && !DecalOpening) return false;
        if (e.Source is TextBox) return false;
        if (!decalOpen) { e.Handled = true; CancelDeferredDecalOpen(); return true; }
        e.Handled = true;
        // Closing waits for a save: Esc drops the change, withdraws the request in flight (one that already published stays) and closes now.
        if (decalClosing) { decalQueue?.Withdraw(); CloseDecalTool(flush: false); return true; }
        if (decalDragging) { decalDragging = false; decalQuiet.Release(changed: false); ArmDecalQuiet(); viewport.CancelPaintGesture(); if (viewport.SurfaceTextMoving) viewport.CancelTransformGizmo(); if (decalState is { } s) s.Placement = decalDragStart; RefreshDecalOverlay(); return true; }
        if (decalHandle != TransformGizmoMode.None && viewport.TransformGizmoDragging) { viewport.CancelTransformGizmo(); RefreshDecalOverlay(); return true; }
        // Esc closes the tool and keeps the changes, generated as on the close button (as Orca).
        if (decalCloseMode) { CloseDecalTool(); return true; }
        // Esc drops a change waiting for the pause and the queued one and withdraws the one in flight. Edits enter the state at once, so
        // the state goes back to what is in flight (it may still have published: the cancel can arrive too late) or last committed, its
        // flags clear and the panel refills; a withdrawn one that did not publish puts it back to the committed values when its outcome
        // arrives (OnDecalWithdrawn). A waiting change that could not be sent anyway does not take an Esc of its own.
        var waiting = decalQuiet.Pending && decalState is { } ws && (ws.Key is not null || ws.Creating || ws.Projected && ws.Placement is not null);
        decalQuiet.Cancel(); decalDebounce?.Stop();
        var inFlight = decalQueue?.InFlight;
        if (decalQueue?.Withdraw() == true | waiting)
        {
            if (inFlight is not null) WithdrawDecalBusyByEsc();
            if (decalState is { } st)
            {
                // Back to the last published values at once, every unsent change flag cleared: the withdrawn request's own changes are gone from
                // the state, so a later edit never carries them. If the cancel is too late, its outcome rebases what was edited after the Esc on
                // the published values (OnDecalCompleted).
                st.Revert(null);
                decalSentEdit = decalCommittedEdit = st.EditNumber; decalPendingNumber = null; decalSizeByPanel = false; decalMetricChange = null;
                if (inFlight is not null) { decalEscRequest = inFlight; decalEscBase = DecalFields.Of(st); }
                decalFillResets = true; FillDecalPanel();
            }
            SetDecalStatus(DecalCommitting ? LocalText.Get(DecalTexts.Generating) : ""); RefreshDecalOverlay();
            return true;
        }
        CloseDecalTool(flush: false);
        return true;
    }

    // ---- scene state ----

    private int WorkingInstanceFor(SceneSnapshot snapshot, int? objectIndex)
    {
        if (objectIndex is not { } o || snapshot.Geometry is null) return 0;
        var count = snapshot.Geometry.Json.GetProperty("objects")[o].GetProperty("instances").GetArrayLength();
        int? selected = editor.Selection.Items.Where(x => x.ObjectIndex == o && x.InstanceIndex >= 0).Select(x => (int?)x.InstanceIndex).FirstOrDefault();
        var active = editor.Plates.ElementAtOrDefault(editor.ActivePlateIndex)?.Members.Where(m => m.ObjectIndex == o).Select(m => m.InstanceIndex) ?? [];
        return DecalPlacementMath.WorkingInstance(selected, active, count);
    }

    private static int ObjectFilament(SceneSnapshot snapshot, int o) =>
        ObjectListRows(snapshot.Geometry?.Json).FirstOrDefault(r => r.ObjectIndex == o && r.VolumeIndex < 0)?.Selected ?? 1;

    internal static ulong? VolumeId(JsonElement? scene, int o, int v)
    {
        if (scene is not { ValueKind: JsonValueKind.Object } s || !s.TryGetProperty("objects", out var objects) || o < 0 || o >= objects.GetArrayLength()) return null;
        if (!objects[o].TryGetProperty("volumes", out var volumes) || v < 0 || v >= volumes.GetArrayLength()) return null;
        var volume = volumes[v];
        return volume.TryGetProperty("volume_id", out var id) && id.TryGetUInt64(out var value) ? value
            : volume.TryGetProperty("id", out var pid) && pid.TryGetUInt64(out var stable) ? stable : null;
    }

    /// <summary>A host part: an ordinary model part of the object, not a part a decal generated.</summary>
    private bool IsDecalHost(int o, int v)
    {
        var scene = editor.SceneJson;
        if (scene is not { } s || o < 0) return false;
        var volume = s.GetProperty("objects")[o].GetProperty("volumes")[v];
        if (volume.TryGetProperty("type", out var type) && type.TryGetInt32(out var kind) && kind != 0) return false;
        return VolumeId(scene, o, v) is not { } id || editor.DecalScene.Object(o)?.DerivedParts.Contains(id) != true;
    }

    private bool IsDerivedPart(int o, int v) => VolumeId(editor.SceneJson, o, v) is { } id && editor.DecalScene.Object(o)?.DerivedParts.Contains(id) == true;

    // The panel loads or reloads a decal (and sends) only from a decal list read at the current document revision. Reads are
    // coalesced: one in flight; a request meanwhile marks "read again", and a list of an older revision is followed by another read.
    // Until a current list exists the panel waits: edits stay in it, nothing is sent.
    private bool decalReadAgain, decalReloadWanted;
    internal DecalSender? DecalSenderOverride { get; set; }
    internal Func<Task<KernelResult<DecalSceneState>>>? DecalListReader { get; set; }
    private string? decalOpenAfterRead;
    private bool decalOpenAfterReadNew;
    private DecalNewRequest? decalOpenAfterReadFresh;

    private bool DecalWaiting => decalOpen && (decalReloadWanted || decalState?.Unresolved is not null);

    /// <summary>Reads the decal list for the current revision when it is stale and refreshes the object list. A revision whose reads
    /// failed (one retry) is not read again automatically (no loop).</summary>
    private void QueueDecalRead()
    {
        var snapshot = editor.Document.Snapshot();
        if (snapshot.Geometry is null || editor.DecalScene.Revision == snapshot.Revision || decalReadFailedRevision == snapshot.Revision
            || !editor.DecalToolServed(snapshot.ProjectAuthority is not null)) return;
        RequestDecalRead();
    }

    private void RequestDecalRead()
    {
        if (decalReading) { decalReadAgain = true; return; }
        _ = ReadDecalsForToolAsync();
    }

    private async Task ReadDecalsForToolAsync()
    {
        if (decalReading) { decalReadAgain = true; return; }
        decalReading = true; decalReadAgain = false;
        // One retry, then stop for this revision (no request loop on a persistent Busy / protocol error).
        KernelResult<DecalSceneState>? read = null;
        var revision = editor.Document.Revision;
        try
        {
            var reader = DecalListReader ?? (() => editor.ReadDecalsAsync());
            read = await reader();
            if (!read.IsSuccess) read = await reader();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { read = new(ErrorCode.InternalError, null, ex.Message); }
        finally { decalReading = false; }
        if (closing) return;
        var current = editor.Document.Revision;
        if (read is not { IsSuccess: true })
        {
            decalReadFailedRevision = revision;
            var text = DecalErrorText(new(read?.ErrorCode ?? ErrorCode.InternalError, read?.Message));
            // A waiting panel stays waiting (never loads the old list, never drops an unresolved hold on a read failure alone).
            if (decalOpen) SetDecalStatus(DecalWaiting ? LocalText.Get(decalState?.Unresolved is not null ? DecalTexts.ReadBackPending : DecalTexts.WaitingForList) + "\n" + text : text);
            else if (decalOpenAfterRead is not null || decalOpenAfterReadNew) ShowDecalWaitingStatus(LocalText.Get(DecalTexts.WaitingForList) + "\n" + text);
            else status.Text = text;
            if (current != revision || decalReadAgain && current != decalReadFailedRevision) { decalReadAgain = false; RequestDecalRead(); }
            return;
        }
        viewport.RefreshHiddenVolumes();
        var signature = JsonSerializer.Serialize(new { editor.DecalScene.Objects, Parts = editor.DecalScene.TextParts.ToDictionary(x => x.Key.ToString(CultureInfo.InvariantCulture), x => x.Value) });
        if (signature != decalSceneSignature) { decalSceneSignature = signature; RefreshSidebar(); }
        // The reading line goes once nothing waits for a list any more, or before the deferred open happens now; an older list keeps it
        // while the open still waits.
        if (editor.DecalScene.Revision == current || !DecalOpening) ClearDecalWaitingStatus();
        if (editor.DecalScene.Revision == current) ClearConvertReadBackPending();
        if (editor.DecalScene.Revision == current) { PruneRetained(); ApplyCurrentDecalList(); }
        if (editor.DecalScene.Revision != editor.Document.Revision || decalReadAgain) { decalReadAgain = false; if (editor.DecalScene.Revision != editor.Document.Revision) RequestDecalRead(); }
    }

    private void ApplyCurrentDecalList()
    {
        if (decalOpenAfterRead is not null || decalOpenAfterReadNew)
        {
            var key = decalOpenAfterRead; var fresh = decalOpenAfterReadFresh;
            decalOpenAfterRead = null; decalOpenAfterReadNew = false; decalOpenAfterReadFresh = null;
            // Still the current request: any selection change meanwhile cancelled it.
            if (!decalOpen) OpenDecalTool(key, fresh);
            return;
        }
        if (!decalOpen || decalState is not { } state || DecalCommitting) return;
        if (state.Unresolved is not null) { TryResolveDecal(); return; }
        if (state.Key is not { } current) return;
        if (editor.DecalScene.Find(current) is not { } found) { CloseDecalToolForDocumentChange(); return; }
        if (decalReloadWanted)
        {
            decalReloadWanted = false;
            // someone else's revision while the session has changes: they go on top of the reloaded decal
            var carry = decalCloseMode && DecalSessionChanged ? SessionFields(state) : null;
            decalObject = found.Object.Object;
            decalInstance = WorkingInstanceFor(editor.Document.Snapshot(), decalObject);
            LoadDecal(found.Decal, found.Object);
            if (carry is not null && decalState is { } reloaded && decalHistory is { } history) { ApplyDecalFields(reloaded, carry); history.Record(SessionFields(reloaded)); }
            decalReplyWarnings = null;
            if (decalStatus?.Text == LocalText.Get(DecalTexts.WaitingForList) || decalStatus?.Text?.StartsWith(LocalText.Get(DecalTexts.WaitingForList), StringComparison.Ordinal) == true) SetDecalStatus("");
        }
        else
        {
            decalBounds = found.Decal.Bounds;
            decalLocked = found.Object.NeedsConfirmation;
            if (!state.TextDirty && !state.PlacementDirty) decalCommitted = found.Decal.Projection;
        }
        FillDecalPanel(); RefreshDecalOverlay();
    }

    private void TryResolveDecal()
    {
        if (!decalOpen || decalState is not { Unresolved: not null } state || DecalCommitting || editor.DecalScene.Revision != editor.Document.Revision) return;
        var update = state.Unresolved!.Create.Op == DecalEditOp.Update;
        var outcome = state.Resolve(editor.DecalScene, editor.Document.Revision);
        if (outcome == DecalResolve.Waiting) return;
        if (outcome == DecalResolve.Lost)
        {
            decalQueue?.DropPending();
            // The revision moved on: an update's decal is known and the list is current, so it is reloaded from it; a create cannot be
            // identified: nothing is guessed, the tool closes with the plain text.
            if (update) { decalReloadWanted = true; ApplyCurrentDecalList(); SetDecalStatus(LocalText.Get(DecalTexts.ReadBackReloaded)); return; }
            var text = LocalText.Get(DecalTexts.ReadBackLost);
            CloseDecalToolForDocumentChange();
            status.Text = text;
            return;
        }
        var resend = outcome == DecalResolve.ResolvedResend;
        DecalInfo? resolved = null;
        if (state.Key is { } key && editor.DecalScene.Find(key) is { } found) { decalObject ??= found.Object.Object; decalCommitted = found.Decal.Projection; decalBounds = found.Decal.Bounds; resolved = found.Decal; }
        decalQueue?.DropPending();
        SetDecalStatus(DecalWarningText(resolved, decalReplyWarnings));
        FillDecalPanel(); RefreshDecalOverlay();
        RefreshSidebar();
        if (resend) SubmitDecal();
    }

    /// <summary>Someone else's revision (undo, another edit) or a request refused at another revision: the panel waits for the
    /// list of the current revision and then reloads the decal by its key (or closes when it is gone).</summary>
    private void ReloadDecalAfterRevision()
    {
        if (decalState?.Key is null && decalState?.Unresolved is null)
        { if (decalState is { Projected: true, Placement: null }) return; if (decalObject is { } o && !ObjectExists(o)) CloseDecalToolForDocumentChange(); return; }
        if (decalState?.Unresolved is null) { decalReloadWanted = true; decalDragging = decalPressed = false; FillDecalPanel(); RefreshDecalHandle(); }
        if (editor.DecalScene.Revision == editor.Document.Revision) { ApplyCurrentDecalList(); return; }
        SetDecalStatus(LocalText.Get(DecalTexts.WaitingForList));
        RequestDecalRead();
    }

    private bool ObjectExists(int o) => editor.SceneJson is { } s && o >= 0 && o < s.GetProperty("objects").GetArrayLength();

    // ---- submitting ----

    /// <summary>A panel or gesture change ready to send. Nothing is sent before a projected decal is placed, for invalid inputs, or
    /// for text changes without a font.</summary>
    private void SubmitDecal(DecalEditOp? op = null)
    {
        if (decalState is not { } state || decalQueue is not { } queue || decalLocked) return;
        if (decalCloseMode && op is null) { RecordDecalStep(); return; }
        if (op is null && !DecalPanelValid()) return;
        if (op is null && state.Key is null && !state.Creating && (state.Projected ? state.Placement is null : true)) return;
        if (op is null && state.TextDirty && state.FontPath is null)
        { SetDecalStatus(string.Format(CultureInfo.InvariantCulture, LocalText.Get(DecalTexts.FontMissing), decalFontFile ?? "?")); return; }
        // Waiting for a list of the current revision: the change stays in the panel; this edit is a manual retry of the read. A delete
        // waits as well.
        if (DecalWaiting) { SetDecalStatus(LocalText.Get(state.Unresolved is not null ? DecalTexts.ReadBackPending : DecalTexts.WaitingForList)); RequestDecalRead(); return; }
        if (state.Placement is { } p && DecalFrame() is { } frame) state.Placement = DecalPlacementMath.Regularise(p, frame, CameraUp());
        // Busy only for a request the queue took: a refused one has no completion that would clear it.
        var request = state.Assemble(op);
        var superseding = queue.Busy;
        if (!queue.Submit(request)) { SetDecalStatus(LocalText.Get(DecalTexts.ReadBackPending)); RequestDecalRead(); return; }
        // One card per tool, shown after 0.5 s; a newer change withdraws the one in flight.
        BeginDecalBusy(queue, superseding);
        if (request.Op == DecalEditOp.Create) decalCreateAttempted = true;
        decalSentEdit = state.EditNumber;
        busy = true;
        SetDecalStatus(LocalText.Get(DecalTexts.Generating));
        UpdateAvailability();
        RefreshDecalOverlay();
    }

    // Completions apply in order; a committed one first prepares its scene off the UI thread, the window still busy from the submit.
    private Task decalCompletions = Task.CompletedTask;
    private async Task ApplyDecalCompletionAsync(Task previous, DecalSubmitQueue queue, DecalEditRequest request, DecalSendOutcome outcome)
    {
        await previous;
        var counted = true;
        try
        {
            if (outcome.Result.IsSuccess && !outcome.NotSent) await PrepareSceneRefreshAsync();
            queue.ResultApplied(); counted = false;
            OnDecalCompleted(queue, request, outcome);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (counted) queue.ResultApplied();
            if (decalSettling is { } settle && ReferenceEquals(settle.Queue, queue))
            {
                Vela.Application.Diagnostics.AppLog.Error("decal", "applying a decal result failed: " + ex.Message);
                // Published already: it is in the document, so it is not kept for a retry (that would commit it twice); the scene and the decal
                // list are read again. Not published: a failure as usual.
                if (outcome.Result.IsSuccess && !outcome.NotSent) OnDecalSettleCompleted(settle, queue, request, outcome with { Decal = null }, refreshFailed: true);
                else OnDecalSettleCompleted(settle, queue, request, new(new(ErrorCode.InternalError, ex.Message), editor.Document.Revision));
                return;
            }
            DecalBusyCompleted(queue);
            // A close waiting for this save cannot tell whether it is saved: the tool stays open with the error and the kept switch is not
            // carried out.
            if (ReferenceEquals(queue, decalQueue) && (decalClosing || decalAfterClose.Waiting)) { decalClosing = false; decalAfterClose.Drop(); }
            Vela.Application.Diagnostics.AppLog.Error("decal", "applying a decal result failed: " + ex.Message);
            if (!queue.Busy) busy = false;
            if (!closing) { status.Text = ErrorCode.InternalError.ToString(); UpdateAvailability(); }
        }
    }

    private void OnDecalCompleted(DecalSubmitQueue queue, DecalEditRequest request, DecalSendOutcome outcome)
    {
        // the generation of a closed tool is the window's
        if (decalSettling is { } settle && ReferenceEquals(settle.Queue, queue)) { OnDecalSettleCompleted(settle, queue, request, outcome); return; }
        if (!queue.Busy) busy = false;
        DecalBusyCompleted(queue);
        if (closing) return;
        var current = ReferenceEquals(queue, decalQueue);
        // Withdrawn by a newer change, Esc or the card and not published: nothing happened.
        var escaped = current && ReferenceEquals(request, decalEscRequest);
        if (escaped) decalEscRequest = null;
        if (escaped && !(outcome.Result.IsSuccess && !outcome.NotSent)) decalEscBase = null;
        if (outcome.Withdrawn) { OnDecalWithdrawn(queue, current); return; }
        if (current && !queue.Busy) decalWithdrawal = DecalWithdrawal.None;
        if (outcome.Result.IsSuccess && !outcome.NotSent)
        {
            decalSeenRevision = outcome.Revision;
            if (current)
            {
                if (request.EditNumber > decalCommittedEdit) decalCommittedEdit = request.EditNumber;
                // A committed text change is what the derived parts have now.
                if (decalTextBaseline is not null && request.CarriesText && request.Op != DecalEditOp.Delete && request.Source is { } committed) decalTextBaseline = committed;
                // The text was regenerated with the panel's font: the hint no longer holds (the preview's mark stays).
                if (request.CarriesText && request.Op != DecalEditOp.Delete) decalReplacementHint = false;
                if (outcome.Decal is { } d) { decalCommitted = d.Projection; decalBounds = d.Bounds ?? decalBounds; }
                decalReplyWarnings = outcome.Warnings; decalReplyRevision = outcome.Revision;
            }
            RefreshScene();
            if (current && request.Op == DecalEditOp.Delete) { ForgetRetained(decalState?.Key); CloseDecalTool(flush: false); return; }
            // an explicit request in the tool (Place on plate) committed: its values are the new session base
            if (current && decalState is { } committedState) RebaseDecalSessionOnSaved(committedState);
            // Committed but not read back: the list is read again and the decal found by its new key.
            if (current && (outcome.Unresolved || decalState?.Unresolved is not null)) RequestDecalRead();
            // While the commit is unresolved its status wins; the warnings show once it resolves.
            if (current && decalState?.Unresolved is not null) SetDecalStatus(LocalText.Get(DecalTexts.ReadBackPending));
            else if (current && !queue.Busy) SetDecalStatus(DecalWarningText(outcome.Decal, outcome.Warnings) + (outcome.Result.Message is { } note ? "\n" + LocalText.Get(note) : ""));
            if (current && request.Op == DecalEditOp.Create && decalObject is null && outcome.Decal is { } made && editor.DecalScene.Find(made.Key) is { } owner) decalObject = owner.Object.Object;
            // Esc withdrew it, too late: it published. Its values are the new base; only what was edited after the Esc goes on top.
            if (escaped && decalState?.Unresolved is null) RebaseAfterLateWithdrawal(outcome.PendingHeld);
            // Withdrawn by the card's Cancel, published after all: the held change goes out now, assembled from the state.
            else if (current && outcome.PendingHeld && decalState?.Unresolved is null) SubmitDecal();
        }
        else
        {
            if (!(outcome.NotSent && outcome.Result.Message == EditorSession.SceneChangedBeforeDecal))
                Vela.Application.Diagnostics.AppLog.Warning("decal", DecalTexts.FailureLog(request.Op.ToString(), outcome.Result.ErrorCode, outcome.Result.Message));
            if (current && outcome.NotSent && outcome.Result.Message == EditorSession.SceneChangedBeforeDecal) { SetDecalStatus(""); ReloadDecalAfterRevision(); }
            else if (current) { decalState?.RevertPlacement(request, decalCommitted); SetDecalStatus(DecalErrorText(outcome.Result)); }
            else status.Text = DecalErrorText(outcome.Result);
            UpdateAvailability();
        }
        if (current) { FillDecalPanel(); RefreshDecalOverlay(); }
        // The object list locks this decal's filament while its commit is unresolved.
        if (current && decalState?.Unresolved is not null) RefreshSidebar();
        // A reload wanted while our own request was in flight happens once the queue is idle (from a current list only).
        if (current && !queue.Busy && decalReloadWanted) ReloadDecalAfterRevision();
        // a selection made while "Place on plate" was on its way is handled now that it is done
        if (current && decalCloseMode && !queue.Busy && decalOpen) OnDecalSelectionChanged();
        // A close waiting for the save: done when the queue is idle; a failure keeps the tool open with its message.
        if (current && decalClosing && !queue.Busy && !DecalCompletionsWaiting)
        {
            // Saved but not read back (the queue dropped what waited): the tool stays open, the switch is dropped and the panel keeps reading
            // and resends from the current list.
            if (decalState?.Unresolved is not null)
            {
                decalClosing = false; decalAfterClose.Drop();
                SetDecalStatus(LocalText.Get(DecalClose.WaitForReadBack)); status.Text = LocalText.Get(DecalClose.WaitForReadBack);
            }
            else if (outcome.Result.IsSuccess && !outcome.NotSent) CloseDecalTool();
            else { decalClosing = false; decalAfterClose.Drop(); if (status.Text == LocalText.Get(DecalClose.Saving)) status.Text = ""; }
        }
    }

    /// <summary>The plain text of a failure; an engine text the tables do not have is shown through LocalText after the prefix.</summary>
    internal static string DecalErrorText(KernelResult result)
    {
        var message = result.Message;
        if (string.IsNullOrWhiteSpace(message)) return LocalText.Get(DecalTexts.EngineFailed);
        if (message == EditorSession.PlateObjectsLocked) return LocalText.Get(DecalTexts.LockedPlate);
        if (DecalTexts.Message(message) is { } plain) return LocalText.Get(plain);
        if (typeof(DecalTexts).GetFields().Any(f => f.IsLiteral && (string?)f.GetRawConstantValue() == message)) return LocalText.Get(message);
        return LocalText.Get(DecalTexts.Prefix) + LocalText.Get(message);
    }

    /// <summary>The reply's warnings in the same revision, else the read-back ones.</summary>
    private string DecalWarningText(DecalInfo? decal, IReadOnlyList<DecalWarningInfo>? reply)
    {
        var warnings = (reply is not null && decalReplyRevision == editor.Document.Revision ? reply : decal?.Warnings ?? []).Where(x => DecalTexts.Shown(x, DebugSettings.Enabled)).ToList();
        double? minWall = decal?.Params.TryGetValue("minWall", out var w) == true && double.TryParse(w, NumberStyles.Float, CultureInfo.InvariantCulture, out var mw) ? mw : decalState?.Params.MinWall;
        return string.Join("\n", warnings.Select(x => DecalTexts.Warning(x, minWall is { } stored ? DecalScale().Shown("minWall", stored) : null)).Select(x => string.Format(CultureInfo.InvariantCulture, LocalText.Get(x.Source), x.Arguments)).Distinct());
    }

    private void SetDecalStatus(string text)
    {
        if (decalStatus is null) return;
        decalStatus.Text = text;
        // The reason a kept change was not generated is red; any other text is plain.
        decalStatus.Foreground = text.Length > 0 && text == decalRetainedReason ? DecalDanger : DecalInk;
    }

    // ---- placement interaction ----

    private static DecalVector D(Vector3 v) => new(v.X, v.Y, v.Z);
    private static Vector3 V(DecalVector v) => new((float)v.X, (float)v.Y, (float)v.Z);
    private DecalVector CameraUp() => D(viewport.Camera.Up);
    private DecalVector CameraEye() => D(viewport.Camera.Target + viewport.Camera.Backward * (float)viewport.Camera.Distance);

    private DecalInstanceFrame? DecalFrame()
    {
        // The instance as shown, moves not yet synchronised included.
        if (decalObject is not { } o || ShownSceneJson is not { } scene) return null;
        try { return new(ModelTransforms.InstanceMatrix(scene, o, decalInstance)); }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or IndexOutOfRangeException or KeyNotFoundException) { return null; }
    }

    // Filtered world rays on the working instance's host parts (smoothing and preview).
    private DecalRayCast DecalCast() => (origin, direction) =>
        decalObject is { } o && viewport.PickRay(V(origin), V(direction), (oo, ii, vv) => oo == o && ii == decalInstance && IsDecalHost(oo, vv)) is { } h
            ? new DecalSurfaceHit(D(h.WorldHit), D(h.WorldNormal)) : null;

    private void OnDecalSurfacePointer(PaintPointerEvent e)
    {
        if (!decalOpen || viewport.SurfaceOwner != SurfaceGestureOwner.Decal || decalState is not { Projected: true } state || decalSvg || decalLocked || decalReloadWanted || !DecalEditable()) return;
        switch (e.Kind)
        {
            case PaintPointerKind.Hover when state.Placement is null:
                if (e.Hit is { } h) viewport.SetOverlaySegments(DecalPlacementMath.Cross(D(h.WorldHit), D(h.WorldNormal), CameraUp(), 1.5).Select(V).ToArray(), new(1, .35f, .03f));
                else viewport.SetOverlaySegments([], Vector3.Zero);
                break;
            case PaintPointerKind.Down when e.Hit is { } hit:
                if (state.Placement is null) { decalPressed = true; decalInstance = hit.InstanceIndex; decalQuiet.Press(); ArmDecalQuiet(); break; }
                decalInstance = hit.InstanceIndex;
                if (InsideCard(hit)) { decalDragging = true; decalDragStart = state.Placement; decalQuiet.Press(); ArmDecalQuiet(); }
                break;
            case PaintPointerKind.Move when decalDragging:
                if (e.Hit is { } m && m.InstanceIndex == decalInstance) { MoveDecalTo(m); RefreshDecalOverlay(); }
                break;
            case PaintPointerKind.Up when decalPressed && state.Placement is null:
                decalPressed = false;
                // The first placement, like a released drag, waits for the pause.
                var placed = false;
                if (e.Hit is { } up && up.InstanceIndex == decalInstance) { MoveDecalTo(up); state.MarkPlacement(); placed = true; }
                decalQuiet.Release(placed); ArmDecalQuiet(); RefreshDecalOverlay();
                break;
            case PaintPointerKind.Up when decalDragging:
                decalDragging = false;
                var moved = !Equals(state.Placement, decalDragStart);
                if (moved) state.MarkPlacement();
                decalQuiet.Release(moved); ArmDecalQuiet(); RefreshDecalOverlay();
                break;
            case PaintPointerKind.Cancel:
                if (decalPressed || decalDragging) { decalQuiet.Release(changed: false); ArmDecalQuiet(); }
                decalPressed = false;
                if (decalDragging) { decalDragging = false; state.Placement = decalDragStart; RefreshDecalOverlay(); }
                break;
        }
    }

    /// <summary>The move cube of the Bambu handle: a press anywhere on the cube starts the same move as a press inside the card;
    /// moves, release and cancel go as for that drag.</summary>
    private void OnDecalCubePointer(PaintPointerEvent e)
    {
        if (!decalOpen && !decalDragging) return;   // the text tool's handle
        if (e.Kind == PaintPointerKind.Down)
        {
            if (!decalOpen || decalState is not { Projected: true, Placement: not null } state || decalSvg || decalLocked || decalReloadWanted || !DecalEditable())
            { viewport.CancelTransformGizmo(); return; }
            decalDragging = true; decalDragStart = state.Placement; decalQuiet.Press(); ArmDecalQuiet();
            return;
        }
        if (!decalDragging) return;
        OnDecalSurfacePointer(e);
    }

    private void MoveDecalTo(PaintHit hit)
    {
        if (decalState is not { } state || DecalFrame() is not { } frame) return;
        var pick = new DecalSurfaceHit(D(hit.WorldHit), D(hit.WorldNormal));
        var upWorld = state.Placement is { } p ? frame.DirectionToWorld(p.Up) : CameraUp();
        var normal = DecalPlacementMath.SmoothNormal(pick, DecalCardBounds(), upWorld, DecalCast());
        var first = state.Placement is null;
        state.Placement = DecalPlacementMath.Place(state.Placement, pick, normal, frame, CameraUp());
        if (first)
        {
            // The values shown before the first placement are world mm (as official: a new text volume is world-sized); stored as object
            // units on this instance. The boxes keep showing the same numbers.
            state.Params = DecalPanelScale.Of(state.Projected, state.Placement, frame.Linear3x3()).FirstPlacement(state.Params);
            FillDecalPanel();
        }
    }

    /// <summary>The graphic box of the card: the derived decal's bounds, else (a new decal, or before its first result) the box of the
    /// outline the preview shows now; null when neither exists yet (the callers fall back to a placeholder box).</summary>
    /// <summary>Test seam: the card box the outline, the press test and the handle use now.</summary>
    internal double[] DecalCardBox => DecalCardBounds() ?? [-5, -2, 5, 2];
    private double[]? DecalCardBounds()
    {
        if (decalBounds is { Length: 4 } b) return b;
        if (decalState is null || DecalMaskBox(DecalPreviewSource(decalState)) is not { } m || !(m.X1 > m.X0 && m.Y1 > m.Y0)) return null;
        return [m.X0, m.Y0, m.X1, m.Y1];
    }

    private bool InsideCard(PaintHit hit)
    {
        if (decalState?.Placement is not { } p || DecalFrame() is not { } frame) return false;
        var rel = frame.PointToObject(D(hit.WorldHit)) - p.Centre;
        var u = DecalPlacementMath.Right(p).Dot(rel) - p.OffX; var v = p.Up.Normalized().Dot(rel) - p.OffY;
        var det = p.L00 * p.L11 - p.L01 * p.L10;
        var gx = (p.L11 * u - p.L01 * v) / det; var gy = (-p.L10 * u + p.L00 * v) / det;
        var b = DecalCardBounds() ?? [-5, -5, 5, 5];
        return gx >= b[0] - 1 && gx <= b[2] + 1 && gy >= b[1] - 1 && gy <= b[3] + 1;
    }

    /// <summary>The outline of the card projected on the host: solid while dragging, dashed until the result is back.</summary>
    private void RefreshDecalOverlay()
    {
        RefreshDecalPreview();
        if (!decalOpen) { viewport.SetOverlaySegments([], Vector3.Zero); return; }
        if (decalState is not { Projected: true } state || state.Placement is not { } placement || DecalFrame() is not { } frame) { RefreshDecalHandle(); return; }
        // The outline is cast on the scene picker; while it is (re)building after a scene change the UI thread must not wait for it.
        var ready = viewport.ScenePickerReady();
        if (!ready.IsCompleted) { DeferDecalOverlay(ready); RefreshDecalHandle(); return; }
        decalOverlayWait = null;
        var (shown, k) = DecalShownPlacement(placement, frame);
        var bounds = (DecalCardBounds() ?? [-5, -2, 5, 2]).Select(x => x * k).ToArray();
        var diagonal = ObjectDiagonal();
        var segments = DecalPlacementMath.OutlineSegments(DecalPlacementMath.OutlineRays(shown, bounds, diagonal, frame), DecalCast()).ToList();
        var centre = frame.PointToWorld(shown.Centre);
        segments.AddRange(DecalPlacementMath.Cross(centre, frame.DirectionToWorld(shown.Dir), frame.DirectionToWorld(shown.Up), 1));
        // Dashed while a result is pending; a colour-only decal shows through the effective paint once committed.
        var pending = DecalCommitting || state.PlacementDirty;
        viewport.SetOverlaySegments(segments.Select(V).ToArray(), new(1, .35f, .03f), dashed: pending && !decalDragging);
        RefreshDecalHandle();
    }

    private Task? decalOverlayWait;

    private void DeferDecalOverlay(Task ready)
    {
        if (ReferenceEquals(decalOverlayWait, ready)) return;
        decalOverlayWait = ready;
        _ = ready.ContinueWith(_ => Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(decalOverlayWait, ready)) return;
            decalOverlayWait = null;
            RefreshDecalOverlay();
        }), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private double ObjectDiagonal()
    {
        if (decalObject is not { } o) return 100;
        var lo = new Vector3(float.MaxValue); var hi = new Vector3(float.MinValue);
        foreach (var mesh in ShownMeshes.Where(m => m.ObjectIndex == o && m.InstanceIndex == decalInstance && m.IsModelPart))
            for (var i = 0; i + 2 < mesh.Mesh.Vertices.Length; i += 3)
            {
                var p = Vector3.Transform(new Vector3(mesh.Mesh.Vertices[i], mesh.Mesh.Vertices[i + 1], mesh.Mesh.Vertices[i + 2]), MeshPicker.ToMatrix(mesh.Transform));
                lo = Vector3.Min(lo, p); hi = Vector3.Max(hi, p);
            }
        var world = lo.X > hi.X ? 100 : (hi - lo).Length();
        var scale = DecalFrame() is { } f ? new[] { f.DirectionToWorld(new(1, 0, 0)).Length, f.DirectionToWorld(new(0, 1, 0)).Length, f.DirectionToWorld(new(0, 0, 1)).Length }.Min() : 1;
        return world / Math.Max(scale, 1e-6) + 10;
    }

    // ---- rotate / scale handles ----

    private void ToggleDecalHandle(TransformGizmoMode mode)
    {
        decalHandle = decalHandle == mode ? TransformGizmoMode.SurfaceText : mode;
        FillDecalPanel(); RefreshDecalHandle();
    }

    private void RefreshDecalHandle()
    {
        if (!DecalHandleActive || decalState?.Placement is not { } p || DecalFrame() is not { } frame || decalSvg || decalLocked || decalReloadWanted || DecalEditBlocked
            || decalHandle == TransformGizmoMode.Scale && decalState.FontPath is null)
        {
            if (decalOpen && decalHandle is TransformGizmoMode.Rotate or TransformGizmoMode.Scale && (decalState?.Placement is null || decalHandle == TransformGizmoMode.Scale && decalState?.FontPath is null)) decalHandle = TransformGizmoMode.SurfaceText;
            if (decalOpen && !viewport.TransformGizmoDragging && !viewport.SurfaceTextMoving) viewport.SetTransformGizmo(TransformGizmoMode.None, default, editor.Document.Revision);
            return;
        }
        if (viewport.TransformGizmoDragging) return;
        var (pivot, x, y, z) = DecalPlacementMath.Handle(p, frame);
        var basis = new Matrix4x4((float)x.X, (float)x.Y, (float)x.Z, 0, (float)y.X, (float)y.Y, (float)y.Z, 0, (float)z.X, (float)z.Y, (float)z.Z, 0, 0, 0, 0, 1);
        var b = DecalCardBounds() ?? [-5, -5, 5, 5];
        var size = (float)Math.Max(b[2] - b[0], b[3] - b[1]);
        // the ring radius 5 mm + half the glyph box diagonal (world)
        var ring = (float)(5 + (frame.PointToWorld(DecalPlacementMath.CardPoint(p, b[2], b[3])) - frame.PointToWorld(DecalPlacementMath.CardPoint(p, b[0], b[1]))).Length / 2);
        try { viewport.SetTransformGizmo(decalHandle, V(pivot), editor.Document.Revision, basis, new(size, size, size), previewSelection: false, ringRadius: ring); }
        catch (ArgumentException) { viewport.SetTransformGizmo(TransformGizmoMode.None, default, editor.Document.Revision); }
    }

    private void OnDecalHandleDragging(bool dragging)
    {
        if (!DecalHandleActive) return;
        // The scale handle changes the size the spacing in mm stands for: a typed spacing ends before the drag. Nothing is held across the
        // drag (a cancelled drag or a release without movement ends nothing).
        if (dragging && decalHandle == TransformGizmoMode.Scale) CommitPendingGapInput();
        if (dragging) decalQuiet.Press(); else decalQuiet.Release(changed: false);
        ArmDecalQuiet();
    }

    private void OnDecalHandleFinished(TransformGizmoDelta delta)
    {
        if (!DecalHandleActive || closing || !DecalEditable() || decalState is not { } state || state.Placement is not { } p || DecalFrame() is not { } frame) return;
        var w = delta.WorldMatrix;
        DecalMetricChange? change = null;
        if (delta.Mode == TransformGizmoMode.Rotate)
        {
            state.Placement = DecalPlacementMath.Rotate(p, [w[0], w[1], w[2], w[4], w[5], w[6], w[8], w[9], w[10]], frame, CameraUp());
            state.MarkPlacement();
        }
        else if (delta.Mode == TransformGizmoMode.Scale && state.FontPath is not null)
        {
            change = BeginDecalMetricChange();
            state.Text = state.Text with { Size = DecalPlacementMath.ScaledSize(state.Text.Size, DecalPlacementMath.UniformScale(w)) };
            state.MarkText();
            decalSizeByPanel = false;   // the handle keeps the grey stand-in
        }
        else return;
        decalQuiet.Release(changed: true);
        viewport.CancelTransformGizmo();
        try { FillDecalPanel(); }
        finally { if (change is not null) EndDecalMetricChange(change); }
        ArmDecalQuiet();
        RefreshDecalOverlay();
    }

    // ---- panel (layout in MainWindow.DecalPanel.cs) ----

    private string? decalPendingNumber;
    private bool decalPendingIsText;

    /// <summary>A change: the pause starts again.</summary>
    private void ReportDecalChange() { decalQuiet.Change(); ArmDecalQuiet(); if (decalCloseMode) RefreshDecalSessionUi(); }

    private void ArmDecalQuiet()
    {
        if (decalDebounce is null)
        {
            decalDebounce = new DispatcherTimer();
            decalDebounce.Tick += DecalDebounceTick;
        }
        decalDebounce.Stop();
        if (decalQuiet.DueAt is { } due)
        {
            var wait = due - decalQuiet.Now;
            decalDebounce.Interval = wait > TimeSpan.FromMilliseconds(1) ? wait : TimeSpan.FromMilliseconds(1);
            decalDebounce.Start();
        }
        RefreshDecalPreview();   // the projected mask follows whether a change waits
    }

    private void DecalDebounceTick(object? sender, EventArgs e)
    {
        decalDebounce?.Stop();
        if (decalQuiet.Fire())
        {
            // the pause records an undo step instead of sending
            if (decalCloseMode) RecordDecalStep(); else SendDecalEdits();
            RefreshDecalPreview();
        }
        else ArmDecalQuiet();
    }

    /// <summary>The pause is over (or the tool closes): typed text and a spun number enter the state, and the final state is sent once
    /// when anything changed since the last request.</summary>
    private void SendDecalEdits()
    {
        if (decalState is not { } s) return;
        CommitDecalNumber();
        if (s.EditNumber != decalSentEdit) SubmitDecal();
    }

    private void CommitDecalNumber()
    {
        if (decalPendingNumber is not { } key) return;
        decalPendingNumber = null;
        if (decalNumbers.TryGetValue(key, out var box) && NumberValid(box)) decalFilledNumbers[key] = (box.Value, box.Text);
    }

    private void ApplyDecalNumber(string key, bool text)
    {
        if (decalState is not { } s || !DecalEditable() || !decalNumbers.TryGetValue(key, out var box) || box.Value is not { } value || !NumberValid(box)) return;
        var v = DecalStoredNumber(key, (double)value);   // world mm as typed -> object units
        var p = s.Params;
        switch (key)
        {
            // Spacing shown in mm / % when the font's metrics are known, stored in font units: one conversion, shared with the preview.
            case "size" or "charGap" or "lineGap" or "boldness" or "skew" or "collection":
                s.Text = DecalTextUnits.WithPanelValue(s.Text, key, v, decalGapMetrics); break;
            case "height": s.Params = p with { Height = v }; break;
            case "depth": s.Params = p with { Depth = v }; break;
            case "width": s.Params = p with { Width = v }; break;
            case "drop": s.Params = p with { Drop = v }; break;
            case "maxLift": s.Params = p with { MaxLift = v }; break;
            case "minWall": s.Params = p with { MinWall = v }; break;
            case "offset": s.Params = p with { Offset = v }; break;
            case "edge": s.Params = p with { Edge = v }; break;
            case "plateMargin": s.Params = p with { PlateMargin = v }; break;
            case "plateHeight": s.Params = p with { PlateHeight = v }; break;
            case "plateRadius": s.Params = p with { PlateRadius = v }; break;
        }
        if (text) s.MarkText(); else s.MarkOther();
    }

    private static bool NumberValid(NumericUpDown box) => box.Value is { } v && box.Tag is (double min, double max) && (double)v >= min && (double)v <= max;

    private static void SelectChoice(ComboBox? combo, string value)
    {
        if (combo?.Tag is (string Value, string Label)[] items) combo.SelectedIndex = Math.Max(0, Array.FindIndex(items, x => x.Value == value));
    }

    private bool DecalPanelValid() => ValidateDecalPanel();

    // Marks out-of-range inputs red (not submitted). Only entries that mean something for the current decal count, whether or not
    // their row is in sight; a folded part holding a red entry opens so the mark can be seen.
    private bool ValidateDecalPanel()
    {
        var ok = true;
        foreach (var (key, box) in decalNumbers)
        {
            var valid = !DecalNumberMatters(key) || NumberValid(box);
            // Red when invalid; otherwise the theme's own border (a null local value would leave the box borderless).
            if (valid) box.ClearValue(TemplatedControl.BorderBrushProperty); else box.BorderBrush = Brushes.Red;
            // Not while the panel is being filled: boxes not refilled yet would open folds for nothing.
            if (!valid && !decalLoading)
                foreach (var fold in new[] { decalLayout, decalMore, decalPlacementFold })
                    if (fold is { IsExpanded: false } && fold.Body.IsVisualAncestorOf(box)) fold.IsExpanded = true;
            ok &= valid;
        }
        if (decalText is not null && decalTextSection?.IsVisible == true)
        {
            var valid = !string.IsNullOrWhiteSpace(decalText.Text) && System.Text.Encoding.UTF8.GetByteCount(decalText.Text) <= 4096;
            if (valid) decalText.ClearValue(TemplatedControl.BorderBrushProperty); else decalText.BorderBrush = Brushes.Red;
            ok &= valid;
        }
        return ok;
    }

    /// <summary>Whether a number box is an entry of the current decal: the conditions for its effect, edge, top, plate and source, the
    /// same that decide what is sent, never whether its row is in sight.</summary>
    private bool DecalNumberMatters(string key)
    {
        if (decalState is not { } s) return false;
        var plateOn = s.PlateRow is not null;
        return key switch
        {
            "size" or "charGap" or "lineGap" or "boldness" or "skew" => !decalSvg,
            "collection" => !decalSvg && s.FontPath?.EndsWith(".ttc", StringComparison.OrdinalIgnoreCase) == true,
            "plateMargin" or "plateHeight" => plateOn,
            "plateRadius" => plateOn && s.Params.Plate == "roundrect",
            _ => DecalShapeParams.Shows(key, s.MainRow.Effect, plateOn, s.Projected, s.Params),
        };
    }

    /// <summary>Fills the panel from the state; only the rows shown for the effect are visible.</summary>
    private void FillDecalPanel()
    {
        if (decalPanel is null || decalState is not { } s) return;
        // A fill after a reply must not overwrite what the user is typing into the focused box (or a spun number still waiting for its
        // 400 ms commit). A new state (open, reload after a revision change) and the read-only wait for the current list still overwrite all.
        decalKeepEdits = !decalFillResets && !decalReloadWanted;
        decalFillResets = false;
        decalLoading = true;
        try
        {
            var effect = s.MainRow.Effect;
            var plateOn = s.PlateRow is not null;
            var projected = s.Projected;
            // Title and tabs: Text, or Shapes for a loaded SVG decal (its tab stays greyed: the engine cannot edit it yet).
            var titleSource = decalSvg ? "Shapes" : "Text";
            if (decalTitle is not null) decalTitle.Text = DT(titleSource);
            if (decalTitleEnglish is not null) { decalTitleEnglish.Text = titleSource; decalTitleEnglish.IsVisible = DT(titleSource) != titleSource; }
            MarkDecalTab(decalTabText, !decalSvg); MarkDecalTab(decalTabShapes, decalSvg);
            decalTextSection!.IsVisible = !decalSvg;
            if (!(decalKeepEdits && decalText!.IsKeyboardFocusWithin && decalText.Text != decalFilledText)) decalText!.Text = s.Text.Text;
            decalFilledText = s.Text.Text;
            var fonts = InstalledTextFonts().ToList();
            object? selectedFont = DecalFonts.Choice(fonts, s.FontPath, s.Text.Collection);
            if (selectedFont is null && s.FontPath is null && decalFontFile is not null)
            {
                var missing = new DecalFontChoice(string.Format(CultureInfo.InvariantCulture, LocalText.Get(DecalTexts.FontNotHere), decalFontFile), "");
                SetFontItems(fonts.Prepend(missing).ToArray()); selectedFont = missing;
            }
            else SetFontItems(fonts);
            decalFont!.SelectedItem = selectedFont;
            SetNumber("size", s.Text.Size); RefreshDecalGapUnits();
            SetNumber("boldness", s.Text.Boldness); SetNumber("skew", s.Text.Skew); SetNumber("collection", s.Text.Collection);
            foreach (var (value, button) in decalAlignButtons) MarkDecalAlign(button, s.Text.AlignH == value);
            SelectChoice(decalAlignV, s.Text.AlignV);
            decalRows["collection"].IsVisible = s.FontPath?.EndsWith(".ttc", StringComparison.OrdinalIgnoreCase) == true;
            var twoFilaments = FilamentChoices().Count > 1;
            foreach (var (key, radio) in decalEffects)
            {
                radio.IsVisible = projected || key == DecalProtocol.Raise;
                decalEffectRows[key].IsVisible = radio.IsVisible;
                decalEffectRows[key].Background = key == effect ? ShellStyles.AccentSoft : Brushes.Transparent;
                radio.IsEnabled = key != DecalProtocol.Paint || twoFilaments;
                radio.IsChecked = key == effect;
                ToolTip.SetTip(radio, key == DecalProtocol.Paint && !twoFilaments ? LocalText.Get(DecalTexts.InlayNeedsTwo) : null);
            }
            var choices = FilamentChoices();
            decalFilament!.ItemsSource = choices; decalFilament.SelectedItem = choices.FirstOrDefault(c => c.Index == s.MainRow.Filament);
            decalPlate!.IsEnabled = effect == DecalProtocol.Raise; decalPlate.IsChecked = plateOn;
            decalRows["plateRows"].IsVisible = plateOn;
            decalRows["plateHeight"].IsEnabled = plateOn;
            decalPlateFilament!.ItemsSource = choices; decalPlateFilament.SelectedItem = choices.FirstOrDefault(c => c.Index == (s.PlateRow?.Filament ?? 1));
            SelectChoice(decalPlateShape, s.Params.Plate ?? "rect");
            SetNumber("plateMargin", s.Params.PlateMargin ?? 0); SetNumber("plateHeight", s.Params.PlateHeight ?? 1); SetNumber("plateRadius", s.Params.PlateRadius ?? 0);
            decalRows["plateRadius"].IsVisible = s.Params.Plate == "roundrect";
            // Shape
            var p = s.Params;
            foreach (var key in new[] { "height", "depth", "profile", "width", "top", "drop", "maxLift", "minWall", "offset", "edge" })
                if (decalRows.TryGetValue(key, out var row)) row.IsVisible = DecalShapeParams.Shows(key, effect, plateOn, projected, p);
            decalMore!.Root.IsVisible = true;
            // One engine width under two names: chamfer width, or the radius of a rounded edge.
            SetDecalRowLabel("width", DT(p.Profile == "round" ? "Corner radius (mm)" : "Chamfer width (mm)"));
            SetNumber("height", p.Height ?? 1); SetNumber("depth", p.Depth ?? 1); SetNumber("width", p.Width ?? 0.6); SetNumber("drop", p.Drop ?? 0);
            SetNumber("maxLift", p.MaxLift ?? 3 * (p.Height ?? 1)); SetNumber("minWall", p.MinWall ?? 0.42); SetNumber("offset", p.Offset ?? 0); SetNumber("edge", p.Edge ?? 0.05);
            SelectChoice(decalProfile, p.Profile ?? "straight"); SelectChoice(decalTop, p.Top ?? "follow");
            decalPlacementSection!.IsVisible = projected;
            var placed = s.Placement is not null;
            decalPerspective!.IsEnabled = placed && viewport.Camera.Perspective;
            decalPerspective.IsChecked = s.Placement?.Perspective == true;
            ToolTip.SetTip(decalPerspective, viewport.Camera.Perspective ? null : LocalText.Get(DecalTexts.NoViewpoint));
            ToolTip.SetShowOnDisabled(decalPerspective, true);
            decalFromView!.IsEnabled = placed;
            decalRotateHandle!.IsEnabled = placed; decalScaleHandle!.IsEnabled = placed && s.FontPath is not null;
            MarkPaintToggle(decalRotateHandle, decalHandle == TransformGizmoMode.Rotate); MarkPaintToggle(decalScaleHandle, decalHandle == TransformGizmoMode.Scale);
            decalPlace!.IsVisible = !projected && s.Key is null;
            decalDelete!.IsVisible = s.Key is not null;
            // Read-only cases: while the current state is being read after a revision change, nothing can be edited, so no edit can be lost
            // when it loads; while an own commit is unresolved nothing can be edited or deleted until it is read back.
            var editable = !decalSvg && !decalLocked && !decalReloadWanted && s.Unresolved is null;
            decalEffectSection!.IsEnabled = editable; decalShapeSection!.IsEnabled = editable; decalPlacementSection.IsEnabled = editable; decalTextSection.IsEnabled = editable;
            decalDelete.IsEnabled = !decalLocked && !decalReloadWanted && s.Unresolved is null;
            decalPlace!.IsEnabled = !decalReloadWanted && s.Unresolved is null;
            var hints = new List<string>();
            if (decalSvg) hints.Add(LocalText.Get(DecalTexts.SvgReadOnly));
            if (decalLocked) hints.Add(LocalText.Get(DecalTexts.ObjectNeedsConfirmation));
            if (!decalSvg && decalFontMatch == DecalFontMatch.Differs && s.Key is not null) hints.Add(LocalText.Get(DecalTexts.FontDiffers));
            if (!decalSvg && s.FontPath is null && s.Key is not null) hints.Add(string.Format(CultureInfo.InvariantCulture, LocalText.Get(DecalTexts.FontMissing), decalFontFile ?? "?"));
            // Said while the panel still uses the default font for the missing one: a font chosen since is the one a text change uses.
            if (!decalSvg && s.Key is not null && decalReplacementHint && decalReplacementFont is { } r && string.Equals(s.FontPath, r.Path, StringComparison.OrdinalIgnoreCase))
                hints.Add(string.Format(CultureInfo.InvariantCulture, LocalText.Get(DecalTexts.FontReplaced), decalFontFile ?? "?", r.Name));
            if (p.Flat && projected && effect != DecalProtocol.Paint && TopShellLayers() == 0) hints.Add(LocalText.Get(DecalTexts.FlatTopNoIroning));
            if (!decalSvg && (decalSymbolFontPicked || DecalSymbolFont(s.FontPath, s.Text.Collection))) hints.Add(LocalText.Get(DecalTexts.SymbolFont));
            decalHint!.Text = string.Join("\n", hints); decalHint.IsVisible = hints.Count > 0;
            decalNote!.Text = projected && decalObject is { } o && InstanceCount(o) > 1 ? LocalText.Get(DecalTexts.SharedInstances) : "";
            decalNote.IsVisible = decalNote.Text.Length > 0;
        }
        finally { decalLoading = false; }
        ValidateDecalPanel();
        RefreshDecalSessionUi();
    }

    private bool decalFillResets;
    private string? decalFilledText;
    private readonly Dictionary<string, (decimal? Value, string? Text)> decalFilledNumbers = [];
    private bool decalKeepEdits;

    // Re-setting an unchanged list would rebuild the drop-down on every reply.
    private void SetFontItems(IReadOnlyList<DecalFontChoice> items)
    {
        if (decalFont!.ItemsSource is IEnumerable<DecalFontChoice> shown && shown.SequenceEqual(items)) return;
        decalFont.ItemsSource = items;
    }

    /// <summary>The working instance's scale for the panel's lengths (world mm shown, object units stored, as official Orca's emboss
    /// panel).</summary>
    private DecalPanelScale DecalScale() =>
        decalState is { } s ? DecalPanelScale.Of(s.Projected, s.Placement, DecalFrame()?.Linear3x3()) : DecalPanelScale.Identity;

    private double DecalStoredNumber(string key, double shown) =>
        key == "charGap" && decalGapMetrics is null ? shown : DecalScale().Stored(key, shown);

    private void SetDecalNumberRange(string key, double min, double max)
    {
        if (!decalNumbers.TryGetValue(key, out var box)) return;
        var f = DecalScale().Factor(key);
        box.Tag = (min * f, max * f);
    }

    private readonly Dictionary<string, (double Min, double Max)> decalStoredRanges = [];

    private void SetNumber(string key, double value)
    {
        if (decalStoredRanges.TryGetValue(key, out var range)) SetDecalNumberRange(key, range.Min, range.Max);
        if (key != "charGap" || decalGapMetrics is not null) value = DecalScale().Shown(key, value);
        SetShownNumber(key, value);
    }

    private void SetShownNumber(string key, double value)
    {
        if (!decalNumbers.TryGetValue(key, out var box)) return;
        var edited = decalFilledNumbers.TryGetValue(key, out var filled) && (box.Value != filled.Value || box.Text != filled.Text);
        // A kept edit is still compared with what was last filled, so it stays kept until the user commits or leaves it. An invalid entry
        // (red, never written to the state) is kept too, focused or not, until it is made valid or Esc reloads the panel.
        if (decalKeepEdits && edited && (box.IsKeyboardFocusWithin || decalPendingNumber == key || !NumberValid(box))) return;
        box.Value = (decimal)value;
        decalFilledNumbers[key] = (box.Value, box.Text);
    }

    private int InstanceCount(int o) => editor.SceneJson is { } s && o < s.GetProperty("objects").GetArrayLength() ? s.GetProperty("objects")[o].GetProperty("instances").GetArrayLength() : 0;

    private int? TopShellLayers()
    {
        if (decalObject is { } o && editor.SceneJson is { } s && s.GetProperty("objects")[o].TryGetProperty("config", out var c) && c.ValueKind == JsonValueKind.Object
            && c.TryGetProperty("top_shell_layers", out var own) && int.TryParse(own.ValueKind == JsonValueKind.String ? own.GetString() : own.GetRawText(), out var objectValue)) return objectValue;
        var global = Config("top_shell_layers");
        return int.TryParse(global, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    private async Task DeleteDecalAsync()
    {
        if (decalState is not { Key: not null } s || decalLocked || !DecalEditable()) return;
        // Deleting the only decal of a standalone object deletes the object too.
        if (!s.Projected && !await Confirm(LocalText.Get(DecalTexts.Tool), LocalText.Get(DecalTexts.DeleteStandalone))) return;
        // A delete is sent at once; a change waiting for the pause is moot.
        decalQuiet.Cancel(); decalDebounce?.Stop();
        SubmitDecal(DecalEditOp.Delete);
    }

    /// <summary>A click on a part a decal generated selects its object instead and says where to edit it.</summary>
    private bool RedirectDerivedPick(int objectIndex, int volumeIndex)
    {
        if (volumeIndex < 0 || !IsDerivedPart(objectIndex, volumeIndex)) return false;
        editor.SelectObjects([objectIndex]);
        var text = LocalText.Get(DecalTexts.DerivedPart);
        if (decalOpen && decalHint is not null) { decalHint.Text = text; decalHint.IsVisible = true; }
        else status.Text = text;
        return true;
    }
}
