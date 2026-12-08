using System;
using System.Collections.Generic;
using System.Globalization;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;

namespace SlicerNet.Core.Slicing;

/// <summary>
/// 输入零件的类型（六类）。输出侧只用 <see cref="PartRole"/>（Printable / Negative）；其余类型在 M4 由本模块报"不支持"。
/// </summary>
public enum ScenePartKind
{
    Printable = 0,
    NegativeVolume = 1,
    Modifier = 2,
    SupportBlocker = 3,
    SupportEnforcer = 4,
    Unknown = 5,

    PreciseSeamCenter = 6,
    PreciseSeamLeft = 7,
    PreciseSeamRight = 8,

    PreciseSeamEnforced = 9,
    PreciseSeamBlocked = 10,
    PreciseSeamNeutral = 11,
}

/// <summary>场景零件类型的归类。</summary>
public static class ScenePartKinds
{
    /// <summary>精确接缝辅助体（强弱六类）。</summary>
    public static bool IsPreciseSeam(this ScenePartKind kind) => kind is >= ScenePartKind.PreciseSeamCenter and <= ScenePartKind.PreciseSeamNeutral;

    /// <summary>精确接缝强辅助体（中心 / 左端 / 右端）。</summary>
    public static bool IsPreciseSeamStrong(this ScenePartKind kind) => kind is >= ScenePartKind.PreciseSeamCenter and <= ScenePartKind.PreciseSeamRight;
}

/// <summary>
/// 放置后的零件网格（nm，任务平移前）。三角形绕序逆时针为外法向；
/// <see cref="TriangleOrdinals"/> 为场景网格中的三角形序号，<see cref="VertexOrigins"/> 为顶点原始序号，二者各自互不相同。
/// </summary>
public sealed class SliceMesh
{
    private SliceMesh(Point3[] vertices, int[] triangles, int[] triangleOrdinals, int[] vertexOrigins)
    {
        Vertices = vertices;
        Triangles = triangles;
        TriangleOrdinals = triangleOrdinals;
        VertexOrigins = vertexOrigins;
    }

    public IReadOnlyList<Point3> Vertices { get; }

    /// <summary>每三角形 3 个顶点下标。</summary>
    public IReadOnlyList<int> Triangles { get; }

    public IReadOnlyList<int> TriangleOrdinals { get; }

    public IReadOnlyList<int> VertexOrigins { get; }

    public int TriangleCount => TriangleOrdinals.Count;

    internal Point3[] VertexArray => (Point3[])Vertices;

    internal int[] TriangleArray => (int[])Triangles;

    internal int[] OrdinalArray => (int[])TriangleOrdinals;

    internal int[] OriginArray => (int[])VertexOrigins;

    /// <summary>
    /// 构造并校验（下标范围、序号唯一）。数组被复制。<paramref name="vertexOrigins"/> 为 null 时取顶点下标，
    /// <paramref name="triangleOrdinals"/> 为 null 时取三角形下标。
    /// </summary>
    public static SliceMesh Create(ReadOnlySpan<Point3> vertices, ReadOnlySpan<int> triangles, ReadOnlySpan<int> triangleOrdinals = default, ReadOnlySpan<int> vertexOrigins = default)
    {
        if (triangles.Length % 3 != 0)
        {
            throw SlicingException.Of("E-SLC-INPUT.index_count");
        }

        int triCount = triangles.Length / 3;
        int[] ordinals = triangleOrdinals.IsEmpty ? Iota(triCount) : triangleOrdinals.ToArray();
        int[] origins = vertexOrigins.IsEmpty ? Iota(vertices.Length) : vertexOrigins.ToArray();
        if (ordinals.Length != triCount || origins.Length != vertices.Length)
        {
            throw SlicingException.Of("E-SLC-INPUT.array_length");
        }

        foreach (int v in triangles)
        {
            if ((uint)v >= (uint)vertices.Length)
            {
                throw SlicingException.Of("E-SLC-INPUT.vertex_range");
            }
        }

        RequireDistinct(ordinals, "triangle ordinals");
        RequireDistinct(origins, "vertex origins");
        return new SliceMesh(vertices.ToArray(), triangles.ToArray(), ordinals, origins);
    }

    public BoundingBox3 Bounds()
    {
        BoundingBox3 box = BoundingBox3.Empty;
        foreach (int v in TriangleArray)
        {
            box = box.Include(VertexArray[v]);
        }

        return box;
    }

    private static int[] Iota(int n)
    {
        var a = new int[n];
        for (int i = 0; i < n; i++)
        {
            a[i] = i;
        }

        return a;
    }

    private static void RequireDistinct(int[] values, string what)
    {
        int[] sorted = (int[])values.Clone();
        StableSort.Sort(sorted);
        for (int i = 1; i < sorted.Length; i++)
        {
            if (sorted[i] == sorted[i - 1])
            {
                throw SlicingException.Of("E-SLC-INPUT.not_distinct", ("what", what));
            }
        }
    }
}

/// <summary>
/// 一个（实例，零件）对。<see cref="Filament"/> 为零件 `extruder` 的生效值减 1（由 P1 解析）。
/// </summary>
public sealed record ScenePart(
    ObjectIndex ObjectIndex,
    InstanceIndex InstanceIndex,
    PartIndex PartIndex,
    string ObjectName,
    string PartName,
    ScenePartKind Kind,
    FilamentId Filament,
    SliceMesh Mesh)
{
    internal string Label => string.Create(CultureInfo.InvariantCulture, $"object {ObjectIndex.Value} '{ObjectName}' instance {InstanceIndex.Value} part {PartIndex.Value} '{PartName}'");
}

/// <summary>切片输入：按（物体，实例，零件）稳定排序且唯一的零件列表。</summary>
public sealed class SliceScene
{
    private readonly ScenePart[] parts;

    public SliceScene(IEnumerable<ScenePart> parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        var list = new List<ScenePart>(parts);
        foreach (ScenePart p in list)
        {
            if (p is null || p.Mesh is null)
            {
                throw SlicingException.Of("E-SLC-INPUT.null_part");
            }

        }

        StableSort.Sort(list, Comparer<ScenePart>.Create(static (a, b) => CompareKey(a, b)));
        for (int i = 1; i < list.Count; i++)
        {
            if (CompareKey(list[i - 1], list[i]) == 0)
            {
                throw SlicingException.Of("E-SLC-INPUT.duplicate_key", ("label", list[i].Label));
            }
        }

        this.parts = [.. list];
    }

    public IReadOnlyList<ScenePart> Parts => parts;

    internal static int CompareKey(ScenePart a, ScenePart b)
    {
        int c = a.ObjectIndex.CompareTo(b.ObjectIndex);
        if (c != 0)
        {
            return c;
        }

        c = a.InstanceIndex.CompareTo(b.InstanceIndex);
        return c != 0 ? c : a.PartIndex.CompareTo(b.PartIndex);
    }
}
