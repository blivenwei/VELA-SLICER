using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Mesh.Boolean;

/// <summary>
/// 网格自相交判定，照原版 <c>MeshBoolean::cgal::does_self_intersect</c>〔Lix MeshBoolean.cpp；CGAL 5.x
/// Polygon_mesh_processing/self_intersections.h <c>do_faces_intersect</c>、盒子与退化面〕：
/// 有退化（三点共线）的面即算自相交；其余面两两（包围盒相交者）判“真”相交：共边时只在四点共面且两面在共边同侧时算；
/// 共顶点时看各自对边是否碰到另一面；不共点时看两三角形（闭集）是否相交。
/// 谓词精确（原版 Epick 核为过滤的精确谓词）：先用双精度带误差界判符号，不定时用双精度展开式精确算（差不精确时用 BigInteger）。
/// 不共边的面对先在一个坐标面上找分离直线（精确的二维谓词），找到即不相交，免去近共面面对上的三维精确谓词（见
/// <see cref="FacesIntersect{TMode}"/>）。
/// </summary>
internal static partial class SelfIntersection
{
    /// <summary>float 顶点（xyz 连续）与三角形下标上的判定。</summary>
    public static bool DoesSelfIntersect(float[] vertices, int[] triangles)
    {
        ArgumentNullException.ThrowIfNull(vertices);
        ArgumentNullException.ThrowIfNull(triangles);
        var p = new double[vertices.Length];
        for (int i = 0; i < p.Length; i++)
        {
            p[i] = vertices[i];
        }

        return DoesSelfIntersect(p, triangles);
    }

    /// <summary>double 顶点（xyz 连续）与三角形下标上的判定（原版 Epick 网格即 double 点）。</summary>
    public static bool DoesSelfIntersect(double[] p, int[] triangles) => DoesSelfIntersect<Production>(p, triangles);

    /// <summary>
    /// 同 <see cref="DoesSelfIntersect(double[], int[])"/>，但相交的面对 (f, g)（f &lt; g，面序号）若 <paramref name="excused"/> 为真则不算（调用方知道这类相交无害，
    /// 例如贴花零件里覆盖网格两层的柱体重叠）。退化面照样算相交，不经 <paramref name="excused"/>。
    /// </summary>
    public static bool DoesSelfIntersect(double[] p, int[] triangles, Func<int, int, bool>? excused) => DoesSelfIntersect<Production>(p, triangles, excused);

    /// <summary>同 <see cref="DoesSelfIntersect(double[], int[])"/>，<typeparamref name="TMode"/> 选谓词实现（测试用参照实现比对）。</summary>
    internal static bool DoesSelfIntersect<TMode>(double[] p, int[] triangles, Func<int, int, bool>? excused = null)
        where TMode : struct, IMode
    {
        ArgumentNullException.ThrowIfNull(p);
        ArgumentNullException.ThrowIfNull(triangles);
        int faces = triangles.Length / 3;
        var box = new float[faces * 6];
        for (int f = 0; f < faces; f++)
        {
            int a = triangles[f * 3], b = triangles[(f * 3) + 1], c = triangles[(f * 3) + 2];
            if (Collinear<TMode>(p, a, b, c))
            {
                return true;
            }

            FaceBox(p, a, b, c, box, f);
        }

        // 闭包围盒粗筛用包围盒树（原版 box_intersection_d；谓词精确，粗筛方式与面对次序不影响结果）。每对只判一次，按（小面号, 大面号）调用。
        int[] all = new int[faces];
        for (int f = 0; f < faces; f++)
        {
            all[f] = f;
        }

        var tree = new BoxTree(box, all);
        return excused is null
            ? tree.AnyPair((f, g) => FacesIntersect<TMode>(p, triangles, Math.Min(f, g), Math.Max(f, g)))
            : tree.AnyPair((f, g) => FacesIntersect<TMode>(p, triangles, Math.Min(f, g), Math.Max(f, g)) && !excused(Math.Min(f, g), Math.Max(f, g)));
    }

    /// <summary>
    /// 两张网格（double 顶点 xyz 连续）是否有面相交：只比较跨网格的面对，复用本类的精确面对判定（闭集）；两网格不共用顶点。退化（三点共线）的面跳过。
    /// </summary>
    public static bool DoIntersect(double[] a, int[] ta, double[] b, int[] tb)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(ta);
        ArgumentNullException.ThrowIfNull(b);
        ArgumentNullException.ThrowIfNull(tb);
        int na = a.Length / 3, fa = ta.Length / 3, fb = tb.Length / 3;
        var p = new double[a.Length + b.Length];
        Array.Copy(a, p, a.Length);
        Array.Copy(b, 0, p, a.Length, b.Length);
        var t = new int[ta.Length + tb.Length];
        Array.Copy(ta, t, ta.Length);
        for (int i = 0; i < tb.Length; i++)
        {
            t[ta.Length + i] = tb[i] + na;
        }

        int faces = fa + fb;
        var box = new float[faces * 6];
        var bFaces = new List<int>(fb);
        var skip = new bool[faces];
        for (int f = 0; f < faces; f++)
        {
            int x = t[f * 3], y = t[(f * 3) + 1], z = t[(f * 3) + 2];
            skip[f] = Collinear<Production>(p, x, y, z);
            FaceBox(p, x, y, z, box, f);
            if (f >= fa && !skip[f])
            {
                bFaces.Add(f);
            }
        }

        var tree = new BoxTree(box, [.. bFaces]);
        var hits = new List<int>();
        for (int f = 0; f < fa; f++)
        {
            if (skip[f])
            {
                continue;
            }

            hits.Clear();
            tree.Query(f, hits);
            foreach (int g in hits)
            {
                if (FacesIntersect<Production>(p, t, f, g))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>面的闭包围盒，单精度向外取整（只会多出候选面对；包围盒不相交的面对精确判定也必然不相交，结果不变）。</summary>
    private static void FaceBox(double[] p, int a, int b, int c, float[] box, int f)
    {
        for (int k = 0; k < 3; k++)
        {
            box[(f * 6) + k] = Down(Math.Min(p[(a * 3) + k], Math.Min(p[(b * 3) + k], p[(c * 3) + k])));
            box[(f * 6) + 3 + k] = Up(Math.Max(p[(a * 3) + k], Math.Max(p[(b * 3) + k], p[(c * 3) + k])));
        }
    }

    private static float Down(double x)
    {
        float r = (float)x;
        return r > x ? MathF.BitDecrement(r) : r;
    }

    private static float Up(double x)
    {
        float r = (float)x;
        return r < x ? MathF.BitIncrement(r) : r;
    }

    /// <summary>
    /// 面包围盒的静态树：面按包围盒中心的 Morton 码排序（一次排序），按序二分成树，叶不超过 8 个面；节点包围盒自底向上合并。
    /// 树的形状只影响速度：给出全部（单精度外扩的）包围盒相交的面对。
    /// </summary>
    private sealed class BoxTree
    {
        private const int Leaf = 8;
        private readonly float[] box;
        private readonly int[] faces;
        private readonly int count;
        private readonly float[] bounds = [];
        private readonly int[] lo = [], hi = [], left = [];
        private int nodes;
        private int[] stack = new int[128];

        public BoxTree(float[] box, int[] faces)
        {
            this.box = box;
            this.faces = faces;
            count = faces.Length;
            if (count == 0)
            {
                return;
            }

            SortMorton();
            int cap = (2 * ((count / (Leaf / 2)) + 1)) + 1; // 叶至少 Leaf/2 个面（多于 Leaf 才对半分），节点数 < 2·叶数
            bounds = new float[cap * 6];
            lo = new int[cap];
            hi = new int[cap];
            left = new int[cap];
            nodes = 1;
            Fill(0, 0, count);
        }

        /// <summary>
        /// 每对包围盒相交的面（f ≠ g）恰调一次 <paramref name="test"/>；有一次为真即返回真。节点对的双树遍历：(n, n) 拆成两子各自与自身及两子之间，
        /// (a, b) 盒相交时拆面多的一方，两叶时逐对比较。
        /// </summary>
        public bool AnyPair(Func<int, int, bool> test)
        {
            if (nodes == 0)
            {
                return false;
            }

            int top = 0;
            Push(ref top, 0, 0);
            while (top > 0)
            {
                int b = stack[--top], a = stack[--top];
                if (a == b)
                {
                    if (left[a] < 0)
                    {
                        for (int i = lo[a]; i < hi[a]; i++)
                        {
                            int f = faces[i];
                            for (int j = i + 1; j < hi[a]; j++)
                            {
                                int g = faces[j];
                                if (Overlap(box, f * 6, box, g * 6) && test(f, g))
                                {
                                    return true;
                                }
                            }
                        }
                    }
                    else
                    {
                        int l = left[a], r = l + 1;
                        Push(ref top, l, l);
                        Push(ref top, r, r);
                        Push(ref top, l, r);
                    }

                    continue;
                }

                if (!Overlap(bounds, a * 6, bounds, b * 6))
                {
                    continue;
                }

                bool la = left[a] < 0, lb = left[b] < 0;
                if (la && lb)
                {
                    for (int i = lo[a]; i < hi[a]; i++)
                    {
                        int f = faces[i];
                        if (!Overlap(box, f * 6, bounds, b * 6))
                        {
                            continue;
                        }

                        for (int j = lo[b]; j < hi[b]; j++)
                        {
                            int g = faces[j];
                            if (Overlap(box, f * 6, box, g * 6) && test(f, g))
                            {
                                return true;
                            }
                        }
                    }
                }
                else if (la || (!lb && hi[b] - lo[b] > hi[a] - lo[a]))
                {
                    Push(ref top, a, left[b]);
                    Push(ref top, a, left[b] + 1);
                }
                else
                {
                    Push(ref top, left[a], b);
                    Push(ref top, left[a] + 1, b);
                }
            }

            return false;
        }

        /// <summary>与面 f 的包围盒相交的树中面。</summary>
        public void Query(int f, List<int> hits)
        {
            if (nodes == 0)
            {
                return;
            }

            int top = 0;
            stack[top++] = 0;
            while (top > 0)
            {
                int m = stack[--top];
                if (!Overlap(bounds, m * 6, box, f * 6))
                {
                    continue;
                }

                if (left[m] < 0)
                {
                    for (int i = lo[m]; i < hi[m]; i++)
                    {
                        if (Overlap(box, faces[i] * 6, box, f * 6))
                        {
                            hits.Add(faces[i]);
                        }
                    }

                    continue;
                }

                Push(ref top, left[m], left[m] + 1);
            }
        }

        private void Push(ref int top, int x, int y)
        {
            if (top + 2 > stack.Length)
            {
                Array.Resize(ref stack, stack.Length * 2);
            }

            stack[top++] = x;
            stack[top++] = y;
        }

        private void SortMorton()
        {
            Span<float> min = [float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity];
            Span<float> max = [float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity];
            foreach (int f in faces)
            {
                for (int k = 0; k < 3; k++)
                {
                    float c = box[(f * 6) + k] + box[(f * 6) + 3 + k];
                    min[k] = MathF.Min(min[k], c);
                    max[k] = MathF.Max(max[k], c);
                }
            }

            var codes = new ulong[box.Length / 6];
            foreach (int f in faces)
            {
                ulong code = 0;
                for (int k = 0; k < 3; k++)
                {
                    double span = (double)max[k] - min[k];
                    double u = span > 0 ? ((double)box[(f * 6) + k] + box[(f * 6) + 3 + k] - min[k]) / span : 0;
                    ulong q = (ulong)Math.Clamp(u * 2097151.0, 0, 2097151.0); // 21 位；非有限值饱和成 0
                    code |= Spread(q) << k;
                }

                codes[f] = code;
            }

            Collections.StableSort.Sort(faces.AsSpan(), new MortonOrder(codes), new int[count]);
        }

        /// <summary>按 Morton 码、同码按面号：全序，排序结果唯一。</summary>
        private readonly struct MortonOrder(ulong[] codes) : IComparer<int>
        {
            public int Compare(int x, int y)
            {
                int c = codes[x].CompareTo(codes[y]);
                return c != 0 ? c : x.CompareTo(y);
            }
        }

        private static ulong Spread(ulong x)
        {
            x &= 0x1FFFFF;
            x = (x | (x << 32)) & 0x1F00000000FFFFUL;
            x = (x | (x << 16)) & 0x1F0000FF0000FFUL;
            x = (x | (x << 8)) & 0x100F00F00F00F00FUL;
            x = (x | (x << 4)) & 0x10C30C30C30C30C3UL;
            x = (x | (x << 2)) & 0x1249249249249249UL;
            return x;
        }

        /// <summary>节点 [l, h)：两子在数组中相邻（右子 = 左子 + 1），只存左子。</summary>
        private void Fill(int index, int l, int h)
        {
            lo[index] = l;
            hi[index] = h;
            if (h - l <= Leaf)
            {
                left[index] = -1;
                for (int k = 0; k < 3; k++)
                {
                    bounds[(index * 6) + k] = float.PositiveInfinity;
                    bounds[(index * 6) + 3 + k] = float.NegativeInfinity;
                }

                for (int i = l; i < h; i++)
                {
                    int o = faces[i] * 6;
                    for (int k = 0; k < 3; k++)
                    {
                        bounds[(index * 6) + k] = MathF.Min(bounds[(index * 6) + k], box[o + k]);
                        bounds[(index * 6) + 3 + k] = MathF.Max(bounds[(index * 6) + 3 + k], box[o + 3 + k]);
                    }
                }

                return;
            }

            int mid = l + ((h - l) / 2);
            int a = nodes;
            nodes += 2;
            left[index] = a;
            Fill(a, l, mid);
            Fill(a + 1, mid, h);
            for (int k = 0; k < 3; k++)
            {
                bounds[(index * 6) + k] = MathF.Min(bounds[(a * 6) + k], bounds[((a + 1) * 6) + k]);
                bounds[(index * 6) + 3 + k] = MathF.Max(bounds[(a * 6) + 3 + k], bounds[((a + 1) * 6) + 3 + k]);
            }
        }

        private static bool Overlap(float[] a, int ai, float[] b, int bi) =>
            a[ai] <= b[bi + 3] && b[bi] <= a[ai + 3]
            && a[ai + 1] <= b[bi + 4] && b[bi + 1] <= a[ai + 4]
            && a[ai + 2] <= b[bi + 5] && b[bi + 2] <= a[ai + 5];
    }
}
