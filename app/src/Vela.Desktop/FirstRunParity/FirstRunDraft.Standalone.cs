using System.Text.Json;
using Vela.Contracts;
namespace Vela.Desktop.FirstRunParity;
public sealed partial class FirstRunDraft
{
    // guide/23 ResponseFilamentResult scans original profile keys by selected short name.
    // It intentionally differs from guide/22's eligible filalist export.
    private IReadOnlyList<string> SubmissionFilaments()
    {
        if(Mode!=FirstRunMode.FilamentsOnly)return SelectedFilaments;
        var shortNames=groups.Where(IsFilamentSelected).Select(g=>g.Name).ToHashSet(StringComparer.Ordinal);
        return Array.AsReadOnly(filaments.Where(f=>shortNames.Contains(f.FullName.Split('@')[0].Trim())).Select(f=>f.FullName).Order(StringComparer.Ordinal).ToArray());
    }
    public KernelResult CancelSelection()
    {
        if(!Mutable().IsSuccess)return new(ErrorCode.Busy);if(Mode==FirstRunMode.Setup)return new(ErrorCode.Unsupported);
        Cancelled=true;return Notify();
    }
    public KernelResult SelectCustomMaterialTab(bool custom)
    {
        if(!Mutable().IsSuccess)return new(ErrorCode.Busy);if(Mode!=FirstRunMode.FilamentsOnly)return new(ErrorCode.Unsupported);
        CustomMaterialTab=custom;return Notify();
    }
    public KernelResult LoadCustomFilaments(JsonElement data)
    {
        if(!Mutable().IsSuccess)return new(ErrorCode.Busy);if(Mode!=FirstRunMode.FilamentsOnly)return new(ErrorCode.Unsupported);
        try
        {
            if(data.ValueKind!=JsonValueKind.Array||data.GetRawText().Length>2*1024*1024)return new(ErrorCode.InvalidArgument);
            var items=data.EnumerateArray().Select(x=>new GuideCustomFilament(x.GetProperty("id").GetString()!,x.GetProperty("name").GetString()!)).ToArray();
            if(items.Any(x=>string.IsNullOrEmpty(x.Id)||x.Id.Length>256||string.IsNullOrEmpty(x.Name)||x.Name.Length>4096)||items.Select(x=>x.Id).Distinct(StringComparer.Ordinal).Count()!=items.Length)return new(ErrorCode.InvalidArgument);
            CustomFilaments=Array.AsReadOnly(items);CustomFilamentsLoaded=true;return Notify();
        }
        catch(Exception ex) when(ex is JsonException or InvalidOperationException or KeyNotFoundException){return new(ErrorCode.InvalidArgument,ex.Message);}
    }
    public KernelResult CreatePrinter()=>new(ErrorCode.Unsupported);
    public KernelResult CheckForNewPrinters()=>new(ErrorCode.Unsupported);
    public KernelResult CreateCustomFilament()=>new(ErrorCode.Unsupported);
    public KernelResult EditCustomFilament(string id)=>new(CustomFilaments.Any(x=>x.Id==id)?ErrorCode.Unsupported:ErrorCode.InvalidArgument);
}
