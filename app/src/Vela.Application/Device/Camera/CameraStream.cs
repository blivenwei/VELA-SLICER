using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vela.Application.Device.Camera;

public enum CameraState { Connecting, Streaming, Retrying, Stopped, Failed }

public sealed record CameraStatus(CameraState State, CameraMode Mode, int Failures, string? Error, TimeSpan? NextRetryIn, long Frames, int SkippedFrames,
    bool FellBackToSnapshots);

public sealed class CameraStreamOptions
{
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(5);
    /// <summary>A stream that delivers no bytes for this long is dropped and reconnected.</summary>
    public TimeSpan ReadTimeout { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan SnapshotInterval { get; init; } = TimeSpan.FromSeconds(1);
    public IReadOnlyList<TimeSpan> ReconnectDelays { get; init; } = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)];
    /// <summary>After this many consecutive stream failures a working snapshot URL takes over.</summary>
    public int StreamFailuresBeforeSnapshots { get; init; } = 2;
    public int MaximumFrameBytes { get; init; } = MjpegStreamParser.DefaultMaximumFrameBytes;
    /// <summary>Snapmaker monitor: pause after each frame (Snapmaker Orca LAN: 100 ms, serial requests).</summary>
    public TimeSpan MonitorFrameDelay { get; init; } = TimeSpan.FromMilliseconds(100);
    /// <summary>Snapmaker monitor: camera.start_monitor is sent again after this long (Snapmaker Orca: 300 s).</summary>
    public TimeSpan MonitorRenewInterval { get; init; } = TimeSpan.FromSeconds(300);
    /// <summary>Snapmaker monitor: consecutive frame failures before the monitor is restarted (Snapmaker Orca: 5).</summary>
    public int MonitorFrameFailures { get; init; } = 5;
    /// <summary>Test hook: the network handler (default SocketsHttpHandler without redirects or cookies).</summary>
    public Func<HttpMessageHandler>? NetworkHandler { get; init; }
    /// <summary>Test hook: the websocket JSON-RPC client of the Snapmaker monitor.</summary>
    public Func<Upload.PrinterAddress, MoonrakerRpcClient>? RpcFactory { get; init; }
}

/// <summary>Reads the printer camera on a background task (events are raised there): a Moonraker MJPEG stream, or snapshots in
/// snapshot mode or when the stream keeps failing. The U1 (no webcam listed) uses camera.start_monitor over the websocket as
/// Snapmaker Orca does. GET only to camera URLs on the printer host, no redirects; reconnects with backoff; every request and
/// answer goes to <see cref="Diagnostics"/>.</summary>
public sealed class CameraStream : Agents.ICameraFeed
{
    public const int MaximumDiagnostics = 400;
    private readonly CameraStreamOptions options;
    private readonly HttpClient http;
    private readonly CancellationTokenSource stop = new();
    private readonly object sync = new();
    private readonly List<string> diagnostics = [];
    private readonly MonitorUrls monitorUrls = new();
    private Task? loop;
    private CameraStatus status;
    private CameraEndpoint endpoint;
    private MoonrakerRpcClient? rpc;
    private bool monitorStarted;

    public CameraEndpoint Endpoint { get; }
    public CameraEndpoint ActiveEndpoint { get { lock (sync) return endpoint; } }
    public event Action<byte[]>? FrameReceived;
    public event Action<CameraStatus>? StatusChanged;
    public CameraStatus Status { get { lock (sync) return status; } }
    public IReadOnlyList<string> Diagnostics { get { lock (sync) return diagnostics.ToArray(); } }

    public CameraStream(CameraEndpoint endpoint, CameraStreamOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        Endpoint = this.endpoint = endpoint;
        this.options = options ?? new();
        var handler = this.options.NetworkHandler?.Invoke() ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = this.options.ConnectTimeout,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
        http = new HttpClient(new CameraGuardHandler(() => ActiveEndpoint, monitorUrls, handler), disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("image/jpeg"));
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("multipart/x-mixed-replace"));
        status = new(CameraState.Connecting, endpoint.Mode, 0, null, null, 0, 0, false);
        Note("camera " + endpoint.Mode + " (" + endpoint.Note + ")" + (endpoint.StreamUri is { } s ? " stream " + s : "") + (endpoint.SnapshotUri is { } p ? " snapshot " + p : "")
            + (endpoint.Printer is { } printer ? " printer " + printer.Host + ":" + printer.Port : ""));
    }

    public void Start()
    {
        if (!Endpoint.IsUsable) { Note("no usable camera URL"); Publish(status with { State = CameraState.Failed, Error = "no camera URL" }); return; }
        lock (sync) loop ??= Task.Run(() => RunAsync(stop.Token));
    }

    private void Note(string line)
    {
        var text = DateTime.Now.ToString("HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture) + " " + line;
        lock (sync) { diagnostics.Add(text); if (diagnostics.Count > MaximumDiagnostics) diagnostics.RemoveAt(0); }
        System.Diagnostics.Trace.WriteLine("[camera] " + text);
    }

    private async Task RunAsync(CancellationToken ct)
    {
        int failures = 0, streamFailures = 0;
        long frames = 0;
        bool snapshots = Endpoint.Mode == CameraMode.Snapshot || Endpoint is { Mode: CameraMode.Mjpeg, StreamUri: null };
        bool fellBack = false;
        while (!ct.IsCancellationRequested)
        {
            TimeSpan wait;
            var current = ActiveEndpoint;
            try
            {
                Publish(status with { State = CameraState.Connecting, Mode = current.Mode == CameraMode.SnapmakerMonitor ? CameraMode.SnapmakerMonitor : snapshots ? CameraMode.Snapshot : CameraMode.Mjpeg, NextRetryIn = null });
                if (current.Mode == CameraMode.SnapmakerMonitor)
                {
                    await MonitorAsync(current, f => { failures = 0; Raise(f, ref frames, 0, CameraMode.SnapmakerMonitor, false); }, ct).ConfigureAwait(false);
                    throw new IOException("The camera monitor stopped.");
                }
                if (snapshots)
                {
                    var jpeg = await SnapshotAsync(current.SnapshotUri!, ct).ConfigureAwait(false);
                    failures = 0;
                    Raise(jpeg, ref frames, 0, CameraMode.Snapshot, fellBack);
                    wait = options.SnapshotInterval;
                }
                else
                {
                    await StreamAsync(current.StreamUri!, f => { failures = 0; streamFailures = 0; Raise(f.Frame, ref frames, f.Skipped, CameraMode.Mjpeg, false); }, ct).ConfigureAwait(false);
                    throw new IOException("The camera stream ended.");
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (UnsupportedCameraException ex)
            {
                Note("✗ " + ex.Message);
                Publish(status with { State = CameraState.Failed, Error = ex.Message, NextRetryIn = null });
                break;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or InvalidDataException or OperationCanceledException)
            {
                failures++;
                Note("✗ attempt " + failures + ": " + ex.GetType().Name + ": " + ex.Message);
                if (current.Mode != CameraMode.SnapmakerMonitor && !snapshots && ++streamFailures >= options.StreamFailuresBeforeSnapshots && current.SnapshotUri is not null)
                {
                    // The stream keeps failing (e.g. a single-client streamer already in use): try the snapshot URL.
                    try
                    {
                        var jpeg = await SnapshotAsync(current.SnapshotUri, ct).ConfigureAwait(false);
                        snapshots = fellBack = true; failures = 0;
                        Note("stream failed twice; snapshots work, using them");
                        Raise(jpeg, ref frames, 0, CameraMode.Snapshot, true);
                        wait = options.SnapshotInterval;
                        goto Delay;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                    catch (Exception) when (!ct.IsCancellationRequested) { }
                }
                var delays = options.ReconnectDelays;
                wait = delays.Count == 0 ? TimeSpan.FromSeconds(5) : delays[Math.Min(failures - 1, delays.Count - 1)];
                Publish(status with { State = CameraState.Retrying, Failures = failures, Error = ex.Message, NextRetryIn = wait });
            }
            Delay:
            try { await Task.Delay(wait, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    private void Raise(byte[] jpeg, ref long frames, int skipped, CameraMode mode, bool fellBack)
    {
        frames++;
        if (frames == 1) Note("first frame: " + jpeg.Length + " bytes");
        Publish(new(CameraState.Streaming, mode, 0, null, null, frames, skipped, fellBack || Status.FellBackToSnapshots));
        try { FrameReceived?.Invoke(jpeg); }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { }
    }

    private async Task MonitorAsync(CameraEndpoint current, Action<byte[]> onFrame, CancellationToken ct)
    {
        var printer = current.Printer!;
        rpc ??= options.RpcFactory?.Invoke(printer) ?? new MoonrakerRpcClient(printer);
        rpc.Log = Note;
        Uri frameUrl;
        try { frameUrl = await StartMonitorAsync(printer, ct).ConfigureAwait(false); }
        catch (MoonrakerRpcException ex) when (ex.Code == MoonrakerRpcException.MethodNotFound)
        {
            // Not a U1 camera service: Fluidd's default /webcam/ (nginx) as before.
            var fallback = CameraEndpoint.DefaultFor(printer);
            lock (sync) endpoint = fallback;
            Note("camera.start_monitor not implemented by this printer; trying " + fallback.StreamUri);
            throw new IOException("camera.start_monitor is not implemented; trying /webcam/.");
        }
        var started = DateTime.UtcNow;
        int failed = 0;
        bool first = true;
        while (!ct.IsCancellationRequested)
        {
            if (DateTime.UtcNow - started >= options.MonitorRenewInterval)
            {
                Note("renewing the monitor (" + options.MonitorRenewInterval.TotalSeconds + " s)");
                frameUrl = await StartMonitorAsync(printer, ct).ConfigureAwait(false);
                started = DateTime.UtcNow;
            }
            // Snapmaker Orca appends a cache breaker to every request.
            var url = new Uri(frameUrl + "?_nocache=" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + "_" + Random.Shared.Next(10000));
            try
            {
                var jpeg = await FetchJpegAsync(url, ct).ConfigureAwait(false);
                if (first) { Note("GET " + frameUrl + " → 200, " + jpeg.Length + " bytes"); first = false; }
                failed = 0;
                onFrame(jpeg);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or InvalidDataException || ex is OperationCanceledException && !ct.IsCancellationRequested)
            {
                failed++;
                Note("GET " + frameUrl + " failed (" + failed + "/" + options.MonitorFrameFailures + "): " + ex.Message);
                if (failed >= options.MonitorFrameFailures) throw new IOException("The monitor image failed " + failed + " times: " + ex.Message, ex);
            }
            await Task.Delay(options.MonitorFrameDelay, ct).ConfigureAwait(false);
        }
    }

    private async Task<Uri> StartMonitorAsync(Upload.PrinterAddress printer, CancellationToken ct)
    {
        // As Snapmaker Orca's monitor page: domain "lan", interval 0. expect_pw false: this client cannot decrypt protected images.
        var result = await rpc!.CallAsync(MoonrakerRpcClient.StartMonitor, new JsonObject
        {
            ["domain"] = "lan", ["interval"] = 0, ["expect_pw"] = false, ["req_id"] = Random.Shared.Next(1, int.MaxValue),
        }, ct).ConfigureAwait(false);
        monitorStarted = true;
        if (result.ValueKind != JsonValueKind.Object) throw new IOException("camera.start_monitor answered without a result object.");
        string? state = Text(result, "state"), url = Text(result, "url");
        if (state != "success") throw new IOException("camera.start_monitor: " + (state ?? "no state") + (Text(result, "message") is { } m ? " — " + m : ""));
        if (result.TryGetProperty("pw", out var pw) && pw.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            throw new UnsupportedCameraException("The printer sends password-protected monitor images, which this version cannot decrypt.");
        var frame = CameraEndpoint.MonitorFrameUrl(printer, url)
            ?? throw new UnsupportedCameraException("camera.start_monitor returned an unexpected image path: " + (url ?? "(none)"));
        monitorUrls.Set(frame);
        Note("monitor image " + frame + (Text(result, "url_type") is { } type ? " (url_type " + type + ")" : ""));
        return frame;
    }

    private static string? Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : v.ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False ? v.GetRawText() : null;

    private async Task StreamAsync(Uri streamUri, Action<(byte[] Frame, int Skipped)> onFrame, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, streamUri);
        using var connect = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connect.CancelAfter(options.ConnectTimeout + options.ReadTimeout);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, connect.Token).ConfigureAwait(false);
        var type = response.Content.Headers.ContentType?.ToString();
        Note("GET " + streamUri + " → " + (int)response.StatusCode + " " + type);
        if (!response.IsSuccessStatusCode) throw new HttpRequestException("Camera stream answered " + (int)response.StatusCode + ".", null, response.StatusCode);
        await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var parser = new MjpegStreamParser(MjpegStreamParser.BoundaryFromContentType(type), options.MaximumFrameBytes);
        var buffer = new byte[64 * 1024];
        var frames = new List<byte[]>();
        while (true)
        {
            using var read = CancellationTokenSource.CreateLinkedTokenSource(ct);
            read.CancelAfter(options.ReadTimeout);
            int n;
            try { n = await body.ReadAsync(buffer, read.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException("The camera stream sent nothing for " + options.ReadTimeout.TotalSeconds + " s."); }
            if (n == 0) return;
            frames.Clear();
            parser.Append(buffer.AsSpan(0, n), frames);
            // Only the newest frame of a chunk is shown; older ones would be replaced at once anyway.
            if (frames.Count > 0) onFrame((frames[^1], parser.SkippedFrames));
        }
    }

    private async Task<byte[]> SnapshotAsync(Uri uri, CancellationToken ct)
    {
        var bytes = await FetchJpegAsync(uri, ct).ConfigureAwait(false);
        return bytes;
    }

    private async Task<byte[]> FetchJpegAsync(Uri uri, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(options.ConnectTimeout + options.ReadTimeout);
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) throw new HttpRequestException("Camera image answered " + (int)response.StatusCode + ".", null, response.StatusCode);
            if (response.Content.Headers.ContentLength is { } length && length > options.MaximumFrameBytes) throw new InvalidDataException("Camera image is too large.");
            await using var body = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var copy = new MemoryStream();
            var buffer = new byte[64 * 1024];
            int n;
            while ((n = await body.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) > 0)
            {
                if (copy.Length + n > options.MaximumFrameBytes) throw new InvalidDataException("Camera image is too large.");
                copy.Write(buffer, 0, n);
            }
            var bytes = copy.ToArray();
            if (bytes.Length < 4 || bytes[0] != 0xFF || bytes[1] != 0xD8)
                throw new InvalidDataException("Camera image is not a JPEG (" + bytes.Length + " bytes, " + response.Content.Headers.ContentType + ", starts " + Convert.ToHexString(bytes.AsSpan(0, Math.Min(8, bytes.Length))) + ").");
            return bytes;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException("Camera image request timed out."); }
    }

    private void Publish(CameraStatus value)
    {
        lock (sync) status = value;
        try { StatusChanged?.Invoke(value); }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { }
    }

    public async Task StopAsync()
    {
        Task? running;
        lock (sync) running = loop;
        if (!stop.IsCancellationRequested) await stop.CancelAsync().ConfigureAwait(false);
        if (running is not null) try { await running.ConfigureAwait(false); } catch (OperationCanceledException) { }
        if (monitorStarted && rpc is not null)
        {
            monitorStarted = false;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try { await rpc.CallAsync(MoonrakerRpcClient.StopMonitor, new JsonObject { ["domain"] = "lan", ["req_id"] = Random.Shared.Next(1, int.MaxValue) }, cts.Token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException) { Note("stop_monitor: " + ex.Message); }
        }
        lock (sync) status = status with { State = status.State == CameraState.Failed ? CameraState.Failed : CameraState.Stopped, NextRetryIn = null };
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        if (rpc is not null) await rpc.DisposeAsync().ConfigureAwait(false);
        http.Dispose();
        stop.Dispose();
    }
}

/// <summary>A camera answer this client cannot use (no retry helps): encrypted images, unexpected paths.</summary>
public sealed class UnsupportedCameraException(string message) : Exception(message);

internal sealed class MonitorUrls
{
    private volatile Uri? current;
    public void Set(Uri uri) => current = uri;
    public bool Allows(Uri uri) => current is { } c && Uri.Compare(uri, c, UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped, StringComparison.Ordinal) == 0;
}

/// <summary>Every camera request is a GET of the endpoint's stream or snapshot URL, or of the monitor image the printer
/// returned (any query); nothing else is sent.</summary>
internal sealed class CameraGuardHandler(Func<CameraEndpoint> endpoint, MonitorUrls monitor, HttpMessageHandler inner) : DelegatingHandler(inner)
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var e = endpoint();
        if (request.Method != HttpMethod.Get || request.Content is not null || request.RequestUri is not { } uri
            || (uri != e.StreamUri && uri != e.SnapshotUri && !monitor.Allows(uri)))
            throw new InvalidOperationException("Camera requests are GETs of the configured camera URLs only.");
        return base.SendAsync(request, cancellationToken);
    }
}
