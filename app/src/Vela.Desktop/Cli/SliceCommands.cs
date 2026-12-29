using System.Text.Json.Nodes;
using Avalonia.Threading;
using Vela.Contracts;
namespace Vela.Desktop.Cli;

/// <summary>An operation the command line started (a slice of one plate or of all plates). Its end state is the slice's own result once
/// published (succeeded / failed / cancelled); the preview is a separate wait.</summary>
internal sealed class CliOperation(Guid session, string kind, int[] plates)
{
    public Guid Id { get; } = Guid.NewGuid();
    public Guid Session { get; } = session;
    public string Kind { get; } = kind;
    public int[] Plates { get; set; } = plates;
    public string State { get; private set; } = "running";
    public KernelResult? Error { get; private set; }
    public int? StoppedAt { get; set; }
    public Dictionary<int, (Guid? Job, string How)> Results { get; } = [];
    public DateTime Started { get; } = DateTime.UtcNow;
    public DateTime? Ended { get; private set; }
    private readonly TaskCompletionSource done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task Done => done.Task;

    public void Finish(KernelResult result)
    {
        State = result.IsSuccess ? "succeeded" : result.ErrorCode == ErrorCode.Cancelled ? "cancelled" : "failed";
        Error = result.IsSuccess ? null : result;
        Ended = DateTime.UtcNow;
        done.TrySetResult();
    }

    public JsonObject ToJson() => new()
    {
        ["op"] = Id.ToString(),
        ["session"] = Session.ToString(),
        ["kind"] = Kind,
        ["state"] = State,
        ["plates"] = new JsonArray(Plates.Select(p => (JsonNode?)p).ToArray()),
        ["results"] = new JsonArray(Results.OrderBy(r => r.Key).Select(r => (JsonNode?)new JsonObject
            { ["plate"] = r.Key, ["job"] = r.Value.Job?.ToString(), ["how"] = r.Value.How }).ToArray()),
        ["stopped_at"] = StoppedAt,
        ["error"] = Error is { } e ? new JsonObject { ["code"] = e.ErrorCode.ToString(), ["message"] = e.Message } : null,
        ["seconds"] = Math.Round(((Ended ?? DateTime.UtcNow) - Started).TotalSeconds, 1),
    };
}

/// <summary>The last 64 operations.</summary>
internal static class CliOperations
{
    private static readonly LinkedList<CliOperation> recent = new();
    public static void Add(CliOperation op) { recent.AddFirst(op); while (recent.Count > 64) recent.RemoveLast(); }
    public static CliOperation? Find(string? id) => Guid.TryParse(id, out var guid) ? recent.FirstOrDefault(o => o.Id == guid) : null;
}

internal static class SliceCommands
{
    [CliCommand("plate", Description = "Select a plate like clicking it in the plate bar. On the Preview page the view turns to the plate, "
        + "as after that click.", Tags = ["mutating"])]
    [CliArg("plate", "Plate index (0-based, as plate.list).", Positional = true, Required = true)]
    private static async Task<CliReply> Select(CliContext c)
    {
        var (window, error) = c.Workspace();
        if (error is not null) return error;
        var plate = c.Int("plate");
        if (!plate.IsSuccess) return CliContext.Usage(plate.Message!);
        var plates = window!.CliEditor.Plates.Count;
        if (plate.Value < 0 || plate.Value >= Math.Max(1, plates)) return CliContext.Usage("There is no plate " + plate.Value + ".");
        if (CliContext.Admit(window) is { } refused) return refused;
        await window.SelectPlate(plate.Value!.Value);
        if (window.IsPreviewMode) await window.LookAtPickedPlate(plate.Value.Value);
        return window.CliEditor.ActivePlateIndex == plate.Value
            ? CliContext.Ok(new JsonObject { ["active_plate"] = plate.Value })
            : CliContext.Failed(ErrorCode.Cancelled, "not_selected", "The plate was not selected: " + window.CliBusyText);
    }

    [CliCommand("slice", Description = "Slice like the slice button: the active plate, or every plate with --all. Replies at once with an operation id.",
        Tags = ["mutating", "long"])]
    [CliArg("all", "Slice all plates (Slice all).", Flag = true)]
    [CliArg("plate", "Slice this plate; it must be the active one (use plate.select).")]
    private static Task<CliReply> Run(CliContext c)
    {
        var (window, error) = c.Workspace();
        if (error is not null) return Task.FromResult(error);
        var all = c.Flag("all");
        var editor = window!.CliEditor;
        var active = editor.ActivePlateIndex;
        var plate = c.Int("plate");
        if (!plate.IsSuccess) return Task.FromResult(CliContext.Usage(plate.Message!));
        if (all && plate.Value is not null) return Task.FromResult(CliContext.Usage("Give --all or --plate, not both."));
        if (plate.Value is { } wanted && wanted != active)
            return Task.FromResult(CliContext.Refused(ErrorCode.InvalidArgument, "plate_not_active", "Plate " + wanted + " is not the active plate (" + active + "); run plate.select first."));
        if (CliContext.Admit(window) is { } refused) return Task.FromResult(refused);
        var plates = all ? Enumerable.Range(0, Math.Max(1, editor.Plates.Count)).ToArray() : [active];
        var op = new CliOperation(window.WorkspaceSessionId, all ? "slice_all" : "slice_plate", plates);
        // Slice plate is grey while the plate's result is current: nothing to do, the operation is done with that result.
        if (!all && window.CliPlateJobs().ElementAtOrDefault(active) is { } current)
        {
            op.Results[active] = (current, "already");
            op.Finish(new(ErrorCode.Success));
            CliOperations.Add(op);
            return Task.FromResult(CliContext.Ok(op.ToJson()));
        }
        var (run, why) = window.CliStartSlice(all);
        if (run is null) return Task.FromResult(why.ErrorCode == ErrorCode.Busy ? CliContext.Busy("The project is busy.") : CliContext.Refused(why.ErrorCode, "unavailable", why.Message ?? why.ErrorCode.ToString()));
        CliOperations.Add(op);
        _ = FinishAsync(window, op, run);
        return Task.FromResult(CliContext.Ok(op.ToJson()));
    }

    private static async Task FinishAsync(MainWindow window, CliOperation op, Task<KernelResult> run)
    {
        KernelResult result;
        try { result = await run; }
        catch (Exception ex) { result = new(ex is OperationCanceledException ? ErrorCode.Cancelled : ErrorCode.InternalError, ex.Message); }
        var jobs = window.CliPlateJobs();
        if (op.Kind == "slice_all" && window.LastSliceAllOutcome is { } outcome)
        {
            foreach (var p in outcome.Sliced) op.Results[p] = (jobs.ElementAtOrDefault(p), "sliced");
            foreach (var p in outcome.AlreadySliced) op.Results[p] = (jobs.ElementAtOrDefault(p), "already");
            foreach (var p in op.Plates.Where(p => !op.Results.ContainsKey(p))) op.Results[p] = (null, "not_sliced");
            op.StoppedAt = outcome.StoppedAt;
        }
        else foreach (var p in op.Plates) op.Results[p] = result.IsSuccess ? (jobs.ElementAtOrDefault(p), "sliced") : (null, "not_sliced");
        // Success means published: a plate that should hold the new result but does not was replaced before publication.
        if (result.IsSuccess && op.Results.Any(r => r.Value.How == "sliced" && r.Value.Job is null))
            result = new(ErrorCode.Cancelled, "The result was not published (the scene changed).");
        op.Finish(result);
    }

    [CliCommand("slice", Description = "State of an operation (running, succeeded, failed, cancelled) and its per-plate results.", Tags = ["read"])]
    [CliArg("op", "Operation id from slice.run.", Required = true)]
    private static Task<CliReply> Status(CliContext c) =>
        Task.FromResult(CliOperations.Find(c.Arg("op")) is { } op ? CliContext.Ok(op.ToJson())
            : CliContext.Failed(ErrorCode.InvalidArgument, "unknown_operation", "No operation " + c.Arg("op") + "."));

    [CliCommand("slice", Description = "Cancel the running slice like its cancel button (allowed while slicing).", Tags = ["mutating"])]
    private static async Task<CliReply> Cancel(CliContext c)
    {
        var (window, error) = c.Workspace();
        if (error is not null) return error;
        if (CliContext.OpenDialog() is { } dialog)
            return CliContext.Refused(ErrorCode.Busy, "blocked_by_dialog", "A dialog is open: " + CliContext.DialogName(dialog) + ".");
        if (!window!.CliSliceRunning) return CliContext.Refused(ErrorCode.InvalidArgument, "not_slicing", "No slice is running.");
        await window.CliCancelSlice();
        return CliContext.Ok(new JsonObject { ["cancel_requested"] = true });
    }

    [CliCommand("op", Description = "Wait for an operation's end state (--op), its preview on a plate (--preview --op --plate), "
        + "or the project being idle / a dialog (--until idle|dialog).", Tags = ["read"])]
    [CliArg("op", "Operation id.")]
    [CliArg("preview", "Wait until the operation's result on --plate is loaded in the preview.", Flag = true)]
    [CliArg("plate", "Plate for --preview.")]
    [CliArg("until", "idle | dialog")]
    [CliArg("timeout", "Seconds (default 600).")]
    private static async Task<CliReply> Wait(CliContext c)
    {
        var timeout = c.Number("timeout");
        if (!timeout.IsSuccess) return CliContext.Usage(timeout.Message!);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(timeout.Value ?? 600);
        var until = c.Arg("until");
        if (until is not null)
        {
            if (until is not ("idle" or "dialog")) return CliContext.Usage("--until is idle or dialog.");
            var (window, error) = c.Workspace();
            if (error is not null) return error;
            while (true)
            {
                if (CliHost.Stopping.IsCompleted) return AppClosing();
                if (!c.Host.Windows.Contains(window!)) return CliContext.Refused(ErrorCode.Cancelled, "session_closed", "The session was closed.");
                if (until == "idle" && !window!.CliBusy && !window.TowerMovesPending) return CliContext.Ok(new JsonObject { ["idle"] = true });
                if (until == "dialog" && CliContext.OpenDialog() is { } dialog) return CliContext.Ok(new JsonObject { ["dialog"] = CliContext.DialogName(dialog) });
                if (DateTime.UtcNow > deadline) return CliReply.Failure(CliExit.Busy, ErrorCode.Busy, "timeout", "Timed out waiting for " + until + ".");
                await Task.Delay(100);
            }
        }
        if (CliOperations.Find(c.Arg("op")) is not { } op)
            return c.Arg("op") is null ? CliContext.Usage("Give --op, or --until idle|dialog.") : CliContext.Failed(ErrorCode.InvalidArgument, "unknown_operation", "No operation " + c.Arg("op") + ".");
        if (!c.Flag("preview"))
        {
            var left = deadline - DateTime.UtcNow;
            if (left > TimeSpan.Zero) await Task.WhenAny(op.Done, Task.Delay(left), CliHost.Stopping);
            if (!op.Done.IsCompleted && CliHost.Stopping.IsCompleted) return AppClosing();
            if (!op.Done.IsCompleted) return CliReply.Failure(CliExit.Busy, ErrorCode.Busy, "timeout", "The operation is still running.", op.ToJson());
            return op.State == "succeeded" ? CliContext.Ok(op.ToJson())
                : CliReply.Failure(CliExit.Failed, op.Error?.ErrorCode ?? ErrorCode.Cancelled, op.State, op.Error?.Message, op.ToJson());
        }
        return await WaitPreviewAsync(c, op, deadline);
    }

    private static CliReply AppClosing() => CliContext.Refused(ErrorCode.Cancelled, "app_closing", "The app is closing.");

    private static async Task<CliReply> WaitPreviewAsync(CliContext c, CliOperation op, DateTime deadline)
    {
        var plate = c.Int("plate");
        if (!plate.IsSuccess || plate.Value is null) return CliContext.Usage("--preview needs --plate <n>.");
        var window = c.Host.Windows.FirstOrDefault(w => w.WorkspaceSessionId == op.Session);
        if (window is null) return CliContext.Refused(ErrorCode.Cancelled, "session_closed", "The operation's session was closed.");
        while (true)
        {
            if (CliHost.Stopping.IsCompleted) return AppClosing();
            if (!c.Host.Windows.Contains(window)) return CliContext.Refused(ErrorCode.Cancelled, "session_closed", "The session was closed.");
            if (op.Done.IsCompleted && op.State != "succeeded")
                return CliReply.Failure(CliExit.Failed, op.Error?.ErrorCode ?? ErrorCode.Cancelled, op.State, "The operation ended " + op.State + ".", op.ToJson());
            if (!window.IsPresentationActive) return CliContext.Refused(ErrorCode.Cancelled, "session_inactive", "The session is not the tab in front.");
            if (window.CliEditor.ActivePlateIndex != plate.Value)
                return CliContext.Refused(ErrorCode.InvalidArgument, "plate_not_active", "Plate " + plate.Value + " is not the active plate; run plate.select.");
            if (!window.IsPreviewMode) return CliContext.Refused(ErrorCode.InvalidArgument, "not_in_preview", "The project is not in the preview; run view.tab preview.");
            if (op.Done.IsCompleted)
            {
                if (!op.Results.TryGetValue(plate.Value.Value, out var expected) || expected.Job is not { } job)
                    return CliReply.Failure(CliExit.Failed, ErrorCode.InvalidArgument, "no_result", "The operation has no result on plate " + plate.Value + ".");
                if (window.CliPlateJobs().ElementAtOrDefault(plate.Value.Value) != job)
                    return CliReply.Failure(CliExit.Failed, ErrorCode.Cancelled, "stale", "The plate's result was replaced.");
                if (window.CliLoadedPreviewJob == job && window.CliToolpathsDrawn) return CliContext.Ok(new JsonObject { ["preview_ready"] = true, ["job"] = job.ToString() });
                if (window.LastPreviewFailure is { Job: var failed, Error: var why } && failed == job)
                    return CliReply.Failure(CliExit.Failed, why.ErrorCode, "preview_failed", why.Message);
            }
            if (DateTime.UtcNow > deadline) return CliReply.Failure(CliExit.Busy, ErrorCode.Busy, "timeout", "The preview is not loaded yet.");
            await Task.Delay(100);
        }
    }

    [CliCommand("slice", Description = "Result of an operation on a plate (or the active plate's current result): G-code, layers, time, warnings, "
        + "files; --raw <name> prints one file of the slice folder.", Tags = ["read"])]
    [CliArg("op", "Operation id (default: the active plate's current result).")]
    [CliArg("plate", "Plate (default: the operation's only plate, or the active plate).")]
    [CliArg("raw", "Print this file of the slice folder (a name from \"files\").")]
    private static async Task<CliReply> Result(CliContext c)
    {
        MainWindow? window; int plateIndex; Guid? job;
        var plate = c.Int("plate");
        if (!plate.IsSuccess) return CliContext.Usage(plate.Message!);
        if (c.Arg("op") is { } id)
        {
            if (CliOperations.Find(id) is not { } op) return CliContext.Failed(ErrorCode.InvalidArgument, "unknown_operation", "No operation " + id + ".");
            window = c.Host.Windows.FirstOrDefault(w => w.WorkspaceSessionId == op.Session);
            if (window is null) return CliContext.Refused(ErrorCode.Cancelled, "session_closed", "The operation's session was closed.");
            if (!op.Done.IsCompleted) return CliContext.Busy("The operation is still running.");
            plateIndex = plate.Value ?? (op.Plates.Length == 1 ? op.Plates[0] : -1);
            if (plateIndex < 0) return CliContext.Usage("This operation sliced several plates; give --plate.");
            if (!op.Results.TryGetValue(plateIndex, out var r) || r.Job is null)
                return CliContext.Failed(op.Error?.ErrorCode ?? ErrorCode.InvalidArgument, "no_result", "The operation has no result on plate " + plateIndex + ".", op.ToJson());
            job = r.Job;
            var now = window.CliPlateJobs().ElementAtOrDefault(plateIndex);
            if (now != job) return CliContext.Failed(ErrorCode.Cancelled, "stale", "The result was replaced or outdated.",
                new JsonObject { ["replaced_by"] = now?.ToString() });
        }
        else
        {
            var (w, error) = c.Workspace();
            if (error is not null) return error;
            window = w!;
            plateIndex = plate.Value ?? window.CliEditor.ActivePlateIndex;
            job = window.CliPlateJobs().ElementAtOrDefault(plateIndex);
            if (job is null) return CliContext.Failed(ErrorCode.InvalidArgument, "no_result", "Plate " + plateIndex + " has no current result.");
        }
        var slice = window.CliEditor.PlateResults.ElementAtOrDefault(plateIndex)?.Slice;
        if (slice is null || slice.Preview.JobId != job) return CliContext.Failed(ErrorCode.Cancelled, "stale", "The result was replaced or outdated.");
        var folder = Path.GetDirectoryName(slice.GcodePath)!;
        if (c.Arg("raw") is { } raw)
        {
            if (raw.IndexOfAny(['/', '\\']) >= 0 || raw is "." or "..") return CliContext.Usage("--raw takes a file name from \"files\".");
            var file = Path.Combine(folder, raw);
            if (!File.Exists(file)) return CliContext.Failed(ErrorCode.InvalidArgument, "not_found", "No file " + raw + " in the slice folder.");
            if (new FileInfo(file).Length > 512 * 1024) return CliContext.Ok(new JsonObject { ["path"] = file, ["too_large"] = true });
            return CliContext.Ok(new JsonObject { ["path"] = file, ["text"] = await File.ReadAllTextAsync(file) });
        }
        var info = slice.Preview.Info;
        var files = Directory.Exists(folder) ? Directory.GetFiles(folder).Select(f => (JsonNode?)Path.GetFileName(f)).ToArray() : [];
        return CliContext.Ok(new JsonObject
        {
            ["plate"] = plateIndex,
            ["job"] = job.ToString(),
            ["gcode"] = slice.GcodePath,
            ["folder"] = folder,
            ["files"] = new JsonArray(files),
            ["layers"] = info.LayerCount,
            ["moves"] = info.MoveCount,
            ["filaments"] = info.FilamentCount,
            ["time_s"] = Math.Round(info.NormalTimeSeconds, 1),
            ["min"] = new JsonArray(info.MinX, info.MinY, info.MinZ),
            ["max"] = new JsonArray(info.MaxX, info.MaxY, info.MaxZ),
            ["producer"] = slice.Preview.Producer is { } p ? p.Engine + " " + p.Version + " " + p.Commit : null,
            ["warnings"] = new JsonArray((slice.Preview.Warnings ?? []).Select(w => (JsonNode?)new JsonObject
            {
                ["message"] = w.Message, ["level"] = w.Level, ["source"] = w.Source, ["id"] = w.EngineMessageId, ["blocks_print"] = w.BlocksPrint,
                // D-UI-029: false = debug-only (a card only in debug mode, otherwise only in the log).
                ["user_visible"] = Vela.Application.WarningAudience.IsUserVisible(w),
            }).ToArray()),
            ["conflict"] = slice.Preview.Conflict is { } conflict ? conflict.ToString() : null,
            ["tco_job"] = slice.Preview.TcoJob is not null,
            ["collisions"] = slice.Preview.Collisions is not null,
        });
    }

    [CliCommand("slice", Description = "Export the active plate's G-code to a file like \"Export G-code file\".", Tags = ["mutating"])]
    [CliArg("path", "Target .gcode file.", Positional = true, Required = true)]
    private static async Task<CliReply> Export(CliContext c)
    {
        var (window, error) = c.Workspace();
        if (error is not null) return error;
        string path;
        try { path = Path.GetFullPath(c.Arg("path")!); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return CliContext.Usage("path: " + ex.Message); }
        if (CliContext.Admit(window!) is { } refused) return refused;
        try { Directory.CreateDirectory(Path.GetDirectoryName(path)!); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return CliContext.Failed(ErrorCode.IoError, "io", ex.Message); }
        var exported = await window!.CliExportGcodeAsync(path);
        return exported.IsSuccess ? CliContext.Ok(new JsonObject { ["path"] = path, ["bytes"] = new FileInfo(path).Length }) : CliContext.Failed(exported);
    }
}
