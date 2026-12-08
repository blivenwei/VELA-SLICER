using System.Numerics;
using System.Runtime.CompilerServices;
using Vela.Contracts;
namespace Vela.Application;

/// <summary>Overlay triangles straight from paint_color strings: the split tree of TriangleSelector deserialize / perform_split.
/// Chunk results are cached per immutable PaintChunk, so a stroke or undo only decodes the chunks it changed.</summary>
public static class PaintGeometry
{
    private sealed class ChunkGeometry(MeshData mesh, Dictionary<int, float[]> states) { public MeshData Mesh = mesh; public Dictionary<int, float[]> States = states; }
    private static readonly ConditionalWeakTable<PaintChunk, ChunkGeometry> cache = new();

    public static PaintOverlay Build(VolumePaint paint, MeshData mesh)
    {
        if (mesh.Indices.Count / 3 != paint.TriangleCount) throw new InvalidDataException("Paint does not match the part mesh.");
        var perState = new SortedDictionary<int, List<float[]>>();
        foreach (var chunk in paint.Chunks)
        {
            var geometry = cache.TryGetValue(chunk, out var cached) && ReferenceEquals(cached.Mesh, mesh) ? cached : Decode(chunk, mesh);
            foreach (var (state, xyz) in geometry.States)
            {
                if (!perState.TryGetValue(state, out var list)) perState[state] = list = [];
                list.Add(xyz);
            }
        }
        var groups = perState.Select(entry =>
        {
            var vertices = new float[entry.Value.Sum(x => x.Length)];
            var at = 0;
            foreach (var part in entry.Value) { part.CopyTo(vertices, at); at += part.Length; }
            var indices = new uint[vertices.Length / 3];
            for (var i = 0; i < indices.Length; i++) indices[i] = (uint)i;
            return new PaintOverlayGroup(entry.Key, vertices, indices);
        }).ToArray();
        return new(paint.ObjectIndex, paint.VolumeIndex, groups);
    }

    private static ChunkGeometry Decode(PaintChunk chunk, MeshData mesh)
    {
        var states = new Dictionary<int, List<float>>();
        Vector3 Vertex(uint i) => new(mesh.Vertices[(int)i * 3], mesh.Vertices[(int)i * 3 + 1], mesh.Vertices[(int)i * 3 + 2]);
        foreach (var (triangle, hex) in chunk.Facets())
        {
            var bits = new List<bool>(hex.Length * 4);
            for (var c = hex.Length - 1; c >= 0; c--)
            {
                var value = hex[c] <= '9' ? hex[c] - '0' : hex[c] - 'A' + 10;
                for (var b = 0; b < 4; b++) bits.Add((value & (1 << b)) != 0);
            }
            var at = 0;
            int Nibble()
            {
                if (at + 4 > bits.Count) throw new InvalidDataException("Paint tree of triangle " + triangle + " is truncated.");
                var n = 0; for (var b = 0; b < 4; b++) n |= (bits[at++] ? 1 : 0) << b; return n;
            }
            void Node(Vector3 v0, Vector3 v1, Vector3 v2)
            {
                var code = Nibble();
                var sides = code & 0b11;
                if (sides == 0)
                {
                    var state = code >> 2;
                    if (state == 3) { var chunkValue = Nibble(); state = 3; while (chunkValue == 0b1111) { state += 15; chunkValue = Nibble(); } state += chunkValue; }
                    if (state == 0) return;
                    if (!states.TryGetValue(state, out var list)) states[state] = list = [];
                    list.Add(v0.X); list.Add(v0.Y); list.Add(v0.Z); list.Add(v1.X); list.Add(v1.Y); list.Add(v1.Z); list.Add(v2.X); list.Add(v2.Y); list.Add(v2.Z);
                    return;
                }
                var special = sides == 3 ? 0 : code >> 2;
                Span<Vector3> v = [v0, v1, v2];
                var (a, b, c) = (v[special], v[(special + 1) % 3], v[(special + 2) % 3]);
                static Vector3 Mid(Vector3 p, Vector3 q) => (p + q) * 0.5f;
                (Vector3, Vector3, Vector3)[] children = sides switch
                {
                    1 => [(a, b, Mid(c, b)), (Mid(c, b), c, a)],
                    2 => [(a, Mid(b, a), Mid(a, c)), (Mid(b, a), b, Mid(a, c)), (b, c, Mid(a, c))],
                    _ => [(a, Mid(b, a), Mid(a, c)), (Mid(b, a), b, Mid(c, b)), (Mid(c, b), c, Mid(a, c)), (Mid(b, a), Mid(c, b), Mid(a, c))],
                };
                for (var i = children.Length - 1; i >= 0; i--) Node(children[i].Item1, children[i].Item2, children[i].Item3);
            }
            var t = triangle * 3;
            Node(Vertex(mesh.Indices[t]), Vertex(mesh.Indices[t + 1]), Vertex(mesh.Indices[t + 2]));
        }
        var geometry = new ChunkGeometry(mesh, states.ToDictionary(x => x.Key, x => x.Value.ToArray()));
        cache.AddOrUpdate(chunk, geometry);
        return geometry;
    }
}
