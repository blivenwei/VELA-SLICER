using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.Region.Clipper;

namespace SlicerNet.Core.Support;

/// <summary>经典树节点的类型：圆节点，或 hybrid 的多边形节点〔Lix TreeSupport.hpp <c>TreeNodeType</c>〕。</summary>
internal enum ClassicNodeType : byte
{
    Circle,
    Polygon,
}

/// <summary>经典树的节点（原版 <c>SupportNode</c> 的同名量，自写）。长度量按原版以 mm 的 double 存，位置为任务坐标 nm。<see cref="DistanceToTop"/> 为负表示支撑与悬垂之间的虚节点（不挤出）。</summary>
internal sealed class ClassicNode
{
    public int DistanceToTop;
    public double DistMmToTop;
    public Point2 Position;
    public Point2 Movement;
    public double Radius;
    public double MaxMoveDist;
    public ClassicNodeType Type;
    public bool IsCorner;
    public bool IsProcessed;
    public bool NeedExtraWall;
    public bool IsSharpTail;
    public bool Valid = true;
    public bool Fading;
    public PolygonSet Overhang = PolygonSet.Empty;
    public double TargetRadius = -1.0;
    public Point2 SkinDirection;
    public int SupportRoofLayersBelow;
    public int ObjLayer;
    public bool ToBuildPlate;
    public ClassicNode? Parent;
    public readonly List<ClassicNode> Parents = [];
    public ClassicNode? Child;
    public readonly LinkedList<ClassicNode> MergedNeighbours = new();
    public double PrintZ;
    public double Height;

    /// <summary>
    /// 建节点（原版构造函数的行为）：有父节点时继承类型、悬垂、尖尾与表皮方向，<see cref="DistMmToTop"/> 为 0 时取父的加父层厚，
    /// 半径为 0 且父半径 &gt; 0 时按直径角增粗；父与父的合并邻点都把子指向本节点〔Lix TreeSupport.hpp〕。
    /// </summary>
    public ClassicNode(Point2 position, int distanceToTop, int objLayer, int roofLayersBelow, bool toBuildPlate, ClassicNode? parent,
        double printZ, double height, double distMmToTop, double radius, double diameterAngleScale)
    {
        DistanceToTop = distanceToTop;
        Position = position;
        ObjLayer = objLayer;
        SupportRoofLayersBelow = roofLayersBelow;
        ToBuildPlate = toBuildPlate;
        Parent = parent;
        PrintZ = printZ;
        Height = height;
        DistMmToTop = distMmToTop;
        Radius = radius;
        if (parent is not null)
        {
            Parents.Add(parent);
            Type = parent.Type;
            Overhang = parent.Overhang;
            if (DistMmToTop == 0)
            {
                DistMmToTop = parent.DistMmToTop + parent.Height;
            }

            if (Radius == 0 && parent.Radius > 0)
            {
                Radius = parent.Radius + ((DistMmToTop - parent.DistMmToTop) * diameterAngleScale);
            }

            parent.Child = this;
            foreach (ClassicNode n in parent.MergedNeighbours)
            {
                n.Child = this;
                Parents.Add(n);
            }

            IsSharpTail = parent.IsSharpTail;
            SkinDirection = parent.SkinDirection;
            Movement = new Point2(position.X - parent.Position.X, position.Y - parent.Position.Y);
        }
    }
}

/// <summary>经典树的参数〔Lix TreeSupport.cpp〕。长度为 mm（原版口径），由调用方从生效配置读出。</summary>
internal sealed record ClassicTreeParameters
{
    /// <summary>近床不移动的高度（mm）。</summary>
    public const double DoNotMoveUnderMm = 2.0;

    public const double MaxBranchRadius = 10.0;

    public const double MinBranchRadius = 0.4;

    /// <summary>碰撞分辨率：原版为 float 常量 0.2，按 double 使用〔Lix libslic3r.h〕。</summary>
    public static readonly double CollisionResolution = 0.2f;

    /// <summary>libslic3r 的 EPSILON。</summary>
    public const double Epsilon = 1e-4;

    public required SupportStyle Style { get; init; }

    public bool Slim => Style == SupportStyle.TreeSlim;

    public bool Strong => Style == SupportStyle.TreeStrong;

    public bool Hybrid => Style == SupportStyle.Hybrid;

    public required double BaseRadius { get; init; }

    public required double DiameterAngleScale { get; init; }

    /// <summary>tree_support_branch_angle（度）。</summary>
    public required double BranchAngleDeg { get; init; }

    /// <summary>tree_support_branch_distance（mm）。</summary>
    public required double BranchDistance { get; init; }

    /// <summary>max_bridge_length（mm）。</summary>
    public required double MaxBridgeLength { get; init; }

    /// <summary>support_object_xy_distance（mm）。</summary>
    public required double XyDistance { get; init; }

    /// <summary>调整后的顶 Z 距（mm，见 <see cref="AdjustTopZ"/>）。</summary>
    public required double TopZDistance { get; init; }

    /// <summary>物体层高 layer_height（mm）。</summary>
    public required double LayerHeight { get; init; }

    /// <summary>support_interface_top_layers。</summary>
    public required int InterfaceTopLayers { get; init; }

    public required int TransitionLayersConfig { get; init; }

    /// <summary>support_interface_min_area（mm²）。</summary>
    public required double InterfaceMinAreaMm2 { get; init; }

    /// <summary>support_expansion（mm）。</summary>
    public required double SupportExpansion { get; init; }

    /// <summary>tree_support_wall_count。</summary>
    public required int WallCount { get; init; }

    public required bool OnBuildPlateOnly { get; init; }

    public required bool ZeroGapInterfaceTop { get; init; }

    public required double SupportExtrusionWidth { get; init; }

    /// <summary>line_width 按第 0 个喷嘴取绝对值（mm；0 即 0）。hybrid 多边形节点用。</summary>
    public required double LineWidth { get; init; }

    /// <summary>hybrid 多边形节点的 XY 外扩（nm）：support_expansion；顶部零间距且它为 0 时 2 mm。</summary>
    public double XyExpansion
    {
        get
        {
            double e = Scale(SupportExpansion);
            return ZeroGapInterfaceTop && e < Epsilon ? Scale(2) : e;
        }
    }

    public int TransitionLayers => InterfaceTopLayers <= 0 ? 0 : Math.Clamp(TransitionLayersConfig, 0, 3);

    public double MinimumRoofArea => Scale(Scale(InterfaceMinAreaMm2));

    /// <summary>
    /// 顶 Z 距调整：原版成员为 float，配置值先收成 float；&gt; ε 时，网格对齐（独立层高且开塔）取 max(h, round(g / h)·h)（h、商按 float），否则不低于最小层高（float）。
    /// 结果保留 float 的值（接触点高度、离顶距离由它累加，底部扩张的 2 mm 判据靠这一尾差）。
    /// </summary>
    public static double AdjustTopZ(double topZ, double layerHeight, double minLayerHeight, bool gridAligned)
    {
        float g = (float)topZ;
        if (g <= Epsilon)
        {
            return g;
        }

        if (gridAligned)
        {
            float h = (float)layerHeight;
            return Math.Max(h, RoundHalfAwayF(g / h) * h);
        }

        return Math.Max(g, (float)minLayerHeight);
    }

    /// <summary>分支半径：(layers_to_top + 1) 超过尖端层数（slim 为两倍）时 base + base·(n + 1)·scale，否则线性渐增；截到 [0.4, 10]。</summary>
    public double BranchRadius(int layersToTop, int tipLayers)
    {
        int tips = Slim ? tipLayers * 2 : tipLayers;
        double r = layersToTop + 1 > tips
            ? BaseRadius + (BaseRadius * (layersToTop + 1) * DiameterAngleScale)
            : BaseRadius * (layersToTop + 1) / tips;
        return Math.Clamp(r, MinBranchRadius, MaxBranchRadius);
    }

    /// <summary>float 的 std::round（半数远离零，先截断再看小数部分）。</summary>
    private static float RoundHalfAwayF(float v)
    {
        float t = MathF.Truncate(v);
        float frac = v - t;
        return frac >= 0.5f ? t + 1f : frac <= -0.5f ? t - 1f : t;
    }

    public static double Scale(double mm) => mm / 0.000001;

    public static double Unscale(double v) => v * 0.000001;
}

/// <summary>经典树的碰撞与避让缓存〔Lix TreeSupport.cpp <c>TreeSupportData</c>〕。按（向上取整后的半径，层）缓存，线程安全；同一键只算一次（<see cref="Lazy{T}"/>），结果与调度无关。区域运算经
/// <see cref="SupportGeo"/>，有 Clipper1 通道时走通道。</summary>
internal sealed class ClassicTreeData
{
    private const int MaxRecursionDepth = 100;

    private readonly PolygonSet[] _outlines;
    private readonly PolygonSet[] _outlinesBelow;
    private readonly double[] _maxMove;
    private readonly double _xy;
    private readonly double _resolution;
    private readonly Clipper1Channel? _clipper1;
    private readonly CancellationToken _ct;
    private readonly GeoWorkspacePool _pool = new();
    private readonly ConcurrentDictionary<(double R, int Layer), Lazy<PolygonSet>> _collision = new();
    private readonly ConcurrentDictionary<(double R, int Layer), Lazy<PolygonSet>> _avoidance = new();

    /// <summary>
    /// <paramref name="slices"/> 为各物体层的 lslices，<paramref name="heightsMm"/> 为层厚（mm）。轮廓 = 各块按碰撞分辨率 Douglas–Peucker 后逐块求并再拼接（原版逐块
    /// <c>ExPolygon::simplify</c> 后追加，块间不再求并）；下方累计轮廓自第 0 层起逐层求并；每层最大移动 = 层厚 × tan(分支角)。
    /// </summary>
    public ClassicTreeData(IReadOnlyList<PolygonSet> slices, IReadOnlyList<double> heightsMm, double branchAngleDeg, double xyDistance,
        Clipper1Channel? clipper1, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(slices);
        ArgumentNullException.ThrowIfNull(heightsMm);
        _xy = xyDistance;
        _resolution = ClassicTreeParameters.CollisionResolution;
        _clipper1 = clipper1;
        _ct = ct;
        int n = slices.Count;
        _outlines = new PolygonSet[n];
        _outlinesBelow = new PolygonSet[n];
        _maxMove = new double[n];
        double branchScale = Math.Tan(branchAngleDeg * Math.PI / 180.0);
        double tol = ClassicTreeParameters.Scale(_resolution);
        for (int i = 0; i < n; i++)
        {
            ct.ThrowIfCancellationRequested();
            _maxMove[i] = heightsMm[i] * branchScale;
            _outlines[i] = Run(g => SimplifyEach(g, slices[i], tol, clipperHoleStart: true));
            int layer = i;
            _outlinesBelow[i] = i == 0 ? _outlines[0] : ClassicGeo.UnionEx(_outlinesBelow[layer - 1], _outlines[layer]);
        }
    }

    public int LayerCount => _outlines.Length;

    public double XyDistance => _xy;

    public double RadiusSampleResolution => _resolution;

    public PolygonSet Outline(int layer) => _outlines[layer];

    public PolygonSet OutlineBelow(int layer) => _outlinesBelow[layer];

    /// <summary>该层的最大移动距离（mm）。</summary>
    public double MaxMove(int layer) => _maxMove[layer];

    /// <summary>半径向上取整到分辨率的倍数，余数 &gt; ε 才进位。</summary>
    public double CeilRadius(double radius)
    {
        ulong factor = (ulong)(radius / _resolution);
        double remains = radius - (_resolution * factor);
        return remains > ClassicTreeParameters.Epsilon ? radius + _resolution - remains : radius;
    }

    public PolygonSet Collision(double radius, int layer)
    {
        double r = CeilRadius(radius);
        return _collision.GetOrAdd((r, layer), k => new Lazy<PolygonSet>(() => ComputeCollision(k.R, k.Layer))).Value;
    }

    /// <summary>避让区 = (下一层避让 ⊖ 下一层最大移动) ∪ 本层碰撞；第 0 层只有碰撞。递推深于 100 层时先算第 i − 100 层，限制递归深度。</summary>
    public PolygonSet Avoidance(double radius, int layer)
    {
        double r = CeilRadius(radius);
        if (_avoidance.TryGetValue((r, layer), out Lazy<PolygonSet>? hit))
        {
            return hit.Value;
        }

        if (layer >= MaxRecursionDepth && !_avoidance.ContainsKey((r, layer - MaxRecursionDepth)))
        {
            _ = Avoidance(r, layer - MaxRecursionDepth);
        }

        return _avoidance.GetOrAdd((r, layer), k => new Lazy<PolygonSet>(() => ComputeAvoidance(k.R, k.Layer))).Value;
    }

    public List<Point2[]> Contours(int layer)
    {
        var rings = new List<Point2[]>();
        PolygonSet s = _outlines[layer];
        for (int i = 0; i < s.Count; i++)
        {
            rings.Add(s[i].Outer.ToArray());
        }

        return rings;
    }

    public List<Point2[]> ContoursWithHoles(int layer)
    {
        var rings = new List<Point2[]>();
        PolygonSet s = _outlines[layer];
        for (int i = 0; i < s.Count; i++)
        {
            rings.AddRange(s[i].Rings());
        }

        return rings;
    }

    private PolygonSet ComputeCollision(double r, int layer)
    {
        using Clipper1Channel.LayerScope scope = Clipper1Channel.At(layer);
        double tol = ClassicTreeParameters.Scale(_resolution);
        return Run(g => SimplifyEach(g, ClassicGeo.OffsetEx(_outlines[layer], (float)ClassicTreeParameters.Scale(r + _xy)), tol));
    }

    private PolygonSet ComputeAvoidance(double r, int layer)
    {
        PolygonSet below = layer > 0 ? Avoidance(r, layer - 1) : PolygonSet.Empty;
        PolygonSet collision = Collision(r, layer);
        using Clipper1Channel.LayerScope scope = Clipper1Channel.At(layer);
        PolygonSet shrunk = layer > 0 ? ClassicGeo.OffsetEx(below, (float)ClassicTreeParameters.Scale(-_maxMove[layer - 1])) : PolygonSet.Empty;
        return ClassicGeo.UnionEx(shrunk, collision);
    }

    /// <summary>逐块 <c>ExPolygon::simplify</c>（Douglas–Peucker，起点照原版 Clipper 输出）后拼接，块间不求并。</summary>
    internal static PolygonSet SimplifyEach(SupportGeo g, PolygonSet set, double tol, bool clipperHoleStart = false) => ClassicGeo.SimplifyEach(set, tol, g.Infill.Cancellation, clipperHoleStart);

    private PolygonSet Run(Func<SupportGeo, PolygonSet> body)
    {
        GeoWorkspace ws = _pool.Rent();
        try
        {
            return body(new SupportGeo(ws, _ct, _clipper1));
        }
        finally
        {
            _pool.Return(ws);
        }
    }
}

/// <summary>经典树一个物体层的输入：lslices、可挤出截面、带类型悬垂、层底与层顶 Z、层厚（mm）。</summary>
internal sealed record ClassicTreeLayer(PolygonSet Slices, PolygonSet Extrudable, IReadOnlyList<TypedOverhang> Overhangs, double BottomZ, double PrintZ, double Height);

internal readonly record struct ClassicLayerHeight(double PrintZ, double Height, int ObjLayer);

/// <summary>
/// 网格对齐层高的参数〔Lix SupportParameters.hpp、TreeSupport.cpp〕：细分档（1 / 2 / 4）、最大层高优先（<c>support_layer_height_step</c> = max）、片的最小 /
/// 最大层厚与平滑延时摄影的塔片下限（mm；不是平滑延时摄影时为 0）。
/// <para>
/// 离网格层免塔片：<paramref name="OffGridSlabless"/> 为原版 off_grid_gates 在细分档下成立（开塔且独立层高由网格对齐蕴含，
/// 另须细分档 &gt; 1、不是平滑延时摄影、不是单挤出机多材料）〔Lix ToolOrdering.cpp〕；<paramref name="TowerBridgeHeadsMm"/> 为所用耗材各头
/// <c>max_layer_height</c>（0 取 0.75 × 喷嘴）的最小值，塔片可跨的高度 = 它与各物体 <c>layer_height</c> 最大值之大。
/// </para>
/// </summary>
internal sealed record ClassicGridSettings(int Step, bool MaxHeightPriority, double MinLayerHeight, double MaxLayerHeight, double TowerMinSlab, bool OffGridSlabless = false, double TowerBridgeHeadsMm = 0);

/// <summary>接触点的结果：按层（下标 = 悬垂所在物体层 − 1）的节点、平均每层节点数与节点方位角。</summary>
internal sealed record ClassicContacts(List<ClassicNode>[] Nodes, int AvgNodePerLayer, float NodesAngle);

/// <summary>
/// 经典树的接触点与同步层高规划〔Lix TreeSupport.cpp <c>generate_contact_points</c>、<c>plan_layer_heights</c>〕。
/// 自写，按原版的阶段与数值口径（scale_ 为除以 1e-6、Point(double) 四舍五入、坐标整数运算截断）。
/// <para>竖直强制点原版只来自涂装强制面，涂装判不支持，入口收到非空即抛出。</para>
/// <para>
/// 确定性：各层独立并行，每层只写本层槽位；层内插入次序照原版（逐块：角点、沿环等弧长、内部网格点），同格去重先到先得。
/// 统计按层序与 double 累加（Lix 同此）。
/// </para>
/// <para>
/// 与原版的差异：悬垂块的环起点按原版 Clipper 输出起点规则重建（<see cref="Walls.WallGenerator.SeamIndex"/> 的下一点），块的次序为规范序（原版为 Clipper 输出序）；
/// 只影响沿环取样的相位与同格去重时谁先到。
/// </para>
/// </summary>
internal static class ClassicContactPoints
{
    /// <summary>采样网格的旋转角 22°。</summary>
    private const double RotateAngle = 22.0 / 180.0 * Math.PI;

    public static ClassicContacts Generate(ClassicTreeParameters p, ClassicTreeData data, IReadOnlyList<ClassicTreeLayer> layers, BoundingBox2 objectBox,
        IReadOnlyList<Point3> verticalEnforcerPoints, Clipper1Channel? clipper1, ParallelOptions parallel)
    {
        ArgumentNullException.ThrowIfNull(p);
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(layers);
        ArgumentNullException.ThrowIfNull(verticalEnforcerPoints);
        ArgumentNullException.ThrowIfNull(parallel);
        if (verticalEnforcerPoints.Count > 0)
        {
            throw new NotSupportedException("vertical enforcer points come only from painted enforcers, which fall back (D-SUP-004 1.4 第 5 条)");
        }

        int n = layers.Count;
        var nodes = new List<ClassicNode>[n];
        for (int i = 0; i < n; i++)
        {
            nodes[i] = [];
        }

        double pointSpread = ClassicTreeParameters.Scale(p.BranchDistance);
        double maxBridge = ClassicTreeParameters.Scale(p.MaxBridgeLength);

        if (!(pointSpread >= 1.0) || !(Math.Max(pointSpread, maxBridge / 2) >= 1.0))
        {
            throw new ArgumentOutOfRangeException(nameof(p), "tree_support_branch_distance must be at least 1 nm (D-SUP-004 1.4)");
        }
        long radiusScaled = (long)ClassicTreeParameters.Scale(p.BaseRadius);
        List<Point2> grid = GridPoints(objectBox, Math.Max(pointSpread, maxBridge / 2));
        if (!(ClassicTreeParameters.Scale(p.LayerHeight) >= 1.0))
        {
            throw new ArgumentOutOfRangeException(nameof(p), "layer_height must be at least 1 nm (D-SUP-004 1.4)");
        }

        double gTop = p.TopZDistance;
        int zTopLayers = RoundUpDivide((long)ClassicTreeParameters.Scale(gTop), (long)ClassicTreeParameters.Scale(p.LayerHeight)) + 1;
        int gapLayers = gTop == 0 ? 0 : 1;
        int roofLayers = p.InterfaceTopLayers;
        if (roofLayers > 0)
        {
            roofLayers += p.TransitionLayers;
        }

        if (n <= zTopLayers + 1)
        {
            return new ClassicContacts(nodes, 0, 0f);
        }

        var pool = new GeoWorkspacePool();
        Parallel.For(1, n, parallel, layer =>
        {
            GeoWorkspace ws = pool.Rent();
            try
            {
                using Clipper1Channel.LayerScope scope = Clipper1Channel.At(layer);
                ContactsOnLayer(p, data, layers, layer, nodes[layer - 1], new SupportGeo(ws, parallel.CancellationToken, clipper1), grid, pointSpread, radiusScaled,
                    gapLayers, roofLayers);
            }
            finally
            {
                pool.Return(ws);
            }
        });

        // 统计：按层序、double 累加（Lix 改为确定的写法），最小二乘拟合节点方位角。
        int nonEmpty = 0;
        long count = 0;
        double mx = 0, my = 0, mxy = 0, mx2 = 0;
        for (int layer = 1; layer < n; layer++)
        {
            List<ClassicNode> cur = nodes[layer - 1];
            if (cur.Count > 0)
            {
                nonEmpty++;
            }

            foreach (ClassicNode node in cur)
            {
                double x = ClassicTreeParameters.Unscale(node.Position.X);
                double y = ClassicTreeParameters.Unscale(node.Position.Y);
                mx += x;
                my += y;
                mxy += x * y;
                mx2 += x * x;
                count++;
            }
        }

        int avg = 0;
        float angle = 0f;
        if (count > 0)
        {
            avg = (int)(count / nonEmpty);
            double nn = count;
            angle = (float)Math.Atan2((nn * mxy) - (mx * my), (nn * mx2) - (mx * mx));
        }

        return new ClassicContacts(nodes, avg, angle);
    }

    /// <summary>同步层高规划（<c>independent_support_layer_height</c> = 0）：逐物体层，print_z 与层厚取物体层。网格对齐见 <see
    /// cref="GridAlignedLayerHeights"/>，自由见 <see cref="FreeLayerHeights"/>。</summary>
    public static ClassicLayerHeight[] SyncedLayerHeights(IReadOnlyList<ClassicTreeLayer> layers)
    {
        ArgumentNullException.ThrowIfNull(layers);
        var r = new ClassicLayerHeight[layers.Count];
        for (int i = 0; i < r.Length; i++)
        {
            r[i] = new ClassicLayerHeight(layers[i].PrintZ, layers[i].Height, i);
        }

        return r;
    }

    /// <summary>
    /// 自由层高规划（独立层高且无塔）〔Lix TreeSupport.cpp〕：边界为首层顶与各接触层的（print_z、层底 = max(首层顶, print_z − 层厚)），
    /// 同值只留先到的；相邻边界距离小于最小层高 − ε 时跳过该边界（下一段仍从前一边界量起），否则等分为 ceil(距离 / 最大层高) 片，片顶由前一边界逐片累加步长
    /// （double，与原版同样带累加误差）。首层原样。物体层号为第一个 float(物体层顶) ≥ 片顶 − 层厚 / 2 的物体层。
    /// </summary>
    public static ClassicLayerHeight[] FreeLayerHeights(IReadOnlyList<ClassicTreeLayer> layers, List<ClassicNode>[] contacts, double minLayerHeight, double maxLayerHeight)
    {
        ArgumentNullException.ThrowIfNull(layers);
        ArgumentNullException.ThrowIfNull(contacts);
        if (layers.Count == 0)
        {
            return [];
        }

        double minPrintZ = layers[0].PrintZ;
        var bounds = new SortedDictionary<double, double> { [minPrintZ] = layers[0].Height };
        var zHeights = new SortedDictionary<double, double> { [minPrintZ] = layers[0].Height };
        for (int layerNr = 1; layerNr < contacts.Length; layerNr++)
        {
            if (contacts[layerNr].Count > 0)
            {
                ClassicNode node = contacts[layerNr][0];
                bounds.TryAdd(node.PrintZ, node.Height);
                bounds.TryAdd(Math.Max(minPrintZ, node.PrintZ - node.Height), 0);
            }
        }

        double z1 = minPrintZ;
        bool first = true;
        foreach (double z2 in bounds.Keys)
        {
            if (first)
            {
                first = false;
                continue;
            }

            double dist = z2 - z1;
            if (dist < minLayerHeight - ClassicTreeParameters.Epsilon)
            {
                continue;
            }

            int extra = (int)Math.Ceiling(dist / maxLayerHeight);
            double step = dist / extra;
            double printZ = z1 + step;
            for (int i = 0; i < extra; i++, printZ += step)
            {
                zHeights[printZ] = step;
            }

            z1 = z2;
        }

        var r = new ClassicLayerHeight[zHeights.Count];
        int k = 0, obj = 0;
        foreach (KeyValuePair<double, double> e in zHeights)
        {
            while (obj < layers.Count && (float)layers[obj].PrintZ < e.Key - (e.Value / 2))
            {
                obj++;
            }

            r[k++] = new ClassicLayerHeight(e.Key, e.Value, obj);
        }

        return r;
    }

    /// <summary>
    /// 网格对齐层高规划（独立层高且开塔）〔Lix TreeSupport.cpp〕：片的边界落在物体层顶或其 1/2、1/4 细分上（细分位置的层厚按 h·k / 档计，
    /// 层厚 / 档 ≤ 0.002 mm 的层不细分；两侧塔片薄于塔片下限的位置不用）。非最大层高优先时，每个接触层及其上一层为边界，接触节点的间隙底
    /// （print_z − 层厚）落在细分位置时在该处强制收片，否则其下第一个不高于间隙底的物体层之上一层为边界。首层原样；其余按边界分段，
    /// 段内从下往上：到段末或再加下一位置就超过最大层厚时收片；段末的片薄于最小层厚时与前一片合并（不超过最大层厚），否则在两片之间取
    /// 两侧都不薄于最小层厚、离中点最近的位置重分（取不到时原样保留）。
    /// </summary>
    public static ClassicLayerHeight[] GridAlignedLayerHeights(IReadOnlyList<ClassicTreeLayer> layers, List<ClassicNode>[] contacts, ClassicGridSettings g)
    {
        ArgumentNullException.ThrowIfNull(layers);
        ArgumentNullException.ThrowIfNull(contacts);
        ArgumentNullException.ThrowIfNull(g);
        const double Eps = ClassicTreeParameters.Epsilon;
        int n = layers.Count;
        if (n == 0)
        {
            return [];
        }

        int heightStep = Math.Max(1, g.Step);
        void SubPositions(int l, List<double> into)
        {
            into.Clear();
            double h = layers[l].Height;
            int steps = h / heightStep > 0.002 ? heightStep : 1;
            for (int k = 1; k < steps; k++)
            {
                double below = h * k / steps;
                if (below < g.TowerMinSlab - Eps || h - below < g.TowerMinSlab - Eps)
                {
                    continue;
                }

                into.Add(layers[l].PrintZ - h + below);
            }
        }

        var boundary = new bool[n + 1];
        var forced = new List<double>();
        var layerSubs = new List<double>();
        for (int layerNr = 1; !g.MaxHeightPriority && layerNr < contacts.Length && layerNr < n; layerNr++)
        {
            if (contacts[layerNr].Count == 0)
            {
                continue;
            }

            boundary[layerNr] = true;
            boundary[layerNr + 1] = true;
            ClassicNode node = contacts[layerNr][0];
            if (node.Height > Eps)
            {
                double gapBottom = node.PrintZ - node.Height;
                for (int j = layerNr; j-- > 0;)
                {
                    if (layers[j].PrintZ <= gapBottom + Eps)
                    {
                        bool onSub = false;
                        if (j + 1 < n)
                        {
                            SubPositions(j + 1, layerSubs);
                            foreach (double z in layerSubs)
                            {
                                if (Math.Abs(z - gapBottom) < Eps)
                                {
                                    onSub = true;
                                    break;
                                }
                            }
                        }

                        if (onSub)
                        {
                            forced.Add(gapBottom);
                        }
                        else
                        {
                            boundary[j + 1] = true;
                        }

                        break;
                    }
                }
            }
        }

        bool Forced(double z)
        {
            foreach (double f in forced)
            {
                if (Math.Abs(f - z) < Eps)
                {
                    return true;
                }
            }

            return false;
        }

        var r = new List<ClassicLayerHeight>(n) { new(layers[0].PrintZ, layers[0].Height, 0) };
        var subs = new List<(double Z, int Obj)>();
        int i = 1;
        while (i < n)
        {
            int spanEnd = i + 1;
            while (spanEnd < n && !boundary[spanEnd])
            {
                spanEnd++;
            }

            subs.Clear();
            for (int l = i; l < spanEnd; l++)
            {
                SubPositions(l, layerSubs);
                foreach (double z in layerSubs)
                {
                    subs.Add((z, l));
                }

                subs.Add((layers[l].PrintZ, l));
            }

            double pieceStart = layers[i].PrintZ - layers[i].Height;
            int segBegin = 0;
            while (segBegin < subs.Count)
            {
                int segEnd = segBegin;
                while (segEnd + 1 < subs.Count && !Forced(subs[segEnd].Z))
                {
                    segEnd++;
                }

                int piecesBegin = r.Count;
                for (int s = segBegin; s <= segEnd; s++)
                {
                    if (s == segEnd || subs[s + 1].Z - pieceStart > g.MaxLayerHeight + Eps)
                    {
                        r.Add(new(subs[s].Z, subs[s].Z - pieceStart, subs[s].Obj));
                        pieceStart = subs[s].Z;
                    }
                }

                if (r.Count - piecesBegin >= 2 && r[^1].Height < g.MinLayerHeight - Eps)
                {
                    ClassicLayerHeight tail = r[^1];
                    ClassicLayerHeight prev = r[^2];
                    r.RemoveRange(r.Count - 2, 2);
                    double combinedStart = prev.PrintZ - prev.Height;
                    double combined = tail.PrintZ - combinedStart;
                    if (combined <= g.MaxLayerHeight + Eps)
                    {
                        r.Add(new(tail.PrintZ, combined, tail.ObjLayer));
                    }
                    else
                    {
                        double ideal = combinedStart + (combined / 2.0);
                        int best = subs.Count;
                        for (int s = segBegin; s <= segEnd; s++)
                        {
                            if (subs[s].Z - combinedStart >= g.MinLayerHeight - Eps && tail.PrintZ - subs[s].Z >= g.MinLayerHeight - Eps
                                && (best == subs.Count || Math.Abs(subs[s].Z - ideal) < Math.Abs(subs[best].Z - ideal)))
                            {
                                best = s;
                            }
                        }

                        if (best < subs.Count)
                        {
                            r.Add(new(subs[best].Z, subs[best].Z - combinedStart, subs[best].Obj));
                            r.Add(new(tail.PrintZ, tail.PrintZ - subs[best].Z, tail.ObjLayer));
                        }
                        else
                        {
                            r.Add(prev);
                            r.Add(tail);
                        }
                    }
                }

                segBegin = segEnd + 1;
            }

            i = spanEnd;
        }

        return [.. r];
    }

    /// <summary>采样网格〔Lix TreeSupport.cpp〕：包围盒中心（整数除 2）为原点，旋转后的半尺寸为 Point(double)/2；x、y 为整数坐标、每步加 double 步长后截断；点绕原点按 22°
    /// 旋转（四舍五入）再平移，只留在包围盒内（含边界）的点。</summary>
    private static List<Point2> GridPoints(BoundingBox2 box, double step)
    {
        var pts = new List<Point2>();
        if (box.IsEmpty)
        {
            return pts;
        }

        long sx = box.Max.X - box.Min.X;
        long sy = box.Max.Y - box.Min.Y;
        var center = new Point2((box.Max.X + box.Min.X) / 2, (box.Max.Y + box.Min.Y) / 2);
        double sin = Math.Sin(RotateAngle);
        double cos = Math.Cos(RotateAngle);
        long hx = Geo.SegmentVoronoi.MedialAxisGeometry.RoundHalfAway((sx * cos) + (sy * sin)) / 2;
        long hy = Geo.SegmentVoronoi.MedialAxisGeometry.RoundHalfAway((sx * sin) + (sy * cos)) / 2;
        for (long x = -hx; x < hx; x = (long)(x + step))
        {
            for (long y = -hy; y < hy; y = (long)(y + step))
            {
                long rx = Geo.SegmentVoronoi.MedialAxisGeometry.RoundHalfAway((cos * x) - (sin * y)) + center.X;
                long ry = Geo.SegmentVoronoi.MedialAxisGeometry.RoundHalfAway((cos * y) + (sin * x)) + center.Y;
                if (rx >= box.Min.X && rx <= box.Max.X && ry >= box.Min.Y && ry <= box.Max.Y)
                {
                    pts.Add(new Point2(rx, ry));
                }
            }
        }

        return pts;
    }

    /// <summary>
    /// 一层的接触点〔Lix TreeSupport.cpp〕：节点放在第 layer − 1 层，print_z = 本层层底、层厚 = 顶 Z 距、离顶 0；
    /// 逐块悬垂：非尖尾按 support_expansion 安全外扩；非尖尾时减下层可挤出截面 ⊕ xy（原版此处偏置量未放大，即 xy 个坐标单位，照原版）；
    /// 再插角点、沿环等弧长点、内部网格点。
    /// </summary>
    private static void ContactsOnLayer(ClassicTreeParameters p, ClassicTreeData data, IReadOnlyList<ClassicTreeLayer> layers, int layer, List<ClassicNode> cur,
        SupportGeo g, List<Point2> grid, double pointSpread, long radiusScaled, int gapLayers, int roofLayers)
    {
        ClassicTreeLayer L = layers[layer];
        var inserted = new HashSet<Point2>();
        long cell = radiusScaled + 1;
        bool sharpTail = false;

        ClassicNode? Insert(Point2 pt, PolygonSet overhang, double radius, bool addInterface, bool force = false)
        {
            var hash = new Point2(pt.X / cell, pt.Y / cell);
            if (!inserted.Add(hash) && !force)
            {
                return null;
            }

            var node = new ClassicNode(pt, -gapLayers, layer - 1, addInterface ? roofLayers : 0, toBuildPlate: true, parent: null,
                L.BottomZ, p.TopZDistance, 0, radius, p.DiameterAngleScale)
            {
                Overhang = overhang,
                IsSharpTail = sharpTail,
            };
            cur.Add(node);
            return node;
        }

        PolygonSet extrudableCollision = ClassicGeo.OffsetEx(layers[layer - 1].Extrudable, (float)data.XyDistance);
        foreach (TypedOverhang typed in L.Overhangs)
        {
            g.Infill.Cancellation.ThrowIfCancellationRequested();
            sharpTail = (typed.Kind & OverhangKind.SharpTail) != 0;
            PolygonSet part = PolygonSet.Create([typed.Area]);
            bool addInterface = TreeGeometry.Area(part) > p.MinimumRoofArea;
            PolygonSet overhangs = part;
            bool clipperRings = false; // 环已是 Clipper1 输出（原版次序与起点），不再按区域内核的规范起点换算
            if (!sharpTail && p.SupportExpansion > ClassicTreeParameters.Epsilon)
            {
                clipperRings = true;
                overhangs = ClassicGeo.SafeOffsetInc(part, (long)ClassicTreeParameters.Scale(p.SupportExpansion), data.Collision(0, layer - 1),
                    (long)ClassicTreeParameters.Scale(ClassicTreeParameters.MinBranchRadius * 1.75), 0, 1, g.Infill.Cancellation);
            }

            PolygonSet regular = overhangs;
            if (p.Hybrid && (typed.Kind & (OverhangKind.BigFlat | OverhangKind.ThinPlate)) != 0)
            {
                regular = HybridPolygonNodes(p, data, L, layer, part, overhangs, addInterface, sharpTail, cur, Insert, g.Infill.Cancellation);
                clipperRings = true;
            }

            if (!sharpTail)
            {
                regular = ClassicGeo.DifferenceEx(regular, extrudableCollision);
                clipperRings = true;
            }

            for (int k = 0; k < regular.Count; k++)
            {
                Polygon oh = regular[k];
                PolygonSet ohSet = PolygonSet.Create([oh]);
                bool addHere = addInterface && !(sharpTail && !p.ZeroGapInterfaceTop && TreeGeometry.Area(ohSet) < ClassicTreeParameters.Scale(2.0) * ClassicTreeParameters.Scale(2.0));
                BoundingBox2 bounds = BoundingBox2.Of(oh.Outer);
                double radius = Math.Clamp(ClassicTreeParameters.Unscale(BoxRadius(bounds)), ClassicTreeParameters.MinBranchRadius, p.BaseRadius);

                // 角点：相邻两边夹角小于 135°。
                Point2[] contour = clipperRings ? oh.Outer.ToArray() : ClipperStart(oh.Outer);
                int m = contour.Length;
                for (int i = 0; i < m; i++)
                {
                    Point2 pt = contour[i];
                    (double ax, double ay) = Normalized(pt, contour[(i - 1 + m) % m]);
                    (double bx, double by) = Normalized(pt, contour[(i + 1) % m]);
                    if ((ax * bx) + (ay * by) > -0.7 && Insert(pt, ohSet, radius, addHere) is { } c)
                    {
                        c.IsCorner = true;
                    }
                }

                // 沿外环与各孔按 point_spread 等弧长取点（libnest2d EdgeCache：首点补到末尾）。
                var rings = new List<Point2[]>(1 + oh.HoleCount) { contour };
                for (int h = 0; h < oh.HoleCount; h++)
                {
                    rings.Add(clipperRings ? oh.Hole(h).ToArray() : ClipperStart(oh.Hole(h)));
                }

                foreach (Point2[] ring in rings)
                {
                    var edge = new EdgeCache(ring);
                    double step = pointSpread / edge.Circumference;
                    for (double d = 0; d < 1; d += step)
                    {
                        Insert(edge.Coords(d), ohSet, radius, addHere);
                    }
                }

                if (sharpTail)
                {
                    continue;
                }

                PolygonSet inner = ClassicGeo.OffsetEx(ohSet, -(float)radiusScaled);
                foreach (Point2 cand in grid)
                {
                    if (cand.X >= bounds.Min.X && cand.X <= bounds.Max.X && cand.Y >= bounds.Min.Y && cand.Y <= bounds.Max.Y && InsideEx(inner, cand))
                    {
                        Insert(cand, ohSet, radius, addHere);
                    }
                }
            }
        }
    }

    /// <summary>
    /// hybrid 的大平面 / 薄板悬垂〔Lix TreeSupport.cpp〕：落在下方累计轮廓 ⊕ support_object_xy_distance 内的部分留给圆节点；
    /// 其余部分（悬垂原块减去它，再 ±line_width 开运算；可加顶盖且非尖尾时按 XY 外扩在下方累计轮廓外安全外扩）按最大孔切成至多四块，
    /// 稳定（二阶矩 / 离床高度 &gt; 3）且面积 ≥ 4 mm² 的块各成一个多边形节点（包围盒中心、半径为包围盒半径、强制插入、带顶盖；原版把它两次放进本层节点表，照原版），
    /// 不稳定的块与外扩后的悬垂之交并回圆节点。返回留给圆节点的悬垂。
    /// </summary>
    private static PolygonSet HybridPolygonNodes(ClassicTreeParameters p, ClassicTreeData data, ClassicTreeLayer L, int layer, PolygonSet part, PolygonSet overhangs,
        bool addInterface, bool sharpTail, List<ClassicNode> cur, Func<Point2, PolygonSet, double, bool, bool, ClassicNode?> insert, CancellationToken ct)
    {
        PolygonSet below = ClassicGeo.OffsetEx(data.OutlineBelow(layer - 1), (float)ClassicTreeParameters.Scale(p.XyDistance));
        PolygonSet regular = ClassicGeo.IntersectEx(overhangs, below);
        float w = (float)ClassicTreeParameters.Scale(p.LineWidth);
        PolygonSet normal = ClassicGeo.Offset2Ex(ClassicGeo.DifferenceEx(part, regular), w, -w);
        double xyExpansion = p.XyExpansion;
        if (addInterface && xyExpansion > ClassicTreeParameters.Epsilon && !sharpTail)
        {
            normal = ClassicGeo.SafeOffsetInc(normal, (long)xyExpansion, below, (long)ClassicTreeParameters.Scale(ClassicTreeParameters.MinBranchRadius * 1.75), 0, 1, ct);
        }

        long gapWidth = (long)ClassicTreeParameters.Scale(p.LineWidth / 2.0) + (long)ClassicTreeParameters.Scale(data.XyDistance);
        PolygonSet collision = data.Collision(0, layer);
        var split = new List<Polygon>();
        for (int i = 0; i < normal.Count; i++)
        {
            PolygonSet sub = SplitWithHoles(normal[i], gapWidth, collision);
            if (sub.Count > 0)
            {
                for (int k = 0; k < sub.Count; k++)
                {
                    split.Add(sub[k]);
                }
            }
            else
            {
                split.Add(normal[i]);
            }
        }

        var regularParts = new List<Polygon>();
        for (int i = 0; i < regular.Count; i++)
        {
            regularParts.Add(regular[i]);
        }

        double minArea = ClassicTreeParameters.Scale(2.0) * ClassicTreeParameters.Scale(2.0);
        foreach (Polygon oh in split)
        {
            PolygonSet ohSet = PolygonSet.Create([oh]);
            if (!IsStable((float)L.BottomZ, oh) || TreeGeometry.Area(ohSet) < minArea)
            {
                PolygonSet unstable = ClassicGeo.IntersectEx(ohSet, overhangs);
                for (int k = 0; k < unstable.Count; k++)
                {
                    regularParts.Add(unstable[k]);
                }

                continue;
            }

            BoundingBox2 b = BoundingBox2.Of(oh.Outer);
            double radius = ClassicTreeParameters.Unscale(BoxRadius(b));
            var center = new Point2((b.Min.X + b.Max.X) / 2, (b.Min.Y + b.Max.Y) / 2);
            if (insert(center, ohSet, radius, true, true) is { } node)
            {
                node.Type = ClassicNodeType.Polygon;
                cur.Add(node);
            }
        }

        return PolygonSet.Create(regularParts);
    }

    /// <summary>原版 is_stable：min(Ixx, Iyy)（mm⁴）/ 离床高度（float）&gt; 3。</summary>
    private static bool IsStable(float height, Polygon overhang)
    {
        double stability = 1.0 * height;
        (double ixx, double iyy) = ClassicGeo.SecondMoment(overhang);
        double moment = Math.Min(ixx * Math.Pow(1e-6, 4), iyy * Math.Pow(1e-6, 4));
        return moment / stability > 3.0;
    }

    /// <summary>
    /// 原版 ExPolygon::split_expoly_with_holes：取最大的孔（优先与碰撞区相交的孔），以其形心（四舍五入）为中心、
    /// 让开 gap_width，用左下、右上、左上、右下四个矩形依次与原块求交；无孔时为空。矩形取规范方向（原版顶点序在退化时反向，非零规则下所围区域相同）。
    /// </summary>
    private static PolygonSet SplitWithHoles(Polygon oh, long gapWidth, PolygonSet collision)
    {
        int maxHole = -1;
        double maxArea = 0;
        bool collided = false;
        for (int h = 0; h < oh.HoleCount; h++)
        {
            Point2[] ring = oh.Hole(h).ToArray();
            bool hits = ClassicTreeGrowth.Overlaps(PolygonSet.Create([Polygon.CreateTrusted(ring, [])]), collision);
            double a = Math.Abs(ClassicGeo.RingArea(ring));
            if (!collided && hits)
            {
                maxArea = a;
                maxHole = h;
                collided = true;
            }
            else if ((collided && hits && a > maxArea) || (!collided && !hits && a > maxArea))
            {
                maxArea = a;
                maxHole = h;
            }
        }

        if (maxHole < 0)
        {
            return PolygonSet.Empty;
        }

        BoundingBox2 bb = BoundingBox2.Of(oh.Outer);
        Point2 c = ClassicGeo.RingCentroid(oh.Hole(maxHole));
        PolygonSet self = PolygonSet.Create([oh]);
        var parts = new List<Polygon>();
        void Quadrant(long x0, long y0, long x1, long y1)
        {
            long ax = Math.Min(x0, x1), bx = Math.Max(x0, x1), ay = Math.Min(y0, y1), by = Math.Max(y0, y1);
            PolygonSet rect = PolygonSet.Create([Polygon.CreateTrusted([new(ax, ay), new(bx, ay), new(bx, by), new(ax, by)], [])]);
            PolygonSet r = ClassicGeo.IntersectEx(rect, self);
            for (int i = 0; i < r.Count; i++)
            {
                parts.Add(r[i]);
            }
        }

        Quadrant(bb.Min.X, bb.Min.Y, c.X - gapWidth, c.Y - gapWidth);
        Quadrant(c.X + gapWidth, c.Y + gapWidth, bb.Max.X, bb.Max.Y);
        Quadrant(bb.Min.X, c.Y + gapWidth, c.X - gapWidth, bb.Max.Y);
        Quadrant(c.X + gapWidth, bb.Min.Y, bb.Max.X, c.Y - gapWidth);
        return PolygonSet.Create(parts);
    }

    internal static bool InsideEx(PolygonSet s, Point2 pt)
    {
        for (int i = 0; i < s.Count; i++)
        {
            BoundingBox2 b = BoundingBox2.Of(s[i].Outer);
            if (pt.X >= b.Min.X && pt.X <= b.Max.X && pt.Y >= b.Min.Y && pt.Y <= b.Max.Y && TreeGeometry.Contains(PolygonSet.Create([s[i]]), pt))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>包围盒半径 = 对角线长 / 2（double）。</summary>
    internal static double BoxRadius(BoundingBox2 b)
    {
        double dx = b.Max.X - b.Min.X;
        double dy = b.Max.Y - b.Min.Y;
        return 0.5 * Math.Sqrt((dx * dx) + (dy * dy));
    }

    private static int RoundUpDivide(long a, long b) => (int)((a + b - 1) / b);

    private static (double X, double Y) Normalized(Point2 to, Point2 from)
    {
        double x = to.X - from.X;
        double y = to.Y - from.Y;
        double len = Math.Sqrt((x * x) + (y * y));
        return len == 0 ? (0, 0) : (x / len, y / len);
    }

    private static Point2[] ClipperStart(ReadOnlySpan<Point2> ring)
    {
        int start = Walls.WallGenerator.ClipperFirst(ring);
        var r = new Point2[ring.Length];
        for (int i = 0; i < r.Length; i++)
        {
            r[i] = ring[(start + i) % ring.Length];
        }

        return r;
    }

    /// <summary>沿闭合环按相对弧长取点（自写，行为同 libnest2d <c>EdgeCache::coords</c>）：首点补到末尾成边表，累计边长；取点时按 lower_bound 找边，沿边方向角（atan2，负值加
    /// 2π）走剩余长度，增量四舍五入到整数。</summary>
    private sealed class EdgeCache
    {
        private readonly (Point2 A, Point2 B)[] _edges;
        private readonly double[] _dist;

        public EdgeCache(Point2[] ring)
        {
            int m = ring.Length;
            _edges = new (Point2, Point2)[m];
            _dist = new double[m];
            double full = 0;
            for (int i = 0; i < m; i++)
            {
                Point2 a = ring[i];
                Point2 b = ring[(i + 1) % m];
                _edges[i] = (a, b);
                double dx = b.X - a.X;
                double dy = b.Y - a.Y;
                full += Math.Sqrt((dx * dx) + (dy * dy));
                _dist[i] = full;
            }

            Circumference = full;
        }

        public double Circumference { get; }

        public Point2 Coords(double distance)
        {
            if (_dist.Length == 0)
            {
                return default;
            }

            if (distance > 1.0)
            {
                distance %= 1.0;
            }

            double d = distance * Circumference;
            int idx = LowerBound(_dist, d);
            (Point2 a, Point2 b) = _edges[idx];
            double ed = d - (idx > 0 ? _dist[idx - 1] : 0);
            double angle = Math.Atan2(b.Y - a.Y, b.X - a.X);
            if (double.IsNegative(angle))
            {
                angle += 2 * Math.PI;
            }

            return new Point2(
                a.X + Geo.SegmentVoronoi.MedialAxisGeometry.RoundHalfAway(ed * Math.Cos(angle)),
                a.Y + Geo.SegmentVoronoi.MedialAxisGeometry.RoundHalfAway(ed * Math.Sin(angle)));
        }

        private static int LowerBound(double[] a, double v)
        {
            int lo = 0, hi = a.Length;
            while (lo < hi)
            {
                int mid = (lo + hi) >>> 1;
                if (a[mid] < v)
                {
                    lo = mid + 1;
                }
                else
                {
                    hi = mid;
                }
            }

            return Math.Min(lo, a.Length - 1);
        }
    }
}
