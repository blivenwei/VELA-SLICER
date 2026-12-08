using System.Numerics;
using Vela.Contracts;

namespace Vela.Rendering;

public readonly record struct PaintBrushCursor(Vector3 WorldCenter, Vector3 WorldNormal, float Radius, uint Color, bool Sphere = false, CameraBounds? HeightBounds = null);

public readonly record struct PaintOverlayRun(int FirstVertex, int VertexCount, int State);

/// <summary>CPU vertex assembly for paint overlays (the scene layout) and the brush cursor ring (xyz world + rgb, 24 bytes, unlit).</summary>
public static class PaintOverlayBuffer
{
    public const int RingSegments = 48;

    public static void Validate(IReadOnlyList<PaintOverlay> overlays)
    {
        ArgumentNullException.ThrowIfNull(overlays);
        foreach (var overlay in overlays)
        {
            if (overlay?.Groups is null) throw new ArgumentException("Paint overlay and groups are required.", nameof(overlays));
            foreach (var group in overlay.Groups)
            {
                if (group?.Vertices is null || group.Indices is null || group.Vertices.Length % 3 != 0 || group.Indices.Length % 3 != 0)
                    throw new ArgumentException("Paint overlay group must hold xyz vertices and triangle indices.", nameof(overlays));
                var count = (uint)(group.Vertices.Length / 3);
                foreach (var index in group.Indices)
                    if (index >= count) throw new ArgumentException("Paint overlay index is out of range.", nameof(overlays));
                foreach (var value in group.Vertices)
                    if (!float.IsFinite(value)) throw new ArgumentException("Paint overlay vertices must be finite.", nameof(overlays));
            }
        }
    }

    /// <summary>
    /// Each overlay is repeated for every scene mesh with the same (ObjectIndex, VolumeIndex), using that mesh's transform, in the
    /// scene's own layout (expanded triangles with face normals), so painted facets shade like the mesh under them. Groups whose state
    /// has no colour (0, negative or beyond stateColors) are skipped.
    /// </summary>
    public static float[] Build(IReadOnlyList<RenderMesh> scene, IReadOnlyList<PaintOverlay> overlays, IReadOnlyList<uint> stateColors) =>
        Build(scene, overlays, stateColors, null);

    /// <summary>As above; <paramref name="firstVertex"/> (scene count + 1 long) receives each scene mesh's first overlay vertex and,
    /// last, the vertex count.</summary>
    public static float[] Build(IReadOnlyList<RenderMesh> scene, IReadOnlyList<PaintOverlay> overlays, IReadOnlyList<uint> stateColors, int[]? firstVertex) =>
        Build(scene, overlays, stateColors, firstVertex, null);

    /// <summary>As above; <paramref name="runs"/> receives per scene mesh one run per drawn group (state and vertex range), so a
    /// <see cref="ScenePalette"/> can recolour a state without rebuilding the buffer.</summary>
    public static float[] Build(IReadOnlyList<RenderMesh> scene, IReadOnlyList<PaintOverlay> overlays, IReadOnlyList<uint> stateColors, int[]? firstVertex,
        PaintOverlayRun[][]? runs)
    {
        var byPart = new Dictionary<(int, int), List<PaintOverlay>>();
        foreach (var overlay in overlays)
        {
            if (overlay.ObjectIndex < 0) continue;
            if (!byPart.TryGetValue((overlay.ObjectIndex, overlay.VolumeIndex), out var list)) byPart[(overlay.ObjectIndex, overlay.VolumeIndex)] = list = [];
            list.Add(overlay);
        }
        bool Visible(PaintOverlayGroup g) => g.State >= 1 && g.State < stateColors.Count && g.Indices.Length > 0;
        long triangles = 0;
        foreach (var mesh in scene)
            if (byPart.TryGetValue((mesh.ObjectIndex, mesh.VolumeIndex), out var list))
                foreach (var group in list.SelectMany(x => x.Groups).Where(Visible)) triangles += group.Indices.Length / 3;
        var vertices = new float[checked((int)(triangles * 3 * SceneGeometry.Stride))];
        var v = 0;
        for (var m = 0; m < scene.Count; m++)
        {
            if (firstVertex is not null) firstVertex[m] = v / SceneGeometry.Stride;
            var mesh = scene[m];
            if (runs is not null) runs[m] = [];
            if (!byPart.TryGetValue((mesh.ObjectIndex, mesh.VolumeIndex), out var list)) continue;
            var meshRuns = runs is null ? null : new List<PaintOverlayRun>();
            foreach (var group in list.SelectMany(x => x.Groups).Where(Visible))
            {
                var start = v / SceneGeometry.Stride;
                SceneGeometry.Append(vertices, ref v, group.Vertices, group.Indices, mesh.Transform, SceneGeometry.ForRendering(stateColors[group.State]));
                if (meshRuns is not null && v / SceneGeometry.Stride > start)
                {
                    if (meshRuns.Count > 0 && meshRuns[^1] is var last && last.State == group.State && last.FirstVertex + last.VertexCount == start)
                        meshRuns[^1] = last with { VertexCount = last.VertexCount + v / SceneGeometry.Stride - start };
                    else meshRuns.Add(new(start, v / SceneGeometry.Stride - start, group.State));
                }
            }
            if (runs is not null) runs[m] = meshRuns!.ToArray();
        }
        if (firstVertex is not null) firstVertex[scene.Count] = v / SceneGeometry.Stride;
        return v == vertices.Length ? vertices : vertices[..v];
    }

    /// <summary>The triangles the runs overload draws for <paramref name="overlays"/>, counted per overlay (before the repetition per
    /// instance): decides where the overlay buffer is built.</summary>
    public static long Triangles(IReadOnlyList<PaintOverlay> overlays, IReadOnlyList<uint> stateColors) =>
        overlays.Sum(o => o.Groups.Where(g => g.State >= 1 && g.State < stateColors.Count).Sum(g => (long)g.Indices.Length / 3));

    /// <summary>As the runs overload, in the scene buffer's <see cref="PackedVertex"/> layout: the same triangles, ranges and runs.</summary>
    public static PackedVertex[] BuildPacked(IReadOnlyList<RenderMesh> scene, IReadOnlyList<PaintOverlay> overlays, IReadOnlyList<uint> stateColors,
        int[]? firstVertex, PaintOverlayRun[][]? runs, CancellationToken ct = default)
    {
        var byPart = new Dictionary<(int, int), List<PaintOverlay>>();
        foreach (var overlay in overlays)
        {
            if (overlay.ObjectIndex < 0) continue;
            if (!byPart.TryGetValue((overlay.ObjectIndex, overlay.VolumeIndex), out var list)) byPart[(overlay.ObjectIndex, overlay.VolumeIndex)] = list = [];
            list.Add(overlay);
        }
        bool Visible(PaintOverlayGroup g) => g.State >= 1 && g.State < stateColors.Count && g.Indices.Length > 0;
        long triangles = 0;
        foreach (var mesh in scene)
            if (byPart.TryGetValue((mesh.ObjectIndex, mesh.VolumeIndex), out var list))
                foreach (var group in list.SelectMany(x => x.Groups).Where(Visible)) triangles += group.Indices.Length / 3;
        var vertices = GC.AllocateUninitializedArray<PackedVertex>(checked((int)(triangles * 3)));
        var v = 0;
        for (var m = 0; m < scene.Count; m++)
        {
            ct.ThrowIfCancellationRequested();
            if (firstVertex is not null) firstVertex[m] = v;
            var mesh = scene[m];
            if (runs is not null) runs[m] = [];
            if (!byPart.TryGetValue((mesh.ObjectIndex, mesh.VolumeIndex), out var list)) continue;
            var meshRuns = runs is null ? null : new List<PaintOverlayRun>();
            foreach (var group in list.SelectMany(x => x.Groups).Where(Visible))
            {
                var start = v;
                v += SceneGeometry.AppendPacked(vertices, v, group.Vertices, group.Indices, mesh.Transform,
                    PackedVertex.PackColor(SceneGeometry.ForRendering(stateColors[group.State])), ct);
                if (meshRuns is not null && v > start)
                {
                    if (meshRuns.Count > 0 && meshRuns[^1] is var last && last.State == group.State && last.FirstVertex + last.VertexCount == start)
                        meshRuns[^1] = last with { VertexCount = last.VertexCount + v - start };
                    else meshRuns.Add(new(start, v - start, group.State));
                }
            }
            if (runs is not null) runs[m] = meshRuns!.ToArray();
        }
        if (firstVertex is not null) firstVertex[scene.Count] = v;
        return v == vertices.Length ? vertices : vertices[..v];
    }
    public static float[] BuildRing(PaintBrushCursor cursor)
    {
        float r = ((cursor.Color >> 16) & 255) / 255f, g = ((cursor.Color >> 8) & 255) / 255f, b = (cursor.Color & 255) / 255f;
        var result = new List<float>();
        void Vertex(Vector3 p) { result.Add(p.X); result.Add(p.Y); result.Add(p.Z); result.Add(r); result.Add(g); result.Add(b); }
        if (cursor.HeightBounds is { } bounds)
        {
            // Two world-Z boundary loops and four vertical edges, submitted as independent GL_LINES.
            foreach (var z in new[] { bounds.Minimum.Z, bounds.Maximum.Z })
            {
                var corners = new[] { new Vector3(bounds.Minimum.X, bounds.Minimum.Y, z), new(bounds.Maximum.X, bounds.Minimum.Y, z),
                    new(bounds.Maximum.X, bounds.Maximum.Y, z), new(bounds.Minimum.X, bounds.Maximum.Y, z) };
                for (var i = 0; i < 4; i++) { Vertex(corners[i]); Vertex(corners[(i + 1) % 4]); }
            }
            foreach (var x in new[] { bounds.Minimum.X, bounds.Maximum.X })
            foreach (var y in new[] { bounds.Minimum.Y, bounds.Maximum.Y })
            { Vertex(new(x,y,bounds.Minimum.Z)); Vertex(new(x,y,bounds.Maximum.Z)); }
            return result.ToArray();
        }
        var normal = cursor.WorldNormal.LengthSquared() > 0 ? Vector3.Normalize(cursor.WorldNormal) : Vector3.UnitZ;
        var u = Vector3.Normalize(Vector3.Cross(normal, MathF.Abs(normal.Z) < .9f ? Vector3.UnitZ : Vector3.UnitX));
        var w = Vector3.Cross(normal, u);
        var center = cursor.WorldCenter + normal * (cursor.Radius * .02f + .01f);
        void Ring(Vector3 a, Vector3 b)
        {
            for (var i = 0; i < RingSegments; i++)
            {
                var angle = i * MathF.Tau / RingSegments;
                Vertex(center + (a * MathF.Cos(angle) + b * MathF.Sin(angle)) * cursor.Radius);
            }
        }
        Ring(u,w);
        if (cursor.Sphere) { Ring(u,normal); Ring(w,normal); }
        return result.ToArray();
    }
}
