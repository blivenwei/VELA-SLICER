using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.Spatial;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.Support;

/// <summary>
/// 有机树第 5 步的成形部分〔Lix TreeSupport3D.cpp〕：平滑与避碰、按圆心与半径扫管、按支撑层 Z 切片、根部（底部接触 / 向下补层）、待补顶盖。
/// 按原版阶段级行为自写，不逐函数对照、不翻译代码。
/// <para>
/// 确定性：平滑每次迭代各球只读相邻球的上一迭代位置、只写自己（同原版），并行结果与次序无关；扫管切片按树并行、各写本槽位，
/// 再按树序归并；区域运算经 <see cref="RegionOps"/> 规范输出。结果与线程数无关。
/// </para>
/// <para>
/// 安全：平滑照原版，不另查位移、穿墙或碰撞；扫管切片的每片减去碰撞区，支撑与模型不重叠。
/// </para>
/// </summary>
internal static partial class TreeShaping
{
    /// <summary>一层的成形结果：树身切片之并（未组装）与底部接触。</summary>
    internal sealed record ShapedLayer(PolygonSet Base, PolygonSet BottomContact);

    internal sealed record Shaped(ShapedLayer[] Layers, List<TreeRoof> RecoveredRoofs, int Iterations, int ExtensionLayers);

    internal static Shaped Shape(TreeGrowthResult trees, ModelVolumes v, LayerSet grid, OrganicSupportSettings s, ParallelOptions parallel)
    {
        ArgumentNullException.ThrowIfNull(trees);
        ArgumentNullException.ThrowIfNull(v);
        ArgumentNullException.ThrowIfNull(grid);
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(parallel);
        if (trees.Layers.Count != v.LayerCount || grid.Count != v.LayerCount)
        {
            throw new ArgumentException("trees, model volumes and the layer grid must agree (D-SUP-001 4f)", nameof(trees));
        }

        var w = new Work(trees, v, grid, s, parallel);
        w.Smooth();
        return s.Bambu ? w.DrawBambu() : w.Draw(); // Bambu 版成形（TreeShaping.Bambu.cs）
    }

    internal static PolygonSet RemoveTiny(PolygonSet s)
    {
        if (s.Count == 0)
        {
            return s;
        }

        var keep = new List<Polygon>(s.Count);
        for (int i = 0; i < s.Count; i++)
        {
            if (TreeGeometry.Area(PolygonSet.Create([s[i]])) >= TreeGeometry.TinyAreaNm2)
            {
                keep.Add(s[i]);
            }
        }

        return keep.Count == s.Count ? s : keep.Count == 0 ? PolygonSet.Empty : PolygonSet.Create(keep);
    }

    private sealed partial class Work
    {
        private readonly TreeGrowthResult _t;
        private readonly ModelVolumes _v;
        private readonly LayerSet _grid;
        private readonly OrganicSupportSettings _s;
        private readonly OrganicTreeParameters _p;
        private readonly ParallelOptions _parallel;
        private readonly CancellationToken _ct;
        private readonly GeoWorkspacePool _pool = new();
        private readonly int _n;

        // 扁平节点表：全局下标 = _off[层] + 层内下标。
        private readonly int[] _off;
        private readonly TreeNode[] _node;
        private readonly double[] _x;
        private readonly double[] _y;
        private readonly int[] _child;
        private readonly int[][] _parents;
        private int _iterations;
        private int _extension;

        internal Work(TreeGrowthResult t, ModelVolumes v, LayerSet grid, OrganicSupportSettings s, ParallelOptions parallel)
        {
            _t = t;
            _v = v;
            _grid = grid;
            _s = s;
            _p = s.Tree;
            _parallel = parallel;
            _ct = parallel.CancellationToken;
            _n = v.LayerCount;
            _off = new int[_n + 1];
            for (int l = 0; l < _n; l++)
            {
                _off[l + 1] = _off[l] + t.Layers[l].Nodes.Count;
            }

            int count = _off[_n];
            _node = new TreeNode[count];
            _x = new double[count];
            _y = new double[count];
            _child = new int[count];
            _parents = new int[count][];
            for (int l = 0; l < _n; l++)
            {
                IReadOnlyList<TreeNode> nodes = t.Layers[l].Nodes;
                for (int i = 0; i < nodes.Count; i++)
                {
                    int g = _off[l] + i;
                    TreeNode nd = nodes[i];
                    _node[g] = nd;
                    _x[g] = nd.Position.X;
                    _y[g] = nd.Position.Y;
                    _child[g] = nd.Child >= 0 && l > 0 ? _off[l - 1] + nd.Child : -1;
                    var ps = new int[nd.Parents.Count];
                    for (int k = 0; k < ps.Length; k++)
                    {
                        ps[k] = _off[l + 1] + nd.Parents[k];
                    }

                    _parents[g] = ps;
                }
            }
        }

        private PolygonSet Ops(Func<SupportGeo, PolygonSet> body)
        {
            GeoWorkspace ws = _pool.Rent();
            try
            {
                return body(new SupportGeo(ws, _ct, _v.Clipper1));
            }
            finally
            {
                _pool.Return(ws);
            }
        }

        private double Z(int layer) => _grid[layer].TopNm;

        // ---- 平滑与避碰 ----

        /// <summary>一层的避碰线段（零半径、最小 XY 的碰撞边界，含外部障碍）与区域，惰性建立。</summary>
        private sealed class CollisionLines(PolygonSet area, Point2[] a, Point2[] b, StrTree? tree)
        {
            public readonly PolygonSet Area = area;
            public readonly Point2[] A = a;
            public readonly Point2[] B = b;
            public readonly StrTree? Tree = tree;
        }

        private CollisionLines?[]? _lines;
        private readonly object _linesGate = new();

        private CollisionLines Lines(int layer)
        {
            CollisionLines? c = Volatile.Read(ref _lines![layer]);
            if (c is not null)
            {
                return c;
            }

            // 原版取"不大于 0 的已缓存碰撞"（get_collision_lower_bound_area(layer, 0)，即零半径、最小 XY 的碰撞）；本引擎按确定的量化半径查询。
            PolygonSet area = _v.Collision(0, layer, true);
            var a = new List<Point2>();
            var b = new List<Point2>();
            for (int i = 0; i < area.Count; i++)
            {
                foreach (Point2[] r in area[i].Rings())
                {
                    for (int k = 0; k < r.Length; k++)
                    {
                        a.Add(r[k]);
                        b.Add(r[k + 1 == r.Length ? 0 : k + 1]);
                    }
                }
            }

            var items = new SpatialItem[a.Count];
            for (int i = 0; i < items.Length; i++)
            {
                items[i] = SpatialItem.OfSegment(i, a[i], b[i]);
            }

            StrTree? tree = items.Length == 0 ? null : StrTree.Build(items, _ct);
            c = new CollisionLines(area, [.. a], [.. b], tree);
            lock (_linesGate)
            {
                _lines[layer] ??= c;
                return _lines[layer]!;
            }
        }

        /// <summary>
        /// 平滑与避碰，照原版 organic_smooth_branches_avoid_collisions（TREE_SUPPORT_ORGANIC_NUDGE_NEW 版）〔Lix TreeSupport3D.cpp〕：
        /// 节点看作半径为绘制半径的球，位置按 float（mm）存，迭代至多 100 次。每次先记下各球的上一迭代位置，再逐球更新（只读相邻球的上一迭代位置，结果与次序、线程无关）：
        /// 在本层及以上、球心 ±r 范围内各层的碰撞边界上找最近点（原版层差按无符号整数算，低于本层的层不参与），穿透最深的一层若有穿透，
        /// 沿"圆心 − 最近点"方向推 nd²（nd = min(深度 + 0.1, 0.5) mm；原版把单位向量乘了两次推开量）；再做拉普拉斯平滑（系数 0.5，每次 ≤ 0.2 mm；
        /// 父节点按本节点半径等权、子节点权重等于父节点权重之和）。两步的候选都不离开上下相连节点（上一迭代位置）的可达范围 max(0, 半径差) + M_s
        /// （当前距离更大时取当前距离，Orca 补丁）。尖端与不在第 0 层的根锁定。本迭代没有穿透（&gt; 1e-4 mm）即停止。最后各节点（含锁定的）按 float 位置转回整数（向零截断）。
        /// 不另做位移、穿墙或碰撞验收：碰撞在画枝时每片减去。
        /// </summary>
        internal void Smooth()
        {
            int count = _node.Length;
            if (count == 0)
            {
                return;
            }

            _lines = new CollisionLines?[_n];
            var locked = new bool[count];
            var radius = new float[count];
            var minZ = new float[count];
            var maxZ = new float[count];
            var begin = new int[count];
            var end = new int[count];
            var fx = new float[count];
            var fy = new float[count];
            for (int g = 0; g < count; g++)
            {
                TreeNode nd = _node[g];
                locked[g] = _parents[g].Length == 0 || (_child[g] < 0 && nd.Layer > 0);
                radius[g] = UnscaledF(nd.RadiusNm);
                fx[g] = UnscaledF((long)_x[g]);
                fy[g] = UnscaledF((long)_y[g]);
                minZ[g] = _child[g] >= 0 ? minZ[_child[g]] : ZMm(nd.Layer);
            }

            for (int g = count - 1; g >= 0; g--)
            {
                if (_parents[g].Length == 0)
                {
                    maxZ[g] = ZMm(_node[g].Layer);
                }
                else
                {
                    maxZ[g] = float.MaxValue;
                    foreach (int pg in _parents[g])
                    {
                        maxZ[g] = Math.Min(maxZ[g], maxZ[pg]);
                    }
                }
            }

            for (int g = 0; g < count; g++)
            {
                TreeNode nd = _node[g];
                float z = ZMm(nd.Layer);
                float lo = Math.Max(minZ[g], z - radius[g]), hi = Math.Min(maxZ[g], z + radius[g]);
                begin[g] = Math.Min(nd.Layer, LayerCeil(lo * 1e6));
                end[g] = Math.Min(_n, Math.Max(nd.Layer, LayerFloor(hi * 1e6)) + 1);
            }

            var px = new float[count];
            var py = new float[count];
            for (int iter = 0; iter < OrganicSupportSettings.SmoothIterations; iter++)
            {
                _ct.ThrowIfCancellationRequested();
                Array.Copy(fx, px, count);
                Array.Copy(fy, py, count);
                int moved = 0;
                Parallel.For(0, count, _parallel, () => new List<int>(), (g, _, buf) =>
                {
                    if (!locked[g] && Nudge(g, radius[g], fx, fy, px, py, begin[g], end[g], buf))
                    {
                        Interlocked.Increment(ref moved);
                    }

                    return buf;
                }, static _ => { });

                _iterations = iter + 1;
                if (moved == 0)
                {
                    break;
                }
            }

            for (int g = 0; g < count; g++)
            {
                _x[g] = (long)(fx[g] / 1e-6f); // 原版 scaled<coord_t>(Vec2f)：float 除以缩放系数后向零截断
                _y[g] = (long)(fy[g] / 1e-6f);
            }
        }

        /// <summary>原版 unscaled&lt;float&gt;：float(整数) · float(缩放系数)。</summary>
        private static float UnscaledF(long v) => (float)v * 1e-6f;

        /// <summary>原版球心 z：float(layer_z)，mm。</summary>
        private float ZMm(int layer) => (float)(Z(layer) / 1e6);

        /// <summary>
        /// 一个球的一次更新：先避碰、再拉普拉斯平滑，就地写 <paramref name="fx"/>、<paramref name="fy"/>（只读相邻球的上一迭代位置 <paramref name="px"/>、<paramref name="py"/>）；
        /// 返回"穿透 &gt; 1e-4 mm"（计入继续迭代的判据）。坐标单位 mm。
        /// </summary>
        private bool Nudge(int g, float r, float[] fx, float[] fy, float[] px, float[] py, int layerBegin, int layerEnd, List<int> buf)
        {
            int layer = _node[g].Layer;
            double layerHeight = _p.LayerHeightNm / 1e6; // 原版 slicing_params.layer_height
            float x = fx[g], y = fy[g];
            double bestDepth = double.MinValue;
            float hitX = 0, hitY = 0;
            for (int l = layerBegin; l < layerEnd; l++)
            {
                if (l < layer)
                {
                    continue; // 原版 (layer_id − layer_idx) 为无符号，低于本层时层差极大、r² 为负，不参与
                }

                double dz = (l - layer) * layerHeight;
                double r2 = (double)(r * r) - (dz * dz);
                if (r2 <= 0)
                {
                    continue;
                }

                CollisionLines c = Lines(l);
                if (c.Tree is null)
                {
                    continue;
                }

                double qx = x, qy = y;
                long reach = (long)Math.Ceiling(Math.Sqrt(r2) * 1e6) + 2;
                long cxNm = (long)(qx * 1e6), cyNm = (long)(qy * 1e6);
                c.Tree.QueryCandidates(new Point2(cxNm - reach, cyNm - reach), new Point2(cxNm + reach, cyNm + reach), buf);
                double best = double.PositiveInfinity, hx = 0, hy = 0;
                foreach (int id in buf)
                {
                    (double nx, double ny, double d2) = NearestMm(c.A[id], c.B[id], qx, qy);
                    if (d2 < best)
                    {
                        best = d2;
                        hx = nx;
                        hy = ny;
                    }
                }

                if (!(best < r2))
                {
                    continue;
                }

                double depth = Math.Sqrt(r2) - Math.Sqrt(best);
                if (depth > bestDepth)
                {
                    bestDepth = depth;
                    hitX = (float)hx;
                    hitY = (float)hy;
                }
            }

            bool hit = false;
            if (bestDepth > 0)
            {
                hit = bestDepth > 1e-4;
                double nudge = Math.Min(Math.Max(0, bestDepth + CollisionExtraGapMm), MaxNudgeCollisionMm);
                double vx = x - hitX, vy = y - hitY; // 原版先按 float 求差再转 double 归一（零向量不变）
                double n2 = (vx * vx) + (vy * vy);
                if (n2 > 0)
                {
                    double n = Math.Sqrt(n2);
                    vx /= n;
                    vy /= n;
                }

                vx *= nudge;
                vy *= nudge;
                // Bambu 版不加 Orca 的锚定限位〔照 Bambu TreeSupport3D.cpp〕。
                (double cx, double cy) = _s.Bambu ? (x + (vx * nudge), y + (vy * nudge)) : Limit(g, x + (vx * nudge), y + (vy * nudge), x, y, px, py);
                x = (float)cx;
                y = (float)cy;
                fx[g] = x;
                fy[g] = y;
            }

            // 拉普拉斯平滑：父节点各按本节点半径等权，子节点权重等于父节点权重之和〔Lix TreeSupport3D.cpp〕。
            double ax = 0, ay = 0, wsum = 0;
            foreach (int pg in _parents[g])
            {
                double w = r;
                ax += w * px[pg];
                ay += w * py[pg];
                wsum += w;
            }

            if (_child[g] >= 0)
            {
                double wc = wsum;
                ax += wc * px[_child[g]];
                ay += wc * py[_child[g]];
                wsum += wc;
            }

            ax /= wsum;
            ay /= wsum;
            double ox = x, oy = y;
            double sx = (((1 - OrganicSupportSettings.SmoothingFactor) * ox) + (OrganicSupportSettings.SmoothingFactor * ax)) - ox;
            double sy = (((1 - OrganicSupportSettings.SmoothingFactor) * oy) + (OrganicSupportSettings.SmoothingFactor * ay)) - oy;
            double len = Math.Sqrt((sx * sx) + (sy * sy));
            double d = Math.Min(Math.Max(0, len), MaxNudgeSmoothingMm);
            if (d > 0)
            {
                (double cx, double cy) = _s.Bambu ? (ox + (sx * (d / len)), oy + (sy * (d / len))) : Limit(g, ox + (sx * (d / len)), oy + (sy * (d / len)), x, y, px, py);
                fx[g] = (float)cx;
                fy[g] = (float)cy;
            }

            return hit;
        }

        private const double CollisionExtraGapMm = OrganicSupportSettings.CollisionExtraGapNm / 1e6;
        private const double MaxNudgeCollisionMm = OrganicSupportSettings.MaxNudgeCollisionNm / 1e6;
        private const double MaxNudgeSmoothingMm = OrganicSupportSettings.MaxNudgeSmoothingNm / 1e6;

        /// <summary>Orca 补丁：候选不离开上下相连节点（上一迭代位置）的可达范围 max(0, 半径差) + M_s；当前位置（<paramref name="curX"/>、<paramref
        /// name="curY"/>）离锚点已更远时取当前距离。单位 mm。</summary>
        private (double X, double Y) Limit(int g, double x, double y, double curX, double curY, float[] px, float[] py)
        {
            double cur = _node[g].RadiusNm;
            double ms = _p.MoveSlowNm;
            if (_child[g] >= 0 && _node[g].Layer > 0)
            {
                int c = _child[g];
                (x, y) = Anchor(x, y, curX, curY, px[c], py[c], (Math.Max(0.0, _node[c].RadiusNm - cur) + ms) * 1e-6);
            }

            foreach (int pg in _parents[g])
            {
                (x, y) = Anchor(x, y, curX, curY, px[pg], py[pg], (Math.Max(0.0, cur - _node[pg].RadiusNm) + ms) * 1e-6);
            }

            return (x, y);
        }

        private static (double X, double Y) Anchor(double x, double y, double curX, double curY, double ax, double ay, double allowed)
        {
            double dx = x - ax, dy = y - ay;
            double dist = Math.Sqrt((dx * dx) + (dy * dy));
            double curDist = Math.Sqrt(((curX - ax) * (curX - ax)) + ((curY - ay) * (curY - ay)));
            allowed = Math.Max(allowed, curDist);
            return dist > allowed && dist > 1e-4 ? (ax + (dx * (allowed / dist)), ay + (dy * (allowed / dist))) : (x, y);
        }

        private static (double X, double Y, double D2) NearestMm(Point2 a, Point2 b, double x, double y)
        {
            double ax = a.X * 1e-6, ay = a.Y * 1e-6, bx = b.X * 1e-6, by = b.Y * 1e-6;
            double vx = bx - ax, vy = by - ay, wx = x - ax, wy = y - ay;
            double l2 = (vx * vx) + (vy * vy);
            if (l2 == 0.0)
            {
                return (ax, ay, (wx * wx) + (wy * wy));
            }

            double t = ((wx * vx) + (wy * vy)) / l2;
            if (t <= 0.0)
            {
                return (ax, ay, (wx * wx) + (wy * wy));
            }

            if (t >= 1.0)
            {
                double ex = x - bx, ey = y - by;
                return (bx, by, (ex * ex) + (ey * ey));
            }

            double rx = (t * vx) - wx, ry = (t * vy) - wy;
            return (ax + (t * vx), ay + (t * vy), (rx * rx) + (ry * ry));
        }

        /// <summary>层顶 ≥ z 的最低层（原版 layer_idx_ceil）。</summary>
        private int LayerCeil(double z)
        {
            for (int l = 0; l < _n; l++)
            {
                if (_grid[l].TopNm >= z)
                {
                    return l;
                }
            }

            return _n - 1;
        }

        /// <summary>层顶 ≤ z 的最高层（原版 layer_idx_floor），不低于 0。</summary>
        private int LayerFloor(double z)
        {
            int best = 0;
            for (int l = 0; l < _n; l++)
            {
                if (_grid[l].TopNm <= z)
                {
                    best = l;
                }
                else
                {
                    break;
                }
            }

            return best;
        }

        // ---- 分枝、扫管、切片、根部 ----

        private sealed record Branch(List<int> Path, bool HasRoot, bool HasTip);

        /// <summary>一棵树的切片：层 → 树身环、底部接触环；待补顶盖。</summary>
        private sealed class TreeSlices
        {
            public readonly SortedDictionary<int, List<Point2[]>> Base = [];
            public readonly SortedDictionary<int, List<Point2[]>> Contacts = [];
            public readonly List<TreeRoof> Roofs = [];
            public int Extension;
        }

        /// <summary>
        /// 分树、分枝（原版 TreeVisitor 的行为）：自下而上扫描，未标记且有父节点的节点作一棵树的起点；从分叉点向每个父节点各引一段，沿单父链向上直到尖端或下一个分叉点
        /// （分叉点再作新段的起点）。起点出发的各段为"有根"段。
        /// </summary>
        private List<List<Branch>> Trees()
        {
            var marked = new bool[_node.Length];
            var trees = new List<List<Branch>>();
            for (int l = 0; l + 1 < _n; l++)
            {
                for (int i = _off[l]; i < _off[l + 1]; i++)
                {
                    if (marked[i] || _parents[i].Length == 0)
                    {
                        continue;
                    }

                    var branches = new List<Branch>();
                    var stack = new Stack<(int Start, bool Root)>();
                    stack.Push((i, true));
                    while (stack.Count > 0)
                    {
                        (int start, bool root) = stack.Pop();
                        marked[start] = true;
                        var next = new List<int>();
                        foreach (int first in _parents[start])
                        {
                            var path = new List<int> { start, first };
                            int fork = -1;
                            if (_parents[first].Length < 2)
                            {
                                marked[first] = true;
                            }

                            if (_parents[first].Length == 1)
                            {
                                int cur = first;
                                while (true)
                                {
                                    int np = _parents[cur][0];
                                    path.Add(np);
                                    if (_parents[np].Length > 1)
                                    {
                                        fork = np;
                                        break;
                                    }

                                    marked[np] = true;
                                    if (_parents[np].Length == 0)
                                    {
                                        break;
                                    }

                                    cur = np;
                                }
                            }
                            else if (_parents[first].Length > 1)
                            {
                                fork = first;
                            }

                            branches.Add(new Branch(path, root, fork < 0));
                            if (fork >= 0)
                            {
                                next.Add(fork);
                            }
                        }

                        for (int k = next.Count - 1; k >= 0; k--)
                        {
                            stack.Push((next[k], false));
                        }
                    }

                    trees.Add(branches);
                }
            }

            return trees;
        }

        /// <summary>扫管、切片、根部与待补顶盖，再按层求并（各树并行，按树序归并）。</summary>
        internal Shaped Draw()
        {
            // 各枝互不依赖（只写自己的切片），按枝并行；归并时按（树序，枝序）依次追加，与按树并行、树内逐枝追加的次序相同。
            List<List<Branch>> trees = Trees();
            var branches = new List<Branch>();
            foreach (List<Branch> tree in trees)
            {
                branches.AddRange(tree);
            }

            var results = new TreeSlices[branches.Count];
            Parallel.For(0, branches.Count, _parallel, k =>
            {
                var ts = new TreeSlices();
                DrawBranch(branches[k], ts);
                results[k] = ts;
            });

            var baseRings = new List<Point2[]>[_n];
            var contactRings = new List<Point2[]>[_n];
            var roofs = new List<TreeRoof>();
            for (int l = 0; l < _n; l++)
            {
                baseRings[l] = [];
                contactRings[l] = [];
            }

            foreach (TreeSlices ts in results)
            {
                foreach ((int l, List<Point2[]> rings) in ts.Base)
                {
                    baseRings[l].AddRange(rings);
                }

                foreach ((int l, List<Point2[]> rings) in ts.Contacts)
                {
                    contactRings[l].AddRange(rings);
                }

                roofs.AddRange(ts.Roofs);
                _extension += ts.Extension;
            }

            var layers = new ShapedLayer[_n];
            Parallel.For(0, _n, _parallel, l =>
            {
                using var scope = Geo.Region.Clipper.Clipper1Channel.At(l);
                List<Point2[]> br = baseRings[l], cr = contactRings[l];
                layers[l] = new ShapedLayer(Ops(g => g.UnionRings(br)), Ops(g => g.UnionRings(cr)));
            });

            return new Shaped(layers, roofs, _iterations, _extension);
        }

        private void DrawBranch(Branch b, TreeSlices ts)
        {
            var mesh = new TubeMesh();
            (double zmin, double zmax) = Extrude(b, mesh);
            TreeNode front = _node[b.Path[0]], back = _node[b.Path[^1]];
            int layerBegin = b.HasRoot ? front.Layer : Math.Min(front.Layer, LayerCeil(zmin));
            int layerEnd = (b.HasTip ? back.Layer : Math.Max(back.Layer, LayerFloor(zmax))) + 1;
            layerBegin = Math.Max(0, layerBegin);
            layerEnd = Math.Min(_n, layerEnd);
            if (layerBegin >= layerEnd)
            {
                return;
            }

            var slices = new List<PolygonSet>(layerEnd - layerBegin);
            for (int l = layerBegin; l < layerEnd; l++)
            {
                _ct.ThrowIfCancellationRequested();
                LayerSpec spec = _grid[l];
                long sliceZ = l > 0 ? (spec.BottomNm + spec.TopNm) / 2 : spec.TopNm / 2;
                List<Point2[]> rings = mesh.Slice(sliceZ);
                int layer = l;
                using var scope = Geo.Region.Clipper.Clipper1Channel.At(l);
                // 每片减去零半径、最小 XY 的碰撞（含床外等外部障碍），去掉极小碎片〔Lix TreeSupport3D.cpp〕。
                slices.Add(Ops(g => RemoveTiny(g.DifferenceClipped(g.UnionRings(rings), _v.Collision(0, layer, true), safety: true))));
            }

            // 去掉开头的空片（Orca：保持层号对齐）。
            int empty = 0;
            while (empty < slices.Count && slices[empty].Count == 0)
            {
                empty++;
            }

            if (empty >= slices.Count)
            {
                return;
            }

            slices.RemoveRange(0, empty);
            layerBegin += empty;
            PolygonSet frontSlice = slices[0];
            var contacts = new List<PolygonSet>();
            bool rests = _t.RestsOnModel;
            int nBot = _s.Common.BottomInterfaceLayers;
            int zb = _p.BottomGapLayers;
            if (b.HasRoot)
            {
                if (front.RootGracious)
                {
                    if (nBot > 0)
                    {
                        // 底 Z 距 > 0 时底部接触不被可落区裁剪（Orca 补丁）；否则与零半径可落区求交，为空时退回首片。
                        int lb = layerBegin;
                        using var lbScope = Geo.Region.Clipper.Clipper1Channel.At(lb);
                        PolygonSet c = rests && zb > 0 && layerBegin > 0
                            ? frontSlice
                            : Ops(g => RemoveTiny(g.IntersectClipped(frontSlice, _v.Placeable(0, lb), safety: true)));
                        if (c.Count == 0 && rests && layerBegin > 0)
                        {
                            c = frontSlice;
                        }

                        if (c.Count > 0)
                        {
                            contacts.Add(c);
                        }
                    }
                }
                else if (layerBegin > 0)
                {
                    // 非优雅落模型（或被裁去底部的根）：向下补层直到落到某个表面（照原版）。
                    // 至多 5·r / h 层〔Lix TreeSupport3D.cpp，注释写 1.5 倍、代码为 5 倍〕；面积小于 max(0.2·π·r², 0.5·π·R_b²) 即停。
                    long bottomRadius = front.RadiusNm;
                    int maxLayers = (int)(5 * bottomRadius / Math.Max(1, _p.LayerHeightNm));
                    int bottommost = Math.Max(0, layerBegin - maxLayers);
                    double stop = Math.Max(0.2 * Math.PI * bottomRadius * bottomRadius, 0.5 * Math.PI * (double)_p.BranchRadiusNm * _p.BranchRadiusNm);
                    var extra = new List<PolygonSet>();
                    PolygonSet rest = frontSlice;
                    for (int l = layerBegin - 1; l >= bottommost; l--)
                    {
                        int cl = l == layerBegin - 1 ? layerBegin : l;
                        using var scope = Geo.Region.Clipper.Clipper1Channel.At(l);
                        PolygonSet prev = rest;
                        rest = Ops(g => RemoveTiny(g.DifferenceClipped(prev, _v.Collision(0, cl, false), safety: true)));
                        if (TreeGeometry.Area(rest) < stop)
                        {
                            break;
                        }

                        extra.Add(rest);
                    }

                    if (nBot > 0)
                    {
                        PolygonSet c;
                        int lb = layerBegin;
                        using var lbScope = Geo.Region.Clipper.Clipper1Channel.At(lb);
                        if (extra.Count > 0)
                        {
                            PolygonSet lowest = extra[^1];
                            c = rests && zb > 0 && layerBegin > 0 ? lowest : Ops(g => RemoveTiny(g.IntersectClipped(lowest, _v.Placeable(0, lb), safety: true)));
                        }
                        else
                        {
                            c = rests && zb > 0 && layerBegin > 0 ? frontSlice : Ops(g => RemoveTiny(g.IntersectClipped(frontSlice, _v.Placeable(0, lb), safety: true)));
                        }

                        if (c.Count == 0 && rests && layerBegin > 0)
                        {
                            c = frontSlice;
                        }

                        if (c.Count > 0)
                        {
                            contacts.Add(c);
                        }
                    }

                    layerBegin -= extra.Count;
                    ts.Extension += extra.Count;
                    extra.Reverse();
                    slices.InsertRange(0, extra);
                }

                if (contacts.Count == 0 && rests && front.Layer > 0 && nBot > 0 && zb > 0 && frontSlice.Count > 0)
                {
                    contacts.Add(frontSlice); // Orca：底 Z 距 > 0 时即使不碰可落区也保留底部接触
                }
            }

            // 待补顶盖（原版 recover_pending_branch_roofs）：自尖端向下，沿途有待补顶盖层数的节点，其所在层的切片整片改作顶盖（深度为补作深度），从树身移走。
            int nTop = _s.Common.TopInterfaceLayers;
            if (nTop > 0)
            {
                for (int k = b.Path.Count - 1; k >= 0; k--)
                {
                    TreeNode nd = _node[b.Path[k]];
                    if (nd.MissingRoofLayers <= 0)
                    {
                        break;
                    }

                    int idx = nd.Layer - layerBegin;
                    if (idx < 0 || idx >= slices.Count || slices[idx].Count == 0 || nd.RoofRecoveryDepth > nTop)
                    {
                        continue;
                    }

                    ts.Roofs.Add(new TreeRoof(nd.Layer, nd.RoofRecoveryDepth, slices[idx]));
                    slices[idx] = PolygonSet.Empty;
                }
            }

            while (slices.Count > 0 && slices[^1].Count == 0)
            {
                slices.RemoveAt(slices.Count - 1);
            }

            for (int j = 0; j < slices.Count; j++)
            {
                int l = layerBegin + j;
                if (slices[j].Count > 0)
                {
                    Add(ts.Base, l, slices[j]);
                }

                if (j < contacts.Count && contacts[j].Count > 0)
                {
                    Add(ts.Contacts, l, contacts[j]);
                }
            }

            if (slices.Count == 0 && contacts.Count > 0)
            {
                Add(ts.Contacts, layerBegin, contacts[0]); // Orca：保留只有底部接触的层
            }
        }

        private static void Add(SortedDictionary<int, List<Point2[]>> into, int layer, PolygonSet s)
        {
            if (!into.TryGetValue(layer, out List<Point2[]>? list))
            {
                list = [];
                into[layer] = list;
            }

            for (int i = 0; i < s.Count; i++)
            {
                list.AddRange(s[i].Rings());
            }
        }

        /// <summary>
        /// 扫管（原版 extrude_branch 的行为）：相邻节点之间连成管，节点处的圆垂直于前后两段方向的平分方向（端点处垂直于端段），圆按弦高 0.015 mm 离散；
        /// 底端为半球帽，落床的根在 z = 0 处平底（Orca）；顶端为半球帽。返回网格的 Z 范围。
        /// 与原版的细小差异：底端半球帽含赤道圈（原版最后一圈停在赤道之前一步）。
        /// </summary>
        private (double ZMin, double ZMax) Extrude(Branch b, TubeMesh m)
        {
            List<int> path = b.Path;
            (int, int) prev = default;
            V3 nprev = default;
            double zmin = 0, zmax = 0;
            for (int ip = 1; ip < path.Count; ip++)
            {
                TreeNode pn = _node[path[ip - 1]], cn = _node[path[ip]];
                var p1 = new V3(_x[path[ip - 1]], _y[path[ip - 1]], Z(pn.Layer));
                var p2 = new V3(_x[path[ip]], _y[path[ip]], Z(cn.Layer));
                V3 v1 = (p2 - p1).Normalized();
                if (ip == 1)
                {
                    nprev = v1;
                    double r = pn.RadiusNm;
                    if (b.HasRoot && pn.Layer == 0)
                    {
                        var up = new V3(0, 0, 1);
                        double bed = _grid[0].BottomNm;
                        var bottomCenter = new V3(p1.X, p1.Y, bed);
                        int fan = m.Add(bottomCenter);
                        (int, int) bottom = m.Circle(bottomCenter, up, r);
                        m.Fan(fan, bottom, false);
                        prev = m.Circle(p1, up, r);
                        m.Strip(bottom, prev);
                        zmin = bed;
                    }
                    else
                    {
                        double step = TubeMesh.AngleStep(r);
                        int ns = Math.Max(1, (int)Math.Ceiling(Math.PI / (2 * step)));
                        step = Math.PI / (2 * ns);
                        int apex = m.Add(p1 - (nprev * r));
                        zmin = (p1 - (nprev * r)).Z;
                        for (int i = 1; i <= ns; i++)
                        {
                            double a = i * step;
                            (int, int) ring = m.Circle(p1 - (nprev * (r * Math.Cos(a))), nprev, r * Math.Sin(a));
                            if (i == 1)
                            {
                                m.Fan(apex, ring, false);
                            }
                            else
                            {
                                m.Strip(prev, ring);
                            }

                            prev = ring;
                        }
                    }
                }

                if (ip + 1 == path.Count)
                {
                    V3 ncur = v1;
                    double r = cn.RadiusNm;
                    double step = TubeMesh.AngleStep(r);
                    int ns = Math.Max(1, (int)Math.Ceiling(Math.PI / (2 * step)));
                    step = Math.PI / (2 * ns);
                    for (int i = 0; i < ns; i++)
                    {
                        double a = (Math.PI / 2) - (i * step);
                        (int, int) ring = m.Circle(p2 + (ncur * (r * Math.Cos(a))), ncur, r * Math.Sin(a));
                        m.Strip(prev, ring);
                        prev = ring;
                    }

                    int apex = m.Add(p2 + (ncur * r));
                    zmax = (p2 + (ncur * r)).Z;
                    m.Fan(apex, prev, true);
                }
                else
                {
                    TreeNode nn = _node[path[ip + 1]];
                    var p3 = new V3(_x[path[ip + 1]], _y[path[ip + 1]], Z(nn.Layer));
                    V3 v2 = (p3 - p2).Normalized();
                    V3 ncur = (v1 + v2).Normalized();
                    (int, int) ring = m.Circle(p2, ncur, cn.RadiusNm);
                    m.Strip(prev, ring);
                    prev = ring;
                }
            }

            return (zmin, zmax);
        }
    }

    /// <summary>三维向量（nm，double）。</summary>
    internal readonly record struct V3(double X, double Y, double Z)
    {
        public static V3 operator +(V3 a, V3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);

        public static V3 operator -(V3 a, V3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);

        public static V3 operator *(V3 a, double k) => new(a.X * k, a.Y * k, a.Z * k);

        public double Length => Math.Sqrt((X * X) + (Y * Y) + (Z * Z));

        public V3 Normalized()
        {
            double l = Length;
            return l > 0 ? new V3(X / l, Y / l, Z / l) : new V3(0, 0, 1);
        }

        public static V3 Cross(V3 a, V3 b) => new((a.Y * b.Z) - (a.Z * b.Y), (a.Z * b.X) - (a.X * b.Z), (a.X * b.Y) - (a.Y * b.X));
    }

    /// <summary>
    /// 一段枝的闭合三角网格与平面切片（自写）：三角形在高度 h 处的截线按"顶点 z &gt; h 为上方、否则为下方"分类（符号扰动，顶点恰在平面上不产生退化），
    /// 截线端点落在跨越平面的边上、按边（两端顶点下标）共享，沿共享边把截线连成闭环。网格闭合（两端有帽），每条跨越边恰属两个三角形。
    /// </summary>
    private sealed class TubeMesh
    {
        private readonly List<V3> _v = [];
        private readonly List<(int A, int B, int C)> _t = [];

        internal static double AngleStep(double r)
        {
            double eps = OrganicSupportSettings.TubeChordNm;
            return r > eps ? 2 * Math.Acos(1 - (eps / r)) : 2 * Math.PI / 3;
        }

        internal int Add(V3 p)
        {
            _v.Add(p);
            return _v.Count - 1;
        }

        /// <summary>已有顶点数（Bambu 版按段求 Z 范围的起点）。</summary>
        internal int VertexCount => _v.Count;

        /// <summary>自 <paramref name="from"/> 起各顶点的 Z 范围〔Bambu：倾斜的半球超出极点，按全部顶点取〕。</summary>
        internal (double Min, double Max) ZRange(int from)
        {
            double lo = double.MaxValue, hi = double.MinValue;
            for (int i = from; i < _v.Count; i++)
            {
                lo = Math.Min(lo, _v[i].Z);
                hi = Math.Max(hi, _v[i].Z);
            }

            return (lo, hi);
        }

        /// <summary>圆心 c、法向 n、半径 r 的离散圆（弦高 ≤ 0.015 mm，至少 3 点）；坐标系 x = n × (0, −1, 0)，y = n × x〔Lix 同一取法〕。</summary>
        internal (int Begin, int End) Circle(V3 c, V3 n, double r)
        {
            int k = Math.Max(3, (int)Math.Ceiling(2 * Math.PI / AngleStep(Math.Max(r, 1))));
            double step = 2 * Math.PI / k;
            V3 x = V3.Cross(n, new V3(0, -1, 0));
            x = x.Length > 1e-9 ? x.Normalized() : new V3(1, 0, 0);
            V3 y = V3.Cross(n, x).Normalized();
            int begin = _v.Count;
            for (int i = 0; i < k; i++)
            {
                double a = i * step;
                _v.Add(c + (x * (r * Math.Cos(a))) + (y * (r * Math.Sin(a))));
            }

            return (begin, _v.Count);
        }

        /// <summary>两圈之间的带（点数可以不同，按圈上的参数位置交替推进）。</summary>
        internal void Strip((int Begin, int End) a, (int Begin, int End) b)
        {
            int na = a.End - a.Begin, nb = b.End - b.Begin;
            int i = 0, j = 0;
            while (i < na || j < nb)
            {
                int ai = a.Begin + (i % na), bj = b.Begin + (j % nb);
                bool advanceA = j >= nb || (i < na && ((long)(i + 1) * nb) <= ((long)(j + 1) * na));
                if (advanceA)
                {
                    _t.Add((ai, a.Begin + ((i + 1) % na), bj));
                    i++;
                }
                else
                {
                    _t.Add((ai, b.Begin + ((j + 1) % nb), bj));
                    j++;
                }
            }
        }

        internal void Fan(int apex, (int Begin, int End) ring, bool flip)
        {
            int n = ring.End - ring.Begin;
            for (int i = 0; i < n; i++)
            {
                int a = ring.Begin + i, b = ring.Begin + ((i + 1) % n);
                _t.Add(flip ? (apex, b, a) : (apex, a, b));
            }
        }

        /// <summary>在高度 h 处切片：闭环（nm 取整，逆时针）。</summary>
        internal List<Point2[]> Slice(double h)
        {
            var edgeTris = new Dictionary<long, (int T1, int T2)>();
            var triEdges = new SortedDictionary<int, (long E1, long E2)>();
            long n = _v.Count;
            long Key(int u, int w) => u < w ? (u * n) + w : (w * n) + u;
            for (int t = 0; t < _t.Count; t++)
            {
                (int a, int b, int c) = _t[t];
                bool ua = _v[a].Z > h, ub = _v[b].Z > h, uc = _v[c].Z > h;
                if (ua == ub && ub == uc)
                {
                    continue;
                }

                var keys = new List<long>(2);
                if (ua != ub)
                {
                    keys.Add(Key(a, b));
                }

                if (ub != uc)
                {
                    keys.Add(Key(b, c));
                }

                if (uc != ua)
                {
                    keys.Add(Key(c, a));
                }

                triEdges[t] = (keys[0], keys[1]);
                foreach (long k in keys)
                {
                    edgeTris[k] = edgeTris.TryGetValue(k, out (int T1, int T2) e) ? (e.T1, t) : (t, -1);
                }
            }

            var loops = new List<Point2[]>();
            var used = new HashSet<int>();
            foreach (int start in triEdges.Keys)
            {
                if (used.Contains(start))
                {
                    continue;
                }

                var pts = new List<Point2>();
                int t = start;
                long edge = triEdges[start].E1;
                bool closed = false;
                while (true)
                {
                    used.Add(t);
                    (long e1, long e2) = triEdges[t];
                    long exit = e1 == edge ? e2 : e1;
                    pts.Add(Cut(exit, n, h));
                    (int t1, int t2) = edgeTris[exit];
                    int next = t1 == t ? t2 : t1;
                    if (next < 0)
                    {
                        break; // 网格不闭合（不应出现）：丢弃该链
                    }

                    if (next == start)
                    {
                        closed = true;
                        break;
                    }

                    if (used.Contains(next))
                    {
                        break;
                    }

                    t = next;
                    edge = exit;
                }

                if (closed && pts.Count >= 3)
                {
                    Point2[] ring = Dedup(pts);
                    if (ring.Length >= 3)
                    {
                        if (SignedArea(ring) < 0)
                        {
                            Array.Reverse(ring);
                        }

                        loops.Add(ring);
                    }
                }
            }

            return loops;
        }

        private Point2 Cut(long key, long n, double h)
        {
            int u = (int)(key / n), w = (int)(key % n);
            V3 a = _v[u], b = _v[w];
            double t = (h - a.Z) / (b.Z - a.Z);
            return new Point2(TreeGeometry.RoundNm(a.X + ((b.X - a.X) * t)), TreeGeometry.RoundNm(a.Y + ((b.Y - a.Y) * t)));
        }

        private static Point2[] Dedup(List<Point2> pts)
        {
            var r = new List<Point2>(pts.Count);
            foreach (Point2 p in pts)
            {
                if (r.Count == 0 || r[^1] != p)
                {
                    r.Add(p);
                }
            }

            while (r.Count > 1 && r[0] == r[^1])
            {
                r.RemoveAt(r.Count - 1);
            }

            return [.. r];
        }

        private static double SignedArea(Point2[] r)
        {
            double s = 0;
            for (int i = 0; i < r.Length; i++)
            {
                Point2 a = r[i], b = r[(i + 1) % r.Length];
                s += ((double)a.X * b.Y) - ((double)b.X * a.Y);
            }

            return s / 2;
        }
    }
}
