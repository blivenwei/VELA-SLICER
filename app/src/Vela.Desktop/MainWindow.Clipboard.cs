using Avalonia.Controls;
using Avalonia.Input;
using Vela.Contracts;

namespace Vela.Desktop;

public sealed partial class MainWindow
{
    /// <summary>The application's one clipboard, shared by every project tab.</summary>
    internal static readonly Vela.Application.AppClipboard SharedClipboard = new();

    // Clipboard shortcuts: paste on the current plate. Ctrl+K clones the selection; nothing selected, nothing happens.
    private bool TryHandleClipboardKey(KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.Control || e.Key is not (Key.C or Key.V or Key.K) || IsPreviewMode || PaintModeActive || AssemblyModelShown
            || e.Source is TextBox || DialogOwner.FocusManager?.GetFocusedElement() is TextBox) return false;
        e.Handled = true;
        if (e.Key == Key.K)
        {
            if (!editor.Selection.IsEmpty && CloneAvailable) ModelEditOperation = CloneSelectionAsync();
            return true;
        }
        // Nothing selected, nothing to copy: an empty scene takes the keys too, and Ctrl+C there must not report a failed copy.
        if (e.Key == Key.C && editor.Selection.IsEmpty) return true;
        if (ClipboardAvailable) PreparePlateOperation = RunClipboardAsync(e.Key == Key.V);
        return true;
    }

    /// <summary>Copy / paste can run: a scene is shown, nothing else is running, and the engine serves the paste of this kind of
    /// document (model: append-model; complete project: project-append, copied through project-save). Parts paste through volume-edit /
    /// project-volume-edit, checked when pasting. Unlike the other plate edits, complete projects take part.</summary>
    internal bool ClipboardAvailable => !closing && !busy && !IsPreviewMode && !PaintModeActive && !CutToolActive
        && editor.Document.Snapshot() is var snapshot
        && (snapshot.Geometry is not null || snapshot.ProjectAuthority is null)
        && (snapshot.ProjectAuthority is null ? EngineReason("append-model") is null
            : EngineReason(ProjectWorkflowProtocol.AppendCommand) is null && EngineReason(ProjectSaveProtocol.ProjectSave) is null);

    private async Task RunClipboardAsync(bool paste)
    {
        busy = true; UpdateAvailability();
        KernelResult result;
        // Copy takes the objects as the engine has them: the moves shown go first (paste does it in SceneWorkAsync).
        // A paste can be cancelled from its card: the filament check, the colour mapping and the paste itself.
        using var cancel = new CancellationTokenSource();
        try { result = paste ? await SceneWorkAsync(PastingText, () => editor.PasteSelectionAsync(cancel.Token), r => r.IsSuccess, cancel.Cancel) : await FlushThen(() => editor.CopySelectionAsync()); }
        catch (Exception ex) { result = new(ErrorCode.InternalError, ex.Message); }
        finally { busy = false; }
        if (closing) return;
        if (result.IsSuccess)
        {
            if (paste) ApplySceneChange(); else UpdateAvailability();
            var parts = editor.LastClipboardOperationParts;   // the entry this tab used (the clipboard is shared)
            status.Text = LocalText.Get(paste ? parts ? "Parts pasted." : "Objects pasted on the current plate." : parts ? "Selected parts copied." : "Selected objects copied.");
        }
        else if (paste)
        {
            UpdateAvailability();
            Vela.Application.Diagnostics.AppLog.Warning("model-edit", "paste failed: " + result.ErrorCode + (string.IsNullOrWhiteSpace(result.Message) ? "" : ": " + result.Message));
            status.Text = OperationFailureText.Line(SceneOperation.Paste, result.ErrorCode, result.Message);
        }
        else { UpdateAvailability(); ReportEditFailure("copy", result.ErrorCode, result.Message); }
    }
}
