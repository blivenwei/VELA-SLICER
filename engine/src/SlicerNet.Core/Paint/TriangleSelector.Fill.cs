using System;
using System.Collections.Generic;
using SlicerNet.Core.Mesh;

namespace SlicerNet.Core.Paint;

/// <summary>种子填充 / 桶填充、全树邻面预计算与填充轮廓〔照 Lix TriangleSelector.cpp〕。</summary>
internal sealed partial class TriangleSelector
{
    private const double Epsilon = 1e-4;

    /// <summary>
    /// 种子填充：自命中面起沿原始网格邻面扩展，相邻面法向夹角不超过 <paramref name="seedFillAngle"/> 者标为种子选中
    /// （已细分的面选中其全部子三角形）。命中面已被选中且未强制、无裁剪面时不重算。
    /// </summary>
    public void SeedFillSelectTriangles(
        Vec3f hit,
        int facetStart,
        Affine34 trafoNoTranslate,
        ClippingPlane clp,
        float seedFillAngle,
        float highlightByAngleDeg = 0f,
        bool forceReselection = false)
    {
        int startFacetIdx = SelectUnsplitTriangle(hit, facetStart);
        if (startFacetIdx >= 0 && _triangles[startFacetIdx].SelectedBySeedFill && !forceReselection && !clp.IsActive)
        {
            return;
        }

        SeedFillUnselectAllTriangles();

        var visited = new bool[_triangleCount];
        var facetQueue = new Queue<int>();
        facetQueue.Enqueue(facetStart);

        double facetAngleLimit = MathF.Cos(Deg2Rad(seedFillAngle)) - Epsilon;
        float highlightAngleLimit = -MathF.Cos(Deg2Rad(highlightByAngleDeg));

        // 原版在循环内每次重算，结果相同。
        Mat3f normalMatrix = PaintLinAlg.NormalMatrix(trafoNoTranslate);
        while (facetQueue.Count > 0)
        {
            int currentFacet = facetQueue.Dequeue();
            Vec3f facetNormal = _faceNormals[_triangles[currentFacet].SourceTriangle];
            float worldNormalZ = normalMatrix.Mul(facetNormal).Normalized().Z;
            if (!visited[currentFacet] && (highlightByAngleDeg == 0f || worldNormalZ < highlightAngleLimit))
            {
                if (_triangles[currentFacet].IsSplit)
                {
                    for (int s = 0; s <= _triangles[currentFacet].NumberOfSplits; ++s)
                    {
                        // 子三角形与父同法向，直接入队。
                        int child = _triangles[currentFacet].Child(s);
                        if (!visited[child])
                        {
                            facetQueue.Enqueue(child);
                        }
                    }
                }
                else
                {
                    _triangles[currentFacet].SelectedBySeedFill = true;
                }

                if (currentFacet < _origSizeIndices)
                {
                    // 只在原始三角形间传播。
                    Vec3i nb = _neighbors[currentFacet];
                    for (int e = 0; e < 3; e++)
                    {
                        int neighborIdx = nb[e];
                        if (neighborIdx >= 0 && !visited[neighborIdx] && !IsFacetClipped(neighborIdx, clp))
                        {
                            Vec3f n1 = _faceNormals[_triangles[neighborIdx].SourceTriangle];
                            Vec3f n2 = _faceNormals[_triangles[currentFacet].SourceTriangle];
                            if (Math.Clamp(n1.Dot(n2), 0f, 1f) >= facetAngleLimit)
                            {
                                facetQueue.Enqueue(neighborIdx);
                            }
                        }
                    }
                }
            }

            visited[currentFacet] = true;
        }
    }

    private void PrecomputeAllNeighborsRecursive(int facetIdx, Vec3i neighbors, Vec3i neighborsPropagated, Vec3i[] neighborsOut, Vec3i[] neighborsPropagatedOut)
    {
        ref readonly Triangle tr = ref _triangles[facetIdx];
        if (!tr.Valid)
        {
            return;
        }

        neighborsOut[facetIdx] = neighbors;
        neighborsPropagatedOut[facetIdx] = neighborsPropagated;
        if (tr.IsSplit)
        {
            int numOfChildren = tr.NumberOfSplits + 1;
            if (numOfChildren != 1)
            {
                for (int i = 0; i < numOfChildren; ++i)
                {
                    Vec3i childNeighbors = ChildNeighbors(in tr, neighbors, i);
                    PrecomputeAllNeighborsRecursive(
                        tr.Child(i),
                        childNeighbors,
                        ChildNeighborsPropagated(in tr, neighborsPropagated, i, childNeighbors),
                        neighborsOut,
                        neighborsPropagatedOut);
                }
            }
        }
    }

    /// <summary>全树各三角形的同深度邻面与逐层传播邻面。</summary>
    public (Vec3i[] Neighbors, Vec3i[] NeighborsPropagated) PrecomputeAllNeighbors()
    {
        var neighbors = new Vec3i[_triangleCount];
        var neighborsPropagated = new Vec3i[_triangleCount];
        Array.Fill(neighbors, Vec3i.None);
        Array.Fill(neighborsPropagated, Vec3i.None);
        for (int facetIdx = 0; facetIdx < _origSizeIndices; ++facetIdx)
        {
            neighbors[facetIdx] = _neighbors[facetIdx];
            neighborsPropagated[facetIdx] = neighbors[facetIdx];
            if (_triangles[facetIdx].IsSplit)
            {
                PrecomputeAllNeighborsRecursive(facetIdx, neighbors[facetIdx], neighborsPropagated[facetIdx], neighbors, neighborsPropagated);
            }
        }

        return (neighbors, neighborsPropagated);
    }

    // 追加贴着边 (vertexi, vertexj) 整段的叶子三角形（只贴一部分的低深度者不加）。
    private void AppendTouchingSubtriangles(int itriangle, int vertexi, int vertexj, List<int> touchingSubtrianglesOut)
    {
        if (itriangle == -1)
        {
            return;
        }

        (int first, int second) = TriangleSubtriangles(itriangle, vertexi, vertexj);
        if (first != -1)
        {
            ProcessSubtriangle(first, Partition.First);
        }

        if (second != -1)
        {
            ProcessSubtriangle(second, Partition.Second);
        }

        void ProcessSubtriangle(int subtriangleIdx, Partition partition)
        {
            if (!_triangles[subtriangleIdx].IsSplit)
            {
                touchingSubtrianglesOut.Add(subtriangleIdx);
            }
            else
            {
                int midpoint = TriangleMidpoint(itriangle, vertexi, vertexj);
                if (midpoint != -1)
                {
                    AppendTouchingSubtriangles(
                        subtriangleIdx,
                        partition == Partition.First ? vertexi : midpoint,
                        partition == Partition.First ? midpoint : vertexj,
                        touchingSubtrianglesOut);
                }
                else
                {
                    AppendTouchingSubtriangles(subtriangleIdx, vertexi, vertexj, touchingSubtrianglesOut);
                }
            }
        }
    }

    // 追加贴着边 (vertexi, vertexj) 且未被种子选中的叶子三角形的边段。
    private void AppendTouchingEdges(int itriangle, int vertexi, int vertexj, List<(int A, int B)> touchingEdgesOut)
    {
        if (itriangle == -1)
        {
            return;
        }

        (int first, int second) = TriangleSubtriangles(itriangle, vertexi, vertexj);
        if (first != -1)
        {
            ProcessSubtriangle(first, Partition.First);
        }

        if (second != -1)
        {
            ProcessSubtriangle(second, Partition.Second);
        }

        void ProcessSubtriangle(int subtriangleIdx, Partition partition)
        {
            if (!_triangles[subtriangleIdx].IsSplit)
            {
                if (!_triangles[subtriangleIdx].SelectedBySeedFill)
                {
                    int midpoint = TriangleMidpoint(itriangle, vertexi, vertexj);
                    if (partition == Partition.First && midpoint != -1)
                    {
                        touchingEdgesOut.Add((vertexi, midpoint));
                    }
                    else if (partition == Partition.First && midpoint == -1)
                    {
                        touchingEdgesOut.Add((vertexi, vertexj));
                    }
                    else
                    {
                        touchingEdgesOut.Add((midpoint, vertexj));
                    }
                }
            }
            else
            {
                int midpoint = TriangleMidpoint(itriangle, vertexi, vertexj);
                if (midpoint != -1)
                {
                    AppendTouchingEdges(
                        subtriangleIdx,
                        partition == Partition.First ? vertexi : midpoint,
                        partition == Partition.First ? midpoint : vertexj,
                        touchingEdgesOut);
                }
                else
                {
                    AppendTouchingEdges(subtriangleIdx, vertexi, vertexj, touchingEdgesOut);
                }
            }
        }
    }

    /// <summary>
    /// 桶填充：自命中的叶三角形起，在同状态、未裁剪、法向夹角不超过 <paramref name="seedFillAngle"/>（负值关闭角度判定）的
    /// 相接叶子间扩展；<paramref name="propagate"/> 为 false 时只选命中的叶子。
    /// </summary>
    public void BucketFillSelectTriangles(Vec3f hit, int facetStart, ClippingPlane clp, float seedFillAngle, bool propagate, bool forceReselection = false)
    {
        int startFacetIdx = SelectUnsplitTriangle(hit, facetStart);
        if (startFacetIdx == -1 || (_triangles[startFacetIdx].SelectedBySeedFill && !forceReselection && !clp.IsActive))
        {
            return;
        }

        EnforcerBlockerType startFacetState = _triangles[startFacetIdx].State;
        SeedFillUnselectAllTriangles();

        if (!propagate)
        {
            _triangles[startFacetIdx].SelectedBySeedFill = true;
            return;
        }

        double facetAngleLimit = (seedFillAngle < 0f ? -1f : MathF.Cos(Deg2Rad(seedFillAngle))) - Epsilon;

        (Vec3i[] neighbors, Vec3i[] neighborsPropagated) = PrecomputeAllNeighbors();
        var visited = new bool[_triangleCount];
        var facetQueue = new Queue<int>();
        facetQueue.Enqueue(startFacetIdx);
        while (facetQueue.Count > 0)
        {
            int currentFacet = facetQueue.Dequeue();
            if (!visited[currentFacet])
            {
                _triangles[currentFacet].SelectedBySeedFill = true;
                List<int> touchingTriangles = GetAllTouchingTriangles(currentFacet, neighbors[currentFacet], neighborsPropagated[currentFacet]);
                foreach (int trIdx in touchingTriangles)
                {
                    if (trIdx < 0 || visited[trIdx] || _triangles[trIdx].State != startFacetState || IsFacetClipped(trIdx, clp))
                    {
                        continue;
                    }

                    Vec3f n1 = _faceNormals[_triangles[trIdx].SourceTriangle];
                    Vec3f n2 = _faceNormals[_triangles[currentFacet].SourceTriangle];
                    if (seedFillAngle >= -Epsilon && Math.Clamp(n1.Dot(n2), 0f, 1f) < facetAngleLimit)
                    {
                        continue;
                    }

                    facetQueue.Enqueue(trIdx);
                }
            }

            visited[currentFacet] = true;
        }
    }

    // 与叶子 facet_idx 相接的全部叶子：三边整段贴着的子三角形 + 逐层传播邻面中的叶子。
    private List<int> GetAllTouchingTriangles(int facetIdx, Vec3i neighbors, Vec3i neighborsPropagated)
    {
        var touchingTriangles = new List<int>();
        ref readonly Triangle tr = ref _triangles[facetIdx];
        var vertices = new Vec3i(tr.V0, tr.V1, tr.V2);
        AppendTouchingSubtriangles(neighbors[0], vertices[1], vertices[0], touchingTriangles);
        AppendTouchingSubtriangles(neighbors[1], vertices[2], vertices[1], touchingTriangles);
        AppendTouchingSubtriangles(neighbors[2], vertices[0], vertices[2], touchingTriangles);

        for (int e = 0; e < 3; e++)
        {
            int neighborIdx = neighborsPropagated[e];
            if (neighborIdx != -1 && !_triangles[neighborIdx].IsSplit)
            {
                touchingTriangles.Add(neighborIdx);
            }
        }

        return touchingTriangles;
    }

    /// <summary>种子选区的边界边（顶点下标对）。</summary>
    public List<(int A, int B)> GetSeedFillContour()
    {
        var edgesOut = new List<(int A, int B)>();
        for (int facetIdx = 0; facetIdx < _origSizeIndices; ++facetIdx)
        {
            Vec3i neighbors = _neighbors[facetIdx];
            GetSeedFillContourRecursive(facetIdx, neighbors, neighbors, edgesOut);
        }

        return edgesOut;
    }

    private void GetSeedFillContourRecursive(int facetIdx, Vec3i neighbors, Vec3i neighborsPropagated, List<(int A, int B)> edgesOut)
    {
        ref readonly Triangle tr = ref _triangles[facetIdx];
        if (!tr.Valid)
        {
            return;
        }

        if (tr.IsSplit)
        {
            int numOfChildren = tr.NumberOfSplits + 1;
            if (numOfChildren != 1)
            {
                for (int i = 0; i < numOfChildren; ++i)
                {
                    Vec3i childNeighbors = ChildNeighbors(in tr, neighbors, i);
                    GetSeedFillContourRecursive(tr.Child(i), childNeighbors, ChildNeighborsPropagated(in tr, neighborsPropagated, i, childNeighbors), edgesOut);
                }
            }
        }
        else if (tr.SelectedBySeedFill)
        {
            var vertices = new Vec3i(tr.V0, tr.V1, tr.V2);
            AppendTouchingEdges(neighbors[0], vertices[1], vertices[0], edgesOut);
            AppendTouchingEdges(neighbors[1], vertices[2], vertices[1], edgesOut);
            AppendTouchingEdges(neighbors[2], vertices[0], vertices[2], edgesOut);

            // 只贴着一部分边的低深度邻面。
            for (int idx = 0; idx < 3; ++idx)
            {
                int neighborTrIdx = neighborsPropagated[idx];
                if (neighborTrIdx != -1 && !_triangles[neighborTrIdx].IsSplit && !_triangles[neighborTrIdx].SelectedBySeedFill)
                {
                    edgesOut.Add((vertices[idx], vertices[NextIdxModulo(idx, 3)]));
                }
            }
        }
    }

    /// <summary>清除全部叶子的种子选中标记。</summary>
    public void SeedFillUnselectAllTriangles()
    {
        for (int i = 0; i < _triangleCount; ++i)
        {
            if (!_triangles[i].IsSplit)
            {
                _triangles[i].SelectedBySeedFill = false;
            }
        }
    }

    /// <summary>把种子选中的叶子设为 <paramref name="newState"/>，再合并同状态的子三角形。</summary>
    public void SeedFillApplyOnTriangles(EnforcerBlockerType newState)
    {
        for (int i = 0; i < _triangleCount; ++i)
        {
            ref Triangle tr = ref _triangles[i];
            if (!tr.IsSplit && tr.SelectedBySeedFill)
            {
                tr.State = newState;
            }
        }

        for (int i = 0; i < _triangleCount; ++i)
        {
            if (_triangles[i].IsSplit && _triangles[i].Valid)
            {
                RemoveUselessChildren(i);
            }
        }
    }
}
