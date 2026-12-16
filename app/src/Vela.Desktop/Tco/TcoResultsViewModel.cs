using Vela.Application.Tco;

namespace Vela.Desktop.Tco;

public enum TcoResultsState { NoJob, Loading, Ready, Stale, Error }

/// <summary>Panel state. The print summary comes eagerly with the slice reply; time breakdown, heater plan, purge plan and the
/// lane comparison data are fetched lazily when the panel expands, cached per (job, epoch). When the current slice no longer owns
/// the shown job the whole block is Stale.</summary>
public sealed class TcoResultsViewModel
{
    public const string StaleMessage = "Settings changed: slice again to update these results.";
    private readonly Func<TcoJobKey?> currentKey;
    private readonly Func<TcoJobSnapshot?> currentJob;
    private readonly TcoJobResultsCache cache;
    private long generation;
    private Vela.Contracts.Tco.TcoPrintSummary? summarySource;

    public TcoResultsViewModel(Func<TcoJobKey?> currentKey, Func<TcoJobSnapshot?> currentJob, TcoJobResultsCache cache)
    { this.currentKey = currentKey; this.currentJob = currentJob; this.cache = cache; }

    public TcoResultsState State { get; private set; } = TcoResultsState.NoJob;
    public string? Message { get; private set; }
    public TcoJobKey? ShownJob { get; private set; }
    public bool Expanded { get; private set; }
    public PrintSummaryView? PrintSummary { get; private set; }
    public TimeBreakdownView? TimeBreakdown { get; private set; }
    public HeaterPlanView? HeaterPlan { get; private set; }
    public PurgePlanView? PurgePlan { get; private set; }
    public LaneComparisonView? LaneComparison { get; private set; }
    public Vela.Application.Tco.Switches.TcoEstimateSource EstimateSource { get; private set; } = Vela.Application.Tco.Switches.TcoEstimateSource.Factory;
    public IReadOnlyList<string> Warnings { get; private set; } = [];
    public event Action? Changed;

    /// <summary>Called whenever the slice may have changed. Never blocks; lazy parts reload only when expanded.</summary>
    public Task RefreshAsync(CancellationToken ct = default)
    {
        var key = currentKey();
        var job = currentJob();
        if (key is null || job is null)
        {
            if (ShownJob is not null) { State = TcoResultsState.Stale; Message = StaleMessage; }
            else { State = TcoResultsState.NoJob; Message = null; }
            Changed?.Invoke();
            return Task.CompletedTask;
        }
        if (key != ShownJob)
        {
            ShownJob = key; TimeBreakdown = null; HeaterPlan = null; PurgePlan = null; LaneComparison = null;
            summarySource = job.PrintSummary;
            EstimateSource = Vela.Application.Tco.Switches.TcoEstimateSource.Of(job.CopyCalibrationUtf8());
            PrintSummary = job.PrintSummary is { } s ? PrintSummaryView.From(s) : null;
            Warnings = job.Warnings;
            // D-UI-029: the job's warnings (the materials receipt not matching the request) are engine notes; logged, shown only in debug
            // mode (TcoResultsPanel).
            foreach (var w in job.Warnings) Vela.Application.Diagnostics.AppLog.Info("tco", "job warning (debug-only): " + w);
            State = TcoResultsState.Ready; Message = null;
        }
        Changed?.Invoke();
        return Expanded ? LoadLazyAsync(key, ct) : Task.CompletedTask;
    }

    public Task SetExpandedAsync(bool expanded, CancellationToken ct = default)
    {
        Expanded = expanded;
        return expanded && ShownJob is { } key && State != TcoResultsState.Stale && TimeBreakdown is null ? LoadLazyAsync(key, ct) : Task.CompletedTask;
    }

    private async Task LoadLazyAsync(TcoJobKey key, CancellationToken ct)
    {
        long mine = ++generation;
        State = TcoResultsState.Loading; Changed?.Invoke();
        var time = await cache.TimeBreakdownAsync(key, ct);
        var heater = await cache.HeaterPlanAsync(key, ct);
        var purge = await cache.PurgePlanAsync(key, ct);
        var lane = await cache.LanePlanAsync(key, ct);
        var events = await cache.ToolchangeEventsAsync(key, ct);
        if (mine != generation || key != ShownJob) return; // a newer refresh owns the panel
        if (currentKey() != key) { State = TcoResultsState.Stale; Message = StaleMessage; Changed?.Invoke(); return; }
        TimeBreakdown = time.IsSuccess ? TimeBreakdownView.From(time.Value!) : null;
        HeaterPlan = heater.IsSuccess ? HeaterPlanView.From(heater.Value!, time.Value?.TotalSeconds) : null;
        PurgePlan = purge.IsSuccess ? PurgePlanView.From(purge.Value!) : null;
        LaneComparison = lane.IsSuccess ? LaneComparisonView.From(lane.Value!, events.Value, summarySource) : null;
        var failed = new List<string>();
        if (!time.IsSuccess) failed.Add("TIME_BREAKDOWN: " + time.ErrorCode + " " + time.Message);
        if (!heater.IsSuccess) failed.Add("HEATER_PLAN: " + heater.ErrorCode + " " + heater.Message);
        if (!purge.IsSuccess) failed.Add("PURGE_PLAN: " + purge.ErrorCode + " " + purge.Message);
        if (!lane.IsSuccess) failed.Add("LANE_PLAN: " + lane.ErrorCode + " " + lane.Message);
        if (!events.IsSuccess) failed.Add("TOOLCHANGE_EVENTS: " + events.ErrorCode + " " + events.Message);
        State = failed.Count == 0 ? TcoResultsState.Ready : TcoResultsState.Error;
        Message = failed.Count == 0 ? null : string.Join("; ", failed);
        Changed?.Invoke();
    }
}
