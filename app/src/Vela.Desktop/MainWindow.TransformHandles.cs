using System.Numerics;
using Vela.Application;
using Vela.Contracts;
namespace Vela.Desktop;

public sealed partial class MainWindow
{
    private bool transformHandlesAttached;
    private SceneSelection? transformSelection;
    private bool TransformSelectionLocked() => editor.Plates.Any(p => p.Locked && p.Members.Any(m =>
        editor.Selection.Items.Any(s => s.ObjectIndex == m.ObjectIndex &&
            (editor.Selection.Mode == SelectionMode.Volume || s.InstanceIndex < 0 || s.InstanceIndex == m.InstanceIndex))));
    private void AttachTransformHandles()
    {
        if(transformHandlesAttached)return;transformHandlesAttached=true;
        Deactivated += (_, _) => viewport.ResetTransformKeys();
        viewport.TransformGizmoFinished += delta => {if(closing)return;if(CutHandleActive){OnCutRingFinished(delta);return;}if(StretchHandleActive){OnStretchRingFinished(delta);return;}if(!DecalHandleActive && !TextHandleActive)ModelEditOperation=CommitTransformHandleAsync(delta);};
        viewport.TransformGizmoFeedbackChanged += feedback =>
        {
            // the rings turn the cut plane; after the move handler, which sets the drag matrix after reporting the values
            if (CutHandleActive) { Avalonia.Threading.Dispatcher.UIThread.Post(CutRingFeedback); return; }
            if (StretchHandleActive) { Avalonia.Threading.Dispatcher.UIThread.Post(StretchRingFeedback); return; }   // the rings turn the stretch section
            // the values show in the tooltip at the pointer; the legacy panel shows them in its own line
            RefreshGizmoCursorTip();
            gizmoDragFeedback.IsVisible = GizmoLegacy && feedback is not null && ActiveGizmo != GizmoKind.None;
            if (feedback is not { } value) return;
            var unit=value.Mode switch {TransformGizmoMode.Move=>"mm",TransformGizmoMode.Rotate=>"°",_=>"%"};
            gizmoDragFeedback.Text=$"X {value.X:0.00}{unit}   Y {value.Y:0.00}{unit}   Z {value.Z:0.00}{unit}";
        };
        uniformScale.IsCheckedChanged += (_,_) => {viewport.CancelTransformGizmo();viewport.TransformUniformScale=uniformScale?.IsChecked==true;};
        viewport.TransformLegacy = GizmoLegacy;
    }
    internal void RefreshTransformHandles()
    {
        if(!transformHandlesAttached && uniformScale is not null)AttachTransformHandles();
        if (DecalHandleActive || TextHandleActive) return; // the text tools own the handle
        if (CutHandleActive || StretchHandleActive) return;   // the cut and stretch tools turn their planes with the rings
        if (busy) return; // Keep the frozen preview until the authoritative native readback replaces it.
        if (viewport.TransformGizmoDragging) return; // a confirmed commit does not interrupt a handle drag
        viewport.TransformLegacy = GizmoLegacy;
        // the prime tower takes the Move handle with X / Y
        if (!GizmoLegacy && ActiveGizmo == GizmoKind.Move && editor.Selection.IsEmpty && viewport.WipeTowerSelected && viewport.WipeTower is { } tower
            && ModelEditAvailable() && IsPresentationActive)
        {
            viewport.TransformCrossMark = null; viewport.TransformInstances = null;
            viewport.SetTowerTransformGizmo(new((float)(tower.X + tower.Width / 2 + viewport.WipeTowerOffset.X), (float)(tower.Y + tower.Depth / 2 + viewport.WipeTowerOffset.Y),
                (float)(tower.Height / 2)), editor.Document.Snapshot().Revision, new((float)tower.Width, (float)tower.Depth, (float)tower.Height));
            return;
        }
        if(ActiveGizmo==GizmoKind.None || !ModelEditAvailable() || editor.Selection.IsEmpty || ShownSceneJson is not {} scene || !IsPresentationActive || TransformSelectionLocked())
        {viewport.SetTransformGizmo(TransformGizmoMode.None,default,editor.Document.Snapshot().Revision);return;}
        if (gizmoPose is not { } pose)
        { viewport.SetTransformGizmo(TransformGizmoMode.None, default, editor.Document.Snapshot().Revision); return; }
        if(transformSelection!=editor.Selection){viewport.CancelTransformGizmo();transformSelection=editor.Selection;}
        var pivot=ActiveGizmo==GizmoKind.Rotate?GizmoRotationPivot(scene,pose):pose.Center;
        // Same single-instance rotation origin as ModelTransforms.Rotate / numeric panel (legacy).
        if(GizmoLegacy && ActiveGizmo==GizmoKind.Rotate && editor.Selection.Mode!=SelectionMode.Volume)
        {
            var instances=ModelTransforms.SelectedInstances(scene,editor.Selection);
            if(instances.Count==1){var (o,i)=instances[0];var m=ModelTransforms.InstanceMatrix(scene,o,i);pivot=(m[3],m[7],m[11]);}
        }
        viewport.TransformCrossMark = !GizmoLegacy && ActiveGizmo == GizmoKind.Move && gizmoCoordinateSystem == TransformCoordinateSystem.Object ? CrossMark(scene) : null;
        viewport.TransformInstances = GizmoLegacy ? null : TransformInstanceFrames(scene);
        viewport.TransformUniformScale=uniformScale?.IsChecked==true;
        viewport.TransformScaleOpposite=oppositeScale?.IsChecked==true;
        gizmoPrecisionHint.Text=LocalText.Get(ActiveGizmo switch {
            GizmoKind.Move=>"Hold Shift to snap to 1 mm.",
            GizmoKind.Scale=>"Hold Shift to snap to 5%.",
            _=>"Inner marks: 45°. Outer marks: 5°. Shift: 15°."});
        var b=ModelTransforms.ReferenceBasis(scene,editor.Selection,gizmoCoordinateSystem);
        // System.Numerics is row-vector; the native authority and Application helpers are column-vector.
        var basis=new Matrix4x4((float)b[0],(float)b[4],(float)b[8],0,(float)b[1],(float)b[5],(float)b[9],0,
            (float)b[2],(float)b[6],(float)b[10],0,0,0,0,1);
        viewport.SetTransformGizmo((TransformGizmoMode)(int)ActiveGizmo,new((float)pivot.X,(float)pivot.Y,(float)pivot.Z),editor.Document.Snapshot().Revision,
            basis,new((float)pose.Size.X,(float)pose.Size.Y,(float)pose.Size.Z));
    }
    /// <summary>The selected instance (or the first volume's instance) and its scaled axes.</summary>
    private (Vector3 Origin, Vector3 X, Vector3 Y, Vector3 Z)? CrossMark(System.Text.Json.JsonElement scene)
    {
        var selection = editor.Selection;
        (int Object, int Instance)? owner = ModelTransforms.SingleInstance(scene, selection)
            ?? (selection.Mode == SelectionMode.Volume && ModelTransforms.SelectedVolumes(selection) is { Count: > 0 } parts ? (parts[0].Object, parts[0].Instance)
            : ModelTransforms.SelectedInstances(scene, selection) is { Count: > 0 } all ? all[0] : null);
        if (owner is not { } o) return null;
        var m = ModelTransforms.InstanceMatrix(scene, o.Object, o.Instance);
        return (new((float)m[3], (float)m[7], (float)m[11]), new((float)m[0], (float)m[4], (float)m[8]), new((float)m[1], (float)m[5], (float)m[9]), new((float)m[2], (float)m[6], (float)m[10]));
    }

    /// <summary>The instances the Move / Scale handle acts on, so that its preview is what the release commits: per instance its
    /// own axes when several instances of one object are edited in object coordinates, and for a move the tops and the lift that
    /// keeps the object from going below the bed.</summary>
    private IReadOnlyList<Vela.Rendering.TransformInstanceFrame>? TransformInstanceFrames(System.Text.Json.JsonElement scene)
    {
        if (ActiveGizmo == GizmoKind.None) return null;
        var selection = editor.Selection;
        var own = ActiveGizmo == GizmoKind.Scale && gizmoCoordinateSystem == TransformCoordinateSystem.Object && ModelTransforms.InstancesOfOneObject(scene, selection)
            || ActiveGizmo == GizmoKind.Move && gizmoCoordinateSystem == TransformCoordinateSystem.Object && ModelTransforms.InstancesOfOneObject(scene, selection);
        var volumes = selection.Mode == SelectionMode.Volume;
        // Alt turns / scales each target about its own origin, except a single full instance; each selected part is its own target.
        var alt = ActiveGizmo is GizmoKind.Rotate or GizmoKind.Scale && ModelTransforms.SingleInstance(scene, selection) is null;
        if (ActiveGizmo != GizmoKind.Move && !own && !alt) return null;
        IEnumerable<(int Object, int Instance)> targets = volumes
            ? ModelTransforms.SelectedVolumes(selection).Select(p => (p.Object, p.Instance)).Distinct()
            : ModelTransforms.SelectedInstances(scene, selection);
        var frames = new List<Vela.Rendering.TransformInstanceFrame>();
        foreach (var (o, i) in targets)
        {
            var m = ModelTransforms.InstanceMatrix(scene, o, i);
            Matrix4x4? basis = null;
            if (own)
            {
                var b = ModelTransforms.InstanceAxes(scene, o, i);
                basis = new Matrix4x4((float)b[0], (float)b[4], (float)b[8], 0, (float)b[1], (float)b[5], (float)b[9], 0, (float)b[2], (float)b[6], (float)b[10], 0, 0, 0, 0, 1);
            }
            float moving = float.NegativeInfinity, still = float.NegativeInfinity;
            foreach (var mesh in ShownMeshes.Where(x => x.ObjectIndex == o && x.InstanceIndex == i && x.IsModelPart))
            {
                var t = mesh.Transform; var v = mesh.Mesh.Vertices; var top = float.NegativeInfinity;
                for (var k = 0; k + 2 < v.Length; k += 3) top = Math.Max(top, t[8] * v[k] + t[9] * v[k + 1] + t[10] * v[k + 2] + t[11]);
                if (!volumes || selection.Contains(mesh)) moving = Math.Max(moving, top); else still = Math.Max(still, top);
            }
            var lift = volumes ? new Vector3((float)m[2], (float)m[6], (float)m[10]) : Vector3.UnitZ;
            frames.Add(new(o, i, basis, ActiveGizmo == GizmoKind.Move ? moving : float.NaN, ActiveGizmo == GizmoKind.Move ? still : float.NaN, lift,
                new((float)m[3], (float)m[7], (float)m[11])));
        }
        if (alt && volumes)
            foreach (var (o, v, i) in ModelTransforms.SelectedVolumes(selection))
            {
                var world = ModelTransforms.Multiply(ModelTransforms.InstanceMatrix(scene, o, i), ModelTransforms.VolumeMatrix(scene, o, v));
                frames.Add(new(o, i, null, float.NaN, float.NaN, Vector3.UnitZ, new((float)world[3], (float)world[7], (float)world[11]), v));
            }
        return frames;
    }

    private (double X,double Y,double Z) GizmoRotationPivot(System.Text.Json.JsonElement scene,SelectionPose pose)
    {
        // the selection's bounding sphere centre
        if(!GizmoLegacy) return TransformGizmoGeometry.RotationSphere(ShownMeshes,editor.Selection,scene)?.Center ?? pose.Center;
        if(gizmoCoordinateSystem==TransformCoordinateSystem.Local && ModelTransforms.SinglePart(editor.Selection) is {} part)
        {
            var matrix=ModelTransforms.Multiply(ModelTransforms.InstanceMatrix(scene,part.Object,part.Instance),ModelTransforms.VolumeMatrix(scene,part.Object,part.Volume));
            return(matrix[3],matrix[7],matrix[11]);
        }
        return pose.Center;
    }
    private async Task CommitTransformHandleAsync(TransformGizmoDelta delta)
    {
        // Commits of earlier changes may have moved the revision meanwhile: the handle works on the shown scene.
        if(ShownSceneJson is not {} scene || editor.Selection.IsEmpty || !ModelEditAvailable())
        {viewport.CancelTransformGizmo();return;}
        IReadOnlyList<TransformEdit> edits;
        try
        {
            var w = delta.WorldMatrix;
            // what the preview drew per instance (own axes, the bed lift) is what is committed
            var own = delta.Instances?.ToDictionary(x => (x.ObjectIndex, x.InstanceIndex, x.VolumeIndex), x => x.WorldMatrix);
            edits = ModelTransforms.Apply(scene, editor.Selection, t => own is not null && (own.TryGetValue((t.Object, t.Instance, t.Volume), out var m)
                || own.TryGetValue((t.Object, t.Instance, -1), out m)) ? m : w);
        }
        catch(Exception ex) when(ex is InvalidOperationException or InvalidDataException or KeyNotFoundException or IndexOutOfRangeException)
        {viewport.CancelTransformGizmo();ReportEditFailure("transform",ErrorCode.InvalidArgument,ex.Message);return;}
        viewport.CancelTransformGizmo();
        var queued=RunTransformAsync(edits,delta.Mode==TransformGizmoMode.Move?TransformDrop.Move:TransformDrop.Rotate);
        RefreshTransformHandles();
        if (delta.Mode == TransformGizmoMode.Scale) ShowObjectInfo();
        await queued;
    }
}
