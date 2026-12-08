using System.Numerics;
using System.Runtime.InteropServices;
using Avalonia.Platform;
using Vela.Rendering;
using SkiaSharp;

namespace Vela.Desktop;

internal sealed class PlateControlAtlas : IDisposable
{
    private const int Columns = 4, CellWidth = 384, CellHeight = 128, Padding = 4, IconSize = 96;
    private readonly List<(string Value, bool Icon, bool Flag)> items = [];
    private readonly Dictionary<(string, bool, bool), int> handles = [];
    private readonly SKTypeface regular = LoadTypeface(false);
    private readonly SKTypeface bold = LoadTypeface(true);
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
                using var font = new SKFont(item.Flag ? bold : regular, 96);
                using var paint = new SKPaint { Color = new SKColor(0xF5, 0x82, 0x20), IsAntialias = true };
                font.MeasureText(item.Value, out var measured);
                var scale = Math.Min(1f, Math.Min((CellWidth - 2f * Padding) / Math.Max(1f, measured.Width),
                    (CellHeight - 2f * Padding) / Math.Max(1f, measured.Height)));
                font.Size *= scale;
                font.MeasureText(item.Value, out measured);
                var textWidth = Math.Max(1f, measured.Width);
                var textHeight = Math.Max(1f, measured.Height);
                bounds = new(x, y, x + textWidth, y + textHeight);
                canvas.DrawText(item.Value, x - measured.Left, y - measured.Top, font, paint);
            }
            regions.Add((new Vector4(bounds.Left / width, bounds.Top / height, bounds.Right / width, bounds.Bottom / height), bounds.Width / bounds.Height));
        }
        canvas.Flush();
        var bytes = new byte[checked(width * height * 4)];
        if (bitmap.RowBytes != width * 4) throw new InvalidDataException("Unexpected plate atlas stride.");
        Marshal.Copy(bitmap.GetPixels(), bytes, 0, bytes.Length);
        return (new BedTexture(bytes, width, height), regions.AsReadOnly());
    }

    private static Uri AssetUri(string asset) => asset.StartsWith("avares://", StringComparison.Ordinal)
        ? new Uri(asset) : new Uri("avares://Vela.Desktop/Assets/Images/" + asset);

    private static SKTypeface LoadTypeface(bool bold)
    {
        using var stream = AssetLoader.Open(new Uri("avares://Vela.Desktop/Assets/Fonts/HarmonyOS_Sans_SC_" + (bold ? "Bold" : "Regular") + ".ttf"));
        return SKTypeface.FromStream(stream) ?? SKTypeface.FromFamilyName("Microsoft YaHei", bold ? SKFontStyle.Bold : SKFontStyle.Normal);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        regular.Dispose();
        bold.Dispose();
    }
}
