using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;
public sealed partial class EditorSession
{
    public const string OrientCompleteInstances = "Auto-orient requires complete instances; select an object instead of a part.";
    public const string OrientNoTargets = "No printable objects on unlocked plates to auto-orient.";
    public event Action<double>? OrientProgress;
    public string? OrientUnavailableReason()
    {
        var scene = Document.Snapshot();
        var targets = OrientTargets(scene, Selection);
        return targets is null ? OrientCompleteInstances : CheckOrientTargets(scene, targets);
    }
    private IReadOnlyList<(int Object, int Instance)>? OrientTargets(SceneSnapshot scene, SceneSelection selection)
    {
        if (scene.Geometry is null) return [];
        if (!selection.IsEmpty)
        {
            if (selection.Mode != SelectionMode.Instance || selection.Items.Any(x => x.VolumeIndex >= 0)) return null;
            return ModelTransforms.SelectedInstances(scene.Geometry.Json, selection);
        }
        // No selection means every printable instance on unlocked plates.
        return ReadPlates(scene).Where(p => !p.Locked).SelectMany(p => p.Members)
            .Select(m => (Object: m.ObjectIndex, Instance: m.InstanceIndex)).Distinct().ToArray();
    }
    private string? CheckOrientTargets(SceneSnapshot scene, IReadOnlyList<(int Object, int Instance)> targets)
    {
        if (scene.Geometry is null || targets.Count == 0) return OrientNoTargets;
        if (targets.Count > OrientToolsProtocol.MaximumInstances) return "Auto-orient supports at most 4096 instances per operation.";
        var objects = scene.Geometry.Json.GetProperty("objects");
        var members = ReadPlates(scene).SelectMany(p => p.Members.Select(m => (m.ObjectIndex, m.InstanceIndex, p.Locked))).ToArray();
        var printable = false;
        foreach (var target in targets)
        {
            if (target.Object < 0 || target.Object >= objects.GetArrayLength()) return "Unknown orient instance.";
            var instances = objects[target.Object].GetProperty("instances");
            if (target.Instance < 0 || target.Instance >= instances.GetArrayLength()) return "Unknown orient instance.";
            var matches = members.Where(m => m.ObjectIndex == target.Object && m.InstanceIndex == target.Instance).ToArray();
            if (matches.Length != 1) return "Objects outside verified plates cannot be auto-oriented.";
            if (matches[0].Locked) return PlateObjectsLocked;
            var instance = instances[target.Instance];
            if (!instance.TryGetProperty("printable", out var value) || value.ValueKind != JsonValueKind.False) printable = true;
        }
        return printable ? null : OrientNoTargets;
    }
    public async Task<KernelResult> OrientSelectionOrAllAsync(CancellationToken ct = default)
    {
        var start = Document.Snapshot();
        return OrientTargets(start, Selection) is { } targets ? await OrientTargetsAsync(start, targets, ct) : new(ErrorCode.InvalidArgument, OrientCompleteInstances);
    }

    private async Task<KernelResult> OrientTargetsAsync(SceneSnapshot start, IReadOnlyList<(int Object, int Instance)> targets, CancellationToken ct)
    {
        var reason = CheckOrientTargets(start, targets);
        if (reason is not null) return new(ErrorCode.InvalidArgument, reason);
        double last = -1;
        var gate = new object();
        void Progress(WorkerResponse frame)
        {
            if (frame.Message != "orient" || frame.Data is not { ValueKind: JsonValueKind.Object } data
                || !data.TryGetProperty("percent", out var field) || !field.TryGetDouble(out var percent) || !double.IsFinite(percent)) return;
            lock (gate) { percent = Math.Clamp(percent, 0, 99); if (percent <= last) return; last = percent; OrientProgress?.Invoke(percent); }
        }
        worker.Progress += Progress;
        try
        {
            OrientProgress?.Invoke(0);
            KernelResult result;
            if (start.ProjectAuthority is null)
            {
                var edited = await PlateOpAsync(PlateOp.Orient, -1, expectedRevision: start.Revision, ct: ct, instances: targets);
                result = new(edited.ErrorCode, edited.Message);
            }
            else result = await ChangeWithRestorePointsAsync((scene, authority) =>
            {
                if (scene.Revision != start.Revision) return (null, null, new(ErrorCode.Cancelled, "Scene changed before auto-orient."));
                var refused = CheckOrientTargets(scene, targets);
                if (refused is not null) return (null, null, new(ErrorCode.InvalidArgument, refused));
                var objects = authority.Summary.GetProperty("objects");
                var payload = JsonSerializer.SerializeToElement(new { instances = targets.Select(t => new {
                    objectId = objects[t.Object].GetProperty("id").GetUInt64(), instanceId = objects[t.Object].GetProperty("instances")[t.Instance].GetProperty("id").GetUInt64() }) });
                return (OrientToolsProtocol.ProjectCommand, new ProjectOrientInput(SessionId, authority.AuthorityId, authority.NativeRevision,
                    scene.Revision, checked(scene.Revision + 1), payload), null);
            }, rebaseline: false, ct, reprojectGeometry: true);
            if (result.IsSuccess) OrientProgress?.Invoke(100);
            return result;
        }
        finally { worker.Progress -= Progress; }
    }
}
