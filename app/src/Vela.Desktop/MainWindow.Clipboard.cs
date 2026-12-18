using Avalonia.Controls;
using Avalonia.Input;
using Vela.Contracts;

namespace Vela.Desktop;

public sealed partial class MainWindow
{
    /// <summary>The application's one clipboard, shared by every project tab.</summary>
    internal static readonly Vela.Application.AppClipboard SharedClipboard = new();
    internal const string CopyingText = "Copying…";
    /// <summary>Test seam: the copy instead of <see cref="Vela.Application.EditorSession.CopySelectionAsync"/>.</summary>
    internal Func<CancellationToken, Task<KernelResult>>? ClipboardCopier { get; set; }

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
        if (e.Key == Key.C) CopySelection(); else PasteClipboard();
        return true;
    }

    /// <summary>Copy the selection, as Ctrl+C and File > Copy (2.4.1 MainFrame.cpp 2738-2749: both call copy_selection_to_clipboard).
    /// Nothing selected, nothing to copy: an empty scene takes the key too, and Ctrl+C there must not report a failed copy.</summary>
    internal void CopySelection()
    {
        if (CopyAvailable) PreparePlateOperation = RunClipboardAsync(paste: false);
    }

    /// <summary>Paste the clipboard, as Ctrl+V and File > Paste (2.4.1 MainFrame.cpp 2750-2761: both call paste_from_clipboard).</summary>
    internal void PasteClipboard()
    {
        if (ClipboardAvailable && !AssemblyModelShown) PreparePlateOperation = RunClipboardAsync(paste: true);
    }

    /// <summary>File > Copy is enabled: as can_copy_to_clipboard, something is selected. Off in the assembly model like the keys (its
    /// selection is not the prepare scene's).</summary>
    internal bool CopyAvailable => ClipboardAvailable && !AssemblyModelShown && !editor.Selection.IsEmpty;
    /// <summary>File > Paste is enabled: as can_paste_from_clipboard, the clipboard holds something (what it may go into is checked when
    /// pasting and reported then). Off in the assembly model like the keys.</summary>
    internal bool PasteAvailable => ClipboardAvailable && !AssemblyModelShown && editor.CanPaste;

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
        // A paste can be cancelled from its card: the filament check, the colour mapping and the paste itself. A copy writes a snapshot of
        // the scene, which takes seconds on a large model (owner 12-17: "copy and paste do nothing"): it shows the scene task card too (after
        // the usual SceneTaskCardDelay, so a quick copy does not flicker) and can be cancelled from it (the clipboard then keeps what it held).
        using var cancel = new CancellationTokenSource();
        if (!paste) BeginPlateProgress(CopyingText, indeterminate: true, cancel.Cancel);
        try { result = paste ? await SceneWorkAsync(PastingText, () => editor.PasteSelectionAsync(cancel.Token), r => r.IsSuccess, cancel.Cancel) : await FlushThen(() => (ClipboardCopier ?? (t => editor.CopySelectionAsync(t)))(cancel.Token)); }
        catch (Exception ex) { result = new(ErrorCode.InternalError, ex.Message); }
        finally { if (!paste) EndPlateProgress(); busy = false; }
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
        else if (result.ErrorCode == ErrorCode.Cancelled) { UpdateAvailability(); status.Text = LocalText.Get("Canceled"); }
        else { UpdateAvailability(); ReportEditFailure("copy", result.ErrorCode, result.Message); }
    }
}
