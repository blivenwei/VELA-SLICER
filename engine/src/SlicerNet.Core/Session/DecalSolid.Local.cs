using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Paint;
using SlicerNet.Core.Walls.Seams;

namespace SlicerNet.Core.Session;

/// <summary>
/// 局部计算：用宿主记忆里已有的射线结构（<see cref="SeamVisibility.Bvh"/>）按字形范围查出候选面，候选面按原来的面序号升序交给原来的逐面判定代码。
/// 粗筛只求超集：节点判定只会多收不会少收，原判定对多收的面得出与全扫描相同的“跳过”，所以派生零件与全扫描逐面相同。
/// 思路同 Orca <c>its_cut_AoI</c>“先按关注区取子集、再在子集上精确切割”。
/// </summary>
internal static partial class DecalSolid
{
    /// <summary>薄壁候选面的“半径内有没有面”查询：全扫描为 <see cref="TriangleSetAlias"/>，局部为 <see cref="LocalWalls"/>。</summary>
    private abstract class WallQuery
    {
        /// <summary>没有一个面通过候选面过滤器。</summary>
        public abstract bool IsEmpty { get; }

        /// <summary>有通过过滤器的面到点 (x, y, z) 的距离平方 &lt; radius²。</summary>
        public abstract bool AnyWithin(double x, double y, double z, double radius);
    }

    /// <summary>
    /// 局部路径的宿主索引：宿主记忆、它的射线结构与不进树的面（每次派生新建一个，只读引用宿主记忆）。
    /// 查询中每 4096 个节点、收完时、去重与归并每 65536 项、逐面扫描每 65536 面各有一个取消检查点：透视下跨眼平面的节点一律下探，候选可能接近整个宿主。
    /// </summary>
    private sealed class LocalIndex(HostMemo memo, SeamVisibility.Bvh tree, int[] untreed, CancellationToken cancel)
    {
        /// <summary>入选面候选查询的检查点名。</summary>
        public const string SelectStage = "local-select";

        /// <summary>遮挡候选查询的检查点名。</summary>
        public const string OcclusionStage = "local-occlusion";

        /// <summary>
        /// 入选面的候选：投影（卡片坐标）与窗口 [x0, x1] × [y0, y1] 相交的节点里的面，并上不进树的面；焊合面序号升序、不重复。
        /// 射线结构与入选面用同一批焊合坐标，节点盒（含建树的外扩）包住三角形，判定是上界；另加相对 1e-6 的余量吸收换算的舍入。
        /// </summary>
        public int[] SelectFaces(DecalFrame frame, double x0, double y0, double x1, double y1)
        {
            var faces = new List<int>();
            Collect(faces, SelectStage, (minX, minY, minZ, maxX, maxY, maxZ) => Meets(frame.Card, minX, minY, minZ, maxX, maxY, maxZ, 0, x0, y0, x1, y1));
            faces.AddRange(untreed);
            Checkpoint(SelectStage, cancel);
            return SortedUnique(faces, SelectStage);
        }

        /// <summary>
        /// 遮挡网格的候选：图形坐标窗口 <paramref name="window"/>，节点盒先在物体坐标里各向外扩 <see cref="HostMemo.Slack"/>（两种坐标的差），
        /// 窗口按节点像的包围盒外扩 1e-9·(1 + 最大绝对值)（覆盖原代码逐面的 <c>pad</c>）再加 1e-6 的余量。并上不进树的面与焊合后退化的原始三角形，
        /// 按（零件, 原面）升序、不重复。
        /// </summary>
        public List<(int Part, int Facet)> OcclusionFaces(DecalFrame frame, (double MinX, double MinY, double MaxX, double MaxY) window)
        {
            var faces = new List<int>();
            double e = memo.Slack;
            Collect(faces, OcclusionStage, (minX, minY, minZ, maxX, maxY, maxZ) => Meets(frame.Graphic, minX, minY, minZ, maxX, maxY, maxZ, e, window.MinX, window.MinY, window.MaxX, window.MaxY));
            faces.AddRange(untreed);
            Checkpoint(OcclusionStage, cancel);
            int[] welded = SortedUnique(faces, OcclusionStage);

            // 焊合面序号按（零件, 原面）升序（BuildHost 逐零件逐面追加），与 Dropped 归并。
            (int Part, int Facet)[] dropped = memo.Dropped;
            var result = new List<(int Part, int Facet)>(welded.Length + dropped.Length);
            int i = 0, j = 0;
            while (i < welded.Length || j < dropped.Length)
            {
                if (((i + j) & 0xFFFF) == 0xFFFF)
                {
                    Checkpoint(OcclusionStage, cancel);
                }

                (int, int)? w = i < welded.Length ? (memo.Part[welded[i]], memo.Facet[welded[i]]) : null;
                if (w is { } wv && (j >= dropped.Length || wv.CompareTo(dropped[j]) < 0))
                {
                    result.Add(wv);
                    i++;
                }
                else
                {
                    result.Add(dropped[j]);
                    j++;
                }
            }

            return result;
        }

        /// <summary>薄壁候选面查询；<paramref name="covered"/> 在这里取快照（之后覆盖标记还会改，原 <c>WallSet</c> 也是在此刻取面）。</summary>
        public LocalWalls Walls(bool[] covered, DecalVec dir) => new LocalWalls(memo, tree, untreed, (bool[])covered.Clone(), dir, cancel);

        /// <summary>深度优先取判定为真的节点里的全部面（叶内全收）。</summary>
        private void Collect(List<int> faces, string stage, Func<double, double, double, double, double, double, bool> visit)
        {
            if (tree.IsEmpty)
            {
                return;
            }

            var stack = new Stack<int>();
            stack.Push(0);
            int visited = 0;
            while (stack.Count > 0)
            {
                if ((++visited & 0xFFF) == 0)
                {
                    Checkpoint(stage, cancel);
                }

                int node = stack.Pop();
                tree.NodeBox(node, out double minX, out double minY, out double minZ, out double maxX, out double maxY, out double maxZ);
                if (!visit(minX, minY, minZ, maxX, maxY, maxZ))
                {
                    continue;
                }

                int left = tree.NodeLeft(node);
                if (left >= 0)
                {
                    stack.Push(left + 1);
                    stack.Push(left);
                    continue;
                }

                (int start, int count) = tree.NodeSlots(node);
                for (int slot = start; slot < start + count; slot++)
                {
                    faces.Add(tree.SlotTriangle(slot));
                }
            }
        }

        private delegate bool Projector(double x, double y, double z, out double px, out double py);

        /// <summary>
        /// 节点判定：盒（各向外扩 <paramref name="grow"/>）的 8 个角按投影换到窗口坐标，有任一角不能投影（透视下在眼平面上或后方）时一律下探；
        /// 否则取 8 个角像的包围盒（平行投影是仿射的，透视投影下盒在眼前方的开半空间内，像是角像的凸包），外扩余量后与窗口相交（含边界）即下探。
        /// 坐标出现 NaN 时比较为假，同样下探。
        /// </summary>
        private static bool Meets(Projector project, double minX, double minY, double minZ, double maxX, double maxY, double maxZ, double grow, double x0, double y0, double x1, double y1)
        {
            double bx0 = double.PositiveInfinity, by0 = double.PositiveInfinity, bx1 = double.NegativeInfinity, by1 = double.NegativeInfinity;
            for (int k = 0; k < 8; k++)
            {
                double x = (k & 1) == 0 ? minX - grow : maxX + grow;
                double y = (k & 2) == 0 ? minY - grow : maxY + grow;
                double z = (k & 4) == 0 ? minZ - grow : maxZ + grow;
                if (!project(x, y, z, out double px, out double py) || !double.IsFinite(px) || !double.IsFinite(py))
                {
                    return true;
                }

                bx0 = Math.Min(bx0, px);
                by0 = Math.Min(by0, py);
                bx1 = Math.Max(bx1, px);
                by1 = Math.Max(by1, py);
            }

            double big = Math.Max(Math.Max(Math.Abs(bx0), Math.Abs(bx1)), Math.Max(Math.Abs(by0), Math.Abs(by1)));
            double m = (1e-9 * (1 + big)) + (1e-6 * (1 + big));
            return !(bx1 + m < x0 || bx0 - m > x1 || by1 + m < y0 || by0 - m > y1);
        }

        /// <summary>升序、不重复：按宿主面数的标记表逐面收（不用排序，每 65536 项一个取消检查点）。</summary>
        private int[] SortedUnique(List<int> faces, string stage)
        {
            var mark = new bool[memo.Faces.Length / 3];
            for (int k = 0; k < faces.Count; k++)
            {
                if ((k & 0xFFFF) == 0xFFFF)
                {
                    Checkpoint(stage, cancel);
                }

                mark[faces[k]] = true;
            }

            var r = new List<int>(faces.Count);
            for (int f = 0; f < mark.Length; f++)
            {
                if ((f & 0xFFFF) == 0xFFFF)
                {
                    Checkpoint(stage, cancel);
                }

                if (mark[f])
                {
                    r.Add(f);
                }
            }

            return [.. r];
        }
    }

    /// <summary>
    /// 局部薄壁候选面：不建 <c>TriangleSet</c>，在宿主射线结构上做半径查询，逐面过滤器与 <c>Ctx.WallSet</c> 同一判据（已覆盖的、法线长度不大于 0 的、(n·d)/len &gt; 0.5 的跳过）。
    /// 距离用与 <see cref="SeamPaint.TriangleSet"/> 同一个函数与同样的焊合坐标、同样的 &lt; r² 比较；树的形状只影响遍历次序，结果不变。不进树的面逐个查。
    /// </summary>
    private sealed class LocalWalls : WallQuery
    {
        private readonly HostMemo _memo;
        private readonly SeamVisibility.Bvh _tree;
        private readonly int[] _untreed;
        private readonly bool[] _covered;
        private readonly DecalVec _dir;
        private readonly byte[] _pass; // 0 未判、1 通过、2 不通过
        private readonly bool _empty;
        private readonly Stack<int> _stack = new();
        private readonly CancellationToken _cancel;

        public LocalWalls(HostMemo memo, SeamVisibility.Bvh tree, int[] untreed, bool[] covered, DecalVec dir, CancellationToken cancel)
        {
            _memo = memo;
            _tree = tree;
            _untreed = untreed;
            _covered = covered;
            _dir = dir;
            _cancel = cancel;
            _pass = new byte[memo.Faces.Length / 3];

            // 有没有任何一个面通过过滤器：逐面找到第一个就停（封闭宿主总有背向的面，通常几步就停）。
            _empty = true;
            for (int f = 0; f < _pass.Length; f++)
            {
                if ((f & 0xFFFF) == 0xFFFF)
                {
                    Checkpoint("cover-split", cancel);
                }

                if (Pass(f))
                {
                    _empty = false;
                    break;
                }
            }
        }

        public override bool IsEmpty => _empty;

        public override bool AnyWithin(double x, double y, double z, double radius)
        {
            if (_empty)
            {
                return false;
            }

            double r2 = radius * radius;
            int visited = 0; // 每 4096 个节点 / 面查一次取消
            if (!_tree.IsEmpty)
            {
                _stack.Clear();
                _stack.Push(0);
                while (_stack.Count > 0)
                {
                    if ((++visited & 0xFFF) == 0)
                    {
                        _cancel.ThrowIfCancellationRequested();
                    }

                    int node = _stack.Pop();
                    _tree.NodeBox(node, out double minX, out double minY, out double minZ, out double maxX, out double maxY, out double maxZ);
                    double dx = Math.Max(Math.Max(minX - x, 0), x - maxX);
                    double dy = Math.Max(Math.Max(minY - y, 0), y - maxY);
                    double dz = Math.Max(Math.Max(minZ - z, 0), z - maxZ);
                    if ((dx * dx) + (dy * dy) + (dz * dz) >= r2)
                    {
                        continue;
                    }

                    int left = _tree.NodeLeft(node);
                    if (left >= 0)
                    {
                        _stack.Push(left + 1);
                        _stack.Push(left);
                        continue;
                    }

                    (int start, int count) = _tree.NodeSlots(node);
                    for (int slot = start; slot < start + count; slot++)
                    {
                        int f = _tree.SlotTriangle(slot);
                        if (Pass(f) && Dist2(f, x, y, z) < r2)
                        {
                            return true;
                        }
                    }
                }
            }

            foreach (int f in _untreed)
            {
                if ((++visited & 0xFFF) == 0)
                {
                    _cancel.ThrowIfCancellationRequested();
                }

                if (Pass(f) && Dist2(f, x, y, z) < r2)
                {
                    return true;
                }
            }

            return false;
        }

        private bool Pass(int f)
        {
            byte known = _pass[f];
            if (known != 0)
            {
                return known == 1;
            }

            bool pass;
            if (_covered[f])
            {
                pass = false;
            }
            else
            {
                double[] normal = _memo.Normal;
                double nx = normal[3 * f], ny = normal[(3 * f) + 1], nz = normal[(3 * f) + 2];
                double len = Math.Sqrt((nx * nx) + (ny * ny) + (nz * nz));
                pass = !(!(len > 0) || ((nx * _dir.X) + (ny * _dir.Y) + (nz * _dir.Z)) / len > 0.5);
            }

            _pass[f] = pass ? (byte)1 : (byte)2;
            return pass;
        }

        private double Dist2(int f, double px, double py, double pz)
        {
            int[] faces = _memo.Faces;
            double[] xyz = _memo.Xyz;
            int a = 3 * faces[3 * f], b = 3 * faces[(3 * f) + 1], c = 3 * faces[(3 * f) + 2];
            return SeamPaint.TriangleSet.TriangleDist2(xyz[a], xyz[a + 1], xyz[a + 2], xyz[b], xyz[b + 1], xyz[b + 2], xyz[c], xyz[c + 1], xyz[c + 2], px, py, pz);
        }
    }
}
