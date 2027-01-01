using System.Collections.Immutable;
using System.Text.Json;
using Vela.Application.Device.Agents;
using Vela.Application.Upload;
using Vela.Contracts;

namespace Vela.Application.Device.Control;

/// <summary>A print sent with a chosen refill (D-DEV-007 3.4): the choices, what every head held and which filaments the file uses. The
/// printer's own refill is off for this print; <see cref="Restore"/>: it was on before and is put back afterwards. <see cref="Began"/>:
/// when the printer's clock of the print started, which tells the same file printed once more from this print.</summary>
public sealed record HeadRefillJob(string PrinterKey, string File, int Choices, bool Restore, bool Seen, DateTimeOffset SentAt,
    HeadFilament[] Held, HeadAssignment[] Filaments, DateTimeOffset? Began = null);

/// <summary>The print with a chosen refill of each printer, in one small file: a restarted app still knows it.</summary>
public sealed class HeadRefillStore(string path)
{
    private readonly object gate = new();
    private List<HeadRefillJob>? jobs;

    public static HeadRefillStore Default() => new(Path.Combine(DataRoot.Root, "head-refill.json"));

    private List<HeadRefillJob> Load()
    {
        if (jobs is not null) return jobs;
        try { jobs = File.Exists(path) ? JsonSerializer.Deserialize<List<HeadRefillJob>>(File.ReadAllText(path)) : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { Diagnostics.AppLog.Warning("refill", "chosen refills not read: " + ex.Message); }
        return jobs ??= [];
    }

    public HeadRefillJob? Of(string printerKey) { lock (gate) return Load().FirstOrDefault(j => j.PrinterKey == printerKey); }

    /// <summary>Keeps <paramref name="job"/> in place of the printer's earlier one, or (null) forgets that.</summary>
    public KernelResult Set(string printerKey, HeadRefillJob? job)
    {
        lock (gate)
        {
            var list = Load();
            list.RemoveAll(j => j.PrinterKey == printerKey);
            if (job is not null) list.Add(job);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
                var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(temporary, JsonSerializer.Serialize(list));
                File.Move(temporary, path, overwrite: true);
                return new(ErrorCode.Success);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(ErrorCode.IoError, ex.Message); }
        }
    }
}

/// <summary>Does the refill the user chose in the print dialog. A head that ran out pauses the print; its filaments then go to the
/// chosen head (<see cref="HeadChangePlan"/>) and the print goes on. "Pause and wait", a chosen head that cannot print the material
/// and any failure leave the print paused: never a wrong colour. After the print the printer's own refill is switched back on.
/// One per printer (shared by all windows).</summary>
public sealed class HeadRefillFollower : IDisposable
{
    public static readonly TimeSpan NeverStarted = TimeSpan.FromMinutes(5), RetryAfter = TimeSpan.FromSeconds(15);
    public const int MaximumTries = 3;
    private readonly IPrinterMonitor monitor;
    private readonly IDeviceCommandController controller;
    private readonly HeadRefillStore store;
    private readonly Func<DateTimeOffset> clock;
    private readonly CancellationTokenSource stop = new();
    private int running, tries, resumes;
    private long? handled;
    /// <summary>The filaments given to another head: once the printer reports it, the print goes on.</summary>
    private (int Head, int[] Filaments, long Position)? moved;
    private readonly HeadResume resume;
    private readonly Func<string, CancellationToken, Task<long?>> sizeOf;
    private readonly SamePrint print = new();
    private long takenOver = -1;
    private int holds;
    private DateTimeOffset next = DateTimeOffset.MinValue;

    public HeadRefillFollower(IPrinterMonitor monitor, IDeviceCommandController controller, HeadRefillStore store,
        Func<string, CancellationToken, Task<long?>> sizeOf, Func<DateTimeOffset>? clock = null)
    {
        this.monitor = monitor; this.controller = controller; this.store = store; this.sizeOf = sizeOf;
        this.clock = clock ?? (() => DateTimeOffset.UtcNow);
        resume = new(controller);
        monitor.Changed += OnChanged;
    }

    /// <summary>The user is choosing heads: until this is given back nothing is changed or resumed by itself.</summary>
    public IDisposable Hold() { Interlocked.Increment(ref holds); return new Release(this); }

    /// <summary>The user changed the heads of the pause at <paramref name="position"/>: whether it goes on is theirs to say.</summary>
    public void TakenOver(long position) => Interlocked.Exchange(ref takenOver, position);

    private sealed class Release(HeadRefillFollower owner) : IDisposable
    {
        private int given;
        public void Dispose() { if (Interlocked.Exchange(ref given, 1) == 0) Interlocked.Decrement(ref owner.holds); }
    }

    private bool IsSamePrint(ref HeadRefillJob job, PrinterStatusSnapshot status)
    {
        var (same, began) = print.Check(job.Began, status, clock());
        if (same && began != job.Began) store.Set(job.PrinterKey, job = job with { Began = began });
        return same;
    }

    /// <summary>The last step started (tests).</summary>
    public Task LastStep { get; private set; } = Task.CompletedTask;

    private void OnChanged(DeviceSnapshot snapshot)
    {
        if (stop.IsCancellationRequested || snapshot is not { Connection: DeviceConnectionState.Connected, Status: { } status }
            || store.Of(monitor.Address.PrinterKey) is not { } job || Interlocked.Exchange(ref running, 1) == 1) return;
        LastStep = Task.Run(async () =>
        {
            try { await StepAsync(job, status, stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception ex) when (ex is HttpRequestException or TimeoutException or IOException or InvalidOperationException or OperationCanceledException)
            { Diagnostics.AppLog.Warning("refill", "chosen refill: " + ex.GetType().Name + ": " + ex.Message); next = clock() + RetryAfter; }
            finally { Volatile.Write(ref running, 0); }
        });
    }

    private async Task StepAsync(HeadRefillJob job, PrinterStatusSnapshot status, CancellationToken ct)
    {
        bool mine = status.IsJobActive && status.Filename == job.File && IsSamePrint(ref job, status);
        if (!mine)
        {
            // Between the start request and the first status of the print nothing runs yet.
            if (status.State == PrintJobState.Unknown || !job.Seen && clock() - job.SentAt < NeverStarted) return;
            if (job.Restore && status.AutoRefill == false)
            {
                if (clock() < next) return;
                if ((await controller.ExecuteAsync(DeviceCommand.SetAutoRefill(true), ct).ConfigureAwait(false)).Outcome != DeviceCommandOutcome.Sent) { next = clock() + RetryAfter; return; }
            }
            store.Set(job.PrinterKey, null);
            handled = null; moved = null; resume.Forget(); tries = resumes = 0; print.Forget(); Interlocked.Exchange(ref takenOver, -1);
            return;
        }
        if (!job.Seen) store.Set(job.PrinterKey, job = job with { Seen = true });
        if (status.State == PrintJobState.Printing)
        {
            handled = null; moved = null; resume.Forget(); tries = resumes = 0;
            // What a head holds can change during the print (another spool in it); an empty head keeps what it printed with.
            var held = job.Held.Select(h => status.Filament(h.Head) is { Present: true, Type: { Length: > 0 } type } now && type != "NONE" ? now : h).ToArray();
            if (!held.SequenceEqual(job.Held)) store.Set(job.PrinterKey, job with { Held = held });
            return;
        }
        if (status is not { State: PrintJobState.Paused, PausedHeads: { RanOut: true } paused, FilePosition: { } position } || clock() < next) return;
        // Still at its pause, or going on already (that takes it a minute or two).
        var stage = resume.Look(status, clock());
        if (stage == ResumeStage.Busy) return;
        // It went on from there. A pause somewhere else since then is another one.
        if (stage == ResumeStage.Done && moved is { } done) { handled = done.Position; moved = null; }
        if (Volatile.Read(ref holds) > 0) return;
        if (Interlocked.Read(ref takenOver) == position) { moved = null; handled = position; return; }
        // Stuck in a resume from before the app was restarted: the heads are changed already.
        if (stage == ResumeStage.Failed && moved is null && handled != position) { await GoOnAsync(position, ct).ConfigureAwait(false); return; }
        if (moved is { } to && to.Position == position)
        {
            if (to.Filaments.All(f => HeadOf(status, f) == to.Head))
            {
                await GoOnAsync(position, ct).ConfigureAwait(false);
                return;
            }
            if (handled == position) return;   // sent; the printer reports it with one of the next readings
            moved = null;
        }
        if (handled == position || tries >= MaximumTries) return;
        int empty = paused.Head;
        // Filament at the head again: the user is there, or it only jammed. Either way they decide.
        if (status.Filament(empty)?.Present != false) return;
        int? target = new RefillChoices(job.Choices)[empty] switch
        {
            RefillChoices.Automatic => job.Held.FirstOrDefault(h => h.Head == empty) is { } used ? HeadRefill.Automatic(status, used) : null,
            RefillChoices.Wait => null,
            var choice => choice - 1,
        };
        var heads = job.Filaments.Select(f => f with { Head = HeadOf(status, f.Filament) }).ToArray();
        if (target is not { } head || heads.All(h => h.Head != empty)) { handled = position; return; }
        var plan = HeadChangePlan.Create(status, heads.Select(h => h.Head == empty ? h with { Head = head } : h), null);
        if (plan is null) return;
        // Selecting the file closes the one in use first, so it must be there to be opened again.
        if (await sizeOf(job.File, ct).ConfigureAwait(false) != status.FileSize)
        { Diagnostics.AppLog.Warning("refill", "the printing file is no longer on the printer: it stays paused"); handled = position; return; }
        if (Volatile.Read(ref holds) > 0) return;
        var step = (head, heads.Where(h => h.Head == empty).Select(h => h.Filament).ToArray(), position);
        var sent = await controller.ExecuteAsync(DeviceCommand.ChangeHeads(plan), ct).ConfigureAwait(false);
        if (sent.Outcome == DeviceCommandOutcome.Sent) { handled = position; moved = step; return; }
        Diagnostics.AppLog.Warning("refill", "head " + (empty + 1) + " to " + (head + 1) + ": " + sent.Outcome + " " + sent.Refusal + " " + sent.Detail);
        // Busy: the printer is still working on its pause. Anything the gate refuses for good stays paused.
        if (sent.Refusal is GateRefusal.Busy or GateRefusal.Stale) { next = clock() + TimeSpan.FromSeconds(2); return; }
        // Without an answer the printer may have done it all the same: the next reading tells.
        if (sent.Outcome == DeviceCommandOutcome.Failed) { tries++; moved = step; next = clock() + RetryAfter; } else handled = position;
    }

    /// <summary>Lets the print go on; how that went shows in the next steps. After some failures it stays paused.</summary>
    private async Task GoOnAsync(long position, CancellationToken ct)
    {
        if (resumes >= MaximumTries)
        {
            Diagnostics.AppLog.Warning("refill", "the print did not go on: " + resume.Error);
            moved = null; handled = position;
            return;
        }
        var resumed = await resume.SendAsync(ct).ConfigureAwait(false);
        if (resumed.Outcome != DeviceCommandOutcome.Refused) resumes++;
        if (resumed.Outcome != DeviceCommandOutcome.Sent) next = clock() + RetryAfter;
    }

    private static int HeadOf(PrinterStatusSnapshot status, int filament) =>
        !status.ExtruderMap.IsDefaultOrEmpty && filament < status.ExtruderMap.Length ? status.ExtruderMap[filament] : filament;

    public void Dispose()
    {
        monitor.Changed -= OnChanged;
        stop.Cancel();
    }
}
