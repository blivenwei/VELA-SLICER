using System.Numerics;
using Vela.Contracts;

namespace Vela.Application;

public sealed partial class EditorSession
{
    // One world Z band across the solid parts of the picked object's instance. Other instances share the resulting part annotation.
    private static IReadOnlyList<PaintStrokeRequest> HeightRangeRequests(SceneSnapshot snapshot, PaintStrokeRequest request, IReadOnlyList<RenderMesh>? drawn = null)
    {
        var meshes = (drawn ?? snapshot.Geometry!.Meshes)
            .Where(m => m.ObjectIndex == request.ObjectIndex && m.InstanceIndex == request.InstanceIndex && m.IsModelPart).ToArray();
        var picked = meshes.FirstOrDefault(m => m.VolumeIndex == request.VolumeIndex)
            ?? throw new ArgumentException("Height range instance is not in the scene.");
        if (request.Points.Any(p => p.Facet < 0 || p.Facet >= picked.Mesh.Indices.Count / 3
            || !float.IsFinite(p.Hit.X) || !float.IsFinite(p.Hit.Y) || !float.IsFinite(p.Hit.Z)))
            throw new ArgumentException("Invalid height range surface hit.");

        static float Z(RenderMesh mesh, Vector3 point) => mesh.Transform[8] * point.X + mesh.Transform[9] * point.Y
            + mesh.Transform[10] * point.Z + mesh.Transform[11];
        // Coalesced pointer samples sweep a continuous world-height band, including gaps between native requests.
        var bottom = request.HeightBottom ?? request.Points.Min(p => Z(picked, p.Hit));
        var top = request.HeightBottom is not null ? bottom + request.Height : request.Points.Max(p => Z(picked, p.Hit)) + request.Height;
        if (!float.IsFinite(bottom) || !float.IsFinite(top) || bottom < -1000000 || top > 1000000 || top - bottom > 1000)
            throw new ArgumentException("Height range exceeds the world coordinate budget.");
        var first = request with { Points = [request.Points[0]], HeightBottom = bottom, Height = top - bottom };
        var result = new List<PaintStrokeRequest> { first };
        var summary = snapshot.ProjectAuthority?.Summary ?? snapshot.Geometry!.Json;
        bool Solid(int volume)
        {
            if (!summary.TryGetProperty("objects", out var objects) || objects.GetArrayLength() <= request.ObjectIndex) return true;
            if (!objects[request.ObjectIndex].TryGetProperty("volumes", out var parts) || parts.GetArrayLength() <= volume) return true;
            return !parts[volume].TryGetProperty("type", out var type) || type.GetInt32() == 0;
        }
        foreach (var part in meshes.DistinctBy(m => m.VolumeIndex)
            .Where(m => m.VolumeIndex >= 0 && m.VolumeIndex != request.VolumeIndex && Solid(m.VolumeIndex)))
        {
            var vertices = part.Mesh.Vertices;
            var indices = part.Mesh.Indices;
            Vector3 Vertex(uint index) => new(vertices[(int)index * 3], vertices[(int)index * 3 + 1], vertices[(int)index * 3 + 2]);
            for (var facet = 0; facet < indices.Length / 3; facet++)
            {
                var a = Vertex(indices[facet * 3]); var b = Vertex(indices[facet * 3 + 1]); var c = Vertex(indices[facet * 3 + 2]);
                var za = Z(part, a); var zb = Z(part, b); var zc = Z(part, c);
                if (MathF.Max(za, MathF.Max(zb, zc)) < bottom || MathF.Min(za, MathF.Min(zb, zc)) > top) continue;
                result.Add(first with { VolumeIndex = part.VolumeIndex, Points = [(facet, (a + b + c) / 3)] });
                break;
            }
        }
        return result;
    }
}
