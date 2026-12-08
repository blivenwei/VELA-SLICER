using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Vela.Application;
using Vela.Contracts;
namespace Vela.Desktop;

public enum DropChoice { Add, Replace, NewTab, Cancel }

// File > Open opens a project (a tab of its own when the window has tabs). The first toolbar button, File > Import (Ctrl+I) and 添加 on
// the drop prompt add the file's objects through EditorSession.AppendModelAsync; an empty scene imports normally. Dropping files: an
// empty scene opens them in this tab without asking; a scene with a model asks 添加 / 替换 (this tab) / 在新页签中打开 / 取消. The accepted files
// are ModelFileFormats (official FT_MODEL limited to what SliceCore reads); the import dialog takes several files.
public sealed partial class MainWindow
{
    // English sources (LocalText); "Add Models", "Add", "Cancel" are catalogue msgids, the others are in drop-choice.json.
    internal const string AddModelText = "Add Models";
    internal const string DropChoiceTitle = "Add or replace?";
    internal const string DropChoiceMessage = "The current scene already has models. Add \"{0}\" to the current scene, or replace the current scene with it?";
    internal const string DropChoiceTabMessage = "The current scene already has models. Add \"{0}\" to the current scene, replace the current scene with it, or open it in a new tab?";
    internal const string DropFilesText = "{0} and {1} more files";
    internal const string DropAddText = "Add";
    internal const string DropReplaceText = "Replace";
    internal const string DropNewTabText = "Open in new tab";
    internal const string DropCancelText = "Cancel";
    /// <summary>The official "Supported files" filter (FT_MODEL) of every model file dialog.</summary>
    internal static FilePickerFileType[] ModelFileType => [new FilePickerFileType(LocalText.Get(ModelFileFormats.FilterName)) { Patterns = ModelFileFormats.Patterns }];
    /// <summary>Test seam: the append command (default EditorSession.AppendModelAsync).</summary>
    internal Func<string, Task<KernelResult>>? ModelAppender { get; set; }
    /// <summary>Test seam: the 添加 / 替换 / 在新页签中打开 / 取消 answer for a drop onto a non-empty scene (default: the dialog);
    /// the argument is the shown file name.</summary>
    internal Func<string, Task<DropChoice>>? DropChoiceAction { get; set; }

    private void InitializeModelDrop()
    {
        DragDrop.SetAllowDrop(workspaceRoot, true);
        workspaceRoot.AddHandler(DragDrop.DragOverEvent, (_, e) =>
            e.DragEffects = !busy && !closing && DroppedModelPaths(e).Count > 0 ? DragDropEffects.Copy : DragDropEffects.None);
        workspaceRoot.AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            var paths = DroppedModelPaths(e);
            if (paths.Count == 0) return;
            e.Handled = true;
            InputOperation = DropModelsAsync(paths);
        });
    }

    private static List<string> DroppedModelPaths(DragEventArgs e) =>
#pragma warning disable CS0618 // IDataObject file list (Avalonia 11.3 keeps it as the documented drop source)
        DroppableModelPaths((e.Data.GetFiles() ?? []).Select(x => x.TryGetLocalPath()).OfType<string>().ToList());
#pragma warning restore CS0618

    /// <summary>The dropped files the app takes: model files; a lone .svg is official's SVG emboss tool, which this app does not have,
    /// so that drop takes nothing.</summary>
    internal static List<string> DroppableModelPaths(IReadOnlyList<string> dropped)
    {
        var paths = dropped.Where(ModelFileFormats.IsModelFile).ToList();
        return ModelFileFormats.IsLoneSvgDrop(paths) && dropped.Count == 1 ? [] : paths;
    }

    private async Task AddModel()
    {
        if (busy || closing) return;
        IReadOnlyList<string> paths;
        if (LocalInputPicker is { } picker) paths = await picker(ProjectOpenIntent.ImportGeometry) is { } one ? [one] : [];
        else
        {
            // as official import_model: several files, loaded in the order the dialog gives them (add_model does not sort).
            var selected = await PresentationStorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            { Title = LocalText.Get(AddModelText), AllowMultiple = true, FileTypeFilter = ModelFileType });
            paths = selected.Select(f => f.TryGetLocalPath() ?? "").ToArray();
        }
        if (paths.Count == 0 || closing) return;
        if (paths.Any(p => p.Length == 0)) { await ShowError(ErrorCode.InvalidArgument, "A local file is required."); return; }
        await AddModelPathsAsync(paths);
    }

    /// <summary>Files dropped on the window: an empty scene opens the first one in this tab without asking and adds the rest; a scene
    /// with a model asks 添加 / 替换 / 在新页签中打开 (with tabs) / 取消.</summary>
    internal async Task DropModelsAsync(IReadOnlyList<string> paths)
    {
        if (busy || closing || paths.Count == 0) return;
        // As Lix: Prepare and the 3D view are selected before loading: the preview draws no model, so a replace or add from it showed
        // an empty plate, and a failed one kept a stale view.
        SelectMode(false);
        var empty = !SceneHasModel();
        var choice = DropChoice.Replace;
        if (!empty)
        {
            var name = paths.Count > 1
                ? string.Format(System.Globalization.CultureInfo.CurrentCulture, LocalText.Get(DropFilesText), Path.GetFileName(paths[0]), paths.Count - 1)
                : Path.GetFileName(paths[0]);
            // As Bambu ProjectDropDialog: for a 3MF the choice made last time is the default (first time "Open as project" = 替换);
            // other files default to 添加.
            var is3mf = string.Equals(Path.GetExtension(paths[0]), ".3mf", StringComparison.OrdinalIgnoreCase);
            var asProject = (AppPreferences.Loaded ?? AppPreferences.Values.Defaults).Import3mfAsProject;
            var preferred = is3mf && asProject ? DropChoice.Replace : DropChoice.Add;
            choice = await (DropChoiceAction ?? (n => ShowModal(BuildDropChoiceDialog(n, newTab: openWorkspaceTab is not null, preferred))))(name);
            if (choice == DropChoice.NewTab && openWorkspaceTab is null) choice = DropChoice.Cancel;   // offered only with tabs
            if (is3mf && (choice is DropChoice.Add or DropChoice.Replace) && (choice == DropChoice.Replace) != asProject)
                _ = AppPreferences.SetAsync(AppPreferences.Import3mfAsProjectKey, choice == DropChoice.Replace);
        }
        if (choice == DropChoice.Cancel || closing || busy) return;
        if (choice == DropChoice.Add) { await AddModelPathsAsync(paths); return; }
        // 替换 (Bambu "Open as project", load_project): the current tab's project is replaced, so its unsaved changes are offered
        // for saving first, as a new project does.
        if (choice == DropChoice.Replace && !empty)
        {
            if (!(await PrepareWorkspaceNavigationAsync()).IsSuccess || busy || closing) return;
            if (HasUnsavedProject())
            {
                var unsaved = await (UnsavedChangesPrompt ?? (() => AskUnsavedChangesAsync("Open Project")))();
                if (unsaved == UnsavedChangesChoice.Cancel || closing) return;
                if (unsaved == UnsavedChangesChoice.Save && await SaveBeforeDiscardAsync() is { IsSuccess: false }) return;
            }
            if (busy || closing) return;
        }
        // An empty scene and 替换 load into this tab; 在新页签中打开 opens a tab of its own.
        var newTab = choice == DropChoice.NewTab;
        var intoTab = false;
        busy = true; UpdateAvailability();
        try
        {
            var opened = await OpenLocalInputAsync(paths[0], ProjectOpenIntent.OpenProject, ProjectOpenOrigin.DragDrop, intoCurrentSession: !newTab);
            // A file another tab holds: the engine keeps one session per file, so it opens as a copy tab, as File > Open does; an
            // empty tab is replaced by it, a tab with a model stays as it is.
            if (!newTab && opened.ErrorCode == ErrorCode.Busy && openWorkspaceTab is not null && !closing)
            {
                opened = await OpenLocalInputAsync(paths[0], ProjectOpenIntent.OpenProject, ProjectOpenOrigin.DragDrop);
                intoTab = true;
            }
            if (closing) return;
            if (!opened.IsSuccess) { if (opened.ErrorCode != ErrorCode.Cancelled) await ShowError(opened.ErrorCode, opened.Message); return; }
        }
        catch (Exception ex) { if (!closing) await ShowError(ErrorCode.IoError, ex.Message); return; }
        finally { busy = false; if (!closing) UpdateAvailability(); }
        if (paths.Count == 1) return;
        var rest = paths.Skip(1).ToArray();
        // The other files join the scene the first one opened in: this tab, or the new tab now in front.
        if (!newTab && !intoTab) await AddModelPathsAsync(rest);
        else if (ActiveWorkspaceWindow?.Invoke() is { } tab && !ReferenceEquals(tab, this)) await tab.AddModelPathsAsync(rest);
    }

    /// <summary>A drop as the window's drop handler starts it (the command line's ui.drop).</summary>
    internal void StartDrop(IReadOnlyList<string> paths) => InputOperation = DropModelsAsync(paths);

    internal Func<MainWindow?>? ActiveWorkspaceWindow { get; set; }

    private async Task AddModelPathsAsync(IReadOnlyList<string> paths)
    {
        if (busy || closing) return;
        busy = true; UpdateAvailability();
        try
        {
            // New objects are placed around the positions shown.
            if (TransformsPending) await FlushTransformsAsync();
            if (!editor.Document.Snapshot().Transforms.IsEmpty) { status.Text = LocalText.Get(TransformRevertedText); return; }
            foreach (var path in paths)
            {
                KernelResult result;
                if (!SceneHasModel())
                    result = await OpenLocalInputAsync(path, ProjectOpenIntent.ImportGeometry, ProjectOpenOrigin.Menu);
                else
                {
                    // AppendModelAsync owns target-plate selection, locks and backend capability checks.
                    // Multi-plate and complete-project scenes use that same guarded append path.
                    var before = editor.LastImportReport;
                    // The card's Cancel stops the filament check, the colour mapping and the append itself.
                    using var cancel = new CancellationTokenSource();
                    BeginLoading(path, cancel.Cancel);
                    try
                    {
                        result = await (ModelAppender ?? (p => editor.AppendModelAsync(p, cancel.Token)))(path);
                        // The new scene's per-vertex work off the UI thread, as after an open (MainWindow.OpenInput.cs).
                        if (result.IsSuccess && !closing) await viewport.PrepareSceneAsync(editor.Meshes);
                    }
                    finally { EndLoading(); }
                    if (result.IsSuccess && !closing)
                    {
                        SelectMode(false);   // as Lix: every load ends in Prepare / 3D
                        RefreshScene();
                        status.Text = LocalText.Get(AddModelText) + ": " + Path.GetFileName(path) + (string.IsNullOrWhiteSpace(result.Message) ? "" : " — " + result.Message);
                        if (editor.LastImportReport is { } report && !ReferenceEquals(report, before)) ShowPublishedImportReport(report.RequestId);
                    }
                }
                if (closing) return;
                if (!result.IsSuccess) { if (result.ErrorCode != ErrorCode.Cancelled) await ShowError(result.ErrorCode, result.Message); return; }
            }
        }
        catch (Exception ex) { if (!closing) await ShowError(ErrorCode.IoError, ex.Message); }
        finally { busy = false; if (!closing) UpdateAvailability(); }
    }

    private bool SceneHasModel() => editor.Document.Snapshot() is var snapshot && (snapshot.KernelInputPath is not null
        || snapshot.Geometry?.Json is { ValueKind: System.Text.Json.JsonValueKind.Object } json && json.TryGetProperty("objects", out var objects)
            && objects.ValueKind == System.Text.Json.JsonValueKind.Array && objects.GetArrayLength() > 0);

    /// <summary>The drop prompt in the app's own dialog frame (title bar with Close only), in the interface language. <paramref
    /// name="newTab"/>: the window has tabs, so 在新页签中打开 is offered. <paramref name="preferred"/>: the default button (Enter), 添加 or
    /// 替换.</summary>
    internal static (Window Window, Task<DropChoice> Choice) BuildDropChoiceDialog(string fileName, bool newTab = true, DropChoice preferred = DropChoice.Add)
    {
        var choice = new TaskCompletionSource<DropChoice>(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = new Window { Title = LocalText.Get(DropChoiceTitle), Name = "DropChoiceDialog", Width = 580, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = ShellStyles.SourceFont, FontSize = 13, Background = ShellStyles.Surface,
            ShowInTaskbar = false };
        var panel = new StackPanel { Margin = new Thickness(20, 16, 20, 18), Spacing = 16 };
        panel.Children.Add(new TextBlock { Name = "DropChoiceMessage", TextWrapping = TextWrapping.Wrap,
            Text = string.Format(System.Globalization.CultureInfo.CurrentCulture, LocalText.Get(newTab ? DropChoiceTabMessage : DropChoiceMessage), fileName) });
        var buttons = ShellStyles.DialogButtonRow(8);
        Button Choice(string text, DropChoice value, bool accent = false)
        {
            var button = new Button { Content = LocalText.Get(text), Padding = new Thickness(14, 4), Name = "DropChoice" + value };
            if (accent) button.IsDefault = true;   // the dialog style draws it as the Confirm button
            if (value == DropChoice.Cancel) button.IsCancel = true;
            button.Click += (_, _) => { choice.TrySetResult(value); window.Close(); };
            return button;
        }
        buttons.Children.Add(Choice(DropAddText, DropChoice.Add, accent: preferred != DropChoice.Replace));
        buttons.Children.Add(Choice(DropReplaceText, DropChoice.Replace, accent: preferred == DropChoice.Replace));
        if (newTab) buttons.Children.Add(Choice(DropNewTabText, DropChoice.NewTab));
        buttons.Children.Add(Choice(DropCancelText, DropChoice.Cancel));
        panel.Children.Add(buttons);
        window.Closed += (_, _) => choice.TrySetResult(DropChoice.Cancel);
        var titleBar = DialogChrome.TitleBar(window, () => window.Close());
        DockPanel.SetDock(titleBar, Dock.Top);
        window.Content = DialogChrome.Frame(window, new DockPanel { Children = { titleBar, panel } }, ShellStyles.Surface);
        return (window, choice.Task);
    }
}
