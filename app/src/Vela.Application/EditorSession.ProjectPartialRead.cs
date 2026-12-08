using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

// The partial read-back of a complete-project edit: only what the edit changed is read again; the rest stays the previous read's
// own objects, so the viewport, picker and paint overlay caches recognise it.
public sealed partial class EditorSession
{
    /// <summary>What the last complete-project geometry read-back read (null before the first edit); describes the edit just published.</summary>
    internal ProjectReadDelta? LastProjectReadDelta { get; private set; }

    internal bool PartialReadbackDisabled { get; set; }

    private async Task<PreparedReadAuthority?> PartialReadAuthorityAsync(ProjectReadAuthority next, SceneSnapshot previous, CancellationToken ct)
    {
        if (PartialReadbackDisabled || previous.ProjectAuthority is not { } old || previous.Geometry is null || old.AuthorityId != next.AuthorityId) return null;
        var configsBefore = old.Plates.ToDictionary(p => p.EntityId, p => p.ConfigurationJson);
        var configsAfter = next.Plates.ToDictionary(p => p.EntityId, p => p.ConfigurationJson);
        if (ProjectReadPlan.Plan(old.Summary, next.Summary, configsBefore, configsAfter) is not { } plan) return null;
        var summary = next.Summary;
        var membersOf = summary.GetProperty("plates").EnumerateArray().ToDictionary(p => p.GetProperty("id").GetUInt64(), p => p.GetProperty("members").GetArrayLength());
        var oldViews = old.Plates.ToDictionary(p => p.EntityId);
        if (next.Plates.Any(p => membersOf.GetValueOrDefault(p.EntityId) > 0 && (!oldViews.TryGetValue(p.EntityId, out var was) || was.Geometry is null))) return null;

        var oldIds = SummaryIds(old.Summary);
        var oldMeshData = new Dictionary<(ulong, ulong), MeshData>();
        var oldRender = new Dictionary<(ulong, ulong, ulong), RenderMesh>();
        foreach (var view in old.Plates)
            foreach (var mesh in view.Geometry?.Meshes ?? [])
                if (oldIds.Id(mesh.ObjectIndex, mesh.VolumeIndex, mesh.InstanceIndex) is { } id)
                {
                    oldMeshData.TryAdd((id.Object, id.Volume), mesh.Mesh);
                    oldRender.TryAdd(id, mesh);
                }
        MeshData? Reuse(ulong objectId, ulong volumeId) =>
            plan.MeshKeysBefore.TryGetValue((objectId, volumeId), out var was) && plan.MeshKeysAfter.TryGetValue((objectId, volumeId), out var now) && was == now
            && oldMeshData.TryGetValue((objectId, volumeId), out var data) ? data : null;
        RenderMesh? Same(RenderMesh fresh, ulong objectId, ulong volumeId, ulong instanceId) =>
            oldRender.TryGetValue((objectId, volumeId, instanceId), out var r) && ReferenceEquals(r.Mesh, fresh.Mesh) && r.Color == fresh.Color
            && r.MaterialSlot == fresh.MaterialSlot && r.ObjectIndex == fresh.ObjectIndex && r.VolumeIndex == fresh.VolumeIndex
            && r.InstanceIndex == fresh.InstanceIndex && r.VolumeType == fresh.VolumeType && r.Transform.SequenceEqual(fresh.Transform) ? r : null;

        var owner = new ProjectWorkerOpened(next.AuthorityId, next.Identity, next.PublishedSceneRevision, next.NativeRevision, summary);
        var parts = ProjectPartIndices(summary);
        var views = new List<ProjectPlateView>();
        var meshes = new List<RenderMesh>();
        var paint = previous.Paint ?? PaintMap.Empty;
        var effective = previous.EffectivePaint;
        var painted = new List<(ulong, Func<int, int, (int, int)?>)>();
        foreach (var plate in next.Plates)
        {
            ct.ThrowIfCancellationRequested();
            var id = plate.EntityId;
            SceneGeometry? geometry = null;
            if (membersOf.GetValueOrDefault(id) > 0)
            {
                geometry = oldViews[id].Geometry!;
                if (plan.ScenePlates.Contains(id))
                {
                    var binding = new ProjectPlateRequest(SessionId, owner.AuthorityId, owner.NativeRevision, id);
                    var scene = RequireProjectData(await worker.RequestAsync("project-scene", binding), owner, id).GetProperty("scene");
                    using var config = JsonDocument.Parse(plate.ConfigurationJson);
                    (int, int)? Map(int o, int v) => SummaryPart(parts, scene, o, v);
                    geometry = await ReadProjectMeshesAsync(owner, id, scene, config.RootElement, ct, Map, (o, instance) => SummaryInstance(summary, o, instance), Reuse, Same);
                }
                var plateScene = geometry.Json;
                (int, int)? Global(int o, int v) => SummaryPart(parts, plateScene, o, v);
                painted.Add((id, Global));
                if (plan.PaintPlates.Contains(id))
                    paint = paint.Merge((await ReadProjectPaintAsync(owner, id, ct)).Remap(Global), whole: false, PlatePartKeys(old.Summary, summary, id));
                if (effective is not null && !plan.EffectiveNone && plan.EffectivePlates.Contains(id))
                {
                    var output = PaintTempPath(".json");
                    try
                    {
                        var exported = await worker.RequestAsync("project-paint-export", new ProjectWorkerPaintInput(SessionId, owner.AuthorityId, owner.NativeRevision, id, output, Effective: true), ct);
                        if (exported.ErrorCode != ErrorCode.Success) return null;
                        if (RequireProjectData(exported, owner, id).GetProperty("outputPath").GetString() != output) return null;
                        effective = effective.Merge(PaintMap.Read(await File.ReadAllBytesAsync(output, ct)).Remap(Global), whole: false, PlatePartKeys(old.Summary, summary, id));
                    }
                    finally { TryDelete(output); }
                }
                meshes.AddRange(geometry.Meshes);
            }
            views.Add(new(id, plate.FileIndex, plate.ConfigurationJson, geometry));
        }
        if (plan.EffectiveNone) effective = null;
        else if (effective is null) effective = await ReadProjectEffectivePaintAsync(owner, painted, ct);   // decals appeared: read them all
        var authority = new ProjectReadAuthority(owner, next.ActivePlateId, views, next.ArchiveEntries, next.EngineIdentity);
        LastProjectReadDelta = plan.Delta;
        return new(authority, new(summary.Clone(), meshes.AsReadOnly()), paint.IsEmpty ? null : paint, effective);
    }

    /// <summary>Every summary part key (object index, part index) of the objects on plate <paramref name="plateId"/>, under the
    /// part indices before and after the edit (a part list that changed moves its later parts' indices).</summary>
    private static IEnumerable<(int Object, int Volume)> PlatePartKeys(JsonElement before, JsonElement after, ulong plateId)
    {
        var plate = after.GetProperty("plates").EnumerateArray().First(p => p.GetProperty("id").GetUInt64() == plateId);
        var objects = plate.GetProperty("members").EnumerateArray().Select(m => m.GetProperty("objectId").GetUInt64()).ToHashSet();
        var o = 0;
        var oldObjects = before.GetProperty("objects");
        foreach (var obj in after.GetProperty("objects").EnumerateArray())
        {
            if (objects.Contains(obj.GetProperty("id").GetUInt64()))
            {
                var count = Math.Max(obj.GetProperty("volumes").GetArrayLength(), o < oldObjects.GetArrayLength() ? oldObjects[o].GetProperty("volumes").GetArrayLength() : 0);
                for (var v = 0; v < count; v++) yield return (o, v);
            }
            o++;
        }
    }

    private sealed class SummaryIdTable(ulong[] objects, ulong[][] volumes, ulong[][] instances)
    {
        public (ulong Object, ulong Volume, ulong Instance)? Id(int o, int v, int i) =>
            o >= 0 && o < objects.Length && v >= 0 && v < volumes[o].Length && i >= 0 && i < instances[o].Length ? (objects[o], volumes[o][v], instances[o][i]) : null;
    }

    private static SummaryIdTable SummaryIds(JsonElement summary)
    {
        var rows = summary.GetProperty("objects").EnumerateArray().ToArray();
        return new(rows.Select(o => o.GetProperty("id").GetUInt64()).ToArray(),
            rows.Select(o => o.GetProperty("volumes").EnumerateArray().Select(v => v.GetProperty("id").GetUInt64()).ToArray()).ToArray(),
            rows.Select(o => o.GetProperty("instances").EnumerateArray().Select(i => i.GetProperty("id").GetUInt64()).ToArray()).ToArray());
    }
}
