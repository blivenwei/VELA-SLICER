using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Vela.Contracts;
namespace Vela.Desktop.Cli;

/// <summary>An isolated test instance must never take the foreground or the owner's keys. This probe tries every way the app could (each
/// Win32 call Avalonia makes, see NoActivateHook) while a test types in a window of its own; the test checks the real foreground, and
/// the reply says what the app saw.</summary>
internal static class ActivationProbeCommands
{
    internal static readonly string[] Steps = ["activate", "restore", "popup", "dialog", "webview"];

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [CliCommand("ui", Name = "activation_probe", Description = "Test only: tries every way the app could take the foreground, each held "
        + "--hold ms: activate (Window.Activate = SetForegroundWindow), restore (WindowState maximized and back = ShowWindow with "
        + "activation), popup (an owned window with the dialogs' frame shown with ShowActivated, its text box focused, Activate), "
        + "dialog (a modal dialog with a focused text box, closed again: SetActiveWindow(owner) + owner.Activate), webview (an owned "
        + "window with a web page that keeps focusing its input). --steps picks some (comma separated). Replies with whether one of "
        + "the app's windows had the foreground, the keys its windows got and the activation hook's counts. Isolated instances only.",
        Tags = ["test"])]
    [CliArg("steps", "Comma separated: activate, restore, popup, dialog, webview (default all).")]
    [CliArg("hold", "Milliseconds each step stays open (default 800; the web page gets 3000 more to start).")]
    private static async Task<CliReply> Probe(CliContext c)
    {
        if (!DeviceCommands.IsolatedInstance)
            return CliContext.Refused(ErrorCode.Unsupported, "owner_instance", "ui.activation_probe runs on isolated instances only.");
        var steps = (c.Arg("steps") ?? string.Join(",", Steps)).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (steps.FirstOrDefault(s => !Steps.Contains(s)) is { } unknown) return CliContext.Usage("Unknown step " + unknown + "; steps: " + string.Join(", ", Steps) + ".");
        var hold = 800;
        if (c.Arg("hold") is { } holdText && (!int.TryParse(holdText, out hold) || hold is < 0 or > 10000)) return CliContext.Usage("--hold takes 0 to 10000 ms.");
        var all = (Avalonia.Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Windows.ToArray() ?? [];
        if ((all.FirstOrDefault(w => w.Owner is null && w.IsVisible && all.Any(o => o.Owner == w)) ?? all.FirstOrDefault(w => w.Owner is null && w.IsVisible)) is not { } owner)
            return CliContext.Failed(ErrorCode.InvalidArgument, "not_found", "No main window is shown.");

        var keys = 0;
        void CountKeys(Window w) => w.AddHandler(InputElement.KeyDownEvent, (_, _) => keys++, RoutingStrategies.Tunnel, handledEventsToo: true);
        CountKeys(owner);
        var (allowed, refused, undone) = (NoActivateHook.AllowedActivations, NoActivateHook.RefusedActivations, NoActivateHook.UndoneActivations);
        var results = new JsonArray();
        foreach (var step in steps)
        {
            using var watch = new ForegroundWatch();
            string? note = null;
            switch (step)
            {
                case "activate":
                    owner.Activate();
                    await Task.Delay(hold);
                    break;
                case "restore":
                    var state = owner.WindowState;
                    owner.WindowState = WindowState.Maximized;
                    await Task.Delay(hold / 2);
                    owner.WindowState = state == WindowState.Maximized ? WindowState.Normal : state;
                    await Task.Delay(hold / 2);
                    if (state == WindowState.Maximized) owner.WindowState = state;
                    break;
                case "popup":
                {
                    var box = new TextBox { Name = "ProbeText" };
                    var popup = new Window { Name = "ActivationProbePopup", Title = "probe", Width = 320, Height = 160, ShowInTaskbar = false, ShowActivated = true, Content = box };
                    DialogChrome.Apply(popup, modeless: true);
                    CountKeys(popup);
                    popup.Show(owner);
                    box.Focus();
                    popup.Activate();
                    await Task.Delay(hold);
                    note = "text box focused " + box.IsFocused + ", text '" + box.Text + "'";   // ui.type --window ActivationProbePopup sets it meanwhile
                    popup.Close();
                    break;
                }
                case "dialog":
                {
                    var box = new TextBox { Name = "ProbeText" };
                    var dialog = new Window { Name = "ActivationProbeDialog", Title = "probe", Width = 320, Height = 160, ShowInTaskbar = false, Content = box };
                    dialog.Opened += (_, _) => { box.Focus(); dialog.Activate(); };
                    CountKeys(dialog);
                    var shown = dialog.ShowDialog(owner);
                    await Task.Delay(hold);
                    dialog.Close();
                    await shown;
                    await Task.Delay(hold);   // after the close: SetActiveWindow(owner) and owner.Activate()
                    break;
                }
                case "webview":
                {
                    if (Vela.Desktop.Web.WebView2Host.RuntimeVersion() is null) { note = "skipped: no WebView2 runtime"; break; }
                    var browser = new Vela.Desktop.Web.WebView2Host(Path.Combine(Vela.Application.DataRoot.Root, "WebView2"));
                    var ready = new TaskCompletionSource<string?>();
                    browser.Ready += core =>
                    {
                        core.NavigateToString("<html><body><input id=t autofocus><script>setInterval(function(){document.getElementById('t').focus();},50);</script></body></html>");
                        ready.TrySetResult(null);
                    };
                    browser.Failed += reason => ready.TrySetResult(reason);
                    var page = new Window { Name = "ActivationProbeWeb", Title = "probe", Width = 400, Height = 240, ShowInTaskbar = false, ShowActivated = true, Content = browser };
                    CountKeys(page);
                    page.Show(owner);
                    var failed = await ready.Task.WaitAsync(TimeSpan.FromSeconds(15)).ContinueWith(t => t.IsCompletedSuccessfully ? t.Result : "timeout", TaskScheduler.Default);
                    if (failed is not null) note = "web page not started: " + failed;
                    browser.Focus();
                    await Task.Delay(hold + 3000);
                    page.Close();
                    break;
                }
            }
            await Task.Delay(100);
            results.Add(new JsonObject { ["step"] = step, ["foreground_ours"] = watch.Seen, ["note"] = note });
        }
        return CliContext.Ok(new JsonObject
        {
            ["steps"] = results, ["keys_received"] = keys, ["engaged"] = NoActivateHook.Engaged,
            ["allowed"] = NoActivateHook.AllowedActivations - allowed, ["refused"] = NoActivateHook.RefusedActivations - refused,
            ["undone"] = NoActivateHook.UndoneActivations - undone,
        });
    }

    private sealed class ForegroundWatch : IDisposable
    {
        private readonly CancellationTokenSource stop = new();
        private readonly Task task;
        private volatile bool seen;
        public bool Seen { get { Dispose(); return seen; } }
        public ForegroundWatch() => task = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                GetWindowThreadProcessId(GetForegroundWindow(), out var process);
                if (process == (uint)Environment.ProcessId) seen = true;
                try { await Task.Delay(5, stop.Token); } catch (OperationCanceledException) { }
            }
        });
        public void Dispose() { if (!stop.IsCancellationRequested) { stop.Cancel(); task.Wait(1000); } }
    }
}
