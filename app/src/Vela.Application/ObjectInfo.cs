using System.Globalization;
using System.Text.Json;
using System.Runtime.CompilerServices;
using Vela.Contracts;

namespace Vela.Application;

/// <summary>What Bambu Studio's object info card shows for a selection.</summary>
public enum ObjectInfoKind { Tower, Parts, Objects, Object, Part }

/// <summary>Mesh statistics as the card reads them. Non-manifold vertices and repaired errors are not known to the
/// application.</summary>
public readonly record struct ObjectInfoIssues(int OpenEdges, int NonManifoldEdges, bool ReversedFaces)
{
    public bool HasError => NonManifoldEdges > 0 || ReversedFaces;
    public bool HasInfo => OpenEdges > 0;
    public bool HasAny => HasError || HasInfo;
}

/// <summary>The card's content. <c>Count</c>: selected parts or objects (Parts / Objects). <c>Issues</c> is null while the mesh
/// statistics are not known yet (<see cref="ObjectInfo.CachedIssues"/>); <c>IssueMeshes</c> are the meshes they are counted
/// on.</summary>
public sealed record ObjectInfoData(ObjectInfoKind Kind, int Count, string Name, (double X, double Y, double Z) Size, double Volume, long Triangles,
    ObjectInfoIssues? Issues, IReadOnlyList<RenderMesh>? IssueMeshes = null);

public static class ObjectInfo
{
    /// <summary>The content for the selection, or null when the card closes.</summary>
    /// <remarks><paramref name="issues"/> false: the mesh statistics are taken from the cache only (null when not counted yet).</remarks>
    public static ObjectInfoData? Of(JsonElement scene, IReadOnlyList<RenderMesh> meshes, SceneSelection selection, bool towerSelected, bool issues = true)
    {
        ObjectInfoIssues? Stats(RenderMesh[] list) => issues ? Issues(list) : CachedIssues(list);
        if (towerSelected && selection.IsEmpty) return new(ObjectInfoKind.Tower, 0, "", default, 0, 0, default);
        if (selection.IsEmpty || !scene.TryGetProperty("objects", out var objects)) return null;
        var selected = meshes.Where(selection.Contains).ToArray();
        var selCount = selected.Length;
        var objectIndices = selection.Items.Select(i => i.ObjectIndex).Distinct().ToArray();
        int InstanceCount(int o) => o >= 0 && o < objects.GetArrayLength() && objects[o].TryGetProperty("instances", out var a) ? a.GetArrayLength() : 0;
        var singleFullObject = selection.Mode == SelectionMode.Instance && objectIndices.Length == 1
            && ModelTransforms.SelectedInstances(scene, selection).Count == InstanceCount(objectIndices[0]) && InstanceCount(objectIndices[0]) > 0;
        if (selCount > 1 && !singleFullObject)
            return selection.Mode == SelectionMode.Volume
                ? new(ObjectInfoKind.Parts, selCount, "", default, 0, 0, default)
                : new(ObjectInfoKind.Objects, objectIndices.Length, "", default, 0, 0, default);
        if (objectIndices.Length != 1) return null;
        var o = objectIndices[0];
        if (o < 0 || o >= objects.GetArrayLength() || !objects[o].TryGetProperty("volumes", out var volumes) || volumes.GetArrayLength() == 0) return null;
        if (singleFullObject && InstanceCount(o) > 1) return null;
        var single = ModelTransforms.SingleInstance(scene, selection);
        var part = ModelTransforms.SinglePart(selection);
        if (single is null && part is null) return null;
        var instance = single?.Instance ?? part!.Value.Instance;
        if (instance < 0 || instance >= InstanceCount(o)) return null;
        var ofInstance = meshes.Where(m => m.ObjectIndex == o && m.InstanceIndex == instance).ToArray();
        if (part is { } p)
        {
            var mesh = ofInstance.FirstOrDefault(m => m.VolumeIndex == p.Volume);
            if (mesh is null) return null;
            return new(ObjectInfoKind.Part, 1, Name(volumes[p.Volume]), Size([mesh]), Volume([mesh]), Triangles(mesh), Stats([mesh]), [mesh]);
        }
        var parts = ofInstance.Where(m => m.IsModelPart).ToArray();
        return new(ObjectInfoKind.Object, 1, Name(objects[o]), Size(parts), Volume(parts), parts.Sum(Triangles), Stats(ofInstance), ofInstance);
    }

    private static string Name(JsonElement e) => e.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? "" : "";
    private static long Triangles(RenderMesh m) => m.Mesh.Indices.Length / 3;

    private static (double X, double Y, double Z) Size(IReadOnlyList<RenderMesh> meshes)
    {
        double[] lo = [double.MaxValue, double.MaxValue, double.MaxValue], hi = [double.MinValue, double.MinValue, double.MinValue];
        foreach (var mesh in meshes)
        {
            var t = mesh.Transform; var v = mesh.Mesh.Vertices;
            for (var i = 0; i + 2 < v.Length; i += 3)
                for (var a = 0; a < 3; a++)
                {
                    var w = (double)t[a * 4] * v[i] + (double)t[a * 4 + 1] * v[i + 1] + (double)t[a * 4 + 2] * v[i + 2] + t[a * 4 + 3];
                    lo[a] = Math.Min(lo[a], w); hi[a] = Math.Max(hi[a], w);
                }
        }
        return lo[0] > hi[0] ? (0, 0, 0) : (hi[0] - lo[0], hi[1] - lo[1], hi[2] - lo[2]);
    }

    /// <summary>The mesh volume times |det| of its transform, summed.</summary>
    private static double Volume(IReadOnlyList<RenderMesh> meshes)
    {
        var total = 0.0;
        foreach (var mesh in meshes)
        {
            var v = mesh.Mesh.Vertices; var idx = mesh.Mesh.Indices; var signed = 0.0;
            for (var k = 0; k + 2 < idx.Length; k += 3)
            {
                int a = (int)idx[k] * 3, b = (int)idx[k + 1] * 3, c = (int)idx[k + 2] * 3;
                double ax = v[a], ay = v[a + 1], az = v[a + 2], bx = v[b], by = v[b + 1], bz = v[b + 2], cx = v[c], cy = v[c + 1], cz = v[c + 2];
                signed += ax * (by * cz - bz * cy) - ay * (bx * cz - bz * cx) + az * (bx * cy - by * cx);
            }
            var t = mesh.Transform;
            double det = t[0] * ((double)t[5] * t[10] - (double)t[6] * t[9]) - t[1] * ((double)t[4] * t[10] - (double)t[6] * t[8]) + t[2] * ((double)t[4] * t[9] - (double)t[5] * t[8]);
            total += Math.Abs(signed / 6) * Math.Abs(det);
        }
        return total;
    }

    /// <summary>Open edges (one face), non-manifold edges (more than two faces) and reversed faces (an edge two faces walk the same
    /// way), with the vertices welded by position, summed over the meshes.</summary>
    public static ObjectInfoIssues Issues(IReadOnlyList<RenderMesh> meshes)
    {
        int open = 0, nonManifold = 0; var reversed = false;
        foreach (var mesh in meshes)
        {
            var one = MeshIssues(mesh.Mesh);
            open += one.OpenEdges; nonManifold += one.NonManifoldEdges; reversed |= one.ReversedFaces;
        }
        return new(open, nonManifold, reversed);
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<MeshData, StrongBox<ObjectInfoIssues>> issueCache = new();

    /// <summary>The statistics when every mesh has been counted already, else null (counting runs off the UI thread).</summary>
    public static ObjectInfoIssues? CachedIssues(IReadOnlyList<RenderMesh> meshes)
    {
        int open = 0, nonManifold = 0; var reversed = false;
        foreach (var mesh in meshes)
        {
            if (!issueCache.TryGetValue(mesh.Mesh, out var box)) return null;
            open += box.Value.OpenEdges; nonManifold += box.Value.NonManifoldEdges; reversed |= box.Value.ReversedFaces;
        }
        return new(open, nonManifold, reversed);
    }

    private static ObjectInfoIssues MeshIssues(MeshData data)
    {
        if (issueCache.TryGetValue(data, out var known)) return known.Value;
        int open = 0, nonManifold = 0; var reversed = false;
        {
            var v = data.Vertices; var idx = data.Indices;
            var weld = new Dictionary<(float, float, float), int>();
            int Id(uint i) { var key = (v[(int)i * 3], v[(int)i * 3 + 1], v[(int)i * 3 + 2]); if (!weld.TryGetValue(key, out var id)) weld[key] = id = weld.Count; return id; }
            var edges = new Dictionary<(int, int), (int Count, int Forward)>();
            for (var k = 0; k + 2 < idx.Length; k += 3)
            {
                int a = Id(idx[k]), b = Id(idx[k + 1]), c = Id(idx[k + 2]);
                if (a == b || b == c || a == c) continue;
                foreach (var (p, q) in new[] { (a, b), (b, c), (c, a) })
                {
                    var key = p < q ? (p, q) : (q, p);
                    edges.TryGetValue(key, out var e);
                    edges[key] = (e.Count + 1, e.Forward + (p < q ? 1 : 0));
                }
            }
            foreach (var (count, forward) in edges.Values)
            {
                if (count == 1) open++;
                else if (count > 2) nonManifold++;
                else if (forward != 1) reversed = true;
            }
        }
        var result = new ObjectInfoIssues(open, nonManifold, reversed);
        issueCache.AddOrUpdate(data, new StrongBox<ObjectInfoIssues>(result));
        return result;
    }

    public static string Number(double value)
    {
        if (value == 0) return "0";
        var g = value.ToString("G6", CultureInfo.InvariantCulture);
        var e = g.IndexOf('E');
        if (e < 0) return g;
        var mantissa = g[..e]; var exponent = int.Parse(g[(e + 1)..], CultureInfo.InvariantCulture);
        return mantissa + "e" + (exponent < 0 ? "-" : "+") + Math.Abs(exponent).ToString("00", CultureInfo.InvariantCulture);
    }
}
