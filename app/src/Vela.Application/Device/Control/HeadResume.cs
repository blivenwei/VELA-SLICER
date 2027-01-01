using Vela.Application.Device.Agents;

namespace Vela.Application.Device.Control;

/// <summary>Where a resume is: nothing is under way, the printer works (send nothing), it ended with an error (the next one can go out at
/// once), or the print goes on.</summary>
internal enum ResumeStage { Free, Busy, Failed, Done }

/// <summary>Lets a paused print go on after its heads were changed: once with the purge cooled (<see cref="CoolingResume"/>), and when
/// that ends with an error with the printer's own resume, which begins again from the start and turns the heads down if it fails too.
/// The script takes about a minute; what the printer answers in the end tells how it went, its status only when that answer is lost.</summary>
internal sealed class HeadResume(IDeviceCommandController controller)
{
    /// <summary>A printer that says "resuming" longer than this does nothing any more: a script stopped half-way.</summary>
    public static readonly TimeSpan StuckAfter = TimeSpan.FromMinutes(10);
    private const int Resuming = 130;
    private bool cooled, stopped;
    private Task<LateAnswer>? answer;
    private DateTimeOffset? resumingSince;

    /// <summary>What the printer said when a resume failed.</summary>
    public string? Error { get; private set; }

    public ResumeStage Look(PrinterStatusSnapshot status, DateTimeOffset now)
    {
        if (answer is { } waiting)
        {
            if (!waiting.IsCompleted) return ResumeStage.Busy;
            answer = null;
            var said = waiting.Result;
            // Also when the reading is older than the answer, or the user has paused again since.
            if (said is { Known: true, Error: null }) return ResumeStage.Done;
            if (said.Error is { } error) { Error = error; stopped = true; Diagnostics.AppLog.Warning("head-change", "resume: " + error); }
        }
        if (stopped) return ResumeStage.Failed;
        if (status.MachineAction is not { } action || action == 0) { resumingSince = null; return ResumeStage.Free; }
        resumingSince ??= now;
        if (action != Resuming || now - resumingSince < StuckAfter) return ResumeStage.Busy;
        stopped = true;
        return ResumeStage.Failed;
    }

    public async Task<DeviceCommandRecord> SendAsync(CancellationToken ct)
    {
        var record = await controller.ExecuteAsync(cooled || stopped ? DeviceCommand.ResumeAfterFailure() : DeviceCommand.ResumeCooled(), ct).ConfigureAwait(false);
        if (record.Outcome == DeviceCommandOutcome.Refused) return record;
        answer = record.Outcome == DeviceCommandOutcome.Sent ? Task.FromResult(new LateAnswer(true, null)) : record.Later;
        stopped = record is { Outcome: DeviceCommandOutcome.Failed, NoAnswer: false };
        if (stopped) Error = record.Detail;
        cooled = true;
        resumingSince = null;
        return record;
    }

    public void Forget() { cooled = stopped = false; answer = null; resumingSince = null; Error = null; }
}
