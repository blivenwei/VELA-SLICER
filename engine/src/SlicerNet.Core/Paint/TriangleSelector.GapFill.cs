using System;
using System.Collections.Generic;
using SlicerNet.Core.Mesh;

namespace SlicerNet.Core.Paint;

/// <summary>
/// 缝隙填充〔照 Bambu Studio GLGizmoPainterBase.cpp <c>TrianglePatch::is_fragment</c>、<c>TriangleSelectorPatch::update_selector_triangles</c>、
/// <c>update_triangles_per_patch</c>；Orca 同〕。
/// 原版写在界面类 TriangleSelectorPatch 里（按色块分组画、"执行"时改状态），这里只移植改状态的部分。
/// </summary>
internal sealed partial class TriangleSelector
{
    /// <summary>〔照 Bambu GLGizmoPainterBase.hpp GapAreaMax〕：色块面积累加到此为止（大于它的不会是碎块）。</summary>
    internal const float GapAreaMax = 5f;

    /// <summary>
    /// 面积（网格坐标，mm²）小于 <paramref name="gapArea"/> 的同状态连通色块（含未涂的）改成邻接色块中编号最小的状态；
    /// 没有邻块的不改。返回改了的叶三角形数。
    /// </summary>
    public int GapFill(float gapArea)
    {
        var patches = new List<(EnforcerBlockerType Type, List<int> Facets, SortedSet<EnforcerBlockerType> Neighbors, double Area)>();
        (Vec3i[] neighbors, Vec3i[] neighborsPropagated) = PrecomputeAllNeighbors();
        var visited = new bool[_triangleCount];
        int startFacetIdx = 0;
        while (true)
        {
            for (; startFacetIdx < _triangleCount; startFacetIdx++)
            {
                if (!visited[startFacetIdx] && _triangles[startFacetIdx].Valid && !_triangles[startFacetIdx].IsSplit)
                {
                    break;
                }
            }

            if (startFacetIdx >= _triangleCount)
            {
                break;
            }

            EnforcerBlockerType startState = _triangles[startFacetIdx].State;
            var facets = new List<int>();
            var neighborTypes = new SortedSet<EnforcerBlockerType>();
            double area = 0;
            var queue = new Queue<int>();
            queue.Enqueue(startFacetIdx);
            while (queue.Count > 0)
            {
                int current = queue.Dequeue();
                if (!visited[current])
                {
                    ref readonly Triangle tr = ref _triangles[current];
                    facets.Add(current);

                    // calc_fragment_area：逐三角形累加，到 GapAreaMax 为止（原版在整块收集完后算，次序相同）。
                    if (area < GapAreaMax)
                    {
                        Vec3f v0 = _vertices[tr.V0].V, v1 = _vertices[tr.V1].V, v2 = _vertices[tr.V2].V;
                        area += Math.Abs((v0 - v1).Cross(v0 - v2).Norm()) / 2;
                    }

                    foreach (int trIdx in GetAllTouchingTriangles(current, neighbors[current], neighborsPropagated[current]))
                    {
                        if (trIdx < 0)
                        {
                            continue;
                        }

                        if (_triangles[trIdx].State != startState)
                        {
                            neighborTypes.Add(_triangles[trIdx].State);
                            continue;
                        }

                        if (!visited[trIdx])
                        {
                            queue.Enqueue(trIdx);
                        }
                    }
                }

                visited[current] = true;
            }

            patches.Add((startState, facets, neighborTypes, area));
        }

        int changed = 0;
        foreach (var patch in patches)
        {
            if (!(patch.Area < gapArea) || patch.Neighbors.Count == 0)
            {
                continue;
            }

            EnforcerBlockerType type = patch.Neighbors.Min;
            foreach (int facet in patch.Facets)
            {
                _triangles[facet].State = type;
                changed++;
            }
        }

        return changed;
    }
}
