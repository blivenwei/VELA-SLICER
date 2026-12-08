using System.Text.Json.Nodes;
using Vela.Contracts;
namespace Vela.Application.Decals;

/// <summary>Result of one sent request. <see cref="Decal"/> is the edited decal in the list read after the commit (null after a
/// delete or a failure); <see cref="Warnings"/> are the reply's.</summary>
public sealed record DecalSendOutcome(KernelResult Result, long Revision, IReadOnlyList<DecalObjectInfo>? List = null, DecalInfo? Decal = null,
    IReadOnlyList<DecalWarningInfo>? Warnings = null, bool NotSent = false)
{
    public bool Unresolved { get; init; }
    public ulong? ReplyDecal { get; init; }
    /// <summary>Project mode: the keys listed just before the create inside the same gate (the create added the one key beyond them).</summary>
    public IReadOnlyCollection<string>? PriorKeys { get; init; }
    /// <summary>The revisions this request's transform synchronisation published before the edit, as reported from inside the
    /// document lock, whether or not the edit then succeeded: from <c>Before</c> to <c>After</c>. The queue accepts them as its own
    /// only when <c>Before</c> is the revision the request was composed at and the document stands exactly at <c>After</c>;
    /// anything else is someone else's change (<see cref="DecalSubmitQueue.PendingDropped"/>).</summary>
    public (long Before, long After)? Synchronised { get; init; }
    /// <summary>The engine did not publish this edit: it was never sent, or the engine answered that it was cancelled before
    /// publication. A committed edit whose read-back failed is not this.</summary>
    public bool NotPublished { get; init; }
    /// <summary>The queue withdrew this request (a newer change, Esc or the card's Cancel) and the engine confirmed it did not
    /// publish: no revision, no undo step, nothing to report as a failure.</summary>
    public bool Withdrawn { get; init; }
    /// <summary>Withdrawn by <see cref="DecalSubmitQueue.Withdraw"/> but it published after all, and a change was waiting: the queue
    /// did not send it (composed on the values before the publish, it would overwrite them). The panel rebases on the published
    /// values and submits again.</summary>
    public bool PendingHeld { get; init; }
}

/// <summary>Builds the payload from the latest read-back decal (null: not found) when the request is actually sent.</summary>
public delegate JsonObject? DecalPayloadBuilder(DecalInfo? latest, out string? refusal);

/// <summary>Sends one request: inside the scene gate it reads the latest decal list, finds the decal by its key, asks
/// <paramref name="payload"/> for the payload, sends, publishes and reads the list again.</summary>
public delegate Task<DecalSendOutcome> DecalSender(DecalEditRequest request, string? key, DecalPayloadBuilder payload, CancellationToken ct);

/// <summary>Submit queue of one open decal tool: at most one request in flight and one pending; a new change replaces the
/// pending one (text / placement flags OR-ed in). A newer change withdraws the request in flight (the engine cancels it before
/// publishing, or it has already published and completes as usual); Esc and the progress card's Cancel withdraw it with the
/// pending one (<see cref="Withdraw"/>). A Busy reply is resent once (not a withdrawn one). A document revision that is not
/// our own while a request is pending drops it (<see cref="PendingDropped"/>).</summary>
public sealed class DecalSubmitQueue(DecalEditState state, DecalSender send, Func<long> currentRevision)
{
    private readonly object gate = new();
    private Task pump = Task.CompletedTask;
    private CancellationTokenSource? inFlightCancel;
    // Set when Withdraw() (not a newer change) withdrew the request in flight: if it publishes after all, the pending change is
    // handed back instead of sent.
    private bool withdrawnByUser;
    public DecalEditState State { get; } = state;
    public DecalEditRequest? InFlight { get; private set; }
    public DecalEditRequest? Pending { get; private set; }
    /// <summary>The document revision our last success produced (or the one the tool opened at).</summary>
    public long KnownRevision { get; set; } = currentRevision();
    public event Action<DecalEditRequest, DecalSendOutcome>? Completed;
    public event Action? PendingDropped;
    public bool Busy { get { lock (gate) return InFlight is not null; } }
    public Task Idle { get { lock (gate) return pump; } }

    /// <summary>Queues or sends <paramref name="request"/>. False when refused (nothing in flight and an unresolved commit holds the
    /// queue): no completion follows, so the caller must not wait for one.</summary>
    public bool Submit(DecalEditRequest request)
    {
        CancellationTokenSource? withdraw = null;
        lock (gate)
        {
            if (request.ComposedRevision < 0) request = request with { ComposedRevision = currentRevision() };
            if (InFlight is not null)
            {
                Pending = Pending is null ? request : DecalEditState.Merge(Pending, request);
                // The newer change makes the one in flight stale: withdraw it. It ends Cancelled (nothing published) or, when the cancel came
                // too late, as a success; either way the pending one goes next.
                withdraw = inFlightCancel;
            }
            else
            {
                if (State.Unresolved is not null) return false;
                InFlight = request;
                if (request.Op == DecalEditOp.Create) State.Creating = true;
                inFlightCancel = new CancellationTokenSource();
                pump = Run(request, inFlightCancel);
            }
        }
        Cancel(withdraw);
        return true;
    }

    // Outside the lock: a cancellation runs the request's callbacks (the cancel frame) synchronously.
    private static void Cancel(CancellationTokenSource? source)
    {
        try { source?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    public bool WithdrawRequested { get { lock (gate) return inFlightCancel?.IsCancellationRequested == true; } }

    /// <summary>Esc or the progress card's Cancel: drops the pending request and withdraws the one in flight. True when there was either.</summary>
    public bool Withdraw()
    {
        CancellationTokenSource? withdraw;
        bool had;
        lock (gate)
        {
            had = Pending is not null || InFlight is not null;
            Pending = null;
            withdraw = InFlight is not null ? inFlightCancel : null;
            if (InFlight is not null) withdrawnByUser = true;
        }
        Cancel(withdraw);
        return had;
    }

    private int unapplied;
    /// <summary>Results handed to <see cref="Completed"/> that the panel has not applied yet. Counted under the same lock that
    /// clears <see cref="InFlight"/>, before the event, so the queue never looks idle while a result is still on its way.</summary>
    public int UnappliedResults { get { lock (gate) return unapplied; } }
    public bool Saving { get { lock (gate) return InFlight is not null || unapplied > 0; } }
    public void ResultApplied() { lock (gate) if (unapplied > 0) unapplied--; }

    public bool DropPending() { lock (gate) { var had = Pending is not null; Pending = null; return had; } }

    public void RevisionChanged(long revision)
    {
        bool dropped;
        lock (gate) { dropped = InFlight is null && Pending is not null && revision != KnownRevision; if (dropped) Pending = null; }
        if (dropped) PendingDropped?.Invoke();
    }

    private async Task Run(DecalEditRequest first, CancellationTokenSource firstCancel)
    {
        var request = first;
        var cancel = firstCancel;
        while (true)
        {
            var outcome = await SendOnce(request, cancel.Token);
            if (outcome.Result.ErrorCode == ErrorCode.Busy && !outcome.NotSent && !cancel.IsCancellationRequested) outcome = await SendOnce(request, cancel.Token);
            DecalEditRequest? next;
            CancellationTokenSource? nextCancel;
            var dropped = false;
            lock (gate)
            {
                var created = request.Op == DecalEditOp.Create;
                var committed = outcome.Result.IsSuccess && !outcome.NotSent;
                // Withdrawn and confirmed unpublished: no revision, no undo step; the panel is told so, not given a failure.
                // A committed edit whose read-back failed is a real failure (or unresolved) even when it was withdrawn.
                if (!committed && cancel.IsCancellationRequested && outcome.Result.ErrorCode == ErrorCode.Cancelled && (outcome.NotSent || outcome.NotPublished))
                    outcome = outcome with { Withdrawn = true };
                // Our own synchronisation moved the revision even when the edit failed or was withdrawn: not someone else's change, but only
                // for exactly the range it published from the revision this request was composed at.
                if (!committed && outcome.Synchronised is { } synced && synced.Before == KnownRevision && synced.Before == request.ComposedRevision
                    && currentRevision() == synced.After) KnownRevision = synced.After;
                if (outcome.Result.IsSuccess && !outcome.NotSent && outcome.Unresolved && created)
                {
                    // Committed without a known key: hold later edits (their flags stay set) until the panel re-reads the list.
                    State.MarkUnresolved(request, outcome.Revision, outcome.ReplyDecal, outcome.PriorKeys);
                    KnownRevision = outcome.Revision;
                }
                else if (outcome.Result.IsSuccess && !outcome.NotSent && outcome.Decal is null && request.Op == DecalEditOp.Update && State.AddedGroups(request))
                {
                    // An update that added groups but was not read back: later edits wait for a list of this commit's revision, or the new groups
                    // would be duplicated.
                    State.MarkUnresolved(request, outcome.Revision, null, null);
                    KnownRevision = outcome.Revision;
                }
                else if (outcome.Result.IsSuccess && !outcome.NotSent) { State.Succeeded(request, outcome.Decal); KnownRevision = outcome.Revision; }
                else State.Failed(request);
                next = Pending; Pending = null;
                if (next is not null && State.Unresolved is not null) { next = null; dropped = true; }
                // The create failed: the decal does not exist, so the latest change is sent as the create again.
                else if (next is not null && created && !(outcome.Result.IsSuccess && !outcome.NotSent) && State.Key is null) next = next with { Op = DecalEditOp.Create };
                if (next is not null && currentRevision() != KnownRevision) { next = null; dropped = true; }
                // Withdrawn by Esc / Cancel but published after all: the waiting change was composed on the values before this
                // publish and would overwrite it. It is not sent; the panel rebases on the published values and submits anew.
                if (next is not null && committed && withdrawnByUser) { next = null; outcome = outcome with { PendingHeld = true }; }
                if (next is not null) next = next with { ComposedRevision = KnownRevision };
                unapplied++;
                InFlight = next;
                if (next?.Op == DecalEditOp.Create) State.Creating = true;
                nextCancel = inFlightCancel = next is null ? null : new CancellationTokenSource();
                withdrawnByUser = false;
            }
            cancel.Dispose();
            if (nextCancel is not null) cancel = nextCancel;
            Completed?.Invoke(request, outcome);
            if (dropped) PendingDropped?.Invoke();
            if (next is null) return;
            request = next;
        }
    }

    private async Task<DecalSendOutcome> SendOnce(DecalEditRequest request, CancellationToken ct)
    {
        try
        {
            return await send(request, State.Key, (DecalInfo? latest, out string? refusal) => State.Payload(request, latest, out refusal), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        { return new(new(ErrorCode.Cancelled), currentRevision(), NotSent: true); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { return new(new(ErrorCode.InternalError, ex.Message), currentRevision(), NotSent: true); }
    }
}
