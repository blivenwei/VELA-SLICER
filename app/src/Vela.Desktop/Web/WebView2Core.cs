using Microsoft.Web.WebView2.Core;

namespace Vela.Desktop.Web;

/// <summary><see cref="IWebCore"/> over Edge WebView2's <see cref="CoreWebView2"/>: the same calls, passed through (Windows).</summary>
internal sealed class WebView2Core : IWebCore, IWebSettings, IWebCookies
{
    private readonly CoreWebView2 core;

    internal WebView2Core(CoreWebView2 core)
    {
        this.core = core;
        core.SourceChanged += (_, _) => SourceChanged?.Invoke(this, EventArgs.Empty);
        core.HistoryChanged += (_, _) => HistoryChanged?.Invoke(this, EventArgs.Empty);
        core.NavigationStarting += (_, e) =>
        {
            var a = new WebNavigationStartingEventArgs(e.Uri, e.NavigationId);
            NavigationStarting?.Invoke(this, a);
            if (a.Cancel) e.Cancel = true;
        };
        core.NavigationCompleted += (_, e) => NavigationCompleted?.Invoke(this, new WebNavigationCompletedEventArgs(e.IsSuccess, e.NavigationId,
            Enum.TryParse<WebErrorStatus>(e.WebErrorStatus.ToString(), out var status) ? status : WebErrorStatus.Unknown));
        core.NewWindowRequested += (_, e) =>
        {
            var a = new WebNewWindowRequestedEventArgs(e.Uri);
            NewWindowRequested?.Invoke(this, a);
            if (a.Handled) e.Handled = true;
        };
        core.LaunchingExternalUriScheme += (_, e) =>
        {
            var a = new WebExternalSchemeEventArgs(e.Uri);
            LaunchingExternalUriScheme?.Invoke(this, a);
            if (a.Cancel) e.Cancel = true;
        };
        core.WebMessageReceived += (_, e) =>
        {
            string? text;
            try { text = e.TryGetWebMessageAsString(); } catch (ArgumentException) { text = null; }
            WebMessageReceived?.Invoke(this, new WebMessageReceivedEventArgs(e.Source, text, e.WebMessageAsJson));
        };
        core.DownloadStarting += (_, e) =>
        {
            var a = new WebDownloadStartingEventArgs(new Download(e.DownloadOperation), e.ResultFilePath);
            DownloadStarting?.Invoke(this, a);
            if (a.Cancel) e.Cancel = true;
            if (a.ResultFilePath != e.ResultFilePath) e.ResultFilePath = a.ResultFilePath;
            if (a.Handled) e.Handled = true;
        };
    }

    public string Source => core.Source ?? "";
    public bool CanGoBack => core.CanGoBack;
    public IWebSettings Settings => this;
    public IWebCookies CookieManager => this;

    public bool AreDevToolsEnabled { get => core.Settings.AreDevToolsEnabled; set => core.Settings.AreDevToolsEnabled = value; }
    public bool IsStatusBarEnabled { get => core.Settings.IsStatusBarEnabled; set => core.Settings.IsStatusBarEnabled = value; }
    public bool IsZoomControlEnabled { get => core.Settings.IsZoomControlEnabled; set => core.Settings.IsZoomControlEnabled = value; }

    public void Navigate(string uri) => core.Navigate(uri);
    public void NavigateToString(string html) => core.NavigateToString(html);
    public void GoBack() => core.GoBack();
    public void Reload() => core.Reload();
    public Task<string> ExecuteScriptAsync(string script) => core.ExecuteScriptAsync(script);
    public Task AddScriptToExecuteOnDocumentCreatedAsync(string script) => core.AddScriptToExecuteOnDocumentCreatedAsync(script);
    public void PostWebMessageAsJson(string json) => core.PostWebMessageAsJson(json);

    public string SetVirtualHostNameToFolderMapping(string host, string folder, WebFolderAccess access)
    {
        core.SetVirtualHostNameToFolderMapping(host, folder,
            access == WebFolderAccess.DenyCors ? CoreWebView2HostResourceAccessKind.DenyCors : CoreWebView2HostResourceAccessKind.Allow);
        return "https://" + host;
    }

    public async Task<IReadOnlyList<WebCookie>> GetCookiesAsync(string uri) =>
        (await core.CookieManager.GetCookiesAsync(uri)).Select(c => new WebCookie(c.Name, c.Value, c.Domain, c.Path, c)).ToList();

    public void DeleteCookie(WebCookie cookie)
    {
        if (cookie.Native is CoreWebView2Cookie c) core.CookieManager.DeleteCookie(c);
    }

    public event EventHandler? SourceChanged;
    public event EventHandler? HistoryChanged;
    public event EventHandler<WebNavigationStartingEventArgs>? NavigationStarting;
    public event EventHandler<WebNavigationCompletedEventArgs>? NavigationCompleted;
    public event EventHandler<WebNewWindowRequestedEventArgs>? NewWindowRequested;
    public event EventHandler<WebExternalSchemeEventArgs>? LaunchingExternalUriScheme;
    public event EventHandler<WebMessageReceivedEventArgs>? WebMessageReceived;
    public event EventHandler<WebDownloadStartingEventArgs>? DownloadStarting;

    private sealed class Download : IWebDownload
    {
        private readonly CoreWebView2DownloadOperation op;

        internal Download(CoreWebView2DownloadOperation op)
        {
            this.op = op;
            op.BytesReceivedChanged += (_, _) => BytesReceivedChanged?.Invoke(this, EventArgs.Empty);
            op.StateChanged += (_, _) => StateChanged?.Invoke(this, EventArgs.Empty);
        }

        public string Uri => op.Uri;
        public string? MimeType => op.MimeType;
        public WebDownloadState State => op.State switch
        {
            CoreWebView2DownloadState.Completed => WebDownloadState.Completed,
            CoreWebView2DownloadState.Interrupted => WebDownloadState.Interrupted,
            _ => WebDownloadState.InProgress,
        };
        public long BytesReceived => op.BytesReceived;
        public ulong? TotalBytesToReceive => op.TotalBytesToReceive;
        public bool CanResume => op.CanResume;
        public string InterruptReason => op.InterruptReason.ToString();
        public void Resume() => op.Resume();
        public void Cancel() => op.Cancel();
        public event EventHandler? BytesReceivedChanged;
        public event EventHandler? StateChanged;
    }
}
