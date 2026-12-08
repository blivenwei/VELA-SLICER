using System.Text.Json;
using Vela.Application.Tco.Safety;
using Vela.Application.Upload;
using Vela.Contracts;

namespace Vela.Application.Device;

public enum DeviceConnectionState { Connecting, Connected, Reconnecting, Stopped }

/// <summary>What the device tab renders. <see cref="Status"/> keeps the last good poll while reconnecting
/// (<see cref="IsStale"/>), so the page does not go blank on a short dropout.</summary>
public sealed record DeviceSnapshot(PrinterAddress Address, DeviceConnectionState Connection, bool EverConnected, int FailedAttempts,
    ErrorCode LastErrorCode, string? LastError, TimeSpan? NextRetryIn, PrinterStatusSnapshot? Status, LiveRemainingTime Remaining,
    DateTimeOffset? LastUpdate, string? MoonrakerVersion, Vela.Application.Tco.Switches.TcoToolchangeSpeeds? MachineSpeeds = null)
{
    public bool IsStale => Connection != DeviceConnectionState.Connected;
    public DeviceInfo Info { get; init; } = DeviceInfo.Empty;
    public PrinterLimits? Limits { get; init; }
    public StartSequenceModel StartSequence { get; init; } = StartSequenceModel.Default;
    /// <summary>The [printer] motion limits from configfile.settings for the U1 time model (null until read).</summary>
    public Vela.Application.Tco.Switches.TcoMotionLimits? MachineMotion { get; init; }
}

public sealed class PrinterMonitorOptions
{
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(3);
    public IReadOnlyList<TimeSpan> ReconnectDelays { get; init; } =
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)];
    public PrintTimeTableStore? TimeTables { get; init; }
    public PrintSessionRecorder? Recorder { get; init; }
    /// <summary>Records flow calibration results seen in the polled state; null: none.</summary>
    public FlowCalibrationWatcher? FlowCalibration { get; init; }
    public double MinimumCorrectionModelSeconds { get; init; } = 300;
    public Func<HttpMessageHandler>? NetworkHandler { get; init; }
    public Func<DateTimeOffset> Clock { get; init; } = () => DateTimeOffset.UtcNow;
    public bool ReadDetails { get; init; } = true;
    public TimeSpan MessagesInterval { get; init; } = TimeSpan.FromSeconds(4);
    public TimeSpan FilesInterval { get; init; } = TimeSpan.FromSeconds(30);
}

/// <summary>Polls one printer through the read-only client (server info, printer info, configfile settings and the webcam list
/// once per connection, then /printer/objects/query every poll; the file list, console and the current file's metadata/thumbnail
/// now and then). Never sends anything else: there is no code path here that could start, pause or heat. Connection loss is
/// retried forever with backoff until stopped.</summary>
public sealed class PrinterMonitor : Agents.IPrinterMonitor
{
    private readonly PrinterMonitorOptions options;
    private readonly MoonrakerReadOnlyClient client;
    private readonly LiveRemainingTimeTracker tracker;
    private readonly CancellationTokenSource stop = new();
    private readonly object sync = new();
    private Task? loop;
    private TaskCompletionSource? presentationResume;
    private DeviceSnapshot current;
    private JsonElement? serverInfo, printerInfo;
    private TimeSpan interval;
    private DeviceInfo info = DeviceInfo.Empty;
    private PrinterLimits? limits;
    private DateTimeOffset nextMessages, nextFiles;
    private string? metadataFor;

    public PrinterAddress Address { get; }
    public event Action<DeviceSnapshot>? Changed;
    public DeviceSnapshot Current { get { lock (sync) return current; } }
    public TimeSpan PollInterval { get { lock (sync) return interval; } set { lock (sync) interval = value; } }
    public LiveRemainingTimeTracker Tracker => tracker;

    public PrinterMonitor(PrinterAddress address, PrinterMonitorOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(address);
        Address = address;
        this.options = options ?? new();
        interval = this.options.PollInterval;
        var keys = new Dictionary<string, string>(StringComparer.Ordinal);
        if (address.ApiKey is { } key) keys[address.BaseUri.GetLeftPart(UriPartial.Authority).ToLowerInvariant()] = key;
        var network = new MoonrakerApiKeyHandler(keys)
        {
            InnerHandler = this.options.NetworkHandler?.Invoke()
                ?? new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = this.options.RequestTimeout }
        };
        client = new MoonrakerReadOnlyClient(address.BaseUri, this.options.RequestTimeout, network);
        tracker = new LiveRemainingTimeTracker(this.options.TimeTables, this.options.Clock) { MinimumCorrectionModelSeconds = this.options.MinimumCorrectionModelSeconds };
        if (this.options.Recorder is { } recorder) tracker.SampleRecorded += recorder.Sample;
        current = new(address, DeviceConnectionState.Connecting, false, 0, ErrorCode.Success, null, null, null, LiveRemainingTime.None, null, null);
    }

    public void Start()
    {
        lock (sync) loop ??= Task.Run(() => RunAsync(stop.Token));
    }

    /// <summary>Stops new read-only monitoring cycles without cancelling device commands or remote printing.</summary>
    public void Pause() { lock (sync) presentationResume ??= new(TaskCreationOptions.RunContinuationsAsynchronously); }
    public void Resume()
    {
        TaskCompletionSource? resume;
        lock (sync) { resume = presentationResume; presentationResume = null; }
        resume?.TrySetResult();
    }

    private async Task RunAsync(CancellationToken ct)
    {
        int failures = 0;
        bool needInfo = true, ever = false, needStartSequence = true, wasActive = false;
        string? version = null;
        Vela.Application.Tco.Switches.TcoToolchangeSpeeds? speeds = null;
        Vela.Application.Tco.Switches.TcoMotionLimits? motion = null;
        while (!ct.IsCancellationRequested)
        {
            TimeSpan wait;
            try
            {
                Task? paused;
                lock (sync) paused = presentationResume?.Task;
                if (paused is not null) await paused.WaitAsync(ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (needInfo)
                {
                    serverInfo = await client.GetServerInfoAsync(ct).ConfigureAwait(false);
                    printerInfo = await client.GetPrinterInfoAsync(ct).ConfigureAwait(false);
                    version = serverInfo is { ValueKind: JsonValueKind.Object } s && s.TryGetProperty("moonraker_version", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                    (speeds, limits, motion) = await ReadConfigAsync(ct).ConfigureAwait(false);
                    info = info with
                    {
                        Hostname = Text(printerInfo, "hostname"), SoftwareVersion = Text(printerInfo, "software_version"), MoonrakerVersion = version,
                        KlippyState = Text(serverInfo, "klippy_state"),
                    };
                    if (options.ReadDetails)
                    {
                        info = info with { Webcams = await DetailValue(c => client.ListWebcamsAsync(c), DeviceInfo.ParseWebcams, ct).ConfigureAwait(false) ?? info.Webcams };
                        nextFiles = nextMessages = default;
                    }
                    needInfo = false;
                }
                if (needStartSequence)
                {
                    // Start-sequence lengths from the printer's own history; on connect and after each job.
                    needStartSequence = false;
                    try
                    {
                        var history = await client.GetJobHistoryAsync(20, ct).ConfigureAwait(false);
                        var commands = await ReadStartCommandsAsync(ct).ConfigureAwait(false);
                        tracker.StartSequence = StartSequenceModel.Learn(history, job => HistoryStartFlags(commands, job));
                    }
                    catch (Exception ex) when (ex is HttpRequestException or TimeoutException or IOException or JsonException) { }
                }
                var result = await client.QueryObjectsAsync(PrinterStatusSnapshot.Query, ct).ConfigureAwait(false);
                var status = PrinterStatusSnapshot.Parse(result);
                if (options.FlowCalibration is { } flow)
                {
                    // A recorder: whatever goes wrong in it is logged and never stops monitoring.
                    try
                    {
                        await flow.ObserveAsync(status, Text(printerInfo, "hostname") ?? Address.BaseUri.Host,
                            async c => DeviceInfo.ParseGcodeStore(await client.GetGcodeStoreAsync(1000, c).ConfigureAwait(false)), ct, Address.PrinterKey).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                    { Diagnostics.AppLog.Warning("flowcal", "flow calibration not followed: " + ex.GetType().Name + ": " + ex.Message); }
                }
                if (wasActive && !status.IsJobActive) needStartSequence = true;
                wasActive = status.IsJobActive;
                var remaining = tracker.Update(status, info.Metadata is { } meta && meta.Filename == status.Filename ? meta.EstimatedSeconds : null);
                options.Recorder?.Observe(status, remaining, tracker.Record, serverInfo, printerInfo);
                failures = 0; ever = true;
                if (options.ReadDetails) await ReadDetailsAsync(status, ct).ConfigureAwait(false);
                Publish(new(Address, DeviceConnectionState.Connected, true, 0, ErrorCode.Success, null, null, status, remaining, options.Clock(), version, speeds)
                { Info = info, Limits = limits, StartSequence = tracker.StartSequence, MachineMotion = motion });
                wait = PollInterval;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) when (ex is HttpRequestException or TimeoutException or IOException or JsonException or OperationCanceledException
                or MoonrakerForbiddenRequestException or InvalidOperationException)
            {
                failures++; needInfo = true;
                var code = ex switch
                {
                    JsonException => ErrorCode.ProtocolMismatch,
                    InvalidOperationException => ErrorCode.InternalError, // includes a (never expected) whitelist refusal
                    _ => ErrorCode.IoError,
                };
                var delays = options.ReconnectDelays;
                wait = delays.Count == 0 ? TimeSpan.FromSeconds(5) : delays[Math.Min(failures - 1, delays.Count - 1)];
                options.Recorder?.Gap(ex.GetType().Name + ": " + ex.Message);
                options.FlowCalibration?.Reset();
                var last = Current;
                Publish(last with
                {
                    Connection = ever ? DeviceConnectionState.Reconnecting : DeviceConnectionState.Connecting, EverConnected = ever,
                    FailedAttempts = failures, LastErrorCode = code, LastError = ex.Message, NextRetryIn = wait,
                });
            }
            try { await Task.Delay(wait, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>The tool change speeds that pick the factory table and the heater / velocity limits of the command gate, and the
    /// motion limits of the U1 time model, read once per connection from configfile.settings. A printer that does not answer or
    /// lacks a value gives null; monitoring goes on either way.</summary>
    private async Task<(Vela.Application.Tco.Switches.TcoToolchangeSpeeds?, PrinterLimits?, Vela.Application.Tco.Switches.TcoMotionLimits?)> ReadConfigAsync(CancellationToken ct)
    {
        try
        {
            var query = new Dictionary<string, IReadOnlyList<string>?>(StringComparer.Ordinal) { [MoonrakerReadOnlyPolicy.ConfigFile] = ["settings"] };
            var result = await client.QueryObjectsAsync(query, ct).ConfigureAwait(false);
            return (Vela.Application.Tco.Switches.TcoToolchangeSpeeds.FromConfigfile(result), PrinterLimits.FromConfigfile(result),
                Vela.Application.Tco.Switches.TcoMotionLimits.FromConfigfile(result));
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or IOException or JsonException) { return (null, null, null); }
    }

    private async Task<IReadOnlyList<ConsoleStartCommand>> ReadStartCommandsAsync(CancellationToken ct)
    {
        try { return ConsoleStartCommands.Parse(DeviceInfo.ParseGcodeStore(await client.GetGcodeStoreAsync(1000, ct).ConfigureAwait(false))); }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or IOException or JsonException) { return []; }
    }

    /// <summary>A history job's start options: its start request in the printer console, else this app's send record of the file;
    /// null (assumed off) without either.</summary>
    private PrintStartFlags? HistoryStartFlags(IReadOnlyList<ConsoleStartCommand> commands, HistoryJobStart job) =>
        ConsoleStartCommands.Match(commands, job)?.Flags
        ?? (options.TimeTables?.LoadStart(PrintTimeTableStore.JobKeyOf(job.Filename)) is { IsSuccess: true, Value: { } sent } ? sent.Flags : null);

    /// <summary>File list and console now and then; metadata + thumbnail once per file name. Failures keep the
    /// previous value (or null) and never count as a connection failure.</summary>
    private async Task ReadDetailsAsync(PrinterStatusSnapshot status, CancellationToken ct)
    {
        var now = options.Clock();
        if (now >= nextMessages)
        {
            nextMessages = now + options.MessagesInterval;
            info = info with { Messages = await DetailValue(c => client.GetGcodeStoreAsync(100, c), DeviceInfo.ParseGcodeStore, ct).ConfigureAwait(false) ?? info.Messages };
        }
        if (now >= nextFiles)
        {
            nextFiles = now + options.FilesInterval;
            info = info with { Files = await DetailValue(c => client.ListGcodeFilesAsync(c), DeviceInfo.ParseFiles, ct).ConfigureAwait(false) ?? info.Files };
        }
        if (status.Filename is { } file && file != metadataFor && MoonrakerReadOnlyPolicy.DecodeFileName(MoonrakerReadOnlyPolicy.EncodeFileName(file)) is not null)
        {
            metadataFor = file;
            GcodeFileMetadata? metadata = null;
            try { metadata = DeviceInfo.ParseMetadata(file, await client.GetFileMetadataAsync(file, ct).ConfigureAwait(false)); }
            catch (Exception ex) when (ex is HttpRequestException or TimeoutException or IOException or JsonException) { }
            DeviceThumbnail? thumbnail = null;
            if (metadata is not null && DeviceInfo.PickThumbnail(metadata) is { } path && MoonrakerReadOnlyPolicy.IsThumbnailPath(MoonrakerReadOnlyPolicy.EncodeFileName(path)))
            {
                try
                {
                    var bytes = await client.DownloadThumbnailAsync(path, ct).ConfigureAwait(false);
                    var size = metadata.Thumbnails.FirstOrDefault(t => path.EndsWith(t.RelativePath, StringComparison.Ordinal));
                    thumbnail = new(file, bytes, size.Width, size.Height);
                }
                catch (Exception ex) when (ex is HttpRequestException or TimeoutException or IOException) { }
            }
            info = info with { Metadata = metadata, Thumbnail = thumbnail };
        }
    }

    private static async Task<T?> DetailValue<T>(Func<CancellationToken, Task<JsonElement>> read, Func<JsonElement, T> parse, CancellationToken ct) where T : struct
    {
        try { return parse(await read(ct).ConfigureAwait(false)); }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or IOException or JsonException) { return null; }
    }

    private static string? Text(JsonElement? parent, string name) =>
        parent is { ValueKind: JsonValueKind.Object } p && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private void Publish(DeviceSnapshot snapshot)
    {
        lock (sync) current = snapshot;
        try { Changed?.Invoke(snapshot); }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { }
    }

    public async Task StopAsync()
    {
        Task? running;
        lock (sync) running = loop;
        if (!stop.IsCancellationRequested) await stop.CancelAsync().ConfigureAwait(false);
        if (running is not null) try { await running.ConfigureAwait(false); } catch (OperationCanceledException) { }
        options.Recorder?.End();
        lock (sync) current = current with { Connection = DeviceConnectionState.Stopped, NextRetryIn = null };
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        if (options.Recorder is { } recorder) tracker.SampleRecorded -= recorder.Sample;
        client.Dispose();
        stop.Dispose();
    }
}
