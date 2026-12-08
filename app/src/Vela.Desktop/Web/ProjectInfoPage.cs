using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Microsoft.Web.WebView2.Core;
using Vela.Application.ProjectInfo;
using Vela.Localization;

namespace Vela.Desktop.Web;

/// <summary>
/// The Project tab: the reference page <c>resources/web/model/index.html</c> unchanged in <see cref="WebView2Host"/>, fed the
/// reference's <c>show_3mf_info</c> / <c>clear_3mf_info</c> messages. Display only: the "Edit Project Info" buttons are hidden.
/// Attachments are extracted to a temporary folder; images are served from there, other files open with their default program on request.
/// </summary>
internal sealed class ProjectInfoPage : Grid
{
    private const string WebHost = "orca-web.example";
    private const string FilesHost = "vela-project.example";

    // window.wx is the page's channel to the host (globalapi.js SendWXMessage); the edit buttons need an editor.
    // The last section gets a screen of height: otherwise the board cannot scroll it to the top and the menu click does nothing.
    private const string Bridge = "window.wx={postMessage:function(m){window.chrome.webview.postMessage(m);}};"
        + "document.addEventListener('DOMContentLoaded',function(){var s=document.createElement('style');"
        + "s.textContent='#Edit_ProcessBar,#AddModelInfoBtn{display:none!important}#Model_Profile{min-height:calc(100vh - 48px)}';document.head.appendChild(s);});";

    /// <summary>Formats that cannot carry macros or scripts open without a warning (as Lix is_safe_to_open_file_name).</summary>
    private static readonly HashSet<string> SafeExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "jpg", "jpeg", "jfif", "pjpeg", "pjp", "png", "gif", "bmp", "webp", "tif", "tiff",
        "pdf", "txt", "md", "csv", "docx", "xlsx", "pptx",
        "stl", "obj", "3mf", "amf", "ply", "step", "stp", "iges", "igs", "dxf",
        "mp4", "mov", "webm",
    };

    /// <summary>Extensions the reference sends as pictures, plus gif and svg that the page shows as pictures; served from <see
    /// cref="FilesHost"/>.</summary>
    private static readonly HashSet<string> PictureExtensions = new(StringComparer.OrdinalIgnoreCase) { ".jpg", ".jpeg", ".pjpeg", ".png", ".jfif", ".pjp", ".webp", ".bmp", ".gif", ".svg" };

    private readonly WebView2Host browser;
    private readonly TextBlock failure = new() { TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center, Margin = new Avalonia.Thickness(24), IsVisible = false };
    private readonly string? webRoot;
    private readonly string filesRoot = Path.Combine(Vela.Contracts.AppTemp.Run, "vela-project-info-" + Guid.NewGuid().ToString("N"));
    private readonly Func<string, Task<bool>> confirmUnsafe;
    private string? extracted;
    private string message = Clear();
    private bool pageReady;
    private int generation;

    public ProjectInfoPage(string userDataFolder, string? resourcesPath, Func<string, Task<bool>> confirmUnsafe)
    {
        this.confirmUnsafe = confirmUnsafe;
        Background = ShellStyles.Surface;
        browser = new WebView2Host(userDataFolder);
        if (resourcesPath is not null && File.Exists(Path.Combine(resourcesPath, "web", "model", "index.html"))) webRoot = Path.Combine(resourcesPath, "web");
        Children.Add(browser);
        Children.Add(failure);
        if (webRoot is null) { Fail(LocalText.Get("The project page is missing from this installation (resources/web/model).")); return; }
        browser.Failed += reason => Fail(LocalText.Get("The project page could not be shown.") + " (" + reason + ")");
        browser.Ready += core => _ = AttachAsync(core);
    }

    private static Uri PageUri() => new("https://" + WebHost + "/model/index.html?lang=" + PageLanguage(LocalText.Current.Language));

    private static string PageLanguage(string language) => language.Replace('-', '_') switch
    {
        var l when l.Contains('_') => l,
        "es" => "es_ES", "it" => "it_IT", "de" => "de_DE", "cs" => "cs_CZ", "fr" => "fr_FR", "ru" => "ru_RU",
        "ko" => "ko_KR", "tr" => "tr_TR", "pl" => "pl_PL", "lt" => "lt_LT",
        var l => l,
    };

    public void ReloadLanguage()
    {
        if (webRoot is null) return;
        pageReady = false;
        browser.Navigate(PageUri());
    }

    /// <summary>
    /// Reads the project information from the first of <paramref name="candidates"/> that has any and shows it; nothing found
    /// shows the page's "no model information".
    /// </summary>
    public void Refresh(IReadOnlyList<string?> candidates)
    {
        var current = ++generation;
        var previous = extracted;
        _ = Task.Run(() =>
        {
            if (previous is not null) TryDelete(previous);
            foreach (var path in candidates.Where(p => p is { Length: > 0 }).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (Volatile.Read(ref generation) != current) return ((string?)null, (string?)null);
                var folder = Path.Combine(filesRoot, Guid.NewGuid().ToString("N"));
                var info = ProjectInfoReader.Read(path!, folder);
                Vela.Application.Diagnostics.AppLog.Info("project-info", Path.GetFileName(path) + ": "
                    + (info is null ? "unreadable" : info.HasContent ? info.Files.Count + " attachments" : "no information"));
                if (info?.HasContent == true) return (folder, Show(info, folder));
                TryDelete(folder);
            }
            return (null, Clear());
        }).ContinueWith(t => Dispatcher.UIThread.Post(() =>
        {
            var (folder, text) = t.IsCompletedSuccessfully ? t.Result : (null, Clear());
            if (current != generation) { if (folder is not null) _ = Task.Run(() => TryDelete(folder)); return; }
            if (text is null) return;
            extracted = folder;
            message = text;
            Send();
        }), TaskScheduler.Default);
    }

    public void DeleteFiles()
    {
        generation++;
        extracted = null;
        TryDelete(filesRoot);
    }

    private async Task AttachAsync(CoreWebView2 core)
    {
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.IsZoomControlEnabled = false;
        Directory.CreateDirectory(filesRoot);
        core.SetVirtualHostNameToFolderMapping(WebHost, webRoot!, CoreWebView2HostResourceAccessKind.Allow);
        core.SetVirtualHostNameToFolderMapping(FilesHost, filesRoot, CoreWebView2HostResourceAccessKind.Allow);
        core.WebMessageReceived += OnMessage;
        // Links in descriptions go to the system browser; nothing else leaves the page.
        core.NavigationStarting += (_, e) =>
        {
            if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri) || uri.Host == WebHost) return;
            e.Cancel = true;
            if (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) OpenExternal(uri.AbsoluteUri);
        };
        core.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            if (Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)) OpenExternal(uri.AbsoluteUri);
        };
        core.NavigationCompleted += (_, e) =>
        {
            if (e.IsSuccess) { failure.IsVisible = false; browser.IsVisible = true; pageReady = true; Send(); }
            else if (e.WebErrorStatus is not CoreWebView2WebErrorStatus.OperationCanceled) Fail(LocalText.Get("The project page could not be shown.") + " (" + e.WebErrorStatus + ")");
        };
        // window.wx must exist before the page script runs: a navigation started before the registration completes runs without it.
        try { await core.AddScriptToExecuteOnDocumentCreatedAsync(Bridge); }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
        { Vela.Application.Diagnostics.AppLog.Warning("project-info", "bridge script: " + ex.Message); }
        pageReady = false;
        browser.Navigate(PageUri());
    }

    private void OnMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        string command, path = "";
        try
        {
            using var json = JsonDocument.Parse(e.TryGetWebMessageAsString());
            if (json.RootElement.ValueKind != JsonValueKind.Object || !json.RootElement.TryGetProperty("command", out var c) || c.ValueKind != JsonValueKind.String) return;
            command = c.GetString()!;
            if (json.RootElement.TryGetProperty("accessory_path", out var p) && p.ValueKind == JsonValueKind.String) path = p.GetString()!;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException) { return; }
        if (command == "request_3mf_info") { pageReady = true; Send(); }
        else if (command == "open_3mf_accessory" && path.Length > 0) _ = OpenAttachmentAsync(Uri.UnescapeDataString(path));
    }

    private void Send()
    {
        if (pageReady && browser.Core is { } core) _ = core.ExecuteScriptAsync("HandleStudio(" + message + ")");
    }

    /// <summary>Opens an extracted attachment with its default program; only files of the shown project.</summary>
    private async Task OpenAttachmentAsync(string path)
    {
        if (extracted is not { } root) return;
        // A picture the page does not list as one (webp) comes back as its address on the files host.
        var served = "https://" + FilesHost + "/";
        if (path.StartsWith(served, StringComparison.OrdinalIgnoreCase)) path = Path.Combine(filesRoot, path[served.Length..].Replace('/', Path.DirectorySeparatorChar));
        string full;
        try { full = Path.GetFullPath(path); } catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return; }
        if (!full.StartsWith(Path.GetFullPath(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || !File.Exists(full)) return;
        var name = Path.GetFileName(full);
        var dot = name.LastIndexOf('.');
        if ((dot < 0 || !SafeExtensions.Contains(name[(dot + 1)..]))
            && !await confirmUnsafe(string.Format(CultureInfo.CurrentCulture, LocalText.Get("\"{0}\" is not a plain document, image or model file. Opening it may run it as a program or script on this computer.\n\nOnly open attachments from projects you trust. Open it anyway?"), name)))
            return;
        if (extracted != root) return;
        OpenExternal(full);
    }

    private static string Show(ProjectInfoData info, string folder)
    {
        var relative = Path.GetRelativePath(Path.GetDirectoryName(folder)!, folder);
        JsonArray Files(string group) => new(info.Files.Where(f => f.Folder == group).Select(f => (JsonNode)new JsonObject
        {
            ["_filepath"] = f.Path,
            ["filename"] = Uri.EscapeDataString(f.Name),
            ["size"] = (Math.Round(f.Size / (1024.0 * 1024.0) * 1000) / 1000).ToString("0.00", CultureInfo.InvariantCulture) + "MB",
            ["filepath"] = PictureExtensions.Contains(Path.GetExtension(f.Name))
                ? "https://" + FilesHost + "/" + Uri.EscapeDataString(relative) + "/" + Uri.EscapeDataString(f.Folder) + "/" + Uri.EscapeDataString(f.Name)
                : Uri.EscapeDataString(f.Path),
        }).ToArray());
        var model = new JsonObject
        {
            ["model"] = new JsonObject
            {
                ["license"] = info.License,
                ["name"] = Uri.EscapeDataString(info.Name),
                ["author"] = Uri.EscapeDataString(info.Author),
                ["cover_img"] = Uri.EscapeDataString(info.Cover),
                ["description"] = Uri.EscapeDataString(info.Description.Replace("\n", "<br>")),
                ["preview_img"] = Files("Model Pictures"),
                ["upload_type"] = info.Origin,
            },
            ["file"] = new JsonObject { ["BOM"] = Files("Bill of Materials"), ["Assembly"] = Files("Assembly Guide"), ["Other"] = Files("Others") },
            ["profile"] = new JsonObject
            {
                ["name"] = Uri.EscapeDataString(info.ProfileName),
                ["author"] = Uri.EscapeDataString(info.ProfileAuthor),
                ["description"] = Uri.EscapeDataString(info.ProfileDescription),
                ["cover_img"] = Uri.EscapeDataString(info.ProfileCover),
                ["preview_img"] = Files("Profile Pictures"),
            },
        };
        return new JsonObject { ["command"] = "show_3mf_info", ["model"] = model }.ToJsonString();
    }

    private static string Clear() => "{\"command\":\"clear_3mf_info\"}";

    private void Fail(string reason)
    {
        failure.Text = reason;
        failure.IsVisible = true;
        browser.IsVisible = false;
    }

    private static void TryDelete(string folder)
    {
        try { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { Vela.Application.Diagnostics.AppLog.Warning("project-info", "temporary files left: " + ex.Message); }
    }

    private static void OpenExternal(string target)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(target) { UseShellExecute = true }); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        { Vela.Application.Diagnostics.AppLog.Warning("project-info", "open failed: " + ex.Message); }
    }
}
