namespace Vela.Application;

/// <summary>The open edges of a triangle mesh as the original counts them after a cut (Bambu <c>its_num_open_edges</c>,
/// TriangleMesh.cpp 1919-1943): each triangle gives its three edges, an edge is the pair of its vertex indices with the smaller
/// first, and an edge that occurs exactly once is open. Vertices are not merged by position, the edges of a degenerate triangle
/// count, and an edge three or more triangles share is not open. The engine states the same number for the result objects of a cut.
/// The object info card's "open edges" (<see cref="ObjectInfo"/>) merges vertices by position first and can differ.</summary>
public static class MeshOpenEdges
{
    public static int Count(ReadOnlySpan<uint> indices)
    {
        var edges = new ulong[indices.Length - indices.Length % 3];
        for (var face = 0; face < edges.Length; face += 3)
            for (var i = 0; i < 3; i++)
            {
                uint v0 = indices[face + i], v1 = indices[face + (i + 1) % 3];
                if (v0 > v1) (v0, v1) = (v1, v0);
                edges[face + i] = (ulong)v0 << 32 | v1;
            }
        Array.Sort(edges);
        var open = 0;
        for (var i = 0; i < edges.Length;)
        {
            var j = i + 1;
            while (j < edges.Length && edges[j] == edges[i]) j++;
            if (j - i == 1) open++;
            i = j;
        }
        return open;
    }
}
