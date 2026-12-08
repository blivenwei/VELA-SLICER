using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
namespace Vela.Contracts;

/// <summary>The software's own temporary files, only below <c>&lt;system temp&gt;\Vela\&lt;run&gt;\</c>; the only place allowed to
/// call <see cref="Path.GetTempPath"/>. Each run directory has a lock file <c>&lt;run&gt;.lock</c> held for the whole process; a later
/// start deletes runs whose lock it can take. A Worker started by the app (<see cref="RunEnvironment"/>) lives in
/// <c>&lt;app run&gt;\worker-&lt;run&gt;\</c> under its own lock. Windows protocol.</summary>
public static partial class AppTemp
{
    /// <summary>Fixed internal name (same as the single-instance namespace).</summary>
    public const string Name = "Vela";
    /// <summary>Set by the app for the Worker it starts: the app's run directory.</summary>
    public const string RunEnvironment = "VELA_TEMP_RUN";
    public const string WorkerPrefix = "worker-";
    public const string CleanupLockName = ".cleanup.lock";
    private const string LockExtension = ".lock";
    private static readonly object Gate = new();
    private static string? root;
    private static RunHandle? run;

    [GeneratedRegex("^[0-9]{1,10}-[0-9]{14}-[0-9a-f]{16}$", RegexOptions.CultureInvariant)]
    private static partial Regex RunIdPattern();
    private static StringComparison PathComparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static bool IsRunId(string? name) => name is not null && RunIdPattern().IsMatch(name);

    public static string NewRunId()
    {
        DateTime started;
        try { using var self = Process.GetCurrentProcess(); started = self.StartTime.ToUniversalTime(); }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception) { started = DateTime.UtcNow; }
        return Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + "-" + started.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture)
            + "-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
    }

    /// <summary><c>&lt;system temp&gt;\Vela</c> as a link-free real path, created on first use. A link there is refused.</summary>
    public static string Root
    {
        get
        {
            lock (Gate)
            {
                if (root is not null) return root;
                var system = RealDirectory(Path.GetTempPath());
                var candidate = Path.Combine(system, Name);
                Directory.CreateDirectory(candidate);
                var info = new DirectoryInfo(candidate);
                if (info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException("The temporary folder " + candidate + " is a link; it is not used.");
                return root = candidate;
            }
        }
    }

    /// <summary>This process's run directory, created on first read.</summary>
    public static string Run
    {
        get { lock (Gate) return (run ??= OpenRun()).Directory; }
    }

    public static bool IsNestedRun { get { lock (Gate) return (run ??= OpenRun()).Nested; } }

    public static string NewFilePath(string prefix, string extension) => Path.Combine(Run, prefix + Guid.NewGuid().ToString("N") + extension);

    public static string CreateSubdirectory(string prefix)
    {
        var path = Path.Combine(Run, prefix + Guid.NewGuid().ToString("N"));
        if (Directory.Exists(path) || File.Exists(path)) throw new IOException("Fresh temporary directory required.");
        Directory.CreateDirectory(path);
        return path;
    }

    public static bool IsBelowSystemTemp(string path)
    {
        try
        {
            var system = Path.TrimEndingDirectorySeparator(RealDirectory(Path.GetTempPath()));
            var full = Path.TrimEndingDirectorySeparator(RealDirectory(path));
            return string.Equals(full, system, PathComparison) || full.StartsWith(system + Path.DirectorySeparatorChar, PathComparison);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }

    public static string RealDirectory(string path, int depth = 0)
    {
        if (depth > 32) throw new IOException("Too many levels of links in the temporary directory path.");
        var full = Path.GetFullPath(path);
        var pathRoot = Path.GetPathRoot(full)!;
        var current = pathRoot;
        foreach (var part in full[pathRoot.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            var info = new DirectoryInfo(current);
            if (info.Exists && info.LinkTarget is not null && info.ResolveLinkTarget(returnFinalTarget: true) is { } target)
                current = RealDirectory(target.FullName, depth + 1);
        }
        return current;
    }

    /// <summary>Normal exit: deletes this run directory (live Worker directories stay), then its lock file.</summary>
    public static void ReleaseRun()
    {
        RunHandle? owned;
        lock (Gate) { owned = run; run = null; }
        if (owned is null) return;
        // A Worker below the app's run never deletes its own directory: the app (or the next start) does, after reading the outputs.
        if (owned.Nested) { owned.Lock.Dispose(); return; }
        var parent = Path.GetDirectoryName(owned.Directory)!;
        bool removed;
        try { removed = DeleteRunDirectory(owned.Directory, parent); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Trace.WriteLine("AppTemp release: " + ex.Message); removed = false; }
        owned.Lock.Dispose();
        if (removed) TryDeleteFile(owned.LockPath);
    }

    private sealed record RunHandle(string Directory, string LockPath, FileStream Lock, bool Nested);

    private static RunHandle OpenRun()
    {
        var top = Root;
        if (Environment.GetEnvironmentVariable(RunEnvironment) is { Length: > 0 } parentRun && NestedParent(top, parentRun) is { } parent)
        {
            for (var attempt = 0; attempt < 8; attempt++)
            {
                var id = WorkerPrefix + NewRunId();
                var lockPath = Path.Combine(parent, id + LockExtension);
                FileStream? own;
                try { own = new FileStream(lockPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None); }
                catch (DirectoryNotFoundException) { break; }
                catch (IOException) { continue; }
                // The app's lock still held (by the app or a cleaner): stay below it. Free: the app has exited; use a top-level run.
                if (TryLock(parent + LockExtension, FileMode.Open) is { } appLock)
                {
                    appLock.Dispose(); own.Dispose(); TryDeleteFile(lockPath);
                    break;
                }
                var directory = Path.Combine(parent, id);
                try { System.IO.Directory.CreateDirectory(directory); }
                catch { own.Dispose(); TryDeleteFile(lockPath); throw; }
                return new(directory, lockPath, own, true);
            }
        }
        for (var attempt = 0; ; attempt++)
        {
            var id = NewRunId();
            var lockPath = Path.Combine(top, id + LockExtension);
            FileStream own;
            try { own = new FileStream(lockPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None); }
            catch (IOException) when (attempt < 8) { continue; }
            var directory = Path.Combine(top, id);
            try { System.IO.Directory.CreateDirectory(directory); }
            catch { own.Dispose(); TryDeleteFile(lockPath); throw; }
            return new(directory, lockPath, own, false);
        }
    }

    private static string? NestedParent(string top, string value)
    {
        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
            if (!string.Equals(Path.GetDirectoryName(full), top, PathComparison) || !IsRunId(Path.GetFileName(full))) return null;
            var info = new DirectoryInfo(full);
            return info.Exists && info.LinkTarget is null && !info.Attributes.HasFlag(FileAttributes.ReparsePoint) ? full : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException) { return null; }
    }

    private static FileStream? TryLock(string path, FileMode mode)
    {
        try { return new FileStream(path, mode, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static void TryDeleteFile(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Trace.WriteLine("AppTemp: " + ex.Message); }
    }

    public sealed record CleanupReport(int RemovedRuns, int KeptRuns, bool Skipped);

    /// <summary>Start-up cleanup: only direct children with run id names; a run whose lock can be taken is deleted, links are removed
    /// as links only, nothing outside the root is touched; live Worker directories and their parent stay. One cleaner at a time.
    /// <paramref name="directory"/>: the root (tests).</summary>
    public static CleanupReport CleanupStale(string? directory = null)
    {
        var top = directory is null ? Root : Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var info = new DirectoryInfo(top);
        if (!info.Exists || info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint)) return new(0, 0, true);
        using var cleaner = TryLock(Path.Combine(top, CleanupLockName), FileMode.OpenOrCreate);
        if (cleaner is null) return new(0, 0, true);
        string? current;
        lock (Gate) current = run?.Directory;
        var ids = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var entry in info.EnumerateFileSystemInfos())
        {
            var name = entry.Name;
            if (name.EndsWith(LockExtension, StringComparison.Ordinal)) name = name[..^LockExtension.Length];
            if (IsRunId(name)) ids.Add(name);
        }
        int removed = 0, kept = 0;
        foreach (var id in ids)
        {
            var runDirectory = Path.Combine(top, id);
            if (current is not null && string.Equals(current, runDirectory, PathComparison)) continue;
            if (ClaimAndDelete(top, runDirectory, runDirectory + LockExtension)) removed++; else kept++;
        }
        return new(removed, kept, false);
    }

    private static bool ClaimAndDelete(string top, string runDirectory, string lockPath)
    {
        var lockInfo = new FileInfo(lockPath);
        if (lockInfo.Exists && (lockInfo.LinkTarget is not null || lockInfo.Attributes.HasFlag(FileAttributes.ReparsePoint))) return false;
        var claim = TryLock(lockPath, File.Exists(lockPath) ? FileMode.Open : FileMode.CreateNew);
        if (claim is null) return false;
        bool clean;
        try { clean = DeleteRunDirectory(runDirectory, top); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Trace.WriteLine("AppTemp cleanup: " + ex.Message); clean = false; }
        claim.Dispose();
        if (clean) TryDeleteFile(lockPath);
        return clean;
    }

    private static bool DeleteRunDirectory(string runDirectory, string top)
    {
        var info = new DirectoryInfo(runDirectory);
        if (!Inside(top, runDirectory)) return false;
        if (!info.Exists) return !File.Exists(runDirectory) || DeleteEntry(new FileInfo(runDirectory), top);
        if (info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint)) return DeleteEntry(info, top);
        // Listed once: entries created after this (a Worker starting during the cleanup) are not deleted, and the
        // non-recursive delete of the run itself then fails because it is not empty.
        var entries = info.EnumerateFileSystemInfos().ToArray();
        var workers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            var name = entry.Name.EndsWith(LockExtension, StringComparison.Ordinal) ? entry.Name[..^LockExtension.Length] : entry.Name;
            if (name.StartsWith(WorkerPrefix, StringComparison.Ordinal) && IsRunId(name[WorkerPrefix.Length..])) workers.Add(name);
        }
        var clean = true;
        foreach (var worker in workers)
            if (!ClaimAndDelete(top, Path.Combine(runDirectory, worker), Path.Combine(runDirectory, worker + LockExtension))) clean = false;
        foreach (var entry in entries)
        {
            var name = entry.Name.EndsWith(LockExtension, StringComparison.Ordinal) ? entry.Name[..^LockExtension.Length] : entry.Name;
            if (workers.Contains(name)) continue;
            if (!DeleteEntry(entry, top)) clean = false;
        }
        if (!clean) return false;
        try { info.Delete(false); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Trace.WriteLine("AppTemp: " + ex.Message); return false; }
    }

    /// <summary>Deletes one entry without following links; every path is checked to stay below <paramref name="top"/> first.</summary>
    private static bool DeleteEntry(FileSystemInfo entry, string top)
    {
        if (!Inside(top, entry.FullName)) return false;
        try
        {
            entry.Refresh();
            if (!entry.Exists) return true;
            var link = entry.LinkTarget is not null || entry.Attributes.HasFlag(FileAttributes.ReparsePoint);
            if (entry is DirectoryInfo directory)
            {
                if (!link)
                {
                    var clean = true;
                    foreach (var child in directory.EnumerateFileSystemInfos().ToArray()) if (!DeleteEntry(child, top)) clean = false;
                    if (!clean) return false;
                }
                directory.Delete(false);
                return true;
            }
            if (entry.Attributes.HasFlag(FileAttributes.ReadOnly)) entry.Attributes &= ~FileAttributes.ReadOnly;
            entry.Delete();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Trace.WriteLine("AppTemp: " + ex.Message); return false; }
    }

    private static bool Inside(string top, string path)
    {
        var full = Path.GetFullPath(path);
        var prefix = Path.EndsInDirectorySeparator(top) ? top : top + Path.DirectorySeparatorChar;
        return full.StartsWith(prefix, PathComparison) && full.Length > prefix.Length;
    }
}
