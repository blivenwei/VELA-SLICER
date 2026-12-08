using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Vela.Contracts;
using Vela.Desktop.PluginUi;

namespace Vela.Desktop;

/// <summary>The picture viewer over the whole main window, as a layer of the window's overlay layer (no window of its own). While open
/// it takes every pointer and key of the window and plugin popups of the window hide (a popup is a window over the main window); on
/// close they come back and the focus returns where it was. Plugins open it with ctx.ui.show_images (pictures of their data folder
/// only, <see cref="CheckPictures"/>).</summary>
internal sealed class ImageViewerOverlay : Grid
{
    internal sealed record Picture(string Path, string Title);

    internal const double MinScale = 0.05, MaxScale = 16, Step = 1.2, PixelatedFrom = 3;
    internal const int MaxPictures = 50;
    internal const long MaxPictureBytes = 64L * 1024 * 1024;
    internal static readonly string[] PictureExtensions = [".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp"];

    internal const string CloseText = "Close picture (Esc)";
    internal const string PreviousText = "Previous picture (←)";
    internal const string NextText = "Next picture (→)";
    internal const string FitText = "Fit to window";
    internal const string ActualText = "Actual size 1:1";
    internal const string HintText = "Wheel: zoom · Drag: move · Double-click: fit / 1:1 · ← →: other pictures · Esc: close";
    internal const string FailedText = "The picture could not be opened.";

    private static readonly List<ImageViewerOverlay> Open = [];
    private static readonly IBrush Dim = new SolidColorBrush(Color.FromArgb(0xE6, 0x0E, 0x0F, 0x11));
    private static readonly IBrush Glass = new SolidColorBrush(Color.FromArgb(0xD9, 0x26, 0x28, 0x2C));
    private static readonly IBrush GlassHover = new SolidColorBrush(Color.FromArgb(0xE6, 0x45, 0x48, 0x4E));
    private static readonly IBrush GlassPressed = new SolidColorBrush(Color.FromArgb(0xFF, 0x5A, 0x5E, 0x66));
    private static readonly IBrush Ink = new SolidColorBrush(Color.FromRgb(0xF2, 0xF2, 0xF2));
    private static readonly IBrush Muted = new SolidColorBrush(Color.FromRgb(0xA8, 0xAA, 0xAE));

    private readonly TopLevel top;
    private readonly OverlayLayer layer;
    private readonly Stage stage;
    private readonly TextBlock counter = new() { Name = "ImageViewerCounter", Foreground = Ink, FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock caption = new() { Name = "ImageViewerTitle", Foreground = Ink, FontSize = 13, FontWeight = FontWeight.SemiBold, MaxWidth = 560,
        TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock zoom = new() { Name = "ImageViewerZoom", Foreground = Ink, FontSize = 13, MinWidth = 48, TextAlignment = TextAlignment.Right,
        VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock hint = new() { Name = "ImageViewerHint", Foreground = Muted, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly TextBlock failure = new() { Name = "ImageViewerFailure", Foreground = Ink, FontSize = 14, IsVisible = false,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
    private readonly Button close, previous, next, fit, actual;
    private readonly Dictionary<int, Bitmap?> bitmaps = [];
    private readonly List<PluginViewportPopup> hidden = [];
    private IReadOnlyList<Picture> pictures = [];
    private IInputElement? focusBefore;
    private PluginViewportPopup? activeBefore;
    private bool appWasActive, closed;
    private int at, loading;
    private double scale = 1, x, y;
    private bool fitted = true;
    private (Point Start, double X, double Y, bool Moved, bool OnPicture)? drag;

    private ImageViewerOverlay(TopLevel top, OverlayLayer layer)
    {
        this.top = top; this.layer = layer;
        Name = "ImageViewerOverlay";
        Background = Dim;
        Focusable = true;
        ClipToBounds = true;
        Styles.Add(ButtonLook());
        stage = new Stage(this) { Name = "ImageViewerStage" };
        close = Round("ImageViewerClose", 40, Cross());
        close.HorizontalAlignment = HorizontalAlignment.Right; close.VerticalAlignment = VerticalAlignment.Top; close.Margin = new Thickness(0, 16, 16, 0);
        close.Click += (_, _) => Close();
        previous = Round("ImageViewerPrevious", 48, Chevron(left: true));
        previous.HorizontalAlignment = HorizontalAlignment.Left; previous.VerticalAlignment = VerticalAlignment.Center; previous.Margin = new Thickness(16, 0, 0, 0);
        previous.Click += (_, _) => Show(at - 1);
        next = Round("ImageViewerNext", 48, Chevron(left: false));
        next.HorizontalAlignment = HorizontalAlignment.Right; next.VerticalAlignment = VerticalAlignment.Center; next.Margin = new Thickness(0, 0, 16, 0);
        next.Click += (_, _) => Show(at + 1);
        fit = Pill("ImageViewerFit", FitText);
        fit.Click += (_, _) => Fit();
        actual = Pill("ImageViewerActual", "1:1");
        actual.Click += (_, _) => Actual(null);
        var bar = new Border
        {
            Name = "ImageViewerBar", Background = Glass, CornerRadius = new CornerRadius(18), Padding = new Thickness(16, 4, 6, 4),
            HorizontalAlignment = HorizontalAlignment.Center, IsHitTestVisible = true,
            Child = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14, Children = { counter, caption, zoom, fit, actual } },
        };
        var foot = new StackPanel { Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(24, 0, 24, 16), Children = { bar, hint } };
        Children.Add(stage);
        Children.Add(failure);
        Children.Add(previous);
        Children.Add(next);
        Children.Add(foot);
        Children.Add(close);
        ShowTexts();
        // Every key of the window while it is open, before the window's own handlers (shortcuts of the 3D view, Ctrl+W of the tabs).
        top.AddHandler(KeyDownEvent, OnWindowKey, RoutingStrategies.Tunnel, handledEventsToo: true);
        top.AddHandler(KeyUpEvent, OnWindowKeyUp, RoutingStrategies.Tunnel, handledEventsToo: true);
        top.AddHandler(TextInputEvent, OnWindowText, RoutingStrategies.Tunnel, handledEventsToo: true);
        layer.PropertyChanged += OnLayerChanged;
        if (top is Window w) w.PropertyChanged += OnWindowChanged;
        LocalText.Current.Changed += OnLanguageChanged;
    }

    // ---- open and close ----

    internal static ImageViewerOverlay? On(TopLevel? top) => Open.FirstOrDefault(o => ReferenceEquals(o.top, top));

    /// <summary>The viewer opened last (tests and slicer-cli).</summary>
    internal static ImageViewerOverlay? Current => Open.LastOrDefault();

    /// <summary>Some viewer is open: web pages (native windows, drawn over everything in their area) hide meanwhile.</summary>
    internal static bool AnyOpen => Open.Count > 0;

    internal static event Action? OpenChanged;

    /// <summary>Shows <paramref name="pictures"/> over the whole of <paramref name="top"/> starting with <paramref name="index"/> (UI
    /// thread). An open viewer of that window shows the new pictures instead. <paramref name="userAsked"/>: opened by the user's click
    /// (the window is then activated so the keys reach the viewer; never while slicer-cli drives the app).</summary>
    internal static KernelResult<ImageViewerOverlay> Show(TopLevel top, IReadOnlyList<Picture> pictures, int index, bool userAsked = true)
    {
        if (pictures.Count == 0) return new(ErrorCode.InvalidArgument, null, "no pictures.");
        if (On(top) is { } open) { open.Replace(pictures, index); return new(ErrorCode.Success, open); }
        if (OverlayLayer.GetOverlayLayer(top) is not { } layer) return new(ErrorCode.Unsupported, null, "the window has no overlay layer.");
        var viewer = new ImageViewerOverlay(top, layer);
        viewer.Begin(pictures, index, userAsked);
        return new(ErrorCode.Success, viewer);
    }

    private void Begin(IReadOnlyList<Picture> list, int index, bool userAsked)
    {
        focusBefore = top.FocusManager?.GetFocusedElement();
        var window = top as Window;
        var popups = window?.OwnedWindows.OfType<PluginViewportPopup>().Where(p => p.IsVisible).ToArray() ?? [];
        activeBefore = popups.FirstOrDefault(p => p.IsActive);
        appWasActive = (window?.IsActive ?? false) || activeBefore is not null;
        // A plugin popup is a window over this one: it hides while the pictures are shown (also one dragged outside the main window).
        foreach (var p in popups) { p.Suspend(); hidden.Add(p); }
        Cover();
        layer.Children.Add(this);
        Open.Add(this);
        Replace(list, index);
        if (userAsked && appWasActive && !NoActivateHook.Engaged && window is { IsActive: false }) window.Activate();
        Focus();
        OpenChanged?.Invoke();
    }

    internal void Close()
    {
        if (closed) return;
        closed = true;
        top.RemoveHandler(KeyDownEvent, OnWindowKey);
        top.RemoveHandler(KeyUpEvent, OnWindowKeyUp);
        top.RemoveHandler(TextInputEvent, OnWindowText);
        layer.PropertyChanged -= OnLayerChanged;
        if (top is Window w) w.PropertyChanged -= OnWindowChanged;
        LocalText.Current.Changed -= OnLanguageChanged;
        layer.Children.Remove(this);
        Open.Remove(this);
        foreach (var b in bitmaps.Values) b?.Dispose();
        bitmaps.Clear();
        var activate = appWasActive && !NoActivateHook.Engaged;
        foreach (var p in hidden) p.Resume(activate: activate && ReferenceEquals(p, activeBefore));
        hidden.Clear();
        if (activeBefore is null && focusBefore is Visual v && v.IsAttachedToVisualTree() && focusBefore is InputElement { IsEffectivelyVisible: true, IsEffectivelyEnabled: true } e)
            e.Focus();
        OpenChanged?.Invoke();
    }

    internal bool IsClosed => closed;

    private void Replace(IReadOnlyList<Picture> list, int index)
    {
        foreach (var b in bitmaps.Values) b?.Dispose();
        bitmaps.Clear();
        pictures = list.ToArray();
        previous.IsVisible = next.IsVisible = pictures.Count > 1;
        Show(index);
    }

    // ---- pictures ----

    internal int Index => at;
    internal int Count => pictures.Count;
    internal string Title => pictures.Count > 0 ? pictures[at].Title : "";
    internal double Scale => scale;
    internal bool Fitted => fitted;
    internal Bitmap? Bitmap => bitmaps.GetValueOrDefault(at);
    /// <summary>Where the picture is drawn in the viewer (DIPs; empty while it loads or could not be read).</summary>
    internal Rect PictureBounds => Bitmap is { } b ? new Rect(x, y, b.PixelSize.Width * PixelToDip * scale, b.PixelSize.Height * PixelToDip * scale) : default;

    /// <summary>One picture pixel at 100 %: one screen pixel.</summary>
    private double PixelToDip => 1 / Math.Max(0.25, top.RenderScaling);

    /// <summary>Shows picture <paramref name="n"/> (wraps around), fitted; the picture is read on a background thread.</summary>
    internal void Show(int n)
    {
        if (pictures.Count == 0 || closed) return;
        at = ((n % pictures.Count) + pictures.Count) % pictures.Count;
        drag = null;
        var serial = ++loading;
        if (bitmaps.ContainsKey(at)) { Shown(); return; }
        var path = pictures[at].Path;
        var index = at;
        Shown();
        _ = Task.Run(() =>
        {
            try { return new Bitmap(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or InvalidOperationException)
            {
                Vela.Application.Diagnostics.AppLog.Warning("image-viewer", "picture not read: " + ex.Message);
                return null;
            }
        }).ContinueWith(t => Dispatcher.UIThread.Post(() =>
        {
            var bitmap = t.IsCompletedSuccessfully ? t.Result : null;
            if (closed || !ReferenceEquals(pictures.ElementAtOrDefault(index)?.Path, path)) { bitmap?.Dispose(); return; }
            bitmaps[index] = bitmap;
            if (serial == loading) Shown();
        }), TaskScheduler.Default);
    }

    /// <summary>Waits until the shown picture is read (tests and slicer-cli).</summary>
    internal async Task<bool> LoadedAsync(TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        while (!closed && !bitmaps.ContainsKey(at) && DateTime.UtcNow < until) await Task.Delay(20);
        return bitmaps.ContainsKey(at);
    }

    private void Shown()
    {
        var ready = bitmaps.TryGetValue(at, out var bitmap);
        failure.IsVisible = ready && bitmap is null;
        Fit();
    }

    internal void Fit()
    {
        if (Bitmap is { } b && stage.Bounds.Width > 0 && stage.Bounds.Height > 0)
        {
            double w = b.PixelSize.Width * PixelToDip, h = b.PixelSize.Height * PixelToDip;
            scale = Math.Clamp(Math.Min(stage.Bounds.Width / w, stage.Bounds.Height / h), MinScale, MaxScale);
            x = (stage.Bounds.Width - w * scale) / 2; y = (stage.Bounds.Height - h * scale) / 2;
        }
        fitted = true;
        Changed();
    }

    internal void Actual(Point? around) => ZoomAt(around ?? Middle, 1 / scale);

    private Point Middle => new(stage.Bounds.Width / 2, stage.Bounds.Height / 2);

    /// <summary>Zooms by <paramref name="factor"/> keeping the point under <paramref name="around"/> (stage DIPs) where it is.</summary>
    internal void ZoomAt(Point around, double factor)
    {
        var to = Math.Clamp(scale * factor, MinScale, MaxScale);
        var k = to / scale;
        x = around.X - (around.X - x) * k; y = around.Y - (around.Y - y) * k; scale = to; fitted = false;
        Changed();
    }

    internal void MoveBy(double dx, double dy) { x += dx; y += dy; fitted = false; Changed(); }

    private void Changed()
    {
        zoom.Text = Math.Round(scale * 100).ToString(System.Globalization.CultureInfo.InvariantCulture) + "%";
        counter.Text = pictures.Count > 1 ? (at + 1) + " / " + pictures.Count : "";
        counter.IsVisible = pictures.Count > 1;
        caption.Text = Title;
        caption.IsVisible = Title.Length > 0;
        stage.InvalidateVisual();
    }

    // ---- size, texts ----

    /// <summary>Covers the whole window; maximized, part of the window lies off screen and the X stays on screen.</summary>
    private void Cover()
    {
        var off = top is Window w ? w.OffScreenMargin : default;
        var size = layer.Bounds.Width > 0 ? layer.Bounds.Size : top.ClientSize;
        Width = Math.Max(0, size.Width - off.Left - off.Right);
        Height = Math.Max(0, size.Height - off.Top - off.Bottom);
        Canvas.SetLeft(this, off.Left);
        Canvas.SetTop(this, off.Top);
    }

    private void OnLayerChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == BoundsProperty) Resized();
    }

    private void OnWindowChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Window.OffScreenMarginProperty || e.Property == TopLevel.ClientSizeProperty) Resized();
    }

    private void Resized()
    {
        if (closed) return;
        var before = stage.Bounds;
        Cover();
        // the stage gets its new size in the next layout pass; then a fitted picture fits again, a zoomed one keeps its middle
        Dispatcher.UIThread.Post(() =>
        {
            if (closed) return;
            if (fitted) Fit();
            else { x += (stage.Bounds.Width - before.Width) / 2; y += (stage.Bounds.Height - before.Height) / 2; Changed(); }
        }, DispatcherPriority.Render);
    }

    private void ShowTexts()
    {
        ToolTip.SetTip(close, LocalText.Get(CloseText));
        ToolTip.SetTip(previous, LocalText.Get(PreviousText));
        ToolTip.SetTip(next, LocalText.Get(NextText));
        ToolTip.SetTip(actual, LocalText.Get(ActualText));
        Avalonia.Automation.AutomationProperties.SetName(close, LocalText.Get(CloseText));
        Avalonia.Automation.AutomationProperties.SetName(previous, LocalText.Get(PreviousText));
        Avalonia.Automation.AutomationProperties.SetName(next, LocalText.Get(NextText));
        Avalonia.Automation.AutomationProperties.SetName(actual, LocalText.Get(ActualText));
        fit.Content = LocalText.Get(FitText);
        hint.Text = LocalText.Get(HintText);
        failure.Text = LocalText.Get(FailedText);
    }

    private void OnLanguageChanged()
    {
        if (!closed) Dispatcher.UIThread.Post(ShowTexts);
    }

    // ---- keys and pointer ----

    private void OnWindowKey(object? sender, KeyEventArgs e)
    {
        if (closed) return;
        e.Handled = true;   // nothing under the viewer gets a key
        if ((e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta)) == 0) PressKey(e.Key);
    }

    /// <summary>A key of the viewer: Esc closes, ← → switch, + - zoom, 0 fits, 1 shows 1:1.</summary>
    internal void PressKey(Key key)
    {
        switch (key)
        {
            case Avalonia.Input.Key.Escape: Close(); break;
            case Avalonia.Input.Key.Left: Show(at - 1); break;
            case Avalonia.Input.Key.Right: Show(at + 1); break;
            case Avalonia.Input.Key.Add or Avalonia.Input.Key.OemPlus: ZoomAt(Middle, Step); break;
            case Avalonia.Input.Key.Subtract or Avalonia.Input.Key.OemMinus: ZoomAt(Middle, 1 / Step); break;
            case Avalonia.Input.Key.D0 or Avalonia.Input.Key.NumPad0: Fit(); break;
            case Avalonia.Input.Key.D1 or Avalonia.Input.Key.NumPad1: Actual(null); break;
        }
    }

    private void OnWindowKeyUp(object? sender, KeyEventArgs e) { if (!closed) e.Handled = true; }
    private void OnWindowText(object? sender, TextInputEventArgs e) { if (!closed) e.Handled = true; }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        e.Handled = true;
        if (e.Delta.Y != 0) ZoomAt(e.GetPosition(stage), e.Delta.Y > 0 ? Step : 1 / Step);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        e.Handled = true;
        if (e.Source is Visual s && s.FindAncestorOfType<Button>(includeSelf: true) is not null) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var p = e.GetPosition(stage);
        if (e.ClickCount >= 2 && e.ClickCount % 2 == 0 && PictureBounds.Contains(p))
        {
            drag = null;
            if (fitted) Actual(p); else Fit();
            return;
        }
        drag = (p, x, y, false, PictureBounds.Contains(p) || e.Source is Border { Name: "ImageViewerBar" } || e.Source is TextBlock);
        e.Pointer.Capture(this);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        e.Handled = true;
        if (drag is not { } d) return;
        var p = e.GetPosition(stage);
        double dx = p.X - d.Start.X, dy = p.Y - d.Start.Y;
        var moved = d.Moved || Math.Abs(dx) + Math.Abs(dy) > 3;
        drag = d with { Moved = moved };
        if (!moved) return;
        x = d.X + dx; y = d.Y + dy; fitted = false;
        Changed();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        e.Handled = true;
        if (drag is not { } d) return;
        drag = null;
        e.Pointer.Capture(null);
        if (!d.Moved && !d.OnPicture) Close();
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        drag = null;
    }

    // ---- path check (ctx.ui.show_images) ----

    /// <summary>The pictures a plugin may show: files in its data folder (pictures the user attached are saved there by the plugin),
    /// no link or junction on the way, a picture type, at most <see cref="MaxPictureBytes"/>; 1 to <see cref="MaxPictures"/> of them.
    /// Returns the full paths.</summary>
    internal static KernelResult<string[]> CheckPictures(string dataDirectory, IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return new(ErrorCode.InvalidArgument, null, "show_images needs at least one picture.");
        if (paths.Count > MaxPictures) return new(ErrorCode.InvalidArgument, null, "show_images takes at most " + MaxPictures + " pictures.");
        var root = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(dataDirectory));
        var full = new string[paths.Count];
        for (var i = 0; i < paths.Count; i++)
        {
            var given = paths[i] ?? "";
            string path;
            try { path = System.IO.Path.GetFullPath(System.IO.Path.IsPathRooted(given) ? given : System.IO.Path.Combine(root, given)); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return Refuse(given, "is not a valid path"); }
            if (given.Trim().Length == 0 || !path.StartsWith(root + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return Refuse(given, "is outside the plugin's data folder");
            if (!PictureExtensions.Contains(System.IO.Path.GetExtension(path).ToLowerInvariant())) return Refuse(given, "is not a picture (png, jpg, bmp, gif, webp)");
            try
            {
                var file = new FileInfo(path);
                if (!file.Exists) return Refuse(given, "does not exist");
                if (file.Length > MaxPictureBytes) return Refuse(given, "is larger than 64 MB");
                // a link or junction inside the data folder could lead anywhere
                for (FileSystemInfo? f = file; f is not null && f.FullName.Length > root.Length; f = f is FileInfo fi ? fi.Directory : ((DirectoryInfo)f).Parent)
                    if ((f.Attributes & FileAttributes.ReparsePoint) != 0) return Refuse(given, "goes through a link");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Refuse(given, "cannot be read"); }
            full[i] = path;
        }
        return new(ErrorCode.Success, full);

        static KernelResult<string[]> Refuse(string path, string why) => new(ErrorCode.InvalidArgument, null, "show_images: " + path + " " + why + ".");
    }

    // ---- look ----

    private static Style ButtonLook()
    {
        return new Style(s => s.OfType<Button>().Class("viewer"))
        {
            Setters = { new Setter(TemplatedControl.ForegroundProperty, Ink), new Setter(TemplatedControl.BackgroundProperty, Glass), new Setter(TemplatedControl.BorderThicknessProperty, new Thickness(0)),
                new Setter(CursorProperty, new Cursor(StandardCursorType.Hand)) },
            Children =
            {
                new Style(s => s.Nesting().Template().OfType<ContentPresenter>().Name("PART_ContentPresenter"))
                    { Setters = { new Setter(ContentPresenter.BackgroundProperty, Glass), new Setter(ContentPresenter.ForegroundProperty, Ink) } },
                new Style(s => s.Nesting().Class(":pointerover").Template().OfType<ContentPresenter>().Name("PART_ContentPresenter"))
                    { Setters = { new Setter(ContentPresenter.BackgroundProperty, GlassHover), new Setter(ContentPresenter.ForegroundProperty, Ink) } },
                new Style(s => s.Nesting().Class(":pressed").Template().OfType<ContentPresenter>().Name("PART_ContentPresenter"))
                    { Setters = { new Setter(ContentPresenter.BackgroundProperty, GlassPressed), new Setter(ContentPresenter.ForegroundProperty, Ink) } },
            },
        };
    }

    private static Button Round(string name, double size, Control glyph)
    {
        var b = new Button { Name = name, Width = size, Height = size, MinWidth = size, MinHeight = size, Padding = new Thickness(0),
            CornerRadius = new CornerRadius(size / 2), Content = glyph, HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center, Focusable = false };
        b.Classes.Add("viewer");
        return b;
    }

    private static Button Pill(string name, string text)
    {
        var b = new Button { Name = name, Content = text, Padding = new Thickness(12, 3), MinHeight = 26, FontSize = 12, CornerRadius = new CornerRadius(13),
            VerticalAlignment = VerticalAlignment.Center, Focusable = false };
        b.Classes.Add("viewer");
        return b;
    }

    private static Control Cross() => new Avalonia.Controls.Shapes.Path
    {
        Data = Geometry.Parse("M 0,0 L 14,14 M 14,0 L 0,14"), Stroke = Ink, StrokeThickness = 2.2, StrokeLineCap = PenLineCap.Round,
        Width = 14, Height = 14, IsHitTestVisible = false,
    };

    private static Control Chevron(bool left) => new Avalonia.Controls.Shapes.Path
    {
        Data = Geometry.Parse(left ? "M 10,0 L 0,10 L 10,20" : "M 0,0 L 10,10 L 0,20"), Stroke = Ink, StrokeThickness = 2.4,
        StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round, Width = 10, Height = 20, IsHitTestVisible = false,
    };

    /// <summary>Draws the picture where the viewer has it; pixel by pixel from 300 % on, so the edges are sharp.</summary>
    private sealed class Stage(ImageViewerOverlay owner) : Control
    {
        public override void Render(DrawingContext context)
        {
            context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
            if (owner.Bitmap is not { } b) return;
            var mode = owner.scale >= PixelatedFrom ? BitmapInterpolationMode.None : BitmapInterpolationMode.HighQuality;
            using (context.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = mode }))
                context.DrawImage(b, new Rect(b.Size), owner.PictureBounds);
        }

        protected override void OnSizeChanged(SizeChangedEventArgs e)
        {
            base.OnSizeChanged(e);
            if (owner.fitted) owner.Fit();
        }
    }
}
