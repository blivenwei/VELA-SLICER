using System.Text.RegularExpressions;
using Vela.Contracts;
namespace Vela.Desktop.FirstRunParity;
public enum GuidePrinterLayout {CompactList,CompactCover,LargeCover}
public sealed partial class FirstRunDraft
{
    public string PrinterSearch {get;private set;}="";
    public GuidePrinterLayout PrinterLayout {get;private set;}=GuidePrinterLayout.LargeCover;
    public bool PrinterSidebarOpen {get;private set;}
    public string? PrinterScrollVendor {get;private set;}
    public long PrinterScrollRequest {get;private set;}
    public bool EmptyMaterialNotice {get;private set;}
    private bool IsPrinterPage=>Page is FirstRunPage.Printers or FirstRunPage.PrintersOnly;
    public bool CanConfirm=>Mode==FirstRunMode.Setup?CanFinish:
        CommitHandler is not null&&!IsSubmitting&&!Completed&&!Cancelled&&(IsPrinterPage||Page==FirstRunPage.FilamentsOnly&&selectedPrinters.Count>0);
    public IReadOnlyList<GuidePrinter> VisiblePrinters
    {
        get
        {
            var words=Regex.Matches(PrinterSearch,@"\S+").Select(x=>x.Value).ToArray();
            return Array.AsReadOnly(printers.Where(p=>words.All(word=>(p.Name+"\0"+p.Vendor).Contains(word,StringComparison.OrdinalIgnoreCase)))
                .OrderBy(p=>p.Vendor=="Snapmaker"?0:p.Vendor=="Custom"?1:2).ThenBy(p=>p.Vendor,StringComparer.CurrentCulture).ToArray());
        }
    }
    public KernelResult SetPrinterSearch(string value)
    {
        if(!Mutable().IsSuccess)return new(ErrorCode.Busy);if(!IsPrinterPage)return new(ErrorCode.Unsupported);
        if(value is null||value.Length>4096)return new(ErrorCode.InvalidArgument);if(value==PrinterSearch)return new(ErrorCode.Success);
        PrinterSearch=value;return Notify();
    }
    public KernelResult SetPrinterSidebar(bool open)
    {
        if(!Mutable().IsSuccess)return new(ErrorCode.Busy);if(!IsPrinterPage)return new(ErrorCode.Unsupported);
        if(PrinterSidebarOpen==open)return new(ErrorCode.Success);PrinterSidebarOpen=open;return Notify();
    }
    public KernelResult ScrollToPrinterVendor(string vendor)
    {
        if(!Mutable().IsSuccess)return new(ErrorCode.Busy);if(!IsPrinterPage)return new(ErrorCode.Unsupported);
        if(!VisiblePrinters.Any(p=>p.Vendor==vendor))return new(ErrorCode.InvalidArgument);
        PrinterSidebarOpen=false;PrinterScrollVendor=vendor;PrinterScrollRequest++;return Notify();
    }
    public KernelResult SetPrinterLayout(GuidePrinterLayout value,string? visibleVendor=null)
    {
        if(!Mutable().IsSuccess)return new(ErrorCode.Busy);if(!IsPrinterPage)return new(ErrorCode.Unsupported);
        if(!Enum.IsDefined(value)||visibleVendor is not null&&!VisiblePrinters.Any(p=>p.Vendor==visibleVendor))return new(ErrorCode.InvalidArgument);
        if(value==PrinterLayout)return new(ErrorCode.Success);
        PrinterLayout=value;PrinterScrollVendor=visibleVendor??VisiblePrinters.FirstOrDefault()?.Vendor;PrinterScrollRequest++;PrinterSidebarOpen=false;return Notify();
    }
    public KernelResult ToggleVisiblePrinterVendor(string vendor)
    {
        if(!Mutable().IsSuccess)return new(ErrorCode.Busy);if(!IsPrinterPage)return new(ErrorCode.Unsupported);
        var visible=VisiblePrinters.Where(p=>p.Vendor==vendor).ToArray();if(visible.Length==0)return new(ErrorCode.InvalidArgument);
        var select=visible.Any(p=>!IsPrinterSelected(p));foreach(var p in visible){if(select)selectedPrinters.Add(PrinterKey(p));else selectedPrinters.Remove(PrinterKey(p));}
        return Notify();
    }
    public KernelResult DismissMaterialNotice()
    {if(!Mutable().IsSuccess)return new(ErrorCode.Busy);if(Page!=FirstRunPage.FilamentsOnly)return new(ErrorCode.Unsupported);EmptyMaterialNotice=false;return Notify();}
    public KernelResult ChooseNoticeDefaultMaterials()
    {
        if(!Mutable().IsSuccess)return new(ErrorCode.Busy);if(Page!=FirstRunPage.FilamentsOnly)return new(ErrorCode.Unsupported);
        selectedFilaments.Clear();var models=printers.Where(p=>IsPrinterSelected(p)&&filterModels.Contains(p.Model)).ToArray();
        foreach(var group in groups.Where(g=>models.Any(p=>g.Models.Contains(p.Model,StringComparison.Ordinal))))foreach(var name in group.FullNames)selectedFilaments.Add(name);
        EmptyMaterialNotice=false;return Notify();
    }
    public KernelResult HandleGuideEscape()
    {
        if(!Mutable().IsSuccess)return new(ErrorCode.Busy);
        if(IsPrinterPage&&PrinterSidebarOpen)return SetPrinterSidebar(false);
        return Mode==FirstRunMode.Setup?new(ErrorCode.Success):CancelSelection();
    }
}
