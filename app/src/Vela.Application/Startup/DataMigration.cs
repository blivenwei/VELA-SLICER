using System.Text.Json;
using System.Text.Json.Nodes;
using Vela.Contracts;
namespace Vela.Application.Startup;

/// <summary>State of the one-time migration in <c>user-data\migration.json</c>. Pending: asked or started but not finished; the next
/// start asks again although this run has already written its own files into the root.</summary>
public enum DataMigrationState { None, Declined, Done, Pending }

public enum DataMigrationNeed { Nothing, Ask, OldVersionRunning }

/// <summary>
/// One-time ask-and-copy migration of the old data folder, only when the new root holds no user data and the old one does. The copy
/// goes to <c>.migrating\</c> first, then each top-level item moves into the root (existing items skipped, never overwritten); failure or
/// cancel removes everything it added. The old folder is never changed or deleted.
/// </summary>
public static class DataMigration
{
    public const string RecordName = "migration.json";
    public const string StageName = ".migrating";
    public const string WriteProbePrefix = ".write-probe-";

    /// <summary>Single-instance lock names: this version's and the one before the rename to Vela.</summary>
    public static readonly IReadOnlyList<string> LockPrefixes = Array.AsReadOnly(new[] { "vela-ui-", "orca-ui-" });

    public static bool IsRunFile(string name) =>
        LockPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) && name.EndsWith(".lock", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith(WriteProbePrefix, StringComparison.Ordinal)
        || string.Equals(name, StageName, StringComparison.OrdinalIgnoreCase) || string.Equals(name, RecordName, StringComparison.OrdinalIgnoreCase);

    public static DataMigrationState ReadState(string root)
    {
        try
        {
            var path = Path.Combine(root, RecordName);
            if (!File.Exists(path)) return DataMigrationState.None;
            var node = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
            return node?["state"]?.GetValue<string>() switch { "done" => DataMigrationState.Done, "declined" => DataMigrationState.Declined, "pending" => DataMigrationState.Pending, _ => DataMigrationState.None };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException)
        { return DataMigrationState.None; }
    }

    public static KernelResult WriteState(string root, string? oldRoot, DataMigrationState state)
    {
        try
        {
            var text = new JsonObject
            {
                ["state"] = state switch { DataMigrationState.Done => "done", DataMigrationState.Declined => "declined", _ => "pending" }, ["from"] = oldRoot,
                ["at"] = DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            }.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            var path = Path.Combine(root, RecordName);
            var stage = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(stage, text);
            File.Move(stage, path, overwrite: true);
            return new(ErrorCode.Success);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(ErrorCode.IoError, ex.Message); }
    }

    public static bool HasUserData(string directory)
    {
        try
        {
            var info = new DirectoryInfo(directory);
            return info.Exists && info.EnumerateFileSystemInfos().Any(entry => !IsRunFile(entry.Name));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    public static bool OldVersionRunning(string oldRoot)
    {
        try
        {
            foreach (var file in LockPrefixes.SelectMany(prefix => Directory.EnumerateFiles(oldRoot, prefix + "*.lock")))
            {
                try { using var probe = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None); }
                catch (IOException) { return true; }
                catch (UnauthorizedAccessException) { }
            }
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Whether to ask: an empty root (or a pending migration) and an old folder with data. Leftovers of an interrupted copy are
    /// removed first. A running old version is recorded as pending, so it is asked once it has closed.</summary>
    public static DataMigrationNeed Check(string root, string? oldRoot)
    {
        if (oldRoot is null || SamePath(root, oldRoot)) return DataMigrationNeed.Nothing;
        var state = ReadState(root);
        if (state is DataMigrationState.Done or DataMigrationState.Declined) return DataMigrationNeed.Nothing;
        RemoveStage(root);
        if (state != DataMigrationState.Pending && HasUserData(root)) return DataMigrationNeed.Nothing;
        bool oldHasData;
        try { var old = new DirectoryInfo(oldRoot); oldHasData = old.Exists && old.EnumerateFileSystemInfos().Any(entry => !IsRunFile(entry.Name)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Unreadable now: not "no old data". Kept pending so a later start asks once it can be read.
            WriteState(root, oldRoot, DataMigrationState.Pending);
            return DataMigrationNeed.Nothing;
        }
        if (!oldHasData) return DataMigrationNeed.Nothing;
        if (!OldVersionRunning(oldRoot)) return DataMigrationNeed.Ask;
        WriteState(root, oldRoot, DataMigrationState.Pending);
        return DataMigrationNeed.OldVersionRunning;
    }

    /// <summary>Copies <paramref name="oldRoot"/> into <paramref name="root"/>; <paramref name="progress"/> gets the fraction copied.
    /// On failure the root is as before.</summary>
    public static KernelResult Copy(string root, string oldRoot, IProgress<double>? progress, CancellationToken ct)
    {
        var stage = Path.Combine(root, StageName);
        var moved = new List<string>();
        try
        {
            // Recorded first: a copy that is cancelled, fails or is killed (even halfway through moving items in) is asked
            // again at the next start; items already moved in are then kept and the rest follows (never overwritten).
            var pending = WriteState(root, oldRoot, DataMigrationState.Pending);
            if (!pending.IsSuccess) return pending;
            RemoveStage(root);
            var source = new DirectoryInfo(oldRoot);
            var files = Enumerate(source).ToList();
            long total = Math.Max(1, files.Sum(f => f.File.Length)), done = 0;
            Directory.CreateDirectory(stage);
            var buffer = new byte[1 << 20];
            foreach (var (file, relative) in files)
            {
                ct.ThrowIfCancellationRequested();
                var target = Path.Combine(stage, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                using (var input = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, buffer.Length))
                using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, buffer.Length))
                {
                    for (int n; (n = input.Read(buffer, 0, buffer.Length)) > 0;)
                    {
                        ct.ThrowIfCancellationRequested();
                        output.Write(buffer, 0, n); done += n;
                        progress?.Report(Math.Min(1.0, (double)done / total));
                    }
                }
                File.SetLastWriteTimeUtc(target, file.LastWriteTimeUtc);
            }
            foreach (var directory in source.EnumerateDirectories("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false }))
                Directory.CreateDirectory(Path.Combine(stage, Path.GetRelativePath(source.FullName, directory.FullName)));
            ct.ThrowIfCancellationRequested();
            MergeInto(new DirectoryInfo(stage), root, moved, ct);
            var recorded = WriteState(root, oldRoot, DataMigrationState.Done);
            if (!recorded.IsSuccess) throw new IOException(recorded.Message);
            RemoveStage(root);
            progress?.Report(1);
            return new(ErrorCode.Success);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or UnauthorizedAccessException)
        {
            foreach (var path in moved) Remove(path);
            RemoveStage(root);
            return ex is OperationCanceledException ? new(ErrorCode.Cancelled) : new(ErrorCode.IoError, ex.Message);
        }
    }

    /// <summary>
    /// Moves the staged items into <paramref name="target"/>: a missing item moves whole; an existing folder is merged item by item (a resumed
    /// migration finds folders this software created meanwhile, e.g. logs\); an existing file is never overwritten. Moved paths are listed in
    /// <paramref name="moved"/> for the rollback.
    /// </summary>
    private static void MergeInto(DirectoryInfo source, string target, List<string> moved, CancellationToken ct)
    {
        foreach (var entry in source.EnumerateFileSystemInfos().ToArray())
        {
            ct.ThrowIfCancellationRequested();
            var destination = Path.Combine(target, entry.Name);
            if (entry is DirectoryInfo directory)
            {
                if (File.Exists(destination)) continue;
                if (Directory.Exists(destination)) { MergeInto(directory, destination, moved, ct); continue; }
                directory.MoveTo(destination);
            }
            else
            {
                if (File.Exists(destination) || Directory.Exists(destination)) continue;
                ((FileInfo)entry).MoveTo(destination);
            }
            moved.Add(destination);
        }
    }

    private static IEnumerable<(FileInfo File, string Relative)> Enumerate(DirectoryInfo source)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
        foreach (var file in source.EnumerateFiles("*", options))
        {
            var relative = Path.GetRelativePath(source.FullName, file.FullName);
            if (!relative.Contains(Path.DirectorySeparatorChar) && IsRunFile(file.Name)) continue;
            yield return (file, relative);
        }
    }

    private static void RemoveStage(string root) => Remove(Path.Combine(root, StageName));

    private static void Remove(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
            else if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { System.Diagnostics.Trace.WriteLine("migration cleanup: " + ex.Message); }
    }

    private static bool SamePath(string a, string b) => string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)),
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
