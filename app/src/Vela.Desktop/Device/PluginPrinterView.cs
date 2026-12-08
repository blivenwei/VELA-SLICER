using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Vela.Application.Device.Agents;
using static Vela.Desktop.Device.DeviceVisuals;

namespace Vela.Desktop.Device;

/// <summary>Device page section of a printer agent a plugin provides: the plugin's state line and setup actions, the printers its
/// discovery reports and, for the connected printer, read-only status. Pure presentation (MainWindow owns the sessions; a click on a
/// printer leaves as <see cref="PrinterClicked"/>). No control here sends anything to a printer.</summary>
internal sealed class PluginPrinterView : UserControl
{
    private readonly TextBlock stateText = new() { Name = "AgentState", TextWrapping = TextWrapping.Wrap, Foreground = Ink, FontWeight = FontWeight.SemiBold };
    private readonly TextBlock stateDetail = new() { Name = "AgentStateDetail", TextWrapping = TextWrapping.Wrap, Foreground = Muted, FontSize = 11 };
    private readonly TextBlock infoText = new() { Name = "AgentInfo", TextWrapping = TextWrapping.Wrap, Foreground = Muted, FontSize = 11 };
    private readonly WrapPanel actions = new() { Name = "AgentActions", Orientation = Orientation.Horizontal };
    private readonly StackPanel list = new() { Name = "AgentPrinterList", Spacing = 6 };
    private readonly TextBlock listEmpty = new() { Name = "AgentPrinterListEmpty", TextWrapping = TextWrapping.Wrap, Foreground = Muted };
    private readonly Border listCard;
    private readonly Border statusCard;
    private readonly TextBlock connectedName = new() { Name = "AgentConnectedName", FontSize = 14, FontWeight = FontWeight.SemiBold, Foreground = Ink };
    private readonly TextBlock connectedState = new() { Name = "AgentConnection", FontWeight = FontWeight.SemiBold };
    private readonly Grid temps = new() { Name = "AgentTemperatures", ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 12, RowSpacing = 4 };
    private readonly TextBlock job = new() { Name = "AgentJob", Foreground = Ink, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock jobState = new() { Name = "AgentJobState", Foreground = Ink, FontWeight = FontWeight.SemiBold };
    private readonly TextBlock progress = new() { Name = "AgentProgress", Foreground = Ink };
    private readonly TextBlock firmware = new() { Name = "AgentFirmware", Foreground = Muted, FontSize = 11 };
    private readonly TextBlock slotsTitle = Label("", Muted, 11, name: "AgentSlotsTitle");
    private readonly StackPanel slots = new() { Name = "AgentSlots", Spacing = 4 };

    public Button RetryButton { get; } = new() { Name = "AgentRetry", Content = LocalText.Get("Search again"), Padding = new Thickness(12, 4), IsVisible = false, Margin = new Thickness(0, 4, 0, 0) };
    public event Action<AgentPrinter>? PrinterClicked;
    public event Action<PluginAgentAction>? ActionClicked;
    public string? AgentId { get; private set; }

    public PluginPrinterView()
    {
        var header = new StackPanel { Spacing = 4, Children = { stateText, stateDetail, infoText, new WrapPanel { Orientation = Orientation.Horizontal, Children = { actions, RetryButton } } } };
        listCard = Card(LocalText.Get("Printers on this network"),
            new StackPanel { Margin = new Thickness(14, 10), Spacing = 8, Children = { listEmpty, list } }, "AgentPrinterCard");
        var statusBody = new StackPanel
        {
            Margin = new Thickness(14, 10), Spacing = 8,
            Children =
            {
                new StackPanel { Spacing = 2, Children = { connectedName, connectedState } },
                temps,
                new StackPanel { Spacing = 2, Children = { jobState, job, progress } },
                slotsTitle,
                slots,
                firmware,
                new TextBlock { Text = LocalText.Get("Read-only: this page does not send commands, files or prints to these printers."), Foreground = Muted, FontSize = 11, TextWrapping = TextWrapping.Wrap },
            },
        };
        statusCard = Card(LocalText.Get("Connected printer"), statusBody, "AgentStatusCard");
        statusCard.IsVisible = false;
        var columns = new Grid { ColumnDefinitions = new ColumnDefinitions("*,12,*") };
        columns.Children.Add(listCard);
        Grid.SetColumn(statusCard, 2); columns.Children.Add(statusCard);
        Content = new ScrollViewer { Content = new StackPanel { Margin = new Thickness(14, 12), Spacing = 12, Children = { header, columns } } };
    }

    public void Render(PluginPrinterSession session)
    {
        AgentId = session.Declaration.AgentId;
        RenderState(session);
        RenderPrinters(session);
        RenderStatus(session);
    }

    private void RenderState(PluginPrinterSession session)
    {
        var setup = session.Setup;
        (string Title, string Detail) fallback = session.State switch
        {
            PluginAgentState.Idle or PluginAgentState.Starting => (LocalText.Get("Starting the printer connection…"), ""),
            PluginAgentState.Ready => (LocalText.Get("Searching the local network for printers…"), ""),
            PluginAgentState.NeedsSetup => (LocalText.Get("The printer connection needs setting up."), ""),
            PluginAgentState.Removed => (LocalText.Get("The plugin of this printer connection is turned off."), ""),
            _ => (LocalText.Get("The printer connection could not be started."), session.Error ?? ""),
        };
        bool own = session.State is not (PluginAgentState.Idle or PluginAgentState.Starting or PluginAgentState.Removed) && setup.Title.Length > 0;
        stateText.Text = own ? setup.Title : fallback.Title;
        stateDetail.Text = own || setup.Detail.Length > 0 && session.State is not (PluginAgentState.Idle or PluginAgentState.Starting) ? setup.Detail : fallback.Detail;
        if (session.State == PluginAgentState.Failed && session.Error is { Length: > 0 } error && !stateDetail.Text.Contains(error, StringComparison.Ordinal))
            stateDetail.Text = (stateDetail.Text.Length > 0 ? stateDetail.Text + "\n" : "") + error;
        stateDetail.IsVisible = stateDetail.Text.Length > 0;
        stateText.Foreground = session.State is PluginAgentState.Failed or PluginAgentState.NeedsSetup or PluginAgentState.Removed ? RedText : Ink;
        infoText.Text = setup.Info;
        infoText.IsVisible = setup.Info.Length > 0;
        actions.Children.Clear();
        if (session.State is PluginAgentState.NeedsSetup or PluginAgentState.Failed or PluginAgentState.Ready)
            foreach (var action in setup.Actions)
            {
                var button = new Button { Name = "AgentAction_" + action.Id, Content = action.Label, Padding = new Thickness(12, 4), Margin = new Thickness(0, 4, 8, 0) };
                var a = action;
                button.Click += (_, _) => ActionClicked?.Invoke(a);
                actions.Children.Add(button);
            }
        RetryButton.IsVisible = session.State is PluginAgentState.Failed or PluginAgentState.NeedsSetup || session.State == PluginAgentState.Ready && setup.Retry;
    }

    private void RenderPrinters(PluginPrinterSession session)
    {
        list.Children.Clear();
        var printers = session.Printers;
        listCard.IsVisible = session.Declaration.Capabilities.HasFlag(PrinterCapabilities.LanDiscovery) || printers.Count > 0;
        listEmpty.IsVisible = printers.Count == 0;
        listEmpty.Text = session.State == PluginAgentState.Ready
            ? LocalText.Get("No printer found yet. Make sure the printer is on and on the same network as this computer.")
            : LocalText.Get("The printer list appears once the connection runs.");
        foreach (var p in printers)
        {
            bool isConnected = session.Connected?.Id == p.Id && session.Connection == PrinterLinkState.Connected;
            var row = new Button
            {
                Name = "AgentPrinter_" + p.Id, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(10, 6), Background = isConnected ? Selected : Brushes.Transparent, BorderBrush = CardBorder, BorderThickness = new Thickness(1),
                IsEnabled = !session.IsConnecting,
                Content = new StackPanel
                {
                    Spacing = 2,
                    Children =
                    {
                        new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children =
                        {
                            Label(p.Name, Ink, 13, FontWeight.SemiBold),
                            Label(p.Model, Muted, 12),
                            Label(isConnected ? LocalText.Get("Connected") : "", GreenText, 12, FontWeight.SemiBold),
                        } },
                        Label(p.Detail.Length > 0 ? p.Detail : p.Address, Muted, 11),
                    },
                },
            };
            var printer = p;
            row.Click += (_, _) => PrinterClicked?.Invoke(printer);
            list.Children.Add(row);
        }
    }

    private void RenderStatus(PluginPrinterSession session)
    {
        var connected = session.Connected;
        statusCard.IsVisible = connected is not null && session.Connection != PrinterLinkState.Disconnected;
        if (!statusCard.IsVisible) return;
        connectedName.Text = (connected!.Name + "  " + connected.Model).Trim();
        (connectedState.Text, connectedState.Foreground) = session.Connection switch
        {
            PrinterLinkState.Connected => (LocalText.Get("Connected"), GreenText),
            PrinterLinkState.Connecting => (LocalText.Get("Connecting…"), AmberText),
            _ => (LocalText.Get("Connection lost. Click the printer to connect again."), RedText),
        };
        var s = session.Status;
        temps.Children.Clear();
        temps.RowDefinitions.Clear();
        var row = 0;
        foreach (var t in s.Temperatures)
        {
            temps.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var label = Label(TemperatureLabel(t), Muted, 12);
            var value = new TextBlock { Name = "AgentTemp_" + t.Key, Foreground = Ink, Text = t.Target is null ? (t.Current is { } c && c > 0 ? Degrees(c) + " °C" : "—") : Pair(t.Current, t.Target) };
            Grid.SetRow(label, row); temps.Children.Add(label);
            Grid.SetRow(value, row); Grid.SetColumn(value, 1); temps.Children.Add(value);
            row++;
        }
        jobState.Text = JobStateText(s.JobState);
        job.Text = s.JobName ?? "";
        job.IsVisible = !string.IsNullOrEmpty(s.JobName);
        progress.Text = s.Percent is { } pct
            ? Format(LocalText.Get("{0}% · layer {1}/{2} · {3} left"), pct, s.Layer?.ToString(CultureInfo.InvariantCulture) ?? "—",
                s.TotalLayers?.ToString(CultureInfo.InvariantCulture) ?? "—", s.RemainingMinutes is { } m ? Duration(m * 60.0) : "—")
            : "";
        progress.IsVisible = s.JobState is "printing" or "paused" or "preparing" && progress.Text.Length > 0;
        firmware.Text = s.Firmware is { } fw ? Format(LocalText.Get("Firmware {0}"), fw) : "";
        slotsTitle.Text = s.SlotsTitle.Length > 0 ? s.SlotsTitle : LocalText.Get("Material slots");
        slots.Children.Clear();
        foreach (var slot in s.Slots) slots.Children.Add(SlotRow(slot));
        if (slots.Children.Count == 0) slots.Children.Add(Label(s.UpdatedUtc == DateTime.MinValue ? LocalText.Get("Waiting for the printer's status…") : "—", Muted, 12));
    }

    internal static string TemperatureLabel(PrinterTemperature t) => t.Key switch
    {
        "nozzle" => LocalText.Get("Nozzle"),
        "bed" => LocalText.Get("Heated bed"),
        "chamber" => LocalText.Get("Chamber"),
        _ => t.Label.Length > 0 ? t.Label : t.Key,
    };

    private static Control SlotRow(PrinterMaterialSlot slot)
    {
        var swatch = new Rectangle
        {
            Width = 14, Height = 14, Stroke = CardBorder, StrokeThickness = 1,
            Fill = slot.ColorHex is { } hex && Color.TryParse(hex, out var color) ? new SolidColorBrush(color) : Brushes.Transparent,
        };
        var text = slot.Empty ? LocalText.Get("empty")
            : (slot.Name ?? slot.Material ?? "") + (slot.RemainPercent is { } r ? " · " + r.ToString(CultureInfo.InvariantCulture) + "%" : "");
        return new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8,
            Children = { swatch, Label(slot.Label, Muted, 12), Label(text, Ink, 12, slot.Active ? FontWeight.SemiBold : FontWeight.Normal), Label(slot.Active ? LocalText.Get("in use") : "", GreenText, 11) },
        };
    }

    private static string Pair(double? now, double? target) => now is null ? "—" : Degrees(now) + " / " + Degrees(target) + " °C";

    internal static string JobStateText(string? state) => state switch
    {
        null or "" => "—",
        "idle" => LocalText.Get("Idle"),
        "preparing" => LocalText.Get("Preparing"),
        "printing" => LocalText.Get("Printing"),
        "paused" => LocalText.Get("Paused"),
        "finished" => LocalText.Get("Print finished"),
        "failed" => LocalText.Get("Print failed"),
        _ => state,
    };
}
