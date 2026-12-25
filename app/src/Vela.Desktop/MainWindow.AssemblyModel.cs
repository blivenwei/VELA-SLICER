using Vela.Application;
using Vela.Contracts;

namespace Vela.Desktop;

// The assembly view on the engine's independent assembly model. Colour painting in the view paints the source prepare part (the
// engine's paint command names prepare parts): the strokes, their overlays and the brush map between the assembly part under the
// cursor and its source; the view first writes its colours back ("leave"), and after every painting step "enter" gives the assembly
// part the prepare part's painting again. Known difference: the step is in the prepare history (Bambu's in the assembly stack).
public sealed partial class MainWindow
{
    private (int Object, int Instance)? assemblyPaintInstance;

    private AssemblyModelScene? ShownAssemblyModel => AssemblyModelShown ? editor.AssemblyModel : null;

    /// <summary>The prepare object the assembly view's selection paints: the one source object of the selected assembly instance or
    /// parts; null when they come from several.</summary>
    private int? AssemblyPaintObject(SceneSelection selection)
    {
        if (ShownAssemblyModel is not { } model || selection.IsEmpty) return null;
        var sources = model.Parts.Where(p => p.Type == 0 && p.SourceObject >= 0 && selection.Items.Any(x => x.ObjectIndex == p.Object && (x.VolumeIndex < 0 || x.VolumeIndex == p.Volume)))
            .Select(p => p.SourceObject).Distinct().ToArray();
        return sources.Length == 1 && selection.Items.Select(x => x.ObjectIndex).Distinct().Count() == 1 ? sources[0] : null;
    }

    /// <summary>Whether the assembly view's surface pick at (object, instance, volume) belongs to the painted prepare object.</summary>
    private bool AssemblyPaintPickable(int o, int volume, int? paintObject) =>
        ShownAssemblyModel?.Part(o, volume) is { } part && part.SourceObject >= 0 && part.SourceObject == paintObject;

    /// <summary>A hit on an assembly part as a hit on its source prepare part (same mesh, so the part-local point and camera hold).</summary>
    private PaintHit AssemblyPaintHit(PaintHit hit)
    {
        if (ShownAssemblyModel?.Part(hit.ObjectIndex, hit.VolumeIndex) is not { SourceObject: >= 0 } part) return hit;
        assemblyPaintInstance = (hit.ObjectIndex, hit.InstanceIndex);
        return hit with { ObjectIndex = part.SourceObject, VolumeIndex = part.SourceVolume, InstanceIndex = 0 };
    }

    /// <summary>The meshes a stroke's world-space tools (section plane, height range) read: in the assembly model, the parts of the
    /// assembly instance under the brush, named by their source prepare parts.</summary>
    private IReadOnlyList<RenderMesh> AssemblyPaintMeshes()
    {
        if (ShownAssemblyModel is not { } model) return assemblyViewMeshes;
        var at = assemblyPaintInstance;
        return assemblyViewMeshes.Where(m => at is not { } a || m.ObjectIndex == a.Object && m.InstanceIndex == a.Instance)
            .Select(m => model.Part(m.ObjectIndex, m.VolumeIndex) is { SourceObject: >= 0 } p
                ? m with { ObjectIndex = p.SourceObject, VolumeIndex = p.SourceVolume, InstanceIndex = 0 } : null)
            .OfType<RenderMesh>().ToArray();
    }

    /// <summary>The prepare parts' paint overlays on the assembly parts made from them.</summary>
    private IReadOnlyList<PaintOverlay> ViewPaintOverlays(IReadOnlyList<PaintOverlay> overlays)
    {
        if (ShownAssemblyModel is not { } model) return overlays;
        return model.Parts.Where(p => p.SourceObject >= 0)
            .SelectMany(p => overlays.Where(x => x.ObjectIndex == p.SourceObject && x.VolumeIndex == p.SourceVolume).Select(x => x with { ObjectIndex = p.Object, VolumeIndex = p.Volume }))
            .ToArray();
    }

    /// <summary>Colour painting opens in the assembly view: its colours go to the prepare model first, so the painting steps and the
    /// "enter" after each of them start from the same parts.</summary>
    private void PreparePaintInAssemblyModel()
    {
        if (!AssemblyModelShown) return;
        var previous = AssemblyViewOperation ?? Task.CompletedTask;
        AssemblyViewOperation = Then(previous, () => AssemblyModelStepAsync(ct => Untyped(editor.LeaveAssemblyModelAsync(ct))));
    }

    /// <summary>After a painting step made in the view: the assembly part takes the prepare part's painting.</summary>
    private void SyncAssemblyModelAfterPaint()
    {
        if (!AssemblyModelShown) return;
        var previous = AssemblyViewOperation ?? Task.CompletedTask;
        AssemblyViewOperation = Then(previous, () => AssemblyModelStepAsync(ct => editor.SyncAssemblyModelAfterDocumentStepAsync(historyRan: false, ct)));
    }

    private async Task Then(Task previous, Func<Task<KernelResult>> next)
    {
        try { await previous; } catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException) { }
        if (closing || !AssemblyModelShown) return;
        var result = await next();
        if (!result.IsSuccess && !closing) status.Text = OperationFailureText.Line(SceneOperation.AssemblyView, result.ErrorCode, result.Message);
    }

    /// <summary>Number keys in the assembly view (change_extruder_for_assemble_selection): the assembly parts' filament, one step on
    /// the view's undo order.</summary>
    private async Task SetAssemblyModelFilamentAsync(SceneSelection selection, int filament)
    {
        var result = await AssemblyModelStepAsync(ct => editor.SetAssemblyModelExtruderAsync(selection, filament, ct));
        if (closing) return;
        if (result.IsSuccess) { assemblyViewUndo.Add(true); assemblyViewRedo.Clear(); status.Text = ""; }
        else status.Text = OperationFailureText.Line(SceneOperation.AssemblyView, result.ErrorCode, result.Message);
        UpdateAvailability();
    }

    /// <summary>Sets the project's explosion plan (stored form), or removes it with null: one step on the view's undo order
    /// (slicer-cli ui assembly_view --explosion_plan / --clear_explosion_plan).</summary>
    internal async Task<KernelResult> SetAssemblyExplosionPlanAsync(System.Text.Json.Nodes.JsonObject? plan)
    {
        if (!AssemblyModelShown) return new(ErrorCode.InvalidArgument, "The assembly view does not show the assembly model.");
        var result = await AssemblyModelStepAsync(ct => editor.SetAssemblyExplosionPlanAsync(plan, ct));
        if (closing) return result;
        if (result.IsSuccess) { assemblyViewUndo.Add(true); assemblyViewRedo.Clear(); status.Text = ""; }
        else status.Text = OperationFailureText.Line(SceneOperation.AssemblyView, result.ErrorCode, result.Message);
        UpdateAvailability();
        return result;
    }

    /// <summary>Saving from the assembly view writes its colours back first.</summary>
    private async Task<KernelResult> LeaveAssemblyModelBeforeSaveAsync(CancellationToken ct)
    {
        if (!AssemblyModelShown) return new(ErrorCode.Success);
        var left = await editor.LeaveAssemblyModelAsync(ct);
        assemblyViewSeenSlice = editor.Document.Snapshot().SliceRevision;
        return new(left.ErrorCode, left.Message);
    }

    /// <summary>Waits for the view switch and the assembly model's operations (slicer-cli ui assembly_view).</summary>
    internal async Task SettleAssemblyView()
    {
        for (var k = 0; k < 20; k++)
        {
            if (AssemblyViewOperation is { IsCompleted: false } view) { await view; continue; }
            if (ModelEditOperation is { IsCompleted: false } edit) { await edit; continue; }
            if (FilamentKeyOperation is { IsCompleted: false } keys) { await keys; continue; }
            if (PaintOperation is { IsCompleted: false } paint) { await paint; continue; }
            break;
        }
        await Cli.ContextMenuCommands.Settle();
    }

    internal string CliStatusText => status.Text ?? "";
}
