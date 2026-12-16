using System.Collections.Concurrent;
using System.Text.Json;
using Avalonia.Threading;
using Vela.Contracts;

namespace Vela.Desktop.Plugins;

/// <summary>What an install check found: the manifest of a zip unpacked into a staging folder, or why it cannot be installed.</summary>
internal sealed record PluginInstallCandidate(string ZipPath, string? StagingDirectory, PluginManifest? Manifest, KernelResult Check,
    string? InstalledVersion, PluginStrings Strings, DependencySource Dependencies = DependencySource.None)
{
    internal bool NeedsNetwork => Dependencies == DependencySource.Network;
    internal bool CanInstall => Check.IsSuccess && Manifest is not null && StagingDirectory is not null;
    internal bool IsUpdate => InstalledVersion is not null;
    internal bool IsDowngrade => InstalledVersion is not null && Manifest is not null && PluginManifest.CompareVersions(Manifest.Version, InstalledVersion) < 0;
}

/// <summary>
/// The plugin core. Every plugin lives in one folder, &lt;user data&gt;\plugins\&lt;id&gt;\&lt;version&gt;-&lt;serial&gt;; the plugins the app
/// ships are preinstalled from the read-only seed (<see cref="Preinstall"/>) and are ordinary plugins afterwards. Operations run one
/// at a time off the UI thread; <see cref="Changed"/> is raised on the UI thread. One host per process (<see cref="Current"/>).
/// </summary>
internal sealed class PluginHost
{
    /// <summary>The order the seed is preinstalled in; other seed folders follow by id.</summary>
    internal static readonly string[] PreinstallOrder = ["snapmaker.space", "makerworld.library", "makerworld.web"];
    internal const string NoPluginsArgument = "--no-plugins";
    private static readonly char[] Separators = ['\\', '/'];

    internal static PluginHost? Current { get; set; }

    private readonly SemaphoreSlim operations = new(1, 1);
    private readonly object gate = new();
    private readonly List<PluginEntry> entries = [];
    // Process-wide like the interpreter: the log sink set at its start routes by package name.
    private static readonly ConcurrentDictionary<string, PluginInstance> packages = new(StringComparer.Ordinal);
    private readonly List<string> notices = [];
    // Process-wide: package names stay unique across hosts (tests start several on one interpreter).
    private static long instanceSerial;
    private Task? started;

    internal PluginHost(string installDirectory, string userDataDirectory, bool safeMode)
    {
        InstallDirectory = installDirectory;
        UserData = userDataDirectory;
        // The log tab never shows these folders.
        PluginLog.Roots[Path.GetFullPath(userDataDirectory)] = 0;
        PluginLog.Roots[Path.GetFullPath(installDirectory)] = 0;
        SafeMode = safeMode;
        PythonHome = PluginRuntime.FindHome(installDirectory);
        seed = PluginRuntime.FindSeed(installDirectory);
        State = new PluginStateStore(Path.Combine(userDataDirectory, "plugins.json"));
    }

    internal string InstallDirectory { get; }
    internal string UserData { get; }
    internal string PythonHome { get; init; } = "";
    /// <summary>The release platform plugins are checked against (plugin.json "platforms", D-PLG-007 9); tests set another.</summary>
    internal string? Platform { get; init; } = PluginRuntime.Current;
    private readonly string seed;
    internal string Seed => seed;
    internal string UserPlugins => Path.Combine(UserData, "plugins");
    internal string DataDirectory(string id) => Path.Combine(UserData, "plugin-data", id);
    internal PluginStateStore State { get; }

    private PluginStore? store;
    /// <summary>The online plugin list (D-PLG-007), made on first use; tests set one with a fake HTTP handler.</summary>
    internal PluginStore Store { get => store ??= new PluginStore(UserData); set => store = value; }
    /// <summary>Where the printer agents of plugins are registered; tests give each host its own.</summary>
    internal Vela.Application.Device.Agents.PrinterAgentRegistry Agents { get; init; } = Vela.Application.Device.Agents.PrinterAgentRegistry.Default;
    internal IPluginAgentUi? AgentUi { get; set; }
    /// <summary>Started with --no-plugins: no interpreter, nothing loaded.</summary>
    internal bool SafeMode { get; }
    internal string? RuntimeError { get; private set; }
    internal bool Started => started is { IsCompleted: true };
    internal Task WhenStarted => started ?? Task.CompletedTask;
    internal Func<KernelResult>? PythonStarter { get; set; }

    /// <summary>Raised on the UI thread after any change of the plugin list, a state or the home sources.</summary>
    internal event Action? Changed;

    internal IReadOnlyList<PluginEntry> Entries { get { lock (gate) return entries.ToArray(); } }

    internal PluginEntry? Find(string id) { lock (gate) return entries.FirstOrDefault(e => e.Id == id); }

    internal IReadOnlyList<PluginHomeSource> HomeSources
    {
        get
        {
            PluginEntry[] list;
            lock (gate) list = entries.ToArray();
            // One read of each instance: an operation on another thread may clear it meanwhile.
            return list.Select(e => (Entry: e, Instance: e.Instance, e.Status))
                .Where(x => x.Instance is { Retired: false } && x.Status == PluginStatus.Loaded)
                .OrderBy(x => x.Entry.Order)
                .ThenBy(x => x.Entry.Id, StringComparer.Ordinal)
                .SelectMany(x => x.Instance!.Manifest.HomeSources.Select(s => new PluginHomeSource(x.Instance!, s)))
                .ToArray();
        }
    }

    internal IReadOnlyList<PluginUi.PluginViewportButton> ViewportButtons
    {
        get
        {
            PluginEntry[] list;
            lock (gate) list = entries.ToArray();
            return list.Select(e => (Entry: e, Instance: e.Instance, e.Status))
                .Where(x => x.Instance is { Retired: false } && x.Status == PluginStatus.Loaded)
                .OrderBy(x => x.Entry.Order)
                .ThenBy(x => x.Entry.Id, StringComparer.Ordinal)
                .SelectMany(x => x.Instance!.Manifest.ViewportButtons.Select(s => new PluginUi.PluginViewportButton(x.Instance!, s)))
                .ToArray();
        }
    }

    /// <summary>Start-up notices for the top of the home page; taken once.</summary>
    internal IReadOnlyList<string> TakeNotices() { lock (gate) { var copy = notices.ToArray(); notices.Clear(); return copy; } }

    internal void RaiseChanged()
    {
        if (Dispatcher.UIThread.CheckAccess()) Changed?.Invoke();
        else Dispatcher.UIThread.Post(() => Changed?.Invoke());
    }

    // ---- start-up ----

    internal Task StartAsync() => started ??= Task.Run(async () =>
    {
        await operations.WaitAsync().ConfigureAwait(false);
        try { StartCore(); }
        catch (Exception ex) { Vela.Application.Diagnostics.AppLog.Error("plugins", "start-up failed: " + ex); }
        finally { operations.Release(); RaiseChanged(); }
    });

    private void StartCore()
    {
        foreach (var path in State.PendingDeletes)
            if (!IsVersionFolder(path) || PluginArchive.TryDelete(path)) State.RemovePendingDelete(path);
        PluginArchive.TryDelete(Path.Combine(UserPlugins, ".staging"));
        PluginArchive.TryDelete(Path.Combine(PluginDependencies.Root(this), ".staging"));
        PluginLog.SeedQuotas(Vela.Application.Diagnostics.AppLog.DirectoryPath);
        if (!SafeMode) Preinstall();
        if (!SafeMode) MigrateOldSignIns(UserData);
        Scan();
        if (SafeMode)
        {
            foreach (var e in Entries) e.Status = PluginStatus.Disabled;
            return;
        }
        var crashed = State.Loading;
        if (crashed is not null)
        {
            State.Set(crashed, r => { r.Enabled = false; r.Crashed = true; });
            State.SetLoading(null);
            if (Find(crashed) is { } entry)
            {
                entry.Enabled = false; entry.Crashed = true;
                entry.Log.Error(PluginLog.L("The app stopped while this plugin was loading last time; it was turned off."));
                lock (gate) notices.Add(string.Format(System.Globalization.CultureInfo.CurrentCulture,
                    LocalText.Get("Plugin {0} was turned off because the app stopped while loading it last time."), entry.Name));
            }
        }
        var python = PythonStarter?.Invoke() ?? PluginPython.Initialize(PythonHome, Sink);
        if (!python.IsSuccess)
        {
            RuntimeError = python.Message;
            Vela.Application.Diagnostics.AppLog.Error("plugins", "Python: " + python.Message);
            foreach (var e in Entries.Where(e => e.Manifest is not null))
            {
                e.Status = PluginStatus.Error; e.ErrorCode = python.ErrorCode; e.Error = LocalText.Get("The plugin runtime could not start.");
                e.Log.Error(PluginLog.L("The plugin runtime could not start."), python.Message ?? "Python could not start.");
            }
            return;
        }
        foreach (var e in Entries)
            if (e.Manifest is not null && e.Enabled) Load(e, e.Directory);
            else if (e.Manifest is not null) e.Status = PluginStatus.Disabled;
    }

    /// <summary>The removed built-in sources' sign-in files and the plugin data folders that take them over.</summary>
    internal static readonly (string Old, string Plugin)[] OldSignIns = [("snapmaker-account.bin", "snapmaker.space"), ("makerworld-account.bin", "makerworld.library")];
    internal const string SignInMigratedMarker = ".signin-migrated";

    /// <summary>
    /// Once (a marker in plugin-data): the sign-in of a removed built-in source is copied to its plugin when it has none. The old file
    /// stays; without the marker a sign-out in the plugin would be undone at the next start.
    /// </summary>
    internal static void MigrateOldSignIns(string userData)
    {
        var data = Path.Combine(userData, "plugin-data");
        var marker = Path.Combine(data, SignInMigratedMarker);
        try
        {
            if (File.Exists(marker)) return;
            foreach (var (old, id) in OldSignIns)
            {
                var from = Path.Combine(userData, old);
                var to = Path.Combine(data, id, "account.bin");
                try
                {
                    if (!File.Exists(from) || File.Exists(to)) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                    File.Copy(from, to, overwrite: false);
                    Vela.Application.Diagnostics.AppLog.Info("plugins", "sign-in of the old " + old + " copied to plugin " + id);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { Vela.Application.Diagnostics.AppLog.Warning("plugins", "sign-in of " + old + " not copied to " + id + ": " + ex.Message); }
            }
            Directory.CreateDirectory(data);
            File.WriteAllText(marker, "D-PLG-005: old home sign-ins copied once");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { Vela.Application.Diagnostics.AppLog.Warning("plugins", "sign-in migration marker: " + ex.Message); }
    }

    private void Scan()
    {
        var found = new List<PluginEntry>();
        if (Directory.Exists(UserPlugins))
            foreach (var idDir in Directory.EnumerateDirectories(UserPlugins).Order(StringComparer.Ordinal))
            {
                var id = Path.GetFileName(idDir);
                if (id.StartsWith('.')) continue;
                foreach (var v in Directory.EnumerateDirectories(idDir))
                    if (SerialOf(v) is { } serial) State.RaiseCounter(serial);
                var record = State.Get(id);
                var directory = CurrentVersion(record, idDir) ?? LatestVersion(idDir);
                // plugin.json straight in the <id> folder (put there by hand): moved into a version folder first, so an
                // update or uninstall only ever deletes version folders, never the <id> folder that holds a newer one.
                if (directory is not null && !IsVersionFolder(directory)) directory = MoveIntoVersionFolder(idDir);
                if (directory is null) continue;
                var entry = new PluginEntry(id, directory);
                ReadManifest(entry);
                if (record is null)
                {
                    // Put straight into the plugin folder: not turned on by itself; asked once.
                    State.Set(id, r => { r.Enabled = false; r.Directory = directory; r.InstalledAt = DateTime.Now.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture); });
                    record = State.Get(id);
                    lock (gate) notices.Add(string.Format(System.Globalization.CultureInfo.CurrentCulture,
                        LocalText.Get("New plugin {0} found in the plugin folder. It is off; turn it on in Plugins."), entry.Name));
                }
                entry.Enabled = record!.Enabled;
                entry.Crashed = record.Crashed;
                entry.InstalledAt = record.InstalledAt;
                if (record.Order is null && SerialOf(directory) is { } first) { State.Set(id, r => r.Order = first); record.Order = first; }
                entry.Order = record.Order ?? long.MaxValue;
                if (record.RestartVersion is not null) State.Set(id, r => r.RestartVersion = null);
                found.Add(entry);
            }
        lock (gate) { entries.Clear(); entries.AddRange(found); }
    }

    private string? CurrentVersion(PluginRecord? record, string idDirectory) =>
        record?.Directory is { } d && Directory.Exists(d) && IsVersionFolder(d) && IsInside(d, idDirectory) ? d : null;

    internal IReadOnlyList<string> SeedIds()
    {
        try
        {
            if (!Directory.Exists(Seed)) return [];
            return Directory.EnumerateDirectories(Seed).Select(Path.GetFileName).OfType<string>()
                .Where(n => n.Length > 0 && !n.StartsWith('.') && File.Exists(Path.Combine(Seed, n, PluginManifest.FileName)))
                .OrderBy(n => Array.IndexOf(PreinstallOrder, n) is var i and >= 0 ? i : PreinstallOrder.Length).ThenBy(n => n, StringComparer.Ordinal).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Vela.Application.Diagnostics.AppLog.Warning("plugins", "preinstalled plugins not read: " + ex.Message);
            return [];
        }
    }

    /// <summary>
    /// Start-up, before anything loads: a seed plugin that is not installed and was never uninstalled by the user is installed into a
    /// new version folder; one older than a newer seed is upgraded (enabled state kept); otherwise left alone.
    /// </summary>
    private void Preinstall()
    {
        foreach (var id in SeedIds())
        {
            // One seed that fails (or whose dependency install runs past the limit) never stops the others or the start.
            try { PreinstallOne(id); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException or InvalidOperationException or System.ComponentModel.Win32Exception)
            { Vela.Application.Diagnostics.AppLog.Warning("plugins", "preinstalled plugin " + id + " not installed (tried again at the next start): " + ex.Message); }
        }
    }

    private void PreinstallOne(string id)
    {
        var source = Path.Combine(Seed, id);
        var read = PluginManifest.Load(source);
        if (!read.IsSuccess || read.Value is not { } seed || seed.Id != id)
        {
            Vela.Application.Diagnostics.AppLog.Warning("plugins", "preinstalled plugin " + id + " skipped: its plugin.json is not valid. " + read.Message);
            return;
        }
        var idDir = Path.Combine(UserPlugins, id);
        // A lost or older plugins.json must never hand out a folder name already on disk.
        if (Directory.Exists(idDir))
            foreach (var v in Directory.EnumerateDirectories(idDir))
                if (SerialOf(v) is { } serial) State.RaiseCounter(serial);
        var record = State.Get(id);
        if (record?.UserRemoved == true) return;   // uninstalled by the user: never back by itself, never upgraded
        var installed = CurrentVersion(record, idDir) ?? (Directory.Exists(idDir) ? LatestVersion(idDir) : null);
        var today = DateTime.Now.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        if (installed is not null)
        {
            var newSeed = record?.SeedVersion is not { } applied || PluginManifest.CompareVersions(seed.Version, applied) > 0;
            if (!newSeed || record is null) return;   // record null: put there by hand, Scan asks about it
            var current = PluginManifest.Load(installed).Value?.Version;
            if (current is not null && PluginManifest.CompareVersions(seed.Version, current) <= 0 || !IsVersionFolder(installed))
            {
                State.Set(id, r => r.SeedVersion = seed.Version);
                return;
            }
            var oldDependencies = DependencyDirectoryOf(id, installed);
            CopySeed(id, source, seed, (r, upgraded) => { r.Directory = upgraded; r.InstalledAt = today; r.SeedVersion = seed.Version; r.Preinstalled = true; r.RestartVersion = null; });
            foreach (var folder in new[] { installed, oldDependencies }.OfType<string>()) { State.AddPendingDelete(folder); CollectDirectory(folder); }
            Vela.Application.Diagnostics.AppLog.Info("plugins", "preinstalled plugin " + id + " upgraded from " + current + " to " + seed.Version);
            return;
        }
        var target = CopySeed(id, source, seed, (r, created) =>
        {
            if (record is null) r.Enabled = true;
            r.Directory = created; r.InstalledAt = today; r.Preinstalled = true; r.SeedVersion = seed.Version; r.UserRemoved = false; r.RestartVersion = null;
            r.Order ??= SerialOf(created);
        });
        Vela.Application.Diagnostics.AppLog.Info("plugins", "preinstalled plugin " + id + " " + seed.Version + " installed into " + target);
    }

    /// <summary>Copies a seed folder into a new version folder (staging folder, one rename at the end); its dependencies are installed
    /// first. <paramref name="publish"/> changes its plugins.json record together with dropping both folders from the pending deletes
    /// in one write, so a crash or failure before it leaves nothing a later start takes for installed.</summary>
    private string CopySeed(string id, string source, PluginManifest seed, Action<PluginRecord, string> publish)
    {
        string? dependencyStaging = null;
        if (seed.Dependencies.Count > 0)
        {
            using var limit = new CancellationTokenSource(DependencyTimeLimit);
            var wheels = PluginDependencies.WheelsOf(source);
            var from = PluginDependencies.SourceAsync(this, seed.Dependencies, wheels, limit.Token).GetAwaiter().GetResult();
            var outcome = PluginDependencies.InstallAsync(this, seed.Dependencies, wheels, from == DependencySource.Wheels, null, limit.Token).GetAwaiter().GetResult();
            if (!outcome.Result.IsSuccess || outcome.Staging is null)
            {
                if (outcome.Staging is not null) PluginArchive.TryDelete(outcome.Staging);
                throw new IOException("its dependencies could not be installed: " + outcome.Result.Message + "\n" + outcome.Output);
            }
            dependencyStaging = outcome.Staging;
        }
        string? staging = null;
        var idDir = Path.Combine(UserPlugins, id);
        var target = Path.Combine(idDir, seed.Version + "-" + State.NextInstallSerial().ToString(System.Globalization.CultureInfo.InvariantCulture));
        var dependencies = dependencyStaging is null ? null : PluginDependencies.FolderFor(this, id, target);
        var guarded = new[] { target, dependencies }.OfType<string>().ToArray();
        try
        {
            staging = StageSeed(source);
            if (!State.AddPendingDeletes(guarded)) throw new IOException("plugins.json could not be written.");
            if (dependencies is not null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(dependencies)!);
                Directory.Move(dependencyStaging!, dependencies);
                dependencyStaging = null;
            }
            Directory.CreateDirectory(idDir);
            Directory.Move(staging, target);
            staging = null;
            if (!State.Publish(id, r => publish(r, target), guarded)) throw new IOException("plugins.json could not be written.");
            return target;
        }
        catch
        {
            if (staging is not null) PluginArchive.TryDelete(staging);
            if (dependencyStaging is not null) PluginArchive.TryDelete(dependencyStaging);
            foreach (var folder in guarded) if (!Directory.Exists(folder) || PluginArchive.TryDelete(folder)) State.RemovePendingDelete(folder);
            throw;
        }
    }

    /// <summary>How long the import of a plugin's entry module may take before the plugin is marked as failed.</summary>
    internal static TimeSpan LoadTimeout { get; set; } = TimeSpan.FromSeconds(30);

    internal static TimeSpan DependencyTimeLimit { get; set; } = TimeSpan.FromMinutes(3);

    private string StageSeed(string source)
    {
        var staging = Path.Combine(UserPlugins, ".staging", Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(staging);
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).ToArray())
            {
                var relative = Path.GetRelativePath(source, file);
                if (relative.EndsWith(".pyc", StringComparison.OrdinalIgnoreCase)
                    || (Path.DirectorySeparatorChar + relative).Contains(Path.DirectorySeparatorChar + "__pycache__" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
                var target = Path.Combine(staging, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target);
            }
            return staging;
        }
        catch
        {
            PluginArchive.TryDelete(staging);
            throw;
        }
    }

    private static long? SerialOf(string versionDirectory)
    {
        var name = Path.GetFileName(versionDirectory);
        var dash = name.LastIndexOf('-');
        return dash > 0 && long.TryParse(name[(dash + 1)..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : null;
    }

    private string? LatestVersion(string idDirectory)
    {
        var pending = State.PendingDeletes;
        var best = Directory.EnumerateDirectories(idDirectory).Where(d => File.Exists(Path.Combine(d, PluginManifest.FileName)) && SerialOf(d) is not null
                && !pending.Contains(Path.GetFullPath(d), StringComparer.OrdinalIgnoreCase))
            .OrderByDescending(d => SerialOf(d)).FirstOrDefault();
        return best ?? (File.Exists(Path.Combine(idDirectory, PluginManifest.FileName)) ? idDirectory : null);
    }

    internal bool IsVersionFolder(string path)
    {
        try
        {
            var full = Path.GetFullPath(path).TrimEnd(Separators);
            var id = Path.GetDirectoryName(full);
            var root = id is null ? null : Path.GetDirectoryName(id);
            return id is not null && SerialOf(full) is not null && !Path.GetFileName(id).StartsWith('.')
                && (string.Equals(root, Path.GetFullPath(UserPlugins).TrimEnd(Separators), StringComparison.OrdinalIgnoreCase)
                    || string.Equals(root, Path.GetFullPath(PluginDependencies.Root(this)).TrimEnd(Separators), StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    internal string? DependencyDirectoryOf(string id, string versionDirectory)
    {
        if (!IsVersionFolder(versionDirectory) || !IsInside(versionDirectory, UserPlugins)) return null;
        var folder = PluginDependencies.FolderFor(this, id, versionDirectory);
        return Directory.Exists(folder) ? folder : null;
    }

    /// <summary>A fingerprint of a plugin folder's code: names, sizes and times of every file except layouts and pages
    /// (*.xml, *.html, *.css): a reload with the same fingerprint only redraws the layouts.</summary>
    internal static string CodePrint(string directory)
    {
        try
        {
            var files = Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                .Where(f => !(f.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".html", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".css", StringComparison.OrdinalIgnoreCase)))
                .Where(f => !f.Contains(Path.DirectorySeparatorChar + "__pycache__" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                .Order(StringComparer.OrdinalIgnoreCase)
                .Select(f => { var i = new FileInfo(f); return Path.GetRelativePath(directory, f) + "|" + i.Length + "|" + i.LastWriteTimeUtc.Ticks; });
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join("\n", files))));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Guid.NewGuid().ToString("N"); }
    }

    private string? MoveIntoVersionFolder(string idDirectory)
    {
        var manifest = PluginManifest.Load(idDirectory);
        var version = manifest.Value?.Version ?? "0.0.0";
        var target = Path.Combine(idDirectory, version + "-" + State.NextInstallSerial().ToString(System.Globalization.CultureInfo.InvariantCulture));
        // Whole-folder renames only (each all or nothing): <id> -> .moving-<id>-<guid> -> <id>\<version>-<serial>. A failure renames it back;
        // a crash in between leaves the plugin in the .moving folder (never deleted by the app).
        var moving = Path.Combine(UserPlugins, ".moving-" + Path.GetFileName(idDirectory) + "-" + Guid.NewGuid().ToString("N")[..8]);
        try { Directory.Move(idDirectory, moving); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Vela.Application.Diagnostics.AppLog.Warning("plugins", "could not move " + idDirectory + " into a version folder: " + ex.Message);
            return null;
        }
        try
        {
            Directory.CreateDirectory(idDirectory);
            Directory.Move(moving, target);
            return target;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Vela.Application.Diagnostics.AppLog.Warning("plugins", "could not move " + idDirectory + " into a version folder: " + ex.Message);
            try
            {
                if (Directory.Exists(idDirectory) && !Directory.EnumerateFileSystemEntries(idDirectory).Any()) Directory.Delete(idDirectory);
                Directory.Move(moving, idDirectory);
            }
            catch (Exception again) when (again is IOException or UnauthorizedAccessException)
            { Vela.Application.Diagnostics.AppLog.Warning("plugins", "plugin left in " + moving + ": " + again.Message); }
            return null;
        }
    }

    private static bool IsInside(string path, string folder)
    {
        var full = Path.GetFullPath(path).TrimEnd(Separators);
        var root = Path.GetFullPath(folder).TrimEnd(Separators) + Path.DirectorySeparatorChar;
        return full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || string.Equals(full + Path.DirectorySeparatorChar, root, StringComparison.OrdinalIgnoreCase);
    }

    private static void ReadManifest(PluginEntry entry)
    {
        var read = PluginManifest.Load(entry.Directory);
        if (!read.IsSuccess || read.Value is null)
        {
            entry.Manifest = null; entry.Status = PluginStatus.Error; entry.ErrorCode = read.ErrorCode;
            entry.Error = LocalText.Get("The plugin's plugin.json is not valid.");
            entry.Log.Error(PluginLog.L("plugin.json is not valid."), read.Message);
            return;
        }
        if (read.Value.Id != entry.Id)
        {
            entry.Manifest = null; entry.Status = PluginStatus.Error; entry.ErrorCode = ErrorCode.ConfigurationInvalid;
            entry.Error = LocalText.Get("The plugin's plugin.json is not valid.");
            entry.Log.Error(PluginLog.L("plugin.json is not valid."), "its id " + read.Value.Id + " differs from the folder name " + entry.Id + ".");
            return;
        }
        entry.Manifest = read.Value;
        entry.Strings = PluginStrings.Load(entry.Directory, read.Value, entry.Log);
    }

    private static void Sink(string package, string level, string text)
    {
        var log = packages.TryGetValue(package, out var instance) ? instance.Entry.Log : null;
        var parsed = level switch { "error" => PluginLogLevel.Error, "warning" => PluginLogLevel.Warning, _ => PluginLogLevel.Info };
        if (log is not null) log.Write(parsed, text);
        else Vela.Application.Diagnostics.AppLog.Write(parsed switch { PluginLogLevel.Error => Vela.Application.Diagnostics.AppLogLevel.Error,
            PluginLogLevel.Warning => Vela.Application.Diagnostics.AppLogLevel.Warning, _ => Vela.Application.Diagnostics.AppLogLevel.Info }, "plugins", text);
    }

    // ---- instances ----

    /// <summary>Loads a new instance from <paramref name="directory"/> under the safe-mode marker. True when it loaded.</summary>
    private bool Load(PluginEntry entry, string directory)
    {
        var manifest = PluginManifest.Load(directory);
        if (!manifest.IsSuccess || manifest.Value is null || manifest.Value.Id != entry.Id)
        {
            Fail(entry, manifest.IsSuccess ? ErrorCode.ConfigurationInvalid : manifest.ErrorCode, PluginLog.L("The plugin's plugin.json is not valid."),
                manifest.Message ?? "plugin.json id does not match.");
            return false;
        }
        if (!RunsHere(manifest.Value, directory))
        {
            Fail(entry, ErrorCode.Unsupported, PluginLog.L("This plugin is not available on {0}.", PluginRuntime.SystemName(Platform)), NotHere(manifest.Value));
            return false;
        }
        if (!PluginPython.Ready)
        {
            Fail(entry, ErrorCode.NativeUnavailable, PluginLog.L("The plugin runtime could not start."), RuntimeError ?? "Python is not running.");
            return false;
        }
        var strings = PluginStrings.Load(directory, manifest.Value, entry.Log);
        var instance = new PluginInstance(entry, Interlocked.Increment(ref instanceSerial), directory, manifest.Value, strings);
        entry.Status = PluginStatus.Loading;
        packages[instance.Package] = instance;
        State.SetLoading(entry.Id);
        instance.DependencyDirectory = DependencyDirectoryOf(entry.Id, directory);
        instance.CodePrint = CodePrint(directory);
        // The import runs on a thread of its own with a time limit: an entry module that never returns marks the plugin as failed instead
        // of blocking every plugin operation. Its import keeps running (a Python thread cannot be stopped); once it returns, it is unloaded.
        var importing = Task.Factory.StartNew(() => PluginPython.Call("load", instance.Package, directory, manifest.Value.Entry ?? "", instance.DependencyDirectory ?? ""),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        bool returned;
        try { returned = importing.Wait(LoadTimeout); }
        finally { State.SetLoading(null); }
        if (!returned)
        {
            entry.DependenciesImported |= instance.DependencyDirectory is not null;
            Fail(entry, ErrorCode.ImportFailed, PluginLog.L("Loading the plugin took too long."),
                "the import of " + (manifest.Value.Entry ?? "") + " did not return within " + LoadTimeout.TotalSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture) + " s.");
            _ = importing.ContinueWith(_ =>
            {
                PluginPython.Call("unload", instance.Package, "");
                packages.TryRemove(instance.Package, out PluginInstance? _);
                Vela.Application.Diagnostics.AppLog.Info("plugins", "late import of " + instance.Package + " returned and was unloaded");
            }, TaskScheduler.Default);
            return false;
        }
        var answer = importing.Result;
        // The import may have imported its packages even when it then failed: they stay in this run.
        if (instance.DependencyDirectory is not null) entry.DependenciesImported = true;
        if (!answer.Ok)
        {
            packages.TryRemove(instance.Package, out _);
            Fail(entry, answer.Code, PluginLog.L("The plugin could not be loaded."), answer.Detail + (answer.Trace.Length > 0 ? "\n" + answer.Trace : ""));
            return false;
        }
        var handlers = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        if (answer.Value.ValueKind == JsonValueKind.Object && answer.Value.TryGetProperty("components", out var components) && components.ValueKind == JsonValueKind.Object)
            foreach (var c in components.EnumerateObject())
                handlers[c.Name] = c.Value.ValueKind == JsonValueKind.Array ? c.Value.EnumerateArray().Select(k => k.GetString() ?? "").ToArray() : [];
        instance.Handlers = handlers;
        string[] Layouts(string name) => answer.Value.ValueKind == JsonValueKind.Object && answer.Value.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(k => k.GetString() ?? "").Where(k => k.Length > 0).ToArray() : [];
        instance.Pages = Layouts("pages");
        instance.Dialogs = Layouts("dialogs");
        foreach (var name in handlers.Keys.Where(k => manifest.Value.HomeSources.All(s => s.Id != k) && manifest.Value.ViewportButtons.All(b => b.Id != k)))
            entry.Log.Warning(PluginLog.L("Handlers are registered for a component that plugin.json does not declare."), name);
        // A layout source needs its @page class and a layout without errors (problems go to the log with file and line).
        foreach (var source in manifest.Value.HomeSources.Where(s => s.UsesLayoutEngine))
        {
            string? why = null;
            if (!instance.Pages.Contains(source.Layout, StringComparer.Ordinal)) why = "component " + source.Id + " uses layout " + source.Layout + " but no @page(\"" + source.Layout + "\") class is registered.";
            else if (PluginUi.UiPageHost.Read(this, instance, source.Layout) is { } document && (!document.Ok || document.Root!.Name != "Page"))
                why = "component " + source.Id + ": layout " + source.Layout + (document.Ok ? " is not a <Page>." : " has errors (above).");
            if (why is null) continue;
            PluginPython.Call("unload", instance.Package, "");
            packages.TryRemove(instance.Package, out _);
            Fail(entry, ErrorCode.ConfigurationInvalid, PluginLog.L("The plugin could not be loaded."), why);
            return false;
        }
        // A source whose own take rules have no second step would swallow those clicks.
        if (manifest.Value.HomeSources.FirstOrDefault(s => s.Links.Take.Count > 0 && !s.Links.Standard && !instance.Has(s.Id, "link")) is { } orphan)
        {
            PluginPython.Call("unload", instance.Package, "");
            packages.TryRemove(instance.Package, out _);
            Fail(entry, ErrorCode.ConfigurationInvalid, PluginLog.L("The plugin could not be loaded."),
                "component " + orphan.Id + " has take rules but no @on_link(\"" + orphan.Id + "\") handler.");
            return false;
        }
        // Printer agents: every declared one needs its @printer_agent class and a free agent id.
        var agentIds = answer.Value.ValueKind == JsonValueKind.Object && answer.Value.TryGetProperty("printer_agents", out var agentList) && agentList.ValueKind == JsonValueKind.Array
            ? agentList.EnumerateArray().Select(k => k.GetString() ?? "").Where(k => k.Length > 0).ToArray() : [];
        var attached = PluginPrinterAgents.Attach(this, instance, agentIds);
        if (!attached.IsSuccess)
        {
            PluginPython.Call("unload", instance.Package, "");
            packages.TryRemove(instance.Package, out _);
            Fail(entry, attached.ErrorCode, PluginLog.L("The plugin could not be loaded."), attached.Message ?? "printer agent");
            return false;
        }
        entry.Manifest = manifest.Value;
        entry.Strings = strings;
        entry.Directory = directory;
        entry.Instance = instance;
        entry.Status = PluginStatus.Loaded;
        entry.ErrorCode = ErrorCode.Success; entry.Error = null;
        entry.Log.Info(PluginLog.L("Loaded {0}", manifest.Value.Version), "loaded " + manifest.Value.Version + " from " + directory + " as " + instance.Package);
        if (instance.DependencyDirectory is { } deps)
        {
            // First come, first served: a package another plugin already imported stays the one in use.
            var conflicts = PluginPython.Call("dependency_conflicts", deps);
            if (conflicts.Ok && conflicts.Value.ValueKind == JsonValueKind.Array && conflicts.Value.GetArrayLength() > 0)
                entry.Log.Warning(PluginLog.L("Some dependencies were already loaded by another plugin; those versions are used."), string.Join(", ", conflicts.Value.EnumerateArray().Select(c => c.GetString())));
        }
        return true;
    }

    /// <summary>The log / card detail of a plugin that excludes this platform.</summary>
    private string NotHere(PluginManifest m) => m.Platforms is null
        ? "plugin.json has no platforms and the package carries Windows program files (.exe/.dll); this app: " + (Platform ?? "none") + "."
        : "plugin.json platforms: " + string.Join(", ", m.Platforms) + "; this app: " + (Platform ?? "none") + ".";

    /// <summary>Whether the plugin in <paramref name="directory"/> runs on this system: its plugin.json platforms, and for a plugin without
    /// them (every release before D-PLG-007 9) on a system other than Windows, no Windows program files in the package. The releases of
    /// bambu-lan before 1.0.2 and ai-assistant before 0.4.13 carry bambu-bridge.exe / slicer-ai.exe and no platforms: the Online plugins
    /// page still lists them, the install refuses them with the plain message instead of installing a plugin that cannot start.</summary>
    internal bool RunsHere(PluginManifest m, string directory)
    {
        if (!m.RunsOn(Platform)) return false;
        if (m.Platforms is not null || Platform == PluginRuntime.WinX64) return true;
        try
        {
            return !Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Any(f =>
                (f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                && !f.Contains(Path.DirectorySeparatorChar + "python-packages" + Path.DirectorySeparatorChar, StringComparison.Ordinal));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    private static void Fail(PluginEntry entry, ErrorCode code, LogText text, string detail)
    {
        entry.Status = PluginStatus.Error; entry.ErrorCode = code == ErrorCode.Success ? ErrorCode.InternalError : code; entry.Error = text.Render();
        entry.Log.Error(text, detail);
    }

    /// <summary>Cancels every call of the running instance and removes its sources at once; its modules leave sys.modules once its last
    /// call has ended, and version folders registered for deletion go once nothing uses them (<see cref="CollectDirectory"/>).</summary>
    private void Retire(PluginEntry entry)
    {
        if (entry.Instance is not { } instance) return;
        // Its printer agents leave first: the plugin's stop ends their threads and processes while its code is still loaded.
        PluginPrinterAgents.Detach(this, instance);
        entry.Instance = null;
        if (entry.Status == PluginStatus.Loaded) entry.Status = PluginStatus.Disabled;
        instance.Retire(stopping: () => CallUnloadHook(instance, UnloadHookTimeout), idle: () => _ = Task.Run(() =>
        {
            // Its dependency folder leaves the search path once no other instance uses it (counted per package by slicer._runtime).
            var answer = PluginPython.Call("unload", instance.Package, "");
            if (!answer.Ok) entry.Log.Warning(PluginLog.L("The plugin was not fully unloaded."), answer.Detail);
            packages.TryRemove(instance.Package, out _);
            if (State.PendingDeletes.Contains(Path.GetFullPath(instance.Directory), StringComparer.OrdinalIgnoreCase)) CollectDirectory(instance.Directory);
            if (instance.DependencyDirectory is { } deps && State.PendingDeletes.Contains(Path.GetFullPath(deps), StringComparer.OrdinalIgnoreCase)) CollectDirectory(deps);
        }));
    }

    /// <summary>How long the plugin's on_unload may take before the unload goes on without it.</summary>
    internal static TimeSpan UnloadHookTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>The app quits: how long all plugins' on_unload together may hold up the exit.</summary>
    internal static TimeSpan ExitHookBudget { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>The plugin's optional on_unload() (a function of its entry module): it ends the processes and threads it started
    /// while its code is still loaded. Runs on a Python thread of its own (slicer._runtime.before_unload); an error or a hook that
    /// does not return within <paramref name="timeout"/> is logged and the unload goes on.</summary>
    private static void CallUnloadHook(PluginInstance instance, TimeSpan timeout)
    {
        if (!PluginPython.Ready) return;
        var answer = PluginPython.Call("before_unload", instance.Package, timeout.TotalSeconds);
        if (!answer.Ok) instance.Entry.Log.Warning(PluginLog.L("The plugin did not stop cleanly."), answer.Detail + (answer.Trace.Length > 0 ? "\n" + answer.Trace.TrimEnd() : ""));
        else if (answer.Value.ValueKind == JsonValueKind.True) instance.Entry.Log.Detail("on_unload ran");
    }

    /// <summary>The app quits: every loaded plugin's on_unload runs (all at once, the exit waits at most <see cref="ExitHookBudget"/>
    /// whatever happens, also when a plugin holds the interpreter). The interpreter is not shut down; the process ends after this.</summary>
    internal async Task StopAtExitAsync()
    {
        var running = Entries.Select(e => e.Instance).OfType<PluginInstance>().Where(i => !i.Retired).ToArray();
        if (running.Length == 0 || !PluginPython.Ready) return;
        var budget = ExitHookBudget;
        var hooks = Task.WhenAll(running.Select(i => Task.Run(() => CallUnloadHook(i, budget))));
        try { await hooks.WaitAsync(budget + TimeSpan.FromMilliseconds(500)).ConfigureAwait(false); }
        catch (TimeoutException) { Vela.Application.Diagnostics.AppLog.Warning("plugins", "on_unload at exit did not finish in time"); }
    }

    /// <summary>Deletes a version folder registered in plugins.json once nothing uses it; a folder still held is deleted at the next start.</summary>
    private void CollectDirectory(string directory)
    {
        bool Same(string other) => string.Equals(Path.GetFullPath(other), Path.GetFullPath(directory), StringComparison.OrdinalIgnoreCase);
        if (!IsVersionFolder(directory)) { State.RemovePendingDelete(directory); return; }
        if (packages.Values.Any(p => Same(p.Directory) || p.DependencyDirectory is { } d && Same(d)) || Entries.Any(e => Same(e.Directory) || e.RestartDirectory is { } r && Same(r))) return;
        if (!PluginArchive.TryDelete(directory)) return;
        State.RemovePendingDelete(directory);
        // The <id> folder of an uninstalled plugin goes with its last version folder (never while it holds another one).
        var parent = Path.GetDirectoryName(Path.GetFullPath(directory).TrimEnd(Separators));
        try
        {
            if (parent is not null && IsInside(parent, UserPlugins) && Find(Path.GetFileName(parent)) is null
                && Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any())
                Directory.Delete(parent);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private async Task<T> Run<T>(Func<T> operation)
    {
        await operations.WaitAsync().ConfigureAwait(false);
        try { return await Task.Run(operation).ConfigureAwait(false); }
        finally { operations.Release(); RaiseChanged(); }
    }

    // ---- operations ----

    internal Task<KernelResult> SetEnabledAsync(string id, bool enabled) => Run(() =>
    {
        if (SafeMode) return new KernelResult(ErrorCode.Busy, "Safe mode: plugins are not loaded in this run.");
        if (Find(id) is not { Manifest: not null } entry) return new KernelResult(ErrorCode.InvalidArgument, "Unknown plugin.");
        State.Set(id, r => { r.Enabled = enabled; if (enabled) r.Crashed = false; });
        entry.Enabled = enabled;
        if (enabled) entry.Crashed = false;
        if (!enabled) { Retire(entry); entry.Status = PluginStatus.Disabled; entry.Log.Info(PluginLog.L("Turned off")); return new KernelResult(ErrorCode.Success); }
        if (entry.Instance is not null) return new KernelResult(ErrorCode.Success);
        return Load(entry, entry.Directory) ? new KernelResult(ErrorCode.Success) : new KernelResult(entry.ErrorCode, entry.Error);
    });

    /// <summary>A new instance from the same folder (new package name, fresh imports).</summary>
    internal Task<KernelResult> ReloadAsync(string id) => Run(() =>
    {
        if (SafeMode) return new KernelResult(ErrorCode.Busy, "Safe mode.");
        if (Find(id) is not { } entry) return new KernelResult(ErrorCode.InvalidArgument, "Unknown plugin.");
        // Only layouts changed: the views draw them again and the plugin's Python state stays.
        if (entry.Instance is { Retired: false } running && entry.Status == PluginStatus.Loaded && CodePrint(running.Directory) == running.CodePrint
            && PluginManifest.Load(running.Directory) is { IsSuccess: true } same && same.Value!.HomeSources.SequenceEqual(running.Manifest.HomeSources, HomeSourceSpec.SameLayout))
        {
            running.UiVersion++;
            entry.Log.Info(PluginLog.L("Layouts reloaded"), "layouts reloaded (the code did not change)");
            return new KernelResult(ErrorCode.Success);
        }
        Retire(entry);
        ReadManifest(entry);
        if (entry.Manifest is null) return new KernelResult(entry.ErrorCode, entry.Error);
        if (!entry.Enabled) { entry.Status = PluginStatus.Disabled; return new KernelResult(ErrorCode.Success); }
        return Load(entry, entry.Directory) ? new KernelResult(ErrorCode.Success) : new KernelResult(entry.ErrorCode, entry.Error);
    });

    /// <summary>Removes a user plugin at once; its version folder is deleted when its last call ends (or at the next start).
    /// <paramref name="keepData"/> false also deletes plugin-data\&lt;id&gt; (sign-in, cache).</summary>
    internal Task<KernelResult> UninstallAsync(string id, bool keepData) => Run(() =>
    {
        if (Find(id) is not { } entry) return new KernelResult(ErrorCode.InvalidArgument, "Unknown plugin.");
        var directory = entry.Directory;
        lock (gate) entries.Remove(entry);
        // A preinstalled plugin the user removed is never installed again by itself (only by "Restore preinstalled plugins").
        if (State.Get(id) is { Preinstalled: true } || SeedIds().Contains(id, StringComparer.Ordinal))
            State.Set(id, r => { r.UserRemoved = true; r.Directory = null; r.RestartVersion = null; r.Crashed = false; r.Enabled = false; });
        else State.Remove(id);
        State.AddPendingDelete(directory);
        var extra = new[] { entry.RestartDirectory, DependencyDirectoryOf(id, directory), entry.RestartDirectory is { } r ? DependencyDirectoryOf(id, r) : null }.OfType<string>().ToArray();
        foreach (var e in extra) State.AddPendingDelete(e);
        Retire(entry);
        CollectDirectory(directory);
        foreach (var e in extra) CollectDirectory(e);
        var idDirectory = Path.Combine(UserPlugins, id);
        try { if (Directory.Exists(idDirectory) && !Directory.EnumerateFileSystemEntries(idDirectory).Any()) Directory.Delete(idDirectory); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        if (!keepData) DeleteDataIfUnused(id);
        Vela.Application.Diagnostics.AppLog.Info("plugins", "uninstalled " + id + (keepData ? " (data kept)" : ""));
        return new KernelResult(ErrorCode.Success);
    });

    /// <summary>Deletes plugin-data\&lt;id&gt; unless the id was installed again; files still held by a closing web view stay (retried
    /// by <see cref="ViewReleased"/>).</summary>
    private readonly HashSet<string> dataToDelete = new(StringComparer.Ordinal);

    private readonly Dictionary<string, int> openViews = new(StringComparer.Ordinal);

    private void DeleteDataIfUnused(string id)
    {
        lock (gate)
        {
            if (Find(id) is not null) { dataToDelete.Remove(id); return; }
            // Web views of the plugin still closing: their finished downloads in plugin-data are moved out first.
            if (openViews.GetValueOrDefault(id) > 0) { dataToDelete.Add(id); return; }
        }
        var folder = DataDirectory(id);
        var complete = true;
        try
        {
            if (Directory.Exists(folder))
                foreach (var item in Directory.EnumerateFileSystemEntries(folder).ToArray())
                {
                    if (Directory.Exists(item) && string.Equals(Path.GetFileName(item), "downloads", StringComparison.OrdinalIgnoreCase))
                    {
                        // A download folder that still holds files was kept on purpose (its file could not be saved): it stays.
                        foreach (var work in Directory.EnumerateDirectories(item).ToArray())
                            if (!Directory.EnumerateFiles(work, "*", SearchOption.AllDirectories).Any()) complete &= PluginArchive.TryDelete(work);
                            else complete = false;
                        if (!Directory.EnumerateFileSystemEntries(item).Any()) complete &= PluginArchive.TryDelete(item);
                        continue;
                    }
                    if (Directory.Exists(item)) complete &= PluginArchive.TryDelete(item);
                    else { File.Delete(item); }
                }
            if (complete && Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { complete = false; Vela.Application.Diagnostics.AppLog.Warning("plugins", "plugin data of " + id + " not fully deleted: " + ex.Message); }
        lock (gate) { if (complete) dataToDelete.Remove(id); else dataToDelete.Add(id); }
    }

    internal void ViewOpened(string id) { lock (gate) openViews[id] = openViews.GetValueOrDefault(id) + 1; }

    internal void ViewReleased(string id)
    {
        bool pending;
        lock (gate)
        {
            var left = Math.Max(0, openViews.GetValueOrDefault(id) - 1);
            if (left == 0) openViews.Remove(id); else openViews[id] = left;
            pending = left == 0 && dataToDelete.Contains(id);
        }
        if (pending) _ = Run(() => { DeleteDataIfUnused(id); return 0; });
    }

    /// <summary>Install check, off the UI thread: unpacks into a staging folder and checks size, files, paths, plugin.json, api,
    /// component types and the entry.</summary>
    internal Task<PluginInstallCandidate> InspectAsync(string zipPath, CancellationToken ct) => Task.Run(() =>
    {
        var staging = Path.Combine(UserPlugins, ".staging", Guid.NewGuid().ToString("N"));
        PluginInstallCandidate Refuse(KernelResult why, PluginManifest? manifest = null)
        {
            PluginArchive.TryDelete(staging);
            return new(zipPath, null, manifest, why, null, PluginStrings.Empty);
        }
        if (SafeMode) return Refuse(new(ErrorCode.Busy, "Plugins are not loaded in safe mode."));
        try { if (!File.Exists(zipPath)) return Refuse(new(ErrorCode.IoError, "The file does not exist.")); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Refuse(new(ErrorCode.IoError, ex.Message)); }
        var extracted = PluginArchive.Extract(zipPath, staging, PluginArchive.PluginBytes, PluginArchive.PluginFiles, ct);
        if (!extracted.IsSuccess) return Refuse(new(extracted.ErrorCode, extracted.Message));
        return Candidate(zipPath, staging, ct);
    }, ct);

    /// <summary>The rest of the install check on an unpacked staging folder: plugin.json, the installed version, the dependency source.</summary>
    private PluginInstallCandidate Candidate(string origin, string staging, CancellationToken ct)
    {
        var manifest = PluginManifest.Load(staging);
        if (!manifest.IsSuccess || manifest.Value is not { } m)
        {
            PluginArchive.TryDelete(staging);
            return new(origin, null, null, new(manifest.ErrorCode, manifest.Message), null, PluginStrings.Empty);
        }
        if (!RunsHere(m, staging))
        {
            // Refused with the manifest kept: the card says which system it is for (plain text, not a code).
            var strings = PluginStrings.Load(staging, m, null);
            PluginArchive.TryDelete(staging);
            return new(origin, null, m, new(ErrorCode.Unsupported, NotHere(m)), null, strings);
        }
        var installed = Find(m.Id) is { Manifest: { } current } ? current.Version : Find(m.Id) is not null ? "?" : null;
        var source = PluginDependencies.SourceAsync(this, m.Dependencies, PluginDependencies.WheelsOf(staging), ct).GetAwaiter().GetResult();
        return new PluginInstallCandidate(origin, staging, m, new KernelResult(ErrorCode.Success), installed, PluginStrings.Load(staging, m, null), source);
    }

    /// <summary>The gear menu's "Restore preinstalled plugins": installs every seed plugin that is not installed and clears its
    /// "uninstalled by the user" mark. The result's message is the number restored.</summary>
    internal async Task<KernelResult> RestorePreinstalledAsync(CancellationToken ct = default)
    {
        if (SafeMode) return new KernelResult(ErrorCode.Busy, "Plugins are not loaded in safe mode.");
        var restored = 0;
        KernelResult? failure = null;
        foreach (var id in await Task.Run(SeedIds, ct).ConfigureAwait(false))
        {
            if (Find(id) is not null) continue;
            var candidate = await Task.Run(() =>
            {
                string staging;
                try { staging = StageSeed(Path.Combine(Seed, id)); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { return new PluginInstallCandidate(Path.Combine(Seed, id), null, null, new(ErrorCode.IoError, ex.Message), null, PluginStrings.Empty); }
                return Candidate(Path.Combine(Seed, id), staging, ct);
            }, ct).ConfigureAwait(false);
            if (candidate.Manifest?.Id != id) { Discard(candidate); failure ??= candidate.CanInstall ? new(ErrorCode.ConfigurationInvalid, "plugin.json id differs from the folder name " + id + ".") : candidate.Check; continue; }
            if (Find(id) is not null) { Discard(candidate); continue; }
            var result = await InstallAsync(candidate, null, ct).ConfigureAwait(false);
            if (!result.IsSuccess) { failure ??= result; continue; }
            State.Set(id, r => { r.Preinstalled = true; r.SeedVersion = candidate.Manifest!.Version; r.UserRemoved = false; });
            restored++;
        }
        Vela.Application.Diagnostics.AppLog.Info("plugins", "restored " + restored + " preinstalled plugin(s)" + (failure is null ? "" : "; failed: " + failure.Message));
        return failure ?? new KernelResult(ErrorCode.Success, restored.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    internal static void Discard(PluginInstallCandidate candidate)
    {
        if (candidate.StagingDirectory is { } staging) PluginArchive.TryDelete(staging);
    }

    /// <summary>The uv output of the last failed dependency install (the install card's "Copy details").</summary>
    internal string LastDependencyOutput { get; private set; } = "";

    internal Task<KernelResult> InstallAsync(PluginInstallCandidate candidate) => InstallAsync(candidate, null, CancellationToken.None);

    /// <summary>Installs the dependencies (uv, into a staging folder; <paramref name="progress"/> gets uv's lines), moves the staging
    /// folder into a new version folder and loads it, or updates the running plugin; a failed update brings the old version back. An
    /// update whose dependencies changed takes effect at the next start (<see cref="PluginEntry.RestartVersion"/>).</summary>
    internal Task<KernelResult> InstallAsync(PluginInstallCandidate candidate, IProgress<string>? progress, CancellationToken ct) => RunAsync(async () =>
    {
        LastDependencyOutput = "";
        if (!candidate.CanInstall) return new KernelResult(candidate.Check.ErrorCode, candidate.Check.Message);
        var manifest = candidate.Manifest!;
        string? dependencyStaging = null;
        if (manifest.Dependencies.Count > 0)
        {
            var wheels = PluginDependencies.WheelsOf(candidate.StagingDirectory!);
            var offline = candidate.Dependencies == DependencySource.Wheels;
            var installed = await PluginDependencies.InstallAsync(this, manifest.Dependencies, wheels, offline, progress, ct).ConfigureAwait(false);
            if (!installed.Result.IsSuccess)
            {
                Discard(candidate);
                LastDependencyOutput = installed.Output;
                Vela.Application.Diagnostics.AppLog.Warning("plugins", "dependencies of " + manifest.Id + " not installed (" + (offline ? "from its wheels" : "downloading") + "): "
                    + installed.Result.Message + "\n" + installed.Output);
                return new KernelResult(installed.Result.ErrorCode, (offline ? "" : DownloadFailedMessage) + installed.Result.Message);
            }
            dependencyStaging = installed.Staging;
        }
        var serial = State.NextInstallSerial();
        var idDirectory = Path.Combine(UserPlugins, manifest.Id);
        var target = Path.Combine(idDirectory, manifest.Version + "-" + serial.ToString(System.Globalization.CultureInfo.InvariantCulture));
        string? dependencies = null;
        try
        {
            Directory.CreateDirectory(idDirectory);
            Directory.Move(candidate.StagingDirectory!, target);
            if (dependencyStaging is not null)
            {
                dependencies = PluginDependencies.FolderFor(this, manifest.Id, target);
                Directory.CreateDirectory(Path.GetDirectoryName(dependencies)!);
                Directory.Move(dependencyStaging, dependencies);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Discard(candidate);
            if (dependencyStaging is not null) PluginArchive.TryDelete(dependencyStaging);
            if (Directory.Exists(target)) PluginArchive.TryDelete(target);
            return new KernelResult(ErrorCode.IoError, ex.Message);
        }
        void DropNew()
        {
            foreach (var folder in new[] { target, dependencies }.OfType<string>())
                if (!PluginArchive.TryDelete(folder) && Directory.Exists(folder)) State.AddPendingDelete(folder);
        }
        var today = DateTime.Now.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var existing = Find(manifest.Id);
        if (existing is null)
        {
            var entry = new PluginEntry(manifest.Id, target) { Manifest = manifest, Enabled = true, InstalledAt = today, Order = SerialOf(target) ?? long.MaxValue };
            lock (gate) { entries.Add(entry); dataToDelete.Remove(manifest.Id); }
            if (!Load(entry, target))
            {
                lock (gate) entries.Remove(entry);
                DropNew();
                return new KernelResult(entry.ErrorCode, entry.Error + " " + entry.Log.Lines.LastOrDefault()?.Text);
            }
            State.Set(manifest.Id, r => { r.Enabled = true; r.Directory = target; r.InstalledAt = today; r.Crashed = false; r.RestartVersion = null; r.UserRemoved = false; r.Order = SerialOf(target); });
            return new KernelResult(ErrorCode.Success);
        }
        var oldDirectory = existing.Directory;
        var oldDependencies = DependencyDirectoryOf(manifest.Id, oldDirectory);
        var wasRunning = existing.Instance is not null;
        if (existing.RestartDirectory is { } waiting)
        {
            // The running version is the one to keep again (plugins.json, pending deletes) before anything else can fail.
            State.Set(manifest.Id, r => { r.Directory = oldDirectory; r.RestartVersion = null; });
            foreach (var folder in new[] { oldDirectory, oldDependencies }.OfType<string>()) State.RemovePendingDelete(folder);
            existing.RestartDirectory = null; existing.RestartVersion = null;
            foreach (var folder in new[] { waiting, DependencyDirectoryOf(manifest.Id, waiting) }.OfType<string>()) { State.AddPendingDelete(folder); CollectDirectory(folder); }
        }
        var changed = !(existing.Manifest?.Dependencies ?? []).SequenceEqual(manifest.Dependencies, StringComparer.Ordinal)
            || !PluginDependencies.Resolved(oldDependencies).SequenceEqual(PluginDependencies.Resolved(dependencies), StringComparer.Ordinal);
        if (changed && (wasRunning || existing.DependenciesImported))
        {
            // One interpreter holds one copy of a package; the new version starts with the next run of the app.
            existing.RestartVersion = manifest.Version; existing.RestartDirectory = target;
            State.Set(manifest.Id, r => { r.Directory = target; r.InstalledAt = today; r.RestartVersion = manifest.Version; });
            State.AddPendingDelete(oldDirectory);
            if (oldDependencies is not null) State.AddPendingDelete(oldDependencies);
            existing.Log.Info(PluginLog.L("Update {0} installed; it takes effect after a restart.", manifest.Version), "update to " + manifest.Version + " installed into " + target + "; its dependencies changed, it takes effect after a restart");
            return new KernelResult(ErrorCode.Success, RestartMessage);
        }
        if (!existing.Enabled && !wasRunning)
        {
            // An update of a turned-off plugin only switches its folder; it stays off.
            existing.Directory = target; ReadManifest(existing); existing.Status = existing.Manifest is null ? PluginStatus.Error : PluginStatus.Disabled;
            State.Set(manifest.Id, r => { r.Directory = target; r.InstalledAt = today; r.RestartVersion = null; });
            foreach (var folder in new[] { oldDirectory, oldDependencies }.OfType<string>()) { State.AddPendingDelete(folder); CollectDirectory(folder); }
            return new KernelResult(ErrorCode.Success);
        }
        Retire(existing);
        if (Load(existing, target))
        {
            State.Set(manifest.Id, r => { r.Enabled = true; r.Directory = target; r.InstalledAt = today; r.Crashed = false; r.RestartVersion = null; });
            existing.Enabled = true; existing.InstalledAt = today;
            existing.Log.Info(PluginLog.L("Updated to {0}", manifest.Version), "updated to " + manifest.Version + " from " + target);
            foreach (var folder in new[] { oldDirectory, oldDependencies }.OfType<string>()) { State.AddPendingDelete(folder); CollectDirectory(folder); }
            return new KernelResult(ErrorCode.Success);
        }
        // The new version did not import: the old folder (and its dependency folder) is untouched, load it again.
        var why = new KernelResult(existing.ErrorCode, existing.Error + " " + existing.Log.Lines.LastOrDefault()?.Text);
        existing.Log.Warning(PluginLog.L("Update to {0} failed; the previous version is used again.", manifest.Version), "going back to " + oldDirectory);
        DropNew();
        existing.Directory = oldDirectory;
        ReadManifest(existing);
        if (existing.Manifest is not null && wasRunning) Load(existing, oldDirectory);
        return why;
    });

    /// <summary>The start of the message of a failed install that had to download its dependencies (the manager then says
    /// the plugin needs the internet for them).</summary>
    internal const string DownloadFailedMessage = "download: ";

    internal const string RestartMessage = "restart";

    /// <summary>Restart now: set by the manager's button; the app starts itself again after it has closed.</summary>
    internal static bool RestartRequested { get; set; }

    private async Task<T> RunAsync<T>(Func<Task<T>> operation)
    {
        await operations.WaitAsync().ConfigureAwait(false);
        try { return await Task.Run(operation).ConfigureAwait(false); }
        finally { operations.Release(); RaiseChanged(); }
    }

    // ---- calls ----

    /// <summary>
    /// One plugin call on a thread of its own (it may wait or run long). The caller stops waiting at once when <paramref name="ct"/>
    /// or the instance is cancelled, and every later request of the call is refused by its bridge.
    /// </summary>
    internal async Task<PythonAnswer> InvokeAsync(PluginInstance instance, string kind, string component, object info, object args,
        IPluginCallServices services, string? workDirectory, CancellationToken ct, IPluginUiServices? ui = null, PluginUi.PluginUiCall? uiCall = null)
    {
        if (!instance.TryEnter()) { uiCall?.MarkReturned(); return PythonAnswer.Failed(ErrorCode.Cancelled, "retired"); }
        CancellationTokenSource linked;
        try { linked = CancellationTokenSource.CreateLinkedTokenSource(instance.Life.Token, ct); }
        catch (ObjectDisposedException) { instance.Exit(); uiCall?.MarkReturned(); return PythonAnswer.Failed(ErrorCode.Cancelled, "retired"); }
        var bridge = new PluginCallBridge(instance, component, services, workDirectory, linked.Token, PluginUi.PluginSourceContext.For(instance, UserData), ui, uiCall);
        var infoJson = JsonSerializer.Serialize(info);
        var argsJson = JsonSerializer.Serialize(args);
        // Registered before the call starts; the source is disposed only after the call has returned and the registration is gone.
        var cancelled = new TaskCompletionSource<PythonAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = linked.Token.Register(() => cancelled.TrySetResult(PythonAnswer.Failed(ErrorCode.Cancelled, "cancelled")));
        var call = Task.Factory.StartNew(() =>
        {
            try { return PluginPython.Call("invoke", instance.Package, kind, component, infoJson, argsJson, bridge); }
            finally { instance.Exit(); }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var answer = await (await Task.WhenAny(call, cancelled.Task).ConfigureAwait(false)).ConfigureAwait(false);
        registration.Dispose();
        // An abandoned call still reads the token through its bridge: dispose once it has returned.
        _ = call.ContinueWith(_ => { linked.Dispose(); uiCall?.MarkReturned(); }, TaskScheduler.Default);
        if (!answer.Ok && answer.Code != ErrorCode.Cancelled)
            instance.Entry.Log.Error(PluginLog.L("The {0} handler of {1} failed (code {2}).", kind, component, (int)answer.Code), answer.Detail + (answer.Trace.Length > 0 ? "\n" + answer.Trace.TrimEnd() : ""));
        return answer;
    }
}
