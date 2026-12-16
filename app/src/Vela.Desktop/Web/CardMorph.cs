using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Rendering.Composition;
using Avalonia.VisualTree;

namespace Vela.Desktop.Web;

/// <summary>
/// The model card grows into its detail window and shrinks back on close. A window cannot morph, so a stand-in picture on a white
/// panel flies from the card to the dialog's place in the owner's overlay layer; the real window then opens exactly over it.
/// All motion is composition animation (render thread), so a busy UI thread cannot make it stutter. Reduced motion opens the window plainly.
/// </summary>
internal static class CardMorph
{
    internal static readonly TimeSpan OpenTime = TimeSpan.FromMilliseconds(300), CloseTime = TimeSpan.FromMilliseconds(210);
    internal const double ScrimOpacity = 0.28;
    // Even curves: emphasized ones reached ~90 % in the first fifth, so the panel jumped to full size and then stood blank.
    private static readonly Easing Decelerate = new SplineEasing(0.25, 0.1, 0.25, 1);
    private static readonly Easing Accelerate = new SplineEasing(0.4, 0, 0.6, 1);
    /// <summary>
    /// The card's picture fades out over this share of the flight; from then on the panel carries a picture of the window itself,
    /// drawn before the flight (the card picture stretched to the window's size looked like zoomed content).
    /// </summary>
    private const double CardFade = 0.3;
    private static readonly Easing Linear = new LinearEasing();
    /// <summary>
    /// Press on click: the card sinks to <see cref="PressScale"/> and stays down while the window is built (the UI thread is busy
    /// then, nothing can animate), then flies from there and springs back.
    /// </summary>
    private static readonly TimeSpan PressTime = TimeSpan.FromMilliseconds(110), ReleaseTime = TimeSpan.FromMilliseconds(220);
    private const double PressScale = 0.95;

    /// <summary>Shows <paramref name="dialog"/> modally over <paramref name="owner"/>, morphing from <paramref name="card"/>.</summary>
    /// <param name="content">Size of the window's visible card; <paramref name="shadow"/> the transparent margin around it.</param>
    public static async Task<T?> ShowDialogAsync<T>(Window dialog, Control card, Window owner, Size content, double shadow)
    {
        if (!UiMotionSettings.Enabled || OverlayLayer.GetOverlayLayer(owner) is not { } layer)
            return await dialog.ShowDialog<T?>(owner);

        // Placed in the owner's client space, never from the overlay layer's size: the layer may be created by this call and not be laid out yet.
        var vCard = ElementComposition.GetElementVisual(card);
        if (vCard is not null)
        {
            Press(vCard, card.Bounds.Size, 1, PressScale, PressTime, Decelerate);
            await Task.Delay(PressTime);
        }
        var place = Place(owner, content, shadow);
        var size = owner.ClientSize;
        var scrim = new Border { Background = Brushes.Black, Opacity = 0, Width = size.Width, Height = size.Height };
        var panel = new Border { Background = ShellStyles.Surface, CornerRadius = new CornerRadius(12), Width = content.Width, Height = content.Height };
        var picture = new Image { Stretch = Stretch.Fill };
        // Hidden until its first frame is synced: the renderer's first sync of a new visual sets offset and opacity from layout,
        // which cancels any animation started before it.
        var stage = new Canvas { Width = size.Width, Height = size.Height, Opacity = 0, Children = { scrim, panel, picture } };
        layer.Children.Add(stage);
        try
        {
            owner.UpdateLayout();
            if (owner.TranslatePoint(place.Content.TopLeft, layer) is not { } at || Drawn(card, layer, vCard is null ? 1 : PressScale) is not { } from
                || ElementComposition.GetElementVisual(scrim) is not { } vScrim || ElementComposition.GetElementVisual(panel) is not { } vPanel
                || ElementComposition.GetElementVisual(picture) is not { } vPicture)
            {
                layer.Children.Remove(stage);
                if (vCard is not null) Press(vCard, card.Bounds.Size, PressScale, 1, ReleaseTime, Decelerate);
                dialog.WindowStartupLocation = WindowStartupLocation.Manual;
                dialog.Position = place.Position;
                return await dialog.ShowDialog<T?>(owner);
            }

            var to = new Rect(at, content);
            picture.Source = Snapshot(card);
            picture.Width = from.Width; picture.Height = from.Height;
            Canvas.SetLeft(panel, to.X); Canvas.SetTop(panel, to.Y);
            Canvas.SetLeft(picture, from.X); Canvas.SetTop(picture, from.Y);
            var shot = new Image { Stretch = Stretch.Fill, Width = content.Width, Height = content.Height };
            panel.ClipToBounds = true;
            panel.Child = shot;
            stage.UpdateLayout();
            await vPanel.Compositor.RequestCommitAsync();
            var grow = new Vector3D(to.Width / from.Width, to.Height / from.Height, 1);

            // The window opens first, invisible (transparent around its visible card), and the flight starts once its first frame is drawn:
            // building it holds the UI thread, and on Windows composition animations stall meanwhile. It lands exactly on the panel
            // (placed, not centred by the system) and shows the moment the flight ends.
            NoSystemAnimation(dialog);
            dialog.WindowStartupLocation = WindowStartupLocation.Manual;
            dialog.Position = place.Position;
            var body = dialog.Content as Control;
            if (body is not null) body.Opacity = 0;
            var drawn = new TaskCompletionSource();
            dialog.Opened += (_, _) => dialog.RequestAnimationFrame(_ => drawn.TrySetResult());
            // Where the window's card is on the layer now: the user may drag the window, and a system frame (macOS) puts the client
            // area below its title bar, away from the position set above.
            Point? CardOnLayer() => dialog.IsVisible
                && owner.TranslatePoint(owner.PointToClient(dialog.PointToScreen(new Point(shadow, shadow))), layer) is { } p ? p : null;
            var last = to;

            // Close: the window's last picture rides the panel back to the card. The first close is held for one frame so the picture is on
            // the panel before the window goes; the second goes through. Window.Close(result) keeps its result across the hold.
            Task? closing = null;
            var held = false;
            dialog.Closing += async (_, e) =>
            {
                if (held || e.Cancel || body is null || e.CloseReason is not (WindowCloseReason.WindowClosing or WindowCloseReason.Undefined)) return;
                held = true;
                e.Cancel = true;
                if (CardOnLayer() is { } now) last = new Rect(now, to.Size);
                (shot.Source as IDisposable)?.Dispose();
                shot.Source = Snapshot(body);
                stage.UpdateLayout();
                // Two batches: the picture must be drawn under the window, not just sent.
                for (var i = 0; i < 2; i++) await vPanel.Compositor.RequestCommitAsync();
                // Posted, not called here: the commit can complete inside a render pass (headless renders on this thread), and
                // closing a window renders synchronously, which the compositor refuses as reentrancy.
                Avalonia.Threading.Dispatcher.UIThread.Post(() => dialog.Close());
            };
            dialog.Closed += (_, _) => closing = ShrinkBack();

            Task ShrinkBack()
            {
                var home = card.IsEffectivelyVisible ? Drawn(card, layer) : null; // null: list reloaded or hidden meanwhile
                var back = home ?? new Rect(last.Center - new Point(from.Width / 2, from.Height / 2), from.Size);
                picture.IsVisible = true;
                panel.IsVisible = true;
                Fly(vPanel, last.TopLeft, back.TopLeft, new Vector3D(1, 1, 1), new Vector3D(back.Width / to.Width, back.Height / to.Height, 1), CloseTime, Accelerate);
                Fly(vPicture, last.TopLeft, back.TopLeft, grow, new Vector3D(back.Width / from.Width, back.Height / from.Height, 1), CloseTime, Accelerate);
                Fade(vPicture, [(0f, 0f), (0.55f, 0f), (1f, 1f)], CloseTime, Accelerate);
                Fade(vScrim, [(0f, (float)ScrimOpacity), (1f, 0f)], CloseTime, Accelerate);
                Fade(vPanel, home is not null ? [(0f, 1f), (1f, 1f)] : [(0f, 1f), (1f, 0f)], CloseTime, Accelerate);
                return Task.Delay(CloseTime);
            }

            var showing = dialog.ShowDialog<T?>(owner);
            await Task.WhenAny(drawn.Task, showing, Task.Delay(TimeSpan.FromSeconds(1)));
            // The frame callback comes before the first frame is rendered, and that render still holds the UI thread: wait until it is
            // committed too, else the flight's start is eaten.
            if (!showing.IsCompleted && body is not null && ElementComposition.GetElementVisual(body) is { } vBody)
                for (var i = 0; i < 2; i++) await vBody.Compositor.RequestCommitAsync();
            if (!showing.IsCompleted && body is not null) { shot.Source = Snapshot(body); stage.UpdateLayout(); }
            // A system frame (macOS) moved the client area below its title bar: the window goes up by that much so its card lands
            // on the panel.
            if (!showing.IsCompleted && CardOnLayer() is { } opened && (Math.Abs(opened.X - to.X) > 0.5 || Math.Abs(opened.Y - to.Y) > 0.5))
            {
                var scaling = dialog.RenderScaling;
                dialog.Position = new PixelPoint(dialog.Position.X - (int)Math.Round((opened.X - to.X) * scaling),
                    dialog.Position.Y - (int)Math.Round((opened.Y - to.Y) * scaling));
            }
            // The stand-in shows on the card first and is rendered once before the clock starts, so its first render does not eat the
            // flight's opening frames.
            Place(vPanel, from.TopLeft, new Vector3D(from.Width / to.Width, from.Height / to.Height, 1));
            Place(vPicture, from.TopLeft, new Vector3D(1, 1, 1));
            stage.Opacity = 1;
            for (var i = 0; i < 2; i++) await vPanel.Compositor.RequestCommitAsync();
            Fly(vPanel, from.TopLeft, to.TopLeft, new Vector3D(from.Width / to.Width, from.Height / to.Height, 1), new Vector3D(1, 1, 1), OpenTime, Decelerate);
            Fly(vPicture, from.TopLeft, to.TopLeft, new Vector3D(1, 1, 1), grow, OpenTime, Decelerate);
            Fade(vPicture, [(0f, 1f), ((float)CardFade, 0f), (1f, 0f)], OpenTime, Linear);
            Fade(vScrim, [(0f, 0f), (1f, (float)ScrimOpacity)], OpenTime, Decelerate);
            if (vCard is not null) Press(vCard, card.Bounds.Size, PressScale, 1, ReleaseTime, Decelerate);
            var landed = Task.Delay(OpenTime);
            _ = Reveal();
            async Task Reveal()
            {
                await landed;
                if (body is not null) body.Opacity = 1;
                picture.IsVisible = false;
                // The panel stays under the window for the way back; once the window is dragged away it would show as a second,
                // frozen copy of the dialog (owner 12-15), so it goes until the close puts it where the window is then.
                dialog.PositionChanged += (_, _) => { if (!held) panel.IsVisible = false; };
            }

            var result = await showing;
            if (body is not null) body.Opacity = 1; // closed before it was revealed
            await (closing ?? ShrinkBack());
            return result;
        }
        finally
        {
            layer.Children.Remove(stage);
            (picture.Source as IDisposable)?.Dispose();
            ((panel.Child as Image)?.Source as IDisposable)?.Dispose();
        }
    }

    internal static Rect Target(Size owner, Size content) =>
        new((owner.Width - content.Width) / 2, (owner.Height - content.Height) / 2, content.Width, content.Height);

    /// <summary>Content rectangle of the window in the owner's client space (centred, kept inside the screen) and the window position
    /// (pixels) that puts it there.</summary>
    internal static (Rect Content, PixelPoint Position) Place(Window owner, Size content, double shadow)
    {
        var scaling = owner.RenderScaling;
        var topLeft = owner.PointToScreen(Target(owner.ClientSize, content).TopLeft);
        if (owner.Screens.ScreenFromWindow(owner)?.WorkingArea is { } area)
        {
            int w = (int)Math.Ceiling(content.Width * scaling), h = (int)Math.Ceiling(content.Height * scaling);
            topLeft = new PixelPoint(Math.Clamp(topLeft.X, area.X, Math.Max(area.X, area.Right - w)), Math.Clamp(topLeft.Y, area.Y, Math.Max(area.Y, area.Bottom - h)));
        }

        var margin = (int)Math.Round(shadow * scaling);
        return (new Rect(owner.PointToClient(topLeft), content), new PixelPoint(topLeft.X - margin, topLeft.Y - margin));
    }

    private static Rect? Drawn(Control card, Visual layer, double press = 1)
    {
        if (card.Bounds.Width <= 0 || card.Bounds.Height <= 0 || card.TransformToVisual(layer) is not { } m) return null;
        var r = new Rect(card.Bounds.Size).TransformToAABB(m);
        if (press != 1) r = r.CenterRect(new Rect(r.Size * press));
        // The loupe's composition scale is not in TransformToVisual: scale about the host's origin on the layer.
        if (card.FindAncestorOfType<CardDock.Card>() is not { } host || host.TranslatePoint(host.Origin, layer) is not { } o) return r;
        return new Rect(o + ((r.TopLeft - o) * host.Scale), r.Size * host.Scale);
    }

    /// <summary>
    /// Picture of a control at the screen's pixel size, cut to its opaque extent. RenderTargetBitmap draws a visual at its offset in
    /// its parent and comes out larger than the bitmap's DPI says, by a factor not reliably known. So the factor is measured first
    /// (the control drawn at a known shrink gives the pixels per DIP), then it is drawn scaled to exactly the screen's pixels.
    /// An invisible control (the window body before it is revealed) is drawn as shown.
    /// </summary>
    private static Bitmap Snapshot(Control control)
    {
        var scaling = TopLevel.GetTopLevel(control)?.RenderScaling ?? 1;
        var size = control.Bounds.Size;
        var transform = control.RenderTransform;
        var origin = control.RenderTransformOrigin;
        var opacity = control.Opacity;
        int width = Math.Max(1, (int)Math.Ceiling(size.Width * scaling)), height = Math.Max(1, (int)Math.Ceiling(size.Height * scaling));
        Transform At(double scale) => new TransformGroup { Children = { new ScaleTransform(scale, scale), new TranslateTransform(-control.Bounds.X, -control.Bounds.Y) } };
        control.RenderTransformOrigin = RelativePoint.TopLeft;
        control.Opacity = 1;
        try
        {
            const double probe = 0.2;
            double factor = 0;
            using (var canvas = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96, 96)))
            {
                control.RenderTransform = At(probe);
                canvas.Render(control);
                var drawn = Opaque(canvas);
                if (drawn.Width > 0 && drawn.Height > 0 && drawn.Right < width && drawn.Bottom < height)
                    factor = Math.Max(drawn.Right / (size.Width * probe), drawn.Bottom / (size.Height * probe));
            }
            // 2. Drawn at the screen's pixel size. The opaque part may sit inside transparent margins (measured from the canvas
            // origin, the factor is then a little high, never low); the canvas leaves room and the picture is cut to what was drawn.
            var scale = factor > 0 ? scaling / factor : 1 / Math.Max(1, scaling);
            for (var attempt = 0; attempt < 3; attempt++, scale *= 0.6)
            {
                var room = new PixelSize((int)Math.Ceiling(width * 1.25), (int)Math.Ceiling(height * 1.25));
                using var canvas = new RenderTargetBitmap(room, new Vector(96, 96));
                control.RenderTransform = At(scale);
                canvas.Render(control);
                var extent = Opaque(canvas);
                if (extent.Width <= 0 || extent.Height <= 0) break;
                if (extent.Right >= room.Width || extent.Bottom >= room.Height) continue;
                Vela.Application.Diagnostics.AppLog.Info("cardmorph", $"snapshot {control.GetType().Name} {size.Width:0}x{size.Height:0} DIP at {scaling:0.##}: "
                    + $"drawn {factor:0.###} px/DIP, scale {scale:0.###}, picture {extent.Width}x{extent.Height} px");
                var picture = Cut(canvas, extent);
                DumpForTest(picture, control);
                return picture;
            }
            Vela.Application.Diagnostics.AppLog.Warning("cardmorph", $"snapshot {control.GetType().Name}: not drawn within the canvas (factor {factor:0.###}); plain picture");
            control.RenderTransform = At(1);
            var plain = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96 * scaling, 96 * scaling));
            plain.Render(control);
            return plain;
        }
        finally
        {
            control.RenderTransform = transform;
            control.RenderTransformOrigin = origin;
            control.Opacity = opacity;
        }
    }

    /// <summary>Test hook (VELA_TEST_CARDMORPH_DUMP=folder): every picture the flight uses is saved there.</summary>
    private static void DumpForTest(Bitmap picture, Control control)
    {
        if (Environment.GetEnvironmentVariable("VELA_TEST_CARDMORPH_DUMP") is not { Length: > 0 } folder) return;
        try
        {
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, DateTime.Now.ToString("HHmmss-fff", System.Globalization.CultureInfo.InvariantCulture) + "-" + control.GetType().Name + ".png");
            picture.Save(path);
            Vela.Application.Diagnostics.AppLog.Warning("test-hook", "test hook active: VELA_TEST_CARDMORPH_DUMP saved " + path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private const byte OpaqueAlpha = 200;

    private static PixelRect Opaque(RenderTargetBitmap canvas)
    {
        int w = canvas.PixelSize.Width, h = canvas.PixelSize.Height;
        var pixels = new byte[w * h * 4];
        var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try { canvas.CopyPixels(new PixelRect(0, 0, w, h), handle.AddrOfPinnedObject(), pixels.Length, w * 4); }
        finally { handle.Free(); }
        int left = w, top = h, right = -1, bottom = -1;
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
                if (pixels[(((y * w) + x) * 4) + 3] >= OpaqueAlpha)
                {
                    if (x < left) left = x;
                    if (x > right) right = x;
                    if (y < top) top = y;
                    if (y > bottom) bottom = y;
                }
        return right < 0 ? default : new PixelRect(left, top, right - left + 1, bottom - top + 1);
    }

    private static Bitmap Cut(RenderTargetBitmap canvas, PixelRect rect)
    {
        var stride = rect.Width * 4;
        var buffer = Marshal.AllocHGlobal(stride * rect.Height);
        try
        {
            canvas.CopyPixels(rect, buffer, stride * rect.Height, stride);
            return new Bitmap(canvas.Format ?? Avalonia.Platform.PixelFormat.Bgra8888, canvas.AlphaFormat ?? Avalonia.Platform.AlphaFormat.Premul,
                buffer, rect.Size, canvas.Dpi, stride);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static void Press(CompositionVisual visual, Size size, double from, double to, TimeSpan time, Easing easing)
    {
        visual.CenterPoint = new Vector3D(size.Width / 2, size.Height / 2, 0);
        var scale = visual.Compositor.CreateVector3DKeyFrameAnimation();
        scale.Target = "Scale";
        scale.Duration = time;
        scale.InsertKeyFrame(0f, new Vector3D(from, from, 1));
        scale.InsertKeyFrame(1f, new Vector3D(to, to, 1), easing);
        visual.StartAnimation("Scale", scale);
    }

    private static void Place(CompositionVisual visual, Point at, Vector3D scale)
    {
        visual.CenterPoint = default;
        visual.Offset = new Vector3D(at.X, at.Y, 0);
        visual.Scale = scale;
    }

    private static void Fly(CompositionVisual visual, Point from, Point to, Vector3D scaleFrom, Vector3D scaleTo, TimeSpan time, Easing easing)
    {
        var compositor = visual.Compositor;
        visual.CenterPoint = default;
        var offset = compositor.CreateVector3DKeyFrameAnimation();
        offset.Target = "Offset";
        offset.Duration = time;
        offset.InsertKeyFrame(0f, new Vector3D(from.X, from.Y, 0));
        offset.InsertKeyFrame(1f, new Vector3D(to.X, to.Y, 0), easing);
        visual.StartAnimation("Offset", offset);
        var scale = compositor.CreateVector3DKeyFrameAnimation();
        scale.Target = "Scale";
        scale.Duration = time;
        scale.InsertKeyFrame(0f, scaleFrom);
        scale.InsertKeyFrame(1f, scaleTo, easing);
        visual.StartAnimation("Scale", scale);
    }

    private static void Fade(CompositionVisual visual, (float At, float Value)[] keys, TimeSpan time, Easing easing)
    {
        var opacity = visual.Compositor.CreateScalarKeyFrameAnimation();
        opacity.Target = "Opacity";
        opacity.Duration = time;
        foreach (var (key, value) in keys) opacity.InsertKeyFrame(key, value, easing);
        visual.StartAnimation("Opacity", opacity);
    }

    private static void NoSystemAnimation(Window window)
    {
        if (!OperatingSystem.IsWindows() || window.TryGetPlatformHandle() is not { } handle) return;
        var on = 1;
        _ = DwmSetWindowAttribute(handle.Handle, DwmwaTransitionsForceDisabled, ref on, sizeof(int));
    }

    private const int DwmwaTransitionsForceDisabled = 3;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
