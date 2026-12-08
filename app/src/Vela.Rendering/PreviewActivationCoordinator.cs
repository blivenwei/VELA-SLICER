using Vela.Contracts;
namespace Vela.Rendering;

/// <summary>
/// Serializes permission to initialize one native preview GPU owner. Register only already-suspended viewports. Call async
/// methods on the same UI SynchronizationContext; callbacks must not reenter. ActiveViewportId is the last committed activation,
/// not a real-time native Initialized flag.
/// </summary>
public sealed class PreviewActivationCoordinator : IAsyncDisposable
{
    public const int Capacity = 8;
    private sealed class Registration(Guid id, Func<CancellationToken, Task<KernelResult>> suspend, Func<KernelResult> resume)
    {
        public Guid Id { get; } = id;
        public Func<CancellationToken, Task<KernelResult>> Suspend { get; } = suspend;
        public Func<KernelResult> Resume { get; } = resume;
        public Task<KernelResult>? ReleaseTask;
        public bool ReleaseStarted;
    }
    private sealed record Operation(Guid Target, TaskCompletionSource Completion);
    private readonly object stateGate = new();
    private readonly SemaphoreSlim serial = new(1, 1);
    private readonly CancellationTokenSource stopOperations = new();
    private readonly Dictionary<Guid, Registration> registrations = [];
    private readonly Dictionary<long, Operation> operations = [];
    private long operationSequence;
    private Guid? activeId, uncertainOwnerId;
    private bool closing, disposed;
    private Task<KernelResult>? shutdownTask;

    public Guid? ActiveViewportId { get { lock (stateGate) return activeId; } }
    /// <summary>
    /// Read-only scheduler permission. On the same UI context check it immediately before synchronous Show/Activate (no await in
    /// between); it is not proof of native initialization, GPU ownership or OS focus.
    /// </summary>
    public bool CanPresent(Guid id)
    {
        lock (stateGate) return !closing && activeId == id && uncertainOwnerId is null &&
            registrations.TryGetValue(id, out var registration) && !registration.ReleaseStarted && registration.ReleaseTask is null;
    }
    public int RegisteredCount { get { lock (stateGate) return registrations.Count; } }
    public int PendingOperationCount { get { lock (stateGate) return operations.Count; } }

    public KernelResult Register(Guid id, Func<CancellationToken, Task<KernelResult>> suspend, Func<KernelResult> resume)
    {
        if (id == Guid.Empty || suspend is null || resume is null) return new(ErrorCode.InvalidArgument);
        lock (stateGate)
        {
            if (closing) return new(ErrorCode.Cancelled, "Coordinator admission is closed.");
            if (registrations.ContainsKey(id)) return new(ErrorCode.InvalidArgument, "Viewport is already registered.");
            if (registrations.Count == Capacity) return new(ErrorCode.Busy, "Viewport capacity is eight.");
            registrations.Add(id, new(id, suspend, resume)); return Ok();
        }
    }

    public Task<KernelResult> ActivateAsync(Guid id, CancellationToken cancellationToken = default) => ExecuteAsync(id, false, cancellationToken);
    public Task<KernelResult> CloseAsync(Guid id, CancellationToken cancellationToken = default) => ExecuteAsync(id, true, cancellationToken);

    public KernelResult Forget(Guid id)
    {
        lock (stateGate)
        {
            if (!registrations.TryGetValue(id, out var registration)) return new(ErrorCode.InvalidArgument);
            if (closing || activeId == id || uncertainOwnerId == id || operations.Values.Any(x => x.Target == id) ||
                registration.ReleaseTask is { } release && (!release.IsCompleted || !release.Result.IsSuccess))
                return new(ErrorCode.Busy, "Viewport may still own GPU permission or a pending operation.");
            registrations.Remove(id); return Ok();
        }
    }

    private async Task<KernelResult> ExecuteAsync(Guid id, bool close, CancellationToken callerToken)
    {
        long operationId;
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (stateGate)
        {
            if (closing || callerToken.IsCancellationRequested) return new(ErrorCode.Cancelled);
            if (id == Guid.Empty || !registrations.ContainsKey(id)) return new(ErrorCode.InvalidArgument);
            if (operations.Count == Capacity) return new(ErrorCode.Busy, "At most eight operations may be admitted.");
            operationId = ++operationSequence;
            operations.Add(operationId, new(id, completed));
        }
        using var waitCancellation = CancellationTokenSource.CreateLinkedTokenSource(callerToken, stopOperations.Token);
        var entered = false;
        try
        {
            await serial.WaitAsync(waitCancellation.Token); entered = true;
            waitCancellation.Token.ThrowIfCancellationRequested();
            var target = Find(id);
            if (target is null) return new(ErrorCode.InvalidArgument, "Viewport was closed before this queued operation.");
            if (close)
            {
                var release = await ReleaseAsync(target, waitCancellation.Token);
                if (!release.IsSuccess) return release;
                waitCancellation.Token.ThrowIfCancellationRequested();
                lock (stateGate)
                {
                    registrations.Remove(id);
                    if (activeId == id) activeId = null;
                    if (uncertainOwnerId == id) uncertainOwnerId = null;
                }
                return Ok();
            }
            var uncertain = UncertainOwner();
            if (uncertain is not null)
            {
                var cleanup = await ReleaseAsync(uncertain, waitCancellation.Token);
                if (!cleanup.IsSuccess) return cleanup;
                lock (stateGate) uncertainOwnerId = null;
            }
            var old = ActiveOwner();
            if (old == target && target.ReleaseTask is null) return Ok();
            if (old is not null)
            {
                var release = await ReleaseAsync(old, waitCancellation.Token);
                if (!release.IsSuccess) return release;
            }
            waitCancellation.Token.ThrowIfCancellationRequested();
            var resumed = Resume(target);
            if (resumed.IsSuccess)
            {
                lock (stateGate) { activeId = id; uncertainOwnerId = null; }
                return resumed;
            }
            // A failing callback might have granted partial permission; release it before restoring old.
            var failedTargetRelease = await ReleaseAsync(target, waitCancellation.Token);
            if (!failedTargetRelease.IsSuccess)
                return new(resumed.ErrorCode, (resumed.Message ?? "Resume failed.") + " Target cleanup failed: " + failedTargetRelease.ErrorCode);
            lock (stateGate) uncertainOwnerId = null;
            if (old is not null && old != target)
            {
                waitCancellation.Token.ThrowIfCancellationRequested();
                var restored = Resume(old);
                if (restored.IsSuccess) lock (stateGate) { activeId = old.Id; uncertainOwnerId = null; }
                else return new(resumed.ErrorCode, (resumed.Message ?? "Resume failed.") + " Old viewport restoration failed: " + restored.ErrorCode);
            }
            return resumed;
        }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled); }
        catch (Exception ex) { return new(ErrorCode.InternalError, ex.Message); }
        finally
        {
            if (entered) serial.Release();
            lock (stateGate) operations.Remove(operationId);
            completed.TrySetResult();
        }
    }

    private Registration? Find(Guid id) { lock (stateGate) return registrations.GetValueOrDefault(id); }
    private Registration? ActiveOwner() { lock (stateGate) return activeId is { } id ? registrations.GetValueOrDefault(id) : null; }
    private Registration? UncertainOwner() { lock (stateGate) return uncertainOwnerId is { } id ? registrations.GetValueOrDefault(id) : null; }
    private static KernelResult Ok() => new(ErrorCode.Success);

    private Task<KernelResult> OwnedRelease(Registration registration)
    {
        lock (stateGate)
        {
            if (registration.ReleaseTask is { } previous && (!previous.IsCompleted || previous.Result.IsSuccess)) return previous;
            registration.ReleaseStarted = true; // Revoke presentation before invoking an external callback.
        }
        // Callback runs without stateGate and on the calling UI context. Do not cancel this owned release.
        var task = InvokeSuspendAsync(registration);
        lock (stateGate) registration.ReleaseTask = task;
        return task;
    }
    private static async Task<KernelResult> InvokeSuspendAsync(Registration registration)
    {
        try { return await registration.Suspend(CancellationToken.None) ?? new(ErrorCode.InternalError, "Suspend returned no result."); }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled, "Owned release was cancelled by its callback."); }
        catch (PreviewRenderException ex) { return new(ex.ErrorCode == ErrorCode.Success ? ErrorCode.InternalError : ex.ErrorCode, ex.Message); }
        catch (Exception ex) { return new(ErrorCode.InternalError, ex.Message); }
    }
    private async Task<KernelResult> ReleaseAsync(Registration registration, CancellationToken waitToken) => await OwnedRelease(registration).WaitAsync(waitToken);
    private KernelResult Resume(Registration registration)
    {
        lock (stateGate) { registration.ReleaseTask = null; registration.ReleaseStarted = false; uncertainOwnerId = registration.Id; }
        try { return registration.Resume() ?? new(ErrorCode.InternalError, "Resume returned no result."); }
        catch (PreviewRenderException ex) { return new(ex.ErrorCode == ErrorCode.Success ? ErrorCode.InternalError : ex.ErrorCode, ex.Message); }
        catch (Exception ex) { return new(ErrorCode.InternalError, ex.Message); }
    }

    /// <summary>
    /// Synchronously closes admission/cancels operation waits, returns owned cleanup. Save this Task,
    /// allow actual Window.Close/Deinit to run, THEN await it; hidden GPU release may otherwise wait forever.
    /// </summary>
    public Task<KernelResult> BeginShutdown()
    {
        TaskCompletionSource<KernelResult> completion;
        lock (stateGate)
        {
            if (shutdownTask is { } previous && (!previous.IsCompleted || previous.Result.IsSuccess)) return previous;
            closing = true;
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            shutdownTask = completion.Task;
        }
        stopOperations.Cancel();
        _ = FinishShutdownAsync(completion);
        return completion.Task;
    }
    private async Task FinishShutdownAsync(TaskCompletionSource<KernelResult> completion)
    {
        KernelResult result;
        try { result = await ShutdownCoreAsync(); }
        catch (Exception ex) { result = new(ErrorCode.InternalError, ex.Message); }
        // Publish only after serial.Release(), so a Dispose continuation cannot dispose an owned semaphore.
        completion.TrySetResult(result);
    }
    private async Task<KernelResult> ShutdownCoreAsync()
    {
        Task[] pending;
        lock (stateGate) pending = operations.Values.Select(x => x.Completion.Task).ToArray();
        await Task.WhenAll(pending);
        await serial.WaitAsync();
        try
        {
            Registration[] values;
            lock (stateGate) values = registrations.Values.ToArray();
            foreach (var registration in values)
            {
                var released = await OwnedRelease(registration);
                if (!released.IsSuccess) return released;
            }
            lock (stateGate) { registrations.Clear(); activeId = uncertainOwnerId = null; }
            return Ok();
        }
        finally { serial.Release(); }
    }
    public async Task<KernelResult> ShutdownAsync(CancellationToken cancellationToken = default)
    {
        var owned = BeginShutdown();
        try { return await owned.WaitAsync(cancellationToken); }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled); }
    }
    public async ValueTask DisposeAsync()
    {
        var result = await BeginShutdown();
        if (!result.IsSuccess) throw new PreviewRenderException(result.ErrorCode, result.Message ?? "Preview coordinator cleanup failed.");
        lock (stateGate)
        {
            if (disposed) return;
            disposed = true; stopOperations.Dispose(); serial.Dispose();
        }
    }
}
