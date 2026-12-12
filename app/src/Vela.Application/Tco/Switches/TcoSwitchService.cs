using System.Text.Json;
using Vela.Contracts;

namespace Vela.Application.Tco.Switches;

/// <summary>What the settings panel shows and what the next slice uses. Either half may be missing with its error
/// (ErrorCode for classification, message as technical detail).</summary>
public sealed record TcoSwitchSnapshot(
    TcoSwitchSettings Settings,
    TcoMachineCapabilities Machine,
    TcoSwitchMatrixResult? Matrix,
    KernelResult? CatalogError,
    TcoFactoryTableSelection? Table,
    KernelResult? TableError)
{
    /// <summary>The printer whose configfile values this snapshot uses (live or cached); null: U1 factory values.</summary>
    public TcoPrinterParameters? Printer { get; init; }

    /// <summary>App debug mode when the snapshot was taken: shelved switches apply only then.</summary>
    public bool DebugMode { get; init; }

    /// <summary>The switch values the current project carries; null when the scene has no configuration yet. They are the matrix's
    /// user values; <see cref="TcoSwitchSettings.Overrides"/> are only the defaults for new projects.</summary>
    public IReadOnlyDictionary<string, string>? ProjectValues { get; init; }

    public TcoEstimateSource EstimateSource => Printer is { Motion: not null } p
        ? new(TcoEstimateSource.CleanName(p.Name), DateOnly.FromDateTime(p.ReadAt.ToLocalTime().DateTime)) : TcoEstimateSource.Factory;
}

/// <summary>Native switch list (via the Worker) + machine capabilities + user settings -> effective u1tco_* values, and the
/// factory table for calibration. Pure decisions live in <see cref="TcoSwitchMatrix"/> and <see cref="TcoCalibrationSelector"/>.</summary>
public sealed class TcoSwitchService
{
    private readonly ITcoSwitchCatalogSource source;
    private readonly TcoSwitchSettingsStore? store;
    private readonly Func<KernelResult<TcoFactoryTableSet>> loadTables;
    private readonly TcoPrinterParametersStore? printerStore;
    private readonly Func<bool?>? machineIsU1;
    private readonly Lock gate = new();
    private TcoPrinterParameters? printer;
    private TcoSwitchSettings settings;
    private TcoToolchangeSpeeds? machineSpeeds;
    private TcoSwitchCatalog? catalog;
    private bool debugMode;
    private KernelResult<TcoFactoryTableSet>? tables;

    /// <summary>Reads the u1tco_* values of the current scene configuration (null: no configuration yet, the local defaults apply).
    /// Null delegate: the service is not bound to a scene (tests) and the stored settings are the values.</summary>
    public Func<IReadOnlyDictionary<string, string>?>? ProjectValuesSource { get; set; }

    /// <summary>Writes switch values into the current project (a parameter edit: unsaved, undoable).</summary>
    public Func<IReadOnlyDictionary<string, string>, CancellationToken, Task<KernelResult>>? ProjectValuesWriter { get; set; }

    public bool EditsProject => ProjectValuesWriter is not null;

    /// <param name="printerStore">Per-printer cache of the configfile values (null: not kept across runs).</param>
    /// <param name="machineIsU1">Whether the selected printer preset is a U1 (null result: unknown; null delegate: never told).</param>
    public TcoSwitchService(ITcoSwitchCatalogSource source, TcoSwitchSettingsStore? store, Func<KernelResult<TcoFactoryTableSet>> loadTables,
        TcoPrinterParametersStore? printerStore = null, Func<bool?>? machineIsU1 = null)
    {
        this.source = source ?? throw new ArgumentNullException(nameof(source));
        this.store = store;
        this.loadTables = loadTables ?? throw new ArgumentNullException(nameof(loadTables));
        this.printerStore = printerStore;
        this.machineIsU1 = machineIsU1;
        settings = store?.Load() ?? TcoSwitchSettings.Empty;
    }

    /// <summary>Raised after any change that alters the next slice's TCO input; the current slice's TCO result is then outdated.</summary>
    public event Action? Changed;

    private long inputVersion;
    /// <summary>Counts the <see cref="Changed"/> events: a slice records it, and a different value later means its TCO input is outdated.</summary>
    public long InputVersion => Interlocked.Read(ref inputVersion);
    private void Raise() { Interlocked.Increment(ref inputVersion); Changed?.Invoke(); }

    public TcoSwitchSettings Settings { get { lock (gate) return settings; } }

    public void Update(Func<TcoSwitchSettings, TcoSwitchSettings> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        TcoSwitchSettings next;
        lock (gate) { next = change(settings); if (next == settings) return; settings = next; }
        try { store?.Save(next); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        Raise();
    }

    /// <summary>Sets (null: clears) the local default of a switch in tco-switches.json ("set as default"); the open project keeps its value.</summary>
    public void SetOverride(string key, string? value) => Update(s => s.WithOverride(key, value));

    /// <summary>The value each switch of the native list takes in a new project on this computer; null when the switch list cannot
    /// be read (the engine then keeps its own defaults). <paramref name="openedProject"/>: the values for an opened project file
    /// that lacks a switch (<see cref="TcoSwitchMatrix.LocalDefault"/>).</summary>
    public async Task<Dictionary<string, string>?> GetDefaultsAsync(CancellationToken ct, bool openedProject = false)
    {
        var catalog = await CatalogAsync(ct).ConfigureAwait(false);
        if (catalog is null) return null;
        var overrides = Settings.Overrides;
        return catalog.Switches.ToDictionary(info => info.Key,
            info => TcoSwitchMatrix.LocalDefault(info, overrides.TryGetValue(info.Key, out var stored) ? stored : null, openedProject), StringComparer.Ordinal);
    }

    /// <summary>Sets a switch of the current project. Null value: back to this computer's default. The value is checked against the
    /// switch type first. Without a project writer (a service not bound to a scene) the local default is set instead.</summary>
    public async Task<KernelResult> SetProjectValueAsync(string key, string? value, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (ProjectValuesWriter is not { } writer) { SetOverride(key, value); return new(ErrorCode.Success); }
        var catalog = await CatalogAsync(ct).ConfigureAwait(false);
        if (catalog?.Find(key) is not { } info) return new(ErrorCode.InvalidArgument, "No TCO switch " + key + ".");
        string? stored = Settings.Overrides.TryGetValue(key, out var d) ? d : null;
        string? text = value is null ? TcoSwitchMatrix.LocalDefault(info, stored) : TcoSwitchMatrix.Normalize(info, value);
        if (text is null) return new(ErrorCode.InvalidArgument, "'" + value + "' is not a valid " + info.Type + " value for " + key + ".");
        var result = await writer(new Dictionary<string, string>(StringComparer.Ordinal) { [key] = text }, ct).ConfigureAwait(false);
        if (result.IsSuccess) Raise();
        return result;
    }

    public void NotifyProjectChanged() => Raise();

    private async Task<TcoSwitchCatalog?> CatalogAsync(CancellationToken ct)
    {
        TcoSwitchCatalog? known; lock (gate) known = catalog;
        if (known is not null) return known;
        var read = await source.GetSwitchesAsync(ct).ConfigureAwait(false);
        if (!read.IsSuccess || read.Value is null) return null;
        lock (gate) catalog = read.Value;
        return read.Value;
    }

    /// <summary>App debug mode: shelved switches are shown and applied only while it is on. A change outdates the current slice.</summary>
    public bool DebugMode
    {
        get { lock (gate) return debugMode; }
        set { lock (gate) { if (debugMode == value) return; debugMode = value; } Raise(); }
    }

    public void SetMachineSpeeds(TcoToolchangeSpeeds? speeds)
    {
        lock (gate) { if (machineSpeeds == speeds) return; machineSpeeds = speeds; }
        Raise();
    }

    /// <summary>The printer the next slices are for: its cached configfile values apply until it is read again, so an offline printer
    /// keeps the values of its last connection. Null key or nothing cached: U1 factory values.</summary>
    public void UsePrinter(string? printerKey)
    {
        TcoPrinterParameters? cached = null;
        if (printerKey is not null)
        {
            try { cached = printerStore?.Load(printerKey); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        lock (gate)
        {
            if (printerKey is not null && printer?.PrinterKey == printerKey) return;
            if (printer is null && cached is null) return;
            printer = cached;
        }
        Raise();
    }

    /// <summary>Values just read from the connected printer's configfile: used for the next slices and cached for offline use.
    /// The same values again only refresh the cached read time and do not outdate the current slice.</summary>
    public void SetPrinterParameters(TcoPrinterParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        bool changed;
        lock (gate) { changed = !parameters.SameValues(printer); printer = parameters; }
        try { printerStore?.Save(parameters); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        if (changed) Raise();
    }

    public void InvalidateCatalog() { lock (gate) { catalog = null; tables = null; } Raise(); }

    public async Task<TcoSwitchSnapshot> GetSnapshotAsync(CancellationToken ct)
    {
        TcoSwitchCatalog? known; KernelResult<TcoFactoryTableSet>? loaded;
        lock (gate) { known = catalog; loaded = tables; }
        KernelResult? catalogError = null;
        if (known is null)
        {
            var read = await source.GetSwitchesAsync(ct).ConfigureAwait(false);
            if (read.IsSuccess) { known = read.Value; lock (gate) catalog = known; }
            else catalogError = Problem(read.ErrorCode, read.Message);
        }
        if (loaded is null) { loaded = loadTables(); lock (gate) tables = loaded; }
        TcoSwitchSettings current; TcoToolchangeSpeeds? speeds; TcoPrinterParameters? usedPrinter; bool debug;
        lock (gate) { current = settings; usedPrinter = printer; speeds = printer?.Speeds ?? machineSpeeds; debug = debugMode; }
        var machine = current.ToCapabilities(speeds) with { IsU1 = machineIsU1?.Invoke() };
        // The project's values are the user values; a switch the scene does not carry takes the local default.
        IReadOnlyDictionary<string, string>? projectValues = null;
        try { projectValues = ProjectValuesSource?.Invoke(); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { }
        IReadOnlyDictionary<string, string> values = current.Overrides;
        if (projectValues is { Count: > 0 })
        {
            var merged = new Dictionary<string, string>(current.Overrides, StringComparer.Ordinal);
            foreach (var (key, value) in projectValues) merged[key] = value;
            values = merged;
        }
        var matrix = known is null ? null : TcoSwitchMatrix.Evaluate(known, machine, values, debug);
        TcoFactoryTableSelection? table = null; KernelResult? tableError = null;
        if (loaded.IsSuccess)
        {
            var selected = TcoCalibrationSelector.Select(loaded.Value!, machine, current.TableChoice);
            if (selected.IsSuccess) table = selected.Value; else tableError = Problem(selected.ErrorCode, selected.Message);
        }
        else tableError = Problem(loaded.ErrorCode, loaded.Message);
        return new(current, machine, matrix, catalogError, table, tableError) { Printer = usedPrinter, DebugMode = debug, ProjectValues = projectValues };
    }

    // A failed read never looks like success, even if a source reports Success without a value.
    private static KernelResult Problem(ErrorCode code, string? message)
        => new(code == ErrorCode.Success ? ErrorCode.InternalError : code, message ?? code.ToString());

    /// <summary>TCO input of one slice. No factory table: null (the native built-in v0 table and no switch). No switch list: the
    /// table only, every switch at its native default. A printer's motion limits replace the table's kinematics.</summary>
    public async Task<TcoSliceRequest?> BuildSliceRequestAsync(Guid sessionId, CancellationToken ct)
        => TcoSliceRequestBuilder.Build(await GetSnapshotAsync(ct).ConfigureAwait(false), sessionId);
}

public static class TcoSliceRequestBuilder
{
    private const string PausedLaneTowerKey = "u1tco_lane_tower", RemovedTowerChangeLayersKey = "u1tco_tower_change_layers_only";

    public static TcoSliceRequest? Build(TcoSwitchSnapshot snapshot, Guid sessionId)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.Table is not { } selection) return null;
        string text = selection.Table.Text, sha = selection.Table.Sha256;
        if (snapshot.Printer is { Motion: not null } printer)
        {
            text = TcoCalibrationPatch.WithMotion(text, printer);
            sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(new System.Text.UTF8Encoding(false).GetBytes(text)));
        }
        using var document = JsonDocument.Parse(text);
        // No switch list: every switch stays at its native default, except that shelved switches are still sent off outside debug mode,
        // the paused lane tower is always sent off (a project may still store it on, owner 2026-12-11) and the U1-specific switches are
        // sent off for a printer known not to be a U1 (all of them are bools).
        var forcedOff = (snapshot.DebugMode ? [] : TcoSwitchMatrix.ShelvedSwitches)
            .Union([PausedLaneTowerKey, RemovedTowerChangeLayersKey])
            .Union(snapshot.Machine.IsU1 == false ? TcoSwitchMatrix.U1SpecificSwitches : []);
        string? overrides = snapshot.Matrix?.ToConfigurationOverridesJson()
            ?? (forcedOff.IsEmpty ? null : JsonSerializer.Serialize(forcedOff.Order(StringComparer.Ordinal)
                .ToDictionary(key => key, _ => "0", StringComparer.Ordinal)));
        return new(document.RootElement.Clone(), sha, null, overrides, sessionId);
    }
}
