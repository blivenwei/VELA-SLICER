using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Vela.Contracts;
namespace Vela.Desktop.PrepareParity;
public enum LegacyBedLabelPage { PlateProcess, PlateDialog, Sidebar }
public sealed record BedLabelPresentationBinding(Guid SessionId,Guid ContentKey,long SceneRevision,string ConfigurationSha256,string Locale,string? SelectedPresetName=null);
public sealed record BedLabelPresentation(string RawValue,string SourceMsgid,string? GettextContext,string Text,bool IsRawFallback,string FallbackReason,BedLabelPresentationBinding Binding)
{ public bool IsReadOnly=>true; public bool CanEdit=>false; public bool CanSlice=>false; public bool HasValidationAuthority=>false; }
public static class BedLabelPresentationProjector
{
 public static KernelResult<BedLabelPresentation> Project(ReadOnlyMemory<byte> acceptedConfigUtf8,BedLabelPresentationBinding binding,BedLabelPresentationBinding expected,string? selectedPresetName,LegacyBedLabelPage page,Func<string,string?,string> gettext)
 {
  if(binding!=expected||selectedPresetName!=binding.SelectedPresetName)return new(ErrorCode.ProtocolMismatch,null,"Presentation source identity/config/locale/preset changed.");
  if(binding.SessionId==Guid.Empty||binding.ContentKey==Guid.Empty||binding.SceneRevision<0||string.IsNullOrWhiteSpace(binding.Locale)||acceptedConfigUtf8.Length is 0 or >4194304||!Enum.IsDefined(page)||gettext is null)return new(ErrorCode.InvalidArgument,null,"Invalid readonly presentation context.");
  if(Convert.ToHexString(SHA256.HashData(acceptedConfigUtf8.Span)).ToLowerInvariant()!=binding.ConfigurationSha256)return new(ErrorCode.ProtocolMismatch,null,"Presentation config digest mismatch.");
  try {
   using var json=JsonDocument.Parse(acceptedConfigUtf8,new JsonDocumentOptions{MaxDepth=64});var root=json.RootElement;
   if(root.ValueKind!=JsonValueKind.Object)return new(ErrorCode.ProtocolMismatch,null,"Config must be object.");
   var unique=new HashSet<string>(StringComparer.Ordinal);foreach(var p in root.EnumerateObject())if(!unique.Add(p.Name))return new(ErrorCode.ProtocolMismatch,null,"Duplicate configuration key.");
   if(!root.TryGetProperty("curr_bed_type",out var value)||value.ValueKind!=JsonValueKind.String)return new(ErrorCode.Unsupported,null,"Native serialized bed value unavailable.");
   var raw=value.GetString()!;
   KernelResult<BedLabelPresentation> Fallback(string why)=>new(ErrorCode.Success,new(raw,raw,null,raw,true,why,binding));
   if(raw=="Default Plate" && page==LegacyBedLabelPage.PlateDialog)return new(ErrorCode.Success,new(raw,"Same as Global Plate Type",null,gettext("Same as Global Plate Type",null),false,"",binding));
   var hasModel=root.TryGetProperty("printer_model",out var model)&&model.ValueKind==JsonValueKind.String&&!string.IsNullOrWhiteSpace(model.GetString());
   // Display-only reproduction of old label selection. This never grants a machine capability.
   bool presetU1=page==LegacyBedLabelPage.PlateProcess && selectedPresetName?.Contains("Snapmaker U1",StringComparison.OrdinalIgnoreCase)==true;
   if(!hasModel&&!presetU1)return Fallback("Native printer presentation context unavailable.");
   bool u1=presetU1 || hasModel&&model.GetString()!.Contains("Snapmaker",StringComparison.OrdinalIgnoreCase)&&model.GetString()!.Contains("U1",StringComparison.OrdinalIgnoreCase);
   bool multi=false;
   if(u1){
    if(!root.TryGetProperty("support_multi_bed_types",out var support))return Fallback("Native effective support_multi_bed_types unavailable; no client default inserted.");
    if(support.ValueKind is JsonValueKind.True or JsonValueKind.False)multi=support.GetBoolean();
    else if(support.ValueKind==JsonValueKind.String && support.GetString() is "0" or "1")multi=support.GetString()=="1";
    else return Fallback("Unknown native support_multi_bed_types representation.");
   }
   string? Generic()=>raw switch{"Cool Plate"=>"Smooth Cool Plate","Engineering Plate"=>"Engineering Plate","High Temp Plate"=>"Smooth High Temp Plate","Textured PEI Plate"=>"Textured PEI Plate","Textured Cool Plate"=>"Textured Cool Plate","Supertack Plate"=>"Cool Plate (SuperTack)",_=>null};
   string? U1()=>raw switch{"High Temp Plate"=>"Smooth PEI Plate","Textured PEI Plate"=>"Textured PEI Plate","Graphic Effect Plate"=>"Graphic Effect Plate",_=>null};
   string? Extended()=>raw switch{"Cool Plate"=>"Smooth Cool Plate","Engineering Plate"=>"Engineering Plate","High Temp Plate"=>"Smooth PEI Plate","Textured PEI Plate"=>"Textured PEI Plate","Textured Cool Plate"=>"Textured Cool Plate","Supertack Plate"=>"Cool Steel Plate","Graphic Effect Plate"=>"Graphic Effect Plate",_=>null};
   string? source=u1?(multi?Extended():U1()):Generic();
   if(page==LegacyBedLabelPage.PlateDialog)source??=Generic()??Extended()??U1();
   if(raw=="Default Plate"&&page==LegacyBedLabelPage.PlateProcess)source="Default";
   if(source is null)return Fallback("Native value absent from the selected legacy presentation label set.");
   return new(ErrorCode.Success,new(raw,source,null,gettext(source,null),false,"",binding));
  }catch(JsonException ex){return new(ErrorCode.ProtocolMismatch,null,ex.Message);}
 }
}
