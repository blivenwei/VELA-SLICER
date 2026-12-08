using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace Vela.Desktop;

public sealed partial class MainWindow
{
    internal const double MinimumSidebarWidth = 320, MaximumSidebarWidth = 640, DefaultSidebarWidth = 480;
    private ColumnDefinition? sidebarWidthColumn;

    /// <summary>Call after adding sidebar / 6-DIP splitter / scene columns; add the returned splitter directly to root.</summary>
    private GridSplitter CreateSidebarSplitter(Grid root, ColumnDefinition sidebarColumn)
    {
        var column = root.ColumnDefinitions.IndexOf(sidebarColumn);
        if (column < 0 || column + 2 >= root.ColumnDefinitions.Count)
            throw new ArgumentException("The sidebar must be followed by splitter and scene columns.", nameof(sidebarColumn));
        sidebarWidthColumn = sidebarColumn;
        sidebarColumn.MinWidth = MinimumSidebarWidth;
        sidebarColumn.MaxWidth = MaximumSidebarWidth;
        RefreshSidebarWidthPreference();
        var splitter = new GridSplitter
        {
            Name = "SidebarWidthSplitter", Width = 6,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch,
            ResizeDirection = GridResizeDirection.Columns,
            ResizeBehavior = GridResizeBehavior.PreviousAndNext,
            ShowsPreview = false, KeyboardIncrement = 10, DragIncrement = 1,
            Background = Avalonia.Media.Brushes.Transparent, Cursor = new Cursor(StandardCursorType.SizeWestEast),
        };
        Grid.SetColumn(splitter, column + 1);
        ToolTip.SetTip(splitter, LocalText.Get("Drag to resize the sidebar"));
        double beforeDrag = DefaultSidebarWidth;
        bool dragging = false;
        splitter.AddHandler(Thumb.DragStartedEvent, (_, _) =>
        {
            dragging = true;
            beforeDrag = sidebarColumn.Width.Value;
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        splitter.AddHandler(Thumb.DragCompletedEvent, (_, _) =>
        {
            if (!dragging) return;
            dragging = false;
            var originalWidth = beforeDrag;
            Dispatcher.UIThread.Post(() =>
            {
                if (!closing && !dragging && Math.Abs(sidebarColumn.Width.Value - originalWidth) > .1) SaveSidebarWidth(sidebarColumn);
            });
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        splitter.KeyUp += (_, e) =>
        {
            if (!dragging && (e.Key is Key.Left or Key.Right) && !closing) SaveSidebarWidth(sidebarColumn);
        };
        return splitter;
    }

    internal void RefreshSidebarWidthPreference()
    {
        if (sidebarWidthColumn is not { } column) return;
        EnsureSidebarOrder();
        var loaded = sidebarLayoutStore!.LoadWidth();
        column.Width = new GridLength(loaded.IsSuccess ? loaded.Value : DefaultSidebarWidth, GridUnitType.Pixel);
        if (!loaded.IsSuccess) status.Text = loaded.ErrorCode + ": " + loaded.Message;
    }

    private void SaveSidebarWidth(ColumnDefinition column)
    {
        var width = Math.Clamp(column.Width.Value, MinimumSidebarWidth, MaximumSidebarWidth);
        var saved = sidebarLayoutStore!.SaveWidth(width);
        if (!saved.IsSuccess) status.Text = saved.ErrorCode + ": " + saved.Message;
    }
}
