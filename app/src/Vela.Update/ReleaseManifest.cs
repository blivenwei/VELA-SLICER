using System.Text.Json;
using System.Text.RegularExpressions;
namespace Vela.Update;

/// <summary>A file of the program folder as the release manifest lists it: path relative to the folder ('/' separated), size, SHA-256.</summary>
public sealed record ManifestFile(string Path, long Size, string Sha256);

/// <summary>A release asset the manifest names (the portable zip, the installer): file name, size, SHA-256.</summary>
public sealed record ManifestAsset(string Name, long Size, string Sha256);

/// <summary>
/// The release manifest <c>Vela-Slicer.NET_Windows_&lt;version&gt;_update.json</c> (D-PKG-003 1.2, ADR-062), schema <see cref="Schema"/>,
/// written by packaging/build-packages.ps1 and signed (<see cref="UpdateSignature"/>). The same file ships in the program folder as
/// <see cref="InstalledFileName"/> (it does not list itself), so an installed copy knows its own files. Parsing refuses anything a
/// file update could misuse: paths outside the program folder or into the user's folders, duplicates, malformed hashes.
/// </summary>
public sealed partial class ReleaseManifest
{
    public const string Schema = "vela.update/1";
    public const string Product = "Vela Slicer.NET";
    /// <summary>The manifest of the installed version, beside Vela.Desktop.exe.</summary>
    public const string InstalledFileName = "update-manifest.json";
    public const string AppExe = "Vela.Desktop.exe";
    public const string UpdaterExe = "Vela.Updater.exe";
    public const string EngineExe = "slicecore/slicecore.exe";
    public const int MaxBytes = 8 * 1024 * 1024;
    public const int MaxFiles = 50_000;
    /// <summary>Folders of the program folder a release never writes: the update's own folder and the portable user data
    /// (data_dir, user-data). Plugins live in the user data, never in the program folder.</summary>
    public static readonly string[] ReservedRoots = [".update", "data_dir", "user-data", "plugins"];

    public required UpdateVersion Version { get; init; }
    public required UpdateVersion MinFrom { get; init; }
    public required bool InstallerRequired { get; init; }
    public string ReleasedUtc { get; init; } = "";
    public string? InstallerFingerprint { get; init; }
    public IReadOnlyDictionary<string, string> Notes { get; init; } = new Dictionary<string, string>();
    public ManifestAsset? Portable { get; init; }
    public ManifestAsset? Installer { get; init; }
    public required IReadOnlyList<ManifestFile> Files { get; init; }

    /// <summary>The asset names of a release (ADR-062 1.2).</summary>
    public static string ManifestAssetName(UpdateVersion v) => "Vela-Slicer.NET_Windows_" + v + "_update.json";
    public static string SignatureAssetName(UpdateVersion v) => ManifestAssetName(v) + ".sig";
    public static string PortableAssetName(UpdateVersion v) => "Vela-Slicer.NET_Windows_" + v + "_portable.zip";
    public static string InstallerAssetName(UpdateVersion v) => "Vela-Slicer.NET_Windows_Installer_" + v + ".exe";
    /// <summary>The macOS package of a release (D-PKG-004; Apple silicon only). Mac copies are never updated in place: the update check
    /// offers the release page when a release lists this asset.</summary>
    public static string MacDiskImageAssetName(UpdateVersion v) => "Vela-Slicer.NET_macOS_arm64_" + v + ".dmg";

    /// <summary>The release notes in <paramref name="language"/> (zh_CN, zh_TW, en...), falling back to Chinese for zh_TW and to English.</summary>
    public string NotesFor(string? language) => NotesFor(Notes, language);

    /// <summary>The same choice over any notes by language (the release text's sections).</summary>
    public static string NotesFor(IReadOnlyDictionary<string, string> notes, string? language)
    {
        if (language is not null && notes.TryGetValue(language, out var exact) && exact.Length > 0) return exact;
        if (language is not null && language.StartsWith("zh", StringComparison.OrdinalIgnoreCase) && notes.TryGetValue("zh_CN", out var zh) && zh.Length > 0) return zh;
        return notes.TryGetValue("en", out var en) ? en : notes.Values.FirstOrDefault() ?? "";
    }

    public ManifestFile? Find(string path) => Files.FirstOrDefault(f => string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase));

    [GeneratedRegex("^[0-9a-f]{64}$", RegexOptions.CultureInvariant)]
    internal static partial Regex Hex64();

    private static readonly HashSet<string> DeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>A path the manifest may name: relative, '/' separated, no empty, "." or ".." segment, no character Windows file names
    /// cannot hold, no device name, not under <see cref="ReservedRoots"/> and not the installed manifest itself.</summary>
    public static bool SafePath(string? path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > 400 || path.Contains('\\') || path[0] == '/' || path.Contains(':')) return false;
        var segments = path.Split('/');
        foreach (var s in segments)
        {
            if (s.Length == 0 || s == "." || s == ".." || s.EndsWith('.') || s.EndsWith(' ') || s.StartsWith(' ')) return false;
            if (s.Any(c => c < 32 || "<>\"|?*".Contains(c))) return false;
            var stem = s.Contains('.') ? s[..s.IndexOf('.')] : s;
            if (DeviceNames.Contains(stem)) return false;
        }
        if (ReservedRoots.Any(r => string.Equals(segments[0], r, StringComparison.OrdinalIgnoreCase))) return false;
        return !string.Equals(path, InstalledFileName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Parses and checks a manifest; throws <see cref="FormatException"/> with the reason when it is not one.</summary>
    public static ReleaseManifest Parse(ReadOnlySpan<byte> json)
    {
        if (json.Length > MaxBytes) throw new FormatException("manifest larger than " + MaxBytes + " bytes");
        if (json.Length >= 3 && json[0] == 0xEF && json[1] == 0xBB && json[2] == 0xBF) json = json[3..];
        try
        {
            using var document = JsonDocument.Parse(json.ToArray(), new JsonDocumentOptions { MaxDepth = 16 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new FormatException("manifest is not an object");
            if (Str(root, "schema") != Schema) throw new FormatException("schema is not " + Schema);
            if (Str(root, "product") != Product) throw new FormatException("product is not " + Product);
            var versionText = Str(root, "version");
            if (!UpdateVersion.TryParse(versionText, out var version) || versionText!.Contains('+')) throw new FormatException("bad version");
            if (!UpdateVersion.TryParse(Str(root, "min_from"), out var minFrom)) throw new FormatException("bad min_from");
            if (!root.TryGetProperty("installer_required", out var ir) || ir.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new FormatException("installer_required missing");
            var notes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (root.TryGetProperty("notes", out var n) && n.ValueKind == JsonValueKind.Object)
                foreach (var p in n.EnumerateObject())
                    if (p.Value.ValueKind == JsonValueKind.String && p.Name.Length <= 16) notes[p.Name] = p.Value.GetString()!;
            if (!root.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array) throw new FormatException("files missing");
            if (files.GetArrayLength() > MaxFiles) throw new FormatException("too many files");
            var list = new List<ManifestFile>(files.GetArrayLength());
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in files.EnumerateArray())
            {
                var path = Str(f, "path");
                if (!SafePath(path)) throw new FormatException("unsafe path " + path);
                if (!seen.Add(path!)) throw new FormatException("duplicate path " + path);
                var size = Long(f, "size");
                var sha = Str(f, "sha256");
                if (size < 0 || sha is null || !Hex64().IsMatch(sha)) throw new FormatException("bad entry " + path);
                list.Add(new ManifestFile(path!, size, sha));
            }
            // A folder and a file of the same name cannot both exist.
            foreach (var f in list)
                for (var cut = f.Path.IndexOf('/'); cut > 0; cut = f.Path.IndexOf('/', cut + 1))
                    if (seen.Contains(f.Path[..cut])) throw new FormatException("path " + f.Path[..cut] + " is both a file and a folder");
            if (!seen.Contains(AppExe)) throw new FormatException("the manifest does not list " + AppExe);
            return new ReleaseManifest
            {
                Version = version, MinFrom = minFrom, InstallerRequired = ir.ValueKind == JsonValueKind.True,
                ReleasedUtc = Str(root, "released_utc") ?? "", InstallerFingerprint = Str(root, "installer_fingerprint"),
                Notes = notes, Portable = Asset(root, "portable"), Installer = Asset(root, "installer"), Files = list,
            };
        }
        catch (JsonException ex) { throw new FormatException("manifest is not JSON: " + ex.Message, ex); }
    }

    public static bool TryParse(ReadOnlySpan<byte> json, out ReleaseManifest? manifest, out string? problem)
    {
        try { manifest = Parse(json); problem = null; return true; }
        catch (FormatException ex) { manifest = null; problem = ex.Message; return false; }
    }

    private static ManifestAsset? Asset(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var a) || a.ValueKind != JsonValueKind.Object) return null;
        var file = Str(a, "name");
        var sha = Str(a, "sha256");
        var size = Long(a, "size");
        if (string.IsNullOrEmpty(file) || file.IndexOfAny(['/', '\\']) >= 0 || sha is null || !Hex64().IsMatch(sha) || size < 0)
            throw new FormatException("bad " + name + " asset");
        return new ManifestAsset(file, size, sha);
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static long Long(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : -1;

    /// <summary>The manifest as JSON (tests and tools; the release script writes the same shape).</summary>
    public byte[] ToJson()
    {
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            w.WriteString("schema", Schema);
            w.WriteString("product", Product);
            w.WriteString("version", Version.ToString());
            w.WriteString("released_utc", ReleasedUtc);
            w.WriteBoolean("installer_required", InstallerRequired);
            w.WriteString("min_from", MinFrom.ToString());
            if (InstallerFingerprint is not null) w.WriteString("installer_fingerprint", InstallerFingerprint);
            w.WriteStartObject("notes");
            foreach (var (k, v) in Notes) w.WriteString(k, v);
            w.WriteEndObject();
            void WriteAsset(string name, ManifestAsset? a)
            {
                if (a is null) return;
                w.WriteStartObject(name); w.WriteString("name", a.Name); w.WriteNumber("size", a.Size); w.WriteString("sha256", a.Sha256); w.WriteEndObject();
            }
            WriteAsset("portable", Portable);
            WriteAsset("installer", Installer);
            w.WriteStartArray("files");
            foreach (var f in Files) { w.WriteStartObject(); w.WriteString("path", f.Path); w.WriteNumber("size", f.Size); w.WriteString("sha256", f.Sha256); w.WriteEndObject(); }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return buffer.ToArray();
    }
}
