using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Vela.Contracts;
using Vela.Desktop.Plugins;

namespace Vela.Desktop;

/// <summary>
/// Plugins: the manager window from the title bar's Plugins button, and what plugin home sources need of this window: the busy
/// card for their downloads, the tick list, the status line and opening (the first file through the existing open flow, unsaved
/// changes asked first; the rest through the add path of <see cref="AddModelPathsAsync"/>).
/// </summary>
public sealed partial class MainWindow
{
    internal Task ShowWorkspacePluginsAsync(bool onlinePage = false) =>
        PluginHost.Current is { } host ? ShowWorkspaceDialogAsync(new PluginManagerWindow(host, onlinePage)) : Task.CompletedTask;

    private PluginServices? pluginServices;
    internal IPluginHomeServices PluginHomeServices => pluginServices ??= new PluginServices(this);

    internal Func<IReadOnlyList<string>, string, Task<IReadOnlyList<string>?>>? PluginChooseAction { get; set; }

    private sealed class PluginServices(MainWindow window) : IPluginHomeServices
    {
        // Downloads with headers report from a worker thread: the busy card is only touched on the UI thread.
        private sealed class Progress(MainWindow window, BusyTask task) : IPluginProgress
        {
            private static void OnUi(Action action)
            {
                if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess()) action();
                else Avalonia.Threading.Dispatcher.UIThread.Post(action);
            }
            public void Report(double value) => OnUi(() => window.UpdateBusyTask(task, value));
            public void End() => OnUi(() => window.EndBusyTask(task));
            public void Fail(string text) => OnUi(() => window.FailBusyTask(task, text));
        }

        public IPluginProgress BeginProgress(string title, string detail, Action cancel) => new Progress(window, window.BeginBusyTask(title, detail, cancel));

        public Task<PluginOpenOutcome> OpenAsync(IReadOnlyList<string> paths) => window.OpenPluginFilesAsync(paths);

        public string DownloadFolder() => HomeDownloadFolder();

        public Task OpenModelAsync(Vela.Desktop.Web.ModelFileDownload download) => window.DownloadAndOpenModelAsync(download);

        public bool ModelDownloadBusy => window.closing || window.modelDownloadRunning;

        public void Notify(string text) { if (!window.closing) window.status.Text = text; }

        public async Task<IReadOnlyList<string>?> ChooseAsync(IReadOnlyList<string> items, string title, CancellationToken ct)
        {
            if (window.closing || ct.IsCancellationRequested) return null;
            if (window.PluginChooseAction is { } answer) return await answer(items, title);
            var (dialog, result) = BuildPluginChooseDialog(items, title);
            using var registration = ct.Register(() => Avalonia.Threading.Dispatcher.UIThread.Post(dialog.Close));
            await window.ShowWorkspaceDialogAsync(dialog);
            var chosen = await result;
            return ct.IsCancellationRequested ? null : chosen;
        }
    }

    /// <summary>Outcomes: Opened (the first file opened; the rest were added), NotNow (busy, slicing, or the unsaved-changes
    /// question cancelled) or Failed.</summary>
    internal async Task<PluginOpenOutcome> OpenPluginFilesAsync(IReadOnlyList<string> paths)
    {
        if (closing || paths.Count == 0) return PluginOpenOutcome.NotNow;
        if (busy || editor.IsSlicing || modelDownloadRunning)
        {
            status.Text = Path.GetFileName(paths[0]) + " — " + LocalText.Get("Downloaded; open it when the current task has finished.");
            return PluginOpenOutcome.NotNow;
        }
        if (!(await PrepareWorkspaceNavigationAsync()).IsSuccess) return PluginOpenOutcome.NotNow;
        if (closing || busy) return PluginOpenOutcome.NotNow;
        busy = true; UpdateAvailability();
        KernelResult opened;
        try { opened = await OpenInputWithRecoveryAsync(paths[0], ProjectOpenIntent.OpenProject, ProjectOpenOrigin.Menu); }
        catch (Exception ex) { opened = new(ErrorCode.IoError, ex.Message); if (!closing) await ShowError(ErrorCode.IoError, ex.Message); }
        finally { busy = false; if (!closing) UpdateAvailability(); }
        if (closing) return PluginOpenOutcome.NotNow;
        if (opened.ErrorCode == ErrorCode.Cancelled) return PluginOpenOutcome.NotNow;
        if (!opened.IsSuccess) return PluginOpenOutcome.Failed;
        if (paths.Count > 1) await AddModelPathsAsync(paths.Skip(1).ToArray());
        return PluginOpenOutcome.Opened;
    }

    internal static (Window Window, Task<IReadOnlyList<string>?> Result) BuildPluginChooseDialog(IReadOnlyList<string> items, string title)
    {
        var result = new TaskCompletionSource<IReadOnlyList<string>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = new Window { Title = title.Length > 0 ? title : LocalText.Get("Choose"), Name = "PluginChooseDialog", Width = 480, SizeToContent = SizeToContent.Height, MaxHeight = 600,
            CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = ShellStyles.SourceFont, FontSize = 12, Background = ShellStyles.Surface };
        var checks = items.Select(i => new CheckBox { IsChecked = true, Content = new TextBlock { Text = i, TextWrapping = TextWrapping.Wrap } }).ToArray();
        var list = new StackPanel { Spacing = 6 };
        foreach (var c in checks) list.Children.Add(c);
        var ok = new Button { Content = LocalText.Get("OK"), IsDefault = true, Name = "PluginChooseOk" };
        var cancel = new Button { Content = LocalText.Get("Cancel"), IsCancel = true, Name = "PluginChooseCancel" };
        ok.Click += (_, _) => { result.TrySetResult(items.Where((_, i) => checks[i].IsChecked == true).ToArray()); window.Close(); };
        cancel.Click += (_, _) => { result.TrySetResult(null); window.Close(); };
        window.Closed += (_, _) => result.TrySetResult(null);
        var buttons = ShellStyles.DialogButtonRow(8);
        buttons.Children.Add(ok); buttons.Children.Add(cancel);
        window.Content = new StackPanel { Margin = new Thickness(20), Spacing = 14, Children =
        {
            new ScrollViewer { Content = list, MaxHeight = 440, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled },
            buttons,
        } };
        return (window, result.Task);
    }
}
