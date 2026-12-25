using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using Vela.Application;
using Vela.Application.Device.Camera;
using Vela.Contracts;
namespace Vela.Desktop.Cli;

/// <summary>The printer read-only (what the device page already polls), the diagnostic bundle, and pressing a dialog button for dialog
/// tests.</summary>
internal static class DeviceCommands
{
    private static (DesktopDeviceRuntime.Connection? Device, CliReply? Error) Device(CliContext c)
    {
        var (window, error) = c.Workspace();
        if (error is not null) return (null, error);
        return window!.CliDevice is { } device ? (device, null)
            : (null, CliContext.Failed(ErrorCode.InvalidArgument, "no_printer", "No printer address is set (Device tab)."));
    }

    [CliCommand("printer", Description = "The printer as the device page last read it: connection, job, progress, layer, temperatures. "
        + "Sends nothing new to the printer.", Tags = ["read"])]
    private static Task<CliReply> Status(CliContext c)
    {
        var (device, error) = Device(c);
        if (error is not null) return Task.FromResult(error);
        var now = device!.Monitor.Current;
        var s = now.Status;
        return Task.FromResult(CliContext.Ok(new JsonObject
        {
            ["printer"] = now.Address.PrinterKey,
            ["connection"] = now.Connection.ToString(),
            ["stale"] = now.IsStale,
            ["last_update"] = now.LastUpdate?.ToString("O"),
            ["last_error"] = now.LastError,
            ["hostname"] = now.Info.Hostname,
            ["software"] = now.Info.SoftwareVersion,
            ["state"] = s?.State.ToString(),
            ["klippy"] = s?.KlippyState,
            ["file"] = s?.Filename,
            ["progress"] = s?.Progress,
            ["layer"] = s?.CurrentLayer,
            ["layers"] = s?.TotalLayers,
            ["print_duration_s"] = s?.PrintDuration,
            ["remaining_s"] = now.Remaining.RemainingSeconds,
            ["active_tool"] = s?.ActiveTool,
            ["message"] = s?.DisplayMessage ?? s?.PrintMessage,
            ["heaters"] = s is null ? null : new JsonArray(s.Heaters.Select(h => (JsonNode?)new JsonObject
                { ["name"] = h.Name, ["temperature"] = h.Temperature, ["target"] = h.Target }).ToArray()),
        }));
    }

    [CliCommand("printer", Description = "Filament loaded in each head, as the device page last read it.", Tags = ["read"])]
    private static Task<CliReply> Filaments(CliContext c)
    {
        var (device, error) = Device(c);
        if (error is not null) return Task.FromResult(error);
        var s = device!.Monitor.Current.Status;
        var heads = s is null || s.Filaments.IsDefaultOrEmpty ? new JsonArray() : new JsonArray(s.Filaments.Select(f => (JsonNode?)new JsonObject
        {
            ["head"] = f.Head + 1, ["present"] = f.Present, ["type"] = f.Type, ["vendor"] = f.Vendor, ["sub_type"] = f.SubType, ["color"] = f.ColorRgba, ["official"] = f.Official,
        }).ToArray());
        return Task.FromResult(CliContext.Ok(new JsonObject { ["stale"] = device.Monitor.Current.IsStale, ["heads"] = heads }));
    }

    [CliCommand("printer", Description = "Save one camera frame to a file (the device page's camera, read-only).", Tags = ["read"])]
    [CliArg("path", "Target image file (.jpg).", Positional = true, Required = true)]
    [CliArg("timeout", "Seconds to wait for a frame (default 20).")]
    private static async Task<CliReply> Camera(CliContext c)
    {
        var (window, error) = c.Workspace();
        if (error is not null) return error;
        var (device, missing) = Device(c);
        if (missing is not null) return missing;
        string path;
        try { path = Path.GetFullPath(c.Arg("path")!); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return CliContext.Usage("path: " + ex.Message); }
        var timeout = c.Number("timeout");
        var now = device!.Monitor.Current;
        var endpoint = MainWindow.PrinterAgents.For(now.Address).ResolveCamera(now.Address, now.Info.Webcams ?? []);
        if (!endpoint.IsUsable) return CliContext.Failed(ErrorCode.Unsupported, "no_camera", "The printer has no usable camera (" + endpoint.Note + ").");
        var frame = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var stream = window!.CliCameraFactory(endpoint);
        stream.FrameReceived += bytes => frame.TrySetResult(bytes);
        stream.Start();
        var first = await Task.WhenAny(frame.Task, Task.Delay(TimeSpan.FromSeconds(timeout.Value ?? 20)), CliHost.Stopping);
        await stream.StopAsync();
        if (first == CliHost.Stopping) return CliContext.Refused(ErrorCode.Cancelled, "app_closing", "The app is closing.");
        if (first != frame.Task)
            return CliContext.Failed(ErrorCode.IoError, "no_frame", "No camera frame arrived: " + stream.Status.State + " " + stream.Status.Error);
        var bytes = await frame.Task;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, bytes);
        return CliContext.Ok(new JsonObject { ["path"] = path, ["bytes"] = bytes.Length, ["camera"] = endpoint.Name });
    }

    [CliCommand("diag", Description = "Write the diagnostic bundle (Export diagnostic bundle) to a .zip.", Tags = ["read"])]
    [CliArg("path", "Target .zip file.", Positional = true, Required = true)]
    [CliArg("gcode", "Include the active plate's G-code.", Flag = true)]
    private static async Task<CliReply> Export(CliContext c)
    {
        var (window, error) = c.Workspace();
        if (error is not null) return error;
        string path;
        try { path = Path.GetFullPath(c.Arg("path")!); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return CliContext.Usage("path: " + ex.Message); }
        var written = await window!.CliWriteDiagnosticsAsync(path, c.Flag("gcode"));
        if (!written.IsSuccess) return CliContext.Failed(new KernelResult(written.ErrorCode, written.Message));
        return CliContext.Ok(new JsonObject { ["path"] = path, ["bytes"] = new FileInfo(path).Length, ["gcode"] = written.Value!.GcodeIncluded });
    }

    internal static bool IsolatedInstance => File.Exists(Path.Combine(DataRoot.Root, CliProtocol.StartedMarkerFile));

    [CliCommand("ui", Description = "Test only: click a button of the project tab like the user, found by its Name or its automation name "
        + "(e.g. a model card's title), a plugin list card by its title, or an item of a visible button's own menu by its Name (e.g. FilamentEdit_2 of the filament slot's "
        + "\u22ef button). Never a button that sends to the printer. Dialogs the click opens are shown as for the user (answer them with "
        + "ui.dialog_answer); with --answer the click's flow answers them instead. Refused on the owner's instance unless --allow-owner-instance.",
        Tags = ["test"])]
    [CliArg("button", "The button's Name or automation name (the first visible, enabled match).", Positional = true, Required = true)]
    [CliArg("allow_owner_instance", "Allow this on an instance slicer-cli did not start.", Flag = true)]
    private static Task<CliReply> Click(CliContext c)
    {
        if (!IsolatedInstance && !c.Flag("allow_owner_instance"))
            return Task.FromResult(CliContext.Refused(ErrorCode.Unsupported, "owner_instance", "ui.click runs on isolated instances only (or give --allow-owner-instance)."));
        var (window, error) = c.Workspace();
        if (error is not null) return Task.FromResult(error);
        if (CliContext.Admit(window!) is { } refused) return Task.FromResult(refused);
        var name = c.Arg("button")!;
        if (CliCall.DeviceButtons.Contains(name)) return Task.FromResult(CliContext.Refused(ErrorCode.Unsupported, "refused_device", "The command line never presses " + name + "."));
        var roots = c.Host.CliRoots(window!).Append(window!).Concat(c.Host.HostWindow is { } tabs ? [tabs] : []);
        // The reply comes before the click's async work ends: without --answer that work runs as a user's click, so its dialogs show.
        void Press(Action click) { if (CliCall.Current is { Answers.Count: > 0 }) click(); else CliCall.Detached(click); }
        var target = roots.SelectMany(r => r.GetLogicalDescendants().OfType<Button>().Prepend(r as Button).OfType<Button>())
            .FirstOrDefault(b => (b.Name == name || Avalonia.Automation.AutomationProperties.GetName(b) == name) && b.IsEffectivelyVisible && b.IsEffectivelyEnabled);
        if (target is null)
        {
            // An item of a visible, enabled button's own menu (the filament slot's "Edit").
            var item = roots.SelectMany(r => r.GetLogicalDescendants().OfType<Button>()).Where(b => b.IsEffectivelyVisible && b.IsEffectivelyEnabled)
                .SelectMany(b => b.ContextMenu?.ItemsSource?.OfType<MenuItem>() ?? []).FirstOrDefault(m => m.Name == name && m.IsEnabled);
            if (item is null)
            {
                // A plugin list card (home sources), found by its automation name, clicked like the left mouse button.
                var card = roots.SelectMany(r => r.GetVisualDescendants().OfType<Border>())
                    .FirstOrDefault(b => b.Name == "PluginItem" && Avalonia.Automation.AutomationProperties.GetName(b) == name && b.IsEffectivelyVisible && b.IsEffectivelyEnabled);
                var activated = false;
                if (card is not null) Press(() => activated = Vela.Desktop.PluginUi.Controls.ItemGrid.Activate(card));
                if (activated) return Task.FromResult(CliContext.Ok(new JsonObject { ["clicked"] = name, ["card"] = true }));
                return Task.FromResult(CliContext.Failed(ErrorCode.InvalidArgument, "not_found", "No visible, enabled button " + name + "."));
            }
            Press(() => item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)));
            return Task.FromResult(CliContext.Ok(new JsonObject { ["clicked"] = name }));
        }
        // a radio button (e.g. DecalEffect_inlay) is checked as a user's click checks it; the click event alone does not
        if (target is RadioButton radio) Press(() => radio.IsChecked = true);
        else if (target is CheckBox check) Press(() => check.IsChecked = check.IsChecked != true);
        else Press(() => target.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
        return Task.FromResult(CliContext.Ok(new JsonObject { ["clicked"] = name }));
    }

    [CliCommand("ui", Description = "Test only: the pointer onto a plugin list card, found by its title, as when the user hovers it: an "
        + "animated cover (GIF, animated WebP) plays until the pointer leaves (--leave) or another card is hovered. Refused on the owner's "
        + "instance unless --allow-owner-instance.", Tags = ["test"])]
    [CliArg("card", "The card's title (its automation name; the first visible match).", Positional = true, Required = true)]
    [CliArg("leave", "The pointer leaves the card instead.", Flag = true)]
    [CliArg("allow_owner_instance", "Allow this on an instance slicer-cli did not start.", Flag = true)]
    private static Task<CliReply> Hover(CliContext c)
    {
        if (!IsolatedInstance && !c.Flag("allow_owner_instance"))
            return Task.FromResult(CliContext.Refused(ErrorCode.Unsupported, "owner_instance", "ui.hover runs on isolated instances only (or give --allow-owner-instance)."));
        var (window, error) = c.Workspace();
        if (error is not null) return Task.FromResult(error);
        var name = c.Arg("card")!;
        var roots = c.Host.CliRoots(window!).Append(window!).Concat(c.Host.HostWindow is { } tabs ? [tabs] : []);
        var card = roots.SelectMany(r => r.GetVisualDescendants().OfType<Border>())
            .FirstOrDefault(b => b.Name == "PluginItem" && Avalonia.Automation.AutomationProperties.GetName(b) == name && b.IsEffectivelyVisible);
        if (card is null || !Vela.Desktop.PluginUi.Controls.ItemGrid.Hover(card, !c.Flag("leave")))
            return Task.FromResult(CliContext.Failed(ErrorCode.InvalidArgument, "not_found", "No visible card " + name + "."));
        return Task.FromResult(CliContext.Ok(new JsonObject { ["hovered"] = name, ["leave"] = c.Flag("leave") }));
    }

    [CliCommand("ui", Description = "Test only: type text into a visible, enabled text box like the user (replacing its text), found by its Name, "
        + "automation name or placeholder text (e.g. the home source search box \"搜索模型\"); --enter then presses Enter (a plugin box submits). "
        + "With --dialog the box is looked up in the open dialog (e.g. Parameter_fil2_nozzle_temperature of FilamentSettingsDialog), with "
        + "--window in a top-level window by its Name or title (e.g. a plugin's popup window, see ui.window). The text is set on the box "
        + "itself: no window is activated and no key goes through the keyboard (owner 12-05: tests never type with the real keyboard). "
        + "Refused on the owner's instance unless --allow-owner-instance.", Tags = ["test"])]
    [CliArg("box", "The text box's Name, automation name or placeholder text (the first visible, enabled match).", Positional = true, Required = true)]
    [CliArg("text", "The text to put in the box.", Positional = true, Required = true)]
    [CliArg("enter", "Press Enter after typing.", Flag = true)]
    [CliArg("dialog", "Look in the open dialog instead of the project tab.", Flag = true)]
    [CliArg("window", "Look in this top-level window (Name or title) instead of the project tab.")]
    [CliArg("allow_owner_instance", "Allow this on an instance slicer-cli did not start.", Flag = true)]
    private static Task<CliReply> Type(CliContext c)
    {
        if (!IsolatedInstance && !c.Flag("allow_owner_instance"))
            return Task.FromResult(CliContext.Refused(ErrorCode.Unsupported, "owner_instance", "ui.type runs on isolated instances only (or give --allow-owner-instance)."));
        IEnumerable<Control> roots;
        if (c.Arg("window") is { } windowName)
        {
            var all = (Avalonia.Application.Current?.ApplicationLifetime as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.Windows ?? [];
            if (all.FirstOrDefault(w => (w.Name == windowName || w.Title == windowName) && w.IsVisible) is not { } top)
                return Task.FromResult(CliContext.Failed(ErrorCode.InvalidArgument, "not_found", "No visible window " + windowName + "."));
            roots = [top];
        }
        else
        {
            var (window, error) = c.Workspace();
            if (error is not null) return Task.FromResult(error);
            if (c.Flag("dialog"))
            {
                // the dialog is what the user types into while it is open; the project must not be busy
                if (CliContext.OpenDialog() is not { } dialog) return Task.FromResult(CliContext.Failed(ErrorCode.InvalidArgument, "not_open", "No dialog is open."));
                if (window!.CliBusy) return Task.FromResult(CliContext.Busy("The project is busy."));
                roots = [dialog];
            }
            else
            {
                if (CliContext.Admit(window!) is { } refused) return Task.FromResult(refused);
                roots = c.Host.CliRoots(window!).Append(window!).Concat(c.Host.HostWindow is { } tabs ? [tabs] : []);
            }
        }
        var name = c.Arg("box")!;
        var box = roots.SelectMany(r => r.GetVisualDescendants().OfType<TextBox>())
            .FirstOrDefault(b => (b.Name == name || Avalonia.Automation.AutomationProperties.GetName(b) == name || b.Watermark?.ToString() == name)
                && b.IsEffectivelyVisible && b.IsEffectivelyEnabled && !b.IsReadOnly)
            ?? roots.SelectMany(r => r.GetVisualDescendants().OfType<NumericUpDown>())
                .Where(n => (n.Name == name || Avalonia.Automation.AutomationProperties.GetName(n) == name) && n.IsEffectivelyVisible && n.IsEffectivelyEnabled && !n.IsReadOnly)
                .Select(n => n.GetVisualDescendants().OfType<TextBox>().FirstOrDefault()).FirstOrDefault(b => b is not null);
        if (box is null) return Task.FromResult(CliContext.Failed(ErrorCode.InvalidArgument, "not_found", "No visible, enabled text box " + name + "."));
        box.Text = c.Arg("text")!;
        if (c.Flag("enter"))
            box.RaiseEvent(new Avalonia.Input.KeyEventArgs { RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent, Key = Avalonia.Input.Key.Enter, Source = box });
        return Task.FromResult(CliContext.Ok(new JsonObject { ["typed"] = name, ["enter"] = c.Flag("enter") }));
    }

    [CliCommand("ui", Name = "select", Description = "Test only: choose an item of a drop-down list of the project tab like the user, the list found by its "
        + "Name or its automation name (e.g. DecalFilament_<object>_<key>, the filament box of a decal row in the object list; ui.tree lists "
        + "the names). <index> is the item's position in the list, 0-based (ui.get shows the chosen one as \"selected_index\"). The choice is "
        + "made on the list itself, so what the app does on a choice runs as for the user; no popup opens and nothing goes through the mouse "
        + "or the keyboard. Only a visible, enabled list, and only an item the open list offers. Dialogs the choice opens are shown as for "
        + "the user; with --answer the choice's flow answers them instead. Refused on the owner's instance unless --allow-owner-instance.",
        Tags = ["test"])]
    [CliArg("list", "The drop-down list's Name or automation name (the first visible, enabled match).", Positional = true, Required = true)]
    [CliArg("index", "0-based position of the item to choose.", Positional = true, Required = true)]
    [CliArg("allow_owner_instance", "Allow this on an instance slicer-cli did not start.", Flag = true)]
    private static Task<CliReply> SelectItem(CliContext c)
    {
        if (!IsolatedInstance && !c.Flag("allow_owner_instance"))
            return Task.FromResult(CliContext.Refused(ErrorCode.Unsupported, "owner_instance", "ui.select runs on isolated instances only (or give --allow-owner-instance)."));
        var (window, error) = c.Workspace();
        if (error is not null) return Task.FromResult(error);
        if (CliContext.Admit(window!) is { } refused) return Task.FromResult(refused);
        var index = c.Int("index");
        if (!index.IsSuccess) return Task.FromResult(CliContext.Usage(index.Message!));
        var roots = c.Host.CliRoots(window!).Append(window!).Concat(c.Host.HostWindow is { } tabs ? [tabs] : []);
        return Task.FromResult(SelectItemOn(roots, c.Arg("list")!, index.Value ?? -1));
    }

    /// <summary>ui.select once the instance and the workspace admit it: item <paramref name="wanted"/> of the first visible, enabled
    /// drop-down list called <paramref name="name"/> under <paramref name="roots"/> becomes the chosen one.</summary>
    internal static CliReply SelectItemOn(IEnumerable<Control> roots, string name, int wanted)
    {
        if (CliCall.DeviceButtons.Contains(name)) return CliContext.Refused(ErrorCode.Unsupported, "refused_device", "The command line never presses " + name + ".");
        var list = roots.SelectMany(r => r.GetLogicalDescendants().OfType<ComboBox>())
            .FirstOrDefault(b => (b.Name == name || Avalonia.Automation.AutomationProperties.GetName(b) == name) && b.IsEffectivelyVisible && b.IsEffectivelyEnabled);
        if (list is null) return CliContext.Failed(ErrorCode.InvalidArgument, "not_found", "No visible, enabled drop-down list " + name + ".");
        if (wanted < 0 || wanted >= list.ItemCount)
            return CliContext.Failed(ErrorCode.InvalidArgument, "no_item", name + " has " + list.ItemCount + " items (0-based index).");
        // What the open list would not let the user choose: an item that is hidden or disabled.
        var item = list.Items[wanted];
        if (item is Control { IsVisible: false } or Control { IsEnabled: false } || MainWindow.HiddenFilamentChoice(item))
            return CliContext.Refused(ErrorCode.Unsupported, "not_offered", "The list does not offer item " + wanted + ".");
        var before = list.SelectedIndex;
        // As ui.click: without --answer the choice's work runs as a user's, so its dialogs show.
        if (CliCall.Current is { Answers.Count: > 0 }) list.SelectedIndex = wanted;
        else CliCall.Detached(() => list.SelectedIndex = wanted);
        return CliContext.Ok(new JsonObject { ["selected"] = name, ["index"] = wanted, ["was"] = before, ["items"] = list.ItemCount });
    }

    [CliCommand("ui", Description = "Test only: press a button of the open dialog by its Name (or, without one, its automation name). Buttons that send to the printer are never pressed. "
        + "Dialogs the press opens are shown as for the user (answer them with ui.dialog_answer); with --answer the press's flow answers them instead. "
        + "Refused on the owner's instance unless --allow-owner-instance.", Tags = ["test"])]
    [CliArg("dialog", "The open dialog's Name (app.status shows it).", Positional = true, Required = true)]
    [CliArg("button", "The button's Name.", Positional = true, Required = true)]
    [CliArg("allow_owner_instance", "Allow this on an instance slicer-cli did not start.", Flag = true)]
    private static Task<CliReply> DialogAnswer(CliContext c)
    {
        if (!IsolatedInstance && !c.Flag("allow_owner_instance"))
            return Task.FromResult(CliContext.Refused(ErrorCode.Unsupported, "owner_instance", "ui.dialog_answer runs on isolated instances only (or give --allow-owner-instance)."));
        var name = c.Arg("dialog")!; var button = c.Arg("button")!;
        if (CliContext.OpenDialog() is not { } dialog || CliContext.DialogName(dialog) != name)
            return Task.FromResult(CliContext.Failed(ErrorCode.InvalidArgument, "not_found", "No open dialog " + name + "."));
        if (CliCall.DeviceButtons.Contains(button))
            return Task.FromResult(CliContext.Refused(ErrorCode.Unsupported, "refused_device", "The command line never presses " + button + "."));
        var buttons = dialog.GetLogicalDescendants().OfType<Button>().ToList();
        if ((buttons.FirstOrDefault(b => b.Name == button) ?? buttons.FirstOrDefault(b => b.IsEffectivelyVisible
                && Avalonia.Automation.AutomationProperties.GetName(b) == button)) is not { } target)
            return Task.FromResult(CliContext.Failed(ErrorCode.InvalidArgument, "not_found", "The dialog has no button " + button + "."));
        if (target.Name is { } targetName && CliCall.DeviceButtons.Contains(targetName))
            return Task.FromResult(CliContext.Refused(ErrorCode.Unsupported, "refused_device", "The command line never presses " + targetName + "."));
        if (!target.IsEffectivelyEnabled) return Task.FromResult(CliContext.Refused(ErrorCode.Unsupported, "unavailable", button + " is disabled."));
        // As ui.click: without --answer the press runs as a user's, so the dialogs it opens show instead of stopping its flow without a trace.
        if (CliCall.Current is { Answers.Count: > 0 }) target.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        else CliCall.Detached(() => target.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
        return Task.FromResult(CliContext.Ok(new JsonObject { ["pressed"] = button }));
    }
}
