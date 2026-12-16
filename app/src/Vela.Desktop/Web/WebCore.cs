using Avalonia.Controls;

namespace Vela.Desktop.Web;

/// <summary>
/// The web view the app's pages use (D-PKG-005): the part of Edge WebView2's <c>CoreWebView2</c> the app calls, with the same member
/// names, so one page works on both browsers. Windows: <see cref="WebView2Host"/> (Edge WebView2); macOS: <see cref="WkWebViewHost"/>
/// (the system WKWebView, as OrcaSlicer and Bambu Studio use on the Mac: OrcaSlicer src/slic3r/GUI/Widgets/WebView.cpp, wxWebView's
/// WebKit backend). Everything runs on the UI thread.
/// </summary>
internal interface IWebCore
{
    /// <summary>The address of the page now shown (empty before the first page).</summary>
    string Source { get; }
    bool CanGoBack { get; }
    IWebSettings Settings { get; }
    IWebCookies CookieManager { get; }

    void Navigate(string uri);
    void NavigateToString(string html);
    void GoBack();
    void Reload();

    /// <summary>Runs a script in the page; the result is the JSON of its value ("null" without one), as WebView2 gives it.</summary>
    Task<string> ExecuteScriptAsync(string script);

    /// <summary>A script that runs before the page's own scripts in every page opened after this call (top frame).</summary>
    Task AddScriptToExecuteOnDocumentCreatedAsync(string script);

    /// <summary>Sends JSON to the page: <c>window.chrome.webview</c>'s "message" listeners get it as <c>event.data</c>.</summary>
    void PostWebMessageAsJson(string json);

    /// <summary>
    /// Serves <paramref name="folder"/> under the host name <paramref name="host"/> and returns the origin to open its files with,
    /// without a trailing slash: <c>https://&lt;host&gt;</c> with WebView2 (virtual host mapping), <c>vela-web://&lt;host&gt;</c>
    /// with WKWebView (a URL scheme handler: WKWebView cannot serve https addresses itself).
    /// </summary>
    string SetVirtualHostNameToFolderMapping(string host, string folder, WebFolderAccess access);

    event EventHandler? SourceChanged;
    event EventHandler? HistoryChanged;
    event EventHandler<WebNavigationStartingEventArgs>? NavigationStarting;
    event EventHandler<WebNavigationCompletedEventArgs>? NavigationCompleted;
    event EventHandler<WebNewWindowRequestedEventArgs>? NewWindowRequested;
    event EventHandler<WebExternalSchemeEventArgs>? LaunchingExternalUriScheme;
    event EventHandler<WebMessageReceivedEventArgs>? WebMessageReceived;
    event EventHandler<WebDownloadStartingEventArgs>? DownloadStarting;
}

internal interface IWebSettings
{
    bool AreDevToolsEnabled { get; set; }
    bool IsStatusBarEnabled { get; set; }
    bool IsZoomControlEnabled { get; set; }
}

internal interface IWebCookies
{
    /// <summary>The cookies sent to <paramref name="uri"/>; every cookie of the profile for an empty address.</summary>
    Task<IReadOnlyList<WebCookie>> GetCookiesAsync(string uri);
    void DeleteCookie(WebCookie cookie);
}

/// <summary>A cookie of the web view's profile; <see cref="Native"/> is the browser's own object (used to delete it).</summary>
internal sealed record WebCookie(string Name, string Value, string Domain, string Path, object Native);

internal enum WebFolderAccess { Allow, DenyCors }

/// <summary>Why a navigation failed: the names of WebView2's <c>CoreWebView2WebErrorStatus</c> (WKWebView's errors are mapped to them).</summary>
internal enum WebErrorStatus
{
    Unknown, CertificateCommonNameIsIncorrect, CertificateExpired, ClientCertificateContainsErrors, CertificateRevoked, CertificateIsInvalid,
    ServerUnreachable, Timeout, ErrorHttpInvalidServerResponse, ConnectionAborted, ConnectionReset, Disconnected, CannotConnect,
    HostNameNotResolved, OperationCanceled, RedirectFailed, UnexpectedError, ValidAuthenticationCredentialsRequired,
    ValidProxyAuthenticationRequired,
}

internal sealed class WebNavigationStartingEventArgs(string uri, ulong navigationId) : EventArgs
{
    public string Uri { get; } = uri;
    public ulong NavigationId { get; } = navigationId;
    public bool Cancel { get; set; }
}

internal sealed class WebNavigationCompletedEventArgs(bool isSuccess, ulong navigationId, WebErrorStatus status) : EventArgs
{
    public bool IsSuccess { get; } = isSuccess;
    public ulong NavigationId { get; } = navigationId;
    public WebErrorStatus WebErrorStatus { get; } = status;
}

internal sealed class WebNewWindowRequestedEventArgs(string uri) : EventArgs
{
    public string Uri { get; } = uri;
    public bool Handled { get; set; }
}

internal sealed class WebExternalSchemeEventArgs(string uri) : EventArgs
{
    public string Uri { get; } = uri;
    public bool Cancel { get; set; }
}

/// <summary>A message the page sent with <c>window.chrome.webview.postMessage</c>: a string, or any other value as JSON.</summary>
internal sealed class WebMessageReceivedEventArgs(string source, string? text, string json) : EventArgs
{
    /// <summary>The address of the page that sent it.</summary>
    public string Source { get; } = source;
    public string WebMessageAsJson { get; } = json;

    /// <summary>The message when the page sent a string; throws <see cref="ArgumentException"/> otherwise (as WebView2 does).</summary>
    public string TryGetWebMessageAsString() => text ?? throw new ArgumentException("the web message is not a string");
}

internal enum WebDownloadState { InProgress, Interrupted, Completed }

/// <summary>A download the page started (WebView2's <c>CoreWebView2DownloadOperation</c>).</summary>
internal interface IWebDownload
{
    string Uri { get; }
    string? MimeType { get; }
    WebDownloadState State { get; }
    long BytesReceived { get; }
    ulong? TotalBytesToReceive { get; }
    bool CanResume { get; }
    /// <summary>Why it stopped: WebView2's <c>CoreWebView2DownloadInterruptReason</c> name ("UserCanceled", "Network…", …).</summary>
    string InterruptReason { get; }
    void Resume();
    void Cancel();
    event EventHandler? BytesReceivedChanged;
    event EventHandler? StateChanged;
}

internal sealed class WebDownloadStartingEventArgs(IWebDownload download, string resultFilePath) : EventArgs
{
    public IWebDownload DownloadOperation { get; } = download;
    /// <summary>Where the file goes; the handler may change it before it returns.</summary>
    public string ResultFilePath { get; set; } = resultFilePath;
    public bool Cancel { get; set; }
    /// <summary>The app shows the download itself (WebView2: no download bubble).</summary>
    public bool Handled { get; set; }
}

/// <summary>
/// The web view control: a native view above the Avalonia content in its area (Windows: a child HWND; macOS: an NSView), created when
/// the control enters the visual tree. <see cref="Ready"/> gives the page interface once the browser has started; <see cref="Failed"/>
/// the reason when it cannot start (no WebView2 runtime on Windows).
/// </summary>
internal abstract class WebHost : NativeControlHost
{
    /// <summary>The web view of this system; <paramref name="profileFolder"/> keeps its cookies and storage apart from other profiles.</summary>
    public static WebHost Create(string profileFolder) =>
        OperatingSystem.IsMacOS() ? new WkWebViewHost(profileFolder) : new WebView2Host(profileFolder);

    /// <summary>The origin <see cref="IWebCore.SetVirtualHostNameToFolderMapping"/> serves <paramref name="host"/> under on this system.</summary>
    public static string VirtualOrigin(string host) => (OperatingSystem.IsMacOS() ? WkWebViewHost.Scheme : "https") + "://" + host;

    public abstract IWebCore? Core { get; }

    public event Action<IWebCore>? Ready;

    public event Action<string>? Failed;

    public abstract void Navigate(Uri uri);

    protected void OnReady(IWebCore core) => Ready?.Invoke(core);

    protected void OnFailed(string reason) => Failed?.Invoke(reason);
}
