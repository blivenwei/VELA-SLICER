using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Vela.Contracts;
using Vela.Desktop.Plugins;
using Vela.Update;
namespace Vela.Desktop.Updates;

/// <summary>
/// The update dialog (D-PKG-003 5), opened by the title bar's download arrow or "Check for updates"; Bambu Studio's UpdateVersionDialog in
/// purpose: the new version, its date, the notes in the interface language, how much is downloaded; "Update now" (only then is anything
/// downloaded) and "Not now" (owner 12-15: no "Skip this version"; the arrow is all that shows a newer version, so there is nothing to
/// silence). When the changed files cannot be installed in place it says why and offers "Open download page" instead (as Bambu Studio and
/// OrcaSlicer always do). While downloading: progress, "Cancel download", "Continue in background". When
/// downloaded: "Restart and update", "Update when I close".
/// </summary>
internal sealed class UpdateDialog : Window
{
    internal const string TitleText = "Software update";
    internal const string HeadingText = "Vela Slicer.NET %1% is available";
    internal const string CurrentText = "You have version %1%.";
    internal const string ReleasedText = "Released %1%.";
    internal const string NotesText = "What's new";
    internal const string PreparingText = "Checking which files have changed...";
    internal const string SizeText = "Only the changed files are downloaded: about %1% (%2% files).";
    internal const string WholeSizeText = "About %1% will be downloaded (this connection does not allow fetching single files).";
    internal const string DownloadText = "Update now", LaterText = "Not now", PageText = "Open download page";
    internal const string InstallerRequiredText = "This version has to be installed with its installer. Your settings and data are kept.";
    internal const string PageOnlyText = "This copy cannot be updated in place. Download the new version from the release page; your settings and data are kept.";
    internal const string DownloadingText = "Downloading: %1% of %2%";
    internal const string CancelDownloadText = "Cancel download", HideText = "Continue in background";
    internal const string ReadyText = "The update is downloaded. To install it, Vela Slicer.NET closes, replaces the changed files and starts again.";
    internal const string RestartText = "Restart and update", OnCloseText = "Update when I close";
    internal const string AdminText = "Vela Slicer.NET is installed in a folder that needs administrator rights, so Windows will ask you once to confirm the update.";
    internal const string BusyText = "A slicing, saving or sending task is running. Install the update when it has finished.";
    internal const string MonitorText = "Prints running on a printer go on; the app's live monitoring stops while it restarts.";
    internal const string DownloadFailedText = "The download did not work: %1%";
    internal const string RetryText = "Try again";
    internal const string CancelledText = "Download cancelled.";
    internal const string MismatchText = "The downloaded files do not match the release. Nothing was changed.";

    private readonly ReleaseInfo release;
    private TextBox? notesBox;
    private readonly TextBlock status = new() { Name = "UpdateStatus", TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock note = new() { Name = "UpdateNote", TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly ProgressBar progress = new() { Name = "UpdateProgress", Minimum = 0, Maximum = 1, Height = 4, MinHeight = 4, IsVisible = false };
    private readonly StackPanel buttons = new() { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
    private UpdateOffer? offer;

    internal UpdateDialog(ReleaseInfo release)
    {
        this.release = release;
        Name = "UpdateDialog"; Title = LocalText.Get(TitleText); Width = 580; SizeToContent = SizeToContent.Height; CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        FontFamily = ShellStyles.SourceFont; FontSize = ShellStyles.BodyFontSize; Background = ShellStyles.Surface;
        var service = UpdateCoordinator.Service;
        var body = new StackPanel { Margin = new Thickness(24, 20, 24, 12), Spacing = 10 };
        body.Children.Add(new TextBlock { Name = "UpdateHeading", Text = UpdateCoordinator.F(HeadingText, release.Version.ToString()), FontSize = 17, FontWeight = FontWeight.SemiBold });
        var facts = UpdateCoordinator.F(CurrentText, service.CurrentVersion.ToString());
        if (release.Published is { } at) facts += " " + UpdateCoordinator.F(ReleasedText, at.ToLocalTime().ToString("d", CultureInfo.CurrentCulture));
        body.Children.Add(new TextBlock { Name = "UpdateFacts", Text = facts, Foreground = ShellStyles.MutedInk });
        var notes = NotesFor(release.Body, LocalText.Current.Language);
        var notesTitle = new TextBlock { Text = LocalText.Get(NotesText), FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 4, 0, 0), IsVisible = notes.Length > 0 };
        notesBox = new TextBox
        {
            Name = "UpdateNotes", Text = notes, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, MaxHeight = 240, MinHeight = 80,
            BorderThickness = new Thickness(1), BorderBrush = ShellStyles.Outline, IsVisible = notes.Length > 0,
        };
        notesBox.PropertyChanged += (_, e) => { if (e.Property == IsVisibleProperty) notesTitle.IsVisible = notesBox.IsVisible; };
        body.Children.Add(notesTitle);
        body.Children.Add(notesBox);
        body.Children.Add(progress);
        body.Children.Add(status);
        body.Children.Add(note);
        var footer = new Border { Padding = new Thickness(24, 12), BorderBrush = ShellStyles.Outline, BorderThickness = new Thickness(0, 1, 0, 0), Child = buttons };
        var root = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer); root.Children.Add(body);
        Content = root;
        UpdateCoordinator.Changed += Refresh;
        Closed += (_, _) => UpdateCoordinator.Changed -= Refresh;
        if (UpdateCoordinator.Offer is { } known && known.Release.Version == release.Version && (UpdateCoordinator.Downloading || UpdateCoordinator.LastDownload is { Success: true }))
        { offer = known; ShowManifestNotes(known); Refresh(); }
        else { ShowPreparing(); Prepared = PrepareAsync(); }
    }

    /// <summary>Tests: the preparation started when the dialog opened.</summary>
    internal Task? Prepared { get; }

    /// <summary>The notes in <paramref name="language"/>: the release text GitHub shows (Markdown, as written), cut to its "## English" /
    /// "## 中文" / "## 繁體中文" section the way build-packages.ps1 reads notes.md (other "##" headings stay in the section they are in) (zh_TW falls back to 中文, anything else to English);
    /// the whole text when it has no such sections.</summary>
    internal static string NotesFor(string body, string? language)
    {
        var sections = new Dictionary<string, System.Text.StringBuilder>(StringComparer.Ordinal);
        System.Text.StringBuilder? current = null;
        foreach (var line in body.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var heading = System.Text.RegularExpressions.Regex.Match(line, @"^##\s+(.+?)\s*$");
            if (heading.Success)
            {
                var title = heading.Groups[1].Value;
                var key = title.StartsWith("English", StringComparison.Ordinal) ? "en"
                    : title.StartsWith("中文", StringComparison.Ordinal) || title.StartsWith("简体", StringComparison.Ordinal) ? "zh_CN"
                    : title.StartsWith("繁體", StringComparison.Ordinal) || title.StartsWith("繁体", StringComparison.Ordinal) ? "zh_TW" : null;
                // Another heading inside a language's section ("## Known issues") belongs to that section.
                if (key is not null) { current = sections[key] = new System.Text.StringBuilder(); continue; }
            }
            current?.Append(line).Append('\n');
        }
        if (sections.Count == 0) return body.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
        return ReleaseManifest.NotesFor(sections.ToDictionary(kv => kv.Key, kv => kv.Value.ToString().Trim()), language);
    }

    private void ShowPreparing()
    {
        status.Text = LocalText.Get(PreparingText);
        progress.IsVisible = true; progress.IsIndeterminate = true;
        SetButtons(Later());
    }

    private async Task PrepareAsync()
    {
        UpdateOffer prepared;
        try { prepared = await UpdateCoordinator.PrepareAsync(release); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Vela.Application.Diagnostics.AppLog.Warning("update", "prepare failed: " + ex.Message);
            prepared = new(release, OfferKind.PageOnly, PageOnlyReason.Problem, null, null, null, null, null, false, 0, false, ex.Message);
        }
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            offer = prepared;
            ShowManifestNotes(prepared);
            Refresh();
        });
    }

    /// <summary>The manifest's notes (the same notes.md, one language each) when the release text has none for this language.</summary>
    private void ShowManifestNotes(UpdateOffer prepared)
    {
        if (notesBox is { } box && string.IsNullOrWhiteSpace(box.Text) && prepared.Manifest?.NotesFor(LocalText.Current.Language) is { Length: > 0 } text)
        { box.Text = text; box.IsVisible = true; }
    }

    /// <summary>Shows the state of the offer and of a running or finished download.</summary>
    internal void Refresh()
    {
        if (offer is null) return;
        progress.IsIndeterminate = false;
        note.IsVisible = false;
        if (offer.Kind == OfferKind.PageOnly)
        {
            progress.IsVisible = false;
            status.Text = LocalText.Get(offer.Reason == PageOnlyReason.InstallerRequired ? InstallerRequiredText : PageOnlyText);
            SetButtons(Primary("UpdatePage", PageText, () => { UpdateCoordinator.OpenPage(release.PageUrl); Close(); }), Later());
            return;
        }
        if (UpdateCoordinator.Downloading && UpdateCoordinator.Offer?.Release.Version == release.Version)
        {
            var (done, total) = UpdateCoordinator.Progress;
            progress.IsVisible = true;
            progress.Value = total > 0 ? Math.Clamp((double)done / total, 0, 1) : 0;
            status.Text = UpdateCoordinator.F(DownloadingText, Size(done), Size(total > 0 ? total : offer.DownloadBytes));
            SetButtons(Action("UpdateCancelDownload", CancelDownloadText, UpdateCoordinator.CancelDownload), Action("UpdateHide", HideText, Close));
            return;
        }
        var last = UpdateCoordinator.Offer?.Release.Version == release.Version ? UpdateCoordinator.LastDownload : null;
        if (offer.AlreadyStaged || last is { Success: true })
        {
            progress.IsVisible = false;
            status.Text = LocalText.Get(ReadyText);
            var notes = new List<string>();
            var service = UpdateCoordinator.Service;
            if (!service.ProgramWritable) notes.Add(LocalText.Get(AdminText));
            var busy = UpdateCoordinator.WorkspaceBusy;
            if (busy) notes.Add(LocalText.Get(BusyText));
            notes.Add(LocalText.Get(MonitorText));
            note.Text = string.Join("\n", notes); note.IsVisible = true;
            var restart = Primary("UpdateRestart", RestartText, () => _ = RestartAsync());
            restart.IsEnabled = !busy;
            SetButtons(restart, Action("UpdateOnClose", OnCloseText, () => { UpdateCoordinator.UpdateOnClose(release.Version); Close(); }), Later());
            return;
        }
        progress.IsVisible = false;
        if (last is { Success: false } failed)
        {
            status.Text = failed.Problem == StoreProblem.Cancelled ? LocalText.Get(CancelledText) : UpdateCoordinator.F(DownloadFailedText, ProblemText(failed.Problem));
            SetButtons(Primary("UpdateRetry", RetryText, StartDownload), Action("UpdatePage", PageText, () => UpdateCoordinator.OpenPage(release.PageUrl)), Later());
            return;
        }
        var files = offer.Plan?.Blobs.Count ?? 0;
        status.Text = offer.WholePackage ? UpdateCoordinator.F(WholeSizeText, Size(offer.DownloadBytes))
            : UpdateCoordinator.F(SizeText, Size(offer.DownloadBytes), files.ToString(CultureInfo.CurrentCulture));
        SetButtons(Primary("UpdateDownload", DownloadText, StartDownload), Later());
    }

    private void StartDownload()
    {
        if (offer is null) return;
        _ = UpdateCoordinator.StartDownload(offer);
        Refresh();
    }

    private async Task RestartAsync()
    {
        var result = await UpdateCoordinator.RestartAndUpdateAsync(release.Version);
        if (result.IsSuccess) return;
        if (result.ErrorCode == ErrorCode.Busy) { note.Text = LocalText.Get(BusyText); note.IsVisible = true; }
        Vela.Application.Diagnostics.AppLog.Info("update", "restart and update not done: " + result.ErrorCode + " " + result.Message);
    }

    internal static string ProblemText(StoreProblem problem) => problem switch
    {
        StoreProblem.Mismatch or StoreProblem.TooLarge => LocalText.Get(MismatchText),
        StoreProblem.Cancelled => LocalText.Get(CancelledText),
        _ => PluginManagerWindow.ProblemText(problem, 0, null),
    };

    internal static string Size(long bytes) => bytes >= 1024 * 1024
        ? (bytes / 1048576.0).ToString(bytes >= 100L * 1048576 ? "0" : "0.0", CultureInfo.CurrentCulture) + " MB"
        : Math.Max(1, (bytes + 1023) / 1024).ToString(CultureInfo.CurrentCulture) + " KB";

    private Button Later() => Action("UpdateLater", LaterText, Close, cancel: true);

    private void SetButtons(params Button?[] list)
    {
        buttons.Children.Clear();
        foreach (var b in list) if (b is not null) buttons.Children.Add(b);
    }

    private static Button Primary(string name, string text, Action click)
    {
        var b = Action(name, text, click);
        b.IsDefault = true;
        b.Classes.Add("primary");
        return b;
    }

    private static Button Action(string name, string text, Action click, bool cancel = false)
    {
        var b = new Button { Name = name, Content = LocalText.Get(text), MinWidth = 84, MinHeight = 34, Padding = new Thickness(16, 6), IsCancel = cancel };
        b.Click += (_, _) => click();
        return b;
    }
}
