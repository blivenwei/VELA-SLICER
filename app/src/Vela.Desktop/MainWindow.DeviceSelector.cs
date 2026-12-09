using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Vela.Application.Device;
using Vela.Application.Device.Agents;
using Vela.Application.Upload;
using Vela.Desktop.Device;

namespace Vela.Desktop;

/// <summary>
/// The printer selector of the device page header (D-DEV-003, after Bambu Studio 2.9.2.62's monitor header and machine list).
/// "My Device": the Snapmaker U1 whose address is set and the printers a plugin agent (Bambu LAN) connected before; "Other Device":
/// U1 printers found on the network (mDNS, then a read-only /server/info sweep, once per drop-down) and the printers a running
/// plugin agent discovered, not set up yet. Picking a printer shows it; an unknown one goes through the existing add flows (the
/// printer address dialog for a U1, the access code prompt for a plugin printer). PIN binding and the printers bound to the
/// Snapmaker account: MainWindow.SnapmakerAccount (D-DEV-004). Nothing here sends a command to a printer.
/// </summary>
public sealed partial class MainWindow
{
    internal const string SelectorU1Key = "u1";
    internal const string BambuHelpUrl = "https://wiki.bambulab.com/en/software/bambu-studio/failed-to-connect-printer";
    private readonly List<LanPrinter> selectorFoundU1 = [];
    private CancellationTokenSource? selectorScan;
    internal Task? SelectorScanTask { get; private set; }
    internal Task? SelectorTask { get; private set; }
    /// <summary>Tests replace the network search (null: the real mDNS / sweep).</summary>
    internal Func<Action<LanPrinter>, CancellationToken, Task>? SelectorDiscovery { get; set; }
    internal Func<string, string, Task>? SelectorMessage { get; set; }

    private void HookDeviceSelector(DevicePage page)
    {
        var selector = page.Selector;
        selector.Opening += () => { RefreshDeviceSelector(); StartSelectorScan(); RefreshSnapmakerDevices(); };
        selector.Closed += () => selectorScan?.Cancel();
        selector.EntryChosen += entry => SelectorTask = ChooseSelectorEntryAsync(entry);
        HookSnapmakerAccount(selector);
        selector.AccessCodeClicked += () => { if (AccessCodeAgentId() is { } id) { devicePage?.ShowAgentSection(id); EnsureAgentStarted(id, force: true); } };
        selector.AddressClicked += () => SelectorTask = EditDeviceAddressAsync();
        selector.HelpClicked += () => SelectorTask = ShowSelectorHelpAsync();
        RefreshDeviceSelector();
    }

    /// <summary>The first plugin agent that connects with an access code (the Bambu LAN plugin); null when none is loaded.</summary>
    private string? AccessCodeAgentId() =>
        agentSessions.Where(kv => !kv.Value.IsRemoved && kv.Value.Declaration.Capabilities.HasFlag(PrinterCapabilities.AccessCode))
            .Select(kv => kv.Key).OrderBy(k => k, StringComparer.Ordinal).FirstOrDefault();

    /// <summary>Fills the selector from the current state; cheap, called whenever the printer state or an agent changes.</summary>
    internal void RefreshDeviceSelector()
    {
        if (devicePage is not { } page) return;
        page.Selector.SetAccessCodeAvailable(AccessCodeAgentId() is not null);
        page.Selector.SetAccount(SnapmakerAccount.Account?.DisplayName);
        page.Selector.SetEntries(SelectorEntries(page));
    }

    private IReadOnlyList<DeviceSelectorEntry> SelectorEntries(DevicePage page)
    {
        var list = new List<DeviceSelectorEntry>();
        var address = deviceMonitor?.Address ?? LoadDeviceAddress();
        var snapshot = deviceMonitor?.Current;
        bool u1Shown = page.Section != DeviceSection.Agent;
        if (address is not null)
        {
            var state = snapshot?.Connection == DeviceConnectionState.Connected
                ? snapshot.Status?.State is PrintJobState.Printing or PrintJobState.Paused ? DeviceOnline.Busy : DeviceOnline.Online
                : DeviceOnline.Offline;
            LanPrinter[] seenNow;
            lock (selectorFoundU1) seenNow = selectorFoundU1.ToArray();
            var cloudBound = SnapmakerAccount.SignedIn && SnapmakerAccount.Devices.Any(d => IsConfiguredU1(d, address, seenNow));
            list.Add(new(SelectorU1Key, "Snapmaker U1", cloudBound ? address.Host + "  · " + LocalText.Get("Cloud") : address.Host, state, Mine: true, Current: u1Shown));
        }
        LanPrinter[] found;
        lock (selectorFoundU1) found = selectorFoundU1.ToArray();
        list.AddRange(SnapmakerSelectorEntries(address, found));
        foreach (var p in found)
            if (!SameU1(p, address, snapshot?.Info.Hostname) && !IsBoundToAccount(p))
                list.Add(new("u1lan:" + p.Host, p.Name.Length > 0 ? p.Name : p.Host, p.Model is { Length: > 0 } m ? m + "  " + p.Host : p.Host, DeviceOnline.Online, Mine: false));
        foreach (var (id, session) in agentSessions.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (session.IsRemoved) continue;
            var seen = session.Printers;
            var saved = session.Credentials.Load();
            foreach (var s in saved)
            {
                bool connected = session.Connection == PrinterLinkState.Connected && session.Connected?.Id == s.Id;
                var state = connected
                    ? session.Status.JobState is "printing" or "paused" or "preparing" ? DeviceOnline.Busy : DeviceOnline.Online
                    : seen.Any(p => p.Id == s.Id) ? DeviceOnline.Online : DeviceOnline.Offline;
                list.Add(new(AgentKey(id, s.Id), s.Name, Join(s.Model, s.Address), state, Mine: true,
                    Current: page.Section == DeviceSection.Agent && page.AgentSection == id && (connected || saved.Count == 1)));
            }
            foreach (var p in seen)
                if (saved.All(s => s.Id != p.Id)) list.Add(new(AgentKey(id, p.Id), p.Name, Join(p.Model, p.Address), DeviceOnline.Online, Mine: false));
        }
        return list;
    }

    private static string Join(string a, string b) => a.Length == 0 ? b : b.Length == 0 ? a : a + "  " + b;

    internal static string AgentKey(string agentId, string printerId) => "agent:" + agentId + ":" + printerId;

    /// <summary>A found U1 is the one set up when its host, or its mDNS name, is the configured one.</summary>
    private static bool SameU1(LanPrinter p, PrinterAddress? address, string? hostname)
    {
        if (address is null) return false;
        static string Bare(string h) => h.Trim().TrimEnd('.').ToLowerInvariant() is var x && x.EndsWith(".local", StringComparison.Ordinal) ? x[..^6] : x;
        var host = Bare(address.Host);
        return Bare(p.Host) == host || Bare(p.Name) == host || hostname is { Length: > 0 } h && (Bare(p.Host) == Bare(h) || Bare(p.Name) == Bare(h));
    }

    /// <summary>Looks for U1 printers on the network while the list is down (read only: mDNS query, then /server/info on port 7125
    /// when nothing answered). One search at a time; closing the list cancels it.</summary>
    private void StartSelectorScan()
    {
        if (closing || SelectorScanTask is { IsCompleted: false }) return;
        selectorScan?.Dispose();
        var cts = selectorScan = new CancellationTokenSource();
        lock (selectorFoundU1) selectorFoundU1.Clear();
        devicePage?.Selector.SetSearching(true);
        void Found(LanPrinter p)
        {
            lock (selectorFoundU1) { if (selectorFoundU1.Any(x => x.Host == p.Host)) return; selectorFoundU1.Add(p); }
            Dispatcher.UIThread.Post(RefreshDeviceSelector);
        }
        var search = SelectorDiscovery ?? ((found, ct) => LanPrinterDiscovery.FindAsync(found, ct));
        SelectorScanTask = Task.Run(async () =>
        {
            try { await search(Found, cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is System.Net.Sockets.SocketException or InvalidOperationException or System.Net.Http.HttpRequestException) { }
        }).ContinueWith(_ => Dispatcher.UIThread.Post(() => { devicePage?.Selector.SetSearching(false); RefreshDeviceSelector(); }), TaskScheduler.Default);
    }

    private async Task ChooseSelectorEntryAsync(DeviceSelectorEntry entry)
    {
        if (closing || devicePage is not { } page) return;
        if (entry.Key == SelectorU1Key) { page.ShowSection(DeviceSection.Status); return; }
        if (entry.Key.StartsWith("cloud:", StringComparison.Ordinal)) { await ChooseCloudEntryAsync(entry.Key["cloud:".Length..]); return; }
        if (entry.Key.StartsWith("u1lan:", StringComparison.Ordinal))
        {
            await EditDeviceAddressAsync(entry.Key["u1lan:".Length..]);
            if (devicePage is { } p) p.ShowSection(DeviceSection.Status);
            return;
        }
        if (!entry.Key.StartsWith("agent:", StringComparison.Ordinal)) return;
        var rest = entry.Key["agent:".Length..];
        var (agentId, printerId) = agentSessions.Keys.Where(k => rest.StartsWith(k + ":", StringComparison.Ordinal)).Select(k => (k, rest[(k.Length + 1)..])).FirstOrDefault();
        if (agentId is null || agentSessions.GetValueOrDefault(agentId) is not { } session) return;
        page.ShowAgentSection(agentId);
        EnsureAgentStarted(agentId, force: true);
        if (session.Connection == PrinterLinkState.Connected && session.Connected?.Id == printerId) return;
        if (session.State != PluginAgentState.Ready) return;   // still starting: its own section shows the state; the last printer reconnects by itself
        var printer = session.Printers.FirstOrDefault(p => p.Id == printerId);
        if (printer is null && session.Credentials.Find(printerId) is { } saved)
            printer = new AgentPrinter(saved.Id, saved.Name, saved.Model, saved.Address, "");
        if (printer is null) return;
        if (session.IsConnecting) return;
        // as a click on the printer in the section's own list (MainWindow.PluginPrinters: HookAgentViews)
        AgentTask = ConnectAgentPrinterAsync(session, printer, null, auto: false);
        await AgentTask;
    }

    private Task ShowSelectorMessageAsync(string title, string message) =>
        SelectorMessage is { } show ? show(title, message) : ShowMessageAsync(title, message);

    private async Task ShowSelectorHelpAsync()
    {
        var title = LocalText.Get("Can't find my devices?");
        var text = LocalText.Get(
            "Check that the printer is switched on and on the same network as this computer (not a guest network).\n\n"
            + "Snapmaker U1: the list shows the printers that answer on the network. If yours is missing, use Add by printer address with the IP address the printer screen shows.\n\n"
            + "Bambu Lab: turn on LAN mode or note the access code on the printer screen, then use Bind with access code.");
        if (SelectorMessage is { } show) { await show(title, text); return; }
        var dialog = new Window { Title = title, Width = 460, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = ShellStyles.SourceFont, Name = "DeviceSelectorHelpDialog" };
        var content = new StackPanel { Margin = new Thickness(20), Spacing = 14 };
        content.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Name = "DeviceSelectorHelpText" });
        var link = new Button
        {
            Name = "DeviceSelectorHelpLink", Content = new TextBlock { Text = LocalText.Get("Bambu Lab: printer connection troubleshooting"), Foreground = ShellStyles.Accent, TextDecorations = TextDecorations.Underline },
            Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(0), HorizontalAlignment = HorizontalAlignment.Left,
        };
        link.Click += (_, _) =>
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(BambuHelpUrl) { UseShellExecute = true })?.Dispose(); }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
        };
        content.Children.Add(link);
        var buttons = ShellStyles.DialogButtonRow(8);
        var ok = TextButton("OK", () => { dialog.Close(); return Task.CompletedTask; }); ok.IsDefault = true;
        buttons.Children.Add(ok);
        content.Children.Add(buttons); dialog.Content = content;
        await ShowWorkspaceDialogAsync(dialog);
    }
}
