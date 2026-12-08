using System.Collections.Immutable;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Vela.Application.Device.Camera;
using Vela.Application.Preview;
using Vela.Application.Tco.Safety;
using Vela.Application.Upload;

namespace Vela.Application.Device;

/// <summary>The live print view's printer status, pushed by Moonraker (<c>printer.objects.subscribe</c> and
/// <c>notify_status_update</c>) instead of polled. Its own websocket client per connection, allowed only the two read-only
/// methods <see cref="Methods"/>, every object checked against the whitelist. The merged status is handed out as a
/// <see cref="LivePrintSample"/> every <see cref="SampleInterval"/>, but only while the connection is known to be alive (a
/// message of any kind within <see cref="StaleAfter"/>; a heartbeat query every second keeps answers coming); otherwise a
/// disconnected reading, and the connection is closed and opened again (1, 2, 5, 10 s, then every 10 s).</summary>
public sealed class LivePrintSubscription : Agents.ILivePrintFeed
{
    public const string Subscribe = "printer.objects.subscribe", Query = "printer.objects.query";
    public static IReadOnlyList<string> Methods { get; } = [Subscribe, Query];
    public static readonly TimeSpan SampleInterval = TimeSpan.FromMilliseconds(250), HeartbeatInterval = TimeSpan.FromSeconds(1),
        StaleAfter = TimeSpan.FromSeconds(2), CallTimeout = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan[] ReconnectDelays = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)];

    /// <summary>The subscribed objects and fields, all inside <see cref="MoonrakerReadOnlyPolicy"/>.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> Objects { get; } = BuildObjects();

    private readonly PrinterAddress address;
    private readonly Func<PrinterAddress, MoonrakerRpcClient> clients;
    private readonly TimeSpan sampleInterval, staleAfter;
    private readonly TimeSpan[] delays;
    private readonly CancellationTokenSource stop = new();
    private readonly object sync = new();
    private Dictionary<string, Dictionary<string, JsonElement>> status = new(StringComparer.Ordinal);
    private readonly List<LiveExcludeEdge> edges = [];
    private long connection, lastMessage, positionArrived;
    private bool loaded, fresh, rewound, closed, resubscribe;
    private Task? loop;

    public PrinterAddress Address => address;
    public event Action<LivePrintSample, long>? Sampled;
    public Action<string>? Log { get; set; }

    public LivePrintSubscription(PrinterAddress address, Func<PrinterAddress, MoonrakerRpcClient>? clients = null, TimeSpan? sampleInterval = null,
        TimeSpan? staleAfter = null, TimeSpan[]? reconnectDelays = null)
    {
        ArgumentNullException.ThrowIfNull(address);
        this.address = address;
        this.clients = clients ?? (printer => new MoonrakerRpcClient(printer, CallTimeout, null, Methods));
        this.sampleInterval = sampleInterval ?? SampleInterval; this.staleAfter = staleAfter ?? StaleAfter;
        delays = reconnectDelays is { Length: > 0 } custom ? custom : ReconnectDelays;
    }

    private static Dictionary<string, IReadOnlyList<string>> BuildObjects()
    {
        var objects = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
        {
            ["webhooks"] = ["state"],
            ["print_stats"] = ["state", "filename", "total_duration"],
            ["virtual_sdcard"] = ["file_position", "file_size", "is_active"],
            ["toolhead"] = ["extruder"],
            ["exclude_object"] = ["excluded_objects"],
            // where the head actually is, and the G-code offset to bring it back to file coordinates
            ["motion_report"] = ["live_position"],
            ["gcode_move"] = ["homing_origin"],
            // the U1 step the printer is in (start sequence: which head is being flow-calibrated)
            ["machine_state_manager"] = ["action_code"],
        };
        foreach (var heater in PrinterStatusSnapshot.HeaterObjects) objects[heater] = ["temperature", "target"];
        return objects;
    }

    public static JsonObject Parameters(IReadOnlyDictionary<string, IReadOnlyList<string>> objects)
    {
        var list = new JsonObject();
        foreach (var (name, fields) in objects)
        {
            if (!MoonrakerReadOnlyPolicy.IsAllowedObject(name)) throw new MoonrakerForbiddenRequestException("Printer object '" + name + "' is not in the read-only whitelist.");
            list[name] = new JsonArray([.. fields.Select(f => (JsonNode?)JsonValue.Create(f))]);
        }
        return new JsonObject { ["objects"] = list };
    }

    public void Start() => loop ??= Task.Run(() => RunAsync(stop.Token));

    private async Task RunAsync(CancellationToken ct)
    {
        var failures = 0;
        while (!ct.IsCancellationRequested)
        {
            var subscribed = false;
            try { subscribed = await ConnectionAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            if (ct.IsCancellationRequested) return;
            failures = subscribed ? 0 : failures;
            var wait = delays[Math.Min(failures++, delays.Length - 1)];
            var until = Stopwatch.GetTimestamp() + (long)(wait.TotalSeconds * Stopwatch.Frequency);
            do
            {
                Emit(LivePrintSample.Offline);
                try { await Task.Delay(sampleInterval, ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
            }
            while (Stopwatch.GetTimestamp() < until);
        }
    }

    private async Task<bool> ConnectionAsync(CancellationToken ct)
    {
        long id;
        lock (sync) { id = ++connection; status = new(StringComparer.Ordinal); edges.Clear(); loaded = false; fresh = false; closed = false; resubscribe = false; }
        var client = clients(address);
        // connections and failures only: every heartbeat request and answer would be two log lines a second
        client.Log = Log is { } log ? line => { if (!line.StartsWith('→') && !line.StartsWith('←')) log(line); } : null;
        var subscribed = false;
        using var connectionStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task? heartbeat = null;
        try
        {
            await client.StartListeningAsync(message => OnMessage(id, message), _ => { lock (sync) if (id == connection) closed = true; }, ct).ConfigureAwait(false);
            await SubscribeAsync(client, id, ct).ConfigureAwait(false);
            subscribed = true;
            Log?.Invoke("live status: subscribed to " + client.Endpoint);
            heartbeat = HeartbeatAsync(client, connectionStop.Token);
            while (!ct.IsCancellationRequested)
            {
                bool stale, gone, again;
                lock (sync)
                {
                    gone = closed;
                    stale = Stopwatch.GetElapsedTime(lastMessage) > staleAfter;
                    again = resubscribe; resubscribe = false;
                }
                if (gone || stale) { Log?.Invoke("live status: " + (gone ? "connection closed" : "no message for " + staleAfter.TotalSeconds + " s")); break; }
                if (again) _ = ResubscribeAsync(client, id, connectionStop.Token);
                Emit(Sample());
                await Task.Delay(sampleInterval, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or TimeoutException or WebSocketException or JsonException or InvalidOperationException
            or OperationCanceledException or MoonrakerRpcException)
        { Log?.Invoke("live status: " + ex.GetType().Name + ": " + ex.Message); }
        finally
        {
            lock (sync) { if (id == connection) connection++; }
            connectionStop.Cancel();
            if (heartbeat is not null) try { await heartbeat.ConfigureAwait(false); } catch (OperationCanceledException) { }
            await client.DisposeAsync().ConfigureAwait(false);
        }
        return subscribed;
    }

    private Task SubscribeAsync(MoonrakerRpcClient client, long id, CancellationToken ct) =>
        client.CallAsync(Subscribe, Parameters(Objects), CallTimeout, result => Load(id, result), ct);

    private async Task ResubscribeAsync(MoonrakerRpcClient client, long id, CancellationToken ct)
    {
        try { await SubscribeAsync(client, id, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or OperationCanceledException)
        { Log?.Invoke("live status: subscribe again failed: " + ex.Message); lock (sync) if (id == connection) closed = true; }
    }

    private static async Task HeartbeatAsync(MoonrakerRpcClient client, CancellationToken ct)
    {
        var parameters = Parameters(new Dictionary<string, IReadOnlyList<string>> { ["webhooks"] = ["state"] });
        while (!ct.IsCancellationRequested)
        {
            try { await client.CallAsync(Query, parameters, CallTimeout, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException) { }
            try { await Task.Delay(HeartbeatInterval, ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
        }
    }

    private void OnMessage(long id, JsonElement message)
    {
        lock (sync)
        {
            if (id != connection) return;
            lastMessage = Stopwatch.GetTimestamp();
            if (message.ValueKind != JsonValueKind.Object || !message.TryGetProperty("method", out var m) || m.ValueKind != JsonValueKind.String) return;
            switch (m.GetString())
            {
                case "notify_status_update" when loaded && message.TryGetProperty("params", out var p) && p.ValueKind == JsonValueKind.Array
                    && p.GetArrayLength() > 0 && p[0].ValueKind == JsonValueKind.Object:
                    Merge(p[0]);
                    break;
                case "notify_klippy_disconnected":
                    closed = true;   // handled as a disconnection: reconnect and subscribe again
                    break;
                case "notify_klippy_ready":
                    resubscribe = true;
                    break;
            }
        }
    }

    private void Load(long id, JsonElement result)
    {
        lock (sync)
        {
            if (id != connection) return;
            var next = new Dictionary<string, Dictionary<string, JsonElement>>(StringComparer.Ordinal);
            if (result.ValueKind == JsonValueKind.Object && result.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.Object)
                foreach (var o in s.EnumerateObject())
                    if (o.Value.ValueKind == JsonValueKind.Object) next[o.Name] = o.Value.EnumerateObject().ToDictionary(f => f.Name, f => f.Value.Clone(), StringComparer.Ordinal);
            status = next; edges.Clear(); loaded = true; fresh = true; rewound = false; positionArrived = Stopwatch.GetTimestamp();
        }
    }

    /// <summary>Merges one change (changed fields only) and records each cancel / restore it carries with the file position before
    /// and after it.</summary>
    private void Merge(JsonElement change)
    {
        var before = Excluded(status);
        var positionBefore = Integer(status, "virtual_sdcard", "file_position");
        foreach (var o in change.EnumerateObject())
        {
            if (o.Value.ValueKind != JsonValueKind.Object) continue;
            if (!status.TryGetValue(o.Name, out var fields)) status[o.Name] = fields = new(StringComparer.Ordinal);
            foreach (var f in o.Value.EnumerateObject()) fields[f.Name] = f.Value.Clone();
            if (o.Name == "motion_report" && o.Value.TryGetProperty("live_position", out _)) positionArrived = Stopwatch.GetTimestamp();
        }
        var after = Excluded(status);
        var positionAt = Integer(status, "virtual_sdcard", "file_position");
        // a print that went back (reprint, resume after a power loss): the changes seen before it belong to the earlier run and are
        // dropped here, in arrival order; the reading says so, and the history starts again from the list as it is
        // (a list change in the same message as the rewind is part of the new start, not an edge)
        if (positionBefore is { } was && positionAt is { } now && now < was) { edges.Clear(); rewound = true; return; }
        if (before.SetEquals(after)) return;
        foreach (var name in after.Except(before).Order(StringComparer.Ordinal)) edges.Add(new(name, LiveExcludeChange.Cancelled, positionBefore, positionAt));
        foreach (var name in before.Except(after).Order(StringComparer.Ordinal)) edges.Add(new(name, LiveExcludeChange.Restored, positionBefore, positionAt));
    }

    private static HashSet<string> Excluded(Dictionary<string, Dictionary<string, JsonElement>> status)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (status.TryGetValue("exclude_object", out var o) && o.TryGetValue("excluded_objects", out var list) && list.ValueKind == JsonValueKind.Array)
            foreach (var item in list.EnumerateArray()) if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } name) set.Add(name.ToUpperInvariant());
        return set;
    }

    private LivePrintSample Sample()
    {
        lock (sync)
        {
            if (!loaded) return LivePrintSample.Offline;
            var heaters = ImmutableDictionary.CreateBuilder<string, LiveHeater>(StringComparer.Ordinal);
            foreach (var name in PrinterStatusSnapshot.HeaterObjects)
                if (Number(status, name, "temperature") is { } t && Number(status, name, "target") is { } target) heaters[name] = new(t, target);
            var sample = new LivePrintSample(true, Text(status, "webhooks", "state"), Text(status, "print_stats", "state"), Text(status, "print_stats", "filename"),
                Integer(status, "virtual_sdcard", "file_position"), Integer(status, "virtual_sdcard", "file_size"), Text(status, "toolhead", "extruder"), heaters.ToImmutable())
            {
                Excluded = [.. Excluded(status).Order(StringComparer.Ordinal)], Edges = [.. edges], Fresh = fresh, Rewound = rewound,
                LivePosition = Point(status, "motion_report", "live_position"), HomingOrigin = Point(status, "gcode_move", "homing_origin"),
                PositionAge = Math.Max(0, (double)(Stopwatch.GetTimestamp() - positionArrived) / Stopwatch.Frequency),
                TotalDuration = Number(status, "print_stats", "total_duration"),
                ActionCode = (int?)Integer(status, "machine_state_manager", "action_code"),
            };
            edges.Clear(); fresh = false; rewound = false;
            return sample;
        }
    }

    private void Emit(LivePrintSample sample)
    {
        try { Sampled?.Invoke(sample, Stopwatch.GetTimestamp()); } catch (InvalidOperationException) { }
    }

    private static JsonElement? Field(Dictionary<string, Dictionary<string, JsonElement>> status, string o, string f) =>
        status.TryGetValue(o, out var fields) && fields.TryGetValue(f, out var value) ? value : null;
    private static string? Text(Dictionary<string, Dictionary<string, JsonElement>> s, string o, string f) =>
        Field(s, o, f) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;
    private static double? Number(Dictionary<string, Dictionary<string, JsonElement>> s, string o, string f) =>
        Field(s, o, f) is { ValueKind: JsonValueKind.Number } v && v.TryGetDouble(out var d) && double.IsFinite(d) ? d : null;
    private static System.Numerics.Vector3? Point(Dictionary<string, Dictionary<string, JsonElement>> s, string o, string f)
    {
        if (Field(s, o, f) is not { ValueKind: JsonValueKind.Array } v || v.GetArrayLength() < 3) return null;
        Span<float> xyz = stackalloc float[3];
        for (var i = 0; i < 3; i++)
            if (v[i].ValueKind != JsonValueKind.Number || !v[i].TryGetDouble(out var d) || !double.IsFinite(d)) return null; else xyz[i] = (float)d;
        return new(xyz[0], xyz[1], xyz[2]);
    }
    private static long? Integer(Dictionary<string, Dictionary<string, JsonElement>> s, string o, string f) =>
        Field(s, o, f) is { ValueKind: JsonValueKind.Number } v && v.TryGetInt64(out var n) ? n : null;

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        if (loop is { } running) { try { await running.ConfigureAwait(false); } catch (OperationCanceledException) { } }
        stop.Dispose();
    }
}
