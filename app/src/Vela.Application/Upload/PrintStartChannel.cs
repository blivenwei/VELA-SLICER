using System.Diagnostics;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Vela.Application.Device.Camera;
using Vela.Contracts;

namespace Vela.Application.Upload;

public enum PrintStartOutcome { Started, Refused, Unknown }

public sealed record PrintStartResult(PrintStartOutcome Outcome, string Detail);

/// <summary>The two printer calls of the print dialog, nothing else.</summary>
public interface IPrintStartChannel : IAsyncDisposable
{
    Task<KernelResult> SendPrePrintAsync(string script, CancellationToken ct);
    Task<PrintStartResult> StartLocalPrintAsync(JsonObject parameters, CancellationToken ct);
}

/// <summary>Write channel of the print dialog over the Moonraker websocket (the U1 registers <c>server.files.start_local_print</c>
/// for every transport except HTTP). Only <see cref="Methods"/> can be called, and the G-code script may only contain the pre-print
/// lines <see cref="PrintStartCommands.PrePrintScript"/> builds.</summary>
public sealed class PrintStartChannel : IPrintStartChannel
{
    public const string GcodeScript = "printer.gcode.script", StartLocalPrint = "server.files.start_local_print";
    public static IReadOnlyList<string> Methods { get; } = [GcodeScript, StartLocalPrint];
    public static TimeSpan ScriptTimeout { get; } = TimeSpan.FromSeconds(30);
    public static TimeSpan StartTimeout { get; } = TimeSpan.FromSeconds(60);
    private static readonly Regex AllowedLine = new(
        "^(SET_PRINT_EXTRUDER_MAP CONFIG_EXTRUDER=([0-9]|[12][0-9]|3[01]) MAP_EXTRUDER=[0-3]"
        + "|SET_PRINT_USED_EXTRUDERS EXTRUDERS=[0-3](,[0-3]){0,3}"
        + "|SET_PRINT_PREFERENCES AUTO_REPLENISH_FILAMENT=0"
        + "|SET_PRINT_PREFERENCE KEY=(bed_level|flow_calibrate|time_lapse_camera) VALUE=[01])$", RegexOptions.CultureInvariant);
    private readonly MoonrakerRpcClient rpc;
    private readonly TimeSpan scriptTimeout, startTimeout;

    public PrintStartChannel(PrinterAddress printer, Func<ClientWebSocket>? factory = null, TimeSpan? scriptTimeout = null, TimeSpan? startTimeout = null)
    {
        this.scriptTimeout = scriptTimeout ?? ScriptTimeout; this.startTimeout = startTimeout ?? StartTimeout;
        rpc = new MoonrakerRpcClient(printer, this.scriptTimeout, factory, Methods) { Log = line => Trace.WriteLine("print start rpc " + line) };
    }

    public static bool IsAllowedScript(string script) =>
        !string.IsNullOrEmpty(script) && script.Length < 4096 && script.Split('\n').All(line => AllowedLine.IsMatch(line));

    public async Task<KernelResult> SendPrePrintAsync(string script, CancellationToken ct)
    {
        if (!IsAllowedScript(script)) return new(ErrorCode.InvalidArgument, "Only the pre-print configuration lines can be sent.");
        try
        {
            await rpc.CallAsync(GcodeScript, new JsonObject { ["script"] = script }, scriptTimeout, ct).ConfigureAwait(false);
            return new(ErrorCode.Success);
        }
        catch (MoonrakerRpcException ex) { return new(ErrorCode.IoError, ex.Message); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return new(ErrorCode.Cancelled); }
        catch (Exception ex) when (ex is TimeoutException or IOException or WebSocketException or InvalidOperationException) { return new(ErrorCode.IoError, ex.Message); }
    }

    public async Task<PrintStartResult> StartLocalPrintAsync(JsonObject parameters, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        JsonElement result;
        try { result = await rpc.CallAsync(StartLocalPrint, parameters, startTimeout, ct).ConfigureAwait(false); }
        catch (MoonrakerRpcException ex) { return new(PrintStartOutcome.Refused, ex.Message); }
        catch (Exception ex) when (ex is TimeoutException or IOException or WebSocketException or OperationCanceledException)
        { return new(PrintStartOutcome.Unknown, ex.Message); }
        if (result.ValueKind == JsonValueKind.Object && result.TryGetProperty("state", out var state) && state.ValueKind == JsonValueKind.String)
        {
            var message = result.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() ?? "" : "";
            return state.GetString() == "success" ? new(PrintStartOutcome.Started, message) : new(PrintStartOutcome.Refused, message.Length > 0 ? message : state.GetString()!);
        }
        return new(PrintStartOutcome.Unknown, "unexpected answer: " + (result.ValueKind == JsonValueKind.Undefined ? "(none)" : result.GetRawText()));
    }

    public ValueTask DisposeAsync() => rpc.DisposeAsync();
}

public enum PrintSendStage { Configuring, Uploading, Starting, Started, Failed, Cancelled, Unknown }

public sealed record PrintSendProgress(PrintSendStage Stage, double Fraction);

public sealed record PrintSendResult(PrintSendStage Stage, string Detail, string? RemoteFileName = null, Tco.TcoUploadVerdict? Blocked = null,
    PrintSendBlock RefusedBy = PrintSendBlock.None);

/// <summary>One explicit 发送 of the print dialog: pre-print configuration, upload (through the safe-output gate of
/// <see cref="PrinterUploadService"/>), start (start_local_print). The gate check runs before the first request and again
/// immediately before the start; a cancel before the start request never starts. Nothing falls back to another start method or
/// retries the start.</summary>
public sealed class PrintSendRunner(PrinterUploadService uploads, Func<PrinterAddress, IPrintStartChannel> channels)
{
    /// <summary>Where the start options of a send are recorded right before the start request (the time estimate needs to know
    /// whether flow calibration runs and for how many heads). Null = not recorded.</summary>
    public Device.PrintTimeTableStore? StartRecords { get; init; }
    /// <summary>Where the start filament record of a print with flow calibration goes; null: not recorded.</summary>
    public Device.FlowStartStore? FlowStarts { get; init; }
    public Device.GcodeFilamentSettings? FilamentSettings { get; init; }
    /// <summary>Called once the send may go ahead, right before the first request to the printer.</summary>
    public Action? BeforeConfiguring { get; init; }
    /// <summary>Keeps the refill the user chose for the print (the file name on the printer, the mapping, the choices) right before the
    /// start request; null: not kept.</summary>
    public Action<string, IReadOnlyList<FilamentHead>, PrintPreferences>? KeepRefill { get; init; }
    public Func<DateTimeOffset> Clock { get; init; } = () => DateTimeOffset.UtcNow;

    public async Task<PrintSendResult> RunAsync(PrinterAddress address, NamedUploadSource source, IReadOnlyList<FilamentHead> map,
        PrintPreferences preferences, Func<PrintSendCheck> check, IProgress<PrintSendProgress>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(address); ArgumentNullException.ThrowIfNull(source); ArgumentNullException.ThrowIfNull(check);
        void Report(PrintSendStage stage, double fraction) { try { progress?.Report(new(stage, fraction)); } catch (InvalidOperationException) { } }
        var first = check();
        if (!first.CanSend) return new(PrintSendStage.Failed, first.Detail, RefusedBy: first.Block);
        if (map.Count == 0) return new(PrintSendStage.Failed, "no filament mapping", RefusedBy: PrintSendBlock.Unmapped);
        await using var channel = channels(address);
        Report(PrintSendStage.Configuring, 0);
        BeforeConfiguring?.Invoke();
        var configured = await channel.SendPrePrintAsync(PrintStartCommands.PrePrintScript(map, preferences), ct).ConfigureAwait(false);
        if (ct.IsCancellationRequested) return new(PrintSendStage.Cancelled, "cancelled");
        if (!configured.IsSuccess) return new(PrintSendStage.Failed, "pre-print configuration: " + (configured.Message ?? configured.ErrorCode.ToString()));

        Report(PrintSendStage.Uploading, 0);
        var queued = await uploads.EnqueueAsync(address, source, new Progress(f => Report(PrintSendStage.Uploading, f)), CancellationToken.None).ConfigureAwait(false);
        if (!queued.IsSuccess) return new(PrintSendStage.Failed, "upload: " + (queued.Message ?? queued.ErrorCode.ToString()), source.RemoteFileName);
        var settled = await uploads.WaitSettledAsync(queued.Value, ct).ConfigureAwait(false);
        if (settled.ErrorCode == ErrorCode.Cancelled)
        {
            uploads.Cancel(queued.Value);
            await uploads.WaitSettledAsync(queued.Value, CancellationToken.None).ConfigureAwait(false);
            return new(PrintSendStage.Cancelled, "cancelled", source.RemoteFileName);
        }
        var view = settled.Value!;
        if (view.BlockedVerdict is { Allowed: false } blocked)
            return new(PrintSendStage.Failed, "the safety check blocked the upload", view.RemoteFileName, blocked, PrintSendBlock.VerdictBlocked);
        if (view.State == UploadJobState.Cancelled) return new(PrintSendStage.Cancelled, "cancelled", view.RemoteFileName);
        if (view.State != UploadJobState.Uploaded) return new(PrintSendStage.Failed, "upload: " + (view.Reason ?? view.State.ToString()), view.RemoteFileName);
        // After an uncertain delivery a print start needs the user (UnknownDeliveryReconciler).
        if (view.UnknownDeliveryObserved) return new(PrintSendStage.Failed, "the upload was uncertain; start the file on the printer after checking it", view.RemoteFileName);
        if (ct.IsCancellationRequested) return new(PrintSendStage.Cancelled, "cancelled after the upload; the file is on the printer", view.RemoteFileName);
        Report(PrintSendStage.Uploading, 1);

        var again = check();
        if (!again.CanSend) return new(PrintSendStage.Failed, "not started: " + again.Detail, view.RemoteFileName, RefusedBy: again.Block);
        Report(PrintSendStage.Starting, 1);
        if (StartRecords is { } records)
        {
            int[] heads = [.. map.Select(m => m.Head).Distinct().Order()];
            var saved = records.SaveStart(new(Device.PrintTimeTableStore.JobKeyOf(source.SliceJobId), preferences.FlowCalibrate, preferences.BedLevel,
                [.. preferences.FlowCalibrate ? preferences.CalibratedHeads(heads) : heads], Clock()));
            if (!saved.IsSuccess) Trace.WriteLine(saved.ErrorCode + ": print start record " + view.RemoteFileName + " -> " + saved.Message);
        }
        var flowStartKey = (string?)null;
        if (preferences.FlowCalibrate && FlowStarts is { } flowStarts)
        {
            flowStartKey = Device.PrintTimeTableStore.JobKeyOf(source.SliceJobId);
            // An earlier send of the same file to this printer must not stand for this one: without a new record, none.
            var saved = FilamentSettings is { } filaments
                ? flowStarts.Save(Device.FlowStartRecord.Create(flowStartKey, view.RemoteFileName, Clock(), map.Select(m => (m.Filament, m.Head)), filaments, address.PrinterKey))
                : new KernelResult(ErrorCode.Unsupported, "no filament settings");
            if (!saved.IsSuccess)
            {
                flowStarts.Remove(flowStartKey, address.PrinterKey);
                Trace.WriteLine(saved.ErrorCode + ": start filament record " + view.RemoteFileName + " -> " + saved.Message);
            }
        }
        KeepRefill?.Invoke(view.RemoteFileName, map, preferences);
        var started = await channel.StartLocalPrintAsync(PrintStartCommands.StartLocalPrintParams(view.RemoteFileName, preferences, map), CancellationToken.None).ConfigureAwait(false);
        var stage = started.Outcome switch { PrintStartOutcome.Started => PrintSendStage.Started, PrintStartOutcome.Refused => PrintSendStage.Failed, _ => PrintSendStage.Unknown };
        if (started.Outcome == PrintStartOutcome.Refused && flowStartKey is not null) FlowStarts?.Remove(flowStartKey, address.PrinterKey);
        Report(stage, 1);
        Trace.WriteLine((stage == PrintSendStage.Started ? "" : ErrorCode.IoError + ": ") + "print start " + view.RemoteFileName + " -> " + started.Outcome + " " + started.Detail);
        return new(stage, started.Detail, view.RemoteFileName);
    }

    private sealed class Progress(Action<double> report) : IProgress<double> { public void Report(double value) => report(value); }
}
