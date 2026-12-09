using Avalonia.Media.Imaging;
using SkiaSharp;

namespace Vela.Desktop;

/// <summary>
/// The font list's previews after Bambu Studio 2.9.2.62 (CreateFontNameImageJob.cpp 23–126, GLGizmoText.cpp draw_font_preview
/// 4393–4466): the first line of the panel's text (else "AaBbCc123"; a font without those glyphs shows "AaBbCc123") drawn in the
/// row's font, scaled to the row height, light grey (Bambu: alpha / 5 of the text colour). Drawn on the thread pool, only for rows that
/// are shown, at most <see cref="MaxRunning"/> at once (Bambu: 10 open font files); the last <see cref="CacheSize"/> results are kept.
/// </summary>
internal static class TextFontPreview
{
    internal const string DefaultText = "AaBbCc123";
    private const int MaxRunning = 4;
    private const int CacheSize = 256;
    private static readonly SemaphoreSlim Running = new(MaxRunning);
    private static readonly object Gate = new();
    private static readonly Dictionary<string, Bitmap?> Cache = [];
    private static readonly LinkedList<string> Order = [];

    /// <summary>The cached preview, if drawn already.</summary>
    public static bool TryGet(string path, int index, string text, int height, uint argb, out Bitmap? bitmap)
    {
        lock (Gate) return Cache.TryGetValue(Key(path, index, text, height, argb), out bitmap);
    }

    /// <summary>Draws the preview off the UI thread; <paramref name="done"/> runs on the UI thread unless <paramref name="ct"/> was
    /// cancelled (the row scrolled away).</summary>
    public static void Request(string path, int index, string text, int height, uint argb, CancellationToken ct, Action<Bitmap?> done)
    {
        var key = Key(path, index, text, height, argb);
        lock (Gate) if (Cache.TryGetValue(key, out var hit)) { done(hit); return; }
        _ = Task.Run(async () =>
        {
            await Running.WaitAsync(ct);
            Bitmap? bitmap;
            try { ct.ThrowIfCancellationRequested(); bitmap = Draw(path, index, text, height, argb); }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) when (ex is not OutOfMemoryException) { bitmap = null; Vela.Application.Diagnostics.AppLog.Warning("text-tool", "font preview failed: " + ex.Message); }
            finally { Running.Release(); }
            lock (Gate)
            {
                if (Cache.TryAdd(key, bitmap)) Order.AddLast(key);
                while (Order.Count > CacheSize) { Cache.Remove(Order.First!.Value); Order.RemoveFirst(); }
            }
            Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (!ct.IsCancellationRequested) done(bitmap); });
        }, CancellationToken.None);
    }

    /// <summary>The preview text of the panel's text: its first line, "AaBbCc123" when empty.</summary>
    public static string PreviewText(string? text)
    {
        var first = (text ?? "").Split('\n')[0].TrimEnd('\r');
        return first.Trim().Length == 0 ? DefaultText : first.Length > 40 ? first[..40] : first;
    }

    private static string Key(string path, int index, string text, int height, uint argb) => path + "|" + index + "|" + height + "|" + argb + "|" + text;

    /// <summary>The text as a path in the face, scaled so its ink is <paramref name="height"/> pixels high, filled with
    /// <paramref name="argb"/>. A face without the text's glyphs draws "AaBbCc123"; none at all gives null.</summary>
    internal static Bitmap? Draw(string path, int index, string text, int height, uint argb)
    {
        using var typeface = SKTypeface.FromFile(path, index);
        if (typeface is null) return null;
        using var font = new SKFont(typeface, 100);
        var path2 = Outline(font, text) ?? Outline(font, DefaultText);
        if (path2 is null) return null;
        using (path2)
        {
            var bounds = path2.TightBounds;
            if (bounds.Width < 1 || bounds.Height < 1) return null;
            var scale = height / bounds.Height;
            var width = Math.Min(2048, (int)Math.Ceiling(bounds.Width * scale) + 2);
            using var surface = SKSurface.Create(new SKImageInfo(width, height + 2, SKColorType.Bgra8888, SKAlphaType.Premul));
            if (surface is null) return null;
            var canvas = surface.Canvas;
            canvas.Clear(SKColors.Transparent);
            canvas.Translate(1, 1);
            canvas.Scale(scale);
            canvas.Translate(-bounds.Left, -bounds.Top);
            using var paint = new SKPaint { IsAntialias = true, Color = new SKColor(argb), Style = SKPaintStyle.Fill };
            canvas.DrawPath(path2, paint);
            using var image = surface.Snapshot();
            using var data = image.Encode(SKEncodedImageFormat.Png, 100);
            using var stream = data.AsStream();
            return new Bitmap(stream);
        }
    }

    /// <summary>Bambu's backup faces on Windows (CreateFontNameImageJob.cpp generate_backup_fonts 171–200): SimSun, MS Gothic,
    /// NanumGothic, Arial; they draw the characters the row's font lacks, as Bambu's text2shapes with backup fonts.</summary>
    private static readonly Lazy<SKTypeface?[]> Backups = new(() =>
    {
        var fonts = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
        return new[] { "simsun.ttc", "msgothic.ttc", "NanumGothic.ttf", "arial.ttf" }
            .Select(f => Path.Combine(fonts, f)).Where(File.Exists).Select(f => SKTypeface.FromFile(f)).Where(t => t is not null).ToArray();
    });

    /// <summary>The glyph outlines of <paramref name="text"/>, characters the face lacks taken from the backup faces; null when the face
    /// has none of its glyphs (Bambu: no shapes).</summary>
    private static SKPath? Outline(SKFont font, string text)
    {
        var glyphs = font.GetGlyphs(text);
        if (glyphs.Length == 0 || glyphs.All(g => g == 0)) return null;
        var result = new SKPath();
        float x = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            var s = rune.ToString();
            var use = font;
            SKFont? backup = null;
            if (font.GetGlyphs(s) is [0, ..])
                foreach (var face in Backups.Value)
                {
                    var candidate = new SKFont(face!, font.Size);
                    if (candidate.GetGlyphs(s) is [not 0, ..]) { backup = candidate; use = candidate; break; }
                    candidate.Dispose();
                }
            using (var part = use.GetTextPath(s, new SKPoint(x, 0))) result.AddPath(part);
            x += use.MeasureText(s);
            backup?.Dispose();
        }
        if (result.IsEmpty) { result.Dispose(); return null; }
        return result;
    }
}
