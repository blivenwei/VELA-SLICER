using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

public sealed partial class EditorSession
{
    internal Action<ProjectWorkerOpened,string>? ProjectCandidateObserver { get; set; }
    internal const string ProjectPresetsUnsupported = "Original project membership or embedded preset reconstruction is unsupported.";
    private ProjectWorkerOpenInput? activeProjectOpen;
    // Only this exact content can be reconstructed from its owned input archive.
    private readonly Dictionary<string,Guid> projectArchiveRecoveryContents = new(OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal);

    // The nozzle rules each opened project archive copy was opened with (native fixes them at open); a Worker recovery reuses them.
    // Guarded by sceneGate.
    private readonly Dictionary<string,NozzleRules> projectOpenRules=new(OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal);
    internal NozzleRules? ProjectOpenRulesOf(string? ownedPath)=>ownedPath is not null&&projectOpenRules.TryGetValue(ownedPath,out var rules)?rules:null;
    // The file name changed presets are named after ("preset(name)"): the opened file's, the user's file on ReopenOriginal.
    private readonly Dictionary<string,string> projectDisplayNames=new(OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal);
    internal string? ProjectDisplayNameOf(string? ownedPath)=>ownedPath is not null&&projectDisplayNames.TryGetValue(ownedPath,out var name)?name:null;
    private readonly Dictionary<string,string?> projectSourceFiles=new(OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal);
    internal string? ProjectSourceFileOf(string? ownedPath)=>ownedPath is not null&&projectSourceFiles.TryGetValue(ownedPath,out var file)?file:null;
    // The U1 switch defaults each copy was opened with; a Worker recovery reuses them. Guarded by sceneGate.
    private readonly Dictionary<string,Dictionary<string,string>?> projectSwitchDefaults=new(OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal);
    internal Dictionary<string,string>? ProjectSwitchDefaultsOf(string? ownedPath)=>ownedPath is not null&&projectSwitchDefaults.TryGetValue(ownedPath,out var values)?values:null;

    private async Task<KernelResult> OpenCompleteProjectAsync(ProjectOpenRequest request,PreparedProjectInput input,
        SceneSnapshot previous,CancellationToken ct,NozzleRules? replayRules=null,string? replayName=null,bool recovering=false,bool? replayAutoGradients=null,
        IProgress<ProjectOpenProgress>? progress=null,string? replaySourceFile=null,Dictionary<string,string>? replaySwitchDefaults=null)
    {
        // A foreign printer's project opens as is; OpenInputAsync converts it to the U1 afterwards.
        JsonElement engine;
        KernelResult progressCompatible;
        if(SliceCoreProjectAuthority)
        {
            engine=SliceCoreElement!.Value;
            progressCompatible=new(ErrorCode.Unsupported);
        }
        else
        {
            if(EngineIdentity is not { } native) return new(ErrorCode.ProtocolMismatch,"Engine identity is unavailable.");
            engine=native;
            var compatible=ProjectWorkerProtocol.ValidateEngine(engine);
            if(!compatible.IsSuccess) return compatible;
            progressCompatible=ProjectWorkerProtocol.ValidateProjectLoadProgressEngine(engine);
            if(!progressCompatible.IsSuccess&&progressCompatible.ErrorCode!=ErrorCode.Unsupported)return progressCompatible;
        }
        ProjectWorkerOpened? candidate=null;
        ProjectWorkerOpenInput? submitted=null;
        bool committed=false;
        try
        {
            var colourSource=ProjectColourSourceArchive.Read(input.OwnedPath);
            var published=checked(previous.Revision+1);
            var rules=replayRules??NozzleRules??NozzleRules.Lix;
            projectOpenRules[input.OwnedPath]=rules;
            var autoGradients=replayAutoGradients??AutoGenerateGradients;
            projectOpenAutoGradients[input.OwnedPath]=autoGradients;
            var displayName=replayName??(request.Intent==ProjectOpenIntent.ReopenOriginal&&previous.ProjectPath is { } user?Path.GetFileName(user):Path.GetFileName(input.OwnedPath));
            projectDisplayNames[input.OwnedPath]=displayName;
            // Sent only when it is not the opened copy's own name (older bridges refuse it).
            var sentName=string.Equals(displayName,Path.GetFileName(input.OwnedPath),StringComparison.Ordinal)?null:displayName;
            // The parts remember the user's file (the engine reads the copy); a Worker recovery reopens with the same one.
            var sourceFile=recovering?replaySourceFile:SourceFileFor(input.OriginalSourcePath);
            projectSourceFiles[input.OwnedPath]=sourceFile;
            // A project of this app that lacks a switch takes this computer's defaults (a recovery: the ones it was opened with), not the
            // new-project defaults, so an older project slices as before. A file with no switch at all was not saved by this app (MakerWorld,
            // Snapmaker Space, official Orca): there is no "before", so it takes the new-project defaults like a new scene (owner 12-12:
            // downloaded models got the old organic tree instead of the Bambu one).
            var switchDefaults=recovering?replaySwitchDefaults:await TcoSwitchDefaultsAsync(ct,openedProject:ProjectHasTcoSwitches(input.OwnedPath));
            projectSwitchDefaults[input.OwnedPath]=switchDefaults;
            submitted=new(input.Identity,input.OwnedPath,rules.ProcessFollowsNozzle,rules.FilamentFollowsNozzle,PublishedSceneRevision:published,RequireLoadProgress:progressCompatible.IsSuccess,DisplayName:sentName,AutoGenerateGradients:autoGradients,
                SourceFile:sourceFile,UserPresetDirectory:ProjectUserPresetDirectory,SwitchDefaults:switchDefaults);
            if(submitted.RequireLoadProgress)Volatile.Write(ref activeProjectOpen,submitted);
            progress?.Report(new(ProjectOpenStage.Loading));
            var pending=worker.RequestAsync("project-open",submitted,requestId:input.Identity.RequestId);
            using(var registration=ct.Register(()=>_ = CancelJobSafely(input.Identity.RequestId)))
            {
                var opened=await pending;
                if(opened.ErrorCode!=ErrorCode.Success) return new(opened.ErrorCode,opened.Message);
                candidate=opened.Data?.Deserialize<ProjectWorkerOpened>(WorkerProtocol.JsonOptions)
                    ?? throw new ProjectInputException(ErrorCode.ProtocolMismatch,"Project-open omitted its authority.");
            }
            if(candidate.AuthorityId==Guid.Empty || candidate.NativeRevision==0 || candidate.Identity!=input.Identity ||
                candidate.PublishedSceneRevision!=published)
                throw new ProjectInputException(ErrorCode.ProtocolMismatch,"Project-open authority binding mismatch.");
            var summary=candidate.Summary;
            if(summary.GetProperty("schemaVersion").GetInt32()!=1 || summary.GetProperty("revision").GetUInt64()!=candidate.NativeRevision ||
                !string.Equals(summary.GetProperty("sourceArchiveSha256").GetString(),input.Identity.SourceSha256,StringComparison.OrdinalIgnoreCase))
                throw new ProjectInputException(ErrorCode.ProtocolMismatch,"Full project summary does not match the owned source.");
            ProjectCandidateObserver?.Invoke(candidate,input.OwnedPath);
            ct.ThrowIfCancellationRequested();
            // Customized presets are announced before the project's config loads, which happens whatever the answer; not on a recovery reopen.
            if(!recovering&&candidate.CustomizedPresets is { Count: >0 } customized&&CustomizedPresetsNotice is { } notice)
            {
                await notice(customized);
                ct.ThrowIfCancellationRequested();
            }
            var prepared=await PrepareReadAuthorityAsync(candidate,input.Entries,engine,ct,progress);
            if(CheckpointObserver is { } observer) await observer(SessionCheckpoint.ProjectStaged);
            if(!Document.TryPublish(previous.Revision,()=>
            {
                ct.ThrowIfCancellationRequested();
                if(input.ValidateBinding(input.Identity)!=ErrorCode.Success) throw new OperationCanceledException();
                if(recovering) Document.RebindRecoveredProject(previous.ContentKey,input.OwnedPath,prepared.Authority,prepared.Geometry);
                else Document.LoadReadAuthority(request.Intent==ProjectOpenIntent.ReopenOriginal?previous.ProjectPath!:input.OriginalSourcePath,input.OwnedPath,prepared.Authority,prepared.Geometry,prepared.Paint,colourSource,prepared.EffectivePaint);
                projectArchiveRecoveryContents.Clear();
                projectArchiveRecoveryContents[input.OwnedPath]=Document.Snapshot().ContentKey;
                input.MarkCommitted();committed=true;
                PublishImportReport(request, candidate.ImportReport, candidate.SceneValidation);
            })) return new(ErrorCode.Cancelled,"Scene changed while opening the complete project.");
            progress?.Report(new(ProjectOpenStage.Settings,Committed:true));
            if(previous.ProjectAuthority is { } old) await CloseAuthoritySafely(old.AuthorityId,old.NativeRevision);
            return new(ErrorCode.Success);
        }
        catch(Exception ex) when(ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        { throw new ProjectInputException(ErrorCode.ProtocolMismatch,"Invalid project response: "+ex.Message); }
        finally
        {
            if(submitted is not null&&ReferenceEquals(Volatile.Read(ref activeProjectOpen),submitted))Volatile.Write(ref activeProjectOpen,null);
            if(!committed && candidate is not null) await CloseAuthoritySafely(candidate.AuthorityId,candidate.NativeRevision);
        }
    }

    internal static bool MatchesProjectLoadProgress(WorkerResponse response,ProjectWorkerOpenInput request,Guid generation)
    {
        try
        {
            if(response.Kind!="progress"||response.ErrorCode!=ErrorCode.Success||response.RequestId!=request.Identity.RequestId||generation==Guid.Empty)return false;
            var data=response.Data?.Deserialize<ProjectWorkerLoadProgress>(WorkerProtocol.JsonOptions);
            if(data?.Progress is not { } progress||data.WorkerGeneration!=generation||data.Identity!=request.Identity
                ||data.PublishedSceneRevision!=(request.PublishedSceneRevision??request.Identity.SceneRevision))return false;
            return (uint)progress.Phase is >=1 and <=7&&(progress.Phase==ProjectLoadPhase.NativeLoader?progress.NativeStage is 1 or 2 or 3 or 5 or 6:progress.NativeStage==-1);
        }
        catch(Exception ex) when(ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException){return false;}
    }

    private sealed record PreparedReadAuthority(ProjectReadAuthority Authority,SceneGeometry Geometry,PaintMap? Paint=null,PaintMap? EffectivePaint=null);
    private async Task<PreparedReadAuthority> PrepareReadAuthorityAsync(ProjectWorkerOpened candidate,IReadOnlyList<ArchiveEntryManifest> entries,JsonElement engine,CancellationToken ct,
        IProgress<ProjectOpenProgress>? progress=null)
    {
            var summary=candidate.Summary;
            if(!summary.GetProperty("membershipVerified").GetBoolean() || !summary.GetProperty("configurationSupported").GetBoolean())
                throw new ProjectInputException(ErrorCode.Unsupported,ProjectPresetsUnsupported);
            var active=summary.GetProperty("activePlateId").GetUInt64();
            var views=new List<ProjectPlateView>();
            var meshes=new List<RenderMesh>();
            var paint=PaintMap.Empty;
            var parts=ProjectPartIndices(summary);
            var painted=new List<(ulong,Func<int,int,(int,int)?>)>();
            var ids=new HashSet<ulong>();
            var meter=new OpenStageMeter(ProjectOpenStage.Meshes,ProjectPlateWeights(summary),progress);
            meter.Start();
            foreach(var plate in summary.GetProperty("plates").EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                var id=plate.GetProperty("id").GetUInt64();
                if(id==0 || !ids.Add(id)) throw new ProjectInputException(ErrorCode.ProtocolMismatch,"Duplicate or invalid plate identity.");
                var binding=new ProjectPlateRequest(SessionId,candidate.AuthorityId,candidate.NativeRevision,id);
                var tPlate=System.Diagnostics.Stopwatch.GetTimestamp();
                var configured=await worker.RequestAsync("project-configuration",binding);
                EditStage("read-back plate "+id+" configuration",tPlate);tPlate=System.Diagnostics.Stopwatch.GetTimestamp();
                var config=RequireProjectData(configured,candidate,id).GetProperty("configuration");
                if(config.ValueKind!=JsonValueKind.Object) throw new ProjectInputException(ErrorCode.ProtocolMismatch,"Plate configuration is not an object.");
                SceneGeometry? geometry=null;
                if(plate.GetProperty("members").GetArrayLength()!=0)
                {
                    var sceneResponse=await worker.RequestAsync("project-scene",binding);
                    var scene=RequireProjectData(sceneResponse,candidate,id).GetProperty("scene");
                    (int,int)? Global(int o,int v)=>SummaryPart(parts,scene,o,v);
                    EditStage("read-back plate "+id+" scene",tPlate);tPlate=System.Diagnostics.Stopwatch.GetTimestamp();
                    geometry=await ReadProjectMeshesAsync(candidate,id,scene,config,ct,Global,(o,instance)=>SummaryInstance(summary,o,instance),share:meter.Advance);
                    EditStage("read-back plate "+id+" meshes ("+geometry.Meshes.Count+")",tPlate);tPlate=System.Diagnostics.Stopwatch.GetTimestamp();
                    meshes.AddRange(geometry.Meshes);
                    paint=paint.Union((await ReadProjectPaintAsync(candidate,id,ct)).Remap(Global));
                    painted.Add((id,Global));
                    EditStage("read-back plate "+id+" paint",tPlate);
                }
                views.Add(new(id,plate.GetProperty("fileIndex").GetInt32(),config.GetRawText(),geometry));
                meter.Complete();
            }
            if(views.Count==0 || !ids.Contains(active)) throw new ProjectInputException(ErrorCode.ProtocolMismatch,"Active plate is missing from the project.");
            ct.ThrowIfCancellationRequested();
            SceneGeometry? offPlate=null;
            if(ReadsOffPlate&&ProjectReadAuthority.OffPlateInstances(summary).Count!=0)
            {
                // Plate id 0: the instances on no plate, in the colours of the first plate.
                var scene=RequireProjectData(await worker.RequestAsync("project-scene",new ProjectPlateRequest(SessionId,candidate.AuthorityId,candidate.NativeRevision,0)),candidate,0).GetProperty("scene");
                (int,int)? Global(int o,int v)=>SummaryPart(parts,scene,o,v);
                using var config=JsonDocument.Parse(views[0].ConfigurationJson);
                offPlate=await ReadProjectMeshesAsync(candidate,0,scene,config.RootElement,ct,Global,(o,instance)=>SummaryInstance(summary,o,instance));
                meshes.AddRange(offPlate.Meshes);
                paint=paint.Union((await ReadProjectPaintAsync(candidate,0,ct)).Remap(Global));
                painted.Add((0,Global));
            }
            var authority=new ProjectReadAuthority(candidate,active,views,entries,engine,offPlate);
            var tEffective=System.Diagnostics.Stopwatch.GetTimestamp();
            var effective=await ReadProjectEffectivePaintAsync(candidate,painted,ct);
            EditStage("read-back effective paint",tEffective);
            return new(authority,new(summary.Clone(),meshes.AsReadOnly()),paint.IsEmpty?null:paint,effective);
    }

    /// <summary>Whether the engine reads the instances on no plate (as plate id 0).</summary>
    private bool ReadsOffPlate=>EngineServes(ProjectWorkflowProtocol.PlateEditCommand);

    private static List<double> ProjectPlateWeights(JsonElement summary)
    {
        var objectWeights=new Dictionary<ulong,double>();
        if(summary.TryGetProperty("objects",out var objects)&&objects.ValueKind==JsonValueKind.Array)
            foreach(var obj in objects.EnumerateArray())
            {
                if(!obj.TryGetProperty("id",out var oid)||!oid.TryGetUInt64(out var key))continue;
                var weight=0.0;
                if(obj.TryGetProperty("volumes",out var volumes)&&volumes.ValueKind==JsonValueKind.Array)
                    foreach(var volume in volumes.EnumerateArray())
                        if(IsDrawnVolumeType(VolumeTypeOf(volume)))weight+=MeshWeight(volume,"vertexCount","triangleCount");
                objectWeights[key]=weight;
            }
        var weights=new List<double>();
        foreach(var plate in summary.GetProperty("plates").EnumerateArray())
        {
            var members=new HashSet<ulong>();
            if(plate.TryGetProperty("members",out var list)&&list.ValueKind==JsonValueKind.Array)
                foreach(var member in list.EnumerateArray())
                    if(member.TryGetProperty("objectId",out var mid)&&mid.TryGetUInt64(out var key))members.Add(key);
            weights.Add(1+members.Sum(m=>objectWeights.GetValueOrDefault(m)));
        }
        return weights;
    }

    private static Dictionary<ulong,(int Object,Dictionary<ulong,int> Volumes)> ProjectPartIndices(JsonElement summary)
    {
        var parts=new Dictionary<ulong,(int,Dictionary<ulong,int>)>();
        if(!summary.TryGetProperty("objects",out var objects)||objects.ValueKind!=JsonValueKind.Array)return parts;
        var o=0;
        foreach(var obj in objects.EnumerateArray())
        {
            var volumes=new Dictionary<ulong,int>();var v=0;
            if(obj.TryGetProperty("volumes",out var list)&&list.ValueKind==JsonValueKind.Array)
                foreach(var volume in list.EnumerateArray()){if(volume.TryGetProperty("id",out var vid)&&vid.TryGetUInt64(out var value))volumes[value]=v;v++;}
            if(obj.TryGetProperty("id",out var id)&&id.TryGetUInt64(out var key))parts[key]=(o,volumes);
            o++;
        }
        return parts;
    }

    private static int? SummaryInstance(JsonElement summary,int objectIndex,JsonElement instance)
    {
        if(!instance.TryGetProperty("instance_id",out var iid)||!iid.TryGetUInt64(out var instanceId)
           ||!summary.TryGetProperty("objects",out var objects)||objectIndex<0||objectIndex>=objects.GetArrayLength()
           ||!objects[objectIndex].TryGetProperty("instances",out var instances))return null;
        var k=0;
        foreach(var listed in instances.EnumerateArray()){if(listed.TryGetProperty("id",out var id)&&id.TryGetUInt64(out var value)&&value==instanceId)return k;k++;}
        return null;
    }

    private static (int,int)? SummaryPart(Dictionary<ulong,(int Object,Dictionary<ulong,int> Volumes)> parts,JsonElement scene,int o,int v)
    {
        var objects=scene.GetProperty("objects");
        if(o<0||o>=objects.GetArrayLength())return null;
        var obj=objects[o];var volumes=obj.GetProperty("volumes");
        if(v<0||v>=volumes.GetArrayLength())return null;
        if(!obj.TryGetProperty("object_id",out var oid)||!oid.TryGetUInt64(out var objectId)
           ||!volumes[v].TryGetProperty("volume_id",out var vid)||!vid.TryGetUInt64(out var volumeId))return (o,v);
        return parts.TryGetValue(objectId,out var found)&&found.Volumes.TryGetValue(volumeId,out var part)?(found.Object,part):(o,v);
    }

    private async Task<PaintMap> ReadProjectPaintAsync(ProjectWorkerOpened owner,ulong plateId,CancellationToken ct)
    {
        var output=PaintTempPath(".json");
        try
        {
            var exported=await worker.RequestAsync("project-paint-export",new ProjectWorkerPaintInput(SessionId,owner.AuthorityId,owner.NativeRevision,plateId,output),ct);
            if(exported.ErrorCode==ErrorCode.Unsupported)return PaintMap.Empty;
            var data=RequireProjectData(exported,owner,plateId);
            if(data.GetProperty("outputPath").GetString()!=output)throw new ProjectInputException(ErrorCode.ProtocolMismatch,"Project paint binding mismatch.");
            return PaintMap.Read(await File.ReadAllBytesAsync(output,ct));
        }
        finally{TryDelete(output);}
    }

    internal static JsonElement RequireProjectData(WorkerResponse response,ProjectWorkerOpened owner,ulong plateId)
    {
        try
        {
        if(response.ErrorCode!=ErrorCode.Success) throw new ProjectInputException(response.ErrorCode,response.Message??"Project query failed.");
        var data=response.Data??throw new ProjectInputException(ErrorCode.ProtocolMismatch,"Project query omitted data.");
        if(data.GetProperty("authorityId").GetGuid()!=owner.AuthorityId ||
            data.GetProperty("nativeRevision").GetUInt64()!=owner.NativeRevision ||
            data.GetProperty("publishedSceneRevision").GetInt64()!=owner.PublishedSceneRevision ||
            data.GetProperty("plateEntityId").GetUInt64()!=plateId ||
            data.GetProperty("identity").Deserialize<ProjectPipelineIdentity>(WorkerProtocol.JsonOptions)!=owner.Identity)
            throw new ProjectInputException(ErrorCode.ProtocolMismatch,"Project query authority binding mismatch.");
        return data;
        }
        catch(Exception ex) when(ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        { throw new ProjectInputException(ErrorCode.ProtocolMismatch,"Invalid project binding: "+ex.Message); }
    }

    // reuseMesh: a part whose mesh did not change keeps its MeshData; reuseRender: the previous RenderMesh when equal to the fresh one.
    private async Task<SceneGeometry> ReadProjectMeshesAsync(ProjectWorkerOpened owner,ulong plateId,
        JsonElement scene,JsonElement config,CancellationToken ct,Func<int,int,(int,int)?>? global=null,Func<int,JsonElement,int?>? summaryInstance=null,
        Func<ulong,ulong,MeshData?>? reuseMesh=null,Func<RenderMesh,ulong,ulong,ulong,RenderMesh?>? reuseRender=null,Action<double>? share=null)
    {
        var meshes=new List<RenderMesh>();
        var objects=scene.GetProperty("objects");
        Action<int,double>? part=null;var drawn=-1;
        if(share is not null)
        {
            var sizes=new List<double>();
            foreach(var obj in objects.EnumerateArray())
                foreach(var volume in obj.GetProperty("volumes").EnumerateArray())
                    if(IsDrawnVolumeType(VolumeTypeOf(volume)))sizes.Add(MeshWeight(volume));
            part=OpenStageMeter.Parts(sizes,share);
        }
        for(var o=0;o<objects.GetArrayLength();o++)
        {
            var obj=objects[o];var volumes=obj.GetProperty("volumes");
            for(var v=0;v<volumes.GetArrayLength();v++)
            {
                ct.ThrowIfCancellationRequested();
                var volume=volumes[v];
                var volumeType=VolumeTypeOf(volume);
                if(!IsDrawnVolumeType(volumeType)) continue;
                var k=++drawn;
                ulong objectId=0,volumeId=0;
                var stable=obj.TryGetProperty("object_id",out var oid)&&oid.TryGetUInt64(out objectId)&&volume.TryGetProperty("volume_id",out var vid)&&vid.TryGetUInt64(out volumeId);
                var output=Vela.Contracts.AppTemp.NewFilePath("vela-project-", ".orcamesh");
                try
                {
                    MeshData mesh;
                    if(stable&&reuseMesh?.Invoke(objectId,volumeId) is {} kept) mesh=kept;
                    else
                    {
                    var copied=await worker.RequestAsync("project-mesh",new ProjectWorkerMeshInput(SessionId,owner.AuthorityId,
                        owner.NativeRevision,plateId,(uint)o,(uint)v,output));
                    var data=RequireProjectData(copied,owner,plateId);
                    if(data.GetProperty("objectIndex").GetUInt32()!=o || data.GetProperty("volumeIndex").GetUInt32()!=v ||
                        data.GetProperty("outputPath").GetString()!=output)
                        throw new ProjectInputException(ErrorCode.ProtocolMismatch,"Project mesh binding mismatch.");
                    part?.Invoke(k,OpenStageMeter.MeshCopyShare);
                    mesh=await ReadMeshCopyAsync(output,part is null?null:s=>part(k,s));
                    }
                    var local=Matrix(volume.GetProperty("transform"));
                    var slot=MaterialSlot(volume);var color=MaterialColor(config,slot,scene);
                    var (objectIndex,volumeIndex)=global?.Invoke(o,v)??(o,v);
                    var plateInstance=0;
                    foreach(var instance in obj.GetProperty("instances").EnumerateArray())
                    {
                        // Selection names instances in one index space for every plate: the summary's instance index.
                        var instanceIndex=summaryInstance?.Invoke(objectIndex,instance)??plateInstance;
                        var fresh=new RenderMesh(mesh,Multiply(Matrix(instance.GetProperty("transform")),local),color,slot)
                            {ObjectIndex=objectIndex,VolumeIndex=volumeIndex,InstanceIndex=instanceIndex,VolumeType=volumeType};
                        meshes.Add(stable&&reuseRender is not null&&instance.TryGetProperty("instance_id",out var iid)&&iid.TryGetUInt64(out var instanceId)
                            &&reuseRender(fresh,objectId,volumeId,instanceId) is {} same?same:fresh);
                        plateInstance++;
                    }
                }
                finally { if(File.Exists(output)) File.Delete(output); }
                part?.Invoke(k,1);
            }
        }
        ct.ThrowIfCancellationRequested();
        return new(scene.Clone(),meshes.AsReadOnly());
    }
    internal static bool MatchesProjectSlice(WorkerResponse response,ProjectResultBinding binding)
    {
        try
        {
            if(response.RequestId!=binding.JobId || response.Data is not { } data) return false;
            var identity=data.GetProperty("identity").Deserialize<ProjectPipelineIdentity>(WorkerProtocol.JsonOptions);
            return data.GetProperty("authorityId").GetGuid()==binding.AuthorityId &&
                data.GetProperty("nativeRevision").GetUInt64()==binding.NativeRevision &&
                data.GetProperty("plateEntityId").GetUInt64()==binding.PlateEntityId &&
                data.GetProperty("sceneRevision").GetInt64()==binding.SceneRevision &&
                identity?.SessionId==binding.SessionId && identity.SourceSha256==binding.SourceSha256 &&
                identity.RequestId==binding.SourceRequestId && identity.SceneRevision==binding.SourceSceneRevision;
        }
        catch(Exception ex) when(ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException) { return false; }
    }
    private async Task CloseAuthoritySafely(Guid id,ulong revision)
    {
        await ReleaseAnyTcoJobAsync();
        try
        {
            var response=await worker.RequestAsync("project-close",new ProjectAuthorityRequest(SessionId,id,revision));
            if(response.ErrorCode is not ErrorCode.Success and not ErrorCode.WorkerExited)
                System.Diagnostics.Trace.WriteLine("Project authority cleanup: "+response.ErrorCode);
        }
        catch(Exception ex) when(ex is IOException or ObjectDisposedException or OperationCanceledException)
        { System.Diagnostics.Trace.WriteLine("Project authority cleanup: "+ex.Message); }
    }
}
