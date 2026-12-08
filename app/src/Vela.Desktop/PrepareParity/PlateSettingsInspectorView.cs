using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Vela.Contracts;
namespace Vela.Desktop.PrepareParity;

/// <summary>Readonly candidate. Selection inspects captured data; it never changes native active plate, model, slice or validation.</summary>
public sealed class PlateSettingsInspectorView:UserControl
{
    private readonly NameScope scope=new();
    private readonly PlateSettingsInspectorSnapshot snapshot;
    private readonly TreeView tree;
    private readonly Dictionary<ulong,TreeViewItem> nodes=[];
    private readonly List<(TextBlock Label,string Source)> labels=[];
    private readonly ComboBox bed,sequence,first,other;
    private readonly NumericUpDown angle;
    private readonly CheckBox spiral;
    private readonly TextBlock error;
    private Func<string,string> gettext;
    private bool selecting;
    public ulong? SelectedPlateEntityId{get;private set;}
    public KernelResult LastSelectionResult{get;private set;}=new(ErrorCode.Unsupported);
    public PlateSettingsInspectorSnapshot Snapshot=>snapshot;
    public PlateSettingsInspectorView(PlateSettingsInspectorSnapshot snapshot,Func<string,string>? gettext=null,bool showTree=true)
    {
        Dispatcher.UIThread.VerifyAccess();ArgumentNullException.ThrowIfNull(snapshot);this.snapshot=snapshot;this.gettext=gettext??(source=>LocalText.Get(source));
        NameScope.SetNameScope(this,scope);FontFamily=ShellStyles.SourceFont;FontSize=ShellStyles.BodyFontSize;
        var body=new StackPanel{Spacing=4};Content=body;
        tree=Named(new TreeView{MaxHeight=160,Margin=new Thickness(6,0),IsVisible=showTree},"PlateScopeTree");
        foreach(var plate in snapshot.Plates){var item=new TreeViewItem{Tag=plate.EntityId};nodes.Add(plate.EntityId,item);tree.Items.Add(item);}
        var outside=Named(new TreeViewItem{Header=this.gettext("Outside"),IsEnabled=false},"PlateOutside");tree.Items.Add(outside);body.Children.Add(tree);
        tree.SelectionChanged+=(_,_)=>{if(!selecting&&tree.SelectedItem is TreeViewItem item&&item.Tag is ulong id)SelectPlate(id);};
        var heading=new Grid{ColumnDefinitions=new ColumnDefinitions("*,Auto"),Background=ThemePalette.Brush("#F8F8F8"),MinHeight=32,Margin=new Thickness(0,3,0,0)};
        var title=Label("Plate Settings");title.Margin=new Thickness(12,3);heading.Children.Add(title);
        var marker=Named(Label("Read Only"),"PlateReadOnly");marker.Margin=new Thickness(12,3);Grid.SetColumn(marker,1);heading.Children.Add(marker);body.Children.Add(heading);
        bed=Combo("PlateBedType");body.Children.Add(Row("Bed type",bed));
        angle=Named(new NumericUpDown{Minimum=-180,Maximum=180,Increment=1,IsEnabled=false,MinHeight=26,Value=null,FormatString="G29"},"PlateSkirtStartAngle");
        var angleRow=Row("Skirt start point",angle);var unit=Named(new TextBlock{Text="°",VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(4,0)},"PlateSkirtAngleUnit");Grid.SetColumn(unit,2);angleRow.Children.Add(unit);body.Children.Add(angleRow);
        sequence=Combo("PlatePrintSequence");body.Children.Add(Row("Print sequence",sequence));
        spiral=Named(new CheckBox{IsEnabled=false,MinHeight=26},"PlateSpiralVase");body.Children.Add(Row("Spiral vase",spiral));
        first=Combo("PlateFirstLayerSequence");body.Children.Add(Row("First layer filament sequence",first));
        other=Combo("PlateOtherLayerSequence");body.Children.Add(Row("Other layers filament sequence",other));
        error=Named(new TextBlock{Margin=new Thickness(12,4),TextWrapping=TextWrapping.Wrap},"PlateInspectionError");body.Children.Add(error);
        RefreshLanguage(gettext);SelectPlate(snapshot.ActivePlateEntityId);
    }
    private T Named<T>(T control,string name)where T:Control{control.Name=name;scope.Register(name,control);return control;}
    private TextBlock Label(string source){var value=new TextBlock{VerticalAlignment=VerticalAlignment.Center,TextWrapping=TextWrapping.Wrap};labels.Add((value,source));return value;}
    private ComboBox Combo(string name)=>Named(new ComboBox{IsEnabled=false,MinHeight=26},name);
    private Grid Row(string source,Control value){var row=new Grid{ColumnDefinitions=new ColumnDefinitions("*,150,Auto"),Margin=new Thickness(12,4),MinHeight=26};row.Children.Add(Label(source));Grid.SetColumn(value,1);row.Children.Add(value);return row;}
    public KernelResult SelectPlate(ulong entityId)
    {
        Dispatcher.UIThread.VerifyAccess();var found=snapshot.Find(entityId);selecting=true;
        try
        {
            if(!found.IsSuccess){SelectedPlateEntityId=null;tree.SelectedItem=null;bed.SelectedIndex=sequence.SelectedIndex=first.SelectedIndex=other.SelectedIndex=-1;angle.Value=null;spiral.IsChecked=null;error.Text=found.ErrorCode.ToString();return LastSelectionResult=new(found.ErrorCode,found.Message);}
            var plate=found.Value!;SelectedPlateEntityId=plate.EntityId;tree.SelectedItem=nodes[plate.EntityId];
            bed.SelectedIndex=PlateSettingsInspectorAdapter.BedValues.IndexOf(plate.BedType);angle.Value=(decimal)plate.SkirtStartAngle;sequence.SelectedIndex=PlateSettingsInspectorAdapter.SequenceValues.IndexOf(plate.PrintSequence);spiral.IsChecked=plate.SpiralVase;first.SelectedIndex=PlateSettingsInspectorAdapter.LayerChoices.IndexOf(plate.FirstLayerSequenceChoice);other.SelectedIndex=PlateSettingsInspectorAdapter.LayerChoices.IndexOf(plate.OtherLayersSequenceChoice);error.Text="";
            return LastSelectionResult=new(ErrorCode.Success);
        }
        finally{selecting=false;}
    }
    public void RefreshLanguage(Func<string,string>? gettext=null)
    {
        Dispatcher.UIThread.VerifyAccess();this.gettext=gettext??(source=>LocalText.Get(source));foreach(var(label,source)in labels)label.Text=this.gettext(source);
        foreach(var plate in snapshot.Plates)nodes[plate.EntityId].Header=this.gettext("Plate")+" "+((long)plate.FileIndex+1).ToString(CultureInfo.InvariantCulture);
        this.FindControl<TreeViewItem>("PlateOutside")!.Header=this.gettext("Outside");
        var selected=SelectedPlateEntityId;
        selecting=true;try{bed.ItemsSource=PlateSettingsInspectorAdapter.BedLabels.Select(this.gettext).ToArray();sequence.ItemsSource=PlateSettingsInspectorAdapter.SequenceLabels.Select(this.gettext).ToArray();first.ItemsSource=PlateSettingsInspectorAdapter.LayerChoices.Select(this.gettext).ToArray();other.ItemsSource=PlateSettingsInspectorAdapter.LayerChoices.Select(this.gettext).ToArray();}finally{selecting=false;}
        if(selected.HasValue)SelectPlate(selected.Value);
    }
}
