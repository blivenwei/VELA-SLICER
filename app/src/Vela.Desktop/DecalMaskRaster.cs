using Vela.Application.Decals;
using SkiaSharp;

namespace Vela.Desktop;

/// <summary>What to lay out and rasterise. <see cref="Target"/>: the engine's graphic bounds (x0, y0, x1, y1) the path's
/// bounding box is mapped onto (an existing decal with the same text); otherwise the box is centred on the graphic origin
/// and scaled by <see cref="Ratio"/> (engine box / Skia box from the last match, 1 for a new decal).</summary>
internal sealed record DecalMaskInput(string FontPath, int Collection, string Text, double Size, int CharGap, int LineGap, double Boldness, double Skew,
    string AlignH, double Edge, (double X0, double Y0, double X1, double Y1)? Target, double RatioX, double RatioY);

/// <summary>A rasterised mask: Width x Height bytes (row 0 at Y1), covering the graphic rectangle [X0, X1] x [Y0, Y1] (mm).
/// SkiaWidth / SkiaHeight: the laid out path's bounding box before scaling (for the ratio).</summary>
internal sealed record DecalMask(DecalMaskInput Input, byte[] Pixels, int Width, int Height, double X0, double Y0, double X1, double Y1, double SkiaWidth, double SkiaHeight);

/// <summary>The projected mask of the text and shapes tool (prototype): text laid out with SkiaSharp and rasterised to 8-bit coverage.
/// Rasterising runs on the thread pool; a newer request cancels the older one, so only the latest input reaches the view.</summary>
internal sealed class DecalMaskRaster
{
    /// <summary>Texture limit (texels, longer side).</summary>
    internal const int MaxSide = 2048;
    private const int Pad = 2;
    private CancellationTokenSource? running;
    private DecalMaskInput? requested;

    /// <summary>Starts rasterising <paramref name="input"/> unless it is the one already requested; <paramref name="done"/>
    /// runs on the UI thread for the latest request only (null: no mask, e.g. the font is not here).</summary>
    public void Request(DecalMaskInput? input, Action<DecalMask?> done)
    {
        if (input == requested) return;
        requested = input;
        delivered = false;
        running?.Cancel();
        running = null;
        if (input is null) { done(null); return; }
        var cts = running = new CancellationTokenSource();
        _ = Task.Run(() =>
        {
            DecalMask? mask = null;
            try { mask = (Rasterizer ?? Rasterize)(input, cts.Token); }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) when (ex is not OutOfMemoryException) { Vela.Application.Diagnostics.AppLog.Warning("decal", "decal preview mask failed: " + ex.Message); }
            Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (!cts.IsCancellationRequested && ReferenceEquals(running, cts)) { delivered = true; done(mask); } });
        }, cts.Token);
    }

    /// <summary>Forgets the last request (the tool closed): the next request always runs.</summary>
    public void Reset() { running?.Cancel(); running = null; requested = null; delivered = false; }

    private bool delivered;
    /// <summary>The raster of <paramref name="input"/> was asked for last and its answer has been handed out (the window asks again
    /// otherwise).</summary>
    public bool Delivered(DecalMaskInput input) => delivered && input == requested;

    /// <summary>Replaces <see cref="Rasterize"/> (tests: hold a raster to order it against the engine outline).</summary>
    internal Func<DecalMaskInput, CancellationToken, DecalMask?>? Rasterizer { get; set; }

    internal static DecalMask? Rasterize(DecalMaskInput input, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(input.Text) || !File.Exists(input.FontPath) || !(input.Size > 0)) return null;
        using var typeface = SKTypeface.FromFile(input.FontPath, Math.Max(0, input.Collection));
        if (typeface is null) return null;
        using var font = new SKFont(typeface, (float)input.Size) { Subpixel = true, LinearMetrics = true };
        // Font units to mm as the engine (Orca FontProp: size_in_mm per unit per em).
        var unit = input.Size / Math.Max(1, typeface.UnitsPerEm);
        var lineHeight = font.Spacing + input.LineGap * unit;
        using var path = new SKPath();
        var lines = input.Text.Replace("\r\n", "\n").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var glyphs = font.GetGlyphs(lines[i]);
            var widths = font.GetGlyphWidths(glyphs);
            using var line = new SKPath();
            double x = 0;
            for (var j = 0; j < glyphs.Length; j++)
            {
                using var glyph = font.GetGlyphPath(glyphs[j]);
                if (glyph is not null) line.AddPath(glyph, (float)x, 0);
                x += widths[j] + (j + 1 < glyphs.Length ? input.CharGap * unit : 0);
            }
            var shift = input.AlignH switch { "left" => 0, "right" => -x, _ => -x / 2 };
            path.AddPath(line, (float)shift, (float)(i * lineHeight));
        }
        // Skew as Orca's emboss (x += skew·y, y up; Skia's y runs down).
        if (input.Skew != 0) path.Transform(SKMatrix.CreateSkew((float)-input.Skew, 0));
        var box = path.TightBounds;
        if (box.Width <= 0 || box.Height <= 0) return null;
        var stroke = input.Boldness > 0 ? (float)(2 * input.Boldness * unit) : 0f;
        box.Inflate(stroke / 2, stroke / 2);
        double cx = box.MidX, cy = box.MidY, bw = box.Width, bh = box.Height;
        double sx, sy, tx0, ty0, tx1, ty1;
        if (input.Target is { } t && t.X1 > t.X0 && t.Y1 > t.Y0) { sx = (t.X1 - t.X0) / bw; sy = (t.Y1 - t.Y0) / bh; (tx0, ty0, tx1, ty1) = t; }
        else { sx = input.RatioX; sy = input.RatioY; tx0 = -bw * sx / 2; tx1 = -tx0; ty0 = -bh * sy / 2; ty1 = -ty0; }
        var texel = DecalProxyMath.MaskTexel(input.Edge, Math.Max(tx1 - tx0, ty1 - ty0), MaxSide - 2 * Pad - 4);
        var width = (int)Math.Ceiling((tx1 - tx0) / texel) + 2 * Pad;
        width = (width + 3) / 4 * 4;
        var height = (int)Math.Ceiling((ty1 - ty0) / texel) + 2 * Pad;
        double x0 = tx0 - Pad * texel, y1 = ty1 + Pad * texel, x1 = x0 + width * texel, y0 = y1 - height * texel;
        ct.ThrowIfCancellationRequested();
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Alpha8, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.Transparent);
            // Skia point (x, y) → graphic (sx·(x − cx) + mid, −sy·(y − cy) + mid) → texel ((gx − x0) / t, (y1 − gy) / t).
            double mx = (tx0 + tx1) / 2, my = (ty0 + ty1) / 2;
            var matrix = new SKMatrix((float)(sx / texel), 0, (float)((mx - x0 - sx * cx) / texel), 0, (float)(sy / texel), (float)((y1 - my - sy * cy) / texel), 0, 0, 1);
            canvas.SetMatrix(matrix);
            using var paint = new SKPaint { Color = SKColors.White, IsAntialias = true, Style = stroke > 0 ? SKPaintStyle.StrokeAndFill : SKPaintStyle.Fill, StrokeWidth = stroke };
            canvas.DrawPath(path, paint);
        }
        ct.ThrowIfCancellationRequested();
        var pixels = new byte[width * height];
        var source = bitmap.GetPixelSpan();
        var rowBytes = bitmap.RowBytes;
        for (var r = 0; r < height; r++) source.Slice(r * rowBytes, width).CopyTo(pixels.AsSpan(r * width, width));
        return new(input, pixels, width, height, x0, y0, x1, y1, bw, bh);
    }
}
