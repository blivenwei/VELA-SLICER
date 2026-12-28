using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

public sealed record PresetState
{
    private readonly JsonElement request;
    public PresetSelection Request => request.Deserialize<PresetSelection>(WorkerProtocol.JsonOptions)!;
    public JsonElement Resolved { get; }
    public PresetState(PresetSelection request, JsonElement resolved)
    { this.request=JsonSerializer.SerializeToElement(request,WorkerProtocol.JsonOptions); Resolved=resolved.Clone(); }
}
public sealed record SceneGeometry(JsonElement Json, IReadOnlyList<RenderMesh> Meshes);
public sealed record SceneSnapshot(long Revision, string? ProjectPath, string ConfigurationJson,
    string? KernelInputPath = null, SceneGeometry? Geometry = null, PresetState? Presets = null, ProjectPipelineIdentity? InputIdentity = null, ProjectReadAuthority? ProjectAuthority = null,Guid ContentKey=default,
    string? PresetBaselineJson = null, ObjectFilamentMap? ObjectFilaments = null, PaintMap? Paint = null, ProjectColourSource? ColourSource = null, PaintMap? EffectivePaint = null)
{
    /// <summary>Move / rotate / scale not yet synchronised with the engine; empty when none.</summary>
    public System.Collections.Immutable.ImmutableDictionary<TransformKey, TransformTarget> Transforms { get; init; } = TransformOverlay.Empty;
    /// <summary><see cref="Revision"/> without the assembly view's own edits (published in place): what the slice results bind to,
    /// since assembly positions are never sliced.</summary>
    public long SliceRevision { get => sliceRevision ?? Revision; init => sliceRevision = value; }
    private readonly long? sliceRevision;
    /// <summary><see cref="SceneDocument.HistoryMoves"/> at the moment of this snapshot.</summary>
    internal long HistoryMoves { get; init; }
    /// <summary>The plates whose prime tower already has its place.</summary>
    internal TowerMarks Towers { get; init; } = TowerMarks.None;
}
public sealed record ProjectSaveState(string? CurrentLocation,long LocationGeneration,Guid ContentKey,Guid SavedContentKey,
    string? SavedInputSha256,string? SavedInputPath,bool PendingTransforms=false,bool AssemblyUnsaved=false)
{
    /// <summary>A copy tab is always unsaved: its file is a temporary copy, never a save target. <see cref="AssemblyUnsaved"/>: the
    /// assembly model holds an edit made since the last save (SceneDocument.MarkAssemblyUnsaved); the content key of the current
    /// prepare state does not show it after a prepare undo.</summary>
    public bool IsDirty=>ContentKey!=SavedContentKey||PendingTransforms||AssemblyUnsaved||ProjectCopies.IsCopy(CurrentLocation);
}

public sealed partial class SceneDocument
{
    // PresetBaselineJson: the configuration as last published by an import or preset selection, before any
    // parameter edit. The sidebar compares against it to mark modified values; edits keep it unchanged.
    private sealed record Contents(string? ProjectPath, string ConfigurationJson, string? KernelInputPath = null, SceneGeometry? Geometry = null, PresetState? Presets = null, ProjectPipelineIdentity? InputIdentity = null, ProjectReadAuthority? ProjectAuthority = null,Guid ContentKey=default,string? PresetBaselineJson=null,ObjectFilamentMap? ObjectFilaments=null,PaintMap? Paint=null,Guid NativeRestorePoint=default,ProjectColourSource? ColourSource=null,PaintMap? EffectivePaint=null,Guid Lineage=default)
    {
        public System.Collections.Immutable.ImmutableDictionary<TransformKey, TransformTarget> Transforms { get; init; } = TransformOverlay.Empty;
        public TowerMarks Towers { get; init; } = TowerMarks.None;
        /// <summary>The content key this state had when its step was made, once the prime tower's place was added to it
        /// (<see cref="Amended"/>); empty otherwise.</summary>
        public Guid AmendedFrom { get; init; }
        /// <summary>The native restore point was captured before the state was amended: the engine it brings back lacks the state's own
        /// parameter layer. A history step sends that layer after it; an edit that may have to roll back needs a new point.</summary>
        public bool RestorePointBehind { get; init; }
    }
    private readonly object sync = new();
    private Contents current = new(null, "{}",ContentKey:Guid.NewGuid());
    private readonly Stack<Contents> undo = new(), redo = new();
    private long revision;
    // Assembly view steps published in place that left what is sliced as it was (assembly edits, and steps that changed nothing in
    // the project): SliceRevision = revision - this count.
    private long assembleOnlyPublishes;
    private long loadGeneration;
    public SceneDocument(){savedContentKey=current.ContentKey;}
    internal long LoadGeneration { get { lock (sync) return loadGeneration; } }
    /// <summary>The scene the current state descends from: new at every load / new project, kept by edits, saves and undo within it,
    /// restored with the history (which objects a copied part belongs to).</summary>
    internal Guid SceneLineage { get { lock (sync) return current.Lineage; } }
    public long Revision { get { lock (sync) return revision; } }
    internal string? OriginalSourcePath { get { lock (sync) return current.ProjectPath; } }
    public bool CanUndo { get { lock (sync) return undo.Count != 0; } }
    public bool CanRedo { get { lock (sync) return redo.Count != 0; } }
    public SceneSnapshot Snapshot()
    { lock (sync) return new(revision, savedLocation??current.ProjectPath, current.ConfigurationJson, current.KernelInputPath, current.Geometry, current.Presets, current.InputIdentity, current.ProjectAuthority,current.ContentKey,current.PresetBaselineJson,current.ObjectFilaments,current.Paint,current.ColourSource,current.EffectivePaint){Transforms=current.Transforms,SliceRevision=revision-assembleOnlyPublishes,HistoryMoves=historyMoves,Towers=current.Towers}; }
    public bool IsCurrent(long expectedRevision) { lock (sync) return expectedRevision == revision; }
    /// <summary>The revision is <paramref name="expectedRevision"/> and nothing is pending: a slice result of that revision
    /// describes what is shown.</summary>
    public bool IsSettled(long expectedRevision) { lock (sync) return expectedRevision == revision && current.Transforms.IsEmpty; }

    internal bool TryPublish(long expectedRevision, Action publish)
    {
        lock (sync)
        {
            if (expectedRevision != revision) return false;
            publish();
            return true;
        }
    }

    public void SetProject(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        lock (sync)
        {
            EnsureEditable();var nextLocation=checked(locationGeneration+1);Commit(new(path,current.ConfigurationJson,PresetBaselineJson:current.PresetBaselineJson));
            savedLocation=null;savedContentKey=Guid.Empty;savedInputSha256=null;savedInputPath=null;locationGeneration=nextLocation;
            assemblyUnsaved=false;assemblyEdited=false;
        }
    }
    /// <param name="keepTowers">The configuration is the file's own: its prime towers stay where they are.</param>
    internal void LoadProject(string path, string kernelInputPath, string configurationJson, SceneGeometry geometry, PresetState? presets = null, ProjectPipelineIdentity? inputIdentity = null, string? presetBaselineJson = null, PaintMap? paint = null, ProjectColourSource? colourSource = null, PaintMap? effectivePaint = null,
        bool keepTowers = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentException.ThrowIfNullOrWhiteSpace(kernelInputPath);
        ArgumentNullException.ThrowIfNull(geometry);
        ValidateConfiguration(configurationJson);
        var owned = FreezeGeometry(geometry);
        lock (sync)
        {
            var nextLocation=checked(locationGeneration+1);
            if(current.ProjectAuthority is not null) { undo.Clear(); redo.Clear(); }
            Commit(new(path, configurationJson, kernelInputPath, owned, presets, inputIdentity, PresetBaselineJson: presetBaselineJson ?? configurationJson, Paint: paint, ColourSource: colourSource, EffectivePaint: effectivePaint, Lineage: Guid.NewGuid())
                { Towers = keepTowers ? TowerMarks.Loaded : TowerMarks.None });
            loadGeneration++;
            savedLocation=null;savedContentKey=Guid.Empty;savedInputSha256=null;savedInputPath=null;locationGeneration=nextLocation;
            assemblyUnsaved=false;assemblyEdited=false;
            if(undo.TryPeek(out var old) && old.ProjectAuthority is not null) undo.Clear();
        }
    }
    public void SetConfiguration(string json, SceneGeometry? geometry = null)
    {
        ValidateConfiguration(json);
        var frozen = geometry is null ? null : FreezeGeometry(geometry);
        lock (sync) { EnsureEditable(); Commit(current with { ConfigurationJson = json, Geometry = frozen ?? current.Geometry }); }
    }
    public void SetPresets(string json, PresetState presets, SceneGeometry? geometry)
    {
        ValidateConfiguration(json);
        var owned = geometry is null ? null : FreezeGeometry(geometry);
        lock (sync) { EnsureEditable(); Commit(current with { ConfigurationJson = json, Presets = presets, Geometry = owned, PresetBaselineJson = json }); }
    }
    /// <param name="restoredContentKey">Set by a snapshot restore: the content key the snapshot was taken at. A restore keeps the
    /// current save location (a snapshot from before a Save As does not move the project back), and the restored state is unsaved
    /// unless the snapshot was taken at the saved content.</param>
    internal void LoadReadAuthority(string sourcePath,string inputPath,ProjectReadAuthority authority,SceneGeometry geometry,PaintMap? paint=null,ProjectColourSource? colourSource=null,PaintMap? effectivePaint=null,
        Guid? restoredContentKey=null)
    {
        var owned=FreezeGeometry(geometry);
        var selected=authority.Plates.Single(x=>x.EntityId==authority.ActivePlateId);
        ValidateConfiguration(selected.ConfigurationJson);
        lock(sync)
        {
            var nextRevision=checked(revision+1);
            if(nextRevision!=authority.PublishedSceneRevision) throw new InvalidOperationException("Project commit revision mismatch.");
            var savedBefore=savedContentKey;
            current=new(sourcePath,selected.ConfigurationJson,inputPath,owned,null,authority.Identity,authority,Guid.NewGuid(),selected.ConfigurationJson){Paint=paint,ColourSource=colourSource,EffectivePaint=effectivePaint,Lineage=Guid.NewGuid(),Towers=TowerMarks.Loaded};
            if(restoredContentKey is { } restored&&savedLocation is not null)
                savedContentKey=restored==savedBefore?current.ContentKey:savedBefore;
            else
            {
                savedLocation=null;savedInputSha256=authority.Identity.SourceSha256;savedInputPath=inputPath;
                savedContentKey=restoredContentKey is { } key&&key!=savedBefore?savedBefore:current.ContentKey;
            }
            // Another project: its assembly model has no unsaved edit. A snapshot restore keeps the mark as it was.
            if(restoredContentKey is null){assemblyUnsaved=false;assemblyEdited=false;}
            undo.Clear();redo.Clear();revision=nextRevision;loadGeneration++;
        }
    }
    /// <summary>Publishes a global parameter edit of the loaded complete project. The opened configuration stays the preset
    /// baseline; the edit is undoable.</summary>
    internal void EditReadAuthority(ProjectReadAuthority next) => EditReadAuthority(next, null);
    /// <summary>A complete-project edit after which the opened preset values no longer describe the configuration (slot preset,
    /// printer, slot count): <paramref name="baselineJson"/> becomes the parameter baseline.</summary>
    internal void EditReadAuthority(ProjectReadAuthority next, SceneGeometry? geometry, string? baselineJson, PaintMap? paint = null, bool replacePaint = false,
        PaintMap? effectivePaint = null)
    {
        EditReadAuthorityGeometry(next, geometry, paint, replacePaint, effectivePaint);
        if (baselineJson is not null) lock(sync) current = current with{PresetBaselineJson = baselineJson};
    }
    /// <summary>A history replay that stopped part-way: native moved on, so the document records native's current state as a new
    /// step (possibly several revisions ahead) instead of keeping a revision that no longer binds.</summary>
    internal void AdoptProjectState(ProjectReadAuthority next, SceneGeometry? geometry)
    {
        var selected=next.Plates.Single(x=>x.EntityId==next.ActivePlateId);
        ValidateConfiguration(selected.ConfigurationJson);
        lock(sync)
        {
            if(current.ProjectAuthority is not { } authority||authority.AuthorityId!=next.AuthorityId)throw new InvalidOperationException("No matching complete project is loaded.");
            if(next.PublishedSceneRevision<=revision)throw new InvalidOperationException("Project state revision mismatch.");
            var target=next.PublishedSceneRevision;
            Commit(current with{ProjectAuthority=next,ConfigurationJson=selected.ConfigurationJson,Geometry=geometry??current.Geometry});
            revision=target;historyMoves++;
        }
    }
    internal void EditReadAuthority(ProjectReadAuthority next, SceneGeometry? geometry)
        => EditReadAuthorityGeometry(next, geometry, null, false, null);

    private void EditReadAuthorityGeometry(ProjectReadAuthority next, SceneGeometry? geometry, PaintMap? paint, bool replacePaint, PaintMap? effectivePaint)
    {
        ArgumentNullException.ThrowIfNull(next);
        var selected=next.Plates.Single(x=>x.EntityId==next.ActivePlateId);
        ValidateConfiguration(selected.ConfigurationJson);
        lock(sync)
        {
            if(current.ProjectAuthority is not { } authority||authority.AuthorityId!=next.AuthorityId)throw new InvalidOperationException("No matching complete project is loaded.");
            if(checked(revision+1)!=next.PublishedSceneRevision)throw new InvalidOperationException("Project edit revision mismatch.");
            Commit(current with{ProjectAuthority=next,ConfigurationJson=selected.ConfigurationJson,Geometry=geometry??current.Geometry,
                Paint=replacePaint?paint:current.Paint,EffectivePaint=replacePaint?effectivePaint:current.EffectivePaint});
        }
    }
    /// <summary>Selects another plate of the loaded complete project (native already selected it): the configuration shown becomes
    /// that plate's. Selection state, not content: no revision, no history step, the save state stays. The preset baseline follows
    /// the plate for the plate's own settings.</summary>
    internal bool SelectProjectPlate(long expectedRevision,ProjectReadAuthority authority,ulong plateId)
    {
        var selected=authority.Plates.FirstOrDefault(x=>x.EntityId==plateId)??throw new InvalidOperationException("Unknown plate entity.");
        ValidateConfiguration(selected.ConfigurationJson);
        lock(sync)
        {
            if(revision!=expectedRevision||!ReferenceEquals(current.ProjectAuthority,authority))return false;
            authority.SelectPlate(plateId);
            var baseline=current.PresetBaselineJson is { } old?PlateBaseline(old,selected.ConfigurationJson,authority.PlateScopedKeys):selected.ConfigurationJson;
            current=current with{ConfigurationJson=selected.ConfigurationJson,PresetBaselineJson=baseline};
            return true;
        }
    }
    private static string PlateBaseline(string baseline,string plate,IReadOnlySet<string> plateKeys)
    {
        var node=System.Text.Json.Nodes.JsonNode.Parse(baseline) as System.Text.Json.Nodes.JsonObject;
        var source=System.Text.Json.Nodes.JsonNode.Parse(plate) as System.Text.Json.Nodes.JsonObject;
        if(node is null||source is null)return plate;
        foreach(var key in plateKeys)
        {
            if(source.TryGetPropertyValue(key,out var value))node[key]=value?.DeepClone();
            else node.Remove(key);
        }
        return node.ToJsonString();
    }
    /// <summary>Records that native snapshot <paramref name="snapshotId"/> holds exactly the current state: undo/redo across a
    /// filament count change restore it. No new revision, no history step.</summary>
    internal bool AttachRestorePoint(long expectedRevision,Guid snapshotId)
    {
        lock(sync)
        {
            if(revision!=expectedRevision||current.ProjectAuthority is null)return false;
            var previous=current.NativeRestorePoint;
            current=current with{NativeRestorePoint=snapshotId,RestorePointBehind=false};
            if(previous!=snapshotId)ShareRestorePoint(previous,snapshotId);
            return true;
        }
    }
    /// <summary>The restore point that holds exactly the current state; Guid.Empty when it has none, or one from before it was amended
    /// (<see cref="OlderRestorePoint"/>).</summary>
    internal Guid CurrentRestorePoint(long expectedRevision){lock(sync)return revision==expectedRevision&&!current.RestorePointBehind?current.NativeRestorePoint:Guid.Empty;}
    internal Guid OlderRestorePoint(long expectedRevision){lock(sync)return revision==expectedRevision&&current.RestorePointBehind?current.NativeRestorePoint:Guid.Empty;}
    /// <summary>Whether the current state or a history state still comes back through the native restore point <paramref name="id"/>.</summary>
    internal bool RestorePointAttached(Guid id)
    {lock(sync)return id!=Guid.Empty&&(current.NativeRestorePoint==id||undo.Any(x=>x.NativeRestorePoint==id)||redo.Any(x=>x.NativeRestorePoint==id));}
    internal void ForgetHistory(){lock(sync){undo.Clear();redo.Clear();}}
    /// <summary>The state an undo / redo of a complete project goes to. <paramref name="Authority"/>: the engine's binding the state
    /// was last published with; a state reached through history before carries the engine's of that time, so its summary is not
    /// what the state shows. <paramref name="Shown"/>: the scene summary the display reads for that state (its geometry's).
    /// <paramref name="RestorePoint"/>: its native restore point, Guid.Empty when it has none.</summary>
    internal sealed record ProjectHistoryState(ProjectReadAuthority Authority,JsonElement? Shown,Guid RestorePoint);
    internal ProjectHistoryState? ProjectHistoryTarget(SceneHistoryCommand command)
    {
        lock(sync)
        {
            var stack=command==SceneHistoryCommand.Undo?undo:redo;
            return current.ProjectAuthority is not null&&stack.TryPeek(out var target)&&target.ProjectAuthority is { } authority
                ?new(authority,target.Geometry?.Json,target.NativeRestorePoint):null;
        }
    }
    /// <param name="plateFollowed">The restore selected another plate (the one the restored state had selected): the preset baseline
    /// follows it as on a plate click (<see cref="SelectProjectPlate"/>).</param>
    /// <param name="engineGeometry">Set when the engine could not be brought to what the target state shows (engine D-PRJ-004 15.6):
    /// the reached state shows the engine's scene instead of its own, so display, engine and saved file agree. It is then another
    /// content than the target was (a new content key: unsaved); the history states over the same confirmed scene follow
    /// (<see cref="RebindHistory"/>).</param>
    internal bool ApplyProjectHistory(SceneHistoryCommand command,long expectedRevision,ProjectReadAuthority rebound,bool plateFollowed=false,
        SceneGeometry? engineGeometry=null)
    {
        var frozen=engineGeometry is null?null:FreezeGeometry(engineGeometry);
        lock(sync)
        {
            var from=command==SceneHistoryCommand.Undo?undo:redo;var to=command==SceneHistoryCommand.Undo?redo:undo;
            // Replaying object/part filaments takes one native call each, so the rebound authority may be several scene revisions ahead;
            // the document moves to it (still monotonic).
            if(expectedRevision!=revision||!from.TryPeek(out var target)||target.ProjectAuthority?.AuthorityId!=rebound.AuthorityId
                ||current.ProjectAuthority?.AuthorityId!=rebound.AuthorityId||rebound.PublishedSceneRevision<=revision)return false;
            var selected=rebound.Plates.Single(x=>x.EntityId==rebound.ActivePlateId);
            from.Pop();to.Push(current);
            var baseline=!plateFollowed?target.PresetBaselineJson
                :target.PresetBaselineJson is { } old?PlateBaseline(old,selected.ConfigurationJson,rebound.PlateScopedKeys):selected.ConfigurationJson;
            current=target with{ProjectAuthority=rebound,ConfigurationJson=selected.ConfigurationJson,PresetBaselineJson=baseline};
            if(frozen is not null)
                current=current with{Geometry=frozen,Transforms=TransformOverlay.Prune(frozen.Json,target.Transforms),ContentKey=Guid.NewGuid()};
            revision=rebound.PublishedSceneRevision;
            historyMoves++;
            RebindHistory(target,current);
            return true;
        }
    }
    private void EnsureEditable()
    { if(current.ProjectAuthority is not null) throw new NotSupportedException("Complete project editing and save snapshots are not supported by this engine yet."); }
    private static SceneGeometry FreezeGeometry(SceneGeometry geometry) => new(geometry.Json.Clone(),Array.AsReadOnly(geometry.Meshes.ToArray()));
    private static void ValidateConfiguration(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException("Configuration must be an object.");
    }
    private void Commit(Contents next)
    {
        next=next with{ContentKey=current.ContentKey,NativeRestorePoint=current.NativeRestorePoint};
        if (current == next) return;
        var nextRevision = checked(revision + 1);
        // A new state has no native snapshot of its own until one is attached.
        next=next with{ContentKey=Guid.NewGuid(),NativeRestorePoint=Guid.Empty,AmendedFrom=Guid.Empty};
        undo.Push(current); redo.Clear(); current = next; revision = nextRevision;
    }
    private bool NeedsNativeHistory(Contents target) => (current.ProjectAuthority ?? target.ProjectAuthority) is not null
        && !ReferenceEquals(current.ProjectAuthority, target.ProjectAuthority);
    public bool Undo()
    {
        lock (sync)
        {
            if (undo.Count == 0 || NeedsNativeHistory(undo.Peek())) return false;
            if (SameBase(undo.Peek(), current)) return ApplyTransformStep(SceneHistoryCommand.Undo);
            var nextRevision = checked(revision + 1);
            var previous = undo.Pop(); redo.Push(current); current = previous; revision = nextRevision; historyMoves++;
            return true;
        }
    }
    public bool Redo()
    {
        lock (sync)
        {
            if (redo.Count == 0 || NeedsNativeHistory(redo.Peek())) return false;
            if (SameBase(redo.Peek(), current)) return ApplyTransformStep(SceneHistoryCommand.Redo);
            var nextRevision = checked(revision + 1);
            var next = redo.Pop(); undo.Push(current); current = next; revision = nextRevision; historyMoves++;
            return true;
        }
    }
}
