using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Platform;
using Avalonia.Threading;
using Vela.Desktop.Web.Mac;
using static Vela.Desktop.Web.Mac.ObjC;

namespace Vela.Desktop.Web;

/// <summary>
/// The system WKWebView inside the Avalonia tree (macOS): an NSView from <see cref="Avalonia.Controls.NativeControlHost"/>, as
/// OrcaSlicer and Bambu Studio show their pages on the Mac (wxWebView's WebKit backend; OrcaSlicer src/slic3r/GUI/Widgets/WebView.cpp
/// registers a script message handler and sets a Mac user agent). The page interface is <see cref="WkCore"/>.
/// </summary>
[SupportedOSPlatform("macos")]
internal sealed class WkWebViewHost : WebHost
{
    /// <summary>The URL scheme the folder mappings are served under (WKWebView serves no https addresses itself).</summary>
    internal const string Scheme = "vela-web";

    private readonly string profileFolder;
    private WkCore? core;
    private Uri? pending, last;

    public WkWebViewHost(string profileFolder) => this.profileFolder = profileFolder;

    public override IWebCore? Core => core;

    public override void Navigate(Uri uri)
    {
        last = uri;
        if (core is { } c) c.Navigate(uri.AbsoluteUri);
        else pending = uri;
    }

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        if (!OperatingSystem.IsMacOS()) return base.CreateNativeControlCore(parent);
        try
        {
            var created = new WkCore(profileFolder);
            core = created;
            created.SourceChanged += (_, _) => { if (Uri.TryCreate(created.Source, UriKind.Absolute, out var at) && at.Scheme == Uri.UriSchemeHttps) last = at; };
            created.SetHidden(!IsVisible);
            ApplyTheme();
            ThemePalette.Changed += ApplyTheme;
            // Ready after Avalonia has attached the view (the handlers may navigate at once).
            Dispatcher.UIThread.Post(() =>
            {
                if (!ReferenceEquals(core, created)) return;
                OnReady(created);
                if ((pending ?? last) is { } uri) { pending = null; created.Navigate(uri.AbsoluteUri); }
            });
            return new PlatformHandle(created.View, "NSView");
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or InvalidOperationException or MarshalDirectiveException)
        {
            OnFailed(ex.Message);
            return base.CreateNativeControlCore(parent);
        }
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        ThemePalette.Changed -= ApplyTheme;
        if (core is { } c && control.Handle == c.View) { core = null; c.Dispose(); }
        else base.DestroyNativeControlCore(control);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty) core?.SetHidden(!IsVisible);
    }

    /// <summary>As on Windows, "dark" at the end of the user agent in dark mode (the pages' globalapi.js polls it) and the matching
    /// colour scheme; the agent itself is Safari's form, so sites treat the view as Safari.</summary>
    private void ApplyTheme()
    {
        if (core is null) return;
        var dark = ThemePalette.Dark;
        core.SetTheme(WkCore.UserAgent + (dark ? " dark" : ""), dark);
    }
}

/// <summary><see cref="IWebCore"/> over one WKWebView (macOS, UI thread).</summary>
[SupportedOSPlatform("macos")]
internal sealed class WkCore : IWebCore, IWebSettings, IWebCookies, IDisposable
{
    internal const string UserAgent = "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/26.0 Safari/605.1.15";
    private const string HandlerName = "vela";

    /// <summary>window.chrome.webview on WKWebView: postMessage to the "vela" message handler and "message" listeners fed by
    /// <see cref="PostWebMessageAsJson"/>, so the pages written for WebView2 run unchanged.</summary>
    private const string Shim = "(function(){if(window.chrome&&window.chrome.webview&&window.chrome.webview.__vela)return;var l=[];window.chrome=window.chrome||{};"
        + "window.chrome.webview={__vela:true,postMessage:function(m){window.webkit.messageHandlers." + HandlerName + ".postMessage(typeof m==='string'?{s:m}:{j:JSON.stringify(m)});},"
        + "addEventListener:function(t,f){if(t==='message')l.push(f);},removeEventListener:function(t,f){var i=l.indexOf(f);if(i>=0)l.splice(i,1);},"
        + "__dispatch:function(d){var e={data:d};l.slice().forEach(function(f){try{f(e);}catch(x){}});}};})();";

    private static readonly Dictionary<IntPtr, WkCore> Cores = [];
    private static IntPtr delegateClass;

    private readonly IntPtr webView, delegateObject, configuration;
    private readonly Dictionary<string, (string Folder, WebFolderAccess Access)> folders = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<IntPtr, WkDownload> downloads = [];
    private readonly DispatcherTimer poll = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private string lastSource = "";
    private bool lastCanGoBack, redirectPending, disposed;
    private ulong navigationId, nextNavigationId;

    internal IntPtr View => webView;

    internal WkCore(string profileFolder)
    {
        EnsureClass();
        delegateObject = Send(Send(delegateClass, Sel("alloc")), Sel("init"));
        Cores[delegateObject] = this;
        configuration = Send(Send(Class("WKWebViewConfiguration"), Sel("alloc")), Sel("init"));
        Send(configuration, Sel("setWebsiteDataStore:"), DataStore(profileFolder));
        Send(configuration, Sel("setURLSchemeHandler:forURLScheme:"), delegateObject, NSString(WkWebViewHost.Scheme));
        var content = Send(configuration, Sel("userContentController"));
        Send(content, Sel("addScriptMessageHandler:name:"), delegateObject, NSString(HandlerName));
        AddUserScript(Shim);
        webView = Send(Send(Class("WKWebView"), Sel("alloc")), Sel("initWithFrame:configuration:"), new ObjC.Rect(0, 0, 100, 100), configuration);
        if (webView == IntPtr.Zero) throw new InvalidOperationException("WKWebView could not be created.");
        Send(webView, Sel("setNavigationDelegate:"), delegateObject);
        Send(webView, Sel("setUIDelegate:"), delegateObject);
        poll.Tick += (_, _) => Poll();
        poll.Start();
    }

    /// <summary>One website data store per profile folder (cookies and storage apart, as WebView2's user data folders): macOS 14+
    /// keeps stores by a UUID, made here from the folder's path; older systems share the default store.</summary>
    private static IntPtr DataStore(string profileFolder)
    {
        var cls = Class("WKWebsiteDataStore");
        if (!SendBool(cls, Sel("respondsToSelector:"), Sel("dataStoreForIdentifier:"))) return Send(cls, Sel("defaultDataStore"));
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(profileFolder)))[..16];
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x40);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        var h = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            var uuid = Send(Send(Class("NSUUID"), Sel("alloc")), Sel("initWithUUIDBytes:"), h.AddrOfPinnedObject());
            var store = Send(cls, Sel("dataStoreForIdentifier:"), uuid);
            Release(uuid);
            return store;
        }
        finally { h.Free(); }
    }

    private void AddUserScript(string source)
    {
        var script = Send(Send(Class("WKUserScript"), Sel("alloc")), Sel("initWithSource:injectionTime:forMainFrameOnly:"), NSString(source), 0L /* AtDocumentStart */, true);
        Send(Send(configuration, Sel("userContentController")), Sel("addUserScript:"), script);
        Release(script);
    }

    internal void SetHidden(bool hidden) { if (!disposed) SendVoid(webView, Sel("setHidden:"), hidden); }

    internal void SetTheme(string userAgent, bool dark)
    {
        if (disposed) return;
        Send(webView, Sel("setCustomUserAgent:"), NSString(userAgent));
        Send(webView, Sel("setAppearance:"), Send(Class("NSAppearance"), Sel("appearanceNamed:"), NSString(dark ? "NSAppearanceNameDarkAqua" : "NSAppearanceNameAqua")));
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        poll.Stop();
        foreach (var d in downloads.Values) d.Detach();
        downloads.Clear();
        Send(webView, Sel("stopLoading"));
        Send(webView, Sel("setNavigationDelegate:"), IntPtr.Zero);
        Send(webView, Sel("setUIDelegate:"), IntPtr.Zero);
        Send(Send(configuration, Sel("userContentController")), Sel("removeScriptMessageHandlerForName:"), NSString(HandlerName));
        Send(webView, Sel("removeFromSuperview"));
        Release(webView);
        Release(configuration);
        Cores.Remove(delegateObject);
        Release(delegateObject);
    }

    // ---- IWebCore ----

    public string Source => disposed ? lastSource : UrlString(Send(webView, Sel("URL"))) ?? "";
    public bool CanGoBack => !disposed && SendBool(webView, Sel("canGoBack"));
    public IWebSettings Settings => this;
    public IWebCookies CookieManager => this;
    // WKWebView has no status bar or zoom control; the inspector is off unless "inspectable" is set (macOS 13.3+), which the app never does.
    public bool AreDevToolsEnabled { get; set; }
    public bool IsStatusBarEnabled { get; set; }
    public bool IsZoomControlEnabled { get; set; }

    public void Navigate(string uri)
    {
        if (disposed) return;
        var url = NSUrl(uri);
        if (url == IntPtr.Zero) { NavigationCompleted?.Invoke(this, new(false, ++nextNavigationId, WebErrorStatus.Unknown)); return; }
        Send(webView, Sel("loadRequest:"), Send(Class("NSURLRequest"), Sel("requestWithURL:"), url));
    }

    public void NavigateToString(string html) { if (!disposed) Send(webView, Sel("loadHTMLString:baseURL:"), NSString(html), IntPtr.Zero); }
    public void GoBack() { if (!disposed) Send(webView, Sel("goBack")); }
    public void Reload() { if (!disposed) Send(webView, Sel("reload")); }

    public Task<string> ExecuteScriptAsync(string script)
    {
        var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (disposed) { done.SetResult("null"); return done.Task; }
        Send(webView, Sel("evaluateJavaScript:completionHandler:"), NSString(script), MakeBlock(ScriptDone, "v@?@@", done));
        return done.Task;
    }

    public Task AddScriptToExecuteOnDocumentCreatedAsync(string script)
    {
        if (!disposed) AddUserScript(script);
        return Task.CompletedTask;
    }

    public void PostWebMessageAsJson(string json)
    {
        using var _ = JsonDocument.Parse(json); // as WebView2: not JSON is an ArgumentException-like failure, not a script error
        if (!disposed) Send(webView, Sel("evaluateJavaScript:completionHandler:"), NSString("window.chrome&&window.chrome.webview&&window.chrome.webview.__dispatch(" + json + ");"), IntPtr.Zero);
    }

    public string SetVirtualHostNameToFolderMapping(string host, string folder, WebFolderAccess access)
    {
        folders[host] = (Path.GetFullPath(folder), access);
        return WkWebViewHost.Scheme + "://" + host;
    }

    public Task<IReadOnlyList<WebCookie>> GetCookiesAsync(string uri)
    {
        var done = new TaskCompletionSource<IReadOnlyList<WebCookie>>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (disposed) { done.SetResult([]); return done.Task; }
        Send(CookieStore(), Sel("getAllCookies:"), MakeBlock(CookiesDone, "v@?@", (done, uri)));
        return done.Task;
    }

    public void DeleteCookie(WebCookie cookie)
    {
        if (!disposed && cookie.Native is IntPtr native) Send(CookieStore(), Sel("deleteCookie:completionHandler:"), native, IntPtr.Zero);
    }

    private IntPtr CookieStore() => Send(Send(configuration, Sel("websiteDataStore")), Sel("httpCookieStore"));

    public event EventHandler? SourceChanged;
    public event EventHandler? HistoryChanged;
    public event EventHandler<WebNavigationStartingEventArgs>? NavigationStarting;
    public event EventHandler<WebNavigationCompletedEventArgs>? NavigationCompleted;
    public event EventHandler<WebNewWindowRequestedEventArgs>? NewWindowRequested;
    public event EventHandler<WebExternalSchemeEventArgs>? LaunchingExternalUriScheme;
    public event EventHandler<WebMessageReceivedEventArgs>? WebMessageReceived;
    public event EventHandler<WebDownloadStartingEventArgs>? DownloadStarting;

    /// <summary>Address and history changes (also those of single-page sites, which WKWebView's delegate does not report) and
    /// download progress, read every 300 ms.</summary>
    private void Poll()
    {
        if (disposed) return;
        var source = Source;
        if (source != lastSource) { lastSource = source; SourceChanged?.Invoke(this, EventArgs.Empty); }
        var back = CanGoBack;
        if (back != lastCanGoBack) { lastCanGoBack = back; HistoryChanged?.Invoke(this, EventArgs.Empty); }
        foreach (var d in downloads.Values.ToArray()) d.PollProgress();
    }

    // ---- the delegate class (navigation, UI, script messages, downloads, URL scheme) ----

    private delegate void V2(IntPtr self, IntPtr sel, IntPtr a);
    private delegate void V3(IntPtr self, IntPtr sel, IntPtr a, IntPtr b);
    private delegate void V4(IntPtr self, IntPtr sel, IntPtr a, IntPtr b, IntPtr c);
    private delegate void V5(IntPtr self, IntPtr sel, IntPtr a, IntPtr b, IntPtr c, IntPtr d);
    private delegate IntPtr P5(IntPtr self, IntPtr sel, IntPtr a, IntPtr b, IntPtr c, IntPtr d);
    private delegate void PolicyBlock(IntPtr block, long policy);
    private delegate void UrlBlock(IntPtr block, IntPtr url);
    private delegate void Block1(IntPtr block, IntPtr a);
    private delegate void Block2(IntPtr block, IntPtr a, IntPtr b);

    // Kept for the life of the process: the runtime holds their function pointers.
    private static readonly V3 OnScriptMessage = (self, _, _, message) => Guard(self, c => c.ScriptMessage(message));
    private static readonly V4 OnDecideAction = (self, _, _, action, handler) => DecideAction(self, action, handler);
    private static readonly V4 OnDecideResponse = (self, _, _, response, handler) => DecideResponse(self, response, handler);
    private static readonly V3 OnRedirect = (self, _, _, _) => Guard(self, c => c.redirectPending = true);
    private static readonly V3 OnFinish = (self, _, _, _) => Guard(self, c => c.Finished(true, IntPtr.Zero));
    private static readonly V4 OnFail = (self, _, _, _, error) => Guard(self, c => c.Finished(false, error));
    private static readonly V4 OnBecomeDownload = (self, _, _, _, download) => Guard(self, c => c.BecameDownload(download));
    private static readonly P5 OnCreateWebView = (self, _, _, _, action, _) => { Guard(self, c => c.NewWindow(action)); return IntPtr.Zero; };
    private static readonly V5 OnDecideDestination = (self, _, download, response, name, handler) => DecideDestination(self, download, response, name, handler);
    private static readonly V2 OnDownloadFinished = (self, _, download) => Guard(self, c => c.DownloadEnded(download, IntPtr.Zero));
    private static readonly V4 OnDownloadFailed = (self, _, download, error, _) => Guard(self, c => c.DownloadEnded(download, error));
    private static readonly V3 OnStartTask = (self, _, _, task) => Guard(self, c => c.Serve(task), () => FinishTask(task, 404, [], null));
    private static readonly V3 OnStopTask = (_, _, _, _) => { };
    private static readonly Block2 ScriptDone = (block, result, error) => Complete(block, o =>
        (o as TaskCompletionSource<string>)?.TrySetResult(error != IntPtr.Zero ? "null" : Json(result)));
    private static readonly Block2 SnapshotDone = (block, image, _) => Complete(block, o =>
    {
        if (o is not string path || image == IntPtr.Zero) return;
        var rep = Send(Class("NSBitmapImageRep"), Sel("imageRepWithData:"), Send(image, Sel("TIFFRepresentation")));
        var png = Send(rep, Sel("representationUsingType:properties:"), 4L, Send(Class("NSDictionary"), Sel("dictionary")));
        Send(png, Sel("writeToFile:atomically:"), NSString(path), 1L);
    });
    private static readonly Block1 CookiesDone = (block, array) => Complete(block, o =>
    {
        if (o is not ValueTuple<TaskCompletionSource<IReadOnlyList<WebCookie>>, string> pair) return;
        pair.Item1.TrySetResult(Cookies(array, pair.Item2));
    });

    private static void EnsureClass()
    {
        if (delegateClass != IntPtr.Zero) return;
        NativeLibrary.Load("/System/Library/Frameworks/WebKit.framework/WebKit");
        var cls = AllocateClassPair(Class("NSObject"), "VelaWebViewDelegate");
        // A protocol no loaded code refers to has no runtime object (objc_getProtocol gives nil); WebKit calls the methods by selector anyway.
        foreach (var p in new[] { "WKNavigationDelegate", "WKUIDelegate", "WKScriptMessageHandler", "WKDownloadDelegate", "WKURLSchemeHandler" })
            if (Protocol(p) is var protocol && protocol != IntPtr.Zero) AddProtocol(cls, protocol);
        AddMethod(cls, "userContentController:didReceiveScriptMessage:", OnScriptMessage, "v@:@@");
        AddMethod(cls, "webView:decidePolicyForNavigationAction:decisionHandler:", OnDecideAction, "v@:@@@?");
        AddMethod(cls, "webView:decidePolicyForNavigationResponse:decisionHandler:", OnDecideResponse, "v@:@@@?");
        AddMethod(cls, "webView:didReceiveServerRedirectForProvisionalNavigation:", OnRedirect, "v@:@@");
        AddMethod(cls, "webView:didFinishNavigation:", OnFinish, "v@:@@");
        AddMethod(cls, "webView:didFailNavigation:withError:", OnFail, "v@:@@@");
        AddMethod(cls, "webView:didFailProvisionalNavigation:withError:", OnFail, "v@:@@@");
        AddMethod(cls, "webView:navigationAction:didBecomeDownload:", OnBecomeDownload, "v@:@@@");
        AddMethod(cls, "webView:navigationResponse:didBecomeDownload:", OnBecomeDownload, "v@:@@@");
        AddMethod(cls, "webView:createWebViewWithConfiguration:forNavigationAction:windowFeatures:", OnCreateWebView, "@@:@@@@");
        AddMethod(cls, "download:decideDestinationUsingResponse:suggestedFilename:completionHandler:", OnDecideDestination, "v@:@@@@?");
        AddMethod(cls, "downloadDidFinish:", OnDownloadFinished, "v@:@");
        AddMethod(cls, "download:didFailWithError:resumeData:", OnDownloadFailed, "v@:@@@");
        AddMethod(cls, "webView:startURLSchemeTask:", OnStartTask, "v@:@@");
        AddMethod(cls, "webView:stopURLSchemeTask:", OnStopTask, "v@:@@");
        RegisterClassPair(cls);
        delegateClass = cls;
    }

    /// <summary>Runs a delegate callback for the view of <paramref name="self"/>; no exception may cross into WebKit.</summary>
    private static void Guard(IntPtr self, Action<WkCore> action, Action? orphan = null)
    {
        try
        {
            if (Cores.TryGetValue(self, out var c) && !c.disposed) action(c);
            else orphan?.Invoke();
        }
        catch (Exception ex)
        {
            Vela.Application.Diagnostics.AppLog.Warning("web", "WKWebView callback failed: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static void Complete(IntPtr block, Action<object?> action)
    {
        try { action(BlockTarget(block)); }
        catch (Exception ex) { Vela.Application.Diagnostics.AppLog.Warning("web", "WKWebView completion failed: " + ex.Message); }
        finally { FreeBlock(block); }
    }

    private static void CallPolicy(IntPtr handler, long policy) =>
        Marshal.GetDelegateForFunctionPointer<PolicyBlock>(BlockInvoke(handler))(handler, policy);

    private static readonly HashSet<string> PageSchemes = new(StringComparer.OrdinalIgnoreCase) { "http", "https", "about", "data", "blob", "file", WkWebViewHost.Scheme };

    // WKNavigationActionPolicy: 0 cancel, 1 allow, 2 download.
    private static void DecideAction(IntPtr self, IntPtr action, IntPtr handler)
    {
        long policy = 1;
        Guard(self, c => policy = c.DecideAction(action));
        CallPolicy(handler, policy);
    }

    private long DecideAction(IntPtr action)
    {
        var url = Send(Send(action, Sel("request")), Sel("URL"));
        var address = UrlString(url) ?? "";
        var scheme = String(Send(url, Sel("scheme"))) ?? "";
        if (scheme.Length > 0 && !PageSchemes.Contains(scheme))
        {
            var e = new WebExternalSchemeEventArgs(address);
            LaunchingExternalUriScheme?.Invoke(this, e);
            if (!e.Cancel) Send(Send(Class("NSWorkspace"), Sel("sharedWorkspace")), Sel("openURL:"), url);
            return 0;
        }
        var frame = Send(action, Sel("targetFrame"));
        if (frame != IntPtr.Zero && SendBool(frame, Sel("isMainFrame")))
        {
            var id = redirectPending ? navigationId : ++nextNavigationId;
            redirectPending = false;
            var e = new WebNavigationStartingEventArgs(address, id);
            NavigationStarting?.Invoke(this, e);
            if (e.Cancel) return 0;
            navigationId = id;
        }
        return SendBool(action, Sel("respondsToSelector:"), Sel("shouldPerformDownload")) && SendBool(action, Sel("shouldPerformDownload")) ? 2 : 1;
    }

    // WKNavigationResponsePolicy: 0 cancel, 1 allow, 2 download. A file the view cannot show, or one sent as an attachment, is a download.
    private static void DecideResponse(IntPtr self, IntPtr navigationResponse, IntPtr handler)
    {
        long policy = 1;
        Guard(self, _ =>
        {
            var response = Send(navigationResponse, Sel("response"));
            var attachment = SendBool(response, Sel("isKindOfClass:"), Class("NSHTTPURLResponse"))
                && (String(Send(response, Sel("valueForHTTPHeaderField:"), NSString("Content-Disposition"))) ?? "").Contains("attachment", StringComparison.OrdinalIgnoreCase);
            if (attachment || !SendBool(navigationResponse, Sel("canShowMIMEType"))) policy = 2;
        });
        CallPolicy(handler, policy);
    }

    private void Finished(bool ok, IntPtr error)
    {
        redirectPending = false;
        var status = ok ? WebErrorStatus.Unknown : ErrorStatus(error);
        var frame = Frame(webView);
        var parent = Send(webView, Sel("superview"));
        var outer = parent == IntPtr.Zero ? default : Frame(parent);
        Vela.Application.Diagnostics.AppLog.Info("web", (ok ? "loaded " : "failed (" + status + ") ") + (Uri.TryCreate(Source, UriKind.Absolute, out var at) ? at.Scheme + "://" + at.Host : "")
            + FormattableString.Invariant($"; view {frame.X:0},{frame.Y:0} {frame.W:0}x{frame.H:0} in {outer.X:0},{outer.Y:0} {outer.W:0}x{outer.H:0}"));
        NavigationCompleted?.Invoke(this, new(ok, navigationId, status));
        Poll();
        if (ok) _ = LogPageAsync();
    }

    /// <summary>The loaded page's title and text size in the log (support: "the page stays blank" on a Mac).</summary>
    private async Task LogPageAsync()
    {
        var facts = await ExecuteScriptAsync("document.title + ' | ' + (document.body ? document.body.innerText.length : -1) + ' chars, ' + document.readyState");
        Vela.Application.Diagnostics.AppLog.Info("web", "page " + facts);
        // Test only: the page as WebKit draws it, written as PNG (the window server's picture of the window may lack accelerated web
        // content); VELA_WEB_SNAPSHOT_DELAY seconds after the load (default 0) for pages that fill in later.
        if (Environment.GetEnvironmentVariable("VELA_WEB_SNAPSHOT") is { Length: > 0 } snapshotPath)
        {
            if (int.TryParse(Environment.GetEnvironmentVariable("VELA_WEB_SNAPSHOT_DELAY"), out var delay) && delay > 0) await Task.Delay(TimeSpan.FromSeconds(delay));
            if (!disposed) Send(webView, Sel("takeSnapshotWithConfiguration:completionHandler:"), IntPtr.Zero, MakeBlock(SnapshotDone, "v@?@@", snapshotPath));
        }
    }

    private static ObjC.Rect Frame(IntPtr view) => SendRect(view, Sel("frame"));

    /// <summary>NSURLError / WebKit error codes as WebView2's status names.</summary>
    private static WebErrorStatus ErrorStatus(IntPtr error)
    {
        if (error == IntPtr.Zero) return WebErrorStatus.Unknown;
        return SendLong(error, Sel("code")) switch
        {
            -999 or 102 => WebErrorStatus.OperationCanceled,   // NSURLErrorCancelled; WebKitErrorFrameLoadInterruptedByPolicyChange (became a download)
            -1001 => WebErrorStatus.Timeout,
            -1003 => WebErrorStatus.HostNameNotResolved,
            -1004 => WebErrorStatus.CannotConnect,
            -1005 => WebErrorStatus.ConnectionAborted,
            -1009 => WebErrorStatus.Disconnected,
            -1007 => WebErrorStatus.RedirectFailed,
            -1011 => WebErrorStatus.ErrorHttpInvalidServerResponse,
            -1012 => WebErrorStatus.ValidAuthenticationCredentialsRequired,
            -1200 or -1201 or -1202 or -1203 or -1204 or -1205 or -1206 => WebErrorStatus.CertificateIsInvalid,
            _ => WebErrorStatus.Unknown,
        };
    }

    private void NewWindow(IntPtr action)
    {
        var request = Send(action, Sel("request"));
        var address = UrlString(Send(request, Sel("URL"))) ?? "";
        var e = new WebNewWindowRequestedEventArgs(address);
        NewWindowRequested?.Invoke(this, e);
        // Unhandled: the page opens in this view (the app has no popup windows).
        if (!e.Handled && address.Length > 0) Send(webView, Sel("loadRequest:"), request);
    }

    private void ScriptMessage(IntPtr message)
    {
        var body = Send(message, Sel("body"));
        if (body == IntPtr.Zero || !SendBool(body, Sel("isKindOfClass:"), Class("NSDictionary"))) return;
        var text = String(Send(body, Sel("objectForKey:"), NSString("s")));
        var json = text is null ? String(Send(body, Sel("objectForKey:"), NSString("j"))) ?? "null" : JsonSerializer.Serialize(text);
        var request = Send(Send(message, Sel("frameInfo")), Sel("request"));
        var source = UrlString(Send(request, Sel("URL")));
        WebMessageReceived?.Invoke(this, new(string.IsNullOrEmpty(source) ? Source : source, text, json));
    }

    // ---- downloads ----

    private void BecameDownload(IntPtr download)
    {
        Send(download, Sel("setDelegate:"), delegateObject);
        var uri = UrlString(Send(Send(download, Sel("originalRequest")), Sel("URL"))) ?? "";
        downloads[download] = new WkDownload(Retain(download), uri);
    }

    private static void DecideDestination(IntPtr self, IntPtr download, IntPtr response, IntPtr suggested, IntPtr handler)
    {
        string? path = null;
        Guard(self, c => path = c.Destination(download, response, String(suggested) ?? "download"));
        var url = path is null ? IntPtr.Zero : Send(Class("NSURL"), Sel("fileURLWithPath:"), NSString(path));
        Marshal.GetDelegateForFunctionPointer<UrlBlock>(BlockInvoke(handler))(handler, url);
    }

    private string? Destination(IntPtr download, IntPtr response, string suggested)
    {
        if (!downloads.TryGetValue(download, out var d)) return null;
        d.MimeType = String(Send(response, Sel("MIMEType")));
        var length = SendLong(response, Sel("expectedContentLength"));
        d.Total = length > 0 ? (ulong)length : null;
        var name = string.Join("_", Path.GetFileName(suggested).Split(Path.GetInvalidFileNameChars()));
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        var e = new WebDownloadStartingEventArgs(d, Path.Combine(folder, name.Length > 0 ? name : "download"));
        DownloadStarting?.Invoke(this, e);
        if (e.Cancel) { downloads.Remove(download); d.Detach(); return null; }
        var target = Path.GetFullPath(e.ResultFilePath);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        if (File.Exists(target) && !e.Handled)
            target = Path.Combine(Path.GetDirectoryName(target)!, Path.GetFileNameWithoutExtension(target) + " " + DateTime.Now.ToString("HHmmss", System.Globalization.CultureInfo.InvariantCulture) + Path.GetExtension(target));
        return target;
    }

    private void DownloadEnded(IntPtr download, IntPtr error)
    {
        if (!downloads.Remove(download, out var d)) return;
        d.End(error == IntPtr.Zero ? null : SendLong(error, Sel("code")) switch
        {
            -999 => "UserCanceled",
            -1001 => "NetworkTimeout",
            -1005 or -1009 => "NetworkDisconnected",
            -1003 or -1004 or -1011 => "NetworkFailed",
            _ => "FileFailed",
        });
    }

    // ---- folder mappings (WKURLSchemeHandler) ----

    private void Serve(IntPtr task)
    {
        var url = Send(Send(task, Sel("request")), Sel("URL"));
        var host = String(Send(url, Sel("host"))) ?? "";
        var path = String(Send(url, Sel("path"))) ?? "";
        if (!folders.TryGetValue(host, out var map)) { FinishTask(task, 404, [], null); return; }
        string file;
        try { file = Path.GetFullPath(Path.Combine(map.Folder, path.TrimStart('/'))); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { FinishTask(task, 400, [], null); return; }
        var root = map.Folder.EndsWith(Path.DirectorySeparatorChar) ? map.Folder : map.Folder + Path.DirectorySeparatorChar;
        byte[] bytes;
        try { bytes = file.StartsWith(root, StringComparison.Ordinal) && File.Exists(file) ? File.ReadAllBytes(file) : []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { bytes = []; }
        if (bytes.Length == 0 && !(file.StartsWith(root, StringComparison.Ordinal) && File.Exists(file))) { FinishTask(task, 404, [], null); return; }
        var headers = new Dictionary<string, string> { ["Content-Type"] = Mime(file), ["Content-Length"] = bytes.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) };
        if (map.Access == WebFolderAccess.Allow) headers["Access-Control-Allow-Origin"] = "*";
        FinishTask(task, 200, headers, bytes);
    }

    private static void FinishTask(IntPtr task, long status, Dictionary<string, string> headers, byte[]? body)
    {
        var url = Send(Send(task, Sel("request")), Sel("URL"));
        var fields = Send(Class("NSMutableDictionary"), Sel("dictionary"));
        foreach (var (k, v) in headers) Send(fields, Sel("setObject:forKey:"), NSString(v), NSString(k));
        var response = Send(Send(Class("NSHTTPURLResponse"), Sel("alloc")), Sel("initWithURL:statusCode:HTTPVersion:headerFields:"), url, status, NSString("HTTP/1.1"), fields);
        Send(task, Sel("didReceiveResponse:"), response);
        Release(response);
        if (body is { Length: > 0 }) Send(task, Sel("didReceiveData:"), NSData(body));
        Send(task, Sel("didFinish"));
    }

    private static string Mime(string file) => Path.GetExtension(file).ToLowerInvariant() switch
    {
        ".html" or ".htm" => "text/html; charset=utf-8",
        ".js" or ".mjs" => "text/javascript; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".json" => "application/json; charset=utf-8",
        ".svg" => "image/svg+xml",
        ".png" => "image/png",
        ".jpg" or ".jpeg" or ".jfif" or ".pjpeg" or ".pjp" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".bmp" => "image/bmp",
        ".ico" => "image/x-icon",
        ".woff" => "font/woff",
        ".woff2" => "font/woff2",
        ".ttf" => "font/ttf",
        ".txt" => "text/plain; charset=utf-8",
        ".pdf" => "application/pdf",
        _ => "application/octet-stream",
    };

    // ---- cookies ----

    private static List<WebCookie> Cookies(IntPtr array, string uri)
    {
        var list = new List<WebCookie>();
        if (array == IntPtr.Zero) return list;
        Uri? at = uri.Length == 0 ? null : Uri.TryCreate(uri, UriKind.Absolute, out var u) ? u : Uri.TryCreate("https://" + uri, UriKind.Absolute, out var h) ? h : null;
        var count = SendLong(array, Sel("count"));
        for (long i = 0; i < count; i++)
        {
            var c = Send(array, Sel("objectAtIndex:"), (ulong)i);
            var domain = String(Send(c, Sel("domain"))) ?? "";
            var path = String(Send(c, Sel("path"))) ?? "/";
            if (at is not null)
            {
                var d = domain.TrimStart('.');
                if (!(at.Host.Equals(d, StringComparison.OrdinalIgnoreCase) || at.Host.EndsWith("." + d, StringComparison.OrdinalIgnoreCase))) continue;
                if (!at.AbsolutePath.StartsWith(path, StringComparison.Ordinal)) continue;
                if (SendBool(c, Sel("isSecure")) && at.Scheme != Uri.UriSchemeHttps) continue;
            }
            list.Add(new WebCookie(String(Send(c, Sel("name"))) ?? "", String(Send(c, Sel("value"))) ?? "", domain, path, Retain(c)));
        }
        return list;
    }

    /// <summary>A WKDownload as <see cref="IWebDownload"/>: progress from its NSProgress, read at the view's poll.</summary>
    private sealed class WkDownload(IntPtr download, string uri) : IWebDownload
    {
        private IntPtr native = download;
        private long received;
        public string Uri { get; } = uri;
        public string? MimeType { get; internal set; }
        internal ulong? Total;
        public WebDownloadState State { get; private set; } = WebDownloadState.InProgress;
        public long BytesReceived => received;
        public ulong? TotalBytesToReceive => Total;
        public bool CanResume => false;
        public string InterruptReason { get; private set; } = "None";
        public void Resume() { }
        public void Cancel() { if (native != IntPtr.Zero && State == WebDownloadState.InProgress) Send(native, Sel("cancel:"), IntPtr.Zero); }
        public event EventHandler? BytesReceivedChanged;
        public event EventHandler? StateChanged;

        internal void PollProgress()
        {
            if (native == IntPtr.Zero || State != WebDownloadState.InProgress) return;
            var progress = Send(native, Sel("progress"));
            var got = SendLong(progress, Sel("completedUnitCount"));
            var total = SendLong(progress, Sel("totalUnitCount"));
            if (total > 0) Total = (ulong)total;
            if (got != received) { received = got; BytesReceivedChanged?.Invoke(this, EventArgs.Empty); }
        }

        internal void End(string? reason)
        {
            PollProgress();
            if (reason is null) { State = WebDownloadState.Completed; if (Total is { } t) received = (long)t; }
            else { State = WebDownloadState.Interrupted; InterruptReason = reason; }
            Detach();
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        internal void Detach()
        {
            if (native == IntPtr.Zero) return;
            Release(native);
            native = IntPtr.Zero;
        }
    }
}
