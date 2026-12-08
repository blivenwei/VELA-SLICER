using System.Text.Json;
using Vela.Contracts;

namespace Vela.Application;

public sealed partial class EditorSession
{
    /// <summary>Reflects the selection about its world-space bounds centre; axis 0/1/2 = X/Y/Z. Applies a relative -1 axis scale and the same
    /// bed-drop rule as rotation (as Lix Selection::mirror). Shared part edits affect all instances.</summary>
    public Task<KernelResult> MirrorSelectionAsync(int axis, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested) return Task.FromResult(new KernelResult(ErrorCode.Cancelled));
        if (axis is < 0 or > 2) return Task.FromResult(new KernelResult(ErrorCode.InvalidArgument, "Mirror axis must be X, Y or Z."));
        var snapshot = Document.Snapshot();
        if (snapshot.ProjectAuthority is not null) return MirrorProjectAsync(axis, ct);
        var selected = Selection;
        if (snapshot.Geometry is null || selected.IsEmpty)
            return Task.FromResult(new KernelResult(ErrorCode.InvalidArgument, "Please select at least one object."));
        try
        {
            var pose = SelectionPose.Of(snapshot.Geometry.Json, snapshot.Geometry.Meshes, selected);
            if (pose is null) return Task.FromResult(new KernelResult(ErrorCode.InvalidArgument, "Please select at least one object."));
            var edits = ModelTransforms.Scale(snapshot.Geometry.Json, selected, pose.Center,
                axis == 0 ? -1 : 1, axis == 1 ? -1 : 1, axis == 2 ? -1 : 1);
            // The normal edit path owns lock validation, native resync, paint/filament preservation, selection, history and per-plate invalidation.
            return SetTransformsAsync(edits, TransformDrop.Rotate, ct);
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or InvalidOperationException or KeyNotFoundException or IndexOutOfRangeException)
        { return Task.FromResult(new KernelResult(ErrorCode.ProtocolMismatch, ex.Message)); }
    }
}
