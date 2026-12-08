using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Interactivity;
using Vela.Contracts;
namespace Vela.Desktop.FirstRunParity;

/// <summary>Source-rule Avalonia controls for isolated state/layout tests; final browser raster parity is pending.</summary>
public sealed partial class FirstRunGuideView : UserControl,IDisposable
{
    private readonly FirstRunDraft draft;
    private readonly FirstRunResourceCatalog resources;
    private readonly Dictionary<string,Bitmap> bitmaps=new(StringComparer.Ordinal);
    private string language;
    private FirstRunPage? renderedPage;
    private IReadOnlyList<GuidePrinter>? renderedPrinters;
    private bool refreshing;
    private bool disposed;
    private bool renderedCustom;
    private IReadOnlyList<GuideCustomFilament>? renderedCustomFilaments;
    private WrapPanel? materialItems;
    private TextBlock? materialCount;
    private Button? finish;
    private readonly List<(string Kind,CheckBox All,IReadOnlyList<(string Value,CheckBox Box)> Rows)> filterControls=[];
    public KernelResult? LastActionResult {get;private set;}
    public event Action<Uri>? ExternalLinkRequested;
    public FirstRunGuideView(FirstRunDraft draft,FirstRunResourceCatalog resources,string language)
    {
        this.draft=draft;this.resources=resources;this.language=language;
        Width=820;Height=660;Background=Brushes.White;Foreground=Brush.Parse("#464646");FontSize=14;FontFamily=new("Segoe UI");
        draft.Changed+=Refresh;Refresh();
    }
    public void SetLanguage(string value){if(disposed)return;language=value;renderedPage=null;Refresh();}
    private string T(string tid)=>FirstRunResourceCatalog.Plain(resources.PageText((int)draft.Page,language,tid));
    private void Run(Func<KernelResult> action){if(!disposed)LastActionResult=action();}
    private void Refresh()
    {
        if(disposed)return;
        IsEnabled=!draft.IsSubmitting&&!draft.Completed&&!draft.Cancelled;
        if(renderedPage==draft.Page&&ReferenceEquals(renderedPrinters,draft.Printers)&&draft.Page is FirstRunPage.Printers or FirstRunPage.PrintersOnly&&printerSearchBox is not null)
        {RefreshPrinterBrowser();return;}
        if(renderedPage==draft.Page&&ReferenceEquals(renderedPrinters,draft.Printers)&&draft.Page is FirstRunPage.Filaments or FirstRunPage.FilamentsOnly&&!draft.CustomMaterialTab&&!renderedCustom)
        {RefreshMaterials();RefreshMaterialNotice();return;}
        if(renderedPage==FirstRunPage.FilamentsOnly&&draft.CustomMaterialTab&&renderedCustom&&ReferenceEquals(renderedCustomFilaments,draft.CustomFilaments))return;
        renderedPage=draft.Page;renderedPrinters=draft.Printers;
        renderedCustom=draft.CustomMaterialTab;renderedCustomFilaments=draft.CustomFilaments;
        materialItems=null;materialCount=null;finish=null;filterControls.Clear();printerSearchBox=null;
        var page=draft.Page switch{FirstRunPage.Welcome=>Welcome(),FirstRunPage.Region=>Region(),FirstRunPage.Experience=>Experience(),FirstRunPage.Printers or FirstRunPage.PrintersOnly=>Printers(),_=>Filaments()};
        Content=draft.Mode==FirstRunMode.FilamentsOnly?WithMaterialNotice(page):page;
    }
    private Button ActionButton(string name,string tid,Action action,bool confirm=true)
    {
        var button=new Button{Name=name,Content=T(tid),Height=32,MinWidth=100,FontSize=15,Padding=new Thickness(13,0),Margin=new Thickness(15,0,0,0),
            CornerRadius=new CornerRadius(4),BorderThickness=new Thickness(0),Background=Brush.Parse(confirm?"#FF6B1C":"#DFDFDF"),Foreground=confirm?Brushes.White:Brush.Parse("#262E30")};
        button.Click+=(_,_)=>{if(!disposed)action();};return button;
    }
    private Grid Frame(string title,Control body,IEnumerable<Control> buttons,bool experience=false)
    {
        var footerHeight=experience?660*.12:62;
        // Browser's original percentages are kept as rules; exact native-vs-web flex/raster remains a separate acceptance.
        var root=new Grid{Name="GuidePage",RowDefinitions=new RowDefinitions(experience?"Auto,*,79.2":"79.2,*,62")};
        var heading=new TextBlock{Name="Title",Text=title,FontSize=experience?16:28,LineHeight=experience?24:28,Foreground=Brush.Parse("#FF6B1C"),
            TextAlignment=TextAlignment.Center,TextWrapping=TextWrapping.Wrap,VerticalAlignment=VerticalAlignment.Center,Margin=experience?new Thickness(25,12):new Thickness(96d/25.4*10,0)};
        root.Children.Add(heading);Grid.SetRow(body,1);root.Children.Add(body);
        var footer=new StackPanel{Name="AcceptArea",Orientation=Orientation.Horizontal,Height=footerHeight,Spacing=0,HorizontalAlignment=HorizontalAlignment.Right,
            VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(experience?96d/25.4*10:15,0)};
        foreach(var button in buttons)footer.Children.Add(button);
        if(draft.Mode==FirstRunMode.PrintersOnly)
        {
            var originalButtons=footer.Children.ToArray();footer.Children.Clear();
            var standaloneFooter=new Grid{Name="AcceptArea",ColumnDefinitions=new ColumnDefinitions("Auto,*,Auto,Auto,Auto"),Height=62,Margin=new Thickness(15,0)};
            for(var index=0;index<originalButtons.Length;index++){Grid.SetColumn(originalButtons[index],index==0?0:index+1);standaloneFooter.Children.Add(originalButtons[index]);}
            Grid.SetRow(standaloneFooter,2);root.Children.Add(standaloneFooter);return root;
        }
        Grid.SetRow(footer,2);root.Children.Add(footer);return root;
    }
    private Image Image(string name,string relative,double? width=null)
    {
        var path=resources.AssetPath(relative);if(!bitmaps.TryGetValue(path,out var image)){image=new Bitmap(path);bitmaps.Add(path,image);}
        return new Image{Name=name,Source=image,Width=width??image.PixelSize.Width,Height=width.HasValue?double.NaN:image.PixelSize.Height,Stretch=Stretch.Uniform,HorizontalAlignment=HorizontalAlignment.Center};
    }
    private Control Welcome()
    {
        var stack=new StackPanel{Name="Welcome",Margin=new Thickness(0,82,0,0),HorizontalAlignment=HorizontalAlignment.Stretch};
        stack.Children.Add(Image("SlicerIcon","web/image/logo.png"));
        stack.Children.Add(new TextBlock{Name="Title",Text=T("t1"),Height=96d/25.4*20,FontSize=96d/25.4*6,Foreground=Brush.Parse("#FF6B1C"),TextAlignment=TextAlignment.Center,VerticalAlignment=VerticalAlignment.Center});
        stack.Children.Add(new TextBlock{Name="STip",Text=T("t2"),Height=99,Margin=new Thickness(96d/25.4*20,0),TextAlignment=TextAlignment.Center,TextWrapping=TextWrapping.Wrap});
        var start=ActionButton("StartBtn","t24",()=>Run(draft.Start));start.HorizontalAlignment=HorizontalAlignment.Center;start.Margin=new Thickness(0);stack.Children.Add(start);
        return new ScrollViewer{Content=stack};
    }
    private Control Region()
    {
        var content=new StackPanel{Name="Content",Margin=new Thickness(40,20),HorizontalAlignment=HorizontalAlignment.Center};
        var earth=Image("EarthIcon","web/guide/11/earth.png",100);earth.Margin=new Thickness(0,0,0,20);content.Children.Add(earth);
        var regionPanel=new StackPanel();var ids=new[]{"t48","t49","t60","t61","t62"};
        for(var i=0;i<FirstRunDraft.Regions.Count;i++)
        {
            var region=FirstRunDraft.Regions[i];var selected=region==draft.Region;
            var item=new Button{Name="Region"+i,Content=T(ids[i]),Height=40,Padding=new Thickness(10,0,0,0),CornerRadius=new CornerRadius(0),BorderThickness=new Thickness(0),
                HorizontalContentAlignment=HorizontalAlignment.Center,Background=selected?Brush.Parse("#FF6B1C"):Brushes.White,Foreground=selected?Brushes.White:Foreground};
            item.Click+=(_,_)=>Run(()=>draft.ChooseRegion(region));regionPanel.Children.Add(item);
        }
        content.Children.Add(new Border{Name="RegionList",Width=406,BorderThickness=new Thickness(3),BorderBrush=Brush.Parse("#C7C7C7"),Child=regionPanel});
        return Frame(T("t47"),new ScrollViewer{Content=content},[ActionButton("AcceptBtn","t9",()=>Run(draft.ContinueRegion))]);
    }
    private Control Experience()
    {
        var content=new Grid{Name="Content",RowDefinitions=new RowDefinitions("*,Auto"),Margin=new Thickness(40,20)};
        var policy=new StackPanel();
        foreach(var tid in new[]{"t54","t55","t56","t_566","t_567","t_fork_snaplog"})
        {
            if(tid is "t55" or "t_566")
            {
                var link=new Button{Content=T(tid),Padding=new Thickness(0),Background=Brushes.Transparent,Foreground=Brush.Parse("#FF6B1C"),BorderThickness=new Thickness(0)};
                link.Click+=(_,_)=>ExternalLinkRequested?.Invoke(new Uri(tid=="t55"?(draft.Region=="Chinese Mainland"?"https://www.snapmaker.cn/privacy-policy.html":"https://www.snapmaker.com/privacy-policy"):
                    draft.Region=="Chinese Mainland"?"https://snapmaker.cn/personal-info-export":"https://www.snapmaker.com/personal-info-export"));policy.Children.Add(link);
            }
            else policy.Children.Add(new TextBlock{Text=T(tid),TextWrapping=TextWrapping.Wrap,LineHeight=22,Margin=tid=="t_fork_snaplog"?new Thickness(0,8,0,0):new Thickness(0)});
        }
        var policyBox=new Border{Name="PolicyTxt",BorderThickness=new Thickness(1),BorderBrush=Brush.Parse("#D7D7D7"),Padding=new Thickness(12),MinHeight=200,Child=new ScrollViewer{Content=policy}};content.Children.Add(policyBox);
        var agree=new CheckBox{Name="agreeCheckbox",Content=T("t57")+T("t58"),IsChecked=draft.AgreementChecked,Margin=new Thickness(0,10,0,0)};
        agree.IsCheckedChanged+=(_,_)=>{if(!refreshing)Run(()=>draft.SetAgreement(agree.IsChecked==true));};Grid.SetRow(agree,1);content.Children.Add(agree);
        var join=ActionButton("AcceptBtn","t112",()=>Run(draft.JoinProgram));join.IsEnabled=draft.CanJoinProgram;
        return Frame(T("t6"),content,[ActionButton("PreBtn","t8",()=>Run(draft.Back),false),ActionButton("SkipBtn","t52",()=>Run(draft.SkipProgram),false),join],true);
    }
    private Control Printers()=>PrinterBrowser();
    private Control Filaments()
    {
        if(draft.Mode==FirstRunMode.FilamentsOnly&&draft.CustomMaterialTab)return StandaloneMaterials(CustomFilaments());
        var browser=new Grid{Name="MaterialBrowser",ColumnDefinitions=new ColumnDefinitions("*,*,*"),RowDefinitions=new RowDefinitions("210,*"),Margin=draft.Mode==FirstRunMode.FilamentsOnly?new Thickness(15,15,15,5):new Thickness(40,20)};
        var models=draft.Printers.Where(draft.IsPrinterSelected).Select(p=>p.Model).Distinct(StringComparer.Ordinal).ToArray();
        var types=draft.FilamentGroups.Select(g=>g.Type).Distinct(StringComparer.Ordinal).OrderBy(TypeOrder).ThenBy(x=>x,StringComparer.Ordinal).ToArray();
        var vendors=draft.FilamentGroups.Select(g=>g.Vendor).Distinct(StringComparer.Ordinal).OrderBy(x=>x.Equals("generic",StringComparison.OrdinalIgnoreCase)?0:1).ThenBy(x=>x,StringComparer.Ordinal).ToArray();
        var sets=new[]{("MachineList","model","t15",models),("FilatypeList","type","t16",types),("VendorList","vendor","t17",vendors)};
        for(var i=0;i<sets.Length;i++)
        {
            var set=sets[i];var list=new StackPanel{Name=set.Item1,Margin=new Thickness(8,0)};
            if(draft.Mode==FirstRunMode.FilamentsOnly&&i==0&&models.Length<=1)list.IsVisible=false;
            var all=new CheckBox{Content=T("t11"),IsChecked=set.Item4.All(v=>draft.IsFilterSelected(set.Item2,v))};
            all.IsCheckedChanged+=(_,_)=>{if(!refreshing)foreach(var v in set.Item4)Run(()=>draft.SetFilter(set.Item2,v,all.IsChecked==true));};list.Children.Add(all);
            var rows=new List<(string Value,CheckBox Box)>();
            foreach(var value in set.Item4)
            {
                var v=value;var box=new CheckBox{Content=v,IsChecked=draft.IsFilterSelected(set.Item2,v),Margin=new Thickness(0,1)};
                box.IsCheckedChanged+=(_,_)=>{if(!refreshing)Run(()=>draft.SetFilter(set.Item2,v,box.IsChecked==true));};rows.Add((v,box));list.Children.Add(box);
            }
            filterControls.Add((set.Item2,all,rows.AsReadOnly()));
            var column=new DockPanel();var search=new TextBox{Name=set.Item1+"Search",Watermark=T(set.Item3),FontSize=16,Height=30,Padding=new Thickness(27,2),Background=Brush.Parse("#F4F4F4")};
            search.TextChanged+=(_,_)=>{foreach(var row in rows)row.Box.IsVisible=row.Value.Contains(search.Text??"",StringComparison.OrdinalIgnoreCase);};DockPanel.SetDock(search,Dock.Top);column.Children.Add(search);column.Children.Add(new ScrollViewer{Content=list});
            var border=new Border{BorderThickness=new Thickness(1),BorderBrush=Brush.Parse("#DBDBDB"),Child=column};Grid.SetColumn(border,i);browser.Children.Add(border);
        }
        var bottom=new DockPanel{Name="MaterialListColumn"};var tools=new StackPanel{Orientation=Orientation.Horizontal,Background=Brush.Parse("#F4F4F4"),Height=36};
        var filter=new TextBox{Name="MaterialFilter",Watermark="Filter items",Width=214,Height=30,FontSize=16,Padding=new Thickness(27,2)};
        filter.TextChanged+=(_,_)=>{if(!refreshing)Run(()=>draft.SetSearch(filter.Text??""));};tools.Children.Add(filter);
        var checkedFilter=new ComboBox{Name="filter-tags",Width=28,Height=30,ItemsSource=new[]{"","Checked","Unchecked"},SelectedIndex=0};
        checkedFilter.SelectionChanged+=(_,_)=>{if(!refreshing)Run(()=>draft.SetCheckedFilter(checkedFilter.SelectedIndex==1?true:checkedFilter.SelectedIndex==2?false:null));};tools.Children.Add(checkedFilter);
        materialCount=new TextBlock{Name="MaterialCount",Margin=new Thickness(10,0),VerticalAlignment=VerticalAlignment.Center};tools.Children.Add(materialCount);
        tools.Children.Add(MaterialToolButton("SelectAll","t11",()=>Run(()=>draft.SelectVisible(true))));tools.Children.Add(MaterialToolButton("ClearAll","t12",()=>Run(()=>draft.SelectVisible(false)),false));
        DockPanel.SetDock(tools,Dock.Top);bottom.Children.Add(tools);materialItems=new WrapPanel{Name="ItemBlockArea",Margin=new Thickness(8,0,0,0)};
        bottom.Children.Add(new ScrollViewer{Content=materialItems});Grid.SetRow(bottom,1);Grid.SetColumnSpan(bottom,3);browser.Children.Add(bottom);
        finish=ActionButton("AcceptBtn",draft.Mode==FirstRunMode.FilamentsOnly?"t39":"t25",async()=>LastActionResult=await draft.FinishAsync());finish.IsEnabled=draft.Mode==FirstRunMode.FilamentsOnly?draft.CanConfirm:draft.CanFinish;RefreshMaterials();
        if(draft.Mode==FirstRunMode.FilamentsOnly)return StandaloneMaterials(browser);
        return Frame(T("t14"),browser,[ActionButton("PreBtn","t8",()=>Run(draft.Back),false),finish]);
    }
    private static int TypeOrder(string type)=>Array.IndexOf(new[]{"pla","abs","pet","tpu","pc"},type.ToLowerInvariant()) is var index&&index>=0?index:5;
    private Button MaterialToolButton(string name,string tid,Action action,bool confirm=true)
    {
        var button=ActionButton(name,tid,action,confirm);button.Height=24;button.FontSize=13;button.Padding=new Thickness(11,0);button.CornerRadius=new CornerRadius(12);button.MinWidth=58;button.Margin=new Thickness(10,0,confirm?10:0,0);return button;
    }
    private void RefreshMaterials()
    {
        if(materialItems is null||materialCount is null)return;
        refreshing=true;
        try
        {
            materialItems.Children.Clear();var visible=draft.VisibleFilaments;
            foreach(var filter in filterControls)
            {
                foreach(var row in filter.Rows)row.Box.IsChecked=draft.IsFilterSelected(filter.Kind,row.Value);
                filter.All.IsChecked=filter.Rows.All(row=>draft.IsFilterSelected(filter.Kind,row.Value));
            }
            materialCount.Text=draft.SelectedGroupCount+" / "+draft.FilamentGroups.Count+(visible.Count<draft.FilamentGroups.Count?" ["+visible.Count+"]":"");
            foreach(var group in visible)
            {
                var g=group;var box=new CheckBox{Content=g.Name,IsChecked=draft.IsFilamentSelected(g),Width=(820-80-8)/3d-4,Margin=new Thickness(0,1,4,1)};
                box.IsCheckedChanged+=(_,_)=>{if(!refreshing)Run(()=>draft.SelectFilament(g.Key,box.IsChecked==true));};materialItems.Children.Add(box);
            }
            if(finish is not null)finish.IsEnabled=draft.Mode==FirstRunMode.FilamentsOnly?draft.CanConfirm:draft.CanFinish;
        }
        finally{refreshing=false;}
    }
    public void Dispose()
    {
        if(disposed)return;disposed=true;draft.Changed-=Refresh;IsEnabled=false;Content=null;
        foreach(var bitmap in bitmaps.Values)bitmap.Dispose();bitmaps.Clear();
    }
}
