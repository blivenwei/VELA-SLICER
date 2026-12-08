using System.Globalization;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Vela.Application;
using Vela.Application.Diagnostics;
using Vela.Contracts;
namespace Vela.Desktop.Cli;

/// <summary>VELA_TEST_IDLE_EXIT_MINUTES (docs/test-hooks.md): an app that `slicer-cli instance start` started and then forgot quits by
/// itself. Acts only when the data root came from --datadir and holds slicer-cli's started marker naming this very process (never on
/// the owner's app). Idle = no command in flight and none for the given minutes, and no input in the app's windows for as long. On exit
/// it closes open dialogs, discards unsaved changes and quits like app.quit; if that does not end the process within two minutes, the
/// process exits. Every step is logged (cli-idle).</summary>
internal static class CliIdleExit
{
    public const string Variable = "VELA_TEST_IDLE_EXIT_MINUTES";
    private static long lastActivityTicks = Environment.TickCount64;
    private static int inFlight;
    private static DispatcherTimer? timer;
    private static bool exiting;

    internal static void CommandStarted() { Interlocked.Increment(ref inFlight); Touch(); }
    internal static void CommandEnded() { Interlocked.Decrement(ref inFlight); Touch(); }
    private static void Touch() => Interlocked.Exchange(ref lastActivityTicks, Environment.TickCount64);

    internal static TimeSpan? Limit(string? value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var minutes) && minutes > 0 && minutes < 100000
            ? TimeSpan.FromMinutes(minutes) : null;

    internal static bool MarkerIsOurs(string? markerJson, int processId, string? processPath)
    {
        try
        {
            if (markerJson is null || JsonNode.Parse(markerJson) is not { } record || record["pid"]?.GetValue<int>() != processId) return false;
            return processPath is null || string.Equals(record["executable"]?.GetValue<string>(), processPath, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException or FormatException) { return false; }
    }

    internal static void Start(App app)
    {
        if (timer is not null || Limit(Environment.GetEnvironmentVariable(Variable)) is not { } limit) return;
        if (DataRoot.Source != DataRootSource.CommandLine)
        {
            AppLog.Info("cli-idle", Variable + " ignored: the data root does not come from --datadir");
            return;
        }
        AppLog.Warning("cli-idle", "test hook active: " + Variable + " = " + limit.TotalMinutes.ToString(CultureInfo.InvariantCulture)
            + " min (quits when idle, only with slicer-cli's started marker for this process)");
        // The owner's own input in our windows counts as activity.
        foreach (var routed in new RoutedEvent[] { InputElement.PointerPressedEvent, InputElement.KeyDownEvent, InputElement.PointerWheelChangedEvent })
            routed.AddClassHandler(typeof(Window), (_, _) => Touch(), RoutingStrategies.Tunnel, handledEventsToo: true);
        var period = TimeSpan.FromSeconds(Math.Clamp(limit.TotalSeconds / 4, 5, 60));
        timer = new DispatcherTimer(period, DispatcherPriority.Background, (_, _) => _ = CheckAsync(app, limit));
        timer.Start();
    }

    private static async Task CheckAsync(App app, TimeSpan limit)
    {
        if (exiting || Volatile.Read(ref inFlight) > 0) return;
        var idle = TimeSpan.FromMilliseconds(Environment.TickCount64 - Interlocked.Read(ref lastActivityTicks));
        if (idle < limit) return;
        string? marker = null;
        try { marker = File.ReadAllText(Path.Combine(DataRoot.Root, CliProtocol.StartedMarkerFile)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        if (!MarkerIsOurs(marker, Environment.ProcessId, Environment.ProcessPath)) return;
        exiting = true; timer?.Stop();
        AppLog.Warning("cli-idle", "no command and no input for " + idle.TotalMinutes.ToString("0.0", CultureInfo.InvariantCulture) + " min on " + DataRoot.Root
            + ": quitting this slicer-cli instance, unsaved changes discarded");
        for (var i = 0; i < 10 && CliContext.OpenDialog() is { } dialog; i++)
        {
            AppLog.Info("cli-idle", "closing dialog " + CliContext.DialogName(dialog));
            dialog.Close();
            await Task.Delay(200);
        }
        // As project.close --discard: the unsaved-changes question is answered Don't save inside this flow (CliCall).
        CliCall.Enter(new CliCall(new Dictionary<string, string>(StringComparer.Ordinal) { ["UnsavedChangesPrompt"] = "UnsavedDontSave" }));
        KernelResult quit;
        try { quit = await app.RequestQuitFromCommandAsync(); }
        catch (Exception ex) { quit = new(ErrorCode.InternalError, ex.Message); }
        AppLog.Info("cli-idle", "quit requested: " + quit.ErrorCode + (quit.Message is { Length: > 0 } m ? " " + m : ""));
        // Whatever held it (a refused close, a task that does not end), the instance does not stay.
        _ = Task.Run(async () =>
        {
            await Task.Delay(quit.IsSuccess ? TimeSpan.FromMinutes(2) : TimeSpan.FromSeconds(5));
            AppLog.Warning("cli-idle", "the app did not quit (" + quit.ErrorCode + "); exiting the process");
            Environment.Exit(3);
        });
    }
}
