using System.Xml;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Vela.Contracts;
namespace Vela.Desktop.FirstRunParity;
public sealed partial class FirstRunGuideView
{
    private Button UnavailableButton(string name,string sourceText,Func<KernelResult> action)
    {
        var button=ActionButton(name,"",()=>Run(action),false);button.Content=sourceText;button.IsEnabled=false;return button;
    }
    private Control StandaloneMaterials(Control body)
    {
        var root=new Grid{Name="StandaloneFilaments",RowDefinitions=new RowDefinitions("79.2,*,62")};
        var header=new StackPanel{Name="Title",Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Center,Spacing=0};
        foreach(var item in new[]{(Name:"SystemFilamentBtn",Tid:"t109",Custom:false),(Name:"CustomFilamentBtn",Tid:"t110",Custom:true)})
        {
            var selected=draft.CustomMaterialTab==item.Custom;
            var button=new Button{Name=item.Name,Content=T(item.Tid),FontSize=24,Height=79.2,CornerRadius=new CornerRadius(0),
                BorderThickness=new Thickness(0,0,0,selected?6:0),BorderBrush=ShellBrush(),Foreground=selected?ShellBrush():Brushes.Black,Background=Brushes.Transparent};
            button.Click+=(_,_)=>Run(()=>draft.SelectCustomMaterialTab(item.Custom));header.Children.Add(button);
        }
        var titleBorder=new Border{Margin=new Thickness(40,0),BorderThickness=new Thickness(0,0,0,1),BorderBrush=Brush.Parse("#DBDBDB"),Child=header};root.Children.Add(titleBorder);
        Grid.SetRow(body,1);root.Children.Add(body);
        finish??=ActionButton("AcceptBtn","t39",async()=>LastActionResult=await draft.FinishAsync());finish.IsEnabled=draft.CanConfirm;
        var footer=new StackPanel{Name="AcceptArea",Orientation=Orientation.Horizontal,Height=62,HorizontalAlignment=HorizontalAlignment.Right,VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(15,0)};
        footer.Children.Add(finish);footer.Children.Add(ActionButton("PreBtn","t38",()=>Run(draft.CancelSelection),false));Grid.SetRow(footer,2);root.Children.Add(footer);return root;
    }
    private static IBrush ShellBrush()=>Brush.Parse("#FF6B1C");
    private Control CustomFilaments()
    {
        var body=new DockPanel{Name="CustomFilamentsArea",Margin=new Thickness(40,20)};
        var tools=new StackPanel{Name="CFilament_Btn_Area",Height=30,Orientation=Orientation.Horizontal};
        tools.Children.Add(MaterialToolButton("CreateCustomFilament","t111",()=>Run(draft.CreateCustomFilament)));tools.Children[0].IsEnabled=false;
        DockPanel.SetDock(tools,Dock.Top);body.Children.Add(tools);
        var list=new WrapPanel{Name="CFilament_List"};
        foreach(var item in draft.CustomFilaments)
        {
            var row=new Grid{Name="CFilament_Item",ColumnDefinitions=new ColumnDefinitions("*,20"),Width=(820-80)*.44,Margin=new Thickness(0,0,15,0),Height=32};
            var label=new TextBlock{Name="CFilament_Name",Text=item.Name,TextTrimming=TextTrimming.CharacterEllipsis,LineHeight=32};ToolTip.SetTip(label,item.Name);row.Children.Add(label);
            var edit=new Button{Name="CFilament_EditBtn",Width=20,Height=20,IsEnabled=false,Padding=new Thickness(0),BorderThickness=new Thickness(0),Background=Brushes.Transparent,Content=OriginalEditIcon()};
            edit.Click+=(_,_)=>Run(()=>draft.EditCustomFilament(item.Id));
            Grid.SetColumn(edit,1);row.Children.Add(edit);list.Children.Add(row);
        }
        body.Children.Add(new ScrollViewer{Content=list});return body;
    }
    private Control OriginalEditIcon()
    {
        // The existing edit.svg is a single path; reuse its exact path and fill, never rasterize a generated replacement.
        using var reader=XmlReader.Create(resources.AssetPath("web/image/edit.svg"),new XmlReaderSettings{DtdProcessing=DtdProcessing.Ignore,XmlResolver=null,MaxCharactersInDocument=32*1024});
        var svg=XDocument.Load(reader);var path=svg.Descendants().Single(x=>x.Name.LocalName=="path");
        var shape=new Avalonia.Controls.Shapes.Path{Data=Geometry.Parse(path.Attribute("d")!.Value),Fill=Brush.Parse(path.Attribute("fill")!.Value),Width=1024,Height=1024};
        return new Viewbox{Width=20,Height=20,Child=shape};
    }
}
