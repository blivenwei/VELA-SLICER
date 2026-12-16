using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Vela.Application.Upload;

namespace Vela.Application.Device.Camera;

/// <summary>JSON-RPC error answered by the printer (code -32601 = method not implemented).</summary>
public sealed class MoonrakerRpcException(int code, string message) : IOException(message)
{
    public int Code { get; } = code;
    public const int MethodNotFound = -32601;
}

/// <summary>Moonraker websocket JSON-RPC for the Snapmaker U1 endpoints registered for every transport except HTTP (camera.*,
/// printer.control.*). Only <see cref="AllowedMethods"/> can be called (camera monitor, chamber light, print speed factor): nothing
/// here can move, heat or extrude. One call at a time, 10 s per call, reconnects lazily; requests and responses go to <see cref="Log"/> (passwords
/// redacted).</summary>
public sealed class MoonrakerRpcClient : IAsyncDisposable
{
    public const string StartMonitor = "camera.start_monitor", StopMonitor = "camera.stop_monitor", ControlLed = "printer.control.led",
        ControlPrintSpeed = "printer.control.print_speed";
    public static ImmutableHashSet<string> AllowedMethods { get; } = ImmutableHashSet.Create(StringComparer.Ordinal, StartMonitor, StopMonitor, ControlLed, ControlPrintSpeed);
    private static readonly string[] Secrets = ["pw", "password", "salt", "key", "iv", "token"];
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Func<ClientWebSocket> factory;
    private readonly TimeSpan timeout;
    private readonly ImmutableHashSet<string> allowed;
    private ClientWebSocket? socket;
    private int nextId = Random.Shared.Next(1000, 100000);
    private sealed record Pending(TaskCompletionSource<JsonElement> Answer, Action<JsonElement>? InLoop);
    private readonly ConcurrentDictionary<int, Pending> pending = new();
    private readonly CancellationTokenSource listenStop = new();
    private volatile bool listening, listenClosed;
    private Task? readLoop;

    public bool IsListening => listening;

    public Uri Endpoint { get; }
    public Action<string>? Log { get; set; }

    /// <param name="allowedMethods">The methods this instance may call; default <see cref="AllowedMethods"/>.</param>
    public MoonrakerRpcClient(PrinterAddress printer, TimeSpan? timeout = null, Func<ClientWebSocket>? factory = null, IEnumerable<string>? allowedMethods = null)
    {
        ArgumentNullException.ThrowIfNull(printer);
        allowed = allowedMethods is null ? AllowedMethods : ImmutableHashSet.CreateRange(StringComparer.Ordinal, allowedMethods);
        Endpoint = new UriBuilder("ws", printer.Host, printer.Port, "/websocket").Uri;
        this.timeout = timeout ?? TimeSpan.FromSeconds(10);
        this.factory = factory ?? (() =>
        {
            var s = new ClientWebSocket();
            if (printer.ApiKey is { } key) s.Options.SetRequestHeader("X-Api-Key", key);
            s.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
            return s;
        });
    }

    public Task<JsonElement> CallAsync(string method, JsonObject parameters, CancellationToken ct = default) => CallAsync(method, parameters, null, ct);

    public async Task<JsonElement> CallAsync(string method, JsonObject parameters, TimeSpan? callTimeout, CancellationToken ct = default)
    {
        var timeout = callTimeout ?? this.timeout;
        if (!allowed.Contains(method)) throw new InvalidOperationException("RPC method " + method + " is not allowed on this channel.");
        ArgumentNullException.ThrowIfNull(parameters);
        if (listening || listenClosed) return await ListeningCallAsync(method, parameters, timeout, null, ct).ConfigureAwait(false);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            int id = Interlocked.Increment(ref nextId);
            var request = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = parameters.DeepClone(), ["id"] = id };
            try
            {
                var ws = await ConnectAsync(cts.Token).ConfigureAwait(false);
                Log?.Invoke("→ " + Endpoint + " " + method + " " + Redact(parameters.ToJsonString()));
                await ws.SendAsync(Encoding.UTF8.GetBytes(request.ToJsonString()), WebSocketMessageType.Text, true, cts.Token).ConfigureAwait(false);
                while (true)
                {
                    using var message = await ReceiveAsync(ws, cts.Token).ConfigureAwait(false);
                    var root = message.RootElement;
                    // Notifications (notify_status_update, …) have no id; answers to other ids are not ours.
                    if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("id", out var rid) || rid.ValueKind != JsonValueKind.Number || rid.GetInt32() != id) continue;
                    if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
                    {
                        int code = error.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetInt32() : 0;
                        string text = error.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString()! : error.GetRawText();
                        Log?.Invoke("← " + method + " error " + code + ": " + Redact(text));
                        throw new MoonrakerRpcException(code, text);
                    }
                    var result = root.TryGetProperty("result", out var r) ? r.Clone() : default;
                    Log?.Invoke("← " + method + " " + Redact(result.ValueKind == JsonValueKind.Undefined ? "(no result)" : result.GetRawText()));
                    return result;
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                Drop();
                Log?.Invoke("× " + method + " timed out after " + timeout.TotalSeconds + " s");
                throw new TimeoutException(method + " got no answer within " + timeout.TotalSeconds + " s.");
            }
            catch (Exception ex) when (ex is WebSocketException or IOException and not MoonrakerRpcException or JsonException)
            {
                Drop();
                Log?.Invoke("× " + method + " " + ex.GetType().Name + ": " + ex.Message);
                throw new IOException(method + ": " + ex.Message, ex);
            }
        }
        finally { gate.Release(); }
    }

    /// <summary>Listening mode only. <paramref name="inLoop"/> runs on the read loop with a successful answer before the call
    /// completes, so it sees answers in the order the messages arrived.</summary>
    public Task<JsonElement> CallAsync(string method, JsonObject parameters, TimeSpan? callTimeout, Action<JsonElement>? inLoop, CancellationToken ct = default)
    {
        if (!listening && !listenClosed) throw new InvalidOperationException("An in-loop answer handler needs listening mode.");
        if (!allowed.Contains(method)) throw new InvalidOperationException("RPC method " + method + " is not allowed on this channel.");
        ArgumentNullException.ThrowIfNull(parameters);
        return ListeningCallAsync(method, parameters, callTimeout ?? timeout, inLoop, ct);
    }

    /// <summary>Connects and starts listening: one background loop owns the receiving and handles every message in arrival order, one
    /// at a time: <paramref name="onMessage"/> first, then an answer completes its waiting call. <paramref name="onClosed"/> runs once
    /// when the loop ends (the error, or null when disposed); every waiting call then fails and later calls fail at once. A closed
    /// client stays closed.</summary>
    public async Task StartListeningAsync(Action<JsonElement> onMessage, Action<Exception?> onClosed, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(onMessage); ArgumentNullException.ThrowIfNull(onClosed);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (listening || listenClosed) throw new InvalidOperationException("This client already listened.");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            ClientWebSocket ws;
            try { ws = await ConnectAsync(cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            { Drop(); throw new TimeoutException("websocket connect got no answer within " + timeout.TotalSeconds + " s."); }
            catch (WebSocketException ex) { Drop(); throw new IOException("websocket connect: " + ex.Message, ex); }
            listening = true;
            readLoop = Task.Run(() => ReadLoopAsync(ws, onMessage, onClosed));
        }
        finally { gate.Release(); }
    }

    private async Task ReadLoopAsync(ClientWebSocket ws, Action<JsonElement> onMessage, Action<Exception?> onClosed)
    {
        Exception? failure = null;
        try
        {
            while (!listenStop.IsCancellationRequested)
            {
                using var message = await ReceiveAsync(ws, listenStop.Token).ConfigureAwait(false);
                var root = message.RootElement;
                onMessage(root);
                if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("id", out var rid) || rid.ValueKind != JsonValueKind.Number
                    || !rid.TryGetInt32(out var id) || !pending.TryRemove(id, out var call)) continue;
                if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
                {
                    int code = error.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetInt32(out var n) ? n : 0;
                    string text = error.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString()! : error.GetRawText();
                    call.Answer.TrySetException(new MoonrakerRpcException(code, text));
                    continue;
                }
                var result = root.TryGetProperty("result", out var r) ? r.Clone() : default;
                call.InLoop?.Invoke(result);
                call.Answer.TrySetResult(result);
            }
        }
        catch (OperationCanceledException) when (listenStop.IsCancellationRequested) { }
        catch (Exception ex) when (ex is WebSocketException or IOException or JsonException or OperationCanceledException or ObjectDisposedException)
        { failure = ex; Log?.Invoke("× listen " + ex.GetType().Name + ": " + ex.Message); }
        finally
        {
            listenClosed = true; listening = false;
            ws.Abort();
            foreach (var id in pending.Keys) if (pending.TryRemove(id, out var call)) call.Answer.TrySetException(new IOException("The websocket closed."));
            try { onClosed(failure); } catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { Log?.Invoke("× listen closed handler: " + ex.Message); }
        }
    }

    private async Task<JsonElement> ListeningCallAsync(string method, JsonObject parameters, TimeSpan timeout, Action<JsonElement>? inLoop, CancellationToken ct)
    {
        if (listenClosed || socket is not { } ws) throw new IOException(method + ": the websocket is closed.");
        int id = Interlocked.Increment(ref nextId);
        var call = new Pending(new(TaskCreationOptions.RunContinuationsAsynchronously), inLoop);
        pending[id] = call;
        // the loop may have ended between the check and the registration: it fails what it finds, this catches the rest
        if (listenClosed) { pending.TryRemove(id, out _); throw new IOException(method + ": the websocket is closed."); }
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        var request = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = parameters.DeepClone(), ["id"] = id };
        try
        {
            // one send at a time on the socket (the loop only receives)
            await gate.WaitAsync(cts.Token).ConfigureAwait(false);
            try
            {
                Log?.Invoke("→ " + Endpoint + " " + method + " " + Redact(parameters.ToJsonString()));
                await ws.SendAsync(Encoding.UTF8.GetBytes(request.ToJsonString()), WebSocketMessageType.Text, true, cts.Token).ConfigureAwait(false);
            }
            finally { gate.Release(); }
            return await call.Answer.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // a late answer finds no waiting call and is dropped; the connection stays
            pending.TryRemove(id, out _);
            throw new TimeoutException(method + " got no answer within " + timeout.TotalSeconds + " s.");
        }
        catch (OperationCanceledException) { pending.TryRemove(id, out _); throw; }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException)
        { pending.TryRemove(id, out _); throw new IOException(method + ": " + ex.Message, ex); }
    }

    private async Task<ClientWebSocket> ConnectAsync(CancellationToken ct)
    {
        if (socket is { State: WebSocketState.Open } open) return open;
        Drop();
        var ws = factory();
        Log?.Invoke("connect " + Endpoint);
        await ws.ConnectAsync(Endpoint, ct).ConfigureAwait(false);
        socket = ws;
        return ws;
    }

    private static async Task<JsonDocument> ReceiveAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var data = new MemoryStream();
        while (true)
        {
            var part = await ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
            if (part.MessageType == WebSocketMessageType.Close) throw new WebSocketException("The printer closed the websocket.");
            data.Write(buffer, 0, part.Count);
            if (data.Length > 4 * 1024 * 1024) throw new IOException("Websocket message too large.");
            if (part.EndOfMessage) break;
        }
        return JsonDocument.Parse(data.ToArray());
    }

    public static string Redact(string json)
    {
        foreach (var name in Secrets)
            json = System.Text.RegularExpressions.Regex.Replace(json, "\"" + name + "\"\\s*:\\s*(\"[^\"]*\"|[^,}\\]]+)", "\"" + name + "\":\"<present>\"");
        return json.Length > 2000 ? json[..2000] + "…" : json;
    }

    private void Drop()
    {
        var old = socket; socket = null;
        if (old is null) return;
        old.Abort();
        old.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (readLoop is { } loop)
        {
            // listening mode: stop the loop (it aborts the socket and fails the waiting calls), then release
            listenStop.Cancel();
            try { await loop.ConfigureAwait(false); }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or KeyNotFoundException) { Log?.Invoke("× listen handler " + ex.GetType().Name + ": " + ex.Message); }
            await gate.WaitAsync().ConfigureAwait(false);
            try { Drop(); }
            finally { gate.Release(); gate.Dispose(); listenStop.Dispose(); }
            return;
        }
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (socket is { State: WebSocketState.Open } ws)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", cts.Token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException) { }
            }
            Drop();
        }
        finally { gate.Release(); gate.Dispose(); }
    }
}
