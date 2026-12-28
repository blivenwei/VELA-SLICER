using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Vela.Contracts;
namespace Vela.Desktop;
public sealed partial class MainWindow
{
    private readonly List<(Button Button,string Operation,string Title)> geometryButtons=[];
    private Flyout? geometryFlyout;
    private long geometryToolRevision;
    private Vela.Application.SceneSelection? geometryToolSelection;
    private Button CreateSplitObjectsButton(){var b=CreateGeometryButton("split_objects","Split to objects","splitObjects");b.Name="SplitObjectsButton";return b;}
    private Button CreateSplitPartsButton(){var b=CreateGeometryButton("split_parts","Split to parts","splitParts");b.Name="SplitPartsButton";return b;}
    private Button CreateSimplifyButton()=>CreateGeometryButton("reduce_triangles","Simplify model","simplify");
    private string? GeometryToolReason(string operation)
    {
        if(busy||closing||editor.IsSlicing)return LocalText.Get("Wait for the current operation to finish.");
        if(IsPreviewMode||PaintModeActive||CutToolActive)return LocalText.Get("Return to Prepare and finish the active tool first.");
        if(EngineReason("geometry-tools", "project-geometry-tools") is { } engine)return engine;
        var selection=editor.Selection;
        if(selection.IsEmpty||selection.Items.Length!=1||selection.Items[0].VolumeIndex>=0)
            return operation is "splitObjects" or "splitParts"?SplitText(operation=="splitObjects"):LocalText.Get("Select one whole object with one instance.");
        var item=selection.Items[0];
        if(editor.Meshes.Where(m=>m.ObjectIndex==item.ObjectIndex).Select(m=>m.InstanceIndex).Distinct().Count()!=1)return LocalText.Get("Topology tools require an object with one instance.");
        var scene=editor.Document.Snapshot();
        if(scene.Geometry is null)return LocalText.Get("Please select at least one object.");
        var obj=scene.Geometry.Json.GetProperty("objects")[item.ObjectIndex];
        if(operation=="boolean"&&obj.GetProperty("volumes").GetArrayLength()!=2)return LocalText.Get("Boolean requires exactly two ordinary parts in one object.");
        var nativeReason=editor.GeometryToolsUnavailableReason(operation);
        if(nativeReason is not null)return LocalText.Get(nativeReason);
        return operation is "splitObjects" or "splitParts"?SplitReason(operation=="splitObjects",item.ObjectIndex):null;
    }
    /// <summary>To objects needs two parts or one part made of several meshes; to parts needs an object of one part made of several
    /// meshes. The reason is the toolbar item's additional tooltip.</summary>
    private string? SplitReason(bool toObjects,int objectIndex)
    {
        var parts=editor.Meshes.Where(m=>m.ObjectIndex==objectIndex).GroupBy(m=>m.VolumeIndex).Select(g=>g.First()).ToArray();
        if(toObjects&&parts.Length>1)return null;
        if(parts.Length==1&&Vela.Application.MeshSplit.IsSplittable(parts[0].Mesh))return null;
        return SplitText(toObjects);
    }
    private static string SplitText(bool toObjects)=>LocalText.Get("Please select single object.")+"\n"+LocalText.Get(toObjects
        ?"And it is valid when there are at least two parts in object or stl has at least two meshes."
        :"And it is valid when importing an stl with at least two meshes.");
    private Button CreateGeometryButton(string icon,string title,string operation)
    {
        var button=Tool(icon,title,size:32);geometryButtons.Add((button,operation,title));
        button.Click+=(_,_)=>OpenGeometryTool(operation,title,button);
        return button;
    }
    private void OpenGeometryTool(string operation,string title,Control anchor)
    {
        if(operation=="simplify"){OpenSimplify();return;}
        if(!OpenAfterTransformFlush(()=>OpenGeometryTool(operation,title,anchor)))return;
        if(!CloseOtherModelTools(ModelToolOwner.Geometry,()=>OpenGeometryTool(operation,title,anchor)))return;
        if(GeometryToolReason(operation) is { } reason){status.Text=reason;return;}
        if(operation is "splitObjects" or "splitParts"){ModelEditOperation=ApplyGeometryToolAsync(operation);return;}        CloseGeometryTool();geometryToolRevision=editor.Document.Revision;geometryToolSelection=editor.Selection;
        var body=new StackPanel{Spacing=10,Margin=new Thickness(14),MinWidth=300};
        body.Children.Add(new TextBlock{Text=LocalText.Get(title)});
        var modes=new ComboBox{ItemsSource=new[]{LocalText.Get("Union"),LocalText.Get("Difference (A minus B)"),LocalText.Get("Intersection")},SelectedIndex=0,MinHeight=32,HorizontalAlignment=HorizontalAlignment.Stretch};
        var obj=editor.Document.Snapshot().Geometry!.Json.GetProperty("objects")[editor.Selection.Items[0].ObjectIndex];
        var parts=obj.GetProperty("volumes").EnumerateArray().Select((v,i)=>$"{i+1}: "+(v.TryGetProperty("name",out var n)?n.GetString():LocalText.Get("Part"))).ToArray();
        var first=new ComboBox{ItemsSource=parts,SelectedIndex=0,MinHeight=32,HorizontalAlignment=HorizontalAlignment.Stretch};
        var second=new ComboBox{ItemsSource=parts,SelectedIndex=Math.Min(1,parts.Length-1),MinHeight=32,HorizontalAlignment=HorizontalAlignment.Stretch};
        body.Children.Add(new TextBlock{Text=LocalText.Get(operation=="boolean"?"Part A":"Part to simplify")});body.Children.Add(first);
        if(operation=="boolean"){body.Children.Add(new TextBlock{Text=LocalText.Get("Part B")});body.Children.Add(second);body.Children.Add(modes);}
        var target=new NumericUpDown{Minimum=4,Maximum=10000000,Value=10000,Increment=100,MinHeight=32};
        if(operation=="simplify"){body.Children.Add(new TextBlock{Text=LocalText.Get("Target triangle count")});body.Children.Add(target);}
        body.Children.Add(new TextBlock{Text=LocalText.Get("Boolean and simplification require unpainted ordinary parts. Boolean parts must share material and print settings."),TextWrapping=Avalonia.Media.TextWrapping.Wrap,MaxWidth=340});
        var apply=TextButton("Apply",()=>{if(geometryToolRevision!=editor.Document.Revision||geometryToolSelection!=editor.Selection){CloseGeometryTool();return Task.CompletedTask;}var op=operation=="boolean"?new[]{"union","difference","intersection"}[modes.SelectedIndex]:operation;CloseGeometryTool();return ModelEditOperation=ApplyGeometryToolAsync(op,first.SelectedIndex,second.SelectedIndex,(int)(target.Value??10000));});body.Children.Add(apply);
        geometryFlyout=new Flyout{Content=body};geometryFlyout.ShowAt(anchor);
    }
    private async Task ApplyGeometryToolAsync(string operation,int a=0,int b=1,int triangles=10000)
    {
        if(busy||closing||!(await PrepareWorkspaceNavigationAsync()).IsSuccess)return;
        busy=true;UpdateAvailability();KernelResult result;
        try{result=await SceneWorkAsync("Processing model...",()=>editor.ApplyGeometryToolAsync(operation,a,b,triangles));}
        catch(Exception ex){result=new(ErrorCode.InternalError,ex.Message);}
        finally{busy=false;}
        if(closing)return;if(result.IsSuccess)ApplySceneChange();else{UpdateAvailability();await ShowError(result.ErrorCode,result.Message,operation:GeometryOperation(operation));}
    }
    private static SceneOperation GeometryOperation(string operation)=>operation switch
    {
        "union" or "difference" or "intersection"=>SceneOperation.Boolean,
        "simplify"=>SceneOperation.Simplify,
        "splitObjects" or "splitParts"=>SceneOperation.Split,
        _=>SceneOperation.None,
    };
    private void RefreshGeometryToolAvailability()
    {
        RefreshSimplifyAvailability();
        if(geometryFlyout is not null&&(geometryToolRevision!=editor.Document.Revision||geometryToolSelection!=editor.Selection||IsPreviewMode||PaintModeActive))CloseGeometryTool();
        foreach(var(button,operation,title)in geometryButtons){var why=GeometryToolReason(operation);button.IsEnabled=why is null;ToolTip.SetTip(button,LocalText.Get(title)+(why is null?"":"\n"+why));ToolTip.SetShowOnDisabled(button,true);}
    }
    private void CloseGeometryTool(){geometryFlyout?.Hide();geometryFlyout=null;geometryToolSelection=null;CloseSimplify();ReleaseHeldTower();}
    private bool TryHandleGeometryToolKey(KeyEventArgs e){if(TryHandleSimplifyKey(e))return true;if(e.Key!=Key.Escape||geometryFlyout is null)return false;CloseGeometryTool();e.Handled=true;return true;}
}
