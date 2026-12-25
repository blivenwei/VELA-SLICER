using System.Globalization;
using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Vela.Application;
using Vela.Application.Measure;
using Vela.Contracts;

namespace Vela.Desktop;

public sealed partial class MainWindow
{
    private enum SurfaceTool { None, Flatten, Measure }
    private SurfaceTool surfaceTool;
    private Button? flattenButton, measureButton;
    private Border? surfaceToolPanel;
    private TextBlock? surfaceToolTitle, surfaceToolHint, surfaceToolResult;
    private SurfaceFeature? featureFirst, featureSecond;
    private ComboBox? surfaceFeatureMode;
    // Shared by the assembly tool (SurfaceFeatureGeometry) and the measure tool (MeasureFeatures), keyed by the mesh as shown.
    private readonly Dictionary<FeatureMeshKey,FeatureCacheEntry> surfaceFeatureCache=new();
    private readonly SemaphoreSlim surfaceFeatureGate=new(1,1);
    private int featurePickGeneration;
    private int featureCacheGeneration;
    private bool refreshingFeatureLabels;
    private DateTime featureHoverTime;
    private async void HoverSurfaceFeature(PaintHit hit)
    {
        if(surfaceFeatureGate.CurrentCount==0||DateTime.UtcNow-featureHoverTime<TimeSpan.FromMilliseconds(150))return;
        if(!(surfaceTool==SurfaceTool.Measure&&LegacyMeasureFeatureMode)&&!LegacyAssembleOpen)return;
        featureHoverTime=DateTime.UtcNow;var generation=featurePickGeneration;var revision=editor.Document.Revision;
        var kind=surfaceTool==SurfaceTool.Measure?(SurfaceFeatureKind)Math.Max(0,surfaceFeatureMode!.SelectedIndex):assemblyMode!.SelectedIndex==1?SurfaceFeatureKind.Circle:SurfaceFeatureKind.Plane;
        try
        {
            var candidate=await PickSurfaceFeatureAsync(hit,kind);
            if(generation!=featurePickGeneration||revision!=editor.Document.Revision)return;
            if(surfaceTool==SurfaceTool.Measure)RenderFeatureMeasurement(featureFirst,candidate);
            else if(LegacyAssembleOpen)viewport.SetSurfaceFeatures(assemblyFeatureFirst,candidate);
        }
        catch(InvalidOperationException){}
        catch(OperationCanceledException){}
    }
    private async Task<SurfaceFeature> PickSurfaceFeatureAsync(PaintHit hit,SurfaceFeatureKind kind)
    {
        var cacheGeneration=featureCacheGeneration;
        var mesh=ShownMeshOf(hit);   // as drawn, pending transforms included
        await surfaceFeatureGate.WaitAsync();
        try
        {
            if(cacheGeneration!=featureCacheGeneration)throw new OperationCanceledException();
            var entry=FeatureEntry(mesh);
            if(entry.Geometry is null){var built=await Task.Run(()=>new SurfaceFeatureGeometry(mesh));if(cacheGeneration!=featureCacheGeneration)throw new OperationCanceledException();entry.Geometry=built;}
            var geometry=entry.Geometry;
            return await Task.Run(()=>geometry.Pick(hit,kind));
        }
        finally{surfaceFeatureGate.Release();}
    }
    private SceneSelection? surfaceToolSelection;
    private long surfaceToolRevision;
    private bool SurfaceToolActive => surfaceTool != SurfaceTool.None;

    private Button CreateFlattenButton()
    {
        flattenButton = Tool("toolbar_flatten", "Place on face", size: 32);
        flattenButton.Name = "PlaceOnFaceButton";
        flattenButton.Click += (_, _) => ToggleSurfaceTool(SurfaceTool.Flatten);
        return flattenButton;
    }

    private Button CreateMeasureButton()
    {
        measureButton = Tool("toolbar_measure", "Measure", size: 32);
        measureButton.Name = "MeasureModelButton";
        measureButton.Click += (_, _) => ToggleSurfaceTool(SurfaceTool.Measure);
        return measureButton;
    }

    private void InitializeSurfaceTools(Panel host)
    {
        var body = new StackPanel { Spacing = 10 };
        surfaceToolTitle = new TextBlock { FontWeight = FontWeight.SemiBold, FontSize = 16 };
        surfaceToolHint = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = ShellStyles.MutedInk };
        surfaceToolResult = new TextBlock { TextWrapping = TextWrapping.Wrap, Name = "SurfaceMeasureResult" };
        body.Children.Add(surfaceToolTitle); body.Children.Add(surfaceToolHint); body.Children.Add(surfaceToolResult);
        surfaceFeatureMode=new ComboBox{Name="SurfaceFeatureModeLegacy",ItemsSource=new[]{"Point","Edge","Plane","Circle"}.Select(x=>LocalText.Get(x)).ToArray(),SelectedIndex=0};
        surfaceFeatureMode.SelectionChanged+=(_,_)=>{if(refreshingFeatureLabels)return;featurePickGeneration++;featureSecond=null;viewport.SetSurfaceFeatures(featureFirst,null);RefreshMeasurementText();};body.Children.Add(surfaceFeatureMode);
        body.Children.Add(legacyMeasureClear=TextButton("Clear measurement",()=>{featurePickGeneration++;featureFirst=featureSecond=null;viewport.SetSurfaceFeatures(null,null);RefreshMeasurementText();return Task.CompletedTask;}));
        var done = TextButton("Done", () => { CloseSurfaceTool(); UpdateAvailability(); return Task.CompletedTask; });
        done.HorizontalAlignment = HorizontalAlignment.Right; body.Children.Add(done);
        surfaceToolPanel = new Border { Name = "SurfaceToolPanel", Child = body, Background = ShellStyles.Surface,
            BorderBrush = ShellStyles.Outline, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14), Width = 320, IsVisible = false };
        // under the icon of the open tool; the legacy measure panel only, place on face has its own strip
        host.Children.Add(AnchoredToolPanelLayer("SurfaceToolLayer", surfaceToolPanel, () => measureButton));
        host.Children.Add(AnchoredToolPanelLayer("FlattenToolLayer", CreateFlattenPanel(), () => flattenButton));
        host.Children.Add(CreateMeasureLinesLayer());    // under the measure panel
        host.Children.Add(CreateMeasurePanelLayer());
        host.Children.Add(CreateMeasureLabelsLayer());   // over it
        host.DetachedFromVisualTree += (_, _) => CloseSurfaceTool();
        viewport.SurfacePointPicked += OnSurfacePointPicked;
        viewport.SurfacePointHovered+=HoverSurfaceFeature;
        viewport.PointerMoved+=(_,e)=>
        {
            if(FeatureToolActive)MeasurePointerMoved(e.GetPosition(viewport),e.KeyModifiers);
            else if(surfaceTool==SurfaceTool.Measure||LegacyAssembleOpen)viewport.UpdateSurfaceFeatureHover(e.GetPosition(viewport));
            else if(surfaceTool==SurfaceTool.Flatten)FlattenPointerMoved(e.GetPosition(viewport));
        };
        viewport.PointerExited+=(_,_)=>{if(FeatureToolActive)MeasurePointerLeft();else if(surfaceTool==SurfaceTool.Flatten)ClearFlattenHover();};
        KeyUp+=(_,e)=>{if(e.Key is Key.LeftShift or Key.RightShift)MeasureShiftChanged(false);};
    }

    private string? SurfaceToolReason(bool flatten)
    {
        if (busy || closing) return LocalText.Get("Wait for the current operation to finish.");
        if (IsPreviewMode) return LocalText.Get("Return to Prepare and finish the active tool first.");
        if (!SceneHasModel()) return LocalText.Get("No model loaded.");
        if (!flatten && !LegacyMeasureFeatureMode && editor.Selection.IsEmpty) return MeasureText("Please select at least one object.");
        if (flatten && (editor.SceneJson is not { } scene || ModelTransforms.SingleInstance(scene, editor.Selection) is null))
            return LocalText.Get("Select one complete instance and click one of its faces.");
        return null;
    }

    private void ToggleSurfaceTool(SurfaceTool next)
    {
        if (surfaceTool == next) { CloseSurfaceTool(); UpdateAvailability(); return; }
        if (!OpenAfterTransformFlush(() => ToggleSurfaceTool(next))) return;   // the tool reads the synchronised scene
        if (!CloseOtherModelTools(ModelToolOwner.Surface, () => ToggleSurfaceTool(next))) return;
        if (SurfaceToolReason(next == SurfaceTool.Flatten) is { } reason) { status.Text = reason; return; }
        CloseGizmo(); SetPaintMode(false); CloseCutPanel(); CloseSurfaceTool();
        surfaceTool = next; surfaceToolRevision = editor.Document.Revision; surfaceToolSelection = editor.Selection;
        viewport.SurfacePickingEnabled = true; viewport.CancelMove();
        if (next == SurfaceTool.Flatten) { OpenFlattenTool(); UpdateAvailability(); return; }
        surfaceToolPanel!.IsVisible = !MeasureActive;
        surfaceToolTitle!.Text = LocalText.Get(next == SurfaceTool.Flatten ? "Place on face" : "Measure");
        surfaceToolHint!.Text = LocalText.Get(SurfaceToolHintText);
        surfaceToolResult!.Text = "";
        // The first-stage controls stay for LegacyMeasureFeatureMode only.
        surfaceFeatureMode!.IsVisible=next==SurfaceTool.Measure&&LegacyMeasureFeatureMode;
        legacyMeasureClear!.IsVisible=next==SurfaceTool.Measure&&LegacyMeasureFeatureMode;
        if(MeasureActive)OpenMeasureState();
        UpdateAvailability();
    }

    private string SurfaceToolHintText => surfaceTool == SurfaceTool.Flatten ? "Click a face of the selected object to place it on the bed. Esc exits."
        : "Choose a feature type, then select two features. Circles show radius and diameter; two circles show center distance. Esc exits.";
    private Button? legacyMeasureClear;

    private void CloseSurfaceTool()
    {
        if (!AssembleActive) CloseMeasureState();   // the hidden volumes come back on every exit path; the assemble tool's are its own
        if (surfaceTool == SurfaceTool.Flatten) CloseFlattenTool();
        surfaceTool = SurfaceTool.None; surfaceToolSelection = null;
        featureFirst=featureSecond=null;featurePickGeneration++;featureCacheGeneration++;lock(surfaceFeatureCache)surfaceFeatureCache.Clear();
        viewport.SurfacePickingEnabled = false; viewport.SetMeasurementPoints(null, null);
        if (surfaceToolPanel is not null) surfaceToolPanel.IsVisible = false;
        if (flattenButton is not null) MarkGizmoButton(flattenButton, false);
        if (measureButton is not null) MarkGizmoButton(measureButton, false);
        RefreshToolView();
    }

    private bool TryHandleSurfaceToolKey(KeyEventArgs e)
    {
        if (TryHandleMeasureKey(e)) return true;
        if (TryHandleFlattenKey(e)) return true;
        if (e.Key != Key.Escape || !SurfaceToolActive) return false;
        CloseSurfaceTool(); UpdateAvailability(); e.Handled = true; return true;
    }

    private void RefreshSurfaceToolAvailability()
    {
        if(surfaceFeatureMode is not null)
        {
            var labels=new[]{"Point","Edge","Plane","Circle"}.Select(x=>LocalText.Get(x)).ToArray();
            if(surfaceFeatureMode.ItemsSource is not string[] previous||!previous.SequenceEqual(labels))
            {var selected=surfaceFeatureMode.SelectedIndex;refreshingFeatureLabels=true;try{surfaceFeatureMode.ItemsSource=labels;surfaceFeatureMode.SelectedIndex=selected;}finally{refreshingFeatureLabels=false;}}
        }
        // The measure tool stays open through scene changes and clears its selection; busy still closes it. Place on face stays open
        // while one whole instance is selected, through its own turns, undo and a change of the selected instance.
        if (surfaceTool == SurfaceTool.Flatten) { if (FlattenCloseReason()) CloseSurfaceTool(); else RefreshFlattenTool(); }
        else if (SurfaceToolActive && (busy || closing || IsPreviewMode || !MeasureActive && surfaceToolRevision != editor.Document.Revision)) CloseSurfaceTool();
        RefreshMeasureState();
        foreach (var (button, flatten, title) in new[] { (flattenButton, true, "Place on face"), (measureButton, false, "Measure") })
        {
            if (button is null) continue;
            var reason = SurfaceToolReason(flatten); button.IsEnabled = reason is null || flatten && surfaceTool == SurfaceTool.Flatten;
            // the tooltip names the key ("Lay on face [F]")
            ToolTip.SetTip(button, LocalText.Get(title) + (flatten ? " [F]" : "") + (reason is null ? "" : "\n" + reason));
            ToolTip.SetShowOnDisabled(button, true);
            MarkGizmoButton(button, surfaceTool == (flatten ? SurfaceTool.Flatten : SurfaceTool.Measure));
        }
        if(surfaceTool==SurfaceTool.Measure){surfaceToolTitle!.Text=LocalText.Get(surfaceTool==SurfaceTool.Flatten?"Place on face":"Measure");surfaceToolHint!.Text=LocalText.Get(SurfaceToolHintText);RefreshMeasurementText();}
    }

    private async void OnSurfacePointPicked(PaintHit hit)
    {
        if (MeasureActive)
        {
            if (busy || closing) return;
            if (MeasureSceneMoved) MeasureSceneChanged();
            OnMeasurePointPicked(hit); return;
        }
        if (surfaceTool == SurfaceTool.Flatten)
        {   // the triangle mode places the picked triangle; the convex hull mode takes its faces only (FlattenPress)
            if (!busy && !closing && flattenMode == FlattenMode.Triangle) ModelEditOperation = PlaceFaceDownAsync(hit.ObjectIndex, hit.InstanceIndex, hit.WorldNormal);
            return;
        }
        if (!SurfaceToolActive || busy || closing || surfaceToolRevision != editor.Document.Revision) return;
        try
        {
            var generation=++featurePickGeneration;
            var feature=await PickSurfaceFeatureAsync(hit,(SurfaceFeatureKind)Math.Max(0,surfaceFeatureMode!.SelectedIndex));
            if(generation!=featurePickGeneration||surfaceTool!=SurfaceTool.Measure||surfaceToolRevision!=editor.Document.Revision)return;
            if(featureFirst is null||featureSecond is not null){featureFirst=feature;featureSecond=null;}else featureSecond=feature;
            RenderFeatureMeasurement(featureFirst,featureSecond);
            RefreshMeasurementText();
        }
        catch(InvalidOperationException ex){surfaceToolResult!.Text=LocalText.Get(ex.Message);}
        catch(OperationCanceledException){}
    }

    private void RefreshMeasurementText()
    {
        if(MeasureActive){RefreshMeasurePanel();return;}
        if(surfaceTool!=SurfaceTool.Measure||surfaceToolResult is null)return;
        var feature=featureSecond??featureFirst;
        var text=feature?.Kind==SurfaceFeatureKind.Circle?$"{LocalText.Get("Radius")}: {feature.Radius:0.###} mm\n{LocalText.Get("Diameter")}: {feature.Radius*2:0.###} mm\n":"";
        if(featureSecond is {} b&&featureFirst is {} a)
        {
            try
            {
                var m=SurfaceFeatureGeometry.Measure(a,b);var lines=new List<string>();
                if(m.Angle is {} angle)lines.Add($"{LocalText.Get("Angle")}: {angle.Angle*180/Math.PI:0.###}°");
                var showStrict=m.DistanceStrict is {} strict&&(m.DistanceInfinite is not {} inf||Math.Abs(strict.Dist-inf.Dist)>MeasureCompute.Epsilon);
                if(m.DistanceInfinite is {} infinite)lines.Add($"{LocalText.Get(showStrict?"Perpendicular distance":"Distance")}: {infinite.Dist:0.###} mm");
                if(showStrict)lines.Add($"{LocalText.Get("Direct distance")}: {m.DistanceStrict!.Value.Dist:0.###} mm");
                if(m.DistanceXyz is {} xyz&&xyz.Norm()>MeasureCompute.Epsilon)lines.Add($"{LocalText.Get("Distance XYZ")}: ({xyz.X:0.###}, {xyz.Y:0.###}, {xyz.Z:0.###}) mm");
                // Kept from the current panel: two circles also show their centre distance.
                if(a.Kind==SurfaceFeatureKind.Circle&&b.Kind==SurfaceFeatureKind.Circle&&SurfaceFeatureGeometry.Measure(a,b,circleCenters:true).DistanceStrict is {} centers)
                    lines.Add($"{LocalText.Get("Center distance")}: {centers.Dist:0.###} mm");
                text+=string.Join("\n",lines);
            }
            catch(InvalidOperationException ex){text+=LocalText.Get(ex.Message);}
        }
        else if(featureFirst is not null)text+=LocalText.Get("First feature selected. Click the second feature.");
        surfaceToolResult.Text=text;
    }
    private void RenderFeatureMeasurement(SurfaceFeature? a,SurfaceFeature? b)
    {
        if(a is not null&&b is not null)
        {
            try{if(SurfaceFeatureGeometry.MeasurePoints(SurfaceFeatureGeometry.Measure(a,b)) is {} m){viewport.SetSurfaceFeatures(a,b,m.A,m.B);return;}}
            catch(InvalidOperationException){}
        }
        viewport.SetSurfaceFeatures(a,b);
    }
}
