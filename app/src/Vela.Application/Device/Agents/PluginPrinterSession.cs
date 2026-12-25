using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Nodes;
using Vela.Contracts;

namespace Vela.Application.Device.Agents;

public enum PluginAgentState
{
    Idle,
    Starting,
    Ready,
    /// <summary>The plugin needs something first (e.g. a component to download); <see cref="PluginPrinterSession.Setup"/> says what.</summary>
    NeedsSetup,
    /// <summary>The plugin could not start; <see cref="PluginPrinterSession.Setup"/> or <see cref="PluginPrinterSession.Error"/> says why.</summary>
    Failed,
    Removed,
}

public enum PrinterLinkState { Disconnected, Connecting, Connected, Lost }

public enum PrinterConnectOutcome { Connected, WrongCredential, Failed, TimedOut, Busy, NotReady }

public sealed record PrinterConnectResult(PrinterConnectOutcome Outcome, string? Detail = null)
{
    public bool IsConnected => Outcome == PrinterConnectOutcome.Connected;
}

/// <summary>A button the plugin offers in its section while it needs setup (e.g. "download the network component…").</summary>
public sealed record PluginAgentAction(string Id, PluginText LabelText, PluginText BusyText, Func<string, string>? Localize = null)
{
    public PluginAgentAction(string id, string label, string busy) : this(id, PluginText.Plain(label), PluginText.Plain(busy)) { }

    public string Label => LabelText.Show(Localize);
    public string Busy => BusyText.Show(Localize);
}

/// <summary>What the plugin says about its state: a title, a detail, a small info line and its actions; <see cref="Retry"/> shows
/// the app's "search again" button. The texts are kept as the plugin sent them and shown in the UI language of the moment, so a
/// language switch changes them without the plugin pushing again.</summary>
public sealed record PluginAgentSetup(PluginText TitleText, PluginText DetailText, PluginText InfoText, IReadOnlyList<PluginAgentAction> Actions, bool Retry,
    Func<string, string>? Localize = null)
{
    public static PluginAgentSetup Empty { get; } = new(PluginText.Empty, PluginText.Empty, PluginText.Empty, [], false);

    public string Title => TitleText.Show(Localize);
    public string Detail => DetailText.Show(Localize);
    public string Info => InfoText.Show(Localize);
}

/// <summary>A printer the plugin's discovery reports; <see cref="Detail"/> is its second line (address, serial, mode).</summary>
public sealed record AgentPrinter(string Id, string Name, string Model, string Address, PluginText DetailText, Func<string, string>? Localize = null)
{
    public AgentPrinter(string id, string name, string model, string address, string detail) : this(id, name, model, address, PluginText.Plain(detail)) { }

    public string Detail => DetailText.Show(Localize);
}

public sealed record PrinterTemperature(string Key, string Label, double? Current, double? Target);

public sealed record PrinterMaterialSlot(string Label, string? Material, string? Name, string? ColorHex, int? RemainPercent, bool Empty, bool Active);

/// <summary>Read-only status of a plugin agent's connected printer, as the plugin pushes it.</summary>
public sealed record AgentPrinterStatus(IReadOnlyList<PrinterTemperature> Temperatures, string? JobState, string? JobName, int? Percent, int? Layer, int? TotalLayers,
    int? RemainingMinutes, string SlotsTitle, IReadOnlyList<PrinterMaterialSlot> Slots, string? Firmware, DateTime UpdatedUtc)
{
    public static AgentPrinterStatus Empty { get; } = new([], null, null, null, null, null, null, "", [], null, DateTime.MinValue);

    public double? Temperature(string key) => Temperatures.FirstOrDefault(t => t.Key == key)?.Current;

    /// <summary>Reads the plugin's status object (unknown fields are ignored).</summary>
    public static AgentPrinterStatus Parse(JsonObject o, DateTime nowUtc, Func<string, string>? localize = null)
    {
        string Text(JsonNode? n) => PluginText.Read(n).Show(localize);
        var temperatures = new List<PrinterTemperature>();
        if (o["temperatures"] is JsonArray ts)
            foreach (var t in ts.OfType<JsonObject>())
                if (Str(t["key"]) is { Length: > 0 } key) temperatures.Add(new(key, Text(t["label"]), Num(t["current"]), Num(t["target"])));
        var slots = new List<PrinterMaterialSlot>();
        if (o["slots"] is JsonArray ss)
            foreach (var s in ss.OfType<JsonObject>())
                slots.Add(new(Text(s["label"]), Str(s["material"]), Str(s["name"]), Str(s["color"]), Int(s["remain"]), Bool(s["empty"]), Bool(s["active"])));
        var job = o["job"] as JsonObject ?? [];
        return new(temperatures, Str(job["state"]), Str(job["name"]), Int(job["percent"]), Int(job["layer"]), Int(job["layers"]), Int(job["remaining_minutes"]),
            Text(o["slots_title"]), slots, Str(o["firmware"]), nowUtc);
    }

    internal static string? Str(JsonNode? n) => n is JsonValue v ? (v.TryGetValue<string>(out var s) ? s : v.ToJsonString()) : null;

    internal static double? Num(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        if (v.TryGetValue<double>(out var d)) return d;
        if (v.TryGetValue<long>(out var l)) return l;
        return v.TryGetValue<string>(out var s) && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var p) ? p : null;
    }

    internal static int? Int(JsonNode? n) => Num(n) is { } d && d is >= int.MinValue and <= int.MaxValue ? (int)d : null;
    private static bool Bool(JsonNode? n) => n is JsonValue v && v.TryGetValue<bool>(out var b) && b;
}

/// <summary>The app's side of one plugin agent: start, the printer list the plugin pushes, connect with the stored credential or
/// one the user enters, the pushed read-only status, and the credential store (saved after a connection, dropped when the
/// printer refuses it). Pushes arrive on plugin threads; the UI marshals the events.</summary>
public sealed class PluginPrinterSession
{
    private readonly IPluginAgentChannel channel;
    private readonly SemaphoreSlim startGate = new(1, 1);
    private readonly object sync = new();
    private ImmutableArray<AgentPrinter> printers = [];
    private int connecting;

    /// <param name="connectionsWithheld">Null: this process's rule (<see cref="Upload.RealPrinterAccess.Withheld"/>).</param>
    public PluginPrinterSession(PluginAgentDeclaration declaration, IPluginAgentChannel channel, PrinterCredentialStore credentials, bool? connectionsWithheld = null)
    {
        Declaration = declaration; this.channel = channel; Credentials = credentials;
        ConnectionsWithheld = connectionsWithheld ?? Upload.RealPrinterAccess.Withheld;
    }

    /// <summary>A test instance without the opt-in (<see cref="Upload.RealPrinterAccess"/>): no printer of the plugin is connected,
    /// whatever its address (a printer reached through a cloud has none to judge), and the plugin never gets "connect". Its start
    /// (the discovery) and its setup actions run as in every process: they are the plugin's own code.</summary>
    public bool ConnectionsWithheld { get; }

    public PluginAgentDeclaration Declaration { get; }
    public PrinterCredentialStore Credentials { get; }
    public PluginAgentState State { get; private set; } = PluginAgentState.Idle;
    public PluginAgentSetup Setup { get; private set; } = PluginAgentSetup.Empty;
    public string? Error { get; private set; }
    public IReadOnlyList<AgentPrinter> Printers { get { lock (sync) return printers; } }
    public SavedAgentPrinter? Connected { get; private set; }
    public PrinterLinkState Connection { get; private set; }
    /// <summary>The connected printer's last pushed status, read again in the UI language of the moment each time it is asked for.</summary>
    public AgentPrinterStatus Status
    {
        get { lock (sync) return status is { } s ? AgentPrinterStatus.Parse(s.Raw, s.AtUtc, Declaration.Localize) : AgentPrinterStatus.Empty; }
    }
    private (JsonObject Raw, DateTime AtUtc)? status;
    public bool IsConnecting => Volatile.Read(ref connecting) != 0;
    public bool IsRemoved => State == PluginAgentState.Removed;

    public event Action? StateChanged;
    public event Action? PrintersChanged;
    public event Action? ConnectionChanged;
    public event Action? StatusChanged;

    /// <summary>Asks the plugin to start (its discovery). Safe to call again: no-op while it runs; retries after NeedsSetup / Failed.
    /// The plugin answers with its setup state and may change it later.</summary>
    public async Task StartAsync(CancellationToken ct)
    {
        await startGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (State is PluginAgentState.Ready or PluginAgentState.Starting or PluginAgentState.Removed) return;
            SetState(PluginAgentState.Starting, null, Setup);
            KernelResult<JsonNode?> started;
            try { started = await channel.CallAsync("start", null, ct).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                if (!IsRemoved) SetState(PluginAgentState.Idle, null, PluginAgentSetup.Empty);
                throw;
            }
            if (IsRemoved) return;
            if (!started.IsSuccess)
            {
                if (started.ErrorCode == ErrorCode.Cancelled) { SetState(PluginAgentState.Idle, null, PluginAgentSetup.Empty); ct.ThrowIfCancellationRequested(); return; }
                SetState(PluginAgentState.Failed, started.Message ?? started.ErrorCode.ToString(), Setup);
                return;
            }
            if (started.Value is JsonObject setup) ApplySetup(setup);
            else if (State == PluginAgentState.Starting) SetState(PluginAgentState.Ready, null, Setup);
        }
        finally { startGate.Release(); }
    }

    /// <summary>Connects with the credential. Refused credential: the stored one is dropped so the UI asks again. Success: the
    /// printer and its credential are saved and it becomes the printer reconnected next time.</summary>
    public async Task<PrinterConnectResult> ConnectAsync(AgentPrinter printer, string credential, CancellationToken ct)
    {
        if (ConnectionsWithheld) return new(PrinterConnectOutcome.Failed, Upload.RealPrinterAccess.RefusedText);
        if (State != PluginAgentState.Ready) return new(PrinterConnectOutcome.NotReady);
        if (string.IsNullOrWhiteSpace(credential)) return new(PrinterConnectOutcome.WrongCredential);
        if (Interlocked.Exchange(ref connecting, 1) != 0) return new(PrinterConnectOutcome.Busy);
        var code = credential.Trim();
        try
        {
            lock (sync)
            {
                status = null;
                Connected = new SavedAgentPrinter(printer.Id, printer.Name, printer.Model, printer.Address, null);
            }
            SetConnection(PrinterLinkState.Connecting);
            StatusChanged?.Invoke();
            var args = new JsonObject
            {
                ["printer"] = new JsonObject { ["id"] = printer.Id, ["name"] = printer.Name, ["model"] = printer.Model, ["address"] = printer.Address },
                ["credential"] = code,
            };
            var reply = await channel.CallAsync("connect", args, ct).ConfigureAwait(false);
            if (reply.ErrorCode == ErrorCode.Cancelled && ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            if (!reply.IsSuccess) { SetConnection(PrinterLinkState.Disconnected); return new(PrinterConnectOutcome.Failed, reply.Message ?? reply.ErrorCode.ToString()); }
            var (result, detail) = ReadConnectAnswer(reply.Value);
            switch (result)
            {
                case "connected":
                    Credentials.Save(new SavedAgentPrinter(printer.Id, printer.Name, printer.Model, printer.Address, code));
                    lock (sync) Connected = new SavedAgentPrinter(printer.Id, printer.Name, printer.Model, printer.Address, null);
                    SetConnection(PrinterLinkState.Connected);
                    return new(PrinterConnectOutcome.Connected);
                case "wrong_credential":
                    Credentials.ForgetCredential(printer.Id);
                    SetConnection(PrinterLinkState.Disconnected);
                    return new(PrinterConnectOutcome.WrongCredential, detail);
                case "timed_out":
                    SetConnection(PrinterLinkState.Disconnected);
                    return new(PrinterConnectOutcome.TimedOut, detail);
                default:
                    SetConnection(PrinterLinkState.Disconnected);
                    return new(PrinterConnectOutcome.Failed, detail ?? result);
            }
        }
        catch (OperationCanceledException)
        {
            await channel.CallAsync("disconnect", new JsonObject { ["printer"] = printer.Id }, CancellationToken.None).ConfigureAwait(false);
            SetConnection(PrinterLinkState.Disconnected);
            throw;
        }
        finally { Volatile.Write(ref connecting, 0); }
    }

    private static (string Result, string? Detail) ReadConnectAnswer(JsonNode? value) => value switch
    {
        JsonValue v when v.TryGetValue<string>(out var s) => (s, null),
        JsonArray a when a.Count > 0 => (AgentPrinterStatus.Str(a[0]) ?? "failed", a.Count > 1 ? AgentPrinterStatus.Str(a[1]) : null),
        JsonObject o => (AgentPrinterStatus.Str(o["result"]) ?? "failed", AgentPrinterStatus.Str(o["detail"])),
        _ => ("failed", "the plugin's connect answered nothing"),
    };

    public async Task<bool> RefreshAsync(CancellationToken ct) =>
        Connection == PrinterLinkState.Connected && Connected is { } c
        && (await channel.CallAsync("refresh", new JsonObject { ["printer"] = c.Id }, ct).ConfigureAwait(false)).IsSuccess;

    public async Task DisconnectAsync(CancellationToken ct)
    {
        if (Connected is not { } c) return;
        await channel.CallAsync("disconnect", new JsonObject { ["printer"] = c.Id }, ct).ConfigureAwait(false);
        SetConnection(PrinterLinkState.Disconnected);
    }

    /// <summary>Runs one of the plugin's setup actions. True in the value when the plugin wants a restart afterwards.</summary>
    public async Task<KernelResult<bool>> RunActionAsync(string action, CancellationToken ct)
    {
        var reply = await channel.CallAsync("action", new JsonObject { ["name"] = action }, ct).ConfigureAwait(false);
        if (!reply.IsSuccess) return new(reply.ErrorCode, false, reply.Message);
        var restart = reply.Value is JsonObject o && o["restart"] is JsonValue r && r.TryGetValue<bool>(out var b) && b;
        return new(ErrorCode.Success, restart);
    }

    public async Task StopAsync()
    {
        await startGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (IsRemoved) return;
            if (State != PluginAgentState.Idle) await channel.CallAsync("stop", null, CancellationToken.None).ConfigureAwait(false);
            lock (sync) printers = [];
            PrintersChanged?.Invoke();
            SetConnection(PrinterLinkState.Disconnected);
            SetState(PluginAgentState.Idle, null, PluginAgentSetup.Empty);
        }
        finally { startGate.Release(); }
    }

    public void MarkRemoved()
    {
        lock (sync) printers = [];
        Connected = null;
        PrintersChanged?.Invoke();
        SetConnection(PrinterLinkState.Disconnected);
        SetState(PluginAgentState.Removed, null, PluginAgentSetup.Empty);
    }

    // ---- pushes from the plugin (any thread) ----

    /// <summary>host.set_setup: {"state": "ready" | "setup" | "failed", "title", "detail", "info", "actions": [{"id", "label", "busy"}], "retry"};
    /// the texts are <see cref="PluginText"/>s.</summary>
    public void ApplySetup(JsonObject o)
    {
        if (IsRemoved) return;
        var localize = Declaration.Localize;
        var actions = new List<PluginAgentAction>();
        if (o["actions"] is JsonArray list)
            foreach (var a in list.OfType<JsonObject>())
                if (AgentPrinterStatus.Str(a["id"]) is { Length: > 0 } id)
                    actions.Add(new(id, a["label"] is null ? PluginText.Plain(id) : PluginText.Read(a["label"]), PluginText.Read(a["busy"]), localize));
        var setup = new PluginAgentSetup(PluginText.Read(o["title"]), PluginText.Read(o["detail"]), PluginText.Read(o["info"]),
            actions, o["retry"] is JsonValue r && r.TryGetValue<bool>(out var retry) && retry, localize);
        var state = AgentPrinterStatus.Str(o["state"]) switch
        {
            "ready" => PluginAgentState.Ready,
            "setup" => PluginAgentState.NeedsSetup,
            "failed" => PluginAgentState.Failed,
            _ => State == PluginAgentState.Starting ? PluginAgentState.Ready : State,
        };
        if (state != PluginAgentState.Ready && Connection != PrinterLinkState.Disconnected) SetConnection(PrinterLinkState.Lost);
        SetState(state, null, setup);
    }

    /// <summary>host.set_printers: the full list [{"id", "name", "model", "address", "detail"}] (sorted by name here).</summary>
    public void ApplyPrinters(JsonArray list)
    {
        if (IsRemoved) return;
        var read = list.OfType<JsonObject>()
            .Select(p => new AgentPrinter(AgentPrinterStatus.Str(p["id"]) ?? "", AgentPrinterStatus.Str(p["name"]) ?? "", AgentPrinterStatus.Str(p["model"]) ?? "",
                AgentPrinterStatus.Str(p["address"]) ?? "", PluginText.Read(p["detail"]), Declaration.Localize))
            .Where(p => p.Id.Length > 0)
            .GroupBy(p => p.Id, StringComparer.Ordinal).Select(g => g.Last() with { Name = g.Last().Name.Length > 0 ? g.Last().Name : g.Key })
            .OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(p => p.Id, StringComparer.Ordinal)
            .ToImmutableArray();
        bool changed;
        lock (sync) { changed = !read.SequenceEqual(printers); printers = read; }
        if (changed) PrintersChanged?.Invoke();
    }

    /// <summary>host.set_connection: "lost" (or "disconnected") for the connected printer. Ignored while a connect runs (its
    /// answer decides) and for other printers.</summary>
    public void ApplyConnection(string printerId, string state)
    {
        if (IsRemoved || IsConnecting || Connected?.Id != printerId) return;
        SetConnection(state switch { "connected" => PrinterLinkState.Connected, "disconnected" => PrinterLinkState.Disconnected, _ => PrinterLinkState.Lost });
    }

    public void ApplyStatus(string printerId, JsonObject status, DateTime? nowUtc = null)
    {
        if (IsRemoved || Connected?.Id != printerId || Connection == PrinterLinkState.Disconnected) return;
        lock (sync) this.status = (status, nowUtc ?? DateTime.UtcNow);
        StatusChanged?.Invoke();
    }

    private void SetState(PluginAgentState state, string? error, PluginAgentSetup setup)
    {
        State = state; Error = error; Setup = setup;
        StateChanged?.Invoke();
    }

    private void SetConnection(PrinterLinkState state)
    {
        if (Connection == state) return;
        Connection = state;
        ConnectionChanged?.Invoke();
    }
}
