using System.Text.Json;
using Avalonia.Controls;
using Vela.Contracts;
namespace Vela.Desktop.FirstRunParity;

/// <summary>Platform adapter contract. The implementation must disable unavailable original page actions.
/// No concrete WebView is installed by this module. Origin must be the actual document, not message input.</summary>
public interface IFirstRunWebPageHost : IAsyncDisposable
{
    Control View {get;}
    Task<KernelResult> NavigateAsync(Uri originalGuideUri,CancellationToken ct=default);
    Task<KernelResult> HandleStudioAsync(JsonElement response,CancellationToken ct=default);
    Task<KernelResult> ConfigureActionsAsync(FirstRunPage page,bool canJoin,bool canFinish,CancellationToken ct=default);
}

/// <summary>Restricted original GuideFrame commands. No file, device, login, upload or arbitrary-script actions.</summary>
public sealed class FirstRunGuideBridge(FirstRunDraft draft,FirstRunResourceCatalog resources)
{
    public const int MaximumMessageCharacters=128*1024;
    public JsonElement ProfileLoadedMessage()=>JsonSerializer.SerializeToElement(new{command="userguide_profile_load_finish",sequence_id="10001"});
    public async Task<KernelResult<JsonElement?>> HandleMessageAsync(Uri documentUri,string message,CancellationToken ct=default)
    {
        if(ct.IsCancellationRequested)return new(ErrorCode.Cancelled,null);
        if(documentUri is null||message is null||message.Length>MaximumMessageCharacters)return new(ErrorCode.InvalidArgument,null);
        try
        {
            if(!resources.IsTrustedGuideDocument(documentUri))return new(ErrorCode.InvalidArgument,null,"Untrusted guide document.");
            using var document=JsonDocument.Parse(message);var json=document.RootElement;
            if(json.ValueKind!=JsonValueKind.Object)return new(ErrorCode.InvalidArgument,null);
            var command=json.GetProperty("command").GetString();var page=new DirectoryInfo(Path.GetDirectoryName(documentUri.LocalPath)!).Name;
            if(command=="request_userguide_profile")
                return new(ErrorCode.Success,JsonSerializer.SerializeToElement(new{command="response_userguide_profile",sequence_id="10001",response=draft.ProfileResponse()}));
            if(command=="request_custom_filaments"&&page=="23"&&draft.Mode==FirstRunMode.FilamentsOnly)
                return draft.CustomFilamentsLoaded?new(ErrorCode.Success,JsonSerializer.SerializeToElement(new{command="update_custom_filaments",sequence_id="2000",data=draft.CustomFilaments.Select(x=>new{id=x.Id,name=x.Name})})):new(ErrorCode.Unsupported,null);
            KernelResult result;
            switch(command)
            {
                case "save_region" when page=="11":
                    result=draft.ChooseRegion(json.GetProperty("region").GetString()!);if(result.IsSuccess)result=draft.ContinueRegion();break;
                case "user_private_choice" when page=="3":
                    var action=json.GetProperty("data").GetProperty("action").GetString();
                    result=action=="refuse"?draft.SkipProgram():action=="agree"?new(ErrorCode.Unsupported):new(ErrorCode.InvalidArgument);break;
                case "save_userguide_models" when (page=="21"&&draft.Mode==FirstRunMode.Setup)||(page=="24"&&draft.Mode==FirstRunMode.PrintersOnly):
                    var modelData=json.GetProperty("data");
                    var choices=modelData.ValueKind==JsonValueKind.Object?modelData.EnumerateObject().Select(p=>
                    {var model=p.Value.GetProperty("model").GetString();if(model!=p.Name)throw new JsonException("Model key does not match original model identity.");return model!;}).ToArray():modelData.EnumerateArray().Select(p=>p.GetProperty("model").GetString()!).ToArray();
                    result=draft.ReplaceSelectedModels(choices);break;
                case "save_userguide_filaments" when (page=="22"&&draft.Mode==FirstRunMode.Setup)||(page=="23"&&draft.Mode==FirstRunMode.FilamentsOnly):
                    result=draft.ReplaceSelectedFilaments(json.GetProperty("data").GetProperty("filament").EnumerateArray().Select(x=>x.GetString()!).ToArray());break;
                case "user_guide_finish" when (page=="22"&&draft.Mode==FirstRunMode.Setup)||(page=="23"&&draft.Mode==FirstRunMode.FilamentsOnly)||(page=="24"&&draft.Mode==FirstRunMode.PrintersOnly):
                    if(json.GetProperty("data").GetProperty("action").GetString()!="finish")return new(ErrorCode.InvalidArgument,null);
                    result=await draft.FinishAsync(ct);break;
                case "user_guide_cancel" when (page=="23"&&draft.Mode==FirstRunMode.FilamentsOnly)||(page=="24"&&draft.Mode==FirstRunMode.PrintersOnly):
                    result=draft.CancelSelection();break;
                default:return new(ErrorCode.Unsupported,null);
            }
            return new(result.ErrorCode,null,result.Message);
        }
        catch(Exception ex) when(ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or ArgumentException)
        {return new(ErrorCode.InvalidArgument,null,ex.Message);}
    }
}
