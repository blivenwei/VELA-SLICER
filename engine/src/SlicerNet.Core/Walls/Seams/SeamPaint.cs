using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Slicing;
using SlicerNet.Core.Slicing.Paint;

namespace SlicerNet.Core.Walls.Seams;

/// <summary>
/// 接缝涂色（<c>paint_seam</c>）的增强 / 阻断面片〔Lix 3bd21e04 `GCode/SeamPlacer.cpp` gather_enforcers_blockers、is_enforced / is_blocked〕：
/// 物体各零件的非严格叶三角形（状态 1 增强、2 阻断）放置后合并，各建一棵包围盒树；点在半径内有任一三角形即为增强 / 阻断。
/// 坐标与可见度网格同一实例局部系（x、y 减局部原点），z 减去所属组的 ZBase，与层的切片高度同一基准（原版物体坐标与 slice_z）。
/// 原版按单精度计算，这里用 binary64。
/// </summary>
internal sealed class SeamPaint
{
    private SeamPaint(TriangleSet enforcers, TriangleSet blockers)
    {
        Enforcers = enforcers;
        Blockers = blockers;
    }

    public TriangleSet Enforcers { get; }

    public TriangleSet Blockers { get; }

    public bool IsEnforced(double x, double y, double z, double radius) => Enforcers.AnyWithin(x, y, z, radius);

    public bool IsBlocked(double x, double y, double z, double radius) => Blockers.AnyWithin(x, y, z, radius);

    /// <summary>本实例全部零件的接缝涂色；没有任何增强 / 阻断三角形时为 null（与未涂色同一路径）。</summary>
    public static SeamPaint? For(PreparedScene? scene, int obj, int inst, long ox, long oy, long zBase)
    {
        if (scene?.OtherPaintSources is not { } sources)
        {
            return null;
        }

        var keys = new List<(int Obj, int Inst, int Part)>();
        foreach ((int Obj, int Inst, int Part) k in sources.Keys)
        {
            if (k.Obj == obj && k.Inst == inst)
            {
                keys.Add(k);
            }
        }

        Collections.StableSort.Sort(keys); // 零件次序（原版按体积次序合并；结果与次序无关）
        var enf = new List<double>();
        var blk = new List<double>();
        foreach ((int Obj, int Inst, int Part) k in keys)
        {
            (Mdl.Part part, Mdl.Instance instance) = sources[k];
            foreach (PaintTriangle t in PaintFrame.Triangles(part, instance, scene.TaskOffset, "paint_seam"))
            {
                List<double>? into = t.State switch { 1 => enf, 2 => blk, _ => null };
                if (into is null)
                {
                    continue;
                }

                foreach (PaintVertex v in (ReadOnlySpan<PaintVertex>)[t.A, t.B, t.C])
                {
                    into.Add((v.X - ox) / 1e6);
                    into.Add((v.Y - oy) / 1e6);
                    into.Add((v.Z - zBase) / 1e6);
                }
            }
        }

        return enf.Count == 0 && blk.Count == 0 ? null : new SeamPaint(new TriangleSet([.. enf]), new TriangleSet([.. blk]));
    }

    /// <summary>
    /// 三角形集合的半径查询〔Lix `AABBTreeIndirect.hpp` is_any_triangle_in_radius〕：
    /// 包围盒树按盒外距离剪枝，叶上求点到三角形的最近点；有平方距离严格小于半径平方者即为真。
    /// </summary>
    internal sealed class TriangleSet
    {
        private const int LeafSize = 4;

        private readonly double[] _xyz;     // 每三角形 9 个数（叶序）
        private readonly double[] _box;     // 每节点 6 个数：min xyz、max xyz
        private readonly int[] _left;       // 内部节点左子（右子 = 左子 + 1）；叶为 −1
        private readonly int[] _start;
        private readonly int[] _count;

        public TriangleSet(double[] xyz)
        {
            int n = xyz.Length / 9;
            int[] order = new int[n];
            for (int i = 0; i < n; i++)
            {
                order[i] = i;
            }

            var box = new List<double>();
            var left = new List<int>();
            var start = new List<int>();
            var count = new List<int>();
            if (n > 0)
            {
                Alloc(box, left, start, count);
                Build(0, xyz, order, 0, n, box, left, start, count);
            }

            _xyz = new double[n * 9];
            for (int i = 0; i < n; i++)
            {
                Array.Copy(xyz, order[i] * 9, _xyz, i * 9, 9);
            }

            _box = [.. box];
            _left = [.. left];
            _start = [.. start];
            _count = [.. count];
        }

        public bool IsEmpty => _left.Length == 0;

        public bool AnyWithin(double x, double y, double z, double radius)
        {
            if (IsEmpty)
            {
                return false;
            }

            double r2 = radius * radius;
            var stack = new Stack<int>();
            stack.Push(0);
            while (stack.Count > 0)
            {
                int node = stack.Pop();
                if (BoxDist2(node, x, y, z) >= r2)
                {
                    continue;
                }

                if (_left[node] < 0)
                {
                    for (int t = _start[node]; t < _start[node] + _count[node]; t++)
                    {
                        if (TriangleDist2(t, x, y, z) < r2)
                        {
                            return true;
                        }
                    }

                    continue;
                }

                stack.Push(_left[node] + 1);
                stack.Push(_left[node]);
            }

            return false;
        }

        private static void Alloc(List<double> box, List<int> left, List<int> start, List<int> count)
        {
            box.AddRange((ReadOnlySpan<double>)[0, 0, 0, 0, 0, 0]);
            left.Add(-1);
            start.Add(0);
            count.Add(0);
        }

        /// <summary>填节点 <paramref name="node"/>（已占位）；内部节点的两个子节点相邻占位后再递归。</summary>
        private static void Build(int node, double[] xyz, int[] order, int from, int to, List<double> box, List<int> left, List<int> start, List<int> count)
        {
            double[] b = [double.PositiveInfinity, double.PositiveInfinity, double.PositiveInfinity, double.NegativeInfinity, double.NegativeInfinity, double.NegativeInfinity];
            for (int i = from; i < to; i++)
            {
                for (int v = 0; v < 3; v++)
                {
                    for (int a = 0; a < 3; a++)
                    {
                        double c = xyz[(order[i] * 9) + (v * 3) + a];
                        b[a] = Math.Min(b[a], c);
                        b[a + 3] = Math.Max(b[a + 3], c);
                    }
                }
            }

            for (int a = 0; a < 6; a++)
            {
                box[(node * 6) + a] = b[a];
            }

            start[node] = from;
            count[node] = to - from;
            if (to - from <= LeafSize)
            {
                return;
            }

            // 按最长轴的重心中位数分（稳定排序，结果确定）。
            int axis = 0;
            for (int a = 1; a < 3; a++)
            {
                if (b[a + 3] - b[a] > b[axis + 3] - b[axis])
                {
                    axis = a;
                }
            }

            Collections.StableSort.SortBy(order.AsSpan(from, to - from), t => xyz[(t * 9) + axis] + xyz[(t * 9) + 3 + axis] + xyz[(t * 9) + 6 + axis]);
            int mid = from + ((to - from) / 2);
            int l = left.Count;
            Alloc(box, left, start, count);
            Alloc(box, left, start, count);
            left[node] = l;
            Build(l, xyz, order, from, mid, box, left, start, count);
            Build(l + 1, xyz, order, mid, to, box, left, start, count);
        }

        private double BoxDist2(int node, double x, double y, double z)
        {
            int o = node * 6;
            double dx = Math.Max(Math.Max(_box[o] - x, 0), x - _box[o + 3]);
            double dy = Math.Max(Math.Max(_box[o + 1] - y, 0), y - _box[o + 4]);
            double dz = Math.Max(Math.Max(_box[o + 2] - z, 0), z - _box[o + 5]);
            return (dx * dx) + (dy * dy) + (dz * dz);
        }

        /// <summary>点到三角形最近点的平方距离（Ericson 区域法）。</summary>
        private double TriangleDist2(int t, double px, double py, double pz)
        {
            int o = t * 9;
            return TriangleDist2(_xyz[o], _xyz[o + 1], _xyz[o + 2], _xyz[o + 3], _xyz[o + 4], _xyz[o + 5], _xyz[o + 6], _xyz[o + 7], _xyz[o + 8], px, py, pz);
        }

        /// <summary>点到三角形 (A, B, C) 最近点的平方距离（同上，按 9 个坐标；贴花的局部薄壁查询与本类共用这一个函数，结果逐位相同）。</summary>
        internal static double TriangleDist2(double ax, double ay, double az, double bx, double by, double bz, double cx, double cy, double cz, double px, double py, double pz)
        {
            double abx = bx - ax, aby = by - ay, abz = bz - az;
            double acx = cx - ax, acy = cy - ay, acz = cz - az;
            double apx = px - ax, apy = py - ay, apz = pz - az;
            double d1 = Dot(abx, aby, abz, apx, apy, apz);
            double d2 = Dot(acx, acy, acz, apx, apy, apz);
            double qx, qy, qz;
            if (d1 <= 0 && d2 <= 0)
            {
                return Dist2(px, py, pz, ax, ay, az);
            }

            double bpx = px - bx, bpy = py - by, bpz = pz - bz;
            double d3 = Dot(abx, aby, abz, bpx, bpy, bpz);
            double d4 = Dot(acx, acy, acz, bpx, bpy, bpz);
            if (d3 >= 0 && d4 <= d3)
            {
                return Dist2(px, py, pz, bx, by, bz);
            }

            double vc = (d1 * d4) - (d3 * d2);
            bool abDistinct = ax != bx || ay != by || az != bz;
            if (abDistinct && vc <= 0 && d1 >= 0 && d3 <= 0)
            {
                double v = d1 / (d1 - d3);
                return Dist2(px, py, pz, ax + (v * abx), ay + (v * aby), az + (v * abz));
            }

            double cpx = px - cx, cpy = py - cy, cpz = pz - cz;
            double d5 = Dot(abx, aby, abz, cpx, cpy, cpz);
            double d6 = Dot(acx, acy, acz, cpx, cpy, cpz);
            if (d6 >= 0 && d5 <= d6)
            {
                return Dist2(px, py, pz, cx, cy, cz);
            }

            double vb = (d5 * d2) - (d1 * d6);
            if (vb <= 0 && d2 >= 0 && d6 <= 0)
            {
                double w = d2 / (d2 - d6);
                return Dist2(px, py, pz, ax + (w * acx), ay + (w * acy), az + (w * acz));
            }

            double va = (d3 * d6) - (d5 * d4);
            if (va <= 0 && (d4 - d3) >= 0 && (d5 - d6) >= 0)
            {
                double w = (d4 - d3) / ((d4 - d3) + (d5 - d6));
                return Dist2(px, py, pz, bx + (w * (cx - bx)), by + (w * (cy - by)), bz + (w * (cz - bz)));
            }

            double denom = 1.0 / (va + vb + vc);
            double vv = vb * denom, ww = vc * denom;
            qx = ax + (abx * vv) + (acx * ww);
            qy = ay + (aby * vv) + (acy * ww);
            qz = az + (abz * vv) + (acz * ww);
            return Dist2(px, py, pz, qx, qy, qz); // 退化三角形得 NaN，比较为假，与原版同
        }

        private static double Dot(double ax, double ay, double az, double bx, double by, double bz) => (ax * bx) + (ay * by) + (az * bz);

        private static double Dist2(double ax, double ay, double az, double bx, double by, double bz)
        {
            double dx = ax - bx, dy = ay - by, dz = az - bz;
            return (dx * dx) + (dy * dy) + (dz * dz);
        }
    }
}
