using System.Text.Json;
using System.Text.Json.Serialization;

namespace Vela.Desktop.Plugins;

internal sealed class PluginRecord
{
    [JsonPropertyName("enabled")] public bool Enabled { get; set; }
    [JsonPropertyName("directory")] public string? Directory { get; set; }
    [JsonPropertyName("installedAt")] public string? InstalledAt { get; set; }
    /// <summary>Turned off by safe mode: the app stopped while loading it.</summary>
    [JsonPropertyName("crashed")] public bool Crashed { get; set; }
    /// <summary>An update whose dependencies changed waits for the next start: its version (Directory is the new folder).</summary>
    [JsonPropertyName("restartVersion")] public string? RestartVersion { get; set; }
    [JsonPropertyName("preinstalled")] public bool Preinstalled { get; set; }
    [JsonPropertyName("seedVersion")] public string? SeedVersion { get; set; }
    [JsonPropertyName("userRemoved")] public bool UserRemoved { get; set; }
    [JsonPropertyName("order")] public long? Order { get; set; }
}

/// <summary>plugins.json: enabled state, the install counter, the "loading X" marker of safe mode and the version folders to delete
/// at the next start. Written atomically.</summary>
internal sealed class PluginStateStore
{
    private sealed class Document
    {
        [JsonPropertyName("schema")] public int Schema { get; set; } = 1;
        [JsonPropertyName("installCounter")] public long InstallCounter { get; set; }
        [JsonPropertyName("loading")] public string? Loading { get; set; }
        [JsonPropertyName("plugins")] public Dictionary<string, PluginRecord> Plugins { get; set; } = new(StringComparer.Ordinal);
        [JsonPropertyName("pendingDeletes")] public List<string> PendingDeletes { get; set; } = [];
    }

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
    private readonly object gate = new();
    private readonly string path;
    private Document document;

    internal PluginStateStore(string path)
    {
        this.path = path;
        document = Read(path);
    }

    internal string FilePath => path;

    private static Document Read(string path)
    {
        try
        {
            if (!File.Exists(path)) return new();
            var read = JsonSerializer.Deserialize<Document>(File.ReadAllText(path), Options) ?? new();
            read.Plugins = new Dictionary<string, PluginRecord>(read.Plugins ?? new(), StringComparer.Ordinal);
            read.PendingDeletes ??= [];
            return read;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Vela.Application.Diagnostics.AppLog.Warning("plugins", "plugins.json unreadable, starting empty: " + ex.Message);
            return new();
        }
    }

    private bool Save()
    {
        try
        {
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(document, Options));
            File.Move(temp, path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Vela.Application.Diagnostics.AppLog.Warning("plugins", "plugins.json not written: " + ex.Message);
            return false;
        }
    }

    internal PluginRecord? Get(string id) { lock (gate) return document.Plugins.TryGetValue(id, out var r) ? Clone(r) : null; }

    internal void Set(string id, Action<PluginRecord> change)
    {
        lock (gate)
        {
            if (!document.Plugins.TryGetValue(id, out var record)) document.Plugins[id] = record = new PluginRecord();
            change(record);
            Save();
        }
    }

    /// <summary>Changes a record and drops <paramref name="kept"/> from the pending deletes in one write. False when plugins.json
    /// could not be written.</summary>
    internal bool Publish(string id, Action<PluginRecord> change, IReadOnlyCollection<string> kept)
    {
        lock (gate)
        {
            var before = document.Plugins.TryGetValue(id, out var old) ? Clone(old) : null;
            var pending = document.PendingDeletes.ToList();
            if (!document.Plugins.TryGetValue(id, out var record)) document.Plugins[id] = record = new PluginRecord();
            change(record);
            foreach (var folder in kept) document.PendingDeletes.RemoveAll(d => string.Equals(d, Path.GetFullPath(folder), StringComparison.OrdinalIgnoreCase));
            if (Save()) return true;
            if (before is null) document.Plugins.Remove(id); else document.Plugins[id] = before;
            document.PendingDeletes = pending;
            return false;
        }
    }

    internal bool AddPendingDeletes(IEnumerable<string> directories)
    {
        lock (gate)
        {
            foreach (var full in directories.Select(Path.GetFullPath))
                if (!document.PendingDeletes.Contains(full, StringComparer.OrdinalIgnoreCase)) document.PendingDeletes.Add(full);
            return Save();
        }
    }

    internal void Remove(string id) { lock (gate) { if (document.Plugins.Remove(id)) Save(); } }

    /// <summary>The next install serial (monotonic, never reused, also after an uninstall).</summary>
    internal long NextInstallSerial() { lock (gate) { var next = ++document.InstallCounter; Save(); return next; } }

    /// <summary>Keeps the counter above serials found on disk (a lost or older plugins.json must never reuse a folder name).</summary>
    internal void RaiseCounter(long seen) { lock (gate) if (seen > document.InstallCounter) { document.InstallCounter = seen; Save(); } }

    internal string? Loading { get { lock (gate) return document.Loading; } }

    internal void SetLoading(string? id) { lock (gate) { if (document.Loading == id) return; document.Loading = id; Save(); } }

    internal IReadOnlyList<string> PendingDeletes { get { lock (gate) return document.PendingDeletes.ToArray(); } }

    /// <summary>Registers an exact version folder for deletion at the next start (never an &lt;id&gt; folder).</summary>
    internal void AddPendingDelete(string directory)
    {
        lock (gate)
        {
            var full = Path.GetFullPath(directory);
            if (!document.PendingDeletes.Contains(full, StringComparer.OrdinalIgnoreCase)) { document.PendingDeletes.Add(full); Save(); }
        }
    }

    internal void RemovePendingDelete(string directory)
    {
        lock (gate) { if (document.PendingDeletes.RemoveAll(d => string.Equals(d, Path.GetFullPath(directory), StringComparison.OrdinalIgnoreCase)) > 0) Save(); }
    }

    private static PluginRecord Clone(PluginRecord r) => new() { Enabled = r.Enabled, Directory = r.Directory, InstalledAt = r.InstalledAt, Crashed = r.Crashed, RestartVersion = r.RestartVersion,
        Preinstalled = r.Preinstalled, SeedVersion = r.SeedVersion, UserRemoved = r.UserRemoved, Order = r.Order };
}
