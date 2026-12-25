using System.Numerics;
using System.Runtime.CompilerServices;
using Vela.Contracts;

namespace Vela.Desktop;

/// <summary>The assembly view's explosion (engine D-UI-024 section 9). Two pushes, both times (ratio - 1):
/// 1. Bambu Studio's GLVolume::world_matrix: M.translate(offset_to_assembly + the part's offset in its object), M = I_asm·V_asm;
/// 2. ours, between objects: an instance whose offset_to_assembly is zero also moves by (its box centre - the centre of all parts'
///    box), in world axes. Bambu's and OrcaSlicer's slider leaves such instances where they are, so a model made of single-part
///    objects does not explode there at all. The centre and the boxes are those of Bambu's own object-level explosion (the assembly
///    steps' AssemblyStepsUtils::auto_explode_current_keyframe: every part's own box through its matrix, merged per object and
///    over all). A scene of one instance gets no second push: it explodes exactly as in Bambu.
/// With an explosion plan in the project (AssemblyExplosion.Plan.cs, engine D-UI-024 section 11) the second push is replaced by the
/// plan's staged movement of every object instance.
/// Only drawn matrices come out of here.</summary>
internal static partial class AssemblyExplosion
{
    /// <summary>One drawn part: its matrix at ratio 1 (row-major 4×4, I_asm·V_asm), the first push's vector (in the matrix's own axes)
    /// and whether its instance carries an offset_to_assembly.</summary>
    internal readonly record struct Part(RenderMesh Mesh, float[] Matrix, Vector3 Push, bool OwnOffset);

    private static readonly ConditionalWeakTable<MeshData, float[]> Boxes = new();

    /// <summary>The matrices at <paramref name="ratio"/>, one per part in order (new arrays; the parts' own are not changed). With
    /// <paramref name="plan"/> (the project's explosion plan laid out on these parts) every object instance moves as the plan says
    /// instead of the push between objects.</summary>
    internal static float[][] Transforms(IReadOnlyList<Part> parts, float ratio, PlanLayout? plan = null)
    {
        var result = new float[parts.Count][];
        for (var k = 0; k < parts.Count; k++) result[k] = (float[])parts[k].Matrix.Clone();
        if (ratio == 1 || parts.Count == 0) return result;
        if (plan is not null)
        {
            for (var k = 0; k < parts.Count; k++)
            {
                var part = parts[k]; var t = result[k];
                ExplodedTransform(t, part.Push, ratio);
                if (!plan.Pieces.TryGetValue((part.Mesh.ObjectIndex, part.Mesh.InstanceIndex), out var piece)) continue;
                var d = piece.Move.At(ratio);
                t[3] += d.X; t[7] += d.Y; t[11] += d.Z;
            }
            return result;
        }

        // the boxes at ratio 1: every part's, every instance's, all
        var instances = new Dictionary<(int, int), (Vector3 Min, Vector3 Max)>();
        var allMin = new Vector3(float.MaxValue); var allMax = new Vector3(float.MinValue);
        foreach (var part in parts)
        {
            if (Box(part.Mesh.Mesh, part.Matrix) is not { } box) continue;
            var key = (part.Mesh.ObjectIndex, part.Mesh.InstanceIndex);
            instances[key] = instances.TryGetValue(key, out var had) ? (Vector3.Min(had.Min, box.Min), Vector3.Max(had.Max, box.Max)) : box;
            allMin = Vector3.Min(allMin, box.Min); allMax = Vector3.Max(allMax, box.Max);
        }
        var centre = (allMin + allMax) / 2;
        for (var k = 0; k < parts.Count; k++)
        {
            var part = parts[k]; var t = result[k];
            ExplodedTransform(t, part.Push, ratio);
            if (part.OwnOffset || instances.Count < 2 || !instances.TryGetValue((part.Mesh.ObjectIndex, part.Mesh.InstanceIndex), out var own)) continue;
            var d = ((own.Min + own.Max) / 2 - centre) * (ratio - 1);
            t[3] += d.X; t[7] += d.Y; t[11] += d.Z;
        }
        return result;
    }

    /// <summary>The world matrix for the row-major part matrix <paramref name="t"/> = I·V: t.translate(offset · (ratio - 1)), i.e. the
    /// translation gains t's linear part applied to that vector. Returns <paramref name="t"/>, changed in place.</summary>
    internal static float[] ExplodedTransform(float[] t, Vector3 volumeOffset, float ratio)
    {
        var d = volumeOffset * (ratio - 1);
        t[3] += t[0] * d.X + t[1] * d.Y + t[2] * d.Z;
        t[7] += t[4] * d.X + t[5] * d.Y + t[6] * d.Z;
        t[11] += t[8] * d.X + t[9] * d.Y + t[10] * d.Z;
        return t;
    }

    /// <summary>The world box of the mesh's own box (kept per mesh) through <paramref name="t"/>; null for a mesh without vertices.</summary>
    private static (Vector3 Min, Vector3 Max)? Box(MeshData mesh, float[] t)
    {
        var local = Boxes.GetValue(mesh, static m =>
        {
            var v = m.Vertices.AsSpan();
            var min = new Vector3(float.MaxValue); var max = new Vector3(float.MinValue);
            for (var i = 0; i + 2 < v.Length; i += 3)
            {
                var p = new Vector3(v[i], v[i + 1], v[i + 2]);
                min = Vector3.Min(min, p); max = Vector3.Max(max, p);
            }
            return [min.X, min.Y, min.Z, max.X, max.Y, max.Z];
        });
        if (local[0] > local[3]) return null;
        var lo = new Vector3(float.MaxValue); var hi = new Vector3(float.MinValue);
        for (var corner = 0; corner < 8; corner++)
        {
            float x = local[(corner & 1) == 0 ? 0 : 3], y = local[(corner & 2) == 0 ? 1 : 4], z = local[(corner & 4) == 0 ? 2 : 5];
            var p = new Vector3(t[0] * x + t[1] * y + t[2] * z + t[3], t[4] * x + t[5] * y + t[6] * z + t[7], t[8] * x + t[9] * y + t[10] * z + t[11]);
            lo = Vector3.Min(lo, p); hi = Vector3.Max(hi, p);
        }
        return (lo, hi);
    }
}
