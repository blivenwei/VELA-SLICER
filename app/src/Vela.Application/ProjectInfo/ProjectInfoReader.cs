using System.IO.Compression;
using System.Text.Json;
using System.Xml;

namespace Vela.Application.ProjectInfo;

public sealed record ProjectInfoFile(string Folder, string Name, string Path, long Size);

/// <summary>Project information of a 3MF as the reference Project tab shows it; texts are as the reference holds them: XML decoded and
/// xml_unescape'd once more.</summary>
public sealed record ProjectInfoData(string License, string Name, string Author, string Cover, string Description, string Origin,
    string ProfileName, string ProfileAuthor, string ProfileDescription, string ProfileCover, IReadOnlyList<ProjectInfoFile> Files)
{
    public bool HasContent => Files.Count > 0
        || new[] { License, Name, Author, Cover, Description, Origin, ProfileName, ProfileAuthor, ProfileDescription, ProfileCover }.Any(s => s.Length > 0);
}

/// <summary>Reads the project information of a 3MF written by Bambu Studio / MakerWorld or Snapmaker Orca (same metadata keys and
/// <c>Auxiliaries/</c> folders).</summary>
public static class ProjectInfoReader
{
    public static readonly IReadOnlyList<string> Folders = ["Model Pictures", "Bill of Materials", "Assembly Guide", "Others", "Profile Pictures"];

    private const int MaxEntries = 10000;
    private const int MaxFiles = 1000;
    private const long MaxFileBytes = 64L * 1024 * 1024;
    private const long MaxTotalBytes = 256L * 1024 * 1024;
    // Counts only what is parsed (reading stops at the first non-metadata element): a huge metadata value is refused, a big mesh is not.
    private const long MaxMetadataChars = 32L * 1024 * 1024;

    /// <summary>Reads <paramref name="archivePath"/> and extracts its attachments below <paramref name="extractTo"/>. Null when the
    /// file is not a readable 3MF; attachments over the size budget are left out.</summary>
    public static ProjectInfoData? Read(string archivePath, string extractTo, CancellationToken cancel = default)
    {
        if (!archivePath.EndsWith(".3mf", StringComparison.OrdinalIgnoreCase) || !File.Exists(archivePath)) return null;
        try
        {
            using var zip = ZipFile.OpenRead(archivePath);
            if (zip.Entries.Count > MaxEntries) return null;
            var meta = ReadMetadata(zip);
            var files = Extract(zip, Path.GetFullPath(extractTo), cancel);
            string Get(string key) => meta.TryGetValue(key, out var v) ? v : "";
            // Author: the last "author" of the copyright list, else the designer (Project.cpp on_reload).
            var author = "";
            if (meta.TryGetValue(CopyrightKey, out var copyright) && copyright.Length > 0)
            {
                try
                {
                    using var json = JsonDocument.Parse(copyright);
                    if (json.RootElement.ValueKind == JsonValueKind.Array)
                        foreach (var item in json.RootElement.EnumerateArray())
                            if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("author", out var a) && a.ValueKind == JsonValueKind.String)
                                author = a.GetString() ?? "";
                }
                catch (JsonException) { } // Snapmaker Orca writes the list escaped once more ("[]" as a string): no author there
            }
            if (author.Length == 0) author = Get("Designer");
            return new(Get("License"), Get("Title"), author, Get("DesignerCover"), Get("Description"), Get("Origin"),
                Get("ProfileTitle"), Get("ProfileUserName"), Get("ProfileDescription"), Get("ProfileCover"), files);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or XmlException)
        {
            Diagnostics.AppLog.Warning("project-info", "read failed: " + ex.Message);
            return null;
        }
    }

    private const string CopyrightKey = "\u0000copyright"; // CopyRight (Bambu) and Copyright (normative) land on one key

    private static Dictionary<string, string> ReadMetadata(ZipArchive zip)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var entry = zip.Entries.FirstOrDefault(e => e.FullName.Equals("3D/3dmodel.model", StringComparison.OrdinalIgnoreCase));
        if (entry is null) return result;
        using var stream = entry.Open();
        using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreComments = true,
            MaxCharactersInDocument = MaxMetadataChars });
        if (reader.MoveToContent() != XmlNodeType.Element || reader.IsEmptyElement) return result;
        reader.Read();
        while (!reader.EOF)
        {
            if (reader.NodeType != XmlNodeType.Element) { reader.Read(); continue; }
            if (reader.LocalName != "metadata") break;
            var name = reader.GetAttribute("name") ?? "";
            var value = XmlUnescape(reader.ReadElementContentAsString());
            if (name is "CopyRight" or "Copyright") result[CopyrightKey] = value;
            else if (name.Length > 0) result[name] = value;
        }
        return result;
    }

    /// <summary>A full HTML decode as the reference's second unescape: MakerWorld writes attribute quotes as &amp;#34;, which xml_unescape
    /// leaves, so every link of a description was lost. The page still sanitizes the result.</summary>
    private static string XmlUnescape(string s) => s.IndexOf('&') < 0 ? s : System.Net.WebUtility.HtmlDecode(s);

    private static List<ProjectInfoFile> Extract(ZipArchive zip, string root, CancellationToken cancel)
    {
        var files = new List<ProjectInfoFile>();
        long total = 0;
        foreach (var entry in zip.Entries)
        {
            cancel.ThrowIfCancellationRequested();
            var parts = entry.FullName.Split('/');
            if (parts.Length != 3 || parts[0] != "Auxiliaries" || !Folders.Contains(parts[1]) || !SafeName(parts[2])) continue;
            if (entry.Length > MaxFileBytes || total + entry.Length > MaxTotalBytes || files.Count >= MaxFiles)
            {
                Diagnostics.AppLog.Warning("project-info", "attachment left out (size budget): " + entry.FullName);
                continue;
            }
            var folder = Path.Combine(root, parts[1]);
            var target = Path.GetFullPath(Path.Combine(folder, parts[2]));
            if (!target.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || File.Exists(target)) continue;
            Directory.CreateDirectory(folder);
            using (var input = entry.Open())
            using (var output = File.Create(target))
            {
                // At most the declared length: a forged size in the archive cannot fill the disk.
                var buffer = new byte[81920];
                long left = entry.Length;
                int read;
                while (left > 0 && (read = input.Read(buffer, 0, (int)Math.Min(buffer.Length, left))) > 0) { output.Write(buffer, 0, read); left -= read; }
                if (left != 0) throw new InvalidDataException("Attachment shorter than declared: " + entry.FullName);
            }
            total += entry.Length;
            files.Add(new(parts[1], parts[2], target, entry.Length));
        }
        return files;
    }

    private static bool SafeName(string name) =>
        name.Length is > 0 and <= 255 && name is not "." and not ".." && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
        && !name.EndsWith('.') && !name.EndsWith(' ');
}
