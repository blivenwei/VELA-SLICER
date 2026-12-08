using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Mesh.Boolean;

/// <summary>
/// mcut 网格布尔，由 Lix 原样翻译〔MeshBoolean.cpp namespace <c>mcut</c>：<c>triangle_mesh_to_mcut</c>、<c>mcut_to_triangle_mesh</c>、
/// <c>merge_mcut_meshes</c>、<c>do_boolean</c>、<c>make_boolean</c>〕。单次 <c>do_boolean_single</c> 在 snmcut 原生库里（<see cref="NativeMcut"/>）。
/// mcut 网格为 double 顶点；与三角网格互转时同原版经 float。
/// </summary>
internal static class McutBoolean
{
    /// <summary>snmcut 原生库可用。</summary>
    public static bool Available => NativeMcut.Available;

    /// <summary>
    /// 原版 <c>make_boolean</c>：两网格（float 顶点、三角形下标）做布尔，<paramref name="op"/> 同原版的 "UNION" / "A_NOT_B" / "B_NOT_A" / "INTERSECTION"，结果非空时返回一个网格，否则空表。
    /// </summary>
    public static List<(float[] Vertices, int[] Triangles)> MakeBoolean(float[] srcV, int[] srcF, float[] cutV, int[] cutF, string op)
    {
        ArgumentNullException.ThrowIfNull(op);
        McutMesh src = ToMcut(srcV, srcF);
        McutMesh cut = ToMcut(cutV, cutF);
        src = DoBoolean(src, cut, op);
        (float[] v, int[] f) = ToTriangles(src);
        var result = new List<(float[], int[])>();
        if (f.Length != 0)
        {
            result.Add((v, f));
        }

        return result;
    }

    /// <summary>（测试用）替换单次原生布尔：参数同 <see cref="NativeMcut.BooleanSingle"/>，返回原生返回码。</summary>
    internal static BooleanSingleFn? BooleanSingleOverride { get; set; }

    /// <summary>单次原生布尔的形状（测试替身用）。</summary>
    internal delegate int BooleanSingleFn(int op, double[] srcV, uint[] srcF, double[] cutV, uint[] cutF, out double[] outV, out uint[] outF);

    /// <summary>
    /// 能报告失败的差集：<paramref name="src"/>、<paramref name="cut"/> 各是一个连通块（mcut 要求源网格单连通），
    /// 做一次原生 A_NOT_B；原生返回码不为 0 就算失败（返回 false），不像 <see cref="MakeBoolean"/> 那样把失败当成功。原生库不可用时也返回 false。
    /// 成功时 <paramref name="result"/> 为结果网格（可能为空）。
    /// </summary>
    public static bool TrySubtract((float[] Vertices, int[] Triangles) src, (float[] Vertices, int[] Triangles) cut, out (float[] Vertices, int[] Triangles) result)
    {
        result = ([], []);
        if (BooleanSingleOverride is null && !NativeMcut.Available)
        {
            return false;
        }

        McutMesh s = ToMcut(src.Vertices, src.Triangles);
        McutMesh c = ToMcut(cut.Vertices, cut.Triangles);
        int rc = BooleanSingleOverride is { } fake
            ? fake(NativeMcut.ANotB, s.Vertices, s.Faces, c.Vertices, c.Faces, out double[] outV, out uint[] outF)
            : NativeMcut.BooleanSingle(NativeMcut.ANotB, s.Vertices, s.Faces, c.Vertices, c.Faces, out outV, out outF);
        if (rc != 0)
        {
            return false;
        }

        result = ToTriangles(new McutMesh(outV, outF));
        return true;
    }

    /// <summary>
    /// 原版 <c>do_boolean</c>：两边按连通拆块（mcut 不接受多连通的源网格）。并 / 差：每个源块依次与每个切块做单次布尔，结果合并；
    /// 交：每对源块 × 切块单独做，成功的合并。源网格为空且为并时结果为切网格；切网格为空时源不变。
    /// </summary>
    private static McutMesh DoBoolean(McutMesh srcMesh, McutMesh cutMesh, string op)
    {
        (float[] sv, int[] sf) = ToTriangles(srcMesh);
        List<MeshPiece> srcParts = MeshSplit.Split(sv, sf, flipNegative: false);
        (float[] cv, int[] cf) = ToTriangles(cutMesh);
        List<MeshPiece> cutParts = MeshSplit.Split(cv, cf, flipNegative: false);
        if (srcParts.Count == 0 && op == "UNION")
        {
            return cutMesh;
        }

        if (cutParts.Count == 0)
        {
            return srcMesh;
        }

        var all = new Merged();
        if (op is "UNION" or "A_NOT_B")
        {
            foreach (MeshPiece s in srcParts)
            {
                McutMesh part = ToMcut(s.Vertices, s.Triangles);
                foreach (MeshPiece c in cutParts)
                {
                    BooleanSingle(ref part, ToMcut(c.Vertices, c.Triangles), op);
                }

                all.Add(ToTriangles(part));
            }
        }
        else if (op == "INTERSECTION")
        {
            foreach (MeshPiece s in srcParts)
            {
                foreach (MeshPiece c in cutParts)
                {
                    McutMesh part = ToMcut(s.Vertices, s.Triangles);
                    if (BooleanSingle(ref part, ToMcut(c.Vertices, c.Triangles), op))
                    {
                        all.Add(ToTriangles(part));
                    }
                }
            }
        }

        return ToMcut(all.Vertices.ToArray(), all.Triangles.ToArray());
    }

    /// <summary>
    /// 原版 <c>do_boolean_single</c> 的外层：源为空且为并 / B_NOT_A 时源 = 切；其余交给 snmcut。
    /// 原生库回 2 时（并运算 mcut 失败或无连通块）照原版 <c>merge_mcut_meshes</c> 把两网格拼在一起，算成功。
    /// </summary>
    private static bool BooleanSingle(ref McutMesh src, McutMesh cut, string op)
    {
        if (src.Vertices.Length == 0 && op is "UNION" or "B_NOT_A")
        {
            src = cut;
            return true;
        }

        int code = op switch
        {
            "A_NOT_B" => 0,
            "B_NOT_A" => 1,
            "UNION" => 2,
            "INTERSECTION" => 3,
            _ => throw new ArgumentException("unknown boolean operation", nameof(op)),
        };
        int rc = NativeMcut.BooleanSingle(code, src.Vertices, src.Faces, cut.Vertices, cut.Faces, out double[] outV, out uint[] outF);
        if (rc == 0)
        {
            src = new McutMesh(outV, outF);
            return true;
        }

        if (rc == 2)
        {
            var all = new Merged();
            all.Add(ToTriangles(src));
            all.Add(ToTriangles(cut));
            src = ToMcut(all.Vertices.ToArray(), all.Triangles.ToArray());
            return true;
        }

        return false;
    }

    // ---------------------------------------------------------------- 互转

    private readonly record struct McutMesh(double[] Vertices, uint[] Faces);

    /// <summary>原版 <c>triangle_mesh_to_mcut</c>：float 顶点转 double，面下标原样（面大小都为 3）。</summary>
    private static McutMesh ToMcut(float[] v, int[] f)
    {
        var dv = new double[v.Length];
        for (int i = 0; i < v.Length; i++)
        {
            dv[i] = v[i];
        }

        var df = new uint[f.Length];
        for (int i = 0; i < f.Length; i++)
        {
            df[i] = unchecked((uint)f[i]);
        }

        return new McutMesh(dv, df);
    }

    /// <summary>原版 <c>mcut_to_triangle_mesh</c>：double 顶点截为 float，面下标原样。</summary>
    private static (float[] Vertices, int[] Triangles) ToTriangles(McutMesh m)
    {
        int n = m.Vertices.Length / 3 * 3;
        var v = new float[n];
        for (int i = 0; i < n; i++)
        {
            v[i] = (float)m.Vertices[i];
        }

        var f = new int[m.Faces.Length / 3 * 3];
        for (int i = 0; i < f.Length; i++)
        {
            f[i] = unchecked((int)m.Faces[i]);
        }

        return (v, f);
    }

    /// <summary>原版 <c>its_merge</c>：顶点追加，三角形下标加上已有顶点数。</summary>
    private sealed class Merged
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
