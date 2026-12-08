using System;
using System.Collections.Generic;
using System.Numerics;

namespace SlicerNet.Core.Text;

/// <summary>表面切割用的三角半边网格：替代原版 <c>CGAL::Surface_mesh&lt;Epick::Point_3&gt;</c>（CutSurface.cpp 的 <c>CutMesh</c>）中用到的部分。只有三角形、只增不删。点为
/// double（同 Epick）。</summary>
/// <remarks>
/// 编号约定（与 Surface_mesh 对得上的部分）：
/// <list type="bullet">
/// <item>面 f 的三个顶点按 <see cref="AddFace"/> 的参数次序存放；半边 3f + k 从第 k 个顶点指向第 k + 1 个。</item>
/// <item><see cref="Halfedge(int)"/>(f) = 3f + 2（v2 → v0）：Surface_mesh::add_face 最后 <c>set_halfedge(f, h[n−1])</c>，
/// 所以 <c>vertices_around_face(halfedge(f))</c> 依次是 v0, v1, v2，<c>next</c> 依次是 3f, 3f + 1。</item>
/// <item>边按首次出现（建它的面）编号，<see cref="EdgeHalfedge"/> 为建它的那个面上的半边（Surface_mesh::new_edge 的 h0）。</item>
/// <item>边界：对边不存在时 <see cref="Opposite"/> 为 −1（Surface_mesh 有边界半边，但原版代码只用来判"无面"，两者等价）。</item>
/// </list>
/// <see cref="AddFace"/> 照 Surface_mesh::add_face 的两条拒绝规则：某顶点已在内部（不在边界上）、或某条有向边已有面——
/// 返回 −1，面不加（原版 to_cgal 忽略返回值，等于静默丢面）。Surface_mesh 在"半边重连找不到空隙"时的第三种拒绝未实现（只出现于非流形扇）。
/// </remarks>
internal sealed class CutMesh
{
    private readonly List<double> _points = [];
    private readonly List<int> _faces = [];
    private readonly List<int> _opposite = [];
    private readonly List<int> _halfedgeEdge = [];
    private readonly List<int> _edgeHalfedge = [];
    private readonly Dictionary<long, int> _directed = [];
    private readonly List<int> _vertexFaceCount = [];
    private readonly List<int> _vertexBorderEdges = [];

    public int VertexCount => _points.Count / 3;

    public int FaceCount => _faces.Count / 3;

    public int EdgeCount => _edgeHalfedge.Count;

    public bool IsEmpty => VertexCount == 0;

    /// <summary>顶点坐标（xyz 平铺，只读视图）。</summary>
    public IReadOnlyList<double> Points => _points;

    public int AddVertex(double x, double y, double z)
    {
        _points.Add(x);
        _points.Add(y);
        _points.Add(z);
        _vertexFaceCount.Add(0);
        _vertexBorderEdges.Add(0);
        return VertexCount - 1;
    }

    public int AddVertex(Vec3d p) => AddVertex(p.X, p.Y, p.Z);

    public Vec3d Point(int v) => new(_points[v * 3], _points[(v * 3) + 1], _points[(v * 3) + 2]);

    /// <summary>add_face(v0, v1, v2)；拒绝时返回 −1（见类说明）。</summary>
    public int AddFace(int v0, int v1, int v2)
    {
        if (v0 == v1 || v1 == v2 || v2 == v0)
        {
            return -1;
        }

        Span<int> v = [v0, v1, v2];
        for (int k = 0; k < 3; k++)
        {
            // complex vertex：顶点不在边界上（有面而无边界边）
            if (_vertexFaceCount[v[k]] > 0 && _vertexBorderEdges[v[k]] == 0)
            {
                return -1;
            }

            // complex edge：同向半边已属于某个面
            if (_directed.ContainsKey(Key(v[k], v[(k + 1) % 3])))
            {
                return -1;
            }
        }

        int f = FaceCount;
        _faces.Add(v0);
        _faces.Add(v1);
        _faces.Add(v2);
        for (int k = 0; k < 3; k++)
        {
            int h = (3 * f) + k;
            int a = v[k], b = v[(k + 1) % 3];
            _directed[Key(a, b)] = h;
            if (_directed.TryGetValue(Key(b, a), out int o))
            {
                _opposite.Add(o);
                _opposite[o] = h;
                _halfedgeEdge.Add(_halfedgeEdge[o]);
                _vertexBorderEdges[a]--;
                _vertexBorderEdges[b]--;
            }
            else
            {
                _opposite.Add(-1);
                _halfedgeEdge.Add(_edgeHalfedge.Count);
                _edgeHalfedge.Add(h);
                _vertexBorderEdges[a]++;
                _vertexBorderEdges[b]++;
            }
        }

        _vertexFaceCount[v0]++;
        _vertexFaceCount[v1]++;
        _vertexFaceCount[v2]++;
        return f;
    }

    public int FaceVertex(int f, int k) => _faces[(3 * f) + k];

    public static int Halfedge(int f) => (3 * f) + 2;

    public static int Next(int h) => (h % 3) == 2 ? h - 2 : h + 1;

    public int Source(int h) => _faces[h];

    public int Target(int h) => _faces[Next(h)];

    public int Opposite(int h) => _opposite[h];

    public static int Face(int h) => h / 3;

    public int Edge(int h) => _halfedgeEdge[h];

    public int EdgeHalfedge(int e) => _edgeHalfedge[e];

    /// <summary>有向边 (a → b) 所在半边；没有时 −1。</summary>
    public int FindHalfedge(int a, int b) => _directed.TryGetValue(Key(a, b), out int h) ? h : -1;

    /// <summary>每顶点的关联面（升序）。</summary>
    public List<int>[] VertexFaces()
    {
        var r = new List<int>[VertexCount];
        for (int i = 0; i < r.Length; i++)
        {
            r[i] = [];
        }

        for (int f = 0; f < FaceCount; f++)
        {
            r[_faces[3 * f]].Add(f);
            r[_faces[(3 * f) + 1]].Add(f);
            r[_faces[(3 * f) + 2]].Add(f);
        }

        return r;
    }

    /// <summary>顶点与三角形下标拷成 mcut 输入（double xyz、uint 三元组）。</summary>
    public (double[] Vertices, uint[] Faces) ToArrays()
    {
        var f = new uint[_faces.Count];
        for (int i = 0; i < f.Length; i++)
        {
            f[i] = (uint)_faces[i];
        }

        return ([.. _points], f);
    }

    /// <summary>三角形下标（int 三元组拷贝）。</summary>
    public int[] TriangleArray() => [.. _faces];

    private static long Key(int a, int b) => ((long)a << 32) | (uint)b;
}

internal readonly record struct BoundingBoxf3(Vec3d Min, Vec3d Max)
{
    public bool Intersects(BoundingBoxf3 o) =>
        Min.X < o.Max.X && Max.X > o.Min.X && Min.Y < o.Max.Y && Max.Y > o.Min.Y && Min.Z < o.Max.Z && Max.Z > o.Min.Z;
}

/// <summary>
/// 表面切割用的几何谓词与距离。<see cref="Orientation"/> 为精确谓词（原版 Epick 核：区间过滤加精确算术），
/// 这里先用双精度带误差界判符号，不定时用 BigInteger 精确算（同 Mesh/Boolean/SelfIntersection 的做法）。
/// </summary>
internal static class CutGeom
{
    public static int Orientation(Vec3d p, Vec3d q, Vec3d r, Vec3d s) => SignDet(q, p, r, p, s, p);

    public static int SignDet(Vec3d a1, Vec3d b1, Vec3d a2, Vec3d b2, Vec3d a3, Vec3d b3)
    {
        double x1 = a1.X - b1.X, y1 = a1.Y - b1.Y, z1 = a1.Z - b1.Z;
        double x2 = a2.X - b2.X, y2 = a2.Y - b2.Y, z2 = a2.Z - b2.Z;
        double x3 = a3.X - b3.X, y3 = a3.Y - b3.Y, z3 = a3.Z - b3.Z;
        double m1 = (y2 * z3) - (y3 * z2), m2 = (y3 * z1) - (y1 * z3), m3 = (y1 * z2) - (y2 * z1);
        double det = (x1 * m1) + (x2 * m2) + (x3 * m3);
        double perm = (Math.Abs(x1) * (Math.Abs(y2 * z3) + Math.Abs(y3 * z2)))
            + (Math.Abs(x2) * (Math.Abs(y3 * z1) + Math.Abs(y1 * z3)))
            + (Math.Abs(x3) * (Math.Abs(y1 * z2) + Math.Abs(y2 * z1)));

        // 差值各带 1 ulp 舍入，再乘三次、加两次：相对界取 1e-14 足够宽（不定时转精确，宽一点只是多走精确路径）。
        double bound = 1e-14 * perm;
        if (det > bound || -det > bound)
        {
            return Math.Sign(det);
        }

        BigInteger[] v = Exact([a1.X, a1.Y, a1.Z, b1.X, b1.Y, b1.Z, a2.X, a2.Y, a2.Z, b2.X, b2.Y, b2.Z, a3.X, a3.Y, a3.Z, b3.X, b3.Y, b3.Z]);
        BigInteger ex1 = v[0] - v[3], ey1 = v[1] - v[4], ez1 = v[2] - v[5];
        BigInteger ex2 = v[6] - v[9], ey2 = v[7] - v[10], ez2 = v[8] - v[11];
        BigInteger ex3 = v[12] - v[15], ey3 = v[13] - v[16], ez3 = v[14] - v[17];
        BigInteger e = (ex1 * ((ey2 * ez3) - (ey3 * ez2))) + (ex2 * ((ey3 * ez1) - (ey1 * ez3))) + (ex3 * ((ey1 * ez2) - (ey2 * ez1)));
        return e.Sign;
    }

    /// <summary>
    /// CGAL::do_intersect(Ray_3(a, b), Triangle_3)（闭集，含边与顶点）。射线与三角形共面时用双精度二维判断（原版精确；此情形只在退化输入出现）。
    /// </summary>
    public static bool RayHitsTriangle(Vec3d a, Vec3d b, Vec3d t0, Vec3d t1, Vec3d t2)
    {
        int sa = Orientation(t0, t1, t2, a);
        int sd = SignDet(t1, t0, t2, t0, b, a); // n · (b − a)
        if (sa == 0 && sd == 0)
        {
            return CoplanarRayTriangle(a, b, t0, t1, t2);
        }

        if (sa != 0 && sd != -sa)
        {
            return false; // 射线背离平面或与平面平行
        }

        // 直线 ab 穿过闭三角形：三个 orientation(a, b, ti, tj) 同号（允许为零）
        int o1 = Orientation(a, b, t0, t1);
        int o2 = Orientation(a, b, t1, t2);
        int o3 = Orientation(a, b, t2, t0);
        bool nonNeg = o1 >= 0 && o2 >= 0 && o3 >= 0;
        bool nonPos = o1 <= 0 && o2 <= 0 && o3 <= 0;
        return nonNeg || nonPos;
    }

    private static bool CoplanarRayTriangle(Vec3d a, Vec3d b, Vec3d t0, Vec3d t1, Vec3d t2)
    {
        Vec3d n = Cross(Sub(t1, t0), Sub(t2, t0));
        int axis = Math.Abs(n.X) > Math.Abs(n.Y) ? (Math.Abs(n.X) > Math.Abs(n.Z) ? 0 : 2) : (Math.Abs(n.Y) > Math.Abs(n.Z) ? 1 : 2);
        (double ax, double ay) = Drop(a, axis);
        (double bx, double by) = Drop(b, axis);
        (double px, double py) = Drop(t0, axis);
        (double qx, double qy) = Drop(t1, axis);
        (double rx, double ry) = Drop(t2, axis);
        double c1 = Cross2(px, py, qx, qy, ax, ay), c2 = Cross2(qx, qy, rx, ry, ax, ay), c3 = Cross2(rx, ry, px, py, ax, ay);
        if ((c1 >= 0 && c2 >= 0 && c3 >= 0) || (c1 <= 0 && c2 <= 0 && c3 <= 0))
        {
            return true;
        }

        return RaySegment2(ax, ay, bx, by, px, py, qx, qy) || RaySegment2(ax, ay, bx, by, qx, qy, rx, ry) || RaySegment2(ax, ay, bx, by, rx, ry, px, py);
    }

    private static bool RaySegment2(double ax, double ay, double bx, double by, double px, double py, double qx, double qy)
    {
        double dx = bx - ax, dy = by - ay, ex = qx - px, ey = qy - py;
        double den = (dx * ey) - (dy * ex);
        if (den == 0)
        {
            return false;
        }

        double t = (((px - ax) * ey) - ((py - ay) * ex)) / den;
        double u = (((px - ax) * dy) - ((py - ay) * dx)) / den;
        return t >= 0 && u >= 0 && u <= 1;
    }

    private static double Cross2(double ax, double ay, double bx, double by, double cx, double cy) => ((bx - ax) * (cy - ay)) - ((by - ay) * (cx - ax));

    private static (double, double) Drop(Vec3d p, int axis) => axis switch
    {
        0 => (p.Y, p.Z),
        1 => (p.Z, p.X),
        _ => (p.X, p.Y),
    };

    /// <summary>点到线段的距离平方。</summary>
    public static double SegmentDistanceSq(Vec3d p, Vec3d a, Vec3d b)
    {
        Vec3d ab = Sub(b, a), ap = Sub(p, a);
        double l2 = Dot(ab, ab);
        double t = l2 > 0 ? Math.Clamp(Dot(ap, ab) / l2, 0.0, 1.0) : 0.0;
        Vec3d c = new(a.X + (t * ab.X), a.Y + (t * ab.Y), a.Z + (t * ab.Z));
        Vec3d d = Sub(p, c);
        return Dot(d, d);
    }

    public static double TriangleDistanceSq(Vec3d p, Vec3d a, Vec3d b, Vec3d c)
    {
        Vec3d ab = Sub(b, a), ac = Sub(c, a), ap = Sub(p, a);
        double d1 = Dot(ab, ap), d2 = Dot(ac, ap);
        if (d1 <= 0 && d2 <= 0)
        {
            return Dot(ap, ap);
        }

        Vec3d bp = Sub(p, b);
        double d3 = Dot(ab, bp), d4 = Dot(ac, bp);
        if (d3 >= 0 && d4 <= d3)
        {
            return Dot(bp, bp);
        }

        double vc = (d1 * d4) - (d3 * d2);
        if (vc <= 0 && d1 >= 0 && d3 <= 0)
        {
            return SegmentDistanceSq(p, a, b);
        }

        Vec3d cp = Sub(p, c);
        double d5 = Dot(ab, cp), d6 = Dot(ac, cp);
        if (d6 >= 0 && d5 <= d6)
        {
            return Dot(cp, cp);
        }

        double vb = (d5 * d2) - (d1 * d6);
        if (vb <= 0 && d2 >= 0 && d6 <= 0)
        {
            return SegmentDistanceSq(p, a, c);
        }

        double va = (d3 * d6) - (d5 * d4);
        if (va <= 0 && (d4 - d3) >= 0 && (d5 - d6) >= 0)
        {
            return SegmentDistanceSq(p, b, c);
        }

        double denom = 1.0 / (va + vb + vc);
        double v = vb * denom, w = vc * denom;
        Vec3d q = new(a.X + (ab.X * v) + (ac.X * w), a.Y + (ab.Y * v) + (ac.Y * w), a.Z + (ab.Z * v) + (ac.Z * w));
        Vec3d d = Sub(p, q);
        return Dot(d, d);
    }

    public static Vec3d Sub(Vec3d a, Vec3d b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);

    public static double Dot(Vec3d a, Vec3d b) => (a.X * b.X) + (a.Y * b.Y) + (a.Z * b.Z);

    public static Vec3d Cross(Vec3d a, Vec3d b) => new((a.Y * b.Z) - (a.Z * b.Y), (a.Z * b.X) - (a.X * b.Z), (a.X * b.Y) - (a.Y * b.X));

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

/// <summary>
/// 图元包围盒的静态树（按最长轴中位数二分，叶不超过 8 个）：最近图元查询（分支定界）与包围盒相交查询。
/// 替代原版 CGAL::AABB_tree 在这里的用途；结果与遍历次序无关（距离相同时取序号小者）。
/// </summary>
internal sealed class PrimitiveTree
{
    private const int Leaf = 8;
    private readonly double[] _box; // 每图元 6 个：min xyz, max xyz
    private readonly int[] _order;
    private readonly List<(double[] Box, int Lo, int Hi, int Left, int Right)> _nodes = [];

    public PrimitiveTree(double[] boxes)
    {
        _box = boxes;
        _order = new int[boxes.Length / 6];
        for (int i = 0; i < _order.Length; i++)
        {
            _order[i] = i;
        }

        if (_order.Length > 0)
        {
            Build(0, _order.Length);
        }
    }

    public bool IsEmpty => _order.Length == 0;

    /// <summary>最近图元：<paramref name="distSq"/>(i) 给出点到图元 i 的距离平方；返回 (序号, 距离平方)，空树为 (−1, ∞)。</summary>
    public (int Index, double DistSq) Nearest(Vec3d p, Func<int, double> distSq)
    {
        int best = -1;
        double bestD = double.PositiveInfinity;
        if (_nodes.Count > 0)
        {
            Search(0, p, distSq, ref best, ref bestD);
        }

        return (best, bestD);
    }

    /// <summary>与给定闭包围盒相交的图元（升序）。</summary>
    public void Query(double[] box, List<int> hits)
    {
        if (_nodes.Count > 0)
        {
            QueryNode(0, box, hits);
        }

        SlicerNet.Core.Collections.StableSort.Sort(hits);
    }

    private int Build(int lo, int hi)
    {
        var b = new double[] { double.PositiveInfinity, double.PositiveInfinity, double.PositiveInfinity, double.NegativeInfinity, double.NegativeInfinity, double.NegativeInfinity };
        for (int i = lo; i < hi; i++)
        {
            int f = _order[i];
            for (int k = 0; k < 3; k++)
            {
                b[k] = Math.Min(b[k], _box[(f * 6) + k]);
                b[3 + k] = Math.Max(b[3 + k], _box[(f * 6) + 3 + k]);
            }
        }

        int node = _nodes.Count;
        _nodes.Add((b, lo, hi, -1, -1));
        if (hi - lo <= Leaf)
        {
            return node;
        }

        int axis = 0;
        double ext = b[3] - b[0];
        for (int k = 1; k < 3; k++)
        {
            if (b[3 + k] - b[k] > ext)
            {
                ext = b[3 + k] - b[k];
                axis = k;
            }
        }

        int ax = axis;
        SlicerNet.Core.Collections.StableSort.SortBy(_order.AsSpan(lo, hi - lo), f => _box[(f * 6) + ax] + _box[(f * 6) + 3 + ax]);
        int mid = lo + ((hi - lo) / 2);
        int left = Build(lo, mid);
        int right = Build(mid, hi);
        _nodes[node] = (b, lo, hi, left, right);
        return node;
    }

    private void Search(int node, Vec3d p, Func<int, double> distSq, ref int best, ref double bestD)
    {
        (double[] b, int lo, int hi, int left, int right) = _nodes[node];
        if (BoxDistSq(b, p) > bestD)
        {
            return;
        }

        if (left < 0)
        {
            for (int i = lo; i < hi; i++)
            {
                int f = _order[i];
                double d = distSq(f);
                if (d < bestD || (d == bestD && f < best))
                {
                    bestD = d;
                    best = f;
                }
            }

            return;
        }

        double dl = BoxDistSq(_nodes[left].Box, p), dr = BoxDistSq(_nodes[right].Box, p);
        if (dl <= dr)
        {
            Search(left, p, distSq, ref best, ref bestD);
            Search(right, p, distSq, ref best, ref bestD);
        }
        else
        {
            Search(right, p, distSq, ref best, ref bestD);
            Search(left, p, distSq, ref best, ref bestD);
        }
    }

    private void QueryNode(int node, double[] box, List<int> hits)
    {
        (double[] b, int lo, int hi, int left, int right) = _nodes[node];
        if (!Overlap(b, 0, box, 0))
        {
            return;
        }

        if (left < 0)
        {
            for (int i = lo; i < hi; i++)
            {
                if (Overlap(_box, _order[i] * 6, box, 0))
                {
                    hits.Add(_order[i]);
                }
            }

            return;
        }

        QueryNode(left, box, hits);
        QueryNode(right, box, hits);
    }

    private static bool Overlap(double[] a, int ai, double[] b, int bi) =>
        a[ai] <= b[bi + 3] && b[bi] <= a[ai + 3] && a[ai + 1] <= b[bi + 4] && b[bi + 1] <= a[ai + 4] && a[ai + 2] <= b[bi + 5] && b[bi + 2] <= a[ai + 5];

    private static double BoxDistSq(double[] b, Vec3d p)
    {
        double dx = Math.Max(0, Math.Max(b[0] - p.X, p.X - b[3]));
        double dy = Math.Max(0, Math.Max(b[1] - p.Y, p.Y - b[4]));
        double dz = Math.Max(0, Math.Max(b[2] - p.Z, p.Z - b[5]));
        return (dx * dx) + (dy * dy) + (dz * dz);
    }
}
