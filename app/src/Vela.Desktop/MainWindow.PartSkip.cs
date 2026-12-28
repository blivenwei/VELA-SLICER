using System.Collections.Immutable;
using Avalonia;
using Avalonia.Controls;
using Vela.Application.Device;
using Vela.Application.Device.Agents;
using Vela.Application.Device.Control;
using Vela.Desktop.Device;
using Vela.Rendering;
namespace Vela.Desktop;

/// <summary>Skipping parts of the running print: the device page's button and the live print window open <see cref="PartSkipDialog"/>;
/// every command goes through the device controller and its gate.</summary>
public sealed partial class MainWindow
{
    internal Task? PartSkipTask { get; private set; }
    internal PartSkipDialog? OpenPartSkipDialog { get; private set; }
    /// <summary>Test seam: shows the dialog. Default: modal over the window it was opened from.</summary>
    internal Func<PartSkipDialog, Task>? PartSkipDialogHost { get; set; }

    private async Task OpenPartSkipAsync(string? part, Window? owner = null)
    {
        if (OpenPartSkipDialog is { } open) { if (part is not null) open.Choose(part); open.Window.Activate(); return; }
        if (closing || deviceMonitor is not { } monitor || monitor.Current.Status is not { } status || !CheckDeviceCommand(PartSkipDialog.Probe(status)).Allowed) return;
        var file = status.Filename;
        var dialog = new PartSkipDialog(file, (names, stop) => SendPartSkipAsync(monitor, file, names, stop), part);
        OpenPartSkipDialog = dialog;
        dialog.Update(status);
        RefreshSharedDevicePresentation();   // the status is read at the device page's rate while the window is open
        try
        {
            if (PartSkipDialogHost is { } host) await host(dialog);
            else if (owner is null) await ShowWorkspaceDialogAsync(dialog.Window);
            else { DialogChrome.Apply(dialog.Window); await dialog.Window.ShowDialog(owner); }
        }
        finally { OpenPartSkipDialog = null; if (!closing) RefreshSharedDevicePresentation(); }
    }

    private async Task<DeviceCommandRecord?> SendPartSkipAsync(IPrinterMonitor monitor, string? file, ImmutableArray<string> names, bool stop)
    {
        // the choice was made for this printer and this print
        if (closing || !ReferenceEquals(deviceMonitor, monitor) || monitor.Current.Status is not { IsJobActive: true } status || status.Filename != file) return null;
        var run = RunDeviceCommandAsync(stop ? DeviceCommand.Cancel(true) : DeviceCommand.SkipParts(file, names, true));
        DeviceCommandTask = run;
        return await run;
    }

    /// <summary>The open dialog and the live print window's button follow the printer.</summary>
    private void RenderPartSkip(DeviceSnapshot? snapshot)
    {
        var status = snapshot is { Connection: DeviceConnectionState.Connected } ? snapshot.Status : null;
        OpenPartSkipDialog?.Update(status);
        if (liveWindow is null) return;
        var decision = CheckDeviceCommand(PartSkipDialog.Probe(status));
        liveWindow.SetSkipParts(decision.Allowed, DeviceControlPanel.RefusalText(decision.Refusal));
    }

    private string? LivePartAt(Point at) =>
        deviceMonitor?.Current.Status is { } status && liveWindow?.Viewport.RayAt(at) is { } ray ? PartSkipDialog.Hit(status.Parts, ray, status.Toolhead is { Position: { IsDefault: false, Length: > 2 } p } ? p[2] : 0) : null;
}
