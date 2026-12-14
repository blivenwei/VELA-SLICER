using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

// Local stretch: one object, a section between two planes on one of its own axes, lengthened or shortened by the engine. One undo step
// (model mode publishes the engine's owned 3MF, complete projects use restore points); the object keeps its ids and place and stays selected.
public sealed partial class EditorSession
{
    internal const string StretchedSourceName = "local-stretch.3mf";
    public const string LocalStretchTargetText = "Local stretch needs one whole object with a single instance.";

    public bool LocalStretchServed => Document.Snapshot() is var s && s.Geometry is not null
        && EngineServes(s.ProjectAuthority is null ? LocalStretchProtocol.Command : LocalStretchProtocol.ProjectCommand);

    /// <summary>One whole object with exactly one instance; null otherwise.</summary>
    public static (int Object, int Instance)? LocalStretchTarget(JsonElement? scene, SceneSelection selection)
    {
        ArgumentNullException.ThrowIfNull(selection);
        if (scene is not { ValueKind: JsonValueKind.Object } s || selection.Mode != SelectionMode.Instance || selection.Items.Length != 1
            || selection.Items[0].VolumeIndex >= 0) return null;
        var o = selection.Items[0].ObjectIndex;
        if (!s.TryGetProperty("objects", out var objects) || objects.ValueKind != JsonValueKind.Array || o < 0 || o >= objects.GetArrayLength()
            || !objects[o].TryGetProperty("instances", out var instances) || instances.ValueKind != JsonValueKind.Array || instances.GetArrayLength() != 1) return null;
        return (o, 0);
    }

    /// <summary>Stretches the selected object as <paramref name="request"/> says. One undo step.</summary>
    public async Task<KernelResult> LocalStretchAsync(LocalStretchRequest request, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested) return new(ErrorCode.Cancelled);
        var snapshot = Document.Snapshot();
        var scene = snapshot.Geometry?.Json;
        if (LocalStretchTarget(scene, Selection) is not { } target) return new(ErrorCode.InvalidArgument, LocalStretchTargetText);
        if (IsPlateObjectLocked(snapshot, target.Object)) return new(ErrorCode.InvalidArgument, PlateObjectsLocked);
        var d = request.Direction;
        if (!double.IsFinite(d.X) || !double.IsFinite(d.Y) || !double.IsFinite(d.Z) || Math.Abs(Math.Sqrt(d.X * d.X + d.Y * d.Y + d.Z * d.Z) - 1) > 1e-9
            || !double.IsFinite(request.From) || !double.IsFinite(request.To) || !double.IsFinite(request.Length))
            return new(ErrorCode.InvalidArgument, "Choose a direction, two planes and a finite new length.");
        var stretch = new { direction = new[] { d.X, d.Y, d.Z }, from = request.From, to = request.To, length = request.Length };
        var objectId = SceneSelection.ObjectIdOf(scene, target.Object);
        KernelResult result;
        if (snapshot.ProjectAuthority is null)
            result = await OwnedModelEditAsync(LocalStretchProtocol.Command, StretchedSourceName, "local stretch", new { @object = target.Object, stretch }, ct,
                edited: target.Object);
        else
        {
            result = await ChangeWithRestorePointsAsync((now, authority) =>
            {
                var objects = authority.Summary.GetProperty("objects");
                if (target.Object >= objects.GetArrayLength()) return (null, null, new(ErrorCode.InvalidArgument, "Stretch target outside model"));
                return (LocalStretchProtocol.ProjectCommand, new ProjectLocalStretchInput(SessionId, authority.AuthorityId, authority.NativeRevision,
                    now.Revision, checked(now.Revision + 1), objects[target.Object].GetProperty("id").GetUInt64(), JsonSerializer.SerializeToElement(stretch)), null);
            }, rebaseline: false, ct, reprojectGeometry: true);
        }
        if (result.IsSuccess) SelectConverted([objectId], null);
        return result;
    }
}
