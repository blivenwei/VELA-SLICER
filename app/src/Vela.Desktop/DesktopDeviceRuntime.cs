using Vela.Application.Device.Agents;
using Vela.Application.Upload;

namespace Vela.Desktop;

/// <summary>Application ownership, keyed by the same normalized physical endpoint as the upload queue. Releasing the last presenter
/// never stops print monitoring or transfers. The monitor and the command gate come from the printer's agent; this runtime is
/// protocol-neutral.</summary>
internal sealed class DesktopDeviceRuntime : IAsyncDisposable
{
    internal static DesktopDeviceRuntime Shared { get; } = new();
    private readonly object sync = new();
    private readonly Dictionary<string, Connection> connections = new(StringComparer.Ordinal);
    private PrinterUploadService? uploads;
    private Task? disposal;

    internal sealed class Connection(IPrinterMonitor monitor, IDeviceCommandController controller)
    {
        internal IPrinterMonitor Monitor { get; } = monitor;
        internal IDeviceCommandController Controller { get; } = controller;
        internal SemaphoreSlim PrintSending { get; } = new(1, 1);
        internal Dictionary<Guid, TimeSpan> PollDemands { get; } = new();
        /// <summary>Follows the printer for the local print history (D-HOME-004).</summary>
        internal PrintHistoryFollower? History { get; set; }
    }

    internal Connection Acquire(PrinterAddress address, Func<PrinterAddress, IPrinterMonitor> monitors,
        Func<IPrinterMonitor, IDeviceCommandController> controllers)
    {
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposal is not null, this);
            if (connections.TryGetValue(address.PrinterKey, out var existing))
            {
                // Both clients bind credentials at construction. Never silently reuse an obsolete credential, or create a second
                // command gate for the same physical printer while work may be running. The same holds for the agent: one printer is
                // spoken to by one agent at a time.
                if (existing.Monitor.Address.ApiKey != address.ApiKey || existing.Monitor.Address.AgentId != address.AgentId)
                    throw new InvalidOperationException("Printer credentials changed; restart the application to reconnect safely.");
                return existing;
            }
            var monitor = monitors(address);
            IDeviceCommandController controller;
            try { controller = controllers(monitor); }
            catch { _ = monitor.DisposeAsync(); throw; }
            var connection = new Connection(monitor, controller);
            connections.Add(address.PrinterKey, connection);
            connection.History = new PrintHistoryFollower(monitor, MainWindow.PrintHistory,
                MainWindow.PrinterAgents.For(address) is Vela.Application.Device.Agents.MoonrakerPrinterAgent);
            monitor.Start();
            return connection;
        }
    }

    internal void SetPollDemand(Connection connection, Guid observer, TimeSpan? interval)
    {
        lock (sync)
        {
            if (disposal is not null) return;
            if (interval is { } requested) connection.PollDemands[observer] = requested;
            else connection.PollDemands.Remove(observer);
            connection.Monitor.PollInterval = connection.PollDemands.Count == 0 ? TimeSpan.FromSeconds(5)
                : connection.PollDemands.Values.Min();
            connection.Monitor.Resume();
        }
    }

    internal PrinterUploadService Uploads
    {
        get
        {
            lock (sync)
            {
                ObjectDisposedException.ThrowIf(disposal is not null, this);
                // PrinterUploadService already owns per-PrinterKey queues, retries and circuit breakers.
                return uploads ??= new PrinterUploadService();
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (sync) return new ValueTask(disposal ??= DisposeOwnedAsync());
    }

    private async Task DisposeOwnedAsync()
    {
        // Always attempt every owner even when one network cleanup fails.
        var failures = new List<Exception>();
        if (uploads is { } service)
            try { await service.DisposeAsync().ConfigureAwait(false); } catch (Exception ex) { failures.Add(ex); }
        foreach (var connection in connections.Values)
        {
            connection.History?.Dispose();
            try { connection.Controller.Dispose(); } catch (Exception ex) { failures.Add(ex); }
            try { await connection.Monitor.DisposeAsync().ConfigureAwait(false); } catch (Exception ex) { failures.Add(ex); }
        }
        if (failures.Count != 0) throw new AggregateException(failures);
    }
}
