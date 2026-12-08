using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.Walls.Seams;

/// <summary>
/// 接缝可见度（S-WAL-000）。网格表面按面积随机取 N_s 个样本，每样本向法向半球发 25 条光线，只看第一个命中；候选点按半径 r 内样本加权插值。
/// 照参照实现〔Lix 3bd21e04 GCode/SeamPlacer.cpp；TriangleSetSampling.cpp sample_its_uniform_parallel〕：
/// 取样序列与原版相同（mt19937_64、种子 27644437、每样本依次取三个 [0, 1) 均匀数；单精度面积累加、按累计面积上界选面、单精度插值位置与法向）。
/// 结果与线程数无关。含负体积时按全部命中计数判遮挡。
/// </summary>
internal sealed class SeamVisibility
{
    private const int SampleCount = 30000;

    private const int RayGrid = 5;

    private const int RayCount = RayGrid * RayGrid;

    private const float RayLift = 0.01f;

    private const int LeafSize = 4;

    /// <summary>包围盒外扩（mm），抵消平板测试的舍入，避免漏掉擦边命中。</summary>
    private const double BoxPad = 1e-7;

    private const int StackDepth = 96;

    /// <summary>取样随机数的固定种子〔Lix TriangleSetSampling.cpp：std::mt19937_64 mersenne_engine { 27644437 }〕。</summary>
    private const ulong SampleSeed = 27644437;

    // 样本：位置、单位法向、可见度（按样本下标）。
    private readonly double[] _pos;
    private readonly double[] _nrm;
    private readonly double[] _vis;

    // 插值半径与网格哈希（格边长 = r；按 (格键, 样本下标) 升序）。
    private readonly bool _empty;
    private readonly double _r;
    private readonly double _minX, _minY, _minZ;
    private readonly long _dimX, _dimY, _dimZ;
    private readonly long[] _cellKeys;
    private readonly int[] _cellStart;
    private readonly int[] _cellItems;

    private SeamVisibility()
    {
        _empty = true;
        _pos = [];
        _nrm = [];
        _vis = [];
        _cellKeys = [];
        _cellStart = [0];
        _cellItems = [];
    }

    private SeamVisibility(double[] pos, double[] nrm, double[] vis, double r)
    {
        _pos = pos;
        _nrm = nrm;
        _vis = vis;
        _r = r;

        int n = vis.Length;
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity, minZ = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity, maxZ = double.NegativeInfinity;
        for (int i = 0; i < n; i++)
        {
            double x = pos[3 * i], y = pos[3 * i + 1], z = pos[3 * i + 2];
            minX = Math.Min(minX, x);
            minY = Math.Min(minY, y);
            minZ = Math.Min(minZ, z);
            maxX = Math.Max(maxX, x);
            maxY = Math.Max(maxY, y);
            maxZ = Math.Max(maxZ, z);
        }

        _minX = minX;
        _minY = minY;
        _minZ = minZ;
        _dimX = (long)Math.Floor((maxX - minX) / r) + 1;
        _dimY = (long)Math.Floor((maxY - minY) / r) + 1;
        _dimZ = (long)Math.Floor((maxZ - minZ) / r) + 1;

        // 样本按格键稳定排序：同格内下标升序。
        var keys = new long[n];
        var order = new int[n];
        for (int i = 0; i < n; i++)
        {
            keys[i] = CellKey(CellCoord(pos[3 * i] - minX, _dimX), CellCoord(pos[3 * i + 1] - minY, _dimY), CellCoord(pos[3 * i + 2] - minZ, _dimZ));
            order[i] = i;
        }

        StableSort.SortBy<int, long>(order, i => keys[i]);

        int cells = 0;
        for (int i = 0; i < n; i++)
        {
            if (i == 0 || keys[order[i]] != keys[order[i - 1]])
            {
                cells++;
            }
        }

        _cellKeys = new long[cells];
        _cellStart = new int[cells + 1];
        _cellItems = order;
        int c = -1;
        for (int i = 0; i < n; i++)
        {
            long k = keys[order[i]];
            if (c < 0 || _cellKeys[c] != k)
            {
                c++;
                _cellKeys[c] = k;
                _cellStart[c] = i;
            }
        }

        _cellStart[cells] = n;
    }

    /// <summary>
    /// 建立可见度场。vertices：mm（binary64，局部坐标）；triangles：每三个下标一个三角形，逆时针为外法向。
    /// 三角形下标 ≥ negativeStart 的属负体积（= 三角形数表示没有）；取样覆盖全部三角形。alignedBack 为真时每样本加正面偏置。
    /// </summary>
    internal static SeamVisibility Build(double[] xyz, int[] triangles, int negativeStart, bool alignedBack, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(xyz);
        ArgumentNullException.ThrowIfNull(triangles);
        if (xyz.Length % 3 != 0 || triangles.Length % 3 != 0)
        {
            throw new ArgumentException("vertex and triangle arrays must be multiples of 3");
        }

        int vCount = xyz.Length / 3;
        int tCount = triangles.Length / 3;
        if ((uint)negativeStart > (uint)tCount)
        {
            throw new ArgumentOutOfRangeException(nameof(negativeStart));
        }

        for (int i = 0; i < triangles.Length; i++)
        {
            if ((uint)triangles[i] >= (uint)vCount)
            {
                throw new ArgumentException("triangle index out of range", nameof(triangles));
            }
        }

        // 面积前缀和（下标顺序累加）。求交结构用 binary64 前缀和（零面积三角形前缀不增，不进求交结构）。
        var cum = new double[tCount];
        double total = 0;
        int valid = 0;
        for (int t = 0; t < tCount; t++)
        {
            ReadTri(xyz, triangles, t, out double ax, out double ay, out double az, out double bx, out double by, out double bz, out double cx, out double cy, out double cz);
            Cross(bx - ax, by - ay, bz - az, cx - ax, cy - ay, cz - az, out double nx, out double ny, out double nz);
            double len = Math.Sqrt(nx * nx + ny * ny + nz * nz);
            if (len > 0 && double.IsFinite(len))
            {
                total += 0.5 * len;
                valid++;
            }

            cum[t] = total;
        }

        if (valid == 0 || !(total > 0) || !double.IsFinite(total))
        {
            return new SeamVisibility();
        }

        ct.ThrowIfCancellationRequested();

        // 取样照原版 sample_its_uniform_parallel：顶点按单精度；面积 = 0.5·|(b − a) × (c − a)|（单精度叉积与模，乘 0.5 时升为 double），
        // 累计面积为单精度（float += double）；键 = 累计面积（double），同键后者覆盖；按 x·总面积 取第一个键 > 它的面。
        var vf = new float[xyz.Length];
        for (int i = 0; i < xyz.Length; i++)
        {
            vf[i] = (float)xyz[i];
        }

        var keys = new List<double>(tCount);
        var keyTri = new List<int>(tCount);
        float areaSum = 0;
        for (int t = 0; t < tCount; t++)
        {
            int a = 3 * triangles[3 * t], b = 3 * triangles[(3 * t) + 1], c = 3 * triangles[(3 * t) + 2];
            float e1x = vf[b] - vf[a], e1y = vf[b + 1] - vf[a + 1], e1z = vf[b + 2] - vf[a + 2];
            float e2x = vf[c] - vf[a], e2y = vf[c + 1] - vf[a + 1], e2z = vf[c + 2] - vf[a + 2];
            float qx = Fms(e1y, e2z, e1z * e2y), qy = Fms(e1z, e2x, e1x * e2z), qz = Fms(e1x, e2y, e1y * e2x);
            double area = 0.5 * MathF.Sqrt((qx * qx) + ((qy * qy) + (qz * qz))); // Eigen 3.3.7 Vector3f::squaredNorm：x² + (y² + z²)
            areaSum = (float)(areaSum + area);
            double key = areaSum;
            if (keys.Count > 0 && keys[^1] == key)
            {
                keyTri[^1] = t;
            }
            else
            {
                keys.Add(key);
                keyTri.Add(t);
            }
        }

        var rng = new MersenneTwister64(SampleSeed);
        var rnd = new double[3 * SampleCount];
        for (int i = 0; i < rnd.Length; i++)
        {
            rnd[i] = rng.NextDouble();
        }

        var pos = new double[3 * SampleCount];
        var nrm = new double[3 * SampleCount];
        var onNegative = new bool[SampleCount];
        for (int s = 0; s < SampleCount; s++)
        {
            double target = rnd[3 * s] * areaSum;
            int k = UpperBound(keys, target);
            int t = keyTri[Math.Min(k, keyTri.Count - 1)];
            double sqU = Math.Sqrt(rnd[(3 * s) + 1]);
            double v = rnd[(3 * s) + 2];
            float wa = (float)(1 - sqU), wb = (float)(sqU * (1 - v)), wc = (float)(v * sqU);
            int a = 3 * triangles[3 * t], b = 3 * triangles[(3 * t) + 1], c = 3 * triangles[(3 * t) + 2];
            for (int d = 0; d < 3; d++)
            {
                pos[(3 * s) + d] = ((vf[a + d] * wa) + (vf[b + d] * wb)) + (vf[c + d] * wc);
            }

            // 法向 = ((B − A) × (C − B)) 单位化（单精度）。
            float ux = vf[b] - vf[a], uy = vf[b + 1] - vf[a + 1], uz = vf[b + 2] - vf[a + 2];
            float wx = vf[c] - vf[b], wy = vf[c + 1] - vf[b + 1], wz = vf[c + 2] - vf[b + 2];
            float fx = Fms(uy, wz, uz * wy), fy = Fms(uz, wx, ux * wz), fz = Fms(ux, wy, uy * wx);
            float fl = MathF.Sqrt((fx * fx) + ((fy * fy) + (fz * fz)));
            if (fl > 0)
            {
                nrm[3 * s] = fx / fl;
                nrm[(3 * s) + 1] = fy / fl;
                nrm[(3 * s) + 2] = fz / fl;
            }

            onNegative[s] = t >= negativeStart;
        }

        // 求交用单精度网格顶点（原版 indexed_triangle_set 为 float，求交时逐顶点转 double）。
        var xyzF = new double[vf.Length];
        for (int i = 0; i < vf.Length; i++)
        {
            xyzF[i] = vf[i];
        }

        var bvh = Bvh.Create(xyzF, triangles, cum, negativeStart, ct);
        bool hasNegative = negativeStart < tCount;
        double[] dirs = LocalDirections();
        var vis = new double[SampleCount];

        var options = new ParallelOptions { CancellationToken = ct };
        Parallel.For(0, SampleCount, options, s =>
        {
            if (ct.IsCancellationRequested)
            {
                return;
            }

            vis[s] = SampleVisibility(bvh, dirs, pos, nrm, s, hasNegative, onNegative[s], alignedBack);
        });
        ct.ThrowIfCancellationRequested();
        // r = √(A/π)，A = 4 / (−ln 0.9 · N_s / S)，S 为单精度累计面积，各量照原版取单精度。
        float density = SampleCount / areaSum;
        float searchArea = 4f / (-MathF.Log(0.9f) * density);
        double radius = (float)Math.Sqrt(searchArea / Math.PI);
        if (!(radius > 0) || !double.IsFinite(radius))
        {
            return new SeamVisibility();
        }

        return new SeamVisibility(pos, nrm, vis, radius);
    }

    /// <summary>点 (mm) 处的可见度，约 [0, 1]（alignedBack 时约 [0, 2]）；r 内无样本取 1。可并发调用。</summary>
    internal double At(double x, double y, double z)
    {
        if (_empty)
        {
            return 1.0;
        }

        double r = _r;
        if (!TryCellRange(x - _minX, r, _dimX, out long x0, out long x1)
            || !TryCellRange(y - _minY, r, _dimY, out long y0, out long y1)
            || !TryCellRange(z - _minZ, r, _dimZ, out long z0, out long z1))
        {
            return 1.0;
        }

        // 收集 r 内样本下标，排成升序后按固定次序求和。
        Span<int> small = stackalloc int[128];
        Span<int> found = small;
        int count = 0;
        double r2 = r * r;
        for (long ix = x0; ix <= x1; ix++)
        {
            for (long iy = y0; iy <= y1; iy++)
            {
                for (long iz = z0; iz <= z1; iz++)
                {
                    int c = Array.BinarySearch(_cellKeys, CellKey(ix, iy, iz));
                    if (c < 0)
                    {
                        continue;
                    }

                    for (int k = _cellStart[c]; k < _cellStart[c + 1]; k++)
                    {
                        int s = _cellItems[k];
                        double dx = x - _pos[3 * s], dy = y - _pos[3 * s + 1], dz = z - _pos[3 * s + 2];
                        if (dx * dx + dy * dy + dz * dz > r2)
                        {
                            continue;
                        }

                        if (count == found.Length)
                        {
                            var grown = new int[found.Length * 2];
                            found.CopyTo(grown);
                            found = grown;
                        }

                        found[count++] = s;
                    }
                }
            }
        }

        if (count == 0)
        {
            return 1.0;
        }

        Span<int> idx = found[..count];
        StableSort.Sort(idx);

        double sumW = 0, sumWV = 0;
        for (int k = 0; k < idx.Length; k++)
        {
            int s = idx[k];
            double dx = x - _pos[3 * s], dy = y - _pos[3 * s + 1], dz = z - _pos[3 * s + 2];
            double plane = Math.Abs(dx * _nrm[3 * s] + dy * _nrm[3 * s + 1] + dz * _nrm[3 * s + 2]);
            double dist = Math.Sqrt(dx * dx + dy * dy + dz * dz);
            double w = (r - plane) + (r - dist);
            sumW += w;
            sumWV += w * _vis[s];
        }

        // 权重全为 0（样本都恰在 r 上且贴切平面法向）时参照实现得 NaN；此处取 1。
        return sumW > 0 ? sumWV / sumW : 1.0;
    }

    // ---- 样本光线 ----

    /// <summary>
    /// 单样本可见度 = 1 − 遮挡数 / 25（+ 正面偏置）。无负体积：第一个命中面法向与光线方向点积 ≤ 0 算遮挡。
    /// 有负体积：负体积面上的样本反向发射、起点在面内侧；全部命中计数为 0 且有命中算遮挡。
    /// </summary>
    private static double SampleVisibility(Bvh bvh, double[] dirs, double[] pos, double[] nrm, int s, bool hasNegative, bool onNegative, bool alignedBack)
    {
        // 单精度累计，同原版：1.0f（+ 正面偏置），每条遮挡光线减一次 1.0f / 25。
        float v = 1.0f;
        if (alignedBack)
        {
            v += Math.Clamp((-(float)nrm[3 * s + 1] + 1.2f) * 0.5f, 0.0f, 1.0f);
        }

        // 平方和照 Eigen 3.3.7 Vector3f::squaredNorm 为 x² + (y² + z²)。
        // 局部坐标架（单精度，同原版 Frame::set_from_z）：z = 法向单位化；|z_x| > 0.99 时辅助轴取 (0, 1, 0)，否则 (1, 0, 0)；
        // y = (z × 辅助轴) 单位化，x = y × z。
        float nx = (float)nrm[3 * s], ny = (float)nrm[3 * s + 1], nz = (float)nrm[3 * s + 2];
        float nl = MathF.Sqrt((nx * nx) + ((ny * ny) + (nz * nz)));
        nx /= nl;
        ny /= nl;
        nz /= nl;
        float hx = MathF.Abs(nx) > 0.99f ? 0f : 1f, hy = MathF.Abs(nx) > 0.99f ? 1f : 0f;
        float yx = Fms(ny, 0f, nz * hy), yy = Fms(nz, hx, nx * 0f), yz = Fms(nx, hy, ny * hx);
        float yl = MathF.Sqrt((yx * yx) + ((yy * yy) + (yz * yz)));
        yx /= yl;
        yy /= yl;
        yz /= yl;
        float xx = Fms(yy, nz, yz * ny), xy = Fms(yz, nx, yx * nz), xz = Fms(yx, ny, yy * nx);

        // 起点 = 样本 + 法向 · 0.01（单精度后转 double；负体积面上取内侧）。
        float px = (float)pos[3 * s], py = (float)pos[3 * s + 1], pz = (float)pos[3 * s + 2];
        float sx = (float)nrm[3 * s], sy = (float)nrm[3 * s + 1], sz = (float)nrm[3 * s + 2];
        double ox, oy, oz;
        if (onNegative)
        {
            ox = px - sx * RayLift;
            oy = py - sy * RayLift;
            oz = pz - sz * RayLift;
        }
        else
        {
            ox = px + sx * RayLift;
            oy = py + sy * RayLift;
            oz = pz + sz * RayLift;
        }

        int occluded = 0;
        for (int k = 0; k < RayCount; k++)
        {
            // to_world（单精度）：l_x · X + l_y · Y + l_z · Z。
            float lx = (float)dirs[3 * k], ly = (float)dirs[3 * k + 1], lz = (float)dirs[3 * k + 2];
            float fx = (lx * xx + ly * yx) + lz * nx;
            float fy = (lx * xy + ly * yy) + lz * ny;
            float fz = (lx * xz + ly * yz) + lz * nz;
            if (hasNegative)
            {
                if (onNegative)
                {
                    fx = -fx;
                    fy = -fy;
                    fz = -fz;
                }

                if (bvh.HitCounter(ox, oy, oz, fx, fy, fz, out bool any) == 0 && any)
                {
                    occluded++;
                }

                continue;
            }

            if (bvh.FirstHit(ox, oy, oz, fx, fy, fz, out int hit) && bvh.FacingDot(hit, fx, fy, fz) <= 0)
            {
                occluded++;
            }
        }

        const float step = 1.0f / RayCount;
        for (int k = 0; k < occluded; k++)
        {
            v -= step;
        }

        return v;
    }

    /// <summary>半球方向：格心 (u, v)，(cos 2πu · 2√(v−v²), sin 2πu · 2√(v−v²), |1−2v|)。</summary>
    private static double[] LocalDirections()
    {
        var d = new double[3 * RayCount];
        int k = 0;
        for (int i = 0; i < RayGrid; i++)
        {
            // 单精度，同原版：step = 1f / 5，格心 = i · step + step / 2.0（double 加法后存 float）。
            const float step = 1.0f / RayGrid;
            float u = (float)((i * step) + (step / 2.0));
            for (int j = 0; j < RayGrid; j++)
            {
                float v = (float)((j * step) + (step / 2.0));
                float a = 2.0f * MathF.PI * u;
                float rho = 2.0f * MathF.Sqrt(v - v * v);
                d[3 * k] = MathF.Cos(a) * rho;
                d[3 * k + 1] = MathF.Sin(a) * rho;
                d[3 * k + 2] = MathF.Abs(1.0f - 2.0f * v);
                k++;
            }
        }

        return d;
    }

    // ---- 小工具 ----

    private static int UpperBound(List<double> keys, double target)
    {
        int lo = 0, hi = keys.Count;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (keys[mid] > target)
            {
                hi = mid;
            }
            else
            {
                lo = mid + 1;
            }
        }

        return lo;
    }

    private static void ReadTri(double[] xyz, int[] tri, int t,
        out double ax, out double ay, out double az, out double bx, out double by, out double bz, out double cx, out double cy, out double cz)
    {
        int a = 3 * tri[3 * t], b = 3 * tri[3 * t + 1], c = 3 * tri[3 * t + 2];
        ax = xyz[a];
        ay = xyz[a + 1];
        az = xyz[a + 2];
        bx = xyz[b];
        by = xyz[b + 1];
        bz = xyz[b + 2];
        cx = xyz[c];
        cy = xyz[c + 1];
        cz = xyz[c + 2];
    }

    /// <summary>
    /// Eigen 叉积分量 a·b − c·d：比对基准官方 2.4.1 的 Windows 构建（MSVC x64，SSE2，不收缩乘加）两个乘积各自舍入。
    /// 采样法向、面积、坐标架、面法向、光线求交都经此式。原照 macOS arm64 clang 的 fmadd(a, b, −(c·d))。
    /// </summary>
    private static float Fms(float a, float b, float cd) => (a * b) - cd;

    /// <summary>double 叉积，分量同 <see cref="Fms"/>（不融合）。</summary>
    private static void CrossFma(double ax, double ay, double az, double bx, double by, double bz, out double x, out double y, out double z) =>
        Cross(ax, ay, az, bx, by, bz, out x, out y, out z);

    private static void Cross(double ax, double ay, double az, double bx, double by, double bz, out double x, out double y, out double z)
    {
        x = ay * bz - az * by;
        y = az * bx - ax * bz;
        z = ax * by - ay * bx;
    }

    /// <summary>格坐标（钳到 [0, dim)）。</summary>
    private long CellCoord(double rel, long dim)
    {
        double f = Math.Floor(rel / _r);
        if (!(f > 0))
        {
            return 0;
        }

        return f >= dim ? dim - 1 : (long)f;
    }

    private static bool TryCellRange(double rel, double r, long dim, out long lo, out long hi)
    {
        double a = Math.Floor((rel - r) / r);
        double b = Math.Floor((rel + r) / r);
        lo = 0;
        hi = -1;
        if (!(b >= 0) || !(a < dim))
        {
            return false;
        }

        lo = a > 0 ? (long)a : 0;
        hi = b < dim ? (long)b : dim - 1;
        return true;
    }

    private long CellKey(long ix, long iy, long iz) => (ix * _dimY + iy) * _dimZ + iz;

    // ---- 求交结构 ----

    /// <summary>
    /// 三角形包围盒层次：按质心包围盒最长轴取中位数切分（同值按三角形下标），叶 ≤ 4 个三角形。
    /// 求交为 binary64 Möller–Trumbore；最近命中，t 相同时取下标小者；遍历先近后远，次序固定。
    /// </summary>
    internal sealed class Bvh
    {
        // 节点：包围盒 (min xyz, max xyz)；内部节点 _left = 左子（右子 = 左子 + 1），叶 _left = −1，三角形 [_start, _start + _count)。
        private readonly double[] _box;
        private readonly int[] _left;
        private readonly int[] _start;
        private readonly int[] _count;

        // 叶序三角形：A、e1 = B − A、e2 = C − A，未归一化法向，原下标。
        private readonly double[] _tri;
        private readonly float[] _nrm;
        private readonly int[] _id;
        private readonly int[] _rank;
        private readonly bool _none;
        private readonly int _negativeStart;

        private Bvh(double[] box, int[] left, int[] start, int[] count, double[] tri, float[] nrm, int[] id, int[] rank, bool none, int negativeStart)
        {
            _rank = rank;
            _box = box;
            _left = left;
            _start = start;
            _count = count;
            _tri = tri;
            _nrm = nrm;
            _id = id;
            _none = none;
            _negativeStart = negativeStart;
        }

        internal static Bvh Create(double[] xyz, int[] triangles, double[] cum, int negativeStart, CancellationToken ct)
        {
            int tCount = cum.Length;
            int valid = 0;
            for (int t = 0; t < tCount; t++)
            {
                if (cum[t] > (t == 0 ? 0 : cum[t - 1]))
                {
                    valid++;
                }
            }

            var order = new int[valid];
            var cen = new double[3 * tCount];
            int w = 0;
            for (int t = 0; t < tCount; t++)
            {
                if (!(cum[t] > (t == 0 ? 0 : cum[t - 1])))
                {
                    continue;
                }

                order[w++] = t;
                ReadTri(xyz, triangles, t, out double ax, out double ay, out double az, out double bx, out double by, out double bz, out double cx, out double cy, out double cz);
                cen[3 * t] = ax + bx + cx;
                cen[3 * t + 1] = ay + by + cy;
                cen[3 * t + 2] = az + bz + cz;
            }

            int maxNodes = Math.Max(1, 2 * valid);
            var b = new Builder(xyz, triangles, cen, order, maxNodes, ct);
            if (valid > 0)
            {
                b.Node(0, 0, valid);
            }

            var tri = new double[9 * valid];
            var nrm = new float[3 * valid];
            for (int i = 0; i < valid; i++)
            {
                int t = order[i];
                ReadTri(xyz, triangles, t, out double ax, out double ay, out double az, out double bx, out double by, out double bz, out double cx, out double cy, out double cz);
                double e1x = bx - ax, e1y = by - ay, e1z = bz - az, e2x = cx - ax, e2y = cy - ay, e2z = cz - az;
                tri[9 * i] = ax;
                tri[9 * i + 1] = ay;
                tri[9 * i + 2] = az;
                tri[9 * i + 3] = e1x;
                tri[9 * i + 4] = e1y;
                tri[9 * i + 5] = e1z;
                tri[9 * i + 6] = e2x;
                tri[9 * i + 7] = e2y;
                tri[9 * i + 8] = e2z;
                // its_face_normal：((B − A) × (C − A)) 单位化，单精度。
                float f1x = (float)e1x, f1y = (float)e1y, f1z = (float)e1z, f2x = (float)e2x, f2y = (float)e2y, f2z = (float)e2z;
                float fnx = Fms(f1y, f2z, f1z * f2y), fny = Fms(f1z, f2x, f1x * f2z), fnz = Fms(f1x, f2y, f1y * f2x);
                float fnl = MathF.Sqrt((fnx * fnx) + ((fny * fny) + (fnz * fnz)));
                nrm[3 * i] = fnx / fnl;
                nrm[3 * i + 1] = fny / fnl;
                nrm[3 * i + 2] = fnz / fnl;
            }

            int[] leafRank = OriginalLeafRank(xyz, triangles, tCount, ct);
            var rank = new int[valid];
            for (int i = 0; i < valid; i++)
            {
                rank[i] = leafRank[order[i]];
            }

            return new Bvh(b.Box, b.Left, b.Start, b.Count, tri, nrm, order, rank, valid == 0, negativeStart);
        }

        /// <summary>只作求交用的树（Z 抗锯齿的网格射线）：零面积三角形不进树，同 <see cref="Build"/> 的面积前缀和；没有负体积。</summary>
        internal static Bvh ForTriangles(double[] xyz, int[] triangles, CancellationToken ct)
        {
            int tCount = triangles.Length / 3;
            var cum = new double[tCount];
            double total = 0;
            for (int t = 0; t < tCount; t++)
            {
                ReadTri(xyz, triangles, t, out double ax, out double ay, out double az, out double bx, out double by, out double bz, out double cx, out double cy, out double cz);
                Cross(bx - ax, by - ay, bz - az, cx - ax, cy - ay, cz - az, out double nx, out double ny, out double nz);
                double len = Math.Sqrt(nx * nx + ny * ny + nz * nz);
                if (len > 0 && double.IsFinite(len))
                {
                    total += 0.5 * len;
                }

                cum[t] = total;
            }

            return Create(xyz, triangles, cum, tCount, ct);
        }

        /// <summary>树里没有三角形。</summary>
        internal bool IsEmpty => _none;

        /// <summary>叶序槽位数（进树的三角形数）。</summary>
        internal int SlotCount => _id.Length;

        /// <summary>槽位 → 原三角形下标（建树时的输入次序）。</summary>
        internal int SlotTriangle(int slot) => _id[slot];

        /// <summary>节点的左子（右子 = 左子 + 1）；叶为负。根为 0（<see cref="IsEmpty"/> 为假时）。</summary>
        internal int NodeLeft(int node) => _left[node];

        /// <summary>叶的槽位范围 [start, start + count)。</summary>
        internal (int Start, int Count) NodeSlots(int node) => (_start[node], _count[node]);

        /// <summary>节点包围盒（含建树时外扩的 <c>BoxPad</c>）：min xyz、max xyz。</summary>
        internal void NodeBox(int node, out double minX, out double minY, out double minZ, out double maxX, out double maxY, out double maxZ)
        {
            int b = 6 * node;
            minX = _box[b];
            minY = _box[b + 1];
            minZ = _box[b + 2];
            maxX = _box[b + 3];
            maxY = _box[b + 4];
            maxZ = _box[b + 5];
        }

        /// <summary>最近命中的距离（同原版 igl::Hit&lt;float&gt; 的 t，单精度后转双精度）与命中面单位法向（单精度 its_face_normal）；没有命中为 false。</summary>
        internal bool FirstHitDistance(double ox, double oy, double oz, double dx, double dy, double dz, out double t, out float nx, out float ny, out float nz)
        {
            t = double.PositiveInfinity;
            nx = ny = nz = 0;
            if (!FirstHit(ox, oy, oz, dx, dy, dz, out int hit) || !Intersect(hit, ox, oy, oz, dx, dy, dz, out double exact))
            {
                return false;
            }

            t = (float)exact;
            nx = _nrm[3 * hit];
            ny = _nrm[3 * hit + 1];
            nz = _nrm[3 * hit + 2];
            return true;
        }

        /// <summary>命中面单位法向与光线方向的点积（单精度，同原版 its_face_normal(...).dot(final_ray_dir)）。</summary>
        internal float FacingDot(int slot, float dx, float dy, float dz)
            => (_nrm[3 * slot] * dx + _nrm[3 * slot + 1] * dy) + _nrm[3 * slot + 2] * dz;

        /// <summary>最近命中（t &gt; 0）；hit 为叶序槽位。</summary>
        internal bool FirstHit(double ox, double oy, double oz, double dx, double dy, double dz, out int hit)
        {
            hit = -1;
            if (_none)
            {
                return false;
            }

            double ix = 1.0 / dx, iy = 1.0 / dy, iz = 1.0 / dz;
            // 原版命中记为 igl::Hit<float>，最近者按 float(t) 严格小于替换，深度优先先左遍历：float(t) 相同（如简化后重合的反向面）取原版树中叶序在前者。
            // 剪枝上限放宽一个 float ulp，float(t) 相同的另一面不被剪掉。
            double bestT = double.PositiveInfinity;
            double limit = double.PositiveInfinity;
            int bestRank = int.MaxValue;

            Span<int> stack = stackalloc int[StackDepth];
            Span<double> stackT = stackalloc double[StackDepth];
            int sp = 0;
            if (!Enter(0, ox, oy, oz, ix, iy, iz, limit, out double t0))
            {
                return false;
            }

            stack[sp] = 0;
            stackT[sp++] = t0;
            while (sp > 0)
            {
                sp--;
                int node = stack[sp];
                if (stackT[sp] > limit)
                {
                    continue;
                }

                int left = _left[node];
                if (left < 0)
                {
                    int end = _start[node] + _count[node];
                    for (int i = _start[node]; i < end; i++)
                    {
                        if (Intersect(i, ox, oy, oz, dx, dy, dz, out double t)
                            && ((float)t < bestT || ((float)t == bestT && _rank[i] < bestRank)))
                        {
                            bestT = (float)t;
                            limit = MathF.BitIncrement((float)t);
                            bestRank = _rank[i];
                            hit = i;
                        }
                    }

                    continue;
                }

                bool hl = Enter(left, ox, oy, oz, ix, iy, iz, limit, out double tl);
                bool hr = Enter(left + 1, ox, oy, oz, ix, iy, iz, limit, out double tr);
                if (hl && hr)
                {
                    // 远者先压栈，近者先出；同距先左。
                    if (tr < tl)
                    {
                        stack[sp] = left;
                        stackT[sp++] = tl;
                        stack[sp] = left + 1;
                        stackT[sp++] = tr;
                    }
                    else
                    {
                        stack[sp] = left + 1;
                        stackT[sp++] = tr;
                        stack[sp] = left;
                        stackT[sp++] = tl;
                    }
                }
                else if (hl)
                {
                    stack[sp] = left;
                    stackT[sp++] = tl;
                }
                else if (hr)
                {
                    stack[sp] = left + 1;
                    stackT[sp++] = tr;
                }
            }

            return hit >= 0;
        }

        /// <summary>
        /// 沿光线的全部命中（t &gt; 0）计数：正体积面加 sign(n·d)，负体积面减 sign(n·d)。整数求和与次序无关，
        /// 等价于原版由远及近累加；每个三角形至多计一次。any 表示有命中。
        /// </summary>
        internal int HitCounter(double ox, double oy, double oz, double dx, double dy, double dz, out bool any)
        {
            any = false;
            if (_none)
            {
                return 0;
            }

            double ix = 1.0 / dx, iy = 1.0 / dy, iz = 1.0 / dz;
            int counter = 0;
            Span<int> stack = stackalloc int[StackDepth];
            int sp = 0;
            stack[sp++] = 0;
            while (sp > 0)
            {
                int node = stack[--sp];
                if (!Enter(node, ox, oy, oz, ix, iy, iz, double.PositiveInfinity, out _))
                {
                    continue;
                }

                int left = _left[node];
                if (left >= 0)
                {
                    stack[sp++] = left + 1;
                    stack[sp++] = left;
                    continue;
                }

                int end = _start[node] + _count[node];
                for (int i = _start[node]; i < end; i++)
                {
                    if (!Intersect(i, ox, oy, oz, dx, dy, dz, out _))
                    {
                        continue;
                    }

                    any = true;
                    int sign = Math.Sign(FacingDot(i, (float)dx, (float)dy, (float)dz));
                    counter += _id[i] >= _negativeStart ? -sign : sign;
                }
            }

            return counter;
        }

        /// <summary>平板法；方向分量为 0 时出现的 NaN 不参与比较（该轴不约束）。</summary>
        /// <summary>
        /// 原版光线树的叶序〔AABBTreeIndirect.hpp build_recursive / partition_input〕：
        /// 全部三角形按（float）质心 (1/3)·((v1 + v2) + v3)、包围盒（eps = 0）建平衡树；每层取包围盒对角线最长轴（同长取前者），
        /// 以三数取中的快速选择把中位放到 (left + right) / 2。叶从左到右即输入最终次序。返回三角形下标 → 叶序。
        /// </summary>
        private static int[] OriginalLeafRank(double[] xyz, int[] triangles, int tCount, CancellationToken ct)
        {
            var cen = new float[3 * tCount];
            var lo = new float[3 * tCount];
            var hi = new float[3 * tCount];
            var perm = new int[tCount];
            for (int t = 0; t < tCount; t++)
            {
                perm[t] = t;
                int a = 3 * triangles[3 * t], b = 3 * triangles[(3 * t) + 1], c = 3 * triangles[(3 * t) + 2];
                for (int d = 0; d < 3; d++)
                {
                    float va = (float)xyz[a + d], vb = (float)xyz[b + d], vc = (float)xyz[c + d];
                    cen[(3 * t) + d] = (float)(1.0 / 3.0) * ((va + vb) + vc);
                    lo[(3 * t) + d] = Math.Min(va, Math.Min(vb, vc));
                    hi[(3 * t) + d] = Math.Max(va, Math.Max(vb, vc));
                }
            }

            if (tCount > 0)
            {
                Split(perm, cen, lo, hi, 0, tCount - 1, ct);
            }

            var rank = new int[tCount];
            for (int i = 0; i < tCount; i++)
            {
                rank[perm[i]] = i;
            }

            return rank;
        }

        private static void Split(int[] perm, float[] cen, float[] lo, float[] hi, int left, int right, CancellationToken ct)
        {
            if (left == right)
            {
                return;
            }

            if (right - left >= 256)
            {
                ct.ThrowIfCancellationRequested(); // 大段才查（贴花派生建树可取消；不改结果）
            }

            float x0 = float.MaxValue, y0 = float.MaxValue, z0 = float.MaxValue, x1 = float.MinValue, y1 = float.MinValue, z1 = float.MinValue;
            for (int i = left; i <= right; i++)
            {
                int t = 3 * perm[i];
                x0 = Math.Min(x0, lo[t]);
                y0 = Math.Min(y0, lo[t + 1]);
                z0 = Math.Min(z0, lo[t + 2]);
                x1 = Math.Max(x1, hi[t]);
                y1 = Math.Max(y1, hi[t + 1]);
                z1 = Math.Max(z1, hi[t + 2]);
            }

            float dx = x1 - x0, dy = y1 - y0, dz = z1 - z0;
            int dim = 0;
            float best = dx;
            if (dy > best)
            {
                dim = 1;
                best = dy;
            }

            if (dz > best)
            {
                dim = 2;
            }

            int center = (left + right) / 2;
            Partition(perm, cen, dim, left, right, center);
            Split(perm, cen, lo, hi, left, center, ct);
            Split(perm, cen, lo, hi, center + 1, right, ct);
        }

        private static void Partition(int[] perm, float[] cen, int dim, int left, int right, int k)
        {
            while (left < right)
            {
                int center = (left + right) / 2;
                float lv = cen[(3 * perm[left]) + dim], cv = cen[(3 * perm[center]) + dim], rv = cen[(3 * perm[right]) + dim];
                if (lv > cv)
                {
                    (perm[left], perm[center]) = (perm[center], perm[left]);
                    (lv, cv) = (cv, lv);
                }

                if (lv > rv)
                {
                    (perm[left], perm[right]) = (perm[right], perm[left]);
                    rv = lv;
                }

                if (cv > rv)
                {
                    (perm[center], perm[right]) = (perm[right], perm[center]);
                    cv = rv;
                }

                float pivot = cv;
                if (right <= left + 2)
                {
                    break;
                }

                int i = left;
                int j = right - 1;
                (perm[center], perm[j]) = (perm[j], perm[center]);
                for (;;)
                {
                    while (cen[(3 * perm[++i]) + dim] < pivot)
                    {
                    }

                    while (cen[(3 * perm[--j]) + dim] > pivot && i < j)
                    {
                    }

                    if (i >= j)
                    {
                        break;
                    }

                    (perm[i], perm[j]) = (perm[j], perm[i]);
                }

                (perm[i], perm[right - 1]) = (perm[right - 1], perm[i]);
                if (k < i)
                {
                    right = i - 1;
                }
                else if (k == i)
                {
                    break;
                }
                else
                {
                    left = i + 1;
                }
            }
        }

        private bool Enter(int node, double ox, double oy, double oz, double ix, double iy, double iz, double tMax, out double tEnter)
        {
            int b = 6 * node;
            double lo = 0, hi = tMax;
            Slab(_box[b], _box[b + 3], ox, ix, ref lo, ref hi);
            Slab(_box[b + 1], _box[b + 4], oy, iy, ref lo, ref hi);
            Slab(_box[b + 2], _box[b + 5], oz, iz, ref lo, ref hi);
            tEnter = lo;
            return lo <= hi;
        }

        private static void Slab(double min, double max, double o, double inv, ref double lo, ref double hi)
        {
            double a = (min - o) * inv;
            double c = (max - o) * inv;
            if (a > c)
            {
                (a, c) = (c, a);
            }

            if (a > lo)
            {
                lo = a;
            }

            if (c < hi)
            {
                hi = c;
            }
        }

        /// <summary>Möller–Trumbore（binary64），同原版 intersect_triangle1：|det| ≤ 1e−6 视为平行；u、v 未除 det 时按 det 符号比较边界；t &gt; 0。</summary>
        private bool Intersect(int i, double ox, double oy, double oz, double dx, double dy, double dz, out double t)
        {
            const double eps = 0.000001;
            t = 0;
            int k = 9 * i;
            double e1x = _tri[k + 3], e1y = _tri[k + 4], e1z = _tri[k + 5];
            double e2x = _tri[k + 6], e2y = _tri[k + 7], e2z = _tri[k + 8];
            CrossFma(dx, dy, dz, e2x, e2y, e2z, out double px, out double py, out double pz);
            double det = e1x * px + e1y * py + e1z * pz;
            double tx = ox - _tri[k], ty = oy - _tri[k + 1], tz = oz - _tri[k + 2];
            double u, v, qx, qy, qz;
            if (det > eps)
            {
                u = tx * px + ty * py + tz * pz;
                if (u < 0.0 || u > det)
                {
                    return false;
                }

                CrossFma(tx, ty, tz, e1x, e1y, e1z, out qx, out qy, out qz);
                v = dx * qx + dy * qy + dz * qz;
                if (v < 0.0 || u + v > det)
                {
                    return false;
                }
            }
            else if (det < -eps)
            {
                u = tx * px + ty * py + tz * pz;
                if (u > 0.0 || u < det)
                {
                    return false;
                }

                CrossFma(tx, ty, tz, e1x, e1y, e1z, out qx, out qy, out qz);
                v = dx * qx + dy * qy + dz * qz;
                if (v > 0.0 || u + v < det)
                {
                    return false;
                }
            }
            else
            {
                return false;
            }

            t = (e2x * qx + e2y * qy + e2z * qz) * (1.0 / det);
            return t > 0.0;
        }

        /// <summary>递归建树；order 原地重排为叶序。</summary>
        private sealed class Builder
        {
            private readonly double[] _xyz;
            private readonly int[] _triangles;
            private readonly double[] _cen;
            private readonly int[] _order;
            private readonly CancellationToken _ct;
            private int _used = 1;

            internal readonly double[] Box;
            internal readonly int[] Left;
            internal readonly int[] Start;
            internal readonly int[] Count;

            internal Builder(double[] xyz, int[] triangles, double[] cen, int[] order, int maxNodes, CancellationToken ct)
            {
                _xyz = xyz;
                _triangles = triangles;
                _cen = cen;
                _order = order;
                _ct = ct;
                Box = new double[6 * maxNodes];
                Left = new int[maxNodes];
                Start = new int[maxNodes];
                Count = new int[maxNodes];
            }

            internal void Node(int node, int lo, int hi)
            {
                if ((node & 15) == 0)
                {
                    _ct.ThrowIfCancellationRequested();
                }

                double minX = double.PositiveInfinity, minY = double.PositiveInfinity, minZ = double.PositiveInfinity;
                double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity, maxZ = double.NegativeInfinity;
                double cMinX = double.PositiveInfinity, cMinY = double.PositiveInfinity, cMinZ = double.PositiveInfinity;
                double cMaxX = double.NegativeInfinity, cMaxY = double.NegativeInfinity, cMaxZ = double.NegativeInfinity;
                for (int i = lo; i < hi; i++)
                {
                    int t = _order[i];
                    for (int c = 0; c < 3; c++)
                    {
                        int v = 3 * _triangles[3 * t + c];
                        double x = _xyz[v], y = _xyz[v + 1], z = _xyz[v + 2];
                        minX = Math.Min(minX, x);
                        minY = Math.Min(minY, y);
                        minZ = Math.Min(minZ, z);
                        maxX = Math.Max(maxX, x);
                        maxY = Math.Max(maxY, y);
                        maxZ = Math.Max(maxZ, z);
                    }

                    double gx = _cen[3 * t], gy = _cen[3 * t + 1], gz = _cen[3 * t + 2];
                    cMinX = Math.Min(cMinX, gx);
                    cMinY = Math.Min(cMinY, gy);
                    cMinZ = Math.Min(cMinZ, gz);
                    cMaxX = Math.Max(cMaxX, gx);
                    cMaxY = Math.Max(cMaxY, gy);
                    cMaxZ = Math.Max(cMaxZ, gz);
                }

                int b = 6 * node;
                Box[b] = minX - BoxPad;
                Box[b + 1] = minY - BoxPad;
                Box[b + 2] = minZ - BoxPad;
                Box[b + 3] = maxX + BoxPad;
                Box[b + 4] = maxY + BoxPad;
                Box[b + 5] = maxZ + BoxPad;
                Start[node] = lo;
                Count[node] = hi - lo;

                if (hi - lo <= LeafSize)
                {
                    Left[node] = -1;
                    return;
                }

                // 最长轴（同长依 x、y、z 次序）。
                double ex = cMaxX - cMinX, ey = cMaxY - cMinY, ez = cMaxZ - cMinZ;
                int axis = 0;
                if (ey > ex)
                {
                    axis = 1;
                }

                if (ez > (axis == 0 ? ex : ey))
                {
                    axis = 2;
                }

                int mid = lo + ((hi - lo) >> 1);
                Select(lo, hi, mid, axis);

                int left = _used;
                _used += 2;
                Left[node] = left;
                Node(left, lo, mid);
                Node(left + 1, mid, hi);
            }

            /// <summary>(质心分量, 下标) 全序。</summary>
            private bool Less(int a, int b, int axis)
            {
                double ka = _cen[3 * a + axis], kb = _cen[3 * b + axis];
                return ka < kb || (ka == kb && a < b);
            }

            private void Select(int lo, int hi, int k, int axis)
            {
                int[] o = _order;
                int l = lo, r = hi - 1;
                while (r > l)
                {
                    // 三数取中作枢轴，放到 r。
                    int m = l + ((r - l) >> 1);
                    if (Less(o[m], o[l], axis))
                    {
                        (o[m], o[l]) = (o[l], o[m]);
                    }

                    if (Less(o[r], o[l], axis))
                    {
                        (o[r], o[l]) = (o[l], o[r]);
                    }

                    if (Less(o[m], o[r], axis))
                    {
                        (o[m], o[r]) = (o[r], o[m]);
                    }

                    int pivot = o[r];
                    int store = l;
                    for (int i = l; i < r; i++)
                    {
                        if (Less(o[i], pivot, axis))
                        {
                            (o[i], o[store]) = (o[store], o[i]);
                            store++;
                        }
                    }

                    (o[store], o[r]) = (o[r], o[store]);
                    if (store == k)
                    {
                        return;
                    }

                    if (store < k)
                    {
                        l = store + 1;
                    }
                    else
                    {
                        r = store - 1;
                    }
                }
            }
        }
    }
}
