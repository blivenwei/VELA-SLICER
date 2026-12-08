using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Infill;

/// <summary>自适应立方 / 支撑立方的八叉树〔Lix 3bd21e04 `Fill/FillAdaptive.cpp`，读码后自写〕。坐标为 mm（binary64）；建完后立方体中心转回世界系。只读：建好后可被多个线程同时出线。</summary>
internal sealed class AdaptiveOctree
{
    private const double Eps = 1e-4;

    /// <summary>子立方体的方向（各轴 ±1），次序即子号。</summary>
    private static readonly (int X, int Y, int Z)[] ChildDirs =
    [
        (-1, -1, -1), (1, -1, -1), (-1, 1, -1), (1, 1, -1),
        (-1, -1, 1), (1, -1, 1), (-1, 1, 1), (1, 1, 1),
    ];

    /// <summary>三族线的子立方体遍历次序（使一条线按单调次序离散，可 O(1) 延长）。</summary>
    private static readonly int[][] Traversal =
    [
        [2, 3, 0, 1, 6, 7, 4, 5],
        [4, 0, 6, 2, 5, 1, 7, 3],
        [1, 5, 0, 4, 3, 7, 2, 6],
    ];

    /// <summary>三族线的方向角（与 <see cref="Traversal"/> 对应）。</summary>
    private static readonly double[] FamilyAngles = [0.0, 2.0 * Math.PI / 3.0, -(2.0 * Math.PI) / 3.0];

    /// <summary>八叉树系 → 世界系：Rz(π/6)·Ry(215.264°)·Rx(5π/4)。</summary>
    internal static readonly double[,] ToWorld = Mul(Mul(Rot(2, Math.PI / 6.0), Rot(1, 215.264 * Math.PI / 180.0)), Rot(0, 5.0 * Math.PI / 4.0));

    /// <summary>世界系 → 八叉树系：Rx(−5π/4)·Ry(−215.264°)·Rz(−π/6)。</summary>
    internal static readonly double[,] ToOctree = Mul(Mul(Rot(0, -5.0 * Math.PI / 4.0), Rot(1, -(215.264 * Math.PI / 180.0))), Rot(2, -(Math.PI / 6.0)));

    private readonly Level[] _levels;
    private readonly Cube _root;

    private AdaptiveOctree(Level[] levels, Cube root)
    {
        _levels = levels;
        _root = root;
    }

    /// <summary>立方体级的尺寸（mm）：边长、高（立起后）、面对角、出线的 z 距与 xy 距。</summary>
    private readonly record struct Level(double Edge, double Height, double Diagonal, double LineZ, double LineXy)
    {
        public static Level Of(double edge) => new(edge, edge * Math.Sqrt(3), edge * Math.Sqrt(2), edge / Math.Sqrt(3), edge / Math.Sqrt(6));
    }

    private sealed class Cube(double x, double y, double z)
    {
        public double X = x;
        public double Y = y;
        public double Z = z;
        public readonly Cube?[] Children = new Cube?[8];
    }

    /// <summary>
    /// 建树（原版 build_octree）。<paramref name="mesh"/> 为八叉树系中的网格三角形（每 3 个点一个三角形，已按原版存成单精度后再转 binary64）；
    /// <paramref name="overhangs"/> 为八叉树系中的内部桥候选三角形（binary64）。<paramref name="supportOnly"/> 时网格只插入朝上的三角形。
    /// </summary>
    public static AdaptiveOctree Build(IReadOnlyList<Vec3> mesh, IReadOnlyList<Vec3> overhangs, double lineSpacing, bool supportOnly, System.Threading.CancellationToken ct)
    {
        // 包围盒与中心照原版按单精度顶点求（BoundingBox3Base<Vec3f>），中心再转 binary64。
        float minX = float.MaxValue, minY = float.MaxValue, minZ = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue, maxZ = float.MinValue;
        foreach (Vec3 v in mesh)
        {
            minX = Math.Min(minX, (float)v.X);
            minY = Math.Min(minY, (float)v.Y);
            minZ = Math.Min(minZ, (float)v.Z);
            maxX = Math.Max(maxX, (float)v.X);
            maxY = Math.Max(maxY, (float)v.Y);
            maxZ = Math.Max(maxZ, (float)v.Z);
        }

        double cx = (minX + maxX) * 0.5f, cy = (minY + maxY) * 0.5f, cz = (minZ + maxZ) * 0.5f;
        double maxEdge = Math.Max(maxX - minX, Math.Max(maxY - minY, maxZ - minZ));
        Level[] levels = Levels(maxEdge, lineSpacing);
        var root = new Cube(cx, cy, cz);
        var tree = new AdaptiveOctree(levels, root);
        if (levels.Length > 1)
        {
            double half = 0.5 * levels[^1].Edge;
            var rootBox = new Box(cx - half, cy - half, cz - half, cx + half, cy + half, cz + half);
            int maxDepth = levels.Length - 1;
            Vec3 up = supportOnly ? Apply(ToOctree, new Vec3(0, 0, 1)) : default;
            for (int i = 0; i + 2 < mesh.Count; i += 3)
            {
                ct.ThrowIfCancellationRequested();
                if (!supportOnly || FacesUp(mesh[i], mesh[i + 1], mesh[i + 2], up))
                {
                    tree.Insert(mesh[i], mesh[i + 1], mesh[i + 2], root, rootBox, maxDepth);
                }
            }

            for (int i = 0; i + 2 < overhangs.Count; i += 3)
            {
                ct.ThrowIfCancellationRequested();
                tree.Insert(overhangs[i], overhangs[i + 1], overhangs[i + 2], root, rootBox, maxDepth);
            }

            ToWorldFrame(root);
        }

        return tree;
    }

    /// <summary>立方体级：边长自 2 × 线距起逐级翻倍，到超过最大边 + ε 为止；只有一级时再加一级（原版 make_cubes_properties）。</summary>
    private static Level[] Levels(double maxEdge, double lineSpacing)
    {
        maxEdge += Eps;
        var list = new List<Level>();
        for (double edge = lineSpacing * 2.0; ; edge *= 2.0)
        {
            list.Add(Level.Of(edge));
            if (edge > maxEdge)
            {
                break;
            }
        }

        if (list.Count == 1)
        {
            list.Add(Level.Of(list[0].Edge * 2.0));
        }

        return [.. list];
    }

    /// <summary>朝上：法向 (b − a) × (c − b) 与竖直向量的点积 &gt; 0.707·|n|（原版 is_overhang_triangle）。</summary>
    private static bool FacesUp(Vec3 a, Vec3 b, Vec3 c, Vec3 up)
    {
        Vec3 n = Cross(b - a, c - b);
        return Dot(n, up) > 0.707 * Math.Sqrt(Dot(n, n));
    }

    private void Insert(Vec3 a, Vec3 b, Vec3 c, Cube cube, Box box, int depth)
    {
        depth--;
        double childHalf = _levels[depth].Edge / 2.0;
        for (int i = 0; i < 8; i++)
        {
            (int dx, int dy, int dz) = ChildDirs[i];

            // 子立方体包围盒外扩 ε（宁可多分，不漏三角形）。
            var childBox = new Box(
                dx < 0 ? box.MinX : cube.X - Eps, dy < 0 ? box.MinY : cube.Y - Eps, dz < 0 ? box.MinZ : cube.Z - Eps,
                dx < 0 ? cube.X + Eps : box.MaxX, dy < 0 ? cube.Y + Eps : box.MaxY, dz < 0 ? cube.Z + Eps : box.MaxZ);
            if (!TriangleTouchesBox(a, b, c, childBox))
            {
                continue;
            }

            Cube child = cube.Children[i] ??= new Cube(cube.X + (dx * childHalf), cube.Y + (dy * childHalf), cube.Z + (dz * childHalf));
            if (depth > 0)
            {
                Insert(a, b, c, child, childBox, depth);
            }
        }
    }

    private static void ToWorldFrame(Cube cube)
    {
        Vec3 w = Apply(ToWorld, new Vec3(cube.X, cube.Y, cube.Z));
        cube.X = w.X;
        cube.Y = w.Y;
        cube.Z = w.Z;
        foreach (Cube? child in cube.Children)
        {
            if (child is not null)
            {
                ToWorldFrame(child);
            }
        }
    }

    /// <summary>三角形与轴对齐盒是否相交：分离轴测试。比较的开闭照原版：包围盒只相切、三角形所在平面只相切时判不相交；9 个叉积轴上投影区间只相切时判相交。</summary>
    internal static bool TriangleTouchesBox(Vec3 a, Vec3 b, Vec3 c, Box box)
    {
        double tMinX = Math.Min(a.X, Math.Min(b.X, c.X)), tMaxX = Math.Max(a.X, Math.Max(b.X, c.X));
        double tMinY = Math.Min(a.Y, Math.Min(b.Y, c.Y)), tMaxY = Math.Max(a.Y, Math.Max(b.Y, c.Y));
        double tMinZ = Math.Min(a.Z, Math.Min(b.Z, c.Z)), tMaxZ = Math.Max(a.Z, Math.Max(b.Z, c.Z));
        if (tMinX >= box.MaxX || tMaxX <= box.MinX || tMinY >= box.MaxY || tMaxY <= box.MinY || tMinZ >= box.MaxZ || tMaxZ <= box.MinZ)
        {
            return false;
        }

        var center = new Vec3((box.MinX + box.MaxX) * 0.5, (box.MinY + box.MaxY) * 0.5, (box.MinZ + box.MaxZ) * 0.5);
        var h = new Vec3(box.MaxX - center.X, box.MaxY - center.Y, box.MaxZ - center.Z);
        Vec3 e0 = b - a, e1 = c - a, e2 = c - b;
        Vec3 pa = a - center, pb = b - center, pc = c - center;

        // 三角形所在平面。
        Vec3 n = Cross(e0, e1);
        double s = Dot(n, pa);
        double r = Math.Abs((h.X * Math.Abs(n.X)) + (h.Y * Math.Abs(n.Y)) + (h.Z * Math.Abs(n.Z)));
        if (Math.Abs(s) >= r)
        {
            return false;
        }

        // 坐标轴 × 各边：每条边上两个端点投影相同，只需另一端与它各取一次（e0 取 a、c；e1 取 a、b；e2 取 a、b）。
        Vec3 ae0 = Abs(e0), ae1 = Abs(e1), ae2 = Abs(e2);
        return !(SeparatedX(e0, ae0, pa, pc, h) || SeparatedX(e1, ae1, pa, pb, h) || SeparatedX(e2, ae2, pa, pb, h)
            || SeparatedY(e0, ae0, pa, pc, h) || SeparatedY(e1, ae1, pa, pb, h) || SeparatedY(e2, ae2, pa, pb, h)
            || SeparatedZ(e0, ae0, pa, pc, h) || SeparatedZ(e1, ae1, pa, pb, h) || SeparatedZ(e2, ae2, pa, pb, h));
    }

    // 轴 = 坐标轴 × 边 t；两个投影 d1、d2 的中点 m 与半宽 |m − d1| 构成区间，与盒的半宽 r 构成的区间严格分离时分离。
    private static bool Separated(double d1, double d2, double r)
    {
        double m = (d1 + d2) * 0.5;
        return r + Math.Abs(m - d1) < Math.Abs(m);
    }

    private static bool SeparatedX(Vec3 t, Vec3 at, Vec3 p, Vec3 q, Vec3 h) =>
        Separated((t.Y * p.Z) - (t.Z * p.Y), (t.Y * q.Z) - (t.Z * q.Y), Math.Abs((h.Y * at.Z) + (h.Z * at.Y)));

    private static bool SeparatedY(Vec3 t, Vec3 at, Vec3 p, Vec3 q, Vec3 h) =>
        Separated((t.Z * p.X) - (t.X * p.Z), (t.Z * q.X) - (t.X * q.Z), Math.Abs((h.X * at.Z) + (h.Z * at.X)));

    private static bool SeparatedZ(Vec3 t, Vec3 at, Vec3 p, Vec3 q, Vec3 h) =>
        Separated((t.X * p.Y) - (t.Y * p.X), (t.X * q.Y) - (t.Y * q.X), Math.Abs((h.Y * at.X) + (h.X * at.Y)));

    /// <summary>层顶 <paramref name="z"/>（mm）处的三族线（原版 generate_infill_lines_recursive）：各族全部输出段，再接各墙地址上未输出的末段，端点按原版 Point::new_scale 向零截断到 nm。</summary>
    public List<Point2[]> Lines(double z)
    {
        var result = new List<Point2[]>();
        int slots = (1 << _levels.Length) - 1;
        for (int f = 0; f < 3; f++)
        {
            var ctx = new LineContext(z, Traversal[f], Math.Cos(FamilyAngles[f]), Math.Sin(FamilyAngles[f]), slots);
            Walk(ctx, _root, 0, _levels.Length - 1);
            foreach ((Point2 A, Point2 B) l in ctx.Output)
            {
                result.Add([l.A, l.B]);
            }

            foreach ((Point2 A, Point2 B)? l in ctx.Open)
            {
                if (l is { } open)
                {
                    result.Add([open.A, open.B]);
                }
            }
        }

        return result;
    }

    private sealed class LineContext(double z, int[] order, double cos, double sin, int slots)
    {
        public readonly double Z = z;
        public readonly int[] Order = order;
        public readonly double Cos = cos;
        public readonly double Sin = sin;

        /// <summary>按墙地址的正在延长的段；null 为未用。</summary>
        public readonly (Point2 A, Point2 B)?[] Open = new (Point2, Point2)?[slots];
        public readonly List<(Point2 A, Point2 B)> Output = [];
    }

    private void Walk(LineContext ctx, Cube cube, int address, int depth)
    {
        Level lv = _levels[depth];
        double dz = ctx.Z - cube.Z;
        double adz = Math.Abs(dz);
        if (adz > lv.Height / 2.0)
        {
            return;
        }

        if (adz < lv.LineZ)
        {
            // 本立方体的一段墙线（相对中心），按族角旋转后平移到中心。
            double zd = lv.LineZ;
            double fx = 0.5 * lv.Diagonal * (zd - adz) / zd;
            double fy = lv.LineXy - ((zd + dz) / Math.Sqrt(2.0));
            Point2 from = Scale((ctx.Cos * fx) - (ctx.Sin * fy) + cube.X, (ctx.Sin * fx) + (ctx.Cos * fy) + cube.Y);
            Point2 to = Scale((ctx.Cos * -fx) - (ctx.Sin * fy) + cube.X, (ctx.Sin * -fx) + (ctx.Cos * fy) + cube.Y);
            if (ctx.Open[address] is not { } last)
            {
                ctx.Open[address] = (from, to);
            }
            else if (Math.Max(Math.Abs(from.X - last.B.X), Math.Abs(from.Y - last.B.Y)) > 1000)
            {
                ctx.Output.Add(last);
                ctx.Open[address] = (from, to);
            }
            else
            {
                ctx.Open[address] = (last.A, to);
            }
        }

        int child = (address * 2) + 1;
        for (int k = 0; k < 8; k++)
        {
            if (cube.Children[ctx.Order[k]] is { } c)
            {
                Walk(ctx, c, child, depth - 1);
            }

            if (k == 3)
            {
                child++;
            }
        }
    }

    private static Point2 Scale(double x, double y) => new((long)(x / 0.000001), (long)(y / 0.000001));

    internal readonly record struct Box(double MinX, double MinY, double MinZ, double MaxX, double MaxY, double MaxZ);

    internal readonly record struct Vec3(double X, double Y, double Z)
    {
        public static Vec3 operator -(Vec3 p, Vec3 q) => new(p.X - q.X, p.Y - q.Y, p.Z - q.Z);
    }

    private static Vec3 Cross(Vec3 p, Vec3 q) => new((p.Y * q.Z) - (p.Z * q.Y), (p.Z * q.X) - (p.X * q.Z), (p.X * q.Y) - (p.Y * q.X));

    private static double Dot(Vec3 p, Vec3 q) => (p.X * q.X) + (p.Y * q.Y) + (p.Z * q.Z);

    private static Vec3 Abs(Vec3 p) => new(Math.Abs(p.X), Math.Abs(p.Y), Math.Abs(p.Z));

    internal static Vec3 Apply(double[,] m, Vec3 v) => new(
        (m[0, 0] * v.X) + (m[0, 1] * v.Y) + (m[0, 2] * v.Z),
        (m[1, 0] * v.X) + (m[1, 1] * v.Y) + (m[1, 2] * v.Z),
        (m[2, 0] * v.X) + (m[2, 1] * v.Y) + (m[2, 2] * v.Z));

    private static double[,] Rot(int axis, double angle)
    {
        double c = Math.Cos(angle), s = Math.Sin(angle);
        return axis switch
        {
            0 => new double[,] { { 1, 0, 0 }, { 0, c, -s }, { 0, s, c } },
            1 => new double[,] { { c, 0, s }, { 0, 1, 0 }, { -s, 0, c } },
            _ => new double[,] { { c, -s, 0 }, { s, c, 0 }, { 0, 0, 1 } },
        };
    }

    private static double[,] Mul(double[,] p, double[,] q)
    {
        var r = new double[3, 3];
        for (int i = 0; i < 3; i++)
        {
            for (int j = 0; j < 3; j++)
            {
                r[i, j] = (p[i, 0] * q[0, j]) + (p[i, 1] * q[1, j]) + (p[i, 2] * q[2, j]);
            }
        }

        return r;
    }
}
