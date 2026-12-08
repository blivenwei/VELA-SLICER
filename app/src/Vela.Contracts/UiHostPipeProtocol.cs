using System.Text.Json;
using System.Text.Json.Serialization;
namespace Vela.Contracts;
public sealed record UiHostPipeHello(int ProtocolVersion,Guid HostGeneration,bool RoutingReady,bool AcceptingInputs);
public sealed record UiHostPipeReply(int ProtocolVersion,Guid HostGeneration,Guid RequestId,string Kind,
    ErrorCode ErrorCode,Guid? SessionId=null,string? Message=null);
public static class UiHostPipeProtocol
{
    public static JsonSerializerOptions JsonOptions {get;}=CreateOptions();
    private static JsonSerializerOptions CreateOptions()
    {
        var options=new JsonSerializerOptions(WorkerProtocol.JsonOptions){UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow};
        options.MakeReadOnly(populateMissingResolver:true);return options;
    }
    public static KernelResult<UiHostOpenRequest> Decode(string text,Guid generation)
    {
        if(text.Length>UiHostInputProtocol.MaximumMessageCharacters)return new(ErrorCode.InvalidArgument,null,"Frame exceeds budget.");
        try{return UiHostInputProtocol.Freeze(JsonSerializer.Deserialize<UiHostOpenRequest>(text,JsonOptions),generation);}
        catch(JsonException){return new(ErrorCode.InvalidArgument,null,"Invalid input frame.");}
    }
}
