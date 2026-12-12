using System.Text.Json;
using Vela.Application.Device;
using Vela.Application.Device.Agents;
using Vela.Application.PrintHistory;
using Vela.Application.Upload;

namespace Vela.Desktop;

/// <summary>
/// Keeps the print history up to date from a printer's shared monitor (D-HOME-004 2.3.2 item 1): every status goes to
/// <see cref="PrintHistoryStore.Observe"/>; when that asks for the printer's job history (a print ended, or an open print is no
/// longer the printer's file) it is read once (read-only, at most every <see cref="CheckEvery"/>) and the open prints are settled.
/// Only Moonraker printers are read; nothing is ever sent to the printer but that GET.
/// </summary>
internal sealed class PrintHistoryFollower : IDisposable
{
    internal static readonly TimeSpan CheckEvery = TimeSpan.FromMinutes(2);
    private readonly IPrinterMonitor monitor;
    private readonly PrintHistoryStore store;
    private readonly bool readsHistory;
    private readonly Func<PrinterAddress, CancellationToken, Task<JsonElement>> read;
    private readonly Func<DateTimeOffset> clock;
    private readonly CancellationTokenSource stop = new();
    private DateTimeOffset lastCheck = DateTimeOffset.MinValue;
    private int checking;

    internal PrintHistoryFollower(IPrinterMonitor monitor, PrintHistoryStore store, bool readsHistory,
        Func<PrinterAddress, CancellationToken, Task<JsonElement>>? read = null, Func<DateTimeOffset>? clock = null)
    {
        this.monitor = monitor; this.store = store; this.readsHistory = readsHistory;
        this.read = read ?? PrinterJobHistory.ReadAsync;
        this.clock = clock ?? (() => DateTimeOffset.UtcNow);
        monitor.Changed += OnChanged;
    }

    /// <summary>The last history read started (tests).</summary>
    internal Task LastCheck { get; private set; } = Task.CompletedTask;

    private void OnChanged(DeviceSnapshot snapshot)
    {
        if (stop.IsCancellationRequested || snapshot.Status is not { } status || snapshot.Connection != DeviceConnectionState.Connected) return;
        var now = clock();
        bool wanted;
        try { wanted = store.Observe(monitor.Address.PrinterKey, status, now); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        { Vela.Application.Diagnostics.AppLog.Warning("history", "print status not followed: " + ex.Message); return; }
        if (!wanted || !readsHistory || now - lastCheck < CheckEvery || Interlocked.Exchange(ref checking, 1) == 1) return;
        lastCheck = now;
        LastCheck = Task.Run(async () =>
        {
            try
            {
                var history = await read(monitor.Address, stop.Token).ConfigureAwait(false);
                store.Reconcile(monitor.Address.PrinterKey, history, clock());
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception ex) when (ex is HttpRequestException or TimeoutException or IOException or JsonException or OperationCanceledException
                or InvalidOperationException or UnauthorizedAccessException)
            { Vela.Application.Diagnostics.AppLog.Warning("history", "job history not read: " + ex.GetType().Name + ": " + ex.Message); }
            finally { Volatile.Write(ref checking, 0); }
        });
    }

    public void Dispose()
    {
        monitor.Changed -= OnChanged;
        stop.Cancel();
    }
}
