using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Vela.Application;
using Vela.Application.FilamentSync;
using Vela.Contracts;
namespace Vela.Desktop;

public sealed partial class MainWindow
{
    private sealed record DeviceRecipeLibrary(string DeviceKey, FilamentSyncEntry[] Sources, MixedFilamentState State);
    private DeviceRecipeLibrary? deviceRecipeLibrary;

    private string DeviceRecipeKey(IReadOnlyList<FilamentSyncEntry> machine) =>
        (deviceMonitor?.Address.PrinterKey ?? "") + "|" + JsonSerializer.Serialize(machine);

    private async Task<bool> EnsureDeviceRecipeLibraryAsync(EditorSession source, IReadOnlyList<FilamentSyncEntry> machine)
    {
        if (machine.Count != 4 || machine.Any(m => m.IsNone))
        { await SyncNotice(LocalText.Get("Four loaded nozzle filaments are required to create device recipes."), false); return false; }
        var key = DeviceRecipeKey(machine);
        var existing = deviceRecipeLibrary?.DeviceKey == key ? deviceRecipeLibrary : null;
        var colors = machine.Select(m => m.Colour).ToArray();
        var types = machine.Select(m => m.Type).ToArray();
        var result = existing is null ? await source.QueryMixedFilamentLibraryAsync(colors, types, "")
            : new KernelResult<MixedFilamentState>(ErrorCode.Success, existing.State);
        if (!result.IsSuccess || result.Value is null)
        { ReportPresentationError(new(result.ErrorCode, result.Message)); return false; }
        var state = result.Value;
        // Opening either dialog only describes this library; only the editor's explicit commit may add a device recipe.
        if (closing) return false;
        if (!ReferenceEquals(source, editor)) { await SyncNotice(LocalText.Get(SyncProjectChangedText), false); return false; }
        if (deviceMonitor?.Current is not { Connection: Vela.Application.Device.DeviceConnectionState.Connected, Status: { } current })
        { await SyncNotice(LocalText.Get(SyncNoPrinterText), true); return false; }
        if (DeviceRecipeKey(FilamentSyncService.MachineEntries(current)) != key)
        { await SyncNotice(LocalText.Get(SyncPrinterChangedText), false); return false; }
        if (existing is null)
            deviceRecipeLibrary = new(key, machine.ToArray(), state);
        return true;
    }

    private bool DeviceLibraryIsCurrent(DeviceRecipeLibrary library, EditorSession source) =>
        !closing && ReferenceEquals(editor, source) && ReferenceEquals(deviceRecipeLibrary, library)
        && deviceMonitor?.Current is { Connection: Vela.Application.Device.DeviceConnectionState.Connected, Status: { } current }
        && DeviceRecipeKey(FilamentSyncService.MachineEntries(current)) == library.DeviceKey;

    private async Task OpenDeviceMixedFilamentAsync(ulong? stableId = null)
    {
        if (busy || closing || MixedFilamentOperation is { IsCompleted: false }) return;
        var source = editor;
        var connected = await ConnectedStatusAsync();
        if (closing || !ReferenceEquals(source, editor)) return;
        if (connected is null) { await SyncNotice(LocalText.Get(SyncNoPrinterText), true); return; }
        var machine = FilamentSyncService.MachineEntries(connected);
        if (!await EnsureDeviceRecipeLibraryAsync(source, machine) || deviceRecipeLibrary is not { } library) return;
        var recipe = stableId is null ? null : library.State.Recipes.FirstOrDefault(r => r.StableId == stableId);
        if (stableId is not null && recipe is null) return;
        var modelReferences = FilamentSyncService.DesignEntries(source.Document.Snapshot().ConfigurationJson)
            .Select(m => ((m.Index + 1).ToString(), m.Colour))
            .Concat(source.MixedFilaments?.Recipes.Where(r => r.Enabled && !r.Deleted)
                .Select(r => ("V" + r.VirtualId, r.DisplayColor)) ?? []).ToArray();
        var dialog = new MixedFilamentDialog(library.State, recipe, library.Sources.Select(m => m.Name).ToArray(),
            edit => source.QueryMixedFilamentLibraryAsync(library.Sources.Select(m => m.Colour).ToArray(),
                library.Sources.Select(m => m.Type).ToArray(), library.State.Definitions, edit),
            async edit =>
            {
                if (!DeviceLibraryIsCurrent(library, source)) return new(ErrorCode.Cancelled, LocalText.Get("Nozzle filaments changed. Reopen the device recipe library."));
                var candidate = await source.QueryMixedFilamentLibraryAsync(library.Sources.Select(m => m.Colour).ToArray(),
                    library.Sources.Select(m => m.Type).ToArray(), library.State.Definitions, edit);
                if (!candidate.IsSuccess || candidate.Value is null) return new(candidate.ErrorCode, candidate.Message);
                if (!DeviceLibraryIsCurrent(library, source)) return new(ErrorCode.Cancelled, LocalText.Get("Nozzle filaments changed. Reopen the device recipe library."));
                deviceRecipeLibrary = library with { State = candidate.Value };
                return new(ErrorCode.Success);
            }, modelReferences, source.Document.Snapshot().ConfigurationJson);
        dialog.Window.Title = LocalText.Get("Device mixed filament library");
        await dialog.Window.ShowDialog(DialogOwner);
        if (!closing && ReferenceEquals(source, editor)) RefreshScene();
    }

    private Control DeviceMixedFilamentLibrary(bool editable)
    {
        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(new TextBlock { Text = LocalText.Get("Device recipes · assign in Sync Filaments"),
            FontSize = ShellStyles.SidebarSecondaryFontSize, Foreground = ShellStyles.MutedInk, TextWrapping = Avalonia.Media.TextWrapping.Wrap });
        if (deviceRecipeLibrary is { } library && DeviceLibraryIsCurrent(library, editor))
            foreach (var recipe in FilamentSyncService.DeviceOnlyRecipes(editor.MixedFilaments, library.Sources, library.State))
            {
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"), ColumnSpacing = 6 };
                row.Children.Add(ShellStyles.FilamentBadge(Avalonia.Media.Color.Parse(recipe.DisplayColor), recipe.VirtualId.ToString(), 28));
                AddAt(row, new TextBlock { Text = LocalText.Get("Mixed filament") + " " + recipe.VirtualId, VerticalAlignment = VerticalAlignment.Center }, column: 1);
                var edit = new Button { Content = LocalText.Get("Edit"), IsEnabled = editable };
                edit.Click += (_, _) => MixedFilamentOperation = OpenDeviceMixedFilamentAsync(recipe.StableId);
                var delete = new Button { Content = LocalText.Get("Delete"), IsEnabled = editable };
                delete.Click += async (_, _) =>
                {
                    var result = await editor.QueryMixedFilamentLibraryAsync(library.Sources.Select(m => m.Colour).ToArray(),
                        library.Sources.Select(m => m.Type).ToArray(), library.State.Definitions, new("delete", StableId: recipe.StableId));
                    if (result.IsSuccess && result.Value is { } next && DeviceLibraryIsCurrent(library, editor))
                    { deviceRecipeLibrary = library with { State = next }; RefreshScene(); }
                    else if (!result.IsSuccess) ReportPresentationError(new(result.ErrorCode, result.Message));
                };
                AddAt(row, edit, column: 2); AddAt(row, delete, column: 3); panel.Children.Add(row);
            }
        return panel;
    }
}
