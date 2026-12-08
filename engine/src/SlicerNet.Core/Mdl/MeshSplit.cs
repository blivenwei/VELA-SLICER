using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Mdl;

/// <summary>零件网格是否可拆成多块，照原版 <c>its_is_splittable</c>〔Lix 3bd21e04
/// <c>MeshSplitImpl.hpp</c>〕：三角形只经方向相反的公共边相邻（每条边只配第一个未配过的邻面），从第一个三角形走完一块后还剩三角形即可拆。只按顶点下标判，不按坐标合并顶点。</summary>
public static class MeshSplit
{
    /// <summary>零件所用三角形（按 <see cref="Part.Subset"/>）是否多于一块。</summary>
    public static bool IsSplittable(Part part)
    {
        ArgumentNullException.ThrowIfNull(part);
        int[] all = part.Mesh.Triangles;
        int count = part.Mesh.TriangleCount;
        int[] faces = part.Subset.IsAll ? Identity(count) : part.Subset.Resolve(count);
        return IsSplittable(all, faces);
    }

    /// <summary><paramref name="faces"/> 为 <paramref name="triangles"/>（每三个顶点下标一个三角形）中所取三角形的序号。</summary>
    internal static bool IsSplittable(int[] triangles, int[] faces)
    {
        int n = faces.Length;
        if (n < 2)
        {
            return false;
        }

        int V(int f, int k) => triangles[(3 * faces[f]) + k];

        // 顶点 → 三角形（原版 VertexFaceIndex：按三角形序号升序）。
        var byVertex = new Dictionary<int, List<int>>();
        for (int f = 0; f < n; f++)
        {
            for (int k = 0; k < 3; k++)
            {
                int v = V(f, k);
                if (!byVertex.TryGetValue(v, out List<int>? list))
                {
                    list = [];
                    byVertex[v] = list;
                }

                if (list.Count == 0 || list[^1] != f)
                {
                    list.Add(f);
                }
            }
        }

        var neighbors = new int[3 * n];
        Array.Fill(neighbors, -1);
        for (int f = 0; f < n; f++)
        {
            for (int e = 0; e < 3; e++)
            {
                if (neighbors[(3 * f) + e] != -1)
                {
                    continue;
                }

                int a = V(f, e), b = V(f, (e + 1) % 3); // its_triangle_edge
                foreach (int other in byVertex[a])
                {
                    if (other <= f)
                    {
                        continue;
                    }

                    int vi = -1;
                    for (int k = 0; k < 3; k++)
                    {
                        if (V(other, k) == b)
                        {
                            vi = k;
                            break;
                        }
                    }

                    if (vi < 0 || V(other, (vi + 1) % 3) != a || neighbors[(3 * other) + vi] != -1)
                    {
                        continue;
                    }

                    neighbors[(3 * f) + e] = other;
                    neighbors[(3 * other) + vi] = f;
                    break;
                }
            }
        }

        // 从第一个三角形走完一块（NeighborVisitor），看是否走到全部。
        var seen = new bool[n];
        var stack = new Stack<int>();
        stack.Push(0);
        seen[0] = true;
        int visited = 1;
        while (stack.Count > 0)
        {
            int f = stack.Pop();
            for (int e = 0; e < 3; e++)
            {
                int g = neighbors[(3 * f) + e];
                if (g >= 0 && !seen[g])
                {
                    seen[g] = true;
                    visited++;
                    stack.Push(g);
                }
            }
        }

        return visited < n;
    }

    private static int[] Identity(int count)
    {
        var r = new int[count];
        for (int i = 0; i < count; i++)
        {
            r[i] = i;
        }

        return r;
    }
}
