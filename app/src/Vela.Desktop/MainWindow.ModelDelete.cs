using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using Vela.Application;
using Vela.Contracts;

namespace Vela.Desktop;

// Delete the selected objects / instances / parts with the keyboard: Delete and Backspace, in the 3D view and the object list
// (known difference: the original takes Backspace in the 3D view only on macOS). The keys do nothing while a text box has the
// keyboard, in Preview, or while a tool that holds the object is open; the move / rotate / scale handles stay usable. There is
// no delete button on the top toolbar.
public sealed partial class MainWindow
{
    internal const string DeletingText = "Deleting…";

    internal Func<Task<KernelResult>>? SelectionDeleter { get; set; }

    private bool DeleteBlockedByTool => PaintModeActive || decalOpen || DecalOpening || textOpen || CutToolActive || SurfaceToolActive || AssemblyToolActive
        || layerHeightPanel?.IsVisible == true || geometryFlyout is not null;

    private bool TryHandleDeleteKey(KeyEventArgs e)
    {
        if (e.Key is not (Key.Delete or Key.Back) || e.KeyModifiers != KeyModifiers.None) return false;
        if (IsPreviewMode || closing || TextInputHasKeyboard(e) || DeleteBlockedByTool) return false;
        if (busy) { e.Handled = true; return true; }   // one scene operation at a time; a held key does not queue
        // A selected "Layers" / range row deletes ranges, not the object.
        if (TryDeleteLayerRows()) { e.Handled = true; return true; }
        if (!editor.CanDeleteSelection) return false;
        e.Handled = true;
        ModelEditOperation = DeleteSelectionAsync();
        return true;
    }

    private bool TextInputHasKeyboard(KeyEventArgs e)
    {
        static bool InText(object? element) => element is TextBox || element is Visual v && v.FindAncestorOfType<TextBox>() is not null;
        return InText(e.Source) || InText(DialogOwner.FocusManager?.GetFocusedElement());
    }

    private async Task DeleteSelectionAsync()
    {
        if (busy || closing || !editor.CanDeleteSelection || !(await PrepareWorkspaceNavigationAsync()).IsSuccess) return;
        if (busy || closing || DeleteBlockedByTool || !editor.CanDeleteSelection) return;
        busy = true; UpdateAvailability();
        KernelResult result;
        try { result = await SceneWorkAsync(DeletingText, () => (SelectionDeleter ?? (() => editor.DeleteSelectionAsync()))()); }
        catch (Exception ex) { result = new(ErrorCode.InternalError, ex.Message); }
        finally { busy = false; }
        if (closing) return;
        if (result.IsSuccess) ApplySceneChange();
        else { UpdateAvailability(); await ShowError(result.ErrorCode, result.Message, operation: SceneOperation.Delete); }
    }
}
