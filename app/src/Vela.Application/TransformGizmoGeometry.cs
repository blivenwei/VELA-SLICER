using System.Text.Json;
using Vela.Contracts;

namespace Vela.Application;

/// <summary>Geometry for the Move / Rotate / Scale tools as Bambu Studio computes it: the rotation pivot (the selection's
/// smallest enclosing sphere) and the move's "not below the bed" rule (SINKING_MIN_Z_THRESHOLD 0.05 mm).</summary>
public static class TransformGizmoGeometry
{
    /// <summary>SINKING_MIN_Z_THRESHOLD.</summary>
    public const double SinkingMinZ = 0.05;

    public static ((double X, double Y, double Z) Center, double Radius) SmallestSphere(IReadOnlyList<(double X, double Y, double Z)> input)
    {
        if (input.Count == 0) return ((0, 0, 0), 0);
        var points = input.ToArray();
        var random = new Random(17);
        for (var i = points.Length - 1; i > 0; i--) { var j = random.Next(i + 1); (points[i], points[j]) = (points[j], points[i]); }
        var c = points[0]; var r2 = 0.0;
        for (var i = 1; i < points.Length; i++)
        {
            if (Inside(points[i], c, r2)) continue;
            (c, r2) = (points[i], 0);
            for (var j = 0; j < i; j++)
            {
                if (Inside(points[j], c, r2)) continue;
                (c, r2) = Two(points[i], points[j]);
                for (var k = 0; k < j; k++)
                {
                    if (Inside(points[k], c, r2)) continue;
                    (c, r2) = Three(points[i], points[j], points[k]);
                    for (var l = 0; l < k; l++)
                        if (!Inside(points[l], c, r2)) (c, r2) = Four(points[i], points[j], points[k], points[l]);
                }
            }
        }
        return (c, Math.Sqrt(r2));
    }

    private static bool Inside((double X, double Y, double Z) p, (double X, double Y, double Z) c, double r2) =>
        Dist2(p, c) <= r2 * (1 + 1e-12) + 1e-18;
    private static double Dist2((double X, double Y, double Z) a, (double X, double Y, double Z) b)
    { double x = a.X - b.X, y = a.Y - b.Y, z = a.Z - b.Z; return x * x + y * y + z * z; }
    private static ((double, double, double), double) Two((double X, double Y, double Z) a, (double X, double Y, double Z) b)
    { var c = ((a.X + b.X) / 2, (a.Y + b.Y) / 2, (a.Z + b.Z) / 2); return (c, Dist2(a, c)); }

    private static ((double X, double Y, double Z), double) Three((double X, double Y, double Z) a, (double X, double Y, double Z) b, (double X, double Y, double Z) c)
    {
        var best = Two(a, b);
        foreach (var candidate in new[] { Two(a, c), Two(b, c) }) if (candidate.Item2 > best.Item2) best = candidate;
        double ux = b.X - a.X, uy = b.Y - a.Y, uz = b.Z - a.Z, vx = c.X - a.X, vy = c.Y - a.Y, vz = c.Z - a.Z;
        double nx = uy * vz - uz * vy, ny = uz * vx - ux * vz, nz = ux * vy - uy * vx;
        var n2 = nx * nx + ny * ny + nz * nz;
        if (n2 < 1e-30) return best;
        double u2 = ux * ux + uy * uy + uz * uz, v2 = vx * vx + vy * vy + vz * vz;
        double wx = u2 * vx - v2 * ux, wy = u2 * vy - v2 * uy, wz = u2 * vz - v2 * uz;
        var center = (a.X + (wy * nz - wz * ny) / (2 * n2), a.Y + (wz * nx - wx * nz) / (2 * n2), a.Z + (wx * ny - wy * nx) / (2 * n2));
        return (center, Dist2(a, center));
    }

    private static ((double X, double Y, double Z), double) Four((double X, double Y, double Z) a, (double X, double Y, double Z) b, (double X, double Y, double Z) c, (double X, double Y, double Z) d)
    {
        double[,] m = { { b.X - a.X, b.Y - a.Y, b.Z - a.Z }, { c.X - a.X, c.Y - a.Y, c.Z - a.Z }, { d.X - a.X, d.Y - a.Y, d.Z - a.Z } };
        double N((double X, double Y, double Z) p) => p.X * p.X + p.Y * p.Y + p.Z * p.Z;
        double[] r = [(N(b) - N(a)) / 2, (N(c) - N(a)) / 2, (N(d) - N(a)) / 2];
        var det = m[0, 0] * (m[1, 1] * m[2, 2] - m[1, 2] * m[2, 1]) - m[0, 1] * (m[1, 0] * m[2, 2] - m[1, 2] * m[2, 0]) + m[0, 2] * (m[1, 0] * m[2, 1] - m[1, 1] * m[2, 0]);
        if (Math.Abs(det) < 1e-30) return Three(a, b, c);
        double Det(int column)
        {
            var t = (double[,])m.Clone();
            for (var row = 0; row < 3; row++) t[row, column] = r[row];
            return t[0, 0] * (t[1, 1] * t[2, 2] - t[1, 2] * t[2, 1]) - t[0, 1] * (t[1, 0] * t[2, 2] - t[1, 2] * t[2, 0]) + t[0, 2] * (t[1, 0] * t[2, 1] - t[1, 1] * t[2, 0]);
        }
        var center = (Det(0) / det, Det(1) / det, Det(2) / det);
        return (center, Dist2(a, center));
    }

    /// <summary>The selection's rotation pivot: the smallest sphere of the world vertices of every selected volume, modifiers
    /// included (a whole instance lists all its volumes).</summary>
    public static ((double X, double Y, double Z) Center, double Radius)? RotationSphere(IReadOnlyList<RenderMesh> meshes, SceneSelection selection, JsonElement scene)
    {
        var single = ModelTransforms.SingleInstance(scene, selection);
        var selected = single is { } only
            ? meshes.Where(m => m.ObjectIndex == only.Object && m.InstanceIndex == only.Instance)
            : meshes.Where(m => selection.Contains(m));
        var points = new List<(double, double, double)>();
        var seen = new HashSet<(double, double, double)>();
        foreach (var mesh in selected)
        {
            var t = mesh.Transform; var v = mesh.Mesh.Vertices;
            for (var i = 0; i + 2 < v.Length; i += 3)
            {
                var p = ((double)(t[0] * v[i] + t[1] * v[i + 1] + t[2] * v[i + 2] + t[3]),
                    (double)(t[4] * v[i] + t[5] * v[i + 1] + t[6] * v[i + 2] + t[7]),
                    (double)(t[8] * v[i] + t[9] * v[i + 1] + t[10] * v[i + 2] + t[11]));
                if (seen.Add(p)) points.Add(p);
            }
        }
        return points.Count == 0 ? null : SmallestSphere(points);
    }

    /// <summary>Selection::ensure_not_below_bed for a move: per instance the edits touch (an instance edit its instance, a part edit
    /// the instance it was picked in), when the instance's highest model-part point after the move is below
    /// <see cref="SinkingMinZ"/>, the difference is added to the instance offset Z, or to each moved part's own offset Z inside the
    /// instance (not a world lift when the instance is tilted). <paramref name="meshes"/> are the shown meshes before the edits.</summary>
    public static IReadOnlyList<TransformEdit> KeepAboveBed(JsonElement scene, IReadOnlyList<RenderMesh> meshes, IReadOnlyList<TransformEdit> edits)
    {
        var result = edits.ToList();
        foreach (var group in edits.Select((e, index) => (e, index)).GroupBy(x => (x.e.ObjectIndex, Instance: Math.Max(0, x.e.InstanceIndex), Part: x.e.VolumeIndex >= 0)))
        {
            var (o, i, part) = group.Key;
            var instance = ModelTransforms.InstanceMatrix(scene, o, i);
            var top = double.NegativeInfinity;
            foreach (var mesh in meshes.Where(m => m.ObjectIndex == o && m.InstanceIndex == i && m.IsModelPart))
            {
                double[] world;
                if (!part) world = ModelTransforms.Multiply(ModelTransforms.Multiply(group.First().e.Transform.ToArray(), ModelTransforms.Invert(instance)), Shown(mesh));
                else
                {
                    var partEdit = group.FirstOrDefault(x => x.e.VolumeIndex == mesh.VolumeIndex).e;
                    world = partEdit is not null ? ModelTransforms.Multiply(instance, partEdit.Transform.ToArray()) : Shown(mesh);
                }
                top = Math.Max(top, Top(world, mesh.Mesh.Vertices));
            }
            if (!double.IsFinite(top) || top >= SinkingMinZ) continue;
            var lift = SinkingMinZ - top;
            foreach (var (edit, index) in group)
            {
                var lifted = edit.Transform.ToArray(); lifted[11] += lift;
                result[index] = edit with { Transform = lifted };
            }
        }
        return result;
        static double[] Shown(RenderMesh mesh) { var r = new double[16]; for (var i = 0; i < 16; i++) r[i] = mesh.Transform[i]; return r; }
        static double Top(double[] m, FrozenBuffer<float> v)
        {
            var top = double.NegativeInfinity;
            for (var i = 0; i + 2 < v.Length; i += 3) top = Math.Max(top, m[8] * v[i] + m[9] * v[i + 1] + m[10] * v[i + 2] + m[11]);
            return top;
        }
    }
}
