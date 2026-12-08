namespace Vela.Application.Decals;

/// <summary>One writer, the last value wins: at most one write in flight; values asked for meanwhile are only remembered, and
/// when the write ends the latest one is written if it differs from the last written. Writes reach the store in the order the
/// user chose them.</summary>
public sealed class LatestValueWriter<T>(Func<T, Task<bool>> write) where T : struct
{
    private readonly object gate = new();
    private T? wanted, written;
    private Task running = Task.CompletedTask;
    private bool busy;

    public Task Idle { get { lock (gate) return running; } }

    public void Write(T value)
    {
        lock (gate)
        {
            wanted = value;
            if (busy) return;
            busy = true;
            running = Pump();
        }
    }

    private async Task Pump()
    {
        while (true)
        {
            T next;
            lock (gate)
            {
                if (wanted is not { } w || written is { } done && EqualityComparer<T>.Default.Equals(w, done)) { wanted = null; busy = false; return; }
                next = w; wanted = null;
            }
            bool ok;
            try { ok = await write(next).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { ok = false; }
            if (ok) lock (gate) written = next;
        }
    }
}
