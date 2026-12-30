using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Path = Avalonia.Controls.Shapes.Path;
namespace Vela.Desktop.Notifications;

/// <summary>Lix's notification stack over the 3D scene: cards stacked from the lower right corner upwards, 10 apart, the most
/// important on top, the slicing progress card with its daily tips at the bottom. Sizes are Lix's at a 15 px ImGui font: a card is
/// 25 lines wide.</summary>
public sealed class NotificationStackView : StackPanel
{
    public const double LineHeight = 15, CardWidth = LineHeight * 25, Gap = 10;
    // PopNotification colours. U1 uses the shell's orange accent for ordinary notices and progress; severity colours stay semantic.
    internal static readonly IBrush ErrorBrush = ThemePalette.Brush("#E14747"), WarnBrush = ThemePalette.Brush("#F59B16"), NormalBrush = ShellStyles.Accent,
        TextBrush = ThemePalette.Brush("#333333"), HyperBrush = ShellStyles.AccentText, GrayBrush = ThemePalette.Brush("#E3E3E3"), GrayTextBrush = ThemePalette.Brush("#7A7A7A");
    private static readonly IBrush TipTextBrush = ThemePalette.Brush("#262E30"), CollapseBrush = ThemePalette.Brush("#909090"),
        BarBrush = ShellStyles.Accent, BarBackground = ThemePalette.Brush("#D9D9D9"), SeparatorBrush = ThemePalette.Brush("#EEEEEE");
    private const double FontSizeText = 12;

    private readonly NotificationCenter center;
    private readonly SlicingProgress progress;
    private readonly DailyTips tips;
    private readonly Func<Task> cancel;
    private readonly StackPanel errors = new() { Spacing = Gap }, cards = new() { Spacing = Gap };
    private readonly Border progressCard;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private bool preview;
    private bool presentationActive = true;
    private TimedSlot? timedLife;
    private Control? timedControl;
    /// <summary>True while another page of the window covers the scene: nothing counts down behind it.</summary>
    public Func<bool>? Covered { get; set; }
    public bool PresentationActive
    {
        get => presentationActive;
        set
        {
            if (presentationActive == value) return;
            presentationActive = value;
            if (!value) timer.Stop();
            else { center.Hovered(); timedLife?.Hovered(); Refresh(); RefreshProgress(); }   // nothing was drawn meanwhile: every countdown starts now
        }
    }

    public NotificationStackView(NotificationCenter center, SlicingProgress progress, DailyTips tips, Func<Task> cancel, Control? seriousWarning, Control? taskCard = null)
    {
        this.center = center; this.progress = progress; this.tips = tips; this.cancel = cancel;
        Name = "NotificationStack"; Spacing = Gap; Width = CardWidth;
        HorizontalAlignment = HorizontalAlignment.Right; VerticalAlignment = VerticalAlignment.Bottom;
        progressCard = new Border { Name = "SlicingProgressCard", Background = ShellStyles.Surface, CornerRadius = new CornerRadius(4), IsVisible = false,
            BoxShadow = BoxShadows.Parse("0 1 4 0 #33000000") };
        Children.Add(errors);
        if (seriousWarning is not null) Children.Add(seriousWarning);   // SeriousWarningNotificationLevel: below errors
        Children.Add(cards);
        Children.Add(progressCard);
        if (taskCard is not null) Children.Add(taskCard);
        center.Changed += Refresh;
        progress.Changed += RefreshProgress;
        tips.Changed += RefreshProgress;
        timer.Tick += (_, _) => Tick();
        // A hovered notification restarts every countdown.
        PointerEntered += (_, _) => { center.Hovered(); progress.Hovered(); timedLife?.Hovered(); UpdateOpacities(); StartTimer(); };
        DetachedFromVisualTree += (_, _) => timer.Stop();
        Refresh(); RefreshProgress();
    }

    /// <summary>A control inside the serious-warning slot that goes by itself (the path-conflict warning): the stack's timer counts
    /// <paramref name="life"/> down under the cards' rules and fades <paramref name="control"/> out.</summary>
    public void AttachTimed(TimedSlot life, Control control)
    {
        timedLife = life; timedControl = control;
        life.Started += () => { UpdateOpacities(); StartTimer(); };
    }

    public bool PreviewMode
    {
        get => preview;
        set { if (preview == value) return; center.PageLeft(preview); preview = value; Refresh(); }
    }

    public void Refresh()
    {
        if (!presentationActive) return;
        errors.Children.Clear(); cards.Children.Clear();
        foreach (var notification in center.Visible(preview))
            (notification.Level == NotificationLevel.Error ? errors : cards).Children.Add(Card(notification));
        errors.IsVisible = errors.Children.Count > 0; cards.IsVisible = cards.Children.Count > 0;
        StartTimer();
    }

    private void StartTimer()
    {
        if (!presentationActive) return;
        if (center.Counting(preview) || timedLife is { Counting: true } || progress.State is SlicingProgressState.Cancelled or SlicingProgressState.Completed) timer.Start();
    }

    private void Tick()
    {
        if (!presentationActive) { timer.Stop(); return; }
        if (IsPointerOver) { center.Hovered(); progress.Hovered(); timedLife?.Hovered(); }   // a card is not taken away while it is read
        // nor while the user is elsewhere (a slice takes minutes) or another page covers the scene
        else if (Covered?.Invoke() == true || TopLevel.GetTopLevel(this) is Window { IsActive: false }) { center.Hovered(); timedLife?.Hovered(); }
        var counting = center.Tick(preview) | progress.Tick() | (timedLife?.Tick() ?? false);
        UpdateOpacities();
        if (!counting) timer.Stop();
    }

    private void UpdateOpacities()
    {
        if (!presentationActive) return;
        foreach (var card in errors.Children.Concat(cards.Children).OfType<Border>())
            if (card.Tag is Notification n) card.Opacity = center.Opacity(n);
        progressCard.Opacity = progress.Opacity;
        if (timedLife is not null && timedControl is not null) timedControl.Opacity = timedLife.Opacity;
    }

    private Control Card(Notification notification)
    {
        // A greyed card is drawn as a plain card on grey with dimmed text, so a greyed serious warning stays readable.
        var block = !notification.Gray && notification.Level is NotificationLevel.Error or NotificationLevel.SeriousWarning;
        var color = notification.Level switch
        {
            NotificationLevel.Error => ErrorBrush,
            NotificationLevel.Warning or NotificationLevel.SeriousWarning => WarnBrush,
            _ when notification.WarnColor => WarnBrush,
            _ => NormalBrush
        };
        var text = new TextBlock { Name = "NotificationText_" + notification.Id, TextWrapping = TextWrapping.Wrap, FontSize = FontSizeText,
            Foreground = block ? Brushes.White : notification.Gray ? GrayTextBrush : TextBrush, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, LineHeight / 2) };
        text.Inlines!.Add(new Run(notification.Text));
        Control body = text;
        if (notification.Hypertext.Length > 0)
        {
            // Under the text, underlined, Orca teal (black 40 % on a serious warning).
            var label = new TextBlock { Text = notification.Hypertext, FontSize = FontSizeText, TextDecorations = ShellStyles.Underline(),
                Foreground = notification.Level switch
                {
                    NotificationLevel.SeriousWarning => Brush.Parse("#66000000"),
                    NotificationLevel.Error => ThemePalette.Brush("#872B2B"),
                    _ => HyperBrush
                } };
            var link = new Button { Name = "NotificationLink_" + notification.Id, Content = label, Padding = new Thickness(0), Background = Brushes.Transparent,
                BorderThickness = new Thickness(0), Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand) };
            link.Classes.Add("notificationLink");
            var id = notification.Id;
            link.Click += (_, _) => center.Click(id);
            // On its own line under the text, left aligned: as an inline element it never sat on the text's baseline with the app
            // font's shortened lines (cut at the top or hanging low, owner 12-12).
            link.HorizontalAlignment = HorizontalAlignment.Left; link.HorizontalContentAlignment = HorizontalAlignment.Left; link.MinWidth = 0;
            link.Margin = new Thickness(0, 2, 0, 0);
            text.Margin = new Thickness(0, LineHeight / 2, 0, 0);
            body = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 0, LineHeight / 2), Children = { text, link } };
        }
        if (notification.ToolTip.Length > 0) ToolTip.SetTip(text, notification.ToolTip);
        if (notification.Details.Length > 0) body = WithDetails(notification, body, block);
        var close = new Button { Name = "NotificationClose_" + notification.Id, Content = ShellStyles.Icon("notification_close", 26),
            Padding = new Thickness(0), Background = Brushes.Transparent, BorderThickness = new Thickness(0),
            // Top-right corner on every card (Bambu centres it unless the card can minimise).
            VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 4, 0, 0) };
        ToolTip.SetTip(close, LocalText.Get("Close"));
        var closeId = notification.Id;
        close.Click += (_, _) => center.Close(closeId);
        // Left sign: a bar of the level colour, 2 x the 4 px window radius wide; the text starts one line height in, the close button 2.75
        // lines from the right edge.
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions(block ? "8,47,*,41" : "8,15,*,41"), MinHeight = 3 * LineHeight };
        if (!block) grid.Children.Add(new Border { Background = color, CornerRadius = new CornerRadius(3, 0, 0, 3) });
        else
        {
            var sign = new TextBlock { Text = "!", FontWeight = FontWeight.Bold, FontSize = 18, Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(sign, 1); grid.Children.Add(sign);
        }
        Grid.SetColumn(body, 2); grid.Children.Add(body);
        Grid.SetColumn(close, 3); grid.Children.Add(close);
        return new Border
        {
            Name = "Notification_" + notification.Id, Tag = notification, Child = grid, Width = CardWidth,
            // A greyed card: Lix's grey (0.7 grey at 50 %, here opaque over white); in Lix the bbl theme pushed after it repaints the window
            // white, here the grey shows.
            Background = notification.Gray ? GrayBrush : block ? color : ShellStyles.Surface, BorderBrush = color, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4),
            BoxShadow = BoxShadows.Parse("0 1 4 0 #33000000"), Opacity = center.Opacity(notification)
        };
    }

    private static readonly FontFamily DetailsFont = new("Consolas, Cascadia Mono, Menlo, monospace");

    /// <summary>The card text, then a "Details" toggle (collapsed at first, its state kept on the notification) that opens
    /// the full list in a small scrolling monospace box.</summary>
    private static Control WithDetails(Notification notification, Control text, bool block)
    {
        var foreground = block ? Brushes.White : notification.Gray ? GrayTextBrush : CollapseBrush;
        var details = new SelectableTextBlock { Name = "NotificationDetailsText_" + notification.Id, Text = notification.Details, FontFamily = DetailsFont,
            FontSize = 11, TextWrapping = TextWrapping.Wrap, Foreground = block ? Brushes.White : notification.Gray ? GrayTextBrush : TextBrush };
        var box = new ScrollViewer { Name = "NotificationDetails_" + notification.Id, Content = details, MaxHeight = 160, Margin = new Thickness(0, 0, 0, LineHeight / 2),
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled, IsVisible = notification.DetailsExpanded };
        var chevron = new ContentControl { Content = Chevrons(foreground, up: notification.DetailsExpanded) };
        var label = new TextBlock { Text = LocalText.Get(NotificationSources.DetailsLabel, Vela.Localization.EngineMessageRenderer.SupplementContext),
            FontSize = 12, Foreground = foreground, VerticalAlignment = VerticalAlignment.Center };
        var toggle = new Button { Name = "NotificationDetailsToggle_" + notification.Id, Padding = new Thickness(0), Background = Brushes.Transparent,
            BorderThickness = new Thickness(0), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, LineHeight / 2),
            Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3, Children = { label, chevron } } };
        toggle.Click += (_, _) =>
        {
            notification.DetailsExpanded = !notification.DetailsExpanded;
            box.IsVisible = notification.DetailsExpanded;
            chevron.Content = Chevrons(foreground, up: notification.DetailsExpanded);
        };
        text.Margin = new Thickness(0, LineHeight / 2, 0, 2);
        return new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { text, toggle, box } };
    }

    /// <summary>The progress panel, a separator, the daily tips panel.</summary>
    public void RefreshProgress()
    {
        if (!presentationActive) return;
        progressCard.IsVisible = progress.IsShown;
        progressCard.Opacity = progress.Opacity;
        StartTimer();
        if (!progress.IsShown) { progressCard.Child = null; return; }
        var panel = new StackPanel();
        panel.Children.Add(ProgressPanel());
        panel.Children.Add(new Border { Height = 1, Background = SeparatorBrush, Margin = new Thickness(15, 0) });
        panel.Children.Add(TipsPanel());
        progressCard.Child = panel;
    }

    private Control ProgressPanel()
    {
        // 15 px side padding, 58 px for one line of text.
        var grid = new Grid { Margin = new Thickness(15, 0), MinHeight = 58, ColumnDefinitions = new ColumnDefinitions("*,8,38"),
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto") };
        if (progress.State == SlicingProgressState.Progress)
        {
            // Progress text above the bar, at most 3 lines; 4 px bar, the whole-number percentage under it; cancel button right of the bar.
            var text = new TextBlock { Name = "SlicingProgressText", Text = progress.Text, FontSize = FontSizeText, Foreground = TextBrush,
                TextWrapping = TextWrapping.Wrap, MaxLines = 3, Margin = new Thickness(0, 11, 0, 3) };
            grid.Children.Add(text);
            // Preparing (before the engine's first progress): the bar runs without a percentage.
            var bar = new ProgressBar { Name = "SlicingProgressBar", Minimum = 0, Maximum = 1, Value = Math.Clamp(progress.Percentage, 0, 1),
                IsIndeterminate = progress.IsIndeterminate,
                Height = 4, MinHeight = 4, Foreground = BarBrush, Background = BarBackground, CornerRadius = new CornerRadius(0) };
            Grid.SetRow(bar, 1); grid.Children.Add(bar);
            var percent = new TextBlock { Name = "SlicingProgressPercent", FontSize = FontSizeText, Foreground = TextBrush, Margin = new Thickness(0, 3, 0, 7),
                Text = progress.IsIndeterminate ? "" : ((int)(progress.Percentage * 100)).ToString(System.Globalization.CultureInfo.InvariantCulture) + "%" };
            Grid.SetRow(percent, 2); grid.Children.Add(percent);
            var cancelButton = IconButton("SlicingProgressCancel", "notification_cancel", "notification_cancel_hover", 32);
            ToolTip.SetTip(cancelButton, LocalText.Get("Cancel"));
            cancelButton.Click += async (_, _) => await cancel();
            // Loading the preview: the slice is done and its result valid, nothing to cancel.
            cancelButton.IsVisible = !progress.IsLoadingPreview;
            Grid.SetColumn(cancelButton, 2); Grid.SetRowSpan(cancelButton, 3); grid.Children.Add(cancelButton);
            return grid;
        }
        // Completed: the complete icon and the bold text; cancelled: the bold text. Both have a close button.
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        if (progress.State == SlicingProgressState.Completed) row.Children.Add(ShellStyles.Icon("notification_slicing_complete", 38));
        row.Children.Add(new TextBlock { Name = "SlicingProgressText", Text = progress.Text, FontSize = FontSizeText, FontWeight = FontWeight.Bold,
            Foreground = TextBrush, VerticalAlignment = VerticalAlignment.Center });
        Grid.SetRowSpan(row, 3); grid.Children.Add(row);
        var close = IconButton("SlicingProgressClose", "notification_close", "notification_close_hover", 26);
        ToolTip.SetTip(close, LocalText.Get("Close"));
        close.Click += (_, _) => progress.Hide();
        Grid.SetColumn(close, 2); Grid.SetRowSpan(close, 3); grid.Children.Add(close);
        return grid;
    }

    /// <summary>Expanded: the tip (95 px) and a 30 px footer "Collapse" ... "12/37" &lt; &gt;; collapsed: the footer "Daily Tips" with the
    /// expand arrow.</summary>
    private Control TipsPanel()
    {
        var panel = new StackPanel { Name = "DailyTipsPanel", Margin = tips.Expanded ? new Thickness(15, 10) : new Thickness(15, 0) };
        if (tips.Expanded && tips.Current is { } tip)
        {
            var content = new StackPanel();
            // The headline in the highlight colour (the app accent), the body wrapped.
            content.Children.Add(new TextBlock { Name = "DailyTipsTitle", Text = tip.Title, FontSize = FontSizeText, Foreground = HyperBrush, TextWrapping = TextWrapping.Wrap });
            var body = new TextBlock { Name = "DailyTipsBody", FontSize = FontSizeText, Foreground = TipTextBrush, TextWrapping = TextWrapping.Wrap };
            foreach (var (segment, highlighted) in DailyTips.Segments(tip.Body))
                body.Inlines!.Add(new Run(segment) { Foreground = highlighted ? HyperBrush : TipTextBrush });
            content.Children.Add(body);
            panel.Children.Add(new ScrollViewer { Content = content, Height = 95, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled });
        }
        var footer = new Grid { Height = 30, ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto") };
        if (tips.Expanded)
        {
            var collapse = TextLink("DailyTipsCollapse", LocalText.Get("Collapse"), CollapseBrush, false, Chevrons(CollapseBrush, up: false));
            collapse.Click += (_, _) => tips.Expanded = false;
            footer.Children.Add(collapse);
            var page = new TextBlock { Name = "DailyTipsPage", Text = tips.PageText, FontSize = FontSizeText, Foreground = TipTextBrush,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            Grid.SetColumn(page, 1); footer.Children.Add(page);
            var previous = ArrowButton("DailyTipsPrevious", left: true); previous.Click += (_, _) => tips.Previous();
            Grid.SetColumn(previous, 2); footer.Children.Add(previous);
            var next = ArrowButton("DailyTipsNext", left: false); next.Click += (_, _) => tips.Next();
            Grid.SetColumn(next, 3); footer.Children.Add(next);
        }
        else
        {
            var expand = TextLink("DailyTipsExpand", LocalText.Get("Daily Tips"), TipTextBrush, true, Chevrons(TipTextBrush, up: true));
            expand.Click += (_, _) => tips.Expanded = true;
            footer.Children.Add(expand);
        }
        panel.Children.Add(footer);
        return panel;
    }

    /// <summary>A 38 px button with the icon and its hover icon.</summary>
    private static Button IconButton(string name, string icon, string hoverIcon, double iconSize)
    {
        var normal = ShellStyles.Icon(icon, iconSize); var hover = ShellStyles.Icon(hoverIcon, iconSize);
        var button = new Button { Name = name, Content = normal, Padding = new Thickness(0), Background = Brushes.Transparent, BorderThickness = new Thickness(0),
            Width = 38, Height = 38, VerticalAlignment = VerticalAlignment.Center, HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center };
        button.PointerEntered += (_, _) => button.Content = hover;
        button.PointerExited += (_, _) => button.Content = normal;
        return button;
    }

    private static Button TextLink(string name, string text, IBrush brush, bool bold, Control icon)
    {
        var label = new TextBlock { Text = text, FontSize = FontSizeText, Foreground = brush, FontWeight = bold ? FontWeight.Bold : FontWeight.Normal,
            VerticalAlignment = VerticalAlignment.Center };
        var button = new Button { Name = name, Padding = new Thickness(0), Background = Brushes.Transparent, BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left,
            Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3, Children = { label, icon } } };
        button.PointerEntered += (_, _) => label.TextDecorations = ShellStyles.Underline();
        button.PointerExited += (_, _) => label.TextDecorations = null;
        return button;
    }

    private static Control Chevrons(IBrush brush, bool up) => new Viewbox
    {
        Width = 11, Height = 12, VerticalAlignment = VerticalAlignment.Center,
        Child = new Canvas
        {
            Width = 14, Height = 16,
            Children =
            {
                new Path { Stroke = brush, StrokeThickness = 1, StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round,
                    Data = Geometry.Parse(up ? "M3.604,11.354 L8.604,9.354 L13.604,11.354 M3.604,6.354 L8.604,4.354 L13.604,6.354"
                        : "M13.604,4.354 L8.604,6.354 L3.604,4.354 M13.604,9.354 L8.604,11.354 L3.604,9.354") }
            }
        }
    };

    /// <summary>38 px button, dark, Orca teal while hovered.</summary>
    private static Button ArrowButton(string name, bool left)
    {
        var path = new Path { Stroke = TipTextBrush, StrokeThickness = 1.2, StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round,
            Data = Geometry.Parse(left ? "M22.5,21.5 L17.5,16.5 L22.5,11.5" : "M9.5,11.5 L14.5,16.5 L9.5,21.5") };
        var button = new Button { Name = name, Padding = new Thickness(0), Background = Brushes.Transparent, BorderThickness = new Thickness(0),
            Width = 30, Height = 30, VerticalAlignment = VerticalAlignment.Center,
            Content = new Viewbox { Width = 26, Height = 26, Child = new Canvas { Width = 32, Height = 32, Children = { path } } } };
        button.PointerEntered += (_, _) => path.Stroke = NormalBrush;
        button.PointerExited += (_, _) => path.Stroke = TipTextBrush;
        return button;
    }
}
