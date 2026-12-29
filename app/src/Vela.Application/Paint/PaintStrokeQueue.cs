using Vela.Contracts;
namespace Vela.Application;

/// <summary>Strokes in the order they were made. Every press is taken at once: each stroke is painted (and shown) as soon as the ones before
/// it are, since what a fill reaches depends on their colours; the commits, one undo step per stroke, follow when nothing waits to be
/// painted.</summary>
public sealed class PaintStrokeQueue(EditorSession editor)
{
    private sealed record Waiting(PaintStrokeSession Stroke, TaskCompletionSource<bool?> Turn);

    private readonly object gate = new();
    private readonly Queue<Waiting> strokes = new();
    private readonly Queue<PaintStep> steps = new();
    private bool running;

    /// <summary>A stroke or a commit was refused; the strokes and steps after a refused commit are dropped.</summary>
    public event Action<KernelResult>? Failed;

    /// <summary>One stroke went into the Document. Raised where the first stroke was added from (the UI thread), before the next one goes in.</summary>
    public event Action? Committed;

    /// <summary>Every stroke is painted and committed. Never faulted.</summary>
    public Task Completion { get; private set; } = Task.CompletedTask;
    public bool Idle { get { lock (gate) return !running; } }

    /// <summary>Adds the stroke that <paramref name="create"/> makes for the given turn (PaintStrokeSession's).</summary>
    public PaintStrokeSession Add(Func<Task<bool?>, PaintStrokeSession> create)
    {
        var turn = new TaskCompletionSource<bool?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stroke = create(turn.Task);
        lock (gate)
        {
            strokes.Enqueue(new(stroke, turn));
            if (running) return stroke;
            running = true;
        }
        editor.StrokesSettled = Completion = RunAsync();
        return stroke;
    }

    private async Task RunAsync()
    {
        try
        {
            // A prime tower on its way to its place moves the revision the strokes are bound to.
            await editor.TowersPlaced;
            var chained = false;   // the next stroke goes on from the paint of the one before
            while (true)
            {
                Waiting? next;
                lock (gate)
                {
                    if (!strokes.TryPeek(out next) && steps.Count == 0) { running = false; editor.EndPaintSteps(); return; }
                }
                if (next is null || !chained && steps.Count > 0) { chained &= await CommitOldestAsync(); continue; }
                next.Turn.TrySetResult(!chained);
                var result = await next.Stroke.PaintedAsync();
                lock (gate) strokes.Dequeue();
                chained = result.IsSuccess && editor.Document.Snapshot().ProjectAuthority is not null;
                if (chained) { if (editor.TakePaintStep() is { } step) steps.Enqueue(step); }
                // The engine's live model is painted directly: publishing it costs nothing.
                else if (result.IsSuccess && (result = await editor.CommitPaintAsync()).IsSuccess) Committed?.Invoke();
                // Given up by the user, or dropped after a failure already reported: no message.
                if (result is not ({ IsSuccess: true } or { ErrorCode: ErrorCode.Cancelled, Message: null })) Failed?.Invoke(result);
            }
        }
        catch (Exception ex)
        {
            // Undo, save and every edit of the project wait for the strokes: an unforeseen failure must not leave them waiting.
            Diagnostics.AppLog.Error("paint", "paint strokes stopped: " + ex);
            Drop();
            lock (gate) running = false;
            editor.EndPaintSteps();
            Failed?.Invoke(new(ErrorCode.InternalError, ex.Message));
        }
    }

    private async Task<bool> CommitOldestAsync()
    {
        var result = await editor.CommitPaintStepAsync(steps.Dequeue());
        if (result.IsSuccess) { Committed?.Invoke(); return true; }
        Drop();
        Failed?.Invoke(result);
        return false;
    }

    private void Drop()
    {
        steps.Clear();
        lock (gate)
        {
            foreach (var waiting in strokes) waiting.Turn.TrySetResult(null);
            strokes.Clear();
        }
    }
}
