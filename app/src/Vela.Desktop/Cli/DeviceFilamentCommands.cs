using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Vela.Contracts;
namespace Vela.Desktop.Cli;

/// <summary>The device page's material settings window with a simulated head, for screenshots.</summary>
internal static class DeviceFilamentCommands
{
    [CliCommand("ui", Name = "device_filament", Description = "Test only: open the device page's material settings window for a simulated "
        + "head (Snapmaker PLA Matte, 0.4 mm nozzle) with this instance's preset lists; --official / --empty simulate RFID or empty heads; --picker "
        + "also opens the filament picker and --tab user|system shows a page; --close closes both. Sends nothing to any printer. Isolated instances "
        + "only unless --allow-owner-instance.", Tags = ["test"])]
    [CliArg("head", "Head 1-4 (default 1).")]
    [CliArg("official", "Simulate official (RFID) filament: the read-only card.", Flag = true)]
    [CliArg("empty", "Simulate an empty head.", Flag = true)]
    [CliArg("picker", "Also open the filament picker.", Flag = true)]
    [CliArg("tab", "The picker page: user (user presets) or system (system presets).")]
    [CliArg("close", "Close the windows.", Flag = true)]
    [CliArg("allow_owner_instance", "Allow this on an instance slicer-cli did not start.", Flag = true)]
    private static async Task<CliReply> DeviceFilament(CliContext c)
    {
        if (!DeviceCommands.IsolatedInstance && !c.Flag("allow_owner_instance"))
            return CliContext.Refused(ErrorCode.Unsupported, "owner_instance", "ui.device_filament runs on isolated instances only (or give --allow-owner-instance).");
        var (window, error) = c.Workspace();
        if (error is not null) return error;
        var dialog = window!.OpenDeviceFilamentDialog;
        if (c.Flag("close"))
        {
            if (dialog is null) return CliContext.Failed(ErrorCode.InvalidArgument, "not_open", "The material settings window is not open.");
            dialog.OpenPicker?.Window.Close();
            await ContextMenuCommands.Settle();
            dialog.Window.Close();
            await ContextMenuCommands.Settle();
            return CliContext.Ok(new JsonObject { ["closed"] = true });
        }
        if (dialog is null)
        {
            var head = c.Arg("head") is { Length: > 0 } h ? (int.TryParse(h, out var n) && n is >= 1 and <= 4 ? n - 1 : -1) : 0;
            if (head < 0) return CliContext.Usage("--head takes 1-4.");
            if (CliContext.Admit(window) is { } refused) return refused;
            var target = window;
            bool official = c.Flag("official"), empty = c.Flag("empty");
            using (ExecutionContext.SuppressFlow()) Dispatcher.UIThread.Post(() => _ = target.ShowCliDeviceFilamentAsync(head, official, empty));
            for (var i = 0; i < 100 && (dialog = target.OpenDeviceFilamentDialog) is null; i++) await ContextMenuCommands.Settle();
            if (dialog is null) return CliContext.Failed(ErrorCode.InternalError, "not_opened", "The material settings window did not open.");
            for (var i = 0; i < 50 && !dialog.Window.IsVisible; i++) await ContextMenuCommands.Settle();
        }
        if (c.Flag("picker") && dialog.OpenPicker is null)
        {
            var open = dialog;
            using (ExecutionContext.SuppressFlow()) Dispatcher.UIThread.Post(() => open.PresetBox.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
            for (var i = 0; i < 50 && dialog.OpenPicker is not { Window.IsVisible: true }; i++) await ContextMenuCommands.Settle();
        }
        if (c.Arg("tab") is { Length: > 0 } tab)
        {
            if (dialog.OpenPicker is not { } picker) return CliContext.Usage("--tab needs the picker (--picker).");
            if (tab is not ("user" or "system")) return CliContext.Usage("--tab takes user or system.");
            picker.SetTab(tab == "user" ? 0 : 1);
            await ContextMenuCommands.Settle();
        }
        return CliContext.Ok(new JsonObject
        {
            ["dialog"] = CliContext.DialogName(dialog.OpenPicker?.Window ?? dialog.Window),
            ["preset"] = dialog.PresetBox.Content is Grid g && g.Children.OfType<TextBlock>().FirstOrDefault() is { } t ? t.Text : null,
            ["picker_tab"] = dialog.OpenPicker?.Tab,
        });
    }
}
