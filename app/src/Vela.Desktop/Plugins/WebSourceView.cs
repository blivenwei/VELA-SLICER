using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Microsoft.Web.WebView2.Core;
using Vela.Application.OnlineModels;
using Vela.Contracts;
using Vela.Desktop.Web;

namespace Vela.Desktop.Plugins;

internal interface IPluginProgress
{
    void Report(double value);
    void End();
    void Fail(string text);
}

/// <summary>What the main window does for plugin sources (opening uses its existing open and add paths).</summary>
internal interface IPluginHomeServices
{
    IPluginProgress BeginProgress(string title, string detail, Action cancel);
    Task<PluginOpenOutcome> OpenAsync(IReadOnlyList<string> paths);
    string DownloadFolder();
    void Notify(string text);
    Task<IReadOnlyList<string>?> ChooseAsync(IReadOnlyList<string> items, string title, CancellationToken ct);
    Task OpenModelAsync(ModelFileDownload download);
    /// <summary>A "Download and Open" is running: the old path takes one at a time.</summary>
    bool ModelDownloadBusy { get; }
}

/// <summary>
/// The <c>template:web</c> layout of a plugin home source: a toolbar over a WebView2. Slicer links from outside the app come in
/// through <see cref="OpenLinkAsync"/>. Link events go through the manifest rules on the UI thread (take / outside / block) and
/// taken ones to the plugin's on_link on a background thread; every download is taken over into its own folder under
/// plugin-data\&lt;id&gt;\downloads and handed to on_download / the default handling.
/// </summary>
internal sealed class WebSourceView : Grid, IPluginCallServices, IPluginSourceView
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(30) };
    private sealed class Download
    {
        internal required string Directory, Name, Url, Mime;
        internal string Path => System.IO.Path.Combine(Directory, Name);
        internal CoreWebView2DownloadOperation? Operation;
        internal CancellationTokenSource? HttpCancel;
        internal IPluginProgress? Progress;
        internal readonly TaskCompletionSource Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private sealed class Expected(string url, string name)
    {
        internal string Url { get; } = url;
        internal string Name { get; } = name;
        internal TaskCompletionSource<KernelResult> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ulong? NavigationId;
        internal readonly HashSet<string> Addresses = new(StringComparer.Ordinal) { url };
    }

    private readonly PluginHost host;
    private readonly IPluginHomeServices services;
    private readonly string profileFolder;
    private readonly Grid content = new();
    private readonly TextBlock message = new() { TextWrapping = TextWrapping.Wrap, MaxWidth = 520, Foreground = ShellStyles.MutedInk, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly Panel failure = new StackPanel { Spacing = 12, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, IsVisible = false };
    private readonly TextBlock progressText = new() { VerticalAlignment = VerticalAlignment.Center, Foreground = ShellStyles.MutedInk, Margin = new Thickness(12, 0) };
    private readonly Button cancelButton, back;
    private readonly CancellationTokenSource life = new();
    private readonly List<Download> downloads = [];
    private readonly HashSet<Task> processing = [];
    private readonly SemaphoreSlim navigationGate = new(1, 1);
    private readonly HashSet<CancellationTokenSource> linkCalls = [];
    private WebView2Host? browser;
    private Expected? expected;
    private string? ownNavigation;
    private bool pageLoaded, covered;
    private Task? retiring;
    // A link handed over from outside waits for the browser (Attach) or its failure.
    private TaskCompletionSource<KernelResult> browserReady = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal WebSourceView(PluginHomeSource source, PluginHost host, IPluginHomeServices services, string sharedProfile, bool ownToolbar = true)
    {
        Source = source; this.host = host; this.services = services;
        Name = "PluginWebSource";
        Background = ShellStyles.Surface;
        RowDefinitions = new RowDefinitions(ownToolbar ? "44,*" : "0,*");
        profileFolder = source.Spec.Profile == "own" ? Path.Combine(DataDirectory, "WebView2") : sharedProfile;
        host.ViewOpened(source.Instance.Entry.Id);

        back = ToolButton("Back", "←");
        var refresh = ToolButton("Refresh", "↻");
        var external = ToolButton("Open in browser", "↗");
        cancelButton = new Button { Content = LocalText.Get("Cancel"), IsVisible = false, VerticalAlignment = VerticalAlignment.Center, Name = "PluginWebCancel" };
        var toolbar = new DockPanel { Margin = new Thickness(8, 0), LastChildFill = false };
        DockPanel.SetDock(external, Dock.Right);
        toolbar.Children.Add(back); toolbar.Children.Add(refresh); toolbar.Children.Add(progressText); toolbar.Children.Add(cancelButton); toolbar.Children.Add(external);
        Toolbar = new Border { BorderBrush = ShellStyles.Outline, BorderThickness = new Thickness(0, 0, 0, 1), Child = toolbar, Height = 44, Name = "PluginWebToolbar" };
        if (ownToolbar) Children.Add(Toolbar);
        var openBrowser = new Button { Content = string.Format(CultureInfo.CurrentCulture, LocalText.Get("Open {0} in browser"), source.Title), HorizontalAlignment = HorizontalAlignment.Center };
        openBrowser.Click += (_, _) => OpenExternal(StartUri());
        failure.Children.Add(message); failure.Children.Add(openBrowser);
        SetRow(content, 1);
        Children.Add(content);

        back.Click += (_, _) => browser?.Core?.GoBack();
        refresh.Click += (_, _) => browser?.Core?.Reload();
        external.Click += (_, _) => OpenExternal(browser?.Core?.Source is { Length: > 0 } s && Uri.TryCreate(s, UriKind.Absolute, out var u) ? u : StartUri());
        cancelButton.Click += (_, _) => CancelRunning();
    }

    public PluginHomeSource Source { get; }
    internal PluginInstance Instance => Source.Instance;
    public bool Retiring => retiring is not null;
    internal Border Toolbar { get; }

    public void SetShown(bool value) { if (value) EnsureBrowser(); }
    private bool Stopping => Retiring || Instance.Retired;
    internal string DataDirectory => Source.DataDirectory(host.UserData);
    internal int ActiveDownloads => downloads.Count;
    internal CoreWebView2? Core => browser?.Core;

    private static string Language => LocalText.Current.Language.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? "zh" : "en";

    internal Uri StartUri() => Uri.TryCreate(Source.Spec.StartUrl(Language), UriKind.Absolute, out var u) ? u : new Uri("https://example.invalid/");

    internal void EnsureBrowser()
    {
        if (browser is not null || Retiring) return;
        browser = new WebView2Host(profileFolder) { Name = "PluginBrowser" };
        browser.Failed += reason => { Fail(reason); browserReady.TrySetResult(new(ErrorCode.NativeUnavailable, reason)); };
        browser.Ready += Attach;
        // A retiring view whose page left the tree (replaced page, closed window) has lost its browser: the cancelled downloads
        // will never report back, so they end here as cancelled instead of keeping the release waiting.
        browser.DetachedFromVisualTree += (_, _) =>
        {
            if (!Retiring) return;
            foreach (var stale in downloads.Where(d => d.Operation is not null).ToArray()) Finish(stale, CompletedQuietly(stale) ? "" : null);
        };
        browser.Navigate(StartUri());
        content.Children.Add(browser);
        content.Children.Add(failure);
        browser.IsVisible = !covered;
    }

    public void SetCovered(bool value)
    {
        if (covered == value) return;
        covered = value;
        if (browser is not null) browser.IsVisible = !value && !failure.IsVisible;
    }

    private void Fail(string reason)
    {
        message.Text = reason;
        failure.IsVisible = true;
        if (browser is not null) browser.IsVisible = false;
    }

    private void Attach(CoreWebView2 core)
    {
        // A new browser (the page re-entered the tree) has none of the old one's downloads: end them as cancelled (their
        // folders go) instead of waiting for events that will never come.
        foreach (var stale in downloads.Where(d => d.Operation is not null).ToArray()) Finish(stale, CompletedQuietly(stale) ? "" : null);
        expected?.Started.TrySetResult(new(ErrorCode.Cancelled));
        UpdateProgress();
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        core.HistoryChanged += (_, _) => back.IsEnabled = core.CanGoBack;
        back.IsEnabled = false;
        if (Source.Spec.Links.Script is { } script)
        {
            try { _ = core.AddScriptToExecuteOnDocumentCreatedAsync(File.ReadAllText(Path.Combine(Instance.Directory, script))); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Instance.Entry.Log.Warning(PluginLog.L("The page script could not be read."), ex.Message); }
        }
        core.NewWindowRequested += (_, e) => { if (OnNewWindow(e.Uri)) e.Handled = true; };
        core.NavigationStarting += (_, e) =>
        {
            // Follow the navigation of a pending ctx.download through its redirects (its download may start at any of them).
            if (expected is { } wait && (wait.NavigationId == e.NavigationId || wait.NavigationId is null && string.Equals(e.Uri, wait.Url, StringComparison.Ordinal)))
            { wait.NavigationId = e.NavigationId; wait.Addresses.Add(e.Uri); }
            if (OnNavigation("navigation", e.Uri)) e.Cancel = true;
        };
        core.LaunchingExternalUriScheme += (_, e) => { if (OnNavigation("scheme", e.Uri)) e.Cancel = true; };
        core.WebMessageReceived += (_, e) =>
        {
            string text;
            try { text = e.TryGetWebMessageAsString(); } catch (ArgumentException) { text = e.WebMessageAsJson; }
            OnMessage(text, e.Source);
        };
        core.NavigationCompleted += (_, e) =>
        {
            if (e.IsSuccess)
            {
                pageLoaded = true; failure.IsVisible = false; if (browser is not null) browser.IsVisible = !covered;
                // A ctx.download address that opened as a page is not a file.
                if (expected is { } wait && (wait.NavigationId == e.NavigationId || string.Equals(core.Source, wait.Url, StringComparison.Ordinal)))
                    wait.Started.TrySetResult(new(ErrorCode.InvalidArgument, "The address opened a page, not a file."));
            }
            else if (e.WebErrorStatus is not CoreWebView2WebErrorStatus.OperationCanceled
                && !(pageLoaded && e.WebErrorStatus is CoreWebView2WebErrorStatus.ConnectionAborted or CoreWebView2WebErrorStatus.Unknown))
                Fail(string.Format(CultureInfo.CurrentCulture, LocalText.Get("{0} could not be loaded. Check the network connection."), Source.Title) + " (" + e.WebErrorStatus + ")");
        };
        core.DownloadStarting += OnDownloadStarting;
        if (!browserReady.TrySetResult(new(ErrorCode.Success)))
        {
            browserReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
            browserReady.TrySetResult(new(ErrorCode.Success));
        }
    }

    internal void BrowserReadyForTests() => browserReady.TrySetResult(new(ErrorCode.Success));

    internal bool TakesExternalLink(string link) => Decide("scheme", link) == "take";

    /// <summary>
    /// A slicer link from outside the app (command line, single-instance pipe): starts the browser and waits for it, then runs the
    /// same second step as a clicked link (on_link). The plugin's answer is the result; the main window shows the failure.
    /// </summary>
    internal async Task<KernelResult> OpenLinkAsync(string link, CancellationToken ct)
    {
        if (Stopping) return new(ErrorCode.Cancelled);
        EnsureBrowser();
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct, life.Token);
        KernelResult ready;
        try { ready = browser?.Core is not null ? new(ErrorCode.Success) : await browserReady.Task.WaitAsync(wait.Token); }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled); }
        if (!ready.IsSuccess) return ready;
        if (Stopping) return new(ErrorCode.Cancelled);
        return await RunLinkAsync("scheme", link, "", null, notify: false, ct);
    }

    // ---- link rules (UI thread, no Python) ----

    /// <summary>take, outside, block or null (the event goes on as usual).</summary>
    internal string? Decide(string kind, string text) => Source.Spec.Links.Decide(PluginPython.StandardRules, kind, text);

    internal bool OnNavigation(string kind, string? address)
    {
        if (string.IsNullOrEmpty(address) || Retiring) return false;
        if (kind == "navigation" && string.Equals(address, ownNavigation, StringComparison.Ordinal)) { ownNavigation = null; return false; }
        switch (Decide(kind, address))
        {
            case "take": StartLink(kind, address, ""); return true;
            case "outside": if (Uri.TryCreate(address, UriKind.Absolute, out var uri)) OpenExternal(uri); return true;
            case "block": return true;
            default: return false;
        }
    }

    internal bool OnNewWindow(string? address)
    {
        if (string.IsNullOrEmpty(address) || Retiring) return true;
        switch (Decide("new_window", address))
        {
            case "take": StartLink("new_window", address, ""); return true;
            case "outside": if (Uri.TryCreate(address, UriKind.Absolute, out var o)) OpenExternal(o); return true;
            case "block": return true;
        }
        // Pop-ups inside the plugin's domains (sign-in) stay in the browser; other sites open in the system browser.
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri)) return false;
        if (Source.Spec.InDomains(uri)) return false;
        OpenExternal(uri);
        return true;
    }

    internal void OnMessage(string text, string? page)
    {
        if (Retiring || string.IsNullOrEmpty(text)) return;
        if (Source.Spec.Links.Take.Any(r => r.Matches("message", text))) StartLink("message", "", text, page);
    }

    /// <summary>The second step on a background thread; the toolbar shows "Processing…" with Cancel meanwhile.</summary>
    internal Task StartLink(string kind, string address, string text, string? page = null) => RunLinkAsync(kind, address, text, page, notify: true, CancellationToken.None);

    private async Task<KernelResult> RunLinkAsync(string kind, string address, string text, string? page, bool notify, CancellationToken ct)
    {
        var call = CancellationTokenSource.CreateLinkedTokenSource(life.Token, ct);
        linkCalls.Add(call);
        UpdateProgress();
        var info = Info(null);
        var args = new Dictionary<string, string> { ["kind"] = kind, ["address"] = address, ["message"] = text, ["page_address"] = page ?? browser?.Core?.Source ?? "" };
        try
        {
            var answer = await host.InvokeAsync(Instance, "link", Source.Spec.Id, info, args, this, null, call.Token);
            if (!answer.Ok && answer.Code != ErrorCode.Cancelled && !Retiring && notify)
                services.Notify(string.Format(CultureInfo.CurrentCulture, LocalText.Get("The link could not be handled ({0})."), (int)answer.Code));
            return answer.Ok ? new(ErrorCode.Success) : new(answer.Code, answer.Detail);
        }
        finally
        {
            linkCalls.Remove(call); call.Dispose();
            UpdateProgress();
        }
    }

    private Dictionary<string, object?> Info(string? workDirectory) => new()
    {
        ["language"] = Language, ["plugin_id"] = Instance.Entry.Id, ["component"] = Source.Spec.Id, ["data_dir"] = DataDirectory,
        ["work_dir"] = workDirectory ?? "", ["standard"] = Source.Spec.Links.Standard,
    };

    private void CancelRunning()
    {
        foreach (var c in linkCalls.ToArray()) c.Cancel();
        foreach (var d in downloads.ToArray()) { d.Operation?.Cancel(); d.HttpCancel?.Cancel(); }
    }

    private void UpdateProgress()
    {
        var latest = downloads.LastOrDefault();
        if (latest?.Operation is { } op && op.TotalBytesToReceive is > 0 and var total)
            progressText.Text = string.Format(CultureInfo.CurrentCulture, LocalText.Get("Downloading {0} ({1}%)"), latest.Name, (long)((ulong)Math.Max(0, op.BytesReceived) * 100 / total));
        else if (latest is not null) progressText.Text = string.Format(CultureInfo.CurrentCulture, LocalText.Get("Downloading {0}"), latest.Name);
        else progressText.Text = linkCalls.Count > 0 || processing.Count > 0 ? LocalText.Get("Processing…") : "";
        cancelButton.IsVisible = downloads.Count > 0 || linkCalls.Count > 0;
    }

    // ---- IPluginCallServices (called from plugin threads) ----

    private static Task<T> OnUi<T>(Func<Task<T>> action)
    {
        if (Dispatcher.UIThread.CheckAccess()) return action();
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(async () =>
        {
            try { done.TrySetResult(await action()); }
            catch (Exception ex) { done.TrySetException(ex); }
        });
        return done.Task;
    }

    Task<KernelResult> IPluginCallServices.NotifyAsync(string text, CancellationToken ct) => OnUi(() =>
    {
        if (ct.IsCancellationRequested || Retiring) return Task.FromResult(new KernelResult(ErrorCode.Cancelled));
        services.Notify(text);
        return Task.FromResult(new KernelResult(ErrorCode.Success));
    });

    Task<KernelResult<IReadOnlyList<string>>> IPluginCallServices.ChooseAsync(IReadOnlyList<string> items, string title, CancellationToken ct) => OnUi(async () =>
    {
        if (ct.IsCancellationRequested || Retiring) return new KernelResult<IReadOnlyList<string>>(ErrorCode.Cancelled, null);
        var chosen = await services.ChooseAsync(items, title, ct);
        return chosen is null || ct.IsCancellationRequested ? new KernelResult<IReadOnlyList<string>>(ErrorCode.Cancelled, null) : new(ErrorCode.Success, chosen);
    });

    Task<KernelResult> IPluginCallServices.DownloadAsync(PluginInstance instance, string url, string name, IReadOnlyDictionary<string, string> headers, CancellationToken ct) => OnUi(async () =>
    {
        if (ct.IsCancellationRequested || Retiring) return new KernelResult(ErrorCode.Cancelled);
        if (headers.Count > 0) return StartHttpDownload(url, name, headers, ct);
        if (browser?.Core is not { } core) return new KernelResult(ErrorCode.Busy, "The page is not ready.");
        // One address at a time: a second navigation would cancel the first before its download starts.
        try { await navigationGate.WaitAsync(ct); }
        catch (OperationCanceledException) { return new KernelResult(ErrorCode.Cancelled); }
        try
        {
            if (ct.IsCancellationRequested || Retiring) return new KernelResult(ErrorCode.Cancelled);
            var wait = new Expected(url, name);
            expected = wait;
            ownNavigation = url;
            core.Navigate(url);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, life.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            using var reg = timeout.Token.Register(() => wait.Started.TrySetResult(ct.IsCancellationRequested || life.IsCancellationRequested
                ? new KernelResult(ErrorCode.Cancelled) : new KernelResult(ErrorCode.IoError, "[" + OnlineModelHelpers.TimeoutReason + "] the download did not start.")));
            return await wait.Started.Task;
        }
        finally
        {
            expected = null;
            navigationGate.Release();
        }
    });

    // ---- downloads ----

    private Download? NewDownload(string name, string url, string mime)
    {
        var safe = SafeName(name);
        var directory = Path.Combine(DataDirectory, "downloads", DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..8]);
        try { System.IO.Directory.CreateDirectory(directory); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Instance.Entry.Log.Warning(PluginLog.L("The download folder is not available."), ex.Message);
            services.Notify(OnlineFailureText.Download(null));
            return null;
        }
        return new Download { Directory = directory, Name = safe, Url = url, Mime = mime };
    }

    internal static string SafeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var safe = new string(Path.GetFileName(name ?? "").Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim().TrimEnd('.');
        return safe.Length == 0 ? "download" : safe.Length > 120 ? safe[..80] + Path.GetExtension(safe)[..Math.Min(20, Path.GetExtension(safe).Length)] : safe;
    }

    private void OnDownloadStarting(object? sender, CoreWebView2DownloadStartingEventArgs e)
    {
        var operation = e.DownloadOperation;
        var name = Path.GetFileName(e.ResultFilePath);
        // ctx.download navigates one address at a time (navigationGate), so the download that starts while one is pending is
        // that one, also when the server redirected it to another address.
        // Only the download of the pending ctx.download navigation (its address or one of its redirects) answers it; a download
        // the page starts by itself meanwhile keeps its own name and leaves the call waiting.
        var wait = expected is { } pending && pending.Addresses.Contains(operation.Uri) ? pending : null;
        if (wait is not null && wait.Name.Length > 0) name = wait.Name;
        if (Retiring) { e.Cancel = true; wait?.Started.TrySetResult(new(ErrorCode.Cancelled)); return; }
        // Every download of a plugin web source is taken over: its own folder, no Edge bubble. Both are set before the handler returns;
        // nothing here waits, so no deferral is needed.
        if (NewDownload(name, operation.Uri, operation.MimeType ?? "") is not { } download)
        {
            e.Cancel = true;
            wait?.Started.TrySetResult(new(ErrorCode.IoError, "The download folder could not be created."));
            return;
        }
        wait?.Started.TrySetResult(new(ErrorCode.Success));
        if (wait is not null && ReferenceEquals(expected, wait)) expected = null;
        e.ResultFilePath = download.Path;
        e.Handled = true;
        download.Operation = operation;
        downloads.Add(download);
        download.Progress = services.BeginProgress(LocalText.Get("Downloading…"), download.Name, () => { if (!download.Finished.Task.IsCompleted) operation.Cancel(); });
        var resumes = 0;
        operation.BytesReceivedChanged += (_, _) =>
        {
            if (download.Finished.Task.IsCompleted) return;
            UpdateProgress();
            if (operation.TotalBytesToReceive is > 0 and var total) download.Progress?.Report(Math.Clamp((double)Math.Max(0, operation.BytesReceived) / total, 0, 1));
        };
        operation.StateChanged += (_, _) =>
        {
            if (download.Finished.Task.IsCompleted || operation.State == CoreWebView2DownloadState.InProgress) return;
            if (operation.State == CoreWebView2DownloadState.Interrupted && operation.CanResume && resumes++ < 2 && !Retiring) { operation.Resume(); return; }
            var completed = operation.State == CoreWebView2DownloadState.Completed;
            if (!completed)
            {
                var reason = operation.InterruptReason;
                Instance.Entry.Log.Warning(PluginLog.L("The download of {0} stopped.", download.Name), reason.ToString());
                Finish(download, reason == CoreWebView2DownloadInterruptReason.UserCanceled || Retiring ? null
                    : reason.ToString().StartsWith("Network", StringComparison.Ordinal) ? "[" + OnlineModelHelpers.NetworkReason + "] " + reason : reason.ToString());
            }
            else Finish(download, "");
        };
        UpdateProgress();
    }

    private KernelResult StartHttpDownload(string url, string name, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (NewDownload(name.Length > 0 ? name : Path.GetFileName(new Uri(url).LocalPath), url, "") is not { } download) return new(ErrorCode.IoError, "download folder unavailable");
        download.HttpCancel = CancellationTokenSource.CreateLinkedTokenSource(life.Token);
        downloads.Add(download);
        download.Progress = services.BeginProgress(LocalText.Get("Downloading…"), download.Name, () => download.HttpCancel.Cancel());
        UpdateProgress();
        var token = download.HttpCancel.Token;
        _ = Task.Run(async () =>
        {
            string? failure = "";
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                foreach (var (key, value) in headers) request.Headers.TryAddWithoutValidation(key, value);
                using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
                if (!response.IsSuccessStatusCode) failure = OnlineModelHelpers.Tagged((int)response.StatusCode, "download " + url);
                else
                {
                    var total = response.Content.Headers.ContentLength;
                    await using var input = await response.Content.ReadAsStreamAsync(token);
                    await using var output = new FileStream(download.Path, FileMode.CreateNew, FileAccess.Write);
                    var buffer = new byte[81920]; long got = 0; int read;
                    // A server that stops sending: no data for 60 s ends the download as timed out (not as a user cancel).
                    using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
                    while (true)
                    {
                        idle.CancelAfter(TimeSpan.FromSeconds(60));
                        try { read = await input.ReadAsync(buffer, idle.Token); }
                        catch (OperationCanceledException) when (!token.IsCancellationRequested)
                        { failure = "[" + OnlineModelHelpers.TimeoutReason + "] no data for 60 s"; break; }
                        idle.CancelAfter(Timeout.InfiniteTimeSpan);   // only waiting for data counts, not writing it
                        if (read <= 0) break;
                        await output.WriteAsync(buffer.AsMemory(0, read), token);
                        got += read;
                        if (total is > 0) download.Progress?.Report(Math.Clamp((double)got / total.Value, 0, 1));
                    }
                }
            }
            catch (OperationCanceledException) { failure = null; }
            catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException) { failure = OnlineModelHelpers.Tagged(ex); }
            catch (Exception ex)   // e.g. a header name the plugin got wrong: the download must still end (Finish below)
            {
                Instance.Entry.Log.Warning(PluginLog.L("The download failed."), "download with headers: " + ex.Message);
                failure = "[" + (int)ErrorCode.InvalidArgument + "] " + ex.GetType().Name;
            }
            Dispatcher.UIThread.Post(() => Finish(download, failure));
        }, CancellationToken.None);
        return new(ErrorCode.Success);
    }

    /// <summary>True when an operation whose browser is gone had already completed (its file is then kept, not deleted).</summary>
    private static bool CompletedQuietly(Download d)
    {
        try { return d.Operation?.State == CoreWebView2DownloadState.Completed; }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or ObjectDisposedException)
        { return File.Exists(d.Path) && !File.Exists(d.Path + ".crdownload"); }
    }

    private void Finish(Download download, string? failure)
    {
        if (download.Finished.Task.IsCompleted) return;
        downloads.Remove(download);
        UpdateProgress();
        if (failure is { Length: > 0 } && !Retiring) download.Progress?.Fail(OnlineFailureText.Download(failure));
        else download.Progress?.End();
        if (failure is "" && !Retiring)
        {
            var work = ProcessAsync(download);
            processing.Add(work);
            UpdateProgress();
            _ = work.ContinueWith(t => { processing.Remove(t); UpdateProgress(); download.Finished.TrySetResult(); }, TaskScheduler.FromCurrentSynchronizationContext());
            return;
        }
        if (failure is "" && File.Exists(download.Path))
        {
            var keeping = KeepStoppedAsync(download.Path, "unknown", download.Directory);
            processing.Add(keeping);
            _ = keeping.ContinueWith(t => { processing.Remove(t); download.Finished.TrySetResult(); }, TaskScheduler.FromCurrentSynchronizationContext());
            return;
        }
        // Deleted off the UI thread; the download counts as ended once its folder is gone.
        var cleanup = Task.Run(() => PluginArchive.TryDelete(download.Directory));
        processing.Add(cleanup);
        _ = cleanup.ContinueWith(t => { processing.Remove(t); download.Finished.TrySetResult(); }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    /// <summary>A finished file whose handling the source's retirement stopped: moved to the downloads folder (it may be the only
    /// copy); when the move fails the work folder stays.</summary>
    private async Task KeepStoppedAsync(string path, string kind, string workDirectory)
    {
        try
        {
            await KeepAsync(path, kind, services.DownloadFolder(), LocalText.Get("Saved to {0}."));
            await Task.Run(() => PluginArchive.TryDelete(workDirectory));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { Vela.Application.Diagnostics.AppLog.Warning("plugins", "download kept in " + workDirectory + ": " + ex.Message); }
    }

    // ---- handling ----

    /// <summary>Runs on_download (or the default table) and carries out its answer. Files the user is meant to keep are never deleted;
    /// only Skip and a cancelled tick list drop them.</summary>
    private Task ProcessAsync(Download download) => ProcessFileAsync(download.Path, download.Name, download.Url, download.Mime, download.Directory);

    internal async Task<PluginOpenOutcome?> ProcessFileAsync(string path, string name, string url, string mime, string workDirectory)
    {
        PluginOpenOutcome? outcome = null;
        var keepWork = false;
        var kind = "unknown";
        try
        {
            kind = await Task.Run(() => DownloadHandling.Detect(path));
            DownloadAction? action = null;
            if (Instance.Has(Source.Spec.Id, "download"))
            {
                var file = new Dictionary<string, string> { ["path"] = path, ["name"] = name, ["url"] = url, ["mime"] = mime, ["kind"] = kind };
                var answer = await host.InvokeAsync(Instance, "download", Source.Spec.Id, Info(workDirectory), file, this, workDirectory, life.Token);
                if (answer.Ok) action = DownloadHandling.FromAnswer(answer.Value);
                else if (answer.Code == ErrorCode.Cancelled && Stopping) return null;   // turned off, not given up: the file is kept (finally)
                else if (answer.Code == ErrorCode.Cancelled) action = DownloadAction.Skip;
                else action = DownloadAction.Save;
            }
            if (Stopping) return null;
            action ??= await DownloadHandling.DefaultAsync(path, kind, workDirectory, async models =>
            {
                var shown = models.Select(m => Path.GetRelativePath(workDirectory, m)).ToArray();
                var chosen = await services.ChooseAsync(shown, LocalText.Get("Choose the models to open"), life.Token);
                return chosen is null ? new KernelResult<IReadOnlyList<string>>(ErrorCode.Cancelled, null)
                    : new(ErrorCode.Success, models.Where((m, i) => chosen.Contains(shown[i])).ToArray());
            }, life.Token);
            if (Stopping) return null;
            var folder = services.DownloadFolder();
            switch (action.Kind)
            {
                case "skip":
                    outcome = PluginOpenOutcome.Skipped;
                    break;
                case "open":
                    var paths = action.Paths.Where(p => DownloadHandling.Inside(p, workDirectory)).ToArray();
                    if (paths.Length != action.Paths.Count) Instance.Entry.Log.Warning(PluginLog.L("Open ignores files outside this download's folder."));
                    if (paths.Length == 0) { await KeepAsync(path, kind, folder, LocalText.Get("Not opened; the file was saved to {0}.")); outcome = PluginOpenOutcome.Failed; break; }
                    // Opened from the downloads folder so the project keeps a lasting source path; an OBJ takes its .mtl files and textures along.
                    var moved = await Task.Run(() => paths.Select(p => DownloadHandling.MoveModelToDownloads(p, folder, p == path ? kind : DownloadHandling.Detect(p), workDirectory)).ToArray());
                    outcome = await services.OpenAsync(moved);
                    if (outcome is PluginOpenOutcome.NotNow or PluginOpenOutcome.Failed)
                    {
                        // Not opened: the download itself (e.g. the zip the models came from) is kept as well.
                        if (!paths.Contains(path) && File.Exists(path)) await Task.Run(() => DownloadHandling.MoveToDownloads(path, folder, kind is "zip" ? kind : null));
                        services.Notify(string.Format(CultureInfo.CurrentCulture, LocalText.Get("Not opened; the file was saved to {0}."), moved[0]));
                    }
                    break;
                default:
                    await KeepAsync(path, kind, folder, LocalText.Get("Saved to {0}."));
                    outcome = PluginOpenOutcome.NotNow;
                    break;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            Instance.Entry.Log.Warning(PluginLog.L("The downloaded file could not be handled."), ex.Message);
            if (ex is not OperationCanceledException) outcome = PluginOpenOutcome.Failed;
            // A move failed part way: whatever is still in the work folder stays there (it may be the only copy).
            if (ex is not OperationCanceledException) keepWork = true;
            // An OBJ whose materials could not be taken along stays in the work folder (moving it alone would separate it from its textures).
            if (ex is not OperationCanceledException && File.Exists(path) && kind == "obj")
            {
                Instance.Entry.Log.Warning(PluginLog.L("The downloaded file was kept in the plugin's data folder."), "download kept in " + workDirectory);
                services.Notify(string.Format(CultureInfo.CurrentCulture, LocalText.Get("Not opened; the file was saved to {0}."), path));
            }
            else if (ex is not OperationCanceledException && File.Exists(path))
            {
                try { await KeepAsync(path, "unknown", services.DownloadFolder(), LocalText.Get("Not opened; the file was saved to {0}.")); }
                catch (Exception again) when (again is IOException or UnauthorizedAccessException)
                {
                    // The downloads folder cannot take it: the work folder stays, it holds the only copy.
                    keepWork = true;
                    Instance.Entry.Log.Warning(PluginLog.L("The downloaded file was kept in the plugin's data folder."), "download kept in " + workDirectory + ": " + again.Message);
                    services.Notify(string.Format(CultureInfo.CurrentCulture, LocalText.Get("Not opened; the file was saved to {0}."), path));
                }
            }
        }
        finally
        {
            // Stopped part way (the source was turned off): only an explicit Skip or a cancelled tick list drops a finished file.
            if (outcome is null && !keepWork && File.Exists(path)) { await KeepStoppedAsync(path, kind, workDirectory); keepWork = true; }
            if (!keepWork) await Task.Run(() => PluginArchive.TryDelete(workDirectory));   // up to 10000 unpacked files
        }
        return outcome;
    }

    private async Task KeepAsync(string path, string kind, string folder, string format)
    {
        var work = Path.GetDirectoryName(Path.GetFullPath(path)) ?? folder;
        var target = await Task.Run(() => DownloadHandling.MoveModelToDownloads(path, folder, DownloadHandling.ModelKinds.Contains(kind) || kind == "zip" ? kind : null, work));
        services.Notify(string.Format(CultureInfo.CurrentCulture, format, target));
    }

    // ---- retire ----

    /// <summary>Disable / uninstall / update: refuses new work, cancels every running download and waits until each has stopped and every
    /// handling has ended; only then the browser is released.</summary>
    public Task RetireAsync() => retiring ??= RetireCoreAsync();

    private async Task RetireCoreAsync()
    {
        IsVisible = false;
        life.Cancel();
        expected?.Started.TrySetResult(new(ErrorCode.Cancelled));
        foreach (var c in linkCalls.ToArray()) c.Cancel();
        var waits = new List<Task>();
        foreach (var d in downloads.ToArray())
        {
            try { d.Operation?.Cancel(); } catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException) { }
            d.HttpCancel?.Cancel();
            waits.Add(d.Finished.Task);
        }
        waits.AddRange(processing);
        await Task.WhenAll(waits);
        content.Children.Clear();   // the browser leaves the tree: its window and controller close
        browser = null;
        host.ViewReleased(Instance.Entry.Id);
    }

    /// <summary>Only http and https go to the system browser. Anything else a page can ask for (file:, ms-*:, other registered
    /// handlers) would be run by the shell, so it is refused.</summary>
    internal static bool IsWebAddress(Uri uri) =>
        uri.IsAbsoluteUri && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) && !string.IsNullOrEmpty(uri.Host);

    /// <summary>Hands a web address to the system browser; false when the address is not http(s) and was refused.</summary>
    internal static bool OpenExternal(Uri uri)
    {
        if (!IsWebAddress(uri))
        {
            Vela.Application.Diagnostics.AppLog.Warning("home", "refused to open a non-web address outside the app: " + uri.Scheme + ":");
            return false;
        }
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        { Vela.Application.Diagnostics.AppLog.Warning("home", "open in browser failed: " + ex.Message); }
        return true;
    }

    private static Button ToolButton(string tip, string glyph)
    {
        var button = new Button { Content = glyph, FontSize = 18, Width = 36, Height = 32, Margin = new Thickness(0, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center,
            Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
        ToolTip.SetTip(button, LocalText.Get(tip));
        return button;
    }
}
