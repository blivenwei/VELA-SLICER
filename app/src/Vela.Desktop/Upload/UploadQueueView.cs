using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Vela.Application.Upload;
using Vela.F11.Upload;

namespace Vela.Desktop.Upload;

/// <summary>Per-job upload queue list. Pure presentation: actions are callbacks. Uploads never start a print, which the notice
/// line states.</summary>
internal sealed class UploadQueueView : UserControl
{
    private readonly TextBlock printer = new() { Name = "UploadPrinterAddress", VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly StackPanel list = new() { Name = "UploadJobs", Spacing = 6 };
    public Button AddressButton { get; } = new() { Name = "UploadEditAddress", Content = LocalText.Get("Printer address…"), Padding = new Thickness(10, 3) };
    public Func<Guid, Task>? RetryRequested { get; set; }
    public Action<Guid>? ConfirmRequested { get; set; }
    public Action<Guid>? CancelRequested { get; set; }
    public Action<UploadJobView>? ShowBlockedRequested { get; set; }
    /// <summary>Whether an uploaded row may open the live print view (recorded by this session, delivered for sure).</summary>
    public Func<UploadJobView, bool>? LiveViewAvailable { get; set; }
    public Action<UploadJobView>? LiveViewRequested { get; set; }

    public UploadQueueView()
    {
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        header.Children.Add(printer);
        Grid.SetColumn(AddressButton, 1); header.Children.Add(AddressButton);
        var top = new StackPanel { Spacing = 10, Margin = new Thickness(0, 0, 0, 10) };
        top.Children.Add(new TextBlock { Text = LocalText.Get("Upload to printer"), FontSize = 15, FontWeight = FontWeight.SemiBold });
        top.Children.Add(header);
        top.Children.Add(new Border
        {
            Background = ShellStyles.AccentSoft, CornerRadius = new CornerRadius(4), Padding = new Thickness(10, 6),
            Child = new TextBlock { Name = "UploadNoPrintNotice", TextWrapping = TextWrapping.Wrap, Foreground = ShellStyles.AccentText,
                Text = LocalText.Get("Only the file is uploaded; printing does not start automatically. Confirm on the printer before you start printing.") }
        });
        DockPanel.SetDock(top, Dock.Top);
        Content = new DockPanel { Margin = new Thickness(16), Children = { top, new ScrollViewer { Content = list } } };
        Render(null, []);
    }

    public void Render(PrinterAddress? address, IReadOnlyList<UploadJobView> jobs)
    {
        printer.Text = address is null ? LocalText.Get("Printer: not set")
            : Format(address.ApiKey is null ? LocalText.Get("Printer: {0}:{1}") : LocalText.Get("Printer: {0}:{1} (API key set)"), address.Host, address.Port);
        list.Children.Clear();
        if (jobs.Count == 0)
        {
            list.Children.Add(new TextBlock { Text = LocalText.Get("No uploads"), Foreground = ThemePalette.Brush("#8A8A8A"), Margin = new Thickness(0, 8) });
            return;
        }
        foreach (var job in jobs.Reverse()) list.Children.Add(Row(job));
    }

    private Control Row(UploadJobView job)
    {
        var (text, color) = StateText(job);
        var info = new StackPanel { Spacing = 3 };
        info.Children.Add(new TextBlock { Text = job.RemoteFileName, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        info.Children.Add(new TextBlock { Name = "UploadJobState", Text = text, Foreground = Brush.Parse(color), TextWrapping = TextWrapping.Wrap });
        if (Detail(job) is { } detail)
            info.Children.Add(new TextBlock { Text = detail, FontSize = 11, Foreground = ThemePalette.Brush("#8A8A8A"), TextWrapping = TextWrapping.Wrap });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        switch (job.State)
        {
            case UploadJobState.Queued or UploadJobState.Uploading:
                buttons.Children.Add(Action(LocalText.Get("Cancel"), () => CancelRequested?.Invoke(job.JobId)));
                break;
            case UploadJobState.AwaitingConfirmation:
                buttons.Children.Add(Action(LocalText.Get("Confirm uploaded"), () => ConfirmRequested?.Invoke(job.JobId), accent: true));
                buttons.Children.Add(Action(LocalText.Get("Retry"), () => _ = RetryRequested?.Invoke(job.JobId)));
                buttons.Children.Add(Action(LocalText.Get("Cancel"), () => CancelRequested?.Invoke(job.JobId)));
                break;
            case UploadJobState.Failed when job.BlockedVerdict is not null:
                // No retry: the same file would be blocked again; "Check the reason" leads to the re-slice action and a new slice.
                buttons.Children.Add(Action(LocalText.Get("Check the reason"), () => ShowBlockedRequested?.Invoke(job), accent: true, name: "UploadShowBlocked"));
                buttons.Children.Add(Action(LocalText.Get("Remove"), () => CancelRequested?.Invoke(job.JobId), name: "UploadRemoveBlocked"));
                break;
            case UploadJobState.Failed or UploadJobState.Cancelled:
                buttons.Children.Add(Action(LocalText.Get("Retry"), () => _ = RetryRequested?.Invoke(job.JobId), accent: true));
                buttons.Children.Add(Action(LocalText.Get("Cancel"), () => CancelRequested?.Invoke(job.JobId)));
                break;
            default:
                if (job.State == UploadJobState.Uploaded && LiveViewAvailable?.Invoke(job) == true)
                    buttons.Children.Add(Action(LocalText.Get("Live print view"), () => LiveViewRequested?.Invoke(job), accent: true, name: "UploadLiveView"));
                buttons.Children.Add(Action(LocalText.Get("Remove"), () => CancelRequested?.Invoke(job.JobId)));
                break;
        }
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 10 };
        grid.Children.Add(info);
        Grid.SetColumn(buttons, 1); grid.Children.Add(buttons);
        return new Border { Child = grid, Padding = new Thickness(10, 8), CornerRadius = new CornerRadius(4),
            BorderBrush = ThemePalette.Brush("#DCDCDC"), BorderThickness = new Thickness(1), Background = ShellStyles.Surface };
    }

    private static Button Action(string text, Action click, bool accent = false, string? name = null)
    {
        var button = new Button { Name = name, Content = text, Padding = new Thickness(10, 3), VerticalAlignment = VerticalAlignment.Center };
        if (accent) { button.Background = ShellStyles.Accent; button.Foreground = Brushes.White; }
        button.Click += (_, _) => click();
        return button;
    }

    internal static (string Text, string Color) StateText(UploadJobView job) => job.State switch
    {
        UploadJobState.Queued => (LocalText.Get("Waiting in queue"), "#5F6368"),
        UploadJobState.Uploading => (job.Attempt > 1 ? Format(LocalText.Get("Uploading (attempt {0})"), job.Attempt) : LocalText.Get("Uploading…"), "#1565C0"),
        UploadJobState.Uploaded => (job.ManuallyConfirmed ? LocalText.Get("Uploaded (confirmed manually)")
            : job.UnknownDeliveryObserved ? LocalText.Get("Uploaded (verified via the file list after the connection dropped)") : LocalText.Get("Uploaded"), "#2E7D32"),
        UploadJobState.Failed => (Format(LocalText.Get("Failed ({0})"), FailureText(job)), "#C62828"),
        UploadJobState.AwaitingConfirmation => (LocalText.Get("Awaiting confirmation (result unknown, confirm manually)"), "#B26A00"),
        _ => (LocalText.Get("Canceled"), "#5F6368")
    };

    internal static string FailureText(UploadJobView job)
    {
        var reason = job.Reason ?? "";
        if (job.BlockedVerdict is not null) return LocalText.Get("Validation failed");
        if (reason.StartsWith("circuit-open", StringComparison.Ordinal)) return LocalText.Get("Repeated failures; uploads to this printer are paused for about 1 minute. Click “Retry” to try now");
        if (reason.StartsWith("queue-full", StringComparison.Ordinal)) return LocalText.Get("The upload queue for this printer is full (at most 8)");
        if (reason.StartsWith("gate:", StringComparison.Ordinal) || job.ErrorCode == Vela.Contracts.ErrorCode.Cancelled)
            return reason.Contains("no longer current", StringComparison.Ordinal) || reason.Contains("changed", StringComparison.Ordinal)
                ? LocalText.Get("The slice has changed; slice again before uploading") : LocalText.Get("Safety validation failed; not uploaded");
        return job.Failure switch
        {
            UploadFailureKind.ConnectionRefused => LocalText.Get("Cannot connect to the printer; check the address and that the printer is on"),
            UploadFailureKind.Server5xx => Http(reason) is { } http ? Format(LocalText.Get("Printer server error, {0}"), http) : LocalText.Get("Printer server error"),
            UploadFailureKind.Client4xx => reason.Contains("401", StringComparison.Ordinal) || reason.Contains("403", StringComparison.Ordinal)
                ? (Http(reason) is { } auth ? Format(LocalText.Get("The printer rejected the upload, {0}; check the API key"), auth) : LocalText.Get("The printer rejected the upload; check the API key"))
                : Http(reason) is { } status ? Format(LocalText.Get("The printer rejected the upload, {0}"), status) : LocalText.Get("The printer rejected the upload"),
            UploadFailureKind.ReconciledNotDelivered => LocalText.Get("The connection dropped and the file is not on the printer"),
            UploadFailureKind.DamagedDelivery => LocalText.Get("The file on the printer does not match the local file"),
            _ => reason.Length == 0 ? job.ErrorCode.ToString() : LocalText.Get("Upload incomplete")
        };
    }

    private static string Format(string translated, params object?[] args) => string.Format(CultureInfo.CurrentCulture, translated, args);

    private static string? Http(string reason)
    {
        var index = reason.IndexOf("HTTP ", StringComparison.Ordinal);
        return index < 0 ? null : reason[index..].Trim();
    }

    private static string? Detail(UploadJobView job)
    {
        var technical = Technical(job.Reason);
        return job.State switch
        {
            UploadJobState.AwaitingConfirmation => LocalText.Get("The connection dropped during the upload and the result cannot be confirmed from the printer's file list. Check the gcodes folder on the printer: if the file is there, click “Confirm uploaded”; otherwise click “Retry”.")
                + (technical is null ? "" : "\n" + technical),
            UploadJobState.Uploading when job.Failure != UploadFailureKind.None =>
                Format(LocalText.Get("Last attempt failed: {0}; retrying automatically"), FailureText(job)) + (technical is null ? "" : "\n" + technical),
            UploadJobState.Failed when job.BlockedVerdict is { } verdict => LocalText.Get("Safety validation blocked this file; it was not uploaded. Click “Check the reason” to see the rule and re-slice.") + "\n" + verdict.Reason + ": " + verdict.Message,
            UploadJobState.Failed => technical,
            _ => null
        };
    }

    private static string? Technical(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason) || reason.StartsWith("circuit-open", StringComparison.Ordinal) || reason.StartsWith("queue-full", StringComparison.Ordinal)) return null;
        return reason.StartsWith("gate:", StringComparison.Ordinal) ? reason[5..].Trim() : reason;
    }
}

internal sealed class UploadQueueWindow : Window
{
    public UploadQueueView View { get; } = new();
    public UploadQueueWindow()
    {
        Title = LocalText.Get("Upload queue"); Name = "UploadQueueWindow"; Width = 600; Height = 460; MinWidth = 480; MinHeight = 300;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; FontFamily = ShellStyles.SourceFont; FontSize = 12;
        Background = ThemePalette.Brush("#F8F8F8");
        Content = View;
    }
}
