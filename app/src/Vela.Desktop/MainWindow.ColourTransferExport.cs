using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Vela.Contracts;

namespace Vela.Desktop;

public sealed partial class MainWindow
{
    internal Func<Task<FilamentIdentityMode?>>? ExportFilamentIdentityAction { get; set; }
    private async Task<FilamentIdentityMode?> ChooseExportFilamentIdentityAsync()
    {
        if(ExportFilamentIdentityAction is { } choose)return await choose();
        var (window,result)=BuildExportFilamentIdentityDialog();
        await ShowWorkspaceDialogAsync(window);
        return await result;
    }

    internal static (Window Window,Task<FilamentIdentityMode?> Result) BuildExportFilamentIdentityDialog()
    {
        var completion=new TaskCompletionSource<FilamentIdentityMode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var window=new Window { Name="ExportFilamentIdentityDialog",Title=LocalText.Get("Export colour project for Snapmaker Orca 2.4"),
            Width=560,MaxHeight=600,CanResize=false,SizeToContent=SizeToContent.Height,WindowStartupLocation=WindowStartupLocation.CenterOwner,
            FontFamily=ShellStyles.SourceFont,FontSize=14,Foreground=ShellStyles.Ink };
        var root=new Grid { RowDefinitions=new RowDefinitions("Auto,*,Auto") };
        root.Children.Add(DialogChrome.TitleBar(window,()=>window.Close()));
        var body=new StackPanel { Margin=new Thickness(16),Spacing=10 };
        TextBlock Text(string key)=>new() { Text=LocalText.Get(key),TextWrapping=TextWrapping.Wrap };
        body.Children.Add(Text("Models, face painting, part colours and layer colour changes are preserved. Printer execution settings use U1."));
        body.Children.Add(new TextBlock { Text=LocalText.Get("Filament preset identity"),FontWeight=FontWeight.SemiBold,Margin=new Thickness(0,4) });
        var selected=FilamentIdentityMode.Original;
        foreach(var (mode,title,description) in new[] {
            (FilamentIdentityMode.Original,"Original filament names","Keep source filament names as colour references."),
            (FilamentIdentityMode.Generic,"Generic material names","Use Generic material names for other slicers."),
            (FilamentIdentityMode.Snapmaker,"Snapmaker / Space","Use selected Snapmaker material identities for Space workflows.") })
        {
            var content=new StackPanel { Spacing=4 };
            content.Children.Add(new TextBlock { Text=LocalText.Get(title),FontWeight=FontWeight.SemiBold });
            content.Children.Add(Text(description));
            var option=new RadioButton { Name="ExportIdentity"+mode,GroupName="ExportFilamentIdentity",Content=content,
                IsChecked=mode==selected,HorizontalContentAlignment=HorizontalAlignment.Stretch,Padding=new Thickness(10),MinHeight=58 };
            option.IsCheckedChanged+=(_,_)=>{if(option.IsChecked==true)selected=mode;};
            body.Children.Add(new Border { Background=ShellStyles.Surface,CornerRadius=new CornerRadius(6),Child=option });
        }
        body.Children.Add(Text("Only names and brands change. Current colours, material types and print properties stay unchanged. Assign real nozzle materials in Sync Filaments."));
        var scroll=new ScrollViewer { Content=body,HorizontalScrollBarVisibility=Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        Grid.SetRow(scroll,1);root.Children.Add(scroll);
        var buttons=new Grid { ColumnDefinitions=new ColumnDefinitions("*,*"),ColumnSpacing=8,Margin=new Thickness(16,0,16,14) };
        var cancel=new Button { Content=LocalText.Get("Cancel"),IsCancel=true,HorizontalAlignment=HorizontalAlignment.Stretch,HorizontalContentAlignment=HorizontalAlignment.Center };
        var export=new Button { Name="ExportColourProjectContinue",Content=LocalText.Get("Continue"),IsDefault=true,Background=ShellStyles.Accent,Foreground=Brushes.White,
            HorizontalAlignment=HorizontalAlignment.Stretch,HorizontalContentAlignment=HorizontalAlignment.Center };
        cancel.Click+=(_,_)=>window.Close();export.Click+=(_,_)=>{completion.TrySetResult(selected);window.Close();};
        buttons.Children.Add(cancel);Grid.SetColumn(export,1);buttons.Children.Add(export);Grid.SetRow(buttons,2);root.Children.Add(buttons);
        window.Content=DialogChrome.Frame(window,root,ThemePalette.Brush("#F3F4F6"));
        window.Opened+=(_,_)=>{if(window.Screens.ScreenFromWindow(window) is { } s){window.MaxHeight=Math.Min(600,s.WorkingArea.Height/s.Scaling-48)+DialogChrome.Grow;window.MaxWidth=Math.Min(560,s.WorkingArea.Width/s.Scaling-48)+DialogChrome.Grow;}};
        window.Closed+=(_,_)=>completion.TrySetResult(null);
        return(window,completion.Task);
    }
}
