using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Vela.Application.Diagnostics;

namespace Vela.Desktop.Plugins;

internal enum PluginLogLevel { Info, Warning, Error }

/// <summary>A log tab line. App lines keep their English source and are translated each time they are read, so switching the UI
/// language re-renders the lines already in the tab; plugin output is fixed text.</summary>
internal sealed record PluginLogLine(DateTimeOffset Time, PluginLogLevel Level, Func<string> Render)
{
    internal PluginLogLine(DateTimeOffset time, PluginLogLevel level, string text) : this(time, level, () => text) { }
    public string Text => Render();

    public override string ToString() => Time.ToLocalTime().ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) + " "
        + Level switch { PluginLogLevel.Warning => "WARN ", PluginLogLevel.Error => "ERROR", _ => "INFO " } + " " + Text;
}

/// <summary>
/// A plugin's log. The manager's log tab (last 2000 lines in memory) shows app lines in the current UI language (re-translated on
/// language change) and the plugin's own output, with no absolute path or internal package name (<see cref="Scrub"/>). The app log
/// file takes full details, each plugin's share capped per day (<see cref="DailyFileBytes"/>); errors the app reports are always
/// written. Thread-safe; <see cref="Changed"/> is raised on the writing thread.
/// </summary>
internal sealed class PluginLog(string pluginId)
{
    internal const int Capacity = 2000;
    internal static long DailyFileBytes { get; set; } = 1024 * 1024;
    /// <summary>The source of the "output paused" line in the file (a source no plugin output can have; found again by
    /// <see cref="SeedQuotas"/> after a restart).</summary>
    internal const string QuotaSource = "plugin-quota:";
    private readonly object gate = new();
    private readonly LinkedList<PluginLogLine> lines = new();
    private int unread;

    private sealed class Quota { internal string Day = ""; internal long Bytes; internal bool Stopped; }
    private static readonly ConcurrentDictionary<string, Quota> quotas = new(StringComparer.Ordinal);

    internal event Action? Changed;

    internal void Write(PluginLogLevel level, string text) => Add(level, Scrub(text), text, always: false);

    /// <summary>A line of the app about the plugin: <paramref name="shown"/> in the tab, <paramref name="detail"/> (when given) in the
    /// file.</summary>
    internal void Info(string shown, string? detail = null) => Add(PluginLogLevel.Info, shown, detail ?? shown, always: false);
    internal void Warning(string shown, string? detail = null) => Add(PluginLogLevel.Warning, WithDetail(shown, detail), detail is null ? shown : shown + ": " + detail, always: false);
    internal void Error(string shown, string? detail = null) => Add(PluginLogLevel.Error, WithDetail(shown, detail), detail is null ? shown : shown + ": " + detail, always: true);

    internal void Info(LogText shown, string? detail = null) => AddDeferred(PluginLogLevel.Info, shown, null, detail ?? shown.English, always: false);
    internal void Warning(LogText shown, string? detail = null) => AddDeferred(PluginLogLevel.Warning, shown, detail, detail is null ? shown.English : shown.English + ": " + detail, always: false);
    internal void Error(LogText shown, string? detail = null) => AddDeferred(PluginLogLevel.Error, shown, detail, detail is null ? shown.English : shown.English + ": " + detail, always: true);

    private void AddDeferred(PluginLogLevel level, LogText shown, string? detail, string file, bool always)
    {
        string[] Parts() => WithDetail(shown.Render(), detail).Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n').Split('\n');
        var count = Parts().Length;
        for (var i = 0; i < count; i++)
        {
            var index = i;
            lock (gate)
            {
                lines.AddLast(new PluginLogLine(DateTimeOffset.Now, level, () => { var parts = Parts(); return index < parts.Length ? parts[index] : ""; }));
                while (lines.Count > Capacity) lines.RemoveFirst();
                if (level != PluginLogLevel.Info) unread++;
            }
        }
        ToFile(level, file, always);
        Changed?.Invoke();
    }

    internal void Detail(string text) => ToFile(PluginLogLevel.Info, text, always: false);

    private static string WithDetail(string shown, string? detail) => detail is null ? Scrub(shown) : Scrub(shown) + "\n" + Scrub(detail);

    private void Add(PluginLogLevel level, string shown, string file, bool always)
    {
        foreach (var part in (shown ?? "").Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n').Split('\n'))
        {
            lock (gate)
            {
                lines.AddLast(new PluginLogLine(DateTimeOffset.Now, level, part));
                while (lines.Count > Capacity) lines.RemoveFirst();
                if (level != PluginLogLevel.Info) unread++;
            }
        }
        ToFile(level, file, always);
        Changed?.Invoke();
    }

    private void ToFile(PluginLogLevel level, string text, bool always)
    {
        var quota = quotas.GetOrAdd(pluginId, _ => new Quota());
        // What the file takes (an upper bound): the text, four spaces AppLog puts before each continuation line, and the line's prefix
        // (time, level, source). As AppLog.Write: line breaks normalised to \n first, then cut at its record limit.
        var body = (text ?? "").Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').TrimEnd('\n');
        if (body.Length > AppLog.MaximumLineCharacters) body = body[..AppLog.MaximumLineCharacters] + " …[truncated]";
        var size = (long)System.Text.Encoding.UTF8.GetByteCount(body) + 5L * body.Count(c => c is '\n' or '\r') + 40 + "plugin:".Length + pluginId.Length;
        bool write, announce = false;
        lock (quota)
        {
            var today = Today();
            if (quota.Day != today) { quota.Day = today; quota.Bytes = 0; quota.Stopped = false; }
            quota.Bytes += size;
            write = always || !quota.Stopped && quota.Bytes <= DailyFileBytes;
            if (!always && !quota.Stopped && quota.Bytes > DailyFileBytes) { quota.Stopped = true; announce = true; }
        }
        if (announce)
            FileWriter(AppLogLevel.Warning, QuotaSource + pluginId, L("Plugin {0} wrote too much output; recording is paused.", pluginId)
                + " (" + DailyFileBytes + " bytes today; errors are still recorded)");
        if (write) FileWriter(level switch { PluginLogLevel.Error => AppLogLevel.Error, PluginLogLevel.Warning => AppLogLevel.Warning, _ => AppLogLevel.Info }, "plugin:" + pluginId, text);
    }

    internal static LogText L(string text, params object?[] args) => new(text, args);

    internal static Action<AppLogLevel, string, string?> FileWriter { get; set; } = AppLog.Write;

    private static string Today() => DateTimeOffset.UtcNow.UtcDateTime.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// Start-up (off the UI thread): each plugin's share of today's app log file so far, so a restart does not give it a new daily
    /// quota; a plugin whose output was paused today stays paused.
    /// </summary>
    internal static void SeedQuotas(string? logDirectory)
    {
        if (logDirectory is null) return;
        var day = Today();
        var file = Path.Combine(logDirectory, AppLog.FilePrefix + day + AppLog.FileExtension);
        var bytes = new Dictionary<string, long>(StringComparer.Ordinal);
        var paused = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            if (!File.Exists(file)) return;
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, System.Text.Encoding.UTF8);
            string? current = null;
            for (var line = reader.ReadLine(); line is not null; line = reader.ReadLine())
            {
                if (line.StartsWith("    ", StringComparison.Ordinal)) { if (current is not null) bytes[current] += System.Text.Encoding.UTF8.GetByteCount(line) + 1; continue; }
                current = null;
                // "<time> [LEVEL] <source>: <text>": only the source position counts (plugin text comes after it, so a
                // plugin cannot write a line that looks like another source).
                var levelEnd = line.IndexOf("] ", StringComparison.Ordinal);
                if (levelEnd < 0 || line.IndexOf('[', StringComparison.Ordinal) is var levelStart && (levelStart < 0 || levelStart > levelEnd)) continue;
                var sourceStart = levelEnd + 2;
                var sourceEnd = line.IndexOf(": ", sourceStart, StringComparison.Ordinal);
                if (sourceEnd <= sourceStart) continue;
                var source = line[sourceStart..sourceEnd];
                if (source.StartsWith(QuotaSource, StringComparison.Ordinal)) { paused.Add(source[QuotaSource.Length..]); continue; }
                if (!source.StartsWith("plugin:", StringComparison.Ordinal)) continue;
                current = source["plugin:".Length..];
                bytes[current] = bytes.GetValueOrDefault(current) + System.Text.Encoding.UTF8.GetByteCount(line) + 1;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
        foreach (var id in paused) bytes.TryAdd(id, 0);
        foreach (var (id, used) in bytes)
        {
            var quota = quotas.GetOrAdd(id, _ => new Quota());
            lock (quota)
            {
                if (quota.Day != day) { quota.Day = day; quota.Bytes = 0; quota.Stopped = false; }
                quota.Bytes += used;
                quota.Stopped |= paused.Contains(id) || quota.Bytes > DailyFileBytes;
            }
        }
    }

    internal static void ResetQuotas() => quotas.Clear();

    // ---- scrubbing ----

    internal static readonly ConcurrentDictionary<string, byte> Roots = new(StringComparer.OrdinalIgnoreCase);

    private static readonly Regex PackageName = new(@"\b_plugin_[A-Za-z0-9_]*?_\d+\b\.?", RegexOptions.CultureInvariant);
    private static readonly Regex QuotedPath = new(@"(?<q>[""'])(?<p>(?:[A-Za-z]:[\\/]|\\\\)[^""'\r\n]*)\k<q>", RegexOptions.CultureInvariant);
    private static readonly Regex BarePath = new(@"(?:[A-Za-z]:[\\/]|\\\\)[^\s""'<>|*?]*", RegexOptions.CultureInvariant);
    private static readonly Regex Inside = new(@"[\\/](?:plugins|python-packages)[\\/][^\\/]+[\\/][^\\/]+-\d+[\\/](?<rest>.+)$|[\\/]python[\\/]Lib[\\/](?<rest>.+)$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>The text without internal package names and with every absolute path shortened (a plugin file to its path inside it,
    /// anything else to its file name).</summary>
    internal static string Scrub(string text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        var result = PackageName.Replace(text, "");
        foreach (var root in Roots.Keys.OrderByDescending(r => r.Length))
            if (root.Length > 3) result = result.Replace(root.TrimEnd('\\', '/'), "Z:\\_root_", StringComparison.OrdinalIgnoreCase);
        result = QuotedPath.Replace(result, m => m.Groups["q"].Value + Shorten(m.Groups["p"].Value) + m.Groups["q"].Value);
        result = BarePath.Replace(result, m => Shorten(m.Value));
        return result;
    }

    private static string Shorten(string path)
    {
        var trimmed = path.TrimEnd('.', ',', ';', ':', ')');
        var tail = path[trimmed.Length..];
        if (Inside.Match(trimmed) is { Success: true } m) return m.Groups["rest"].Value + tail;
        var name = trimmed.TrimEnd('\\', '/');
        var slash = name.LastIndexOfAny(['\\', '/']);
        name = slash >= 0 ? name[(slash + 1)..] : name;
        return (name.Length > 0 && name != "_root_" ? "…\\" + name : "…") + tail;
    }

    internal IReadOnlyList<PluginLogLine> Lines { get { lock (gate) return lines.ToArray(); } }

    internal int UnreadProblems { get { lock (gate) return unread; } }

    internal void MarkRead() { lock (gate) unread = 0; Changed?.Invoke(); }

    internal void MarkReadQuiet() { lock (gate) unread = 0; }

    internal void Clear() { lock (gate) { lines.Clear(); unread = 0; } Changed?.Invoke(); }
}

internal sealed record LogText(string Source, object?[] Args)
{
    internal string Render() => Args.Length == 0 ? LocalText.Get(Source, "plugin-log")
        : string.Format(System.Globalization.CultureInfo.CurrentCulture, LocalText.Get(Source, "plugin-log"), Args);
    internal string English => Args.Length == 0 ? Source : string.Format(System.Globalization.CultureInfo.InvariantCulture, Source, Args);
    public static implicit operator string(LogText text) => text.Render();
    public override string ToString() => Render();
}
