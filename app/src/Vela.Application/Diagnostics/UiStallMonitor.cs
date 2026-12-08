using System.Diagnostics;
using System.Globalization;

namespace Vela.Application.Diagnostics;

/// <summary>Logs UI thread stalls. A background thread posts an empty probe to the UI thread every <see cref="Interval"/>; the time
/// from post to run is a lower bound of how long the UI thread was held. Stalls of at least <see cref="Threshold"/> are logged with
/// GC data; at most <see cref="MaximumPerMinute"/> records a minute, the rest are counted into the next.</summary>
public sealed class UiStallMonitor : IDisposable
{
    public static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(50), Threshold = TimeSpan.FromMilliseconds(200),
        HangWarning = TimeSpan.FromSeconds(5);
    public const int MaximumPerMinute = 60;
    public const string Source = "ui-stall";

    private readonly Action<Action> post;
    private readonly Func<string?> describe;
    private readonly Action<AppLogLevel, string> log;
    private readonly ManualResetEventSlim stop = new(false);
    private readonly Thread thread;
    private DateTime windowStart = DateTime.MinValue;
    private int windowCount, suppressed;

    public UiStallMonitor(Action<Action> post, Func<string?> describe, Action<AppLogLevel, string>? log = null)
    {
        this.post = post; this.describe = describe;
        this.log = log ?? ((level, message) => AppLog.Write(level, Source, message));
        thread = new Thread(Run) { IsBackground = true, Name = "ui-stall-monitor", Priority = ThreadPriority.AboveNormal };
        thread.Start();
    }

    private void Run()
    {
        // Not disposed: a probe posted before a stop may still run on the UI thread and set it.
        var ran = new ManualResetEventSlim(false);
        var handles = new[] { ran.WaitHandle, stop.WaitHandle };
        while (!stop.IsSet)
        {
            ran.Reset();
            string? context = null;
            var pauseBefore = GC.GetTotalPauseDuration();
            var gen2Before = GC.CollectionCount(2);
            var posted = Stopwatch.GetTimestamp();
            try
            {
                post(() =>
                {
                    try { context = describe(); } catch (Exception ex) { context = "describe failed: " + ex.GetType().Name; }
                    ran.Set();
                });
            }
            catch (Exception ex) { log(AppLogLevel.Warning, "monitor stopped: probe could not be posted: " + ex.Message); return; }
            var warned = false;
            while (true)
            {
                var index = WaitHandle.WaitAny(handles, warned ? Timeout.InfiniteTimeSpan : HangWarning);
                if (index == 1) return;
                if (index == 0) break;
                warned = true;
                log(AppLogLevel.Warning, "UI thread still blocked after " + Ms(Stopwatch.GetElapsedTime(posted)) + " ms");
            }
            var held = Stopwatch.GetElapsedTime(posted);
            if (held >= Threshold)
                Report(held, GC.GetTotalPauseDuration() - pauseBefore, GC.CollectionCount(2) - gen2Before, Volatile.Read(ref context), DateTime.UtcNow);
            if (stop.Wait(Interval)) return;
        }
    }

    internal void Report(TimeSpan held, TimeSpan gcPause, int gen2, string? context, DateTime now)
    {
        if (now - windowStart >= TimeSpan.FromMinutes(1)) { windowStart = now; windowCount = 0; }
        if (windowCount >= MaximumPerMinute) { suppressed++; return; }
        windowCount++;
        var text = Ms(held) + " ms; gc pause " + Ms(gcPause) + " ms, gen2 +" + gen2.ToString(CultureInfo.InvariantCulture)
            + (string.IsNullOrWhiteSpace(context) ? "" : "; " + context)
            + (suppressed > 0 ? "; " + suppressed.ToString(CultureInfo.InvariantCulture) + " earlier stalls not logged (rate limit)" : "");
        suppressed = 0;
        log(held >= TimeSpan.FromSeconds(1) ? AppLogLevel.Warning : AppLogLevel.Info, text);
    }

    private static string Ms(TimeSpan span) => ((long)span.TotalMilliseconds).ToString(CultureInfo.InvariantCulture);

    public void Dispose()
    {
        stop.Set();
        if (Thread.CurrentThread != thread) thread.Join(TimeSpan.FromSeconds(1));
    }
}
