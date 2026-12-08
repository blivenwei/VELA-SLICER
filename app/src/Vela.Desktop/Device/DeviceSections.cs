using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Vela.Application.Device;
using Vela.Application.Device.Control;
using static Vela.Desktop.Device.DeviceVisuals;

namespace Vela.Desktop.Device;

/// <summary>The read-only firmware (versions) and assistant (Klipper / Moonraker messages and errors) sections.</summary>
internal static class DeviceSections
{
    public static Control Firmware(Grid grid, TextBlock hint) => Card(LocalText.Get("Firmware"), new StackPanel
    {
        Margin = new Thickness(14, 12), Spacing = 14, Children = { grid, hint },
    }, "DeviceFirmwareCard");

    public static Control Assistant(StackPanel alerts, StackPanel list, StackPanel commands) => Card(LocalText.Get("Assistant"), new DockPanel
    {
        Margin = new Thickness(14, 10),
        Children =
        {
            Docked(alerts, Dock.Top),
            Docked(new StackPanel { Margin = new Thickness(0, 10, 0, 0), Children = { new TextBlock { Text = LocalText.Get("Commands sent from this computer"), Foreground = Muted, FontSize = 11, Margin = new Thickness(0, 0, 0, 4) },
                new ScrollViewer { MaxHeight = 160, Content = commands } } }, Dock.Bottom),
            new ScrollViewer { Content = list },
        },
    }, "DeviceAssistantCard");

    public static void RenderCommandLog(StackPanel list, IReadOnlyList<DeviceCommandRecord> records)
    {
        list.Children.Clear();
        if (records.Count == 0) { list.Children.Add(new TextBlock { Text = "—", Foreground = Muted }); return; }
        foreach (var record in records.Reverse().Take(50))
        {
            var (label, brush) = record.Outcome switch
            {
                DeviceCommandOutcome.Sent => (LocalText.Get("Sent"), GreenText),
                DeviceCommandOutcome.Refused => (LocalText.Get("Refused"), AmberText),
                _ => (LocalText.Get("Failed"), RedText),
            };
            var detail = record.Outcome == DeviceCommandOutcome.Refused ? DeviceControlPanel.RefusalText(record.Refusal) : record.Outcome == DeviceCommandOutcome.Failed ? record.Detail : "";
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("70,60,*"), Margin = new Thickness(0, 2) };
            var time = new TextBlock { Text = record.Time.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture), Foreground = Muted, FontSize = 11 };
            var outcome = new TextBlock { Text = label, Foreground = brush, FontSize = 11, FontWeight = FontWeight.SemiBold };
            var text = new TextBlock { Text = (record.Script?.Replace("\n", "; ") ?? record.Command.ToString()) + (detail.Length > 0 ? " — " + detail : ""), Foreground = Ink, FontSize = 11, TextWrapping = TextWrapping.Wrap };
            Grid.SetColumn(outcome, 1); Grid.SetColumn(text, 2);
            row.Children.Add(time); row.Children.Add(outcome); row.Children.Add(text);
            list.Children.Add(row);
        }
    }

    private static Control Docked(Control control, Dock dock) { DockPanel.SetDock(control, dock); return control; }

    public static void RenderFirmware(Grid grid, DeviceSnapshot? snapshot)
    {
        grid.Children.Clear(); grid.RowDefinitions.Clear();
        var info = snapshot?.Info ?? DeviceInfo.Empty;
        void Add(string key, string? value, string name)
        {
            int row = grid.RowDefinitions.Count;
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var k = new TextBlock { Text = key, Foreground = Muted };
            var v = new TextBlock { Text = string.IsNullOrEmpty(value) ? "—" : value, Foreground = Ink, Name = name, TextWrapping = TextWrapping.Wrap };
            Grid.SetRow(k, row); Grid.SetRow(v, row); Grid.SetColumn(v, 1);
            grid.Children.Add(k); grid.Children.Add(v);
        }
        Add(LocalText.Get("Printer"), info.Hostname, "DeviceFirmwareHost");
        Add(LocalText.Get("Klipper version"), info.SoftwareVersion, "DeviceFirmwareKlipper");
        Add(LocalText.Get("Moonraker version"), info.MoonrakerVersion ?? snapshot?.MoonrakerVersion, "DeviceFirmwareMoonraker");
        Add(LocalText.Get("Klipper state"), snapshot?.Status?.KlippyState ?? info.KlippyState, "DeviceFirmwareState");
        Add(LocalText.Get("Camera"), info.Webcams is { Length: > 0 } cams ? string.Join(", ", cams.Select(c => c.Name + " (" + c.Service + ")")) : info.Webcams is null ? null : LocalText.Get("None listed"), "DeviceFirmwareCamera");
    }

    public static void RenderAssistant(StackPanel alerts, StackPanel list, DeviceSnapshot? snapshot)
    {
        alerts.Children.Clear(); list.Children.Clear();
        var status = snapshot?.Status;
        void Alert(string text, IBrush brush)
        {
            alerts.Children.Add(new Border
            {
                Background = brush == RedText ? ThemePalette.Brush("#FDECEA") : AmberBackground, BorderBrush = brush == RedText ? RedText : AmberBorder,
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Padding = new Thickness(10, 6), Margin = new Thickness(0, 0, 0, 8),
                Child = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = Ink },
            });
        }
        if (snapshot is { IsStale: true, LastError: { Length: > 0 } error }) Alert(snapshot.LastErrorCode + ": " + error, RedText);
        if (status is { KlippyState: { } k } && k != "ready") Alert(Format(LocalText.Get("Klipper is {0}: {1}"), k, status.KlippyMessage ?? ""), RedText);
        if (status is { State: PrintJobState.Error }) Alert(LocalText.Get("Printer error") + (status.PrintMessage is { } m ? ": " + m : ""), RedText);
        else if (status?.PrintMessage is { } pm) Alert(pm, AmberText);
        if (status?.DisplayMessage is { } dm) Alert(dm, AmberText);
        alerts.Children.Add(new TextBlock { Text = LocalText.Get("Printer console (newest first)"), Foreground = Muted, FontSize = 11, Margin = new Thickness(0, 2, 0, 6) });
        var messages = snapshot?.Info.Messages;
        if (messages is not { Length: > 0 } items) { list.Children.Add(new TextBlock { Text = "—", Foreground = Muted }); return; }
        foreach (var message in items.Reverse().Take(200))
        {
            var brush = message.IsError ? RedText : message.Type == "command" ? Accent : Ink;
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("70,*"), Margin = new Thickness(0, 2) };
            var time = new TextBlock { Text = message.Time?.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture) ?? "", Foreground = Muted, FontSize = 11 };
            var text = new TextBlock { Text = (message.Type == "command" ? "> " : "") + message.Message, Foreground = brush, TextWrapping = TextWrapping.Wrap, FontFamily = new FontFamily("Consolas, Menlo, monospace"), FontSize = 12 };
            Grid.SetColumn(text, 1);
            row.Children.Add(time); row.Children.Add(text);
            list.Children.Add(row);
        }
    }
}
