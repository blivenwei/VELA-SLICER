using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Mesh;

/// <summary>按连通拆出的一块网格：float 顶点（xyz 连续）、三角形下标，以及各三角形在源网格中的序号。</summary>
internal sealed record MeshPiece(float[] Vertices, int[] Triangles, int[] SourceTriangles);

/// <summary>
/// 网格按边连通拆块，由 Lix 原样翻译〔Lix MeshSplitImpl.hpp <c>its_split</c>、<c>create_face_neighbors_index</c>；
/// TriangleMesh.cpp <c>TriangleMesh::split</c>、<c>its_volume</c>、<c>its_flip_triangles</c>〕。
/// 原版邻接表用 tbb 并行建，这里顺序建（结果按面序号确定）。
/// </summary>
internal static class MeshSplit
{
    /// <summary>
    /// 拆块：块按种子面（最小的未访问面）次序；块内面按深度优先访问次序，顶点按首次出现次序。
    /// <paramref name="flipNegative"/> 时，有向体积为负的块翻转全部三角形（交换第 1、2 个顶点），同原版 <c>TriangleMesh::split</c>；
    /// 否则同裸的 <c>its_split</c>（布尔运算用）。
    /// </summary>
    public static List<MeshPiece> Split(float[] vertices, int[] triangles, bool flipNegative = true)
    {
        ArgumentNullException.ThrowIfNull(vertices);
        ArgumentNullException.ThrowIfNull(triangles);
        int faces = triangles.Length / 3;
        var pieces = new List<MeshPiece>();
        if (faces == 0)
        {
            return pieces;
        }

        int[] neighbors = FaceNeighbors(vertices.Length / 3, triangles);
        var visited = new bool[faces];
        var partOf = new int[vertices.Length / 3];
        var image = new int[vertices.Length / 3];
        Array.Fill(partOf, -1);
        var stack = new Stack<int>();
        int seed = 0;
        for (int part = 0; ; part++)
        {
            while (seed < faces && visited[seed])
            {
                seed++;
            }

            if (seed == faces)
            {
                break;
            }

            var facets = new List<int>();
            int first = seed++;
            facets.Add(first);
            visited[first] = true;
            stack.Push(first);
            while (stack.Count > 0)
            {
                int f = stack.Pop();
                for (int e = 0; e < 3; e++)
                {
                    int n = neighbors[(f * 3) + e];
                    if (n >= 0 && !visited[n])
                    {
                        facets.Add(n);
                        visited[n] = true;
                        stack.Push(n);
                    }
                }
            }

            var verts = new List<float>();
            var tris = new int[facets.Count * 3];
            for (int k = 0; k < facets.Count; k++)
            {
                for (int v = 0; v < 3; v++)
                {
                    int vi = triangles[(facets[k] * 3) + v];
                    if (partOf[vi] != part)
                    {
                        partOf[vi] = part;
                        image[vi] = verts.Count / 3;
                        verts.Add(vertices[vi * 3]);
                        verts.Add(vertices[(vi * 3) + 1]);
                        verts.Add(vertices[(vi * 3) + 2]);
                    }

                    tris[(k * 3) + v] = image[vi];
                }
            }

            float[] pv = [.. verts];
            if (flipNegative && Volume(pv, tris) < 0)
            {
                for (int k = 0; k < tris.Length; k += 3)
                {
                    (tris[k + 1], tris[k + 2]) = (tris[k + 2], tris[k + 1]);
                }
            }

            pieces.Add(new MeshPiece(pv, tris, [.. facets]));
        }

        return pieces;
    }

    /// <summary>
    /// 面邻接（每面三条边各一个邻面，没有为 −1）：边 (v_e, v_{e+1}) 只与反向含该边、且该边尚未配对的后序面配对〔MeshSplitImpl.hpp〕。
    /// </summary>
    internal static int[] FaceNeighbors(int vertexCount, int[] triangles)
    {
        int faces = triangles.Length / 3;
        var neighbors = new int[faces * 3];
        Array.Fill(neighbors, -1);

        // 顶点 → 相邻面（按面序号升序），同原版 VertexFaceIndex。
        var start = new int[vertexCount + 1];
        foreach (int v in triangles)
        {
            start[v + 1]++;
        }

        for (int i = 2; i < start.Length; i++)
        {
            start[i] += start[i - 1];
        }

        var all = new int[triangles.Length];
        var fill = (int[])start.Clone();
        for (int f = 0; f < faces; f++)
        {
            for (int i = 0; i < 3; i++)
            {
                all[fill[triangles[(f * 3) + i]]++] = f;
            }
        }

        for (int f = 0; f < faces; f++)
        {
            for (int e = 0; e < 3; e++)
            {
                if (neighbors[(f * 3) + e] != -1)
                {
                    continue;
                }

                int a = triangles[(f * 3) + e];
                int b = triangles[(f * 3) + ((e + 1) % 3)];
                for (int k = start[a]; k < start[a + 1]; k++)
                {
                    int other = all[k];
                    if (other <= f)
                    {
                        continue;
                    }

                    int vi = VertexIndex(triangles, other, b);
                    if (vi < 0 || triangles[(other * 3) + ((vi + 1) % 3)] != a || neighbors[(other * 3) + vi] != -1)
                    {
                        continue;
                    }

                    neighbors[(f * 3) + e] = other;
                    neighbors[(other * 3) + vi] = f;
                    break;
                }
            }
        }

        return neighbors;
    }

    /// <summary>开边数（没有邻面的边）〔TriangleMesh.cpp <c>its_num_open_edges</c>〕。</summary>
    internal static int OpenEdges(int vertexCount, int[] triangles)
    {
        int n = 0;
        foreach (int x in FaceNeighbors(vertexCount, triangles))
        {
            n += x < 0 ? 1 : 0;
        }

        return n;
    }

    /// <summary>
    /// 只被一个面用到的边数：边不分方向，按顶点下标认（不合并同位置的顶点），每个面的三条边都计入（退化面也计入）。
    /// 逐行译自 Bambu Studio 2.9.2.62 TriangleMesh.cpp 1919–1943 <c>its_num_open_edges</c>（该版本把它改成了排序后数只出现一次的边）。
    /// 与 <see cref="OpenEdges"/> 不是同一个数：那一个按 Lix 的面邻接配对，两个面同向共用的边两侧各算一条，这里不算。
    /// </summary>
    internal static int EdgesUsedOnce(int[] triangles)
    {
        var edges = new long[triangles.Length - (triangles.Length % 3)];
        for (int k = 0; k + 2 < triangles.Length; k += 3)
        {
            for (int i = 0; i < 3; i++)
            {
                int v0 = triangles[k + i];
                int v1 = triangles[k + ((i + 1) % 3)];
                if (v0 > v1)
                {
                    (v0, v1) = (v1, v0);
                }

                edges[k + i] = ((long)v0 << 32) | (uint)v1;
            }
        }

        Collections.StableSort.Sort(edges);
        int open = 0;
        for (int i = 0; i < edges.Length;)
        {
            int j = i + 1;
            while (j < edges.Length && edges[j] == edges[i])
            {
                j++;
            }

            if (j - i == 1)
            {
                open++;
            }

            i = j;
        }

        return open;
    }

    private static int VertexIndex(int[] triangles, int face, int vertex)
    {
        for (int i = 0; i < 3; i++)
        {
            if (triangles[(face * 3) + i] == vertex)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>有向体积（float，以首顶点为参考点）〔TriangleMesh.cpp its_volume〕。</summary>
    internal static float Volume(float[] v, int[] t)
    {
        if (t.Length == 0 || v.Length == 0)
        {
            return 0f;
        }

        float px = v[0], py = v[1], pz = v[2];
        float volume = 0f;
        for (int k = 0; k + 2 < t.Length; k += 3)
        {
            int a = t[k] * 3, b = t[k + 1] * 3, c = t[k + 2] * 3;
            float ux = v[b] - v[a], uy = v[b + 1] - v[a + 1], uz = v[b + 2] - v[a + 2];
            float wx = v[c] - v[a], wy = v[c + 1] - v[a + 1], wz = v[c + 2] - v[a + 2];
            float cx = (uy * wz) - (uz * wy);
            float cy = (uz * wx) - (ux * wz);
            float cz = (ux * wy) - (uy * wx);
            float norm = MathF.Sqrt((cx * cx) + (cy * cy) + (cz * cz));
            float nx = cx, ny = cy, nz = cz;
            if (norm * norm > 0)
            {
                nx /= norm;
                ny /= norm;
                nz /= norm;
            }

            float area = (float)(0.5 * norm);
            float height = (nx * (v[a] - px)) + (ny * (v[a + 1] - py)) + (nz * (v[a + 2] - pz));
            volume += (area * height) / 3.0f;
        }

        return volume;
    }

    /// <summary>
    /// 网格是否退化到没有三维凸包（全部顶点共面或不足 4 个）：原版 qhull 此时给不出凸包，<c>ModelVolume::split</c> 删去该部件〔Model.cpp〕。
    /// </summary>
    internal static bool IsFlat(float[] v)
    {
        int n = v.Length / 3;
        if (n < 4)
        {
            return true;
        }

        double scale = 0;
        foreach (float x in v)
        {
            scale = Math.Max(scale, Math.Abs(x));
        }

        double tol = Math.Max(scale, 1e-30) * 1e-9;
        int i1 = -1;
        for (int i = 1; i < n && i1 < 0; i++)
        {
            if (Dist(v, 0, i) > tol)
            {
                i1 = i;
            }
        }

        if (i1 < 0)
        {
            return true;
        }

        (double ax, double ay, double az) = Sub(v, i1, 0);
        int i2 = -1;
        double cx = 0, cy = 0, cz = 0;
        for (int i = 1; i < n && i2 < 0; i++)
        {
            (double bx, double by, double bz) = Sub(v, i, 0);
            (cx, cy, cz) = ((ay * bz) - (az * by), (az * bx) - (ax * bz), (ax * by) - (ay * bx));
            if (Math.Sqrt((cx * cx) + (cy * cy) + (cz * cz)) > tol * tol)
            {
                i2 = i;
            }
        }

        if (i2 < 0)
        {
            return true;
        }

        double len = Math.Sqrt((cx * cx) + (cy * cy) + (cz * cz));
        for (int i = 1; i < n; i++)
        {
            (double dx, double dy, double dz) = Sub(v, i, 0);
            if (Math.Abs(((cx * dx) + (cy * dy) + (cz * dz)) / len) > tol)
            {
                return false;
            }
        }

        return true;
    }

    private static (double, double, double) Sub(float[] v, int i, int j) =>
        ((double)v[i * 3] - v[j * 3], (double)v[(i * 3) + 1] - v[(j * 3) + 1], (double)v[(i * 3) + 2] - v[(j * 3) + 2]);

    private static double Dist(float[] v, int i, int j)
    {
        (double x, double y, double z) = Sub(v, i, j);
        return Math.Sqrt((x * x) + (y * y) + (z * z));
    }
}
