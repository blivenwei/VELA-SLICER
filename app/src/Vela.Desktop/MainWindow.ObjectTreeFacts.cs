using System.Runtime.CompilerServices;
using Avalonia.Threading;
using Vela.Application;
using Vela.Contracts;

namespace Vela.Desktop;

// What the object list needs from the meshes: the lowest point of each object (the sinking column) and the mesh statistics of
// each object and part (the warning mark). Both are counted once per mesh (and transform) off the UI thread; the list is
// rebuilt when a count finishes for the meshes still shown.
public sealed partial class MainWindow
{
    /// <summary>An object whose lowest model-part point is below this is sinking.</summary>
    internal const double SinkingThreshold = -0.001;

    private static readonly ConditionalWeakTable<MeshData, List<(float[] Transform, double MinZ)>> minZCache = new();
    private IReadOnlyList<RenderMesh>? objectTreeFactsFor;
    internal Task? ObjectTreeFactsOperation { get; private set; }

    private static bool TryCachedMinZ(RenderMesh mesh, out double minZ)
    {
        minZ = 0;
        if (!minZCache.TryGetValue(mesh.Mesh, out var list)) return false;
        lock (list)
            foreach (var (t, z) in list)
                if (SameTransform(t, mesh.Transform)) { minZ = z; return true; }
        return false;
    }

    private static bool SameTransform(float[] a, FrozenBuffer<float> b)
    {
        if (a.Length != b.Count) return false;
        for (var i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
        return true;
    }

    /// <summary>The mesh's lowest world Z, cached.</summary>
    internal static double MeshMinZ(RenderMesh mesh)
    {
        if (TryCachedMinZ(mesh, out var known)) return known;
        var t = mesh.Transform; var v = mesh.Mesh.Vertices;
        var min = double.MaxValue;
        for (var i = 0; i + 2 < v.Length; i += 3)
            min = Math.Min(min, (double)t[8] * v[i] + (double)t[9] * v[i + 1] + (double)t[10] * v[i + 2] + t[11]);
        if (min == double.MaxValue) min = 0;
        var list = minZCache.GetOrCreateValue(mesh.Mesh);
        lock (list) { if (list.Count > 16) list.RemoveAt(0); list.Add((t.ToArray(), min)); }
        return min;
    }

    /// <summary>The object's lowest model-part point over all its instances, or null while it is not counted.</summary>
    internal double? ObjectTreeMinZ(int objectIndex)
    {
        double? min = null;
        foreach (var mesh in ShownMeshes)
        {
            if (mesh.ObjectIndex != objectIndex || !mesh.IsModelPart) continue;
            if (!TryCachedMinZ(mesh, out var z)) { StartObjectTreeFacts(); return null; }
            min = min is { } m ? Math.Min(m, z) : z;
        }
        return min;
    }

    private bool AnyObjectSinking(int objectCount)
    {
        for (var o = 0; o < objectCount; o++) if (ObjectTreeMinZ(o) is < SinkingThreshold) return true;
        return false;
    }

    /// <summary>The mesh statistics of an object (every volume of its first instance) or a part, from the cache; null while they are
    /// not counted.</summary>
    internal ObjectInfoIssues? ObjectTreeIssues(int objectIndex, int volumeIndex)
    {
        var meshes = ShownMeshes.Where(m => m.ObjectIndex == objectIndex && m.InstanceIndex == 0 && (volumeIndex < 0 || m.VolumeIndex == volumeIndex)).ToArray();
        if (meshes.Length == 0) return null;
        var issues = ObjectInfo.CachedIssues(meshes);
        if (issues is null) StartObjectTreeFacts();
        return issues;
    }

    private void StartObjectTreeFacts()
    {
        var meshes = ShownMeshes;
        if (ReferenceEquals(objectTreeFactsFor, meshes) || closing) return;
        objectTreeFactsFor = meshes;
        ObjectTreeFactsOperation = CountAsync();
        async Task CountAsync()
        {
            try
            {
                await Task.Run(() =>
                {
                    foreach (var mesh in meshes) if (mesh.IsModelPart) MeshMinZ(mesh);
                    foreach (var group in meshes.Where(m => m.InstanceIndex == 0).GroupBy(m => m.ObjectIndex))
                    {
                        foreach (var mesh in group) ObjectInfo.Issues([mesh]);
                        ObjectInfo.Issues(group.ToArray());
                    }
                });
            }
            catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentException or InvalidOperationException)
            { Vela.Application.Diagnostics.AppLog.Warning("object-list", "mesh facts: " + ex.Message); return; }
            Dispatcher.UIThread.Post(() =>
            {
                if (closing || !ReferenceEquals(ShownMeshes, meshes) || !readonlyPlateObjectsMode || processObjectBody is null) return;
                BuildProcessObjectSurface(editor.Document.Snapshot());
            });
        }
    }
}
