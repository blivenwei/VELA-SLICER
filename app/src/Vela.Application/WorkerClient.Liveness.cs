using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

public enum WorkerUnresponsiveReason { None, ConnectionLost, HeartbeatTimeout, DispatchStalled, CancelIgnored }

/// <summary>Liveness thresholds. The heartbeat is answered on the Worker's control reader, so a late reply means the process
/// itself is frozen. Native calls have no overall timeout: a long slice or import is only judged by cancellation it ignores.</summary>
public sealed record WorkerLivenessTimings(TimeSpan Interval, TimeSpan ReplyTimeout, int MissedLimit,
    TimeSpan DispatchStall, TimeSpan CancelStall)
{
    /// <summary>Probe every 5 s; 3 consecutive misses (about 45 s of silence) mean the process is frozen. Inline commands are
    /// short queries: 120 s on one means the native call hangs; a cancel ignored for 120 s likewise.</summary>
    public static WorkerLivenessTimings Default { get; } = new(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), 3,
        TimeSpan.FromSeconds(120), TimeSpan.FromSeconds(120));
    public static WorkerLivenessTimings Disabled { get; } = new(TimeSpan.Zero, TimeSpan.Zero, 0, TimeSpan.Zero, TimeSpan.Zero);
}

public sealed record WorkerLivenessVerdict(Guid ProcessGeneration, bool Hung, WorkerUnresponsiveReason Reason, string? Detail);

public sealed partial class WorkerClient
{
    // Long native work (first-use package verification, Arrange packing, cutting, full-project transforms) is not judged as a stalled short query.
    private static readonly HashSet<string> LongInlineCommands = new(StringComparer.Ordinal)
        { "hello", "engine", "import", "shutdown", ArrangeProtocol.Command,
          ModelCutProtocol.Command, ModelCutProtocol.ProjectCutCommand, ModelCutProtocol.ProjectTransformCommand,
          "geometry-tools", "project-geometry-tools", "layer-height-model", "layer-height-project",
          ModelDeleteProtocol.Command, ModelDeleteProtocol.ProjectCommand, VolumeEditProtocol.Command, VolumeEditProtocol.ProjectCommand,
          UnitConvertProtocol.Command, UnitConvertProtocol.ProjectCommand, InvalidateCutProtocol.Command, InvalidateCutProtocol.ProjectCommand,
          InstanceSplitProtocol.Command, InstanceSplitProtocol.ProjectCommand, AssembleProtocol.Command, AssembleProtocol.ProjectCommand,
          LocalStretchProtocol.Command, LocalStretchProtocol.ProjectCommand,
          MeshBooleanProtocol.Command, MeshBooleanProtocol.ProjectCommand, AssemblyModelProtocol.Command, AssemblyModelProtocol.ProjectCommand,
          LayerRangesProtocol.Command, LayerRangesProtocol.ProjectCommand,
          ModelFileProtocol.ExportStlCommand, ModelFileProtocol.ProjectExportStlCommand, ModelFileProtocol.ReloadVolumesCommand, ModelFileProtocol.ProjectReloadVolumesCommand,
          ModelRepairProtocol.Command, ModelRepairProtocol.ProjectCommand,
          DecalProtocol.Edit, DecalProtocol.ProjectEdit, TextToolProtocol.Edit, TextToolProtocol.ProjectEdit, TextToolProtocol.Model, PaintAnnotationProtocol.Preview, PaintAnnotationProtocol.Commit };
    private readonly ConcurrentDictionary<Guid, long> cancelDelivered = new();
    private WorkerLivenessTimings livenessTimings = WorkerLivenessTimings.Default;
    private readonly object livenessGate = new();
    private Task? livenessTask;
    private TaskCompletionSource livenessRetuned = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private WorkerUnresponsiveReason livenessReason;
    private int abandoned;

    public event Action<WorkerLivenessVerdict>? LivenessChanged;
    public WorkerUnresponsiveReason LivenessReason { get { lock (livenessGate) return livenessReason; } }
    public bool Abandoned => Volatile.Read(ref abandoned) != 0;

    public void ConfigureLiveness(WorkerLivenessTimings timings)
    {
        ArgumentNullException.ThrowIfNull(timings);
        // A disposed client never starts monitoring (and its fields may never have been set up).
        if (Volatile.Read(ref disposed) != 0) return;
        lock (livenessGate)
        {
            livenessTimings = timings;
            // Wake a sleeping monitor so the new interval applies now, not after the old one.
            var retuned = livenessRetuned; livenessRetuned = new(TaskCreationOptions.RunContinuationsAsynchronously); retuned.TrySetResult();
            if (timings.Interval > TimeSpan.Zero && livenessTask is null or { IsCompleted: true } && !IsClosed)
                livenessTask = Task.Run(MonitorLivenessAsync);
        }
    }

    /// <summary>Replaces a hung process: every pending request ends with WorkerExited so callers unwind; the process is left for
    /// orderly disposal.</summary>
    public void Abandon(string reason)
    {
        if (Interlocked.Exchange(ref abandoned, 1) != 0) return;
        AddLog("abandoned: " + reason);
        MarkExited("Worker abandoned as unresponsive: " + reason);
    }

    // Only a cancel the Worker reports as delivered to a running native operation starts the stall clock.
    private void NoteCancelReply(JsonElement payload, WorkerResponse reply)
    {
        if (!payload.TryGetProperty("jobId", out var job) || !job.TryGetGuid(out var jobId)) return;
        if (reply.ErrorCode == ErrorCode.Success && reply.Data is { ValueKind: JsonValueKind.Object } data
            && data.TryGetProperty("delivered", out var delivered) && delivered.ValueKind == JsonValueKind.True
            && pending.ContainsKey(jobId))
            cancelDelivered.TryAdd(jobId, Stopwatch.GetTimestamp());
    }

    private async Task MonitorLivenessAsync()
    {
        var missed = 0;
        Task<WorkerResponse>? outstanding = null;
        while (true)
        {
            WorkerLivenessTimings timings; Task retuned;
            lock (livenessGate) { timings = livenessTimings; retuned = livenessRetuned.Task; }
            if (timings.Interval <= TimeSpan.Zero) return;
            try
            {
                if (await Task.WhenAny(Task.Delay(timings.Interval, lifetime.Token), retuned).ConfigureAwait(false) == retuned) continue;
            }
            catch (ObjectDisposedException) { return; }
            if (IsClosed || Abandoned) return;

            WorkerResponse? reply = null;
            // A probe still stuck in a full pipe counts as missed; no second probe is queued behind it.
            if (outstanding is null or { IsCompleted: true })
                try
                {
                    outstanding = ProbeAsync(timings.ReplyTimeout);
                    reply = await outstanding.WaitAsync(timings.ReplyTimeout + TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                }
                catch (TimeoutException) { }
                catch (ObjectDisposedException) { return; }
            if (IsClosed || Abandoned) return;
            if (reply is null || reply.ErrorCode == ErrorCode.Cancelled)
            {
                // Late, not lost: a probe is missed only when its own window passed; the next probe starts fresh.
                if (++missed >= timings.MissedLimit)
                    SetVerdict(WorkerUnresponsiveReason.HeartbeatTimeout, $"No heartbeat reply for {missed} probes.");
                continue;
            }
            if (reply.ErrorCode == ErrorCode.WorkerExited) return;
            missed = 0;
            if (StalledDispatch(reply, timings) is { } stalled) { SetVerdict(WorkerUnresponsiveReason.DispatchStalled, stalled); continue; }
            if (IgnoredCancel(timings) is { } ignored) { SetVerdict(WorkerUnresponsiveReason.CancelIgnored, ignored); continue; }
            SetVerdict(WorkerUnresponsiveReason.None, null);
        }
    }

    private async Task<WorkerResponse> ProbeAsync(TimeSpan replyTimeout)
    {
        using var timeout = new CancellationTokenSource(replyTimeout);
        try { return await RequestAsync(WorkerProtocol.HeartbeatCommand, new { }, timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return Result(Guid.Empty, ErrorCode.Cancelled); }
    }

    private static string? StalledDispatch(WorkerResponse reply, WorkerLivenessTimings timings)
    {
        // Any reply, even Unsupported from an older Worker, proves the process is alive; only a reported busy
        // inline command is judged.
        if (reply.ErrorCode != ErrorCode.Success || reply.Data is not { ValueKind: JsonValueKind.Object } data) return null;
        if (!data.TryGetProperty("busyCommand", out var command) || command.ValueKind != JsonValueKind.String) return null;
        if (LongInlineCommands.Contains(command.GetString()!)) return null;
        var busy = data.TryGetProperty("busyMilliseconds", out var ms) && ms.TryGetInt64(out var value) ? value : 0;
        return busy >= timings.DispatchStall.TotalMilliseconds ? $"Command '{command.GetString()}' busy for {busy / 1000} s." : null;
    }

    private string? IgnoredCancel(WorkerLivenessTimings timings)
    {
        foreach (var entry in cancelDelivered)
        {
            if (!pending.ContainsKey(entry.Key)) { cancelDelivered.TryRemove(entry.Key, out _); continue; }
            var age = Stopwatch.GetElapsedTime(entry.Value);
            if (age >= timings.CancelStall) return $"Cancelled operation still running after {(long)age.TotalSeconds} s.";
        }
        return null;
    }

    private void SetVerdict(WorkerUnresponsiveReason reason, string? detail)
    {
        lock (livenessGate)
        {
            if (livenessReason == reason) return;
            livenessReason = reason;
        }
        AddLog("liveness: " + reason + (detail is null ? "" : " " + detail));
        try { LivenessChanged?.Invoke(new(ProcessGeneration, reason != WorkerUnresponsiveReason.None, reason, detail)); }
        catch (Exception ex) { AddLog("liveness observer: " + ex.Message); }
    }
}
