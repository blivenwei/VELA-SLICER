using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Vela.Application;

/// <summary>
/// Quadric edge collapse for the simplify tool's preview: a copy of the engine's translation of libslic3r
/// <c>its_quadric_edge_collapse</c> with what the engine leaves out put back: the maximal error (the detail levels), the
/// progress (10 % for the set-up, then by the triangles removed) and the cancellation (every 16 collapses). The collapses
/// themselves are the engine's. Known difference: Bambu Studio also refuses collapses that break the link condition; Lix and the engine do not.
/// 二次误差边折叠网格简化，逐函数翻译自 Lix libslic3r <c>its_quadric_edge_collapse</c>。
/// </summary>
/// <remarks>
/// 数值类型逐处与原版一致：顶点 float，二次型、法向计算、误差 double，队列误差值 float，三角形法向 float。
/// Eigen 5.0.1 归约顺序（参照 Windows x64 MSVC 构建：SSE2、无 FMA）：
/// Vec3d 的 dot / squaredNorm 以 Packet2d 向量化为 (x + y) + z；Vec3f 的 dot 为 (x + y) + z，
/// Vec3f 的 squaredNorm（Packet4f 宽于 3，走非向量展开器的二分）为 x + (y + z)。
/// .NET JIT 不自动生成 FMA，与 MSVC 默认一致。
/// </remarks>
public static class QuadricEdgeCollapse
{
    /// <summary>std::numeric_limits&lt;double&gt;::epsilon()（2^-52；不是 double.Epsilon）。</summary>
    private const double DoubleEpsilon = 2.220446049250313e-16;

    /// <summary>std::numeric_limits&lt;float&gt;::epsilon()（2^-23；不是 float.Epsilon）。</summary>
    private const float FloatEpsilon = 1.1920929e-7f;

    /// <summary>
    /// 简化索引三角网格到不多于 <paramref name="targetTriangleCount"/> 个三角形（无误差上限）。
    /// 返回值与原版 compact() 之后一致；目标不小于当前三角形数时原样返回（不压缩）。
    /// </summary>
    /// <param name="vertices">顶点 xyz 平铺（float）。</param>
    /// <param name="triangles">三角形顶点下标三元组平铺。</param>
    /// <param name="targetTriangleCount">目标三角形数。</param>
    public static (float[] Vertices, int[] Triangles) Simplify(float[] vertices, int[] triangles, uint targetTriangleCount)
        => Simplify(vertices, triangles, targetTriangleCount, null, null, default);

    /// <summary>As the original <c>its_quadric_edge_collapse(its, triangle_count, max_error, throw_on_cancel, status_fn)</c>:
    /// <paramref name="maxError"/> null for none; <paramref name="status"/> gets the percent done; <paramref name="ct"/> throws
    /// <see cref="OperationCanceledException"/>.</summary>
    public static (float[] Vertices, int[] Triangles) Simplify(float[] vertices, int[] triangles, uint targetTriangleCount, float? maxError,
        Action<int>? status, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(vertices);
        ArgumentNullException.ThrowIfNull(triangles);
        if (vertices.Length % 3 != 0)
        {
            throw new ArgumentException("vertex array length must be a multiple of 3", nameof(vertices));
        }

        if (triangles.Length % 3 != 0)
        {
            throw new ArgumentException("triangle array length must be a multiple of 3", nameof(triangles));
        }

        float[] v = (float[])vertices.Clone();
        int[] t = (int[])triangles.Clone();
        uint indicesSize = (uint)(t.Length / 3);

        if (targetTriangleCount >= indicesSize)
        {
            return (v, t);
        }

        float maximalError = maxError ?? float.MaxValue;
        if (maximalError <= 0f)
        {
            return (v, t);
        }

        status ??= _ => { };
        const int statusInitSize = 10;
        status(0);
        Init(v, t, out float[] tNormals, out byte[] tMinIndex, out VertexInfo[] vInfos, out EdgeInfo[] eInfos, out Error[] errors);

        var mpq = new SkipHeapQueue((int)indicesSize);
        foreach (Error error in errors)
        {
            mpq.Push(error);
        }

        ct.ThrowIfCancellationRequested();
        status(statusInitSize);

        var ceis = new List<CopyEdgeInfo>(50);
        var eInfosSwap = new List<EdgeInfo>(50);
        var changedTriangleIndices = new List<uint>(100);

        uint actualTriangleCount = indicesSize;
        uint triangleCount = targetTriangleCount;
        uint countToReduce = actualTriangleCount - triangleCount;
        uint statusMod = Math.Max(16u, countToReduce / (100 - statusInitSize));
        uint iteration = 0;

        while (actualTriangleCount > triangleCount && !mpq.Empty)
        {
            ++iteration;
            if (iteration % statusMod == 0)
            {
                double reduced = (actualTriangleCount - triangleCount) / (double)countToReduce;
                status((int)Math.Round(statusInitSize + ((100 - statusInitSize) * (1.0 - reduced))));
            }

            if (iteration % 16 == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            Error e = mpq.Top;
            if (e.Value >= maximalError)
            {
                break;
            }

            mpq.Pop();
            uint ti0 = e.TriangleIndex;
            if (IsDeleted(tNormals, ti0))
            {
                continue;
            }

            int t0 = (int)ti0 * 3;
            byte minIndex0 = tMinIndex[ti0];
            uint vi0 = (uint)t[t0 + minIndex0];
            uint vi1 = (uint)t[t0 + ((minIndex0 + 1) % 3)];

            // Need by move of neighbor edge infos in function: change_neighbors
            if (vi0 > vi1)
            {
                (vi0, vi1) = (vi1, vi0);
            }

            SymMat q = vInfos[vi0].Q;
            Add(ref q, in vInfos[vi1].Q);
            Vec3f newVertex0 = CalculateVertex(vi0, vi1, in q, v);

            uint ti1 = uint.MaxValue;
            uint? ti1Opt = (vInfos[vi0].Count < vInfos[vi1].Count)
                ? FindTriangleIndex1(vi1, in vInfos[vi0], ti0, eInfos, t)
                : FindTriangleIndex1(vi0, in vInfos[vi1], ti0, eInfos, t);
            if (ti1Opt.HasValue)
            {
                ti1 = ti1Opt.Value;
                ReorderEdges(eInfos, in vInfos[vi0], ti0, ti1);
                ReorderEdges(eInfos, in vInfos[vi1], ti0, ti1);
            }

            // 短路求值次序与原版相同
            if (!ti1Opt.HasValue ||
                Degenerate(vi0, in vInfos[vi1], eInfos, t) ||
                Degenerate(vi1, in vInfos[vi0], eInfos, t) ||
                CreateNoVolume(vi0, vi1, in vInfos[vi0], in vInfos[vi1], eInfos, t) ||
                IsFlipped(newVertex0, in vInfos[vi0], tNormals, eInfos, t, v) ||
                IsFlipped(newVertex0, in vInfos[vi1], tNormals, eInfos, t, v))
            {
                Vec3d errs = Calculate3Errors(t, t0, v, vInfos);
                (int o0, int o1, int o2) = (errs.X < errs.Y)
                    ? ((errs.X < errs.Z)
                        ? ((errs.Y < errs.Z) ? (0, 1, 2) : (0, 2, 1))
                        : (2, 0, 1))
                    : ((errs.Y < errs.Z)
                        ? ((errs.X < errs.Z) ? (1, 0, 2) : (1, 2, 0))
                        : (2, 1, 0));
                if (minIndex0 == o0)
                {
                    tMinIndex[ti0] = (byte)o1;
                    e.Value = (float)errs[o1]; // double → float 隐式转换〔Lix 264〕
                }
                else if (minIndex0 == o1)
                {
                    tMinIndex[ti0] = (byte)o2;
                    e.Value = (float)errs[o2];
                }
                else
                {
                    tMinIndex[ti0] = 3;
                    e.Value = maximalError;
                }

                mpq.Push(e);
                continue;
            }

            changedTriangleIndices.Clear();

            uint vInfo0End = vInfos[vi0].Start + vInfos[vi0].Count - 2;
            for (uint di = vInfos[vi0].Start; di < vInfo0End; ++di)
            {
                changedTriangleIndices.Add(eInfos[di].TIndex);
            }

            uint vInfo1End = vInfos[vi1].Start + vInfos[vi1].Count - 2;
            for (uint di = vInfos[vi1].Start; di < vInfo1End; ++di)
            {
                EdgeInfo eInfo = eInfos[di];
                uint ti = eInfo.TIndex;
                t[((int)ti * 3) + eInfo.Edge] = (int)vi0;
                changedTriangleIndices.Add(ti);
            }

            vInfos[vi0].Q = q;

            uint viTop0 = (uint)t[t0 + ((tMinIndex[ti0] + 2) % 3)];
            ChangeNeighbors(eInfos, vInfos, ti0, ti1, vi0, vi1, viTop0, t, ceis, eInfosSwap);

            int nv = (int)vi0 * 3;
            v[nv] = newVertex0.X;
            v[nv + 1] = newVertex0.Y;
            v[nv + 2] = newVertex0.Z;

            // fix errors - must be after set neighbors - v_infos
            mpq.Remove(mpq.IndexOf(ti1));
            foreach (uint ti in changedTriangleIndices)
            {
                int priorityQueueIndex = mpq.IndexOf(ti);
                Vec3d n = CreateNormal(t, (int)ti * 3, v);
                SetNormal(tNormals, ti, n);
                mpq[priorityQueueIndex] = CalculateError(ti, t, (int)ti * 3, v, vInfos, out tMinIndex[ti]);
                mpq.Update(priorityQueueIndex);
            }

            SetDeleted(tNormals, ti0);
            SetDeleted(tNormals, ti1);

            actualTriangleCount -= 2;
        }

        return Compact(vInfos, tNormals, eInfos, v, t);
    }

    // ---------------------------------------------------------------------------------------------
    // 数据结构

    /// <summary>SymMat：对称 4×4 矩阵的 10 个上三角元素（double）。</summary>
    [InlineArray(10)]
    private struct SymMat
    {
        private double element0;
    }

    private struct Error
    {
        public float Value;
        public uint TriangleIndex;

        public Error(float value, uint triangleIndex)
        {
            Value = value;
            TriangleIndex = triangleIndex;
        }
    }

    private struct VertexInfo
    {
        public SymMat Q;
        public uint Start;
        public uint Count;

        public readonly bool IsDeleted => Count == 0;
    }

    private struct EdgeInfo
    {
        public uint TIndex;
        public byte Edge;
    }

    private struct CopyEdgeInfo
    {
        public uint Start;
        public uint Count;
        public uint Move;

        public CopyEdgeInfo(uint start, uint count, uint move)
        {
            Start = start;
            Count = count;
            Move = move;
        }
    }

    private readonly struct Vec3f
    {
        public readonly float X;
        public readonly float Y;
        public readonly float Z;

        public Vec3f(float x, float y, float z)
        {
            X = x;
            Y = y;
            Z = z;
        }
    }

    private readonly struct Vec3d
    {
        public readonly double X;
        public readonly double Y;
        public readonly double Z;

        public Vec3d(double x, double y, double z)
        {
            X = x;
            Y = y;
            Z = z;
        }

        public double this[int i] => i == 0 ? X : (i == 1 ? Y : Z);
    }

    // TriangleInfo：法向（float）存平铺数组，min_index 另存；n.x() > 2 表示已删除。
    private static bool IsDeleted(float[] tNormals, uint ti) => tNormals[(int)ti * 3] > 2f;

    private static void SetDeleted(float[] tNormals, uint ti) => tNormals[(int)ti * 3] = 3f;

    private static void SetNormal(float[] tNormals, uint ti, Vec3d n)
    {
        int o = (int)ti * 3;
        tNormals[o] = (float)n.X;
        tNormals[o + 1] = (float)n.Y;
        tNormals[o + 2] = (float)n.Z;
    }

    private static Vec3f VertexF(float[] v, uint vi)
    {
        int o = (int)vi * 3;
        return new Vec3f(v[o], v[o + 1], v[o + 2]);
    }

    private static Vec3d VertexD(float[] v, uint vi)
    {
        int o = (int)vi * 3;
        return new Vec3d(v[o], v[o + 1], v[o + 2]);
    }

    // ---- SymMat ----

    private static SymMat Plane(double a, double b, double c, double d)
    {
        SymMat m = default;
        m[0] = a * a;
        m[1] = a * b;
        m[2] = a * c;
        m[3] = a * d;
        m[4] = b * b;
        m[5] = b * c;
        m[6] = b * d;
        m[7] = c * c;
        m[8] = c * d;
        m[9] = d * d;
        return m;
    }

    /// <summary>Determinant：左结合求和，次序不可改。</summary>
    private static double Det(in SymMat m, int a11, int a12, int a13, int a21, int a22, int a23, int a31, int a32, int a33)
    {
        double det = (m[a11] * m[a22] * m[a33]) + (m[a13] * m[a21] * m[a32]) +
                     (m[a12] * m[a23] * m[a31]) - (m[a13] * m[a22] * m[a31]) -
                     (m[a11] * m[a23] * m[a32]) - (m[a12] * m[a21] * m[a33]);
        return det;
    }

    private static void Add(ref SymMat m, in SymMat n)
    {
        for (int i = 0; i < 10; ++i)
        {
            m[i] += n[i];
        }
    }

    // ---------------------------------------------------------------------------------------------
    // 计算函数

    private static Vec3d CreateNormal(int[] t, int to, float[] vertices)
    {
        Vec3d v0 = VertexD(vertices, (uint)t[to]);
        Vec3d v1 = VertexD(vertices, (uint)t[to + 1]);
        Vec3d v2 = VertexD(vertices, (uint)t[to + 2]);

        double ax = v1.X - v0.X, ay = v1.Y - v0.Y, az = v1.Z - v0.Z;
        double bx = v2.X - v0.X, by = v2.Y - v0.Y, bz = v2.Z - v0.Z;
        double nx = (ay * bz) - (az * by);
        double ny = (az * bx) - (ax * bz);
        double nz = (ax * by) - (ay * bx);

        // n.normalize()：Vec3d squaredNorm 为 (x² + y²) + z²（Packet2d）；z > 0 才除〔Eigen Dot.h normalize〕
        double sq = ((nx * nx) + (ny * ny)) + (nz * nz);
        if (sq > 0.0)
        {
            double s = Math.Sqrt(sq);
            nx /= s;
            ny /= s;
            nz /= s;
        }

        return new Vec3d(nx, ny, nz);
    }

    private static double CalculateDeterminant(in SymMat q) => Det(in q, 0, 1, 2, 1, 4, 5, 2, 5, 7);

    private static Vec3d CalculateVertex(double det, in SymMat q)
    {
        double det1 = -1 / det;
        double detX = Det(in q, 1, 2, 3, 4, 5, 6, 5, 7, 8); // vx = A41/det(q_delta)
        double detY = Det(in q, 0, 2, 3, 1, 5, 6, 2, 7, 8); // vy = A42/det(q_delta)
        double detZ = Det(in q, 0, 1, 3, 1, 4, 6, 2, 5, 8); // vz = A43/det(q_delta)
        return new Vec3d(det1 * detX, -det1 * detY, det1 * detZ);
    }

    /// <summary>create_vertices：两端点与中点 (v0 + v1) / 2（double）。</summary>
    private static (Vec3d V0, Vec3d V1, Vec3d Vm) CreateVertices(uint idV1, uint idV2, float[] vertices)
    {
        Vec3d v0 = VertexD(vertices, idV1);
        Vec3d v1 = VertexD(vertices, idV2);
        var vm = new Vec3d((v0.X + v1.X) / 2.0, (v0.Y + v1.Y) / 2.0, (v0.Z + v1.Z) / 2.0);
        return (v0, v1, vm);
    }

    /// <summary>std::min_element 的下标：严格小于才替换，取首个最小者。</summary>
    private static int MinElementIndex(double e0, double e1, double e2)
    {
        int idx = 0;
        double best = e0;
        if (e1 < best)
        {
            idx = 1;
            best = e1;
        }

        if (e2 < best)
        {
            idx = 2;
        }

        return idx;
    }

    private static double CalculateError(uint idV1, uint idV2, in SymMat q, float[] vertices)
    {
        double det = CalculateDeterminant(in q);
        if (Math.Abs(det) < DoubleEpsilon)
        {
            // can't divide by zero
            (Vec3d a, Vec3d b, Vec3d m) = CreateVertices(idV1, idV2, vertices);
            double e0 = VertexError(in q, a), e1 = VertexError(in q, b), e2 = VertexError(in q, m);
            int i = MinElementIndex(e0, e1, e2);
            return i == 0 ? e0 : (i == 1 ? e1 : e2);
        }

        Vec3d vertex = CalculateVertex(det, in q);
        return VertexError(in q, vertex);
    }

    private static Vec3f CalculateVertex(uint idV1, uint idV2, in SymMat q, float[] vertices)
    {
        double det = CalculateDeterminant(in q);
        if (Math.Abs(det) < DoubleEpsilon)
        {
            // can't divide by zero
            (Vec3d a, Vec3d b, Vec3d m) = CreateVertices(idV1, idV2, vertices);
            double e0 = VertexError(in q, a), e1 = VertexError(in q, b), e2 = VertexError(in q, m);
            int i = MinElementIndex(e0, e1, e2);
            Vec3d r = i == 0 ? a : (i == 1 ? b : m);
            return new Vec3f((float)r.X, (float)r.Y, (float)r.Z);
        }

        Vec3d c = CalculateVertex(det, in q);
        return new Vec3f((float)c.X, (float)c.Y, (float)c.Z);
    }

    /// <summary>calculate error for vertex and quadrics：左结合求和，次序不可改。</summary>
    private static double VertexError(in SymMat q, Vec3d vertex)
    {
        double x = vertex.X, y = vertex.Y, z = vertex.Z;
        return (q[0] * x * x) + (2 * q[1] * x * y) + (2 * q[2] * x * z) +
               (2 * q[3] * x) + (q[4] * y * y) + (2 * q[5] * y * z) +
               (2 * q[6] * y) + (q[7] * z * z) + (2 * q[8] * z) + q[9];
    }

    private static SymMat CreateQuadric(int[] t, int to, Vec3d n, float[] vertices)
    {
        Vec3d v0 = VertexD(vertices, (uint)t[to]);

        // -n.dot(v0)：Vec3d dot 为 (x + y) + z〔Eigen InnerProduct.h，Packet2d 后接标量尾项〕
        double dot = ((n.X * v0.X) + (n.Y * v0.Y)) + (n.Z * v0.Z);
        return Plane(n.X, n.Y, n.Z, -dot);
    }

    // ---- init ----

    private static void Init(
        float[] v,
        int[] t,
        out float[] tNormals,
        out byte[] tMinIndex,
        out VertexInfo[] vInfos,
        out EdgeInfo[] eInfos,
        out Error[] errors)
    {
        int nt = t.Length / 3;
        int nv = v.Length / 3;
        tNormals = new float[nt * 3];
        tMinIndex = new byte[nt];
        vInfos = new VertexInfo[nv];
        {
            var triangleQuadrics = new SymMat[nt];

            // calculate normals（原版 tbb::parallel_for：逐元素独立，顺序执行等价）
            for (int i = 0; i < nt; ++i)
            {
                Vec3d normal = CreateNormal(t, i * 3, v);
                SetNormal(tNormals, (uint)i, normal);
                triangleQuadrics[i] = CreateQuadric(t, i * 3, normal, v);
            }

            // sum quadrics（原版即顺序：按三角形序、角序累加，浮点和次序固定）
            for (int i = 0; i < nt; i++)
            {
                for (int e = 0; e < 3; e++)
                {
                    ref VertexInfo vInfo = ref vInfos[t[(i * 3) + e]];
                    Add(ref vInfo.Q, in triangleQuadrics[i]);
                    ++vInfo.Count;
                }
            }
        }

        uint triangleStart = 0;
        for (int i = 0; i < nv; i++)
        {
            ref VertexInfo vInfo = ref vInfos[i];
            vInfo.Start = triangleStart;
            triangleStart += vInfo.Count;

            vInfo.Count = 0;
        }

        // calc error（原版 tbb::parallel_for：逐元素独立，顺序执行等价）
        errors = new Error[nt];
        for (int i = 0; i < nt; ++i)
        {
            errors[i] = CalculateError((uint)i, t, i * 3, v, vInfos, out tMinIndex[i]);
        }

        eInfos = new EdgeInfo[nt * 3];
        for (int i = 0; i < nt; i++)
        {
            for (int j = 0; j < 3; ++j)
            {
                ref VertexInfo vInfo = ref vInfos[t[(i * 3) + j]];
                uint ei = vInfo.Start + vInfo.Count;
                eInfos[ei].TIndex = (uint)i;
                eInfos[ei].Edge = (byte)j;
                ++vInfo.Count;
            }
        }
    }

    // ---------------------------------------------------------------------------------------------
    // 邻接与检查

    private static uint? FindTriangleIndex1(uint vi, in VertexInfo vInfo, uint ti0, EdgeInfo[] eInfos, int[] indices)
    {
        long viCoord = vi;
        uint end = vInfo.Start + vInfo.Count;
        for (uint ei = vInfo.Start; ei < end; ++ei)
        {
            EdgeInfo eInfo = eInfos[ei];
            if (eInfo.TIndex == ti0)
            {
                continue;
            }

            int to = (int)eInfo.TIndex * 3;
            if (indices[to + ((eInfo.Edge + 1) % 3)] == viCoord ||
                indices[to + ((eInfo.Edge + 2) % 3)] == viCoord)
            {
                return eInfo.TIndex;
            }
        }

        return null;
    }

    private static void ReorderEdges(EdgeInfo[] eInfos, in VertexInfo vInfo, uint ti0, uint ti1)
    {
        uint vInfoEnd = vInfo.Start + vInfo.Count - 2;
        uint iTi0 = vInfoEnd;
        uint iTi1 = vInfoEnd + 1;
        bool isSwaped = false;
        for (uint ei = vInfo.Start; ei < vInfoEnd; ++ei)
        {
            if (eInfos[ei].TIndex == ti0)
            {
                (eInfos[ei], eInfos[iTi0]) = (eInfos[iTi0], eInfos[ei]);
                if (isSwaped)
                {
                    return;
                }

                if (eInfos[ei].TIndex == ti1)
                {
                    (eInfos[ei], eInfos[iTi1]) = (eInfos[iTi1], eInfos[ei]);
                    return;
                }

                isSwaped = true;
            }
            else if (eInfos[ei].TIndex == ti1)
            {
                (eInfos[ei], eInfos[iTi1]) = (eInfos[iTi1], eInfos[ei]);
                if (isSwaped)
                {
                    return;
                }

                if (eInfos[ei].TIndex == ti0)
                {
                    (eInfos[ei], eInfos[iTi0]) = (eInfos[iTi0], eInfos[ei]);
                    return;
                }

                isSwaped = true;
            }
        }
    }

    /// <summary>
    /// is_flipped：全部 float 运算。Vec3f.normalize 的平方和为 x² + (y² + z²)，
    /// Vec3f.dot 为 (x + y) + z（见类注释）。
    /// </summary>
    private static bool IsFlipped(
        Vec3f newVertex,
        in VertexInfo vInfo,
        float[] tNormals,
        EdgeInfo[] eInfos,
        int[] t,
        float[] vertices)
    {
        const float ThrPos = 1.0f - FloatEpsilon;
        const float ThrNeg = -ThrPos;
        const float DotThr = 0.2f; // Value from simplify mesh cca 80 DEG

        uint vInfoEnd = vInfo.Start + vInfo.Count - 2;
        for (uint ei = vInfo.Start; ei < vInfoEnd; ++ei)
        {
            EdgeInfo eInfo = eInfos[ei];
            int to = (int)eInfo.TIndex * 3;
            float nX = tNormals[to], nY = tNormals[to + 1], nZ = tNormals[to + 2];
            Vec3f vf = VertexF(vertices, (uint)t[to + ((eInfo.Edge + 1) % 3)]);
            Vec3f vs = VertexF(vertices, (uint)t[to + ((eInfo.Edge + 2) % 3)]);

            float d1x = vf.X - newVertex.X, d1y = vf.Y - newVertex.Y, d1z = vf.Z - newVertex.Z;
            NormalizeF(ref d1x, ref d1y, ref d1z);
            float d2x = vs.X - newVertex.X, d2y = vs.Y - newVertex.Y, d2z = vs.Z - newVertex.Z;
            NormalizeF(ref d2x, ref d2y, ref d2z);

            float dot = ((d1x * d2x) + (d1y * d2y)) + (d1z * d2z);
            if (dot > ThrPos || dot < ThrNeg)
            {
                return true;
            }

            // IMPROVE: propagate new normal
            float cx = (d1y * d2z) - (d1z * d2y);
            float cy = (d1z * d2x) - (d1x * d2z);
            float cz = (d1x * d2y) - (d1y * d2x);
            NormalizeF(ref cx, ref cy, ref cz);
            if ((((cx * nX) + (cy * nY)) + (cz * nZ)) < DotThr)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Vec3f::normalize()：z = x² + (y² + z²)（Packet4f 宽于 3，走非向量二分展开器）；z &gt; 0 才除以 sqrtf(z)。</summary>
    private static void NormalizeF(ref float x, ref float y, ref float z)
    {
        float sq = (x * x) + ((y * y) + (z * z));
        if (sq > 0f)
        {
            float s = MathF.Sqrt(sq);
            x /= s;
            y /= s;
            z /= s;
        }
    }

    private static bool Degenerate(uint vi, in VertexInfo vInfo, EdgeInfo[] eInfos, int[] indices)
    {
        // protect from creation of triangle with two same vertices inside
        uint vInfoEnd = vInfo.Start + vInfo.Count - 2;
        for (uint ei = vInfo.Start; ei < vInfoEnd; ++ei)
        {
            int to = (int)eInfos[ei].TIndex * 3;
            for (int i = 0; i < 3; ++i)
            {
                if ((uint)indices[to + i] == vi)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Checks that triangles around vertex0 have no half edge with opposite order among those around vertex1.</summary>
    private static bool CreateNoVolume(
        uint vi0,
        uint vi1,
        in VertexInfo vInfo0,
        in VertexInfo vInfo1,
        EdgeInfo[] eInfos,
        int[] indices)
    {
        // protect from creation of two triangles with oposit order - no volume space
        uint vInfo0End = vInfo0.Start + vInfo0.Count - 2;
        uint vInfo1End = vInfo1.Start + vInfo1.Count - 2;
        for (uint ei0 = vInfo0.Start; ei0 < vInfo0End; ++ei0)
        {
            int t0 = (int)eInfos[ei0].TIndex * 3;

            int t0i = 0;
            uint t0vi0 = (uint)indices[t0 + t0i];
            if (t0vi0 == vi0)
            {
                ++t0i;
                t0vi0 = (uint)indices[t0 + t0i];
            }

            ++t0i;
            uint t0vi1 = (uint)indices[t0 + t0i];
            if (t0vi1 == vi0)
            {
                ++t0i;
                t0vi1 = (uint)indices[t0 + t0i];
            }

            for (uint ei1 = vInfo1.Start; ei1 < vInfo1End; ++ei1)
            {
                int t1 = (int)eInfos[ei1].TIndex * 3;
                int t1i = 0;
                for (; t1i < 3; ++t1i)
                {
                    if ((uint)indices[t1 + t1i] == t0vi1)
                    {
                        break;
                    }
                }

                if (t1i >= 3)
                {
                    continue;
                }

                ++t1i;
                if (t1i == 3)
                {
                    t1i = 0;
                }

                if ((uint)indices[t1 + t1i] == vi1)
                {
                    ++t1i;
                    if (t1i == 3)
                    {
                        t1i = 0;
                    }
                }

                if ((uint)indices[t1 + t1i] == t0vi0)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static Vec3d Calculate3Errors(int[] t, int to, float[] vertices, VertexInfo[] vInfos)
    {
        Span<double> error = stackalloc double[3];
        for (int j = 0; j < 3; ++j)
        {
            int j2 = (j == 2) ? 0 : (j + 1);
            uint vi0 = (uint)t[to + j];
            uint vi1 = (uint)t[to + j2];
            SymMat q = vInfos[vi0].Q;
            Add(ref q, in vInfos[vi1].Q);
            error[j] = CalculateError(vi0, vi1, in q, vertices);
        }

        return new Vec3d(error[0], error[1], error[2]);
    }

    private static Error CalculateError(uint ti, int[] t, int to, float[] vertices, VertexInfo[] vInfos, out byte minIndex)
    {
        Vec3d error = Calculate3Errors(t, to, vertices, vInfos);

        minIndex = (byte)((error.X < error.Y) ? ((error.X < error.Z) ? 0 : 2) :
                                                 ((error.Y < error.Z) ? 1 : 2));
        return new Error((float)error[minIndex], ti);
    }

    private static void RemoveTriangle(EdgeInfo[] eInfos, ref VertexInfo vInfo, uint ti)
    {
        uint eInfo = vInfo.Start;
        uint eInfoEnd = eInfo + vInfo.Count - 1;
        for (; eInfo != eInfoEnd; ++eInfo)
        {
            if (eInfos[eInfo].TIndex == ti)
            {
                eInfos[eInfo] = eInfos[eInfoEnd];
                --vInfo.Count;
                return;
            }
        }

        --vInfo.Count;
    }

    /// <summary>
    /// change_neighbors：把高下标顶点 vi1 的边信息并入 vi0，必要时把其后各顶点的区段整体后移。
    /// 无符号运算与原版一致（uint 环绕）。
    /// </summary>
    private static void ChangeNeighbors(
        EdgeInfo[] eInfos,
        VertexInfo[] vInfos,
        uint ti0,
        uint ti1,
        uint vi0,
        uint vi1,
        uint viTop0,
        int[] t,
        List<CopyEdgeInfo> infos,
        List<EdgeInfo> eInfos1)
    {
        // have to copy Edge info from higher vertex index into smaller
        // vertex index of triangle 1 which is not vi0 nor vi1
        int t1 = (int)ti1 * 3;
        uint viTop1 = (uint)t[t1];
        if (viTop1 == vi0 || viTop1 == vi1)
        {
            viTop1 = (uint)t[t1 + 1];
            if (viTop1 == vi0 || viTop1 == vi1)
            {
                viTop1 = (uint)t[t1 + 2];
            }
        }

        RemoveTriangle(eInfos, ref vInfos[viTop0], ti0);
        RemoveTriangle(eInfos, ref vInfos[viTop1], ti1);

        ref VertexInfo vInfo0 = ref vInfos[vi0];
        ref VertexInfo vInfo1 = ref vInfos[vi1];

        uint newTriangleCount = vInfo0.Count + vInfo1.Count - 4;
        RemoveTriangle(eInfos, ref vInfo0, ti0);
        RemoveTriangle(eInfos, ref vInfo0, ti1);

        eInfos1.Clear();
        uint vInfoSEnd = vInfo1.Start + vInfo1.Count;
        for (uint ei = vInfo1.Start; ei < vInfoSEnd; ++ei)
        {
            EdgeInfo eInfo = eInfos[ei];
            if (eInfo.TIndex == ti0)
            {
                continue;
            }

            if (eInfo.TIndex == ti1)
            {
                continue;
            }

            eInfos1.Add(eInfo);
        }

        vInfo1.Count = 0;

        uint need = (newTriangleCount < vInfo0.Count) ? 0 : (newTriangleCount - vInfo0.Count);

        uint actVi = vi0 + 1;
        uint actVInfo = actVi; // act_v_info 指向的顶点下标
        uint actStart = vInfos[actVInfo].Start;
        uint lastEnd = vInfo0.Start + vInfo0.Count;

        infos.Clear();

        while (true)
        {
            uint save = actStart - lastEnd;
            if (save > 0)
            {
                if (save >= need)
                {
                    break;
                }

                need -= save;
                infos.Add(new CopyEdgeInfo(vInfos[actVInfo].Start, vInfos[actVInfo].Count, need));
            }
            else
            {
                CopyEdgeInfo back = infos[^1];
                back.Count += vInfos[actVInfo].Count;
                infos[^1] = back;
            }

            lastEnd = vInfos[actVInfo].Start + vInfos[actVInfo].Count;
            vInfos[actVInfo].Start += need;
            ++actVi;
            if (actVi < (uint)vInfos.Length)
            {
                actVInfo = actVi;
                actStart = vInfos[actVInfo].Start;
            }
            else
            {
                actStart = (uint)eInfos.Length; // fix for edge between last two triangles
            }
        }

        // copy by c_infos（自后向前；原版 uint 循环在 start == 0 时会环绕，此处以 long 计数，start > 0 时等价）
        for (int i = infos.Count; i > 0; --i)
        {
            CopyEdgeInfo cInfo = infos[i - 1];
            for (long ei = (long)cInfo.Start + cInfo.Count - 1; ei >= cInfo.Start; --ei)
            {
                eInfos[ei + cInfo.Move] = eInfos[ei];
            }
        }

        for (int eiS = 0; eiS < eInfos1.Count; ++eiS)
        {
            uint eiF = vInfo0.Start + vInfo0.Count;
            eInfos[eiF] = eInfos1[eiS];
            ++vInfo0.Count;
        }
    }

    /// <summary>compact：保留未删除顶点（原序）与未删除三角形（原序），三角形顶点下标改写为新下标。</summary>
    private static (float[] Vertices, int[] Triangles) Compact(
        VertexInfo[] vInfos,
        float[] tNormals,
        EdgeInfo[] eInfos,
        float[] v,
        int[] t)
    {
        uint viNew = 0;
        for (uint vi = 0; vi < (uint)vInfos.Length; ++vi)
        {
            ref readonly VertexInfo vInfo = ref vInfos[vi];
            if (vInfo.IsDeleted)
            {
                continue;
            }

            uint eInfoEnd = vInfo.Start + vInfo.Count;
            for (uint ei = vInfo.Start; ei < eInfoEnd; ++ei)
            {
                EdgeInfo eInfo = eInfos[ei];

                t[((int)eInfo.TIndex * 3) + eInfo.Edge] = (int)viNew;
            }

            // compact vertices（viNew ≤ vi，原地前移与原版相同）
            int dst = (int)viNew * 3, src = (int)vi * 3;
            v[dst] = v[src];
            v[dst + 1] = v[src + 1];
            v[dst + 2] = v[src + 2];
            viNew++;
        }

        float[] outV = v.AsSpan(0, (int)viNew * 3).ToArray();

        int tiNew = 0;
        int nt = t.Length / 3;
        for (int ti = 0; ti < nt; ti++)
        {
            if (IsDeleted(tNormals, (uint)ti))
            {
                continue;
            }

            int dst = tiNew * 3, src = ti * 3;
            t[dst] = t[src];
            t[dst + 1] = t[src + 1];
            t[dst + 2] = t[src + 2];
            tiNew++;
        }

        int[] outT = t.AsSpan(0, tiNew * 3).ToArray();
        return (outV, outT);
    }

    // ---- MutableSkipHeapPriorityQueue ----

    /// <summary>
    /// 二叉小堆的分块（miniheap）寻址版本，块大小 32，每块第 0 个元素为填充。
    /// 下标设置器即原版 lambda：<c>ti_2_mpqi[e.triangle_index] = index</c>；比较为 <c>e1.value &lt; e2.value</c>。
    /// 同值元素的先后完全由堆操作序列决定，逐步照原版实现即可得到相同出队次序。
    /// ResetIndexWhenRemoved = false（Release）：出队/删除时不改写 ti_2_mpqi。
    /// </summary>
    private sealed class SkipHeapQueue
    {
        private const int BlockSize = 32;
        private const int BlockMask = BlockSize - 1;

        private readonly int[] ti2Mpqi;
        private Error[] heap;
        private int size;

        public SkipHeapQueue(int triangleCount)
        {
            ti2Mpqi = new int[triangleCount];

            // Reserve one unused element per miniheap.
            heap = new Error[triangleCount + ((triangleCount + (BlockSize - 1)) / (BlockSize - 1)) + 1];
        }

        public bool Empty => size == 0;

        public Error Top => heap[1];

        public ref Error this[int idx] => ref heap[idx];

        public int IndexOf(uint triangleIndex) => ti2Mpqi[triangleIndex];

        public void Push(Error item)
        {
            if (IsPadding(size))
            {
                Append(new Error(-1f, 0)); // T()：value = -1, triangle_index = 0
            }

            int idx = size;
            Append(item);
            SetIndex(item, idx);
            UpdateHeapUp(1, idx);
        }

        public void Pop()
        {
            // Zero'th element is padding, thus non-empty queue must have at least two elements.
            if (size > 2)
            {
                heap[1] = heap[size - 1];
                PopBack();
                SetIndex(heap[1], 1);
                UpdateHeapDown(1, size - 1);
            }
            else
            {
                size = 0;
            }
        }

        public void Remove(int idx)
        {
            if (idx + 1 == size)
            {
                PopBack();
                return;
            }

            heap[idx] = heap[size - 1];
            SetIndex(heap[idx], idx);
            PopBack();
            UpdateHeapDown(idx, size - 1);
            UpdateHeapUp(1, idx);
        }

        public void Update(int idx)
        {
            Error item = heap[idx];
            Remove(idx);
            Push(item);
        }

        private static bool Less(in Error e1, in Error e2) => e1.Value < e2.Value;

        private static bool IsBlockLeaf(int nodeNo) => (nodeNo & (BlockSize >> 1)) != 0;

        private static bool IsPadding(int nodeNo) => BlockOffset(nodeNo) == 0;

        private static bool IsBlockRoot(int nodeNo) => BlockOffset(nodeNo) == 1;

        private static int BlockOffset(int nodeNo) => nodeNo & BlockMask;

        private static int BlockBase(int nodeNo) => nodeNo & ~BlockMask;

        private static int ChildNo(int nodeNo) => nodeNo & (BlockMask >> 1);

        private static int ChildOf(int nodeNo)
        {
            if (!IsBlockLeaf(nodeNo))
            {
                // If not a leaf, then it is sufficient to just traverse down inside a miniheap.
                return nodeNo + BlockOffset(nodeNo);
            }

            // Otherwise skip to a root of a child miniheap.
            return ((BlockBase(nodeNo) + 1 + (ChildNo(nodeNo) * 2)) * BlockSize) + 1;
        }

        /// <summary>只对 nodeNo ≠ 1 调用（原版对 1 求值会无符号环绕，但随即因 childIdx == 1 退出，结果不用）。</summary>
        private static int ParentOf(int nodeNo)
        {
            int nodeRoot = BlockBase(nodeNo);
            if (!IsBlockRoot(nodeNo))
            {
                // If not a block (miniheap) root, then it is sufficient to just traverse up inside a miniheap.
                return nodeRoot + (BlockOffset(nodeNo) / 2);
            }

            // Otherwise skipping from a root of one miniheap into leaf of another miniheap.
            int parentBase = BlockBase((nodeRoot / BlockSize) - 1);
            int child = (((nodeNo - BlockSize) / BlockSize) - parentBase) / 2;
            return parentBase + (BlockSize / 2) + child;
        }

        private void SetIndex(in Error e, int index) => ti2Mpqi[e.TriangleIndex] = index;

        private void Append(Error e)
        {
            if (size == heap.Length)
            {
                Array.Resize(ref heap, (heap.Length * 2) + BlockSize);
            }

            heap[size++] = e;
        }

        private void PopBack()
        {
            --size;
            if (IsPadding(size - 1))
            {
                --size;
            }
        }

        private void UpdateHeapUp(int top, int bottom)
        {
            int childIdx = bottom;
            for (;;)
            {
                if (childIdx == 1)
                {
                    break;
                }

                int parentIdx = ParentOf(childIdx);
                if (parentIdx < top)
                {
                    break;
                }

                // switch nodes（原版不交换时也继续向上比较，照译）
                if (!Less(in heap[parentIdx], in heap[childIdx]))
                {
                    Error tmp = heap[parentIdx];
                    SetIndex(tmp, childIdx);
                    SetIndex(heap[childIdx], parentIdx);
                    heap[parentIdx] = heap[childIdx];
                    heap[childIdx] = tmp;
                }

                childIdx = parentIdx;
            }
        }

        private void UpdateHeapDown(int top, int bottom)
        {
            int parentIdx = top;
            for (;;)
            {
                int childIdx = ChildOf(parentIdx);
                if (childIdx > bottom)
                {
                    break;
                }

                int child2Idx = childIdx + (IsBlockLeaf(parentIdx) ? BlockSize : 1);
                if (child2Idx <= bottom)
                {
                    if (!Less(in heap[childIdx], in heap[child2Idx]))
                    {
                        childIdx = child2Idx;
                    }
                }

                if (Less(in heap[parentIdx], in heap[childIdx]))
                {
                    return;
                }

                Error tmp = heap[parentIdx];
                SetIndex(tmp, childIdx);
                SetIndex(heap[childIdx], parentIdx);
                heap[parentIdx] = heap[childIdx];
                heap[childIdx] = tmp;

                parentIdx = childIdx;
            }
        }
    }
}
