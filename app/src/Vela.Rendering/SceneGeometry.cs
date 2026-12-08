using System.Numerics;
using System.Runtime.InteropServices;
using Vela.Contracts;

namespace Vela.Rendering;

/// <summary>
/// Vertex layout of the prepare view's meshes and paint overlays: every triangle expanded to its own three vertices, each with the
/// world position, the triangle's face normal and the colour (Stride floats). As Lix GLModel::init_from(its): the normal comes
/// with the geometry, so shading does not depend on screen-space derivatives, which turn to noise on triangles of a pixel or two.
/// Triangles with an out-of-range index are skipped (as MeshPicker); a degenerate triangle gets +Z, so no normal is NaN.
/// </summary>
public static class SceneGeometry
{
    public const int Stride = 9;

    public static float[] Build(IReadOnlyList<RenderMesh> scene) => Build(scene, null);

    /// <summary>As <see cref="Build(IReadOnlyList{RenderMesh})"/>; <paramref name="firstVertex"/> (scene count + 1 long) receives each
    /// mesh's first vertex and, last, the vertex count.</summary>
    public static float[] Build(IReadOnlyList<RenderMesh> scene, int[]? firstVertex)
    {
        long triangles = 0;
        foreach (var mesh in scene) triangles += mesh.Mesh.Indices.Length / 3;
        var vertices = new float[checked((int)(triangles * 3 * Stride))];
        var v = 0;
        for (var m = 0; m < scene.Count; m++)
        {
            if (firstVertex is not null) firstVertex[m] = v / Stride;
            var mesh = scene[m];
            Append(vertices, ref v, mesh.Mesh.Vertices.AsSpan(), mesh.Mesh.Indices.AsSpan(), mesh.Transform,
                mesh.IsModelPart ? ForRendering(mesh.Color) : VolumeStyle(mesh.VolumeType).Color);
        }
        if (firstVertex is not null) firstVertex[scene.Count] = v / Stride;
        return v == vertices.Length ? vertices : vertices[..v];
    }

    /// <summary>The scene buffer as uploaded: the data of <see cref="Build(IReadOnlyList{RenderMesh}, int[])"/> in the
    /// <see cref="PackedVertex"/> layout, 24 bytes a vertex instead of 36. A mesh without out-of-range indices is filled in parallel
    /// blocks.</summary>
    public static PackedVertex[] BuildPacked(IReadOnlyList<RenderMesh> scene, int[]? firstVertex, CancellationToken ct = default)
    {
        long triangles = 0;
        foreach (var mesh in scene) triangles += mesh.Mesh.Indices.Length / 3;
        var vertices = GC.AllocateUninitializedArray<PackedVertex>(checked((int)(triangles * 3)));
        var v = 0;
        for (var m = 0; m < scene.Count; m++)
        {
            ct.ThrowIfCancellationRequested();
            if (firstVertex is not null) firstVertex[m] = v;
            var mesh = scene[m];
            var color = PackedVertex.PackColor(mesh.IsModelPart ? ForRendering(mesh.Color) : VolumeStyle(mesh.VolumeType).Color);
            v += AppendPacked(vertices, v, mesh.Mesh.Vertices.AsSpan(), mesh.Mesh.Indices.AsSpan(), mesh.Transform, color, ct);
        }
        if (firstVertex is not null) firstVertex[scene.Count] = v;
        return v == vertices.Length ? vertices : vertices[..v];
    }

    private const int ParallelTriangles = 1 << 15;

    /// <summary>Writes the triangles of one part at <paramref name="at"/> as <see cref="Append"/> does, the colour packed; returns the
    /// vertices written. Without out-of-range indices triangle t lands at at + 3 t, so large parts fill in parallel blocks.</summary>
    internal static unsafe int AppendPacked(PackedVertex[] destination, int at, ReadOnlySpan<float> positions, ReadOnlySpan<uint> indices,
        FrozenBuffer<float> transform, uint color, CancellationToken ct = default)
    {
        var count = (uint)(positions.Length / 3);
        var triangles = indices.Length / 3;
        var valid = true;
        for (var i = 0; i < triangles * 3; i++) if (indices[i] >= count) { valid = false; break; }
        fixed (float* positionPointer = positions)
        fixed (uint* indexPointer = indices)
        {
            if (!valid || triangles < 2 * ParallelTriangles)
            {
                var v = at;
                for (var t = 0; t < triangles; t++)
                    if (WriteTriangle(destination, v, positionPointer, indexPointer, t, count, transform, color)) v += 3;
                return v - at;
            }
            nint p = (nint)positionPointer, x = (nint)indexPointer;   // pinned until the loop below has ended
            Parallel.For(0, (triangles + ParallelTriangles - 1) / ParallelTriangles, new ParallelOptions { CancellationToken = ct }, block =>
            {
                var end = Math.Min(triangles, (block + 1) * ParallelTriangles);
                for (var t = block * ParallelTriangles; t < end; t++) WriteTriangle(destination, at + 3 * t, (float*)p, (uint*)x, t, count, transform, color);
            });
            return 3 * triangles;
        }
    }

    private static unsafe bool WriteTriangle(PackedVertex[] d, int v, float* positions, uint* indices, int t, uint count, FrozenBuffer<float> transform,
        uint color)
    {
        uint i0 = indices[3 * t], i1 = indices[3 * t + 1], i2 = indices[3 * t + 2];
        if (i0 >= count || i1 >= count || i2 >= count) return false;
        var a = MeshPicker.Transform(new ReadOnlySpan<float>(positions + i0 * 3, 3), transform);
        var p = MeshPicker.Transform(new ReadOnlySpan<float>(positions + i1 * 3, 3), transform);
        var c = MeshPicker.Transform(new ReadOnlySpan<float>(positions + i2 * 3, 3), transform);
        var normal = FaceNormal(a, p, c);
        d[v] = new(a, normal, color); d[v + 1] = new(p, normal, color); d[v + 2] = new(c, normal, color);
        return true;
    }

    internal static Vector3 FaceNormal(Vector3 a, Vector3 p, Vector3 c)
    {
        var normal = Vector3.Cross(p - a, c - a);
        var length = normal.Length();
        return length > 0 && float.IsFinite(length) ? normal / length : Vector3.UnitZ;
    }

    /// <summary>The colour (0xRRGGBB) and opacity a modifier-like volume draws with in the prepare view (as 2.4.1
    /// color_from_model_volume): modifier (1, 1, 0, 0.6), negative part (0.3, 0.3, 0.3, 0.4), support blocker (1, 0.3, 0.3, 0.4),
    /// support enforcer (0.3, 0.3, 1, 0.4), drawn in the transparent pass. A model part (or unknown type) is opaque.</summary>
    public static (uint Color, float Alpha) VolumeStyle(int volumeType) => volumeType switch
    {
        1 => (0x4D4D4D, 0.4f),
        2 => (0xFFFF00, 0.6f),
        3 => (0xFF4D4D, 0.4f),
        4 => (0x4D4DFF, 0.4f),
        _ => (0xFFFFFF, 1f),
    };

    /// <summary>As Lix adjust_color_for_rendering: a colour with every channel below 0.2 draws as grey 0.2, or a black part would shade
    /// to black and lose its relief. Models and paint only, not the bed.</summary>
    public static uint ForRendering(uint color)
    {
        const uint threshold = 51;
        return ((color >> 16) & 255) < threshold && ((color >> 8) & 255) < threshold && (color & 255) < threshold
            ? (color & 0xFF000000u) | (threshold << 16) | (threshold << 8) | threshold : color;
    }

    public static void Append(float[] destination, ref int v, ReadOnlySpan<float> positions, ReadOnlySpan<uint> indices,
        FrozenBuffer<float> transform, uint color)
    {
        float r = ((color >> 16) & 255) / 255f, g = ((color >> 8) & 255) / 255f, b = (color & 255) / 255f;
        var count = (uint)(positions.Length / 3);
        for (var f = 0; f + 2 < indices.Length; f += 3)
        {
            uint i0 = indices[f], i1 = indices[f + 1], i2 = indices[f + 2];
            if (i0 >= count || i1 >= count || i2 >= count) continue;
            var a = MeshPicker.Transform(positions.Slice((int)i0 * 3, 3), transform);
            var p = MeshPicker.Transform(positions.Slice((int)i1 * 3, 3), transform);
            var c = MeshPicker.Transform(positions.Slice((int)i2 * 3, 3), transform);
            var normal = FaceNormal(a, p, c);
            Write(destination, ref v, a, normal, r, g, b);
            Write(destination, ref v, p, normal, r, g, b);
            Write(destination, ref v, c, normal, r, g, b);
        }
    }

    private static void Write(float[] d, ref int v, Vector3 position, Vector3 normal, float r, float g, float b)
    {
        d[v++] = position.X; d[v++] = position.Y; d[v++] = position.Z;
        d[v++] = normal.X; d[v++] = normal.Y; d[v++] = normal.Z;
        d[v++] = r; d[v++] = g; d[v++] = b;
    }
}

/// <summary>One vertex of the scene buffer: the position as three floats, the face normal as four normalised shorts (the fourth 0)
/// and the colour as four normalised bytes r, g, b, 255 (24 bytes; the float layout takes 36). Both packed formats are ones D3D11
/// reads as they are (R16G16B16A16_SNORM, R8G8B8A8_UNORM), so ANGLE binds the buffer without converting it. A normal component c
/// reads back as c / 32767 (within 1.6e-5 of the float normal), a colour byte as b / 255.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public readonly struct PackedVertex
{
    public const int Size = 24;
    public readonly float X, Y, Z;
    public readonly short NormalX, NormalY, NormalZ, NormalW;
    public readonly uint Color;

    public PackedVertex(Vector3 position, Vector3 normal, uint packedColor)
    {
        X = position.X; Y = position.Y; Z = position.Z;
        NormalX = Snorm(normal.X); NormalY = Snorm(normal.Y); NormalZ = Snorm(normal.Z); NormalW = 0;
        Color = packedColor;
    }

    public Vector3 Position => new(X, Y, Z);
    public Vector3 Normal => new(NormalX / 32767f, NormalY / 32767f, NormalZ / 32767f);
    public Vector3 ColorRgb => new((Color & 255) / 255f, ((Color >> 8) & 255) / 255f, ((Color >> 16) & 255) / 255f);

    public static uint PackColor(uint rgb) => ((rgb >> 16) & 255) | (rgb & 0xFF00) | ((rgb & 255) << 16) | 0xFF000000u;

    private static short Snorm(float value) => (short)MathF.Round(Math.Clamp(value, -1f, 1f) * 32767f);
}
