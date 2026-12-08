using Avalonia.Platform.Storage;
using Vela.Application;
using Vela.Contracts;
using Vela.Desktop.Notifications;
namespace Vela.Desktop;

// "Export as one STL..." / "Export as STLs..." of the object and multi-selection menus. The export runs off the UI thread under
// the centred busy card (cancellable); the engine's boolean notice goes to the notification stack.
public sealed partial class MainWindow
{
    internal const string ExportingStlText = "Exporting STL...";
    internal Task? ModelFileOperation { get; private set; }

    /// <summary>Test hook (slicer-cli ui.answer_export): answers the next export dialog with this file or folder. One-shot.</summary>
    internal string? NextExportAnswer { get; set; }

    private async Task ExportStlFromMenuAsync(bool each)
    {
        if (busy || closing) return;
        string? target;
        try { target = await PickExportTargetAsync(each); }
        catch (ArgumentException ex) { await ShowError(ErrorCode.InvalidArgument, ex.Message, operation: SceneOperation.ExportStl); return; }
        if (target is null || closing) return;
        await RunExportStlAsync(target, each);
    }

    private async Task<string?> PickExportTargetAsync(bool each)
    {
        if (NextExportAnswer is { } answer) { NextExportAnswer = null; return answer; }
        if (each)
        {
            var folders = await PresentationStorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            { Title = LocalText.Get("Choose a directory"), AllowMultiple = false });
            return folders.Count == 0 ? null : folders[0].TryGetLocalPath() ?? throw new ArgumentException("A local folder is required.");
        }
        var (folder, name) = editor.SuggestedStlFile(LocalText.Get("Untitled"));
        IStorageFolder? start = null;
        if (folder is not null)
            try { start = await PresentationStorageProvider.TryGetFolderFromPathAsync(folder); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        var file = await PresentationStorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = LocalText.Get("Export STL file:"), DefaultExtension = "stl", SuggestedFileName = name, SuggestedStartLocation = start,
            ShowOverwritePrompt = true, FileTypeChoices = [new FilePickerFileType("STL") { Patterns = ["*.stl"] }],
        });
        if (file is null) return null;
        var path = file.TryGetLocalPath() ?? throw new ArgumentException("A local file is required.");
        // ".stl" is added when the name has another extension (as the original does on Windows).
        return string.Equals(Path.GetExtension(path), ".stl", StringComparison.OrdinalIgnoreCase) ? path : path + ".stl";
    }

    internal async Task<KernelResult> RunExportStlAsync(string target, bool each)
    {
        if (busy || closing) return new(ErrorCode.Busy);
        busy = true; UpdateAvailability();
        using var cancel = new CancellationTokenSource();
        var card = BeginBusyTask(LocalText.Get(ExportingStlText), Path.GetFileName(Path.TrimEndingDirectorySeparator(target)), cancel: () => cancel.Cancel(),
            showAfter: TimeSpan.FromMilliseconds(300));
        KernelResult<IReadOnlyList<string>> result;
        try { result = await editor.ExportStlAsync(target, each, cancel.Token); }
        catch (Exception ex) { result = new(ErrorCode.InternalError, null, ex.Message); }
        finally { EndBusyTask(card); busy = false; if (!closing) UpdateAvailability(); }
        if (closing) return new(result.ErrorCode, result.Message);
        if (result.IsSuccess)
        {
            foreach (var notice in result.Value ?? [])
                Notifications.Push(new Notification { Kind = NotificationKind.Custom, Level = NotificationLevel.Error, Text = LocalText.Get(notice), Key = "stl-export-boolean",
                    DurationSeconds = NotificationCenter.StandardDuration(NotificationLevel.Error) });
            LayoutNotificationStack();
            status.Text = target;
        }
        else if (result.ErrorCode != ErrorCode.Cancelled) await ShowError(result.ErrorCode, result.Message, operation: SceneOperation.ExportStl);
        return new(result.ErrorCode, result.Message);
    }
}
