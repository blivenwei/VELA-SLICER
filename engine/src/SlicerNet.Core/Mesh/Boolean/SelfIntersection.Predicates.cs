using System;
using System.Numerics;

namespace SlicerNet.Core.Mesh.Boolean;

internal static partial class SelfIntersection
{
    /// <summary>谓词实现的选择（编译期特化，无运行时开销）。</summary>
    internal interface IMode
    {
        /// <summary>真：改动前的实现（误差界过滤后直接 BigInteger，面对不做二维分离预判），测试比对用。</summary>
        public static abstract bool Reference { get; }
    }

    /// <summary>生产实现：二维分离预判 + 误差界过滤 + 双精度展开式精确值（差不精确时 BigInteger）。</summary>
    internal readonly struct Production : IMode
    {
        public static bool Reference => false;
    }

    /// <summary>改动前的实现，只供测试比对。</summary>
    internal readonly struct ReferenceMode : IMode
    {
        public static bool Reference => true;
    }

    /// <summary>
    /// CGAL <c>do_faces_intersect</c>：不算只共一个顶点或一条边的接触。
    /// 生产实现在共顶点与不共点两种情形先做二维分离预判（只会把结果为假的面对提前判为假，见 <see cref="SeparatedAtVertex"/>、<see cref="Separated"/>），
    /// 其余与参照实现逐步相同。
    /// </summary>
    internal static bool FacesIntersect<TMode>(double[] p, int[] t, int f, int g)
        where TMode : struct, IMode
    {
        Span<int> h = [t[f * 3], t[(f * 3) + 1], t[(f * 3) + 2]];
        Span<int> k = [t[g * 3], t[(g * 3) + 1], t[(g * 3) + 2]];

        // 共边：f 的有向边 (u, v) 在 g 中为 (v, u)（半边结构里的对边）。
        for (int e = 0; e < 3; e++)
        {
            int u = h[e], v = h[(e + 1) % 3];
            for (int m = 0; m < 3; m++)
            {
                if (k[m] == v && k[(m + 1) % 3] == u)
                {
                    int r = h[(e + 2) % 3], s = k[(m + 2) % 3];
                    if (r == s)
                    {
                        return false;
                    }

                    // 四点共面且 r、s 在共边同侧才相交（CGAL coplanar_orientation == POSITIVE）。合取的两项都精确，先判通常为假且便宜的同侧。
                    return CoplanarSameSide<TMode>(p, u, v, r, s) && Orient3d<TMode>(p, u, v, r, s) == 0;
                }
            }
        }

        // 共顶点：各自对边是否碰到另一面。
        for (int i = 0; i < 3; i++)
        {
            for (int j = 0; j < 3; j++)
            {
                if (h[i] == k[j])
                {
                    int a = h[(i + 1) % 3], b = h[(i + 2) % 3], c = k[(j + 1) % 3], d = k[(j + 2) % 3];
                    if (!TMode.Reference && SeparatedAtVertex(p, h[i], a, b, c, d))
                    {
                        return false;
                    }

                    return TriangleSegment<TMode>(p, h[0], h[1], h[2], c, d)
                        || TriangleSegment<TMode>(p, k[0], k[1], k[2], a, b);
                }
            }
        }

        if (!TMode.Reference && Separated(p, h[0], h[1], h[2], k[0], k[1], k[2]))
        {
            return false;
        }

        return TriangleTriangle<TMode>(p, h[0], h[1], h[2], k[0], k[1], k[2]);
    }

    // ---------------------------------------------------------------- 二维分离预判（只用精确 orient2d）

    /// <summary>
    /// 共顶点 v 的两面 f = (v, a, b)、g = (v, c, d)：在 f 投影非退化的坐标面上，若过 v 沿某条从 v 出发的边的直线把一面（除 v 外）严格放在一侧、另一面放在闭的另一侧，
    /// 则两投影只交于 v′，故 f ∩ g ⊆ {v}；CGAL 共顶点判定的两项（对边 cd 碰 f、对边 ab 碰 g）都只可能交于 v，所以两项都为假，不依赖调用方先剔除退化面。
    /// 返回真即该面对不相交；返回假时不下结论。
    /// </summary>
    private static bool SeparatedAtVertex(double[] p, int v, int a, int b, int c, int d)
    {
        int axis = DominantAxis(p, v, a, b);
        int o = Orient2d<Production>(p, axis, v, a, b);
        if (o == 0)
        {
            return false;
        }

        // 直线 va：b 在 o 侧，c、d 严格在 −o 侧。
        int s1 = Orient2d<Production>(p, axis, v, a, c);
        if (s1 == -o && Orient2d<Production>(p, axis, v, a, d) == -o)
        {
            return true;
        }

        // 直线 vb：a 在 −o 侧，c、d 严格在 o 侧。
        int s2 = Orient2d<Production>(p, axis, v, b, c);
        if (s2 == o && Orient2d<Production>(p, axis, v, b, d) == o)
        {
            return true;
        }

        // 直线 vc：a、b 严格在同一侧 σ，d 严格在另一侧（g 的投影在闭的另一侧，且 g 不退化，v 不在对边 cd 上）。
        int ca = Orient2d<Production>(p, axis, v, c, a);
        if (ca != 0 && Orient2d<Production>(p, axis, v, c, b) == ca && Orient2d<Production>(p, axis, v, c, d) == -ca)
        {
            return true;
        }

        // 直线 vd：同上。
        int da = Orient2d<Production>(p, axis, v, d, a);
        return da != 0 && Orient2d<Production>(p, axis, v, d, b) == da && Orient2d<Production>(p, axis, v, d, c) == -da;
    }

    /// <summary>
    /// 不共点的两面：在 f 的主坐标面上，若某面的一条边所在直线把该面放在闭的一侧（第三点严格在该侧）、另一面三点严格在另一侧，
    /// 两投影不交，故两闭三角形不交。返回真即不相交；返回假时不下结论。
    /// </summary>
    private static bool Separated(double[] p, int a, int b, int c, int d, int e, int f)
    {
        int axis = DominantAxis(p, a, b, c);
        return EdgeSeparates(p, axis, a, b, c, d, e, f) || EdgeSeparates(p, axis, b, c, a, d, e, f) || EdgeSeparates(p, axis, c, a, b, d, e, f)
            || EdgeSeparates(p, axis, d, e, f, a, b, c) || EdgeSeparates(p, axis, e, f, d, a, b, c) || EdgeSeparates(p, axis, f, d, e, a, b, c);
    }

    private static bool EdgeSeparates(double[] p, int axis, int u, int v, int w, int x, int y, int z)
    {
        int o = Orient2d<Production>(p, axis, u, v, w);
        return o != 0 && Orient2d<Production>(p, axis, u, v, x) == -o && Orient2d<Production>(p, axis, u, v, y) == -o
            && Orient2d<Production>(p, axis, u, v, z) == -o;
    }

    /// <summary>三角形 abc 法线（浮点）绝对值最大的分量所在轴，投影时去掉它。只影响选哪个坐标面，判定本身精确。</summary>
    private static int DominantAxis(double[] p, int a, int b, int c)
    {
        double ux = p[b * 3] - p[a * 3], uy = p[(b * 3) + 1] - p[(a * 3) + 1], uz = p[(b * 3) + 2] - p[(a * 3) + 2];
        double vx = p[c * 3] - p[a * 3], vy = p[(c * 3) + 1] - p[(a * 3) + 1], vz = p[(c * 3) + 2] - p[(a * 3) + 2];
        double nx = Math.Abs((uy * vz) - (uz * vy)), ny = Math.Abs((uz * vx) - (ux * vz)), nz = Math.Abs((ux * vy) - (uy * vx));
        return nz >= nx && nz >= ny ? 2 : ny >= nx ? 1 : 0;
    }

    // ---------------------------------------------------------------- 三维相交（闭集，三角形非退化）

    private static bool TriangleSegment<TMode>(double[] p, int a, int b, int c, int s, int q)
        where TMode : struct, IMode
    {
        int os = Orient3d<TMode>(p, a, b, c, s), oq = Orient3d<TMode>(p, a, b, c, q);
        if ((os > 0 && oq > 0) || (os < 0 && oq < 0))
        {
            return false;
        }

        if (os == 0 && oq == 0)
        {
            int axis = Projection<TMode>(p, a, b, c);
            return SegmentTriangle2<TMode>(p, axis, s, q, a, b, c);
        }

        // 线 sq 穿过（或端点落在）平面：交点在闭三角形内当且仅当三个有向体积不异号。
        int s1 = Orient3d<TMode>(p, s, q, a, b), s2 = Orient3d<TMode>(p, s, q, b, c), s3 = Orient3d<TMode>(p, s, q, c, a);
        return !((s1 > 0 || s2 > 0 || s3 > 0) && (s1 < 0 || s2 < 0 || s3 < 0));
    }

    private static bool TriangleTriangle<TMode>(double[] p, int a, int b, int c, int d, int e, int f)
        where TMode : struct, IMode
    {
        int d0 = Orient3d<TMode>(p, a, b, c, d), d1 = Orient3d<TMode>(p, a, b, c, e), d2 = Orient3d<TMode>(p, a, b, c, f);
        if ((d0 > 0 && d1 > 0 && d2 > 0) || (d0 < 0 && d1 < 0 && d2 < 0))
        {
            return false;
        }

        if (d0 == 0 && d1 == 0 && d2 == 0)
        {
            int axis = Projection<TMode>(p, a, b, c);
            return SegmentTriangle2<TMode>(p, axis, d, e, a, b, c) || SegmentTriangle2<TMode>(p, axis, e, f, a, b, c) || SegmentTriangle2<TMode>(p, axis, f, d, a, b, c)
                || Inside2<TMode>(p, axis, a, d, e, f);
        }

        int e0 = Orient3d<TMode>(p, d, e, f, a), e1 = Orient3d<TMode>(p, d, e, f, b), e2 = Orient3d<TMode>(p, d, e, f, c);
        if ((e0 > 0 && e1 > 0 && e2 > 0) || (e0 < 0 && e1 < 0 && e2 < 0))
        {
            return false;
        }

        // 非共面的两闭三角形相交时，交线段的端点在某一面的边上：查六条边。
        return TriangleSegment<TMode>(p, a, b, c, d, e) || TriangleSegment<TMode>(p, a, b, c, e, f) || TriangleSegment<TMode>(p, a, b, c, f, d)
            || TriangleSegment<TMode>(p, d, e, f, a, b) || TriangleSegment<TMode>(p, d, e, f, b, c) || TriangleSegment<TMode>(p, d, e, f, c, a);
    }

    /// <summary>CGAL <c>coplanar_orientation(u, v, r, s) == POSITIVE</c>：u、v、s 不共线，且 r、s 在直线 uv 同侧。</summary>
    private static bool CoplanarSameSide<TMode>(double[] p, int u, int v, int r, int s)
        where TMode : struct, IMode
    {
        int axis = Projection<TMode>(p, u, v, r);
        int o1 = Orient2d<TMode>(p, axis, u, v, r), o2 = Orient2d<TMode>(p, axis, u, v, s);
        return o2 != 0 && o1 == o2;
    }

    // ---------------------------------------------------------------- 共面：投影到坐标面上判

    /// <summary>选去掉的坐标轴：三角形 abc 投影后非退化的第一个（0 = 去 x，1 = 去 y，2 = 去 z）。</summary>
    private static int Projection<TMode>(double[] p, int a, int b, int c)
        where TMode : struct, IMode
    {
        for (int axis = 2; axis >= 0; axis--)
        {
            if (Orient2d<TMode>(p, axis, a, b, c) != 0)
            {
                return axis;
            }
        }

        return 2;
    }

    private static bool SegmentTriangle2<TMode>(double[] p, int axis, int s, int q, int a, int b, int c)
        where TMode : struct, IMode =>
        Inside2<TMode>(p, axis, s, a, b, c) || Inside2<TMode>(p, axis, q, a, b, c)
        || Segments2<TMode>(p, axis, s, q, a, b) || Segments2<TMode>(p, axis, s, q, b, c) || Segments2<TMode>(p, axis, s, q, c, a);

    /// <summary>点 x 在闭三角形 abc 内（abc 投影非退化）。</summary>
    private static bool Inside2<TMode>(double[] p, int axis, int x, int a, int b, int c)
        where TMode : struct, IMode
    {
        int o1 = Orient2d<TMode>(p, axis, a, b, x), o2 = Orient2d<TMode>(p, axis, b, c, x), o3 = Orient2d<TMode>(p, axis, c, a, x);
        return !((o1 > 0 || o2 > 0 || o3 > 0) && (o1 < 0 || o2 < 0 || o3 < 0));
    }

    /// <summary>两闭线段相交（含共线重叠与端点接触）。</summary>
    private static bool Segments2<TMode>(double[] p, int axis, int a, int b, int c, int d)
        where TMode : struct, IMode
    {
        int o1 = Orient2d<TMode>(p, axis, a, b, c), o2 = Orient2d<TMode>(p, axis, a, b, d);
        int o3 = Orient2d<TMode>(p, axis, c, d, a), o4 = Orient2d<TMode>(p, axis, c, d, b);
        if (o1 * o2 < 0 && o3 * o4 < 0)
        {
            return true;
        }

        return (o1 == 0 && Between(p, axis, a, b, c)) || (o2 == 0 && Between(p, axis, a, b, d))
            || (o3 == 0 && Between(p, axis, c, d, a)) || (o4 == 0 && Between(p, axis, c, d, b));
    }

    /// <summary>与 ab 共线的 x 落在闭线段 ab 上（按投影坐标比较，精确）。</summary>
    private static bool Between(double[] p, int axis, int a, int b, int x)
    {
        (int i, int j) = Axes(axis);
        return Math.Min(p[(a * 3) + i], p[(b * 3) + i]) <= p[(x * 3) + i] && p[(x * 3) + i] <= Math.Max(p[(a * 3) + i], p[(b * 3) + i])
            && Math.Min(p[(a * 3) + j], p[(b * 3) + j]) <= p[(x * 3) + j] && p[(x * 3) + j] <= Math.Max(p[(a * 3) + j], p[(b * 3) + j]);
    }

    private static (int, int) Axes(int axis) => axis switch
    {
        0 => (1, 2),
        1 => (2, 0),
        _ => (0, 1),
    };

    // ---------------------------------------------------------------- 精确谓词

    private static bool Collinear<TMode>(double[] p, int a, int b, int c)
        where TMode : struct, IMode =>
        Orient2d<TMode>(p, 0, a, b, c) == 0 && Orient2d<TMode>(p, 1, a, b, c) == 0 && Orient2d<TMode>(p, 2, a, b, c) == 0;

    /// <summary>投影到去掉 <paramref name="axis"/> 的坐标面上的 orient2d 符号（测试入口）。</summary>
    internal static int Orient2dOf<TMode>(double[] p, int axis, int a, int b, int c)
        where TMode : struct, IMode => Orient2d<TMode>(p, axis, a, b, c);

    /// <summary>orient3d 符号（测试入口）。</summary>
    internal static int Orient3dOf<TMode>(double[] p, int a, int b, int c, int d)
        where TMode : struct, IMode => Orient3d<TMode>(p, a, b, c, d);

    /// <summary>投影到去掉 <paramref name="axis"/> 的坐标面上的 orient2d 符号（Shewchuk 误差界过滤，不定时精确）。</summary>
    private static int Orient2d<TMode>(double[] p, int axis, int a, int b, int c)
        where TMode : struct, IMode
    {
        (int i, int j) = Axes(axis);
        double ax = p[(a * 3) + i], ay = p[(a * 3) + j], bx = p[(b * 3) + i], by = p[(b * 3) + j], cx = p[(c * 3) + i], cy = p[(c * 3) + j];
        if ((ax == cx && bx == cx) || (ay == cy && by == cy))
        {
            return 0; // 一列差全为零：行列式恰为零
        }

        double l = (ax - cx) * (by - cy), r = (ay - cy) * (bx - cx);
        double det = l - r;
        double bound = 3.3306690738754716e-16 * (Math.Abs(l) + Math.Abs(r));
        if (det > bound || -det > bound)
        {
            return Math.Sign(det);
        }

        if (!TMode.Reference && Orient2dExpansion(ax, ay, bx, by, cx, cy, out int sign))
        {
            return sign;
        }

        return Orient2dBig(ax, ay, bx, by, cx, cy);
    }

    /// <summary>orient3d 符号：d 相对平面 abc 的一侧（Shewchuk 误差界过滤，不定时精确）。</summary>
    private static int Orient3d<TMode>(double[] p, int a, int b, int c, int d)
        where TMode : struct, IMode
    {
        double adx = p[a * 3] - p[d * 3], ady = p[(a * 3) + 1] - p[(d * 3) + 1], adz = p[(a * 3) + 2] - p[(d * 3) + 2];
        double bdx = p[b * 3] - p[d * 3], bdy = p[(b * 3) + 1] - p[(d * 3) + 1], bdz = p[(b * 3) + 2] - p[(d * 3) + 2];
        double cdx = p[c * 3] - p[d * 3], cdy = p[(c * 3) + 1] - p[(d * 3) + 1], cdz = p[(c * 3) + 2] - p[(d * 3) + 2];
        if ((adx == 0 && bdx == 0 && cdx == 0) || (ady == 0 && bdy == 0 && cdy == 0) || (adz == 0 && bdz == 0 && cdz == 0))
        {
            return 0; // 一列差全为零（差为精确值时恰为零才相等）：行列式恰为零
        }

        double bdxcdy = bdx * cdy, cdxbdy = cdx * bdy, cdxady = cdx * ady, adxcdy = adx * cdy, adxbdy = adx * bdy, bdxady = bdx * ady;
        double det = (adz * (bdxcdy - cdxbdy)) + (bdz * (cdxady - adxcdy)) + (cdz * (adxbdy - bdxady));
        double permanent = ((Math.Abs(bdxcdy) + Math.Abs(cdxbdy)) * Math.Abs(adz)) + ((Math.Abs(cdxady) + Math.Abs(adxcdy)) * Math.Abs(bdz))
            + ((Math.Abs(adxbdy) + Math.Abs(bdxady)) * Math.Abs(cdz));
        double bound = 7.7715611723761027e-16 * permanent;
        if (det > bound || -det > bound)
        {
            return Math.Sign(det);
        }

        if (!TMode.Reference && Orient3dExpansion(p, a, b, c, d, out int sign))
        {
            return sign;
        }

        return Orient3dBig(p, a, b, c, d);
    }

    // ---------------------------------------------------------------- 双精度展开式（Shewchuk 1997：Two-Sum、Two-Product、Grow-Expansion）
    //
    // 精确性：差 x − y 用 Two-Diff 求出舍入误差，误差非零（差不精确）即不用本路径；精确的差两两、三三相乘用 FMA 的 Two-Product 拆成
    // 双精度项之和（无上下溢时精确，下面要求非零差的量级在 2^−250 … 2^250 内保证）；各项依次用 Grow-Expansion 累加：从空展开式起，每次
    // 加入任意双精度数，结果仍是按量级递增、互不重叠的展开式且和精确（Shewchuk 定理 10），故最高位非零项的符号即行列式的符号。

    private const double TinyDiff = 5.5626846462680035e-76; // 2^−250
    private const double HugeDiff = 1.8092513943330656e+75; // 2^250

    /// <summary>a − b 精确时给出差。</summary>
    private static bool ExactDiff(double a, double b, out double x)
    {
        x = a - b;
        double bv = a - x, av = x + bv, br = bv - b, ar = a - av;
        if (ar + br != 0)
        {
            return false;
        }

        double m = Math.Abs(x);
        return x == 0 || (m >= TinyDiff && m <= HugeDiff);
    }

    /// <summary>Shewchuk Grow-Expansion（去零）：把 b 精确加入展开式 e[0..n)，返回新长度。</summary>
    private static int Grow(Span<double> e, int n, double b)
    {
        double q = b;
        int hn = 0;
        for (int i = 0; i < n; i++)
        {
            double enow = e[i];
            double x = q + enow;
            double bv = x - q, av = x - bv, br = enow - bv, ar = q - av;
            double hh = ar + br;
            q = x;
            if (hh != 0)
            {
                e[hn++] = hh;
            }
        }

        if (q != 0)
        {
            e[hn++] = q;
        }

        return hn;
    }

    /// <summary>把 x·y·z（三个精确的双精度数）精确加入展开式。</summary>
    private static int AddProduct3(Span<double> e, int n, double x, double y, double z)
    {
        double xy = x * y;
        double xyErr = Math.FusedMultiplyAdd(x, y, -xy);
        double hi = xy * z;
        n = Grow(e, n, Math.FusedMultiplyAdd(xy, z, -hi));
        n = Grow(e, n, hi);
        if (xyErr != 0)
        {
            double lo = xyErr * z;
            n = Grow(e, n, Math.FusedMultiplyAdd(xyErr, z, -lo));
            n = Grow(e, n, lo);
        }

        return n;
    }

    private static int Sign(ReadOnlySpan<double> e, int n) => n == 0 ? 0 : Math.Sign(e[n - 1]);

    private static bool Orient2dExpansion(double ax, double ay, double bx, double by, double cx, double cy, out int sign)
    {
        sign = 0;
        if (!ExactDiff(ax, cx, out double acx) || !ExactDiff(ay, cy, out double acy) || !ExactDiff(bx, cx, out double bcx) || !ExactDiff(by, cy, out double bcy))
        {
            return false;
        }

        Span<double> e = stackalloc double[8];
        double l = acx * bcy, r = acy * bcx;
        int n = Grow(e, 0, Math.FusedMultiplyAdd(acx, bcy, -l));
        n = Grow(e, n, l);
        n = Grow(e, n, -Math.FusedMultiplyAdd(acy, bcx, -r));
        n = Grow(e, n, -r);
        sign = Sign(e, n);
        return true;
    }

    private static bool Orient3dExpansion(double[] p, int a, int b, int c, int d, out int sign)
    {
        sign = 0;
        if (!ExactDiff(p[a * 3], p[d * 3], out double adx) || !ExactDiff(p[(a * 3) + 1], p[(d * 3) + 1], out double ady) || !ExactDiff(p[(a * 3) + 2], p[(d * 3) + 2], out double adz)
            || !ExactDiff(p[b * 3], p[d * 3], out double bdx) || !ExactDiff(p[(b * 3) + 1], p[(d * 3) + 1], out double bdy) || !ExactDiff(p[(b * 3) + 2], p[(d * 3) + 2], out double bdz)
            || !ExactDiff(p[c * 3], p[d * 3], out double cdx) || !ExactDiff(p[(c * 3) + 1], p[(d * 3) + 1], out double cdy) || !ExactDiff(p[(c * 3) + 2], p[(d * 3) + 2], out double cdz))
        {
            return false;
        }

        // det = adz(bdx·cdy − cdx·bdy) + bdz(cdx·ady − adx·cdy) + cdz(adx·bdy − bdx·ady)，六项各 ≤ 4 个分量，展开式 ≤ 24 项。
        Span<double> e = stackalloc double[32];
        int n = 0;
        n = AddProduct3(e, n, adz, bdx, cdy);
        n = AddProduct3(e, n, -adz, cdx, bdy);
        n = AddProduct3(e, n, bdz, cdx, ady);
        n = AddProduct3(e, n, -bdz, adx, cdy);
        n = AddProduct3(e, n, cdz, adx, bdy);
        n = AddProduct3(e, n, -cdz, bdx, ady);
        sign = Sign(e, n);
        return true;
    }

    // ---- BigInteger（差不精确时的后备） ----

    private static int Orient2dBig(double ax, double ay, double bx, double by, double cx, double cy)
    {
        BigInteger[] v = Exact([ax, ay, bx, by, cx, cy]);
        BigInteger e = ((v[0] - v[4]) * (v[3] - v[5])) - ((v[1] - v[5]) * (v[2] - v[4]));
        return e.Sign;
    }

    private static int Orient3dBig(double[] p, int a, int b, int c, int d)
    {
        BigInteger[] v = Exact([
            p[a * 3], p[(a * 3) + 1], p[(a * 3) + 2], p[b * 3], p[(b * 3) + 1], p[(b * 3) + 2],
            p[c * 3], p[(c * 3) + 1], p[(c * 3) + 2], p[d * 3], p[(d * 3) + 1], p[(d * 3) + 2]]);
        BigInteger x1 = v[0] - v[9], y1 = v[1] - v[10], z1 = v[2] - v[11];
        BigInteger x2 = v[3] - v[9], y2 = v[4] - v[10], z2 = v[5] - v[11];
        BigInteger x3 = v[6] - v[9], y3 = v[7] - v[10], z3 = v[8] - v[11];
        BigInteger e = (z1 * ((x2 * y3) - (x3 * y2))) + (z2 * ((x3 * y1) - (x1 * y3))) + (z3 * ((x1 * y2) - (x2 * y1)));
        return e.Sign;
    }

    /// <summary>有限 double 组按公共最小指数化成精确整数（同一比例，不影响符号）。</summary>
    private static BigInteger[] Exact(ReadOnlySpan<double> values)
    {
        int minExp = int.MaxValue;
        Span<long> mant = stackalloc long[values.Length];
        Span<int> exps = stackalloc int[values.Length];
        Span<bool> neg = stackalloc bool[values.Length];
        for (int i = 0; i < values.Length; i++)
        {
            Numerics.LengthConversion.Decompose(values[i], out neg[i], out mant[i], out exps[i]);
            if (mant[i] != 0)
            {
                minExp = Math.Min(minExp, exps[i]);
            }
        }

        var r = new BigInteger[values.Length];
        for (int i = 0; i < values.Length; i++)
        {
            BigInteger m = mant[i] == 0 ? BigInteger.Zero : new BigInteger(mant[i]) << (exps[i] - minExp);
            r[i] = neg[i] ? -m : m;
        }

        return r;
    }
}
