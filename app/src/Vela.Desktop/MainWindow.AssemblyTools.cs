using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Vela.Contracts;
using Vela.Application;

namespace Vela.Desktop;

public sealed partial class MainWindow
{
    private Button? assemblyButton, assemblyOverviewButton, assemblyApply;
    private Border? assemblyPanel;
    private TextBlock? assemblyHint;
    private NumericUpDown? assemblyGap;
    private PaintHit? assemblyFirst, assemblySecond;
    private SurfaceFeature? assemblyFeatureFirst,assemblyFeatureSecond;
    private ComboBox? assemblyMode;
    private CheckBox? assemblyFlip;
    private bool refreshingAssemblyLabels;
    private long assemblyRevision;
    private bool assemblyOverview, assemblyActive;
    private bool AssemblyToolActive => assemblyActive || assemblyOverview;

    private Button CreateAssemblyButton()
    {
        assemblyButton=Tool("toolbar_assembly","Assemble",size:32);assemblyButton.Name="AssembleButton";
        assemblyButton.Click+=(_,_)=>OpenAssemblyTool(false);
        return assemblyButton;
    }
    private Button CreateAssemblyOverviewButton()
    {
        assemblyOverviewButton=Tool("toolbar_assemble","Assembly view",size:32);assemblyOverviewButton.Name="AssemblyViewButton";
        assemblyOverviewButton.Click+=(_,_)=>OpenAssemblyTool(true);
        return assemblyOverviewButton;
    }
    private void InitializeAssemblyTools(Panel host)
    {
        var body=new StackPanel { Spacing=10 };
        assemblyHint=new TextBlock { TextWrapping=TextWrapping.Wrap };
        assemblyGap=new NumericUpDown { Minimum=-10000,Maximum=10000,Value=0,Increment=.1m,FormatString="0.###" };
        assemblyMode=new ComboBox{ItemsSource=new[]{LocalText.Get("Face alignment"),LocalText.Get("Coaxial alignment")},SelectedIndex=0};
        assemblyMode.SelectionChanged+=(_,_)=>{if(refreshingAssemblyLabels)return;featurePickGeneration++;assemblyFirst=assemblySecond=null;assemblyFeatureFirst=assemblyFeatureSecond=null;if(assemblyApply is not null)assemblyApply.IsEnabled=false;viewport.SetSurfaceFeatures(null,null);RefreshAssemblyHint();};
        assemblyFlip=new CheckBox{Content=LocalText.Get("Reverse direction")};
        body.Children.Add(assemblyHint); body.Children.Add(assemblyGap);
        body.Children.Add(assemblyMode);body.Children.Add(assemblyFlip);
        var apply=assemblyApply=TextButton("Apply",()=>ApplyAssemblyAsync());
        apply.Name="ApplyAssemblyFaces"; body.Children.Add(apply);
        body.Children.Add(TextButton("Done",()=> {CloseAssemblyTool();UpdateAvailability();return Task.CompletedTask;}));
        assemblyPanel=new Border { Name="AssemblyToolsPanel",Child=body,Width=330,Padding=new Thickness(14),
            Background=ShellStyles.Surface,BorderBrush=ShellStyles.Outline,BorderThickness=new Thickness(1),CornerRadius=new CornerRadius(8),
            IsVisible=false };
        // under the icon that opened it
        host.Children.Add(AnchoredToolPanelLayer("AssemblyToolsLayer",assemblyPanel,()=>assemblyButton));
        host.Children.Add(CreateAssemblePanelLayer());   // the tool as Bambu Studio's; the panel above is LegacyAssemblyMode's
        InitializeAssemblyView(host);
        host.DetachedFromVisualTree+=(_,_)=>{CloseAssemblyTool();CloseAssemblyView();};
        viewport.SurfacePointPicked+=OnAssemblyPointPicked;
    }
    private void OpenAssemblyTool(bool overview)
    {
        if(overview?AssemblyViewActive:assemblyActive){if(overview)CloseAssemblyView();else CloseAssemblyTool();UpdateAvailability();return;}
        if(!OpenAfterTransformFlush(()=>OpenAssemblyTool(overview)))return;
        if(!CloseOtherModelTools(ModelToolOwner.Assembly,()=>OpenAssemblyTool(overview)))return;
        if(busy||closing||IsPreviewMode||editor.Meshes.Count==0)return;
        if(!(overview?AssemblyViewAvailable():AssembleSelectionReady()))return;
        CloseSurfaceTool();CloseGizmo();SetPaintMode(false);CloseCutPanel();CloseAssemblyTool();
        if(overview)
        {   // open_assembly_view resets every gizmo and shows the view
            assemblyOverview=true;viewport.CancelMove();
            EnterAssemblyView();UpdateAvailability();return;
        }
        // the assemble tool also opens inside the assembly view; its moves change the assembly positions only there
        assemblyRevision=editor.Document.Revision;assemblyActive=true;
        assemblyFirst=assemblySecond=null;viewport.CancelMove();viewport.SurfacePickingEnabled=true;
        assemblyApply!.IsEnabled=false;
        if(!LegacyAssemblyMode){OpenAssembleState();UpdateAvailability();return;}
        assemblyPanel!.IsVisible=true;
        assemblyHint!.Text=LocalText.Get("Select the fixed feature first, then the moving feature. Coaxial alignment uses circular rims. Enter the axial offset in mm. Esc exits.");
        UpdateAvailability();
    }
    private async void OnAssemblyPointPicked(PaintHit hit)
    {
        if(AssembleActive)
        {
            if(busy||closing)return;
            if(MeasureSceneMoved)MeasureSceneChanged();
            OnMeasurePointPicked(hit);return;
        }
        if(!LegacyAssembleOpen||busy||assemblyRevision!=editor.Document.Revision)return;
        if(editor.Plates.Any(p=>p.Locked&&p.Members.Any(m=>m.ObjectIndex==hit.ObjectIndex&&m.InstanceIndex==hit.InstanceIndex)))
        {assemblyHint!.Text=LocalText.Get("Objects on a locked plate cannot be selected or edited.");return;}
        SurfaceFeature feature;
        var generation=++featurePickGeneration;
        try{feature=await PickSurfaceFeatureAsync(hit,assemblyMode!.SelectedIndex==1?SurfaceFeatureKind.Circle:SurfaceFeatureKind.Plane);}
        catch(InvalidOperationException ex){assemblyHint!.Text=LocalText.Get(ex.Message);return;}
        catch(OperationCanceledException){return;}
        if(generation!=featurePickGeneration||!assemblyActive||assemblyRevision!=editor.Document.Revision)return;
        if(assemblyFirst is null||assemblySecond is not null){assemblyFirst=hit;assemblySecond=null;assemblyFeatureFirst=feature;assemblyFeatureSecond=null;}
        else if((assemblyFirst.Value.ObjectIndex,assemblyFirst.Value.InstanceIndex,assemblyFirst.Value.VolumeIndex)!=(hit.ObjectIndex,hit.InstanceIndex,hit.VolumeIndex)){assemblySecond=hit;assemblyFeatureSecond=feature;}
        viewport.SetSurfaceFeatures(assemblyFeatureFirst,assemblyFeatureSecond);
        assemblyApply!.IsEnabled=assemblySecond is not null;
        RefreshAssemblyHint();
    }
    private async Task ApplyAssemblyAsync()
    {
        if(!assemblyActive||busy||assemblyFirst is not {} a||assemblySecond is not {} b)return;
        var revision=assemblyRevision;var gap=(double)(assemblyGap!.Value??0);
        var fixedFeature=assemblyFeatureFirst!;var movingFeature=assemblyFeatureSecond!;var flip=assemblyFlip!.IsChecked==true;
        if(!(await PrepareWorkspaceNavigationAsync()).IsSuccess||revision!=editor.Document.Revision||!assemblyActive)return;
        CloseAssemblyTool();busy=true;UpdateAvailability();
        KernelResult result;
        try{result=await SceneWorkAsync(ApplyingEditText,()=>editor.MateFeaturesAsync(movingFeature,fixedFeature,gap,flip,revision));}
        catch(Exception ex){result=new(ErrorCode.InternalError,ex.Message);}
        finally{busy=false;}
        if(closing)return;
        if(result.IsSuccess)ApplySceneChange();else{UpdateAvailability();await ShowError(result.ErrorCode,result.Message,operation:SceneOperation.Assembly);}
    }
    private void CloseAssemblyTool()
    {
        var wasOpen=assemblyActive;var assemble=AssembleActive;
        if(assemble)LeaveAssembleSession();
        assemblyActive=false;assemblyFirst=assemblySecond=null;
        assemblyFeatureFirst=assemblyFeatureSecond=null;featurePickGeneration++;featureCacheGeneration++;lock(surfaceFeatureCache)surfaceFeatureCache.Clear();
        if(wasOpen&&!SurfaceToolActive){viewport.SurfacePickingEnabled=false;viewport.SetMeasurementPoints(null,null);}
        if(assemble)CloseMeasureState();
        if(assemblyPanel is not null)assemblyPanel.IsVisible=false;
        if(assemblePanel is not null)assemblePanel.IsVisible=false;
        if(assemblyButton is not null)MarkGizmoButton(assemblyButton,false);
        RefreshToolView();
    }
    /// <summary>Leaves the assembly view; the tools opened in it close first.</summary>
    private void CloseAssemblyView()
    {
        if(!assemblyOverview)return;
        CloseAssemblyTool();
        assemblyOverview=false;
        LeaveAssemblyView();
        if(assemblyOverviewButton is not null)MarkGizmoButton(assemblyOverviewButton,false);
    }
    private bool TryHandleAssemblyToolKey(KeyEventArgs e)
    {
        if(e.Key==Key.Y&&e.KeyModifiers==KeyModifiers.None&&!LegacyAssemblyMode&&e.Source is not TextBox&&DialogOwner.FocusManager?.GetFocusedElement() is not TextBox)
        {   // the Y key as Bambu's GLGizmoAssembly shortcut, while it can open
            if(IsPreviewMode||PaintModeActive||closing||AssemblyViewActive&&!AssemblyToolsAtRest)return false;
            if(!AssembleActive&&!AssembleSelectionReady())return false;
            e.Handled=true;OpenAssemblyTool(false);return true;
        }
        if(e.Key!=Key.Escape||!assemblyActive&&!AssemblyViewActive)return false;
        if(assemblyActive){CloseAssemblyTool();UpdateAvailability();e.Handled=true;return true;}
        if(ActiveGizmo!=GizmoKind.None){CloseGizmo();UpdateAvailability();e.Handled=true;return true;}
        if(PaintModeActive){SetPaintMode(false);UpdateAvailability();e.Handled=true;return true;}
        CloseAssemblyView();UpdateAvailability();e.Handled=true;return true;
    }
    private void RefreshAssemblyToolAvailability()
    {
        if(assemblyMode is not null)
        {
            var labels=new[]{LocalText.Get("Face alignment"),LocalText.Get("Coaxial alignment")};
            if(assemblyMode.ItemsSource is not string[] previous||!previous.SequenceEqual(labels))
            {var selected=assemblyMode.SelectedIndex;refreshingAssemblyLabels=true;try{assemblyMode.ItemsSource=labels;assemblyMode.SelectedIndex=selected;}finally{refreshingAssemblyLabels=false;}}
            assemblyFlip!.Content=LocalText.Get("Reverse direction");
        }
        // The assembly view stays through its own edits, undo and the engine's refreshes; so does the assemble tool in the prepare view
        // (its moves wait while busy, as Bambu's AssembleMove). The legacy panel closes as before.
        if(assemblyActive&&(closing||IsPreviewMode||!AssembleActive&&(busy||assemblyRevision!=editor.Document.Revision)))CloseAssemblyTool();
        if(AssemblyViewActive&&(closing||IsPreviewMode))CloseAssemblyView();
        RefreshMeasureState();
        var usable=!busy&&!closing&&!IsPreviewMode&&editor.Meshes.Count>0;
        foreach(var button in new[]{assemblyButton,assemblyOverviewButton})
        {
            if(button is null)continue;
            var open=button==assemblyOverviewButton?AssemblyViewActive:assemblyActive;
            var ready=button==assemblyOverviewButton?AssemblyViewAvailable():AssembleSelectionReady();
            button.IsEnabled=open&&!busy||usable&&ready;
            MarkGizmoButton(button,open);
        }
        if(assemblyButton is not null)
        {
            // "Assemble:\nPlease select at least two volumes." while it cannot open; in the assembly view the explosion ratio must be 1 as well
            ToolTip.SetTip(assemblyButton,LocalText.Get("Assemble")+(LegacyAssemblyMode?"":" [Y]")+(AssembleSelectionReady()&&(!AssemblyViewActive||AssemblyToolsAtRest)||assemblyActive?"":":\n"
                +LocalText.Get(AssemblyViewActive?"Please confirm explosion ratio = 1 and select at least two volumes.":"Please select at least two volumes.")));
            ToolTip.SetShowOnDisabled(assemblyButton,true);
        }
        if(assemblyActive||AssemblyViewActive)RefreshAssemblyHint();
        if(assemblyViewPanel is not null)assemblyViewPanel.IsVisible=AssemblyViewActive&&!assemblyActive&&!SurfaceToolActive&&!PaintModeActive;
    }
    /// <summary>At least two selected volumes (every selected part of every selected instance).</summary>
    private bool AssembleSelectionReady()
    {
        var selection=editor.Selection;
        if(selection.IsEmpty)return false;
        return ShownMeshes.Where(selection.Contains).Select(m=>(m.ObjectIndex,m.InstanceIndex,m.VolumeIndex)).Distinct().Take(2).Count()>=2;
    }
    /// <summary>The "Overview" item's enabling callback: some object has more than one model part.</summary>
    // The engine records the assembly position of every loaded instance, so with its scene any model qualifies.
    private bool AssemblyViewAvailable()=>editor.Meshes.Any(m=>m.IsModelPart)&&(SceneHasAssemblyPositions()||editor.AssemblyModelServed)
        ||editor.Meshes.Where(m=>m.IsModelPart).GroupBy(m=>m.ObjectIndex).Any(g=>g.Select(m=>m.VolumeIndex).Distinct().Count()>1);
    private bool SceneHasAssemblyPositions()=>editor.SceneJson is {} scene&&scene.TryGetProperty("objects",out var objects)&&objects.ValueKind==System.Text.Json.JsonValueKind.Array
        &&objects.EnumerateArray().Any(o=>o.TryGetProperty("instances",out var i)&&i.EnumerateArray().Any(x=>x.TryGetProperty("assemble_transform",out _)||x.TryGetProperty("assembleTransform",out _)));
    private void RefreshAssemblyHint()
    {
        if(assemblyHint is null)return;
        if(AssemblyViewActive)RefreshAssemblyViewPanel();
        if(AssembleActive||!assemblyActive)return;
        assemblyHint.Text=LocalText.Get(assemblyFirst is null?"Select the fixed feature first, then the moving feature. Coaxial alignment uses circular rims. Enter the axial offset in mm. Esc exits.":assemblySecond is null?"Fixed feature selected. Select the moving feature.":"Apply moves the second selected part or instance. The first stays fixed.");
        if(assemblyFirst is {} a&&assemblySecond is {} b&&a.ObjectIndex==b.ObjectIndex&&a.InstanceIndex==b.InstanceIndex&&a.VolumeIndex!=b.VolumeIndex)
            assemblyHint.Text+="\n"+LocalText.Get("Part transforms are shared by all instances of this object. This moves the selected part in every instance; the fixed different part stays unchanged.");
        else if(assemblyFirst is {} x&&assemblySecond is {} y&&x.ObjectIndex==y.ObjectIndex&&x.InstanceIndex!=y.InstanceIndex)
            assemblyHint.Text+="\n"+LocalText.Get("Only the second selected instance moves. Other instances remain unchanged.");
    }
}
