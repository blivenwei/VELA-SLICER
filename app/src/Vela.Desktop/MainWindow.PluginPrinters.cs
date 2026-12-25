using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Vela.Application.Device.Agents;
using Vela.Desktop.Device;
using Vela.Desktop.Plugins;

namespace Vela.Desktop;

/// <summary>
/// Device page sections of printer agents that plugins provide. Each registered plugin agent gets a nav entry. Opening its section
/// starts the agent (the plugin's discovery); found printers are listed. A click connects with the stored credential, or asks for
/// it; a refused credential asks again with the reason. The printer connected last reconnects by itself when discovery reports it.
/// Connecting and the plugin's setup actions run asynchronously on the busy card and can be cancelled; a second click while one
/// runs is ignored. Nothing here sends a command, file or print to a printer.
/// </summary>
public sealed partial class MainWindow
{
    private readonly Dictionary<string, PluginPrinterSession> agentSessions = new(StringComparer.Ordinal);
    private readonly HashSet<string> agentAutoConnectTried = new(StringComparer.Ordinal);
    private readonly Dictionary<PluginPrinterSession, BusyTask> agentActionTasks = [];
    private bool agentBusy;
    private bool agentRegistryHooked;
    private CancellationTokenSource? agentCancel;

    internal PrinterAgentRegistry PluginAgentRegistry
    {
        get => pluginAgentRegistry;
        set
        {
            if (ReferenceEquals(value, pluginAgentRegistry)) return;
            if (agentRegistryHooked) { pluginAgentRegistry.Changed -= OnAgentRegistryChanged; value.Changed += OnAgentRegistryChanged; }
            pluginAgentRegistry = value;
            if (agentRegistryHooked) SyncAgentSections();
        }
    }
    private PrinterAgentRegistry pluginAgentRegistry = PrinterAgentRegistry.Default;
    internal Func<PluginPrinterSession, AgentPrinter, string?, Task<string?>>? AgentCredentialPrompt { get; set; }
    internal Func<PluginPrinterSession, string, Task<bool>>? AgentConfirm { get; set; }
    internal Task? AgentTask { get; private set; }
    internal PluginPrinterSession? AgentSession(string id) => agentSessions.GetValueOrDefault(id);

    private IReadOnlyList<PluginPrinterAgent> PluginAgents() =>
        PluginAgentRegistry.Registered.Where(i => i.IsPlugin).Select(i => PluginAgentRegistry.TryGet(i.Id)).OfType<PluginPrinterAgent>()
            .Where(a => !a.Session.IsRemoved).OrderBy(a => a.Declaration.Section, StringComparer.CurrentCultureIgnoreCase).ToArray();

    private void HookAgentViews(DevicePage page)
    {
        page.Agents.PrinterClicked += printer => { if (CurrentAgentSession() is { } s) AgentTask = ConnectAgentPrinterAsync(s, printer, null, auto: false); };
        page.Agents.ActionClicked += action => { if (CurrentAgentSession() is { } s) AgentTask = RunAgentActionAsync(s, action); };
        page.Agents.RetryButton.Click += (_, _) => { if (CurrentAgentSession() is { } s) AgentTask = RestartAgentAsync(s); };
        page.SectionChanged += () => { if (page.Section == DeviceSection.Agent && page.AgentSection is { } id) EnsureAgentStarted(id, force: true); RenderAgents(); };
        if (!agentRegistryHooked)
        {
            agentRegistryHooked = true;
            PluginAgentRegistry.Changed += OnAgentRegistryChanged;
            Closed += (_, _) => { pluginAgentRegistry.Changed -= OnAgentRegistryChanged; StopAgents(); };
            if (PluginHost.Current is { } host && host.AgentUi is null) host.AgentUi = new AgentUi(this);
        }
        SyncAgentSections();
    }

    private PluginPrinterSession? CurrentAgentSession() =>
        devicePage is { Section: DeviceSection.Agent, AgentSection: { } id } ? agentSessions.GetValueOrDefault(id) : null;

    private void OnAgentRegistryChanged() => Dispatcher.UIThread.Post(SyncAgentSections);

    private void SyncAgentSections()
    {
        if (closing) return;
        var agents = PluginAgents();
        foreach (var (id, session) in agentSessions.ToArray())
            if (agents.All(a => !ReferenceEquals(a.Session, session))) { Unhook(session); agentSessions.Remove(id); agentAutoConnectTried.Remove(id); }
        foreach (var agent in agents)
        {
            if (agentSessions.ContainsKey(agent.Info.Id)) continue;
            var session = agent.Session;
            agentSessions[agent.Info.Id] = session;
            session.StateChanged += OnAgentChanged;
            session.PrintersChanged += OnAgentPrintersChanged;
            session.ConnectionChanged += OnAgentChanged;
            session.StatusChanged += OnAgentChanged;
        }
        devicePage?.SetAgentSections(agents.Select(a => (a.Info.Id, a.Declaration.Section)).ToArray());
        if (deviceHost?.IsVisible == true) foreach (var agent in agents) EnsureAgentStarted(agent.Info.Id, force: devicePage?.AgentSection == agent.Info.Id);
        RenderAgents();
    }

    private void Unhook(PluginPrinterSession session)
    {
        session.StateChanged -= OnAgentChanged;
        session.PrintersChanged -= OnAgentPrintersChanged;
        session.ConnectionChanged -= OnAgentChanged;
        session.StatusChanged -= OnAgentChanged;
    }

    /// <summary>Starts an agent the first time: when its section is shown (<paramref name="force"/>), or when the device page
    /// opens and one of its printers was connected before. An agent whose section was never opened starts nothing.</summary>
    private void EnsureAgentStarted(string id, bool force)
    {
        if (closing || agentSessions.GetValueOrDefault(id) is not { } session) return;
        if (session.State is PluginAgentState.Idle && (force || session.Credentials.LoadLast() is not null)) AgentTask = StartAgentAsync(session);
    }

    private void EnsureAgentsStarted()
    {
        foreach (var id in agentSessions.Keys.ToArray()) EnsureAgentStarted(id, force: devicePage is { Section: DeviceSection.Agent } page && page.AgentSection == id);
    }

    private async Task StartAgentAsync(PluginPrinterSession session)
    {
        using var cts = new CancellationTokenSource();
        var busy = BeginBusyTask(LocalText.Get("Starting the printer connection…"), session.Declaration.Section, cts.Cancel, TimeSpan.FromSeconds(1.5), dim: false);
        try { await Task.Run(() => session.StartAsync(cts.Token)); }
        catch (OperationCanceledException) { }
        finally { EndBusyTask(busy); }
        RenderAgents();
    }

    private async Task RestartAgentAsync(PluginPrinterSession session)
    {
        if (agentBusy || session.IsRemoved) return;
        agentBusy = true;
        try
        {
            await Task.Run(session.StopAsync);
            agentAutoConnectTried.Remove(session.Declaration.AgentId);
            await StartAgentAsync(session);
        }
        finally { agentBusy = false; }
    }

    private void OnAgentChanged() => Dispatcher.UIThread.Post(RenderAgents);

    private void OnAgentPrintersChanged() => Dispatcher.UIThread.Post(() =>
    {
        RenderAgents();
        foreach (var session in agentSessions.Values) TryAutoConnectAgent(session);
    });

    private void RenderAgents()
    {
        if (devicePage is not { } page) return;
        if (page.Selector.IsOpen) RefreshDeviceSelector();
        if (CurrentAgentSession() is not { } session) return;
        page.Agents.Render(session);
        page.SetAgentHeader(session.Connection is PrinterLinkState.Connected or PrinterLinkState.Connecting && session.Connected is { } c ? c.Name : null);
    }

    private void TryAutoConnectAgent(PluginPrinterSession session)
    {
        var id = session.Declaration.AgentId;
        if (agentBusy || session.State != PluginAgentState.Ready || agentAutoConnectTried.Contains(id) || session.Connection != PrinterLinkState.Disconnected) return;
        if (session.Credentials.LoadLast() is not { Credential: not null } last) return;
        if (session.Printers.FirstOrDefault(p => p.Id == last.Id) is not { } seen) return;
        agentAutoConnectTried.Add(id);
        AgentTask = ConnectAgentPrinterAsync(session, seen, null, auto: true);
    }

    internal async Task ConnectAgentPrinterAsync(PluginPrinterSession session, AgentPrinter printer, string? reason, bool auto)
    {
        if (agentBusy || session.IsConnecting || closing || session.IsRemoved) return;
        // A test instance without the opt-in connects no plugin printer (RealPrinterAccess): said before the access code is asked
        // for; the automatic reconnection says nothing.
        if (session.ConnectionsWithheld)
        {
            if (!auto) FailBusyTask(BeginBusyTask(DeviceVisuals.Format(LocalText.Get("Connecting to {0}…"), printer.Name), printer.Address),
                LocalText.Get(Vela.Application.Upload.RealPrinterAccess.RefusedText));
            return;
        }
        agentBusy = true;
        RenderAgents();
        try
        {
            var code = session.Credentials.Find(printer.Id)?.Credential;
            for (var attempt = 0; attempt < 5; attempt++)
            {
                if (code is null)
                {
                    code = await AskAgentCredentialAsync(session, printer, reason);
                    if (code is null) return;
                }
                agentCancel = new CancellationTokenSource();
                var busy = BeginBusyTask(DeviceVisuals.Format(LocalText.Get("Connecting to {0}…"), printer.Name), printer.Address, agentCancel.Cancel);
                PrinterConnectResult result;
                try { result = await Task.Run(() => session.ConnectAsync(printer, code, agentCancel.Token)); }
                catch (OperationCanceledException) { EndBusyTask(busy); return; }
                finally { agentCancel.Dispose(); agentCancel = null; }
                switch (result.Outcome)
                {
                    case PrinterConnectOutcome.Connected:
                    case PrinterConnectOutcome.Busy:
                        EndBusyTask(busy);
                        return;
                    case PrinterConnectOutcome.WrongCredential:
                        EndBusyTask(busy);
                        reason = LocalText.Get("The printer did not accept the access code. It may be mistyped, or it was changed on the printer. Enter the code the printer shows now.");
                        code = null;
                        continue;
                    case PrinterConnectOutcome.TimedOut:
                        if (auto) { EndBusyTask(busy); return; }
                        FailBusyTask(busy, DeviceVisuals.Format(LocalText.Get("{0} did not answer. Check that it is on and on the same network as this computer."), printer.Name));
                        return;
                    default:
                        if (auto) { EndBusyTask(busy); return; }
                        FailBusyTask(busy, DeviceVisuals.Format(LocalText.Get("Could not connect to {0} ({1})."), printer.Name, result.Detail ?? result.Outcome.ToString()));
                        return;
                }
            }
        }
        finally
        {
            agentBusy = false;
            RenderAgents();
        }
    }

    private Task<string?> AskAgentCredentialAsync(PluginPrinterSession session, AgentPrinter printer, string? reason) =>
        AgentCredentialPrompt is { } prompt ? prompt(session, printer, reason) : AgentCredentialDialogAsync(session, printer, reason);

    private async Task<string?> AgentCredentialDialogAsync(PluginPrinterSession session, AgentPrinter printer, string? reason)
    {
        var d = session.Declaration;
        var label = d.CredentialLabel.Length > 0 ? d.CredentialLabel : LocalText.Get("Access code");
        string? answer = null;
        var dialog = new Window
        {
            Name = "AgentCredentialDialog", Title = label, Width = 420, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = ShellStyles.SourceFont,
        };
        var box = new TextBox { Name = "AgentCredential", PasswordChar = '•', MaxLength = 64, Watermark = label };
        var error = new TextBlock { Name = "AgentCredentialError", Foreground = ThemePalette.Brush("#C62828"), TextWrapping = TextWrapping.Wrap, IsVisible = reason is not null, Text = reason ?? "" };
        var content = new StackPanel { Margin = new Thickness(20), Spacing = 12 };
        content.Children.Add(new TextBlock { Text = (printer.Name + "  " + printer.Model + "  (" + printer.Address + ")").Replace("  ()", ""), FontWeight = FontWeight.SemiBold });
        content.Children.Add(new TextBlock { Name = "AgentCredentialHint", Text = d.CredentialHint.Length > 0 ? d.CredentialHint : LocalText.Get("Enter the access code of the printer."), TextWrapping = TextWrapping.Wrap });
        content.Children.Add(error);
        content.Children.Add(box);
        content.Children.Add(new TextBlock
        {
            Text = d.CredentialNote.Length > 0 ? d.CredentialNote : LocalText.Get("The code is saved on this computer (encrypted for your Windows account) so the printer reconnects by itself next time."),
            TextWrapping = TextWrapping.Wrap, Foreground = ThemePalette.Brush("#8A8F90"), FontSize = 11,
        });
        var buttons = ShellStyles.DialogButtonRow(8);
        var ok = TextButton("Connect", () =>
        {
            var text = box.Text?.Trim() ?? "";
            if (text.Length == 0) { error.Text = LocalText.Get("Enter the access code."); error.IsVisible = true; return Task.CompletedTask; }
            answer = text; dialog.Close(); return Task.CompletedTask;
        });
        ok.IsDefault = true;
        var cancel = TextButton("Cancel", () => { dialog.Close(); return Task.CompletedTask; }); cancel.IsCancel = true;
        buttons.Children.Add(ok); buttons.Children.Add(cancel);
        content.Children.Add(buttons);
        dialog.Content = content;
        dialog.Opened += (_, _) => box.Focus();
        await ShowWorkspaceDialogAsync(dialog);
        return answer;
    }

    internal async Task RunAgentActionAsync(PluginPrinterSession session, PluginAgentAction action)
    {
        if (agentBusy || closing || session.IsRemoved) return;
        agentBusy = true;
        try
        {
            using var cts = new CancellationTokenSource();
            var busy = BeginBusyTask(action.Busy.Length > 0 ? action.Busy : action.Label, session.Declaration.Section, cts.Cancel);
            agentActionTasks[session] = busy;
            Vela.Contracts.KernelResult<bool> result;
            try { result = await Task.Run(() => session.RunActionAsync(action.Id, cts.Token)); }
            finally { agentActionTasks.Remove(session); }
            if (!result.IsSuccess)
            {
                if (result.ErrorCode == Vela.Contracts.ErrorCode.Cancelled) EndBusyTask(busy);
                else FailBusyTask(busy, DeviceVisuals.Format(LocalText.Get("Did not finish: {0}"), result.Message ?? result.ErrorCode.ToString()));
                return;
            }
            EndBusyTask(busy);
            if (result.Value)
            {
                await Task.Run(session.StopAsync);
                agentAutoConnectTried.Remove(session.Declaration.AgentId);
                await StartAgentAsync(session);
            }
        }
        finally { agentBusy = false; RenderAgents(); }
    }

    private void StopAgents()
    {
        agentCancel?.Cancel();
        foreach (var session in agentSessions.Values.ToArray())
            if (session.State != PluginAgentState.Idle && !session.IsRemoved) _ = Task.Run(async () => { try { await session.StopAsync(); } catch (Exception) { } });
    }

    private sealed class AgentUi(MainWindow window) : IPluginAgentUi
    {
        public async Task<bool> ConfirmAsync(PluginPrinterSession session, string text, string yes, CancellationToken ct)
        {
            return await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                if (window.closing || ct.IsCancellationRequested) return false;
                if (window.AgentConfirm is { } answer) return await answer(session, text);
                return await window.Confirm(session.Declaration.Section, text);
            });
        }

        public void Progress(PluginPrinterSession session, double fraction) => Dispatcher.UIThread.Post(() =>
        {
            if (window.agentActionTasks.TryGetValue(session, out var task)) window.UpdateBusyTask(task, fraction);
        });
    }

    /// <summary>CLI (agent.start): the same start as opening the agent's section; returns when it finished.</summary>
    internal async Task CliStartAgentAsync(string id)
    {
        SyncAgentSections();
        if (agentSessions.GetValueOrDefault(id) is not { } session) return;
        if (session.State is PluginAgentState.Idle) await StartAgentAsync(session);
        else if (AgentTask is { } task) await task;
    }

    /// <summary>CLI (agent.action --yes): the action behind the section's button, its questions answered yes.</summary>
    internal async Task CliRunAgentActionAsync(string id, string action)
    {
        SyncAgentSections();
        if (agentSessions.GetValueOrDefault(id) is not { } session) return;
        var previous = AgentConfirm;
        AgentConfirm = (_, _) => Task.FromResult(true);
        try { await RunAgentActionAsync(session, session.Setup.Actions.FirstOrDefault(a => a.Id == action) ?? new PluginAgentAction(action, action, "")); }
        finally { AgentConfirm = previous; }
    }
}
