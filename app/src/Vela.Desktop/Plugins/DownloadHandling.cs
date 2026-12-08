using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Vela.Contracts;

namespace Vela.Desktop.Plugins;

/// <summary>How a plugin download ended for the user: opened, given up, not openable right now (app busy, slicing, unsaved-changes
/// dialog cancelled) or failed.</summary>
internal enum PluginOpenOutcome { Opened, Skipped, NotNow, Failed }

internal sealed record DownloadAction(string Kind, IReadOnlyList<string> Paths)
{
    internal static readonly DownloadAction Save = new("save", []), Skip = new("skip", []);
    internal static DownloadAction Open(IReadOnlyList<string> paths) => new("open", paths);
}

/// <summary>File kinds by content, the default handling table and the moves to the downloads folder.</summary>
internal static class DownloadHandling
{
    internal static readonly string[] ModelKinds = ["3mf", "stl", "step", "obj"];
    internal static readonly string[] ModelExtensions = [".3mf", ".stl", ".step", ".stp", ".obj"];

    /// <summary>3mf, stl, step, obj, zip or unknown, read from the header, never the name. A 3MF is a zip told apart by its model part,
    /// content type or relationship; an OBJ is text of OBJ statements and comments with at least one vertex.</summary>
    internal static string Detect(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var head = new byte[8192];
            var read = stream.Read(head, 0, head.Length);
            if (read >= 4 && head[0] == 'P' && head[1] == 'K' && (head[2] == 3 && head[3] == 4 || head[2] == 5 && head[3] == 6))
            {
                stream.Position = 0;
                try
                {
                    using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
                    return Is3mf(zip) ? "3mf" : "zip";
                }
                catch (InvalidDataException) { return "unknown"; }
            }
            if (read >= 84 && stream.Length == 84 + 50L * BitConverter.ToUInt32(head, 80) && stream.Length > 84) return "stl";
            var text = Encoding.Latin1.GetString(head, 0, read);
            if (read >= 3 && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF) text = text[3..];
            var trimmed = text.TrimStart();
            if (trimmed.StartsWith("ISO-10303-21;", StringComparison.Ordinal)) return "step";
            if (Array.IndexOf(head, (byte)0, 0, read) >= 0) return "unknown";
            if (trimmed.StartsWith("solid", StringComparison.OrdinalIgnoreCase) && (text.Contains("facet", StringComparison.OrdinalIgnoreCase) || text.Contains("endsolid", StringComparison.OrdinalIgnoreCase))) return "stl";
            return IsObj(text, read == head.Length) ? "obj" : "unknown";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return "unknown"; }
    }

    private const string ModelContentType = "application/vnd.ms-package.3dmanufacturing-3dmodel+xml";
    private const string ModelRelationship = "http://schemas.microsoft.com/3dmanufacturing/2013/01/3dmodel";

    private static bool Is3mf(ZipArchive zip)
    {
        static string Part(ZipArchiveEntry e) => e.FullName.Replace('\\', '/').TrimStart('/');
        if (zip.Entries.Any(e => Part(e).Equals("3D/3dmodel.model", StringComparison.OrdinalIgnoreCase))) return true;
        foreach (var (name, marker) in new[] { ("[Content_Types].xml", ModelContentType), ("_rels/.rels", ModelRelationship) })
        {
            var entry = zip.Entries.FirstOrDefault(e => Part(e).Equals(name, StringComparison.OrdinalIgnoreCase));
            if (entry is null || entry.Length > 1024 * 1024) continue;
            using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
            if (reader.ReadToEnd().Contains(marker, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static readonly HashSet<string> ObjStatements = new(StringComparer.Ordinal)
    {
        "v", "vt", "vn", "vp", "f", "l", "p", "o", "g", "s", "mg", "mtllib", "usemtl", "maplib", "usemap", "lod", "bevel", "c_interp", "d_interp",
        "shadow_obj", "trace_obj", "cstype", "deg", "bmat", "step", "curv", "curv2", "surf", "parm", "trim", "hole", "scrv", "sp", "end", "con", "ctech", "stech",
    };

    private static bool IsObj(string text, bool truncated)
    {
        var lines = text.Replace("\r", "", StringComparison.Ordinal).Split('\n');
        if (truncated && lines.Length > 1) lines = lines[..^1];
        var vertex = false;
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            var parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (!ObjStatements.Contains(parts[0])) return false;
            if (parts[0] == "v" && parts.Length >= 4)
                vertex |= parts.Skip(1).Take(3).All(p => double.TryParse(p, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _));
        }
        return vertex;
    }

    /// <summary>The files an OBJ needs next to it (mtllib files and the maps they name), only those inside <paramref name="root"/> that
    /// exist. Read off the UI thread (an OBJ can be large).</summary>
    internal static IReadOnlyList<string> ObjCompanions(string obj, string root)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(obj)) ?? "";
        var found = new List<string>();
        void Add(string relative, string from)
        {
            relative = relative.Trim().Trim('"');
            if (relative.Length == 0 || Path.IsPathRooted(relative)) return;
            string full;
            try { full = Path.GetFullPath(Path.Combine(from, relative)); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return; }
            if (!Inside(full, root) || !Inside(full, folder) || found.Contains(full, StringComparer.OrdinalIgnoreCase)) return;
            found.Add(full);
        }
        try
        {
            var libraries = new List<string>();
            foreach (var line in File.ReadLines(obj))
            {
                var t = line.TrimStart();
                if (!t.StartsWith("mtllib ", StringComparison.Ordinal) && !t.StartsWith("mtllib\t", StringComparison.Ordinal)) continue;
                var rest = t[7..].Trim();
                if (rest.Length == 0) continue;
                if (File.Exists(Path.Combine(folder, rest))) libraries.Add(rest);
                else libraries.AddRange(rest.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries));
            }
            foreach (var library in libraries)
            {
                var before = found.Count;
                Add(library, folder);
                if (found.Count == before) continue;
                var mtl = found[^1];
                var mtlFolder = Path.GetDirectoryName(mtl) ?? folder;
                foreach (var line in File.ReadLines(mtl))
                {
                    var t = line.Trim();
                    var parts = t.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                    // map_Kd [-options ...] file, bump / disp / decal / refl ... file: the options and their values are
                    // skipped, the rest is the file name (it may hold spaces).
                    if (parts.Length >= 2 && (parts[0].StartsWith("map_", StringComparison.OrdinalIgnoreCase) || parts[0] is "bump" or "disp" or "decal" or "refl" or "norm")
                        && MapFile(parts) is { } file)
                        Add(file, mtlFolder);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An OBJ or material file that cannot be read fails the move (the files are kept), never a partial list.
            throw new IOException("the materials of " + Path.GetFileName(obj) + " could not be read: " + ex.Message, ex);
        }
        return found;
    }

    private static readonly Dictionary<string, int> MapOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["-blendu"] = 1, ["-blendv"] = 1, ["-bm"] = 1, ["-boost"] = 1, ["-cc"] = 1, ["-clamp"] = 1, ["-imfchan"] = 1,
        ["-mm"] = 2, ["-texres"] = 1, ["-type"] = 1, ["-o"] = 3, ["-s"] = 3, ["-t"] = 3,
    };

    internal static string? MapFile(string[] parts)
    {
        var i = 1;
        while (i < parts.Length && parts[i].StartsWith('-') && MapOptions.TryGetValue(parts[i], out var values))
        {
            i++;
            for (var v = 0; v < values && i < parts.Length; v++)
            {
                // -o / -s / -t: one to three numbers; on / off and names count as their single value.
                if (values == 3 && v > 0 && !double.TryParse(parts[i], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _)) break;
                i++;
            }
        }
        return i < parts.Length ? string.Join(' ', parts[i..]) : null;
    }

    /// <summary>Moves a model into the downloads folder; an OBJ with materials or textures goes into a new folder with copies in the
    /// same relative places, so it opens with them.</summary>
    internal static string MoveModelToDownloads(string path, string downloads, string? kind, string workDirectory)
    {
        if (kind != "obj") return MoveToDownloads(path, downloads, kind);
        var companions = ObjCompanions(path, workDirectory);
        if (companions.Count == 0) return MoveToDownloads(path, downloads, kind);
        Directory.CreateDirectory(downloads);
        var stem = Path.GetFileNameWithoutExtension(path);
        var folder = Path.Combine(downloads, stem.Length > 0 ? stem : "model");
        for (var n = 2; Directory.Exists(folder) || File.Exists(folder); n++) folder = Path.Combine(downloads, (stem.Length > 0 ? stem : "model") + " (" + n + ")");
        Directory.CreateDirectory(folder);
        var objFolder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        // Every companion is copied before the OBJ moves; a failing copy or move removes the new folder and fails the move, so no texture is lost.
        var name = Path.GetFileName(path);
        if (!name.EndsWith(".obj", StringComparison.OrdinalIgnoreCase)) name += ".obj";
        var moved = Path.Combine(folder, name);
        try
        {
            foreach (var file in companions)
            {
                var target = Path.Combine(folder, Path.GetRelativePath(objFolder, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target, overwrite: false);
            }
            File.Move(path, moved);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!PluginArchive.TryDelete(folder))
                Vela.Application.Diagnostics.AppLog.Warning("plugins", "partial OBJ folder left in the downloads folder: " + folder);
            throw new IOException("the materials or textures of " + Path.GetFileName(path) + " could not be copied: " + ex.Message, ex);
        }
        return moved;
    }

    internal static string ExtensionOf(string kind) => kind switch { "3mf" => ".3mf", "stl" => ".stl", "step" => ".step", "obj" => ".obj", "zip" => ".zip", _ => "" };

    /// <summary>Default handling: models open; a zip is unpacked (one model opens, several are offered in a tick list, none keeps the
    /// zip); everything else is kept in the downloads folder.</summary>
    internal static async Task<DownloadAction> DefaultAsync(string path, string kind, string workDirectory,
        Func<IReadOnlyList<string>, Task<KernelResult<IReadOnlyList<string>>>> choose, CancellationToken ct)
    {
        if (ModelKinds.Contains(kind)) return DownloadAction.Open([path]);
        if (kind != "zip") return DownloadAction.Save;
        var target = Path.Combine(workDirectory, "extracted");
        var extracted = await Task.Run(() => PluginArchive.Extract(path, target, PluginArchive.DownloadBytes, PluginArchive.DownloadFiles, ct), ct).ConfigureAwait(true);
        if (!extracted.IsSuccess) return extracted.ErrorCode == ErrorCode.Cancelled ? DownloadAction.Skip : DownloadAction.Save;
        var models = extracted.Value!.Where(f => ModelExtensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase)).ToArray();
        if (models.Length == 0) return DownloadAction.Save;
        if (models.Length == 1) return DownloadAction.Open(models);
        var chosen = await choose(models).ConfigureAwait(true);
        if (!chosen.IsSuccess) return DownloadAction.Skip;
        return chosen.Value is { Count: > 0 } list ? DownloadAction.Open(list) : DownloadAction.Skip;
    }

    internal static DownloadAction? FromAnswer(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("action", out var action)) return null;
        return action.GetString() switch
        {
            "open" => DownloadAction.Open(value.TryGetProperty("paths", out var p) && p.ValueKind == JsonValueKind.Array ? p.EnumerateArray().Select(x => x.GetString() ?? "").ToArray() : []),
            "save" => DownloadAction.Save,
            "skip" => DownloadAction.Skip,
            _ => null,
        };
    }

    /// <summary>Moves a file into the downloads folder under a free name; the kind's extension is added when missing (a 3MF saved as
    /// "model" would not open).</summary>
    internal static string MoveToDownloads(string path, string downloads, string? kind = null)
    {
        Directory.CreateDirectory(downloads);
        var name = Path.GetFileName(path);
        if (kind is not null && ExtensionOf(kind) is { Length: > 0 } ext && !name.EndsWith(ext, StringComparison.OrdinalIgnoreCase)
            && !(kind == "step" && name.EndsWith(".stp", StringComparison.OrdinalIgnoreCase)))
            name += ext;
        var target = Web.HomePage.UniquePath(downloads, name);
        File.Move(path, target);
        return target;
    }

    internal static bool Inside(string path, string folder)
    {
        try
        {
            var full = Path.GetFullPath(path);
            var root = Path.GetFullPath(folder).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
            return full.StartsWith(root, StringComparison.OrdinalIgnoreCase) && File.Exists(full);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }
}
