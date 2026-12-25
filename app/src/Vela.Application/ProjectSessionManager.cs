using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

public sealed class ProjectSession
{
    public Guid SessionId=>Editor.SessionId;
    public string? SourcePath => Editor.Document.Snapshot().ProjectPath;
    internal CancellationTokenSource InputLifetime {get;} = new();
    internal EditorSession Editor {get;}
    public SceneSnapshot Snapshot=>Editor.Document.Snapshot();
    public SliceSnapshot? CurrentSlice=>Editor.CurrentSlice;
    public PreviewSnapshot? CurrentPreview=>Editor.CurrentPreview;
    internal ProjectSession(EditorSession editor){Editor=editor;}
}

public sealed partial class ProjectSessionManager : IAsyncDisposable
{
    public const int MaximumSessions=8;
    private readonly WorkerLaunchOptions options;
    private readonly object gate=new();
    private readonly Dictionary<Guid,ProjectSession> sessions=[];
    private static readonly StringComparer PathComparer=OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal;
    private sealed record InputMutation(ProjectSession Session,string[] ReservedPaths,TaskCompletionSource<KernelResult> Completion);
    private readonly Dictionary<Guid,InputMutation> mutations=[];
    private readonly Dictionary<string,InputMutation> reservations=new(PathComparer);
    private readonly Dictionary<string,TaskCompletionSource<KernelResult<ProjectSession>>> pending=new(OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal);
    private readonly Dictionary<Guid,TaskCompletionSource<KernelResult>> closing=[];
    private readonly HashSet<TaskCompletionSource<KernelResult<ProjectSession>>> ownedOpens=[];
    // The file each copy session was copied from. A file's group is its original session and its live copies.
    private readonly Dictionary<Guid,string> copyOrigins=[];
    private readonly SemaphoreSlim creationGate=new(1,1);
    private readonly CancellationTokenSource lifetime=new();
    private Guid? active;
    private Task? disposal;
    private bool closeAdmissionHeld;
    internal Func<string,Task>? BeforeCreateObserver {get;set;}
    internal Func<ProjectSession,Task>? AfterPublishObserver {get;set;}
    public ProjectSessionManager(WorkerLaunchOptions options){ArgumentNullException.ThrowIfNull(options);this.options=options;}
    public IReadOnlyList<ProjectSession> Sessions {get{lock(gate)return Array.AsReadOnly(sessions.Values.ToArray());}}
    public Guid? ActiveSessionId {get{lock(gate)return active;}}

    /// <summary>Opens <paramref name="path"/> in a new session (or returns the session that already has it). A cancel before
    /// the session is published drops the new session, its Worker included. <paramref name="copyWhenHeld"/>: a path a session
    /// holds, opens or changes is copied to the copies folder (<see cref="ProjectCopies"/>) and the copy opens instead; decided under
    /// the gate.</summary>
    public Task<KernelResult<ProjectSession>> OpenProjectAsync(string path,CancellationToken ct=default,ProjectOpenOrigin origin=ProjectOpenOrigin.Menu,
        IProgress<ProjectOpenProgress>? progress=null,bool copyWhenHeld=false)
    {
        if(ct.IsCancellationRequested)return Task.FromResult(new KernelResult<ProjectSession>(ErrorCode.Cancelled,null));
        if(!ProjectWorkerProtocol.ValidPath(path)||!Enum.IsDefined(origin))return Task.FromResult(new KernelResult<ProjectSession>(ErrorCode.InvalidArgument,null));
        string absolute;
        try{absolute=Path.GetFullPath(path);}catch(Exception ex) when(ex is ArgumentException or NotSupportedException)
        {return Task.FromResult(new KernelResult<ProjectSession>(ErrorCode.InvalidArgument,null,ex.Message));}
        TaskCompletionSource<KernelResult<ProjectSession>> completion;
        lock(gate)
        {
            if(disposal is not null)return Task.FromResult(new KernelResult<ProjectSession>(ErrorCode.Cancelled,null));
            if(closeAdmissionHeld)return Task.FromResult(new KernelResult<ProjectSession>(ErrorCode.Busy,null,"Project close is in progress."));
            if(copyWhenHeld&&(reservations.ContainsKey(absolute)||pending.ContainsKey(absolute)||sessions.Values.Any(x=>PathComparer.Equals(x.SourcePath,absolute))))
            {
                if(sessions.Count+pending.Count+closing.Count>=MaximumSessions)
                    return Task.FromResult(new KernelResult<ProjectSession>(ErrorCode.Busy,null,"Project session capacity is full."));
                var name=Path.GetFileName(absolute);
                var copy=ProjectCopies.NewPath(ProjectCopies.NextNumber(name,LiveCopyPaths(null)),name);
                completion=new(TaskCreationOptions.RunContinuationsAsynchronously);pending.Add(copy,completion);ownedOpens.Add(completion);
                _=OpenCopyCore(absolute,copy,origin,ct,completion,progress);
                return completion.Task;
            }
            if(reservations.TryGetValue(absolute,out var changing))return ResolveAfterMutation(changing.Completion.Task,absolute,origin,ct);
            var current=sessions.Values.FirstOrDefault(x=>PathComparer.Equals(x.SourcePath,absolute));
            if(current is not null)
            {active=current.SessionId;return Task.FromResult(new KernelResult<ProjectSession>(ErrorCode.Success,current));}
            if(pending.TryGetValue(absolute,out var shared))return WaitFollower(shared.Task,ct);
            if(sessions.Count+pending.Count+closing.Count>=MaximumSessions)
                return Task.FromResult(new KernelResult<ProjectSession>(ErrorCode.Busy,null,"Project session capacity is full."));
            completion=new(TaskCreationOptions.RunContinuationsAsynchronously);pending.Add(absolute,completion);ownedOpens.Add(completion);
        }
        _=OpenCore(absolute,origin,ct,completion,progress:progress);
        return completion.Task;
    }
    public Task<KernelResult<ProjectSession>> CreateEmptySessionAsync(CancellationToken ct=default)
    {
        if(ct.IsCancellationRequested)return Task.FromResult(new KernelResult<ProjectSession>(ErrorCode.Cancelled,null));
        var key="bootstrap:"+Guid.NewGuid().ToString("N");
        TaskCompletionSource<KernelResult<ProjectSession>> completion;
        lock(gate)
        {
            if(disposal is not null)return Task.FromResult(new KernelResult<ProjectSession>(ErrorCode.Cancelled,null));
            if(closeAdmissionHeld)return Task.FromResult(new KernelResult<ProjectSession>(ErrorCode.Busy,null,"Project close is in progress."));
            if(sessions.Count+pending.Count+closing.Count>=MaximumSessions)
                return Task.FromResult(new KernelResult<ProjectSession>(ErrorCode.Busy,null,"Project session capacity is full."));
            completion=new(TaskCreationOptions.RunContinuationsAsynchronously);pending.Add(key,completion);ownedOpens.Add(completion);
        }
        _=OpenCore(key,ProjectOpenOrigin.Menu,ct,completion,empty:true);return completion.Task;
    }
    private static async Task<KernelResult<ProjectSession>> WaitFollower(Task<KernelResult<ProjectSession>> task,CancellationToken ct)
    {
        try{return await task.WaitAsync(ct);}
        catch(OperationCanceledException){return new(ErrorCode.Cancelled,null);}
    }
    /// <summary>Copies <paramref name="source"/> to <paramref name="copy"/> (a fresh folder, the file created exclusively), then opens
    /// the copy. A copy that fails, is cancelled or does not open leaves no folder behind.</summary>
    private async Task OpenCopyCore(string source,string copy,ProjectOpenOrigin origin,CancellationToken caller,TaskCompletionSource<KernelResult<ProjectSession>> completion,
        IProgress<ProjectOpenProgress>? progress)
    {
        var folder=Path.GetDirectoryName(copy)!;
        KernelResult copied;
        try
        {
            using var linked=CancellationTokenSource.CreateLinkedTokenSource(caller,lifetime.Token);
            if(BeforeCopyObserver is { } observer)await observer(copy);
            linked.Token.ThrowIfCancellationRequested();
            copied=await CopyFileAsync(source,copy,linked.Token);
        }
        catch(OperationCanceledException){copied=new(ErrorCode.Cancelled);}
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){copied=new(ErrorCode.IoError,ex.Message);}
        catch(Exception ex){copied=new(ErrorCode.InternalError,ex.Message);}
        if(!copied.IsSuccess)
        {
            lock(gate)
            {
                if(pending.TryGetValue(copy,out var current)&&ReferenceEquals(current,completion))pending.Remove(copy);
                ownedOpens.Remove(completion);
            }
            completion.TrySetResult(new(copied.ErrorCode,null,copied.Message));
            return;
        }
        await OpenCore(copy,origin,caller,completion,progress:progress,copyOrigin:source);
        if(!completion.Task.Result.IsSuccess)DeleteCopyFolder(folder);
    }
    /// <summary>Copies <paramref name="source"/> into a new folder as <paramref name="copy"/> (the folder must not exist, the file is
    /// created exclusively). A file another tab is writing is refused ("in use", no retry). On failure the folder is gone.</summary>
    private static async Task<KernelResult> CopyFileAsync(string source,string copy,CancellationToken ct)
    {
        var folder=Path.GetDirectoryName(copy)!;
        KernelResult result;
        try
        {
            if(Directory.Exists(folder)||File.Exists(folder))return new(ErrorCode.IoError,"The copy folder already exists.");
            Directory.CreateDirectory(folder);
            await using var target=new FileStream(copy,FileMode.CreateNew,FileAccess.Write,FileShare.None,81920,FileOptions.Asynchronous);
            await using var input=new FileStream(source,FileMode.Open,FileAccess.Read,FileShare.Read,81920,FileOptions.Asynchronous|FileOptions.SequentialScan);
            await input.CopyToAsync(target,ct);
            result=new(ErrorCode.Success);
        }
        catch(OperationCanceledException){result=new(ErrorCode.Cancelled);}
        catch(IOException ex) when(IsSharingViolation(ex)){result=new(ErrorCode.Busy,"The file is in use. Try again later.");}
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){result=new(ErrorCode.IoError,ex.Message);}
        if(!result.IsSuccess)DeleteCopyFolder(folder);
        return result;
    }
    internal Func<string,Task>? BeforeCopyObserver {get;set;}
    /// <summary>Paths that hold or reserve a copy number (under the gate).</summary>
    private IEnumerable<string?> LiveCopyPaths(Guid? leaving)
        =>sessions.Values.Where(x=>x.SessionId!=leaving).Select(x=>x.SourcePath).Concat(pending.Keys).Concat(reservations.Keys);
    /// <summary>The file whose group <paramref name="session"/> belongs to (under the gate); null for a session without a file or
    /// a copy whose source is unknown.</summary>
    private string? GroupSource(ProjectSession session)
    {
        var path=session.SourcePath;
        if(path is null)return null;
        if(!ProjectCopies.IsCopy(path))return path;
        return copyOrigins.TryGetValue(session.SessionId,out var source)?source:null;
    }
    /// <summary>The file a copy session was copied from (shown instead of its temporary path); null otherwise.</summary>
    public string? CopySource(Guid sessionId)
    {
        lock(gate)return sessions.TryGetValue(sessionId,out var session)&&ProjectCopies.IsCopy(session.SourcePath)
            &&copyOrigins.TryGetValue(sessionId,out var source)?source:null;
    }
    /// <summary>The file of the session's group when the group has two or more tabs: every save of the group then asks for a
    /// location, suggesting this file. Null otherwise.</summary>
    public string? SharedSaveSource(Guid sessionId)
    {
        lock(gate)
        {
            if(!sessions.TryGetValue(sessionId,out var session)||GroupSource(session) is not { } source)return null;
            return sessions.Values.Count(x=>PathComparer.Equals(GroupSource(x),source))>=2?source:null;
        }
    }
    // ERROR_SHARING_VIOLATION (32) / ERROR_LOCK_VIOLATION (33): another tab is writing the file.
    private static bool IsSharingViolation(IOException ex)=>(ex.HResult&0xFFFF) is 32 or 33;
    private static void DeleteCopyFolder(string folder)
    {
        try{if(Directory.Exists(folder))Directory.Delete(folder,true);}
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException)
        {System.Diagnostics.Trace.WriteLine("Copy folder cleanup: "+ex.Message);}
    }
    private async Task OpenCore(string absolute,ProjectOpenOrigin origin,CancellationToken caller,TaskCompletionSource<KernelResult<ProjectSession>> completion,bool empty=false,
        IProgress<ProjectOpenProgress>? progress=null,string? copyOrigin=null)
    {
        KernelResult<ProjectSession> result=new(ErrorCode.InternalError,null);
        EditorSession? editor=null;var entered=false;var sessionPublished=false;
        try
        {
            using var linked=CancellationTokenSource.CreateLinkedTokenSource(caller,lifetime.Token);
            await creationGate.WaitAsync(linked.Token);entered=true;
            if(BeforeCreateObserver is { } observer)await observer(absolute);
            linked.Token.ThrowIfCancellationRequested();
            editor=await EditorSession.StartAsync(options,linked.Token);
            var starting=editor;
            // A cancel drops the unpublished session at once, also in the stages the session itself no longer cancels (the conversion
            // to the U1 after its scene is published).
            using var dropOnCancel=linked.Token.Register(()=>{lock(gate){if(sessionPublished)return;}_=Task.Run(()=>starting.DisposeAsync().AsTask());});
            var forwarded=progress is null?null:new SynchronousProgress<ProjectOpenProgress>(p=>progress.Report(p with{Committed=false}));
            if(!empty)await editor.SelectPrinterForModelAsync(absolute,linked.Token);
            var opened=empty?new KernelResult(ErrorCode.Success):await editor.OpenInputAsync(
                new(editor.SessionId,Guid.NewGuid(),editor.Document.Revision,absolute,ProjectOpenIntent.OpenProject,origin),linked.Token,forwarded);
            if(linked.IsCancellationRequested)result=new(ErrorCode.Cancelled,null);
            else if(!opened.IsSuccess)result=new(opened.ErrorCode,null,opened.Message);
            else
            {
                lock(gate)
                {
                    if(disposal is not null||linked.IsCancellationRequested)result=new(ErrorCode.Cancelled,null);
                    else
                    {
                        var session=new ProjectSession(editor);
                        sessions.Add(session.SessionId,session);active=session.SessionId;pending.Remove(absolute);
                        if(copyOrigin is not null)copyOrigins[session.SessionId]=copyOrigin;
                        editor=null;sessionPublished=true;result=new(ErrorCode.Success,session);
                    }
                }
            }
            if(result.Value is { } published && AfterPublishObserver is { } afterPublish)await afterPublish(published);
        }
        catch(OperationCanceledException){result=new(ErrorCode.Cancelled,null);}
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){result=new(ErrorCode.IoError,null,ex.Message);}
        catch(Exception ex) when(ex is JsonException or InvalidOperationException){result=new(ErrorCode.ProtocolMismatch,null,ex.Message);}
        catch(Exception ex){result=new(ErrorCode.InternalError,null,ex.Message);}
        finally
        {
            if(editor is not null)
                try{await editor.DisposeAsync();}catch(Exception ex){result=new(ErrorCode.InternalError,null,ex.Message);}
            if(entered)creationGate.Release();
            lock(gate)
            {
                if(pending.TryGetValue(absolute,out var current)&&ReferenceEquals(current,completion))pending.Remove(absolute);
                ownedOpens.Remove(completion);
            }
            completion.TrySetResult(result);
        }
    }
    public Task<KernelResult> OpenInputAsync(ProjectOpenRequest request,CancellationToken ct=default,IProgress<ProjectOpenProgress>? progress=null)
    {
        if(ct.IsCancellationRequested)return Task.FromResult(new KernelResult(ErrorCode.Cancelled));
        if(request is null||request.SessionId==Guid.Empty||request.RequestId==Guid.Empty||request.ExpectedRevision<0
            ||!ProjectWorkerProtocol.ValidPath(request.SourcePath)||!Enum.IsDefined(request.Intent)||!Enum.IsDefined(request.Origin))
            return Task.FromResult(new KernelResult(ErrorCode.InvalidArgument));
        string absolute;
        try{absolute=Path.GetFullPath(request.SourcePath);}
        catch(Exception ex) when(ex is ArgumentException or NotSupportedException)
        {return Task.FromResult(new KernelResult(ErrorCode.InvalidArgument,ex.Message));}
        InputMutation mutation;
        lock(gate)
        {
            if(disposal is not null)return Task.FromResult(new KernelResult(ErrorCode.Cancelled));
            if(closeAdmissionHeld)return Task.FromResult(new KernelResult(ErrorCode.Busy,"Project close is in progress."));
            if(!sessions.TryGetValue(request.SessionId,out var session))return Task.FromResult(new KernelResult(ErrorCode.InvalidArgument));
            if(mutations.ContainsKey(request.SessionId))return Task.FromResult(new KernelResult(ErrorCode.Busy,"Session input mutation is already pending."));
            if(!session.Editor.Document.IsCurrent(request.ExpectedRevision))return Task.FromResult(new KernelResult(ErrorCode.Cancelled,"Scene changed before input admission."));
            if(pending.ContainsKey(absolute)||reservations.ContainsKey(absolute)
                ||sessions.Values.Any(x=>x.SessionId!=request.SessionId&&PathComparer.Equals(x.SourcePath,absolute)))
                return Task.FromResult(new KernelResult(ErrorCode.Busy,"Input source is already owned or reserved by another operation."));
            var reserved=session.SourcePath is { } previous?new[]{previous,absolute}.Distinct(PathComparer).ToArray():[absolute];
            if(reserved.Any(reservations.ContainsKey))return Task.FromResult(new KernelResult(ErrorCode.Busy));
            mutation=new(session,reserved,new(TaskCreationOptions.RunContinuationsAsynchronously));
            mutations.Add(session.SessionId,mutation);
            foreach(var path in reserved)reservations.Add(path,mutation);
        }
        _=MutateInputCore(request with{SourcePath=absolute},mutation,ct,progress);
        return mutation.Completion.Task;
    }
    private async Task MutateInputCore(ProjectOpenRequest request,InputMutation mutation,CancellationToken caller,IProgress<ProjectOpenProgress>? progress)
    {
        KernelResult result=new(ErrorCode.InternalError);
        try
        {
            using var linked=CancellationTokenSource.CreateLinkedTokenSource(caller,lifetime.Token,mutation.Session.InputLifetime.Token);
            result=await mutation.Session.Editor.OpenInputAsync(request,linked.Token,progress);
        }
        catch(OperationCanceledException){result=new(ErrorCode.Cancelled);}
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){result=new(ErrorCode.IoError,ex.Message);}
        catch(Exception ex){result=new(ErrorCode.InternalError,ex.Message);}
        finally
        {
            lock(gate)
            {
                mutations.Remove(mutation.Session.SessionId);
                foreach(var path in mutation.ReservedPaths)
                    if(reservations.TryGetValue(path,out var owner)&&ReferenceEquals(owner,mutation))reservations.Remove(path);
                if(result.IsSuccess&&sessions.ContainsKey(mutation.Session.SessionId))active=mutation.Session.SessionId;
                mutation.Completion.TrySetResult(result);
            }
        }
    }
    private async Task<KernelResult<ProjectSession>> ResolveAfterMutation(Task<KernelResult> mutation,string path,ProjectOpenOrigin origin,CancellationToken ct)
    {
        try{await mutation.WaitAsync(ct);}
        catch(OperationCanceledException){return new(ErrorCode.Cancelled,null);}
        return await OpenProjectAsync(path,ct,origin);
    }
    internal KernelResult<EditorSession> BorrowPresentationEditor(ProjectSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        lock(gate)
        {
            if(disposal is not null)return new(ErrorCode.Cancelled,null);
            return sessions.TryGetValue(session.SessionId,out var owned)&&ReferenceEquals(owned,session)
                ?new(ErrorCode.Success,owned.Editor):new(ErrorCode.InvalidArgument,null,"Session is no longer owned by this manager.");
        }
    }
    public Task<KernelResult<string>> SliceForPreviewAsync(Guid id,CancellationToken ct=default)
        => RunManagerTaskAsync(id,session=>session.Editor.SliceForPreviewAsync(ct));
    public Task<KernelResult<string>> ExportGcodeAsync(Guid id,string path,CancellationToken ct=default)
        => RunManagerTaskAsync(id,session=>session.Editor.ExportGcodeAsync(path,ct));
    public Task<KernelResult> SelectAsync(Guid id)
    {
        lock(gate)
        {
            if(disposal is not null)return Task.FromResult(new KernelResult(ErrorCode.Cancelled));
            if(!sessions.ContainsKey(id))return Task.FromResult(new KernelResult(ErrorCode.InvalidArgument));
            active=id;return Task.FromResult(new KernelResult(ErrorCode.Success));
        }
    }
    public Task<KernelResult> CloseAsync(Guid id)
    {
        ProjectSession session;TaskCompletionSource<KernelResult> completion;Task? mutation;
        lock(gate)
        {
            if(disposal is not null)return Task.FromResult(new KernelResult(ErrorCode.Cancelled));
            if(closing.TryGetValue(id,out var existing))return existing.Task;
            if(!sessions.Remove(id,out session!))return Task.FromResult(new KernelResult(ErrorCode.InvalidArgument));
            copyOrigins.Remove(id);
            mutation=mutations.TryGetValue(id,out var changing)?changing.Completion.Task:null;
            if(active==id)active=sessions.Keys.LastOrDefault() is var next&&next!=Guid.Empty?next:null;
            completion=new(TaskCreationOptions.RunContinuationsAsynchronously);closing.Add(id,completion);
        }
        _=CloseCore(session,mutation,completion);return completion.Task;
    }
    private async Task CloseCore(ProjectSession session,Task? mutation,TaskCompletionSource<KernelResult> completion)
    {
        KernelResult result=new(ErrorCode.Success);
        try
        {
            try{session.InputLifetime.Cancel();}
            catch(Exception ex){result=new(ErrorCode.InternalError,ex.Message);}
            try{await session.Editor.DisposeAsync();}
            catch(Exception ex){if(result.IsSuccess)result=new(ErrorCode.InternalError,ex.Message);}
            finally{if(mutation is not null)await mutation;}
        }
        catch(Exception ex){if(result.IsSuccess)result=new(ErrorCode.InternalError,ex.Message);}
        finally{session.InputLifetime.Dispose();}
        lock(gate)closing.Remove(session.SessionId);
        completion.TrySetResult(result);
    }
    public ValueTask DisposeAsync()
    {
        TaskCompletionSource completion;ProjectSession[] owned;Task[] operations;
        lock(gate)
        {
            if(disposal is not null)return new(disposal);
            completion=new(TaskCreationOptions.RunContinuationsAsynchronously);disposal=completion.Task;
            owned=sessions.Values.ToArray();sessions.Clear();copyOrigins.Clear();active=null;
            operations=ownedOpens.Select(x=>(Task)x.Task).Concat(closing.Values.Select(x=>(Task)x.Task))
                .Concat(mutations.Values.Select(x=>(Task)x.Completion.Task)).ToArray();
        }
        _=DisposeCore(owned,operations,completion);return new(completion.Task);
    }
    private async Task DisposeCore(ProjectSession[] owned,Task[] operations,TaskCompletionSource completion)
    {
        Exception? failure=null;
        try
        {
            try{lifetime.Cancel();}catch(Exception ex){failure=ex;}
            try{await Task.WhenAll(operations.Concat(owned.Select(x=>x.Editor.DisposeAsync().AsTask())));}
            catch(Exception ex){failure??=ex;}
        }
        catch(Exception ex){failure??=ex;}
        finally
        {
            foreach(var session in owned)session.InputLifetime.Dispose();
            lifetime.Dispose();creationGate.Dispose();
            if(failure is null)completion.TrySetResult();else completion.TrySetException(failure);
        }
    }
}
