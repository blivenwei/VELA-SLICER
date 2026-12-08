using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Vela.Application;
using Vela.Application.DimensionCalibration;
using Vela.Contracts;
using Vela.Desktop.Calibration;

namespace Vela.Desktop;

public partial class MainWindow
{
    internal string? CalibrationDataRoot { get; set; }
    internal Func<bool>? CalibrationTabsFull { get; set; }
    internal Func<Task<KernelResult<(EditorSession Editor, Func<bool, Task<KernelResult>> Finish)>>>? CalibrationPieceSession { get; set; }
    internal Func<IReadOnlyList<EditorSession>>? CalibrationOpenEditors { get; set; }
    internal Func<string, string, IReadOnlyCollection<string>, Task<string?>>? CalibrationPresetNamePrompt { get; set; }
    internal Func<string, Task<KernelResult>>? CalibrationOpenProjectTab { get; set; }
    internal Func<DateTimeOffset> CalibrationClock { get; set; } = () => DateTimeOffset.UtcNow;

    private string CalibrationRoot => CalibrationDataRoot ?? Vela.Application.DataRoot.Root;

    private Control CreateDimensionCalibrationView() => new DimensionCalibrationView(CalibrationViewHost());

    private DimCalViewHost CalibrationViewHost() => new()
    {
        Editor = editor,
        Pending = DimCalPendingStore.InDataRoot(CalibrationRoot),
        Confirm = (title, message) => DialogOrCancel(Confirm(title, message), false),
        BeginBusy = (title, cancel) => BeginBusyTask(title, null, cancel, TimeSpan.FromMilliseconds(500)),
        EndBusy = task => EndBusyTask((BusyTask)task),
        FailBusy = (task, text) => FailBusyTask((BusyTask)task, text),
        ProjectTabsFull = () => CalibrationTabsFull?.Invoke() ?? managedManager is { } manager && manager.Sessions.Count >= ProjectSessionManager.MaximumSessions,
        CreatePieceSession = () => CalibrationPieceSession?.Invoke() ?? calibrationSessionCreator?.Invoke()
            ?? Task.FromResult(new KernelResult<(EditorSession, Func<bool, Task<KernelResult>>)>(ErrorCode.Unsupported, default, LocalText.Get("Project tabs are not available in this window."))),
        OpenEditors = () => CalibrationOpenEditors?.Invoke() ?? calibrationOpenEditors?.Invoke() ?? [editor],
        AskPresetName = (title, initial, existing) => DialogOrCancel(CalibrationPresetNamePrompt?.Invoke(title, initial, existing) ?? ShowFilamentPresetNameDialog(title, initial, existing), (string?)null),
        OpenProjectTab = OpenCalibrationProjectTabAsync,
        Clock = () => CalibrationClock(),
    };

    /// <summary>A dialog of the calibration page that is not answered (the project tab closed meanwhile, or a command-line call could
    /// not answer it) counts as Cancel: the buttons await it in event handlers, where the exception would end the app.</summary>
    private static async Task<T> DialogOrCancel<T>(Task<T> dialog, T cancelled)
    {
        try { return await dialog; }
        catch (OperationCanceledException) { return cancelled; }
    }

    private async Task<KernelResult> OpenCalibrationProjectTabAsync(string path)
    {
        if (CalibrationOpenProjectTab is { } open) return await open(path);
        if (closing) return new(ErrorCode.Cancelled);
        if (openWorkspaceTab is null) return new(ErrorCode.Unsupported, LocalText.Get("Project tabs are not available in this window."));
        return await OpenLocalInputAsync(path, ProjectOpenIntent.OpenProject, ProjectOpenOrigin.Menu);
    }

    /// <summary>The name of a user filament preset saved from a system preset with its calibration: a name box with the default, OK only
    /// for a name not taken (the engine does not overwrite one), Cancel.</summary>
    private async Task<string?> ShowFilamentPresetNameDialog(string title, string initial, IReadOnlyCollection<string> existing)
    {
        var result = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = new Window { Title = title, Width = 480, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = ShellStyles.SourceFont, Name = "DimCalPresetNameDialog" };
        var content = new StackPanel { Margin = new Thickness(20), Spacing = 10 };
        content.Children.Add(new TextBlock { Text = LocalText.Get("A system preset cannot hold the calibration; it is saved as a user filament preset."), TextWrapping = TextWrapping.Wrap });
        content.Children.Add(new TextBlock { Text = LocalText.Get("Filament preset name"), FontWeight = FontWeight.SemiBold });
        var name = new TextBox { Text = initial, Name = "DimCalPresetNameBox", MinHeight = 28 };
        content.Children.Add(name);
        var notice = new TextBlock { Foreground = ShellStyles.AccentText, TextWrapping = TextWrapping.Wrap, FontSize = 11 };
        content.Children.Add(notice);
        var buttons = ShellStyles.DialogButtonRow(8);
        var ok = new Button { Content = LocalText.Get("OK"), Name = "DimCalPresetNameOk", Padding = new Thickness(14, 3), IsDefault = true };
        var cancel = new Button { Content = LocalText.Get("Cancel"), Name = "DimCalPresetNameCancel", Padding = new Thickness(14, 3) };
        void Update()
        {
            var text = (name.Text ?? "").Trim();
            var taken = existing.Contains(text);
            ok.IsEnabled = text.Length != 0 && !taken;
            notice.Text = text.Length == 0 ? LocalText.Get("Name can't be empty.") : taken ? LocalText.Get("Preset \"%1%\" already exists.").Replace("%1%", text) : "";
        }
        name.TextChanged += (_, _) => Update();
        name.KeyDown += (_, e) => { if (e.Key == Key.Enter && ok.IsEnabled) { e.Handled = true; result.TrySetResult((name.Text ?? "").Trim()); window.Close(); } };
        ok.Click += (_, _) => { result.TrySetResult((name.Text ?? "").Trim()); window.Close(); };
        cancel.Click += (_, _) => { result.TrySetResult(null); window.Close(); };
        window.Closed += (_, _) => result.TrySetResult(null);
        buttons.Children.Add(ok); buttons.Children.Add(cancel);
        content.Children.Add(buttons);
        window.Content = content;
        Update();
        await ShowWorkspaceDialogAsync(window);
        return result.Task.IsCompleted ? result.Task.Result : null;
    }

    private static IEnumerable<(Vela.Application.Calibration.CalibrationTest Kind, string Title, string Subtitle, string Description)> CalibrationSuiteKinds() =>
        Vela.Application.Calibration.CalibrationCards.All.Select(c => (c.Test, LocalText.Get(c.Title), LocalText.Get(c.Subtitle), LocalText.Get(c.Description)));

    private Control CreateCalibrationSuiteView(Vela.Application.Calibration.CalibrationTest kind, string title, string description)
    {
        var common = CalibrationViewHost();
        return new ScrollViewer { Content = new CalibrationSuiteView(new CalibrationSuiteHost
        {
            Common = common,
            ShowDialog = ShowWorkspaceDialogAsync,
            OpenUrl = url => _ = Launcher.LaunchUriAsync(new Uri(url)),
        }, kind, title, description) };
    }

    private Control CreateFlowCalibrationView() => new FlowCalibrationView(Vela.Application.Device.FlowCalibrationStore.InDirectory(CalibrationRoot),
        () => deviceMonitor?.Current, Confirm, (title, cancel) => BeginBusyTask(title, null, cancel, TimeSpan.FromMilliseconds(500)),
        task => EndBusyTask((BusyTask)task), (task, text) => FailBusyTask((BusyTask)task, text));
}
