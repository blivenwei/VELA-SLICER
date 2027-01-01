using Vela.Application.Tco;

namespace Vela.Application.Device;

/// <summary>TimeTable: recorded slice time table. SlicerEstimate: no table, the file's slicer estimate counted down by
/// print_duration. SlicerProgress: no table, the file's M73 time progress extrapolated with print_duration. PrinterEstimate: no
/// table, file progress extrapolation.</summary>
public enum RemainingTimeSource { None, TimeTable, PrinterEstimate, SlicerEstimate, SlicerProgress }

public enum StartPhaseActivity { Preparing, Heating, Message, Action }

/// <summary>What the printer is doing inside the start sequence (shown instead of a byte-based estimate). Message = display_status
/// (M117) text from the start macro; Heating = the first heater still below target.</summary>
public sealed record StartPhaseStatus(StartPhaseActivity Activity, string? Message = null, string? HeaterName = null,
    double? Temperature = null, double? Target = null)
{
    /// <summary>Action: the printer's own step (U1 action code, <see cref="U1ActionCode"/>), e.g. the flow calibration of one head.</summary>
    public U1ActionCode.Step? Step { get; init; }

    public static StartPhaseStatus From(PrinterStatusSnapshot status)
    {
        if (status.DisplayMessage is { } message) return new(StartPhaseActivity.Message, message);
        if (U1ActionCode.Describe(status.MachineAction) is { } step) return new(StartPhaseActivity.Action) { Step = step };
        var heating = status.Heaters.Where(h => h.IsHeating()).OrderBy(h => h.HeadIndex < 0 ? 0 : 1).ThenBy(h => h.HeadIndex).FirstOrDefault();
        return heating is null ? new(StartPhaseActivity.Preparing)
            : new(StartPhaseActivity.Heating, null, heating.Name, heating.Temperature, heating.Target);
    }
}

/// <summary>One remaining-time reading for the device tab; <c>CorrectionRatio</c> is actual / model time over the observed
/// printed part (null while there is too little data).</summary>
public sealed record LiveRemainingTime(RemainingTimeSource Source, PrintProgressPhase? Phase, double? RemainingSeconds,
    double? ModelRemainingSeconds, double? CorrectionRatio, StartPhaseStatus? StartPhase, double? AfterStartSeconds,
    PrintTimeTableMiss Miss, string? MissDetail, string? JobKey, int RowIndex = -1, int? Layer = null)
{
    public static LiveRemainingTime None { get; } = new(RemainingTimeSource.None, null, null, null, null, null, null, PrintTimeTableMiss.None, null, null);
    public PrintStartFlags? StartFlags { get; init; }
    /// <summary>Seconds of this print the printer's clock no longer counts: a head change starts the clock again.</summary>
    public double ElapsedBefore { get; init; }
    /// <summary>The whole job by the recorded time table; null without one.</summary>
    public double? ModelTotalSeconds { get; init; }
}

/// <summary>Row transition seen live: the model time of the row and the printer's print_duration when the file position first
/// reached it. Recorded for a later self-learning fit (not fitted yet).</summary>
public sealed record RemainingTimeSample(int RowIndex, double ModelSeconds, long ByteOffset, long Layer, long ToolchangeIndex,
    double PrintDuration, DateTimeOffset At);

/// <summary>Live remaining time. With a recorded time table for the printing file: step lookup by file position, corrected by
/// the ratio of actual to model time over the part printed since the first observed row transition after the start sequence;
/// the ratio is the least-squares slope of print_duration over model time across all observed transitions (damps the
/// poll-interval error). Between rows the corrected value counts down with print_duration, never below the next row's value.
/// Without a table: the file's M73 time progress extrapolated with print_duration once it reaches
/// <see cref="MinimumTimeProgress"/>; else the slicer estimate counted down by print_duration while it lasts; else the
/// file-progress extrapolation once progress reaches <see cref="MinimumFileProgress"/>.</summary>
public sealed class LiveRemainingTimeTracker(PrintTimeTableStore? store, Func<DateTimeOffset>? clock = null)
{
    public double MinimumCorrectionModelSeconds { get; init; } = 300;
    public const double MinimumRatio = 0.5, MaximumRatio = 3.0;
    public const double MinimumFileProgress = 0.05;
    public const double MinimumTimeProgress = 0.05;
    /// <summary>display_status.progress within this of the byte progress is Klipper's no-M73 fallback, not an M73 value.</summary>
    public const double M73Tolerance = 0.0005;
    /// <summary>Start-sequence lengths of this printer: the plain part before print_duration starts (learned from its job history;
    /// used only without a time table) and the flow calibration per head. Set by the monitor.</summary>
    public StartSequenceModel StartSequence { get; set; } = StartSequenceModel.Default;
    public double StartSequenceSeconds { get => StartSequence.BaseSeconds; set => StartSequence = StartSequence with { BaseSeconds = value }; }

    public PrintStartFlags StartFlags(PrinterStatusSnapshot status) => status.JobStartFlags ?? sentFlags ?? PrintStartFlags.AssumedOff;

    private double StartLeft(PrinterStatusSnapshot status) => Math.Max(0, StartSequence.Seconds(StartFlags(status)) - Math.Max(0, status.TotalDuration ?? 0));
    private PrintStartFlags? sentFlags;
    private readonly Func<DateTimeOffset> now = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly List<RemainingTimeSample> samples = [];
    private (string? File, long? Size)? current;
    private PrintTimeTableRecord? record;
    private RemainingTimeModel? model;
    private PrintTimeTableMiss miss;
    private string? missDetail;
    private int lastRow = -1;
    private double lastRowEntry;
    private RemainingTimeSample? reference;
    private double sumT, sumD, sumTT, sumTD;
    private double? timeStep;
    private double timeStepDuration;
    private double? startStep;
    private double startStepEntry;

    public PrintTimeTableRecord? Record => record;
    public IReadOnlyList<RemainingTimeSample> Samples => samples;
    public event Action<RemainingTimeSample>? SampleRecorded;

    /// <param name="slicerEstimateSeconds">The printing file's slicer estimate (Moonraker metadata <c>estimated_time</c>), if known.</param>
    public LiveRemainingTime Update(PrinterStatusSnapshot status, double? slicerEstimateSeconds = null)
    {
        ArgumentNullException.ThrowIfNull(status);
        var reading = Read(status, slicerEstimateSeconds);
        return reading.Source == RemainingTimeSource.None ? reading : reading with { ElapsedBefore = totalBefore, ModelTotalSeconds = model?.TotalSeconds };
    }

    private LiveRemainingTime Read(PrinterStatusSnapshot status, double? slicerEstimateSeconds)
    {
        bool active = status.IsJobActive || status.State == PrintJobState.Complete;
        if (!active || status.Filename is null) { Reset(null); return LiveRemainingTime.None; }
        if (current is not { } c || c.File != status.Filename || c.Size != status.FileSize) Reset((status.Filename, status.FileSize));
        status = Continued(status);
        if (status.State == PrintJobState.Complete)
            return new(model is null ? RemainingTimeSource.PrinterEstimate : RemainingTimeSource.TimeTable, PrintProgressPhase.Finished, 0, 0,
                Ratio(), null, null, miss, missDetail, record?.JobKey);
        if (model is null || status.FilePosition is not { } position) return PrinterEstimate(status, slicerEstimateSeconds);
        var estimate = model.Estimate(position, null);
        if (!estimate.IsSuccess) { miss = PrintTimeTableMiss.Invalid; missDetail = estimate.Message; model = null; return PrinterEstimate(status, slicerEstimateSeconds); }
        var e = estimate.Value!;
        if (e.Phase == PrintProgressPhase.StartSequence)
            return new(RemainingTimeSource.TimeTable, e.Phase, TableStartLeft(status, position), null, null, StartPhaseStatus.From(status), e.AfterStartSeconds,
                miss, missDetail, record!.JobKey) { StartFlags = StartFlags(status) };
        var rows = model.Rows;
        int k = e.RowIndex;
        double duration = status.PrintDuration ?? 0;
        if (k != lastRow)
        {
            bool transition = lastRow >= 0;
            lastRow = k; lastRowEntry = duration;
            if (transition)
            {
                var sample = new RemainingTimeSample(k, rows[k].ModelTimeSeconds, rows[k].ByteOffset, rows[k].Layer, rows[k].ToolchangeIndex, duration, now());
                samples.Add(sample);
                reference ??= sample;
                double mt = sample.ModelSeconds - reference.ModelSeconds, md = sample.PrintDuration - reference.PrintDuration;
                sumT += mt; sumD += md; sumTT += mt * mt; sumTD += mt * md;
                SampleRecorded?.Invoke(sample);
            }
        }
        double modelRemaining = e.RemainingSeconds ?? 0;
        double? ratio = Ratio();
        double r = ratio ?? 1;
        double next = k + 1 < rows.Length ? rows[k + 1].ModelTimeSeconds : model.TotalSeconds;
        double sinceEntry = Math.Max(0, duration - lastRowEntry);
        double corrected = Math.Max(0, Math.Max(r * (model.TotalSeconds - next), r * modelRemaining - sinceEntry));
        return new(RemainingTimeSource.TimeTable, e.Phase, corrected, modelRemaining, ratio, null, e.AfterStartSeconds,
            miss, missDetail, record!.JobKey, k, (int)rows[k].Layer);
    }

    /// <summary>Whole job left while the start sequence runs, from the table's own start steps. Steps not reached yet count with
    /// their model time, the printing after the start with the table; the current step counts with its model time minus the time
    /// spent in it so far, never below zero (a step that overruns holds the value). The flow calibration (not in the table: the
    /// firmware skips it unless the start request asks for it) is added to the first step, which holds the calibration steps of
    /// the start G-code.</summary>
    private double TableStartLeft(PrinterStatusSnapshot status, long position)
    {
        double elapsed = Math.Max(0, status.TotalDuration ?? 0);
        var (stepStart, stepEnd) = model!.StartStep(position);
        if (startStep != stepStart)
        {
            startStepEntry = startStep is null ? Math.Min(elapsed, stepStart) : elapsed;
            startStep = stepStart;
        }
        var flags = StartFlags(status);
        double calibration = stepStart <= 0 ? StartSequence.CalibrationSeconds(flags.FlowCalibrate, flags.CalibratedHeads) : 0;
        double current = Math.Max(0, stepEnd - stepStart + calibration - Math.Max(0, elapsed - startStepEntry));
        return Math.Max(0, model.TotalSeconds - stepEnd) + current;
    }

    private double? Ratio()
    {
        if (reference is null || samples.Count < 3) return null;
        var last = samples[^1];
        if (last.ModelSeconds - reference.ModelSeconds < MinimumCorrectionModelSeconds) return null;
        double n = samples.Count, denominator = n * sumTT - sumT * sumT;
        if (denominator <= 0) return null;
        double slope = (n * sumTD - sumT * sumD) / denominator;
        return slope > 0 ? Math.Clamp(slope, MinimumRatio, MaximumRatio) : null;
    }

    private LiveRemainingTime PrinterEstimate(PrinterStatusSnapshot status, double? slicerEstimateSeconds)
    {
        string? key = PrintTimeTableStore.JobKeyOf(status.Filename);
        // print_duration starts at the first extrusion (Klipper print_stats init_duration); below 1 s the start sequence is still
        // running. In the U1 start G-code that is the pre-extrusion part-way through it.
        if (status.Progress is null or < 0.0001 || status.PrintDuration is null or < 1)
        {
            // Start sequence: what is left of it plus the slicer estimate of the printing that follows.
            if (slicerEstimateSeconds is { } after && double.IsFinite(after) && after > 0)
                return new(RemainingTimeSource.SlicerEstimate, PrintProgressPhase.StartSequence, StartLeft(status) + after, null, null, StartPhaseStatus.From(status), after, miss, missDetail, key)
                { StartFlags = StartFlags(status) };
            return new(RemainingTimeSource.PrinterEstimate, null, null, null, null, StartPhaseStatus.From(status), null, miss, missDetail, key) { StartFlags = StartFlags(status) };
        }
        double p = status.Progress.Value, d = status.PrintDuration.Value;
        if (p >= 1) return new(RemainingTimeSource.PrinterEstimate, null, 0, null, null, null, null, miss, missDetail, key);
        if (TimeProgressRemaining(status, p, d) is { } corrected)
            return new(RemainingTimeSource.SlicerProgress, null, corrected, null, null, null, null, miss, missDetail, key);
        if (slicerEstimateSeconds is { } e && double.IsFinite(e) && e > d)
            return new(RemainingTimeSource.SlicerEstimate, null, e - d, null, null, null, null, miss, missDetail, key);
        double? remaining = p >= MinimumFileProgress ? d * (1 - p) / p : null;
        return new(RemainingTimeSource.PrinterEstimate, null, remaining, null, null, null, null, miss, missDetail, key);
    }

    /// <summary>Slicer time progress P from M73 (display_status.progress). At each new P the remaining time is print_duration ×
    /// (1 − P) ÷ P (the slicer estimate scaled by the measured speed); between two P steps it counts down with print_duration.
    /// Null before P reaches <see cref="MinimumTimeProgress"/> or when the file has no M73.</summary>
    private double? TimeProgressRemaining(PrinterStatusSnapshot status, double fileProgress, double duration)
    {
        // Klipper reports the byte progress in display_status when no M73 is set (no M73 in the file, or paused): only a
        // value that differs from it is an M73 value.
        if (status.DisplayProgress is { } q && double.IsFinite(q) && q > (timeStep ?? 0) && q <= 1 && Math.Abs(q - fileProgress) > M73Tolerance)
        {
            timeStep = q; timeStepDuration = duration;
        }
        if (timeStep is not { } step || step < MinimumTimeProgress) return null;
        if (step >= 1) return 0;
        return Math.Max(0, timeStepDuration * (1 - step) / step - Math.Max(0, duration - timeStepDuration));
    }

    private double durationBefore, lastDuration, totalBefore, lastTotal;
    private long lastPosition;

    /// <summary>A head change of the paused print (D-DEV-007) selects the same file again: the printer's clock starts at zero while the
    /// file goes on from where it was. The time before counts on, so nothing measured so far is lost. The same file from its start is
    /// another print.</summary>
    private PrinterStatusSnapshot Continued(PrinterStatusSnapshot status)
    {
        double duration = status.PrintDuration ?? 0;
        long position = status.FilePosition ?? 0;
        double total = status.TotalDuration ?? 0;
        if (duration < lastDuration - 1)
        {
            bool goesOn = position > 0 && position >= lastPosition;
            durationBefore = goesOn ? durationBefore + lastDuration : 0;
            totalBefore = goesOn ? totalBefore + lastTotal : 0;
        }
        lastDuration = duration; lastTotal = total;
        lastPosition = position;
        return durationBefore > 0 && status.PrintDuration is not null ? status with { PrintDuration = duration + durationBefore } : status;
    }

    private void Reset((string? File, long? Size)? file)
    {
        if (current == file) return;
        durationBefore = lastDuration = totalBefore = lastTotal = 0; lastPosition = 0;
        timeStep = null; timeStepDuration = 0; startStep = null; startStepEntry = 0;
        current = file; record = null; model = null; miss = PrintTimeTableMiss.None; missDetail = null; sentFlags = null;
        lastRow = -1; lastRowEntry = 0; reference = null; samples.Clear();
        sumT = sumD = sumTT = sumTD = 0;
        if (file is not { File: { } name } f) return;
        if (store is null) { miss = PrintTimeTableMiss.NotRecorded; return; }
        if (store.LoadStart(PrintTimeTableStore.JobKeyOf(name)) is { IsSuccess: true, Value: { } sent }) sentFlags = sent.Flags;
        var found = store.Find(name, f.Size);
        miss = found.Miss; missDetail = found.Detail;
        if (found.Record is { } r)
        {
            var created = r.CreateModel();
            if (created.IsSuccess) { record = r; model = created.Value; }
            else { miss = PrintTimeTableMiss.Invalid; missDetail = created.Message; }
        }
    }
}
