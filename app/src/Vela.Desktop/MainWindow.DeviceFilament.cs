using System.Globalization;
using Vela.Application;
using Vela.Application.Device;
using Vela.Application.Device.Control;
using Vela.Contracts;
using Vela.Desktop.Device;
namespace Vela.Desktop;

/// <summary>A device page filament slot opens the material settings window (<see cref="DeviceFilamentDialog"/>). Confirm sends
/// SET_PRINT_FILAMENT_CONFIG through the device controller (the gate is unchanged), remembers the preset per printer and head,
/// and stores a typed K in the preset (a system preset is saved as a standalone user preset "name K set"; the system preset is
/// never changed). K is never sent to the printer.</summary>
public sealed partial class MainWindow
{
    internal Task? DeviceFilamentTask { get; private set; }
    internal DeviceFilamentDialog? OpenDeviceFilamentDialog { get; private set; }
    internal Func<DeviceFilamentDialog, Task<DeviceFilamentResult?>>? DeviceFilamentDialogHost { get; set; }
    internal Func<string, string, string, IReadOnlyDictionary<string, string>, bool, Task<KernelResult>>? DeviceFilamentPresetSaver { get; set; }
    /// <summary>Remembered presets per printer and head; tests point it at a scratch file.</summary>
    internal DeviceFilamentPresetStore DeviceFilamentMemory { get; set; } = new(Path.Combine(DataRoot.Root, "preferences.json"));

    private async Task OpenDeviceFilamentAsync(int head)
    {
        if (deviceMonitor is not { } monitor || closing || OpenDeviceFilamentDialog is not null) return;
        var printerKey = monitor.Address.PrinterKey;
        var (catalog, users, failed) = await DeviceFilamentListsAsync();
        if (closing || !ReferenceEquals(deviceMonitor, monitor)) return;
        var memory = await Task.Run(() => DeviceFilamentMemory.LoadAsync(printerKey));
        var flow = await Task.Run(Vela.Application.Device.FlowCalibrationStore.InDirectory(CalibrationRoot).Load);
        var status = monitor.Current.Status;
        var filament = status?.Filament(head);
        var nozzle = status?.Heater(PrinterStatusSnapshot.HeaterObjectOf(head))?.NozzleDiameter;
        var printer = DeviceFilamentPresets.NozzlePrinter(catalog, nozzle);
        var (user, system) = DeviceFilamentPresets.Choices(catalog, users, printer);
        var shown = DeviceFilamentPresets.Shown([.. user, .. system], memory[head], filament, catalog, printer);
        var request = new DeviceFilamentRequest(head, filament, nozzle, user, system, shown, failed, status?.IsJobActive == true,
            setting => CheckDeviceCommand(DeviceCommand.SetFilament(head, setting)),
            FlowCalibrationOf(flow.Value, monitor, head));
        var dialog = new DeviceFilamentDialog(request);
        OpenDeviceFilamentDialog = dialog;
        DeviceFilamentResult? answer;
        try { answer = await (DeviceFilamentDialogHost ?? (async d => { await ShowWorkspaceDialogAsync(d.Window); return await d.Result; }))(dialog); }
        finally { OpenDeviceFilamentDialog = null; }
        if (answer is null || closing) return;
        // The printer changed while the window was open (another address, reconnect to another monitor): its choice was made for
        // the old printer's heads and nozzle, so nothing is sent or saved.
        if (!ReferenceEquals(deviceMonitor, monitor))
        {
            devicePage?.SetCommandStatus(LocalText.Get("The printer changed while the window was open. Nothing was changed."), true);
            return;
        }
        await ApplyDeviceFilamentAsync(head, printerKey, filament, users, answer);
    }

    /// <summary>Whether the printer measured the K the head uses now; null when the records could not be read.</summary>
    private static FlowCalibrationState? FlowCalibrationOf(FlowCalibrationFile? file, Vela.Application.Device.Agents.IPrinterMonitor monitor, int head) =>
        file is null ? null : FlowCalibrationState.Of(file, monitor.Current.Info?.Hostname ?? monitor.Address.BaseUri.Host, monitor.Current.Status, head);

    /// <summary>slicer-cli `ui device_filament` (test only): the material settings window for a simulated head with this
    /// instance's real preset lists. Nothing is ever sent: Confirm only closes it. Ends when the window closes.</summary>
    internal async Task ShowCliDeviceFilamentAsync(int head, bool official, bool empty)
    {
        if (closing || OpenDeviceFilamentDialog is not null) return;
        var (catalog, users, failed) = await DeviceFilamentListsAsync();
        var filament = new HeadFilament(head, "PLA", "Snapmaker", "Matte", "F4511EFF", !empty) { Official = official };
        const double nozzle = 0.4;
        var printer = DeviceFilamentPresets.NozzlePrinter(catalog, nozzle);
        var (user, system) = DeviceFilamentPresets.Choices(catalog, users, printer);
        var shown = DeviceFilamentPresets.Shown([.. user, .. system], null, filament, catalog, printer);
        var request = new DeviceFilamentRequest(head, filament, nozzle, user, system, shown, failed, false,
            _ => empty ? GateDecision.Refuse(GateRefusal.FilamentNotLoaded, "simulated") : new GateDecision(true, GateRefusal.None, "simulated", null));
        var dialog = new DeviceFilamentDialog(request);
        OpenDeviceFilamentDialog = dialog;
        DialogChrome.Apply(dialog.Window);
        try { await dialog.Window.ShowDialog(DialogOwner); }
        finally { OpenDeviceFilamentDialog = null; }
    }

    /// <summary>The Snapmaker catalog and user presets: the sidebar's when it holds Snapmaker's, else read.</summary>
    private async Task<(PresetCatalog? Catalog, UserPresetList? Users, bool Failed)> DeviceFilamentListsAsync()
    {
        const string vendor = DeviceFilamentPresets.CatalogVendor;
        var catalog = presetCatalogVendor == vendor && !presetCatalogStale ? presetCatalog : null;
        var users = userPresetsVendor == vendor ? userPresets : null;
        try
        {
            if (catalog is null && await (PresetCatalogSource ?? (v => editor.GetPresetCatalogAsync(v)))(vendor) is { IsSuccess: true } c) catalog = c.Value;
            if (users is null && await (UserPresetSource ?? (v => editor.GetUserPresetsAsync(v)))(vendor) is { IsSuccess: true } u) users = u.Value;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
        { Vela.Application.Diagnostics.AppLog.Warning("device-filament", "preset lists: " + ex.Message); }
        return (catalog, users, catalog is null || users is null);
    }

    private async Task ApplyDeviceFilamentAsync(int head, string printerKey, HeadFilament? filament, UserPresetList? users, DeviceFilamentResult answer)
    {
        var preset = answer.Preset;
        // What the printer holds afterwards: the fields sent, else the ones it reports (a K-only change sends nothing).
        var fields = answer.Setting ?? (filament is { } f ? new FilamentSetting(f.Vendor ?? "", f.Type ?? "", f.SubType ?? "", f.ColorRgba ?? "") : null);
        if (answer.Setting is { } setting)
        {
            var run = RunDeviceCommandAsync(DeviceCommand.SetFilament(head, setting));
            DeviceCommandTask = run;
            if (await run is not { Outcome: DeviceCommandOutcome.Sent }) return;   // refused or failed: no preset write
        }
        if (closing) return;
        var remembered = preset?.Name;
        if (answer.K is { } k && preset is not null)
        {
            var saved = await SaveDeviceFilamentKAsync(preset, users, k);
            if (closing) return;
            if (saved.Name is { } name)
            {
                remembered = name;
                devicePage?.SetCommandStatus(string.Format(CultureInfo.CurrentCulture, LocalText.Get("K {0} saved in filament preset \"{1}\"."),
                    k.ToString("R", CultureInfo.InvariantCulture), name), false);
            }
            else devicePage?.SetCommandStatus(string.Format(CultureInfo.CurrentCulture, LocalText.Get("K was not saved: {0} {1}"), saved.Result.ErrorCode,
                LocalText.Get(saved.Result.Message ?? "")), true);
        }
        if (remembered is not null && fields is not null)
        {
            var stored = await Task.Run(() => DeviceFilamentMemory.SaveAsync(printerKey, head, new(remembered, fields.Vendor, fields.Type, fields.SubType)));
            if (!stored.IsSuccess) Vela.Application.Diagnostics.AppLog.Warning("device-filament", "preset not remembered: " + stored.ErrorCode + " " + stored.Message);
        }
    }

    /// <summary>K (and pressure advance on) into the preset. System preset: a standalone user preset "name K set" (not
    /// overwriting an existing file); user preset: overwritten with its own values plus K. Returns the preset written (null: failed).</summary>
    private async Task<(string? Name, KernelResult Result)> SaveDeviceFilamentKAsync(DeviceFilamentChoice preset, UserPresetList? users, double k)
    {
        var saver = DeviceFilamentPresetSaver ?? ((v, n, p, c, o) => editor.SaveUserFilamentPresetAsync(n, p, c, o, vendor: v));
        Task<KernelResult> save(string n, string p, IReadOnlyDictionary<string, string> c, bool o) => saver(DeviceFilamentPresets.CatalogVendor, n, p, c, o);
        var items = preset.PressureAdvanceItems;
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        string name = preset.Name, parent;
        bool overwrite;
        if (!preset.User)
        {
            var taken = (users?.Filaments ?? []).Select(u => u.Name).ToHashSet(StringComparer.Ordinal);
            name = editor.CalibratedPresetName(preset.Name, LocalText.Get("K set"));
            for (var i = 2; taken.Contains(name); i++) name = editor.CalibratedPresetName(preset.Name, LocalText.Get("K set") + " " + i.ToString(CultureInfo.InvariantCulture));
            parent = preset.Name; overwrite = false;
        }
        else
        {
            if (users?.Filaments?.FirstOrDefault(u => u.Name == preset.Name) is not { } entry) return (null, new(ErrorCode.InvalidArgument, "The user preset is no longer listed."));
            foreach (var (key, value) in entry.Values)
                if (!FilamentPresetValues.Excluded(key) || FilamentPresetValues.CompatibilityKeys.Contains(key)) values[key] = value;
            parent = entry.Inherits.Length != 0 ? entry.Inherits : entry.Name;
            overwrite = true;
        }
        values["pressure_advance"] = DeviceFilamentPresets.KValue(k, items);
        values["enable_pressure_advance"] = string.Join(',', Enumerable.Repeat("1", Math.Max(1, items)));
        KernelResult result;
        try { result = await save(name, parent, values, overwrite); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException) { result = new(ErrorCode.WorkerExited, ex.Message); }
        if (!result.IsSuccess) return (null, result);
        ReloadUserPresets();
        MarkPresetCatalogStale();
        PostRefreshScene();
        return (name, result);
    }
}
