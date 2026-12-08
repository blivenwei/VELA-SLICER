using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Vela.Desktop.Notifications;
namespace Vela.Desktop;

// The progress of a scene-changing operation (arrange, cut, auto-orient, undo, ...): a small card at the lower right of the
// scene, in the notification stack under the slicing progress card. It does not dim or block anything. It shows only when the
// operation is still running after SceneTaskCardDelay (300 ms), so fast operations do not flicker. Errors keep their dialog.
public sealed partial class MainWindow
{
    private Border? plateProgressPanel;
    private TextBlock? plateProgressTitle, plateProgressPercent;
    private ProgressBar? plateProgressBar;
    private Button? plateProgressCancel;
    // What the card's Cancel button calls; null: no button.
    private Action? plateProgressCancelAction;
    private long plateProgressGeneration;
    private bool plateProgressActive;
    private bool arrangeProgressRunning;
    private string? arrangeProgressScope;

    internal TimeSpan SceneTaskCardDelay { get; set; } = TimeSpan.FromMilliseconds(300);
    internal Border? SceneTaskCard => plateProgressPanel;

    private Control CreatePlateProgressPanel()
    {
        plateProgressTitle = new TextBlock { Name = "SceneTaskText", FontSize = 14, Foreground = NotificationStackView.TextBrush, TextWrapping = TextWrapping.Wrap,
            MaxLines = 3, Margin = new Thickness(0, 11, 0, 3) };
        plateProgressBar = new ProgressBar { Name = "SceneTaskBar", Minimum = 0, Maximum = 100, Height = 4, MinHeight = 4, Foreground = ShellStyles.Accent,
            Background = ThemePalette.Brush("#D9D9D9"), CornerRadius = new CornerRadius(0) };
        plateProgressPercent = new TextBlock { Name = "SceneTaskPercent", FontSize = 14, Foreground = NotificationStackView.TextBrush, Margin = new Thickness(0, 3, 0, 7) };
        plateProgressCancel = new Button { Name = "SceneTaskCancel", IsVisible = false, HorizontalAlignment = HorizontalAlignment.Right, Padding = new Thickness(10, 2),
            Margin = new Thickness(0, 0, 0, 8) };
        plateProgressCancel.Click += (_, _) =>
        {
            if (plateProgressCancelAction is not { } cancel) return;
            plateProgressCancelAction = null;
            plateProgressCancel.IsEnabled = false;
            cancel();
        };
        plateProgressPanel = new Border { Name = "PlateOperationProgress", IsVisible = false, Background = ShellStyles.Surface, CornerRadius = new CornerRadius(4),
            BoxShadow = BoxShadows.Parse("0 1 4 0 #33000000"), HorizontalAlignment = HorizontalAlignment.Stretch,
            Child = new StackPanel { Margin = new Thickness(15, 0), Children = { plateProgressTitle, plateProgressBar, plateProgressPercent, plateProgressCancel } } };
        editor.ArrangeProgress += OnArrangeProgress;
        return plateProgressPanel;
    }

    /// <summary>Begins the card of an operation; it shows after <see cref="SceneTaskCardDelay"/> unless it has ended by then.
    /// <paramref name="cancel"/>: the card shows a Cancel button that calls it once (null: no button).</summary>
    private void BeginPlateProgress(string text, bool indeterminate = false, Action? cancel = null)
    {
        var generation = ++plateProgressGeneration;
        plateProgressActive = true;
        plateProgressCancelAction = cancel;
        if (plateProgressPanel is null) return;
        plateProgressCancel!.Content = LocalText.Get("Cancel");
        plateProgressCancel.IsVisible = cancel is not null;
        plateProgressCancel.IsEnabled = true;
        plateProgressTitle!.Text = LocalText.Get(text);
        plateProgressBar!.IsIndeterminate = indeterminate; plateProgressBar.Value = 0;
        plateProgressPercent!.Text = indeterminate ? "" : "0%";
        plateProgressPercent.IsVisible = !indeterminate;
        if (SceneTaskCardDelay <= TimeSpan.Zero) { plateProgressPanel.IsVisible = true; return; }
        DispatcherTimer.RunOnce(() =>
        {
            if (generation == plateProgressGeneration && plateProgressActive && !closing && plateProgressPanel is not null) plateProgressPanel.IsVisible = true;
        }, SceneTaskCardDelay, DispatcherPriority.Normal);
    }

    private void SetPlateProgressValue(double? value)
    {
        if (!plateProgressActive || plateProgressBar is null) return;
        plateProgressBar.IsIndeterminate = value is null;
        plateProgressPercent!.IsVisible = value is not null;
        if (value is not { } percent) { plateProgressPercent.Text = ""; return; }
        plateProgressBar.Value = Math.Clamp(percent, 0, 100);
        plateProgressPercent.Text = percent.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + "%";
    }

    private void OnArrangeProgress(double value)
    {
        if (!arrangeProgressRunning || !double.IsFinite(value)) return;
        var generation = plateProgressGeneration;
        Dispatcher.UIThread.Post(() =>
        {
            if (!arrangeProgressRunning || generation != plateProgressGeneration) return;
            // Native 100 marks completion of computation, not successful publication to the scene: at that boundary show a phase without a
            // numeric percentage until the awaited operation and UI application succeed.
            var completedComputation = value >= 100;
            if (!completedComputation) workspaceTaskProgress = Math.Clamp(value, 0, 100);
            NotifyWorkspaceState();
            if (!IsPresentationActive) return;
            SetPlateProgressValue(completedComputation ? null : value);
        });
    }
    private void SetArrangeProgressPhase(string phase)
    {
        workspaceTaskStatus = arrangeProgressScope + " · " + LocalText.Get(phase);
        NotifyWorkspaceState();
        if (!IsPresentationActive || plateProgressPanel is null) return;
        plateProgressTitle!.Text = workspaceTaskStatus;
        SetPlateProgressValue(null);
    }
    private void EndPlateProgress()
    {
        plateProgressGeneration++;
        plateProgressActive = false;
        plateProgressCancelAction = null;
        if (plateProgressCancel is not null) plateProgressCancel.IsVisible = false;
        if (plateProgressPanel is not null) plateProgressPanel.IsVisible = false;
    }
    private Task FinishArrangeProgressAsync()
    {
        arrangeProgressRunning = false;
        workspaceTaskProgress = 100; WorkspaceTaskFailed = false;
        NotifyWorkspaceState();
        EndPlateProgress();
        return Task.CompletedTask;
    }
}
