using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Vela.Application.Upload;
using Vela.Contracts;

namespace Vela.Desktop.Upload;

/// <summary>Printer address form: printers found on the local network (scan, click to fill the address), host/IP, and an
/// "Advanced" section with the Moonraker port and the optional API key; read-only connection test.</summary>
internal sealed class PrinterAddressView : UserControl
{
    public TextBox HostBox { get; } = new() { Name = "PrinterHost", Watermark = LocalText.Get("e.g. 192.168.1.20 or printer.local") };
    public TextBox PortBox { get; } = new() { Name = "PrinterPort", Width = 100, HorizontalAlignment = HorizontalAlignment.Left, Text = PrinterAddress.DefaultPort.ToString(CultureInfo.InvariantCulture) };
    public TextBox ApiKeyBox { get; } = new() { Name = "PrinterApiKey", PasswordChar = '•', Watermark = LocalText.Get("Leave empty if authentication is disabled") };
    public TextBlock Message { get; } = new() { Name = "PrinterAddressMessage", TextWrapping = TextWrapping.Wrap, MinHeight = 18 };
    public Button TestButton { get; } = new() { Name = "PrinterTest", Content = LocalText.Get("Test connection"), Padding = new Thickness(12, 4) };
    public Button SaveButton { get; } = new() { Name = "PrinterSave", Content = LocalText.Get("Save"), Padding = new Thickness(16, 4), IsDefault = true, Background = ShellStyles.Accent, Foreground = Brushes.White };
    public Button CancelButton { get; } = new() { Name = "PrinterCancel", Content = LocalText.Get("Cancel"), Padding = new Thickness(16, 4), IsCancel = true };
    /// <summary>Deletes the saved address; shown only when one is saved (a wrong address could otherwise only be overwritten).</summary>
    public Button RemoveButton { get; } = new() { Name = "PrinterRemove", Content = LocalText.Get("Remove address"), Padding = new Thickness(12, 4) };
    public Button ScanButton { get; } = new() { Name = "PrinterScan", Content = LocalText.Get("Scan local network"), Padding = new Thickness(12, 4) };
    public StackPanel FoundList { get; } = new() { Name = "PrinterFound", Spacing = 4 };
    public TextBlock ScanStatus { get; } = new() { Name = "PrinterScanStatus", TextWrapping = TextWrapping.Wrap, Foreground = ThemePalette.Brush("#5F6368"), VerticalAlignment = VerticalAlignment.Center };
    public Expander Advanced { get; } = new() { Name = "PrinterAdvanced", Header = LocalText.Get("Advanced"), HorizontalAlignment = HorizontalAlignment.Stretch };

    public PrinterAddressView(PrinterAddress? current)
    {
        if (current is not null)
        {
            HostBox.Text = current.Host;
            PortBox.Text = current.Port.ToString(CultureInfo.InvariantCulture);
            ApiKeyBox.Text = current.ApiKey;
        }
        var form = new Grid { ColumnDefinitions = new ColumnDefinitions("110,*"), RowDefinitions = new RowDefinitions("Auto"), RowSpacing = 10 };
        AddRow(form, 0, LocalText.Get("Host / IP address"), HostBox);
        var advanced = new Grid { ColumnDefinitions = new ColumnDefinitions("110,*"), RowDefinitions = new RowDefinitions("Auto,Auto,Auto"), RowSpacing = 10, Margin = new Thickness(0, 6, 0, 0) };
        AddRow(advanced, 0, LocalText.Get("Port"), PortBox);
        AddRow(advanced, 1, LocalText.Get("API key (optional)"), ApiKeyBox);
        var storage = new TextBlock { Name = "PrinterApiKeyStorage", FontSize = 11, Foreground = ThemePalette.Brush("#8A8A8A"), TextWrapping = TextWrapping.Wrap,
            Text = !PrinterAddressStore.PersistsApiKey ? LocalText.Get("On this system the API key is kept in memory only; enter it again after restarting the program.")
                : OperatingSystem.IsMacOS() ? LocalText.Get("The API key is stored encrypted with a key that only your macOS user account can read.")
                : LocalText.Get("The API key is stored encrypted with Windows Data Protection (only the current user can decrypt it).") };
        Grid.SetRow(storage, 2); Grid.SetColumnSpan(storage, 2); advanced.Children.Add(storage);
        Advanced.Content = advanced;
        Advanced.IsExpanded = current is not null && (current.Port != PrinterAddress.DefaultPort || !string.IsNullOrEmpty(current.ApiKey));
        var root = new StackPanel { Spacing = 12, Margin = new Thickness(20, 16) };
        root.Children.Add(new TextBlock { Text = LocalText.Get("Printer address"), FontSize = 15, FontWeight = FontWeight.SemiBold });
        root.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = ThemePalette.Brush("#5F6368"),
            Text = LocalText.Get("Choose a printer found on your network, or enter its IP address. Uploading only transfers the file and never starts a print automatically.") });
        var scanRow = new DockPanel { Children = { WithDock(ScanButton, Dock.Left), ScanStatus } };
        ScanStatus.Margin = new Thickness(10, 0, 0, 0);
        root.Children.Add(scanRow);
        root.Children.Add(FoundList);
        root.Children.Add(form);
        root.Children.Add(Advanced);
        root.Children.Add(Message);
        var buttons = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        var left = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { TestButton } };
        if (current is not null) left.Children.Add(RemoveButton);
        buttons.Children.Add(left);
        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { SaveButton, CancelButton } };
        Grid.SetColumn(right, 2); buttons.Children.Add(right);
        root.Children.Add(buttons);
        Content = root;
    }

    private static Control WithDock(Control c, Dock d) { DockPanel.SetDock(c, d); return c; }

    public void AddFound(LanPrinter printer)
    {
        var label = printer.Name + (printer.Model is { Length: > 0 } m && m != printer.Name ? "  ·  " + m : "") + "  ·  " + printer.Host;
        var item = new Button { Content = label, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(10, 6) };
        Avalonia.Automation.AutomationProperties.SetName(item, label);
        item.Click += (_, _) =>
        {
            HostBox.Text = printer.Host;
            PortBox.Text = PrinterAddress.DefaultPort.ToString(CultureInfo.InvariantCulture);
            foreach (var other in FoundList.Children.OfType<Button>()) other.Background = null;
            item.Background = ShellStyles.AccentSoft;
            ShowMessage(true, "");
        };
        FoundList.Children.Add(item);
    }

    public KernelResult<PrinterAddress> Read()
    {
        var parsed = PrinterAddress.Parse(HostBox.Text, PortBox.Text, ApiKeyBox.Text);
        if (!parsed.IsSuccess) ShowMessage(false, parsed.Message switch
        {
            { } m when m.Contains("port", StringComparison.OrdinalIgnoreCase) || m.Contains("Port", StringComparison.Ordinal) => LocalText.Get("The port must be a number from 1 to 65535"),
            { } m when m.Contains("API", StringComparison.Ordinal) => LocalText.Get("The API key may contain only printable ASCII characters"),
            { } m when m.Contains("http", StringComparison.Ordinal) => LocalText.Get("Only http addresses are supported"),
            _ => LocalText.Get("Enter a valid host name or IPv4 address")
        });
        return parsed;
    }

    public void ShowMessage(bool ok, string text)
    {
        Message.Text = text;
        Message.Foreground = Brush.Parse(ok ? "#2E7D32" : "#C62828");
    }

    private static void AddRow(Grid grid, int row, string label, Control editor)
    {
        var text = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetRow(text, row); grid.Children.Add(text);
        Grid.SetRow(editor, row); Grid.SetColumn(editor, 1); grid.Children.Add(editor);
    }
}

internal sealed class PrinterAddressWindow : Window
{
    public PrinterAddressView View { get; }
    private CancellationTokenSource? scanning;

    /// <summary>Test seam: the discovery (default: the registered agents' LAN scans).</summary>
    internal Func<Action<LanPrinter>, CancellationToken, Task<IReadOnlyList<LanPrinter>>> Discover { get; set; } = MainWindow.PrinterAgents.FindLanPrintersAsync;
    /// <summary>Test seam: the read-only connection test of "Test connection" (default: the entry's printer agent).</summary>
    internal Func<PrinterAddress, Task<KernelResult<string>>> Probe { get; set; }

    /// <summary>A test instance without the opt-in (<see cref="RealPrinterAccess"/>): a printer that is not this computer is
    /// neither saved nor probed, and the dialog stays open, so no caller gets the address. True when refused.</summary>
    private bool Refuses(PrinterAddressStore store, PrinterAddress address)
    {
        if (store.Allows(address)) return false;
        View.ShowMessage(false, LocalText.Get(RealPrinterAccess.RefusedText));
        return true;
    }

    private async Task ScanAsync()
    {
        if (scanning is not null) return;
        scanning = new CancellationTokenSource();
        View.ScanButton.IsEnabled = false;
        View.FoundList.Children.Clear();
        View.ScanStatus.Text = LocalText.Get("Searching the local network…");
        try
        {
            var found = await Discover(p => Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (scanning is not null) View.AddFound(p); }), scanning.Token);
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { }, Avalonia.Threading.DispatcherPriority.Background); // queued AddFound first
            View.ScanStatus.Text = found.Count == 0 ? LocalText.Get("No printer found. Make sure it is on the same network, or enter its IP address.")
                : string.Format(CultureInfo.CurrentCulture, LocalText.Get("{0} printer(s) found"), found.Count);
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or OperationCanceledException or InvalidOperationException)
        { View.ScanStatus.Text = ex is OperationCanceledException ? "" : ex.Message; }
        finally { scanning?.Dispose(); scanning = null; View.ScanButton.IsEnabled = true; }
    }

    public PrinterAddressWindow(PrinterAddressStore store, PrinterAddress? current)
    {
        Title = LocalText.Get("Printer address"); Name = "PrinterAddressWindow"; Width = 460; SizeToContent = SizeToContent.Height; CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; FontFamily = ShellStyles.SourceFont; FontSize = 12;
        View = new PrinterAddressView(current);
        Content = View;
        Probe = address => MainWindow.PrinterAgents.For(current?.AgentId).ProbeAsync(address);
        View.CancelButton.Click += (_, _) => Close(null);
        View.RemoveButton.Click += (_, _) =>
        {
            // Closes with null like Cancel; callers reload the store and find no address (EditDeviceAddressAsync stops the monitor).
            var cleared = store.Clear();
            if (!cleared.IsSuccess) { View.ShowMessage(false, string.Format(CultureInfo.CurrentCulture, LocalText.Get("Remove failed: {0} {1}"), cleared.ErrorCode, cleared.Message)); return; }
            Close(null);
        };
        View.SaveButton.Click += (_, _) =>
        {
            var parsed = View.Read();
            if (!parsed.IsSuccess) return;
            // The entry keeps its agent (null = the default agent).
            var address = parsed.Value! with { AgentId = current?.AgentId };
            if (Refuses(store, address)) return;
            var saved = store.Save(address);
            if (!saved.IsSuccess) { View.ShowMessage(false, string.Format(CultureInfo.CurrentCulture, LocalText.Get("Save failed: {0} {1}"), saved.ErrorCode, saved.Message)); return; }
            Close(address);
        };
        View.ScanButton.Click += async (_, _) => await ScanAsync();
        Opened += async (_, _) => await ScanAsync();
        Closed += (_, _) => scanning?.Cancel();
        View.TestButton.Click += async (_, _) =>
        {
            var parsed = View.Read();
            if (!parsed.IsSuccess || Refuses(store, parsed.Value!)) return;
            View.TestButton.IsEnabled = false;
            View.ShowMessage(true, string.Format(CultureInfo.CurrentCulture, LocalText.Get("Connecting to {0}:{1} …"), parsed.Value!.Host, parsed.Value.Port));
            try
            {
                var probe = await Probe(parsed.Value!);
                View.ShowMessage(probe.IsSuccess, probe.IsSuccess
                    ? string.Format(CultureInfo.CurrentCulture, LocalText.Get("Connected: {0}"), probe.Value)
                    : string.Format(CultureInfo.CurrentCulture, LocalText.Get("Connection failed: {0}"), probe.Message));
            }
            finally { View.TestButton.IsEnabled = true; }
        };
    }
}
