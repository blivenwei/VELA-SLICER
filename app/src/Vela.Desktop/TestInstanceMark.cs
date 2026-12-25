using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
namespace Vela.Desktop;

/// <summary>The tab window's title bar says that this is a test instance (a process started with VELA_TEST_NO_ACTIVATE=1, see
/// <see cref="NoActivateHook.TestInstance"/>; D-AUT-001 20.6). Such an instance looks like the owner's own app, and slicer-cli
/// closes it under whoever works in it (2026-12-23: one came to the front and its camera button was pressed).
/// Shown only while one of the process's windows is active, which in a test instance means that the owner clicked into it: the
/// pictures slicer-cli takes of an instance in the background do not have it. It stands at the right end of the cell it is put
/// in and tells that cell's other content how much room it takes (<see cref="RoomChanged"/>); hidden, it takes none. Never a hit
/// target, so the title bar stays a caption under it. docs/test-hooks.md names this as the one hook that changes the title bar.</summary>
internal sealed class TestInstanceMark : Border
{
    internal const string Text = "Test instance started by slicer-cli. It may close by itself.";
    private static readonly IBrush Fill = Brush.Parse("#FFC53D"), Ink = Brush.Parse("#262E30");
    private readonly HashSet<Window> active = [];
    private IDisposable? activation, closed;
    private bool refreshQueued;
    internal TextBlock Label { get; }
    /// <summary>The width the note takes at the right end of its cell, its margin included: 0 while it is hidden. Raised when the
    /// note shows, hides or changes its width.</summary>
    internal event Action<double>? RoomChanged;
    private double room;

    internal TestInstanceMark()
    {
        Name = "TestInstanceMark"; IsVisible = false; IsHitTestVisible = false;
        Background = Fill; CornerRadius = new CornerRadius(4); Padding = new Thickness(8, 2); Margin = new Thickness(0, 0, 8, 0);
        HorizontalAlignment = HorizontalAlignment.Right; VerticalAlignment = VerticalAlignment.Center;
        Child = Label = new TextBlock { FontSize = ShellStyles.SmallFontSize, Foreground = Ink, TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center };
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        activation = WindowBase.IsActiveProperty.Changed.AddClassHandler<Window>((window, change) =>
        {
            if (change.NewValue is true) active.Add(window); else active.Remove(window);
            QueueRefresh();
        });
        // A window closed while active is not always deactivated first.
        closed = Window.WindowClosedEvent.AddClassHandler<Window>((window, _) => { if (active.Remove(window)) QueueRefresh(); });
        // Windows that are active already (a window the owner clicked before this one existed).
        if (Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            foreach (var window in desktop.Windows) if (window.IsActive) active.Add(window);
        if (TopLevel.GetTopLevel(this) is Window { IsActive: true } own) active.Add(own);
        QueueRefresh();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != BoundsProperty && change.Property != IsVisibleProperty) return;
        var now = IsVisible ? Bounds.Width + Margin.Left + Margin.Right : 0;
        if (now == room) return;
        room = now;
        RoomChanged?.Invoke(now);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        activation?.Dispose(); closed?.Dispose(); activation = closed = null;
        active.Clear();
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>One step later: a switch between two of our windows deactivates the old one before it activates the new one, and
    /// the note must not blink then.</summary>
    private void QueueRefresh()
    {
        if (refreshQueued) return;
        refreshQueued = true;
        Dispatcher.UIThread.Post(() => { refreshQueued = false; IsVisible = active.Count > 0; });
    }
}
