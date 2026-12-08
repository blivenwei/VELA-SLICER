using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
namespace Vela.Desktop.FirstRunParity;
public sealed partial class FirstRunGuideView
{
    private TextBox? printerSearchBox;
    private ScrollViewer? printerScroll;
    private StackPanel? printerItems,sidebarItems;
    private Grid? sidebarOverlay;
    private readonly Dictionary<string,Control> vendorBlocks=new(StringComparer.Ordinal);
    private readonly Dictionary<GuidePrinterLayout,Button> layoutButtons=[];
    private long lastPrinterScrollRequest=-1;
    private Control PrinterBrowser()
    {
        printerItems=new StackPanel{Name="PrinterVendors"};printerScroll=new ScrollViewer{Name="Content",Margin=new Thickness(20,0,10,0),Content=printerItems};
        Control page;
        if(draft.Mode==FirstRunMode.PrintersOnly)
        {
            finish=ActionButton("AcceptBtn","t39",async()=>LastActionResult=await draft.FinishAsync());finish.IsEnabled=draft.CanConfirm;
            var create=UnavailableButton("CreateBtn","Create",draft.CreatePrinter);create.Margin=new Thickness(0);create.HorizontalAlignment=HorizontalAlignment.Left;
            page=Frame(T("t10"),printerScroll,[create,UnavailableButton("CheckNewPrintersBtn","Check for new printers",draft.CheckForNewPrinters),finish,ActionButton("PreBtn","t38",()=>Run(draft.CancelSelection),false)]);
        }
        else page=Frame(T("t10"),printerScroll,[ActionButton("PreBtn","t8",()=>Run(draft.Back),false),ActionButton("AcceptBtn","t9",()=>Run(draft.ContinuePrinters))]);
        var root=new Grid{Name="PrinterBrowser"};root.Children.Add(page);
        var toolbar=new Canvas{Height=62,VerticalAlignment=VerticalAlignment.Top};
        var sidebarButton=IconButton("SidebarBtn","sidebar",9);sidebarButton.Click+=(_,_)=>Run(()=>draft.SetPrinterSidebar(true));Canvas.SetLeft(sidebarButton,20);Canvas.SetTop(sidebarButton,14);toolbar.Children.Add(sidebarButton);
        var searchRoot=new Grid{Width=34,Height=34};printerSearchBox=new TextBox{Name="searchTerm",Watermark="Search...",Text=draft.PrinterSearch,FontSize=14,Height=34,Padding=new Thickness(33,4,5,4),CornerRadius=new CornerRadius(6)};
        printerSearchBox.TextChanged+=(_,_)=>{if(!refreshing)Run(()=>draft.SetPrinterSearch(printerSearchBox.Text??""));UpdateSearchWidth(searchRoot);};
        printerSearchBox.GotFocus+=(_,_)=>UpdateSearchWidth(searchRoot);printerSearchBox.LostFocus+=(_,_)=>UpdateSearchWidth(searchRoot);
        searchRoot.Children.Add(printerSearchBox);var searchIcon=OriginalGuideIcons.Create(resources,"search",Brush.Parse("#7C8282"));searchIcon.HorizontalAlignment=HorizontalAlignment.Left;searchIcon.Margin=new Thickness(9,9,0,0);searchIcon.IsHitTestVisible=false;searchRoot.Children.Add(searchIcon);
        Canvas.SetLeft(searchRoot,66);Canvas.SetTop(searchRoot,14);toolbar.Children.Add(searchRoot);UpdateSearchWidth(searchRoot);
        var layouts=new StackPanel{Name="LayoutSelector",Orientation=Orientation.Horizontal,Spacing=2};layoutButtons.Clear();
        foreach(var item in new[]{(GuidePrinterLayout.CompactList,"compact-list","layout-list"),(GuidePrinterLayout.CompactCover,"compact-cover","layout-compact"),(GuidePrinterLayout.LargeCover,"large-cover","layout-cover")})
        {
            var value=item.Item1;var button=IconButton(item.Item2,item.Item3,7);button.Click+=(_,_)=>Run(()=>draft.SetPrinterLayout(value,FirstVisibleVendor()));layoutButtons.Add(value,button);layouts.Children.Add(button);
        }
        var layoutBorder=new Border{Padding=new Thickness(2),CornerRadius=new CornerRadius(6),Background=Brush.Parse("#F0F0F0"),Child=layouts};Canvas.SetRight(layoutBorder,21);Canvas.SetTop(layoutBorder,14);toolbar.Children.Add(layoutBorder);root.Children.Add(toolbar);
        sidebarItems=new StackPanel{Name="SidebarVendors"};var sidebarContent=new StackPanel{Margin=new Thickness(0,15,0,0)};sidebarContent.Children.Add(new TextBlock{Text="Vendors",FontSize=17,LineHeight=17,FontWeight=FontWeight.SemiBold,Margin=new Thickness(20,0,0,5)});sidebarContent.Children.Add(sidebarItems);
        sidebarOverlay=new Grid{Name="SidebarContainer",ColumnDefinitions=new ColumnDefinitions("220,*"),Background=new SolidColorBrush(Colors.Black,.3),IsVisible=draft.PrinterSidebarOpen};
        sidebarOverlay.Children.Add(new Border{Name="Sidebar",Width=220,Background=Brushes.White,Child=new ScrollViewer{Content=sidebarContent}});
        var back=new Button{Name="SidebarBack",Background=Brushes.Transparent,BorderThickness=new Thickness(0),Padding=new Thickness(0),HorizontalAlignment=HorizontalAlignment.Stretch,VerticalAlignment=VerticalAlignment.Stretch};back.Click+=(_,_)=>Run(()=>draft.SetPrinterSidebar(false));Grid.SetColumn(back,1);sidebarOverlay.Children.Add(back);root.Children.Add(sidebarOverlay);
        RefreshPrinterBrowser();return root;
    }
    private Button IconButton(string name,string icon,double padding)=>new(){Name=name,Content=OriginalGuideIcons.Create(resources,icon,Brush.Parse("#7C8282")),Padding=new Thickness(padding),CornerRadius=new CornerRadius(4),BorderThickness=new Thickness(0),Background=Brush.Parse("#DFDFDF")};
    private void UpdateSearchWidth(Grid container)=>container.Width=printerSearchBox?.IsFocused==true||!string.IsNullOrEmpty(draft.PrinterSearch)?820-194:34;
    private string? FirstVisibleVendor()=>vendorBlocks.FirstOrDefault(x=>x.Value.Bounds.Bottom-(printerScroll?.Offset.Y??0)>=-1).Key;
    private void RefreshPrinterBrowser()
    {
        if(printerItems is null||sidebarItems is null||printerScroll is null||printerSearchBox is null)return;
        refreshing=true;
        try
        {
            if(printerSearchBox.Text!=draft.PrinterSearch)printerSearchBox.Text=draft.PrinterSearch;
            printerItems.Children.Clear();sidebarItems.Children.Clear();vendorBlocks.Clear();
            var vendors=draft.VisiblePrinters.GroupBy(p=>p.Vendor).ToArray();
            foreach(var vendor in vendors)
            {
                var id=vendor.Key;var printers=vendor.ToArray();var block=new StackPanel{Name="OneVendorBlock",Margin=new Thickness(0,0,0,draft.PrinterLayout==GuidePrinterLayout.LargeCover?7:15)};
                var banner=new Grid{Name="BlockBanner",ColumnDefinitions=new ColumnDefinitions("*,Auto")};banner.Children.Add(new TextBlock{Text=id switch{"BBL"=>"Bambu Lab","Custom"=>"Custom Printer","Other"=>"Orca colosseum",_=>id},FontSize=17,LineHeight=30,FontWeight=FontWeight.SemiBold,Margin=new Thickness(10,0)});
                var selected=printers.Count(draft.IsPrinterSelected);var toggle=new CheckBox{Name="VendorCheckbox",Content=selected+" / "+printers.Length,IsThreeState=true,IsChecked=selected==0?false:selected==printers.Length?true:null,Margin=new Thickness(0,0,5,0)};
                toggle.IsCheckedChanged+=(_,_)=>{if(!refreshing)Run(()=>draft.ToggleVisiblePrinterVendor(id));};Grid.SetColumn(toggle,1);banner.Children.Add(toggle);block.Children.Add(new Border{Background=Brush.Parse("#F4F4F4"),BorderBrush=Brush.Parse("#FF6B1C"),BorderThickness=new Thickness(0,0,0,2),Child=banner});
                var grid=new UniformGrid{Name="PrinterArea",Columns=draft.PrinterLayout==GuidePrinterLayout.CompactCover?3:4,Margin=new Thickness(0,7)};
                foreach(var p in printers)grid.Children.Add(PrinterCard(p));block.Children.Add(grid);printerItems.Children.Add(block);vendorBlocks.Add(id,block);
                var jump=new Button{Name="SidebarItem",Content=id,Padding=new Thickness(20,2,10,2),Background=Brushes.Transparent,BorderBrush=Brushes.Transparent,BorderThickness=new Thickness(1),FontSize=14,HorizontalContentAlignment=HorizontalAlignment.Left,HorizontalAlignment=HorizontalAlignment.Stretch};jump.Click+=(_,_)=>Run(()=>draft.ScrollToPrinterVendor(id));sidebarItems.Children.Add(jump);
            }
            if(vendors.Length>0&&printerItems.Children.Last() is StackPanel last)last.Margin=new Thickness(0,0,0,draft.PrinterLayout==GuidePrinterLayout.LargeCover?36:0);
            if(sidebarOverlay is not null)sidebarOverlay.IsVisible=draft.PrinterSidebarOpen;
            foreach(var pair in layoutButtons){var active=pair.Key==draft.PrinterLayout;pair.Value.Background=Brush.Parse(active?"#FF6B1C":"#F0F0F0");pair.Value.Content=OriginalGuideIcons.Create(resources,pair.Key switch{GuidePrinterLayout.CompactList=>"layout-list",GuidePrinterLayout.CompactCover=>"layout-compact",_=>"layout-cover"},active?Brushes.White:Brush.Parse("#7C8282"));}
            if(finish is not null)finish.IsEnabled=draft.CanConfirm;
            if(lastPrinterScrollRequest!=draft.PrinterScrollRequest&&draft.PrinterScrollVendor is { } anchor)
            {
                lastPrinterScrollRequest=draft.PrinterScrollRequest;var expected=draft.PrinterScrollRequest;
                Dispatcher.UIThread.Post(()=>{if(disposed||expected!=draft.PrinterScrollRequest)return;if(vendorBlocks.TryGetValue(anchor,out var block))printerScroll.Offset=new Vector(0,block.Bounds.Top);},DispatcherPriority.Loaded);
            }
        }
        finally{refreshing=false;}
    }
    private Control PrinterCard(GuidePrinter printer)
    {
        var compact=draft.PrinterLayout!=GuidePrinterLayout.LargeCover;var content=new StackPanel{Spacing=10,Orientation=compact?Orientation.Horizontal:Orientation.Vertical};
        if(draft.PrinterLayout!=GuidePrinterLayout.CompactList)
        {
            var width=compact?60:120;var asset=resources.TryAssetPath(printer.Cover);
            content.Children.Add(!string.IsNullOrEmpty(printer.Cover)&&asset.IsSuccess&&File.Exists(asset.Value)?Image("ModelThumbnail",printer.Cover,width):new Border{Width=width,Height=width});
        }
        var displayName=PrinterDisplayName(printer);content.Children.Add(new TextBlock{Text=displayName,TextAlignment=compact?TextAlignment.Left:TextAlignment.Center,FontWeight=FontWeight.SemiBold,LineHeight=20,TextWrapping=TextWrapping.Wrap});
        var card=new Button{Name="PrinterBlock",Content=content,Padding=compact?new Thickness(18,5,5,5):new Thickness(10,15,10,10),Margin=new Thickness(3.5),CornerRadius=new CornerRadius(0),BorderThickness=new Thickness(1),BorderBrush=Brushes.Transparent,Background=Brush.Parse("#F4F4F4")};
        ToolTip.SetTip(card,"Nozzle\n"+printer.NozzleDiameter.Replace(";"," · ",StringComparison.Ordinal));
        var marker=new Border{Name="ModelCheckBox",Background=Brush.Parse(draft.IsPrinterSelected(printer)?"#FF6B1C":"#D4D4D4"),IsHitTestVisible=false};
        var root=new Grid();root.Children.Add(card);root.Children.Add(marker);
        card.SizeChanged+=(_,_)=>{if(compact){marker.Width=6;marker.Height=card.Bounds.Height*.8;marker.HorizontalAlignment=HorizontalAlignment.Left;marker.VerticalAlignment=VerticalAlignment.Center;}else{marker.Width=card.Bounds.Width*.8;marker.Height=6;marker.HorizontalAlignment=HorizontalAlignment.Center;marker.VerticalAlignment=VerticalAlignment.Bottom;}};
        card.Click+=(_,_)=>Run(()=>draft.SelectPrinter(printer.Vendor,printer.Model,!draft.IsPrinterSelected(printer)));return root;
    }
    private static string PrinterDisplayName(GuidePrinter p)
    {
        var vendor=p.Vendor=="BBL"?"Bambu Lab":p.Vendor=="Custom"?"Generic Printer":p.Vendor;
        if(p.Vendor=="Custom")return p.Name.Split(' ').ElementAtOrDefault(1)??"";
        if(p.Name.StartsWith(vendor,StringComparison.OrdinalIgnoreCase))return p.Name[vendor.Length..];
        if(p.Vendor=="MagicMaker"&&p.Name.StartsWith("MM",StringComparison.Ordinal))return p.Name[2..];
        if(p.Vendor=="OrcaArena")return p.Name.Length>10?p.Name[10..]:"";
        if(p.Vendor=="RolohaunDesign"&&p.Name.StartsWith("Rolohaun",StringComparison.Ordinal))return p.Name[8..];return p.Name;
    }
}
