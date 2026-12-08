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
