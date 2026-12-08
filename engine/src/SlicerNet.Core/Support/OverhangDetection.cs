using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.Simplification;

namespace SlicerNet.Core.Support;

/// <summary>悬垂的类型标记。可组合：一个簇可同时为悬臂与"小"等〔Lix：TreeSupport.hpp 的类型位〕。有机树只区分"纯尖尾"（外扩 0.2 mm 交给生长）与其余。</summary>
[Flags]
public enum OverhangKind : byte
{
    Normal = 0,
    SharpTail = 1,
    Cantilever = 1 << 1,
    Small = 1 << 2,
    BigFlat = 1 << 3,
    ThinPlate = 1 << 4,
}

/// <summary>一块带类型的悬垂（任务坐标，nm）。</summary>
public sealed record TypedOverhang(Polygon Area, OverhangKind Kind);

/// <summary>悬垂检测的门限与开关。线宽为 0 号头的检测线宽，阈值角为 <see cref="CommonSupportParameters.ThresholdAngleDeg"/>（已 + 1° 并截到 ≤ 89°）。</summary>
public sealed record OverhangDetectionSettings(
    long LineWidthNm,
    double ThresholdAngleDeg,
    bool AutoType,
    int EnforceSupportLayers,
    bool RemoveSmallOverhangs,
    bool CriticalRegionsOnly,
    long MaxBridgeLengthNm)
{
    /// <summary>本物体 <c>enable_support</c> 的生效值：为假时检测入口直接返回、不出任何悬垂（强制层数窗口与增强体都不起作用），照原版〔Lix：TreeSupport.cpp <c>detect_overhangs</c>〕。
    /// </summary>
    public bool SupportEnabled { get; init; } = true;

    /// <summary>
    /// "深处保留"：被判为小悬垂的簇，若伸出下方累计轮廓 ⊕ 2.5·线宽之外，取消"小"标记、照常出支撑〔Snapmaker 2.4.1 / Lix：TreeSupport.cpp〕。
    /// 有机树 Bambu 版为假：Bambu 与上游 OrcaSlicer 2.5.2 的 detect_overhangs 都没有这一步。
    /// </summary>
    public bool KeepDeepSmall { get; init; } = true;

    /// <summary>由参数推导的输入与结果组装（<c>support_type</c> 为 <c>tree(auto)</c> / <c>normal(auto)</c> 时为 auto）。</summary>
    public static OverhangDetectionSettings From(SupportParameterInputs inputs, CommonSupportParameters common, int enforceSupportLayers)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(common);
        return new OverhangDetectionSettings(
            common.DetectLineWidthNm, common.ThresholdAngleDeg, inputs.SupportType is "tree(auto)" or "normal(auto)", enforceSupportLayers,
            inputs.RemoveSmallOverhang, inputs.CriticalRegionsOnly, common.MaxBridgeLengthNm);
    }
}

/// <summary>一层的检测输入：lslices（该层全部区域之并，象脚补偿之前〔Lix：PrintObjectSlice.cpp 把补偿层的 lslices 换回未补偿值〕）、层厚、层顶（相对 z_b）、切片高度（相对 z_b；竖直强制点按它定层）。
/// </summary>
public sealed record OverhangLayerInput(PolygonSet Slices, long ThicknessNm, long PrintZNm, long SliceZNm)
{
    /// <summary>去桥（<c>max_bridge_length</c> &gt; 0）用的各区域数据，按区域次序；不去桥时为 null。</summary>
    internal IReadOnlyList<BridgeRegion>? Bridges { get; init; }
}

/// <summary>一个实例的检测输入。<see cref="Enforcers"/> / <see cref="Blockers"/> 按层（可以比层数短或为空）；<see cref="VerticalEnforcerPoints"/>
/// 为竖直强制点（z 为相对 z_b 的切片高度口径，nm），只来自涂装强制面。</summary>
public sealed record OverhangInput(
    IReadOnlyList<OverhangLayerInput> Layers,
    IReadOnlyList<PolygonSet> Enforcers,
    IReadOnlyList<PolygonSet> Blockers,
    IReadOnlyList<Point3> VerticalEnforcerPoints);

/// <summary>一层的检测结果（P6s 内部的中间结果）：带类型的悬垂、悬臂区（阻断之后）、交给生长的悬垂区 <see cref="TreeOverhang"/>（纯尖尾外扩 0.2 mm、竖直强制点成 0.5 mm 圆，求并）。</summary>
public sealed record OverhangLayer(IReadOnlyList<TypedOverhang> Typed, PolygonSet Cantilevers, PolygonSet TreeOverhang);

/// <summary>一个实例的检测结果，按层号。<see cref="TooManyOverhangs"/> 为"悬垂过多"降级是否触发。</summary>
public sealed record OverhangResult(IReadOnlyList<OverhangLayer> Layers, bool TooManyOverhangs)
{
    /// <summary>各层可挤出截面（原版 <c>lslices_extrudable</c>）；经典树接触点用，有机树不读。</summary>
    public IReadOnlyList<PolygonSet> Extrudable { get; init; } = [];

    /// <summary>各层尖尾（原版 <c>Layer::sharp_tails</c>，含向上延伸的段；块不求并）；经典树成形用，有机树不读。</summary>
    public IReadOnlyList<PolygonSet> SharpTails { get; init; } = [];
}

/// <summary>
/// 树类悬垂检测。按原版阶段级行为自写，不逐函数对照、不翻译代码〔Lix：TreeSupport.cpp <c>detect_overhangs</c>〕。
/// <para>
/// 确定性：并行段（阶段 2、5、7、11）只按层独立计算、各写本层的槽位；跨层的累计（阶段 3、8、9、10）串行按层序。区域运算一律经 <see cref="RegionOps"/>（规范输出），结果与线程数无关。
/// </para>
/// <para>
/// 与原版的几何差异：多边形相交判定按"交集非空"（原版另把只在边界相接的情形计为相交）；层内悬垂块的次序按规范序（原版按 Clipper 输出序）；
/// 下方累计轮廓的简化用拓扑保持简化（原版 Douglas–Peucker），容差同为 0.2 mm；尖尾高度用 nm 整数累计（原版 float）。
/// </para>
/// </summary>
public static class OverhangDetection
{
    /// <summary>尖尾 / 小悬垂的固定门限〔Lix：TreeSupport.cpp〕：包围盒 6 mm、小悬垂长度 2 mm、尖尾最高 16 mm、强制体外扩 0.8 mm。</summary>
    private const long WellSupportedLengthNm = 6_000_000;
    private const long SmallOverhangLengthNm = 2_000_000;
    private const long SharpTailMaxHeightNm = 16_000_000;
    private const long EnforcerOffsetNm = 800_000;

    /// <summary>大平悬垂门限 10 mm〔Lix：SupportParameters.hpp〕。</summary>
    private const long BigOverhangNm = 10_000_000;

    /// <summary>悬臂"离有支撑边界 &gt; 3 mm"、悬臂基线外扩附加 0.1 mm〔Lix：TreeSupport.cpp〕。</summary>
    private const long CantileverDistanceNm = 3_000_000;
    private const long CantileverBaseExtraNm = 100_000;

    /// <summary>尖尾向上延伸：新增部分包围盒增长 5 mm、内缩 5 倍线宽〔Lix：TreeSupport.cpp〕。</summary>
    private const long SharpTailGrowthNm = 5_000_000;

    /// <summary>每层悬垂多于 100 块即"悬垂过多"〔Lix：TreeSupport.cpp〕。</summary>
    private const int TooManyOverhangs = 100;

    /// <summary>下方累计轮廓的简化容差 0.2 mm（原版 `g_config_tree_support_collision_resolution`）、阻断区外扩同值。</summary>
    private const long CollisionResolutionNm = 200_000;

    /// <summary>尖尾补悬垂时下层外扩量 0.0125 mm（原版 `SCALED_RESOLUTION`）。</summary>
    private const long ResolutionNm = 12_500;

    /// <summary>纯尖尾交给生长前外扩 0.2 mm；竖直强制点圆半径 0.5 mm、离散误差 25 nm〔Lix：TreeSupport3D.cpp〕。</summary>
    private const long SharpTailGrowNm = 200_000;
    private const long VerticalPointRadiusNm = 500_000;
    private const double VerticalPointCircleError = 25;

    /// <summary>原版缺省偏置的 miter 限制 3（`offset_ex` 缺省 jtMiter / 3）；"支撑面偏置"为方接（`SUPPORT_SURFACES_OFFSET_PARAMETERS`）。</summary>
    private const double DefaultMiterLimit = 3.0;

    /// <summary>检测一个实例。<paramref name="parallel"/> 只决定并行度与取消，不影响结果。<c>max_bridge_length</c> &gt; 0
    /// 的去桥本引擎判不支持（<c>SUPPORT_BRIDGE_REMOVAL</c>），走到这里即抛出。</summary>
    public static OverhangResult Detect(OverhangInput input, OverhangDetectionSettings settings, ParallelOptions parallel)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(parallel);
        if (!settings.SupportEnabled)
        {
            var none = new OverhangLayer[input.Layers.Count];
            Array.Fill(none, new OverhangLayer([], PolygonSet.Empty, PolygonSet.Empty));
            return new OverhangResult(none, false);
        }

        // 检测线宽为 line_width 原文（0 即 0，原版照检测：偏置量为 0），只拒负值。
        if (settings.LineWidthNm < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(settings), "detection line width must not be negative (S-SUP-001 3.2.1)");
        }

        return new Detector(input, settings, parallel).Run();
    }

    /// <summary>一次检测的工作状态（每层的槽位按层号写，并行段互不共享）。</summary>
    private sealed class Detector
    {
        private readonly OverhangInput _in;
        private readonly OverhangDetectionSettings _s;
        private readonly ParallelOptions _parallel;
        private readonly CancellationToken _ct;
        private readonly GeoWorkspacePool _pool = new();
        private readonly int _n;
        private readonly long _ew;

        private PolygonSet[] _extrudable = [];
        private PolygonSet[] _overhangs = [];
        private PolygonSet?[] _lowerOffset = [];
        private PolygonSet[] _enforced = [];
        private List<(Polygon Area, long HeightNm)>[] _tails = [];
        private List<Polygon>[] _cantilevers = [];
        private List<TypedOverhang>[] _typed = [];
        private PolygonSet?[] _below = [];
        private bool _detectTails = true;
        private bool _removeSmall;

        public Detector(OverhangInput input, OverhangDetectionSettings settings, ParallelOptions parallel)
        {
            _in = input;
            _s = settings;
            _parallel = parallel;
            _ct = parallel.CancellationToken;
            _n = input.Layers.Count;
            _ew = settings.LineWidthNm;
            _removeSmall = settings.RemoveSmallOverhangs;
        }

        public OverhangResult Run()
        {
            _extrudable = new PolygonSet[_n];
            _overhangs = new PolygonSet[_n];
            _lowerOffset = new PolygonSet?[_n];
            _enforced = new PolygonSet[_n];
            _tails = new List<(Polygon, long)>[_n];
            _cantilevers = new List<Polygon>[_n];
            _typed = new List<TypedOverhang>[_n];
            _below = new PolygonSet?[_n];
            for (int l = 0; l < _n; l++)
            {
                _overhangs[l] = PolygonSet.Empty;
                _enforced[l] = PolygonSet.Empty;
                _tails[l] = [];
                _cantilevers[l] = [];
                _typed[l] = [];
            }

            ForLayers(Extrudable);                              // 阶段 2
            ForLayers(LayerOverhangs);                          // 阶段 4（输入）、5
            bool tooMany = false;                               // 阶段 6：并行之前一次定下
            for (int l = 0; l < _n && !tooMany; l++)
            {
                tooMany = _overhangs[l].Count > TooManyOverhangs;
            }

            if (tooMany)
            {
                _detectTails = false;
                _removeSmall = false;
            }

            ForLayers(TailsAndCantilevers);                     // 阶段 7
            if (_s.AutoType && _detectTails)
            {
                for (int l = 1; l < _n; l++)                    // 阶段 8（串行：读下一层刚定下的尖尾）
                {
                    _ct.ThrowIfCancellationRequested();
                    ExtendTails(l);
                }
            }

            ClusterAndKeep();                                   // 阶段 3（按需）、9、10
            var layers = new OverhangLayer[_n];
            ForLayers(l => layers[l] = Finish(l));              // 阶段 11（各层只读本层与下层，层间独立）
            var tails = new PolygonSet[_n];
            for (int l = 0; l < _n; l++)
            {
                tails[l] = PolygonSet.Create(TailAreas(l));
            }

            return new OverhangResult(layers, tooMany) { Extrudable = _extrudable, SharpTails = tails };
        }

        // ------------------------------------------------------------ 阶段 2

        private void Extrudable(int l, Ops g)
        {
            PolygonSet s = _in.Layers[l].Slices;
            _extrudable[l] = g.Intersect(s, g.Offset(g.Offset(s, -(_ew / 2), JoinKind.Miter), _ew, JoinKind.Miter));
        }

        // ------------------------------------------------------------ 阶段 5

        private bool NeedsDetection(int l) => _s.AutoType || l <= Math.Max(0, _s.EnforceSupportLayers) || Enforcer(l).Count > 0;

        private PolygonSet Enforcer(int l) => l < _in.Enforcers.Count ? _in.Enforcers[l] : PolygonSet.Empty;

        private PolygonSet Blocker(int l) => l < _in.Blockers.Count ? _in.Blockers[l] : PolygonSet.Empty;

        /// <summary>层的悬垂偏移：强制层数以内（严格小于，原版此处与窗口的"含端点"不一致，照原版）为 −0.15·ew，否则 h_{l−1} / tanθ。</summary>
        private double LowerOffset(int l) =>
            l < _s.EnforceSupportLayers ? -0.15 * _ew : _in.Layers[l - 1].ThicknessNm / Math.Tan(_s.ThresholdAngleDeg * Math.PI / 180.0);

        /// <summary>原版传给 <c>offset_ex</c> 的单精度悬垂偏移：层厚先取单精度再除以 tanθ（mm），放大为 nm 后取单精度。</summary>
        private float LowerOffsetScaled(int l) =>
            l < _s.EnforceSupportLayers
                ? (float)(-0.15 * _ew)
                : (float)((double)(float)(_in.Layers[l - 1].ThicknessNm / 1e6) / Math.Tan(_s.ThresholdAngleDeg * Math.PI / 180.0) * 1e6);

        private void LayerOverhangs(int l, Ops g)
        {
            if (!NeedsDetection(l))
            {
                return;
            }

            PolygonSet curr = _extrudable[l];
            if (l == 0)
            {
                for (int i = 0; i < curr.Count; i++)
                {
                    BoundingBox2 b = Box(curr[i]);
                    if (!(Width(b) > WellSupportedLengthNm || Height(b) > WellSupportedLengthNm))
                    {
                        _tails[0].Add((curr[i], _in.Layers[0].ThicknessNm));
                    }
                }

                return;
            }

            PolygonSet lower = _extrudable[l - 1];
            PolygonSet lowerOffset = g.OffsetSurfaces(lower, LowerOffsetScaled(l));
            PolygonSet overhang = _s.AutoType || l <= Math.Max(0, _s.EnforceSupportLayers) ? g.DifferenceSurfaces(curr, lowerOffset) : PolygonSet.Empty;
            _lowerOffset[l] = lowerOffset;
            PolygonSet enf = Enforcer(l);
            if (enf.Count > 0)
            {
                PolygonSet enforced = g.Intersect(g.Difference(curr, lower), enf);
                if (enforced.Count > 0)
                {
                    // 外扩一些，使陡峭悬垂上的强制区同样生效。
                    enforced = g.Difference(g.Offset(enforced, EnforcerOffsetNm, JoinKind.Miter), lower);
                    overhang = g.Union([overhang, enforced]);
                    _enforced[l] = enforced;
                }
            }

            _overhangs[l] = overhang;
        }

        // ------------------------------------------------------------ 阶段 7

        /// <summary>尖尾与悬臂。本层悬垂多于 100 块时两项都跳过。判据照原版，见代码。</summary>
        private void TailsAndCantilevers(int l, Ops g)
        {
            if (l == 0 || !NeedsDetection(l) || _overhangs[l].Count > TooManyOverhangs)
            {
                return;
            }

            PolygonSet lower = _extrudable[l - 1];
            if (_s.AutoType && _detectTails)
            {
                PolygonSet curr = _enforced[l].Count > 0 ? g.Union([_extrudable[l], _enforced[l]]) : _extrudable[l];
                long noise = RoundNm(0.1 * _ew);
                long smallRadius = RoundNm(2.5 * _ew);
                Int128 bigArea2 = 2 * (Int128)BigOverhangNm * BigOverhangNm;
                for (int i = 0; i < curr.Count; i++)
                {
                    PolygonSet island = Single(curr[i]);
                    PolygonSet grown = g.Offset(island, noise, JoinKind.Miter);
                    bool tail = false;
                    if (!g.Overlaps(grown, lower) && Infill.Exact.Area2(island) < bigArea2)
                    {
                        BoundingBox2 b = Box(curr[i]);
                        if ((double)Width(b) * Height(b) < (double)BigOverhangNm * BigOverhangNm || g.Offset(island, -smallRadius, JoinKind.Miter).Count == 0)
                        {
                            tail = g.Offset(island, -noise, JoinKind.Miter).Count > 0;
                        }
                    }

                    if (tail && l >= 2 && g.Overlaps(grown, _extrudable[l - 2]))
                    {
                        tail = false; // 下两层托住
                    }

                    if (tail)
                    {
                        _tails[l].Add((curr[i], 0));
                    }
                }
            }

            PolygonSet support = g.OffsetSurfaces(lower, _ew);
            Point2[][] supportRings = [.. Rings(support)];
            double off = LowerOffset(l);
            PolygonSet baseArea = g.Offset(_lowerOffset[l] ?? PolygonSet.Empty, RoundNm(Math.Max(_ew - off, 0) + CantileverBaseExtraNm), JoinKind.Miter);
            PolygonSet over = _overhangs[l];
            for (int i = 0; i < over.Count; i++)
            {
                Polygon poly = over[i];
                bool cantilever = false;
                foreach (Point2[] ring in poly.Rings())
                {
                    bool floating = true;
                    foreach (Point2 p in ring)
                    {
                        if (Predicates.PointInRings(p, supportRings, FillRule.NonZero) != Containment.Outside)
                        {
                            floating = false;
                            break;
                        }
                    }

                    if (floating)
                    {
                        cantilever = true;
                        break;
                    }
                }

                if (!cantilever)
                {
                    PolygonSet boundary = g.Intersect(Single(poly), baseArea);
                    if (boundary.Count == 0)
                    {
                        continue;
                    }

                    List<Point2[]> boundaryRings = Rings(boundary);
                    double farthest = 0;
                    foreach (Point2 p in poly.Outer)
                    {
                        farthest = Math.Max(farthest, DistanceToRings(p, boundaryRings));
                    }

                    cantilever = farthest > CantileverDistanceNm;
                }

                if (cantilever)
                {
                    _cantilevers[l].Add(poly);
                }
            }
        }

        // ------------------------------------------------------------ 阶段 8

        private void ExtendTails(int l)
        {
            List<(Polygon Area, long HeightNm)> lowerTails = _tails[l - 1];
            if (lowerTails.Count == 0)
            {
                return;
            }

            var g = new Ops(null, _ct);
            var tailPieces = new List<PolygonSet>(lowerTails.Count);
            BoundingBox2 tailBox = BoundingBox2.Empty;
            foreach ((Polygon area, long _) in lowerTails)
            {
                tailPieces.Add(Single(area));
                tailBox = Merge(tailBox, Box(area));
            }

            PolygonSet tails = g.Union(tailPieces);
            PolygonSet curr = _extrudable[l];
            for (int i = 0; i < curr.Count; i++)
            {
                PolygonSet island = Single(curr[i]);
                PolygonSet supported = g.Intersect(island, tails);
                if (supported.Count == 0)
                {
                    continue;
                }

                BoundingBox2 sb = Box(supported);
                if (Width(sb) > WellSupportedLengthNm && Height(sb) > WellSupportedLengthNm)
                {
                    continue;
                }

                long accum = _in.Layers[l].ThicknessNm;
                for (int t = 0; t < lowerTails.Count; t++)
                {
                    if (g.Overlaps(tailPieces[t], island))
                    {
                        accum += lowerTails[t].HeightNm;
                        break;
                    }
                }

                if (accum > SharpTailMaxHeightNm)
                {
                    continue;
                }

                PolygonSet added = g.Difference(island, tails);
                BoundingBox2 ab = Box(added);
                if ((Width(ab) - Width(tailBox) > SharpTailGrowthNm && Height(ab) - Height(tailBox) > SharpTailGrowthNm)
                    || g.Offset(added, -5 * _ew, JoinKind.Miter).Count > 0)
                {
                    continue; // 面积长得快：已连上别的部分，或斜度足以自承
                }

                _tails[l].Add((curr[i], accum));
            }
        }

        // ---- 阶段 3、9、10 ----

        private sealed class Cluster
        {
            public readonly SortedDictionary<int, List<Polygon>> Layers = [];
            public readonly List<PolygonSet> Dilated = [];
            public BoundingBox2 Box = BoundingBox2.Empty;
            public int MinLayer = int.MaxValue;
            public int MaxLayer = int.MinValue;

            /// <summary>原版簇的外扩量：建簇时为 0，此后每次被试着并入（不论是否并入）即为 ew。</summary>
            public long Offset;
            public OverhangKind Kind;

            public int HeightLayers => MaxLayer - MinLayer + 1;

            public void Add(Polygon area, int layer, PolygonSet dilated, BoundingBox2 box)
            {
                if (!Layers.TryGetValue(layer, out List<Polygon>? list))
                {
                    list = [];
                    Layers.Add(layer, list);
                }

                list.Add(area);
                Dilated.Add(dilated);
                MinLayer = Math.Min(MinLayer, layer);
                MaxLayer = Math.Max(MaxLayer, layer);
                Box = Merge(Box, box);
            }

            public List<Polygon> At(int layer) => Layers.TryGetValue(layer, out List<Polygon>? list) ? list : [];
        }

        /// <summary>聚类（阶段 9）、小悬垂去除（阶段 10）与登记。串行：按层序、层内按规范序把悬垂块并入第一个"上一层有块、包围盒相接、且与本块 ⊕ ew 相交"的簇，否则建新簇。</summary>
        private void ClusterAndKeep()
        {
            var g = new Ops(null, _ct);
            var clusters = new List<Cluster>();
            for (int l = 0; l < _n; l++)
            {
                _ct.ThrowIfCancellationRequested();
                PolygonSet over = _overhangs[l];
                PolygonSet cant = Union(g, _cantilevers[l]);
                for (int i = 0; i < over.Count; i++)
                {
                    Polygon region = over[i];
                    Cluster? hit = null;
                    PolygonSet? dilated = null;
                    foreach (Cluster c in clusters)
                    {
                        c.Offset = _ew;
                        if (l < 1 || !c.Layers.TryGetValue(l - 1, out List<Polygon>? prev))
                        {
                            continue;
                        }

                        dilated ??= g.Offset(Single(region), _ew, JoinKind.Miter);
                        if (dilated.Count == 0 || !Touch(c.Box, Box(dilated)) || !g.Overlaps(PolygonSet.Create(prev), dilated))
                        {
                            continue;
                        }

                        c.Add(region, l, dilated, Box(dilated));
                        hit = c;
                        break;
                    }

                    if (hit is null)
                    {
                        hit = new Cluster();
                        PolygonSet self = Single(region);
                        hit.Add(region, l, self, Box(self)); // 建簇时外扩量为 0
                        clusters.Add(hit);
                    }

                    if (cant.Count > 0 && g.Overlaps(Single(region), cant))
                    {
                        hit.Kind |= OverhangKind.Cantilever;
                    }
                }
            }

            foreach (Cluster c in clusters)
            {
                _ct.ThrowIfCancellationRequested();
                PolygonSet merged = g.Union(c.Dilated);
                bool enforceAdd = false;
                if (_s.AutoType && _removeSmall)
                {
                    c.Kind &= ~OverhangKind.SharpTail;
                    for (int l = c.MinLayer; l <= c.MaxLayer; l++)
                    {
                        List<Polygon> at = c.At(l);
                        if (at.Count > 0 && _tails[l].Count > 0 && g.Overlaps(Union(g, TailAreas(l)), PolygonSet.Create(at)))
                        {
                            c.Kind |= OverhangKind.SharpTail;
                            break;
                        }
                    }

                    for (int l = c.MinLayer; l <= c.MaxLayer && l < _in.Enforcers.Count; l++)
                    {
                        List<Polygon> at = c.At(l);
                        if (Enforcer(l).Count > 0 && at.Count > 0 && g.Overlaps(Enforcer(l), PolygonSet.Create(at)))
                        {
                            enforceAdd = true;
                            break;
                        }
                    }

                    if (IsSmall(c, merged, g))
                    {
                        c.Kind |= OverhangKind.Small;
                    }
                    else
                    {
                        c.Kind &= ~OverhangKind.Small;
                    }

                    // 深处保留：小簇伸出下方累计轮廓 ⊕ 2.5·ew 之外的部分不空（扇贝形悬臂的凸起）；Bambu 版有机树不做（KeepDeepSmall）。
                    if ((c.Kind & OverhangKind.Small) != 0 && !enforceAdd && c.MinLayer >= 1 && _s.KeepDeepSmall)
                    {
                        PolygonSet deep = g.Difference(merged, g.Offset(Below(c.MinLayer - 1, g), RoundNm(2.5 * _ew), JoinKind.Miter));
                        if (deep.Count > 0)
                        {
                            c.Kind &= ~OverhangKind.Small;
                        }
                    }
                }

                if ((c.Kind & OverhangKind.Small) != 0 && !enforceAdd)
                {
                    continue;
                }

                // 大平 / 薄板分类〔Lix：check_polygon_node〕：只影响"只保留关键区"中的合并，有机树生长不读。
                PolygonSet belowEroded = g.Offset(Below(c.MinLayer - 1, g), -c.Offset, JoinKind.Miter);
                if (Infill.Exact.Area2(merged) > 2 * (Int128)BigOverhangNm * BigOverhangNm)
                {
                    c.Kind |= OverhangKind.BigFlat;
                }
                else if ((Width(c.Box) > BigOverhangNm || Height(c.Box) > BigOverhangNm) && c.MinLayer < 20 && !g.Overlaps(merged, belowEroded))
                {
                    c.Kind |= OverhangKind.ThinPlate;
                }

                foreach ((int l, List<Polygon> areas) in c.Layers)
                {
                    IReadOnlyList<Polygon> keep = areas;
                    if ((c.Kind & OverhangKind.Small) != 0)
                    {
                        // 小簇因接触强制区保留时，只留与强制区之交。
                        PolygonSet set = PolygonSet.Create(areas);
                        if (Enforcer(l).Count == 0 || !g.Overlaps(Enforcer(l), set))
                        {
                            continue;
                        }

                        keep = ToList(g.Intersect(set, Enforcer(l)));
                    }

                    foreach (Polygon p in keep)
                    {
                        _typed[l].Add(new TypedOverhang(p, c.Kind));
                    }
                }
            }
        }

        /// <summary>"小"的判据：尖尾、悬臂簇不算小；(i) 窄边与面积、高度的三项均值判据，或 (ii) 簇并集 ⊖ 2.5·ew 为空或包围盒两向都 &lt; 2 mm（原版此处另有"高度 &lt; 2 mm 的半数"一项，比较的是层数与 nm 数，
        /// 恒真）。</summary>
        private bool IsSmall(Cluster c, PolygonSet merged, Ops g)
        {
            if ((c.Kind & (OverhangKind.SharpTail | OverhangKind.Cantilever)) != 0)
            {
                return false;
            }

            bool allSmall = true;
            double sumWidth = 0, sumArea = 0;
            int layers = 0;
            foreach ((int _, List<Polygon> areas) in c.Layers)
            {
                PolygonSet set = PolygonSet.Create(areas);
                PolygonSet eroded = g.Offset(set, -(_ew / 2), JoinKind.Miter);
                long narrow = 0;
                for (int i = 0; i < eroded.Count; i++)
                {
                    BoundingBox2 b = Box(eroded[i]);
                    narrow = Math.Max(narrow, Math.Min(Width(b), Height(b)));
                }

                allSmall &= narrow <= _ew;
                sumWidth += narrow;
                sumArea += (double)Infill.Exact.Area2(set) / 2.0;
                layers++;
            }

            if (allSmall && sumWidth / layers < _ew / 2.0 && sumArea / layers < (double)SmallOverhangLengthNm * SmallOverhangLengthNm && c.HeightLayers < 3)
            {
                return true;
            }

            PolygonSet core = g.Offset(merged, -RoundNm(2.5 * _ew), JoinKind.Miter);
            BoundingBox2 cb = Box(core);
            return core.Count == 0 || (Width(cb) < SmallOverhangLengthNm && Height(cb) < SmallOverhangLengthNm);
        }

        private PolygonSet Below(int l, Ops g)
        {
            if (_below[l] is PolygonSet done)
            {
                return done;
            }

            int start = l;
            while (start > 0 && _below[start - 1] is null)
            {
                start--;
            }

            for (int k = start; k <= l; k++)
            {
                _ct.ThrowIfCancellationRequested();
                PolygonSet outline = Simplified(_in.Layers[k].Slices, g);
                _below[k] = k == 0 ? outline : g.Union([_below[k - 1]!, outline]);
            }

            return _below[l]!;
        }

        private PolygonSet Simplified(PolygonSet set, Ops g)
        {
            List<Point2[]> rings = Rings(set);
            if (rings.Count == 0)
            {
                return PolygonSet.Empty;
            }

            var elements = new SimplifyElement[rings.Count];
            for (int i = 0; i < elements.Length; i++)
            {
                elements[i] = SimplifyElement.Ring(rings[i]);
            }

            IReadOnlyList<Point2[]> simplified = PolylineSimplifier.Simplify(elements, CollisionResolutionNm, null, _ct).Elements;
            var kept = new List<Point2[]>(simplified.Count);
            foreach (Point2[] r in simplified)
            {
                if (r.Length >= 3)
                {
                    kept.Add(r);
                }
            }

            return g.UnionRings(kept);
        }

        private List<Polygon> TailAreas(int l)
        {
            var list = new List<Polygon>(_tails[l].Count);
            foreach ((Polygon area, long _) in _tails[l])
            {
                list.Add(area);
            }

            return list;
        }

        // ------------------------------------------------------------ 阶段 11

        /// <summary>
        /// 逐层收尾，次序：尖尾补悬垂 → 阻断 → 只保留关键区 → 加入尖尾悬垂。尖尾补悬垂：其余层取累计高度按 0.1 mm 取整后为 5 的倍数者（即每 0.5 mm 一次；原版注释写 1 mm，以代码为准）。
        /// 阻断：阻断区 ⊕ 0.2 mm 从带类型悬垂、悬臂与尖尾悬垂中减去。
        /// </summary>
        private void Finish(int l, Ops g, out OverhangLayer layer)
        {
            var tailOverhangs = new List<Polygon>();
            if (l == 0)
            {
                foreach ((Polygon area, long _) in _tails[0])
                {
                    tailOverhangs.Add(area);
                }
            }
            else if (_tails[l].Count > 0)
            {
                PolygonSet lowerGrown = g.Offset(_extrudable[l - 1], ResolutionNm, JoinKind.Miter);
                foreach ((Polygon area, long height) in _tails[l])
                {
                    PolygonSet rest = g.Difference(Single(area), lowerGrown);
                    if (rest.Count > 0 && (height / 100_000) % 5 == 0)
                    {
                        tailOverhangs.AddRange(ToList(rest));
                    }
                }
            }

            List<TypedOverhang> typed = _typed[l];
            List<Polygon> cantilevers = _cantilevers[l];
            PolygonSet blocker = Blocker(l);
            if (blocker.Count > 0)
            {
                PolygonSet b = g.Offset(blocker, CollisionResolutionNm, JoinKind.Miter);
                var filtered = new List<TypedOverhang>(typed.Count);
                foreach (TypedOverhang t in typed)
                {
                    foreach (Polygon p in ToList(g.Difference(Single(t.Area), b)))
                    {
                        filtered.Add(new TypedOverhang(p, t.Kind));
                    }
                }

                typed = filtered;
                cantilevers = ToList(g.Difference(Union(g, cantilevers), b));
                tailOverhangs = ToList(g.Difference(Union(g, tailOverhangs), b));
            }

            if (_s.CriticalRegionsOnly && _s.AutoType)
            {
                PolygonSet enf = Enforcer(l);
                var kept = new List<TypedOverhang>();
                if (l == 0 || enf.Count == 0)
                {
                    foreach (Polygon p in cantilevers)
                    {
                        kept.Add(new TypedOverhang(p, OverhangKind.Cantilever));
                    }
                }
                else
                {
                    PolygonSet near = g.Offset(enf, EnforcerOffsetNm, JoinKind.Miter);
                    var bigFlat = new List<Polygon>();
                    foreach (TypedOverhang t in typed)
                    {
                        IReadOnlyList<Polygon> parts;
                        if ((t.Kind & (OverhangKind.Cantilever | OverhangKind.SharpTail)) != 0)
                        {
                            parts = [t.Area];
                        }
                        else if (g.Overlaps(near, Single(t.Area)))
                        {
                            parts = ToList(g.Intersect(near, Single(t.Area)));
                        }
                        else
                        {
                            continue;
                        }

                        if ((t.Kind & OverhangKind.BigFlat) != 0)
                        {
                            bigFlat.AddRange(parts);
                        }
                        else
                        {
                            foreach (Polygon p in parts)
                            {
                                kept.Add(new TypedOverhang(p, t.Kind));
                            }
                        }
                    }

                    foreach (Polygon p in ToList(Union(g, bigFlat)))
                    {
                        kept.Add(new TypedOverhang(p, OverhangKind.BigFlat));
                    }
                }

                typed = kept;
            }

            var result = new List<TypedOverhang>(typed.Count + tailOverhangs.Count);
            result.AddRange(typed);
            foreach (Polygon p in tailOverhangs)
            {
                result.Add(new TypedOverhang(p, OverhangKind.SharpTail));
            }

            // 去桥（max_bridge_length > 0）〔Lix：TreeSupport.cpp、PrintObject.cpp，break_bridge = false〕。
            if (_s.MaxBridgeLengthNm > 0 && l > 0 && result.Count > 0 && _in.Layers[l].Bridges is { Count: > 0 } regions)
            {
                result = RemoveBridges(result, regions, _in.Layers[l - 1].Slices);
            }

            // 交给生长的悬垂区：纯尖尾（类型恰为尖尾）外扩 0.2 mm；竖直强制点在其所在层（切片高度 ≥ 点 z 的第一层，且不为第 0 层）成 0.5 mm 圆。
            var pieces = new List<PolygonSet>(result.Count + 1);
            foreach (TypedOverhang t in result)
            {
                pieces.Add(t.Kind == OverhangKind.SharpTail ? g.Offset(Single(t.Area), SharpTailGrowNm, JoinKind.Miter) : Single(t.Area));
            }

            List<Point2[]> circles = VerticalCircles(l);
            if (circles.Count > 0)
            {
                pieces.Add(g.UnionRings(circles));
            }

            layer = new OverhangLayer(result, Union(g, cantilevers), g.Union(pieces));
        }

        private List<TypedOverhang> RemoveBridges(List<TypedOverhang> typed, IReadOnlyList<BridgeRegion> regions, PolygonSet lowerSlices)
        {
            float fw = _s.LineWidthNm;
            double maxLength = _s.MaxBridgeLengthNm;
            var all = new List<List<Geo.Region.Clipper.Clipper1.IntPoint>>();
            foreach (BridgeRegion region in regions)
            {
                float w = region.FlowWidthNm;
                List<List<Geo.Region.Clipper.Clipper1.IntPoint>> bridges = BridgeRemoval.PerimeterStrips(
                    region.Perimeters, lowerSlices, 0.5f * fw, (long)fw, (0.5f * w) + 10f, maxLength + 10);
                for (int i = 0; i < region.BottomBridge.Count; i++)
                {
                    PolygonSet one = Single(region.BottomBridge[i]);
                    (long bw, long bh) = BoxSize(TreeGeometry.Box(one));
                    if (bw < maxLength && bh < maxLength)
                    {
                        bridges.AddRange(Geo.Region.Clipper.Clipper1Ops.ToPaths(one));
                    }
                }

                if (bridges.Count > 0)
                {
                    all.AddRange(Geo.Region.Clipper.Clipper1Ops.Union(bridges)); // 原版 diff(bridges, offset(空)) 照常过库
                }
            }

            if (all.Count == 0)
            {
                return typed;
            }

            BoundingBox2 box = BoundingBox2.Empty;
            foreach (List<Geo.Region.Clipper.Clipper1.IntPoint> path in all)
            {
                foreach (Geo.Region.Clipper.Clipper1.IntPoint p in path)
                {
                    box = box.Include(new Point2(p.X, p.Y));
                }
            }

            var kept = new List<TypedOverhang>(typed.Count);
            foreach (TypedOverhang t in typed)
            {
                BoundingBox2 part = TreeGeometry.Box(Single(t.Area));
                if (!(part.Min.X <= box.Max.X && part.Max.X >= box.Min.X && part.Min.Y <= box.Max.Y && part.Max.Y >= box.Min.Y))
                {
                    kept.Add(t);
                    continue;
                }

                Geo.Region.Clipper.Clipper1.PolyTree? tree = Geo.Region.Clipper.Clipper1Ops.BooleanTree(
                    Geo.Region.Clipper.Clipper1.ClipType.ctDifference, Geo.Region.Clipper.Clipper1Ops.ToPaths(Single(t.Area)), all, safety: true);
                if (tree is null)
                {
                    continue;
                }

                PolygonSet rest = Geo.Region.Clipper.Clipper1Ops.FromTree(tree.Childs);
                for (int i = 0; i < rest.Count; i++)
                {
                    kept.Add(new TypedOverhang(rest[i], t.Kind));
                }
            }

            return kept;
        }

        private static (long W, long H) BoxSize(BoundingBox2 b) => (b.Max.X - b.Min.X, b.Max.Y - b.Min.Y);

        private OverhangLayer Finish(int l)
        {
            GeoWorkspace ws = _pool.Rent();
            try
            {
                Finish(l, new Ops(ws, _ct), out OverhangLayer layer);
                return layer;
            }
            finally
            {
                _pool.Return(ws);
            }
        }

        private List<Point2[]> VerticalCircles(int l)
        {
            var circles = new List<Point2[]>();
            if (l == 0 || _in.VerticalEnforcerPoints.Count == 0)
            {
                return circles;
            }

            double angle = 2.0 * Math.Acos(1.0 - (VerticalPointCircleError / VerticalPointRadiusNm));
            int segments = (int)Math.Ceiling(2.0 * Math.PI / angle);
            foreach (Point3 p in _in.VerticalEnforcerPoints)
            {
                if (LayerOfZ(p.Z) != l)
                {
                    continue;
                }

                var ring = new Point2[segments];
                for (int i = 0; i < segments; i++)
                {
                    double a = 2.0 * Math.PI / segments * i;
                    ring[i] = new Point2(p.X + (long)(Math.Cos(a) * VerticalPointRadiusNm), p.Y + (long)(Math.Sin(a) * VerticalPointRadiusNm));
                }

                circles.Add(ring);
            }

            return circles;
        }

        /// <summary>切片高度 ≥ z 的第一层（原版按 <c>zs_from_layers</c> 即各层 slice_z 序列 lower_bound〔Lix：TreeSupport.cpp〕）；没有则 −1。</summary>
        private int LayerOfZ(long z)
        {
            int lo = 0, hi = _n;
            while (lo < hi)
            {
                int mid = (lo + hi) >>> 1;
                if (_in.Layers[mid].SliceZNm < z)
                {
                    lo = mid + 1;
                }
                else
                {
                    hi = mid;
                }
            }

            return lo < _n ? lo : -1;
        }

        // ------------------------------------------------------------ 公用

        /// <summary>逐层并行（每层借一个工作区；只写本层槽位）。</summary>
        private void ForLayers(Action<int, Ops> body)
        {
            Parallel.For(0, _n, _parallel, l =>
            {
                GeoWorkspace ws = _pool.Rent();
                try
                {
                    body(l, new Ops(ws, _ct));
                }
                finally
                {
                    _pool.Return(ws);
                }
            });
        }

        private void ForLayers(Action<int> body) => Parallel.For(0, _n, _parallel, body);
    }

    // ---- 几何小工具 ----

    /// <summary>区域运算的薄封装（经 <see cref="RegionOps"/>，空集短路）。偏置 miter 限制取原版缺省 3。</summary>
    private readonly struct Ops(GeoWorkspace? workspace, CancellationToken ct)
    {
        private RegionOptions Ro => new() { Workspace = workspace, CancellationToken = ct };

        public PolygonSet Offset(PolygonSet a, long delta, JoinKind join)
        {
            if (a.Count == 0 || delta == 0)
            {
                return a;
            }

            ct.ThrowIfCancellationRequested();
            return RegionOps.Offset(RingInput.FromSet(a), delta, new OffsetOptions { Join = join, MiterLimit = DefaultMiterLimit, Region = Ro });
        }

        /// <summary>原版 <c>offset_ex(ExPolygons, δ, SUPPORT_SURFACES_OFFSET_PARAMETERS)</c>（方接）走 Clipper1
        /// 兼容通道〔Lix 3bd21e04：TreeSupport.cpp〕：Clipper1 的方接在近乎平直的角上也截成两点，现有内核只出一点，悬垂边界随之不同，尖端采样与树的合并因而分叉。</summary>
        public PolygonSet OffsetSurfaces(PolygonSet a, float delta)
        {
            if (a.Count == 0 || delta == 0)
            {
                return a;
            }

            ct.ThrowIfCancellationRequested();
            return Geo.Region.Clipper.Clipper1Ops.OffsetExUnited(a, delta, JoinKind.Square, 0, 0);
        }

        /// <summary>
        /// 原版悬垂 <c>diff_ex(curr_polys, lower_layer_offseted)</c> 走 Clipper1 兼容通道〔Lix 3bd21e04：TreeSupport.cpp〕：交点按 Clipper1 取整。
        /// 现有内核的交点与原版差 1 nm，沿边取样的接触点随之差 1–3 nm，等距接触点的最小生成树平局翻转，树的合并与下行因而分叉。裁剪体为空时照原版仍过库。
        /// </summary>
        public PolygonSet DifferenceSurfaces(PolygonSet a, PolygonSet b)
        {
            if (a.Count == 0)
            {
                return a;
            }

            ct.ThrowIfCancellationRequested();
            return Geo.Region.Clipper.Clipper1Ops.Boolean(true, a, b);
        }

        public PolygonSet Intersect(PolygonSet a, PolygonSet b) =>
            a.Count == 0 || b.Count == 0 ? PolygonSet.Empty : RegionOps.Intersection(RingInput.FromSet(a), FillRule.NonZero, RingInput.FromSet(b), FillRule.NonZero, Ro);

        public PolygonSet Difference(PolygonSet a, PolygonSet b) =>
            a.Count == 0 || b.Count == 0 ? a : RegionOps.Difference(RingInput.FromSet(a), FillRule.NonZero, RingInput.FromSet(b), FillRule.NonZero, Ro);

        public PolygonSet Union(IReadOnlyList<PolygonSet> sets)
        {
            var rings = new List<Point2[]>();
            PolygonSet? only = null;
            int nonEmpty = 0;
            foreach (PolygonSet s in sets)
            {
                if (s.Count > 0)
                {
                    only = s;
                    nonEmpty++;
                    rings.AddRange(Rings(s));
                }
            }

            return nonEmpty switch
            {
                0 => PolygonSet.Empty,
                1 => only!,
                _ => RegionOps.Union(RingInput.FromRings(rings), FillRule.NonZero, Ro),
            };
        }

        public PolygonSet UnionRings(List<Point2[]> rings) =>
            rings.Count == 0 ? PolygonSet.Empty : RegionOps.Union(RingInput.FromRings(rings), FillRule.NonZero, Ro);

        /// <summary>两区域相交（交集非空；包围盒先筛）。</summary>
        public bool Overlaps(PolygonSet a, PolygonSet b) => a.Count > 0 && b.Count > 0 && Touch(Box(a), Box(b)) && Intersect(a, b).Count > 0;
    }

    private static PolygonSet Union(Ops g, IReadOnlyList<Polygon> polys)
    {
        if (polys.Count == 0)
        {
            return PolygonSet.Empty;
        }

        var sets = new List<PolygonSet>(polys.Count);
        foreach (Polygon p in polys)
        {
            sets.Add(Single(p));
        }

        return g.Union(sets);
    }

    private static PolygonSet Single(Polygon p) => PolygonSet.Create([p]);

    /// <summary>mm 量换算后的 nm 取整（半向上；原版把 double 偏置量直接交给 Clipper）。</summary>
    private static long RoundNm(double v) => (long)Math.Floor(v + 0.5);

    private static List<Polygon> ToList(PolygonSet s)
    {
        var list = new List<Polygon>(s.Count);
        for (int i = 0; i < s.Count; i++)
        {
            list.Add(s[i]);
        }

        return list;
    }

    private static List<Point2[]> Rings(PolygonSet s)
    {
        var rings = new List<Point2[]>();
        for (int i = 0; i < s.Count; i++)
        {
            rings.AddRange(s[i].Rings());
        }

        return rings;
    }

    private static BoundingBox2 Box(Polygon p) => BoundingBox2.Of(p.Outer);

    private static BoundingBox2 Box(PolygonSet s)
    {
        BoundingBox2 b = BoundingBox2.Empty;
        for (int i = 0; i < s.Count; i++)
        {
            b = Merge(b, Box(s[i]));
        }

        return b;
    }

    private static BoundingBox2 Merge(BoundingBox2 a, BoundingBox2 b) =>
        a.IsEmpty ? b : b.IsEmpty ? a : new BoundingBox2(new Point2(Math.Min(a.Min.X, b.Min.X), Math.Min(a.Min.Y, b.Min.Y)), new Point2(Math.Max(a.Max.X, b.Max.X), Math.Max(a.Max.Y, b.Max.Y)));

    /// <summary>空包围盒的尺寸按 0（原版未定义的包围盒尺寸为 0）。</summary>
    private static long Width(BoundingBox2 b) => b.IsEmpty ? 0 : b.Max.X - b.Min.X;

    private static long Height(BoundingBox2 b) => b.IsEmpty ? 0 : b.Max.Y - b.Min.Y;

    /// <summary>包围盒相交（含边界相接）。</summary>
    private static bool Touch(BoundingBox2 a, BoundingBox2 b) =>
        !a.IsEmpty && !b.IsEmpty && a.Min.X <= b.Max.X && b.Min.X <= a.Max.X && a.Min.Y <= b.Max.Y && b.Min.Y <= a.Max.Y;

    /// <summary>点到一组环（各环首尾相连）的最近距离（nm）。</summary>
    private static double DistanceToRings(Point2 p, List<Point2[]> rings)
    {
        double best = double.PositiveInfinity;
        foreach (Point2[] r in rings)
        {
            for (int i = 0; i < r.Length; i++)
            {
                Point2 a = r[i];
                Point2 b = r[i + 1 == r.Length ? 0 : i + 1];
                double dx = b.X - a.X, dy = b.Y - a.Y;
                double len2 = (dx * dx) + (dy * dy);
                double t = len2 > 0 ? Math.Clamp((((p.X - a.X) * dx) + ((p.Y - a.Y) * dy)) / len2, 0, 1) : 0;
                double ex = a.X + (t * dx) - p.X, ey = a.Y + (t * dy) - p.Y;
                best = Math.Min(best, Math.Sqrt((ex * ex) + (ey * ey)));
            }
        }

        return best;
    }
}
