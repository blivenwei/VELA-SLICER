using System.Text.Json;
using System.Text.Json.Nodes;
using Vela.Contracts;
using Vela.Desktop.PluginUi;

namespace Vela.Desktop.Plugins;

/// <summary>What a plugin call may ask of the app (implemented by the web source view); every request checks the call's
/// cancellation on the UI thread first.</summary>
internal interface IPluginCallServices
{
    Task<KernelResult> DownloadAsync(PluginInstance instance, string url, string name, IReadOnlyDictionary<string, string> headers, CancellationToken ct);
    Task<KernelResult> NotifyAsync(string text, CancellationToken ct);
    Task<KernelResult<IReadOnlyList<string>>> ChooseAsync(IReadOnlyList<string> items, string title, CancellationToken ct);
}

/// <summary>What a page or dialog handler call may ask of its page. Each request is checked on the UI thread against the call's
/// cancellation and generation first (<see cref="UiSession"/>).</summary>
internal interface IPluginUiServices
{
    Task<KernelResult<JsonNode?>> CommitAsync(PluginUiCall call, JsonArray ops);
    Task<KernelResult<JsonNode?>> ResetAsync(PluginUiCall call, IReadOnlyList<string> keys);
    Task<KernelResult<string?>> OpenAsync(PluginUiCall call, string layout, string stateJson, bool fromItem);
    Task<KernelResult<bool>> CloseAsync(PluginUiCall call, string resultJson);
    Task<KernelResult<bool>> PostAsync(PluginUiCall call, string view, string dataJson);
    Task<KernelResult<bool>> ConfirmAsync(PluginUiCall call, string text, string yes);
    Task<KernelResult<string?>> SignInWebAsync(PluginUiCall call, JsonObject options, string callback);
    Task<KernelResult<string?>> SignInFormAsync(PluginUiCall call, JsonObject options, string callback);
    Task<KernelResult<bool>> SetAppAsync(PluginUiCall call, string key, JsonNode? value);
}

/// <summary>
/// The object a plugin call's ctx talks to (slicer._runtime.Context). Strings in, JSON text out, so no .NET object other than this
/// one reaches Python. Every waiting function releases the GIL and takes it back on the same thread; after cancellation every
/// request is refused with Cancelled.
/// </summary>
public sealed class PluginCallBridge
{
    private readonly PluginInstance instance;
    private readonly string component;
    private readonly IPluginCallServices services;
    private readonly string? workDirectory;
    private readonly CancellationToken ct;
    private readonly PluginSourceContext source;
    private readonly IPluginUiServices? ui;
    private readonly PluginUiCall? call;

    internal PluginCallBridge(PluginInstance instance, string component, IPluginCallServices services, string? workDirectory, CancellationToken ct,
        PluginSourceContext source, IPluginUiServices? ui = null, PluginUiCall? call = null)
    {
        this.instance = instance; this.component = component; this.services = services; this.workDirectory = workDirectory; this.ct = ct;
        this.source = source; this.ui = ui; this.call = call;
    }

    internal CancellationToken Token => ct;

    private static string Ok(object? value = null) => JsonSerializer.Serialize(new { ok = true, value });
    private static string Fail(ErrorCode code, string? detail) => JsonSerializer.Serialize(new { ok = false, code = (int)code, detail = detail ?? "" });
    private static string From(KernelResult result) => result.IsSuccess ? Ok() : Fail(result.ErrorCode, result.Message);

    private string Refused()
    {
        instance.Entry.Log.Detail("dropped a request of a cancelled call (" + component + ")");
        return Fail(ErrorCode.Cancelled, "cancelled");
    }

    private T Wait<T>(Func<Task<T>> start) => PluginPython.WithoutGil(() => start().GetAwaiter().GetResult());

    public bool Cancelled() => ct.IsCancellationRequested;

    // ---- every call: http, sleep, account, storage ----

    public string Http(string method, string url, string headersJson, string body, string bodyKind, double timeout, bool binary)
    {
        if (ct.IsCancellationRequested) return Refused();
        Dictionary<string, string> headers;
        try { headers = JsonSerializer.Deserialize<Dictionary<string, string>>(string.IsNullOrEmpty(headersJson) ? "{}" : headersJson) ?? []; }
        catch (JsonException ex) { return Fail(ErrorCode.InvalidArgument, "headers: " + ex.Message); }
        var answer = Wait(() => source.SendAsync(source.UserAgent(component), method ?? "GET", url ?? "", headers, body ?? "", bodyKind ?? "", timeout, binary, ct));
        return Answer(answer);
    }

    /// <summary>Test seam: scales ctx.sleep (the library template's 10 s between silent tries).</summary>
    internal static double SleepScale { get; set; } = 1;

    public string Sleep(double seconds)
    {
        if (ct.IsCancellationRequested) return Refused();
        var cancelled = PluginPython.WithoutGil(() => ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(Math.Clamp(seconds * SleepScale, 0, 3600))));
        return cancelled ? Fail(ErrorCode.Cancelled, "cancelled") : Ok();
    }

    public string AccountToken() => Ok(source.Token);

    public string AccountSave(string token)
    {
        if (ct.IsCancellationRequested) return Refused();
        if (string.IsNullOrWhiteSpace(token)) return Fail(ErrorCode.InvalidArgument, "an empty token is not saved.");
        return From(source.SaveToken(token.Trim()));
    }

    /// <summary>Signs out; with <paramref name="only"/> only while that token is still the saved one.</summary>
    public string AccountClear(string only)
    {
        if (ct.IsCancellationRequested) return Refused();
        return From(source.ClearToken(string.IsNullOrEmpty(only) ? null : only));
    }

    /// <summary>
    /// A call refused the sign-in: <see cref="Vela.Application.OnlineModels.SignInGuard"/> asks the account through the plugin's
    /// <paramref name="verify"/> callback and, when refused twice, renews through <paramref name="renew"/> (a sign-in without a window).
    /// A new token is saved; a sign-out clears only <paramref name="token"/>. Answers "valid", "renewed" or "signed_out".
    /// </summary>
    public string AccountRejected(string token, string what, string verify, string renew)
    {
        if (ct.IsCancellationRequested) return Refused();
        if (string.IsNullOrEmpty(token)) return Ok("signed_out");
        var check = Wait(() => source.Guard.RejectedAsync(token, string.IsNullOrEmpty(what) ? component : what,
            (t, c) => Task.Run(() => Verify(verify, t), c),
            string.IsNullOrEmpty(renew) ? null : c => Task.Run(() => Renew(renew), c), ct));
        switch (check.Verdict)
        {
            case Vela.Application.OnlineModels.SignInVerdict.Renewed:
                if (source.Token != token) return Ok("valid");
                var saved = source.SaveToken(check.Token!);
                return saved.IsSuccess ? Ok("renewed") : From(saved);
            case Vela.Application.OnlineModels.SignInVerdict.SignedOut:
                var cleared = source.ClearToken(token);
                return cleared.IsSuccess ? Ok("signed_out") : From(cleared);
            default:
                return Ok("valid");
        }
    }

    private static KernelResult<Vela.Application.OnlineModels.OnlineAccount> Verify(string callback, string token)
    {
        var answer = PluginPython.Call("callback", callback, new JsonObject { ["kind"] = "verify", ["token"] = token }.ToJsonString());
        return answer.Ok ? new(ErrorCode.Success, new Vela.Application.OnlineModels.OnlineAccount(token, "", "")) : new(answer.Code, null, answer.Detail);
    }

    private static string? Renew(string callback)
    {
        var answer = PluginPython.Call("callback", callback, new JsonObject { ["kind"] = "renew" }.ToJsonString());
        return answer.Ok && answer.Value.ValueKind == JsonValueKind.Object && answer.Value.TryGetProperty("token", out var t) && t.ValueKind == JsonValueKind.String
            ? t.GetString() : null;
    }

    /// <summary>The name and picture of the account box; only while <paramref name="only"/> is still the saved token.</summary>
    public string AccountProfile(string nickname, string avatar, string only)
    {
        if (ct.IsCancellationRequested) return Refused();
        source.SetProfile(nickname ?? "", avatar ?? "", string.IsNullOrEmpty(only) ? null : only);
        return Ok();
    }

    public string StorageGet(string key) => Ok(source.StorageGet(key ?? ""));

    public string StorageSet(string key, string json)
    {
        if (ct.IsCancellationRequested) return Refused();
        return From(source.StorageSet(key ?? "", json ?? ""));
    }

    // ---- page and dialog calls ----

    private static string NoPage() => Fail(ErrorCode.Unsupported, "this works in page and dialog handlers only.");

    private static string Answer<T>(KernelResult<T> result) => result.IsSuccess ? JsonSerializer.Serialize(new { ok = true, value = result.Value }) : Fail(result.ErrorCode, result.Message);

    public string Commit(string opsJson)
    {
        if (ui is null || call is null) return NoPage();
        if (ct.IsCancellationRequested) { instance.Entry.Log.Detail("dropped an outdated result (state change of " + call.Handler + ")"); return Ok(new { applied = false }); }
        JsonArray ops;
        try { ops = JsonNode.Parse(opsJson) as JsonArray ?? []; }
        catch (JsonException ex) { return Fail(ErrorCode.InvalidArgument, "state: " + ex.Message); }
        return Answer(Wait(() => ui.CommitAsync(call, ops)));
    }

    public string Reset(string keysJson)
    {
        if (ui is null || call is null) return NoPage();
        string[] keys;
        try { keys = JsonSerializer.Deserialize<string[]>(keysJson) ?? []; }
        catch (JsonException ex) { return Fail(ErrorCode.InvalidArgument, ex.Message); }
        return Answer(Wait(() => ui.ResetAsync(call, keys)));
    }

    public string UiOpen(string layout, string stateJson, bool fromItem)
    {
        if (ui is null || call is null) return NoPage();
        if (ct.IsCancellationRequested) return Refused();
        var opened = Wait(() => ui.OpenAsync(call, layout ?? "", stateJson ?? "{}", fromItem));
        if (!opened.IsSuccess) return Fail(opened.ErrorCode, opened.Message);
        try { return JsonSerializer.Serialize(new { ok = true, value = opened.Value is null ? null : JsonNode.Parse(opened.Value) }); }
        catch (JsonException) { return Ok(); }
    }

    public string UiClose(string resultJson)
    {
        if (ui is null || call is null) return NoPage();
        if (ct.IsCancellationRequested) return Refused();
        return Answer(Wait(() => ui.CloseAsync(call, resultJson ?? "null")));
    }

    public string UiPost(string view, string dataJson)
    {
        if (ui is null || call is null) return NoPage();
        if (ct.IsCancellationRequested) return Refused();
        return Answer(Wait(() => ui.PostAsync(call, view ?? "", dataJson ?? "null")));
    }

    // ---- viewport buttons, app info ----

    private Guid? Workspace => (ui as UiSession)?.ExtraInfo.TryGetValue("workspace", out var w) == true && Guid.TryParse(w as string, out var id) ? id : null;

    /// <summary>ctx.ui.popup_open / popup_close / popup_toggle / popup_state of a viewport-button of this plugin.</summary>
    public string UiPopup(string component, string action)
    {
        if (ct.IsCancellationRequested) return Refused();
        var workspace = Workspace;
        var result = Wait(() => Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            PluginViewportBar.For(workspace) is { } bar ? bar.Popup(instance, component ?? "", action ?? "")
                : new KernelResult<JsonNode?>(ErrorCode.Busy, null, "no project tab shows a 3D view.")).GetTask());
        return result.IsSuccess ? Ok(result.Value) : Fail(result.ErrorCode, result.Message);
    }

    /// <summary>ctx.ui.set_badge: the dot on a viewport-button (none, busy, attention, unread).</summary>
    public string UiBadge(string component, string kind)
    {
        if (ct.IsCancellationRequested) return Refused();
        var workspace = Workspace;
        return From(Wait(() => Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            PluginViewportBar.For(workspace) is { } bar ? bar.Badge(instance, component ?? "", kind ?? "")
                : new KernelResult(ErrorCode.Busy, "no project tab shows a 3D view.")).GetTask()));
    }

    // ---- picture viewer ----

    /// <summary>ctx.ui.show_images(paths, index, titles): the picture viewer over the main window. Only pictures in the plugin's data
    /// folder (<see cref="ImageViewerOverlay.CheckPictures"/>); returns once shown.</summary>
    public string UiShowImages(string pathsJson, int index, string titlesJson)
    {
        if (ct.IsCancellationRequested) return Refused();
        string[] paths;
        string?[] titles;
        try
        {
            paths = JsonSerializer.Deserialize<string[]>(string.IsNullOrEmpty(pathsJson) ? "[]" : pathsJson) ?? [];
            titles = JsonSerializer.Deserialize<string?[]>(string.IsNullOrEmpty(titlesJson) ? "[]" : titlesJson) ?? [];
        }
        catch (JsonException ex) { return Fail(ErrorCode.InvalidArgument, "show_images: " + ex.Message); }
        if (titles.Length > 0 && titles.Length != paths.Length) return Fail(ErrorCode.InvalidArgument, "show_images: titles must be as many as the paths.");
        if (PluginHost.Current is not { } host) return Fail(ErrorCode.Unsupported, "plugins are not running.");
        var checkedPaths = ImageViewerOverlay.CheckPictures(host.DataDirectory(instance.Entry.Id), paths);
        if (!checkedPaths.IsSuccess) return Fail(checkedPaths.ErrorCode, checkedPaths.Message);
        var pictures = checkedPaths.Value!.Select((p, i) =>
        {
            var title = i < titles.Length ? instance.Strings.Text(titles[i] ?? "") : "";
            return new ImageViewerOverlay.Picture(p, title.Length > 200 ? title[..200] : title);
        }).ToArray();
        var start = Math.Clamp(index, 0, pictures.Length - 1);
        var workspace = Workspace;
        var shown = Wait(() => Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (ViewerWindow(workspace) is not { } top) return new KernelResult(ErrorCode.Busy, "no main window is shown.");
            var opened = ImageViewerOverlay.Show(top, pictures, start);
            return opened.IsSuccess ? new KernelResult(ErrorCode.Success) : new KernelResult(opened.ErrorCode, opened.Message);
        }).GetTask());
        instance.Entry.Log.Detail("show_images: " + pictures.Length + " picture(s)" + (shown.IsSuccess ? "" : ", " + shown.Message));
        return From(shown);
    }

    private static Avalonia.Controls.TopLevel? ViewerWindow(Guid? workspace)
    {
        if (PluginViewportBar.For(workspace) is { } own && Avalonia.Controls.TopLevel.GetTopLevel(own) is { } top) return top;
        if (PluginViewportBar.For(null) is { } front && Avalonia.Controls.TopLevel.GetTopLevel(front) is { } frontTop) return frontTop;
        return (Avalonia.Application.Current?.ApplicationLifetime as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.MainWindow;
    }

    /// <summary>ctx.app.info(): what a plugin needs to drive this app with slicer-cli (data root, app folder, process, language,
    /// project tab).</summary>
    public string AppInfo()
    {
        if (ct.IsCancellationRequested) return Refused();
        var workspace = Workspace ?? Wait(() => Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(PluginViewportBar.ActiveWorkspace).GetTask());
        return Ok(new Dictionary<string, object?>
        {
            ["data_root"] = Vela.Application.DataRoot.Root,
            ["app_dir"] = AppContext.BaseDirectory,
            ["slicer_cli"] = Path.Combine(AppContext.BaseDirectory, "slicer-cli.exe"),
            ["pid"] = Environment.ProcessId,
            ["language"] = PluginSourceContext.Language,
            ["workspace"] = workspace?.ToString(),
            ["cli_enabled"] = Cli.CliHost.Accepting,
        });
    }

    public string Confirm(string text, string yes)
    {
        if (ui is null || call is null) return NoPage();
        if (ct.IsCancellationRequested) return Refused();
        return Answer(Wait(() => ui.ConfirmAsync(call, text ?? "", yes ?? "@OK")));
    }

    public string SignInWeb(string optionsJson, string callback)
    {
        if (ui is null || call is null) return NoPage();
        if (ct.IsCancellationRequested) return Refused();
        if (Options(optionsJson) is not { } options) return Fail(ErrorCode.InvalidArgument, "sign_in_web options are not valid.");
        return Answer(Wait(() => ui.SignInWebAsync(call, options, callback ?? "")));
    }

    public string SignInForm(string optionsJson, string callback)
    {
        if (ui is null || call is null) return NoPage();
        if (ct.IsCancellationRequested) return Refused();
        if (Options(optionsJson) is not { } options) return Fail(ErrorCode.InvalidArgument, "sign_in_form options are not valid.");
        return Answer(Wait(() => ui.SignInFormAsync(call, options, callback ?? "")));
    }

    public string UiSetApp(string key, string valueJson)
    {
        if (ui is null || call is null) return NoPage();
        if (ct.IsCancellationRequested) return Refused();
        JsonNode? value;
        try { value = JsonNode.Parse(valueJson); }
        catch (JsonException ex) { return Fail(ErrorCode.InvalidArgument, ex.Message); }
        return Answer(Wait(() => ui.SetAppAsync(call, key ?? "", value)));
    }

    /// <summary>ctx.text: a text of the plugin's strings (or the app's), %1%... replaced by the arguments.</summary>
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

    private static JsonObject? Options(string json)
    {
        try { return JsonNode.Parse(json) as JsonObject; }
        catch (JsonException) { return null; }
    }

    public string Download(string url, string name, string headersJson)
    {
        if (ct.IsCancellationRequested) return Refused();
        Dictionary<string, string> headers;
        try { headers = JsonSerializer.Deserialize<Dictionary<string, string>>(string.IsNullOrEmpty(headersJson) ? "{}" : headersJson) ?? []; }
        catch (JsonException ex) { return Fail(ErrorCode.InvalidArgument, "headers: " + ex.Message); }
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return Fail(ErrorCode.InvalidArgument, "ctx.download takes https addresses only.");
        try { return From(Wait(() => services.DownloadAsync(instance, uri.AbsoluteUri, name ?? "", headers, ct))); }
        catch (OperationCanceledException) { return Fail(ErrorCode.Cancelled, "cancelled"); }
    }

    public string Notify(string key, string argsJson)
    {
        if (ct.IsCancellationRequested) return Refused();
        var text = instance.Strings.Text(key);
        try
        {
            var args = JsonSerializer.Deserialize<string[]>(string.IsNullOrEmpty(argsJson) ? "[]" : argsJson) ?? [];
            for (var i = 0; i < args.Length; i++) text = text.Replace("%" + (i + 1) + "%", args[i], StringComparison.Ordinal).Replace("{" + i + "}", args[i], StringComparison.Ordinal);
        }
        catch (JsonException) { }
        try { return From(Wait(() => services.NotifyAsync(text, ct))); }
        catch (OperationCanceledException) { return Fail(ErrorCode.Cancelled, "cancelled"); }
    }

    public string Extract(string path)
    {
        if (ct.IsCancellationRequested) return Refused();
        if (workDirectory is null) return Fail(ErrorCode.Unsupported, "ctx.extract works in download handlers only.");
        var target = Path.Combine(workDirectory, "extracted-" + Guid.NewGuid().ToString("N")[..8]);
        var result = PluginPython.WithoutGil(() => PluginArchive.Extract(path, target, PluginArchive.DownloadBytes, PluginArchive.DownloadFiles, ct));
        return result.IsSuccess ? Ok(result.Value) : Fail(result.ErrorCode, result.Message);
    }

    public string Choose(string itemsJson, string title)
    {
        if (ct.IsCancellationRequested) return Refused();
        string[] items;
        try { items = JsonSerializer.Deserialize<string[]>(itemsJson) ?? []; }
        catch (JsonException ex) { return Fail(ErrorCode.InvalidArgument, ex.Message); }
        try
        {
            var chosen = Wait(() => services.ChooseAsync(items, instance.Strings.Text(title), ct));
            return chosen.IsSuccess ? Ok(chosen.Value) : Fail(chosen.ErrorCode, chosen.Message);
        }
        catch (OperationCanceledException) { return Fail(ErrorCode.Cancelled, "cancelled"); }
    }
}
