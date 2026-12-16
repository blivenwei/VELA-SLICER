using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

/// <summary>The instance / part transforms of a selection edit, as Lix's Selection computes them before do_move / do_rotate /
/// do_scale, in the scene summary's row-major 4x4 matrices (double). Instance mode: an item names one instance or
/// (InstanceIndex -1) every instance of its object; Volume mode: the part of the item's instance (instance 0 when none).</summary>
public static partial class ModelTransforms
{
    public static double[] Identity() => [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];
    public static double[] Translation(double x, double y, double z) => [1, 0, 0, x, 0, 1, 0, y, 0, 0, 1, z, 0, 0, 0, 1];
    public static double[] Scaling(double x, double y, double z) => [x, 0, 0, 0, 0, y, 0, 0, 0, 0, z, 0, 0, 0, 0, 1];
    /// <summary>Rotation Rz * Ry * Rx (Lix Geometry::rotation_transform of Euler angles, radians).</summary>
    public static double[] Rotation(double x, double y, double z)
    {
        double cx = Math.Cos(x), sx = Math.Sin(x), cy = Math.Cos(y), sy = Math.Sin(y), cz = Math.Cos(z), sz = Math.Sin(z);
        return [cz * cy, cz * sy * sx - sz * cx, cz * sy * cx + sz * sx, 0,
                sz * cy, sz * sy * sx + cz * cx, sz * sy * cx - cz * sx, 0,
                -sy, cy * sx, cy * cx, 0,
                0, 0, 0, 1];
    }
    public static double[] Multiply(IReadOnlyList<double> a, IReadOnlyList<double> b)
    {
        var r = new double[16];
        for (var i = 0; i < 4; i++) for (var j = 0; j < 4; j++) { double v = 0; for (var k = 0; k < 4; k++) v += a[i * 4 + k] * b[k * 4 + j]; r[i * 4 + j] = v; }
        return r;
    }
    public static double[] Invert(IReadOnlyList<double> m)
    {
        double a = m[0], b = m[1], c = m[2], d = m[4], e = m[5], f = m[6], g = m[8], h = m[9], i = m[10];
        var det = a * (e * i - f * h) - b * (d * i - f * g) + c * (d * h - e * g);
        if (Math.Abs(det) < 1e-15) throw new InvalidOperationException("Singular transform.");
        var n = new double[9] { (e * i - f * h) / det, (c * h - b * i) / det, (b * f - c * e) / det, (f * g - d * i) / det, (a * i - c * g) / det,
            (c * d - a * f) / det, (d * h - e * g) / det, (b * g - a * h) / det, (a * e - b * d) / det };
        double tx = m[3], ty = m[7], tz = m[11];
        return [n[0], n[1], n[2], -(n[0] * tx + n[1] * ty + n[2] * tz), n[3], n[4], n[5], -(n[3] * tx + n[4] * ty + n[5] * tz),
                n[6], n[7], n[8], -(n[6] * tx + n[7] * ty + n[8] * tz), 0, 0, 0, 1];
    }
    public static double[] About(IReadOnlyList<double> m, double cx, double cy, double cz) => Multiply(Multiply(Translation(cx, cy, cz), m), Translation(-cx, -cy, -cz));
    public static (double X, double Y, double Z) ScaleOf(IReadOnlyList<double> m) =>
        (Math.Sqrt(m[0] * m[0] + m[4] * m[4] + m[8] * m[8]), Math.Sqrt(m[1] * m[1] + m[5] * m[5] + m[9] * m[9]), Math.Sqrt(m[2] * m[2] + m[6] * m[6] + m[10] * m[10]));
    private static (double X,double Y,double Z) RotationScaleOf(IReadOnlyList<double> m)
    {
        var (x,y,z)=ScaleOf(m);
        var determinant=m[0]*(m[5]*m[10]-m[6]*m[9])-m[1]*(m[4]*m[10]-m[6]*m[8])+m[2]*(m[4]*m[9]-m[5]*m[8]);
        return(determinant<0?-x:x,y,z);
    }
    /// <summary>Euler angles (radians, Rz * Ry * Rx) of the rotation part (scale removed).</summary>
    public static (double X, double Y, double Z) EulerOf(IReadOnlyList<double> m)
    {
        var (sx, sy, sz) = RotationScaleOf(m);
        double r00 = m[0] / sx, r10 = m[4] / sx, r20 = m[8] / sx, r21 = m[9] / sy, r22 = m[10] / sz, r01 = m[1] / sy, r11 = m[5] / sy;
        var s = Math.Sqrt(r00 * r00 + r10 * r10);
        return s >= 1e-6 ? (Math.Atan2(r21, r22), Math.Atan2(-r20, s), Math.Atan2(r10, r00)) : (0, Math.Atan2(-r20, s), Math.Atan2(-r01, r11));
    }

    internal static JsonElement ObjectAt(JsonElement scene, int o)
    {
        var objects = scene.GetProperty("objects");
        if (o < 0 || o >= objects.GetArrayLength()) throw new InvalidDataException("Object index out of range.");
        return objects[o];
    }
    private static double[] Read(JsonElement transform)
    {
        var values = transform.EnumerateArray().Select(x => x.GetDouble()).ToArray();
        if (values.Length != 16 || values.Any(x => !double.IsFinite(x))) throw new InvalidDataException("Invalid native transform.");
        return values;
    }
    public static double[] InstanceMatrix(JsonElement scene, int o, int i) => Read(ObjectAt(scene, o).GetProperty("instances")[i].GetProperty("transform"));
    public static double[] VolumeMatrix(JsonElement scene, int o, int v) => Read(ObjectAt(scene, o).GetProperty("volumes")[v].GetProperty("transform"));

    public static IReadOnlyList<(int Object, int Instance)> SelectedInstances(JsonElement scene, SceneSelection selection)
    {
        var result = new List<(int, int)>();
        foreach (var item in selection.Items.Where(x => x.VolumeIndex < 0))
        {
            var count = ObjectAt(scene, item.ObjectIndex).GetProperty("instances").GetArrayLength();
            foreach (var i in item.InstanceIndex < 0 ? Enumerable.Range(0, count) : [item.InstanceIndex])
                if (i < count && !result.Contains((item.ObjectIndex, i))) result.Add((item.ObjectIndex, i));
        }
        return result;
    }
    public static IReadOnlyList<(int Object, int Volume, int Instance)> SelectedVolumes(SceneSelection selection) =>
        selection.Items.Where(x => x.VolumeIndex >= 0).Select(x => (x.ObjectIndex, x.VolumeIndex, Math.Max(0, x.InstanceIndex))).Distinct().ToArray();

    /// <summary>A world transform <paramref name="world"/> (applied after the current pose) for every selected instance or part: an
    /// instance takes world * I; a part of instance I takes I^-1 * world * I * V. <paramref name="center"/>: per target, the world
    /// centre the transform acts about (null: the origin).</summary>
    public static IReadOnlyList<TransformEdit> Apply(JsonElement scene, SceneSelection selection, Func<(int Object, int Instance, int Volume), double[]> world)
    {
        var edits = new List<TransformEdit>();
        if (selection.Mode == SelectionMode.Volume && selection.Items.Any(x => x.VolumeIndex >= 0))
            foreach (var (o, v, i) in SelectedVolumes(selection))
            {
                var instance = InstanceMatrix(scene, o, i);
                edits.Add(new(o, i, v, Multiply(Multiply(Multiply(Invert(instance), world((o, i, v))), instance), VolumeMatrix(scene, o, v))));
            }
        else
            foreach (var (o, i) in SelectedInstances(scene, selection))
                edits.Add(new(o, i, -1, Multiply(world((o, i, -1)), InstanceMatrix(scene, o, i))));
        return edits;
    }

    /// <summary>The selection translated by a world displacement (relative world).</summary>
    public static IReadOnlyList<TransformEdit> Translate(JsonElement scene, SceneSelection selection, double dx, double dy, double dz,
        TransformCoordinateSystem coordinates = TransformCoordinateSystem.World)
    {
        var delta=Translation(dx,dy,dz);
        // Several instances of one object in object coordinates: each along its own axes.
        if(coordinates==TransformCoordinateSystem.Object && InstancesOfOneObject(scene,selection))
            return Apply(scene,selection,t=>InReference(InstanceAxes(scene,t.Object,t.Instance),delta));
        if(coordinates!=TransformCoordinateSystem.World)delta=InReference(ReferenceBasis(scene,selection,coordinates),delta);
        return Apply(scene,selection,_=>delta);
    }

    private static double[] WithTranslation(IReadOnlyList<double> linear, IReadOnlyList<double> translationFrom)
    {
        var r = linear.ToArray(); r[3] = translationFrom[3]; r[7] = translationFrom[7]; r[11] = translationFrom[11]; r[12] = r[13] = r[14] = 0; r[15] = 1; return r;
    }

    /// <summary>A single full instance turns about its own origin (Independent), anything else about <paramref name="center"/>;
    /// angles in radians, Rz * Ry * Rx.</summary>
    /// <remarks><paramref name="singleAboutOrigin"/> false: every target about <paramref name="center"/>, the selection's bounding
    /// sphere centre.</remarks>
    public static IReadOnlyList<TransformEdit> Rotate(JsonElement scene, SceneSelection selection, (double X, double Y, double Z) center, double rx, double ry, double rz,
        TransformCoordinateSystem coordinates = TransformCoordinateSystem.World, bool singleAboutOrigin = true)
    {
        var rotation = Rotation(rx,ry,rz);
        if(coordinates!=TransformCoordinateSystem.World)rotation=InReference(ReferenceBasis(scene,selection,coordinates),rotation);
        return RotateWorld(scene, selection, center, rotation, singleAboutOrigin);
    }

    /// <summary>The selection turned by a world linear transform <paramref name="rotation"/> (no translation), about the centre as
    /// <see cref="Rotate"/> picks it.</summary>
    public static IReadOnlyList<TransformEdit> RotateWorld(JsonElement scene, SceneSelection selection, (double X, double Y, double Z) center, double[] rotation,
        bool singleAboutOrigin = true)
    {
        var single = singleAboutOrigin ? SingleInstance(scene, selection) : null;
        return Apply(scene, selection, target =>
        {
            if (single is { } one && target.Volume < 0) { var m = InstanceMatrix(scene, one.Object, one.Instance); return About(rotation, m[3], m[7], m[11]); }
            return About(rotation, center.X, center.Y, center.Z);
        });
    }

    /// <summary>The Rotate panel's absolute fields for one instance or one part (world coordinates): its rotation becomes exactly the
    /// Euler angles <paramref name="target"/> (radians, Rz * Ry * Rx; a part's relative to its instance, as the fields show it), its
    /// scale and mirroring kept, turned about <paramref name="center"/> as <see cref="Rotate"/> picks it. Null for any other
    /// selection (a group applies the difference about the world axis, Bambu's panel).</summary>
    public static IReadOnlyList<TransformEdit>? SetRotation(JsonElement scene, SceneSelection selection, (double X, double Y, double Z) center,
        (double X, double Y, double Z) target, bool singleAboutOrigin = true)
    {
        double[] current; double[]? instance = null;
        if (SingleInstance(scene, selection) is { } one) current = InstanceMatrix(scene, one.Object, one.Instance);
        else if (SinglePart(selection) is { } part) { current = VolumeMatrix(scene, part.Object, part.Volume); instance = InstanceMatrix(scene, part.Object, part.Instance); }
        else return null;
        var (cx, cy, cz) = EulerOf(current);
        // Target rotation times the current one undone: the scale stays in the target's own axes.
        var delta = Multiply(Rotation(target.X, target.Y, target.Z), Transpose3(Rotation(cx, cy, cz)));
        if (instance is not null)
        {
            // A part's rotation is relative to its instance: the world turn is the instance's linear part around it.
            var linear = WithTranslation(instance, Identity());
            delta = Multiply(Multiply(linear, delta), Invert(linear));
        }
        return RotateWorld(scene, selection, center, delta, singleAboutOrigin);
    }

    private static double[] Transpose3(IReadOnlyList<double> m) =>
        [m[0], m[4], m[8], 0, m[1], m[5], m[9], 0, m[2], m[6], m[10], 0, 0, 0, 0, 1];

    /// <summary>The selection scaled by world factors about <paramref name="center"/>.</summary>
    public static IReadOnlyList<TransformEdit> Scale(JsonElement scene, SceneSelection selection, (double X, double Y, double Z) center, double kx, double ky, double kz,
        TransformCoordinateSystem coordinates = TransformCoordinateSystem.World)
    {
        var scale=Scaling(kx,ky,kz);
        // Several instances of one object in object coordinates: each along its own axes about the common centre.
        if(coordinates==TransformCoordinateSystem.Object && InstancesOfOneObject(scene,selection))
            return Apply(scene,selection,t=>About(InReference(InstanceAxes(scene,t.Object,t.Instance),scale),center.X,center.Y,center.Z));
        if(coordinates!=TransformCoordinateSystem.World)scale=InReference(ReferenceBasis(scene,selection,coordinates),scale);
        var delta=About(scale,center.X,center.Y,center.Z);
        return Apply(scene,selection,_=>delta);
    }

    /// <summary>Every target keeps its position and takes <paramref name="linear"/> (the rotation when the tool opened) or, null,
    /// its scale without rotation (real zeros).</summary>
    public static IReadOnlyList<TransformEdit> ResetRotation(JsonElement scene, SceneSelection selection, IReadOnlyDictionary<(int Object, int Instance, int Volume), double[]>? linear)
    {
        double[] Reset((int Object, int Instance, int Volume) target, double[] current)
        {
            if (linear is not null && linear.TryGetValue(target, out var initial)) return WithTranslation(initial, current);
            var (sx, sy, sz) = RotationScaleOf(current);
            return WithTranslation(Scaling(sx, sy, sz), current);
        }
        var edits = new List<TransformEdit>();
        if (selection.Mode == SelectionMode.Volume && selection.Items.Any(x => x.VolumeIndex >= 0))
            foreach (var (o, v, i) in SelectedVolumes(selection)) edits.Add(new(o, i, v, Reset((o, i, v), VolumeMatrix(scene, o, v))));
        else
            foreach (var (o, i) in SelectedInstances(scene, selection)) edits.Add(new(o, i, -1, Reset((o, i, -1), InstanceMatrix(scene, o, i))));
        return edits;
    }

    public static IReadOnlyDictionary<(int Object, int Instance, int Volume), double[]> Matrices(JsonElement scene, SceneSelection selection)
    {
        var result = new Dictionary<(int, int, int), double[]>();
        if (selection.Mode == SelectionMode.Volume && selection.Items.Any(x => x.VolumeIndex >= 0))
            foreach (var (o, v, i) in SelectedVolumes(selection)) result[(o, i, v)] = VolumeMatrix(scene, o, v);
        else
            foreach (var (o, i) in SelectedInstances(scene, selection)) result[(o, i, -1)] = InstanceMatrix(scene, o, i);
        return result;
    }

    public static (int Object, int Instance)? SingleInstance(JsonElement scene, SceneSelection selection) =>
        selection.Mode == SelectionMode.Instance && SelectedInstances(scene, selection) is { Count: 1 } one ? one[0] : null;
    public static (int Object, int Volume, int Instance)? SinglePart(SceneSelection selection) =>
        selection.Mode == SelectionMode.Volume && SelectedVolumes(selection) is { Count: 1 } one ? one[0] : null;
}

/// <summary>What the object manipulation panel shows for a selection (World coordinates): Position = the instance offset of a
/// single full instance, else the selection box centre; Rotation = Euler angles (degrees) of a single instance / part (zero for
/// a group); Scale = world box size / unscaled box size in percent (100 for a group); Size = the world box size; Center = the
/// box centre.</summary>
public sealed record SelectionPose(string Kind, (double X, double Y, double Z) Position, (double X, double Y, double Z) Rotation,
    (double X, double Y, double Z) ScalePercent, (double X, double Y, double Z) Size, (double X, double Y, double Z) Center,
    (double X, double Y, double Z) UnscaledSize)
{
    /// <summary>Kind: "instance" (single full instance), "part", "group". Null without a selection or geometry.</summary>
    public static SelectionPose? Of(JsonElement scene, IReadOnlyList<RenderMesh> meshes, SceneSelection selection,
        TransformCoordinateSystem coordinates = TransformCoordinateSystem.World)
    {
        if (selection.IsEmpty) return null;
        var basis = ModelTransforms.ReferenceBasis(scene, selection, coordinates);
        var inverseBasis = ModelTransforms.Invert(basis);
        var single = ModelTransforms.SingleInstance(scene, selection);
        var part = ModelTransforms.SinglePart(selection);
        // Model parts, and the modifier-like volumes the selection names itself (a selected modifier alone is measured as itself).
        var selected = meshes.Where(m => selection.Contains(m) && (m.IsModelPart || selection.Items.Any(i => i.VolumeIndex >= 0 && i.Matches(m)))).ToArray();
        if (single is { } only) selected = meshes.Where(m => m.ObjectIndex == only.Object && m.InstanceIndex == only.Instance && m.IsModelPart).ToArray();
        if (selected.Length == 0) return null;
        (double[] Min, double[] Max) Box(Func<RenderMesh, double[]> transform)
        {
            double[] lo = [double.MaxValue, double.MaxValue, double.MaxValue], hi = [double.MinValue, double.MinValue, double.MinValue];
            foreach (var mesh in selected)
            {
                var m = coordinates==TransformCoordinateSystem.World?transform(mesh):ModelTransforms.Multiply(inverseBasis, transform(mesh)); var v = mesh.Mesh.Vertices;
                for (var i = 0; i + 2 < v.Length; i += 3)
                    for (var a = 0; a < 3; a++)
                    {
                        var w = m[a * 4] * v[i] + m[a * 4 + 1] * v[i + 1] + m[a * 4 + 2] * v[i + 2] + m[a * 4 + 3];
                        lo[a] = Math.Min(lo[a], w); hi[a] = Math.Max(hi[a], w);
                    }
            }
            return (lo, hi);
        }
        static double[] Matrix(RenderMesh mesh) { var r = new double[16]; for (var i = 0; i < 16; i++) r[i] = mesh.Transform[i]; return r; }
        var (min, max) = Box(Matrix);
        var size = (max[0] - min[0], max[1] - min[1], max[2] - min[2]);
        var referenceCenter = ((min[0] + max[0]) / 2, (min[1] + max[1]) / 2, (min[2] + max[2]) / 2);
        var center = ModelTransforms.Point(basis, referenceCenter);
        static double Deg(double radians) { var d = radians * 180 / Math.PI; return Math.Abs(d) < 0.001 ? 0 : d; }
        if (single is { } s)
        {
            var instance = ModelTransforms.InstanceMatrix(scene, s.Object, s.Instance);
            var (sx, sy, sz) = ModelTransforms.ScaleOf(instance);
            var strip = ModelTransforms.Multiply(ModelTransforms.Multiply(instance, ModelTransforms.Scaling(1 / sx, 1 / sy, 1 / sz)), ModelTransforms.Invert(instance));
            var (umin, umax) = Box(mesh => ModelTransforms.Multiply(strip, Matrix(mesh)));
            var unscaled = (umax[0] - umin[0], umax[1] - umin[1], umax[2] - umin[2]);
            var (rx, ry, rz) = ModelTransforms.EulerOf(instance);
            return new("instance", coordinates == TransformCoordinateSystem.World ? (instance[3], instance[7], instance[11]) : (0,0,0),
                (Deg(rx), Deg(ry), Deg(rz)), Percent(size, unscaled), size, center, unscaled);
        }
        if (part is { } p)
        {
            var volume = ModelTransforms.VolumeMatrix(scene, p.Object, p.Volume);
            var (sx, sy, sz) = ModelTransforms.ScaleOf(volume);
            var unscale = ModelTransforms.Scaling(1 / sx, 1 / sy, 1 / sz);
            var (umin, umax) = Box(mesh => ModelTransforms.Multiply(Matrix(mesh), unscale));
            var unscaled = (umax[0] - umin[0], umax[1] - umin[1], umax[2] - umin[2]);
            var (rx, ry, rz) = ModelTransforms.EulerOf(volume);
            var position = center;
            if (coordinates == TransformCoordinateSystem.Local) position = (0,0,0);
            else if (coordinates == TransformCoordinateSystem.Object)
            {
                var instance = ModelTransforms.InstanceMatrix(scene,p.Object,p.Instance);
                position = ModelTransforms.Point(inverseBasis,(center.Item1-instance[3],center.Item2-instance[7],center.Item3-instance[11]));
            }
            return new("part", position, (Deg(rx), Deg(ry), Deg(rz)), Percent(size, unscaled), size, center, unscaled);
        }
        // A group shows its box centre in world coordinates; in other coordinates the move fields start at 0 (relative).
        return new("group", coordinates == TransformCoordinateSystem.World ? center : (0, 0, 0), (0, 0, 0), (100, 100, 100), size, center, size);
    }
    private static (double, double, double) Percent((double X, double Y, double Z) size, (double X, double Y, double Z) unscaled) =>
        (unscaled.X > 0 ? size.X / unscaled.X * 100 : 100, unscaled.Y > 0 ? size.Y / unscaled.Y * 100 : 100, unscaled.Z > 0 ? size.Z / unscaled.Z * 100 : 100);
}
