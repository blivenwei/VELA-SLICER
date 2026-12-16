using System.IO.Compression;
using Vela.Contracts;

namespace Vela.Desktop.Plugins;

/// <summary>Safe zip unpacking for plugin packages (at most 200 MB and 5000 files) and downloads (at most 2 GB and 10000 files).
/// Refuses entries that would leave the target folder; counts bytes actually written, not claimed sizes.</summary>
internal static class PluginArchive
{
    internal const long PluginBytes = 200L * 1024 * 1024, DownloadBytes = 2L * 1024 * 1024 * 1024;
    internal const int PluginFiles = 5000, DownloadFiles = 10000;

    /// <summary>Unpacks <paramref name="zip"/> into <paramref name="target"/> (created; must be empty or missing), returns the full
    /// paths written. On failure the files written so far stay; the caller deletes the folder.</summary>
    internal static KernelResult<IReadOnlyList<string>> Extract(string zip, string target, long maxBytes, int maxFiles, CancellationToken ct)
    {
        var root = Path.GetFullPath(target);
        var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        var written = new List<string>();
        try
        {
            Directory.CreateDirectory(root);
            using var archive = ZipFile.OpenRead(zip);
            if (archive.Entries.Count > maxFiles + 1000) return new(ErrorCode.InvalidArgument, null, "The zip holds more than " + maxFiles + " files.");
            long total = 0;
            var files = 0;
            var buffer = new byte[81920];
            foreach (var entry in archive.Entries)
            {
                ct.ThrowIfCancellationRequested();
                var name = entry.FullName.Replace('\\', '/');
                var isFolder = name.EndsWith('/');
                var relative = name.TrimEnd('/');
                if (relative.Length == 0) continue;
                if (!PluginManifest.SafeRelative(relative)) return new(ErrorCode.InvalidArgument, null, "The zip has an entry outside its folder: " + entry.FullName);
                var path = Path.GetFullPath(Path.Combine(root, relative));
                if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return new(ErrorCode.InvalidArgument, null, "The zip has an entry outside its folder: " + entry.FullName);
                if (isFolder) { Directory.CreateDirectory(path); continue; }
                if (++files > maxFiles) return new(ErrorCode.InvalidArgument, null, "The zip holds more than " + maxFiles + " files.");
                if (total + entry.Length > maxBytes) return new(ErrorCode.InvalidArgument, null, "The zip is larger than " + maxBytes / (1024 * 1024) + " MB unpacked.");
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if (File.Exists(path)) return new(ErrorCode.InvalidArgument, null, "The zip holds " + relative + " twice.");
                using (var input = entry.Open())
                using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
                {
                    written.Add(path);
                    int read;
                    while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        total += read;
                        if (total > maxBytes) return new(ErrorCode.InvalidArgument, null, "The zip is larger than " + maxBytes / (1024 * 1024) + " MB unpacked.");
                        output.Write(buffer, 0, read);
                        ct.ThrowIfCancellationRequested();
                    }
                }
                // macOS / Linux: a program the zip marks executable (Unix mode in the entry's external attributes, as zip tools on those
                // systems write it) keeps its execute bit, e.g. a plugin's native helper. Only the execute bits are taken over.
                if (!OperatingSystem.IsWindows() && ((entry.ExternalAttributes >> 16) & 0b001_001_001) != 0) PluginRuntime.EnsureExecutable(path);
            }
            return new(ErrorCode.Success, written);
        }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled, null); }
        catch (InvalidDataException ex) { return new(ErrorCode.InvalidArgument, null, "Not a valid zip file: " + ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        { return new(ErrorCode.IoError, null, ex.Message); }
    }

    internal static bool TryDelete(string directory)
    {
        try { if (Directory.Exists(directory)) Directory.Delete(directory, true); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Vela.Application.Diagnostics.AppLog.Warning("plugins", "could not delete " + directory + ": " + ex.Message);
            return false;
        }
    }
}
