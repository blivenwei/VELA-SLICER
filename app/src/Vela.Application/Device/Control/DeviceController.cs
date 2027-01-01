using System.Diagnostics;
using Vela.Application.Upload;
using Vela.Contracts;

namespace Vela.Application.Device.Control;

public enum DeviceCommandOutcome { Refused, Sent, Failed }

public sealed record DeviceCommandRecord(DateTimeOffset Time, DeviceCommand Command, DeviceCommandOutcome Outcome, GateRefusal Refusal, string Detail, string? Script)
{
    /// <summary>The printer got the command but did not answer in time. Pausing and resuming take it longer than a request waits: its
    /// status then says what became of it.</summary>
    public bool NoAnswer { get; init; }
    /// <summary>What the printer says in the end, for a command whose answer is waited for beyond that time.</summary>
    public Task<LateAnswer>? Later { get; init; }
}

/// <summary>The answer to a long script. <see cref="Known"/> false: the connection broke before it came. <see cref="Error"/>: why the
/// script ended early.</summary>
public sealed record LateAnswer(bool Known, string? Error);

public sealed class DeviceControllerOptions
{
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(10);
    public Func<DateTimeOffset> Clock { get; init; } = () => DateTimeOffset.UtcNow;
    /// <summary>Test hook: the network handler (default SocketsHttpHandler without redirects or cookies).</summary>
    public Func<HttpMessageHandler>? NetworkHandler { get; init; }
    /// <summary>Test hook: the websocket JSON-RPC client (printer.control.led, printer.control.print_speed).</summary>
    public Func<PrinterAddress, Camera.MoonrakerRpcClient>? RpcFactory { get; init; }
}

/// <summary>Sends device page commands, each re-checked by <see cref="DeviceCommandGate"/> against the newest status immediately
/// before sending, one at a time, and logged. The only code path that can pause, stop, heat, move or extrude.</summary>
public sealed class DeviceController : Agents.IDeviceCommandController
{
    public const int MaximumLog = 200;
    private readonly DeviceControllerOptions options;
    private readonly Func<DeviceSnapshot?> snapshot;
    private readonly MoonrakerControlClient client;
    private readonly Camera.MoonrakerRpcClient rpc;
    private readonly SemaphoreSlim sending = new(1, 1);
    private readonly object sync = new();
    private readonly List<DeviceCommandRecord> log = [];

    public PrinterAddress Address { get; }
    public event Action<DeviceCommandRecord>? Logged;
    public IReadOnlyList<DeviceCommandRecord> Log { get { lock (sync) return log.ToArray(); } }
    public bool IsSending => sending.CurrentCount == 0;

    public DeviceController(PrinterAddress address, Func<DeviceSnapshot?> snapshot, DeviceControllerOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(address); ArgumentNullException.ThrowIfNull(snapshot);
        Address = address;
        this.snapshot = snapshot;
        this.options = options ?? new();
        client = new MoonrakerControlClient(address, this.options.RequestTimeout, this.options.NetworkHandler?.Invoke());
        rpc = this.options.RpcFactory?.Invoke(address) ?? new Camera.MoonrakerRpcClient(address, this.options.RequestTimeout);
    }

    /// <summary>Parts sent to be skipped in the print of <see cref="skipFile"/> and not refused by the printer: a command without an
    /// answer can wait in its queue. <see cref="skipTime"/>: the print's time then; less than that is a new print of the file.</summary>
    private readonly HashSet<string> skipsSent = new(StringComparer.Ordinal);
    private string? skipFile;
    private double skipTime;

    public GateDecision Check(DeviceCommand command)
    {
        var current = snapshot();
        var decision = DeviceCommandGate.Evaluate(command, current, options.Clock(), Address);
        if (command.Kind != DeviceCommandKind.SkipParts || !decision.Allowed || current?.Status is not { } status) return decision;
        // together with the parts on the way one part must stay too
        lock (sync)
            return skipFile == command.Target && status.TotalDuration.GetValueOrDefault() >= skipTime
                && status.Parts.All(p => p.Skipped || skipsSent.Contains(p.Name) || command.Parts.Contains(p.Name))
                ? GateDecision.Refuse(GateRefusal.SkipUnconfirmed, "with the unconfirmed parts no part would be left") : decision;
    }

    private void NoteSkips(DeviceCommand command, bool refused)
    {
        if (command.Kind != DeviceCommandKind.SkipParts) return;
        var time = snapshot()?.Status?.TotalDuration ?? 0;
        lock (sync)
        {
            if (skipFile != command.Target || time < skipTime) skipsSent.Clear();
            skipFile = command.Target; skipTime = time;
            if (refused) skipsSent.ExceptWith(command.Parts); else skipsSent.UnionWith(command.Parts);
        }
    }

    public async Task<DeviceCommandRecord> ExecuteAsync(DeviceCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (!await sending.WaitAsync(0, ct).ConfigureAwait(false))
            return Record(command, DeviceCommandOutcome.Refused, GateRefusal.Busy, "another command is being sent", null);
        try
        {
            var decision = Check(command);
            if (!decision.Allowed || decision.Request is not { } request) return Record(command, DeviceCommandOutcome.Refused, decision.Refusal, decision.Reason, null);
            try
            {
                if (request.IsRpc)
                {
                    try
                    {
                        var result = await rpc.CallAsync(request.Script!, (System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse(request.RpcParams ?? "{}")!, ct).ConfigureAwait(false);
                        // Klipper's control/* endpoints answer {"state": "error", "message": …} instead of a JSON-RPC error.
                        if (result.ValueKind == System.Text.Json.JsonValueKind.Object && result.TryGetProperty("state", out var state) && state.ValueKind == System.Text.Json.JsonValueKind.String
                            && state.GetString() is { } s && s != "success")
                            throw new IOException(result.TryGetProperty("message", out var m) ? m.ToString() : s);
                        return Record(command, DeviceCommandOutcome.Sent, GateRefusal.None, "sent", request.Script + " " + request.RpcParams);
                    }
                    catch (Exception ex) when (request.FallbackScript is { } fallback && !ct.IsCancellationRequested
                        && ex is TimeoutException or IOException or TaskCanceledException)
                    {
                        // Older firmware without the method, an error answer or no answer: the same setting as G-code, re-checked first.
                        var again = Check(command);
                        if (!again.Allowed) return Record(command, DeviceCommandOutcome.Refused, again.Refusal, again.Reason, null);
                        Trace.WriteLine("device command " + command + ": " + request.Script + " failed (" + ex.Message + "), sending " + fallback);
                        await client.PostAsync(new DeviceRequest(DeviceRequest.ScriptPath, fallback), ct).ConfigureAwait(false);
                        return Record(command, DeviceCommandOutcome.Sent, GateRefusal.None, "sent as G-code (" + ex.Message + ")", fallback);
                    }
                }
                NoteSkips(command, refused: false);
                if (command.WaitsForAnswer)
                {
                    if (await client.PostLongAsync(request, ct).ConfigureAwait(false) is { } later)
                        return Record(command, DeviceCommandOutcome.Failed, GateRefusal.None, "The printer is still at it.", request.Script ?? request.Path, noAnswer: true) with { Later = later };
                }
                else await client.PostAsync(request, ct).ConfigureAwait(false);
                return Record(command, DeviceCommandOutcome.Sent, GateRefusal.None, "sent", request.Script ?? request.Path);
            }
            catch (Exception ex) when (ex is HttpRequestException or TimeoutException or IOException or TaskCanceledException)
            {
                if (ex is HttpRequestException { StatusCode: not null }) NoteSkips(command, refused: true);
                return Record(command, DeviceCommandOutcome.Failed, GateRefusal.None, ex.Message, request.FallbackScript ?? request.Script ?? request.Path, ex is TimeoutException);
            }
        }
        finally { sending.Release(); }
    }

    private DeviceCommandRecord Record(DeviceCommand command, DeviceCommandOutcome outcome, GateRefusal refusal, string detail, string? script, bool noAnswer = false)
    {
        var record = new DeviceCommandRecord(options.Clock(), command, outcome, refusal, detail, script) { NoAnswer = noAnswer };
        lock (sync) { log.Add(record); if (log.Count > MaximumLog) log.RemoveAt(0); }
        Trace.WriteLine((outcome == DeviceCommandOutcome.Failed ? ErrorCode.IoError + ": " : "") + "device command " + command + " -> " + outcome
            + (refusal != GateRefusal.None ? " (" + refusal + ": " + detail + ")" : outcome == DeviceCommandOutcome.Failed ? " (" + detail + ")" : "") + (script is null ? "" : " [" + script.Replace('\n', ';') + "]"));
        try { Logged?.Invoke(record); }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { }
        return record;
    }

    public void Dispose() { client.Dispose(); _ = rpc.DisposeAsync().AsTask(); sending.Dispose(); }
}

/// <summary>Write channel of the device page, separate from the read-only client: POST of exactly
/// /printer/print/pause|resume|cancel (no query) or /printer/gcode/script?script=… on the printer address; nothing
/// else can leave (guard handler), no redirects, no cookies. Only <see cref="DeviceController"/> creates it.</summary>
internal sealed class MoonrakerControlClient : IDisposable
{
    private readonly HttpClient http;
    private readonly Uri baseAddress;
    private readonly TimeSpan timeout;

    public MoonrakerControlClient(PrinterAddress address, TimeSpan timeout, HttpMessageHandler? inner)
    {
        baseAddress = address.BaseUri;
        this.timeout = timeout;
        var keys = new Dictionary<string, string>(StringComparer.Ordinal);
        if (address.ApiKey is { } key) keys[baseAddress.GetLeftPart(UriPartial.Authority).ToLowerInvariant()] = key;
        var network = new MoonrakerApiKeyHandler(keys)
        {
            InnerHandler = inner ?? new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(5) },
        };
        http = new HttpClient(new ControlGuardHandler(baseAddress, network), disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = 1024 * 1024 };
    }

    /// <summary>How long a script may take, and how long its first answer (a refusal) is waited for: other commands wait as long.</summary>
    public static readonly TimeSpan LongestScript = TimeSpan.FromMinutes(15), FirstAnswer = TimeSpan.FromSeconds(3);

    public Task PostAsync(DeviceRequest request, CancellationToken ct) => PostAsync(request, timeout, ct);

    /// <summary>For a script that takes the printer longer than a request waits: null when it was done in time (a refusal is thrown as
    /// always), else the answer to come. A broken connection is no refusal: the printer goes on with a script whether someone waits for
    /// it or not.</summary>
    public async Task<Task<LateAnswer>?> PostLongAsync(DeviceRequest request, CancellationToken ct)
    {
        var answer = PostAsync(request, LongestScript, CancellationToken.None);
        var later = Later(answer);
        await Task.WhenAny(answer, Task.Delay(timeout < FirstAnswer ? timeout : FirstAnswer, ct)).ConfigureAwait(false);
        if (answer.IsCompletedSuccessfully) return null;
        if (answer.IsFaulted && answer.Exception.InnerException is HttpRequestException { StatusCode: not null }) await answer.ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return later;

        static async Task<LateAnswer> Later(Task answer)
        {
            try { await answer.ConfigureAwait(false); return new(true, null); }
            catch (HttpRequestException ex) when (ex.StatusCode is not null) { return new(true, ex.Message); }
            catch (Exception ex) when (ex is HttpRequestException or TimeoutException or IOException or OperationCanceledException or ObjectDisposedException) { return new(false, null); }
        }
    }

    private async Task PostAsync(DeviceRequest request, TimeSpan timeout, CancellationToken ct)
    {
        var path = request.Path == DeviceRequest.ScriptPath
            ? DeviceRequest.ScriptPath + "?script=" + Uri.EscapeDataString(request.Script ?? throw new ArgumentException("A script request needs G-code."))
            : request.Path;
        using var message = new HttpRequestMessage(HttpMethod.Post, new Uri(baseAddress, path));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            using var response = await http.SendAsync(message, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                throw new HttpRequestException("Moonraker answered " + (int)response.StatusCode + ": " + Reason(body), null, response.StatusCode);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException("The printer did not answer within " + timeout.TotalSeconds + " s."); }
    }

    /// <summary>What the printer said, without the envelope and the trace that come with it.</summary>
    internal static string Reason(string body)
    {
        try
        {
            using var json = System.Text.Json.JsonDocument.Parse(body);
            if (json.RootElement.TryGetProperty("error", out var error) && error.TryGetProperty("message", out var message) && message.GetString() is { Length: > 0 } text) body = text;
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException) { }
        return body.Length > 300 ? body[..300] : body;
    }

    public void Dispose() => http.Dispose();
}

internal sealed class ControlGuardHandler(Uri baseAddress, HttpMessageHandler inner) : DelegatingHandler(inner)
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri;
        bool ok = request.Method == HttpMethod.Post && request.Content is null && uri is { IsAbsoluteUri: true, UserInfo.Length: 0, Fragment.Length: 0 }
            && Uri.Compare(uri, baseAddress, UriComponents.SchemeAndServer, UriFormat.UriEscaped, StringComparison.OrdinalIgnoreCase) == 0
            && (uri.AbsolutePath is DeviceRequest.PausePath or DeviceRequest.ResumePath or DeviceRequest.CancelPath && uri.Query.Length == 0
                || uri.AbsolutePath == DeviceRequest.ScriptPath && uri.Query.StartsWith("?script=", StringComparison.Ordinal) && uri.Query.IndexOf('&') < 0 && uri.Query.Length > 8);
        if (!ok) throw new InvalidOperationException("Device control requests are POSTs of the print control and G-code script endpoints only.");
        return base.SendAsync(request, cancellationToken);
    }
}
