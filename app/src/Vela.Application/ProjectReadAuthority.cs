using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

public sealed record ProjectPlateView(ulong EntityId,int FileIndex,string ConfigurationJson,SceneGeometry? Geometry);
public sealed class ProjectReadAuthority
{
    public Guid AuthorityId { get; }
    public ulong NativeRevision { get; }
    public long PublishedSceneRevision { get; }
    public ProjectPipelineIdentity Identity { get; }
    /// <summary>The selected plate (native orca_select_project_plate). Session selection state, not document content: every version
    /// of this authority shares it and selecting a plate changes no scene revision.</summary>
    public ulong ActivePlateId
    {
        get
        {
            var active = Volatile.Read(ref selection.Active);
            // History shares selection, but an older topology may not contain a newly selected plate.
            // Resolve locally without changing the selection held by the current document or another history state.
            return Plates.Any(p => p.EntityId == active) ? active : Plates.Count > 0 ? Plates[0].EntityId : 0;
        }
    }
    private readonly PlateSelection selection;
    private sealed class PlateSelection { public ulong Active; }
    public JsonElement Summary { get; }
    public JsonElement EngineIdentity { get; }
    public IReadOnlyList<ProjectPlateView> Plates { get; }
    /// <summary>The meshes of the instances on no plate (the objects of a deleted plate, objects moved off every plate); null when there
    /// are none or the engine cannot read them.</summary>
    public SceneGeometry? OffPlateGeometry { get; }
    public IReadOnlyList<ArchiveEntryManifest> ArchiveEntries { get; }
    internal ProjectReadAuthority(ProjectWorkerOpened opened,ulong active,IEnumerable<ProjectPlateView> plates,
        IEnumerable<ArchiveEntryManifest> entries,JsonElement engine,SceneGeometry? offPlate=null):this(opened,new PlateSelection{Active=active},plates,entries,engine,offPlate){}
    private ProjectReadAuthority(ProjectWorkerOpened opened,PlateSelection selection,IEnumerable<ProjectPlateView> plates,
        IEnumerable<ArchiveEntryManifest> entries,JsonElement engine,SceneGeometry? offPlate)
    {
        OffPlateGeometry=offPlate;
        AuthorityId=opened.AuthorityId;NativeRevision=opened.NativeRevision;Identity=opened.Identity;
        PublishedSceneRevision=opened.PublishedSceneRevision;this.selection=selection;
        Summary=opened.Summary.Clone();EngineIdentity=engine.Clone();
        Plates=Array.AsReadOnly(plates.ToArray());ArchiveEntries=Array.AsReadOnly(entries.ToArray());
        GlobalOverridesJson=Summary.TryGetProperty("globalOverrides",out var layer)&&layer.ValueKind==JsonValueKind.Object?layer.GetRawText():"{}";
    }
    public string GlobalOverridesJson { get; }
    public IReadOnlySet<string> PlateScopedKeys => plateScopedKeys??=Summary.TryGetProperty("plates",out var plates)&&plates.ValueKind==JsonValueKind.Array
        ? plates.EnumerateArray().Where(p=>p.TryGetProperty("config",out var c)&&c.ValueKind==JsonValueKind.Object)
            .SelectMany(p=>p.GetProperty("config").EnumerateObject().Select(x=>x.Name)).ToHashSet(StringComparer.Ordinal)
        : new HashSet<string>(StringComparer.Ordinal);
    private IReadOnlySet<string>? plateScopedKeys;

    internal ProjectReadAuthority Rebind(ProjectWorkerConfigured configured) => Rebind(configured, allowTopologyChange: false);

    internal ProjectReadAuthority RebindWorkflow(ProjectWorkerConfigured configured) => Rebind(configured, allowTopologyChange: true);

    private ProjectReadAuthority Rebind(ProjectWorkerConfigured configured, bool allowTopologyChange)
    {
        if(configured.AuthorityId!=AuthorityId||configured.Identity!=Identity||configured.NativeRevision<=NativeRevision||configured.PublishedSceneRevision<=PublishedSceneRevision)
            throw new InvalidOperationException("Edited authority binding mismatch.");
        if(configured.Summary.GetProperty("revision").GetUInt64()!=configured.NativeRevision)
            throw new InvalidOperationException("Edited project summary revision mismatch.");
        if (configured.Plates is null) throw new InvalidOperationException("Edited project omitted plate configurations.");
        var byId = new Dictionary<ulong, ProjectWorkerPlateConfiguration>();
        foreach (var plate in configured.Plates)
            if (plate is null || plate.PlateEntityId == 0 || !byId.TryAdd(plate.PlateEntityId, plate))
                throw new InvalidOperationException("Edited project has invalid or duplicate plate configurations.");
        if (allowTopologyChange)
        {
            var rows = configured.Summary.GetProperty("plates").EnumerateArray().ToArray();
            var ids = rows.Select(p => p.GetProperty("id").GetUInt64()).ToArray();
            var indices = rows.Select(p => p.GetProperty("fileIndex").GetInt32()).ToArray();
            if (ids.Length is < 1 or > PlateOpProtocol.MaximumPlates || ids.Any(x => x == 0) || ids.Distinct().Count() != ids.Length
                || indices.Any(i => i < 0 || i >= PlateOpProtocol.MaximumPlates) || indices.Distinct().Count() != indices.Length
                || byId.Count != ids.Length || ids.Any(id => !byId.TryGetValue(id, out var c) || c.Configuration.ValueKind != JsonValueKind.Object))
                throw new InvalidOperationException("Workflow plate topology or configuration is invalid.");
            var prior = Plates.ToDictionary(p => p.EntityId);
            var views = rows.Select(p => { var id = p.GetProperty("id").GetUInt64(); return new ProjectPlateView(id,
                p.GetProperty("fileIndex").GetInt32(), byId[id].Configuration.GetRawText(), prior.GetValueOrDefault(id)?.Geometry); }).ToArray();
            // The active plate was deleted: the engine has chosen the one before it.
            var active = ids.Contains(ActivePlateId) ? selection : new PlateSelection { Active =
                configured.Summary.TryGetProperty("activePlateId", out var chosen) && chosen.TryGetUInt64(out var follow) && ids.Contains(follow) ? follow : ids[0] };
            var openedWorkflow = new ProjectWorkerOpened(AuthorityId, Identity, configured.PublishedSceneRevision, configured.NativeRevision, configured.Summary);
            return new(openedWorkflow, active, views, ArchiveEntries, EngineIdentity, OffPlateGeometry);
        }
        if(byId.Count!=Plates.Count||Plates.Any(p=>!byId.TryGetValue(p.EntityId,out var c)||c.Configuration.ValueKind!=JsonValueKind.Object))
            throw new InvalidOperationException("Edited project plates differ from the opened plates.");
        var opened=new ProjectWorkerOpened(AuthorityId,Identity,configured.PublishedSceneRevision,configured.NativeRevision,configured.Summary);
        return new(opened,selection,Plates.Select(p=>p with{ConfigurationJson=byId[p.EntityId].Configuration.GetRawText()}),ArchiveEntries,EngineIdentity,OffPlateGeometry);
    }
    internal void SelectPlate(ulong plateId)
    {
        if(!Plates.Any(p=>p.EntityId==plateId))throw new InvalidOperationException("Unknown plate entity.");
        Volatile.Write(ref selection.Active,plateId);
    }

    // Geometry readback refreshes every plate's meshes but keeps this project's shared selection across history versions.
    internal ProjectReadAuthority WithReprojectedGeometry(ProjectReadAuthority fresh)
    {
        if (fresh.AuthorityId != AuthorityId || fresh.Identity != Identity || fresh.NativeRevision != NativeRevision
            || fresh.PublishedSceneRevision != PublishedSceneRevision) throw new InvalidOperationException("Geometry authority binding mismatch.");
        return new(new ProjectWorkerOpened(fresh.AuthorityId, fresh.Identity, fresh.PublishedSceneRevision, fresh.NativeRevision, fresh.Summary),
            selection, fresh.Plates, fresh.ArchiveEntries, fresh.EngineIdentity, fresh.OffPlateGeometry);
    }

    internal ProjectReadAuthority WithSnapshotGeometryFrom(ProjectReadAuthority target)
    {
        if (target.AuthorityId != AuthorityId || target.Identity != Identity)
            throw new InvalidOperationException("History geometry authority mismatch.");
        var byId = target.Plates.ToDictionary(p => p.EntityId);
        if (byId.Count != Plates.Count || Plates.Any(p => !byId.ContainsKey(p.EntityId)))
            throw new InvalidOperationException("History geometry plates mismatch.");
        return new(new ProjectWorkerOpened(AuthorityId, Identity, PublishedSceneRevision, NativeRevision, Summary), selection,
            Plates.Select(p => p with { Geometry = byId[p.EntityId].Geometry }), ArchiveEntries, EngineIdentity, target.OffPlateGeometry);
    }

    /// <summary>The instances of a project summary that no plate lists, as (object id, instance id) in scene order.</summary>
    internal static IReadOnlyList<(ulong Object, ulong Instance)> OffPlateInstances(JsonElement summary)
    {
        var members = summary.GetProperty("plates").EnumerateArray().SelectMany(p => p.GetProperty("members").EnumerateArray())
            .Select(m => (m.GetProperty("objectId").GetUInt64(), m.GetProperty("instanceId").GetUInt64())).ToHashSet();
        if (!summary.TryGetProperty("objects", out var objects) || objects.ValueKind != JsonValueKind.Array) return [];
        return objects.EnumerateArray().SelectMany(o => o.TryGetProperty("instances", out var instances) && instances.ValueKind == JsonValueKind.Array
            ? instances.EnumerateArray().Select(i => (o.GetProperty("id").GetUInt64(), i.GetProperty("id").GetUInt64())) : []).Where(x => !members.Contains(x)).ToArray();
    }
}
