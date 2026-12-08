using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.Mesh;

/// <summary>放置失败的原因（放置期错误使整个任务失败）。</summary>
public enum PlacementError
{
    None = 0,

    /// <summary>E-MESH-PLACEMENT-NONFINITE：收到非有限的原始坐标或组成矩阵分量（调用方违约）。</summary>
    NonFinite = 1,

    /// <summary>E-MESH-PLACEMENT-SINGULAR：某个组成矩阵左上 3×3 的行列式恰为 0。</summary>
    Singular = 2,

    /// <summary>E-MESH-PLACEMENT-RANGE：M′ 或 M′·v 溢出为非有限，或 |nm| ≥ 2^63。</summary>
    Range = 3,

    /// <summary>E-MESH-PLACEMENT-SPAN：某轴跨度 ≥ 2^32 − 1 nm（场景级平移时判定）。</summary>
    Span = 4,
}

/// <summary>
/// 放置结果：只含子集引用到的顶点（nm，按原始序号升序）；三角形为子集内三角形、
/// 按场景网格顺序，下标指本对象的顶点数组（镜像时已交换后两个）；三角形序号为其在场景网格中的位置。
/// </summary>
public sealed class PlacedMesh
{
    internal PlacedMesh(Point3[] vertices, int[] vertexOrigins, int[] triangles, int[] triangleOrdinals, bool mirrored)
    {
        Vertices = vertices;
        VertexOrigins = vertexOrigins;
        Triangles = triangles;
        TriangleOrdinals = triangleOrdinals;
        Mirrored = mirrored;
    }

    public Point3[] Vertices { get; }

    /// <summary>每个顶点在场景网格中的原始序号（升序）。</summary>
    public int[] VertexOrigins { get; }

    /// <summary>每三角形 3 个下标。</summary>
    public int[] Triangles { get; }

    /// <summary>每个三角形在场景网格中的位置。</summary>
    public int[] TriangleOrdinals { get; }

    public bool Mirrored { get; }

    public int TriangleCount => TriangleOrdinals.Length;

    /// <summary>整数包围盒（空网格为 <see cref="BoundingBox3.Empty"/>）。</summary>
    public BoundingBox3 Bounds()
    {
        BoundingBox3 box = BoundingBox3.Empty;
        foreach (Point3 v in Vertices)
        {
            box = box.Include(v);
        }

        return box;
    }

    /// <summary>任务平移：逐点整数加法，原地。</summary>
    public void Translate(Point3 offset) => Translation.Translate(Vertices, offset);
}

/// <summary>
/// 放置：从原始值到整数网格。M′ = A_T · A_C1 · … · A_Ck，先合成后施加；nm = r(K × 精确值(M′·v))，只舍入一次。
/// </summary>
public static class Placement
{
    /// <summary>按链合成 M′（链首为构建项变换，链尾直接引用网格对象）。</summary>
    private const long MillimeterNm = 1_000_000;

    public static Affine34 Compose(IReadOnlyList<AffineRaw> chain)
    {
        ArgumentNullException.ThrowIfNull(chain);
        if (chain.Count == 0)
        {
            return Affine34.Identity;
        }

        Affine34 p = chain[0].ToColumnForm();
        for (int j = 1; j < chain.Count; j++)
        {
            p = p.Then(chain[j].ToColumnForm());
        }

        return p;
    }

    /// <summary>
    /// 施加到文件坐标的合成矩阵（结果再乘 K 即 nm）：<see cref="Compose"/>，<paramref name="translationInMm"/> 为真时平移换回模型单位。
    /// </summary>
    internal static Affine34 Effective(IReadOnlyList<AffineRaw> chain, long nmPerUnit, bool translationInMm)
    {
        Affine34 m = Compose(chain);
        if (translationInMm && nmPerUnit != MillimeterNm)
        {
            // 原版只把顶点乘单位系数，构建项与组件变换的平移按毫米读〔Lix bbs_3mf.cpp：变换解析不乘 m_unit_factor〕。
            // 本实现先变换、再整体乘 K，所以平移先换回模型单位：t·10⁶ / K；线性部分与均匀缩放可交换，不变。
            m = m with
            {
                A03 = m.A03 * MillimeterNm / nmPerUnit,
                A13 = m.A13 * MillimeterNm / nmPerUnit,
                A23 = m.A23 * MillimeterNm / nmPerUnit,
            };
        }

        return m;
    }

    /// <summary>链上各组成矩阵行列式符号之积；任一为 0 返回 0。</summary>
    public static int MirrorSign(IReadOnlyList<AffineRaw> chain)
    {
        ArgumentNullException.ThrowIfNull(chain);
        int sign = 1;
        foreach (AffineRaw m in chain)
        {
            int s = ExactDeterminant.Sign3x3(m.ToColumnForm());
            if (s == 0)
            {
                return 0;
            }

            sign *= s;
        }

        return sign;
    }

    /// <summary>
    /// 放置一个零件。<paramref name="coords"/> 为场景网格原始坐标（x, y, z 交错，文件单位），
    /// <paramref name="triangles"/> 为场景网格三角形（每个 3 个顶点下标），<paramref name="nmPerUnit"/> 为 K；
    /// <paramref name="translationInMm"/> 为真时变换的平移按 mm（3MF，<see cref="Mdl.MeshSource.TranslationInMm"/>）。
    /// 检查次序：有限性 → 奇异 → 范围。失败时返回 null 并给出原因、
    /// 肇事顶点原始序号与轴（RANGE；合成矩阵本身非有限时顶点、轴均为 −1）。
    /// </summary>
    public static PlacedMesh? Place(
        ReadOnlySpan<double> coords,
        ReadOnlySpan<int> triangles,
        TriangleSubset subset,
        long nmPerUnit,
        IReadOnlyList<AffineRaw> chain,
        out PlacementError error,
        out int failedVertex,
        out int failedAxis,
        bool translationInMm = false)
    {
        ArgumentNullException.ThrowIfNull(subset);
        error = PlacementError.None;
        failedVertex = -1;
        failedAxis = -1;
        int vertexCount = coords.Length / 3;
        int[] ordinals = subset.Resolve(triangles.Length / 3);

        // 被引用顶点：按原始序号升序编新号（不用哈希容器）。
        var newIndex = new int[vertexCount];
        Array.Fill(newIndex, -1);
        foreach (int t in ordinals)
        {
            for (int c = 0; c < 3; c++)
            {
                int v = triangles[(3 * t) + c];
                if ((uint)v >= (uint)vertexCount)
                {
                    throw new ArgumentOutOfRangeException(nameof(triangles), "vertex index out of mesh");
                }

                newIndex[v] = 0;
            }
        }

        int used = 0;
        for (int v = 0; v < vertexCount; v++)
        {
            if (newIndex[v] == 0)
            {
                newIndex[v] = used++;
            }
        }

        var origins = new int[used];
        for (int v = 0; v < vertexCount; v++)
        {
            if (newIndex[v] >= 0)
            {
                origins[newIndex[v]] = v;
            }
        }

        if (!AllFinite(chain, coords, origins))
        {
            error = PlacementError.NonFinite;
            return null;
        }

        int sign = MirrorSign(chain);
        if (sign == 0)
        {
            error = PlacementError.Singular;
            return null;
        }

        Affine34 m = Effective(chain, nmPerUnit, translationInMm);
        if (!m.IsFinite)
        {
            error = PlacementError.Range;
            return null;
        }

        bool identity = m.IsIdentity;
        var placed = new Point3[used];
        for (int i = 0; i < used; i++)
        {
            int v = origins[i];
            double x = coords[3 * v], y = coords[(3 * v) + 1], z = coords[(3 * v) + 2];
            (double wx, double wy, double wz) = identity ? (x, y, z) : m.Apply(x, y, z);
            ConversionResult cx = LengthConversion.FromUnits(wx, nmPerUnit);
            ConversionResult cy = LengthConversion.FromUnits(wy, nmPerUnit);
            ConversionResult cz = LengthConversion.FromUnits(wz, nmPerUnit);
            int axis = !cx.IsOk ? 0 : !cy.IsOk ? 1 : !cz.IsOk ? 2 : -1;
            if (axis >= 0)
            {
                error = PlacementError.Range;
                failedVertex = v;
                failedAxis = axis;
                return null;
            }

            placed[i] = new Point3(cx.Value, cy.Value, cz.Value);
        }

        bool mirrored = sign < 0;
        var tris = new int[3 * ordinals.Length];
        for (int k = 0; k < ordinals.Length; k++)
        {
            int t = ordinals[k];
            tris[3 * k] = newIndex[triangles[3 * t]];
            tris[(3 * k) + (mirrored ? 2 : 1)] = newIndex[triangles[(3 * t) + 1]];
            tris[(3 * k) + (mirrored ? 1 : 2)] = newIndex[triangles[(3 * t) + 2]];
        }

        return new PlacedMesh(placed, origins, tris, (int[])ordinals.Clone(), mirrored);
    }

    private static bool AllFinite(IReadOnlyList<AffineRaw> chain, ReadOnlySpan<double> coords, int[] origins)
    {
        foreach (AffineRaw m in chain)
        {
            if (!m.ToColumnForm().IsFinite)
            {
                return false;
            }
        }

        foreach (int i in origins)
        {
            if (!double.IsFinite(coords[3 * i]) || !double.IsFinite(coords[(3 * i) + 1]) || !double.IsFinite(coords[(3 * i) + 2]))
            {
                return false;
            }
        }

        return true;
    }
}
