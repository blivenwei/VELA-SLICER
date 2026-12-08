using Vela.Contracts;
namespace Vela.Application;

public sealed partial class ProjectSessionManager
{
    private readonly Dictionary<Guid, int> runningManagerTasks = [];
    internal KernelResult<IDisposable> TryBeginCloseBatch(IReadOnlyDictionary<Guid, long> reviewed)
    {
        lock (gate)
        {
            if (disposal is not null) return new(ErrorCode.Cancelled, null);
            if (closeAdmissionHeld || pending.Count != 0 || mutations.Count != 0 || closing.Count != 0
                || reviewed.Any(pair => runningManagerTasks.ContainsKey(pair.Key) || !sessions.TryGetValue(pair.Key, out var session) || session.Editor.Document.Revision != pair.Value))
                return new(ErrorCode.Busy, null, "Projects changed while preparing to close. Please try again.");
            closeAdmissionHeld = true;
            return new(ErrorCode.Success, new CloseAdmission(this));
        }
    }
    private async Task<KernelResult<string>> RunManagerTaskAsync(Guid id, Func<ProjectSession, Task<KernelResult<string>>> operation)
    {
        ProjectSession session;
        lock (gate)
        {
            if (disposal is not null) return new(ErrorCode.Cancelled, null);
            if (closeAdmissionHeld) return new(ErrorCode.Busy, null, "Project close is in progress.");
            if (!sessions.TryGetValue(id, out session!)) return new(ErrorCode.InvalidArgument, null);
            runningManagerTasks[id] = runningManagerTasks.GetValueOrDefault(id) + 1;
        }
        try { return await operation(session).ConfigureAwait(false); }
        finally
        {
            lock (gate)
            {
                if (runningManagerTasks[id] == 1) runningManagerTasks.Remove(id);
                else runningManagerTasks[id]--;
            }
        }
    }
    private sealed class CloseAdmission(ProjectSessionManager owner) : IDisposable
    {
        private ProjectSessionManager? manager = owner;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref manager, null) is not { } current) return;
            lock (current.gate) current.closeAdmissionHeld = false;
        }
    }
}
