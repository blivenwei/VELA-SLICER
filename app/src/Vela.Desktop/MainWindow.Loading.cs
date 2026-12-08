using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Vela.Localization;
namespace Vela.Desktop;

// The busy card: a long task the user started (opening or adding a file, downloading a model from Home) shows one card in the middle
// of the work area over a light dim, from the click until the task ends. Title, bar (percent when known, running otherwise), the
// file name, Cancel where the task can be cancelled. The dim takes the clicks of the work area, so the same task cannot be started
// again meanwhile; the top bar (window move and close, tabs) stays usable. A failed task keeps the card with its short failure text
// and a Close button.
// A task may ask for its card only after a delay and without the dim (generating text and shapes shows the card after 0.5 s and
// leaves the view usable, so the user can keep dragging while it generates).
// Opening a file: the card shows the stage under the bar (the percent while meshes are read) and Cancel for the whole open; closing
// the project tab while it opens cancels it too. The load stays off the UI thread so the card animates. The slicing card stays at
// the lower right.
public sealed partial class MainWindow
{
    internal const string OpeningFileText = "Opening %1%…";
    internal const string DownloadingModelText = "Downloading model…";
    internal const string CancellingText = "Cancelling…";

    /// <summary>One task on the busy card. Nested tasks stack; the card shows the latest.</summary>
    internal sealed class BusyTask
    {
        internal BusyTask(string title, string? detail, Action? cancel) { Title = title; Detail = detail; Cancel = cancel; }
        public string Title { get; internal set; }
        public string? Detail { get; }
        public string? Stage { get; internal set; }
        public bool CancelAvailable { get; internal set; } = true;
        public double? Fraction { get; internal set; }
        public Action? Cancel { get; }
        public bool CancelRequested { get; internal set; }
        public string? Failure { get; internal set; }
        /// <summary>False until the delay the task asked for has passed (<see cref="BeginBusyTask"/> <c>showAfter</c>).</summary>
        public bool Shown { get; internal set; } = true;
        public bool Dim { get; init; } = true;
    }

    private readonly List<BusyTask> busyTasks = [];
    private readonly Stack<BusyTask> loadingTasks = new();
    private Grid? loadingOverlay;
    private TextBlock? loadingText, loadingDetail, loadingPercent;
    private ProgressBar? loadingBar;
    private Button? loadingCancel, loadingClose;
    internal Grid? LoadingOverlay => loadingOverlay;
    internal TextBlock? LoadingOverlayText => loadingText;
    internal BusyTask? ShownBusyTask => busyTasks.LastOrDefault(t => t.Shown);
    private static readonly IBrush LoadingDim = Brush.Parse("#40000000");

    private Control CreateLoadingOverlay()
    {
        loadingText = new TextBlock { Name = "LoadingText", FontSize = 16, FontWeight = FontWeight.SemiBold, Foreground = ShellStyles.Ink, MaxWidth = 380,
            TextTrimming = TextTrimming.CharacterEllipsis, HorizontalAlignment = HorizontalAlignment.Center };
        loadingDetail = new TextBlock { Name = "LoadingDetail", FontSize = 12, Foreground = ShellStyles.MutedInk, MaxWidth = 380,
            TextTrimming = TextTrimming.CharacterEllipsis, HorizontalAlignment = HorizontalAlignment.Center };
        loadingBar = new ProgressBar { Name = "LoadingProgress", IsIndeterminate = true, Minimum = 0, Maximum = 1, Width = 320, Height = 6, MinHeight = 6,
            Foreground = ShellStyles.Accent, Background = ThemePalette.Brush("#E6E6E6"), CornerRadius = new CornerRadius(3), VerticalAlignment = VerticalAlignment.Center };
        loadingPercent = new TextBlock { Name = "LoadingPercent", Width = 40, FontSize = 12, Foreground = ShellStyles.MutedInk, TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center };
        loadingCancel = new Button { Name = "LoadingCancel", HorizontalAlignment = HorizontalAlignment.Center, Padding = new Thickness(20, 5) };
        loadingCancel.Click += (_, _) => CancelShownBusyTask();
        loadingClose = new Button { Name = "LoadingClose", HorizontalAlignment = HorizontalAlignment.Center, Padding = new Thickness(20, 5) };
        loadingClose.Click += (_, _) => { if (ShownBusyTask is { Failure: not null } failed) RemoveBusyTask(failed); };
        var card = new Border
        {
            Name = "LoadingCard", Background = ShellStyles.Surface, BorderBrush = ThemePalette.Brush("#DCDCDC"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10), Padding = new Thickness(32, 24), MinWidth = 420, BoxShadow = BoxShadows.Parse("0 6 28 0 #40000000"),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Child = new StackPanel { Spacing = 12, Children =
            {
                loadingText,
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center, Children = { loadingBar, loadingPercent } },
                loadingDetail, loadingCancel, loadingClose,
            } }
        };
        // The dim takes the clicks of the work area: the task cannot be started a second time while it runs.
        loadingOverlay = new Grid { Name = "LoadingOverlay", IsVisible = false, Background = LoadingDim, Children = { card } };
        return loadingOverlay;
    }

    /// <summary>Shows the card for a new task (running bar until <see cref="UpdateBusyTask"/> reports a percentage): at once, or once
    /// <paramref name="showAfter"/> has passed and the task is still running (a quick task shows nothing). <paramref name="dim"/> false:
    /// no dim, the work area stays usable around the card.</summary>
    internal BusyTask BeginBusyTask(string title, string? detail = null, Action? cancel = null, TimeSpan? showAfter = null, bool dim = true)
    {
        var task = new BusyTask(title, detail, cancel) { Dim = dim, Shown = showAfter is not { Ticks: > 0 } };
        busyTasks.Add(task);
        if (!task.Shown)
        {
            var timer = new Avalonia.Threading.DispatcherTimer { Interval = showAfter!.Value };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                if (!busyTasks.Contains(task)) return;
                task.Shown = true;
                ShowBusyCard();
            };
            timer.Start();
        }
        ShowBusyCard();
        return task;
    }

    internal void UpdateBusyTask(BusyTask task, double fraction)
    {
        if (task.Failure is not null || !busyTasks.Contains(task)) return;
        task.Fraction = Math.Clamp(fraction, 0, 1);
        if (ReferenceEquals(ShownBusyTask, task)) ShowBusyCard();
    }

    internal void UpdateBusyStage(BusyTask task, string? stage, double? fraction, bool cancelAvailable)
    {
        if (task.Failure is not null || !busyTasks.Contains(task)) return;
        if (!task.CancelRequested) task.Stage = stage;
        task.Fraction = fraction is { } f ? Math.Clamp(f, 0, 1) : null;
        task.CancelAvailable = cancelAvailable;
        if (ReferenceEquals(ShownBusyTask, task)) ShowBusyCard();
    }

    internal void EndBusyTask(BusyTask task) => RemoveBusyTask(task);

    internal void FailBusyTask(BusyTask task, string text)
    {
        if (!busyTasks.Contains(task)) return;
        task.Failure = text; task.Shown = true;
        busyTasks.Remove(task); busyTasks.Add(task);
        ShowBusyCard();
    }

    private void CancelShownBusyTask()
    {
        if (ShownBusyTask is not { Cancel: { } cancel, Failure: null, CancelRequested: false, CancelAvailable: true } task) return;
        task.CancelRequested = true;
        task.Stage = LocalText.Get(CancellingText);
        ShowBusyCard();
        cancel();
    }

    private void RemoveBusyTask(BusyTask task)
    {
        if (!busyTasks.Remove(task)) return;
        ShowBusyCard();
    }

    private void ShowBusyCard()
    {
        if (loadingOverlay is null) return;
        var task = ShownBusyTask;
        loadingOverlay.IsVisible = task is not null;
        homePage?.SetCovered(task is not null || ImageViewerOverlay.AnyOpen);   // the MakerWorld website is a native window and would draw over the card
        if (task is null) return;
        loadingOverlay.Background = task.Dim ? LoadingDim : null;
        loadingText!.Text = task.Failure ?? task.Title;
        loadingText.Foreground = task.Failure is null ? ShellStyles.Ink : ShellStyles.ErrorText;
        loadingDetail!.Text = task.Failure is null ? task.Stage ?? task.Detail ?? "" : task.Detail ?? "";
        loadingDetail.IsVisible = !string.IsNullOrEmpty(loadingDetail.Text);
        var running = task.Failure is null;
        loadingBar!.IsVisible = loadingPercent!.IsVisible = running;
        loadingBar.IsIndeterminate = task.Fraction is null;
        loadingBar.Value = task.Fraction ?? 0;
        loadingPercent.Text = task.Fraction is { } f ? ((int)(f * 100)).ToString(System.Globalization.CultureInfo.InvariantCulture) + "%" : "";
        loadingCancel!.Content = LocalText.Get("Cancel");
        loadingCancel.IsVisible = running && task.Cancel is not null && task.CancelAvailable;
        loadingCancel.IsEnabled = !task.CancelRequested;
        loadingClose!.Content = LocalText.Get("Close");
        loadingClose.IsVisible = !running;
    }

    // Opening or adding a file: nested begin/end pairs (an add that opens into an empty scene) keep a card until the outer load ends.
    private BusyTask BeginLoading(string path, Action? cancel = null)
    {
        var task = BeginBusyTask(Lix(OpeningFileText, Path.GetFileName(path)), cancel: cancel);
        loadingTasks.Push(task);
        return task;
    }

    private void EndLoading()
    {
        if (loadingTasks.TryPop(out var task)) EndBusyTask(task);
    }
}
