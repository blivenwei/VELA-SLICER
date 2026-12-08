using System.Text.Json;
using Vela.Contracts;
namespace Vela.Desktop.FirstRunParity;
public enum FirstRunPage {Welcome=1,Region=11,Experience=3,Printers=21,Filaments=22,FilamentsOnly=23,PrintersOnly=24}
public enum FirstRunMode {Setup,FilamentsOnly,PrintersOnly}
public sealed record GuidePrinter(string Vendor,string Model,string Name,string NozzleDiameter,string SelectedNozzles,string Materials,string Cover);
public sealed record GuideFilament(string FullName,string Vendor,string Type,string Models,bool Selected);
public sealed record GuideFilamentGroup(string Key,string Name,string Vendor,string Type,IReadOnlyList<string> FullNames,string Models);
public sealed record GuideCustomFilament(string Id,string Name);
public sealed record FirstRunSelection(string Region,bool PrivacyUse,IReadOnlyList<GuidePrinter> Printers,IReadOnlyList<string> Filaments,FirstRunMode Mode=FirstRunMode.Setup);
public delegate Task<KernelResult> FirstRunCommitHandler(FirstRunSelection selection,CancellationToken ct);

/// <summary>Local, uncommitted original-guide choices. Success from Commit is required to mark completion.</summary>
public sealed partial class FirstRunDraft
{
    public static IReadOnlyList<string> Regions {get;}=Array.AsReadOnly(new[]{"Asia-Pacific","Chinese Mainland","Europe","North America","Others"});
    private JsonElement? sourceProfile;
    private IReadOnlyList<GuidePrinter> printers=Array.Empty<GuidePrinter>();
    private IReadOnlyList<GuideFilament> filaments=Array.Empty<GuideFilament>();
    private readonly HashSet<string> selectedPrinters=new(StringComparer.Ordinal),selectedFilaments=new(StringComparer.Ordinal);
    private IReadOnlyList<GuideFilamentGroup> groups=Array.Empty<GuideFilamentGroup>();
    private readonly HashSet<string> filterModels=new(StringComparer.Ordinal),filterTypes=new(StringComparer.Ordinal),filterVendors=new(StringComparer.Ordinal);
    public FirstRunDraft():this(FirstRunMode.Setup){}
    public FirstRunDraft(FirstRunMode mode)
    {if(!Enum.IsDefined(mode))throw new ArgumentOutOfRangeException(nameof(mode));Mode=mode;Page=mode switch{FirstRunMode.PrintersOnly=>FirstRunPage.PrintersOnly,FirstRunMode.FilamentsOnly=>FirstRunPage.FilamentsOnly,_=>FirstRunPage.Welcome};}
    public FirstRunMode Mode {get;}
    public FirstRunPage Page {get;private set;}=FirstRunPage.Welcome;
    public string Region {get;private set;}="Asia-Pacific";
    public bool AgreementChecked {get;private set;}
    public bool PrivacyUse {get;private set;}
    public bool Completed {get;private set;}
    public bool IsSubmitting {get;private set;}
    public bool Cancelled {get;private set;}
    public bool CustomMaterialTab {get;private set;}
    public bool CustomFilamentsLoaded {get;private set;}
    public IReadOnlyList<GuideCustomFilament> CustomFilaments {get;private set;}=Array.Empty<GuideCustomFilament>();
    public KernelResult? LastObserverError {get;private set;}
    public FirstRunCommitHandler? CommitHandler {get;set;}
    // Actual program participation remains unsupported. No service or account is contacted.
    public bool CanJoinProgram=>false;
    private bool ValidSubmission=>selectedPrinters.Count>0&&(Mode==FirstRunMode.PrintersOnly?Page==FirstRunPage.PrintersOnly:(Page is FirstRunPage.Filaments or FirstRunPage.FilamentsOnly)&&SelectedGroupCount>0);
    public bool CanFinish=>CommitHandler is not null&&ValidSubmission&&!IsSubmitting&&!Completed&&!Cancelled;
    public IReadOnlyList<GuidePrinter> Printers=>printers;
    public IReadOnlyList<GuideFilamentGroup> FilamentGroups=>groups;
    public IReadOnlyList<string> SelectedFilaments=>Array.AsReadOnly(selectedFilaments.Order(StringComparer.Ordinal).ToArray());
    public int SelectedGroupCount=>groups.Count(g=>g.FullNames.Any(selectedFilaments.Contains));
    public string MaterialSearch {get;private set;}="";
    public bool? CheckedFilter {get;private set;}
    public event Action? Changed;
    private static string PrinterKey(GuidePrinter printer)=>printer.Vendor+"\0"+printer.Model;
    public bool IsPrinterSelected(GuidePrinter printer)=>selectedPrinters.Contains(PrinterKey(printer));
    public bool IsFilamentSelected(GuideFilamentGroup group)=>group.FullNames.Any(selectedFilaments.Contains);
    public bool IsFilterSelected(string kind,string value)=>FilterSet(kind)?.Contains(value)==true;
    private HashSet<string>? FilterSet(string kind)=>kind switch{"model"=>filterModels,"type"=>filterTypes,"vendor"=>filterVendors,_=>null};
    private KernelResult Notify()
    {
        KernelResult result=new(ErrorCode.Success);
        foreach(var observer in Changed?.GetInvocationList()??Array.Empty<Delegate>())
            try{((Action)observer)();}
            catch(Exception ex){result=LastObserverError=new(ErrorCode.InternalError,ex.Message);}
        return result;
    }
    private KernelResult Mutable()=>IsSubmitting||Completed||Cancelled?new(ErrorCode.Busy):new(ErrorCode.Success);
    public KernelResult Start(){if(!Mutable().IsSuccess)return new(ErrorCode.Busy);if(Mode!=FirstRunMode.Setup)return new(ErrorCode.Unsupported);Page=FirstRunPage.Region;return Notify();}
    public KernelResult ChooseRegion(string value)
    {if(!Mutable().IsSuccess)return new(ErrorCode.Busy);if(Mode!=FirstRunMode.Setup)return new(ErrorCode.Unsupported);if(!Regions.Contains(value,StringComparer.Ordinal))return new(ErrorCode.InvalidArgument);Region=value;return Notify();}
    public KernelResult ContinueRegion(){if(!Mutable().IsSuccess)return new(ErrorCode.Busy);if(Mode!=FirstRunMode.Setup)return new(ErrorCode.Unsupported);AgreementChecked=false;Page=FirstRunPage.Experience;return Notify();}
    public KernelResult SetAgreement(bool value){if(!Mutable().IsSuccess)return new(ErrorCode.Busy);if(Mode!=FirstRunMode.Setup)return new(ErrorCode.Unsupported);AgreementChecked=value;return Notify();}
    public KernelResult JoinProgram()=>!AgreementChecked?new(ErrorCode.InvalidArgument):new(ErrorCode.Unsupported);
    public KernelResult SkipProgram(){if(!Mutable().IsSuccess)return new(ErrorCode.Busy);if(Mode!=FirstRunMode.Setup)return new(ErrorCode.Unsupported);PrivacyUse=false;Page=FirstRunPage.Printers;return Notify();}
    public KernelResult Back()
    {
        if(!Mutable().IsSuccess)return new(ErrorCode.Busy);
        if(Mode!=FirstRunMode.Setup)return new(ErrorCode.Unsupported);
        Page=Page switch{FirstRunPage.Region=>FirstRunPage.Welcome,FirstRunPage.Experience=>FirstRunPage.Region,
            FirstRunPage.Printers=>FirstRunPage.Welcome,FirstRunPage.Filaments=>printers.Count==1?FirstRunPage.Welcome:FirstRunPage.Printers,_=>FirstRunPage.Welcome};return Notify();
    }
    public KernelResult LoadProfile(JsonElement profile)
    {
        if(!Mutable().IsSuccess)return new(ErrorCode.Busy);
        try
        {
            if(profile.ValueKind!=JsonValueKind.Object||profile.GetRawText().Length>4*1024*1024)return new(ErrorCode.InvalidArgument);
            var parsedPrinters=profile.GetProperty("model").EnumerateArray().Select(p=>new GuidePrinter(p.GetProperty("vendor").GetString()!,p.GetProperty("model").GetString()!,
                p.TryGetProperty("name",out var n)?n.GetString()!:p.GetProperty("model").GetString()!,p.GetProperty("nozzle_diameter").GetString()!,
                p.GetProperty("nozzle_selected").GetString()!,p.TryGetProperty("materials",out var m)?m.ValueKind==JsonValueKind.Array?string.Join(';',m.EnumerateArray().Select(x=>x.GetString())):m.GetString()??"":"",
                p.TryGetProperty("cover",out var c)?c.GetString()??"":"")).ToArray();
            if(parsedPrinters.Any(p=>string.IsNullOrEmpty(p.Vendor)||string.IsNullOrEmpty(p.Model)||string.IsNullOrEmpty(p.NozzleDiameter)||p.SelectedNozzles is null||p.Name is null)||parsedPrinters.Select(PrinterKey).Distinct(StringComparer.Ordinal).Count()!=parsedPrinters.Length)return new(ErrorCode.InvalidArgument);
            var parsedFilaments=profile.GetProperty("filament").EnumerateObject().Select(p=>new GuideFilament(p.Name,p.Value.GetProperty("vendor").GetString()!,p.Value.GetProperty("type").GetString()!,p.Value.GetProperty("models").GetString()!,p.Value.GetProperty("selected").GetInt32()!=0)).ToArray();
            if(parsedFilaments.Any(f=>string.IsNullOrEmpty(f.FullName)||string.IsNullOrEmpty(f.Vendor)||string.IsNullOrEmpty(f.Type)||f.Models is null)||profile.GetProperty("filament").EnumerateObject().Any(f=>f.Value.GetProperty("selected").GetInt32() is not(0 or 1)))return new(ErrorCode.InvalidArgument);
            var region=profile.TryGetProperty("region",out var r)&&Regions.Contains(r.GetString()??"",StringComparer.Ordinal)?r.GetString()!:"Asia-Pacific";
            sourceProfile=profile.Clone();printers=Array.AsReadOnly(parsedPrinters);filaments=Array.AsReadOnly(parsedFilaments);Region=region;
            selectedPrinters.Clear();foreach(var p in printers.Where(p=>p.SelectedNozzles!=""))selectedPrinters.Add(PrinterKey(p));
            selectedFilaments.Clear();foreach(var f in filaments.Where(f=>f.Selected))selectedFilaments.Add(f.FullName);RebuildGroups();return Notify();
        }
        catch(Exception ex) when(ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException){return new(ErrorCode.InvalidArgument,ex.Message);}
    }
    public KernelResult SelectPrinter(string vendor,string model,bool value)
    {
        if(!Mutable().IsSuccess)return new(ErrorCode.Busy);if(Mode==FirstRunMode.FilamentsOnly)return new(ErrorCode.Unsupported);var p=printers.FirstOrDefault(p=>p.Vendor==vendor&&p.Model==model);if(p is null)return new(ErrorCode.InvalidArgument);
        if(value)selectedPrinters.Add(PrinterKey(p));else selectedPrinters.Remove(PrinterKey(p));return Notify();
    }
    public KernelResult ReplaceSelectedModels(IReadOnlyList<string> models)
    {
        if(!Mutable().IsSuccess)return new(ErrorCode.Busy);
        if(Mode==FirstRunMode.FilamentsOnly)return new(ErrorCode.Unsupported);
        if(models.Count==0||models.Any(name=>printers.Count(p=>p.Model==name)!=1))return new(ErrorCode.InvalidArgument);
        selectedPrinters.Clear();foreach(var name in models)selectedPrinters.Add(PrinterKey(printers.Single(p=>p.Model==name)));
        return Mode==FirstRunMode.PrintersOnly?Notify():ContinuePrinters();
    }
    public KernelResult ReplaceSelectedFilaments(IReadOnlyList<string> fullNames)
    {
        if(!Mutable().IsSuccess)return new(ErrorCode.Busy);
        var available=(Mode==FirstRunMode.FilamentsOnly?filaments.Select(f=>f.FullName):groups.SelectMany(g=>g.FullNames)).ToHashSet(StringComparer.Ordinal);
        if(fullNames.Count==0||fullNames.Any(name=>!available.Contains(name)))return new(ErrorCode.InvalidArgument);
        selectedFilaments.Clear();foreach(var name in fullNames)selectedFilaments.Add(name);return Notify();
    }
    public KernelResult ContinuePrinters()
    {
        if(!Mutable().IsSuccess)return new(ErrorCode.Busy);if(Mode!=FirstRunMode.Setup)return new(ErrorCode.Unsupported);if(selectedPrinters.Count==0)return new(ErrorCode.InvalidArgument);
        foreach(var p in printers.Where(IsPrinterSelected))foreach(var name in p.Materials.Split(';',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries))
            if(filaments.Any(f=>f.FullName==name))selectedFilaments.Add(name);
        RebuildGroups();Page=FirstRunPage.Filaments;return Notify();
    }
    private IEnumerable<string> PrinterTokens(GuidePrinter p)=>(Mode==FirstRunMode.FilamentsOnly?p.SelectedNozzles:p.NozzleDiameter).Split(';',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries).Select(n=>"["+p.Model+"++"+n+"]");
    private void RebuildGroups()
    {
        if(Mode==FirstRunMode.PrintersOnly){groups=Array.Empty<GuideFilamentGroup>();return;}
        var selected=printers.Where(IsPrinterSelected).ToArray();
        var eligible=filaments.Where(f=>(Mode!=FirstRunMode.FilamentsOnly&&f.Models=="")||selected.Any(p=>PrinterTokens(p).Any(token=>f.Models.Contains(token,StringComparison.Ordinal))));
        groups=Array.AsReadOnly(eligible.OrderBy(f=>f.Vendor.Equals("generic",StringComparison.OrdinalIgnoreCase)?0:1)
            .GroupBy(f=>(f.Vendor,f.Type,Name:f.FullName.Split('@')[0].Trim())).Select(g=>new GuideFilamentGroup(g.Key.Vendor+"\0"+g.Key.Type+"\0"+g.Key.Name,g.Key.Name,g.Key.Vendor,g.Key.Type,Array.AsReadOnly(g.Select(f=>f.FullName).ToArray()),string.Join(';',g.Select(f=>f.Models)))).ToArray());
        // Original grouped checkbox exports its entire filalist, including aliases initially unselected.
        foreach(var group in groups)if(group.FullNames.Any(selectedFilaments.Contains))foreach(var fullName in group.FullNames)selectedFilaments.Add(fullName);
        var listed=groups.SelectMany(g=>g.FullNames).ToHashSet(StringComparer.Ordinal);selectedFilaments.RemoveWhere(name=>!listed.Contains(name));
        // guide/22/common.js ChooseDefaultFilament compares short default names if no group was selected.
        if(selectedFilaments.Count==0)
        {
            var defaults=selected.SelectMany(p=>p.Materials.Split(';',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries)).Select(n=>n.Split('@')[0].Trim()).ToHashSet(StringComparer.Ordinal);
            foreach(var group in groups.Where(g=>Mode==FirstRunMode.FilamentsOnly?selected.Any(p=>g.Models.Contains(p.Model,StringComparison.Ordinal)):defaults.Contains(g.Name)))foreach(var fullName in group.FullNames)selectedFilaments.Add(fullName);
        }
        filterModels.Clear();filterTypes.Clear();filterVendors.Clear();foreach(var p in selected)filterModels.Add(p.Model);foreach(var g in groups){filterTypes.Add(g.Type);filterVendors.Add(g.Vendor);}
        MaterialSearch="";CheckedFilter=null;
    }
    public IReadOnlyList<GuideFilamentGroup> VisibleFilaments=>Array.AsReadOnly(groups.Where(g=>
        filterTypes.Contains(g.Type)&&filterVendors.Contains(g.Vendor)&&
        (g.Models==""||printers.Where(p=>IsPrinterSelected(p)&&filterModels.Contains(p.Model)).Any(p=>PrinterTokens(p).Any(t=>g.Models.Contains(t,StringComparison.Ordinal))))&&
        g.Name.Contains(MaterialSearch.Trim(),StringComparison.OrdinalIgnoreCase)&&(!CheckedFilter.HasValue||IsFilamentSelected(g)==CheckedFilter.Value)).ToArray());
    public KernelResult SetFilter(string kind,string value,bool selected)
    {if(!Mutable().IsSuccess)return new(ErrorCode.Busy);var set=FilterSet(kind);if(set is null)return new(ErrorCode.InvalidArgument);if(selected)set.Add(value);else set.Remove(value);return Notify();}
    public KernelResult SetSearch(string value){if(!Mutable().IsSuccess)return new(ErrorCode.Busy);MaterialSearch=value;return Notify();}
    public KernelResult SetCheckedFilter(bool? value){if(!Mutable().IsSuccess)return new(ErrorCode.Busy);CheckedFilter=value;return Notify();}
    public KernelResult SelectFilament(string key,bool value)
    {if(!Mutable().IsSuccess)return new(ErrorCode.Busy);var g=groups.FirstOrDefault(g=>g.Key==key);if(g is null)return new(ErrorCode.InvalidArgument);foreach(var f in g.FullNames){if(value)selectedFilaments.Add(f);else selectedFilaments.Remove(f);}return Notify();}
    public KernelResult SelectVisible(bool value)
    {if(!Mutable().IsSuccess)return new(ErrorCode.Busy);foreach(var g in VisibleFilaments)foreach(var f in g.FullNames){if(value)selectedFilaments.Add(f);else selectedFilaments.Remove(f);}return Notify();}
    public async Task<KernelResult> FinishAsync(CancellationToken ct=default)
    {
        if(!Mutable().IsSuccess)return new(ErrorCode.Busy);if(ct.IsCancellationRequested)return new(ErrorCode.Cancelled);
        if(!ValidSubmission)
        {
            if(Page==FirstRunPage.FilamentsOnly&&selectedPrinters.Count>0&&SelectedGroupCount==0){EmptyMaterialNotice=true;var notified=Notify();if(!notified.IsSuccess)return notified;}
            return new(ErrorCode.InvalidArgument);
        }
        if(CommitHandler is not { } commit)return new(ErrorCode.Unsupported);
        IsSubmitting=true;LastObserverError=null;
        try
        {
            Changed?.Invoke();
            var chosen=printers.Where(IsPrinterSelected).Select(p=>Mode==FirstRunMode.FilamentsOnly?p:p with{SelectedNozzles=p.NozzleDiameter}).ToArray();
            var selection=new FirstRunSelection(Region,PrivacyUse,Array.AsReadOnly(chosen),SubmissionFilaments(),Mode);
            var result=await commit(selection,ct);if(result.IsSuccess)Completed=true;return result;
        }
        catch(OperationCanceledException){return new(ErrorCode.Cancelled);}
        catch(Exception ex){return new(ErrorCode.InternalError,ex.Message);}
        finally
        {
            IsSubmitting=false;
            // A completed native commit cannot be reversed by a local refresh failure.
            // Notify remaining observers independently so one failed view does not strand another.
            foreach(var observer in Changed?.GetInvocationList()??Array.Empty<Delegate>())
                try{((Action)observer)();}
                catch(Exception ex){LastObserverError=new(ErrorCode.InternalError,ex.Message);}
        }
    }
    public JsonElement ProfileResponse()
    {
        if(sourceProfile is not { } profile)return JsonSerializer.SerializeToElement(new{model=Array.Empty<object>(),filament=new Dictionary<string,object>(),region=Region});
        var copy=System.Text.Json.Nodes.JsonNode.Parse(profile.GetRawText())!;copy["region"]=Region;
        var model=copy["model"]!.AsArray();for(var i=0;i<printers.Count;i++)model[i]!["nozzle_selected"]=IsPrinterSelected(printers[i])?(Mode==FirstRunMode.FilamentsOnly?printers[i].SelectedNozzles:printers[i].NozzleDiameter):"";
        foreach(var f in copy["filament"]!.AsObject())f.Value!["selected"]=selectedFilaments.Contains(f.Key)?1:0;
        return JsonSerializer.SerializeToElement(copy);
    }
}
