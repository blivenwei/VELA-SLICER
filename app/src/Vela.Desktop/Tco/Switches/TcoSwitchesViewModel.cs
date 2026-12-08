using Vela.Application.Tco.Switches;

namespace Vela.Desktop.Tco.Switches;

/// <summary>Data side of the settings panel. All decisions come from <see cref="TcoSwitchService"/>; this only fetches
/// snapshots and forwards edits.</summary>
public sealed class TcoSwitchesViewModel : IDisposable
{
    private readonly TcoSwitchService service;
    private int refreshGeneration;
    private bool disposed;

    public TcoSwitchesViewModel(TcoSwitchService service)
    {
        this.service = service ?? throw new ArgumentNullException(nameof(service));
        service.Changed += OnServiceChanged;
    }

    public TcoSwitchSnapshot? Snapshot { get; private set; }
    public string? Error { get; private set; }

    public event Action? Changed;

    public async Task RefreshAsync(CancellationToken ct = default)
    {
        int generation = Interlocked.Increment(ref refreshGeneration);
        TcoSwitchSnapshot? snapshot = null; string? error = null;
        try { snapshot = await service.GetSnapshotAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException) { error = ex.Message; }
        if (disposed || generation != Volatile.Read(ref refreshGeneration)) return;
        Snapshot = snapshot ?? Snapshot; Error = error;
        Changed?.Invoke();
    }

    /// <summary>Sets the switch in the current project (blank: back to this computer's default). A service not bound to a scene
    /// stores the local default instead.</summary>
    public void SetOverride(string key, string? value)
    {
        var text = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        if (!service.EditsProject) { service.SetOverride(key, text); return; }
        _ = SetProjectValueAsync(key, text);
    }

    private async Task SetProjectValueAsync(string key, string? text)
    {
        string? error = null;
        try
        {
            var result = await service.SetProjectValueAsync(key, text, CancellationToken.None).ConfigureAwait(false);
            if (!result.IsSuccess) error = result.Message ?? result.ErrorCode.ToString();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException) { error = ex.Message; }
        if (error is null || disposed) return;
        Error = error;
        // The project kept its value: show it again.
        await RefreshAsync().ConfigureAwait(false);
    }

    /// <summary>"Set as default": this computer's value for new projects (blank clears it); the open project keeps its value.</summary>
    public void SetDefault(string key, string? value) => service.SetOverride(key, string.IsNullOrWhiteSpace(value) ? null : value.Trim());

    public void SetTableChoice(TcoFactoryTableChoice choice) => service.Update(s => s with { TableChoice = choice });
    public void SetFirmwareFamily(TcoFirmwareFamily family) => service.Update(s => s with { FirmwareFamily = family });
    public void SetFirmwareVersion(string? version)
        => service.Update(s => s with { FirmwareVersion = string.IsNullOrWhiteSpace(version) ? null : version.Trim() });
    public void SetIndependentHotends(bool? value) => service.Update(s => s with { IndependentHotends = value });

    private void OnServiceChanged() { if (!disposed) _ = RefreshAsync(); }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        service.Changed -= OnServiceChanged;
    }
}
