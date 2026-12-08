using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using SlicerNet.Core.Mdl.Stl;
using SlicerNet.Core.Mesh;
using SlicerNet.Core.Mesh.Boolean;

namespace SlicerNet.Core.Session;

/// <summary>
/// 导出 STL 的网格（照 2.4.1 <c>mesh_to_export_fff_no_boolean</c>、<c>export_stl</c>）。每个对象只取实体零件与负零件：没有负零件时每个实体零件乘单精度的零件变换后直接合并（左手变换交换第 0、1 个顶点）；
/// 有负零件时按零件原来的次序处理，实体零件按连通块拆开加进"实体块"列表，每块依次减去每个负零件块（mcut，<see cref="McutBoolean.TrySubtract"/>；包围盒不相交的不减）；原版用 CGAL 并真的求并集，这里实体块之间不求并。
/// mcut 不可用、任何一次差集失败或结果为空时，只合并实体零件（双精度零件变换，左手变换交换第 1、2 个顶点）并回一条提示 <see cref="BooleanNotice"/>。
/// 再乘实例变换（双精度）；实例为 −1 时逐个实例合并。坐标为盘上的实际坐标，不减原版的 <c>origin_translation</c>。
/// </summary>
public static class StlExport
{
    /// <summary>原版布尔失败的提示。</summary>
    public const string BooleanNotice = "Unable to perform boolean operation on model meshes. Only positive parts will be exported.";

    public const string Command = "model-export-stl";

    public const string ProjectCommand = "project-export-stl";

    /// <summary>每次的目标上限（同删除）。</summary>
    public const int MaxTargets = 4096;

    /// <summary>
    /// 按目标（对象下标、实例下标或 −1 为全部实例）导出：<paramref name="each"/> 为假时全部合成一个文件 <paramref name="outputs"/>[0]，为真时每个目标一个文件。
    /// 成功返回 null，<paramref name="notices"/> 为布尔失败的提示（每个对象最多一条）；写失败回 IoError。
    /// </summary>
    public static SessionOutcome? Export(DocumentState state, IReadOnlyList<(int Object, int Instance)> targets, bool each, IReadOnlyList<string> outputs,
        CancellationToken cancel, out List<string> notices)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(targets);
        ArgumentNullException.ThrowIfNull(outputs);
        notices = [];
        var cache = new Dictionary<int, (float[] V, int[] T)>();
        var noticed = new HashSet<int>();
        var all = new MeshBuilder();
        for (int k = 0; k < targets.Count; k++)
        {
            cancel.ThrowIfCancellationRequested();
            (int o, int i) = targets[k];
            if (!cache.TryGetValue(o, out (float[] V, int[] T) local))
            {
                local = ObjectMesh(state.Objects[o], cancel, out bool fellBack);
                cache[o] = local;
                if (fellBack && noticed.Add(o))
                {
                    notices.Add(BooleanNotice);
                }
            }

            var placed = new MeshBuilder();
            DocumentObject obj = state.Objects[o];
            if (i < 0)
            {
                foreach (DocumentInstance inst in obj.Instances)
                {
                    placed.Add(TransformDouble(local, inst.Transform));
                }
            }
            else
            {
                placed.Add(TransformDouble(local, obj.Instances[i].Transform));
            }

            if (each)
            {
                if (TryWrite(outputs[k], placed, cancel) is { } failed)
                {
                    return failed;
                }
            }
            else
            {
                all.Add((placed.Vertices.ToArray(), placed.Triangles.ToArray()));
            }
        }

        return each ? null : TryWrite(outputs[0], all, cancel);
    }

    private static SessionOutcome? TryWrite(string path, MeshBuilder mesh, CancellationToken cancel)
    {
        try
        {
            StlBinaryWriter.Write(path, mesh.Vertices.ToArray(), mesh.Triangles.ToArray(), cancel);
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return SessionOutcome.Fail("IoError", e.Message);
        }
    }

    /// <summary>一个对象（不含实例变换）的导出网格；<paramref name="fellBack"/> 为真时布尔不成，只合并了实体零件。</summary>
    internal static (float[] Vertices, int[] Triangles) ObjectMesh(DocumentObject obj, CancellationToken cancel, out bool fellBack)
    {
        ArgumentNullException.ThrowIfNull(obj);
        fellBack = false;
        bool negative = false;
        foreach (DocumentVolume v in obj.Volumes)
        {
            negative |= v.Type == DocumentVolumeType.NegativeVolume;
        }

        if (!negative)
        {
            var merged = new MeshBuilder();
            foreach (DocumentVolume v in obj.Volumes)
            {
                if (v.Type == DocumentVolumeType.ModelPart)
                {
                    merged.Add(TransformSingle(v.Mesh, v.Transform));
                }
            }

            return (merged.Vertices.ToArray(), merged.Triangles.ToArray());
        }

        if (WithNegatives(obj, cancel) is { } booleaned)
        {
            return booleaned;
        }

        // 原版：布尔不成时只导出实体零件（vol_mesh.transform(v->get_matrix(), true)）。
        fellBack = true;
        var positive = new MeshBuilder();
        foreach (DocumentVolume v in obj.Volumes)
        {
            if (v.Type == DocumentVolumeType.ModelPart)
            {
                positive.Add(TransformDouble(ToFloat(v.Mesh), v.Transform));
            }
        }

        return (positive.Vertices.ToArray(), positive.Triangles.ToArray());
    }

    /// <summary>有负零件时按零件次序并 / 差；不成（mcut 不可用、差集失败、结果为空）时返回 null。</summary>
    private static (float[] Vertices, int[] Triangles)? WithNegatives(DocumentObject obj, CancellationToken cancel)
    {
        var blocks = new List<(float[] Vertices, int[] Triangles)>();
        foreach (DocumentVolume v in obj.Volumes)
        {
            cancel.ThrowIfCancellationRequested();
            if (v.Type is not (DocumentVolumeType.ModelPart or DocumentVolumeType.NegativeVolume))
            {
                continue;
            }

            (float[] tv, int[] tt) = TransformSingle(v.Mesh, v.Transform);
            List<MeshPiece> pieces = MeshSplit.Split(tv, tt, flipNegative: false);
            if (v.Type == DocumentVolumeType.ModelPart)
            {
                foreach (MeshPiece p in pieces)
                {
                    blocks.Add((p.Vertices, p.Triangles));
                }

                continue;
            }

            var next = new List<(float[] Vertices, int[] Triangles)>();
            foreach ((float[] Vertices, int[] Triangles) block in blocks)
            {
                (float[] Vertices, int[] Triangles) current = block;
                foreach (MeshPiece cut in pieces)
                {
                    cancel.ThrowIfCancellationRequested();
                    if (current.Triangles.Length == 0)
                    {
                        break;
                    }

                    // 包围盒不相交时差集就是原块（mcut 在不相交时不出结果块，会被当成失败）。
                    if (!BoxesOverlap(current.Vertices, cut.Vertices))
                    {
                        continue;
                    }

                    if (!McutBoolean.TrySubtract(current, (cut.Vertices, cut.Triangles), out current))
                    {
                        return null;
                    }
                }

                foreach (MeshPiece p in MeshSplit.Split(current.Vertices, current.Triangles, flipNegative: false))
                {
                    next.Add((p.Vertices, p.Triangles));
                }
            }

            blocks = next;
        }

        if (blocks.Count == 0)
        {
            return null;
        }

        var merged = new MeshBuilder();
        foreach ((float[] Vertices, int[] Triangles) b in blocks)
        {
            merged.Add(b);
        }

        return merged.Triangles.Count == 0 ? null : (merged.Vertices.ToArray(), merged.Triangles.ToArray());
    }

    private static bool BoxesOverlap(float[] a, float[] b)
    {
        if (a.Length == 0 || b.Length == 0)
        {
            return false;
        }

        for (int axis = 0; axis < 3; axis++)
        {
            float amin = float.PositiveInfinity, amax = float.NegativeInfinity, bmin = float.PositiveInfinity, bmax = float.NegativeInfinity;
            for (int i = axis; i < a.Length; i += 3)
            {
                amin = MathF.Min(amin, a[i]);
                amax = MathF.Max(amax, a[i]);
            }

            for (int i = axis; i < b.Length; i += 3)
            {
                bmin = MathF.Min(bmin, b[i]);
                bmax = MathF.Max(bmax, b[i]);
            }

            if (amax < bmin || bmax < amin)
            {
                return false;
            }
        }

        return true;
    }

    private static (float[] Vertices, int[] Triangles) ToFloat(DocumentMesh mesh)
    {
        double[] c = mesh.CoordinatesMm;
        var v = new float[c.Length];
        for (int i = 0; i < c.Length; i++)
        {
            v[i] = (float)c[i];
        }

        return (v, (int[])mesh.Triangles.Clone());
    }

    /// <summary>单精度零件变换（原版 <c>(trafo * vol->get_matrix()).cast&lt;float&gt;()</c>、admesh <c>its_transform(its, t,
    /// true)</c>）：变换先截成单精度，再按单精度逐顶点算；行列式为负时交换每个三角形的第 0、1 个顶点。</summary>
    internal static (float[] Vertices, int[] Triangles) TransformSingle(DocumentMesh mesh, Affine34 t)
    {
        float m00 = (float)t.A00, m01 = (float)t.A01, m02 = (float)t.A02, m03 = (float)t.A03;
        float m10 = (float)t.A10, m11 = (float)t.A11, m12 = (float)t.A12, m13 = (float)t.A13;
        float m20 = (float)t.A20, m21 = (float)t.A21, m22 = (float)t.A22, m23 = (float)t.A23;
        double[] c = mesh.CoordinatesMm;
        var v = new float[c.Length];
        for (int i = 0; i < c.Length; i += 3)
        {
            float x = (float)c[i], y = (float)c[i + 1], z = (float)c[i + 2];
            v[i] = (m00 * x) + (m01 * y) + (m02 * z) + m03;
            v[i + 1] = (m10 * x) + (m11 * y) + (m12 * z) + m13;
            v[i + 2] = (m20 * x) + (m21 * y) + (m22 * z) + m23;
        }

        int[] tris = (int[])mesh.Triangles.Clone();
        float det = (m00 * ((m11 * m22) - (m12 * m21))) - (m01 * ((m10 * m22) - (m12 * m20))) + (m02 * ((m10 * m21) - (m11 * m20)));
        if (det < 0f)
        {
            for (int k = 0; k < tris.Length; k += 3)
            {
                (tris[k], tris[k + 1]) = (tris[k + 1], tris[k]);
            }
        }

        return (v, tris);
    }

    /// <summary>双精度变换（原版 <c>TriangleMesh::transform(t, true)</c>）：顶点转双精度乘变换再截成单精度；行列式为负时交换第 1、2 个顶点。</summary>
    internal static (float[] Vertices, int[] Triangles) TransformDouble((float[] Vertices, int[] Triangles) mesh, Affine34 t)
    {
        float[] src = mesh.Vertices;
        var v = new float[src.Length];
        for (int i = 0; i < src.Length; i += 3)
        {
            (double x, double y, double z) = t.Apply(src[i], src[i + 1], src[i + 2]);
            v[i] = (float)x;
            v[i + 1] = (float)y;
            v[i + 2] = (float)z;
        }

        int[] tris = (int[])mesh.Triangles.Clone();
        double det = (t.A00 * ((t.A11 * t.A22) - (t.A12 * t.A21))) - (t.A01 * ((t.A10 * t.A22) - (t.A12 * t.A20))) + (t.A02 * ((t.A10 * t.A21) - (t.A11 * t.A20)));
        if (det < 0)
        {
            for (int k = 0; k < tris.Length; k += 3)
            {
                (tris[k + 1], tris[k + 2]) = (tris[k + 2], tris[k + 1]);
            }
        }

        return (v, tris);
    }

    /// <summary>原版 <c>its_merge</c>：顶点追加，三角形下标加上已有顶点数。</summary>
    private sealed class MeshBuilder
    {
        public List<float> Vertices { get; } = [];

        public List<int> Triangles { get; } = [];

        public void Add((float[] Vertices, int[] Triangles) m)
        {
            int offset = Vertices.Count / 3;
            Vertices.AddRange(m.Vertices);
            foreach (int t in m.Triangles)
            {
                Triangles.Add(t + offset);
            }
        }
    }
}
