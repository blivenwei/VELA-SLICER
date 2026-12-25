using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using Avalonia.Platform;
using Vela.Rendering;
using SkiaSharp;
using SkiaSharp.HarfBuzz;

namespace Vela.Desktop;

internal sealed class PlateControlAtlas : IDisposable
{
    private const int Columns = 4, CellWidth = 384, CellHeight = 128, Padding = 4, IconSize = 96;
    /// <summary>The two weights of the bundled font, loaded once and kept. Skia's glyph cache holds on to every face it has drawn with: one loaded for each
    /// atlas stays in memory with its copy of the file, 8.5 MB each.</summary>
    private static readonly Lazy<SKTypeface> Regular = new(() => LoadTypeface(false)), Bold = new(() => LoadTypeface(true));
    private readonly List<(string Value, bool Icon, bool Flag)> items = [];
    private readonly Dictionary<(string, bool, bool), int> handles = [];
    /// <summary>One for each other font the names need.</summary>
    private readonly Dictionary<SKTypeface, SKShaper> shapers = [];
    private bool disposed;

    public int AddIcon(string asset, bool enabled) => Add(asset, true, enabled);
    public int AddText(string text, bool bold = false) => Add(text, false, bold);

    private int Add(string value, bool icon, bool flag)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(value);
        var key = (value, icon, flag);
        if (handles.TryGetValue(key, out var found)) return found;
        var handle = items.Count;
        items.Add((value, icon, flag));
        handles.Add(key, handle);
        return handle;
    }

    public (BedTexture Texture, IReadOnlyList<(Vector4 Uv, float Aspect)> Regions) Build()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var width = Columns * CellWidth;
        var height = Math.Max(1, (items.Count + Columns - 1) / Columns) * CellHeight;
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Transparent);
        var regions = new List<(Vector4 Uv, float Aspect)>(items.Count);
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var x = i % Columns * CellWidth + Padding;
            var y = i / Columns * CellHeight + Padding;
            SKRect bounds;
            if (item.Icon)
            {
                bounds = new(x, y, x + IconSize, y + IconSize);
                using var stream = AssetLoader.Open(AssetUri(item.Value));
                using var svg = new global::Svg.Skia.SKSvg();
                var picture = svg.Load(stream) ?? throw new InvalidDataException("Invalid plate icon: " + item.Value);
                var source = picture.CullRect;
                if (source.Width <= 0 || source.Height <= 0) throw new InvalidDataException("Empty plate icon: " + item.Value);
                canvas.Save();
                canvas.ClipRect(bounds);
                using var opacity = new SKPaint { Color = SKColors.White.WithAlpha(item.Flag ? (byte)255 : (byte)80) };
                canvas.SaveLayer(opacity);
                var scale = IconSize / Math.Max(source.Width, source.Height);
                canvas.Translate(x + (IconSize - source.Width * scale) / 2, y + (IconSize - source.Height * scale) / 2);
                canvas.Scale(scale);
                canvas.Translate(-source.Left, -source.Top);
                canvas.DrawPicture(picture);
                canvas.Restore();
                canvas.Restore();
            }
            else
            {
                var parts = Parts(item.Value, item.Flag);
                var measured = Draw(null, parts, 96, 0, 0);
                var scale = Math.Min(1f, Math.Min((CellWidth - 2f * Padding) / Math.Max(1f, measured.Width),
                    (CellHeight - 2f * Padding) / Math.Max(1f, measured.Height)));
                measured = Draw(null, parts, 96 * scale, 0, 0);
                var textWidth = Math.Max(1f, measured.Width);
                var textHeight = Math.Max(1f, measured.Height);
                bounds = new(x, y, x + textWidth, y + textHeight);
                Draw(canvas, parts, 96 * scale, x - measured.Left, y - measured.Top);
            }
            regions.Add((new Vector4(bounds.Left / width, bounds.Top / height, bounds.Right / width, bounds.Bottom / height), bounds.Width / bounds.Height));
        }
        canvas.Flush();
        var bytes = new byte[checked(width * height * 4)];
        if (bitmap.RowBytes != width * 4) throw new InvalidDataException("Unexpected plate atlas stride.");
        Marshal.Copy(bitmap.GetPixels(), bytes, 0, bytes.Length);
        return (new BedTexture(bytes, width, height), regions.AsReadOnly());
    }

    /// <summary>The text in parts of one font each. A letter with its marks is in Noto Sans SC when that has all of it, else in the font the interface
    /// draws it in (Korean, Thai, some letters of Polish and other languages, emoji); a space stays with the letters before it.</summary>
    private List<(string Text, SKTypeface Face)> Parts(string text, bool heavy)
    {
        var own = (heavy ? Bold : Regular).Value;
        var parts = new List<(string Text, SKTypeface Face)>();
        for (var letters = StringInfo.GetTextElementEnumerator(text); letters.MoveNext();)
        {
            var letter = letters.GetTextElement();
            var lacking = letter.EnumerateRunes().Where(character => !own.ContainsGlyph(character.Value)).Select(character => character.Value).FirstOrDefault(-1);
            var face = lacking < 0 ? own : SymbolFontFallback.FaceFor(lacking, heavy) ?? own;
            if (face != own && !shapers.ContainsKey(face)) shapers.Add(face, new SKShaper(face));
            if (parts.Count > 0 && (letter == " " || face == parts[^1].Face)) parts[^1] = (parts[^1].Text + letter, parts[^1].Face);
            else parts.Add((letter, face));
        }
        return parts;
    }

    /// <summary>Draws the parts one after the other from a point on the base line, or only measures them (no canvas). Returns the bounds of the ink of
    /// them all. A part in another font is shaped, as the interface's own text is: without it Thai tone marks are drawn onto the vowels.</summary>
    private SKRect Draw(SKCanvas? canvas, List<(string Text, SKTypeface Face)> parts, float size, float x, float y)
    {
        using var paint = new SKPaint { Color = new SKColor(0xF5, 0x82, 0x20), IsAntialias = true };
        var ink = SKRect.Empty;
        foreach (var (text, face) in parts)
        {
            using var font = new SKFont(face, size);
            if (!shapers.TryGetValue(face, out var shaper))
            {
                canvas?.DrawText(text, x, y, font, paint);
                var width = font.MeasureText(text, out var bounds);
                Add(bounds, x, y);
                x += width;
                continue;
            }
            canvas?.DrawShapedText(shaper, text, x, y, SKTextAlign.Left, font, paint);
            var shaped = shaper.Shape(text, x, y, font);
            font.GetGlyphWidths(Array.ConvertAll(shaped.Codepoints, glyph => (ushort)glyph), out var glyphs);
            for (var i = 0; i < glyphs.Length; i++) Add(glyphs[i], shaped.Points[i].X, shaped.Points[i].Y);
            x += shaped.Width;
        }
        return ink;

        void Add(SKRect bounds, float left, float top)
        {
            if (bounds.IsEmpty) return;
            bounds.Offset(left, top);
            ink = ink.IsEmpty ? bounds : SKRect.Union(ink, bounds);
        }
    }

    private static Uri AssetUri(string asset) => asset.StartsWith("avares://", StringComparison.Ordinal)
        ? new Uri(asset) : new Uri("avares://Vela.Desktop/Assets/Images/" + asset);

    private static SKTypeface LoadTypeface(bool bold)
    {
        using var stream = AssetLoader.Open(new Uri("avares://Vela.Desktop/Assets/Fonts/NotoSansSC-" + (bold ? "Bold" : "Regular") + ".otf"));
        return SKTypeface.FromStream(stream) ?? SKTypeface.FromFamilyName("Microsoft YaHei", bold ? SKFontStyle.Bold : SKFontStyle.Normal);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        foreach (var shaper in shapers.Values) shaper.Dispose();
    }
}
