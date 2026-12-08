using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.Triangulation;

namespace SlicerNet.Core.Text;

/// <summary>float 顶点（xyz 平铺）与三角形下标三元组平铺，布局同 Mesh/Cut 的 <c>CutMesh</c>。</summary>
internal sealed record EmbossMesh(float[] Vertices, int[] Triangles);

/// <summary>二维带孔多边形拉伸成封闭网格，翻译自 Lix〔Lix：Emboss.cpp 的
/// add_quad、polygons2model_unique、polygons2model_duplicit、polygons2model；Triangulation.cpp create_changes〕。</summary>
/// <remarks>
/// 顶点、侧面四边形（每条边两个三角形）、顶面 / 底面三角形的数目、绕向约定与写出次序都同原版。
/// 顶面 / 底面的三角剖分不同：原版用 CGAL 约束 Delaunay 三角剖分，这里用本仓库的带孔多边形三角剖分
/// （<see cref="PolygonTriangulation"/>：单调分解，无新增点），逐个带孔多边形调用。两者都只用输入顶点、覆盖同一区域，
/// 所以三角形个数相同、网格同样封闭，但具体对角线与三角形先后不同。
/// 某个多边形不满足三角剖分前提（例如未修复的自交）时，原版 CGAL 的结果无定义；这里跳过该多边形的顶面、底面与侧面
/// （其顶点仍写出、不被引用），网格保持封闭。
/// </remarks>
internal static class EmbossModel
{
    /// <summary>
    /// 无重复坐标时每个点一对顶点（正面、背面），有重复坐标时重复点合并。
    /// 顶点 = 全部正面点，再全部背面点；三角形 = 顶面（翻成逆时针）、底面、各环侧面。
    /// </summary>
    public static EmbossMesh Polygons2Model(List<ExPolygon> shape2d, IProjection projection)
    {
        ArgumentNullException.ThrowIfNull(shape2d);
        ArgumentNullException.ThrowIfNull(projection);
        List<Point2> points = EmbossGeometry.ToPoints(shape2d);
        List<Point2> duplicits = EmbossGeometry.CollectDuplicates(points);
        return duplicits.Count == 0
            ? Polygons2ModelUnique(shape2d, projection, points)
            : Polygons2ModelDuplicit(shape2d, projection, points, duplicits);
    }

    /// <summary>边 i1 → i2 的侧面两个三角形 (i2, i2′, i1)、(i1′, i1, i2′)，′ 为背面点。</summary>
    private static void AddQuad(uint i1, uint i2, List<int> indices, uint countPoint)
    {
        uint i1b = i1 + countPoint;
        uint i2b = i2 + countPoint;
        indices.Add((int)i2);
        indices.Add((int)i2b);
        indices.Add((int)i1);
        indices.Add((int)i1b);
        indices.Add((int)i1);
        indices.Add((int)i2b);
    }

    private static EmbossMesh Polygons2ModelUnique(List<ExPolygon> shape2d, IProjection projection, List<Point2> points)
    {
        List<(int A, int B, int C)> shapeTriangles = Triangulate(shape2d, null, out bool[] skipped);
        uint countPoint = (uint)points.Count;

        var vertices = new float[points.Count * 6];
        int back = points.Count * 3;
        for (int i = 0; i < points.Count; i++)
        {
            (Vec3d f, Vec3d b) = projection.CreateFrontBack(points[i]);
            Put(vertices, 3 * i, f);
            Put(vertices, back + (3 * i), b);
        }

        var indices = new List<int>((shapeTriangles.Count * 6) + (points.Count * 6));
        AddCaps(shapeTriangles, indices, countPoint);

        uint polygonOffset = 0;
        void AddQuads(List<Point2> polygon, bool skip)
        {
            uint polygonPoints = (uint)polygon.Count;
            if (!skip)
            {
                uint prev = polygonOffset + polygonPoints - 1;
                for (uint p = 0; p < polygonPoints; ++p)
                {
                    uint index = polygonOffset + p;
                    AddQuad(prev, index, indices, countPoint);
                    prev = index;
                }
            }

            polygonOffset += polygonPoints;
        }

        for (int e = 0; e < shape2d.Count; e++)
        {
            AddQuads(shape2d[e].Contour, skipped[e]);
            foreach (List<Point2> hole in shape2d[e].Holes)
            {
                AddQuads(hole, skipped[e]);
            }
        }

        return new EmbossMesh(vertices, [.. indices]);
    }

    /// <summary>重复坐标经 changes 合并成一个顶点；相邻两点合并后相同的边不出侧面。</summary>
    private static EmbossMesh Polygons2ModelDuplicit(List<ExPolygon> shape2d, IProjection projection, List<Point2> points, List<Point2> duplicits)
    {
        uint[] changes = CreateChanges(points, duplicits);
        List<(int A, int B, int C)> shapeTriangles = Triangulate(shape2d, changes, out bool[] skipped);
        uint maxChange = 0;
        foreach (uint c in changes)
        {
            maxChange = Math.Max(maxChange, c);
        }

        uint countPoint = maxChange + 1;
        var vertices = new float[(int)countPoint * 6];
        int back = (int)countPoint * 3;
        uint maxIndex = uint.MaxValue;
        for (int i = 0; i < changes.Length; i++)
        {
            uint index = changes[i];
            if (maxIndex != uint.MaxValue && index <= maxIndex)
            {
                continue; // 重复点
            }

            maxIndex = index;
            (Vec3d f, Vec3d b) = projection.CreateFrontBack(points[i]);
            Put(vertices, 3 * (int)index, f);
            Put(vertices, back + (3 * (int)index), b);
        }

        var indices = new List<int>((shapeTriangles.Count * 6) + (points.Count * 6));
        AddCaps(shapeTriangles, indices, countPoint);

        uint polygonOffset = 0;
        void AddQuads(List<Point2> polygon, bool skip)
        {
            uint polygonPoints = (uint)polygon.Count;
            if (!skip)
            {
                uint prev = changes[polygonOffset + polygonPoints - 1];
                for (uint p = 0; p < polygonPoints; ++p)
                {
                    uint index = changes[polygonOffset + p];
                    if (prev == index)
                    {
                        continue;
                    }

                    AddQuad(prev, index, indices, countPoint);
                    prev = index;
                }
            }

            polygonOffset += polygonPoints;
        }

        for (int e = 0; e < shape2d.Count; e++)
        {
            AddQuads(shape2d[e].Contour, skipped[e]);
            foreach (List<Point2> hole in shape2d[e].Holes)
            {
                AddQuads(hole, skipped[e]);
            }
        }

        return new EmbossMesh(vertices, [.. indices]);
    }

    /// <summary>顶面三角形改为 (x, z, y)，底面 (x, y, z) 加背面偏移。三角形按逆时针给出。</summary>
    private static void AddCaps(List<(int A, int B, int C)> shapeTriangles, List<int> indices, uint countPoint)
    {
        foreach ((int a, int b, int c) in shapeTriangles)
        {
            indices.Add(a);
            indices.Add(c);
            indices.Add(b);
        }

        int n = (int)countPoint;
        foreach ((int a, int b, int c) in shapeTriangles)
        {
            indices.Add(a + n);
            indices.Add(b + n);
            indices.Add(c + n);
        }
    }

    /// <summary>每个点的合并后顶点号，重复坐标取第一次出现时的号。<paramref name="duplicits"/> 须升序（collect_duplicates 的输出）。</summary>
    internal static uint[] CreateChanges(List<Point2> points, List<Point2> duplicits)
    {
        var duplicitIndices = new uint[duplicits.Count];
        Array.Fill(duplicitIndices, uint.MaxValue);
        var changes = new uint[points.Count];
        uint index = 0;
        for (int i = 0; i < points.Count; i++)
        {
            Point2 p = points[i];
            int it = duplicits.BinarySearch(p);
            if (it < 0)
            {
                changes[i] = index++;
                continue;
            }

            if (duplicitIndices[it] == uint.MaxValue)
            {
                duplicitIndices[it] = index;
                changes[i] = index++;
            }
            else
            {
                changes[i] = duplicitIndices[it];
            }
        }

        return changes;
    }

    /// <summary>顶面三角剖分（逆时针，下标为全局点号，给出 <paramref name="changes"/> 时换成合并后的号）。替代原版 Triangulation::triangulate，见类型说明。</summary>
    private static List<(int A, int B, int C)> Triangulate(List<ExPolygon> shape2d, uint[]? changes, out bool[] skipped)
    {
        var result = new List<(int A, int B, int C)>();
        skipped = new bool[shape2d.Count];
        int offset = 0;
        for (int e = 0; e < shape2d.Count; e++)
        {
            ExPolygon expoly = shape2d[e];
            int rings = expoly.Holes.Count + 1;
            var lengths = new int[rings];
            var ringOffsets = new int[rings];
            lengths[0] = expoly.Contour.Count;
            int total = lengths[0];
            for (int h = 0; h < expoly.Holes.Count; h++)
            {
                ringOffsets[h + 1] = total;
                lengths[h + 1] = expoly.Holes[h].Count;
                total += lengths[h + 1];
            }

            var vertices = new Point2[total];
            expoly.Contour.CopyTo(vertices, 0);
            for (int h = 0; h < expoly.Holes.Count; h++)
            {
                expoly.Holes[h].CopyTo(vertices, ringOffsets[h + 1]);
            }

            bool ok = false;
            Triangle[] tris = [];
            int triCount = 0;
            if (Array.TrueForAll(lengths, l => l >= 3))
            {
                tris = new Triangle[PolygonTriangulation.MaxTriangleCount(lengths)];
                TriangulationResult r = PolygonTriangulation.Triangulate(vertices, lengths, tris);
                ok = r.IsOk;
                triCount = r.TriangleCount;
            }

            if (!ok)
            {
                skipped[e] = true;
            }
            else
            {
                for (int t = 0; t < triCount; t++)
                {
                    int a = Map(tris[t].A.Ref), b = Map(tris[t].B.Ref), c = Map(tris[t].C.Ref);
                    result.Add(Orient(tris[t]) > 0 ? (a, b, c) : (a, c, b));
                }
            }

            offset += total;

            int Map(VertexRef v)
            {
                int g = offset + ringOffsets[v.Ring] + v.Vertex;
                return changes is null ? g : (int)changes[g];
            }
        }

        return result;
    }

    /// <summary>三角形二倍带符号面积的符号（双精度足够判定非退化三角形的方向）。</summary>
    private static int Orient(Triangle t)
    {
        Point2 a = t.A.Point, b = t.B.Point, c = t.C.Point;
        double cross = ((double)(b.X - a.X) * (c.Y - a.Y)) - ((double)(b.Y - a.Y) * (c.X - a.X));
        return Math.Sign(cross);
    }

    private static void Put(float[] vertices, int at, Vec3d v)
    {
        vertices[at] = (float)v.X;
        vertices[at + 1] = (float)v.Y;
        vertices[at + 2] = (float)v.Z;
    }
}
