using Vela.Contracts;

namespace Vela.F11.Worker;

public sealed class WorkerRecoverySupervisor
{
    public const int MaximumConsecutiveRestarts = 3;
    public static readonly TimeSpan StableUptime = TimeSpan.FromMinutes(10);

    private readonly IF11WorkerLifecycle lifecycle;
    private readonly IF11WorkerRecoveryState desktop;
    private readonly TimeProvider clock;
    private readonly SemaphoreSlim serial = new(1, 1);
    private readonly object stateLock = new();
    private readonly HashSet<Guid> consumedExits = [];
    private readonly HashSet<Guid> expectedShutdowns = [];
    private Guid generation;
    private long generationStarted;
    private int attempts;
    private bool stopped;
    private bool closed;

    public WorkerRecoverySupervisor(IF11WorkerLifecycle lifecycle, IF11WorkerRecoveryState desktop, Guid generation, TimeProvider? clock = null)
    {
        this.lifecycle = lifecycle ?? throw new ArgumentNullException(nameof(lifecycle));
        this.desktop = desktop ?? throw new ArgumentNullException(nameof(desktop));
        if (generation == Guid.Empty) throw new ArgumentException("Current process generation required.", nameof(generation));
        this.clock = clock ?? TimeProvider.System;
        this.generation = generation;
        generationStarted = this.clock.GetTimestamp();
    }

    public Guid CurrentGeneration { get { lock (stateLock) return generation; } }
    public int ConsecutiveRestarts { get { lock (stateLock) return attempts; } }
    public bool IsStopped { get { lock (stateLock) return stopped; } }

    // Call before intentionally requesting shutdown. Only the current process can be marked expected.
    public bool MarkExpectedShutdown(Guid processGeneration)
    {
        lock (stateLock)
        {
            if (processGeneration != generation || consumedExits.Contains(processGeneration)) return false;
            return expectedShutdowns.Add(processGeneration);
        }
    }

    public void NotifySliceSucceeded(Guid processGeneration)
    {
        lock (stateLock) if (processGeneration == generation && !stopped) attempts = 0;
    }

    /// <summary>The user put a project back on the stopped-but-running process. Recovery is active again with a fresh budget; three
    /// consecutive crashes still stop it. Only the current, not yet exited process can be re-armed: an observed exit keeps recovery
    /// stopped until the manual restart.</summary>
    public bool Rearm(Guid processGeneration)
    {
        lock (stateLock)
        {
            if (closed || !stopped || processGeneration == Guid.Empty || processGeneration != generation || consumedExits.Contains(processGeneration))
                return false;
            stopped = false; attempts = 0;
            return true;
        }
    }

    public void Close() { lock (stateLock) closed = true; }

    // Cancellation affects this caller's wait only; the observed exit and recovery transaction continue.
    public Task<WorkerRecoveryResult> ObserveProcessExitAsync(Guid processGeneration, CancellationToken waitCancellation = default)
        => RecoverAsync(processGeneration).WaitAsync(waitCancellation);

    /// <summary>User-requested restart after automatic recovery stopped. Restores a fresh budget (cleared again once the restart
    /// recovered cleanly); the old process is replaced during restoration.</summary>
    public Task<WorkerRecoveryResult> ManualRestartAsync(CancellationToken waitCancellation = default)
        => ManualCoreAsync().WaitAsync(waitCancellation);

    private async Task<WorkerRecoveryResult> ManualCoreAsync()
    {
        await serial.WaitAsync().ConfigureAwait(false);
        try
        {
            Guid previous;
            lock (stateLock)
            {
                if (closed) return new(ErrorCode.Cancelled, generation, attempts, false, true);
                if (!stopped) return new(ErrorCode.Busy, generation, attempts, false, true, "Automatic recovery is still active.");
                stopped = false; attempts = 0; previous = generation;
                // The replaced process can no longer spend the budget, expected or not.
                consumedExits.Add(previous);
            }
            desktop.InvalidateRetainedSliceJobs();
            var result = await StartAndRestoreAsync(previous).ConfigureAwait(false)
                ?? Stop(ErrorCode.WorkerExited, "All three restart attempts failed.");
            if (result.Restarted) lock (stateLock) attempts = 0;
            return result;
        }
        catch (Exception ex) { return Stop(ErrorCode.InternalError, ex.Message); }
        finally { serial.Release(); }
    }

    /// <summary>User-requested replacement of a live but unreachable process. Not a crash: it neither spends nor refunds the restart
    /// budget. A failed start leaves recovery active; a failed restore stops it.</summary>
    public Task<WorkerRecoveryResult> RestartUnresponsiveAsync(Guid unresponsiveGeneration, CancellationToken waitCancellation = default)
        => UnresponsiveCoreAsync(unresponsiveGeneration).WaitAsync(waitCancellation);

    private async Task<WorkerRecoveryResult> UnresponsiveCoreAsync(Guid unresponsiveGeneration)
    {
        await serial.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (stateLock)
            {
                if (closed) return new(ErrorCode.Cancelled, generation, attempts, false, true);
                if (unresponsiveGeneration == Guid.Empty || unresponsiveGeneration != generation)
                    return new(ErrorCode.Success, generation, attempts, false, true);
                if (stopped) return new(ErrorCode.Busy, generation, attempts, false, true, "Recovery stopped; use the manual restart.");
                consumedExits.Add(unresponsiveGeneration);
            }
            desktop.FailActiveSlice(ErrorCode.WorkerExited, "Worker became unreachable; the active slice failed and will not be retried.");
            desktop.InvalidateRetainedSliceJobs();
            WorkerStartResult started;
            try { started = await lifecycle.StartAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) { started = new(ErrorCode.WorkerExited, Guid.Empty, ex.Message); }
            if (started.ErrorCode != ErrorCode.Success)
                return new(started.ErrorCode, generation, attempts, false, false, started.Message ?? "Worker restart failed.");
            if (started.Generation == Guid.Empty || started.Generation == unresponsiveGeneration || consumedExits.Contains(started.Generation))
                return Stop(ErrorCode.ProtocolMismatch, "Restart returned a missing or reused process generation.");
            lock (stateLock) { generation = started.Generation; generationStarted = clock.GetTimestamp(); }
            KernelResult restored;
            try { restored = await desktop.RestoreDesktopProjectAsync(started.Generation, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) { restored = new(ErrorCode.InternalError, ex.Message); }
            if (!restored.IsSuccess) return Stop(restored.ErrorCode, restored.Message ?? "Desktop project restoration failed.");
            return new(ErrorCode.Success, started.Generation, attempts, true, false);
        }
        catch (Exception ex) { return Stop(ErrorCode.InternalError, ex.Message); }
        finally { serial.Release(); }
    }

    private async Task<WorkerRecoveryResult> RecoverAsync(Guid exitedGeneration)
    {
        await serial.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (stateLock)
            {
                if (closed || exitedGeneration == Guid.Empty || exitedGeneration != generation || !consumedExits.Add(exitedGeneration))
                    return new(ErrorCode.Success, generation, attempts, false, true);
                if (expectedShutdowns.Remove(exitedGeneration))
                    return new(ErrorCode.Success, generation, attempts, false, true);
                if (!stopped && clock.GetElapsedTime(generationStarted) >= StableUptime) attempts = 0;
            }

            desktop.FailActiveSlice(ErrorCode.WorkerExited, "Worker exited unexpectedly; the active slice failed and will not be retried.");
            // Even the fourth crash must invalidate handles; a dead process cannot own usable jobs.
            desktop.InvalidateRetainedSliceJobs();
            if (stopped || attempts >= MaximumConsecutiveRestarts)
                return Stop(ErrorCode.WorkerExited, "Worker recovery limit reached (three automatic restart attempts).");
            return await StartAndRestoreAsync(exitedGeneration).ConfigureAwait(false)
                ?? Stop(ErrorCode.WorkerExited, "All three automatic restart attempts failed.");
        }
        catch (Exception ex) { return Stop(ErrorCode.InternalError, ex.Message); }
        finally { serial.Release(); }
    }

    private async Task<WorkerRecoveryResult?> StartAndRestoreAsync(Guid replacedGeneration)
    {
        while (attempts < MaximumConsecutiveRestarts)
        {
            lock (stateLock) { if (closed) return new(ErrorCode.Cancelled, generation, attempts, false, true); attempts++; }
            try { desktop.NotifyRestarting(attempts); } catch { /* Presentation only. */ }
            WorkerStartResult started;
            try { started = await lifecycle.StartAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) { started = new(ErrorCode.WorkerExited, Guid.Empty, ex.Message); }
            if (started.ErrorCode != ErrorCode.Success) continue;
            if (started.Generation == Guid.Empty || started.Generation == replacedGeneration || consumedExits.Contains(started.Generation))
                return Stop(ErrorCode.ProtocolMismatch, "Restart returned a missing or reused process generation.");

            lock (stateLock) { generation = started.Generation; generationStarted = clock.GetTimestamp(); }
            KernelResult restored;
            try { restored = await desktop.RestoreDesktopProjectAsync(started.Generation, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) { restored = new(ErrorCode.InternalError, ex.Message); }
            if (!restored.IsSuccess) return Stop(restored.ErrorCode, restored.Message ?? "Desktop project restoration failed.");
            return new(ErrorCode.Success, started.Generation, attempts, true, false);
        }
        return null;
    }

    private WorkerRecoveryResult Stop(ErrorCode error, string message)
    {
        lock (stateLock) stopped = true;
        try { desktop.NotifyRecoveryStopped(error, message); }
        catch { /* Notification failure must not permit another restart. */ }
        return new(error, generation, attempts, false, false, message);
    }
}
