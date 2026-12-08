namespace Vela.Application;

public enum ProjectOpenStage
{
    Reading,
    Loading,
    Meshes,
    Settings,
}

/// <summary>Progress of one open. <paramref name="Done"/> of <paramref name="Total"/> items; <paramref name="Work"/>: the
/// stage's done share (0..1, items weighted by size); null: Done / Total. <paramref name="Committed"/>: from here on a cancel no
/// longer stops an open into the current session; an open into a new session still stops (the session is dropped).</summary>
public sealed record ProjectOpenProgress(ProjectOpenStage Stage, int Done = 0, int Total = 0, bool Committed = false, double? Work = null)
{
    /// <summary>0..1 when the stage counts something, else null.</summary>
    public double? Fraction => Work is { } work ? Math.Clamp(work, 0, 1) : Total > 0 ? Math.Clamp((double)Done / Total, 0, 1) : null;
}

/// <summary>The progress of one counted open stage (mesh reads): items weighted by size, the item in work filled in part
/// (<see cref="Advance"/>). Work never goes back; partial reports are throttled (1 % of the stage or 50 ms), item completions are
/// always reported, so <see cref="Complete"/> of the last item reports Total/Total at 100 % before the next stage.</summary>
internal sealed class OpenStageMeter
{
    internal const double MeshCopyShare = 0.5;
    internal const double MinimumStep = 0.01;
    internal static readonly TimeSpan MinimumInterval = TimeSpan.FromMilliseconds(50);

    private readonly object gate = new();
    private readonly ProjectOpenStage stage;
    private readonly double[] weights;
    private readonly double totalWeight;
    private readonly IProgress<ProjectOpenProgress>? progress;
    private readonly Func<TimeSpan> clock;
    private int done;
    private double completed, within, reported = -1;
    private TimeSpan reportedAt;

    internal OpenStageMeter(ProjectOpenStage stage, IReadOnlyList<double> weights, IProgress<ProjectOpenProgress>? progress, Func<TimeSpan>? clock = null)
    {
        this.stage = stage; this.progress = progress;
        this.weights = Usable(weights);
        totalWeight = this.weights.Sum();
        if (clock is null) { var watch = System.Diagnostics.Stopwatch.StartNew(); clock = () => watch.Elapsed; }
        this.clock = clock;
    }

    internal int Done { get { lock (gate) return done; } }
    internal int Total => weights.Length;
    internal double Fraction { get { lock (gate) return Math.Max(Current(), Math.Max(reported, 0)); } }

    private double Current() => totalWeight <= 0 ? 1 : Math.Min(1, (completed + (done < weights.Length ? within * weights[done] : 0)) / totalWeight);

    private static double[] Usable(IReadOnlyList<double> weights)
    {
        var usable = weights.Select(w => double.IsFinite(w) && w > 0 ? w : 0).ToArray();
        if (usable.Sum() <= 0) Array.Fill(usable, 1.0);
        return usable;
    }

    internal void Start() { lock (gate) Emit(force: true); }

    internal void Advance(double share)
    {
        lock (gate)
        {
            if (done >= weights.Length || !(share > within)) return;
            within = Math.Min(1, share);
            Emit(force: false);
        }
    }

    internal void Complete()
    {
        lock (gate)
        {
            if (done >= weights.Length) return;
            completed += weights[done++]; within = 0;
            Emit(force: true);
        }
    }

    /// <summary>Every remaining item is done (a loop that stops early still fills the bar).</summary>
    internal void Finish()
    {
        lock (gate)
        {
            if (done >= weights.Length) return;
            while (done < weights.Length) completed += weights[done++];
            within = 0;
            Emit(force: true);
        }
    }

    /// <summary>Splits one item's share over its <paramref name="parts"/> (weighted): the callback takes (part k, share of part k).</summary>
    internal static Action<int, double> Parts(IReadOnlyList<double> parts, Action<double> item)
    {
        var w = Usable(parts);
        var before = new double[w.Length];
        for (var i = 1; i < w.Length; i++) before[i] = before[i - 1] + w[i - 1];
        var total = w.Sum();
        return (k, share) => { if (k >= 0 && k < w.Length && total > 0) item((before[k] + Math.Clamp(share, 0, 1) * w[k]) / total); };
    }

    internal static double MeshReadShare(long read, long length) =>
        MeshCopyShare + (1 - MeshCopyShare) * (length > 0 ? Math.Clamp((double)read / length, 0, 1) : 1);

    private void Emit(bool force)
    {
        var now = clock();
        var fraction = Math.Max(Current(), Math.Max(reported, 0));
        if (!force && fraction - reported < MinimumStep && (now - reportedAt < MinimumInterval || fraction <= reported)) return;
        reported = fraction; reportedAt = now;
        progress?.Report(new(stage, done, weights.Length, Work: fraction));
    }
}

/// <summary>An <see cref="IProgress{T}"/> that calls its handler on the reporting thread (no context capture, order kept).</summary>
internal sealed class SynchronousProgress<T>(Action<T> handler) : IProgress<T>
{
    public void Report(T value) => handler(value);
}
