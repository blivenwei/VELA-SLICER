using System.Text.Json;
using Vela.Contracts;

namespace Vela.Application;

public enum TransformTool { Move, Rotate, Scale }

public static partial class ModelTransforms
{
    /// <summary>Groups use world axes; one instance has object axes, a single part additionally has local axes.</summary>
    public static IReadOnlyList<TransformCoordinateSystem> CoordinateSystems(JsonElement scene, SceneSelection selection) =>
        SinglePart(selection) is not null ? [TransformCoordinateSystem.World,TransformCoordinateSystem.Object,TransformCoordinateSystem.Local] :
        SingleInstance(scene,selection) is not null ? [TransformCoordinateSystem.World,TransformCoordinateSystem.Object] :
        [TransformCoordinateSystem.World];

    /// <summary>The coordinate list of each tool. Move: World, Object. Rotate: World only. Scale: World, Object, Part; a single
    /// full object has no Part, several objects only World. Several instances of one object have object coordinates too, each
    /// instance moving / scaling along its own axes; the box and handles use the first instance's axes. Their part coordinates are
    /// not offered: Bambu lists them, but an Instance-mode scale in local coordinates does nothing there.</summary>
    public static IReadOnlyList<TransformCoordinateSystem> CoordinateSystems(JsonElement scene, SceneSelection selection, TransformTool tool)
    {
        if (tool == TransformTool.Rotate) return [TransformCoordinateSystem.World];
        var parts = PartsOfOneInstance(selection);
        var objectAxes = parts || SingleInstance(scene, selection) is not null || InstancesOfOneObject(scene, selection);
        if (!objectAxes) return [TransformCoordinateSystem.World];
        return tool == TransformTool.Scale && parts
            ? [TransformCoordinateSystem.World, TransformCoordinateSystem.Object, TransformCoordinateSystem.Local]
            : [TransformCoordinateSystem.World, TransformCoordinateSystem.Object];
    }

    public static bool InstancesOfOneObject(JsonElement scene, SceneSelection selection) =>
        selection.Mode == SelectionMode.Instance && SelectedInstances(scene, selection) is { Count: > 1 } all && all.All(x => x.Object == all[0].Object);

    private static bool PartsOfOneInstance(SceneSelection selection) =>
        selection.Mode == SelectionMode.Volume && SelectedVolumes(selection) is { Count: > 0 } parts
        && parts.All(p => p.Object == parts[0].Object && p.Instance == parts[0].Instance);

    /// <summary>World-space reference axes without translation or scale, retaining reflection. A part under a non-uniformly scaled
    /// parent may have shear: polar orthogonalization removes that shear from the editing axes only. The original model matrix is
    /// never decomposed/rebuilt, preserving its signs and geometry. Several parts of one instance: Object = that instance, Part =
    /// the first selected part.</summary>
    public static double[] ReferenceBasis(JsonElement scene, SceneSelection selection, TransformCoordinateSystem coordinates)
    {
        if (coordinates == TransformCoordinateSystem.World) return Identity();
        var available = CoordinateSystems(scene, selection).Contains(coordinates)
            || CoordinateSystems(scene, selection, TransformTool.Scale).Contains(coordinates);
        if (!available) throw new InvalidOperationException("The coordinate system is unavailable for this selection.");
        double[] matrix;
        if (PartsOfOneInstance(selection))
        {
            var part = SelectedVolumes(selection)[0];
            matrix=InstanceMatrix(scene,part.Object,part.Instance);
            if(coordinates==TransformCoordinateSystem.Local) matrix=Multiply(matrix,VolumeMatrix(scene,part.Object,part.Volume));
        }
        else if(SingleInstance(scene,selection) is {} instance) matrix=InstanceMatrix(scene,instance.Object,instance.Instance);
        else if(coordinates==TransformCoordinateSystem.Object && InstancesOfOneObject(scene,selection))
        { var first=SelectedInstances(scene,selection)[0]; matrix=InstanceMatrix(scene,first.Object,first.Instance); }
        else throw new InvalidOperationException("Select one instance or one part for these coordinates.");
        return ReferenceAxes(matrix);
    }

    private static double[] ReferenceAxes(IReadOnlyList<double> matrix)
    {
        var axes=Identity();
        for(var column=0;column<3;column++)
        {
            var length=Math.Sqrt(matrix[column]*matrix[column]+matrix[4+column]*matrix[4+column]+matrix[8+column]*matrix[8+column]);
            if(!double.IsFinite(length)||length<1e-12) throw new InvalidOperationException("The selected transform has a degenerate axis.");
            for(var row=0;row<3;row++) axes[row*4+column]=matrix[row*4+column]/length;
        }
        for(var step=0;step<40;step++)
        {
            var inverse=Invert(axes);var next=Identity();var error=0.0;
            for(var row=0;row<3;row++) for(var column=0;column<3;column++)
            {
                var index=row*4+column;
                next[index]=.5*(axes[index]+inverse[column*4+row]);
                error=Math.Max(error,Math.Abs(next[index]-axes[index]));
            }
            axes=next;
            if(error<1e-12) return axes;
        }
        throw new InvalidOperationException("The selected transform has no stable editing axes.");
    }

    public static double[] InstanceAxes(JsonElement scene, int o, int i) => ReferenceAxes(InstanceMatrix(scene, o, i));

    public static double[] InReference(IReadOnlyList<double> basis, IReadOnlyList<double> delta) => Multiply(Multiply(basis,delta),Invert(basis));

    public static (double X,double Y,double Z) Point(IReadOnlyList<double> matrix,(double X,double Y,double Z) p) =>
        (matrix[0]*p.X+matrix[1]*p.Y+matrix[2]*p.Z+matrix[3],matrix[4]*p.X+matrix[5]*p.Y+matrix[6]*p.Z+matrix[7],matrix[8]*p.X+matrix[9]*p.Y+matrix[10]*p.Z+matrix[11]);
}
