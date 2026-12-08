using System.Collections.Generic;

namespace SlicerNet.Core.Mesh.Cut;

/// <summary>切割结果的一半：float 顶点（xyz 平铺）与三角形下标三元组平铺，布局同 <see cref="MeshSplit"/>。</summary>
internal sealed record CutMesh(float[] Vertices, int[] Triangles);

/// <summary>
/// <see cref="MeshCut.Split"/> 的结果：float 顶点（xyz 平铺，先是全部原顶点）、三角形、每个三角形的来源面号，
/// 以及它是否是来源面原样留下（顶点次序也相同）。
/// </summary>
internal sealed record CutSplit(float[] Vertices, int[] Triangles, int[] Parent, bool[] Whole);

/// <summary>stl_vertex（Vec3f）。</summary>
internal readonly record struct CutVertex(float X, float Y, float Z);

/// <summary>Point（Vec2crd，coord_t = int64）〔Lix libslic3r.h〕。</summary>
internal readonly record struct CutPoint(long X, long Y);

/// <summary>stl_triangle_vertex_indices（Vec3i32）。</summary>
internal struct CutFace
{
    public int I0;
    public int I1;
    public int I2;

    public CutFace(int i0, int i1, int i2)
    {
        I0 = i0;
        I1 = i1;
        I2 = i2;
    }

    public int this[int k]
    {
        readonly get => k == 0 ? I0 : (k == 1 ? I1 : I2);
        set
        {
            if (k == 0)
            {
                I0 = value;
            }
            else if (k == 1)
            {
                I1 = value;
            }
            else
            {
                I2 = value;
            }
        }
    }
}

/// <summary>indexed_triangle_set 的工作副本。</summary>
internal sealed class CutIts
{
    public List<CutVertex> Vertices { get; } = [];

    public List<CutFace> Indices { get; } = [];
}

/// <summary>ExPolygon：外轮廓 + 孔。</summary>
internal sealed class CutExPolygon
{
    public CutExPolygon(List<CutPoint> contour)
    {
        Contour = contour;
    }

    public List<CutPoint> Contour { get; }

    public List<List<CutPoint>> Holes { get; } = [];
}

internal struct CutReference
{
    public int PointId;
    public int EdgeId;

    public CutReference(int pointId, int edgeId)
    {
        PointId = pointId;
        EdgeId = edgeId;
    }
}

internal enum FacetEdgeType
{
    General,
    Top,
    Bottom,
    TopBottom,
    Horizontal,
}

internal enum FacetSliceType
{
    NoSlice = 0,
    Slicing = 1,
    Cutting = 2,
}

/// <summary>
/// IntersectionLine〔Lix TriangleMeshSlicer.cpp〕。值类型：原版 cut_mesh 把同一条线
/// emplace_back 进 upper_lines 与 lower_lines 两份拷贝，各自的 skip 标志互不影响。
/// </summary>
internal struct CutLine
{
    /// <summary>SKIP = 0x200（NO_SEED 切割路径不置位）。</summary>
    public const uint Skip = 0x200;

    public CutPoint A;
    public CutPoint B;
    public int AId;
    public int BId;
    public int EdgeAId;
    public int EdgeBId;
    public FacetEdgeType EdgeType;
    public uint Flags;

    public CutLine()
    {
        AId = -1;
        BId = -1;
        EdgeAId = -1;
        EdgeBId = -1;
        EdgeType = FacetEdgeType.General;
    }

    public readonly bool IsSkipped => (Flags & Skip) != 0;
}
