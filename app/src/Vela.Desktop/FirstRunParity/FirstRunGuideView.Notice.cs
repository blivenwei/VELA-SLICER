using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
namespace Vela.Desktop.FirstRunParity;
public sealed partial class FirstRunGuideView
{
    private Grid? noticeOverlay;
    private Control? noticePage;
    private Control WithMaterialNotice(Control page)
    {
        noticePage=page;var root=new Grid();root.Children.Add(page);
        noticeOverlay=new Grid{Name="MaterialNotice",IsVisible=draft.EmptyMaterialNotice};
        noticeOverlay.Children.Add(new Border{Name="NoticeMask",Background=new SolidColorBrush(Colors.Black,.05)});
        var body=new StackPanel();body.Children.Add(new TextBlock{Name="NoticeBar",Text=T("t18"),Height=40,LineHeight=40,TextAlignment=TextAlignment.Center,Foreground=Brushes.White,Background=Brush.Parse("#FF6B1C")});
        var content=new StackPanel{Name="NoticeContent",Margin=new Thickness(96d/25.4*10,96d/25.4*4)};
        content.Children.Add(new TextBlock{Name="NoticeText",Text=T("t19"),TextWrapping=TextWrapping.Wrap});content.Children.Add(new TextBlock{Text=T("t20"),TextWrapping=TextWrapping.Wrap});
        var actions=new StackPanel{Name="NoticeBtns",Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right,Margin=new Thickness(0,96d/25.4*4,0,0)};
        actions.Children.Add(ActionButton("NoticeYes","t21",()=>Run(draft.ChooseNoticeDefaultMaterials)));actions.Children.Add(ActionButton("NoticeNo","t22",()=>Run(draft.DismissMaterialNotice),false));content.Children.Add(actions);body.Children.Add(content);
        noticeOverlay.Children.Add(new Border{Name="NoticeBody",Width=500,VerticalAlignment=VerticalAlignment.Top,HorizontalAlignment=HorizontalAlignment.Center,Margin=new Thickness(0,200,0,0),Background=Brushes.White,BorderBrush=Brush.Parse("#DBDBDB"),BorderThickness=new Thickness(1),CornerRadius=new CornerRadius(4),Child=body});
        root.Children.Add(noticeOverlay);RefreshMaterialNotice();return root;
    }
    private void RefreshMaterialNotice()
    {if(noticeOverlay is not null)noticeOverlay.IsVisible=draft.EmptyMaterialNotice;if(noticePage is not null)noticePage.IsEnabled=!draft.EmptyMaterialNotice;}
}
