namespace Vela.Application;
public sealed partial class WorkerClient
{
    // Admission is closed as soon as graceful shutdown starts, not only after IPC drain.
    internal bool IsClosed
    {
        get
        {
            lock(disposeSync)
                return disposeTask is not null||Volatile.Read(ref disposed)!=0||Volatile.Read(ref exited)!=0||lifetime.IsCancellationRequested;
        }
    }
}
