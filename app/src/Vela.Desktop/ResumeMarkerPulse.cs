using System.Diagnostics;
using Vela.Rendering;
namespace Vela.Desktop;

/// <summary>The breathing of the live print view's resume marker halo. Runs only while the marker is shown and the window draws
/// (open, not minimised); stopped it holds no time. No timer of its own: the live window's frame timer reads <see cref="Phase"/>,
/// which moves in steps of <see cref="StepSeconds"/>, so the halo asks for at most that many new frames a second.</summary>
internal sealed class ResumeMarkerPulse(Func<long>? clock = null)
{
    public const double StepSeconds = 0.04;
    private readonly Func<long> clock = clock ?? Stopwatch.GetTimestamp;
    private long start;

    public bool IsRunning { get; private set; }

    public void Update(bool active)
    {
        if (!active) { IsRunning = false; return; }
        if (IsRunning) return;
        start = clock();
        IsRunning = true;
    }

    public void Stop() => IsRunning = false;

    public float Phase
    {
        get
        {
            if (!IsRunning) return 0;
            var seconds = Math.Max(0, clock() - start) / (double)Stopwatch.Frequency;
            var stepped = Math.Floor(seconds / StepSeconds) * StepSeconds;
            return (float)(stepped % SceneViewport.MarkerHaloPeriodSeconds / SceneViewport.MarkerHaloPeriodSeconds);
        }
    }
}
