using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.Region.Clipper;
using SlicerNet.Core.Numerics;
using C1 = SlicerNet.Core.Geo.Region.Clipper.Clipper1;

namespace SlicerNet.Core.Support;

internal sealed record ClassicDrawSettings
{
    /// <summary><c>tree_support_branch_diameter</c> / 2。</summary>
    public required double BranchRadius { get; init; }

    public required double TopZDistance { get; init; }

    /// <summary><c>support_object_first_layer_gap</c>。</summary>
    public required double FirstLayerGap { get; init; }

    public required bool OnBuildPlateOnly { get; init; }

    public required int TopInterfaceLayers { get; init; }

    public required int TransitionLayers { get; init; }

    public required int BottomInterfaceLayers { get; init; }

    public required int BottomBaseInterfaceLayers { get; init; }

    /// <summary><c>support_line_width</c> 按第 0 个喷嘴取绝对值。</summary>
    public required double LineWidth { get; init; }

    public required double SupportExtrusionWidth { get; init; }

    public required float FirstLayerExpansion { get; init; }

    public required float TreeBrimWidth { get; init; }

    public required bool AutoBrim { get; init; }

    /// <summary><c>support_speed</c> 第 0 个值（mm/s）。</summary>
    public required double FirstLayerSupportSpeed { get; init; }

    /// <summary>max(有 brim ? 1 : 0, 各物体 skirt 层数)。</summary>
    public required int BrimSkirtLayers { get; init; }

    public required PolygonSet MachineBorder { get; init; }

    /// <summary><c>m_slicing_params.gap_object_support</c>。</summary>
    public required double BottomGap { get; init; }

    /// <summary><c>m_slicing_params.layer_height</c>。</summary>
    public required double SlicingLayerHeight { get; init; }

    /// <summary>界面图样为 rectilinear_interlaced。</summary>
    public required bool Interlaced { get; init; }

    public required bool WithInfill { get; init; }

    /// <summary>基体图样为 lightning 时的闪电树尺寸；null 为不是 lightning。</summary>
    public Infill.Lightning.LightningParameters? Lightning { get; init; }

    public required bool ZeroGapTop { get; init; }

    public required bool ThickBridges { get; init; }

    /// <summary>有筏（原版 <c>m_raft_layers</c> &gt; 0）：物体层 0 上不做首层外扩（brim）。</summary>
    public bool Raft { get; init; }
}

internal sealed record ClassicRegionBridge(double BridgingHeight, PolygonSet BottomBridge);

internal sealed record ClassicObjectLayer(double PrintZ, double Height, PolygonSet Lslices, PolygonSet SharpTails, List<Point2[]> TopRings, List<Point2[]> BottomRings,
    IReadOnlyList<ClassicRegionBridge> Regions)
{
    public double BottomZ => PrintZ - Height;
}

internal enum ClassicAreaType
{
    Base,
    Roof,
    Floor,
    Roof1stLayer,
}

/// <summary>
/// 可改写的带孔多边形（原版 ExPolygon 在成形末段被就地改：删小孔、孔洞下传、顶盖首层并孔）。<see cref="HoleCapacity"/> 模拟孔表容量（照比对基准的 Windows 构建，MSVC STL <c>vector</c>）：
/// 建立时 = 孔数（布尔结果与复制都按孔数分配），删除不缩，追加满了按 max(容量 + 容量 / 2, 孔数 + 1) 扩（<see cref="MsvcStl.VectorGrowth"/>）。
/// </summary>
internal sealed class ClassicArea
{
    public Point2[] Contour;
    public readonly List<ClassicHole> Holes;
    public int HoleCapacity;

    public ClassicArea(Polygon p)
    {
        Contour = p.Outer.ToArray();
        Holes = new List<ClassicHole>(p.HoleCount);
        for (int i = 0; i < p.HoleCount; i++)
        {
            Holes.Add(new ClassicHole(p.Hole(i).ToArray()));
        }

        HoleCapacity = Holes.Count;
    }

    public Polygon ToPolygon()
    {
        var hs = new List<Point2[]>(Holes.Count);
        foreach (ClassicHole h in Holes)
        {
            hs.Add(h.Points);
        }

        return Polygon.CreateLight(Contour, hs);
    }

    public PolygonSet ToSet() => PolygonSet.Create([ToPolygon()]);

    public void Assign(Polygon p)
    {
        Contour = p.Outer.ToArray();
        Holes.Clear();
        for (int i = 0; i < p.HoleCount; i++)
        {
            Holes.Add(new ClassicHole(p.Hole(i).ToArray()));
        }

        HoleCapacity = Math.Max(HoleCapacity, Holes.Count);
    }

    public static List<ClassicArea> From(PolygonSet s)
    {
        var r = new List<ClassicArea>(s.Count);
        for (int i = 0; i < s.Count; i++)
        {
            r.Add(new ClassicArea(s[i]));
        }

        return r;
    }

    public static PolygonSet ToSet(List<ClassicArea> a)
    {
        var ps = new List<Polygon>(a.Count);
        foreach (ClassicArea x in a)
        {
            ps.Add(x.ToPolygon());
        }

        return PolygonSet.Create(ps);
    }
}

internal sealed class ClassicHole(Point2[] points)
{
    public Point2[] Points = points;
}

internal sealed class ClassicAreaGroup(ClassicArea area, ClassicAreaType type, double distToTop)
{
    public ClassicArea Area { get; } = area;

    public ClassicAreaType Type { get; } = type;

    public double DistToTop { get; } = distToTop;

    public int InterfaceId;
    public bool InterfaceAsBase;
    public bool NeedInfill;
    public bool NeedExtraWall;
}

internal sealed class ClassicDrawLayer
{
    public double PrintZ;
    public double Height;
    public int ObjLayer;
    public List<ClassicArea> Base = [];
    public List<ClassicArea> Roof = [];
    public List<ClassicArea> Roof1st = [];
    public List<ClassicArea> Floor = [];
    public List<ClassicArea> RoofGap = [];
    public readonly List<ClassicAreaGroup> Groups = [];

    public Infill.Lightning.LightningLayer? Lightning;
    public PolygonSet Lslices = PolygonSet.Empty;

    public double BottomZ => PrintZ - Height;
}

/// <summary>
/// 经典树成形〔Lix TreeSupport.cpp <c>draw_circles</c> 等〕。自写，按原版的阶段与数值口径：
/// 各层并行出圆 / 椭圆（平均每层节点 &gt; 200 时为方形）、按节点归顶盖间隙 / 顶盖首层 / 顶盖 / 基体，首层 brim 外扩；顶盖闭运算、减碰撞、裁到床；基体减顶盖、裁到床；
/// 有底部间隙或底盖时按下方各层顶面 / 底面接触带切出底盖（Lix 新增）；按物体修剪；分组并删小孔；之后串行编界面号、不填充时把孔洞逐层下传。
/// <para>圆节点（slim / strong / 缺省）；hybrid 多边形节点按悬垂形状直出；lightning 基体（照原版范围判不支持）收到即抛出；有筏时物体层 0 不做首层外扩，筏层另由 <see
/// cref="ClassicTreePaths.RaftLayers"/> 出。</para>
/// <para>
/// 与原版的差异：孔洞下传表原版以孔环地址为键，追加孔使孔表扩容后旧键失效（此处按 MSVC STL 容量规则模拟），释放后地址被别的孔复用时会误中旧记录（无法模拟，此处不误中）。
/// </para>
/// </summary>
internal static class ClassicTreeDraw
{
    private const double Eps = ClassicTreeParameters.Epsilon;

    /// <summary>成形。<paramref name="nodes"/> 与 <paramref name="heights"/> 同下标（支撑层）；<paramref name="objectLayers"/> 按物体层。返回去掉层厚 &lt; ε
    /// 的层后的支撑层（层序同原版）。</summary>
    public static List<ClassicDrawLayer> Draw(ClassicDrawSettings s, ClassicTreeData data, List<ClassicNode>[] nodes, ClassicLayerHeight[] heights,
        IReadOnlyList<ClassicObjectLayer> objectLayers, int avgNodePerLayer, float nodesAngle, Clipper1Channel? clipper1, ParallelOptions parallel)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(nodes);
        ArgumentNullException.ThrowIfNull(heights);
        ArgumentNullException.ThrowIfNull(objectLayers);
        ArgumentNullException.ThrowIfNull(parallel);
        return new Drawer(s, data, nodes, heights, objectLayers, avgNodePerLayer, nodesAngle, clipper1, parallel).Run();
    }

    private sealed class Drawer
    {
        private readonly ClassicDrawSettings _s;
        private readonly ClassicTreeData _d;
        private readonly List<ClassicNode>[] _nodes;
        private readonly ClassicLayerHeight[] _h;
        private readonly IReadOnlyList<ClassicObjectLayer> _obj;
        private readonly Clipper1Channel? _clipper1;
        private readonly ParallelOptions _parallel;
        private readonly GeoWorkspacePool _pool = new();
        private readonly bool _square;
        private readonly Point2[] _branchCircle;
        private readonly double _branchRadiusScaled;
        private readonly double _lineWidthScaled;

        public Drawer(ClassicDrawSettings s, ClassicTreeData d, List<ClassicNode>[] nodes, ClassicLayerHeight[] h, IReadOnlyList<ClassicObjectLayer> obj, int avg,
            float nodesAngle, Clipper1Channel? clipper1, ParallelOptions parallel)
        {
            _s = s;
            _d = d;
            _nodes = nodes;
            _h = h;
            _obj = obj;
            _clipper1 = clipper1;
            _parallel = parallel;
            _square = avg > 200;
            _branchRadiusScaled = ClassicTreeParameters.Scale(s.BranchRadius);
            _lineWidthScaled = ClassicTreeParameters.Scale(s.LineWidth);
            int res = _square ? 4 : 100;
            _branchCircle = new Point2[res];
            for (int i = 0; i < res; i++)
            {
                double angle = _square ? ((double)i / res * Math.Tau) + (Math.PI / 4) + nodesAngle : (double)i / res * Math.Tau;
                _branchCircle[i] = new Point2(Round(Math.Cos(angle) * _branchRadiusScaled), Round(Math.Sin(angle) * _branchRadiusScaled));
            }
        }

        private static long Round(double v) => ClassicTreeGrowth.Round(v);

        private static double Scale(double mm) => ClassicTreeParameters.Scale(mm);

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

        public List<ClassicDrawLayer> Run()
        {
            int n = _h.Length;
            var layers = new ClassicDrawLayer[n];
            for (int i = 0; i < n; i++)
            {
                layers[i] = new ClassicDrawLayer();
            }

            Parallel.For(0, n, _parallel, layer => Geo(_h[layer].ObjLayer, g =>
            {
                DrawLayer(g, layer, layers[layer]);
                return 0;
            }));

            AssignInterfaceIds(layers);
            if (_s.Lightning is { } lightning)
            {
                BuildLightning(layers, lightning);
            }
            else if (!_s.WithInfill)
            {
                PropagateHoles(layers);
            }

            var r = new List<ClassicDrawLayer>(n);
            foreach (ClassicDrawLayer l in layers)
            {
                if (l.Height >= Eps)
                {
                    r.Add(l);
                }
            }

            return r;
        }

        /// <summary>
        /// 闪电基体的树〔Lix 3bd21e04 TreeSupport.cpp〕：自第 1 个支撑层起，本层有节点、层厚 ≥ ε、有区域组时，找其下最近的有区域组的层
        /// （序号须 &gt; 0），以下层基体区为轮廓、下层基体区内缩 2 × 支撑线宽后减去本层基体区为悬空区，按层序收集后生成树；树层挂到该下层上（同一下层取最后一次）。
        /// </summary>
        private void BuildLightning(ClassicDrawLayer[] layers, Infill.Lightning.LightningParameters p)
        {
            var contours = new List<List<Point2[]>>();
            var overhangs = new List<List<Point2[]>>();
            var lowerOf = new Dictionary<int, int>();
            for (int layer = 1; layer < _nodes.Length; layer++)
            {
                ClassicDrawLayer ts = layers[layer];
                if (_nodes[layer].Count == 0 || ts.Height < Eps || ts.Groups.Count == 0)
                {
                    continue;
                }

                int lower = layer - 1;
                for (; lower >= 0; lower--)
                {
                    if (layers[lower].Groups.Count > 0)
                    {
                        break;
                    }
                }

                if (lower <= 0)
                {
                    continue;
                }

                PolygonSet baseLower = ClassicArea.ToSet(layers[lower].Base);
                PolygonSet overhang = ClassicGeo.DifferenceEx(ClassicGeo.OffsetEx(baseLower, (float)(-2.0 * Scale(_s.SupportExtrusionWidth))), ClassicArea.ToSet(ts.Base));
                overhangs.Add(Infill.InfillGeometry.Rings(overhang));
                contours.Add(Infill.InfillGeometry.Rings(baseLower));
                lowerOf[lower] = overhangs.Count - 1;
            }

            Infill.Lightning.LightningGenerator generator = Geo(0, g => new Infill.Lightning.LightningGenerator(
                g.Infill, contours, overhangs, p, Infill.Lightning.LightningCrossing.Quirk((0, 0)), _parallel.CancellationToken));
            foreach ((int lower, int index) in lowerOf)
            {
                layers[lower].Lightning = generator.Layer(index);
            }
        }

        private void DrawLayer(SupportGeo g, int layer, ClassicDrawLayer ts)
        {
            List<ClassicNode> cur = _nodes[layer];
            if (cur.Count == 0)
            {
                ts.PrintZ = 0;
                ts.Height = 0;
                return;
            }

            ts.PrintZ = _h[layer].PrintZ;
            ts.Height = _h[layer].Height;
            int obj = _h[layer].ObjLayer;
            ts.ObjLayer = obj;
            if (ts.Height < Eps)
            {
                return;
            }

            double maxBase = 0, maxRoof = 0, maxRoof1 = 0;
            bool floorAsBase = false;
            bool needExtraWall = false;
            PolygonSet? collisionTail = null, collisionBase = null;
            PolygonSet Collision(bool sharpTail)
            {
                PolygonSet? c = sharpTail ? collisionTail : collisionBase;
                if (c is null || c.Count == 0)
                {
                    float delta = (float)Scale(sharpTail ? _s.TopZDistance : obj == 0 ? _s.FirstLayerGap : _d.XyDistance);
                    c = ClassicGeo.OffsetEx(_d.Outline(obj), delta);
                    if (_s.TopZDistance > Eps)
                    {
                        float accum = 0;
                        for (int id = obj + 1; id < _d.LayerCount; id++)
                        {
                            accum = (float)(accum + _obj[id].Height);
                            if (accum == 0 || accum > _s.TopZDistance)
                            {
                                break;
                            }

                            c = ClassicGeo.UnionEx(c, ClassicGeo.OffsetEx(_d.Outline(id), (float)Scale(_s.TopZDistance)));
                        }
                    }

                    if (sharpTail)
                    {
                        collisionTail = c;
                    }
                    else
                    {
                        collisionBase = c;
                    }
                }

                return c;
            }

            var baseSets = new List<PolygonSet>();
            var roofSets = new List<PolygonSet>();
            var roof1Sets = new List<PolygonSet>();
            var gapSets = new List<PolygonSet>();
            var polySets = new List<PolygonSet>(); // 多边形节点区域，按普通支撑打印
            foreach (ClassicNode node in cur)
            {
                _parallel.CancellationToken.ThrowIfCancellationRequested();
                PolygonSet area;
                bool tailCollision = node.IsSharpTail && node.DistanceToTop <= 0;
                if (node.Type == ClassicNodeType.Polygon || (node.DistanceToTop < 0 && !node.IsSharpTail))
                {
                    area = Expanded(g, node.Overhang);
                    area = ClassicGeo.DifferenceClippedEx(area, Collision(tailCollision));
                    if (node.Type == ClassicNodeType.Polygon)
                    {
                        polySets.Add(area);
                    }
                }
                else
                {
                    Point2[] circle = Circle(node);
                    area = ClassicTreeGrowth.AvoidObjectKeepLargest(g, circle, Collision(tailCollision));
                    if (node.NeedExtraWall)
                    {
                        needExtraWall = true;
                    }

                    if (_s.TopInterfaceLayers > 0 && !_s.OnBuildPlateOnly && node.Overhang.Count > 0
                        && (node.SupportRoofLayersBelow > _s.TransitionLayers || ((node.SupportRoofLayersBelow > 0 || node.DistanceToTop == 0) && !node.IsSharpTail)))
                    {
                        area = ClassicGeo.DifferenceClippedEx(Expanded(g, node.Overhang), Collision(tailCollision));
                    }
                }

                if (obj == 0 && !_s.Raft)
                {
                    double brim;
                    if (node.Type != ClassicNodeType.Polygon && !_s.AutoBrim)
                    {
                        brim = _s.TreeBrimWidth;
                    }
                    else
                    {
                        brim = _s.FirstLayerExpansion >= 0f ? _s.FirstLayerExpansion : 0.0;
                        for (int i = 0; i < area.Count; i++)
                        {
                            brim = Math.Max(brim, MomentToExpansion(area[i], _s.FirstLayerSupportSpeed, node.DistMmToTop));
                        }
                    }

                    area = ClassicGeo.SafeOffsetInc(area, (long)Scale(brim), Collision(false), (long)Scale(ClassicTreeParameters.MinBranchRadius * 0.5), 0, 1, _parallel.CancellationToken);
                }

                if (obj > 0 && node.DistanceToTop < 0)
                {
                    gapSets.Add(area);
                }
                else if (_s.TopInterfaceLayers > 0 && obj > 0 && node.SupportRoofLayersBelow > 0 && node.SupportRoofLayersBelow <= _s.TransitionLayers
                         && node.DistanceToTop >= _s.TopInterfaceLayers)
                {
                    roof1Sets.Add(area);
                    maxRoof1 = Math.Max(maxRoof1, node.DistMmToTop);
                }
                else if (_s.TopInterfaceLayers > 0 && obj > 0 && node.SupportRoofLayersBelow > 0)
                {
                    roofSets.Add(area);
                    maxRoof = Math.Max(maxRoof, node.DistMmToTop);
                }
                else
                {
                    baseSets.Add(area);
                    maxBase = Math.Max(maxBase, node.DistMmToTop);
                }
            }

            PolygonSet roof = Concat(roofSets), roof1 = Concat(roof1Sets), roofGap = Concat(gapSets), bas = Concat(baseSets), areaPoly = Concat(polySets);
            float lw = (float)_lineWidthScaled;
            roof = ClassicGeo.DifferenceClippedEx(ClassicGeo.Offset2Ex(roof, lw, -lw), Collision(false));
            roof = ClassicGeo.IntersectEx(roof, _s.MachineBorder);
            roof = ClassicGeo.UnionEx(roof);
            roof1 = ClassicGeo.DifferenceClippedEx(ClassicGeo.Offset2Ex(roof1, lw, -lw), Collision(false));
            roof1 = ClassicGeo.UnionEx(roof1);
            roof = ClassicGeo.DifferenceEx(roof, roof1);
            roof1 = ClassicGeo.IntersectEx(roof1, _s.MachineBorder);
            var roofKeep = new List<Polygon>();
            var roof1List = new List<Polygon>();
            for (int i = 0; i < roof1.Count; i++)
            {
                roof1List.Add(roof1[i]);
            }

            for (int i = 0; i < roof.Count; i++)
            {
                if (TreeGeometry.Area(PolygonSet.Create([roof[i]])) < Scale(1.0) * Scale(1.0) && maxRoof > Eps)
                {
                    roof1List.Add(roof[i]);
                    continue;
                }

                roofKeep.Add(roof[i]);
            }

            roof = PolygonSet.Create(roofKeep);
            roof1 = PolygonSet.Create(roof1List);
            PolygonSet roofs = Concat([roof1, roof, roofGap]);
            bas = ClassicGeo.DifferenceEx(bas, SupportGeo.Trim(roofs, bas, 0));
            bas = ClassicGeo.IntersectEx(bas, _s.MachineBorder);
            if (_square)
            {
                bas = ClassicGeo.SimplifyEach(bas, Scale(_s.LineWidth / 2), _parallel.CancellationToken);
            }

            PolygonSet floor = PolygonSet.Empty;
            if (bas.Count > 0 && !_s.OnBuildPlateOnly && (_s.BottomGap > Eps || _s.BottomInterfaceLayers > 0))
            {
                (bas, floor, floorAsBase) = BottomContacts(g, layer, obj, ts, bas);
            }

            if (bas.Count > 0)
            {
                List<Point2[]> trimming = TrimRegions(g, ts);
                if (trimming.Count > 0)
                {
                    bas = ClassicGeo.DifferenceEx(bas, trimming);
                }
            }

            ts.Base = ClassicArea.From(bas);
            ts.Roof = ClassicArea.From(roof);
            ts.Floor = ClassicArea.From(floor);
            ts.Roof1st = ClassicArea.From(roof1);
            ts.RoofGap = ClassicArea.From(roofGap);
            foreach (ClassicArea a in ts.Base)
            {
                var grp = new ClassicAreaGroup(a, ClassicAreaType.Base, maxBase);
                grp.NeedInfill = ClassicTreeGrowth.Overlaps(a.ToSet(), areaPoly);
                grp.NeedExtraWall = needExtraWall && !grp.NeedInfill;
                ts.Groups.Add(grp);
            }

            foreach (ClassicArea a in ts.Roof)
            {
                ts.Groups.Add(new ClassicAreaGroup(a, ClassicAreaType.Roof, maxRoof));
            }

            foreach (ClassicArea a in ts.Floor)
            {
                ts.Groups.Add(new ClassicAreaGroup(a, ClassicAreaType.Floor, 10000) { InterfaceAsBase = floorAsBase });
            }

            foreach (ClassicArea a in ts.Roof1st)
            {
                ts.Groups.Add(new ClassicAreaGroup(a, ClassicAreaType.Roof1stLayer, maxRoof1));
            }

            var lslices = new List<Polygon>();
            foreach (ClassicAreaGroup grp in ts.Groups)
            {
                EraseSmallHoles(g, grp.Area, ts.Groups);
                if (layer < _s.BrimSkirtLayers)
                {
                    lslices.Add(grp.Area.ToPolygon());
                }
            }

            ts.Lslices = ClassicGeo.UnionEx(PolygonSet.Create(lslices));
        }

        /// <summary>悬垂区：外轮廓点数 &gt; 100 或孔多于 1 个时原样，否则外扩 xy 距离。</summary>
        private PolygonSet Expanded(SupportGeo g, PolygonSet overhang)
        {
            if (overhang.Count == 0)
            {
                return overhang;
            }

            Polygon o = overhang[0];
            return o.Outer.Length > 100 || o.HoleCount > 1 ? overhang : ClassicGeo.OffsetEx(overhang, (float)Scale(_d.XyDistance));
        }

        /// <summary>节点的圆：按半径比缩放；非方形且两向移动都 &gt; 0.001 时沿移动方向拉成椭圆。</summary>
        private Point2[] Circle(ClassicNode node)
        {
            var c = new Point2[_branchCircle.Length];
            double scale = node.Radius / _s.BranchRadius;
            double moveX = node.Movement.X / (scale * _branchRadiusScaled);
            double moveY = node.Movement.Y / (scale * _branchRadiusScaled);
            if (!_square && Math.Abs(moveX) > 0.001 && Math.Abs(moveY) > 0.001)
            {
                double inv = 0.5 / (0.01 + Math.Sqrt((moveX * moveX) + (moveY * moveY)));
                double m0 = scale * (1 + (moveX * moveX * inv));
                double m1 = scale * (0 + (moveX * moveY * inv));
                double m2 = scale * (0 + (moveX * moveY * inv));
                double m3 = scale * (1 + (moveY * moveY * inv));
                for (int i = 0; i < c.Length; i++)
                {
                    Point2 v = _branchCircle[i];
                    var t = new Point2(Round((m0 * v.X) + (m1 * v.Y)), Round((m2 * v.X) + (m3 * v.Y)));
                    c[i] = new Point2(node.Position.X + t.X, node.Position.Y + t.Y);
                }
            }
            else
            {
                for (int i = 0; i < c.Length; i++)
                {
                    Point2 v = _branchCircle[i];
                    c[i] = new Point2(Round(v.X * scale) + node.Position.X, Round(v.Y * scale) + node.Position.Y);
                }
            }

            return c;
        }

        /// <summary>
        /// 底部接触带〔Lix TreeSupport.cpp〕：基体每块向下找各物体层 stTop ∪ stBottom 与之相交的层作接触带（按 z 升序）；层顶不低于带 z 时，
        /// 落在底部间隙内则减去带面，落在底盖高度内则（首次定底盖是否按基体出）取带面 ∩ 块外扩线宽 再 ∩ 块作底盖，块减底盖外扩 10 nm；间隙清空的块丢弃。
        /// </summary>
        private (PolygonSet Base, PolygonSet Floor, bool FloorAsBase) BottomContacts(SupportGeo g, int layer, int obj, ClassicDrawLayer ts, PolygonSet bas)
        {
            double interfaceHeight = _s.BottomInterfaceLayers > 0 ? _s.BottomInterfaceLayers * _s.SlicingLayerHeight : 0.0;
            double top = ts.PrintZ;
            double bottom = ts.BottomZ;
            bool floorAsBase = false;
            var newBase = new List<PolygonSet>();
            var newFloor = new List<PolygonSet>();
            for (int k = 0; k < bas.Count; k++)
            {
                PolygonSet comp = PolygonSet.Create([bas[k]]);
                var bands = new List<(double Z, List<Point2[]> Surfaces)>();
                for (int idx = obj + 1; idx-- > 0;)
                {
                    ClassicObjectLayer below = _obj[idx];
                    var surf = new List<Point2[]>(below.TopRings.Count + below.BottomRings.Count);
                    surf.AddRange(below.TopRings);
                    surf.AddRange(below.BottomRings);
                    if (surf.Count == 0)
                    {
                        continue;
                    }

                    if (ClassicGeo.IntersectEx(comp, surf).Count > 0)
                    {
                        bands.Add((below.PrintZ, surf));
                    }
                }

                if (bands.Count == 0)
                {
                    newBase.Add(comp);
                    continue;
                }

                (double Z, List<Point2[]> Surfaces)[] sorted = [.. bands];
                Collections.StableSort.Sort(sorted, Comparer<(double Z, List<Point2[]> Surfaces)>.Create(static (a, b) => a.Z.CompareTo(b.Z)));
                bool idSet = false;
                bool anyGapCleared = false;
                foreach ((double z, List<Point2[]> surfaces) in sorted)
                {
                    double gapTop = z + _s.BottomGap;
                    if (!(top >= z - Eps))
                    {
                        continue;
                    }

                    if (_s.BottomGap > Eps && bottom < gapTop - Eps)
                    {
                        anyGapCleared = true;
                        comp = ClassicGeo.DifferenceEx(comp, surfaces);
                    }

                    if (_s.BottomInterfaceLayers > 0 && bottom >= gapTop - Eps && bottom < gapTop + interfaceHeight - Eps)
                    {
                        if (!idSet)
                        {
                            int first = layer;
                            while (first > 0)
                            {
                                if (_h[first - 1].PrintZ <= gapTop + Eps)
                                {
                                    break;
                                }

                                first--;
                            }

                            if (_s.BottomBaseInterfaceLayers > 0)
                            {
                                int idx = Math.Max(0, layer - first);
                                int start = Math.Max(0, _s.BottomInterfaceLayers - _s.BottomBaseInterfaceLayers);
                                floorAsBase = idx >= start;
                            }

                            idSet = true;
                        }

                        PolygonSet band = ClassicGeo.UnionRingsEx(surfaces);
                        if (band.Count > 0)
                        {
                            PolygonSet margin = ClassicGeo.OffsetEx(comp, (float)Scale(_s.SupportExtrusionWidth));
                            band = ClassicGeo.IntersectEx(band, margin);
                        }

                        PolygonSet iface = band.Count == 0 ? PolygonSet.Empty : ClassicGeo.IntersectEx(comp, band);
                        if (iface.Count > 0)
                        {
                            newFloor.Add(iface);
                            comp = ClassicGeo.DifferenceEx(comp, ClassicGeo.OffsetEx(iface, 10f));
                        }
                    }
                }

                if (anyGapCleared && comp.Count == 0)
                {
                    continue;
                }

                if (comp.Count > 0)
                {
                    newBase.Add(comp);
                }
            }

            return (Concat(newBase), Concat(newFloor), floorAsBase);
        }

        /// <summary>
        /// 原版 get_trim_support_regions(层, 0, gap_object_support, 0)：从层底 − 底距 + ε 起的物体层到层顶 + ε 为止，
        /// 每个 lslice 按尖尾 0.2 mm、与支撑层重叠 0（xy 间隙参数为 0）、否则 0.2 mm 方角外扩；非零顶距且开厚桥时继续向上，各区域底桥面按桥高判重叠外扩。
        /// </summary>
        private List<Point2[]> TrimRegions(SupportGeo g, ClassicDrawLayer ts)
        {
            const double SharpTailGap = 0.2f;
            const double NoOverlapGap = 0.2f;
            var rings = new List<Point2[]>();
            double zThreshold = ts.BottomZ - _s.BottomGap + Eps;
            int i = 0;
            while (i < _obj.Count && !(_obj[i].PrintZ >= zThreshold))
            {
                i++;
            }

            for (; i < _obj.Count; i++)
            {
                ClassicObjectLayer ol = _obj[i];
                if (ol.BottomZ > ts.PrintZ - Eps)
                {
                    break;
                }

                bool overlap = LayersOverlap(ts, ol, 0);
                for (int k = 0; k < ol.Lslices.Count; k++)
                {
                    PolygonSet island = PolygonSet.Create([ol.Lslices[k]]);
                    bool tail = ol.SharpTails.Count > 0 && ClassicGeo.IntersectEx(island, ol.SharpTails).Count > 0;
                    double off = tail ? Scale(SharpTailGap) : overlap ? 0 : Scale(NoOverlapGap);
                    AddRings(rings, ClassicGeo.OffsetPolys(island, (float)off, JoinKind.Square, 0));
                }
            }

            if (!_s.ZeroGapTop && _s.ThickBridges)
            {
                for (; i < _obj.Count; i++)
                {
                    ClassicObjectLayer ol = _obj[i];
                    bool some = false;
                    foreach (ClassicRegionBridge r in ol.Regions)
                    {
                        if (ol.PrintZ - r.BridgingHeight > ts.PrintZ - Eps)
                        {
                            break;
                        }

                        some = true;
                        bool overlap = LayersOverlap(ts, ol, r.BridgingHeight);
                        double off = overlap ? 0 : Scale(NoOverlapGap);
                        AddRings(rings, ClassicGeo.OffsetPolys(r.BottomBridge, (float)off, JoinKind.Square, 0));
                    }

                    if (!some)
                    {
                        break;
                    }
                }
            }

            return rings;
        }

        private static bool LayersOverlap(ClassicDrawLayer s, ClassicObjectLayer o, double bridgingHeight)
        {
            if (Math.Abs(s.PrintZ - o.PrintZ) < Eps)
            {
                return true;
            }

            double lh = bridgingHeight > Eps ? bridgingHeight : o.Height;
            if (s.PrintZ < o.PrintZ && s.PrintZ > o.PrintZ - lh)
            {
                return true;
            }

            return s.PrintZ > o.PrintZ && s.BottomZ < o.PrintZ - Eps;
        }

        /// <summary>原版 erase_small_area_group_holes：两向包围盒都 &lt; 2 mm 的孔，除非（转逆时针后）与本层其他分组区域的交面积 &gt; (0.02 mm)²，否则删去。</summary>
        private static void EraseSmallHoles(SupportGeo g, ClassicArea area, List<ClassicAreaGroup> groups)
        {
            double edge = Scale(2.0);
            double degenerate = Scale(0.02) * Scale(0.02);
            bool any = false;
            foreach (ClassicHole h in area.Holes)
            {
                if (IsSmall(h.Points, edge))
                {
                    any = true;
                    break;
                }
            }

            if (!any)
            {
                return;
            }

            var others = new List<Polygon>(groups.Count);
            foreach (ClassicAreaGroup grp in groups)
            {
                if (grp.Area != area)
                {
                    others.Add(grp.Area.ToPolygon());
                }
            }

            PolygonSet otherSet = PolygonSet.Create(others);
            for (int k = 0; k < area.Holes.Count;)
            {
                Point2[] hole = area.Holes[k].Points;
                if (IsSmall(hole, edge))
                {
                    var outer = (Point2[])hole.Clone();
                    if (C1.Clipper.Orientation(Clipper1Ops.ToPath(outer)) == false)
                    {
                        Array.Reverse(outer);
                    }

                    List<List<C1.IntPoint>> clip = Clipper1Ops.ToPaths(otherSet);
                    PolygonSet ov = clip.Count == 0 ? PolygonSet.Empty : RingBool(C1.ClipType.ctIntersection, [Clipper1Ops.ToPath(outer)], clip);
                    double ovArea = 0;
                    for (int q = 0; q < ov.Count; q++)
                    {
                        ovArea += TreeGeometry.Area(PolygonSet.Create([ov[q]]));
                    }

                    if (ovArea > degenerate)
                    {
                        k++;
                        continue;
                    }

                    area.Holes.RemoveAt(k);
                }
                else
                {
                    k++;
                }
            }
        }

        private static bool IsSmall(Point2[] ring, double edge)
        {
            BoundingBox2 b = BoundingBox2.Of(ring);
            return b.Max.X - b.Min.X < edge && b.Max.Y - b.Min.Y < edge;
        }

        /// <summary>界面编号：交错图样时顶盖 / 顶盖首层按出现顶盖的层累计编号，底盖另计；否则保持 0。</summary>
        private void AssignInterfaceIds(ClassicDrawLayer[] layers)
        {
            int roofId = 0, floorId = 0;
            foreach (ClassicDrawLayer ts in layers)
            {
                bool hasRoof = false, hasFloor = false;
                foreach (ClassicAreaGroup grp in ts.Groups)
                {
                    if (grp.Type is ClassicAreaType.Roof or ClassicAreaType.Roof1stLayer)
                    {
                        if (_s.Interlaced)
                        {
                            grp.InterfaceId = roofId;
                        }

                        hasRoof = true;
                    }
                    else if (grp.Type == ClassicAreaType.Floor)
                    {
                        if (_s.Interlaced)
                        {
                            grp.InterfaceId = floorId;
                        }

                        hasFloor = true;
                    }
                }

                if (hasRoof)
                {
                    roofId++;
                }

                if (hasFloor)
                {
                    floorId++;
                }
            }
        }

        private sealed class HoleInfo(int count, Point2 direction, Point2 far)
        {
            public int Count = count;
            public Point2 Direction = direction;
            public Point2 Far = far;
        }

        /// <summary>
        /// 孔洞下传（不填充时）〔Lix TreeSupport.cpp〕：自顶向下，基体每个孔对下方最近非空层的每个分组（原版内层判断误用外层类型，等于不筛类型）：
        /// 孔首点在其外轮廓内且孔与其不相接时，孔朝最近点方向移半线宽、内缩四分之一线宽（方角）后加为其孔，记 25 层；否则孔有记录、次数 &gt; 0 且远点在其外轮廓内时，
        /// 按记录方向移、外扩半线宽后加为其孔，次数减 1、远点再移两倍方向。之后本层顶盖首层整块落在孔内的，并孔、减碰撞、减顶盖。
        /// </summary>
        private void PropagateHoles(ClassicDrawLayer[] layers)
        {
            var infos = new Dictionary<ClassicHole, HoleInfo>(ReferenceEqualityComparer.Instance);
            for (int layer = _nodes.Length - 1; layer > 0; layer--)
            {
                _parallel.CancellationToken.ThrowIfCancellationRequested();
                ClassicDrawLayer ts = layers[layer];
                if (_nodes[layer].Count == 0 || ts.Height < Eps || ts.Groups.Count == 0)
                {
                    continue;
                }

                int lower = layer - 1;
                for (; lower >= 0; lower--)
                {
                    if (layers[lower].Groups.Count > 0)
                    {
                        break;
                    }
                }

                if (lower < 0)
                {
                    continue;
                }

                List<ClassicAreaGroup> groupsLower = layers[lower].Groups;
                foreach (ClassicAreaGroup grp in ts.Groups)
                {
                    if (grp.Type != ClassicAreaType.Base)
                    {
                        continue;
                    }

                    foreach (ClassicHole hole in grp.Area.Holes)
                    {
                        foreach (ClassicAreaGroup low in groupsLower)
                        {
                            ClassicArea la = low.Area;
                            if (Contains(la.Contour, hole.Points[0]) && !IntersectsContour(hole.Points, la, out Point2 onPoly, out Point2 onEx, out Point2 farOnPoly))
                            {
                                Point2 dir = ClassicTreeGrowth.Normal(new Point2(onEx.X - onPoly.X, onEx.Y - onPoly.Y), _lineWidthScaled / 2);
                                Point2[] moved = Translate(hole.Points, dir);
                                List<List<C1.IntPoint>> exp = Clipper1Ops.RawOffset([Clipper1Ops.ToPath(moved)], (float)(-_lineWidthScaled / 4), C1.JoinType.jtSquare, 3.0);
                                if (exp.Count > 0)
                                {
                                    ClassicHole nh = PushHole(la, exp[0], infos);
                                    infos.TryAdd(nh, new HoleInfo(25, dir, farOnPoly));
                                }

                                break;
                            }

                            if (infos.TryGetValue(hole, out HoleInfo? info) && info.Count > 0 && Contains(la.Contour, info.Far))
                            {
                                Point2[] moved = Translate(hole.Points, info.Direction);
                                List<List<C1.IntPoint>> exp = Clipper1Ops.RawOffset([Clipper1Ops.ToPath(moved)], (float)(_lineWidthScaled / 2), C1.JoinType.jtSquare, 3.0);
                                var far = new Point2(info.Far.X + (info.Direction.X * 2), info.Far.Y + (info.Direction.Y * 2));
                                if (exp.Count > 0)
                                {
                                    ClassicHole nh = PushHole(la, exp[0], infos);
                                    infos.TryAdd(nh, new HoleInfo(info.Count - 1, info.Direction, far));
                                }

                                break;
                            }
                        }

                        foreach (ClassicArea roof1 in ts.Roof1st)
                        {
                            bool inside = true;
                            foreach (Point2 pt in roof1.Contour)
                            {
                                if (!Contains(hole.Points, pt))
                                {
                                    inside = false;
                                    break;
                                }
                            }

                            if (!inside)
                            {
                                continue;
                            }

                            var re = (Point2[])hole.Points.Clone();
                            bool ccw = C1.Clipper.Orientation(Clipper1Ops.ToPath(roof1.Contour));
                            if (C1.Clipper.Orientation(Clipper1Ops.ToPath(re)) != ccw)
                            {
                                Array.Reverse(re);
                            }

                            List<List<C1.IntPoint>> sol = Clipper1Ops.Boolean(C1.ClipType.ctUnion, [Clipper1Ops.ToPath(roof1.Contour), Clipper1Ops.ToPath(re)], []);
                            if (sol.Count > 0)
                            {
                                roof1.Contour = FromPath(sol[0]);
                            }

                            PolygonSet tmp = ClassicGeo.DifferenceEx(ClassicGeo.DifferenceEx(roof1.ToSet(), _d.Collision(0, _h[layer].ObjLayer)), ClassicArea.ToSet(ts.Roof));
                            if (tmp.Count > 0)
                            {
                                roof1.Assign(tmp[0]);
                            }

                            break;
                        }
                    }
                }
            }
        }

        /// <summary>追加孔：孔表满时按 MSVC STL 规则扩容，扩容使该区域已有孔的下传记录失效（原版记录以孔环地址为键，扩容后地址变了）。</summary>
        private static ClassicHole PushHole(ClassicArea a, List<C1.IntPoint> path, Dictionary<ClassicHole, HoleInfo> infos)
        {
            if (a.Holes.Count == a.HoleCapacity)
            {
                a.HoleCapacity = MsvcStl.VectorGrowth(a.HoleCapacity, a.Holes.Count + 1);
                foreach (ClassicHole h in a.Holes)
                {
                    infos.Remove(h);
                }
            }

            var nh = new ClassicHole(FromPath(path));
            a.Holes.Add(nh);
            return nh;
        }

        /// <summary>
        /// 原版 draw_circles 内 intersects_contour：区域各环作闭合折线与孔（作外轮廓）求交为空时返回 false（三个输出点保持原点）；否则在孔各顶点与区域各环最近顶点间
        /// 找最近（float 记录）与最远，任一距离² &lt; 0.01 mm² 即返回 true，否则 false。
        /// </summary>
        private static bool IntersectsContour(Point2[] poly, ClassicArea ex, out Point2 onPoly, out Point2 onEx, out Point2 farOnPoly)
        {
            onPoly = default;
            onEx = default;
            farOnPoly = default;
            var c = new C1.Clipper();
            AddClosedPolyline(c, ex.Contour);
            foreach (ClassicHole h in ex.Holes)
            {
                AddClosedPolyline(c, h.Points);
            }

            c.AddPath(Clipper1Ops.ToPath(poly), C1.PolyType.ptClip, true);
            var tree = new C1.PolyTree();
            c.Execute(C1.ClipType.ctIntersection, tree, C1.PolyFillType.pftNonZero, C1.PolyFillType.pftNonZero);
            if (C1.Clipper.OpenPathsFromPolyTree(tree).Count == 0)
            {
                return false;
            }

            float minDist = float.MaxValue;
            float maxDist = 0;
            foreach (Point2 from in poly)
            {
                for (int i = 0; i <= ex.Holes.Count; i++)
                {
                    Point2[] ring = i == 0 ? ex.Contour : ex.Holes[i - 1].Points;
                    Point2 cand = Closest(ring, from);
                    double d2 = ClassicTreeGrowth.VSize2(new Point2(cand.X - from.X, cand.Y - from.Y));
                    if (d2 < minDist)
                    {
                        minDist = (float)d2;
                        onPoly = from;
                        onEx = cand;
                    }

                    if (d2 > maxDist)
                    {
                        maxDist = (float)d2;
                        farOnPoly = from;
                    }

                    if (d2 < 0.01)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static void AddClosedPolyline(C1.Clipper c, Point2[] ring)
        {
            List<C1.IntPoint> pl = Clipper1Ops.ToPath(ring);
            pl.Add(pl[0]);
            c.AddPath(pl, C1.PolyType.ptSubject, false);
        }

        private static Point2 Closest(Point2[] ring, Point2 p)
        {
            int idx = 0;
            double best = Dist(ring[0], p);
            for (int i = 1; i < ring.Length; i++)
            {
                double d = Dist(ring[i], p);
                if (d < best)
                {
                    best = d;
                    idx = i;
                }
            }

            return ring[idx];
        }

        private static double Dist(Point2 a, Point2 b)
        {
            double dx = a.X - b.X, dy = a.Y - b.Y;
            return Math.Sqrt((dx * dx) + (dy * dy));
        }

        private static bool Contains(Point2[] ring, Point2 p)
        {
            int r = C1.Clipper.PointInPolygon(new C1.IntPoint(p.X, p.Y), Clipper1Ops.ToPath(ring));
            return r == -1 || r % 2 == 1;
        }

        private static Point2[] Translate(Point2[] ring, Point2 d)
        {
            var o = new Point2[ring.Length];
            for (int i = 0; i < ring.Length; i++)
            {
                o[i] = new Point2(ring[i].X + d.X, ring[i].Y + d.Y);
            }

            return o;
        }

        private static Point2[] FromPath(List<C1.IntPoint> path)
        {
            var o = new Point2[path.Count];
            for (int i = 0; i < path.Count; i++)
            {
                o[i] = new Point2(path[i].X, path[i].Y);
            }

            return o;
        }

        private static List<List<C1.IntPoint>> Paths(List<Point2[]> rings)
        {
            var r = new List<List<C1.IntPoint>>(rings.Count);
            foreach (Point2[] ring in rings)
            {
                r.Add(Clipper1Ops.ToPath(ring));
            }

            return r;
        }

        private static void AddRings(List<Point2[]> rings, PolygonSet s)
        {
            for (int i = 0; i < s.Count; i++)
            {
                rings.AddRange(s[i].Rings());
            }
        }

        private static PolygonSet RingBool(C1.ClipType op, List<List<C1.IntPoint>> subject, List<List<C1.IntPoint>> clip)
        {
            C1.PolyTree? tree = Clipper1Ops.BooleanTree(op, subject, clip);
            return tree is null ? PolygonSet.Empty : Clipper1Ops.FromTree(tree.Childs);
        }

        private static PolygonSet Concat(List<PolygonSet> sets)
        {
            var ps = new List<Polygon>();
            foreach (PolygonSet s in sets)
            {
                for (int i = 0; i < s.Count; i++)
                {
                    ps.Add(s[i]);
                }
            }

            return PolygonSet.Create(ps);
        }

        /// <summary>原版 ExPolygon::map_moment_to_expansion：高或速度 ≤ 0 为 0；否则按形心二阶矩（各环先转逆时针积分，孔扣除，形心四舍五入到 nm）求高宽比项，宽 = clamp(η · 速度, 1, 10)。</summary>
        internal static double MomentToExpansion(Polygon p, double speed, double height)
        {
            if (height <= 0 || speed <= 0)
            {
                return 0;
            }

            (double smx, double smy) = ClassicGeo.SecondMoment(p);
            const double Sf = 0.000001;
            double ixx = smx * Math.Pow(Sf, 4);
            double iyy = smy * Math.Pow(Sf, 4);
            BoundingBox2 b = BoundingBox2.Of(p.Outer);
            double bx = b.Max.X - b.Min.X;
            double by = b.Max.Y - b.Min.Y;
            double eta = Math.Max(height / ixx * (by * Sf), height / iyy * (bx * Sf)) * height / 1920;
            double w = eta * speed;
            return Math.Max(Math.Min(w, 10.0), 1.0);
        }
    }
}
