using System.Numerics;
using Vela.Contracts;

namespace Vela.Rendering;

/// <summary>
/// The scene and paint overlay buffers hold world positions and face normals built with each mesh's transform at the time (its
/// "baked" transform). A later scene whose meshes differ only by transform is not rebuilt: each mesh range is drawn through the
/// matrix taking its baked world to its current world, so a painted model never shows its unpainted base meanwhile. The scene
/// shaders turn the face normal with the cofactor of that matrix, which is what a rebuild would write (mirroring and non-uniform
/// scale included).
/// </summary>
internal static class BakedTransforms
{
    /// <summary>The row-vector matrix (shown = drawn * matrix) taking world positions built with <paramref name="baked"/> to those of
    /// <paramref name="current"/> (row-major 3 x 4 transforms), computed in double; identity when equal; null when the baked transform
    /// is singular.</summary>
    public static Matrix4x4? Delta(FrozenBuffer<float> baked, FrozenBuffer<float> current)
    {
        if (ReferenceEquals(baked, current)) return Matrix4x4.Identity;
        var equal = true;
        for (var i = 0; i < 12 && equal; i++) equal = baked[i] == current[i];
        if (equal) return Matrix4x4.Identity;
        // column vectors: B = [Lb | tb], C = [Lc | tc]; D = C B^-1 = [Lc Lb^-1 | tc - Lc Lb^-1 tb]
        double b00 = baked[0], b01 = baked[1], b02 = baked[2], b10 = baked[4], b11 = baked[5], b12 = baked[6], b20 = baked[8], b21 = baked[9], b22 = baked[10];
        double c00 = b11 * b22 - b12 * b21, c01 = b12 * b20 - b10 * b22, c02 = b10 * b21 - b11 * b20;
        var det = b00 * c00 + b01 * c01 + b02 * c02;
        var scale = Math.Abs(b00) + Math.Abs(b01) + Math.Abs(b02) + Math.Abs(b10) + Math.Abs(b11) + Math.Abs(b12) + Math.Abs(b20) + Math.Abs(b21) + Math.Abs(b22);
        if (!double.IsFinite(det) || Math.Abs(det) <= 1e-12 * scale * scale * scale) return null;
        var inverse = new double[9]
        {
            c00 / det, (b02 * b21 - b01 * b22) / det, (b01 * b12 - b02 * b11) / det,
            c01 / det, (b00 * b22 - b02 * b20) / det, (b02 * b10 - b00 * b12) / det,
            c02 / det, (b01 * b20 - b00 * b21) / det, (b00 * b11 - b01 * b10) / det,
        };
        var d = new double[12];
        for (var r = 0; r < 3; r++)
        {
            for (var c = 0; c < 3; c++)
                d[r * 4 + c] = current[r * 4] * inverse[c] + current[r * 4 + 1] * inverse[3 + c] + current[r * 4 + 2] * inverse[6 + c];
            d[r * 4 + 3] = current[r * 4 + 3] - (d[r * 4] * baked[3] + d[r * 4 + 1] * baked[7] + d[r * 4 + 2] * baked[11]);
        }
        return new Matrix4x4(
            (float)d[0], (float)d[4], (float)d[8], 0,
            (float)d[1], (float)d[5], (float)d[9], 0,
            (float)d[2], (float)d[6], (float)d[10], 0,
            (float)d[3], (float)d[7], (float)d[11], 1);
    }

    /// <summary>True when <paramref name="a"/> and <paramref name="b"/> build the same scene buffer segment up to the transform.</summary>
    public static bool SameGeometry(RenderMesh a, RenderMesh b) => ReferenceEquals(a, b) || ReferenceEquals(a.Mesh, b.Mesh) && a.Color == b.Color
        && a.MaterialSlot == b.MaterialSlot && a.VolumeType == b.VolumeType && a.ObjectIndex == b.ObjectIndex && a.VolumeIndex == b.VolumeIndex
        && a.InstanceIndex == b.InstanceIndex;

    /// <summary>Per mesh of <paramref name="current"/> (segments <paramref name="ranges"/>), the mesh of <paramref name="baked"/> (segments
    /// <paramref name="bakedRanges"/>, on the GPU) whose segment it can take as it is: the same mesh data, colour, slot and volume type, the
    /// same vertex count, and a transform reachable by a matrix (Delta); -1 for the others; null when no segment can be taken. Several meshes
    /// may take the same segment (copies of one object share its mesh); one built with the same transform is preferred (no float
    /// rounding of another placement carried over). <paramref name="written"/>: per baked mesh whether its segment is complete (null: all).</summary>
    public static int[]? Reusable(IReadOnlyList<RenderMesh> baked, int[] bakedRanges, IReadOnlyList<RenderMesh> current, int[] ranges, bool[]? written = null)
    {
        if (bakedRanges.Length != baked.Count + 1 || ranges.Length != current.Count + 1) return null;
        var byMesh = new Dictionary<MeshData, List<int>>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < baked.Count; i++)
        {
            if (bakedRanges[i + 1] <= bakedRanges[i] || written is not null && (i >= written.Length || !written[i])) continue;
            if (!byMesh.TryGetValue(baked[i].Mesh, out var list)) byMesh[baked[i].Mesh] = list = [];
            list.Add(i);
        }
        int[]? source = null;
        for (var j = 0; j < current.Count; j++)
        {
            var count = ranges[j + 1] - ranges[j];
            if (count <= 0 || !byMesh.TryGetValue(current[j].Mesh, out var candidates)) continue;
            var chosen = -1;
            foreach (var i in candidates)
            {
                RenderMesh a = baked[i], b = current[j];
                if (bakedRanges[i + 1] - bakedRanges[i] != count || a.Color != b.Color || a.MaterialSlot != b.MaterialSlot || a.VolumeType != b.VolumeType
                    || Delta(a.Transform, b.Transform) is not { } delta) continue;
                if (chosen < 0) chosen = i;
                if (delta.IsIdentity) { chosen = i; break; }
            }
            if (chosen < 0) continue;
            if (source is null) { source = new int[current.Count]; Array.Fill(source, -1); }
            source[j] = chosen;
        }
        return source;
    }

    /// <summary>True when the paint overlay built for <paramref name="a"/> serves <paramref name="b"/> up to the transform (same meshes
    /// in the same order by part).</summary>
    public static bool SameParts(IReadOnlyList<RenderMesh> a, IReadOnlyList<RenderMesh> b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
            if (!ReferenceEquals(a[i], b[i]) && (a[i].ObjectIndex != b[i].ObjectIndex || a[i].VolumeIndex != b[i].VolumeIndex || a[i].InstanceIndex != b[i].InstanceIndex))
                return false;
        return true;
    }

    /// <summary>Per mesh, the matrix from <paramref name="baked"/>[m]'s world to <paramref name="current"/>[m]'s (identity for missing
    /// or singular ones); null when every one is identity.</summary>
    public static Matrix4x4[]? Deltas(IReadOnlyList<RenderMesh> baked, IReadOnlyList<RenderMesh> current)
    {
        Matrix4x4[]? deltas = null;
        for (var m = 0; m < current.Count && m < baked.Count; m++)
        {
            if (ReferenceEquals(baked[m], current[m]) || Delta(baked[m].Transform, current[m].Transform) is not { } delta || delta.IsIdentity) continue;
            if (deltas is null) { deltas = new Matrix4x4[current.Count]; Array.Fill(deltas, Matrix4x4.Identity); }
            deltas[m] = delta;
        }
        return deltas;
    }

    public static Matrix4x4 Of(Matrix4x4[]? deltas, int mesh) => deltas is not null && mesh >= 0 && mesh < deltas.Length ? deltas[mesh] : Matrix4x4.Identity;
}
