using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

public sealed partial class EditorSession
{
    // Preview never writes authority. A cancelled stroke needs no rollback and no revision change.
    private async Task<WorkerResponse> PreviewProjectPaintAsync(SceneSnapshot snapshot, ProjectReadAuthority authority,
        PaintMap paint, Dictionary<string, object> stroke, CancellationToken ct)
    {
        var path = PaintTempPath(".json");
        try
        {
            await using (var stream = File.Create(path)) paint.Write(stream);
            return await worker.RequestAsync(PaintAnnotationProtocol.Preview,
                new ProjectAnnotationInput(SessionId, authority.AuthorityId, authority.NativeRevision, snapshot.Revision,
                    snapshot.Revision, path, JsonSerializer.SerializeToElement(stroke)), ct);
        }
        finally { TryDelete(path); }
    }

    private Task<KernelResult> CommitProjectPaintStrokeAsync(CancellationToken ct)
    {
        var revision = strokeRevision; var paint = strokePaint; strokeRevision = -1; strokePaint = null;
        return paint is null ? Task.FromResult(new KernelResult(ErrorCode.Cancelled, "No active paint stroke."))
            : CommitProjectAnnotationsAsync(revision, paint, ct);
    }
    private async Task<KernelResult> ClearProjectPaintAsync(int? objectIndex, PaintTarget target, CancellationToken ct)
    {
        await TowersPlaced;
        var scene = Document.Snapshot(); var paint = scene.Paint ?? PaintMap.Empty;
        if (paint.Volumes.Any(v => v.Target == target && (objectIndex is null || v.ObjectIndex == objectIndex) && IsPlateObjectLocked(scene, v.ObjectIndex)))
            return new(ErrorCode.InvalidArgument, PlateObjectsLocked);
        return await CommitProjectAnnotationsAsync(scene.Revision, paint.Clear(target, objectIndex), ct);
    }
    private async Task<KernelResult> CommitProjectAnnotationsAsync(long revision, PaintMap paint, CancellationToken ct)
    {
        var path = PaintTempPath(".json");
        try
        {
            await using (var stream = File.Create(path)) paint.Write(stream);
            return await ChangeWithRestorePointsAsync((scene, authority) =>
            {
                if (scene.Revision != revision) return (null, null, new(ErrorCode.Cancelled, "Scene changed during the stroke."));
                if (ReferenceEquals(scene.Paint, paint) || scene.Paint is null && paint.IsEmpty) return (null, null, new(ErrorCode.Success));
                return (PaintAnnotationProtocol.Commit, new ProjectAnnotationInput(SessionId, authority.AuthorityId, authority.NativeRevision,
                    scene.Revision, checked(scene.Revision + 1), path, null), null);
            }, rebaseline: false, ct, reprojectGeometry: true);
        }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(ErrorCode.IoError, ex.Message); }
        finally { TryDelete(path); }
    }
}
