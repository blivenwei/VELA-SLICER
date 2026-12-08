using System.Text.Json;
using System.Text.Json.Nodes;
using Vela.Application.Device.Agents;
using Vela.Contracts;
using Vela.Desktop.PluginUi;

namespace Vela.Desktop.Plugins;

/// <summary>What an agent's action call may ask of the window: a yes / no question and the progress of its busy card. Tests fake it.</summary>
internal interface IPluginAgentUi
{
    Task<bool> ConfirmAsync(PluginPrinterSession session, string text, string yes, CancellationToken ct);
    void Progress(PluginPrinterSession session, double fraction);
}

/// <summary>
/// The printer agents of loaded plugins (as upstream NetworkAgentFactory::register_python_printer_agent): each is registered as a
/// <see cref="PluginPrinterAgent"/> driven through <see cref="PluginAgentChannel"/>; when the plugin is turned off, uninstalled,
/// updated or reloaded, its agents are stopped and removed before its modules go.
/// </summary>
internal static class PluginPrinterAgents
{
    private static readonly object gate = new();
    private static readonly Dictionary<PluginInstance, List<PluginPrinterAgent>> attached = [];

    internal static TimeSpan StopTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Registers the agents of a freshly loaded instance. <paramref name="registered"/> are the agent ids the import
    /// registered with @printer_agent. Fails (nothing registered) when a declared agent has no class or its id is taken.</summary>
    internal static KernelResult Attach(PluginHost host, PluginInstance instance, IReadOnlyList<string> registered)
    {
        var specs = instance.Manifest.PrinterAgents;
        foreach (var extra in registered.Where(r => specs.All(s => s.Id != r)))
            instance.Entry.Log.Warning(PluginLog.L("A printer agent is registered that plugin.json does not declare."), extra);
        if (specs.Count == 0) return new(ErrorCode.Success);
        if (specs.FirstOrDefault(s => !registered.Contains(s.Id, StringComparer.Ordinal)) is { } missing)
            return new(ErrorCode.ConfigurationInvalid, "component " + missing.Id + " declares a printer agent but no @printer_agent(\"" + missing.Id + "\") class is registered.");
        var agents = new List<PluginPrinterAgent>();
        var data = host.DataDirectory(instance.Entry.Id);
        foreach (var spec in specs)
        {
            var capabilities = spec.Capabilities.Aggregate(PrinterCapabilities.None, (all, c) => all | PluginAgentCapabilityNames.Known[c]);
            // The texts stay as declared and are looked up when shown: a language switch must not leave them in the old language.
            var strings = instance.Strings;
            var declaration = new PluginAgentDeclaration(spec.Id, instance.Entry.Id, instance.Manifest.Version, spec.Name, spec.Description, spec.Section,
                capabilities, spec.CredentialLabel, spec.CredentialHint, spec.CredentialNote, strings.Text);
            PluginPrinterAgent? agent = null;
            var channel = new PluginAgentChannel(host, instance, spec.Id, () => agent!.Session);
            agent = new PluginPrinterAgent(declaration, channel, new PrinterCredentialStore(Path.Combine(data, PrinterCredentialStore.FileName(spec.Id))));
            var created = agent;
            if (!host.Agents.Register(agent.Info, () => created))
            {
                foreach (var done in agents) host.Agents.Unregister(done.Info.Id);
                return new(ErrorCode.ConfigurationInvalid, "printer agent id " + spec.Id + " is already registered (by the app or another plugin).");
            }
            agents.Add(agent);
            instance.Entry.Log.Info(PluginLog.L("Printer agent {0} registered", spec.Id), "printer agent " + spec.Id + " registered");
        }
        lock (gate) attached[instance] = agents;
        return new(ErrorCode.Success);
    }

    internal static void Detach(PluginHost host, PluginInstance instance)
    {
        List<PluginPrinterAgent>? agents;
        lock (gate) { if (!attached.Remove(instance, out agents)) return; }
        foreach (var agent in agents)
        {
            var started = agent.Session.State != PluginAgentState.Idle;
            agent.Session.MarkRemoved();
            host.Agents.Unregister(agent.Info.Id);
            if (!started) continue;
            try
            {
                using var limit = new CancellationTokenSource(StopTimeout);
                var stopped = new PluginAgentChannel(host, instance, agent.Info.Id, () => agent.Session).CallAsync("stop", null, limit.Token).GetAwaiter().GetResult();
                if (!stopped.IsSuccess) instance.Entry.Log.Warning(PluginLog.L("The printer agent did not stop cleanly."), agent.Info.Id + ": " + stopped.Message);
            }
            catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException)
            { instance.Entry.Log.Warning(PluginLog.L("The printer agent did not stop cleanly."), agent.Info.Id + ": " + ex.Message); }
        }
    }

    internal static IReadOnlyList<PluginPrinterAgent> Of(PluginInstance instance) { lock (gate) return attached.TryGetValue(instance, out var list) ? list.ToArray() : []; }
}

/// <summary>Calls one method of a plugin's agent object on a thread of its own. Cancelling stops waiting at once; the Python call
/// ends on its own and its later host requests are refused. The start call's host lives as long as the plugin instance.</summary>
internal sealed class PluginAgentChannel(PluginHost host, PluginInstance instance, string agentId, Func<PluginPrinterSession> session) : IPluginAgentChannel
{
    public async Task<KernelResult<JsonNode?>> CallAsync(string method, JsonObject? args, CancellationToken ct)
    {
        if (!instance.TryEnter()) return new(ErrorCode.Cancelled, null, "the plugin was turned off");
        CancellationTokenSource linked;
        try { linked = CancellationTokenSource.CreateLinkedTokenSource(instance.Life.Token, ct); }
        catch (ObjectDisposedException) { instance.Exit(); return new(ErrorCode.Cancelled, null, "the plugin was turned off"); }
        var bridge = new PluginAgentBridge(host, instance, session(), method == "start" ? instance.Life.Token : linked.Token);
        var info = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["language"] = PluginSourceContext.Language, ["plugin_id"] = instance.Entry.Id, ["agent_id"] = agentId,
            ["data_dir"] = host.DataDirectory(instance.Entry.Id), ["plugin_dir"] = instance.Directory,
        });
        var argsJson = (args ?? []).ToJsonString();
        var cancelled = new TaskCompletionSource<PythonAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = linked.Token.Register(() => cancelled.TrySetResult(PythonAnswer.Failed(ErrorCode.Cancelled, "cancelled")));
        var call = Task.Factory.StartNew(() =>
        {
            try { return PluginPython.Call("agent_call", instance.Package, agentId, method, info, argsJson, bridge); }
            finally { instance.Exit(); }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var answer = await (await Task.WhenAny(call, cancelled.Task).ConfigureAwait(false)).ConfigureAwait(false);
        registration.Dispose();
        _ = call.ContinueWith(_ => { if (method != "start") bridge.End(); linked.Dispose(); }, TaskScheduler.Default);
        if (!answer.Ok)
        {
            if (answer.Code != ErrorCode.Cancelled)
                instance.Entry.Log.Error(PluginLog.L("The {0} handler of {1} failed (code {2}).", method, agentId, (int)answer.Code), answer.Detail + (answer.Trace.Length > 0 ? "\n" + answer.Trace.TrimEnd() : ""));
            return new(answer.Code, null, answer.Detail);
        }
        JsonNode? value = null;
        try { if (answer.Value.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)) value = JsonNode.Parse(answer.Value.GetRawText()); }
        catch (JsonException) { }
        return new(ErrorCode.Success, value);
    }
}

/// <summary>
/// The object a printer agent's host talks to. Strings in, JSON text out, like <see cref="PluginCallBridge"/>. Pushes go to the
/// agent's <see cref="PluginPrinterSession"/>; after the call ended every request is refused with Cancelled. Waits run without the GIL.
/// </summary>
public sealed class PluginAgentBridge
{
    private readonly PluginHost host;
    private readonly PluginInstance instance;
    private readonly PluginPrinterSession session;
    private readonly CancellationToken ct;
    private readonly PluginSourceContext source;

    internal PluginAgentBridge(PluginHost host, PluginInstance instance, PluginPrinterSession session, CancellationToken ct)
    {
        this.host = host; this.instance = instance; this.session = session; this.ct = ct;
        source = PluginSourceContext.For(instance, host.UserData);
    }

    internal const long MaxDownloadBytes = 1024L * 1024 * 1024;

    private static string Ok(object? value = null) => JsonSerializer.Serialize(new { ok = true, value });
    private static string Fail(ErrorCode code, string? detail) => JsonSerializer.Serialize(new { ok = false, code = (int)code, detail = detail ?? "" });
    private static string From(KernelResult result) => result.IsSuccess ? Ok() : Fail(result.ErrorCode, result.Message);
    private volatile bool ended;
    private bool Gone => ended || ct.IsCancellationRequested;

    internal void End() => ended = true;
    private static string Refused() => Fail(ErrorCode.Cancelled, "cancelled");
    private T Wait<T>(Func<Task<T>> start) => PluginPython.WithoutGil(() => start().GetAwaiter().GetResult());

    public bool Cancelled() => Gone;

    public string Http(string method, string url, string headersJson, string body, string bodyKind, double timeout, bool binary)
    {
        if (Gone) return Refused();
        Dictionary<string, string> headers;
        try { headers = JsonSerializer.Deserialize<Dictionary<string, string>>(string.IsNullOrEmpty(headersJson) ? "{}" : headersJson) ?? []; }
        catch (JsonException ex) { return Fail(ErrorCode.InvalidArgument, "headers: " + ex.Message); }
        var answer = Wait(() => source.SendAsync(PluginSourceContext.DefaultUserAgent, method ?? "GET", url ?? "", headers, body ?? "", bodyKind ?? "", timeout, binary, ct));
        return answer.IsSuccess ? JsonSerializer.Serialize(new { ok = true, value = answer.Value }) : Fail(answer.ErrorCode, answer.Message);
    }

    public string Sleep(double seconds)
    {
        if (Gone) return Refused();
        var cancelled = PluginPython.WithoutGil(() => ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(Math.Clamp(seconds * PluginCallBridge.SleepScale, 0, 3600))));
        return cancelled ? Refused() : Ok();
    }

    public string StorageGet(string key) => Ok(source.StorageGet(key ?? ""));

    public string StorageSet(string key, string json) => Gone ? Refused() : From(source.StorageSet(key ?? "", json ?? ""));

    public string Translate(string text, string argsJson)
    {
        var shown = instance.Strings.Text(text ?? "");
        try
        {
            var args = JsonSerializer.Deserialize<string[]>(string.IsNullOrEmpty(argsJson) ? "[]" : argsJson) ?? [];
            for (var i = 0; i < args.Length; i++) shown = shown.Replace("%" + (i + 1) + "%", args[i], StringComparison.Ordinal).Replace("{" + i + "}", args[i], StringComparison.Ordinal);
        }
        catch (JsonException) { }
        return Ok(shown);
    }

    // ---- pushes ----

    public string Setup(string json)
    {
        if (Gone) return Refused();
        try { if (JsonNode.Parse(json) is JsonObject o) { session.ApplySetup(o); return Ok(); } }
        catch (JsonException ex) { return Fail(ErrorCode.InvalidArgument, ex.Message); }
        return Fail(ErrorCode.InvalidArgument, "set_setup takes an object.");
    }

    public string Printers(string json)
    {
        if (Gone) return Refused();
        try { if (JsonNode.Parse(json) is JsonArray a) { session.ApplyPrinters(a); return Ok(); } }
        catch (JsonException ex) { return Fail(ErrorCode.InvalidArgument, ex.Message); }
        return Fail(ErrorCode.InvalidArgument, "set_printers takes a list.");
    }

    public string Connection(string printerId, string state)
    {
        if (Gone) return Refused();
        session.ApplyConnection(printerId ?? "", state ?? "");
        return Ok();
    }

    public string Status(string printerId, string json)
    {
        if (Gone) return Refused();
        try { if (JsonNode.Parse(json) is JsonObject o) { session.ApplyStatus(printerId ?? "", o); return Ok(); } }
        catch (JsonException ex) { return Fail(ErrorCode.InvalidArgument, ex.Message); }
        return Fail(ErrorCode.InvalidArgument, "set_status takes an object.");
    }

    // ---- action calls ----

    public string Confirm(string text, string yes)
    {
        if (Gone) return Refused();
        if (host.AgentUi is not { } ui) return Fail(ErrorCode.Unsupported, "no window to ask in.");
        try { return Ok(Wait(() => ui.ConfirmAsync(session, instance.Strings.Text(text ?? ""), instance.Strings.Text(string.IsNullOrEmpty(yes) ? "@OK" : yes), ct))); }
        catch (OperationCanceledException) { return Refused(); }
    }

    public string Progress(double fraction)
    {
        if (Gone) return Refused();
        host.AgentUi?.Progress(session, Math.Clamp(double.IsFinite(fraction) ? fraction : 0, 0, 1));
        return Ok();
    }

    /// <summary>host.download: an https file into the plugin's data folder, through the app's HTTP client, with progress; written beside
    /// its target first and moved in when complete.</summary>
    public string DownloadFile(string url, string path, string headersJson)
    {
        if (Gone) return Refused();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return Fail(ErrorCode.InvalidArgument, "host.download takes https addresses only.");
        var data = Path.GetFullPath(host.DataDirectory(instance.Entry.Id));
        if (string.IsNullOrWhiteSpace(path) || !PluginManifest.SafeRelative(path)) return Fail(ErrorCode.InvalidArgument, "the path must stay inside the plugin's data folder.");
        var target = Path.GetFullPath(Path.Combine(data, path));
        if (!target.StartsWith(data + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return Fail(ErrorCode.InvalidArgument, "the path must stay inside the plugin's data folder.");
        Dictionary<string, string> headers;
        try { headers = JsonSerializer.Deserialize<Dictionary<string, string>>(string.IsNullOrEmpty(headersJson) ? "{}" : headersJson) ?? []; }
        catch (JsonException ex) { return Fail(ErrorCode.InvalidArgument, "headers: " + ex.Message); }
        var result = Wait(() => DownloadAsync(uri, target, headers));
        return result.IsSuccess ? Ok(target) : Fail(result.ErrorCode, result.Message);
    }

    private async Task<KernelResult> DownloadAsync(Uri uri, string target, IReadOnlyDictionary<string, string> headers)
    {
        var partial = target + ".part";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            foreach (var (name, value) in headers) request.Headers.TryAddWithoutValidation(name, value);
            using var response = await source.Http(PluginSourceContext.DefaultUserAgent).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return new(ErrorCode.IoError, "HTTP " + (int)response.StatusCode + " from " + uri.Host);
            var total = response.Content.Headers.ContentLength;
            if (total > MaxDownloadBytes) return new(ErrorCode.InvalidArgument, "the file is larger than " + MaxDownloadBytes / (1024 * 1024) + " MB.");
            await using (var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var output = File.Create(partial))
            {
                var buffer = new byte[81920]; long done = 0; int read;
                while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    done += read;
                    if (done > MaxDownloadBytes) return new(ErrorCode.InvalidArgument, "the file is larger than " + MaxDownloadBytes / (1024 * 1024) + " MB.");
                    await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    if (total is > 0) host.AgentUi?.Progress(session, Math.Min(1.0, (double)done / total.Value));
                }
            }
            File.Move(partial, target, overwrite: true);
            return new(ErrorCode.Success);
        }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled, "cancelled"); }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException) { return new(ErrorCode.IoError, ex.Message); }
        finally { try { if (File.Exists(partial)) File.Delete(partial); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
    }
}
