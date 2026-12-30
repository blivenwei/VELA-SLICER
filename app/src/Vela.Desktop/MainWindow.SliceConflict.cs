using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Vela.Contracts;
namespace Vela.Desktop;

// Path conflict warning as the original: a serious warning over the preview, the slice is still exported. Shown when the
// preview of the conflicting slice is shown; it goes by itself after SliceConflictSeconds (owner 2026-12-30) under the cards' rules
// (a hover, an inactive window or a page over the scene restarts the countdown). Closed or gone, it stays away for that slice; each
// plate's slice is remembered. "Jump to" goes to Prepare and selects the second object.
public sealed partial class MainWindow
{
    private const string SliceConflictTemplate =
        "Conflicts of G-code paths have been found at layer %d, Z = %.2lfmm. Please separate the conflicted objects farther (%s <-> %s).";
    private Border? sliceConflictBanner;
    private TextBlock? sliceConflictText;
    internal const int SliceConflictSeconds = 10;
    private readonly HashSet<Guid?> sliceConflictDismissedJobs = [];
    private Guid? shownConflictJob;
    private Vela.Desktop.Notifications.TimedSlot? sliceConflictLife;
    /// <summary>Test seam: the clock of the banner's countdown; null is the system clock.</summary>
    internal Func<DateTime>? SliceConflictClock { get; set; }
    internal Border? SliceConflictBanner => sliceConflictBanner;
    internal TextBlock? SliceConflictBannerText => sliceConflictText;
    internal Button? SliceConflictDismissButton { get; private set; }
    internal Button? SliceConflictJumpButton { get; private set; }
    private int sliceConflictObject = -1;

    private Control CreateSliceConflictBanner()
    {
        // The serious warning card: orange #F59B16, white text "Serious warning:" + the conflict, the hyperlink "Jump to [object]" in
        // black 40 %, a close button. It is the serious-warning slot of the notification stack (MainWindow.Notifications.cs).
        var white = Brushes.White;
        var title = new TextBlock { Name = "SliceConflictTitle", FontSize = 14, Foreground = white, Text = LocalText.Get("Serious warning:") };
        localized.Bind(title, "Serious warning:", LocalizedTarget.Text);
        sliceConflictText = new TextBlock { Name = "SliceConflictText", FontSize = 14, Foreground = white, TextWrapping = TextWrapping.Wrap };
        var dismiss = new Button { Name = "SliceConflictDismiss", Content = "×", FontSize = 18, Foreground = white, VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center, Padding = new Thickness(6, 0), Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
        ToolTip.SetTip(dismiss, LocalText.Get("Close"));
        dismiss.Click += (_, _) => DismissSliceConflict();
        SliceConflictDismissButton = dismiss;
        var jump = new Button { Name = "SliceConflictJump", Content = LocalText.Get("Jump to"), IsVisible = false, FontSize = 14,
            HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(0), Background = Brushes.Transparent, BorderThickness = new Thickness(0),
            Foreground = Brush.Parse("#66000000") };
        jump.Click += (_, _) => JumpToConflictObject();
        SliceConflictJumpButton = jump;
        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 7.5), Children = { title, sliceConflictText, jump } };
        var sign = new TextBlock { Text = "!", FontWeight = FontWeight.Bold, FontSize = 18, Foreground = white,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("8,47,*,41"), MinHeight = 45 };
        Grid.SetColumn(sign, 1); row.Children.Add(sign);
        Grid.SetColumn(texts, 2); row.Children.Add(texts);
        Grid.SetColumn(dismiss, 3); row.Children.Add(dismiss);
        var orange = Vela.Desktop.Notifications.NotificationStackView.WarnBrush;
        sliceConflictBanner = new Border { Name = "SliceConflictBanner", Child = row, IsVisible = false, BorderThickness = new Thickness(1),
            Background = orange, BorderBrush = orange, CornerRadius = new CornerRadius(4), Width = Vela.Desktop.Notifications.NotificationStackView.CardWidth,
            BoxShadow = BoxShadows.Parse("0 1 4 0 #33000000") };
        sliceConflictLife = new Vela.Desktop.Notifications.TimedSlot(SliceConflictSeconds, () => SliceConflictClock?.Invoke() ?? DateTime.UtcNow);
        sliceConflictLife.Expired += DismissSliceConflict;
        return sliceConflictBanner;
    }

    // Closed with the button or faded out: hidden for that slice.
    private void DismissSliceConflict()
    {
        sliceConflictDismissedJobs.Add(shownConflictJob);
        sliceConflictLife?.Stop();
        if (sliceConflictBanner is not null) { sliceConflictBanner.IsVisible = false; sliceConflictBanner.Opacity = 1; }
    }

    // Prepare tab, then the object's row is selected (every instance).
    private void JumpToConflictObject()
    {
        var target = sliceConflictObject;
        if (target < 0) return;
        SelectMode(false);
        editor.SelectObjects([target]);
        FrameJumpTarget(target);   // also framed
    }

    /// <summary>The catalog text as boost::format (C locale numbers, layer as reported).</summary>
    internal static string FormatSliceConflict(SliceConflict conflict)
    {
        var text = LocalText.Get(SliceConflictTemplate);
        string Replace(string source, string token, string value)
        {
            var at = source.IndexOf(token, StringComparison.Ordinal);
            return at < 0 ? source : source[..at] + value + source[(at + token.Length)..];
        }
        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        text = Replace(text, "%d", conflict.Layer.ToString(invariant));
        text = Replace(text, "%.2lf", conflict.Height.ToString("F2", invariant));
        text = Replace(text, "%s", conflict.Object1);
        return Replace(text, "%s", conflict.Object2);
    }

    private void UpdateSliceConflictBanner()
    {
        var preview = editor.CurrentPreview;
        ApplySliceConflict(IsPreviewMode, preview?.JobId, preview?.Conflict);
    }

    internal void ApplySliceConflict(bool previewMode, Guid? job, SliceConflict? conflict)
    {
        if (sliceConflictBanner is null || sliceConflictText is null) return;
        var show = !closing && previewMode && conflict is not null && !sliceConflictDismissedJobs.Contains(job);
        if (show) sliceConflictText.Text = FormatSliceConflict(conflict!);
        sliceConflictObject = show && conflict!.Object2Index is { } index && index < ObjectListRows(editor.Document.Snapshot().Geometry?.Json).Count(x => x.VolumeIndex < 0)
            ? index : -1;
        if (SliceConflictJumpButton is not null)
        {
            SliceConflictJumpButton.IsVisible = sliceConflictObject >= 0;
            if (sliceConflictObject >= 0) SliceConflictJumpButton.Content = new TextBlock { Text = LocalText.Get("Jump to") + " [" + conflict!.Object2 + "]",
                TextDecorations = ShellStyles.Underline(), FontSize = 14 };
        }
        // A serious warning hides the slicing progress card.
        if (show && !sliceConflictBanner.IsVisible) SlicingProgressCard.Hide();
        var appears = show && (!sliceConflictBanner.IsVisible || shownConflictJob != job);
        sliceConflictBanner.IsVisible = show;
        shownConflictJob = show ? job : null;
        // Each time it appears it gets its full time; this runs on every refresh, so a banner that is already up keeps counting.
        if (appears) { sliceConflictBanner.Opacity = 1; sliceConflictLife?.Start(); }
        else if (!show) sliceConflictLife?.Stop();
    }
}
