using Vela.Contracts;
namespace Vela.Application.Startup;

public static class DataRootCheck
{
    /// <summary>Creates the root when missing, then writes, flushes and deletes a probe file. Any failure: not writable.</summary>
    public static KernelResult EnsureWritable(string root)
    {
        string? probe = null;
        try
        {

            if (File.Exists(root)) return new(ErrorCode.IoError, "The data folder path is a file.");
            Directory.CreateDirectory(root);
            probe = Path.Combine(root, DataMigration.WriteProbePrefix + Guid.NewGuid().ToString("N"));
            using (var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.WriteThrough))
            { stream.Write("probe"u8); stream.Flush(flushToDisk: true); }
            File.Delete(probe);
            probe = null;
            return new(ErrorCode.Success);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException or ArgumentException)
        {
            if (probe is not null) try { File.Delete(probe); } catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            return new(ex is ArgumentException or NotSupportedException ? ErrorCode.InvalidArgument : ErrorCode.IoError, ex.Message);
        }
    }

    /// <summary>True when the program runs from the system temporary folder (an exe started inside a zip is unpacked there): it can
    /// write, but the folder goes away.</summary>
    public static bool RunsFromTemporaryFolder(string programDirectory) => AppTemp.IsBelowSystemTemp(programDirectory);

    /// <summary>True when <paramref name="path"/> is <paramref name="folder"/> or below it (case-insensitive full paths).</summary>
    public static bool IsBelow(string path, string folder)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        return full.Equals(parent, StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }
}
