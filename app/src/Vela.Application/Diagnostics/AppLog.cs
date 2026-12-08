using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Vela.Application.Diagnostics;

public enum AppLogLevel { Info, Warning, Error }

/// <summary>Application log on disk (<c>&lt;user data&gt;\logs\app-yyyyMMdd.log</c>, UTC dates, one line per record). Receives
/// everything written to <see cref="Trace"/>, Worker output and exits, recovery notices and unhandled exceptions. Retention is
/// bounded by <see cref="RetentionDays"/>, <see cref="MaximumTotalBytes"/> and <see cref="MaximumFileBytes"/>. Writes before
/// <see cref="Initialize"/> are dropped. Never throws.</summary>
public static class AppLog
{
    public const string DirectoryName = "logs", FilePrefix = "app-", FileExtension = ".log";
    public const int RetentionDays = 14;
    public const long MaximumTotalBytes = 200L * 1024 * 1024, MaximumFileBytes = 50L * 1024 * 1024;
    public const int MaximumLineCharacters = 16 * 1024;
    private static readonly Lock gate = new();
    private static string? directory;
    private static StreamWriter? writer;
    private static string? currentDay;
    private static long currentBytes;
    private static bool capped;
    private static Func<DateTimeOffset> clock = () => DateTimeOffset.UtcNow;
    private static AppLogTraceListener? listener;

    public static string? DirectoryPath { get { lock (gate) return directory; } }

    /// <summary>Starts writing to <paramref name="logDirectory"/>, applies retention and installs the Trace listener
    /// and the unhandled-exception hooks. Calling it again switches the folder (tests).</summary>
    public static void Initialize(string logDirectory, Func<DateTimeOffset>? now = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(logDirectory);
        lock (gate)
        {
            CloseWriter();
            directory = Path.GetFullPath(logDirectory);
            clock = now ?? (() => DateTimeOffset.UtcNow);
            try { Directory.CreateDirectory(directory); ApplyRetention(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { directory = null; return; }
            if (listener is null)
            {
                listener = new AppLogTraceListener();
                Trace.Listeners.Add(listener);
                AppDomain.CurrentDomain.UnhandledException += (_, e) =>
                    Write(AppLogLevel.Error, "unhandled", (e.IsTerminating ? "terminating: " : "") + e.ExceptionObject);
                TaskScheduler.UnobservedTaskException += (_, e) => Write(AppLogLevel.Error, "unobserved-task", e.Exception.ToString());
            }
        }
        Write(AppLogLevel.Info, "app", "log started; pid " + Environment.ProcessId + ", " + Environment.OSVersion + ", .NET " + Environment.Version);
    }

    public static void Shutdown() { lock (gate) { CloseWriter(); directory = null; } }

    public static void Info(string source, string message) => Write(AppLogLevel.Info, source, message);
    public static void Warning(string source, string message) => Write(AppLogLevel.Warning, source, message);
    public static void Error(string source, string message) => Write(AppLogLevel.Error, source, message);

    public static void Write(AppLogLevel level, string source, string? message)
    {
        lock (gate)
        {
            if (directory is null) return;
            try
            {
                var now = clock();
                var day = now.UtcDateTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
                if (day != currentDay || writer is null) Open(day);
                if (writer is null || capped) return;
                var text = (message ?? "").Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').TrimEnd('\n');
                if (text.Length > MaximumLineCharacters) text = text[..MaximumLineCharacters] + " …[truncated]";
                var line = now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture) + " [" + Tag(level) + "] "
                    + source + ": " + text.Replace("\n", "\n    ", StringComparison.Ordinal);
                long bytes = Encoding.UTF8.GetByteCount(line) + 1;
                if (currentBytes + bytes > MaximumFileBytes)
                {
                    writer.WriteLine(now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture)
                        + " [WARN] log: daily size limit reached; further records today are dropped.");
                    capped = true;
                    return;
                }
                writer.WriteLine(line);
                currentBytes += bytes;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException) { CloseWriter(); }
        }
    }

    public static IReadOnlyList<FileInfo> Files(string logDirectory)
    {
        if (!Directory.Exists(logDirectory)) return [];
        return new DirectoryInfo(logDirectory).GetFiles(FilePrefix + "*" + FileExtension)
            .OrderByDescending(f => f.Name, StringComparer.Ordinal).ToArray();
    }

    public static void Flush() { lock (gate) try { writer?.Flush(); } catch (Exception ex) when (ex is IOException or ObjectDisposedException) { } }

    private static string Tag(AppLogLevel level) => level switch { AppLogLevel.Warning => "WARN", AppLogLevel.Error => "ERROR", _ => "INFO" };

    private static void Open(string day)
    {
        CloseWriter();
        var path = Path.Combine(directory!, FilePrefix + day + FileExtension);
        var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        currentDay = day; currentBytes = stream.Length; capped = currentBytes >= MaximumFileBytes;
        if (currentDay is not null) ApplyRetention();
    }

    private static void CloseWriter()
    {
        try { writer?.Dispose(); } catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        writer = null; currentDay = null; currentBytes = 0; capped = false;
    }

    private static void ApplyRetention()
    {
        if (directory is null) return;
        var cutoff = clock().UtcDateTime.Date.AddDays(-RetentionDays + 1).ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var files = Files(directory).ToList();
        foreach (var file in files.ToArray())
            if (string.CompareOrdinal(DayOf(file), cutoff) < 0 && TryDelete(file)) files.Remove(file);
        long total = files.Sum(f => f.Length);
        for (int i = files.Count - 1; i > 0 && total > MaximumTotalBytes; i--)
        {
            long length = files[i].Length; // FileInfo.Delete drops the cached size
            if (TryDelete(files[i])) total -= length;
        }
    }

    private static string DayOf(FileInfo file) => file.Name[FilePrefix.Length..^FileExtension.Length];

    private static bool TryDelete(FileInfo file)
    {
        if (currentDay is not null && DayOf(file) == currentDay) return false;
        try { file.Delete(); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private sealed class AppLogTraceListener : TraceListener
    {
        [ThreadStatic] private static StringBuilder? partial;
        public AppLogTraceListener() : base("Vela.AppLog") { }
        public override void Write(string? message) => (partial ??= new()).Append(message);
        public override void WriteLine(string? message)
        {
            var text = partial is { Length: > 0 } p ? p.Append(message).ToString() : message;
            partial?.Clear();
            AppLog.Write(AppLogLevel.Info, "trace", text);
        }
        public override void TraceEvent(TraceEventCache? eventCache, string source, TraceEventType eventType, int id, string? message) =>
            AppLog.Write(eventType switch
            {
                TraceEventType.Critical or TraceEventType.Error => AppLogLevel.Error,
                TraceEventType.Warning => AppLogLevel.Warning,
                _ => AppLogLevel.Info,
            }, string.IsNullOrEmpty(source) ? "trace" : source, message);
        public override void TraceEvent(TraceEventCache? eventCache, string source, TraceEventType eventType, int id, string? format, params object?[]? args) =>
            TraceEvent(eventCache, source, eventType, id, args is { Length: > 0 } ? string.Format(CultureInfo.InvariantCulture, format ?? "", args) : format);
    }
}
