using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Vela.Application;
using Vela.Localization;

namespace Vela.Desktop.Web;

/// <summary>
/// The offer to install a missing WebView2 Runtime (D-PKG-002): what needs it, "Install now" (download, signature check, install, in
/// the background; the download can be cancelled), "Manual download" (Microsoft's page in the browser), "Later", and "Don't show this
/// again". OrcaSlicer 2.5.2 asks the same with a Yes / No message box at start-up (GUI_App.cpp init_webview_runtime).
/// </summary>
internal sealed class WebView2InstallDialog : Window
{
    internal const string TitleText = "Install the WebView2 component";
    internal const string NeedText = "Online models and sign-in need the Microsoft WebView2 component, which this computer does not have yet.";
    internal const string OfferText = "Click \"Install now\" (about 2 MB, needs the internet): the software downloads Microsoft's installer from Microsoft and installs the component. Slicing and printing work without it.";
    internal const string InstallText = "Install now", ManualText = "Manual download", LaterText = "Not now", NoMoreText = "Don't offer this again";
    internal const string DownloadingText = "Downloading Microsoft's installer...";
    internal const string VerifyingText = "Checking that the file is signed by Microsoft...";
    internal const string InstallingText = "Installing the WebView2 component (this can take a few minutes)...";
    internal const string InstalledText = "Installed. Open the online model page or the sign-in window again; if it stays blank, restart the software.";
    internal const string DryRunText = "Test mode: the installer was downloaded and its Microsoft signature checked; it was not run.";
    internal const string CancelledText = "Download cancelled.";
    internal const string DownloadFailedText = "The download failed (%1%). Check the internet connection and try again, or use \"Manual download\".";
    internal const string NotSignedText = "The downloaded file is not signed by Microsoft, so it was not run. Try again, or use \"Manual download\".";
    internal const string InstallerFailedText = "The installer stopped with code %1%. Try again, or use \"Manual download\".";
    internal const string StillMissingText = "The installer finished, but the component is still not found. Restart the software; if it is still missing, use \"Manual download\".";

    private readonly Func<IProgress<WebView2InstallStage>, CancellationToken, Task<WebView2InstallResult>> install;
    private readonly TextBlock status = new() { Name = "WebView2Status", TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly ProgressBar progress = new() { Name = "WebView2Progress", IsIndeterminate = true, IsVisible = false, Height = 4, MinHeight = 4 };
    private readonly Button installButton, manualButton, laterButton;
    private readonly CheckBox noMore;
    private CancellationTokenSource? running;

    internal WebView2InstallResult? Result { get; private set; }
    internal bool DontOfferAgain => noMore.IsChecked == true;
    internal Task? Installing { get; private set; }

    internal WebView2InstallDialog(Func<IProgress<WebView2InstallStage>, CancellationToken, Task<WebView2InstallResult>>? install = null)
    {
        this.install = install ?? ((p, c) => WebView2Runtime.InstallAsync(p, c));
        Title = LocalText.Get(TitleText);
        Name = "WebView2InstallDialog"; Width = 520; SizeToContent = SizeToContent.Height; CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        FontFamily = ShellStyles.SourceFont; FontSize = ShellStyles.BodyFontSize; Background = ShellStyles.Surface;
        var body = new StackPanel { Margin = new Thickness(24, 20, 24, 12), Spacing = 12 };
        body.Children.Add(new TextBlock { Name = "WebView2Need", Text = LocalText.Get(NeedText), TextWrapping = TextWrapping.Wrap, FontWeight = FontWeight.SemiBold });
        body.Children.Add(new TextBlock { Name = "WebView2Offer", Text = LocalText.Get(OfferText), TextWrapping = TextWrapping.Wrap, Foreground = ShellStyles.MutedInk });
        body.Children.Add(progress);
        body.Children.Add(status);
        noMore = new CheckBox { Name = "WebView2NoMore", Content = LocalText.Get(NoMoreText) };
        body.Children.Add(noMore);

        installButton = Action("WebView2Install", InstallText); installButton.IsDefault = true;
        manualButton = Action("WebView2Manual", ManualText);
        laterButton = Action("WebView2Later", LaterText); laterButton.IsCancel = true;
        installButton.Click += (_, _) => StartInstall();
        manualButton.Click += (_, _) => OpenManualDownload();
        laterButton.Click += (_, _) => { if (running is { } cts) cts.Cancel(); else Close(); };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right,
            Children = { installButton, manualButton, laterButton } };
        var footer = new Border { Padding = new Thickness(24, 12), BorderBrush = ShellStyles.Outline, BorderThickness = new Thickness(0, 1, 0, 0), Child = buttons };
        var root = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer); root.Children.Add(body);
        Content = root;
        Closing += (_, _) => running?.Cancel(); // a running installer goes on; only the download stops
    }

    private static Button Action(string name, string text) =>
        new() { Name = name, Content = LocalText.Get(text), MinWidth = 84, MinHeight = 34, Padding = new Thickness(16, 6) };

    private void StartInstall()
    {
        if (running is not null) return;
        running = new CancellationTokenSource();
        installButton.IsEnabled = false; manualButton.IsEnabled = false;
        laterButton.Content = LocalText.Get("Cancel");
        progress.IsVisible = true; status.IsVisible = true;
        var stages = new Progress<WebView2InstallStage>(stage =>
        {
            status.Text = LocalText.Get(stage switch
            {
                WebView2InstallStage.Downloading => DownloadingText,
                WebView2InstallStage.Verifying => VerifyingText,
                _ => InstallingText,
            });
            // the installer cannot be stopped once it runs
            laterButton.IsEnabled = stage != WebView2InstallStage.Installing;
        });
        Installing = RunAsync(stages, running.Token);
    }

    private async Task RunAsync(IProgress<WebView2InstallStage> stages, CancellationToken cancel)
    {
        WebView2InstallResult result;
        try { result = await install(stages, cancel); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { result = new(WebView2InstallStatus.InstallerFailed, ex.Message); }
        await Dispatcher.UIThread.InvokeAsync(() => Show(result));
    }

    internal void Show(WebView2InstallResult result)
    {
        Result = result;
        running?.Dispose(); running = null;
        progress.IsVisible = false; status.IsVisible = true;
        status.Text = Describe(result);
        status.Foreground = result.Status is WebView2InstallStatus.Installed or WebView2InstallStatus.DryRun ? ShellStyles.Accent : ThemePalette.Brush("#C0392B");
        var done = result.Status is WebView2InstallStatus.Installed;
        installButton.IsVisible = !done; installButton.IsEnabled = true;
        manualButton.IsEnabled = true;
        laterButton.IsEnabled = true;
        laterButton.Content = LocalText.Get(done ? "Close" : LaterText);
        if (done) { noMore.IsVisible = false; laterButton.IsDefault = true; }
        Vela.Application.Diagnostics.AppLog.Info("web", "WebView2 install: " + result.Status + (result.Detail is { } d ? " (" + d + ")" : ""));
    }

    internal static string Describe(WebView2InstallResult result) => result.Status switch
    {
        WebView2InstallStatus.Installed => LocalText.Get(InstalledText),
        WebView2InstallStatus.DryRun => LocalText.Get(DryRunText),
        WebView2InstallStatus.Cancelled => LocalText.Get(CancelledText),
        WebView2InstallStatus.DownloadFailed => LocalText.Get(DownloadFailedText).Replace("%1%", result.Detail ?? "", StringComparison.Ordinal),
        WebView2InstallStatus.NotSigned => LocalText.Get(NotSignedText),
        WebView2InstallStatus.InstallerFailed => LocalText.Get(InstallerFailedText).Replace("%1%", result.Detail ?? "", StringComparison.Ordinal),
        _ => LocalText.Get(StillMissingText),
    };

    private static void OpenManualDownload()
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(WebView2Runtime.ManualDownloadUrl) { UseShellExecute = true })?.Dispose(); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        { Vela.Application.Diagnostics.AppLog.Warning("web", "browser not opened: " + ex.Message); }
    }
}

/// <summary>When the offer is shown (D-PKG-002 2.1): once per run, after start-up or when a web page finds no runtime, unless the user
/// chose "Don't offer this again"; never in an isolated command-line instance or a headless test (except with
/// <see cref="WebView2Runtime.MissingTestVariable"/>).</summary>
internal static class WebView2Prompt
{
    private static bool offered;
    internal static Func<WebView2PromptPreferenceStore> Store = () => new(Path.Combine(DataRoot.Root, "preferences.json"));

    /// <summary>After start-up (the start-up guide, if any, is done).</summary>
    internal static async Task OfferAtStartupAsync(Window owner)
    {
        if (!OperatingSystem.IsWindows() || offered) return;
        bool skip;
        try { skip = await Task.Run(() => WebView2Runtime.IsInstalled || !Allowed()); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
        if (skip) return;
        await ShowAsync(owner);
    }

    /// <summary>A web control found no runtime (on the UI thread).</summary>
    internal static void OfferForPage(Visual? where)
    {
        if (!OperatingSystem.IsWindows() || offered) return;
        Dispatcher.UIThread.Post(async () =>
        {
            if (offered) return;
            Window? owner = where is null ? null : TopLevel.GetTopLevel(where) as Window;
            if (owner is not { IsVisible: true })
                owner = (Avalonia.Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
            if (owner is not { IsVisible: true }) return;
            bool allowed;
            try { allowed = await Task.Run(Allowed); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
            if (allowed) await ShowAsync(owner);
        }, DispatcherPriority.Background);
    }

    private static bool Allowed()
    {
        if (Avalonia.Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime) return false;
        if (Vela.Desktop.Cli.DeviceCommands.IsolatedInstance && !WebView2Runtime.SimulatedMissing) return false;
        return !Store().Load();
    }

    private static async Task ShowAsync(Window owner)
    {
        if (offered) return;
        offered = true;
        var dialog = new WebView2InstallDialog();
        DialogChrome.Apply(dialog);
        await dialog.ShowDialog(owner);
        if (dialog.DontOfferAgain)
        {
            var saved = await Task.Run(() => Store().Save(true));
            if (!saved.IsSuccess) Vela.Application.Diagnostics.AppLog.Warning("web", "WebView2 offer preference not saved: " + saved.ErrorCode + " " + saved.Message);
        }
    }

    /// <summary>Tests: forget that the offer was shown.</summary>
    internal static void ResetForTests() => offered = false;
}
