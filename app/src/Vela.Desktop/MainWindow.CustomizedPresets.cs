using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Vela.Application;
using Vela.Localization;
namespace Vela.Desktop;

// The "Customized Preset" notice: opening a project whose printer or filament presets are not system presets (and do not inherit
// one) lists them and asks the user to make sure their G-code is safe. One OK button and "Don't show again"; the project loads
// whatever the answer. The preference "no_warn_when_modified_gcodes" = "true" skips it.
public sealed partial class MainWindow
{
    // Catalog msgids (the shipped catalog spells "3MF").
    internal const string CustomizedPresetsLead = "The 3MF has the following customized filament or printer presets:";
    internal const string CustomizedPresetsTail = "Please confirm that the G-code within these presets is safe to prevent any damage to the machine!";
    internal const string GcodeWarningsLabel = "No warnings when loading 3MF with modified G-code";

    internal GcodeWarningPreferenceStore GcodeWarningStore { get; set; } = new(Path.Combine(DataRoot.Root, "preferences.json"));

    /// <summary>The notice for a list of preset names; returns whether "Don't show again" was ticked. Default: a modal dialog.</summary>
    internal Func<IReadOnlyList<string>, Task<bool>>? CustomizedPresetsAction { get; set; }

    private void AttachCustomizedPresetsNotice() =>
        editor.CustomizedPresetsNotice = names =>
        {
            if (GcodeWarningStore.Load()) return Task.CompletedTask;
            var call = Cli.CliCall.Current;   // a command's flow keeps its marker across the dispatcher hop
            return Dispatcher.UIThread.InvokeAsync(() => Cli.CliCall.Flow(call, async () =>
            {
                if (closing) return false;
                var dontShow = await (CustomizedPresetsAction ?? (n => ShowModal(BuildCustomizedPresetsDialog(n))))(names);
                if (dontShow) GcodeWarningStore.Save(true);
                return dontShow;
            }));
        };

    /// <summary>Lead, a blank line, "-name" per preset (byte order, as the engine sends them), a blank line, tail.</summary>
    internal static string CustomizedPresetsMessage(IReadOnlyList<string> names) =>
        LocalText.Get(CustomizedPresetsLead) + "\n" + string.Concat(names.Select(n => "-" + n + "\n")) + "\n" + LocalText.Get(CustomizedPresetsTail);

    internal static (Window Window, Task<bool> DontShowAgain) BuildCustomizedPresetsDialog(IReadOnlyList<string> names)
    {
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = new Window { Title = LocalText.Get("Customized Preset"), Name = "CustomizedPresetDialog", Width = 460, SizeToContent = SizeToContent.Height,
            CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = ShellStyles.SourceFont, FontSize = 12, Background = ShellStyles.Surface };
        var panel = new StackPanel { Margin = new Thickness(20), Spacing = 12 };
        panel.Children.Add(new TextBlock { Text = CustomizedPresetsMessage(names), TextWrapping = TextWrapping.Wrap, Name = "CustomizedPresetMessage" });
        // No Name: a CheckBox is a Button to --answer, and "pressing" it would not close the notice (the command line cannot tick it).
        var dontShow = new CheckBox { Content = LocalText.Get("Don't show again") };
        var ok = new Button { Content = LocalText.Get("OK"), Padding = new Thickness(14, 4), Name = "CustomizedPresetOk", IsDefault = true, IsCancel = true,
            Background = ShellStyles.Accent, Foreground = Brushes.White };
        ok.Click += (_, _) => { result.TrySetResult(dontShow.IsChecked == true); window.Close(); };
        // Closing the window is the same as OK (the original ignores the dialog's result); the check box state counts either way.
        window.Closed += (_, _) => result.TrySetResult(dontShow.IsChecked == true);
        var row = ShellStyles.DialogButtonRow(8);
        row.Children.Add(ok);
        var bottom = new DockPanel();
        DockPanel.SetDock(row, Dock.Right);
        bottom.Children.Add(row);
        dontShow.VerticalAlignment = VerticalAlignment.Center;
        bottom.Children.Add(dontShow);
        panel.Children.Add(bottom);
        window.Content = panel;
        return (window, result.Task);
    }

    internal Task<bool> ChangeGcodeWarnings(bool value)
    {
        var saved = GcodeWarningStore.Save(value);
        if (!saved.IsSuccess) { status.Text = saved.ErrorCode + ": " + saved.Message; return Task.FromResult(false); }
        return Task.FromResult(true);
    }
}
