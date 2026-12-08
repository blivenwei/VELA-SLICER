using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Vela.Contracts;

namespace Vela.Desktop;

public enum UnsavedChangesChoice { Save, DontSave, Cancel }

// File > New Project (Ctrl+N): unsaved changes are offered for saving first (Save / Don't save / Cancel), then the scene
// empties, the undo history and the project location reset and the title returns to Untitled; printer, process and filaments stay.
public sealed partial class MainWindow
{
    internal Task<KernelResult>? NewProjectOperation { get; private set; }
    internal Func<Task<UnsavedChangesChoice>>? UnsavedChangesPrompt { get; set; }
    internal Func<Task<KernelResult>>? ProjectRenewer { get; set; }

    private MenuItem CreateNewProjectMenuItem()
    {
        var item = localized.Bind(new MenuItem { Name = "NewProjectMenu", InputGesture = new KeyGesture(Key.N, KeyModifiers.Control) },
            "New Project", LocalizedTarget.Header);
        item.Click += (_, _) => NewProjectOperation = NewProjectFromUiAsync();
        return item;
    }

    private bool TryHandleNewProjectKey(KeyEventArgs e)
    {
        if (e.Key != Key.N || e.KeyModifiers != KeyModifiers.Control) return false;
        e.Handled = true; NewProjectOperation = NewProjectFromUiAsync(); return true;
    }

    internal async Task<KernelResult> NewProjectFromUiAsync()
    {
        if (closing) return new(ErrorCode.Cancelled);
        if (newWorkspaceTab is { } createTab) return await createTab();
        if (busy || editor.IsSlicing) return new(ErrorCode.Busy);
        await DrainTransformsAsync();   // queued moves belong to the old project
        // the text tool closes and generates first; kept changes are asked about
        if (!await SettleDecalAndConfirmAsync()) return new(ErrorCode.Cancelled);
        if (busy || closing || editor.IsSlicing) return new(ErrorCode.Busy);
        if (HasUnsavedProject())
        {
            var choice = await (UnsavedChangesPrompt ?? AskUnsavedChangesAsync)();
            if (choice == UnsavedChangesChoice.Cancel || closing) return new(ErrorCode.Cancelled);
            if (choice == UnsavedChangesChoice.Save && await SaveBeforeDiscardAsync() is { IsSuccess: false } saved) return saved;
        }
        if (busy || closing) return new(ErrorCode.Busy);
        busy = true; UpdateAvailability();
        KernelResult result;
        try { result = await (ProjectRenewer ?? (() => editor.NewProjectAsync()))(); }
        catch (Exception ex) { result = new(ErrorCode.InternalError, ex.Message); }
        finally { busy = false; }
        if (closing) return result;
        RefreshScene();
        if (result.IsSuccess) status.Text = LocalText.Get("New Project");
        else await ShowError(result.ErrorCode, result.Message);
        return result;
    }

    // "Save" in the unsaved-changes prompt: a save that cannot start (no presets selected) is explained here, a
    // started save reports itself. Anything but Success keeps the scene.
    private async Task<KernelResult> SaveBeforeDiscardAsync()
    {
        var admission = FullSaveAdmission();
        if (!admission.IsSuccess) { await ShowError(admission.ErrorCode, admission.Message); return admission; }
        return await SaveFullProjectFromUiAsync(false);
    }

    private bool HasUnsavedProject()
    {
        var scene = editor.Document.Snapshot();
        return editor.Document.SaveState.IsDirty && (scene.Geometry is not null || scene.ProjectAuthority is not null);
    }

    private async Task<UnsavedChangesChoice> AskUnsavedChangesAsync() => await AskUnsavedChangesAsync("New Project");

    private async Task<UnsavedChangesChoice> AskUnsavedChangesAsync(string title)
    {
        var built = BuildUnsavedChangesPrompt(title);
        if (presentationOwner is not null && built.Window.Content is StackPanel panel)
            panel.Children.Insert(0, new TextBlock { Text = WorkspaceTabTitle + "\n" + (editor.Document.SaveState.CurrentLocation ?? WorkspaceSessionId.ToString("N")[..8]),
                TextWrapping = Avalonia.Media.TextWrapping.Wrap, FontWeight = Avalonia.Media.FontWeight.SemiBold });
        if (Cli.CliCall.Current is { } call) call.Answer(built.Window);   // answered by --save / --discard
        else { DialogChrome.Apply(built.Window); await built.Window.ShowDialog(DialogOwner); }
        return await built.Choice;
    }

    internal static (Window Window, Task<UnsavedChangesChoice> Choice) BuildUnsavedChangesPrompt(string title = "New Project")
    {
        var choice = new TaskCompletionSource<UnsavedChangesChoice>(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = new Window { Title = LocalText.Get(title), Name = "UnsavedChangesPrompt", Width = 440, SizeToContent = SizeToContent.Height,
            CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = ShellStyles.SourceFont, FontSize = 12 };
        var panel = new StackPanel { Margin = new Avalonia.Thickness(20), Spacing = 18 };
        panel.Children.Add(new TextBlock { Text = LocalText.Get("The current project has unsaved changes, save it before continue?"),
            TextWrapping = Avalonia.Media.TextWrapping.Wrap });
        var buttons = ShellStyles.DialogButtonRow(10);
        Button Choice(string name, string text, UnsavedChangesChoice value)
        {
            var button = new Button { Name = name, Content = LocalText.Get(text), MinWidth = 88, HorizontalContentAlignment = HorizontalAlignment.Center };
            button.Click += (_, _) => { choice.TrySetResult(value); window.Close(); };
            return button;
        }
        var save = Choice("UnsavedSave", "Save", UnsavedChangesChoice.Save); save.IsDefault = true;
        var cancel = Choice("UnsavedCancel", "Cancel", UnsavedChangesChoice.Cancel); cancel.IsCancel = true;
        buttons.Children.Add(save);
        buttons.Children.Add(Choice("UnsavedDontSave", "Don't save", UnsavedChangesChoice.DontSave));
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);
        window.Content = panel;
        window.Closed += (_, _) => choice.TrySetResult(UnsavedChangesChoice.Cancel);
        return (window, choice.Task);
    }
}
