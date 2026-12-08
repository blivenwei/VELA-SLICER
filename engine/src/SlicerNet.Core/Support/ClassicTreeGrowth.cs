using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading.Tasks;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.Region.Clipper;
using SlicerNet.Core.Numerics;
using C1 = SlicerNet.Core.Geo.Region.Clipper.Clipper1;

namespace SlicerNet.Core.Support;

internal static class ClassicPointHash
{
    public static ulong Of(Point2 p) => unchecked((ulong)((((89L * 31) + p.X) * 31) + p.Y));
}

/// <summary>最小生成树（Prim）〔Lix MinimumSpanningTree.cpp〕：自顶点表第 0 个起，每次取到树距离（平方，mm²）最小的点，等距按坐标字典序取小（Lix 改为确定）；取到后只在更近时更新。邻接表按加边次序。</summary>
internal sealed class ClassicMst
{
    private readonly Dictionary<Point2, List<Point2>> _adj = [];

    public ClassicMst(List<Point2> vertices)
    {
        if (vertices.Count == 0)
        {
            return;
        }

        if (vertices.Count == 1)
        {
            _adj[vertices[0]] = [];
            return;
        }

        int n = vertices.Count;
        var dist = new double[n];
        var to = new int[n];
        var open = new bool[n];
        int remaining = n - 1;
        for (int i = 1; i < n; i++)
        {
            dist[i] = ClassicTreeGrowth.VSize2(Sub(vertices[i], vertices[0]));
            to[i] = 0;
            open[i] = true;
        }

        while (_adj.Count < n && remaining > 0)
        {
            int best = -1;
            for (int i = 1; i < n; i++)
            {
                if (open[i] && (best < 0 || dist[i] < dist[best] || (dist[i] == dist[best] && vertices[i] < vertices[best])))
                {
                    best = i;
                }
            }

            Point2 a = vertices[best];
            Point2 b = vertices[to[best]];
            Add(a, b);
            Add(b, a);
            open[best] = false;
            remaining--;
            for (int i = 1; i < n; i++)
            {
                if (open[i])
                {
                    double d = ClassicTreeGrowth.VSize2(Sub(a, vertices[i]));
                    if (d < dist[i])
                    {
                        dist[i] = d;
                        to[i] = best;
                    }
                }
            }
        }
    }

    public List<Point2> Adjacent(Point2 p) => _adj.TryGetValue(p, out List<Point2>? l) ? l : [];

    private void Add(Point2 from, Point2 other)
    {
        if (!_adj.TryGetValue(from, out List<Point2>? l))
        {
            l = [];
            _adj[from] = l;
        }

        l.Add(other);
    }

    private static Point2 Sub(Point2 a, Point2 b) => new(a.X - b.X, a.Y - b.Y);
}

/// <summary>
/// 经典树的层高重排、向下生长与平滑〔Lix TreeSupport.cpp〕。自写，按原版的阶段与数值口径。
/// <para>圆节点（slim / strong / 缺省）；hybrid 的多边形节点与渐隐节点照原版的合并与下传分支。</para>
/// <para>
/// 确定性：按物体部件分组用 <see cref="MsvcHashMap{TKey, TValue}"/> 复现原版 <c>unordered_map&lt;Point, SupportNode*, PointHash&gt;</c> 的遍历序（照比对基准的
/// Windows 构建，MSVC STL）；第一遍合并顺序执行；第二遍各节点只读、结果按节点序回放；
/// 剪枝串行。缓存（碰撞、避让、线段与轮廓相交）只缓存值，与调度无关。
/// </para>
/// <para>与原版的差异：下方累计轮廓的部件次序为规范序（原版为 Clipper 输出序），影响分组下标与新节点进入下一层的次序。</para>
/// </summary>
internal static class ClassicTreeGrowth
{
    internal static double VSize2(Point2 v)
    {
        double x = ClassicTreeParameters.Unscale(v.X);
        double y = ClassicTreeParameters.Unscale(v.Y);
        return (x * x) + (y * y);
    }

    internal static Point2 Normal(Point2 pt, double scale)
    {
        double length = ClassicTreeParameters.Scale(Math.Sqrt(VSize2(pt)));
        if (length < 100.0)
        {
            return pt;
        }

        double f = scale / length;
        return new Point2(Round(pt.X * f), Round(pt.Y * f));
    }

    /// <summary>层高重排：每层接触按首节点 print_z 归到 |Δz| 最小的支撑层（并列取前者）；该层层厚与节点层厚不同（≥ ε）且不是零顶距时，自该层向下累计层厚 &gt; ε 的层，直到累计 &gt; 节点层厚 −
    /// ε，节点层厚改为该层层厚、离顶层数改为 −累计层数。</summary>
    public static List<ClassicNode>[] Redistribute(List<ClassicNode>[] contacts, ClassicLayerHeight[] heights, double topZDistance)
    {
        ArgumentNullException.ThrowIfNull(contacts);
        ArgumentNullException.ThrowIfNull(heights);
        var r = new List<ClassicNode>[heights.Length];
        for (int i = 0; i < r.Length; i++)
        {
            r[i] = [];
        }

        foreach (List<ClassicNode> layer in contacts)
        {
            if (layer.Count == 0 || heights.Length == 0)
            {
                continue;
            }

            double z = layer[0].PrintZ;
            int best = 0;
            for (int i = 1; i < heights.Length; i++)
            {
                if (Math.Abs(heights[i].PrintZ - z) < Math.Abs(heights[best].PrintZ - z))
                {
                    best = i;
                }
            }

            r[best].AddRange(layer);
        }

        const double Eps = ClassicTreeParameters.Epsilon;
        for (int layer = 0; layer < r.Length; layer++)
        {
            if (r[layer].Count == 0)
            {
                continue;
            }

            ClassicNode node1 = r[layer][0];
            double h = heights[layer].Height;
            if (Math.Abs(node1.Height - h) < Eps || (topZDistance < Eps && node1.Height < Eps))
            {
                continue;
            }

            double accum = 0;
            int num = 0;
            for (int i = layer; i >= 0; i--)
            {
                if (heights[i].Height > Eps)
                {
                    accum += heights[i].Height;
                    num++;
                    if (accum > node1.Height - Eps)
                    {
                        break;
                    }
                }
            }

            foreach (ClassicNode node in r[layer])
            {
                node.Height = h;
                node.DistanceToTop = -num;
            }
        }

        return r;
    }

    /// <summary>向下生长〔Lix TreeSupport.cpp〕：自最高层到第 1 层，节点分组、每组建最小生成树，第一遍合并、第二遍移动并在下一层建子节点，最后剪掉悬空分支。<paramref name="nodes"/> 按支撑层（与
    /// <paramref name="heights"/> 同下标）原地改写。</summary>
    public static void DropNodes(ClassicTreeParameters p, ClassicTreeData data, List<ClassicNode>[] nodes, ClassicLayerHeight[] heights, Clipper1Channel? clipper1,
        ParallelOptions parallel)
    {
        ArgumentNullException.ThrowIfNull(p);
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(nodes);
        ArgumentNullException.ThrowIfNull(heights);
        ArgumentNullException.ThrowIfNull(parallel);
        if (heights.Length == 0)
        {
            return;
        }

        new Dropper(p, data, nodes, heights, clipper1, parallel).Run();
    }

    /// <summary>
    /// 平滑〔Lix TreeSupport.cpp〕：每条自下而上未处理的分支（含其非多边形子节点作固定端），位置与半径三点平均 100 次（整数截断），
    /// 末次写回内部节点并记移动；多父、移动分量 &gt; 半个支撑线宽、或高分支（&gt; 100 mm）近顶（&lt; 30 mm）的节点加墙；最后两侧都加墙的内部节点也加墙。
    /// <paramref name="supportLineWidthValue"/> 为支撑头 support_line_width 的原始数值（百分数按数读，原版同此）。
    /// </summary>
    public static void SmoothNodes(List<ClassicNode>[] nodes, double supportLineWidthValue)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        foreach (List<ClassicNode> layer in nodes)
        {
            foreach (ClassicNode n in layer)
            {
                n.IsProcessed = false;
            }
        }

        float maxMove = (float)ClassicTreeParameters.Scale(supportLineWidthValue / 2);
        const float ThreshTall = 100;
        const float ThreshDistToTop = 30;
        const int Iterations = 100;
        foreach (List<ClassicNode> layer in nodes)
        {
            foreach (ClassicNode node in layer)
            {
                if (node.IsProcessed)
                {
                    continue;
                }

                var pts = new List<Point2>();
                var radii = new List<double>();
                var branch = new List<ClassicNode>();
                float total = 0;
                if (node.Child is { } child && child.Type != ClassicNodeType.Polygon)
                {
                    pts.Add(child.Position);
                    radii.Add(child.Radius);
                    branch.Add(child);
                    total = (float)(total + child.Height);
                }

                ClassicNode? q = node;
                do
                {
                    pts.Add(q.Position);
                    radii.Add(q.Radius);
                    branch.Add(q);
                    total = (float)(total + q.Height);
                    q = q.Parent;
                }
                while (q is not null && !q.IsProcessed);

                if (pts.Count < 3)
                {
                    continue;
                }

                Point2[] a = [.. pts];
                Point2[] a1 = [.. pts];
                double[] r = [.. radii];
                double[] r1 = [.. radii];
                for (int k = 0; k < Iterations; k++)
                {
                    for (int i = 1; i < a.Length - 1; i++)
                    {
                        var pt = new Point2((a[i - 1].X + a[i].X + a[i + 1].X) / 3, (a[i - 1].Y + a[i].Y + a[i + 1].Y) / 3);
                        a1[i] = pt;
                        r1[i] = (r[i - 1] + r[i] + r[i + 1]) / 3;
                        if (k == Iterations - 1)
                        {
                            ClassicNode b = branch[i];
                            b.Position = pt;
                            b.Radius = r1[i];
                            b.Movement = new Point2((a[i + 1].X - a[i - 1].X) / 2, (a[i + 1].Y - a[i - 1].Y) / 2);
                            b.IsProcessed = true;
                            if (b.Parents.Count > 1 || b.Movement.X > maxMove || b.Movement.Y > maxMove || (total > ThreshTall && b.DistMmToTop < ThreshDistToTop))
                            {
                                b.NeedExtraWall = true;
                            }
                        }
                    }

                    if (k < Iterations - 1)
                    {
                        (a, a1) = (a1, a);
                        (r, r1) = (r1, r);
                    }
                    else
                    {
                        for (int i = 1; i < branch.Count - 1; i++)
                        {
                            if (branch[i - 1].NeedExtraWall && branch[i + 1].NeedExtraWall)
                            {
                                branch[i].NeedExtraWall = true;
                            }
                        }
                    }
                }
            }
        }
    }

    internal static long Round(double v) => Geo.SegmentVoronoi.MedialAxisGeometry.RoundHalfAway(v);

    private sealed class Dropper
    {
        private readonly ClassicTreeParameters _p;
        private readonly ClassicTreeData _d;
        private readonly List<ClassicNode>[] _nodes;
        private readonly ClassicLayerHeight[] _h;
        private readonly Clipper1Channel? _clipper1;
        private readonly ParallelOptions _parallel;
        private readonly GeoWorkspacePool _pool = new();
        private readonly double _sew;
        private readonly double _tan;
        private readonly double _maxMove;
        private readonly double _maxMove2;
        private readonly double _res;
        private readonly bool _onBp;
        private readonly int _transition;
        private readonly bool _bottomExpand;

        public Dropper(ClassicTreeParameters p, ClassicTreeData d, List<ClassicNode>[] nodes, ClassicLayerHeight[] h, Clipper1Channel? clipper1, ParallelOptions parallel)
        {
            _p = p;
            _d = d;
            _nodes = nodes;
            _h = h;
            _clipper1 = clipper1;
            _parallel = parallel;
            _sew = p.SupportExtrusionWidth;
            double angle = p.BranchAngleDeg * Math.PI / 180.0;
            int wallCount = Math.Max(1, p.WallCount);
            _tan = Math.Tan(angle);
            _maxMove = angle < Math.PI / 2 ? _tan * p.LayerHeight * wallCount : double.MaxValue;
            _maxMove2 = _maxMove * _maxMove;
            _res = d.RadiusSampleResolution;
            _onBp = p.OnBuildPlateOnly;
            _transition = p.TransitionLayers;
            _bottomExpand = p.WallCount != 1;
        }

        private double CalcRadius(double mmToTop)
        {
            double r = mmToTop > _p.BaseRadius ? _p.BaseRadius + ((mmToTop - _p.BaseRadius) * _p.DiameterAngleScale) : mmToTop;
            r = Math.Clamp(r, ClassicTreeParameters.MinBranchRadius, ClassicTreeParameters.MaxBranchRadius);
            return _p.InterfaceTopLayers > 0 ? Math.Max(r, _p.BaseRadius) : r;
        }

        private double GetRadius(ClassicNode n)
        {
            if (n.Radius == 0)
            {
                n.Radius = CalcRadius(n.DistMmToTop);
            }

            return n.Radius;
        }

        private double MaxMoveDist(ClassicNode n, int power = 1)
        {
            if (n.MaxMoveDist == 0)
            {
                n.Radius = GetRadius(n);
                n.MaxMoveDist = Math.Min(_tan * n.Height, _sew);
            }

            return power == 2 ? n.MaxMoveDist * n.MaxMoveDist : n.MaxMoveDist;
        }

        private ClassicNode Create(Point2 pos, int dtt, int objLayer, int roof, bool toBp, ClassicNode parent, double printZ, double height) =>
            new(pos, dtt, objLayer, roof, toBp, parent, printZ, height, 0, 0, _p.DiameterAngleScale);

        public void Run()
        {
            Precompute();
            for (int layer = _nodes.Length - 1; layer > 0; layer--)
            {
                _parallel.CancellationToken.ThrowIfCancellationRequested();
                if (_nodes[layer].Count > 0)
                {
                    DropLayer(layer);
                }
            }
        }

        private void Precompute()
        {
            int n = _nodes.Length;
            var radii = new SortedSet<double>[n];
            var dists = new SortedSet<double>[n];
            for (int i = 0; i < n; i++)
            {
                radii[i] = [];
                dists[i] = [];
            }

            for (int layer = n - 1; layer > 0; layer--)
            {
                foreach (ClassicNode node in _nodes[layer])
                {
                    dists[layer].Add(node.DistMmToTop);
                }

                int next = layer - 1;
                if (next > 0)
                {
                    foreach (double dd in dists[layer])
                    {
                        dists[next].Add(dd + _h[layer].Height);
                    }
                }

                foreach (double dd in dists[layer])
                {
                    radii[layer].Add(CalcRadius(dd));
                }
            }

            Parallel.For(0, n - 1, _parallel, layer =>
            {
                int obj = _h[layer].ObjLayer;
                foreach (double r in radii[layer])
                {
                    _ = _d.Avoidance(r, obj);
                    _ = _d.Collision(0, obj);
                    _ = _d.Collision(r, obj);
                }
            });
        }

        private T Geo<T>(int layer, Func<SupportGeo, T> body)
        {
            GeoWorkspace ws = _pool.Rent();
            try
            {
                using Clipper1Channel.LayerScope scope = Clipper1Channel.At(layer);
                return body(new SupportGeo(ws, _parallel.CancellationToken, _clipper1));
            }
            finally
            {
                _pool.Return(ws);
            }
        }

        private void DropLayer(int layer)
        {
            List<ClassicNode> cur = _nodes[layer];
            int next = layer - 1;
            double printZNext = _h[next].PrintZ;
            double heightNext = _h[next].Height;
            int obj = _h[layer].ObjLayer;
            int objNext = _h[next].ObjLayer;
            var unsupported = new LinkedList<(int Layer, ClassicNode Node)>();
            List<Point2[]> contours = _d.ContoursWithHoles(obj);
            var cutCache = new ConcurrentDictionary<(Point2, Point2), bool>();
            bool Cut(Point2 a, Point2 b)
            {
                if (cutCache.TryGetValue((a, b), out bool hit))
                {
                    return hit;
                }

                bool r = LineCutByContours(a, b, contours);
                cutCache[(a, b)] = r;
                cutCache[(b, a)] = r;
                return r;
            }

            // 分组：到床的或下方无部件的归第 0 组；其余归所在 / 最近（最近顶点）的部件。
            PolygonSet parts = _d.OutlineBelow(obj);
            var groups = new MsvcHashMap<Point2, ClassicNode>[1 + parts.Count];
            for (int i = 0; i < groups.Length; i++)
            {
                groups[i] = new MsvcHashMap<Point2, ClassicNode>(ClassicPointHash.Of);
            }

            PolygonSet collision0 = _d.Collision(0, obj);
            foreach (ClassicNode node in cur)
            {
                if (_onBp && !node.ToBuildPlate)
                {
                    unsupported.AddFirst((layer, node));
                    continue;
                }

                if (!node.ToBuildPlate)
                {
                    PolygonSet overlap = ClassicGeo.OffsetEx(collision0, -(float)ClassicTreeParameters.Scale(node.Radius));
                    if (overlap.Count > 0 && ClassicContactPoints.InsideEx(overlap, node.Position))
                    {
                        continue;
                    }

                    double rs = ClassicTreeParameters.Scale(node.Radius);
                    Point2[] circle = TreeGeometry.ScaleTranslate(TreeGeometry.LixCircle(rs, 0.00789 * rs), 1, node.Position);
                    PolygonSet area = Geo(obj, g => AvoidObjectKeepLargest(g, circle, collision0));
                    if (area.Count == 0)
                    {
                        continue;
                    }

                    node.Overhang = area;
                    if (TreeGeometry.Area(area) < ClassicTreeParameters.Scale(1.0) * ClassicTreeParameters.Scale(1.0)
                        || (node.Parent is { ToBuildPlate: false } parent && !Overlaps(node.Overhang, parent.Overhang)))
                    {
                        node.Valid = false;
                        node.IsProcessed = true;
                        continue;
                    }
                }

                if (node.ToBuildPlate || parts.Count == 0)
                {
                    groups[0][node.Position] = node;
                    continue;
                }

                double bestD = double.MaxValue;
                int best = -1;
                for (int k = 0; k < parts.Count; k++)
                {
                    PolygonSet part = PolygonSet.Create([parts[k]]);
                    if (ClassicContactPoints.InsideEx(part, node.Position))
                    {
                        best = k;
                        break;
                    }

                    Point2 cp = ClosestVertex(parts[k].Outer, node.Position);
                    double d2 = VSize2(new Point2(node.Position.X - cp.X, node.Position.Y - cp.Y));
                    if (d2 < bestD)
                    {
                        bestD = d2;
                        best = k;
                    }
                }

                groups[best + 1][node.Position] = node;
            }

            for (int gi = 0; gi < groups.Length; gi++)
            {
                List<(Point2 Key, ClassicNode Value)> vec = groups[gi].InOrder();
                var verts = new List<Point2>(vec.Count);
                foreach ((Point2 k, ClassicNode _) in vec)
                {
                    verts.Add(k);
                }

                var mst = new ClassicMst(verts);
                MergePass(groups[gi], vec, mst, gi, obj, objNext, next, printZNext, heightNext);
                MovePass(groups[gi], vec, mst, gi, obj, objNext, next, printZNext, heightNext, contours, Cut, unsupported, layer);
            }

            if (next == 0 && _onBp)
            {
                foreach (ClassicNode node in _nodes[0])
                {
                    if (!node.ToBuildPlate)
                    {
                        unsupported.AddFirst((0, node));
                    }
                }
            }

            Prune(unsupported);
        }

        /// <summary>第一遍（顺序）：多边形节点吞并 / 渐隐圆节点；两点很近时合成中点新节点；度 &gt; 1 时并掉移动距离内、离顶不大于自己的邻点。</summary>
        private void MergePass(MsvcHashMap<Point2, ClassicNode> map, List<(Point2 Key, ClassicNode Value)> vec, ClassicMst mst, int gi, int obj, int objNext, int next,
            double printZNext, double heightNext)
        {
            foreach ((Point2 _, ClassicNode pn) in vec)
            {
                if (!pn.Valid || pn.Fading)
                {
                    continue;
                }

                List<Point2> nbs = mst.Adjacent(pn.Position);
                if (pn.Type == ClassicNodeType.Polygon)
                {
                    // 多边形节点吞并整个（圆心与上下左右四点）落在其悬垂内的圆节点；只有圆心在内的圆节点渐隐，多边形取其半径为外扩目标。
                    foreach (Point2 q in nbs)
                    {
                        ClassicNode nn = map[q];
                        if (!nn.Valid || nn.Fading || nn.Type == ClassicNodeType.Polygon)
                        {
                            continue;
                        }

                        long r = (long)ClassicTreeParameters.Scale(nn.Radius);
                        if (ClassicContactPoints.InsideEx(pn.Overhang, q) && ClassicContactPoints.InsideEx(pn.Overhang, new Point2(q.X, q.Y + r))
                            && ClassicContactPoints.InsideEx(pn.Overhang, new Point2(q.X, q.Y - r)) && ClassicContactPoints.InsideEx(pn.Overhang, new Point2(q.X - r, q.Y))
                            && ClassicContactPoints.InsideEx(pn.Overhang, new Point2(q.X + r, q.Y)))
                        {
                            pn.DistanceToTop = Math.Max(pn.DistanceToTop, nn.DistanceToTop);
                            pn.SupportRoofLayersBelow = Math.Max(pn.SupportRoofLayersBelow, nn.SupportRoofLayersBelow);
                            pn.DistMmToTop = Math.Max(pn.DistMmToTop, nn.DistMmToTop);
                            pn.MergedNeighbours.AddFirst(nn);
                            foreach (ClassicNode m in nn.MergedNeighbours)
                            {
                                pn.MergedNeighbours.AddLast(m);
                            }

                            nn.Valid = false;
                        }
                        else if (ClassicContactPoints.InsideEx(pn.Overhang, q))
                        {
                            nn.Fading = true;
                            if (ClassicContactPoints.BoxRadius(BoundingBox2.Of(pn.Overhang[0].Outer)) < r)
                            {
                                pn.TargetRadius = Math.Max(pn.TargetRadius, nn.Radius);
                            }
                        }
                    }
                }
                else if (nbs.Count == 1 && VSize2(Sub(nbs[0], pn.Position)) < MaxMoveDist(pn, 2) && mst.Adjacent(nbs[0]).Count == 1
                    && map[nbs[0]].Type != ClassicNodeType.Polygon)
                {
                    var nextPos = new Point2((pn.Position.X + nbs[0].X) / 2, (pn.Position.Y + nbs[0].Y) / 2);
                    double nextRadius = CalcRadius(pn.DistMmToTop + heightNext);
                    PolygonSet avoid = _d.Avoidance(nextRadius, objNext);
                    if (gi == 0)
                    {
                        double between = _maxMove + _res + ClassicTreeParameters.Epsilon;
                        MoveOut(avoid, ref nextPos, _res + ClassicTreeParameters.Epsilon, between);
                    }

                    ClassicNode nb = map[nbs[0]];
                    ClassicNode parent = pn.Parent is not null && nb.Parent is not null
                        ? (pn.DistMmToTop >= nb.DistMmToTop ? pn : nb)
                        : (pn.Parent is not null ? pn : nb);
                    parent.MergedNeighbours.AddFirst(parent == pn ? nb : pn);
                    bool toBp = !ClassicContactPoints.InsideEx(_d.Collision(0, objNext), nextPos);
                    ClassicNode child = Create(nextPos, parent.DistanceToTop + 1, objNext, parent.SupportRoofLayersBelow - (parent.DistanceToTop >= 0 ? 1 : 0), toBp, parent,
                        printZNext, heightNext);
                    MaxMoveDist(child);
                    _nodes[next].Add(child);
                    nb.Valid = false;
                    pn.Valid = false;
                }
                else if (nbs.Count > 1)
                {
                    foreach (Point2 q in nbs)
                    {
                        if (VSize2(Sub(q, pn.Position)) < MaxMoveDist(pn, 2))
                        {
                            ClassicNode nn = map[q];
                            if (nn.Type == ClassicNodeType.Polygon || pn.DistMmToTop < nn.DistMmToTop)
                            {
                                continue;
                            }

                            if (pn.Valid)
                            {
                                pn.MergedNeighbours.AddFirst(nn);
                                foreach (ClassicNode m in nn.MergedNeighbours)
                                {
                                    pn.MergedNeighbours.AddLast(m);
                                }

                                nn.Valid = false;
                            }
                        }
                    }
                }
            }
        }

        private sealed class Pending
        {
            public Point2 Position;
            public int DistanceToTop;
            public int Roof;
            public bool ToBp;
            public required ClassicNode Parent;
            public double ParentRadius;
            public double DistToOuter;
            public bool SetRadius;
            public bool ClampRadius;
            public double Radius;
            public bool ZeroMaxMove;
            public PolygonSet? Overhang;
            public bool Fading;
            public double TargetRadius = -1.0;
        }

        /// <summary>第二遍（并行计算、按节点序回放）：在碰撞内过深的删；朝邻点中心（缺省按 1/距离² 加权，strong 不加权并截到移动上限）与避让外侧合成移动，截到移动上限；近床半径每层加半线宽，否则半径不超过到碰撞的距离。</summary>
        private void MovePass(MsvcHashMap<Point2, ClassicNode> map, List<(Point2 Key, ClassicNode Value)> vec, ClassicMst mst, int gi, int obj, int objNext, int next,
            double printZNext, double heightNext, List<Point2[]> contours, Func<Point2, Point2, bool> cut, LinkedList<(int Layer, ClassicNode Node)> unsupported, int layer)
        {
            int n = vec.Count;
            var pending = new List<Pending>?[n];
            var invalidate = new bool[n];
            var leaf = new bool[n];
            PolygonSet collision0 = _d.Collision(0, obj);
            Parallel.For(0, n, _parallel, idx =>
            {
                ClassicNode pn = vec[idx].Value;
                if (!pn.Valid)
                {
                    return;
                }

                if (pn.Fading)
                {
                    // 渐隐节点每层缩 max_move，缩没为止，不移动（TS 3299–3317）。
                    double r = pn.Radius - _maxMove;
                    if (r < ClassicTreeParameters.Epsilon)
                    {
                        return;
                    }

                    pending[idx] = [new Pending
                    {
                        Position = pn.Position, DistanceToTop = pn.DistanceToTop + 1, Roof = pn.SupportRoofLayersBelow - (pn.DistanceToTop >= 0 ? 1 : 0),
                        ToBp = pn.ToBuildPlate, Parent = pn, ZeroMaxMove = true, SetRadius = true, Radius = r, Fading = true,
                    }];
                    return;
                }

                if (pn.Type == ClassicNodeType.Polygon)
                {
                    pending[idx] = PolygonChildren(pn, objNext, out invalidate[idx]);
                    return;
                }

                if (gi > 0 && ClassicContactPoints.InsideEx(collision0, pn.Position))
                {
                    double br = GetRadius(pn);
                    Point2 outside = ProjectionOnto(collision0, pn.Position);
                    if (VSize2(Sub(pn.Position, outside)) >= br * br)
                    {
                        if (_onBp)
                        {
                            leaf[idx] = true;
                        }
                        else
                        {
                            invalidate[idx] = true;
                        }

                        return;
                    }

                    if (pn.Parent is not null && LineCutByContours(pn.Position, pn.Parent.Position, contours))
                    {
                        invalidate[idx] = true;
                        return;
                    }
                }

                Point2 vertex = pn.Position;
                Point2 toCenter = default;
                List<Point2> nbs = mst.Adjacent(pn.Position);
                float d2First = nbs.Count == 0 ? 0 : (float)VSize2(Sub(nbs[0], pn.Position));
                if (pn.PrintZ > (float)ClassicTreeParameters.DoNotMoveUnderMm && (nbs.Count > 1 || (nbs.Count == 1 && d2First >= MaxMoveDist(pn, 2))))
                {
                    long sx = 0, sy = 0;
                    foreach (Point2 q in nbs)
                    {
                        ClassicNode nn = map[q];
                        if (!nn.Valid)
                        {
                            continue;
                        }

                        Point2 dir = Sub(q, pn.Position);
                        float d2 = (float)VSize2(dir);
                        double bottom = CalcRadius(pn.DistMmToTop + pn.PrintZ);
                        double nbBottom = CalcRadius(nn.DistMmToTop + nn.PrintZ);
                        double maxConverge = (_tan * (pn.PrintZ - (float)ClassicTreeParameters.DoNotMoveUnderMm)) + Math.Max(bottom, nbBottom);
                        if (d2 > maxConverge * maxConverge || cut(pn.Position, q))
                        {
                            continue;
                        }

                        if (!_p.Strong)
                        {
                            double w = 1 / d2;
                            sx += Round(dir.X * w);
                            sy += Round(dir.Y * w);
                        }
                        else
                        {
                            sx += dir.X;
                            sy += dir.Y;
                        }
                    }

                    var sum = new Point2(sx, sy);
                    if (!_p.Strong || VSize2(sum) <= MaxMoveDist(pn, 2))
                    {
                        toCenter = sum;
                    }
                    else
                    {
                        toCenter = Normal(sum, ClassicTreeParameters.Scale(MaxMoveDist(pn)));
                    }
                }

                double nextRadius = CalcRadius(pn.DistMmToTop + heightNext);
                PolygonSet avoidNext = _d.Avoidance(nextRadius, objNext);
                Point2 toOutside = ProjectionOnto(avoidNext, pn.Position);
                Point2 dirOuter = Sub(toOutside, pn.Position);
                if (pn.SkinDirection != default && pn.DistMmToTop < 3)
                {
                    dirOuter = toCenter = Normal(pn.SkinDirection, ClassicTreeParameters.Scale(_maxMove));
                }

                double d2Outer = VSize2(dirOuter);
                if (cut(pn.Position, toOutside) || d2Outer > _maxMove2 * ((double)obj * obj) || !ClassicContactPoints.InsideEx(avoidNext, pn.Position))
                {
                    Point2 cand = pn.Position;
                    double between = _maxMove + _res + ClassicTreeParameters.Epsilon;
                    if (MoveOut(_d.Collision(nextRadius, objNext), ref cand, between, between))
                    {
                        dirOuter = Sub(cand, pn.Position);
                        d2Outer = VSize2(dirOuter);
                    }
                    else
                    {
                        dirOuter = default;
                        d2Outer = 0;
                    }
                }

                Point2 movement = default;
                if (_onBp)
                {
                    if (pn.IsSharpTail && pn.DistMmToTop < 3 && pn.SkinDirection != default)
                    {
                        movement = Normal(pn.SkinDirection, ClassicTreeParameters.Scale(MaxMoveDist(pn)));
                    }
                    else if (d2Outer > ClassicTreeParameters.Epsilon)
                    {
                        movement = Normal(dirOuter, ClassicTreeParameters.Scale(MaxMoveDist(pn)));
                    }
                    else
                    {
                        movement = Normal(toCenter, ClassicTreeParameters.Scale(MaxMoveDist(pn)));
                    }
                }
                else
                {
                    movement = toCenter == default ? new Point2(dirOuter.X + toCenter.X, dirOuter.Y + toCenter.Y) : toCenter;
                }

                if (VSize2(movement) > MaxMoveDist(pn, 2))
                {
                    movement = Normal(movement, ClassicTreeParameters.Scale(MaxMoveDist(pn)));
                }

                vertex = new Point2(vertex.X + movement.X, vertex.Y + movement.Y);
                PolygonSet nextCollision = _d.Collision(0, objNext);
                bool toBp = !ClassicContactPoints.InsideEx(_d.Outline(objNext), vertex);
                Point2 outer = ProjectionOnto(nextCollision, vertex);
                Point2 dOuter = Sub(outer, pn.Position);
                double distToOuter = ClassicTreeParameters.Unscale(Math.Sqrt(((double)dOuter.X * dOuter.X) + ((double)dOuter.Y * dOuter.Y)));
                var pd = new Pending
                {
                    Position = vertex,
                    DistanceToTop = pn.DistanceToTop + 1,
                    Roof = pn.SupportRoofLayersBelow - (pn.DistanceToTop >= 0 ? 1 : 0),
                    ToBp = toBp,
                    Parent = pn,
                    ParentRadius = pn.Radius,
                };
                if (_bottomExpand && printZNext < (float)ClassicTreeParameters.DoNotMoveUnderMm && pn.DistMmToTop > (float)ClassicTreeParameters.DoNotMoveUnderMm)
                {
                    pd.SetRadius = true;
                    pd.Radius = pn.Radius + (_sew / 2.0);
                }
                else
                {
                    pd.ClampRadius = true;
                    pd.DistToOuter = distToOuter;
                }

                pending[idx] = [pd];
            });

            for (int idx = 0; idx < n; idx++)
            {
                foreach (Pending pd in pending[idx] ?? [])
                {
                    ClassicNode c = Create(pd.Position, pd.DistanceToTop, objNext, pd.Roof, pd.ToBp, pd.Parent, printZNext, heightNext);
                    if (pd.ZeroMaxMove)
                    {
                        c.MaxMoveDist = 0;
                    }

                    if (pd.Overhang is not null)
                    {
                        c.Overhang = pd.Overhang;
                    }

                    c.Fading = pd.Fading;
                    c.TargetRadius = pd.TargetRadius;
                    if (pd.SetRadius)
                    {
                        c.Radius = pd.Radius;
                    }
                    else if (pd.ClampRadius)
                    {
                        c.Radius = Math.Max(pd.ParentRadius, Math.Min(c.Radius, pd.DistToOuter));
                    }

                    if ((pd.SetRadius || pd.ClampRadius) && !pd.ZeroMaxMove)
                    {
                        MaxMoveDist(c);
                    }

                    _nodes[next].Add(c);
                }

                if (leaf[idx])
                {
                    unsupported.AddFirst((layer, vec[idx].Value));
                }

                if (invalidate[idx])
                {
                    vec[idx].Value.Valid = false;
                }
            }
        }

        /// <summary>
        /// 多边形节点的下一层（不合并、不移动）〔Lix TreeSupport.cpp〕：悬垂为空则删；近床（开底部扩张且 print_z &lt; 2 mm）、或包围盒半径 &lt; 目标半径、
        /// 或面积 &lt; 3·目标半径² 时外扩 max_move / 2；减下一层碰撞（diff_clipped）；首接触层开闭 ±max_move；过渡层之下第一层（顶盖层下尽、过渡层计数等于过渡层数）
        /// 按下一层碰撞安全外扩 max_move；每块按外环形心建子节点（不移动、带该块为悬垂、继承目标半径）。
        /// </summary>
        private List<Pending>? PolygonChildren(ClassicNode pn, int objNext, out bool invalidate)
        {
            invalidate = false;
            if (pn.Overhang.Count == 0 || pn.Overhang[0].Outer.Length == 0)
            {
                invalidate = true;
                return null;
            }

            PolygonSet next = PolygonSet.Create([pn.Overhang[0]]);
            double polyRadius = ClassicContactPoints.BoxRadius(BoundingBox2.Of(pn.Overhang[0].Outer));
            double target = ClassicTreeParameters.Scale(pn.TargetRadius);
            if ((_bottomExpand && pn.PrintZ < (float)ClassicTreeParameters.DoNotMoveUnderMm)
                || polyRadius < target || TreeGeometry.Area(next) < 3.0 * target * target)
            {
                next = ClassicGeo.OffsetEx(next, (float)ClassicTreeParameters.Scale(_maxMove / 2.0));
            }

            next = ClassicGeo.DifferenceClippedEx(next, _d.Collision(0, objNext));
            if (pn.DistanceToTop == 0)
            {
                float m = (float)ClassicTreeParameters.Scale(_maxMove);
                next = ClassicGeo.Offset2Ex(next, m, -m);
            }

            if (_transition > 0 && objNext > 0 && pn.SupportRoofLayersBelow == _transition && pn.DistanceToTop >= _p.InterfaceTopLayers)
            {
                next = ClassicGeo.SafeOffsetInc(next, (long)ClassicTreeParameters.Scale(_maxMove), _d.Collision(0, objNext),
                    (long)ClassicTreeParameters.Scale(ClassicTreeParameters.MinBranchRadius * 1.75), 0, 1, _parallel.CancellationToken);
            }

            var r = new List<Pending>(next.Count);
            for (int i = 0; i < next.Count; i++)
            {
                if (next[i].Outer.Length == 0)
                {
                    continue;
                }

                r.Add(new Pending
                {
                    Position = ClassicGeo.RingCentroid(next[i].Outer), DistanceToTop = pn.DistanceToTop + 1,
                    Roof = pn.SupportRoofLayersBelow - (pn.DistanceToTop >= 0 ? 1 : 0), ToBp = true, Parent = pn, ZeroMaxMove = true,
                    Overhang = PolygonSet.Create([next[i]]), TargetRadius = pn.TargetRadius,
                });
            }

            return r;
        }

        /// <summary>剪掉找不到支撑的分支：自叶向上标记处理并接通父子链，其合并邻点一并入队；最后从各层移除已处理节点。</summary>
        private void Prune(LinkedList<(int Layer, ClassicNode Node)> queue)
        {
            while (queue.Count > 0)
            {
                (int layer, ClassicNode node) = queue.Last!.Value;
                for (ClassicNode? i = node; i is not null; i = i.Parent)
                {
                    if (i.Parent is not null)
                    {
                        i.Parent.Child = i.Child;
                        foreach (ClassicNode q in i.Parents)
                        {
                            if (q.Child == i)
                            {
                                q.Child = i.Child;
                            }
                        }
                    }

                    if (i.Child is not null)
                    {
                        i.Child.Parent = i.Parent;
                        i.Child.Parents.Remove(i);
                        i.Child.Parents.AddRange(i.Parents);
                    }

                    i.IsProcessed = true;
                    foreach (ClassicNode m in i.MergedNeighbours)
                    {
                        if (!m.IsProcessed)
                        {
                            queue.AddFirst((i.ObjLayer, m));
                        }
                    }
                }

                queue.RemoveLast();
            }

            foreach (List<ClassicNode> l in _nodes)
            {
                l.RemoveAll(static x => x.IsProcessed);
            }
        }

        /// <summary>原版 move_out_expolys：外扩 distance 后求投影，移动截到 max_move；已在外扩区外不动；在区外但不够远移到投影点；在区内时截断点不在区内就移过去，否则失败。</summary>
        private static bool MoveOut(PolygonSet polys, ref Point2 from, double distance, double maxMove)
        {
            Point2 f = from;
            PolygonSet dilated = ClassicGeo.UnionEx(ClassicGeo.OffsetEx(polys, (float)ClassicTreeParameters.Scale(distance)));
            Point2 pt = ProjectionOnto(dilated, f);
            Point2 outward = Sub(pt, f);
            Point2 ptMax = Add(f, Normal(outward, ClassicTreeParameters.Scale(maxMove)));
            if (VSize2(outward) > maxMove * maxMove)
            {
                pt = ptMax;
            }

            if (!ClassicContactPoints.InsideEx(dilated, f))
            {
                return true;
            }

            if (!ClassicContactPoints.InsideEx(polys, f))
            {
                from = pt;
                return true;
            }

            if (!ClassicContactPoints.InsideEx(polys, ptMax))
            {
                from = ptMax;
                return true;
            }

            return false;
        }

    }

    internal static PolygonSet AvoidObjectKeepLargest(SupportGeo g, Point2[] circle, PolygonSet avoid)
    {
        PolygonSet c = PolygonSet.Create([Polygon.CreateLight(circle, [])]);
        PolygonSet rest = ClassicGeo.DifferenceEx(c, SupportGeo.Trim(avoid, c, 0));
        int best = -1;
        float bestA = 0;
        for (int i = 0; i < rest.Count; i++)
        {
            double a = TreeGeometry.Area(PolygonSet.Create([rest[i]]));
            if (a > bestA)
            {
                bestA = (float)a;
                best = i;
            }
        }

        return best >= 0 ? PolygonSet.Create([rest[best]]) : PolygonSet.Empty;
    }

    /// <summary>原版 overlaps(ExPolygons, ExPolygons)：任一对 (a 中块, b 中块) 满足 b 块各环作闭合折线（首点接到末尾）与 a 块求交（Clipper1 开放路径，非零规则）有线段，或 b 块包含 a
    /// 块外轮廓首点（含边界）。</summary>
    internal static bool Overlaps(PolygonSet a, PolygonSet b)
    {
        for (int i = 0; i < a.Count; i++)
        {
            PolygonSet ai = PolygonSet.Create([a[i]]);
            for (int j = 0; j < b.Count; j++)
            {
                var c = new C1.Clipper();
                foreach (Point2[] r in b[j].Rings())
                {
                    List<C1.IntPoint> pl = Clipper1Ops.ToPath(r);
                    pl.Add(pl[0]);
                    c.AddPath(pl, C1.PolyType.ptSubject, false);
                }

                c.AddPaths(Clipper1Ops.ToPaths(ai), C1.PolyType.ptClip, true);
                var tree = new C1.PolyTree();
                c.Execute(C1.ClipType.ctIntersection, tree, C1.PolyFillType.pftNonZero, C1.PolyFillType.pftNonZero);
                if (C1.Clipper.OpenPathsFromPolyTree(tree).Count > 0 || ClassicContactPoints.InsideEx(PolygonSet.Create([b[j]]), a[i].Outer[0]))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>线段被轮廓"切到"（原版 intersection_ln 非空）：线段与按非零规则围成的区域有交，经 Clipper1 开放路径求交（与原版同库）。</summary>
    internal static bool LineCutByContours(Point2 a, Point2 b, List<Point2[]> rings)
    {
        if (rings.Count == 0)
        {
            return false;
        }

        var c = new C1.Clipper();
        c.AddPath([new C1.IntPoint(b.X, b.Y), new C1.IntPoint(a.X, a.Y)], C1.PolyType.ptSubject, false);
        foreach (Point2[] r in rings)
        {
            c.AddPath(Clipper1Ops.ToPath(r), C1.PolyType.ptClip, true);
        }

        var tree = new C1.PolyTree();
        c.Execute(C1.ClipType.ctIntersection, tree, C1.PolyFillType.pftNonZero, C1.PolyFillType.pftNonZero);
        return C1.Clipper.OpenPathsFromPolyTree(tree).Count > 0;
    }

    /// <summary>原版 projection_onto(ExPolygons, pt)：各环上的最近投影点，严格更近才换；区域为空时为原点 (0, 0)（原版同此）。</summary>
    internal static Point2 ProjectionOnto(PolygonSet s, Point2 from)
    {
        Point2 best = default;
        double bestD = double.MaxValue;
        for (int i = 0; i < s.Count; i++)
        {
            foreach (Point2[] ring in s[i].Rings())
            {
                Point2 p = ProjectOntoRing(ring, from);
                double dx = from.X - p.X;
                double dy = from.Y - p.Y;
                double d = (dx * dx) + (dy * dy);
                if (d < bestD)
                {
                    best = p;
                    bestD = d;
                }
            }
        }

        return best;
    }

    private static Point2 ProjectOntoRing(Point2[] ring, Point2 from)
    {
        Point2 run = ring[0];
        double runMin = Norm(Sub(run, from));
        for (int i = 0; i < ring.Length; i++)
        {
            Point2 t = ProjectOntoLine(ring[i], ring[(i + 1) % ring.Length], from);
            double d = Norm(Sub(t, from));
            if (d < runMin)
            {
                run = t;
                runMin = d;
            }
        }

        return run;
    }

    private static Point2 ProjectOntoLine(Point2 a, Point2 b, Point2 p)
    {
        if (a == b)
        {
            return a;
        }

        double lx = b.X - a.X;
        double ly = b.Y - a.Y;
        double theta = (((double)(b.X - p.X) * lx) + ((double)(b.Y - p.Y) * ly)) / ((lx * lx) + (ly * ly));
        if (theta >= 0.0 && theta <= 1.0)
        {
            return new Point2((long)((theta * a.X) + ((1.0 - theta) * b.X)), (long)((theta * a.Y) + ((1.0 - theta) * b.Y)));
        }

        double da = SqNorm(Sub(a, p));
        double db = SqNorm(Sub(b, p));
        return da < db ? a : b;
    }

    private static Point2 ClosestVertex(ReadOnlySpan<Point2> ring, Point2 p)
    {
        int idx = 0;
        double best = Norm(Sub(p, ring[0]));
        for (int i = 1; i < ring.Length; i++)
        {
            double d = Norm(Sub(ring[i], p));
            if (d < best)
            {
                best = d;
                idx = i;
            }
        }

        return ring[idx];
    }

    private static Point2 Sub(Point2 a, Point2 b) => new(a.X - b.X, a.Y - b.Y);

    private static Point2 Add(Point2 a, Point2 b) => new(a.X + b.X, a.Y + b.Y);

    private static double SqNorm(Point2 v) => ((double)v.X * v.X) + ((double)v.Y * v.Y);

    private static double Norm(Point2 v) => Math.Sqrt(SqNorm(v));
}
