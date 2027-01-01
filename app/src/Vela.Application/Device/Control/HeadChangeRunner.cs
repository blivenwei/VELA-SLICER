using System.Text.Json;
using Vela.Application.Device.Agents;
using Vela.Contracts;

namespace Vela.Application.Device.Control;

/// <summary>A planned head change of the running print: from the start of <see cref="Layer"/> (1-based; 0: at once) these filaments are
/// printed with these heads. Only what changes is listed.</summary>
public sealed record HeadChangeTask(int Layer, HeadAssignment[] Heads)
{
    public bool AtOnce => Layer == 0;
}

/// <summary>A change this print has behind it: below <see cref="Layer"/> it was printed with these heads.</summary>
public sealed record HeadChangeMade(int Layer, HeadAssignment[] Before);

/// <summary>The planned changes of one print, by layer, and those made. <see cref="Armed"/>: the layer the printer was told to pause at.</summary>
public sealed record HeadChangeSchedule(string PrinterKey, string File, HeadAssignment[] Filaments, HeadChangeTask[] Tasks, DateTimeOffset? Began = null, int Armed = 0, HeadChangeMade[]? Made = null);

public enum HeadChangeActivity { Waiting, Pausing, Changing, Resuming, Failed }

/// <summary>What the runner is at. <see cref="Task"/>: the next change (or the one being made). <see cref="Refusal"/>: why it failed or,
/// while it still waits, why it could not be made with what the heads hold now.</summary>
public sealed record HeadChangeState(HeadChangeSchedule Schedule, HeadChangeActivity Activity, HeadChangeTask? Task, GateRefusal Refusal, string? Detail);

/// <summary>The planned changes per printer in one small file: a restarted app goes on with them.</summary>
public sealed class HeadChangeStore(string path)
{
    private readonly object gate = new();
    public static HeadChangeStore Default() => new(Path.Combine(DataRoot.Root, "head-change-plan.json"));

    private List<HeadChangeSchedule> Read()
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<List<HeadChangeSchedule>>(File.ReadAllText(path)) ?? [] : []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { Diagnostics.AppLog.Warning("head-change", "planned changes not read: " + ex.Message); return []; }
    }

    public HeadChangeSchedule? Load(string printerKey) { lock (gate) return Read().FirstOrDefault(s => s.PrinterKey == printerKey); }

    public void Save(string printerKey, HeadChangeSchedule? schedule)
    {
        lock (gate)
        {
            var list = Read();
            if (list.RemoveAll(s => s.PrinterKey == printerKey) == 0 && schedule is null) return;
            if (schedule is not null) list.Add(schedule);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
                var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(temporary, JsonSerializer.Serialize(list));
                File.Move(temporary, path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Diagnostics.AppLog.Warning("head-change", "planned changes not kept: " + ex.Message); }
        }
    }
}

/// <summary>Reads the running file on the printer.</summary>
public interface IHeadChangeFiles
{
    Task<long?> SizeAsync(string file, CancellationToken ct);
    Task<byte[]?> ReadAsync(string file, long offset, int count, CancellationToken ct);
}

/// <summary>Makes the planned head changes of a print (D-DEV-007): it pauses, changes the heads (<see cref="HeadChangePlan"/>) and lets
/// the print go on. For a layer the printer itself is told to pause there, so a change is never late: without the app the print waits,
/// paused, instead of going on in the wrong colour. A printer that cannot do that is paused by the app when it reports the layer. A
/// print the user has paused is not paused again; a change asked for at once is made and the print goes on. What cannot be made leaves
/// the print paused and says why. One per printer, shared by all windows.</summary>
public sealed class HeadChangeRunner : IDisposable
{
    public static readonly TimeSpan ConfirmWithin = TimeSpan.FromSeconds(15), AnswerWithin = TimeSpan.FromSeconds(6), PauseWithin = TimeSpan.FromSeconds(60), ResumeWithin = TimeSpan.FromSeconds(20), Again = TimeSpan.FromSeconds(3), SeenWithin = TimeSpan.FromSeconds(5);
    public const int MaximumTries = 3;
    private readonly IPrinterMonitor monitor;
    private readonly IDeviceCommandController controller;
    private readonly HeadChangeStore store;
    private readonly IHeadChangeFiles files;
    private readonly HeadRefillFollower? refill;
    private readonly Func<DateTimeOffset> clock;
    private readonly CancellationTokenSource stop = new();
    private readonly object sync = new();
    private readonly SamePrint print = new();
    private readonly string printer;
    private HeadChangeSchedule? schedule;
    private HeadChangeState? state;
    private (HeadChangePlan Plan, DateTimeOffset Until)? sent;
    private HeadChangeMade? making;
    private readonly HeadResume resume;
    /// <summary>When the printer answered that it went on.</summary>
    private DateTimeOffset? wentOn;
    private HeadChangeActivity activity;
    private (GateRefusal Refusal, string? Detail)? failure;
    private DateTimeOffset next = DateTimeOffset.MinValue, pauseUntil = DateTimeOffset.MinValue, resumeUntil = DateTimeOffset.MinValue;
    private int running, tries;

    public HeadChangeRunner(IPrinterMonitor monitor, IDeviceCommandController controller, HeadChangeStore store, IHeadChangeFiles files,
        HeadRefillFollower? refill = null, Func<DateTimeOffset>? clock = null)
    {
        this.monitor = monitor; this.controller = controller; this.store = store; this.files = files; this.refill = refill;
        this.clock = clock ?? (() => DateTimeOffset.UtcNow);
        printer = monitor.Address.PrinterKey;
        resume = new(controller);
        schedule = store.Load(printer);   // planned before the app was restarted
        monitor.Changed += OnChanged;
    }

    /// <summary>Null: nothing is planned.</summary>
    public HeadChangeState? State { get { lock (sync) return state; } }
    /// <summary>The changes the running print has behind it, from the bottom up.</summary>
    public IReadOnlyList<HeadChangeMade> MadeOf(string file) { lock (sync) return schedule is { Made: { } made } plan && plan.File == file ? made : []; }
    /// <summary>Raised on any thread when <see cref="State"/> changed.</summary>
    public event Action? Changed;
    /// <summary>The last step started (tests).</summary>
    public Task LastStep { get; private set; } = Task.CompletedTask;

    /// <summary>Plans a change of <paramref name="file"/>; one for the same layer takes the earlier one's place. Null: planned, else why
    /// not.</summary>
    public GateRefusal? Add(string file, HeadAssignment[] filaments, HeadChangeTask task)
    {
        ArgumentNullException.ThrowIfNull(task);
        if (monitor.Current.Status is not { IsJobActive: true } status) return GateRefusal.NotPrinting;
        if (status.Filename != file) return GateRefusal.JobChanged;
        if (!task.AtOnce && status.CurrentLayer is null) return GateRefusal.NotSupported;
        if (!task.AtOnce && (task.Layer <= status.CurrentLayer || task.Layer > status.TotalLayers)) return GateRefusal.OutOfRange;
        if (task.Heads.Length == 0) return GateRefusal.NothingChanged;
        lock (sync)
        {
            if (schedule is { } old && old.File != file) schedule = null;
            if (activity is HeadChangeActivity.Pausing or HeadChangeActivity.Changing or HeadChangeActivity.Resuming) return GateRefusal.Busy;
            var tasks = (schedule?.Tasks ?? []).Where(t => t.Layer != task.Layer).Append(task).OrderBy(t => t.Layer).ToArray();
            schedule = (schedule ?? new(printer, file, filaments, [])) with { Tasks = tasks, Filaments = filaments };
            if (task.Layer == tasks[0].Layer) { failure = null; making = null; ForgetResume(); tries = 0; next = DateTimeOffset.MinValue; if (activity == HeadChangeActivity.Failed) activity = HeadChangeActivity.Waiting; }
            store.Save(printer, schedule);
        }
        Publish();
        Step();
        return null;
    }

    /// <summary>Takes a planned change back; not one that is being made.</summary>
    public bool Remove(int layer)
    {
        lock (sync)
        {
            if (schedule is not { } plan || plan.Tasks.All(t => t.Layer != layer)) return false;
            if (activity is HeadChangeActivity.Pausing or HeadChangeActivity.Changing or HeadChangeActivity.Resuming && plan.Tasks[0].Layer == layer) return false;
            if (plan.Tasks[0].Layer == layer) { failure = null; making = null; ForgetResume(); tries = 0; sent = null; next = DateTimeOffset.MinValue; activity = HeadChangeActivity.Waiting; }
            schedule = plan with { Tasks = [.. plan.Tasks.Where(t => t.Layer != layer)] };
            store.Save(printer, schedule);
        }
        Publish();
        Step();
        return true;
    }

    /// <summary>Tries a failed change once more. Not with what the printer reported before: the user has just put something right (loaded
    /// filament, say), and the reading under way may still be from before that.</summary>
    public void Retry()
    {
        lock (sync) { if (failure is null) return; failure = null; tries = 0; next = DateTimeOffset.MinValue; activity = HeadChangeActivity.Waiting; }
        Volatile.Write(ref staleReports, 1);
        Publish();
    }

    private int staleReports;
    private void OnChanged(DeviceSnapshot snapshot) { if (Interlocked.Exchange(ref staleReports, 0) == 0) Step(); }

    private void Step()
    {
        if (stop.IsCancellationRequested || monitor.Current is not { Connection: DeviceConnectionState.Connected, Status: { } status }) return;
        lock (sync) if (schedule is null) return;
        if (Interlocked.Exchange(ref running, 1) == 1) return;
        LastStep = Task.Run(async () =>
        {
            try { await StepAsync(status, stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception ex) when (ex is HttpRequestException or TimeoutException or IOException or InvalidOperationException or OperationCanceledException)
            { Diagnostics.AppLog.Warning("head-change", ex.GetType().Name + ": " + ex.Message); if (++tries >= MaximumTries) Fail(GateRefusal.None, ex.Message); else next = clock() + Again; }
            finally { Volatile.Write(ref running, 0); }
            Publish();
        });
    }

    private async Task StepAsync(PrinterStatusSnapshot status, CancellationToken ct)
    {
        HeadChangeSchedule plan;
        lock (sync) { if (schedule is null) return; plan = schedule; }
        var now = clock();
        // A change that failed half-way: the file is selected (or none is) and nothing runs, but the printer still holds the pause.
        bool halfway = sent is not null && status is { State: PrintJobState.Standby, HoldsPause: true } && (status.Filename is null || status.Filename == plan.File);
        if (!halfway)
        {
            if (status.State == PrintJobState.Unknown) return;
            var (same, began) = status.IsJobActive && status.Filename == plan.File ? print.Check(plan.Began, status, now) : (false, null);
            if (!same) { Forget(); return; }
            if (began != plan.Began) Keep(plan = plan with { Began = began });
        }
        bool printing = status.State == PrintJobState.Printing;
        if (failure is not null)
        {
            if (!printing) return;
            // The user let the print go on without it.
            making = null;
            Finish(ref plan);
        }
        if (plan.Tasks.FirstOrDefault() is not { } task)
        {
            // Taken back before its layer came: the printer must not stop there. Asked for even when it does not report the layer yet.
            if (plan.Armed > 0 && status.CurrentLayer < plan.Armed && status.PausesAtLayer is not null)
            {
                if (now < next) return;
                if (!await SendAsync(DeviceCommand.PauseAtLayer(0), ct).ConfigureAwait(false) && ++tries < MaximumTries) { next = now + Again; return; }
            }
            lock (sync) if (schedule is { Tasks.Length: > 0 }) return;   // planned anew meanwhile
            // What was changed is kept as long as this print runs.
            if (plan.Made is { Length: > 0 }) { if (plan.Armed != 0) { tries = 0; Keep(plan with { Armed = 0 }); } return; }
            Forget();
            return;
        }
        bool made = !halfway && task.Heads.All(h => HeadOf(status, h.Filament) == h.Head);
        bool due = task.AtOnce || status.CurrentLayer >= task.Layer;
        if (!due && !halfway)
        {
            // Also while the user has it paused: they may let it go on without the app. A pause of theirs stays theirs.
            activity = HeadChangeActivity.Waiting;
            // Without a pause of its own the printer is paused below once it reports the layer.
            if (status.PausesAtLayer is null || status.PausesAtLayer == task.Layer || now < next) return;
            next = now + Again;
            if (await SendAsync(DeviceCommand.PauseAtLayer(task.Layer), ct).ConfigureAwait(false)) Keep(plan with { Armed = task.Layer });
            return;
        }
        if (printing)
        {
            if (made) { Finish(ref plan); return; }
            // Due and still printing: asked for at once, a printer without a pause at a layer, or one that did not take it (it does not
            // pause inside a part it skips). Not while it is pausing already, and only outside such a part.
            if (status.HoldsPause || status.InSkippedPart || now < next) return;
            if (activity == HeadChangeActivity.Pausing && now < pauseUntil) return;
            activity = HeadChangeActivity.Pausing; pauseUntil = now + PauseWithin; Publish();
            if (!await SendAsync(DeviceCommand.Pause(), ct).ConfigureAwait(false)) { activity = HeadChangeActivity.Waiting; Count("the printer did not pause"); }
            return;
        }
        if (!halfway)
        {
            // A head that ran out: the refill's or the user's, unless they ask for it at once.
            if (status.PausedHeads is { RanOut: true } && !task.AtOnce) return;
            // Still at its pause, or going on already: heating and priming take it a minute or two.
            if (wentOn is null && resume.Look(status, now) is var stage) switch (stage)
            {
                case ResumeStage.Busy: resumeUntil = now + ResumeWithin; return;
                case ResumeStage.Done: wentOn = now; break;
                case ResumeStage.Failed: resumeUntil = DateTimeOffset.MinValue; lastError = resume.Error ?? lastError; break;
            }
            // Its next reading says that it prints. Still paused after that: the user has paused again, and that pause is theirs.
            if (wentOn is { } at) { if (now - at >= SeenWithin) Finish(ref plan); return; }
            if (made && (sent is null || status.FilePosition == sent.Value.Plan.Position)) { await ResumeAsync(ct).ConfigureAwait(false); return; }
        }
        if (now < next) return;
        if (sent is { } last)
        {
            if (now < last.Until) return;
            if (++tries >= MaximumTries) { Fail(GateRefusal.None, "the printer does not report the change"); return; }
            if (!halfway) sent = null;
        }
        await ChangeAsync(plan, task, status, halfway, ct).ConfigureAwait(false);
    }

    private async Task ChangeAsync(HeadChangeSchedule plan, HeadChangeTask task, PrinterStatusSnapshot status, bool halfway, CancellationToken ct)
    {
        activity = HeadChangeActivity.Changing; Publish();
        var heads = plan.Filaments.Select(f => task.Heads.FirstOrDefault(h => h.Filament == f.Filament) is { } to ? f with { Head = to.Head } : f with { Head = HeadOf(status, f.Filament) }).ToArray();
        var change = halfway ? sent!.Value.Plan : HeadChangePlan.Create(status, heads, null);
        if (change is null) { Fail(GateRefusal.NoHeldPause, null); return; }
        // Selecting the file closes the one in use first, so it must be there to be opened again.
        if (await files.SizeAsync(change.File, ct).ConfigureAwait(false) != change.FileSize) { Fail(GateRefusal.FileGone, null); return; }
        if (change.NeedsActiveFilament) change = change with { ActiveFilament = await HeadChangePlan.FilamentAtAsync(change.File, change.Position, files.ReadAsync, ct).ConfigureAwait(false) };
        refill?.TakenOver(change.Position);
        making ??= new(Math.Max(task.Layer, status.CurrentLayer ?? 0), [.. plan.Filaments.Select(f => f with { Head = HeadOf(status, f.Filament) })]);
        var record = await controller.ExecuteAsync(DeviceCommand.ChangeHeads(change, halfway), ct).ConfigureAwait(false);
        var now = clock();
        switch (record.Outcome)
        {
            case DeviceCommandOutcome.Sent: sent = (change, now + ConfirmWithin); return;
            // Without an answer the printer may have done it all the same: its next report decides.
            case DeviceCommandOutcome.Failed: sent = (change, now + AnswerWithin); lastError = record.Detail; return;
        }
        if (record.Refusal is GateRefusal.Busy or GateRefusal.Stale or GateRefusal.Disconnected) { next = now + Again; return; }
        // Paused inside a part the printer skips, where it would lose track of the skipping: a little further, then again.
        if (record.Refusal == GateRefusal.InSkippedPart && ++tries < MaximumTries)
        { activity = HeadChangeActivity.Waiting; if (!await SendAsync(DeviceCommand.Resume(), ct).ConfigureAwait(false)) next = now + Again; return; }
        Fail(record.Refusal, null);
    }

    private string? lastError;
    private void ForgetResume() { resume.Forget(); wentOn = null; }

    private async Task ResumeAsync(CancellationToken ct)
    {
        var now = clock();
        if (now < next || activity == HeadChangeActivity.Resuming && now < resumeUntil) return;
        if (activity == HeadChangeActivity.Resuming && ++tries >= MaximumTries) { Fail(GateRefusal.None, "the printer did not go on"); return; }
        activity = HeadChangeActivity.Resuming; Publish();
        // Done once the printer reports that it prints. What the first one could not do is left to the printer's own resume, which
        // begins again from the start.
        var record = await resume.SendAsync(ct).ConfigureAwait(false);
        if (record.Outcome != DeviceCommandOutcome.Sent) lastError = record.Detail;
        if (record.Outcome == DeviceCommandOutcome.Sent || record.NoAnswer) resumeUntil = clock() + ResumeWithin;
        else { activity = HeadChangeActivity.Changing; Count("the printer did not go on"); }
    }

    private async Task<bool> SendAsync(DeviceCommand command, CancellationToken ct)
    {
        var record = await controller.ExecuteAsync(command, ct).ConfigureAwait(false);
        if (record.Outcome != DeviceCommandOutcome.Sent) lastError = record.Detail;
        return record.Outcome == DeviceCommandOutcome.Sent || record.NoAnswer;
    }

    private void Count(string what) { if (++tries >= MaximumTries) Fail(GateRefusal.None, lastError ?? what); else next = clock() + Again; }

    private void Fail(GateRefusal refusal, string? detail)
    {
        Diagnostics.AppLog.Warning("head-change", "failed: " + refusal + " " + (detail ?? "") + " " + lastError);
        lock (sync) { failure = (refusal, detail is null ? null : lastError ?? detail); activity = HeadChangeActivity.Failed; }
    }

    /// <summary>The first planned change is done (or given up): the next one is up.</summary>
    private void Finish(ref HeadChangeSchedule plan)
    {
        var done = plan.Tasks[0].Layer;
        lock (sync)
        {
            failure = null; sent = null; ForgetResume(); tries = 0; next = pauseUntil = resumeUntil = DateTimeOffset.MinValue; lastError = null; activity = HeadChangeActivity.Waiting;
            schedule = plan = (schedule ?? plan) with { Tasks = [.. (schedule ?? plan).Tasks.Where(t => t.Layer != done)] };
            if (making is not null) { schedule = plan = plan with { Made = [.. plan.Made ?? [], making] }; making = null; }
            store.Save(printer, schedule);
        }
    }

    private void Keep(HeadChangeSchedule changed)
    {
        lock (sync) { if (schedule is null) return; schedule = schedule with { Began = changed.Began, Armed = changed.Armed }; store.Save(printer, schedule); }
    }

    private void Forget()
    {
        lock (sync)
        {
            schedule = null; failure = null; sent = null; making = null; ForgetResume(); tries = 0; next = DateTimeOffset.MinValue; activity = HeadChangeActivity.Waiting; print.Forget();
            store.Save(printer, null);
        }
    }

    private void Publish()
    {
        lock (sync)
        {
            HeadChangeState? now = null;
            if (schedule is { Tasks.Length: > 0 } plan)
            {
                var task = plan.Tasks[0];
                var refusal = failure?.Refusal ?? (activity == HeadChangeActivity.Waiting && monitor.Current.Status is { } status ? Problem(status, plan, task) : GateRefusal.None);
                now = new(plan, activity, task, refusal, failure?.Detail);
            }
            if (Equals(now, state)) return;
            state = now;
        }
        Changed?.Invoke();
    }

    /// <summary>Why a planned change could not be made with what the heads hold now.</summary>
    public static GateRefusal Problem(PrinterStatusSnapshot status, HeadChangeSchedule plan, HeadChangeTask task)
    {
        ArgumentNullException.ThrowIfNull(status); ArgumentNullException.ThrowIfNull(plan); ArgumentNullException.ThrowIfNull(task);
        foreach (var to in task.Heads)
            if (HeadRefill.Check(status, to.Type, HeadOf(status, to.Filament), to.Head) is not GateRefusal.None and var refusal) return refusal;
        return GateRefusal.None;
    }

    internal static int HeadOf(PrinterStatusSnapshot status, int filament) =>
        !status.ExtruderMap.IsDefaultOrEmpty && filament < status.ExtruderMap.Length ? status.ExtruderMap[filament] : filament;

    public void Dispose()
    {
        monitor.Changed -= OnChanged;
        stop.Cancel();
    }
}
