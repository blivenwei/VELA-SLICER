using System;
using System.Collections.Generic;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Mesh;

namespace SlicerNet.Core.Paint;

/// <summary>网格更换后把涂色按空间位置重映射到新网格〔照 Lix TriangleSelector.cpp〕。</summary>
internal sealed partial class TriangleSelector
{
    // 照 Lix TriangleCursor::tolerance。
    private const float RemapTolerance = 0.01f;

    /// <summary>
    /// 把源网格上的涂色 <paramref name="sourcePainting"/> 重映射到目标网格。
    /// <paramref name="targetTransform"/> 把目标网格变换到源网格坐标；给出 <paramref name="existingPainting"/> 时结果为它与重映射涂色的合并。
    /// 原版以 AABB 树找包围盒相交的目标面；这里用自建包围盒树取出全部相交面后按面号升序处理（同一涂色三角形内的面序原版为树序）。
    /// </summary>
    internal static TriangleSplittingData RemapPainting(
        float[] sourceVertices,
        int[] sourceIndices,
        TriangleSplittingData sourcePainting,
        float[] targetVertices,
        int[] targetIndices,
        Affine34 targetTransform,
        TriangleSplittingData? existingPainting)
    {
        ArgumentNullException.ThrowIfNull(sourceVertices);
        ArgumentNullException.ThrowIfNull(sourceIndices);
        ArgumentNullException.ThrowIfNull(sourcePainting);
        ArgumentNullException.ThrowIfNull(targetVertices);
        ArgumentNullException.ThrowIfNull(targetIndices);

        var result = new TriangleSplittingData();
        if (sourcePainting.Bitstream.Count == 0)
        {
            return result;
        }

        // 1. 载入源涂色。
        var sourceSelector = new TriangleSelector(sourceVertices, sourceIndices);
        sourceSelector.Deserialize(sourcePainting, false);

        // 2. 取出有效、未细分、非 None 的叶三角形。
        var paintedTriangles = new List<Triangle>(sourceSelector._triangleCount);
        for (int i = 0; i < sourceSelector._triangleCount; i++)
        {
            ref readonly Triangle tr = ref sourceSelector._triangles[i];
            if (tr.Valid && !tr.IsSplit && tr.State != EnforcerBlockerType.None)
            {
                paintedTriangles.Add(tr);
            }
        }

        if (paintedTriangles.Count == 0)
        {
            return result;
        }

        // 3. 目标网格变换（its_transform：double 运算后转 float，不翻转面）并建包围盒树。
        float[] targetMesh = TransformVertices(targetVertices, targetTransform);
        var targetTree = new FaceBoxTree(targetMesh, targetIndices);

        // 4. 对每个涂色三角形，找包围盒相交的目标面，以 TriangleCursor 涂上。
        var targetSelector = new TriangleSelector(targetMesh, targetIndices);
        if (existingPainting is not null)
        {
            // 先恢复已有涂色。
            targetSelector.Deserialize(existingPainting, false);
        }

        int targetFaces = targetIndices.Length / 3;
        var hits = new List<int>();
        foreach (Triangle tri in paintedTriangles)
        {
            Vec3f pv0 = sourceSelector._vertices[tri.V0].V;
            Vec3f pv1 = sourceSelector._vertices[tri.V1].V;
            Vec3f pv2 = sourceSelector._vertices[tri.V2].V;

            // 包围盒：AlignedBox3f::extend（cwiseMin / cwiseMax）后两侧各扩 tolerance。
            Vec3f bmin = pv0, bmax = pv0;
            ExtendBox(ref bmin, ref bmax, pv1);
            ExtendBox(ref bmin, ref bmax, pv2);
            bmin = new Vec3f(bmin.X - RemapTolerance, bmin.Y - RemapTolerance, bmin.Z - RemapTolerance);
            bmax = new Vec3f(bmax.X + RemapTolerance, bmax.Y + RemapTolerance, bmax.Z + RemapTolerance);

            hits.Clear();
            targetTree.Intersecting(bmin, bmax, hits);
            StableSort.Sort(hits);

            foreach (int faceIdx in hits)
            {
                if (faceIdx >= targetFaces)
                {
                    continue;
                }

                Vec3f normA = sourceSelector._faceNormals[tri.SourceTriangle];
                Vec3f normB = targetSelector._faceNormals[faceIdx];

                Vec3f ta = MeshPoint(targetMesh, targetIndices[faceIdx * 3]);
                Vec3f tb = MeshPoint(targetMesh, targetIndices[(faceIdx * 3) + 1]);
                Vec3f tc = MeshPoint(targetMesh, targetIndices[(faceIdx * 3) + 2]);

                if (TriangleCursor.CheckNormal(normB, -normA) && CheckOverlap(pv0, pv1, pv2, ta, tb, tc))
                {
                    targetSelector.SelectPatch(faceIdx, TriangleCursor.BuildCursor(sourceSelector, in tri), tri.State, Affine34.Identity, true, 0f, true);
                }
            }
        }

        return targetSelector.Serialize();
    }

    // its_transform(its, Transform3d)：v = (t·v.cast<double>()).cast<float>()；t·p = 平移 + 线性·p（每行树形归约）。
    private static float[] TransformVertices(float[] v, Affine34 t)
    {
        var o = new float[v.Length];
        for (int i = 0; i + 2 < v.Length; i += 3)
        {
            double x = v[i], y = v[i + 1], z = v[i + 2];
            o[i] = (float)(t.A03 + ((t.A00 * x) + ((t.A01 * y) + (t.A02 * z))));
            o[i + 1] = (float)(t.A13 + ((t.A10 * x) + ((t.A11 * y) + (t.A12 * z))));
            o[i + 2] = (float)(t.A23 + ((t.A20 * x) + ((t.A21 * y) + (t.A22 * z))));
        }

        return o;
    }

    private static Vec3f MeshPoint(float[] v, int i) => new(v[i * 3], v[(i * 3) + 1], v[(i * 3) + 2]);

    // std::min / std::max 语义：(b &lt; a) ? b : a、(a &lt; b) ? b : a。
    private static float StdMin(float a, float b) => b < a ? b : a;

    private static float StdMax(float a, float b) => a < b ? b : a;

    private static void ExtendBox(ref Vec3f bmin, ref Vec3f bmax, Vec3f p)
    {
        bmin = new Vec3f(StdMin(bmin.X, p.X), StdMin(bmin.Y, p.Y), StdMin(bmin.Z, p.Z));
        bmax = new Vec3f(StdMax(bmax.X, p.X), StdMax(bmax.Y, p.Y), StdMax(bmax.Z, p.Z));
    }

    // check_overlap lambda：互相点在三角形内，或主轴投影下边边相交。
    private static bool CheckOverlap(Vec3f pa, Vec3f pb, Vec3f pc, Vec3f ta, Vec3f tb, Vec3f tc)
    {
        if (IsPointInsideTriangle(ta, pa, pb, pc))
        {
            return true;
        }

        if (IsPointInsideTriangle(tb, pa, pb, pc))
        {
            return true;
        }

        if (IsPointInsideTriangle(tc, pa, pb, pc))
        {
            return true;
        }

        if (IsPointInsideTriangle(pa, ta, tb, tc))
        {
            return true;
        }

        if (IsPointInsideTriangle(pb, ta, tb, tc))
        {
            return true;
        }

        if (IsPointInsideTriangle(pc, ta, tb, tc))
        {
            return true;
        }

        Vec3f n1 = (pb - pa).Cross(pc - pa);
        Vec3f n2 = (tb - ta).Cross(tc - ta);
        var nAbs = new Vec3f(MathF.Abs(n1.X) + MathF.Abs(n2.X), MathF.Abs(n1.Y) + MathF.Abs(n2.Y), MathF.Abs(n1.Z) + MathF.Abs(n2.Z));
        int axis = (nAbs.X >= nAbs.Y && nAbs.X >= nAbs.Z) ? 0
                 : (nAbs.Y >= nAbs.Z) ? 1 : 2;
        int u = (axis + 1) % 3;
        int v = (axis + 2) % 3;

        return SegmentsIntersectProj(pa, pb, ta, tb, u, v)
            || SegmentsIntersectProj(pa, pb, tb, tc, u, v)
            || SegmentsIntersectProj(pa, pb, tc, ta, u, v)
            || SegmentsIntersectProj(pb, pc, ta, tb, u, v)
            || SegmentsIntersectProj(pb, pc, tb, tc, u, v)
            || SegmentsIntersectProj(pb, pc, tc, ta, u, v)
            || SegmentsIntersectProj(pc, pa, ta, tb, u, v)
            || SegmentsIntersectProj(pc, pa, tb, tc, u, v)
            || SegmentsIntersectProj(pc, pa, tc, ta, u, v);
    }

    // segments_intersect_proj：投影到 (uAxis, vAxis) 平面的两线段是否相交（含端点）。
    private static bool SegmentsIntersectProj(Vec3f p1, Vec3f p2, Vec3f p3, Vec3f p4, int uAxis, int vAxis)
    {
        static float Cross2d(float ax, float ay, float bx, float by) => (ax * by) - (ay * bx);

        float u1 = p1[uAxis], v1 = p1[vAxis];
        float u2 = p2[uAxis], v2 = p2[vAxis];
        float u3 = p3[uAxis], v3 = p3[vAxis];
        float u4 = p4[uAxis], v4 = p4[vAxis];
        float ru = u2 - u1, rv = v2 - v1;
        float su = u4 - u3, sv = v4 - v3;
        float denom = Cross2d(ru, rv, su, sv);
        if (MathF.Abs(denom) < 1e-10f)
        {
            return false;
        }

        float dpu = u3 - u1, dpv = v3 - v1;
        float t1 = Cross2d(dpu, dpv, su, sv) / denom;
        float t2 = Cross2d(dpu, dpv, ru, rv) / denom;
        return 0f <= t1 && t1 <= 1.0f && 0f <= t2 && t2 <= 1f;
    }

    /// <summary>预先算好分母的重心坐标。</summary>
    private readonly struct Barycentric
    {
        private readonly Vec3f _a;
        private readonly Vec3f _x1;
        private readonly Vec3f _x2;

        internal Barycentric(Vec3f a, Vec3f b, Vec3f c)
        {
            _a = a;
            Vec3f v0 = b - a;
            Vec3f v1 = c - a;
            float d00 = v0.Dot(v0);
            float d01 = v0.Dot(v1);
            float d11 = v1.Dot(v1);
            float invDenom = 1.0f / ((d00 * d11) - (d01 * d01));

            _x1 = ((d11 * v0) - (d01 * v1)) * invDenom;
            _x2 = ((d00 * v1) - (d01 * v0)) * invDenom;
        }

        /// <summary>(u, v, w)。</summary>
        internal Vec3f Calc(Vec3f p)
        {
            Vec3f v2 = p - _a;
            float v = v2.Dot(_x1);
            float w = v2.Dot(_x2);
            float u = 1f - v - w;
            return new Vec3f(u, v, w);
        }

        /// <summary>三个分量都在 [0, 1]。</summary>
        internal bool IsPointInsideTriangle(Vec3f p)
        {
            Vec3f c = Calc(p);
            return InUnit(c.X) && InUnit(c.Y) && InUnit(c.Z);
        }
    }

    /// <summary>以源涂色三角形为“光标”：三角形所在平面 ±tolerance 内、投影落在三角形里的部分算在内。</summary>
    internal sealed class TriangleCursor : SinglePointCursor
    {
        /// <summary>离平面容差。</summary>
        internal const float Tolerance = RemapTolerance;

        // cos(deg2rad(5.0))，double。
        private static readonly double FacetAngleLimit = Math.Cos(Math.PI * 5.0 / 180.0);

        private readonly Barycentric _barycentric;

        private TriangleCursor(Vec3f center, Vec3f source, float radiusWorld, Affine34 trafo, ClippingPlane clippingPlane, Vec3f v0, Vec3f v1, Vec3f v2)
            : base(center, source, radiusWorld, trafo, clippingPlane)
        {
            _barycentric = new Barycentric(v0, v1, v2);
        }

        /// <summary>由源选择器中的叶三角形建光标：中心为形心、源点沿面法向、半径为形心到三边距离最小值（至少 0.1）。</summary>
        internal static TriangleCursor BuildCursor(TriangleSelector sourceSelector, in Triangle tri)
        {
            ArgumentNullException.ThrowIfNull(sourceSelector);
            Vec3f pv0 = sourceSelector._vertices[tri.V0].V;
            Vec3f pv1 = sourceSelector._vertices[tri.V1].V;
            Vec3f pv2 = sourceSelector._vertices[tri.V2].V;

            Vec3f center = (pv0 + pv1 + pv2) / 3f;
            Vec3f norm = sourceSelector._faceNormals[tri.SourceTriangle];

            float radius = StdMax(StdMin(StdMin(PointToLineDist(center, pv0, pv1), PointToLineDist(center, pv0, pv2)), PointToLineDist(center, pv1, pv2)), 0.1f);

            return new TriangleCursor(center, center + norm, radius, Affine34.Identity, ClippingPlane.Inactive, pv0, pv1, pv2);
        }

        /// <inheritdoc/>
        internal override bool IsMeshPointInside(Vec3f point) => _barycentric.IsPointInsideTriangle(point);

        /// <inheritdoc/>
        internal override bool IsEdgeInsideCursor(in Triangle tr, Vertex[] vertices)
        {
            Span<Vec3f> ptsProj = stackalloc Vec3f[3];
            Span<float> ptsDist = stackalloc float[3];
            for (int i = 0; i < 3; ++i)
            {
                Vec3f p = vertices[tr.Vert(i)].V;
                if (!UniformScaling)
                {
                    p = Trafo.Apply(p);
                }

                Vec3f diff = p - Center;
                ptsDist[i] = diff.Dot(Dir);
                ptsProj[i] = p - (ptsDist[i] * Dir);
            }

            for (int side = 0; side < 3; ++side)
            {
                int idxA = side;
                int idxB = side < 2 ? side + 1 : 0;

                // 两端在同侧且都超出容差则跳过。
                float distA = ptsDist[idxA];
                float distB = ptsDist[idxB];
                if ((distA > Tolerance && distB > Tolerance) || (distA < -Tolerance && distB < -Tolerance))
                {
                    continue;
                }

                // 截出离平面在容差内的投影线段。
                Vec3f ptA = ptsProj[idxA];
                Vec3f ptB = ptsProj[idxB];
                if (MathF.Abs(distA) > Tolerance)
                {
                    ptA = ((Tolerance - distB) / (distA - distB) * (ptsProj[idxA] - ptsProj[idxB])) + ptsProj[idxB];
                }

                if (MathF.Abs(distB) > Tolerance)
                {
                    ptB = ((Tolerance - distA) / (distB - distA) * (ptsProj[idxB] - ptsProj[idxA])) + ptsProj[idxA];
                }

                // 任一端点在三角形内。
                if (_barycentric.IsPointInsideTriangle(ptA) || _barycentric.IsPointInsideTriangle(ptB))
                {
                    return true;
                }

                // 否则在重心坐标 (u, v) 平面上看线段是否与三角形边相交。
                Vec3f uvwA = _barycentric.Calc(ptA);
                Vec3f uvwB = _barycentric.Calc(ptB);
                var uvw0 = new Vec3f(1f, 0f, 0f);
                var uvw1 = new Vec3f(0f, 1f, 0f);
                var uvw2 = new Vec3f(0f, 0f, 1f);

                if (SegmentsIntersectProj(uvwA, uvwB, uvw0, uvw1, 0, 1)
                    || SegmentsIntersectProj(uvwA, uvwB, uvw0, uvw2, 0, 1)
                    || SegmentsIntersectProj(uvwA, uvwB, uvw1, uvw2, 0, 1))
                {
                    return true;
                }
            }

            return false;
        }

        /// <inheritdoc/>
        internal override bool IsFacetVisible(int facetIdx, Vec3f[] faceNormals)
        {
            ArgumentNullException.ThrowIfNull(faceNormals);
            return CheckNormal(faceNormals[facetIdx], Dir);
        }

        /// <summary>clamp(−n·dir, 0, 1) ≥ cos 5°（float 与 double 比较）。</summary>
        internal static bool CheckNormal(Vec3f facetNorm, Vec3f cameraDir)
        {
            float a = -(facetNorm.Dot(cameraDir));
            float c = a < 0f ? 0f : (1f < a ? 1f : a);
            return c >= FacetAngleLimit;
        }

        // Eigen ParametrizedLine::Through(a, b).distance(p)：方向单位化，|diff − (d·diff)·d|。
        private static float PointToLineDist(Vec3f p, Vec3f a, Vec3f b)
        {
            Vec3f d = (b - a).Normalized();
            Vec3f diff = p - a;
            return MathF.Sqrt((diff - (d.Dot(diff) * d)).SquaredNorm());
        }
    }

    /// <summary>目标网格各面包围盒的二叉树（代替 AABBTreeIndirect）：返回的面集合与逐面测试包围盒相交（含边界）相同。</summary>
    internal sealed class FaceBoxTree
    {
        private const int LeafSize = 4;

        // 每面 6 个 float：min xyz、max xyz（float 顶点，eps = 0）。
        private readonly float[] _faceBox;
        private readonly int[] _order;
        private readonly List<Node> _nodes = [];

        internal FaceBoxTree(float[] vertices, int[] indices)
        {
            int faces = indices.Length / 3;
            _faceBox = new float[faces * 6];
            _order = new int[faces];
            for (int f = 0; f < faces; f++)
            {
                Vec3f v1 = MeshPoint(vertices, indices[f * 3]);
                Vec3f v2 = MeshPoint(vertices, indices[(f * 3) + 1]);
                Vec3f v3 = MeshPoint(vertices, indices[(f * 3) + 2]);
                Vec3f bmin = v1, bmax = v1;
                ExtendBox(ref bmin, ref bmax, v2);
                ExtendBox(ref bmin, ref bmax, v3);
                int o = f * 6;
                _faceBox[o] = bmin.X;
                _faceBox[o + 1] = bmin.Y;
                _faceBox[o + 2] = bmin.Z;
                _faceBox[o + 3] = bmax.X;
                _faceBox[o + 4] = bmax.Y;
                _faceBox[o + 5] = bmax.Z;
                _order[f] = f;
            }

            if (faces > 0)
            {
                Build(0, faces);
            }
        }

        /// <summary>把包围盒与 [qmin, qmax] 相交的面号追加到 <paramref name="output"/>（顺序未定）。</summary>
        internal void Intersecting(Vec3f qmin, Vec3f qmax, List<int> output, Stack<int>? reusable = null)
        {
            if (_nodes.Count == 0)
            {
                return;
            }

            Stack<int> stack = reusable ?? new Stack<int>();
            stack.Clear();
            stack.Push(0);
            while (stack.Count > 0)
            {
                Node n = _nodes[stack.Pop()];
                if (!Overlaps(n.Min, n.Max, qmin, qmax))
                {
                    continue;
                }

                if (n.Count > 0)
                {
                    for (int k = n.Start; k < n.Start + n.Count; k++)
                    {
                        int f = _order[k];
                        int o = f * 6;
                        var fmin = new Vec3f(_faceBox[o], _faceBox[o + 1], _faceBox[o + 2]);
                        var fmax = new Vec3f(_faceBox[o + 3], _faceBox[o + 4], _faceBox[o + 5]);
                        if (Overlaps(fmin, fmax, qmin, qmax))
                        {
                            output.Add(f);
                        }
                    }
                }
                else
                {
                    stack.Push(n.Right);
                    stack.Push(n.Start);
                }
            }
        }

        // AlignedBox::intersects：(min.cwiseMax(b.min) &lt;= max.cwiseMin(b.max)).all()。
        private static bool Overlaps(Vec3f amin, Vec3f amax, Vec3f bmin, Vec3f bmax) =>
            StdMax(amin.X, bmin.X) <= StdMin(amax.X, bmax.X)
            && StdMax(amin.Y, bmin.Y) <= StdMin(amax.Y, bmax.Y)
            && StdMax(amin.Z, bmin.Z) <= StdMin(amax.Z, bmax.Z);

        // 建 [start, end) 的子树，返回节点号。内部节点的左子为“节点号 + 1”（存在 Start 中），右子存 Right。
        private int Build(int start, int end)
        {
            int self = _nodes.Count;
            _nodes.Add(default);

            Vec3f bmin = Box(_order[start], 0), bmax = Box(_order[start], 3);
            Vec3f cmin = Centroid(_order[start]), cmax = cmin;
            for (int k = start + 1; k < end; k++)
            {
                int f = _order[k];
                ExtendBox(ref bmin, ref bmax, Box(f, 0));
                ExtendBox(ref bmin, ref bmax, Box(f, 3));
                ExtendBox(ref cmin, ref cmax, Centroid(f));
            }

            if (end - start <= LeafSize)
            {
                _nodes[self] = new Node(bmin, bmax, start, end - start, -1);
                return self;
            }

            Vec3f ext = cmax - cmin;
            int axis = (ext.X >= ext.Y && ext.X >= ext.Z) ? 0 : (ext.Y >= ext.Z ? 1 : 2);
            StableSort.Sort(_order.AsSpan(start, end - start), new CentroidComparer(_faceBox, axis));

            int mid = start + ((end - start) / 2);
            int left = Build(start, mid);
            int right = Build(mid, end);
            _nodes[self] = new Node(bmin, bmax, left, 0, right);
            return self;
        }

        private Vec3f Box(int f, int off) => new(_faceBox[(f * 6) + off], _faceBox[(f * 6) + off + 1], _faceBox[(f * 6) + off + 2]);

        private Vec3f Centroid(int f) => 0.5f * (Box(f, 0) + Box(f, 3));

        private readonly record struct Node(Vec3f Min, Vec3f Max, int Start, int Count, int Right);

        private sealed class CentroidComparer(float[] faceBox, int axis) : IComparer<int>
        {
            public int Compare(int x, int y)
            {
                float cx = faceBox[(x * 6) + axis] + faceBox[(x * 6) + axis + 3];
                float cy = faceBox[(y * 6) + axis] + faceBox[(y * 6) + axis + 3];
                int c = cx.CompareTo(cy);
                return c != 0 ? c : x.CompareTo(y);
            }
        }
    }
}
