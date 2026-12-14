using System.Text.Json;
using Vela.Contracts;

namespace Vela.Desktop.Plugins;

internal enum PluginStatus { Disabled, Loading, Loaded, Error }

/// <summary>A plugin's texts: "@key" is looked up in the UI language's file, then English, then the app's own catalog, else the key
/// itself. The language is the one at the moment of asking (a language switch needs no reload). See <see cref="Candidates"/>.</summary>
internal sealed class PluginStrings
{
    internal static readonly PluginStrings Empty = new(new Dictionary<string, IReadOnlyDictionary<string, string>>());
    private readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> languages;

    private PluginStrings(IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> languages) => this.languages = languages;

    internal static PluginStrings Load(string directory, PluginManifest manifest, PluginLog? log)
    {
        var read = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (language, file) in manifest.Strings)
        {
            try
            {
                var path = Path.Combine(directory, file);
                if (!File.Exists(path)) { log?.Warning("strings file " + file + " is missing."); continue; }
                var map = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path));
                if (map is not null) read[language] = map;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            { log?.Warning("strings file " + file + " not read: " + ex.Message); }
        }
        return new(read);
    }

    /// <summary>Strings read elsewhere (the online plugin list keeps a plugin's language files in its cache).</summary>
    internal static PluginStrings FromMaps(IReadOnlyDictionary<string, Dictionary<string, string>> maps)
    {
        var read = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        // A JSON null is no translation: the lookup falls back to the next language.
        foreach (var (language, map) in maps)
            if (map is not null) read[language] = map.Where(p => p.Value is not null).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
        return new(read);
    }

    internal string Text(string? raw) => Text(raw, LocalText.Current.Language);

    internal string Text(string? raw, string language)
    {
        if (string.IsNullOrEmpty(raw) || raw[0] != '@') return raw ?? "";
        var key = raw[1..];
        foreach (var file in Candidates(language, languages.Keys))
            if (languages[file].TryGetValue(key, out var text)) return text;
        return LocalText.Get(key);
    }

    /// <summary>
    /// The plugin's string files to try for the app language <paramref name="language"/>, best first: the same code (case-insensitive,
    /// "-" = "_"); the same language written another way (zh_CN = zh, zh_Hans, zh_SG; zh_TW = zh_Hant, zh_HK, zh_MO; pt_BR = pt, pt_PT);
    /// the other Chinese script; then English. A key missing in one file is looked up in the next.
    /// </summary>
    internal static IReadOnlyList<string> Candidates(string language, IEnumerable<string> files)
    {
        static string Norm(string code) => code.Replace('-', '_').ToLowerInvariant();
        static string Base(string code) { var n = Norm(code); var cut = n.IndexOf('_'); return cut < 0 ? n : n[..cut]; }
        static bool Traditional(string code) => Norm(code) is var n && (n.Contains("hant", StringComparison.Ordinal) || n.EndsWith("_tw", StringComparison.Ordinal)
            || n.EndsWith("_hk", StringComparison.Ordinal) || n.EndsWith("_mo", StringComparison.Ordinal));
        var all = files.ToList();
        var order = new List<string>();
        void Add(IEnumerable<string> found) { foreach (var f in found) if (!order.Contains(f, StringComparer.Ordinal)) order.Add(f); }
        var wanted = Norm(language);
        var baseLanguage = Base(language);
        Add(all.Where(f => Norm(f) == wanted));
        if (baseLanguage == "zh")
        {
            var traditional = Traditional(language);
            Add(all.Where(f => Base(f) == "zh" && Traditional(f) == traditional));
            Add(all.Where(f => Base(f) == "zh"));
        }
        else Add(all.Where(f => Base(f) == baseLanguage).OrderBy(f => Norm(f) == baseLanguage ? 0 : 1));
        Add(all.Where(f => Norm(f) == "en"));
        Add(all.Where(f => Base(f) == "en"));
        return order;
    }
}

internal sealed class PluginEntry
{
    internal PluginEntry(string id, string directory)
    {
        Id = id; Directory = directory; Log = new PluginLog(id);
    }

    internal string Id { get; }
    internal long Order { get; set; } = long.MaxValue;
    internal string Directory { get; set; }
    internal PluginManifest? Manifest { get; set; }
    internal PluginStrings Strings { get; set; } = PluginStrings.Empty;
    internal bool Enabled { get; set; }
    internal PluginStatus Status { get; set; }
    internal ErrorCode ErrorCode { get; set; }
    internal string? Error { get; set; }
    internal bool Crashed { get; set; }
    internal string? InstalledAt { get; set; }
    /// <summary>An installed update that takes effect at the next start (its dependencies changed): its version.</summary>
    internal string? RestartVersion { get; set; }
    internal string? RestartDirectory { get; set; }
    /// <summary>An instance of this plugin had a dependency folder on the search path in this run: its packages may still be
    /// imported (turning it off does not unload them), so a dependency change waits for the restart.</summary>
    internal bool DependenciesImported { get; set; }
    internal PluginLog Log { get; }
    internal PluginInstance? Instance { get; set; }

    internal string Name => Manifest is { } m ? Strings.Text(m.Name) : Id;
    internal string Description => Manifest is { } m ? Strings.Text(m.Description) : "";
    internal string Subtitle => Manifest is { } m ? (m.HomeSources.FirstOrDefault()?.Subtitle is { Length: > 0 } s ? Strings.Text(s) : m.Author) : "";
}

/// <summary>
/// One load of a plugin: its own package name (_plugin_&lt;id&gt;_&lt;n&gt;), the version folder and a count of running calls. Retiring
/// it cancels every call at once; the modules are removed only when the count is back to 0.
/// </summary>
internal sealed class PluginInstance
{
    private readonly object gate = new();
    private int running;
    private Action? whenIdle;

    internal PluginInstance(PluginEntry entry, long serial, string directory, PluginManifest manifest, PluginStrings strings)
    {
        Entry = entry; Serial = serial; Directory = directory; Manifest = manifest; Strings = strings;
        Package = "_plugin_" + new string(entry.Id.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_').ToArray()) + "_" + serial;
    }

    internal PluginEntry Entry { get; }
    internal long Serial { get; }
    internal string Package { get; }
    internal string Directory { get; }
    internal PluginManifest Manifest { get; }
    internal PluginStrings Strings { get; }
    internal CancellationTokenSource Life { get; } = new();
    internal bool Retired => Life.IsCancellationRequested;
    internal IReadOnlyDictionary<string, IReadOnlyList<string>> Handlers { get; set; } = new Dictionary<string, IReadOnlyList<string>>();
    internal int Running { get { lock (gate) return running; } }
    internal IReadOnlyList<string> Pages { get; set; } = [];
    internal IReadOnlyList<string> Dialogs { get; set; } = [];
    internal string? DependencyDirectory { get; set; }
    /// <summary>Moves on at a layout-only reload: views draw their layout again, the Python state stays.</summary>
    internal int UiVersion { get; set; }
    internal string CodePrint { get; set; } = "";

    internal bool Has(string component, string kind) => Handlers.TryGetValue(component, out var kinds) && kinds.Contains(kind);

    internal bool TryEnter()
    {
        lock (gate)
        {
            if (Retired) return false;
            running++;
            return true;
        }
    }

    internal void Exit()
    {
        Action? idle = null;
        lock (gate)
        {
            running--;
            if (running == 0 && Retired) { idle = whenIdle; whenIdle = null; }
        }
        idle?.Invoke();
    }

    /// <summary>Cancels every call, then runs <paramref name="stopping"/> (the plugin's on_unload: its code is still loaded), then
    /// <paramref name="idle"/> once the last call has ended.</summary>
    internal void Retire(Action idle, Action? stopping = null)
    {
        try { Life.Cancel(); }
        catch (AggregateException ex) { Entry.Log.Warning(PluginLog.L("Cancelling a call failed."), ex.InnerException?.Message); }
        stopping?.Invoke();
        bool now;
        lock (gate)
        {
            now = running == 0;
            if (!now) whenIdle = idle;
        }
        if (now) idle();
    }
}

internal interface IPluginSourceView
{
    PluginHomeSource Source { get; }
    bool Retiring { get; }
    Task RetireAsync();
    void SetCovered(bool value);
    void SetShown(bool value);
}

internal sealed record PluginHomeSource(PluginInstance Instance, HomeSourceSpec Spec)
{
    internal string Key => Instance.Entry.Id + "/" + Spec.Id + "#" + Instance.Serial;
    internal string Title => Instance.Strings.Text(Spec.Title);
    internal string Subtitle => Instance.Strings.Text(Spec.Subtitle);
    internal string DataDirectory(string userData) => Path.Combine(userData, "plugin-data", Instance.Entry.Id);
}
