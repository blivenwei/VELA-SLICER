namespace Vela.Application;

/// <summary>Confirmed exit of the owned process; <paramref name="Expected"/> is true only after an intentional shutdown.</summary>
public sealed record WorkerProcessExit(Guid ProcessGeneration, bool Expected);

public sealed partial class WorkerClient
{
    private int expectedShutdown;
    private readonly TaskCompletionSource<WorkerProcessExit> processExit = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly TaskCompletionSource connectionLost = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes once the control connection is unusable. Alone it never proves a crash: the process may still be alive.</summary>
    public Task ConnectionLost => connectionLost.Task;
    public bool ShutdownRequested => Volatile.Read(ref expectedShutdown) != 0;
    public bool ProcessHasExited => ProcessExit.IsCompleted;

    /// <summary>Local, never reused identity of the process this client started (not the OS process id).</summary>
    public Guid ProcessGeneration { get; } = Guid.NewGuid();

    /// <summary>Completes exactly once, after the OS confirmed that the process exited.</summary>
    public Task<WorkerProcessExit> ProcessExit => processExit.Task;

    private async Task ObserveProcessExitAsync()
    {
        try { await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // No process to observe: never manufacture a crash from a missing handle.
            AddLog("process exit observer: " + ex.Message);
            return;
        }
        // Pending requests end through the control connection; the exit itself is published once, after them.
        MarkExited("Worker process exited.");
        processExit.TrySetResult(new(ProcessGeneration, Volatile.Read(ref expectedShutdown) != 0));
    }
}
