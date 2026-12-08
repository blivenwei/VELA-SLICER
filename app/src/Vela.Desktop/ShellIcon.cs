using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Svg.Skia;

namespace Vela.Desktop;

/// <summary>An icon from Assets/Images; each (icon, CSS) is parsed once per process and its picture shared (read-only, kept for the
/// app's life). UI thread only.</summary>
public sealed class ShellIcon : Image
{
    private const string Root = "avares://Vela.Desktop/Assets/Images/";
    private static readonly Uri BaseUri = new("avares://Vela.Desktop/");
    private static readonly Dictionary<(string Path, string? Css), SvgImage?> Pictures = [];
    private string? css;

    public ShellIcon(string name, double size, string? css)
    {
        IconPath = Root + name + ".svg";
        Width = size; Height = size; VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center;
        this.css = css;
        Source = Picture(IconPath, css);
    }

    /// <summary>Drawn as the original's grey "disabled" toolbar sprite while its button is unavailable (every non-transparent pixel
    /// becomes (200, 200, 200) with its alpha).</summary>
    public bool GreyWhenDisabled
    {
        get => greyWhenDisabled;
        set { if (greyWhenDisabled == value) return; greyWhenDisabled = value; UpdateSource(); }
    }
    private bool greyWhenDisabled;

    public bool ShowsDisabled => greyWhenDisabled && !IsEffectivelyEnabled;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        // a new size while grey takes the sprite of that size (ModelTool sets 36 after the icon was made)
        if (greyWhenDisabled && (change.Property == IsEffectivelyEnabledProperty || change.Property == WidthProperty || change.Property == HeightProperty)) UpdateSource();
    }

    private void UpdateSource() => Source = ShowsDisabled && Grey(IconPath, css, Width, Height) is { } grey ? grey
        : ThemePalette.Dark && DarkSprite(IconPath, css, Width, Height) is { } dark ? dark : Picture(IconPath, css);

    // Bambu swaps toolbar icons for _dark.svg twins; here the dark strokes of a line icon are lightened in a sprite
    // (ThemePalette.DarkOf), so every icon follows the theme without a second file.
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ThemePalette.Changed += UpdateSource;
        if (ThemePalette.Dark || Source is Bitmap) UpdateSource();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ThemePalette.Changed -= UpdateSource;
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>The icon at twice its size with dark pixels (lightness under one half) recoloured by ThemePalette.DarkOf. Kept per
    /// (icon, CSS, size).</summary>
    private static Bitmap? DarkSprite(string path, string? css, double width, double height)
    {
        int w = 2 * (int)Math.Ceiling(double.IsFinite(width) ? width : 18), h = 2 * (int)Math.Ceiling(double.IsFinite(height) ? height : 18);
        if (Darks.TryGetValue((path, css, w, h), out var cached)) return cached;
        var result = Raster(path, css, w, h, pixels =>
        {
            for (var i = 0; i < pixels.Length; i += 4)
            {
                int a = pixels[i + 3];
                if (a == 0) continue;
                int b = pixels[i] * 255 / a, g = pixels[i + 1] * 255 / a, r = pixels[i + 2] * 255 / a;
                if (Math.Max(r, Math.Max(g, b)) + Math.Min(r, Math.Min(g, b)) >= 255) continue;
                var d = ThemePalette.DarkOf(0xFF000000u | (uint)r << 16 | (uint)g << 8 | (uint)b);
                pixels[i] = (byte)((d & 255) * a / 255); pixels[i + 1] = (byte)((d >> 8 & 255) * a / 255); pixels[i + 2] = (byte)((d >> 16 & 255) * a / 255);
            }
        });
        Darks[(path, css, w, h)] = result;
        return result;
    }
    private static readonly Dictionary<(string Path, string? Css, int W, int H), Bitmap?> Darks = [];

    private static readonly Dictionary<(string Path, string? Css, int W, int H), Bitmap?> Greys = [];
    /// <summary>The icon rasterised once at 96 dpi (a 192 dpi bitmap was drawn at twice the size) with every alpha pixel made premultiplied
    /// (200, 200, 200); kept per (icon, CSS, size). The Skia surface is disposed, the bitmap kept.</summary>
    private static Bitmap? Grey(string path, string? css, double width, double height)
    {
        int w = (int)Math.Ceiling((double.IsFinite(width) ? width : 18)), h = (int)Math.Ceiling((double.IsFinite(height) ? height : 18));
        if (Greys.TryGetValue((path, css, w, h), out var cached)) return cached;
        var result = Raster(path, css, w, h, pixels =>
        {
            for (var i = 0; i < pixels.Length; i += 4)
            {
                var a = pixels[i + 3];
                var g = (byte)(200 * a / 255);
                pixels[i] = pixels[i + 1] = pixels[i + 2] = a == 0 ? (byte)0 : g;
            }
        });
        Greys[(path, css, w, h)] = result;
        return result;
    }

    private static Bitmap? Raster(string path, string? css, int w, int h, Action<byte[]> recolour)
    {
        Bitmap? result = null;
        if (Picture(path, css) is { } image)
        {
            try
            {
                // the SVG's picture rasterised by Skia itself (an Avalonia RenderTargetBitmap drew it at another scale on the GPU backend)
                if (image.Source?.Picture is not { } picture) throw new InvalidOperationException("no picture");
                var pixels = new byte[w * h * 4];
                var info = new SkiaSharp.SKImageInfo(w, h, SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Premul);
                using (var surface = SkiaSharp.SKSurface.Create(info) ?? throw new InvalidOperationException("no raster surface"))
                {
                    var canvas = surface.Canvas;
                    canvas.Clear(SkiaSharp.SKColors.Transparent);
                    var cull = picture.CullRect;
                    if (cull.Width > 0 && cull.Height > 0) canvas.Scale(w / cull.Width, h / cull.Height);
                    canvas.Translate(-cull.Left, -cull.Top);
                    canvas.DrawPicture(picture);
                    canvas.Flush();
                    var handle = System.Runtime.InteropServices.GCHandle.Alloc(pixels, System.Runtime.InteropServices.GCHandleType.Pinned);
                    try { surface.ReadPixels(info, handle.AddrOfPinnedObject(), w * 4, 0, 0); }
                    finally { handle.Free(); }
                }
                recolour(pixels);
                var bitmap = new WriteableBitmap(new PixelSize(w, h), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
                using (var locked = bitmap.Lock())
                    for (var y = 0; y < h; y++)
                        System.Runtime.InteropServices.Marshal.Copy(pixels, y * w * 4, locked.Address + y * locked.RowBytes, w * 4);
                result = bitmap;
            }
            catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or ArgumentException)
            {
                Vela.Application.Diagnostics.AppLog.Warning("icon", "icon sprite " + path + " not made: " + ex.Message);
            }
        }
        return result;
    }

    public string IconPath { get; }

    public string? Css
    {
        get => css;
        set { if (css == value) return; css = value; UpdateSource(); }
    }

    private static SvgImage? Picture(string path, string? css)
    {
        if (Pictures.TryGetValue((path, css), out var cached)) return cached;
        SvgImage? image = null;
        try
        {
            var source = SvgSource.Load(path, BaseUri, css is null ? null : new Svg.Model.SvgParameters(null, css));
            if (source is not null) image = new SvgImage { Source = source };
        }
        catch (Exception ex)
        {
            Vela.Application.Diagnostics.AppLog.Warning("icon", "icon " + path + " not loaded: " + ex.Message);
        }
        Pictures[(path, css)] = image;
        return image;
    }
}
