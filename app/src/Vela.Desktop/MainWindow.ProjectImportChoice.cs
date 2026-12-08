using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Vela.Application;
namespace Vela.Desktop;

// A 3MF with settings imported into an empty scene asks whether to open it as the project (its settings) or import only its
// geometry (the current presets and edits stay). EditorSession asks.
public sealed partial class MainWindow
{
    internal const string ProjectImportChoiceText = "This 3MF contains printer and process settings. Open it as a project, or import only its geometry and keep the current presets?";
    internal Func<string, Task<ProjectImportChoice>>? ProjectImportChoiceAction { get; set; }

    private void AttachProjectImportChoice() =>
        editor.ProjectImportChoiceProvider = path =>
        {
            var call = Cli.CliCall.Current;   // a command's flow keeps its marker across the dispatcher hop
            return Dispatcher.UIThread.InvokeAsync(() => Cli.CliCall.Flow(call, () =>
                closing ? Task.FromResult(ProjectImportChoice.Cancel)
                : (ProjectImportChoiceAction ?? (p => ShowModal(BuildProjectImportChoiceDialog(p))))(path)));
        };

    internal static (Window Window, Task<ProjectImportChoice> Choice) BuildProjectImportChoiceDialog(string path)
    {
        var choice = new TaskCompletionSource<ProjectImportChoice>(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = new Window { Title = LocalText.Get("Please select an action"), Name = "ProjectImportChoiceDialog", Width = 460, SizeToContent = SizeToContent.Height,
            CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = ShellStyles.SourceFont, FontSize = 12, Background = ShellStyles.Surface };
        var panel = new StackPanel { Margin = new Thickness(20), Spacing = 12 };
        panel.Children.Add(new TextBlock { Text = Path.GetFileName(path), FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(new TextBlock { Text = LocalText.Get(ProjectImportChoiceText), TextWrapping = TextWrapping.Wrap, Name = "ProjectImportChoiceMessage" });
        var buttons = ShellStyles.DialogButtonRow(8);
        Button Choice(string text, ProjectImportChoice value, bool accent = false)
        {
            var button = new Button { Content = LocalText.Get(text), Padding = new Thickness(14, 4), Name = "ProjectImport" + value };
            if (accent) { button.Background = ShellStyles.Accent; button.Foreground = Brushes.White; button.IsDefault = true; }
            if (value == ProjectImportChoice.Cancel) button.IsCancel = true;
            button.Click += (_, _) => { choice.TrySetResult(value); window.Close(); };
            return button;
        }
        buttons.Children.Add(Choice("Open as project", ProjectImportChoice.OpenAsProject, accent: true));
        buttons.Children.Add(Choice("Import geometry only", ProjectImportChoice.GeometryOnly));
        buttons.Children.Add(Choice("Cancel", ProjectImportChoice.Cancel));
        panel.Children.Add(buttons);
        window.Closed += (_, _) => choice.TrySetResult(ProjectImportChoice.Cancel);
        window.Content = panel;
        return (window, choice.Task);
    }
}
