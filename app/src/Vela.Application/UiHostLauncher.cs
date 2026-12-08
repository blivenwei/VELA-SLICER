using Vela.Contracts;
namespace Vela.Application;

public sealed class UiHostLaunchInput
{
    public IReadOnlyList<string> Paths {get;}
    public ProjectOpenOrigin Origin {get;}
    /// <summary>A slicer link (snapmaker-orca:// or a Q-9 scheme) instead of files; null for file input.</summary>
    public string? Link {get;}
    internal UiHostLaunchInput(string[] paths,ProjectOpenOrigin origin,string? link=null)
    {Paths=Array.AsReadOnly(paths.ToArray());Origin=origin;Link=link;}
    public UiHostOpenRequest ToRequest(Guid generation,Guid? requestId=null)=>new(UiHostInputProtocol.Version,generation,
        requestId??Guid.NewGuid(),Origin,ProjectOpenIntent.OpenProject,Paths,
        Kind:Link is not null?UiHostRequestKind.OpenLink:Paths.Count==0?UiHostRequestKind.ActivateExisting:UiHostRequestKind.OpenInput,Link:Link);
}
public sealed record UiHostLaunchOutcome(UiHostRuntime? Runtime,UiHostLaunchInput Input,Guid? ForwardedSessionId=null)
{public bool IsPrimary=>Runtime is not null;}
public static class UiHostLauncher
{
    public static KernelResult<UiHostLaunchInput> NormalizeArguments(IReadOnlyList<string> arguments,string workingDirectory,
        ProjectOpenOrigin origin=ProjectOpenOrigin.CommandLine)
    {
        if(arguments is null||!Enum.IsDefined(origin)||string.IsNullOrWhiteSpace(workingDirectory)||!Path.IsPathFullyQualified(workingDirectory))
            return new(ErrorCode.InvalidArgument,null,"Invalid sender arguments or working directory.");
        try
        {
            var count=arguments.Count;
            if(count>UiHostInputProtocol.MaximumPaths+1)return new(ErrorCode.InvalidArgument,null,"Input batch exceeds the bounded path budget.");
            // Exactly one argument that is a slicer link this program may handle is link input.
            if(count==1&&SlicerLinks.ParseCommandLine(arguments[0]) is not null)
            {
                var link=new UiHostLaunchInput([],origin,arguments[0]);var linkRequest=link.ToRequest(Guid.NewGuid());
                var frozen=UiHostInputProtocol.Freeze(linkRequest,linkRequest.HostGeneration);
                return frozen.IsSuccess?new(ErrorCode.Success,link):new(frozen.ErrorCode,null,frozen.Message);
            }
            var marker=count>0&&arguments[0]=="--";var start=marker?1:0;
            if(count-start>UiHostInputProtocol.MaximumPaths)return new(ErrorCode.InvalidArgument,null,"Input batch exceeds the bounded path budget.");
            var paths=new string[count-start];
            for(var i=start;i<count;i++)
            {
                var path=arguments[i];
                if(!ProjectWorkerProtocol.ValidPath(path))return new(ErrorCode.InvalidArgument,null,"Invalid startup path.");
                if(!marker&&path.StartsWith('-'))return new(ErrorCode.Unsupported,null,"This command-line option is not implemented.");
                if(Uri.TryCreate(path,UriKind.Absolute,out var uri)&&(!uri.IsFile||path.Contains("://",StringComparison.Ordinal)))
                    return new(ErrorCode.Unsupported,null,"This startup protocol is not implemented.");
                if(!ModelFileFormats.IsModelFile(path))
                    return new(ErrorCode.Unsupported,null,"This startup format is not implemented.");
                paths[i-start]=Path.GetFullPath(path,workingDirectory);
            }
            var input=new UiHostLaunchInput(paths,origin);var request=input.ToRequest(Guid.NewGuid());
            var valid=UiHostInputProtocol.Freeze(request,request.HostGeneration);
            return valid.IsSuccess?new(ErrorCode.Success,input):new(valid.ErrorCode,null,valid.Message);
        }
        catch(Exception ex) when(ex is ArgumentException or NotSupportedException or IndexOutOfRangeException or OverflowException)
        {return new(ErrorCode.InvalidArgument,null,ex.Message);}
        catch(IOException ex){return new(ErrorCode.IoError,null,ex.Message);}
    }
    public static Task<KernelResult<UiHostLaunchOutcome>> StartOrForwardAsync(string stateDirectory,string productNamespace,
        WorkerLaunchOptions options,UiHostLaunchInput input,CancellationToken ct=default)
        =>options is null?Task.FromResult(new KernelResult<UiHostLaunchOutcome>(ct.IsCancellationRequested?ErrorCode.Cancelled:ErrorCode.InvalidArgument,null))
            :StartOrForwardAsync(stateDirectory,productNamespace,()=>new KernelResult<WorkerLaunchOptions>(ErrorCode.Success,options),input,ct);
    public static async Task<KernelResult<UiHostLaunchOutcome>> StartOrForwardAsync(string stateDirectory,string productNamespace,
        Func<KernelResult<WorkerLaunchOptions>> optionsFactory,UiHostLaunchInput input,CancellationToken ct=default)
    {
        if(ct.IsCancellationRequested)return new(ErrorCode.Cancelled,null);
        if(optionsFactory is null||input is null)return new(ErrorCode.InvalidArgument,null);
        var validation=input.ToRequest(Guid.NewGuid());
        var valid=UiHostInputProtocol.Freeze(validation,validation.HostGeneration);
        if(!valid.IsSuccess)return new(valid.ErrorCode,null,valid.Message);
        for(var attempt=0;attempt<2;attempt++)
        {
            var factoryInvoked=false;
            var primary=await UiHostRuntime.StartAsync(stateDirectory,productNamespace,()=>
            {factoryInvoked=true;return optionsFactory();},ct).ConfigureAwait(false);
            if(primary.IsSuccess)return new(ErrorCode.Success,new(primary.Value!,input));
            // Only lease contention means another host may accept forwarding.
            // A selected configuration's own Busy error must retain its original identity.
            if(primary.ErrorCode!=ErrorCode.Busy||factoryInvoked)return new(primary.ErrorCode,null,primary.Message);
            var endpoint=UiHostInstanceLease.GetEndpointName(stateDirectory,productNamespace);
            if(!endpoint.IsSuccess)return new(endpoint.ErrorCode,null,endpoint.Message);
            var client=new UiHostPipeClient(endpoint.Value!);
            var hello=await client.HelloAsync(ct).ConfigureAwait(false);
            if(!hello.IsSuccess)
            {
                // The elected host may have exited before opening its listener. Never resend an already accepted request here.
                if(attempt==0&&hello.ErrorCode==ErrorCode.WorkerExited&&!ct.IsCancellationRequested)continue;
                return new(hello.ErrorCode,null,hello.Message);
            }
            var forwarded=await client.OpenAsync(input.ToRequest(hello.Value!.HostGeneration),ct:ct).ConfigureAwait(false);
            return forwarded.IsSuccess?new(ErrorCode.Success,new(null,input,forwarded.Value))
                :new(forwarded.ErrorCode,null,forwarded.Message);
        }
        return new(ErrorCode.WorkerExited,null,"No elected host became available.");
    }
}
