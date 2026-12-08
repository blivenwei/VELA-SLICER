using System.Text.Json;
using System.Text.Json.Serialization;
namespace Vela.Contracts;

/// <summary>OpenLink (protocol 2): a slicer link from the command line; the receiver parses it again.</summary>
public enum UiHostRequestKind { OpenInput, ActivateExisting, OpenLink }

/// <summary>Versioned local input batch. Paths are frozen before asynchronous delivery.</summary>
public sealed record UiHostOpenRequest(int ProtocolVersion,Guid HostGeneration,Guid RequestId,ProjectOpenOrigin Origin,
    ProjectOpenIntent Intent,IReadOnlyList<string> Paths,Guid? TargetSessionId=null,long? ExpectedSceneRevision=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] UiHostRequestKind Kind=UiHostRequestKind.OpenInput,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? Link=null);
public static class UiHostInputProtocol
{
    /// <summary>2: OpenLink and Link. An older host answers ProtocolMismatch.</summary>
    public const int Version=2;
    public const int MaximumLinkCharacters=8*1024;
    public const int MaximumMessageCharacters=128*1024;
    public const int MaximumPaths=256;
    public const int MaximumTotalPathCharacters=64*1024;

    public static KernelResult<UiHostOpenRequest> Freeze(UiHostOpenRequest? request,Guid hostGeneration)
    {
        if(request is null||hostGeneration==Guid.Empty||request.RequestId==Guid.Empty||request.HostGeneration==Guid.Empty)
            return new(ErrorCode.InvalidArgument,null,"Invalid host or request identity.");
        if(request.ProtocolVersion!=Version||request.HostGeneration!=hostGeneration)
            return new(ErrorCode.ProtocolMismatch,null,"UI host generation or protocol changed.");
        if(!Enum.IsDefined(request.Origin)||!Enum.IsDefined(request.Intent)||!Enum.IsDefined(request.Kind)||request.TargetSessionId==Guid.Empty||request.ExpectedSceneRevision is <0)
            return new(ErrorCode.InvalidArgument,null,"Invalid input intent, origin, target or revision.");
        if(request.TargetSessionId.HasValue!=request.ExpectedSceneRevision.HasValue ||
            request.Intent!=ProjectOpenIntent.OpenProject&&!request.TargetSessionId.HasValue)
            return new(ErrorCode.InvalidArgument,null,"Targeted input requires a session and expected revision.");
        var sourcePaths=request.Paths;
        var pathCount=sourcePaths?.Count??0;
        if(request.Kind==UiHostRequestKind.OpenLink)
        {
            // Structure only; the receiver parses the link again (UiHostInputDispatcher) and never trusts the sender.
            if(sourcePaths is null||pathCount!=0||request.Intent!=ProjectOpenIntent.OpenProject||request.TargetSessionId.HasValue)
                return new(ErrorCode.InvalidArgument,null,"A link request has no paths or mutation target.");
            if(string.IsNullOrWhiteSpace(request.Link)||request.Link.Length>MaximumLinkCharacters||request.Link.Contains('\0'))
                return new(ErrorCode.InvalidArgument,null,"A link request needs one bounded link.");
            return new(ErrorCode.Success,request with{Paths=Array.AsReadOnly(Array.Empty<string>())});
        }
        if(request.Link is not null)return new(ErrorCode.InvalidArgument,null,"Only a link request carries a link.");
        if(request.Kind==UiHostRequestKind.ActivateExisting)
        {
            if(sourcePaths is null||pathCount!=0||request.Intent!=ProjectOpenIntent.OpenProject||request.TargetSessionId.HasValue)
                return new(ErrorCode.InvalidArgument,null,"Activation has no paths or mutation target.");
            return new(ErrorCode.Success,request with{Paths=Array.AsReadOnly(Array.Empty<string>())});
        }
        if(pathCount<=0||pathCount>MaximumPaths)return new(ErrorCode.InvalidArgument,null,"Invalid input batch size.");
        try
        {
            var paths=new string[pathCount];var total=0;
            for(var i=0;i<paths.Length;i++)
            {
                var path=sourcePaths![i];
                if(!ProjectWorkerProtocol.ValidPath(path)||!Path.IsPathFullyQualified(path))
                    return new(ErrorCode.InvalidArgument,null,"IPC inputs require valid absolute local paths.");
                total=checked(total+path.Length);
                if(total>MaximumTotalPathCharacters)return new(ErrorCode.InvalidArgument,null,"Input paths exceed the bounded batch budget.");
                paths[i]=Path.GetFullPath(path);
            }
            return new(ErrorCode.Success,request with {Paths=Array.AsReadOnly(paths)});
        }
        catch(Exception ex) when(ex is ArgumentException or NotSupportedException or IndexOutOfRangeException or OverflowException)
        {return new(ErrorCode.InvalidArgument,null,ex.Message);}
    }
    public static KernelResult<UiHostOpenRequest> Decode(string text,Guid hostGeneration)
    {
        if(text is null||text.Length>MaximumMessageCharacters)return new(ErrorCode.InvalidArgument,null,"IPC frame exceeds the bounded message budget.");
        try{return Freeze(JsonSerializer.Deserialize<UiHostOpenRequest>(text,WorkerProtocol.JsonOptions),hostGeneration);}
        catch(JsonException ex){return new(ErrorCode.InvalidArgument,null,ex.Message);}
    }
}
