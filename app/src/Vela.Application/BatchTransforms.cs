using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

/// <summary>One step of a batch transform (D-AUT-005): a whole object (every instance) or one of its parts, turned by
/// <see cref="Rotate"/> (degrees about the world axes, X then Y then Z, about <see cref="About"/> or the target's bounding box
/// centre), then transformed by <see cref="Matrix"/> (row-major 4x4 world transform applied after the current pose), then moved by
/// <see cref="By"/> or with its bounding box centre to <see cref="To"/> (null entries leave that axis). All in world coordinates.</summary>
public sealed record BatchTransformStep(int Object, int? Part, double[]? Rotate = null, double[]? About = null, double[]? Matrix = null,
    double?[]? By = null, double?[]? To = null);

/// <summary>The edits of a batch (absolute targets, one undo step together) and, per target, the world box the steps put it in before
/// the bed rule.</summary>
public sealed record BatchTransformPlan(IReadOnlyList<TransformEdit> Edits, IReadOnlyDictionary<(int Object, int Part), (double[] Min, double[] Max)> Expected);

public static class BatchTransforms
{
    /// <summary>Applies the steps in order to the shown scene (<paramref name="scene"/>, <paramref name="meshes"/>): each step sees
    /// the result of the ones before. Throws <see cref="InvalidDataException"/> for a target the scene does not have or a singular
    /// matrix.</summary>
    public static BatchTransformPlan Plan(JsonElement scene, IReadOnlyList<RenderMesh> meshes, IReadOnlyList<BatchTransformStep> steps)
    {
        var objects = scene.GetProperty("objects");
        var instances = new Dictionary<(int Object, int Instance), double[]>();
        var volumes = new Dictionary<(int Object, int Volume), double[]>();
        double[] Instance(int o, int i) => instances.TryGetValue((o, i), out var m) ? m : ModelTransforms.InstanceMatrix(scene, o, i);
        double[] Volume(int o, int v) => volumes.TryGetValue((o, v), out var m) ? m : ModelTransforms.VolumeMatrix(scene, o, v);
        // Shown mesh -> its vertices in the current pose: current(I * V) * shown(I * V)^-1 * mesh transform.
        var shownInverse = new Dictionary<RenderMesh, double[]>(ReferenceEqualityComparer.Instance);
        double[] World(RenderMesh mesh)
        {
            if (!shownInverse.TryGetValue(mesh, out var inverse))
            {
                inverse = ModelTransforms.Multiply(ModelTransforms.Invert(ModelTransforms.Multiply(ModelTransforms.InstanceMatrix(scene, mesh.ObjectIndex, mesh.InstanceIndex),
                    ModelTransforms.VolumeMatrix(scene, mesh.ObjectIndex, mesh.VolumeIndex))), Floats(mesh.Transform));
                shownInverse[mesh] = inverse;
            }
            return ModelTransforms.Multiply(ModelTransforms.Multiply(Instance(mesh.ObjectIndex, mesh.InstanceIndex), Volume(mesh.ObjectIndex, mesh.VolumeIndex)), inverse);
        }
        IEnumerable<RenderMesh> Of(int o, int? p) => meshes.Where(m => m.ObjectIndex == o && (p is { } v ? m.VolumeIndex == v : m.IsModelPart));
        (double[] Min, double[] Max)? Box(int o, int? p)
        {
            double[] lo = [double.MaxValue, double.MaxValue, double.MaxValue], hi = [double.MinValue, double.MinValue, double.MinValue];
            foreach (var mesh in Of(o, p))
            {
                var t = World(mesh); var vertices = mesh.Mesh.Vertices.AsSpan();
                for (var k = 0; k + 2 < vertices.Length; k += 3)
                    for (var a = 0; a < 3; a++)
                    {
                        var w = t[a * 4] * vertices[k] + t[a * 4 + 1] * vertices[k + 1] + t[a * 4 + 2] * vertices[k + 2] + t[a * 4 + 3];
                        lo[a] = Math.Min(lo[a], w); hi[a] = Math.Max(hi[a], w);
                    }
            }
            return lo[0] <= hi[0] ? (lo, hi) : null;
        }
        void Turn(BatchTransformStep step, double[] world)
        {
            var o = step.Object;
            if (step.Part is { } v)
            {
                // A part of instance 0, as the panel edits it: V' = I^-1 * W * I * V.
                var instance = Instance(o, 0);
                volumes[(o, v)] = ModelTransforms.Multiply(ModelTransforms.Multiply(ModelTransforms.Multiply(ModelTransforms.Invert(instance), world), instance), Volume(o, v));
            }
            else
                for (var i = 0; i < objects[o].GetProperty("instances").GetArrayLength(); i++) instances[(o, i)] = ModelTransforms.Multiply(world, Instance(o, i));
        }
        var touched = new List<(int Object, int Part)>();
        foreach (var step in steps)
        {
            if (step.Object < 0 || step.Object >= objects.GetArrayLength()) throw new InvalidDataException("No object " + step.Object + ".");
            if (step.Part is { } part && (part < 0 || part >= objects[step.Object].GetProperty("volumes").GetArrayLength()))
                throw new InvalidDataException("Object " + step.Object + " has no part " + part + ".");
            if (Box(step.Object, step.Part) is null) throw new InvalidDataException("Object " + step.Object + (step.Part is { } p0 ? " part " + p0 : "") + " is not drawn.");
            var key = (step.Object, step.Part ?? -1);
            if (!touched.Contains(key)) touched.Add(key);
            if (step.Rotate is { } degrees)
            {
                var centre = step.About ?? Centre(Box(step.Object, step.Part)!.Value);
                const double toRadians = Math.PI / 180;
                Turn(step, ModelTransforms.About(ModelTransforms.Rotation(degrees[0] * toRadians, degrees[1] * toRadians, degrees[2] * toRadians), centre[0], centre[1], centre[2]));
            }
            if (step.Matrix is { } matrix)
            {
                ModelTransforms.Invert(matrix);   // throws for a singular one
                Turn(step, matrix);
            }
            if (step.By is not null || step.To is not null)
            {
                var centre = Centre(Box(step.Object, step.Part)!.Value);
                var d = new double[3];
                for (var a = 0; a < 3; a++) d[a] = step.To is { } to ? (to[a] is { } x ? x - centre[a] : 0) : step.By![a] ?? 0;
                Turn(step, ModelTransforms.Translation(d[0], d[1], d[2]));
            }
        }
        var edits = new List<TransformEdit>();
        foreach (var ((o, i), m) in instances) edits.Add(new(o, i, -1, m));
        foreach (var ((o, v), m) in volumes) edits.Add(new(o, 0, v, m));
        var expected = new Dictionary<(int, int), (double[], double[])>();
        foreach (var (o, p) in touched) expected[(o, p)] = Box(o, p < 0 ? null : p)!.Value;
        return new(edits, expected);
    }

    private static double[] Centre((double[] Min, double[] Max) box) =>
        [(box.Min[0] + box.Max[0]) / 2, (box.Min[1] + box.Max[1]) / 2, (box.Min[2] + box.Max[2]) / 2];

    private static double[] Floats(FrozenBuffer<float> values)
    {
        var r = new double[16];
        for (var i = 0; i < 16; i++) r[i] = values[i];
        return r;
    }
}
