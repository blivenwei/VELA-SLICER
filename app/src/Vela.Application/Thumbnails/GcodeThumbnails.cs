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

    /// <summary>The PNG pictures embedded in the G-code at <paramref name="gcodePath"/>, largest first ("; thumbnail begin WxH len"
    /// blocks in the first MiB, base64 after "; ", as Moonraker reads them for the printer screen and file metadata); empty when the
    /// file has no readable PNG block or cannot be read. Blocks of other formats (QOI, JPG: other begin markers) are not looked at.
    /// Only the PNG signature is checked: a caller that decodes tries the next one when a picture does not decode.</summary>
    public static IReadOnlyList<byte[]> ReadPngs(string gcodePath)
    {
        byte[] head;
        try
        {
            using var stream = new FileStream(gcodePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            head = new byte[(int)Math.Min(stream.Length, HeadBytes)];
            stream.ReadExactly(head);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return []; }
        return Pngs(System.Text.Encoding.ASCII.GetString(head));
    }

    /// <summary>The largest of <see cref="ReadPngs"/>; null when there is none.</summary>
    public static byte[]? ReadLargestPng(string gcodePath) => ReadPngs(gcodePath) is [var first, ..] ? first : null;

    private const int HeadBytes = 1 << 20;
    private const string BeginMarker = "; thumbnail begin ";

    internal static IReadOnlyList<byte[]> Pngs(string text)
    {
        var found = new List<(long Area, byte[] Png)>();
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var head = lines[i].TrimEnd('\r');
            if (!head.StartsWith(BeginMarker, StringComparison.Ordinal)) continue;
            var size = head[BeginMarker.Length..].Split(' ', 2)[0].Split('x');
            var data = new System.Text.StringBuilder();
            var ended = false;
            for (i++; i < lines.Length; i++)
            {
                var line = lines[i].TrimEnd('\r');
                if (line.StartsWith("; thumbnail end", StringComparison.Ordinal)) { ended = true; break; }
                // An unterminated block ends at the next one, which is read on its own.
                if (line.StartsWith(BeginMarker, StringComparison.Ordinal)) { i--; break; }
                data.Append(line.TrimStart(';', ' '));
            }
            if (!ended || size.Length != 2 || !int.TryParse(size[0], NumberStyles.None, CultureInfo.InvariantCulture, out var w)
                || !int.TryParse(size[1], NumberStyles.None, CultureInfo.InvariantCulture, out var h) || w <= 0 || h <= 0) continue;
            byte[] png;
            try { png = Convert.FromBase64String(data.ToString()); }
            catch (FormatException) { continue; }
            if (IsPng(png)) found.Add(((long)w * h, png));
        }
        return [.. found.OrderByDescending(f => f.Area).Select(f => f.Png)];
    }

    private static bool IsPng(byte[] bytes) =>
        bytes.Length > 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47 && bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A;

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
