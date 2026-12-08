using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.Walls.Seams;

/// <summary>
/// 可见度光线投射前的网格简化（S-WAL-000）〔Lix 3bd21e04 `ShortEdgeCollapse.cpp`；目标 16000 三角形〕：
/// 逐轮放宽可塌缩的边长（起 0.2 mm，按上一轮的去除比例增长），每轮把面随机排列后逐面找第一条不长于边长的边，
/// 删去"顶点法向与周围面法向点积的最小值"较大的那个端点（形状意义小者），连同该边两侧的面一起去掉，直到面数不超过目标。
/// 顶点法向按 Nelson Max 权重，邻面按反向共边。
/// 随机排列照原版 mt19937_64（种子 27644437）+ std::shuffle，按比对基准官方 2.4.1 的 Windows 构建（MSVC STL <c>_Random_shuffle1</c>）：
/// 第 t 位（t = 1 … n − 1）与 [0, t] 中随机一位交换（<see cref="MsvcStl.Shuffle{T}"/>）。原照 libc++（从前往后与后段随机一位交换，取低位后拒绝），序列不同。
/// 边长与去除比例按单精度、边长比较用单精度顶点，同原版；乘加不融合（MSVC x64 不收缩）。
/// </summary>
internal static class ShortEdgeCollapse
{
    private const ulong Seed = 27644437;

    /// <param name="xyz">顶点（mm），x0, y0, z0, x1, …</param>
    /// <param name="triangles">每三角形 3 个顶点下标。</param>
    /// <returns>简化后的（顶点，三角形）；面数不超过目标时原样返回。</returns>
    internal static (double[] Xyz, int[] Triangles) Collapse(double[] xyz, int[] triangles, int target, CancellationToken ct)
    {
        int faceCount = triangles.Length / 3;
        if (faceCount <= target)
        {
            return (xyz, triangles);
        }

        int vertexCount = xyz.Length / 3;
        var map = new int[vertexCount];
        for (int i = 0; i < vertexCount; i++)
        {
            map[i] = i;
        }

        var removed = new bool[faceCount];
        int[] neighbors = Neighbors(triangles, vertexCount);
        var vf = new float[xyz.Length];
        for (int i = 0; i < xyz.Length; i++)
        {
            vf[i] = (float)xyz[i];
        }

        float[] minDot = MinVertexDot(vf, triangles, vertexCount);

        var faces = new List<int>(faceCount);
        for (int f = 0; f < faceCount; f++)
        {
            faces.Add(f);
        }

        var rng = new MersenneTwister64(Seed);

        float ratio = 1.0f;
        float edge = 0.2f;
        while (faces.Count > target)
        {
            ct.ThrowIfCancellationRequested();
            edge = (float)(edge * (1.0f + 1.0 - ratio));
            float max2 = edge * edge;
            MsvcStl.Shuffle(faces, rng.Next);

            int allowed = faces.Count - target;
            foreach (int f in faces)
            {
                if (removed[f])
                {
                    continue;
                }

                for (int e = 0; e < 3; e++)
                {
                    int keep = Find(map, triangles[(3 * f) + e]);
                    int drop = Find(map, triangles[(3 * f) + ((e + 1) % 3)]);
                    float dx = vf[3 * keep] - vf[3 * drop], dy = vf[(3 * keep) + 1] - vf[(3 * drop) + 1], dz = vf[(3 * keep) + 2] - vf[(3 * drop) + 2];
                    if (Sq3(dx, dy, dz) > max2)
                    {
                        continue;
                    }

                    if (minDot[drop] < minDot[keep])
                    {
                        (keep, drop) = (drop, keep);
                    }

                    map[drop] = map[keep];
                    int other = neighbors[(3 * f) + e];
                    RemoveFace(neighbors, removed, f, other);
                    RemoveFace(neighbors, removed, other, f);
                    allowed -= 2;
                    break;
                }

                if (allowed <= 0)
                {
                    break;
                }
            }

            int before = faces.Count;
            faces.RemoveAll(f => removed[f]);
            ratio = (float)(before - faces.Count) / before;
        }

        // 取出结果：去掉退化面，顶点按首次出现重新编号。
        var newIndex = new Dictionary<int, int>();
        var outXyz = new List<double>();
        var outTri = new List<int>(faces.Count * 3);
        Span<int> t = stackalloc int[3];
        foreach (int f in faces)
        {
            for (int k = 0; k < 3; k++)
            {
                t[k] = Find(map, triangles[(3 * f) + k]);
            }

            if (t[0] == t[1] || t[1] == t[2] || t[2] == t[0])
            {
                continue;
            }

            for (int k = 0; k < 3; k++)
            {
                if (!newIndex.TryGetValue(t[k], out int ni))
                {
                    ni = outXyz.Count / 3;
                    newIndex[t[k]] = ni;
                    outXyz.Add(xyz[3 * t[k]]);
                    outXyz.Add(xyz[(3 * t[k]) + 1]);
                    outXyz.Add(xyz[(3 * t[k]) + 2]);
                }

                outTri.Add(ni);
            }
        }

        return ([.. outXyz], [.. outTri]);
    }

    /// <summary>沿映射找到最终顶点，并把途经的映射压平。</summary>
    private static int Find(int[] map, int v)
    {
        int root = v;
        while (map[root] != root)
        {
            root = map[root];
        }

        while (map[v] != root)
        {
            int next = map[v];
            map[v] = root;
            v = next;
        }

        return root;
    }

    /// <summary>去掉面 f 并把它的另两个邻面互相接上（原版对下标 0 的邻面不改写，照原样保留）。</summary>
    private static void RemoveFace(int[] neighbors, bool[] removed, int f, int other)
    {
        if (f < 0)
        {
            return;
        }

        removed[f] = true;
        int n0 = neighbors[3 * f], n1 = neighbors[(3 * f) + 1], n2 = neighbors[(3 * f) + 2];
        int a = n0 != other ? n0 : n1;
        int b = n2 != other ? n2 : n1;
        if (a > 0)
        {
            Replace(neighbors, a, f, b);
        }

        if (b > 0)
        {
            Replace(neighbors, b, f, a);
        }
    }

    private static void Replace(int[] neighbors, int face, int from, int to)
    {
        for (int k = 0; k < 3; k++)
        {
            if (neighbors[(3 * face) + k] == from)
            {
                neighbors[(3 * face) + k] = to;
                return;
            }
        }
    }

    /// <summary>每面第 e 条边（顶点 e → e + 1）的邻面：含反向同边的面，先到先配，无则 −1。</summary>
    private static int[] Neighbors(int[] tri, int vertexCount)
    {
        int faceCount = tri.Length / 3;
        var start = new int[vertexCount + 1];
        foreach (int v in tri)
        {
            start[v + 1]++;
        }

        for (int i = 1; i <= vertexCount; i++)
        {
            start[i] += start[i - 1];
        }

        var fill = (int[])start.Clone();
        var incident = new int[tri.Length];
        for (int f = 0; f < faceCount; f++)
        {
            for (int k = 0; k < 3; k++)
            {
                incident[fill[tri[(3 * f) + k]]++] = f;
            }
        }

        var nb = new int[tri.Length];
        Array.Fill(nb, -1);
        for (int f = 0; f < faceCount; f++)
        {
            for (int e = 0; e < 3; e++)
            {
                if (nb[(3 * f) + e] != -1)
                {
                    continue;
                }

                int a = tri[(3 * f) + e], b = tri[(3 * f) + ((e + 1) % 3)];
                for (int s = start[a]; s < start[a + 1]; s++)
                {
                    int o = incident[s];
                    if (o <= f)
                    {
                        continue;
                    }

                    int vi = tri[3 * o] == b ? 0 : tri[(3 * o) + 1] == b ? 1 : tri[(3 * o) + 2] == b ? 2 : -1;
                    if (vi < 0 || tri[(3 * o) + ((vi + 1) % 3)] != a || nb[(3 * o) + vi] != -1)
                    {
                        continue;
                    }

                    nb[(3 * f) + e] = o;
                    nb[(3 * o) + vi] = f;
                    break;
                }
            }
        }

        return nb;
    }

    /// <summary>
    /// 每个顶点：其法向与周围各面法向点积的最小值（初值 1；单精度，运算次序照参照构建的反汇编：点积为 fmadd(z·z′, (x·x′ + y·y′))，平方和 (x² + y²) + z²，叉积见 Cross）。
    /// 面法向 = ((v1 − v0) × (v2 − v1)) 归一化两次；顶点法向按 Nelson Max 权重：面法向 (v1 − v0) × (v2 − v0) 归一化，
    /// 权重 (|v0 − v1|·|v2 − v0|, |v0 − v1|·|v1 − v2|, |v1 − v2|·|v2 − v0|)，加权和除以权重和、不再归一化。
    /// </summary>
    private static float[] MinVertexDot(float[] v, int[] tri, int vertexCount)
    {
        int faceCount = tri.Length / 3;
        var vn = new float[3 * vertexCount];
        var wsum = new float[vertexCount];
        for (int f = 0; f < faceCount; f++)
        {
            int i0 = 3 * tri[3 * f], i1 = 3 * tri[(3 * f) + 1], i2 = 3 * tri[(3 * f) + 2];
            (float nx, float ny, float nz) = Normalize(Cross(v[i1] - v[i0], v[i1 + 1] - v[i0 + 1], v[i1 + 2] - v[i0 + 2], v[i2] - v[i0], v[i2 + 1] - v[i0 + 1], v[i2 + 2] - v[i0 + 2]));
            float e0 = MathF.Sqrt(Sq3(v[i0] - v[i1], v[i0 + 1] - v[i1 + 1], v[i0 + 2] - v[i1 + 2]));
            float e1 = MathF.Sqrt(Sq3(v[i1] - v[i2], v[i1 + 1] - v[i2 + 1], v[i1 + 2] - v[i2 + 2]));
            float e2 = MathF.Sqrt(Sq3(v[i2] - v[i0], v[i2 + 1] - v[i0 + 1], v[i2 + 2] - v[i0 + 2]));
            float w0 = e0 * e2, w1 = e0 * e1, w2 = e1 * e2;
            Add(vn, wsum, tri[3 * f], nx, ny, nz, w0);
            Add(vn, wsum, tri[(3 * f) + 1], nx, ny, nz, w1);
            Add(vn, wsum, tri[(3 * f) + 2], nx, ny, nz, w2);
        }

        for (int k = 0; k < vertexCount; k++)
        {
            vn[3 * k] /= wsum[k];
            vn[(3 * k) + 1] /= wsum[k];
            vn[(3 * k) + 2] /= wsum[k];
        }

        var minDot = new float[vertexCount];
        Array.Fill(minDot, 1f);
        for (int f = 0; f < faceCount; f++)
        {
            int i0 = 3 * tri[3 * f], i1 = 3 * tri[(3 * f) + 1], i2 = 3 * tri[(3 * f) + 2];
            (float fx, float fy, float fz) = Normalize(Normalize(Cross(v[i1] - v[i0], v[i1 + 1] - v[i0 + 1], v[i1 + 2] - v[i0 + 2], v[i2] - v[i1], v[i2 + 1] - v[i1 + 1], v[i2 + 2] - v[i1 + 2])));
            for (int k = 0; k < 3; k++)
            {
                int vi = tri[(3 * f) + k];
                float d = (fx * vn[3 * vi]) + ((fy * vn[(3 * vi) + 1]) + (fz * vn[(3 * vi) + 2])); // Eigen 3.3.7 Vector3f::dot：x + (y + z)
                minDot[vi] = d < minDot[vi] ? d : minDot[vi]; // std::min(已有, d)：d 为 NaN 时保留已有值
            }
        }

        return minDot;
    }

    /// <summary>
    /// 单精度三维平方和（Vector3f::squaredNorm）：x² + (y² + z²)，不合成 FMA。官方 2.4.1 用 Eigen 3.3.7，Vector3f 宽不到一个 Packet4f，走非向量展开器的二分；
    /// 原照 Lix（Eigen 5.0.1）的 (x² + y²) + z²。
    /// </summary>
    internal static float Sq3(float x, float y, float z) => (x * x) + ((y * y) + (z * z));

    /// <summary>叉积分量 a·b − c·d，两个乘积各自舍入（MSVC x64 不收缩乘加；原照 macOS arm64 clang 的 fmadd(a, b, −(c·d))）。</summary>
    private static (float X, float Y, float Z) Cross(float ax, float ay, float az, float bx, float by, float bz) =>
        ((ay * bz) - (az * by), (az * bx) - (ax * bz), (ax * by) - (ay * bx));

    /// <summary>Eigen normalize()：平方和 &gt; 0 时各分量除以其平方根。</summary>
    private static (float X, float Y, float Z) Normalize((float X, float Y, float Z) a)
    {
        float q = Sq3(a.X, a.Y, a.Z);
        if (q > 0)
        {
            float l = MathF.Sqrt(q);
            return (a.X / l, a.Y / l, a.Z / l);
        }

        return a;
    }

    private static void Add(float[] vn, float[] wsum, int v, float nx, float ny, float nz, float w)
    {
        vn[3 * v] += nx * w;
        vn[(3 * v) + 1] += ny * w;
        vn[(3 * v) + 2] += nz * w;
        wsum[v] += w;
    }
}
