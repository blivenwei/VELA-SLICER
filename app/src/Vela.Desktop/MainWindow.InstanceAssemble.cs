using Vela.Application;
using Vela.Contracts;
using Vela.Desktop.ContextMenus;

namespace Vela.Desktop;

// "Set as an individual object" / "Set as individual objects" of the instance menu and "Assemble" of the multi-selection menu. Each
// runs on the centred busy card (cancellable until the engine commits), one operation at a time, one undo step.
public sealed partial class MainWindow
{
    internal Func<CancellationToken, Task<KernelResult>>? InstanceSplitter { get; set; }
    internal Func<string, CancellationToken, Task<KernelResult>>? Assembler { get; set; }

    /// <summary>The instance row and Assemble of this popup; both need the engine to serve the command.</summary>
    private ContextMenuFacts InstanceAssembleFacts(ContextMenuFacts facts)
    {
        var scene = editor.Document.Snapshot().Geometry?.Json;
        var selection = editor.Selection;
        var free = !busy && !closing && !editor.IsSlicing;
        return facts with
        {
            InstanceSplitWhole = EditorSession.InstanceSplitWhole(scene, selection),
            CanSetInstanceToObject = free && editor.InstanceSplitServed && EditorSession.InstanceSplitTarget(scene, selection) is not null,
            CanMergeToMultipart = editor.AssembleServed && EditorSession.CanAssemble(scene, selection, o => editor.DecalScene.Object(o) is not null),
            CanAssemble = free,
        };
    }

    internal async Task SplitInstancesFromMenuAsync()
    {
        if (busy || closing) return;
        await RunVolumeEditAsync(ct => (InstanceSplitter ?? editor.SplitInstancesAsync)(ct), SceneOperation.InstanceSplit);
    }

    /// <summary>Assemble on the current selection; the new object is named the translated "Assembly". One undo step on the busy card.</summary>
    internal async Task AssembleFromMenuAsync()
    {
        if (busy || closing) return;
        var name = LocalText.Get("Assembly");
        await RunVolumeEditAsync(ct => (Assembler ?? editor.AssembleAsync)(name, ct), SceneOperation.Assemble);
    }
}

// The command line's Assemble and Delete (D-AUT-006): the same engine calls as the multi-selection menu's "Assemble" and the Delete
// key, on the same busy card, one undo step each; a failure is returned to the caller instead of a dialog.
public sealed partial class MainWindow
{
    /// <summary>Whether Assemble applies to the current selection now (the menu's own test).</summary>
    internal bool CliCanAssemble => !busy && !closing && !editor.IsSlicing && editor.AssembleServed
        && EditorSession.CanAssemble(editor.Document.Snapshot().Geometry?.Json, editor.Selection, o => editor.DecalScene.Object(o) is not null);

    internal Task<KernelResult> CliAssembleAsync(string? name) =>
        CliSceneEditAsync(ct => (Assembler ?? editor.AssembleAsync)(string.IsNullOrWhiteSpace(name) ? LocalText.Get("Assembly") : name!, ct), true);

    internal bool CliCanDelete => !busy && !closing && !DeleteBlockedByTool && editor.CanDeleteSelection;

    internal Task<KernelResult> CliDeleteSelectionAsync() =>
        CliSceneEditAsync(_ => (SelectionDeleter ?? (() => editor.DeleteSelectionAsync()))(), false);

    private async Task<KernelResult> CliSceneEditAsync(Func<CancellationToken, Task<KernelResult>> edit, bool cancellable)
    {
        if (busy || closing) return new(ErrorCode.Busy, "The project is busy.");
        var navigation = await PrepareWorkspaceNavigationAsync();
        if (!navigation.IsSuccess) return navigation;
        if (busy || closing) return new(ErrorCode.Busy, "The project is busy.");
        using var cancel = new CancellationTokenSource();
        busy = true; UpdateAvailability();
        KernelResult result;
        try
        {
            result = cancellable ? await SceneWorkAsync(ApplyingEditText, () => edit(cancel.Token), r => r.IsSuccess, cancel.Cancel)
                : await SceneWorkAsync(DeletingText, () => edit(CancellationToken.None));
        }
        catch (Exception ex) { result = new(ErrorCode.InternalError, ex.Message); }
        finally { busy = false; }
        if (closing) return new(ErrorCode.Cancelled, "closing");
        if (result.IsSuccess) { ApplySceneChange(); status.Text = ""; }
        else UpdateAvailability();
        return result;
    }
}
