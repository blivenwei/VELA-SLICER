using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
namespace Vela.Update;

/// <summary>What applying or rolling back did.</summary>
public sealed record ApplyResult(bool Success, string? Problem, UpdateVersion? From, UpdateVersion? To, bool RolledBack = false)
{
    public static ApplyResult Fail(string problem, UpdateVersion? from = null, UpdateVersion? to = null, bool rolledBack = false) => new(false, problem, from, to, rolledBack);
}

/// <summary>
/// Replaces the program files with a staged release and undoes it (D-PKG-003 4). Runs in the updater after the app has exited (elevated
/// when the folder needs it). Order:
/// <list type="number">
/// <item>finish an interrupted update first (its journal still says "applying": roll it back);</item>
/// <item>check the staged manifest's signature (when this build trusts a key), that it is newer than the installed version, reachable from it (min_from) and needs no
/// installer;</item>
/// <item>work out the plan from the files actually there, copy the staged files into <c>.update\incoming-&lt;version&gt;</c> inside the
/// program folder and check each one's SHA-256 there (after this nothing outside the program folder is read, so a file swapped in the
/// staging folder meanwhile cannot slip in);</item>
/// <item>write the journal, move every file to be replaced or deleted into <c>.update\backup-&lt;old version&gt;</c>, put the new ones
/// in place, write the new <see cref="ReleaseManifest.InstalledFileName"/>;</item>
/// <item>check that Vela.Desktop.exe and slicecore report the new version; otherwise roll back;</item>
/// <item>mark the journal "applied". The backup stays until the next update, so <see cref="Rollback"/> can still bring the previous
/// version back if the new one does not start.</item>
/// </list>
/// Only files the manifests list are touched; user data (data_dir, user-data) and anything else in the folder never.
/// </summary>
public sealed class UpdateApplier
{
    public const string JournalSchema = "vela.update-journal/1";
    private readonly string program;
    private readonly string work;
    private readonly Action<string> log;
    private readonly IReadOnlyList<string> trustedKeys;

    public UpdateApplier(string programFolder, IReadOnlyList<string> trustedKeys, Action<string>? log = null)
    {
        program = Path.TrimEndingDirectorySeparator(Path.GetFullPath(programFolder));
        work = UpdateLayout.WorkFolder(program);
        this.trustedKeys = trustedKeys;
        this.log = log ?? (_ => { });
    }

    /// <summary>Product version of Vela.Desktop.exe (tests replace it).</summary>
    public Func<string, string?> AppVersion { get; init; } = path => FileVersionInfo.GetVersionInfo(path).ProductVersion;
    /// <summary>What <c>slicecore --version</c> prints (tests replace it).</summary>
    public Func<string, string?> EngineVersion { get; init; } = path => Run(path, "--version");
    /// <summary>What <c>Vela.Desktop.exe --update-probe</c> prints (it loads the app's assemblies; null when it fails). Tests replace it.</summary>
    public Func<string, string?> AppProbe { get; init; } = path => Run(path, "--update-probe");
    public int Retries { get; init; } = 10;
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromMilliseconds(300);
    /// <summary>Tests: throw after this many file operations of the swap (simulates a crash or a locked file).</summary>
    public int? FailAfterOperations { get; init; }
    /// <summary>Tests: stop dead after this many file operations, leaving the journal "applying" (a power cut).</summary>
    public int? CrashAfterOperations { get; init; }

    public string JournalPath => Path.Combine(work, UpdateLayout.JournalFile);

    private sealed record Entry(string Path, string Kind, string? Sha256);
    private sealed record Journal(UpdateVersion From, UpdateVersion To, string State, IReadOnlyList<Entry> Entries);

    /// <summary>The state of the last update's journal ("applying", "applied", "rolling-back") and its versions; null without a journal.</summary>
    public (string State, UpdateVersion From, UpdateVersion To)? LastUpdate => ReadJournal(out _) is { } j ? (j.State, j.From, j.To) : null;

    /// <summary>A journal exists but cannot be read (locked or damaged): nothing may be changed until it can.</summary>
    public bool JournalUnreadable { get { ReadJournal(out var unreadable); return unreadable; } }

    /// <summary>The journal says an update or a rollback stopped half way (or it cannot be read).</summary>
    public bool Unfinished => LastUpdate is { State: "applying" or "rolling-back" } || JournalUnreadable;

    /// <summary>One updater at a time per program folder: an exclusive lock file in the work folder for the whole operation.</summary>
    private FileStream? Lock()
    {
        try
        {
            Directory.CreateDirectory(work);
            return new FileStream(Path.Combine(work, "lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log("another update holds the lock: " + ex.Message); return null; }
    }

    /// <summary>Applies the release staged in <paramref name="staging"/>; <paramref name="expected"/>: the version the app asked for (the
    /// staged manifest must be exactly that one).</summary>
    public ApplyResult Apply(string staging, UpdateVersion? expected = null)
    {
        using var gate = Lock();
        if (gate is null) return ApplyResult.Fail("another update of this folder is running");
        return ApplyLocked(staging, expected);
    }

    private ApplyResult ApplyLocked(string staging, UpdateVersion? expected)
    {
        if (!RecoverLocked()) return ApplyResult.Fail("an interrupted update could not be undone");
        byte[] bytes;
        string? signature;
        try
        {
            bytes = File.ReadAllBytes(UpdateLayout.StagedManifest(staging));
            // No trusted key (D-PKG-003 3): the release is not signed and no signature file was staged.
            var signatureFile = UpdateLayout.StagedSignature(staging);
            signature = UpdateSignature.Required(trustedKeys) && File.Exists(signatureFile) ? File.ReadAllText(signatureFile) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ApplyResult.Fail("the downloaded update is incomplete: " + ex.Message); }
        if (!UpdateSignature.Accepts(bytes, signature, trustedKeys, out var keyId)) return ApplyResult.Fail("the update's signature is not valid");
        if (!ReleaseManifest.TryParse(bytes, out var target, out var problem)) return ApplyResult.Fail("the update's manifest is not valid: " + problem);
        if (expected is { } want && target!.Version != want) return ApplyResult.Fail("the downloaded update is " + target.Version + ", not " + want, null, want);
        var installed = ProgramFolder.Installed(program);
        if (installed is null) return ApplyResult.Fail("this copy has no " + ReleaseManifest.InstalledFileName + " (not a released package)", null, target!.Version);
        if (target!.Version <= installed.Version) return ApplyResult.Fail("version " + target.Version + " is not newer than " + installed.Version, installed.Version, target.Version);
        if (installed.Version < target.MinFrom) return ApplyResult.Fail(target.Version + " cannot be reached from " + installed.Version + " in place (needs " + target.MinFrom + " or later)", installed.Version, target.Version);
        if (target.InstallerRequired) return ApplyResult.Fail(target.Version + " must be installed with its installer", installed.Version, target.Version);
        log("apply " + installed.Version + " -> " + target.Version + (keyId == UpdateSignature.Unsigned ? " (manifest not signed: this build trusts no key)" : " (manifest signed by key " + keyId + ")"));

        UpdatePlan plan;
        try { plan = ProgramFolder.Plan(program, target, installed); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ApplyResult.Fail("program files not readable: " + ex.Message, installed.Version, target.Version); }
        log("plan: write " + plan.Write.Count + " files (" + plan.WriteBytes + " bytes), delete " + plan.Delete.Count);

        // The previous update is final now: its backup and leftovers go.
        if (!CleanWorkFolder(keep: null)) return ApplyResult.Fail("the journal of the previous update could not be removed");
        var incoming = Path.Combine(work, "incoming-" + target.Version);
        var backup = Path.Combine(work, "backup-" + installed.Version);
        try
        {
            Directory.CreateDirectory(incoming);
            foreach (var blob in plan.Blobs)
            {
                var source = UpdateLayout.StagedBlob(staging, blob.Sha256);
                var copy = Path.Combine(incoming, blob.Sha256);
                if (!File.Exists(source)) { DeleteTree(incoming); return ApplyResult.Fail("the downloaded update lacks " + blob.Path, installed.Version, target.Version); }
                File.Copy(source, copy, overwrite: true);
                if (new FileInfo(copy).Length != blob.Size || ProgramFolder.Sha256(copy) != blob.Sha256)
                { DeleteTree(incoming); return ApplyResult.Fail("the downloaded copy of " + blob.Path + " is damaged", installed.Version, target.Version); }
            }
            File.WriteAllBytes(Path.Combine(incoming, "manifest.json"), bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { DeleteTree(incoming); return ApplyResult.Fail("could not prepare the new files: " + ex.Message, installed.Version, target.Version); }

        var entries = new List<Entry>();
        foreach (var f in plan.Write) entries.Add(new(f.Path, File.Exists(ProgramFolder.Full(program, f.Path)) ? "replace" : "add", f.Sha256));
        foreach (var f in plan.Delete) entries.Add(new(f.Path, "delete", f.Sha256));
        entries.Add(new(ReleaseManifest.InstalledFileName, "replace", null));
        // A junction or symbolic link inside the program folder could lead a write elsewhere (into the user's data): refuse.
        if (entries.FirstOrDefault(e => ProgramFolder.ThroughLink(program, e.Path)) is { } linked)
        { DeleteTree(incoming); return ApplyResult.Fail("the program folder links " + linked.Path + " elsewhere; update it with the installer", installed.Version, target.Version); }
        if (!TryWriteJournal(new(installed.Version, target.Version, "applying", entries)))
        { DeleteTree(incoming); return ApplyResult.Fail("the update journal could not be written", installed.Version, target.Version); }
        try
        {
            var operations = 0;
            foreach (var e in entries)
            {
                var destination = ProgramFolder.Full(program, e.Path);
                if (File.Exists(destination))
                {
                    var saved = ProgramFolder.Full(backup, e.Path);
                    Directory.CreateDirectory(Path.GetDirectoryName(saved)!);
                    Retry(() => File.Move(destination, saved, overwrite: true));
                    Count(ref operations);
                }
                if (e.Kind == "delete") { RemoveEmptyParents(destination); continue; }
                var source = e.Sha256 is null ? Path.Combine(incoming, "manifest.json") : Path.Combine(incoming, e.Sha256);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                // Copied into the work folder (same disk), then renamed into place: a half-written file never has a name in the program folder.
                var partial = Path.Combine(incoming, "copy.tmp");
                Retry(() => File.Copy(source, partial, overwrite: true));
                Retry(() => File.Move(partial, destination, overwrite: true));
                Count(ref operations);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log("replacing failed: " + ex.Message + "; rolling back");
            var undone = RollbackLocked("replacing failed");
            return ApplyResult.Fail("could not replace the program files (" + ex.Message + ")" + (undone ? "; the previous version is back" : "; rolling back failed too"),
                installed.Version, target.Version, rolledBack: undone);
        }

        var check = CheckVersions(target);
        if (check is not null)
        {
            log("self-check failed: " + check + "; rolling back");
            var undone = RollbackLocked("self-check failed");
            return ApplyResult.Fail("the new version did not pass its check (" + check + ")", installed.Version, target.Version, rolledBack: undone);
        }
        if (OperatingSystem.IsWindows()) SetDisplayVersion(target.Version);
        if (!TryWriteJournal(new(installed.Version, target.Version, "applied", entries)))
        {
            var undone = RollbackLocked("journal not written");
            return ApplyResult.Fail("the update journal could not be written", installed.Version, target.Version, rolledBack: undone);
        }
        DeleteTree(incoming);
        log("applied " + target.Version);
        return new(true, null, installed.Version, target.Version);
    }

    private void Count(ref int operations)
    {
        operations++;
        if (CrashAfterOperations is { } crash && operations >= crash) throw new SimulatedCrashException();
        if (FailAfterOperations is { } limit && operations >= limit) throw new IOException("simulated failure after " + operations + " operations");
    }

    /// <summary>Tests: escapes <see cref="Apply"/> like a power cut would end it.</summary>
    public sealed class SimulatedCrashException() : Exception("simulated crash");

    /// <summary>Undoes an update or a rollback that stopped half way (a crash or power cut; its journal says "applying" or "rolling-back").
    /// True when nothing is left to undo; false also when the journal cannot be read (nothing is touched then).</summary>
    public bool Recover()
    {
        using var gate = Lock();
        return gate is not null && RecoverLocked();
    }

    private bool RecoverLocked()
    {
        var journal = ReadJournal(out var unreadable);
        if (unreadable) return false;
        if (journal is null || journal.State is not ("applying" or "rolling-back")) return true;
        log("found an interrupted " + journal.State + " " + journal.From + " -> " + journal.To + "; rolling back");
        return RollbackLocked("interrupted " + journal.State);
    }

    /// <summary>Brings back the version before the last update from its backup (the update may be "applying" or "applied"). True on success
    /// (or when there was nothing to undo). The journal says "rolling-back" meanwhile, so a crash here is finished by <see cref="Recover"/>.</summary>
    public bool Rollback(string reason)
    {
        using var gate = Lock();
        return gate is not null && RollbackLocked(reason);
    }

    private bool RollbackLocked(string reason)
    {
        var journal = ReadJournal(out var unreadable);
        if (unreadable) return false;
        if (journal is null) return true;
        log("rollback " + journal.To + " -> " + journal.From + ": " + reason);
        if (journal.State != "rolling-back" && !TryWriteJournal(journal with { State = "rolling-back" })) return false;
        var backup = Path.Combine(work, "backup-" + journal.From);
        var ok = true;
        foreach (var e in journal.Entries.Reverse())
        {
            var destination = ProgramFolder.Full(program, e.Path);
            var saved = ProgramFolder.Full(backup, e.Path);
            try
            {
                if (File.Exists(saved))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    Retry(() => File.Move(saved, destination, overwrite: true));
                }
                else if (e.Kind == "add" && File.Exists(destination))
                {
                    // Nothing was there before this update: whatever is there now came from it.
                    Retry(() => File.Delete(destination));
                    RemoveEmptyParents(destination);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ok = false;
                log("rollback could not restore " + e.Path + ": " + ex.Message);
            }
        }
        if (!ok) return false;
        if (OperatingSystem.IsWindows()) SetDisplayVersion(journal.From);
        if (!CleanWorkFolder(keep: null)) { log("rolled back, but the journal could not be removed"); return false; }
        log("rolled back to " + journal.From);
        return true;
    }

    private string? CheckVersions(ReleaseManifest target)
    {
        var app = ProgramFolder.Full(program, ReleaseManifest.AppExe);
        string? appVersion;
        try { appVersion = AppVersion(app); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FileNotFoundException) { return "Vela.Desktop.exe unreadable: " + ex.Message; }
        if (!UpdateVersion.TryParse(appVersion, out var a) || a != target.Version) return "Vela.Desktop.exe reports " + appVersion;
        var probe = AppProbe(app);
        if (!UpdateVersion.TryParse(probe, out var p) || p != target.Version) return "Vela.Desktop.exe --update-probe gave " + (probe ?? "an error");
        if (target.Find(ReleaseManifest.EngineExe) is not null)
        {
            // "SliceCore 1.0.2+<commit>": the version is the last word.
            var engine = EngineVersion(ProgramFolder.Full(program, ReleaseManifest.EngineExe));
            var word = engine?.Split(' ', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
            if (!UpdateVersion.TryParse(word, out var e) || e != target.Version) return "slicecore reports " + (engine ?? "nothing");
        }
        return null;
    }

    private static string? Run(string exe, string argument)
    {
        if (!File.Exists(exe)) return null;
        try
        {
            var start = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            start.ArgumentList.Add(argument);
            using var p = Process.Start(start);
            if (p is null) return null;
            var output = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(60_000)) { try { p.Kill(true); } catch (InvalidOperationException) { } return null; }
            return p.ExitCode == 0 ? output.GetAwaiter().GetResult().Trim() : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { return null; }
    }

    /// <summary>"Apps &amp; features" shows the new version: the uninstall entry (per user or per machine) whose InstallLocation is this folder.</summary>
    [SupportedOSPlatform("windows")]
    private void SetDisplayVersion(UpdateVersion version)
    {
        const string key = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Vela Slicer.NET";
        foreach (var hive in new[] { Microsoft.Win32.Registry.CurrentUser, Microsoft.Win32.Registry.LocalMachine })
            try
            {
                using var view = Microsoft.Win32.RegistryKey.OpenBaseKey(hive == Microsoft.Win32.Registry.CurrentUser ? Microsoft.Win32.RegistryHive.CurrentUser : Microsoft.Win32.RegistryHive.LocalMachine,
                    Microsoft.Win32.RegistryView.Registry64);
                using var entry = view.OpenSubKey(key, writable: false);
                if (entry?.GetValue("InstallLocation") is not string location
                    || !string.Equals(Path.TrimEndingDirectorySeparator(location), program, StringComparison.OrdinalIgnoreCase)) continue;
                using var writableEntry = view.OpenSubKey(key, writable: true);
                writableEntry?.SetValue("DisplayVersion", version.ToString());
                log("Apps & features version set to " + version);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { log("Apps & features version not changed: " + ex.Message); }
    }

    private void Retry(Action action)
    {
        for (var attempt = 1; ; attempt++)
            try { action(); return; }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < Retries)
            {
                // A virus scanner or an indexer may hold a fresh file for a moment.
                log("retry " + attempt + ": " + ex.Message);
                Thread.Sleep(RetryDelay);
            }
    }

    private void RemoveEmptyParents(string file)
    {
        var dir = Path.GetDirectoryName(file);
        while (dir is not null && dir.Length > program.Length && dir.StartsWith(program, StringComparison.OrdinalIgnoreCase))
        {
            try { if (Directory.EnumerateFileSystemEntries(dir).Any()) return; Directory.Delete(dir); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
            dir = Path.GetDirectoryName(dir);
        }
    }

    /// <summary>Deletes the journal, backups and incoming files of earlier updates (the downloads of the state folder stay).</summary>
    /// <summary>Deletes the journal, then the backups and incoming files of earlier updates (the downloads of the state folder stay). False
    /// when the journal stays (nothing else is deleted then: the backup may still be needed).</summary>
    private bool CleanWorkFolder(string? keep)
    {
        if (!Directory.Exists(work)) return true;
        UpdateDownload.TryDelete(JournalPath);
        if (File.Exists(JournalPath)) return false;
        foreach (var dir in Directory.GetDirectories(work))
        {
            var name = Path.GetFileName(dir);
            if ((name.StartsWith("backup-", StringComparison.Ordinal) || name.StartsWith("incoming-", StringComparison.Ordinal)) && name != keep) DeleteTree(dir);
        }
        return true;
    }

    private void DeleteTree(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log("could not delete " + dir + ": " + ex.Message); }
    }

    private bool TryWriteJournal(Journal j)
    {
        try { WriteJournal(j); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log("journal not written: " + ex.Message); return false; }
    }

    private void WriteJournal(Journal j)
    {
        Directory.CreateDirectory(work);
        var temp = JournalPath + ".tmp";
        using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            using (var w = new Utf8JsonWriter(file, new JsonWriterOptions { Indented = true }))
            {
                w.WriteStartObject();
                w.WriteString("schema", JournalSchema);
                w.WriteString("from", j.From.ToString());
                w.WriteString("to", j.To.ToString());
                w.WriteString("state", j.State);
                w.WriteString("updated_utc", DateTime.UtcNow.ToString("o", System.Globalization.CultureInfo.InvariantCulture));
                w.WriteStartArray("entries");
                foreach (var e in j.Entries)
                {
                    w.WriteStartObject(); w.WriteString("path", e.Path); w.WriteString("kind", e.Kind);
                    if (e.Sha256 is not null) w.WriteString("sha256", e.Sha256);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }
            file.Flush(flushToDisk: true);
        }
        File.Move(temp, JournalPath, overwrite: true);
    }

    private Journal? ReadJournal(out bool unreadable)
    {
        unreadable = false;
        try
        {
            if (!File.Exists(JournalPath)) return null;
            using var document = JsonDocument.Parse(File.ReadAllBytes(JournalPath));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.GetProperty("schema").GetString() != JournalSchema) { unreadable = true; return null; }
            var entries = new List<Entry>();
            foreach (var e in root.GetProperty("entries").EnumerateArray())
            {
                var path = e.GetProperty("path").GetString()!;
                var kind = e.GetProperty("kind").GetString();
                // Any entry not understood makes the whole journal unreadable: skipping one would restore a mix of versions.
                if ((path != ReleaseManifest.InstalledFileName && !ReleaseManifest.SafePath(path)) || kind is not ("replace" or "add" or "delete"))
                    throw new FormatException("journal entry " + path + " / " + kind);
                entries.Add(new(path, kind, e.TryGetProperty("sha256", out var s) ? s.GetString() : null));
            }
            var state = root.GetProperty("state").GetString();
            if (state is not ("applying" or "applied" or "rolling-back")) throw new FormatException("journal state " + state);
            return new(UpdateVersion.Parse(root.GetProperty("from").GetString()!), UpdateVersion.Parse(root.GetProperty("to").GetString()!), state, entries);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            log("journal unreadable: " + ex.Message);
            unreadable = true;
            return null;
        }
    }
}
