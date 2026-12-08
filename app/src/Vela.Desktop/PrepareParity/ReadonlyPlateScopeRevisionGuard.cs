// Managed readonly presentation observation; it does not authorize native jobs or output.
using Vela.Application;
using Vela.Contracts;
namespace Vela.Desktop.PrepareParity;
public enum ReadonlyPlateScopeGuardState{Empty,Captured,Invalidated,Stopped}
public sealed class ReadonlyPlateScopeRevisionGuard:IDisposable
{
    private Func<SceneSnapshot>? reader;
    private readonly Guid sessionId;
    private SceneSnapshot? capturedScene;
    // The plate the presentation shows: plate selection is session state on the shared authority (no scene revision), so the
    // captured plate is compared by value.
    private ulong capturedPlate;
    public PlateSettingsInspectorSnapshot? Snapshot{get;private set;}
    public ReadonlyPlateScopeGuardState State{get;private set;}
    public ErrorCode LastObserverError{get;private set;}=ErrorCode.Success;
    public bool CanEdit=>false;
    public bool HasValidationAuthority=>false;
    public event Action? Changed;
    public ReadonlyPlateScopeRevisionGuard(Func<SceneSnapshot> reader,Guid sessionId)
    {ArgumentNullException.ThrowIfNull(reader);this.reader=reader;this.sessionId=sessionId;}
    public KernelResult<PlateSettingsInspectorSnapshot> Capture()
    {
        if(reader is null)return new(ErrorCode.Cancelled,null,"Readonly observation has stopped.");
        try
        {
            var scene=reader();var authority=scene.ProjectAuthority;
            if(authority is null){Invalidate();return new(ErrorCode.Unsupported,null,"No complete readonly authority.");}
            if(sessionId==Guid.Empty||authority.Identity.SessionId!=sessionId||authority.PublishedSceneRevision!=scene.Revision){Invalidate();return new(ErrorCode.InvalidArgument,null,"Readonly source does not match its session/scene.");}
            var parsed=PlateSettingsInspectorAdapter.Create(authority);if(!parsed.IsSuccess){Invalidate();return parsed;}
            var plate=authority.ActivePlateId;
            if(!Same(scene,plate,reader())){Invalidate();return new(ErrorCode.Cancelled,null,"Readonly source changed during capture.");}
            capturedScene=scene;capturedPlate=plate;Snapshot=parsed.Value;State=ReadonlyPlateScopeGuardState.Captured;Notify();return parsed;
        }
        catch(ObjectDisposedException){Invalidate();return new(ErrorCode.Cancelled,null);}
        catch(Exception ex){Invalidate();return new(ErrorCode.InternalError,null,ex.Message);}
    }
    public KernelResult<bool> Observe()
    {
        if(reader is null)return new(ErrorCode.Cancelled,false,"Readonly observation has stopped.");
        if(capturedScene is null)return new(ErrorCode.Unsupported,false,"No captured readonly source.");
        try
        {
            if(Same(capturedScene,capturedPlate,reader()))return new(ErrorCode.Success,true);
            Invalidate();return new(ErrorCode.Cancelled,false,"Readonly source changed; old presentation must be cleared before recapture.");
        }
        catch(ObjectDisposedException){Invalidate();return new(ErrorCode.Cancelled,false);}
        catch(Exception ex){Invalidate();return new(ErrorCode.InternalError,false,ex.Message);}
    }
    private static bool Same(SceneSnapshot a,ulong plate,SceneSnapshot b)=>a.Revision==b.Revision&&a.ContentKey==b.ContentKey&&ReferenceEquals(a.ProjectAuthority,b.ProjectAuthority)&&
        a.ProjectAuthority is{} authority&&b.ProjectAuthority is{} current&&authority.AuthorityId==current.AuthorityId&&authority.NativeRevision==current.NativeRevision&&
        authority.PublishedSceneRevision==current.PublishedSceneRevision&&authority.Identity==current.Identity&&plate==current.ActivePlateId;
    private void Invalidate(){capturedScene=null;Snapshot=null;State=ReadonlyPlateScopeGuardState.Invalidated;Notify();}
    private void Notify(){LastObserverError=ErrorCode.Success;foreach(var listener in Changed?.GetInvocationList()??[])try{((Action)listener)();}catch{LastObserverError=ErrorCode.InternalError;}}
    public void Dispose(){reader=null;capturedScene=null;Snapshot=null;State=ReadonlyPlateScopeGuardState.Stopped;Notify();Changed=null;}
}
