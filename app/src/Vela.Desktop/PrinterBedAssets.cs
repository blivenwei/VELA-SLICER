using System.Security.Cryptography;
using System.Text.Json;
using Vela.Rendering;
using SkiaSharp;

namespace Vela.Desktop;

/// <summary>The selected printer's bed model and texture as Lix finds them: the machine_model whose name is the preset's
/// printer_model names bed_model / bed_texture, under resources/profiles/&lt;vendor&gt;/ (the packaged resources are the only
/// vendor source). bed_custom_texture / bed_custom_model win when set; a model is kept only as an existing .stl, a texture only
/// as an existing .png / .svg. The machine preset's own bed_model / bed_texture keys are not read (fdm_U1.json names a
/// Snapmaker U1_bed.svg that does not exist; Lix reads the machine_model's).</summary>
internal static class PrinterBedAssets
{
    internal sealed record Paths(string? Model, string? Texture);
    private static readonly object Gate = new();
    private static readonly Dictionary<(string Root, string Model), (string? Model, string? Texture)> SystemAssets = [];
    private static readonly Dictionary<(string? Model, string? Texture, string? PrinterModel), BedStyle?> Styles = [];

    /// <param name="systemModel">False when the printable area is not the selected preset's (as Bed3D::detect_type): Lix then draws no
    /// system model, the texture stays.</param>
    public static Paths Resolve(string? resourceRoot, string? printerModel, string? customModel, string? customTexture, bool systemModel = true)
    {
        var (model, texture) = string.IsNullOrEmpty(resourceRoot) || string.IsNullOrEmpty(printerModel) ? default : SystemPaths(resourceRoot, printerModel);
        if (!systemModel) model = null;
        if (!string.IsNullOrEmpty(customModel)) model = customModel;
        if (!string.IsNullOrEmpty(customTexture)) texture = customTexture;
        if (model is not null && !(model.EndsWith(".stl", StringComparison.OrdinalIgnoreCase) && File.Exists(model))) model = null;
        if (texture is not null && !((texture.EndsWith(".svg", StringComparison.OrdinalIgnoreCase) || texture.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            && File.Exists(texture))) texture = null;
        return new(model, texture);
    }

    private static (string? Model, string? Texture) SystemPaths(string resourceRoot, string printerModel)
    {
        var root = Path.GetFullPath(resourceRoot);
        lock (Gate) if (SystemAssets.TryGetValue((root, printerModel), out var cached)) return cached;
        (string?, string?) found = default;
        var profiles = Path.Combine(root, "profiles");
        if (Directory.Exists(profiles))
        {
            var vendors = Directory.EnumerateFiles(profiles, "*.json").OrderBy(f => printerModel.StartsWith(Path.GetFileNameWithoutExtension(f) + " ", StringComparison.Ordinal) ? 0 : 1);
            foreach (var index in vendors)
                if (FromVendor(index, printerModel) is { } assets) { found = assets; break; }
        }
        lock (Gate) SystemAssets[(root, printerModel)] = found;
        return found;
    }

    private static (string?, string?)? FromVendor(string index, string printerModel)
    {
        try
        {
            using var vendor = JsonDocument.Parse(File.ReadAllBytes(index));
            if (!vendor.RootElement.TryGetProperty("machine_model_list", out var list) || list.ValueKind != JsonValueKind.Array) return null;
            var directory = Path.Combine(Path.GetDirectoryName(index)!, Path.GetFileNameWithoutExtension(index));
            foreach (var entry in list.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object || Text(entry, "name") != printerModel || Text(entry, "sub_path") is not { } subPath) continue;
                using var machine = JsonDocument.Parse(File.ReadAllBytes(Below(directory, subPath)));
                string? Asset(string key) => Text(machine.RootElement, key) is { Length: > 0 } name ? Below(directory, name) : null;
                return (Asset("bed_model"), Asset("bed_texture"));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or ArgumentException)
        { Vela.Application.Diagnostics.AppLog.Warning("bed", "vendor index " + index + ": " + ex.Message); }
        return null;

        static string? Text(JsonElement owner, string key) => owner.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        static string Below(string directory, string relative)
        {
            var path = Path.GetFullPath(Path.Combine(directory, relative));
            return path.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ? path
                : throw new InvalidDataException("Profile asset path escapes the vendor package: " + relative);
        }
    }

    public static BedStyle? Load(Paths paths, string? printerModel)
    {
        if (paths.Model is null && paths.Texture is null) return null;
        var key = (paths.Model, paths.Texture, printerModel);
        lock (Gate) if (Styles.TryGetValue(key, out var cached)) return cached;
        var model = paths.Model is null ? null : LoadModel(paths.Model, printerModel);
        var texture = paths.Texture is null ? null : LoadTexture(paths.Texture);
        BedStyle? style = model is null && texture is null ? null : new(model, model is null ? null : paths.Model, texture);
        lock (Gate) Styles[key] = style;
        return style;
    }

    private static PreparedU1BedStl? LoadModel(string path, string? printerModel)
    {
        try
        {
            if (new FileInfo(path).Length > PrepareU1BedStl.MaximumBinaryBytes) return null;
            var bytes = File.ReadAllBytes(path);
            var digest = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            var prepared = PrepareU1BedStl.Prepare(new(printerModel, new(printerModel, path, true), digest), bytes);
            if (!prepared.IsSuccess) Vela.Application.Diagnostics.AppLog.Info("bed", "bed model " + path + " not drawn: " + prepared.ErrorCode + " " + prepared.Message);
            return prepared.Value;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { Vela.Application.Diagnostics.AppLog.Warning("bed", "bed model " + path + ": " + ex.Message); return null; }
    }

    // An SVG rasterized with its longer side at the logo texture size (2048, as PartPlateList::load_logo_texture), a PNG at its own size.
    private static BedTexture? LoadTexture(string path)
    {
        const int size = 2048;
        try
        {
            SKBitmap bitmap;
            if (path.EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
            {
                using var svg = new global::Svg.Skia.SKSvg();
                if (svg.Load(path) is not { } picture || picture.CullRect.Width <= 0 || picture.CullRect.Height <= 0) return null;
                var rect = picture.CullRect; var scale = size / Math.Max(rect.Width, rect.Height);
                bitmap = new SKBitmap(new SKImageInfo(Math.Max(1, (int)(rect.Width * scale)), Math.Max(1, (int)(rect.Height * scale)), SKColorType.Rgba8888, SKAlphaType.Premul));
                using var canvas = new SKCanvas(bitmap);
                canvas.Clear(SKColors.Transparent);
                canvas.Scale(bitmap.Width / rect.Width, bitmap.Height / rect.Height);
                canvas.Translate(-rect.Left, -rect.Top);
                canvas.DrawPicture(picture);
                canvas.Flush();
            }
            else
            {
                using var codec = SKCodec.Create(path);
                if (codec is null || codec.Info.Width > 8192 || codec.Info.Height > 8192) return null;
                bitmap = SKBitmap.Decode(codec, new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
                if (bitmap is null) return null;
            }
            using (bitmap)
            {
                var rgba = new byte[bitmap.Width * bitmap.Height * 4];
                if (bitmap.RowBytes != bitmap.Width * 4) return null;
                System.Runtime.InteropServices.Marshal.Copy(bitmap.GetPixels(), rgba, 0, rgba.Length);
                return new(rgba, bitmap.Width, bitmap.Height);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or System.Xml.XmlException)
        { Vela.Application.Diagnostics.AppLog.Warning("bed", "bed texture " + path + ": " + ex.Message); return null; }
    }
}
