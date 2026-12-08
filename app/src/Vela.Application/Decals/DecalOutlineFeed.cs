namespace Vela.Application.Decals;

/// <summary>decal-outline requests of the open tool: every change asks at once, at most one is in flight, only the newest
/// input waits behind it. Every answer is delivered, a superseded one too. Called on the UI thread; answers arrive on the caller's
/// synchronisation context.</summary>
/// <param name="failure">The answer delivered when a request throws (other than cancellation); that input is forgotten, so asking
/// again resends it.</param>
public sealed class DecalOutlineFeed<TValue>(Func<Exception, TValue> failure)
{
    private string? requested;
    private (string Key, Func<CancellationToken, Task<TValue>> Fetch, Action<string, TValue> Done)? waiting;
    private bool busy;
    private CancellationTokenSource cancel = new();
    private TaskCompletionSource idle = Completed();

    public string? Requested => requested;
    public bool Busy => busy;
    public Task Idle => idle.Task;

    public void Request(string key, Func<CancellationToken, Task<TValue>> fetch, Action<string, TValue> done)
    {
        if (key == requested) return;
        requested = key;
        if (busy) { waiting = (key, fetch, done); return; }
        if (idle.Task.IsCompleted) idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Run(key, fetch, done, cancel.Token);
    }

    /// <summary>Forgets <paramref name="key"/> as the input last asked for (a transient failure): asking for it again sends
    /// it again. An answer in flight is still delivered.</summary>
    public void Forget(string key) { if (requested == key) requested = null; }

    /// <summary>The tool closed: forget the last input and drop what waits; an answer in flight is not delivered.</summary>
    public void Reset()
    {
        requested = null; waiting = null;
        cancel.Cancel(); cancel = new();
        if (!busy) idle.TrySetResult();
    }

    private async Task Run(string key, Func<CancellationToken, Task<TValue>> fetch, Action<string, TValue> done, CancellationToken ct)
    {
        busy = true;
        while (true)
        {
            TValue? value = default; var ok = false;
            try { value = await fetch(ct); ok = true; }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Diagnostics.AppLog.Warning("decal", "decal outline request failed: " + ex.Message);
                if (!ct.IsCancellationRequested)
                {
                    if (requested == key) requested = null;
                    value = failure(ex); ok = true;
                }
            }
            if (ct.IsCancellationRequested) break;
            if (ok) done(key, value!);
            if (waiting is not { } next) break;
            waiting = null;
            (key, fetch, done) = next;
        }
        busy = false;
        // Asked again after a reset while the cancelled one was still running: that request starts now.
        if (waiting is { } after) { waiting = null; _ = Run(after.Key, after.Fetch, after.Done, cancel.Token); return; }
        idle.TrySetResult();
    }

    private static TaskCompletionSource Completed() { var t = new TaskCompletionSource(); t.SetResult(); return t; }
}
