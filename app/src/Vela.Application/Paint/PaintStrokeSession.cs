using System.Numerics;
using Vela.Contracts;
namespace Vela.Application;

/// <summary>One brush stroke on one model part as the pointer drags. Never queues: while a request is in flight new
/// points accumulate, and the next request sends them all as one multi-point stroke starting at the last point sent
/// (native paints capsules between consecutive points, so nothing is skipped). Fills are a single request.</summary>
public sealed class PaintStrokeSession
{
    private readonly EditorSession editor;
    private readonly PaintTool tool;
    private readonly PaintTarget annotationTarget;
    private readonly int state;
    private readonly float radius, angle;
    private readonly bool sphere;
    private readonly float height;
    private readonly System.Numerics.Vector4? clip;
    private readonly float overhang;
    private readonly object gate = new();
    private readonly List<(int Facet, Vector3 Hit)> pending = [];
    private (int Facet, Vector3 Hit)? lastSent;
    private Vector3 camera;
    private Vector3? lastAdded;
    private Task? pump;
    private readonly Task<bool?>? turn;
    private readonly IReadOnlyList<RenderMesh>? drawn;   // as at the press: the view may change before the stroke's turn comes
    private readonly TaskCompletionSource painted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool begun, ended, cancelled;
    private KernelResult? failure;
    public PaintHit Target { get; }
    public event Action<PaintOverlay>? Updated;
    /// <summary>The stroke was given up: what it showed is not kept.</summary>
    public event Action? Cancelled;
    public int RequestsSent { get; private set; }

    /// <param name="turn">In a <see cref="PaintStrokeQueue"/>: when the strokes before this one are painted; true starts from the Document's
    /// paint, false goes on from theirs, null drops the stroke. Alone (null): at once, from the Document's paint.</param>
    public PaintStrokeSession(EditorSession editor, PaintTool tool, int state, float radius, float angle, PaintHit first, PaintTarget annotationTarget = PaintTarget.Color, bool sphere = false, float height = 0.2f,
        System.Numerics.Vector4? clip = null, float overhang = 0f, float? heightBottom = null, Task<bool?>? turn = null)
    {
        this.turn = turn;
        drawn = editor.PaintMeshes?.Invoke();
        this.sphere = sphere; this.height = height; this.clip = clip; this.overhang = overhang; this.heightBottom = heightBottom;
        this.annotationTarget = annotationTarget; this.editor = editor; this.tool = tool; this.state = state; this.radius = radius; this.angle = angle;
        Target = first;
        Add(first);
    }

    public void Add(PaintHit hit)
    {
        if (hit.ObjectIndex != Target.ObjectIndex || hit.VolumeIndex != Target.VolumeIndex || hit.InstanceIndex != Target.InstanceIndex) return;
        lock (gate)
        {
            if (ended || failure is not null || (!Dragged(tool) && (begun || pending.Count > 0))) return;
            if (lastAdded == hit.LocalHit) return;
            lastAdded = hit.LocalHit;
            pending.Add((hit.Facet, hit.LocalHit));
            camera = hit.LocalCamera;
            pump ??= Task.Run(Pump);
        }
    }

    private readonly float? heightBottom;

    public static bool Dragged(PaintTool tool) => tool is PaintTool.Brush or PaintTool.HeightRange or PaintTool.Triangle;

    public async Task<KernelResult> EndAsync(CancellationToken ct = default)
    {
        End();
        var result = await PaintedAsync(ct);
        return result.IsSuccess && begun ? await editor.CommitPaintAsync(ct) : result;
    }

    /// <summary>No more points come.</summary>
    public void End()
    {
        lock (gate) { ended = true; if (pump is null) painted.TrySetResult(); }
    }

    /// <summary>The stroke has ended and all of its points are painted (not committed).</summary>
    public async Task<KernelResult> PaintedAsync(CancellationToken ct = default)
    {
        await painted.Task.WaitAsync(ct);
        lock (gate) return cancelled ? new(ErrorCode.Cancelled) : failure ?? new(ErrorCode.Success);
    }

    /// <summary>Discard the running stroke without publishing a Document step. Native paint stays dirty,
    /// so the next normal resync restores the Document's paint; an already running native request is allowed to finish.</summary>
    public async Task<KernelResult> CancelAsync(CancellationToken ct = default)
    {
        Task? running;
        lock (gate) { cancelled = ended = true; pending.Clear(); running = pump; if (running is null) painted.TrySetResult(); }
        Cancelled?.Invoke();
        if (running is not null) await running.WaitAsync(ct);
        return new(ErrorCode.Success);
    }

    // Under the gate: nothing is being painted; the stroke is done when no more points can come.
    private void Rest() { pump = null; if (ended) painted.TrySetResult(); }

    // The points one request may carry.
    private const int MaximumPoints = 4096;

    private async Task Pump()
    {
        try { await PumpAsync(); }
        catch (Exception ex)
        {
            Diagnostics.AppLog.Error("paint", "paint stroke failed: " + ex);
            lock (gate) { failure = new(ErrorCode.InternalError, ex.Message); pending.Clear(); Rest(); }
        }
    }

    private async Task PumpAsync()
    {
        var own = true;
        if (turn is not null)
        {
            if (await turn is not { } fresh) { lock (gate) { failure = new(ErrorCode.Cancelled); pending.Clear(); Rest(); } return; }
            own = fresh;
        }
        while (true)
        {
            (int, Vector3)[] points; Vector3 eye; bool first;
            lock (gate)
            {
                if (cancelled || pending.Count == 0 || failure is not null) { Rest(); return; }
                // A drag that waited for its turn may have gathered more than that.
                var count = Math.Min(pending.Count, MaximumPoints - 1);
                points = lastSent is { } previous ? [previous, .. pending.Take(count)] : [.. pending.Take(count)];
                pending.RemoveRange(0, count);
                eye = camera; first = !begun; begun = true;
            }
            var result = await editor.PaintAsync(new(tool, Target.ObjectIndex, Target.VolumeIndex, Target.InstanceIndex, state,
                Dragged(tool) ? points : [points[0]], radius, eye, angle, Sphere: sphere, Target: annotationTarget, Height: height,
                HeightBottom: heightBottom, Clip: clip, Overhang: overhang, Drawn: drawn), first && own);
            RequestsSent++;
            lock (gate)
            {
                if (cancelled) { pending.Clear(); Rest(); return; }
                lastSent = points[^1];
                if (!result.IsSuccess) { failure = new(result.ErrorCode, result.Message); pending.Clear(); Rest(); return; }
            }
            Updated?.Invoke(result.Value!);
        }
    }
}
