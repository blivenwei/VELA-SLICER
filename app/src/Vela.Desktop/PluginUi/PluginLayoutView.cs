using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Vela.Contracts;
using Vela.Desktop.Plugins;
using Vela.Desktop.PluginUi.Controls;
using Vela.Desktop.Web;

namespace Vela.Desktop.PluginUi;

/// <summary>
/// What the page of a layout source and its dialogs share: where layouts are (plugin files, the app's templates), pictures, the web
/// views, the open dialogs (closed when the source retires) and the downloads a dialog hands over.
/// </summary>
internal sealed class UiPageHost
{
    private readonly List<PluginDialogWindow> dialogs = [];
    private readonly Dictionary<UiSession, Dictionary<string, WebSourceView>> webViews = [];
    private readonly Dictionary<UiSession, Dictionary<string, HtmlView>> htmlViews = [];
    private readonly Dictionary<(UiSession, string), ContentControl> toolbars = [];

    internal UiPageHost(PluginHomeSource source, PluginHost host, IPluginHomeServices services, string sharedProfile)
    {
        Source = source; Host = host; Services = services; SharedProfile = sharedProfile;
    }

    internal PluginHomeSource Source { get; }
    internal PluginHost Host { get; }
    internal IPluginHomeServices Services { get; }
    internal string SharedProfile { get; }
    internal PluginInstance Instance => Source.Instance;
    internal HomeSourceSpec Component => Source.Spec;
    internal bool Retired { get; private set; }
    internal IReadOnlyList<PluginDialogWindow> Dialogs => dialogs;

    internal string? LayoutPath(string layout) => LayoutPath(Host, Instance, layout);

    internal static string? LayoutPath(PluginHost host, PluginInstance instance, string layout)
    {
        var templates = Path.Combine(host.PythonHome, "Lib", "slicer", "templates");
        return layout switch
        {
            HomeSourceSpec.LibraryLayout => Path.Combine(templates, "library.xml"),
            HomeSourceSpec.LibraryDetailLayout => Path.Combine(templates, "detail.xml"),
            _ when layout.StartsWith("template:", StringComparison.Ordinal) => null,
            _ when PluginManifest.SafeRelative(layout) && layout.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) => Path.Combine(instance.Directory, layout),
            _ => null,
        };
    }

    internal static UiDocument Read(PluginHost host, PluginInstance instance, string layout)
    {
        var path = LayoutPath(host, instance, layout);
        // Includes of the app's templates are read from the templates folder, those of a plugin from the plugin's folder.
        var root = layout.StartsWith("template:", StringComparison.Ordinal) ? Path.Combine(host.PythonHome, "Lib", "slicer", "templates") : instance.Directory;
        var document = path is null ? UiDocument.Parse("", layout) : UiDocument.Load(path, layout, root);
        foreach (var problem in document.Problems)
            if (problem.Error) instance.Entry.Log.Error(Plugins.PluginLog.L("The layout has an error."), problem.ToString()); else instance.Entry.Log.Warning(Plugins.PluginLog.L("The layout has a warning."), problem.ToString());
        return document;
    }

    internal string UserAgent => Instance.Manifest.HomeSources.FirstOrDefault(s => s.Id == Component.Id)?.UserAgent is { Length: > 0 } ua ? ua : PluginSourceContext.DefaultUserAgent;

    internal async Task<Bitmap?> ImageAsync(string source, int width)
    {
        if (source.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || source.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            return await PluginSourceContext.For(Instance, Host.UserData).Images(UserAgent).GetAsync(source, width);
        if (!PluginManifest.SafeRelative(source)) return null;
        var path = Path.Combine(Instance.Directory, source);
        try { return await Task.Run(() => { using var stream = File.OpenRead(path); return Bitmap.DecodeToWidth(stream, width, BitmapInterpolationMode.MediumQuality); }); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NullReferenceException) { return null; }
    }

    /// <summary>The file of an animated picture (an address or a file of the plugin), null for a still one.</summary>
    internal async Task<byte[]?> AnimationAsync(string source)
    {
        if (source.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || source.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            return await PluginSourceContext.For(Instance, Host.UserData).Images(UserAgent).AnimationAsync(source);
        if (!PluginManifest.SafeRelative(source)) return null;
        var path = Path.Combine(Instance.Directory, source);
        try { return await Task.Run(() => { var data = File.ReadAllBytes(path); return AnimatedImageFormat.MaybeAnimated(data) ? data : null; }); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    // ---- web views of a layout ----

    internal Control WebView(UiNode node, UiSession session)
    {
        var id = node["id"] ?? "web";
        var profile = node["profile"] ?? Component.Profile;
        if (node["html"] is { } html)
        {
            var folder = profile == "own" ? Path.Combine(Host.DataDirectory(Instance.Entry.Id), "WebView2") : SharedProfile;
            var view = new HtmlView(folder, Instance, html, data => session.Raise(node["on_message"] ?? "", node["run"] ?? "queue", data, true));
            if (!htmlViews.TryGetValue(session, out var pages)) htmlViews[session] = pages = new(StringComparer.Ordinal);
            if (pages.Remove(id, out var replaced)) replaced.Release();
            pages[id] = view;
            return view;
        }
        var links = Component.Links;
        if (node["links"] is { } file)
        {
            var read = PluginManifest.ReadLinksFile(Path.Combine(Instance.Directory, file), Instance.Directory);
            if (read.IsSuccess) links = read.Value!;
            else Instance.Entry.Log.Error(Plugins.PluginLog.L("The layout has an error."), file + ": " + read.Message);
        }
        var spec = Component with { Url = node["url"] ?? Component.Url, Profile = profile, Links = links };
        var web = new WebSourceView(new PluginHomeSource(Instance, spec), Host, Services, SharedProfile, ownToolbar: false) { Name = "ui:" + id };
        if (!webViews.TryGetValue(session, out var views)) webViews[session] = views = new(StringComparer.Ordinal);
        if (views.Remove(id, out var earlier)) _ = earlier.RetireAsync();
        views[id] = web;
        web.AttachedToVisualTree += (_, _) => web.EnsureBrowser();
        if (toolbars.TryGetValue((session, id), out var bar)) bar.Content = web.Toolbar;
        return web;
    }

    internal Control WebToolbar(UiSession session, string forId)
    {
        var bar = new ContentControl { Name = "PluginWebToolbarHost" };
        toolbars[(session, forId)] = bar;
        if (webViews.TryGetValue(session, out var views) && views.TryGetValue(forId, out var web)) bar.Content = web.Toolbar;
        return bar;
    }

    internal void SetCovered(bool value)
    {
        foreach (var w in webViews.Values.SelectMany(v => v.Values)) w.SetCovered(value);
        foreach (var h in htmlViews.Values.SelectMany(v => v.Values)) h.IsVisible = !value;
    }

    internal KernelResult Post(UiSession session, string view, string dataJson)
    {
        if (!htmlViews.TryGetValue(session, out var views) || !views.TryGetValue(view, out var html)) return new(ErrorCode.InvalidArgument, "no <WebView html=...> with id " + view + ".");
        return html.Post(dataJson);
    }

    internal Task ReleaseViewsAsync(UiSession session)
    {
        foreach (var key in toolbars.Keys.Where(k => k.Item1 == session).ToArray()) { toolbars[key].Content = null; toolbars.Remove(key); }
        if (htmlViews.Remove(session, out var html)) foreach (var h in html.Values) h.Release();
        return webViews.Remove(session, out var views) ? Task.WhenAll(views.Values.Select(w => w.RetireAsync())) : Task.CompletedTask;
    }

    // ---- dialogs ----

    internal IUiSessionHost WindowFor(PluginDialogWindow dialog) => new DialogWindowHost(this, dialog);

    internal async Task<KernelResult<string?>> OpenDialogAsync(UiSession parent, PluginUiCall call, string layout, Control anchor, bool fromItem)
        => await OpenDialogAsync(parent, call, layout, "{}", anchor, fromItem);

    internal async Task<KernelResult<string?>> OpenDialogAsync(UiSession parent, PluginUiCall call, string layout, string stateJson, Control anchor, bool fromItem)
    {
        if (Retired || call.Token.IsCancellationRequested) return new(ErrorCode.Cancelled, null);
        var document = Read(Host, Instance, layout);
        if (!document.Ok) return new(ErrorCode.ConfigurationInvalid, null, "layout " + layout + " has errors (see the log).");
        if (document.Root!.Name != "Dialog") return new(ErrorCode.ConfigurationInvalid, null, "layout " + layout + " is not a <Dialog>.");
        if (TopLevel.GetTopLevel(anchor) is not Window owner) return new(ErrorCode.Busy, null, "the page is not shown.");
        var dialog = new PluginDialogWindow(this, layout, document, stateJson);
        dialogs.Add(dialog);
        using var closeOnCancel = call.Token.Register(() => Dispatcher.UIThread.Post(() => { if (dialog.IsVisible) dialog.Close(); }));
        string? result;
        try
        {
            result = fromItem && call.From is { } card && card.IsEffectivelyVisible
                ? await CardMorph.ShowDialogAsync<string?>(dialog, card, owner, dialog.ContentSize, PluginDialogWindow.ShadowMargin)
                : await dialog.ShowDialog<string?>(owner);
        }
        finally { dialogs.Remove(dialog); }
        result ??= dialog.Result;
        if (!call.Token.IsCancellationRequested) call.DialogClosed?.Invoke(result);
        // close(Download(...)): downloaded and opened as "Download and Open"; the card it came from rests meanwhile.
        if (!Retired && PluginDownloadRequest.From(Parse(result)) is { } request)
        {
            // The page started over (or was hidden) while the dialog was open: its download is outdated.
            if (!parent.IsCurrent(call)) { parent.Dropping(call, "the download of a dialog"); return new(ErrorCode.Cancelled, null); }
            var (started, done) = PluginLibraryDownloads.Start(parent, request);
            if (!started.IsSuccess && started.ErrorCode != ErrorCode.Busy) Services.Notify(OnlineFailureText.Download(started.Message));
            else if (call.From?.FindAncestorOfType<ItemGrid>() is { } grid) _ = grid.BusyWhileAsync(call.From, done);
        }
        return new(ErrorCode.Success, result);
    }

    private static JsonNode? Parse(string? json)
    {
        try { return json is null ? null : JsonNode.Parse(json); }
        catch (JsonException) { return null; }
    }

    /// <summary>The source is turned off or replaced: its dialogs close, its web views end their downloads and close.</summary>
    internal async Task RetireAsync()
    {
        Retired = true;
        foreach (var d in dialogs.ToArray()) d.Close();
        foreach (var h in htmlViews.Values.SelectMany(v => v.Values)) h.Release();
        await Task.WhenAll(webViews.Values.SelectMany(v => v.Values).Select(w => w.RetireAsync()));
    }

    private sealed class DialogWindowHost(UiPageHost page, PluginDialogWindow dialog) : IUiSessionHost
    {
        public TopLevel? Owner => dialog;
        public IPluginHomeServices Services => page.Services;
        public async Task<KernelResult<string?>> OpenDialogAsync(UiSession parent, PluginUiCall call, string layout, string stateJson, bool fromItem) =>
            await page.OpenDialogAsync(parent, call, layout, stateJson, dialog, fromItem);
        public void CloseDialog(string resultJson) => dialog.CloseWith(resultJson);
        public KernelResult Post(string view, string dataJson) => page.Post(dialog.Session, view, dataJson);
    }
}

/// <summary>
/// A home source drawn from a layout (template:library or a plugin XML): on_show / on_hide follow the sidebar and the Home tab;
/// retiring closes its dialogs and web views first. The Python state survives a layout-only reload.
/// </summary>
internal sealed class PluginLayoutView : Grid, IUiControlHost, IUiSessionHost, IPluginSourceView
{
    private readonly Grid overlay = new() { Name = "PluginPageOverlay" };
    private readonly Grid content = new();
    private readonly TextBlock problem = new() { Name = "PluginLayoutProblem", Foreground = ShellStyles.MutedInk, TextWrapping = TextWrapping.Wrap, MaxWidth = 520,
        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, IsVisible = false };
    private UiNode? root;
    private bool shown;
    private Task? retiring;
    private int drawnUiVersion = -1;

    internal PluginLayoutView(PluginHomeSource source, PluginHost host, IPluginHomeServices services, string sharedProfile)
    {
        Name = "PluginLayoutSource";
        Background = ShellStyles.Surface;
        Avalonia.Controls.Documents.TextElement.SetFontSize(this, ShellStyles.PluginFontSize);   // Bambu's 14 px, not the window's 16
        Page = new UiPageHost(source, host, services, sharedProfile);
        Session = new UiSession(host, source.Instance, source.Spec, source.Spec.Layout, dialog: false, this);
        Children.Add(content);
        Children.Add(problem);
        Children.Add(overlay);
        host.ViewOpened(source.Instance.Entry.Id);
        Draw();
    }

    public PluginHomeSource Source => Page.Source;
    internal UiPageHost Page { get; }
    internal UiSession Session { get; }
    internal UiBuilder? Builder { get; private set; }
    /// <summary>The Page's on_favourite: how the favourites page opens a model this source saved (D-HOME-003); null without one.</summary>
    internal string? FavouriteHandler => root?["on_favourite"] is { Length: > 0 } handler ? handler : null;
    public bool Retiring => retiring is not null;
    internal bool Shown => shown;

    internal void Draw()
    {
        drawnUiVersion = Page.Instance.UiVersion;
        Session.ClearWatchers();
        content.Children.Clear();
        _ = Page.ReleaseViewsAsync(Session);
        var document = UiPageHost.Read(Page.Host, Page.Instance, Source.Spec.Layout);
        if (!document.Ok || document.Root!.Name != "Page")
        {
            problem.Text = string.Format(System.Globalization.CultureInfo.CurrentCulture, LocalText.Get("{0} could not be shown: its layout has errors (see the plugin's log)."), Source.Title);
            problem.IsVisible = true;
            root = null;
            return;
        }
        problem.IsVisible = false;
        root = document.Root;
        Builder = new UiBuilder(Session, this, document.Templates);
        content.Children.Add(Builder.Build(root));
    }

    internal void RedrawIfChanged()
    {
        if (Retiring || drawnUiVersion == Page.Instance.UiVersion) return;
        Draw();
        if (shown && root?["on_show"] is { } show) Session.Raise(show, "latest");
    }

    public void EnsureShown() => SetShown(true);

    /// <summary>on_show / on_hide; hiding cancels its running handlers.</summary>
    public void SetShown(bool value)
    {
        if (Retiring || value == shown) return;
        shown = value;
        if (!value)
        {
            Session.Hide();
            if (root?["on_hide"] is { } hide) Session.Raise(hide, "queue");
            return;
        }
        if (root?["on_show"] is { } show) Session.Raise(show, "latest");
    }

    public void SetCovered(bool value) => Page.SetCovered(value);

    public Task RetireAsync() => retiring ??= RetireCoreAsync();

    private async Task RetireCoreAsync()
    {
        IsVisible = false;
        Session.Close();
        await Page.RetireAsync();
        content.Children.Clear();
        Page.Host.ViewReleased(Page.Instance.Entry.Id);
    }

    public Task<Bitmap?> ImageAsync(string source, int width) => Page.ImageAsync(source, width);
    public Task<byte[]?> AnimationAsync(string source) => Page.AnimationAsync(source);
    public Control WebView(UiNode node) => Page.WebView(node, Session);
    public Control WebToolbar(string forId) => Page.WebToolbar(Session, forId);
    public Panel? Overlay => overlay;

    public TopLevel? Owner => TopLevel.GetTopLevel(this);
    public IPluginHomeServices Services => Page.Services;
    public Task<KernelResult<string?>> OpenDialogAsync(UiSession parent, PluginUiCall call, string layout, string stateJson, bool fromItem) =>
        Page.OpenDialogAsync(parent, call, layout, stateJson, this, fromItem);
    public void CloseDialog(string resultJson) { }
    public KernelResult Post(string view, string dataJson) => Page.Post(Session, view, dataJson);
}

/// <summary>A <c>&lt;WebView html=...&gt;</c>: a page of the plugin served from its folder under a host name of its own, with
/// <c>slicer.post(data)</c> to the plugin's on_message and <c>slicer.on_message = fn</c> for <c>ctx.ui.post</c>.</summary>
internal sealed class HtmlView : Grid
{
    internal const string Script = "(function(){if(window.slicer)return;var h=null;window.slicer={post:function(d){window.chrome.webview.postMessage(JSON.stringify({'$slicer':d}));},"
        + "set on_message(f){h=f;},get on_message(){return h;}};window.chrome.webview.addEventListener('message',function(e){if(h)h(e.data);});})();";
    private readonly WebHost browser;
    private readonly PluginInstance instance;

    internal HtmlView(string profileFolder, PluginInstance instance, string page, Action<JsonNode?> message)
    {
        this.instance = instance;
        Name = "PluginHtmlView";
        HostName = new string(instance.Entry.Id.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray()) + ".plugin.slicer";
        browser = WebHost.Create(profileFolder);
        var start = new Uri(WebHost.VirtualOrigin(HostName) + "/" + page.Replace('\\', '/'));
        browser.Ready += async core =>
        {
            core.Settings.AreDevToolsEnabled = false;
            core.SetVirtualHostNameToFolderMapping(HostName, instance.Directory, WebFolderAccess.DenyCors);
            core.WebMessageReceived += (_, e) =>
            {
                if (!e.Source.StartsWith(WebHost.VirtualOrigin(HostName) + "/", StringComparison.OrdinalIgnoreCase)) return;
                string text;
                try { text = e.TryGetWebMessageAsString(); } catch (ArgumentException) { return; }
                var data = Unwrap(text);
                if (data.Ok) message(data.Value);
            };
            // slicer.post must exist before the page's own scripts run: the page is opened once the script is in place.
            try { await core.AddScriptToExecuteOnDocumentCreatedAsync(Script); }
            catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException or ArgumentException)
            { instance.Entry.Log.Warning(Plugins.PluginLog.L("The page could not be shown."), ex.Message); }
            browser.Navigate(start);
        };
        browser.Failed += reason => instance.Entry.Log.Warning(Plugins.PluginLog.L("The page could not be shown."), reason);
        Children.Add(browser);
    }

    internal string HostName { get; }

    internal static (bool Ok, JsonNode? Value) Unwrap(string text)
    {
        try { return JsonNode.Parse(text) is JsonObject o && o.TryGetPropertyValue("$slicer", out var data) ? (true, data?.DeepClone()) : (false, null); }
        catch (JsonException) { return (false, null); }
    }

    internal KernelResult Post(string json)
    {
        if (browser.Core is not { } core) return new(ErrorCode.Busy, "the page is not ready.");
        try { core.PostWebMessageAsJson(json); return new(ErrorCode.Success); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        { instance.Entry.Log.Warning(Plugins.PluginLog.L("A message to the page could not be sent."), ex.Message); return new(ErrorCode.InvalidArgument, ex.Message); }
    }

    internal void Release() => Children.Clear();
}
