using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Mdl;
using SlicerNet.Core.Mesh;

namespace SlicerNet.Core.Slicing.Paint;

/// <summary>内部坐标系中的点（nm，binary64，不量化）。</summary>
internal readonly record struct PaintVertex(double X, double Y, double Z);

/// <summary>内部坐标系中的一个涂色叶三角形；<see cref="State"/> ≥ 1 为耗材号（1 起）。</summary>
internal readonly record struct PaintTriangle(int State, PaintVertex A, PaintVertex B, PaintVertex C);

/// <summary>一个零件放置后的严格面片：顶点池（nm）、每个状态的三角形（每 3 个下标一个）、放置变换是否镜像。</summary>
internal sealed record PaintSurface(PaintVertex[] Vertices, int[][] TrianglesByState, bool Mirrored);

/// <summary>涂色叶三角形换到切片用的内部坐标〔Lix MultiMaterialSegmentation.cpp 用 <c>trafo() · volume matrix</c> 变换叶三角形顶点〕：与 P0 放置同一变换，只是不量化。
/// 仿射变换保持中点，所以先在文件坐标细分、再变换，与原版先变换零件再取叶三角形相同。</summary>
internal static class PaintFrame
{
    /// <summary>零件在该实例下的涂色叶三角形（状态 ≥ 1）；没有涂色时为空表。</summary>
    public static List<PaintTriangle> Triangles(Part part, Instance instance, Point3 taskOffset) => Triangles(part, instance, taskOffset, "paint_color");

    /// <summary>零件某个涂色通道（<see cref="PaintTree.Facets"/> 的通道名）在该实例下的叶三角形（状态 ≥ 1）。</summary>
    public static List<PaintTriangle> Triangles(Part part, Instance instance, Point3 taskOffset, string attribute)
    {
        ArgumentNullException.ThrowIfNull(part);
        ArgumentNullException.ThrowIfNull(instance);
        List<PaintFacet> facets = PaintTree.Facets(part, attribute);
        var output = new List<PaintTriangle>(facets.Count);
        if (facets.Count == 0)
        {
            return output;
        }

        Func<PaintPoint, PaintVertex> place = Placer(part, instance, taskOffset, out _);
        foreach (PaintFacet f in facets)
        {
            output.Add(new PaintTriangle(f.State, place(f.A), place(f.B), place(f.C)));
        }

        return output;
    }

    /// <summary>与 <see cref="Triangles(Part, Instance, Point3, string)"/> 相同的叶三角形、相同的次序，逐个交给 <paramref name="visit"/>，不建表。</summary>
    public static void VisitTriangles(Part part, Instance instance, Point3 taskOffset, Action<PaintTriangle> visit, string attribute = "paint_color")
    {
        ArgumentNullException.ThrowIfNull(part);
        ArgumentNullException.ThrowIfNull(instance);
        ArgumentNullException.ThrowIfNull(visit);
        if (PaintTree.Strings(part.Mesh, attribute) is null)
        {
            return;
        }

        Func<PaintPoint, PaintVertex> place = Placer(part, instance, taskOffset, out _);
        PaintTree.VisitAllFacets(part, attribute, f =>
        {
            if (f.State != 0)
            {
                visit(new PaintTriangle(f.State, place(f.A), place(f.B), place(f.C)));
            }
        });
    }

    /// <summary>
    /// 零件在该实例下按状态分的严格面片（含状态 0），供顶底投影（<see cref="PaintStrict"/>）。严格面片在文件坐标上建（接点按中点逐位相等查找），
    /// 再把顶点池放置到内部坐标；三角形绕向不变，镜像由 <see cref="PaintSurface.Mirrored"/> 交给朝向判定〔Lix TriangleMeshSlicer.cpp〕。
    /// </summary>
    public static PaintSurface Surface(Part part, Instance instance, Point3 taskOffset, int states) => Surface(part, instance, taskOffset, states, "paint_color");

    /// <summary><see cref="Surface(Part, Instance, Point3, int)"/> 的任一通道版。</summary>
    public static PaintSurface Surface(Part part, Instance instance, Point3 taskOffset, int states, string attribute)
    {
        ArgumentNullException.ThrowIfNull(part);
        ArgumentNullException.ThrowIfNull(instance);
        PaintStrictSet strict = PaintStrict.Build(PaintTree.AllFacets(part, attribute), states);
        Func<PaintPoint, PaintVertex> place = Placer(part, instance, taskOffset, out bool mirrored);
        var vertices = new PaintVertex[strict.Vertices.Length];
        for (int i = 0; i < vertices.Length; i++)
        {
            vertices[i] = place(strict.Vertices[i]);
        }

        return new PaintSurface(vertices, strict.TrianglesByState, mirrored);
    }

    /// <summary>求 <see cref="Surface(Part, Instance, Point3, int, string)"/> 与
    /// <see cref="Triangles(Part, Instance, Point3, string)"/>：叶只解一次、不建叶表，叶三角形为读放置后顶点池的视图（<see cref="PaintLeafTriangles"/>），
    /// 与 Triangles 逐项逐位相同。池中顶点与叶自己的顶点不逐位相同时（+0 / −0 合并，<see cref="PaintStrictSet.LeafExact"/>）叶三角形改按原路径另解一次。</summary>
    public static (PaintSurface Surface, IReadOnlyList<PaintTriangle> Triangles) SurfaceAndTriangles(Part part, Instance instance, Point3 taskOffset, int states, string attribute = "paint_color", int maxParallel = 1)
    {
        ArgumentNullException.ThrowIfNull(part);
        ArgumentNullException.ThrowIfNull(instance);
        PaintStrictSet strict = PaintStrict.Build(PaintTree.AllFacetCount(part, attribute), visit => PaintTree.VisitAllFacets(part, attribute, visit), states, maxParallel);
        Func<PaintPoint, PaintVertex> place = Placer(part, instance, taskOffset, out bool mirrored);
        var vertices = new PaintVertex[strict.Vertices.Length];
        for (int i = 0; i < vertices.Length; i++)
        {
            vertices[i] = place(strict.Vertices[i]);
        }

        var surface = new PaintSurface(vertices, strict.TrianglesByState, mirrored);
        if (!strict.LeafExact)
        {
            return (surface, Triangles(part, instance, taskOffset, attribute));
        }

        // 叶三角形只取状态 ≥ 1 的叶，次序同 PaintTree.Facets（AllFacets 去掉状态 0 的叶，两者逐叶次序相同）
        int painted = 0;
        for (int i = 0; i < strict.LeafCount; i++)
        {
            painted += strict.LeafStates[i] != 0 ? 1 : 0;
        }

        var leaves = new int[painted];
        for (int i = 0, k = 0; i < strict.LeafCount; i++)
        {
            if (strict.LeafStates[i] != 0)
            {
                leaves[k++] = i;
            }
        }

        return (surface, new PaintLeafTriangles(vertices, strict.LeafIds, strict.LeafStates, leaves));
    }

    private static Func<PaintPoint, PaintVertex> Placer(Part part, Instance instance, Point3 taskOffset, out bool mirrored)
    {
        long k = part.Mesh.NmPerUnit;
        IReadOnlyList<AffineRaw> chain = part.PlacementChain(instance);
        Affine34 m = Placement.Effective(chain, k, part.Mesh.TranslationInMm);
        mirrored = Placement.MirrorSign(chain) < 0;
        Point3 shift = taskOffset;
        if (instance.BedDropNm is Point3 t)
        {
            shift = new Point3(shift.X + t.X, shift.Y + t.Y, shift.Z + t.Z);
        }

        if (instance.PlateShiftNm is Point3 s)
        {
            shift = new Point3(shift.X + s.X, shift.Y + s.Y, shift.Z + s.Z);
        }

        return p =>
        {
            (double x, double y, double z) = m.Apply(p.X, p.Y, p.Z);
            return new PaintVertex((x * k) + shift.X, (y * k) + shift.Y, (z * k) + shift.Z);
        };
    }
}

/// <summary>叶三角形的视图：第 t 个为 <paramref name="leaves"/>[t] 号叶，状态取 <paramref name="states"/>，
/// 三顶点读放置后的顶点池 <paramref name="vertices"/>；每叶约 20 字节（原表 80 字节）。</summary>
internal sealed class PaintLeafTriangles(PaintVertex[] vertices, int[] ids, int[] states, int[] leaves) : IReadOnlyList<PaintTriangle>
{
    public int Count => leaves.Length;

    public PaintTriangle this[int index]
    {
        get
        {
            int leaf = leaves[index];
            return new PaintTriangle(states[leaf], vertices[ids[3 * leaf]], vertices[ids[(3 * leaf) + 1]], vertices[ids[(3 * leaf) + 2]]);
        }
    }

    public IEnumerator<PaintTriangle> GetEnumerator()
    {
        for (int t = 0; t < leaves.Length; t++)
        {
            yield return this[t];
        }
    }

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>按次序连接的几个叶三角形表（实例的各模型零件，按零件次序）。</summary>
internal sealed class PaintTriangleChain : IReadOnlyList<PaintTriangle>
{
    private readonly List<IReadOnlyList<PaintTriangle>> _parts = [];
    private readonly List<int> _starts = [];

    public int Count { get; private set; }

    public void Add(IReadOnlyList<PaintTriangle> part)
    {
        ArgumentNullException.ThrowIfNull(part);
        if (part.Count == 0)
        {
            return;
        }

        _starts.Add(Count);
        _parts.Add(part);
        Count += part.Count;
    }

    public PaintTriangle this[int index]
    {
        get
        {
            if ((uint)index >= (uint)Count)
            {
                throw new ArgumentOutOfRangeException(nameof(index));
            }

            int k = _starts.BinarySearch(index);
            if (k < 0)
            {
                k = ~k - 1;
            }

            return _parts[k][index - _starts[k]];
        }
    }

    public IEnumerator<PaintTriangle> GetEnumerator()
    {
        foreach (IReadOnlyList<PaintTriangle> part in _parts)
        {
            for (int t = 0; t < part.Count; t++)
            {
                yield return part[t];
            }
        }
    }

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}
