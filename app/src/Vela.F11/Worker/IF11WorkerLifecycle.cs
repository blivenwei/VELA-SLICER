using Vela.Contracts;

namespace Vela.F11.Worker;

public sealed record WorkerStartResult(ErrorCode ErrorCode, Guid Generation, string? Message = null);

public interface IF11WorkerLifecycle
{
    Task<WorkerStartResult> StartAsync(CancellationToken cancellationToken);
}

// Adapter owns desktop-authoritative project data. None of these methods resubmits a slice.
public interface IF11WorkerRecoveryState
{
    void FailActiveSlice(ErrorCode errorCode, string message);
    void InvalidateRetainedSliceJobs();
    Task<KernelResult> RestoreDesktopProjectAsync(Guid workerGeneration, CancellationToken cancellationToken);
    void NotifyRecoveryStopped(ErrorCode errorCode, string message);
    void NotifyRestarting(int attempt) { }
}

public sealed record WorkerRecoveryResult(ErrorCode ErrorCode, Guid Generation, int RestartAttempts,
    bool Restarted, bool Ignored, string? Message = null);
