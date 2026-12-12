using System.IO.Compression;
using System.Xml;

namespace Vela.Application.Thumbnails;

/// <summary>The cover picture of a project 3MF for the Home page's recent files (D-HOME-004 2.2), picked like Bambu Studio 2.9.2.62
/// (<c>bbs_3mf.cpp</c> <c>get_thumbnail</c>): the <c>_rels/.rels</c> target of type <c>…/cover-thumbnail-middle</c>, else the
/// <c>…/thumbnail</c> PNG, else <c>Metadata/plate_1.png</c>. Only the zip directory and that one entry are read.</summary>
public static class ProjectCover
{
    /// <summary>Covers larger than this are not read.</summary>
    public const long MaximumBytes = 8L * 1024 * 1024;
    private const string Relationships = "_rels/.rels";
    private const string PlateOne = "Metadata/plate_1.png";

    /// <summary>The cover bytes, or null when the file has none, is not a zip or cannot be read.</summary>
    public static byte[]? Read(string path, CancellationToken ct = default)
    {
        try
        {
            using var zip = ZipFile.OpenRead(path);
            ct.ThrowIfCancellationRequested();
            var (middle, thumbnail) = Targets(zip);
            foreach (var name in new[] { middle, thumbnail, PlateOne })
            {
                if (string.IsNullOrEmpty(name)) continue;
                var entry = zip.GetEntry(name.TrimStart('/'));
                if (entry is null || entry.Length <= 0 || entry.Length > MaximumBytes) continue;
                ct.ThrowIfCancellationRequested();
                using var stream = entry.Open();
                using var copy = new MemoryStream((int)entry.Length);
                stream.CopyTo(copy);
                return copy.ToArray();
            }
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static (string? Middle, string? Thumbnail) Targets(ZipArchive zip)
    {
        var rels = zip.GetEntry(Relationships);
        if (rels is null || rels.Length > 1024 * 1024) return (null, null);
        string? middle = null, thumbnail = null;
        try
        {
            using var stream = rels.Open();
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "Relationship") continue;
                var type = reader.GetAttribute("Type") ?? "";
                var target = reader.GetAttribute("Target") ?? "";
                if (type.StartsWith("http://schemas.bambulab.com/", StringComparison.Ordinal) && type.EndsWith("cover-thumbnail-middle", StringComparison.Ordinal))
                    middle = target;
                else if (type.StartsWith("http://schemas.openxmlformats.org/", StringComparison.Ordinal) && type.EndsWith("thumbnail", StringComparison.Ordinal)
                    && target.EndsWith(".png", StringComparison.Ordinal))
                    thumbnail = target;
            }
        }
        catch (XmlException) { }
        return (middle, thumbnail);
    }
}
