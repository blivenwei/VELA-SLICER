using System.Security.Cryptography;
namespace Vela.Update;

/// <summary>What a file update changes in the program folder: files to write (new or replaced) and files the new version no longer has.</summary>
public sealed record UpdatePlan(IReadOnlyList<ManifestFile> Write, IReadOnlyList<ManifestFile> Delete)
{
    /// <summary>The distinct contents to download (one per SHA-256).</summary>
    public IReadOnlyList<ManifestFile> Blobs => Write.GroupBy(f => f.Sha256, StringComparer.Ordinal).Select(g => g.First()).ToList();
    public long WriteBytes => Write.Sum(f => f.Size);
    public bool IsEmpty => Write.Count == 0 && Delete.Count == 0;
}

/// <summary>The program folder: where it is, whether the current user can write it, its installed manifest, and the plan of an update.</summary>
public static class ProgramFolder
{
    /// <summary>True when the current process can create (and delete) a file in <paramref name="folder"/>. A folder under Program Files
    /// gives false without administrator rights (the app's manifest asks for no virtualization).</summary>
    public static bool IsWritable(string folder)
    {
        try
        {
            var probe = Path.Combine(folder, ".vela-write-test-" + Guid.NewGuid().ToString("N")[..12]);
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException) { return false; }
    }

    public static string Sha256(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    /// <summary>The full path of a manifest path below <paramref name="folder"/> (the manifest's paths are checked, so this stays inside).</summary>
    public static string Full(string folder, string manifestPath) => Path.Combine(folder, manifestPath.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>True when a folder on the way to <paramref name="manifestPath"/> below <paramref name="folder"/>, or the file itself, is a
    /// junction or symbolic link (a reparse point): a write through it could land outside the program folder.</summary>
    public static bool ThroughLink(string folder, string manifestPath)
    {
        var current = Path.TrimEndingDirectorySeparator(folder);
        foreach (var segment in manifestPath.Split('/'))
        {
            current = Path.Combine(current, segment);
            try
            {
                if (!File.Exists(current) && !Directory.Exists(current)) return false;   // the rest is made by the update
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
        }
        return false;
    }

    /// <summary>The installed manifest (<see cref="ReleaseManifest.InstalledFileName"/>) or null when there is none or it cannot be read
    /// (a development build has none: it is not updated in place).</summary>
    public static ReleaseManifest? Installed(string folder)
    {
        try
        {
            var path = Path.Combine(folder, ReleaseManifest.InstalledFileName);
            if (!File.Exists(path) || new FileInfo(path).Length > ReleaseManifest.MaxBytes) return null;
            return ReleaseManifest.TryParse(File.ReadAllBytes(path), out var m, out _) ? m : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// The plan from what is in <paramref name="folder"/> to <paramref name="target"/>: every listed file that is missing or differs (same
    /// size is checked by SHA-256), and the files <paramref name="installed"/> lists that <paramref name="target"/> does not, but only those
    /// still exactly as installed (a file the user put there or changed is never deleted).
    /// </summary>
    public static UpdatePlan Plan(string folder, ReleaseManifest target, ReleaseManifest? installed, CancellationToken ct = default)
    {
        var write = new List<ManifestFile>();
        foreach (var f in target.Files)
        {
            ct.ThrowIfCancellationRequested();
            var full = Full(folder, f.Path);
            var info = new FileInfo(full);
            if (!info.Exists || info.Length != f.Size || !string.Equals(Sha256(full), f.Sha256, StringComparison.Ordinal)) write.Add(f);
        }
        var delete = new List<ManifestFile>();
        if (installed is not null)
            foreach (var old in installed.Files)
            {
                ct.ThrowIfCancellationRequested();
                if (target.Find(old.Path) is not null) continue;
                var full = Full(folder, old.Path);
                var info = new FileInfo(full);
                if (info.Exists && info.Length == old.Size && string.Equals(Sha256(full), old.Sha256, StringComparison.Ordinal)) delete.Add(old);
            }
        return new(write, delete);
    }
}

/// <summary>
/// Where the update keeps its files (D-PKG-003 1.2, 4):
/// <list type="bullet">
/// <item>the <b>state folder</b> (downloads, the outcome of the last update, the start confirmation): <c>&lt;program&gt;\.update</c> when the
/// program folder is writable, else <c>%LOCALAPPDATA%\Vela Slicer.NET\update\&lt;id&gt;</c> (the id from the program folder's path);</item>
/// <item>the <b>work folder</b> <c>&lt;program&gt;\.update</c> (journal, backup of the replaced files, verified incoming files): only the
/// updater writes it, elevated when the folder needs it.</item>
/// </list>
/// The app decides the state folder once and passes it to the updater, so both always agree.
/// </summary>
public static class UpdateLayout
{
    public const string WorkFolderName = ".update";
    public const string StagingFolderName = "staging";
    public const string ReadyMarker = "ready";
    public const string OutcomeFile = "outcome.json";
    public const string ConfirmedFile = "confirmed.json";
    public const string JournalFile = "journal.json";
    public const string LogFile = "updater.log";

    public static string WorkFolder(string programFolder) => Path.Combine(programFolder, WorkFolderName);

    public static string StateFolder(string programFolder, bool writable, string? localAppData = null)
    {
        if (writable) return WorkFolder(programFolder);
        var local = localAppData ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var id = Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(programFolder)).ToUpperInvariant())))[..12];
        return Path.Combine(local, "Vela Slicer.NET", "update", id);
    }

    public static string Staging(string stateFolder, UpdateVersion version) => Path.Combine(stateFolder, StagingFolderName, version.ToString());
    public static string StagedManifest(string staging) => Path.Combine(staging, "manifest.json");
    public static string StagedSignature(string staging) => Path.Combine(staging, "manifest.json.sig");
    public static string StagedBlobs(string staging) => Path.Combine(staging, "files");
    public static string StagedBlob(string staging, string sha256) => Path.Combine(staging, "files", sha256);
}
