using System.Runtime.CompilerServices;
using Vela.Contracts;

namespace Vela.Application;

/// <summary>Whether a part's mesh falls apart into several shells, as libslic3r its_is_splittable: two triangles belong to one
/// shell when they share a vertex. Vertices are joined by position, so a mesh stored with repeated corners counts as the
/// indexed set the original reads. The answer is kept per mesh.</summary>
public static class MeshSplit
{
    private static readonly ConditionalWeakTable<MeshData, StrongBox<bool>> Cache = new();

    public static bool IsSplittable(MeshData mesh) => Cache.GetValue(mesh, m => new StrongBox<bool>(Compute(m))).Value;

    private static bool Compute(MeshData mesh)
    {
        var xyz = mesh.Vertices.AsSpan(); var indices = mesh.Indices.AsSpan();
        var vertexCount = xyz.Length / 3;
        if (indices.Length < 6 || vertexCount == 0) return false;
        var ids = new int[vertexCount];
        var byPosition = new Dictionary<(float, float, float), int>(vertexCount);
        for (var i = 0; i < vertexCount; i++)
        {
            var key = (xyz[3 * i], xyz[3 * i + 1], xyz[3 * i + 2]);
            if (!byPosition.TryGetValue(key, out var id)) { id = byPosition.Count; byPosition.Add(key, id); }
            ids[i] = id;
        }
        var parent = new int[byPosition.Count];
        for (var i = 0; i < parent.Length; i++) parent[i] = i;
        int Find(int x) { while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; } return x; }
        void Union(int a, int b) { a = Find(a); b = Find(b); if (a != b) parent[a] = b; }
        int? first = null;
        for (var t = 0; t + 2 < indices.Length; t += 3)
        {
            uint a = indices[t], b = indices[t + 1], c = indices[t + 2];
            if (a >= vertexCount || b >= vertexCount || c >= vertexCount) continue;
            Union(ids[a], ids[b]); Union(ids[a], ids[c]);
            first ??= ids[a];
        }
        if (first is not { } start) return false;
        for (var t = 0; t + 2 < indices.Length; t += 3)
        {
            var a = indices[t];
            if (a < vertexCount && Find(ids[a]) != Find(start)) return true;
        }
        return false;
    }
}
