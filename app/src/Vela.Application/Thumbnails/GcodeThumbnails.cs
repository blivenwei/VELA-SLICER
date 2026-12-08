using System.Globalization;
using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application.Thumbnails;

/// <summary>The pictures a slice embeds in its G-code: one PNG per PNG entry of the printer's "thumbnails" setting
/// (U1: "48x48/PNG, 300x300/PNG"), drawn by <see cref="PlateThumbnail.RenderGcodePng"/> in the parts' filament and painted colours.
/// The original renders them in the GUI; SliceCore has no renderer, so the app draws them and passes the files with the slice
/// request. Moonraker reads the "; thumbnail begin" blocks into the file metadata for the device page and printer screen.</summary>
public static class GcodeThumbnails
{
    /// <summary>The PNG sizes in the order of "thumbnails" ("WxH[/FORMAT]", both in (0, 1000), format PNG when missing; other
    /// formats and malformed items are skipped, as Orca make_and_check_thumbnail_list).</summary>
    public static IReadOnlyList<(int Width, int Height)> PngSizes(string? thumbnails)
    {
        var sizes = new List<(int, int)>();
        if (string.IsNullOrWhiteSpace(thumbnails)) return sizes;
        foreach (var item in thumbnails.Split(','))
        {
            var x = item.IndexOf('x');
            if (x <= 0) continue;
            var rest = item[(x + 1)..];
            var slash = rest.IndexOf('/');
            var format = slash < 0 ? "" : rest[(slash + 1)..].Split('/')[0];
            if (format.Length > 0 && !format.Equals("PNG", StringComparison.OrdinalIgnoreCase)) continue;
            if (!double.TryParse(item[..x].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var w)
                || !double.TryParse((slash < 0 ? rest : rest[..slash]).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var h)
                || !(w > 0 && w < 1000 && h > 0 && h < 1000) || (int)w < 1 || (int)h < 1 || (int)w != (int)h) continue;
            if (!sizes.Contains(((int)w, (int)h))) sizes.Add(((int)w, (int)h));
        }
        return sizes;
    }

    public static string? SettingOf(string configurationJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(configurationJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("thumbnails", out var value)
                && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        }
        catch (JsonException) { return null; }
    }

    public static List<string> Write(IReadOnlyList<RenderMesh> meshes, IReadOnlyList<(int Width, int Height)> sizes,
        IReadOnlyList<PaintOverlay>? overlays = null, Func<int, uint>? stateColor = null)
    {
        var written = new List<string>();
        try
        {
            foreach (var (width, _) in sizes)
            {
                var path = Vela.Contracts.AppTemp.NewFilePath("vela-gcode-thumb-", ".png");
                written.Add(path);
                File.WriteAllBytes(path, PlateThumbnail.RenderGcodePng(meshes, overlays, stateColor ?? (_ => 0xFF808080), width));
            }
            return written;
        }
        catch
        {
            foreach (var path in written) { try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
            throw;
        }
    }
}
