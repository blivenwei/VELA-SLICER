using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using SlicerNet.Core.Collections;

namespace SlicerNet.Core.Mesh.Cut;

/// <summary>
/// 水平面切割网格（可选封口），逐函数翻译自 Lix〔Lix TriangleMeshSlicer.cpp：<c>slice_facet_for_cut_mesh</c>、<c>triangulate_slice</c>、<c>cut_mesh</c>；
/// TriangleMesh.cpp：<c>create_edge_map</c>、<c>its_face_edge_ids</c>、<c>its_compactify_vertices</c>；libslic3r.h〕。
/// </summary>
/// <remarks>
/// 数值类型逐处同原版：顶点 float；缩放坐标 float（scale_ 以 double 除后截成 float）；交点参数 t 与插值 double；交点坐标 coord_t（int64）。
/// .NET JIT 不做乘加收缩；原版若以 clang -ffp-contract=on（arm64 默认）编译，插值 <c>b + (a − b)·t</c> 等表达式可能被收成 FMA，末位可能不同（Windows MSVC x64 构建不收缩，与本实现一致）。
/// 原版 std::sort 不稳定，这里一律用 <see cref="StableSort"/>；键相等的元素次序只在非流形/重复输入时可能影响结果。
/// </remarks>
internal static class MeshCut
{
    private const float Epson = 1e-3f;

    private const double Epsilon = 1e-4;

    private const bool NormalsDown = true;
    private const bool NormalsUp = false;

    /// <summary>
    /// cut_mesh：在高度 <paramref name="z"/>（毫米）处把网格切成上下两半。<paramref name="keepUpper"/> / <paramref name="keepLower"/>
    /// 对应原版 upper / lower 指针是否非空；不保留的一半返回 null。顶点 xyz 平铺（float），三角形为顶点下标三元组平铺。
    /// 每半的顶点：先是全部原顶点，再追加交点，最后封口新增点，然后压缩掉未引用的顶点（its_compactify_vertices）。
    /// </summary>
    public static (CutMesh? Upper, CutMesh? Lower) Cut(float[] vertices, int[] triangles, float z, bool triangulateCaps, bool keepUpper = true, bool keepLower = true)
    {
        ArgumentNullException.ThrowIfNull(vertices);
        ArgumentNullException.ThrowIfNull(triangles);
        if (!keepUpper && !keepLower)
        {
            return (null, null);
        }

        var mesh = new CutIts();
        for (int i = 0; i + 2 < vertices.Length; i += 3)
        {
            mesh.Vertices.Add(new CutVertex(vertices[i], vertices[i + 1], vertices[i + 2]));
        }

        for (int i = 0; i + 2 < triangles.Length; i += 3)
        {
            mesh.Indices.Add(new CutFace(triangles[i], triangles[i + 1], triangles[i + 2]));
        }

        CutIts? upper = keepUpper ? NewHalf(mesh) : null;
        CutIts? lower = keepLower ? NewHalf(mesh) : null;

        var upperLines = new List<CutLine>();
        var lowerLines = new List<CutLine>();
        var upperSliceVertices = new List<int>();
        var lowerSliceVertices = new List<int>();
        int[] facetsEdgeIds = FaceEdgeIds(mesh);
        // std::map<int, Vec3f>：按键升序遍历。
        var sectionVerticesMap = new SortedDictionary<int, CutVertex>();

        var vs = new CutVertex[3];
        var scaled = new CutVertex[3];
        for (int facetIdx = 0; facetIdx < mesh.Indices.Count; ++facetIdx)
        {
            CutFace facet = mesh.Indices[facetIdx];
            vs[0] = mesh.Vertices[facet.I0];
            vs[1] = mesh.Vertices[facet.I1];
            vs[2] = mesh.Vertices[facet.I2];
            float minZ = StdMin(vs[0].Z, StdMin(vs[1].Z, vs[2].Z));
            float maxZ = StdMax(vs[0].Z, StdMax(vs[1].Z, vs[2].Z));

            for (int i = 0; i < 3; i++)
            {
                if (IsEqual(z, vs[i].Z) && !sectionVerticesMap.ContainsKey(facet[i]))
                {
                    sectionVerticesMap.Add(facet[i], vs[i]);
                }
            }

            var line = new CutLine();
            FacetSliceType sliceType = FacetLine(z, vs, scaled, facet, facetsEdgeIds, facetIdx, minZ, maxZ, ref line);

            if (sliceType != FacetSliceType.NoSlice)
            {
                if (line.EdgeType == FacetEdgeType.Top)
                {
                    lowerLines.Add(line);
                    lowerSliceVertices.Add(line.AId);
                    lowerSliceVertices.Add(line.BId);
                }
                else if (line.EdgeType == FacetEdgeType.Bottom)
                {
                    upperLines.Add(line);
                    upperSliceVertices.Add(line.AId);
                    upperSliceVertices.Add(line.BId);
                }
                else if (line.EdgeType == FacetEdgeType.General)
                {
                    lowerLines.Add(line);
                    upperLines.Add(line);
                }
            }

            if (minZ > z || (IsEqual(minZ, z) && maxZ > z))
            {
                upper?.Indices.Add(facet);
            }
            else if (maxZ < z || (IsEqual(maxZ, z) && minZ < z))
            {
                lower?.Indices.Add(facet);
            }
            else if (minZ < z && maxZ > z)
            {
                // 原版找不到独占顶点时 trace 日志后 continue：这一面两半都不要（SplitFacet 返回 false）。
                var sink = new HalvesSink(upper, lower, upperSliceVertices, lowerSliceVertices);
                SplitFacet(ref sink, facet, vs, z, line, facetsEdgeIds, facetIdx);
            }
        }

        CutMesh? upperOut = null;
        CutMesh? lowerOut = null;
        if (upper != null)
        {
            TriangulateSlice(upper, [.. upperLines], upperSliceVertices, mesh.Vertices.Count, z, triangulateCaps, NormalsDown, sectionVerticesMap);
            upperOut = ToCutMesh(upper);
        }

        if (lower != null)
        {
            TriangulateSlice(lower, [.. lowerLines], lowerSliceVertices, mesh.Vertices.Count, z, triangulateCaps, NormalsUp, sectionVerticesMap);
            lowerOut = ToCutMesh(lower);
        }

        return (upperOut, lowerOut);
    }

    /// <summary>
    /// 只分割不分开：跨过平面 <paramref name="z"/> 的面按 <c>cut_mesh</c> 的逐面分割（<see cref="SplitFacet"/>，与 <see cref="Cut"/> 共用）分成两到三个面，其余面原样留下；网格仍是一个整体。
    /// 新顶点按所在边的边号共享，同一条边两侧的面取同一个顶点，所以封闭网格分割后仍封闭；交点只与这条边的两个端点比较（不与第三个顶点比，见 <see cref="SingleSink"/>）。
    /// <see cref="Cut"/> 找不到独占顶点而丢掉的面，这里原样留下。
    /// </summary>
    public static CutSplit Split(float[] vertices, int[] triangles, float z)
    {
        ArgumentNullException.ThrowIfNull(vertices);
        ArgumentNullException.ThrowIfNull(triangles);
        var mesh = new CutIts();
        for (int i = 0; i + 2 < vertices.Length; i += 3)
        {
            mesh.Vertices.Add(new CutVertex(vertices[i], vertices[i + 1], vertices[i + 2]));
        }

        for (int i = 0; i + 2 < triangles.Length; i += 3)
        {
            mesh.Indices.Add(new CutFace(triangles[i], triangles[i + 1], triangles[i + 2]));
        }

        var output = new CutIts();
        output.Vertices.AddRange(mesh.Vertices);
        output.Indices.Capacity = mesh.Indices.Count;
        var parents = new List<int>(mesh.Indices.Count);
        var whole = new List<bool>(mesh.Indices.Count);
        int[] facetsEdgeIds = FaceEdgeIds(mesh);
        var byEdge = new Dictionary<int, int>();
        var vs = new CutVertex[3];
        var scaled = new CutVertex[3];
        for (int facetIdx = 0; facetIdx < mesh.Indices.Count; ++facetIdx)
        {
            CutFace facet = mesh.Indices[facetIdx];
            vs[0] = mesh.Vertices[facet.I0];
            vs[1] = mesh.Vertices[facet.I1];
            vs[2] = mesh.Vertices[facet.I2];
            float minZ = StdMin(vs[0].Z, StdMin(vs[1].Z, vs[2].Z));
            float maxZ = StdMax(vs[0].Z, StdMax(vs[1].Z, vs[2].Z));

            // 分类同 Cut：上半、下半之外、严格跨过平面的面才分割。
            bool upperSide = minZ > z || (IsEqual(minZ, z) && maxZ > z);
            bool lowerSide = !upperSide && (maxZ < z || (IsEqual(maxZ, z) && minZ < z));
            if (!upperSide && !lowerSide && minZ < z && maxZ > z)
            {
                var line = new CutLine();
                FacetLine(z, vs, scaled, facet, facetsEdgeIds, facetIdx, minZ, maxZ, ref line);
                var sink = new SingleSink(output, byEdge, parents, whole, facetIdx);
                int before = output.Indices.Count;
                if (SplitFacet(ref sink, facet, vs, z, line, facetsEdgeIds, facetIdx) && output.Indices.Count > before)
                {
                    continue;
                }

                // 分不开：去掉可能已出的面，原样留下这个面（共享顶点表里多出的点不被引用，由调用方的封闭检查把关）。
                output.Indices.RemoveRange(before, output.Indices.Count - before);
                parents.RemoveRange(before, parents.Count - before);
                whole.RemoveRange(before, whole.Count - before);
            }

            output.Indices.Add(facet);
            parents.Add(facetIdx);
            whole.Add(true);
        }

        CutMesh flat = ToCutMesh(output);
        return new CutSplit(flat.Vertices, flat.Triangles, [.. parents], [.. whole]);
    }

    /// <summary>一个面与平面的交线（<c>cut_mesh</c>：平面在面的高度范围 ± EPSILON 内时调 <c>slice_facet_for_cut_mesh</c>，xy 先缩放）。</summary>
    private static FacetSliceType FacetLine(float z, CutVertex[] vs, CutVertex[] scaled, CutFace facet, int[] facetsEdgeIds, int facetIdx, float minZ, float maxZ, ref CutLine line)
    {
        int idxVertexLowest = IsEqual(vs[1].Z, minZ) ? 1 : (IsEqual(vs[2].Z, minZ) ? 2 : 0);
        if (!(z > minZ - Epsilon && z < maxZ + Epsilon))
        {
            return FacetSliceType.NoSlice;
        }

        for (int i = 0; i < 3; ++i)
        {
            // scale_(x) = x / SCALING_FACTOR（double），存回 float。
            scaled[i] = new CutVertex((float)(vs[i].X / CutLoops.ScalingFactor), (float)(vs[i].Y / CutLoops.ScalingFactor), vs[i].Z);
        }

        return SliceFacetForCutMesh(z, scaled, facet, facetsEdgeIds, facetIdx, idxVertexLowest, IsEqual(minZ, maxZ), ref line);
    }

    /// <summary>逐面分割的输出：新顶点与新面（<see cref="Cut"/> 两半各一份，<see cref="Split"/> 一个网格）。</summary>
    private interface IFacetSink
    {
        /// <summary>
        /// 边 <paramref name="edgeId"/>（端点 <paramref name="a"/>、<paramref name="b"/>，面的第三个顶点 <paramref name="c"/>）上的交点 <paramref name="newPt"/>
        /// 的顶点下标（上半、下半）；<paramref name="isNewVertex"/> 为它不是面的已有顶点。
        /// </summary>
        public (int Upper, int Lower) NewVertex(CutVertex a, int ia, CutVertex b, int ib, CutVertex c, int ic, CutVertex newPt, int edgeId, out bool isNewVertex);

        /// <summary>新面（<paramref name="upper"/> 为上半的面）。</summary>
        public void NewFace(bool upper, int i, int j, int k);
    }

    /// <summary><c>cut_mesh</c> 的两半（不保留的一半为 null）：同原版 <c>new_vertex</c>、<c>new_face</c>。</summary>
    private readonly struct HalvesSink(CutIts? upper, CutIts? lower, List<int> upperSliceVertices, List<int> lowerSliceVertices) : IFacetSink
    {
        public (int Upper, int Lower) NewVertex(CutVertex a, int ia, CutVertex b, int ib, CutVertex c, int ic, CutVertex newPt, int edgeId, out bool isNewVertex) =>
            MeshCut.NewVertex(upper, lower, upperSliceVertices, lowerSliceVertices, a, ia, b, ib, c, ic, newPt, out isNewVertex);

        public void NewFace(bool upperHalf, int i, int j, int k) => MeshCut.NewFace(upperHalf ? upper : lower, i, j, k);
    }

    /// <summary>
    /// <see cref="Split"/> 的单网格：交点与边的端点在容差内相同时用端点，否则按边号取共享的新顶点（第一次遇到时追加）；不与面的第三个顶点比较——
    /// 第三个顶点在边两侧的面上各不相同，比了两侧可能作出不同的决定。上下两半的面都进同一个网格，记下来源面号。
    /// </summary>
    private readonly struct SingleSink(CutIts its, Dictionary<int, int> byEdge, List<int> parents, List<bool> whole, int parent) : IFacetSink
    {
        public (int Upper, int Lower) NewVertex(CutVertex a, int ia, CutVertex b, int ib, CutVertex c, int ic, CutVertex newPt, int edgeId, out bool isNewVertex)
        {
            if (IsEqual(newPt, a))
            {
                isNewVertex = false;
                return (ia, ia);
            }

            if (IsEqual(newPt, b))
            {
                isNewVertex = false;
                return (ib, ib);
            }

            isNewVertex = true;
            if (edgeId < 0 || !byEdge.TryGetValue(edgeId, out int index))
            {
                index = its.Vertices.Count;
                its.Vertices.Add(newPt);
                if (edgeId >= 0)
                {
                    byEdge.Add(edgeId, index);
                }
            }

            return (index, index);
        }

        public void NewFace(bool upper, int i, int j, int k)
        {
            if (i != j && i != k && j != k)
            {
                its.Indices.Add(new CutFace(i, j, k));
                parents.Add(parent);
                whole.Add(false);
            }
        }
    }

    /// <summary>
    /// 跨过平面的一个面（<c>cut_mesh</c>）：找平面一侧独占的顶点，在两条被切的边上取交点，按交点是否为已有顶点分三种情况出面。
    /// 找不到独占顶点时返回 false（原版 trace 日志 "could not find isolated_vertex" 后 continue）。
    /// </summary>
    private static bool SplitFacet<TSink>(ref TSink sink, CutFace facet, CutVertex[] vs, float z, CutLine line, int[] facetsEdgeIds, int facetIdx)
        where TSink : struct, IFacetSink
    {
        // 找平面一侧独占的顶点。
        int isolatedVertex;
        int isolatedVertexOption = -1;
        if (IsEqual(vs[0].Z, z))
        {
            isolatedVertex = vs[1].Z > z ? 1 : 2;
            isolatedVertexOption = GetThird(isolatedVertex, 0);
        }
        else if (IsEqual(vs[1].Z, z))
        {
            isolatedVertex = vs[2].Z > z ? 2 : 0;
            isolatedVertexOption = GetThird(isolatedVertex, 1);
        }
        else if (IsEqual(vs[2].Z, z))
        {
            isolatedVertex = vs[0].Z > z ? 0 : 1;
            isolatedVertexOption = GetThird(isolatedVertex, 2);
        }
        else
        {
            isolatedVertex = (vs[0].Z > z) == (vs[1].Z > z) ? 2 : (vs[1].Z > z) == (vs[2].Z > z) ? 0 : 1;
        }

        CutVertex v0v1 = default;
        CutVertex v2v0 = default;
        int edgeV0V1 = -1;
        int edgeV2V0 = -1;
        bool CalcIsolatedVertex(int iv)
        {
            int e = facetsEdgeIds[(facetIdx * 3) + iv];
            if (e == line.EdgeAId)
            {
                // 先 unscaled<double> 再转 float，与 triangulate_expolygons_2d 同精度。
                v0v1 = UnscaledTo3D(line.A, z);
                v2v0 = UnscaledTo3D(line.B, z);
                (edgeV0V1, edgeV2V0) = (line.EdgeAId, line.EdgeBId);
                return true;
            }

            if (e == line.EdgeBId)
            {
                v0v1 = UnscaledTo3D(line.B, z);
                v2v0 = UnscaledTo3D(line.A, z);
                (edgeV0V1, edgeV2V0) = (line.EdgeBId, line.EdgeAId);
                return true;
            }

            return false;
        }

        int ivx;
        bool findIsolatedVertex = CalcIsolatedVertex(isolatedVertex);
        if (!findIsolatedVertex && isolatedVertexOption != -1)
        {
            findIsolatedVertex = CalcIsolatedVertex(isolatedVertexOption);
            if (!findIsolatedVertex)
            {
                return false;
            }

            ivx = isolatedVertexOption;
        }
        else
        {
            ivx = isolatedVertex;
        }

        CutVertex v0 = vs[ivx];
        int iv0 = facet[ivx];
        if (++ivx == 3)
        {
            ivx = 0;
        }

        CutVertex v1 = vs[ivx];
        int iv1 = facet[ivx];
        if (++ivx == 3)
        {
            ivx = 0;
        }

        CutVertex v2 = vs[ivx];
        int iv2 = facet[ivx];

        (int iv0v1Upper, int iv0v1Lower) = sink.NewVertex(v1, iv1, v0, iv0, v2, iv2, v0v1, edgeV0V1, out bool isNewVertexV0V1);
        (int iv2v0Upper, int iv2v0Lower) = sink.NewVertex(v2, iv2, v0, iv0, v1, iv1, v2v0, edgeV2V0, out bool isNewVertexV2V0);
        if (isNewVertexV0V1 && isNewVertexV2V0)
        {
            if (v0.Z > z)
            {
                sink.NewFace(true, iv0, iv0v1Upper, iv2v0Upper);
                sink.NewFace(false, iv1, iv2, iv0v1Lower);
                sink.NewFace(false, iv2, iv2v0Lower, iv0v1Lower);
            }
            else
            {
                sink.NewFace(true, iv1, iv2, iv0v1Upper);
                sink.NewFace(true, iv2, iv2v0Upper, iv0v1Upper);
                sink.NewFace(false, iv0, iv0v1Lower, iv2v0Lower);
            }
        }
        else if (isNewVertexV0V1)
        {
            if (v0.Z > z)
            {
                sink.NewFace(true, iv0, iv0v1Upper, iv2);
                sink.NewFace(false, iv1, iv2, iv0v1Lower);
            }
            else
            {
                sink.NewFace(false, iv0, iv0v1Lower, iv2);
                sink.NewFace(true, iv1, iv2, iv0v1Upper);
            }
        }
        else if (isNewVertexV2V0)
        {
            if (v0.Z > z)
            {
                sink.NewFace(true, iv0, iv1, iv2v0Upper);
                sink.NewFace(false, iv1, iv2, iv2v0Lower);
            }
            else
            {
                sink.NewFace(false, iv0, iv1, iv2v0Lower);
                sink.NewFace(true, iv1, iv2, iv2v0Upper);
            }
        }

        return true;
    }

    private static CutIts NewHalf(CutIts mesh)
    {
        var half = new CutIts();
        half.Vertices.AddRange(mesh.Vertices);
        half.Indices.Capacity = mesh.Indices.Count;
        return half;
    }

    private static CutMesh ToCutMesh(CutIts its)
    {
        var v = new float[its.Vertices.Count * 3];
        for (int i = 0; i < its.Vertices.Count; i++)
        {
            v[3 * i] = its.Vertices[i].X;
            v[(3 * i) + 1] = its.Vertices[i].Y;
            v[(3 * i) + 2] = its.Vertices[i].Z;
        }

        var t = new int[its.Indices.Count * 3];
        for (int i = 0; i < its.Indices.Count; i++)
        {
            t[3 * i] = its.Indices[i].I0;
            t[(3 * i) + 1] = its.Indices[i].I1;
            t[(3 * i) + 2] = its.Indices[i].I2;
        }

        return new CutMesh(v, t);
    }

    private static int GetThird(int a, int b)
    {
        for (int i = 0; i < 3; i++)
        {
            if (i != a && i != b)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>to_3d(unscaled&lt;double&gt;(pt).cast&lt;float&gt;(), z)。</summary>
    private static CutVertex UnscaledTo3D(CutPoint p, float z)
        => new((float)((double)p.X * CutLoops.ScalingFactor), (float)((double)p.Y * CutLoops.ScalingFactor), z);

    /// <summary>new_vertex：交点与三角形某顶点在容差内相等则复用，否则两半各追加一个新顶点。</summary>
    private static (int Upper, int Lower) NewVertex(
        CutIts? upper, CutIts? lower, List<int> upperSliceVertices, List<int> lowerSliceVertices,
        CutVertex a, int ia, CutVertex b, int ib, CutVertex c, int ic, CutVertex newPt, out bool isNewVertex)
    {
        int iupper = 0;
        int ilower = 0;
        isNewVertex = false;
        if (IsEqual(newPt, a))
        {
            iupper = ilower = ia;
        }
        else if (IsEqual(newPt, b))
        {
            iupper = ilower = ib;
        }
        else if (IsEqual(newPt, c))
        {
            iupper = ilower = ic;
        }
        else
        {
            isNewVertex = true;
            if (upper != null)
            {
                iupper = upper.Vertices.Count;
                upper.Vertices.Add(newPt);
                upperSliceVertices.Add(iupper);
            }

            if (lower != null)
            {
                ilower = lower.Vertices.Count;
                lower.Vertices.Add(newPt);
                lowerSliceVertices.Add(ilower);
            }
        }

        return (iupper, ilower);
    }

    private static void NewFace(CutIts? its, int i, int j, int k)
    {
        if (its != null && i != j && i != k && j != k)
        {
            its.Indices.Add(new CutFace(i, j, k));
        }
    }

    /// <summary>std::min(a, b) = (b &lt; a) ? b : a。</summary>
    private static float StdMin(float a, float b) => b < a ? b : a;

    /// <summary>std::max(a, b) = (a &lt; b) ? b : a。</summary>
    private static float StdMax(float a, float b) => a < b ? b : a;

    private static bool IsEqual(float lh, float rh) => MathF.Abs(lh - rh) <= Epson;

    private static bool IsEqualForSort(float lh, float rh) => MathF.Abs(lh - rh) <= 1e-8;

    private static bool IsEqual(CutVertex lh, CutVertex rh) => IsEqual(lh.X, rh.X) && IsEqual(lh.Y, rh.Y) && IsEqual(lh.Z, rh.Z);

    /// <summary>slice_facet_for_cut_mesh〔Lix TriangleMeshSlicer.cpp〕。vertices 的 xy 已缩放。</summary>
    private static FacetSliceType SliceFacetForCutMesh(
        float sliceZ, CutVertex[] vertices, CutFace indices, int[] faceEdgeIds, int facetIdx, int idxVertexLowest, bool horizontal, ref CutLine lineOut)
    {
        var points = new (long X, long Y, int PointId, int EdgeId)[3];
        for (int p = 0; p < 3; p++)
        {
            points[p] = (0, 0, -1, -1);
        }

        int numPoints = 0;
        int pointOnLayer = -1;

        for (int j = 0; j < 3; ++j)
        {
            if (numPoints == 3)
            {
                // 原版 assert(num_points < 3)，越界写 points[3] 为未定义行为；这里停止并按 NoSlice 返回。
                break;
            }

            int k = (idxVertexLowest + j) % 3;
            int l = (k + 1) % 3;
            int edgeId = faceEdgeIds[(facetIdx * 3) + k];
            int aId = indices[k];
            CutVertex a = vertices[k];
            int bId = indices[l];
            CutVertex b = vertices[l];
            CutVertex c = vertices[(k + 2) % 3];

            if (IsEqual(a.Z, sliceZ) && IsEqual(b.Z, sliceZ))
            {
                CutVertex vv0 = vertices[0];
                CutVertex vv1 = vertices[1];
                CutVertex vv2 = vertices[2];
                FacetSliceType result;
                if (horizontal)
                {
                    lineOut.EdgeType = FacetEdgeType.Horizontal;
                    result = FacetSliceType.Cutting;
                    // float 运算，结果转 double。
                    double normal = ((vv1.X - vv0.X) * (vv2.Y - vv1.Y)) - ((vv1.Y - vv0.Y) * (vv2.X - vv1.X));
                    if (normal < 0)
                    {
                        (a, b) = (b, a);
                        (aId, bId) = (bId, aId);
                    }
                }
                else
                {
                    bool thirdBelow = c.Z < sliceZ;
                    result = thirdBelow ? FacetSliceType.Slicing : FacetSliceType.Cutting;
                    if (thirdBelow)
                    {
                        lineOut.EdgeType = FacetEdgeType.Top;
                        (a, b) = (b, a);
                        (aId, bId) = (bId, aId);
                    }
                    else
                    {
                        lineOut.EdgeType = FacetEdgeType.Bottom;
                    }
                }

                // float → coord_t 截断。
                lineOut.A = new CutPoint((long)a.X, (long)a.Y);
                lineOut.B = new CutPoint((long)b.X, (long)b.Y);
                lineOut.AId = aId;
                lineOut.BId = bId;
                return result;
            }

            if (IsEqual(a.Z, sliceZ))
            {
                if (pointOnLayer == -1 || points[pointOnLayer].PointId != aId)
                {
                    pointOnLayer = numPoints;
                    ref var point = ref points[numPoints++];
                    point.X = (long)a.X;
                    point.Y = (long)a.Y;
                    point.PointId = aId;
                }
            }
            else if (IsEqual(b.Z, sliceZ))
            {
                if (pointOnLayer == -1 || points[pointOnLayer].PointId != bId)
                {
                    pointOnLayer = numPoints;
                    ref var point = ref points[numPoints++];
                    point.X = (long)b.X;
                    point.Y = (long)b.Y;
                    point.PointId = bId;
                }
            }
            else if ((a.Z < sliceZ && b.Z > sliceZ) || (b.Z < sliceZ && a.Z > sliceZ))
            {
                if (aId > bId)
                {
                    (aId, bId) = (bId, aId);
                    (a, b) = (b, a);
                }

                ref var point = ref points[numPoints];
                double t = ((double)sliceZ - (double)b.Z) / ((double)a.Z - (double)b.Z);
                if (t <= 0.0)
                {
                    if (pointOnLayer == -1 || points[pointOnLayer].PointId != aId)
                    {
                        point.X = (long)a.X;
                        point.Y = (long)a.Y;
                        pointOnLayer = numPoints++;
                        point.PointId = aId;
                    }
                }
                else if (t >= 1.0)
                {
                    if (pointOnLayer == -1 || points[pointOnLayer].PointId != bId)
                    {
                        point.X = (long)b.X;
                        point.Y = (long)b.Y;
                        pointOnLayer = numPoints++;
                        point.PointId = bId;
                    }
                }
                else
                {
                    point.X = (long)Math.Floor((double)b.X + (((double)a.X - (double)b.X) * t) + 0.5);
                    point.Y = (long)Math.Floor((double)b.Y + (((double)a.Y - (double)b.Y) * t) + 0.5);
                    point.EdgeId = edgeId;
                    ++numPoints;
                }
            }
        }

        if (numPoints == 2)
        {
            lineOut.EdgeType = FacetEdgeType.General;
            lineOut.A = new CutPoint(points[1].X, points[1].Y);
            lineOut.B = new CutPoint(points[0].X, points[0].Y);
            lineOut.AId = points[1].PointId;
            lineOut.BId = points[0].PointId;
            lineOut.EdgeAId = points[1].EdgeId;
            lineOut.EdgeBId = points[0].EdgeId;
            return FacetSliceType.Slicing;
        }

        return FacetSliceType.NoSlice;
    }

    private static void TriangulateSlice(
        CutIts its, CutLine[] lines, List<int> sliceVertices, int numOriginalVertices, float z, bool triangulate, bool normalsDown,
        SortedDictionary<int, CutVertex> sectionVerticesMap)
    {
        // sort_remove_duplicates
        StableSort.Sort(CollectionsMarshal.AsSpan(sliceVertices), Comparer<int>.Default);
        int uniq = 0;
        for (int i = 0; i < sliceVertices.Count; i++)
        {
            if (uniq == 0 || sliceVertices[uniq - 1] != sliceVertices[i])
            {
                sliceVertices[uniq++] = sliceVertices[i];
            }
        }

        sliceVertices.RemoveRange(uniq, sliceVertices.Count - uniq);

        // 1) 切面顶点 位置 → 下标 表。
        var map = new List<(float X, float Y, int Index)>(sliceVertices.Count);
        foreach (int i in sliceVertices)
        {
            map.Add((its.Vertices[i].X, its.Vertices[i].Y, i));
        }

        static bool Less((float X, float Y, int Index) l, (float X, float Y, int Index) r)
            => l.X < r.X || (IsEqualForSort(l.X, r.X) && (l.Y < r.Y || (IsEqualForSort(l.Y, r.Y) && l.Index < r.Index)));

        StableSort.Sort(CollectionsMarshal.AsSpan(map), Comparer<(float X, float Y, int Index)>.Create((l, r) => Less(l, r) ? -1 : (Less(r, l) ? 1 : 0)));

        // 2) 合并切面上的重复点到最小下标，删去因此退化的面。
        {
            var mapDuplicateVertex = new int[its.Vertices.Count - numOriginalVertices];
            Array.Fill(mapDuplicateVertex, -1);
            int i = 0;
            int k = 0;
            while (i < map.Count)
            {
                map[k++] = map[i];
                (float ix, float iy, int iidx) = map[i];
                if (iidx >= numOriginalVertices)
                {
                    mapDuplicateVertex[iidx - numOriginalVertices] = iidx;
                }

                int j = i;
                for (++j; j < map.Count && IsEqual(ix, map[j].X) && IsEqual(iy, map[j].Y); ++j)
                {
                    int jidx = map[j].Index;
                    if (jidx >= numOriginalVertices)
                    {
                        mapDuplicateVertex[jidx - numOriginalVertices] = iidx;
                    }
                }

                i = j;
            }

            map.RemoveRange(k, map.Count - k);
            for (i = 0; i < its.Indices.Count;)
            {
                CutFace f = its.Indices[i];
                for (k = 0; k < 3; ++k)
                {
                    if (f[k] >= numOriginalVertices)
                    {
                        f[k] = mapDuplicateVertex[f[k] - numOriginalVertices];
                    }
                }

                if (f.I0 == f.I1 || f.I0 == f.I2 || f.I1 == f.I2)
                {
                    its.Indices[i] = its.Indices[^1];
                    its.Indices.RemoveAt(its.Indices.Count - 1);
                }
                else
                {
                    its.Indices[i] = f;
                    ++i;
                }
            }
        }

        if (triangulate)
        {
            int idxVertexNewFirst = its.Vertices.Count;
            List<double> triangles = CapTessellator.Triangulate(CutLoops.MakeExPolygonsSimple(lines), z, normalsDown);
            for (int i = 0; i < triangles.Count;)
            {
                var facet = default(CutFace);
                for (int j = 0; j < 3; ++j)
                {
                    var v = new CutVertex((float)triangles[i], (float)triangles[i + 1], (float)triangles[i + 2]);
                    i += 3;
                    int it = LowerBound(map, v);
                    int backIt = it;
                    int idx = -1;
                    bool exist = false;
                    foreach (KeyValuePair<int, CutVertex> kv in sectionVerticesMap)
                    {
                        if (IsEqual(v, kv.Value))
                        {
                            idx = kv.Key;
                            exist = true;
                            break;
                        }
                    }

                    if (!exist)
                    {
                        for (; it < map.Count; it++)
                        {
                            if (IsEqual(map[it].X, v.X) && IsEqual(map[it].Y, v.Y))
                            {
                                idx = map[it].Index;
                                exist = true;
                                break;
                            }
                        }
                    }

                    if (!exist)
                    {
                        // 原版自 back_it 向前找到 begin（不含 begin）。back_it == end() 时原版解引用 end()（未定义行为），这里跳过该位置。
                        for (it = backIt; it != 0; it--)
                        {
                            if (it == map.Count)
                            {
                                continue;
                            }

                            if (IsEqual(map[it].X, v.X) && IsEqual(map[it].Y, v.Y))
                            {
                                idx = map[it].Index;
                                exist = true;
                                break;
                            }
                        }
                    }

                    if (!exist)
                    {
                        for (int kk = idxVertexNewFirst; kk < its.Vertices.Count; ++kk)
                        {
                            if (its.Vertices[kk] == v)
                            {
                                idx = kk;
                                break;
                            }
                        }

                        if (idx == -1)
                        {
                            idx = its.Vertices.Count;
                            its.Vertices.Add(v);
                        }
                    }

                    facet[j] = idx;
                }

                if (facet.I0 != facet.I1 && facet.I0 != facet.I2 && facet.I1 != facet.I2)
                {
                    its.Indices.Add(facet);
                }
            }
        }

        CompactifyVertices(its);
    }

    private static int LowerBound(List<(float X, float Y, int Index)> map, CutVertex v)
    {
        int first = 0;
        int count = map.Count;
        while (count > 0)
        {
            int step = count / 2;
            int it = first + step;
            (float lx, float ly, _) = map[it];
            if (lx < v.X || (IsEqualForSort(lx, v.X) && ly < v.Y))
            {
                first = ++it;
                count -= step + 1;
            }
            else
            {
                count = step;
            }
        }

        return first;
    }

    private static void CompactifyVertices(CutIts its)
    {
        var vertexMap = new int[its.Vertices.Count];
        foreach (CutFace face in its.Indices)
        {
            vertexMap[face.I0] = 1;
            vertexMap[face.I1] = 1;
            vertexMap[face.I2] = 1;
        }

        int last = 0;
        for (int i = 0; i < vertexMap.Length; ++i)
        {
            if (vertexMap[i] != 0)
            {
                if (last < i)
                {
                    its.Vertices[last] = its.Vertices[i];
                }

                vertexMap[i] = last++;
            }
        }

        int removed = its.Vertices.Count - last;
        if (removed != 0)
        {
            its.Vertices.RemoveRange(last, removed);
            for (int f = 0; f < its.Indices.Count; f++)
            {
                CutFace face = its.Indices[f];
                its.Indices[f] = new CutFace(vertexMap[face.I0], vertexMap[face.I1], vertexMap[face.I2]);
            }
        }
    }

    /// <summary>its_face_edge_ids〔Lix TriangleMesh.cpp〕：每面三条边的公共边号（无邻面为 −1），平铺。</summary>
    private static int[] FaceEdgeIds(CutIts its)
    {
        int faces = its.Indices.Count;
        var outIds = new int[faces * 3];
        Array.Fill(outIds, -1);

        // create_edge_map：(vertex_low, vertex_high, face, face_edge)，face_edge 1 基、反向为负；按 (low, high) 排序。
        var edges = new (int Low, int High, int Face, int FaceEdge)[faces * 3];
        for (int f = 0; f < faces; f++)
        {
            for (int i = 0; i < 3; i++)
            {
                int lo = its.Indices[f][i];
                int hi = its.Indices[f][(i + 1) % 3];
                int fe = i + 1;
                if (lo > hi)
                {
                    (lo, hi) = (hi, lo);
                    fe = -fe;
                }

                edges[(f * 3) + i] = (lo, hi, f, fe);
            }
        }

        StableSort.Sort<(int Low, int High, int Face, int FaceEdge)>(edges, Comparer<(int Low, int High, int Face, int FaceEdge)>.Create(
            (l, r) => l.Low != r.Low ? l.Low.CompareTo(r.Low) : l.High.CompareTo(r.High)));

        int numEdges = 0;
        for (int i = 0; i < edges.Length; ++i)
        {
            ref var edgeI = ref edges[i];
            if (edgeI.Face == -1)
            {
                continue;
            }

            int j;
            bool found = false;
            for (j = i + 1; j < edges.Length && edgeI.Low == edges[j].Low && edgeI.High == edges[j].High; ++j)
            {
                if (edgeI.FaceEdge * edges[j].FaceEdge < 0 && edges[j].Face != -1)
                {
                    found = true;
                    break;
                }
            }

            if (!found)
            {
                for (j = i + 1; j < edges.Length && edgeI.Low == edges[j].Low && edgeI.High == edges[j].High; ++j)
                {
                    if (edges[j].Face != -1)
                    {
                        found = true;
                        break;
                    }
                }
            }

            outIds[(edgeI.Face * 3) + Math.Abs(edgeI.FaceEdge) - 1] = numEdges;
            if (found)
            {
                ref var edgeJ = ref edges[j];
                outIds[(edgeJ.Face * 3) + Math.Abs(edgeJ.FaceEdge) - 1] = numEdges;
                edgeJ.Face = -1;
            }

            ++numEdges;
        }

        return outIds;
    }
}
