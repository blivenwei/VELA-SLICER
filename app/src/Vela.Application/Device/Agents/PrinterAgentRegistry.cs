using Vela.Application.Upload;

namespace Vela.Application.Device.Agents;

/// <summary>Registry of printer agents (as upstream NetworkAgentFactory). A printer entry stores its agent id
/// (<see cref="PrinterAddress.AgentId"/>); an empty id means the default agent, so saved printers keep working without any
/// migration. Agents are stateless and cached per id.</summary>
public sealed class PrinterAgentRegistry
{
    private readonly object sync = new();
    private readonly Dictionary<string, (PrinterAgentInfo Info, Func<IPrinterAgent> Factory)> agents = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IPrinterAgent> cache = new(StringComparer.Ordinal);

    public static PrinterAgentRegistry Default { get; } = CreateBuiltIn();

    public PrinterAgentRegistry(string defaultAgentId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(defaultAgentId);
        DefaultAgentId = defaultAgentId;
    }

    public string DefaultAgentId { get; }

    public static PrinterAgentRegistry CreateBuiltIn()
    {
        var registry = new PrinterAgentRegistry(SnapmakerU1PrinterAgent.AgentId);
        registry.Register(SnapmakerU1PrinterAgent.InfoStatic, () => new SnapmakerU1PrinterAgent());
        return registry;
    }

    /// <summary>False when the id is already registered. A plugin-provided agent sets <see cref="PrinterAgentInfo.PluginIdentifier"/>.</summary>
    public bool Register(PrinterAgentInfo info, Func<IPrinterAgent> factory)
    {
        ArgumentNullException.ThrowIfNull(info); ArgumentNullException.ThrowIfNull(factory);
        ArgumentException.ThrowIfNullOrWhiteSpace(info.Id);
        bool added;
        lock (sync) added = agents.TryAdd(info.Id, (info, factory));
        if (added) Changed?.Invoke();
        return added;
    }

    /// <summary>Raised (on the caller's thread) after an agent was registered or removed: plugin agents come and go while the app
    /// runs.</summary>
    public event Action? Changed;

    public bool Unregister(string id)
    {
        if (string.Equals(id, DefaultAgentId, StringComparison.Ordinal)) return false;
        bool removed;
        lock (sync) { cache.Remove(id); removed = agents.Remove(id); }
        if (removed) Changed?.Invoke();
        return removed;
    }

    public bool IsRegistered(string? id) { lock (sync) return agents.ContainsKey(ResolveId(id)); }

    public PrinterAgentInfo? GetInfo(string? id) { lock (sync) return agents.TryGetValue(ResolveId(id), out var entry) ? entry.Info : null; }

    public IReadOnlyList<PrinterAgentInfo> Registered
    {
        get { lock (sync) return agents.Values.Select(a => a.Info).OrderBy(i => i.Id, StringComparer.Ordinal).ToArray(); }
    }

    public string ResolveId(string? storedId) => string.IsNullOrWhiteSpace(storedId) ? DefaultAgentId : storedId.Trim();

    /// <summary>Null when the id is not registered.</summary>
    public IPrinterAgent? TryGet(string? storedId)
    {
        var id = ResolveId(storedId);
        lock (sync)
        {
            if (cache.TryGetValue(id, out var cached)) return cached;
            if (!agents.TryGetValue(id, out var entry)) return null;
            var created = entry.Factory();
            cache[id] = created;
            return created;
        }
    }

    /// <summary>The agent of a printer entry. Throws <see cref="InvalidOperationException"/> for an unregistered id
    /// (the device page reports it like any connection setup refusal).</summary>
    public IPrinterAgent For(PrinterAddress? address) => For(address?.AgentId);

    public IPrinterAgent For(string? storedId) =>
        TryGet(storedId) ?? throw new InvalidOperationException("No printer agent is registered for '" + ResolveId(storedId) + "'.");

    /// <summary>LAN scan over every registered agent that has one.</summary>
    public Task<IReadOnlyList<LanPrinter>> FindLanPrintersAsync(Action<LanPrinter>? found, CancellationToken ct)
    {
        string[] ids;
        lock (sync) ids = agents.Keys.OrderBy(i => i, StringComparer.Ordinal).ToArray();
        var scans = ids.Select(TryGet).Select(a => a?.Discovery).OfType<IPrinterDiscovery>().ToArray();
        if (scans.Length == 0) return Task.FromResult<IReadOnlyList<LanPrinter>>([]);
        if (scans.Length == 1) return scans[0].FindAsync(found, ct);
        return FindAllAsync(scans, found, ct);
    }

    private static async Task<IReadOnlyList<LanPrinter>> FindAllAsync(IPrinterDiscovery[] scans, Action<LanPrinter>? found, CancellationToken ct)
    {
        var results = await Task.WhenAll(scans.Select(s => s.FindAsync(found, ct))).ConfigureAwait(false);
        return results.SelectMany(r => r).ToArray();
    }
}
