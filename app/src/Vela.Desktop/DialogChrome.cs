using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;

namespace Vela.Desktop;

/// <summary>The shared look of every popup window: no system frame, a rounded card with a soft shadow, a dark title bar with icon,
/// title and close button. <see cref="Apply"/> gives it to a window built with the system frame; the filament dialogs build it
/// themselves with <see cref="TitleBar"/> and <see cref="Frame"/>.</summary>
internal static class DialogChrome
{
    internal const double TitleBarHeight = 38;
    /// <summary>macOS: dialogs keep the system's own window (title bar with the traffic lights, square shadow drawn by the window
    /// server), as OrcaSlicer's and Bambu Studio's dialogs on the Mac (wxDialog with the native frame). The custom card needs a
    /// borderless transparent window there, whose old image stayed on screen when the dialog was dragged (owner 12-15).</summary>
    internal static readonly bool NativeFrame = OperatingSystem.IsMacOS();

    /// <summary>Replaces the system frame of <paramref name="window"/> with the shared look: its content goes under <see
    /// cref="TitleBar"/> inside <see cref="Frame"/> (<see cref="ResizableFrame"/> when resizable). Call it once the window is built
    /// and before it is shown; a window without the full system frame is left alone, so a second call does nothing. Sizes set so far
    /// are taken as the old client area: a fixed height and the height limits grow by the title bar. <paramref name="modeless"/>: a
    /// resizable non-modal window of fixed size keeps its minimize and maximize buttons; dialogs get only the close button.</summary>
    internal static void Apply(Window window, bool modeless = false, double resizeInside = ResizeInside)
    {
        if (window.SystemDecorations != SystemDecorations.Full || NativeFrame) return;
        // the card takes the dialogs' background (the dialog style's, which every dialog uses); the window's own value is not
        // read: before the window is shown it can still be the base theme's white, which ignores dark mode
        var background = ShellStyles.Surface;
        var body = window.Content as Control;
        var raw = body is null ? window.Content : null;
        window.Content = null;
        body ??= new ContentControl { Content = raw };
        static double Add(double value, double by) => double.IsFinite(value) && value > 0 ? value + by : value;
        if (window.SizeToContent is not (SizeToContent.Height or SizeToContent.WidthAndHeight)) window.Height = Add(window.Height, TitleBarHeight);
        window.MinHeight = Add(window.MinHeight, TitleBarHeight); window.MaxHeight = Add(window.MaxHeight, TitleBarHeight);
        var windowButtons = modeless && window.CanResize && window.SizeToContent == SizeToContent.Manual;
        var root = new Grid { Name = "DialogChromeRoot", RowDefinitions = new RowDefinitions("Auto,*") };
        root.Children.Add(TitleBar(window, window.Close, windowButtons));
        Grid.SetRow(body, 1); root.Children.Add(body);
        window.Content = window.CanResize ? ResizableFrame(window, root, background, resizeInside) : Frame(window, root, background);
    }

    private static string IconCss(string color) => $"* {{ stroke: {color} !important; }} .solid, circle[fill] {{ fill: {color} !important; }}";

    /// <summary>The dark title bar. <paramref name="windowButtons"/>: a large non-modal window also gets minimize and maximize /
    /// restore, and a double click on the bar toggles maximize.</summary>
    internal static Grid TitleBar(Window window, Action closeWindow, bool windowButtons = false)
    {
        if (NativeFrame)
        {
            // The system title bar shows the title and the window buttons. Its close button goes through the dialog's own close action
            // (some refuse while saving), as the custom close button did.
            window.Closing += (_, e) =>
            {
                if (e.IsProgrammatic || e.CloseReason != WindowCloseReason.WindowClosing) return;
                e.Cancel = true;
                Avalonia.Threading.Dispatcher.UIThread.Post(closeWindow);
            };
            return new Grid { Name = "FilamentDialogTitleBar", IsVisible = false };
        }
        var bar = new Grid { Name = "FilamentDialogTitleBar", ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Background = Brush.Parse("#24282B"), Height = 38 };
        var title = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 8,
            Margin = new Thickness(16, 0), VerticalAlignment = VerticalAlignment.Center };
        title.Children.Add(ShellStyles.Icon("ui_cube", 20, IconCss("#FF6B1C")));
        var label = new TextBlock { FontSize = 17, FontWeight = FontWeight.SemiBold,
            Foreground = Brushes.White, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        // follows the window's title (some dialogs set or change it after the bar is built)
        label.Bind(TextBlock.TextProperty, window.GetObservable(Window.TitleProperty));
        Grid.SetColumn(label, 1); title.Children.Add(label); bar.Children.Add(title);

        foreach (var state in new[] { ":pointerover", ":pressed" })
            window.Styles.Add(new Style(s => s.OfType<Button>().Class("filament-dialog-close").Class(state)
                .Template().OfType<ContentPresenter>().Name("PART_ContentPresenter"))
            { Setters = { new Setter(ContentPresenter.BackgroundProperty, ThemePalette.Brush("#474C50")), new Setter(ContentPresenter.ForegroundProperty, Brushes.White) } });
        Button Chrome(string name, Control icon, string tip, Action action)
        {
            var button = new Button { Name = name, Content = icon,
                Width = 32, Height = 32, MinWidth = 32, MinHeight = 32, Padding = new Thickness(5), CornerRadius = new CornerRadius(5),
                Background = Brushes.Transparent, BorderThickness = new Thickness(0),
                Foreground = Brushes.White, HorizontalContentAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            button.Classes.Add("filament-dialog-close");
            ToolTip.SetTip(button, tip); AutomationProperties.SetName(button, tip);
            button.Click += (_, _) => action();
            return button;
        }
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
        if (windowButtons)
        {
            // the main window's own minimize / maximize / restore icons (ProjectTabWindow), drawn white at the close button's weight
            buttons.Children.Add(Chrome("FilamentDialogMinimize", ShellStyles.Icon("topbar_min_light", 18, WindowIconCss), LocalText.Get("Minimize"),
                () => window.WindowState = WindowState.Minimized));
            var maximize = Chrome("FilamentDialogMaximize", ShellStyles.Icon("topbar_max_light", 18, WindowIconCss), LocalText.Get("Maximize"), () => ToggleMaximized(window));
            void ShowState()
            {
                var maximized = window.WindowState == WindowState.Maximized;
                maximize.Content = ShellStyles.Icon(maximized ? "topbar_win_light" : "topbar_max_light", 18, WindowIconCss);
                var tip = LocalText.Get(maximized ? "Restore" : "Maximize");
                ToolTip.SetTip(maximize, tip); AutomationProperties.SetName(maximize, tip);
            }
            window.PropertyChanged += (_, e) => { if (e.Property == Window.WindowStateProperty) ShowState(); };
            buttons.Children.Add(maximize);
        }
        buttons.Children.Add(Chrome("FilamentDialogClose", ShellStyles.Icon("ui_close", 18, IconCss("#FFFFFF")), LocalText.Get("Close"), closeWindow));
        Grid.SetColumn(buttons, 1); bar.Children.Add(buttons);
        bar.PointerPressed += (_, e) =>
        {
            if (e.Source is Visual source && (source == buttons || source.GetVisualAncestors().Contains(buttons))) return;
            if (!e.GetCurrentPoint(bar).Properties.IsLeftButtonPressed) return;
            if (windowButtons && e.ClickCount == 2) { ToggleMaximized(window); e.Handled = true; return; }
            // a maximized window stays where it is (restore first: the button or a double click)
            if (window.WindowState != WindowState.Maximized) window.BeginMoveDrag(e);
        };
        return bar;
    }

    private const string WindowIconCss = "* { stroke: #FFFFFF !important; stroke-width: 1.5 !important; }";

    internal static void ToggleMaximized(Window window) =>
        window.WindowState = window.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    /// <summary>The transparent margin around the card that holds its shadow (window size = card size + 2 × this); none with the
    /// system's frame (<see cref="NativeFrame"/>).</summary>
    internal static readonly double ShadowMargin = NativeFrame ? 0 : 24;
    /// <summary>The soft shadow of every custom-framed dialog.</summary>
    internal const string Shadow = "0 6 28 0 #38000000";

    /// <summary>The rounded card of a custom-framed dialog. The window has no system frame and a transparent background; the card sits
    /// in a transparent margin of <see cref="ShadowMargin"/> that holds the shadow, so Width / Height and Min / Max set before this
    /// call are card sizes and are grown here (a dimension sized to content grows by itself). Limits set later must add <see
    /// cref="Grow"/> themselves. All these dialogs are modal: a click in the margin lands on the dialog.</summary>
    internal static Border Frame(Window window, Control content, IBrush background)
    {
        if (NativeFrame) return new Border { Name = "FilamentDialogFrame", Background = background, Child = content };
        window.SystemDecorations = SystemDecorations.None;
        window.Background = Brushes.Transparent;
        window.TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        window.TransparencyBackgroundFallback = Brushes.Transparent;
        static double Add(double value) => double.IsFinite(value) && value > 0 ? value + Grow : value;
        var toContent = window.SizeToContent;
        if (toContent is not (SizeToContent.Width or SizeToContent.WidthAndHeight)) window.Width = Add(window.Width);
        if (toContent is not (SizeToContent.Height or SizeToContent.WidthAndHeight)) window.Height = Add(window.Height);
        window.MinWidth = Add(window.MinWidth); window.MinHeight = Add(window.MinHeight);
        window.MaxWidth = Add(window.MaxWidth); window.MaxHeight = Add(window.MaxHeight);
        var frame = new Border { Name = "FilamentDialogFrame", CornerRadius = new CornerRadius(12), ClipToBounds = true,
            Background = background, Child = content };
        return new Border { Name = "FilamentDialogShadow", Margin = new Thickness(ShadowMargin), CornerRadius = new CornerRadius(12), Background = background,
            BoxShadow = BoxShadows.Parse(Shadow), Child = frame };
    }

    /// <summary>How far the resize band reaches out of the card into the shadow margin, and into the card (3: the title bar's 32-high
    /// buttons start 3 below the card's top, so the band never covers them).</summary>
    internal const double ResizeOutside = 10, ResizeInside = 3;
    private const double ResizeCorner = 18;

    /// <summary><see cref="Frame"/> for a large resizable non-modal window: the system frame is gone, so a band along the card's edges
    /// and corners resizes it with the matching cursor. Maximized, the shadow margin, shadow, rounded corners and band go and the card
    /// fills the work area. <paramref name="inside"/>: how far the band reaches into the card along the left, right and lower edges
    /// and lower corners (the top keeps <see cref="ResizeInside"/>: the title bar's buttons). A window whose content is a native
    /// window there (a web page takes the pointer before any Avalonia control) keeps that strip free and gives its width
    /// here.</summary>
    internal static Panel ResizableFrame(Window window, Control content, IBrush background, double inside = ResizeInside)
    {
        if (NativeFrame) return new Panel { Name = "FilamentDialogResizableFrame", Children = { Frame(window, content, background) } };
        var shadow = Frame(window, content, background);
        var card = (Border)shadow.Child!;
        var edges = new Panel { Name = "FilamentDialogResizeEdges" };
        var o = ShadowMargin - ResizeOutside;
        const double t = ResizeOutside + ResizeInside, c = ResizeCorner + ResizeOutside;
        var ti = ResizeOutside + Math.Max(ResizeInside, inside);   // the band's thickness on the left, right and lower edges
        void Edge(WindowEdge edge, StandardCursorType cursor, HorizontalAlignment h, VerticalAlignment v, double width, double height, Thickness margin)
        {
            var grip = new Border { Name = "FilamentDialogResize" + edge, Tag = edge, Background = Brushes.Transparent, Cursor = new Cursor(cursor),
                HorizontalAlignment = h, VerticalAlignment = v, Width = width, Height = height, Margin = margin };
            grip.PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed || window.WindowState != WindowState.Normal) return;
                e.Handled = true;
                FramelessResize.Begin(window, edge, e);
            };
            edges.Children.Add(grip);
        }
        Edge(WindowEdge.North, StandardCursorType.TopSide, HorizontalAlignment.Stretch, VerticalAlignment.Top, double.NaN, t, new Thickness(o + c, o, o + c, 0));
        Edge(WindowEdge.South, StandardCursorType.BottomSide, HorizontalAlignment.Stretch, VerticalAlignment.Bottom, double.NaN, ti, new Thickness(o + c, 0, o + c, o));
        Edge(WindowEdge.West, StandardCursorType.LeftSide, HorizontalAlignment.Left, VerticalAlignment.Stretch, ti, double.NaN, new Thickness(o, o + c, 0, o + c));
        Edge(WindowEdge.East, StandardCursorType.RightSide, HorizontalAlignment.Right, VerticalAlignment.Stretch, ti, double.NaN, new Thickness(0, o + c, o, o + c));
        // a corner is an L of two arms as thick as the edge band (so it reaches no deeper into the card than the edges and
        // leaves the title bar's buttons alone), each ResizeCorner long along the card
        void Corner(WindowEdge edge, StandardCursorType cursor, HorizontalAlignment h, VerticalAlignment v)
        {
            Thickness At(double x, double y) => new(h == HorizontalAlignment.Left ? x : 0, v == VerticalAlignment.Top ? y : 0,
                h == HorizontalAlignment.Right ? x : 0, v == VerticalAlignment.Bottom ? y : 0);
            var lower = v == VerticalAlignment.Bottom;
            Edge(edge, cursor, h, v, c, lower ? ti : t, At(o, o));
            Edge(edge, cursor, h, v, lower ? ti : t, c, At(o, o));
        }
        Corner(WindowEdge.NorthWest, StandardCursorType.TopLeftCorner, HorizontalAlignment.Left, VerticalAlignment.Top);
        Corner(WindowEdge.NorthEast, StandardCursorType.TopRightCorner, HorizontalAlignment.Right, VerticalAlignment.Top);
        Corner(WindowEdge.SouthWest, StandardCursorType.BottomLeftCorner, HorizontalAlignment.Left, VerticalAlignment.Bottom);
        Corner(WindowEdge.SouthEast, StandardCursorType.BottomRightCorner, HorizontalAlignment.Right, VerticalAlignment.Bottom);
        var shadows = shadow.BoxShadow;
        void Apply()
        {
            var maximized = window.WindowState is WindowState.Maximized or WindowState.FullScreen;
            shadow.Margin = maximized ? window.OffScreenMargin : new Thickness(ShadowMargin);
            shadow.CornerRadius = card.CornerRadius = new CornerRadius(maximized ? 0 : 12);
            shadow.BoxShadow = maximized ? default : shadows;
            edges.IsVisible = window.WindowState == WindowState.Normal;
        }
        window.PropertyChanged += (_, e) => { if (e.Property == Window.WindowStateProperty || e.Property == Window.OffScreenMarginProperty) Apply(); };
        Apply();
        return new Panel { Name = "FilamentDialogResizableFrame", Children = { shadow, edges } };
    }

    internal static readonly double Grow = 2 * ShadowMargin;
}

/// <summary>The old name of <see cref="DialogChrome"/>; remove once nothing uses it.</summary>
internal static class FilamentDialogChrome
{
    internal static Grid TitleBar(Window window, Action closeWindow, bool windowButtons = false) => DialogChrome.TitleBar(window, closeWindow, windowButtons);
    internal static Border Frame(Window window, Control content, IBrush background) => DialogChrome.Frame(window, content, background);
}
