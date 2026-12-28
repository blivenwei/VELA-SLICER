using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Vela.Application;
using Vela.Contracts;
using Vela.Desktop.Notifications;
namespace Vela.Desktop;

// "Replace with STL", "Reload from disk" (object and part menus) and "Reload All" (plate menu), with the original's dialogs and
// result boxes. The work runs off the UI thread under the centred busy card, cancellable, one at a time.
public sealed partial class MainWindow
{
    internal const string ReplaceFromText = "Replace from:";
    internal const string ReloadFromText = "Reload from:";

    /// <summary>Test hook (slicer-cli ui.answer_model_file): answers the next open-file dialogs in order (an empty string cancels)
    /// instead of showing them.</summary>
    internal Queue<string> NextModelFileAnswers { get; } = new();

    private async Task ReplaceWithStlFromMenuAsync()
    {
        if (busy || closing || !editor.CanReplaceWithStl) return;
        var path = await PickModelFileAsync("Select a new file", editor.ReplaceDefaultFileName);
        if (path is null || closing) return;
        await RunReloadAsync(ReplaceFromText, [path], ct => editor.ReplaceVolumeWithStlAsync(path, ct), SceneOperation.ReplaceWithStl);
    }

    private async Task ReloadFromMenuAsync(bool all)
    {
        if (busy || closing) return;
        var parts = all ? editor.ReloadAllCandidates() : editor.SelectedReloadable();
        if (parts.Count == 0) return;
        var sources = editor.ResolveReloadSources(parts);
        var picked = new Dictionary<string, string>(StringComparer.Ordinal);
        var replace = new Dictionary<string, string>(StringComparer.Ordinal);
        var missing = sources.Missing.ToList();
        while (missing.Count > 0)
        {
            // from the end of the list; the same file name (ignoring case) reloads from it and its folder is searched for the other missing
            // files; another name asks whether to replace with it.
            var search = missing[^1];
            var chosen = await PickModelFileAsync("Please select a file", Path.GetFileName(search));
            if (chosen is null || closing) return;
            missing.RemoveAt(missing.Count - 1);
            if (string.Equals(Path.GetFileName(search), Path.GetFileName(chosen), StringComparison.OrdinalIgnoreCase))
            {
                picked[search] = chosen;
                var folder = Path.GetDirectoryName(chosen);
                for (var k = missing.Count - 1; folder is not null && k >= 0; k--)
                {
                    var candidate = Path.Combine(folder, Path.GetFileName(missing[k]));
                    if (File.Exists(candidate)) { picked[missing[k]] = candidate; missing.RemoveAt(k); }
                }
            }
            else if (await AskYesNoAsync(LocalText.Get("Message"), LocalText.Get("Do you want to replace it") + " ?")) replace[search] = chosen;
            if (closing) return;
        }
        var plan = EditorSession.PlanReload(sources, picked, replace);
        if (plan.IsEmpty) return;
        var files = plan.Reload.Concat(plan.Replace).Select(p => p.File).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        await RunReloadAsync(plan.Replace.Count > 0 && plan.Reload.Count == 0 ? ReplaceFromText : ReloadFromText, files,
            ct => editor.ReloadVolumesAsync(plan, ct), SceneOperation.ReloadFromDisk);
    }

    /// <summary>The open-file dialog of replace / reload. Null: cancelled.</summary>
    private async Task<string?> PickModelFileAsync(string title, string? suggested)
    {
        if (NextModelFileAnswers.TryDequeue(out var answer)) return answer.Length == 0 ? null : answer;
        if (LocalInputPicker is { } picker) return await picker(ProjectOpenIntent.ImportGeometry);
        var selected = await PresentationStorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = LocalText.Get(title) + ":", AllowMultiple = false, SuggestedFileName = suggested,
            FileTypeFilter = ModelFileType,
        });
        return selected.Count == 0 ? null : selected[0].TryGetLocalPath() is { Length: > 0 } local ? local : null;
    }

    /// <summary>Runs one replace / reload with the busy card, refreshes the scene when a part changed and shows the result boxes.</summary>
    internal async Task<KernelResult<ReloadOutcome>> RunReloadAsync(string card, IReadOnlyList<string> files, Func<CancellationToken, Task<KernelResult<ReloadOutcome>>> work,
        SceneOperation operation)
    {
        if (busy || closing) return new(ErrorCode.Busy, null);
        if (!(await PrepareWorkspaceNavigationAsync()).IsSuccess || busy || closing) return new(ErrorCode.Busy, null);
        busy = true; UpdateAvailability();
        using var cancel = new CancellationTokenSource();
        var detail = string.Join(", ", files.Select(Path.GetFileName));
        var task = BeginBusyTask(LocalText.Get(card), detail, cancel: () => cancel.Cancel(), showAfter: TimeSpan.FromMilliseconds(300));
        KernelResult<ReloadOutcome> result = new(ErrorCode.InternalError, null);
        try
        {
            await SceneWorkAsync<KernelResult>(null, async () =>
            {
                result = await work(cancel.Token);
                return new(result.ErrorCode, result.Message);
            }, r => r.IsSuccess && result.Value?.Changed == true);
        }
        catch (Exception ex) { result = new(ErrorCode.InternalError, null, ex.Message); }
        finally { EndBusyTask(task); busy = false; }
        if (closing) return result;
        if (result.IsSuccess && result.Value is { } outcome)
        {
            if (outcome.Changed) ApplySceneChange(); else UpdateAvailability();
            foreach (var notice in outcome.Notices)
                Notifications.Push(new Notification { Kind = NotificationKind.Custom, Level = NotificationLevel.PrintInfo, Text = LocalText.Get(notice), Key = "reload-paint",
                    DurationSeconds = NotificationCenter.StandardDuration(NotificationLevel.PrintInfo) });
            LayoutNotificationStack();
            if (outcome.MultiVolume.Count > 0)
                await ShowMessageAsync(LocalText.Get("Error during replace"), LocalText.Get("Unable to replace with more than one volume"));
            if (outcome.Failed.Count > 0)
                await ShowMessageAsync(LocalText.Get("Error during reload"), LocalText.Get("Unable to reload:") + "\n" + string.Join("\n", outcome.Failed));
        }
        else
        {
            UpdateAvailability();
            if (result.ErrorCode != ErrorCode.Cancelled) await ShowError(result.ErrorCode, result.Message, operation: operation);
        }
        return result;
    }

    private async Task ShowMessageAsync(string title, string message)
    {
        var dialog = new Window { Title = title, Width = 460, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = ShellStyles.SourceFont, Name = "ModelFileMessage" };
        var content = new StackPanel { Margin = new Thickness(20), Spacing = 16 };
        content.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Name = "ModelFileMessageText" });
        var buttons = ShellStyles.DialogButtonRow(8);
        var ok = TextButton("OK", () => { dialog.Close(); return Task.CompletedTask; }); ok.IsDefault = true; ok.Name = "ModelFileMessageOk";
        buttons.Children.Add(ok);
        content.Children.Add(buttons); dialog.Content = content;
        await ShowWorkspaceDialogAsync(dialog);
    }

    /// <summary>A question with Yes and No. <paramref name="name"/> names the dialog and, with "Yes" / "No" appended, its buttons
    /// (what a command's <c>--answer</c> names). <paramref name="defaultNo"/>: Enter answers No (Yes otherwise); Escape is always No.
    /// The No button then also has the focus when the dialog opens, as a message box focuses its default button: Enter and Space
    /// go to the focused button first, so the default alone would not hold if another button took the focus.</summary>
    private async Task<bool> AskYesNoAsync(string title, string message, string name = "ModelFileQuestion", bool defaultNo = false)
    {
        var yes = false;
        var dialog = new Window { Title = title, Width = 420, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = ShellStyles.SourceFont, Name = name };
        var content = new StackPanel { Margin = new Thickness(20), Spacing = 16 };
        content.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Left });
        var buttons = ShellStyles.DialogButtonRow(8);
        var ok = TextButton("Yes", () => { yes = true; dialog.Close(); return Task.CompletedTask; }); ok.IsDefault = !defaultNo; ok.Name = name + "Yes";
        var no = TextButton("No", () => { dialog.Close(); return Task.CompletedTask; }); no.IsCancel = true; no.IsDefault = defaultNo; no.Name = name + "No";
        buttons.Children.Add(ok);
        buttons.Children.Add(no);
        content.Children.Add(buttons); dialog.Content = content;
        if (defaultNo) dialog.Opened += (_, _) => no.Focus();
        await ShowWorkspaceDialogAsync(dialog);
        return yes;
    }
}
