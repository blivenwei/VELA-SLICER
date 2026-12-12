using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Vela.Application.OnlineModels;
using Vela.Contracts;
using Vela.Desktop.Plugins;
using Vela.Desktop.Web;

namespace Vela.Desktop.PluginUi;

/// <summary>
/// Shared by every page, dialog and call of one plugin instance: HTTP clients by user agent (30 s time-out), the picture cache,
/// the sign-in (token encrypted for the Windows user in plugin-data\&lt;id&gt;\account.bin) and ctx.storage.
/// Thread-safe: plugin threads and the UI thread use it.
/// </summary>
internal sealed class PluginSourceContext
{
    internal const string DefaultUserAgent = "SnapmakerOrca/2.5";
    private static readonly ConditionalWeakTable<PluginInstance, PluginSourceContext> contexts = new();
    private readonly object gate = new();
    private readonly Dictionary<string, (HttpClient Http, OnlineImages Images)> clients = new(StringComparer.Ordinal);
    private readonly OnlineAccountStore store;
    private readonly string storagePath, signedOutPath;
    private bool loaded, checkedProfile;
    private string? token, nickname, avatar;

    /// <summary>Test seam: the handler of new HTTP clients (recorded answers instead of the network).</summary>
    internal static Func<HttpMessageHandler>? TestHandler { get; set; }

    private PluginSourceContext(PluginInstance instance, string userData)
    {
        Instance = instance;
        var data = Path.Combine(userData, "plugin-data", instance.Entry.Id);
        store = new OnlineAccountStore(Path.Combine(data, "account.bin"));
        storagePath = Path.Combine(data, "storage.json");
        signedOutPath = Path.Combine(data, "signed-out");
    }

    /// <summary>The user signed out and has not signed in since: the next web sign-in first forgets the site's cookies.</summary>
    internal bool SignedOutByUser => File.Exists(signedOutPath);

    private void MarkSignedOut(bool on)
    {
        try
        {
            if (on) { Directory.CreateDirectory(Path.GetDirectoryName(signedOutPath)!); File.WriteAllText(signedOutPath, ""); }
            else if (File.Exists(signedOutPath)) File.Delete(signedOutPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Instance.Entry.Log.Warning(Plugins.PluginLog.L("The sign-out mark could not be written."), ex.Message); }
    }

    internal static PluginSourceContext For(PluginInstance instance, string userData) => contexts.GetValue(instance, i => new PluginSourceContext(i, userData));

    internal PluginInstance Instance { get; }

    internal Vela.Application.OnlineModels.SignInGuard Guard => guard ??= new(Instance.Entry.Id);
    private Vela.Application.OnlineModels.SignInGuard? guard;

    internal static string Language => LocalText.Current.Language.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? "zh" : "en";

    internal event Action? AccountChanged;

    internal string UserAgent(string? component = null) =>
        Instance.Manifest.HomeSources.FirstOrDefault(s => component is null || s.Id == component)?.UserAgent is { Length: > 0 } ua ? ua : DefaultUserAgent;

    internal HttpClient Http(string userAgent) => Client(userAgent).Http;

    internal OnlineImages Images(string userAgent) => Client(userAgent).Images;

    private (HttpClient Http, OnlineImages Images) Client(string userAgent)
    {
        lock (gate)
        {
            // Tests: a client per request on the handler of the moment (recorded answers change between cases).
            if (TestHandler is { } handler)
            {
                var test = new HttpClient(handler(), disposeHandler: false) { Timeout = TimeSpan.FromSeconds(30) };
                test.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", userAgent);
                return (test, new OnlineImages(test));
            }
            if (clients.TryGetValue(userAgent, out var found)) return found;
            var http = new HttpClient();
            http.Timeout = TimeSpan.FromSeconds(30);
            if (!http.DefaultRequestHeaders.UserAgent.TryParseAdd(userAgent)) http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", userAgent);
            var pair = (http, new OnlineImages(http));
            clients[userAgent] = pair;
            return pair;
        }
    }

    // ---- account ----

    internal string? Token
    {
        get
        {
            lock (gate)
            {
                if (!loaded) { token = store.Load(); loaded = true; }
                return string.IsNullOrEmpty(token) ? null : token;
            }
        }
    }

    internal KernelResult SaveToken(string value)
    {
        KernelResult saved;
        lock (gate)
        {
            token = value; loaded = true; nickname = null; avatar = null; checkedProfile = false;
            saved = store.Save(value);
        }
        MarkSignedOut(false);
        if (!saved.IsSuccess) Instance.Entry.Log.Warning(Plugins.PluginLog.L("The sign-in could not be saved."), saved.Message);
        AccountChanged?.Invoke();
        return new(ErrorCode.Success);
    }

    /// <summary>Signs out; with <paramref name="only"/> only when that is the saved token (compared and cleared at once).</summary>
    internal KernelResult ClearToken(string? only = null)
    {
        KernelResult cleared;
        lock (gate)
        {
            if (only is not null && Token != only) return new(ErrorCode.Success);
            token = null; loaded = true; nickname = null; avatar = null; checkedProfile = false; cleared = store.Clear();
        }
        if (!cleared.IsSuccess) Instance.Entry.Log.Warning(Plugins.PluginLog.L("The sign-in could not be deleted."), cleared.Message);
        if (only is null) MarkSignedOut(true);   // the user's own sign-out (a rejected old token is cleared with only)
        AccountChanged?.Invoke();
        return new(ErrorCode.Success);
    }

    internal void SetProfile(string name, string picture, string? only = null)
    {
        lock (gate) { if (Token is null || only is not null && Token != only) return; nickname = name; avatar = picture; checkedProfile = true; }
        AccountChanged?.Invoke();
    }

    internal JsonObject AccountJson()
    {
        lock (gate)
        {
            var signedIn = Token is not null;
            return new JsonObject { ["signed_in"] = signedIn, ["nickname"] = signedIn ? nickname ?? "" : "", ["avatar"] = signedIn ? avatar ?? "" : "", ["checked"] = signedIn && checkedProfile };
        }
    }

    // ---- storage ----

    internal string? StorageGet(string key)
    {
        lock (gate)
        {
            var all = ReadStorage(out _);
            return all is not null && all.TryGetPropertyValue(key, out var v) ? v?.ToJsonString() : null;
        }
    }

    internal KernelResult StorageSet(string key, string json)
    {
        lock (gate)
        {
            try
            {
                // A file that cannot be read now is not overwritten (that would lose its other values).
                if (ReadStorage(out var problem) is not { } all) return new(ErrorCode.IoError, "storage.json not read: " + problem);
                if (json.Length == 0) all.Remove(key);
                else all[key] = JsonNode.Parse(json);
                Directory.CreateDirectory(Path.GetDirectoryName(storagePath)!);
                var temporary = storagePath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
                File.WriteAllText(temporary, all.ToJsonString());
                File.Move(temporary, storagePath, overwrite: true);
                return new(ErrorCode.Success);
            }
            catch (JsonException ex) { return new(ErrorCode.InvalidArgument, ex.Message); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(ErrorCode.IoError, ex.Message); }
        }
    }

    /// <summary>The stored values; null when the file exists but cannot be read now. A file that is not a JSON object is kept
    /// aside as storage.json.broken-&lt;time&gt; and the store starts empty.</summary>
    private JsonObject? ReadStorage(out string? problem)
    {
        problem = null;
        string text;
        try
        {
            if (!File.Exists(storagePath)) return new JsonObject();
            text = File.ReadAllText(storagePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { problem = ex.Message; return null; }
        try { if (JsonNode.Parse(text) is JsonObject o) return o; }
        catch (JsonException) { }
        try
        {
            File.Move(storagePath, storagePath + ".broken-" + DateTime.Now.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..6], overwrite: false);
            Instance.Entry.Log.Warning(Plugins.PluginLog.L("The plugin's stored data was damaged; it starts empty (the old file is kept)."), "storage.json was not a JSON object.");
            return new JsonObject();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { problem = ex.Message; return null; }
    }

    // ---- HTTP (ctx.http) ----

    /// <summary>
    /// One request for ctx.http (the caller waits on its own thread): every HTTP status is answered; network errors and
    /// time-outs fail with IoError tagged [network] / [timeout], cancellation with Cancelled.
    /// </summary>
    internal async Task<KernelResult<JsonObject>> SendAsync(string userAgent, string method, string url, IReadOnlyDictionary<string, string> headers,
        string body, string bodyKind, double timeoutSeconds, bool binary, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
            return new(ErrorCode.InvalidArgument, null, "ctx.http takes http(s) addresses only.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds <= 0 ? 30 : timeoutSeconds, 1, 600)));
        try
        {
            using var request = new HttpRequestMessage(new HttpMethod(method.Length > 0 ? method : "GET"), uri);
            if (bodyKind == "json") request.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
            else if (bodyKind == "text") request.Content = new StringContent(body, System.Text.Encoding.UTF8);
            else if (bodyKind == "base64") request.Content = new ByteArrayContent(Convert.FromBase64String(body));
            foreach (var (name, value) in headers)
            {
                if (name.Equals("Accept-Language", StringComparison.OrdinalIgnoreCase) && StringWithQualityHeaderValue.TryParse(value, out var language))
                { request.Headers.AcceptLanguage.Add(language); continue; }
                if (!request.Headers.TryAddWithoutValidation(name, value)) request.Content?.Headers.TryAddWithoutValidation(name, value);
            }
            using var response = await Http(userAgent).SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token).ConfigureAwait(false);
            var answer = new JsonObject { ["status"] = (int)response.StatusCode };
            var heads = new JsonObject();
            foreach (var h in response.Headers.Concat(response.Content.Headers)) heads[h.Key] = string.Join(", ", h.Value);
            answer["headers"] = heads;
            if (binary) answer["base64"] = Convert.ToBase64String(await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false));
            else answer["text"] = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            return new(ErrorCode.Success, answer);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return new(ErrorCode.Cancelled, null); }
        catch (OperationCanceledException ex) { return new(ErrorCode.IoError, null, OnlineModelHelpers.Tagged(ex)); }
        catch (HttpRequestException ex) { return new(ErrorCode.IoError, null, OnlineModelHelpers.Tagged(ex)); }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException or ArgumentException or IOException)
        { return new(ErrorCode.InvalidArgument, null, ex.GetType().Name + ": " + ex.Message); }
    }
}

internal sealed record PluginDownloadRequest(string Url, string Name, IReadOnlyDictionary<string, string> Headers, string Kind)
{
    internal static PluginDownloadRequest? From(JsonNode? result)
    {
        if (result is not JsonObject o || o["$download"] is not JsonObject d) return null;
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (d["headers"] is JsonObject h) foreach (var (k, v) in h) if (v is JsonValue value && value.TryGetValue<string>(out var text)) headers[k] = text;
        return new((string?)d["url"] ?? "", (string?)d["name"] ?? "", headers, (string?)d["kind"] ?? "profile");
    }
}

/// <summary>
/// "Download and Open" of a library plugin: the name is reserved in the Home download folder (a print profile always ends in
/// .3mf), the file downloads behind the main window's busy card through the source's HTTP client and opens like a recent file.
/// One at a time: while one runs another is refused with Busy, which the plugin gets as its failure.
/// </summary>
internal static class PluginLibraryDownloads
{
    internal const string BusyText = "A download is already running.";

    internal static (KernelResult Result, Task Done) Start(UiSession session, PluginDownloadRequest request)
    {
        if (!Uri.TryCreate(request.Url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            return (new(ErrorCode.InvalidArgument, "Downloads take https addresses only."), Task.CompletedTask);
        if (session.Window.Services.ModelDownloadBusy)
        {
            session.Window.Services.Notify(LocalText.Get(BusyText));
            session.Instance.Entry.Log.Warning(Plugins.PluginLog.L(BusyText), "download of " + request.Url + " refused: another download is still running.");
            return (new(ErrorCode.Busy, BusyText), Task.CompletedTask);
        }
        string path;
        try
        {
            var folder = session.Window.Services.DownloadFolder();
            Directory.CreateDirectory(folder);
            var name = request.Name.Length > 0 ? request.Name : Path.GetFileName(uri.LocalPath);
            if (name.Length == 0) name = "model";
            if (request.Kind == "profile" && !name.EndsWith(".3mf", StringComparison.OrdinalIgnoreCase)) name += ".3mf";
            path = Reserve(folder, name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            session.Instance.Entry.Log.Warning(Plugins.PluginLog.L("The download folder is not available."), ex.Message);
            return (new(ErrorCode.IoError, ex.Message), Task.CompletedTask);
        }
        var http = session.Source.Http(session.Source.UserAgent(session.Component.Id));
        var log = session.Instance.Entry.Log;
        var download = new ModelFileDownload(path, async (report, ct) =>
        {
            KernelResult saved;
            try { saved = await SaveAsync(http, request, path, report, ct); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { saved = new(ErrorCode.IoError, ex.Message); }
            if (!saved.IsSuccess)
            {
                TryDeleteEmpty(path);
                if (saved.ErrorCode != ErrorCode.Cancelled) log.Warning(Plugins.PluginLog.L("The download of {0} failed (code {1}).", Path.GetFileName(path), (int)saved.ErrorCode), saved.Message);
            }
            return saved;
        }, () => TryDeleteEmpty(path));
        return (new(ErrorCode.Success), session.Window.Services.OpenModelAsync(download));
    }

    private static async Task<KernelResult> SaveAsync(HttpClient http, PluginDownloadRequest request, string path, IProgress<double>? progress, CancellationToken ct)
    {
        if (request.Headers.Count == 0) return await OnlineModelHelpers.SaveAsync(http, request.Url, path, progress, ct);
        var part = path + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            using var message = new HttpRequestMessage(HttpMethod.Get, request.Url);
            foreach (var (k, v) in request.Headers) message.Headers.TryAddWithoutValidation(k, v);
            using var response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return new(OnlineModelHelpers.FailureCode((int)response.StatusCode), OnlineModelHelpers.Tagged((int)response.StatusCode, "Download failed: HTTP " + (int)response.StatusCode));
            var total = response.Content.Headers.ContentLength;
            await using (var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var target = File.Create(part))
            {
                var buffer = new byte[81920];
                long done = 0;
                int n;
                while ((n = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                    done += n;
                    if (total is > 0) progress?.Report((double)done / total.Value);
                }
            }
            File.Move(part, path, overwrite: true);
            return new(ErrorCode.Success);
        }
        catch (OperationCanceledException ex) { TryDelete(part); return ct.IsCancellationRequested ? new(ErrorCode.Cancelled) : new(ErrorCode.IoError, OnlineModelHelpers.Tagged(ex)); }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException) { TryDelete(part); return new(ErrorCode.IoError, OnlineModelHelpers.Tagged(ex)); }
    }

    /// <summary>A free name, reserved with an empty file so a parallel download picks another one.</summary>
    private static string Reserve(string folder, string name)
    {
        for (var attempt = 0; ; attempt++)
        {
            var path = HomePage.UniquePath(folder, name);
            try { using (new FileStream(path, FileMode.CreateNew, FileAccess.Write)) { } return path; }
            catch (IOException) when (attempt < 20 && File.Exists(path)) { }
        }
    }

    private static void TryDeleteEmpty(string path)
    {
        try { if (File.Exists(path) && new FileInfo(path).Length == 0) File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
